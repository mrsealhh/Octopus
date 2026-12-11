using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Avalonia.Threading;
using Octopus.Core.Plugins;
using Octopus.Plugins.Themes;

namespace Octopus.App.Plugins;

/// <summary>
/// Manages declarative visual overlays registered at runtime by plugins (<c>overlays.register</c>).
/// Enforces per-plugin caps, clamps all geometry/animation parameters, and notifies attached
/// <see cref="Appearance.PluginOverlayLayer"/> controls on the UI thread.
/// </summary>
public sealed class PluginOverlays
{
    public const int MaxOverlaysPerPlugin = 4;
    public const int MaxLayersPerOverlay = 6;
    public const int MaxParticlesPerLayer = 96;
    public const int MaxCanvasOpsPerLayer = 256;
    public const int MaxSvgPathLength = 4096;
    public const double FrameBudgetMs = 8.0;
    public const int AutoPauseConsecutiveOverruns = 12;

    private static volatile PluginOverlays? s_current;
    private static event EventHandler? StaticChanged;

    private readonly ConcurrentDictionary<(string PluginId, string OverlayId), PluginOverlaySpec> _overlays = new();
    private readonly ConcurrentDictionary<string, byte> _pausedPlugins = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _autoPausedPlugins = new(StringComparer.Ordinal);
    private volatile IReadOnlyList<PluginOverlaySpec> _snapshot = [];
    private int _notifyQueued;
    private double _lastFrameMs;
    private double _peakFrameMs;
    private long _totalFrames;
    private long _budgetOverruns;
    private int _consecutiveOverruns;

    public PluginOverlays()
    {
        s_current = this;
    }

    public static PluginOverlays? Current => s_current;

    public static IReadOnlyList<PluginOverlaySpec> Active => s_current?._snapshot ?? [];

    public double LastFrameMs => Volatile.Read(ref _lastFrameMs);
    public double PeakFrameMs => Volatile.Read(ref _peakFrameMs);
    public long TotalFrames => Interlocked.Read(ref _totalFrames);
    public long BudgetOverruns => Interlocked.Read(ref _budgetOverruns);
    public bool HasAutoPausedPlugins => !_autoPausedPlugins.IsEmpty;

    public int CountForPlugin(string pluginId) =>
        _overlays.Keys.Count(k => string.Equals(k.PluginId, pluginId, StringComparison.Ordinal));

    public bool IsPluginPaused(string pluginId) => _pausedPlugins.ContainsKey(pluginId);

    public bool IsPluginAutoPaused(string pluginId) => _autoPausedPlugins.ContainsKey(pluginId);

    public void SetPluginPaused(string pluginId, bool paused)
    {
        if (string.IsNullOrWhiteSpace(pluginId)) return;
        var changed = paused
            ? _pausedPlugins.TryAdd(pluginId, 0)
            : _pausedPlugins.TryRemove(pluginId, out _);
        if (!paused) _autoPausedPlugins.TryRemove(pluginId, out _);
        if (changed) RebuildSnapshot();
    }

    public void RecordFrameTiming(double elapsedMs, IReadOnlyList<PluginOverlaySpec> renderedOverlays)
    {
        Volatile.Write(ref _lastFrameMs, elapsedMs);
        Interlocked.Increment(ref _totalFrames);
        if (elapsedMs > Volatile.Read(ref _peakFrameMs))
        {
            Volatile.Write(ref _peakFrameMs, elapsedMs);
        }
        if (elapsedMs <= FrameBudgetMs)
        {
            Volatile.Write(ref _consecutiveOverruns, 0);
            return;
        }

        Interlocked.Increment(ref _budgetOverruns);
        var streak = Interlocked.Increment(ref _consecutiveOverruns);
        if (streak < AutoPauseConsecutiveOverruns) return;

        Volatile.Write(ref _consecutiveOverruns, 0);
        var pausedAny = false;
        foreach (var spec in renderedOverlays)
        {
            if (_pausedPlugins.TryAdd(spec.PluginId, 0))
            {
                _autoPausedPlugins[spec.PluginId] = 0;
                pausedAny = true;
            }
        }
        if (pausedAny) RebuildSnapshot();
    }

    public void ResetTelemetry()
    {
        Volatile.Write(ref _lastFrameMs, 0);
        Volatile.Write(ref _peakFrameMs, 0);
        Interlocked.Exchange(ref _budgetOverruns, 0);
        Volatile.Write(ref _consecutiveOverruns, 0);
    }

    public static event EventHandler? ActiveChanged
    {
        add => StaticChanged += value;
        remove => StaticChanged -= value;
    }

    public IReadOnlyList<PluginOverlaySpec> Snapshot => _snapshot;

    public bool Set(string pluginId, string overlayId, JsonNode? definition)
    {
        if (string.IsNullOrWhiteSpace(pluginId) || string.IsNullOrWhiteSpace(overlayId)) return false;
        if (ParseSpec(pluginId, overlayId, definition) is not { } spec) return false;

        var key = (pluginId, overlayId);
        if (!_overlays.ContainsKey(key))
        {
            var existingForPlugin = _overlays.Keys.Count(k => string.Equals(k.PluginId, pluginId, StringComparison.Ordinal));
            if (existingForPlugin >= MaxOverlaysPerPlugin) return false;
        }

        _overlays[key] = spec;
        RebuildSnapshot();
        return true;
    }

    public bool Remove(string pluginId, string overlayId)
    {
        if (!_overlays.TryRemove((pluginId, overlayId), out _)) return false;
        RebuildSnapshot();
        return true;
    }

    public void RemoveAll(string pluginId)
    {
        _pausedPlugins.TryRemove(pluginId, out _);
        _autoPausedPlugins.TryRemove(pluginId, out _);
        var removed = false;
        foreach (var key in _overlays.Keys.Where(k => string.Equals(k.PluginId, pluginId, StringComparison.Ordinal)).ToList())
        {
            removed |= _overlays.TryRemove(key, out _);
        }
        if (removed) RebuildSnapshot();
    }

    private void RebuildSnapshot()
    {
        _snapshot = _overlays.Values
            .Where(o => o.Enabled && o.Opacity > 0.005f && o.Layers.Count > 0 && !_pausedPlugins.ContainsKey(o.PluginId))
            .OrderBy(o => o.ZIndex)
            .ThenBy(o => o.PluginId, StringComparer.Ordinal)
            .ThenBy(o => o.OverlayId, StringComparer.Ordinal)
            .ToList();

        if (Interlocked.Exchange(ref _notifyQueued, 1) != 0) return;
        if (Dispatcher.UIThread.CheckAccess())
        {
            Interlocked.Exchange(ref _notifyQueued, 0);
            StaticChanged?.Invoke(this, EventArgs.Empty);
            return;
        }
        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _notifyQueued, 0);
            StaticChanged?.Invoke(this, EventArgs.Empty);
        }, DispatcherPriority.Render);
    }

    /// <summary>Parses a plugin JSON overlay specification into a validated, clamped <see cref="PluginOverlaySpec"/>.</summary>
    public static PluginOverlaySpec? ParseSpec(string pluginId, string overlayId, JsonNode? raw)
    {
        if (raw is not JsonObject obj) return null;

        var anchor = Str(obj, "anchor") switch
        {
            null or "composer.above" => OverlayAnchor.ComposerAbove,
            "composer.inside" => OverlayAnchor.ComposerInside,
            "composer.border" => OverlayAnchor.ComposerBorder,
            "workspace.background" => OverlayAnchor.WorkspaceBackground,
            _ => OverlayAnchor.ComposerAbove,
        };

        var enabled = Bool(obj, "enabled") ?? true;
        var opacity = ClampF(Num(obj, "opacity"), 0f, 1f, 1f);
        var zIndex = Math.Clamp((int)(Num(obj, "zIndex") ?? 0), -50, 50);

        List<OverlayLayerSpec> layers = [with(capacity: MaxLayersPerOverlay)];
        if (obj["layers"] is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (layers.Count >= MaxLayersPerOverlay) break;
                if (item is JsonObject layerObj && ParseLayer(layerObj) is { } layer)
                {
                    layers.Add(layer);
                }
            }
        }
        else if (Str(obj, "kind") is not null && ParseLayer(obj) is { } single)
        {
            layers.Add(single);
        }

        if (layers.Count == 0) return null;
        return new PluginOverlaySpec(pluginId, overlayId, anchor, layers, opacity, zIndex, enabled);
    }

    private static OverlayLayerSpec? ParseLayer(JsonObject obj) => Str(obj, "kind") switch
    {
        "particles" => ParseParticles(obj),
        "gradientBorder" => ParseGradientBorder(obj),
        "canvas" => ParseCanvas(obj),
        _ => null,
    };

    private static ParticleLayerSpec ParseParticles(JsonObject obj)
    {
        var shape = Str(obj, "shape") switch
        {
            "snowflake" => OverlayParticleShape.Snowflake,
            "petal" => OverlayParticleShape.Petal,
            "rain" => OverlayParticleShape.Rain,
            "spark" => OverlayParticleShape.Spark,
            "star" => OverlayParticleShape.Star,
            _ => OverlayParticleShape.Circle,
        };
        var count = Math.Clamp((int)(Num(obj, "count") ?? 32), 1, MaxParticlesPerLayer);
        var colors = ParseColors(obj["colors"] as JsonArray, max: 6);
        var minSize = ClampF(Num(obj, "minSize"), 0.4f, 10f, 1.0f);
        var maxSize = Math.Max(minSize, ClampF(Num(obj, "maxSize"), 0.5f, 14f, 3.2f));
        var speed = ClampF(Num(obj, "speed"), 0f, 4f, 1.0f);
        var wind = ClampF(Num(obj, "wind"), -2f, 2f, 0.15f);
        var sway = ClampF(Num(obj, "sway"), 0f, 3f, 1.0f);
        var bandHeight = ClampF(Num(obj, "bandHeight"), 24f, 180f, 88f);
        var opacity = ClampF(Num(obj, "opacity"), 0f, 1f, 0.9f);
        var accel = Bool(obj, "accelerateOnAgentWorking") ?? false;
        return new ParticleLayerSpec(shape, count, colors.Count > 0 ? colors : null, minSize, maxSize, speed, wind, sway, bandHeight, opacity, accel);
    }

    private static GradientBorderLayerSpec? ParseGradientBorder(JsonObject obj)
    {
        var colors = ParseColors(obj["colors"] as JsonArray, max: 6);
        if (colors.Count == 0) colors = ["#38BDF8", "#818CF8"];
        return new GradientBorderLayerSpec(
            colors,
            Thickness: ClampF(Num(obj, "thickness"), 0.5f, 4f, 1.5f),
            Glow: ClampF(Num(obj, "glow"), 0f, 1.2f, 0.65f),
            Animated: Bool(obj, "animated") ?? true,
            Speed: ClampF(Num(obj, "speed"), 0f, 4f, 1.0f),
            Opacity: ClampF(Num(obj, "opacity"), 0f, 1f, 0.9f));
    }

    private static CanvasLayerSpec? ParseCanvas(JsonObject obj)
    {
        if (obj["ops"] is not JsonArray rawOps || rawOps.Count == 0) return null;
        var coords = string.Equals(Str(obj, "coords"), "relative", StringComparison.OrdinalIgnoreCase)
            ? OverlayCoordinateSpace.Relative
            : OverlayCoordinateSpace.Pixels;
        var opacity = ClampF(Num(obj, "opacity"), 0f, 1f, 1f);
        List<CanvasDrawOp> ops = [with(capacity: Math.Min(rawOps.Count, MaxCanvasOpsPerLayer))];
        foreach (var item in rawOps)
        {
            if (ops.Count >= MaxCanvasOpsPerLayer) break;
            if (item is JsonObject opObj && ParseDrawOp(opObj) is { } op) ops.Add(op);
        }
        return ops.Count > 0 ? new CanvasLayerSpec(coords, ops, opacity) : null;
    }

    private static CanvasDrawOp? ParseDrawOp(JsonObject o) => Str(o, "op") switch
    {
        "circle" => new CanvasCircleOp(
            ClampF(Num(o, "x"), -2000f, 4000f, 0f),
            ClampF(Num(o, "y"), -2000f, 4000f, 0f),
            ClampF(Num(o, "radius"), 0.25f, 1000f, 4f),
            ColorHex(o, "fill"),
            ColorHex(o, "stroke"),
            ClampF(Num(o, "strokeWidth"), 0.2f, 24f, 1f),
            ClampF(Num(o, "opacity"), 0f, 1f, 1f)),
        "rect" => new CanvasRectOp(
            ClampF(Num(o, "x"), -2000f, 4000f, 0f),
            ClampF(Num(o, "y"), -2000f, 4000f, 0f),
            ClampF(Num(o, "width"), 0f, 4000f, 0f),
            ClampF(Num(o, "height"), 0f, 4000f, 0f),
            ClampF(Num(o, "radius"), 0f, 200f, 0f),
            ColorHex(o, "fill"),
            ColorHex(o, "stroke"),
            ClampF(Num(o, "strokeWidth"), 0.2f, 24f, 1f),
            ClampF(Num(o, "opacity"), 0f, 1f, 1f)),
        "line" when ColorHex(o, "color") is { } color => new CanvasLineOp(
            ClampF(Num(o, "x1"), -2000f, 4000f, 0f),
            ClampF(Num(o, "y1"), -2000f, 4000f, 0f),
            ClampF(Num(o, "x2"), -2000f, 4000f, 0f),
            ClampF(Num(o, "y2"), -2000f, 4000f, 0f),
            color,
            ClampF(Num(o, "strokeWidth"), 0.2f, 24f, 1f),
            ClampF(Num(o, "opacity"), 0f, 1f, 1f)),
        "path" when Str(o, "d") is { Length: > 0 and <= MaxSvgPathLength } svg => new CanvasPathOp(
            svg,
            ColorHex(o, "fill"),
            ColorHex(o, "stroke"),
            ClampF(Num(o, "strokeWidth"), 0.2f, 24f, 1f),
            ClampF(Num(o, "opacity"), 0f, 1f, 1f)),
        "linearGradientRect" => ParseLinearGradientRect(o),
        "radialGlow" when ColorHex(o, "color") is { } glowColor => new CanvasRadialGlowOp(
            ClampF(Num(o, "x"), -2000f, 4000f, 0f),
            ClampF(Num(o, "y"), -2000f, 4000f, 0f),
            ClampF(Num(o, "radius"), 2f, 1200f, 80f),
            glowColor,
            ClampF(Num(o, "opacity"), 0f, 1f, 0.35f)),
        _ => null,
    };

    private static CanvasLinearGradientRectOp? ParseLinearGradientRect(JsonObject o)
    {
        if (o["stops"] is not JsonArray rawStops || rawStops.Count < 2) return null;
        List<OverlayGradientStop> stops = [with(capacity: Math.Min(rawStops.Count, 8))];
        foreach (var item in rawStops)
        {
            if (stops.Count >= 8) break;
            if (item is JsonObject s && ColorHex(s, "color") is { } col)
            {
                stops.Add(new OverlayGradientStop(col, ClampF(Num(s, "offset"), 0f, 1f, stops.Count == 0 ? 0f : 1f)));
            }
        }
        if (stops.Count < 2) return null;
        return new CanvasLinearGradientRectOp(
            ClampF(Num(o, "x"), -2000f, 4000f, 0f),
            ClampF(Num(o, "y"), -2000f, 4000f, 0f),
            ClampF(Num(o, "width"), 0f, 4000f, 0f),
            ClampF(Num(o, "height"), 0f, 4000f, 0f),
            ClampF(Num(o, "radius"), 0f, 200f, 0f),
            ClampF(Num(o, "x0"), -2000f, 4000f, 0f),
            ClampF(Num(o, "y0"), -2000f, 4000f, 0f),
            ClampF(Num(o, "x1"), -2000f, 4000f, 1f),
            ClampF(Num(o, "y1"), -2000f, 4000f, 1f),
            stops,
            ClampF(Num(o, "opacity"), 0f, 1f, 1f));
    }

    private static List<string> ParseColors(JsonArray? arr, int max)
    {
        List<string> list = [with(capacity: Math.Min(arr?.Count ?? 0, max))];
        if (arr is null) return list;
        foreach (var item in arr)
        {
            if (list.Count >= max) break;
            if (item is JsonValue v && v.TryGetValue<string>(out var raw) && ThemeColor.TryParse(raw, out var parsed))
            {
                list.Add(parsed.ToString());
            }
        }
        return list;
    }

    private static string? ColorHex(JsonObject o, string key) =>
        Str(o, key) is { } raw && ThemeColor.TryParse(raw, out var parsed) ? parsed.ToString() : null;

    private static string? Str(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    private static double? Num(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<double>(out var d) && double.IsFinite(d) ? d : null;
    private static bool? Bool(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;
    private static float ClampF(double? v, float min, float max, float fallback) => v is { } d ? (float)Math.Clamp(d, min, max) : fallback;
}
