using System.ComponentModel;
using System.Globalization;
using System.Text;
using AwA.Arc;
using AwA.Arc.Editor;
using AwAUI;
using AwAUI.Media;
using AwAUI.Platform;
using AwAUI.Svg;
using AwAUI.UI;
using Octopus.App.AgentGui;
using Octopus.App.Files.Documents;
using Octopus.App.Localization;
using ArcButton = AwA.Arc.Button;
using ArcInput = AwA.Arc.Input;
using Component = AwAUI.UI.Component;
using MediaAudio = AwAUI.Media.Audio;
using MediaVideo = AwAUI.Media.Video;

namespace Octopus.App.Files;

/// <summary>
/// Full AwAUI file tab component dispatching by <see cref="AwFileKind"/>:
/// <see cref="CodeEditor"/> (syntax highlighting, git-gutter, find/replace, minimap, LSP),
/// <see cref="Markdown"/> (StreamMark + Mermaid + RaTeX + relative local images),
/// raster <see cref="Image"/> / <see cref="SvgDocument"/> preview with pan/zoom and checkerboard backdrop,
/// and responsive <see cref="MediaVideo"/> / <see cref="MediaAudio"/> playback.
/// </summary>
public sealed class AwFileTabView : Component
{
    private AwFileTabState? _subscribedState;
    private CodeEditor? _codeEditor;
    private MediaVideo? _videoPlayer;
    private bool _syncingEditorText;
    private bool _hydratingMetadata;
    private byte[]? _cachedImageBytes;
    private string? _cachedImagePath;
    private ImageSource? _cachedImageSource;
    private string? _cachedSvgText;
    private string? _cachedSvgPath;
    private ImageSource? _cachedSvgSource;
    private string? _cachedSvgError;
    private string? _probedMediaFilePath;
    private float _panX;
    private float _panY;
    private bool _isPanning;
    private Point _panStartPoint;
    private float _panStartX;
    private float _panStartY;

    public AwFileTabState State { get; set; } = new(AwFileLocation.Of("untitled.txt"));

    public IReadOnlyList<Node>? PluginHeaderActions { get; set; }

    public IReadOnlyList<Node>? PluginBannerNodes { get; set; }

    public Action<CodeEditor>? OnCodeEditorReady { get; set; }

    public Action? OnPreviewHtml { get; set; }

    public Action? OnCopyPath { get; set; }

    public Action? OnOpenExternal { get; set; }

    public Action? OnReveal { get; set; }

    /// <summary>Invoked when the user sends the active selection (or file content) to the agent chat composer.</summary>
    public Action<string, string>? OnSendSelectionToAgent { get; set; }

    /// <summary>Optional clipboard writer used by <see cref="AwEditorChatPanel"/> copy buttons.</summary>
    public Action<string>? OnCopyText { get; set; }

    public float VideoViewportWidth { get; set; } = 720f;

    public float VideoViewportHeight { get; set; } = 420f;

    /// <summary>Live <see cref="CodeEditor"/> instance once mounted and ready (null when not in code editing mode).</summary>
    public CodeEditor? ActiveCodeEditor => _codeEditor;

    /// <summary>Live <see cref="MediaVideo"/> instance when rendering a video file.</summary>
    public MediaVideo? ActiveVideoPlayer => _videoPlayer;

    /// <summary>Current horizontal pan offset (px) for the image/SVG viewer.</summary>
    public float PanX => _panX;

    /// <summary>Current vertical pan offset (px) for the image/SVG viewer.</summary>
    public float PanY => _panY;

    /// <summary>Opens the Monaco Find widget in the active <see cref="CodeEditor"/>.</summary>
    public bool TriggerFind() => _codeEditor?.ShowFind() ?? false;

    /// <summary>Opens the Monaco Find &amp; Replace widget in the active <see cref="CodeEditor"/>.</summary>
    public bool TriggerReplace() => _codeEditor?.ShowFindReplace() ?? false;

    /// <summary>Resets image/SVG pan offsets back to center.</summary>
    public void ResetMediaPan()
    {
        if (_panX == 0f && _panY == 0f && !_isPanning)
        {
            return;
        }

        _panX = 0f;
        _panY = 0f;
        _isPanning = false;
        Invalidate();
    }

    protected override void OnMount()
    {
        AwFileStyles.EnsureRegistered();
        SubscribeState(State);
        AttachStateDispatcherAndWatch(State);
    }

    protected override void OnUnmount()
    {
        UnsubscribeState();
        _codeEditor = null;
        _videoPlayer = null;
        _cachedImageBytes = null;
        _cachedImagePath = null;
        _cachedImageSource = null;
        _cachedSvgText = null;
        _cachedSvgPath = null;
        _cachedSvgSource = null;
        _cachedSvgError = null;
        _probedMediaFilePath = null;
        _isPanning = false;
    }

    protected override Node Build()
    {
        AwFileStyles.EnsureRegistered();
        SubscribeState(State);
        PrimeMediaMetadata();

        var isCodeMode = State.IsCodeEditorActive && !State.HasNotice;
        if (!isCodeMode)
        {
            _codeEditor = null;
        }

        var hasEncodingBanner = State.HasEncodingWarning || State.CanConvertToUtf8;
        var trailing = BuildKindTrailingControls();

        var header = new AwFileHeaderBar
        {
            Folder = State.Location.Folder,
            FileName = State.Location.Label,
            FullPath = State.Location.DisplayPath,
            IsRemoteFile = State.IsRemoteFile,
            IsRefreshing = State.IsRefreshing,
            IsReadOnly = State.IsReadOnly,
            ReadOnlyReason = State.ReadOnlyReason,
            SuppressReadOnlyBanner = hasEncodingBanner,
            HasUnsavedChanges = State.HasUnsavedChanges,
            CanSave = State.CanSave,
            CursorStatusText = isCodeMode ? State.CursorStatusText : null,
            MetaText = BuildMetaText(),
            ShowHtmlPreviewButton = State.ShowHtmlPreviewButton,
            ShowInlineAiButton = isCodeMode,
            IsInlineAiOpen = State.IsInlineAiOpen,
            ShowEditorChatButton = isCodeMode,
            IsEditorChatOpen = State.IsEditorChatOpen,
            ShowSendToAgentButton = isCodeMode,
            ShowFindButton = isCodeMode,
            ShowReplaceButton = isCodeMode,
            ShowMinimapButton = isCodeMode,
            ShowMinimap = State.ShowMinimap,
            ShowGoToLineButton = isCodeMode,
            ShowWrapButton = isCodeMode,
            WordWrap = State.WordWrap,
            HasRemoteConflict = State.HasRemoteConflict,
            RemoteConflictMessage = State.RemoteConflictMessage,
            HasDiskChanged = State.HasDiskChanged,
            DiskConflictMessage = State.DiskConflictMessage,
            SaveError = State.SaveError,
            TrailingNodes = trailing,
            PluginHeaderActions = PluginHeaderActions,
            OnRefreshRemote = () => _ = State.RefreshRemoteAsync(),
            OnSave = () => _ = State.SaveAsync(),
            OnToggleInlineAi = ToggleInlineAi,
            OnToggleEditorChat = ToggleEditorChat,
            OnSendToAgent = HandleSendSelectionToAgent,
            OnFind = () => _ = TriggerFind(),
            OnReplace = () => _ = TriggerReplace(),
            OnToggleMinimap = ToggleMinimap,
            OnGoToLine = ToggleGoToLine,
            OnToggleWrap = ToggleWordWrap,
            OnPreviewHtml = OnPreviewHtml,
            OnCopyPath = OnCopyPath,
            OnOpenExternal = OnOpenExternal,
            OnReveal = OnReveal,
            OnReloadFromRemoteConflict = HandleReloadFromRemoteConflict,
            OnReloadFromDiskConflict = HandleReloadFromDiskConflict,
            OnKeepMineOnConflict = () => State.KeepMineOnConflict(),
        };

        var root = new Div
        {
            TabIndex = -1,
            Attributes =
            {
                ["data-slot"] = "file-tab-view",
                ["data-file-kind"] = State.Kind.ToString().ToLowerInvariant(),
                ["data-language"] = State.LanguageId,
            },
            Style = "display: flex; flex-direction: column; width: 100%; height: 100%; "
                + "background-color: var(--arc-background); min-height: 0; outline: none;",
            OnKeyDown = HandleRootKeyDown,
            Children = { header },
        };

        if (PluginBannerNodes is { Count: > 0 })
        {
            var bannerSlot = new Div
            {
                Attributes = { ["data-slot"] = "editor.banner" },
                Style = "display: flex; flex-direction: column; gap: 4px; padding: 6px 12px 0 12px;",
            };
            foreach (var banner in PluginBannerNodes)
            {
                bannerSlot.Children.Add(banner);
            }

            root.Children.Add(bannerSlot);
        }

        if (hasEncodingBanner)
        {
            root.Children.Add(BuildEncodingBanner());
        }

        if (State.IsGoToLineOpen && State.IsCodeEditorActive)
        {
            root.Children.Add(BuildGoToLineBar());
        }

        if (State.IsInlineAiOpen && isCodeMode)
        {
            root.Children.Add(new AwInlineAiBar
            {
                State = State,
                ResolveSelectionText = TryGetSelectedEditorText,
                OnAcceptEdit = HandleAcceptInlineAiEdit,
                OnContinueInChat = OnSendSelectionToAgent,
            });
        }

        if (isCodeMode && (State.HasGhostCompletion || State.IsGhostCompletionLoading))
        {
            root.Children.Add(BuildGhostCompletionBar());
        }

        var body = State.HasNotice
            ? BuildNoticeBody(State.Notice!)
            : State.Kind switch
            {
                AwFileKind.Code => BuildCodeBody(),
                AwFileKind.Markdown => BuildMarkdownBody(),
                AwFileKind.Image => BuildImageBody(),
                AwFileKind.Svg => BuildSvgBody(),
                AwFileKind.Video => BuildVideoBody(),
                AwFileKind.Audio => BuildAudioBody(),
                _ => BuildCodeBody(),
            };

        if (isCodeMode && State.IsEditorChatOpen)
        {
            root.Children.Add(new Div
            {
                Class = "octo-file-editor-split",
                Attributes = { ["data-slot"] = "file-tab-body" },
                Children =
                {
                    new Div
                    {
                        Style = "display: flex; flex-direction: column; flex: 1; min-width: 0; min-height: 0;",
                        Children = { body },
                    },
                    new AwEditorChatPanel
                    {
                        State = State,
                        ResolveSelectionText = TryGetSelectedEditorText,
                        OnCopyText = HandleCopyText,
                        OnInsertText = HandleInsertTextIntoEditor,
                        OnClose = () => State.IsEditorChatOpen = false,
                    },
                },
            });
        }
        else
        {
            root.Children.Add(new Div
            {
                Attributes = { ["data-slot"] = "file-tab-body" },
                Style = "display: flex; flex-direction: column; flex: 1; min-height: 0; width: 100%;",
                Children = { body },
            });
        }

        return root;
    }

    protected override bool PropsEqual(Component other) =>
        other is AwFileTabView o
        && ReferenceEquals(State, o.State)
        && ReferenceEquals(PluginHeaderActions, o.PluginHeaderActions)
        && ReferenceEquals(PluginBannerNodes, o.PluginBannerNodes)
        && VideoViewportWidth.Equals(o.VideoViewportWidth)
        && VideoViewportHeight.Equals(o.VideoViewportHeight);

    protected override void AdoptProps(Component other)
    {
        var o = (AwFileTabView)other;
        var stateChanged = !ReferenceEquals(State, o.State);
        State = o.State;
        PluginHeaderActions = o.PluginHeaderActions;
        PluginBannerNodes = o.PluginBannerNodes;
        OnCodeEditorReady = o.OnCodeEditorReady;
        OnPreviewHtml = o.OnPreviewHtml;
        OnCopyPath = o.OnCopyPath;
        OnOpenExternal = o.OnOpenExternal;
        OnReveal = o.OnReveal;
        OnSendSelectionToAgent = o.OnSendSelectionToAgent;
        OnCopyText = o.OnCopyText;
        VideoViewportWidth = o.VideoViewportWidth;
        VideoViewportHeight = o.VideoViewportHeight;
        if (stateChanged)
        {
            _panX = 0f;
            _panY = 0f;
            _isPanning = false;
            _probedMediaFilePath = null;
        }

        SubscribeState(State);
        if (stateChanged && IsMounted)
        {
            AttachStateDispatcherAndWatch(State);
        }
    }

    private IReadOnlyList<Node>? BuildKindTrailingControls()
    {
        if (State.Kind == AwFileKind.Markdown)
        {
            return
            [
                new ArcButton
                {
                    Variant = State.ShowMarkdownSource ? ButtonVariant.Secondary : ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    OnClick = _ => State.ShowMarkdownSource = !State.ShowMarkdownSource,
                    Rest = new AttributeDictionary { ["data-slot"] = "markdown-toggle-source" },
                    Children = new NodeList { new Text(State.ShowMarkdownSource ? "Preview" : "Source") },
                },
            ];
        }

        if (State.Kind == AwFileKind.Svg)
        {
            var controls = new List<Node>();
            if (!State.ShowSvgSource)
            {
                AddZoomToolbarControls(controls);
            }

            controls.Add(new ArcButton
            {
                Variant = State.ShowSvgSource ? ButtonVariant.Secondary : ButtonVariant.Ghost,
                Size = ControlSize.Small,
                OnClick = _ => State.ShowSvgSource = !State.ShowSvgSource,
                Rest = new AttributeDictionary { ["data-slot"] = "svg-toggle-source" },
                Children = new NodeList { new Text(State.ShowSvgSource ? "Preview" : "Source") },
            });
            return controls;
        }

        if (State.Kind == AwFileKind.Image)
        {
            var controls = new List<Node>();
            AddZoomToolbarControls(controls);
            return controls;
        }

        if (State.Kind == AwFileKind.Video && !State.HasNotice)
        {
            return
            [
                new ArcButton
                {
                    Variant = State.VideoLoop ? ButtonVariant.Secondary : ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    OnClick = _ => State.VideoLoop = !State.VideoLoop,
                    Rest = new AttributeDictionary
                    {
                        ["data-slot"] = "video-loop-btn",
                        ["aria-label"] = "Loop",
                        ["title"] = "Loop",
                    },
                    Children = new NodeList
                    {
                        new Icon { Document = ArcIcons.RotateCw, Size = "13px" },
                        new Span { Style = "margin-left: 4px;", Children = { new Text("Loop") } },
                    },
                },
            ];
        }

        return null;
    }

    private void AddZoomToolbarControls(List<Node> controls)
    {
        var isActualSize = !State.IsImageFit && Math.Abs(State.MediaZoom - 1.0) < 0.01;
        var zoomText = State.IsImageFit
            ? "Fit"
            : string.Create(CultureInfo.InvariantCulture, $"{Math.Round(State.MediaZoom * 100):0}%");

        controls.Add(new ArcButton
        {
            Variant = ButtonVariant.Ghost,
            Size = ControlSize.Small,
            OnClick = _ => State.ZoomOutMedia(),
            Rest = new AttributeDictionary
            {
                ["data-slot"] = "image-zoom-out-btn",
                ["aria-label"] = AppLangResources.Get(AppLangResourceKind.ImageZoomOut),
                ["title"] = AppLangResources.Get(AppLangResourceKind.ImageZoomOut),
            },
            Children = new NodeList { new Icon { Document = ArcIcons.ZoomOut, Size = "14px" } },
        });
        controls.Add(new Span
        {
            Attributes = { ["data-slot"] = "image-zoom-label" },
            Style = "font-size: var(--arc-type-xs); color: var(--arc-text-secondary); min-width: 38px; text-align: center;",
            Children = { new Text(zoomText) },
        });
        controls.Add(new ArcButton
        {
            Variant = ButtonVariant.Ghost,
            Size = ControlSize.Small,
            OnClick = _ => State.ZoomInMedia(),
            Rest = new AttributeDictionary
            {
                ["data-slot"] = "image-zoom-in-btn",
                ["aria-label"] = AppLangResources.Get(AppLangResourceKind.ImageZoomIn),
                ["title"] = AppLangResources.Get(AppLangResourceKind.ImageZoomIn),
            },
            Children = new NodeList { new Icon { Document = ArcIcons.ZoomIn, Size = "14px" } },
        });
        controls.Add(new ArcButton
        {
            Variant = isActualSize ? ButtonVariant.Secondary : ButtonVariant.Ghost,
            Size = ControlSize.Small,
            OnClick = _ => State.SetMediaActualSize(),
            Rest = new AttributeDictionary
            {
                ["data-slot"] = "image-actual-size-btn",
                ["aria-label"] = AppLangResources.Get(AppLangResourceKind.ImageActualSize),
                ["title"] = AppLangResources.Get(AppLangResourceKind.ImageActualSize),
            },
            Children = new NodeList { new Text("1:1") },
        });
        controls.Add(new ArcButton
        {
            Variant = State.IsImageFit ? ButtonVariant.Secondary : ButtonVariant.Ghost,
            Size = ControlSize.Small,
            OnClick = _ => State.SetMediaFit(),
            Rest = new AttributeDictionary
            {
                ["data-slot"] = "image-fit-btn",
                ["aria-label"] = AppLangResources.Get(AppLangResourceKind.ImageFitWindow),
                ["title"] = AppLangResources.Get(AppLangResourceKind.ImageFitWindow),
            },
            Children = new NodeList { new Icon { Document = ArcIcons.Maximize2, Size = "14px" } },
        });
    }

    private string? BuildMetaText()
    {
        if (State.HasNotice)
        {
            return null;
        }

        if (State.IsCodeEditorActive || State.Kind == AwFileKind.Markdown)
        {
            var linesText = AppLangResources.Format(
                AppLangResourceKind.FileLines,
                [State.LineCount.ToString("N0", CultureInfo.InvariantCulture)]);
            return $"{linesText} · {State.FormattedFileSize} · {State.LanguageId}";
        }

        if (State.Kind is AwFileKind.Image or AwFileKind.Svg)
        {
            var parts = new List<string>(3);
            if (!string.IsNullOrWhiteSpace(State.ImageFormatName))
            {
                parts.Add(State.ImageFormatName);
            }
            else if (State.Kind == AwFileKind.Svg)
            {
                parts.Add("SVG");
            }

            if (State.ImagePixelWidth > 0 && State.ImagePixelHeight > 0)
            {
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"{State.ImagePixelWidth} × {State.ImagePixelHeight}"));
            }

            if (State.FileSizeBytes > 0)
            {
                parts.Add(State.FormattedFileSize);
            }

            return parts.Count > 0 ? string.Join(" · ", parts) : null;
        }

        if (State.Kind == AwFileKind.Video)
        {
            var parts = new List<string>(3);
            if (State.VideoPixelWidth > 0 && State.VideoPixelHeight > 0)
            {
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"{State.VideoPixelWidth}×{State.VideoPixelHeight}"));
            }

            if (State.VideoDuration is { } duration && duration > TimeSpan.Zero)
            {
                parts.Add(FormatDuration(duration));
            }

            if (State.FileSizeBytes > 0)
            {
                parts.Add(State.FormattedFileSize);
            }

            return parts.Count > 0 ? string.Join(" · ", parts) : null;
        }

        if (State.Kind == AwFileKind.Audio && State.FileSizeBytes > 0)
        {
            return State.FormattedFileSize;
        }

        return null;
    }

    private Node BuildEncodingBanner()
    {
        var encodingLabel = string.IsNullOrWhiteSpace(State.DetectedEncodingName)
            ? "Non-UTF-8"
            : State.DetectedEncodingName;
        var description = State.ReadOnlyReason ?? AppLangResources.Get(AppLangResourceKind.MdReadOnlyNotUtf8);

        return new Div
        {
            Attributes = { ["data-slot"] = "encoding-warning-banner" },
            Style = "padding: 6px 12px 0 12px;",
            Children =
            {
                new Alert
                {
                    Tone = AlertTone.Info,
                    Title = $"{AppLangResources.Get(AppLangResourceKind.MdReadOnlyTitle)} · {encodingLabel}",
                    Description = description,
                    Children = new NodeList
                    {
                        new Div
                        {
                            Style = "display: flex; flex-direction: row; align-items: center; gap: 8px; margin-top: 6px;",
                            Children =
                            {
                                new ArcButton
                                {
                                    Variant = ButtonVariant.Secondary,
                                    Size = ControlSize.Small,
                                    OnClick = _ => HandleConvertToUtf8(),
                                    Rest = new AttributeDictionary { ["data-slot"] = "convert-to-utf8-btn" },
                                    Children = new NodeList { new Text("Convert to UTF-8 & Edit") },
                                },
                            },
                        },
                    },
                },
            },
        };
    }

    private Node BuildGoToLineBar()
    {
        return new Div
        {
            Attributes = { ["data-slot"] = "goto-line-bar" },
            Style = "display: flex; flex-direction: row; align-items: center; justify-content: flex-end; gap: 6px; "
                + "padding: 6px 12px; background-color: var(--arc-surface-muted); "
                + "border-bottom: 1px solid var(--arc-border-subtle);",
            Children =
            {
                new ArcInput
                {
                    Size = ControlSize.Small,
                    Value = State.GoToLineInput,
                    Placeholder = "line[:column]",
                    ValueChanged = v => State.GoToLineInput = v,
                    OnSubmit = _ => State.TrySubmitGoToLineInput(),
                    Rest = new AttributeDictionary { ["data-slot"] = "goto-line-input" },
                },
                new ArcButton
                {
                    Variant = ButtonVariant.Primary,
                    Size = ControlSize.Small,
                    OnClick = _ => State.TrySubmitGoToLineInput(),
                    Rest = new AttributeDictionary { ["data-slot"] = "goto-line-submit" },
                    Children = new NodeList { new Text("Go") },
                },
                new ArcButton
                {
                    Variant = ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    OnClick = _ => State.IsGoToLineOpen = false,
                    Children = new NodeList { new Icon { Document = ArcIcons.X, Size = "13px" } },
                },
            },
        };
    }

    private Node BuildGhostCompletionBar()
    {
        if (!State.HasGhostCompletion)
        {
            return new Div
            {
                Class = "octo-ghost-completion-bar",
                Attributes =
                {
                    ["data-slot"] = "file-ghost-completion-bar",
                    ["data-loading"] = "true",
                },
                Children =
                {
                    new Div
                    {
                        Class = "octo-ghost-completion-main",
                        Attributes = { ["data-slot"] = "file-ghost-completion-loading" },
                        Children =
                        {
                            new ProgressRing { Indeterminate = true, Size = 12f },
                            new Span
                            {
                                Style = "font-size: var(--arc-type-xs); color: var(--arc-text-secondary);",
                                Children = { new Text(AppLangResources.Get(AppLangResourceKind.InlineAiStreaming)) },
                            },
                        },
                    },
                    new ArcButton
                    {
                        Variant = ButtonVariant.Ghost,
                        Size = ControlSize.Small,
                        OnClick = ev => State.DismissGhostCompletion(),
                        Rest = new AttributeDictionary { ["data-slot"] = "file-ghost-completion-dismiss" },
                        Children = new NodeList { new Icon { Document = ArcIcons.X, Size = "12px" } },
                    },
                },
            };
        }

        var previewText = FormatGhostCompletionPreview(State.GhostCompletionText!);
        return new Div
        {
            Class = "octo-ghost-completion-bar",
            Attributes =
            {
                ["data-slot"] = "file-ghost-completion-bar",
                ["data-loading"] = State.IsGhostCompletionLoading ? "true" : "false",
            },
            Children =
            {
                new Div
                {
                    Class = "octo-ghost-completion-main",
                    Children =
                    {
                        new Icon { Document = ArcIcons.Sparkles, Size = "13px" },
                        new Div
                        {
                            Class = "octo-ghost-completion-preview",
                            Attributes = { ["data-slot"] = "file-ghost-completion-preview" },
                            Children = { new Text(previewText) },
                        },
                        new Badge
                        {
                            Variant = BadgeVariant.Outline,
                            Rest = new AttributeDictionary { ["data-slot"] = "file-ghost-completion-hint" },
                            Children = new NodeList { new Text(State.GhostCompletionHintText) },
                        },
                    },
                },
                new Div
                {
                    Class = "octo-ghost-completion-actions",
                    Children =
                    {
                        new ArcButton
                        {
                            Variant = ButtonVariant.Primary,
                            Size = ControlSize.Small,
                            Disabled = State.IsReadOnly,
                            OnClick = ev => HandleAcceptGhostCompletion(),
                            Rest = new AttributeDictionary { ["data-slot"] = "file-ghost-completion-accept" },
                            Children = new NodeList { new Text($"Tab · {AppLangResources.Get(AppLangResourceKind.InlineAiAccept)}") },
                        },
                        new ArcButton
                        {
                            Variant = ButtonVariant.Secondary,
                            Size = ControlSize.Small,
                            Disabled = State.IsGhostCompletionLoading,
                            OnClick = ev => { _ = State.CycleGhostCompletionAsync(); },
                            Rest = new AttributeDictionary { ["data-slot"] = "file-ghost-completion-next" },
                            Children = new NodeList { new Text("Next") },
                        },
                        new ArcButton
                        {
                            Variant = ButtonVariant.Ghost,
                            Size = ControlSize.Small,
                            OnClick = ev => State.DismissGhostCompletion(),
                            Rest = new AttributeDictionary { ["data-slot"] = "file-ghost-completion-dismiss" },
                            Children = new NodeList { new Text($"Esc · {AppLangResources.Get(AppLangResourceKind.InlineAiDiscard)}") },
                        },
                    },
                },
            },
        };
    }

    private Node BuildNoticeBody(string notice)
    {
        return new Div
        {
            Style = "display: flex; align-items: center; justify-content: center; flex: 1; padding: 24px;",
            Children =
            {
                new EmptyState
                {
                    Icon = ArcIcons.FileText,
                    Description = notice,
                },
            },
        };
    }

    private Node BuildCodeBody()
    {
        return new CodeEditor
        {
            Text = State.Text,
            LanguageId = State.LanguageId,
            IsReadOnly = State.IsReadOnly,
            WordWrap = State.WordWrap,
            ShowLineNumbers = true,
            ShowIndentGuides = true,
            ShowMinimap = State.ShowMinimap,
            StickyScroll = true,
            SemanticHighlighting = true,
            Borderless = true,
            FontSize = State.FontSize,
            Class = "h-full w-full",
            InlineStyle = "flex: 1; min-height: 0; width: 100%; height: 100%;",
            OnReady = HandleCodeEditorReady,
            OnTextChanged = HandleEditorTextChanged,
            OnCursorPositionChanged = HandleCursorPositionChanged,
        };
    }

    private Node BuildMarkdownBody()
    {
        if (State.ShowMarkdownSource)
        {
            return BuildCodeBody();
        }

        var container = new Div
        {
            Attributes = { ["data-slot"] = "markdown-preview" },
            Style = "display: flex; flex-direction: column; flex: 1; min-height: 0; width: 100%;",
        };

        if (State.HasMarkdownChecklists)
        {
            container.Children.Add(BuildMarkdownChecklistBar());
        }

        container.Children.Add(new ScrollArea
        {
            Orientation = ScrollOrientation.Vertical,
            ShowFadeMask = false,
            Class = "flex-1 w-full",
            Children = new NodeList
            {
                new Div
                {
                    Style = "padding: 16px 20px; width: 100%;",
                    Children =
                    {
                        new Markdown
                        {
                            Text = State.Text,
                            Services = AwMarkdownServicesFactory.Shared,
                            ImageBaseUri = AwMarkdownDocumentHelpers.ComputeBaseUri(State.Location.FilePath),
                            Class = "w-full",
                        },
                    },
                },
            },
        });

        return container;
    }

    private Node BuildMarkdownChecklistBar()
    {
        var items = State.MarkdownChecklistItems;
        var completed = State.CompletedChecklistCount;
        var total = items.Count;
        var summaryText = string.Create(CultureInfo.InvariantCulture, $"{completed}/{total} completed");

        var listNode = new Div
        {
            Class = "octo-md-checklist-items",
            Attributes = { ["data-slot"] = "file-markdown-checklist-items" },
        };

        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var lineNumber = item.LineNumber;
            var indentPx = Math.Min(item.IndentLevel, 4) * 16;

            listNode.Children.Add(new Div
            {
                Class = "octo-md-checklist-row",
                Attributes =
                {
                    ["data-slot"] = string.Create(CultureInfo.InvariantCulture, $"file-markdown-checklist-item-{lineNumber}"),
                    ["data-line"] = lineNumber.ToString(CultureInfo.InvariantCulture),
                    ["data-checked"] = item.IsChecked ? "true" : "false",
                },
                Style = indentPx > 0
                    ? string.Create(CultureInfo.InvariantCulture, $"margin-left: {indentPx}px;")
                    : null,
                Children =
                {
                    new Checkbox
                    {
                        Checked = item.IsChecked,
                        Label = item.Text,
                        Disabled = State.IsReadOnly,
                        CheckedChanged = _ => State.ToggleMarkdownChecklistItem(lineNumber),
                    },
                },
            });
        }

        return new Div
        {
            Class = "octo-md-checklist-bar",
            Attributes =
            {
                ["data-slot"] = "file-markdown-checklist",
                ["data-completed"] = completed.ToString(CultureInfo.InvariantCulture),
                ["data-total"] = total.ToString(CultureInfo.InvariantCulture),
            },
            Children =
            {
                new Div
                {
                    Class = "octo-md-checklist-header",
                    Children =
                    {
                        new Div
                        {
                            Class = "octo-md-checklist-title",
                            Children =
                            {
                                new Icon { Document = ArcIcons.Check, Size = "13px" },
                                new Span { Children = { new Text("Checklist") } },
                            },
                        },
                        new Div
                        {
                            Attributes = { ["data-slot"] = "file-markdown-checklist-summary" },
                            Children =
                            {
                                new Badge
                                {
                                    Variant = completed == total ? BadgeVariant.Secondary : BadgeVariant.Outline,
                                    Children = new NodeList { new Text(summaryText) },
                                },
                            },
                        },
                    },
                },
                listNode,
            },
        };
    }

    private Node BuildImageBody()
    {
        var source = ResolveCachedImageSource();
        if (source is null)
        {
            return BuildNoticeBody("Image source unavailable.");
        }

        return BuildInteractiveMediaViewport("image-preview", source, isVectorSvg: false);
    }

    private Node BuildSvgBody()
    {
        if (State.ShowSvgSource)
        {
            return BuildCodeBody();
        }

        var (source, error) = ResolveCachedSvgSource();
        if (error is not null)
        {
            return BuildNoticeBody(error);
        }

        if (source is null)
        {
            return BuildNoticeBody("Empty SVG document.");
        }

        return BuildInteractiveMediaViewport("svg-preview", source, isVectorSvg: true);
    }

    private Node BuildInteractiveMediaViewport(string slotName, ImageSource source, bool isVectorSvg)
    {
        float? explicitWidth = null;
        float? explicitHeight = null;
        string imageStyle;

        if (State.IsImageFit)
        {
            imageStyle = isVectorSvg
                ? "width: 100%; height: 100%; object-fit: contain; display: block;"
                : "max-width: 100%; max-height: 100%; width: auto; height: auto; object-fit: contain; display: block;";
        }
        else if (State.ImagePixelWidth > 0 && State.ImagePixelHeight > 0)
        {
            explicitWidth = (float)Math.Clamp(State.ImagePixelWidth * State.MediaZoom, 16.0, 8192.0);
            explicitHeight = (float)Math.Clamp(State.ImagePixelHeight * State.MediaZoom, 16.0, 8192.0);
            imageStyle = "object-fit: contain; display: block;";
        }
        else
        {
            var scale = Math.Clamp(State.MediaZoom, 0.1, 16.0);
            imageStyle = string.Create(
                CultureInfo.InvariantCulture,
                $"max-width: 100%; max-height: 100%; object-fit: contain; display: block; transform: scale({scale:0.###});");
        }

        var frameStyle = State.IsImageFit && isVectorSvg
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"width: 100%; height: 100%; transform: translate({_panX:0.##}px, {_panY:0.##}px);")
            : string.Create(
                CultureInfo.InvariantCulture,
                $"transform: translate({_panX:0.##}px, {_panY:0.##}px);");

        var imageNode = new Image
        {
            Source = source,
            Alt = State.Location.Label,
            Width = explicitWidth,
            Height = explicitHeight,
            Style = imageStyle,
        };

        return new Div
        {
            Attributes =
            {
                ["data-slot"] = slotName,
                ["data-zoom-mode"] = State.IsImageFit ? "fit" : "manual",
            },
            Class = _isPanning ? "octo-file-media-viewport panning" : "octo-file-media-viewport",
            OnWheel = HandleMediaWheel,
            OnPointerDown = HandleMediaPointerDown,
            OnPointerMove = HandleMediaPointerMove,
            OnPointerUp = HandleMediaPointerUp,
            OnPointerCancel = HandleMediaPointerUp,
            Children =
            {
                new Div
                {
                    Attributes = { ["data-slot"] = "media-checkerboard-frame" },
                    Class = State.IsImageFit
                        ? "octo-file-image-frame octo-file-checkerboard"
                        : "octo-file-image-frame octo-file-checkerboard zoomed",
                    Style = frameStyle,
                    Children = { imageNode },
                },
            },
        };
    }

    private void PrimeMediaMetadata()
    {
        if (State.HasNotice)
        {
            return;
        }

        _hydratingMetadata = true;
        try
        {
            if (State.Kind == AwFileKind.Image)
            {
                _ = ResolveCachedImageSource();
            }
            else if (State.Kind == AwFileKind.Svg && !State.ShowSvgSource)
            {
                _ = ResolveCachedSvgSource();
            }
            else if (State.Kind is AwFileKind.Video or AwFileKind.Audio)
            {
                var path = State.Location.FilePath;
                if (!string.IsNullOrWhiteSpace(path)
                    && !string.Equals(_probedMediaFilePath, path, StringComparison.Ordinal)
                    && File.Exists(path))
                {
                    _probedMediaFilePath = path;
                    try
                    {
                        var info = new FileInfo(path);
                        if (info.Exists)
                        {
                            State.UpdateMediaFileSize(info.Length);
                        }
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                    {
                    }
                }
            }
        }
        finally
        {
            _hydratingMetadata = false;
        }
    }

    private ImageSource? ResolveCachedImageSource()
    {
        var bytes = State.ImageBytes;
        var path = State.Location.FilePath;
        if (_cachedImageSource is not null
            && ReferenceEquals(_cachedImageBytes, bytes)
            && string.Equals(_cachedImagePath, path, StringComparison.Ordinal))
        {
            return _cachedImageSource;
        }

        ImageSource? source = null;
        if (bytes is { Length: > 0 })
        {
            source = ImageSource.FromBytes(bytes, State.Location.DisplayPath);
            if (State.ImagePixelWidth <= 0 || State.ImagePixelHeight <= 0)
            {
                if (AwImageProbe.TryRead(bytes) is { } info)
                {
                    State.ImagePixelWidth = info.Width;
                    State.ImagePixelHeight = info.Height;
                    State.ImageFormatName = info.FormatName;
                }
            }

            State.UpdateMediaFileSize(bytes.Length);
        }
        else if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
        {
            source = ImageSource.FromFile(path);
            var info = AwImageProbe.TryReadFile(path, out var fileSize);
            if (info is not null)
            {
                State.ImagePixelWidth = info.Width;
                State.ImagePixelHeight = info.Height;
                State.ImageFormatName = info.FormatName;
            }

            if (fileSize > 0)
            {
                State.UpdateMediaFileSize(fileSize);
            }
        }

        _cachedImageBytes = bytes;
        _cachedImagePath = path;
        _cachedImageSource = source;
        return source;
    }

    private (ImageSource? Source, string? Error) ResolveCachedSvgSource()
    {
        var text = State.Text;
        var path = State.Location.FilePath;
        if ((_cachedSvgSource is not null || _cachedSvgError is not null)
            && string.Equals(_cachedSvgText, text, StringComparison.Ordinal)
            && string.Equals(_cachedSvgPath, path, StringComparison.Ordinal))
        {
            return (_cachedSvgSource, _cachedSvgError);
        }

        _cachedSvgText = text;
        _cachedSvgPath = path;
        _cachedSvgSource = null;
        _cachedSvgError = null;

        var svgText = text;
        if (string.IsNullOrWhiteSpace(svgText)
            && !string.IsNullOrWhiteSpace(path)
            && File.Exists(path))
        {
            svgText = File.ReadAllText(path);
        }

        if (string.IsNullOrWhiteSpace(svgText))
        {
            return (null, null);
        }

        try
        {
            var doc = SvgDocument.Parse(svgText);
            _cachedSvgSource = ImageSource.FromSvg(doc);
            State.ImageFormatName = "SVG";
            if (doc.IntrinsicSize.Width > 0f && doc.IntrinsicSize.Height > 0f)
            {
                State.ImagePixelWidth = (int)Math.Round(doc.IntrinsicSize.Width);
                State.ImagePixelHeight = (int)Math.Round(doc.IntrinsicSize.Height);
            }
            else if (doc.HasViewBox && doc.ViewBox.Width > 0f && doc.ViewBox.Height > 0f)
            {
                State.ImagePixelWidth = (int)Math.Round(doc.ViewBox.Width);
                State.ImagePixelHeight = (int)Math.Round(doc.ViewBox.Height);
            }

            if (State.FileSizeBytes <= 0)
            {
                State.UpdateMediaFileSize(Encoding.UTF8.GetByteCount(svgText));
            }

            return (_cachedSvgSource, null);
        }
        catch (SvgParseException ex)
        {
            _cachedSvgError = $"Invalid SVG: {ex.Message}";
            return (null, _cachedSvgError);
        }
    }

    private Node BuildVideoBody()
    {
        var source = ResolveMediaSource();
        var (fitW, fitH) = AwFileTabState.ComputeAspectFitSize(
            State.VideoPixelWidth,
            State.VideoPixelHeight,
            VideoViewportWidth,
            VideoViewportHeight);

        var video = new MediaVideo
        {
            Source = source,
            Controller = State.MediaController,
            Backend = State.MediaBackend,
            Stretch = VideoStretch.Uniform,
            Loop = State.VideoLoop,
            ShowControls = true,
            Style = "width: 100%; height: 100%; flex: 1;",
            AriaLabel = State.Location.Label,
            OnVideoSizeChanged = args =>
            {
                if (args.Size.Width > 0 && args.Size.Height > 0)
                {
                    State.VideoPixelWidth = args.Size.Width;
                    State.VideoPixelHeight = args.Size.Height;
                }
            },
            OnDurationChanged = duration =>
            {
                if (duration > TimeSpan.Zero)
                {
                    State.VideoDuration = duration;
                }
            },
        };
        _videoPlayer = video;

        return new Div
        {
            Attributes =
            {
                ["data-slot"] = "video-preview",
                ["data-aspect-fit"] = string.Create(CultureInfo.InvariantCulture, $"{Math.Round(fitW):0}x{Math.Round(fitH):0}"),
            },
            Class = "octo-file-video-viewport",
            Children =
            {
                new Div
                {
                    Attributes = { ["data-slot"] = "video-aspect-box" },
                    Class = "octo-file-video-box",
                    Children = { video },
                },
            },
        };
    }

    private Node BuildAudioBody()
    {
        var source = ResolveMediaSource();
        return new Div
        {
            Attributes = { ["data-slot"] = "audio-preview" },
            Style = "display: flex; flex-direction: column; align-items: center; justify-content: center; flex: 1; padding: 24px; gap: 12px;",
            Children =
            {
                new Icon { Document = ArcIcons.Music, Size = "32px" },
                new MediaAudio
                {
                    Source = source,
                    Controller = State.MediaController,
                    Backend = State.MediaBackend,
                    ShowControls = true,
                    Title = State.Location.Label,
                    AriaLabel = State.Location.Label,
                },
            },
        };
    }

    private MediaSource? ResolveMediaSource()
    {
        if (State.MediaSource is not null)
        {
            return State.MediaSource;
        }

        return !string.IsNullOrWhiteSpace(State.Location.FilePath)
            ? MediaSource.FromFile(State.Location.FilePath)
            : null;
    }

    private void HandleMediaWheel(WheelEvent e)
    {
        if (e.DeltaY == 0f)
        {
            return;
        }

        e.PreventDefault();
        var stepFactor = e.DeltaY < 0f ? 1.15 : 1.0 / 1.15;
        State.IsImageFit = false;
        State.MediaZoom = Math.Clamp(State.MediaZoom * stepFactor, 0.1, 16.0);
    }

    private void HandleMediaPointerDown(PointerEvent e)
    {
        if (e.Button != PointerButtons.Left)
        {
            return;
        }

        _isPanning = true;
        _panStartPoint = e.Position;
        _panStartX = _panX;
        _panStartY = _panY;
        Invalidate();
    }

    private void HandleMediaPointerMove(PointerEvent e)
    {
        if (!_isPanning)
        {
            return;
        }

        if ((e.Buttons & PointerButtons.Left) == 0 && e.Button == PointerButtons.None)
        {
            _isPanning = false;
            Invalidate();
            return;
        }

        _panX = _panStartX + (e.Position.X - _panStartPoint.X);
        _panY = _panStartY + (e.Position.Y - _panStartPoint.Y);
        Invalidate();
    }

    private void HandleMediaPointerUp(PointerEvent e)
    {
        if (!_isPanning)
        {
            return;
        }

        _isPanning = false;
        Invalidate();
    }

    private void HandleCodeEditorReady(CodeEditor editor)
    {
        _codeEditor = editor;
        if (State.GitLineChanges.Count > 0)
        {
            editor.SetGitLineChanges(State.GitLineChanges);
        }

        if (State.LanguageClient is not null)
        {
            State.AttachLanguageClientTo(editor);
        }

        OnCodeEditorReady?.Invoke(editor);
    }

    private void HandleEditorTextChanged(string updated)
    {
        if (_syncingEditorText)
        {
            return;
        }

        State.ApplyEditorText(updated);

        if (State.IsGhostCompletionAllowed && State.InlineCompletionHandler is not null)
        {
            var hasNonEmptySelection = _codeEditor?.GetSelection() is { IsEmpty: false };
            if (!hasNonEmptySelection)
            {
                var (line, col, offset) = ResolveCursorPositionAndOffset(updated);
                State.ScheduleInlineCompletion(line, col, offset);
            }
        }
    }

    private void HandleCursorPositionChanged(CodeEditorCursorPositionChangedEventArgs args)
    {
        State.CursorLine = args.Position.LineNumber;
        State.CursorColumn = args.Position.Column;
        if (State.HasGhostCompletion
            && (args.Position.LineNumber != State.GhostCompletionAnchorLine
                || args.Position.Column != State.GhostCompletionAnchorColumn))
        {
            State.DismissGhostCompletion();
        }
    }

    private void ToggleGoToLine()
    {
        State.IsGoToLineOpen = !State.IsGoToLineOpen;
        if (State.IsGoToLineOpen)
        {
            State.GoToLineInput = State.CursorLine.ToString(CultureInfo.InvariantCulture);
        }
    }

    private void ToggleWordWrap()
    {
        State.WordWrap = !State.WordWrap;
    }

    private void ToggleMinimap()
    {
        State.ShowMinimap = !State.ShowMinimap;
    }

    private void ToggleInlineAi()
    {
        if (State.IsInlineAiOpen)
        {
            State.CloseInlineAi();
            return;
        }

        State.InlineAiSelectionText = TryGetSelectedEditorText();
        State.OpenInlineAi("edit");
    }

    private void ToggleEditorChat()
    {
        if (!State.IsEditorChatOpen)
        {
            State.EditorChatSelectionText = TryGetSelectedEditorText();
        }

        State.ToggleEditorChat();
    }

    private void HandleAcceptGhostCompletion()
    {
        if (!State.AcceptGhostCompletion())
        {
            return;
        }

        SyncCodeEditorTextFromState();
        if (_codeEditor is not null)
        {
            var targetPos = new TextPosition(Math.Max(1, State.CursorLine), Math.Max(1, State.CursorColumn));
            _codeEditor.SetPosition(targetPos, "octopus.ghostCompletion");
        }
    }

    private void HandleCopyText(string text)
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
    }

    private void HandleInsertTextIntoEditor(string textToInsert)
    {
        if (State.IsReadOnly || string.IsNullOrEmpty(textToInsert))
        {
            return;
        }

        var currentText = _codeEditor?.GetText() ?? State.Text ?? string.Empty;
        string updated;
        if (_codeEditor?.Document is { } doc
            && _codeEditor.GetSelection() is { IsEmpty: false } sel
            && doc.TryGetOffsetAt(new TextPosition(sel.StartLineNumber, sel.StartColumn), out var startOffset)
            && doc.TryGetOffsetAt(new TextPosition(sel.EndLineNumber, sel.EndColumn), out var endOffset)
            && startOffset >= 0
            && endOffset >= startOffset
            && endOffset <= currentText.Length)
        {
            updated = string.Concat(currentText[..startOffset], textToInsert, currentText[endOffset..]);
        }
        else
        {
            var (_, _, offset) = ResolveCursorPositionAndOffset(currentText);
            var clamped = Math.Clamp(offset, 0, currentText.Length);
            updated = currentText.Insert(clamped, textToInsert);
        }

        State.ApplyEditorText(updated);
        SyncCodeEditorTextFromState();
    }

    private void HandleAcceptInlineAiEdit()
    {
        if (State.AcceptInlineAiEdit())
        {
            SyncCodeEditorTextFromState();
        }
    }

    private void HandleSendSelectionToAgent()
    {
        var selected = TryGetSelectedEditorText();
        var content = !string.IsNullOrEmpty(selected) ? selected : (_codeEditor?.GetText() ?? State.Text);
        OnSendSelectionToAgent?.Invoke(State.Location.DisplayPath, content);
    }

    private void HandleRootKeyDown(KeyEvent e)
    {
        if (!State.IsCodeEditorActive || State.HasNotice)
        {
            return;
        }

        if (State.HasGhostCompletion)
        {
            var isTab = e.PhysicalKey == PhysicalKey.Tab || string.Equals(e.Key, "Tab", StringComparison.OrdinalIgnoreCase);
            if (isTab && e.Modifiers == KeyModifiers.None)
            {
                HandleAcceptGhostCompletion();
                e.PreventDefault();
                e.StopPropagation();
                return;
            }

            var isEscape = e.PhysicalKey == PhysicalKey.Escape || string.Equals(e.Key, "Escape", StringComparison.OrdinalIgnoreCase);
            if (isEscape)
            {
                State.DismissGhostCompletion();
                e.PreventDefault();
                e.StopPropagation();
                return;
            }

            var isBracketRight = e.PhysicalKey == PhysicalKey.BracketRight || string.Equals(e.Key, "]", StringComparison.Ordinal);
            if (isBracketRight && (e.Modifiers & KeyModifiers.Alt) != KeyModifiers.None)
            {
                _ = State.CycleGhostCompletionAsync();
                e.PreventDefault();
                e.StopPropagation();
                return;
            }
        }

        var isK = e.PhysicalKey == PhysicalKey.KeyK || string.Equals(e.Key, "k", StringComparison.OrdinalIgnoreCase);
        var hasCmdOrCtrl = (e.Modifiers & (KeyModifiers.Meta | KeyModifiers.Control)) != KeyModifiers.None;
        var hasAltOrShift = (e.Modifiers & (KeyModifiers.Alt | KeyModifiers.Shift)) != KeyModifiers.None;
        if (isK && hasCmdOrCtrl && !hasAltOrShift)
        {
            ToggleInlineAi();
            e.PreventDefault();
            e.StopPropagation();
        }
    }

    private (int Line, int Column, int Offset) ResolveCursorPositionAndOffset(string fallbackText)
    {
        if (_codeEditor is not null)
        {
            var pos = _codeEditor.GetPosition();
            if (pos is { } activePos)
            {
                var line = Math.Max(1, activePos.LineNumber);
                var col = Math.Max(1, activePos.Column);
                if (_codeEditor.Document is { } doc && doc.TryGetOffsetAt(activePos, out var docOffset))
                {
                    return (line, col, docOffset);
                }

                return (line, col, ComputeOffsetFromLineColumn(fallbackText, line, col));
            }
        }

        var stateLine = Math.Max(1, State.CursorLine);
        var stateCol = Math.Max(1, State.CursorColumn);
        return (stateLine, stateCol, ComputeOffsetFromLineColumn(fallbackText, stateLine, stateCol));
    }

    private static int ComputeOffsetFromLineColumn(string text, int line, int column)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        var targetLine = Math.Max(1, line);
        var targetColumn = Math.Max(1, column);
        var currentLine = 1;
        var offset = 0;

        while (currentLine < targetLine && offset < text.Length)
        {
            if (text[offset] == '\n')
            {
                currentLine++;
            }

            offset++;
        }

        var lineEnd = text.IndexOf('\n', offset);
        if (lineEnd < 0)
        {
            lineEnd = text.Length;
        }

        return Math.Clamp(offset + (targetColumn - 1), 0, lineEnd);
    }

    private static string FormatGhostCompletionPreview(string ghostText)
    {
        const int maxChars = 240;
        var normalized = ghostText.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        return normalized.Length <= maxChars
            ? normalized
            : string.Concat(normalized.AsSpan(0, maxChars), "…");
    }

    private string? TryGetSelectedEditorText()
    {
        if (_codeEditor is null)
        {
            return null;
        }

        var selection = _codeEditor.GetSelection();
        if (selection is not { IsEmpty: false })
        {
            return null;
        }

        var active = selection.Value;

        var doc = _codeEditor.Document;
        if (doc is null)
        {
            return null;
        }

        var startPos = new TextPosition(active.StartLineNumber, active.StartColumn);
        var endPos = new TextPosition(active.EndLineNumber, active.EndColumn);
        if (!doc.TryGetOffsetAt(startPos, out var startOffset) || !doc.TryGetOffsetAt(endPos, out var endOffset))
        {
            return null;
        }

        var full = doc.GetText();
        if (startOffset < 0 || endOffset <= startOffset || endOffset > full.Length)
        {
            return null;
        }

        return full[startOffset..endOffset];
    }

    private void HandleConvertToUtf8()
    {
        if (State.ConvertToUtf8())
        {
            SyncCodeEditorTextFromState();
        }
    }

    private void HandleReloadFromRemoteConflict()
    {
        State.ReloadFromRemoteConflict();
        SyncCodeEditorTextFromState();
    }

    private void HandleReloadFromDiskConflict()
    {
        State.ReloadFromDiskConflict();
        SyncCodeEditorTextFromState();
    }

    private void SyncCodeEditorTextFromState()
    {
        if (_codeEditor is null)
        {
            return;
        }

        if (string.Equals(_codeEditor.GetText(), State.Text, StringComparison.Ordinal))
        {
            return;
        }

        _syncingEditorText = true;
        try
        {
            _codeEditor.SetText(State.Text);
        }
        finally
        {
            _syncingEditorText = false;
        }
    }

    private void HandleLineNavigation(int line, int? column)
    {
        if (_codeEditor is null)
        {
            return;
        }

        var pos = new TextPosition(Math.Max(1, line), Math.Max(1, column ?? 1));
        _codeEditor.SetPosition(pos, "octopus.gotoLine");
        _codeEditor.RevealPositionInCenter(pos);
    }

    private void HandleFindRequested() => _ = TriggerFind();

    private void HandleReplaceRequested() => _ = TriggerReplace();

    private void HandleStatePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_hydratingMetadata)
        {
            return;
        }

        if (Root?.Host?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            var propertyName = e.PropertyName;
            dispatcher.Post(() => ApplyStatePropertyChanged(propertyName));
            return;
        }

        ApplyStatePropertyChanged(e.PropertyName);
    }

    private void ApplyStatePropertyChanged(string? propertyName)
    {
        if (!IsMounted)
        {
            return;
        }

        if (_codeEditor is not null)
        {
            if (propertyName == nameof(AwFileTabState.GitLineChanges))
            {
                _codeEditor.SetGitLineChanges(State.GitLineChanges);
            }
            else if (propertyName == nameof(AwFileTabState.Text))
            {
                SyncCodeEditorTextFromState();
            }
            else if (propertyName == nameof(AwFileTabState.LanguageClient))
            {
                State.AttachLanguageClientTo(_codeEditor);
            }
        }

        Invalidate();
    }

    private void AttachStateDispatcherAndWatch(AwFileTabState target)
    {
        if (Root?.Host?.Dispatcher is { } dispatcher && target.UiThreadDispatcher is null)
        {
            target.UiThreadDispatcher = dispatcher.Post;
        }

        if (!target.IsRemoteFile && !target.IsWatchingLocalFile)
        {
            target.StartLocalWatch();
        }
    }

    private void SubscribeState(AwFileTabState target)
    {
        if (ReferenceEquals(_subscribedState, target))
        {
            return;
        }

        UnsubscribeState();
        _subscribedState = target;
        _subscribedState.PropertyChanged += HandleStatePropertyChanged;
        _subscribedState.LineNavigationRequested += HandleLineNavigation;
        _subscribedState.FindRequested += HandleFindRequested;
        _subscribedState.ReplaceRequested += HandleReplaceRequested;
        _subscribedState.MediaViewportResetRequested += ResetMediaPan;
    }

    private void UnsubscribeState()
    {
        if (_subscribedState is null)
        {
            return;
        }

        _subscribedState.PropertyChanged -= HandleStatePropertyChanged;
        _subscribedState.LineNavigationRequested -= HandleLineNavigation;
        _subscribedState.FindRequested -= HandleFindRequested;
        _subscribedState.ReplaceRequested -= HandleReplaceRequested;
        _subscribedState.MediaViewportResetRequested -= ResetMediaPan;
        _subscribedState = null;
    }

    private static string FormatDuration(TimeSpan duration) =>
        duration.TotalHours >= 1.0
            ? duration.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture)
            : duration.ToString(@"mm\:ss", CultureInfo.InvariantCulture);
}
