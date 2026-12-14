using System.Net;
using System.Net.Sockets;
using AirPro.Core.Config;
using AirPro.Core.Crypto;
using AirPro.Core.Diagnostics;
using AirPro.Core.Discovery;
using AirPro.Core.Media;

namespace AirPro.Core.Protocol;

public enum ServerState
{
    Stopped,
    Starting,
    Listening,
    Connected,
    Error
}

/// <summary>
/// Main AirPro AirPlay Server: manages TCP RTSP listening, mDNS/Bonjour service advertisement,
/// active iPhone session lifecycle, and live hot-restarts when settings change.
/// </summary>
public sealed class AirPlayServer : IDisposable
{
    private readonly MdnsAdvertiser _mdns = new();
    private readonly BonjourAdvertiser _bonjour = new();
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly SemaphoreSlim _connectionSlots = new(8, 8);

    private TcpListener? _rtspListener;
    private CancellationTokenSource? _cts;
    private AirPlaySession? _activeSession;
    private AirProSettings _settings;
    private PairingSession _pairing;

    public ServerState State { get; private set; } = ServerState.Stopped;
    public int ActiveRtspPort { get; private set; }
    public string ActiveMdnsMode { get; private set; } = "None";
    public StreamStatsTracker Stats { get; } = new();
    public IReadOnlyList<IPAddress> AdvertisedAddresses =>
        _mdns.ActiveAddresses.Count > 0 ? _mdns.ActiveAddresses : MdnsAdvertiser.GetActiveLanAddresses();

    public event Action<ServerState, string>? StateChanged;
    public event Action<string, string, string>? ClientConnected;
    public event Action<VideoFormatEventArgs>? VideoFormatChanged;
    public event Action<VideoFrameEventArgs>? VideoFrameReceived;
    public event Action<ReadOnlyMemory<float>>? AudioPcmReceived;
    public event Action<double>? VolumeChanged;
    public event Action<string>? ClientDisconnected;

    public AirPlayServer(AirProSettings settings)
    {
        _settings = settings.Clone();
        _pairing = new PairingSession(_settings.GetEd25519Seed());
    }

    public async Task StartAsync(AirProSettings? updatedSettings = null)
    {
        await _lifecycleLock.WaitAsync();
        try
        {
            StopInternal();
            if (updatedSettings != null)
                _settings = updatedSettings.Clone();

            _pairing = new PairingSession(_settings.GetEd25519Seed());
            SetState(ServerState.Starting, "Starting AirPlay server...");

            try
            {
                _rtspListener = new TcpListener(IPAddress.Any, _settings.RtspPort);
                _rtspListener.Start();
            }
            catch (SocketException ex)
            {
                AirProLogger.Warn("Server", $"Port {_settings.RtspPort} busy ({ex.Message}); falling back to dynamic port.");
                _rtspListener = new TcpListener(IPAddress.Any, 0);
                _rtspListener.Start();
            }

            ActiveRtspPort = ((IPEndPoint)_rtspListener.LocalEndpoint).Port;
            StartDiscovery();

            _cts = new CancellationTokenSource();
            _ = AcceptLoopAsync(_rtspListener, _cts.Token);

            var (w, h) = _settings.GetEffectiveResolution();
            string summary = $"Ready as '{_settings.DeviceName}' ({w}×{h} @ {_settings.TargetFps}fps, {_settings.VideoCodec})";
            AirProLogger.Info("Server", $"{summary} — RTSP TCP:{ActiveRtspPort}, mDNS:{ActiveMdnsMode}");
            SetState(ServerState.Listening, summary);
        }
        catch (Exception ex)
        {
            AirProLogger.Error("Server", $"Failed to start AirPlay server: {ex.Message}");
            SetState(ServerState.Error, ex.Message);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StopAsync()
    {
        await _lifecycleLock.WaitAsync();
        try
        {
            StopInternal();
            SetState(ServerState.Stopped, "AirPlay server stopped.");
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task RestartAsync(AirProSettings? updatedSettings = null)
    {
        AirProLogger.Info("Server", "Restarting AirPlay server...");
        await StopAsync();
        await Task.Delay(250);
        await StartAsync(updatedSettings);
    }

    public void DisconnectCurrentClient()
    {
        var session = _activeSession;
        if (session != null)
        {
            AirProLogger.Info("Server", "Disconnecting active iPhone session on user request.");
            session.Disconnect();
        }
    }

    private void StartDiscovery()
    {
        bool bonjourOk = false;
        bool multicastOk = false;

        if (_settings.MdnsEngine == MdnsEnginePreference.BonjourDnssd)
        {
            bonjourOk = _bonjour.TryStart(_settings, _pairing.PublicKeyHex, ActiveRtspPort);
            if (!bonjourOk)
            {
                _mdns.Start(_settings, _pairing.PublicKeyHex, ActiveRtspPort);
                multicastOk = true;
            }
        }
        else if (_settings.MdnsEngine == MdnsEnginePreference.BuiltInMulticast)
        {
            _mdns.Start(_settings, _pairing.PublicKeyHex, ActiveRtspPort);
            multicastOk = true;
        }
        else // Auto: Prefer Built-in mDNS (advertises ONLY active gateway IPv4 — avoids Bonjour 169.254.x.x/IPv6 connect delays!)
        {
            _mdns.Start(_settings, _pairing.PublicKeyHex, ActiveRtspPort);
            multicastOk = _mdns.ActiveAddresses.Count > 0;
            if (!multicastOk)
            {
                bonjourOk = _bonjour.TryStart(_settings, _pairing.PublicKeyHex, ActiveRtspPort);
            }
        }

        ActiveMdnsMode = (bonjourOk, multicastOk) switch
        {
            (true, false) => "Bonjour (dnssd.dll)",
            (false, true) => "Built-in mDNS",
            _ => "Inactive"
        };
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var tcpClient = await listener.AcceptTcpClientAsync(ct);
                if (!_connectionSlots.Wait(0))
                {
                    AirProLogger.Warn("Server", "Connection limit reached (8); rejecting incoming RTSP connection.");
                    tcpClient.Dispose();
                    continue;
                }

                tcpClient.NoDelay = true;

                // Each client connection runs on its own task; a new mirroring session cleanly replaces any stale one
                _ = Task.Run(() => RunClientSessionAsync(tcpClient, ct), ct);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception ex)
            {
                AirProLogger.Warn("Server", $"Accept error: {ex.Message}");
            }
        }
    }

    private async Task RunClientSessionAsync(TcpClient tcpClient, CancellationToken ct)
    {
        try
        {
            var sessionPairing = new PairingSession(_settings.GetEd25519Seed());
            var session = new AirPlaySession(tcpClient, _settings, sessionPairing);

            session.ClientConnected += (name, model, addr) =>
            {
                var prev = Interlocked.Exchange(ref _activeSession, session);
                if (prev != null && !ReferenceEquals(prev, session))
                {
                    try { prev.Disconnect(); } catch { }
                }

                Stats.BeginSession(name, model, addr);
                SetState(ServerState.Connected, $"Mirroring: {name}");
                ClientConnected?.Invoke(name, model, addr);
            };

            session.VideoFormatChanged += fmt =>
            {
                Stats.UpdateVideoFormat(fmt.Width, fmt.Height, fmt.Codec);
                VideoFormatChanged?.Invoke(fmt);
            };

            session.VideoFrameReceived += frame =>
            {
                Stats.RecordVideoFrame(frame.Length);
                VideoFrameReceived?.Invoke(frame);
            };

            session.AudioStreamStarted += codec =>
            {
                Stats.UpdateAudioCodec(codec);
            };

            session.AudioPcmReceived += pcm =>
            {
                Stats.RecordAudioPacket();
                AudioPcmReceived?.Invoke(pcm);
            };

            session.VolumeChanged += vol => VolumeChanged?.Invoke(vol);

            session.ClientDisconnected += reason =>
            {
                if (ReferenceEquals(_activeSession, session))
                {
                    _activeSession = null;
                    Stats.EndSession();
                    if (State == ServerState.Connected)
                        SetState(ServerState.Listening, $"Ready as '{_settings.DeviceName}'");
                    ClientDisconnected?.Invoke(reason);
                }
            };

            await session.RunAsync(ct);
        }
        finally
        {
            _connectionSlots.Release();
        }
    }

    private void StopInternal()
    {
        try { _cts?.Cancel(); } catch { }
        try { _activeSession?.Disconnect(); } catch { }
        _activeSession = null;
        _bonjour.Stop();
        _mdns.Stop();
        try { _rtspListener?.Stop(); } catch { }
        _rtspListener = null;
        _cts?.Dispose();
        _cts = null;
        Stats.EndSession();
    }

    private void SetState(ServerState state, string message)
    {
        State = state;
        StateChanged?.Invoke(state, message);
    }

    public void Dispose()
    {
        StopInternal();
        _mdns.Dispose();
        _bonjour.Dispose();
        _connectionSlots.Dispose();
        _lifecycleLock.Dispose();
    }
}
