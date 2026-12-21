using AwA.Arc;
using AwAUI.UI;
using Octopus.App.Localization;
using ArcButton = AwA.Arc.Button;

namespace Octopus.App.Files;

/// <summary>
/// Arc-styled header strip displayed above <see cref="AwFileTabView"/>, <see cref="AwDiffTabView"/>, and
/// <see cref="Plugins.AwPluginCustomEditorView"/>: breadcrumb path, remote/SSH refresh (#390), line/column
/// jump, unsaved/read-only badges, save/copy/reveal actions, and remote conflict banner.
/// </summary>
public sealed class AwFileHeaderBar : Component
{
    public string Folder { get; set; } = string.Empty;

    public string FileName { get; set; } = string.Empty;

    public string? FullPath { get; set; }

    public bool IsRemoteFile { get; set; }

    public bool IsRefreshing { get; set; }

    public bool IsReadOnly { get; set; }

    public string? ReadOnlyReason { get; set; }

    public bool SuppressReadOnlyBanner { get; set; }

    public bool HasUnsavedChanges { get; set; }

    public bool CanSave { get; set; }

    public string? CursorStatusText { get; set; }

    public string? MetaText { get; set; }

    public bool ShowHtmlPreviewButton { get; set; }

    public bool ShowInlineAiButton { get; set; }

    public bool IsInlineAiOpen { get; set; }

    public bool ShowEditorChatButton { get; set; }

    public bool IsEditorChatOpen { get; set; }

    public bool ShowSendToAgentButton { get; set; }

    public bool ShowFindButton { get; set; }

    public bool ShowReplaceButton { get; set; }

    public bool ShowMinimapButton { get; set; }

    public bool ShowMinimap { get; set; }

    public bool ShowGoToLineButton { get; set; }

    public bool ShowWrapButton { get; set; }

    public bool WordWrap { get; set; }

    public bool HasRemoteConflict { get; set; }

    public string? RemoteConflictMessage { get; set; }

    public bool HasDiskChanged { get; set; }

    public string? DiskConflictMessage { get; set; }

    public string? SaveError { get; set; }

    public IReadOnlyList<Node>? TrailingNodes { get; set; }

    public IReadOnlyList<Node>? PluginHeaderActions { get; set; }

    public Action? OnRefreshRemote { get; set; }

    public Action? OnSave { get; set; }

    public Action? OnToggleInlineAi { get; set; }

    public Action? OnToggleEditorChat { get; set; }

    public Action? OnSendToAgent { get; set; }

    public Action? OnFind { get; set; }

    public Action? OnReplace { get; set; }

    public Action? OnToggleMinimap { get; set; }

    public Action? OnGoToLine { get; set; }

    public Action? OnToggleWrap { get; set; }

    public Action? OnPreviewHtml { get; set; }

    public Action? OnCopyPath { get; set; }

    public Action? OnOpenExternal { get; set; }

    public Action? OnReveal { get; set; }

    public Action? OnReloadFromRemoteConflict { get; set; }

    public Action? OnReloadFromDiskConflict { get; set; }

    public Action? OnKeepMineOnConflict { get; set; }

    protected override Node Build()
    {
        var rightItems = new NodeList();

        if (PluginHeaderActions is { Count: > 0 })
        {
            var slotContainer = new Div
            {
                Attributes = { ["data-slot"] = "file.header.actions" },
                Style = "display: flex; flex-direction: row; align-items: center; gap: 4px; margin-right: 6px;",
            };
            foreach (var action in PluginHeaderActions)
            {
                slotContainer.Children.Add(action);
            }

            rightItems.Add(slotContainer);
        }

        if (TrailingNodes is { Count: > 0 })
        {
            foreach (var node in TrailingNodes)
            {
                rightItems.Add(node);
            }
        }

        if (!string.IsNullOrWhiteSpace(CursorStatusText))
        {
            rightItems.Add(new Text(CursorStatusText)
            {
                Key = "cursor-status",
            });
        }

        if (!string.IsNullOrWhiteSpace(MetaText))
        {
            rightItems.Add(new Span
            {
                Style = "color: var(--arc-text-muted); font-size: var(--arc-type-xs);",
                Children = { new Text(MetaText) },
            });
        }

        if (IsReadOnly)
        {
            rightItems.Add(new Badge
            {
                Variant = BadgeVariant.Outline,
                Rest = new AttributeDictionary { ["data-slot"] = "file-readonly-badge" },
                Children = new NodeList { new Text(AppLangResources.Get(AppLangResourceKind.MdReadOnlyTitle)) },
            });
        }

        if (HasUnsavedChanges)
        {
            rightItems.Add(new Div
            {
                Attributes = { ["data-slot"] = "file-unsaved-badge" },
                Children =
                {
                    new Badge
                    {
                        Variant = BadgeVariant.Warning,
                        Children = new NodeList { new Text(AppLangResources.Get(AppLangResourceKind.MdUnsaved)) },
                    },
                },
            });
        }

        if (ShowHtmlPreviewButton && OnPreviewHtml is not null)
        {
            rightItems.Add(new ArcButton
            {
                Variant = ButtonVariant.Secondary,
                Size = ControlSize.Small,
                OnClick = _ => OnPreviewHtml?.Invoke(),
                Rest = new AttributeDictionary { ["data-slot"] = "file-html-preview-btn" },
                Children = new NodeList
                {
                    new Icon { Document = ArcIcons.Globe, Size = "13px" },
                    new Span { Style = "margin-left: 4px;", Children = { new Text(AppLangResources.Get(AppLangResourceKind.WebPreviewHtmlButton)) } },
                },
            });
        }

        if (CanSave && OnSave is not null)
        {
            rightItems.Add(new ArcButton
            {
                Variant = ButtonVariant.Ghost,
                Size = ControlSize.Small,
                OnClick = _ => OnSave?.Invoke(),
                Rest = new AttributeDictionary
                {
                    ["data-slot"] = "file-save-btn",
                    ["aria-label"] = AppLangResources.Get(AppLangResourceKind.MdSave),
                },
                Children = new NodeList { new Icon { Document = ArcIcons.Check, Size = "14px" } },
            });
        }

        if (ShowInlineAiButton && OnToggleInlineAi is not null)
        {
            rightItems.Add(new ArcButton
            {
                Variant = IsInlineAiOpen ? ButtonVariant.Secondary : ButtonVariant.Ghost,
                Size = ControlSize.Small,
                OnClick = _ => OnToggleInlineAi?.Invoke(),
                Rest = new AttributeDictionary
                {
                    ["data-slot"] = "file-inline-ai-btn",
                    ["aria-label"] = AppLangResources.Get(AppLangResourceKind.InlineAiTooltip),
                    ["title"] = AppLangResources.Get(AppLangResourceKind.InlineAiTooltip),
                },
                Children = new NodeList
                {
                    new Icon { Document = ArcIcons.Sparkles, Size = "13px" },
                    new Span { Style = "margin-left: 4px; font-size: var(--arc-type-xs);", Children = { new Text("⌘K") } },
                },
            });
        }

        if (ShowEditorChatButton && OnToggleEditorChat is not null)
        {
            rightItems.Add(new ArcButton
            {
                Variant = IsEditorChatOpen ? ButtonVariant.Secondary : ButtonVariant.Ghost,
                Size = ControlSize.Small,
                OnClick = _ => OnToggleEditorChat?.Invoke(),
                Rest = new AttributeDictionary
                {
                    ["data-slot"] = "file-editor-chat-btn",
                    ["aria-label"] = AppLangResources.Get(AppLangResourceKind.EditorChatTooltip),
                    ["title"] = AppLangResources.Get(AppLangResourceKind.EditorChatTooltip),
                },
                Children = new NodeList
                {
                    new Icon { Document = ArcIcons.MessageSquare, Size = "13px" },
                    new Span
                    {
                        Style = "margin-left: 4px; font-size: var(--arc-type-xs);",
                        Children = { new Text(AppLangResources.Get(AppLangResourceKind.EditorChatTitle)) },
                    },
                },
            });
        }

        if (ShowSendToAgentButton && OnSendToAgent is not null)
        {
            rightItems.Add(new ArcButton
            {
                Variant = ButtonVariant.Ghost,
                Size = ControlSize.Small,
                OnClick = _ => OnSendToAgent?.Invoke(),
                Rest = new AttributeDictionary
                {
                    ["data-slot"] = "file-send-to-agent-btn",
                    ["aria-label"] = AppLangResources.Get(AppLangResourceKind.InlineAiContinueInChat),
                    ["title"] = AppLangResources.Get(AppLangResourceKind.InlineAiContinueInChat),
                },
                Children = new NodeList
                {
                    new Icon { Document = ArcIcons.MessageSquare, Size = "13px" },
                },
            });
        }

        if (ShowFindButton && OnFind is not null)
        {
            rightItems.Add(new ArcButton
            {
                Variant = ButtonVariant.Ghost,
                Size = ControlSize.Small,
                OnClick = _ => OnFind?.Invoke(),
                Rest = new AttributeDictionary
                {
                    ["data-slot"] = "file-find-btn",
                    ["aria-label"] = "Find (⌘F)",
                    ["title"] = "Find (⌘F)",
                },
                Children = new NodeList { new Icon { Document = ArcIcons.Search, Size = "14px" } },
            });
        }

        if (ShowReplaceButton && OnReplace is not null)
        {
            rightItems.Add(new ArcButton
            {
                Variant = ButtonVariant.Ghost,
                Size = ControlSize.Small,
                Disabled = IsReadOnly,
                OnClick = _ => OnReplace?.Invoke(),
                Rest = new AttributeDictionary
                {
                    ["data-slot"] = "file-replace-btn",
                    ["aria-label"] = "Replace (⌘⌥F)",
                    ["title"] = "Replace (⌘⌥F)",
                },
                Children = new NodeList { new Icon { Document = ArcIcons.Replace, Size = "14px" } },
            });
        }

        if (ShowMinimapButton && OnToggleMinimap is not null)
        {
            rightItems.Add(new ArcButton
            {
                Variant = ShowMinimap ? ButtonVariant.Secondary : ButtonVariant.Ghost,
                Size = ControlSize.Small,
                OnClick = _ => OnToggleMinimap?.Invoke(),
                Rest = new AttributeDictionary
                {
                    ["data-slot"] = "file-minimap-btn",
                    ["aria-label"] = "Toggle Minimap",
                    ["title"] = "Toggle Minimap",
                },
                Children = new NodeList { new Icon { Document = ArcIcons.PanelRight, Size = "14px" } },
            });
        }

        if (ShowGoToLineButton && OnGoToLine is not null)
        {
            rightItems.Add(new ArcButton
            {
                Variant = ButtonVariant.Ghost,
                Size = ControlSize.Small,
                OnClick = _ => OnGoToLine?.Invoke(),
                Rest = new AttributeDictionary { ["data-slot"] = "file-goto-line-btn" },
                Children = new NodeList { new Icon { Document = ArcIcons.Hash, Size = "14px" } },
            });
        }

        if (ShowWrapButton && OnToggleWrap is not null)
        {
            rightItems.Add(new ArcButton
            {
                Variant = WordWrap ? ButtonVariant.Secondary : ButtonVariant.Ghost,
                Size = ControlSize.Small,
                OnClick = _ => OnToggleWrap?.Invoke(),
                Rest = new AttributeDictionary
                {
                    ["data-slot"] = "file-wrap-btn",
                    ["aria-label"] = AppLangResources.Get(AppLangResourceKind.FileWrapLines),
                },
                Children = new NodeList { new Icon { Document = ArcIcons.Rows2, Size = "14px" } },
            });
        }

        if (IsRemoteFile)
        {
            rightItems.Add(new Div
            {
                Attributes = { ["data-slot"] = "file-header-refresh" },
                Children =
                {
                    new ArcButton
                    {
                        Variant = ButtonVariant.Ghost,
                        Size = ControlSize.Small,
                        IsLoading = IsRefreshing,
                        Disabled = IsRefreshing || OnRefreshRemote is null,
                        OnClick = _ => OnRefreshRemote?.Invoke(),
                        Rest = new AttributeDictionary
                        {
                            ["aria-label"] = AppLangResources.Get(AppLangResourceKind.FileRefreshRemote),
                        },
                        Children = new NodeList { new Icon { Document = ArcIcons.RefreshCw, Size = "14px" } },
                    },
                },
            });
        }

        if (OnCopyPath is not null)
        {
            rightItems.Add(new ArcButton
            {
                Variant = ButtonVariant.Ghost,
                Size = ControlSize.Small,
                OnClick = _ => OnCopyPath?.Invoke(),
                Rest = new AttributeDictionary
                {
                    ["data-slot"] = "file-copy-path-btn",
                    ["aria-label"] = AppLangResources.Get(AppLangResourceKind.ExplorerCopyPath),
                },
                Children = new NodeList { new Icon { Document = ArcIcons.Copy, Size = "14px" } },
            });
        }

        if (OnOpenExternal is not null)
        {
            rightItems.Add(new ArcButton
            {
                Variant = ButtonVariant.Ghost,
                Size = ControlSize.Small,
                OnClick = _ => OnOpenExternal?.Invoke(),
                Rest = new AttributeDictionary
                {
                    ["data-slot"] = "file-open-external-btn",
                    ["aria-label"] = AppLangResources.Get(AppLangResourceKind.ExplorerOpenExternal),
                },
                Children = new NodeList { new Icon { Document = ArcIcons.ExternalLink, Size = "14px" } },
            });
        }

        if (OnReveal is not null)
        {
            rightItems.Add(new ArcButton
            {
                Variant = ButtonVariant.Ghost,
                Size = ControlSize.Small,
                OnClick = _ => OnReveal?.Invoke(),
                Rest = new AttributeDictionary
                {
                    ["data-slot"] = "file-reveal-btn",
                    ["aria-label"] = AppLangResources.Get(AppLangResourceKind.RevealInFileManager),
                },
                Children = new NodeList { new Icon { Document = ArcIcons.FolderOpen, Size = "14px" } },
            });
        }

        var breadcrumb = new Div
        {
            Attributes = { ["data-slot"] = "file-header-breadcrumb" },
            Style = "display: flex; flex-direction: row; align-items: center; min-width: 0; overflow: hidden; gap: 4px;",
            Children =
            {
                new Span
                {
                    Style = "color: var(--arc-text-muted); font-size: var(--arc-type-sm);",
                    Children = { new Text(Folder) },
                },
                new Span
                {
                    Style = "color: var(--arc-foreground); font-size: var(--arc-type-sm); font-weight: 600;",
                    Children = { new Text(FileName) },
                },
            },
        };

        var topRow = new Div
        {
            Attributes = { ["data-slot"] = "file-header-bar" },
            Style = "display: flex; flex-direction: row; align-items: center; justify-content: space-between; "
                + "min-height: 34px; padding: 0 10px; background-color: var(--arc-background); "
                + "border-bottom: 1px solid var(--arc-border-subtle); gap: 8px;",
            Children =
            {
                breadcrumb,
                new Div
                {
                    Style = "display: flex; flex-direction: row; align-items: center; gap: 4px; flex-shrink: 0;",
                    Children = rightItems,
                },
            },
        };

        var root = new Div
        {
            Style = "display: flex; flex-direction: column; width: 100%;",
            Children = { topRow },
        };

        if (IsReadOnly && !SuppressReadOnlyBanner && !string.IsNullOrWhiteSpace(ReadOnlyReason))
        {
            root.Children.Add(new Div
            {
                Style = "padding: 6px 12px 0 12px;",
                Children =
                {
                    new Alert
                    {
                        Tone = AlertTone.Info,
                        Title = AppLangResources.Get(AppLangResourceKind.MdReadOnlyTitle),
                        Description = ReadOnlyReason,
                        Rest = new AttributeDictionary { ["data-slot"] = "file-readonly-banner" },
                    },
                },
            });
        }

        if (HasRemoteConflict)
        {
            root.Children.Add(new Div
            {
                Attributes = { ["data-slot"] = "remote-conflict-banner" },
                Style = "padding: 6px 12px 0 12px;",
                Children =
                {
                    new Alert
                    {
                        Tone = AlertTone.Warning,
                        Title = AppLangResources.Get(AppLangResourceKind.MdDiskChangedTitle),
                        Description = RemoteConflictMessage ?? AppLangResources.Get(AppLangResourceKind.MdDiskChangedBody),
                        Children = new NodeList
                        {
                            new Div
                            {
                                Style = "display: flex; flex-direction: row; gap: 8px; margin-top: 6px;",
                                Children =
                                {
                                    new ArcButton
                                    {
                                        Variant = ButtonVariant.Secondary,
                                        Size = ControlSize.Small,
                                        OnClick = _ => OnReloadFromRemoteConflict?.Invoke(),
                                        Rest = new AttributeDictionary { ["data-slot"] = "remote-conflict-reload" },
                                        Children = new NodeList { new Text(AppLangResources.Get(AppLangResourceKind.MdReloadDiscard)) },
                                    },
                                    new ArcButton
                                    {
                                        Variant = ButtonVariant.Secondary,
                                        Size = ControlSize.Small,
                                        OnClick = _ => OnKeepMineOnConflict?.Invoke(),
                                        Rest = new AttributeDictionary { ["data-slot"] = "remote-conflict-keep-mine" },
                                        Children = new NodeList { new Text(AppLangResources.Get(AppLangResourceKind.MdKeepMine)) },
                                    },
                                },
                            },
                        },
                    },
                },
            });
        }
        else if (HasDiskChanged)
        {
            root.Children.Add(new Div
            {
                Attributes = { ["data-slot"] = "disk-conflict-banner" },
                Style = "padding: 6px 12px 0 12px;",
                Children =
                {
                    new Alert
                    {
                        Tone = AlertTone.Warning,
                        Title = AppLangResources.Get(AppLangResourceKind.MdDiskChangedTitle),
                        Description = DiskConflictMessage ?? AppLangResources.Get(AppLangResourceKind.MdDiskChangedBody),
                        Children = new NodeList
                        {
                            new Div
                            {
                                Style = "display: flex; flex-direction: row; gap: 8px; margin-top: 6px;",
                                Children =
                                {
                                    new ArcButton
                                    {
                                        Variant = ButtonVariant.Secondary,
                                        Size = ControlSize.Small,
                                        OnClick = _ => (OnReloadFromDiskConflict ?? OnReloadFromRemoteConflict)?.Invoke(),
                                        Rest = new AttributeDictionary { ["data-slot"] = "disk-conflict-reload" },
                                        Children = new NodeList { new Text(AppLangResources.Get(AppLangResourceKind.MdReloadDiscard)) },
                                    },
                                    new ArcButton
                                    {
                                        Variant = ButtonVariant.Secondary,
                                        Size = ControlSize.Small,
                                        OnClick = _ => OnKeepMineOnConflict?.Invoke(),
                                        Rest = new AttributeDictionary { ["data-slot"] = "disk-conflict-keep-mine" },
                                        Children = new NodeList { new Text(AppLangResources.Get(AppLangResourceKind.MdKeepMine)) },
                                    },
                                },
                            },
                        },
                    },
                },
            });
        }

        if (!string.IsNullOrWhiteSpace(SaveError))
        {
            root.Children.Add(new Div
            {
                Style = "padding: 6px 12px 0 12px;",
                Children =
                {
                    new Alert
                    {
                        Tone = AlertTone.Danger,
                        Title = AppLangResources.Get(AppLangResourceKind.MdSaveFailedTitle),
                        Description = SaveError,
                        Rest = new AttributeDictionary { ["data-slot"] = "file-save-error-banner" },
                    },
                },
            });
        }

        return root;
    }

    protected override bool PropsEqual(Component other) => false;

    protected override void AdoptProps(Component other)
    {
        var o = (AwFileHeaderBar)other;
        Folder = o.Folder;
        FileName = o.FileName;
        FullPath = o.FullPath;
        IsRemoteFile = o.IsRemoteFile;
        IsRefreshing = o.IsRefreshing;
        IsReadOnly = o.IsReadOnly;
        ReadOnlyReason = o.ReadOnlyReason;
        SuppressReadOnlyBanner = o.SuppressReadOnlyBanner;
        HasUnsavedChanges = o.HasUnsavedChanges;
        CanSave = o.CanSave;
        CursorStatusText = o.CursorStatusText;
        MetaText = o.MetaText;
        ShowHtmlPreviewButton = o.ShowHtmlPreviewButton;
        ShowInlineAiButton = o.ShowInlineAiButton;
        IsInlineAiOpen = o.IsInlineAiOpen;
        ShowEditorChatButton = o.ShowEditorChatButton;
        IsEditorChatOpen = o.IsEditorChatOpen;
        ShowSendToAgentButton = o.ShowSendToAgentButton;
        ShowFindButton = o.ShowFindButton;
        ShowReplaceButton = o.ShowReplaceButton;
        ShowMinimapButton = o.ShowMinimapButton;
        ShowMinimap = o.ShowMinimap;
        ShowGoToLineButton = o.ShowGoToLineButton;
        ShowWrapButton = o.ShowWrapButton;
        WordWrap = o.WordWrap;
        HasRemoteConflict = o.HasRemoteConflict;
        RemoteConflictMessage = o.RemoteConflictMessage;
        HasDiskChanged = o.HasDiskChanged;
        DiskConflictMessage = o.DiskConflictMessage;
        SaveError = o.SaveError;
        TrailingNodes = o.TrailingNodes;
        PluginHeaderActions = o.PluginHeaderActions;
        OnRefreshRemote = o.OnRefreshRemote;
        OnSave = o.OnSave;
        OnToggleInlineAi = o.OnToggleInlineAi;
        OnToggleEditorChat = o.OnToggleEditorChat;
        OnSendToAgent = o.OnSendToAgent;
        OnFind = o.OnFind;
        OnReplace = o.OnReplace;
        OnToggleMinimap = o.OnToggleMinimap;
        OnGoToLine = o.OnGoToLine;
        OnToggleWrap = o.OnToggleWrap;
        OnPreviewHtml = o.OnPreviewHtml;
        OnCopyPath = o.OnCopyPath;
        OnOpenExternal = o.OnOpenExternal;
        OnReveal = o.OnReveal;
        OnReloadFromRemoteConflict = o.OnReloadFromRemoteConflict;
        OnReloadFromDiskConflict = o.OnReloadFromDiskConflict;
        OnKeepMineOnConflict = o.OnKeepMineOnConflict;
    }
}
