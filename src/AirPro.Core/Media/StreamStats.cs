using System.Diagnostics;

namespace AirPro.Core.Media;

public enum VideoCodecType
{
    Unknown,
    H264,
    Hevc
}

public enum AudioCodecType
{
    None,
    Pcm,
    Alac,
    AacLc,
    AacEld
}

public sealed class StreamStatsSnapshot
{
    public bool IsConnected { get; init; }
    public string ClientName { get; init; } = "";
    public string ClientModel { get; init; } = "";
    public string ClientAddress { get; init; } = "";
    public int VideoWidth { get; init; }
    public int VideoHeight { get; init; }
    public bool IsLandscape => VideoWidth > VideoHeight;
    public VideoCodecType VideoCodec { get; init; }
    public AudioCodecType AudioCodec { get; init; }
    public string ActiveDecoderName { get; init; } = "";
    public double CurrentFps { get; init; }
    public double BitrateMbps { get; init; }
    public long TotalVideoFrames { get; init; }
    public long DroppedVideoFrames { get; init; }
    public long TotalAudioPackets { get; init; }
    public TimeSpan SessionDuration { get; init; }
}

public sealed class StreamStatsTracker
{
    private static readonly long HalfSecondTicks = Stopwatch.Frequency / 2;

    private readonly object _lock = new();
    private long _windowBytes;
    private int _windowFrames;
    private long _totalFrames;
    private long _droppedFrames;
    private long _totalAudioPackets;
    private long _windowStartTicks = Stopwatch.GetTimestamp();
    private long _sessionStartTicks = Stopwatch.GetTimestamp();

    private double _lastFps;
    private double _lastBitrateMbps;

    public bool IsConnected { get; private set; }
    public string ClientName { get; private set; } = "";
    public string ClientModel { get; private set; } = "";
    public string ClientAddress { get; private set; } = "";
    public int VideoWidth { get; private set; }
    public int VideoHeight { get; private set; }
    public VideoCodecType VideoCodec { get; private set; } = VideoCodecType.Unknown;
    public AudioCodecType AudioCodec { get; private set; } = AudioCodecType.None;
    public string ActiveDecoderName { get; set; } = "D3D11 Hardware";

    public void BeginSession(string clientName, string clientModel, string clientAddress)
    {
        lock (_lock)
        {
            long now = Stopwatch.GetTimestamp();
            IsConnected = true;
            ClientName = clientName;
            ClientModel = clientModel;
            ClientAddress = clientAddress;
            _sessionStartTicks = now;
            _windowStartTicks = now;
            _windowBytes = 0;
            _windowFrames = 0;
            _totalFrames = 0;
            _droppedFrames = 0;
            _totalAudioPackets = 0;
            _lastFps = 0;
            _lastBitrateMbps = 0;
        }
    }

    public void EndSession()
    {
        lock (_lock)
        {
            IsConnected = false;
            VideoWidth = 0;
            VideoHeight = 0;
            _lastFps = 0;
            _lastBitrateMbps = 0;
        }
    }

    public void UpdateVideoFormat(int width, int height, VideoCodecType codec)
    {
        lock (_lock)
        {
            VideoWidth = width;
            VideoHeight = height;
            VideoCodec = codec;
        }
    }

    public void UpdateAudioCodec(AudioCodecType codec)
    {
        lock (_lock)
        {
            AudioCodec = codec;
        }
    }

    public void RecordVideoFrame(int byteCount)
    {
        long now = Stopwatch.GetTimestamp();
        lock (_lock)
        {
            _totalFrames++;
            _windowFrames++;
            _windowBytes += byteCount;

            long elapsedTicks = now - _windowStartTicks;
            if (elapsedTicks >= HalfSecondTicks)
            {
                double elapsed = (double)elapsedTicks / Stopwatch.Frequency;
                _lastFps = _windowFrames / elapsed;
                _lastBitrateMbps = (_windowBytes * 8.0) / (elapsed * 1_000_000.0);
                _windowFrames = 0;
                _windowBytes = 0;
                _windowStartTicks = now;
            }
        }
    }

    public void RecordDroppedFrame()
    {
        Interlocked.Increment(ref _droppedFrames);
    }

    public void RecordAudioPacket()
    {
        Interlocked.Increment(ref _totalAudioPackets);
    }

    public StreamStatsSnapshot GetSnapshot()
    {
        long now = Stopwatch.GetTimestamp();
        lock (_lock)
        {
            double stale = (double)(now - _windowStartTicks) / Stopwatch.Frequency;
            return new StreamStatsSnapshot
            {
                IsConnected = IsConnected,
                ClientName = ClientName,
                ClientModel = ClientModel,
                ClientAddress = ClientAddress,
                VideoWidth = VideoWidth,
                VideoHeight = VideoHeight,
                VideoCodec = VideoCodec,
                AudioCodec = AudioCodec,
                ActiveDecoderName = ActiveDecoderName,
                CurrentFps = stale > 2.5 ? 0 : _lastFps,
                BitrateMbps = stale > 2.5 ? 0 : _lastBitrateMbps,
                TotalVideoFrames = _totalFrames,
                DroppedVideoFrames = Interlocked.Read(ref _droppedFrames),
                TotalAudioPackets = Interlocked.Read(ref _totalAudioPackets),
                SessionDuration = IsConnected ? Stopwatch.GetElapsedTime(_sessionStartTicks, now) : TimeSpan.Zero
            };
        }
    }
}
