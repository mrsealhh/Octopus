using Octopus.Core.Plugins;
using Octopus.Plugins.Manifests;
using Octopus.Plugins.Themes;
using Xunit;

namespace Octopus.Plugins.Tests;

public class ThemeReaderTests
{
    private const string TokyoNight = """
        {
          "schema": 1,
          "name": "Tokyo Night",
          "appearance": "dark",
          "accent": "#7aa2f7",
          "corners": 0.4,
          "density": "compact",
          "fontScale": 1.1,
          "colors": { "Background": "#1A1B26", "Surface": "#1F2335", "Foreground": "#C0CAF5", "TextSecondary": "#A9B1D6" },
          "controls": { "DockGroupView": { "StripBackground": "#16161E" } },
          "terminal": {
            "foreground": "#C0CAF5", "background": "#1A1B26", "cursor": "#C0CAF5", "selection": "#33467C",
            "ansi": ["#15161E","#F7768E","#9ECE6A","#E0AF68","#7AA2F7","#BB9AF7","#7DCFFF","#A9B1D6",
                     "#414868","#F7768E","#9ECE6A","#E0AF68","#7AA2F7","#BB9AF7","#7DCFFF","#C0CAF5"]
          },
          "syntax": { "comment": "#565F89", "keyword": "#BB9AF7" },
          "app": { "git.added": "#9ECE6A", "diff.addedBackground": "#9ECE6A22", "project.blue": "#7AA2F7" },
          "fonts": { "ui": "Inter", "mono": "JetBrains Mono" }
        }
        """;

    private static ThemeReader.Result ReadMascot(string fields)
    {
        var path = Path.Combine(Path.GetTempPath(), "octopus-theme-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, "{\"effects\":{\"mascot\":{" + fields + "}}}");
            return ThemeReader.ReadFile(path);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Mascot_defaults_and_relative_path_are_preserved()
    {
        var result = ReadMascot("\"lottie\":\"assets/pet.json\"");
        Assert.Empty(result.Issues);
        Assert.Equal(new MascotEffect("assets/pet.json"), result.Theme!.Effects!.Mascot);
    }

    [Fact]
    public void Mascot_fields_are_normalized_and_clamped()
    {
        var result = ReadMascot("\"lottie\":\"pet.json\",\"size\":120,\"tint\":\"#abcdef80\",\"placement\":\"composer-top-left\",\"idleSpeed\":-1,\"workingSpeed\":9,\"opacity\":2");
        Assert.Equal(new MascotEffect("pet.json", 96, "#ABCDEF80", "composer-top-left", 0, 4, 1), result.Theme!.Effects!.Mascot);
        Assert.Equal(4, result.Issues.Count);
        var lower = ReadMascot("\"lottie\":\"pet.json\",\"size\":1,\"workingSpeed\":-1,\"idleSpeed\":9,\"opacity\":-1");
        Assert.Equal(new MascotEffect("pet.json", 24, null, "composer-top-right", 4, 0, 0), lower.Theme!.Effects!.Mascot);
    }

    [Fact]
    public void Mascot_unknown_placement_and_invalid_values_fall_back()
    {
        var result = ReadMascot("\"lottie\":\"pet.json\",\"placement\":\"elsewhere\",\"tint\":\"red\",\"size\":\"large\",\"unknown\":true");
        Assert.Equal(new MascotEffect("pet.json"), result.Theme!.Effects!.Mascot);
        Assert.Equal(4, result.Issues.Count);
    }

    [Theory]
    [InlineData("")]
    [InlineData("\"lottie\":\"\"")]
    [InlineData("\"lottie\":\"pet.png\"")]
    [InlineData("\"lottie\":\"/tmp/pet.json\"")]
    public void Mascot_invalid_or_missing_lottie_is_ignored(string fields)
    {
        var result = ReadMascot(fields);
        Assert.Null(result.Theme!.Effects);
        Assert.NotEmpty(result.Issues);
    }

    [Fact]
    public void Mascot_is_ignored_in_json_overrides_without_losing_other_effects()
    {
        var result = ThemeReader.Parse("""{"effects":{"hudCorners":true,"mascot":{"lottie":"pet.json"}}}""");
        Assert.True(result.Theme!.Effects!.HudCorners);
        Assert.Null(result.Theme.Effects.Mascot);
        Assert.Contains(result.Issues, i => i.Message.Contains("directory", StringComparison.Ordinal));
        Assert.Null(ThemeReader.Parse("{}").Theme!.Effects);
        Assert.Null(ThemeReader.Parse(TokyoNight).Theme!.Effects);
    }

    [Fact]
    public void Composing_other_effects_preserves_mascot()
    {
        var theme = ReadMascot("\"lottie\":\"pet.json\"").Theme!;
        var overlay = new ThemeDefinition { Effects = new ThemeEffects(HudCorners: true, Glass: new GlassEffect()) };
        var composed = ThemeComposer.Compose(ThemeAppearance.Dark, theme, UserAppearance.FollowTheme, [overlay]);
        Assert.Equal(theme.Effects!.Mascot, composed.Effects!.Mascot);
        Assert.True(composed.Effects.HudCorners);
        Assert.NotNull(composed.Effects.Glass);
    }

    [Fact]
    public void Composer_snow_defaults_clamping_and_override_composition()
    {
        var defaults = ThemeReader.Parse("""{"effects":{"composerSnow":{}}}""");
        Assert.Empty(defaults.Issues);
        Assert.Equal(new ComposerSnowEffect(), defaults.Theme!.Effects!.ComposerSnow);

        var clamped = ThemeReader.Parse("""
            {"effects":{"composerSnow":{"enabled":true,"density":3,"fallSpeed":-2,"driftHeight":40,"skyHeight":10,"frostIntensity":2,"wind":-5,"opacity":4,"snowColor":"#eef6ff","frostColor":"not-a-color","extra":1}}}
            """);
        Assert.Equal(
            new ComposerSnowEffect(true, 1.0, 0.0, 14.0, 24.0, 1.0, -1.0, 1.0, "#EEF6FF", null),
            clamped.Theme!.Effects!.ComposerSnow);
        Assert.NotEmpty(clamped.Issues);

        // Standalone plugin runtime override composes cleanly over a chosen theme's existing effects.
        var baseTheme = new ThemeDefinition { Effects = new ThemeEffects(HudCorners: true, Glass: new GlassEffect()) };
        var snowOverride = ThemeReader.Parse("""{"effects":{"composerSnow":{"density":0.8,"frostIntensity":0.9}}}""").Theme!;
        var composed = ThemeComposer.Compose(ThemeAppearance.Dark, baseTheme, UserAppearance.FollowTheme, [snowOverride]);
        Assert.True(composed.Effects!.HudCorners);
        Assert.NotNull(composed.Effects.Glass);
        Assert.Equal(0.8, composed.Effects.ComposerSnow!.Density);
        Assert.Equal(0.9, composed.Effects.ComposerSnow.FrostIntensity);
    }

    [Fact]
    public void Non_finite_json_numbers_are_rejected_with_warnings()
    {
        var result = ThemeReader.Parse("""
            {"fontScale":1e309,"corners":-1e309,"effects":{"composerSnow":{"density":1e309,"driftHeight":-1e309,"fallSpeed":1e309}}}
            """);

        Assert.True(result.IsUsable);
        var theme = result.Theme!;
        Assert.Null(theme.FontScale);
        Assert.Null(theme.Corners);
        var snow = theme.Effects!.ComposerSnow!;
        Assert.Equal(0.65, snow.Density);
        Assert.Equal(6.5, snow.DriftHeight);
        Assert.Equal(1.0, snow.FallSpeed);
        foreach (var path in new[]
        {
            "$.fontScale",
            "$.corners",
            "$.effects.composerSnow.density",
            "$.effects.composerSnow.driftHeight",
            "$.effects.composerSnow.fallSpeed",
        })
        {
            Assert.Contains(result.Issues, i => i.Path == path && i.Message.Contains("finite", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void Composer_snow_override_with_enabled_false_disables_base_theme_snow()
    {
        var baseTheme = ThemeReader.Parse("""
            {"effects":{"hudCorners":true,"composerSnow":{"enabled":true,"density":0.8,"frostIntensity":0.9,"snowColor":"#ffffff80","frostColor":"#d8ecff00"}}}
            """);
        Assert.Empty(baseTheme.Issues);
        Assert.Equal("#FFFFFF80", baseTheme.Theme!.Effects!.ComposerSnow!.SnowColor);
        Assert.Equal("#D8ECFF00", baseTheme.Theme.Effects.ComposerSnow.FrostColor);

        var disableOverride = ThemeReader.Parse("""{"effects":{"composerSnow":{"enabled":false}}}""");
        Assert.Empty(disableOverride.Issues);

        var composed = ThemeComposer.Compose(ThemeAppearance.Dark, baseTheme.Theme, UserAppearance.FollowTheme, [disableOverride.Theme!]);
        Assert.True(composed.Effects!.HudCorners);
        Assert.NotNull(composed.Effects.ComposerSnow);
        Assert.False(composed.Effects.ComposerSnow!.Enabled);
    }

    [Fact]
    public void Reads_every_section_and_normalizes_colors()
    {
        var result = ThemeReader.Parse(TokyoNight);

        Assert.True(result.IsUsable);
        Assert.Empty(result.Issues);
        var t = result.Theme!;
        Assert.Equal(ThemeAppearance.Dark, t.Appearance);
        Assert.Equal("#7AA2F7", t.Accent);
        Assert.Equal(ThemeDensity.Compact, t.Density);
        Assert.Equal(1.1, t.FontScale);
        Assert.Equal("#1A1B26", t.Colors["Background"]);
        Assert.Equal("#16161E", t.Controls["DockGroupView"]["StripBackground"]);
        Assert.Equal(16, t.Terminal!.Ansi!.Count);
        Assert.Equal("#9ECE6A22", t.App["diff.addedBackground"]);
        Assert.Equal("#7AA2F7", t.App["project.blue"]);
        Assert.Equal("JetBrains Mono", t.MonoFont);
    }

    [Fact]
    public void Bad_values_are_dropped_with_warnings_never_the_whole_theme()
    {
        var result = ThemeReader.Parse("""
            {
              "appearance": "sepia",
              "accent": "blue",
              "fontScale": 3,
              "corners": "round",
              "density": "huge",
              "colors": { "Background": "#000", "ControlSizeMD": "#FFFFFF", "Foreground": "#EEEEEE" },
              "controls": { "Button": { "Padding": "4,8" } },
              "terminal": { "ansi": ["#000000"] },
              "syntax": { "operator": "#FFFFFF" },
              "app": { "sidebar.background": "#FFFFFF" },
              "sounds": {}
            }
            """);

        Assert.True(result.IsUsable);
        Assert.All(result.Issues, i => Assert.Equal(IssueSeverity.Warning, i.Severity));
        var t = result.Theme!;
        Assert.Null(t.Appearance);
        Assert.Null(t.Accent);
        Assert.Equal(ThemeReader.MaxFontScale, t.FontScale);
        Assert.Null(t.Corners);
        Assert.Null(t.Density);
        Assert.Equal(["Foreground"], t.Colors.Keys);
        Assert.Empty(t.Controls);
        Assert.Null(t.Terminal);
        Assert.Empty(t.Syntax);
        Assert.Empty(t.App);
        foreach (var path in new[] { "$.appearance", "$.accent", "$.fontScale", "$.corners", "$.density", "$.colors.Background", "$.colors.ControlSizeMD",
                     "$.controls.Button.Padding", "$.terminal.ansi", "$.syntax.operator", "$.app.sidebar.background", "$.sounds" })
        {
            Assert.Contains(result.Issues, i => i.Path == path);
        }
    }

    [Fact]
    public void Only_broken_json_or_another_schema_make_a_theme_unusable()
    {
        Assert.False(ThemeReader.Parse("{ \"colors\": ").IsUsable);
        Assert.False(ThemeReader.Parse("[]").IsUsable);
        Assert.False(ThemeReader.Parse("""{ "schema": 2 }""").IsUsable);
        Assert.True(ThemeReader.Parse("{}").IsUsable);
    }

    [Fact]
    public void A_mislabeled_appearance_is_pointed_out()
    {
        var result = ThemeReader.Parse("""{ "appearance": "dark", "colors": { "Background": "#FAFAFA", "Foreground": "#111111" } }""");
        Assert.Contains(result.Issues, i => i.Path == "$.appearance" && i.Message.Contains("lighter"));
    }

    [Fact]
    public void Reads_declarative_effects_without_warnings()
    {
        var result = ThemeReader.Parse("""
            {
              "schema": 1,
              "name": "Orbital Cyan",
              "appearance": "dark",
              "accent": "#22D3EE",
              "colors": { "Background": "#060A13", "Surface": "#0B1220", "Foreground": "#E6F1FF", "TextSecondary": "#9FB4D0", "Accent": "#22D3EE", "AccentForeground": "#04121D" },
              "effects": {
                "inputGlow": { "style": "orbit", "colors": ["#22d3ee", "#38bdf8", "#818cf8"], "intensity": 0.25, "accelerateOnAgentWorking": true },
                "chromeGlow": null,
                "ambientGrid": { "pattern": "grid", "opacity": 0.05 },
                "hudCorners": true
              }
            }
            """);

        Assert.True(result.IsUsable);
        Assert.Empty(result.Issues);
        var fx = result.Theme!.Effects;
        Assert.NotNull(fx);
        Assert.NotNull(fx!.InputGlow);
        Assert.Equal(InputGlowStyle.Orbit, fx.InputGlow!.Style);
        Assert.Equal(["#22D3EE", "#38BDF8", "#818CF8"], fx.InputGlow.Colors);
        Assert.Equal(0.25, fx.InputGlow.Intensity, 3);
        Assert.True(fx.InputGlow.AccelerateOnAgentWorking);
        Assert.Null(fx.ChromeGlow);
        Assert.NotNull(fx.AmbientGrid);
        Assert.Equal("grid", fx.AmbientGrid!.Pattern);
        Assert.Equal(0.05, fx.AmbientGrid.Opacity, 3);
        Assert.True(fx.HudCorners);

        var composed = ThemeComposer.Compose(ThemeAppearance.Dark, result.Theme, UserAppearance.FollowTheme);
        Assert.True(composed.IsAcceptable);
        Assert.Empty(composed.Problems);
        Assert.Equal(fx, composed.Effects);
    }

    [Fact]
    public void Reads_liquid_glass_effect_and_accepts_translucent_light_glass_contrast()
    {
        var result = ThemeReader.Parse("""
            {
              "schema": 1,
              "name": "Apple Liquid Glass Light",
              "appearance": "light",
              "accent": "#007AFF",
              "corners": 0.95,
              "colors": {
                "Background": "#F6F8FCBF",
                "Surface": "#FFFFFFCC",
                "SurfaceMuted": "#EDF2F89E",
                "Foreground": "#1D1D1F",
                "TextSecondary": "#3C3C43",
                "Accent": "#007AFF",
                "AccentForeground": "#FFFFFF"
              },
              "effects": {
                "glass": {
                  "backdrop": "vibrancy",
                  "material": "liquid",
                  "tintOpacity": 0.58,
                  "workspaceOpacity": 0.80,
                  "terminalOpacity": 0.88,
                  "specularRim": { "enabled": true, "intensity": 0.72, "pointerFollow": true },
                  "frostNoiseOpacity": 0.025,
                  "fallbackMesh": true,
                  "agentIridescentShimmer": true
                }
              }
            }
            """);

        Assert.True(result.IsUsable);
        Assert.Empty(result.Issues);
        var glass = result.Theme!.Effects?.Glass;
        Assert.NotNull(glass);
        Assert.Equal(GlassBackdropKind.Vibrancy, glass!.Backdrop);
        Assert.Equal(GlassMaterialKind.Liquid, glass.Material);
        Assert.Equal(0.58, glass.TintOpacity, 3);
        Assert.Equal(0.80, glass.WorkspaceOpacity, 3);
        Assert.Equal(0.88, glass.TerminalOpacity, 3);
        Assert.True(glass.SpecularRim!.Enabled);
        Assert.Equal(0.72, glass.SpecularRim.Intensity, 3);
        Assert.True(glass.SpecularRim.PointerFollow);
        Assert.Equal(0.025, glass.FrostNoiseOpacity, 3);
        Assert.True(glass.FallbackMesh);
        Assert.True(glass.AgentIridescentShimmer);

        var composed = ThemeComposer.Compose(ThemeAppearance.Light, result.Theme, UserAppearance.FollowTheme);
        Assert.True(composed.IsAcceptable);
        Assert.Equal(0.95, composed.ExplicitCorners);
        Assert.Equal(glass, composed.Effects?.Glass);

        Assert.True(ThemeColor.TryParse("#FFFFFFCC", out var translucentWhite));
        Assert.Equal("#CCFFFFFF", translucentWhite.ToAvaloniaHex());
        Assert.True(ThemeColor.TryParse("#1D1D1F", out var opaqueInk));
        Assert.Equal("#1D1D1F", opaqueInk.ToAvaloniaHex());
    }

    [Fact]
    public void Reads_vscode_style_workbench_tokens_and_chrome_geometry()
    {
        var result = ThemeReader.Parse("""
            {
              "schema": 1,
              "name": "Apple Liquid Glass V2",
              "appearance": "light",
              "colors": { "Background": "#F8FAFECC", "Surface": "#FFFFFFCC", "Foreground": "#1D1D1F" },
              "workbench": {
                "window.background": "#00000000",
                "activityBar.background": "#FFFFFF24",
                "sideBar.background": "#FFFFFF42",
                "sideBar.border": "#FFFFFF99",
                "workspace.background": "#FFFFFFBF",
                "list.activeSelectionBackground": "#007AFF24",
                "composer.background": "#FFFFFFBA",
                "statusBar.background": "#00000000"
              },
              "chrome": {
                "layout": "floating-islands",
                "islandMargin": 8,
                "islandRadius": 16,
                "tabStyle": "pill",
                "composerRadius": 20,
                "rowRadius": 9,
                "inputStyle": "pill",
                "statusBarStyle": "floating"
              }
            }
            """);

        Assert.True(result.IsUsable);
        Assert.Empty(result.Issues);
        var t = result.Theme!;
        Assert.Equal("#00000000", t.Workbench["window.background"]);
        Assert.Equal("#FFFFFF42", t.Workbench["sideBar.background"]);
        Assert.Equal("#007AFF24", t.Workbench["list.activeSelectionBackground"]);
        Assert.NotNull(t.Chrome);
        Assert.Equal(ThemeChromeLayout.FloatingIslands, t.Chrome!.Layout);
        Assert.Equal(8, t.Chrome.IslandMargin);
        Assert.Equal(16, t.Chrome.IslandRadius);
        Assert.Equal(ThemeTabStyle.Pill, t.Chrome.TabStyle);
        Assert.Equal(20, t.Chrome.ComposerRadius);
        Assert.Equal(9, t.Chrome.RowRadius);
        Assert.Equal(ThemeInputStyle.Pill, t.Chrome.InputStyle);
        Assert.Equal(ThemeStatusBarStyle.Floating, t.Chrome.StatusBarStyle);

        var composed = ThemeComposer.Compose(ThemeAppearance.Light, t, UserAppearance.FollowTheme);
        Assert.True(composed.IsAcceptable);
        Assert.Equal("#00000000", composed.Workbench!["window.background"]);
        Assert.Equal(ThemeChromeLayout.FloatingIslands, composed.Chrome!.Layout);
    }
}

public class ThemeComposerTests
{
    private static ThemeDefinition Theme(string json) => ThemeReader.Parse(json).Theme!;

    [Fact]
    public void Contrast_ratios_match_wcag()
    {
        ThemeColor.TryParse("#000000", out var black);
        ThemeColor.TryParse("#FFFFFF", out var white);
        ThemeColor.TryParse("#777777", out var grey);
        Assert.Equal(21.0, ThemeColor.Contrast(white, black), 1);
        Assert.Equal(1.0, ThemeColor.Contrast(grey, grey), 2);
        Assert.Equal(4.48, ThemeColor.Contrast(grey, white), 2);
    }

    [Fact]
    public void Layers_apply_in_order_theme_then_user_then_overrides()
    {
        var theme = Theme("""{ "accent": "#112233", "density": "compact", "fontScale": 0.9, "colors": { "Background": "#101010", "Foreground": "#F0F0F0" }, "terminal": { "foreground": "#EEEEEE", "cursor": "#FF0000" } }""");
        var user = new UserAppearance(Accent: "#ABCDEF", FontScale: 1.15);
        var plugin = Theme("""{ "colors": { "Surface": "#202020" }, "terminal": { "cursor": "#00FF00" } }""");

        var composed = ThemeComposer.Compose(ThemeAppearance.Dark, theme, user, [plugin]);

        Assert.Equal("#ABCDEF", composed.Accent);
        Assert.Equal(ThemeDensity.Compact, composed.Density);
        Assert.Equal(1.15, composed.FontScale);
        Assert.Equal("#101010", composed.Colors["Background"]);
        Assert.Equal("#202020", composed.Colors["Surface"]);
        Assert.Equal("#EEEEEE", composed.Terminal!.Foreground);
        Assert.Equal("#00FF00", composed.Terminal.Cursor);
        Assert.Equal(ThemeComposer.DefaultCorners, composed.Corners);
        Assert.True(composed.IsAcceptable);
    }

    [Fact]
    public void Defaults_without_any_theme()
    {
        var composed = ThemeComposer.Compose(ThemeAppearance.Light, null, UserAppearance.FollowTheme);
        Assert.Equal(ThemeDensity.Standard, composed.Density);
        Assert.Equal(1.0, composed.FontScale);
        Assert.Empty(composed.Colors);
        Assert.True(composed.IsAcceptable);
    }

    [Fact]
    public void Unreadable_text_refuses_the_theme()
    {
        var theme = Theme("""{ "colors": { "Background": "#1A1A1A", "Foreground": "#2A2A2A" } }""");
        var composed = ThemeComposer.Compose(ThemeAppearance.Dark, theme, UserAppearance.FollowTheme);
        Assert.False(composed.IsAcceptable);
        var problem = Assert.Single(composed.Problems);
        Assert.Equal(("Foreground", "Background"), (problem.Foreground, problem.Background));
        Assert.True(problem.Blocking);
    }

    [Fact]
    public void Contrast_uses_arcs_own_colors_for_what_the_theme_leaves_out()
    {
        var theme = Theme("""{ "colors": { "Foreground": "#F5F5F5" } }""");
        var arcLight = new Dictionary<string, string> { ["Background"] = "#FFFFFF", ["Surface"] = "#FAFAFA" };

        var composed = ThemeComposer.Compose(ThemeAppearance.Light, theme, UserAppearance.FollowTheme, baseColors: arcLight);

        Assert.False(composed.IsAcceptable);
        Assert.Equal(2, composed.Problems.Count(p => p.Blocking));
    }

    [Fact]
    public void Terminal_text_is_checked_against_the_surface_when_the_terminal_has_no_background()
    {
        var theme = Theme("""{ "colors": { "Surface": "#202020", "Background": "#101010", "Foreground": "#E0E0E0" }, "terminal": { "foreground": "#252525" } }""");
        var composed = ThemeComposer.Compose(ThemeAppearance.Dark, theme, UserAppearance.FollowTheme);
        Assert.Contains(composed.Problems, p => p.Foreground == "terminal.foreground" && p.Background == "terminal.background" && p.Blocking);
    }

    [Fact]
    public void Weak_secondary_text_is_only_a_warning()
    {
        var theme = Theme("""{ "colors": { "Background": "#FFFFFF", "Surface": "#FFFFFF", "Foreground": "#111111", "TextSecondary": "#999999" } }""");
        var composed = ThemeComposer.Compose(ThemeAppearance.Light, theme, UserAppearance.FollowTheme);
        Assert.True(composed.IsAcceptable);
        Assert.Contains(composed.Problems, p => p.Foreground == "TextSecondary" && !p.Blocking);
    }

    [Theory]
    [InlineData(ThemeDensity.Compact, 34, 46)]
    [InlineData(ThemeDensity.Standard, 40, 54)]
    [InlineData(ThemeDensity.Comfortable, 46, 62)]
    public void Density_maps_to_octopus_structure(ThemeDensity density, double top, double rail)
    {
        var metrics = DensityMetrics.For(density);
        Assert.Equal(top, metrics.TopRowHeight);
        Assert.Equal(rail, metrics.ProjectRailWidth);
    }
}
