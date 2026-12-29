using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using AirPro.Core.Config;
using AirPro.Core.Crypto;
using AirPro.Core.Diagnostics;
using AirPro.Core.Discovery;
using AirPro.Core.Media;

namespace AirPro.Core.Protocol;

/// <summary>
/// Manages one connected iPhone's RTSP control session (/info, /pair-setup, /pair-verify,
/// /fp-setup, SETUP, RECORD, GET_PARAMETER, SET_PARAMETER, FLUSH, /feedback, TEARDOWN).
/// </summary>
public sealed class AirPlaySession : IDisposable
{
    private readonly TcpClient _client;
    private readonly AirProSettings _settings;
    private readonly PairingSession _pairing;
    private readonly FairPlaySap _fairPlay = new();
    private readonly TimingServer _timingServer = new();
    private readonly MirrorStreamReceiver _mirrorReceiver = new();
    private readonly AudioStreamReceiver _audioReceiver = new();

    private byte[] _decryptedAesKey = Array.Empty<byte>();
    private byte[] _aesIv = Array.Empty<byte>();
    private float _currentVolumeDb = 0.0f;
    private bool _notifiedConnected;
    private bool _disposed;

    public string ClientAddress { get; }
    public string ClientName { get; private set; } = "iPhone";
    public string ClientModel { get; private set; } = "iPhone";

    public event Action<string, string, string>? ClientConnected;
    public event Action<VideoFormatEventArgs>? VideoFormatChanged;
    public event Action<VideoFrameEventArgs>? VideoFrameReceived;
    public event Action<AudioCodecType>? AudioStreamStarted;
    public event Action<ReadOnlyMemory<float>>? AudioPcmReceived;
    public event Action<double>? VolumeChanged;
    public event Action<string>? ClientDisconnected;

    public AirPlaySession(TcpClient client, AirProSettings settings, PairingSession pairing)
    {
        _client = client;
        _settings = settings;
        _pairing = pairing;
        ClientAddress = (_client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "unknown";

        _mirrorReceiver.VideoFormatChanged += e => VideoFormatChanged?.Invoke(e);
        _mirrorReceiver.VideoFrameReceived += e => VideoFrameReceived?.Invoke(e);
        _mirrorReceiver.StreamDisconnected += reason =>
        {
            if (_notifiedConnected)
            {
                NotifyDisconnected($"Mirror ended: {reason}");
            }
        };

        _audioReceiver.PcmFrameDecoded += pcm => AudioPcmReceived?.Invoke(pcm);
    }

    public async Task RunAsync(CancellationToken ct)
    {
        AirProLogger.Info("RTSP", $"Incoming connection from {ClientAddress}");
        try
        {
            using var netStream = _client.GetStream();
            using var stream = new BufferedStream(netStream, 8192);
            while (!ct.IsCancellationRequested && _client.Connected)
            {
                var req = await RtspCodec.ReadRequestAsync(stream, ct);
                if (req == null) break;

                await HandleRequestAsync(stream, req, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (EndOfStreamException) { }
        catch (IOException) { }
        catch (Exception ex)
        {
            AirProLogger.Warn("RTSP", $"Session error ({ClientAddress}): {ex.Message}");
        }
        finally
        {
            NotifyDisconnected("RTSP session closed");
            Dispose();
        }
    }

    private async Task HandleRequestAsync(Stream stream, RtspRequest req, CancellationToken ct)
    {
        string? cseq = req.GetHeader("CSeq");
        string path = ExtractPath(req.Uri);

        if (path != "/feedback")
            AirProLogger.Debug("RTSP", $"{req.Method} {path} (CSeq={cseq}, Body={req.Body.Length}B)");

        switch (req.Method.ToUpperInvariant())
        {
            case "GET":
                if (path == "/info")
                {
                    byte[] plist = BuildInfoResponsePlist(req);
                    await RtspCodec.WriteResponseAsync(stream, req.Protocol, 200, "OK", cseq,
                        "application/x-apple-binary-plist", plist, ct: ct);
                }
                else
                {
                    await RtspCodec.WriteResponseAsync(stream, req.Protocol, 200, "OK", cseq, ct: ct);
                }
                break;

            case "POST":
                if (path == "/pair-setup")
                {
                    byte[] resp = _pairing.HandlePairSetup(req.Body);
                    await RtspCodec.WriteResponseAsync(stream, req.Protocol, 200, "OK", cseq,
                        "application/octet-stream", resp, ct: ct);
                }
                else if (path == "/pair-verify")
                {
                    byte[] resp = _pairing.HandlePairVerify(req.Body);
                    await RtspCodec.WriteResponseAsync(stream, req.Protocol, 200, "OK", cseq,
                        "application/octet-stream", resp, ct: ct);
                }
                else if (path == "/fp-setup")
                {
                    byte[] resp = _fairPlay.HandleSetup(req.Body);
                    await RtspCodec.WriteResponseAsync(stream, req.Protocol, 200, "OK", cseq,
                        "application/octet-stream", resp, ct: ct);
                }
                else if (path == "/feedback")
                {
                    await RtspCodec.WriteResponseAsync(stream, req.Protocol, 200, "OK", cseq, ct: ct);
                }
                else
                {
                    await RtspCodec.WriteResponseAsync(stream, req.Protocol, 200, "OK", cseq, ct: ct);
                }
                break;

            case "SETUP":
                await HandleSetupAsync(stream, req, cseq, ct);
                break;

            case "RECORD":
                await RtspCodec.WriteResponseAsync(stream, req.Protocol, 200, "OK", cseq,
                    extraHeaders: new Dictionary<string, string> { ["Audio-Latency"] = "0" }, ct: ct);
                break;

            case "GET_PARAMETER":
            {
                string reqText = Encoding.ASCII.GetString(req.Body);
                if (reqText.Contains("volume", StringComparison.OrdinalIgnoreCase))
                {
                    byte[] volBody = Encoding.ASCII.GetBytes(
                        string.Format(CultureInfo.InvariantCulture, "volume: {0:F6}\r\n", _currentVolumeDb));
                    await RtspCodec.WriteResponseAsync(stream, req.Protocol, 200, "OK", cseq,
                        "text/parameters", volBody, ct: ct);
                }
                else
                {
                    await RtspCodec.WriteResponseAsync(stream, req.Protocol, 200, "OK", cseq, ct: ct);
                }
                break;
            }

            case "SET_PARAMETER":
            {
                string bodyText = Encoding.ASCII.GetString(req.Body);
                if (bodyText.StartsWith("volume:", StringComparison.OrdinalIgnoreCase))
                {
                    string numStr = bodyText["volume:".Length..].Trim();
                    if (float.TryParse(numStr, NumberStyles.Float, CultureInfo.InvariantCulture, out float volDb))
                    {
                        _currentVolumeDb = volDb;
                        double linear = volDb <= -144f ? 0.0 : Math.Clamp((volDb + 30.0) / 30.0, 0.0, 1.0);
                        VolumeChanged?.Invoke(linear);
                    }
                }
                await RtspCodec.WriteResponseAsync(stream, req.Protocol, 200, "OK", cseq, ct: ct);
                break;
            }

            case "FLUSH":
                await RtspCodec.WriteResponseAsync(stream, req.Protocol, 200, "OK", cseq, ct: ct);
                break;

            case "TEARDOWN":
                HandleTeardown(req);
                await RtspCodec.WriteResponseAsync(stream, req.Protocol, 200, "OK", cseq, ct: ct);
                break;

            case "OPTIONS":
                await RtspCodec.WriteResponseAsync(stream, req.Protocol, 200, "OK", cseq,
                    extraHeaders: new Dictionary<string, string>
                    {
                        ["Public"] = "SETUP, RECORD, FLUSH, TEARDOWN, OPTIONS, GET_PARAMETER, SET_PARAMETER"
                    }, ct: ct);
                break;

            default:
                await RtspCodec.WriteResponseAsync(stream, req.Protocol, 200, "OK", cseq, ct: ct);
                break;
        }
    }

    private async Task HandleSetupAsync(Stream stream, RtspRequest req, string? cseq, CancellationToken ct)
    {
        if (req.Body.Length == 0 || !BinaryPlist.IsBinaryPlist(req.Body))
        {
            await RtspCodec.WriteResponseAsync(stream, req.Protocol, 200, "OK", cseq, ct: ct);
            return;
        }

        if (BinaryPlist.Parse(req.Body) is not Dictionary<string, object?> dict)
        {
            await RtspCodec.WriteResponseAsync(stream, req.Protocol, 400, "Bad Request", cseq, ct: ct);
            return;
        }

        if (BinaryPlist.GetString(dict, "name") is { Length: > 0 } cname)
            ClientName = cname;
        if (BinaryPlist.GetString(dict, "model") is { Length: > 0 } cmodel)
            ClientModel = cmodel;

        // Phase 1 SETUP: ekey / eiv / timingPort
        byte[]? ekey = BinaryPlist.GetBytes(dict, "ekey");
        byte[]? eiv = BinaryPlist.GetBytes(dict, "eiv");
        if (ekey != null && eiv != null)
        {
            byte[] rawAesKey = ekey.Length == 72
                ? _fairPlay.DecryptKey(ekey)
                : ekey.Length == 16 ? ekey : throw new InvalidDataException($"Unexpected ekey length {ekey.Length}");

            // CRITICAL: When /pair-verify established an X25519 shared secret (ecdh_secret),
            // Apple AirPlay hashes the FairPlay AES key with SHA-512(aesKey || ecdhSecret)[0..16]!
            if (_pairing.SharedSecret is { Length: 32 } ecdhSecret)
            {
                byte[] combined = new byte[16 + 32];
                Buffer.BlockCopy(rawAesKey, 0, combined, 0, 16);
                Buffer.BlockCopy(ecdhSecret, 0, combined, 16, 32);
                byte[] hashed = SHA512.HashData(combined);
                _decryptedAesKey = hashed[..16];
                AirProLogger.Debug("RTSP", "Derived session AES key via SHA-512(fairplayKey || ecdhSecret).");
            }
            else
            {
                _decryptedAesKey = rawAesKey;
                AirProLogger.Debug("RTSP", "Using direct FairPlay AES key (no ECDH pairing secret).");
            }

            _aesIv = eiv;
            int timingPort = _timingServer.Start(_settings.TimingPort);

            AirProLogger.Info("RTSP", $"SETUP Phase 1 complete for '{ClientName}' ({ClientModel}) — timingPort={timingPort}");

            // Match UxPlay: eventPort = 0 (not used in mirror/audio mode)
            var respDict = new Dictionary<string, object?>
            {
                ["eventPort"] = 0,
                ["timingPort"] = timingPort
            };
            byte[] respPlist = BinaryPlist.Serialize(respDict);
            await RtspCodec.WriteResponseAsync(stream, req.Protocol, 200, "OK", cseq,
                "application/x-apple-binary-plist", respPlist, ct: ct);
            return;
        }

        // Phase 2 SETUP: streams array (type 110 = mirror video, type 96 = audio)
        if (dict.TryGetValue("streams", out var streamsObj) && streamsObj is List<object?> streamsList)
        {
            var respStreams = new List<object?>();
            foreach (var item in streamsList)
            {
                if (item is not Dictionary<string, object?> sDict) continue;
                long streamType = BinaryPlist.GetInt64(sDict, "type") ?? 0;

                if (streamType == 110) // Screen Mirroring Video Stream
                {
                    ulong connId = unchecked((ulong)(BinaryPlist.GetInt64(sDict, "streamConnectionID") ?? 0));
                    int videoPort = _mirrorReceiver.Start(
                        _settings.MirrorVideoPort,
                        _decryptedAesKey,
                        connId,
                        _settings.DisconnectTimeoutSeconds,
                        (_client.Client.RemoteEndPoint as IPEndPoint)?.Address);

                    if (!_notifiedConnected)
                    {
                        _notifiedConnected = true;
                        ClientConnected?.Invoke(ClientName, ClientModel, ClientAddress);
                    }

                    respStreams.Add(new Dictionary<string, object?>
                    {
                        ["dataPort"] = videoPort,
                        ["type"] = 110
                    });
                }
                else if (streamType == 96) // Realtime Audio Stream (AAC-ELD / ALAC)
                {
                    if (_settings.EnableAudio)
                    {
                        int ctVal = (int)(BinaryPlist.GetInt64(sDict, "ct") ?? 8);
                        int srVal = (int)(BinaryPlist.GetInt64(sDict, "sr") ?? 44100);
                        int spfVal = (int)(BinaryPlist.GetInt64(sDict, "spf") ?? 480);

                        var (audioDataPort, audioCtrlPort) = _audioReceiver.Start(
                            _settings.AudioDataPort,
                            _settings.AudioControlPort,
                            _decryptedAesKey,
                            _aesIv,
                            ctVal,
                            srVal,
                            spfVal);

                        AudioStreamStarted?.Invoke(_audioReceiver.CodecType);

                        respStreams.Add(new Dictionary<string, object?>
                        {
                            ["dataPort"] = audioDataPort,
                            ["controlPort"] = audioCtrlPort,
                            ["type"] = 96
                        });
                    }
                    else
                    {
                        respStreams.Add(new Dictionary<string, object?>
                        {
                            ["dataPort"] = 0,
                            ["controlPort"] = 0,
                            ["type"] = 96
                        });
                    }
                }
            }

            var respDict = new Dictionary<string, object?> { ["streams"] = respStreams };
            byte[] respPlist = BinaryPlist.Serialize(respDict);
            await RtspCodec.WriteResponseAsync(stream, req.Protocol, 200, "OK", cseq,
                "application/x-apple-binary-plist", respPlist, ct: ct);
            return;
        }

        await RtspCodec.WriteResponseAsync(stream, req.Protocol, 200, "OK", cseq, ct: ct);
    }

    private void HandleTeardown(RtspRequest req)
    {
        bool tearVideo = true;
        bool tearAudio = true;

        if (req.Body.Length > 0 && BinaryPlist.IsBinaryPlist(req.Body) &&
            BinaryPlist.Parse(req.Body) is Dictionary<string, object?> dict &&
            dict.TryGetValue("streams", out var streamsObj) && streamsObj is List<object?> list && list.Count > 0)
        {
            tearVideo = false;
            tearAudio = false;
            foreach (var item in list)
            {
                if (item is Dictionary<string, object?> sd)
                {
                    long t = BinaryPlist.GetInt64(sd, "type") ?? 0;
                    if (t == 110) tearVideo = true;
                    if (t == 96) tearAudio = true;
                }
            }
        }

        if (tearAudio)
        {
            AirProLogger.Info("RTSP", "TEARDOWN audio stream.");
            _audioReceiver.Stop();
        }
        if (tearVideo)
        {
            AirProLogger.Info("RTSP", "TEARDOWN mirror video stream.");
            _mirrorReceiver.Stop();
            NotifyDisconnected("Client sent TEARDOWN");
        }
    }

    private byte[] BuildInfoResponsePlist(RtspRequest req)
    {
        bool enableHevc = _settings.VideoCodec == VideoCodecPreference.HevcH265;
        string featuresStr = enableHevc ? "0x5A7FFEE6,0x400" : "0x5A7FFEE6,0x0";
        bool pinRequired = _settings.PinMode != PinAccessMode.None;
        int statusFlags = pinRequired ? 0x4C : 0x4;
        string flagsStr = pinRequired ? "0x4c" : "0x4";
        string raopFlagsStr = pinRequired ? "0x4c" : "0x4";

        // Initial GET /info qualifier query (e.g., {"qualifier": ["txtAirPlay"]})
        string? contentType = req.GetHeader("Content-Type");
        if (!string.IsNullOrEmpty(contentType) &&
            contentType.Contains("application/x-apple-binary-plist", StringComparison.OrdinalIgnoreCase) &&
            req.Body.Length > 0 && BinaryPlist.IsBinaryPlist(req.Body))
        {
            var qualResp = new Dictionary<string, object?>();
            if (BinaryPlist.Parse(req.Body) is Dictionary<string, object?> qDict &&
                qDict.TryGetValue("qualifier", out var qualObj) &&
                qualObj is List<object?> qualList)
            {
                foreach (var q in qualList)
                {
                    string qs = q?.ToString() ?? "";
                    if (qs == "txtAirPlay")
                    {
                        var entries = MdnsAdvertiser.BuildAirPlayTxtEntries(_settings, _pairing.PublicKeyHex, featuresStr, flagsStr);
                        qualResp["txtAirPlay"] = MdnsAdvertiser.EncodeTxtRecords(entries);
                    }
                    else if (qs == "txtRAOP")
                    {
                        var entries = MdnsAdvertiser.BuildRaopTxtEntries(_pairing.PublicKeyHex, featuresStr, raopFlagsStr, pinRequired);
                        qualResp["txtRAOP"] = MdnsAdvertiser.EncodeTxtRecords(entries);
                    }
                }
            }
            return BinaryPlist.Serialize(qualResp);
        }

        // Full GET /info response
        var (width, height) = _settings.GetEffectiveResolution();
        int fps = Math.Clamp(_settings.TargetFps, 24, 120);
        // Apple iOS only activates its H.265/HEVC mirroring encoder when advertised display > 1080p
        if (enableHevc && width <= 1920 && height <= 1080)
        {
            width = 2560;
            height = 1440;
        }
        ulong features = enableHevc ? 0x000004005A7FFEE6UL : 0x000000005A7FFEE6UL;
        string mac = _settings.MacAddress.ToUpperInvariant();

        var display = new Dictionary<string, object?>
        {
            ["uuid"] = "e0ff8a27-6738-3d56-8a16-cc53aacee925",
            ["widthPhysical"] = 0,
            ["heightPhysical"] = 0,
            ["width"] = width,
            ["height"] = height,
            ["widthPixels"] = width,
            ["heightPixels"] = height,
            ["rotation"] = false,
            ["refreshRate"] = 1.0 / fps,
            ["maxFPS"] = fps,
            ["overscanned"] = _settings.OverscanCompensation,
            ["features"] = 14
        };

        var audioFormats = new List<object?>
        {
            new Dictionary<string, object?>
            {
                ["type"] = 100,
                ["audioInputFormats"] = 0x03FFFFFC,
                ["audioOutputFormats"] = 0x03FFFFFC
            },
            new Dictionary<string, object?>
            {
                ["type"] = 101,
                ["audioInputFormats"] = 0x03FFFFFC,
                ["audioOutputFormats"] = 0x03FFFFFC
            }
        };

        var audioLatencies = new List<object?>
        {
            new Dictionary<string, object?>
            {
                ["type"] = 100,
                ["audioType"] = "default",
                ["inputLatencyMicros"] = 0,
                ["outputLatencyMicros"] = false
            },
            new Dictionary<string, object?>
            {
                ["type"] = 101,
                ["audioType"] = "default",
                ["inputLatencyMicros"] = 0,
                ["outputLatencyMicros"] = false
            }
        };

        var info = new Dictionary<string, object?>
        {
            ["deviceID"] = mac,
            ["macAddress"] = mac,
            ["pk"] = _pairing.PublicKey,
            ["features"] = (long)features,
            ["name"] = _settings.DeviceName,
            ["pi"] = _settings.DeviceUuid,
            ["vv"] = 2,
            ["statusFlags"] = statusFlags,
            ["keepAliveLowPower"] = true,
            ["sourceVersion"] = "220.68",
            ["keepAliveSendStatsAsBody"] = true,
            ["model"] = "AppleTV3,2",
            ["initialVolume"] = 0.0,
            ["audioLatencies"] = audioLatencies,
            ["audioFormats"] = audioFormats,
            ["displays"] = new List<object?> { display }
        };

        return BinaryPlist.Serialize(info);
    }

    private static string ExtractPath(string uri)
    {
        if (Uri.TryCreate(uri, UriKind.Absolute, out var parsed))
            return parsed.AbsolutePath;
        int q = uri.IndexOf('?');
        return q >= 0 ? uri[..q] : uri;
    }

    private void NotifyDisconnected(string reason)
    {
        if (!_notifiedConnected) return;
        _notifiedConnected = false;
        AirProLogger.Info("Session", $"iPhone '{ClientName}' disconnected ({reason}).");
        ClientDisconnected?.Invoke(reason);
    }

    public void Disconnect()
    {
        try { _client.Close(); } catch { }
        Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CryptographicOperations.ZeroMemory(_decryptedAesKey);
        CryptographicOperations.ZeroMemory(_aesIv);
        _mirrorReceiver.Dispose();
        _audioReceiver.Dispose();
        _timingServer.Dispose();
        try { _client.Dispose(); } catch { }
    }
}
