using AwA.Arc;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Svg;
using AwAUI.UI;
using CommunityToolkit.Mvvm.ComponentModel;
using Octopus.App.Appearance;
using Octopus.App.Appearance.Overlays;
using Octopus.App.Common.Icons;
using Octopus.App.Composition;
using Octopus.App.Shell;
using Octopus.App.Localization;
using ArcButton = AwA.Arc.Button;

namespace Octopus.App.Windows;

public enum DetachedSessionKind
{
    ProjectAgent,
    ProjectTerminal,
    ProjectFile,
    ProjectPlugin,
    ProjectWebPreview,
    BotChat,
    BotFile,
    BotGroup,
}

/// <summary>
/// Observable state model for a detached standalone session window and its collapsed Floating Mini Capsule mode.
/// 1:1 AwAUI counterpart of <c>DetachedSessionWindowViewModel</c>.
/// </summary>
public sealed partial class DetachedSessionWindowModel : ObservableObject
{
    public DetachedSessionWindowModel(
        string key,
        DetachedSessionKind kind,
        string title,
        string? subtitle = null,
        string? agentId = null,
        bool hasRightPanel = false)
    {
        Key = key;
        Kind = kind;
        _title = title;
        _subtitle = subtitle ?? string.Empty;
        AgentId = agentId;
        HasRightPanel = hasRightPanel;
    }

    public string Key { get; }

    public DetachedSessionKind Kind { get; }

    public string? AgentId { get; }

    public bool HasRightPanel { get; }

    public bool ShowAgentIcon => Kind == DetachedSessionKind.ProjectAgent && !string.IsNullOrWhiteSpace(AgentId);

    [ObservableProperty]
    private string _title;

    [ObservableProperty]
    private string _subtitle;

    [ObservableProperty]
    private bool _isPinned;

    [ObservableProperty]
    private bool _isMiniCapsule;

    [ObservableProperty]
    private bool _isRightPanelOpen;

    [ObservableProperty]
    private bool _isWorking;

    [ObservableProperty]
    private bool _isWaitingApproval;

    [ObservableProperty]
    private bool _hasError;

    [ObservableProperty]
    private bool _isDone;

    [ObservableProperty]
    private bool _hasPendingApproval;

    [ObservableProperty]
    private string? _pendingApprovalSummary;

    public bool IsNormalMode => !IsMiniCapsule;

    public bool ShowCapsulePulse => IsWorking && !IsWaitingApproval;

    public string CapsuleStatusLine
    {
        get
        {
            if (HasPendingApproval && !string.IsNullOrWhiteSpace(PendingApprovalSummary))
            {
                return PendingApprovalSummary;
            }

            if (IsWaitingApproval)
            {
                return AppLangResources.Get(AppLangResourceKind.DetachedWaitingApproval);
            }

            if (IsWorking)
            {
                return AppLangResources.Get(AppLangResourceKind.DetachedWorking);
            }

            return Subtitle;
        }
    }

    public event EventHandler? Changed;

    public event EventHandler<bool>? PinChanged;

    public event EventHandler<bool>? MiniCapsuleChanged;

    public event EventHandler<bool>? RightPanelChanged;

    public event EventHandler? QuickApproveRequested;

    public event EventHandler? CloseRequested;

    public void TogglePin()
    {
        IsPinned = !IsPinned;
        PinChanged?.Invoke(this, IsPinned);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void ToggleMiniCapsule()
    {
        IsMiniCapsule = !IsMiniCapsule;
        MiniCapsuleChanged?.Invoke(this, IsMiniCapsule);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void ExpandFromCapsule()
    {
        if (!IsMiniCapsule)
        {
            return;
        }

        IsMiniCapsule = false;
        MiniCapsuleChanged?.Invoke(this, false);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void ToggleRightPanel()
    {
        if (!HasRightPanel)
        {
            return;
        }

        IsRightPanelOpen = !IsRightPanelOpen;
        RightPanelChanged?.Invoke(this, IsRightPanelOpen);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void UpdateLiveStatus(
        bool isWorking,
        bool isWaitingApproval = false,
        bool hasError = false,
        bool isDone = false,
        bool hasPendingApproval = false,
        string? pendingApprovalSummary = null)
    {
        IsWorking = isWorking;
        IsWaitingApproval = isWaitingApproval;
        HasError = hasError;
        IsDone = isDone && !isWorking && !isWaitingApproval && !hasError;
        HasPendingApproval = hasPendingApproval;
        PendingApprovalSummary = pendingApprovalSummary;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void RequestQuickApprove() => QuickApproveRequested?.Invoke(this, EventArgs.Empty);

    public void RequestClose() => CloseRequested?.Invoke(this, EventArgs.Empty);

    public static SvgDocument DefaultIconFor(DetachedSessionKind kind) => kind switch
    {
        DetachedSessionKind.ProjectTerminal => ArcIcons.Terminal,
        DetachedSessionKind.ProjectFile => ArcIcons.FileText,
        DetachedSessionKind.ProjectPlugin => ArcIcons.LayoutGrid,
        DetachedSessionKind.ProjectWebPreview => ArcIcons.Globe,
        DetachedSessionKind.BotFile => ArcIcons.FileText,
        DetachedSessionKind.BotGroup => ArcIcons.MessageSquare,
        _ => ArcIcons.Sparkles,
    };
}

/// <summary>
/// Placeholder shown inside the main workspace dock pane while its live session content is hosted in a
/// <see cref="DetachedSessionWindowHost"/>. Clicking focuses or re-attaches the standalone window.
/// </summary>
public sealed class DetachedSessionPlaceholderView : Component
{
    public string SessionTitle { get; set; } = string.Empty;

    public Action? OnFocusWindow { get; set; }

    public Action? OnReattach { get; set; }

    protected override Node Build()
    {
        var actions = new NodeList();
        if (OnFocusWindow is not null)
        {
            actions.Add(new ArcButton
            {
                Variant = ButtonVariant.Primary,
                Size = ControlSize.Small,
                OnClick = _ => OnFocusWindow(),
                Children = [new Text(AppLangResources.Get(AppLangResourceKind.DetachedWindowBadge))],
            });
        }

        if (OnReattach is not null)
        {
            actions.Add(new ArcButton
            {
                Variant = ButtonVariant.Secondary,
                Size = ControlSize.Small,
                OnClick = _ => OnReattach(),
                Children = [new Text(AppLangResources.Get(AppLangResourceKind.DetachedExpandCapsuleTip))],
            });
        }

        var root = new Div
        {
            Style = "display:flex;flex-direction:column;align-items:center;justify-content:center;width:100%;height:100%;gap:10px;padding:24px;",
            Children =
            [
                new Svg(ArcIcons.ExternalLink) { Style = "width:28px;height:28px;color:var(--arc-accent-strong);" },
                new Text(string.IsNullOrWhiteSpace(SessionTitle)
                    ? AppLangResources.Get(AppLangResourceKind.DetachedPlaceholderTitle)
                    : SessionTitle)
                {
                    Style = "font-size:15px;font-weight:600;color:var(--arc-foreground);",
                },
                new Text(AppLangResources.Get(AppLangResourceKind.DetachedPlaceholderDescription))
                {
                    Style = "font-size:12.5px;color:var(--arc-text-secondary);",
                },
                new Div
                {
                    Style = "display:flex;flex-direction:row;gap:8px;margin-top:6px;",
                    Children = actions,
                },
            ],
        };
        root.Attributes["data-slot"] = "detached-placeholder";
        return root;
    }

    protected override bool PropsEqual(Component other) =>
        other is DetachedSessionPlaceholderView o
        && string.Equals(o.SessionTitle, SessionTitle, StringComparison.Ordinal);

    protected override void AdoptProps(Component other)
    {
        var o = (DetachedSessionPlaceholderView)other;
        SessionTitle = o.SessionTitle;
        OnFocusWindow = o.OnFocusWindow;
        OnReattach = o.OnReattach;
    }
}

/// <summary>
/// Frameless standalone session window host supporting seamless switching between expanded Normal mode
/// and collapsed Floating Mini Capsule mode, pin/topmost toggling, optional right drawer, and inline Quick Approve.
/// 1:1 AwAUI counterpart of <c>DetachedSessionWindow</c> &amp; <c>DetachedWindowService</c>.
/// </summary>
public sealed class DetachedSessionWindowHost : Component
{
    public static readonly Size NormalDefaultSize = new(960, 680);
    public static readonly Size CapsuleDefaultSize = new(340, 56);

    private Size _savedNormalSize = NormalDefaultSize;
    private AwThemeService? _subscribedThemeService;

    public DetachedSessionWindowModel? Model { get; set; }

    public AwWindowChromeController? Chrome { get; set; }

    public AwThemeService? ThemeService { get; set; }

    public Node? SessionContent { get; set; }

    public Node? RightDrawerContent { get; set; }

    protected override void OnMount()
    {
        AwShellStyles.EnsureRegistered();
        AttachThemeToRoot();
        if (Model is not null)
        {
            Model.Changed += OnModelChanged;
            Model.PinChanged += OnPinChanged;
            Model.MiniCapsuleChanged += OnMiniCapsuleChanged;
            Model.CloseRequested += OnCloseRequested;
        }

        Chrome?.Changed += OnChromeChanged;
    }

    protected override void OnUnmount()
    {
        _subscribedThemeService?.ThemeApplied -= OnThemeApplied;
        _subscribedThemeService = null;

        if (Model is not null)
        {
            Model.Changed -= OnModelChanged;
            Model.PinChanged -= OnPinChanged;
            Model.MiniCapsuleChanged -= OnMiniCapsuleChanged;
            Model.CloseRequested -= OnCloseRequested;
        }

        Chrome?.Changed -= OnChromeChanged;
    }

    public static Window CreateDetachedWindow(
        DetachedSessionWindowModel model,
        Node sessionContent,
        Node? rightDrawerContent = null,
        Window? owner = null,
        AwThemeService? themeService = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(sessionContent);

        var decorations = model.IsMiniCapsule
            ? WindowDecorations.None
            : AwWindowChromeController.PreferredFramelessDecorations;

        var window = new Window(new WindowOptions
        {
            Title = model.Title,
            Size = model.IsMiniCapsule ? CapsuleDefaultSize : NormalDefaultSize,
            MinWidth = model.IsMiniCapsule ? 260 : 460,
            MinHeight = model.IsMiniCapsule ? 48 : 340,
            Decorations = decorations,
            Topmost = model.IsPinned || model.IsMiniCapsule,
            StartupLocation = owner is not null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
        });

        var resolvedThemeService = themeService
            ?? (AwAppHost.IsInitialized ? AwAppHost.TryGetExisting<AwThemeService>() : null);
        var chrome = new AwWindowChromeController();
        chrome.Attach(window, decorations);
        window.Content = new DetachedSessionWindowHost
        {
            Model = model,
            Chrome = chrome,
            ThemeService = resolvedThemeService,
            SessionContent = sessionContent,
            RightDrawerContent = rightDrawerContent,
        };
        return window;
    }

    private void AttachThemeToRoot()
    {
        if (Root is null)
        {
            return;
        }

        var themeService = ThemeService
            ?? (AwAppHost.IsInitialized ? AwAppHost.TryGetExisting<AwThemeService>() : null);
        if (themeService is not null)
        {
            themeService.Attach(Root);
            if (!ReferenceEquals(_subscribedThemeService, themeService))
            {
                _subscribedThemeService?.ThemeApplied -= OnThemeApplied;

                _subscribedThemeService = themeService;
                _subscribedThemeService.ThemeApplied += OnThemeApplied;
            }
        }
        else
        {
            ArcTheme.Attach(Root);
        }
    }

    private void OnThemeApplied(object? sender, ArcThemeState state) => Invalidate();

    private void OnModelChanged(object? sender, EventArgs e) => Invalidate();

    private void OnChromeChanged(object? sender, EventArgs e) => Invalidate();

    private void OnPinChanged(object? sender, bool pinned)
    {
        var window = Chrome?.Window ?? HostWindow;
        if (window is not null && !window.IsClosed)
        {
            window.Topmost = pinned || (Model?.IsMiniCapsule == true);
        }
    }

    private void OnMiniCapsuleChanged(object? sender, bool isCapsule)
    {
        var window = Chrome?.Window ?? HostWindow;
        if (window is null || window.IsClosed)
        {
            return;
        }

        if (isCapsule)
        {
            if (window.ClientSize.Width > 360 && window.ClientSize.Height > 120)
            {
                _savedNormalSize = window.ClientSize;
            }

            window.MinWidth = 260;
            window.MinHeight = 48;
            window.Topmost = true;
            window.Resize(CapsuleDefaultSize);
        }
        else
        {
            window.MinWidth = 460;
            window.MinHeight = 340;
            window.Topmost = Model?.IsPinned ?? false;
            window.Resize(_savedNormalSize);
        }
    }

    private void OnCloseRequested(object? sender, EventArgs e)
    {
        if (Chrome is not null)
        {
            Chrome.Close();
        }
        else
        {
            HostWindow?.Close();
        }
    }

    protected override Node Build()
    {
        var model = Model;
        if (model is null)
        {
            return new Div { Style = "width:100%;height:100%;" };
        }

        return model.IsMiniCapsule ? BuildMiniCapsule(model) : BuildNormalWindow(model);
    }

    private Div BuildNormalWindow(DetachedSessionWindowModel model)
    {
        var chrome = Chrome;
        var window = chrome?.Window ?? HostWindow;
        var captionStyle = chrome?.CaptionStyle ?? (OperatingSystem.IsMacOS() ? WindowCaptionStyle.MacOS : WindowCaptionStyle.Windows);
        var leftInset = chrome?.LeftTrafficLightInset ?? 0.0;
        var showCustomCaptions = chrome?.ShowCustomCaptionButtons ?? (captionStyle != WindowCaptionStyle.MacOS);

        var identityChildren = new NodeList
        {
            model.ShowAgentIcon
                ? new AgentIcon { AgentId = model.AgentId, AgentName = model.Title, Size = 16 }
                : new Svg(DetachedSessionWindowModel.DefaultIconFor(model.Kind)) { Style = "width:14px;height:14px;color:var(--arc-text-secondary);" },
            new Text(model.Title) { Style = "font-size:12.5px;font-weight:600;color:var(--arc-foreground);" },
        };

        if (!string.IsNullOrWhiteSpace(model.Subtitle))
        {
            identityChildren.Add(new Text("·") { Style = "font-size:11px;color:var(--arc-text-muted);" });
            identityChildren.Add(new Text(model.Subtitle) { Style = "font-size:11.5px;color:var(--arc-text-muted);" });
        }

        AppendStatusDot(identityChildren, model);

        var leftChromeChildren = new NodeList();
        if (leftInset > 0.0)
        {
            var insetSpacer = new Div
            {
                Style = FormattableString.Invariant($"width:{leftInset:0.##}px;height:100%;flex-shrink:0;"),
            };
            insetSpacer.Attributes["data-slot"] = "detached-traffic-inset";
            insetSpacer.Attributes["data-window-region"] = "client";
            leftChromeChildren.Add(insetSpacer);
        }
        else if (showCustomCaptions && captionStyle == WindowCaptionStyle.MacOS)
        {
            var trafficLights = new Div
            {
                Class = "octopus-traffic-lights",
                OnPointerDown = static e => e.StopPropagation(),
                Children = [BuildDetachedCaptionButtons(captionStyle, window, model)],
            };
            trafficLights.Attributes["data-window-region"] = "client";
            leftChromeChildren.Add(trafficLights);
        }

        var identityCapsule = new Div
        {
            Class = "octopus-collapsed-capsule",
            OnPointerDown = static e => e.StopPropagation(),
            Children = identityChildren,
        };
        identityCapsule.Attributes["data-window-region"] = "client";
        leftChromeChildren.Add(identityCapsule);

        var rightTools = new NodeList
        {
            new ArcButton
            {
                Variant = model.IsPinned ? ButtonVariant.Secondary : ButtonVariant.Ghost,
                Size = ControlSize.Small,
                OnClick = _ => model.TogglePin(),
                Rest = new AttributeDictionary { ["data-window-region"] = "client" },
                Children = [new Svg(ArcIcons.Pin) { Style = "width:13px;height:13px;" }],
            },
            new ArcButton
            {
                Variant = ButtonVariant.Ghost,
                Size = ControlSize.Small,
                OnClick = _ => model.ToggleMiniCapsule(),
                Rest = new AttributeDictionary { ["data-window-region"] = "client" },
                Children = [new Svg(ArcIcons.Minimize2) { Style = "width:13px;height:13px;" }],
            },
        };

        if (model.HasRightPanel)
        {
            rightTools.Add(new ArcButton
            {
                Variant = model.IsRightPanelOpen ? ButtonVariant.Secondary : ButtonVariant.Ghost,
                Size = ControlSize.Small,
                OnClick = _ => model.ToggleRightPanel(),
                Rest = new AttributeDictionary { ["data-window-region"] = "client" },
                Children = [new Svg(ArcIcons.PanelRight) { Style = "width:13px;height:13px;" }],
            });
        }

        if (showCustomCaptions && captionStyle != WindowCaptionStyle.MacOS)
        {
            var winCaptions = new Div
            {
                Class = "octopus-win-captions",
                OnPointerDown = static e => e.StopPropagation(),
                Children = [BuildDetachedCaptionButtons(captionStyle, window, model)],
            };
            winCaptions.Attributes["data-slot"] = "detached-win-captions";
            rightTools.Add(winCaptions);
        }

        var dragStrip = new Div
        {
            Class = "octopus-titlebar-drag",
            OnPointerDown = e =>
            {
                if (e.Button == PointerButtons.Left)
                {
                    if (chrome is not null)
                    {
                        chrome.BeginDragMove();
                    }
                    else
                    {
                        window?.BeginDragMove();
                    }
                }
            },
            OnDoubleTap = _ =>
            {
                if (chrome is not null)
                {
                    chrome.ToggleMaximize();
                }
                else
                {
                    window?.ToggleMaximize();
                }
            },
            Children = leftChromeChildren,
        };
        dragStrip.Attributes["data-window-region"] = "caption";

        var topChrome = new Div
        {
            Key = "detached-normal-chrome",
            Class = "octopus-titlebar",
            Children =
            [
                dragStrip,
                new Div { Class = "octopus-titlebar-actions", Children = rightTools },
            ],
        };
        topChrome.Attributes["data-slot"] = "detached-normal-chrome";
        topChrome.Attributes["data-window-region"] = "caption";

        Node? resolvedSessionContent = null;
        if (SessionContent is not null)
        {
            var mountedRoot = FindMountedRoot(SessionContent);
            if (mountedRoot is null || ReferenceEquals(mountedRoot, Root))
            {
                resolvedSessionContent = SessionContent;
            }
        }

        var bodyChildren = new NodeList
        {
            new Div
            {
                Key = "detached-session-content",
                Style = "flex:1;min-width:0;min-height:0;background-color:var(--octopus-theme-workspace-background,var(--arc-background));",
                Children = resolvedSessionContent is not null ? [resolvedSessionContent] : [],
            },
        };

        if (model.HasRightPanel && model.IsRightPanelOpen && RightDrawerContent is not null)
        {
            var drawerMountedRoot = FindMountedRoot(RightDrawerContent);
            if (drawerMountedRoot is null || ReferenceEquals(drawerMountedRoot, Root))
            {
                bodyChildren.Add(new Div
                {
                    Key = "detached-right-drawer",
                    Style = "width:280px;flex-shrink:0;border-left:1px solid var(--arc-border-subtle);background-color:var(--octopus-theme-panel-background,var(--arc-surface-muted));",
                    Children = [RightDrawerContent],
                });
            }
        }

        var rootChildren = new NodeList
        {
            new AwThemeAmbientGridOverlay(),
            topChrome,
            new Div
            {
                Key = "detached-normal-body",
                Style = "display:flex;flex-direction:row;flex:1;min-height:0;",
                Children = bodyChildren,
            },
        };

        if (chrome is { ShowResizeGrips: true })
        {
            rootChildren.Add(AwCustomTitleBar.BuildFramelessResizeGrips(chrome));
        }

        var normalRoot = new Div
        {
            Key = "detached-normal",
            Class = "octopus-shell-root",
            Children = rootChildren,
        };
        normalRoot.Attributes["data-slot"] = "detached-normal";
        return normalRoot;
    }

    private WindowCaptionButtons BuildDetachedCaptionButtons(
        WindowCaptionStyle captionStyle,
        Window? window,
        DetachedSessionWindowModel model) =>
        new()
        {
            StyleMode = captionStyle,
            IsMaximized = window?.WindowState == WindowState.Maximized,
            CanMinimize = true,
            CanMaximize = window?.Resizable ?? true,
            CanClose = true,
            OnMinimize = () =>
            {
                if (Chrome is not null)
                {
                    Chrome.Minimize();
                }
                else
                {
                    window?.Minimize();
                }
            },
            OnMaximizeRestore = () =>
            {
                if (Chrome is not null)
                {
                    Chrome.ToggleMaximize();
                }
                else
                {
                    window?.ToggleMaximize();
                }
            },
            OnClose = () => model.RequestClose(),
        };

    private Div BuildMiniCapsule(DetachedSessionWindowModel model)
    {
        var window = Chrome?.Window ?? HostWindow;
        var capsuleClass = "octopus-detached-capsule";
        if (model.IsWaitingApproval)
        {
            capsuleClass += " waiting";
        }
        else if (model.ShowCapsulePulse)
        {
            capsuleClass += " working";
        }

        var titleRow = new NodeList
        {
            new Text(model.Title) { Style = "font-size:12.5px;font-weight:600;color:var(--arc-foreground);" },
        };
        AppendStatusDot(titleRow, model);

        var children = new NodeList
        {
            new AwThemeGlassBackdrop { CornerRadius = 24, BlurSigma = 0, SheenOpacity = 0.85 },
            new Div
            {
                Style = "display:flex;align-items:center;justify-content:center;width:26px;height:26px;border-radius:13px;background-color:var(--arc-surface-muted);flex-shrink:0;",
                Children =
                [
                    model.ShowAgentIcon
                        ? new AgentIcon { AgentId = model.AgentId, AgentName = model.Title, Size = 16 }
                        : new Svg(DetachedSessionWindowModel.DefaultIconFor(model.Kind)) { Style = "width:14px;height:14px;" },
                ],
            },
            new Div
            {
                Style = "display:flex;flex-direction:column;flex:1;min-width:0;",
                Children =
                [
                    new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:6px;", Children = titleRow },
                    new Text(model.CapsuleStatusLine) { Style = "font-size:11px;color:var(--arc-text-secondary);" },
                ],
            },
        };

        if (model.HasPendingApproval)
        {
            children.Add(new ArcButton
            {
                Variant = ButtonVariant.Primary,
                Size = ControlSize.Small,
                OnClick = _ => model.RequestQuickApprove(),
                Children =
                [
                    new Svg(ArcIcons.Check) { Style = "width:12px;height:12px;margin-right:4px;" },
                    new Text(AppLangResources.Get(AppLangResourceKind.DetachedQuickApprove)),
                ],
            });
        }

        children.Add(new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:2px;flex-shrink:0;",
            Children =
            [
                new ArcButton
                {
                    Variant = ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    OnClick = _ => model.ExpandFromCapsule(),
                    Children = [new Svg(ArcIcons.Maximize2) { Style = "width:13px;height:13px;" }],
                },
                new ArcButton
                {
                    Variant = ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    OnClick = _ => model.RequestClose(),
                    Children = [new Svg(ArcIcons.X) { Style = "width:13px;height:13px;" }],
                },
            ],
        });

        children.Add(new AwThemeGlassRimOverlay { CornerRadius = 24, IntensityScale = 0.9 });

        var capsule = new Div
        {
            Key = "detached-capsule",
            Class = capsuleClass,
            OnPointerDown = e =>
            {
                if (e.Button == PointerButtons.Left)
                {
                    window?.BeginDragMove();
                }
            },
            Children = children,
        };
        capsule.Attributes["data-slot"] = "detached-capsule";
        return capsule;
    }

    internal static UIRoot? FindMountedRoot(Node? node)
    {
        if (node is null)
        {
            return null;
        }

        if (node is Component component)
        {
            return component.IsMounted ? component.Root : null;
        }

        var children = node switch
        {
            ElementNode element => element.Children,
            Fragment fragment => fragment.Children,
            Portal portal => portal.Children,
            _ => null,
        };

        if (children is null)
        {
            return null;
        }

        for (var i = 0; i < children.Count; i++)
        {
            if (FindMountedRoot(children[i]) is { } mountedRoot)
            {
                return mountedRoot;
            }
        }

        return null;
    }

    private static void AppendStatusDot(NodeList target, DetachedSessionWindowModel model)
    {
        if (model.IsWaitingApproval)
        {
            target.Add(new Div { Class = "octopus-status-dot waiting" });
        }
        else if (model.ShowCapsulePulse)
        {
            target.Add(new Div { Class = "octopus-status-dot working" });
        }
        else if (model.HasError)
        {
            target.Add(new Div { Class = "octopus-status-dot danger" });
        }
        else if (model.IsDone)
        {
            target.Add(new Div { Class = "octopus-status-dot online" });
        }
    }

    protected override bool PropsEqual(Component other) =>
        other is DetachedSessionWindowHost o
        && ReferenceEquals(o.Model, Model)
        && ReferenceEquals(o.Chrome, Chrome)
        && ReferenceEquals(o.ThemeService, ThemeService)
        && ReferenceEquals(o.SessionContent, SessionContent)
        && ReferenceEquals(o.RightDrawerContent, RightDrawerContent);

    protected override void AdoptProps(Component other)
    {
        var o = (DetachedSessionWindowHost)other;
        if (!ReferenceEquals(Model, o.Model))
        {
            if (IsMounted && Model is not null)
            {
                Model.Changed -= OnModelChanged;
                Model.PinChanged -= OnPinChanged;
                Model.MiniCapsuleChanged -= OnMiniCapsuleChanged;
                Model.CloseRequested -= OnCloseRequested;
            }

            Model = o.Model;
            if (IsMounted && Model is not null)
            {
                Model.Changed += OnModelChanged;
                Model.PinChanged += OnPinChanged;
                Model.MiniCapsuleChanged += OnMiniCapsuleChanged;
                Model.CloseRequested += OnCloseRequested;
            }
        }

        if (!ReferenceEquals(Chrome, o.Chrome))
        {
            if (IsMounted && Chrome is not null)
            {
                Chrome.Changed -= OnChromeChanged;
            }

            Chrome = o.Chrome;
            if (IsMounted && Chrome is not null)
            {
                Chrome.Changed += OnChromeChanged;
            }
        }

        if (!ReferenceEquals(ThemeService, o.ThemeService))
        {
            ThemeService = o.ThemeService;
            if (IsMounted)
            {
                AttachThemeToRoot();
            }
        }

        SessionContent = o.SessionContent;
        RightDrawerContent = o.RightDrawerContent;
    }
}
