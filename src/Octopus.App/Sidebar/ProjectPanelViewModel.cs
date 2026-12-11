using System.Collections.Concurrent;
using Avalonia.Input.Platform;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Octopus.Agents;
using Octopus.Agents.Accounts;
using Octopus.Agents.Providers;
using Octopus.App.Collab;
using Octopus.App.Common;
using Octopus.App.Explorer.Files;
using Octopus.App.Localization;
using Octopus.App.Plugins;
using Octopus.App.Plugins.Rendering;
using Octopus.App.Services;
using Octopus.App.Services.Workspaces;
using Octopus.App.Settings;
using Octopus.App.Settings.Sandboxes;
using Octopus.App.Shell;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Core.Settings;
using Octopus.Git;
using Octopus.Platform;
using Octopus.Sandbox;
using Octopus.Storage;
using TKCode.Arc.Icons.Lucide;
using TKCode.Arc.Localization;

namespace Octopus.App.Sidebar;

/// <summary>One plugin-contributed sidebar section shown inside the Classic Sidebar (<see cref="ProjectPanelView"/>).</summary>
public sealed partial class PluginSidebarSectionViewModel : ObservableObject
{
    public PluginSidebarSectionViewModel(
        string id,
        string title,
        string pluginName,
        LucideIconKind iconKind,
        bool isExpanded,
        Action<string> toggle)
    {
        Id = id;
        Title = title;
        PluginName = pluginName;
        IconKind = iconKind;
        IsExpanded = isExpanded;
        ToggleCommand = new RelayCommand(() => toggle(Id));
    }

    public string Id { get; }
    [ObservableProperty] public partial string Title { get; set; }
    [ObservableProperty] public partial string PluginName { get; set; }
    [ObservableProperty] public partial LucideIconKind IconKind { get; set; }
    [ObservableProperty] public partial bool IsExpanded { get; set; }
    public IRelayCommand ToggleCommand { get; }
}

/// <summary>The 230 px panel: project name and path, a filter, and the agents and terminals grouped by workspace when worktrees exist.</summary>
public sealed partial class ProjectPanelViewModel : ObservableObject, IRecipient<RenameProjectRequested>, IRecipient<SubagentPanelClosed>, IDisposable
{
    private readonly IProjectService _projects;
    private readonly IItemOpener _opener;
    private readonly IAgentCatalog _catalog;
    private readonly IWorkspaceCommands _workspace;
    private readonly Activity.IItemActivityService _activity;
    private readonly Activity.ISubagentService? _subagents;
    private readonly IAgentAccountService? _accounts;
    private readonly IModelProviderService? _providers;
    private readonly IAgentBackendResolver? _backends;
    private readonly ISettingsStore? _settings;
    private readonly IGitService? _git;
    private readonly IWorkspaceManager? _workspaces;
    private readonly IFileOpener? _fileOpener;
    private readonly ISettingsNavigator? _settingsNavigator;
    private readonly DeviceSwitcherViewModel? _devices;
    private readonly ICollabCoordinator? _collab;
    private readonly ISandboxManager? _sandboxes;
    private readonly IWorkspaceConvergenceService? _convergence;
    private readonly IDialogService? _dialogs;
    private readonly Remote.RemoteClientRuntime? _remoteRuntime;
    private readonly Remote.RemoteProjects? _remoteProjects;
    private readonly Windows.IDetachedWindowService? _detachedWindows;
    private readonly PluginSidebarService? _pluginSidebar;
    private readonly WorkbenchLayoutService? _layout;
    private readonly ICollabFanOutLauncher? _fanOut;
    private readonly Activity.ISessionTelemetryService? _telemetry;
    private readonly ISessionStatsStore? _sessionStats;
    /// <summary>Per item, outliving the rows: a rebuild (a filter, a new tab) keeps what the user opened.</summary>
    private readonly Dictionary<string, SubagentListViewModel> _subagentLists = [];
    private readonly Dictionary<string, bool> _childrenCollapsed = [];
    private readonly Dictionary<string, bool> _defaultCollapsed = [];
    private readonly Dictionary<string, bool> _archiveCollapsed = [];
    private readonly HashSet<string> _collapsedPluginSections = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (bool PathExists, bool IsGit, string? Branch)> _gitProbeCache =
        new(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _pendingRelocatePreviousPaths = new(StringComparer.Ordinal);
    private Dictionary<string, WorkspacePathIssue> _workspacePathIssues = new(StringComparer.Ordinal);
    private bool _updatingName;
    private bool _moving;
    private bool _loadingStatusFilter;
    private readonly Dictionary<string, SessionStatusFilter> _rootBuckets = new(StringComparer.Ordinal);
    private readonly HashSet<string> _rootHasWaiting = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset?> _rootCompletedAt = new(StringComparer.Ordinal);
    private bool _isActive = true;
    private bool _dirty;
    private bool _pluginSectionsDirty;
    private bool _collabRefreshQueued;
    private bool _disposed;
    private int _gitCheckVersion;
    private string? _gitCheckedProjectId;
    private string? _gitCheckedProjectPath;

    /// <summary>Debounce window before running background worktree sync after a project switch settles.</summary>
    internal TimeSpan WorkspaceSyncDelay { get; set; } = TimeSpan.FromMilliseconds(150);

    /// <summary>When false (Codex/plugin sidebar mode or collapsed), project changes only mark dirty and skip synchronous rebuilds.</summary>
    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive == value) return;
            _isActive = value;
            if (value && _dirty)
            {
                _dirty = false;
                Rebuild();
            }
            if (value && _pluginSectionsDirty)
            {
                _pluginSectionsDirty = false;
                RebuildPluginSections();
            }
        }
    }

    public ProjectPanelViewModel(
        IProjectService projects,
        IItemOpener opener,
        IAgentCatalog catalog,
        IWorkspaceCommands workspace,
        Activity.IItemActivityService activity,
        Activity.ISubagentService? subagents = null,
        IAgentAccountService? accounts = null,
        ISettingsStore? settings = null,
        IGitService? git = null,
        IWorkspaceManager? workspaces = null,
        IFileOpener? fileOpener = null,
        ISettingsNavigator? settingsNavigator = null,
        DeviceSwitcherViewModel? devices = null,
        ICollabCoordinator? collab = null,
        IModelProviderService? providers = null,
        IAgentBackendResolver? backends = null,
        ISandboxManager? sandboxes = null,
        IWorkspaceConvergenceService? convergence = null,
        IDialogService? dialogs = null,
        Remote.RemoteClientRuntime? remoteRuntime = null,
        Remote.RemoteProjects? remoteProjects = null,
        Windows.IDetachedWindowService? detachedWindows = null,
        PluginSidebarService? pluginSidebar = null,
        WorkbenchLayoutService? layout = null,
        ICollabFanOutLauncher? fanOut = null,
        Activity.ISessionTelemetryService? telemetry = null,
        ISessionStatsStore? sessionStats = null)
    {
        _subagents = subagents;
        _accounts = accounts;
        _providers = providers;
        _backends = backends;
        _settings = settings;
        _git = git;
        _workspaces = workspaces;
        _fileOpener = fileOpener;
        _settingsNavigator = settingsNavigator;
        _devices = devices;
        _collab = collab;
        _sandboxes = sandboxes;
        _convergence = convergence;
        _dialogs = dialogs;
        _remoteRuntime = remoteRuntime;
        _remoteProjects = remoteProjects;
        _detachedWindows = detachedWindows;
        _pluginSidebar = pluginSidebar;
        _layout = layout;
        _fanOut = fanOut;
        _telemetry = telemetry;
        _sessionStats = sessionStats;
        _detachedWindows?.Changed += OnDetachedWindowChanged;
        _sandboxes?.BindingChanged += OnSandboxBindingChanged;
        _collab?.Changed += OnCollabChanged;
        _devices?.Changed += OnDevicesChanged;
        _accounts?.Changed += OnRebuildEvent;
        _providers?.Changed += OnRebuildEvent;
        _pluginSidebar?.Changed += OnPluginSectionsChanged;
        _layout?.Changed += OnPluginSectionsChanged;
        _agentProfileSignature = AgentProfileSignature();
        _settings?.Changed += OnSettingsChanged;
        if (_subagents is not null)
        {
            _subagents.Changed += OnSubagentsChanged;
            _subagents.Tick += OnSubagentsTick;
        }
        _activity = activity;
        _activity.Changed += OnActivityChanged;
        _projects = projects;
        _opener = opener;
        _catalog = catalog;
        _workspace = workspace;
        _projects.Changed += OnProjectsChanged;
        ArcLanguage.Changed += OnLanguageChanged;
        WeakReferenceMessenger.Default.Register<RenameProjectRequested>(this);
        WeakReferenceMessenger.Default.Register<SubagentPanelClosed>(this);
        Rebuild();
        RebuildPluginSections();
    }

    private string _agentProfileSignature = "";

    // One delegation raises a burst of these (the caller, the target, everyone in the threads they share), and each
    // badge refresh walks every row: the burst becomes one walk, after input and rendering.
    private void OnCollabChanged(string? itemId) => UiContext.Run(() =>
    {
        if (!_isActive) { _dirty = true; return; }
        if (_collabRefreshQueued) return;
        _collabRefreshQueued = true;
        UiContext.PostToUi(() =>
        {
            _collabRefreshQueued = false;
            if (_disposed) return;
            if (!_isActive) { _dirty = true; return; }
            RefreshCollabBadges();
        }, Avalonia.Threading.DispatcherPriority.Background);
    });
    private void OnDevicesChanged(object? sender, EventArgs e) => UiContext.Run(() =>
    {
        if (!_isActive) { _dirty = true; return; }
        NotifyDeviceState();
    });
    private void OnRebuildEvent(object? sender, EventArgs e) => UiContext.Run(RequestRebuild);
    private void OnSettingsChanged(object? sender, EventArgs e) => UiContext.Run(() =>
    {
        var sig = AgentProfileSignature();
        if (string.Equals(sig, _agentProfileSignature, StringComparison.Ordinal))
        {
            return;
        }
        _agentProfileSignature = sig;
        RequestRebuild();
    });

    private void RequestRebuild()
    {
        if (!_isActive)
        {
            _dirty = true;
            return;
        }
        Rebuild();
    }

    private string AgentProfileSignature() =>
        _settings is null
            ? ""
            : string.Join("|", _settings.Current.Agents.Profiles
                .OrderBy(p => p.Key, StringComparer.Ordinal)
                .Select(p => $"{p.Key}:{p.Value.Enabled}:{p.Value.DefaultAccountId}:{p.Value.DefaultBackend}"));
    private void OnSubagentsChanged(object? sender, string id) => SyncSubagents(id);
    private void OnSubagentsTick(object? sender, EventArgs e)
    {
        var now = DateTimeOffset.Now;
        foreach (var list in _subagentLists.Values)
        {
            list.Tick(now);
        }
    }
    private void OnActivityChanged(object? sender, string id)
    {
        if (!_isActive)
        {
            _dirty = true;
            return;
        }
        UpdateActivityRecursive(id);
        RefreshStatusCountsAndMaybeRebuild();
    }
    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e) => UiContext.Run(() =>
    {
        RequestRebuild();
        if (_isActive)
        {
            RebuildPluginSections();
        }
        else
        {
            _pluginSectionsDirty = true;
        }
    });

    private void OnPluginSectionsChanged(object? sender, EventArgs e) => UiContext.Run(() =>
    {
        if (_disposed) return;
        if (!_isActive)
        {
            _pluginSectionsDirty = true;
            return;
        }
        RebuildPluginSections();
    });

    private void OnSandboxBindingChanged(object? sender, SandboxBindingChangedEventArgs e) => UiContext.Run(RequestRebuild);

    public void Dispose()
    {
        _disposed = true;
        ArcLanguage.Changed -= OnLanguageChanged;
        _pluginSidebar?.Changed -= OnPluginSectionsChanged;
        _layout?.Changed -= OnPluginSectionsChanged;
        _sandboxes?.BindingChanged -= OnSandboxBindingChanged;
        _collab?.Changed -= OnCollabChanged;
        _devices?.Changed -= OnDevicesChanged;
        _accounts?.Changed -= OnRebuildEvent;
        _providers?.Changed -= OnRebuildEvent;
        _settings?.Changed -= OnSettingsChanged;
        if (_subagents is not null)
        {
            _subagents.Changed -= OnSubagentsChanged;
            _subagents.Tick -= OnSubagentsTick;
        }
        _activity.Changed -= OnActivityChanged;
        _projects.Changed -= OnProjectsChanged;
        _detachedWindows?.Changed -= OnDetachedWindowChanged;
        WeakReferenceMessenger.Default.UnregisterAll(this);
    }

    private void OnDetachedWindowChanged(object? sender, string key) => UiContext.Run(() =>
    {
        if (_disposed) return;
        var isDetached = _detachedWindows?.IsDetached(key) == true;
        foreach (var row in Items)
        {
            if (row.FindRecursive(key) is { } match)
            {
                match.IsDetachedWindow = isDetached;
            }
        }
    });

    private readonly BatchObservableCollection<ItemRowViewModel> _items = [];
    private readonly BatchObservableCollection<ItemRowViewModel> _flatItems = [];
    private readonly BatchObservableCollection<WorkspaceGroupViewModel> _workspaceGroups = [];
    private readonly ObservableCollection<PluginSidebarSectionViewModel> _pluginSections = [];

    /// <summary>The project's terminals and agents in one list, in the order the user arranged them.</summary>
    public ObservableCollection<ItemRowViewModel> Items => _items;

    /// <summary>Flat list bound by the non-workspace ItemsControl; stays empty when <see cref="HasWorkspaces"/> is true so hidden containers aren't materialized twice.</summary>
    public ObservableCollection<ItemRowViewModel> FlatItems => _flatItems;

    /// <summary>Workspace groups (default folder + git worktrees) shown when the project has branch workspaces.</summary>
    public ObservableCollection<WorkspaceGroupViewModel> WorkspaceGroups => _workspaceGroups;

    /// <summary>Plugin-contributed sidebar sections shown in the Classic Sidebar.</summary>
    public ObservableCollection<PluginSidebarSectionViewModel> PluginSections => _pluginSections;

    public bool HasPluginSections => _pluginSections.Count > 0;

    /// <summary>Toggles one plugin sidebar section's expanded state in place without recreating sibling hosts.</summary>
    public void TogglePluginSection(string sectionId)
    {
        if (string.IsNullOrWhiteSpace(sectionId)) return;
        var expanded = _collapsedPluginSections.Remove(sectionId);
        if (!expanded)
        {
            _collapsedPluginSections.Add(sectionId);
        }
        foreach (var section in _pluginSections)
        {
            if (string.Equals(section.Id, sectionId, StringComparison.Ordinal))
            {
                section.IsExpanded = expanded;
                break;
            }
        }
    }

    private void RebuildPluginSections()
    {
        _pluginSectionsDirty = false;
        var desired = new List<(string Id, string Title, string PluginName, LucideIconKind Icon)>();
        if (_layout is not null)
        {
            foreach (var desc in _layout.GetOrderedSections())
            {
                if (!desc.IsPlugin || !desc.IsVisible) continue;
                desired.Add((
                    desc.Id,
                    desc.Title,
                    desc.PluginName ?? "",
                    UiIcons.Parse(desc.Icon) ?? LucideIconKind.Puzzle));
            }
        }
        else if (_pluginSidebar is not null)
        {
            foreach (var sec in _pluginSidebar.Sections)
            {
                desired.Add((
                    sec.Id,
                    sec.DisplayTitle,
                    sec.PluginName,
                    UiIcons.Parse(sec.Icon) ?? LucideIconKind.Puzzle));
            }
        }

        var hadSections = _pluginSections.Count > 0;
        var desiredIds = desired.Select(d => d.Id).ToHashSet(StringComparer.Ordinal);
        for (var i = _pluginSections.Count - 1; i >= 0; i--)
        {
            if (!desiredIds.Contains(_pluginSections[i].Id))
            {
                _pluginSections.RemoveAt(i);
            }
        }

        for (var targetIndex = 0; targetIndex < desired.Count; targetIndex++)
        {
            var entry = desired[targetIndex];
            var isExpanded = !_collapsedPluginSections.Contains(entry.Id);
            var existingIndex = -1;
            for (var j = 0; j < _pluginSections.Count; j++)
            {
                if (string.Equals(_pluginSections[j].Id, entry.Id, StringComparison.Ordinal))
                {
                    existingIndex = j;
                    break;
                }
            }

            if (existingIndex >= 0)
            {
                var vm = _pluginSections[existingIndex];
                vm.Title = entry.Title;
                vm.PluginName = entry.PluginName;
                vm.IconKind = entry.Icon;
                vm.IsExpanded = isExpanded;
                if (existingIndex != targetIndex)
                {
                    _pluginSections.Move(existingIndex, targetIndex);
                }
            }
            else
            {
                _pluginSections.Insert(targetIndex, new PluginSidebarSectionViewModel(
                    entry.Id,
                    entry.Title,
                    entry.PluginName,
                    entry.Icon,
                    isExpanded,
                    TogglePluginSection));
            }
        }

        if (hadSections != (_pluginSections.Count > 0))
        {
            OnPropertyChanged(nameof(HasPluginSections));
        }
    }

    [ObservableProperty] public partial bool HasProject { get; private set; }
    [ObservableProperty] public partial string? ProjectId { get; private set; }
    /// <summary>Visual rail direction of the most recent project switch (<c>+1</c> down, <c>-1</c> up, <c>0</c> neutral).</summary>
    public int LastProjectSwitchDirection { get; private set; }
    [ObservableProperty] public partial string ProjectName { get; set; } = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProjectNameTooltip))]
    public partial bool CanRenameProject { get; private set; }
    public string ProjectNameTooltip => CanRenameProject
        ? AppLangResources.Get(AppLangResourceKind.RenameProject)
        : AppLangResources.Get(AppLangResourceKind.ProjectManagedOnRemoteHostTip);
    [ObservableProperty] public partial string ProjectPath { get; private set; } = "";
    /// <summary>True when the current local project's root folder no longer exists on disk.</summary>
    [ObservableProperty] public partial bool IsProjectPathMissing { get; private set; }
    [ObservableProperty] public partial bool HasProjectSandbox { get; private set; }
    [ObservableProperty] public partial string ProjectSandboxBadge { get; private set; } = "";
    public string ProjectSandboxTip => SandboxText.Get("点击修改项目沙盒配置", "Click to configure project sandbox");
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowProjectPills))]
    public partial bool CanManageRunConfigs { get; private set; }
    [ObservableProperty] public partial string RunConfigsBadge { get; private set; } = "";
    public bool ShowProjectPills => CanManageRunConfigs || HasProjectSandbox;
    public string RunConfigsLabel => RunConfigs.RunConfigText.Get("运行 / 测试配置", "Run / Test Configurations");
    public string RunConfigsTip => RunConfigs.RunConfigText.Get("查看、编辑或按当前 worktree 启动命令", "Configure and launch Run/Test commands in the active worktree");

    [RelayCommand]
    private async Task ConfigureProjectSandboxAsync()
    {
        var project = _projects.Current;
        if (project is null) return;
        if (Composition.AppHost.Services.GetService(typeof(IDialogService)) is not IDialogService dialogs) return;
        var config = await dialogs.AskProjectSandboxAsync(project);
        if (config is not null)
        {
            _projects.SetProjectSandbox(project.Id, config);
        }
    }
    [ObservableProperty] public partial string Filter { get; set; } = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStatusFilterAll), nameof(IsStatusFilterWorking), nameof(IsStatusFilterCompleted), nameof(HasActiveStatusFilter), nameof(ShowFilteredEmptyState), nameof(FilteredEmptyMessage), nameof(NoItems))]
    public partial SessionStatusFilter StatusFilter { get; set; } = SessionStatusFilter.All;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowStatusFilter), nameof(ShowFilteredEmptyState), nameof(NoItems))]
    public partial int AllCount { get; private set; }
    [ObservableProperty] public partial int WorkingCount { get; private set; }
    [ObservableProperty] public partial int CompletedCount { get; private set; }
    [ObservableProperty] public partial bool HasWaiting { get; private set; }
    /// <summary>The name of the group the project is in; empty when it is in none.</summary>
    [ObservableProperty] public partial string GroupName { get; private set; } = "";
    /// <summary>True when the project is local and shares working directories with at least one other local project in its group.</summary>
    [ObservableProperty] public partial bool IsGroupMerged { get; private set; }
    /// <summary>True when the current project is a local git repository (shows the "+ New branch" button).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCreateWorkspace), nameof(CanDispatchFanOut))]
    public partial bool IsGitProject { get; private set; }
    /// <summary>Current branch checked out in the project's default directory; null when unknown or not git.</summary>
    [ObservableProperty] public partial string? DefaultBranchName { get; private set; }
    /// <summary>True when the project has at least one branch workspace: the sidebar switches to the workspace grouping tree.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowFlatList), nameof(SectionHeaderText))]
    public partial bool HasWorkspaces { get; private set; }

    public DeviceSwitcherViewModel? Devices => _devices;
    public bool ShowDeviceHeader => _devices is { ShowDeviceHeader: true };
    public bool ShowOfflineBanner => _devices is { ShowOfflineBanner: true };
    public string EmptyTitle => _devices?.CurrentDevice is { IsLocal: false } dev
        ? AppLangResources.Format(AppLangResourceKind.DeviceNoProjectsTitle, dev.Name)
        : AppLangResources.Get(AppLangResourceKind.NoProjectTitle);
    public string EmptyHint => _devices?.CurrentDevice is { IsLocal: false }
        ? AppLangResources.Get(AppLangResourceKind.DeviceNoProjectsHint)
        : AppLangResources.Get(AppLangResourceKind.NoProjectHint);

    public bool HasNoProject => !HasProject;
    /// <summary>The group line is shown only when it adds information, i.e. its name differs from the project's own.</summary>
    public bool HasGroup => GroupName.Length > 0 && !string.Equals(GroupName, ProjectName, StringComparison.Ordinal);
    public bool ShowStatusFilter => AllCount > 0;
    public bool IsStatusFilterAll => StatusFilter == SessionStatusFilter.All;
    public bool IsStatusFilterWorking => StatusFilter == SessionStatusFilter.Working;
    public bool IsStatusFilterCompleted => StatusFilter == SessionStatusFilter.Completed;
    public bool HasActiveStatusFilter => StatusFilter != SessionStatusFilter.All;
    public bool ShowFilteredEmptyState => HasProject && AllCount > 0 && HasActiveStatusFilter && Items.Count == 0;
    public string FilteredEmptyMessage => AppLangResources.Get(
        StatusFilter == SessionStatusFilter.Working
            ? AppLangResourceKind.SidebarFilterEmptyWorking
            : AppLangResourceKind.SidebarFilterEmptyCompleted);
    public bool NoItems => !ShowFilteredEmptyState && !HasWorkspaces && Items.Count == 0;
    public bool ShowFlatList => !HasWorkspaces;
    public bool IsManualOrder => _projects.Current?.ItemSortMode == ProjectItemSortMode.Manual;
    public bool CanCreateWorkspace => HasProject && IsGitProject && _workspaces is not null;
    public string SectionHeaderText => AppLangResources.Get(HasWorkspaces ? AppLangResourceKind.WorkspaceSectionHeader : AppLangResourceKind.ItemList);

    private void NotifyDeviceState()
    {
        OnPropertyChanged(nameof(ShowDeviceHeader));
        OnPropertyChanged(nameof(ShowOfflineBanner));
        OnPropertyChanged(nameof(EmptyTitle));
        OnPropertyChanged(nameof(EmptyHint));
    }

    /// <summary>Asks the view to put the project name into editing.</summary>
    public event EventHandler? RenameRequested;

    partial void OnHasProjectChanged(bool value) => OnPropertyChanged(nameof(HasNoProject));

    partial void OnGroupNameChanged(string value) => OnPropertyChanged(nameof(HasGroup));

    partial void OnFilterChanged(string value) => Rebuild();

    partial void OnStatusFilterChanged(SessionStatusFilter value)
    {
        if (_loadingStatusFilter)
        {
            return;
        }
        if (_projects.Current is { } project && _settings is not null)
        {
            _settings.UpdateQuiet(s =>
            {
                s.Sidebar.ProjectStatusFilters ??= [];
                if (value == SessionStatusFilter.All)
                {
                    s.Sidebar.ProjectStatusFilters.Remove(project.Id);
                }
                else
                {
                    s.Sidebar.ProjectStatusFilters[project.Id] = value;
                }
            });
        }
        RequestRebuild();
    }

    [RelayCommand]
    private void SelectAllFilter() => StatusFilter = SessionStatusFilter.All;

    [RelayCommand]
    private void SelectWorkingFilter() => StatusFilter = SessionStatusFilter.Working;

    [RelayCommand]
    private void SelectCompletedFilter() => StatusFilter = SessionStatusFilter.Completed;

    [RelayCommand]
    private void ResetStatusFilter() => StatusFilter = SessionStatusFilter.All;

    partial void OnProjectNameChanged(string value)
    {
        OnPropertyChanged(nameof(HasGroup));
        if (!_updatingName && _projects.Current is { } project)
        {
            CommitProjectRename(project.Id, value);
        }
    }

    /// <summary>Normalizes single-line whitespace and renames the targeted project when non-empty and changed.</summary>
    public bool CommitProjectRename(string? projectId, string? draft)
    {
        if (string.IsNullOrEmpty(projectId))
        {
            return false;
        }
        var normalized = NormalizeProjectName(draft);
        if (normalized.Length == 0)
        {
            return false;
        }
        var target = _projects.Projects.FirstOrDefault(p => p.Id == projectId);
        if (target is null || ProjectLocation.IsOnRemoteHost(target) || string.Equals(target.Name, normalized, StringComparison.Ordinal))
        {
            return false;
        }
        _projects.RenameProject(projectId, normalized);
        return true;
    }

    /// <summary>Trims and collapses whitespace/newlines so pasted multi-line text stays a single clean project name.</summary>
    public static string NormalizeProjectName(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? ""
            : string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    public void Receive(RenameProjectRequested message)
    {
        if (!CanRenameProject)
        {
            return;
        }
        RenameRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Closing the right-panel subagent view folds every expanded sidebar subagent list back to its pill.</summary>
    public void Receive(SubagentPanelClosed message)
    {
        foreach (var list in _subagentLists.Values)
        {
            list.Collapse();
        }
    }

    private void OnProjectsChanged(object? sender, ProjectChangedEventArgs e)
    {
        if (e.Kind == ProjectChangeKind.Projects && e.PreviousPath is not null)
        {
            _gitProbeCache.TryRemove(e.PreviousPath, out _);
            if (e.Project?.Id is { Length: > 0 } relocatedId)
            {
                _pendingRelocatePreviousPaths[relocatedId] = e.PreviousPath;
            }
            if (e.Project?.Path is { Length: > 0 } nextPath)
            {
                _gitProbeCache.TryRemove(nextPath, out _);
            }
            if (e.Project?.Id == _gitCheckedProjectId)
            {
                _gitCheckedProjectPath = null;
            }
        }
        if (!_isActive)
        {
            if (e.Kind is not (ProjectChangeKind.Layout or ProjectChangeKind.GroupExpanded or ProjectChangeKind.Tunnels) && !_moving)
            {
                _dirty = true;
            }
            return;
        }
        // A session renames its item as it goes: the row is updated in place, so a rename being typed in another
        // row, or a drag, is not interrupted by a rebuild. With a filter the row may have to appear or go.
        if (e.Kind == ProjectChangeKind.ItemTitle && Filter.Trim().Length == 0 && e.Item is { } renamed
            && FindRowRecursive(renamed.Id) is { } row)
        {
            row.RefreshTitle();
            return;
        }
        // Another tab was clicked: only the highlight moves. The rows (and their views) stay, so a tab click does not
        // rebuild the whole list.
        if (e.Kind == ProjectChangeKind.Active)
        {
            RefreshActiveRows();
            return;
        }
        // Open files are tabs only (Rebuild skips them), so opening or closing a file never alters the sidebar rows.
        if (e.Kind == ProjectChangeKind.Items && e.Item?.Kind == ProjectItemKind.File)
        {
            RefreshActiveRows();
            return;
        }
        if (e.Kind is not (ProjectChangeKind.Layout or ProjectChangeKind.GroupExpanded or ProjectChangeKind.Tunnels) && !_moving)
        {
            Rebuild();
        }
    }

    private void RefreshActiveRows()
    {
        var active = _projects.Current?.ActiveItemId;
        foreach (var item in Items)
        {
            item.RefreshActiveRecursive(active);
        }
        foreach (var group in WorkspaceGroups)
        {
            group.RefreshActive();
        }
    }

    [RelayCommand]
    private Task NewProjectAsync() => _opener.PickAndAddProjectAsync();

    [RelayCommand]
    private Task RelocateProjectAsync() =>
        _projects.Current is { } project && ProjectLocation.IsOnThisComputer(project)
            ? _opener.PickAndRelocateProjectAsync(project.Id)
            : Task.CompletedTask;

    [RelayCommand]
    private async Task NewBranchWorkspaceAsync()
    {
        if (_workspaces is not null && _projects.Current is { } project)
        {
            await _workspaces.PromptAndCreateAsync(project);
        }
    }

    [RelayCommand]
    private void OpenWorkspaceCleanup() => _settingsNavigator?.OpenSettings("workspace-cleanup");

    public string ConvergenceTooltip => AppLangResources.Get(AppLangResourceKind.WorktreeConvergenceTip);
    public string FanOutTooltip => AppLangResources.Get(AppLangResourceKind.CollabFanOutTip);
    public bool CanDispatchFanOut => CanCreateWorkspace && _fanOut is not null;

    [RelayCommand]
    private async Task OpenFanOutDispatchAsync()
    {
        if (_fanOut is null || _projects.Current is not { } project) return;
        await _fanOut.PromptAndDispatchAsync(project);
    }

    [RelayCommand]
    private async Task OpenWorktreeConvergenceAsync()
    {
        if (_projects.Current is not { } project || _convergence is null || _dialogs is null || _git is null) return;
        await _dialogs.ShowWorktreeConvergenceAsync(
            project,
            _convergence,
            _git,
            _opener,
            openDiff: req => _workspace.OpenDiff(req),
            switchToWorkspace: wsId =>
            {
                var target = project.Items.FirstOrDefault(i => string.Equals(i.WorkspaceId, wsId, StringComparison.Ordinal));
                if (target is not null)
                {
                    ActivateOrFocusItem(target.Id);
                }
            },
            collab: _collab,
            telemetry: _telemetry,
            sessionStats: _sessionStats);
    }

    /// <summary>
    /// Saves a move the list already made in <see cref="Items"/>: the row now at <paramref name="newIndex"/> came from
    /// <paramref name="oldIndex"/>. The saved order follows the row's new neighbour, so it also holds while a filter hides rows.
    /// </summary>
    public void CommitMove(int oldIndex, int newIndex)
    {
        if (oldIndex == newIndex || oldIndex < 0 || newIndex < 0 || oldIndex >= _items.Count || newIndex >= _items.Count || _items.Count < 2)
        {
            return;
        }
        var project = _projects.Current;
        var down = newIndex > oldIndex;
        var movingRow = _flatItems.Count == _items.Count && !ReferenceEquals(_items[newIndex], _flatItems[newIndex])
            ? _items[oldIndex]
            : _items[newIndex];
        var anchorCandidate = _flatItems.Count == _items.Count && !ReferenceEquals(_items[newIndex], _flatItems[newIndex])
            ? _items[newIndex]
            : _items[down ? newIndex - 1 : newIndex + 1];

        if (project is null
            || StatusFilter != SessionStatusFilter.All
            || ProjectLocation.IsOnRemoteHost(project)
            || !movingRow.CanReorder
            || !anchorCandidate.IsTopLevel
            || movingRow.IsPinned != anchorCandidate.IsPinned)
        {
            // Revert any in-place mutation ReorderableList already applied to FlatItems.
            Rebuild();
            return;
        }

        // ReorderableList mutates its bound FlatItems collection in-place; mirror that move into Items before saving.
        if (_flatItems.Count == _items.Count && !ReferenceEquals(_items[newIndex], _flatItems[newIndex]))
        {
            _items.Move(oldIndex, newIndex);
        }
        var anchor = Items[down ? newIndex - 1 : newIndex + 1];
        _moving = true;
        try
        {
            _projects.MoveItem(Items[newIndex].Id, anchor.Id, after: down);
        }
        finally
        {
            _moving = false;
        }
        RefreshTopLevelOrderFlags();
        OnPropertyChanged(nameof(IsManualOrder));
    }

    /// <summary>Moves top-level item <paramref name="itemId"/> (with its children) right before or after <paramref name="anchorItemId"/>.</summary>
    public void MoveItemRelative(string itemId, string anchorItemId, bool after)
    {
        if (StatusFilter != SessionStatusFilter.All
            || string.IsNullOrEmpty(itemId)
            || string.IsNullOrEmpty(anchorItemId)
            || string.Equals(itemId, anchorItemId, StringComparison.Ordinal))
        {
            return;
        }
        _projects.MoveItem(itemId, anchorItemId, after);
    }

    /// <summary>Resets the current project back to automatic session ordering.</summary>
    [RelayCommand]
    private void ResetAutoOrder()
    {
        if (_projects.Current is { } project)
        {
            _projects.ResetItemOrder(project.Id);
        }
    }

    private void RefreshTopLevelOrderFlags()
    {
        var project = _projects.Current;
        if (project is null) return;
        ApplyTopLevelOrderFlags(project, Items, StatusFilter);
    }

    private static void ApplyTopLevelOrderFlags(Project project, IReadOnlyList<ItemRowViewModel> topLevelRows, SessionStatusFilter statusFilter)
    {
        var canReorder = !ProjectLocation.IsOnRemoteHost(project) && statusFilter == SessionStatusFilter.All;
        var isManual = project.ItemSortMode == ProjectItemSortMode.Manual;
        var tierGroups = new Dictionary<(string WorkspaceKey, bool IsPinned), List<ItemRowViewModel>>();

        foreach (var row in topLevelRows)
        {
            var isTopLevel = ProjectItemOrder.IsTopLevelSession(project, row.Item);
            if (!isTopLevel)
            {
                row.IsTopLevel = false;
                row.CanReorder = false;
                row.IsPinned = false;
                row.IsManualOrder = isManual;
                row.CanMoveToTop = false;
                row.CanMoveToBottom = false;
                MarkChildrenNotTopLevel(row);
                continue;
            }

            var isPinned = ProjectItemOrder.IsPinned(project, row.Id);
            row.IsTopLevel = true;
            row.CanReorder = canReorder;
            row.IsPinned = isPinned;
            row.IsManualOrder = isManual;

            var key = (row.Item.WorkspaceId ?? "", isPinned);
            if (!tierGroups.TryGetValue(key, out var list))
            {
                list = [];
                tierGroups[key] = list;
            }
            list.Add(row);

            MarkChildrenNotTopLevel(row);
        }

        foreach (var siblings in tierGroups.Values)
        {
            for (var i = 0; i < siblings.Count; i++)
            {
                siblings[i].CanMoveToTop = canReorder && i > 0;
                siblings[i].CanMoveToBottom = canReorder && i < siblings.Count - 1;
            }
        }
    }

    private static void MarkChildrenNotTopLevel(ItemRowViewModel parent)
    {
        foreach (var child in parent.SpawnedChildren)
        {
            child.IsTopLevel = false;
            child.CanReorder = false;
            child.IsPinned = false;
            child.IsManualOrder = false;
            child.CanMoveToTop = false;
            child.CanMoveToBottom = false;
            MarkChildrenNotTopLevel(child);
        }
    }

    private void Rebuild()
    {
        _dirty = false;
        var project = _projects.Current;
        var previousProjectId = ProjectId;
        if (!string.Equals(previousProjectId, project?.Id, StringComparison.Ordinal))
        {
            LastProjectSwitchDirection = ProjectSwitchMotion.ResolveDirection(_projects, previousProjectId, project?.Id);
            _workspacePathIssues.Clear();
            var savedFilter = project is not null
                && _settings?.Current.Sidebar.ProjectStatusFilters is { } savedFilters
                && savedFilters.TryGetValue(project.Id, out var storedFilter)
                ? storedFilter
                : SessionStatusFilter.All;
            _loadingStatusFilter = true;
            try
            {
                StatusFilter = savedFilter;
            }
            finally
            {
                _loadingStatusFilter = false;
            }
            if (project is not null && ProjectLocation.IsOnThisComputer(project)
                && _gitProbeCache.TryGetValue(project.Path, out var cachedGit))
            {
                IsProjectPathMissing = !cachedGit.PathExists;
                IsGitProject = cachedGit.IsGit;
                DefaultBranchName = cachedGit.Branch;
            }
            else
            {
                IsProjectPathMissing = false;
            }
        }
        HasProject = project is not null;
        ProjectId = project?.Id;
        CanRenameProject = project is not null && !ProjectLocation.IsOnRemoteHost(project);
        _updatingName = true;
        ProjectName = project?.Name ?? "";
        _updatingName = false;
        ProjectPath = project?.Path ?? "";
        var activeSandboxProfile = project is not null && _sandboxes?.IsSandboxed(project) == true
            ? _sandboxes.ResolveProfile(project)
            : null;
        HasProjectSandbox = activeSandboxProfile is not null;
        CanManageRunConfigs = project is not null && ProjectLocation.IsOnThisComputer(project);
        var runConfigCount = project?.RunConfigurations.Count ?? 0;
        RunConfigsBadge = runConfigCount > 0
            ? RunConfigs.RunConfigText.Get($"运行 · {runConfigCount}", $"Run · {runConfigCount}")
            : RunConfigs.RunConfigText.Get("运行 / 测试", "Run / Test");
        OnPropertyChanged(nameof(ShowProjectPills));
        if (activeSandboxProfile is not null && project is not null)
        {
            var modeTag = project.Sandbox?.WorktreeMode == Octopus.Core.Sandboxes.SandboxWorktreeMode.PerWorktree
                ? SandboxText.Get("1-Worktree-1-沙盒", "Per-Worktree")
                : SandboxText.Get("项目共享", "Shared");
            ProjectSandboxBadge = $"{SandboxText.ProviderName(activeSandboxProfile.ProviderKind)} · {modeTag}";
        }
        else
        {
            ProjectSandboxBadge = "";
        }
        var group = _projects.Groups.FirstOrDefault(g => g.Id == project?.GroupId);
        GroupName = group?.Name ?? "";
        IsGroupMerged = project is not null
            && group is { MergeWorkspaces: true }
            && ProjectLocation.IsOnThisComputer(project)
            && _projects.Projects.Any(p => p.Id != project.Id && p.GroupId == group.Id && ProjectLocation.IsOnThisComputer(p));
        var nextItems = new List<ItemRowViewModel>();
        var nextWorkspaceGroups = new List<WorkspaceGroupViewModel>();
        // Restore worktree grouping on remote hosts too (design/29 D6) while keeping local behavior intact.
        HasWorkspaces = project is not null && project.Workspaces.Count > 0;
        _rootBuckets.Clear();
        _rootHasWaiting.Clear();
        _rootCompletedAt.Clear();
        var allCount = 0;
        var workingCount = 0;
        var completedCount = 0;
        var hasWaiting = false;
        if (project is not null)
        {
            var filter = Filter.Trim();
            Dictionary<string, ItemRowViewModel> rowsById = [with(StringComparer.Ordinal)];
            var orderedRows = new List<ItemRowViewModel>();

            var sessionItems = ProjectLocation.IsOnRemoteHost(project)
                ? project.Items.Where(ProjectItemOrder.IsSession)
                : ProjectItemOrder.OrderSessionItems(project);
            foreach (var item in sessionItems)
            {
                var itemWs = item.WorkspaceId is { } wid ? _projects.FindWorkspace(project, wid) : null;
                var isDelegatedDeviceWs = itemWs is not null && itemWs.IsOnOtherDevice();
                var row = new ItemRowViewModel(
                    item,
                    SubtitleOf(project, item),
                    item.Id == project.ActiveItemId,
                    r => ActivateOrFocusItem(r.Id),
                    (r, title) => _projects.RenameItem(r.Id, title),
                    r => _workspace.RestartItemAsync(r.Id),
                    r => _workspace.MoveToNewGroup(r.Id),
                    r => _workspace.CloseItemAsync(r.Id),
                    (id, expanded) => _childrenCollapsed[id] = !expanded,
                    setPinned: (r, pinned) => _projects.SetItemPinned(r.Id, pinned),
                    moveToTop: r => _projects.MoveItemToEdge(r.Id, toTop: true),
                    moveToBottom: r => _projects.MoveItemToEdge(r.Id, toTop: false),
                    resetAutoOrder: () => _projects.ResetItemOrder(project.Id),
                    fetchBackWorkspace: isDelegatedDeviceWs && _workspaces is not null && itemWs!.Device?.Missing != true
                        ? () => _workspaces.FetchBackFromDeviceAsync(project, itemWs)
                        : null,
                    removeWorkspace: itemWs is not null && IsDelegatedWorkspace(itemWs) && _workspaces is not null
                        ? () => _workspaces.RemoveWithConfirmAsync(project, itemWs)
                        : null,
                    openInNewWindow: _detachedWindows is not null ? r => _detachedWindows.OpenProjectItem(r.Id) : null,
                    revealDirectory: _fileOpener is not null ? path => _fileOpener.Reveal(path) : null,
                    copyText: CopyTextToClipboard);
                row.IsDetachedWindow = _detachedWindows?.IsDetached(Windows.DetachedWindowKeys.ForItem(item.Id)) == true;
                ApplyWorkingDirectory(project, item, itemWs, row);
                row.IsChildrenExpanded = !_childrenCollapsed.GetValueOrDefault(item.Id, false);
                row.Show(_activity.Of(item.Id));
                row.Subagents = _subagentLists.GetValueOrDefault(item.Id);
                rowsById[item.Id] = row;
                orderedRows.Add(row);
            }

            // Delegates this project's sessions started in other projects (on another computer, usually) are nested
            // under their parent here too, with the computer's name; clicking one switches to it.
            foreach (var other in _projects.Projects)
            {
                if (ReferenceEquals(other, project)) continue;
                foreach (var child in other.Items)
                {
                    if (child.Kind != ProjectItemKind.Agent || child.ParentItemId is not { } parentId || !rowsById.ContainsKey(parentId)) continue;
                    var ghost = new ItemRowViewModel(
                        child,
                        SubtitleOf(other, child),
                        false,
                        r => ActivateOrFocusItem(r.Id),
                        (r, title) => _projects.RenameItem(r.Id, title),
                        r => _workspace.RestartItemAsync(r.Id),
                        r => _workspace.MoveToNewGroup(r.Id),
                        r => _workspace.CloseItemAsync(r.Id),
                        openInNewWindow: _detachedWindows is not null ? r => _detachedWindows.OpenProjectItem(r.Id) : null,
                        revealDirectory: _fileOpener is not null ? path => _fileOpener.Reveal(path) : null,
                        copyText: CopyTextToClipboard);
                    ghost.IsDetachedWindow = _detachedWindows?.IsDetached(Windows.DetachedWindowKeys.ForItem(child.Id)) == true;
                    var host = _collab?.HostNameOf(child.Id) ?? other.Name;
                    var isCloud = other.RemoteHost is { Length: > 0 } rh && IsCloudHost(rh);
                    ghost.HostBadge = host;
                    ghost.IsCloudHost = isCloud;
                    ghost.HostBadgeTip = AppLangResources.Format(AppLangResourceKind.SidebarCollabRunsOnHostTip, host);
                    var ghostWs = child.WorkspaceId is { } cwid ? _projects.FindWorkspace(other, cwid) : null;
                    if (ghostWs is not null)
                    {
                        ghost.ShortBranchLabel = ghostWs.ShortBranchName;
                        ghost.FullBranchTip = ghostWs.DisplayName;
                    }
                    ApplyWorkingDirectory(other, child, ghostWs, ghost);
                    ghost.Show(_activity.Of(child.Id));
                    rowsById[parentId].AddSpawnedChild(ghost);
                }
            }

            // Build the full parent-child tree BEFORE applying StatusFilter so hierarchies are never orphaned.
            HashSet<string> nestedWorkspaceIds = [with(StringComparer.Ordinal)];
            var allTopLevel = new List<ItemRowViewModel>();
            foreach (var row in orderedRows)
            {
                var nested = !string.IsNullOrEmpty(row.Item.ParentItemId)
                    && rowsById.TryGetValue(row.Item.ParentItemId, out var parentRow)
                    && !ReferenceEquals(parentRow, row);
                var itemWs = row.Item.WorkspaceId is { } wid ? _projects.FindWorkspace(project, wid) : null;
                var insideDedicatedWorktreeGroup = HasWorkspaces
                    && !nested
                    && itemWs is not null
                    && !IsArchivedDelegatedWorkspace(project, itemWs);
                ApplyPerspectiveToRow(project, row.Item, itemWs, row, insideWorktreeGroup: insideDedicatedWorktreeGroup, isNestedUnderParent: nested);
                if (nested)
                {
                    if (row.Item.WorkspaceId is { Length: > 0 } nwid) nestedWorkspaceIds.Add(nwid);
                    rowsById[row.Item.ParentItemId!].AddSpawnedChild(row);
                }
                else
                {
                    allTopLevel.Add(row);
                }
            }

            // Running delegates first; the rest keep the order they were started in.
            foreach (var top in allTopLevel)
            {
                top.SortChildrenRunningFirst();
            }

            // Classify each top-level tree into All / Working / Completed and compute counts.
            allCount = allTopLevel.Count;
            var statusFiltered = new List<(ItemRowViewModel Row, int Index, bool Waiting, DateTimeOffset? CompletedAt)>(allTopLevel.Count);
            for (var i = 0; i < allTopLevel.Count; i++)
            {
                var top = allTopLevel[i];
                var (bucket, treeWaiting, maxCompletedAt) = ClassifyTree(top);
                _rootBuckets[top.Id] = bucket;
                if (treeWaiting)
                {
                    _rootHasWaiting.Add(top.Id);
                    hasWaiting = true;
                }
                _rootCompletedAt[top.Id] = maxCompletedAt;

                if (bucket == SessionStatusFilter.Working) workingCount++;
                else if (bucket == SessionStatusFilter.Completed) completedCount++;

                var include = StatusFilter switch
                {
                    SessionStatusFilter.Working => bucket == SessionStatusFilter.Working,
                    SessionStatusFilter.Completed => bucket == SessionStatusFilter.Completed,
                    _ => true,
                };
                if (!include) continue;

                statusFiltered.Add((top, i, treeWaiting, maxCompletedAt));
            }

            if (StatusFilter == SessionStatusFilter.Working)
            {
                statusFiltered.Sort((a, b) =>
                {
                    var waitCmp = b.Waiting.CompareTo(a.Waiting);
                    return waitCmp != 0 ? waitCmp : a.Index.CompareTo(b.Index);
                });
            }
            else if (StatusFilter == SessionStatusFilter.Completed)
            {
                statusFiltered.Sort((a, b) =>
                {
                    var hasA = a.CompletedAt.HasValue;
                    var hasB = b.CompletedAt.HasValue;
                    if (hasA != hasB) return hasA ? -1 : 1;
                    if (hasA && hasB)
                    {
                        var cmp = b.CompletedAt!.Value.CompareTo(a.CompletedAt!.Value);
                        if (cmp != 0) return cmp;
                    }
                    return a.Index.CompareTo(b.Index);
                });
            }

            foreach (var entry in statusFiltered)
            {
                if (filter.Length == 0)
                {
                    nextItems.Add(entry.Row);
                }
                else
                {
                    EmitTextFilteredRows(project, entry.Row, filter, nextItems);
                }
            }

            ApplyTopLevelOrderFlags(project, nextItems, StatusFilter);

            if (_collab is not null)
            {
                foreach (var top in nextItems)
                {
                    ApplyCollabBadgeRecursive(top);
                }
            }

            if (HasWorkspaces)
            {
                BuildWorkspaceGroups(project, filter, nextItems, nestedWorkspaceIds, nextWorkspaceGroups);
            }
        }
        AllCount = allCount;
        WorkingCount = workingCount;
        CompletedCount = completedCount;
        HasWaiting = hasWaiting;
        if (_items.Count > 0 || nextItems.Count > 0)
        {
            _items.ReplaceAll(nextItems);
        }
        var nextFlatItems = HasWorkspaces ? [] : nextItems;
        if (_flatItems.Count > 0 || nextFlatItems.Count > 0)
        {
            _flatItems.ReplaceAll(nextFlatItems);
        }
        if (_workspaceGroups.Count > 0 || nextWorkspaceGroups.Count > 0)
        {
            _workspaceGroups.ReplaceAll(nextWorkspaceGroups);
        }
        OnPropertyChanged(nameof(NoItems));
        OnPropertyChanged(nameof(ShowFilteredEmptyState));
        OnPropertyChanged(nameof(FilteredEmptyMessage));
        OnPropertyChanged(nameof(IsManualOrder));
        OnPropertyChanged(nameof(CanCreateWorkspace));
        OnPropertyChanged(nameof(CanDispatchFanOut));
        OnPropertyChanged(nameof(SectionHeaderText));
        NotifyDeviceState();
        // Lists of items that are gone (closed, or another project's) go with them; a project switch builds them anew.
        foreach (var id in _subagentLists.Keys.Where(id => _projects.FindItem(id) is null).ToList())
        {
            _subagentLists.Remove(id);
        }

        if (project?.Id != _gitCheckedProjectId
            || !string.Equals(project?.Path, _gitCheckedProjectPath, StringComparison.Ordinal))
        {
            _gitCheckedProjectId = project?.Id;
            _gitCheckedProjectPath = project?.Path;
            _ = RefreshGitStateAsync(project);
        }
    }

    private void BuildWorkspaceGroups(
        Project project,
        string filter,
        List<ItemRowViewModel> items,
        HashSet<string> nestedWorkspaceIds,
        List<WorkspaceGroupViewModel> target)
    {
        var hideEmptyGroups = StatusFilter != SessionStatusFilter.All;
        var isLocalProject = ProjectLocation.IsOnThisComputer(project);
        var home = _workspaces?.HomeDirectory;
        var defaultTitle = string.IsNullOrWhiteSpace(DefaultBranchName)
            ? AppLangResources.Get(AppLangResourceKind.WorkspaceDefaultName)
            : AppLangResources.Format(AppLangResourceKind.WorkspaceDefaultWithBranch, DefaultBranchName);
        var defaultItems = items.Where(r => string.IsNullOrEmpty(r.Item.WorkspaceId)).ToList();
        var defaultExpanded = !_defaultCollapsed.GetValueOrDefault(project.Id, false);
        if (!hideEmptyGroups || defaultItems.Count > 0)
        {
            target.Add(new WorkspaceGroupViewModel(
                workspace: null,
                displayName: defaultTitle,
                fullPath: project.Path,
                shortPath: isLocalProject ? WorkspacePaths.FormatHomePath(project.Path, home) : project.Path,
                isExpanded: defaultExpanded,
                items: defaultItems,
                onCollapsedChanged: (_, collapsed) => _defaultCollapsed[project.Id] = collapsed,
                reveal: g => _fileOpener?.Reveal(g.FullPath),
                hasSandbox: isLocalProject && _sandboxes?.IsSandboxed(project, null) == true,
                startSandbox: isLocalProject && _sandboxes is not null ? _ => _sandboxes.EnsureRunningAsync(project, null) : null,
                stopSandbox: isLocalProject && _sandboxes is not null ? _ => _sandboxes.StopAsync(project, null) : null,
                resetSandbox: isLocalProject && _sandboxes is not null ? _ => _sandboxes.ResetAsync(project, null) : null,
                openUrl: url => _fileOpener?.OpenUrl(url),
                viewSandboxLogs: isLocalProject && _sandboxes is not null ? _ => ShowSandboxLogsAsync(project, null) : null,
                sandboxStateOverride: isLocalProject ? project.Sandbox?.SharedState : null,
                sandboxPortsOverride: isLocalProject ? project.Sandbox?.SharedPortMappings : null,
                pushBranch: isLocalProject && _git is not null ? _ => PushSandboxBranchAsync(project, null) : null,
                isPathMissing: isLocalProject && IsProjectPathMissing));
        }

        var archivedDelegatedItems = new List<ItemRowViewModel>();
        var archivedDelegatedCount = 0;

        foreach (var ws in project.Workspaces)
        {
            var groupItems = items.Where(r => r.Item.WorkspaceId == ws.Id).ToList();

            // Track 2 (design/29 §4.1): on the initiator, delegated worktrees stay with their parent session
            // instead of spawning empty or duplicate "collab/agy..." groups at the bottom.
            if (isLocalProject && IsArchivedDelegatedWorkspace(project, ws))
            {
                if (groupItems.Count == 0 && nestedWorkspaceIds.Contains(ws.Id))
                {
                    continue;
                }
                if (groupItems.Count > 0)
                {
                    archivedDelegatedItems.AddRange(groupItems);
                    archivedDelegatedCount++;
                    continue;
                }
            }

            if (hideEmptyGroups && groupItems.Count == 0)
            {
                continue;
            }

            if (filter.Length > 0
                && groupItems.Count == 0
                && !ws.DisplayName.Contains(filter, StringComparison.OrdinalIgnoreCase)
                && (ws.Task?.Key is null || !ws.Task.Key.Contains(filter, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            // Executor / Remote-host view (design/29 §6.1): show a clickable handoff row for workspaces already claimed by a local project.
            var claimed = !isLocalProject && project.RemoteHost is { Length: > 0 } remoteHostId
                ? _remoteProjects?.FindClaimedLocalWorkspace(remoteHostId, ws.Id)
                : null;
            if (claimed is { } claimedTarget)
            {
                target.Add(new WorkspaceGroupViewModel(
                    workspace: ws,
                    displayName: ws.ShortBranchName,
                    fullPath: ws.Path,
                    shortPath: ws.Path,
                    isExpanded: false,
                    items: [],
                    onCollapsedChanged: (_, _) => { },
                    reveal: _ => { },
                    claimedByProjectName: claimedTarget.Project.Name,
                    jumpToClaimed: () => JumpToClaimedWorkspace(claimedTarget.Project, claimedTarget.Workspace)));
                continue;
            }

            var onDevice = ws.IsOnOtherDevice();
            var isDeviceCloud = onDevice && (ws.Device!.IsCloud || IsCloudHost(ws.Device.HostId));
            var sandboxes = onDevice || !isLocalProject ? null : _sandboxes;

            // Executor provenance on group header (only when origin != currently viewed device).
            var (viewDevId, viewDevName) = ResolveViewingDevice(project);
            var groupOrigin = !onDevice
                && !string.IsNullOrWhiteSpace(ws.OriginDeviceName)
                && !CollabOrigin.IsSameDevice(ws.OriginDeviceId, ws.OriginDeviceName, viewDevId, viewDevName)
                ? ws.OriginDeviceName
                : null;
            if (groupOrigin is not null)
            {
                // Avoid repeating "来自 <device>" on every session inside an external delegated group.
                foreach (var row in groupItems)
                {
                    row.OriginText = null;
                    row.OriginTip = null;
                }
            }

            var syncBadge = FormatWorkspaceSyncBadge(ws);
            target.Add(new WorkspaceGroupViewModel(
                workspace: ws,
                displayName: ws.DisplayName,
                fullPath: ws.Path,
                shortPath: onDevice ? $"{ws.Device!.HostName}: {ws.Path}" : isLocalProject ? WorkspacePaths.FormatHomePath(ws.Path, home) : ws.Path,
                isExpanded: !ws.IsCollapsed,
                items: groupItems,
                onCollapsedChanged: (g, collapsed) =>
                {
                    if (g.Workspace is not null) _projects.SetWorkspaceCollapsed(project, g.Workspace.Id, collapsed);
                },
                reveal: g => _fileOpener?.Reveal(g.FullPath),
                openTask: g =>
                {
                    if (!string.IsNullOrWhiteSpace(g.TaskUrl)) _fileOpener?.OpenUrl(g.TaskUrl);
                },
                remove: isLocalProject && _workspaces is not null
                    ? g => g.Workspace is not null ? _workspaces.RemoveWithConfirmAsync(project, g.Workspace) : Task.CompletedTask
                    : null,
                togglePin: isLocalProject ? (g, pinned) => ToggleWorkspacePin(project, g, pinned) : null,
                hasSandbox: sandboxes?.IsSandboxed(project, ws) == true || (isLocalProject && ws.Sandbox is not null),
                startSandbox: sandboxes is not null
                    ? g => g.Workspace is not null ? sandboxes.EnsureRunningAsync(project, g.Workspace) : Task.CompletedTask
                    : null,
                stopSandbox: sandboxes is not null
                    ? g => g.Workspace is not null ? sandboxes.StopAsync(project, g.Workspace) : Task.CompletedTask
                    : null,
                resetSandbox: sandboxes is not null
                    ? g => g.Workspace is not null ? sandboxes.ResetAsync(project, g.Workspace) : Task.CompletedTask
                    : null,
                openUrl: url => _fileOpener?.OpenUrl(url),
                viewSandboxLogs: sandboxes is not null
                    ? g => ShowSandboxLogsAsync(project, g.Workspace)
                    : null,
                pushBranch: isLocalProject && _git is not null && !onDevice
                    ? g => PushSandboxBranchAsync(project, g.Workspace)
                    : null,
                fetchBack: isLocalProject && onDevice && _workspaces is not null
                    ? g => g.Workspace is not null ? _workspaces.FetchBackFromDeviceAsync(project, g.Workspace) : Task.CompletedTask
                    : null,
                pathIssue: onDevice || !isLocalProject ? WorkspacePathIssue.None : _workspacePathIssues.GetValueOrDefault(ws.Id, WorkspacePathIssue.None),
                isDeviceCloud: isDeviceCloud,
                originDeviceName: groupOrigin,
                syncBadgeText: syncBadge));
        }

        if (archivedDelegatedItems.Count > 0)
        {
            var archiveTitle = AppLangResources.Format(AppLangResourceKind.WorkspaceDelegatedArchiveTitle, archivedDelegatedCount);
            var archiveExpanded = !_archiveCollapsed.GetValueOrDefault(project.Id, false);
            target.Add(new WorkspaceGroupViewModel(
                workspace: null,
                displayName: archiveTitle,
                fullPath: project.Path,
                shortPath: AppLangResources.Get(AppLangResourceKind.WorkspaceDelegatedArchiveHint),
                isExpanded: archiveExpanded,
                items: archivedDelegatedItems,
                onCollapsedChanged: (_, collapsed) => _archiveCollapsed[project.Id] = collapsed,
                reveal: _ => { },
                isDelegatedArchive: true));
        }
    }

    private void JumpToClaimedWorkspace(Project localProject, ProjectWorkspace localWorkspace)
    {
        _projects.SetActiveDevice(DeviceKeys.Local);
        _projects.SetCurrent(localProject.Id);
        var targetItem = localProject.Items.FirstOrDefault(i => i.WorkspaceId == localWorkspace.Id && ProjectItemOrder.IsSession(i));
        if (targetItem is not null)
        {
            ActivateOrFocusItem(targetItem.Id);
        }
    }

    private void ToggleWorkspacePin(Project project, WorkspaceGroupViewModel group, bool pinned)
    {
        if (group.Workspace is not null) _projects.SetWorkspacePinned(project, group.Workspace.Id, pinned);
    }

    private static bool IsDelegatedWorkspace(ProjectWorkspace ws) =>
        ws.IsDelegated || ws.Branch.StartsWith("collab/", StringComparison.OrdinalIgnoreCase);

    private bool IsArchivedDelegatedWorkspace(Project project, ProjectWorkspace ws) =>
        ProjectLocation.IsOnThisComputer(project) && IsDelegatedWorkspace(ws);

    private bool IsCloudHost(string? hostId) =>
        !string.IsNullOrWhiteSpace(hostId)
        && (_remoteRuntime?.IsCloudHost(hostId) == true || _remoteProjects?.IsCloudHost(hostId) == true);

    private (string? DeviceId, string? DeviceName) ResolveViewingDevice(Project project)
    {
        if (ProjectLocation.IsOnRemoteHost(project) && project.RemoteHost is { Length: > 0 } hostId)
        {
            return (hostId, _remoteRuntime?.HostName(hostId) ?? hostId);
        }
        var localName = _settings?.Current.Remote.DeviceName is { Length: > 0 } named && !string.IsNullOrWhiteSpace(named)
            ? named.Trim()
            : Environment.MachineName;
        return (_remoteRuntime?.LocalDeviceId, localName);
    }

    private static string? FormatWorkspaceSyncBadge(ProjectWorkspace ws)
    {
        if (ws.Device?.Missing == true || ws.SyncState == WorkspaceSyncState.RemoteMissing)
        {
            return AppLangResources.Get(AppLangResourceKind.WorkspaceSyncRemovedRemotely);
        }
        return ws.SyncState switch
        {
            WorkspaceSyncState.Preparing => AppLangResources.Get(AppLangResourceKind.WorkspaceSyncPreparing),
            WorkspaceSyncState.Unfetched => AppLangResources.Get(AppLangResourceKind.WorkspaceSyncUnfetched),
            WorkspaceSyncState.Fetched => AppLangResources.Get(AppLangResourceKind.WorkspaceSyncFetched),
            WorkspaceSyncState.Conflict => AppLangResources.Get(AppLangResourceKind.WorkspaceSyncConflict),
            WorkspaceSyncState.Merged => AppLangResources.Get(AppLangResourceKind.WorkspaceSyncMerged),
            _ => null,
        };
    }

    private Task ShowSandboxLogsAsync(Project project, ProjectWorkspace? workspace)
    {
        if (_sandboxes is null) return Task.CompletedTask;
        if (Composition.AppHost.Services.GetService(typeof(IDialogService)) is not IDialogService dialogs)
        {
            return Task.CompletedTask;
        }
        var label = workspace is not null ? workspace.DisplayName : project.Name;
        var title = SandboxText.Get($"沙盒日志 · {label}", $"Sandbox Logs · {label}");
        return dialogs.ShowSandboxLogsAsync(title, () => _sandboxes.GetLogsAsync(project, workspace));
    }

    private async Task PushSandboxBranchAsync(Project project, ProjectWorkspace? workspace)
    {
        if (_git is null) return;
        if (Composition.AppHost.Services.GetService(typeof(IDialogService)) is not IDialogService dialogs)
        {
            return;
        }

        var path = workspace?.Path ?? project.Path;
        var status = await _git.GetStatusAsync(path);
        var branchName = status?.Branch ?? workspace?.Branch ?? "HEAD";
        var dirtyCount = status?.Changes.Count ?? 0;
        var dirtyWarning = dirtyCount > 0
            ? SandboxText.Get(
                $"\n\n注意：当前工作区还有 {dirtyCount} 个未提交改动（仅已提交的 Commit 会被推送）。",
                $"\n\nNote: {dirtyCount} uncommitted change(s) exist (only committed changes will be pushed).")
            : "";

        var confirmed = await dialogs.ConfirmAsync(
            SandboxText.Get($"推送分支 {branchName}", $"Push branch {branchName}"),
            SandboxText.Get(
                $"即将使用宿主机 Git 凭据将沙盒工作区分支「{branchName}」推送到远端仓库。容器本身不会接触您的 ~/.ssh 或 Git 凭据。{dirtyWarning}",
                $"Push sandbox branch '{branchName}' to remote using host Git credentials. The sandbox container never accesses your ~/.ssh or Git credentials.{dirtyWarning}"),
            SandboxText.Get("确认推送", "Push"));
        if (!confirmed)
        {
            return;
        }

        var result = await _git.PushAsync(path);
        var summary = result.Succeeded
            ? SandboxText.Get($"已成功推送分支「{branchName}」。", $"Successfully pushed branch '{branchName}'.")
            : SandboxText.Get($"推送失败：{result.Error}", $"Push failed: {result.Error}");
        await dialogs.ConfirmAsync(
            SandboxText.Get("推送结果", "Push Result"),
            summary,
            SandboxText.Get("确定", "OK"));
    }

    private async Task RefreshGitStateAsync(Project? project)
    {
        var version = ++_gitCheckVersion;
        if (project is null || !ProjectLocation.IsOnThisComputer(project) || string.IsNullOrWhiteSpace(project.Path))
        {
            IsProjectPathMissing = false;
            _workspacePathIssues.Clear();
            IsGitProject = false;
            DefaultBranchName = null;
            return;
        }
        var projectPath = project.Path;
        var workspaceSnapshots = project.Workspaces.Where(w => !w.IsOnOtherDevice()).Select(w => (w.Id, w.Path)).ToList();
        var checkGit = _git is not null;
        var pendingPreviousPath = _pendingRelocatePreviousPaths.TryRemove(project.Id, out var prevPath) ? prevPath : null;

        static Dictionary<string, WorkspacePathIssue> ProbeWorkspaces(
            IReadOnlyList<(string Id, string Path)> snapshots,
            string? repoProjectPath)
        {
            Dictionary<string, WorkspacePathIssue> issues = [with(StringComparer.Ordinal)];
            foreach (var (id, wsPath) in snapshots)
            {
                var issue = WorktreeHealth.Check(wsPath, repoProjectPath);
                if (issue != WorkspacePathIssue.None)
                {
                    issues[id] = issue;
                }
            }
            return issues;
        }

        // Fast, zero-subprocess folder + .git/HEAD + linked-worktree probe off the UI thread.
        var (pathExists, isGit, branch, wsIssues) = await Task.Run(() =>
        {
            var (exists, gitFound, gitBranch) = checkGit
                ? ProbeGitHeadFast(projectPath)
                : (Directory.Exists(projectPath), false, null);
            var issues = ProbeWorkspaces(workspaceSnapshots, gitFound ? projectPath : null);
            return (exists, gitFound, gitBranch, issues);
        }).ConfigureAwait(false);
        if (version != _gitCheckVersion) return;

        // After relocating a git project, repair linked worktrees non-destructively before finalizing UI badges.
        if (isGit && _git is not null && pendingPreviousPath is not null)
        {
            await WorktreeHealth.RepairAfterRelocateAsync(_git, project, pendingPreviousPath).ConfigureAwait(false);
            if (version != _gitCheckVersion) return;
            wsIssues = await Task.Run(() => ProbeWorkspaces(workspaceSnapshots, projectPath)).ConfigureAwait(false);
            if (version != _gitCheckVersion) return;
        }

        _gitProbeCache[projectPath] = (pathExists, isGit, branch);

        UiContext.PostToUi(() =>
        {
            if (version != _gitCheckVersion) return;
            var branchChanged = DefaultBranchName != branch;
            var missingChanged = IsProjectPathMissing != !pathExists || !WorkspaceIssuesEqual(_workspacePathIssues, wsIssues);
            IsProjectPathMissing = !pathExists;
            _workspacePathIssues = wsIssues;
            IsGitProject = isGit;
            DefaultBranchName = branch;
            if ((branchChanged || missingChanged) && HasWorkspaces && _isActive) Rebuild();
        });
        if (isGit && _workspaces is not null)
        {
            if (WorkspaceSyncDelay > TimeSpan.Zero)
            {
                await Task.Delay(WorkspaceSyncDelay).ConfigureAwait(false);
                if (version != _gitCheckVersion) return;
            }
            await _workspaces.SyncAsync(project).ConfigureAwait(false);
            if (version != _gitCheckVersion) return;

            // Re-probe after sync in case SyncAsync repaired a broken worktree link.
            var postSyncSnapshots = project.Workspaces.Where(w => !w.IsOnOtherDevice()).Select(w => (w.Id, w.Path)).ToList();
            var postSyncIssues = await Task.Run(() => ProbeWorkspaces(postSyncSnapshots, projectPath)).ConfigureAwait(false);
            if (version != _gitCheckVersion) return;
            UiContext.PostToUi(() =>
            {
                if (version != _gitCheckVersion) return;
                if (!WorkspaceIssuesEqual(_workspacePathIssues, postSyncIssues))
                {
                    _workspacePathIssues = postSyncIssues;
                    if (HasWorkspaces && _isActive) Rebuild();
                }
            });
        }
    }

    private static bool WorkspaceIssuesEqual(
        Dictionary<string, WorkspacePathIssue> a,
        Dictionary<string, WorkspacePathIssue> b)
    {
        if (a.Count != b.Count) return false;
        foreach (var (key, value) in a)
        {
            if (!b.TryGetValue(key, out var other) || other != value) return false;
        }
        return true;
    }

    private static (bool PathExists, bool IsGit, string? Branch) ProbeGitHeadFast(string projectPath)
    {
        try
        {
            if (!Directory.Exists(projectPath))
            {
                return (false, false, null);
            }
            var dir = new DirectoryInfo(projectPath);
            while (dir is not null)
            {
                var dotGitPath = Path.Combine(dir.FullName, ".git");
                string? gitDir = null;
                if (Directory.Exists(dotGitPath))
                {
                    gitDir = dotGitPath;
                }
                else if (File.Exists(dotGitPath))
                {
                    var line = File.ReadLines(dotGitPath).FirstOrDefault()?.Trim();
                    const string prefix = "gitdir:";
                    if (line is not null && line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        var target = line[prefix.Length..].Trim();
                        gitDir = Path.IsPathRooted(target) ? target : Path.GetFullPath(Path.Combine(dir.FullName, target));
                    }
                }
                if (gitDir is not null)
                {
                    var headPath = Path.Combine(gitDir, "HEAD");
                    string? branch = null;
                    if (File.Exists(headPath))
                    {
                        var head = File.ReadAllText(headPath).Trim();
                        const string refPrefix = "ref: refs/heads/";
                        if (head.StartsWith(refPrefix, StringComparison.Ordinal))
                        {
                            branch = head[refPrefix.Length..].Trim();
                        }
                        else if (head.StartsWith("ref:", StringComparison.Ordinal))
                        {
                            var refName = head[4..].Trim();
                            var slash = refName.LastIndexOf('/');
                            branch = slash >= 0 ? refName[(slash + 1)..] : refName;
                        }
                        else if (head.Length >= 7)
                        {
                            branch = head[..7];
                        }
                    }
                    return (true, true, string.IsNullOrWhiteSpace(branch) ? null : branch);
                }
                dir = dir.Parent;
            }
            return (true, false, null);
        }
        catch
        {
            // Fall through as non-git if directory cannot be read.
        }
        return (Directory.Exists(projectPath), false, null);
    }

    /// <summary>Creates, updates or drops the subagent list of an item, and hands it to the item's row.</summary>
    private void SyncSubagents(string itemId)
    {
        var runs = _subagents!.Of(itemId);
        if (!_subagentLists.TryGetValue(itemId, out var list))
        {
            if (runs.Count == 0)
            {
                return;
            }
            list = new SubagentListViewModel(
                () => ActivateOrFocusItem(itemId),
                subId => WeakReferenceMessenger.Default.Send(new FocusSubagentRequested(itemId, subId)));
            _subagentLists[itemId] = list;
        }
        list.Sync(runs, DateTimeOffset.Now);
        if (FindRowRecursive(itemId) is { } row)
        {
            row.Subagents = list;
        }
    }

    private void ActivateOrFocusItem(string itemId)
    {
        if (_detachedWindows?.FocusIfOpen(Windows.DetachedWindowKeys.ForItem(itemId)) == true)
        {
            return;
        }
        _projects.ActivateItem(itemId);
    }

    private ItemRowViewModel? FindRowRecursive(string itemId)
    {
        foreach (var row in Items)
        {
            if (row.FindRecursive(itemId) is { } found) return found;
        }
        return null;
    }

    private void UpdateActivityRecursive(string itemId)
    {
        foreach (var top in Items)
        {
            if (top.FindRecursive(itemId) is { } row)
            {
                row.Show(_activity.Of(itemId));
                if (!ReferenceEquals(row, top) && top.HasSpawnedChildren)
                {
                    top.RefreshWaitingChild();
                }
                return;
            }
        }
    }

    private static (SessionStatusFilter Bucket, bool HasWaiting, DateTimeOffset? MaxCompletedAt) ClassifyTree(ItemRowViewModel root)
    {
        var working = false;
        var waiting = false;
        var completed = false;
        DateTimeOffset? maxCompletedAt = null;

        void Visit(ItemRowViewModel node)
        {
            if (node.IsWaiting)
            {
                waiting = true;
                working = true;
            }
            else if (node.IsWorking)
            {
                working = true;
            }

            if (node.Item.LastCompletedAt is { } ts)
            {
                completed = true;
                if (maxCompletedAt is null || ts > maxCompletedAt.Value)
                {
                    maxCompletedAt = ts;
                }
            }
            if (node.IsDone || node.HasError)
            {
                completed = true;
            }

            foreach (var child in node.SpawnedChildren)
            {
                Visit(child);
            }
        }

        Visit(root);
        var bucket = working
            ? SessionStatusFilter.Working
            : completed
                ? SessionStatusFilter.Completed
                : SessionStatusFilter.All;
        return (bucket, waiting, maxCompletedAt);
    }

    private bool MatchesTextFilter(Project project, ProjectItem item, string filter)
    {
        var itemWs = item.WorkspaceId is { } wid ? _projects.FindWorkspace(project, wid) : null;
        return item.DisplayTitle.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || (itemWs?.Branch is { } branch && branch.Contains(filter, StringComparison.OrdinalIgnoreCase));
    }

    private void EmitTextFilteredRows(Project project, ItemRowViewModel row, string filter, List<ItemRowViewModel> target)
    {
        if (MatchesTextFilter(project, row.Item, filter))
        {
            target.Add(row);
            return;
        }
        foreach (var child in row.SpawnedChildren)
        {
            EmitTextFilteredRows(project, child, filter, target);
        }
    }

    private void RefreshStatusCountsAndMaybeRebuild()
    {
        var project = _projects.Current;
        if (project is null) return;

        // Reconstruct top-level root groups from project.Items + cross-project children to compute exact buckets
        // even for rows currently hidden by an active StatusFilter.
        var sessions = project.Items.Where(ProjectItemOrder.IsSession).ToList();
        var sessionsById = new Dictionary<string, ProjectItem>(sessions.Count, StringComparer.Ordinal);
        foreach (var s in sessions) sessionsById.TryAdd(s.Id, s);

        var childrenByParent = new Dictionary<string, List<ProjectItem>>(StringComparer.Ordinal);
        var roots = new List<ProjectItem>();
        foreach (var s in sessions)
        {
            if (!string.IsNullOrEmpty(s.ParentItemId)
                && !string.Equals(s.ParentItemId, s.Id, StringComparison.Ordinal)
                && sessionsById.ContainsKey(s.ParentItemId))
            {
                if (!childrenByParent.TryGetValue(s.ParentItemId, out var list))
                {
                    list = [];
                    childrenByParent[s.ParentItemId] = list;
                }
                list.Add(s);
            }
            else
            {
                roots.Add(s);
            }
        }
        foreach (var other in _projects.Projects)
        {
            if (ReferenceEquals(other, project)) continue;
            foreach (var child in other.Items)
            {
                if (child.Kind != ProjectItemKind.Agent || child.ParentItemId is not { } pid || !sessionsById.ContainsKey(pid)) continue;
                if (!childrenByParent.TryGetValue(pid, out var list))
                {
                    list = [];
                    childrenByParent[pid] = list;
                }
                list.Add(child);
            }
        }

        var workingCount = 0;
        var completedCount = 0;
        var hasWaiting = false;
        var needsRebuild = false;

        foreach (var root in roots)
        {
            var treeWorking = false;
            var treeWaiting = false;
            var treeCompleted = false;
            DateTimeOffset? maxCompletedAt = null;
            HashSet<string> visited = [with(StringComparer.Ordinal)];

            void Walk(ProjectItem node)
            {
                if (!visited.Add(node.Id)) return;
                var act = _activity.Of(node.Id);
                if (act == Activity.ItemActivity.Waiting)
                {
                    treeWaiting = true;
                    treeWorking = true;
                }
                else if (act == Activity.ItemActivity.Working)
                {
                    treeWorking = true;
                }

                if (node.LastCompletedAt is { } ts)
                {
                    treeCompleted = true;
                    if (maxCompletedAt is null || ts > maxCompletedAt.Value) maxCompletedAt = ts;
                }
                if (act is Activity.ItemActivity.Done or Activity.ItemActivity.Error)
                {
                    treeCompleted = true;
                }

                if (childrenByParent.TryGetValue(node.Id, out var children))
                {
                    foreach (var child in children) Walk(child);
                }
            }

            Walk(root);
            var bucket = treeWorking
                ? SessionStatusFilter.Working
                : treeCompleted
                    ? SessionStatusFilter.Completed
                    : SessionStatusFilter.All;
            if (bucket == SessionStatusFilter.Working) workingCount++;
            else if (bucket == SessionStatusFilter.Completed) completedCount++;
            if (treeWaiting) hasWaiting = true;

            var prevBucket = _rootBuckets.TryGetValue(root.Id, out var b) ? b : SessionStatusFilter.All;
            var prevWaiting = _rootHasWaiting.Contains(root.Id);
            var prevCompletedAt = _rootCompletedAt.GetValueOrDefault(root.Id);

            if (StatusFilter == SessionStatusFilter.Working
                && (prevBucket != bucket || (bucket == SessionStatusFilter.Working && prevWaiting != treeWaiting)))
            {
                needsRebuild = true;
            }
            else if (StatusFilter == SessionStatusFilter.Completed
                && (prevBucket != bucket || (bucket == SessionStatusFilter.Completed && prevCompletedAt != maxCompletedAt)))
            {
                needsRebuild = true;
            }

            _rootBuckets[root.Id] = bucket;
            if (treeWaiting) _rootHasWaiting.Add(root.Id);
            else _rootHasWaiting.Remove(root.Id);
            _rootCompletedAt[root.Id] = maxCompletedAt;
        }

        AllCount = roots.Count;
        WorkingCount = workingCount;
        CompletedCount = completedCount;
        HasWaiting = hasWaiting;

        if (needsRebuild)
        {
            Rebuild();
        }
    }

    private void RefreshCollabBadges()
    {
        if (_collab is null) return;
        foreach (var top in Items)
        {
            ApplyCollabBadgeRecursive(top);
        }
    }

    private void ApplyCollabBadgeRecursive(ItemRowViewModel row)
    {
        if (_collab is null) return;
        var threads = _collab.GetThreadsForItem(row.Id);
        // Exclude parent-child delegation threads (both local and cross-device) so spawned children never render
        // a bogus peer-negotiation [⇄] badge, while preserving genuine peer-to-peer threads between independent sessions.
        var parentChildTaskThreads = _collab.GetTasksForItem(row.Id)
            .Where(t =>
                !string.IsNullOrWhiteSpace(t.ThreadId)
                && (string.Equals(t.CallerItemId, row.Item.ParentItemId, StringComparison.Ordinal)
                    || string.Equals(t.CallerItemId, row.Item.CollabOriginSessionId, StringComparison.Ordinal)
                    || row.SpawnedChildren.Any(c => string.Equals(c.Id, t.TargetItemId, StringComparison.Ordinal))
                    || (_projects.FindItem(t.TargetItemId) is { } targetItem
                        && (string.Equals(targetItem.ParentItemId, t.CallerItemId, StringComparison.Ordinal)
                            || string.Equals(targetItem.CollabOriginSessionId, t.CallerItemId, StringComparison.Ordinal)))))
            .Select(t => t.ThreadId!)
            .ToHashSet(StringComparer.Ordinal);
        var peerCount = threads.Count(t =>
            !parentChildTaskThreads.Contains(t.ThreadId)
            && t.ParticipantItemIds.Any(pid =>
                pid != row.Id
                && pid != row.Item.ParentItemId
                && pid != row.Item.CollabOriginSessionId
                && row.SpawnedChildren.All(c => c.Id != pid)));
        row.ActivePeerThreadCount = peerCount;
        row.RefreshWaitingChild();
        foreach (var child in row.SpawnedChildren)
        {
            ApplyCollabBadgeRecursive(child);
        }
    }

    /// <summary>
    /// Applies the unified perspective rule (design/29 §3.3) to one sidebar row:
    /// execution device (only when != viewing device), short branch (only when outside its worktree group),
    /// external origin (never self-device), and sync status.
    /// </summary>
    private void ApplyPerspectiveToRow(
        Project project,
        ProjectItem item,
        ProjectWorkspace? workspace,
        ItemRowViewModel row,
        bool insideWorktreeGroup,
        bool isNestedUnderParent)
    {
        row.IsInsideWorktreeGroup = insideWorktreeGroup;
        var (viewingDeviceId, viewingDeviceName) = ResolveViewingDevice(project);

        var target = ExecutionTargets.For(project, workspace);
        var execHostId = target.IsRemote ? target.HostId : null;
        string? execHostName = null;
        var execKind = ExecutionDeviceKind.Local;
        if (target.IsRemote && execHostId is { Length: > 0 })
        {
            execHostName = workspace?.Device?.HostName is { Length: > 0 } named
                ? named
                : _remoteRuntime?.HostName(execHostId) ?? _collab?.HostNameOf(item.Id) ?? execHostId;
            execKind = (workspace?.Device?.IsCloud == true || IsCloudHost(execHostId))
                ? ExecutionDeviceKind.Cloud
                : ExecutionDeviceKind.Desktop;
        }

        (string Title, bool SameProject, string? Host)? parent = null;
        if (item.ParentItemId is { } parentId && _projects.FindItem(parentId) is { } parentItem && _projects.FindProjectOf(parentId) is { } parentProject)
        {
            var host = _collab?.HostNameOf(parentId) ?? (ProjectLocation.IsOnThisComputer(parentProject) ? null : parentProject.Name);
            parent = (parentItem.DisplayTitle, ReferenceEquals(parentProject, project), host);
        }

        var presentation = CollabPerspective.Resolve(new CollabPerspective.Input(
            ViewingDeviceId: viewingDeviceId,
            ViewingDeviceName: viewingDeviceName,
            ExecutionHostId: execHostId,
            ExecutionHostName: execHostName,
            ExecutionKind: execKind,
            Parent: parent,
            OriginDeviceId: item.CollabOriginDeviceId ?? workspace?.OriginDeviceId,
            OriginDeviceName: item.CollabOriginDevice ?? workspace?.OriginDeviceName,
            OriginSession: item.CollabOriginSession ?? workspace?.OriginSessionTitle,
            Isolation: item.CollabIsolation,
            WorkspaceBranch: workspace?.DisplayName,
            InsideWorktreeGroup: insideWorktreeGroup,
            IsNestedUnderParent: isNestedUnderParent));

        if (presentation.ShowExecutionDevice && !insideWorktreeGroup)
        {
            row.HostBadge = presentation.ExecutionHostName;
            row.IsCloudHost = presentation.ExecutionKind == ExecutionDeviceKind.Cloud;
            row.HostBadgeTip = AppLangResources.Format(AppLangResourceKind.SidebarCollabRunsOnHostTip, presentation.ExecutionHostName ?? "");
        }

        if (presentation.ShortBranchLabel is { Length: > 0 } shortBranch)
        {
            row.ShortBranchLabel = shortBranch;
            row.FullBranchTip = workspace?.DisplayName ?? shortBranch;
        }

        if (presentation.ShowOrigin)
        {
            switch (presentation.Origin.Kind)
            {
                case CollabOriginKind.LocalParentElsewhere:
                    row.OriginText = AppLangResources.Format(AppLangResourceKind.SidebarCollabDelegatedByLocal, presentation.Origin.Session ?? "");
                    row.OriginTip = row.OriginText;
                    break;
                case CollabOriginKind.OtherDevice:
                    row.OriginText = AppLangResources.Format(AppLangResourceKind.SidebarCollabDelegatedFromDevice, presentation.Origin.Device ?? "");
                    row.OriginTip = AppLangResources.Format(AppLangResourceKind.SidebarCollabDelegatedFromDeviceTip, presentation.Origin.Device ?? "", presentation.Origin.Session ?? "?");
                    break;
            }
        }

        if (workspace is not null && !insideWorktreeGroup && FormatWorkspaceSyncBadge(workspace) is { Length: > 0 } syncText)
        {
            row.SyncStatusText = syncText;
            row.IsSyncSuccess = workspace.SyncState is WorkspaceSyncState.Fetched or WorkspaceSyncState.Merged;
            row.IsSyncWarning = workspace.SyncState is WorkspaceSyncState.Unfetched or WorkspaceSyncState.RemoteMissing || workspace.Device?.Missing == true;
            row.IsSyncDanger = workspace.SyncState == WorkspaceSyncState.Conflict;
        }
    }

    /// <summary>
    /// Resolves which directory a row's session runs in and whether that directory is on this computer
    /// (remote hosts, delegated workspaces and sandboxes are not), for the reveal/copy menu entries and the hover tip.
    /// </summary>
    private void ApplyWorkingDirectory(Project project, ProjectItem item, ProjectWorkspace? workspace, ItemRowViewModel row)
    {
        row.WorkingDirectoryPath = ProjectItemWorkingDirectory.Resolve(project, item, workspace);
        var sandboxed = ProjectLocation.IsOnThisComputer(project)
            && (_sandboxes?.IsSandboxed(project, workspace) == true || workspace?.Sandbox is not null);
        row.IsWorkingDirectoryLocal = ProjectItemWorkingDirectory.IsOnThisComputer(project, workspace, sandboxed);
    }

    private static void CopyTextToClipboard(string text)
    {
        if (Composition.AppHost.TryGetExisting<IWindowAccessor>()?.Window?.Clipboard is { } clipboard)
        {
            _ = clipboard.SetTextAsync(text);
        }
    }

    private string? SubtitleOf(Project project, ProjectItem item)
    {
        var model = ModelNameOf(item);
        var account = AccountBadgeOf(project, item);
        if (string.IsNullOrEmpty(account)) return model;
        if (string.IsNullOrEmpty(model)) return account;
        return $"{account} · {model}";
    }

    private string? AccountBadgeOf(Project project, ProjectItem item)
    {
        if (item.Kind != ProjectItemKind.Agent || item.AgentId is null || _settings is null)
        {
            return null;
        }
        // Check remote tunnel or managed provider first.
        if (item.Launch?.BackendRef is { } launchRef)
        {
            if (AgentBackendRefs.TryParseTunnel(launchRef, out var tpid))
            {
                return _providers?.Find(tpid)?.Name ?? tpid;
            }
            if (AgentBackendRefs.TryParseProvider(launchRef, out var pid) && _providers?.Find(pid) is { } p)
            {
                return p.Name;
            }
        }
        var definition = _catalog.Find(item.AgentId);
        if (definition is null) return null;
        var profile = _settings.Current.Agents.ProfileOf(definition.Id);
        var isLocal = ExecutionTargets.For(project, item).IsLocal;
        if (!isLocal)
        {
            return null;
        }
        if (_backends is not null)
        {
            var preferredRef = !string.IsNullOrWhiteSpace(item.Launch?.BackendRef)
                ? item.Launch!.BackendRef
                : _backends.ResolvePreferredBackendRef(definition, profile, project);
            if (AgentBackendRefs.TryParseProvider(preferredRef, out var resolvedPid)
                && _providers?.Find(resolvedPid) is { Enabled: true } resolvedProv)
            {
                return resolvedProv.Name;
            }
        }
        if (definition.Accounts is null || _accounts is null) return null;
        var list = _accounts.GetAccounts(definition);
        if (list.Count < 2) return null;

        var resolved = _accounts.Resolve(definition, profile, project, item.Launch);
        if (resolved.Account is not { } acc) return null;
        return acc.IsDefaultOrigin && acc.Label == "Default"
            ? AppLangResources.Get(AppLangResourceKind.AccountDefaultName)
            : acc.Label;
    }

    /// <summary>The model's short name: its label without the agent's own name in front ("Fable 5.2"), or the custom id.</summary>
    private string? ModelNameOf(ProjectItem item)
    {
        var model = item.Launch?.Model;
        if (item.Kind != ProjectItemKind.Agent || string.IsNullOrEmpty(model))
        {
            return null;
        }
        var definition = item.AgentId is null ? null : _catalog.Find(item.AgentId);
        var label = definition?.Capabilities.Model?.Options.FirstOrDefault(o => o.Id == model)?.LabelFor(AgentLanguage.Current) ?? model;
        var words = label.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var first = definition?.Name.Split(' ')[0];
        return words.Length > 1 && first is not null && string.Equals(words[0], first, StringComparison.OrdinalIgnoreCase)
            ? string.Join(' ', words.Skip(1))
            : label;
    }
}
