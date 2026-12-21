using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Octopus.Remote.Relay;

public sealed record TeamRoleInfo(
    string Id,
    string? TeamId,
    string? SystemKey,
    string Name,
    string? Description,
    IReadOnlyList<string> Permissions,
    bool IsBuiltIn);

public sealed record TeamGroupInfo(
    string Id,
    string Name,
    string? DefaultRoleId,
    IReadOnlyList<string> MemberAccountIds,
    DateTimeOffset CreatedAt);

public sealed record TeamSelfHostedHostInfo(
    string Id,
    string TeamId,
    string DeviceId,
    string Name,
    string? Os,
    string? Arch,
    string? AgentVersion,
    IReadOnlyList<string> Tags,
    string Status,
    string EffectiveAccessLevel,
    bool Online,
    DateTimeOffset? LastSeenAt,
    DateTimeOffset CreatedAt);

public sealed record TeamHostEnrollResultInfo(
    string HostId,
    string TeamId,
    string DeviceId,
    string Name,
    string HostCredential);

public sealed record TeamPresenceInfo(
    string AccountId,
    string DisplayName,
    string Status,
    string? ActiveHostId,
    string? ActiveHostName,
    string? ActiveSessionId,
    string? ActiveAgentId,
    string? ActiveProjectName,
    DateTimeOffset UpdatedAt);

public sealed record TeamSharedSessionInfo(
    string Id,
    string TeamId,
    string HostKind,
    string HostId,
    string HostDeviceId,
    string SessionId,
    string? ProjectName,
    string Title,
    string? AgentId,
    string? Model,
    string OwnerAccountId,
    string ActiveDriverAccountId,
    string Visibility,
    string Status,
    int PendingApprovalCount,
    long HandoffEpoch,
    DateTimeOffset LastActivityAt,
    DateTimeOffset CreatedAt);

public sealed record TeamSessionCommentInfo(
    string Id,
    string SharedSessionId,
    string? ParentCommentId,
    string AnchorKind,
    string? AnchorRef,
    string AuthorAccountId,
    string? AuthorDisplayName,
    string Body,
    IReadOnlyList<string> Mentions,
    string? ResolvedBy,
    DateTimeOffset? ResolvedAt,
    DateTimeOffset CreatedAt);

public sealed record TeamSessionApprovalInfo(
    string Id,
    string TeamId,
    string SharedSessionId,
    string HostDeviceId,
    string SessionId,
    string ToolCallId,
    string ToolName,
    string Summary,
    string RiskLevel,
    string RequestedByAccountId,
    string Status,
    string? DecidedByAccountId,
    string? DecisionNote,
    DateTimeOffset? DecidedAt,
    DateTimeOffset CreatedAt);

public sealed record TeamBudgetRequestInfo(
    string Id,
    string TeamId,
    string AccountId,
    string PeriodKind,
    long RequestedMicros,
    long? ApprovedMicros,
    string Reason,
    string Status,
    DateTimeOffset? ExpiresAt,
    string? ReviewedBy,
    DateTimeOffset? ReviewedAt,
    string? ReviewNote,
    DateTimeOffset CreatedAt);

public sealed record TeamUnifiedActivityInfo(
    string Source,
    string Id,
    DateTimeOffset OccurredAt,
    string? ActorAccountId,
    string? ActorDisplayName,
    string EventType,
    string Severity,
    string Outcome,
    string Summary,
    string? HostDeviceId,
    string? SessionId,
    string? ProjectName,
    string? AgentId,
    string? Model,
    long? CostMicros);

public sealed record TeamShareLinkCreatedInfo(
    string Id,
    string Token,
    string Scope,
    int SnapshotRedactedCount,
    DateTimeOffset ExpiresAt);

public static partial class RelayTeamClient
{
    public static async Task<IReadOnlyList<TeamRoleInfo>> ListRolesAsync(
        RelayEndpoint relay,
        string teamId,
        CancellationToken cancellationToken = default,
        HttpClient? httpClient = null)
    {
        var id = ValidateId(teamId, nameof(teamId));
        var (status, bytes) = await SendAsync(HttpMethod.Get, relay, $"v1/teams/{Uri.EscapeDataString(id)}/roles", null, httpClient, cancellationToken).ConfigureAwait(false);
        ThrowOnFailure(status, bytes, "list team roles");
        var parsed = Parse(bytes, TeamClientExtJsonContext.Default.TeamRolesWireResponse);
        return [.. (parsed?.Roles ?? [])];
    }

    public static async Task<IReadOnlyList<TeamGroupInfo>> ListGroupsAsync(
        RelayEndpoint relay,
        string teamId,
        CancellationToken cancellationToken = default,
        HttpClient? httpClient = null)
    {
        var id = ValidateId(teamId, nameof(teamId));
        var (status, bytes) = await SendAsync(HttpMethod.Get, relay, $"v1/teams/{Uri.EscapeDataString(id)}/groups", null, httpClient, cancellationToken).ConfigureAwait(false);
        ThrowOnFailure(status, bytes, "list team groups");
        var parsed = Parse(bytes, TeamClientExtJsonContext.Default.TeamGroupsWireResponse);
        return [.. (parsed?.Groups ?? [])];
    }

    public static async Task<IReadOnlyList<TeamSelfHostedHostInfo>> ListSelfHostedHostsAsync(
        RelayEndpoint relay,
        string teamId,
        CancellationToken cancellationToken = default,
        HttpClient? httpClient = null)
    {
        var id = ValidateId(teamId, nameof(teamId));
        var (status, bytes) = await SendAsync(HttpMethod.Get, relay, $"v1/teams/{Uri.EscapeDataString(id)}/hosts", null, httpClient, cancellationToken).ConfigureAwait(false);
        ThrowOnFailure(status, bytes, "list self-hosted team hosts");
        var parsed = Parse(bytes, TeamClientExtJsonContext.Default.TeamHostsWireResponse);
        return [.. (parsed?.Hosts ?? [])];
    }

    public static async Task<TeamHostEnrollResultInfo> EnrollSelfHostedHostAsync(
        Uri serverBaseUrl,
        string enrollToken,
        string deviceId,
        string name,
        string publicKey,
        string? os,
        string? arch,
        string? agentVersion,
        IReadOnlyList<string>? tags = null,
        CancellationToken cancellationToken = default,
        HttpClient? httpClient = null)
    {
        var client = httpClient ?? DefaultHttp;
        var payload = new EnrollSelfHostedHostWireRequest(
            enrollToken,
            deviceId,
            name,
            publicKey,
            os,
            arch,
            agentVersion,
            tags?.ToArray());
        var url = new Uri(serverBaseUrl, "v1/teams/hosts/enroll");
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(payload, TeamClientExtJsonContext.Default.EnrollSelfHostedHostWireRequest),
                Encoding.UTF8,
                "application/json"),
        };
        using var resp = await client.SendAsync(req, cancellationToken).ConfigureAwait(false);
        var bytes = await resp.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        ThrowOnFailure(resp.StatusCode, bytes, "enroll self-hosted team host");
        return Parse(bytes, TeamClientExtJsonContext.Default.TeamHostEnrollResultInfo)
            ?? throw new RelayException(RelayFailure.Protocol, "The server returned an invalid host enrollment response.");
    }

    public static async Task<IReadOnlyList<TeamPresenceInfo>> ListPresenceAsync(
        RelayEndpoint relay,
        string teamId,
        CancellationToken cancellationToken = default,
        HttpClient? httpClient = null)
    {
        var id = ValidateId(teamId, nameof(teamId));
        var (status, bytes) = await SendAsync(HttpMethod.Get, relay, $"v1/teams/{Uri.EscapeDataString(id)}/presence", null, httpClient, cancellationToken).ConfigureAwait(false);
        ThrowOnFailure(status, bytes, "list team presence");
        var parsed = Parse(bytes, TeamClientExtJsonContext.Default.TeamPresenceWireResponse);
        return [.. (parsed?.Members ?? [])];
    }

    public static async Task UpdatePresenceAsync(
        RelayEndpoint relay,
        string teamId,
        string status,
        string? activeHostId = null,
        string? activeHostName = null,
        string? activeSessionId = null,
        string? activeAgentId = null,
        string? activeProjectName = null,
        CancellationToken cancellationToken = default,
        HttpClient? httpClient = null)
    {
        var id = ValidateId(teamId, nameof(teamId));
        var body = JsonSerializer.SerializeToUtf8Bytes(
            new UpdateTeamPresenceWireRequest(status, activeHostId, activeHostName, activeSessionId, activeAgentId, activeProjectName),
            TeamClientExtJsonContext.Default.UpdateTeamPresenceWireRequest);
        var (code, bytes) = await SendAsync(HttpMethod.Put, relay, $"v1/teams/{Uri.EscapeDataString(id)}/presence", body, httpClient, cancellationToken).ConfigureAwait(false);
        ThrowOnFailure(code, bytes, "update team presence");
    }

    public static async Task<IReadOnlyList<TeamSharedSessionInfo>> ListSharedSessionsAsync(
        RelayEndpoint relay,
        string teamId,
        string? statusFilter = null,
        CancellationToken cancellationToken = default,
        HttpClient? httpClient = null)
    {
        var id = ValidateId(teamId, nameof(teamId));
        var path = string.IsNullOrWhiteSpace(statusFilter)
            ? $"v1/teams/{Uri.EscapeDataString(id)}/sessions"
            : $"v1/teams/{Uri.EscapeDataString(id)}/sessions?status={Uri.EscapeDataString(statusFilter)}";
        var (status, bytes) = await SendAsync(HttpMethod.Get, relay, path, null, httpClient, cancellationToken).ConfigureAwait(false);
        ThrowOnFailure(status, bytes, "list shared sessions");
        var parsed = Parse(bytes, TeamClientExtJsonContext.Default.TeamSharedSessionsWireResponse);
        return [.. (parsed?.Sessions ?? [])];
    }

    public static async Task<TeamSharedSessionInfo> UpsertSharedSessionAsync(
        RelayEndpoint relay,
        string teamId,
        string hostKind,
        string hostId,
        string hostDeviceId,
        string sessionId,
        string title,
        string? projectName = null,
        string? agentId = null,
        string? model = null,
        string visibility = "team_readonly",
        CancellationToken cancellationToken = default,
        HttpClient? httpClient = null)
    {
        var id = ValidateId(teamId, nameof(teamId));
        var body = JsonSerializer.SerializeToUtf8Bytes(
            new UpsertSharedSessionWireRequest(hostKind, hostId, hostDeviceId, sessionId, projectName, title, agentId, model, visibility),
            TeamClientExtJsonContext.Default.UpsertSharedSessionWireRequest);
        var (status, bytes) = await SendAsync(HttpMethod.Post, relay, $"v1/teams/{Uri.EscapeDataString(id)}/sessions", body, httpClient, cancellationToken).ConfigureAwait(false);
        ThrowOnFailure(status, bytes, "share session");
        return Parse(bytes, TeamClientExtJsonContext.Default.TeamSharedSessionInfo)
            ?? throw new RelayException(RelayFailure.Protocol, "Invalid shared session response.");
    }

    public static async Task<TeamShareLinkCreatedInfo> CreateShareLinkAsync(
        RelayEndpoint relay,
        string teamId,
        string sharedSessionId,
        string scope,
        string? passcode = null,
        string? snapshotBlobJson = null,
        int expiresInHours = 168,
        CancellationToken cancellationToken = default,
        HttpClient? httpClient = null)
    {
        var id = ValidateId(teamId, nameof(teamId));
        var sid = ValidateId(sharedSessionId, nameof(sharedSessionId));
        var body = JsonSerializer.SerializeToUtf8Bytes(
            new CreateShareLinkWireRequest(scope, passcode, snapshotBlobJson, expiresInHours),
            TeamClientExtJsonContext.Default.CreateShareLinkWireRequest);
        var (status, bytes) = await SendAsync(HttpMethod.Post, relay, $"v1/teams/{Uri.EscapeDataString(id)}/sessions/{Uri.EscapeDataString(sid)}/share-links", body, httpClient, cancellationToken).ConfigureAwait(false);
        ThrowOnFailure(status, bytes, "create share link");
        return Parse(bytes, TeamClientExtJsonContext.Default.TeamShareLinkCreatedInfo)
            ?? throw new RelayException(RelayFailure.Protocol, "Invalid share link response.");
    }

    public static async Task<IReadOnlyList<TeamSessionCommentInfo>> ListCommentsAsync(
        RelayEndpoint relay,
        string teamId,
        string sharedSessionId,
        CancellationToken cancellationToken = default,
        HttpClient? httpClient = null)
    {
        var id = ValidateId(teamId, nameof(teamId));
        var sid = ValidateId(sharedSessionId, nameof(sharedSessionId));
        var (status, bytes) = await SendAsync(HttpMethod.Get, relay, $"v1/teams/{Uri.EscapeDataString(id)}/sessions/{Uri.EscapeDataString(sid)}/comments", null, httpClient, cancellationToken).ConfigureAwait(false);
        ThrowOnFailure(status, bytes, "list session comments");
        var parsed = Parse(bytes, TeamClientExtJsonContext.Default.TeamCommentsWireResponse);
        return [.. (parsed?.Comments ?? [])];
    }

    public static async Task<TeamSessionCommentInfo> CreateCommentAsync(
        RelayEndpoint relay,
        string teamId,
        string sharedSessionId,
        string commentBody,
        string anchorKind = "session",
        string? anchorRef = null,
        CancellationToken cancellationToken = default,
        HttpClient? httpClient = null)
    {
        var id = ValidateId(teamId, nameof(teamId));
        var sid = ValidateId(sharedSessionId, nameof(sharedSessionId));
        var payload = JsonSerializer.SerializeToUtf8Bytes(
            new CreateCommentWireRequest(anchorKind, anchorRef, commentBody),
            TeamClientExtJsonContext.Default.CreateCommentWireRequest);
        var (status, bytes) = await SendAsync(HttpMethod.Post, relay, $"v1/teams/{Uri.EscapeDataString(id)}/sessions/{Uri.EscapeDataString(sid)}/comments", payload, httpClient, cancellationToken).ConfigureAwait(false);
        ThrowOnFailure(status, bytes, "create session comment");
        return Parse(bytes, TeamClientExtJsonContext.Default.TeamSessionCommentInfo)
            ?? throw new RelayException(RelayFailure.Protocol, "Invalid comment response.");
    }

    public static async Task<IReadOnlyList<TeamSessionApprovalInfo>> ListApprovalsAsync(
        RelayEndpoint relay,
        string teamId,
        string? statusFilter = "pending",
        CancellationToken cancellationToken = default,
        HttpClient? httpClient = null)
    {
        var id = ValidateId(teamId, nameof(teamId));
        var path = string.IsNullOrWhiteSpace(statusFilter)
            ? $"v1/teams/{Uri.EscapeDataString(id)}/approvals"
            : $"v1/teams/{Uri.EscapeDataString(id)}/approvals?status={Uri.EscapeDataString(statusFilter)}";
        var (status, bytes) = await SendAsync(HttpMethod.Get, relay, path, null, httpClient, cancellationToken).ConfigureAwait(false);
        ThrowOnFailure(status, bytes, "list team approvals");
        var parsed = Parse(bytes, TeamClientExtJsonContext.Default.TeamApprovalsWireResponse);
        return [.. (parsed?.Approvals ?? [])];
    }

    public static async Task<TeamSessionApprovalInfo> ResolveApprovalAsync(
        RelayEndpoint relay,
        string teamId,
        string approvalId,
        bool approve,
        string? note = null,
        CancellationToken cancellationToken = default,
        HttpClient? httpClient = null)
    {
        var id = ValidateId(teamId, nameof(teamId));
        var aid = ValidateId(approvalId, nameof(approvalId));
        var payload = JsonSerializer.SerializeToUtf8Bytes(
            new ResolveApprovalWireRequest(approve, note),
            TeamClientExtJsonContext.Default.ResolveApprovalWireRequest);
        var (status, bytes) = await SendAsync(HttpMethod.Post, relay, $"v1/teams/{Uri.EscapeDataString(id)}/approvals/{Uri.EscapeDataString(aid)}/resolve", payload, httpClient, cancellationToken).ConfigureAwait(false);
        ThrowOnFailure(status, bytes, "resolve team approval");
        return Parse(bytes, TeamClientExtJsonContext.Default.TeamSessionApprovalInfo)
            ?? throw new RelayException(RelayFailure.Protocol, "Invalid approval resolution response.");
    }

    public static async Task<IReadOnlyList<TeamBudgetRequestInfo>> ListBudgetRequestsAsync(
        RelayEndpoint relay,
        string teamId,
        string? statusFilter = null,
        CancellationToken cancellationToken = default,
        HttpClient? httpClient = null)
    {
        var id = ValidateId(teamId, nameof(teamId));
        var path = string.IsNullOrWhiteSpace(statusFilter)
            ? $"v1/teams/{Uri.EscapeDataString(id)}/budget-requests"
            : $"v1/teams/{Uri.EscapeDataString(id)}/budget-requests?status={Uri.EscapeDataString(statusFilter)}";
        var (status, bytes) = await SendAsync(HttpMethod.Get, relay, path, null, httpClient, cancellationToken).ConfigureAwait(false);
        ThrowOnFailure(status, bytes, "list budget requests");
        var parsed = Parse(bytes, TeamClientExtJsonContext.Default.TeamBudgetRequestsWireResponse);
        return [.. (parsed?.Requests ?? [])];
    }

    public static async Task<TeamBudgetRequestInfo> SubmitBudgetRequestAsync(
        RelayEndpoint relay,
        string teamId,
        string periodKind,
        long requestedMicros,
        string reason,
        CancellationToken cancellationToken = default,
        HttpClient? httpClient = null)
    {
        var id = ValidateId(teamId, nameof(teamId));
        var payload = JsonSerializer.SerializeToUtf8Bytes(
            new SubmitBudgetRequestWireRequest(periodKind, requestedMicros, reason),
            TeamClientExtJsonContext.Default.SubmitBudgetRequestWireRequest);
        var (status, bytes) = await SendAsync(HttpMethod.Post, relay, $"v1/teams/{Uri.EscapeDataString(id)}/budget-requests", payload, httpClient, cancellationToken).ConfigureAwait(false);
        ThrowOnFailure(status, bytes, "submit budget request");
        return Parse(bytes, TeamClientExtJsonContext.Default.TeamBudgetRequestInfo)
            ?? throw new RelayException(RelayFailure.Protocol, "Invalid budget request response.");
    }

    public static async Task<TeamBudgetRequestInfo> ReviewBudgetRequestAsync(
        RelayEndpoint relay,
        string teamId,
        string requestId,
        bool approve,
        long? approvedMicros = null,
        string? note = null,
        CancellationToken cancellationToken = default,
        HttpClient? httpClient = null)
    {
        var id = ValidateId(teamId, nameof(teamId));
        var rid = ValidateId(requestId, nameof(requestId));
        var payload = JsonSerializer.SerializeToUtf8Bytes(
            new ReviewBudgetRequestWireRequest(approve, approvedMicros, note),
            TeamClientExtJsonContext.Default.ReviewBudgetRequestWireRequest);
        var (status, bytes) = await SendAsync(HttpMethod.Post, relay, $"v1/teams/{Uri.EscapeDataString(id)}/budget-requests/{Uri.EscapeDataString(rid)}/review", payload, httpClient, cancellationToken).ConfigureAwait(false);
        ThrowOnFailure(status, bytes, "review budget request");
        return Parse(bytes, TeamClientExtJsonContext.Default.TeamBudgetRequestInfo)
            ?? throw new RelayException(RelayFailure.Protocol, "Invalid budget review response.");
    }

    public static async Task<IReadOnlyList<TeamUnifiedActivityInfo>> ListUnifiedActivityAsync(
        RelayEndpoint relay,
        string teamId,
        string? severity = null,
        string? query = null,
        int limit = 100,
        CancellationToken cancellationToken = default,
        HttpClient? httpClient = null)
    {
        var id = ValidateId(teamId, nameof(teamId));
        var qs = new List<string> { $"limit={Math.Clamp(limit, 1, 500)}" };
        if (!string.IsNullOrWhiteSpace(severity))
        {
            qs.Add($"severity={Uri.EscapeDataString(severity)}");
        }

        if (!string.IsNullOrWhiteSpace(query))
        {
            qs.Add($"q={Uri.EscapeDataString(query)}");
        }

        var path = $"v1/teams/{Uri.EscapeDataString(id)}/activity?{string.Join('&', qs)}";
        var (status, bytes) = await SendAsync(HttpMethod.Get, relay, path, null, httpClient, cancellationToken).ConfigureAwait(false);
        ThrowOnFailure(status, bytes, "list unified team activity");
        var parsed = Parse(bytes, TeamClientExtJsonContext.Default.TeamUnifiedActivityWireResponse);
        return [.. (parsed?.Items ?? [])];
    }

    public static async Task UpsertPushSubscriptionAsync(
        RelayEndpoint relay,
        string deviceId,
        string platform,
        string pushToken,
        bool notifyApprovals = true,
        bool notifyMentions = true,
        bool notifyBudget = true,
        CancellationToken cancellationToken = default,
        HttpClient? httpClient = null)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(
            new UpsertPushSubscriptionWireRequest(deviceId, platform, pushToken, notifyApprovals, notifyMentions, notifyBudget),
            TeamClientExtJsonContext.Default.UpsertPushSubscriptionWireRequest);
        var (status, bytes) = await SendAsync(HttpMethod.Put, relay, "v1/teams/push-subscriptions", payload, httpClient, cancellationToken).ConfigureAwait(false);
        ThrowOnFailure(status, bytes, "register push subscription");
    }
}

internal sealed record TeamRolesWireResponse(List<TeamRoleInfo>? Roles);
internal sealed record TeamGroupsWireResponse(List<TeamGroupInfo>? Groups);
internal sealed record TeamHostsWireResponse(List<TeamSelfHostedHostInfo>? Hosts);
internal sealed record EnrollSelfHostedHostWireRequest(string Token, string DeviceId, string Name, string PublicKey, string? Os, string? Arch, string? AgentVersion, string[]? Tags);
internal sealed record TeamPresenceWireResponse(List<TeamPresenceInfo>? Members);
internal sealed record UpdateTeamPresenceWireRequest(string Status, string? ActiveHostId, string? ActiveHostName, string? ActiveSessionId, string? ActiveAgentId, string? ActiveProjectName);
internal sealed record TeamSharedSessionsWireResponse(List<TeamSharedSessionInfo>? Sessions);
internal sealed record UpsertSharedSessionWireRequest(string HostKind, string HostId, string HostDeviceId, string SessionId, string? ProjectName, string Title, string? AgentId, string? Model, string Visibility);
internal sealed record CreateShareLinkWireRequest(string Scope, string? Passcode, string? SnapshotBlobJson, int ExpiresInHours);
internal sealed record TeamCommentsWireResponse(List<TeamSessionCommentInfo>? Comments);
internal sealed record CreateCommentWireRequest(string AnchorKind, string? AnchorRef, string Body);
internal sealed record TeamApprovalsWireResponse(List<TeamSessionApprovalInfo>? Approvals);
internal sealed record ResolveApprovalWireRequest(bool Approve, string? Note);
internal sealed record TeamBudgetRequestsWireResponse(List<TeamBudgetRequestInfo>? Requests);
internal sealed record SubmitBudgetRequestWireRequest(string PeriodKind, long RequestedMicros, string Reason);
internal sealed record ReviewBudgetRequestWireRequest(bool Approve, long? ApprovedMicros, string? Note);
internal sealed record TeamUnifiedActivityWireResponse(List<TeamUnifiedActivityInfo>? Items);
internal sealed record UpsertPushSubscriptionWireRequest(string DeviceId, string Platform, string PushToken, bool NotifyApprovals, bool NotifyMentions, bool NotifyBudget);

[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip)]
[JsonSerializable(typeof(TeamRolesWireResponse))]
[JsonSerializable(typeof(TeamGroupsWireResponse))]
[JsonSerializable(typeof(TeamHostsWireResponse))]
[JsonSerializable(typeof(EnrollSelfHostedHostWireRequest))]
[JsonSerializable(typeof(TeamHostEnrollResultInfo))]
[JsonSerializable(typeof(TeamPresenceWireResponse))]
[JsonSerializable(typeof(UpdateTeamPresenceWireRequest))]
[JsonSerializable(typeof(TeamSharedSessionsWireResponse))]
[JsonSerializable(typeof(TeamSharedSessionInfo))]
[JsonSerializable(typeof(UpsertSharedSessionWireRequest))]
[JsonSerializable(typeof(CreateShareLinkWireRequest))]
[JsonSerializable(typeof(TeamShareLinkCreatedInfo))]
[JsonSerializable(typeof(TeamCommentsWireResponse))]
[JsonSerializable(typeof(TeamSessionCommentInfo))]
[JsonSerializable(typeof(CreateCommentWireRequest))]
[JsonSerializable(typeof(TeamApprovalsWireResponse))]
[JsonSerializable(typeof(TeamSessionApprovalInfo))]
[JsonSerializable(typeof(ResolveApprovalWireRequest))]
[JsonSerializable(typeof(TeamBudgetRequestsWireResponse))]
[JsonSerializable(typeof(TeamBudgetRequestInfo))]
[JsonSerializable(typeof(SubmitBudgetRequestWireRequest))]
[JsonSerializable(typeof(ReviewBudgetRequestWireRequest))]
[JsonSerializable(typeof(TeamUnifiedActivityWireResponse))]
[JsonSerializable(typeof(UpsertPushSubscriptionWireRequest))]
internal sealed partial class TeamClientExtJsonContext : JsonSerializerContext;
