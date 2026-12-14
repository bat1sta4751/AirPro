using System.Diagnostics;
using System.IO;
using System.Text;
using AirPro.Core.Diagnostics;

namespace AirPro.App.Services;

public static class FirewallHelper
{
    /// <summary>
    /// Prompts via Windows UAC to add inbound Windows Defender Firewall allow rules for AirPro.exe
    /// on Private and Domain profiles so iPhones on the local Wi-Fi network can discover mDNS (UDP 5353)
    /// and connect cleanly without exposing Public networks.
    /// </summary>
    public static bool AddFirewallRulesElevated()
    {
        try
        {
            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath) ||
                !Path.IsPathFullyQualified(exePath) ||
                !File.Exists(exePath) ||
                exePath.IndexOfAny(['"', '\r', '\n']) >= 0)
            {
                AirProLogger.Warn("Firewall", "Invalid executable path; aborted firewall rule update.");
                return false;
            }

            string escapedExe = exePath.Replace("'", "''");
            string psScript =
                "$ErrorActionPreference = 'Stop'\n" +
                $"$exe = '{escapedExe}'\n" +
                "$netsh = Join-Path $env:SystemRoot 'System32\\netsh.exe'\n" +
                "& $netsh advfirewall firewall delete rule name='AirPro AirPlay Receiver' 2>$null | Out-Null\n" +
                "& $netsh advfirewall firewall delete rule name='AirPro mDNS Discovery' 2>$null | Out-Null\n" +
                "& $netsh advfirewall firewall add rule name='AirPro AirPlay Receiver' dir=in action=allow \"program=$exe\" enable=yes profile=private,domain | Out-Null\n" +
                "if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }\n" +
                "& $netsh advfirewall firewall add rule name='AirPro mDNS Discovery' dir=in action=allow protocol=UDP localport=5353 enable=yes profile=private,domain | Out-Null\n" +
                "exit $LASTEXITCODE\n";

            string encodedCommand = Convert.ToBase64String(Encoding.Unicode.GetBytes(psScript));

            var psi = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
                Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encodedCommand}",
                Verb = "runas",
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };

            using var proc = Process.Start(psi);
            proc?.WaitForExit(15000);
            bool ok = proc?.ExitCode == 0;
            AirProLogger.Info("Firewall", ok
                ? "Windows Firewall allow rules applied for AirPro (Private/Domain)."
                : $"Firewall rule command exited with code {proc?.ExitCode}.");
            return ok;
        }
        catch (Exception ex)
        {
            AirProLogger.Warn("Firewall", $"Firewall setup cancelled or failed: {ex.Message}");
            return false;
        }
    }
}
