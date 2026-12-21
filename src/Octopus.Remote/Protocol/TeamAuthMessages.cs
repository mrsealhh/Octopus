namespace Octopus.Remote.Protocol;

/// <summary>
/// Post-handshake encrypted-channel authentication request sent by a team member to a team-mode host
/// (<c>design/team/02</c> §5 &amp; <c>design/team/04</c> §2.1).
/// Carries the short-lived ECDSA P-256 <c>HostAccessTicket</c> (<c>oht1.*</c>) bound to the host device id and
/// the client's P-256 public key, plus an optional <c>TeamInferenceTicket</c> (<c>oit1.*</c>) for the host's
/// <c>TeamGatewayLoopbackProxy</c>.
/// </summary>
public sealed class TeamAuthenticateMessage
{
    public string HostAccessTicket { get; set; } = "";
    public string? InferenceTicket { get; set; }
}

/// <summary>Result of <c>team/authenticate</c> or <c>team/refreshTicket</c>.</summary>
public sealed class TeamAuthenticateResultMessage
{
    public string TeamId { get; set; } = "";
    public string AccountId { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string AccessLevel { get; set; } = "";
    public long AuthVersion { get; set; }
    public List<string> Permissions { get; set; } = [];
    public string? EnforcedPolicyHash { get; set; }
    public long ExpiresAtUnix { get; set; }
}

/// <summary>Reference to a team-tracked session/item for <c>team/sessionMeta</c>.</summary>
public sealed class TeamSessionRefMessage
{
    public string ItemId { get; set; } = "";
}

/// <summary>One spectator currently attached to a team session.</summary>
public sealed class TeamSessionSpectatorMessage
{
    public string AccountId { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string AccessLevel { get; set; } = "";
    public bool IsDriver { get; set; }
}

/// <summary>Ownership, visibility, driver lease, and spectator state of a team session (<c>design/team/05</c> §2–3).</summary>
public sealed class TeamSessionMetaMessage
{
    public string ItemId { get; set; } = "";
    public string TeamId { get; set; } = "";
    public string OwnerAccountId { get; set; } = "";
    public string OwnerDisplayName { get; set; } = "";
    public string ActiveDriverAccountId { get; set; } = "";
    public string ActiveDriverDisplayName { get; set; } = "";
    public string Visibility { get; set; } = "team_readonly";
    public long HandoffEpoch { get; set; }
    public string? PendingHandoffRequesterId { get; set; }
    public string? PendingHandoffRequesterName { get; set; }
    public string? PendingHandoffReason { get; set; }
    public List<TeamSessionSpectatorMessage> Spectators { get; set; } = [];
}

/// <summary>Request to update visibility of a team session.</summary>
public sealed class TeamSessionShareUpdateMessage
{
    public string ItemId { get; set; } = "";
    public string Visibility { get; set; } = "team_readonly";
}

/// <summary>Request to take over driving a collaborative team session.</summary>
public sealed class TeamSessionHandoffRequestMessage
{
    public string ItemId { get; set; } = "";
    public string? Reason { get; set; }
    public bool Force { get; set; }
}

/// <summary>Driver/Maintainer response to a pending handoff request.</summary>
public sealed class TeamSessionHandoffRespondMessage
{
    public string ItemId { get; set; } = "";
    public string RequesterAccountId { get; set; } = "";
    public bool Approve { get; set; }
}
