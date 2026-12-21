using AwAUI;
using AwAUI.Graphics;
using AwAUI.UI;
using Octopus.Core.Plugins;
using Octopus.Plugins.Themes;

namespace Octopus.App.Appearance.Overlays;

/// <summary>
/// Renders plugin-contributed visual overlays (<see cref="PluginOverlaySpec"/>) over a host surface via
/// <see cref="DrawingSurface"/> + <c>[Motion]</c>. Preserves C# 15 exhaustive closed-hierarchy dispatch over
/// <see cref="OverlayLayerSpec"/> and <see cref="CanvasDrawOp"/>. Allocates no animation when no matching overlays exist.
/// 1:1 AwAUI counterpart of <c>PluginOverlayLayer</c>.
/// </summary>
public sealed partial class AwPluginOverlayLayer : Component
{
    private float _elapsed;
    private MotionHandle ElapsedMotion => __GetMotionHandle(0, 1);

    protected override void __WriteMotionSlotField(int slot, float value)
    {
        if (slot == 0)
        {
            _elapsed = value;
            return;
        }

        base.__WriteMotionSlotField(slot, value);
    }

    protected override float __ReadMotionSlotField(int slot) =>
        slot == 0 ? _elapsed : base.__ReadMotionSlotField(slot);

    private readonly Action<DrawingSurfacePaintContext> _draw;
    private int _version;

    public AwPluginOverlayLayer()
    {
        _draw = DrawCore;
    }

    public bool IsComposerHost { get; set; } = true;

    public bool IsAgentWorking { get; set; }

    public double CornerRadius { get; set; } = 10.0;

    public AwThemeEffectsState? EffectsState { get; set; }

    public ClassValue Class { get; set; }

    private AwThemeEffectsState State => EffectsState ?? AwThemeEffectsState.Current;

    protected override void OnMount()
    {
        State.PluginOverlaysChanged += OnOverlaysChanged;
        State.EffectsChanged += OnOverlaysChanged;
        UpdateMotionState();
    }

    protected override void OnUnmount()
    {
        State.PluginOverlaysChanged -= OnOverlaysChanged;
        State.EffectsChanged -= OnOverlaysChanged;
        ElapsedMotion.Stop();
    }

    private void OnOverlaysChanged(object? sender, EventArgs e)
    {
        _version++;
        UpdateMotionState();
        Invalidate();
    }

    private List<PluginOverlaySpec> CollectMatchingOverlays()
    {
        var all = State.PluginOverlays;
        if (all.Count == 0)
        {
            return [];
        }

        List<PluginOverlaySpec> matching = [with(capacity: all.Count)];
        foreach (var spec in all)
        {
            if (!spec.Enabled)
            {
                continue;
            }

            var matches = IsComposerHost
                ? spec.Anchor is OverlayAnchor.ComposerInside or OverlayAnchor.ComposerBorder or OverlayAnchor.ComposerAbove
                : spec.Anchor == OverlayAnchor.WorkspaceBackground;
            if (matches)
            {
                matching.Add(spec);
            }
        }

        return matching;
    }

    private static bool RequiresAnimation(IReadOnlyList<PluginOverlaySpec> overlays)
    {
        foreach (var spec in overlays)
        {
            foreach (var layer in spec.Layers)
            {
                var animated = layer switch
                {
                    ParticleLayerSpec p => p.Speed > 0.005f,
                    GradientBorderLayerSpec g => g.Animated && g.Speed > 0.005f,
                    CanvasLayerSpec => false,
                };
                if (animated)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private bool NeedsAnimation()
    {
        var state = State;
        if (!IsMounted || !state.IsWindowActive || state.IsReduceMotionEnabled)
        {
            return false;
        }

        return RequiresAnimation(CollectMatchingOverlays());
    }

    private void UpdateMotionState()
    {
        if (!NeedsAnimation())
        {
            ElapsedMotion.Stop();
            return;
        }

        if (!ElapsedMotion.IsAnimating)
        {
            StartNextCycle();
        }
    }

    private void StartNextCycle()
    {
        if (!NeedsAnimation())
        {
            return;
        }

        ElapsedMotion.TweenTo(ElapsedMotion.Peek() + 10f, 10f, StartNextCycle);
    }

    protected override Node Build()
    {
        var paintVersion = HashCode.Combine(
            _version,
            IsComposerHost,
            IsAgentWorking,
            CornerRadius,
            State.PluginOverlays.Count,
            State.IsDark);

        var surface = new DrawingSurface(_draw)
        {
            PaintVersion = paintVersion,
            AlwaysRepaint = NeedsAnimation(),
            ClipToBounds = false,
            Class = Class.IsEmpty ? (ClassValue)"octopus-overlay-layer" : (ClassValue)("octopus-overlay-layer " + Class),
        };
        surface.Attributes["data-overlay"] = IsComposerHost ? "plugin-composer" : "plugin-workspace";
        surface.Attributes["aria-hidden"] = "true";
        return surface;
    }

    protected override bool PropsEqual(Component other) =>
        other is AwPluginOverlayLayer o
        && o.IsComposerHost == IsComposerHost
        && o.IsAgentWorking == IsAgentWorking
        && o.CornerRadius.Equals(CornerRadius)
        && ReferenceEquals(o.EffectsState, EffectsState)
        && o.Class == Class;

    protected override void AdoptProps(Component other)
    {
        var o = (AwPluginOverlayLayer)other;
        if (!ReferenceEquals(EffectsState, o.EffectsState) && IsMounted)
        {
            State.PluginOverlaysChanged -= OnOverlaysChanged;
            State.EffectsChanged -= OnOverlaysChanged;
            EffectsState = o.EffectsState;
            State.PluginOverlaysChanged += OnOverlaysChanged;
            State.EffectsChanged += OnOverlaysChanged;
        }
        else
        {
            EffectsState = o.EffectsState;
        }

        IsComposerHost = o.IsComposerHost;
        IsAgentWorking = o.IsAgentWorking;
        CornerRadius = o.CornerRadius;
        Class = o.Class;
        if (IsMounted)
        {
            UpdateMotionState();
        }
    }

    private void DrawCore(DrawingSurfacePaintContext ctx)
    {
        var overlays = CollectMatchingOverlays();
        if (overlays.Count == 0)
        {
            return;
        }

        var box = ctx.ContentBox;
        if (box.Width < 16f || box.Height < 16f)
        {
            return;
        }

        var radius = (float)Math.Clamp(CornerRadius, 0.0, Math.Min(box.Width, box.Height) * 0.5);
        RenderOverlays(ctx.DrawingContext, box, radius, State.IsDark, IsAgentWorking, ElapsedMotion.Peek(), overlays);
    }

    internal static void RenderOverlays(
        DrawingContext dc,
        Rect hostRect,
        float cornerRadius,
        bool isDark,
        bool isAgentWorking,
        double elapsedSeconds,
        IReadOnlyList<PluginOverlaySpec> overlays)
    {
        ReadOnlySpan<OverlayAnchor> anchorOrder =
        [
            OverlayAnchor.WorkspaceBackground,
            OverlayAnchor.ComposerInside,
            OverlayAnchor.ComposerBorder,
            OverlayAnchor.ComposerAbove,
        ];

        foreach (var anchor in anchorOrder)
        {
            foreach (var spec in overlays)
            {
                if (spec.Anchor != anchor || !spec.Enabled)
                {
                    continue;
                }

                var masterOpacity = Math.Clamp(spec.Opacity, 0f, 1f);
                if (masterOpacity <= 0.005f)
                {
                    continue;
                }

                var clipInside = anchor == OverlayAnchor.ComposerInside;
                if (clipInside)
                {
                    var rr = new RoundRect(hostRect.Inflate(-0.5f), MathF.Max(0f, cornerRadius - 0.5f));
                    dc.Save();
                    dc.ClipRoundRect(in rr, antiAlias: true);
                }

                try
                {
                    foreach (var layer in spec.Layers)
                    {
                        switch (layer)
                        {
                            case ParticleLayerSpec particles:
                                RenderParticles(dc, anchor, hostRect, isDark, isAgentWorking, elapsedSeconds, particles, masterOpacity, spec.PluginId, spec.OverlayId);
                                break;
                            case GradientBorderLayerSpec border:
                                RenderGradientBorder(dc, hostRect, cornerRadius, elapsedSeconds, border, masterOpacity);
                                break;
                            case CanvasLayerSpec vectorCanvas:
                                RenderCanvasOps(dc, hostRect, vectorCanvas, masterOpacity);
                                break;
                        }
                    }
                }
                finally
                {
                    if (clipInside)
                    {
                        dc.Restore();
                    }
                }
            }
        }
    }

    private static void RenderParticles(
        DrawingContext dc,
        OverlayAnchor anchor,
        Rect hostRect,
        bool isDark,
        bool isAgentWorking,
        double elapsed,
        ParticleLayerSpec spec,
        float masterOpacity,
        string pluginId,
        string overlayId)
    {
        var opacity = Math.Clamp(spec.Opacity * masterOpacity, 0f, 1f);
        if (opacity <= 0.005f)
        {
            return;
        }

        var palette = ResolvePalette(spec.Colors, isDark);
        var bandTop = anchor == OverlayAnchor.ComposerAbove ? hostRect.Top - spec.BandHeight : hostRect.Top;
        var bandHeight = anchor == OverlayAnchor.ComposerAbove ? spec.BandHeight + 2f : hostRect.Height;
        var speedMul = spec.Speed * (isAgentWorking && spec.AccelerateOnAgentWorking ? 1.35f : 1f);
        var seed = HashSeed(pluginId, overlayId);

        for (var i = 0; i < spec.Count; i++)
        {
            var h0 = MixHash(seed, (uint)i * 4u + 1u);
            var h1 = MixHash(seed, (uint)i * 4u + 2u);
            var h2 = MixHash(seed, (uint)i * 4u + 3u);
            var h3 = MixHash(seed, (uint)i * 4u + 4u);

            var u0 = ToUnit(h0);
            var v0 = ToUnit(h1);
            var depth = 0.35f + 0.65f * ToUnit(h2);
            var size = spec.MinSize + (spec.MaxSize - spec.MinSize) * depth;
            var baseSpeed = (12f + 26f * depth) * speedMul;

            var v = (float)((v0 + (elapsed * baseSpeed) / MathF.Max(24f, bandHeight)) % 1.0);
            var driftU = (float)((u0 + (elapsed * spec.Wind * 24f * depth) / MathF.Max(120f, hostRect.Width)) % 1.0);
            if (driftU < 0f)
            {
                driftU += 1f;
            }

            var sway = MathF.Sin((float)elapsed * (0.7f + ToUnit(h3) * 1.4f) + v0 * 6.283f) * (6f * spec.Sway * depth);
            var localX = driftU * hostRect.Width + sway;
            if (localX < 0f)
            {
                localX += hostRect.Width;
            }
            else if (localX > hostRect.Width)
            {
                localX -= hostRect.Width;
            }

            var x = hostRect.Left + localX;
            var y = bandTop + v * bandHeight;

            var topFade = SmoothStep(0f, 0.25f, v);
            var bottomFade = SmoothStep(1f, 0.85f, v);
            var edgeFade = MathF.Min(SmoothStep(0f, 18f, localX), SmoothStep(0f, 18f, hostRect.Width - localX));
            var alpha = opacity * (0.35f + 0.65f * depth) * topFade * bottomFade * edgeFade;
            if (alpha <= 0.01f)
            {
                continue;
            }

            var color = palette[(int)(h3 % (uint)palette.Length)].WithAlpha(alpha);
            switch (spec.Shape)
            {
                case OverlayParticleShape.Rain:
                    var len = 5f + size * 2.5f;
                    var dx = spec.Wind * len * 0.45f;
                    dc.DrawLine(
                        new Point(x, y - len * 0.5f),
                        new Point(x + dx, y + len * 0.5f),
                        color,
                        new Stroke(Math.Clamp(size * 0.45f, 0.6f, 2f), StrokeCap.Round, StrokeJoin.Round, 4f, null, 0f));
                    break;
                case OverlayParticleShape.Petal:
                    dc.FillEllipse(new Rect(x - size * 1.15f, y - size * 0.65f, size * 2.3f, size * 1.3f), color);
                    break;
                case OverlayParticleShape.Star:
                case OverlayParticleShape.Snowflake:
                    var arm = size * 1.35f;
                    var diag = arm * 0.707f;
                    var starStroke = new Stroke(Math.Clamp(size * 0.34f, 0.55f, 1.5f), StrokeCap.Round, StrokeJoin.Round, 4f, null, 0f);
                    dc.DrawLine(new Point(x - arm, y), new Point(x + arm, y), color, starStroke);
                    dc.DrawLine(new Point(x, y - arm), new Point(x, y + arm), color, starStroke);
                    dc.DrawLine(new Point(x - diag, y - diag), new Point(x + diag, y + diag), color, starStroke);
                    dc.DrawLine(new Point(x - diag, y + diag), new Point(x + diag, y - diag), color, starStroke);
                    break;
                case OverlayParticleShape.Spark:
                    dc.FillCircle(new Point(x, y), size * 2.2f, color.WithAlpha(alpha * 0.3f));
                    dc.FillCircle(new Point(x, y), size * 0.85f, color);
                    break;
                default:
                    dc.FillCircle(new Point(x, y), size, color);
                    break;
            }
        }
    }

    private static void RenderGradientBorder(
        DrawingContext dc,
        Rect hostRect,
        float r,
        double elapsed,
        GradientBorderLayerSpec spec,
        float masterOpacity)
    {
        var opacity = Math.Clamp(spec.Opacity * masterOpacity, 0f, 1f);
        if (opacity <= 0.01f)
        {
            return;
        }

        var palette = ResolvePalette(spec.Colors, isDark: true);
        var stops = new GradientStop[palette.Length + 1];
        for (var i = 0; i < palette.Length; i++)
        {
            stops[i] = new GradientStop(i / (float)palette.Length, palette[i].WithAlpha(opacity));
        }

        stops[^1] = new GradientStop(1f, palette[0].WithAlpha(opacity));
        var angle = spec.Animated ? (float)((elapsed * 75.0 * spec.Speed) % 360.0) : 0f;
        var brush = new ConicGradientBrush(hostRect.Center, angle, stops, null);

        if (spec.Glow > 0.05f)
        {
            var glowStops = new GradientStop[stops.Length];
            for (var i = 0; i < stops.Length; i++)
            {
                glowStops[i] = new GradientStop(stops[i].Offset, stops[i].Color.WithAlpha(opacity * spec.Glow * 0.28f));
            }

            var glowBrush = new ConicGradientBrush(hostRect.Center, angle, glowStops, null);
            var glowRr = new RoundRect(hostRect.Inflate(0.8f), r + 0.8f);
            dc.StrokeRoundRect(in glowRr, new Paint(glowBrush), new Stroke(spec.Thickness * 3.8f, StrokeCap.Butt, StrokeJoin.Round, 4f, null, 0f));
        }

        var rr = new RoundRect(hostRect, r);
        dc.StrokeRoundRect(in rr, new Paint(brush), new Stroke(spec.Thickness, StrokeCap.Butt, StrokeJoin.Round, 4f, null, 0f));
    }

    private static void RenderCanvasOps(DrawingContext dc, Rect hostRect, CanvasLayerSpec spec, float masterOpacity)
    {
        var layerOpacity = Math.Clamp(spec.Opacity * masterOpacity, 0f, 1f);
        if (layerOpacity <= 0.005f)
        {
            return;
        }

        var rel = spec.CoordinateSpace == OverlayCoordinateSpace.Relative;
        float X(float v) => hostRect.Left + (rel ? v * hostRect.Width : v);
        float Y(float v) => hostRect.Top + (rel ? v * hostRect.Height : v);
        float W(float v) => rel ? v * hostRect.Width : v;
        float H(float v) => rel ? v * hostRect.Height : v;

        foreach (var op in spec.Ops)
        {
            switch (op)
            {
                case CanvasCircleOp c:
                {
                    var center = new Point(X(c.X), Y(c.Y));
                    var opAlpha = Math.Clamp(c.Opacity * layerOpacity, 0f, 1f);
                    if (AwThemeEffectsState.TryParseColor(c.Fill, opAlpha, out var fc))
                    {
                        dc.FillCircle(center, c.Radius, fc);
                    }

                    if (AwThemeEffectsState.TryParseColor(c.Stroke, opAlpha, out var sc))
                    {
                        var rr = RoundRect.FromEllipse(new Rect(center.X - c.Radius, center.Y - c.Radius, c.Radius * 2f, c.Radius * 2f));
                        dc.StrokeRoundRect(in rr, sc, new Stroke(c.StrokeWidth, StrokeCap.Round, StrokeJoin.Round, 4f, null, 0f));
                    }

                    break;
                }
                case CanvasRectOp rc:
                {
                    var rect = new Rect(X(rc.X), Y(rc.Y), W(rc.Width), H(rc.Height));
                    var rr = new RoundRect(rect, rc.Radius);
                    var opAlpha = Math.Clamp(rc.Opacity * layerOpacity, 0f, 1f);
                    if (AwThemeEffectsState.TryParseColor(rc.Fill, opAlpha, out var fc))
                    {
                        dc.FillRoundRect(in rr, fc);
                    }

                    if (AwThemeEffectsState.TryParseColor(rc.Stroke, opAlpha, out var sc))
                    {
                        dc.StrokeRoundRect(in rr, sc, new Stroke(rc.StrokeWidth, StrokeCap.Round, StrokeJoin.Round, 4f, null, 0f));
                    }

                    break;
                }
                case CanvasLineOp ln:
                {
                    var opAlpha = Math.Clamp(ln.Opacity * layerOpacity, 0f, 1f);
                    if (AwThemeEffectsState.TryParseColor(ln.Color, opAlpha, out var sc))
                    {
                        dc.DrawLine(
                            new Point(X(ln.X1), Y(ln.Y1)),
                            new Point(X(ln.X2), Y(ln.Y2)),
                            sc,
                            new Stroke(ln.StrokeWidth, StrokeCap.Round, StrokeJoin.Round, 4f, null, 0f));
                    }

                    break;
                }
                case CanvasPathOp p:
                {
                    var path = ParseSimplePath(p.SvgPath, hostRect, rel);
                    if (path is null || path.IsEmpty)
                    {
                        break;
                    }

                    var opAlpha = Math.Clamp(p.Opacity * layerOpacity, 0f, 1f);
                    if (AwThemeEffectsState.TryParseColor(p.Fill, opAlpha, out var fc))
                    {
                        dc.FillPath(path, fc);
                    }

                    if (AwThemeEffectsState.TryParseColor(p.Stroke, opAlpha, out var sc))
                    {
                        dc.StrokePath(path, sc, new Stroke(p.StrokeWidth, StrokeCap.Round, StrokeJoin.Round, 4f, null, 0f));
                    }

                    break;
                }
                case CanvasLinearGradientRectOp lg:
                {
                    var opAlpha = Math.Clamp(lg.Opacity * layerOpacity, 0f, 1f);
                    if (lg.Stops.Count < 2)
                    {
                        break;
                    }

                    var stops = new GradientStop[lg.Stops.Count];
                    for (var i = 0; i < lg.Stops.Count; i++)
                    {
                        AwThemeEffectsState.TryParseColor(lg.Stops[i].Color, opAlpha, out var col);
                        stops[i] = new GradientStop(lg.Stops[i].Position, col);
                    }

                    var rect = new Rect(X(lg.X), Y(lg.Y), W(lg.Width), H(lg.Height));
                    var rr = new RoundRect(rect, lg.Radius);
                    var brush = new LinearGradientBrush(
                        new Point(X(lg.X0), Y(lg.Y0)),
                        new Point(X(lg.X1), Y(lg.Y1)),
                        stops,
                        SpreadMode.Pad,
                        null);
                    dc.FillRoundRect(in rr, new Paint(brush));
                    break;
                }
                case CanvasRadialGlowOp rg:
                {
                    var opAlpha = Math.Clamp(rg.Opacity * layerOpacity, 0f, 1f);
                    if (!AwThemeEffectsState.TryParseColor(rg.Color, opAlpha, out var col))
                    {
                        break;
                    }

                    var center = new Point(X(rg.X), Y(rg.Y));
                    ReadOnlySpan<GradientStop> stops =
                    [
                        new GradientStop(0f, col),
                        new GradientStop(1f, col.WithAlpha(0f)),
                    ];
                    var brush = new RadialGradientBrush(center, rg.Radius, stops, SpreadMode.Pad, null);
                    dc.FillCircle(center, rg.Radius, new Paint(brush));
                    break;
                }
            }
        }
    }

    private static VectorPath? ParseSimplePath(string svgPath, Rect hostRect, bool rel)
    {
        if (string.IsNullOrWhiteSpace(svgPath))
        {
            return null;
        }

        var pb = new PathBuilder();
        var tokens = svgPath.Split([' ', ',', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        var idx = 0;
        var cmd = '\0';
        float MapX(float v) => hostRect.Left + (rel ? v * hostRect.Width : v);
        float MapY(float v) => hostRect.Top + (rel ? v * hostRect.Height : v);

        while (idx < tokens.Length)
        {
            var token = tokens[idx];
            if (token.Length == 1 && char.IsLetter(token[0]))
            {
                cmd = char.ToUpperInvariant(token[0]);
                idx++;
                if (cmd == 'Z')
                {
                    pb.Close();
                }

                continue;
            }

            if (cmd is 'M' or 'L' && idx + 1 < tokens.Length
                && float.TryParse(tokens[idx], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var px)
                && float.TryParse(tokens[idx + 1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var py))
            {
                if (cmd == 'M')
                {
                    pb.MoveTo(MapX(px), MapY(py));
                    cmd = 'L';
                }
                else
                {
                    pb.LineTo(MapX(px), MapY(py));
                }

                idx += 2;
            }
            else
            {
                idx++;
            }
        }

        return pb.ToPath();
    }

    private static Color[] ResolvePalette(IReadOnlyList<string>? hexes, bool isDark)
    {
        if (hexes is { Count: > 0 })
        {
            List<Color> parsed = [with(capacity: hexes.Count)];
            foreach (var h in hexes)
            {
                if (ThemeColor.TryParse(h, out var c))
                {
                    parsed.Add(Color.FromRgba(c.R, c.G, c.B, c.A));
                }
            }

            if (parsed.Count > 0)
            {
                return [.. parsed];
            }
        }

        return isDark
            ? [Color.FromRgb(0xFF, 0xFF, 0xFF), Color.FromRgb(0xD8, 0xEC, 0xFF)]
            : [Color.FromRgb(0x60, 0xA5, 0xFA), Color.FromRgb(0x93, 0xC5, 0xFD)];
    }

    private static uint HashSeed(string a, string b)
    {
        var h = 2166136261u;
        foreach (var ch in a)
        {
            h = (h ^ ch) * 16777619u;
        }

        h = (h ^ ':') * 16777619u;
        foreach (var ch in b)
        {
            h = (h ^ ch) * 16777619u;
        }

        return h == 0 ? 1u : h;
    }

    private static uint MixHash(uint seed, uint index)
    {
        var x = seed ^ (index * 0x9E3779B9u);
        x ^= x >> 16;
        x *= 0x85EBCA6Bu;
        x ^= x >> 13;
        x *= 0xC2B2AE35u;
        x ^= x >> 16;
        return x;
    }

    private static float ToUnit(uint v) => (v & 0x00FF_FFFFu) / (float)0x0100_0000u;

    private static float SmoothStep(float edge0, float edge1, float x)
    {
        if (MathF.Abs(edge1 - edge0) < 1e-6f)
        {
            return x >= edge1 ? 1f : 0f;
        }

        var t = Math.Clamp((x - edge0) / (edge1 - edge0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }
}
