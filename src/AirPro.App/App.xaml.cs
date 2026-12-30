using System.IO;
using System.Runtime;
using System.Windows;
using AirPro.App.Services;
using AirPro.App.Windows;
using AirPro.Core.Config;
using AirPro.Core.Diagnostics;
using AirPro.Core.Media;
using AirPro.Core.Protocol;
using AirPro.Media.Audio;
using AirPro.Media.Video;

namespace AirPro.App;

public partial class App : Application
{
    public static bool IsShuttingDown { get; private set; }

    private Mutex? _singleInstanceMutex;
    private AirProSettings _settings = null!;
    private AirPlayServer _server = null!;
    private VideoPipeline _videoPipeline = null!;
    private WasapiAudioPlayer _audioPlayer = null!;
    private TrayIconService _tray = null!;
    private MirrorWindow _mirrorWindow = null!;
    private SettingsWindow? _settingsWindow;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += (_, args) =>
        {
            AirProLogger.Error("App", $"Unhandled UI exception: {args.Exception}");
            AirProLogger.Flush();
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            AirProLogger.Error("App", $"Unhandled fatal exception: {args.ExceptionObject}");
            AirProLogger.Flush();
        };

        _singleInstanceMutex = new Mutex(true, "Global\\AirPro_SingleInstance_Mutex", out bool createdNew);
        if (!createdNew)
        {
            MessageBox.Show("AirPro is already running in your system tray.", "AirPro", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        bool isFirstRun = !File.Exists(AirProSettings.SettingsFilePath);
        _settings = AirProSettings.Load();
        _ = Task.Run(FfmpegNative.EnsureLoaded);

        _server = new AirPlayServer(_settings);
        _videoPipeline = new VideoPipeline(_settings, _server.Stats);
        _audioPlayer = new WasapiAudioPlayer
        {
            Volume = _settings.AudioVolume,
            Muted = _settings.AudioMuted
        };

        _mirrorWindow = new MirrorWindow(_videoPipeline, _server.Stats, _settings);
        _mirrorWindow.SettingsRequested += OpenSettings;
        _mirrorWindow.DisconnectRequested += () => _server.DisconnectCurrentClient();
        _mirrorWindow.MuteToggled += muted =>
        {
            _settings.AudioMuted = muted;
            _audioPlayer.Muted = muted;
            _settings.Save();
        };
        _mirrorWindow.AlwaysOnTopChanged += top =>
        {
            _settings.AlwaysOnTop = top;
            _tray.SetAlwaysOnTopChecked(top);
            _settings.Save();
        };

        _tray = new TrayIconService(_settings.AlwaysOnTop);
        _tray.OpenSettingsRequested += OpenSettings;
        _tray.ShowMirrorRequested += () => Dispatcher.Invoke(() =>
        {
            if (!_mirrorWindow.IsVisible) _mirrorWindow.Show();
            _mirrorWindow.WindowState = WindowState.Normal;
            _mirrorWindow.Activate();
        });
        _tray.RestartServerRequested += () => _ = RestartServerAsync();
        _tray.DisconnectRequested += () => _server.DisconnectCurrentClient();
        _tray.AlwaysOnTopToggled += top => Dispatcher.Invoke(() =>
        {
            _settings.AlwaysOnTop = top;
            _mirrorWindow.Topmost = top;
            _settings.Save();
        });
        _tray.QuitRequested += () => Dispatcher.Invoke(ShutdownApp);

        WireServerEvents();

        await _server.StartAsync(_settings);

        bool launchedWithTrayArg = e.Args.Any(a => a.Equals("--tray", StringComparison.OrdinalIgnoreCase));
        if (!launchedWithTrayArg && (isFirstRun || !_settings.StartMinimizedToTray))
        {
            OpenSettings();
        }
        else
        {
            _tray.ShowNotification("AirPro is Ready", $"Select '{_settings.DeviceName}' in iPhone Screen Mirroring.");
        }
    }

    private void WireServerEvents()
    {
        _server.StateChanged += (state, msg) => Dispatcher.BeginInvoke(() =>
        {
            _tray.UpdateState(state, msg);
        });

        _server.ClientConnected += (name, model, addr) =>
        {
            try { GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency; } catch { }
            _videoPipeline.ResetSession();
            if (_settings.EnableAudio)
                _audioPlayer.Start(_settings.AudioBufferMs);

            Dispatcher.BeginInvoke(() =>
            {
                if (_settings.AutoOpenOnConnect)
                {
                    _mirrorWindow.PrepareForConnection(name);
                }
            });
        };

        _server.VideoFormatChanged += fmt =>
        {
            _videoPipeline.OnVideoFormatChanged(fmt);
            Dispatcher.BeginInvoke(() =>
            {
                if (_settings.AutoOpenOnConnect && !_mirrorWindow.IsVisible)
                    _mirrorWindow.PrepareForConnection(_server.Stats.ClientName);

                _mirrorWindow.ApplyDeviceAspectSize(fmt.Width, fmt.Height, recenter: false);
            });
        };

        _server.VideoFrameReceived += frame =>
        {
            _videoPipeline.OnVideoFrameReceived(frame);
        };

        _server.AudioPcmReceived += pcm =>
        {
            if (_settings.EnableAudio)
            {
                if (!_audioPlayer.IsRunning)
                    _audioPlayer.Start(_settings.AudioBufferMs);
                _audioPlayer.SubmitPcm(pcm.Span);
            }
        };

        _server.VolumeChanged += linearVol =>
        {
            _audioPlayer.Volume = linearVol * _settings.AudioVolume;
        };

        _server.ClientDisconnected += reason =>
        {
            _audioPlayer.Stop();
            _videoPipeline.ResetSession();
            try { GCSettings.LatencyMode = GCLatencyMode.Interactive; } catch { }
            Dispatcher.BeginInvoke(() =>
            {
                if (_settings.AutoCloseOnDisconnect)
                    _mirrorWindow.HideForDisconnect();
            });
        };
    }

    private void OpenSettings()
    {
        Dispatcher.Invoke(() =>
        {
            if (_settingsWindow == null)
            {
                _settingsWindow = new SettingsWindow(_server, _settings);
                _settingsWindow.SettingsSaved += async (updated, restartNeeded) =>
                {
                    _videoPipeline.UpdateSettings(updated);
                    _audioPlayer.Volume = updated.AudioVolume;
                    _audioPlayer.Muted = updated.AudioMuted;
                    _mirrorWindow.UpdateSettings(updated);
                    _tray.SetAlwaysOnTopChecked(updated.AlwaysOnTop);

                    if (restartNeeded)
                        await RestartServerAsync();
                };
                _settingsWindow.RestartServerRequested += () => _ = RestartServerAsync();
                _settingsWindow.StopServerBeforeCodecChange = () =>
                {
                    _audioPlayer.Stop();
                    _videoPipeline.ResetSession();
                    _server.StopAsync().GetAwaiter().GetResult();
                };
                _settingsWindow.DisconnectRequested += () => _server.DisconnectCurrentClient();
                _settingsWindow.LiveAudioChanged += (vol, muted) =>
                {
                    _audioPlayer.Volume = vol;
                    _audioPlayer.Muted = muted;
                };
            }
            else
            {
                _settingsWindow.LoadFromSettings();
            }

            if (!_settingsWindow.IsVisible)
                _settingsWindow.Show();
            if (_settingsWindow.WindowState == WindowState.Minimized)
                _settingsWindow.WindowState = WindowState.Normal;
            _settingsWindow.Activate();
        });
    }

    private async Task RestartServerAsync()
    {
        _audioPlayer.Stop();
        _videoPipeline.ResetSession();
        Dispatcher.Invoke(() => _mirrorWindow.HideForDisconnect());
        await _server.RestartAsync(_settings);
    }

    private void ShutdownApp()
    {
        IsShuttingDown = true;
        AirProLogger.Info("App", "Shutting down AirPro...");
        try { StartupManager.SetKeepDisplayAwake(false); } catch { }
        try { _server.Dispose(); } catch { }
        try { _audioPlayer.Dispose(); } catch { }
        try { _videoPipeline.Dispose(); } catch { }
        try { _tray.Dispose(); } catch { }
        try { _mirrorWindow.Close(); } catch { }
        try { _settingsWindow?.Close(); } catch { }
        try { _singleInstanceMutex?.ReleaseMutex(); _singleInstanceMutex?.Dispose(); } catch { }
        try { AirProLogger.Flush(); } catch { }
        Shutdown();
    }
}
