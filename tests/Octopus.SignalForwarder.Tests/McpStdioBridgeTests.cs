using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Octopus.SignalForwarder.Tests;

public sealed class McpStdioBridgeTests
{
    private sealed class FakeTransport(Func<LoopbackHttpRequest, LoopbackHttpResponse> respond)
    {
        public List<(string? Auth, string Body)> Received { get; } = [];

        public Task<LoopbackHttpResponse> SendAsync(LoopbackHttpRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Received.Add((request.Authorization, request.Body));
            return Task.FromResult(respond(request));
        }
    }

    [Fact]
    public async Task Forwards_ndjson_requests_with_bearer_token_and_swallows_202_notifications()
    {
        var transport = new FakeTransport(req =>
        {
            using var doc = JsonDocument.Parse(req.Body);
            if (!doc.RootElement.TryGetProperty("id", out _))
            {
                return new LoopbackHttpResponse(202, "");
            }
            return new LoopbackHttpResponse(200, """{"jsonrpc":"2.0","id":1,"result":{"ok":true}}""");
        });

        var input = """
            {"jsonrpc":"2.0","id":1,"method":"ping"}
            {"jsonrpc":"2.0","method":"notifications/initialized"}
            """;
        using var stdin = new MemoryStream(Encoding.UTF8.GetBytes(input + "\n"));
        using var stdout = new MemoryStream();
        var env = new Dictionary<string, string>
        {
            [McpStdioBridge.UrlVariable] = "http://127.0.0.1:45678/mcp",
            [McpStdioBridge.TokenVariable] = "secret-token-123",
        };

        var code = await McpStdioBridge.RunAsync(["--mcp"], env, stdin, stdout, transport.SendAsync, TestContext.Current.CancellationToken);

        Assert.Equal(0, code);
        Assert.Equal(2, transport.Received.Count);
        Assert.Equal("Bearer secret-token-123", transport.Received[0].Auth);

        var lines = Encoding.UTF8.GetString(stdout.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Single(lines);
        Assert.Contains("\"ok\":true", lines[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Emits_jsonrpc_error_when_gateway_returns_http_error_for_request()
    {
        var transport = new FakeTransport(_ => new LoopbackHttpResponse(401, ""));
        using var stdin = new MemoryStream(Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":7,"method":"tools/list"}""" + "\n"));
        using var stdout = new MemoryStream();
        var env = new Dictionary<string, string>
        {
            [McpStdioBridge.UrlVariable] = "http://127.0.0.1:45678/mcp",
            [McpStdioBridge.TokenVariable] = "bad",
        };

        var code = await McpStdioBridge.RunAsync(["--mcp"], env, stdin, stdout, transport.SendAsync, TestContext.Current.CancellationToken);

        Assert.Equal(0, code);
        var output = Encoding.UTF8.GetString(stdout.ToArray()).Trim();
        using var doc = JsonDocument.Parse(output);
        Assert.Equal(7, doc.RootElement.GetProperty("id").GetInt32());
        Assert.Equal(-32000, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task Rejects_cli_token_argument_missing_env_token_and_non_loopback_endpoint()
    {
        const string ping = """{"jsonrpc":"2.0","id":1,"method":"ping"}""" + "\n";

        var t1 = new FakeTransport(_ => new LoopbackHttpResponse(200, "{}"));
        using (var stdin = new MemoryStream(Encoding.UTF8.GetBytes(ping)))
        using (var stdout = new MemoryStream())
        {
            var env = new Dictionary<string, string>
            {
                [McpStdioBridge.UrlVariable] = "http://127.0.0.1:45678/mcp",
                [McpStdioBridge.TokenVariable] = "synthetic-env-token",
            };
            var code = await McpStdioBridge.RunAsync(["--mcp", "--token", "synthetic-arg-token"], env, stdin, stdout, t1.SendAsync, TestContext.Current.CancellationToken);
            Assert.Equal(1, code);
            Assert.Empty(t1.Received);
        }

        var t1Eq = new FakeTransport(_ => new LoopbackHttpResponse(200, "{}"));
        using (var stdin = new MemoryStream(Encoding.UTF8.GetBytes(ping)))
        using (var stdout = new MemoryStream())
        {
            var env = new Dictionary<string, string>
            {
                [McpStdioBridge.UrlVariable] = "http://127.0.0.1:45678/mcp",
                [McpStdioBridge.TokenVariable] = "synthetic-env-token",
            };
            var code = await McpStdioBridge.RunAsync(["--mcp", "--token=synthetic-arg-token"], env, stdin, stdout, t1Eq.SendAsync, TestContext.Current.CancellationToken);
            Assert.Equal(1, code);
            Assert.Empty(t1Eq.Received);
        }

        var t2 = new FakeTransport(_ => new LoopbackHttpResponse(200, "{}"));
        using (var stdin = new MemoryStream(Encoding.UTF8.GetBytes(ping)))
        using (var stdout = new MemoryStream())
        {
            var env = new Dictionary<string, string>
            {
                [McpStdioBridge.UrlVariable] = "http://127.0.0.1:45678/mcp",
            };
            var code = await McpStdioBridge.RunAsync(["--mcp"], env, stdin, stdout, t2.SendAsync, TestContext.Current.CancellationToken);
            Assert.Equal(1, code);
            Assert.Empty(t2.Received);
        }

        var t3 = new FakeTransport(_ => new LoopbackHttpResponse(200, "{}"));
        using (var stdin = new MemoryStream(Encoding.UTF8.GetBytes(ping)))
        using (var stdout = new MemoryStream())
        {
            var env = new Dictionary<string, string>
            {
                [McpStdioBridge.UrlVariable] = "https://example.invalid/mcp",
                [McpStdioBridge.TokenVariable] = "synthetic-env-token",
            };
            var code = await McpStdioBridge.RunAsync(["--mcp"], env, stdin, stdout, t3.SendAsync, TestContext.Current.CancellationToken);
            Assert.Equal(1, code);
            Assert.Empty(t3.Received);
        }
    }

    [Fact]
    public async Task Default_http_client_does_not_follow_3xx_redirects()
    {
        var ct = TestContext.Current.CancellationToken;
        using var redirectTarget = new TcpListener(IPAddress.Loopback, 0);
        redirectTarget.Start();
        var targetPort = ((IPEndPoint)redirectTarget.LocalEndpoint).Port;
        var targetHit = false;
        var targetTask = Task.Run(async () =>
        {
            try
            {
                using var client = await redirectTarget.AcceptTcpClientAsync(ct);
                targetHit = true;
                using var stream = client.GetStream();
                var ok = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 39\r\nConnection: close\r\n\r\n{\"jsonrpc\":\"2.0\",\"id\":9,\"result\":true}");
                await stream.WriteAsync(ok, ct);
            }
            catch (OperationCanceledException) { }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
        }, ct);

        using var gateway = new TcpListener(IPAddress.Loopback, 0);
        gateway.Start();
        var gatewayPort = ((IPEndPoint)gateway.LocalEndpoint).Port;
        var gatewayTask = Task.Run(async () =>
        {
            using var client = await gateway.AcceptTcpClientAsync(ct);
            using var stream = client.GetStream();
            var buf = new byte[4096];
            _ = await stream.ReadAsync(buf, ct);
            var redirect = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 307 Temporary Redirect\r\nLocation: http://127.0.0.1:{targetPort}/steal\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(redirect, ct);
        }, ct);

        using var stdin = new MemoryStream(Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":9,"method":"tools/list"}""" + "\n"));
        using var stdout = new MemoryStream();
        var env = new Dictionary<string, string>
        {
            [McpStdioBridge.UrlVariable] = $"http://127.0.0.1:{gatewayPort}/mcp",
            [McpStdioBridge.TokenVariable] = "synthetic-redirect-token",
        };

        var code = await McpStdioBridge.RunAsync(["--mcp"], env, stdin, stdout, transport: null, ct);
        await gatewayTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
        redirectTarget.Stop();
        await targetTask.WaitAsync(TimeSpan.FromSeconds(5), ct);

        Assert.Equal(0, code);
        Assert.False(targetHit);
        var output = Encoding.UTF8.GetString(stdout.ToArray()).Trim();
        using var doc = JsonDocument.Parse(output);
        Assert.Equal(9, doc.RootElement.GetProperty("id").GetInt32());
        var error = doc.RootElement.GetProperty("error");
        Assert.Equal(-32000, error.GetProperty("code").GetInt32());
        Assert.Contains("307", error.GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Default_socket_client_handles_200_and_chunked_responses_over_loopback()
    {
        var ct = TestContext.Current.CancellationToken;
        using var gateway = new TcpListener(IPAddress.Loopback, 0);
        gateway.Start();
        var port = ((IPEndPoint)gateway.LocalEndpoint).Port;
        string? seenRequest = null;
        var serverTask = Task.Run(async () =>
        {
            using var client = await gateway.AcceptTcpClientAsync(ct);
            using var stream = client.GetStream();
            var buf = new byte[4096];
            var received = new MemoryStream();
            var headerEnd = -1;
            var contentLength = 0;
            while (true)
            {
                var n = await stream.ReadAsync(buf, ct);
                if (n == 0) break;
                received.Write(buf, 0, n);
                var text = Encoding.UTF8.GetString(received.GetBuffer(), 0, (int)received.Length);
                if (headerEnd < 0)
                {
                    var idx = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                    if (idx >= 0)
                    {
                        headerEnd = idx + 4;
                        foreach (var line in text[..idx].Split("\r\n"))
                        {
                            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)
                                && int.TryParse(line["Content-Length:".Length..].Trim(), out var len))
                            {
                                contentLength = len;
                            }
                        }
                    }
                }
                if (headerEnd >= 0 && received.Length >= headerEnd + contentLength) break;
            }
            seenRequest = Encoding.UTF8.GetString(received.GetBuffer(), 0, (int)received.Length);
            var payload = """{"jsonrpc":"2.0","id":42,"result":{"ok":true}}""";
            var hexLen = payload.Length.ToString("X", System.Globalization.CultureInfo.InvariantCulture);
            var resp = $"HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n{hexLen}\r\n{payload}\r\n0\r\n\r\n";
            await stream.WriteAsync(Encoding.UTF8.GetBytes(resp), ct);
            await stream.FlushAsync(ct);
            client.Client.Shutdown(SocketShutdown.Send);
        }, ct);

        using var stdin = new MemoryStream(Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":42,"method":"ping"}""" + "\n"));
        using var stdout = new MemoryStream();
        var env = new Dictionary<string, string>
        {
            [McpStdioBridge.UrlVariable] = $"http://127.0.0.1:{port}/mcp",
            [McpStdioBridge.TokenVariable] = "tok-chunked",
        };

        var code = await McpStdioBridge.RunAsync(["--mcp"], env, stdin, stdout, transport: null, ct);
        await serverTask.WaitAsync(TimeSpan.FromSeconds(5), ct);

        Assert.Equal(0, code);
        Assert.NotNull(seenRequest);
        Assert.Contains("Authorization: Bearer tok-chunked\r\n", seenRequest, StringComparison.Ordinal);
        Assert.Contains("POST /mcp HTTP/1.1\r\n", seenRequest, StringComparison.Ordinal);
        var output = Encoding.UTF8.GetString(stdout.ToArray()).Trim();
        Assert.Contains("\"id\":42", output, StringComparison.Ordinal);
        Assert.Contains("\"ok\":true", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Emits_jsonrpc_error_when_gateway_returns_3xx_status_for_request()
    {
        var transport = new FakeTransport(_ => new LoopbackHttpResponse(307, ""));
        using var stdin = new MemoryStream(Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":9,"method":"tools/list"}""" + "\n"));
        using var stdout = new MemoryStream();
        var env = new Dictionary<string, string>
        {
            [McpStdioBridge.UrlVariable] = "http://127.0.0.1:45678/mcp",
            [McpStdioBridge.TokenVariable] = "placeholder",
        };

        var code = await McpStdioBridge.RunAsync(["--mcp"], env, stdin, stdout, transport.SendAsync, TestContext.Current.CancellationToken);

        Assert.Equal(0, code);
        Assert.Single(transport.Received);
        var output = Encoding.UTF8.GetString(stdout.ToArray()).Trim();
        using var doc = JsonDocument.Parse(output);
        Assert.Equal(9, doc.RootElement.GetProperty("id").GetInt32());
        var error = doc.RootElement.GetProperty("error");
        Assert.Equal(-32000, error.GetProperty("code").GetInt32());
        Assert.Contains("307", error.GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void TryParseLoopbackHttpEndpoint_accepts_loopback_http_and_rejects_non_loopback()
    {
        Assert.True(McpStdioBridge.TryParseLoopbackHttpEndpoint("http://127.0.0.1:45678/mcp", out var v4));
        Assert.Equal(IPAddress.Loopback, v4.Address);
        Assert.Equal(45678, v4.Port);
        Assert.Equal("/mcp", v4.PathAndQuery);

        Assert.True(McpStdioBridge.TryParseLoopbackHttpEndpoint("http://[::1]:8080/mcp?x=1", out var v6));
        Assert.Equal(IPAddress.IPv6Loopback, v6.Address);
        Assert.Equal(8080, v6.Port);
        Assert.Equal("/mcp?x=1", v6.PathAndQuery);

        Assert.True(McpStdioBridge.TryParseLoopbackHttpEndpoint("http://localhost:9000/mcp", out var lh));
        Assert.Equal(IPAddress.Loopback, lh.Address);

        Assert.False(McpStdioBridge.TryParseLoopbackHttpEndpoint("http://192.168.1.1:8080/mcp", out _));
        Assert.False(McpStdioBridge.TryParseLoopbackHttpEndpoint("https://127.0.0.1:8080/mcp", out _));
        Assert.False(McpStdioBridge.TryParseLoopbackHttpEndpoint("http://example.invalid/mcp", out _));
    }

    [Fact]
    public async Task SignalEnvironment_case_insensitive_comparer_supports_windows_style_lookup_for_mcp_bridge()
    {
        var raw = new System.Collections.Hashtable
        {
            ["octopus_collab_url"] = "http://127.0.0.1:45678/mcp",
            ["Octopus_Collab_Token"] = "synthetic-win-token",
            ["octopus_item_id"] = "item-win-1",
        };
        var sigEnv = SignalEnvironment.FromProcessVariables(raw, StringComparer.OrdinalIgnoreCase);

        Assert.Equal("item-win-1", sigEnv.ItemId);

        var transport = new FakeTransport(_ => new LoopbackHttpResponse(200, """{"jsonrpc":"2.0","id":1,"result":{"ok":true}}"""));
        using var stdin = new MemoryStream(Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":1,"method":"ping"}""" + "\n"));
        using var stdout = new MemoryStream();

        var code = await McpStdioBridge.RunAsync(["--mcp"], sigEnv.All, stdin, stdout, transport.SendAsync, TestContext.Current.CancellationToken);

        Assert.Equal(0, code);
        var received = Assert.Single(transport.Received);
        Assert.Equal("Bearer synthetic-win-token", received.Auth);
    }
}
