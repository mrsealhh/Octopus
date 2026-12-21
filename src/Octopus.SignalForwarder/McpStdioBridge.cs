using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Octopus.SignalForwarder;

internal readonly record struct LoopbackHttpRequest(string Url, string? Authorization, string Body);

internal readonly record struct LoopbackHttpResponse(int StatusCode, string Body);

internal readonly record struct LoopbackHttpEndpoint(IPAddress Address, string HostHeader, int Port, string PathAndQuery, string RawUrl);

/// <summary>
/// Minimal NativeAOT MCP stdio-to-loopback-HTTP bridge invoked via <c>octopus-signal --mcp</c>.
/// Uses a direct TCP loopback HTTP/1.1 client (no proxy, no redirect following, no <c>System.Net.Http</c> / TLS stack)
/// so <c>octopus-signal</c> stays tiny and starts in milliseconds.
/// </summary>
internal static class McpStdioBridge
{
    public const string UrlVariable = "OCTOPUS_COLLAB_URL";
    public const string TokenVariable = "OCTOPUS_COLLAB_TOKEN";
    private const int MaxMessageBytes = 4 * 1024 * 1024;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(120);

    public static bool IsMcpInvocation(IReadOnlyList<string> args) =>
        args.Count > 0 && string.Equals(args[0], "--mcp", StringComparison.Ordinal);

    public static async Task<int> RunAsync(
        IReadOnlyList<string> args,
        IReadOnlyDictionary<string, string> environment,
        Stream stdin,
        Stream stdout,
        Func<LoopbackHttpRequest, CancellationToken, Task<LoopbackHttpResponse>>? transport = null,
        CancellationToken cancellationToken = default)
    {
        if (HasDisallowedTokenArgument(args))
        {
            return 1;
        }

        var url = ResolveArgOrEnv(args, "--url", environment, UrlVariable);
        var token = environment.TryGetValue(TokenVariable, out var envToken) ? envToken : null;

        if (string.IsNullOrWhiteSpace(url)
            || string.IsNullOrWhiteSpace(token)
            || !TryParseLoopbackHttpEndpoint(url, out var endpoint))
        {
            return 1;
        }

        var sendAsync = transport ?? ((req, ct) => SendLoopbackHttpPostAsync(endpoint, req.Authorization, req.Body, ct));

        using var reader = new StreamReader(stdin, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, bufferSize: 16 * 1024, leaveOpen: true);
        var writeGate = new SemaphoreSlim(1, 1);

        while (!cancellationToken.IsCancellationRequested)
        {
            var payload = await ReadNextMessageAsync(reader, cancellationToken).ConfigureAwait(false);
            if (payload is null)
            {
                break;
            }
            if (string.IsNullOrWhiteSpace(payload))
            {
                continue;
            }

            var response = await ForwardRequestAsync(sendAsync, endpoint.RawUrl, token, payload, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(response))
            {
                var line = NormalizeSingleLine(response) + "\n";
                var bytes = Encoding.UTF8.GetBytes(line);
                await writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    await stdout.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                    await stdout.FlushAsync(cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    writeGate.Release();
                }
            }
        }

        return 0;
    }

    internal static bool TryParseLoopbackHttpEndpoint(string url, out LoopbackHttpEndpoint endpoint)
    {
        endpoint = default;
        var trimmed = url.Trim();
        const string httpPrefix = "http://";
        if (!trimmed.StartsWith(httpPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var rest = trimmed[httpPrefix.Length..];
        var pathStart = rest.IndexOfAny(['/', '?', '#']);
        var authority = pathStart >= 0 ? rest[..pathStart] : rest;
        var pathAndQuery = pathStart >= 0 ? rest[pathStart..] : "/";
        var fragmentIndex = pathAndQuery.IndexOf('#');
        if (fragmentIndex >= 0)
        {
            pathAndQuery = pathAndQuery[..fragmentIndex];
        }
        if (pathAndQuery.Length == 0 || pathAndQuery[0] != '/')
        {
            pathAndQuery = "/" + pathAndQuery;
        }

        if (authority.Length == 0 || authority.Contains('@') || authority.IndexOfAny(['\r', '\n', ' ']) >= 0
            || pathAndQuery.IndexOfAny(['\r', '\n', ' ']) >= 0)
        {
            return false;
        }

        string host;
        int port;
        if (authority[0] == '[')
        {
            var closeBracket = authority.IndexOf(']');
            if (closeBracket < 2)
            {
                return false;
            }
            host = authority[1..closeBracket];
            var portPart = authority[(closeBracket + 1)..];
            if (portPart.Length == 0)
            {
                port = 80;
            }
            else if (portPart[0] != ':' || !int.TryParse(portPart[1..], NumberStyles.None, CultureInfo.InvariantCulture, out port)
                || port is < 1 or > 65535)
            {
                return false;
            }
        }
        else
        {
            var colon = authority.LastIndexOf(':');
            if (colon >= 0)
            {
                host = authority[..colon];
                if (!int.TryParse(authority[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out port)
                    || port is < 1 or > 65535)
                {
                    return false;
                }
            }
            else
            {
                host = authority;
                port = 80;
            }
        }

        IPAddress address;
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            address = IPAddress.Loopback;
        }
        else if (IPAddress.TryParse(host, out var parsed) && IPAddress.IsLoopback(parsed))
        {
            address = parsed;
        }
        else
        {
            return false;
        }

        endpoint = new LoopbackHttpEndpoint(address, authority, port, pathAndQuery, trimmed);
        return true;
    }

    private static async Task<LoopbackHttpResponse> SendLoopbackHttpPostAsync(
        LoopbackHttpEndpoint endpoint,
        string? authorization,
        string body,
        CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(RequestTimeout);
        var ct = timeoutCts.Token;

        var bodyBytes = Encoding.UTF8.GetBytes(body);
        var headerBuilder = new StringBuilder(256);
        headerBuilder.Append("POST ").Append(endpoint.PathAndQuery).Append(" HTTP/1.1\r\n");
        headerBuilder.Append("Host: ").Append(endpoint.HostHeader).Append("\r\n");
        headerBuilder.Append("Accept: application/json\r\n");
        headerBuilder.Append("Content-Type: application/json; charset=utf-8\r\n");
        headerBuilder.Append("Content-Length: ").Append(bodyBytes.Length.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        headerBuilder.Append("Connection: close\r\n");
        if (!string.IsNullOrWhiteSpace(authorization))
        {
            headerBuilder.Append("Authorization: ").Append(authorization).Append("\r\n");
        }
        headerBuilder.Append("\r\n");

        var headerBytes = Encoding.ASCII.GetBytes(headerBuilder.ToString());

        using var socket = new Socket(endpoint.Address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        socket.NoDelay = true;
        await socket.ConnectAsync(new IPEndPoint(endpoint.Address, endpoint.Port), ct).ConfigureAwait(false);

        using var stream = new NetworkStream(socket, ownsSocket: false);
        await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);
        if (bodyBytes.Length > 0)
        {
            await stream.WriteAsync(bodyBytes, ct).ConfigureAwait(false);
        }
        await stream.FlushAsync(ct).ConfigureAwait(false);

        return await ReadHttpResponseAsync(stream, ct).ConfigureAwait(false);
    }

    internal static async Task<LoopbackHttpResponse> ReadHttpResponseAsync(Stream stream, CancellationToken ct)
    {
        using var raw = new MemoryStream();
        var buffer = new byte[8192];
        var headerEnd = -1;

        while (headerEnd < 0)
        {
            var n = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (n <= 0)
            {
                throw new IOException("Unexpected EOF while reading HTTP response headers.");
            }
            if (raw.Length + n > MaxMessageBytes)
            {
                throw new IOException("HTTP response headers exceeded maximum size.");
            }
            raw.Write(buffer, 0, n);
            headerEnd = FindHeaderEnd(raw.GetBuffer().AsSpan(0, (int)raw.Length));
        }

        var headerText = Encoding.ASCII.GetString(raw.GetBuffer(), 0, headerEnd);
        var headerLines = headerText.Split("\r\n", StringSplitOptions.None);
        if (headerLines.Length == 0)
        {
            throw new IOException("Empty HTTP status line.");
        }

        var statusParts = headerLines[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (statusParts.Length < 2 || !int.TryParse(statusParts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var statusCode))
        {
            throw new IOException($"Malformed HTTP status line: {headerLines[0]}");
        }

        int? contentLength = null;
        var chunked = false;
        for (var i = 1; i < headerLines.Length; i++)
        {
            var colon = headerLines[i].IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }
            var name = headerLines[i][..colon].Trim();
            var value = headerLines[i][(colon + 1)..].Trim();
            if (string.Equals(name, "Content-Length", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedLen))
            {
                contentLength = parsedLen;
            }
            else if (string.Equals(name, "Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
                && value.Contains("chunked", StringComparison.OrdinalIgnoreCase))
            {
                chunked = true;
            }
        }

        var bodyOffset = headerEnd + 4;
        var initialBodyCount = (int)raw.Length - bodyOffset;
        using var bodyStream = new MemoryStream();
        if (initialBodyCount > 0)
        {
            bodyStream.Write(raw.GetBuffer(), bodyOffset, initialBodyCount);
        }

        if (contentLength is { } expected)
        {
            if (expected > MaxMessageBytes)
            {
                throw new IOException("HTTP response body exceeded maximum size.");
            }
            while (bodyStream.Length < expected)
            {
                var toRead = Math.Min(buffer.Length, expected - (int)bodyStream.Length);
                var n = await stream.ReadAsync(buffer.AsMemory(0, toRead), ct).ConfigureAwait(false);
                if (n <= 0)
                {
                    break;
                }
                bodyStream.Write(buffer, 0, n);
            }
            var len = Math.Min((int)bodyStream.Length, expected);
            return new LoopbackHttpResponse(statusCode, Encoding.UTF8.GetString(bodyStream.GetBuffer(), 0, len));
        }

        while (true)
        {
            var n = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (n <= 0)
            {
                break;
            }
            if (bodyStream.Length + n > MaxMessageBytes)
            {
                throw new IOException("HTTP response body exceeded maximum size.");
            }
            bodyStream.Write(buffer, 0, n);
        }

        if (chunked)
        {
            return new LoopbackHttpResponse(statusCode, DecodeChunked(bodyStream.GetBuffer().AsSpan(0, (int)bodyStream.Length)));
        }

        return new LoopbackHttpResponse(statusCode, Encoding.UTF8.GetString(bodyStream.GetBuffer(), 0, (int)bodyStream.Length));
    }

    private static int FindHeaderEnd(ReadOnlySpan<byte> data)
    {
        for (var i = 0; i <= data.Length - 4; i++)
        {
            if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
            {
                return i;
            }
        }
        return -1;
    }

    private static string DecodeChunked(ReadOnlySpan<byte> data)
    {
        using var output = new MemoryStream(data.Length);
        var pos = 0;
        while (pos < data.Length)
        {
            var lineEnd = -1;
            for (var i = pos; i <= data.Length - 2; i++)
            {
                if (data[i] == '\r' && data[i + 1] == '\n')
                {
                    lineEnd = i;
                    break;
                }
            }
            if (lineEnd < 0)
            {
                break;
            }
            var sizeLine = Encoding.ASCII.GetString(data[pos..lineEnd]);
            var semi = sizeLine.IndexOf(';');
            if (semi >= 0)
            {
                sizeLine = sizeLine[..semi];
            }
            if (!int.TryParse(sizeLine.Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var chunkSize) || chunkSize < 0)
            {
                break;
            }
            pos = lineEnd + 2;
            if (chunkSize == 0)
            {
                break;
            }
            var available = Math.Min(chunkSize, data.Length - pos);
            output.Write(data.Slice(pos, available));
            pos += available;
            if (pos + 2 <= data.Length && data[pos] == '\r' && data[pos + 1] == '\n')
            {
                pos += 2;
            }
        }
        return Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length);
    }

    private static async Task<string?> ReadNextMessageAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        while (true)
        {
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                return null;
            }
            var trimmed = line.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            // Support optional LSP-style Content-Length framing in addition to standard MCP NDJSON lines.
            if (trimmed.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
            {
                if (!int.TryParse(trimmed["Content-Length:".Length..].Trim(), out var contentLength)
                    || contentLength <= 0 || contentLength > MaxMessageBytes)
                {
                    return "";
                }
                // Consume remaining headers until the blank line separator.
                while (true)
                {
                    var headerLine = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                    if (headerLine is null) return null;
                    if (headerLine.Length == 0) break;
                }
                var chars = new char[contentLength];
                var read = 0;
                while (read < contentLength)
                {
                    var n = await reader.ReadAsync(chars.AsMemory(read, contentLength - read), cancellationToken).ConfigureAwait(false);
                    if (n <= 0) return null;
                    read += n;
                }
                return new string(chars, 0, read);
            }

            if (Encoding.UTF8.GetByteCount(trimmed) > MaxMessageBytes)
            {
                return "";
            }
            return trimmed;
        }
    }

    private static async Task<string?> ForwardRequestAsync(
        Func<LoopbackHttpRequest, CancellationToken, Task<LoopbackHttpResponse>> sendAsync,
        string url,
        string? token,
        string requestJson,
        CancellationToken cancellationToken)
    {
        try
        {
            var auth = string.IsNullOrWhiteSpace(token) ? null : $"Bearer {token}";
            var res = await sendAsync(new LoopbackHttpRequest(url, auth, requestJson), cancellationToken).ConfigureAwait(false);
            if (res.StatusCode is 202 or 204)
            {
                return null;
            }
            if (res.StatusCode is >= 200 and < 300)
            {
                return string.IsNullOrWhiteSpace(res.Body) ? null : res.Body;
            }
            return BuildErrorResponseIfRequest(requestJson, -32000, $"Octopus collaboration gateway returned HTTP {res.StatusCode}.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            return BuildErrorResponseIfRequest(requestJson, -32000, $"Octopus collaboration gateway unreachable: {ex.Message}");
        }
    }

    private static string? BuildErrorResponseIfRequest(string requestJson, int code, string message)
    {
        try
        {
            using var doc = JsonDocument.Parse(requestJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("id", out var idProp))
            {
                // Notification (no id): never emit a JSON-RPC response.
                return null;
            }
            using var ms = new MemoryStream();
            using (var writer = new Utf8JsonWriter(ms))
            {
                writer.WriteStartObject();
                writer.WriteString("jsonrpc", "2.0");
                writer.WritePropertyName("id");
                idProp.WriteTo(writer);
                writer.WriteStartObject("error");
                writer.WriteNumber("code", code);
                writer.WriteString("message", message);
                writer.WriteEndObject();
                writer.WriteEndObject();
            }
            return Encoding.UTF8.GetString(ms.ToArray());
        }
        catch
        {
            return null;
        }
    }

    private static string NormalizeSingleLine(string text)
    {
        if (!text.Contains('\n') && !text.Contains('\r'))
        {
            return text;
        }
        try
        {
            using var doc = JsonDocument.Parse(text);
            using var ms = new MemoryStream();
            using (var writer = new Utf8JsonWriter(ms))
            {
                doc.RootElement.WriteTo(writer);
            }
            return Encoding.UTF8.GetString(ms.ToArray());
        }
        catch
        {
            return text.Replace("\r", "", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);
        }
    }

    private static bool HasDisallowedTokenArgument(IReadOnlyList<string> args)
    {
        for (var i = 1; i < args.Count; i++)
        {
            if (string.Equals(args[i], "--token", StringComparison.OrdinalIgnoreCase)
                || args[i].StartsWith("--token=", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static string? ResolveArgOrEnv(
        IReadOnlyList<string> args,
        string flag,
        IReadOnlyDictionary<string, string> env,
        string envName)
    {
        for (var i = 1; i < args.Count - 1; i++)
        {
            if (string.Equals(args[i], flag, StringComparison.Ordinal))
            {
                return args[i + 1];
            }
        }
        return env.TryGetValue(envName, out var value) ? value : null;
    }
}
