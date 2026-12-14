using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using AirPro.Core.Crypto;
using AirPro.Core.Diagnostics;
using AirPro.Core.Media;

namespace AirPro.Core.Protocol;

public sealed record VideoFormatEventArgs(
    int Width,
    int Height,
    VideoCodecType Codec,
    byte[] AnnexBCodecConfig);

/// <summary>
/// Represents a decrypted Annex-B video frame backed by a pooled buffer.
/// Consumers MUST call Release() after decoding to return the buffer to ArrayPool.
/// </summary>
public sealed class VideoFrameEventArgs
{
    private byte[]? _pooledBuffer;

    public byte[] AnnexBData => _pooledBuffer ?? Array.Empty<byte>();
    public int Length { get; }
    public ulong TimestampNtp { get; }
    public int DisplayWidth { get; }
    public int DisplayHeight { get; }
    public VideoCodecType Codec { get; }
    public bool IsKeyFrame { get; }
    private readonly bool _isPooled;

    public VideoFrameEventArgs(
        byte[] buffer,
        int length,
        ulong timestampNtp,
        int displayWidth,
        int displayHeight,
        VideoCodecType codec,
        bool isKeyFrame,
        bool isPooled = false)
    {
        _pooledBuffer = buffer;
        Length = length;
        TimestampNtp = timestampNtp;
        DisplayWidth = displayWidth;
        DisplayHeight = displayHeight;
        Codec = codec;
        IsKeyFrame = isKeyFrame;
        _isPooled = isPooled;
    }

    public void Release()
    {
        if (!_isPooled) return;
        var buf = Interlocked.Exchange(ref _pooledBuffer, null);
        if (buf != null)
            ArrayPool<byte>.Shared.Return(buf);
    }
}

/// <summary>
/// High-throughput, zero-GC-pressure TCP AirPlay Mirroring video receiver.
/// Uses ArrayPool buffers, persistent watchdog timeout (zero per-frame timers),
/// continuous AES-128-CTR decryption, and Apple hvc1/hvcC + avcC parsing.
/// </summary>
public sealed class MirrorStreamReceiver : IDisposable
{
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;
    private AesCtrCipher? _cipher;
    private byte[] _aesKey = Array.Empty<byte>();
    private ulong _streamConnectionId;
    private int _disconnectTimeoutSeconds = 12;
    private IPAddress? _expectedClientAddress;

    private int _currentWidth;
    private int _currentHeight;
    private VideoCodecType _currentCodec = VideoCodecType.H264;
    private byte[] _lastCodecConfig = Array.Empty<byte>();
    private byte[] _pendingSpsPps = Array.Empty<byte>();
    private bool _loggedFirstValidFrame;
    private int _invalidDecryptWarnings;
    private long _lastPacketTicks;

    public int Port { get; private set; }
    public bool HasActiveStream { get; private set; }

    public event Action<VideoFormatEventArgs>? VideoFormatChanged;
    public event Action<VideoFrameEventArgs>? VideoFrameReceived;
    public event Action<string>? StreamDisconnected;

    public int Start(int preferredPort, byte[] aesKey16, ulong streamConnectionId, int disconnectTimeoutSeconds, IPAddress? expectedClientAddress = null)
    {
        Stop();
        _aesKey = aesKey16;
        _streamConnectionId = streamConnectionId;
        _disconnectTimeoutSeconds = Math.Clamp(disconnectTimeoutSeconds, 4, 60);
        _expectedClientAddress = expectedClientAddress != null
            ? (expectedClientAddress.IsIPv4MappedToIPv6 ? expectedClientAddress.MapToIPv4() : expectedClientAddress)
            : null;
        _currentWidth = 0;
        _currentHeight = 0;
        _lastCodecConfig = Array.Empty<byte>();
        _pendingSpsPps = Array.Empty<byte>();
        _loggedFirstValidFrame = false;
        _invalidDecryptWarnings = 0;

        try
        {
            _listener = new TcpListener(IPAddress.Any, preferredPort);
            _listener.Start();
        }
        catch
        {
            _listener = new TcpListener(IPAddress.Any, 0);
            _listener.Start();
        }

        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _cts = new CancellationTokenSource();
        _acceptTask = AcceptLoopAsync(_listener, _cts.Token);
        AirProLogger.Info("Video", $"Mirror video listener ready on TCP port {Port} (connId={streamConnectionId}).");
        return Port;
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                using var client = await listener.AcceptTcpClientAsync(ct);
                var remoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
                if (remoteIp != null && remoteIp.IsIPv4MappedToIPv6)
                    remoteIp = remoteIp.MapToIPv4();

                if (_expectedClientAddress != null && (remoteIp == null || !remoteIp.Equals(_expectedClientAddress)))
                {
                    AirProLogger.Warn("Video", $"Rejected unexpected mirror video connection from {remoteIp} (expected {_expectedClientAddress}).");
                    continue;
                }

                client.NoDelay = true;
                client.ReceiveBufferSize = 4 * 1024 * 1024; // 4MB kernel buffer absorbs Wi-Fi bursts cleanly
                AirProLogger.Info("Video", $"iPhone mirror video stream connected from {client.Client.RemoteEndPoint}.");

                HasActiveStream = true;
                Interlocked.Exchange(ref _lastPacketTicks, Environment.TickCount64);
                _cipher?.Dispose();
                _cipher = StreamCrypto.CreateMirrorVideoCipher(_aesKey, _streamConnectionId);

                using var streamCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var watchdog = WatchdogLoopAsync(client, streamCts);

                try
                {
                    await ReceiveStreamLoopAsync(client, streamCts.Token);
                }
                finally
                {
                    streamCts.Cancel();
                    try { await watchdog; } catch { }
                }

                HasActiveStream = false;
                AirProLogger.Info("Video", "Mirror video stream ended.");
                StreamDisconnected?.Invoke("Video TCP stream closed");
                break;
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            HasActiveStream = false;
            AirProLogger.Warn("Video", $"Mirror video loop terminated: {ex.Message}");
            StreamDisconnected?.Invoke(ex.Message);
        }
    }

    private async Task WatchdogLoopAsync(TcpClient client, CancellationTokenSource streamCts)
    {
        long timeoutMs = _disconnectTimeoutSeconds * 1000L;
        while (!streamCts.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(2000, streamCts.Token);
            }
            catch (OperationCanceledException) { return; }

            long elapsed = Environment.TickCount64 - Interlocked.Read(ref _lastPacketTicks);
            if (elapsed >= timeoutMs)
            {
                AirProLogger.Warn("Video", $"No mirror video packets for {_disconnectTimeoutSeconds}s — treating as disconnected.");
                try { client.Close(); } catch { }
                streamCts.Cancel();
                return;
            }
        }
    }

    private async Task ReceiveStreamLoopAsync(TcpClient client, CancellationToken ct)
    {
        var stream = client.GetStream();
        byte[] header = new byte[128];

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await RtspCodec.ReadExactAsync(stream, header, ct);
            }
            catch (EndOfStreamException) { return; }
            catch (OperationCanceledException) { return; }
            catch (IOException) { return; }
            catch (ObjectDisposedException) { return; }

            Interlocked.Exchange(ref _lastPacketTicks, Environment.TickCount64);

            uint payloadSize = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0, 4));
            byte packetType = header[4];
            byte packetSubFlags = header[5];
            byte packetOption = header[6];
            ulong timestampNtp = BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(8, 8));

            float widthSource = BinaryPrimitives.ReadSingleLittleEndian(header.AsSpan(40, 4));
            float heightSource = BinaryPrimitives.ReadSingleLittleEndian(header.AsSpan(44, 4));
            float widthDisplay = BinaryPrimitives.ReadSingleLittleEndian(header.AsSpan(56, 4));
            float heightDisplay = BinaryPrimitives.ReadSingleLittleEndian(header.AsSpan(60, 4));

            if (payloadSize > 16 * 1024 * 1024)
            {
                AirProLogger.Error("Video", $"Invalid mirror payload size: {payloadSize}");
                return;
            }

            if (packetType == 0x01)
            {
                byte[] configPayload = payloadSize > 0 ? new byte[payloadSize] : Array.Empty<byte>();
                if (payloadSize > 0)
                    await RtspCodec.ReadExactAsync(stream, configPayload, ct);

                if (packetOption is 0x56 or 0x5E)
                    AirProLogger.Debug("Video", "iPhone paused video stream (sleep/lock).");

                HandleCodecConfig(configPayload, (int)Math.Round(widthDisplay), (int)Math.Round(heightDisplay),
                    (int)Math.Round(widthSource), (int)Math.Round(heightSource));
            }
            else if (packetType == 0x00)
            {
                if (payloadSize < 4 || _cipher == null)
                {
                    if (payloadSize > 0)
                    {
                        byte[] discard = ArrayPool<byte>.Shared.Rent((int)payloadSize);
                        try { await RtspCodec.ReadExactAsync(stream, discard.AsMemory(0, (int)payloadSize), ct); }
                        finally { ArrayPool<byte>.Shared.Return(discard); }
                    }
                    continue;
                }

                int spsLen = _pendingSpsPps.Length;
                int totalLen = spsLen + (int)payloadSize;
                byte[] pooled = ArrayPool<byte>.Shared.Rent(totalLen);
                bool handedOff = false;

                try
                {
                    if (spsLen > 0)
                        Buffer.BlockCopy(_pendingSpsPps, 0, pooled, 0, spsLen);

                    await RtspCodec.ReadExactAsync(stream, pooled.AsMemory(spsLen, (int)payloadSize), ct);

                    var frameSpan = pooled.AsSpan(spsLen, (int)payloadSize);
                    _cipher.ProcessInPlace(frameSpan);
                    bool validNalus = ConvertLengthPrefixedToAnnexB(frameSpan, _currentCodec, out bool nalIsKeyFrame);
                    if (!validNalus)
                    {
                        if (_invalidDecryptWarnings++ < 5)
                            AirProLogger.Warn("Video", $"NALU validation failed on decrypted packet (size={payloadSize}, flags=0x{packetSubFlags:X2}).");
                        continue;
                    }

                    if (spsLen > 0)
                        _pendingSpsPps = Array.Empty<byte>();

                    bool isKeyFrame = nalIsKeyFrame || packetSubFlags == 0x10;
                    if (!_loggedFirstValidFrame)
                    {
                        _loggedFirstValidFrame = true;
                        AirProLogger.Info("Video", $"First valid decrypted {_currentCodec} frame received ({payloadSize}B, KeyFrame={isKeyFrame}, {_currentWidth}x{_currentHeight}).");
                    }

                    int hdrW = (int)Math.Round(widthDisplay);
                    int hdrH = (int)Math.Round(heightDisplay);
                    if (hdrW > 64 && hdrH > 64 && hdrW <= 7680 && hdrH <= 7680 &&
                        (hdrW != _currentWidth || hdrH != _currentHeight))
                    {
                        bool wasLandscape = _currentWidth > _currentHeight;
                        bool isLandscape = hdrW > hdrH;
                        if (_currentWidth == 0 || wasLandscape != isLandscape ||
                            Math.Abs(hdrW - _currentWidth) > 16 || Math.Abs(hdrH - _currentHeight) > 16)
                        {
                            _currentWidth = hdrW;
                            _currentHeight = hdrH;
                            AirProLogger.Info("Video", $"Orientation/resolution update from header: {_currentWidth}x{_currentHeight}");
                            VideoFormatChanged?.Invoke(new VideoFormatEventArgs(_currentWidth, _currentHeight, _currentCodec, _lastCodecConfig));
                        }
                    }

                    var frameArgs = new VideoFrameEventArgs(
                        pooled,
                        totalLen,
                        timestampNtp,
                        _currentWidth,
                        _currentHeight,
                        _currentCodec,
                        isKeyFrame,
                        isPooled: true);

                    var handler = VideoFrameReceived;
                    if (handler != null)
                    {
                        handedOff = true;
                        handler(frameArgs);
                    }
                }
                finally
                {
                    if (!handedOff)
                        ArrayPool<byte>.Shared.Return(pooled);
                }
            }
            else if (payloadSize > 0)
            {
                // Discard heartbeat / streaming report payload without heap churn
                byte[] discard = ArrayPool<byte>.Shared.Rent((int)payloadSize);
                try { await RtspCodec.ReadExactAsync(stream, discard.AsMemory(0, (int)payloadSize), ct); }
                finally { ArrayPool<byte>.Shared.Return(discard); }
            }
        }
    }

    private void HandleCodecConfig(byte[] config, int hdrWidth, int hdrHeight, int srcWidth, int srcHeight)
    {
        if (config.Length == 0)
        {
            AirProLogger.Warn("Video", "Empty codec config packet received.");
            return;
        }

        VideoCodecType codec;
        byte[] annexB;
        int parsedW = 0, parsedH = 0;

        if (TryParseAppleHvc1OrHvcc(config, out annexB, out parsedW, out parsedH))
        {
            codec = VideoCodecType.Hevc;
        }
        else if (TryParseAvcc(config, out annexB, out parsedW, out parsedH))
        {
            codec = VideoCodecType.H264;
        }
        else
        {
            AirProLogger.Warn("Video", $"Unrecognized codec config ({config.Length}B, head={BitConverter.ToString(config, 0, Math.Min(16, config.Length))}).");
            return;
        }

        int finalW = parsedW > 0 ? parsedW : (hdrWidth > 0 ? hdrWidth : srcWidth);
        int finalH = parsedH > 0 ? parsedH : (hdrHeight > 0 ? hdrHeight : srcHeight);
        if (finalW <= 0 || finalH <= 0)
        {
            finalW = 1080;
            finalH = 1920;
        }

        bool unchanged = codec == _currentCodec &&
                         finalW == _currentWidth &&
                         finalH == _currentHeight &&
                         annexB.AsSpan().SequenceEqual(_lastCodecConfig);

        _currentCodec = codec;
        _currentWidth = finalW;
        _currentHeight = finalH;
        _lastCodecConfig = annexB;
        _pendingSpsPps = annexB;

        if (unchanged)
        {
            // iOS periodically resends identical SPS/PPS/VPS (e.g. on unlock/resume) — don't tear down hardware decoder!
            return;
        }

        AirProLogger.Info("Video", $"Codec config: {codec} {finalW}x{finalH} (SPS={parsedW}x{parsedH}, Header={hdrWidth}x{hdrHeight}, {annexB.Length}B)");
        VideoFormatChanged?.Invoke(new VideoFormatEventArgs(finalW, finalH, codec, annexB));
    }

    private static bool TryParseAppleHvc1OrHvcc(byte[] data, out byte[] annexB, out int width, out int height)
    {
        annexB = Array.Empty<byte>();
        width = 0;
        height = 0;

        if (data.Length > 32 && data[4] == (byte)'h' && data[5] == (byte)'v' && data[6] == (byte)'c' && data[7] == (byte)'1')
        {
            for (int i = 8; i + 27 < data.Length; i++)
            {
                if (data[i] == (byte)'h' && data[i + 1] == (byte)'v' && data[i + 2] == (byte)'c' && data[i + 3] == (byte)'C')
                {
                    if (TryParseRawHvcc(data.AsSpan(i + 4), out annexB, out width, out height))
                        return true;
                }
            }

            if (data.Length > 0x75 + 15)
            {
                if (TryParseHvccArrays(data.AsSpan(0x75), 3, out annexB, out width, out height))
                    return true;
            }
            return false;
        }

        if (data.Length >= 25 && data[0] == 1)
            return TryParseRawHvcc(data, out annexB, out width, out height);

        return false;
    }

    private static bool TryParseRawHvcc(ReadOnlySpan<byte> hvcc, out byte[] annexB, out int width, out int height)
    {
        annexB = Array.Empty<byte>();
        width = 0;
        height = 0;
        if (hvcc.Length < 25 || hvcc[0] != 1) return false;
        int numArrays = hvcc[22];
        if (numArrays == 0 || numArrays > 16) return false;
        return TryParseHvccArrays(hvcc[23..], numArrays, out annexB, out width, out height);
    }

    private static bool TryParseHvccArrays(ReadOnlySpan<byte> arrays, int numArrays, out byte[] annexB, out int width, out int height)
    {
        annexB = Array.Empty<byte>();
        width = 0;
        height = 0;

        try
        {
            int pos = 0;
            bool sawVpsOrSps = false;
            using var ms = new MemoryStream(arrays.Length + 64);

            for (int a = 0; a < numArrays; a++)
            {
                if (pos + 3 > arrays.Length) return false;
                int nalType = arrays[pos++] & 0x3F;
                int numNalus = BinaryPrimitives.ReadUInt16BigEndian(arrays.Slice(pos, 2));
                pos += 2;
                if (numNalus > 32) return false;

                for (int n = 0; n < numNalus; n++)
                {
                    if (pos + 2 > arrays.Length) return false;
                    int len = BinaryPrimitives.ReadUInt16BigEndian(arrays.Slice(pos, 2));
                    pos += 2;
                    if (len <= 0 || pos + len > arrays.Length) return false;

                    if (nalType == 32) sawVpsOrSps = true;
                    if (nalType == 33)
                    {
                        sawVpsOrSps = true;
                        VideoSpsParser.TryParseHevcSps(arrays.Slice(pos, len), out width, out height);
                    }

                    WriteStartCode(ms);
                    ms.Write(arrays.Slice(pos, len));
                    pos += len;
                }
            }

            if (!sawVpsOrSps) return false;
            annexB = ms.ToArray();
            return annexB.Length > 4;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryParseAvcc(byte[] avcc, out byte[] annexB, out int width, out int height)
    {
        annexB = Array.Empty<byte>();
        width = 0;
        height = 0;
        if (avcc.Length < 8 || avcc[0] != 1) return false;
        if ((avcc[5] & 0xE0) != 0xE0) return false;

        try
        {
            int pos = 5;
            int spsCount = avcc[pos++] & 0x1F;
            if (spsCount == 0 || spsCount > 16) return false;

            using var ms = new MemoryStream(avcc.Length + 32);
            for (int i = 0; i < spsCount; i++)
            {
                if (pos + 2 > avcc.Length) return false;
                int len = BinaryPrimitives.ReadUInt16BigEndian(avcc.AsSpan(pos, 2));
                pos += 2;
                if (len <= 0 || pos + len > avcc.Length) return false;

                if (i == 0)
                {
                    if ((avcc[pos] & 0x1F) != 7) return false;
                    VideoSpsParser.TryParseH264Sps(avcc.AsSpan(pos, len), out width, out height);
                }

                WriteStartCode(ms);
                ms.Write(avcc, pos, len);
                pos += len;
            }

            if (pos < avcc.Length)
            {
                int ppsCount = avcc[pos++];
                for (int i = 0; i < ppsCount; i++)
                {
                    if (pos + 2 > avcc.Length) break;
                    int len = BinaryPrimitives.ReadUInt16BigEndian(avcc.AsSpan(pos, 2));
                    pos += 2;
                    if (len <= 0 || pos + len > avcc.Length) break;
                    WriteStartCode(ms);
                    ms.Write(avcc, pos, len);
                    pos += len;
                }
            }

            annexB = ms.ToArray();
            return annexB.Length > 4;
        }
        catch
        {
            return false;
        }
    }

    private static void WriteStartCode(MemoryStream ms)
    {
        ms.WriteByte(0);
        ms.WriteByte(0);
        ms.WriteByte(0);
        ms.WriteByte(1);
    }

    public static bool ConvertLengthPrefixedToAnnexB(Span<byte> data, VideoCodecType codec, out bool isKeyFrame)
    {
        isKeyFrame = false;
        int pos = 0;
        int count = 0;

        while (pos + 4 <= data.Length)
        {
            uint rawNalLen = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4));
            if (rawNalLen == 0 || rawNalLen > (uint)(data.Length - pos - 4))
                return false;
            int nalLen = (int)rawNalLen;

            data[pos] = 0;
            data[pos + 1] = 0;
            data[pos + 2] = 0;
            data[pos + 3] = 1;

            byte firstNalByte = data[pos + 4];
            if ((firstNalByte & 0x80) != 0)
                return false;

            if (codec == VideoCodecType.Hevc)
            {
                int nalType = (firstNalByte >> 1) & 0x3F;
                if (nalType is 19 or 20 or 21) isKeyFrame = true;
            }
            else
            {
                int nalType = firstNalByte & 0x1F;
                if (nalType == 5) isKeyFrame = true;
            }

            pos += 4 + nalLen;
            count++;
        }

        return count > 0 && pos == data.Length;
    }

    public void Stop()
    {
        HasActiveStream = false;
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        _listener = null;
        _cipher?.Dispose();
        _cipher = null;
        _cts?.Dispose();
        _cts = null;
    }

    public void Dispose() => Stop();
}
