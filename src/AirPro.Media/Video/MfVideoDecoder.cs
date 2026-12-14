using System.Runtime.InteropServices;
using AirPro.Core.Diagnostics;
using AirPro.Core.Media;
using Vortice.Direct3D11;
using Vortice.MediaFoundation;
using MfResultCode = Vortice.MediaFoundation.ResultCode;

namespace AirPro.Media.Video;

/// <summary>
/// Windows Media Foundation Hardware-Accelerated H.264 & HEVC (H.265) Video Decoder
/// bound directly to our Direct3D 11 Device via IMFDXGIDeviceManager.
/// Decodes compressed Annex-B NALUs straight into GPU ID3D11Texture2D (NV12) surfaces
/// with CODECAPI_AVLowLatencyMode enabled for zero-reorder instant mirroring.
/// </summary>
public sealed class MfVideoDecoder : IDisposable
{
    private static readonly Guid ClsidH264Decoder = new("62CE7E72-4C71-4D20-B15D-452831A87D9D");
    private static readonly Guid CodecApiLowLatency = new("9C27891A-ED7A-40E1-88E8-B22727A024EE");
    private static readonly Guid MfSaD3D11Aware = new("EAE353A4-91D5-47B2-957F-E8D05B9D67F0");
    private static readonly Guid MfTransformAsync = new("F81A699A-649A-497D-8C73-29F8FED6AD7A");
    private static readonly Guid IidID3D11Texture2D = typeof(ID3D11Texture2D).GUID;

    private static bool _mfStarted;
    private static readonly object MfInitLock = new();

    private const int InputRingSize = 4;

    private IMFDXGIDeviceManager? _dxgiManager;
    private IMFTransform? _decoder;
    private VideoCodecType _codecType = VideoCodecType.Unknown;
    private byte[] _pendingConfig = Array.Empty<byte>();
    private int _width;
    private int _height;
    private bool _lowLatency;
    private bool _hardwareAccelerated;
    private bool _outputProvidesSamples;
    private int _outputMinSize;
    private readonly IMFSample?[] _inputSamples = new IMFSample?[InputRingSize];
    private readonly IMFMediaBuffer?[] _inputBuffers = new IMFMediaBuffer?[InputRingSize];
    private readonly int[] _inputCapacities = new int[InputRingSize];
    private int _inputRingIndex;
    private IMFSample? _cpuOutputSample;
    private IMFMediaBuffer? _cpuOutputBuffer;
    private int _cpuOutputCapacity;
    private byte[] _cpuNv12Scratch = Array.Empty<byte>();
    private bool _disposed;

    public bool IsInitialized => _decoder != null;
    public bool IsHardwareAccelerated => _hardwareAccelerated;
    public VideoCodecType CodecType => _codecType;
    public int Width => _width;
    public int Height => _height;
    public bool LowLatency => _lowLatency;
    public string DecoderName { get; private set; } = "Media Foundation";

    public static void EnsureMfStartup()
    {
        lock (MfInitLock)
        {
            if (_mfStarted) return;
            MediaFactory.MFStartup(true).CheckError();
            _mfStarted = true;
        }
    }

    public bool Initialize(ID3D11Device d3dDevice, VideoCodecType codecType, int width, int height, byte[] annexBConfig, bool lowLatency)
    {
        DisposeDecoderOnly();
        EnsureMfStartup();

        _codecType = codecType;
        _width = Math.Max(width, 64);
        _height = Math.Max(height, 64);
        _lowLatency = lowLatency;
        _pendingConfig = annexBConfig;

        try
        {
            if (_dxgiManager == null)
            {
                _dxgiManager = MediaFactory.MFCreateDXGIDeviceManager();
                _dxgiManager.ResetDevice(d3dDevice);
            }

            Guid subtype = codecType == VideoCodecType.Hevc ? VideoFormatGuids.Hevc : VideoFormatGuids.H264;
            _decoder = CreateDecoderMft(subtype, out bool isHw);
            if (_decoder == null)
            {
                AirProLogger.Warn("MF", $"No Media Foundation decoder found for {codecType}.");
                return false;
            }

            // Enable low-latency + check D3D11 DXVA capability
            try
            {
                using var attrs = _decoder.Attributes;
                if (attrs != null)
                {
                    if (lowLatency)
                    {
                        try { attrs.Set(CodecApiLowLatency, 1u); } catch { }
                    }
                    try
                    {
                        if (attrs.GetUInt32(MfSaD3D11Aware) != 0)
                            isHw = true;
                    }
                    catch { }
                }
            }
            catch { }

            try
            {
                _decoder.ProcessMessage(TMessageType.MessageSetD3DManager, (nuint)_dxgiManager.NativePointer);
                _hardwareAccelerated = true;
            }
            catch
            {
                _hardwareAccelerated = isHw;
            }

            ConfigureInputType(subtype, _width, _height);
            if (!ConfigureOutputType())
            {
                DisposeDecoderOnly();
                return false;
            }

            _decoder.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, nuint.Zero);
            _decoder.ProcessMessage(TMessageType.MessageNotifyStartOfStream, nuint.Zero);

            DecoderName = _hardwareAccelerated
                ? $"Media Foundation D3D11 HW ({codecType})"
                : $"Media Foundation ({codecType})";

            AirProLogger.Info("MF", $"Initialized {DecoderName} for {_width}x{_height} (LowLatency={lowLatency}).");
            return true;
        }
        catch (Exception ex)
        {
            AirProLogger.Warn("MF", $"Media Foundation init failed for {codecType}: {ex.Message}");
            DisposeDecoderOnly();
            return false;
        }
    }

    private static IMFTransform? CreateDecoderMft(Guid inputSubtype, out bool isHardware)
    {
        isHardware = false;

        var inputType = new RegisterTypeInfo
        {
            GuidMajorType = MediaTypeGuids.Video,
            GuidSubtype = inputSubtype
        };

        // 1. Prefer Synchronous local/system MFTs (Microsoft H.264 & HEVC Video Extension MFTs are sync + D3D11 DXVA HW accelerated!)
        var syncMft = TryEnumActivateSync(
            (uint)(EnumFlag.EnumFlagSyncmft | EnumFlag.EnumFlagLocalmft | EnumFlag.EnumFlagSortandfilter),
            inputType);
        if (syncMft != null)
            return syncMft;

        // 2. Direct fallback for Microsoft H.264 Decoder MFT (built into Windows 10/11 with D3D11 DXVA HW support)
        if (inputSubtype == VideoFormatGuids.H264)
        {
            try
            {
                var comType = Type.GetTypeFromCLSID(ClsidH264Decoder);
                if (comType != null)
                {
                    object? inst = Activator.CreateInstance(comType);
                    if (inst != null)
                    {
                        nint ptr = Marshal.GetIUnknownForObject(inst);
                        return new IMFTransform(ptr);
                    }
                }
            }
            catch { }
        }

        return null;
    }

    private static unsafe IMFTransform? TryEnumActivateSync(uint flags, RegisterTypeInfo inputType)
    {
        nint activateArrayPtr = nint.Zero;
        uint count = 0;
        try
        {
            MediaFactory.MFTEnumEx(
                TransformCategoryGuids.VideoDecoder,
                flags,
                inputType,
                null,
                out activateArrayPtr,
                out count);

            if (count == 0 || activateArrayPtr == nint.Zero)
                return null;

            nint* ptrs = (nint*)activateArrayPtr;
            IMFTransform? result = null;

            for (uint i = 0; i < count; i++)
            {
                using var act = new IMFActivate(ptrs[i]);
                if (result == null)
                {
                    try
                    {
                        var candidate = act.ActivateObject<IMFTransform>();
                        bool isAsync = false;
                        try
                        {
                            using var a = candidate.Attributes;
                            if (a != null && a.GetUInt32(MfTransformAsync) != 0)
                                isAsync = true;
                        }
                        catch { }

                        if (isAsync)
                        {
                            candidate.Dispose();
                        }
                        else
                        {
                            result = candidate;
                        }
                    }
                    catch { }
                }
            }
            return result;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (activateArrayPtr != nint.Zero)
                Marshal.FreeCoTaskMem(activateArrayPtr);
        }
    }

    private void ConfigureInputType(Guid subtype, int width, int height)
    {
        using var inType = MediaFactory.MFCreateMediaType();
        inType.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
        inType.Set(MediaTypeAttributeKeys.Subtype, subtype);
        inType.Set(MediaTypeAttributeKeys.FrameSize, PackUInt64((uint)width, (uint)height));
        inType.Set(MediaTypeAttributeKeys.InterlaceMode, 2u); // Progressive
        _decoder!.SetInputType(0, inType, (int)SetTypeFlags.None);
    }

    private bool ConfigureOutputType()
    {
        for (int idx = 0; idx < 32; idx++)
        {
            IMFMediaType? outType;
            try
            {
                outType = _decoder!.GetOutputAvailableType(0, idx);
            }
            catch
            {
                break;
            }
            if (outType == null) break;

            using (outType)
            {
                Guid sub = outType.GetGUID(MediaTypeAttributeKeys.Subtype);
                if (sub == VideoFormatGuids.NV12)
                {
                    _decoder!.SetOutputType(0, outType, (int)SetTypeFlags.None);
                    RefreshOutputStreamInfo();
                    return true;
                }
            }
        }
        return false;
    }

    private void RefreshOutputStreamInfo()
    {
        if (_decoder == null) return;
        try
        {
            var streamInfo = _decoder.GetOutputStreamInfo(0);
            _outputProvidesSamples = (streamInfo.Flags & (int)(OutputStreamInfoFlags.OutputStreamProvidesSamples | OutputStreamInfoFlags.OutputStreamCanProvideSamples)) != 0;
            _outputMinSize = streamInfo.Size;
        }
        catch
        {
            _outputProvidesSamples = false;
            _outputMinSize = _width * _height * 2;
        }
    }

    private (IMFSample Sample, IMFMediaBuffer Buffer) AcquireReusableInputSample(int requiredBytes)
    {
        int slot = _inputRingIndex;
        _inputRingIndex = (_inputRingIndex + 1) % InputRingSize;

        if (_inputSamples[slot] == null || _inputBuffers[slot] == null || _inputCapacities[slot] < requiredBytes)
        {
            _inputBuffers[slot]?.Dispose();
            _inputSamples[slot]?.Dispose();

            // Round capacity up to 64 KB chunks (min 256 KB) to virtually eliminate reallocations
            int allocSize = Math.Max(256 * 1024, (requiredBytes + 65535) & ~65535);
            var sample = MediaFactory.MFCreateSample();
            var buffer = MediaFactory.MFCreateMemoryBuffer(allocSize);
            sample.AddBuffer(buffer);

            _inputSamples[slot] = sample;
            _inputBuffers[slot] = buffer;
            _inputCapacities[slot] = allocSize;
        }

        return (_inputSamples[slot]!, _inputBuffers[slot]!);
    }

    public bool DecodeAndRender(
        byte[] annexBFrame,
        int length,
        long timestamp100Ns,
        Action<ID3D11Texture2D, int, int, int> onGpuTexture,
        Action<DecodedNv12Frame> onCpuNv12,
        bool skipPresent = false)
    {
        if (_decoder == null || length <= 0) return false;

        try
        {
            int cfgLen = _pendingConfig.Length;
            int dataLen = cfgLen + length;

            var (sample, buffer) = AcquireReusableInputSample(dataLen);
            buffer.Lock(out nint lockedPtr, out _, out _);
            try
            {
                if (cfgLen > 0)
                {
                    Marshal.Copy(_pendingConfig, 0, lockedPtr, cfgLen);
                    Marshal.Copy(annexBFrame, 0, lockedPtr + cfgLen, length);
                    _pendingConfig = Array.Empty<byte>();
                }
                else
                {
                    Marshal.Copy(annexBFrame, 0, lockedPtr, length);
                }
            }
            finally
            {
                buffer.Unlock();
            }
            buffer.CurrentLength = dataLen;
            sample.SampleTime = timestamp100Ns;

            try
            {
                _decoder.ProcessInput(0, sample, 0);
            }
            catch
            {
                // Drain output if MFT needs draining before accepting new input
                DrainOutputs(onGpuTexture, onCpuNv12, skipPresent);
                _decoder.ProcessInput(0, sample, 0);
            }

            DrainOutputs(onGpuTexture, onCpuNv12, skipPresent);
            return true;
        }
        catch (Exception ex)
        {
            AirProLogger.Debug("MF", $"Decode frame warning: {ex.Message}");
            return false;
        }
    }

    private void DrainOutputs(
        Action<ID3D11Texture2D, int, int, int> onGpuTexture,
        Action<DecodedNv12Frame> onCpuNv12,
        bool skipPresent)
    {
        if (_decoder == null) return;

        for (int iter = 0; iter < 8; iter++)
        {
            bool usingReusableOut = false;
            IMFSample? providedSample = null;
            if (!_outputProvidesSamples)
            {
                int needed = Math.Max(_outputMinSize, _width * _height * 2);
                if (_cpuOutputSample == null || _cpuOutputBuffer == null || _cpuOutputCapacity < needed)
                {
                    _cpuOutputBuffer?.Dispose();
                    _cpuOutputSample?.Dispose();
                    _cpuOutputSample = MediaFactory.MFCreateSample();
                    _cpuOutputBuffer = MediaFactory.MFCreateMemoryBuffer(needed);
                    _cpuOutputSample.AddBuffer(_cpuOutputBuffer);
                    _cpuOutputCapacity = needed;
                }
                _cpuOutputBuffer.CurrentLength = 0;
                providedSample = _cpuOutputSample;
                usingReusableOut = true;
            }

            var outBuffer = new OutputDataBuffer
            {
                StreamID = 0,
                Sample = providedSample
            };

            var res = _decoder.ProcessOutput(ProcessOutputFlags.None, 1, ref outBuffer, out _);

            if (res == MfResultCode.TransformStreamChange)
            {
                ConfigureOutputType();
                try
                {
                    using var curOut = _decoder.GetOutputCurrentType(0);
                    ulong packed = curOut.GetUInt64(MediaTypeAttributeKeys.FrameSize);
                    int nw = (int)(packed >> 32);
                    int nh = (int)(packed & 0xFFFFFFFF);
                    if (nw > 0 && nh > 0) { _width = nw; _height = nh; }
                }
                catch { }
                continue;
            }

            if (res == MfResultCode.TransformNeedMoreInput || res.Failure)
            {
                if (!usingReusableOut)
                    outBuffer.Sample?.Dispose();
                break;
            }

            var outSample = outBuffer.Sample;
            if (outSample == null) break;

            try
            {
                // Even when catching up from a severe Wi-Fi burst, we decode and drain the reference frame
                // cleanly and simply skip the GPU blit/present for stale intermediate frames.
                if (skipPresent)
                    continue;

                using var outBuf = outSample.ConvertToContiguousBuffer();

                var dxgiBuf = outBuf.QueryInterfaceOrNull<IMFDXGIBuffer>();
                if (dxgiBuf != null)
                {
                    using (dxgiBuf)
                    {
                        nint texPtr = dxgiBuf.GetResource(IidID3D11Texture2D);
                        using var tex = new ID3D11Texture2D(texPtr);
                        int subIdx = (int)dxgiBuf.SubresourceIndex;
                        onGpuTexture(tex, subIdx, _width, _height);
                    }
                }
                else
                {
                    outBuf.Lock(out nint ptr, out _, out int curLen);
                    try
                    {
                        if (curLen > 0)
                        {
                            if (_cpuNv12Scratch.Length < curLen)
                                _cpuNv12Scratch = new byte[curLen];
                            Marshal.Copy(ptr, _cpuNv12Scratch, 0, curLen);
                            int stride = Math.Max(_width, (curLen * 2) / Math.Max(1, _height * 3));
                            onCpuNv12(new DecodedNv12Frame(_width, _height, _cpuNv12Scratch, stride));
                        }
                    }
                    finally
                    {
                        outBuf.Unlock();
                    }
                }
            }
            finally
            {
                if (!usingReusableOut)
                    outSample.Dispose();
            }
        }
    }

    private static ulong PackUInt64(uint high, uint low) => ((ulong)high << 32) | low;

    private void DisposeDecoderOnly()
    {
        if (_decoder != null)
        {
            try { _decoder.ProcessMessage(TMessageType.MessageNotifyEndOfStream, nuint.Zero); } catch { }
            try { _decoder.Dispose(); } catch { }
            _decoder = null;
        }
        for (int i = 0; i < InputRingSize; i++)
        {
            try { _inputBuffers[i]?.Dispose(); } catch { }
            try { _inputSamples[i]?.Dispose(); } catch { }
            _inputBuffers[i] = null;
            _inputSamples[i] = null;
            _inputCapacities[i] = 0;
        }
        _inputRingIndex = 0;
        try { _cpuOutputBuffer?.Dispose(); } catch { }
        try { _cpuOutputSample?.Dispose(); } catch { }
        _cpuOutputBuffer = null;
        _cpuOutputSample = null;
        _cpuOutputCapacity = 0;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        DisposeDecoderOnly();
        _dxgiManager?.Dispose();
        _dxgiManager = null;
    }
}
