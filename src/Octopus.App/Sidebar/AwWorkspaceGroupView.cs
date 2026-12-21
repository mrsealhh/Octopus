using System.Globalization;
using AwA.Arc;
using AwAUI.UI;
using Octopus.App.Localization;
using Octopus.App.Shell;

namespace Octopus.App.Sidebar;

/// <summary>
/// Collapsible Git worktree / default workspace group header (branch icon, ellipsis branch name,
/// dirty count pill, task badge, rotating disclosure chevron, and compact `+` worktree session trigger)
/// and nested session rows.
/// 1:1 AwAUI counterpart of <c>WorkspaceGroupView</c>.
/// </summary>
public sealed class AwWorkspaceGroupView : Component
{
    public AwWorkspaceGroupItem? Workspace { get; set; }

    public IReadOnlyList<AwSessionRowItem> Sessions { get; set; } = [];

    public AwSidebarState? State { get; set; }

    public bool IsExpanded { get; set; } = true;

    protected override void OnMount()
    {
        AwShellStyles.EnsureRegistered();
        AwSidebarStyles.EnsureRegistered();
    }

    protected override Node Build()
    {
        AwSidebarStyles.EnsureRegistered();
        var workspace = Workspace;
        if (workspace is null)
        {
            return new Fragment([]);
        }

        var isExpanded = IsExpanded;
        var headerLine1 = new NodeList
        {
            new Svg(workspace.IsDefault ? ArcIcons.Folder : ArcIcons.GitBranch)
            {
                Style = workspace.IsDefault
                    ? "width:13px;height:13px;color:var(--arc-text-muted);flex-shrink:0;"
                    : "width:13px;height:13px;color:var(--arc-accent-strong);flex-shrink:0;",
            },
            new Text(workspace.DisplayName)
            {
                Style = "font-size:var(--arc-type-xs, 11px);font-weight:600;color:var(--arc-foreground);flex:1;min-width:0;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;",
                Attributes = { ["title"] = workspace.DisplayName },
            },
        };

        if (workspace.DirtyCount > 0)
        {
            var dirtyPill = new Div
            {
                Class = "octopus-ws-dirty-pill",
                Children = [new Text(string.Create(CultureInfo.InvariantCulture, $"*{workspace.DirtyCount}"))],
            };
            dirtyPill.Attributes["data-slot"] = "workspace-dirty-pill";
            headerLine1.Add(dirtyPill);
        }

        if (workspace.IsPinned)
        {
            headerLine1.Add(new Svg(ArcIcons.Pin) { Style = "width:11px;height:11px;color:var(--arc-text-muted);flex-shrink:0;" });
        }

        if (!string.IsNullOrWhiteSpace(workspace.TaskKey))
        {
            headerLine1.Add(new Badge
            {
                Variant = BadgeVariant.Accent,
                Children = [new Text(workspace.TaskKey)],
            });
        }

        headerLine1.Add(new Div
        {
            Class = isExpanded ? "octopus-disclosure-chevron expanded" : "octopus-disclosure-chevron",
            Children =
            [
                new Svg(ArcIcons.ChevronDown)
                {
                    Style = "width:12px;height:12px;color:var(--arc-text-muted);",
                },
            ],
        });

        var headerRows = new NodeList
        {
            new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;gap:5px;width:100%;min-width:0;",
                Children = headerLine1,
            },
        };

        var hasSubline = !string.IsNullOrWhiteSpace(workspace.DeviceName)
            || !string.IsNullOrWhiteSpace(workspace.OriginBadge)
            || !string.IsNullOrWhiteSpace(workspace.SyncBadge)
            || !string.IsNullOrWhiteSpace(workspace.SandboxBadge);
        if (hasSubline)
        {
            var meta = new NodeList();
            if (!string.IsNullOrWhiteSpace(workspace.DeviceName))
            {
                meta.Add(new Text(workspace.DeviceName)
                {
                    Style = workspace.IsDeviceCloud
                        ? "font-size:10px;font-weight:600;color:var(--octopus-cloud-foreground);white-space:nowrap;"
                        : "font-size:10px;font-weight:600;color:var(--arc-accent-strong);white-space:nowrap;",
                });
            }

            if (!string.IsNullOrWhiteSpace(workspace.OriginBadge))
            {
                meta.Add(new Text(workspace.OriginBadge) { Style = "font-size:10px;color:var(--arc-warning);white-space:nowrap;" });
            }

            if (!string.IsNullOrWhiteSpace(workspace.SyncBadge))
            {
                meta.Add(new Text(workspace.SyncBadge) { Style = "font-size:10px;color:var(--arc-text-secondary);white-space:nowrap;" });
            }

            if (!string.IsNullOrWhiteSpace(workspace.SandboxBadge))
            {
                meta.Add(new Text(workspace.SandboxBadge) { Style = "font-size:10px;color:var(--arc-text-secondary);white-space:nowrap;" });
            }

            headerRows.Add(new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;gap:5px;padding-left:18px;overflow:hidden;",
                Children = meta,
            });
        }

        var addSessionBtn = new Div
        {
            Class = "octopus-panel-icon-btn",
            OnClick = e =>
            {
                if (AwSidebarStyles.IsContextMenuGesture(e))
                {
                    return;
                }

                e.StopPropagation();
                State?.RequestNewSession(workspace.Id);
            },
            Children = [new Svg(ArcIcons.Plus) { Style = "width:13px;height:13px;" }],
        };
        addSessionBtn.Attributes["data-slot"] = "workspace-add-session";
        addSessionBtn.Attributes["title"] = AppLangResources.Get(AppLangResourceKind.NewItem);

        var headerBar = new Div
        {
            Class = "octopus-ws-header",
            Children =
            [
                new Div
                {
                    Class = "octopus-row",
                    Style = "flex-direction:column;align-items:stretch;flex:1;min-width:0;padding:4px 6px;gap:2px;",
                    OnClick = e =>
                    {
                        if (AwSidebarStyles.IsContextMenuGesture(e))
                        {
                            return;
                        }

                        State?.ToggleWorkspaceExpanded(workspace.Id);
                    },
                    Children = headerRows,
                },
                addSessionBtn,
            ],
        };

        Node headerNode = State is null
            ? headerBar
            : new ContextMenu
            {
                Key = $"ws-ctx-{workspace.Id}",
                Items = BuildWorkspaceContextMenuItems(State, workspace),
                Children = [headerBar],
            };

        var groupChildren = new NodeList { headerNode };

        if (isExpanded)
        {
            var itemsList = new NodeList();
            if (Sessions.Count == 0)
            {
                itemsList.Add(new Text(AppLangResources.Get(AppLangResourceKind.WorkspaceEmpty))
                {
                    Style = "font-size:11px;color:var(--arc-text-muted);padding:4px 8px;",
                });
            }
            else
            {
                foreach (var session in Sessions)
                {
                    itemsList.Add(new AwItemRowView
                    {
                        Item = session,
                        State = State,
                        IsActive = string.Equals(State?.ActiveSessionId, session.Id, StringComparison.Ordinal),
                        IsSubagentsExpanded = State?.AreSubagentsExpanded(session.Id) == true,
                        IsFinishedSubagentsExpanded = State?.AreFinishedSubagentsExpanded(session.Id) == true,
                    });
                }
            }

            groupChildren.Add(new Div
            {
                Style = "display:flex;flex-direction:column;gap:1px;margin-left:10px;padding-left:6px;border-left:1px solid var(--arc-border-subtle);",
                Children = itemsList,
            });
        }

        var root = new Div
        {
            Style = "display:flex;flex-direction:column;gap:1px;margin:2px 0 4px 0;",
            Children = groupChildren,
        };
        root.Attributes["data-workspace-group"] = workspace.Id;
        return root;
    }

    private static IReadOnlyList<ArcMenuItem> BuildWorkspaceContextMenuItems(AwSidebarState state, AwWorkspaceGroupItem workspace)
    {
        var isZh = AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        var items = new List<ArcMenuItem>
        {
            new(
                Id: "ws-reveal",
                Label: AppLangResources.Get(AppLangResourceKind.WorkspaceRevealFolder),
                Icon: ArcIcons.FolderOpen,
                OnClick: () => state.RequestRevealWorkspace(workspace)),
            new(
                Id: "ws-run-configs",
                Label: isZh ? "运行 / 测试配置" : "Run Configurations",
                Icon: ArcIcons.Play,
                OnClick: () => state.RequestWorkspaceRunConfigs(workspace)),
            new(
                Id: "ws-convergence",
                Label: AppLangResources.Get(AppLangResourceKind.WorktreeConvergenceTip),
                Icon: AwSidebarStyles.GitMergeIcon,
                OnClick: () => state.RequestWorkspaceConvergence(workspace)),
        };

        if (!workspace.IsDefault)
        {
            items.Add(ArcMenuItem.Separator("ws-ctx-sep-pin"));
            items.Add(new ArcMenuItem(
                Id: "ws-pin",
                Label: AppLangResources.Get(workspace.IsPinned ? AppLangResourceKind.WorkspaceUnpin : AppLangResourceKind.WorkspacePin),
                Icon: workspace.IsPinned ? AwSidebarStyles.PinOffIcon : ArcIcons.Pin,
                OnClick: () => state.RequestSetWorkspacePinned(workspace.Id, !workspace.IsPinned)));
            items.Add(ArcMenuItem.Separator("ws-ctx-sep-danger"));
            items.Add(new ArcMenuItem(
                Id: "ws-remove",
                Label: AppLangResources.Get(AppLangResourceKind.WorkspaceRemove),
                Icon: ArcIcons.Trash2,
                Danger: true,
                OnClick: () => state.RequestRemoveWorkspace(workspace)));
        }

        return items;
    }

    protected override bool PropsEqual(Component other) =>
        other is AwWorkspaceGroupView o
        && Equals(o.Workspace, Workspace)
        && ReferenceEquals(o.Sessions, Sessions)
        && ReferenceEquals(o.State, State)
        && o.IsExpanded == IsExpanded;

    protected override void AdoptProps(Component other)
    {
        var o = (AwWorkspaceGroupView)other;
        Workspace = o.Workspace;
        Sessions = o.Sessions;
        State = o.State;
        IsExpanded = o.IsExpanded;
    }
}
