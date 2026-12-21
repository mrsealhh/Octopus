using System.Globalization;
using AwA.Arc;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.App.Common;
using Octopus.App.Localization;
using Octopus.App.Shell;
using Octopus.Core.Settings;
using ArcButton = AwA.Arc.Button;
using UiInput = AwAUI.UI.Input;

namespace Octopus.App.Sidebar;

public sealed record AwSessionDropTarget(string TargetSessionId, bool InsertAfter, double IndicatorTop);

/// <summary>
/// Classic primary project sidebar panel:
/// Row 0: Device Echo Pill (always shown when a device is active, localized status text),
/// Row 1: Group Name (when project belongs to a group),
/// Row 2: Project Name (hover pencil + inline rename),
/// Row 3: Project Path + Run/Test pill,
/// Row 4: Arc <see cref="SearchField"/>,
/// Row 5: Neutral 3-segment status filter pill bar,
/// Row 6: Section header ("终端和智能体" / workspaces) with "+ New branch", Fan-out dispatch, and "+" New Item,
/// Row 7: Compact reorderable session rows / collapsible Git worktree groups and localized empty states.
/// 1:1 AwAUI counterpart of <c>ProjectPanelView</c>.
/// </summary>
public sealed class AwProjectPanelView : Component
{
    public const double DragThreshold = 6.0;

    private readonly Ref<Element> _contentHostRef = new();
    private readonly Ref<Element> _sessionListRef = new();
    private AwProjectSwitchMotion.ContentEntranceTransition? _switchMotion;
    private string? _lastProjectId;
    private bool _isRenamingProject;
    private string? _renamingProjectId;
    private string _renameDraft = string.Empty;

    // Session drag-and-drop reorder state
    private string? _pressedSessionId;
    private string? _pressedSessionWorkspaceId;
    private long _sessionPointerId;
    private double _sessionPressX;
    private double _sessionPressY;
    private bool _isDraggingSession;
    private string? _draggingSessionId;
    private AwSessionDropTarget? _sessionDropTarget;

    public AwSidebarState? State { get; set; }

    /// <summary>Optional test clock override for deterministic headless animation tests.</summary>
    public UIClock? ClockOverride { get; set; }

    /// <summary>Optional motion level override for deterministic tests.</summary>
    public Func<ArcMotionLevel>? MotionLevelOverride { get; set; }

    /// <summary>True while the project-switch entrance transition is running.</summary>
    public bool IsSwitchAnimating => _switchMotion?.IsAnimating == true;

    public bool IsDraggingSession => _isDraggingSession;

    public string? DraggingSessionId => _draggingSessionId;

    public AwSessionDropTarget? CurrentSessionDropTarget => _sessionDropTarget;

    protected override void OnMount()
    {
        AwShellStyles.EnsureRegistered();
        AwSidebarStyles.EnsureRegistered();
        _switchMotion = new AwProjectSwitchMotion.ContentEntranceTransition(
            () => _contentHostRef.Current,
            () => Root,
            () => ClockOverride,
            () => AwProjectSwitchMotion.ResolveEffectiveMotionLevel(Root, MotionLevelOverride, ClockOverride));
        _lastProjectId = State?.CurrentProject?.Id;
        State?.Changed += OnStateChanged;

        AppLangResources.LanguageChanged += OnLanguageChanged;
    }

    protected override void OnUnmount()
    {
        State?.Changed -= OnStateChanged;

        AppLangResources.LanguageChanged -= OnLanguageChanged;
        ResetSessionDragState();
        _switchMotion?.Dispose();
        _switchMotion = null;
    }

    private void OnStateChanged(object? sender, EventArgs e)
    {
        CheckProjectSwitch();
        Invalidate();
    }

    private void CheckProjectSwitch()
    {
        var nextProjectId = State?.CurrentProject?.Id;
        var prevProjectId = _lastProjectId;
        if (string.Equals(prevProjectId, nextProjectId, StringComparison.Ordinal))
        {
            return;
        }

        _lastProjectId = nextProjectId;
        ResetSessionDragState();
        if (!string.IsNullOrEmpty(prevProjectId) && !string.IsNullOrEmpty(nextProjectId))
        {
            var direction = AwProjectSwitchMotion.ResolveDirection(State, prevProjectId, nextProjectId);
            _switchMotion?.Play(direction, AwProjectSwitchMotion.SidePanelEnterOffset, horizontal: false);
        }
        else if (string.IsNullOrEmpty(nextProjectId))
        {
            _switchMotion?.CancelAndReset();
        }
    }

    private void OnLanguageChanged(object? sender, string e) => Invalidate();

    protected override Node Build()
    {
        AwSidebarStyles.EnsureRegistered();
        var state = State;
        var children = new NodeList();
        var currentProject = state?.CurrentProject;

        // Cancel inline rename if the active project changed
        if (_isRenamingProject
            && (currentProject is null || !string.Equals(currentProject.Id, _renamingProjectId, StringComparison.Ordinal)))
        {
            _isRenamingProject = false;
            _renamingProjectId = null;
        }

        // Row 0: Device Echo Pill — ALWAYS shown when CurrentDevice is present (no duplicate "+" button)
        if (state?.CurrentDevice is { } device)
        {
            var dotClass = device.Status switch
            {
                AwDeviceConnectionStatus.Online => "octopus-status-dot online",
                AwDeviceConnectionStatus.Connecting => "octopus-status-dot waiting",
                AwDeviceConnectionStatus.SshReady => "octopus-status-dot",
                _ => "octopus-status-dot offline",
            };
            var dotStyle = device.Status switch
            {
                AwDeviceConnectionStatus.SshReady => "background-color:var(--arc-accent);",
                AwDeviceConnectionStatus.Offline => "opacity:0.55;",
                _ => string.Empty,
            };
            var deviceTip = AppLangResources.Get(AppLangResourceKind.DeviceSwitchHeader);
            var deviceEcho = new Div
            {
                Class = "octopus-panel-device-echo",
                OnClick = _ => state.ToggleDeviceSwitcher(),
                Children =
                [
                    new Div { Class = dotClass, Style = dotStyle },
                    new Text(device.Name)
                    {
                        Style = "font-size:var(--arc-type-xs, 11px);font-weight:600;color:var(--arc-foreground);max-width:130px;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;",
                    },
                    new Text(device.StatusText)
                    {
                        Style = "font-size:var(--arc-type-xs, 11px);color:var(--arc-text-muted);flex-shrink:0;",
                    },
                    new Svg(ArcIcons.ChevronDown)
                    {
                        Style = "width:11px;height:11px;color:var(--arc-text-muted);flex-shrink:0;",
                    },
                ],
            };
            deviceEcho.Attributes["data-slot"] = "panel-device-echo";
            deviceEcho.Attributes["title"] = deviceTip;
            deviceEcho.Attributes["aria-label"] = deviceTip;

            children.Add(new Div
            {
                Class = "octopus-panel-device-row",
                Children = [deviceEcho],
            });
        }

        var contentChildren = new NodeList();

        // Empty project state
        if (currentProject is null)
        {
            contentChildren.Add(new Div
            {
                Style = "display:flex;flex-direction:column;align-items:center;justify-content:center;flex:1;padding:24px 16px;gap:10px;text-align:center;",
                Children =
                [
                    new Svg(ArcIcons.FolderOpen) { Style = "width:20px;height:20px;color:var(--arc-text-muted);opacity:0.75;" },
                    new Text(AppLangResources.Get(AppLangResourceKind.ExplorerNoProject))
                    {
                        Style = "font-size:12px;color:var(--arc-text-muted);",
                    },
                    new ArcButton
                    {
                        Variant = ButtonVariant.Secondary,
                        Size = ControlSize.Small,
                        OnClick = _ => state?.RequestNewProject(),
                        Children = [new Text(AppLangResources.Get(AppLangResourceKind.NewProject))],
                    },
                ],
            });
        }
        else
        {
            // Row 1: Group Name (only when project belongs to a group)
            if (state!.GetProjectGroup(currentProject.GroupId) is { } group)
            {
                var groupNodes = new NodeList
                {
                    new Text(group.Name) { Class = "octopus-panel-group-name" },
                };
                if (group.IsMergedWorkspaces)
                {
                    var mergedIcon = new Svg(ArcIcons.Link)
                    {
                        Style = "width:11px;height:11px;color:var(--arc-text-muted);flex-shrink:0;",
                    };
                    mergedIcon.Attributes["title"] = AppLangResources.Get(AppLangResourceKind.GroupMergedWorkspacesTag);
                    groupNodes.Add(mergedIcon);
                }

                var groupRow = new Div
                {
                    Class = "octopus-panel-group-row",
                    Attributes = { ["data-slot"] = "panel-group-name" },
                    Children = groupNodes,
                };
                contentChildren.Add(new ContextMenu
                {
                    Key = $"panel-group-ctx-{group.Id}",
                    Items = AwProjectGroupView.BuildGroupContextMenuItems(state, group),
                    Children = [groupRow],
                });
            }

            // Row 2: Project Name (hover pencil + inline rename)
            contentChildren.Add(BuildProjectNameRow(state, currentProject));

            // Row 3: Project Path + Run/Test Pill
            contentChildren.Add(BuildProjectPathAndPills(state, currentProject));

            // Row 4: Arc SearchField
            var searchWrap = new Div
            {
                Class = "octopus-panel-search-wrap",
                Children =
                [
                    new SearchField
                    {
                        Value = state.FilterQuery,
                        ValueChanged = q => state.SetFilterQuery(q),
                        Placeholder = AppLangResources.Get(AppLangResourceKind.SearchInProject),
                        Size = ControlSize.Small,
                        Class = "octopus-panel-search-field",
                    },
                ],
            };
            searchWrap.Attributes["data-slot"] = "panel-search-input";
            contentChildren.Add(searchWrap);

            // Row 5: 3-Segment Status Filter Pill Bar (visible when project has >= 1 session)
            var allSessions = state.GetAllSessions(currentProject.Id);
            if (allSessions.Count > 0)
            {
                var workingCount = allSessions.Count(static s => s.Activity is AwSessionActivity.Working or AwSessionActivity.Waiting);
                var hasWaiting = allSessions.Any(static s => s.Activity == AwSessionActivity.Waiting);
                var completedCount = allSessions.Count(static s => s.Activity is AwSessionActivity.Done or AwSessionActivity.Error);
                contentChildren.Add(new Div
                {
                    Class = "octopus-status-filter-bar octopus-panel-status-filter",
                    Attributes = { ["data-slot"] = "panel-status-filter" },
                    Children =
                    [
                        BuildFilterPill(state, SessionStatusFilter.All, AppLangResources.Get(AppLangResourceKind.SidebarFilterAll), allSessions.Count, showWarningDot: false),
                        BuildFilterPill(state, SessionStatusFilter.Working, AppLangResources.Get(AppLangResourceKind.SidebarFilterWorking), workingCount, showWarningDot: hasWaiting),
                        BuildFilterPill(state, SessionStatusFilter.Completed, AppLangResources.Get(AppLangResourceKind.SidebarFilterCompleted), completedCount, showWarningDot: false),
                    ],
                });
            }

            // Row 6 & Row 7 inside ScrollArea: Section Header + Session Rows / Worktree Tree
            var workspaces = state.GetWorkspaces(currentProject.Id);
            var listNodes = new NodeList
            {
                BuildSectionHeader(state, workspaces.Count > 0),
            };

            var filtered = state.GetFilteredSessions(currentProject.Id);
            if (workspaces.Count > 0)
            {
                foreach (var ws in workspaces)
                {
                    var wsSessions = filtered.Where(s =>
                        ws.IsDefault
                            ? string.IsNullOrEmpty(s.WorkspaceId) || string.Equals(s.WorkspaceId, ws.Id, StringComparison.Ordinal)
                            : string.Equals(s.WorkspaceId, ws.Id, StringComparison.Ordinal)).ToList();
                    listNodes.Add(new AwWorkspaceGroupView
                    {
                        Workspace = ws,
                        Sessions = wsSessions,
                        State = state,
                        IsExpanded = state.IsWorkspaceExpanded(ws.Id),
                    });
                }
            }
            else if (filtered.Count > 0)
            {
                foreach (var session in filtered)
                {
                    var isDraggingThis = _isDraggingSession
                        && string.Equals(_draggingSessionId, session.Id, StringComparison.Ordinal);
                    var isDropBefore = _sessionDropTarget is { InsertAfter: false } tBefore
                        && string.Equals(tBefore.TargetSessionId, session.Id, StringComparison.Ordinal);
                    var isDropAfter = _sessionDropTarget is { InsertAfter: true } tAfter
                        && string.Equals(tAfter.TargetSessionId, session.Id, StringComparison.Ordinal);

                    var slotChildren = new NodeList
                    {
                        new AwItemRowView
                        {
                            Item = session,
                            State = state,
                            IsActive = string.Equals(state.ActiveSessionId, session.Id, StringComparison.Ordinal),
                            IsSubagentsExpanded = state.AreSubagentsExpanded(session.Id),
                            IsFinishedSubagentsExpanded = state.AreFinishedSubagentsExpanded(session.Id),
                        },
                    };

                    if (isDropBefore)
                    {
                        var line = new Div { Class = "octopus-session-drop-line before" };
                        line.Attributes["data-drop-mark"] = "before";
                        slotChildren.Add(line);
                    }
                    else if (isDropAfter)
                    {
                        var line = new Div { Class = "octopus-session-drop-line after" };
                        line.Attributes["data-drop-mark"] = "after";
                        slotChildren.Add(line);
                    }

                    var slot = new Div
                    {
                        Class = isDraggingThis ? "octopus-session-drag-slot dragging" : "octopus-session-drag-slot",
                        Children = slotChildren,
                    };
                    slot.Attributes["data-session-drag-slot"] = session.Id;
                    slot.Attributes["data-draggable"] = "true";
                    if (isDraggingThis)
                    {
                        slot.Attributes["data-dragging"] = "true";
                    }

                    listNodes.Add(slot);
                }
            }
            else if (allSessions.Count > 0 && state.StatusFilter != SessionStatusFilter.All)
            {
                listNodes.Add(new Div
                {
                    Class = "octopus-panel-empty",
                    Children =
                    [
                        new Text(state.StatusFilter == SessionStatusFilter.Working
                            ? AppLangResources.Get(AppLangResourceKind.SidebarFilterEmptyWorking)
                            : AppLangResources.Get(AppLangResourceKind.SidebarFilterEmptyCompleted))
                        {
                            Style = "font-size:11.5px;color:var(--arc-text-muted);",
                        },
                        new ArcButton
                        {
                            Variant = ButtonVariant.Secondary,
                            Size = ControlSize.Small,
                            OnClick = _ => state.SetStatusFilter(SessionStatusFilter.All),
                            Children = [new Text(AppLangResources.Get(AppLangResourceKind.SidebarFilterShowAll))],
                        },
                    ],
                });
            }
            else
            {
                listNodes.Add(new Div
                {
                    Class = "octopus-panel-empty",
                    Attributes = { ["data-slot"] = "panel-empty-sessions" },
                    Children =
                    [
                        new Text(AppLangResources.Get(AppLangResourceKind.GroupEmpty))
                        {
                            Style = "font-size:11.5px;color:var(--arc-text-muted);",
                        },
                        new ArcButton
                        {
                            Variant = ButtonVariant.Secondary,
                            Size = ControlSize.Small,
                            OnClick = _ => state.RequestNewSession(null),
                            Children =
                            [
                                new Svg(ArcIcons.Plus) { Style = "width:12px;height:12px;margin-right:4px;" },
                                new Text(AppLangResources.Get(AppLangResourceKind.NewItem)),
                            ],
                        },
                    ],
                });
            }

            if (_isDraggingSession && _sessionDropTarget is { } activeDrop && workspaces.Count > 0)
            {
                var overlayLine = new Div
                {
                    Class = "octopus-session-drop-line overlay",
                    Style = FormattableString.Invariant($"top:{activeDrop.IndicatorTop:0.##}px;"),
                };
                overlayLine.Attributes["data-drop-mark"] = activeDrop.InsertAfter ? "after" : "before";
                listNodes.Add(overlayLine);
            }

            var listInner = new Div
            {
                Ref = _sessionListRef,
                Class = _isDraggingSession ? "octopus-panel-list-inner dragging" : "octopus-panel-list-inner",
                TabIndex = -1,
                OnPointerDown = HandleSessionListPointerDown,
                OnPointerMove = HandleSessionListPointerMove,
                OnPointerUp = HandleSessionListPointerUp,
                OnPointerCancel = HandleSessionListPointerCancel,
                OnKeyDown = HandleSessionListKeyDown,
                Children = listNodes,
            };
            listInner.Attributes["data-slot"] = "panel-session-list";
            if (_isDraggingSession && _draggingSessionId is not null)
            {
                listInner.Attributes["data-dragging-session"] = _draggingSessionId;
            }

            contentChildren.Add(new ScrollArea
            {
                Class = "flex-1 min-h-0",
                ShowFadeMask = false,
                Children = [listInner],
            });
        }

        children.Add(new Div
        {
            Key = "project-panel-content",
            Ref = _contentHostRef,
            Style = "display:flex;flex-direction:column;flex:1;min-height:0;overflow:hidden;",
            Attributes = { ["data-slot"] = "panel-project-content" },
            Children = contentChildren,
        });

        var panel = new Div
        {
            Class = "octopus-sidebar-panel octopus-project-panel",
            Children = children,
        };
        panel.Attributes["data-slot"] = "octopus-project-panel";
        return panel;
    }

    private Div BuildProjectNameRow(AwSidebarState state, AwProjectChipItem project)
    {
        if (_isRenamingProject && string.Equals(_renamingProjectId, project.Id, StringComparison.Ordinal))
        {
            var saveLabel = AppLangResources.Get(AppLangResourceKind.Save);
            var cancelLabel = AppLangResources.Get(AppLangResourceKind.Cancel);
            var input = new UiInput
            {
                Value = _renameDraft,
                Placeholder = AppLangResources.Get(AppLangResourceKind.ProjectName),
                Class = "octopus-project-name-input",
                OnInput = e =>
                {
                    _renameDraft = e.Value ?? string.Empty;
                    Invalidate();
                },
                OnSubmit = _ => CommitProjectRename(state, project.Id),
                OnKeyDown = e =>
                {
                    if (string.Equals(e.Key, "Escape", StringComparison.Ordinal))
                    {
                        CancelProjectRename();
                    }
                    else if (string.Equals(e.Key, "Enter", StringComparison.Ordinal))
                    {
                        CommitProjectRename(state, project.Id);
                    }
                },
            };
            input.Attributes["data-slot"] = "panel-project-name-input";

            var saveBtn = new Div
            {
                Class = "octopus-inline-action-btn primary",
                OnClick = _ => CommitProjectRename(state, project.Id),
                Children = [new Svg(ArcIcons.Check) { Style = "width:12px;height:12px;" }],
            };
            saveBtn.Attributes["title"] = saveLabel;
            saveBtn.Attributes["aria-label"] = saveLabel;

            var cancelBtn = new Div
            {
                Class = "octopus-inline-action-btn",
                OnClick = _ => CancelProjectRename(),
                Children = [new Svg(ArcIcons.X) { Style = "width:12px;height:12px;" }],
            };
            cancelBtn.Attributes["title"] = cancelLabel;
            cancelBtn.Attributes["aria-label"] = cancelLabel;

            return new Div
            {
                Class = "octopus-panel-name-host",
                Children =
                [
                    new Div
                    {
                        Class = "octopus-project-name-editor",
                        Children =
                        [
                            input,
                            new Div
                            {
                                Style = "display:flex;flex-direction:row;align-items:center;gap:2px;flex-shrink:0;",
                                Children = [saveBtn, cancelBtn],
                            },
                        ],
                    },
                ],
            };
        }

        var renameLabel = AppLangResources.Get(AppLangResourceKind.ProjectName);
        var nameBtn = new Div
        {
            Class = "octopus-project-name-btn",
            OnClick = _ => BeginProjectRename(project),
            Children =
            [
                new Text(project.Name) { Class = "octopus-panel-project-name" },
                new Svg(ArcIcons.Pencil) { Class = "octopus-project-name-pencil" },
            ],
        };
        nameBtn.Attributes["data-slot"] = "panel-project-name";
        nameBtn.Attributes["title"] = renameLabel;
        nameBtn.Attributes["aria-label"] = project.Name;

        return new Div
        {
            Class = "octopus-panel-name-host",
            Children = [nameBtn],
        };
    }

    private static Div BuildProjectPathAndPills(AwSidebarState state, AwProjectChipItem project)
    {
        var isZh = AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        var runLabel = project.RunConfigCount > 0
            ? (isZh
                ? string.Create(CultureInfo.InvariantCulture, $"运行 · {project.RunConfigCount}")
                : string.Create(CultureInfo.InvariantCulture, $"Run · {project.RunConfigCount}"))
            : (isZh ? "运行 / 测试" : "Run / Test");
        var runTip = isZh
            ? "查看、编辑或按当前 worktree 启动命令"
            : "Configure and launch Run/Test commands in the active worktree";

        var runBtn = new Div
        {
            Class = "octopus-panel-run-btn",
            OnClick = _ => state.RequestRunConfigs(),
            Children =
            [
                new Svg(ArcIcons.Play)
                {
                    Style = "width:11px;height:11px;color:var(--arc-accent-strong);flex-shrink:0;",
                },
                new Text(runLabel)
                {
                    Style = "font-size:12px;font-weight:500;color:var(--arc-foreground);white-space:nowrap;",
                },
            ],
        };
        runBtn.Attributes["data-slot"] = "panel-run-configs-btn";
        runBtn.Attributes["title"] = runTip;
        runBtn.Attributes["aria-label"] = runLabel;

        var pills = new NodeList { runBtn };
        if (!string.IsNullOrWhiteSpace(project.SandboxBadge))
        {
            pills.Add(new Div
            {
                Class = "octopus-panel-run-btn",
                Children =
                [
                    new Svg(ArcIcons.Box)
                    {
                        Style = "width:11px;height:11px;color:var(--arc-accent-strong);flex-shrink:0;",
                    },
                    new Text(project.SandboxBadge)
                    {
                        Style = "font-size:var(--arc-type-xs, 11px);font-weight:500;color:var(--arc-accent-strong);white-space:nowrap;",
                    },
                ],
            });
        }

        return new Div
        {
            Class = "octopus-panel-path-block",
            Children =
            [
                new Text(project.Path)
                {
                    Class = "octopus-panel-project-path",
                    Attributes = { ["title"] = project.Path },
                },
                new Div
                {
                    Class = "octopus-panel-pills-row",
                    Children = pills,
                },
            ],
        };
    }

    private static Div BuildSectionHeader(AwSidebarState state, bool hasWorkspaces)
    {
        var sectionTitle = AppLangResources.Get(
            hasWorkspaces ? AppLangResourceKind.WorkspaceSectionHeader : AppLangResourceKind.ItemList);

        var newBranchLabel = AppLangResources.Get(AppLangResourceKind.WorkspaceNewBranch);
        var newBranchTip = AppLangResources.Get(AppLangResourceKind.WorkspaceNewBranchTip);
        var newBranchBtn = new Div
        {
            Class = "octopus-panel-branch-btn",
            OnClick = _ => state.RequestNewWorkspace(),
            Children =
            [
                new Svg(ArcIcons.GitBranch) { Style = "width:12px;height:12px;color:var(--arc-accent-strong);" },
                new Text(newBranchLabel),
            ],
        };
        newBranchBtn.Attributes["data-slot"] = "panel-new-branch-btn";
        newBranchBtn.Attributes["title"] = newBranchTip;
        newBranchBtn.Attributes["aria-label"] = newBranchLabel;

        var fanOutTip = AppLangResources.Get(AppLangResourceKind.CollabFanOutTip);
        var fanOutBtn = new Div
        {
            Class = "octopus-panel-icon-btn",
            OnClick = _ => state.RequestFanOutDispatch(),
            Children = [new Svg(AwSidebarStyles.GitForkIcon) { Style = "width:13px;height:13px;" }],
        };
        fanOutBtn.Attributes["data-slot"] = "panel-fanout-btn";
        fanOutBtn.Attributes["title"] = fanOutTip;
        fanOutBtn.Attributes["aria-label"] = fanOutTip;

        var actions = new NodeList { newBranchBtn, fanOutBtn };

        if (hasWorkspaces)
        {
            var mergeBtn = new Div
            {
                Class = "octopus-panel-icon-btn",
                OnClick = _ => state.RequestWorktreeConvergence(),
                Children = [new Svg(AwSidebarStyles.GitMergeIcon) { Style = "width:13px;height:13px;" }],
            };
            mergeBtn.Attributes["data-slot"] = "panel-convergence-btn";
            actions.Add(mergeBtn);
        }

        actions.Add(BuildNewSessionHeaderButton(state));

        return new Div
        {
            Class = "octopus-panel-section-header",
            Children =
            [
                new Text(sectionTitle) { Class = "octopus-panel-section-title" },
                new Div
                {
                    Style = "display:flex;flex-direction:row;align-items:center;gap:2px;flex-shrink:0;",
                    Children = actions,
                },
            ],
        };
    }

    private static Div BuildNewSessionHeaderButton(AwSidebarState state)
    {
        var label = AppLangResources.Get(AppLangResourceKind.NewItem);
        var btn = new Div
        {
            Class = "octopus-panel-icon-btn",
            OnClick = _ => state.RequestNewSession(null),
            Children = [new Svg(ArcIcons.Plus) { Style = "width:14px;height:14px;" }],
        };
        btn.Attributes["data-slot"] = "panel-new-session-btn";
        btn.Attributes["title"] = label;
        btn.Attributes["aria-label"] = label;
        return btn;
    }

    private static Div BuildFilterPill(
        AwSidebarState state,
        SessionStatusFilter filter,
        string label,
        int count,
        bool showWarningDot)
    {
        var active = state.StatusFilter == filter;
        var pillChildren = new NodeList();
        if (showWarningDot)
        {
            pillChildren.Add(new Div
            {
                Style = "width:5px;height:5px;border-radius:999px;background-color:var(--arc-warning);flex-shrink:0;",
            });
        }

        pillChildren.Add(new Text(label));
        pillChildren.Add(new Text(count.ToString(CultureInfo.InvariantCulture))
        {
            Class = "octopus-status-filter-count",
        });

        var pill = new Div
        {
            Class = active ? "octopus-status-filter-pill active" : "octopus-status-filter-pill",
            OnClick = _ => state.SetStatusFilter(filter),
            Children = pillChildren,
        };
        pill.Attributes["data-status-filter"] = filter.ToString();
        return pill;
    }

    private void BeginProjectRename(AwProjectChipItem project)
    {
        _isRenamingProject = true;
        _renamingProjectId = project.Id;
        _renameDraft = project.Name;
        Invalidate();
    }

    private void CommitProjectRename(AwSidebarState state, string projectId)
    {
        var trimmed = _renameDraft.Trim();
        _isRenamingProject = false;
        _renamingProjectId = null;
        if (!string.IsNullOrEmpty(trimmed))
        {
            state.RenameProject(projectId, trimmed);
        }

        Invalidate();
    }

    private void CancelProjectRename()
    {
        _isRenamingProject = false;
        _renamingProjectId = null;
        Invalidate();
    }

    private void HandleSessionListPointerDown(PointerEvent e)
    {
        if (AwSidebarStyles.IsContextMenuGesture(e))
        {
            return;
        }

        if (e.PointerType == PointerType.Mouse
            && !e.Buttons.HasFlag(PointerButtons.Left)
            && e.Button != PointerButtons.Left)
        {
            return;
        }

        var state = State;
        var project = state?.CurrentProject;
        if (state is null || project is null)
        {
            return;
        }

        if (IsFromSessionActionButton(e.Target))
        {
            return;
        }

        var sessionId = FindAncestorAttribute(e.Target, "data-session-row");
        if (string.IsNullOrEmpty(sessionId))
        {
            return;
        }

        var session = state.GetAllSessions(project.Id)
            .FirstOrDefault(s => string.Equals(s.Id, sessionId, StringComparison.Ordinal));
        if (session is null)
        {
            return;
        }

        _pressedSessionId = session.Id;
        _pressedSessionWorkspaceId = session.WorkspaceId ?? string.Empty;
        _sessionPointerId = e.PointerId;
        _sessionPressX = e.Position.X;
        _sessionPressY = e.Position.Y;
        _isDraggingSession = false;
        _draggingSessionId = null;
        _sessionDropTarget = null;
    }

    private void HandleSessionListPointerMove(PointerEvent e)
    {
        if (_pressedSessionId is null && !_isDraggingSession)
        {
            return;
        }

        if (!_isDraggingSession)
        {
            if (e.PointerType == PointerType.Mouse && !e.Buttons.HasFlag(PointerButtons.Left))
            {
                _pressedSessionId = null;
                return;
            }

            var dx = e.Position.X - _sessionPressX;
            var dy = e.Position.Y - _sessionPressY;
            if (Math.Abs(dx) < DragThreshold && Math.Abs(dy) < DragThreshold)
            {
                return;
            }

            _isDraggingSession = true;
            _draggingSessionId = _pressedSessionId;
            _sessionListRef.Current?.SetPointerCapture(e.PointerId);
            _sessionListRef.Current?.Focus();
        }

        _sessionDropTarget = ComputeSessionDropTarget(e.Position.Y);
        Invalidate();
        e.StopPropagation();
    }

    private void HandleSessionListPointerUp(PointerEvent e)
    {
        if (!_isDraggingSession)
        {
            _pressedSessionId = null;
            return;
        }

        _sessionListRef.Current?.ReleasePointerCapture(e.PointerId);
        var sourceId = _draggingSessionId;
        var dropTarget = ComputeSessionDropTarget(e.Position.Y) ?? _sessionDropTarget;
        var projectId = State?.CurrentProject?.Id;

        ResetSessionDragState();

        if (!string.IsNullOrEmpty(projectId)
            && !string.IsNullOrEmpty(sourceId)
            && dropTarget is not null
            && !string.Equals(sourceId, dropTarget.TargetSessionId, StringComparison.Ordinal))
        {
            State?.ReorderSession(projectId, sourceId, dropTarget.TargetSessionId, dropTarget.InsertAfter);
        }

        Invalidate();
        e.StopPropagation();
    }

    private void HandleSessionListPointerCancel(PointerEvent e) => AbortSessionDrag(e.PointerId);

    private void HandleSessionListKeyDown(KeyEvent e)
    {
        if (_isDraggingSession
            && (e.PhysicalKey == PhysicalKey.Escape || string.Equals(e.Key, "Escape", StringComparison.Ordinal)))
        {
            AbortSessionDrag(_sessionPointerId);
            e.StopPropagation();
        }
    }

    private void AbortSessionDrag(long pointerId)
    {
        if (!_isDraggingSession && _pressedSessionId is null)
        {
            return;
        }

        _sessionListRef.Current?.ReleasePointerCapture(pointerId);
        ResetSessionDragState();
        Invalidate();
    }

    private void ResetSessionDragState()
    {
        _pressedSessionId = null;
        _pressedSessionWorkspaceId = null;
        _isDraggingSession = false;
        _draggingSessionId = null;
        _sessionDropTarget = null;
    }

    private AwSessionDropTarget? ComputeSessionDropTarget(double pointerY)
    {
        var listEl = _sessionListRef.Current;
        var state = State;
        var project = state?.CurrentProject;
        var sourceId = _draggingSessionId;
        if (listEl is null || state is null || project is null || string.IsNullOrEmpty(sourceId))
        {
            return null;
        }

        var sessionsById = state.GetAllSessions(project.Id)
            .ToDictionary(static s => s.Id, StringComparer.Ordinal);
        var targetWorkspace = _pressedSessionWorkspaceId ?? string.Empty;
        var rows = new List<(string Id, Rect Bounds)>();
        CollectSessionRowBounds(listEl, sessionsById, targetWorkspace, rows);
        if (rows.Count < 2)
        {
            return null;
        }

        var listTop = listEl.GetBoundingRect().Y;
        foreach (var (id, rect) in rows)
        {
            if (pointerY < rect.Top - 2.0 || pointerY > rect.Bottom + 2.0)
            {
                continue;
            }

            if (string.Equals(id, sourceId, StringComparison.Ordinal))
            {
                return null;
            }

            var insertAfter = pointerY >= rect.Top + rect.Height * 0.5;
            var lineTop = (insertAfter ? rect.Bottom : rect.Top) - listTop;
            return new AwSessionDropTarget(id, insertAfter, lineTop);
        }

        if (pointerY < rows[0].Bounds.Top && !string.Equals(rows[0].Id, sourceId, StringComparison.Ordinal))
        {
            return new AwSessionDropTarget(rows[0].Id, InsertAfter: false, rows[0].Bounds.Top - listTop);
        }

        if (pointerY > rows[^1].Bounds.Bottom && !string.Equals(rows[^1].Id, sourceId, StringComparison.Ordinal))
        {
            return new AwSessionDropTarget(rows[^1].Id, InsertAfter: true, rows[^1].Bounds.Bottom - listTop);
        }

        return null;
    }

    private static void CollectSessionRowBounds(
        Element node,
        Dictionary<string, AwSessionRowItem> sessionsById,
        string expectedWorkspaceId,
        List<(string Id, Rect Bounds)> results)
    {
        var sessionId = node.GetAttribute("data-session-row");
        if (!string.IsNullOrEmpty(sessionId)
            && sessionsById.TryGetValue(sessionId, out var session)
            && string.Equals(session.WorkspaceId ?? string.Empty, expectedWorkspaceId, StringComparison.Ordinal))
        {
            var bounds = node.GetBoundingRect();
            if (bounds.Height > 0)
            {
                results.Add((sessionId, bounds));
            }

            return;
        }

        var children = node.ElementChildren;
        for (var i = 0; i < children.Count; i++)
        {
            CollectSessionRowBounds(children[i], sessionsById, expectedWorkspaceId, results);
        }
    }

    private static bool IsFromSessionActionButton(Element? target)
    {
        for (var cur = target; cur is not null; cur = cur.Parent)
        {
            var slot = cur.GetAttribute("data-slot");
            if (string.Equals(slot, "session-row-close", StringComparison.Ordinal)
                || string.Equals(slot, "session-row-popout", StringComparison.Ordinal))
            {
                return true;
            }

            if (cur.GetAttribute("data-session-row") is not null)
            {
                return false;
            }
        }

        return false;
    }

    private static string? FindAncestorAttribute(Element? target, string attributeName)
    {
        for (var cur = target; cur is not null; cur = cur.Parent)
        {
            var value = cur.GetAttribute(attributeName);
            if (!string.IsNullOrEmpty(value))
            {
                return value;
            }
        }

        return null;
    }

    protected override bool PropsEqual(Component other) =>
        other is AwProjectPanelView o
        && ReferenceEquals(o.State, State)
        && ReferenceEquals(o.ClockOverride, ClockOverride)
        && ReferenceEquals(o.MotionLevelOverride, MotionLevelOverride);

    protected override void AdoptProps(Component other)
    {
        var o = (AwProjectPanelView)other;
        ClockOverride = o.ClockOverride;
        MotionLevelOverride = o.MotionLevelOverride;
        if (!ReferenceEquals(State, o.State))
        {
            if (IsMounted && State is not null)
            {
                State.Changed -= OnStateChanged;
            }

            State = o.State;
            _switchMotion?.CancelAndReset();
            _lastProjectId = State?.CurrentProject?.Id;
            if (IsMounted && State is not null)
            {
                State.Changed += OnStateChanged;
            }
        }
    }
}
