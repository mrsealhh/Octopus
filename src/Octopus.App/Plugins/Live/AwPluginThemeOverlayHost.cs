using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using AwA.Arc;
using Octopus.App.Appearance;
using Octopus.App.Appearance.Overlays;
using Octopus.Core.Plugins;
using Octopus.Plugins.Catalog;
using Octopus.Plugins.Runtime;
using Octopus.Plugins.Themes;
using Octopus.Storage;

namespace Octopus.App.Plugins.Live;

/// <summary>
/// Bridges manifest-contributed and runtime-registered plugin themes/overrides (<c>theme.register</c>,
/// <c>theme.setOverrides</c>, <c>contributes.themes</c>) directly into <see cref="AwThemeService"/> and
/// <see cref="AwThemeEffectsState"/>, broadcasting <c>theme.changed</c> to running plugins on appearance changes.
/// </summary>
public sealed class AwPluginThemesHost : IDisposable
{
    private readonly IPluginCatalog _catalog;
    private readonly IPluginStateStore _state;
    private readonly ISettingsStore _settings;
    private readonly AwThemeService _themeService;
    private readonly AwThemeEffectsState _effectsState;
    private readonly Func<PluginManager?> _managerAccessor;
    private readonly ConcurrentDictionary<string, AwPluginThemeOption> _registered = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ThemeDefinition> _overrides = new(StringComparer.Ordinal);
    private readonly Lock _applyGate = new();
    private bool _lastDark;
    private bool _disposed;

    public AwPluginThemesHost(
        IPluginCatalog catalog,
        IPluginStateStore state,
        ISettingsStore settings,
        AwThemeService themeService,
        AwThemeEffectsState effectsState,
        Func<PluginManager?> managerAccessor)
    {
        _catalog = catalog;
        _state = state;
        _settings = settings;
        _themeService = themeService;
        _effectsState = effectsState;
        _managerAccessor = managerAccessor;
        _lastDark = _themeService.IsDark;

        _catalog.Changed += OnContributionsChanged;
        _state.Changed += OnContributionsChanged;
        _themeService.ThemeApplied += OnThemeApplied;
    }

    /// <summary>Blocking WCAG contrast or parse problem from the last theme composition, or null when clean.</summary>
    public string? Problem { get; private set; }

    public ComposedTheme? LightTheme { get; private set; }

    public ComposedTheme? DarkTheme { get; private set; }

    public ComposedTheme? ActiveTheme => _themeService.IsDark ? DarkTheme : LightTheme;

    public PluginThemeChoice Choice => _state.Current.Themes;

    public event EventHandler? Changed;

    public IReadOnlyList<AwPluginThemeOption> Available
    {
        get
        {
            var lang = AwPluginLiveHelpers.LanguageOf(_settings);
            var list = new List<AwPluginThemeOption>();
            foreach (var package in _catalog.Packages.Where(static p => p.Status == PluginStatus.Enabled && p.Manifest is not null))
            {
                foreach (var theme in package.Manifest!.Contributes.Themes)
                {
                    var path = Path.Combine(package.Directory, theme.Path);
                    list.Add(new AwPluginThemeOption(
                        Key: $"{package.Id}/{theme.Id}",
                        PluginId: package.Id,
                        Label: theme.Localized.Pick(lang, "label") ?? theme.Label,
                        Appearance: theme.Appearance,
                        Load: () => ThemeReader.ReadFile(path).Theme));
                }
            }

            list.AddRange(_registered.Values);
            return list;
        }
    }

    public void Choose(ThemeAppearance appearance, string? key)
    {
        _state.Update(d =>
        {
            if (appearance == ThemeAppearance.Light)
            {
                d.Themes.Light = key;
            }
            else
            {
                d.Themes.Dark = key;
            }
        });
        Apply();
    }

    public void Register(string pluginId, string id, JsonNode? definition, string? label)
    {
        if (ParseDefinition(definition) is not { } theme)
        {
            return;
        }

        var key = $"{pluginId}/{id}";
        _registered[key] = new AwPluginThemeOption(
            key,
            pluginId,
            label ?? theme.Name ?? id,
            theme.Appearance ?? ThemeAppearance.Dark,
            () => theme);
        Apply();
    }

    public void Unregister(string pluginId, string id)
    {
        if (_registered.TryRemove($"{pluginId}/{id}", out _))
        {
            Apply();
        }
    }

    public void SetOverride(string pluginId, string key, JsonNode? definition)
    {
        if (ParseDefinition(definition) is not { } theme)
        {
            return;
        }

        _overrides[$"{pluginId}#{key}"] = theme;
        Apply();
    }

    public void RemoveOverride(string pluginId, string key)
    {
        if (_overrides.TryRemove($"{pluginId}#{key}", out _))
        {
            Apply();
        }
    }

    /// <summary>Removes all runtime themes and overrides contributed by <paramref name="pluginId"/> and reapplies.</summary>
    public void Forget(string pluginId)
    {
        var changed = false;
        foreach (var key in _registered.Keys.Where(k => k.StartsWith(pluginId + "/", StringComparison.Ordinal)).ToList())
        {
            changed |= _registered.TryRemove(key, out _);
        }

        foreach (var key in _overrides.Keys.Where(k => k.StartsWith(pluginId + "#", StringComparison.Ordinal)).ToList())
        {
            changed |= _overrides.TryRemove(key, out _);
        }

        if (changed)
        {
            Apply();
        }
    }

    /// <summary>Composes active light/dark plugin themes and pushes them into <see cref="AwThemeService"/> and <see cref="AwThemeEffectsState"/>.</summary>
    public void Apply()
    {
        if (_disposed)
        {
            return;
        }

        lock (_applyGate)
        {
            if (_disposed)
            {
                return;
            }

            var available = Available;
            ThemeDefinition? Load(string? key) =>
                key is null ? null : available.FirstOrDefault(o => string.Equals(o.Key, key, StringComparison.Ordinal))?.Load();

            var overrides = _overrides.Values.ToArray();
            var lightDef = Load(Choice.Light);
            var darkDef = Load(Choice.Dark);

            var hasLight = lightDef is not null || overrides.Length > 0;
            var hasDark = darkDef is not null || overrides.Length > 0;

            var light = hasLight
                ? ThemeComposer.Compose(ThemeAppearance.Light, lightDef, UserAppearance.FollowTheme, overrides)
                : null;
            var dark = hasDark
                ? ThemeComposer.Compose(ThemeAppearance.Dark, darkDef, UserAppearance.FollowTheme, overrides)
                : null;

            var refused = new[] { light, dark }.Where(static c => c is not null && !c.IsAcceptable).ToList();
            if (refused.Count > 0)
            {
                Problem = string.Join("; ", refused.SelectMany(static c => c!.Problems.Where(static p => p.Blocking))
                    .Select(static p => $"{p.Foreground} on {p.Background} is {p.Ratio}:1 (minimum {p.Required}:1)"));
                Changed?.Invoke(this, EventArgs.Empty);
                return;
            }

            Problem = null;
            LightTheme = light;
            DarkTheme = dark;
            _themeService.SetPluginComposedThemes(light, dark);
            _effectsState.UpdateFromTheme(ActiveTheme, _themeService.WindowGlassRuntime);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public JsonObject CurrentThemeJson() => new()
    {
        ["appearance"] = _themeService.IsDark ? "dark" : "light",
    };

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _catalog.Changed -= OnContributionsChanged;
        _state.Changed -= OnContributionsChanged;
        _themeService.ThemeApplied -= OnThemeApplied;
        _registered.Clear();
        _overrides.Clear();
        _themeService.SetPluginComposedThemes(null, null);
        _effectsState.UpdateFromTheme(null, _themeService.WindowGlassRuntime);
    }

    private void OnContributionsChanged(object? sender, EventArgs e) => Apply();

    private void OnThemeApplied(object? sender, ArcThemeState state)
    {
        if (_disposed)
        {
            return;
        }

        var isDark = state.Appearance == ArcAppearance.Dark;
        _effectsState.UpdateFromTheme(ActiveTheme, _themeService.WindowGlassRuntime);
        if (isDark != _lastDark)
        {
            _lastDark = isDark;
            _managerAccessor()?.Broadcast("theme.changed", new JsonObject { ["appearance"] = isDark ? "dark" : "light" });
        }
    }

    private static ThemeDefinition? ParseDefinition(JsonNode? definition) =>
        definition is null ? null : ThemeReader.Parse(definition.ToJsonString()).Theme;
}

/// <summary>
/// Bridges plugin visual overlay registrations (<c>overlays.register</c> / <c>overlays.set</c> / <c>overlays.remove</c>)
/// directly into <see cref="AwThemeEffectsState.SetPluginOverlays"/> so <see cref="AwPluginOverlayLayer"/> renders them live.
/// </summary>
public sealed class AwPluginOverlaysHost : IDisposable
{
    public const int MaxOverlaysPerPlugin = 4;
    public const int MaxLayersPerOverlay = 6;
    public const int MaxParticlesPerLayer = 96;
    public const int MaxCanvasOpsPerLayer = 256;
    public const int MaxSvgPathLength = 4096;

    private readonly AwThemeEffectsState _effectsState;
    private readonly ConcurrentDictionary<(string PluginId, string OverlayId), PluginOverlaySpec> _overlays = new();
    private volatile IReadOnlyList<PluginOverlaySpec> _snapshot = [];
    private bool _disposed;

    public AwPluginOverlaysHost(AwThemeEffectsState effectsState)
    {
        _effectsState = effectsState ?? throw new ArgumentNullException(nameof(effectsState));
    }

    public IReadOnlyList<PluginOverlaySpec> Snapshot => _snapshot;

    public event EventHandler? Changed;

    public bool Set(string pluginId, string overlayId, JsonNode? definition)
    {
        if (_disposed || string.IsNullOrWhiteSpace(pluginId) || string.IsNullOrWhiteSpace(overlayId))
        {
            return false;
        }

        if (ParseSpec(pluginId, overlayId, definition) is not { } spec)
        {
            return false;
        }

        var key = (pluginId, overlayId);
        if (!_overlays.ContainsKey(key))
        {
            var existingForPlugin = _overlays.Keys.Count(k => string.Equals(k.PluginId, pluginId, StringComparison.Ordinal));
            if (existingForPlugin >= MaxOverlaysPerPlugin)
            {
                return false;
            }
        }

        _overlays[key] = spec;
        RebuildSnapshot();
        return true;
    }

    public bool Remove(string pluginId, string overlayId)
    {
        if (!_overlays.TryRemove((pluginId, overlayId), out _))
        {
            return false;
        }

        RebuildSnapshot();
        return true;
    }

    public void RemoveAll(string pluginId)
    {
        var removed = false;
        foreach (var key in _overlays.Keys.Where(k => string.Equals(k.PluginId, pluginId, StringComparison.Ordinal)).ToList())
        {
            removed |= _overlays.TryRemove(key, out _);
        }

        if (removed)
        {
            RebuildSnapshot();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _overlays.Clear();
        _snapshot = [];
        _effectsState.SetPluginOverlays([]);
    }

    private void RebuildSnapshot()
    {
        _snapshot = _overlays.Values
            .Where(static o => o.Enabled && o.Opacity > 0.005f && o.Layers.Count > 0)
            .OrderBy(static o => o.ZIndex)
            .ThenBy(static o => o.PluginId, StringComparer.Ordinal)
            .ThenBy(static o => o.OverlayId, StringComparer.Ordinal)
            .ToArray();

        _effectsState.SetPluginOverlays(_snapshot);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Zero-reflection parser converting plugin JSON overlay specs into validated <see cref="PluginOverlaySpec"/> records.</summary>
    public static PluginOverlaySpec? ParseSpec(string pluginId, string overlayId, JsonNode? raw)
    {
        if (raw is not JsonObject obj)
        {
            return null;
        }

        var anchor = AwPluginLiveHelpers.Str(obj, "anchor") switch
        {
            null or "composer.above" => OverlayAnchor.ComposerAbove,
            "composer.inside" => OverlayAnchor.ComposerInside,
            "composer.border" => OverlayAnchor.ComposerBorder,
            "workspace.background" => OverlayAnchor.WorkspaceBackground,
            _ => OverlayAnchor.ComposerAbove,
        };

        var enabled = AwPluginLiveHelpers.Bool(obj, "enabled") ?? true;
        var opacity = ClampF(AwPluginLiveHelpers.Num(obj, "opacity"), 0f, 1f, 1f);
        var zIndex = Math.Clamp((int)(AwPluginLiveHelpers.Num(obj, "zIndex") ?? 0), -50, 50);

        List<OverlayLayerSpec> layers = [with(capacity: MaxLayersPerOverlay)];
        if (obj["layers"] is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (layers.Count >= MaxLayersPerOverlay)
                {
                    break;
                }

                if (item is JsonObject layerObj && ParseLayer(layerObj) is { } layer)
                {
                    layers.Add(layer);
                }
            }
        }
        else if (AwPluginLiveHelpers.Str(obj, "kind") is not null && ParseLayer(obj) is { } single)
        {
            layers.Add(single);
        }

        return layers.Count > 0
            ? new PluginOverlaySpec(pluginId, overlayId, anchor, layers, opacity, zIndex, enabled)
            : null;
    }

    private static OverlayLayerSpec? ParseLayer(JsonObject obj) => AwPluginLiveHelpers.Str(obj, "kind") switch
    {
        "particles" => ParseParticles(obj),
        "gradientBorder" => ParseGradientBorder(obj),
        "canvas" => ParseCanvas(obj),
        _ => null,
    };

    private static ParticleLayerSpec ParseParticles(JsonObject obj)
    {
        var shape = AwPluginLiveHelpers.Str(obj, "shape") switch
        {
            "snowflake" => OverlayParticleShape.Snowflake,
            "petal" => OverlayParticleShape.Petal,
            "rain" => OverlayParticleShape.Rain,
            "spark" => OverlayParticleShape.Spark,
            "star" => OverlayParticleShape.Star,
            _ => OverlayParticleShape.Circle,
        };
        var count = Math.Clamp((int)(AwPluginLiveHelpers.Num(obj, "count") ?? 32), 1, MaxParticlesPerLayer);
        var colors = ParseColors(obj["colors"] as JsonArray, max: 6);
        var minSize = ClampF(AwPluginLiveHelpers.Num(obj, "minSize"), 0.4f, 10f, 1.0f);
        var maxSize = Math.Max(minSize, ClampF(AwPluginLiveHelpers.Num(obj, "maxSize"), 0.5f, 14f, 3.2f));
        var speed = ClampF(AwPluginLiveHelpers.Num(obj, "speed"), 0f, 4f, 1.0f);
        var wind = ClampF(AwPluginLiveHelpers.Num(obj, "wind"), -2f, 2f, 0.15f);
        var sway = ClampF(AwPluginLiveHelpers.Num(obj, "sway"), 0f, 3f, 1.0f);
        var bandHeight = ClampF(AwPluginLiveHelpers.Num(obj, "bandHeight"), 24f, 180f, 88f);
        var opacity = ClampF(AwPluginLiveHelpers.Num(obj, "opacity"), 0f, 1f, 0.9f);
        var accel = AwPluginLiveHelpers.Bool(obj, "accelerateOnAgentWorking") ?? false;
        return new ParticleLayerSpec(shape, count, colors.Count > 0 ? colors : null, minSize, maxSize, speed, wind, sway, bandHeight, opacity, accel);
    }

    private static GradientBorderLayerSpec ParseGradientBorder(JsonObject obj)
    {
        var colors = ParseColors(obj["colors"] as JsonArray, max: 6);
        if (colors.Count == 0)
        {
            colors = ["#38BDF8", "#818CF8"];
        }

        return new GradientBorderLayerSpec(
            colors,
            Thickness: ClampF(AwPluginLiveHelpers.Num(obj, "thickness"), 0.5f, 4f, 1.5f),
            Glow: ClampF(AwPluginLiveHelpers.Num(obj, "glow"), 0f, 1.2f, 0.65f),
            Animated: AwPluginLiveHelpers.Bool(obj, "animated") ?? true,
            Speed: ClampF(AwPluginLiveHelpers.Num(obj, "speed"), 0f, 4f, 1.0f),
            Opacity: ClampF(AwPluginLiveHelpers.Num(obj, "opacity"), 0f, 1f, 0.9f));
    }

    private static CanvasLayerSpec? ParseCanvas(JsonObject obj)
    {
        if (obj["ops"] is not JsonArray rawOps || rawOps.Count == 0)
        {
            return null;
        }

        var coords = string.Equals(AwPluginLiveHelpers.Str(obj, "coords"), "relative", StringComparison.OrdinalIgnoreCase)
            ? OverlayCoordinateSpace.Relative
            : OverlayCoordinateSpace.Pixels;
        var opacity = ClampF(AwPluginLiveHelpers.Num(obj, "opacity"), 0f, 1f, 1f);
        List<CanvasDrawOp> ops = [with(capacity: Math.Min(rawOps.Count, MaxCanvasOpsPerLayer))];
        foreach (var item in rawOps)
        {
            if (ops.Count >= MaxCanvasOpsPerLayer)
            {
                break;
            }

            if (item is JsonObject opObj && ParseDrawOp(opObj) is { } op)
            {
                ops.Add(op);
            }
        }

        return ops.Count > 0 ? new CanvasLayerSpec(coords, ops, opacity) : null;
    }

    private static CanvasDrawOp? ParseDrawOp(JsonObject o) => AwPluginLiveHelpers.Str(o, "op") switch
    {
        "circle" => new CanvasCircleOp(
            ClampF(AwPluginLiveHelpers.Num(o, "x"), -2000f, 4000f, 0f),
            ClampF(AwPluginLiveHelpers.Num(o, "y"), -2000f, 4000f, 0f),
            ClampF(AwPluginLiveHelpers.Num(o, "radius"), 0.25f, 1000f, 4f),
            ColorHex(o, "fill"),
            ColorHex(o, "stroke"),
            ClampF(AwPluginLiveHelpers.Num(o, "strokeWidth"), 0.2f, 24f, 1f),
            ClampF(AwPluginLiveHelpers.Num(o, "opacity"), 0f, 1f, 1f)),
        "rect" => new CanvasRectOp(
            ClampF(AwPluginLiveHelpers.Num(o, "x"), -2000f, 4000f, 0f),
            ClampF(AwPluginLiveHelpers.Num(o, "y"), -2000f, 4000f, 0f),
            ClampF(AwPluginLiveHelpers.Num(o, "width"), 0f, 4000f, 0f),
            ClampF(AwPluginLiveHelpers.Num(o, "height"), 0f, 4000f, 0f),
            ClampF(AwPluginLiveHelpers.Num(o, "radius"), 0f, 200f, 0f),
            ColorHex(o, "fill"),
            ColorHex(o, "stroke"),
            ClampF(AwPluginLiveHelpers.Num(o, "strokeWidth"), 0.2f, 24f, 1f),
            ClampF(AwPluginLiveHelpers.Num(o, "opacity"), 0f, 1f, 1f)),
        "line" when ColorHex(o, "color") is { } color => new CanvasLineOp(
            ClampF(AwPluginLiveHelpers.Num(o, "x1"), -2000f, 4000f, 0f),
            ClampF(AwPluginLiveHelpers.Num(o, "y1"), -2000f, 4000f, 0f),
            ClampF(AwPluginLiveHelpers.Num(o, "x2"), -2000f, 4000f, 0f),
            ClampF(AwPluginLiveHelpers.Num(o, "y2"), -2000f, 4000f, 0f),
            color,
            ClampF(AwPluginLiveHelpers.Num(o, "strokeWidth"), 0.2f, 24f, 1f),
            ClampF(AwPluginLiveHelpers.Num(o, "opacity"), 0f, 1f, 1f)),
        "path" when AwPluginLiveHelpers.Str(o, "d") is { Length: > 0 and <= MaxSvgPathLength } svg => new CanvasPathOp(
            svg,
            ColorHex(o, "fill"),
            ColorHex(o, "stroke"),
            ClampF(AwPluginLiveHelpers.Num(o, "strokeWidth"), 0.2f, 24f, 1f),
            ClampF(AwPluginLiveHelpers.Num(o, "opacity"), 0f, 1f, 1f)),
        "linearGradientRect" => ParseLinearGradientRect(o),
        "radialGlow" when ColorHex(o, "color") is { } glowColor => new CanvasRadialGlowOp(
            ClampF(AwPluginLiveHelpers.Num(o, "x"), -2000f, 4000f, 0f),
            ClampF(AwPluginLiveHelpers.Num(o, "y"), -2000f, 4000f, 0f),
            ClampF(AwPluginLiveHelpers.Num(o, "radius"), 2f, 1200f, 80f),
            glowColor,
            ClampF(AwPluginLiveHelpers.Num(o, "opacity"), 0f, 1f, 0.35f)),
        _ => null,
    };

    private static CanvasLinearGradientRectOp? ParseLinearGradientRect(JsonObject o)
    {
        if (o["stops"] is not JsonArray rawStops || rawStops.Count < 2)
        {
            return null;
        }

        List<OverlayGradientStop> stops = [with(capacity: Math.Min(rawStops.Count, 8))];
        foreach (var item in rawStops)
        {
            if (stops.Count >= 8)
            {
                break;
            }

            if (item is JsonObject s && ColorHex(s, "color") is { } col)
            {
                stops.Add(new OverlayGradientStop(col, ClampF(AwPluginLiveHelpers.Num(s, "offset"), 0f, 1f, stops.Count == 0 ? 0f : 1f)));
            }
        }

        if (stops.Count < 2)
        {
            return null;
        }

        return new CanvasLinearGradientRectOp(
            ClampF(AwPluginLiveHelpers.Num(o, "x"), -2000f, 4000f, 0f),
            ClampF(AwPluginLiveHelpers.Num(o, "y"), -2000f, 4000f, 0f),
            ClampF(AwPluginLiveHelpers.Num(o, "width"), 0f, 4000f, 0f),
            ClampF(AwPluginLiveHelpers.Num(o, "height"), 0f, 4000f, 0f),
            ClampF(AwPluginLiveHelpers.Num(o, "radius"), 0f, 200f, 0f),
            ClampF(AwPluginLiveHelpers.Num(o, "x0"), -2000f, 4000f, 0f),
            ClampF(AwPluginLiveHelpers.Num(o, "y0"), -2000f, 4000f, 0f),
            ClampF(AwPluginLiveHelpers.Num(o, "x1"), -2000f, 4000f, 1f),
            ClampF(AwPluginLiveHelpers.Num(o, "y1"), -2000f, 4000f, 1f),
            stops,
            ClampF(AwPluginLiveHelpers.Num(o, "opacity"), 0f, 1f, 1f));
    }

    private static List<string> ParseColors(JsonArray? arr, int max)
    {
        List<string> list = [with(capacity: Math.Min(arr?.Count ?? 0, max))];
        if (arr is null)
        {
            return list;
        }

        foreach (var item in arr)
        {
            if (list.Count >= max)
            {
                break;
            }

            if (item is JsonValue v && v.TryGetValue<string>(out var raw) && ThemeColor.TryParse(raw, out var parsed))
            {
                list.Add(parsed.ToString());
            }
        }

        return list;
    }

    private static string? ColorHex(JsonObject o, string key) =>
        AwPluginLiveHelpers.Str(o, key) is { } raw && ThemeColor.TryParse(raw, out var parsed) ? parsed.ToString() : null;

    private static float ClampF(double? v, float min, float max, float fallback) =>
        v is { } d ? (float)Math.Clamp(d, min, max) : fallback;
}
