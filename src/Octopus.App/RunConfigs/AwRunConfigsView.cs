using System.Collections.Specialized;
using System.ComponentModel;
using AwA.Arc;
using AwAUI.UI;
using Octopus.App.Localization;
using Octopus.App.Settings;
using Octopus.Core.Projects;
using ArcButton = AwA.Arc.Button;
using ArcInput = AwA.Arc.Input;
using Component = AwAUI.UI.Component;

namespace Octopus.App.RunConfigs;

/// <summary>
/// Arc-styled Run Configurations panel supporting start/stop execution, workspace/worktree scope switching,
/// team-config trust banners, relative working-directory preview/validation, keychain secret indicators,
/// and inline add/edit forms.
/// </summary>
public sealed class AwRunConfigsView : Component
{
    private AwRunConfigsState? _subscribedState;

    public AwRunConfigsState State { get; set; } = new();

    protected override void OnMount()
    {
        SubscribeState(State);
        AppLangResources.LanguageChanged += HandleLanguageChanged;
    }

    protected override void OnUnmount()
    {
        AppLangResources.LanguageChanged -= HandleLanguageChanged;
        UnsubscribeState();
    }

    protected override Node Build()
    {
        SubscribeState(State);

        var root = new Div
        {
            Attributes =
            {
                ["data-slot"] = "run-configs-view",
                ["data-mode"] = State.IsEditing ? "edit" : "list",
                ["data-can-manage"] = State.CanManage ? "true" : "false",
            },
            Style = "display: flex; flex-direction: column; width: 100%; height: 100%; padding: 8px; gap: 8px;",
            Children = { BuildHeader() },
        };

        if (!State.CanManage)
        {
            root.Children.Add(new Div
            {
                Attributes = { ["data-slot"] = "run-config-unsupported-hint" },
                Children =
                {
                    new Alert
                    {
                        Tone = AlertTone.Info,
                        Description = AwSettingsText.Bi(
                            "运行/测试配置仅支持本机项目。",
                            "Run / Test configurations are supported on local projects."),
                    },
                },
            });
        }

        if (State.CanManage && State.ShowUntrustedTeamNotice)
        {
            root.Children.Add(BuildTeamTrustBanner());
        }

        if (State.CanManage && State.Workspaces.Count > 0)
        {
            root.Children.Add(BuildWorkspacePills());
        }

        root.Children.Add(new ScrollArea
        {
            Orientation = ScrollOrientation.Vertical,
            ShowFadeMask = false,
            Class = "flex-1",
            Children = new NodeList
            {
                State.IsEditing ? BuildEditForm() : BuildListBody(),
            },
        });

        return root;
    }

    protected override bool PropsEqual(Component other) => false;

    protected override void AdoptProps(Component other)
    {
        var o = (AwRunConfigsView)other;
        State = o.State;
        SubscribeState(State);
    }

    private Node BuildHeader()
    {
        var right = new Div
        {
            Style = "display: flex; flex-direction: row; align-items: center; gap: 4px;",
        };

        if (!State.IsEditing)
        {
            if (State.CanExportTeamConfig)
            {
                right.Children.Add(new ArcButton
                {
                    Variant = ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    OnClick = _ => State.ExportTeamConfig(),
                    Rest = new AttributeDictionary
                    {
                        ["data-slot"] = "run-config-team-export-btn",
                        ["aria-label"] = AppLangResources.Get(AppLangResourceKind.TeamConfigExportAction),
                    },
                    Children = new NodeList
                    {
                        new Icon { Document = ArcIcons.Share2, Size = "12px" },
                    },
                });
            }

            right.Children.Add(new ArcButton
            {
                Variant = ButtonVariant.Secondary,
                Size = ControlSize.Small,
                Disabled = !State.CanManage,
                OnClick = _ => State.StartAdd(),
                Rest = new AttributeDictionary { ["data-slot"] = "run-config-add-btn" },
                Children = new NodeList
                {
                    new Icon { Document = ArcIcons.Plus, Size = "12px" },
                    new Span
                    {
                        Style = "margin-left: 4px;",
                        Children = { new Text(AwSettingsText.Bi("新建", "Add")) },
                    },
                },
            });
        }

        return new Div
        {
            Style = "display: flex; flex-direction: row; align-items: center; justify-content: space-between; gap: 8px;",
            Children =
            {
                new Div
                {
                    Style = "display: flex; flex-direction: row; align-items: center; gap: 6px;",
                    Children =
                    {
                        new Icon { Document = ArcIcons.Play, Size = "14px" },
                        new Span
                        {
                            Style = "font-size: var(--arc-type-sm); font-weight: 600;",
                            Children = { new Text(AwSettingsText.Bi("运行 / 测试配置", "Run / Test Configurations")) },
                        },
                    },
                },
                right,
            },
        };
    }

    private Node BuildTeamTrustBanner()
    {
        return new Div
        {
            Attributes = { ["data-slot"] = "run-config-team-trust-banner" },
            Style = "display: flex; flex-direction: row; align-items: center; justify-content: space-between; gap: 8px; "
                + "padding: 8px 10px; border-radius: var(--arc-radius-control, 8px); "
                + "background-color: var(--arc-warning-subtle); border: 1px solid var(--arc-warning);",
            Children =
            {
                new Span
                {
                    Style = "font-size: var(--arc-type-xs); color: var(--arc-foreground); flex: 1; min-width: 0;",
                    Children = { new Text(State.EffectiveUntrustedTeamNoticeText) },
                },
                new ArcButton
                {
                    Variant = ButtonVariant.Secondary,
                    Size = ControlSize.Small,
                    OnClick = _ => State.TrustTeamConfig(),
                    Rest = new AttributeDictionary { ["data-slot"] = "run-config-team-trust-btn" },
                    Children = new NodeList
                    {
                        new Icon { Document = ArcIcons.ShieldCheck, Size = "12px" },
                        new Span
                        {
                            Style = "margin-left: 4px;",
                            Children = { new Text(AppLangResources.Get(AppLangResourceKind.TeamConfigTrustAndEnable)) },
                        },
                    },
                },
            },
        };
    }

    private Node BuildWorkspacePills()
    {
        var row = new Div
        {
            Attributes = { ["data-slot"] = "run-config-workspaces" },
            Style = "display: flex; flex-direction: row; flex-wrap: wrap; gap: 4px;",
        };

        foreach (var ws in State.Workspaces)
        {
            var wsId = ws.Id;
            var isSelected = string.Equals(State.SelectedWorkspaceId, wsId, StringComparison.Ordinal);
            row.Children.Add(new ArcButton
            {
                Key = wsId,
                Variant = isSelected ? ButtonVariant.Primary : ButtonVariant.Secondary,
                Size = ControlSize.Small,
                OnClick = _ => State.SelectWorkspace(wsId),
                Children = new NodeList
                {
                    new Icon { Document = ws.IsWorktree ? ArcIcons.GitBranch : ArcIcons.Folder, Size = "11px" },
                    new Span { Style = "margin-left: 4px;", Children = { new Text(ws.Label) } },
                },
            });
        }

        return row;
    }

    private Node BuildListBody()
    {
        if (State.Configurations.Count == 0)
        {
            return new EmptyState
            {
                Icon = ArcIcons.Terminal,
                Title = AwSettingsText.Bi("尚未配置运行或测试命令", "No Run / Test commands yet"),
                Description = AwSettingsText.Bi(
                    "添加常用启动或测试命令后，可按当前激活的 worktree 一键运行并自动注入密钥环境变量。",
                    "Add named commands to launch them in the active worktree with secret env vars from your keychain."),
                ActionLabel = State.CanManage ? AwSettingsText.Bi("添加命令", "Add Command") : null,
                OnAction = State.CanManage ? State.StartAdd : null,
            };
        }

        var list = new Div
        {
            Style = "display: flex; flex-direction: column; gap: 6px;",
        };

        foreach (var config in State.Configurations)
        {
            list.Children.Add(BuildConfigCard(config));
        }

        return list;
    }

    private Node BuildConfigCard(ProjectRunConfiguration config)
    {
        var configId = config.Id;
        var running = State.IsRunning(configId);
        var envCount = config.Env?.Count ?? 0;
        var secretCount = config.SecretEnvKeys?.Count ?? 0;
        var cwdOk = State.TryResolveRowWorkingDirectory(config, out var resolvedCwd, out var rowCwdError);

        var badges = new Div
        {
            Style = "display: flex; flex-direction: row; align-items: center; gap: 4px; flex-wrap: wrap;",
            Children =
            {
                new Span
                {
                    Style = "font-size: var(--arc-type-sm); font-weight: 600;",
                    Children = { new Text(config.Name) },
                },
            },
        };

        if (running)
        {
            badges.Children.Add(new Div
            {
                Attributes = { ["data-slot"] = "run-config-running-badge" },
                Children =
                {
                    new Badge
                    {
                        Variant = BadgeVariant.Success,
                        ShowDot = true,
                        Children = new NodeList { new Text(AwSettingsText.Bi("运行中", "Running")) },
                    },
                },
            });
        }

        if (config.IsTeamSourced)
        {
            badges.Children.Add(new Div
            {
                Attributes = { ["data-slot"] = "run-config-team-badge" },
                Children =
                {
                    new Badge
                    {
                        Variant = BadgeVariant.Accent,
                        Children = new NodeList { new Text(AppLangResources.Get(AppLangResourceKind.TeamConfigBadge)) },
                    },
                },
            });
        }

        if (envCount > 0)
        {
            badges.Children.Add(new Badge
            {
                Variant = BadgeVariant.Secondary,
                Children = new NodeList { new Text(AwSettingsText.Bi($"{envCount} 环境变量", $"{envCount} env")) },
            });
        }

        if (secretCount > 0)
        {
            badges.Children.Add(new Badge
            {
                Variant = BadgeVariant.Outline,
                Children = new NodeList
                {
                    new Text(AwSettingsText.Bi($"{secretCount} 密钥", secretCount == 1 ? "1 secret" : $"{secretCount} secrets")),
                },
            });
        }

        var actions = new Div
        {
            Style = "display: flex; flex-direction: row; align-items: center; gap: 2px; flex-shrink: 0;",
            Children =
            {
                new ArcButton
                {
                    Variant = running ? ButtonVariant.Danger : ButtonVariant.Primary,
                    Size = ControlSize.Small,
                    Disabled = !State.CanManage || (!running && !cwdOk),
                    OnClick = _ => State.ToggleRun(configId),
                    Rest = new AttributeDictionary
                    {
                        ["data-slot"] = running ? "run-config-stop-btn" : "run-config-start-btn",
                        ["data-config-id"] = configId,
                    },
                    Children = new NodeList { new Icon { Document = running ? ArcIcons.Square : ArcIcons.Play, Size = "12px" } },
                },
                new ArcButton
                {
                    Variant = ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    Disabled = !State.CanManage,
                    OnClick = _ => State.StartEdit(configId),
                    Rest = new AttributeDictionary
                    {
                        ["data-slot"] = "run-config-edit-btn",
                        ["data-config-id"] = configId,
                        ["aria-label"] = config.IsTeamSourced
                            ? AppLangResources.Get(AppLangResourceKind.TeamConfigOverrideLocallyTip)
                            : AppLangResources.Get(AppLangResourceKind.AccountDevicesEdit),
                    },
                    Children = new NodeList { new Icon { Document = ArcIcons.Pencil, Size = "12px" } },
                },
            },
        };

        if (!config.IsTeamSourced)
        {
            actions.Children.Add(new ArcButton
            {
                Variant = ButtonVariant.Ghost,
                Size = ControlSize.Small,
                Disabled = !State.CanManage,
                OnClick = _ => State.Delete(configId),
                Rest = new AttributeDictionary
                {
                    ["data-slot"] = "run-config-delete-btn",
                    ["data-config-id"] = configId,
                    ["aria-label"] = AppLangResources.Get(AppLangResourceKind.ExplorerDelete),
                },
                Children = new NodeList { new Icon { Document = ArcIcons.Trash2, Size = "12px" } },
            });
        }

        var cwdNode = cwdOk
            ? new Span
            {
                Attributes = { ["data-slot"] = "run-config-row-cwd" },
                Style = "font-family: var(--arc-font-mono); font-size: 11px; color: var(--arc-text-muted);",
                Children = { new Text(string.IsNullOrWhiteSpace(resolvedCwd) ? string.Empty : $"cwd: {resolvedCwd}") },
            }
            : new Span
            {
                Attributes = { ["data-slot"] = "run-config-row-cwd-error" },
                Style = "font-size: 11px; color: var(--arc-danger);",
                Children = { new Text(rowCwdError ?? AwSettingsText.Bi("工作目录无效。", "Invalid working directory.")) },
            };

        return new Div
        {
            Key = configId,
            Attributes =
            {
                ["data-slot"] = "run-config-card",
                ["data-config-id"] = configId,
                ["data-running"] = running ? "true" : "false",
                ["data-team"] = config.IsTeamSourced ? "true" : "false",
            },
            Children =
            {
                new Card
                {
                    Children = new NodeList
                    {
                        new Div
                        {
                            Style = "display: flex; flex-direction: column; gap: 4px; padding: 8px 10px;",
                            Children =
                            {
                                new Div
                                {
                                    Style = "display: flex; flex-direction: row; align-items: center; justify-content: space-between; gap: 8px;",
                                    Children = { badges, actions },
                                },
                                new Span
                                {
                                    Style = "font-family: var(--arc-font-mono); font-size: var(--arc-type-xs); color: var(--arc-text-secondary);",
                                    Children = { new Text(config.Command) },
                                },
                                cwdNode,
                            },
                        },
                    },
                },
            },
        };
    }

    private Node BuildEditForm()
    {
        var form = new Div
        {
            Attributes = { ["data-slot"] = "run-config-edit-form" },
            Style = "display: flex; flex-direction: column; gap: 8px;",
            Children =
            {
                new Span
                {
                    Style = "font-size: var(--arc-type-sm); font-weight: 600;",
                    Children =
                    {
                        new Text(State.EditingConfigId is null
                            ? AwSettingsText.Bi("新建运行 / 测试配置", "New Run / Test Configuration")
                            : AwSettingsText.Bi("编辑运行 / 测试配置", "Edit Run / Test Configuration")),
                    },
                },
                new ArcInput
                {
                    Size = ControlSize.Small,
                    Value = State.EditName,
                    Placeholder = AwSettingsText.Bi("名称（例如：Dev Server 或 Unit Tests）", "Name (e.g. Dev Server or Unit Tests)"),
                    ValueChanged = v => State.EditName = v,
                    Rest = new AttributeDictionary { ["data-slot"] = "run-config-name-input" },
                },
                new ArcInput
                {
                    Size = ControlSize.Small,
                    Value = State.EditCommand,
                    Placeholder = $"{AppLangResources.Get(AppLangResourceKind.SettingsFieldCommand)} (e.g. dotnet run)",
                    ValueChanged = v => State.EditCommand = v,
                    Rest = new AttributeDictionary { ["data-slot"] = "run-config-cmd-input" },
                },
                new ArcInput
                {
                    Size = ControlSize.Small,
                    Value = State.EditWorkingDirectory,
                    Placeholder = AwSettingsText.Bi("相对工作目录（可选，留空使用工作区根目录）", "Relative working directory (optional, empty for workspace root)"),
                    ValueChanged = v => State.EditWorkingDirectory = v,
                    Rest = new AttributeDictionary { ["data-slot"] = "run-config-cwd-input" },
                },
            },
        };

        if (State.HasCwdError)
        {
            form.Children.Add(new Span
            {
                Attributes = { ["data-slot"] = "run-config-cwd-error" },
                Style = "font-size: var(--arc-type-xs); color: var(--arc-danger);",
                Children = { new Text(State.CwdError!) },
            });
        }
        else if (!string.IsNullOrWhiteSpace(State.EffectiveCwdPreview))
        {
            form.Children.Add(new Span
            {
                Attributes = { ["data-slot"] = "run-config-cwd-preview" },
                Style = "font-family: var(--arc-font-mono); font-size: 11px; color: var(--arc-text-muted);",
                Children = { new Text(State.EffectiveCwdPreview) },
            });
        }

        form.Children.Add(new Div
        {
            Style = "display: flex; flex-direction: row; align-items: center; justify-content: space-between;",
            Children =
            {
                new Span
                {
                    Style = "font-size: var(--arc-type-xs); color: var(--arc-text-secondary);",
                    Children = { new Text(AppLangResources.Get(AppLangResourceKind.AgentEditorEnvironment)) },
                },
                new Div
                {
                    Style = "display: flex; flex-direction: row; gap: 4px;",
                    Children =
                    {
                        new ArcButton
                        {
                            Variant = ButtonVariant.Ghost,
                            Size = ControlSize.Small,
                            OnClick = _ => State.AddEnvRow(isSecret: false),
                            Children = new NodeList { new Text(AwSettingsText.Bi("+ 添加变量", "+ Env")) },
                        },
                        new ArcButton
                        {
                            Variant = ButtonVariant.Ghost,
                            Size = ControlSize.Small,
                            OnClick = _ => State.AddEnvRow(isSecret: true),
                            Children = new NodeList { new Text(AwSettingsText.Bi("+ 添加密钥", "+ Secret")) },
                        },
                    },
                },
            },
        });

        for (var i = 0; i < State.EditEnvRows.Count; i++)
        {
            var row = State.EditEnvRows[i];
            var valuePlaceholder = row.IsSecret && row.HasStoredSecret
                ? AwSettingsText.Bi("已保存在钥匙串（留空保持不变）", "Saved in keychain (leave blank to keep)")
                : row.IsSecret
                    ? AwSettingsText.Bi("密钥值（写入系统钥匙串）", "Secret value (stored in keychain)")
                    : AwSettingsText.Bi("变量值", "Value");

            form.Children.Add(new Div
            {
                Key = $"env-{i}",
                Style = "display: flex; flex-direction: row; align-items: center; gap: 6px; width: 100%; min-width: 0;",
                Children =
                {
                    new Div
                    {
                        Style = "flex: 0.9; min-width: 0;",
                        Children =
                        {
                            new ArcInput
                            {
                                Size = ControlSize.Small,
                                Value = row.Key,
                                Placeholder = AwSettingsText.Bi("变量名 (如 PORT)", "KEY (e.g. PORT)"),
                                ValueChanged = v => row.Key = v,
                            },
                        },
                    },
                    new Div
                    {
                        Style = "flex: 1.1; min-width: 0;",
                        Children =
                        {
                            new ArcInput
                            {
                                Size = ControlSize.Small,
                                Value = row.Value,
                                InputType = row.IsSecret ? "password" : "text",
                                Placeholder = valuePlaceholder,
                                ValueChanged = v => row.Value = v,
                            },
                        },
                    },
                    new ArcButton
                    {
                        Variant = ButtonVariant.Ghost,
                        Size = ControlSize.Small,
                        OnClick = _ =>
                        {
                            row.IsSecret = !row.IsSecret;
                            Invalidate();
                        },
                        Children = new NodeList { new Icon { Document = row.IsSecret ? ArcIcons.Lock : ArcIcons.LockOpen, Size = "12px" } },
                    },
                    new ArcButton
                    {
                        Variant = ButtonVariant.Ghost,
                        Size = ControlSize.Small,
                        OnClick = _ => State.RemoveEnvRow(row),
                        Children = new NodeList { new Icon { Document = ArcIcons.X, Size = "12px" } },
                    },
                },
            });
        }

        if (!string.IsNullOrWhiteSpace(State.EditorError))
        {
            form.Children.Add(new Alert
            {
                Tone = AlertTone.Danger,
                Description = State.EditorError,
            });
        }

        form.Children.Add(new Div
        {
            Style = "display: flex; flex-direction: row; justify-content: flex-end; gap: 6px; margin-top: 4px;",
            Children =
            {
                new ArcButton
                {
                    Variant = ButtonVariant.Secondary,
                    Size = ControlSize.Small,
                    OnClick = _ => State.CancelEdit(),
                    Children = new NodeList { new Text(AppLangResources.Get(AppLangResourceKind.Cancel)) },
                },
                new ArcButton
                {
                    Variant = ButtonVariant.Primary,
                    Size = ControlSize.Small,
                    Disabled = State.HasCwdError,
                    OnClick = _ => State.SaveEdit(),
                    Rest = new AttributeDictionary { ["data-slot"] = "run-config-save-btn" },
                    Children = new NodeList { new Text(AppLangResources.Get(AppLangResourceKind.Save)) },
                },
            },
        });

        return form;
    }

    private void HandleLanguageChanged(object? sender, string _) => Invalidate();

    private void HandleStateChanged(object? sender, PropertyChangedEventArgs e) => Invalidate();

    private void HandleCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => Invalidate();

    private void SubscribeState(AwRunConfigsState target)
    {
        if (ReferenceEquals(_subscribedState, target))
        {
            return;
        }

        UnsubscribeState();
        _subscribedState = target;
        _subscribedState.PropertyChanged += HandleStateChanged;
        _subscribedState.Configurations.CollectionChanged += HandleCollectionChanged;
        _subscribedState.Workspaces.CollectionChanged += HandleCollectionChanged;
        _subscribedState.EditEnvRows.CollectionChanged += HandleCollectionChanged;
    }

    private void UnsubscribeState()
    {
        if (_subscribedState is null)
        {
            return;
        }

        _subscribedState.PropertyChanged -= HandleStateChanged;
        _subscribedState.Configurations.CollectionChanged -= HandleCollectionChanged;
        _subscribedState.Workspaces.CollectionChanged -= HandleCollectionChanged;
        _subscribedState.EditEnvRows.CollectionChanged -= HandleCollectionChanged;
        _subscribedState = null;
    }
}
