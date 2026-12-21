using AwA.Arc;
using AwAUI.Platform;
using AwAUI.Svg;
using AwAUI.UI;
using Octopus.App.Localization;
using ArcButton = AwA.Arc.Button;

namespace Octopus.App.Shell;

/// <summary>
/// Frameless custom desktop title bar supporting window drag-move, double-click maximize toggle,
/// Octopus brand logo, collapsed sidebar capsule, Quick Jump &amp; Layout Customizer triggers,
/// right-panel toggle, Settings back-to-app entry, and <see cref="WindowCaptionButtons"/> (macOS / Windows style).
/// </summary>
public sealed class AwCustomTitleBar : Component
{
    private const string AppLogoResourceName = "Octopus.App.Assets.Icon.logo.png";
    private const string AppLogoCacheKey = "octopus-app-logo";

    // Minimal geometric octopus vector used only if the embedded PNG asset cannot be loaded.
    private const string FallbackOctopusLogoSvg =
        """
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round">
          <path d="M6 11a6 6 0 1 1 12 0c0 2.1-.9 3.6-2 4.4V18a1.5 1.5 0 0 1-3 0v-1.2a5 5 0 0 1-2 0V18a1.5 1.5 0 0 1-3 0v-2.6C6.9 14.6 6 13.1 6 11Z"/>
          <path d="M6.2 14.2C4.5 15 3.5 16.4 3.5 18"/>
          <path d="M17.8 14.2c1.7.8 2.7 2.2 2.7 3.8"/>
          <circle cx="9.75" cy="11" r="1" fill="currentColor" stroke="none"/>
          <circle cx="14.25" cy="11" r="1" fill="currentColor" stroke="none"/>
        </svg>
        """;

    private static readonly ImageSource? AppLogoSource = LoadAppLogoSource();
    private static readonly SvgDocument? FallbackOctopusSvg = ParseFallbackOctopusSvg();

    private string _renderedLanguage = string.Empty;

    public AwWindowChromeController? Chrome { get; set; }

    public string Title { get; set; } = "Octopus";

    /// <summary>Optional secondary title bar label; omitted by default to keep the chrome clean.</summary>
    public string? Subtitle { get; set; }

    public string? ActiveSessionTitle { get; set; }

    public bool IsSidebarCollapsed { get; set; }

    public bool HasSidebarAttention { get; set; }

    public bool IsSettingsOpen { get; set; }

    public bool ShowCaptionButtons { get; set; } = true;

    public bool ShowRightPanelToggle { get; set; } = true;

    public Action? OnToggleSidebar { get; set; }

    public Action? OnBackFromSettings { get; set; }

    public Action? OnOpenQuickJump { get; set; }

    public Action? OnOpenLayoutCustomizer { get; set; }

    public Action? OnToggleRightPanel { get; set; }

    public Action? OnMinimize { get; set; }

    public Action? OnMaximizeRestore { get; set; }

    public Action? OnClose { get; set; }

    protected override void OnMount()
    {
        AwShellStyles.EnsureRegistered();
        AppLangResources.LanguageChanged += OnLanguageChanged;
    }

    protected override void OnUnmount()
    {
        AppLangResources.LanguageChanged -= OnLanguageChanged;
    }

    private void OnLanguageChanged(object? sender, string language) => Invalidate();

    protected override Node Build()
    {
        _renderedLanguage = AppLangResources.CurrentLanguage;

        var chrome = Chrome;
        var window = chrome?.Window ?? HostWindow;
        var captionStyle = chrome?.CaptionStyle ?? (OperatingSystem.IsMacOS() ? WindowCaptionStyle.MacOS : WindowCaptionStyle.Windows);
        var isMaximized = window?.WindowState == WindowState.Maximized;
        var leftInset = chrome?.LeftTrafficLightInset ?? 0.0;
        var showCustomCaptions = ShowCaptionButtons && (chrome?.ShowCustomCaptionButtons ?? true);

        var leftChildren = new NodeList();
        if (leftInset > 0.0)
        {
            var spacer = new Div
            {
                Style = FormattableString.Invariant($"width:{leftInset:0.##}px;height:100%;flex-shrink:0;"),
            };
            spacer.Attributes["data-slot"] = "octopus-traffic-inset";
            spacer.Attributes["data-window-region"] = "client";
            leftChildren.Add(spacer);
        }
        else if (showCustomCaptions && captionStyle == WindowCaptionStyle.MacOS)
        {
            var trafficLights = new Div
            {
                Class = "octopus-traffic-lights",
                OnPointerDown = static e => e.StopPropagation(),
                Children = [BuildCaptionButtons(captionStyle, isMaximized, window)],
            };
            trafficLights.Attributes["data-slot"] = "octopus-traffic-lights";
            trafficLights.Attributes["data-window-region"] = "client";
            leftChildren.Add(trafficLights);
        }

        if (IsSettingsOpen)
        {
            leftChildren.Add(BuildBrandNode());

            if (OnBackFromSettings is not null)
            {
                leftChildren.Add(new Div { Class = "octopus-titlebar-divider" });
                var backBtn = new Div
                {
                    Class = "octopus-titlebar-back-btn",
                    OnPointerDown = static e => e.StopPropagation(),
                    OnClick = _ => OnBackFromSettings(),
                    Children =
                    [
                        new Svg(ArcIcons.ArrowLeft) { Style = "width:13px;height:13px;flex-shrink:0;" },
                        new Text(AppLangResources.Get(AppLangResourceKind.SettingsBackToApp))
                        {
                            Style = "font-size:12px;font-weight:500;white-space:nowrap;",
                        },
                    ],
                };
                backBtn.Attributes["data-action"] = "titlebar-back-from-settings";
                backBtn.Attributes["aria-label"] = AppLangResources.Get(AppLangResourceKind.SettingsBackToApp);
                leftChildren.Add(backBtn);
            }
        }
        else if (IsSidebarCollapsed)
        {
            var expandBtn = new ArcButton
            {
                Variant = ButtonVariant.Ghost,
                Size = ControlSize.Small,
                Class = "octopus-titlebar-icon-btn octopus-collapsed-expand",
                OnClick = _ => OnToggleSidebar?.Invoke(),
                Rest = new AttributeDictionary
                {
                    ["data-action"] = "toggle-sidebar",
                    ["aria-label"] = AppLangResources.Get(AppLangResourceKind.ToggleSidebar),
                },
                Children = [new Svg(ArcIcons.PanelLeft) { Style = "width:14px;height:14px;" }],
            };

            var capsuleChildren = new NodeList
            {
                expandBtn,
                new Text(string.IsNullOrWhiteSpace(ActiveSessionTitle) ? Title : ActiveSessionTitle)
                {
                    Style = "font-size:12px;font-weight:600;color:var(--arc-foreground);white-space:nowrap;",
                },
            };

            if (HasSidebarAttention)
            {
                capsuleChildren.Add(new Div { Class = "octopus-status-dot waiting" });
            }

            var capsule = new Div
            {
                Class = "octopus-collapsed-capsule",
                OnPointerDown = static e => e.StopPropagation(),
                Children = capsuleChildren,
            };
            capsule.Attributes["data-slot"] = "octopus-collapsed-lead";
            leftChildren.Add(capsule);
        }
        else
        {
            leftChildren.Add(BuildBrandNode());

            var toggleSidebarWrap = new Div
            {
                Class = "octopus-icon-inline",
                OnPointerDown = static e => e.StopPropagation(),
                Children =
                [
                    new ArcButton
                    {
                        Variant = ButtonVariant.Ghost,
                        Size = ControlSize.Small,
                        Class = "octopus-titlebar-icon-btn",
                        OnClick = _ => OnToggleSidebar?.Invoke(),
                        Rest = new AttributeDictionary
                        {
                            ["data-action"] = "toggle-sidebar",
                            ["aria-label"] = AppLangResources.Get(AppLangResourceKind.ToggleSidebar),
                        },
                        Children = [new Svg(ArcIcons.PanelLeft) { Style = "width:14px;height:14px;" }],
                    },
                ],
            };
            leftChildren.Add(toggleSidebarWrap);
        }

        if (!string.IsNullOrWhiteSpace(Subtitle))
        {
            leftChildren.Add(new Text(Subtitle)
            {
                Style = "color:var(--arc-text-secondary);font-size:var(--arc-type-xs);margin-left:4px;white-space:nowrap;",
            });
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
                if (OnMaximizeRestore is not null)
                {
                    OnMaximizeRestore();
                }
                else if (chrome is not null)
                {
                    chrome.ToggleMaximize();
                }
                else
                {
                    window?.ToggleMaximize();
                }
            },
            Children = leftChildren,
        };
        dragStrip.Attributes["data-slot"] = "octopus-titlebar-drag";
        dragStrip.Attributes["data-window-region"] = "caption";

        var rightActions = new NodeList();
        if (!IsSettingsOpen)
        {
            if (OnOpenQuickJump is not null)
            {
                var searchLabel = AppLangResources.Get(AppLangResourceKind.SearchInProject);
                var shortcutHint = OperatingSystem.IsMacOS() ? "⌘P" : "Ctrl+P";
                var quickJumpBtn = new Div
                {
                    Class = "octopus-titlebar-search",
                    OnClick = _ => OnOpenQuickJump(),
                    Children =
                    [
                        new Svg(ArcIcons.Search) { Style = "width:13px;height:13px;flex-shrink:0;" },
                        new Text(searchLabel) { Style = "font-size:12px;white-space:nowrap;" },
                        new Div
                        {
                            Class = "octopus-titlebar-kbd",
                            Children = [new Text(shortcutHint)],
                        },
                    ],
                };
                quickJumpBtn.Attributes["data-action"] = "open-quick-jump";
                quickJumpBtn.Attributes["aria-label"] = searchLabel;
                rightActions.Add(quickJumpBtn);
            }

            if (OnOpenLayoutCustomizer is not null)
            {
                var customizerBtn = new ArcButton
                {
                    Variant = ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    Class = "octopus-titlebar-icon-btn",
                    OnClick = _ => OnOpenLayoutCustomizer(),
                    Rest = new AttributeDictionary
                    {
                        ["data-action"] = "open-layout-customizer",
                        ["aria-label"] = AppLangResources.Get(AppLangResourceKind.SettingsNavAppearance),
                    },
                    Children = [new Svg(ArcIcons.SlidersHorizontal) { Style = "width:13px;height:13px;" }],
                };
                rightActions.Add(customizerBtn);
            }

            if (ShowRightPanelToggle && OnToggleRightPanel is not null)
            {
                var rightBtn = new ArcButton
                {
                    Variant = ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    Class = "octopus-titlebar-icon-btn",
                    OnClick = _ => OnToggleRightPanel(),
                    Rest = new AttributeDictionary
                    {
                        ["data-action"] = "toggle-right-panel",
                        ["aria-label"] = AppLangResources.Get(AppLangResourceKind.ToggleRightPanel),
                    },
                    Children = [new Svg(ArcIcons.PanelRight) { Style = "width:14px;height:14px;" }],
                };
                rightActions.Add(rightBtn);
            }
        }

        if (showCustomCaptions && captionStyle == WindowCaptionStyle.Windows)
        {
            var winCaptions = new Div
            {
                Class = "octopus-win-captions",
                Children = [BuildCaptionButtons(captionStyle, isMaximized, window)],
            };
            winCaptions.Attributes["data-slot"] = "octopus-win-captions";
            rightActions.Add(winCaptions);
        }

        var topbar = new Div
        {
            Class = "octopus-titlebar",
            Children =
            [
                dragStrip,
                new Div
                {
                    Class = "octopus-titlebar-actions",
                    Children = rightActions,
                },
            ],
        };
        topbar.Attributes["data-slot"] = "octopus-topbar";
        topbar.Attributes["data-window-region"] = "caption";
        return topbar;
    }

    private Div BuildBrandNode()
    {
        var brand = new Div
        {
            Class = "octopus-titlebar-brand",
            Children =
            [
                BuildBrandLogo(),
                new Text(Title) { Class = "octopus-titlebar-brand-text" },
            ],
        };
        brand.Attributes["data-slot"] = "octopus-brand";
        return brand;
    }

    private Node BuildBrandLogo() => BuildAppLogoNode(Title);

    internal static Node BuildAppLogoNode(string alt = "Octopus", float size = 18f)
    {
        if (AppLogoSource is { } logoSource)
        {
            var image = new Image
            {
                Source = logoSource,
                Alt = alt,
                Width = size,
                Height = size,
                Class = "octopus-brand-logo",
                Style = FormattableString.Invariant($"width:{size:0.##}px;height:{size:0.##}px;"),
            };
            image.Attributes["data-slot"] = "octopus-brand-logo";
            return image;
        }

        var fallback = new Svg(FallbackOctopusSvg ?? ArcIcons.Sparkles)
        {
            Class = "octopus-brand-logo",
            Style = FormattableString.Invariant($"width:{size:0.##}px;height:{size:0.##}px;color:var(--octopus-brand-accent, #FF7A38);"),
        };
        fallback.Attributes["data-slot"] = "octopus-brand-logo";
        return fallback;
    }

    private static ImageSource? LoadAppLogoSource()
    {
        try
        {
            using var stream = typeof(AwCustomTitleBar).Assembly.GetManifestResourceStream(AppLogoResourceName);
            if (stream is null)
            {
                return null;
            }

            using var buffer = new MemoryStream(stream.CanSeek ? (int)stream.Length : 4096);
            stream.CopyTo(buffer);
            var bytes = buffer.ToArray();
            return bytes.Length > 0 ? ImageSource.FromBytes(bytes, AppLogoCacheKey) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException)
        {
            return null;
        }
    }

    private static SvgDocument? ParseFallbackOctopusSvg()
    {
        try
        {
            return SvgDocument.Parse(FallbackOctopusLogoSvg);
        }
        catch (SvgParseException)
        {
            return null;
        }
    }

    private WindowCaptionButtons BuildCaptionButtons(WindowCaptionStyle style, bool isMaximized, Window? window) =>
        new()
        {
            StyleMode = style,
            IsMaximized = isMaximized,
            CanMinimize = true,
            CanMaximize = window?.Resizable ?? true,
            CanClose = true,
            OnMinimize = () =>
            {
                if (OnMinimize is not null)
                {
                    OnMinimize();
                }
                else if (Chrome is not null)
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
                if (OnMaximizeRestore is not null)
                {
                    OnMaximizeRestore();
                }
                else if (Chrome is not null)
                {
                    Chrome.ToggleMaximize();
                }
                else
                {
                    window?.ToggleMaximize();
                }
            },
            OnClose = () =>
            {
                if (OnClose is not null)
                {
                    OnClose();
                }
                else if (Chrome is not null)
                {
                    Chrome.Close();
                }
                else
                {
                    window?.Close();
                }
            },
        };

    public static Node BuildFramelessResizeGrips(AwWindowChromeController chrome)
    {
        ArgumentNullException.ThrowIfNull(chrome);
        var edges = new (string CssClass, WindowResizeEdge Edge, string Region)[]
        {
            ("octopus-resize-grip-n", WindowResizeEdge.North, "resize-n"),
            ("octopus-resize-grip-s", WindowResizeEdge.South, "resize-s"),
            ("octopus-resize-grip-w", WindowResizeEdge.West, "resize-w"),
            ("octopus-resize-grip-e", WindowResizeEdge.East, "resize-e"),
            ("octopus-resize-grip-nw", WindowResizeEdge.NorthWest, "resize-nw"),
            ("octopus-resize-grip-ne", WindowResizeEdge.NorthEast, "resize-ne"),
            ("octopus-resize-grip-sw", WindowResizeEdge.SouthWest, "resize-sw"),
            ("octopus-resize-grip-se", WindowResizeEdge.SouthEast, "resize-se"),
        };

        var list = new NodeList();
        foreach (var (cssClass, edge, region) in edges)
        {
            var grip = new Div
            {
                Class = cssClass,
                OnPointerDown = e =>
                {
                    if (e.Button == PointerButtons.Left)
                    {
                        chrome.BeginDragResize(edge);
                    }
                },
            };
            grip.Attributes["data-resize-edge"] = edge.ToString();
            grip.Attributes["data-window-region"] = region;
            list.Add(grip);
        }

        return new Fragment(list);
    }

    protected override bool PropsEqual(Component other) =>
        other is AwCustomTitleBar o
        && ReferenceEquals(o.Chrome, Chrome)
        && string.Equals(o.Title, Title, StringComparison.Ordinal)
        && string.Equals(o.Subtitle, Subtitle, StringComparison.Ordinal)
        && string.Equals(o.ActiveSessionTitle, ActiveSessionTitle, StringComparison.Ordinal)
        && o.IsSidebarCollapsed == IsSidebarCollapsed
        && o.HasSidebarAttention == HasSidebarAttention
        && o.IsSettingsOpen == IsSettingsOpen
        && o.ShowCaptionButtons == ShowCaptionButtons
        && o.ShowRightPanelToggle == ShowRightPanelToggle
        && (o.OnBackFromSettings is not null) == (OnBackFromSettings is not null)
        && string.Equals(_renderedLanguage, AppLangResources.CurrentLanguage, StringComparison.Ordinal);

    protected override void AdoptProps(Component other)
    {
        var o = (AwCustomTitleBar)other;
        Chrome = o.Chrome;
        Title = o.Title;
        Subtitle = o.Subtitle;
        ActiveSessionTitle = o.ActiveSessionTitle;
        IsSidebarCollapsed = o.IsSidebarCollapsed;
        HasSidebarAttention = o.HasSidebarAttention;
        IsSettingsOpen = o.IsSettingsOpen;
        ShowCaptionButtons = o.ShowCaptionButtons;
        ShowRightPanelToggle = o.ShowRightPanelToggle;
        OnToggleSidebar = o.OnToggleSidebar;
        OnBackFromSettings = o.OnBackFromSettings;
        OnOpenQuickJump = o.OnOpenQuickJump;
        OnOpenLayoutCustomizer = o.OnOpenLayoutCustomizer;
        OnToggleRightPanel = o.OnToggleRightPanel;
        OnMinimize = o.OnMinimize;
        OnMaximizeRestore = o.OnMaximizeRestore;
        OnClose = o.OnClose;
    }
}
