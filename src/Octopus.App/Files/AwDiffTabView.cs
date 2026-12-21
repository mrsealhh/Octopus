using System.ComponentModel;
using System.Globalization;
using AwA.Arc;
using AwAUI.UI;
using Octopus.App.Localization;
using ArcButton = AwA.Arc.Button;
using ArcInput = AwA.Arc.Input;
using Component = AwAUI.UI.Component;

namespace Octopus.App.Files;

/// <summary>
/// Arc-styled diff tab built on <see cref="DiffEditor"/> supporting side-by-side / inline toggle,
/// word wrap toggle, previous / next hunk navigation, block revert, 3-way merge conflict resolution,
/// Inline AI diff review bar, and PR review annotation drawer.
/// </summary>
public sealed class AwDiffTabView : Component
{
    private AwDiffTabState? _subscribedState;
    private DiffEditor? _diffEditor;

    public AwDiffTabState State { get; set; } = new(AwFileLocation.Of("diff.txt"), string.Empty, string.Empty);

    public IReadOnlyList<Node>? PluginHeaderActions { get; set; }

    public Action<DiffEditor>? OnDiffEditorReady { get; set; }

    public Action? OnSaveAndMarkResolved { get; set; }

    public Action? OnCopyPath { get; set; }

    public Action? OnOpenExternal { get; set; }

    public Action? OnReveal { get; set; }

    /// <summary>Live <see cref="DiffEditor"/> once mounted and ready.</summary>
    public DiffEditor? ActiveDiffEditor => _diffEditor;

    public bool GoToNextDiff() => _diffEditor?.GoToNextDiff() ?? false;

    public bool GoToPreviousDiff() => _diffEditor?.GoToPreviousDiff() ?? false;

    public bool RevertChange(int? modifiedLineNumber = null) => _diffEditor?.RevertChange(modifiedLineNumber) ?? false;

    /// <summary>
    /// Returns the active 1-based cursor line from the live diff editor, falling back to
    /// <see cref="AwDiffTabState.ActiveCursorLine"/>.
    /// </summary>
    public int GetActiveCursorLine()
    {
        if (_diffEditor is { IsMounted: true } diffEditor)
        {
            var resolved = ResolveActiveCursorLineFromEditor(diffEditor);
            if (resolved is { } line && line > 0)
            {
                State.ActiveCursorLine = line;
                return line;
            }
        }

        return Math.Max(1, State.ActiveCursorLine);
    }

    protected override void OnMount()
    {
        AwFileStyles.EnsureRegistered();
        SubscribeState(State);
    }

    protected override void OnUnmount()
    {
        UnsubscribeState();
        _diffEditor = null;
    }

    protected override Node Build()
    {
        AwFileStyles.EnsureRegistered();
        SubscribeState(State);

        var trailing = new List<Node>
        {
            new Badge
            {
                Variant = BadgeVariant.Success,
                Rest = new AttributeDictionary { ["data-slot"] = "diff-added-badge" },
                Children = new NodeList { new Text(State.AddedText) },
            },
            new Badge
            {
                Variant = BadgeVariant.Danger,
                Rest = new AttributeDictionary { ["data-slot"] = "diff-removed-badge" },
                Children = new NodeList { new Text(State.RemovedText) },
            },
            new ArcButton
            {
                Variant = State.RenderSideBySide ? ButtonVariant.Secondary : ButtonVariant.Ghost,
                Size = ControlSize.Small,
                OnClick = _ => State.RenderSideBySide = !State.RenderSideBySide,
                Rest = new AttributeDictionary
                {
                    ["data-slot"] = "diff-side-by-side-btn",
                    ["aria-label"] = AppLangResources.Get(AppLangResourceKind.DiffSideBySide),
                },
                Children = new NodeList { new Icon { Document = ArcIcons.Columns2, Size = "14px" } },
            },
            new ArcButton
            {
                Variant = State.HideUnchangedRegions ? ButtonVariant.Secondary : ButtonVariant.Ghost,
                Size = ControlSize.Small,
                OnClick = _ => State.HideUnchangedRegions = !State.HideUnchangedRegions,
                Rest = new AttributeDictionary
                {
                    ["data-slot"] = "diff-hide-unchanged-btn",
                    ["aria-label"] = AppLangResources.Get(AppLangResourceKind.DiffHideUnchanged),
                },
                Children = new NodeList { new Icon { Document = ArcIcons.ChevronsDownUp, Size = "14px" } },
            },
            new ArcButton
            {
                Variant = State.WordWrap ? ButtonVariant.Secondary : ButtonVariant.Ghost,
                Size = ControlSize.Small,
                OnClick = _ => State.WordWrap = !State.WordWrap,
                Rest = new AttributeDictionary
                {
                    ["data-slot"] = "diff-wrap-btn",
                    ["aria-label"] = AppLangResources.Get(AppLangResourceKind.FileWrapLines),
                    ["title"] = AppLangResources.Get(AppLangResourceKind.FileWrapLines),
                },
                Children = new NodeList { new Icon { Document = ArcIcons.Rows2, Size = "14px" } },
            },
            new ArcButton
            {
                Variant = ButtonVariant.Ghost,
                Size = ControlSize.Small,
                OnClick = _ => GoToPreviousDiff(),
                Rest = new AttributeDictionary { ["data-slot"] = "diff-prev-btn", ["aria-label"] = "Previous change" },
                Children = new NodeList { new Icon { Document = ArcIcons.ArrowUp, Size = "14px" } },
            },
            new ArcButton
            {
                Variant = ButtonVariant.Ghost,
                Size = ControlSize.Small,
                OnClick = _ => GoToNextDiff(),
                Rest = new AttributeDictionary { ["data-slot"] = "diff-next-btn", ["aria-label"] = "Next change" },
                Children = new NodeList { new Icon { Document = ArcIcons.ArrowDown, Size = "14px" } },
            },
            new ArcButton
            {
                Variant = ButtonVariant.Ghost,
                Size = ControlSize.Small,
                Disabled = State.IsReadOnly,
                OnClick = _ => RevertChange(),
                Rest = new AttributeDictionary { ["data-slot"] = "diff-revert-btn", ["aria-label"] = "Revert change" },
                Children = new NodeList { new Icon { Document = ArcIcons.Undo2, Size = "14px" } },
            },
        };

        if (State.HasActivePrReview)
        {
            trailing.Add(new ArcButton
            {
                Variant = State.IsPrReviewOpen ? ButtonVariant.Primary : ButtonVariant.Secondary,
                Size = ControlSize.Small,
                OnClick = _ => State.IsPrReviewOpen = !State.IsPrReviewOpen,
                Rest = new AttributeDictionary { ["data-slot"] = "diff-pr-review-toggle" },
                Children = new NodeList
                {
                    new Icon { Document = ArcIcons.MessageSquare, Size = "13px" },
                    new Span { Style = "margin-left: 4px;", Children = { new Text(State.PrReviewTitle) } },
                },
            });
        }

        var header = new AwFileHeaderBar
        {
            Folder = State.Location.Folder,
            FileName = State.Location.Label,
            FullPath = State.Location.DisplayPath,
            HasUnsavedChanges = State.HasUnsavedChanges,
            CanSave = State.CanSave,
            IsReadOnly = State.IsReadOnly,
            SaveError = State.SaveError,
            TrailingNodes = trailing,
            PluginHeaderActions = PluginHeaderActions,
            OnSave = () => _ = State.SaveAsync(),
            OnCopyPath = OnCopyPath,
            OnOpenExternal = OnOpenExternal,
            OnReveal = OnReveal,
        };

        var root = new Div
        {
            Attributes =
            {
                ["data-slot"] = "diff-tab-view",
                ["data-diff-mode"] = State.RenderSideBySide ? "side-by-side" : "inline",
                ["data-word-wrap"] = State.WordWrap ? "true" : "false",
            },
            Style = "display: flex; flex-direction: column; width: 100%; height: 100%; "
                + "background-color: var(--arc-background); min-height: 0;",
            Children = { header },
        };

        if (State.HasMergeConflicts || State.IsConflictMode)
        {
            root.Children.Add(BuildMergeConflictBar());
        }

        if (State.ShowInlineAiReviewBar)
        {
            root.Children.Add(BuildInlineAiReviewBar());
        }

        var diffEditor = new DiffEditor
        {
            OriginalText = State.OriginalText,
            ModifiedText = State.ModifiedText,
            LanguageId = State.LanguageId,
            RenderSideBySide = State.RenderSideBySide,
            HideUnchangedRegions = State.HideUnchangedRegions,
            IsReadOnly = State.IsReadOnly,
            FontSize = State.FontSize,
            Class = "h-full w-full",
            InlineStyle = "flex: 1; min-height: 0; width: 100%; height: 100%;",
            OnReady = HandleDiffReady,
            OnModifiedTextChanged = State.UpdateModifiedText,
        };

        var workspaceRow = new Div
        {
            Style = "display: flex; flex-direction: row; flex: 1; min-height: 0; width: 100%;",
            Children =
            {
                new Div
                {
                    Attributes = { ["data-slot"] = "diff-editor-host" },
                    Style = "display: flex; flex: 1; min-width: 0; min-height: 0;",
                    Children = { diffEditor },
                },
            },
        };

        if (State.IsPrReviewOpen)
        {
            workspaceRow.Children.Add(BuildPrReviewDrawer());
        }

        root.Children.Add(workspaceRow);
        return root;
    }

    protected override bool PropsEqual(Component other) =>
        other is AwDiffTabView o
        && ReferenceEquals(State, o.State)
        && ReferenceEquals(PluginHeaderActions, o.PluginHeaderActions);

    protected override void AdoptProps(Component other)
    {
        var o = (AwDiffTabView)other;
        State = o.State;
        PluginHeaderActions = o.PluginHeaderActions;
        OnDiffEditorReady = o.OnDiffEditorReady;
        OnSaveAndMarkResolved = o.OnSaveAndMarkResolved;
        OnCopyPath = o.OnCopyPath;
        OnOpenExternal = o.OnOpenExternal;
        OnReveal = o.OnReveal;
        SubscribeState(State);
    }

    private Node BuildMergeConflictBar()
    {
        var remainingCount = State.MergeConflictHunks.Count;
        var badgeText = remainingCount == 1
            ? "1 conflict"
            : string.Create(CultureInfo.InvariantCulture, $"{remainingCount} conflicts");
        var statusText = remainingCount > 0
            ? "3-way merge conflict resolution"
            : "All conflict markers cleared. Click Save & Mark Resolved.";

        var topRow = new Div
        {
            Class = "octo-merge-conflict-top",
            Children =
            {
                new Div
                {
                    Style = "display: flex; flex-direction: row; align-items: center; gap: 8px; min-width: 0;",
                    Children =
                    {
                        new Icon { Document = ArcIcons.TriangleAlert, Size = "14px" },
                        new Badge
                        {
                            Variant = remainingCount > 0 ? BadgeVariant.Warning : BadgeVariant.Success,
                            Rest = new AttributeDictionary { ["data-slot"] = "merge-conflict-count-badge" },
                            Children = new NodeList { new Text(badgeText) },
                        },
                        new Span
                        {
                            Style = "font-size: var(--arc-type-xs); color: var(--arc-text-secondary);",
                            Children = { new Text(statusText) },
                        },
                    },
                },
                new Div
                {
                    Style = "display: flex; flex-direction: row; align-items: center; gap: 6px; flex-wrap: wrap;",
                    Children =
                    {
                        new ArcButton
                        {
                            Variant = ButtonVariant.Secondary,
                            Size = ControlSize.Small,
                            Disabled = !State.HasMergeConflicts,
                            OnClick = _ => State.AcceptAllOurs(),
                            Rest = new AttributeDictionary { ["data-slot"] = "merge-accept-all-ours" },
                            Children = new NodeList { new Text("Accept All Ours") },
                        },
                        new ArcButton
                        {
                            Variant = ButtonVariant.Secondary,
                            Size = ControlSize.Small,
                            Disabled = !State.HasMergeConflicts,
                            OnClick = _ => State.AcceptAllTheirs(),
                            Rest = new AttributeDictionary { ["data-slot"] = "merge-accept-all-theirs" },
                            Children = new NodeList { new Text("Accept All Theirs") },
                        },
                        new ArcButton
                        {
                            Variant = ButtonVariant.Primary,
                            Size = ControlSize.Small,
                            Disabled = State.HasMergeConflicts,
                            OnClick = ev => { _ = HandleSaveAndMarkResolvedAsync(); },
                            Rest = new AttributeDictionary { ["data-slot"] = "merge-save-resolved" },
                            Children = new NodeList { new Text("Save & Mark Resolved") },
                        },
                    },
                },
            },
        };

        var container = new Div
        {
            Attributes = { ["data-slot"] = "merge-conflict-bar" },
            Class = "octo-merge-conflict-bar",
            Children = { topRow },
        };

        if (State.HasMergeConflicts)
        {
            var hunkList = new Div
            {
                Attributes = { ["data-slot"] = "merge-conflict-hunk-list" },
                Class = "octo-merge-hunk-list",
            };

            for (var i = 0; i < State.MergeConflictHunks.Count; i++)
            {
                var hunkIndex = i;
                var hunk = State.MergeConflictHunks[i];
                var title = string.Create(
                    CultureInfo.InvariantCulture,
                    $"Conflict #{hunkIndex + 1} (L{hunk.StartLine}-{hunk.EndLine})");
                var preview = $"{hunk.OursLabel}: {PreviewFirstLine(hunk.OursLines)}  |  {hunk.TheirsLabel}: {PreviewFirstLine(hunk.TheirsLines)}";

                hunkList.Children.Add(new Div
                {
                    Key = string.Create(CultureInfo.InvariantCulture, $"conflict-hunk-{hunk.StartLine}-{hunk.EndLine}"),
                    Attributes = { ["data-slot"] = "merge-conflict-hunk" },
                    Class = "octo-merge-hunk-card",
                    Children =
                    {
                        new Div
                        {
                            Style = "display: flex; flex-direction: column; gap: 2px; min-width: 0; flex: 1;",
                            Children =
                            {
                                new Span
                                {
                                    Style = "font-size: var(--arc-type-xs); font-weight: 600; color: var(--arc-foreground);",
                                    Children = { new Text(title) },
                                },
                                new Span
                                {
                                    Style = "font-size: var(--arc-type-xs); color: var(--arc-text-secondary); "
                                        + "overflow: hidden; text-overflow: ellipsis; white-space: nowrap;",
                                    Children = { new Text(preview) },
                                },
                            },
                        },
                        new Div
                        {
                            Style = "display: flex; flex-direction: row; align-items: center; gap: 4px; flex-shrink: 0;",
                            Children =
                            {
                                new ArcButton
                                {
                                    Variant = ButtonVariant.Secondary,
                                    Size = ControlSize.Small,
                                    OnClick = _ => State.ResolveConflictHunk(hunkIndex, AwMergeConflictResolution.Ours),
                                    Rest = new AttributeDictionary { ["data-slot"] = "merge-hunk-ours" },
                                    Children = new NodeList { new Text("Accept Ours") },
                                },
                                new ArcButton
                                {
                                    Variant = ButtonVariant.Secondary,
                                    Size = ControlSize.Small,
                                    OnClick = _ => State.ResolveConflictHunk(hunkIndex, AwMergeConflictResolution.Theirs),
                                    Rest = new AttributeDictionary { ["data-slot"] = "merge-hunk-theirs" },
                                    Children = new NodeList { new Text("Accept Theirs") },
                                },
                                new ArcButton
                                {
                                    Variant = ButtonVariant.Ghost,
                                    Size = ControlSize.Small,
                                    OnClick = _ => State.ResolveConflictHunk(hunkIndex, AwMergeConflictResolution.Both),
                                    Rest = new AttributeDictionary { ["data-slot"] = "merge-hunk-both" },
                                    Children = new NodeList { new Text("Accept Both") },
                                },
                            },
                        },
                    },
                });
            }

            container.Children.Add(hunkList);
        }

        return container;
    }

    private Node BuildInlineAiReviewBar()
    {
        var left = new Div
        {
            Style = "display: flex; flex-direction: row; align-items: center; gap: 8px;",
            Children =
            {
                new Icon { Document = ArcIcons.Sparkles, Size = "14px" },
                new Span
                {
                    Style = "font-size: var(--arc-type-sm); font-weight: 600;",
                    Children = { new Text(AppLangResources.Get(AppLangResourceKind.InlineAiReviewTitle)) },
                },
            },
        };

        if (!string.IsNullOrWhiteSpace(State.InlineAiPromptSummary))
        {
            left.Children.Add(new Span
            {
                Style = "font-size: var(--arc-type-xs); color: var(--arc-text-secondary);",
                Children = { new Text(State.InlineAiPromptSummary) },
            });
        }

        if (State.IsInlineAiStreaming)
        {
            left.Children.Add(new Badge
            {
                Variant = BadgeVariant.Accent,
                Children = new NodeList { new Text(AppLangResources.Get(AppLangResourceKind.InlineAiStreaming)) },
            });
        }

        return new Div
        {
            Attributes = { ["data-slot"] = "inline-ai-diff-bar" },
            Style = "display: flex; flex-direction: row; align-items: center; justify-content: space-between; "
                + "padding: 8px 12px; background-color: var(--arc-surface-muted); "
                + "border-bottom: 1px solid var(--arc-border-subtle); gap: 8px;",
            Children =
            {
                left,
                new Div
                {
                    Style = "display: flex; flex-direction: row; align-items: center; gap: 6px;",
                    Children =
                    {
                        new ArcButton
                        {
                            Variant = ButtonVariant.Primary,
                            Size = ControlSize.Small,
                            Disabled = State.IsInlineAiStreaming,
                            OnClick = _ => State.OnAcceptInlineAi?.Invoke(),
                            Rest = new AttributeDictionary { ["data-slot"] = "inline-ai-accept" },
                            Children = new NodeList { new Text(AppLangResources.Get(AppLangResourceKind.InlineAiAccept)) },
                        },
                        new ArcButton
                        {
                            Variant = ButtonVariant.Secondary,
                            Size = ControlSize.Small,
                            Disabled = State.IsInlineAiStreaming,
                            OnClick = _ => State.OnRetryInlineAi?.Invoke(),
                            Rest = new AttributeDictionary { ["data-slot"] = "inline-ai-retry" },
                            Children = new NodeList { new Text(AppLangResources.Get(AppLangResourceKind.InlineAiRetry)) },
                        },
                        new ArcButton
                        {
                            Variant = ButtonVariant.Ghost,
                            Size = ControlSize.Small,
                            OnClick = _ => State.OnDiscardInlineAi?.Invoke(),
                            Rest = new AttributeDictionary { ["data-slot"] = "inline-ai-discard" },
                            Children = new NodeList { new Text(AppLangResources.Get(AppLangResourceKind.InlineAiDiscard)) },
                        },
                    },
                },
            },
        };
    }

    private Node BuildPrReviewDrawer()
    {
        var commentNodes = new NodeList();
        foreach (var comment in State.ReviewComments)
        {
            var headerRow = new Div
            {
                Style = "display: flex; flex-direction: row; align-items: center; justify-content: space-between; gap: 6px;",
                Children =
                {
                    new Span
                    {
                        Style = "font-size: var(--arc-type-xs); font-weight: 600;",
                        Children = { new Text(comment.Author) },
                    },
                    new Badge
                    {
                        Variant = BadgeVariant.Accent,
                        Children = new NodeList { new Text(comment.Location) },
                    },
                },
            };

            if (comment.IsPending)
            {
                var commentId = comment.Id;
                headerRow.Children.Add(new ArcButton
                {
                    Variant = ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    OnClick = _ => State.RemovePendingReviewComment(commentId),
                    Children = new NodeList { new Icon { Document = ArcIcons.X, Size = "12px" } },
                });
            }

            commentNodes.Add(new Div
            {
                Key = comment.Id,
                Attributes = { ["data-slot"] = "pr-review-comment" },
                Style = "display: flex; flex-direction: column; gap: 4px; padding: 8px; "
                    + "border-radius: var(--arc-radius-control); background-color: var(--arc-surface-muted); "
                    + "border: 1px solid var(--arc-border-subtle);",
                Children =
                {
                    headerRow,
                    new Span
                    {
                        Style = "font-size: var(--arc-type-sm);",
                        Children = { new Text(comment.Body) },
                    },
                },
            });
        }

        var composer = new Div
        {
            Style = "display: flex; flex-direction: column; gap: 6px; padding-top: 8px; "
                + "border-top: 1px solid var(--arc-border-subtle);",
            Children =
            {
                new Div
                {
                    Style = "display: flex; flex-direction: row; align-items: center; gap: 6px;",
                    Children =
                    {
                        new ArcInput
                        {
                            Size = ControlSize.Small,
                            Class = "flex-1",
                            Value = State.NewCommentLineText,
                            Placeholder = "Line (optional)",
                            ValueChanged = v => State.NewCommentLineText = v,
                            Rest = new AttributeDictionary { ["data-slot"] = "pr-review-line-input" },
                        },
                        new ArcButton
                        {
                            Variant = ButtonVariant.Ghost,
                            Size = ControlSize.Small,
                            OnClick = _ => UseActiveCursorLine(),
                            Rest = new AttributeDictionary
                            {
                                ["data-slot"] = "pr-review-use-cursor-line",
                                ["title"] = "Use active cursor line",
                            },
                            Children = new NodeList { new Text("Use cursor line") },
                        },
                    },
                },
                new Textarea
                {
                    Value = State.NewCommentBody,
                    Placeholder = "Add review comment...",
                    Rows = 3,
                    ValueChanged = v => State.NewCommentBody = v,
                },
                new ArcButton
                {
                    Variant = ButtonVariant.Secondary,
                    Size = ControlSize.Small,
                    OnClick = _ => State.AddPendingReviewComment(),
                    Rest = new AttributeDictionary { ["data-slot"] = "pr-add-comment-btn" },
                    Children = new NodeList { new Text("Add Pending Comment") },
                },
                new ArcInput
                {
                    Size = ControlSize.Small,
                    Value = State.ReviewSummaryBody,
                    Placeholder = "Review summary",
                    ValueChanged = v => State.ReviewSummaryBody = v,
                },
                new Div
                {
                    Style = "display: flex; flex-direction: row; gap: 6px; flex-wrap: wrap;",
                    Children =
                    {
                        new ArcButton
                        {
                            Variant = ButtonVariant.Primary,
                            Size = ControlSize.Small,
                            Disabled = State.IsSubmittingPrReview,
                            OnClick = ev => { _ = State.SubmitPrReviewAsync(AwPrReviewVerdict.Approve); },
                            Rest = new AttributeDictionary { ["data-slot"] = "pr-submit-approve" },
                            Children = new NodeList { new Text("Approve") },
                        },
                        new ArcButton
                        {
                            Variant = ButtonVariant.Secondary,
                            Size = ControlSize.Small,
                            Disabled = State.IsSubmittingPrReview,
                            OnClick = ev => { _ = State.SubmitPrReviewAsync(AwPrReviewVerdict.RequestChanges); },
                            Rest = new AttributeDictionary { ["data-slot"] = "pr-submit-request-changes" },
                            Children = new NodeList { new Text("Request Changes") },
                        },
                        new ArcButton
                        {
                            Variant = ButtonVariant.Ghost,
                            Size = ControlSize.Small,
                            Disabled = State.IsSubmittingPrReview,
                            OnClick = ev => { _ = State.SubmitPrReviewAsync(AwPrReviewVerdict.Comment); },
                            Rest = new AttributeDictionary { ["data-slot"] = "pr-submit-comment" },
                            Children = new NodeList { new Text("Comment") },
                        },
                    },
                },
            },
        };

        if (!string.IsNullOrWhiteSpace(State.PrReviewFeedback))
        {
            composer.Children.Add(new Span
            {
                Style = "font-size: var(--arc-type-xs); color: var(--arc-text-secondary);",
                Children = { new Text(State.PrReviewFeedback) },
            });
        }

        return new Div
        {
            Attributes = { ["data-slot"] = "pr-review-drawer" },
            Style = "display: flex; flex-direction: column; width: 320px; padding: 10px; gap: 8px; "
                + "background-color: var(--arc-surface); border-left: 1px solid var(--arc-border-subtle);",
            Children =
            {
                new Span
                {
                    Style = "font-weight: 600; font-size: var(--arc-type-sm);",
                    Children = { new Text(State.PrReviewTitle) },
                },
                new ScrollArea
                {
                    Orientation = ScrollOrientation.Vertical,
                    ShowFadeMask = false,
                    Class = "flex-1",
                    Children = new NodeList
                    {
                        new Div
                        {
                            Style = "display: flex; flex-direction: column; gap: 6px;",
                            Children = commentNodes,
                        },
                    },
                },
                composer,
            },
        };
    }

    private async Task HandleSaveAndMarkResolvedAsync()
    {
        var succeeded = await State.SaveAndMarkResolvedAsync();
        if (succeeded)
        {
            OnSaveAndMarkResolved?.Invoke();
        }
    }

    private void HandleDiffReady(DiffEditor editor)
    {
        _diffEditor = editor;
        OnDiffEditorReady?.Invoke(editor);
    }

    private void UseActiveCursorLine()
    {
        var line = GetActiveCursorLine();
        State.NewCommentLineText = line.ToString(CultureInfo.InvariantCulture);
    }

    private static int? ResolveActiveCursorLineFromEditor(DiffEditor diffEditor)
    {
        var roots = diffEditor.GetRootElements();
        if (roots.Count == 0)
        {
            return null;
        }

        var stack = new Stack<Element>();
        for (var i = roots.Count - 1; i >= 0; i--)
        {
            stack.Push(roots[i]);
        }

        var seen = new HashSet<CodeEditor>();
        CodeEditor? fallbackEditor = null;
        CodeEditor? focusedEditor = null;

        while (stack.Count > 0)
        {
            var element = stack.Pop();
            if (element.Owner is CodeEditor codeEditor && seen.Add(codeEditor))
            {
                fallbackEditor = codeEditor;
                if (codeEditor.HasTextFocus)
                {
                    focusedEditor = codeEditor;
                }
            }

            var children = element.Children;
            for (var i = children.Count - 1; i >= 0; i--)
            {
                stack.Push(children[i]);
            }
        }

        var target = focusedEditor ?? fallbackEditor;
        return target?.GetPosition()?.LineNumber;
    }

    private void HandleStatePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (Root?.Host?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            dispatcher.Post(Invalidate);
            return;
        }

        Invalidate();
    }

    private void SubscribeState(AwDiffTabState target)
    {
        if (ReferenceEquals(_subscribedState, target))
        {
            return;
        }

        UnsubscribeState();
        _subscribedState = target;
        _subscribedState.PropertyChanged += HandleStatePropertyChanged;
    }

    private void UnsubscribeState()
    {
        if (_subscribedState is null)
        {
            return;
        }

        _subscribedState.PropertyChanged -= HandleStatePropertyChanged;
        _subscribedState = null;
    }

    private static string PreviewFirstLine(IReadOnlyList<string> lines)
    {
        if (lines.Count == 0)
        {
            return "(empty)";
        }

        var first = lines[0].Trim();
        if (first.Length == 0)
        {
            return "(blank)";
        }

        return first.Length > 48 ? first[..48] + "…" : first;
    }
}
