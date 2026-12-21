using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using AwA.Arc;
using AwAUI.Platform;
using AwAUI.Svg;
using AwAUI.UI;
using Octopus.App.Common;
using Octopus.App.Localization;
using Octopus.App.RunConfigs;
using Octopus.Git;
using ArcButton = AwA.Arc.Button;
using Component = AwAUI.UI.Component;

namespace Octopus.App.Explorer;

/// <summary>
/// Right-side switchable Explorer panel with 1:1 Avalonia parity: borderless top tab bar
/// (Files, Git with live change count badge, Sessions, Collab, Schedules, conditional Tunnels,
/// and width-budgeted plugin tabs + overflow menu), worktree/remote-only workspace banner,
/// integrated Name/Content search inside Files, multi-Git repository view (#362), and smooth
/// tab-switch transitions.
/// </summary>
public sealed class AwExplorerPanelView : Component
{
    private AwExplorerPanelState? _subscribedState;
    private readonly List<AwGitRepositoryGroup> _subscribedRepos = [];
    private readonly Ref<Element> _stageMotionRef = new();
    private AwProjectSwitchMotion.ContentEntranceTransition? _stageTransition;
    private string _lastProjectPath = string.Empty;
    private string _lastActiveTabKey = string.Empty;
    private int _lastTabIndex = -1;

    public AwExplorerPanelState State { get; set; } = new();

    /// <summary>Optional vertical project-switch direction (<c>+1</c> down rail, <c>-1</c> up rail, <c>0</c> default).</summary>
    public int SwitchDirection { get; set; }

    /// <summary>Optional clock override for deterministic headless animation tests.</summary>
    public UIClock? ClockOverride { get; set; }

    /// <summary>Optional motion level override for deterministic tests.</summary>
    public Func<ArcMotionLevel>? MotionLevelOverride { get; set; }

    /// <summary>True while the content stage is running a tab-switch or project-switch entrance transition.</summary>
    public bool IsStageAnimating => _stageTransition?.IsAnimating == true;

    public Func<string, Node?>? RenderPluginPanel { get; set; }

    public Action<AwFileTreeNode>? OnOpenFile { get; set; }

    public Action<AwFileTreeNode>? OnPreviewHtml { get; set; }

    public Action<AwFileTreeNode>? OnCopyFilePath { get; set; }

    public Action<AwFileTreeNode>? OnCopyRelativePath { get; set; }

    public Action<AwFileTreeNode>? OnRevealFile { get; set; }

    public Action<AwFileDragPayload>? OnDragFileToSession { get; set; }

    public Func<string, AwExplorerFileDecoration?>? ResolveFileDecoration { get; set; }

    public Func<IReadOnlyList<string>, string, Task>? OnUploadDroppedFiles { get; set; }

    public Func<AwFileTreeNode, Task>? OnExpandDirectory { get; set; }

    public Action<string>? OnCreateFileRequested { get; set; }

    public Action<string>? OnCreateFolderRequested { get; set; }

    public Action<AwFileTreeNode>? OnRenameNodeRequested { get; set; }

    public Action<AwFileTreeNode>? OnDeleteNodeRequested { get; set; }

    public Action<AwFileTreeNode>? OnOpenExternalRequested { get; set; }

    public Action<AwFileTreeNode>? OnShowGitDiffRequested { get; set; }

    public Action? OnRefreshFiles { get; set; }

    public Action? OnUploadFiles { get; set; }

    public Action? OnLocateActiveFile { get; set; }

    public Action? OnRevealProject { get; set; }

    public Action? OnFetchBackWorkspace { get; set; }

    public Action<AwGitRepositoryGroup, GitChange>? OnOpenGitDiff { get; set; }

    public Action<AwGitRepositoryGroup, GitChange>? OnOpenGitSourceFile { get; set; }

    public Action<AwGitRepositoryGroup, GitChange>? OnStageGitChange { get; set; }

    public Action<AwGitRepositoryGroup, GitChange>? OnUnstageGitChange { get; set; }

    public Action<AwGitRepositoryGroup>? OnStageAllGitChanges { get; set; }

    public Action<AwGitRepositoryGroup>? OnUnstageAllGitChanges { get; set; }

    public Action<AwGitRepositoryGroup, GitChange>? OnDiscardGitChange { get; set; }

    public Action<AwGitRepositoryGroup, bool>? OnDiscardGitGroup { get; set; }

    public Action<AwGitRepositoryGroup, string>? OnCommitGitRepository { get; set; }

    public Action<AwGitRepositoryGroup, bool>? OnToggleGitAmend { get; set; }

    public Action<AwGitRepositoryGroup>? OnFetchGitRepository { get; set; }

    public Action<AwGitRepositoryGroup>? OnPullGitRepository { get; set; }

    public Action<AwGitRepositoryGroup>? OnPushGitRepository { get; set; }

    public Action<AwGitRepositoryGroup>? OnRefreshGitRepository { get; set; }

    public Action<AwGitRepositoryGroup>? OnSwitchGitBranch { get; set; }

    public Action<AwGitRepositoryGroup>? OnCreateGitBranch { get; set; }

    public Action<AwGitRepositoryGroup>? OnDeleteGitBranch { get; set; }

    public Action<AwGitRepositoryGroup>? OnMergeGitBranch { get; set; }

    public Action<AwGitRepositoryGroup>? OnRebaseGitOnto { get; set; }

    public Action<AwGitRepositoryGroup>? OnStashGitRepository { get; set; }

    public Action<AwGitRepositoryGroup>? OnStashPopGitRepository { get; set; }

    public Action<AwGitRepositoryGroup>? OnCreateGitPullRequest { get; set; }

    public Action<AwGitRepositoryGroup, AwGitPullRequestSummary>? OnOpenGitPullRequest { get; set; }

    public Action<AwGitRepositoryGroup>? OnToggleGitBranchGraph { get; set; }

    public Action<AwGitRepositoryGroup>? OnContinueGitOperation { get; set; }

    public Action<AwGitRepositoryGroup>? OnAbortGitOperation { get; set; }

    public Action<AwGitRepositoryGroup>? OnSkipGitOperation { get; set; }

    public Action<AwGitRepositoryGroup, GitChange>? OnResolveGitConflictUseOurs { get; set; }

    public Action<AwGitRepositoryGroup, GitChange>? OnResolveGitConflictUseTheirs { get; set; }

    public Action<AwGitRepositoryGroup, GitChange>? OnOpenGitThreeWayMerge { get; set; }

    public Action<AwGitRepositoryGroup, AwGitCommitEntry>? OnToggleCommitFiles { get; set; }

    public Action<AwGitRepositoryGroup, AwGitCommitEntry, AwGitChangeEntry>? OnOpenCommitFileDiff { get; set; }

    public Action<AwGitRepositoryGroup>? OnLoadMoreCommits { get; set; }

    public Action<AwSearchResultMatch>? OnOpenSearchMatch { get; set; }

    public Action<string>? OnSearchSubmitted { get; set; }

    public Action<string>? OnContentReplaceAll { get; set; }

    public Action<string>? OnReplaceAllRequested { get; set; }

    public Action<string>? OnReplaceInFileRequested { get; set; }

    public Action? OnUndoReplaceRequested { get; set; }

    public Action<AwTunnelRow>? OnToggleTunnel { get; set; }

    public Action<string>? OnOpenTunnelPreview { get; set; }

    public Action? OnAddTunnel { get; set; }

    public Action<AwTunnelRow>? OnEditTunnel { get; set; }

    public Action<AwTunnelRow>? OnDeleteTunnel { get; set; }

    public Action? OnStartAllTunnels { get; set; }

    public Action? OnStopAllTunnels { get; set; }

    public Action? OnRefreshSessions { get; set; }

    public Action<AwSessionItemRow>? OnContinueSession { get; set; }

    public Action? OnOpenCollabFanOut { get; set; }

    public Action? OnOpenCollabConvergence { get; set; }

    public Action? OnRefreshCollab { get; set; }

    public Action<AwCollabApprovalRow, bool>? OnCollabApprovalDecision { get; set; }

    public Action<AwCollabTaskRow>? OnFocusCollabTask { get; set; }

    public Action<AwCollabTaskRow>? OnCancelCollabTask { get; set; }

    public Action? OnRefreshSchedules { get; set; }

    public Action<AwScheduleRow>? OnRunScheduleNow { get; set; }

    public Action<AwScheduleRow>? OnDeleteSchedule { get; set; }

    public Action<AwScheduleRow>? OnToggleScheduleEnabled { get; set; }

    public Action<AwScheduleRow>? OnSaveSchedule { get; set; }

    public Action<AwScheduleRunRow>? OnOpenScheduleRunSession { get; set; }

    public Node? TopBarTrailing { get; set; }

    /// <summary>Optional chrome/plugin-surface fingerprint supplied by hosts (e.g. Shell) so unrelated parent renders skip rebuilding Explorer.</summary>
    public int? TopBarChromeKey { get; set; }

    public Action? OnTopBarDragStart { get; set; }

    public Action? OnTopBarDoubleClick { get; set; }

    protected override void OnMount()
    {
        AwExplorerStyles.EnsureRegistered();
        _stageTransition = new AwProjectSwitchMotion.ContentEntranceTransition(
            () => _stageMotionRef.Current,
            () => Root,
            () => ClockOverride,
            () => AwProjectSwitchMotion.ResolveEffectiveMotionLevel(Root, MotionLevelOverride, ClockOverride));
        _lastProjectPath = State.ProjectPath;
        _lastActiveTabKey = ResolveActiveTabKey(State);
        _lastTabIndex = ResolveTabIndex(State, _lastActiveTabKey);
        SubscribeState(State);
    }

    protected override void OnUnmount()
    {
        UnsubscribeState();
        _stageTransition?.Dispose();
        _stageTransition = null;
    }

    protected override Node Build()
    {
        AwExplorerStyles.EnsureRegistered();
        SubscribeState(State);

        var activeTabKey = ResolveActiveTabKey(State);

        var root = new Div
        {
            Class = "octopus-explorer-root",
            Attributes =
            {
                ["data-slot"] = "explorer-panel-view",
                ["data-active-tab"] = activeTabKey,
            },
            Children = { BuildTabBar(activeTabKey) },
        };

        if (State.ShouldShowWorkspaceBanner)
        {
            root.Children.Add(BuildWorkspaceBanner());
        }

        root.Children.Add(new Div
        {
            Class = "octopus-explorer-stage",
            Attributes = { ["data-slot"] = "explorer-content-stage" },
            Children =
            {
                new Div
                {
                    Key = "explorer-stage-motion",
                    Ref = _stageMotionRef,
                    Class = "octopus-explorer-stage-motion",
                    Children =
                    {
                        new Div
                        {
                            Key = $"pane-{activeTabKey}",
                            Class = "octopus-explorer-stage-pane",
                            Children = { BuildActiveContent() },
                        },
                    },
                },
            },
        });

        return root;
    }

    protected override bool PropsEqual(Component other) =>
        other is AwExplorerPanelView o
        && ReferenceEquals(State, o.State)
        && SwitchDirection == o.SwitchDirection
        && ReferenceEquals(ClockOverride, o.ClockOverride)
        && ReferenceEquals(MotionLevelOverride, o.MotionLevelOverride)
        && (TopBarChromeKey.HasValue && o.TopBarChromeKey.HasValue
            ? TopBarChromeKey.Value == o.TopBarChromeKey.Value
            : ReferenceEquals(TopBarTrailing, o.TopBarTrailing));

    protected override void AdoptProps(Component other)
    {
        var o = (AwExplorerPanelView)other;
        State = o.State;
        SwitchDirection = o.SwitchDirection;
        ClockOverride = o.ClockOverride;
        MotionLevelOverride = o.MotionLevelOverride;
        RenderPluginPanel = o.RenderPluginPanel;
        OnOpenFile = o.OnOpenFile;
        OnPreviewHtml = o.OnPreviewHtml;
        OnCopyFilePath = o.OnCopyFilePath;
        OnCopyRelativePath = o.OnCopyRelativePath;
        OnRevealFile = o.OnRevealFile;
        OnDragFileToSession = o.OnDragFileToSession;
        ResolveFileDecoration = o.ResolveFileDecoration;
        OnUploadDroppedFiles = o.OnUploadDroppedFiles;
        OnExpandDirectory = o.OnExpandDirectory;
        OnCreateFileRequested = o.OnCreateFileRequested;
        OnCreateFolderRequested = o.OnCreateFolderRequested;
        OnRenameNodeRequested = o.OnRenameNodeRequested;
        OnDeleteNodeRequested = o.OnDeleteNodeRequested;
        OnOpenExternalRequested = o.OnOpenExternalRequested;
        OnShowGitDiffRequested = o.OnShowGitDiffRequested;
        OnRefreshFiles = o.OnRefreshFiles;
        OnUploadFiles = o.OnUploadFiles;
        OnLocateActiveFile = o.OnLocateActiveFile;
        OnRevealProject = o.OnRevealProject;
        OnFetchBackWorkspace = o.OnFetchBackWorkspace;
        OnOpenGitDiff = o.OnOpenGitDiff;
        OnOpenGitSourceFile = o.OnOpenGitSourceFile;
        OnStageGitChange = o.OnStageGitChange;
        OnUnstageGitChange = o.OnUnstageGitChange;
        OnStageAllGitChanges = o.OnStageAllGitChanges;
        OnUnstageAllGitChanges = o.OnUnstageAllGitChanges;
        OnDiscardGitChange = o.OnDiscardGitChange;
        OnDiscardGitGroup = o.OnDiscardGitGroup;
        OnCommitGitRepository = o.OnCommitGitRepository;
        OnToggleGitAmend = o.OnToggleGitAmend;
        OnFetchGitRepository = o.OnFetchGitRepository;
        OnPullGitRepository = o.OnPullGitRepository;
        OnPushGitRepository = o.OnPushGitRepository;
        OnRefreshGitRepository = o.OnRefreshGitRepository;
        OnSwitchGitBranch = o.OnSwitchGitBranch;
        OnCreateGitBranch = o.OnCreateGitBranch;
        OnDeleteGitBranch = o.OnDeleteGitBranch;
        OnMergeGitBranch = o.OnMergeGitBranch;
        OnRebaseGitOnto = o.OnRebaseGitOnto;
        OnStashGitRepository = o.OnStashGitRepository;
        OnStashPopGitRepository = o.OnStashPopGitRepository;
        OnCreateGitPullRequest = o.OnCreateGitPullRequest;
        OnOpenGitPullRequest = o.OnOpenGitPullRequest;
        OnToggleGitBranchGraph = o.OnToggleGitBranchGraph;
        OnContinueGitOperation = o.OnContinueGitOperation;
        OnAbortGitOperation = o.OnAbortGitOperation;
        OnSkipGitOperation = o.OnSkipGitOperation;
        OnResolveGitConflictUseOurs = o.OnResolveGitConflictUseOurs;
        OnResolveGitConflictUseTheirs = o.OnResolveGitConflictUseTheirs;
        OnOpenGitThreeWayMerge = o.OnOpenGitThreeWayMerge;
        OnToggleCommitFiles = o.OnToggleCommitFiles;
        OnOpenCommitFileDiff = o.OnOpenCommitFileDiff;
        OnLoadMoreCommits = o.OnLoadMoreCommits;
        OnOpenSearchMatch = o.OnOpenSearchMatch;
        OnSearchSubmitted = o.OnSearchSubmitted;
        OnContentReplaceAll = o.OnContentReplaceAll;
        OnReplaceAllRequested = o.OnReplaceAllRequested;
        OnReplaceInFileRequested = o.OnReplaceInFileRequested;
        OnUndoReplaceRequested = o.OnUndoReplaceRequested;
        OnToggleTunnel = o.OnToggleTunnel;
        OnOpenTunnelPreview = o.OnOpenTunnelPreview;
        OnAddTunnel = o.OnAddTunnel;
        OnEditTunnel = o.OnEditTunnel;
        OnDeleteTunnel = o.OnDeleteTunnel;
        OnStartAllTunnels = o.OnStartAllTunnels;
        OnStopAllTunnels = o.OnStopAllTunnels;
        OnRefreshSessions = o.OnRefreshSessions;
        OnContinueSession = o.OnContinueSession;
        OnOpenCollabFanOut = o.OnOpenCollabFanOut;
        OnOpenCollabConvergence = o.OnOpenCollabConvergence;
        OnRefreshCollab = o.OnRefreshCollab;
        OnCollabApprovalDecision = o.OnCollabApprovalDecision;
        OnFocusCollabTask = o.OnFocusCollabTask;
        OnCancelCollabTask = o.OnCancelCollabTask;
        OnRefreshSchedules = o.OnRefreshSchedules;
        OnRunScheduleNow = o.OnRunScheduleNow;
        OnDeleteSchedule = o.OnDeleteSchedule;
        OnToggleScheduleEnabled = o.OnToggleScheduleEnabled;
        OnSaveSchedule = o.OnSaveSchedule;
        OnOpenScheduleRunSession = o.OnOpenScheduleRunSession;
        TopBarTrailing = o.TopBarTrailing;
        TopBarChromeKey = o.TopBarChromeKey;
        OnTopBarDragStart = o.OnTopBarDragStart;
        OnTopBarDoubleClick = o.OnTopBarDoubleClick;
        SubscribeState(State);
        CheckAndTriggerStageMotion();
    }

    private Node BuildTabBar(string activeTabKey)
    {
        var (inlinePlugins, overflowPlugins) = State.SplitPluginPanels();
        var tabItems = BuildTabItems(inlinePlugins);

        var leftGroupChildren = new NodeList
        {
            new AwExplorerTabStrip
            {
                Items = tabItems,
                ActiveKey = activeTabKey,
                ClockOverride = ClockOverride,
                MotionLevelOverride = MotionLevelOverride,
            },
        };

        if (overflowPlugins.Count > 0)
        {
            var overflowItems = new List<ArcMenuItem>();
            foreach (var plugin in overflowPlugins)
            {
                var panelId = plugin.Id;
                overflowItems.Add(new ArcMenuItem(
                    Id: $"select-{panelId}",
                    Label: plugin.Title,
                    Icon: ResolvePluginIcon(plugin.IconName),
                    OnClick: () => State.SelectPluginPanel(panelId)));
                overflowItems.Add(new ArcMenuItem(
                    Id: $"pin-first-{panelId}",
                    Label: AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
                        ? $"置顶「{plugin.Title}」"
                        : $"Pin \"{plugin.Title}\" first",
                    Icon: ArcIcons.Pin,
                    OnClick: () => State.MovePluginPanel(panelId, 0)));
            }

            var overflowTip = AppLangResources.Get(AppLangResourceKind.ExplorerPluginOverflowTooltip);
            leftGroupChildren.Add(new Div
            {
                Attributes =
                {
                    ["data-slot"] = "plugin-overflow-button",
                    ["data-overflow-count"] = overflowPlugins.Count.ToString(CultureInfo.InvariantCulture),
                    ["title"] = overflowTip,
                },
                Children =
                {
                    new DropdownMenu
                    {
                        Trigger = new Div
                        {
                            Class = "octopus-explorer-icon-btn",
                            Attributes =
                            {
                                ["aria-label"] = overflowTip,
                                ["title"] = overflowTip,
                            },
                            Children = new NodeList { new Icon { Document = ArcIcons.Ellipsis, Size = "14px" } },
                        },
                        Items = overflowItems,
                    },
                },
            });
        }

        var tabBarChildren = new NodeList
        {
            new Div
            {
                Style = "display: flex; flex-direction: row; align-items: center; gap: 4px; min-width: 0; overflow: hidden;",
                Attributes = { ["data-window-region"] = "client" },
                OnPointerDown = e => e.StopPropagation(),
                Children = leftGroupChildren,
            },
            new Div
            {
                Style = "flex: 1; height: 100%; min-width: 8px;",
                Attributes = { ["data-window-region"] = "caption" },
            },
        };

        if (TopBarTrailing is not null)
        {
            tabBarChildren.Add(new Div
            {
                Style = "display: flex; flex-direction: row; align-items: center; gap: 3px; flex-shrink: 0;",
                Attributes = { ["data-window-region"] = "client" },
                OnPointerDown = e => e.StopPropagation(),
                Children = { TopBarTrailing },
            });
        }

        return new Div
        {
            Class = "octopus-explorer-tabbar",
            Attributes =
            {
                ["data-slot"] = "explorer-tab-bar",
                ["data-window-region"] = "caption",
                ["data-inline-plugin-count"] = inlinePlugins.Count.ToString(CultureInfo.InvariantCulture),
                ["data-overflow-plugin-count"] = overflowPlugins.Count.ToString(CultureInfo.InvariantCulture),
            },
            OnPointerDown = e =>
            {
                if (e.Button == PointerButtons.Left)
                {
                    OnTopBarDragStart?.Invoke();
                }
            },
            OnDoubleTap = _ => OnTopBarDoubleClick?.Invoke(),
            Children = tabBarChildren,
        };
    }

    private List<AwExplorerTabItem> BuildTabItems(IReadOnlyList<AwPluginPanelTabDescriptor> inlinePlugins)
    {
        var items = new List<AwExplorerTabItem>(6 + inlinePlugins.Count)
        {
            new(
                Key: "files",
                Label: AppLangResources.Get(AppLangResourceKind.ExplorerTabFiles),
                Tooltip: AppLangResources.Get(AppLangResourceKind.ExplorerTabFiles),
                Icon: ArcIcons.FolderOpen,
                Slot: "explorer-tab-files",
                OnClick: () => State.SelectBuiltInTab(AwExplorerTabKind.Files)),
        };

        if (State.HasGitRepositories)
        {
            var gitCount = State.TotalGitChangeCount;
            items.Add(new AwExplorerTabItem(
                Key: "git",
                Label: AppLangResources.Get(AppLangResourceKind.ExplorerTabChanges),
                Tooltip: AppLangResources.Get(AppLangResourceKind.ExplorerTabGit),
                Icon: ArcIcons.GitBranch,
                Slot: "explorer-tab-git",
                BadgeCount: gitCount > 0 ? gitCount : null,
                OnClick: () => State.SelectBuiltInTab(AwExplorerTabKind.Git)));
        }

        items.Add(new AwExplorerTabItem(
            Key: "sessions",
            Label: AppLangResources.Get(AppLangResourceKind.ExplorerTabSessions),
            Tooltip: AppLangResources.Get(AppLangResourceKind.ExplorerTabSessions),
            Icon: AwExplorerIcons.History,
            Slot: "explorer-tab-sessions",
            OnClick: () => State.SelectBuiltInTab(AwExplorerTabKind.Sessions)));

        items.Add(new AwExplorerTabItem(
            Key: "collab",
            Label: AppLangResources.Get(AppLangResourceKind.ExplorerTabCollab),
            Tooltip: AppLangResources.Get(AppLangResourceKind.ExplorerTabCollabTip),
            Icon: ArcIcons.Activity,
            Slot: "explorer-tab-collab",
            OnClick: () => State.SelectBuiltInTab(AwExplorerTabKind.Collab)));

        items.Add(new AwExplorerTabItem(
            Key: "schedules",
            Label: AppLangResources.Get(AppLangResourceKind.ExplorerTabSchedules),
            Tooltip: AppLangResources.Get(AppLangResourceKind.ExplorerTabSchedulesTip),
            Icon: AwExplorerIcons.CalendarClock,
            Slot: "explorer-tab-schedules",
            OnClick: () => State.SelectBuiltInTab(AwExplorerTabKind.Schedules)));

        var isZh = AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        items.Add(new AwExplorerTabItem(
            Key: "runconfigs",
            Label: isZh ? "运行" : "Run",
            Tooltip: isZh ? "运行配置" : "Run Configurations",
            Icon: ArcIcons.Play,
            Slot: "explorer-tab-runconfigs",
            OnClick: () => State.SelectBuiltInTab(AwExplorerTabKind.RunConfigs)));

        if (State.ShowTunnelsTab || State.Tunnels.Count > 0)
        {
            items.Add(new AwExplorerTabItem(
                Key: "tunnels",
                Label: AppLangResources.Get(AppLangResourceKind.ExplorerTabTunnels),
                Tooltip: AppLangResources.Get(AppLangResourceKind.ExplorerTabTunnels),
                Icon: ArcIcons.Server,
                Slot: "explorer-tab-tunnels",
                OnClick: () => State.SelectBuiltInTab(AwExplorerTabKind.Tunnels)));
        }

        for (var i = 0; i < inlinePlugins.Count; i++)
        {
            var plugin = inlinePlugins[i];
            var panelId = plugin.Id;
            items.Add(new AwExplorerTabItem(
                Key: $"plugin:{panelId}",
                Label: plugin.Title,
                Tooltip: plugin.Title,
                Icon: ResolvePluginIcon(plugin.IconName),
                Slot: "explorer-plugin-tab",
                PluginPanelId: panelId,
                OnClick: () => State.SelectPluginPanel(panelId)));
        }

        return items;
    }

    private static string ResolveActiveTabKey(AwExplorerPanelState state) =>
        state.ActiveTab == AwExplorerTabKind.Plugin
            ? $"plugin:{state.ActivePluginPanelId}"
            : state.ActiveTab.ToString().ToLowerInvariant();

    private static int ResolveTabIndex(AwExplorerPanelState state, string activeTabKey)
    {
        var idx = 0;
        if (string.Equals(activeTabKey, "files", StringComparison.Ordinal))
        {
            return idx;
        }

        idx++;
        if (state.HasGitRepositories)
        {
            if (string.Equals(activeTabKey, "git", StringComparison.Ordinal))
            {
                return idx;
            }

            idx++;
        }

        if (string.Equals(activeTabKey, "sessions", StringComparison.Ordinal))
        {
            return idx;
        }

        idx++;
        if (string.Equals(activeTabKey, "collab", StringComparison.Ordinal))
        {
            return idx;
        }

        idx++;
        if (string.Equals(activeTabKey, "schedules", StringComparison.Ordinal))
        {
            return idx;
        }

        idx++;
        if (string.Equals(activeTabKey, "runconfigs", StringComparison.Ordinal))
        {
            return idx;
        }

        idx++;
        if (state.ShowTunnelsTab || state.Tunnels.Count > 0)
        {
            if (string.Equals(activeTabKey, "tunnels", StringComparison.Ordinal))
            {
                return idx;
            }

            idx++;
        }

        var (inlinePlugins, _) = state.SplitPluginPanels();
        for (var i = 0; i < inlinePlugins.Count; i++)
        {
            if (string.Equals(activeTabKey, $"plugin:{inlinePlugins[i].Id}", StringComparison.Ordinal))
            {
                return idx + i;
            }
        }

        return -1;
    }

    private void CheckAndTriggerStageMotion()
    {
        if (!IsMounted || _stageTransition is null)
        {
            return;
        }

        var nextPath = State.ProjectPath;
        var nextTabKey = ResolveActiveTabKey(State);
        var nextTabIndex = ResolveTabIndex(State, nextTabKey);

        var projectSwitched = !string.IsNullOrEmpty(_lastProjectPath)
            && !string.IsNullOrEmpty(nextPath)
            && !string.Equals(_lastProjectPath, nextPath, StringComparison.Ordinal);

        if (projectSwitched)
        {
            _lastProjectPath = nextPath;
            _lastActiveTabKey = nextTabKey;
            _lastTabIndex = nextTabIndex;
            _stageTransition.Play(SwitchDirection, AwProjectSwitchMotion.SidePanelEnterOffset, horizontal: false);
            return;
        }

        if (string.IsNullOrEmpty(nextPath) && !string.IsNullOrEmpty(_lastProjectPath))
        {
            _lastProjectPath = nextPath;
            _lastActiveTabKey = nextTabKey;
            _lastTabIndex = nextTabIndex;
            _stageTransition.CancelAndReset();
            return;
        }

        _lastProjectPath = nextPath;

        if (!string.Equals(_lastActiveTabKey, nextTabKey, StringComparison.Ordinal))
        {
            var prevIndex = _lastTabIndex;
            _lastActiveTabKey = nextTabKey;
            _lastTabIndex = nextTabIndex;

            var direction = prevIndex >= 0 && nextTabIndex >= 0 && nextTabIndex != prevIndex
                ? (nextTabIndex > prevIndex ? 1 : -1)
                : 1;
            _stageTransition.Play(direction, AwProjectSwitchMotion.TabStageEnterOffset, horizontal: true);
        }
        else
        {
            _lastTabIndex = nextTabIndex;
        }
    }

    private Node BuildWorkspaceBanner()
    {
        var bannerClass = State.IsCloudWorkspace
            ? "octopus-ws-banner cloud"
            : State.IsRemoteWorkspace
                ? "octopus-ws-banner peer"
                : "octopus-ws-banner";

        var bannerChildren = new NodeList();
        var showFetchBack = State.IsWorktreeWorkspace || (State.IsRemoteWorkspace && OnFetchBackWorkspace is not null);
        var fetchBackRendered = false;

        if (State.IsRemoteWorkspace && !string.IsNullOrWhiteSpace(State.RemoteHostLabel))
        {
            var hostRowChildren = new NodeList
            {
                new Div
                {
                    Style = "display: flex; flex-direction: row; align-items: center; gap: 5px; flex: 1; min-width: 0;",
                    Children =
                    {
                        new Icon
                        {
                            Document = State.IsCloudWorkspace ? ArcIcons.Cloud : ArcIcons.Server,
                            Size = "12px",
                        },
                        new Span
                        {
                            Style = "font-size: var(--arc-type-xs, 11px); font-weight: 700; color: var(--arc-accent-strong); white-space: nowrap; overflow: hidden; text-overflow: ellipsis;",
                            Children = { new Text(State.RemoteHostLabel!) },
                        },
                    },
                },
            };

            if (showFetchBack)
            {
                hostRowChildren.Add(BuildFetchBackButton());
                fetchBackRendered = true;
            }

            bannerChildren.Add(new Div
            {
                Style = "display: flex; flex-direction: row; align-items: center; justify-content: space-between; gap: 6px;",
                Children = hostRowChildren,
            });
        }

        if (!string.IsNullOrWhiteSpace(State.WorkspaceBranchBanner))
        {
            var branchRowChildren = new NodeList
            {
                new Div
                {
                    Style = "display: flex; flex-direction: row; align-items: center; gap: 5px; flex: 1; min-width: 0;",
                    Children =
                    {
                        new Icon { Document = ArcIcons.GitBranch, Size = "12px" },
                        new Span
                        {
                            Style = "font-size: var(--arc-type-xs, 11px); font-weight: 600; color: var(--arc-foreground); white-space: nowrap; overflow: hidden; text-overflow: ellipsis;",
                            Children = { new Text(State.WorkspaceBranchBanner!) },
                        },
                    },
                },
            };

            if (showFetchBack && !fetchBackRendered)
            {
                branchRowChildren.Add(BuildFetchBackButton());
                fetchBackRendered = true;
            }

            bannerChildren.Add(new Div
            {
                Style = "display: flex; flex-direction: row; align-items: center; justify-content: space-between; gap: 6px;",
                Children = branchRowChildren,
            });
        }
        else if (showFetchBack && !fetchBackRendered)
        {
            bannerChildren.Add(new Div
            {
                Style = "display: flex; flex-direction: row; align-items: center; justify-content: flex-end;",
                Children = { BuildFetchBackButton() },
            });
        }

        if (State.IsRemoteWorkspace && !string.IsNullOrWhiteSpace(State.ProjectPath))
        {
            bannerChildren.Add(new Span
            {
                Style = "font-family: var(--arc-font-mono); font-size: 10px; color: var(--arc-text-muted); white-space: nowrap; overflow: hidden; text-overflow: ellipsis;",
                Children = { new Text(State.ProjectPath) },
            });
        }

        return new Div
        {
            Class = bannerClass,
            Attributes =
            {
                ["data-slot"] = "explorer-workspace-banner",
                ["title"] = State.ProjectPath,
            },
            Children = bannerChildren,
        };
    }

    private Node BuildFetchBackButton()
    {
        var label = AppLangResources.Get(AppLangResourceKind.ExplorerFetchBackShort);
        return new ArcButton
        {
            Variant = ButtonVariant.Secondary,
            Size = ControlSize.Small,
            OnClick = _ => OnFetchBackWorkspace?.Invoke(),
            Rest = new AttributeDictionary
            {
                ["data-slot"] = "explorer-fetch-back-btn",
                ["title"] = label,
            },
            Children = new NodeList
            {
                new Icon { Document = ArcIcons.Download, Size = "11px" },
                new Span { Style = "margin-left: 3px; font-size: 10.5px;", Children = { new Text(label) } },
            },
        };
    }

    private Node BuildActiveContent()
    {
        var effectiveReplaceAll = OnReplaceAllRequested ?? OnContentReplaceAll;

        return State.ActiveTab switch
        {
            AwExplorerTabKind.Files => new AwFileTreeView
            {
                RootNodes = State.RootFiles,
                NameSearchResults = State.NameSearchResults,
                ProjectName = State.ResolvedProjectName,
                ProjectPath = State.ProjectPath,
                IsGitRepository = State.HasGitRepositories,
                IsLoading = State.IsLoadingFiles,
                IsSearching = State.IsSearching,
                ShowGitStatus = State.ShowGitStatus,
                ShowHiddenFiles = State.ShowHiddenFiles,
                CanLocateActiveFile = !string.IsNullOrWhiteSpace(State.SelectedFilePath) || OnLocateActiveFile is not null,
                SearchMode = State.SearchMode,
                FilterText = State.FileFilterText,
                ContentQuery = State.SearchQuery,
                ContentIncludeGlob = State.SearchIncludeGlob,
                ContentExcludeGlob = State.SearchExcludeGlob,
                ContentReplaceText = State.SearchReplaceText,
                ContentCaseSensitive = State.SearchCaseSensitive,
                ContentWholeWord = State.SearchWholeWord,
                ContentUseRegex = State.SearchUseRegex,
                ShowContentFilters = State.ShowSearchFilters,
                ShowContentReplace = State.ShowSearchReplace,
                ContentResults = State.SearchResults,
                ContentSearchError = State.SearchError,
                IsContentSearchTruncated = State.IsSearchTruncated,
                CanUndoLastReplace = State.CanUndoLastReplace,
                LastReplaceSummary = State.LastReplaceSummary,
                SelectedPath = State.SelectedFilePath,
                OnSearchModeChanged = mode => State.SearchMode = mode,
                OnToggleGitStatus = show => State.ShowGitStatus = show,
                OnToggleHiddenFiles = show => State.ShowHiddenFiles = show,
                OnUploadFiles = OnUploadFiles,
                OnLocateActiveFile = OnLocateActiveFile,
                OnRevealProject = OnRevealProject,
                OnFilterChanged = v => State.FileFilterText = v,
                OnContentQueryChanged = v => State.SearchQuery = v,
                OnContentIncludeGlobChanged = v => State.SearchIncludeGlob = v,
                OnContentExcludeGlobChanged = v => State.SearchExcludeGlob = v,
                OnContentReplaceTextChanged = v => State.SearchReplaceText = v,
                OnContentShowFiltersChanged = v => State.ShowSearchFilters = v,
                OnContentShowReplaceChanged = v => State.ShowSearchReplace = v,
                OnContentCaseSensitiveChanged = v => State.SearchCaseSensitive = v,
                OnContentWholeWordChanged = v => State.SearchWholeWord = v,
                OnContentUseRegexChanged = v => State.SearchUseRegex = v,
                OnContentSearchSubmitted = OnSearchSubmitted,
                OnContentReplaceAllRequested = effectiveReplaceAll,
                OnContentReplaceInFileRequested = OnReplaceInFileRequested,
                OnContentUndoReplaceRequested = OnUndoReplaceRequested,
                OnContentMatchClicked = OnOpenSearchMatch,
                OnExpandDirectory = OnExpandDirectory,
                OnCreateFileRequested = OnCreateFileRequested,
                OnCreateFolderRequested = OnCreateFolderRequested,
                OnRenameNodeRequested = OnRenameNodeRequested,
                OnDeleteNodeRequested = OnDeleteNodeRequested,
                OnOpenExternalRequested = OnOpenExternalRequested,
                OnShowGitDiffRequested = OnShowGitDiffRequested,
                OnNodeSelected = n => State.SelectedFilePath = n.FullPath,
                OnOpenFile = OnOpenFile,
                OnPreviewHtml = OnPreviewHtml,
                OnCopyPath = OnCopyFilePath,
                OnCopyRelativePath = OnCopyRelativePath,
                OnRevealInFileManager = OnRevealFile,
                OnDragToSession = OnDragFileToSession,
                ResolveFileDecoration = ResolveFileDecoration,
                OnUploadDroppedFiles = OnUploadDroppedFiles,
                OnRefresh = OnRefreshFiles,
                OnCollapseAll = () =>
                {
                    State.CollapseAllFolders();
                    Invalidate();
                },
            },
            AwExplorerTabKind.Git => new AwGitRepositoriesView
            {
                Repositories = State.GitRepositories,
                IsLoading = State.IsLoadingGit,
                OnOpenDiff = OnOpenGitDiff,
                OnOpenSourceFile = OnOpenGitSourceFile,
                OnStageChange = OnStageGitChange,
                OnUnstageChange = OnUnstageGitChange,
                OnStageAll = OnStageAllGitChanges,
                OnUnstageAll = OnUnstageAllGitChanges,
                OnDiscardChange = OnDiscardGitChange,
                OnDiscardGroup = OnDiscardGitGroup,
                OnCommitRequested = OnCommitGitRepository,
                OnToggleAmend = OnToggleGitAmend,
                OnFetchRepository = OnFetchGitRepository,
                OnPullRepository = OnPullGitRepository,
                OnPushRepository = OnPushGitRepository,
                OnRefreshRepository = OnRefreshGitRepository,
                OnSwitchBranch = OnSwitchGitBranch,
                OnCreateBranch = OnCreateGitBranch,
                OnDeleteBranch = OnDeleteGitBranch,
                OnMergeBranch = OnMergeGitBranch,
                OnRebaseOnto = OnRebaseGitOnto,
                OnStash = OnStashGitRepository,
                OnStashPop = OnStashPopGitRepository,
                OnCreatePullRequest = OnCreateGitPullRequest,
                OnOpenPullRequest = OnOpenGitPullRequest,
                OnToggleBranchGraph = OnToggleGitBranchGraph,
                OnContinueOperation = OnContinueGitOperation,
                OnAbortOperation = OnAbortGitOperation,
                OnSkipOperation = OnSkipGitOperation,
                OnResolveConflictUseOurs = OnResolveGitConflictUseOurs,
                OnResolveConflictUseTheirs = OnResolveGitConflictUseTheirs,
                OnOpenThreeWayMerge = OnOpenGitThreeWayMerge,
                OnToggleCommitFiles = OnToggleCommitFiles,
                OnOpenCommitFileDiff = OnOpenCommitFileDiff,
                OnLoadMoreCommits = OnLoadMoreCommits,
            },
            AwExplorerTabKind.Sessions => new AwSessionsPanelView
            {
                State = State.Sessions,
                WorkspaceFilter = State.SessionWorkspaceFilter,
                AvailableWorkspaces = State.AvailableSessionWorkspaces,
                OnWorkspaceFilterChanged = ws => State.SessionWorkspaceFilter = ws,
                OnRefresh = OnRefreshSessions,
                OnContinueSession = OnContinueSession,
            },
            AwExplorerTabKind.Collab => new AwCollabPanelView
            {
                State = State.Collab,
                OnOpenFanOut = OnOpenCollabFanOut,
                OnOpenConvergence = OnOpenCollabConvergence,
                OnRefresh = OnRefreshCollab,
                OnApprovalDecision = OnCollabApprovalDecision,
                OnFocusTask = OnFocusCollabTask,
                OnCancelTask = OnCancelCollabTask,
            },
            AwExplorerTabKind.Schedules => new AwSchedulesPanelView
            {
                State = State.Schedules,
                OnRefresh = OnRefreshSchedules,
                OnRunNow = OnRunScheduleNow,
                OnDelete = OnDeleteSchedule,
                OnToggleEnabled = OnToggleScheduleEnabled,
                OnSaveSchedule = OnSaveSchedule,
                OnOpenRunSession = OnOpenScheduleRunSession,
            },
            AwExplorerTabKind.Search => new AwSearchPanelView
            {
                Query = State.SearchQuery,
                IncludeGlob = State.SearchIncludeGlob,
                ExcludeGlob = State.SearchExcludeGlob,
                ReplaceText = State.SearchReplaceText,
                ShowFilters = State.ShowSearchFilters,
                ShowReplace = State.ShowSearchReplace,
                CaseSensitive = State.SearchCaseSensitive,
                WholeWord = State.SearchWholeWord,
                UseRegex = State.SearchUseRegex,
                IsSearching = State.IsSearching,
                SearchError = State.SearchError,
                IsSearchTruncated = State.IsSearchTruncated,
                CanUndoLastReplace = State.CanUndoLastReplace,
                LastReplaceSummary = State.LastReplaceSummary,
                Results = State.SearchResults,
                OnQueryChanged = v => State.SearchQuery = v,
                OnIncludeGlobChanged = v => State.SearchIncludeGlob = v,
                OnExcludeGlobChanged = v => State.SearchExcludeGlob = v,
                OnReplaceTextChanged = v => State.SearchReplaceText = v,
                OnShowFiltersChanged = v => State.ShowSearchFilters = v,
                OnShowReplaceChanged = v => State.ShowSearchReplace = v,
                OnCaseSensitiveChanged = v => State.SearchCaseSensitive = v,
                OnWholeWordChanged = v => State.SearchWholeWord = v,
                OnUseRegexChanged = v => State.SearchUseRegex = v,
                OnSearchSubmitted = OnSearchSubmitted,
                OnReplaceAllRequested = effectiveReplaceAll,
                OnReplaceInFileRequested = OnReplaceInFileRequested,
                OnUndoReplaceRequested = OnUndoReplaceRequested,
                OnMatchClicked = OnOpenSearchMatch,
            },
            AwExplorerTabKind.Tunnels => new AwTunnelsPanelView
            {
                Tunnels = State.Tunnels,
                OnToggleTunnel = OnToggleTunnel,
                OnOpenPreviewUrl = OnOpenTunnelPreview,
                OnAddTunnel = OnAddTunnel,
                OnEditTunnel = OnEditTunnel,
                OnDeleteTunnel = OnDeleteTunnel,
                OnStartAllTunnels = OnStartAllTunnels,
                OnStopAllTunnels = OnStopAllTunnels,
            },
            AwExplorerTabKind.RunConfigs => new AwRunConfigsView
            {
                State = State.RunConfigs,
            },
            AwExplorerTabKind.Plugin => BuildPluginPanelContent(),
            _ => new EmptyState { Icon = ArcIcons.Folder, Description = "Select a tab." },
        };
    }

    private Node BuildPluginPanelContent()
    {
        if (!string.IsNullOrWhiteSpace(State.ActivePluginPanelId)
            && RenderPluginPanel?.Invoke(State.ActivePluginPanelId!) is { } panelNode)
        {
            return new Div
            {
                Attributes =
                {
                    ["data-slot"] = "explorer-plugin-panel-slot",
                    ["data-plugin-panel-id"] = State.ActivePluginPanelId!,
                },
                Style = "display: flex; flex: 1; min-height: 0; width: 100%;",
                Children = { panelNode },
            };
        }

        return new EmptyState
        {
            Icon = AwExplorerIcons.Blocks,
            Title = "Plugin Panel",
            Description = State.ActivePluginPanelId ?? "No plugin panel selected.",
        };
    }

    private static SvgDocument ResolvePluginIcon(string? iconName) => iconName?.Trim().ToLowerInvariant() switch
    {
        "activity" => ArcIcons.Activity,
        "bar-chart" or "chartbar" => ArcIcons.ChartBar,
        "line-chart" or "chartline" => ArcIcons.ChartLine,
        "blocks" => AwExplorerIcons.Blocks,
        "bug" => ArcIcons.Bug,
        "cpu" => ArcIcons.Cpu,
        "database" => ArcIcons.Database,
        "globe" => ArcIcons.Globe,
        "layers" => ArcIcons.Layers,
        "sparkles" => ArcIcons.Sparkles,
        "terminal" => ArcIcons.Terminal,
        "wrench" => ArcIcons.Wrench,
        _ => AwExplorerIcons.Blocks,
    };

    private void HandleStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AwExplorerPanelState.ProjectPath)
            or nameof(AwExplorerPanelState.ActiveTab)
            or nameof(AwExplorerPanelState.ActivePluginPanelId))
        {
            CheckAndTriggerStageMotion();
        }

        Invalidate();
    }

    private void HandleCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => Invalidate();

    private void HandleGitRepositoriesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        SyncGitRepositorySubscriptions();
        Invalidate();
    }

    private void SyncGitRepositorySubscriptions()
    {
        foreach (var repo in _subscribedRepos)
        {
            repo.PropertyChanged -= HandleStateChanged;
            repo.StagedChanges.CollectionChanged -= HandleCollectionChanged;
            repo.UnstagedChanges.CollectionChanged -= HandleCollectionChanged;
            repo.CommitEntries.CollectionChanged -= HandleCollectionChanged;
            repo.BranchGraphCommits.CollectionChanged -= HandleCollectionChanged;
        }

        _subscribedRepos.Clear();
        if (_subscribedState is null)
        {
            return;
        }

        foreach (var repo in _subscribedState.GitRepositories)
        {
            repo.PropertyChanged += HandleStateChanged;
            repo.StagedChanges.CollectionChanged += HandleCollectionChanged;
            repo.UnstagedChanges.CollectionChanged += HandleCollectionChanged;
            repo.CommitEntries.CollectionChanged += HandleCollectionChanged;
            repo.BranchGraphCommits.CollectionChanged += HandleCollectionChanged;
            _subscribedRepos.Add(repo);
        }
    }

    private void SubscribeState(AwExplorerPanelState target)
    {
        if (ReferenceEquals(_subscribedState, target))
        {
            return;
        }

        UnsubscribeState();
        _subscribedState = target;
        _subscribedState.PropertyChanged += HandleStateChanged;
        _subscribedState.RootFiles.CollectionChanged += HandleCollectionChanged;
        _subscribedState.NameSearchResults.CollectionChanged += HandleCollectionChanged;
        _subscribedState.GitRepositories.CollectionChanged += HandleGitRepositoriesChanged;
        _subscribedState.SearchResults.CollectionChanged += HandleCollectionChanged;
        _subscribedState.Tunnels.CollectionChanged += HandleCollectionChanged;
        _subscribedState.PluginPanels.CollectionChanged += HandleCollectionChanged;
        _subscribedState.Sessions.PropertyChanged += HandleStateChanged;
        _subscribedState.Sessions.Agents.CollectionChanged += HandleCollectionChanged;
        _subscribedState.AvailableSessionWorkspaces.CollectionChanged += HandleCollectionChanged;
        _subscribedState.Collab.PropertyChanged += HandleStateChanged;
        _subscribedState.Collab.PendingApprovals.CollectionChanged += HandleCollectionChanged;
        _subscribedState.Collab.Batches.CollectionChanged += HandleCollectionChanged;
        _subscribedState.Collab.StandaloneTasks.CollectionChanged += HandleCollectionChanged;
        _subscribedState.Schedules.PropertyChanged += HandleStateChanged;
        _subscribedState.Schedules.Schedules.CollectionChanged += HandleCollectionChanged;
        SyncGitRepositorySubscriptions();
    }

    private void UnsubscribeState()
    {
        if (_subscribedState is null)
        {
            return;
        }

        _subscribedState.PropertyChanged -= HandleStateChanged;
        _subscribedState.RootFiles.CollectionChanged -= HandleCollectionChanged;
        _subscribedState.NameSearchResults.CollectionChanged -= HandleCollectionChanged;
        _subscribedState.GitRepositories.CollectionChanged -= HandleGitRepositoriesChanged;
        _subscribedState.SearchResults.CollectionChanged -= HandleCollectionChanged;
        _subscribedState.Tunnels.CollectionChanged -= HandleCollectionChanged;
        _subscribedState.PluginPanels.CollectionChanged -= HandleCollectionChanged;
        _subscribedState.Sessions.PropertyChanged -= HandleStateChanged;
        _subscribedState.Sessions.Agents.CollectionChanged -= HandleCollectionChanged;
        _subscribedState.AvailableSessionWorkspaces.CollectionChanged -= HandleCollectionChanged;
        _subscribedState.Collab.PropertyChanged -= HandleStateChanged;
        _subscribedState.Collab.PendingApprovals.CollectionChanged -= HandleCollectionChanged;
        _subscribedState.Collab.Batches.CollectionChanged -= HandleCollectionChanged;
        _subscribedState.Collab.StandaloneTasks.CollectionChanged -= HandleCollectionChanged;
        _subscribedState.Schedules.PropertyChanged -= HandleStateChanged;
        _subscribedState.Schedules.Schedules.CollectionChanged -= HandleCollectionChanged;
        _subscribedState = null;
        SyncGitRepositorySubscriptions();
    }
}
