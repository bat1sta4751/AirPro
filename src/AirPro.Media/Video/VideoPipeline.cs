using System.Collections.Concurrent;
using AirPro.Core.Config;
using AirPro.Core.Diagnostics;
using AirPro.Core.Media;
using AirPro.Core.Protocol;

namespace AirPro.Media.Video;

/// <summary>
/// Unified ultra-smooth, low-latency video decoding and rendering pipeline.
/// Runs on a dedicated AboveNormal-priority worker thread that decodes 100% of compressed NALUs
/// in strict order (preventing P-frame reference corruption) while using non-blocking DWM Flip-Model
/// catch-up presentation so Wi-Fi bursts or UI interactions never cause stuttering or frame drops.
/// </summary>
public sealed class VideoPipeline : IDisposable
{
    private readonly record struct QueuedItem(VideoFormatEventArgs? Format, VideoFrameEventArgs? Frame);

    private readonly D3D11VideoRenderer _renderer = new();
    private readonly MfVideoDecoder _mfDecoder = new();
    private readonly FfmpegVideoDecoder _ffmpegDecoder = new();

    private readonly BlockingCollection<QueuedItem> _queue = new(new ConcurrentQueue<QueuedItem>());
    private readonly StreamStatsTracker _stats;
    private readonly Action<Vortice.Direct3D11.ID3D11Texture2D, int, int, int> _onGpuTextureCallback;
    private readonly Action<DecodedNv12Frame> _onCpuNv12Callback;
    private AirProSettings _settings;

    private Thread? _workerThread;
    private CancellationTokenSource? _cts;
    private bool _useFfmpegActive;
    private bool _currentPresentImmediately;
    private int _mfConsecutiveFailures;
    private bool _loggedFirstRendered;
    private VideoFormatEventArgs? _lastFormat;
    private byte[] _lastCodecConfig = Array.Empty<byte>();
    private DecoderEnginePreference _lastEnginePref;
    private bool _lastLowLatency;
    private bool _disposed;

    public D3D11VideoRenderer Renderer => _renderer;

    public VideoPipeline(AirProSettings settings, StreamStatsTracker stats)
    {
        _settings = settings;
        _stats = stats;
        _renderer.EnableVSync = settings.EnableVSync;
        _renderer.LowLatencyMode = settings.LowLatencyMode;
        _onGpuTextureCallback = HandleGpuTextureRendered;
        _onCpuNv12Callback = HandleCpuNv12Rendered;
    }

    private void HandleGpuTextureRendered(Vortice.Direct3D11.ID3D11Texture2D tex, int subIdx, int w, int h)
    {
        if (!_loggedFirstRendered)
        {
            _loggedFirstRendered = true;
            AirProLogger.Info("VideoPipeline", $"First GPU hardware frame rendered ({w}x{h} via {_stats.ActiveDecoderName}).");
        }
        _renderer.PresentGpuTexture(tex, subIdx, w, h, _currentPresentImmediately);
    }

    private void HandleCpuNv12Rendered(DecodedNv12Frame nv12)
    {
        if (!_loggedFirstRendered)
        {
            _loggedFirstRendered = true;
            AirProLogger.Info("VideoPipeline", $"First frame rendered ({nv12.Width}x{nv12.Height} via {_stats.ActiveDecoderName}).");
        }
        _renderer.PresentCpuNv12(nv12, _currentPresentImmediately);
    }

    public bool AttachWindow(nint hwnd, int width, int height)
    {
        bool ok = _renderer.Initialize(hwnd, width, height);
        if (ok && _workerThread == null)
        {
            StartWorker();
        }
        return ok;
    }

    public void UpdateSettings(AirProSettings settings)
    {
        _settings = settings;
        _renderer.EnableVSync = settings.EnableVSync;
        _renderer.LowLatencyMode = settings.LowLatencyMode;
    }

    public void ResizeViewport(int width, int height)
    {
        _renderer.Resize(width, height);
    }

    public void OnVideoFormatChanged(VideoFormatEventArgs format)
    {
        if (_disposed) return;
        try { _queue.Add(new QueuedItem(format, null)); }
        catch (InvalidOperationException) { }
    }

    public void OnVideoFrameReceived(VideoFrameEventArgs frame)
    {
        if (_disposed)
        {
            frame.Release();
            return;
        }

        // CRITICAL: Never drop compressed H.264/HEVC P-frames before decoding — dropping a single
        // compressed packet corrupts the reference picture chain for the rest of the GOP (2–5s).
        // Instead, decode 100% of frames in order and let the renderer catch up via Present(0) or
        // skip only redundant GPU blits if a severe Wi-Fi burst backs up >= 4 frames.
        try
        {
            _queue.Add(new QueuedItem(null, frame));
        }
        catch (InvalidOperationException)
        {
            frame.Release();
        }
    }

    public void ResetSession()
    {
        while (_queue.TryTake(out var item))
        {
            item.Frame?.Release();
        }
        _lastFormat = null;
        _lastCodecConfig = Array.Empty<byte>();
        _mfConsecutiveFailures = 0;
        _loggedFirstRendered = false;
    }

    private void StartWorker()
    {
        _cts = new CancellationTokenSource();
        _workerThread = new Thread(() => WorkerLoop(_cts.Token))
        {
            Name = "AirPro-VideoDecodePresent",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal
        };
        _workerThread.Start();
    }

    private void WorkerLoop(CancellationToken ct)
    {
        try
        {
            foreach (var item in _queue.GetConsumingEnumerable(ct))
            {
                if (item.Format != null)
                {
                    ConfigureDecoders(item.Format);
                }
                else if (item.Frame != null)
                {
                    try
                    {
                        ProcessFrame(item.Frame);
                    }
                    finally
                    {
                        item.Frame.Release();
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AirProLogger.Error("VideoPipeline", $"Video worker crashed: {ex.Message}");
        }
    }

    private void ConfigureDecoders(VideoFormatEventArgs fmt)
    {
        // Skip tearing down and recreating the hardware decoder if format & settings are unchanged
        bool decoderReady = (!_useFfmpegActive && _mfDecoder.IsInitialized) ||
                            (_useFfmpegActive && _ffmpegDecoder.IsInitialized);
        if (decoderReady &&
            _lastFormat != null &&
            fmt.Codec == _lastFormat.Codec &&
            fmt.Width == _lastFormat.Width &&
            fmt.Height == _lastFormat.Height &&
            _settings.DecoderEngine == _lastEnginePref &&
            _settings.LowLatencyMode == _lastLowLatency &&
            fmt.AnnexBCodecConfig.AsSpan().SequenceEqual(_lastCodecConfig))
        {
            return;
        }

        _lastFormat = fmt;
        _lastCodecConfig = fmt.AnnexBCodecConfig;
        _lastEnginePref = _settings.DecoderEngine;
        _lastLowLatency = _settings.LowLatencyMode;
        _mfConsecutiveFailures = 0;
        _useFfmpegActive = false;

        bool preferFfmpeg = _settings.DecoderEngine == DecoderEnginePreference.FfmpegSoftware;

        if (!preferFfmpeg && _renderer.Device != null)
        {
            if (_mfDecoder.Initialize(_renderer.Device, fmt.Codec, fmt.Width, fmt.Height, fmt.AnnexBCodecConfig, _settings.LowLatencyMode))
            {
                _stats.ActiveDecoderName = _mfDecoder.DecoderName;
                return;
            }
        }

        if (_settings.DecoderEngine != DecoderEnginePreference.MediaFoundationHardware)
        {
            if (_ffmpegDecoder.Initialize(fmt.Codec, fmt.AnnexBCodecConfig))
            {
                _useFfmpegActive = true;
                _stats.ActiveDecoderName = $"FFmpeg ({fmt.Codec})";
                return;
            }
        }

        // Last resort: try Media Foundation even if FFmpeg was preferred but unavailable
        if (preferFfmpeg && _renderer.Device != null &&
            _mfDecoder.Initialize(_renderer.Device, fmt.Codec, fmt.Width, fmt.Height, fmt.AnnexBCodecConfig, _settings.LowLatencyMode))
        {
            _stats.ActiveDecoderName = _mfDecoder.DecoderName;
        }
    }

    private void ProcessFrame(VideoFrameEventArgs frame)
    {
        int queuedBehind = _queue.Count;
        bool presentImmediately = queuedBehind > 0;
        _currentPresentImmediately = presentImmediately;
        // Only skip GPU presentation if a heavy Wi-Fi burst piled up >= 4 frames behind this one;
        // the frame is STILL decoded so H.264/HEVC reference pictures remain 100% intact!
        bool skipPresent = queuedBehind >= 4;

        if (!_useFfmpegActive && _mfDecoder.IsInitialized)
        {
            long ts100Ns = (long)(frame.TimestampNtp >> 16) * 152;
            bool ok = _mfDecoder.DecodeAndRender(
                frame.AnnexBData,
                frame.Length,
                ts100Ns,
                _onGpuTextureCallback,
                _onCpuNv12Callback,
                skipPresent);

            if (skipPresent && ok)
                _stats.RecordDroppedFrame();

            if (ok)
            {
                _mfConsecutiveFailures = 0;
                return;
            }

            _mfConsecutiveFailures++;
            if (_mfConsecutiveFailures >= 6 && _lastFormat != null &&
                _settings.DecoderEngine == DecoderEnginePreference.AutoHardware &&
                _ffmpegDecoder.Initialize(_lastFormat.Codec, _lastFormat.AnnexBCodecConfig))
            {
                AirProLogger.Warn("VideoPipeline", "Switching to FFmpeg fallback decoder after Media Foundation errors.");
                _useFfmpegActive = true;
                _stats.ActiveDecoderName = $"FFmpeg Fallback ({_lastFormat.Codec})";
            }
        }

        if (_useFfmpegActive && _ffmpegDecoder.IsInitialized)
        {
            var nv12 = _ffmpegDecoder.Decode(frame.AnnexBData, frame.Length);
            if (nv12 != null)
            {
                if (skipPresent)
                {
                    _stats.RecordDroppedFrame();
                    return;
                }

                if (!_loggedFirstRendered)
                {
                    _loggedFirstRendered = true;
                    AirProLogger.Info("VideoPipeline", $"First FFmpeg frame rendered ({nv12.Width}x{nv12.Height} via {_stats.ActiveDecoderName}).");
                }
                _renderer.PresentCpuNv12(nv12, presentImmediately);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _queue.CompleteAdding(); } catch { }
        try { _cts?.Cancel(); } catch { }
        try { _workerThread?.Join(800); } catch { }
        while (_queue.TryTake(out var item))
        {
            item.Frame?.Release();
        }
        _mfDecoder.Dispose();
        _ffmpegDecoder.Dispose();
        _renderer.Dispose();
        _queue.Dispose();
        _cts?.Dispose();
    }
}
