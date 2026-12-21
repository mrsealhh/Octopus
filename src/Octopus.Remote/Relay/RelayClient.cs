using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Quic;
using System.Net.Security;
using System.Net.WebSockets;
using System.Runtime.Versioning;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;

namespace Octopus.Remote.Relay;

/// <summary>
/// A relay service and what lets this computer use it right now (design/12-远程操作.md §8; the relay's own protocol is
/// written down in OctopusServer/design/01-中转协议.md): the access token of the account this device is signed in to.
/// Access tokens live for minutes, so an endpoint is asked for anew each time a connection is made.
/// </summary>
public sealed record RelayEndpoint(Uri Url, string Token)
{
    /// <summary>
    /// From what a person types: <c>relay.example.com</c>, <c>https://…</c>; <c>http://</c> is taken as typed (a relay
    /// on this machine, or behind something that adds TLS). Null when it is no address or the token is missing.
    /// </summary>
    public static RelayEndpoint? TryCreate(string? url, string? token)
    {
        var text = url?.Trim() ?? "";
        var secret = token?.Trim() ?? "";
        if (text.Length == 0 || secret.Length == 0 || text.Contains(' ')) return null;
        if (!text.Contains("://", StringComparison.Ordinal)) text = "https://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Host.Length == 0) return null;
        var scheme = uri.Scheme switch { "https" or "wss" => "https", "http" or "ws" => "http", _ => null };
        if (scheme is null) return null;
        return new RelayEndpoint(new UriBuilder(uri) { Scheme = scheme, Port = uri.IsDefaultPort ? -1 : uri.Port, Path = uri.AbsolutePath.TrimEnd('/') + "/", Query = "", Fragment = "" }.Uri, secret);
    }

    internal Uri Http(string path) => new(Url, path);
    internal Uri WebSocket(string path) => new UriBuilder(new Uri(Url, path)) { Scheme = Url.Scheme == "https" ? "wss" : "ws" }.Uri;

    // The token never shows in a log or a debugger's list of values.
    public override string ToString() => Url.ToString();
}

public enum RelayFailure
{
    /// <summary>The relay cannot be reached.</summary>
    Unreachable,
    /// <summary>The relay does not accept the access token: this device is not signed in (any more).</summary>
    Unauthorized,
    /// <summary>The host is not connected to the relay.</summary>
    HostOffline,
    /// <summary>The cloud host is hibernated and currently waking up.</summary>
    HostStarting,
    /// <summary>A limit of the relay was reached; later it may work.</summary>
    Busy,
    /// <summary>The account carried all it may this month.</summary>
    OverQuota,
    /// <summary>The relay said something this app does not understand.</summary>
    Protocol,
    /// <summary>The relay turned the request down as it was made (a picture that is too large or not a picture); <see cref="RelayException.Code"/> says why.</summary>
    Rejected,
}

public sealed class RelayException(RelayFailure failure, string message, Exception? inner = null) : IOException(message, inner)
{
    public RelayFailure Failure { get; } = failure;

    /// <summary>The relay's own code for a <see cref="RelayFailure.Rejected"/> request, such as <c>avatar_too_large</c>.</summary>
    public string? Code { get; init; }

    /// <summary>Seconds until the caller may retry (for <c>too_many_requests</c>).</summary>
    public int? RetryAfter { get; init; }

    /// <summary>Remaining verification attempts (for <c>invalid_code</c>).</summary>
    public int? AttemptsLeft { get; init; }
}

/// <summary>Progress reported while a hibernated Octopus Cloud host is waking up for a tunnel request.</summary>
public sealed record CloudWakeProgress(string? MachineId, string Stage, int RetryAfterSeconds);

/// <summary>Isolated hot-update command pushed from the relay to a cloud host over the control channel.</summary>
public sealed record RelayHostUpdateRequest(string Version, string DownloadUrl, string Sha256, long? Size = null);

/// <summary>Remote update trigger pushed from the web console through the relay to an opted-in desktop/CLI device.</summary>
public sealed record RelayDeviceUpdateRequest(string RequestId, string Action, string? Channel = null);

internal sealed class RelayControlMessage
{
    public string Type { get; set; } = "";
    public string? Nonce { get; set; }
    public string? PublicKey { get; set; }
    public string? Name { get; set; }
    public string? Signature { get; set; }
    public string? DeviceId { get; set; }
    public string? Tunnel { get; set; }
    /// <summary>What a host offers besides being reached by paired devices (<see cref="RelayHostFeatures"/>); in "register" and "features".</summary>
    public List<string>? Features { get; set; }
    public string? Platform { get; set; }
    public string? AppVersion { get; set; }
    /// <summary>Whether an agent turn is actively running on this cloud host (<c>type == "activity"</c>).</summary>
    public bool? Busy { get; set; }
    /// <summary>Unix timestamp in seconds of the most recent user input (<c>type == "activity"</c>).</summary>
    public long? LastInputAt { get; set; }
    /// <summary>Running octopus-host semantic version (<c>type == "activity"</c>).</summary>
    public string? HostVersion { get; set; }
    /// <summary>Whether this cloud host is running under the isolated PID 1 supervisor and supports hot updates (<c>type == "activity"</c>).</summary>
    public bool? HotUpdateSupported { get; set; }
    /// <summary>Container base OS/toolchain version (<c>type == "activity"</c>).</summary>
    public string? BaseImageVersion { get; set; }
    /// <summary>Process CPU architecture of octopus-host (<c>x64</c> or <c>arm64</c>, <c>type == "activity"</c>).</summary>
    public string? HostArch { get; set; }
    /// <summary>Seconds remaining before auto-hibernation (<c>type == "idle-warning"</c>).</summary>
    public int? SecondsRemaining { get; set; }
    /// <summary>Target host version (<c>type == "host-update"</c> or <c>type == "host-update-status"</c>).</summary>
    public string? Version { get; set; }
    /// <summary>Download URL of the isolated octopus-host archive (<c>type == "host-update"</c>).</summary>
    public string? DownloadUrl { get; set; }
    /// <summary>Expected SHA-256 hex digest of the archive (<c>type == "host-update"</c>).</summary>
    public string? Sha256 { get; set; }
    /// <summary>Expected archive byte size (<c>type == "host-update"</c>).</summary>
    public long? Size { get; set; }
    /// <summary>Hot-update progress state (<c>type == "host-update-status"</c>: downloading | restarting | failed).</summary>
    public string? UpdateState { get; set; }
    /// <summary>Optional error detail when <see cref="UpdateState"/> is <c>failed</c>.</summary>
    public string? UpdateError { get; set; }
    /// <summary>Team id for <c>type == "team-member-revoked"</c>.</summary>
    public string? TeamId { get; set; }
    /// <summary>Account id for <c>type == "team-member-revoked"</c>.</summary>
    public string? AccountId { get; set; }
    /// <summary>Correlation id for <c>type == "device-update"</c> and <c>type == "host-update-status"</c>.</summary>
    public string? RequestId { get; set; }
    /// <summary>Requested remote update action (<c>download</c> or <c>install</c>).</summary>
    public string? Action { get; set; }
    /// <summary>Optional update channel hint (<c>stable</c> or <c>preview</c>).</summary>
    public string? Channel { get; set; }
}

/// <summary>Names of what a host tells the relay it offers, for the account's device list.</summary>
public static class RelayHostFeatures
{
    /// <summary>Devices of the same account may come in with the host's access password.</summary>
    public const string PasswordAccess = "password-access";
    /// <summary>Host speaks Octopus Remote Protocol v2 (compression, binary streams, delta resume).</summary>
    public const string ProtocolV2 = "protocol-v2";
    /// <summary>Host can join QUIC relay tunnels and/or direct QUIC transport.</summary>
    public const string Quic = "quic";
    /// <summary>Host supports WebRTC P2P ICE UDP upgrade and live transport migration.</summary>
    public const string P2p = "p2p";
    /// <summary>Host has opted in to accepting remote update triggers from the web console.</summary>
    public const string RemoteUpdate = "remote-update";
}

internal sealed class RelayOpenTunnel
{
    public string HostDeviceId { get; set; } = "";
}

internal sealed class RelayOpenedTunnel
{
    public string? Tunnel { get; set; }
    public string? Status { get; set; }
    public string? MachineId { get; set; }
    public string? Stage { get; set; }
    public string? Error { get; set; }
}

internal sealed class RelayQuicJoinRequest
{
    public string Tunnel { get; set; } = "";
    public string Role { get; set; } = "";
    public string Token { get; set; } = "";
}

internal sealed class RelayQuicJoinResponse
{
    public bool Ok { get; set; }
    public string? Error { get; set; }
}

[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(RelayControlMessage))]
[JsonSerializable(typeof(RelayOpenTunnel))]
[JsonSerializable(typeof(RelayOpenedTunnel))]
[JsonSerializable(typeof(RelayQuicJoinRequest))]
[JsonSerializable(typeof(RelayQuicJoinResponse))]
internal sealed partial class RelayJsonContext : JsonSerializerContext;

/// <summary>Short-lived best-effort cache of <c>GET /v1/info</c> per relay URL for STUN and QUIC endpoint discovery.</summary>
public static class RelayCapabilitiesCache
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(5);
    private static readonly ConcurrentDictionary<string, (RelayServerInfo? Info, DateTimeOffset ExpiresAt)> Entries = new(StringComparer.OrdinalIgnoreCase);

    public static async Task<RelayServerInfo?> GetAsync(Uri relayUrl, CancellationToken cancellationToken = default)
    {
        var key = relayUrl.GetLeftPart(UriPartial.Authority);
        var now = DateTimeOffset.UtcNow;
        if (Entries.TryGetValue(key, out var cached) && cached.ExpiresAt > now)
        {
            return cached.Info;
        }

        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeSpan.FromSeconds(3));
            var info = await RelayAccountClient.GetInfoAsync(relayUrl, limit.Token).ConfigureAwait(false);
            Entries[key] = (info, DateTimeOffset.UtcNow + Ttl);
            return info;
        }
        catch (Exception e) when (e is RelayException or OperationCanceledException)
        {
            return cached.Info;
        }
    }

    public static void Invalidate(Uri relayUrl) => Entries.TryRemove(relayUrl.GetLeftPart(UriPartial.Authority), out _);
}

/// <summary>
/// Bounded, endpoint-scoped negative cache of QUIC relay TLS verification failures so relays presenting untrusted
/// certificates (such as self-signed self-hosted relays) fall back directly to WebSocket without repeating a doomed
/// QUIC handshake on every connection.
/// </summary>
internal sealed class QuicTlsFailureCache
{
    internal const int DefaultMaxEntries = 64;
    internal static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(10);

    private sealed record Entry(DateTimeOffset ExpiresAt, RemoteCertificateValidationCallback? ValidatorAtFailure, string Diagnostic);

    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeProvider _time;
    private readonly int _maxEntries;

    public QuicTlsFailureCache(TimeProvider? time = null, TimeSpan? ttl = null, int maxEntries = DefaultMaxEntries)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxEntries);
        _time = time ?? TimeProvider.System;
        Ttl = ttl is { } customTtl && customTtl > TimeSpan.Zero ? customTtl : DefaultTtl;
        _maxEntries = maxEntries;
    }

    public TimeSpan Ttl { get; }

    public int Count
    {
        get
        {
            lock (_gate) return _entries.Count;
        }
    }

    internal static string NormalizeEndpointKey(Uri quicEndpoint)
    {
        ArgumentNullException.ThrowIfNull(quicEndpoint);
        if (!quicEndpoint.IsAbsoluteUri)
        {
            throw new ArgumentException("QUIC endpoint must be an absolute URI.", nameof(quicEndpoint));
        }
        var scheme = quicEndpoint.Scheme.ToLowerInvariant();
        var host = quicEndpoint.Host.ToLowerInvariant();
        if (quicEndpoint.HostNameType == UriHostNameType.IPv6 && !host.StartsWith('['))
        {
            host = $"[{host}]";
        }
        return quicEndpoint.Port > 0
            ? $"{scheme}://{host}:{quicEndpoint.Port}"
            : $"{scheme}://{host}";
    }

    public bool ShouldSkip(Uri quicEndpoint, RemoteCertificateValidationCallback? currentValidator)
    {
        var key = NormalizeEndpointKey(quicEndpoint);
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out var entry))
            {
                return false;
            }
            if (entry.ExpiresAt <= now || !ReferenceEquals(entry.ValidatorAtFailure, currentValidator))
            {
                _entries.Remove(key);
                return false;
            }
            return true;
        }
    }

    public void RecordFailure(Uri quicEndpoint, RemoteCertificateValidationCallback? currentValidator, string diagnostic)
    {
        var key = NormalizeEndpointKey(quicEndpoint);
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            PurgeExpiredLocked(now);
            if (!_entries.ContainsKey(key) && _entries.Count >= _maxEntries)
            {
                string? oldestKey = null;
                var oldestExpiry = DateTimeOffset.MaxValue;
                foreach (var (candidateKey, candidate) in _entries)
                {
                    if (candidate.ExpiresAt < oldestExpiry)
                    {
                        oldestExpiry = candidate.ExpiresAt;
                        oldestKey = candidateKey;
                    }
                }
                if (oldestKey is not null)
                {
                    _entries.Remove(oldestKey);
                }
            }
            _entries[key] = new Entry(now + Ttl, currentValidator, diagnostic);
        }
    }

    public bool TryGetDiagnostic(Uri quicEndpoint, out string diagnostic)
    {
        var key = NormalizeEndpointKey(quicEndpoint);
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var entry) && entry.ExpiresAt > now)
            {
                diagnostic = entry.Diagnostic;
                return true;
            }
        }
        diagnostic = "";
        return false;
    }

    public void Clear()
    {
        lock (_gate) _entries.Clear();
    }

    private void PurgeExpiredLocked(DateTimeOffset now)
    {
        List<string>? expired = null;
        foreach (var (key, entry) in _entries)
        {
            if (entry.ExpiresAt <= now)
            {
                (expired ??= []).Add(key);
            }
        }
        if (expired is not null)
        {
            foreach (var key in expired)
            {
                _entries.Remove(key);
            }
        }
    }
}

/// <summary>What both sides do at a relay: open a WebSocket there with the access token.</summary>
internal static class RelaySockets
{
    private static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(20);
    private static readonly byte[] RegistrationLabel = Encoding.ASCII.GetBytes("octopus-relay/1 host\n");
    internal static readonly SslApplicationProtocol QuicRelayAlpn = new("octopus-relay-v2");
    private static readonly TimeSpan QuicTunnelConnectTimeout = TimeSpan.FromSeconds(3);
    internal static readonly QuicTlsFailureCache QuicTlsFailures = new();
    internal static Action<string>? QuicTlsDiagnostic { get; set; }
    internal static Func<Uri, string, string, string, CancellationToken, Task<IMessageTransport?>>? QuicTunnelDialer { get; set; }

    internal static bool IsQuicAvailable => QuicMessageTransport.IsSupported || QuicTunnelDialer is not null;

    public static async Task<IMessageTransport?> TryConnectQuicTunnelAsync(
        Uri quicEndpoint,
        string tunnelId,
        string role,
        string token,
        CancellationToken cancellationToken)
    {
        if (QuicTlsFailures.ShouldSkip(quicEndpoint, RelayHttp.WebSocketCertificateValidationCallback))
        {
            return null;
        }
        if (QuicTunnelDialer is { } dialer)
        {
            return await TryConnectWithNegativeCacheAsync(
                quicEndpoint,
                ct => dialer(quicEndpoint, tunnelId, role, token, ct),
                cancellationToken).ConfigureAwait(false);
        }
        if (!QuicMessageTransport.IsSupported) return null;
        if (OperatingSystem.IsLinux() || OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
        {
            return await TryConnectQuicTunnelOnSupportedPlatformAsync(quicEndpoint, tunnelId, role, token, cancellationToken).ConfigureAwait(false);
        }
        return null;
    }

    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("windows")]
    [SupportedOSPlatform("macos")]
    private static Task<IMessageTransport?> TryConnectQuicTunnelOnSupportedPlatformAsync(
        Uri quicEndpoint,
        string tunnelId,
        string role,
        string token,
        CancellationToken cancellationToken) =>
        TryConnectWithNegativeCacheAsync(
            quicEndpoint,
            ct => TryConnectQuicTunnelCoreAsync(quicEndpoint, tunnelId, role, token, ct),
            cancellationToken);

    internal static bool IsTlsVerificationFailure(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is AuthenticationException)
            {
                return true;
            }
            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions)
                {
                    if (IsTlsVerificationFailure(inner))
                    {
                        return true;
                    }
                }
            }
        }
        return false;
    }

    internal const string TlsCategoryCallbackError = "tls_callback_error";
    internal const string TlsCategoryCertificateError = "tls_certificate_error";
    internal const string TlsCategoryHandshakeFailed = "tls_handshake_failed";
    internal const string TlsCategoryAuthenticationFailed = "tls_authentication_failed";
    internal const string TlsCategoryVerificationFailed = "tls_verification_failed";

    internal static readonly IReadOnlySet<string> AllowedTlsErrorCategories = new HashSet<string>(StringComparer.Ordinal)
    {
        TlsCategoryCallbackError,
        TlsCategoryCertificateError,
        TlsCategoryHandshakeFailed,
        TlsCategoryAuthenticationFailed,
        TlsCategoryVerificationFailed,
    };

    internal static string ClassifyTlsFailure(Exception exception)
    {
        var sawCertificateError = false;
        var sawQuicError = false;
        var sawAuthError = false;
        InspectTlsFailure(exception, ref sawCertificateError, ref sawQuicError, ref sawAuthError, out var sawCallbackError);
        if (sawCallbackError) return TlsCategoryCallbackError;
        if (sawCertificateError) return TlsCategoryCertificateError;
        if (sawQuicError && sawAuthError) return TlsCategoryHandshakeFailed;
        if (sawAuthError) return TlsCategoryAuthenticationFailed;
        return TlsCategoryVerificationFailed;
    }

    private static void InspectTlsFailure(
        Exception? exception,
        ref bool sawCertificateError,
        ref bool sawQuicError,
        ref bool sawAuthError,
        out bool sawCallbackError)
    {
        sawCallbackError = false;
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is QuicException quic)
            {
                sawQuicError = true;
                if ((OperatingSystem.IsLinux() || OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
                    && quic.QuicError == QuicError.CallbackError)
                {
                    sawCallbackError = true;
                    return;
                }
            }
            else if (current is CryptographicException)
            {
                sawCertificateError = true;
            }
            else if (current is AuthenticationException)
            {
                sawAuthError = true;
            }

            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions)
                {
                    InspectTlsFailure(inner, ref sawCertificateError, ref sawQuicError, ref sawAuthError, out var innerCallback);
                    if (innerCallback)
                    {
                        sawCallbackError = true;
                        return;
                    }
                }
            }
        }
    }

    private static async Task<IMessageTransport?> TryConnectWithNegativeCacheAsync(
        Uri quicEndpoint,
        Func<CancellationToken, Task<IMessageTransport?>> connect,
        CancellationToken cancellationToken)
    {
        try
        {
            return await connect(cancellationToken).ConfigureAwait(false);
        }
        catch (RelayException)
        {
            throw;
        }
        catch (Exception e) when (e is QuicException or AuthenticationException or IOException or System.Net.Sockets.SocketException or OperationCanceledException)
        {
            if (cancellationToken.IsCancellationRequested) throw;
            if (IsTlsVerificationFailure(e))
            {
                var endpointKey = QuicTlsFailureCache.NormalizeEndpointKey(quicEndpoint);
                var category = ClassifyTlsFailure(e);
                var diagnostic = $"QUIC relay TLS verification failed for {endpointKey}; falling back to WebSocket for {(int)QuicTlsFailures.Ttl.TotalMinutes}m (category: {category}).";
                QuicTlsFailures.RecordFailure(quicEndpoint, RelayHttp.WebSocketCertificateValidationCallback, diagnostic);
                Trace.TraceWarning(diagnostic);
                QuicTlsDiagnostic?.Invoke(diagnostic);
            }
            else if (e is OperationCanceledException or System.Net.Sockets.SocketException)
            {
                var endpointKey = QuicTlsFailureCache.NormalizeEndpointKey(quicEndpoint);
                var diagnostic = $"QUIC relay timed out or UDP unreachable for {endpointKey}; falling back to WebSocket for {(int)QuicTlsFailures.Ttl.TotalMinutes}m.";
                QuicTlsFailures.RecordFailure(quicEndpoint, RelayHttp.WebSocketCertificateValidationCallback, diagnostic);
                Trace.TraceWarning(diagnostic);
            }
            return null;
        }
    }

    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("windows")]
    [SupportedOSPlatform("macos")]
    internal static QuicClientConnectionOptions CreateQuicTunnelOptions(Uri quicEndpoint)
    {
        ArgumentNullException.ThrowIfNull(quicEndpoint);
        var sslOptions = new SslClientAuthenticationOptions
        {
            ApplicationProtocols = [QuicRelayAlpn],
            TargetHost = quicEndpoint.Host,
        };
        RelayHttp.ConfigureQuic(sslOptions);
        return new QuicClientConnectionOptions
        {
            RemoteEndPoint = new DnsEndPoint(quicEndpoint.Host, quicEndpoint.Port),
            DefaultStreamErrorCode = 0x0A,
            DefaultCloseErrorCode = 0x0B,
            MaxInboundBidirectionalStreams = 4,
            MaxInboundUnidirectionalStreams = 1,
            IdleTimeout = TimeSpan.FromSeconds(60),
            ClientAuthenticationOptions = sslOptions,
        };
    }

    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("windows")]
    [SupportedOSPlatform("macos")]
    private static async Task<IMessageTransport?> TryConnectQuicTunnelCoreAsync(
        Uri quicEndpoint,
        string tunnelId,
        string role,
        string token,
        CancellationToken cancellationToken)
    {
        if (!QuicConnection.IsSupported) return null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(QuicTunnelConnectTimeout);

        var options = CreateQuicTunnelOptions(quicEndpoint);
        var connection = await QuicConnection.ConnectAsync(options, limit.Token).ConfigureAwait(false);

        QuicStream? stream = null;
        try
        {
            stream = await connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, limit.Token).ConfigureAwait(false);
            var joinBytes = JsonSerializer.SerializeToUtf8Bytes(
                new RelayQuicJoinRequest { Tunnel = tunnelId, Role = role, Token = token },
                RelayJsonContext.Default.RelayQuicJoinRequest);
            await WriteFramedAsync(stream, joinBytes, limit.Token).ConfigureAwait(false);

            var replyBytes = await ReadFramedAsync(stream, 4096, limit.Token).ConfigureAwait(false);
            var reply = replyBytes is { Length: > 0 } ? JsonSerializer.Deserialize(replyBytes, RelayJsonContext.Default.RelayQuicJoinResponse) : null;
            if (reply is { Ok: true })
            {
                return new FramedStreamTransport(stream, asyncOwner: connection);
            }

            await stream.DisposeAsync().ConfigureAwait(false);
            await connection.DisposeAsync().ConfigureAwait(false);
            throw reply?.Error switch
            {
                "unauthorized" or "forbidden" => new RelayException(RelayFailure.Unauthorized, "The relay does not accept the access token."),
                "not_found" or "conflict" => new RelayException(RelayFailure.HostOffline, "The connection through the relay is no longer there."),
                _ => new RelayException(RelayFailure.Protocol, $"The relay refused the QUIC tunnel ({reply?.Error ?? "unknown"})."),
            };
        }
        catch (RelayException)
        {
            throw;
        }
        catch (Exception e) when (e is QuicException or IOException or JsonException or OperationCanceledException)
        {
            if (stream is not null) { try { await stream.DisposeAsync().ConfigureAwait(false); } catch { } }
            try { await connection.DisposeAsync().ConfigureAwait(false); } catch { }
            if (cancellationToken.IsCancellationRequested) throw;
            return null;
        }
    }

    private static async Task WriteFramedAsync(Stream stream, byte[] payload, CancellationToken cancellationToken)
    {
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<byte[]?> ReadFramedAsync(Stream stream, int maxBytes, CancellationToken cancellationToken)
    {
        var header = new byte[4];
        if (!await ReadExactAsync(stream, header, cancellationToken).ConfigureAwait(false)) return null;
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0 || length > maxBytes) return null;
        var payload = new byte[length];
        return await ReadExactAsync(stream, payload, cancellationToken).ConfigureAwait(false) ? payload : null;
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset), cancellationToken).ConfigureAwait(false);
            if (read == 0) return false;
            offset += read;
        }
        return true;
    }

    public static async Task<ClientWebSocket> ConnectAsync(RelayEndpoint relay, string path, CancellationToken cancellationToken)
    {
        var socket = new ClientWebSocket();
        socket.Options.KeepAliveInterval = KeepAlive;
        // A relay that went away without a word is noticed by its missing answer.
        socket.Options.KeepAliveTimeout = KeepAlive;
        socket.Options.CollectHttpResponseDetails = true;
        socket.Options.SetRequestHeader("Authorization", "Bearer " + relay.Token);
        try
        {
            var target = relay.WebSocket(path);
            await RelayHttp.ConnectWebSocketAsync(socket, target, cancellationToken).ConfigureAwait(false);
            return socket;
        }
        catch (Exception e) when (e is WebSocketException or IOException or HttpRequestException or InvalidOperationException)
        {
            var status = socket.HttpStatusCode;
            socket.Dispose();
            throw status switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => new RelayException(RelayFailure.Unauthorized, "The relay does not accept the access token.", e),
                HttpStatusCode.TooManyRequests => new RelayException(RelayFailure.Busy, "The relay is busy; try again later.", e),
                HttpStatusCode.NotFound or HttpStatusCode.Conflict => new RelayException(RelayFailure.HostOffline, "The connection through the relay is no longer there.", e),
                _ => new RelayException(RelayFailure.Unreachable, $"The relay cannot be reached: {RelayHttp.DescribeError(e)}", e),
            };
        }
    }

    /// <summary>What a host signs to register (the relay's design, §3): SHA-256 of the label and the relay's nonce.</summary>
    public static byte[] RegistrationHash(ReadOnlySpan<byte> nonce)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(RegistrationLabel);
        hash.AppendData(nonce);
        return hash.GetHashAndReset();
    }

    public static bool IsTunnelId(string? text) => text is { Length: >= 16 and <= 64 } && text.All(char.IsAsciiLetterOrDigit);
}

/// <summary>The device's way to a host through a relay: asks for a tunnel and connects to its end.</summary>
public static class RelayDialer
{
    private static readonly Lazy<HttpClient> HttpClientLazy = new(static () => new HttpClient(RelayHttp.CreateRelayHandler()));
    private static HttpClient Http => HttpClientLazy.Value;

    /// <summary>
    /// A transport to the host, through the relay. What goes over it is the same secure channel as on the local
    /// network: the relay carries it without being able to read or change it. Throws <see cref="RelayException"/>.
    /// Automatically waits and retries when the relay responds <c>202 Accepted</c> (<c>status == "starting"</c>)
    /// while waking a hibernated Octopus Cloud host (design/cloud/01 §8.3).
    /// </summary>
    public static Task<IMessageTransport> ConnectAsync(RelayEndpoint relay, string hostDeviceId, CancellationToken cancellationToken = default) =>
        ConnectAsync(relay, hostDeviceId, onWaking: null, cancellationToken);

    public static async Task<IMessageTransport> ConnectAsync(
        RelayEndpoint relay,
        string hostDeviceId,
        Action<CloudWakeProgress>? onWaking,
        CancellationToken cancellationToken = default)
    {
        var wakeDeadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(60);
        string tunnel;
        while (true)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, relay.Http("v1/tunnels"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", relay.Token);
            request.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(new RelayOpenTunnel { HostDeviceId = hostDeviceId }, RelayJsonContext.Default.RelayOpenTunnel))
            {
                Headers = { ContentType = new MediaTypeHeaderValue("application/json") },
            };
            HttpResponseMessage response;
            try
            {
                // Bound each individual POST /v1/tunnels attempt to 10s so a half-open HTTP connection never stalls
                // for HttpClient's 100s default; Cloud hosts still get up to 60s across 202 starting retries.
                using var requestLimit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                requestLimit.CancelAfter(TimeSpan.FromSeconds(10));
                response = await Http.SendAsync(request, requestLimit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new RelayException(RelayFailure.Unreachable, "The relay did not answer the tunnel request in time.");
            }
            catch (Exception e) when (e is HttpRequestException or IOException)
            {
                throw new RelayException(RelayFailure.Unreachable, $"The relay cannot be reached: {RelayHttp.DescribeError(e)}", e);
            }
            using (response)
            {
                RelayOpenedTunnel? body = null;
                try
                {
                    var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
                    if (bytes.Length is > 0 and < 4096) body = JsonSerializer.Deserialize(bytes, RelayJsonContext.Default.RelayOpenedTunnel);
                }
                catch (Exception e) when (e is JsonException or HttpRequestException or IOException) { }

                if (response.StatusCode == HttpStatusCode.Accepted && string.Equals(body?.Status, "starting", StringComparison.OrdinalIgnoreCase))
                {
                    var retrySeconds = response.Headers.RetryAfter?.Delta is { } delta
                        ? (int)Math.Clamp(Math.Ceiling(delta.TotalSeconds), 1, 5)
                        : 2;
                    onWaking?.Invoke(new CloudWakeProgress(body?.MachineId, body?.Stage ?? "starting", retrySeconds));
                    if (DateTimeOffset.UtcNow >= wakeDeadline)
                    {
                        throw new RelayException(RelayFailure.HostStarting, "The cloud host is still waking up; try again shortly.");
                    }

                    await Task.Delay(TimeSpan.FromSeconds(retrySeconds), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                tunnel = response.StatusCode switch
                {
                    HttpStatusCode.Created when RelaySockets.IsTunnelId(body?.Tunnel) => body!.Tunnel!,
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden when body?.Error == "machine_suspended" => throw new RelayException(RelayFailure.Unauthorized, "This cloud host is suspended."),
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => throw new RelayException(RelayFailure.Unauthorized, "The relay does not accept the access token."),
                    HttpStatusCode.NotFound => throw new RelayException(RelayFailure.HostOffline, "The host is not connected to the relay."),
                    HttpStatusCode.ServiceUnavailable => throw new RelayException(RelayFailure.Busy, "Cloud capacity is currently full; try again shortly."),
                    HttpStatusCode.TooManyRequests when body?.Error == "quota" => throw new RelayException(RelayFailure.OverQuota, "The account has used up this month's traffic through the relay."),
                    HttpStatusCode.TooManyRequests when body?.Error == "too_many_wakes" => throw new RelayException(RelayFailure.Busy, "Too many cloud wake requests this hour; try again shortly."),
                    HttpStatusCode.TooManyRequests => throw new RelayException(RelayFailure.Busy, "The relay is busy; try again later."),
                    _ => throw new RelayException(RelayFailure.Protocol, $"The relay answered {(int)response.StatusCode}."),
                };
                break;
            }
        }
        if (RelaySockets.IsQuicAvailable)
        {
            var info = await RelayCapabilitiesCache.GetAsync(relay.Url, cancellationToken).ConfigureAwait(false);
            if (info?.TryGetQuicUri() is { } quicUri)
            {
                var quicTransport = await RelaySockets.TryConnectQuicTunnelAsync(quicUri, tunnel, "device", relay.Token, cancellationToken).ConfigureAwait(false);
                if (quicTransport is not null) return quicTransport;
            }
        }
        using var wsLimit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        wsLimit.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            return new WebSocketTransport(await RelaySockets.ConnectAsync(relay, $"v1/tunnel/{tunnel}?role=device", wsLimit.Token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new RelayException(RelayFailure.Unreachable, "Timed out connecting to the relay tunnel.");
        }
    }
}

public enum RelayLinkState
{
    Connecting,
    /// <summary>Registered: devices can reach this host through the relay.</summary>
    Online,
    /// <summary>Not connected; it is tried again by itself. <see cref="RelayHostLink.Error"/> says why.</summary>
    Failed,
}

/// <summary>
/// The host's standing connection to a relay: proves this device's key, then waits to be told that a device asks for
/// it, and meets each one in its tunnel. Kept up for as long as it lives: a lost connection is made again.
/// </summary>
public sealed class RelayHostLink : IAsyncDisposable
{
    private static readonly TimeSpan[] Pauses = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)];
    /// <summary>After what does not get better by trying soon: a refused token, the same device connected from elsewhere.</summary>
    private static readonly TimeSpan LongPause = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DefaultHeartbeatInterval = TimeSpan.FromSeconds(25);
    private static readonly ReadOnlyMemory<byte> PingFrameBytes = """{"type":"ping"}"""u8.ToArray();
    private const int BadRegistrationCloseCode = 4401;
    private const int SignedOutCloseCode = 4403;
    private const int ReplacedCloseCode = 4409;
    private const int FullCloseCode = 4429;
    private const int AccountFullCloseCode = 4432;

    private readonly Func<bool, CancellationToken, Task<RelayEndpoint?>> _endpoint;
    private readonly DeviceIdentity _identity;
    private readonly Func<string> _name;
    private readonly Func<IMessageTransport, Task> _serve;
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _nudgeGate = new();
    private CancellationTokenSource _nudge = new();
    private readonly SemaphoreSlim _sending = new(1, 1);
    private ClientWebSocket? _socket;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<IMessageTransport, bool> _serving = new();
    private Task? _running;
    private int _disposed;

    /// <param name="endpoint">
    /// Asked before every connection for the relay and a token that is good right now; with true, for a token made
    /// anew (the one before was refused). Null: this device is not signed in.
    /// </param>
    /// <param name="serve">Given the transport of each device that comes through the relay; it does the handshake and everything after.</param>
    public RelayHostLink(Func<bool, CancellationToken, Task<RelayEndpoint?>> endpoint, DeviceIdentity identity, Func<string> name, Func<IMessageTransport, Task> serve) =>
        (_endpoint, _identity, _name, _serve) = (endpoint, identity, name, serve);

    /// <summary>With a token that stays good for as long as the link lives.</summary>
    public RelayHostLink(RelayEndpoint relay, DeviceIdentity identity, Func<string> name, Func<IMessageTransport, Task> serve)
        : this((_, _) => Task.FromResult<RelayEndpoint?>(relay), identity, name, serve)
    {
    }

    public RelayLinkState State { get; private set; } = RelayLinkState.Connecting;
    /// <summary>Why it is not online; null while it is or has not failed yet.</summary>
    public string? Error { get; private set; }
    /// <summary>Capabilities reported by the relay's <c>GET /v1/info</c> (STUN / QUIC endpoints), when supported.</summary>
    public RelayServerInfo? ServerInfo { get; private set; }
    /// <summary>The state changed. Raised on a background thread.</summary>
    public event Action? Changed;
    /// <summary>Optional diagnostic log sink for host control-channel lifecycle events.</summary>
    public event Action<string>? Diagnostic;
    /// <summary>Raised when the relay notifies this cloud host that an account device was removed (design/cloud/01 §7.2).</summary>
    public event Action<string>? DeviceRemoved;
    /// <summary>Raised when the relay notifies this team host that a member was offboarded (<c>(teamId, accountId)</c>).</summary>
    public event Action<string, string>? TeamMemberRevoked;
    /// <summary>Raised when the relay warns this cloud host that auto-hibernation is imminent (design/cloud/01 §8.2).</summary>
    public event Action<int>? IdleWarning;
    /// <summary>Raised when the relay instructs this cloud host to perform an isolated in-place hot update.</summary>
    public event Action<RelayHostUpdateRequest>? HostUpdateRequested;
    /// <summary>Raised when the web console triggers a remote update on this opted-in device.</summary>
    public event Action<RelayDeviceUpdateRequest>? DeviceUpdateRequested;

    /// <summary>How long is waited before trying again; shortened in tests.</summary>
    internal TimeSpan? RetryPause { get; set; }
    /// <summary>Connect handshake timeout for <c>/v1/host</c>; shortened in tests.</summary>
    internal TimeSpan ConnectTimeout { get; set; } = DefaultConnectTimeout;
    /// <summary>Application-level upstream keepalive interval for <c>/v1/host</c>; shortened in tests.</summary>
    internal TimeSpan HeartbeatInterval { get; set; } = DefaultHeartbeatInterval;

    /// <summary>What this host offers besides paired devices (<see cref="RelayHostFeatures"/>), asked at every registration.</summary>
    public Func<IReadOnlyList<string>>? Features { get; init; }

    /// <summary>
    /// Tells the relay what <see cref="Features"/> says now, when online (at registration it is told anyway). A relay
    /// of before features ignores the message.
    /// </summary>
    public async Task AnnounceFeaturesAsync()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (Volatile.Read(ref _socket) is not { State: WebSocketState.Open } socket) return;
        var message = new RelayControlMessage { Type = "features", Features = [.. Features?.Invoke() ?? []] };
        var acquired = false;
        try
        {
            await _sending.WaitAsync().ConfigureAwait(false);
            acquired = true;
            if (Volatile.Read(ref _disposed) != 0) return;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            limit.CancelAfter(TimeSpan.FromSeconds(10));
            await socket.SendAsync((ReadOnlyMemory<byte>)JsonSerializer.SerializeToUtf8Bytes(message, RelayJsonContext.Default.RelayControlMessage), WebSocketMessageType.Text, true, limit.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is WebSocketException or IOException or OperationCanceledException or ObjectDisposedException)
        {
            // The connection is going; the next registration says it.
        }
        finally
        {
            if (acquired)
            {
                try { _sending.Release(); }
                catch (ObjectDisposedException) { }
            }
        }
    }

    /// <summary>
    /// Reports cloud host user input, agent turn busy state, and runtime version metadata to the relay
    /// (<c>{"type":"activity","busy":…,"lastInputAt":…}</c>, design/cloud/01 §4.4).
    /// </summary>
    public async Task ReportActivityAsync(
        bool busy,
        DateTimeOffset lastInputAt,
        CancellationToken cancellationToken = default,
        string? hostVersion = null,
        bool? hotUpdateSupported = null,
        string? baseImageVersion = null,
        string? hostArch = null)
    {
        if (Volatile.Read(ref _socket) is not { State: WebSocketState.Open } socket) return;
        var message = new RelayControlMessage
        {
            Type = "activity",
            Busy = busy,
            LastInputAt = lastInputAt.ToUnixTimeSeconds(),
            HostVersion = hostVersion,
            HotUpdateSupported = hotUpdateSupported,
            BaseImageVersion = baseImageVersion,
            HostArch = hostArch,
        };
        await SendControlBestEffortAsync(socket, message, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reports update progress (<c>checking</c> / <c>downloading</c> / <c>ready</c> / <c>restarting</c> / <c>up_to_date</c> / <c>failed</c>) to the relay.</summary>
    public async Task ReportHostUpdateStatusAsync(
        string state,
        string? version = null,
        string? error = null,
        CancellationToken cancellationToken = default,
        string? requestId = null)
    {
        if (Volatile.Read(ref _socket) is not { State: WebSocketState.Open } socket) return;
        var message = new RelayControlMessage
        {
            Type = "host-update-status",
            UpdateState = state,
            Version = version,
            UpdateError = error,
            RequestId = string.IsNullOrWhiteSpace(requestId) ? null : requestId.Trim(),
        };
        await SendControlBestEffortAsync(socket, message, cancellationToken).ConfigureAwait(false);
    }

    private async Task SendControlBestEffortAsync(ClientWebSocket socket, RelayControlMessage message, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        var acquired = false;
        try
        {
            await _sending.WaitAsync(cancellationToken).ConfigureAwait(false);
            acquired = true;
            if (Volatile.Read(ref _disposed) != 0) return;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, cancellationToken);
            limit.CancelAfter(TimeSpan.FromSeconds(10));
            await socket.SendAsync((ReadOnlyMemory<byte>)JsonSerializer.SerializeToUtf8Bytes(message, RelayJsonContext.Default.RelayControlMessage), WebSocketMessageType.Text, true, limit.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is WebSocketException or IOException or OperationCanceledException or ObjectDisposedException)
        {
            // Control socket is closing or reconnecting; the next heartbeat will report fresh state.
        }
        finally
        {
            if (acquired)
            {
                try { _sending.Release(); }
                catch (ObjectDisposedException) { }
            }
        }
    }

    public void Start() => _running ??= Task.Run(RunAsync);

    /// <summary>
    /// Wakes the reconnect loop immediately (cancelling any backoff sleep) and, when currently online, sends an
    /// immediate liveness probe—aborting a stalled/half-open socket so reconnection starts right away.
    /// Call on OS network changes or system wake from sleep.
    /// </summary>
    public void NudgeReconnect()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        CancellationTokenSource oldNudge;
        lock (_nudgeGate)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            oldNudge = _nudge;
            _nudge = new CancellationTokenSource();
        }
        try { oldNudge.Cancel(); }
        catch (ObjectDisposedException) { }
        finally { oldNudge.Dispose(); }

        if (Volatile.Read(ref _socket) is { } active)
        {
            _ = ProbeActiveSocketAsync(active);
        }
    }

    private async Task ProbeActiveSocketAsync(ClientWebSocket socket)
    {
        if (Volatile.Read(ref _disposed) != 0 || socket.State != WebSocketState.Open) return;
        try
        {
            if (!await SendPingAsync(socket, TimeSpan.FromSeconds(5), _stop.Token).ConfigureAwait(false))
            {
                Log("Host control socket failed liveness probe after network/wake event; aborting to reconnect.");
                try { socket.Abort(); }
                catch (ObjectDisposedException) { }
            }
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task<bool> SendPingAsync(ClientWebSocket socket, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0) return false;
        var acquired = false;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, cancellationToken);
            limit.CancelAfter(timeout);
            await _sending.WaitAsync(limit.Token).ConfigureAwait(false);
            acquired = true;
            if (Volatile.Read(ref _disposed) != 0 || socket.State != WebSocketState.Open) return false;
            await socket.SendAsync(PingFrameBytes, WebSocketMessageType.Text, true, limit.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception e) when (e is WebSocketException or IOException or OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {
            return false;
        }
        finally
        {
            if (acquired)
            {
                try { _sending.Release(); }
                catch (ObjectDisposedException) { }
            }
        }
    }

    private async Task HeartbeatLoopAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        var interval = HeartbeatInterval;
        if (interval <= TimeSpan.Zero || interval == Timeout.InfiniteTimeSpan) return;
        using var timer = new PeriodicTimer(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                if (!await SendPingAsync(socket, TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false))
                {
                    Log("Host control heartbeat ping failed; aborting socket to trigger reconnect.");
                    try { socket.Abort(); }
                    catch (ObjectDisposedException) { }
                    return;
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private void Log(string message)
    {
        try { Diagnostic?.Invoke(message); }
        catch { }
    }

    private async Task RunAsync()
    {
        var failures = 0;
        // After a refused token the next attempt asks for one made anew; refused again, there is nothing to try soon.
        var fresh = false;
        while (!_stop.IsCancellationRequested)
        {
            var pause = Pauses[Math.Min(failures, Pauses.Length - 1)];
            var askedFresh = fresh;
            var nudged = false;
            try
            {
                Set(RelayLinkState.Connecting, Error);
                using var connectLimit = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                connectLimit.CancelAfter(ConnectTimeout);
                var relay = await _endpoint(fresh, connectLimit.Token).ConfigureAwait(false)
                            ?? throw new RelayException(RelayFailure.Unauthorized, "This computer is not signed in to the relay.");
                fresh = false;
                using var socket = await RelaySockets.ConnectAsync(relay, "v1/host", connectLimit.Token).ConfigureAwait(false);
                await RegisterAsync(socket).ConfigureAwait(false);
                ServerInfo = await RelayCapabilitiesCache.GetAsync(relay.Url, _stop.Token).ConfigureAwait(false);
                failures = 0;
                pause = Pauses[0];
                Volatile.Write(ref _socket, socket);
                Set(RelayLinkState.Online, null);
                Log($"Relay host online at {relay.Url}.");
                using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                var heartbeat = HeartbeatLoopAsync(socket, sessionCts.Token);
                try
                {
                    while (await ReceiveAsync(socket, _stop.Token).ConfigureAwait(false) is { } message)
                    {
                        if (message.Type == "connect" && RelaySockets.IsTunnelId(message.Tunnel))
                        {
                            _ = MeetAsync(message.Tunnel!);
                        }
                        else if (message.Type == "device-removed" && !string.IsNullOrWhiteSpace(message.DeviceId))
                        {
                            SafeInvoke(() => DeviceRemoved?.Invoke(message.DeviceId));
                        }
                        else if (message.Type == "team-member-revoked"
                            && !string.IsNullOrWhiteSpace(message.TeamId)
                            && !string.IsNullOrWhiteSpace(message.AccountId))
                        {
                            SafeInvoke(() => TeamMemberRevoked?.Invoke(message.TeamId.Trim(), message.AccountId.Trim()));
                        }
                        else if (message.Type == "idle-warning" && message.SecondsRemaining is { } seconds)
                        {
                            SafeInvoke(() => IdleWarning?.Invoke(seconds));
                        }
                        else if (message.Type == "host-update"
                            && !string.IsNullOrWhiteSpace(message.Version)
                            && !string.IsNullOrWhiteSpace(message.DownloadUrl)
                            && !string.IsNullOrWhiteSpace(message.Sha256))
                        {
                            SafeInvoke(() => HostUpdateRequested?.Invoke(new RelayHostUpdateRequest(
                                message.Version.Trim(),
                                message.DownloadUrl.Trim(),
                                message.Sha256.Trim(),
                                message.Size)));
                        }
                        else if (message.Type == "device-update")
                        {
                            var requestId = string.IsNullOrWhiteSpace(message.RequestId) ? "" : message.RequestId.Trim();
                            var action = string.IsNullOrWhiteSpace(message.Action) ? "download" : message.Action.Trim().ToLowerInvariant();
                            var channel = string.IsNullOrWhiteSpace(message.Channel) ? null : message.Channel.Trim().ToLowerInvariant();
                            SafeInvoke(() => DeviceUpdateRequested?.Invoke(new RelayDeviceUpdateRequest(requestId, action, channel)));
                        }
                    }
                }
                finally
                {
                    sessionCts.Cancel();
                    Volatile.Write(ref _socket, null);
                    try { await heartbeat.ConfigureAwait(false); }
                    catch { }
                }
                var closeCode = (int?)socket.CloseStatus;
                Log($"Relay host connection ended: closeStatus={closeCode?.ToString() ?? "none"} ({socket.CloseStatusDescription ?? ""}).");
                switch (closeCode)
                {
                    case ReplacedCloseCode:
                        pause = LongPause;
                        throw new RelayException(RelayFailure.Busy, "This device is connected to the relay from somewhere else (another copy of the app with the same key?).");
                    case SignedOutCloseCode:
                        throw new RelayException(RelayFailure.Unauthorized, "This computer was signed out of the relay.");
                    default:
                        throw new RelayException(RelayFailure.Unreachable, "The relay closed the connection.");
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e) when (e is IOException or WebSocketException or System.Net.Sockets.SocketException or HttpRequestException
                or JsonException or OperationCanceledException or InvalidOperationException or FormatException
                or System.Security.Cryptography.CryptographicException or UnauthorizedAccessException)
            {
                failures++;
                if (e is RelayException { Failure: RelayFailure.Unauthorized })
                {
                    // Once more right away with a new token (the old one may only have run out); then seldom.
                    fresh = !askedFresh;
                    pause = askedFresh ? LongPause : Pauses[0];
                }
                var detail = e is OperationCanceledException ? "The relay did not answer in time." : e.Message;
                Log($"Relay host attempt failed (#{failures}, next pause {pause.TotalSeconds:0}s): {e.GetType().Name}: {detail}");
                Set(RelayLinkState.Failed, detail);
            }
            CancellationToken nudgeToken;
            lock (_nudgeGate) nudgeToken = _nudge.Token;
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, nudgeToken);
            try { await Task.Delay(RetryPause ?? pause, waitCts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                if (_stop.IsCancellationRequested) return;
                nudged = true;
                failures = 0;
                Log("Relay host backoff interrupted by network/wake nudge; reconnecting immediately.");
            }
            if (nudged) continue;
        }
    }

    private void SafeInvoke(Action action)
    {
        try { action(); }
        catch (Exception e) { Log($"Relay host event subscriber threw {e.GetType().Name}: {e.Message}"); }
    }

    private async Task RegisterAsync(ClientWebSocket socket)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        var challenge = await ReceiveAsync(socket, limit.Token).ConfigureAwait(false);
        if (challenge is not { Type: "challenge", Nonce: { } encoded }) throw new RelayException(RelayFailure.Protocol, "The relay did not ask for this device's key.");
        var nonce = Convert.FromBase64String(encoded);
        // Exactly 32 bytes are signed, under a label of their own: nothing a relay sends here can pass for a signature
        // of the secure channel's handshake.
        if (nonce.Length != 32) throw new RelayException(RelayFailure.Protocol, "The relay's challenge is not of the expected length.");
        var register = new RelayControlMessage
        {
            Type = "register",
            PublicKey = Convert.ToBase64String(_identity.PublicKey.Bytes),
            Name = _name(),
            Signature = Convert.ToBase64String(_identity.Sign(RelaySockets.RegistrationHash(nonce))),
            Features = Features?.Invoke() is { Count: > 0 } features ? [.. features] : null,
            Platform = RelayClientInfo.Platform,
            AppVersion = RelayClientInfo.AppVersion,
        };
        await socket.SendAsync((ReadOnlyMemory<byte>)JsonSerializer.SerializeToUtf8Bytes(register, RelayJsonContext.Default.RelayControlMessage), WebSocketMessageType.Text, true, limit.Token).ConfigureAwait(false);
        var answer = await ReceiveAsync(socket, limit.Token).ConfigureAwait(false) ?? throw (int?)socket.CloseStatus switch
        {
            FullCloseCode => new RelayException(RelayFailure.Busy, "The relay has no room for another host."),
            AccountFullCloseCode => new RelayException(RelayFailure.Busy, "The account has as many computers connected to the relay as it may."),
            // The sign-in is another device's (this one's key changed since): signing in again sets it right.
            BadRegistrationCloseCode => new RelayException(RelayFailure.Unauthorized, "The relay does not accept this computer's key with its sign-in. Sign in to the relay again."),
            _ => new RelayException(RelayFailure.Protocol, "The relay refused this device's registration."),
        };
        if (answer.Type != "registered" || answer.DeviceId != _identity.Id) throw new RelayException(RelayFailure.Protocol, "The relay registered this device under another id.");
    }

    // A device waits in the tunnel: this host comes to its other end and serves it like any device that connects.
    private async Task MeetAsync(string tunnel)
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            limit.CancelAfter(TimeSpan.FromSeconds(15));
            if (await _endpoint(false, limit.Token).ConfigureAwait(false) is not { } relay) return;
            var transport = await JoinHostTunnelAsync(relay, tunnel, limit.Token).ConfigureAwait(false);
            _serving[transport] = true;
            try
            {
                if (_stop.IsCancellationRequested) await transport.DisposeAsync().ConfigureAwait(false);
                else await _serve(transport).ConfigureAwait(false);
            }
            finally
            {
                _serving.TryRemove(transport, out _);
            }
        }
        catch (Exception e) when (e is IOException or WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            Log($"Relay host failed to join tunnel {tunnel}: {e.GetType().Name}: {e.Message}");
        }
    }

    private async Task<IMessageTransport> JoinHostTunnelAsync(RelayEndpoint relay, string tunnel, CancellationToken cancellationToken)
    {
        try
        {
            return await ConnectHostTunnelTransportAsync(relay, tunnel, cancellationToken).ConfigureAwait(false);
        }
        catch (RelayException e) when (e.Failure == RelayFailure.Unauthorized)
        {
            // The standing /v1/host socket only checked the Bearer token at upgrade time; refresh once if stale.
            Log($"Relay tunnel {tunnel} returned 401; refreshing access token and retrying once.");
            var refreshed = await _endpoint(true, cancellationToken).ConfigureAwait(false)
                ?? throw new RelayException(RelayFailure.Unauthorized, "This computer is not signed in to the relay.");
            return await ConnectHostTunnelTransportAsync(refreshed, tunnel, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<IMessageTransport> ConnectHostTunnelTransportAsync(RelayEndpoint relay, string tunnel, CancellationToken cancellationToken)
    {
        IMessageTransport? transport = null;
        if (RelaySockets.IsQuicAvailable)
        {
            var info = ServerInfo ?? await RelayCapabilitiesCache.GetAsync(relay.Url, cancellationToken).ConfigureAwait(false);
            if (info?.TryGetQuicUri() is { } quicUri)
            {
                transport = await RelaySockets.TryConnectQuicTunnelAsync(quicUri, tunnel, "host", relay.Token, cancellationToken).ConfigureAwait(false);
            }
        }
        return transport ?? new WebSocketTransport(await RelaySockets.ConnectAsync(relay, $"v1/tunnel/{tunnel}?role=host", cancellationToken).ConfigureAwait(false));
    }

    /// <summary>The next control message; null when the relay closed the connection.</summary>
    private static async Task<RelayControlMessage?> ReceiveAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[4096];
        var length = 0;
        while (true)
        {
            var received = await socket.ReceiveAsync(buffer.AsMemory(length), cancellationToken).ConfigureAwait(false);
            if (received.MessageType == WebSocketMessageType.Close) return null;
            length += received.Count;
            if (received.EndOfMessage) break;
            if (length == buffer.Length) throw new RelayException(RelayFailure.Protocol, "The relay sent a message that is too long.");
        }
        return JsonSerializer.Deserialize(buffer.AsSpan(0, length), RelayJsonContext.Default.RelayControlMessage)
               ?? throw new RelayException(RelayFailure.Protocol, "The relay sent an empty message.");
    }

    private void Set(RelayLinkState state, string? error)
    {
        if (State == state && Error == error) return;
        (State, Error) = (state, error);
        SafeInvoke(() => Changed?.Invoke());
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _stop.Cancel(); }
        catch (ObjectDisposedException) { }
        if (_running is { } running)
        {
            try { await running.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
            catch (Exception e) when (e is TimeoutException or OperationCanceledException) { }
        }
        // Who came in through the relay leaves with it: turning relay access off ends their connections.
        foreach (var transport in _serving.Keys) await transport.DisposeAsync().ConfigureAwait(false);
        CancellationTokenSource nudge;
        lock (_nudgeGate) nudge = _nudge;
        nudge.Dispose();
        _sending.Dispose();
        _stop.Dispose();
    }
}
