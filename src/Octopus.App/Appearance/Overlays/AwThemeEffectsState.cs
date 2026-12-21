using AwA.Arc;
using AwAUI;
using Octopus.Core.Plugins;
using Octopus.Plugins.Themes;

namespace Octopus.App.Appearance.Overlays;

/// <summary>
/// Runtime theme-effect and plugin-overlay state read by the AwAUI overlay layers under
/// <c>Octopus.App.Appearance.Overlays</c>. Keeps overlay components decoupled from Avalonia's
/// static <c>PluginThemes</c> / <c>PluginOverlays</c> while supporting both global and per-surface snapshots.
/// </summary>
public sealed class AwThemeEffectsState
{
    public static AwThemeEffectsState Current { get; } = new();

    private ThemeEffects? _effects;
    private string? _accentHex;
    private IReadOnlyList<PluginOverlaySpec> _pluginOverlays = [];
    private AwWindowGlassRuntime _glassRuntime = AwWindowGlassRuntime.Default;

    public ThemeEffects? Effects => _effects;

    public GlassEffect? Glass => _effects?.Glass;

    public string? AccentHex => _accentHex;

    public IReadOnlyList<PluginOverlaySpec> PluginOverlays => _pluginOverlays;

    public AwWindowGlassRuntime GlassRuntime => _glassRuntime;

    public bool IsDark => ArcThemeManager.Current.Appearance == ArcAppearance.Dark;

    public bool IsWindowActive => _glassRuntime.WindowActive;

    public bool IsNativeGlassBackdropActive => _glassRuntime.NativeBackdropActive;

    public bool IsReduceTransparencyEnabled => _glassRuntime.ReduceTransparency;

    public bool IsReduceMotionEnabled =>
        _glassRuntime.ReduceMotion || ArcThemeManager.MotionLevel == ArcMotionLevel.Reduced;

    public event EventHandler? EffectsChanged;

    public event EventHandler? PluginOverlaysChanged;

    public void UpdateFromTheme(ComposedTheme? theme, AwWindowGlassRuntime? glassRuntime = null)
    {
        _effects = theme?.Effects;
        _accentHex = theme?.Accent;
        if (glassRuntime is { } runtime)
        {
            _glassRuntime = runtime;
        }

        EffectsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetEffects(ThemeEffects? effects, string? accentHex = null)
    {
        _effects = effects;
        _accentHex = accentHex;
        EffectsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetGlassRuntime(AwWindowGlassRuntime runtime)
    {
        if (_glassRuntime == runtime)
        {
            return;
        }

        _glassRuntime = runtime;
        EffectsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetPluginOverlays(IReadOnlyList<PluginOverlaySpec>? overlays)
    {
        _pluginOverlays = overlays is { Count: > 0 }
            ? overlays.Where(static o => o.Enabled).OrderBy(static o => o.ZIndex).ToArray()
            : [];
        PluginOverlaysChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Reset()
    {
        _effects = null;
        _accentHex = null;
        _pluginOverlays = [];
        _glassRuntime = AwWindowGlassRuntime.Default;
        EffectsChanged?.Invoke(this, EventArgs.Empty);
        PluginOverlaysChanged?.Invoke(this, EventArgs.Empty);
    }

    internal static bool TryParseColor(string? hex, float opacity, out Color color)
    {
        if (ThemeColor.TryParse(hex, out var parsed))
        {
            var alpha = Math.Clamp((parsed.A / 255f) * opacity, 0f, 1f);
            color = new Color(parsed.R / 255f, parsed.G / 255f, parsed.B / 255f, alpha);
            return alpha > 0.002f;
        }

        color = Color.Transparent;
        return false;
    }

    internal static Color FromRgba(byte r, byte g, byte b, byte a) =>
        Color.FromRgba(r, g, b, a);
}
