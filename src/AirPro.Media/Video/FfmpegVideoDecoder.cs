using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using AirPro.Core.Diagnostics;
using AirPro.Core.Media;

namespace AirPro.Media.Video;

public sealed record DecodedNv12Frame(
    int Width,
    int Height,
    byte[] Nv12Data,
    int Stride);

/// <summary>
/// High-performance FFmpeg libavcodec video decoder (H.264 & H.265/HEVC) converting decoded
/// YUV420P/NV12 frames to packed NV12 for direct GPU D3D11VideoProcessor rendering.
/// Serves both as software fallback and for HEVC on PCs without Microsoft HEVC Extensions.
/// </summary>
public sealed unsafe class FfmpegVideoDecoder : IDisposable
{
    private nint _ctx;
    private FfmpegNative.AVPacket* _pkt;
    private FfmpegNative.AVFrame* _frame;
    private VideoCodecType _codecType = VideoCodecType.Unknown;
    private byte[] _nv12Scratch = Array.Empty<byte>();
    private byte[] _pendingConfig = Array.Empty<byte>();

    public bool IsInitialized => _ctx != nint.Zero;
    public VideoCodecType CodecType => _codecType;

    public bool Initialize(VideoCodecType codecType, byte[] annexBConfig)
    {
        Dispose();
        if (!FfmpegNative.EnsureLoaded())
            return false;

        int avId = codecType switch
        {
            VideoCodecType.H264 => FfmpegNative.AV_CODEC_ID_H264,
            VideoCodecType.Hevc => FfmpegNative.AV_CODEC_ID_HEVC,
            _ => 0
        };
        if (avId == 0) return false;

        nint codec = FfmpegNative.avcodec_find_decoder!(avId);
        if (codec == nint.Zero)
        {
            AirProLogger.Warn("FFmpegVideo", $"Decoder not found for {codecType}.");
            return false;
        }

        _ctx = FfmpegNative.avcodec_alloc_context3!(codec);
        if (_ctx == nint.Zero) return false;

        // Request low-delay decoding with multithreaded slice decoding
        FfmpegNative.av_opt_set_int!(_ctx, "threads", Math.Clamp(Environment.ProcessorCount / 2, 2, 8), 0);
        FfmpegNative.av_opt_set_int!(_ctx, "flags", 1 << 19, 0); // AV_CODEC_FLAG_LOW_DELAY

        int err = FfmpegNative.avcodec_open2!(_ctx, codec, nint.Zero);
        if (err < 0)
        {
            AirProLogger.Warn("FFmpegVideo", $"avcodec_open2 failed for {codecType}: {err}");
            Dispose();
            return false;
        }

        _pkt = FfmpegNative.av_packet_alloc!();
        _frame = FfmpegNative.av_frame_alloc!();
        _codecType = codecType;
        _pendingConfig = annexBConfig;

        AirProLogger.Info("FFmpegVideo", $"Initialized FFmpeg {codecType} decoder.");
        return true;
    }

    public DecodedNv12Frame? Decode(byte[] annexBFrame, int length)
    {
        if (_ctx == nint.Zero || _pkt == null || _frame == null || length <= 0)
            return null;

        byte[] input = annexBFrame;
        int inputLen = length;

        // Prepend VPS/SPS/PPS codec config on first frame or after format change
        if (_pendingConfig.Length > 0)
        {
            input = new byte[_pendingConfig.Length + length];
            Buffer.BlockCopy(_pendingConfig, 0, input, 0, _pendingConfig.Length);
            Buffer.BlockCopy(annexBFrame, 0, input, _pendingConfig.Length, length);
            inputLen = input.Length;
            _pendingConfig = Array.Empty<byte>();
        }

        fixed (byte* ptr = input)
        {
            _pkt->data = ptr;
            _pkt->size = inputLen;
            int sendErr = FfmpegNative.avcodec_send_packet!(_ctx, _pkt);
            _pkt->data = null;
            _pkt->size = 0;
            if (sendErr < 0) return null;
        }

        int recvErr = FfmpegNative.avcodec_receive_frame!(_ctx, _frame);
        if (recvErr < 0) return null;

        try
        {
            int w = _frame->width;
            int h = _frame->height;
            if (w <= 0 || h <= 0) return null;

            int stride = (w + 15) & ~15;
            int nv12Size = stride * h + stride * ((h + 1) / 2);
            if (_nv12Scratch.Length < nv12Size)
                _nv12Scratch = new byte[nv12Size];

            int fmt = _frame->format;
            if (fmt == FfmpegNative.AV_PIX_FMT_NV12)
            {
                fixed (byte* dstPtr = _nv12Scratch)
                {
                    byte* srcY = _frame->data0;
                    int lsY = _frame->linesize0;
                    if (lsY == stride)
                    {
                        long bytes = (long)stride * h;
                        Buffer.MemoryCopy(srcY, dstPtr, bytes, bytes);
                    }
                    else
                    {
                        for (int y = 0; y < h; y++)
                            Buffer.MemoryCopy(srcY + y * lsY, dstPtr + y * stride, stride, w);
                    }

                    byte* srcUV = _frame->data1;
                    int lsUV = _frame->linesize1;
                    byte* dstUV = dstPtr + stride * h;
                    int uvH = (h + 1) / 2;
                    if (lsUV == stride)
                    {
                        long bytes = (long)stride * uvH;
                        Buffer.MemoryCopy(srcUV, dstUV, bytes, bytes);
                    }
                    else
                    {
                        for (int y = 0; y < uvH; y++)
                            Buffer.MemoryCopy(srcUV + y * lsUV, dstUV + y * stride, stride, w);
                    }
                }
            }
            else if (fmt == FfmpegNative.AV_PIX_FMT_YUV420P)
            {
                fixed (byte* dstPtr = _nv12Scratch)
                {
                    byte* srcY = _frame->data0;
                    int lsY = _frame->linesize0;
                    if (lsY == stride)
                    {
                        long bytes = (long)stride * h;
                        Buffer.MemoryCopy(srcY, dstPtr, bytes, bytes);
                    }
                    else
                    {
                        for (int y = 0; y < h; y++)
                            Buffer.MemoryCopy(srcY + y * lsY, dstPtr + y * stride, stride, w);
                    }

                    // SIMD-accelerated U + V -> NV12 interleaved UV plane
                    byte* srcU = _frame->data1;
                    byte* srcV = _frame->data2;
                    int lsU = _frame->linesize1;
                    int lsV = _frame->linesize2;
                    int uvOff = stride * h;
                    int uvH = h / 2;
                    int uvW = w / 2;

                    for (int y = 0; y < uvH; y++)
                    {
                        byte* uRow = srcU + y * lsU;
                        byte* vRow = srcV + y * lsV;
                        byte* uvRow = dstPtr + uvOff + y * stride;
                        int x = 0;

                        if (Sse2.IsSupported)
                        {
                            int simdLimit = uvW - 16;
                            for (; x <= simdLimit; x += 16)
                            {
                                Vector128<byte> vu = Sse2.LoadVector128(uRow + x);
                                Vector128<byte> vv = Sse2.LoadVector128(vRow + x);
                                Vector128<byte> lo = Sse2.UnpackLow(vu, vv);
                                Vector128<byte> hi = Sse2.UnpackHigh(vu, vv);
                                Sse2.Store(uvRow + x * 2, lo);
                                Sse2.Store(uvRow + x * 2 + 16, hi);
                            }
                        }

                        for (; x < uvW; x++)
                        {
                            uvRow[x * 2] = uRow[x];
                            uvRow[x * 2 + 1] = vRow[x];
                        }
                    }
                }
            }
            else
            {
                return null;
            }

            return new DecodedNv12Frame(w, h, _nv12Scratch, stride);
        }
        finally
        {
            FfmpegNative.av_frame_unref!(_frame);
        }
    }

    public void Dispose()
    {
        if (_pkt != null)
        {
            var p = _pkt;
            FfmpegNative.av_packet_free!(&p);
            _pkt = null;
        }
        if (_frame != null)
        {
            var f = _frame;
            FfmpegNative.av_frame_free!(&f);
            _frame = null;
        }
        if (_ctx != nint.Zero)
        {
            FfmpegNative.avcodec_free_context!(ref _ctx);
            _ctx = nint.Zero;
        }
        _codecType = VideoCodecType.Unknown;
    }
}
