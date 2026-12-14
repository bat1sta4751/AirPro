using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using AirPro.Core.Protocol;

namespace AirPro.App.Services;

/// <summary>
/// Manages the Windows taskbar notification area (system tray) icon, live state icons,
/// tooltip telemetry, and quick-action context menu.
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private readonly ContextMenuStrip _menu;
    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _showMirrorItem;
    private readonly ToolStripMenuItem _alwaysOnTopItem;
    private readonly ToolStripMenuItem _disconnectItem;

    private readonly Icon _iconReady;
    private readonly Icon _iconConnected;
    private readonly Icon _iconBusy;

    public event Action? OpenSettingsRequested;
    public event Action? ShowMirrorRequested;
    public event Action? RestartServerRequested;
    public event Action? DisconnectRequested;
    public event Action<bool>? AlwaysOnTopToggled;
    public event Action? QuitRequested;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(nint hIcon);

    public TrayIconService(bool initialAlwaysOnTop)
    {
        _iconReady = CreateAirPlayIcon(Color.FromArgb(214, 199, 178), Color.FromArgb(26, 24, 22), false);
        _iconConnected = CreateAirPlayIcon(Color.FromArgb(214, 199, 178), Color.FromArgb(26, 24, 22), true);
        _iconBusy = CreateAirPlayIcon(Color.FromArgb(143, 133, 120), Color.FromArgb(26, 24, 22), false);

        _menu = new ContextMenuStrip();

        _statusItem = new ToolStripMenuItem("AirPro — Starting...") { Enabled = false };
        _showMirrorItem = new ToolStripMenuItem("Show Mirror Window", null, (_, _) => ShowMirrorRequested?.Invoke())
        {
            Enabled = false
        };
        _alwaysOnTopItem = new ToolStripMenuItem("Always on Top")
        {
            Checked = initialAlwaysOnTop
        };
        _alwaysOnTopItem.Click += (_, _) =>
        {
            _alwaysOnTopItem.Checked = !_alwaysOnTopItem.Checked;
            AlwaysOnTopToggled?.Invoke(_alwaysOnTopItem.Checked);
        };
        _disconnectItem = new ToolStripMenuItem("Disconnect iPhone", null, (_, _) => DisconnectRequested?.Invoke())
        {
            Enabled = false
        };

        var settingsItem = new ToolStripMenuItem("Settings...", null, (_, _) => OpenSettingsRequested?.Invoke());
        var restartItem = new ToolStripMenuItem("Restart AirPlay Server", null, (_, _) => RestartServerRequested?.Invoke());
        var quitItem = new ToolStripMenuItem("Quit AirPro", null, (_, _) => QuitRequested?.Invoke());

        _menu.Items.Add(_statusItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(_showMirrorItem);
        _menu.Items.Add(_alwaysOnTopItem);
        _menu.Items.Add(_disconnectItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(settingsItem);
        _menu.Items.Add(restartItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(quitItem);

        _notifyIcon = new NotifyIcon
        {
            Icon = _iconBusy,
            Text = "AirPro — Starting...",
            Visible = true,
            ContextMenuStrip = _menu
        };

        _notifyIcon.DoubleClick += (_, _) =>
        {
            if (_showMirrorItem.Enabled)
                ShowMirrorRequested?.Invoke();
            else
                OpenSettingsRequested?.Invoke();
        };
    }

    public void UpdateState(ServerState state, string statusText)
    {
        bool connected = state == ServerState.Connected;
        _notifyIcon.Icon = state switch
        {
            ServerState.Connected => _iconConnected,
            ServerState.Listening => _iconReady,
            _ => _iconBusy
        };

        string shortTip = statusText.Length > 60 ? statusText[..60] + "..." : statusText;
        _notifyIcon.Text = $"AirPro — {shortTip}";
        _statusItem.Text = statusText;
        _showMirrorItem.Enabled = connected;
        _disconnectItem.Enabled = connected;
    }

    public void SetAlwaysOnTopChecked(bool value)
    {
        _alwaysOnTopItem.Checked = value;
    }

    public void ShowNotification(string title, string message)
    {
        try
        {
            _notifyIcon.ShowBalloonTip(2500, title, message, ToolTipIcon.Info);
        }
        catch { }
    }

    private static Icon CreateAirPlayIcon(Color accent, Color bg, bool liveDot)
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            // Rounded monochrome charcoal badge
            using (var path = CreateRoundedRect(new Rectangle(1, 1, 30, 30), 7))
            using (var bgBrush = new SolidBrush(bg))
            using (var borderPen = new Pen(Color.FromArgb(75, 244, 244, 245), 1.2f))
            {
                g.FillPath(bgBrush, path);
                g.DrawPath(borderPen, path);
            }

            // AirPlay display frame
            using (var framePen = new Pen(accent, 2.3f) { LineJoin = LineJoin.Round })
            {
                g.DrawLine(framePen, 7, 20, 7, 9);
                g.DrawLine(framePen, 7, 9, 25, 9);
                g.DrawLine(framePen, 25, 9, 25, 20);
                g.DrawLine(framePen, 7, 20, 10, 20);
                g.DrawLine(framePen, 22, 20, 25, 20);
            }

            // AirPlay triangle pointer
            PointF[] tri = { new(16, 17.5f), new(10.5f, 24.5f), new(21.5f, 24.5f) };
            using (var triBrush = new SolidBrush(accent))
            {
                g.FillPolygon(triBrush, tri);
            }

            if (liveDot)
            {
                using var dotBrush = new SolidBrush(Color.FromArgb(52, 211, 153));
                g.FillEllipse(dotBrush, 22, 3, 7, 7);
            }
        }

        nint hIcon = bmp.GetHicon();
        try
        {
            return (Icon)Icon.FromHandle(hIcon).Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    private static GraphicsPath CreateRoundedRect(Rectangle r, int radius)
    {
        int d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public void Dispose()
    {
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _menu.Dispose();
        _iconReady.Dispose();
        _iconConnected.Dispose();
        _iconBusy.Dispose();
    }
}
