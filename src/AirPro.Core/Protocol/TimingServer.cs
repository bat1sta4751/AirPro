using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using AirPro.Core.Diagnostics;

namespace AirPro.Core.Protocol;

/// <summary>
/// UDP NTP timing sync responder used by iOS to synchronize mirrored audio & video clocks.
/// </summary>
public sealed class TimingServer : IDisposable
{
    private UdpClient? _udp;
    private CancellationTokenSource? _cts;
    private static readonly long StartTicks = Stopwatch.GetTimestamp();

    public int Port { get; private set; }

    public int Start(int preferredPort)
    {
        Stop();
        try
        {
            _udp = new UdpClient(new IPEndPoint(IPAddress.Any, preferredPort));
        }
        catch
        {
            _udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
        }

        Port = ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;
        _cts = new CancellationTokenSource();
        _ = RunLoopAsync(_udp, _cts.Token);
        return Port;
    }

    private async Task RunLoopAsync(UdpClient udp, CancellationToken ct)
    {
        byte[] recvBuf = new byte[128];
        byte[] response = new byte[32];
        response[0] = 0x80;
        response[1] = 0xD3; // Timing response (0x53 | 0x80)
        response[2] = 0x00;
        response[3] = 0x07;

        var sock = udp.Client;
        EndPoint anyEp = new IPEndPoint(IPAddress.Any, 0);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var res = await sock.ReceiveFromAsync(recvBuf.AsMemory(), SocketFlags.None, anyEp, ct).ConfigureAwait(false);
                if (res.ReceivedBytes < 32) continue;
                byte payloadType = (byte)(recvBuf[1] & 0x7F);
                if (payloadType != 0x52) continue; // Timing request (0x52)

                ulong rxNtp = GetCurrentNtpTimestamp();

                // Reference timestamp <- client's transmit timestamp (bytes 24..31)
                Buffer.BlockCopy(recvBuf, 24, response, 8, 8);
                // Receive timestamp
                BinaryPrimitives.WriteUInt64BigEndian(response.AsSpan(16, 8), rxNtp);
                // Transmit timestamp
                BinaryPrimitives.WriteUInt64BigEndian(response.AsSpan(24, 8), GetCurrentNtpTimestamp());

                await sock.SendToAsync(response.AsMemory(), SocketFlags.None, res.RemoteEndPoint, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                AirProLogger.Debug("Timing", $"Timing packet error: {ex.Message}");
            }
        }
    }

    public static ulong GetCurrentNtpTimestamp()
    {
        double elapsedSeconds = (double)(Stopwatch.GetTimestamp() - StartTicks) / Stopwatch.Frequency;
        uint secs = (uint)elapsedSeconds;
        uint frac = (uint)((elapsedSeconds - secs) * 4294967296.0);
        return ((ulong)secs << 32) | frac;
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        try { _udp?.Close(); _udp?.Dispose(); } catch { }
        _udp = null;
        _cts?.Dispose();
        _cts = null;
    }

    public void Dispose() => Stop();
}
