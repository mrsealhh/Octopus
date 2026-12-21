using AwA.Arc;
using AwAUI;
using Octopus.App.Appearance;
using Octopus.Core.Plugins;
using Octopus.Core.Settings;
using Octopus.Plugins.Themes;
using Xunit;

namespace Octopus.App.Tests;

public sealed class ThemeSystemTests
{
    [Fact]
    public void Switching_light_and_dark_themes_updates_root_attributes_and_arc_css_variables()
    {
        using var session = AwTestApp.Fresh();
        using var handle = session.AttachSingleView();
        var theme = handle.Application.ThemeService!;
        var rootEl = handle.Root.RootElement;

        theme.SetTheme("light");
        session.PumpFrames();
        Assert.False(theme.IsDark);
        Assert.Equal("light", rootEl.GetAttribute("data-arc-theme"));
        var lightVars = theme.BuildCurrentCssVariables();
        Assert.Equal("#ffffff", lightVars["--arc-background"], StringComparer.OrdinalIgnoreCase);
        Assert.Equal("#0b0b0b", lightVars["--arc-foreground"], StringComparer.OrdinalIgnoreCase);

        theme.SetTheme("dark");
        session.PumpFrames();
        Assert.True(theme.IsDark);
        Assert.Equal("dark", rootEl.GetAttribute("data-arc-theme"));
        var darkVars = theme.BuildCurrentCssVariables();
        Assert.Equal("#141414", darkVars["--arc-background"], StringComparer.OrdinalIgnoreCase);
        Assert.Equal("#f2f2f2", darkVars["--arc-foreground"], StringComparer.OrdinalIgnoreCase);

        // System mode tracks HeadlessPlatform.AppearancePreference.PrefersDark live.
        theme.SetTheme("system");
        session.Platform.AppearancePreference.PrefersDark = false;
        Assert.False(theme.IsDark);
        Assert.Equal("light", rootEl.GetAttribute("data-arc-theme"));

        session.Platform.AppearancePreference.PrefersDark = true;
        Assert.True(theme.IsDark);
        Assert.Equal("dark", rootEl.GetAttribute("data-arc-theme"));
    }

    [Theory]
    [InlineData(ArcAccentPreset.Neutral, "neutral")]
    [InlineData(ArcAccentPreset.Violet, "violet")]
    [InlineData(ArcAccentPreset.Blue, "blue")]
    [InlineData(ArcAccentPreset.Green, "green")]
    [InlineData(ArcAccentPreset.Amber, "amber")]
    [InlineData(ArcAccentPreset.Orange, "orange")]
    [InlineData(ArcAccentPreset.Coral, "coral")]
    [InlineData(ArcAccentPreset.Rose, "rose")]
    public void All_accent_presets_generate_expected_css_tokens_in_light_and_dark(ArcAccentPreset preset, string expectedName)
    {
        using var session = AwTestApp.Fresh();
        using var handle = session.AttachSingleView();
        var theme = handle.Application.ThemeService!;
        var rootEl = handle.Root.RootElement;

        foreach (var mode in new[] { "light", "dark" })
        {
            var isDark = mode == "dark";
            theme.SetTheme(mode);
            theme.SetAccent(preset);
            session.PumpFrames();

            var expected = ArcPalette.Resolve(preset, isDark);
            var vars = theme.BuildCurrentCssVariables();

            Assert.Equal(expectedName, rootEl.GetAttribute("data-arc-accent"));
            Assert.Equal(AwThemeChoices.ToCssHex(expected.Accent), vars["--arc-accent"]);
            Assert.Equal(AwThemeChoices.ToCssHex(expected.AccentStrong), vars["--arc-accent-strong"]);
            Assert.Equal(AwThemeChoices.ToCssHex(expected.AccentSubtle), vars["--arc-accent-subtle"]);
            Assert.Equal(AwThemeChoices.ToCssHex(expected.AccentForeground), vars["--arc-accent-foreground"]);
        }
    }

    [Fact]
    public void Persisted_avalonia_argb_and_css_rgb_accent_hex_values_both_parse_cleanly()
    {
        Assert.True(AwThemeChoices.TryParseAccent("#FF7747FF", out var avaloniaViolet));
        Assert.Equal("Violet", AwThemeChoices.AccentName(avaloniaViolet));

        Assert.True(AwThemeChoices.TryParseAccent("#0562EF", out var cssBlue));
        Assert.Equal("Blue", AwThemeChoices.AccentName(cssBlue));

        Assert.True(AwThemeChoices.TryParseAccent("Rose", out var byName));
        Assert.Equal("Rose", AwThemeChoices.AccentName(byName));
        Assert.Equal("#FFED4E9D", AwThemeChoices.FormatSettingsAccent(byName));
    }

    [Fact]
    public void Switching_density_updates_corner_scale_and_octopus_layout_css_variables()
    {
        using var session = AwTestApp.Fresh();
        using var handle = session.AttachSingleView();
        var theme = handle.Application.ThemeService!;
        var rootEl = handle.Root.RootElement;

        theme.SetDensity(UiDensityValues.Compact);
        session.PumpFrames();
        Assert.Equal("compact", rootEl.GetAttribute("data-arc-density"));
        var compactVars = theme.BuildCurrentCssVariables();
        Assert.Equal("34px", compactVars["--octopus-top-row-height"]);
        Assert.Equal("46px", compactVars["--octopus-rail-width"]);
        Assert.Equal("24px", compactVars["--octopus-item-row-height"]);
        Assert.Equal("3.2px", compactVars["--arc-radius-control"]);

        theme.SetDensity(UiDensityValues.Comfortable);
        session.PumpFrames();
        Assert.Equal("comfortable", rootEl.GetAttribute("data-arc-density"));
        var comfortableVars = theme.BuildCurrentCssVariables();
        Assert.Equal("40px", comfortableVars["--octopus-top-row-height"]);
        Assert.Equal("54px", comfortableVars["--octopus-rail-width"]);
        Assert.Equal("30px", comfortableVars["--octopus-item-row-height"]);
        Assert.Equal("8.1px", comfortableVars["--arc-radius-control"]);
    }

    [Fact]
    public void Custom_typography_scales_type_ramp_and_row_heights_and_resets_cleanly()
    {
        using var session = AwTestApp.Fresh();
        var theme = session.ThemeService;

        theme.SetDensity(UiDensityValues.Compact);
        theme.SetFontFamily("Inter");
        theme.SetFontSize(18);

        var scaledVars = theme.BuildCurrentCssVariables();
        Assert.StartsWith("\"Inter\",", scaledVars["--arc-font-body"], StringComparison.Ordinal);
        Assert.StartsWith("\"Inter\",", scaledVars["--arc-font-display"], StringComparison.Ordinal);
        Assert.Equal("18px", scaledVars["--arc-type-base"]);
        Assert.NotEqual("34px", scaledVars["--octopus-top-row-height"]);
        Assert.NotEqual("24px", scaledVars["--octopus-item-row-height"]);

        theme.ResetTypography();
        var defaultVars = theme.BuildCurrentCssVariables();
        Assert.Equal("13px", defaultVars["--arc-type-base"]);
        Assert.Equal("34px", defaultVars["--octopus-top-row-height"]);
        Assert.Equal("24px", defaultVars["--octopus-item-row-height"]);
    }

    [Fact]
    public void Plugin_composed_theme_projects_workbench_colors_floating_islands_and_reduce_transparency()
    {
        using var session = AwTestApp.Fresh();
        var theme = session.ThemeService;

        var chrome = new ThemeChrome(
            Layout: ThemeChromeLayout.FloatingIslands,
            IslandMargin: 6,
            IslandRadius: 14,
            TabStyle: ThemeTabStyle.Pill,
            ComposerRadius: 18,
            RowRadius: 8,
            InputStyle: ThemeInputStyle.Pill,
            StatusBarStyle: ThemeStatusBarStyle.Floating);

        var lightPlugin = new ComposedTheme(
            ThemeAppearance.Light,
            Accent: null,
            Corners: 0.75,
            Density: ThemeDensity.Comfortable,
            FontScale: 1.0,
            Colors: new Dictionary<string, string>(),
            Controls: new Dictionary<string, IReadOnlyDictionary<string, string>>(),
            Terminal: null,
            Syntax: new Dictionary<string, string>(),
            App: new Dictionary<string, string>(),
            UiFont: null,
            MonoFont: null,
            Problems: [],
            ExplicitCorners: 0.75,
            Workbench: new Dictionary<string, string> { ["input.background"] = "#0000000B" },
            Chrome: chrome);

        var darkPlugin = new ComposedTheme(
            ThemeAppearance.Dark,
            Accent: null,
            Corners: 0.75,
            Density: ThemeDensity.Comfortable,
            FontScale: 1.0,
            Colors: new Dictionary<string, string>(),
            Controls: new Dictionary<string, IReadOnlyDictionary<string, string>>(),
            Terminal: null,
            Syntax: new Dictionary<string, string>(),
            App: new Dictionary<string, string>(),
            UiFont: null,
            MonoFont: null,
            Problems: [],
            ExplicitCorners: 0.75,
            Workbench: new Dictionary<string, string> { ["input.background"] = "#FFFFFF14" },
            Chrome: chrome);

        theme.SetPluginComposedThemes(lightPlugin, darkPlugin);
        theme.SetTheme("light");

        var islandVars = theme.BuildCurrentCssVariables();
        Assert.Equal("14px", islandVars["--octopus-theme-island-corner-radius"]);
        Assert.Equal("1px", islandVars["--octopus-theme-island-border-width"]);
        Assert.Equal("999px", islandVars["--octopus-theme-tab-corner-radius"]);
        Assert.Equal("18px", islandVars["--octopus-theme-composer-corner-radius"]);
        Assert.Equal("8px", islandVars["--octopus-theme-row-corner-radius"]);
        Assert.Equal("0px", islandVars["--octopus-theme-status-bar-border-width"]);

        // Reduce transparency composites translucent tints over backdrop so light stays light and dark stays dark.
        theme.UpdateWindowGlassRuntime(new AwWindowGlassRuntime(
            NativeBackdropActive: false,
            WindowActive: true,
            ReduceTransparency: true,
            ReduceMotion: false));

        var lightReduced = theme.BuildCurrentCssVariables()["--octopus-theme-input-background"];
        Assert.True(Color.TryParse(lightReduced, out var lightColor));
        Assert.True(lightColor.R > 0.75f, $"Expected light input background under reduceTransparency, got {lightReduced}");

        theme.SetTheme("dark");
        var darkReduced = theme.BuildCurrentCssVariables()["--octopus-theme-input-background"];
        Assert.True(Color.TryParse(darkReduced, out var darkColor));
        Assert.True(darkColor.R < 0.35f, $"Expected dark input background under reduceTransparency, got {darkReduced}");
    }
}
