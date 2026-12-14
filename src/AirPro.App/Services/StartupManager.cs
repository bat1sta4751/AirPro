using System.Diagnostics;
using System.Runtime.InteropServices;
using AirPro.Core.Diagnostics;
using Microsoft.Win32;

namespace AirPro.App.Services;

/// <summary>
/// Manages Windows startup registry registration (HKCU Run), display sleep prevention
/// while mirroring, and Windows 11 DWM rounded corners / dark chrome styling.
/// </summary>
public static class StartupManager
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppValueName = "AirPro";

    [Flags]
    private enum ExecutionState : uint
    {
        ES_AWAYMODE_REQUIRED = 0x00000040,
        ES_CONTINUOUS = 0x80000000,
        ES_DISPLAY_REQUIRED = 0x00000002,
        ES_SYSTEM_REQUIRED = 0x00000001
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern ExecutionState SetThreadExecutionState(ExecutionState esFlags);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int attrValue, int attrSize);

    public static bool IsStartWithWindowsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(AppValueName) is string s && !string.IsNullOrWhiteSpace(s);
        }
        catch
        {
            return false;
        }
    }

    public static void SetStartWithWindows(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key == null) return;

            if (enabled)
            {
                string? exePath = Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(exePath))
                {
                    key.SetValue(AppValueName, $"\"{exePath}\" --tray");
                    AirProLogger.Info("Startup", $"Enabled Start with Windows: {exePath}");
                }
            }
            else
            {
                key.DeleteValue(AppValueName, throwOnMissingValue: false);
                AirProLogger.Info("Startup", "Disabled Start with Windows.");
            }
        }
        catch (Exception ex)
        {
            AirProLogger.Warn("Startup", $"Failed to update startup registry: {ex.Message}");
        }
    }

    public static void SetKeepDisplayAwake(bool awake)
    {
        try
        {
            if (awake)
                SetThreadExecutionState(ExecutionState.ES_CONTINUOUS | ExecutionState.ES_DISPLAY_REQUIRED | ExecutionState.ES_SYSTEM_REQUIRED);
            else
                SetThreadExecutionState(ExecutionState.ES_CONTINUOUS);
        }
        catch { }
    }

    public static void ApplyWindows11DarkChrome(nint hwnd, bool roundedCorners = true)
    {
        if (hwnd == nint.Zero) return;
        try
        {
            int dark = 1;
            DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int)); // DWMWA_USE_IMMERSIVE_DARK_MODE

            if (roundedCorners)
            {
                int pref = 2; // DWMWCP_ROUND
                DwmSetWindowAttribute(hwnd, 33, ref pref, sizeof(int)); // DWMWA_WINDOW_CORNER_PREFERENCE
            }
        }
        catch { }
    }
}
