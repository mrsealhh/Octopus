using System.Text;
using AwA.Arc;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.Core.Settings;
using Octopus.Platform;
using Octopus.Plugins.Themes;
using Octopus.Storage;

namespace Octopus.App.Appearance;

/// <summary>
/// Keeps <see cref="ArcThemeManager"/>, Octopus layout density, custom typography, plugin theme overrides,
/// and <see cref="ISettingsStore"/> in sync at runtime. 1:1 AwAUI counterpart of <c>Octopus.App.Appearance.ThemeService</c>.
/// <para>
/// Core <c>--arc-*</c> overrides are pushed through <see cref="ArcThemeState.CssOverrides"/> (keeping inline
/// overrides on <c>RootElement</c> well below AwAUI's 256-entry <c>Element.MaxOverrides</c> cap), while the
/// full set of <c>--octopus-*</c> density, typography, and <c>--octopus-theme-*</c> workbench/chrome variables
/// is published via <see cref="AppStyleSheets.RegisterOrUpdate"/> so every window and portal inherits them automatically.
/// </para>
/// </summary>
public sealed class AwThemeService : IDisposable
{
    public const string DynamicTokensSourceName = "octopus:appearance/runtime-tokens.css";

    private static readonly HashSet<string> CoreArcInlineOverrideKeys = new(StringComparer.Ordinal)
    {
        "--arc-background",
        "--arc-surface",
        "--arc-surface-raised",
        "--arc-surface-muted",
        "--arc-scrim",
        "--arc-foreground",
        "--arc-text-secondary",
        "--arc-text-muted",
        "--arc-border",
        "--arc-border-subtle",
        "--arc-border-strong",
        "--arc-accent",
        "--arc-accent-strong",
        "--arc-accent-subtle",
        "--arc-accent-foreground",
        "--arc-success",
        "--arc-warning",
        "--arc-danger",
        "--arc-success-subtle",
        "--arc-warning-subtle",
        "--arc-danger-subtle",
        "--arc-focus-ring",
        "--arc-control-sm",
        "--arc-control-md",
        "--arc-control-lg",
        "--arc-btn-px-sm",
        "--arc-btn-px-md",
        "--arc-type-xs",
        "--arc-type-sm",
        "--arc-type-base",
        "--arc-type-lg",
        "--arc-type-xl",
        "--arc-type-2xl",
        "--arc-font-body",
        "--arc-font-display",
        "--arc-font-mono",
    };

    private readonly ISettingsStore _settings;
    private readonly ISystemAppearance? _systemAppearance;
    private readonly Action<Action>? _dispatchToUi;
    private IAppearancePreference? _appearancePreference;
    private bool _subscribedToSystemAppearance;
    private ComposedTheme? _pluginLightTheme;
    private ComposedTheme? _pluginDarkTheme;
    private int _pluginThemeVersion;
    private AwWindowGlassRuntime _glassRuntime = AwWindowGlassRuntime.Default;
    private ThemeFingerprint? _lastAppliedFingerprint;
    private ArcThemeState? _lastAppliedState;
    private string _appliedStreamRevealEffect;
    private string _appliedStreamRevealUnit;
    private bool _disposed;

    public AwThemeService(
        ISettingsStore settings,
        IAppearancePreference? appearancePreference = null,
        ISystemAppearance? systemAppearance = null,
        Action<Action>? dispatchToUi = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _systemAppearance = systemAppearance;
        _dispatchToUi = dispatchToUi;
        var appearance = _settings.Current.Appearance;
        _appliedStreamRevealEffect = StreamRevealEffectValues.Normalize(appearance.StreamRevealEffect);
        _appliedStreamRevealUnit = StreamRevealUnitValues.Normalize(appearance.StreamRevealUnit);

        SubscribeAppearanceSource(appearancePreference);
    }

    /// <summary>Persisted theme mode (<c>system</c>, <c>light</c>, or <c>dark</c>).</summary>
    public string ThemeMode => NormalizeThemeMode(_settings.Current.Appearance.Theme);

    /// <summary>Resolved dark flag after applying OS preference when <see cref="ThemeMode"/> is <c>system</c>.</summary>
    public bool IsDark => ResolveAppearance(ThemeMode) == ArcAppearance.Dark;

    /// <summary>Current layout density key (<c>compact</c> or <c>comfortable</c>).</summary>
    public string Density => AwUiDensityMetrics.Normalize(_settings.Current.Appearance.Density);

    /// <summary>Metrics for the active layout density.</summary>
    public AwUiDensityMetrics Metrics => AwUiDensityMetrics.For(_settings.Current.Appearance.Density);

    /// <summary>Custom interface font family, or null when following the theme default.</summary>
    public string? FontFamily => AppearanceSettings.NormalizeFontFamily(_settings.Current.Appearance.FontFamily);

    /// <summary>Custom interface base font size (8–24), or null when following the density default.</summary>
    public double? FontSize => AppearanceSettings.NormalizeFontSize(_settings.Current.Appearance.FontSize);

    /// <summary>Effective base UI font size currently in effect.</summary>
    public double EffectiveFontSize => FontSize ?? Metrics.TypeBase;

    /// <summary>Current normalized interface typography settings.</summary>
    public AwUiTypographySpec Typography => AwUiTypographySpec.From(_settings.Current.Appearance);

    /// <summary>Current streaming text reveal effect key.</summary>
    public string StreamRevealEffect => Volatile.Read(ref _appliedStreamRevealEffect);

    /// <summary>Current streaming text reveal granularity key.</summary>
    public string StreamRevealUnit => Volatile.Read(ref _appliedStreamRevealUnit);

    /// <summary>Active plugin composed theme matching the resolved light/dark appearance, or null.</summary>
    public ComposedTheme? ActiveComposedTheme => IsDark ? _pluginDarkTheme : _pluginLightTheme;

    /// <summary>Current window glass and accessibility telemetry.</summary>
    public AwWindowGlassRuntime WindowGlassRuntime => _glassRuntime;

    /// <summary>Raised whenever any theme, accent, density, typography, or plugin theme setting is applied.</summary>
    public event EventHandler<ArcThemeState>? ThemeApplied;

    /// <summary>Raised after the layout density changes.</summary>
    public event EventHandler<AwUiDensityMetrics>? DensityChanged;

    /// <summary>Raised after custom font family or font size changes.</summary>
    public event EventHandler<AwUiTypographySpec>? TypographyChanged;

    /// <summary>Raised after the streaming reveal effect or unit changes.</summary>
    public event EventHandler? StreamRevealChanged;

    /// <summary>Attaches a <see cref="UIRoot"/> to receive all Arc + Octopus CSS variables and applies the current theme.</summary>
    public void Attach(UIRoot root)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArcThemeManager.Attach(root);
        ApplyCurrent();
    }

    /// <summary>Attaches an <see cref="Element"/> to receive all Arc + Octopus CSS variables and applies the current theme.</summary>
    public void Attach(Element element)
    {
        ArgumentNullException.ThrowIfNull(element);
        ArcThemeManager.Attach(element);
        ApplyCurrent();
    }

    /// <summary>Builds the <see cref="ArcThemeState"/> (core inline Arc variables) for the current settings.</summary>
    public ArcThemeState BuildThemeState()
    {
        BuildThemeStateAndVariables(out var state, out _);
        return state;
    }

    /// <summary>
    /// Computes the complete CSS custom property dictionary (<c>--arc-*</c>, <c>--octopus-*</c>, <c>--octopus-theme-*</c>)
    /// for the active theme state.
    /// </summary>
    public IReadOnlyDictionary<string, string> BuildCurrentCssVariables()
    {
        BuildThemeStateAndVariables(out var state, out var allOverrides);
        return state.ResolveTokens().ToCssVariables(allOverrides);
    }

    /// <summary>
    /// Attaches or replaces the host platform's <see cref="IAppearancePreference"/> after construction
    /// and reconciles the active theme when following <c>system</c> appearance.
    /// </summary>
    public void AttachAppearancePreference(IAppearancePreference? appearancePreference)
    {
        if (_disposed || ReferenceEquals(_appearancePreference, appearancePreference))
        {
            return;
        }

        UnsubscribeAppearanceSource();
        SubscribeAppearanceSource(appearancePreference);

        if (string.Equals(ThemeMode, "system", StringComparison.Ordinal))
        {
            ApplyCurrent();
        }
    }

    /// <summary>Computes and pushes the current theme state to <see cref="ArcThemeManager"/> and <see cref="AppStyleSheets"/>.</summary>
    public ArcThemeState ApplyCurrent()
    {
        var appearance = _settings.Current.Appearance;
        Volatile.Write(ref _appliedStreamRevealEffect, StreamRevealEffectValues.Normalize(appearance.StreamRevealEffect));
        Volatile.Write(ref _appliedStreamRevealUnit, StreamRevealUnitValues.Normalize(appearance.StreamRevealUnit));

        var fingerprint = BuildFingerprint(appearance);
        if (_lastAppliedFingerprint == fingerprint
            && _lastAppliedState is { } cachedState
            && ReferenceEquals(ArcThemeManager.Peek(), cachedState))
        {
            return cachedState;
        }

        BuildThemeStateAndVariables(out var state, out var allOverrides);
        PublishDynamicStylesheet(allOverrides);
        var applied = ArcThemeManager.Apply(state);
        _lastAppliedFingerprint = fingerprint;
        _lastAppliedState = applied;
        ThemeApplied?.Invoke(this, applied);
        return applied;
    }

    /// <summary>Switches the theme mode (<c>system</c>, <c>light</c>, or <c>dark</c>), applies it live, and persists it.</summary>
    public void SetTheme(string? theme)
    {
        var normalized = NormalizeThemeMode(theme);
        if (!string.Equals(_settings.Current.Appearance.Theme, normalized, StringComparison.Ordinal))
        {
            _settings.Update(s => s.Appearance.Theme = normalized);
        }

        ApplyCurrent();
    }

    /// <summary>Switches the accent to one of the built-in <see cref="ArcAccentPreset"/> values.</summary>
    public void SetAccent(ArcAccentPreset preset)
    {
        var formatted = preset == ArcAccentPreset.Neutral
            ? null
            : AwThemeChoices.FormatSettingsAccent(ArcPalette.GetSeed(preset));
        if (!string.Equals(_settings.Current.Appearance.Accent, formatted, StringComparison.Ordinal))
        {
            _settings.Update(s => s.Appearance.Accent = formatted);
        }

        ApplyCurrent();
    }

    /// <summary>Switches the accent to a custom color hex (<c>#RRGGBB</c> / <c>#AARRGGBB</c>) or preset name; null resets to Neutral.</summary>
    public void SetAccent(string? accent)
    {
        string? formatted = null;
        if (AwThemeChoices.TryParseAccent(accent, out var color))
        {
            formatted = AwThemeChoices.FormatSettingsAccent(color);
        }

        if (!string.Equals(_settings.Current.Appearance.Accent, formatted, StringComparison.Ordinal))
        {
            _settings.Update(s => s.Appearance.Accent = formatted);
        }

        ApplyCurrent();
    }

    /// <summary>Switches the layout density (<c>compact</c> or <c>comfortable</c>), applies it live, and persists it.</summary>
    public void SetDensity(string? density)
    {
        var normalized = AwUiDensityMetrics.Normalize(density);
        if (!string.Equals(_settings.Current.Appearance.Density, normalized, StringComparison.Ordinal))
        {
            _settings.Update(s => s.Appearance.Density = normalized);
        }

        ApplyCurrent();
        DensityChanged?.Invoke(this, Metrics);
    }

    /// <summary>Sets the custom interface font family (null or blank restores theme default).</summary>
    public void SetFontFamily(string? fontFamily)
    {
        var normalized = AppearanceSettings.NormalizeFontFamily(fontFamily);
        if (!string.Equals(_settings.Current.Appearance.FontFamily, normalized, StringComparison.Ordinal))
        {
            _settings.Update(s => s.Appearance.FontFamily = normalized);
        }

        ApplyCurrent();
        TypographyChanged?.Invoke(this, Typography);
    }

    /// <summary>Sets the custom interface base font size (clamped 8–24; null restores density default).</summary>
    public void SetFontSize(double? fontSize)
    {
        var normalized = AppearanceSettings.NormalizeFontSize(fontSize);
        if (_settings.Current.Appearance.FontSize != normalized)
        {
            _settings.Update(s => s.Appearance.FontSize = normalized);
        }

        ApplyCurrent();
        TypographyChanged?.Invoke(this, Typography);
    }

    /// <summary>Restores both interface font family and font size to their defaults.</summary>
    public void ResetTypography()
    {
        if (_settings.Current.Appearance.FontFamily is not null || _settings.Current.Appearance.FontSize is not null)
        {
            _settings.Update(s =>
            {
                s.Appearance.FontFamily = null;
                s.Appearance.FontSize = null;
            });
        }

        ApplyCurrent();
        TypographyChanged?.Invoke(this, Typography);
    }

    /// <summary>Switches the streaming text reveal effect, applies it live, and persists it.</summary>
    public void SetStreamRevealEffect(string? effect)
    {
        var normalized = StreamRevealEffectValues.Normalize(effect);
        if (!string.Equals(_settings.Current.Appearance.StreamRevealEffect, normalized, StringComparison.Ordinal))
        {
            _settings.Update(s => s.Appearance.StreamRevealEffect = normalized);
        }

        Volatile.Write(ref _appliedStreamRevealEffect, normalized);
        StreamRevealChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Switches the streaming text reveal granularity, applies it live, and persists it.</summary>
    public void SetStreamRevealUnit(string? unit)
    {
        var normalized = StreamRevealUnitValues.Normalize(unit);
        if (!string.Equals(_settings.Current.Appearance.StreamRevealUnit, normalized, StringComparison.Ordinal))
        {
            _settings.Update(s => s.Appearance.StreamRevealUnit = normalized);
        }

        Volatile.Write(ref _appliedStreamRevealUnit, normalized);
        StreamRevealChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Installs or clears runtime plugin composed themes for light and dark appearances (compatible with
    /// <see cref="ThemeComposer"/> and plugin theme overrides) and reapplies CSS variables immediately.
    /// </summary>
    public void SetPluginComposedThemes(ComposedTheme? lightTheme, ComposedTheme? darkTheme)
    {
        if (ReferenceEquals(_pluginLightTheme, lightTheme) && ReferenceEquals(_pluginDarkTheme, darkTheme))
        {
            return;
        }

        _pluginLightTheme = lightTheme;
        _pluginDarkTheme = darkTheme;
        _pluginThemeVersion++;
        ApplyCurrent();
    }

    /// <summary>Updates window glass and accessibility runtime state and reapplies theme variables if changed.</summary>
    public void UpdateWindowGlassRuntime(AwWindowGlassRuntime runtime)
    {
        if (_glassRuntime == runtime)
        {
            return;
        }

        _glassRuntime = runtime;
        ApplyCurrent();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        UnsubscribeAppearanceSource();
    }

    public static string NormalizeThemeMode(string? theme) => theme?.Trim().ToLowerInvariant() switch
    {
        "light" => "light",
        "dark" => "dark",
        _ => "system",
    };

    private void BuildThemeStateAndVariables(
        out ArcThemeState state,
        out Dictionary<string, string> allOverrides)
    {
        var appearanceSettings = _settings.Current.Appearance;
        var resolvedAppearance = ResolveAppearance(appearanceSettings.Theme);
        var metrics = AwUiDensityMetrics.For(appearanceSettings.Density);
        var typography = AwUiTypographySpec.From(appearanceSettings);
        var composed = resolvedAppearance == ArcAppearance.Dark ? _pluginDarkTheme : _pluginLightTheme;

        var builder = new ArcThemeBuilder();
        builder.Appearance(resolvedAppearance);
        metrics.ApplyToArc(builder, composed?.ExplicitCorners);

        if (_glassRuntime.ReduceMotion)
        {
            builder.Motion(ArcMotionLevel.Reduced);
        }

        if (AwThemeChoices.TryParseAccent(appearanceSettings.Accent, out var seed))
        {
            if (AwThemeChoices.TryMatchPreset(seed) is { } matchedPreset)
            {
                builder.Accent(matchedPreset);
            }
            else
            {
                builder.Accent(seed);
            }
        }
        else
        {
            builder.Accent(ArcAccentPreset.Neutral);
        }

        var provisionalState = builder.Build();
        var tokens = provisionalState.ResolveTokens();

        allOverrides = new Dictionary<string, string>(StringComparer.Ordinal);
        metrics.WriteCssVariables(allOverrides);
        AwUiTypography.WriteCssVariables(allOverrides, metrics, typography);
        AwWorkbenchThemeResources.WriteCssVariables(allOverrides, tokens, composed, _glassRuntime);

        // Keep Element.SetStyleOverrides well below AwAUI's 256-entry MaxOverrides cap:
        // push only core --arc-* overrides inline, and emit all --octopus-* / extended tokens into the runtime stylesheet.
        foreach (var (name, value) in allOverrides)
        {
            if (CoreArcInlineOverrideKeys.Contains(name))
            {
                builder.CssVariable(name, value);
            }
        }

        state = builder.Build();
    }

    private static void PublishDynamicStylesheet(IReadOnlyDictionary<string, string> allOverrides)
    {
        var sb = new StringBuilder(allOverrides.Count * 48 + 32);
        sb.Append(":root {\n");
        foreach (var (name, value) in allOverrides)
        {
            // Keep color overrides scoped to ArcThemeManager inline state so light/dark switches never
            // leave stale colors in :root, while publishing typography, control sizing, and all
            // --octopus-* / --arc-dock-* tokens into :root so every window and portal inherits them.
            if (CoreArcInlineOverrideKeys.Contains(name)
                && !name.StartsWith("--arc-type-", StringComparison.Ordinal)
                && !name.StartsWith("--arc-font-", StringComparison.Ordinal)
                && !name.StartsWith("--arc-control-", StringComparison.Ordinal)
                && !name.StartsWith("--arc-btn-px-", StringComparison.Ordinal))
            {
                continue;
            }

            sb.Append("    ").Append(name).Append(": ").Append(value).Append(";\n");
        }

        sb.Append("}\n");
        AppStyleSheets.RegisterOrUpdate(sb.ToString(), DynamicTokensSourceName);
    }

    private ArcAppearance ResolveAppearance(string? theme) => NormalizeThemeMode(theme) switch
    {
        "light" => ArcAppearance.Light,
        "dark" => ArcAppearance.Dark,
        _ => (_appearancePreference?.PrefersDark ?? _systemAppearance?.PrefersDark ?? false)
            ? ArcAppearance.Dark
            : ArcAppearance.Light,
    };

    private void OnAppearancePreferenceChanged(bool prefersDark)
    {
        _ = prefersDark;
        if (_disposed || !string.Equals(ThemeMode, "system", StringComparison.Ordinal))
        {
            return;
        }

        ApplyCurrent();
    }

    private void OnSystemAppearanceChanged(bool prefersDark)
    {
        _ = prefersDark;
        if (_disposed || !string.Equals(ThemeMode, "system", StringComparison.Ordinal))
        {
            return;
        }

        if (_dispatchToUi is not null)
        {
            _dispatchToUi(() =>
            {
                if (!_disposed && string.Equals(ThemeMode, "system", StringComparison.Ordinal))
                {
                    ApplyCurrent();
                }
            });
        }
        else
        {
            ApplyCurrent();
        }
    }

    private ThemeFingerprint BuildFingerprint(AppearanceSettings appearance) =>
        new(
            ResolveAppearance(appearance.Theme),
            appearance.Accent,
            AwUiDensityMetrics.Normalize(appearance.Density),
            AppearanceSettings.NormalizeFontFamily(appearance.FontFamily),
            AppearanceSettings.NormalizeFontSize(appearance.FontSize),
            _pluginThemeVersion,
            _glassRuntime);

    private void SubscribeAppearanceSource(IAppearancePreference? appearancePreference)
    {
        _appearancePreference = appearancePreference;
        if (_appearancePreference is not null)
        {
            _appearancePreference.PrefersDarkChanged += OnAppearancePreferenceChanged;
        }
        else if (_systemAppearance is not null)
        {
            _systemAppearance.PrefersDarkChanged += OnSystemAppearanceChanged;
            _subscribedToSystemAppearance = true;
        }
    }

    private void UnsubscribeAppearanceSource()
    {
        _appearancePreference?.PrefersDarkChanged -= OnAppearancePreferenceChanged;
        _appearancePreference = null;

        if (_subscribedToSystemAppearance && _systemAppearance is not null)
        {
            _systemAppearance.PrefersDarkChanged -= OnSystemAppearanceChanged;
            _subscribedToSystemAppearance = false;
        }
    }

    private readonly record struct ThemeFingerprint(
        ArcAppearance ResolvedAppearance,
        string? Accent,
        string Density,
        string? FontFamily,
        double? FontSize,
        int PluginThemeVersion,
        AwWindowGlassRuntime GlassRuntime);
}
