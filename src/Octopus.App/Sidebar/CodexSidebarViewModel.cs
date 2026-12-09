using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Agents;
using Octopus.App.Bots;
using Octopus.App.Common;
using Octopus.App.Localization;
using Octopus.App.Plugins;
using Octopus.App.Plugins.Marketplace;
using Octopus.App.Services;
using Octopus.App.Shell;
using Octopus.Core.Projects;
using Octopus.Platform;
using TKCode.Arc.Icons.Lucide;

namespace Octopus.App.Sidebar;

/// <summary>One chat/session row inside a project node or the Recent section of the Codex single-column tree sidebar.</summary>
public sealed partial class CodexSessionItemViewModel : ObservableObject
{
    private readonly Action<string, string?>? _rename;

    public CodexSessionItemViewModel(
        string projectId,
        string projectName,
        string itemId,
        string title,
        ProjectItemKind kind,
        bool isActive,
        Action<string, string> activate,
        Action<string, string?>? rename = null)
    {
        ProjectId = projectId;
        ProjectName = projectName;
        ItemId = itemId;
        Title = title;
        Kind = kind;
        IsActive = isActive;
        _rename = rename;
        ActivateCommand = new RelayCommand(() => activate(ProjectId, ItemId));
        BeginRenameCommand = new RelayCommand(() =>
        {
            if (CanRename) IsRenaming = true;
        });
    }

    public string ProjectId { get; }
    public string ProjectName { get; }
    public string ItemId { get; }
    [ObservableProperty] public partial string Title { get; set; }
    public ProjectItemKind Kind { get; }
    public bool CanRename => _rename is not null && Kind is ProjectItemKind.Agent or ProjectItemKind.Terminal;
    [ObservableProperty] public partial bool IsActive { get; set; }
    [ObservableProperty] public partial bool IsRenaming { get; set; }
    public LucideIconKind IconKind => Kind switch
    {
        ProjectItemKind.Terminal => LucideIconKind.Terminal,
        ProjectItemKind.File => LucideIconKind.FileText,
        ProjectItemKind.Plugin => LucideIconKind.Puzzle,
        ProjectItemKind.WebPreview => LucideIconKind.Globe,
        _ => LucideIconKind.MessageSquare,
    };

    public IRelayCommand ActivateCommand { get; }
    public IRelayCommand BeginRenameCommand { get; }

    public void CommitRename(string? newTitle)
    {
        if (!IsRenaming) return;
        IsRenaming = false;
        _rename?.Invoke(ItemId, newTitle);
    }

    public void CancelRename() => IsRenaming = false;
}

/// <summary>One project row with its collapsible chat children in the Codex single-column tree sidebar.</summary>
public sealed partial class CodexProjectNodeViewModel : ObservableObject
{
    private readonly Action<string> _toggleExpand;
    private readonly Action<string> _newChat;

    public CodexProjectNodeViewModel(
        Project project,
        bool isCurrent,
        bool isExpanded,
        IReadOnlyList<CodexSessionItemViewModel> sessions,
        Action<string> toggleExpand,
        Action<string> newChat)
    {
        Project = project;
        Id = project.Id;
        Name = project.Name;
        Path = project.Path;
        DisplayPath = AbbreviateHome(project.Path);
        IsCurrent = isCurrent;
        IsHidden = project.IsHidden;
        IsExpanded = isExpanded;
        ChatCount = project.Items.Count;
        ChatCountText = PluginText.Get($"{ChatCount} 次聊天", ChatCount == 1 ? "1 chat" : $"{ChatCount} chats");
        Sessions = new ObservableCollection<CodexSessionItemViewModel>(sessions);
        _toggleExpand = toggleExpand;
        _newChat = newChat;
        ToggleExpandCommand = new RelayCommand(() => _toggleExpand(Id));
        NewChatCommand = new RelayCommand(() => _newChat(Id));
    }

    public Project Project { get; }
    public string Id { get; }
    public string Name { get; }
    public string Path { get; }
    public string DisplayPath { get; }
    [ObservableProperty] public partial bool IsCurrent { get; set; }
    public bool IsHidden { get; }
    public bool IsExpanded { get; }
    public int ChatCount { get; }
    public string ChatCountText { get; }
    public ObservableCollection<CodexSessionItemViewModel> Sessions { get; }
    public bool HasSessions => Sessions.Count > 0;
    public bool ShowEmptySessions => IsExpanded && Sessions.Count == 0;
    public bool ShowSessionsList => IsExpanded && Sessions.Count > 0;

    public IRelayCommand ToggleExpandCommand { get; }
    public IRelayCommand NewChatCommand { get; }

    private static string AbbreviateHome(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(home) && path.StartsWith(home, StringComparison.Ordinal))
        {
            return "~" + path[home.Length..];
        }
        return path;
    }
}

/// <summary>One plugin-contributed sidebar section shown inside the customizable Codex sidebar.</summary>
public sealed partial class CodexPluginSectionViewModel : ObservableObject
{
    public CodexPluginSectionViewModel(string id, string title, string pluginName, bool isExpanded, Action<string> toggle)
    {
        Id = id;
        Title = title;
        PluginName = pluginName;
        IsExpanded = isExpanded;
        ToggleCommand = new RelayCommand(() => toggle(Id));
    }

    public string Id { get; }
    public string Title { get; }
    public string PluginName { get; }
    [ObservableProperty] public partial bool IsExpanded { get; set; }
    public IRelayCommand ToggleCommand { get; }
}

/// <summary>One ordered section slot rendered inside <see cref="CodexSidebarView"/>.</summary>
public sealed class CodexSectionSlotViewModel
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public bool IsProjects => string.Equals(Id, WorkbenchLayoutService.SectionProjects, StringComparison.Ordinal);
    public bool IsRecent => string.Equals(Id, WorkbenchLayoutService.SectionRecent, StringComparison.Ordinal);
    public bool IsBots => string.Equals(Id, WorkbenchLayoutService.SectionBots, StringComparison.Ordinal);
    public bool IsPlugin => !IsProjects && !IsRecent && !IsBots;
    public CodexPluginSectionViewModel? PluginSection { get; init; }
}

/// <summary>One action inside the Codex floating project popover card (built-in or plugin-injected).</summary>
public sealed class CodexProjectActionViewModel
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required LucideIconKind Icon { get; init; }
    public bool IsPlugin { get; init; }
    public string? PluginBadge { get; init; }
    public bool IsDestructive { get; init; }
    public bool SeparatorBefore { get; init; }
    public required IRelayCommand Command { get; init; }
}

/// <summary>
/// Codex-style single-column tree sidebar: projects with collapsible chat children, hover <c>···</c> + new-chat buttons,
/// customizable ordered sections (Projects / Recent / Bots / Plugin sections), and floating project card popover.
/// </summary>
public sealed partial class CodexSidebarViewModel : ObservableObject, IDisposable
{
    private readonly IProjectService _projects;
    private readonly WorkbenchLayoutService _layout;
    private readonly IItemOpener _opener;
    private readonly IDialogService _dialogs;
    private readonly IFileOpener _files;
    private readonly ISettingsNavigator _navigator;
    private readonly IAgentCatalog? _agents;
    private readonly IBotService? _bots;
    private readonly PluginMarketplaceViewModel? _marketplace;
    private readonly PluginMenus? _pluginMenus;
    private readonly PluginSidebarService? _pluginSidebar;
    private readonly Windows.IDetachedWindowService? _detachedWindows;

    private readonly HashSet<string> _collapsedProjects = new(StringComparer.Ordinal);
    private readonly HashSet<string> _collapsedPluginSections = new(StringComparer.Ordinal);
    private bool _isActive = true;
    private bool _dirty;
    private bool _sectionsDirty;

    /// <summary>When false (classic/plugin sidebar mode or collapsed), changes only mark dirty and defer rebuild until shown.</summary>
    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive == value) return;
            _isActive = value;
            if (!value) return;
            if (_dirty)
            {
                _dirty = false;
                _sectionsDirty = false;
                Rebuild();
            }
            else if (_sectionsDirty)
            {
                _sectionsDirty = false;
                RebuildSections();
            }
        }
    }

    public CodexSidebarViewModel(
        IProjectService projects,
        WorkbenchLayoutService layout,
        IItemOpener opener,
        IDialogService dialogs,
        IFileOpener files,
        ISettingsNavigator navigator,
        IAgentCatalog? agents = null,
        IBotService? bots = null,
        PluginMarketplaceViewModel? marketplace = null,
        PluginMenus? pluginMenus = null,
        PluginSidebarService? pluginSidebar = null,
        Windows.IDetachedWindowService? detachedWindows = null)
    {
        _projects = projects;
        _layout = layout;
        _opener = opener;
        _dialogs = dialogs;
        _files = files;
        _navigator = navigator;
        _agents = agents;
        _bots = bots;
        _marketplace = marketplace;
        _pluginMenus = pluginMenus;
        _pluginSidebar = pluginSidebar;
        _detachedWindows = detachedWindows;

        _projects.Changed += OnProjectsChanged;
        _layout.Changed += OnLayoutChanged;
        _bots?.Changed += OnBotsChanged;
        _pluginMenus?.Changed += OnPluginsChanged;
        _pluginSidebar?.Changed += OnPluginsChanged;

        Rebuild();
    }

    /// <summary>Raised when the floating project popover should close after an action runs.</summary>
    public event EventHandler? CloseProjectPopoverRequested;

    private readonly Explorer.Files.BatchObservableCollection<CodexProjectNodeViewModel> _visibleProjects = [];
    private readonly Explorer.Files.BatchObservableCollection<CodexProjectNodeViewModel> _hiddenProjects = [];
    private readonly Explorer.Files.BatchObservableCollection<CodexSessionItemViewModel> _recentSessions = [];

    public ObservableCollection<CodexSectionSlotViewModel> OrderedSections { get; } = [];
    public ObservableCollection<CodexProjectNodeViewModel> VisibleProjects => _visibleProjects;
    public ObservableCollection<CodexProjectNodeViewModel> HiddenProjects => _hiddenProjects;
    public ObservableCollection<CodexSessionItemViewModel> RecentSessions => _recentSessions;
    public ObservableCollection<CodexProjectActionViewModel> ActiveProjectMenuActions { get; } = [];

    [ObservableProperty] public partial string SearchText { get; set; } = "";
    [ObservableProperty] public partial bool IsProjectsSectionExpanded { get; set; } = true;
    [ObservableProperty] public partial bool IsRecentSectionExpanded { get; set; } = false;
    [ObservableProperty] public partial bool IsBotsSectionExpanded { get; set; } = false;
    [ObservableProperty] public partial bool IsHiddenProjectsExpanded { get; set; } = false;

    [ObservableProperty] public partial CodexProjectNodeViewModel? PopoverProject { get; private set; }

    public bool HasHiddenProjects => HiddenProjects.Count > 0;
    public bool HasRecentSessions => RecentSessions.Count > 0;
    public bool ShowCompactFooter => !_layout.ShowActivityBar;
    public string ProjectsHeaderLabel => PluginText.Get("项目", "Projects");
    public string RecentHeaderLabel => PluginText.Get("最近", "Recent");
    public string BotsHeaderLabel => PluginText.Get("Bots 自动化", "Bots");
    public string HiddenProjectsLabel => PluginText.Get($"已隐藏项目 ({HiddenProjects.Count})", $"Hidden ({HiddenProjects.Count})");
    public string EmptyChatsLabel => PluginText.Get("暂无聊天", "No chats yet");
    public string EmptyRecentLabel => PluginText.Get("暂无最近会话", "No recent sessions");
    public string SearchPlaceholder => PluginText.Get("搜索项目或聊天…", "Search projects or chats…");
    public string OpenBotsLabel => PluginText.Get("打开 Bots 工作区", "Open Bots Workspace");
    public string MarketplaceLabel => PluginText.Get("插件市场", "Plugins");
    public string SettingsLabel => AppLangResources.Get(AppLangResourceKind.Settings);
    public string BotsSummaryText
    {
        get
        {
            var count = _bots?.Bots.Count ?? 0;
            return PluginText.Get($"{count} 个 Bot", count == 1 ? "1 Bot" : $"{count} Bots");
        }
    }

    partial void OnSearchTextChanged(string value) => Rebuild();

    [RelayCommand]
    private void ToggleProjectsSection() => IsProjectsSectionExpanded = !IsProjectsSectionExpanded;

    [RelayCommand]
    private void ToggleRecentSection() => IsRecentSectionExpanded = !IsRecentSectionExpanded;

    [RelayCommand]
    private void ToggleBotsSection() => IsBotsSectionExpanded = !IsBotsSectionExpanded;

    [RelayCommand]
    private void ToggleHiddenProjects() => IsHiddenProjectsExpanded = !IsHiddenProjectsExpanded;

    [RelayCommand]
    private Task AddProjectAsync() => _opener.PickAndAddProjectAsync();

    [RelayCommand]
    private void OpenBots()
    {
        _marketplace?.SetActive(false);
        _bots?.SetBotMode(true);
    }

    [RelayCommand]
    private void OpenMarketplace()
    {
        _bots?.SetBotMode(false);
        _marketplace?.SetActive(true);
    }

    [RelayCommand]
    private void OpenSettings() => _navigator.OpenSettings();

    [RelayCommand]
    private void UnhideProject(string projectId) => _projects.SetProjectHidden(projectId, false);

    public void PrepareProjectPopover(CodexProjectNodeViewModel node)
    {
        PopoverProject = node;
        ActiveProjectMenuActions.Clear();

        var isRemoteHost = ProjectLocation.IsOnRemoteHost(node.Project);
        if (!isRemoteHost && _layout.IsProjectMenuItemVisible(WorkbenchLayoutService.ProjectMenuEdit))
        {
            ActiveProjectMenuActions.Add(new CodexProjectActionViewModel
            {
                Id = WorkbenchLayoutService.ProjectMenuEdit,
                Title = PluginText.Get("编辑项目", "Edit Project"),
                Icon = LucideIconKind.Settings,
                Command = new AsyncRelayCommand(() => RenameProjectAsync(node.Project)),
            });
            if (ProjectLocation.IsOnThisComputer(node.Project))
            {
                ActiveProjectMenuActions.Add(new CodexProjectActionViewModel
                {
                    Id = WorkbenchLayoutService.ProjectMenuEdit,
                    Title = AppLangResources.Get(AppLangResourceKind.RelocateProject),
                    Icon = LucideIconKind.FolderSync,
                    Command = new AsyncRelayCommand(() => RelocateProjectAsync(node.Project)),
                });
            }
        }

        if (_layout.IsProjectMenuItemVisible(WorkbenchLayoutService.ProjectMenuOpenFolder))
        {
            ActiveProjectMenuActions.Add(new CodexProjectActionViewModel
            {
                Id = WorkbenchLayoutService.ProjectMenuOpenFolder,
                Title = AppLangResources.Get(AppLangResourceKind.RevealInFileManager),
                Icon = LucideIconKind.FolderOpen,
                Command = new RelayCommand(() =>
                {
                    CloseProjectPopoverRequested?.Invoke(this, EventArgs.Empty);
                    _files.Reveal(node.Project.Path);
                }),
            });
        }

        if (_layout.IsProjectMenuItemVisible(WorkbenchLayoutService.ProjectMenuHide))
        {
            ActiveProjectMenuActions.Add(new CodexProjectActionViewModel
            {
                Id = WorkbenchLayoutService.ProjectMenuHide,
                Title = AppLangResources.Get(node.Project.IsHidden ? AppLangResourceKind.UnhideProject : AppLangResourceKind.HideProject),
                Icon = node.Project.IsHidden ? LucideIconKind.Eye : LucideIconKind.EyeOff,
                Command = new RelayCommand(() =>
                {
                    CloseProjectPopoverRequested?.Invoke(this, EventArgs.Empty);
                    _projects.SetProjectHidden(node.Project.Id, !node.Project.IsHidden);
                }),
            });
        }

        if (_pluginMenus is not null)
        {
            var pluginEntries = _pluginMenus.GetEntries(PluginMenus.SidebarProjectContext);
            var firstPlugin = true;
            foreach (var entry in pluginEntries)
            {
                if (!_layout.IsProjectMenuItemVisible(entry.FullId)) continue;
                var captured = entry;
                ActiveProjectMenuActions.Add(new CodexProjectActionViewModel
                {
                    Id = captured.FullId,
                    Title = captured.Title,
                    Icon = Plugins.Rendering.UiIcons.Parse(captured.Icon) ?? LucideIconKind.Puzzle,
                    IsPlugin = true,
                    PluginBadge = PluginText.Get("插件", "Plugin"),
                    SeparatorBefore = firstPlugin && ActiveProjectMenuActions.Count > 0,
                    Command = new RelayCommand(() =>
                    {
                        CloseProjectPopoverRequested?.Invoke(this, EventArgs.Empty);
                        _pluginMenus.Execute(captured, node.Project);
                    }),
                });
                firstPlugin = false;
            }
        }

        if (!isRemoteHost && _layout.IsProjectMenuItemVisible(WorkbenchLayoutService.ProjectMenuRemove))
        {
            ActiveProjectMenuActions.Add(new CodexProjectActionViewModel
            {
                Id = WorkbenchLayoutService.ProjectMenuRemove,
                Title = AppLangResources.Get(AppLangResourceKind.RemoveProject),
                Icon = LucideIconKind.Trash2,
                IsDestructive = true,
                SeparatorBefore = ActiveProjectMenuActions.Count > 0,
                Command = new AsyncRelayCommand(() => RemoveProjectAsync(node.Project)),
            });
        }
    }

    private async Task RenameProjectAsync(Project project)
    {
        CloseProjectPopoverRequested?.Invoke(this, EventArgs.Empty);
        if (ProjectLocation.IsOnRemoteHost(project))
        {
            return;
        }
        var next = await _dialogs.AskNameAsync(
            AppLangResources.Get(AppLangResourceKind.RenameProject),
            PluginText.Get("项目名称", "Project Name"),
            project.Name,
            PluginText.Get("保存", "Save"));
        if (!string.IsNullOrWhiteSpace(next))
        {
            _projects.RenameProject(project.Id, next.Trim());
        }
    }

    private Task RelocateProjectAsync(Project project)
    {
        CloseProjectPopoverRequested?.Invoke(this, EventArgs.Empty);
        return _opener.PickAndRelocateProjectAsync(project.Id);
    }

    private async Task RemoveProjectAsync(Project project)
    {
        CloseProjectPopoverRequested?.Invoke(this, EventArgs.Empty);
        if (ProjectLocation.IsOnRemoteHost(project))
        {
            return;
        }
        var confirmed = await _dialogs.ConfirmAsync(
            AppLangResources.Format(AppLangResourceKind.RemoveProjectTitle, project.Name),
            AppLangResources.Get(AppLangResourceKind.RemoveProjectBody),
            AppLangResources.Get(AppLangResourceKind.RemoveProject),
            isDanger: true);
        if (confirmed)
        {
            _projects.RemoveProject(project.Id);
        }
    }

    private void ToggleProjectExpand(string projectId)
    {
        if (_projects.Current?.Id != projectId)
        {
            var expandedChanged = _collapsedProjects.Remove(projectId);
            _projects.SetCurrent(projectId);
            if (expandedChanged)
            {
                Rebuild();
            }
            return;
        }
        if (!_collapsedProjects.Remove(projectId))
        {
            _collapsedProjects.Add(projectId);
        }
        Rebuild();
    }

    private void LaunchNewChat(string projectId)
    {
        if (_projects.Current?.Id != projectId)
        {
            _projects.SetCurrent(projectId);
        }
        if (_opener.OpenDefaultAgent() is null)
        {
            _opener.OpenTerminal();
        }
    }

    private void ActivateSession(string projectId, string itemId)
    {
        if (_detachedWindows?.FocusIfOpen(Windows.DetachedWindowKeys.ForItem(itemId)) == true)
        {
            return;
        }
        if (_projects.Current?.Id != projectId)
        {
            _projects.SetCurrent(projectId);
        }
        _projects.ActivateItem(itemId);
    }

    private void TogglePluginSection(string sectionId)
    {
        if (!_collapsedPluginSections.Remove(sectionId))
        {
            _collapsedPluginSections.Add(sectionId);
        }
        RebuildSections();
    }

    private void OnProjectsChanged(object? sender, ProjectChangedEventArgs e)
    {
        if (e.Kind is ProjectChangeKind.Layout
            or ProjectChangeKind.GroupExpanded
            or ProjectChangeKind.Tunnels
            or ProjectChangeKind.ProjectAccounts
            or ProjectChangeKind.ProjectSandbox
            or ProjectChangeKind.RunConfigurations)
        {
            return;
        }
        UiContext.Run(() =>
        {
            if (!_isActive)
            {
                _dirty = true;
                return;
            }
            if (e.Kind is ProjectChangeKind.CurrentProject or ProjectChangeKind.Active)
            {
                RefreshSelectionInPlace();
                return;
            }
            if (e.Kind == ProjectChangeKind.ItemTitle && SearchText.Trim().Length == 0 && e.Item is { } renamed)
            {
                RefreshSessionTitleInPlace(renamed.Id, renamed.DisplayTitle);
                return;
            }
            Rebuild();
        });
    }

    private void RefreshSelectionInPlace()
    {
        var current = _projects.Current;
        var currentId = current?.Id;
        var activeItemId = current?.ActiveItemId;

        for (var i = 0; i < VisibleProjects.Count; i++)
        {
            UpdateNodeSelection(VisibleProjects[i], currentId, activeItemId);
        }
        for (var i = 0; i < HiddenProjects.Count; i++)
        {
            UpdateNodeSelection(HiddenProjects[i], currentId, activeItemId);
        }
        for (var i = 0; i < RecentSessions.Count; i++)
        {
            var session = RecentSessions[i];
            session.IsActive = string.Equals(session.ProjectId, currentId, StringComparison.Ordinal)
                && string.Equals(session.ItemId, activeItemId, StringComparison.Ordinal);
        }
    }

    private void RefreshSessionTitleInPlace(string itemId, string title)
    {
        foreach (var node in VisibleProjects)
        {
            foreach (var session in node.Sessions)
            {
                if (string.Equals(session.ItemId, itemId, StringComparison.Ordinal)) session.Title = title;
            }
        }
        foreach (var node in HiddenProjects)
        {
            foreach (var session in node.Sessions)
            {
                if (string.Equals(session.ItemId, itemId, StringComparison.Ordinal)) session.Title = title;
            }
        }
        foreach (var session in RecentSessions)
        {
            if (string.Equals(session.ItemId, itemId, StringComparison.Ordinal)) session.Title = title;
        }
    }

    private void RenameSession(string itemId, string? newTitle) => _projects.RenameItem(itemId, newTitle);

    private static void UpdateNodeSelection(CodexProjectNodeViewModel node, string? currentId, string? activeItemId)
    {
        var isCurrent = string.Equals(node.Id, currentId, StringComparison.Ordinal);
        node.IsCurrent = isCurrent;
        for (var j = 0; j < node.Sessions.Count; j++)
        {
            var session = node.Sessions[j];
            session.IsActive = isCurrent && string.Equals(session.ItemId, activeItemId, StringComparison.Ordinal);
        }
    }

    private void OnLayoutChanged(object? sender, EventArgs e) => UiContext.Run(() =>
    {
        OnPropertyChanged(nameof(ShowCompactFooter));
        if (!_isActive)
        {
            _sectionsDirty = true;
            return;
        }
        RebuildSections();
    });
    private void OnBotsChanged(object? sender, BotChangedEventArgs e) => UiContext.Run(() => OnPropertyChanged(nameof(BotsSummaryText)));
    private void OnPluginsChanged(object? sender, EventArgs e) => UiContext.Run(() =>
    {
        if (!_isActive)
        {
            _sectionsDirty = true;
            return;
        }
        RebuildSections();
    });

    private void Rebuild()
    {
        _dirty = false;
        _sectionsDirty = false;
        var query = SearchText.Trim();
        var currentId = _projects.Current?.Id;

        var visible = new List<CodexProjectNodeViewModel>(_projects.Projects.Count);
        var hidden = new List<CodexProjectNodeViewModel>();
        var recent = new List<CodexSessionItemViewModel>();
        foreach (var project in _projects.Projects)
        {
            var matchedProject = string.IsNullOrEmpty(query)
                || project.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || project.Path.Contains(query, StringComparison.OrdinalIgnoreCase);

            var sessions = new List<CodexSessionItemViewModel>();
            var orderedItems = ProjectItemOrder.OrderSessionItems(project)
                .Concat(project.Items.Where(i => !ProjectItemOrder.IsSession(i)));
            foreach (var item in orderedItems)
            {
                if (!matchedProject && !item.DisplayTitle.Contains(query, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                var isActive = string.Equals(currentId, project.Id, StringComparison.Ordinal)
                    && string.Equals(project.ActiveItemId, item.Id, StringComparison.Ordinal);
                var vm = new CodexSessionItemViewModel(project.Id, project.Name, item.Id, item.DisplayTitle, item.Kind, isActive, ActivateSession, RenameSession);
                sessions.Add(vm);
                if (!project.IsHidden && recent.Count < 8)
                {
                    recent.Add(new CodexSessionItemViewModel(project.Id, project.Name, item.Id, item.DisplayTitle, item.Kind, isActive, ActivateSession, RenameSession));
                }
            }

            if (!matchedProject && sessions.Count == 0) continue;

            var isCurrent = string.Equals(currentId, project.Id, StringComparison.Ordinal);
            var isExpanded = !_collapsedProjects.Contains(project.Id);
            var node = new CodexProjectNodeViewModel(project, isCurrent, isExpanded, sessions, ToggleProjectExpand, LaunchNewChat);
            if (project.IsHidden) hidden.Add(node);
            else visible.Add(node);
        }

        _visibleProjects.ReplaceAll(visible);
        _hiddenProjects.ReplaceAll(hidden);
        _recentSessions.ReplaceAll(recent);

        OnPropertyChanged(nameof(HasHiddenProjects));
        OnPropertyChanged(nameof(HiddenProjectsLabel));
        OnPropertyChanged(nameof(HasRecentSessions));
        OnPropertyChanged(nameof(ShowCompactFooter));
        RebuildSections();
    }

    private void RebuildSections()
    {
        var desired = new List<SidebarSectionDescriptor>();
        foreach (var desc in _layout.GetOrderedSections())
        {
            if (desc.IsVisible) desired.Add(desc);
        }

        // Skip clearing OrderedSections when order, labels, and plugin expanded states are unchanged
        // so plugin sidebar controls are never detached and re-attached on every search keystroke or project switch.
        if (desired.Count == OrderedSections.Count)
        {
            var same = true;
            for (var i = 0; i < desired.Count; i++)
            {
                var d = desired[i];
                var cur = OrderedSections[i];
                if (!string.Equals(d.Id, cur.Id, StringComparison.Ordinal)
                    || !string.Equals(d.Title, cur.Title, StringComparison.Ordinal)
                    || d.IsPlugin != (cur.PluginSection is not null))
                {
                    same = false;
                    break;
                }
                if (d.IsPlugin && cur.PluginSection is { } p
                    && (!string.Equals(d.PluginName ?? "", p.PluginName, StringComparison.Ordinal)
                        || p.IsExpanded != !_collapsedPluginSections.Contains(d.Id)))
                {
                    same = false;
                    break;
                }
            }
            if (same) return;
        }

        OrderedSections.Clear();
        foreach (var desc in desired)
        {
            CodexPluginSectionViewModel? pluginVm = null;
            if (desc.IsPlugin)
            {
                pluginVm = new CodexPluginSectionViewModel(
                    desc.Id,
                    desc.Title,
                    desc.PluginName ?? "",
                    !_collapsedPluginSections.Contains(desc.Id),
                    TogglePluginSection);
            }
            OrderedSections.Add(new CodexSectionSlotViewModel
            {
                Id = desc.Id,
                Title = desc.Title,
                PluginSection = pluginVm,
            });
        }
    }

    public void Dispose()
    {
        _projects.Changed -= OnProjectsChanged;
        _layout.Changed -= OnLayoutChanged;
        _bots?.Changed -= OnBotsChanged;
        _pluginMenus?.Changed -= OnPluginsChanged;
        _pluginSidebar?.Changed -= OnPluginsChanged;
    }
}
