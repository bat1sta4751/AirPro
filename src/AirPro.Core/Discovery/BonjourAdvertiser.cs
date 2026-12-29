using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using AirPro.Core.Config;
using AirPro.Core.Diagnostics;

namespace AirPro.Core.Discovery;

/// <summary>
/// Optional native Bonjour (dnssd.dll) service advertiser. If Apple Bonjour / mDNSResponder
/// is installed and running on Windows, registers _airplay._tcp and _raop._tcp cleanly via DNSServiceRegister.
/// </summary>
public sealed class BonjourAdvertiser : IDisposable
{
    private nint _dllHandle;
    private nint _airplayRef;
    private nint _raopRef;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DNSServiceRegisterDelegate(
        out nint sdRef,
        uint flags,
        uint interfaceIndex,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string regtype,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? domain,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? host,
        ushort portNetworkOrder,
        ushort txtLen,
        byte[] txtRecord,
        nint callBack,
        nint context);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void DNSServiceRefDeallocateDelegate(nint sdRef);

    private DNSServiceRegisterDelegate? _register;
    private DNSServiceRefDeallocateDelegate? _deallocate;

    public bool IsActive => _airplayRef != nint.Zero || _raopRef != nint.Zero;

    public bool TryStart(AirProSettings settings, string ed25519PublicKeyHex, int rtspPort)
    {
        Stop();

        if (!EnsureLoaded())
            return false;

        try
        {
            string deviceName = string.IsNullOrWhiteSpace(settings.DeviceName) ? "AirPro" : settings.DeviceName.Trim();
            string macNoColons = settings.MacAddress.Replace(":", "").Replace("-", "").ToUpperInvariant();
            bool enableHevc = settings.VideoCodec == VideoCodecPreference.HevcH265;
            string features = enableHevc ? "0x5A7FFEE6,0x400" : "0x5A7FFEE6,0x0";
            string flags = settings.PinMode != PinAccessMode.None ? "0x4c" : "0x4";
            string raopFlags = settings.PinMode != PinAccessMode.None ? "0x4c" : "0x4";

            byte[] airplayTxt = MdnsAdvertiser.EncodeTxtRecords(MdnsAdvertiser.BuildAirPlayTxtEntries(settings, ed25519PublicKeyHex, features, flags));
            byte[] raopTxt = MdnsAdvertiser.EncodeTxtRecords(MdnsAdvertiser.BuildRaopTxtEntries(ed25519PublicKeyHex, features, raopFlags, settings.PinMode != PinAccessMode.None));

            ushort netPort = BinaryPrimitives.ReverseEndianness((ushort)rtspPort);
            uint ifaceIndex = GetPrimaryLanInterfaceIndex();

            int err1 = _register!(out _airplayRef, 0, ifaceIndex, deviceName, "_airplay._tcp", null, null, netPort, (ushort)airplayTxt.Length, airplayTxt, nint.Zero, nint.Zero);
            int err2 = _register!(out _raopRef, 0, ifaceIndex, $"{macNoColons}@{deviceName}", "_raop._tcp", null, null, netPort, (ushort)raopTxt.Length, raopTxt, nint.Zero, nint.Zero);

            if (err1 == 0 && err2 == 0)
            {
                AirProLogger.Info("Bonjour", $"Registered '{deviceName}' via Bonjour dnssd.dll on port {rtspPort} (ifIndex={ifaceIndex}).");
                return true;
            }

            AirProLogger.Warn("Bonjour", $"DNSServiceRegister returned airplay={err1}, raop={err2} (Bonjour service may not be running).");
            Stop();
            return false;
        }
        catch (Exception ex)
        {
            AirProLogger.Warn("Bonjour", $"Bonjour registration failed: {ex.Message}");
            Stop();
            return false;
        }
    }

    private bool EnsureLoaded()
    {
        if (_register != null && _deallocate != null) return true;

        string[] candidates =
        {
            Path.Combine(Environment.SystemDirectory, "dnssd.dll"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Bonjour", "dnssd.dll"),
            Path.Combine(AppContext.BaseDirectory, "dnssd.dll"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "uxplay-windows", "dnssd.dll")
        };

        foreach (string path in candidates)
        {
            if (!File.Exists(path)) continue;
            if (NativeLibrary.TryLoad(path, out _dllHandle))
            {
                if (NativeLibrary.TryGetExport(_dllHandle, "DNSServiceRegister", out nint regPtr) &&
                    NativeLibrary.TryGetExport(_dllHandle, "DNSServiceRefDeallocate", out nint deallocPtr))
                {
                    _register = Marshal.GetDelegateForFunctionPointer<DNSServiceRegisterDelegate>(regPtr);
                    _deallocate = Marshal.GetDelegateForFunctionPointer<DNSServiceRefDeallocateDelegate>(deallocPtr);
                    return true;
                }
                NativeLibrary.Free(_dllHandle);
                _dllHandle = nint.Zero;
            }
        }
        return false;
    }

    private static uint GetPrimaryLanInterfaceIndex()
    {
        try
        {
            foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback) continue;
                string desc = nic.Description.ToLowerInvariant();
                if (desc.Contains("virtualbox") || desc.Contains("vmware") || desc.Contains("hyper-v") ||
                    desc.Contains("wsl") || desc.Contains("vethernet") || desc.Contains("tailscale"))
                    continue;
                var props = nic.GetIPProperties();
                bool hasGw = props.GatewayAddresses.Any(g =>
                    g.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
                    !System.Net.IPAddress.Any.Equals(g.Address));
                if (!hasGw) continue;

                var ipv4Props = props.GetIPv4Properties();
                if (ipv4Props != null && ipv4Props.Index > 0)
                    return (uint)ipv4Props.Index;
            }
        }
        catch { }
        return 0;
    }

    public void Stop()
    {
        if (_airplayRef != nint.Zero)
        {
            try { _deallocate?.Invoke(_airplayRef); } catch { }
            _airplayRef = nint.Zero;
        }
        if (_raopRef != nint.Zero)
        {
            try { _deallocate?.Invoke(_raopRef); } catch { }
            _raopRef = nint.Zero;
        }
    }

    public void Dispose() => Stop();
}
