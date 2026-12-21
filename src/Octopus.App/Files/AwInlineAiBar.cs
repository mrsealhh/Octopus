using System.ComponentModel;
using System.Globalization;
using AwA.Arc;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.App.Localization;
using Octopus.Git;
using ArcButton = AwA.Arc.Button;
using ArcInput = AwA.Arc.Input;
using Component = AwAUI.UI.Component;

namespace Octopus.App.Files;

/// <summary>
/// Inline AI command bar (<c>Cmd+K</c> / <c>Ctrl+K</c>) rendered above <see cref="AwFileTabView"/>'s code editor:
/// segmented Edit/Ask mode toggle, prompt input (Enter submits, Esc cancels/closes), loading progress indicator,
/// streaming response or proposed-edit diff preview, and Accept / Retry / Discard actions.
/// </summary>
public sealed class AwInlineAiBar : Component
{
    private const int MaxPreviewDiffLines = 64;

    private AwFileTabState? _subscribedState;

    public AwFileTabState State { get; set; } = new(AwFileLocation.Of("untitled.txt"));

    public Func<string?>? ResolveSelectionText { get; set; }

    public Action? OnAcceptEdit { get; set; }

    public Action<string, string>? OnContinueInChat { get; set; }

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

        var isAskMode = string.Equals(State.InlineAiMode, "ask", StringComparison.OrdinalIgnoreCase);
        var isEditMode = !isAskMode;
        var hasPrompt = !string.IsNullOrWhiteSpace(State.InlineAiPrompt);
        var hasProposedEdit = State.InlineAiProposedContent is not null;
        var hasResponse = !string.IsNullOrWhiteSpace(State.InlineAiResponse);
        var hasError = !string.IsNullOrWhiteSpace(State.InlineAiError);

        var modeToggle = new Div
        {
            Class = "octo-inline-ai-segmented",
            Attributes = { ["data-slot"] = "file-inline-ai-mode" },
            Children =
            {
                new Div
                {
                    Class = isEditMode ? "octo-inline-ai-seg-item active" : "octo-inline-ai-seg-item",
                    Attributes = { ["data-slot"] = "file-inline-ai-mode-edit" },
                    OnClick = _ =>
                    {
                        if (!State.IsInlineAiBusy)
                        {
                            State.InlineAiMode = "edit";
                        }
                    },
                    Children = { new Text(AppLangResources.Get(AppLangResourceKind.InlineAiModeEdit)) },
                },
                new Div
                {
                    Class = isAskMode ? "octo-inline-ai-seg-item active" : "octo-inline-ai-seg-item",
                    Attributes = { ["data-slot"] = "file-inline-ai-mode-ask" },
                    OnClick = _ =>
                    {
                        if (!State.IsInlineAiBusy)
                        {
                            State.InlineAiMode = "ask";
                        }
                    },
                    Children = { new Text(AppLangResources.Get(AppLangResourceKind.InlineAiModeAsk)) },
                },
            },
        };

        var topRowChildren = new NodeList
        {
            new Icon { Document = ArcIcons.Sparkles, Size = "14px" },
            modeToggle,
            new ArcInput
            {
                Size = ControlSize.Small,
                Class = "flex-1",
                Value = State.InlineAiPrompt,
                Disabled = State.IsInlineAiBusy,
                Placeholder = AppLangResources.Get(isEditMode
                    ? AppLangResourceKind.InlineAiEditPlaceholder
                    : AppLangResourceKind.InlineAiAskPlaceholder),
                ValueChanged = v => State.InlineAiPrompt = v,
                OnSubmit = _ => TriggerSubmit(),
                Rest = new AttributeDictionary { ["data-slot"] = "file-inline-ai-input" },
            },
        };

        if (State.IsInlineAiBusy)
        {
            topRowChildren.Add(new Div
            {
                Class = "octo-inline-ai-loading",
                Attributes = { ["data-slot"] = "file-inline-ai-loading" },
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

            topRowChildren.Add(new ArcButton
            {
                Variant = ButtonVariant.Secondary,
                Size = ControlSize.Small,
                OnClick = _ => State.CancelInlineAi(),
                Rest = new AttributeDictionary { ["data-slot"] = "file-inline-ai-cancel" },
                Children = new NodeList { new Text(AppLangResources.Get(AppLangResourceKind.InlineAiStop)) },
            });
        }
        else
        {
            topRowChildren.Add(new ArcButton
            {
                Variant = ButtonVariant.Primary,
                Size = ControlSize.Small,
                Disabled = !hasPrompt,
                OnClick = _ => TriggerSubmit(),
                Rest = new AttributeDictionary { ["data-slot"] = "file-inline-ai-submit" },
                Children = new NodeList
                {
                    new Text(AppLangResources.Get(isEditMode
                        ? AppLangResourceKind.InlineAiSubmit
                        : AppLangResourceKind.InlineAiAskSubmit)),
                },
            });
        }

        topRowChildren.Add(new ArcButton
        {
            Variant = ButtonVariant.Ghost,
            Size = ControlSize.Small,
            OnClick = _ => State.CloseInlineAi(),
            Rest = new AttributeDictionary
            {
                ["data-slot"] = "file-inline-ai-close",
                ["aria-label"] = AppLangResources.Get(AppLangResourceKind.InlineAiDiscard),
            },
            Children = new NodeList { new Icon { Document = ArcIcons.X, Size = "13px" } },
        });

        var rootChildren = new NodeList
        {
            new Div
            {
                Class = "octo-inline-ai-top",
                Children = topRowChildren,
            },
        };

        if (hasError)
        {
            rootChildren.Add(new Div
            {
                Class = "octo-inline-ai-error",
                Attributes = { ["data-slot"] = "file-inline-ai-error" },
                Children =
                {
                    new Icon { Document = ArcIcons.TriangleAlert, Size = "13px" },
                    new Span
                    {
                        Style = "flex: 1; min-width: 0;",
                        Children = { new Text(State.InlineAiError!) },
                    },
                },
            });
        }

        if (hasProposedEdit || hasResponse)
        {
            rootChildren.Add(BuildResultPanel(hasProposedEdit, hasResponse, hasPrompt));
        }

        return new Div
        {
            Class = "octo-inline-ai-bar",
            Attributes =
            {
                ["data-slot"] = "file-inline-ai-bar",
                ["data-mode"] = isAskMode ? "ask" : "edit",
                ["data-busy"] = State.IsInlineAiBusy ? "true" : "false",
            },
            OnKeyDown = HandleKeyDown,
            Children = rootChildren,
        };
    }

    protected override bool PropsEqual(Component other) => false;

    protected override void AdoptProps(Component other)
    {
        var o = (AwInlineAiBar)other;
        State = o.State;
        ResolveSelectionText = o.ResolveSelectionText;
        OnAcceptEdit = o.OnAcceptEdit;
        OnContinueInChat = o.OnContinueInChat;
        SubscribeState(State);
    }

    private Node BuildResultPanel(bool hasProposedEdit, bool hasResponse, bool hasPrompt)
    {
        var panelChildren = new NodeList();
        var headerLeft = new NodeList
        {
            new Span
            {
                Style = "font-size: var(--arc-type-xs); font-weight: 600; color: var(--arc-foreground);",
                Children =
                {
                    new Text(AppLangResources.Get(hasProposedEdit
                        ? AppLangResourceKind.InlineAiReviewTitle
                        : AppLangResourceKind.InlineAiAnswerTitle)),
                },
            },
        };

        var diffLines = new NodeList();
        if (hasProposedEdit && State.InlineAiProposedContent is { } proposed)
        {
            var (addedCount, removedCount, previewNodes) = BuildDiffPreview(State.Text, proposed);
            headerLeft.Add(new Badge
            {
                Variant = BadgeVariant.Success,
                Children = new NodeList { new Text(string.Create(CultureInfo.InvariantCulture, $"+{addedCount}")) },
            });
            headerLeft.Add(new Badge
            {
                Variant = BadgeVariant.Danger,
                Children = new NodeList { new Text(string.Create(CultureInfo.InvariantCulture, $"-{removedCount}")) },
            });
            foreach (var previewNode in previewNodes)
            {
                diffLines.Add(previewNode);
            }
        }

        var actionButtons = new NodeList();
        if (hasProposedEdit)
        {
            actionButtons.Add(new ArcButton
            {
                Variant = ButtonVariant.Primary,
                Size = ControlSize.Small,
                Disabled = State.IsInlineAiBusy || State.IsReadOnly,
                OnClick = _ => HandleAccept(),
                Rest = new AttributeDictionary
                {
                    ["data-slot"] = "file-inline-ai-accept",
                    ["title"] = AppLangResources.Get(AppLangResourceKind.InlineAiAcceptTip),
                },
                Children = new NodeList { new Text(AppLangResources.Get(AppLangResourceKind.InlineAiAccept)) },
            });
        }

        actionButtons.Add(new ArcButton
        {
            Variant = ButtonVariant.Secondary,
            Size = ControlSize.Small,
            Disabled = State.IsInlineAiBusy || !hasPrompt,
            OnClick = _ => TriggerSubmit(),
            Rest = new AttributeDictionary { ["data-slot"] = "file-inline-ai-retry" },
            Children = new NodeList { new Text(AppLangResources.Get(AppLangResourceKind.InlineAiRetry)) },
        });

        actionButtons.Add(new ArcButton
        {
            Variant = ButtonVariant.Ghost,
            Size = ControlSize.Small,
            OnClick = _ => State.CloseInlineAi(),
            Rest = new AttributeDictionary { ["data-slot"] = "file-inline-ai-discard" },
            Children = new NodeList { new Text(AppLangResources.Get(AppLangResourceKind.InlineAiDiscard)) },
        });

        if (OnContinueInChat is not null && (hasResponse || hasPrompt))
        {
            actionButtons.Add(new ArcButton
            {
                Variant = ButtonVariant.Ghost,
                Size = ControlSize.Small,
                OnClick = _ => HandleContinueInChat(),
                Rest = new AttributeDictionary { ["data-slot"] = "file-inline-ai-continue-chat" },
                Children = new NodeList { new Text(AppLangResources.Get(AppLangResourceKind.InlineAiContinueInChat)) },
            });
        }

        panelChildren.Add(new Div
        {
            Class = "octo-inline-ai-actions",
            Attributes = { ["data-slot"] = "file-inline-ai-actions" },
            Children =
            {
                new Div
                {
                    Style = "display: flex; flex-direction: row; align-items: center; gap: 6px; min-width: 0;",
                    Children = headerLeft,
                },
                new Div
                {
                    Style = "display: flex; flex-direction: row; align-items: center; gap: 6px; flex-shrink: 0;",
                    Children = actionButtons,
                },
            },
        });

        if (hasResponse)
        {
            panelChildren.Add(new Div
            {
                Class = "octo-inline-ai-response",
                Attributes = { ["data-slot"] = "file-inline-ai-response" },
                Children = { new Text(State.InlineAiResponse!) },
            });
        }

        if (diffLines.Count > 0)
        {
            panelChildren.Add(new Div
            {
                Class = "octo-inline-ai-diff-preview",
                Attributes = { ["data-slot"] = "file-inline-ai-diff-preview" },
                Children = diffLines,
            });
        }

        return new Div
        {
            Class = "octo-inline-ai-result",
            Children = panelChildren,
        };
    }

    private void TriggerSubmit()
    {
        if (State.IsInlineAiBusy || string.IsNullOrWhiteSpace(State.InlineAiPrompt))
        {
            return;
        }

        var selectedText = ResolveSelectionText?.Invoke();
        _ = State.SubmitInlineAiAsync(selectedText);
    }

    private void HandleAccept()
    {
        if (State.IsInlineAiBusy || State.InlineAiProposedContent is null)
        {
            return;
        }

        if (OnAcceptEdit is not null)
        {
            OnAcceptEdit();
        }
        else
        {
            _ = State.AcceptInlineAiEdit();
        }
    }

    private void HandleContinueInChat()
    {
        var context = !string.IsNullOrWhiteSpace(State.InlineAiResponse)
            ? State.InlineAiResponse!
            : (ResolveSelectionText?.Invoke() ?? State.Text);
        OnContinueInChat?.Invoke(State.Location.DisplayPath, context);
    }

    private void HandleKeyDown(KeyEvent e)
    {
        var isEscape = e.PhysicalKey == PhysicalKey.Escape
            || string.Equals(e.Key, "Escape", StringComparison.OrdinalIgnoreCase);
        if (isEscape)
        {
            if (State.IsInlineAiBusy)
            {
                State.CancelInlineAi();
            }
            else
            {
                State.CloseInlineAi();
            }

            e.PreventDefault();
            e.StopPropagation();
            return;
        }

        var isEnter = e.PhysicalKey == PhysicalKey.Enter
            || string.Equals(e.Key, "Enter", StringComparison.OrdinalIgnoreCase);
        var hasCmdOrCtrl = (e.Modifiers & (KeyModifiers.Meta | KeyModifiers.Control)) != KeyModifiers.None;
        if (isEnter && hasCmdOrCtrl && State.InlineAiProposedContent is not null && !State.IsInlineAiBusy)
        {
            HandleAccept();
            e.PreventDefault();
            e.StopPropagation();
        }
    }

    private void HandleStateChanged(object? sender, PropertyChangedEventArgs e)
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

    private static (int Added, int Removed, List<Node> PreviewNodes) BuildDiffPreview(string currentText, string proposedText)
    {
        var hunks = GitLineDiff.ComputeHunks(currentText ?? string.Empty, proposedText ?? string.Empty, includeRemovedLines: true);
        var newLines = SplitLines(proposedText);
        var added = 0;
        var removed = 0;
        var nodes = new List<Node>();
        var truncated = false;

        foreach (var hunk in hunks)
        {
            switch (hunk.Kind)
            {
                case GitLineHunkKind.Added:
                    added += hunk.EndLine - hunk.StartLine + 1;
                    break;
                case GitLineHunkKind.Deleted:
                    removed += hunk.OldEndLine - hunk.OldStartLine + 1;
                    break;
                case GitLineHunkKind.Modified:
                    added += hunk.EndLine - hunk.StartLine + 1;
                    removed += hunk.OldEndLine - hunk.OldStartLine + 1;
                    break;
            }

            if (truncated)
            {
                continue;
            }

            if (hunk.RemovedLines is { Count: > 0 })
            {
                foreach (var oldLine in hunk.RemovedLines)
                {
                    if (nodes.Count >= MaxPreviewDiffLines)
                    {
                        truncated = true;
                        break;
                    }

                    nodes.Add(new Div
                    {
                        Class = "octo-inline-ai-diff-line removed",
                        Children = { new Text("- " + oldLine) },
                    });
                }
            }

            if (!truncated && hunk.Kind is GitLineHunkKind.Added or GitLineHunkKind.Modified)
            {
                var startIdx = Math.Max(0, hunk.StartLine - 1);
                var endIdx = Math.Min(newLines.Length - 1, hunk.EndLine - 1);
                for (var idx = startIdx; idx <= endIdx; idx++)
                {
                    if (nodes.Count >= MaxPreviewDiffLines)
                    {
                        truncated = true;
                        break;
                    }

                    nodes.Add(new Div
                    {
                        Class = "octo-inline-ai-diff-line added",
                        Children = { new Text("+ " + newLines[idx]) },
                    });
                }
            }
        }

        if (truncated)
        {
            nodes.Add(new Div
            {
                Class = "octo-inline-ai-diff-line muted",
                Children = { new Text("… (additional diff lines omitted)") },
            });
        }
        else if (nodes.Count == 0)
        {
            nodes.Add(new Div
            {
                Class = "octo-inline-ai-diff-line muted",
                Children = { new Text("No textual changes proposed.") },
            });
        }

        return (added, removed, nodes);
    }

    private static string[] SplitLines(string? text) =>
        string.IsNullOrEmpty(text)
            ? []
            : text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
}
