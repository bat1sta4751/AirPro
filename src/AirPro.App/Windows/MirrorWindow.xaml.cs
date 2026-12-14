using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AirPro.App.Services;
using AirPro.Core.Config;
using AirPro.Core.Diagnostics;
using AirPro.Core.Media;
using AirPro.Media.Video;

namespace AirPro.App.Windows;

/// <summary>
/// Sleek, auto-sizing AirPlay Mirroring viewport hosting a Direct3D 11 DXGI SwapChain.
/// Automatically sizes to exact iPhone device aspect ratio (zero black bars),
/// smoothly adapts between Portrait and Landscape orientations, and auto-closes on disconnect.
/// </summary>
public partial class MirrorWindow : Window
{
    private static readonly SolidColorBrush BrushAccent = CreateFrozenBrush(214, 199, 178);
    private static readonly SolidColorBrush BrushMuted = CreateFrozenBrush(143, 133, 120);

    private readonly VideoPipeline _videoPipeline;

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
    private readonly StreamStatsTracker _stats;
    private AirProSettings _settings;
    private readonly DispatcherTimer _statsTimer;
    private readonly DispatcherTimer _toastTimer;

    private int _videoWidth = 1080;
    private int _videoHeight = 1920;
    private int _manualRotation;
    private bool _isFullscreen;
    private Rect _restoreBounds;
    private bool _isMuted;
    private bool _showDetailedStats;
    private bool _hasSizedForSession;

    public event Action? SettingsRequested;
    public event Action? DisconnectRequested;
    public event Action<bool>? MuteToggled;
    public event Action<bool>? AlwaysOnTopChanged;

    public MirrorWindow(VideoPipeline videoPipeline, StreamStatsTracker stats, AirProSettings settings)
    {
        InitializeComponent();
        _videoPipeline = videoPipeline;
        _stats = stats;
        _settings = settings;
        _isMuted = settings.AudioMuted;
        _showDetailedStats = settings.ShowStatsOverlay;

        Topmost = settings.AlwaysOnTop;
        ApplyChromeStyle();
        UpdateButtonVisuals();

        VideoHost.SurfaceCreated += (hwnd, w, h) =>
        {
            var (pw, ph) = GetPhysicalPixels(w, h);
            _videoPipeline.AttachWindow(hwnd, pw, ph);
        };
        VideoHost.SurfaceResized += (w, h) =>
        {
            _videoPipeline.ResizeViewport(w, h);
        };
        VideoHost.DragMoveRequested += () =>
        {
            if (!_isFullscreen)
            {
                try { DragMove(); } catch { }
            }
        };
        VideoHost.DoubleClicked += ToggleFullscreen;
        VideoHost.RightClicked += () => SettingsRequested?.Invoke();

        _statsTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _statsTimer.Tick += (_, _) => RefreshTelemetry();

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.2) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            ToastPopup.IsOpen = false;
        };

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            StartupManager.ApplyWindows11DarkChrome(hwnd, roundedCorners: true);
        };

        Loaded += (_, _) => _statsTimer.Start();
        Closing += (_, e) =>
        {
            // Keep window reusable across connections unless app is shutting down
            if (Application.Current != null && !App.IsShuttingDown)
            {
                e.Cancel = true;
                HideForDisconnect();
                DisconnectRequested?.Invoke();
            }
        };
    }

    public void UpdateSettings(AirProSettings settings)
    {
        _settings = settings;
        Topmost = settings.AlwaysOnTop;
        _isMuted = settings.AudioMuted;
        _showDetailedStats = settings.ShowStatsOverlay;
        ApplyChromeStyle();
        UpdateButtonVisuals();
        if (IsVisible && !_isFullscreen)
        {
            ApplyDeviceAspectSize(_videoWidth, _videoHeight, recenter: false);
        }
    }

    public void PrepareForConnection(string clientName)
    {
        _hasSizedForSession = false;
        _manualRotation = 0;
        _videoPipeline.Renderer.RotationDegrees = 0;
        DeviceTitleText.Text = string.IsNullOrWhiteSpace(clientName) ? "iPhone" : clientName;
        StreamBadgeText.Text = "Starting stream...";
        if (_settings.KeepDisplayAwake)
            StartupManager.SetKeepDisplayAwake(true);

        if (!IsVisible)
        {
            Show();
        }
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
        _statsTimer.Start();
    }

    /// <summary>
    /// Called immediately whenever the iPhone starts streaming or flips Portrait <-> Landscape.
    /// Resizes the window to exact device aspect ratio with zero black bars!
    /// </summary>
    public void ApplyDeviceAspectSize(int videoWidth, int videoHeight, bool recenter)
    {
        if (videoWidth < 64 || videoHeight < 64) return;

        bool wasLandscape = _videoWidth > _videoHeight;
        bool isLandscape = videoWidth > videoHeight;
        bool orientationFlipped = _hasSizedForSession && (wasLandscape != isLandscape);

        _videoWidth = videoWidth;
        _videoHeight = videoHeight;

        if (_isFullscreen) return;
        if (_hasSizedForSession && !_settings.AutoResizeOnOrientationChange && !recenter)
            return;

        bool rotSwap = _manualRotation is 90 or 270;
        double effW = rotSwap ? videoHeight : videoWidth;
        double effH = rotSwap ? videoWidth : videoHeight;
        double aspect = effW / effH;

        Rect workArea = GetCurrentMonitorWorkArea();
        double fill = Math.Clamp(_settings.WindowScreenFillPercent, 40.0, 100.0) / 100.0;
        double chromeH = GetChromeExtraHeight();

        double maxVideoW = workArea.Width * fill;
        double maxVideoH = Math.Max(240, workArea.Height * fill - chromeH);

        double targetVideoW, targetVideoH;
        if (maxVideoW / maxVideoH > aspect)
        {
            targetVideoH = maxVideoH;
            targetVideoW = targetVideoH * aspect;
        }
        else
        {
            targetVideoW = maxVideoW;
            targetVideoH = targetVideoW / aspect;
        }

        double targetWinW = Math.Round(targetVideoW + 2);
        double targetWinH = Math.Round(targetVideoH + chromeH + 2);

        double centerX = (_hasSizedForSession && !recenter) ? (Left + Width / 2.0) : (workArea.Left + workArea.Width / 2.0);
        double centerY = (_hasSizedForSession && !recenter) ? (Top + Height / 2.0) : (workArea.Top + workArea.Height / 2.0);

        double newLeft = Math.Round(centerX - targetWinW / 2.0);
        double newTop = Math.Round(centerY - targetWinH / 2.0);

        // Keep window cleanly inside current monitor work area
        newLeft = Math.Clamp(newLeft, workArea.Left, Math.Max(workArea.Left, workArea.Right - targetWinW));
        newTop = Math.Clamp(newTop, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - targetWinH));

        Width = targetWinW;
        Height = targetWinH;
        Left = newLeft;
        Top = newTop;
        _hasSizedForSession = true;

        AirProLogger.Info("UI", $"Auto-sized mirror window to {targetWinW:F0}x{targetWinH:F0} for {videoWidth}x{videoHeight} ({(isLandscape ? "Landscape" : "Portrait")}).");

        if (orientationFlipped)
            ShowToast(isLandscape ? "Landscape Mode" : "Portrait Mode");
    }

    public void HideForDisconnect()
    {
        if (_isFullscreen)
            ToggleFullscreen();

        _statsTimer.Stop();
        ToastPopup.IsOpen = false;
        _hasSizedForSession = false;
        StartupManager.SetKeepDisplayAwake(false);

        if (IsVisible)
            Hide();
    }

    private void ApplyChromeStyle()
    {
        TitleBarRow.Height = _isFullscreen ? new GridLength(0) : new GridLength(32);
        StatsBarRow.Height = (!_isFullscreen && _showDetailedStats) ? new GridLength(22) : new GridLength(0);
        RootBorder.BorderThickness = _isFullscreen ? new Thickness(0) : new Thickness(1);
    }

    private double GetChromeExtraHeight()
    {
        double h = 0;
        if (!_isFullscreen)
        {
            h += 32;
            if (_showDetailedStats) h += 22;
        }
        return h;
    }

    private void RefreshTelemetry()
    {
        var snap = _stats.GetSnapshot();
        if (!snap.IsConnected) return;

        if (!string.IsNullOrWhiteSpace(snap.ClientName))
            DeviceTitleText.Text = snap.ClientName;

        string codec = snap.VideoCodec == VideoCodecType.Hevc ? "HEVC" : snap.VideoCodec == VideoCodecType.H264 ? "H.264" : "";
        if (snap.VideoWidth > 0 && snap.VideoHeight > 0)
        {
            StreamBadgeText.Text = $"{snap.VideoWidth}×{snap.VideoHeight} · {snap.CurrentFps:F0} fps";
            if (_showDetailedStats)
            {
                DetailedStatsText.Text =
                    $"{snap.CurrentFps:F1} fps  ·  {snap.BitrateMbps:F1} Mbps  ·  {codec}  ·  {snap.AudioCodec}  ·  {snap.ActiveDecoderName}  ·  Drop {snap.DroppedVideoFrames}";
            }
        }
    }

    private void ToggleFullscreen()
    {
        if (!_isFullscreen)
        {
            _restoreBounds = new Rect(Left, Top, Width, Height);
            _isFullscreen = true;
            ApplyChromeStyle();
            WindowState = WindowState.Maximized;
            ShowToast("Fullscreen — Press Esc or F11 to exit");
        }
        else
        {
            _isFullscreen = false;
            WindowState = WindowState.Normal;
            ApplyChromeStyle();
            if (_restoreBounds.Width > 100 && _restoreBounds.Height > 100)
            {
                Left = _restoreBounds.Left;
                Top = _restoreBounds.Top;
                Width = _restoreBounds.Width;
                Height = _restoreBounds.Height;
            }
        }
    }

    private void SaveScreenshot()
    {
        var frame = _videoPipeline.Renderer.CaptureBackBufferBgra();
        if (frame == null)
        {
            ShowToast("No video frame to capture yet");
            return;
        }

        try
        {
            var (pixels, w, h) = frame.Value;
            string folder = string.IsNullOrWhiteSpace(_settings.ScreenshotFolder)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "AirPro")
                : _settings.ScreenshotFolder;
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, $"AirPro_{DateTime.Now:yyyyMMdd_HHmmss}.png");

            var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, pixels, w * 4);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bmp));
            using var fs = File.Create(path);
            encoder.Save(fs);

            AirProLogger.Info("Screenshot", $"Saved {path}");
            ShowToast($"Screenshot saved: {Path.GetFileName(path)}");
        }
        catch (Exception ex)
        {
            AirProLogger.Warn("Screenshot", $"Failed to save PNG: {ex.Message}");
            ShowToast("Screenshot failed");
        }
    }

    private void ShowToast(string message)
    {
        ToastText.Text = message;
        ToastPopup.IsOpen = true;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private void UpdateButtonVisuals()
    {
        MuteWavesPath.Visibility = _isMuted ? Visibility.Collapsed : Visibility.Visible;
        MuteSlashPath.Visibility = _isMuted ? Visibility.Visible : Visibility.Collapsed;
        PinBtn.Foreground = Topmost ? BrushAccent : BrushMuted;
        StatsBtn.Foreground = _showDetailedStats ? BrushAccent : BrushMuted;
    }

    private (int Width, int Height) GetPhysicalPixels(int logicalW, int logicalH)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        return ((int)Math.Round(logicalW * dpi.DpiScaleX), (int)Math.Round(logicalH * dpi.DpiScaleY));
    }

    private Rect GetCurrentMonitorWorkArea()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            var screen = hwnd != nint.Zero
                ? System.Windows.Forms.Screen.FromHandle(hwnd)
                : System.Windows.Forms.Screen.PrimaryScreen;

            if (screen != null)
            {
                var dpi = VisualTreeHelper.GetDpi(this);
                var wa = screen.WorkingArea;
                return new Rect(wa.Left / dpi.DpiScaleX, wa.Top / dpi.DpiScaleY, wa.Width / dpi.DpiScaleX, wa.Height / dpi.DpiScaleY);
            }
        }
        catch { }

        return SystemParameters.WorkArea;
    }

    private void TopControlBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ToggleFullscreen();
            return;
        }
        if (!_isFullscreen)
        {
            try { DragMove(); } catch { }
        }
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F11)
        {
            ToggleFullscreen();
        }
        else if (e.Key == Key.Escape)
        {
            if (_isFullscreen) ToggleFullscreen();
        }
        else if (e.Key == Key.I && Keyboard.Modifiers == ModifierKeys.Control)
        {
            StatsBtn_Click(sender, e);
        }
        else if (e.Key == Key.M)
        {
            MuteBtn_Click(sender, e);
        }
        else if (e.Key == Key.R)
        {
            RotateBtn_Click(sender, e);
        }
        else if (e.Key == Key.S)
        {
            ScreenshotBtn_Click(sender, e);
        }
        else if (e.Key == Key.T)
        {
            PinBtn_Click(sender, e);
        }
    }

    private void StatsBtn_Click(object sender, RoutedEventArgs e)
    {
        _showDetailedStats = !_showDetailedStats;
        _settings.ShowStatsOverlay = _showDetailedStats;
        _settings.Save();
        ApplyChromeStyle();
        UpdateButtonVisuals();
    }

    private void MuteBtn_Click(object sender, RoutedEventArgs e)
    {
        _isMuted = !_isMuted;
        UpdateButtonVisuals();
        MuteToggled?.Invoke(_isMuted);
        ShowToast(_isMuted ? "Audio Muted" : "Audio Unmuted");
    }

    private void RotateBtn_Click(object sender, RoutedEventArgs e)
    {
        _manualRotation = (_manualRotation + 90) % 360;
        _videoPipeline.Renderer.RotationDegrees = _manualRotation;
        ApplyDeviceAspectSize(_videoWidth, _videoHeight, recenter: false);
        ShowToast($"Rotation: {_manualRotation}°");
    }

    private void ScreenshotBtn_Click(object sender, RoutedEventArgs e) => SaveScreenshot();

    private void PinBtn_Click(object sender, RoutedEventArgs e)
    {
        Topmost = !Topmost;
        UpdateButtonVisuals();
        AlwaysOnTopChanged?.Invoke(Topmost);
        ShowToast(Topmost ? "Pinned Always on Top" : "Unpinned");
    }

    private void FullscreenBtn_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();
    private void SettingsBtn_Click(object sender, RoutedEventArgs e) => SettingsRequested?.Invoke();

    private void CloseBtn_Click(object sender, RoutedEventArgs e)
    {
        HideForDisconnect();
        DisconnectRequested?.Invoke();
    }
}
