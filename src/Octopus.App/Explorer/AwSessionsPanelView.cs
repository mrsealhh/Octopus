using System.ComponentModel;
using System.Globalization;
using AwA.Arc;
using AwAUI.UI;
using Octopus.App.Common.Icons;
using Octopus.App.Localization;
using Component = AwAUI.UI.Component;

namespace Octopus.App.Explorer;

/// <summary>
/// 1:1 Avalonia <c>SessionsTabView</c>: Page 1 lists detected coding agents with sessions in this folder,
/// an empty-state callout when none exist yet, and collapsible "Installed, no sessions here" and
/// "Not installed" sections; Page 2 drills into one agent's saved sessions with search &amp; resume actions.
/// </summary>
public sealed class AwSessionsPanelView : Component
{
    private AwSessionsPanelState? _subscribedState;

    public AwSessionsPanelState State { get; set; } = new();

    public string WorkspaceFilter { get; set; } = "all";

    public IReadOnlyList<string>? AvailableWorkspaces { get; set; }

    public Action<string>? OnWorkspaceFilterChanged { get; set; }

    public Action? OnRefresh { get; set; }

    public Action<AwSessionItemRow>? OnContinueSession { get; set; }

    protected override void OnMount()
    {
        AwExplorerStyles.EnsureRegistered();
        SubscribeState(State);
    }

    protected override void OnUnmount()
    {
        UnsubscribeState();
    }

    protected override Node Build()
    {
        AwExplorerStyles.EnsureRegistered();
        SubscribeState(State);

        if (!string.IsNullOrWhiteSpace(State.SelectedAgentId))
        {
            var selected = State.Agents.FirstOrDefault(a =>
                string.Equals(a.AgentId, State.SelectedAgentId, StringComparison.Ordinal));
            if (selected is not null)
            {
                return BuildSessionsPage(selected);
            }
        }

        return BuildAgentsPage();
    }

    protected override bool PropsEqual(Component other) => false;

    protected override void AdoptProps(Component other)
    {
        var o = (AwSessionsPanelView)other;
        State = o.State;
        WorkspaceFilter = o.WorkspaceFilter;
        AvailableWorkspaces = o.AvailableWorkspaces;
        OnWorkspaceFilterChanged = o.OnWorkspaceFilterChanged;
        OnRefresh = o.OnRefresh;
        OnContinueSession = o.OnContinueSession;
        SubscribeState(State);
    }

    private void HandleStateChanged(object? sender, PropertyChangedEventArgs e) => Invalidate();

    private void SubscribeState(AwSessionsPanelState target)
    {
        if (ReferenceEquals(_subscribedState, target))
        {
            return;
        }

        UnsubscribeState();
        _subscribedState = target;
        _subscribedState.PropertyChanged += HandleStateChanged;
    }

    private void UnsubscribeState()
    {
        if (_subscribedState is null)
        {
            return;
        }

        _subscribedState.PropertyChanged -= HandleStateChanged;
        _subscribedState = null;
    }

    private Node BuildAgentsPage()
    {
        var installedCount = State.InstalledCount > 0
            ? State.InstalledCount
            : State.Agents.Count + State.QuietAgents.Count;
        var installedText = string.Format(
            CultureInfo.CurrentUICulture,
            AppLangResources.Get(AppLangResourceKind.SessionsInstalledCount),
            installedCount);
        var refreshTip = AppLangResources.Get(AppLangResourceKind.SessionsRefresh);

        var header = new Div
        {
            Class = "octopus-explorer-header",
            Children =
            {
                new Span
                {
                    Class = "octopus-explorer-caption",
                    Style = "flex: 1;",
                    Children = { new Text(AppLangResources.Get(AppLangResourceKind.SessionsAgentsCaption)) },
                },
                new Div
                {
                    Style = "display: flex; flex-direction: row; align-items: center; gap: 4px; flex-shrink: 0;",
                    Children =
                    {
                        new Span
                        {
                            Class = "octopus-explorer-hint",
                            Children = { new Text(installedText) },
                        },
                        new Div
                        {
                            Class = State.IsLoading ? "octopus-explorer-icon-btn busy" : "octopus-explorer-icon-btn",
                            Attributes =
                            {
                                ["data-slot"] = "sessions-refresh-btn",
                                ["data-loading"] = State.IsLoading ? "true" : "false",
                                ["title"] = refreshTip,
                                ["aria-label"] = refreshTip,
                            },
                            OnClick = _ =>
                            {
                                if (!State.IsLoading)
                                {
                                    OnRefresh?.Invoke();
                                }
                            },
                            Children = State.IsLoading
                                ? [new ProgressRing { Indeterminate = true, Size = 12f }]
                                : [new Icon { Document = ArcIcons.RefreshCw, Size = "13px" }],
                        },
                    },
                },
            },
        };

        var allSessions = State.Agents
            .Where(static a => a.Sessions is { Count: > 0 })
            .SelectMany(static a => a.Sessions!);
        var workspaceChips = BuildWorkspaceFilterBar(ResolveWorkspaceOptions(allSessions));
        var activeWorkspace = NormalizeWorkspaceFilter(WorkspaceFilter);
        var visibleAgents = IsAllWorkspaceFilter(activeWorkspace)
            ? State.Agents.ToList()
            : State.Agents
                .Where(a => a.Sessions is null || a.Sessions.Any(s => MatchesWorkspace(s, activeWorkspace)))
                .ToList();

        var bodyItems = new NodeList();
        if (State.IsLoading)
        {
            bodyItems.Add(new Div
            {
                Class = "octopus-ex-inline-loading",
                Attributes = { ["data-slot"] = "sessions-loading" },
                Children =
                {
                    new ProgressRing { Indeterminate = true, Size = 12f },
                    new Span
                    {
                        Class = "octopus-explorer-hint",
                        Children = { new Text(AppLangResources.Get(AppLangResourceKind.SessionsLoading)) },
                    },
                },
            });
        }

        if (visibleAgents.Count == 0 && !State.IsLoading)
        {
            bodyItems.Add(new Div
            {
                Class = "octopus-ex-empty-wrap",
                Attributes = { ["data-slot"] = "sessions-empty-state" },
                Children =
                {
                    new Div
                    {
                        Class = "octopus-ex-empty-icon",
                        Children = { new Icon { Document = ArcIcons.MessageSquare, Size = "18px" } },
                    },
                    new Span
                    {
                        Class = "octopus-ex-empty-title",
                        Children = { new Text(AppLangResources.Get(AppLangResourceKind.SessionsEmptyTitle)) },
                    },
                    new Span
                    {
                        Class = "octopus-ex-empty-desc",
                        Children = { new Text(AppLangResources.Get(AppLangResourceKind.SessionsEmptyHint)) },
                    },
                },
            });
        }
        else
        {
            foreach (var agent in visibleAgents)
            {
                var captured = agent;
                bodyItems.Add(new Div
                {
                    Key = $"agent-{agent.AgentId}",
                    Class = "octopus-ex-row-btn",
                    Style = "padding: 5px 8px; gap: 8px;",
                    OnClick = _ =>
                    {
                        State.SelectedAgentId = captured.AgentId;
                        Invalidate();
                    },
                    Children =
                    {
                        new AgentIcon { AgentId = agent.AgentId, AgentName = agent.Name, Size = 20 },
                        new Div
                        {
                            Style = "display: flex; flex-direction: column; flex: 1; min-width: 0;",
                            Children =
                            {
                                new Span
                                {
                                    Class = "octopus-tree-name",
                                    Style = "font-weight: 600;",
                                    Children = { new Text(agent.Name) },
                                },
                                new Span
                                {
                                    Class = "octopus-explorer-hint",
                                    Style = "white-space: nowrap; overflow: hidden; text-overflow: ellipsis;",
                                    Children = { new Text(agent.Summary) },
                                },
                            },
                        },
                        new Icon { Document = ArcIcons.ChevronRight, Size = "13px" },
                    },
                });
            }
        }

        var quietCount = State.QuietAgents.Count > 0 ? State.QuietAgents.Count : Math.Max(0, installedCount - State.Agents.Count);
        if (quietCount > 0 || State.QuietAgents.Count > 0)
        {
            bodyItems.Add(new Div
            {
                Class = "octopus-ex-row-btn",
                Style = "margin-top: 8px;",
                OnClick = _ =>
                {
                    State.IsQuietExpanded = !State.IsQuietExpanded;
                    Invalidate();
                },
                Children =
                {
                    new Span
                    {
                        Class = "octopus-explorer-caption",
                        Style = "flex: 1;",
                        Children = { new Text(AppLangResources.Get(AppLangResourceKind.SessionsQuietGroup)) },
                    },
                    new Span
                    {
                        Class = "octopus-explorer-hint",
                        Children = { new Text(quietCount.ToString(CultureInfo.InvariantCulture)) },
                    },
                    new Div
                    {
                        Class = State.IsQuietExpanded ? "octopus-disclosure-chevron expanded" : "octopus-disclosure-chevron",
                        Children = { new Icon { Document = ArcIcons.ChevronDown, Size = "12px" } },
                    },
                },
            });

            if (State.IsQuietExpanded)
            {
                foreach (var quiet in State.QuietAgents)
                {
                    bodyItems.Add(new Div
                    {
                        Key = $"quiet-{quiet.AgentId}",
                        Style = "display: flex; flex-direction: row; align-items: center; gap: 8px; padding: 5px 10px; opacity: 0.62;",
                        Children =
                        {
                            new AgentIcon { AgentId = quiet.AgentId, AgentName = quiet.Name, Size = 18 },
                            new Div
                            {
                                Style = "display: flex; flex-direction: column; flex: 1; min-width: 0;",
                                Children =
                                {
                                    new Span
                                    {
                                        Class = "octopus-tree-name",
                                        Style = "font-weight: 600;",
                                        Children = { new Text(quiet.Name) },
                                    },
                                    new Span
                                    {
                                        Class = "octopus-explorer-hint",
                                        Children = { new Text(quiet.Summary) },
                                    },
                                },
                            },
                        },
                    });
                }
            }
        }

        if (State.NotInstalledCount > 0)
        {
            bodyItems.Add(new Div
            {
                Class = "octopus-ex-row-btn",
                OnClick = _ =>
                {
                    State.IsNotInstalledExpanded = !State.IsNotInstalledExpanded;
                    Invalidate();
                },
                Children =
                {
                    new Span
                    {
                        Class = "octopus-explorer-caption",
                        Style = "flex: 1;",
                        Children = { new Text(AppLangResources.Get(AppLangResourceKind.SessionsNotInstalledGroup)) },
                    },
                    new Span
                    {
                        Class = "octopus-explorer-hint",
                        Children = { new Text(State.NotInstalledCount.ToString(CultureInfo.InvariantCulture)) },
                    },
                    new Div
                    {
                        Class = State.IsNotInstalledExpanded ? "octopus-disclosure-chevron expanded" : "octopus-disclosure-chevron",
                        Children = { new Icon { Document = ArcIcons.ChevronDown, Size = "12px" } },
                    },
                },
            });

            if (State.IsNotInstalledExpanded)
            {
                bodyItems.Add(new Span
                {
                    Class = "octopus-explorer-hint",
                    Style = "padding: 2px 10px 6px 10px; display: block;",
                    Children = { new Text(AppLangResources.Get(AppLangResourceKind.SessionsNotInstalledHint)) },
                });
            }
        }

        var pageChildren = new NodeList { header };
        if (workspaceChips is not null)
        {
            pageChildren.Add(workspaceChips);
        }

        pageChildren.Add(new ScrollArea
        {
            Orientation = ScrollOrientation.Vertical,
            ShowFadeMask = false,
            Class = "flex-1 min-h-0",
            Children = new NodeList
            {
                new Div
                {
                    Style = "display: flex; flex-direction: column; padding: 0 6px 12px 6px; gap: 2px;",
                    Children = bodyItems,
                },
            },
        });

        return new Div
        {
            Attributes = { ["data-slot"] = "sessions-panel-view" },
            Style = "display: flex; flex-direction: column; width: 100%; height: 100%; min-height: 0;",
            Children = pageChildren,
        };
    }

    private Node BuildSessionsPage(AwSessionAgentRow agent)
    {
        var backTip = AppLangResources.Get(AppLangResourceKind.SessionsBack);
        var refreshTip = AppLangResources.Get(AppLangResourceKind.SessionsRefresh);
        var filter = State.FilterText.Trim();
        var activeWorkspace = NormalizeWorkspaceFilter(WorkspaceFilter);
        var workspaceOptions = ResolveWorkspaceOptions(agent.Sessions);
        var workspaceChips = BuildWorkspaceFilterBar(workspaceOptions);
        var showWorkspaceTag = workspaceOptions.Count > 1;

        var sessions = (agent.Sessions ?? [])
            .Where(s => MatchesWorkspace(s, activeWorkspace))
            .Where(s => filter.Length == 0
                || s.Title.Contains(filter, StringComparison.OrdinalIgnoreCase)
                || s.MetaText.Contains(filter, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrWhiteSpace(s.WorkspaceLabel)
                    && s.WorkspaceLabel.Contains(filter, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        var rows = new NodeList();
        foreach (var item in sessions)
        {
            var captured = item;
            var metaRowChildren = new NodeList
            {
                new Span
                {
                    Class = "octopus-explorer-hint",
                    Style = "flex: 1; min-width: 0; white-space: nowrap; overflow: hidden; text-overflow: ellipsis;",
                    Children = { new Text(item.MetaText) },
                },
            };

            if ((showWorkspaceTag || item.IsWorktree) && !string.IsNullOrWhiteSpace(item.WorkspaceLabel))
            {
                metaRowChildren.Add(new Span
                {
                    Class = "octopus-ex-chip",
                    Attributes = { ["data-slot"] = "session-workspace-tag" },
                    Style = "flex-shrink: 0;",
                    Children = { new Text(item.WorkspaceLabel!) },
                });
            }

            rows.Add(new Div
            {
                Key = item.SessionId,
                Class = "octopus-ex-row-btn",
                Attributes = { ["data-slot"] = "session-item-row" },
                Style = "flex-direction: column; align-items: stretch; gap: 2px; padding: 5px 8px;",
                OnClick = _ => OnContinueSession?.Invoke(captured),
                Children =
                {
                    new Div
                    {
                        Style = "display: flex; flex-direction: row; align-items: center; gap: 6px;",
                        Children =
                        {
                            new Span
                            {
                                Class = "octopus-tree-name",
                                Style = "font-weight: 500;",
                                Children = { new Text(item.Title) },
                            },
                            new Span
                            {
                                Class = "octopus-explorer-hint",
                                Style = "flex-shrink: 0;",
                                Children = { new Text(item.WhenText) },
                            },
                        },
                    },
                    new Div
                    {
                        Style = "display: flex; flex-direction: row; align-items: center; gap: 6px; min-width: 0;",
                        Children = metaRowChildren,
                    },
                },
            });
        }

        var pageChildren = new NodeList
        {
            new Div
            {
                Class = "octopus-explorer-header",
                Children =
                {
                    new Div
                    {
                        Style = "display: flex; flex-direction: row; align-items: center; gap: 5px; flex: 1; min-width: 0;",
                        Children =
                        {
                            new Div
                            {
                                Class = "octopus-explorer-icon-btn",
                                Attributes = { ["title"] = backTip, ["aria-label"] = backTip },
                                OnClick = _ =>
                                {
                                    State.SelectedAgentId = null;
                                    Invalidate();
                                },
                                Children = [new Icon { Document = ArcIcons.ChevronLeft, Size = "14px" }],
                            },
                            new AgentIcon { AgentId = agent.AgentId, AgentName = agent.Name, Size = 16 },
                            new Span
                            {
                                Class = "octopus-explorer-project-title",
                                Children = { new Text(agent.Name) },
                            },
                        },
                    },
                    new Div
                    {
                        Class = State.IsLoading ? "octopus-explorer-icon-btn busy" : "octopus-explorer-icon-btn",
                        Attributes =
                        {
                            ["data-slot"] = "sessions-refresh-btn",
                            ["data-loading"] = State.IsLoading ? "true" : "false",
                            ["title"] = refreshTip,
                            ["aria-label"] = refreshTip,
                        },
                        OnClick = _ =>
                        {
                            if (!State.IsLoading)
                            {
                                OnRefresh?.Invoke();
                            }
                        },
                        Children = State.IsLoading
                            ? [new ProgressRing { Indeterminate = true, Size = 12f }]
                            : [new Icon { Document = ArcIcons.RefreshCw, Size = "13px" }],
                    },
                },
            },
            new Div
            {
                Style = "padding: 0 8px;",
                Children =
                {
                    new SearchField
                    {
                        Size = ControlSize.Small,
                        Value = State.FilterText,
                        Placeholder = AppLangResources.Get(AppLangResourceKind.SessionsSearch),
                        ValueChanged = v =>
                        {
                            State.FilterText = v;
                            Invalidate();
                        },
                    },
                },
            },
        };

        if (workspaceChips is not null)
        {
            pageChildren.Add(workspaceChips);
        }

        pageChildren.Add(new ScrollArea
        {
            Orientation = ScrollOrientation.Vertical,
            ShowFadeMask = false,
            Class = "flex-1 min-h-0",
            Children = new NodeList
            {
                rows.Count == 0
                    ? State.IsLoading
                        ? new Div
                        {
                            Class = "octopus-ex-inline-loading",
                            Attributes = { ["data-slot"] = "sessions-loading" },
                            Children =
                            {
                                new ProgressRing { Indeterminate = true, Size = 12f },
                                new Span
                                {
                                    Class = "octopus-explorer-hint",
                                    Children = { new Text(AppLangResources.Get(AppLangResourceKind.SessionsLoading)) },
                                },
                            },
                        }
                        : new Span
                        {
                            Class = "octopus-explorer-hint",
                            Style = "padding: 10px 12px; display: block;",
                            Children = { new Text(AppLangResources.Get(AppLangResourceKind.SessionsNoMatch)) },
                        }
                    : new Div
                    {
                        Style = "display: flex; flex-direction: column; padding: 0 6px 12px 6px; gap: 2px;",
                        Children = rows,
                    },
            },
        });

        return new Div
        {
            Attributes = { ["data-slot"] = "sessions-panel-view" },
            Style = "display: flex; flex-direction: column; width: 100%; height: 100%; min-height: 0; gap: 4px;",
            Children = pageChildren,
        };
    }

    private List<string> ResolveWorkspaceOptions(IEnumerable<AwSessionItemRow>? sessions)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (AvailableWorkspaces is not null)
        {
            foreach (var ws in AvailableWorkspaces)
            {
                if (!string.IsNullOrWhiteSpace(ws))
                {
                    var trimmed = ws.Trim();
                    if (!IsAllWorkspaceFilter(trimmed) && seen.Add(trimmed))
                    {
                        result.Add(trimmed);
                    }
                }
            }
        }

        if (sessions is not null)
        {
            foreach (var session in sessions)
            {
                if (!string.IsNullOrWhiteSpace(session.WorkspaceLabel))
                {
                    var trimmed = session.WorkspaceLabel!.Trim();
                    if (!IsAllWorkspaceFilter(trimmed) && seen.Add(trimmed))
                    {
                        result.Add(trimmed);
                    }
                }
            }
        }

        return result;
    }

    private Node? BuildWorkspaceFilterBar(IReadOnlyList<string> workspaces)
    {
        if (workspaces.Count <= 1)
        {
            return null;
        }

        var active = NormalizeWorkspaceFilter(WorkspaceFilter);
        var isAllActive = IsAllWorkspaceFilter(active);
        var isZh = AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);

        var chips = new NodeList
        {
            new Div
            {
                Key = "ws-chip-all",
                Class = isAllActive ? "octo-sessions-workspace-chip active" : "octo-sessions-workspace-chip",
                Attributes =
                {
                    ["data-slot"] = "sessions-workspace-chip",
                    ["data-workspace"] = "all",
                    ["data-active"] = isAllActive ? "true" : "false",
                },
                OnClick = _ => SelectWorkspaceFilter("all"),
                Children = { new Text(isZh ? "全部" : "All") },
            },
        };

        foreach (var workspace in workspaces)
        {
            var captured = workspace;
            var isSelected = !isAllActive && string.Equals(active, captured, StringComparison.OrdinalIgnoreCase);
            chips.Add(new Div
            {
                Key = $"ws-chip-{captured}",
                Class = isSelected ? "octo-sessions-workspace-chip active" : "octo-sessions-workspace-chip",
                Attributes =
                {
                    ["data-slot"] = "sessions-workspace-chip",
                    ["data-workspace"] = captured,
                    ["data-active"] = isSelected ? "true" : "false",
                    ["title"] = captured,
                },
                OnClick = _ => SelectWorkspaceFilter(captured),
                Children = { new Text(captured) },
            });
        }

        return new Div
        {
            Class = "octo-sessions-workspace-chips",
            Attributes = { ["data-slot"] = "sessions-workspace-filter" },
            Children = chips,
        };
    }

    private void SelectWorkspaceFilter(string workspace)
    {
        var normalized = NormalizeWorkspaceFilter(workspace);
        if (string.Equals(NormalizeWorkspaceFilter(WorkspaceFilter), normalized, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        WorkspaceFilter = normalized;
        OnWorkspaceFilterChanged?.Invoke(normalized);
        Invalidate();
    }

    private static string NormalizeWorkspaceFilter(string? filter) =>
        string.IsNullOrWhiteSpace(filter) ? "all" : filter.Trim();

    private static bool IsAllWorkspaceFilter(string? filter) =>
        string.IsNullOrWhiteSpace(filter) || string.Equals(filter.Trim(), "all", StringComparison.OrdinalIgnoreCase);

    private static bool MatchesWorkspace(AwSessionItemRow session, string activeWorkspace) =>
        IsAllWorkspaceFilter(activeWorkspace)
        || (!string.IsNullOrWhiteSpace(session.WorkspaceLabel)
            && string.Equals(session.WorkspaceLabel.Trim(), activeWorkspace, StringComparison.OrdinalIgnoreCase));
}
