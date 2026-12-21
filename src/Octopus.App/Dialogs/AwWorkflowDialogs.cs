using System.Globalization;
using AwA.Arc;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.App.Common.Abstractions;
using Octopus.App.Common.Icons;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Platform;
using ArcButton = AwA.Arc.Button;
using UiInput = AwAUI.UI.Input;

namespace Octopus.App.Dialogs;

/// <summary>
/// Multi-agent parallel fan-out dispatch dialog (1:1 counterpart of <c>FanOutDispatchDialog</c>).
/// Lets the user write a shared prompt, select one or more target agents, and toggle per-agent git worktree isolation.
/// </summary>
public sealed class AwFanOutDispatchDialogView : Component
{
    private readonly HashSet<string> _selectedAgentIds = new(StringComparer.OrdinalIgnoreCase);
    private string _prompt = string.Empty;
    private bool _createWorktrees = true;
    private string? _error;
    private bool _initialized;

    public AwFanOutDispatchRequest? Request { get; set; }

    public Action<AwFanOutDispatchResult>? OnSubmit { get; set; }

    public Action? OnCancel { get; set; }

    public string CurrentPrompt => _prompt;

    public bool CreateWorktrees => _createWorktrees;

    public string? ValidationError => _error;

    public IReadOnlyList<string> SelectedAgentIds => ResolveOrderedSelectedAgentIds();

    protected override void OnMount()
    {
        AwDialogStyles.EnsureRegistered();
        AwWorkflowDialogStyles.EnsureRegistered();
    }

    public void SetPrompt(string prompt)
    {
        EnsureInitialized();
        _prompt = prompt ?? string.Empty;
        _error = null;
        Invalidate();
    }

    public void ToggleAgent(string agentId)
    {
        EnsureInitialized();
        if (string.IsNullOrWhiteSpace(agentId))
        {
            return;
        }

        if (!_selectedAgentIds.Remove(agentId))
        {
            _selectedAgentIds.Add(agentId);
        }

        _error = null;
        Invalidate();
    }

    public void SetAgentSelected(string agentId, bool selected)
    {
        EnsureInitialized();
        if (string.IsNullOrWhiteSpace(agentId))
        {
            return;
        }

        if (selected)
        {
            _selectedAgentIds.Add(agentId);
        }
        else
        {
            _selectedAgentIds.Remove(agentId);
        }

        _error = null;
        Invalidate();
    }

    public void SetCreateWorktrees(bool createWorktrees)
    {
        EnsureInitialized();
        _createWorktrees = createWorktrees;
        Invalidate();
    }

    public bool TrySubmit()
    {
        EnsureInitialized();
        var trimmedPrompt = _prompt.Trim();
        if (string.IsNullOrWhiteSpace(trimmedPrompt))
        {
            _error = AppLangResources.Get(AppLangResourceKind.CollabFanOutNeedPrompt);
            Invalidate();
            return false;
        }

        var selected = ResolveOrderedSelectedAgentIds();
        if (selected.Count == 0)
        {
            _error = AwWorkflowText.Bi("请至少选择一个目标智能体。", "Select at least one target agent before dispatching.");
            Invalidate();
            return false;
        }

        _error = null;
        OnSubmit?.Invoke(new AwFanOutDispatchResult(trimmedPrompt, selected, _createWorktrees));
        return true;
    }

    public void HandleKeyDown(KeyEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (AwDialogKeyHelper.IsEscape(e))
        {
            e.PreventDefault();
            e.StopPropagation();
            OnCancel?.Invoke();
        }
        else if (AwDialogKeyHelper.IsEnter(e)
            && (e.Modifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != KeyModifiers.None)
        {
            e.PreventDefault();
            e.StopPropagation();
            TrySubmit();
        }
    }

    protected override Node Build()
    {
        EnsureInitialized();
        var req = Request;
        var agents = req?.Agents ?? [];

        var promptArea = new Textarea
        {
            Value = _prompt,
            Placeholder = AppLangResources.Get(AppLangResourceKind.CollabFanOutPromptPlaceholder),
            Rows = 4,
            ValueChanged = v =>
            {
                _prompt = v;
                _error = null;
                Invalidate();
            },
            Rest = new AttributeDictionary { ["data-dialog-input"] = "fanout-prompt" },
        };

        var agentListChildren = new NodeList();
        if (agents.Count == 0)
        {
            agentListChildren.Add(new Div
            {
                Class = "octo-wf-empty",
                Children = [new Text(AppLangResources.Get(AppLangResourceKind.CollabFanOutNoGuiAgents))],
            });
        }
        else
        {
            foreach (var agent in agents)
            {
                var capturedId = agent.AgentId;
                var isSelected = _selectedAgentIds.Contains(capturedId);
                var metaNodes = new NodeList();
                if (!string.IsNullOrWhiteSpace(agent.ModelPreview))
                {
                    metaNodes.Add(new Badge
                    {
                        Variant = BadgeVariant.Secondary,
                        Children = [new Text(agent.ModelPreview)],
                    });
                }

                if (!string.IsNullOrWhiteSpace(agent.BranchPreview))
                {
                    metaNodes.Add(new Text(agent.BranchPreview) { Class = "octo-wf-mono-hint" });
                }

                var mainChildren = new NodeList
                {
                    new Text(agent.DisplayName) { Class = "octo-wf-row-title" },
                };
                if (metaNodes.Count > 0)
                {
                    mainChildren.Add(new Div
                    {
                        Class = "octo-wf-meta-row",
                        Children = metaNodes,
                    });
                }

                var card = new Div
                {
                    Class = isSelected ? "octo-wf-select-card selected" : "octo-wf-select-card",
                    OnClick = _ => ToggleAgent(capturedId),
                    Children =
                    [
                        new Svg(isSelected ? ArcIcons.CircleCheck : ArcIcons.Circle)
                        {
                            Style = isSelected
                                ? "width:15px;height:15px;color:var(--arc-accent-strong);flex-shrink:0;"
                                : "width:15px;height:15px;color:var(--arc-text-muted);flex-shrink:0;",
                        },
                        new AgentIcon
                        {
                            AgentId = agent.AgentId,
                            AgentName = agent.DisplayName,
                            Size = 18,
                        },
                        new Div
                        {
                            Class = "octo-wf-row-main",
                            Children = mainChildren,
                        },
                    ],
                };
                card.Attributes["data-dialog-agent"] = capturedId;
                card.Attributes["data-selected"] = isSelected ? "true" : "false";
                agentListChildren.Add(card);
            }
        }

        var worktreeToggle = new Div
        {
            Class = "octo-dialog-toggle",
            OnClick = _ => SetCreateWorktrees(!_createWorktrees),
            Children =
            [
                new Svg(_createWorktrees ? ArcIcons.CircleCheck : ArcIcons.Circle)
                {
                    Style = _createWorktrees
                        ? "width:15px;height:15px;color:var(--arc-accent-strong);flex-shrink:0;"
                        : "width:15px;height:15px;color:var(--arc-text-muted);flex-shrink:0;",
                },
                new Div
                {
                    Class = "octo-wf-row-main",
                    Children =
                    [
                        new Text(AwWorkflowText.Bi(
                            "为每个智能体创建独立分支工作区",
                            "Create an isolated branch worktree per agent"))
                        {
                            Class = "octo-wf-toggle-title",
                        },
                        new Text(AwWorkflowText.Bi(
                            "避免多智能体同时修改同一目录造成文件冲突。",
                            "Prevents concurrent edits from colliding in the main working directory."))
                        {
                            Class = "octo-dialog-hint",
                        },
                    ],
                },
            ],
        };
        worktreeToggle.Attributes["data-dialog-toggle"] = "create-worktrees";
        worktreeToggle.Attributes["data-checked"] = _createWorktrees ? "true" : "false";

        var selectedCount = SelectedAgentIds.Count;
        var agentsHeader = new Div
        {
            Class = "octo-wf-section-header",
            Children =
            [
                new Text(AppLangResources.Get(AppLangResourceKind.CollabFanOutSeatAgent)) { Class = "octo-dialog-label" },
                new Badge
                {
                    Variant = selectedCount > 0 ? BadgeVariant.Accent : BadgeVariant.Secondary,
                    Children = [new Text(AwWorkflowText.Bi($"已选 {selectedCount} 个", $"{selectedCount} selected"))],
                },
            ],
        };

        var contentChildren = new NodeList
        {
            new Div
            {
                Class = "octo-dialog-field",
                Children =
                [
                    new Text(AppLangResources.Get(AppLangResourceKind.CollabFanOutPromptLabel)) { Class = "octo-dialog-label" },
                    promptArea,
                ],
            },
            new Div
            {
                Class = "octo-dialog-field",
                Children =
                [
                    agentsHeader,
                    new Div
                    {
                        Class = "octo-wf-scroll-list",
                        Children = agentListChildren,
                    },
                ],
            },
            worktreeToggle,
        };

        if (!string.IsNullOrWhiteSpace(_error))
        {
            contentChildren.Add(AwDialogUiHelper.BuildErrorBanner(_error));
        }

        var description = string.IsNullOrWhiteSpace(req?.ProjectName)
            ? AppLangResources.Get(AppLangResourceKind.CollabFanOutDescription)
            : $"{req.ProjectName} · {AppLangResources.Get(AppLangResourceKind.CollabFanOutDescription)}";

        var root = new Div
        {
            Class = "octo-dialog-body",
            TabIndex = 0,
            OnKeyDown = HandleKeyDown,
            Children =
            [
                AwDialogUiHelper.BuildHeader(
                    AppLangResources.Get(AppLangResourceKind.CollabFanOutTitle),
                    description,
                    OnCancel),
                new Div
                {
                    Class = "octo-dialog-content",
                    Children = contentChildren,
                },
                AwDialogUiHelper.BuildFooter(
                    AppLangResources.Get(AppLangResourceKind.Cancel),
                    AppLangResources.Get(AppLangResourceKind.CollabFanOutLaunch),
                    ButtonVariant.Primary,
                    confirmDisabled: false,
                    OnCancel,
                    () => TrySubmit()),
            ],
        };
        root.Attributes["data-slot"] = "fanout-dispatch-dialog-body";
        return root;
    }

    private void EnsureInitialized()
    {
        if (_initialized)
        {
            return;
        }

        _initialized = true;
        _selectedAgentIds.Clear();
        var req = Request;
        if (req is null)
        {
            return;
        }

        _prompt = req.InitialPrompt;
        _createWorktrees = req.DefaultCreateWorktrees;
        foreach (var agent in req.Agents)
        {
            if (agent.Preselected)
            {
                _selectedAgentIds.Add(agent.AgentId);
            }
        }
    }

    private List<string> ResolveOrderedSelectedAgentIds()
    {
        var req = Request;
        if (req is null || req.Agents.Count == 0)
        {
            return [.. _selectedAgentIds];
        }

        var ordered = new List<string>(req.Agents.Count);
        foreach (var agent in req.Agents)
        {
            if (_selectedAgentIds.Contains(agent.AgentId))
            {
                ordered.Add(agent.AgentId);
            }
        }

        return ordered;
    }

    protected override bool PropsEqual(Component other) =>
        other is AwFanOutDispatchDialogView o && Equals(o.Request, Request);

    protected override void AdoptProps(Component other)
    {
        var o = (AwFanOutDispatchDialogView)other;
        if (!Equals(Request, o.Request))
        {
            _initialized = false;
            _error = null;
        }

        Request = o.Request;
        OnSubmit = o.OnSubmit;
        OnCancel = o.OnCancel;
    }
}

/// <summary>
/// Worktree convergence dialog (1:1 counterpart of <c>WorktreeConvergenceView</c>).
/// Displays active worktree branches with ahead/behind/dirty badges, target base branch selection,
/// merge strategy (Merge / Squash / Rebase), and cleanup-after-merge option.
/// </summary>
public sealed class AwWorktreeConvergenceDialogView : Component
{
    private static readonly string[] Strategies = ["Merge", "Squash", "Rebase"];

    private string _selectedWorkspaceId = string.Empty;
    private string _targetBranch = "main";
    private string _strategy = "Merge";
    private bool _deleteAfterMerge = true;
    private string? _error;
    private bool _initialized;

    public AwWorktreeConvergenceRequest? Request { get; set; }

    public Action<AwWorktreeConvergenceResult>? OnSubmit { get; set; }

    public Action? OnCancel { get; set; }

    public string SelectedWorkspaceId => _selectedWorkspaceId;

    public string TargetBranch => _targetBranch;

    public string Strategy => _strategy;

    public bool DeleteAfterMerge => _deleteAfterMerge;

    public string? ValidationError => _error;

    protected override void OnMount()
    {
        AwDialogStyles.EnsureRegistered();
        AwWorkflowDialogStyles.EnsureRegistered();
    }

    public void SelectWorkspace(string workspaceId)
    {
        EnsureInitialized();
        _selectedWorkspaceId = workspaceId ?? string.Empty;
        _error = null;
        Invalidate();
    }

    public void SetTargetBranch(string targetBranch)
    {
        EnsureInitialized();
        _targetBranch = targetBranch ?? string.Empty;
        _error = null;
        Invalidate();
    }

    public void SetStrategy(string strategy)
    {
        EnsureInitialized();
        _strategy = NormalizeStrategy(strategy);
        _error = null;
        Invalidate();
    }

    public void SetDeleteAfterMerge(bool deleteAfterMerge)
    {
        EnsureInitialized();
        _deleteAfterMerge = deleteAfterMerge;
        Invalidate();
    }

    public bool TrySubmit()
    {
        EnsureInitialized();
        if (string.IsNullOrWhiteSpace(_selectedWorkspaceId))
        {
            _error = AwWorkflowText.Bi("请选择一个要收敛的工作区分支。", "Select a worktree branch to converge.");
            Invalidate();
            return false;
        }

        var trimmedTarget = _targetBranch.Trim();
        if (string.IsNullOrWhiteSpace(trimmedTarget))
        {
            _error = AwWorkflowText.Bi("请输入目标基准分支名称。", "Enter a target base branch.");
            Invalidate();
            return false;
        }

        _error = null;
        OnSubmit?.Invoke(new AwWorktreeConvergenceResult(
            _selectedWorkspaceId,
            trimmedTarget,
            _strategy,
            _deleteAfterMerge));
        return true;
    }

    public void HandleKeyDown(KeyEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (AwDialogKeyHelper.IsEscape(e))
        {
            e.PreventDefault();
            e.StopPropagation();
            OnCancel?.Invoke();
        }
        else if (AwDialogKeyHelper.IsEnter(e))
        {
            e.PreventDefault();
            e.StopPropagation();
            TrySubmit();
        }
    }

    protected override Node Build()
    {
        EnsureInitialized();
        var req = Request;
        var worktrees = req?.Worktrees ?? [];
        var targetChoices = req?.TargetBranches is { Count: > 0 } branches ? branches : ["main"];

        var listChildren = new NodeList();
        if (worktrees.Count == 0)
        {
            listChildren.Add(new Div
            {
                Class = "octo-wf-empty",
                Children =
                [
                    new Text(AwWorkflowText.Bi(
                        "当前项目暂无可收敛的并行分支工作区。",
                        "No active branch worktrees found in this project.")),
                ],
            });
        }
        else
        {
            foreach (var item in worktrees)
            {
                var capturedId = item.WorkspaceId;
                var isSelected = string.Equals(_selectedWorkspaceId, capturedId, StringComparison.Ordinal);

                var badges = new NodeList();
                if (!string.IsNullOrWhiteSpace(item.AgentName))
                {
                    badges.Add(new Badge { Variant = BadgeVariant.Secondary, Children = [new Text(item.AgentName)] });
                }

                if (item.AheadCount > 0)
                {
                    badges.Add(new Badge
                    {
                        Variant = BadgeVariant.Success,
                        Children = [new Text(string.Create(CultureInfo.InvariantCulture, $"+{item.AheadCount} ahead"))],
                    });
                }

                if (item.BehindCount > 0)
                {
                    badges.Add(new Badge
                    {
                        Variant = BadgeVariant.Accent,
                        Children = [new Text(string.Create(CultureInfo.InvariantCulture, $"-{item.BehindCount} behind"))],
                    });
                }

                if (item.DirtyFileCount > 0)
                {
                    badges.Add(new Badge
                    {
                        Variant = BadgeVariant.Warning,
                        Children = [new Text(AwWorkflowText.Bi($"{item.DirtyFileCount} 未提交", $"{item.DirtyFileCount} dirty"))],
                    });
                }

                if (item.AheadCount == 0 && item.BehindCount == 0 && item.DirtyFileCount == 0)
                {
                    badges.Add(new Badge
                    {
                        Variant = BadgeVariant.Outline,
                        Children = [new Text(AwWorkflowText.Bi("干净", "Clean"))],
                    });
                }

                var rowMain = new NodeList
                {
                    new Div
                    {
                        Class = "octo-wf-meta-row",
                        Children =
                        [
                            new Svg(ArcIcons.GitBranch)
                            {
                                Style = "width:13px;height:13px;color:var(--arc-accent-strong);flex-shrink:0;",
                            },
                            new Text(item.BranchName) { Class = "octo-wf-row-title" },
                        ],
                    },
                    new Div
                    {
                        Class = "octo-wf-meta-row",
                        Children = badges,
                    },
                };

                if (!string.IsNullOrWhiteSpace(item.Summary))
                {
                    rowMain.Add(new Text(item.Summary) { Class = "octo-dialog-hint" });
                }

                var card = new Div
                {
                    Class = isSelected ? "octo-wf-select-card selected" : "octo-wf-select-card",
                    OnClick = _ => SelectWorkspace(capturedId),
                    Children =
                    [
                        new Svg(isSelected ? ArcIcons.CircleCheck : ArcIcons.Circle)
                        {
                            Style = isSelected
                                ? "width:15px;height:15px;color:var(--arc-accent-strong);flex-shrink:0;"
                                : "width:15px;height:15px;color:var(--arc-text-muted);flex-shrink:0;",
                        },
                        new Div
                        {
                            Class = "octo-wf-row-main",
                            Children = rowMain,
                        },
                    ],
                };
                card.Attributes["data-dialog-worktree"] = capturedId;
                card.Attributes["data-selected"] = isSelected ? "true" : "false";
                listChildren.Add(card);
            }
        }

        var targetInput = new UiInput
        {
            Value = _targetBranch,
            Placeholder = "main",
            Class = "octo-dialog-input",
            OnInput = e =>
            {
                _targetBranch = e.Value;
                _error = null;
                Invalidate();
            },
            OnSubmit = _ => TrySubmit(),
            OnKeyDown = HandleKeyDown,
        };
        targetInput.Attributes["data-dialog-input"] = "target-branch";

        var branchPills = new NodeList();
        foreach (var branch in targetChoices)
        {
            var captured = branch;
            var active = string.Equals(_targetBranch.Trim(), captured, StringComparison.Ordinal);
            var pill = new Div
            {
                Class = active ? "octo-wf-chip active" : "octo-wf-chip",
                OnClick = _ => SetTargetBranch(captured),
                Children = [new Text(captured)],
            };
            pill.Attributes["data-dialog-target-branch"] = captured;
            branchPills.Add(pill);
        }

        var strategyButtons = new NodeList();
        foreach (var strat in Strategies)
        {
            var captured = strat;
            var active = string.Equals(_strategy, captured, StringComparison.OrdinalIgnoreCase);
            var btn = new Div
            {
                Class = active ? "octo-dialog-segment-btn active" : "octo-dialog-segment-btn",
                OnClick = _ => SetStrategy(captured),
                Children = [new Text(StrategyLabel(captured))],
            };
            btn.Attributes["data-dialog-strategy"] = captured;
            btn.Attributes["data-selected"] = active ? "true" : "false";
            strategyButtons.Add(btn);
        }

        var cleanupToggle = new Div
        {
            Class = "octo-dialog-toggle",
            OnClick = _ => SetDeleteAfterMerge(!_deleteAfterMerge),
            Children =
            [
                new Svg(_deleteAfterMerge ? ArcIcons.CircleCheck : ArcIcons.Circle)
                {
                    Style = _deleteAfterMerge
                        ? "width:15px;height:15px;color:var(--arc-accent-strong);flex-shrink:0;"
                        : "width:15px;height:15px;color:var(--arc-text-muted);flex-shrink:0;",
                },
                new Text(AwWorkflowText.Bi(
                    "合并完成后清理源工作区和分支",
                    "Delete source worktree and branch after merge"))
                {
                    Class = "octo-wf-toggle-title",
                },
            ],
        };
        cleanupToggle.Attributes["data-dialog-toggle"] = "delete-after-merge";
        cleanupToggle.Attributes["data-checked"] = _deleteAfterMerge ? "true" : "false";

        var contentChildren = new NodeList
        {
            new Div
            {
                Class = "octo-dialog-field",
                Children =
                [
                    new Text(AppLangResources.Get(AppLangResourceKind.WorktreeConvergenceAllWorktrees)) { Class = "octo-dialog-label" },
                    new Div
                    {
                        Class = "octo-wf-scroll-list",
                        Children = listChildren,
                    },
                ],
            },
            new Div
            {
                Class = "octo-dialog-field",
                Children =
                [
                    new Text(AwWorkflowText.Bi("目标基准分支", "Target base branch")) { Class = "octo-dialog-label" },
                    targetInput,
                    new Div
                    {
                        Class = "octo-wf-meta-row",
                        Children = branchPills,
                    },
                ],
            },
            new Div
            {
                Class = "octo-wf-inline-row",
                Children =
                [
                    new Text(AwWorkflowText.Bi("合并策略", "Merge strategy")) { Class = "octo-dialog-label" },
                    new Div
                    {
                        Class = "octo-dialog-segmented",
                        Children = strategyButtons,
                    },
                ],
            },
            cleanupToggle,
        };

        if (!string.IsNullOrWhiteSpace(_error))
        {
            contentChildren.Add(AwDialogUiHelper.BuildErrorBanner(_error));
        }

        var description = string.IsNullOrWhiteSpace(req?.ProjectName)
            ? AppLangResources.Get(AppLangResourceKind.WorktreeConvergenceTip)
            : $"{req.ProjectName} · {AppLangResources.Get(AppLangResourceKind.WorktreeConvergenceTip)}";

        var root = new Div
        {
            Class = "octo-dialog-body",
            TabIndex = 0,
            OnKeyDown = HandleKeyDown,
            Children =
            [
                AwDialogUiHelper.BuildHeader(
                    AwWorkflowText.Bi("工作区收敛合并", "Converge Worktree Branch"),
                    description,
                    OnCancel),
                new Div
                {
                    Class = "octo-dialog-content",
                    Children = contentChildren,
                },
                AwDialogUiHelper.BuildFooter(
                    AppLangResources.Get(AppLangResourceKind.Cancel),
                    AwWorkflowText.Bi("执行收敛合并", "Converge & Merge"),
                    ButtonVariant.Primary,
                    confirmDisabled: worktrees.Count == 0,
                    OnCancel,
                    () => TrySubmit()),
            ],
        };
        root.Attributes["data-slot"] = "worktree-convergence-dialog-body";
        return root;
    }

    private void EnsureInitialized()
    {
        if (_initialized)
        {
            return;
        }

        _initialized = true;
        var req = Request;
        if (req is null)
        {
            return;
        }

        _selectedWorkspaceId = req.Worktrees.Count > 0 ? req.Worktrees[0].WorkspaceId : string.Empty;
        _targetBranch = string.IsNullOrWhiteSpace(req.DefaultTargetBranch)
            ? (req.TargetBranches is { Count: > 0 } ? req.TargetBranches[0] : "main")
            : req.DefaultTargetBranch;
        _strategy = NormalizeStrategy(req.DefaultStrategy);
        _deleteAfterMerge = req.DefaultDeleteAfterMerge;
    }

    private static string NormalizeStrategy(string? value)
    {
        if (string.Equals(value, "Squash", StringComparison.OrdinalIgnoreCase))
        {
            return "Squash";
        }

        if (string.Equals(value, "Rebase", StringComparison.OrdinalIgnoreCase))
        {
            return "Rebase";
        }

        return "Merge";
    }

    private static string StrategyLabel(string strategy) => strategy switch
    {
        "Squash" => AwWorkflowText.Bi("压缩合并 (Squash)", "Squash"),
        "Rebase" => AwWorkflowText.Bi("变基合并 (Rebase)", "Rebase"),
        _ => AwWorkflowText.Bi("标准合并 (Merge)", "Merge"),
    };

    protected override bool PropsEqual(Component other) =>
        other is AwWorktreeConvergenceDialogView o && Equals(o.Request, Request);

    protected override void AdoptProps(Component other)
    {
        var o = (AwWorktreeConvergenceDialogView)other;
        if (!Equals(Request, o.Request))
        {
            _initialized = false;
            _error = null;
        }

        Request = o.Request;
        OnSubmit = o.OnSubmit;
        OnCancel = o.OnCancel;
    }
}

/// <summary>
/// Create Pull Request modal dialog (1:1 counterpart of <c>CreatePullRequestView</c>).
/// Supports PR title, head &amp; base branch fields, Markdown body, Draft PR switch, and loading/submitting state.
/// </summary>
public sealed class AwCreatePullRequestDialogView : Component
{
    private string _title = string.Empty;
    private string _body = string.Empty;
    private string _baseBranch = "main";
    private string _headBranch = string.Empty;
    private bool _isDraft;
    private bool _localSubmitting;
    private string? _error;
    private bool _initialized;

    public AwCreatePullRequestRequest? Request { get; set; }

    public bool IsSubmitting { get; set; }

    public Action<AwCreatePullRequestResult>? OnSubmit { get; set; }

    public Func<AwCreatePullRequestResult, CancellationToken, Task>? OnSubmitAsync { get; set; }

    public Action? OnCancel { get; set; }

    public string CurrentTitle => _title;

    public string CurrentBody => _body;

    public string CurrentBaseBranch => _baseBranch;

    public string CurrentHeadBranch => _headBranch;

    public bool IsDraft => _isDraft;

    public bool IsBusy => IsSubmitting || _localSubmitting;

    public string? ValidationError => _error;

    protected override void OnMount()
    {
        AwDialogStyles.EnsureRegistered();
        AwWorkflowDialogStyles.EnsureRegistered();
    }

    public void SetTitle(string title)
    {
        EnsureInitialized();
        _title = title ?? string.Empty;
        _error = null;
        Invalidate();
    }

    public void SetBody(string body)
    {
        EnsureInitialized();
        _body = body ?? string.Empty;
        Invalidate();
    }

    public void SetBaseBranch(string baseBranch)
    {
        EnsureInitialized();
        _baseBranch = baseBranch ?? string.Empty;
        _error = null;
        Invalidate();
    }

    public void SetHeadBranch(string headBranch)
    {
        EnsureInitialized();
        _headBranch = headBranch ?? string.Empty;
        _error = null;
        Invalidate();
    }

    public void SetDraft(bool isDraft)
    {
        EnsureInitialized();
        _isDraft = isDraft;
        Invalidate();
    }

    public void SetSubmitting(bool submitting)
    {
        _localSubmitting = submitting;
        Invalidate();
    }

    public bool TrySubmit()
    {
        if (!TryBuildResult(out var result))
        {
            return false;
        }

        if (OnSubmitAsync is not null)
        {
            _ = ExecuteAsyncSubmit(result);
            return true;
        }

        OnSubmit?.Invoke(result);
        return true;
    }

    public async Task<bool> TrySubmitAsync(CancellationToken ct = default)
    {
        if (!TryBuildResult(out var result))
        {
            return false;
        }

        if (OnSubmitAsync is null)
        {
            OnSubmit?.Invoke(result);
            return true;
        }

        return await ExecuteAsyncSubmit(result, ct).ConfigureAwait(false);
    }

    public void HandleKeyDown(KeyEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (AwDialogKeyHelper.IsEscape(e))
        {
            e.PreventDefault();
            e.StopPropagation();
            if (!IsBusy)
            {
                OnCancel?.Invoke();
            }
        }
        else if (AwDialogKeyHelper.IsEnter(e)
            && (e.Modifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != KeyModifiers.None)
        {
            e.PreventDefault();
            e.StopPropagation();
            TrySubmit();
        }
    }

    protected override Node Build()
    {
        EnsureInitialized();
        var busy = IsBusy;
        var baseChoices = Request?.BaseBranches;

        var titleInput = new UiInput
        {
            Value = _title,
            Placeholder = AwWorkflowText.Bi("简要描述此变更…", "Short summary of your changes…"),
            Class = "octo-dialog-input",
            Disabled = busy,
            OnInput = e =>
            {
                _title = e.Value;
                _error = null;
                Invalidate();
            },
            OnSubmit = _ => TrySubmit(),
            OnKeyDown = HandleKeyDown,
        };
        titleInput.Attributes["data-dialog-input"] = "pr-title";

        var headInput = new UiInput
        {
            Value = _headBranch,
            Placeholder = "feat/my-branch",
            Class = "octo-dialog-input",
            Disabled = busy,
            OnInput = e =>
            {
                _headBranch = e.Value;
                _error = null;
                Invalidate();
            },
            OnSubmit = _ => TrySubmit(),
            OnKeyDown = HandleKeyDown,
        };
        headInput.Attributes["data-dialog-input"] = "pr-head-branch";

        var baseInput = new UiInput
        {
            Value = _baseBranch,
            Placeholder = "main",
            Class = "octo-dialog-input",
            Disabled = busy,
            OnInput = e =>
            {
                _baseBranch = e.Value;
                _error = null;
                Invalidate();
            },
            OnSubmit = _ => TrySubmit(),
            OnKeyDown = HandleKeyDown,
        };
        baseInput.Attributes["data-dialog-input"] = "pr-base-branch";

        var bodyArea = new Textarea
        {
            Value = _body,
            Placeholder = AwWorkflowText.Bi("## 变更说明\n- …", "## Summary\n- …"),
            Rows = 5,
            Disabled = busy,
            ValueChanged = v =>
            {
                _body = v;
                Invalidate();
            },
            Rest = new AttributeDictionary { ["data-dialog-input"] = "pr-body" },
        };

        var draftSwitch = new Switch
        {
            Checked = _isDraft,
            Disabled = busy,
            Label = AwWorkflowText.Bi("创建为草稿 PR (Draft)", "Create as Draft PR"),
            CheckedChanged = v => SetDraft(v),
            Rest = new AttributeDictionary { ["data-dialog-toggle"] = "pr-draft" },
        };

        var baseBranchFieldChildren = new NodeList
        {
            new Text(AwWorkflowText.Bi("目标 Base 分支", "Base branch")) { Class = "octo-dialog-label" },
            baseInput,
        };
        if (baseChoices is { Count: > 1 })
        {
            var pills = new NodeList();
            foreach (var branch in baseChoices)
            {
                var captured = branch;
                var active = string.Equals(_baseBranch.Trim(), captured, StringComparison.Ordinal);
                pills.Add(new Div
                {
                    Class = active ? "octo-wf-chip active" : "octo-wf-chip",
                    OnClick = _ =>
                    {
                        if (!busy)
                        {
                            SetBaseBranch(captured);
                        }
                    },
                    Children = [new Text(captured)],
                });
            }

            baseBranchFieldChildren.Add(new Div { Class = "octo-wf-meta-row", Children = pills });
        }

        var branchFlow = new Div
        {
            Class = "octo-wf-branch-flow",
            Children =
            [
                new Svg(ArcIcons.GitBranch) { Style = "width:13px;height:13px;color:var(--arc-accent-strong);flex-shrink:0;" },
                new Text(string.IsNullOrWhiteSpace(_headBranch) ? "<head>" : _headBranch.Trim()) { Class = "octo-wf-mono-badge" },
                new Svg(ArcIcons.ArrowRight) { Style = "width:13px;height:13px;color:var(--arc-text-muted);flex-shrink:0;" },
                new Text(string.IsNullOrWhiteSpace(_baseBranch) ? "<base>" : _baseBranch.Trim()) { Class = "octo-wf-mono-badge" },
            ],
        };

        var contentChildren = new NodeList
        {
            branchFlow,
            new Div
            {
                Class = "octo-dialog-field",
                Children =
                [
                    new Text(AwWorkflowText.Bi("PR 标题", "Pull Request Title")) { Class = "octo-dialog-label" },
                    titleInput,
                ],
            },
            new Div
            {
                Style = "display:flex;flex-direction:row;gap:10px;width:100%;",
                Children =
                [
                    new Div
                    {
                        Class = "octo-dialog-field",
                        Style = "flex:1;min-width:0;",
                        Children =
                        [
                            new Text(AwWorkflowText.Bi("源 Head 分支", "Head branch")) { Class = "octo-dialog-label" },
                            headInput,
                        ],
                    },
                    new Div
                    {
                        Class = "octo-dialog-field",
                        Style = "flex:1;min-width:0;",
                        Children = baseBranchFieldChildren,
                    },
                ],
            },
            new Div
            {
                Class = "octo-dialog-field",
                Children =
                [
                    new Text(AwWorkflowText.Bi("描述 (支持 Markdown)", "Description (Markdown)")) { Class = "octo-dialog-label" },
                    bodyArea,
                ],
            },
            new Div
            {
                Class = "octo-dialog-toggle",
                Children = [draftSwitch],
            },
        };

        if (!string.IsNullOrWhiteSpace(_error))
        {
            contentChildren.Add(AwDialogUiHelper.BuildErrorBanner(_error));
        }

        var cancelBtn = new ArcButton
        {
            Variant = ButtonVariant.Secondary,
            Size = ControlSize.Small,
            Disabled = busy,
            OnClick = _ => OnCancel?.Invoke(),
            Rest = new AttributeDictionary { ["data-dialog-action"] = "cancel" },
            Children = [new Text(AppLangResources.Get(AppLangResourceKind.Cancel))],
        };

        var submitBtn = new ArcButton
        {
            Variant = ButtonVariant.Primary,
            Size = ControlSize.Small,
            IsLoading = busy,
            Disabled = busy,
            OnClick = _ => TrySubmit(),
            Rest = new AttributeDictionary { ["data-dialog-action"] = "confirm" },
            Children =
            [
                new Text(busy
                    ? AwWorkflowText.Bi("正在创建…", "Creating…")
                    : AwWorkflowText.Bi("创建 PR", "Create Pull Request")),
            ],
        };

        var root = new Div
        {
            Class = "octo-dialog-body",
            TabIndex = 0,
            OnKeyDown = HandleKeyDown,
            Children =
            [
                AwDialogUiHelper.BuildHeader(
                    AwWorkflowText.Bi("创建 Pull Request", "Create Pull Request"),
                    AwWorkflowText.Bi("将当前分支的更改推送并提交为 Pull Request。", "Open a Pull Request from your branch into the target base branch."),
                    busy ? null : OnCancel),
                new Div
                {
                    Class = "octo-dialog-content",
                    Children = contentChildren,
                },
                new Div
                {
                    Class = "octo-dialog-footer",
                    Children = [cancelBtn, submitBtn],
                },
            ],
        };
        root.Attributes["data-slot"] = "create-pr-dialog-body";
        root.Attributes["data-submitting"] = busy ? "true" : "false";
        return root;
    }

    private bool TryBuildResult(out AwCreatePullRequestResult result)
    {
        EnsureInitialized();
        result = default!;
        if (IsBusy)
        {
            return false;
        }

        var title = _title.Trim();
        if (string.IsNullOrWhiteSpace(title))
        {
            _error = AwWorkflowText.Bi("请输入 Pull Request 标题。", "Enter a Pull Request title.");
            Invalidate();
            return false;
        }

        var head = _headBranch.Trim();
        var target = _baseBranch.Trim();
        if (string.IsNullOrWhiteSpace(head) || string.IsNullOrWhiteSpace(target))
        {
            _error = AwWorkflowText.Bi("请同时填写源分支与目标分支。", "Both head branch and base branch are required.");
            Invalidate();
            return false;
        }

        if (string.Equals(head, target, StringComparison.Ordinal))
        {
            _error = AwWorkflowText.Bi("源分支与目标分支不能相同。", "Head branch and base branch must be different.");
            Invalidate();
            return false;
        }

        _error = null;
        result = new AwCreatePullRequestResult(title, _body.Trim(), target, head, _isDraft);
        return true;
    }

    private async Task<bool> ExecuteAsyncSubmit(AwCreatePullRequestResult result, CancellationToken ct = default)
    {
        _localSubmitting = true;
        _error = null;
        AwWorkflowUiThread.Post(Invalidate);
        try
        {
            await OnSubmitAsync!(result, ct).ConfigureAwait(false);
            OnSubmit?.Invoke(result);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            _error = ex.Message;
            return false;
        }
        finally
        {
            _localSubmitting = false;
            AwWorkflowUiThread.Post(Invalidate);
        }
    }

    private void EnsureInitialized()
    {
        if (_initialized)
        {
            return;
        }

        _initialized = true;
        var req = Request;
        if (req is null)
        {
            return;
        }

        _headBranch = req.HeadBranch;
        _baseBranch = string.IsNullOrWhiteSpace(req.BaseBranch) ? "main" : req.BaseBranch;
        _title = req.InitialTitle;
        _body = req.InitialBody;
        _isDraft = req.InitialIsDraft;
    }

    protected override bool PropsEqual(Component other) =>
        other is AwCreatePullRequestDialogView o
        && Equals(o.Request, Request)
        && o.IsSubmitting == IsSubmitting;

    protected override void AdoptProps(Component other)
    {
        var o = (AwCreatePullRequestDialogView)other;
        if (!Equals(Request, o.Request))
        {
            _initialized = false;
            _error = null;
        }

        Request = o.Request;
        IsSubmitting = o.IsSubmitting;
        OnSubmit = o.OnSubmit;
        OnSubmitAsync = o.OnSubmitAsync;
        OnCancel = o.OnCancel;
    }
}

/// <summary>
/// Relocate Project folder dialog (1:1 counterpart of <c>RelocateProjectView</c>).
/// Displays read-only current folder, new folder input with native folder picker browse callback,
/// and live validation for absolute path, non-file target, and duplicate project folders.
/// </summary>
public sealed class AwRelocateProjectDialogView : Component
{
    private string _newFolderPath = string.Empty;
    private string? _error;
    private bool _isBrowsing;
    private bool _hasEdited;
    private bool _initialized;

    public AwRelocateProjectRequest? Request { get; set; }

    public Func<Task<string?>>? OnBrowseFolder { get; set; }

    public IAppStoragePicker? StoragePicker { get; set; }

    public Action<AwRelocateProjectResult>? OnSubmit { get; set; }

    public Action? OnCancel { get; set; }

    public string CurrentNewFolderPath => _newFolderPath;

    public bool IsBrowsingFolder => _isBrowsing;

    public string? ValidationError => _error;

    protected override void OnMount()
    {
        AwDialogStyles.EnsureRegistered();
        AwWorkflowDialogStyles.EnsureRegistered();
    }

    public void SetNewFolderPath(string path)
    {
        EnsureInitialized();
        _newFolderPath = path ?? string.Empty;
        _hasEdited = true;
        _error = ValidatePath(_newFolderPath);
        Invalidate();
    }

    public async Task<string?> BrowseFolderAsync(CancellationToken ct = default)
    {
        EnsureInitialized();
        if (_isBrowsing)
        {
            return null;
        }

        _isBrowsing = true;
        AwWorkflowUiThread.Post(Invalidate);
        try
        {
            string? selected;
            if (OnBrowseFolder is not null)
            {
                selected = await OnBrowseFolder().ConfigureAwait(false);
            }
            else
            {
                selected = await AwDialogCoordinator.ResolveFolderPickerAsync(
                    explicitCallback: null,
                    StoragePicker,
                    title: AppLangResources.Get(AppLangResourceKind.RelocateProjectNewFolder),
                    startDirectory: string.IsNullOrWhiteSpace(_newFolderPath) ? Request?.CurrentFolderPath : ExpandHomePath(_newFolderPath.Trim()),
                    ct: ct).ConfigureAwait(false);
            }

            if (!string.IsNullOrWhiteSpace(selected))
            {
                _newFolderPath = selected.Trim();
                _hasEdited = true;
                _error = ValidatePath(_newFolderPath);
            }

            return selected;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _error = ex.Message;
            return null;
        }
        finally
        {
            _isBrowsing = false;
            AwWorkflowUiThread.Post(Invalidate);
        }
    }

    public string? ValidatePath(string rawPath)
    {
        var trimmed = (rawPath ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return AppLangResources.Get(AppLangResourceKind.RelocateProjectErrorInvalidPath);
        }

        var expanded = ExpandHomePath(trimmed);
        if (!Path.IsPathFullyQualified(expanded))
        {
            return AppLangResources.Get(AppLangResourceKind.RelocateProjectErrorInvalidPath);
        }

        string normalized;
        try
        {
            normalized = NormalizePath(expanded);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return AppLangResources.Get(AppLangResourceKind.RelocateProjectErrorInvalidPath);
        }

        if (File.Exists(normalized))
        {
            return AppLangResources.Get(AppLangResourceKind.RelocateProjectErrorNotDirectory);
        }

        var req = Request;
        if (req is not null)
        {
            var comparison = GetPathComparison();
            if (!string.IsNullOrWhiteSpace(req.CurrentFolderPath)
                && TryNormalizePath(ExpandHomePath(req.CurrentFolderPath), out var currentNorm)
                && string.Equals(normalized, currentNorm, comparison))
            {
                return AppLangResources.Format(AppLangResourceKind.RelocateProjectErrorDuplicate, (object)req.ProjectName);
            }

            if (req.ExistingProjectFolders is not null)
            {
                foreach (var entry in req.ExistingProjectFolders)
                {
                    if (TryNormalizePath(ExpandHomePath(entry.Key), out var existingNorm)
                        && string.Equals(normalized, existingNorm, comparison))
                    {
                        return AppLangResources.Format(AppLangResourceKind.RelocateProjectErrorDuplicate, (object)entry.Value);
                    }
                }
            }
        }

        return null;
    }

    public bool TrySubmit()
    {
        EnsureInitialized();
        var req = Request;
        if (req is null || _isBrowsing)
        {
            return false;
        }

        _hasEdited = true;
        _error = ValidatePath(_newFolderPath);
        if (!string.IsNullOrWhiteSpace(_error))
        {
            Invalidate();
            return false;
        }

        var resolved = NormalizePath(ExpandHomePath(_newFolderPath.Trim()));
        OnSubmit?.Invoke(new AwRelocateProjectResult(req.ProjectId, resolved));
        return true;
    }

    public void HandleKeyDown(KeyEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (AwDialogKeyHelper.IsEscape(e))
        {
            e.PreventDefault();
            e.StopPropagation();
            OnCancel?.Invoke();
        }
        else if (AwDialogKeyHelper.IsEnter(e))
        {
            e.PreventDefault();
            e.StopPropagation();
            TrySubmit();
        }
    }

    protected override Node Build()
    {
        EnsureInitialized();
        var req = Request;
        if (req is null)
        {
            return new Fragment([]);
        }

        var currentBox = new Div
        {
            Class = "octo-dialog-preview",
            Children =
            [
                new Text(req.CurrentFolderPath)
                {
                    Class = "octo-wf-mono-path",
                },
            ],
        };
        currentBox.Attributes["data-slot"] = "relocate-current-folder";

        var newPathInput = new UiInput
        {
            Value = _newFolderPath,
            Placeholder = AppLangResources.Get(AppLangResourceKind.NewProjectFolderPlaceholder),
            Class = "octo-dialog-input",
            Style = "flex:1;min-width:0;",
            OnInput = e => SetNewFolderPath(e.Value),
            OnSubmit = _ => TrySubmit(),
            OnKeyDown = HandleKeyDown,
        };
        newPathInput.Attributes["data-dialog-input"] = "relocate-new-folder";

        var browseBtn = new ArcButton
        {
            Variant = ButtonVariant.Secondary,
            Size = ControlSize.Small,
            IsLoading = _isBrowsing,
            Disabled = _isBrowsing,
            OnClick = e => _ = BrowseFolderAsync(),
            Rest = new AttributeDictionary { ["data-dialog-action"] = "browse-folder" },
            Children =
            [
                new Svg(ArcIcons.FolderOpen) { Style = "width:14px;height:14px;" },
                new Text(AppLangResources.Get(AppLangResourceKind.NewProjectBrowse)),
            ],
        };

        var contentChildren = new NodeList
        {
            new Div
            {
                Class = "octo-dialog-field",
                Children =
                [
                    new Text(AppLangResources.Get(AppLangResourceKind.RelocateProjectCurrentFolder)) { Class = "octo-dialog-label" },
                    currentBox,
                ],
            },
            new Div
            {
                Class = "octo-dialog-field",
                Children =
                [
                    new Text(AppLangResources.Get(AppLangResourceKind.RelocateProjectNewFolder)) { Class = "octo-dialog-label" },
                    new Div
                    {
                        Class = "octo-dialog-input-row",
                        Children = [newPathInput, browseBtn],
                    },
                ],
            },
        };

        if (!string.IsNullOrWhiteSpace(_error))
        {
            contentChildren.Add(AwDialogUiHelper.BuildErrorBanner(_error));
        }

        var confirmDisabled = _isBrowsing || (_hasEdited && !string.IsNullOrWhiteSpace(_error));

        var root = new Div
        {
            Class = "octo-dialog-body",
            TabIndex = 0,
            OnKeyDown = HandleKeyDown,
            Children =
            [
                AwDialogUiHelper.BuildHeader(
                    AppLangResources.Format(AppLangResourceKind.RelocateProjectTitle, (object)req.ProjectName),
                    AppLangResources.Get(AppLangResourceKind.RelocateProjectDescription),
                    OnCancel),
                new Div
                {
                    Class = "octo-dialog-content",
                    Children = contentChildren,
                },
                AwDialogUiHelper.BuildFooter(
                    AppLangResources.Get(AppLangResourceKind.Cancel),
                    AppLangResources.Get(AppLangResourceKind.RelocateProjectConfirm),
                    ButtonVariant.Primary,
                    confirmDisabled: confirmDisabled,
                    OnCancel,
                    () => TrySubmit()),
            ],
        };
        root.Attributes["data-slot"] = "relocate-project-dialog-body";
        return root;
    }

    private void EnsureInitialized()
    {
        if (_initialized)
        {
            return;
        }

        _initialized = true;
        var req = Request;
        if (req is null)
        {
            return;
        }

        _newFolderPath = req.InitialNewFolderPath ?? string.Empty;
        _hasEdited = !string.IsNullOrWhiteSpace(_newFolderPath);
        _error = _hasEdited ? ValidatePath(_newFolderPath) : null;
    }

    private static string ExpandHomePath(string path)
    {
        if (path == "~")
        {
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        if (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(home, path[2..]);
        }

        return path;
    }

    private static string NormalizePath(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool TryNormalizePath(string path, out string normalized)
    {
        try
        {
            normalized = NormalizePath(path);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            normalized = string.Empty;
            return false;
        }
    }

    private static StringComparison GetPathComparison() =>
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    protected override bool PropsEqual(Component other) =>
        other is AwRelocateProjectDialogView o
        && Equals(o.Request, Request)
        && ReferenceEquals(o.OnBrowseFolder, OnBrowseFolder)
        && ReferenceEquals(o.StoragePicker, StoragePicker);

    protected override void AdoptProps(Component other)
    {
        var o = (AwRelocateProjectDialogView)other;
        if (!Equals(Request, o.Request))
        {
            _initialized = false;
            _error = null;
            _hasEdited = false;
        }

        Request = o.Request;
        OnBrowseFolder = o.OnBrowseFolder;
        StoragePicker = o.StoragePicker;
        OnSubmit = o.OnSubmit;
        OnCancel = o.OnCancel;
    }
}

/// <summary>
/// Project sandbox isolation configuration dialog (1:1 counterpart of <c>ProjectSandboxView</c>).
/// Configures sandbox enable switch, backend/template (Docker / OpenSandbox / Local), image,
/// network policy (Allow / Deny / Internal), and read-only workspace mount toggle.
/// </summary>
public sealed class AwProjectSandboxDialogView : Component
{
    private static readonly string[] Backends = ["Docker", "OpenSandbox", "Local"];
    private static readonly string[] NetworkPolicies = ["Allow", "Deny", "Internal"];

    private bool _enabled;
    private string _backend = "Docker";
    private string _image = string.Empty;
    private string _networkPolicy = "Allow";
    private bool _readOnlyMount;
    private bool _initialized;

    public AwProjectSandboxRequest? Request { get; set; }

    public Action<AwProjectSandboxResult>? OnSubmit { get; set; }

    public Action? OnCancel { get; set; }

    public bool Enabled => _enabled;

    public string Backend => _backend;

    public string Image => _image;

    public string NetworkPolicy => _networkPolicy;

    public bool ReadOnlyMount => _readOnlyMount;

    protected override void OnMount()
    {
        AwDialogStyles.EnsureRegistered();
        AwWorkflowDialogStyles.EnsureRegistered();
    }

    public void SetEnabled(bool enabled)
    {
        EnsureInitialized();
        _enabled = enabled;
        Invalidate();
    }

    public void SetBackend(string backend)
    {
        EnsureInitialized();
        _backend = NormalizeBackend(backend);
        Invalidate();
    }

    public void SetImage(string image)
    {
        EnsureInitialized();
        _image = image ?? string.Empty;
        Invalidate();
    }

    public void SetNetworkPolicy(string policy)
    {
        EnsureInitialized();
        _networkPolicy = NormalizeNetworkPolicy(policy);
        Invalidate();
    }

    public void SetReadOnlyMount(bool readOnlyMount)
    {
        EnsureInitialized();
        _readOnlyMount = readOnlyMount;
        Invalidate();
    }

    public bool TrySubmit()
    {
        EnsureInitialized();
        var req = Request;
        if (req is null)
        {
            return false;
        }

        OnSubmit?.Invoke(new AwProjectSandboxResult(
            req.ProjectId,
            _enabled,
            _backend,
            _image.Trim(),
            _networkPolicy,
            _readOnlyMount));
        return true;
    }

    public void HandleKeyDown(KeyEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (AwDialogKeyHelper.IsEscape(e))
        {
            e.PreventDefault();
            e.StopPropagation();
            OnCancel?.Invoke();
        }
        else if (AwDialogKeyHelper.IsEnter(e))
        {
            e.PreventDefault();
            e.StopPropagation();
            TrySubmit();
        }
    }

    protected override Node Build()
    {
        EnsureInitialized();
        var req = Request;
        if (req is null)
        {
            return new Fragment([]);
        }

        var enableSwitch = new Switch
        {
            Checked = _enabled,
            Label = AwWorkflowText.Bi("在该项目启用沙盒隔离执行", "Enable sandbox isolation for this project"),
            CheckedChanged = SetEnabled,
            Rest = new AttributeDictionary { ["data-dialog-toggle"] = "sandbox-enabled" },
        };

        var contentChildren = new NodeList
        {
            new Div
            {
                Class = "octo-dialog-toggle",
                Children = [enableSwitch],
            },
        };

        if (_enabled)
        {
            var backendPills = new NodeList();
            foreach (var backend in Backends)
            {
                var captured = backend;
                var active = string.Equals(_backend, captured, StringComparison.OrdinalIgnoreCase);
                var pill = new Div
                {
                    Class = active ? "octo-dialog-segment-btn active" : "octo-dialog-segment-btn",
                    OnClick = _ => SetBackend(captured),
                    Children = [new Text(BackendLabel(captured))],
                };
                pill.Attributes["data-dialog-backend"] = captured;
                pill.Attributes["data-selected"] = active ? "true" : "false";
                backendPills.Add(pill);
            }

            var imageInput = new UiInput
            {
                Value = _image,
                Placeholder = _backend == "OpenSandbox" ? "python-dev / node:22-bookworm" : "node:22-bookworm",
                Class = "octo-dialog-input",
                OnInput = e =>
                {
                    _image = e.Value;
                    Invalidate();
                },
                OnSubmit = _ => TrySubmit(),
                OnKeyDown = HandleKeyDown,
            };
            imageInput.Attributes["data-dialog-input"] = "sandbox-image";

            var networkPills = new NodeList();
            foreach (var policy in NetworkPolicies)
            {
                var captured = policy;
                var active = string.Equals(_networkPolicy, captured, StringComparison.OrdinalIgnoreCase);
                var pill = new Div
                {
                    Class = active ? "octo-dialog-segment-btn active" : "octo-dialog-segment-btn",
                    OnClick = _ => SetNetworkPolicy(captured),
                    Children = [new Text(NetworkPolicyLabel(captured))],
                };
                pill.Attributes["data-dialog-network"] = captured;
                pill.Attributes["data-selected"] = active ? "true" : "false";
                networkPills.Add(pill);
            }

            var readOnlySwitch = new Switch
            {
                Checked = _readOnlyMount,
                Label = AwWorkflowText.Bi("只读挂载工作区目录", "Mount workspace read-only"),
                CheckedChanged = SetReadOnlyMount,
                Rest = new AttributeDictionary { ["data-dialog-toggle"] = "sandbox-readonly" },
            };

            contentChildren.Add(new Div
            {
                Class = "octo-wf-inline-row",
                Children =
                [
                    new Text(AwWorkflowText.Bi("沙盒后端 / 模板", "Sandbox backend")) { Class = "octo-dialog-label" },
                    new Div { Class = "octo-dialog-segmented", Children = backendPills },
                ],
            });
            contentChildren.Add(new Div
            {
                Class = "octo-dialog-field",
                Children =
                [
                    new Text(AwWorkflowText.Bi("镜像或模板名称", "Image or template")) { Class = "octo-dialog-label" },
                    imageInput,
                    new Text(AwWorkflowText.Bi("留空将使用所选后端的默认镜像。", "Leave blank to use the default image for the selected backend."))
                    {
                        Class = "octo-dialog-hint",
                    },
                ],
            });
            contentChildren.Add(new Div
            {
                Class = "octo-wf-inline-row",
                Children =
                [
                    new Text(AwWorkflowText.Bi("网络策略", "Network policy")) { Class = "octo-dialog-label" },
                    new Div { Class = "octo-dialog-segmented", Children = networkPills },
                ],
            });
            contentChildren.Add(new Div
            {
                Class = "octo-dialog-toggle",
                Children = [readOnlySwitch],
            });
        }
        else
        {
            contentChildren.Add(new Div
            {
                Class = "octo-dialog-preview",
                Children =
                [
                    new Text(AwWorkflowText.Bi(
                        "开启后可为此项目配置独立容器镜像、网络访问策略及只读工作区挂载。",
                        "Enable sandbox isolation to configure container image, network policy, and read-only workspace mounting."))
                    {
                        Class = "octo-dialog-hint",
                    },
                ],
            });
        }

        var root = new Div
        {
            Class = "octo-dialog-body",
            TabIndex = 0,
            OnKeyDown = HandleKeyDown,
            Children =
            [
                AwDialogUiHelper.BuildHeader(
                    AppLangResources.Get(AppLangResourceKind.SettingsNavSandboxes),
                    req.ProjectName,
                    OnCancel),
                new Div
                {
                    Class = "octo-dialog-content",
                    Children = contentChildren,
                },
                AwDialogUiHelper.BuildFooter(
                    AppLangResources.Get(AppLangResourceKind.Cancel),
                    AppLangResources.Get(AppLangResourceKind.Save),
                    ButtonVariant.Primary,
                    confirmDisabled: false,
                    OnCancel,
                    () => TrySubmit()),
            ],
        };
        root.Attributes["data-slot"] = "project-sandbox-dialog-body";
        root.Attributes["data-sandbox-enabled"] = _enabled ? "true" : "false";
        return root;
    }

    private void EnsureInitialized()
    {
        if (_initialized)
        {
            return;
        }

        _initialized = true;
        var req = Request;
        if (req is null)
        {
            return;
        }

        _enabled = req.Enabled;
        _backend = NormalizeBackend(req.Backend);
        _image = req.Image;
        _networkPolicy = NormalizeNetworkPolicy(req.NetworkPolicy);
        _readOnlyMount = req.ReadOnlyMount;
    }

    private static string NormalizeBackend(string? value)
    {
        if (string.Equals(value, "OpenSandbox", StringComparison.OrdinalIgnoreCase))
        {
            return "OpenSandbox";
        }

        if (string.Equals(value, "Local", StringComparison.OrdinalIgnoreCase))
        {
            return "Local";
        }

        return "Docker";
    }

    private static string NormalizeNetworkPolicy(string? value)
    {
        if (string.Equals(value, "Deny", StringComparison.OrdinalIgnoreCase))
        {
            return "Deny";
        }

        if (string.Equals(value, "Internal", StringComparison.OrdinalIgnoreCase))
        {
            return "Internal";
        }

        return "Allow";
    }

    private static string BackendLabel(string backend) => backend switch
    {
        "OpenSandbox" => AppLangResources.Get(AppLangResourceKind.SandboxProviderOpenSandbox),
        "Local" => AwWorkflowText.Bi("本地容器", "Local"),
        _ => "Docker",
    };

    private static string NetworkPolicyLabel(string policy) => policy switch
    {
        "Deny" => AppLangResources.Get(AppLangResourceKind.SandboxNetworkDeny),
        "Internal" => AwWorkflowText.Bi("仅内部 (Internal)", "Internal"),
        _ => AppLangResources.Get(AppLangResourceKind.SandboxNetworkAllow),
    };

    protected override bool PropsEqual(Component other) =>
        other is AwProjectSandboxDialogView o && Equals(o.Request, Request);

    protected override void AdoptProps(Component other)
    {
        var o = (AwProjectSandboxDialogView)other;
        if (!Equals(Request, o.Request))
        {
            _initialized = false;
        }

        Request = o.Request;
        OnSubmit = o.OnSubmit;
        OnCancel = o.OnCancel;
    }
}

/// <summary>
/// SSH port forwarding tunnel form dialog (1:1 counterpart of <c>TunnelFormView</c>).
/// Supports creating and editing tunnels with numeric port range validation (<c>1..65535</c>).
/// </summary>
public sealed class AwTunnelFormDialogView : Component
{
    private string _name = string.Empty;
    private string _localPort = string.Empty;
    private string _remoteHost = "127.0.0.1";
    private string _remotePort = string.Empty;
    private bool _autoStart;
    private string? _error;
    private bool _initialized;

    public AwTunnelFormRequest? Request { get; set; }

    public Action<AwTunnelFormResult>? OnSubmit { get; set; }

    public Action? OnCancel { get; set; }

    public string CurrentName => _name;

    public string CurrentLocalPort => _localPort;

    public string CurrentRemoteHost => _remoteHost;

    public string CurrentRemotePort => _remotePort;

    public bool AutoStart => _autoStart;

    public string? ValidationError => _error;

    protected override void OnMount()
    {
        AwDialogStyles.EnsureRegistered();
        AwWorkflowDialogStyles.EnsureRegistered();
    }

    public void SetFields(
        string name,
        string localPort,
        string remoteHost = "127.0.0.1",
        string remotePort = "",
        bool autoStart = false)
    {
        _name = name ?? string.Empty;
        _localPort = localPort ?? string.Empty;
        _remoteHost = remoteHost ?? string.Empty;
        _remotePort = remotePort ?? string.Empty;
        _autoStart = autoStart;
        _error = null;
        _initialized = true;
        Invalidate();
    }

    public void SetName(string name)
    {
        EnsureInitialized();
        _name = name ?? string.Empty;
        Invalidate();
    }

    public void SetLocalPort(string localPort)
    {
        EnsureInitialized();
        _localPort = localPort ?? string.Empty;
        _error = null;
        Invalidate();
    }

    public void SetRemoteHost(string remoteHost)
    {
        EnsureInitialized();
        _remoteHost = remoteHost ?? string.Empty;
        _error = null;
        Invalidate();
    }

    public void SetRemotePort(string remotePort)
    {
        EnsureInitialized();
        _remotePort = remotePort ?? string.Empty;
        _error = null;
        Invalidate();
    }

    public void SetAutoStart(bool autoStart)
    {
        EnsureInitialized();
        _autoStart = autoStart;
        Invalidate();
    }

    public bool TrySubmit()
    {
        EnsureInitialized();
        if (!TryParsePort(_localPort, out var parsedLocalPort))
        {
            _error = AppLangResources.Get(AppLangResourceKind.SettingsSshProblemPort);
            Invalidate();
            return false;
        }

        var trimmedHost = _remoteHost.Trim();
        if (string.IsNullOrWhiteSpace(trimmedHost) || trimmedHost.Any(char.IsWhiteSpace))
        {
            _error = AppLangResources.Get(AppLangResourceKind.TunnelProblemAddress);
            Invalidate();
            return false;
        }

        if (!TryParsePort(_remotePort, out var parsedRemotePort))
        {
            _error = AppLangResources.Get(AppLangResourceKind.SettingsSshProblemPort);
            Invalidate();
            return false;
        }

        _error = null;
        OnSubmit?.Invoke(new AwTunnelFormResult(
            _name.Trim(),
            parsedLocalPort,
            trimmedHost,
            parsedRemotePort,
            _autoStart));
        return true;
    }

    public void HandleKeyDown(KeyEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (AwDialogKeyHelper.IsEscape(e))
        {
            e.PreventDefault();
            e.StopPropagation();
            OnCancel?.Invoke();
        }
        else if (AwDialogKeyHelper.IsEnter(e))
        {
            e.PreventDefault();
            e.StopPropagation();
            TrySubmit();
        }
    }

    protected override Node Build()
    {
        EnsureInitialized();
        var req = Request;
        var isEdit = req?.IsEdit ?? false;

        var nameInput = new UiInput
        {
            Value = _name,
            Placeholder = AwWorkflowText.Bi("例如：Vite Dev", "e.g. Vite Dev"),
            Class = "octo-dialog-input",
            OnInput = e =>
            {
                _name = e.Value;
                Invalidate();
            },
            OnSubmit = _ => TrySubmit(),
            OnKeyDown = HandleKeyDown,
        };
        nameInput.Attributes["data-dialog-input"] = "tunnel-name";

        var localPortInput = new UiInput
        {
            Value = _localPort,
            Placeholder = "5173",
            Class = "octo-dialog-input",
            OnInput = e =>
            {
                _localPort = e.Value;
                _error = null;
                Invalidate();
            },
            OnSubmit = _ => TrySubmit(),
            OnKeyDown = HandleKeyDown,
        };
        localPortInput.Attributes["data-dialog-input"] = "tunnel-local-port";

        var remoteHostInput = new UiInput
        {
            Value = _remoteHost,
            Placeholder = "127.0.0.1",
            Class = "octo-dialog-input",
            OnInput = e =>
            {
                _remoteHost = e.Value;
                _error = null;
                Invalidate();
            },
            OnSubmit = _ => TrySubmit(),
            OnKeyDown = HandleKeyDown,
        };
        remoteHostInput.Attributes["data-dialog-input"] = "tunnel-remote-host";

        var remotePortInput = new UiInput
        {
            Value = _remotePort,
            Placeholder = "5173",
            Class = "octo-dialog-input",
            OnInput = e =>
            {
                _remotePort = e.Value;
                _error = null;
                Invalidate();
            },
            OnSubmit = _ => TrySubmit(),
            OnKeyDown = HandleKeyDown,
        };
        remotePortInput.Attributes["data-dialog-input"] = "tunnel-remote-port";

        var autoStartSwitch = new Switch
        {
            Checked = _autoStart,
            Label = AppLangResources.Get(AppLangResourceKind.TunnelFieldAutoStart),
            CheckedChanged = SetAutoStart,
            Rest = new AttributeDictionary { ["data-dialog-toggle"] = "tunnel-autostart" },
        };

        var contentChildren = new NodeList
        {
            new Div
            {
                Class = "octo-dialog-field",
                Children =
                [
                    new Text(AppLangResources.Get(AppLangResourceKind.TunnelFieldName)) { Class = "octo-dialog-label" },
                    nameInput,
                    new Text(AppLangResources.Get(AppLangResourceKind.TunnelFieldNameHint)) { Class = "octo-dialog-hint" },
                ],
            },
            new Div
            {
                Class = "octo-dialog-field",
                Children =
                [
                    new Text(AppLangResources.Get(AppLangResourceKind.TunnelFieldListenLocal)) { Class = "octo-dialog-label" },
                    localPortInput,
                ],
            },
            new Div
            {
                Style = "display:flex;flex-direction:row;gap:10px;width:100%;",
                Children =
                [
                    new Div
                    {
                        Class = "octo-dialog-field",
                        Style = "flex:1;min-width:0;",
                        Children =
                        [
                            new Text(AppLangResources.Get(AppLangResourceKind.TunnelFieldAddress)) { Class = "octo-dialog-label" },
                            remoteHostInput,
                        ],
                    },
                    new Div
                    {
                        Class = "octo-dialog-field",
                        Style = "width:120px;flex-shrink:0;",
                        Children =
                        [
                            new Text(AppLangResources.Get(AppLangResourceKind.TunnelFieldPort)) { Class = "octo-dialog-label" },
                            remotePortInput,
                        ],
                    },
                ],
            },
            new Div
            {
                Class = "octo-dialog-toggle",
                Children = [autoStartSwitch],
            },
        };

        if (!string.IsNullOrWhiteSpace(_error))
        {
            contentChildren.Add(AwDialogUiHelper.BuildErrorBanner(_error));
        }

        var description = !string.IsNullOrWhiteSpace(req?.HostAlias)
            ? AppLangResources.Format(AppLangResourceKind.TunnelFormDescription, (object)req.HostAlias)
            : null;

        var root = new Div
        {
            Class = "octo-dialog-body",
            TabIndex = 0,
            OnKeyDown = HandleKeyDown,
            Children =
            [
                AwDialogUiHelper.BuildHeader(
                    AppLangResources.Get(isEdit ? AppLangResourceKind.TunnelFormTitleEdit : AppLangResourceKind.TunnelFormTitleNew),
                    description,
                    OnCancel),
                new Div
                {
                    Class = "octo-dialog-content",
                    Children = contentChildren,
                },
                AwDialogUiHelper.BuildFooter(
                    AppLangResources.Get(AppLangResourceKind.Cancel),
                    AppLangResources.Get(isEdit ? AppLangResourceKind.Save : AppLangResourceKind.TunnelFormCreate),
                    ButtonVariant.Primary,
                    confirmDisabled: false,
                    OnCancel,
                    () => TrySubmit()),
            ],
        };
        root.Attributes["data-slot"] = "tunnel-form-dialog-body";
        root.Attributes["data-mode"] = isEdit ? "edit" : "new";
        return root;
    }

    private void EnsureInitialized()
    {
        if (_initialized)
        {
            return;
        }

        _initialized = true;
        var req = Request;
        if (req is null)
        {
            return;
        }

        _name = req.InitialName;
        _localPort = req.InitialLocalPort.HasValue
            ? req.InitialLocalPort.Value.ToString(CultureInfo.InvariantCulture)
            : string.Empty;
        _remoteHost = string.IsNullOrWhiteSpace(req.InitialRemoteHost) ? "127.0.0.1" : req.InitialRemoteHost;
        _remotePort = req.InitialRemotePort.HasValue
            ? req.InitialRemotePort.Value.ToString(CultureInfo.InvariantCulture)
            : string.Empty;
        _autoStart = req.InitialAutoStart;
    }

    private static bool TryParsePort(string text, out int port) =>
        int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out port)
        && port is >= 1 and <= 65535;

    protected override bool PropsEqual(Component other) =>
        other is AwTunnelFormDialogView o && Equals(o.Request, Request);

    protected override void AdoptProps(Component other)
    {
        var o = (AwTunnelFormDialogView)other;
        if (!Equals(Request, o.Request))
        {
            _initialized = false;
            _error = null;
        }

        Request = o.Request;
        OnSubmit = o.OnSubmit;
        OnCancel = o.OnCancel;
    }
}

/// <summary>
/// Inspect Workspaces modal dialog (1:1 counterpart of <c>InspectWorkspacesView</c>).
/// Lists discovered git worktrees/workspaces with branch, path, status badge (clean/dirty/orphaned/missing),
/// disk/age hints, per-row open-folder and remove actions, plus Refresh and Close buttons.
/// </summary>
public sealed class AwInspectWorkspacesDialogView : Component
{
    private readonly List<AwInspectWorkspaceItem> _items = [];
    private string _filter = "all";
    private bool _isRefreshing;
    private string? _error;
    private bool _initialized;

    public AwInspectWorkspacesRequest? Request { get; set; }

    public Action<AwInspectWorkspaceItem>? OnOpenFolder { get; set; }

    public Action<AwInspectWorkspaceItem>? OnRemoveWorkspace { get; set; }

    public Func<AwInspectWorkspaceItem, Task<bool>>? OnRemoveWorkspaceAsync { get; set; }

    public Func<CancellationToken, Task<IReadOnlyList<AwInspectWorkspaceItem>>>? OnRefreshAsync { get; set; }

    public Action? OnRefresh { get; set; }

    public Action? OnClose { get; set; }

    public IReadOnlyList<AwInspectWorkspaceItem> CurrentWorkspaces => _items;

    public string ActiveFilter => _filter;

    public bool IsRefreshing => _isRefreshing;

    public string? ErrorMessage => _error;

    protected override void OnMount()
    {
        AwDialogStyles.EnsureRegistered();
        AwWorkflowDialogStyles.EnsureRegistered();
    }

    public void SetWorkspaces(IReadOnlyList<AwInspectWorkspaceItem> workspaces)
    {
        _items.Clear();
        if (workspaces is not null)
        {
            _items.AddRange(workspaces);
        }

        _initialized = true;
        _error = null;
        Invalidate();
    }

    public void SetFilter(string filter)
    {
        EnsureInitialized();
        _filter = string.IsNullOrWhiteSpace(filter) ? "all" : filter.Trim().ToLowerInvariant();
        Invalidate();
    }

    public bool OpenFolder(string workspaceId)
    {
        EnsureInitialized();
        var item = FindItem(workspaceId);
        if (item is null || !item.CanOpenFolder || item.Status == AwWorkspaceInspectStatus.Missing)
        {
            return false;
        }

        OnOpenFolder?.Invoke(item);
        return true;
    }

    public bool RemoveWorkspace(string workspaceId)
    {
        EnsureInitialized();
        var item = FindItem(workspaceId);
        if (item is null || !item.CanRemove)
        {
            return false;
        }

        OnRemoveWorkspace?.Invoke(item);
        if (OnRemoveWorkspaceAsync is { } removeAsync)
        {
            _ = RemoveWorkspaceCoreAsync(item, removeAsync);
        }

        return true;
    }

    private async Task RemoveWorkspaceCoreAsync(AwInspectWorkspaceItem item, Func<AwInspectWorkspaceItem, Task<bool>> removeAsync)
    {
        _isRefreshing = true;
        _error = null;
        AwWorkflowUiThread.Post(Invalidate);
        try
        {
            var removed = await removeAsync(item).ConfigureAwait(false);
            if (removed)
            {
                if (OnRefreshAsync is not null)
                {
                    var refreshed = await OnRefreshAsync(CancellationToken.None).ConfigureAwait(false);
                    _items.Clear();
                    if (refreshed is not null)
                    {
                        _items.AddRange(refreshed);
                    }
                }
                else
                {
                    _items.RemoveAll(existing => string.Equals(existing.WorkspaceId, item.WorkspaceId, StringComparison.Ordinal));
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _error = ex.Message;
        }
        finally
        {
            _isRefreshing = false;
            AwWorkflowUiThread.Post(Invalidate);
        }
    }

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        EnsureInitialized();
        if (_isRefreshing)
        {
            return;
        }

        if (OnRefreshAsync is null)
        {
            OnRefresh?.Invoke();
            return;
        }

        _isRefreshing = true;
        _error = null;
        AwWorkflowUiThread.Post(Invalidate);
        try
        {
            var refreshed = await OnRefreshAsync(ct).ConfigureAwait(false);
            _items.Clear();
            if (refreshed is not null)
            {
                _items.AddRange(refreshed);
            }
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _error = ex.Message;
        }
        finally
        {
            _isRefreshing = false;
            AwWorkflowUiThread.Post(Invalidate);
        }
    }

    public void HandleKeyDown(KeyEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (AwDialogKeyHelper.IsEscape(e))
        {
            e.PreventDefault();
            e.StopPropagation();
            OnClose?.Invoke();
        }
    }

    protected override Node Build()
    {
        EnsureInitialized();
        var filtered = GetFilteredItems();

        var filterBar = new Div
        {
            Class = "octo-dialog-segmented",
            Children =
            [
                BuildFilterButton("all", AppLangResources.Get(AppLangResourceKind.WorkspaceInspectFilterAll)),
                BuildFilterButton("clean", AwWorkflowText.Bi("干净", "Clean")),
                BuildFilterButton("dirty", AwWorkflowText.Bi("未提交", "Dirty")),
                BuildFilterButton("orphaned", AwWorkflowText.Bi("孤立", "Orphaned")),
                BuildFilterButton("missing", AwWorkflowText.Bi("缺失", "Missing")),
            ],
        };

        var toolbar = new Div
        {
            Class = "octo-wf-inline-row",
            Children =
            [
                filterBar,
                new Text(AwWorkflowText.Bi($"{filtered.Count} / {_items.Count} 个工作区", $"{filtered.Count} / {_items.Count} workspace(s)"))
                {
                    Class = "octo-dialog-hint",
                },
            ],
        };

        var listChildren = new NodeList();
        if (_isRefreshing && _items.Count == 0)
        {
            listChildren.Add(new Div
            {
                Class = "octo-wf-empty",
                Children = [new Text(AppLangResources.Get(AppLangResourceKind.WorkspaceInspectLoading))],
            });
        }
        else if (_items.Count == 0)
        {
            listChildren.Add(new Div
            {
                Class = "octo-wf-empty",
                Children = [new Text(AppLangResources.Get(AppLangResourceKind.WorkspaceInspectEmpty))],
            });
        }
        else if (filtered.Count == 0)
        {
            listChildren.Add(new Div
            {
                Class = "octo-wf-empty",
                Children = [new Text(AppLangResources.Get(AppLangResourceKind.WorkspaceInspectNoFilterMatch))],
            });
        }
        else
        {
            foreach (var item in filtered)
            {
                listChildren.Add(BuildWorkspaceRow(item));
            }
        }

        var listContainer = new Div
        {
            Class = "octo-wf-scroll-list tall",
            Children = listChildren,
        };
        listContainer.Attributes["data-slot"] = "inspect-workspaces-list";

        var contentChildren = new NodeList
        {
            toolbar,
            listContainer,
        };

        if (!string.IsNullOrWhiteSpace(_error))
        {
            contentChildren.Add(AwDialogUiHelper.BuildErrorBanner(_error));
        }

        var refreshBtn = new ArcButton
        {
            Variant = ButtonVariant.Secondary,
            Size = ControlSize.Small,
            IsLoading = _isRefreshing,
            Disabled = _isRefreshing,
            OnClick = e => _ = RefreshAsync(),
            Rest = new AttributeDictionary { ["data-dialog-action"] = "refresh" },
            Children =
            [
                new Svg(ArcIcons.RefreshCw) { Style = "width:13px;height:13px;" },
                new Text(AppLangResources.Get(AppLangResourceKind.WorkspaceInspectRefresh)),
            ],
        };

        var closeBtn = new ArcButton
        {
            Variant = ButtonVariant.Primary,
            Size = ControlSize.Small,
            OnClick = _ => OnClose?.Invoke(),
            Rest = new AttributeDictionary { ["data-dialog-action"] = "close-footer" },
            Children = [new Text(AppLangResources.Get(AppLangResourceKind.UpdateClose))],
        };

        var root = new Div
        {
            Class = "octo-dialog-body",
            TabIndex = 0,
            OnKeyDown = HandleKeyDown,
            Children =
            [
                AwDialogUiHelper.BuildHeader(
                    AppLangResources.Get(AppLangResourceKind.WorkspaceInspectTitle),
                    AppLangResources.Get(AppLangResourceKind.WorkspaceInspectDescription),
                    OnClose),
                new Div
                {
                    Class = "octo-dialog-content",
                    Children = contentChildren,
                },
                new Div
                {
                    Class = "octo-dialog-footer",
                    Children = [refreshBtn, closeBtn],
                },
            ],
        };
        root.Attributes["data-slot"] = "inspect-workspaces-dialog-body";
        return root;
    }

    private Div BuildFilterButton(string id, string label)
    {
        var active = string.Equals(_filter, id, StringComparison.OrdinalIgnoreCase);
        var btn = new Div
        {
            Class = active ? "octo-dialog-segment-btn active" : "octo-dialog-segment-btn",
            OnClick = _ => SetFilter(id),
            Children = [new Text(label)],
        };
        btn.Attributes["data-dialog-filter"] = id;
        btn.Attributes["data-selected"] = active ? "true" : "false";
        return btn;
    }

    private Div BuildWorkspaceRow(AwInspectWorkspaceItem item)
    {
        var captured = item;
        var headerNodes = new NodeList
        {
            new Badge { Variant = BadgeVariant.Secondary, Children = [new Text(item.ProjectName)] },
            new Svg(ArcIcons.GitBranch) { Style = "width:13px;height:13px;color:var(--arc-accent-strong);flex-shrink:0;" },
            new Text(item.BranchName) { Class = "octo-wf-row-title" },
            BuildStatusBadge(item.Status),
        };

        if (item.IsPinned)
        {
            headerNodes.Add(new Badge
            {
                Variant = BadgeVariant.Outline,
                Children = [new Text(AppLangResources.Get(AppLangResourceKind.WorkspaceInspectBadgePinned))],
            });
        }

        var hints = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(item.DiskUsageHint))
        {
            hints.Add(item.DiskUsageHint);
        }

        if (!string.IsNullOrWhiteSpace(item.AgeHint))
        {
            hints.Add(item.AgeHint);
        }

        var pathLine = new Div
        {
            Class = "octo-wf-inline-row",
            Children =
            [
                new Text(item.FolderPath) { Class = "octo-wf-mono-path" },
                hints.Count > 0
                    ? new Text(string.Join(" · ", hints)) { Class = "octo-dialog-hint", Style = "flex-shrink:0;" }
                    : new Fragment([]),
            ],
        };

        var canOpen = item.CanOpenFolder && item.Status != AwWorkspaceInspectStatus.Missing;
        var openBtn = new ArcButton
        {
            Variant = ButtonVariant.Ghost,
            Size = ControlSize.Small,
            Disabled = !canOpen,
            OnClick = _ => OpenFolder(captured.WorkspaceId),
            Rest = new AttributeDictionary { ["data-dialog-action"] = $"open-folder-{captured.WorkspaceId}" },
            Children = [new Svg(ArcIcons.FolderOpen) { Style = "width:14px;height:14px;" }],
        };

        var removeBtn = new ArcButton
        {
            Variant = ButtonVariant.Ghost,
            Size = ControlSize.Small,
            Disabled = !item.CanRemove,
            OnClick = _ => RemoveWorkspace(captured.WorkspaceId),
            Rest = new AttributeDictionary { ["data-dialog-action"] = $"remove-workspace-{captured.WorkspaceId}" },
            Children = [new Svg(ArcIcons.Trash2) { Style = "width:14px;height:14px;color:var(--arc-danger);" }],
        };

        var row = new Div
        {
            Class = "octo-wf-workspace-row",
            Children =
            [
                new Div
                {
                    Class = "octo-wf-row-main",
                    Children =
                    [
                        new Div { Class = "octo-wf-meta-row", Children = headerNodes },
                        pathLine,
                    ],
                },
                new Div
                {
                    Class = "octo-wf-row-actions",
                    Children = [openBtn, removeBtn],
                },
            ],
        };
        row.Attributes["data-dialog-workspace"] = item.WorkspaceId;
        row.Attributes["data-workspace-status"] = item.Status.ToString();
        return row;
    }

    private static Badge BuildStatusBadge(AwWorkspaceInspectStatus status) => status switch
    {
        AwWorkspaceInspectStatus.Dirty => new Badge
        {
            Variant = BadgeVariant.Warning,
            Children = [new Text(AwWorkflowText.Bi("未提交", "Dirty"))],
        },
        AwWorkspaceInspectStatus.Orphaned => new Badge
        {
            Variant = BadgeVariant.Danger,
            Children = [new Text(AwWorkflowText.Bi("孤立", "Orphaned"))],
        },
        AwWorkspaceInspectStatus.Missing => new Badge
        {
            Variant = BadgeVariant.Danger,
            Children = [new Text(AwWorkflowText.Bi("目录缺失", "Missing"))],
        },
        _ => new Badge
        {
            Variant = BadgeVariant.Success,
            Children = [new Text(AwWorkflowText.Bi("干净", "Clean"))],
        },
    };

    private List<AwInspectWorkspaceItem> GetFilteredItems()
    {
        if (string.Equals(_filter, "all", StringComparison.OrdinalIgnoreCase))
        {
            return [.. _items];
        }

        var matches = new List<AwInspectWorkspaceItem>(_items.Count);
        foreach (var item in _items)
        {
            var match = _filter switch
            {
                "clean" => item.Status == AwWorkspaceInspectStatus.Clean,
                "dirty" => item.Status == AwWorkspaceInspectStatus.Dirty,
                "orphaned" => item.Status == AwWorkspaceInspectStatus.Orphaned,
                "missing" => item.Status == AwWorkspaceInspectStatus.Missing,
                _ => true,
            };
            if (match)
            {
                matches.Add(item);
            }
        }

        return matches;
    }

    private AwInspectWorkspaceItem? FindItem(string workspaceId)
    {
        foreach (var item in _items)
        {
            if (string.Equals(item.WorkspaceId, workspaceId, StringComparison.Ordinal))
            {
                return item;
            }
        }

        return null;
    }

    private void EnsureInitialized()
    {
        if (_initialized)
        {
            return;
        }

        _initialized = true;
        _items.Clear();
        if (Request is { } req)
        {
            _items.AddRange(req.Workspaces);
            _isRefreshing = req.IsLoading;
        }
    }

    protected override bool PropsEqual(Component other) =>
        other is AwInspectWorkspacesDialogView o && Equals(o.Request, Request);

    protected override void AdoptProps(Component other)
    {
        var o = (AwInspectWorkspacesDialogView)other;
        if (!Equals(Request, o.Request))
        {
            _initialized = false;
            _error = null;
        }

        Request = o.Request;
        OnOpenFolder = o.OnOpenFolder;
        OnRemoveWorkspace = o.OnRemoveWorkspace;
        OnRemoveWorkspaceAsync = o.OnRemoveWorkspaceAsync;
        OnRefreshAsync = o.OnRefreshAsync;
        OnRefresh = o.OnRefresh;
        OnClose = o.OnClose;
    }
}

internal static class AwWorkflowText
{
    public static bool IsChinese =>
        AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);

    public static string Bi(string zh, string en) => IsChinese ? zh : en;
}

internal static class AwWorkflowUiThread
{
    public static void Post(Action invalidate)
    {
        if (AwAppHost.IsInitialized
            && AwAppHost.TryGetExisting<AwPlatformServices>() is { Dispatcher: { } dispatcher }
            && !dispatcher.CheckAccess())
        {
            dispatcher.Post(invalidate);
            return;
        }

        invalidate();
    }
}

internal static class AwWorkflowDialogStyles
{
    private const string SourceName = "octopus:dialogs/workflow-styles.css";

    private static int s_registered;

    private const string Css = """
        .octo-wf-section-header {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            gap: 8px;
        }

        .octo-wf-inline-row {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            gap: 10px;
            width: 100%;
            min-width: 0;
        }

        .octo-wf-scroll-list {
            display: flex;
            flex-direction: column;
            gap: 6px;
            max-height: 210px;
            overflow-y: auto;
            padding: 2px 0;
            box-sizing: border-box;
        }

        .octo-wf-scroll-list.tall {
            max-height: 300px;
        }

        .octo-wf-select-card {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 10px;
            padding: 9px 11px;
            border-radius: 8px;
            background-color: var(--arc-background);
            border: 1px solid var(--arc-border-subtle);
            cursor: pointer;
            box-sizing: border-box;
            transition: border-color 120ms ease, background-color 120ms ease;
        }

        .octo-wf-select-card:hover {
            border-color: var(--arc-border);
            background-color: var(--arc-surface-muted);
        }

        .octo-wf-select-card.selected {
            border-color: var(--arc-accent-strong);
            background-color: var(--arc-surface-muted);
        }

        .octo-wf-workspace-row {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            gap: 10px;
            padding: 10px 11px;
            border-radius: 8px;
            background-color: var(--arc-background);
            border: 1px solid var(--arc-border-subtle);
            box-sizing: border-box;
        }

        .octo-wf-row-main {
            display: flex;
            flex-direction: column;
            gap: 4px;
            flex: 1;
            min-width: 0;
        }

        .octo-wf-row-title {
            font-size: 12.5px;
            font-weight: 600;
            color: var(--arc-foreground);
            white-space: nowrap;
            overflow: hidden;
            text-overflow: ellipsis;
        }

        .octo-wf-row-actions {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 4px;
            flex-shrink: 0;
        }

        .octo-wf-meta-row {
            display: flex;
            flex-direction: row;
            flex-wrap: wrap;
            align-items: center;
            gap: 6px;
        }

        .octo-wf-mono-hint {
            font-size: 11px;
            font-family: var(--arc-font-mono);
            color: var(--arc-text-muted);
        }

        .octo-wf-mono-path {
            font-size: 11.5px;
            font-family: var(--arc-font-mono);
            color: var(--arc-text-secondary);
            white-space: nowrap;
            overflow: hidden;
            text-overflow: ellipsis;
            flex: 1;
            min-width: 0;
        }

        .octo-wf-mono-badge {
            font-size: 11.5px;
            font-family: var(--arc-font-mono);
            font-weight: 600;
            color: var(--arc-foreground);
            padding: 2px 7px;
            border-radius: 5px;
            background-color: var(--arc-surface-muted);
            border: 1px solid var(--arc-border-subtle);
        }

        .octo-wf-branch-flow {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 8px;
            padding: 8px 10px;
            border-radius: 8px;
            background-color: var(--arc-background);
            border: 1px solid var(--arc-border-subtle);
            flex-wrap: wrap;
        }

        .octo-wf-chip {
            padding: 3px 9px;
            border-radius: 6px;
            font-size: 11px;
            font-weight: 500;
            color: var(--arc-text-secondary);
            background-color: var(--arc-background);
            border: 1px solid var(--arc-border-subtle);
            cursor: pointer;
            transition: border-color 120ms ease, color 120ms ease, background-color 120ms ease;
        }

        .octo-wf-chip:hover {
            border-color: var(--arc-border);
            color: var(--arc-foreground);
        }

        .octo-wf-chip.active {
            border-color: var(--arc-accent-strong);
            background-color: var(--arc-surface-muted);
            color: var(--arc-foreground);
            font-weight: 600;
        }

        .octo-wf-toggle-title {
            font-size: 12.5px;
            font-weight: 500;
            color: var(--arc-foreground);
        }

        .octo-wf-empty {
            display: flex;
            align-items: center;
            justify-content: center;
            padding: 20px 14px;
            border-radius: 8px;
            background-color: var(--arc-background);
            border: 1px dashed var(--arc-border-subtle);
            color: var(--arc-text-muted);
            font-size: 12px;
            text-align: center;
        }
        """;

    public static void EnsureRegistered()
    {
        if (Interlocked.Exchange(ref s_registered, 1) == 0)
        {
            AppStyleSheets.RegisterOrUpdate(Css, SourceName);
        }
    }
}
