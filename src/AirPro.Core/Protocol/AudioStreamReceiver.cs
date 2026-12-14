using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using AirPro.Core.Crypto;
using AirPro.Core.Diagnostics;
using AirPro.Core.Media;

namespace AirPro.Core.Protocol;

/// <summary>
/// Receives UDP RTP AirPlay/RAOP audio packets, deduplicates iOS triple-redundant AAC-ELD packets
/// by RTP sequence number, filters no-data markers, decrypts AES-128-CBC payloads,
/// and decodes AAC-ELD / AAC-LC / ALAC / PCM to float32 stereo PCM for WASAPI output.
/// </summary>
public sealed class AudioStreamReceiver : IDisposable
{
    private UdpClient? _dataUdp;
    private UdpClient? _controlUdp;
    private CancellationTokenSource? _cts;
    private FfmpegAudioDecoder? _decoder;
    private readonly object _decodeLock = new();

    // 256-slot sequence deduplication ring (Apple sends each AAC-ELD packet 3 times!)
    private readonly int[] _seenSeqRing = new int[256];
    private byte[] _decryptScratch = new byte[4096];
    private bool _loggedFirstPacket;

    private Aes? _cachedAes;
    private byte[] _aesIv = Array.Empty<byte>();
    private bool _encrypted;

    public int DataPort { get; private set; }
    public int ControlPort { get; private set; }
    public AudioCodecType CodecType { get; private set; }

    public event Action<ReadOnlyMemory<float>>? PcmFrameDecoded;

    public (int DataPort, int ControlPort) Start(
        int preferredDataPort,
        int preferredControlPort,
        byte[] aesKey16,
        byte[] aesIv16,
        int compressionType,
        int sampleRate,
        int samplesPerFrame)
    {
        Stop();

        _cachedAes?.Dispose();
        _cachedAes = null;
        _aesIv = aesIv16;
        _encrypted = aesKey16.Length == 16 && aesIv16.Length == 16;
        if (_encrypted)
        {
            _cachedAes = Aes.Create();
            _cachedAes.Key = aesKey16;
        }
        Array.Fill(_seenSeqRing, -1);
        _loggedFirstPacket = false;

        CodecType = compressionType switch
        {
            1 => AudioCodecType.Pcm,
            2 => AudioCodecType.Alac,
            4 => AudioCodecType.AacLc,
            8 => AudioCodecType.AacEld,
            _ => AudioCodecType.AacEld
        };

        _decoder = new FfmpegAudioDecoder();
        _decoder.Initialize(CodecType, sampleRate > 0 ? sampleRate : 44100, 2, samplesPerFrame > 0 ? samplesPerFrame : 480);

        _dataUdp = BindUdp(preferredDataPort);
        _controlUdp = BindUdp(preferredControlPort);
        DataPort = ((IPEndPoint)_dataUdp.Client.LocalEndPoint!).Port;
        ControlPort = ((IPEndPoint)_controlUdp.Client.LocalEndPoint!).Port;

        _cts = new CancellationTokenSource();
        _ = ReceiveAudioLoopAsync(_dataUdp, _cts.Token);
        _ = ReceiveControlLoopAsync(_controlUdp, _cts.Token);

        AirProLogger.Info("Audio", $"Listening for {CodecType} audio on UDP data={DataPort}, control={ControlPort}.");
        return (DataPort, ControlPort);
    }

    private static UdpClient BindUdp(int preferredPort)
    {
        try
        {
            var udp = new UdpClient(new IPEndPoint(IPAddress.Any, preferredPort));
            udp.Client.ReceiveBufferSize = 512 * 1024;
            return udp;
        }
        catch
        {
            var udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
            udp.Client.ReceiveBufferSize = 512 * 1024;
            return udp;
        }
    }

    private async Task ReceiveAudioLoopAsync(UdpClient udp, CancellationToken ct)
    {
        byte[] recvBuf = new byte[4096];
        var sock = udp.Client;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                int received = await sock.ReceiveAsync(recvBuf.AsMemory(), SocketFlags.None, ct).ConfigureAwait(false);
                if (received > 0)
                    ProcessRtpPacket(recvBuf.AsSpan(0, received), isControlResend: false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                AirProLogger.Debug("Audio", $"Audio receive warning: {ex.Message}");
            }
        }
    }

    private async Task ReceiveControlLoopAsync(UdpClient udp, CancellationToken ct)
    {
        byte[] recvBuf = new byte[4096];
        var sock = udp.Client;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                int received = await sock.ReceiveAsync(recvBuf.AsMemory(), SocketFlags.None, ct).ConfigureAwait(false);
                if (received > 16 && (recvBuf[1] & 0x7F) == 0x56)
                {
                    ProcessRtpPacket(recvBuf.AsSpan(0, received), isControlResend: true);
                }
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch { }
        }
    }

    private void ProcessRtpPacket(ReadOnlySpan<byte> pkt, bool isControlResend)
    {
        int rtpStart = isControlResend ? 4 : 0;
        if (pkt.Length <= rtpStart + 12) return;

        byte payloadType = (byte)(pkt[rtpStart + 1] & 0x7F);
        if (!isControlResend && payloadType != 0x60 && payloadType != 0x56) return;

        ushort seqnum = BinaryPrimitives.ReadUInt16BigEndian(pkt.Slice(rtpStart + 2, 2));
        int payloadOffset = rtpStart + 12;
        int payloadLen = pkt.Length - payloadOffset;
        if (payloadLen <= 0) return;

        ReadOnlySpan<byte> payload = pkt.Slice(payloadOffset, payloadLen);

        // Skip Apple's 4-byte AAC-ELD silent/no-data marker (0x00 0x68 0x34 0x00)
        if (payloadLen == 4 &&
            payload[0] == 0x00 && payload[1] == 0x68 &&
            payload[2] == 0x34 && payload[3] == 0x00)
        {
            return;
        }

        lock (_decodeLock)
        {
            // Deduplicate triple-transmitted AAC-ELD RTP packets!
            int slot = seqnum & 0xFF;
            if (_seenSeqRing[slot] == seqnum)
                return;
            _seenSeqRing[slot] = seqnum;

            if (_decryptScratch.Length < payloadLen)
                _decryptScratch = new byte[Math.Max(4096, payloadLen)];

            Span<byte> decrypted = _decryptScratch.AsSpan(0, payloadLen);
            if (_encrypted && _cachedAes != null)
                StreamCrypto.DecryptAudioPacket(_cachedAes, _aesIv, payload, decrypted);
            else
                payload.CopyTo(decrypted);

            if (!_loggedFirstPacket)
            {
                _loggedFirstPacket = true;
                AirProLogger.Info("Audio", $"First {CodecType} RTP packet received (seq={seqnum}, len={payloadLen}B, decryptedHead={Convert.ToHexString(decrypted[..Math.Min(6, payloadLen)])}).");
            }

            if (_decoder != null)
            {
                var pcm = _decoder.DecodeToReusable(decrypted);
                if (!pcm.IsEmpty)
                {
                    PcmFrameDecoded?.Invoke(pcm);
                }
            }
        }
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        try { _dataUdp?.Close(); _dataUdp?.Dispose(); } catch { }
        try { _controlUdp?.Close(); _controlUdp?.Dispose(); } catch { }
        _dataUdp = null;
        _controlUdp = null;
        lock (_decodeLock)
        {
            _decoder?.Dispose();
            _decoder = null;
            _cachedAes?.Dispose();
            _cachedAes = null;
        }
        _cts?.Dispose();
        _cts = null;
    }

    public void Dispose() => Stop();
}
