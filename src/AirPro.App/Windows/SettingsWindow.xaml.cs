using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using AirPro.App.Services;
using AirPro.Core.Config;
using AirPro.Core.Diagnostics;
using AirPro.Core.Media;
using AirPro.Core.Protocol;

namespace AirPro.App.Windows;

public partial class SettingsWindow : Window
{
    private static readonly SolidColorBrush BrushConnected = CreateFrozenBrush(116, 198, 157);
    private static readonly SolidColorBrush BrushListening = CreateFrozenBrush(214, 199, 178);
    private static readonly SolidColorBrush BrushError = CreateFrozenBrush(229, 138, 126);
    private static readonly SolidColorBrush BrushIdle = CreateFrozenBrush(143, 133, 120);

    private readonly AirPlayServer _server;
    private readonly AirProSettings _settings;
    private readonly DispatcherTimer _statusTimer;
    private bool _loadingUi;
    private bool _codecBusy;
    private volatile bool _isVisible;

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    public event Action<AirProSettings, bool>? SettingsSaved;
    public event Action? RestartServerRequested;
    public event Action? DisconnectRequested;
    public event Action<double, bool>? LiveAudioChanged;
    public Action? StopServerBeforeCodecChange { get; set; }

    public SettingsWindow(AirPlayServer server, AirProSettings settings)
    {
        InitializeComponent();
        _server = server;
        _settings = settings;

        var version = Assembly.GetExecutingAssembly().GetName().Version;
        string versionText = version != null
            ? $"{version.Major}.{version.Minor}.{version.Build}"
            : "1.0.0";
        SidebarVersionText.Text = $"AirPro {versionText}  ·  D3D11";

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            StartupManager.ApplyWindows11DarkChrome(hwnd, roundedCorners: true);
        };

        LoadFromSettings();
        RefreshLogsFull();
        AirProLogger.EntryAdded += OnLogEntryAdded;

        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(750) };
        _statusTimer.Tick += (_, _) => RefreshLiveStatus();

        IsVisibleChanged += (_, _) =>
        {
            _isVisible = IsVisible;
            if (IsVisible)
            {
                RefreshLiveStatus();
                RefreshDependencyStatus();
                RefreshFirewallStatusAsync();
                RefreshLogsFull();
                _statusTimer.Start();
            }
            else
            {
                _statusTimer.Stop();
            }
        };

        Closing += (_, e) =>
        {
            if (!App.IsShuttingDown)
            {
                e.Cancel = true;
                Hide();
            }
            else
            {
                AirProLogger.EntryAdded -= OnLogEntryAdded;
                _statusTimer.Stop();
            }
        };
    }

    public void LoadFromSettings()
    {
        _loadingUi = true;
        try
        {
            DeviceNameBox.Text = _settings.DeviceName;
            StartWithWindowsToggle.IsChecked = StartupManager.IsStartWithWindowsEnabled() || _settings.StartWithWindows;
            StartMinimizedToggle.IsChecked = _settings.StartMinimizedToTray;
            KeepAwakeToggle.IsChecked = _settings.KeepDisplayAwake;
            AutoOpenToggle.IsChecked = _settings.AutoOpenOnConnect;
            AutoCloseToggle.IsChecked = _settings.AutoCloseOnDisconnect;
            AutoResizeToggle.IsChecked = _settings.AutoResizeOnOrientationChange;
            AlwaysOnTopToggle.IsChecked = _settings.AlwaysOnTop;
            ShowStatsToggle.IsChecked = _settings.ShowStatsOverlay;
            ScreenFillSlider.Value = Math.Clamp(_settings.WindowScreenFillPercent, 45, 100);
            ScreenFillLabel.Text = $"{ScreenFillSlider.Value:F0}%";

            SelectComboByTag(QualityPresetCombo, _settings.QualityPreset.ToString());
            CustomWidthBox.Text = _settings.CustomWidth.ToString();
            CustomHeightBox.Text = _settings.CustomHeight.ToString();
            CustomResPanel.Visibility = _settings.QualityPreset == QualityPreset.Custom ? Visibility.Visible : Visibility.Collapsed;

            SelectComboByTag(FpsCombo, _settings.TargetFps.ToString());
            SelectComboByTag(CodecCombo, _settings.VideoCodec.ToString());
            SelectComboByTag(DecoderCombo, _settings.DecoderEngine.ToString());
            LowLatencyToggle.IsChecked = _settings.LowLatencyMode;
            VSyncToggle.IsChecked = _settings.EnableVSync;
            OverscanToggle.IsChecked = _settings.OverscanCompensation;

            EnableAudioToggle.IsChecked = _settings.EnableAudio;
            MuteAudioToggle.IsChecked = _settings.AudioMuted;
            VolumeSlider.Value = Math.Round(_settings.AudioVolume * 100.0);
            VolumeLabel.Text = $"{VolumeSlider.Value:F0}%";
            AudioBufferSlider.Value = Math.Clamp(_settings.AudioBufferMs, 15, 120);
            AudioBufferLabel.Text = $"{AudioBufferSlider.Value:F0} ms";

            RefreshDependencyStatus();
            RefreshFirewallStatusAsync();

            SelectComboByTag(MdnsCombo, _settings.MdnsEngine.ToString());
            RtspPortBox.Text = _settings.RtspPort.ToString();
            VideoPortBox.Text = _settings.MirrorVideoPort.ToString();
            TimeoutBox.Text = _settings.DisconnectTimeoutSeconds.ToString();
        }
        finally
        {
            _loadingUi = false;
        }
    }

    private void RefreshDependencyStatus()
    {
        var status = FfmpegCodecManager.GetStatus();
        if (status.FfmpegAvailable)
        {
            FfmpegStatusDot.Fill = BrushConnected;
            FfmpegStatusTitle.Text = "FFmpeg Audio Codecs Installed";
            string origin = status.IsManagedInstall ? "managed app data" : "external / app folder";
            FfmpegStatusText.Text = $"Loaded from {status.FfmpegSource} ({origin}). Supports AAC-ELD, AAC-LC, ALAC, and HEVC/H.264 software fallback.";
        }
        else
        {
            FfmpegStatusDot.Fill = BrushError;
            FfmpegStatusTitle.Text = "FFmpeg Audio Codecs Missing — iPhone audio disabled";
            FfmpegStatusText.Text = $"Video mirroring still uses Windows Direct3D 11 hardware decoding. Click Install Codecs to download shared FFmpeg DLLs into {status.ManagedLibsDirectory}.";
        }

        BonjourStatusText.Text = status.BonjourAvailable
            ? "Bonjour (dnssd.dll): Installed"
            : "Bonjour (dnssd.dll): Not installed — built-in mDNS is used automatically";

        UninstallCodecsBtn.IsEnabled = !_codecBusy && status.HasManagedDlls;
        InstallCodecsBtn.IsEnabled = !_codecBusy;
        RepairCodecsBtn.IsEnabled = !_codecBusy;
    }

    private void RefreshFirewallStatusAsync()
    {
        _ = Task.Run(() =>
        {
            bool configured = FirewallHelper.AreFirewallRulesPresent();
            Dispatcher.BeginInvoke(() =>
            {
                FirewallStatusDot.Fill = configured ? BrushConnected : BrushListening;
                FirewallStatusText.Text = configured ? "Configured (Private/Domain)" : "Not Configured";
                FirewallStatusText.Foreground = configured ? BrushConnected : BrushListening;
            });
        });
    }

    private void SetCodecBusy(bool busy, string? progressMessage = null, double progressPercent = 0)
    {
        _codecBusy = busy;
        InstallCodecsBtn.IsEnabled = !busy;
        RepairCodecsBtn.IsEnabled = !busy;
        UninstallCodecsBtn.IsEnabled = !busy && FfmpegCodecManager.GetStatus().HasManagedDlls;

        if (busy)
        {
            CodecProgressPanel.Visibility = Visibility.Visible;
            CodecProgressBar.IsIndeterminate = progressPercent <= 0;
            CodecProgressBar.Value = Math.Clamp(progressPercent, 0, 100);
            CodecProgressText.Text = progressMessage ?? "Working...";
        }
        else
        {
            CodecProgressPanel.Visibility = Visibility.Collapsed;
            CodecProgressBar.IsIndeterminate = false;
            CodecProgressBar.Value = 0;
        }
    }

    private async Task RunCodecInstallOrRepairAsync(string actionLabel)
    {
        if (_codecBusy) return;
        SetCodecBusy(true, $"{actionLabel} FFmpeg audio codecs...", 0);

        var progress = new Progress<(string Message, double Percent)>(p =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                CodecProgressBar.IsIndeterminate = p.Percent <= 0;
                CodecProgressBar.Value = Math.Clamp(p.Percent, 0, 100);
                CodecProgressText.Text = p.Message;
            });
        });

        try
        {
            await Task.Run(async () =>
                await FfmpegCodecManager.InstallOrRepairAsync(
                    () => StopServerBeforeCodecChange?.Invoke(),
                    progress));

            RestartServerRequested?.Invoke();
            SaveHintText.Text = "FFmpeg audio codecs installed and server restarted.";
        }
        catch (Exception ex)
        {
            AirProLogger.Warn("Codecs", $"FFmpeg codec {actionLabel.ToLowerInvariant()} failed: {ex.Message}");
            SaveHintText.Text = $"Codec {actionLabel.ToLowerInvariant()} failed: {ex.Message}";
            // Ensure server is restarted if it was stopped before the error occurred.
            RestartServerRequested?.Invoke();
        }
        finally
        {
            SetCodecBusy(false);
            RefreshDependencyStatus();
        }
    }

    private async void InstallCodecsBtn_Click(object sender, RoutedEventArgs e) =>
        await RunCodecInstallOrRepairAsync("Installing");

    private async void RepairCodecsBtn_Click(object sender, RoutedEventArgs e) =>
        await RunCodecInstallOrRepairAsync("Repairing");

    private async void UninstallCodecsBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_codecBusy) return;
        SetCodecBusy(true, "Removing managed FFmpeg audio codecs...", 0);

        try
        {
            await Task.Run(() =>
                FfmpegCodecManager.UninstallManagedCodecs(() => StopServerBeforeCodecChange?.Invoke()));

            RestartServerRequested?.Invoke();
            SaveHintText.Text = "Managed FFmpeg audio codecs removed and server restarted.";
        }
        catch (Exception ex)
        {
            AirProLogger.Warn("Codecs", $"FFmpeg codec uninstall failed: {ex.Message}");
            SaveHintText.Text = $"Codec uninstall failed: {ex.Message}";
            RestartServerRequested?.Invoke();
        }
        finally
        {
            SetCodecBusy(false);
            RefreshDependencyStatus();
        }
    }

    private void RefreshLiveStatus()
    {
        var snap = _server.Stats.GetSnapshot();
        var state = _server.State;

        var brush = state switch
        {
            ServerState.Connected => BrushConnected,
            ServerState.Listening => BrushListening,
            ServerState.Error => BrushError,
            _ => BrushIdle
        };
        SidebarStatusDot.Fill = brush;
        ServerCardDot.Fill = brush;

        SidebarStatusLabel.Text = state switch
        {
            ServerState.Connected => "Mirroring Live",
            ServerState.Listening => "Ready",
            ServerState.Starting => "Starting...",
            ServerState.Error => "Error",
            _ => "Stopped"
        };

        SidebarStatusDetail.Text = snap.IsConnected
            ? $"{snap.ClientName} ({snap.VideoWidth}×{snap.VideoHeight} @ {snap.CurrentFps:F0}fps)"
            : $"Visible as '{_settings.DeviceName}'";

        ServerCardStatus.Text = state switch
        {
            ServerState.Connected => $"Connected to {snap.ClientName} ({snap.ClientAddress})",
            ServerState.Listening => $"Listening as '{_settings.DeviceName}'",
            ServerState.Starting => "Starting AirPlay Server...",
            ServerState.Error => "Server Error — Check Logs",
            _ => "Server Stopped"
        };

        string ips = _server.AdvertisedAddresses.Count > 0
            ? string.Join(", ", _server.AdvertisedAddresses)
            : "Local LAN";
        ServerNetworkInfoText.Text = $"LAN IP: {ips}  •  RTSP Port: {_server.ActiveRtspPort}  •  Discovery: {_server.ActiveMdnsMode}";

        ServerStreamInfoText.Text = snap.IsConnected
            ? $"{snap.VideoWidth}×{snap.VideoHeight} {(snap.IsLandscape ? "Landscape" : "Portrait")}  •  {snap.CurrentFps:F1} fps  •  {snap.BitrateMbps:F2} Mbps  •  {snap.VideoCodec}  •  {snap.ActiveDecoderName}  •  Dropped: {snap.DroppedVideoFrames}"
            : "Waiting for an iPhone on the same Wi-Fi network (Control Center → Screen Mirroring).";

        DisconnectClientBtn.IsEnabled = snap.IsConnected;
    }

    private void OnLogEntryAdded(LogEntry entry)
    {
        if (!_isVisible) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (!IsVisible) return;
            if (LogTextBox.Text.Length > 40000)
                RefreshLogsFull();
            else
            {
                LogTextBox.AppendText(entry + Environment.NewLine);
                LogTextBox.ScrollToEnd();
            }
        });
    }

    private void RefreshLogsFull()
    {
        var entries = AirProLogger.GetSnapshot();
        LogTextBox.Text = string.Join(Environment.NewLine, entries.Select(e => e.ToString())) + (entries.Count > 0 ? Environment.NewLine : "");
        LogTextBox.ScrollToEnd();
    }

    private void NavChanged(object sender, RoutedEventArgs e)
    {
        if (PageGeneral == null) return;
        PageGeneral.Visibility = NavGeneral.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageVideo.Visibility = NavVideo.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageAudio.Visibility = NavAudio.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageServer.Visibility = NavServer.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private void QualityPresetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CustomResPanel == null) return;
        string? tag = (QualityPresetCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        CustomResPanel.Visibility = tag == "Custom" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ScreenFillSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (ScreenFillLabel != null)
            ScreenFillLabel.Text = $"{ScreenFillSlider.Value:F0}%";
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (VolumeLabel != null)
            VolumeLabel.Text = $"{VolumeSlider.Value:F0}%";
        if (!_loadingUi)
            LiveAudioChanged?.Invoke(VolumeSlider.Value / 100.0, MuteAudioToggle.IsChecked == true);
    }

    private void AudioBufferSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (AudioBufferLabel != null)
            AudioBufferLabel.Text = $"{AudioBufferSlider.Value:F0} ms";
    }

    private void SaveApplyBtn_Click(object sender, RoutedEventArgs e)
    {
        string prevName = _settings.DeviceName;
        var prevPreset = _settings.QualityPreset;
        int prevCw = _settings.CustomWidth;
        int prevCh = _settings.CustomHeight;
        int prevFps = _settings.TargetFps;
        var prevCodec = _settings.VideoCodec;
        var prevMdns = _settings.MdnsEngine;
        int prevPort = _settings.RtspPort;
        int prevVideoPort = _settings.MirrorVideoPort;
        bool prevAudio = _settings.EnableAudio;

        _settings.DeviceName = string.IsNullOrWhiteSpace(DeviceNameBox.Text) ? "AirPro" : DeviceNameBox.Text.Trim();
        _settings.StartWithWindows = StartWithWindowsToggle.IsChecked == true;
        _settings.StartMinimizedToTray = StartMinimizedToggle.IsChecked == true;
        _settings.KeepDisplayAwake = KeepAwakeToggle.IsChecked == true;
        _settings.AutoOpenOnConnect = AutoOpenToggle.IsChecked == true;
        _settings.AutoCloseOnDisconnect = AutoCloseToggle.IsChecked == true;
        _settings.AutoResizeOnOrientationChange = AutoResizeToggle.IsChecked == true;
        _settings.AlwaysOnTop = AlwaysOnTopToggle.IsChecked == true;
        _settings.ShowStatsOverlay = ShowStatsToggle.IsChecked == true;
        _settings.WindowScreenFillPercent = Math.Round(ScreenFillSlider.Value);

        if (Enum.TryParse<QualityPreset>(GetSelectedTag(QualityPresetCombo), out var preset))
            _settings.QualityPreset = preset;
        if (int.TryParse(CustomWidthBox.Text, out int cw))
            _settings.CustomWidth = Math.Clamp(cw, 640, 3840);
        if (int.TryParse(CustomHeightBox.Text, out int ch))
            _settings.CustomHeight = Math.Clamp(ch, 480, 2160);
        if (int.TryParse(GetSelectedTag(FpsCombo), out int fps))
            _settings.TargetFps = fps;
        if (Enum.TryParse<VideoCodecPreference>(GetSelectedTag(CodecCombo), out var codec))
            _settings.VideoCodec = codec;
        if (Enum.TryParse<DecoderEnginePreference>(GetSelectedTag(DecoderCombo), out var dec))
            _settings.DecoderEngine = dec;

        _settings.LowLatencyMode = LowLatencyToggle.IsChecked == true;
        _settings.EnableVSync = VSyncToggle.IsChecked == true;
        _settings.OverscanCompensation = OverscanToggle.IsChecked == true;

        _settings.EnableAudio = EnableAudioToggle.IsChecked == true;
        _settings.AudioMuted = MuteAudioToggle.IsChecked == true;
        _settings.AudioVolume = VolumeSlider.Value / 100.0;
        _settings.AudioBufferMs = (int)Math.Round(AudioBufferSlider.Value);

        if (Enum.TryParse<MdnsEnginePreference>(GetSelectedTag(MdnsCombo), out var mdns))
            _settings.MdnsEngine = mdns;
        if (int.TryParse(RtspPortBox.Text, out int rp) && rp is >= 1024 and <= 65535)
            _settings.RtspPort = rp;
        if (int.TryParse(VideoPortBox.Text, out int vp) && vp is >= 1024 and <= 65535)
            _settings.MirrorVideoPort = vp;
        if (int.TryParse(TimeoutBox.Text, out int to) && to is >= 4 and <= 60)
            _settings.DisconnectTimeoutSeconds = to;

        StartupManager.SetStartWithWindows(_settings.StartWithWindows);
        _settings.Save();

        bool requiresRestart =
            prevName != _settings.DeviceName ||
            prevPreset != _settings.QualityPreset ||
            prevCw != _settings.CustomWidth ||
            prevCh != _settings.CustomHeight ||
            prevFps != _settings.TargetFps ||
            prevCodec != _settings.VideoCodec ||
            prevMdns != _settings.MdnsEngine ||
            prevPort != _settings.RtspPort ||
            prevVideoPort != _settings.MirrorVideoPort ||
            prevAudio != _settings.EnableAudio;

        SettingsSaved?.Invoke(_settings, requiresRestart);
        SaveHintText.Text = requiresRestart
            ? "Settings saved — AirPlay server restarted with new profile."
            : "Settings saved and applied.";
    }

    private void RestartServerBtn_Click(object sender, RoutedEventArgs e)
    {
        RestartServerRequested?.Invoke();
        SaveHintText.Text = "AirPlay server restarted.";
    }

    private void DisconnectClientBtn_Click(object sender, RoutedEventArgs e) => DisconnectRequested?.Invoke();

    private void FirewallBtn_Click(object sender, RoutedEventArgs e)
    {
        bool ok = FirewallHelper.AddFirewallRulesElevated();
        SaveHintText.Text = ok
            ? "Windows Firewall allow rules added for AirPro (Private/Domain)."
            : "Firewall rule update was cancelled or requires Administrator approval.";
        RefreshFirewallStatusAsync();
    }

    private void FirewallRemoveBtn_Click(object sender, RoutedEventArgs e)
    {
        bool ok = FirewallHelper.RemoveFirewallRulesElevated();
        SaveHintText.Text = ok
            ? "Windows Firewall rules removed for AirPro."
            : "Firewall rule removal was cancelled or requires Administrator approval.";
        RefreshFirewallStatusAsync();
    }

    private void CopyLogsBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(LogTextBox.Text);
            SaveHintText.Text = "Diagnostic logs copied to clipboard.";
        }
        catch { }
    }

    private void ClearLogsBtn_Click(object sender, RoutedEventArgs e)
    {
        AirProLogger.Clear();
        LogTextBox.Clear();
    }

    private void CloseBtn_Click(object sender, RoutedEventArgs e) => Hide();

    private static void SelectComboByTag(ComboBox combo, string tag)
    {
        foreach (var item in combo.Items)
        {
            if (item is ComboBoxItem cbi && string.Equals(cbi.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = cbi;
                return;
            }
        }
        if (combo.Items.Count > 0) combo.SelectedIndex = 0;
    }

    private static string GetSelectedTag(ComboBox combo) =>
        (combo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "";
}
