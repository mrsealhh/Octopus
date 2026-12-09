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
