using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Octopus.Remote.Host;

/// <summary>
/// Loopback-only HTTP/1.1 streaming proxy on a team cloud host (<c>127.0.0.1</c> ephemeral port) that allows
/// long-running agent CLIs (Claude Code, Codex, OpenCode, etc.) to call <c>Octopus-Server</c>'s Team AI Gateway
/// (<c>/v1/teams/{teamId}/ai/...</c>) using short-lived, transparently refreshed <c>TeamInferenceTicket</c> (<c>oit1.*</c>)
/// tokens without baking secrets into agent process environment variables (<c>design/team/03</c> §2.3 &amp; <c>design/team/04</c> §2.3).
/// Grants are strictly keyed by <c>(sessionId, accountId)</c> and cancelled immediately on <c>team-member-revoked</c>.
/// </summary>
public sealed class TeamGatewayLoopbackProxy : IAsyncDisposable
{
    private static readonly HashSet<string> StrippedRequestHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host",
        "Connection",
        "Keep-Alive",
        "Proxy-Authenticate",
        "Proxy-Authorization",
        "TE",
        "Trailers",
        "Transfer-Encoding",
        "Upgrade",
        "Authorization",
        "x-api-key",
        "x-goog-api-key",
        "Content-Length",
    };

    private static readonly HashSet<string> StrippedResponseHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection",
        "Keep-Alive",
        "Transfer-Encoding",
        "Upgrade",
        "Content-Length",
        "Date",
        "Server",
    };

    private readonly Uri _serverBaseUrl;
    private readonly string _teamId;
    private readonly string? _machineId;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly Lock _lifecycleGate = new();
    private readonly ConcurrentDictionary<string, SessionGrant> _grantsByToken = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _grantTokenByItemId = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _latestTicketByAccount = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _accountCts = new(StringComparer.Ordinal);
    private HttpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;
    private bool _disposed;

    public TeamGatewayLoopbackProxy(
        Uri serverBaseUrl,
        string teamId,
        string? machineId = null,
        HttpClient? httpClient = null)
    {
        _serverBaseUrl = serverBaseUrl ?? throw new ArgumentNullException(nameof(serverBaseUrl));
        _teamId = string.IsNullOrWhiteSpace(teamId) ? throw new ArgumentException("Team id is required.", nameof(teamId)) : teamId.Trim();
        _machineId = string.IsNullOrWhiteSpace(machineId) ? null : machineId.Trim();
        if (httpClient is not null)
        {
            _http = httpClient;
            _ownsHttp = false;
        }
        else
        {
            _http = new HttpClient(new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                AutomaticDecompression = DecompressionMethods.None,
            })
            {
                Timeout = Timeout.InfiniteTimeSpan,
            };
            _ownsHttp = true;
        }
    }

    public int Port { get; private set; }
    public string TeamId => _teamId;

    /// <summary>Updates the latest short-lived <c>oit1.*</c> inference ticket for <paramref name="accountId"/> across all their active sessions.</summary>
    public void UpdateAccountTicket(string accountId, string inferenceTicket)
    {
        if (string.IsNullOrWhiteSpace(accountId) || string.IsNullOrWhiteSpace(inferenceTicket)) return;
        _latestTicketByAccount[accountId.Trim()] = inferenceTicket.Trim();
    }

    /// <summary>
    /// Registers a per-session loopback grant bound to <paramref name="accountId"/> and returns the Anthropic &amp; OpenAI
    /// base URLs (<c>http://127.0.0.1:&lt;port&gt;/g/&lt;grantToken&gt;</c> and <c>.../v1</c>).
    /// </summary>
    public (string GrantToken, string AnthropicBaseUrl, string OpenAiBaseUrl) RegisterSessionGrant(
        string sessionId,
        string accountId,
        string? agentId = null,
        string? initialInferenceTicket = null)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) throw new ArgumentException("Session id is required.", nameof(sessionId));
        if (string.IsNullOrWhiteSpace(accountId)) throw new ArgumentException("Account id is required.", nameof(accountId));

        EnsureStarted();
        var acc = accountId.Trim();
        if (!string.IsNullOrWhiteSpace(initialInferenceTicket))
        {
            _latestTicketByAccount[acc] = initialInferenceTicket.Trim();
        }

        _accountCts.GetOrAdd(acc, static _ => new CancellationTokenSource());
        var token = "tlg_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(18));
        _grantsByToken[token] = new SessionGrant(token, sessionId.Trim(), acc, agentId?.Trim());
        var baseUrl = $"http://127.0.0.1:{Port}/g/{token}";
        return (token, baseUrl, baseUrl + "/v1");
    }

    /// <summary>Associates a registered grant token with a workspace item id, revoking any previous grant bound to that item.</summary>
    public void BindGrantToItem(string itemId, string grantToken)
    {
        if (string.IsNullOrWhiteSpace(itemId) || string.IsNullOrWhiteSpace(grantToken)) return;
        var key = itemId.Trim();
        var token = grantToken.Trim();
        string? replaced = null;
        _grantTokenByItemId.AddOrUpdate(
            key,
            token,
            (_, existing) =>
            {
                if (!string.Equals(existing, token, StringComparison.Ordinal))
                {
                    replaced = existing;
                }
                return token;
            });
        if (!string.IsNullOrWhiteSpace(replaced))
        {
            _grantsByToken.TryRemove(replaced, out _);
        }
    }

    /// <summary>Revokes a single per-session loopback grant token.</summary>
    public bool RevokeGrant(string grantToken)
    {
        if (string.IsNullOrWhiteSpace(grantToken)) return false;
        var token = grantToken.Trim();
        var removed = _grantsByToken.TryRemove(token, out _);
        foreach (var (itemId, mappedToken) in _grantTokenByItemId)
        {
            if (string.Equals(mappedToken, token, StringComparison.Ordinal))
            {
                _grantTokenByItemId.TryRemove(new KeyValuePair<string, string>(itemId, mappedToken));
            }
        }
        return removed;
    }

    /// <summary>Revokes the active loopback grant bound to <paramref name="itemId"/>, if any.</summary>
    public bool RevokeGrantForItem(string itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId)) return false;
        if (_grantTokenByItemId.TryRemove(itemId.Trim(), out var token))
        {
            return _grantsByToken.TryRemove(token, out _);
        }
        return false;
    }

    /// <summary>Immediately revokes every grant and cancels every in-flight streaming request belonging to <paramref name="accountId"/>.</summary>
    public int RevokeAccount(string accountId)
    {
        if (string.IsNullOrWhiteSpace(accountId)) return 0;
        var acc = accountId.Trim();
        _latestTicketByAccount.TryRemove(acc, out _);

        var removed = 0;
        foreach (var (token, grant) in _grantsByToken)
        {
            if (string.Equals(grant.AccountId, acc, StringComparison.Ordinal) && _grantsByToken.TryRemove(token, out _))
            {
                removed++;
                foreach (var (itemId, mappedToken) in _grantTokenByItemId)
                {
                    if (string.Equals(mappedToken, token, StringComparison.Ordinal))
                    {
                        _grantTokenByItemId.TryRemove(new KeyValuePair<string, string>(itemId, mappedToken));
                    }
                }
            }
        }

        // Remove and cancel the account CTS without disposing it synchronously while in-flight requests may still link to it.
        if (_accountCts.TryRemove(acc, out var cts))
        {
            try { cts.Cancel(); } catch { }
        }

        return removed;
    }

    public void EnsureStarted()
    {
        lock (_lifecycleGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_listener is { IsListening: true }) return;

            Exception? lastError = null;
            for (var attempt = 0; attempt < 5; attempt++)
            {
                var port = ReserveFreePort();
                var listener = new HttpListener();
                listener.Prefixes.Add($"http://127.0.0.1:{port}/");
                try
                {
                    listener.Start();
                    _listener = listener;
                    Port = port;
                    _cts = new CancellationTokenSource();
                    _acceptLoop = Task.Run(() => AcceptLoopAsync(listener, _cts.Token));
                    return;
                }
                catch (HttpListenerException ex)
                {
                    lastError = ex;
                    try { listener.Close(); } catch { }
                }
            }

            throw new InvalidOperationException("Failed to bind TeamGatewayLoopbackProxy loopback listener.", lastError);
        }
    }

    private async Task AcceptLoopAsync(HttpListener listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested && listener.IsListening)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await listener.GetContextAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is OperationCanceledException or HttpListenerException or ObjectDisposedException)
            {
                return;
            }

            _ = Task.Run(() => HandleRequestAsync(ctx, cancellationToken), CancellationToken.None);
        }
    }

    private async Task HandleRequestAsync(HttpListenerContext ctx, CancellationToken shutdownToken)
    {
        var req = ctx.Request;
        var resp = ctx.Response;
        CancellationTokenSource? accountCts = null;
        var responseStarted = false;
        try
        {
            var rawUrl = req.RawUrl ?? "/";
            if (!TryExtractGrantAndPath(rawUrl, out var grantToken, out var relativePath))
            {
                await WriteJsonErrorAsync(resp, 404, "invalid_grant_path", "Unknown team loopback endpoint.", shutdownToken).ConfigureAwait(false);
                return;
            }

            if (!_grantsByToken.TryGetValue(grantToken, out var grant))
            {
                await WriteJsonErrorAsync(resp, 401, "grant_revoked", "Team inference grant was revoked or expired.", shutdownToken).ConfigureAwait(false);
                return;
            }

            if (!_latestTicketByAccount.TryGetValue(grant.AccountId, out var ticket) || string.IsNullOrWhiteSpace(ticket))
            {
                await WriteJsonErrorAsync(resp, 401, "inference_ticket_missing", "No active team inference ticket is available for this member.", shutdownToken).ConfigureAwait(false);
                return;
            }

            if (!_accountCts.TryGetValue(grant.AccountId, out accountCts))
            {
                await WriteJsonErrorAsync(resp, 401, "grant_revoked", "Team inference grant was revoked or expired.", shutdownToken).ConfigureAwait(false);
                return;
            }

            CancellationToken accountToken;
            try
            {
                accountToken = accountCts.Token;
            }
            catch (ObjectDisposedException)
            {
                await WriteJsonErrorAsync(resp, 401, "grant_revoked", "Team inference grant was revoked or expired.", shutdownToken).ConfigureAwait(false);
                return;
            }

            // Re-verify the grant after capturing the account token so concurrent RevokeAccount/RevokeGrant cannot race past the check.
            if (accountToken.IsCancellationRequested || !_grantsByToken.ContainsKey(grantToken))
            {
                await WriteJsonErrorAsync(resp, 401, "grant_revoked", "Team inference grant was revoked or expired.", shutdownToken).ConfigureAwait(false);
                return;
            }

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken, accountToken);

            // Target: <serverBaseUrl>/v1/teams/{teamId}/ai{relativePath}
            var baseStr = _serverBaseUrl.AbsoluteUri.TrimEnd('/');
            var targetUrl = $"{baseStr}/v1/teams/{Uri.EscapeDataString(_teamId)}/ai{relativePath}";

            using var upstreamReq = new HttpRequestMessage(new HttpMethod(req.HttpMethod), targetUrl);
            upstreamReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ticket);
            upstreamReq.Headers.TryAddWithoutValidation("X-Octopus-Session", grant.SessionId);
            if (!string.IsNullOrWhiteSpace(grant.AgentId))
            {
                upstreamReq.Headers.TryAddWithoutValidation("X-Octopus-Agent", grant.AgentId);
            }
            if (!string.IsNullOrWhiteSpace(_machineId))
            {
                upstreamReq.Headers.TryAddWithoutValidation("X-Octopus-Machine", _machineId);
            }

            if (req.HasEntityBody)
            {
                using var ms = new MemoryStream();
                await req.InputStream.CopyToAsync(ms, linkedCts.Token).ConfigureAwait(false);
                var content = new ByteArrayContent(ms.ToArray());
                if (!string.IsNullOrWhiteSpace(req.ContentType))
                {
                    content.Headers.TryAddWithoutValidation("Content-Type", req.ContentType);
                }
                upstreamReq.Content = content;
            }

            foreach (var key in req.Headers.AllKeys)
            {
                if (string.IsNullOrWhiteSpace(key)
                    || StrippedRequestHeaders.Contains(key)
                    || string.Equals(key, "Content-Type", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                var val = req.Headers[key];
                if (val is null) continue;
                if (!upstreamReq.Headers.TryAddWithoutValidation(key, val))
                {
                    upstreamReq.Content?.Headers.TryAddWithoutValidation(key, val);
                }
            }

            using var upstreamResp = await _http.SendAsync(upstreamReq, HttpCompletionOption.ResponseHeadersRead, linkedCts.Token).ConfigureAwait(false);
            resp.StatusCode = (int)upstreamResp.StatusCode;
            foreach (var h in upstreamResp.Headers)
            {
                if (StrippedResponseHeaders.Contains(h.Key)) continue;
                try { resp.Headers[h.Key] = string.Join(", ", h.Value); } catch { }
            }
            foreach (var h in upstreamResp.Content.Headers)
            {
                if (StrippedResponseHeaders.Contains(h.Key)) continue;
                if (string.Equals(h.Key, "Content-Type", StringComparison.OrdinalIgnoreCase))
                {
                    resp.ContentType = string.Join(", ", h.Value);
                }
                else
                {
                    try { resp.Headers[h.Key] = string.Join(", ", h.Value); } catch { }
                }
            }
            resp.SendChunked = true;
            responseStarted = true;

            await using var upstreamStream = await upstreamResp.Content.ReadAsStreamAsync(linkedCts.Token).ConfigureAwait(false);
            var buffer = new byte[16 * 1024];
            int read;
            while ((read = await upstreamStream.ReadAsync(buffer, linkedCts.Token).ConfigureAwait(false)) > 0)
            {
                await resp.OutputStream.WriteAsync(buffer.AsMemory(0, read), linkedCts.Token).ConfigureAwait(false);
                await resp.OutputStream.FlushAsync(linkedCts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            if (!responseStarted && accountCts is { IsCancellationRequested: true } && !shutdownToken.IsCancellationRequested)
            {
                try
                {
                    await WriteJsonErrorAsync(resp, 401, "grant_revoked", "Team inference grant was revoked.", CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    try { resp.Abort(); } catch { }
                }
            }
            else
            {
                try { resp.Abort(); } catch { }
            }
        }
        catch (Exception ex)
        {
            if (!responseStarted)
            {
                try
                {
                    await WriteJsonErrorAsync(resp, 502, "upstream_error", ex.Message, CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    try { resp.Abort(); } catch { }
                }
            }
            else
            {
                try { resp.Abort(); } catch { }
            }
        }
        finally
        {
            try { resp.Close(); } catch { }
        }
    }

    private static bool TryExtractGrantAndPath(string rawUrl, out string grantToken, out string relativePath)
    {
        grantToken = "";
        relativePath = "/";
        if (!rawUrl.StartsWith("/g/", StringComparison.Ordinal)) return false;
        var rest = rawUrl[3..];
        var sep = rest.IndexOfAny(['/', '?']);
        if (sep < 0)
        {
            grantToken = rest;
            relativePath = "/";
        }
        else
        {
            grantToken = rest[..sep];
            relativePath = rest[sep] == '?' ? "/" + rest[sep..] : rest[sep..];
        }
        return grantToken.Length >= 8;
    }

    private static async Task WriteJsonErrorAsync(HttpListenerResponse resp, int statusCode, string code, string message, CancellationToken ct)
    {
        resp.StatusCode = statusCode;
        resp.ContentType = "application/json";
        var escaped = message.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", " ").Replace("\n", " ");
        var body = Encoding.UTF8.GetBytes($"{{\"error\":{{\"type\":\"{code}\",\"message\":\"{escaped}\"}}}}");
        resp.ContentLength64 = body.Length;
        await resp.OutputStream.WriteAsync(body, ct).ConfigureAwait(false);
        await resp.OutputStream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static int ReserveFreePort()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        var port = ((IPEndPoint)tcp.LocalEndpoint).Port;
        tcp.Stop();
        return port;
    }

    public async ValueTask DisposeAsync()
    {
        HttpListener? listener;
        CancellationTokenSource? cts;
        Task? acceptLoop;
        lock (_lifecycleGate)
        {
            if (_disposed) return;
            _disposed = true;
            listener = _listener;
            _listener = null;
            cts = _cts;
            _cts = null;
            acceptLoop = _acceptLoop;
            _acceptLoop = null;
        }

        try { cts?.Cancel(); } catch { }
        try { listener?.Stop(); listener?.Close(); } catch { }
        if (acceptLoop is not null)
        {
            try { await acceptLoop.ConfigureAwait(false); } catch { }
        }
        cts?.Dispose();
        foreach (var (_, accCts) in _accountCts)
        {
            try { accCts.Cancel(); } catch { }
        }
        _accountCts.Clear();
        _grantsByToken.Clear();
        _grantTokenByItemId.Clear();
        _latestTicketByAccount.Clear();
        if (_ownsHttp) _http.Dispose();
    }

    private sealed record SessionGrant(string Token, string SessionId, string AccountId, string? AgentId);
}
