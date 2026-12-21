using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Octopus.Remote.Protocol;
using Octopus.Remote.Relay;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;

namespace Octopus.Remote.Client;

/// <summary>Summary of a team returned by <c>GET /v1/teams</c>.</summary>
public sealed record TeamSummary(
    string Id,
    string Slug,
    string Name,
    string? AvatarUrl,
    string? Timezone,
    long AuthVersion,
    string? RoleId,
    string RoleKey,
    string RoleName,
    string MemberStatus,
    string? PlanId,
    string? SubscriptionStatus,
    int SeatLimit)
{
    public bool IsActiveMember => string.Equals(MemberStatus, "active", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Team provider metadata returned inside <c>GET /v1/teams/{teamId}/bootstrap</c>.</summary>
public sealed record TeamProviderSummary(
    string Id,
    string Kind,
    string Name,
    bool IsDefault,
    bool Enabled,
    IReadOnlyList<string> AllowedModels,
    IReadOnlyList<string> BlockedModels,
    string? FallbackModel,
    bool EnforceForTeam);

/// <summary>Full team bootstrap payload returned by <c>GET /v1/teams/{teamId}/bootstrap</c>.</summary>
public sealed record TeamBootstrapInfo(
    string TeamId,
    string Slug,
    string Name,
    string? Timezone,
    long AuthVersion,
    string MemberStatus,
    string? RoleId,
    string RoleKey,
    string RoleName,
    string? SubscriptionPlanId,
    string? SubscriptionStatus,
    bool SubscriptionUsable,
    int SeatLimit,
    IReadOnlyList<string> EffectivePermissions,
    IReadOnlyList<TeamProviderSummary> Providers,
    long ConfigVersion,
    string? TeamConfigJson,
    string? EnforcedPolicyJson);

/// <summary>Shared cloud machine owned by a team returned by <c>GET /v1/teams/{teamId}/cloud/machines</c>.</summary>
public sealed record TeamCloudMachineInfo(
    string Id,
    string TeamId,
    string Name,
    string? PlanId,
    string State,
    string? Stage,
    string? DeviceId,
    string? SandboxId,
    string? PreviewSlug,
    string? PreviewOriginTemplate,
    string? CreatedByAccountId,
    string EffectiveAccessLevel,
    bool Online,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? UpdatedAt)
{
    public bool IsViewer => string.Equals(EffectiveAccessLevel, "viewer", StringComparison.OrdinalIgnoreCase);
    public bool IsOperator => string.Equals(EffectiveAccessLevel, "operator", StringComparison.OrdinalIgnoreCase);
    public bool IsMaintainer => string.Equals(EffectiveAccessLevel, "maintainer", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Short-lived connection ticket returned by <c>POST /v1/teams/{teamId}/cloud/machines/{machineId}/connect-ticket</c>.</summary>
public sealed record TeamConnectTicket(
    string MachineId,
    string HostDeviceId,
    string HostPublicKey,
    string HostAccessTicket,
    string? InferenceTicket,
    string TeamId,
    long AuthVersion,
    string AccessLevel,
    IReadOnlyList<string> Permissions,
    string? EnforcedPolicyHash,
    DateTimeOffset ExpiresAt);

/// <summary>Lifecycle state of a live team cloud machine connection.</summary>
public enum TeamSessionState
{
    Disconnected,
    Connecting,
    Connected,
    Refreshing,
    Revoked,
    Failed,
}

/// <summary>HTTP or policy failure returned by <c>Octopus-Server</c>'s <c>/v1/teams/*</c> endpoints.</summary>
public class TeamApiException : Exception
{
    public TeamApiException(HttpStatusCode statusCode, string? errorCode, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        ErrorCode = errorCode;
    }

    public HttpStatusCode StatusCode { get; }
    public string? ErrorCode { get; }

    /// <summary>True when the server or host rejected team membership/permissions (403/401 or revocation code).</summary>
    public bool IsAccessRevoked =>
        StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized
        || IsRevocationCode(ErrorCode);

    public static bool IsRevocationCode(string? code) =>
        !string.IsNullOrWhiteSpace(code) && code.Trim().ToLowerInvariant() switch
        {
            "forbidden"
            or "not_allowed"
            or "member_revoked"
            or "team_membership_revoked"
            or "team_member_revoked"
            or "access_denied"
            or "access_level_denied"
            or "ticket_auth_version_stale"
            or "principal_mismatch"
            or "ticket_cnf_mismatch"
            or "subscription_inactive"
            or "team_not_found" => true,
            _ => false,
        };
}

/// <summary>Raised when team access to a machine is revoked or denied (403 / <c>NotAllowed</c>); callers must never auto-retry.</summary>
public sealed class TeamAccessRevokedException(string? errorCode, string message, HttpStatusCode statusCode = HttpStatusCode.Forbidden, Exception? innerException = null)
    : TeamApiException(statusCode, errorCode, message, innerException);

/// <summary>NativeAOT-compatible client interface for <c>Octopus-Server</c> <c>/v1/teams/*</c> endpoints.</summary>
public interface ITeamApiClient
{
    Task<IReadOnlyList<TeamSummary>> ListTeamsAsync(Uri serverBaseUrl, string bearerToken, CancellationToken cancellationToken = default);
    Task<TeamBootstrapInfo> GetBootstrapAsync(Uri serverBaseUrl, string bearerToken, string teamId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<TeamCloudMachineInfo>> ListCloudMachinesAsync(Uri serverBaseUrl, string bearerToken, string teamId, CancellationToken cancellationToken = default);
    Task<TeamConnectTicket> RequestConnectTicketAsync(Uri serverBaseUrl, string bearerToken, string teamId, string machineId, string clientPublicKeyBase64, CancellationToken cancellationToken = default);
    Task<TeamConnectTicket> RequestSelfHostedConnectTicketAsync(Uri serverBaseUrl, string bearerToken, string teamId, string hostId, string clientPublicKeyBase64, CancellationToken cancellationToken = default) =>
        RequestConnectTicketAsync(serverBaseUrl, bearerToken, teamId, hostId, clientPublicKeyBase64, cancellationToken);
}

/// <summary>Server endpoint and fresh <c>oa1.*</c> Bearer token supplied to <see cref="TeamConnectClient"/>.</summary>
public sealed record TeamAuthEndpoint(Uri ServerBaseUrl, string BearerToken);

/// <summary>
/// Active E2E encrypted session to a team cloud machine, managing background ticket renewal before expiry
/// (<c>team/refreshTicket</c>) and graceful termination on revocation (<c>403</c> / <c>NotAllowed</c>) without retries.
/// </summary>
public sealed class TeamMachineSession : IAsyncDisposable
{
    public static readonly TimeSpan DefaultRefreshLeadTime = TimeSpan.FromMinutes(3);

    private readonly ITeamApiClient _api;
    private readonly Func<bool, CancellationToken, Task<TeamAuthEndpoint?>> _authSupplier;
    private readonly string _clientPublicKeyBase64;
    private readonly bool _isSelfHosted;
    private readonly TimeSpan _refreshLeadTime;
    private readonly TimeProvider _clock;
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private ITimer? _refreshTimer;
    private int _refreshCount;
    private bool _disposed;

    internal TeamMachineSession(
        string teamId,
        string machineId,
        string hostDeviceId,
        RemoteHostClient client,
        TeamConnectTicket initialTicket,
        TeamAuthenticateResultMessage initialAuth,
        ITeamApiClient api,
        Func<bool, CancellationToken, Task<TeamAuthEndpoint?>> authSupplier,
        string clientPublicKeyBase64,
        TimeSpan? refreshLeadTime = null,
        TimeProvider? clock = null,
        bool isSelfHosted = false)
    {
        TeamId = teamId;
        MachineId = machineId;
        HostDeviceId = hostDeviceId;
        Client = client;
        CurrentTicket = initialTicket;
        CurrentAuth = initialAuth;
        _api = api;
        _authSupplier = authSupplier;
        _clientPublicKeyBase64 = clientPublicKeyBase64;
        _isSelfHosted = isSelfHosted;
        _refreshLeadTime = refreshLeadTime ?? DefaultRefreshLeadTime;
        _clock = clock ?? TimeProvider.System;
        State = TeamSessionState.Connected;

        _ = client.Completion.ContinueWith(_ => OnTransportClosed(), TaskScheduler.Default);
        ScheduleNextRefresh(initialTicket.ExpiresAt);
    }

    public string TeamId { get; }
    public string MachineId { get; }
    public string HostDeviceId { get; }
    public RemoteHostClient Client { get; }
    public TeamConnectTicket CurrentTicket { get; private set; }
    public TeamAuthenticateResultMessage CurrentAuth { get; private set; }
    public TeamSessionState State { get; private set; }
    public string? LastError { get; private set; }
    public bool IsRevoked => State == TeamSessionState.Revoked;
    public bool IsReadOnlyViewer =>
        string.Equals(CurrentAuth.AccessLevel, "viewer", StringComparison.OrdinalIgnoreCase);
    public int RefreshCount => Volatile.Read(ref _refreshCount);

    /// <summary>Raised on any thread whenever <see cref="State"/>, <see cref="CurrentTicket"/>, or <see cref="CurrentAuth"/> changes.</summary>
    public event Action<TeamMachineSession>? StateChanged;

    /// <summary>Manually triggers an immediate ticket renewal (used by tests or proactive refreshes).</summary>
    public Task<bool> RefreshNowAsync(CancellationToken cancellationToken = default) =>
        RunRefreshCoreAsync(cancellationToken);

    private void ScheduleNextRefresh(DateTimeOffset expiresAt)
    {
        lock (_gate)
        {
            if (_disposed || State is TeamSessionState.Revoked or TeamSessionState.Disconnected)
            {
                return;
            }

            var now = _clock.GetUtcNow();
            var remaining = expiresAt - now;
            TimeSpan delay;
            if (remaining <= TimeSpan.Zero)
            {
                delay = TimeSpan.FromMilliseconds(50);
            }
            else if (remaining > _refreshLeadTime)
            {
                delay = remaining - _refreshLeadTime;
            }
            else
            {
                // Short-lived tickets (including tests): refresh at half the remaining lifetime, clamped to >= 50ms.
                delay = TimeSpan.FromMilliseconds(Math.Max(50, remaining.TotalMilliseconds / 2.0));
            }

            _refreshTimer?.Dispose();
            _refreshTimer = _clock.CreateTimer(
                static state => ((TeamMachineSession)state!).OnRefreshTimerTick(),
                this,
                delay,
                Timeout.InfiniteTimeSpan);
        }
    }

    private void OnRefreshTimerTick()
    {
        if (_disposed) return;
        _ = Task.Run(() => RunRefreshCoreAsync(_disposeCts.Token));
    }

    private async Task<bool> RunRefreshCoreAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_disposed || State is TeamSessionState.Revoked or TeamSessionState.Disconnected)
            {
                return false;
            }
            State = TeamSessionState.Refreshing;
        }
        StateChanged?.Invoke(this);

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token, cancellationToken);
            var auth = await _authSupplier(false, linked.Token).ConfigureAwait(false);
            if (auth is null)
            {
                await TransitionToRevokedAsync("not_signed_in", "Signed out from Octopus account.").ConfigureAwait(false);
                return false;
            }

            TeamConnectTicket ticket;
            try
            {
                ticket = _isSelfHosted
                    ? await _api.RequestSelfHostedConnectTicketAsync(auth.ServerBaseUrl, auth.BearerToken, TeamId, MachineId, _clientPublicKeyBase64, linked.Token).ConfigureAwait(false)
                    : await _api.RequestConnectTicketAsync(auth.ServerBaseUrl, auth.BearerToken, TeamId, MachineId, _clientPublicKeyBase64, linked.Token).ConfigureAwait(false);
            }
            catch (TeamApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
            {
                // Refresh oa1.* once on 401; if still denied or 403, treat as revoked and never loop.
                var freshAuth = await _authSupplier(true, linked.Token).ConfigureAwait(false);
                if (freshAuth is null)
                {
                    await TransitionToRevokedAsync(ex.ErrorCode ?? "unauthorized", ex.Message).ConfigureAwait(false);
                    return false;
                }

                ticket = _isSelfHosted
                    ? await _api.RequestSelfHostedConnectTicketAsync(freshAuth.ServerBaseUrl, freshAuth.BearerToken, TeamId, MachineId, _clientPublicKeyBase64, linked.Token).ConfigureAwait(false)
                    : await _api.RequestConnectTicketAsync(freshAuth.ServerBaseUrl, freshAuth.BearerToken, TeamId, MachineId, _clientPublicKeyBase64, linked.Token).ConfigureAwait(false);
            }

            var refreshed = await Client.RefreshTeamTicketAsync(
                ticket.HostAccessTicket,
                ticket.InferenceTicket,
                linked.Token).ConfigureAwait(false);

            lock (_gate)
            {
                if (_disposed || State == TeamSessionState.Revoked)
                {
                    return false;
                }
                CurrentTicket = ticket;
                CurrentAuth = refreshed;
                State = TeamSessionState.Connected;
                LastError = null;
            }
            Interlocked.Increment(ref _refreshCount);
            StateChanged?.Invoke(this);
            ScheduleNextRefresh(ticket.ExpiresAt);
            return true;
        }
        catch (TeamApiException ex) when (ex.IsAccessRevoked)
        {
            await TransitionToRevokedAsync(ex.ErrorCode ?? "forbidden", ex.Message).ConfigureAwait(false);
            return false;
        }
        catch (RemoteException ex) when (ex.Code == RemoteMethods.NotAllowed)
        {
            await TransitionToRevokedAsync(ex.Message, $"Team host rejected ticket refresh: {ex.Message}").ConfigureAwait(false);
            return false;
        }
        catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested || cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            // Transient network error: restore Connected if channel is still open and retry once before expiry; never loop on closed/expired channel.
            var reschedule = false;
            lock (_gate)
            {
                if (!_disposed && State != TeamSessionState.Revoked && !Client.Completion.IsCompleted)
                {
                    State = TeamSessionState.Connected;
                    LastError = ex.Message;
                    if (CurrentTicket.ExpiresAt > _clock.GetUtcNow() + TimeSpan.FromSeconds(5))
                    {
                        reschedule = true;
                    }
                }
            }
            StateChanged?.Invoke(this);
            if (reschedule)
            {
                var retryAt = _clock.GetUtcNow() + TimeSpan.FromSeconds(15);
                if (retryAt < CurrentTicket.ExpiresAt)
                {
                    ScheduleNextRefresh(retryAt + _refreshLeadTime);
                }
            }
            return false;
        }
    }

    private async Task TransitionToRevokedAsync(string? code, string message)
    {
        ITimer? timer;
        lock (_gate)
        {
            if (State == TeamSessionState.Revoked) return;
            State = TeamSessionState.Revoked;
            LastError = string.IsNullOrWhiteSpace(message) ? (code ?? "Access revoked") : message;
            timer = _refreshTimer;
            _refreshTimer = null;
        }
        timer?.Dispose();
        StateChanged?.Invoke(this);
        try { await Client.DisposeAsync().ConfigureAwait(false); }
        catch { }
    }

    private void OnTransportClosed()
    {
        ITimer? timer;
        var changed = false;
        lock (_gate)
        {
            timer = _refreshTimer;
            _refreshTimer = null;
            if (State is not TeamSessionState.Revoked and not TeamSessionState.Disconnected)
            {
                State = TeamSessionState.Disconnected;
                changed = true;
            }
        }
        timer?.Dispose();
        if (changed)
        {
            StateChanged?.Invoke(this);
        }
    }

    public async ValueTask DisposeAsync()
    {
        ITimer? timer;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            if (State != TeamSessionState.Revoked)
            {
                State = TeamSessionState.Disconnected;
            }
            timer = _refreshTimer;
            _refreshTimer = null;
        }
        timer?.Dispose();
        try { _disposeCts.Cancel(); } catch { }
        _disposeCts.Dispose();
        try { await Client.DisposeAsync().ConfigureAwait(false); }
        catch { }
    }
}

/// <summary>
/// NativeAOT-compatible HTTP + E2E connection client for Octopus Team APIs (<c>/v1/teams/*</c>) and team cloud machines.
/// Orchestrates P-256 ticket acquisition, ephemeral <see cref="PeerExpectation.Paired(DevicePublicKey)"/> handshake,
/// immediate in-channel <c>team/authenticate</c>, and background <c>team/refreshTicket</c> renewal.
/// </summary>
public sealed class TeamConnectClient : ITeamApiClient, IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly TimeProvider _clock;

    public TeamConnectClient(HttpClient? httpClient = null, TimeProvider? clock = null)
    {
        if (httpClient is not null)
        {
            _http = httpClient;
            _ownsHttp = false;
        }
        else
        {
            _http = new HttpClient(RelayHttp.CreateHandler())
            {
                Timeout = TimeSpan.FromSeconds(30),
            };
            _ownsHttp = true;
        }
        _clock = clock ?? TimeProvider.System;
    }

    public async Task<IReadOnlyList<TeamSummary>> ListTeamsAsync(
        Uri serverBaseUrl,
        string bearerToken,
        CancellationToken cancellationToken = default)
    {
        var (status, bytes) = await SendAsync(HttpMethod.Get, serverBaseUrl, bearerToken, "v1/teams", null, cancellationToken).ConfigureAwait(false);
        ThrowOnFailure(status, bytes, "list teams");
        var parsed = Parse(bytes, TeamApiJsonContext.Default.TeamsListWireResponse)
            ?? throw new TeamApiException(status, "invalid_response", "The server returned an invalid teams response.");
        return [.. (parsed.Teams ?? []).Select(ToTeamSummary)];
    }

    public async Task<TeamBootstrapInfo> GetBootstrapAsync(
        Uri serverBaseUrl,
        string bearerToken,
        string teamId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(teamId)) throw new ArgumentException("Team id is required.", nameof(teamId));
        var path = $"v1/teams/{Uri.EscapeDataString(teamId.Trim())}/bootstrap";
        var (status, bytes) = await SendAsync(HttpMethod.Get, serverBaseUrl, bearerToken, path, null, cancellationToken).ConfigureAwait(false);
        ThrowOnFailure(status, bytes, "fetch team bootstrap");
        var parsed = Parse(bytes, TeamApiJsonContext.Default.TeamBootstrapWireResponse)
            ?? throw new TeamApiException(status, "invalid_response", "The server returned an invalid team bootstrap response.");
        return ToBootstrap(parsed, teamId.Trim());
    }

    public async Task<IReadOnlyList<TeamCloudMachineInfo>> ListCloudMachinesAsync(
        Uri serverBaseUrl,
        string bearerToken,
        string teamId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(teamId)) throw new ArgumentException("Team id is required.", nameof(teamId));
        var path = $"v1/teams/{Uri.EscapeDataString(teamId.Trim())}/cloud/machines";
        var (status, bytes) = await SendAsync(HttpMethod.Get, serverBaseUrl, bearerToken, path, null, cancellationToken).ConfigureAwait(false);
        ThrowOnFailure(status, bytes, "list team cloud machines");
        var parsed = Parse(bytes, TeamApiJsonContext.Default.TeamCloudMachinesWireResponse)
            ?? throw new TeamApiException(status, "invalid_response", "The server returned an invalid team cloud machines response.");
        return [.. (parsed.Machines ?? []).Select(m => ToMachine(m, teamId.Trim()))];
    }

    public async Task<TeamConnectTicket> RequestConnectTicketAsync(
        Uri serverBaseUrl,
        string bearerToken,
        string teamId,
        string machineId,
        string clientPublicKeyBase64,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(teamId)) throw new ArgumentException("Team id is required.", nameof(teamId));
        if (string.IsNullOrWhiteSpace(machineId)) throw new ArgumentException("Machine id is required.", nameof(machineId));
        if (string.IsNullOrWhiteSpace(clientPublicKeyBase64)) throw new ArgumentException("Client public key is required.", nameof(clientPublicKeyBase64));

        var path = $"v1/teams/{Uri.EscapeDataString(teamId.Trim())}/cloud/machines/{Uri.EscapeDataString(machineId.Trim())}/connect-ticket";
        var body = JsonSerializer.SerializeToUtf8Bytes(
            new TeamConnectTicketWireRequest { ClientPublicKey = clientPublicKeyBase64.Trim() },
            TeamApiJsonContext.Default.TeamConnectTicketWireRequest);
        var (status, bytes) = await SendAsync(HttpMethod.Post, serverBaseUrl, bearerToken, path, body, cancellationToken).ConfigureAwait(false);
        ThrowOnFailure(status, bytes, "request team machine connect ticket");
        var parsed = Parse(bytes, TeamApiJsonContext.Default.TeamConnectTicketWireResponse);
        if (parsed is null
            || string.IsNullOrWhiteSpace(parsed.HostDeviceId)
            || string.IsNullOrWhiteSpace(parsed.HostPublicKey)
            || string.IsNullOrWhiteSpace(parsed.HostAccessTicket))
        {
            throw new TeamApiException(status, "invalid_response", "The server returned an incomplete connect-ticket payload.");
        }

        return ToTicket(parsed, teamId.Trim(), machineId.Trim());
    }

    public async Task<TeamConnectTicket> RequestSelfHostedConnectTicketAsync(
        Uri serverBaseUrl,
        string bearerToken,
        string teamId,
        string hostId,
        string clientPublicKeyBase64,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(teamId)) throw new ArgumentException("Team id is required.", nameof(teamId));
        if (string.IsNullOrWhiteSpace(hostId)) throw new ArgumentException("Host id is required.", nameof(hostId));
        if (string.IsNullOrWhiteSpace(clientPublicKeyBase64)) throw new ArgumentException("Client public key is required.", nameof(clientPublicKeyBase64));

        var path = $"v1/teams/{Uri.EscapeDataString(teamId.Trim())}/hosts/{Uri.EscapeDataString(hostId.Trim())}/connect-ticket";
        var body = JsonSerializer.SerializeToUtf8Bytes(
            new TeamConnectTicketWireRequest { ClientPublicKey = clientPublicKeyBase64.Trim() },
            TeamApiJsonContext.Default.TeamConnectTicketWireRequest);
        var (status, bytes) = await SendAsync(HttpMethod.Post, serverBaseUrl, bearerToken, path, body, cancellationToken).ConfigureAwait(false);
        ThrowOnFailure(status, bytes, "request self-hosted team connect ticket");
        var parsed = Parse(bytes, TeamApiJsonContext.Default.TeamConnectTicketWireResponse);
        if (parsed is null
            || string.IsNullOrWhiteSpace(parsed.HostDeviceId)
            || string.IsNullOrWhiteSpace(parsed.HostPublicKey)
            || string.IsNullOrWhiteSpace(parsed.HostAccessTicket))
        {
            throw new TeamApiException(status, "invalid_response", "The server returned an incomplete connect-ticket payload.");
        }

        return ToTicket(parsed, teamId.Trim(), hostId.Trim());
    }

    /// <summary>
    /// Connects to a team cloud machine end-to-end:
    /// requests a P-256 bound <c>connect-ticket</c>, establishes an ephemeral E2E <see cref="SecureChannel"/> using
    /// <see cref="PeerExpectation.Paired(DevicePublicKey)"/>, immediately sends <c>team/authenticate</c> inside the
    /// encrypted channel, and starts the background ticket renewal timer (default 3 minutes before <c>expiresAt</c>).
    /// Throws <see cref="TeamAccessRevokedException"/> on 403 / <c>NotAllowed</c> so callers never auto-retry.
    /// </summary>
    public async Task<TeamMachineSession> ConnectMachineAsync(
        string teamId,
        string machineId,
        DeviceIdentity clientIdentity,
        DeviceDescription clientDescription,
        HelloMessage hello,
        Func<bool, CancellationToken, Task<TeamAuthEndpoint?>> authSupplier,
        Func<string, CancellationToken, Task<IMessageTransport>> dialTransport,
        TimeSpan? refreshLeadTime = null,
        CancellationToken cancellationToken = default,
        bool isSelfHosted = false)
    {
        ArgumentNullException.ThrowIfNull(clientIdentity);
        ArgumentNullException.ThrowIfNull(clientDescription);
        ArgumentNullException.ThrowIfNull(hello);
        ArgumentNullException.ThrowIfNull(authSupplier);
        ArgumentNullException.ThrowIfNull(dialTransport);

        var clientPublicKeyBase64 = Convert.ToBase64String(clientIdentity.PublicKey.Bytes);
        var auth = await authSupplier(false, cancellationToken).ConfigureAwait(false)
            ?? throw new TeamAccessRevokedException("not_signed_in", "Sign in to your Octopus account to connect to a team machine.", HttpStatusCode.Unauthorized);

        TeamConnectTicket ticket;
        try
        {
            ticket = isSelfHosted
                ? await RequestSelfHostedConnectTicketAsync(auth.ServerBaseUrl, auth.BearerToken, teamId, machineId, clientPublicKeyBase64, cancellationToken).ConfigureAwait(false)
                : await RequestConnectTicketAsync(auth.ServerBaseUrl, auth.BearerToken, teamId, machineId, clientPublicKeyBase64, cancellationToken).ConfigureAwait(false);
        }
        catch (TeamApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            var freshAuth = await authSupplier(true, cancellationToken).ConfigureAwait(false)
                ?? throw new TeamAccessRevokedException(ex.ErrorCode ?? "unauthorized", ex.Message, ex.StatusCode, ex);

            try
            {
                ticket = isSelfHosted
                    ? await RequestSelfHostedConnectTicketAsync(freshAuth.ServerBaseUrl, freshAuth.BearerToken, teamId, machineId, clientPublicKeyBase64, cancellationToken).ConfigureAwait(false)
                    : await RequestConnectTicketAsync(freshAuth.ServerBaseUrl, freshAuth.BearerToken, teamId, machineId, clientPublicKeyBase64, cancellationToken).ConfigureAwait(false);
            }
            catch (TeamApiException retryEx) when (retryEx.IsAccessRevoked)
            {
                throw new TeamAccessRevokedException(retryEx.ErrorCode, retryEx.Message, retryEx.StatusCode, retryEx);
            }
        }
        catch (TeamApiException ex) when (ex.IsAccessRevoked)
        {
            throw new TeamAccessRevokedException(ex.ErrorCode, ex.Message, ex.StatusCode, ex);
        }

        var hostPublicKey = ParseHostPublicKey(ticket.HostPublicKey);
        var expectedHost = PeerExpectation.Paired(hostPublicKey);
        var transport = await dialTransport(ticket.HostDeviceId, cancellationToken).ConfigureAwait(false);

        RemoteHostClient client;
        try
        {
            client = await RemoteHostClient.ConnectAsync(
                transport,
                clientIdentity,
                clientDescription,
                expectedHost,
                hello,
                new ConnectOptions(),
                cancellationToken,
                initialTeamAuth: new TeamAuthenticateMessage
                {
                    HostAccessTicket = ticket.HostAccessTicket,
                    InferenceTicket = ticket.InferenceTicket,
                }).ConfigureAwait(false);
        }
        catch (RemoteException ex) when (ex.Code == RemoteMethods.NotAllowed)
        {
            try { await transport.DisposeAsync().ConfigureAwait(false); } catch { }
            throw new TeamAccessRevokedException(ex.Message, $"Team host refused authentication: {ex.Message}", HttpStatusCode.Forbidden, ex);
        }
        catch
        {
            try { await transport.DisposeAsync().ConfigureAwait(false); } catch { }
            throw;
        }

        var authResult = client.TeamAuth ?? new TeamAuthenticateResultMessage
        {
            TeamId = ticket.TeamId,
            AccessLevel = ticket.AccessLevel,
            AuthVersion = ticket.AuthVersion,
            Permissions = [.. ticket.Permissions],
            EnforcedPolicyHash = ticket.EnforcedPolicyHash,
            ExpiresAtUnix = ticket.ExpiresAt.ToUnixTimeSeconds(),
        };

        return new TeamMachineSession(
            teamId: ticket.TeamId,
            machineId: ticket.MachineId,
            hostDeviceId: ticket.HostDeviceId,
            client: client,
            initialTicket: ticket,
            initialAuth: authResult,
            api: this,
            authSupplier: authSupplier,
            clientPublicKeyBase64: clientPublicKeyBase64,
            refreshLeadTime: refreshLeadTime,
            clock: _clock,
            isSelfHosted: isSelfHosted);
    }

    /// <summary>
    /// Parses a base64-encoded host P-256 public key (65-byte uncompressed point <c>0x04||X||Y</c>, or SPKI DER fallback)
    /// into a <see cref="DevicePublicKey"/> suitable for <see cref="PeerExpectation.Paired(DevicePublicKey)"/>.
    /// </summary>
    public static DevicePublicKey ParseHostPublicKey(string hostPublicKeyBase64)
    {
        if (string.IsNullOrWhiteSpace(hostPublicKeyBase64))
        {
            throw new FormatException("Host public key is empty.");
        }

        var raw = DecodeBase64Flexible(hostPublicKeyBase64.Trim());
        if (raw.Length == DevicePublicKey.Length)
        {
            return DevicePublicKey.Parse(raw);
        }

        // Fallback: SubjectPublicKeyInfo (SPKI DER) encoded P-256 public key
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportSubjectPublicKeyInfo(raw, out _);
        var parameters = ecdsa.ExportParameters(false);
        if (parameters.Q.X is not { Length: 32 } x || parameters.Q.Y is not { Length: 32 } y)
        {
            throw new CryptographicException("Host public key is not a valid P-256 key.");
        }
        var point = new byte[DevicePublicKey.Length];
        point[0] = 0x04;
        Buffer.BlockCopy(x, 0, point, 1, 32);
        Buffer.BlockCopy(y, 0, point, 33, 32);
        return DevicePublicKey.Parse(point);
    }

    private static byte[] DecodeBase64Flexible(string input)
    {
        var normalized = input.Replace('-', '+').Replace('_', '/');
        var mod = normalized.Length % 4;
        if (mod == 2) normalized += "==";
        else if (mod == 3) normalized += "=";
        return Convert.FromBase64String(normalized);
    }

    private async Task<(HttpStatusCode Status, byte[] Bytes)> SendAsync(
        HttpMethod method,
        Uri serverBaseUrl,
        string bearerToken,
        string relativePath,
        byte[]? body,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(serverBaseUrl);
        if (string.IsNullOrWhiteSpace(bearerToken))
        {
            throw new TeamApiException(HttpStatusCode.Unauthorized, "missing_token", "Bearer access token is required.");
        }

        var baseStr = serverBaseUrl.AbsoluteUri.TrimEnd('/');
        var uri = new Uri($"{baseStr}/{relativePath.TrimStart('/')}");
        using var request = new HttpRequestMessage(method, uri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken.Trim());
        if (body is not null)
        {
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }

        try
        {
            using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            return (response.StatusCode, bytes);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new RelayException(RelayFailure.Unreachable, "The server did not answer in time.", ex);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new RelayException(RelayFailure.Unreachable, $"The server cannot be reached: {RelayHttp.DescribeError(ex)}", ex);
        }
    }

    private static void ThrowOnFailure(HttpStatusCode status, byte[] bytes, string action)
    {
        if ((int)status is >= 200 and < 300) return;

        string? code = null;
        string? message = null;
        if (bytes.Length > 0)
        {
            try
            {
                var err = JsonSerializer.Deserialize(bytes, TeamApiJsonContext.Default.TeamApiErrorWireResponse);
                code = err?.Code ?? err?.Error;
                message = err?.Message ?? err?.Detail ?? err?.Error;
            }
            catch (JsonException)
            {
                message = Encoding.UTF8.GetString(bytes);
            }
        }

        var display = string.IsNullOrWhiteSpace(message)
            ? $"Failed to {action} (HTTP {(int)status})."
            : message.Trim();

        if (status == HttpStatusCode.Forbidden || TeamApiException.IsRevocationCode(code))
        {
            throw new TeamAccessRevokedException(code ?? "forbidden", display, status);
        }

        throw new TeamApiException(status, code, display);
    }

    private static T? Parse<T>(byte[] bytes, JsonTypeInfo<T> typeInfo)
    {
        if (bytes.Length == 0) return default;
        try
        {
            return JsonSerializer.Deserialize(bytes, typeInfo);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private static TeamSummary ToTeamSummary(TeamSummaryWire w) => new(
        Id: w.Id ?? "",
        Slug: w.Slug ?? "",
        Name: string.IsNullOrWhiteSpace(w.Name) ? (w.Slug ?? w.Id ?? "") : w.Name!,
        AvatarUrl: w.AvatarUrl,
        Timezone: w.Timezone,
        AuthVersion: w.AuthVersion,
        RoleId: w.RoleId,
        RoleKey: w.RoleKey ?? "",
        RoleName: string.IsNullOrWhiteSpace(w.RoleName) ? (w.RoleKey ?? "") : w.RoleName!,
        MemberStatus: w.MemberStatus ?? "active",
        PlanId: w.PlanId,
        SubscriptionStatus: w.SubscriptionStatus,
        SeatLimit: w.SeatLimit);

    private static TeamBootstrapInfo ToBootstrap(TeamBootstrapWireResponse w, string fallbackTeamId) => new(
        TeamId: !string.IsNullOrWhiteSpace(w.Id)
            ? w.Id!.Trim()
            : !string.IsNullOrWhiteSpace(w.TeamId)
                ? w.TeamId!.Trim()
                : fallbackTeamId,
        Slug: w.Slug ?? "",
        Name: string.IsNullOrWhiteSpace(w.Name) ? (w.Slug ?? fallbackTeamId) : w.Name!,
        Timezone: w.Timezone,
        AuthVersion: w.AuthVersion,
        MemberStatus: w.MemberStatus ?? "active",
        RoleId: w.RoleId,
        RoleKey: w.RoleKey ?? "",
        RoleName: string.IsNullOrWhiteSpace(w.RoleName) ? (w.RoleKey ?? "") : w.RoleName!,
        SubscriptionPlanId: !string.IsNullOrWhiteSpace(w.PlanId) ? w.PlanId!.Trim() : w.SubscriptionPlanId,
        SubscriptionStatus: w.SubscriptionStatus,
        SubscriptionUsable: w.SubscriptionUsable,
        SeatLimit: w.SeatLimit,
        EffectivePermissions: w.EffectivePermissions is { Count: > 0 } ? [.. w.EffectivePermissions] : [],
        Providers: w.Providers is { Count: > 0 } ? [.. w.Providers.Select(ToProvider)] : [],
        ConfigVersion: w.ConfigVersion,
        TeamConfigJson: ExtractJsonText(w.TeamConfigJson),
        EnforcedPolicyJson: ExtractJsonText(w.EnforcedPolicyJson));

    private static TeamProviderSummary ToProvider(TeamProviderSummaryWire w) => new(
        Id: w.Id ?? "",
        Kind: w.Kind ?? "",
        Name: string.IsNullOrWhiteSpace(w.Name) ? (w.Kind ?? w.Id ?? "") : w.Name!,
        IsDefault: w.IsDefault,
        Enabled: w.Enabled,
        AllowedModels: w.AllowedModels is { Count: > 0 } ? [.. w.AllowedModels] : [],
        BlockedModels: w.BlockedModels is { Count: > 0 } ? [.. w.BlockedModels] : [],
        FallbackModel: w.FallbackModel,
        EnforceForTeam: w.EnforceForTeam);

    private static TeamCloudMachineInfo ToMachine(TeamCloudMachineWire w, string fallbackTeamId) => new(
        Id: w.Id ?? "",
        TeamId: string.IsNullOrWhiteSpace(w.TeamId) ? fallbackTeamId : w.TeamId!,
        Name: string.IsNullOrWhiteSpace(w.Name) ? (w.Id ?? "") : w.Name!,
        PlanId: w.PlanId,
        State: w.State ?? "unknown",
        Stage: w.Stage,
        DeviceId: w.DeviceId,
        SandboxId: w.SandboxId,
        PreviewSlug: w.PreviewSlug,
        PreviewOriginTemplate: w.PreviewOriginTemplate,
        CreatedByAccountId: w.CreatedByAccountId,
        EffectiveAccessLevel: string.IsNullOrWhiteSpace(w.EffectiveAccessLevel) ? "viewer" : w.EffectiveAccessLevel!,
        Online: w.Online,
        CreatedAt: w.CreatedAt,
        UpdatedAt: w.UpdatedAt);

    private static TeamConnectTicket ToTicket(TeamConnectTicketWireResponse w, string fallbackTeamId, string fallbackMachineId) => new(
        MachineId: string.IsNullOrWhiteSpace(w.MachineId) ? fallbackMachineId : w.MachineId!,
        HostDeviceId: w.HostDeviceId!,
        HostPublicKey: w.HostPublicKey!,
        HostAccessTicket: w.HostAccessTicket!,
        InferenceTicket: string.IsNullOrWhiteSpace(w.InferenceTicket) ? null : w.InferenceTicket,
        TeamId: string.IsNullOrWhiteSpace(w.TeamId) ? fallbackTeamId : w.TeamId!,
        AuthVersion: w.AuthVersion,
        AccessLevel: string.IsNullOrWhiteSpace(w.AccessLevel) ? "viewer" : w.AccessLevel!,
        Permissions: w.Permissions is { Count: > 0 } ? [.. w.Permissions] : [],
        EnforcedPolicyHash: w.EnforcedPolicyHash,
        ExpiresAt: ParseTimestamp(w.ExpiresAt) ?? DateTimeOffset.UtcNow.AddMinutes(15));

    private static string? ExtractJsonText(JsonElement? element)
    {
        if (element is not { } el) return null;
        return el.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            JsonValueKind.String => string.IsNullOrWhiteSpace(el.GetString()) ? null : el.GetString(),
            _ => el.GetRawText(),
        };
    }

    private static DateTimeOffset? ParseTimestamp(JsonElement? element)
    {
        if (element is not { } el) return null;
        if (el.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(el.GetString(), out var parsed))
        {
            return parsed;
        }
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var numeric))
        {
            // Distinguish unix seconds vs milliseconds
            return numeric > 10_000_000_000L
                ? DateTimeOffset.FromUnixTimeMilliseconds(numeric)
                : DateTimeOffset.FromUnixTimeSeconds(numeric);
        }
        return null;
    }

    public void Dispose()
    {
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }
}

internal sealed class TeamSummaryWire
{
    public string? Id { get; set; }
    public string? Slug { get; set; }
    public string? Name { get; set; }
    public string? AvatarUrl { get; set; }
    public string? Timezone { get; set; }
    public long AuthVersion { get; set; }
    public string? RoleId { get; set; }
    public string? RoleKey { get; set; }
    public string? RoleName { get; set; }
    public string? MemberStatus { get; set; }
    public string? PlanId { get; set; }
    public string? SubscriptionStatus { get; set; }
    public int SeatLimit { get; set; }
}

internal sealed class TeamsListWireResponse
{
    public List<TeamSummaryWire>? Teams { get; set; }
}

internal sealed class TeamProviderSummaryWire
{
    public string? Id { get; set; }
    public string? Kind { get; set; }
    public string? Name { get; set; }
    public bool IsDefault { get; set; }
    public bool Enabled { get; set; }
    public List<string>? AllowedModels { get; set; }
    public List<string>? BlockedModels { get; set; }
    public string? FallbackModel { get; set; }
    public bool EnforceForTeam { get; set; }
}

internal sealed class TeamBootstrapWireResponse
{
    public string? Id { get; set; }
    public string? TeamId { get; set; }
    public string? Slug { get; set; }
    public string? Name { get; set; }
    public string? Timezone { get; set; }
    public long AuthVersion { get; set; }
    public string? MemberStatus { get; set; }
    public string? RoleId { get; set; }
    public string? RoleKey { get; set; }
    public string? RoleName { get; set; }
    public string? PlanId { get; set; }
    public string? SubscriptionPlanId { get; set; }
    public string? SubscriptionStatus { get; set; }
    public bool SubscriptionUsable { get; set; }
    public int SeatLimit { get; set; }
    public List<string>? EffectivePermissions { get; set; }
    public List<TeamProviderSummaryWire>? Providers { get; set; }
    public long ConfigVersion { get; set; }
    public JsonElement? TeamConfigJson { get; set; }
    public JsonElement? EnforcedPolicyJson { get; set; }
}

internal sealed class TeamCloudMachineWire
{
    public string? Id { get; set; }
    public string? TeamId { get; set; }
    public string? Name { get; set; }
    public string? PlanId { get; set; }
    public string? State { get; set; }
    public string? Stage { get; set; }
    public string? DeviceId { get; set; }
    public string? SandboxId { get; set; }
    public string? PreviewSlug { get; set; }
    public string? PreviewOriginTemplate { get; set; }
    public string? CreatedByAccountId { get; set; }
    public string? EffectiveAccessLevel { get; set; }
    public bool Online { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
}

internal sealed class TeamCloudMachinesWireResponse
{
    public List<TeamCloudMachineWire>? Machines { get; set; }
}

internal sealed class TeamConnectTicketWireRequest
{
    public string ClientPublicKey { get; set; } = "";
}

internal sealed class TeamConnectTicketWireResponse
{
    public string? MachineId { get; set; }
    public string? HostDeviceId { get; set; }
    public string? HostPublicKey { get; set; }
    public string? HostAccessTicket { get; set; }
    public string? InferenceTicket { get; set; }
    public string? TeamId { get; set; }
    public long AuthVersion { get; set; }
    public string? AccessLevel { get; set; }
    public List<string>? Permissions { get; set; }
    public string? EnforcedPolicyHash { get; set; }
    public JsonElement? ExpiresAt { get; set; }
}

internal sealed class TeamApiErrorWireResponse
{
    public string? Error { get; set; }
    public string? Code { get; set; }
    public string? Message { get; set; }
    public string? Detail { get; set; }
}

[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(TeamsListWireResponse))]
[JsonSerializable(typeof(TeamSummaryWire))]
[JsonSerializable(typeof(TeamBootstrapWireResponse))]
[JsonSerializable(typeof(TeamProviderSummaryWire))]
[JsonSerializable(typeof(TeamCloudMachinesWireResponse))]
[JsonSerializable(typeof(TeamCloudMachineWire))]
[JsonSerializable(typeof(TeamConnectTicketWireRequest))]
[JsonSerializable(typeof(TeamConnectTicketWireResponse))]
[JsonSerializable(typeof(TeamApiErrorWireResponse))]
internal sealed partial class TeamApiJsonContext : JsonSerializerContext;
