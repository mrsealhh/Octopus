using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Octopus.App.Appearance;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Files;
using Octopus.App.Files.Code;
using Octopus.App.Localization;
using Octopus.App.Plugins;
using Octopus.App.Settings.Appearance;
using Octopus.Core.Plugins;
using Octopus.Core.Settings;
using Octopus.Platform;
using Octopus.Storage;
using Octopus.Terminal.Avalonia;
using SkiaSharp;
using TKCode.Arc;
using TKCode.Arc.DesignTokens;
using TKCode.Arc.Localization;
using Xunit;

namespace Octopus.App.Tests.Settings;

public sealed class AppearanceTypographyTests
{
    public AppearanceTypographyTests() => SettingsTestSupport.Reset();

    [Fact]
    public void System_font_catalog_filters_private_entries_deduplicates_and_sorts()
    {
        var result = SystemFontCatalog.FilterAndSort(
        [
            null,
            "",
            "   ",
            ".AppleSystemUIFont",
            ".SF NS",
            "Segoe UI",
            "dejavu sans",
            "DejaVu Sans",
            "  Arial  ",
        ]);

        Assert.Equal(["Arial", "dejavu sans", "Segoe UI"], result);
    }

    [AvaloniaFact]
    public void Monospaced_catalog_uses_skia_monospace_probe_and_leaves_interface_catalog_unrestricted()
    {
        var catalog = new SystemFontCatalog();
        var monospaced = catalog.GetMonospacedFontFamilies();
        var installed = catalog.GetInstalledFontFamilies();

        Assert.NotEmpty(monospaced);
        Assert.All(monospaced, font =>
        {
            Assert.Contains(font, installed);
            using var typeface = SKFontManager.Default.MatchFamily(font);
            Assert.NotNull(typeface);
            Assert.True(SystemFontCatalog.IsMonospacedTypeface(typeface));
        });
        Assert.Contains(installed, font => !monospaced.Contains(font, StringComparer.OrdinalIgnoreCase));
    }

    [AvaloniaFact]
    public void Geist_mono_family_name_resolves_to_bundled_geist_mono_instead_of_default_inter()
    {
        var manager = FontManager.Current;
        Assert.NotNull(manager);
        Assert.True(manager.TryGetGlyphTypeface(new Typeface(new FontFamily("Geist Mono")), out var glyph));
        Assert.NotNull(glyph);
        Assert.Equal("Geist Mono", glyph.FamilyName, ignoreCase: true);
        Assert.False(string.Equals(glyph.FamilyName, "Inter", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Typography_scale_clamps_range_and_scales_proportionally()
    {
        var minScale = UiTypographyScale.Compute(UiDensityMetrics.Compact, 2);
        Assert.Equal(8, minScale.TypeBase);
        Assert.True(minScale.TypeXS >= 6.5);
        Assert.True(minScale.TypeSM < minScale.TypeBase);
        Assert.True(minScale.TypeLG > minScale.TypeBase);
        Assert.Equal(UiDensityMetrics.Compact.ControlSizeSM, minScale.ControlSizeSM);

        var maxScale = UiTypographyScale.Compute(UiDensityMetrics.Compact, 40);
        Assert.Equal(24, maxScale.TypeBase);
        Assert.True(maxScale.TypeXL > maxScale.TypeBase);
        Assert.True(maxScale.ControlSizeSM > UiDensityMetrics.Compact.ControlSizeSM);
        Assert.True(maxScale.SidebarRowHeight > UiDensityMetrics.Compact.SidebarRowHeight);
    }

    [AvaloniaFact]
    public void Custom_ui_font_and_size_apply_live_and_survive_theme_and_density_switches()
    {
        var themeService = AppHost.Get<ThemeService>();
        var settings = AppHost.Get<ISettingsStore>();
        var defaultBodyFont = ReadFontToken(ArcDesignTokenKind.BodyFontFamily);
        var defaultMonoFont = ReadFontToken(ArcDesignTokenKind.MonoFontFamily);

        var window = new Window { Width = 640, Height = 400 };
        var terminal = new TerminalControl
        {
            FontFamily = new FontFamily("JetBrains Mono"),
            FontSize = 14,
        };
        window.Content = terminal;
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            themeService.SetFontFamily("DejaVu Sans");
            themeService.SetFontSize(18);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal("DejaVu Sans", settings.Current.Appearance.FontFamily);
            Assert.Equal(18, settings.Current.Appearance.FontSize);
            Assert.Equal("DejaVu Sans", ReadFontToken(ArcDesignTokenKind.BodyFontFamily).Name);
            Assert.Equal("DejaVu Sans", ReadFontToken(ArcDesignTokenKind.DisplayFontFamily).Name);
            Assert.Equal(defaultMonoFont, ReadFontToken(ArcDesignTokenKind.MonoFontFamily));
            Assert.Equal(18, ReadDoubleToken(ArcDesignTokenKind.TypeBase));
            Assert.Equal("DejaVu Sans", window.FontFamily.Name);
            Assert.Equal(18, window.FontSize);

            // Terminal font and font size remain completely independent.
            Assert.Equal("JetBrains Mono", terminal.FontFamily.Name);
            Assert.Equal(14, terminal.FontSize);

            // Switching Light / Dark preserves user typography.
            ArcTheme.Apply(t => t.Appearance(ArcAppearance.Dark));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("DejaVu Sans", ReadFontToken(ArcDesignTokenKind.BodyFontFamily).Name);
            Assert.Equal(18, ReadDoubleToken(ArcDesignTokenKind.TypeBase));

            ArcTheme.Apply(t => t.Appearance(ArcAppearance.Light));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("DejaVu Sans", ReadFontToken(ArcDesignTokenKind.BodyFontFamily).Name);
            Assert.Equal(18, ReadDoubleToken(ArcDesignTokenKind.TypeBase));

            // Switching density preserves custom font & font size.
            themeService.SetDensity(UiDensityValues.Comfortable);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("DejaVu Sans", ReadFontToken(ArcDesignTokenKind.BodyFontFamily).Name);
            Assert.Equal(18, ReadDoubleToken(ArcDesignTokenKind.TypeBase));

            // Resetting restores built-in font and active density's default font size.
            themeService.ResetTypography();
            Dispatcher.UIThread.RunJobs();
            Assert.Null(settings.Current.Appearance.FontFamily);
            Assert.Null(settings.Current.Appearance.FontSize);
            Assert.Equal(defaultBodyFont, ReadFontToken(ArcDesignTokenKind.BodyFontFamily));
            Assert.Equal(UiDensityMetrics.Comfortable.TypeBase, ReadDoubleToken(ArcDesignTokenKind.TypeBase));

            // Out-of-range calls are clamped to [8, 24].
            themeService.SetFontSize(4);
            Assert.Equal(8, settings.Current.Appearance.FontSize);
            Assert.Equal(8, ReadDoubleToken(ArcDesignTokenKind.TypeBase));

            themeService.SetFontSize(36);
            Assert.Equal(24, settings.Current.Appearance.FontSize);
            Assert.Equal(24, ReadDoubleToken(ArcDesignTokenKind.TypeBase));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Custom_ui_font_overrides_plugin_theme_font_and_falls_back_when_reset()
    {
        ArcTheme.Apply(b => b.Appearance(ArcAppearance.Dark));
        var themeService = AppHost.Get<ThemeService>();
        var pluginThemes = AppHost.Get<PluginThemes>();
        pluginThemes.Register(
            "test.typography",
            "serif-theme",
            JsonNode.Parse("""{"appearance":"dark","fonts":{"ui":"Georgia"},"colors":{"Accent":"#642CC2","AccentForeground":"#FFFFFF"}}"""),
            "Serif Theme");
        pluginThemes.Choose(ThemeAppearance.Dark, "test.typography/serif-theme");
        pluginThemes.Apply();
        Dispatcher.UIThread.RunJobs();

        // Following theme default picks up the plugin theme's uiFont.
        Assert.Null(themeService.FontFamily);
        Assert.Equal("Georgia", ReadFontToken(ArcDesignTokenKind.BodyFontFamily).Name);

        // User custom font overrides the plugin theme's uiFont and survives pluginThemes.Apply().
        themeService.SetFontFamily("DejaVu Sans");
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("DejaVu Sans", ReadFontToken(ArcDesignTokenKind.BodyFontFamily).Name);

        pluginThemes.Apply();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("DejaVu Sans", ReadFontToken(ArcDesignTokenKind.BodyFontFamily).Name);

        // Resetting back to theme default restores the plugin theme's uiFont immediately.
        themeService.SetFontFamily(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("Georgia", ReadFontToken(ArcDesignTokenKind.BodyFontFamily).Name);
    }

    [AvaloniaFact]
    public void Startup_theme_restores_persisted_font_and_size_after_restart()
    {
        using var paths = new TempSettingsPaths();
        using (var store = new JsonSettingsStore(paths))
        {
            using var firstService = new ThemeService(store);
            firstService.SetFontFamily("DejaVu Sans");
            firstService.SetFontSize(20);
            store.Flush();
        }

        // Reset applied theme to defaults, then simulate a cold restart loading from disk.
        var freshStore = new JsonSettingsStore(paths);
        freshStore.Load();
        using var restartedService = new ThemeService(freshStore);
        ArcTheme.Apply(restartedService.ApplyStartupTheme);
        restartedService.Track();
        Dispatcher.UIThread.RunJobs();

        Assert.Equal("DejaVu Sans", restartedService.FontFamily);
        Assert.Equal(20, restartedService.FontSize);
        Assert.Equal("DejaVu Sans", ReadFontToken(ArcDesignTokenKind.BodyFontFamily).Name);
        Assert.Equal(20, ReadDoubleToken(ArcDesignTokenKind.TypeBase));
    }

    [AvaloniaFact]
    public void Appearance_page_view_and_viewmodel_manage_font_size_selection_reset_and_language()
    {
        var settings = AppHost.Get<ISettingsStore>();
        var themeService = AppHost.Get<ThemeService>();
        var catalog = new FakeFontCatalog(["Arial", "DejaVu Sans", "Noto Sans"]);
        using var vm = new AppearanceSettingsViewModel(themeService, catalog);

        var page = new AppearancePageView { DataContext = vm };
        var window = new Window { Width = 1000, Height = 720, Content = page };
        var previousLang = ArcLanguage.Current;
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var fontSelect = page.FindControl<SearchableSelect>("UiFontSelect");
            var sizeSlider = page.FindControl<TKCode.Arc.Slider>("UiFontSizeSlider");
            var sizeField = page.FindControl<NumberField>("UiFontSizeField");
            var resetFontBtn = page.FindControl<TKCode.Arc.Button>("ResetFontFamilyButton");
            var resetSizeBtn = page.FindControl<TKCode.Arc.Button>("ResetFontSizeButton");
            Assert.NotNull(fontSelect);
            Assert.NotNull(sizeSlider);
            Assert.NotNull(sizeField);
            Assert.NotNull(resetFontBtn);
            Assert.NotNull(resetSizeBtn);

            // Opening the page with defaults does not silently write custom overrides.
            Assert.Null(settings.Current.Appearance.FontFamily);
            Assert.Null(settings.Current.Appearance.FontSize);
            Assert.Equal("", vm.SelectedFontFamily);
            Assert.False(vm.HasCustomFontFamily);
            Assert.False(vm.HasCustomFontSize);
            Assert.False(resetFontBtn.IsVisible);
            Assert.False(resetSizeBtn.IsVisible);
            Assert.Equal((decimal)UiDensityMetrics.Compact.TypeBase, vm.FontSize);
            Assert.Equal(4, vm.FontOptions.Count);
            Assert.Equal("", vm.FontOptions[0].Value);

            // Switching density while FontSize is default updates displayed effective size without writing custom FontSize.
            vm.Density = UiDensityValues.Comfortable;
            Dispatcher.UIThread.RunJobs();
            Assert.Null(settings.Current.Appearance.FontSize);
            Assert.False(vm.HasCustomFontSize);
            Assert.Equal((decimal)UiDensityMetrics.Comfortable.TypeBase, vm.FontSize);

            // Selecting a local font applies immediately and shows the reset button.
            vm.SelectedFontFamily = "DejaVu Sans";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("DejaVu Sans", settings.Current.Appearance.FontFamily);
            Assert.True(vm.HasCustomFontFamily);
            Assert.True(resetFontBtn.IsVisible);

            // Adjusting font size clamps to [8, 24] and syncs slider & field.
            vm.FontSize = 30m;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(24, settings.Current.Appearance.FontSize);
            Assert.Equal(24m, vm.FontSize);
            Assert.Equal(24.0, vm.FontSizeSlider);
            Assert.True(vm.HasCustomFontSize);
            Assert.True(resetSizeBtn.IsVisible);

            vm.FontSizeSlider = 10.0;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(10, settings.Current.Appearance.FontSize);
            Assert.Equal(10m, vm.FontSize);

            // Language switch updates the theme-default option label while preserving the chosen font.
            ArcLanguage.Set(LanguageTags.EnUS);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.SettingsUiFontThemeDefault), vm.FontOptions[0].Label);
            Assert.Equal("DejaVu Sans", vm.SelectedFontFamily);

            ArcLanguage.Set(LanguageTags.ZhCN);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.SettingsUiFontThemeDefault), vm.FontOptions[0].Label);
            Assert.Equal("DejaVu Sans", vm.SelectedFontFamily);

            // Reset commands clear overrides and restore defaults.
            vm.ResetFontFamilyCommand.Execute(null);
            vm.ResetFontSizeCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.Null(settings.Current.Appearance.FontFamily);
            Assert.Null(settings.Current.Appearance.FontSize);
            Assert.Equal("", vm.SelectedFontFamily);
            Assert.False(vm.HasCustomFontFamily);
            Assert.False(vm.HasCustomFontSize);
            Assert.False(resetFontBtn.IsVisible);
            Assert.False(resetSizeBtn.IsVisible);
        }
        finally
        {
            window.Close();
            ArcLanguage.Set(previousLang);
        }
    }

    [AvaloniaFact]
    public void Unavailable_saved_font_remains_selectable_in_font_options()
    {
        var themeService = AppHost.Get<ThemeService>();
        themeService.SetFontFamily("Missing Custom Font");
        using var vm = new AppearanceSettingsViewModel(themeService, new FakeFontCatalog(["Arial", "DejaVu Sans"]));

        Assert.Equal("Missing Custom Font", vm.SelectedFontFamily);
        Assert.Contains(vm.FontOptions, o => o.Value == "Missing Custom Font" && !string.IsNullOrWhiteSpace(o.Subtitle));
    }

    [Fact]
    public void System_font_catalog_filters_windows_vertical_and_macos_hidden_fonts()
    {
        var filtered = SystemFontCatalog.FilterAndSort([".AppleSystemUIFont", "@Microsoft YaHei", "@SimSun", "Inter", "inter", "  "]);
        Assert.Equal(["Inter"], filtered);
    }

    [Fact]
    public void Windows_terminal_catalog_reads_defaults_profiles_and_jsonc_without_duplicates()
    {
        var root = Directory.CreateTempSubdirectory("octopus-windows-terminal-fonts-").FullName;
        try
        {
            var settings = Path.Combine(root, "settings.json");
            File.WriteAllText(settings, """
                {
                  // Packaged Windows Terminal settings allow comments and trailing commas.
                  "profiles": {
                    "defaults": { "font": { "face": "JetBrainsMono Nerd Font Mono", }, },
                    "list": [
                      { "name": "PowerShell", "font": { "face": "JetBrainsMono Nerd Font Mono" } },
                      { "name": "Override", "font": { "face": "Cascadia Code" } },
                      { "name": "Inherited" },
                      { "name": "Blank", "font": { "face": "   " } },
                    ],
                  },
                }
                """);
            var fragment = Path.Combine(root, "fragment.json");
            File.WriteAllText(fragment, """
                { "profiles": [{ "font": { "face": "Ubuntu Mono" } }, { "font": { "face": "ubuntu mono" } }] }
                """);

            var fonts = WindowsTerminalFontCatalog.ReadFromFiles(settings, [fragment]);
            Assert.Equal(["JetBrainsMono Nerd Font Mono", "Cascadia Code", "Ubuntu Mono"], fonts);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Windows_terminal_catalog_handles_duplicate_keys_array_profiles_and_legacy_font_face()
    {
        var root = Directory.CreateTempSubdirectory("octopus-windows-terminal-fonts-").FullName;
        try
        {
            var settings = Path.Combine(root, "settings.json");
            File.WriteAllText(settings, """
                {
                  "copyOnSelect": true,
                  "copyOnSelect": false,
                  "profiles": [
                    { "name": "Legacy", "fontFace": "Consolas" },
                    { "name": "ModernOverridesLegacy", "fontFace": "Courier New", "font": { "face": "Cascadia Mono" } },
                    { "name": "BlankModernFallsBack", "fontFace": "Fira Code", "font": { "face": "   " } },
                    { "name": "DuplicateCase", "fontFace": "consolas" }
                  ]
                }
                """);
            var fragmentDir = Path.Combine(root, "Fragments", "Sub");
            Directory.CreateDirectory(fragmentDir);
            File.WriteAllText(Path.Combine(fragmentDir, "extra.json"), """
                {
                  "extra": 1,
                  "extra": 2,
                  "profiles": [
                    { "fontFace": "Hack Nerd Font" }
                  ]
                }
                """);

            var fonts = WindowsTerminalFontCatalog.ReadFromFiles(settings, [Path.Combine(root, "Fragments")]);
            Assert.Equal(["Consolas", "Cascadia Mono", "Fira Code", "Hack Nerd Font"], fonts);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Windows_terminal_catalog_skips_missing_and_invalid_settings()
    {
        var root = Directory.CreateTempSubdirectory("octopus-windows-terminal-fonts-").FullName;
        try
        {
            var settings = Path.Combine(root, "settings.json");
            File.WriteAllText(settings, "{ definitely not JSON");
            Assert.Empty(WindowsTerminalFontCatalog.ReadFromFiles(settings, [Path.Combine(root, "missing.json")]));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Windows_terminal_catalog_returns_no_fonts_outside_windows()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        Assert.Empty(new WindowsTerminalFontCatalog().GetPreferredFontFamilies());
    }

    [AvaloniaFact]
    public void Case_insensitive_saved_font_canonicalizes_to_installed_option_casing()
    {
        var themeService = AppHost.Get<ThemeService>();
        themeService.SetFontFamily("arial");
        using var vm = new AppearanceSettingsViewModel(themeService, new FakeFontCatalog(["Arial", "DejaVu Sans"]));

        Assert.Equal("Arial", vm.SelectedFontFamily);
        Assert.Contains(vm.FontOptions, o => string.Equals(o.Value, vm.SelectedFontFamily, StringComparison.Ordinal));
    }

    [AvaloniaFact]
    public void Code_surface_and_code_view_stay_isolated_from_custom_ui_font_and_size()
    {
        var themeService = AppHost.Get<ThemeService>();
        var monoBefore = ReadFontToken(ArcDesignTokenKind.MonoFontFamily);

        var codeSurface = new CodeSurface { Text = "var x = 1;" };
        var fallbackCodeView = new CodeView { Text = "+added" };
        var panel = new StackPanel { Children = { codeSurface, fallbackCodeView } };
        var window = new Window { Width = 600, Height = 400, Content = panel };
        window.Show();
        try
        {
            themeService.SetFontFamily("Georgia");
            themeService.SetFontSize(22);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            // Window inherits custom UI typography.
            Assert.Equal(22, window.FontSize);
            Assert.Contains("Georgia", window.FontFamily.Name, StringComparison.OrdinalIgnoreCase);

            // CodeSurface and fallback CodeView keep monospace and 13pt even after ClearValue(FontFamilyProperty).
            codeSurface.MonoFontFamily = "Courier New";
            codeSurface.MonoFontFamily = null;
            fallbackCodeView.ClearValue(CodeView.FontFamilyProperty);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(13, codeSurface.CodeView.FontSize);
            Assert.Equal(13, fallbackCodeView.FontSize);
            Assert.Equal(monoBefore.Name, codeSurface.CodeView.FontFamily.Name);
            Assert.Equal(monoBefore.Name, fallbackCodeView.FontFamily.Name);

            // Enlarged UI font scales top-row height above enlarged DockTabHeight to prevent clipping.
            var scaled = UiTypographyScale.Compute(UiDensityMetrics.Compact, 22);
            var topRow = UiTypography.ResolveTopRowHeight(UiDensityMetrics.Compact, new UiTypographySpec("Georgia", 22));
            Assert.True(topRow > scaled.DockTabHeight);
        }
        finally
        {
            window.Close();
        }
    }

    private static FontFamily ReadFontToken(ArcDesignTokenKind kind)
    {
        var app = Application.Current!;
        Assert.True(app.TryGetResource(ArcDesignTokens.Key(kind), app.ActualThemeVariant, out var value));
        return Assert.IsType<FontFamily>(value);
    }

    private static double ReadDoubleToken(ArcDesignTokenKind kind)
    {
        var app = Application.Current!;
        Assert.True(app.TryGetResource(ArcDesignTokens.Key(kind), app.ActualThemeVariant, out var value));
        return Assert.IsType<double>(value);
    }

    private sealed class FakeFontCatalog(IReadOnlyList<string> fonts) : ISystemFontCatalog
    {
        public IReadOnlyList<string> GetInstalledFontFamilies() => fonts;
    }

    private sealed class TempSettingsPaths : IAppPaths, IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("octopus-typography-test-");
        public string DataDirectory => Path.Combine(_root.FullName, "data");
        public string CacheDirectory => Path.Combine(_root.FullName, "cache");
        public void Dispose() => _root.Delete(true);
    }
}
