using AwA.Arc;
using AwA.Arc.Dock;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.App.Common;
using Octopus.App.Localization;
using Octopus.App.Shell;
using ArcButton = AwA.Arc.Button;

namespace Octopus.App.Workspace;

/// <summary>
/// Unified top-edge multi-tab split workspace host (<c>data-slot="octopus-workspace"</c>) built on
/// <see cref="AwDockLayoutView"/>.
/// The workspace reaches the window's top edge directly: its tab strip IS the top row (zero duplicate top bar),
/// hosting optional <see cref="TopLeading"/> (collapsed sidebar lead capsule) and <see cref="TopTrailing"/>
/// (plugin indicators, RunConfigs play button, right-panel toggle, and window captions).
/// 1:1 AwAUI counterpart of <c>WorkspaceView</c>.
/// </summary>
public sealed class AwWorkspaceView : Component
{
    private readonly Ref<Element> _motionHostRef = new();
    private AwProjectSwitchMotion.ContentEntranceTransition? _switchMotion;
    private string? _lastContextKey;
    private bool _lastIsBotMode;
    private long _lastCaptionDownMs;
    private int _dockChangeVersion;

    public AwProjectDockController? ProjectDock { get; set; }

    public AwBotDockController? BotDock { get; set; }

    public bool IsBotMode { get; set; }

    public bool HasBots { get; set; }

    public string? SelectedBotName { get; set; }

    public bool HasProject { get; set; } = true;

    public bool ShowTopStrip { get; set; } = true;

    /// <summary>Optional vertical switch direction (<c>+1</c> down rail, <c>-1</c> up rail, <c>0</c> default).</summary>
    public int SwitchDirection { get; set; }

    /// <summary>Optional test clock override for deterministic headless animation tests.</summary>
    public UIClock? ClockOverride { get; set; }

    /// <summary>Optional motion level override for deterministic tests.</summary>
    public Func<ArcMotionLevel>? MotionLevelOverride { get; set; }

    /// <summary>True while the workspace project/bot switch entrance transition is running.</summary>
    public bool IsSwitchAnimating => _switchMotion?.IsAnimating == true;

    public Node? TopLeading { get; set; }

    public Node? TopTrailing { get; set; }

    /// <summary>Optional chrome-state fingerprint supplied by hosts (e.g. Shell) so unrelated parent renders skip rebuilding the workspace.</summary>
    public int? TopBarChromeKey { get; set; }

    public Action? OnNewProject { get; set; }

    public Action? OnNewTerminal { get; set; }

    public Action? OnNewAgent { get; set; }

    public Action? OnNewBot { get; set; }

    public Action? OnOpenFile { get; set; }

    public Action<DockGroup?, double>? OnAddTabRequested { get; set; }

    public Action? OnDragStart { get; set; }

    public Action? OnTitleDoubleClick { get; set; }

    public Action<DockPane?>? OnActivePaneChanged { get; set; }

    public Action<DockPane>? OnDetachTabRequested { get; set; }

    private DockWorkspace? ActiveWorkspace => IsBotMode ? BotDock?.Workspace : ProjectDock?.Workspace;

    private int ActivePaneCount => IsBotMode ? BotDock?.PaneCount ?? 0 : ProjectDock?.PaneCount ?? 0;

    protected override void OnMount()
    {
        AwShellStyles.EnsureRegistered();
        _switchMotion = new AwProjectSwitchMotion.ContentEntranceTransition(
            () => _motionHostRef.Current,
            () => Root,
            () => ClockOverride,
            () => AwProjectSwitchMotion.ResolveEffectiveMotionLevel(Root, MotionLevelOverride, ClockOverride));
        _lastContextKey = ResolveContextKey();
        _lastIsBotMode = IsBotMode;
        ProjectDock?.Changed += OnDockChanged;
        BotDock?.Changed += OnDockChanged;
    }

    protected override void OnUnmount()
    {
        ProjectDock?.Changed -= OnDockChanged;
        BotDock?.Changed -= OnDockChanged;
        _switchMotion?.Dispose();
        _switchMotion = null;
    }

    private void OnDockChanged(object? sender, EventArgs e)
    {
        _dockChangeVersion++;
        Invalidate();
    }

    protected override Node Build()
    {
        var activeWorkspace = ActiveWorkspace;
        NodeList motionChildren;

        if (!IsBotMode && !HasProject)
        {
            motionChildren = new NodeList();
            if (ShowTopStrip)
            {
                motionChildren.Add(BuildNonDockTopStrip(showAddButton: false));
            }

            motionChildren.Add(new AwNoProjectView { OnNewProject = OnNewProject });
        }
        else if (activeWorkspace is not null && ActivePaneCount > 0)
        {
            var dockView = new AwDockLayoutView
            {
                Workspace = activeWorkspace,
                TopLeading = TopLeading,
                TopTrailing = TopTrailing,
                TopBarChromeKey = TopBarChromeKey,
                DockVersion = _dockChangeVersion,
                EmptyContent = new AwEmptyProjectView
                {
                    OnNewTerminal = OnNewTerminal,
                    OnNewAgent = OnNewAgent,
                    OnOpenFile = OnOpenFile,
                },
                OnActivatePane = HandleActivatePane,
                OnClosePane = HandleClosePane,
                OnHydratePane = pane =>
                {
                    if (IsBotMode)
                    {
                        BotDock?.HydratePane(pane);
                    }
                    else
                    {
                        ProjectDock?.HydratePane(pane);
                    }
                },
                OnDetachTabRequested = OnDetachTabRequested,
                OnAddTabRequested = HandleAddTabRequested,
                OnSplitRight = HandleSplitRight,
                OnSplitDown = HandleSplitDown,
                OnCloseOtherPanes = HandleCloseOtherPanes,
                OnCloseAllPanes = HandleCloseAllPanes,
                OnDragStart = OnDragStart,
                OnTitleDoubleClick = OnTitleDoubleClick,
            };

            motionChildren = [dockView];
        }
        else
        {
            // Empty project or empty bot workspace: keep the unified 34px top row flush at the top edge.
            var emptyBody = IsBotMode
                ? BuildEmptyBotBody()
                : new AwEmptyProjectView
                {
                    OnNewTerminal = OnNewTerminal,
                    OnNewAgent = OnNewAgent,
                    OnOpenFile = OnOpenFile,
                };

            motionChildren = new NodeList();
            if (ShowTopStrip)
            {
                motionChildren.Add(BuildNonDockTopStrip(showAddButton: true));
            }

            motionChildren.Add(emptyBody);
        }

        var motionHost = new Div
        {
            Key = "workspace-motion-host",
            Ref = _motionHostRef,
            Style = "display:flex;flex-direction:column;flex:1;min-width:0;min-height:0;",
            Children = motionChildren,
        };

        var root = new Div
        {
            Class = "octopus-workspace-host",
            Children = [motionHost],
        };
        root.Attributes["data-slot"] = "octopus-workspace";
        return root;
    }

    private Node BuildNonDockTopStrip(bool showAddButton)
    {
        var stripChildren = new NodeList();
        if (TopLeading is not null)
        {
            stripChildren.Add(TopLeading);
        }

        if (showAddButton)
        {
            stripChildren.Add(new Div
            {
                Class = "octopus-dock-add-btn",
                Attributes =
                {
                    ["data-slot"] = "strip-add-button",
                    ["data-action"] = "topbar-new-tab",
                    ["data-window-region"] = "client",
                    ["aria-label"] = AppLangResources.Get(AppLangResourceKind.NewTab),
                },
                OnPointerDown = e => e.StopPropagation(),
                OnClick = e =>
                {
                    e.StopPropagation();
                    HandleAddTabRequested(null, e.Position.X);
                },
                Children = [new Icon { Document = ArcIcons.Plus, Size = "14px" }],
            });
        }

        stripChildren.Add(new Div
        {
            Class = "octopus-dock-drag-spacer",
            Attributes =
            {
                ["data-slot"] = "octopus-titlebar-drag",
                ["data-window-region"] = "caption",
            },
            OnPointerDown = e =>
            {
                if (e.Button != PointerButtons.Left)
                {
                    return;
                }

                var now = Environment.TickCount64;
                if (now - _lastCaptionDownMs <= 350)
                {
                    _lastCaptionDownMs = 0;
                    OnTitleDoubleClick?.Invoke();
                    return;
                }

                _lastCaptionDownMs = now;
                OnDragStart?.Invoke();
            },
        });

        if (TopTrailing is not null)
        {
            stripChildren.Add(new Div
            {
                Class = "octopus-dock-strip-actions",
                Attributes = { ["data-window-region"] = "client" },
                OnPointerDown = e => e.StopPropagation(),
                Children = [TopTrailing],
            });
        }

        return new Div
        {
            Class = "octopus-dock-strip",
            Attributes = { ["data-slot"] = "octopus-topbar" },
            Children = stripChildren,
        };
    }

    private Node BuildEmptyBotBody()
    {
        if (HasBots)
        {
            var botLabel = !string.IsNullOrWhiteSpace(SelectedBotName)
                ? SelectedBotName!.Trim()
                : (BotDock?.BotName ?? "Bot");
            var isZh = AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
            var title = isZh ? $"开始与 {botLabel} 对话" : $"Start chatting with {botLabel}";
            var subtitle = isZh
                ? "从左侧选择历史会话，或点击下方按钮新建一个对话标签。"
                : "Select a conversation from the sidebar, or start a new chat tab below.";

            return new Div
            {
                Attributes = { ["data-slot"] = "bot-workspace-empty-chat" },
                Style = "display:flex;flex-direction:column;align-items:center;justify-content:center;flex:1;gap:10px;padding:24px;",
                Children =
                [
                    new Svg(ArcIcons.MessageSquare) { Style = "width:28px;height:28px;color:var(--arc-accent-strong);" },
                    new Text(title)
                    {
                        Style = "font-size:var(--arc-type-lg);font-weight:600;",
                    },
                    new Text(subtitle)
                    {
                        Style = "font-size:var(--arc-type-sm);color:var(--arc-text-secondary);",
                    },
                    new ArcButton
                    {
                        Variant = ButtonVariant.Primary,
                        Size = ControlSize.Medium,
                        OnClick = _ => OnNewAgent?.Invoke(),
                        Children = [new Text(AppLangResources.Get(AppLangResourceKind.BotNewChat))],
                    },
                ],
            };
        }

        return new Div
        {
            Attributes = { ["data-slot"] = "bot-workspace-empty-first" },
            Style = "display:flex;flex-direction:column;align-items:center;justify-content:center;flex:1;gap:10px;padding:24px;",
            Children =
            [
                new Svg(ArcIcons.Sparkles) { Style = "width:28px;height:28px;color:var(--arc-accent-strong);" },
                new Text(AppLangResources.Get(AppLangResourceKind.BotEmptyTitle))
                {
                    Style = "font-size:var(--arc-type-lg);font-weight:600;",
                },
                new Text(AppLangResources.Get(AppLangResourceKind.BotEmptyDescription))
                {
                    Style = "font-size:var(--arc-type-sm);color:var(--arc-text-secondary);",
                },
                new ArcButton
                {
                    Variant = ButtonVariant.Primary,
                    Size = ControlSize.Medium,
                    OnClick = _ => (OnNewBot ?? OnNewAgent)?.Invoke(),
                    Children = [new Text(AppLangResources.Get(AppLangResourceKind.BotNewButton))],
                },
            ],
        };
    }

    private void HandleActivatePane(DockPane pane)
    {
        if (IsBotMode)
        {
            BotDock?.ActivateTab(pane.Id);
        }
        else
        {
            ProjectDock?.ActivatePane(pane);
        }

        OnActivePaneChanged?.Invoke(pane);
    }

    private void HandleClosePane(DockPane pane)
    {
        if (IsBotMode)
        {
            _ = BotDock?.CloseTabAsync(pane.Id);
        }
        else if (ProjectDock is not null)
        {
            _ = ProjectDock.CloseTabAsync(pane.Id);
        }
    }

    private void HandleAddTabRequested(DockGroup? group, double anchorX)
    {
        if (OnAddTabRequested is not null)
        {
            OnAddTabRequested(group, anchorX);
            return;
        }

        (OnNewAgent ?? OnNewTerminal)?.Invoke();
    }

    private void HandleSplitRight(DockGroup group)
    {
        var paneId = group.ActivePane?.Id;
        if (IsBotMode)
        {
            BotDock?.SplitRight(paneId);
        }
        else
        {
            ProjectDock?.SplitRight(paneId);
        }
    }

    private void HandleSplitDown(DockGroup group)
    {
        var paneId = group.ActivePane?.Id;
        if (IsBotMode)
        {
            BotDock?.SplitDown(paneId);
        }
        else
        {
            ProjectDock?.SplitDown(paneId);
        }
    }

    private void HandleCloseOtherPanes(DockGroup group)
    {
        var active = group.ActivePane;
        var toClose = group.Panes.Where(p => p.CanClose && !ReferenceEquals(p, active)).ToArray();
        foreach (var pane in toClose)
        {
            HandleClosePane(pane);
        }
    }

    private void HandleCloseAllPanes(DockGroup group)
    {
        var toClose = group.Panes.Where(static p => p.CanClose).ToArray();
        foreach (var pane in toClose)
        {
            HandleClosePane(pane);
        }
    }

    protected override bool PropsEqual(Component other) =>
        other is AwWorkspaceView o
        && ReferenceEquals(ProjectDock, o.ProjectDock)
        && ReferenceEquals(BotDock, o.BotDock)
        && IsBotMode == o.IsBotMode
        && HasBots == o.HasBots
        && string.Equals(SelectedBotName, o.SelectedBotName, StringComparison.Ordinal)
        && HasProject == o.HasProject
        && ShowTopStrip == o.ShowTopStrip
        && SwitchDirection == o.SwitchDirection
        && ReferenceEquals(ClockOverride, o.ClockOverride)
        && ReferenceEquals(MotionLevelOverride, o.MotionLevelOverride)
        && (TopBarChromeKey.HasValue && o.TopBarChromeKey.HasValue
            ? TopBarChromeKey.Value == o.TopBarChromeKey.Value
            : ReferenceEquals(TopLeading, o.TopLeading) && ReferenceEquals(TopTrailing, o.TopTrailing));

    protected override void AdoptProps(Component other)
    {
        var o = (AwWorkspaceView)other;
        if (!ReferenceEquals(ProjectDock, o.ProjectDock))
        {
            if (IsMounted)
            {
                ProjectDock?.Changed -= OnDockChanged;
            }

            ProjectDock = o.ProjectDock;
            if (IsMounted)
            {
                ProjectDock?.Changed += OnDockChanged;
            }
        }

        if (!ReferenceEquals(BotDock, o.BotDock))
        {
            if (IsMounted)
            {
                BotDock?.Changed -= OnDockChanged;
            }

            BotDock = o.BotDock;
            if (IsMounted)
            {
                BotDock?.Changed += OnDockChanged;
            }
        }

        var prevContextKey = _lastContextKey;
        var prevIsBotMode = _lastIsBotMode;

        IsBotMode = o.IsBotMode;
        HasBots = o.HasBots;
        SelectedBotName = o.SelectedBotName;
        HasProject = o.HasProject;
        ShowTopStrip = o.ShowTopStrip;
        SwitchDirection = o.SwitchDirection;
        ClockOverride = o.ClockOverride;
        MotionLevelOverride = o.MotionLevelOverride;
        TopLeading = o.TopLeading;
        TopTrailing = o.TopTrailing;
        TopBarChromeKey = o.TopBarChromeKey;
        OnNewProject = o.OnNewProject;
        OnNewTerminal = o.OnNewTerminal;
        OnNewAgent = o.OnNewAgent;
        OnNewBot = o.OnNewBot;
        OnOpenFile = o.OnOpenFile;
        OnAddTabRequested = o.OnAddTabRequested;
        OnDragStart = o.OnDragStart;
        OnTitleDoubleClick = o.OnTitleDoubleClick;
        OnActivePaneChanged = o.OnActivePaneChanged;

        var nextContextKey = ResolveContextKey();
        _lastContextKey = nextContextKey;
        _lastIsBotMode = IsBotMode;

        if (!IsMounted)
        {
            return;
        }

        if (!string.IsNullOrEmpty(prevContextKey)
            && !string.IsNullOrEmpty(nextContextKey)
            && !string.Equals(prevContextKey, nextContextKey, StringComparison.Ordinal))
        {
            var direction = SwitchDirection != 0
                ? SwitchDirection
                : (prevIsBotMode != IsBotMode ? (IsBotMode ? -1 : 1) : 1);
            _switchMotion?.Play(direction, AwProjectSwitchMotion.WorkspaceEnterOffset, horizontal: false);
        }
        else if (string.IsNullOrEmpty(nextContextKey))
        {
            _switchMotion?.CancelAndReset();
        }
    }

    private string? ResolveContextKey()
    {
        if (IsBotMode)
        {
            return BotDock is not null ? $"bot:{BotDock.BotId}" : "bot:none";
        }

        if (!HasProject)
        {
            return null;
        }

        return ProjectDock is not null ? $"project:{ProjectDock.Project.Id}" : null;
    }
}
