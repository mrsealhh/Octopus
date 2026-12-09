using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.Appearance;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.Core.Settings;
using TKCode.Arc;
using TKCode.Arc.Localization;

namespace Octopus.App.Settings.Appearance;

/// <summary>
/// The appearance page: theme, accent, interface layout style (compact vs. comfortable), and interface typography
/// (custom local font family and base font size 8–24).
/// </summary>
public sealed partial class AppearanceSettingsViewModel : ObservableObject, IDisposable
{
    private readonly ThemeService _themeService;
    private readonly IReadOnlyList<string> _installedFonts;
    private string? _lastOptionsFont;
    private bool _syncingTypography;

    [ObservableProperty]
    private string _theme;

    [ObservableProperty]
    private string _density;

    [ObservableProperty]
    private IReadOnlyList<SearchableSelectOption> _fontOptions = [];

    [ObservableProperty]
    private string _selectedFontFamily = "";

    [ObservableProperty]
    private bool _hasCustomFontFamily;

    [ObservableProperty]
    private decimal _fontSize;

    [ObservableProperty]
    private double _fontSizeSlider;

    [ObservableProperty]
    private bool _hasCustomFontSize;

    public AppearanceSettingsViewModel(
        ThemeService? themeService = null,
        ISystemFontCatalog? fontCatalog = null,
        Shell.LayoutCustomizerViewModel? layoutCustomizer = null)
    {
        LayoutCustomizer = layoutCustomizer;
        _themeService = themeService ?? AppHost.Get<ThemeService>();
        var catalog = fontCatalog ?? AppHost.Get<ISystemFontCatalog>();
        _installedFonts = catalog.GetInstalledFontFamilies();
        _theme = ThemeService.Format(ArcTheme.State.Appearance);
        _density = _themeService.Density;
        Accents = [.. Enum.GetValues<ArcAccentPreset>().Select(p => new AccentChoiceViewModel(p))];
        UpdateAccentSelection();
        SyncTypographyFromService();
        ArcTheme.Manager.StateChanged += OnArcThemeChanged;
        _themeService.DensityChanged += OnDensityServiceChanged;
        _themeService.TypographyChanged += OnTypographyServiceChanged;
        ArcLanguage.Changed += OnLanguageChanged;
    }

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e) =>
        UiContext.Run(() =>
        {
            foreach (var accent in Accents)
            {
                accent.RefreshName();
            }
            RebuildFontOptions();
        });

    public IReadOnlyList<AccentChoiceViewModel> Accents { get; }

    /// <summary>The workbench layout customizer embedded at the bottom of this page; null in tests that build the page by hand.</summary>
    public Shell.LayoutCustomizerViewModel? LayoutCustomizer { get; }

    public bool HasLayoutCustomizer => LayoutCustomizer is not null;

    partial void OnThemeChanged(string value)
    {
        var appearance = ThemeService.Parse(value);
        if (appearance != ArcTheme.State.Appearance)
        {
            ArcTheme.Apply(t => t.Appearance(appearance));
        }
    }

    partial void OnDensityChanged(string value)
    {
        var normalized = UiDensityMetrics.Normalize(value);
        if (normalized != value)
        {
            Density = normalized;
            return;
        }
        if (normalized != _themeService.Density)
        {
            _themeService.SetDensity(normalized);
        }
    }

    partial void OnSelectedFontFamilyChanged(string value)
    {
        if (_syncingTypography)
        {
            return;
        }
        var normalized = AppearanceSettings.NormalizeFontFamily(value);
        _themeService.SetFontFamily(normalized);
        SyncTypographyFromService();
    }

    partial void OnFontSizeChanged(decimal value)
    {
        if (_syncingTypography)
        {
            return;
        }
        var clamped = AppearanceSettings.NormalizeFontSize((double)value)!.Value;
        if (!_themeService.FontSize.HasValue && Math.Abs(clamped - _themeService.EffectiveFontSize) < 0.01)
        {
            return;
        }
        _themeService.SetFontSize(clamped);
        SyncTypographyFromService();
    }

    partial void OnFontSizeSliderChanged(double value)
    {
        if (_syncingTypography || !double.IsFinite(value))
        {
            return;
        }
        var clamped = AppearanceSettings.NormalizeFontSize(value)!.Value;
        var stepped = AppearanceSettings.NormalizeFontSize(Math.Round(clamped, 0, MidpointRounding.AwayFromZero))!.Value;
        if (_themeService.FontSize == stepped)
        {
            return;
        }
        if (!_themeService.FontSize.HasValue && Math.Abs(clamped - _themeService.EffectiveFontSize) < 0.05)
        {
            return;
        }
        _themeService.SetFontSize(stepped);
        SyncTypographyFromService();
    }

    [RelayCommand]
    private void SelectAccent(AccentChoiceViewModel? choice)
    {
        if (choice is not null)
        {
            ArcTheme.Apply(t => t.Accent(choice.Preset));
        }
    }

    [RelayCommand]
    private void ResetFontFamily()
    {
        _themeService.SetFontFamily(null);
        SyncTypographyFromService();
    }

    [RelayCommand]
    private void ResetFontSize()
    {
        _themeService.SetFontSize(null);
        SyncTypographyFromService();
    }

    private void OnArcThemeChanged(object? sender, ArcThemeChangedEventArgs e)
    {
        Theme = ThemeService.Format(e.NewState.Appearance);
        UpdateAccentSelection();
    }

    private void OnDensityServiceChanged(object? sender, UiDensityMetrics metrics)
    {
        Density = metrics.Key;
        SyncTypographyFromService();
    }

    private void OnTypographyServiceChanged(object? sender, UiTypographySpec typography) =>
        SyncTypographyFromService();

    private void SyncTypographyFromService()
    {
        _syncingTypography = true;
        try
        {
            var savedFont = _themeService.FontFamily;
            var savedSize = _themeService.FontSize;
            var effectiveSize = _themeService.EffectiveFontSize;

            if (FontOptions.Count == 0 || !string.Equals(_lastOptionsFont, savedFont, StringComparison.Ordinal))
            {
                RebuildFontOptionsCore(savedFont);
            }
            SelectedFontFamily = CanonicalizeSelectedFont(savedFont);
            HasCustomFontFamily = savedFont is not null;
            FontSize = (decimal)effectiveSize;
            FontSizeSlider = effectiveSize;
            HasCustomFontSize = savedSize is not null;
        }
        finally
        {
            _syncingTypography = false;
        }
    }

    private void RebuildFontOptions()
    {
        _syncingTypography = true;
        try
        {
            var savedFont = _themeService.FontFamily;
            RebuildFontOptionsCore(savedFont);
            SelectedFontFamily = CanonicalizeSelectedFont(savedFont);
        }
        finally
        {
            _syncingTypography = false;
        }
    }

    private void RebuildFontOptionsCore(string? savedFont)
    {
        var defaultLabel = AppLangResources.Get(AppLangResourceKind.SettingsUiFontThemeDefault);
        var options = new List<SearchableSelectOption>(_installedFonts.Count + 2)
        {
            new("", defaultLabel, Keywords: "default theme auto 默认 主题 跟随主题"),
        };

        var savedIsInstalled = savedFont is null
            || _installedFonts.Any(f => string.Equals(f, savedFont, StringComparison.OrdinalIgnoreCase));
        if (savedFont is not null && !savedIsInstalled)
        {
            options.Add(new SearchableSelectOption(
                savedFont,
                savedFont,
                Subtitle: AppLangResources.Get(AppLangResourceKind.SettingsUiFontUnavailable)));
        }

        foreach (var font in _installedFonts)
        {
            options.Add(new SearchableSelectOption(font, font));
        }
        _lastOptionsFont = savedFont;
        FontOptions = options;
    }

    private string CanonicalizeSelectedFont(string? savedFont)
    {
        if (savedFont is null) return "";
        foreach (var installed in _installedFonts)
        {
            if (string.Equals(installed, savedFont, StringComparison.OrdinalIgnoreCase))
            {
                return installed;
            }
        }
        return savedFont;
    }

    private void UpdateAccentSelection()
    {
        var name = ThemeChoices.AccentName(ArcTheme.State.Accent);
        foreach (var accent in Accents)
        {
            accent.IsSelected = accent.Preset.ToString() == name;
        }
    }

    public void Dispose()
    {
        ArcTheme.Manager.StateChanged -= OnArcThemeChanged;
        _themeService.DensityChanged -= OnDensityServiceChanged;
        _themeService.TypographyChanged -= OnTypographyServiceChanged;
        ArcLanguage.Changed -= OnLanguageChanged;
        LayoutCustomizer?.Dispose();
    }
}
