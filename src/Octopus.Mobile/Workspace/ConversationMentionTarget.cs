using Octopus.App.Common.Mentions;
using Octopus.Core.Agents;
using Octopus.Mobile.Localization;

namespace Octopus.Mobile.Workspace;

/// <summary>Category filter tabs in the mobile composer's <c>@</c> mention picker.</summary>
public enum MentionCategory
{
    All = 0,
    Devices = 1,
    Agents = 2,
    Sessions = 3,
    Files = 4,
    Skills = 5,
}

/// <summary>Additional mention target kinds surfaced by the mobile composer alongside host <see cref="CollabMentionKinds"/>.</summary>
public static class MobileMentionKinds
{
    /// <summary>An agent on another paired host connected to this phone (dispatched directly by mobile when not offered by the current host).</summary>
    public const string RemoteDeviceAgent = "remote-device-agent";

    /// <summary>An existing root GUI agent session on another paired host or project (dispatched directly by mobile).</summary>
    public const string RemoteSession = "remote-session";

    /// <summary>A file inside the active session's workspace (attaches directly to pending attachments, matching desktop).</summary>
    public const string File = "file";

    /// <summary>True when mobile dispatches the task directly over <see cref="IRemoteWorkspace"/> instead of sending it inside <c>AcpPromptMessage.Mentions</c>.</summary>
    public static bool IsDirectDispatch(string? kind) => kind is RemoteDeviceAgent or RemoteSession;

    /// <summary>True when the target travels in <c>AcpPromptMessage.Mentions</c> to the active conversation's host coordinator.</summary>
    public static bool IsHostCollab(string? kind) => CollabMentionKinds.IsCollab(kind);
}

/// <summary>
/// Something a mobile prompt can <c>@</c>-mention: a host peer session (<c>session</c>), a local agent (<c>agent</c>),
/// a host-managed cross-device agent (<c>device-agent</c>), a mobile-connected machine's agent or root GUI session
/// (<c>remote-device-agent</c> / <c>remote-session</c>), a workspace file (<c>file</c>), or a skill (<c>skill</c>).
/// </summary>
public sealed record ConversationMentionTarget(
    string Kind,
    string TargetId,
    string Name,
    string? Detail,
    string? AgentId,
    string? Subtitle,
    string? HostId = null,
    string? HostName = null,
    bool HostIsCloud = false,
    RemoteProject? TargetProject = null,
    RemoteSession? TargetSession = null,
    ConversationSlashCommand? SkillCommand = null,
    string? FileRemotePath = null,
    IReadOnlyList<string>? Aliases = null)
{
    public bool IsSession => Kind is CollabMentionKinds.Session or MobileMentionKinds.RemoteSession;
    public bool IsHostSession => Kind == CollabMentionKinds.Session;
    public bool IsRemoteSession => Kind == MobileMentionKinds.RemoteSession;
    public bool IsAgent => Kind == CollabMentionKinds.Agent;
    public bool IsDeviceAgent => Kind is CollabMentionKinds.DeviceAgent or MobileMentionKinds.RemoteDeviceAgent;
    public bool IsHostDeviceAgent => Kind == CollabMentionKinds.DeviceAgent;
    public bool IsRemoteDeviceAgent => Kind == MobileMentionKinds.RemoteDeviceAgent;
    public bool IsDirectDispatch => MobileMentionKinds.IsDirectDispatch(Kind);
    public bool IsFile => Kind == MobileMentionKinds.File;
    public bool IsSkill => Kind == MentionText.SkillKind;
    public bool HasAgentIcon => !string.IsNullOrWhiteSpace(AgentId);
    public bool HasSubtitle => !string.IsNullOrWhiteSpace(Subtitle);
    public bool ShowCloudIcon => IsDeviceAgent && HostIsCloud && !HasAgentIcon;
    public bool ShowMonitorIcon => IsDeviceAgent && !HostIsCloud && !HasAgentIcon;
    public bool ShowDeviceIndicator => IsDeviceAgent || IsRemoteSession;

    public MentionCategory Category => Kind switch
    {
        CollabMentionKinds.DeviceAgent or MobileMentionKinds.RemoteDeviceAgent => MentionCategory.Devices,
        CollabMentionKinds.Agent => MentionCategory.Agents,
        CollabMentionKinds.Session or MobileMentionKinds.RemoteSession => MentionCategory.Sessions,
        MobileMentionKinds.File => MentionCategory.Files,
        MentionText.SkillKind => MentionCategory.Skills,
        _ => MentionCategory.All,
    };

    /// <summary>Primary display label shown in the picker row.</summary>
    public string DisplayName
    {
        get
        {
            if (IsFile || IsSkill) return Name;
            if (IsRemoteSession && !string.IsNullOrWhiteSpace(HostName))
            {
                return string.IsNullOrWhiteSpace(Detail) ? $"@{HostName} · {Name}" : $"@{HostName} · {Detail}";
            }
            if (IsDeviceAgent)
            {
                return Name.StartsWith('@') ? Name : $"@{Name}";
            }
            return string.IsNullOrWhiteSpace(Detail) ? $"@{Name}" : $"@{Name} · {Detail}";
        }
    }

    /// <summary>Localized short type pill shown on the right edge of each row.</summary>
    public string KindBadge => Kind switch
    {
        CollabMentionKinds.DeviceAgent or MobileMentionKinds.RemoteDeviceAgent => MobileLangResources.Get(MobileLangResourceKind.MentionBadgeDevice),
        CollabMentionKinds.Agent => MobileLangResources.Get(MobileLangResourceKind.MentionBadgeAgent),
        CollabMentionKinds.Session => MobileLangResources.Get(MobileLangResourceKind.MentionBadgeSession),
        MobileMentionKinds.RemoteSession => MobileLangResources.Get(MobileLangResourceKind.MentionBadgeRootSession),
        MobileMentionKinds.File => MobileLangResources.Get(MobileLangResourceKind.MentionBadgeFile),
        MentionText.SkillKind => MobileLangResources.Get(MobileLangResourceKind.MentionBadgeSkill),
        _ => "",
    };

    public bool HasKindBadge => KindBadge.Length > 0;
}

/// <summary>Result of a direct cross-device task dispatch triggered by an inline <c>@</c> mention.</summary>
public sealed record ConversationDispatchedTask(
    RemoteSession Session,
    string HostName,
    string TargetLabel,
    bool CreatedNewSession);
