namespace Octopus.Core.Plugins;

/// <summary>The layout density a theme or the user picks (design/plugins/07-主题.md §3.6).</summary>
public enum ThemeDensity
{
    Compact,
    Standard,
    Comfortable,
}

/// <summary>
/// A color theme file after validation (design/plugins/07-主题.md §3), or one layer of a composition (runtime overrides
/// use the same shape). Every part is optional; colors are normalized to <c>#RRGGBB</c> or <c>#RRGGBBAA</c>.
/// </summary>
public sealed class ThemeDefinition
{
    public static readonly ThemeDefinition Empty = new();

    public string? Name { get; init; }
    public ThemeAppearance? Appearance { get; init; }
    /// <summary>Accent seed; Arc derives the accent family from it.</summary>
    public string? Accent { get; init; }
    /// <summary>Corner scale, 0 (square) to 1 (Arc's default).</summary>
    public double? Corners { get; init; }
    public ThemeDensity? Density { get; init; }
    /// <summary>Interface font size factor, 0.85–1.3. Never applies to the terminal.</summary>
    public double? FontScale { get; init; }
    /// <summary>Arc design tokens (<c>Background</c>, <c>Foreground</c>…) → color.</summary>
    public IReadOnlyDictionary<string, string> Colors { get; init; } = new Dictionary<string, string>();
    /// <summary>Fine-grained VS Code-style workbench region tokens (<c>sideBar.background</c>, <c>statusBar.background</c>…) → color.</summary>
    public IReadOnlyDictionary<string, string> Workbench { get; init; } = new Dictionary<string, string>();
    /// <summary>Arc control identity → color-typed control token → color.</summary>
    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Controls { get; init; } = new Dictionary<string, IReadOnlyDictionary<string, string>>();
    public TerminalColors? Terminal { get; init; }
    /// <summary>Syntax role (<c>comment</c>, <c>keyword</c>…) → color.</summary>
    public IReadOnlyDictionary<string, string> Syntax { get; init; } = new Dictionary<string, string>();
    /// <summary>Octopus's own semantic colors (<c>git.added</c>, <c>agent.waiting</c>…) → color.</summary>
    public IReadOnlyDictionary<string, string> App { get; init; } = new Dictionary<string, string>();
    /// <summary>Installed font family names; ignored when the system does not have them.</summary>
    public string? UiFont { get; init; }
    public string? MonoFont { get; init; }
    /// <summary>Optional declarative chrome geometry (floating glass islands, capsule tabs, composer radius).</summary>
    public ThemeChrome? Chrome { get; init; }
    /// <summary>Optional declarative visual effects (input glow, ambient grid, HUD corners, glass) rendered safely by the host.</summary>
    public ThemeEffects? Effects { get; init; }
}

/// <summary>Overall shell chrome layout style.</summary>
public enum ThemeChromeLayout
{
    Docked,
    FloatingIslands,
}

/// <summary>Tab strip visual style.</summary>
public enum ThemeTabStyle
{
    Default,
    Pill,
    Underline,
}

/// <summary>Input field visual style.</summary>
public enum ThemeInputStyle
{
    Default,
    Pill,
}

/// <summary>Status bar visual presentation.</summary>
public enum ThemeStatusBarStyle
{
    Docked,
    Floating,
}

/// <summary>Declarative chrome geometry customization enabling Apple macOS floating islands, capsule pills, etc.</summary>
public sealed record ThemeChrome(
    ThemeChromeLayout Layout = ThemeChromeLayout.Docked,
    double? IslandMargin = null,
    double? IslandRadius = null,
    ThemeTabStyle TabStyle = ThemeTabStyle.Default,
    double? ComposerRadius = null,
    double? RowRadius = null,
    ThemeInputStyle InputStyle = ThemeInputStyle.Default,
    ThemeStatusBarStyle StatusBarStyle = ThemeStatusBarStyle.Docked);

/// <summary>Terminal colors. <see cref="Ansi"/> has exactly 16 entries when present; entries 16–255 stay xterm's cube and grey ramp.</summary>
public sealed record TerminalColors(string? Foreground, string? Background, string? Cursor, string? Selection, IReadOnlyList<string>? Ansi);

/// <summary>Animation/render style for the composer input border glow.</summary>
public enum InputGlowStyle
{
    Orbit,
    Pulse,
    Static,
    Focus,
}

/// <summary>Declarative glowing border around prompt/composer inputs.</summary>
public sealed record InputGlowEffect(
    InputGlowStyle Style,
    IReadOnlyList<string> Colors,
    double Intensity,
    bool AccelerateOnAgentWorking);

/// <summary>Optional chrome accent glow toggles.</summary>
public sealed record ChromeGlowEffect(
    bool TabBeam,
    bool RailEnergyPillar,
    bool TitlebarLaserLine,
    bool SpecularCardTopEdge,
    bool StatusBeaconPulse);

/// <summary>Subtle background pattern rendered behind the workspace.</summary>
public sealed record AmbientGridEffect(string Pattern, double Opacity);

/// <summary>Window-level translucency backdrop mode requested by a glass theme.</summary>
public enum GlassBackdropKind
{
    None,
    Vibrancy,
    Acrylic,
    Mica,
    Simulated,
}

/// <summary>Preferred native vibrancy material flavour (used primarily on macOS AppKit).</summary>
public enum GlassMaterialKind
{
    Sidebar,
    UnderWindow,
    Hud,
    Liquid,
}

/// <summary>Fresnel specular rim highlight rendered around floating glass surfaces and composer cards.</summary>
public sealed record GlassSpecularRimEffect(
    bool Enabled = true,
    double Intensity = 0.72,
    bool PointerFollow = true);

/// <summary>Declarative Apple-style Vibrancy / Liquid Glass material settings rendered natively by the host.</summary>
public sealed record GlassEffect(
    GlassBackdropKind Backdrop = GlassBackdropKind.Vibrancy,
    GlassMaterialKind Material = GlassMaterialKind.Liquid,
    double TintOpacity = 0.56,
    double WorkspaceOpacity = 0.78,
    double TerminalOpacity = 0.88,
    GlassSpecularRimEffect? SpecularRim = null,
    double FrostNoiseOpacity = 0.028,
    bool FallbackMesh = true,
    bool AgentIridescentShimmer = true);

/// <summary>Optional declarative visual effects that themes may request; the host renders them natively and honours reduced motion.</summary>
public sealed record ThemeEffects(
    InputGlowEffect? InputGlow = null,
    ChromeGlowEffect? ChromeGlow = null,
    AmbientGridEffect? AmbientGrid = null,
    bool HudCorners = false,
    GlassEffect? Glass = null,
    MascotEffect? Mascot = null,
    ComposerSnowEffect? ComposerSnow = null);

/// <summary>A package-local Lottie animation. Lottie stays relative to the theme file; only the host resolves it.</summary>
public sealed record MascotEffect(
    string Lottie,
    double Size = 44,
    string? Tint = null,
    string Placement = "composer-top-right",
    double IdleSpeed = 0.6,
    double WorkingSpeed = 1.6,
    double Opacity = 1.0);

/// <summary>Declarative winter snowfall, top-edge snowdrift cap, and inner corner frost rendered over composer input cards.</summary>
public sealed record ComposerSnowEffect(
    bool Enabled = true,
    double Density = 0.65,
    double FallSpeed = 1.0,
    double DriftHeight = 6.5,
    double SkyHeight = 88.0,
    double FrostIntensity = 0.75,
    double Wind = 0.2,
    double Opacity = 1.0,
    string? SnowColor = null,
    string? FrostColor = null);
