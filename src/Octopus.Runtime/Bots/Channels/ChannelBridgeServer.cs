using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Octopus.App.Bots.Channels;

/// <summary>
/// Localhost-only (<c>ws://127.0.0.1:&lt;port&gt;/channels/bridge</c>) WebSocket bridge server allowing external
/// Node/Python/Go channel adapters to connect with a high-entropy per-binding token using the same JSON protocol
/// (<c>receive</c>, <c>send</c>, <c>status</c>, <c>log</c>) as built-in Jaunt channel plugins.
/// Octopus never spawns external processes; the user starts their own bridge process.
/// </summary>
public sealed class ChannelBridgeServer : IAsyncDisposable, IDisposable
{
    private const int MaxInboundFrameBytes = 2 * 1024 * 1024;

    private readonly Func<string, JsonObject, CancellationToken, Task<JsonObject>> _onReceive;
    private readonly Action<string, string, string?> _onStatus;
    private readonly Action<string, string, string> _onLog;

    private readonly ConcurrentDictionary<string, byte[]> _tokensByBinding = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, BridgeClient> _clientsByBinding = new(StringComparer.Ordinal);
    private readonly object _startGate = new();

    private HttpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;
    private int _port;
    private bool _disposed;

    private sealed class BridgeClient(string bindingId, WebSocket socket)
    {
        public string BindingId { get; } = bindingId;
        public WebSocket Socket { get; } = socket;
        public SemaphoreSlim SendGate { get; } = new(1, 1);
        public ConcurrentDictionary<string, TaskCompletionSource<JsonObject>> PendingSends { get; } = new(StringComparer.Ordinal);
    }

    public ChannelBridgeServer(
        Func<string, JsonObject, CancellationToken, Task<JsonObject>> onReceive,
        Action<string, string, string?> onStatus,
        Action<string, string, string> onLog)
    {
        _onReceive = onReceive;
        _onStatus = onStatus;
        _onLog = onLog;
    }

    public int Port => _port;
    public string? EndpointUrl => _port > 0 ? $"ws://127.0.0.1:{_port}/channels/bridge" : null;
    public bool IsConnected(string bindingId) => _clientsByBinding.TryGetValue(bindingId, out var c) && c.Socket.State == WebSocketState.Open;

    /// <summary>Ensures the loopback WebSocket listener is running and returns its URL.</summary>
    public string EnsureStarted()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_startGate)
        {
            if (_listener is not null && _port > 0)
            {
                return EndpointUrl!;
            }

            var port = AllocateLoopbackPort();
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/channels/bridge/");
            listener.Start();
            _listener = listener;
            _port = port;
            _cts = new CancellationTokenSource();
            _acceptLoop = Task.Run(() => AcceptLoopAsync(listener, _cts.Token));
            return EndpointUrl!;
        }
    }

    /// <summary>Issues (or rotates) a high-entropy 32-byte token authorized for <paramref name="bindingId"/>.</summary>
    public (string EndpointUrl, string Token) IssueToken(string bindingId)
    {
        var url = EnsureStarted();
        var raw = RandomNumberGenerator.GetBytes(32);
        var token = Convert.ToHexStringLower(raw);
        _tokensByBinding[bindingId] = Encoding.UTF8.GetBytes(token);
        return (url, token);
    }

    public void RevokeToken(string bindingId)
    {
        _tokensByBinding.TryRemove(bindingId, out _);
        if (_clientsByBinding.TryRemove(bindingId, out var client))
        {
            try { _ = client.Socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Revoked", CancellationToken.None); } catch { }
            FailAllPending(client, "Bridge token revoked.");
        }
    }

    public async Task<ChannelSendResult> SendCommandAsync(string bindingId, JsonObject command, CancellationToken ct = default)
    {
        if (!_clientsByBinding.TryGetValue(bindingId, out var client) || client.Socket.State != WebSocketState.Open)
        {
            return new ChannelSendResult(false, Error: "No external bridge client is currently connected.");
        }

        var reqId = "br_" + Guid.NewGuid().ToString("N")[..12];
        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.PendingSends[reqId] = tcs;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(TimeSpan.FromSeconds(20));
        using var reg = linked.Token.Register(() => tcs.TrySetCanceled(linked.Token));

        try
        {
            var envelope = new JsonObject
            {
                ["type"] = "send",
                ["id"] = reqId,
                ["command"] = command.DeepClone(),
            };
            await SendJsonAsync(client, envelope, linked.Token).ConfigureAwait(false);
            var resultObj = await tcs.Task.ConfigureAwait(false);
            var ok = resultObj["ok"]?.GetValue<bool>() ?? true;
            return new ChannelSendResult(
                Ok: ok,
                MessageId: resultObj["messageId"]?.GetValue<string>(),
                StreamId: resultObj["streamId"]?.GetValue<string>(),
                StatusCode: resultObj["statusCode"]?.GetValue<int>(),
                RetryAfterMs: resultObj["retryAfterMs"]?.GetValue<long>(),
                ErrorCode: resultObj["errorCode"]?.GetValue<string>(),
                Error: resultObj["error"]?.GetValue<string>());
        }
        catch (OperationCanceledException)
        {
            return new ChannelSendResult(false, Error: "Bridge send timed out.");
        }
        catch (Exception ex)
        {
            return new ChannelSendResult(false, Error: ex.Message);
        }
        finally
        {
            client.PendingSends.TryRemove(reqId, out _);
        }
    }

    private async Task AcceptLoopAsync(HttpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await listener.GetContextAsync().ConfigureAwait(false);
            }
            catch
            {
                break;
            }
            _ = Task.Run(() => HandleConnectionAsync(ctx, ct), ct);
        }
    }

    private async Task HandleConnectionAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        if (!ctx.Request.IsWebSocketRequest)
        {
            ctx.Response.StatusCode = 426;
            ctx.Response.Close();
            return;
        }

        // Extract bearer token from Authorization header or query parameter.
        var presented = ExtractToken(ctx.Request);
        var bindingId = MatchBindingByToken(presented);
        if (bindingId is null)
        {
            ctx.Response.StatusCode = 401;
            ctx.Response.Close();
            return;
        }

        HttpListenerWebSocketContext wsCtx;
        try
        {
            wsCtx = await ctx.AcceptWebSocketAsync(subProtocol: null).ConfigureAwait(false);
        }
        catch
        {
            ctx.Response.StatusCode = 500;
            ctx.Response.Close();
            return;
        }

        var client = new BridgeClient(bindingId, wsCtx.WebSocket);
        if (_clientsByBinding.TryGetValue(bindingId, out var prev) && !ReferenceEquals(prev, client))
        {
            try { await prev.Socket.CloseAsync(WebSocketCloseStatus.PolicyViolation, "Replaced", CancellationToken.None).ConfigureAwait(false); } catch { }
            FailAllPending(prev, "Bridge connection replaced.");
        }
        _clientsByBinding[bindingId] = client;
        _onStatus(bindingId, "online", "Local bridge connected");

        var buf = new byte[64 * 1024];
        try
        {
            while (client.Socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult res;
                do
                {
                    res = await client.Socket.ReceiveAsync(buf, ct).ConfigureAwait(false);
                    if (res.MessageType == WebSocketMessageType.Close)
                    {
                        try
                        {
                            await client.Socket.CloseOutputAsync(
                                res.CloseStatus ?? WebSocketCloseStatus.NormalClosure,
                                res.CloseStatusDescription ?? string.Empty,
                                CancellationToken.None).ConfigureAwait(false);
                        }
                        catch { }
                        return;
                    }
                    if (ms.Length + res.Count > MaxInboundFrameBytes)
                    {
                        await client.Socket.CloseAsync(WebSocketCloseStatus.MessageTooBig, "Frame too large", CancellationToken.None).ConfigureAwait(false);
                        return;
                    }
                    ms.Write(buf, 0, res.Count);
                }
                while (!res.EndOfMessage);

                if (res.MessageType != WebSocketMessageType.Text) continue;
                var json = Encoding.UTF8.GetString(ms.ToArray());
                await HandleInboundFrameAsync(client, json, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _onLog(bindingId, "warn", $"Bridge socket error: {ex.Message}");
        }
        finally
        {
            if (_clientsByBinding.TryGetValue(bindingId, out var current) && ReferenceEquals(current, client))
            {
                _clientsByBinding.TryRemove(bindingId, out _);
                _onStatus(bindingId, "offline", "Local bridge disconnected");
            }
            FailAllPending(client, "Bridge disconnected.");
            try { client.Socket.Dispose(); } catch { }
            client.SendGate.Dispose();
        }
    }

    private async Task HandleInboundFrameAsync(BridgeClient client, string rawJson, CancellationToken ct)
    {
        JsonObject? frame;
        try { frame = JsonNode.Parse(rawJson) as JsonObject; }
        catch { return; }
        if (frame is null) return;

        var type = (frame["type"]?.GetValue<string>() ?? "").Trim().ToLowerInvariant();
        var id = frame["id"]?.GetValue<string>();

        switch (type)
        {
            case "ping":
                await SendJsonAsync(client, new JsonObject { ["type"] = "pong", ["id"] = id }, ct).ConfigureAwait(false);
                return;

            case "status":
            {
                var st = frame["state"]?.GetValue<string>() ?? "online";
                var detail = frame["detail"]?.GetValue<string>();
                _onStatus(client.BindingId, st, detail);
                return;
            }

            case "log":
            {
                var level = frame["level"]?.GetValue<string>() ?? "info";
                var message = frame["message"]?.GetValue<string>() ?? "";
                _onLog(client.BindingId, level, message);
                return;
            }

            case "sendresult":
            {
                if (!string.IsNullOrWhiteSpace(id) && client.PendingSends.TryRemove(id, out var tcs))
                {
                    var resObj = frame["result"] as JsonObject ?? new JsonObject { ["ok"] = true };
                    tcs.TrySetResult(resObj);
                }
                return;
            }

            case "receive":
            {
                var ev = frame["event"] as JsonObject ?? new JsonObject();
                var result = await _onReceive(client.BindingId, ev, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(id))
                {
                    await SendJsonAsync(client, new JsonObject
                    {
                        ["type"] = "ack",
                        ["id"] = id,
                        ["result"] = result,
                    }, ct).ConfigureAwait(false);
                }
                return;
            }
        }
    }

    private static async Task SendJsonAsync(BridgeClient client, JsonObject payload, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(payload.ToJsonString());
        await client.SendGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (client.Socket.State == WebSocketState.Open)
            {
                await client.Socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            client.SendGate.Release();
        }
    }

    private static string? ExtractToken(HttpListenerRequest request)
    {
        var auth = request.Headers["Authorization"];
        if (!string.IsNullOrWhiteSpace(auth) && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return auth["Bearer ".Length..].Trim();
        }
        var q = request.QueryString["token"];
        return string.IsNullOrWhiteSpace(q) ? null : q.Trim();
    }

    private string? MatchBindingByToken(string? presented)
    {
        if (string.IsNullOrWhiteSpace(presented)) return null;
        var presentedBytes = Encoding.UTF8.GetBytes(presented);
        string? matched = null;
        foreach (var (bindingId, expectedBytes) in _tokensByBinding)
        {
            if (presentedBytes.Length == expectedBytes.Length
                && CryptographicOperations.FixedTimeEquals(presentedBytes, expectedBytes))
            {
                matched = bindingId;
            }
        }
        return matched;
    }

    private static void FailAllPending(BridgeClient client, string reason)
    {
        foreach (var (_, tcs) in client.PendingSends)
        {
            tcs.TrySetResult(new JsonObject { ["ok"] = false, ["error"] = reason });
        }
        client.PendingSends.Clear();
    }

    private static int AllocateLoopbackPort()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        return ((IPEndPoint)tcp.LocalEndpoint).Port;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts?.Cancel(); } catch { }
        foreach (var (id, _) in _clientsByBinding.ToArray())
        {
            RevokeToken(id);
        }
        try { _listener?.Stop(); _listener?.Close(); } catch { }
        if (_acceptLoop is not null)
        {
            try { await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        }
        _cts?.Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        Task.Run(() => DisposeAsync().AsTask()).GetAwaiter().GetResult();
    }
}
