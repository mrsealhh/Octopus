using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;

namespace Octopus.Remote.Host;

/// <summary>Verified team member identity and effective authorization bound to a single <see cref="HostConnection"/>.</summary>
public sealed record TeamConnectionPrincipal(
    string TeamId,
    string AccountId,
    string DisplayName,
    string AccessLevel,
    long AuthVersion,
    IReadOnlySet<string> Permissions,
    string? EnforcedPolicyHash,
    DateTimeOffset IssuedAt,
    DateTimeOffset ExpiresAt)
{
    public int AccessRank => AccessLevel.ToLowerInvariant() switch
    {
        "maintainer" => 3,
        "operator" => 2,
        "viewer" => 1,
        _ => 0,
    };

    public bool HasLevel(int minRank) => AccessRank >= minRank;

    public bool HasPermission(string permission) => Permissions.Contains(permission);

    public bool HasAnyPermission(string p1, string p2) => Permissions.Contains(p1) || Permissions.Contains(p2);

    public bool HasAnyPermission(string p1, string p2, string p3) =>
        Permissions.Contains(p1) || Permissions.Contains(p2) || Permissions.Contains(p3);

    public bool IsExpired(DateTimeOffset now, TimeSpan? clockSkew = null) =>
        ExpiresAt + (clockSkew ?? TimeSpan.FromSeconds(30)) <= now;
}

public sealed record HostTeamAuthResult(bool Ok, string? Error, TeamConnectionPrincipal? Principal = null);

/// <summary>
/// Verifies ECDSA P-256 <c>HostAccessTicket</c> (<c>oht1.*</c>) tokens issued by <c>Octopus-Server</c>
/// (<c>design/team/02</c> §5 &amp; <c>design/team/04</c> §2.1). Supports static key injection for tests and
/// live HTTPS fetching/caching of <c>GET /v1/teams/signing-keys</c> with automatic refresh on unknown <c>kid</c>.
/// </summary>
public sealed class HostTeamAuthenticator : IDisposable
{
    public const string HostTicketPrefix = "oht1.";
    private static readonly TimeSpan DefaultClockSkew = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan KeysCacheTtl = TimeSpan.FromMinutes(5);

    private readonly string _localHostDeviceId;
    private readonly string? _expectedTeamId;
    private readonly Uri? _signingKeysUrl;
    private readonly TimeProvider _clock;
    private readonly HttpClient? _http;
    private readonly bool _ownsHttp;
    private readonly SemaphoreSlim _fetchGate = new(1, 1);
    private readonly ConcurrentDictionary<string, byte[]> _publicKeysSpki = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _revokedAccountAtUnix = new(StringComparer.Ordinal);
    private long _minAuthVersion;
    private DateTimeOffset _lastKeysFetchAt = DateTimeOffset.MinValue;

    public HostTeamAuthenticator(
        string localHostDeviceId,
        string? expectedTeamId = null,
        Uri? signingKeysUrl = null,
        TimeProvider? clock = null,
        HttpClient? httpClient = null)
    {
        if (string.IsNullOrWhiteSpace(localHostDeviceId))
        {
            throw new ArgumentException("Host device id is required.", nameof(localHostDeviceId));
        }

        _localHostDeviceId = localHostDeviceId.Trim();
        _expectedTeamId = string.IsNullOrWhiteSpace(expectedTeamId) ? null : expectedTeamId.Trim();
        _signingKeysUrl = signingKeysUrl;
        _clock = clock ?? TimeProvider.System;
        if (httpClient is not null)
        {
            _http = httpClient;
            _ownsHttp = false;
        }
        else if (_signingKeysUrl is not null)
        {
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            _ownsHttp = true;
        }
    }

    public string LocalHostDeviceId => _localHostDeviceId;
    public string? ExpectedTeamId => _expectedTeamId;

    /// <summary>Registers a trusted ECDSA P-256 public key (SPKI base64) for <paramref name="kid"/>.</summary>
    public void RegisterPublicKey(string kid, string publicKeySpkiBase64)
    {
        if (string.IsNullOrWhiteSpace(kid) || string.IsNullOrWhiteSpace(publicKeySpkiBase64)) return;
        _publicKeysSpki[kid.Trim()] = Convert.FromBase64String(publicKeySpkiBase64.Trim());
    }

    /// <summary>Records an immediate revocation timestamp for <paramref name="accountId"/> so older tickets cannot reconnect.</summary>
    public void MarkAccountRevoked(string teamId, string accountId)
    {
        var key = $"{teamId}:{accountId}";
        var nowSec = _clock.GetUtcNow().ToUnixTimeSeconds();
        _revokedAccountAtUnix.AddOrUpdate(key, nowSec, (_, prev) => Math.Max(prev, nowSec));
    }

    /// <summary>Raises the minimum accepted <c>authVersion</c> floor for this team host.</summary>
    public void AdvanceMinAuthVersion(long authVersion)
    {
        while (true)
        {
            var cur = Interlocked.Read(ref _minAuthVersion);
            if (authVersion <= cur) return;
            if (Interlocked.CompareExchange(ref _minAuthVersion, authVersion, cur) == cur) return;
        }
    }

    /// <summary>Verifies <paramref name="ticket"/> against this host's device id and the E2E peer's P-256 public key.</summary>
    public async Task<HostTeamAuthResult> VerifyAsync(
        string? ticket,
        DevicePublicKey peerPublicKey,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ticket) || ticket.Length > 16384 || !ticket.StartsWith(HostTicketPrefix, StringComparison.Ordinal))
        {
            return new HostTeamAuthResult(false, "invalid_ticket_format");
        }

        var dot = ticket.IndexOf('.', HostTicketPrefix.Length);
        if (dot <= HostTicketPrefix.Length || dot >= ticket.Length - 1)
        {
            return new HostTeamAuthResult(false, "invalid_ticket_format");
        }

        var payloadB64 = ticket[HostTicketPrefix.Length..dot];
        var sigB64 = ticket[(dot + 1)..];
        byte[] jsonBytes;
        byte[] sigBytes;
        try
        {
            jsonBytes = Base64Url.DecodeFromChars(payloadB64);
            sigBytes = Base64Url.DecodeFromChars(sigB64);
        }
        catch (FormatException)
        {
            return new HostTeamAuthResult(false, "invalid_ticket_encoding");
        }

        if (sigBytes.Length != 64)
        {
            return new HostTeamAuthResult(false, "invalid_ticket_signature");
        }

        HostTicketWirePayload? decoded;
        try
        {
            decoded = JsonSerializer.Deserialize(jsonBytes, HostTeamAuthJsonContext.Default.HostTicketWirePayload);
        }
        catch (JsonException)
        {
            return new HostTeamAuthResult(false, "invalid_ticket_payload");
        }

        if (decoded is null || string.IsNullOrWhiteSpace(decoded.Kid) || string.IsNullOrWhiteSpace(decoded.TeamId) || string.IsNullOrWhiteSpace(decoded.AccountId))
        {
            return new HostTeamAuthResult(false, "invalid_ticket_payload");
        }

        if (!_publicKeysSpki.TryGetValue(decoded.Kid, out var spki))
        {
            await RefreshSigningKeysAsync(force: true, cancellationToken).ConfigureAwait(false);
            if (!_publicKeysSpki.TryGetValue(decoded.Kid, out spki))
            {
                return new HostTeamAuthResult(false, "unknown_signing_key");
            }
        }

        var signingInput = Encoding.ASCII.GetBytes(HostTicketPrefix + payloadB64);
        bool signatureValid;
        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(spki, out _);
            signatureValid = ecdsa.VerifyData(signingInput, sigBytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (CryptographicException)
        {
            signatureValid = false;
        }

        if (!signatureValid)
        {
            return new HostTeamAuthResult(false, "invalid_ticket_signature");
        }

        var now = _clock.GetUtcNow();
        var nowSec = now.ToUnixTimeSeconds();
        var skew = (long)DefaultClockSkew.TotalSeconds;
        if (decoded.Exp + skew <= nowSec || decoded.Iat - skew > nowSec)
        {
            return new HostTeamAuthResult(false, "ticket_expired");
        }

        if (!string.Equals(decoded.Aud, _localHostDeviceId, StringComparison.Ordinal))
        {
            return new HostTeamAuthResult(false, "ticket_audience_mismatch");
        }

        // Verify proof-of-possession binding (cnf) against the authenticated E2E peer public key (raw Base64 or DeviceId)
        var peerKeyBase64 = Convert.ToBase64String(peerPublicKey.Bytes);
        if (!string.Equals(decoded.Cnf, peerKeyBase64, StringComparison.Ordinal)
            && !string.Equals(decoded.Cnf, peerPublicKey.DeviceId, StringComparison.Ordinal))
        {
            return new HostTeamAuthResult(false, "ticket_cnf_mismatch");
        }

        if (_expectedTeamId is not null && !string.Equals(decoded.TeamId, _expectedTeamId, StringComparison.Ordinal))
        {
            return new HostTeamAuthResult(false, "ticket_team_mismatch");
        }

        if (decoded.AuthVersion < Interlocked.Read(ref _minAuthVersion))
        {
            return new HostTeamAuthResult(false, "ticket_auth_version_stale");
        }

        var revokeKey = $"{decoded.TeamId}:{decoded.AccountId}";
        if (_revokedAccountAtUnix.TryGetValue(revokeKey, out var revokedAt) && decoded.Iat <= revokedAt)
        {
            return new HostTeamAuthResult(false, "member_revoked");
        }

        var perms = new HashSet<string>(decoded.Permissions ?? [], StringComparer.Ordinal);
        var principal = new TeamConnectionPrincipal(
            TeamId: decoded.TeamId,
            AccountId: decoded.AccountId,
            DisplayName: string.IsNullOrWhiteSpace(decoded.DisplayName) ? decoded.AccountId : decoded.DisplayName,
            AccessLevel: string.IsNullOrWhiteSpace(decoded.AccessLevel) ? "viewer" : decoded.AccessLevel.Trim().ToLowerInvariant(),
            AuthVersion: decoded.AuthVersion,
            Permissions: perms,
            EnforcedPolicyHash: decoded.EnforcedPolicyHash,
            IssuedAt: DateTimeOffset.FromUnixTimeSeconds(decoded.Iat),
            ExpiresAt: DateTimeOffset.FromUnixTimeSeconds(decoded.Exp));

        return new HostTeamAuthResult(true, null, principal);
    }

    public async Task RefreshSigningKeysAsync(bool force = false, CancellationToken cancellationToken = default)
    {
        if (_signingKeysUrl is null || _http is null) return;
        var now = _clock.GetUtcNow();
        if (!force && now - _lastKeysFetchAt < KeysCacheTtl) return;

        await _fetchGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            now = _clock.GetUtcNow();
            if (!force && now - _lastKeysFetchAt < KeysCacheTtl) return;

            using var resp = await _http.GetAsync(_signingKeysUrl, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return;
            var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var payload = JsonSerializer.Deserialize(json, HostTeamAuthJsonContext.Default.TeamSigningKeysWireResponse);
            if (payload?.Keys is { Count: > 0 })
            {
                foreach (var k in payload.Keys)
                {
                    if (!string.IsNullOrWhiteSpace(k.Kid) && !string.IsNullOrWhiteSpace(k.PublicKeySpkiBase64))
                    {
                        _publicKeysSpki[k.Kid.Trim()] = Convert.FromBase64String(k.PublicKeySpkiBase64.Trim());
                    }
                }
                _lastKeysFetchAt = _clock.GetUtcNow();
            }
        }
        catch
        {
            // Keep previously cached signing keys on transient network error
        }
        finally
        {
            _fetchGate.Release();
        }
    }

    public void Dispose()
    {
        if (_ownsHttp) _http?.Dispose();
        _fetchGate.Dispose();
    }
}

/// <summary>
/// Full RPC &amp; data-frame ACL enforcement for team-mode <see cref="HostConnection"/> (<c>design/team/02</c> §2 &amp; <c>design/team/04</c> §2.2).
/// Default-deny for unrecognized RPCs; DLP-gated exports (<c>workspace/export</c>, <c>repo/bundleRead</c>) require explicit <c>data.export</c>.
/// All permission strings strictly match canonical <c>Octopus.Server.Teams.TeamPermissions</c>.
/// </summary>
public static class HostRpcAccessPolicy
{
    public const int LevelViewer = 1;
    public const int LevelOperator = 2;
    public const int LevelMaintainer = 3;

    private static readonly HashSet<string> ReadOnlyGitMethods = new(StringComparer.Ordinal)
    {
        "FindRepositoryRootAsync",
        "GetStatusAsync",
        "GetLogAsync",
        "GetLogPageAsync",
        "GetBranchGraphAsync",
        "GetFileDiffAsync",
        "GetGitDirectoriesAsync",
        "GetLastCommitMessageAsync",
        "GetBranchesAsync",
        "IsValidBranchNameAsync",
        "GetStashCountAsync",
        "GetCommitFilesAsync",
        "GetCommitFileDiffAsync",
        "GetWorktreesAsync",
        "ReadObjectTextAsync",
    };

    public static bool CanSendTerminalInput(TeamConnectionPrincipal? principal) =>
        principal is not null
        && principal.HasLevel(LevelOperator)
        && principal.HasPermission("cloud.machine.shell");

    /// <summary>
    /// Enforces session-ownership-aware approval rules (<c>design/team/02</c> §6 &amp; <c>design/team/05</c> §2.3):
    /// owner/driver needs <c>session.approve_own</c> (or <c>session.approve_team</c>);
    /// cross-member approvers MUST hold <c>session.approve_team</c>.
    /// </summary>
    public static (bool Allowed, string? Reason, bool IsTeamApproval) CheckSessionApproval(
        TeamConnectionPrincipal? principal,
        string? sessionOwnerAccountId,
        string? activeDriverAccountId)
    {
        if (principal is null)
        {
            return (false, "team_auth_required", false);
        }

        if (!principal.HasLevel(LevelOperator))
        {
            return (false, "access_level_denied", false);
        }

        var isOwn = string.IsNullOrWhiteSpace(sessionOwnerAccountId)
            || string.Equals(principal.AccountId, sessionOwnerAccountId, StringComparison.Ordinal)
            || string.Equals(principal.AccountId, activeDriverAccountId, StringComparison.Ordinal);

        if (isOwn)
        {
            return principal.HasAnyPermission("session.approve_own", "session.approve_team")
                ? (true, null, false)
                : (false, "session_approve_own_denied", false);
        }

        return principal.HasPermission("session.approve_team")
            ? (true, null, true)
            : (false, "session_approve_team_denied", false);
    }

    /// <summary>
    /// Enforces Single-Driver Lease (<c>design/team/05</c> §1 &amp; §3): only the current driver of a tracked team session
    /// may send prompts or cancel turns; spectators are read-only until they complete a handoff.
    /// </summary>
    public static (bool Allowed, string? Reason) CheckSessionDriverWrite(
        TeamConnectionPrincipal? principal,
        string? activeDriverAccountId,
        string? visibility)
    {
        if (principal is null)
        {
            return (false, "team_auth_required");
        }

        if (!principal.HasLevel(LevelOperator) || !principal.HasPermission("session.interact"))
        {
            return (false, "session_interact_denied");
        }

        if (string.IsNullOrWhiteSpace(activeDriverAccountId))
        {
            return (true, null);
        }

        if (string.Equals(principal.AccountId, activeDriverAccountId, StringComparison.Ordinal))
        {
            return (true, null);
        }

        return (false, string.Equals(visibility, "team_readonly", StringComparison.Ordinal)
            ? "session_readonly_spectator"
            : "session_driver_lease_required");
    }

    public static (bool Allowed, string? Reason) CheckGitCall(TeamConnectionPrincipal? principal, string? gitMethod)
    {
        if (principal is null)
        {
            return (false, "team_auth_required");
        }

        if (!string.IsNullOrWhiteSpace(gitMethod) && ReadOnlyGitMethods.Contains(gitMethod.Trim()))
        {
            return principal.HasLevel(LevelViewer) && principal.HasPermission("cloud.machine.files_read")
                ? (true, null)
                : (false, "file_read_denied");
        }

        return principal.HasLevel(LevelOperator) && principal.HasPermission("cloud.machine.files_write")
            ? (true, null)
            : (false, "file_write_denied");
    }

    public static (bool Allowed, string? Reason) CheckRpc(TeamConnectionPrincipal? principal, string method)
    {
        if (method is RemoteProtocol.Hello or RemoteMethods.TeamAuthenticate or RemoteMethods.TeamRefreshTicket)
        {
            return (true, null);
        }

        if (principal is null)
        {
            return (false, "team_auth_required");
        }

        return method switch
        {
            // Read-only / Viewer methods
            RemoteMethods.HostInfo
                or RemoteMethods.ProjectList
                or RemoteMethods.ProjectIcon
                or RemoteMethods.ItemList
                or RemoteMethods.WorkspaceOptions
                or RemoteMethods.WorkspaceStatus
                or RemoteMethods.AgentCatalog
                or RemoteMethods.SessionAttach
                or RemoteMethods.SessionDetach
                or RemoteMethods.SessionRelease
                or RemoteMethods.AcpAttach
                or RemoteMethods.AcpDetach
                or RemoteMethods.AcpHistory
                or RemoteMethods.AcpMentionTargets
                or RemoteMethods.AcpPendingApprovals
                or RemoteMethods.GitCall
                or RemoteMethods.BotList
                or RemoteMethods.BotAvatar
                or RemoteMethods.BotDefaultModels
                or RemoteMethods.BotChannelProviders
                or RemoteMethods.BotChannelDetailGet
                or RemoteMethods.BotGroupCandidates
                or RemoteMethods.BotGroupList
                or RemoteMethods.BotGroupRead
                or RemoteMethods.SshHostList
                or RemoteMethods.TunnelList
                or RemoteMethods.SystemMetrics
                or RemoteMethods.UsageSummary
                or RemoteMethods.TransportP2pHandshake
                or RemoteMethods.TeamSessionMeta
                => principal.HasLevel(LevelViewer)
                    ? (true, null)
                    : (false, "access_level_denied"),

            // Read-only filesystem inspection requires Viewer + cloud.machine.files_read
            RemoteMethods.FsResolve
                or RemoteMethods.FsList
                or RemoteMethods.FsExists
                or RemoteMethods.FsRead
                or RemoteMethods.FsReadStream
                or RemoteMethods.FsWatch
                or RemoteMethods.FsUnwatch
                or RemoteMethods.FsBrowse
                or RemoteMethods.LspStart
                or RemoteMethods.LspStop
                => principal.HasLevel(LevelViewer) && principal.HasPermission("cloud.machine.files_read")
                    ? (true, null)
                    : (false, "file_read_denied"),

            // Terminal write / resize / execution
            RemoteMethods.SessionResize
                or RemoteMethods.ProcessRun
                or RemoteMethods.SystemSignalProcess
                => principal.HasLevel(LevelOperator) && principal.HasPermission("cloud.machine.shell")
                    ? (true, null)
                    : (false, "terminal_write_denied"),

            // Session / item lifecycle
            RemoteMethods.ItemCreate or RemoteMethods.SessionRestart
                => principal.HasLevel(LevelOperator) && principal.HasAnyPermission("session.create", "cloud.machine.shell")
                    ? (true, null)
                    : (false, "session_create_denied"),

            RemoteMethods.ItemRename or RemoteMethods.ItemRemove
                => principal.HasLevel(LevelOperator) && principal.HasAnyPermission("session.create", "cloud.machine.shell")
                    ? (true, null)
                    : (false, "session_manage_denied"),

            // Agent conversation interaction
            RemoteMethods.AcpPrompt
                or RemoteMethods.AcpCancel
                or RemoteMethods.AcpSetOption
                or RemoteMethods.AcpSwitchAgent
                or RemoteMethods.AcpQueueAction
                or RemoteMethods.BotChatCreate
                or RemoteMethods.BotChatOpen
                or RemoteMethods.BotChatClose
                or RemoteMethods.BotChatRename
                or RemoteMethods.BotChatDelete
                or RemoteMethods.BotItemCreate
                or RemoteMethods.BotItemUpdate
                or RemoteMethods.BotItemDelete
                or RemoteMethods.BotItemResolve
                or RemoteMethods.BotChatContinueInTerminal
                or RemoteMethods.AcpFork
                or RemoteMethods.AcpSessionList
                or RemoteMethods.AcpSessionLoad
                or RemoteMethods.BotGroupSend
                or RemoteMethods.BotGroupStop
                or RemoteMethods.BotGroupContinueHandoff
                or RemoteMethods.BotGroupThreadCreate
                or RemoteMethods.TeamSessionHandoffRequest
                or RemoteMethods.TeamSessionHandoffRespond
                => principal.HasLevel(LevelOperator) && principal.HasPermission("session.interact")
                    ? (true, null)
                    : (false, "session_interact_denied"),

            RemoteMethods.TeamSessionShareUpdate
                => principal.HasLevel(LevelOperator) && principal.HasPermission("session.share_team")
                    ? (true, null)
                    : (false, "session_share_denied"),

            // Agent / BotGroup tool & permission approval
            RemoteMethods.AcpRespond or RemoteMethods.BotGroupApprovalRespond
                => principal.HasLevel(LevelOperator) && principal.HasAnyPermission("session.approve_own", "session.approve_team")
                    ? (true, null)
                    : (false, "session_approve_denied"),

            // File write & workspace mutations
            RemoteMethods.FsWrite
                or RemoteMethods.FsWriteStream
                or RemoteMethods.FsWriteFinish
                or RemoteMethods.FsCreateFile
                or RemoteMethods.FsCreateDirectory
                or RemoteMethods.FsRename
                or RemoteMethods.FsDelete
                or RemoteMethods.FsUpload
                or RemoteMethods.FsUploadStream
                or RemoteMethods.FsUploadFinish
                or RemoteMethods.FsBrowseCreateDirectory
                or RemoteMethods.WorkspaceCreate
                or RemoteMethods.RepoHaveRefs
                or RemoteMethods.RepoBundleStream
                or RemoteMethods.RepoBundleFinish
                or RemoteMethods.RepoImportBundle
                or RemoteMethods.WorkspaceMarkFetched
                or RemoteMethods.WorkspaceFetchBack
                => principal.HasLevel(LevelOperator) && principal.HasPermission("cloud.machine.files_write")
                    ? (true, null)
                    : (false, "file_write_denied"),

            // DLP-gated code / git bundle export (denied by default unless explicit data.export permission!)
            RemoteMethods.WorkspaceExport or RemoteMethods.RepoBundleRead
                => principal.HasLevel(LevelOperator) && principal.HasPermission("data.export")
                    ? (true, null)
                    : (false, "dlp_export_denied"),

            // LLM proxy tunnel rebind/revoke
            RemoteMethods.LlmProxyRebind or RemoteMethods.LlmProxyRevoke
                => principal.HasLevel(LevelOperator) && principal.HasPermission("provider.use")
                    ? (true, null)
                    : (false, "provider_use_denied"),

            // Maintainer / host administration methods
            RemoteMethods.ProjectCreate
                or RemoteMethods.ProjectSetGroup
                or RemoteMethods.ProjectGroupCreate
                or RemoteMethods.ProjectGroupUpdate
                or RemoteMethods.ProjectGroupDelete
                or RemoteMethods.RepoClone
                or RemoteMethods.WorkspaceRemove
                or RemoteMethods.HostSettingsGet
                or RemoteMethods.HostSettingsUpdate
                or RemoteMethods.HostCleanupRun
                or RemoteMethods.HostConfigUploadStream
                or RemoteMethods.HostConfigUploadFinish
                or RemoteMethods.HostConfigPreviewImport
                or RemoteMethods.HostConfigApply
                or RemoteMethods.SshHostTest
                or RemoteMethods.TunnelCreate
                or RemoteMethods.TunnelStart
                or RemoteMethods.TunnelStop
                or RemoteMethods.TunnelDelete
                or RemoteMethods.BotCreate
                or RemoteMethods.BotImport
                or RemoteMethods.BotUpdate
                or RemoteMethods.BotFileWrite
                or RemoteMethods.BotDelete
                or RemoteMethods.BotConnectorConfigure
                or RemoteMethods.BotConnectorToggle
                or RemoteMethods.BotConnectorRemove
                or RemoteMethods.BotConnectorProbe
                or RemoteMethods.BotChannelVerify
                or RemoteMethods.BotChannelQrStart
                or RemoteMethods.BotChannelQrPoll
                or RemoteMethods.BotChannelCreate
                or RemoteMethods.BotChannelUpdate
                or RemoteMethods.BotChannelReconnect
                or RemoteMethods.BotChannelRemove
                or RemoteMethods.BotChannelPairingDecide
                or RemoteMethods.BotGroupCreate
                or RemoteMethods.BotGroupUpdate
                or RemoteMethods.BotGroupDelete
                => principal.HasLevel(LevelMaintainer)
                    && principal.HasAnyPermission("cloud.machine.lifecycle", "cloud.machine.create", "config.edit")
                    ? (true, null)
                    : (false, "maintainer_permission_denied"),

            // Default-deny for any other method not explicitly allowlisted
            _ => principal.HasLevel(LevelMaintainer)
                && principal.HasAnyPermission("cloud.machine.lifecycle", "cloud.machine.create", "config.edit")
                ? (true, null)
                : (false, "method_not_allowed"),
        };
    }
}

internal sealed class HostTicketWirePayload
{
    public string Kid { get; set; } = "";
    public string Jti { get; set; } = "";
    public string Aud { get; set; } = "";
    public string Cnf { get; set; } = "";
    public string TeamId { get; set; } = "";
    public string AccountId { get; set; } = "";
    public string? DisplayName { get; set; }
    public long AuthVersion { get; set; }
    public string AccessLevel { get; set; } = "viewer";
    public List<string>? Permissions { get; set; }
    public string? EnforcedPolicyHash { get; set; }
    public long Iat { get; set; }
    public long Exp { get; set; }
}

internal sealed class TeamSigningKeyWireItem
{
    public string Kid { get; set; } = "";
    public string Algorithm { get; set; } = "";
    public string PublicKeySpkiBase64 { get; set; } = "";
}

internal sealed class TeamSigningKeysWireResponse
{
    public List<TeamSigningKeyWireItem>? Keys { get; set; }
}

[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(HostTicketWirePayload))]
[JsonSerializable(typeof(TeamSigningKeyWireItem))]
[JsonSerializable(typeof(TeamSigningKeysWireResponse))]
internal sealed partial class HostTeamAuthJsonContext : JsonSerializerContext;
