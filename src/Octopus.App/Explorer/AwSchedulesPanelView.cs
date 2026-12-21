using System.Globalization;
using AwA.Arc;
using AwAUI.UI;
using Octopus.App.Localization;
using ArcButton = AwA.Arc.Button;
using ArcInput = AwA.Arc.Input;
using Component = AwAUI.UI.Component;

namespace Octopus.App.Explorer;

/// <summary>
/// 1:1 Avalonia <c>SchedulesTabView</c>: Page 1 displays the header with <c>+ New</c> primary button and
/// Refresh icon plus either the empty-state view or schedule cards with enable switch, chips, run history,
/// and Run Now / Edit / Delete actions; Page 2 provides the inline Create / Edit schedule form.
/// </summary>
public sealed class AwSchedulesPanelView : Component
{
    public AwSchedulesPanelState State { get; set; } = new();

    public Action? OnRefresh { get; set; }

    public Action<AwScheduleRow>? OnRunNow { get; set; }

    public Action<AwScheduleRow>? OnDelete { get; set; }

    public Action<AwScheduleRow>? OnToggleEnabled { get; set; }

    public Action<AwScheduleRow>? OnSaveSchedule { get; set; }

    public Action<AwScheduleRunRow>? OnOpenRunSession { get; set; }

    protected override void OnMount()
    {
        AwExplorerStyles.EnsureRegistered();
    }

    protected override Node Build()
    {
        AwExplorerStyles.EnsureRegistered();
        return State.IsEditing ? BuildEditorPage() : BuildListPage();
    }

    protected override bool PropsEqual(Component other) => false;

    protected override void AdoptProps(Component other)
    {
        var o = (AwSchedulesPanelView)other;
        State = o.State;
        OnRefresh = o.OnRefresh;
        OnRunNow = o.OnRunNow;
        OnDelete = o.OnDelete;
        OnToggleEnabled = o.OnToggleEnabled;
        OnSaveSchedule = o.OnSaveSchedule;
        OnOpenRunSession = o.OnOpenRunSession;
    }

    private Node BuildListPage()
    {
        var refreshTip = AppLangResources.Get(AppLangResourceKind.SessionsRefresh);
        var newTip = AppLangResources.Get(AppLangResourceKind.SchedulesNewTip);

        var header = new Div
        {
            Class = "octopus-explorer-header",
            Children =
            {
                new Span
                {
                    Class = "octopus-explorer-caption",
                    Style = "flex: 1;",
                    Children = { new Text(AppLangResources.Get(AppLangResourceKind.SchedulesHeader)) },
                },
                new Div
                {
                    Style = "display: flex; flex-direction: row; align-items: center; gap: 4px; flex-shrink: 0;",
                    Children =
                    {
                        new ArcButton
                        {
                            Variant = ButtonVariant.Primary,
                            Size = ControlSize.Small,
                            OnClick = _ =>
                            {
                                State.BeginCreate();
                                Invalidate();
                            },
                            Rest = new AttributeDictionary
                            {
                                ["data-slot"] = "schedules-new-btn",
                                ["title"] = newTip,
                            },
                            Children = new NodeList
                            {
                                new Icon { Document = ArcIcons.Plus, Size = "12px" },
                                new Text(AppLangResources.Get(AppLangResourceKind.SchedulesNewButton)),
                            },
                        },
                        new Div
                        {
                            Class = "octopus-explorer-icon-btn",
                            Attributes = { ["title"] = refreshTip, ["aria-label"] = refreshTip },
                            OnClick = _ => OnRefresh?.Invoke(),
                            Children = [new Icon { Document = ArcIcons.RefreshCw, Size = "13px" }],
                        },
                    },
                },
            },
        };

        Node body;
        if (State.Schedules.Count == 0)
        {
            body = new Div
            {
                Class = "octopus-ex-empty-wrap",
                Attributes = { ["data-slot"] = "schedules-empty-state" },
                Children =
                {
                    new Div
                    {
                        Class = "octopus-ex-empty-icon",
                        Children = { new Icon { Document = ArcIcons.Calendar, Size = "18px" } },
                    },
                    new Span
                    {
                        Class = "octopus-ex-empty-title",
                        Children = { new Text(AppLangResources.Get(AppLangResourceKind.SchedulesEmptyTitle)) },
                    },
                    new Span
                    {
                        Class = "octopus-ex-empty-desc",
                        Children = { new Text(AppLangResources.Get(AppLangResourceKind.SchedulesEmptyDesc)) },
                    },
                },
            };
        }
        else
        {
            var cards = new NodeList();
            foreach (var schedule in State.Schedules)
            {
                cards.Add(BuildScheduleCard(schedule));
            }

            body = new ScrollArea
            {
                Orientation = ScrollOrientation.Vertical,
                ShowFadeMask = false,
                Class = "flex-1 min-h-0",
                Children = new NodeList
                {
                    new Div
                    {
                        Style = "display: flex; flex-direction: column; gap: 8px; padding: 6px 8px 12px 8px;",
                        Children = cards,
                    },
                },
            };
        }

        return new Div
        {
            Attributes = { ["data-slot"] = "schedules-panel-view" },
            Style = "display: flex; flex-direction: column; width: 100%; height: 100%; min-height: 0;",
            Children = { header, body },
        };
    }

    private Node BuildScheduleCard(AwScheduleRow schedule)
    {
        var captured = schedule;
        var chips = new NodeList
        {
            new Span { Class = "octopus-ex-chip", Children = { new Text(schedule.AgentLabel) } },
        };
        if (!string.IsNullOrWhiteSpace(schedule.ModelLabel))
        {
            chips.Add(new Span { Class = "octopus-ex-chip", Children = { new Text(schedule.ModelLabel!) } });
        }

        if (!string.IsNullOrWhiteSpace(schedule.LastStatusLabel))
        {
            chips.Add(new Span { Class = "octopus-ex-chip", Children = { new Text(schedule.LastStatusLabel!) } });
        }

        var runNowTip = AppLangResources.Get(AppLangResourceKind.SchedulesRunNowTip);
        var editTip = AppLangResources.Get(AppLangResourceKind.SchedulesEditTip);
        var deleteTip = AppLangResources.Get(AppLangResourceKind.SchedulesDeleteTip);

        var cardChildren = new NodeList
        {
            new Div
            {
                Style = "display: flex; flex-direction: row; align-items: center; justify-content: space-between; gap: 6px;",
                Children =
                {
                    new Span
                    {
                        Class = "octopus-tree-name",
                        Style = "font-weight: 600;",
                        Children = { new Text(schedule.Title) },
                    },
                    new Switch
                    {
                        Checked = schedule.IsEnabled,
                        CheckedChanged = v =>
                        {
                            captured.IsEnabled = v;
                            OnToggleEnabled?.Invoke(captured);
                            Invalidate();
                        },
                    },
                },
            },
            new Div
            {
                Style = "display: flex; flex-direction: row; flex-wrap: wrap; gap: 4px;",
                Children = chips,
            },
            new Div
            {
                Style = "display: flex; flex-direction: row; align-items: center; gap: 5px;",
                Children =
                {
                    new Icon { Document = AwExplorerIcons.CalendarClock, Size = "12px" },
                    new Span
                    {
                        Class = "octopus-explorer-hint",
                        Children = { new Text(schedule.TriggerSummary) },
                    },
                },
            },
        };

        if (!string.IsNullOrWhiteSpace(schedule.NextRunSummary) || !string.IsNullOrWhiteSpace(schedule.TimeZoneLabel))
        {
            var metaRow = new NodeList();
            if (!string.IsNullOrWhiteSpace(schedule.NextRunSummary))
            {
                metaRow.Add(new Span
                {
                    Class = "octopus-explorer-hint",
                    Style = "flex: 1; min-width: 0; white-space: nowrap; overflow: hidden; text-overflow: ellipsis;",
                    Children = { new Text(schedule.NextRunSummary) },
                });
            }

            if (!string.IsNullOrWhiteSpace(schedule.TimeZoneLabel))
            {
                metaRow.Add(new Span
                {
                    Class = "octopus-explorer-hint",
                    Style = "flex-shrink: 0;",
                    Children = { new Text(schedule.TimeZoneLabel!) },
                });
            }

            cardChildren.Add(new Div
            {
                Style = "display: flex; flex-direction: row; align-items: center; justify-content: space-between; gap: 6px;",
                Children = metaRow,
            });
        }

        if (!string.IsNullOrWhiteSpace(schedule.PromptPreview))
        {
            cardChildren.Add(new Span
            {
                Class = "octopus-explorer-hint",
                Children = { new Text(schedule.PromptPreview) },
            });
        }

        var runsHeaderText = schedule.RecentRuns.Count > 0
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"{AppLangResources.Get(AppLangResourceKind.SchedulesRunsSection)} ({schedule.RecentRuns.Count})")
            : AppLangResources.Get(AppLangResourceKind.SchedulesRunsSection);

        cardChildren.Add(new Div
        {
            Style = "display: flex; flex-direction: row; align-items: center; justify-content: space-between; gap: 4px;",
            Children =
            {
                new Div
                {
                    Class = "octopus-explorer-tab-btn",
                    Style = "height: 22px; min-height: 22px; padding: 0 5px; gap: 4px; font-size: 11px;",
                    Attributes =
                    {
                        ["data-slot"] = "schedule-runs-toggle",
                        ["data-expanded"] = schedule.IsRunsExpanded ? "true" : "false",
                    },
                    OnClick = _ =>
                    {
                        captured.IsRunsExpanded = !captured.IsRunsExpanded;
                        Invalidate();
                    },
                    Children =
                    {
                        new Icon
                        {
                            Document = schedule.IsRunsExpanded ? ArcIcons.ChevronDown : ArcIcons.ChevronRight,
                            Size = "12px",
                        },
                        new Span { Children = { new Text(runsHeaderText) } },
                    },
                },
                new Div
                {
                    Style = "display: flex; flex-direction: row; align-items: center; justify-content: flex-end; gap: 2px;",
                    Children =
                    {
                        new Div
                        {
                            Class = "octopus-explorer-icon-btn",
                            Attributes = { ["data-slot"] = "schedule-run-now-btn", ["title"] = runNowTip, ["aria-label"] = runNowTip },
                            OnClick = _ => OnRunNow?.Invoke(captured),
                            Children = [new Icon { Document = ArcIcons.Play, Size = "12px" }],
                        },
                        new Div
                        {
                            Class = "octopus-explorer-icon-btn",
                            Attributes = { ["data-slot"] = "schedule-edit-btn", ["title"] = editTip, ["aria-label"] = editTip },
                            OnClick = _ =>
                            {
                                State.BeginEdit(captured);
                                Invalidate();
                            },
                            Children = [new Icon { Document = ArcIcons.Pencil, Size = "12px" }],
                        },
                        new Div
                        {
                            Class = "octopus-explorer-icon-btn",
                            Attributes = { ["data-slot"] = "schedule-delete-btn", ["title"] = deleteTip, ["aria-label"] = deleteTip },
                            OnClick = _ =>
                            {
                                if (OnDelete is not null)
                                {
                                    OnDelete(captured);
                                }
                                else
                                {
                                    State.Schedules.Remove(captured);
                                }

                                Invalidate();
                            },
                            Children = [new Icon { Document = ArcIcons.Trash2, Size = "12px" }],
                        },
                    },
                },
            },
        });

        if (schedule.IsRunsExpanded)
        {
            var runRows = new NodeList();
            if (schedule.RecentRuns.Count == 0)
            {
                runRows.Add(new Span
                {
                    Class = "octopus-explorer-hint",
                    Children = { new Text(AppLangResources.Get(AppLangResourceKind.SchedulesRunsEmpty)) },
                });
            }
            else
            {
                foreach (var run in schedule.RecentRuns)
                {
                    var capturedRun = run;
                    var headerChildren = new NodeList
                    {
                        new Badge
                        {
                            Variant = ResolveRunBadgeVariant(run.StatusLabel),
                            Children = new NodeList { new Text(run.StatusLabel) },
                        },
                        new Span
                        {
                            Class = "octopus-explorer-hint",
                            Style = "flex: 1; min-width: 0; white-space: nowrap; overflow: hidden; text-overflow: ellipsis;",
                            Children = { new Text(run.TimeText) },
                        },
                    };

                    if (run.CanOpenSession)
                    {
                        headerChildren.Add(new ArcButton
                        {
                            Variant = ButtonVariant.Ghost,
                            Size = ControlSize.Small,
                            OnClick = _ => OnOpenRunSession?.Invoke(capturedRun),
                            Rest = new AttributeDictionary { ["data-slot"] = "schedule-run-open-session-btn" },
                            Children = new NodeList
                            {
                                new Icon { Document = ArcIcons.ExternalLink, Size = "11px" },
                                new Span
                                {
                                    Style = "margin-left: 3px;",
                                    Children = { new Text(AppLangResources.Get(AppLangResourceKind.SchedulesOpenSession)) },
                                },
                            },
                        });
                    }

                    var runChildren = new NodeList
                    {
                        new Div
                        {
                            Style = "display: flex; flex-direction: row; align-items: center; gap: 6px;",
                            Children = headerChildren,
                        },
                    };

                    if (!string.IsNullOrWhiteSpace(run.DetailText))
                    {
                        runChildren.Add(new Span
                        {
                            Class = "octopus-explorer-hint",
                            Style = "white-space: normal; word-break: break-word;",
                            Children = { new Text(run.DetailText!) },
                        });
                    }

                    runRows.Add(new Div
                    {
                        Key = run.RunId,
                        Class = "octopus-schedule-run-row",
                        Attributes = { ["data-slot"] = "schedule-run-row", ["data-run-id"] = run.RunId },
                        Children = runChildren,
                    });
                }
            }

            cardChildren.Add(new Div
            {
                Attributes = { ["data-slot"] = "schedule-runs-list" },
                Style = "display: flex; flex-direction: column; gap: 4px;",
                Children = runRows,
            });
        }

        return new Div
        {
            Key = schedule.Id,
            Class = schedule.IsEnabled ? "octopus-schedule-card" : "octopus-schedule-card paused",
            Attributes = { ["data-slot"] = "schedule-card" },
            Children = cardChildren,
        };
    }

    private Node BuildEditorPage()
    {
        var cancelLabel = AppLangResources.Get(AppLangResourceKind.SchedulesCancel);
        var saveLabel = AppLangResources.Get(AppLangResourceKind.SchedulesSave);

        return new Div
        {
            Attributes = { ["data-slot"] = "schedules-editor-view" },
            Style = "display: flex; flex-direction: column; width: 100%; height: 100%; min-height: 0; gap: 6px;",
            Children =
            {
                new Div
                {
                    Class = "octopus-explorer-header",
                    Children =
                    {
                        new Div
                        {
                            Style = "display: flex; flex-direction: row; align-items: center; gap: 6px; flex: 1; min-width: 0;",
                            Children =
                            {
                                new Div
                                {
                                    Class = "octopus-explorer-icon-btn",
                                    Attributes = { ["title"] = cancelLabel, ["aria-label"] = cancelLabel },
                                    OnClick = _ =>
                                    {
                                        State.CancelEdit();
                                        Invalidate();
                                    },
                                    Children = [new Icon { Document = ArcIcons.ArrowLeft, Size = "14px" }],
                                },
                                new Span
                                {
                                    Class = "octopus-explorer-project-title",
                                    Children = { new Text(AppLangResources.Get(AppLangResourceKind.SchedulesNewButton)) },
                                },
                            },
                        },
                    },
                },
                new ScrollArea
                {
                    Orientation = ScrollOrientation.Vertical,
                    ShowFadeMask = false,
                    Class = "flex-1 min-h-0",
                    Children = new NodeList
                    {
                        new Div
                        {
                            Style = "display: flex; flex-direction: column; gap: 8px; padding: 4px 8px;",
                            Children =
                            {
                                BuildField(
                                    AppLangResources.Get(AppLangResourceKind.SchedulesFieldTitle),
                                    new ArcInput
                                    {
                                        Size = ControlSize.Small,
                                        Value = State.FormTitle,
                                        Placeholder = AppLangResources.Get(AppLangResourceKind.SchedulesFieldTitlePlaceholder),
                                        ValueChanged = v => State.FormTitle = v,
                                    }),
                                BuildField(
                                    AppLangResources.Get(AppLangResourceKind.SchedulesFieldAgent),
                                    new ArcInput
                                    {
                                        Size = ControlSize.Small,
                                        Value = State.FormAgentId,
                                        Placeholder = "claude",
                                        ValueChanged = v => State.FormAgentId = v,
                                    }),
                                BuildField(
                                    AppLangResources.Get(AppLangResourceKind.SchedulesFieldCron),
                                    new ArcInput
                                    {
                                        Size = ControlSize.Small,
                                        Value = State.FormScheduleExpr,
                                        Placeholder = AppLangResources.Get(AppLangResourceKind.SchedulesFieldCronPlaceholder),
                                        ValueChanged = v => State.FormScheduleExpr = v,
                                    }),
                                BuildField(
                                    AppLangResources.Get(AppLangResourceKind.SchedulesFieldPrompt),
                                    new Textarea
                                    {
                                        Value = State.FormPrompt,
                                        Placeholder = AppLangResources.Get(AppLangResourceKind.SchedulesFieldPromptPlaceholder),
                                        Rows = 3,
                                        ValueChanged = v => State.FormPrompt = v,
                                    }),
                            },
                        },
                    },
                },
                new Div
                {
                    Style = "display: flex; flex-direction: row; gap: 6px; padding: 4px 8px 8px 8px; flex-shrink: 0;",
                    Children =
                    {
                        new ArcButton
                        {
                            Variant = ButtonVariant.Secondary,
                            Size = ControlSize.Small,
                            Class = "flex-1",
                            OnClick = _ =>
                            {
                                State.CancelEdit();
                                Invalidate();
                            },
                            Children = new NodeList { new Text(cancelLabel) },
                        },
                        new ArcButton
                        {
                            Variant = ButtonVariant.Primary,
                            Size = ControlSize.Small,
                            Class = "flex-1",
                            OnClick = _ =>
                            {
                                if (State.SaveForm())
                                {
                                    if (State.LastSavedSchedule is { } saved)
                                    {
                                        OnSaveSchedule?.Invoke(saved);
                                    }

                                    Invalidate();
                                }
                            },
                            Children = new NodeList { new Text(saveLabel) },
                        },
                    },
                },
            },
        };
    }

    private static BadgeVariant ResolveRunBadgeVariant(string statusLabel)
    {
        if (statusLabel.Contains("fail", StringComparison.OrdinalIgnoreCase)
            || statusLabel.Contains("error", StringComparison.OrdinalIgnoreCase)
            || statusLabel.Contains("失败", StringComparison.Ordinal))
        {
            return BadgeVariant.Danger;
        }

        if (statusLabel.Contains("complete", StringComparison.OrdinalIgnoreCase)
            || statusLabel.Contains("success", StringComparison.OrdinalIgnoreCase)
            || statusLabel.Contains("完成", StringComparison.Ordinal))
        {
            return BadgeVariant.Success;
        }

        if (statusLabel.Contains("miss", StringComparison.OrdinalIgnoreCase)
            || statusLabel.Contains("skip", StringComparison.OrdinalIgnoreCase)
            || statusLabel.Contains("错过", StringComparison.Ordinal))
        {
            return BadgeVariant.Warning;
        }

        return BadgeVariant.Secondary;
    }

    private static Node BuildField(string label, Node input) => new Div
    {
        Style = "display: flex; flex-direction: column; gap: 3px;",
        Children =
        {
            new Span
            {
                Class = "octopus-explorer-caption",
                Children = { new Text(label) },
            },
            input,
        },
    };
}
