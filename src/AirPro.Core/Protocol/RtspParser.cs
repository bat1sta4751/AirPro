using System.Text;

namespace AirPro.Core.Protocol;

public sealed class RtspRequest
{
    public string Method { get; init; } = "";
    public string Uri { get; init; } = "";
    public string Protocol { get; init; } = "RTSP/1.0";
    public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);
    public byte[] Body { get; init; } = Array.Empty<byte>();

    public string? GetHeader(string name) => Headers.TryGetValue(name, out var v) ? v : null;
}

public static class RtspCodec
{
    private static readonly byte[] HeaderTerminator = Encoding.ASCII.GetBytes("\r\n\r\n");

    public static async Task<RtspRequest?> ReadRequestAsync(Stream stream, CancellationToken ct)
    {
        using var headerMs = new MemoryStream(512);
        byte[] oneByte = new byte[1];
        int matched = 0;

        while (true)
        {
            int read = await stream.ReadAsync(oneByte.AsMemory(0, 1), ct);
            if (read == 0)
            {
                return headerMs.Length == 0 ? null : throw new EndOfStreamException();
            }

            byte b = oneByte[0];
            headerMs.WriteByte(b);

            if (b == HeaderTerminator[matched])
            {
                matched++;
                if (matched == 4) break;
            }
            else
            {
                matched = b == HeaderTerminator[0] ? 1 : 0;
            }

            if (headerMs.Length > 64 * 1024)
                throw new InvalidDataException("RTSP header exceeded 64KB limit.");
        }

        string headerText = Encoding.ASCII.GetString(headerMs.GetBuffer(), 0, (int)headerMs.Length - 4);
        string[] lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0) return null;

        string[] parts = lines[0].Split(' ', 3);
        if (parts.Length < 3)
            throw new FormatException($"Malformed RTSP request line: {lines[0]}");

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon > 0)
            {
                string k = lines[i][..colon].Trim();
                string v = lines[i][(colon + 1)..].Trim();
                headers[k] = v;
            }
        }

        int contentLength = 0;
        if (headers.TryGetValue("Content-Length", out string? clStr))
            int.TryParse(clStr, out contentLength);

        byte[] body = Array.Empty<byte>();
        if (contentLength > 0)
        {
            if (contentLength > 8 * 1024 * 1024)
                throw new InvalidDataException($"RTSP body too large: {contentLength}");
            body = new byte[contentLength];
            await ReadExactAsync(stream, body, ct);
        }

        var req = new RtspRequest
        {
            Method = parts[0],
            Uri = parts[1],
            Protocol = parts[2],
            Body = body
        };
        foreach (var kvp in headers)
            req.Headers[kvp.Key] = kvp.Value;

        return req;
    }

    public static async Task WriteResponseAsync(
        Stream stream,
        string protocol,
        int statusCode,
        string statusText,
        string? cseq,
        string? contentType = null,
        byte[]? body = null,
        Dictionary<string, string>? extraHeaders = null,
        CancellationToken ct = default)
    {
        var sb = new StringBuilder(256);
        string proto = protocol.StartsWith("HTTP/", StringComparison.OrdinalIgnoreCase) ? "HTTP/1.1" : "RTSP/1.0";
        sb.Append($"{proto} {statusCode} {statusText}\r\n");
        sb.Append("Server: AirTunes/220.68\r\n");

        if (!string.IsNullOrEmpty(cseq))
            sb.Append($"CSeq: {cseq}\r\n");

        if (extraHeaders != null)
        {
            foreach (var kvp in extraHeaders)
                sb.Append($"{kvp.Key}: {kvp.Value}\r\n");
        }

        if (body != null && body.Length > 0)
        {
            if (!string.IsNullOrEmpty(contentType))
                sb.Append($"Content-Type: {contentType}\r\n");
            sb.Append($"Content-Length: {body.Length}\r\n");
        }
        else
        {
            sb.Append("Content-Length: 0\r\n");
        }

        sb.Append("\r\n");
        byte[] headerBytes = Encoding.ASCII.GetBytes(sb.ToString());
        await stream.WriteAsync(headerBytes, ct);
        if (body != null && body.Length > 0)
            await stream.WriteAsync(body, ct);
        await stream.FlushAsync(ct);
    }

    public static ValueTask ReadExactAsync(Stream stream, Memory<byte> buffer, CancellationToken ct)
    {
        return stream.ReadExactlyAsync(buffer, ct);
    }
}
