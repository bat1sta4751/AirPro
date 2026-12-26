using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using AirPro.Core.Config;
using AirPro.Core.Diagnostics;

namespace AirPro.Core.Discovery;

/// <summary>
/// Pure RFC 6762 / RFC 6763 multicast DNS (mDNS) responder advertising
/// _airplay._tcp.local and _raop._tcp.local across all active LAN interfaces
/// with zero external Bonjour dependency.
/// </summary>
public sealed class MdnsAdvertiser : IDisposable
{
    private static readonly IPAddress MulticastV4 = IPAddress.Parse("224.0.0.251");
    private const int MdnsPort = 5353;

    private readonly List<UdpClient> _sockets = new();
    private readonly List<IPAddress> _localAddresses = new();
    private CancellationTokenSource? _cts;
    private Task? _announceTask;

    private string _hostLabel = "airpro";
    private string _hostFqdn = "airpro.local";
    private string _deviceName = "AirPro";
    private string _airplayInstanceFqdn = "";
    private string _raopInstanceFqdn = "";
    private int _rtspPort = 7000;
    private string[] _airplayTxt = Array.Empty<string>();
    private string[] _raopTxt = Array.Empty<string>();

    public IReadOnlyList<IPAddress> ActiveAddresses => _localAddresses;

    public void Start(AirProSettings settings, string ed25519PublicKeyHex, int rtspPort)
    {
        Stop();

        _deviceName = string.IsNullOrWhiteSpace(settings.DeviceName) ? "AirPro" : settings.DeviceName.Trim();
        _rtspPort = rtspPort;

        string cleanHost = SanitizeHostLabel(Environment.MachineName);
        _hostLabel = $"{cleanHost}-airpro";
        _hostFqdn = $"{_hostLabel}.local";

        string macNoColons = settings.MacAddress.Replace(":", "").Replace("-", "").ToUpperInvariant();
        _airplayInstanceFqdn = $"{_deviceName}._airplay._tcp.local";
        _raopInstanceFqdn = $"{macNoColons}@{_deviceName}._raop._tcp.local";

        // UxPlay-verified AirPlay Mirroring + Audio feature bits:
        // Base (H.264): 0x5A7FFEE6,0x0  (bit 27 LegacyPairing ON, AirPlay2 RemoteControl OFF)
        // With HEVC H.265 (bit 42 ScreenMultiCodec): 0x5A7FFEE6,0x400
        bool enableHevc = settings.VideoCodec == VideoCodecPreference.HevcH265;
        string features = enableHevc ? "0x5A7FFEE6,0x400" : "0x5A7FFEE6,0x0";
        string flags = settings.PinMode != PinAccessMode.None ? "0x4c" : "0x4";
        string raopFlags = settings.PinMode != PinAccessMode.None ? "0x4c" : "0x4";

        _airplayTxt = BuildAirPlayTxtEntries(settings, ed25519PublicKeyHex, features, flags);
        _raopTxt = BuildRaopTxtEntries(ed25519PublicKeyHex, features, raopFlags, settings.PinMode != PinAccessMode.None);

        DiscoverLocalInterfaces();
        _cts = new CancellationTokenSource();

        foreach (var ip in _localAddresses)
        {
            try
            {
                var udp = new UdpClient(AddressFamily.InterNetwork);
                udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                udp.Client.Bind(new IPEndPoint(IPAddress.Any, MdnsPort));
                udp.JoinMulticastGroup(MulticastV4, ip);
                udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, ip.GetAddressBytes());
                udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 255);
                _sockets.Add(udp);
                _ = ListenLoopAsync(udp, ip, _cts.Token);
            }
            catch (Exception ex)
            {
                AirProLogger.Warn("mDNS", $"Could not bind multicast on {ip}: {ex.Message}");
            }
        }

        if (_sockets.Count == 0)
        {
            try
            {
                var fallback = new UdpClient(AddressFamily.InterNetwork);
                fallback.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                fallback.Client.Bind(new IPEndPoint(IPAddress.Any, MdnsPort));
                fallback.JoinMulticastGroup(MulticastV4);
                _sockets.Add(fallback);
                _ = ListenLoopAsync(fallback, _localAddresses.FirstOrDefault() ?? IPAddress.Loopback, _cts.Token);
            }
            catch (Exception ex)
            {
                AirProLogger.Error("mDNS", $"Failed to initialize mDNS socket: {ex.Message}");
                return;
            }
        }

        AirProLogger.Info("mDNS", $"Advertising '{_deviceName}' (HEVC={enableHevc}) on {string.Join(", ", _localAddresses)} port {_rtspPort}");
        _announceTask = PeriodicAnnounceLoopAsync(_cts.Token);
    }

    public void Stop()
    {
        try
        {
            if (_sockets.Count > 0)
            {
                SendAnnouncement(ttl: 0); // Goodbye packets so iOS clears stale cache
            }
        }
        catch { }

        try { _cts?.Cancel(); } catch { }
        foreach (var s in _sockets)
        {
            try { s.Close(); s.Dispose(); } catch { }
        }
        _sockets.Clear();
        _cts?.Dispose();
        _cts = null;
    }

    private void DiscoverLocalInterfaces()
    {
        _localAddresses.Clear();
        var withGateway = new List<IPAddress>();
        var withoutGateway = new List<IPAddress>();

        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            if (!nic.SupportsMulticast) continue;

            string desc = nic.Description.ToLowerInvariant();
            string name = nic.Name.ToLowerInvariant();
            if (desc.Contains("virtualbox") || desc.Contains("vmware") || desc.Contains("hyper-v") ||
                desc.Contains("wsl") || desc.Contains("vethernet") || desc.Contains("tailscale") ||
                desc.Contains("zerotier") || desc.Contains("hamachi") || desc.Contains("bluetooth") ||
                name.Contains("vethernet"))
                continue;

            var props = nic.GetIPProperties();
            bool hasGateway = props.GatewayAddresses.Any(g =>
                g.Address.AddressFamily == AddressFamily.InterNetwork &&
                !IPAddress.Any.Equals(g.Address));

            foreach (var ua in props.UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(ua.Address))
                    continue;

                byte[] bytes = ua.Address.GetAddressBytes();
                // CRITICAL: Never advertise APIPA link-local 169.254.x.x addresses — iOS hangs 5-15s trying them!
                if (bytes[0] == 169 && bytes[1] == 254)
                    continue;

                if (hasGateway)
                {
                    if (!withGateway.Contains(ua.Address))
                        withGateway.Add(ua.Address);
                }
                else if (!withoutGateway.Contains(ua.Address))
                {
                    withoutGateway.Add(ua.Address);
                }
            }
        }

        // Prefer active LAN interfaces with a default gateway so iOS connects immediately on first try
        if (withGateway.Count > 0)
            _localAddresses.AddRange(withGateway);
        else
            _localAddresses.AddRange(withoutGateway);
    }

    private async Task PeriodicAnnounceLoopAsync(CancellationToken ct)
    {
        try
        {
            // Burst announce quickly on startup so iPhone sees AirPro immediately
            for (int i = 0; i < 3 && !ct.IsCancellationRequested; i++)
            {
                SendAnnouncement(ttl: 120);
                await Task.Delay(350, ct);
            }

            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(45), ct);
                SendAnnouncement(ttl: 120);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AirProLogger.Warn("mDNS", $"Announce loop warning: {ex.Message}");
        }
    }

    private async Task ListenLoopAsync(UdpClient udp, IPAddress ifaceIp, CancellationToken ct)
    {
        var remoteMulticast = new IPEndPoint(MulticastV4, MdnsPort);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var result = await udp.ReceiveAsync(ct);
                byte[] buf = result.Buffer;
                if (buf.Length < 12) continue;

                ushort flags = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(2, 2));
                if ((flags & 0x8000) != 0) continue; // Response packet, ignore

                ushort qdCount = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(4, 2));
                int qCount = Math.Min((int)qdCount, 32);
                int offset = 12;
                bool relevant = false;
                bool unicastRequested = result.RemoteEndPoint.Port != MdnsPort;

                for (int i = 0; i < qCount && offset < buf.Length; i++)
                {
                    string qName = ReadDnsName(buf, ref offset);
                    if (offset + 4 > buf.Length) break;
                    ushort qType = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(offset, 2));
                    ushort qClass = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(offset + 2, 2));
                    if ((qClass & 0x8000) != 0) unicastRequested = true;
                    offset += 4;

                    string lower = qName.ToLowerInvariant();
                    if (lower == "_airplay._tcp.local" ||
                        lower == "_raop._tcp.local" ||
                        lower == "_services._dns-sd._udp.local" ||
                        lower == _airplayInstanceFqdn.ToLowerInvariant() ||
                        lower == _raopInstanceFqdn.ToLowerInvariant() ||
                        lower == _hostFqdn.ToLowerInvariant())
                    {
                        relevant = true;
                        break;
                    }
                }

                if (relevant)
                {
                    byte[] resp = BuildAnnouncementPacket(ifaceIp, ttl: 120);
                    if (unicastRequested)
                        await udp.SendAsync(resp, resp.Length, result.RemoteEndPoint);
                    await udp.SendAsync(resp, resp.Length, remoteMulticast);
                }
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch { }
        }
    }

    private void SendAnnouncement(uint ttl)
    {
        var target = new IPEndPoint(MulticastV4, MdnsPort);
        for (int i = 0; i < _sockets.Count; i++)
        {
            try
            {
                var ip = i < _localAddresses.Count ? _localAddresses[i] : (_localAddresses.FirstOrDefault() ?? IPAddress.Loopback);
                byte[] pkt = BuildAnnouncementPacket(ip, ttl);
                _sockets[i].Send(pkt, pkt.Length, target);
            }
            catch { }
        }
    }

    private byte[] BuildAnnouncementPacket(IPAddress ipv4, uint ttl)
    {
        using var ms = new MemoryStream(1024);

        // Header: ID=0, Flags=0x8400 (Response + Authoritative), QD=0, AN=9, NS=0, AR=0
        WriteUInt16BE(ms, 0);
        WriteUInt16BE(ms, 0x8400);
        WriteUInt16BE(ms, 0);
        WriteUInt16BE(ms, 9);
        WriteUInt16BE(ms, 0);
        WriteUInt16BE(ms, 0);

        // 1. _services._dns-sd._udp.local PTR _airplay._tcp.local
        WritePtrRecord(ms, "_services._dns-sd._udp.local", "_airplay._tcp.local", ttl, cacheFlush: false);
        // 2. _services._dns-sd._udp.local PTR _raop._tcp.local
        WritePtrRecord(ms, "_services._dns-sd._udp.local", "_raop._tcp.local", ttl, cacheFlush: false);
        // 3. _airplay._tcp.local PTR <Name>._airplay._tcp.local
        WritePtrRecord(ms, "_airplay._tcp.local", _airplayInstanceFqdn, ttl, cacheFlush: false);
        // 4. _raop._tcp.local PTR <MAC>@<Name>._raop._tcp.local
        WritePtrRecord(ms, "_raop._tcp.local", _raopInstanceFqdn, ttl, cacheFlush: false);
        // 5. SRV for _airplay._tcp.local
        WriteSrvRecord(ms, _airplayInstanceFqdn, _hostFqdn, (ushort)_rtspPort, ttl);
        // 6. TXT for _airplay._tcp.local
        WriteTxtRecord(ms, _airplayInstanceFqdn, _airplayTxt, ttl);
        // 7. SRV for _raop._tcp.local
        WriteSrvRecord(ms, _raopInstanceFqdn, _hostFqdn, (ushort)_rtspPort, ttl);
        // 8. TXT for _raop._tcp.local
        WriteTxtRecord(ms, _raopInstanceFqdn, _raopTxt, ttl);
        // 9. A record for host
        WriteARecord(ms, _hostFqdn, ipv4, ttl);

        return ms.ToArray();
    }

    private static void WritePtrRecord(MemoryStream ms, string name, string target, uint ttl, bool cacheFlush)
    {
        WriteDnsName(ms, name);
        WriteUInt16BE(ms, 12); // PTR
        WriteUInt16BE(ms, cacheFlush ? (ushort)0x8001 : (ushort)0x0001);
        WriteUInt32BE(ms, ttl);
        byte[] rdata = EncodeDnsName(target);
        WriteUInt16BE(ms, (ushort)rdata.Length);
        ms.Write(rdata);
    }

    private static void WriteSrvRecord(MemoryStream ms, string name, string targetHost, ushort port, uint ttl)
    {
        WriteDnsName(ms, name);
        WriteUInt16BE(ms, 33); // SRV
        WriteUInt16BE(ms, 0x8001); // IN + Cache Flush
        WriteUInt32BE(ms, ttl);
        byte[] hostBytes = EncodeDnsName(targetHost);
        WriteUInt16BE(ms, (ushort)(6 + hostBytes.Length));
        WriteUInt16BE(ms, 0); // priority
        WriteUInt16BE(ms, 0); // weight
        WriteUInt16BE(ms, port);
        ms.Write(hostBytes);
    }

    private static void WriteTxtRecord(MemoryStream ms, string name, string[] entries, uint ttl)
    {
        WriteDnsName(ms, name);
        WriteUInt16BE(ms, 16); // TXT
        WriteUInt16BE(ms, 0x8001);
        WriteUInt32BE(ms, ttl);

        using var txtMs = new MemoryStream(256);
        foreach (string entry in entries)
        {
            byte[] b = Encoding.UTF8.GetBytes(entry);
            if (b.Length > 255) continue;
            txtMs.WriteByte((byte)b.Length);
            txtMs.Write(b);
        }
        byte[] rdata = txtMs.ToArray();
        WriteUInt16BE(ms, (ushort)rdata.Length);
        ms.Write(rdata);
    }

    private static void WriteARecord(MemoryStream ms, string hostFqdn, IPAddress ipv4, uint ttl)
    {
        WriteDnsName(ms, hostFqdn);
        WriteUInt16BE(ms, 1); // A
        WriteUInt16BE(ms, 0x8001);
        WriteUInt32BE(ms, ttl);
        byte[] ipBytes = ipv4.GetAddressBytes();
        WriteUInt16BE(ms, (ushort)ipBytes.Length);
        ms.Write(ipBytes);
    }

    private static byte[] EncodeDnsName(string name)
    {
        using var ms = new MemoryStream(64);
        WriteDnsName(ms, name);
        return ms.ToArray();
    }

    private static void WriteDnsName(MemoryStream ms, string fqdn)
    {
        // Split carefully: service names may contain dots inside instance name only if escaped,
        // so split standard labels by '.'
        foreach (string label in fqdn.TrimEnd('.').Split('.'))
        {
            byte[] b = Encoding.UTF8.GetBytes(label);
            int len = Math.Min(b.Length, 63);
            ms.WriteByte((byte)len);
            ms.Write(b, 0, len);
        }
        ms.WriteByte(0);
    }

    private static string ReadDnsName(byte[] buf, ref int offset)
    {
        var sb = new StringBuilder();
        int origOffset = offset;
        bool jumped = false;
        int guard = 0;

        while (offset < buf.Length && guard++ < 64)
        {
            byte len = buf[offset];
            if (len == 0)
            {
                if (!jumped) offset++;
                break;
            }
            if ((len & 0xC0) == 0xC0)
            {
                if (offset + 1 >= buf.Length) break;
                int ptr = ((len & 0x3F) << 8) | buf[offset + 1];
                if (ptr < 0 || ptr >= buf.Length) break;
                if (!jumped) origOffset = offset + 2;
                jumped = true;
                offset = ptr;
                continue;
            }
            offset++;
            if (offset + len > buf.Length) break;
            if (sb.Length > 0) sb.Append('.');
            sb.Append(Encoding.UTF8.GetString(buf, offset, len));
            offset += len;
        }
        if (jumped) offset = origOffset;
        return sb.ToString();
    }

    private static void WriteUInt16BE(Stream s, ushort v)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(b, v);
        s.Write(b);
    }

    private static void WriteUInt32BE(Stream s, uint v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, v);
        s.Write(b);
    }

    private static string SanitizeHostLabel(string raw)
    {
        var sb = new StringBuilder();
        foreach (char c in raw.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c) || c == '-')
                sb.Append(c);
        }
        return sb.Length > 0 ? sb.ToString() : "airpro-pc";
    }

    public static string[] BuildAirPlayTxtEntries(AirProSettings settings, string ed25519PublicKeyHex, string features, string flags) => new[]
    {
        $"deviceid={settings.MacAddress.ToUpperInvariant()}",
        $"features={features}",
        $"flags={flags}",
        "model=AppleTV3,2",
        $"pi={settings.DeviceUuid}",
        $"pk={ed25519PublicKeyHex}",
        $"pw={(settings.PinMode != PinAccessMode.None ? "true" : "false")}",
        "srcvers=220.68",
        "vv=2"
    };

    public static string[] BuildRaopTxtEntries(string ed25519PublicKeyHex, string features, string raopFlags, bool passwordRequired = false) => new[]
    {
        "ch=2",
        "cn=0,1,2,3",
        "da=true",
        "et=0,3,5",
        $"ft={features}",
        "md=0,1,2",
        "am=AppleTV3,2",
        $"pk={ed25519PublicKeyHex}",
        $"pw={(passwordRequired ? "true" : "false")}",
        $"sf={raopFlags}",
        "sr=44100",
        "ss=16",
        "sv=false",
        "tp=UDP",
        "txtvers=1",
        "vn=65537",
        "vs=220.68",
        "vv=2"
    };

    public static byte[] EncodeTxtRecords(string[] entries)
    {
        using var ms = new MemoryStream(256);
        foreach (string entry in entries)
        {
            byte[] b = Encoding.UTF8.GetBytes(entry);
            if (b.Length > 255) continue;
            ms.WriteByte((byte)b.Length);
            ms.Write(b);
        }
        return ms.ToArray();
    }

    public static IReadOnlyList<IPAddress> GetActiveLanAddresses()
    {
        var withGateway = new List<IPAddress>();
        var withoutGateway = new List<IPAddress>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            string desc = nic.Description.ToLowerInvariant();
            if (desc.Contains("virtualbox") || desc.Contains("vmware") || desc.Contains("hyper-v") || desc.Contains("wsl") || desc.Contains("vethernet"))
                continue;
            var props = nic.GetIPProperties();
            bool hasGw = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.Any.Equals(g.Address));
            foreach (var ua in props.UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(ua.Address)) continue;
                byte[] b = ua.Address.GetAddressBytes();
                if (b[0] == 169 && b[1] == 254) continue;
                (hasGw ? withGateway : withoutGateway).Add(ua.Address);
            }
        }
        return withGateway.Count > 0 ? withGateway : withoutGateway;
    }

    public void Dispose() => Stop();
}
