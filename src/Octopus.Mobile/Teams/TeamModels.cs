namespace Octopus.Mobile.Teams;

/// <summary>Origin/hosting kind of a machine belonging to an Octopus Team space.</summary>
public enum MobileTeamMachineKind
{
    Cloud = 0,
    SelfHosted = 1,
}

/// <summary>Team space summary surfaced in mobile team switcher &amp; TeamsPage.</summary>
public sealed record MobileTeamSpace(
    string Id,
    string Name,
    string? Slug,
    string Role,
    string? Plan,
    int MemberCount,
    int MachineCount,
    DateTimeOffset? CreatedAt = null);

/// <summary>Cloud or self-hosted computer shared within a team space.</summary>
public sealed record MobileTeamMachine(
    string Id,
    string TeamId,
    string Name,
    MobileTeamMachineKind Kind,
    string? DeviceId,
    string State,
    bool IsOnline,
    string AccessLevel,
    string? RegionOrOs,
    IReadOnlyList<string> Tags,
    DateTimeOffset? LastSeenAt = null);

/// <summary>Shared agent/terminal session visible inside a team space.</summary>
public sealed record MobileTeamSession(
    string Id,
    string TeamId,
    string HostId,
    string HostDeviceId,
    string SessionId,
    string Title,
    string? ProjectName,
    string? AgentId,
    string Status,
    int PendingApprovalCount,
    DateTimeOffset LastActivityAt);
