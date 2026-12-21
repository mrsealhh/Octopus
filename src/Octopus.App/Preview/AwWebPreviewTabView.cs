using System.ComponentModel;
using System.Globalization;
using AwA.Arc;
using AwAUI.UI;
using AwAUI.WebView;
using Octopus.App.Localization;
using ArcButton = AwA.Arc.Button;
using ArcInput = AwA.Arc.Input;
using Component = AwAUI.UI.Component;

namespace Octopus.App.Preview;

/// <summary>
/// Built-in AwAUI Web / HTML Preview tab backed by <see cref="WebView"/> with
/// <c>AutoFreezeOnOverlay = true</c> unconditionally enabled so overlays and context menus never suffer
/// native airspace occlusion (#408). Supports active HTTP(S) and <c>file://</c> navigation (#387),
/// viewport presets, DevTools, external open, HTML file actions, and <see cref="HeadlessWebViewBackend"/> injection.
/// </summary>
public sealed class AwWebPreviewTabView : Component
{
    private AwWebPreviewTabState? _subscribedState;
    private WebView? _webView;

    public AwWebPreviewTabState State { get; set; } = new();

    /// <summary>The rendered <see cref="WebView"/> component instance when the surface is visible.</summary>
    public WebView? ActiveWebView => _webView;

    /// <summary>Always <see langword="true"/>: guarantees zero airspace occlusion when overlays open.</summary>
    public bool IsAutoFreezeOnOverlayEnabled => _webView?.AutoFreezeOnOverlay ?? State.Controller.AutoFreezeOnOverlay;

    protected override void OnMount()
    {
        State.Controller.AutoFreezeOnOverlay = true;
        SubscribeState(State);
    }

    protected override void OnUnmount()
    {
        UnsubscribeState();
        _webView = null;
    }

    protected override Node Build()
    {
        State.Controller.AutoFreezeOnOverlay = true;
        SubscribeState(State);

        var root = new Div
        {
            Attributes =
            {
                ["data-slot"] = "web-preview-tab-view",
                ["data-autofreeze"] = "true",
                ["data-viewport"] = State.ViewportPreset.ToString().ToLowerInvariant(),
            },
            Style = "display: flex; flex-direction: column; width: 100%; height: 100%; "
                + "background-color: var(--arc-background); min-height: 0;",
            Children = { BuildToolbar() },
        };

        if (State.HasPolicyError)
        {
            root.Children.Add(new Div
            {
                Attributes = { ["data-slot"] = "web-preview-policy-alert" },
                Style = "padding: 8px 12px 0 12px;",
                Children =
                {
                    new Alert
                    {
                        Tone = AlertTone.Warning,
                        Title = AppLangResources.Get(AppLangResourceKind.WebPreviewPolicyBlockedTitle),
                        Description = State.PolicyErrorMessage,
                    },
                },
            });
        }

        root.Children.Add(new Div
        {
            Attributes = { ["data-slot"] = "web-preview-stage" },
            Style = "display: flex; flex: 1; min-height: 0; width: 100%; align-items: stretch; justify-content: center;",
            Children = { BuildStageContent() },
        });

        return root;
    }

    protected override bool PropsEqual(Component other) => false;

    protected override void AdoptProps(Component other)
    {
        var o = (AwWebPreviewTabView)other;
        State = o.State;
        State.Controller.AutoFreezeOnOverlay = true;
        SubscribeState(State);
    }

    private Node BuildToolbar()
    {
        var navButtons = new Div
        {
            Style = "display: flex; flex-direction: row; align-items: center; gap: 2px; flex-shrink: 0;",
            Children =
            {
                new ArcButton
                {
                    Variant = ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    Disabled = !State.CanGoBack,
                    OnClick = _ => State.GoBack(),
                    Rest = new AttributeDictionary
                    {
                        ["data-slot"] = "web-preview-back",
                        ["aria-label"] = AppLangResources.Get(AppLangResourceKind.WebPreviewBack),
                    },
                    Children = new NodeList { new Icon { Document = ArcIcons.ArrowLeft, Size = "14px" } },
                },
                new ArcButton
                {
                    Variant = ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    Disabled = !State.CanGoForward,
                    OnClick = _ => State.GoForward(),
                    Rest = new AttributeDictionary
                    {
                        ["data-slot"] = "web-preview-forward",
                        ["aria-label"] = AppLangResources.Get(AppLangResourceKind.WebPreviewForward),
                    },
                    Children = new NodeList { new Icon { Document = ArcIcons.ArrowRight, Size = "14px" } },
                },
                State.IsLoading
                    ? new ArcButton
                    {
                        Variant = ButtonVariant.Ghost,
                        Size = ControlSize.Small,
                        OnClick = _ => State.StopLoading(),
                        Rest = new AttributeDictionary
                        {
                            ["data-slot"] = "web-preview-stop",
                            ["aria-label"] = AppLangResources.Get(AppLangResourceKind.Cancel),
                        },
                        Children = new NodeList { new Icon { Document = ArcIcons.X, Size = "14px" } },
                    }
                    : new ArcButton
                    {
                        Variant = ButtonVariant.Ghost,
                        Size = ControlSize.Small,
                        OnClick = _ => State.Reload(),
                        Rest = new AttributeDictionary
                        {
                            ["data-slot"] = "web-preview-reload",
                            ["aria-label"] = AppLangResources.Get(AppLangResourceKind.WebPreviewReload),
                        },
                        Children = new NodeList { new Icon { Document = ArcIcons.RotateCw, Size = "14px" } },
                    },
            },
        };

        if (State.IsLoading)
        {
            navButtons.Children.Add(new Div
            {
                Attributes = { ["data-slot"] = "web-preview-loading-indicator" },
                Style = "display: inline-flex; align-items: center; justify-content: center; padding: 0 4px;",
                Children =
                {
                    new ProgressRing
                    {
                        Indeterminate = true,
                        Size = 14f,
                    },
                },
            });
        }

        var addressRow = new Div
        {
            Style = "display: flex; flex-direction: row; align-items: center; flex: 1; min-width: 0; gap: 6px;",
        };

        if (State.IsLocalHtmlFile && !string.IsNullOrWhiteSpace(State.LocalFileName))
        {
            var htmlChip = new Div
            {
                Attributes = { ["data-slot"] = "html-preview-file-badge" },
                Children =
                {
                    new ContextMenu
                    {
                        Items = BuildHtmlFileActionMenuItems(),
                        Children = new NodeList
                        {
                            new Badge
                            {
                                Variant = BadgeVariant.Accent,
                                Children = new NodeList { new Text(State.LocalFileName!) },
                            },
                        },
                    },
                },
            };
            addressRow.Children.Add(htmlChip);
        }

        addressRow.Children.Add(new ArcInput
        {
            Size = ControlSize.Small,
            Value = State.AddressText,
            Placeholder = AppLangResources.Get(AppLangResourceKind.WebPreviewAddressPlaceholder),
            ValueChanged = v => State.AddressText = v,
            OnSubmit = e => State.NavigateToInput(e.Value),
            Class = "flex-1",
            Rest = new AttributeDictionary { ["data-slot"] = "web-preview-address" },
        });

        var rightControls = new Div
        {
            Style = "display: flex; flex-direction: row; align-items: center; gap: 4px; flex-shrink: 0;",
            Children =
            {
                new ArcButton
                {
                    Variant = State.ViewportPreset == AwPreviewViewportPreset.Desktop ? ButtonVariant.Secondary : ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    OnClick = _ => State.ViewportPreset = AwPreviewViewportPreset.Desktop,
                    Rest = new AttributeDictionary { ["data-slot"] = "web-preview-vp-desktop" },
                    Children = new NodeList { new Icon { Document = ArcIcons.Monitor, Size = "14px" } },
                },
                new ArcButton
                {
                    Variant = State.ViewportPreset == AwPreviewViewportPreset.Tablet ? ButtonVariant.Secondary : ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    OnClick = _ => State.ViewportPreset = AwPreviewViewportPreset.Tablet,
                    Rest = new AttributeDictionary { ["data-slot"] = "web-preview-vp-tablet" },
                    Children = new NodeList { new Icon { Document = ArcIcons.Laptop, Size = "14px" } },
                },
                new ArcButton
                {
                    Variant = State.ViewportPreset == AwPreviewViewportPreset.Mobile ? ButtonVariant.Secondary : ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    OnClick = _ => State.ViewportPreset = AwPreviewViewportPreset.Mobile,
                    Rest = new AttributeDictionary { ["data-slot"] = "web-preview-vp-mobile" },
                    Children = new NodeList { new Icon { Document = ArcIcons.Smartphone, Size = "14px" } },
                },
                new ArcButton
                {
                    Variant = ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    OnClick = _ => State.OpenDevTools(),
                    Rest = new AttributeDictionary { ["data-slot"] = "web-preview-devtools", ["aria-label"] = "DevTools" },
                    Children = new NodeList { new Icon { Document = ArcIcons.Wrench, Size = "14px" } },
                },
                new ArcButton
                {
                    Variant = ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    Disabled = !State.CanOpenExternal,
                    OnClick = e =>
                    {
                        _ = State.OpenExternalAsync();
                    },
                    Rest = new AttributeDictionary
                    {
                        ["data-slot"] = "web-preview-open-external",
                        ["aria-label"] = AppLangResources.Get(AppLangResourceKind.WebPreviewOpenExternal),
                    },
                    Children = new NodeList { new Icon { Document = ArcIcons.ExternalLink, Size = "14px" } },
                },
            },
        };

        if (State.IsLocalHtmlFile)
        {
            rightControls.Children.Add(new Div
            {
                Attributes = { ["data-slot"] = "html-preview-file-actions" },
                Children =
                {
                    new DropdownMenu
                    {
                        Trigger = new ArcButton
                        {
                            Variant = ButtonVariant.Ghost,
                            Size = ControlSize.Small,
                            Children = new NodeList { new Icon { Document = ArcIcons.Ellipsis, Size = "14px" } },
                        },
                        Items = BuildHtmlFileActionMenuItems(),
                    },
                },
            });
        }

        return new Div
        {
            Attributes = { ["data-slot"] = "web-preview-toolbar" },
            Style = "display: flex; flex-direction: row; align-items: center; gap: 6px; padding: 6px 8px; "
                + "background-color: var(--arc-surface-muted); border-bottom: 1px solid var(--arc-border-subtle);",
            Children = { navButtons, addressRow, rightControls },
        };
    }

    private IReadOnlyList<ArcMenuItem> BuildHtmlFileActionMenuItems()
    {
        return
        [
            new ArcMenuItem(
                Id: "copy-path",
                Label: AppLangResources.Get(AppLangResourceKind.ExplorerCopyPath),
                Icon: ArcIcons.Copy,
                OnClick: () => _ = State.CopyFilePathAsync()),
            new ArcMenuItem(
                Id: "copy-relative-path",
                Label: AppLangResources.Get(AppLangResourceKind.ExplorerCopyRelativePath),
                Icon: ArcIcons.FileCode,
                OnClick: () => _ = State.CopyRelativePathAsync()),
            new ArcMenuItem(
                Id: "reveal-file",
                Label: AppLangResources.Get(AppLangResourceKind.RevealInFileManager),
                Icon: ArcIcons.FolderOpen,
                OnClick: () => _ = State.RevealInFileManagerAsync()),
        ];
    }

    private Node BuildStageContent()
    {
        if (State.IsDeferredRestore)
        {
            return new Div
            {
                Attributes = { ["data-slot"] = "web-preview-deferred" },
                Style = "display: flex; flex-direction: column; align-items: center; justify-content: center; gap: 10px; padding: 24px;",
                Children =
                {
                    new Icon { Document = ArcIcons.Globe, Size = "26px" },
                    new Span { Children = { new Text(State.AddressText) } },
                    new ArcButton
                    {
                        Variant = ButtonVariant.Primary,
                        Size = ControlSize.Small,
                        OnClick = _ => State.LoadNow(),
                        Children = new NodeList { new Text(AppLangResources.Get(AppLangResourceKind.WebPreviewLoadNow)) },
                    },
                },
            };
        }

        if (State.HasLoadError)
        {
            return new Div
            {
                Attributes = { ["data-slot"] = "web-preview-load-error" },
                Style = "display: flex; flex-direction: column; align-items: center; justify-content: center; gap: 10px; padding: 24px;",
                Children =
                {
                    new Alert
                    {
                        Tone = AlertTone.Warning,
                        Title = AppLangResources.Get(AppLangResourceKind.WebPreviewLoadFailedTitle),
                        Description = State.LoadErrorMessage,
                    },
                    new ArcButton
                    {
                        Variant = ButtonVariant.Primary,
                        Size = ControlSize.Small,
                        OnClick = _ => State.Reload(),
                        Children = new NodeList { new Text(AppLangResources.Get(AppLangResourceKind.WebPreviewRetry)) },
                    },
                },
            };
        }

        if (State.IsBlankState)
        {
            return new Div
            {
                Attributes = { ["data-slot"] = "web-preview-blank" },
                Style = "display: flex; align-items: center; justify-content: center; flex: 1; padding: 24px;",
                Children =
                {
                    new EmptyState
                    {
                        Icon = ArcIcons.Globe,
                        Title = AppLangResources.Get(AppLangResourceKind.WebPreviewEmptyTitle),
                        Description = AppLangResources.Get(AppLangResourceKind.WebPreviewEmptyHint),
                    },
                },
            };
        }

        float? width = State.ViewportPreset switch
        {
            AwPreviewViewportPreset.Tablet => AwWebPreviewTabState.TabletViewportWidth,
            AwPreviewViewportPreset.Mobile => AwWebPreviewTabState.MobileViewportWidth,
            _ => null,
        };
        float? height = State.ViewportPreset switch
        {
            AwPreviewViewportPreset.Tablet => AwWebPreviewTabState.TabletViewportHeight,
            AwPreviewViewportPreset.Mobile => AwWebPreviewTabState.MobileViewportHeight,
            _ => null,
        };

        var webView = new WebView
        {
            AutoFreezeOnOverlay = true,
            Controller = State.Controller,
            Backend = State.Backend,
            Source = State.CurrentUri,
            Width = width,
            Height = height,
            Style = width is null ? "flex: 1; width: 100%; height: 100%;" : string.Empty,
            AriaLabel = State.PageTitle ?? State.LocalFileName ?? State.CurrentUrl ?? "Web Preview",
            OnTitleChanged = title => State.PageTitle = title,
            OnNavigationStarting = args =>
            {
                var decision = AwPreviewUrlPolicy.Evaluate(args.Uri.AbsoluteUri);
                if (decision.Kind == AwPreviewUrlDecisionKind.Deny)
                {
                    args.Cancel = true;
                    State.PolicyErrorMessage = decision.Reason;
                    return;
                }

                if (State.ShouldHandOffExternalNavigation(args.Uri))
                {
                    args.Cancel = true;
                    _ = State.OpenExternalUriAsync(args.Uri);
                    return;
                }

                State.IsLoading = true;
            },
            OnNavigationCompleted = args =>
            {
                State.IsLoading = false;
                State.CanGoBack = State.Controller.CanGoBack;
                State.CanGoForward = State.Controller.CanGoForward;
                if (!args.IsSuccess && !string.IsNullOrWhiteSpace(args.ErrorMessage))
                {
                    State.LoadErrorMessage = args.ErrorMessage;
                }
            },
        };
        _webView = webView;

        var frameStyle = width is { } w && height is { } h
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"width: {w:0}px; height: {h:0}px; border: 1px solid var(--arc-border); border-radius: var(--arc-radius-control); overflow: hidden; margin: 12px auto;")
            : "display: flex; flex: 1; width: 100%; height: 100%;";

        return new Div
        {
            Attributes = { ["data-slot"] = "web-preview-surface" },
            Style = frameStyle,
            Children = { webView },
        };
    }

    private void HandleStatePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        Invalidate();
    }

    private void SubscribeState(AwWebPreviewTabState target)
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
}
