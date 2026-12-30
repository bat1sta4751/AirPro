using System.Diagnostics;
using System.IO;
using System.Text;
using AirPro.Core.Diagnostics;

namespace AirPro.App.Services;

public static class FirewallHelper
{
    public const string ReceiverRuleName = "AirPro AirPlay Receiver";
    public const string MdnsRuleName = "AirPro mDNS Discovery";

    /// <summary>
    /// Non-elevated read-only check verifying both AirPro inbound Windows Firewall rules exist.
    /// </summary>
    public static bool AreFirewallRulesPresent()
    {
        try
        {
            return IsRulePresent(ReceiverRuleName) && IsRulePresent(MdnsRuleName);
        }
        catch (Exception ex)
        {
            AirProLogger.Warn("Firewall", $"Unable to query firewall rules: {ex.Message}");
            return false;
        }
    }

    private static bool IsRulePresent(string ruleName)
    {
        string netshPath = Path.Combine(Environment.SystemDirectory, "netsh.exe");
        if (!File.Exists(netshPath))
            return false;

        var psi = new ProcessStartInfo
        {
            FileName = netshPath,
            Arguments = $"advfirewall firewall show rule name=\"{ruleName}\"",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        using var proc = Process.Start(psi);
        if (proc == null)
            return false;

        if (!proc.WaitForExit(5000))
        {
            try { proc.Kill(); } catch { }
            return false;
        }

        return proc.ExitCode == 0;
    }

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
                $"& $netsh advfirewall firewall delete rule name='{ReceiverRuleName}' 2>$null | Out-Null\n" +
                $"& $netsh advfirewall firewall delete rule name='{MdnsRuleName}' 2>$null | Out-Null\n" +
                $"& $netsh advfirewall firewall add rule name='{ReceiverRuleName}' dir=in action=allow \"program=$exe\" enable=yes profile=private,domain | Out-Null\n" +
                "if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }\n" +
                $"& $netsh advfirewall firewall add rule name='{MdnsRuleName}' dir=in action=allow protocol=UDP localport=5353 enable=yes profile=private,domain | Out-Null\n" +
                "exit $LASTEXITCODE\n";

            return RunElevatedPowerShell(psScript,
                "Windows Firewall allow rules applied for AirPro (Private/Domain).",
                "Firewall rule command");
        }
        catch (Exception ex)
        {
            AirProLogger.Warn("Firewall", $"Firewall setup cancelled or failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Prompts via Windows UAC to remove both AirPro inbound Windows Defender Firewall rules.
    /// </summary>
    public static bool RemoveFirewallRulesElevated()
    {
        try
        {
            string psScript =
                "$ErrorActionPreference = 'Continue'\n" +
                "$netsh = Join-Path $env:SystemRoot 'System32\\netsh.exe'\n" +
                $"& $netsh advfirewall firewall delete rule name='{ReceiverRuleName}' 2>$null | Out-Null\n" +
                $"& $netsh advfirewall firewall delete rule name='{MdnsRuleName}' 2>$null | Out-Null\n" +
                "exit 0\n";

            return RunElevatedPowerShell(psScript,
                "Windows Firewall rules removed for AirPro.",
                "Firewall rule removal command");
        }
        catch (Exception ex)
        {
            AirProLogger.Warn("Firewall", $"Firewall removal cancelled or failed: {ex.Message}");
            return false;
        }
    }

    private static bool RunElevatedPowerShell(string psScript, string successMessage, string failureLabel)
    {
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
            ? successMessage
            : $"{failureLabel} exited with code {proc?.ExitCode}.");
        return ok;
    }
}
