using CommunityToolkit.Mvvm.ComponentModel;
using Octopus.App.Common.Icons;
using Octopus.App.Localization;
using Octopus.Core.Projects;
using Octopus.Core.Settings;

namespace Octopus.App.Sidebar;

public enum AwDeviceKind
{
    Local,
    Remote,
    Cloud,
    Ssh,
}

public enum AwDeviceConnectionStatus
{
    Online,
    Connecting,
    Offline,
    SshReady,
}

public enum AwSessionActivity
{
    Idle,
    Working,
    Waiting,
    Done,
    Error,
}

public enum AwSubagentStatus
{
    Running,
    Done,
    Failed,
    Interrupted,
}

public sealed record AwBotRailAvatar(
    string Id,
    string Name,
    string BackgroundHex = "#6366F1",
    string? IconImagePath = null,
    string? LucideIconName = null)
{
    public string Initial => string.IsNullOrWhiteSpace(Name)
        ? "?"
        : char.ConvertFromUtf32(char.ConvertToUtf32(Name.Trim(), 0)).ToUpperInvariant();
}

public sealed record AwDeviceEntry(
    string Id,
    string Name,
    string Subtitle,
    AwDeviceKind Kind,
    AwDeviceConnectionStatus Status,
    string BackgroundHex = "#3B82F6",
    string? PixelIconId = null,
    int ProjectCount = 0,
    int WaitingCount = 0,
    bool IsWorking = false,
    string? IconImagePath = null,
    string? LucideIconName = null,
    bool IsDone = false,
    bool HasCustomAppearance = false)
{
    public string Initial => string.IsNullOrWhiteSpace(Name)
        ? "?"
        : char.ConvertFromUtf32(char.ConvertToUtf32(Name.Trim(), 0)).ToUpperInvariant();

    public PixelIcon? Pixel => ResolvePixelIcon(PixelIconId);

    public string? EffectiveLucideIconName =>
        !string.IsNullOrWhiteSpace(LucideIconName)
            ? LucideIconName
            : (!string.IsNullOrWhiteSpace(PixelIconId)
               && !PixelIconId.StartsWith(PixelIcons.Prefix, StringComparison.Ordinal)
               && Pixel is null
                ? PixelIconId
                : null);

    public string StatusText
    {
        get
        {
            if (Kind == AwDeviceKind.Local)
            {
                return AppLangResources.Get(AppLangResourceKind.DeviceStatusLocal);
            }

            return Status switch
            {
                AwDeviceConnectionStatus.Online => Kind == AwDeviceKind.Cloud
                    ? AppLangResources.Get(AppLangResourceKind.AccountCloudStateRunning)
                    : AppLangResources.Get(AppLangResourceKind.DeviceStatusLan),
                AwDeviceConnectionStatus.Connecting => AppLangResources.Get(AppLangResourceKind.DeviceStatusConnecting),
                AwDeviceConnectionStatus.SshReady => AppLangResources.Get(AppLangResourceKind.DeviceStatusSsh),
                _ => AppLangResources.Get(AppLangResourceKind.DeviceStatusOffline),
            };
        }
    }

    internal static PixelIcon? ResolvePixelIcon(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored))
        {
            return null;
        }

        if (PixelIcons.Parse(stored) is { } prefixed)
        {
            return prefixed;
        }

        return PixelIcons.Find(stored)
            ?? PixelIcons.All.FirstOrDefault(p => string.Equals(p.Id, stored, StringComparison.OrdinalIgnoreCase));
    }
}

public sealed record AwSubagentItem(
    string Id,
    string Type,
    string Title,
    string Detail,
    AwSubagentStatus Status,
    int ToolCalls = 0,
    string Elapsed = "0s");

public sealed record AwSessionRowItem(
    string Id,
    string ProjectId,
    string Title,
    ProjectItemKind Kind,
    string? AgentId = null,
    string? WorkspaceId = null,
    AwSessionActivity Activity = AwSessionActivity.Idle,
    bool IsPinned = false,
    bool IsDetached = false,
    string? HostBadge = null,
    bool IsCloudHost = false,
    string? BranchLabel = null,
    string? OriginText = null,
    string? SyncStatusText = null,
    string? ModelName = null,
    IReadOnlyList<AwSubagentItem>? Subagents = null,
    IReadOnlyList<AwSessionRowItem>? SpawnedChildren = null);

public sealed record AwWorkspaceGroupItem(
    string Id,
    string DisplayName,
    bool IsDefault,
    bool IsPinned = false,
    string? TaskKey = null,
    string? DeviceName = null,
    bool IsDeviceCloud = false,
    string? OriginBadge = null,
    string? SyncBadge = null,
    string? SandboxBadge = null,
    bool IsExpanded = true,
    IReadOnlyList<AwSessionRowItem>? Items = null,
    int DirtyCount = 0);

public sealed record AwProjectChipItem(
    string Id,
    string Name,
    string Path,
    string DeviceId = "local",
    string BackgroundHex = "#4F46E5",
    string? PixelIconId = null,
    string? GroupId = null,
    bool IsHidden = false,
    AwSessionActivity Activity = AwSessionActivity.Idle,
    int UnreadCount = 0,
    string? IconImagePath = null,
    int RunConfigCount = 0,
    string? SandboxBadge = null,
    string? LucideIconName = null)
{
    public string Initial => string.IsNullOrWhiteSpace(Name)
        ? "?"
        : char.ConvertFromUtf32(char.ConvertToUtf32(Name.Trim(), 0)).ToUpperInvariant();

    public PixelIcon? Pixel => AwDeviceEntry.ResolvePixelIcon(PixelIconId);

    public string? EffectiveLucideIconName =>
        !string.IsNullOrWhiteSpace(LucideIconName)
            ? LucideIconName
            : (!string.IsNullOrWhiteSpace(PixelIconId)
               && !PixelIconId.StartsWith(PixelIcons.Prefix, StringComparison.Ordinal)
               && Pixel is null
                ? PixelIconId
                : null);
}

public sealed record AwProjectGroupItem(
    string Id,
    string Name,
    string TintHex = "#6366F1",
    bool IsExpanded = false,
    bool IsMergedWorkspaces = false);

public sealed record AwTeamSpaceOption(
    string? TeamId,
    string Name,
    string? RoleLabel = null,
    string? SubscriptionLabel = null);

public sealed record AwTeamCloudMachine(
    string Id,
    string Name,
    string StatusSubtitle,
    AwDeviceConnectionStatus Status,
    string AccessLevelBadge = "RW");

/// <summary>
/// Unified observable state for the AwAUI sidebar ecosystem (Project Rail, Project Panel, Workspace Groups,
/// Item Rows, Subagents, Codex Sidebar, Device Switcher, and Team Space Bar).
/// </summary>
public sealed partial class AwSidebarState : ObservableObject
{
    private readonly List<AwDeviceEntry> _devices = [];
    private readonly List<AwProjectChipItem> _projects = [];
    private readonly List<AwProjectGroupItem> _groups = [];
    private readonly List<AwBotRailAvatar> _botAvatars = [];
    private readonly Dictionary<string, List<AwWorkspaceGroupItem>> _workspacesByProject = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<AwSessionRowItem>> _sessionsByProject = new(StringComparer.Ordinal);
    private readonly HashSet<string> _expandedSubagentRows = new(StringComparer.Ordinal);
    private readonly HashSet<string> _expandedFinishedSubagentRows = new(StringComparer.Ordinal);
    private readonly HashSet<string> _collapsedWorkspaces = new(StringComparer.Ordinal);
    private readonly List<AwTeamSpaceOption> _teamSpaces = [];
    private readonly List<AwTeamCloudMachine> _teamMachines = [];

    [ObservableProperty]
    private bool _isSidebarCollapsed;

    [ObservableProperty]
    private bool _isBotMode;

    [ObservableProperty]
    private bool _isPluginMarketplaceActive;

    [ObservableProperty]
    private bool _isPluginMarketplacePinned;

    [ObservableProperty]
    private int _pluginMarketplaceUpgradeCount;

    [ObservableProperty]
    private bool _isDeviceSwitcherOpen;

    [ObservableProperty]
    private bool _isOverflowOpen;

    [ObservableProperty]
    private bool _isTeamSpaceBarVisible;

    [ObservableProperty]
    private bool _isTeamMachinesExpanded = true;

    [ObservableProperty]
    private string? _selectedTeamId;

    [ObservableProperty]
    private string _activeDeviceId = "local";

    [ObservableProperty]
    private string? _activeProjectId;

    [ObservableProperty]
    private string? _activeSessionId;

    partial void OnActiveSessionIdChanged(string? value) => NotifyChanged();

    [ObservableProperty]
    private string _filterQuery = string.Empty;

    [ObservableProperty]
    private SessionStatusFilter _statusFilter = SessionStatusFilter.All;

    [ObservableProperty]
    private int _botCount;

    [ObservableProperty]
    private int _botAttentionCount;

    [ObservableProperty]
    private bool _isBotWorking;

    [ObservableProperty]
    private bool _isAccountSignedIn;

    [ObservableProperty]
    private string _accountName = string.Empty;

    [ObservableProperty]
    private string _accountEmail = string.Empty;

    [ObservableProperty]
    private string? _accountInitial;

    [ObservableProperty]
    private string? _accountAvatarPath;

    [ObservableProperty]
    private bool _isAccountSessionEnded;

    [ObservableProperty]
    private bool _isRelayOnline;

    [ObservableProperty]
    private bool _isRelayConnecting;

    /// <summary>Placeholder mode hook for standalone Plugin Marketplace view (kept in sync with <see cref="IsPluginMarketplaceActive"/>).</summary>
    public bool IsPluginMarketplaceMode
    {
        get => IsPluginMarketplaceActive;
        set
        {
            if (IsPluginMarketplaceActive != value)
            {
                IsPluginMarketplaceActive = value;
                NotifyChanged();
            }
        }
    }

    public IReadOnlyList<AwDeviceEntry> Devices => _devices;

    public IReadOnlyList<AwProjectChipItem> Projects => _projects;

    public IReadOnlyList<AwProjectGroupItem> Groups => _groups;

    public IReadOnlyList<AwBotRailAvatar> BotAvatars => _botAvatars;

    public IReadOnlyList<AwTeamSpaceOption> TeamSpaces => _teamSpaces;

    public IReadOnlyList<AwTeamCloudMachine> TeamMachines => _teamMachines;

    public AwDeviceEntry? CurrentDevice =>
        _devices.FirstOrDefault(d => string.Equals(d.Id, ActiveDeviceId, StringComparison.Ordinal))
        ?? _devices.FirstOrDefault();

    public AwProjectChipItem? CurrentProject =>
        _projects.FirstOrDefault(p => string.Equals(p.Id, ActiveProjectId, StringComparison.Ordinal))
        ?? VisibleProjectsForCurrentDevice().FirstOrDefault();

    public bool ShowPinnedMarketplace => IsPluginMarketplacePinned || IsPluginMarketplaceActive;

    public bool ShowMarketplaceInOverflow => !ShowPinnedMarketplace;

    public bool ShowOverflowDock => HiddenProjectsForCurrentDevice().Count > 0 || ShowMarketplaceInOverflow;

    public event EventHandler? Changed;

    public event EventHandler<AwProjectChipItem>? ProjectSelected;

    public event EventHandler<AwDeviceEntry>? DeviceSelected;

    public event EventHandler<AwSessionRowItem>? SessionActivated;

    public event EventHandler<AwSessionRowItem>? SessionClosed;

    public event EventHandler<AwSessionRowItem>? SessionPopoutRequested;

    public event EventHandler? NewProjectRequested;

    public event EventHandler? ImportExternalRequested;

    public event EventHandler? NewWorkspaceRequested;

    public event EventHandler<string?>? NewSessionRequested;

    public event EventHandler? RunConfigsRequested;

    public event EventHandler? FanOutDispatchRequested;

    public event EventHandler? WorktreeConvergenceRequested;

    public event EventHandler<(string ProjectId, string NewName)>? ProjectRenamed;

    public event EventHandler<(string SourceProjectId, string TargetProjectId, bool InsertAfter)>? ProjectReordered;

    public event EventHandler<(string SourceProjectId, string TargetProjectId)>? ProjectGrouped;

    public event EventHandler<(string ProjectId, string GroupId, int? InsertIndex)>? ProjectMovedToGroup;

    public event EventHandler<(string ProjectId, string? BeforeProjectId)>? ProjectUngrouped;

    public event EventHandler<(string ProjectId, string SourceSessionId, string TargetSessionId, bool InsertAfter)>? SessionReordered;

    public event EventHandler? SettingsRequested;

    public event EventHandler? PluginMarketplaceRequested;

    public event EventHandler? PluginMarketplacePinnedChanged;

    public event EventHandler? AccountRequested;

    public event EventHandler<AwDeviceEntry>? DeviceCustomizeRequested;

    // Context menu events: projects
    public event EventHandler<AwProjectChipItem>? ProjectRenameRequested;

    public event EventHandler<AwProjectChipItem>? ProjectAppearanceRequested;

    public event EventHandler<AwProjectChipItem>? ProjectRelocateRequested;

    public event EventHandler<(string ProjectId, bool MoveUp)>? ProjectMoveRequested;

    public event EventHandler<AwProjectChipItem>? ProjectSandboxRequested;

    public event EventHandler<AwProjectChipItem>? ProjectRevealRequested;

    public event EventHandler<(string ProjectId, bool Hidden)>? ProjectHiddenToggled;

    public event EventHandler<AwProjectChipItem>? ProjectRemoveRequested;

    // Context menu events: project groups
    public event EventHandler<AwProjectGroupItem>? GroupRenameRequested;

    public event EventHandler<AwProjectGroupItem>? GroupAppearanceRequested;

    public event EventHandler<(string GroupId, bool MoveUp)>? GroupMoveRequested;

    public event EventHandler<(string GroupId, bool MergeWorkspaces)>? GroupMergeWorkspacesToggled;

    public event EventHandler<AwProjectGroupItem>? GroupRemoveRequested;

    // Context menu events: workspaces / worktrees
    public event EventHandler<AwWorkspaceGroupItem>? WorkspaceRevealRequested;

    public event EventHandler<AwWorkspaceGroupItem>? WorkspaceRunConfigsRequested;

    public event EventHandler<AwWorkspaceGroupItem>? WorkspaceConvergenceRequested;

    public event EventHandler<(string WorkspaceId, bool Pinned)>? WorkspacePinToggled;

    public event EventHandler<AwWorkspaceGroupItem>? WorkspaceRemoveRequested;

    // Context menu events: sessions / items
    public event EventHandler<AwSessionRowItem>? SessionRenameRequested;

    public event EventHandler<AwSessionRowItem>? SessionRestartRequested;

    public event EventHandler<AwSessionRowItem>? SessionRevealDirectoryRequested;

    public event EventHandler<AwSessionRowItem>? SessionCopyDirectoryRequested;

    public event EventHandler<(string SessionId, bool Pinned)>? SessionPinToggled;

    public event EventHandler<(string SessionId, bool ToTop)>? SessionMoveEdgeRequested;

    public void SetDevices(IEnumerable<AwDeviceEntry> devices, string? activeDeviceId = null)
    {
        _devices.Clear();
        _devices.AddRange(devices);
        if (!string.IsNullOrWhiteSpace(activeDeviceId))
        {
            ActiveDeviceId = activeDeviceId;
        }
        else if (_devices.Count > 0 && _devices.All(d => !string.Equals(d.Id, ActiveDeviceId, StringComparison.Ordinal)))
        {
            ActiveDeviceId = _devices[0].Id;
        }

        NotifyChanged();
    }

    public void SetProjects(IEnumerable<AwProjectChipItem> projects, IEnumerable<AwProjectGroupItem>? groups = null)
    {
        _projects.Clear();
        _projects.AddRange(projects);
        _groups.Clear();
        if (groups is not null)
        {
            _groups.AddRange(groups);
        }

        if (ActiveProjectId is null || _projects.All(p => !string.Equals(p.Id, ActiveProjectId, StringComparison.Ordinal)))
        {
            ActiveProjectId = VisibleProjectsForCurrentDevice().FirstOrDefault()?.Id;
        }

        NotifyChanged();
    }

    public void SetBotAvatars(IEnumerable<AwBotRailAvatar> avatars)
    {
        ArgumentNullException.ThrowIfNull(avatars);
        _botAvatars.Clear();
        _botAvatars.AddRange(avatars.Take(4));
        if (_botAvatars.Count > BotCount)
        {
            BotCount = _botAvatars.Count;
        }

        NotifyChanged();
    }

    public void AddProject(AwProjectChipItem project, bool select = true)
    {
        ArgumentNullException.ThrowIfNull(project);
        _projects.Add(project);
        if (select)
        {
            ActiveProjectId = project.Id;
            IsBotMode = false;
        }

        NotifyChanged();
    }

    public void RenameProject(string projectId, string newName)
    {
        var trimmed = newName?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(trimmed))
        {
            return;
        }

        var idx = _projects.FindIndex(p => string.Equals(p.Id, projectId, StringComparison.Ordinal));
        if (idx < 0 || string.Equals(_projects[idx].Name, trimmed, StringComparison.Ordinal))
        {
            return;
        }

        _projects[idx] = _projects[idx] with { Name = trimmed };
        NotifyChanged();
        ProjectRenamed?.Invoke(this, (projectId, trimmed));
    }

    public AwProjectGroupItem? GetProjectGroup(string? groupId) =>
        string.IsNullOrWhiteSpace(groupId)
            ? null
            : _groups.FirstOrDefault(g => string.Equals(g.Id, groupId, StringComparison.Ordinal));

    public void SetProjectWorkspaces(string projectId, IEnumerable<AwWorkspaceGroupItem> workspaces)
    {
        _workspacesByProject[projectId] = workspaces.ToList();
        NotifyChanged();
    }

    public void SetProjectSessions(string projectId, IEnumerable<AwSessionRowItem> sessions)
    {
        _sessionsByProject[projectId] = sessions.ToList();
        NotifyChanged();
    }

    /// <summary>
    /// Updates a single session's activity badge and its parent project's rolled-up activity indicator in place
    /// without rebuilding the entire sidebar device/project/workspace tree.
    /// </summary>
    public bool TryUpdateSessionActivity(
        string projectId,
        string sessionId,
        AwSessionActivity sessionActivity,
        AwSessionActivity projectActivity)
    {
        if (!_sessionsByProject.TryGetValue(projectId, out var sessions))
        {
            return false;
        }

        var sessionIdx = sessions.FindIndex(s => string.Equals(s.Id, sessionId, StringComparison.Ordinal));
        if (sessionIdx < 0)
        {
            return false;
        }

        var projectIdx = _projects.FindIndex(p => string.Equals(p.Id, projectId, StringComparison.Ordinal));
        if (projectIdx < 0)
        {
            return false;
        }

        var changed = false;
        if (sessions[sessionIdx].Activity != sessionActivity)
        {
            sessions[sessionIdx] = sessions[sessionIdx] with { Activity = sessionActivity };
            changed = true;
        }

        if (_projects[projectIdx].Activity != projectActivity)
        {
            _projects[projectIdx] = _projects[projectIdx] with { Activity = projectActivity };
            changed = true;
        }

        if (changed)
        {
            NotifyChanged();
        }

        return true;
    }

    public void AddSession(AwSessionRowItem session, bool activate = true)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (!_sessionsByProject.TryGetValue(session.ProjectId, out var list))
        {
            list = [];
            _sessionsByProject[session.ProjectId] = list;
        }

        list.Add(session);
        if (activate)
        {
            ActiveSessionId = session.Id;
        }

        NotifyChanged();
    }

    public void SetTeamSpaces(IEnumerable<AwTeamSpaceOption> options, IEnumerable<AwTeamCloudMachine>? machines = null, string? selectedTeamId = null)
    {
        _teamSpaces.Clear();
        _teamSpaces.AddRange(options);
        _teamMachines.Clear();
        if (machines is not null)
        {
            _teamMachines.AddRange(machines);
        }

        SelectedTeamId = selectedTeamId;
        IsTeamSpaceBarVisible = _teamSpaces.Count > 0;
        NotifyChanged();
    }

    public IReadOnlyList<AwProjectChipItem> VisibleProjectsForCurrentDevice() =>
        _projects.Where(p => !p.IsHidden && string.Equals(p.DeviceId, ActiveDeviceId, StringComparison.Ordinal)).ToList();

    public IReadOnlyList<AwProjectChipItem> HiddenProjectsForCurrentDevice() =>
        _projects.Where(p => p.IsHidden && string.Equals(p.DeviceId, ActiveDeviceId, StringComparison.Ordinal)).ToList();

    public IReadOnlyList<AwWorkspaceGroupItem> GetWorkspaces(string projectId) =>
        _workspacesByProject.TryGetValue(projectId, out var list) ? list : [];

    public IReadOnlyList<AwSessionRowItem> GetAllSessions(string projectId) =>
        _sessionsByProject.TryGetValue(projectId, out var list) ? list : [];

    public IReadOnlyList<AwSessionRowItem> GetFilteredSessions(string projectId)
    {
        var all = GetAllSessions(projectId);
        if (all.Count == 0)
        {
            return [];
        }

        var query = FilterQuery.Trim();
        return all.Where(s => MatchesStatus(s, StatusFilter) && MatchesQuery(s, query)).ToList();
    }

    public void ToggleSidebarCollapsed()
    {
        IsSidebarCollapsed = !IsSidebarCollapsed;
        NotifyChanged();
    }

    public void SelectDevice(string deviceId)
    {
        var found = _devices.FirstOrDefault(d => string.Equals(d.Id, deviceId, StringComparison.Ordinal));
        if (found is null)
        {
            return;
        }

        ActiveDeviceId = found.Id;
        IsDeviceSwitcherOpen = false;
        ActiveProjectId = VisibleProjectsForCurrentDevice().FirstOrDefault()?.Id;
        NotifyChanged();
        DeviceSelected?.Invoke(this, found);
    }

    public void SelectProject(string projectId)
    {
        var found = _projects.FirstOrDefault(p => string.Equals(p.Id, projectId, StringComparison.Ordinal));
        if (found is null)
        {
            return;
        }

        ActiveProjectId = found.Id;
        IsBotMode = false;
        IsPluginMarketplaceActive = false;
        NotifyChanged();
        ProjectSelected?.Invoke(this, found);
    }

    public void ToggleGroupExpanded(string groupId)
    {
        var idx = _groups.FindIndex(g => string.Equals(g.Id, groupId, StringComparison.Ordinal));
        if (idx < 0)
        {
            return;
        }

        _groups[idx] = _groups[idx] with { IsExpanded = !_groups[idx].IsExpanded };
        NotifyChanged();
    }

    public bool ReorderProject(string sourceProjectId, string targetProjectId, bool insertAfter)
    {
        if (string.IsNullOrWhiteSpace(sourceProjectId)
            || string.IsNullOrWhiteSpace(targetProjectId)
            || string.Equals(sourceProjectId, targetProjectId, StringComparison.Ordinal))
        {
            return false;
        }

        var sourceIndex = _projects.FindIndex(p => string.Equals(p.Id, sourceProjectId, StringComparison.Ordinal));
        var targetIndex = _projects.FindIndex(p => string.Equals(p.Id, targetProjectId, StringComparison.Ordinal));
        if (sourceIndex < 0 || targetIndex < 0)
        {
            return false;
        }

        var source = _projects[sourceIndex];
        var target = _projects[targetIndex];
        if (!string.Equals(source.DeviceId, target.DeviceId, StringComparison.Ordinal))
        {
            return false;
        }

        var previousGroupId = source.GroupId;
        var targetGroupId = target.GroupId;
        var updatedSource = source with { GroupId = targetGroupId, IsHidden = false };

        _projects.RemoveAt(sourceIndex);
        var newTargetIndex = _projects.FindIndex(p => string.Equals(p.Id, targetProjectId, StringComparison.Ordinal));
        var insertAt = insertAfter ? newTargetIndex + 1 : newTargetIndex;
        _projects.Insert(Math.Clamp(insertAt, 0, _projects.Count), updatedSource);

        RemoveEmptyGroups();
        NotifyChanged();
        ProjectReordered?.Invoke(this, (sourceProjectId, targetProjectId, insertAfter));

        if (!string.IsNullOrEmpty(previousGroupId) && string.IsNullOrEmpty(targetGroupId))
        {
            string? beforeProjectId = null;
            if (!insertAfter)
            {
                beforeProjectId = targetProjectId;
            }
            else
            {
                var ungrouped = _projects
                    .Where(p => !p.IsHidden
                        && string.Equals(p.DeviceId, updatedSource.DeviceId, StringComparison.Ordinal)
                        && string.IsNullOrEmpty(p.GroupId))
                    .ToList();
                var pos = ungrouped.FindIndex(p => string.Equals(p.Id, sourceProjectId, StringComparison.Ordinal));
                if (pos >= 0 && pos + 1 < ungrouped.Count)
                {
                    beforeProjectId = ungrouped[pos + 1].Id;
                }
            }

            ProjectUngrouped?.Invoke(this, (sourceProjectId, beforeProjectId));
        }
        else if (!string.IsNullOrEmpty(targetGroupId)
                 && !string.Equals(previousGroupId, targetGroupId, StringComparison.Ordinal))
        {
            var groupMembers = _projects
                .Where(p => !p.IsHidden
                    && string.Equals(p.DeviceId, updatedSource.DeviceId, StringComparison.Ordinal)
                    && string.Equals(p.GroupId, targetGroupId, StringComparison.Ordinal))
                .ToList();
            var idxInGroup = groupMembers.FindIndex(p => string.Equals(p.Id, sourceProjectId, StringComparison.Ordinal));
            ProjectMovedToGroup?.Invoke(this, (sourceProjectId, targetGroupId, idxInGroup >= 0 ? idxInGroup : null));
        }

        return true;
    }

    public bool GroupProjects(string sourceProjectId, string targetProjectId, string? groupName = null)
    {
        if (string.IsNullOrWhiteSpace(sourceProjectId)
            || string.IsNullOrWhiteSpace(targetProjectId)
            || string.Equals(sourceProjectId, targetProjectId, StringComparison.Ordinal))
        {
            return false;
        }

        var sourceIndex = _projects.FindIndex(p => string.Equals(p.Id, sourceProjectId, StringComparison.Ordinal));
        var targetIndex = _projects.FindIndex(p => string.Equals(p.Id, targetProjectId, StringComparison.Ordinal));
        if (sourceIndex < 0 || targetIndex < 0)
        {
            return false;
        }

        var source = _projects[sourceIndex];
        var target = _projects[targetIndex];
        if (!string.Equals(source.DeviceId, target.DeviceId, StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.IsNullOrEmpty(target.GroupId)
            && _groups.Any(g => string.Equals(g.Id, target.GroupId, StringComparison.Ordinal)))
        {
            return MoveProjectToGroup(sourceProjectId, target.GroupId);
        }

        var newGroupId = "group-" + Guid.NewGuid().ToString("N")[..8];
        var resolvedName = string.IsNullOrWhiteSpace(groupName) ? target.Name : groupName.Trim();
        var tint = string.IsNullOrWhiteSpace(target.BackgroundHex) ? "#6366F1" : target.BackgroundHex;
        _groups.Add(new AwProjectGroupItem(newGroupId, resolvedName, tint, IsExpanded: true));

        _projects[targetIndex] = target with { GroupId = newGroupId, IsHidden = false };
        var updatedSource = source with { GroupId = newGroupId, IsHidden = false };
        _projects.RemoveAt(sourceIndex);
        var updatedTargetIndex = _projects.FindIndex(p => string.Equals(p.Id, targetProjectId, StringComparison.Ordinal));
        _projects.Insert(Math.Clamp(updatedTargetIndex + 1, 0, _projects.Count), updatedSource);

        RemoveEmptyGroups();
        NotifyChanged();
        ProjectGrouped?.Invoke(this, (sourceProjectId, targetProjectId));
        return true;
    }

    public bool MoveProjectToGroup(string projectId, string groupId, int? insertIndex = null)
    {
        if (string.IsNullOrWhiteSpace(projectId) || string.IsNullOrWhiteSpace(groupId))
        {
            return false;
        }

        var sourceIndex = _projects.FindIndex(p => string.Equals(p.Id, projectId, StringComparison.Ordinal));
        if (sourceIndex < 0 || _groups.All(g => !string.Equals(g.Id, groupId, StringComparison.Ordinal)))
        {
            return false;
        }

        var source = _projects[sourceIndex];
        var updated = source with { GroupId = groupId, IsHidden = false };
        _projects.RemoveAt(sourceIndex);

        var memberIndices = new List<int>();
        for (var i = 0; i < _projects.Count; i++)
        {
            if (string.Equals(_projects[i].DeviceId, updated.DeviceId, StringComparison.Ordinal)
                && string.Equals(_projects[i].GroupId, groupId, StringComparison.Ordinal))
            {
                memberIndices.Add(i);
            }
        }

        if (memberIndices.Count == 0)
        {
            _projects.Add(updated);
        }
        else if (insertIndex is null || insertIndex.Value >= memberIndices.Count)
        {
            _projects.Insert(memberIndices[^1] + 1, updated);
        }
        else
        {
            var clamped = Math.Clamp(insertIndex.Value, 0, memberIndices.Count - 1);
            _projects.Insert(memberIndices[clamped], updated);
        }

        RemoveEmptyGroups();
        NotifyChanged();
        ProjectMovedToGroup?.Invoke(this, (projectId, groupId, insertIndex));
        return true;
    }

    public bool UngroupProject(string projectId, string? beforeProjectId = null)
    {
        if (string.IsNullOrWhiteSpace(projectId))
        {
            return false;
        }

        var sourceIndex = _projects.FindIndex(p => string.Equals(p.Id, projectId, StringComparison.Ordinal));
        if (sourceIndex < 0)
        {
            return false;
        }

        var source = _projects[sourceIndex];
        if (string.IsNullOrEmpty(source.GroupId) && string.IsNullOrWhiteSpace(beforeProjectId))
        {
            return false;
        }

        if (string.Equals(projectId, beforeProjectId, StringComparison.Ordinal))
        {
            beforeProjectId = null;
        }

        var updated = source with { GroupId = null, IsHidden = false };
        _projects.RemoveAt(sourceIndex);

        var insertAt = -1;
        if (!string.IsNullOrWhiteSpace(beforeProjectId))
        {
            insertAt = _projects.FindIndex(p => string.Equals(p.Id, beforeProjectId, StringComparison.Ordinal));
        }

        if (insertAt < 0)
        {
            var lastUngrouped = -1;
            for (var i = 0; i < _projects.Count; i++)
            {
                if (!_projects[i].IsHidden
                    && string.Equals(_projects[i].DeviceId, updated.DeviceId, StringComparison.Ordinal)
                    && string.IsNullOrEmpty(_projects[i].GroupId))
                {
                    lastUngrouped = i;
                }
            }

            insertAt = lastUngrouped >= 0 ? lastUngrouped + 1 : 0;
        }

        _projects.Insert(Math.Clamp(insertAt, 0, _projects.Count), updated);
        RemoveEmptyGroups();
        NotifyChanged();
        ProjectUngrouped?.Invoke(this, (projectId, beforeProjectId));
        return true;
    }

    public bool ReorderGroup(string sourceGroupId, string targetGroupId, bool insertAfter)
    {
        if (string.IsNullOrWhiteSpace(sourceGroupId)
            || string.IsNullOrWhiteSpace(targetGroupId)
            || string.Equals(sourceGroupId, targetGroupId, StringComparison.Ordinal))
        {
            return false;
        }

        var sourceIndex = _groups.FindIndex(g => string.Equals(g.Id, sourceGroupId, StringComparison.Ordinal));
        var targetIndex = _groups.FindIndex(g => string.Equals(g.Id, targetGroupId, StringComparison.Ordinal));
        if (sourceIndex < 0 || targetIndex < 0)
        {
            return false;
        }

        var group = _groups[sourceIndex];
        _groups.RemoveAt(sourceIndex);
        var newTargetIndex = _groups.FindIndex(g => string.Equals(g.Id, targetGroupId, StringComparison.Ordinal));
        var insertAt = insertAfter ? newTargetIndex + 1 : newTargetIndex;
        _groups.Insert(Math.Clamp(insertAt, 0, _groups.Count), group);
        NotifyChanged();
        return true;
    }

    public bool ReorderSession(string projectId, string sourceSessionId, string targetSessionId, bool insertAfter)
    {
        if (string.IsNullOrWhiteSpace(projectId)
            || string.IsNullOrWhiteSpace(sourceSessionId)
            || string.IsNullOrWhiteSpace(targetSessionId)
            || string.Equals(sourceSessionId, targetSessionId, StringComparison.Ordinal))
        {
            return false;
        }

        if (!_sessionsByProject.TryGetValue(projectId, out var list) || list.Count < 2)
        {
            return false;
        }

        var sourceIndex = list.FindIndex(s => string.Equals(s.Id, sourceSessionId, StringComparison.Ordinal));
        var targetIndex = list.FindIndex(s => string.Equals(s.Id, targetSessionId, StringComparison.Ordinal));
        if (sourceIndex < 0 || targetIndex < 0)
        {
            return false;
        }

        var source = list[sourceIndex];
        var target = list[targetIndex];
        if (!string.Equals(source.WorkspaceId ?? string.Empty, target.WorkspaceId ?? string.Empty, StringComparison.Ordinal))
        {
            return false;
        }

        list.RemoveAt(sourceIndex);
        var newTargetIndex = list.FindIndex(s => string.Equals(s.Id, targetSessionId, StringComparison.Ordinal));
        var insertAt = insertAfter ? newTargetIndex + 1 : newTargetIndex;
        list.Insert(Math.Clamp(insertAt, 0, list.Count), source);

        NotifyChanged();
        SessionReordered?.Invoke(this, (projectId, sourceSessionId, targetSessionId, insertAfter));
        return true;
    }

    private void RemoveEmptyGroups()
    {
        _groups.RemoveAll(group => !_projects.Any(p => string.Equals(p.GroupId, group.Id, StringComparison.Ordinal)));
    }

    public void EnterBotMode()
    {
        IsBotMode = true;
        IsPluginMarketplaceActive = false;
        NotifyChanged();
    }

    public void ExitBotMode()
    {
        if (!IsBotMode)
        {
            return;
        }

        IsBotMode = false;
        NotifyChanged();
    }

    public void RequestPluginMarketplace()
    {
        IsPluginMarketplaceActive = !IsPluginMarketplaceActive;
        if (IsPluginMarketplaceActive)
        {
            IsBotMode = false;
        }

        NotifyChanged();
        PluginMarketplaceRequested?.Invoke(this, EventArgs.Empty);
    }

    public void TogglePluginMarketplacePinned()
    {
        IsPluginMarketplacePinned = !IsPluginMarketplacePinned;
        NotifyChanged();
        PluginMarketplacePinnedChanged?.Invoke(this, EventArgs.Empty);
    }

    public void RequestCustomizeDevice(AwDeviceEntry device)
    {
        ArgumentNullException.ThrowIfNull(device);
        IsDeviceSwitcherOpen = false;
        NotifyChanged();
        DeviceCustomizeRequested?.Invoke(this, device);
    }

    public void RequestAccount()
    {
        ToggleDeviceSwitcher();
        AccountRequested?.Invoke(this, EventArgs.Empty);
    }

    public void ToggleDeviceSwitcher()
    {
        IsDeviceSwitcherOpen = !IsDeviceSwitcherOpen;
        NotifyChanged();
    }

    public void CloseDeviceSwitcher()
    {
        if (!IsDeviceSwitcherOpen)
        {
            return;
        }

        IsDeviceSwitcherOpen = false;
        NotifyChanged();
    }

    public void ToggleOverflow()
    {
        IsOverflowOpen = !IsOverflowOpen;
        NotifyChanged();
    }

    public void SetOverflowOpen(bool open)
    {
        if (IsOverflowOpen == open)
        {
            return;
        }

        IsOverflowOpen = open;
        NotifyChanged();
    }

    public void SetFilterQuery(string? query)
    {
        FilterQuery = query ?? string.Empty;
        NotifyChanged();
    }

    public void SetStatusFilter(SessionStatusFilter filter)
    {
        StatusFilter = filter;
        NotifyChanged();
    }

    public void SelectTeamSpace(string? teamId)
    {
        SelectedTeamId = teamId;
        NotifyChanged();
    }

    public void ToggleTeamMachinesExpanded()
    {
        IsTeamMachinesExpanded = !IsTeamMachinesExpanded;
        NotifyChanged();
    }

    public bool IsWorkspaceExpanded(string workspaceId) => !_collapsedWorkspaces.Contains(workspaceId);

    public void ToggleWorkspaceExpanded(string workspaceId)
    {
        if (!_collapsedWorkspaces.Add(workspaceId))
        {
            _collapsedWorkspaces.Remove(workspaceId);
        }

        NotifyChanged();
    }

    public bool AreSubagentsExpanded(string sessionId) => _expandedSubagentRows.Contains(sessionId);

    public void ToggleSubagentsExpanded(string sessionId)
    {
        if (!_expandedSubagentRows.Add(sessionId))
        {
            _expandedSubagentRows.Remove(sessionId);
        }

        NotifyChanged();
    }

    public bool AreFinishedSubagentsExpanded(string sessionId) => _expandedFinishedSubagentRows.Contains(sessionId);

    public void ToggleFinishedSubagentsExpanded(string sessionId)
    {
        if (!_expandedFinishedSubagentRows.Add(sessionId))
        {
            _expandedFinishedSubagentRows.Remove(sessionId);
        }

        NotifyChanged();
    }

    public void ActivateSession(AwSessionRowItem session)
    {
        ArgumentNullException.ThrowIfNull(session);
        ActiveProjectId = session.ProjectId;
        ActiveSessionId = session.Id;
        IsBotMode = false;
        NotifyChanged();
        SessionActivated?.Invoke(this, session);
    }

    public void CloseSession(AwSessionRowItem session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (_sessionsByProject.TryGetValue(session.ProjectId, out var list))
        {
            list.RemoveAll(s => string.Equals(s.Id, session.Id, StringComparison.Ordinal));
        }

        if (string.Equals(ActiveSessionId, session.Id, StringComparison.Ordinal))
        {
            ActiveSessionId = GetAllSessions(session.ProjectId).FirstOrDefault()?.Id;
        }

        NotifyChanged();
        SessionClosed?.Invoke(this, session);
    }

    public void RequestPopout(AwSessionRowItem session) => SessionPopoutRequested?.Invoke(this, session);

    public void RequestNewProject() => NewProjectRequested?.Invoke(this, EventArgs.Empty);

    public void RequestImportExternal() => ImportExternalRequested?.Invoke(this, EventArgs.Empty);

    public void RequestNewWorkspace() => NewWorkspaceRequested?.Invoke(this, EventArgs.Empty);

    public void RequestNewSession(string? workspaceId = null) => NewSessionRequested?.Invoke(this, workspaceId);

    public void RequestRunConfigs() => RunConfigsRequested?.Invoke(this, EventArgs.Empty);

    public void RequestFanOutDispatch() => FanOutDispatchRequested?.Invoke(this, EventArgs.Empty);

    public void RequestWorktreeConvergence() => WorktreeConvergenceRequested?.Invoke(this, EventArgs.Empty);

    public void RequestSettings() => SettingsRequested?.Invoke(this, EventArgs.Empty);

    public void RequestRenameProject(AwProjectChipItem project)
    {
        ArgumentNullException.ThrowIfNull(project);
        ProjectRenameRequested?.Invoke(this, project);
    }

    public void RequestProjectAppearance(AwProjectChipItem project)
    {
        ArgumentNullException.ThrowIfNull(project);
        ProjectAppearanceRequested?.Invoke(this, project);
    }

    public void RequestRelocateProject(AwProjectChipItem project)
    {
        ArgumentNullException.ThrowIfNull(project);
        ProjectRelocateRequested?.Invoke(this, project);
    }

    public void RequestMoveProject(string projectId, bool moveUp)
    {
        if (!string.IsNullOrWhiteSpace(projectId))
        {
            ProjectMoveRequested?.Invoke(this, (projectId, moveUp));
        }
    }

    public void RequestProjectSandbox(AwProjectChipItem project)
    {
        ArgumentNullException.ThrowIfNull(project);
        ProjectSandboxRequested?.Invoke(this, project);
    }

    public void RequestRevealProject(AwProjectChipItem project)
    {
        ArgumentNullException.ThrowIfNull(project);
        ProjectRevealRequested?.Invoke(this, project);
    }

    public void RequestSetProjectHidden(string projectId, bool hidden)
    {
        if (!string.IsNullOrWhiteSpace(projectId))
        {
            ProjectHiddenToggled?.Invoke(this, (projectId, hidden));
        }
    }

    public void RequestRemoveProject(AwProjectChipItem project)
    {
        ArgumentNullException.ThrowIfNull(project);
        ProjectRemoveRequested?.Invoke(this, project);
    }

    public void RequestRenameGroup(AwProjectGroupItem group)
    {
        ArgumentNullException.ThrowIfNull(group);
        GroupRenameRequested?.Invoke(this, group);
    }

    public void RequestGroupAppearance(AwProjectGroupItem group)
    {
        ArgumentNullException.ThrowIfNull(group);
        GroupAppearanceRequested?.Invoke(this, group);
    }

    public void RequestMoveGroup(string groupId, bool moveUp)
    {
        if (!string.IsNullOrWhiteSpace(groupId))
        {
            GroupMoveRequested?.Invoke(this, (groupId, moveUp));
        }
    }

    public void RequestToggleGroupMergeWorkspaces(string groupId, bool mergeWorkspaces)
    {
        if (!string.IsNullOrWhiteSpace(groupId))
        {
            GroupMergeWorkspacesToggled?.Invoke(this, (groupId, mergeWorkspaces));
        }
    }

    public void RequestRemoveGroup(AwProjectGroupItem group)
    {
        ArgumentNullException.ThrowIfNull(group);
        GroupRemoveRequested?.Invoke(this, group);
    }

    public void RequestRevealWorkspace(AwWorkspaceGroupItem workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        WorkspaceRevealRequested?.Invoke(this, workspace);
    }

    public void RequestWorkspaceRunConfigs(AwWorkspaceGroupItem workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        WorkspaceRunConfigsRequested?.Invoke(this, workspace);
    }

    public void RequestWorkspaceConvergence(AwWorkspaceGroupItem workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        WorkspaceConvergenceRequested?.Invoke(this, workspace);
    }

    public void RequestSetWorkspacePinned(string workspaceId, bool pinned)
    {
        if (!string.IsNullOrWhiteSpace(workspaceId))
        {
            WorkspacePinToggled?.Invoke(this, (workspaceId, pinned));
        }
    }

    public void RequestRemoveWorkspace(AwWorkspaceGroupItem workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        WorkspaceRemoveRequested?.Invoke(this, workspace);
    }

    public void RequestRenameSession(AwSessionRowItem session)
    {
        ArgumentNullException.ThrowIfNull(session);
        SessionRenameRequested?.Invoke(this, session);
    }

    public void RequestRestartSession(AwSessionRowItem session)
    {
        ArgumentNullException.ThrowIfNull(session);
        SessionRestartRequested?.Invoke(this, session);
    }

    public void RequestRevealSessionDirectory(AwSessionRowItem session)
    {
        ArgumentNullException.ThrowIfNull(session);
        SessionRevealDirectoryRequested?.Invoke(this, session);
    }

    public void RequestCopySessionDirectory(AwSessionRowItem session)
    {
        ArgumentNullException.ThrowIfNull(session);
        SessionCopyDirectoryRequested?.Invoke(this, session);
    }

    public void RequestSetSessionPinned(string sessionId, bool pinned)
    {
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            SessionPinToggled?.Invoke(this, (sessionId, pinned));
        }
    }

    public void RequestMoveSessionToEdge(string sessionId, bool toTop)
    {
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            SessionMoveEdgeRequested?.Invoke(this, (sessionId, toTop));
        }
    }

    private static bool MatchesStatus(AwSessionRowItem session, SessionStatusFilter filter) => filter switch
    {
        SessionStatusFilter.Working => session.Activity is AwSessionActivity.Working or AwSessionActivity.Waiting,
        SessionStatusFilter.Completed => session.Activity is AwSessionActivity.Done or AwSessionActivity.Error,
        _ => true,
    };

    private static bool MatchesQuery(AwSessionRowItem session, string query) =>
        string.IsNullOrEmpty(query)
        || session.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
        || (session.BranchLabel?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
        || (session.HostBadge?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false);

    private void NotifyChanged() => Changed?.Invoke(this, EventArgs.Empty);
}
