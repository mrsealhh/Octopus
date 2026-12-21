using AwA.Arc;
using AwAUI.UI;
using Octopus.App.Shell;
using Octopus.App.Localization;
using ArcButton = AwA.Arc.Button;
using UiInput = AwAUI.UI.Input;

namespace Octopus.App.Sidebar;

/// <summary>
/// Single-column Codex-style tree sidebar listing all projects, their nested sessions, recent sessions,
/// Bots section, and compact settings footer when the icon rail is hidden.
/// 1:1 AwAUI counterpart of <c>CodexSidebarView</c>.
/// </summary>
public sealed class AwCodexSidebarView : Component
{
    private readonly HashSet<string> _collapsedProjects = new(StringComparer.Ordinal);
    private bool _projectsExpanded = true;
    private bool _recentExpanded = true;
    private bool _botsExpanded = true;

    public AwSidebarState? State { get; set; }

    public bool ShowCompactFooter { get; set; } = true;

    protected override void OnMount()
    {
        AwShellStyles.EnsureRegistered();
        State?.Changed += OnStateChanged;
    }

    protected override void OnUnmount()
    {
        State?.Changed -= OnStateChanged;
    }

    private void OnStateChanged(object? sender, EventArgs e) => Invalidate();

    protected override Node Build()
    {
        var state = State;
        var children = new NodeList();

        // Top search + Add Project bar
        children.Add(new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:6px;",
            Children =
            [
                new UiInput
                {
                    Value = state?.FilterQuery ?? string.Empty,
                    Placeholder = AppLangResources.Get(AppLangResourceKind.SearchInProject),
                    Style = "flex:1;padding:5px 8px;font-size:12px;border-radius:7px;border:1px solid var(--arc-border-subtle);background-color:var(--arc-surface);color:var(--arc-foreground);",
                    OnInput = e => state?.SetFilterQuery(e.Value),
                },
                new ArcButton
                {
                    Variant = ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    OnClick = _ => state?.RequestNewProject(),
                    Children = [new Svg(ArcIcons.Plus) { Style = "width:14px;height:14px;" }],
                },
            ],
        });

        var treeChildren = new NodeList();

        // 1. Projects tree section
        treeChildren.Add(BuildSectionHeader(AppLangResources.Get(AppLangResourceKind.WelcomeTitle), _projectsExpanded, () =>
        {
            _projectsExpanded = !_projectsExpanded;
            Invalidate();
        }));

        if (_projectsExpanded && state is not null)
        {
            foreach (var project in state.VisibleProjectsForCurrentDevice())
            {
                var isCurrent = string.Equals(state.CurrentProject?.Id, project.Id, StringComparison.Ordinal);
                var isExpanded = !_collapsedProjects.Contains(project.Id);

                var capturedProject = project;
                var projectRow = new Div
                {
                    Class = isCurrent ? "octopus-row selected" : "octopus-row",
                    Style = "padding:5px 7px;gap:6px;width:100%;box-sizing:border-box;",
                    OnClick = e =>
                    {
                        if (AwSidebarStyles.IsContextMenuGesture(e))
                        {
                            return;
                        }

                        state.SelectProject(capturedProject.Id);
                        if (!_collapsedProjects.Add(capturedProject.Id))
                        {
                            _collapsedProjects.Remove(capturedProject.Id);
                        }

                        Invalidate();
                    },
                    Children =
                    [
                        new Svg(ArcIcons.Folder) { Style = "width:14px;height:14px;color:var(--arc-text-secondary);" },
                        new Text(capturedProject.Name) { Style = "font-size:12.5px;font-weight:500;flex:1;" },
                        new ArcButton
                        {
                            Variant = ButtonVariant.Ghost,
                            Size = ControlSize.Small,
                            OnClick = e =>
                            {
                                if (AwSidebarStyles.IsContextMenuGesture(e))
                                {
                                    return;
                                }

                                e.StopPropagation();
                                state.SelectProject(capturedProject.Id);
                                state.RequestNewSession(null);
                            },
                            Children = [new Svg(ArcIcons.SquarePen) { Style = "width:12px;height:12px;" }],
                        },
                    ],
                };
                treeChildren.Add(new ContextMenu
                {
                    Key = $"codex-project-ctx-{capturedProject.Id}",
                    Items = AwProjectRailView.BuildProjectContextMenuItems(state, capturedProject),
                    Children = [projectRow],
                });

                if (isExpanded)
                {
                    var sessions = state.GetFilteredSessions(project.Id);
                    var indented = new NodeList();
                    foreach (var session in sessions)
                    {
                        indented.Add(new AwItemRowView
                        {
                            Item = session,
                            State = state,
                            IsActive = string.Equals(state.ActiveSessionId, session.Id, StringComparison.Ordinal),
                            IsSubagentsExpanded = state.AreSubagentsExpanded(session.Id),
                            IsFinishedSubagentsExpanded = state.AreFinishedSubagentsExpanded(session.Id),
                        });
                    }

                    if (indented.Count > 0)
                    {
                        treeChildren.Add(new Div
                        {
                            Style = "display:flex;flex-direction:column;gap:1px;padding-left:16px;",
                            Children = indented,
                        });
                    }
                }
            }
        }

        // 2. Recent section
        treeChildren.Add(BuildSectionHeader(AppLangResources.Get(AppLangResourceKind.SidebarFilterAll), _recentExpanded, () =>
        {
            _recentExpanded = !_recentExpanded;
            Invalidate();
        }));

        if (_recentExpanded && state is not null)
        {
            var recent = state.VisibleProjectsForCurrentDevice()
                .SelectMany(p => state.GetFilteredSessions(p.Id))
                .Take(5)
                .ToList();
            foreach (var session in recent)
            {
                treeChildren.Add(new AwItemRowView
                {
                    Item = session,
                    State = state,
                    IsActive = string.Equals(state.ActiveSessionId, session.Id, StringComparison.Ordinal),
                    IsSubagentsExpanded = state.AreSubagentsExpanded(session.Id),
                    IsFinishedSubagentsExpanded = state.AreFinishedSubagentsExpanded(session.Id),
                });
            }
        }

        // 3. Bots section
        treeChildren.Add(BuildSectionHeader(AppLangResources.Get(AppLangResourceKind.BotRailTooltip), _botsExpanded, () =>
        {
            _botsExpanded = !_botsExpanded;
            Invalidate();
        }));

        if (_botsExpanded && state is not null)
        {
            treeChildren.Add(new Div
            {
                Class = state.IsBotMode ? "octopus-row selected" : "octopus-row",
                Style = "padding:5px 8px;gap:7px;",
                OnClick = _ => state.EnterBotMode(),
                Children =
                [
                    new Svg(AwSidebarStyles.BotIcon) { Style = "width:14px;height:14px;color:var(--arc-accent-strong);" },
                    new Text(AppLangResources.Get(AppLangResourceKind.BotRailTooltip)) { Style = "font-size:12px;flex:1;" },
                    new Text(state.BotCount.ToString(System.Globalization.CultureInfo.InvariantCulture)) { Style = "font-size:11px;color:var(--arc-text-muted);" },
                ],
            });
        }

        children.Add(new ScrollArea
        {
            Class = "flex-1",
            Children =
            [
                new Div
                {
                    Style = "display:flex;flex-direction:column;gap:3px;",
                    Children = treeChildren,
                },
            ],
        });

        if (ShowCompactFooter)
        {
            children.Add(new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;justify-content:flex-end;padding-top:6px;border-top:1px solid var(--arc-border-subtle);",
                Children =
                [
                    new ArcButton
                    {
                        Variant = ButtonVariant.Ghost,
                        Size = ControlSize.Small,
                        OnClick = _ => state?.RequestSettings(),
                        Children =
                        [
                            new Svg(ArcIcons.Settings) { Style = "width:13px;height:13px;margin-right:4px;" },
                            new Text(AppLangResources.Get(AppLangResourceKind.Settings)),
                        ],
                    },
                ],
            });
        }

        var root = new Div
        {
            Class = "octopus-sidebar-panel",
            Children = children,
        };
        root.Attributes["data-slot"] = "octopus-codex-sidebar";
        return root;
    }

    private static Div BuildSectionHeader(string title, bool expanded, Action onToggle) =>
        new()
        {
            Class = "octopus-row",
            Style = "padding:4px 6px;justify-content:space-between;margin-top:4px;",
            OnClick = _ => onToggle(),
            Children =
            [
                new Text(title) { Style = "font-size:11.5px;font-weight:600;color:var(--arc-text-muted);" },
                new Svg(expanded ? ArcIcons.ChevronDown : ArcIcons.ChevronRight) { Style = "width:12px;height:12px;color:var(--arc-text-muted);" },
            ],
        };

    protected override bool PropsEqual(Component other) =>
        other is AwCodexSidebarView o
        && ReferenceEquals(o.State, State)
        && o.ShowCompactFooter == ShowCompactFooter;

    protected override void AdoptProps(Component other)
    {
        var o = (AwCodexSidebarView)other;
        if (!ReferenceEquals(State, o.State))
        {
            if (IsMounted && State is not null)
            {
                State.Changed -= OnStateChanged;
            }

            State = o.State;
            if (IsMounted && State is not null)
            {
                State.Changed += OnStateChanged;
            }
        }

        ShowCompactFooter = o.ShowCompactFooter;
    }
}
