using System.Runtime.InteropServices;
using AirPro.Core.Config;
using AirPro.Core.Diagnostics;

namespace AirPro.Core.Media;

/// <summary>
/// Dynamic runtime loader for FFmpeg libavcodec & libavutil (supports FFmpeg 6/7/8 DLLs).
/// Used for AAC-ELD / ALAC audio decoding and optional HEVC/H.264 fallback video decoding.
/// </summary>
public static unsafe class FfmpegNative
{
    public const int AV_CODEC_ID_H264 = 27;
    public const int AV_CODEC_ID_HEVC = 173;
    public const int AV_CODEC_ID_AAC = 86018;
    public const int AV_CODEC_ID_ALAC = 86032;

    public const int AVMEDIA_TYPE_VIDEO = 0;
    public const int AVMEDIA_TYPE_AUDIO = 1;

    public const int AV_PIX_FMT_YUV420P = 0;
    public const int AV_PIX_FMT_NV12 = 23;

    public const int AV_SAMPLE_FMT_S16 = 1;
    public const int AV_SAMPLE_FMT_FLT = 3;
    public const int AV_SAMPLE_FMT_S16P = 6;
    public const int AV_SAMPLE_FMT_FLTP = 8;

    [StructLayout(LayoutKind.Explicit)]
    public struct AVPacket
    {
        [FieldOffset(0)] public nint buf;
        [FieldOffset(8)] public long pts;
        [FieldOffset(16)] public long dts;
        [FieldOffset(24)] public byte* data;
        [FieldOffset(32)] public int size;
        [FieldOffset(36)] public int stream_index;
        [FieldOffset(40)] public int flags;
    }

    [StructLayout(LayoutKind.Explicit)]
    public struct AVFrame
    {
        [FieldOffset(0)] public byte* data0;
        [FieldOffset(8)] public byte* data1;
        [FieldOffset(16)] public byte* data2;
        [FieldOffset(24)] public byte* data3;
        [FieldOffset(64)] public int linesize0;
        [FieldOffset(68)] public int linesize1;
        [FieldOffset(72)] public int linesize2;
        [FieldOffset(76)] public int linesize3;
        [FieldOffset(96)] public byte** extended_data;
        [FieldOffset(104)] public int width;
        [FieldOffset(108)] public int height;
        [FieldOffset(112)] public int nb_samples;
        [FieldOffset(116)] public int format;
    }

    [StructLayout(LayoutKind.Explicit)]
    public struct AVCodecParameters
    {
        [FieldOffset(0)] public int codec_type;
        [FieldOffset(4)] public int codec_id;
        [FieldOffset(8)] public uint codec_tag;
        [FieldOffset(16)] public byte* extradata;
        [FieldOffset(24)] public int extradata_size;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate nint AvCodecFindDecoderDelegate(int id);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate nint AvCodecFindDecoderByNameDelegate([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate nint AvCodecAllocContext3Delegate(nint codec);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void AvCodecFreeContextDelegate(ref nint ctx);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int AvCodecOpen2Delegate(nint ctx, nint codec, nint options);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int AvCodecSendPacketDelegate(nint ctx, AVPacket* pkt);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int AvCodecReceiveFrameDelegate(nint ctx, AVFrame* frame);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate nint AvCodecParametersAllocDelegate();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void AvCodecParametersFreeDelegate(ref nint par);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int AvCodecParametersToContextDelegate(nint ctx, nint par);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate AVPacket* AvPacketAllocDelegate();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void AvPacketFreeDelegate(AVPacket** pkt);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate AVFrame* AvFrameAllocDelegate();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void AvFrameFreeDelegate(AVFrame** frame);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void AvFrameUnrefDelegate(AVFrame* frame);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate nint AvMalloczDelegate(nuint size);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void AvFreeDelegate(nint ptr);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int AvOptSetDelegate(nint obj, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string val, int searchFlags);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int AvOptSetIntDelegate(nint obj, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, long val, int searchFlags);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int AvOptGetIntDelegate(nint obj, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int searchFlags, out long outVal);

    private static readonly object InitLock = new();
    private static bool _initialized;
    private static bool _available;
    private static nint _hUtil;
    private static nint _hCodec;

    public static bool IsAvailable { get { EnsureLoaded(); return _available; } }
    public static string LoadedSource { get; private set; } = "None";
    public static string LoadedDirectory { get; private set; } = "";

    public static AvCodecFindDecoderDelegate? avcodec_find_decoder;
    public static AvCodecFindDecoderByNameDelegate? avcodec_find_decoder_by_name;
    public static AvCodecAllocContext3Delegate? avcodec_alloc_context3;
    public static AvCodecFreeContextDelegate? avcodec_free_context;
    public static AvCodecOpen2Delegate? avcodec_open2;
    public static AvCodecSendPacketDelegate? avcodec_send_packet;
    public static AvCodecReceiveFrameDelegate? avcodec_receive_frame;
    public static AvCodecParametersAllocDelegate? avcodec_parameters_alloc;
    public static AvCodecParametersFreeDelegate? avcodec_parameters_free;
    public static AvCodecParametersToContextDelegate? avcodec_parameters_to_context;
    public static AvPacketAllocDelegate? av_packet_alloc;
    public static AvPacketFreeDelegate? av_packet_free;
    public static AvFrameAllocDelegate? av_frame_alloc;
    public static AvFrameFreeDelegate? av_frame_free;
    public static AvFrameUnrefDelegate? av_frame_unref;
    public static AvMalloczDelegate? av_mallocz;
    public static AvFreeDelegate? av_free;
    public static AvOptSetDelegate? av_opt_set;
    public static AvOptSetIntDelegate? av_opt_set_int;
    public static AvOptGetIntDelegate? av_opt_get_int;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetDllDirectory(string? lpPathName);

    public static bool EnsureLoaded()
    {
        lock (InitLock)
        {
            if (_initialized && _available) return true;
            _initialized = true;

            string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string[] searchDirs =
            {
                AppContext.BaseDirectory,
                Path.Combine(AppContext.BaseDirectory, "libs"),
                Path.Combine(AirProSettings.SettingsDirectory, "libs"),
                Path.Combine(programFiles, "ffmpeg", "bin"),
                Path.Combine(programFiles, "uxplay-windows"),
                ""
            };

            (string Codec, string Util)[] pairs =
            {
                ("avcodec-62.dll", "avutil-60.dll"),
                ("avcodec-61.dll", "avutil-59.dll"),
                ("avcodec-60.dll", "avutil-58.dll"),
                ("avcodec-59.dll", "avutil-57.dll")
            };

            foreach (string dir in searchDirs)
            {
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) continue;

                foreach (var (codecName, utilName) in pairs)
                {
                    string codecPath = string.IsNullOrEmpty(dir) ? codecName : Path.Combine(dir, codecName);
                    string utilPath = string.IsNullOrEmpty(dir) ? utilName : Path.Combine(dir, utilName);

                    if (!string.IsNullOrEmpty(dir) && (!File.Exists(codecPath) || !File.Exists(utilPath)))
                        continue;

                    nint hUtil = nint.Zero, hCodec = nint.Zero;
                    bool keepHandles = false;
                    try
                    {
                        if (!string.IsNullOrEmpty(dir))
                            SetDllDirectory(dir);

                        bool loaded = string.IsNullOrEmpty(dir)
                            ? NativeLibrary.TryLoad(utilPath, typeof(FfmpegNative).Assembly, DllImportSearchPath.SafeDirectories, out hUtil) &&
                              NativeLibrary.TryLoad(codecPath, typeof(FfmpegNative).Assembly, DllImportSearchPath.SafeDirectories, out hCodec)
                            : NativeLibrary.TryLoad(utilPath, out hUtil) &&
                              NativeLibrary.TryLoad(codecPath, out hCodec);

                        if (loaded)
                        {
                            try
                            {
                                avcodec_find_decoder = GetExport<AvCodecFindDecoderDelegate>(hCodec, "avcodec_find_decoder");
                                avcodec_find_decoder_by_name = GetExport<AvCodecFindDecoderByNameDelegate>(hCodec, "avcodec_find_decoder_by_name");
                                avcodec_alloc_context3 = GetExport<AvCodecAllocContext3Delegate>(hCodec, "avcodec_alloc_context3");
                                avcodec_free_context = GetExport<AvCodecFreeContextDelegate>(hCodec, "avcodec_free_context");
                                avcodec_open2 = GetExport<AvCodecOpen2Delegate>(hCodec, "avcodec_open2");
                                avcodec_send_packet = GetExport<AvCodecSendPacketDelegate>(hCodec, "avcodec_send_packet");
                                avcodec_receive_frame = GetExport<AvCodecReceiveFrameDelegate>(hCodec, "avcodec_receive_frame");
                                avcodec_parameters_alloc = GetExport<AvCodecParametersAllocDelegate>(hCodec, "avcodec_parameters_alloc");
                                avcodec_parameters_free = GetExport<AvCodecParametersFreeDelegate>(hCodec, "avcodec_parameters_free");
                                avcodec_parameters_to_context = GetExport<AvCodecParametersToContextDelegate>(hCodec, "avcodec_parameters_to_context");
                                av_packet_alloc = GetExport<AvPacketAllocDelegate>(hCodec, "av_packet_alloc");
                                av_packet_free = GetExport<AvPacketFreeDelegate>(hCodec, "av_packet_free");

                                av_frame_alloc = GetExport<AvFrameAllocDelegate>(hUtil, "av_frame_alloc");
                                av_frame_free = GetExport<AvFrameFreeDelegate>(hUtil, "av_frame_free");
                                av_frame_unref = GetExport<AvFrameUnrefDelegate>(hUtil, "av_frame_unref");
                                av_mallocz = GetExport<AvMalloczDelegate>(hUtil, "av_mallocz");
                                av_free = GetExport<AvFreeDelegate>(hUtil, "av_free");
                                av_opt_set = GetExport<AvOptSetDelegate>(hUtil, "av_opt_set");
                                av_opt_set_int = GetExport<AvOptSetIntDelegate>(hUtil, "av_opt_set_int");
                                av_opt_get_int = GetExport<AvOptGetIntDelegate>(hUtil, "av_opt_get_int");

                                _hUtil = hUtil;
                                _hCodec = hCodec;
                                keepHandles = true;
                                _available = true;
                                LoadedSource = codecPath;
                                LoadedDirectory = dir;
                                AirProLogger.Info("FFmpeg", $"Loaded native codecs from {codecPath}");
                                return true;
                            }
                            catch (Exception ex)
                            {
                                ClearDelegates();
                                AirProLogger.Warn("FFmpeg", $"Export mismatch in {codecPath}: {ex.Message}");
                            }
                        }
                    }
                    finally
                    {
                        if (!keepHandles)
                        {
                            if (hCodec != nint.Zero) NativeLibrary.Free(hCodec);
                            if (hUtil != nint.Zero) NativeLibrary.Free(hUtil);
                        }
                        if (!string.IsNullOrEmpty(dir))
                            SetDllDirectory(null);
                    }
                }
            }

            AirProLogger.Warn("FFmpeg", "No native avcodec DLL found; audio AAC-ELD and software HEVC fallback unavailable.");
            return false;
        }
    }

    public static bool Reload()
    {
        lock (InitLock)
        {
            if (!_available)
                _initialized = false;
        }
        return EnsureLoaded();
    }

    public static void Unload()
    {
        lock (InitLock)
        {
            ClearDelegates();

            if (_hCodec != nint.Zero)
            {
                NativeLibrary.Free(_hCodec);
                _hCodec = nint.Zero;
            }
            if (_hUtil != nint.Zero)
            {
                NativeLibrary.Free(_hUtil);
                _hUtil = nint.Zero;
            }

            _available = false;
            _initialized = false;
            LoadedSource = "None";
            LoadedDirectory = "";
        }
    }

    private static void ClearDelegates()
    {
        avcodec_find_decoder = null;
        avcodec_find_decoder_by_name = null;
        avcodec_alloc_context3 = null;
        avcodec_free_context = null;
        avcodec_open2 = null;
        avcodec_send_packet = null;
        avcodec_receive_frame = null;
        avcodec_parameters_alloc = null;
        avcodec_parameters_free = null;
        avcodec_parameters_to_context = null;
        av_packet_alloc = null;
        av_packet_free = null;
        av_frame_alloc = null;
        av_frame_free = null;
        av_frame_unref = null;
        av_mallocz = null;
        av_free = null;
        av_opt_set = null;
        av_opt_set_int = null;
        av_opt_get_int = null;
    }

    private static T GetExport<T>(nint handle, string name) where T : Delegate
    {
        nint ptr = NativeLibrary.GetExport(handle, name);
        return Marshal.GetDelegateForFunctionPointer<T>(ptr);
    }
}

/// <summary>
/// Decodes AirPlay audio packets (AAC-ELD 44.1kHz stereo, AAC-LC, ALAC, PCM) to interleaved float32 stereo PCM.
/// </summary>
public sealed unsafe class FfmpegAudioDecoder : IDisposable
{
    private static readonly byte[] AlacMagicCookie =
    {
        0x00, 0x00, 0x00, 0x24, 0x61, 0x6C, 0x61, 0x63,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x01, 0x60,
        0x00, 0x10, 0x28, 0x0A, 0x0E, 0x02, 0x00, 0xFF,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0xAC, 0x44
    };

    private nint _ctx;
    private FfmpegNative.AVPacket* _pkt;
    private FfmpegNative.AVFrame* _frame;
    private AudioCodecType _codecType;
    private int _errorLogCount;
    private bool _loggedFirstDecode;
    private float[] _pcmScratch = Array.Empty<float>();

    public bool Initialize(AudioCodecType codecType, int sampleRate = 44100, int channels = 2, int samplesPerFrame = 480)
    {
        Dispose();
        _codecType = codecType;
        _errorLogCount = 0;
        _loggedFirstDecode = false;

        if (codecType == AudioCodecType.Pcm)
            return true;

        if (!FfmpegNative.EnsureLoaded())
            return false;

        int avCodecId = codecType switch
        {
            AudioCodecType.AacEld or AudioCodecType.AacLc => FfmpegNative.AV_CODEC_ID_AAC,
            AudioCodecType.Alac => FfmpegNative.AV_CODEC_ID_ALAC,
            _ => 0
        };
        if (avCodecId == 0) return false;

        nint codec = nint.Zero;
        if (codecType == AudioCodecType.AacEld)
        {
            // Prefer libfdk_aac if compiled in, else standard FFmpeg aac (supports ER AAC-ELD natively)
            codec = FfmpegNative.avcodec_find_decoder_by_name!("libfdk_aac");
        }
        if (codec == nint.Zero)
            codec = FfmpegNative.avcodec_find_decoder!(avCodecId);

        if (codec == nint.Zero)
        {
            AirProLogger.Warn("Audio", $"FFmpeg decoder not found for {codecType}.");
            return false;
        }

        _ctx = FfmpegNative.avcodec_alloc_context3!(codec);
        if (_ctx == nint.Zero) return false;

        // Build codec extradata (matches UxPlay audio_renderer.c caps)
        byte[]? extra = codecType switch
        {
            // AAC-ELD (objectType=39), 44100Hz, stereo, 480 samples
            AudioCodecType.AacEld => new byte[] { 0xF8, 0xE8, 0x50, 0x00 },
            // AAC-LC (objectType=2), 44100Hz, stereo
            AudioCodecType.AacLc => new byte[] { 0x12, 0x10 },
            // ALAC 44100/16/2 spf=352
            AudioCodecType.Alac => AlacMagicCookie,
            _ => null
        };

        if (extra != null)
        {
            nint par = FfmpegNative.avcodec_parameters_alloc!();
            try
            {
                var p = (FfmpegNative.AVCodecParameters*)par;
                p->codec_type = FfmpegNative.AVMEDIA_TYPE_AUDIO;
                p->codec_id = avCodecId;
                byte* extBuf = (byte*)FfmpegNative.av_mallocz!((nuint)(extra.Length + 64));
                Marshal.Copy(extra, 0, (nint)extBuf, extra.Length);
                p->extradata = extBuf;
                p->extradata_size = extra.Length;
                FfmpegNative.avcodec_parameters_to_context!(_ctx, par);
            }
            finally
            {
                FfmpegNative.avcodec_parameters_free!(ref par);
            }
        }

        // Set channel layout & sample rate using FFmpeg 6/7/8 standard option names
        FfmpegNative.av_opt_set!(_ctx, "ch_layout", channels == 1 ? "mono" : "stereo", 0);
        FfmpegNative.av_opt_set_int!(_ctx, "ar", sampleRate, 0);
        FfmpegNative.av_opt_set_int!(_ctx, "ac", channels, 0);

        int openErr = FfmpegNative.avcodec_open2!(_ctx, codec, nint.Zero);
        if (openErr < 0)
        {
            AirProLogger.Warn("Audio", $"avcodec_open2 failed for {codecType}: {openErr}");
            Dispose();
            return false;
        }

        _pkt = FfmpegNative.av_packet_alloc!();
        _frame = FfmpegNative.av_frame_alloc!();
        FfmpegNative.av_opt_get_int!(_ctx, "ar", 0, out long sr);
        AirProLogger.Info("Audio", $"Initialized {codecType} decoder (sr={sr}Hz, {channels}ch, extradata={extra?.Length ?? 0}B).");
        return true;
    }

    public float[]? Decode(byte[] payload)
    {
        var mem = DecodeToReusable(payload);
        return mem.IsEmpty ? null : mem.ToArray();
    }

    /// <summary>
    /// Decodes an audio packet into a reusable float[] scratch buffer (zero per-packet heap allocations).
    /// The returned ReadOnlyMemory&lt;float&gt; is valid until the next Decode call on this instance.
    /// </summary>
    public ReadOnlyMemory<float> DecodeToReusable(ReadOnlySpan<byte> payload)
    {
        if (_codecType == AudioCodecType.Pcm)
        {
            int count = payload.Length / 2;
            if (count <= 0) return ReadOnlyMemory<float>.Empty;
            if (_pcmScratch.Length < count)
                _pcmScratch = new float[count];
            const float inv32768 = 1f / 32768f;
            for (int i = 0; i < count; i++)
            {
                short s = (short)(payload[i * 2] | (payload[i * 2 + 1] << 8));
                _pcmScratch[i] = s * inv32768;
            }
            return _pcmScratch.AsMemory(0, count);
        }

        if (_ctx == nint.Zero || _pkt == null || _frame == null || payload.Length == 0)
            return ReadOnlyMemory<float>.Empty;

        int sendErr;
        fixed (byte* ptr = payload)
        {
            _pkt->data = ptr;
            _pkt->size = payload.Length;
            sendErr = FfmpegNative.avcodec_send_packet!(_ctx, _pkt);
            _pkt->data = null;
            _pkt->size = 0;
        }

        if (sendErr < 0)
        {
            if (_errorLogCount++ < 5)
                AirProLogger.Warn("Audio", $"avcodec_send_packet({_codecType}) err={sendErr}, len={payload.Length}, head={Convert.ToHexString(payload[..Math.Min(8, payload.Length)])}");
            return ReadOnlyMemory<float>.Empty;
        }

        int recvErr = FfmpegNative.avcodec_receive_frame!(_ctx, _frame);
        if (recvErr < 0)
        {
            if (recvErr != -11 && _errorLogCount++ < 5)
                AirProLogger.Warn("Audio", $"avcodec_receive_frame({_codecType}) err={recvErr}");
            return ReadOnlyMemory<float>.Empty;
        }

        try
        {
            int samples = _frame->nb_samples;
            if (samples <= 0) return ReadOnlyMemory<float>.Empty;
            int totalFloats = samples * 2;
            if (_pcmScratch.Length < totalFloats)
                _pcmScratch = new float[totalFloats];

            int fmt = _frame->format;
            float[] output = _pcmScratch;

            if (fmt == FfmpegNative.AV_SAMPLE_FMT_FLTP)
            {
                float* ch0 = (float*)_frame->data0;
                float* ch1 = _frame->data1 != null ? (float*)_frame->data1 : ch0;
                for (int i = 0; i < samples; i++)
                {
                    output[i * 2] = ch0[i];
                    output[i * 2 + 1] = ch1[i];
                }
            }
            else if (fmt == FfmpegNative.AV_SAMPLE_FMT_FLT)
            {
                new ReadOnlySpan<float>(_frame->data0, totalFloats).CopyTo(output);
            }
            else if (fmt == FfmpegNative.AV_SAMPLE_FMT_S16)
            {
                short* interleaved = (short*)_frame->data0;
                const float inv32768 = 1f / 32768f;
                for (int i = 0; i < totalFloats; i++)
                    output[i] = interleaved[i] * inv32768;
            }
            else if (fmt == FfmpegNative.AV_SAMPLE_FMT_S16P)
            {
                short* ch0 = (short*)_frame->data0;
                short* ch1 = _frame->data1 != null ? (short*)_frame->data1 : ch0;
                const float inv32768 = 1f / 32768f;
                for (int i = 0; i < samples; i++)
                {
                    output[i * 2] = ch0[i] * inv32768;
                    output[i * 2 + 1] = ch1[i] * inv32768;
                }
            }
            else
            {
                if (_errorLogCount++ < 5)
                    AirProLogger.Warn("Audio", $"Unsupported decoded sample format: {fmt}");
                return ReadOnlyMemory<float>.Empty;
            }

            if (!_loggedFirstDecode)
            {
                _loggedFirstDecode = true;
                AirProLogger.Info("Audio", $"First {_codecType} audio frame decoded ({samples} samples/ch, fmt={fmt}).");
            }
            return output.AsMemory(0, totalFloats);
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
    }
}
