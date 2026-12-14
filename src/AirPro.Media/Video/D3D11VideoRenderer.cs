using AirPro.Core.Diagnostics;
using Vortice;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace AirPro.Media.Video;

/// <summary>
/// Direct3D 11 + DXGI Triple-Buffered Flip-Model hardware video renderer.
/// Renders GPU-decoded NV12 textures (from Media Foundation DXVA) or CPU-decoded NV12 frames (from FFmpeg)
/// directly onto an HWND via ID3D11VideoProcessor with zero CPU copy for hardware frames,
/// non-blocking DWM-composited presentation, cached pipeline views/state, exact aspect scaling, and GPU screenshot capture.
/// </summary>
public sealed class D3D11VideoRenderer : IDisposable
{
    private readonly object _renderLock = new();
    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private ID3D11VideoDevice? _videoDevice;
    private ID3D11VideoContext? _videoContext;
    private IDXGISwapChain1? _swapChain;

    private ID3D11VideoProcessorEnumerator? _vpEnum;
    private ID3D11VideoProcessor? _videoProcessor;
    private ID3D11Texture2D? _cachedBackBuffer;
    private ID3D11VideoProcessorOutputView? _cachedOutputView;
    private readonly VideoProcessorStream[] _singleStream = new VideoProcessorStream[1];
    private ID3D11Texture2D? _uploadNv12Texture;
    private ID3D11Texture2D? _stagingNv12Texture;
    private ID3D11VideoProcessorInputView? _cachedUploadInputView;
    private int _uploadWidth;
    private int _uploadHeight;

    private int _swapWidth;
    private int _swapHeight;
    private int _srcWidth;
    private int _srcHeight;
    private int _rotationDegrees;
    private bool _vsync = true;
    private bool _lowLatency = true;
    private bool _disposed;

    // Cached VideoProcessor state to avoid redundant D3D11 state-change calls every frame
    private bool _vpStateValid;
    private int _lastSrcW, _lastSrcH, _lastDstX, _lastDstY, _lastDstW, _lastDstH, _lastSwapW, _lastSwapH, _lastRotation;

    public ID3D11Device? Device => _device;
    public bool EnableVSync { get => _vsync; set => _vsync = value; }
    public bool LowLatencyMode { get => _lowLatency; set => _lowLatency = value; }
    public int RotationDegrees { get => _rotationDegrees; set => _rotationDegrees = ((value % 360) + 360) % 360; }

    public bool Initialize(nint hwnd, int width, int height)
    {
        lock (_renderLock)
        {
            CleanupSwapChainAndResources();
            if (_device == null)
            {
                if (!CreateDevice()) return false;
            }

            _swapWidth = Math.Max(width, 64);
            _swapHeight = Math.Max(height, 64);

            try
            {
                using var dxgiDevice = _device!.QueryInterface<IDXGIDevice1>();
                try { dxgiDevice.MaximumFrameLatency = 1; } catch { }
                using var adapter = dxgiDevice.GetAdapter();
                using var factory = adapter.GetParent<IDXGIFactory2>();

                var scDesc = new SwapChainDescription1
                {
                    Width = (uint)_swapWidth,
                    Height = (uint)_swapHeight,
                    Format = Format.B8G8R8A8_UNorm,
                    Stereo = false,
                    SampleDescription = new SampleDescription(1, 0),
                    BufferUsage = Usage.RenderTargetOutput,
                    BufferCount = 3,
                    Scaling = Scaling.Stretch,
                    SwapEffect = SwapEffect.FlipDiscard,
                    AlphaMode = AlphaMode.Ignore,
                    Flags = SwapChainFlags.None
                };

                _swapChain = factory.CreateSwapChainForHwnd(_device, hwnd, scDesc);
                factory.MakeWindowAssociation(hwnd, WindowAssociationFlags.IgnoreAll);

                ClearBackBuffer();
                AirProLogger.Info("D3D11", $"DXGI Triple-Buffered Flip-Model SwapChain initialized ({_swapWidth}x{_swapHeight}).");
                return true;
            }
            catch (Exception ex)
            {
                AirProLogger.Error("D3D11", $"Failed to initialize SwapChain: {ex.Message}");
                return false;
            }
        }
    }

    private bool CreateDevice()
    {
        try
        {
            FeatureLevel[] levels = { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1 };
            D3D11.D3D11CreateDevice(
                null,
                DriverType.Hardware,
                DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
                levels,
                out _device,
                out _,
                out _context).CheckError();

            // Crucial: Media Foundation hardware decoder shares this ID3D11Device from another thread!
            using (var mt = _device!.QueryInterface<ID3D11Multithread>())
            {
                mt.SetMultithreadProtected(true);
            }

            _videoDevice = _device.QueryInterface<ID3D11VideoDevice>();
            _videoContext = _context!.QueryInterface<ID3D11VideoContext>();
            return true;
        }
        catch (Exception ex)
        {
            AirProLogger.Error("D3D11", $"D3D11 hardware device creation failed: {ex.Message}");
            return false;
        }
    }

    public void Resize(int width, int height)
    {
        lock (_renderLock)
        {
            if (_swapChain == null || width < 32 || height < 32) return;
            if (width == _swapWidth && height == _swapHeight) return;

            try
            {
                ReleaseVideoProcessor();
                _cachedBackBuffer?.Dispose();
                _cachedBackBuffer = null;
                _context?.ClearState();
                _context?.Flush();

                _swapWidth = width;
                _swapHeight = height;
                _swapChain.ResizeBuffers(3, (uint)_swapWidth, (uint)_swapHeight, Format.B8G8R8A8_UNorm, SwapChainFlags.None);
            }
            catch (Exception ex)
            {
                AirProLogger.Debug("D3D11", $"SwapChain resize warning: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Renders a GPU-resident NV12 texture (zero CPU copy directly from Media Foundation DXVA decoder).
    /// </summary>
    public void PresentGpuTexture(ID3D11Texture2D texture, int subresourceIndex, int contentWidth, int contentHeight, bool presentImmediately = false)
    {
        lock (_renderLock)
        {
            if (_disposed || _swapChain == null || _videoDevice == null || _videoContext == null)
                return;

            try
            {
                var texDesc = texture.Description;
                int srcW = contentWidth > 0 ? Math.Min(contentWidth, (int)texDesc.Width) : (int)texDesc.Width;
                int srcH = contentHeight > 0 ? Math.Min(contentHeight, (int)texDesc.Height) : (int)texDesc.Height;

                EnsureVideoProcessor((int)texDesc.Width, (int)texDesc.Height);
                BlitTextureToSwapChain(texture, (uint)subresourceIndex, srcW, srcH, presentImmediately);
            }
            catch (Exception ex)
            {
                AirProLogger.Debug("D3D11", $"GPU present warning: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Uploads a CPU-decoded packed NV12 frame (from FFmpeg fallback) and GPU-blits it to the SwapChain.
    /// </summary>
    public unsafe void PresentCpuNv12(DecodedNv12Frame frame, bool presentImmediately = false)
    {
        lock (_renderLock)
        {
            if (_disposed || _swapChain == null || _device == null || _context == null)
                return;

            try
            {
                int alignedW = (frame.Width + 1) & ~1;
                int alignedH = (frame.Height + 1) & ~1;

                if (_uploadNv12Texture == null || _stagingNv12Texture == null ||
                    _uploadWidth != alignedW || _uploadHeight != alignedH)
                {
                    _cachedUploadInputView?.Dispose();
                    _cachedUploadInputView = null;
                    _uploadNv12Texture?.Dispose();
                    _stagingNv12Texture?.Dispose();
                    _uploadWidth = alignedW;
                    _uploadHeight = alignedH;

                    _stagingNv12Texture = _device.CreateTexture2D(new Texture2DDescription
                    {
                        Width = (uint)alignedW,
                        Height = (uint)alignedH,
                        MipLevels = 1,
                        ArraySize = 1,
                        Format = Format.NV12,
                        SampleDescription = new SampleDescription(1, 0),
                        Usage = ResourceUsage.Staging,
                        BindFlags = BindFlags.None,
                        CPUAccessFlags = CpuAccessFlags.Write
                    });

                    _uploadNv12Texture = _device.CreateTexture2D(new Texture2DDescription
                    {
                        Width = (uint)alignedW,
                        Height = (uint)alignedH,
                        MipLevels = 1,
                        ArraySize = 1,
                        Format = Format.NV12,
                        SampleDescription = new SampleDescription(1, 0),
                        Usage = ResourceUsage.Default,
                        BindFlags = BindFlags.Decoder
                    });
                }

                var mapped = _context.Map(_stagingNv12Texture, 0, MapMode.Write, Vortice.Direct3D11.MapFlags.None);
                try
                {
                    byte* dst = (byte*)mapped.DataPointer;
                    int dstPitch = (int)mapped.RowPitch;
                    int srcStride = frame.Stride;
                    int uvRows = frame.Height / 2;
                    int srcUvOff = srcStride * frame.Height;
                    int dstUvOff = dstPitch * alignedH;

                    fixed (byte* src = frame.Nv12Data)
                    {
                        if (srcStride == dstPitch)
                        {
                            long yBytes = (long)srcStride * frame.Height;
                            Buffer.MemoryCopy(src, dst, yBytes, yBytes);
                            long uvBytes = (long)srcStride * uvRows;
                            Buffer.MemoryCopy(src + srcUvOff, dst + dstUvOff, uvBytes, uvBytes);
                        }
                        else
                        {
                            for (int y = 0; y < frame.Height; y++)
                                Buffer.MemoryCopy(src + y * srcStride, dst + y * dstPitch, dstPitch, frame.Width);

                            for (int y = 0; y < uvRows; y++)
                                Buffer.MemoryCopy(src + srcUvOff + y * srcStride, dst + dstUvOff + y * dstPitch, dstPitch, frame.Width);
                        }
                    }
                }
                finally
                {
                    _context.Unmap(_stagingNv12Texture, 0);
                }

                _context.CopyResource(_uploadNv12Texture, _stagingNv12Texture);
                EnsureVideoProcessor(alignedW, alignedH);
                _cachedUploadInputView ??= _videoDevice!.CreateVideoProcessorInputView(_uploadNv12Texture, _vpEnum!, new VideoProcessorInputViewDescription
                {
                    FourCC = 0,
                    ViewDimension = VideoProcessorInputViewDimension.Texture2D,
                    Texture2D = new Texture2DVideoProcessorInputView { MipSlice = 0, ArraySlice = 0 }
                });
                BlitInputViewToSwapChain(_cachedUploadInputView, frame.Width, frame.Height, presentImmediately);
            }
            catch (Exception ex)
            {
                AirProLogger.Debug("D3D11", $"CPU NV12 present warning: {ex.Message}");
            }
        }
    }

    private void BlitTextureToSwapChain(ID3D11Texture2D sourceTex, uint arraySlice, int srcW, int srcH, bool presentImmediately)
    {
        if (_videoDevice == null || _vpEnum == null)
            return;

        using var inputView = _videoDevice.CreateVideoProcessorInputView(sourceTex, _vpEnum, new VideoProcessorInputViewDescription
        {
            FourCC = 0,
            ViewDimension = VideoProcessorInputViewDimension.Texture2D,
            Texture2D = new Texture2DVideoProcessorInputView
            {
                MipSlice = 0,
                ArraySlice = arraySlice
            }
        });

        BlitInputViewToSwapChain(inputView, srcW, srcH, presentImmediately);
    }

    private void BlitInputViewToSwapChain(ID3D11VideoProcessorInputView inputView, int srcW, int srcH, bool presentImmediately)
    {
        if (_videoDevice == null || _videoContext == null || _videoProcessor == null || _vpEnum == null || _swapChain == null)
            return;

        // Reuse SwapChain backbuffer proxy & OutputView across frames (released on Resize/Dispose)
        _cachedBackBuffer ??= _swapChain.GetBuffer<ID3D11Texture2D>(0);
        _cachedOutputView ??= _videoDevice.CreateVideoProcessorOutputView(_cachedBackBuffer, _vpEnum, new VideoProcessorOutputViewDescription
        {
            ViewDimension = VideoProcessorOutputViewDimension.Texture2D,
            Texture2D = new Texture2DVideoProcessorOutputView { MipSlice = 0 }
        });

        // Compute letterbox-free / exact aspect-preserving destination rect
        bool swapped = _rotationDegrees is 90 or 270;
        double effSrcW = swapped ? srcH : srcW;
        double effSrcH = swapped ? srcW : srcH;

        double srcAspect = effSrcW / Math.Max(1.0, effSrcH);
        double dstAspect = (double)_swapWidth / Math.Max(1.0, _swapHeight);

        int dstX = 0, dstY = 0, dstW = _swapWidth, dstH = _swapHeight;
        if (Math.Abs(srcAspect - dstAspect) > 0.015)
        {
            if (dstAspect > srcAspect)
            {
                dstW = (int)Math.Round(_swapHeight * srcAspect);
                dstX = (_swapWidth - dstW) / 2;
            }
            else
            {
                dstH = (int)Math.Round(_swapWidth / srcAspect);
                dstY = (_swapHeight - dstH) / 2;
            }
        }

        // Only update D3D11 VideoProcessor pipeline state when geometry or rotation actually changes
        if (!_vpStateValid ||
            srcW != _lastSrcW || srcH != _lastSrcH ||
            dstX != _lastDstX || dstY != _lastDstY || dstW != _lastDstW || dstH != _lastDstH ||
            _swapWidth != _lastSwapW || _swapHeight != _lastSwapH ||
            _rotationDegrees != _lastRotation)
        {
            _videoContext.VideoProcessorSetOutputBackgroundColor(_videoProcessor, false, new VideoColor
            {
                Rgba = new VideoColorRgba { R = 0f, G = 0f, B = 0f, A = 1f }
            });
            _videoContext.VideoProcessorSetStreamSourceRect(_videoProcessor, 0, true, new RawRect(0, 0, srcW, srcH));
            _videoContext.VideoProcessorSetStreamDestRect(_videoProcessor, 0, true, new RawRect(dstX, dstY, dstX + dstW, dstY + dstH));
            _videoContext.VideoProcessorSetOutputTargetRect(_videoProcessor, true, new RawRect(0, 0, _swapWidth, _swapHeight));

            var rot = _rotationDegrees switch
            {
                90 => VideoProcessorRotation.Rotation90,
                180 => VideoProcessorRotation.Rotation180,
                270 => VideoProcessorRotation.Rotation270,
                _ => VideoProcessorRotation.Identity
            };
            _videoContext.VideoProcessorSetStreamRotation(_videoProcessor, 0, rot != VideoProcessorRotation.Identity, rot);

            _lastSrcW = srcW; _lastSrcH = srcH;
            _lastDstX = dstX; _lastDstY = dstY; _lastDstW = dstW; _lastDstH = dstH;
            _lastSwapW = _swapWidth; _lastSwapH = _swapHeight;
            _lastRotation = _rotationDegrees;
            _vpStateValid = true;
        }

        _singleStream[0] = new VideoProcessorStream
        {
            Enable = true,
            InputSurface = inputView
        };

        _videoContext.VideoProcessorBlt(_videoProcessor, _cachedOutputView, 0, 1, _singleStream);
        _singleStream[0].InputSurface = null;

        // In Windows 10/11 windowed DXGI FlipDiscard, Present(0) is still DWM-composited (tear-free)
        // and never blocks the decode thread during Wi-Fi frame bursts or slight monitor/iPhone clock drift.
        uint syncInterval = (_vsync && !_lowLatency && !presentImmediately) ? 1u : 0u;
        _swapChain.Present(syncInterval, PresentFlags.None);
    }

    /// <summary>
    /// Captures the currently displayed GPU SwapChain backbuffer as tightly packed BGRA32 pixels.
    /// </summary>
    public unsafe (byte[] Pixels, int Width, int Height)? CaptureBackBufferBgra()
    {
        lock (_renderLock)
        {
            if (_device == null || _context == null || _swapChain == null)
                return null;

            try
            {
                using var backBuffer = _swapChain.GetBuffer<ID3D11Texture2D>(0);
                var desc = backBuffer.Description;
                desc.Usage = ResourceUsage.Staging;
                desc.BindFlags = BindFlags.None;
                desc.CPUAccessFlags = CpuAccessFlags.Read;
                desc.MiscFlags = ResourceOptionFlags.None;

                using var staging = _device.CreateTexture2D(desc);
                _context.CopyResource(staging, backBuffer);

                var mapped = _context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
                try
                {
                    int w = (int)desc.Width;
                    int h = (int)desc.Height;
                    int rowBytes = w * 4;
                    byte[] pixels = new byte[rowBytes * h];
                    byte* src = (byte*)mapped.DataPointer;
                    fixed (byte* dst = pixels)
                    {
                        for (int y = 0; y < h; y++)
                            Buffer.MemoryCopy(src + y * mapped.RowPitch, dst + y * rowBytes, rowBytes, rowBytes);
                    }
                    return (pixels, w, h);
                }
                finally
                {
                    _context.Unmap(staging, 0);
                }
            }
            catch (Exception ex)
            {
                AirProLogger.Warn("D3D11", $"Backbuffer capture failed: {ex.Message}");
                return null;
            }
        }
    }

    private void EnsureVideoProcessor(int srcW, int srcH)
    {
        if (_videoProcessor != null && _vpEnum != null && _srcWidth == srcW && _srcHeight == srcH)
            return;

        ReleaseVideoProcessor();
        _srcWidth = srcW;
        _srcHeight = srcH;

        var desc = new VideoProcessorContentDescription
        {
            InputFrameFormat = VideoFrameFormat.Progressive,
            InputWidth = (uint)srcW,
            InputHeight = (uint)srcH,
            OutputWidth = (uint)_swapWidth,
            OutputHeight = (uint)_swapHeight,
            Usage = VideoUsage.PlaybackNormal
        };

        _vpEnum = _videoDevice!.CreateVideoProcessorEnumerator(desc);
        _videoProcessor = _videoDevice.CreateVideoProcessor(_vpEnum, 0);
    }

    private void ClearBackBuffer()
    {
        if (_swapChain == null || _device == null || _context == null) return;
        try
        {
            using var bb = _swapChain.GetBuffer<ID3D11Texture2D>(0);
            using var rtv = _device.CreateRenderTargetView(bb);
            _context.ClearRenderTargetView(rtv, new Color4(0.05f, 0.05f, 0.07f, 1.0f));
            _swapChain.Present(0, PresentFlags.None);
        }
        catch { }
    }

    private void ReleaseVideoProcessor()
    {
        _vpStateValid = false;
        _cachedUploadInputView?.Dispose();
        _cachedUploadInputView = null;
        _cachedOutputView?.Dispose();
        _cachedOutputView = null;
        _videoProcessor?.Dispose();
        _videoProcessor = null;
        _vpEnum?.Dispose();
        _vpEnum = null;
    }

    private void CleanupSwapChainAndResources()
    {
        ReleaseVideoProcessor();
        _cachedBackBuffer?.Dispose();
        _cachedBackBuffer = null;
        _uploadNv12Texture?.Dispose();
        _uploadNv12Texture = null;
        _stagingNv12Texture?.Dispose();
        _stagingNv12Texture = null;
        _uploadWidth = 0;
        _uploadHeight = 0;
        _swapChain?.Dispose();
        _swapChain = null;
    }

    public void Dispose()
    {
        lock (_renderLock)
        {
            if (_disposed) return;
            _disposed = true;
            CleanupSwapChainAndResources();
            _videoContext?.Dispose();
            _videoDevice?.Dispose();
            _context?.Dispose();
            _device?.Dispose();
        }
    }
}
