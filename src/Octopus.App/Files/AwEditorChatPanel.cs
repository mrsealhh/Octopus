using System.Collections.Specialized;
using System.ComponentModel;
using AwA.Arc;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.Agents.Providers;
using Octopus.App.AgentGui;
using Octopus.App.Localization;
using ArcButton = AwA.Arc.Button;
using Component = AwAUI.UI.Component;

namespace Octopus.App.Files;

/// <summary>
/// Collapsible right-hand current-file AI chat side panel for <see cref="AwFileTabView"/>:
/// displays multi-turn streaming replies grounded in the active document/selection, with starter prompts,
/// include-file-context toggle, copy and insert-into-editor actions, and stop/clear controls.
/// </summary>
public sealed class AwEditorChatPanel : Component
{
    private AwFileTabState? _subscribedState;
    private int _copiedTurnIndex = -1;

    public AwFileTabState State { get; set; } = new(AwFileLocation.Of("untitled.txt"));

    public Func<string?>? ResolveSelectionText { get; set; }

    public Action<string>? OnCopyText { get; set; }

    public Action<string>? OnInsertText { get; set; }

    public Action? OnClose { get; set; }

    protected override void OnMount()
    {
        AwFileStyles.EnsureRegistered();
        SubscribeState(State);
    }

    protected override void OnUnmount()
    {
        UnsubscribeState();
    }

    protected override Node Build()
    {
        AwFileStyles.EnsureRegistered();
        SubscribeState(State);

        var header = new Div
        {
            Class = "octo-editor-chat-header",
            Attributes = { ["data-slot"] = "editor-chat-header" },
            Children =
            {
                new Div
                {
                    Style = "display: flex; flex-direction: row; align-items: center; gap: 6px; min-width: 0;",
                    Children =
                    {
                        new Icon { Document = ArcIcons.MessageSquare, Size = "14px" },
                        new Span
                        {
                            Style = "font-size: var(--arc-type-sm, 12.5px); font-weight: 600; color: var(--arc-foreground);",
                            Children = { new Text(AppLangResources.Get(AppLangResourceKind.EditorChatTitle)) },
                        },
                    },
                },
                new Div
                {
                    Style = "display: flex; flex-direction: row; align-items: center; gap: 2px; flex-shrink: 0;",
                    Children =
                    {
                        new ArcButton
                        {
                            Variant = ButtonVariant.Ghost,
                            Size = ControlSize.Small,
                            Disabled = !State.HasEditorChatTurns && !State.IsEditorChatStreaming,
                            OnClick = ev =>
                            {
                                _copiedTurnIndex = -1;
                                State.ClearEditorChat();
                            },
                            Rest = new AttributeDictionary
                            {
                                ["data-slot"] = "editor-chat-clear",
                                ["aria-label"] = AppLangResources.Get(AppLangResourceKind.EditorChatClear),
                                ["title"] = AppLangResources.Get(AppLangResourceKind.EditorChatClear),
                            },
                            Children = new NodeList { new Icon { Document = ArcIcons.Trash2, Size = "13px" } },
                        },
                        new ArcButton
                        {
                            Variant = ButtonVariant.Ghost,
                            Size = ControlSize.Small,
                            OnClick = ev => HandleClose(),
                            Rest = new AttributeDictionary
                            {
                                ["data-slot"] = "editor-chat-close",
                                ["aria-label"] = AppLangResources.Get(AppLangResourceKind.CloseItem),
                                ["title"] = AppLangResources.Get(AppLangResourceKind.CloseItem),
                            },
                            Children = new NodeList { new Icon { Document = ArcIcons.X, Size = "13px" } },
                        },
                    },
                },
            },
        };

        var contextSummary = $"{State.Location.Label} · L{State.CursorLine}";
        var contextBar = new Div
        {
            Class = "octo-editor-chat-context",
            Attributes = { ["data-slot"] = "editor-chat-context" },
            Children =
            {
                new Span
                {
                    Style = "font-family: var(--arc-font-mono); font-size: 11px; color: var(--arc-text-secondary); "
                        + "overflow: hidden; text-overflow: ellipsis; white-space: nowrap; min-width: 0; flex: 1;",
                    Children = { new Text(contextSummary) },
                },
                new Checkbox
                {
                    Checked = State.EditorChatIncludeFileContext,
                    Label = AppLangResources.Get(AppLangResourceKind.EditorChatIncludeFile),
                    CheckedChanged = v => State.EditorChatIncludeFileContext = v,
                    Rest = new AttributeDictionary { ["data-slot"] = "editor-chat-include-file" },
                },
            },
        };

        var bodyContent = !State.HasEditorChatTurns && !State.IsEditorChatStreaming
            ? BuildEmptyState()
            : BuildTurnsList();

        var body = new Div
        {
            Class = "octo-editor-chat-body",
            Attributes = { ["data-slot"] = "editor-chat-body" },
            Children = { bodyContent },
        };

        var footer = BuildFooter();

        return new Div
        {
            Class = "octo-editor-chat-panel",
            Attributes =
            {
                ["data-slot"] = "editor-chat-panel",
                ["data-streaming"] = State.IsEditorChatStreaming ? "true" : "false",
            },
            OnKeyDown = HandleKeyDown,
            Children =
            {
                header,
                contextBar,
                body,
                footer,
            },
        };
    }

    protected override bool PropsEqual(Component other) => false;

    protected override void AdoptProps(Component other)
    {
        var o = (AwEditorChatPanel)other;
        if (!ReferenceEquals(State, o.State))
        {
            _copiedTurnIndex = -1;
        }

        State = o.State;
        ResolveSelectionText = o.ResolveSelectionText;
        OnCopyText = o.OnCopyText;
        OnInsertText = o.OnInsertText;
        OnClose = o.OnClose;
        SubscribeState(State);
    }

    private Node BuildEmptyState()
    {
        var explain = AppLangResources.Get(AppLangResourceKind.EditorChatStarterExplain);
        var bugs = AppLangResources.Get(AppLangResourceKind.EditorChatStarterBugs);
        var refactor = AppLangResources.Get(AppLangResourceKind.EditorChatStarterRefactor);

        return new Div
        {
            Class = "octo-editor-chat-empty",
            Attributes = { ["data-slot"] = "editor-chat-empty" },
            Children =
            {
                new Span
                {
                    Style = "font-size: var(--arc-type-sm, 13px); font-weight: 600; color: var(--arc-foreground);",
                    Children = { new Text(AppLangResources.Get(AppLangResourceKind.EditorChatEmptyTitle)) },
                },
                new Span
                {
                    Style = "font-size: var(--arc-type-xs, 12px); color: var(--arc-text-secondary); line-height: 1.45;",
                    Children = { new Text(AppLangResources.Get(AppLangResourceKind.EditorChatEmptyHint)) },
                },
                BuildStarterButton("editor-chat-starter-explain", explain),
                BuildStarterButton("editor-chat-starter-bugs", bugs),
                BuildStarterButton("editor-chat-starter-refactor", refactor),
            },
        };
    }

    private Node BuildStarterButton(string slot, string prompt)
    {
        return new ArcButton
        {
            Variant = ButtonVariant.Secondary,
            Size = ControlSize.Small,
            OnClick = ev => TriggerStarterPrompt(prompt),
            Rest = new AttributeDictionary { ["data-slot"] = slot },
            Children = new NodeList { new Text(prompt) },
        };
    }

    private Node BuildTurnsList()
    {
        var messageNodes = new NodeList();
        for (var i = 0; i < State.EditorChatTurns.Count; i++)
        {
            var turnIndex = i;
            var turn = State.EditorChatTurns[i];
            if (string.Equals(turn.Role, "user", StringComparison.OrdinalIgnoreCase))
            {
                messageNodes.Add(new Div
                {
                    Key = $"chat-user-{turnIndex}",
                    Class = "octo-editor-chat-bubble-user",
                    Attributes = { ["data-slot"] = "editor-chat-turn-user" },
                    Children = { new Text(turn.Content) },
                });
            }
            else
            {
                messageNodes.Add(BuildAssistantTurnNode(turnIndex, turn));
            }
        }

        return new ScrollArea
        {
            Orientation = ScrollOrientation.Vertical,
            ShowFadeMask = false,
            Class = "flex-1 w-full",
            Children = new NodeList
            {
                new Div
                {
                    Class = "octo-editor-chat-messages",
                    Attributes = { ["data-slot"] = "editor-chat-turns" },
                    Children = messageNodes,
                },
            },
        };
    }

    private Node BuildAssistantTurnNode(int turnIndex, AwEditorChatTurn turn)
    {
        var cardChildren = new NodeList();
        if (string.IsNullOrEmpty(turn.Content) && turn.IsStreaming)
        {
            cardChildren.Add(new Div
            {
                Class = "octo-inline-ai-loading",
                Children =
                {
                    new ProgressRing { Indeterminate = true, Size = 12f },
                    new Span
                    {
                        Style = "font-size: var(--arc-type-xs); color: var(--arc-text-secondary);",
                        Children = { new Text(AppLangResources.Get(AppLangResourceKind.InlineAiStreaming)) },
                    },
                },
            });
        }
        else
        {
            cardChildren.Add(new Markdown
            {
                Text = turn.Content,
                Services = AwMarkdownServicesFactory.Shared,
                Class = "w-full",
            });
        }

        if (!turn.IsStreaming && !string.IsNullOrWhiteSpace(turn.Content))
        {
            var payloadToCopyOrInsert = InlineAiResponseParser.ExtractFirstCodeBlock(turn.Content) ?? turn.Content;
            var isCopied = _copiedTurnIndex == turnIndex;
            var copyLabel = AppLangResources.Get(isCopied
                ? AppLangResourceKind.InlineAiCopied
                : AppLangResourceKind.InlineAiCopy);

            cardChildren.Add(new Div
            {
                Class = "octo-editor-chat-turn-actions",
                Attributes = { ["data-slot"] = "editor-chat-turn-actions" },
                Children =
                {
                    new ArcButton
                    {
                        Variant = ButtonVariant.Ghost,
                        Size = ControlSize.Small,
                        OnClick = ev => HandleCopyTurn(turnIndex, payloadToCopyOrInsert),
                        Rest = new AttributeDictionary { ["data-slot"] = "editor-chat-copy" },
                        Children = new NodeList
                        {
                            new Icon { Document = isCopied ? ArcIcons.Check : ArcIcons.Copy, Size = "12px" },
                            new Span { Style = "margin-left: 4px;", Children = { new Text(copyLabel) } },
                        },
                    },
                    new ArcButton
                    {
                        Variant = ButtonVariant.Secondary,
                        Size = ControlSize.Small,
                        Disabled = State.IsReadOnly,
                        OnClick = ev => HandleInsertTurn(payloadToCopyOrInsert),
                        Rest = new AttributeDictionary { ["data-slot"] = "editor-chat-insert" },
                        Children = new NodeList
                        {
                            new Icon { Document = ArcIcons.Code, Size = "12px" },
                            new Span
                            {
                                Style = "margin-left: 4px;",
                                Children = { new Text(AppLangResources.Get(AppLangResourceKind.EditorChatInsertCursor)) },
                            },
                        },
                    },
                },
            });
        }

        return new Div
        {
            Key = $"chat-assistant-{turnIndex}",
            Class = "octo-editor-chat-bubble-assistant",
            Attributes =
            {
                ["data-slot"] = "editor-chat-turn-assistant",
                ["data-streaming"] = turn.IsStreaming ? "true" : "false",
            },
            Children = cardChildren,
        };
    }

    private Node BuildFooter()
    {
        var footerChildren = new NodeList();

        if (State.HasEditorChatError)
        {
            footerChildren.Add(new Div
            {
                Class = "octo-inline-ai-error",
                Attributes = { ["data-slot"] = "editor-chat-error" },
                Children =
                {
                    new Icon { Document = ArcIcons.TriangleAlert, Size = "13px" },
                    new Span
                    {
                        Style = "flex: 1; min-width: 0;",
                        Children = { new Text(State.EditorChatError!) },
                    },
                },
            });
        }

        var placeholder = AppLangResources.Format(AppLangResourceKind.EditorChatInputPlaceholder, ["Enter"]);
        footerChildren.Add(new Textarea
        {
            Value = State.EditorChatInput,
            Placeholder = placeholder,
            Rows = 3,
            Disabled = State.IsEditorChatStreaming,
            ValueChanged = v => State.EditorChatInput = v,
            Rest = new AttributeDictionary { ["data-slot"] = "editor-chat-input" },
        });

        var leftStatus = new NodeList();
        if (State.IsEditorChatStreaming)
        {
            leftStatus.Add(new Div
            {
                Class = "octo-inline-ai-loading",
                Attributes = { ["data-slot"] = "editor-chat-streaming-badge" },
                Children =
                {
                    new ProgressRing { Indeterminate = true, Size = 12f },
                    new Span
                    {
                        Style = "font-size: var(--arc-type-xs); color: var(--arc-text-secondary);",
                        Children = { new Text(AppLangResources.Get(AppLangResourceKind.InlineAiStreaming)) },
                    },
                },
            });
        }

        var rightActions = new NodeList();
        if (State.IsEditorChatStreaming)
        {
            rightActions.Add(new ArcButton
            {
                Variant = ButtonVariant.Secondary,
                Size = ControlSize.Small,
                OnClick = ev => State.CancelEditorChat(),
                Rest = new AttributeDictionary { ["data-slot"] = "editor-chat-stop" },
                Children = new NodeList { new Text(AppLangResources.Get(AppLangResourceKind.InlineAiStop)) },
            });
        }
        else
        {
            rightActions.Add(new ArcButton
            {
                Variant = ButtonVariant.Primary,
                Size = ControlSize.Small,
                Disabled = !State.CanSubmitEditorChat,
                OnClick = ev => TriggerSubmit(),
                Rest = new AttributeDictionary { ["data-slot"] = "editor-chat-send" },
                Children = new NodeList { new Text(AppLangResources.Get(AppLangResourceKind.EditorChatSend)) },
            });
        }

        footerChildren.Add(new Div
        {
            Class = "octo-editor-chat-footer-row",
            Children =
            {
                new Div
                {
                    Style = "display: flex; flex-direction: row; align-items: center; gap: 6px; min-width: 0;",
                    Children = leftStatus,
                },
                new Div
                {
                    Style = "display: flex; flex-direction: row; align-items: center; gap: 6px; flex-shrink: 0;",
                    Children = rightActions,
                },
            },
        });

        return new Div
        {
            Class = "octo-editor-chat-footer",
            Attributes = { ["data-slot"] = "editor-chat-footer" },
            Children = footerChildren,
        };
    }

    private void TriggerStarterPrompt(string prompt)
    {
        if (State.IsEditorChatStreaming || string.IsNullOrWhiteSpace(prompt))
        {
            return;
        }

        State.EditorChatInput = prompt;
        TriggerSubmit();
    }

    private void TriggerSubmit()
    {
        if (!State.CanSubmitEditorChat)
        {
            return;
        }

        if (ResolveSelectionText is not null)
        {
            State.EditorChatSelectionText = ResolveSelectionText();
        }

        _copiedTurnIndex = -1;
        _ = State.SubmitEditorChatAsync();
    }

    private void HandleCopyTurn(int turnIndex, string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        if (OnCopyText is not null)
        {
            OnCopyText(text);
        }
        else if (Root?.Input.Clipboard is { } clipboard)
        {
            _ = clipboard.SetTextAsync(text);
        }

        _copiedTurnIndex = turnIndex;
        Invalidate();
    }

    private void HandleInsertTurn(string text)
    {
        if (State.IsReadOnly || string.IsNullOrEmpty(text))
        {
            return;
        }

        if (OnInsertText is not null)
        {
            OnInsertText(text);
            return;
        }

        var separator = string.IsNullOrEmpty(State.Text) || State.Text.EndsWith('\n') ? string.Empty : "\n";
        State.ApplyEditorText(string.Concat(State.Text, separator, text));
    }

    private void HandleClose()
    {
        if (OnClose is not null)
        {
            OnClose();
        }
        else
        {
            State.IsEditorChatOpen = false;
        }
    }

    private void HandleKeyDown(KeyEvent e)
    {
        var isEscape = e.PhysicalKey == PhysicalKey.Escape
            || string.Equals(e.Key, "Escape", StringComparison.OrdinalIgnoreCase);
        if (isEscape)
        {
            if (State.IsEditorChatStreaming)
            {
                State.CancelEditorChat();
            }
            else
            {
                HandleClose();
            }

            e.PreventDefault();
            e.StopPropagation();
            return;
        }

        var isEnter = e.PhysicalKey == PhysicalKey.Enter
            || string.Equals(e.Key, "Enter", StringComparison.OrdinalIgnoreCase);
        if (!isEnter)
        {
            return;
        }

        var hasShift = (e.Modifiers & KeyModifiers.Shift) != KeyModifiers.None;
        var hasCmdOrCtrl = (e.Modifiers & (KeyModifiers.Meta | KeyModifiers.Control)) != KeyModifiers.None;
        if ((!hasShift || hasCmdOrCtrl) && State.CanSubmitEditorChat)
        {
            TriggerSubmit();
            e.PreventDefault();
            e.StopPropagation();
        }
    }

    private void HandleStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        RequestInvalidate();
    }

    private void HandleTurnsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        RequestInvalidate();
    }

    private void RequestInvalidate()
    {
        if (Root?.Host?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            dispatcher.Post(Invalidate);
            return;
        }

        Invalidate();
    }

    private void SubscribeState(AwFileTabState target)
    {
        if (ReferenceEquals(_subscribedState, target))
        {
            return;
        }

        UnsubscribeState();
        _subscribedState = target;
        _subscribedState.PropertyChanged += HandleStateChanged;
        _subscribedState.EditorChatTurns.CollectionChanged += HandleTurnsChanged;
    }

    private void UnsubscribeState()
    {
        if (_subscribedState is null)
        {
            return;
        }

        _subscribedState.PropertyChanged -= HandleStateChanged;
        _subscribedState.EditorChatTurns.CollectionChanged -= HandleTurnsChanged;
        _subscribedState = null;
    }
}
