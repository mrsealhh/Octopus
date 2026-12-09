using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Octopus.Core.Agents;

namespace Octopus.Agents.Providers;

/// <summary>
/// Upstream Team AI Gateway endpoint (<c>{serverUrl}/v1/teams/{teamId}/ai</c>) and fresh <c>oa1.*</c> Bearer token
/// returned by the token supplier for <see cref="TeamGatewayProxy"/>.
/// </summary>
public sealed record TeamGatewayUpstream(Uri GatewayBaseUrl, string AccessToken, DateTimeOffset? ExpiresAt = null);

/// <summary>
/// In-process loopback HTTP proxy (<c>http://127.0.0.1:&lt;ephemeral&gt;</c>) for a single Octopus Team's AI Gateway
/// (<c>{serverUrl}/v1/teams/{teamId}/ai</c>). Converts <c>x-api-key</c> / local Bearer tokens into upstream
/// <c>Authorization: Bearer &lt;oa1.*&gt;</c>, preserves the <c>/v1/teams/{teamId}/ai</c> path prefix, retries once on
/// upstream <c>401</c> with a refreshed token, and streams <c>text/event-stream</c> SSE responses with zero buffering.
/// </summary>
public sealed class TeamGatewayProxy : IDisposable
{
    private static readonly TimeSpan RefreshLeadTime = TimeSpan.FromMinutes(2);
    private static readonly HashSet<string> HopByHopRequestHeaders = new(StringComparer.OrdinalIgnoreCase)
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

    private static readonly HashSet<string> HopByHopResponseHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection",
        "Keep-Alive",
        "Transfer-Encoding",
        "Upgrade",
        "Content-Length",
    };

    private readonly string _teamId;
    private readonly Func<bool, CancellationToken, Task<TeamGatewayUpstream?>> _upstreamSupplier;
    private readonly HttpClient _upstreamHttp;
    private readonly bool _ownsHttp;
    private readonly string _userAgent;
    private readonly SemaphoreSlim _tokenGate = new(1, 1);
    private readonly Lock _lifecycleGate = new();
    private HttpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;
    private TeamGatewayUpstream? _cachedUpstream;
    private int _inFlightCount;
    private bool _disposed;
    private bool _resourcesFinalized;

    public TeamGatewayProxy(
        string teamId,
        Func<bool, CancellationToken, Task<TeamGatewayUpstream?>> upstreamSupplier,
        string userAgent = "Octopus/1.0",
        HttpClient? upstreamHttp = null)
    {
        if (string.IsNullOrWhiteSpace(teamId)) throw new ArgumentException("Team id is required.", nameof(teamId));
        _teamId = teamId.Trim();
        _upstreamSupplier = upstreamSupplier ?? throw new ArgumentNullException(nameof(upstreamSupplier));
        _userAgent = string.IsNullOrWhiteSpace(userAgent) ? "Octopus/1.0" : userAgent.Trim();
        if (upstreamHttp is not null)
        {
            _upstreamHttp = upstreamHttp;
            _ownsHttp = false;
        }
        else
        {
            _upstreamHttp = new HttpClient(new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                AutomaticDecompression = DecompressionMethods.None,
                UseProxy = true,
            })
            {
                Timeout = Timeout.InfiniteTimeSpan,
            };
            _ownsHttp = true;
        }

        LocalApiKey = "oct-tm-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
    }

    public string TeamId => _teamId;

    /// <summary>Ephemeral per-process secret injected into local agent launches (never persisted).</summary>
    public string LocalApiKey { get; }

    /// <summary>Listening loopback port once started; 0 before <see cref="EnsureStarted"/>.</summary>
    public int Port { get; private set; }

    /// <summary>Base URL for Anthropic SDKs (<c>ANTHROPIC_BASE_URL</c>, which append <c>/v1/messages</c>).</summary>
    public string AnthropicBaseUrl => Port > 0 ? $"http://127.0.0.1:{Port}" : "";

    /// <summary>Base URL for OpenAI SDKs (<c>OPENAI_BASE_URL</c>, which append <c>/responses</c> or <c>/chat/completions</c>).</summary>
    public string OpenAiBaseUrl => Port > 0 ? $"http://127.0.0.1:{Port}/v1" : "";

    /// <summary>Starts the loopback listener on a free local port if not already running.</summary>
    public void EnsureStarted()
    {
        lock (_lifecycleGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_listener is { IsListening: true })
            {
                return;
            }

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
                    listener.Close();
                }
            }

            throw new InvalidOperationException($"Failed to start local Team loopback proxy for team '{_teamId}'.", lastError);
        }
    }

    /// <summary>Drops any cached upstream Bearer token (e.g. on sign-out, switch, or revocation).</summary>
    public void InvalidateCachedToken() => _cachedUpstream = null;

    public void Dispose()
    {
        HttpListener? listener;
        CancellationTokenSource? cts;
        lock (_lifecycleGate)
        {
            if (_disposed) return;
            _disposed = true;
            listener = _listener;
            cts = _cts;
            _listener = null;
            Port = 0;
        }

        _cachedUpstream = null;
        try { cts?.Cancel(); } catch { }
        try { listener?.Stop(); } catch { }
        try { listener?.Close(); } catch { }
        TryFinalizeResources();
    }

    private void TryFinalizeResources()
    {
        CancellationTokenSource? ctsToDispose = null;
        var finalize = false;
        lock (_lifecycleGate)
        {
            if (!_disposed || _resourcesFinalized || Volatile.Read(ref _inFlightCount) > 0)
            {
                return;
            }
            _resourcesFinalized = true;
            ctsToDispose = _cts;
            _cts = null;
            finalize = true;
        }

        if (!finalize) return;
        try { ctsToDispose?.Dispose(); } catch { }
        try { _tokenGate.Dispose(); } catch { }
        if (_ownsHttp)
        {
            try { _upstreamHttp.Dispose(); } catch { }
        }
    }

    private static int ReserveFreePort()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        return ((IPEndPoint)tcp.LocalEndpoint).Port;
    }

    private async Task AcceptLoopAsync(HttpListener listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
            {
                break;
            }

            Interlocked.Increment(ref _inFlightCount);
            if (Volatile.Read(ref _disposed))
            {
                try { context.Response.Abort(); } catch { }
                if (Interlocked.Decrement(ref _inFlightCount) == 0) TryFinalizeResources();
                break;
            }

            _ = Task.Run(() => HandleRequestAsync(context, cancellationToken), CancellationToken.None);
        }
    }

    private async Task HandleRequestAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        var req = context.Request;
        var res = context.Response;
        var responseStarted = false;
        try
        {
            if (!AuthorizeLocalCaller(req))
            {
                await WriteJsonErrorAsync(res, 401, "authentication_error", "invalid_local_token", "Invalid local Octopus team proxy token.").ConfigureAwait(false);
                return;
            }

            var upstream = await GetUpstreamAsync(forceRefresh: false, failedAccessToken: null, cancellationToken).ConfigureAwait(false);
            if (upstream is null)
            {
                await WriteJsonErrorAsync(res, 401, "authentication_error", "team_gateway_unavailable", "Octopus Team session is signed out or unavailable.").ConfigureAwait(false);
                return;
            }

            byte[]? requestBody = null;
            if (req.HasEntityBody)
            {
                using var ms = new MemoryStream();
                await req.InputStream.CopyToAsync(ms, cancellationToken).ConfigureAwait(false);
                requestBody = ms.ToArray();
            }

            using var firstResponse = await ForwardOnceAsync(req, requestBody, upstream, cancellationToken).ConfigureAwait(false);
            var finalResponse = firstResponse;
            HttpResponseMessage? retryResponse = null;

            if (firstResponse.StatusCode == HttpStatusCode.Unauthorized)
            {
                var refreshed = await GetUpstreamAsync(forceRefresh: true, failedAccessToken: upstream.AccessToken, cancellationToken).ConfigureAwait(false);
                if (refreshed is not null)
                {
                    retryResponse = await ForwardOnceAsync(req, requestBody, refreshed, cancellationToken).ConfigureAwait(false);
                    finalResponse = retryResponse;
                }
            }

            try
            {
                await StreamResponseAsync(res, finalResponse, () => responseStarted = true, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                retryResponse?.Dispose();
            }
        }
        catch (OperationCanceledException)
        {
            if (responseStarted)
            {
                try { res.Abort(); } catch { }
            }
        }
        catch (Exception ex)
        {
            if (responseStarted)
            {
                try { res.Abort(); } catch { }
            }
            else
            {
                try
                {
                    await WriteJsonErrorAsync(res, 502, "api_error", "proxy_error", $"Failed to reach Octopus Team AI gateway: {ex.Message}").ConfigureAwait(false);
                }
                catch
                {
                    try { res.Abort(); } catch { }
                }
            }
        }
        finally
        {
            try { res.OutputStream.Close(); } catch { }
            if (Interlocked.Decrement(ref _inFlightCount) == 0 && Volatile.Read(ref _disposed))
            {
                TryFinalizeResources();
            }
        }
    }

    private bool AuthorizeLocalCaller(HttpListenerRequest req)
    {
        var presented = req.Headers["x-api-key"];
        if (string.IsNullOrEmpty(presented))
        {
            var auth = req.Headers["Authorization"];
            if (!string.IsNullOrEmpty(auth) && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                presented = auth[7..].Trim();
            }
        }

        if (string.IsNullOrEmpty(presented))
        {
            return false;
        }

        var expectedBytes = Encoding.UTF8.GetBytes(LocalApiKey);
        var actualBytes = Encoding.UTF8.GetBytes(presented);
        return expectedBytes.Length == actualBytes.Length
            && CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
    }

    private async Task<TeamGatewayUpstream?> GetUpstreamAsync(bool forceRefresh, string? failedAccessToken, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed)) return null;
        var now = DateTimeOffset.UtcNow;
        var current = _cachedUpstream;
        if (!forceRefresh && IsUsable(current, now))
        {
            return current;
        }

        if (forceRefresh
            && !string.IsNullOrWhiteSpace(failedAccessToken)
            && IsUsable(current, now)
            && !string.Equals(current!.AccessToken, failedAccessToken, StringComparison.Ordinal))
        {
            return current;
        }

        try
        {
            await _tokenGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return null;
        }

        try
        {
            if (Volatile.Read(ref _disposed)) return null;
            now = DateTimeOffset.UtcNow;
            current = _cachedUpstream;
            if (!forceRefresh && IsUsable(current, now))
            {
                return current;
            }
            if (forceRefresh
                && !string.IsNullOrWhiteSpace(failedAccessToken)
                && IsUsable(current, now)
                && !string.Equals(current!.AccessToken, failedAccessToken, StringComparison.Ordinal))
            {
                return current;
            }

            var fresh = await _upstreamSupplier(forceRefresh, cancellationToken).ConfigureAwait(false);
            if (!Volatile.Read(ref _disposed))
            {
                _cachedUpstream = fresh;
            }
            return fresh;
        }
        finally
        {
            try { _tokenGate.Release(); } catch (ObjectDisposedException) { }
        }
    }

    private static bool IsUsable(TeamGatewayUpstream? upstream, DateTimeOffset now)
    {
        if (upstream is null || string.IsNullOrWhiteSpace(upstream.AccessToken)) return false;
        return upstream.ExpiresAt is null || upstream.ExpiresAt > now + RefreshLeadTime;
    }

    private async Task<HttpResponseMessage> ForwardOnceAsync(
        HttpListenerRequest req,
        byte[]? requestBody,
        TeamGatewayUpstream upstream,
        CancellationToken cancellationToken)
    {
        var rawPathAndQuery = req.RawUrl ?? "/";
        var normalizedPath = rawPathAndQuery.StartsWith('/') ? rawPathAndQuery : "/" + rawPathAndQuery;
        var baseStr = upstream.GatewayBaseUrl.AbsoluteUri.TrimEnd('/');
        var targetUri = new Uri(baseStr + normalizedPath);

        using var outbound = new HttpRequestMessage(new HttpMethod(req.HttpMethod), targetUri);
        outbound.Headers.Authorization = new AuthenticationHeaderValue("Bearer", upstream.AccessToken.Trim());
        outbound.Headers.TryAddWithoutValidation("User-Agent", _userAgent);

        if (requestBody is not null)
        {
            outbound.Content = new ByteArrayContent(requestBody);
            if (!string.IsNullOrWhiteSpace(req.ContentType))
            {
                outbound.Content.Headers.TryAddWithoutValidation("Content-Type", req.ContentType);
            }
        }

        foreach (var headerName in req.Headers.AllKeys)
        {
            if (string.IsNullOrEmpty(headerName) || HopByHopRequestHeaders.Contains(headerName))
            {
                continue;
            }

            if (headerName.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)
                || headerName.Equals("User-Agent", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var values = req.Headers.GetValues(headerName);
            if (values is null) continue;
            if (!outbound.Headers.TryAddWithoutValidation(headerName, values))
            {
                outbound.Content?.Headers.TryAddWithoutValidation(headerName, values);
            }
        }

        return await _upstreamHttp.SendAsync(outbound, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
    }

    private static async Task StreamResponseAsync(
        HttpListenerResponse res,
        HttpResponseMessage upstream,
        Action onResponseStarted,
        CancellationToken cancellationToken)
    {
        res.StatusCode = (int)upstream.StatusCode;

        foreach (var header in upstream.Headers)
        {
            if (HopByHopResponseHeaders.Contains(header.Key)) continue;
            foreach (var value in header.Value)
            {
                try { res.Headers.Add(header.Key, value); } catch { }
            }
        }

        foreach (var header in upstream.Content.Headers)
        {
            if (HopByHopResponseHeaders.Contains(header.Key)) continue;
            if (header.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
            {
                res.ContentType = string.Join(", ", header.Value);
                continue;
            }

            foreach (var value in header.Value)
            {
                try { res.Headers.Add(header.Key, value); } catch { }
            }
        }

        var isEventStream = res.ContentType?.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase) == true;
        if (!isEventStream && upstream.Content.Headers.ContentLength is { } contentLength)
        {
            res.ContentLength64 = contentLength;
        }
        else
        {
            res.SendChunked = true;
        }

        onResponseStarted();
        await using var source = await upstream.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var buffer = new byte[8192];
        while (true)
        {
            var read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read <= 0) break;
            await res.OutputStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            if (isEventStream)
            {
                await res.OutputStream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        await res.OutputStream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteJsonErrorAsync(HttpListenerResponse res, int status, string type, string code, string message)
    {
        var escapedMessage = JsonEncodedText.Encode(message ?? "").Value;
        var payload = Encoding.UTF8.GetBytes($"{{\"error\":{{\"type\":\"{type}\",\"code\":\"{code}\",\"message\":\"{escapedMessage}\"}}}}");
        res.StatusCode = status;
        res.ContentType = "application/json; charset=utf-8";
        res.ContentLength64 = payload.Length;
        await res.OutputStream.WriteAsync(payload).ConfigureAwait(false);
        await res.OutputStream.FlushAsync().ConfigureAwait(false);
    }
}

/// <summary>
/// Manages lazily-started per-team <see cref="TeamGatewayProxy"/> instances, implementing <see cref="ITeamProviderBridge"/>
/// so local coding agents can call <c>{serverUrl}/v1/teams/{teamId}/ai</c> via <c>127.0.0.1</c> with automatic
/// <c>oa1.*</c> Bearer token injection and SSE zero-buffer streaming.
/// </summary>
public sealed class TeamProviderBridge : ITeamProviderBridge, IDisposable
{
    private readonly Func<string, bool, CancellationToken, Task<TeamGatewayUpstream?>> _upstreamSupplier;
    private readonly string _userAgent;
    private readonly HttpClient? _upstreamHttp;
    private readonly ConcurrentDictionary<string, TeamGatewayProxy> _proxies = new(StringComparer.Ordinal);
    private volatile bool _disposed;

    public TeamProviderBridge(
        Func<string, bool, CancellationToken, Task<TeamGatewayUpstream?>> upstreamSupplier,
        string userAgent = "Octopus/1.0",
        HttpClient? upstreamHttp = null)
    {
        _upstreamSupplier = upstreamSupplier ?? throw new ArgumentNullException(nameof(upstreamSupplier));
        _userAgent = string.IsNullOrWhiteSpace(userAgent) ? "Octopus/1.0" : userAgent.Trim();
        _upstreamHttp = upstreamHttp;
    }

    public async Task<CoWorkRuntimeEndpoint?> ResolveRuntimeEndpointAsync(
        string teamId,
        ProviderProtocol protocol,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(teamId))
        {
            return null;
        }

        var normalizedTeamId = teamId.Trim();
        var upstream = await _upstreamSupplier(normalizedTeamId, false, cancellationToken).ConfigureAwait(false);
        if (_disposed || upstream is null || string.IsNullOrWhiteSpace(upstream.AccessToken))
        {
            return null;
        }

        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (_disposed) return null;
            var proxy = _proxies.GetOrAdd(normalizedTeamId, id => new TeamGatewayProxy(
                id,
                (forceRefresh, ct) => _upstreamSupplier(id, forceRefresh, ct),
                _userAgent,
                _upstreamHttp));

            if (_disposed)
            {
                if (_proxies.TryRemove(normalizedTeamId, out var stale)) stale.Dispose();
                return null;
            }

            try
            {
                proxy.EnsureStarted();
                var baseUrl = protocol == ProviderProtocol.Anthropic
                    ? proxy.AnthropicBaseUrl
                    : proxy.OpenAiBaseUrl;

                return new CoWorkRuntimeEndpoint(baseUrl, proxy.LocalApiKey);
            }
            catch (ObjectDisposedException)
            {
                // Proxy was concurrently disposed by InvalidateTeam() or Dispose(); retry once if bridge is still alive.
                _proxies.TryRemove(new KeyValuePair<string, TeamGatewayProxy>(normalizedTeamId, proxy));
            }
        }

        return null;
    }

    /// <summary>Invalidates cached tokens and shuts down the loopback proxy for <paramref name="teamId"/>.</summary>
    public void InvalidateTeam(string teamId)
    {
        if (string.IsNullOrWhiteSpace(teamId)) return;
        if (_proxies.TryRemove(teamId.Trim(), out var proxy))
        {
            proxy.Dispose();
        }
    }

    /// <summary>Invalidates cached tokens across all active team proxies (e.g. on sign-out or token rotation).</summary>
    public void InvalidateAll(bool disposeProxies = false)
    {
        if (disposeProxies)
        {
            foreach (var key in _proxies.Keys.ToList())
            {
                if (_proxies.TryRemove(key, out var proxy))
                {
                    proxy.Dispose();
                }
            }
            return;
        }

        foreach (var proxy in _proxies.Values)
        {
            proxy.InvalidateCachedToken();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        InvalidateAll(disposeProxies: true);
    }
}
