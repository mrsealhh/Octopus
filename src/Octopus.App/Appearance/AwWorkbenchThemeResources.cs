using System.Globalization;
using AwA.Arc;
using AwAUI;
using Octopus.Core.Plugins;
using Octopus.Plugins.Themes;

namespace Octopus.App.Appearance;

/// <summary>Runtime window glass and accessibility state forwarded into workbench theme composition.</summary>
public readonly record struct AwWindowGlassRuntime(
    bool NativeBackdropActive,
    bool WindowActive,
    bool ReduceTransparency,
    bool ReduceMotion)
{
    public static AwWindowGlassRuntime Default { get; } = new(false, true, false, false);
}

/// <summary>
/// Projects VS Code-style <c>workbench</c> color tokens, plugin Arc token overrides, and <c>chrome</c> structural
/// geometry metrics from the active <see cref="ComposedTheme"/> into <c>--octopus-theme-*</c> CSS custom properties.
/// Any omitted token falls back seamlessly to the corresponding <see cref="ArcDesignTokens"/> value, matching
/// <c>Octopus.App.Appearance.WorkbenchThemeResources</c> 1:1.
/// </summary>
public static class AwWorkbenchThemeResources
{
    private readonly record struct TokenMapping(
        string WorkbenchKey,
        string CssVarName,
        Func<ArcDesignTokens, Color> FallbackColor,
        bool TransparentFallback = false);

    private static readonly TokenMapping[] ColorMappings =
    [
        new("window.background", "--octopus-theme-window-background", t => t.SurfaceMuted),
        new("activityBar.background", "--octopus-theme-activity-bar-background", t => t.SurfaceMuted),
        new("activityBar.border", "--octopus-theme-activity-bar-border", t => t.BorderSubtle),
        new("sideBar.background", "--octopus-theme-side-bar-background", t => t.SurfaceMuted),
        new("sideBar.border", "--octopus-theme-side-bar-border", t => t.BorderSubtle),
        new("sideBar.foreground", "--octopus-theme-side-bar-foreground", t => t.Foreground),
        new("panel.background", "--octopus-theme-panel-background", t => t.SurfaceMuted),
        new("panel.border", "--octopus-theme-panel-border", t => t.BorderSubtle),
        new("workspace.background", "--octopus-theme-workspace-background", t => t.Background),
        new("workspace.border", "--octopus-theme-workspace-border", t => t.BorderSubtle),
        new("titleBar.background", "--octopus-theme-title-bar-background", t => t.SurfaceMuted, TransparentFallback: true),
        new("tab.activeBackground", "--octopus-theme-tab-active-background", t => t.IsDark ? Color.FromRgb(0x28, 0x28, 0x28) : t.Surface),
        new("tab.activeBorder", "--octopus-theme-tab-active-border", t => t.Border),
        new("tab.hoverBackground", "--octopus-theme-tab-hover-background", t => t.BorderSubtle),
        new("tab.inactiveForeground", "--octopus-theme-tab-inactive-foreground", t => t.TextMuted),
        new("list.hoverBackground", "--octopus-theme-list-hover-background", t => t.BorderSubtle),
        new("list.activeSelectionBackground", "--octopus-theme-list-active-background", t => t.Border),
        new("list.activeSelectionForeground", "--octopus-theme-list-active-foreground", t => t.Foreground),
        new("statusBar.background", "--octopus-theme-status-bar-background", t => t.SurfaceMuted),
        new("statusBar.foreground", "--octopus-theme-status-bar-foreground", t => t.TextSecondary),
        new("statusBar.foreground", "--octopus-theme-status-bar-muted-foreground", t => t.TextMuted),
        new("statusBar.foreground", "--octopus-theme-status-bar-hover-foreground", t => t.Foreground),
        new("statusBar.foreground", "--octopus-theme-status-bar-accent-foreground", t => t.AccentStrong),
        new("statusBar.border", "--octopus-theme-status-bar-border", t => t.BorderSubtle),
        new("splitter.background", "--octopus-theme-splitter-background", t => t.SurfaceMuted),
        new("composer.background", "--octopus-theme-composer-background", t => t.Surface),
        new("composer.border", "--octopus-theme-composer-border", t => t.Border),
        new("composer.focusBorder", "--octopus-theme-composer-focus-border", t => t.Accent),
        new("capsule.background", "--octopus-theme-capsule-background", t => t.Surface),
        new("capsule.border", "--octopus-theme-capsule-border", t => t.Border),
        new("input.background", "--octopus-theme-input-background", t => t.Surface),
        new("input.border", "--octopus-theme-input-border", t => t.Border),
        new("tooltip.background", "--octopus-theme-tooltip-background", t => t.Surface),
        new("tooltip.border", "--octopus-theme-tooltip-border", t => t.Border),
        new("overlay.background", "--octopus-theme-overlay-background", t => t.Scrim),
        new("settings.background", "--octopus-theme-settings-background", t => t.Background),
        new("settings.sideBarBackground", "--octopus-theme-settings-side-bar-background", t => t.SurfaceMuted),
        new("button.primaryBackground", "--octopus-theme-button-primary-background", t => t.Accent),
        new("button.primaryForeground", "--octopus-theme-button-primary-foreground", t => t.AccentForeground),
    ];

    private static readonly Dictionary<string, string> PluginColorTokenToCssVar = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Background"] = "--arc-background",
        ["Surface"] = "--arc-surface",
        ["SurfaceRaised"] = "--arc-surface-raised",
        ["SurfaceMuted"] = "--arc-surface-muted",
        ["Scrim"] = "--arc-scrim",
        ["Foreground"] = "--arc-foreground",
        ["TextSecondary"] = "--arc-text-secondary",
        ["TextMuted"] = "--arc-text-muted",
        ["Border"] = "--arc-border",
        ["BorderSubtle"] = "--arc-border-subtle",
        ["BorderStrong"] = "--arc-border-strong",
        ["Accent"] = "--arc-accent",
        ["AccentStrong"] = "--arc-accent-strong",
        ["AccentSubtle"] = "--arc-accent-subtle",
        ["AccentForeground"] = "--arc-accent-foreground",
        ["Success"] = "--arc-success",
        ["Warning"] = "--arc-warning",
        ["Danger"] = "--arc-danger",
        ["SuccessSubtle"] = "--arc-success-subtle",
        ["WarningSubtle"] = "--arc-warning-subtle",
        ["DangerSubtle"] = "--arc-danger-subtle",
        ["FocusRing"] = "--arc-focus-ring",
    };

    /// <summary>Writes all <c>--octopus-theme-*</c> color and chrome geometry CSS custom properties into <paramref name="target"/>.</summary>
    public static void WriteCssVariables(
        IDictionary<string, string> target,
        ArcDesignTokens tokens,
        ComposedTheme? theme,
        AwWindowGlassRuntime glassRuntime = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(tokens);

        // Apply plugin theme base Arc color overrides first so workbench fallbacks inherit them too.
        if (theme?.Colors is { Count: > 0 } pluginColors)
        {
            foreach (var (tokenKey, hex) in pluginColors)
            {
                if (PluginColorTokenToCssVar.TryGetValue(tokenKey, out var cssVar)
                    && ThemeColor.TryParse(hex, out var parsed))
                {
                    target[cssVar] = parsed.ToString();
                }
            }
        }

        var workbench = theme?.Workbench;
        var reduceTransparency = glassRuntime.ReduceTransparency;
        var glass = theme?.Effects?.Glass;
        var nativeBackdrop = glassRuntime.NativeBackdropActive;

        foreach (var mapping in ColorMappings)
        {
            string cssColor;
            if (workbench is not null
                && workbench.TryGetValue(mapping.WorkbenchKey, out var hex)
                && ThemeColor.TryParse(hex, out var tc))
            {
                var alpha = tc.A;
                var r = tc.R;
                var g = tc.G;
                var b = tc.B;
                if (reduceTransparency && alpha > 0 && alpha < 0xD8 && IsSurfaceKey(mapping.WorkbenchKey))
                {
                    // Composite translucent tint over assumed opaque backdrop before raising alpha so
                    // black-tinted light inputs stay light rather than turning into solid black slabs.
                    var t = alpha / 255.0;
                    var backdrop = theme?.Appearance == ThemeAppearance.Dark ? 0 : 255;
                    r = (byte)Math.Round(r * t + backdrop * (1 - t));
                    g = (byte)Math.Round(g * t + backdrop * (1 - t));
                    b = (byte)Math.Round(b * t + backdrop * (1 - t));
                    alpha = 0xE6;
                }
                else if (glass is not null && !nativeBackdrop && alpha > 0 && IsGlassSurfaceKey(mapping.WorkbenchKey))
                {
                    var minimumOpacity = mapping.WorkbenchKey == "workspace.background"
                        ? glass.WorkspaceOpacity
                        : glass.TintOpacity;
                    alpha = Math.Max(alpha, OpacityByte(minimumOpacity));
                }

                cssColor = new ThemeColor(r, g, b, alpha).ToString();
            }
            else if (mapping.TransparentFallback)
            {
                cssColor = "transparent";
            }
            else
            {
                cssColor = AwThemeChoices.ToCssHex(mapping.FallbackColor(tokens));
            }

            target[mapping.CssVarName] = cssColor;
        }

        // Compute statusBar hover background matching WorkbenchThemeResources.
        var statusHover = AwThemeChoices.ToCssHex(tokens.BorderSubtle);
        if (workbench is not null
            && workbench.TryGetValue("statusBar.foreground", out var statusForeground)
            && ThemeColor.TryParse(statusForeground, out var foreground))
        {
            var hoverAlpha = (byte)Math.Round(foreground.A * 0.12);
            statusHover = new ThemeColor(foreground.R, foreground.G, foreground.B, hoverAlpha).ToString();
        }

        target["--octopus-theme-status-bar-hover-background"] = statusHover;

        WriteChromeMetrics(target, tokens, theme?.Chrome);
    }

    private static void WriteChromeMetrics(
        IDictionary<string, string> target,
        ArcDesignTokens tokens,
        ThemeChrome? chrome)
    {
        var floatingIslands = chrome?.Layout == ThemeChromeLayout.FloatingIslands;
        var margin = floatingIslands ? Math.Clamp(chrome?.IslandMargin ?? 8.0, 0.0, 16.0) : 0.0;
        var islandRadius = floatingIslands ? Math.Clamp(chrome?.IslandRadius ?? 16.0, 0.0, 24.0) : 0.0;
        var statusBarFloating = chrome?.StatusBarStyle == ThemeStatusBarStyle.Floating;
        var topInset = floatingIslands && !OperatingSystem.IsMacOS() ? margin : 0.0;
        var bottomInset = statusBarFloating ? Math.Max(2, margin * 0.5) : margin;

        target["--octopus-theme-sidebar-island-margin"] = floatingIslands
            ? new CssThickness(margin, topInset, 0, margin).ToCss()
            : "0px";
        target["--octopus-theme-workspace-island-margin"] = floatingIslands
            ? new CssThickness(margin, topInset, margin, bottomInset).ToCss()
            : "0px";
        target["--octopus-theme-right-island-margin"] = floatingIslands
            ? new CssThickness(0, topInset, margin, margin).ToCss()
            : "0px";
        target["--octopus-theme-top-right-margin"] = floatingIslands
            ? new CssThickness(0, topInset, margin + 6, 0).ToCss()
            : new CssThickness(0, 0, 6, 0).ToCss();
        target["--octopus-theme-collapsed-lead-margin"] = floatingIslands
            ? new CssThickness(margin, topInset, 0, 0).ToCss()
            : "0px";

        target["--octopus-theme-island-corner-radius"] = Px(islandRadius);
        target["--octopus-theme-island-border-width"] = floatingIslands ? "1px" : "0px";

        var composerRadius = Math.Clamp(chrome?.ComposerRadius ?? 10.0, 4.0, 28.0);
        target["--octopus-theme-composer-corner-radius"] = Px(composerRadius);

        var defaultRowRadius = tokens.RadiusControl > 0 ? tokens.RadiusControl : 6.0;
        var rowRadius = chrome?.RowRadius is { } explicitRowRadius
            ? Math.Clamp(explicitRowRadius, 0.0, 16.0)
            : defaultRowRadius;
        target["--octopus-theme-row-corner-radius"] = Px(rowRadius);

        target["--octopus-theme-status-bar-border-width"] = statusBarFloating ? "0px" : "1px 0px 0px 0px";
        target["--octopus-theme-tab-corner-radius"] = chrome?.TabStyle == ThemeTabStyle.Pill
            ? "999px"
            : Px(defaultRowRadius);
    }

    private static bool IsSurfaceKey(string key) =>
        key is "sideBar.background" or "activityBar.background" or "panel.background" or "workspace.background"
            or "composer.background" or "capsule.background" or "input.background" or "tooltip.background"
            or "settings.background" or "settings.sideBarBackground";

    private static bool IsGlassSurfaceKey(string key) =>
        key is "sideBar.background" or "activityBar.background" or "panel.background" or "workspace.background"
            or "composer.background" or "settings.background" or "settings.sideBarBackground";

    private static byte OpacityByte(double opacity) =>
        (byte)Math.Round(Math.Clamp(opacity, 0.0, 1.0) * 255.0);

    private static string Px(double value) =>
        value.ToString("0.##", CultureInfo.InvariantCulture) + "px";
}
