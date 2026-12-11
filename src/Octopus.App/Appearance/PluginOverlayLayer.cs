using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.App.Plugins;
using Octopus.Core.Plugins;
using Octopus.Plugins.Themes;
using SkiaSharp;
using TKCode.Arc;

namespace Octopus.App.Appearance;

/// <summary>
/// Renders plugin-contributed visual overlays (<see cref="PluginOverlays"/>) over a host surface via GPU Skia.
/// Uses C# 15 exhaustive pattern matching over <see cref="OverlayLayerSpec"/> and <see cref="CanvasDrawOp"/>.
/// Allocates zero timer and does zero drawing when no matching plugin overlays are active.
/// </summary>
public sealed class PluginOverlayLayer : Control
{
    public static readonly StyledProperty<bool> IsComposerHostProperty =
        AvaloniaProperty.Register<PluginOverlayLayer, bool>(nameof(IsComposerHost), defaultValue: true);

    public static readonly StyledProperty<bool> IsAgentWorkingProperty =
        AvaloniaProperty.Register<PluginOverlayLayer, bool>(nameof(IsAgentWorking));

    public static readonly StyledProperty<double> CornerRadiusProperty =
        AvaloniaProperty.Register<PluginOverlayLayer, double>(nameof(CornerRadius), defaultValue: 10.0);

    private readonly List<Visual> _ancestors = [];
    private DispatcherTimer? _timer;
    private Window? _window;
    private bool _attached;
    private double _elapsedSeconds;
    private long _lastTick;

    static PluginOverlayLayer()
    {
        AffectsRender<PluginOverlayLayer>(IsComposerHostProperty, IsAgentWorkingProperty, CornerRadiusProperty);
    }

    public PluginOverlayLayer()
    {
        IsHitTestVisible = false;
        ClipToBounds = false;
    }

    public bool IsComposerHost
    {
        get => GetValue(IsComposerHostProperty);
        set => SetValue(IsComposerHostProperty, value);
    }

    public bool IsAgentWorking
    {
        get => GetValue(IsAgentWorkingProperty);
        set => SetValue(IsAgentWorkingProperty, value);
    }

    public double CornerRadius
    {
        get => GetValue(CornerRadiusProperty);
        set => SetValue(CornerRadiusProperty, value);
    }

    internal bool IsTimerRunning => _timer?.IsEnabled == true;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        PluginOverlays.ActiveChanged += OnOverlaysChanged;
        PluginThemes.ActiveEffectsChanged += OnOverlaysChanged;
        _window = TopLevel.GetTopLevel(this) as Window;
        _window?.PropertyChanged += OnWindowChanged;
        SyncAncestorsAndTimer();
        InvalidateVisual();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        PluginOverlays.ActiveChanged -= OnOverlaysChanged;
        PluginThemes.ActiveEffectsChanged -= OnOverlaysChanged;
        DetachAncestors();
        _window?.PropertyChanged -= OnWindowChanged;
        _window = null;
        StopTimer();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty || change.Property == IsComposerHostProperty)
        {
            SyncAncestorsAndTimer();
        }
    }

    private void OnWindowChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Window.IsActiveProperty || e.Property == Window.WindowStateProperty) UpdateTimer();
    }

    private void OnAncestorChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty) Dispatcher.UIThread.Post(() => UpdateTimer(), DispatcherPriority.Render);
    }

    private void OnOverlaysChanged(object? sender, EventArgs e)
    {
        SyncAncestorsAndTimer();
        InvalidateVisual();
    }

    private void SyncAncestorsAndTimer()
    {
        var matching = CollectMatchingOverlays();
        if (_attached && matching.Count > 0)
        {
            if (_ancestors.Count == 0)
            {
                foreach (var ancestor in this.GetVisualAncestors())
                {
                    _ancestors.Add(ancestor);
                    ancestor.PropertyChanged += OnAncestorChanged;
                }
            }
        }
        else
        {
            DetachAncestors();
        }
        UpdateTimer(matching);
    }

    private void DetachAncestors()
    {
        if (_ancestors.Count == 0) return;
        foreach (var ancestor in _ancestors) ancestor.PropertyChanged -= OnAncestorChanged;
        _ancestors.Clear();
    }

    private List<PluginOverlaySpec> CollectMatchingOverlays()
    {
        var all = PluginOverlays.Active;
        if (all.Count == 0) return [];
        List<PluginOverlaySpec> matching = [with(capacity: all.Count)];
        foreach (var spec in all)
        {
            var matches = IsComposerHost
                ? spec.Anchor is OverlayAnchor.ComposerInside or OverlayAnchor.ComposerBorder or OverlayAnchor.ComposerAbove
                : spec.Anchor == OverlayAnchor.WorkspaceBackground;
            if (matches) matching.Add(spec);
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
                if (animated) return true;
            }
        }
        return false;
    }

    private void UpdateTimer(IReadOnlyList<PluginOverlaySpec>? cached = null)
    {
        var overlays = cached ?? CollectMatchingOverlays();
        if (!_attached
            || !IsEffectivelyVisible
            || _window?.WindowState == WindowState.Minimized
            || PluginThemes.IsReduceMotionEnabled
            || !RequiresAnimation(overlays))
        {
            StopTimer();
            return;
        }
        var interval = TimeSpan.FromMilliseconds(_window?.IsActive == false ? 67 : 33);
        if (_timer is null)
        {
            _lastTick = Stopwatch.GetTimestamp();
            _timer = new DispatcherTimer(interval, DispatcherPriority.Render, OnTick);
            _timer.Start();
        }
        else
        {
            _timer.Interval = interval;
        }
    }

    private void StopTimer()
    {
        if (_timer is null) return;
        _timer.Stop();
        _timer.Tick -= OnTick;
        _timer = null;
    }

    private void OnTick(object? sender, EventArgs e)
    {
        var overlays = CollectMatchingOverlays();
        UpdateTimer(overlays);
        if (_timer is null) return;

        var now = Stopwatch.GetTimestamp();
        var dt = Math.Clamp(Stopwatch.GetElapsedTime(_lastTick, now).TotalSeconds, 0.004, 0.12);
        _lastTick = now;
        _elapsedSeconds += dt;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var overlays = CollectMatchingOverlays();
        if (overlays.Count == 0) return;

        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w < 16 || h < 16) return;

        var topExtent = 12.0;
        foreach (var spec in overlays)
        {
            if (spec.Anchor != OverlayAnchor.ComposerAbove) continue;
            foreach (var layer in spec.Layers)
            {
                if (layer is ParticleLayerSpec p) topExtent = Math.Max(topExtent, p.BandHeight + 8.0);
                else topExtent = Math.Max(topExtent, 96.0);
            }
        }

        var drawBounds = new Rect(-6, -topExtent, w + 12, h + topExtent + 12);
        var radius = Math.Clamp(CornerRadius, 0.0, Math.Min(w, h) * 0.5);
        context.Custom(new OverlayDrawOperation(
            drawBounds,
            new Rect(0, 0, w, h),
            radius,
            ArcTheme.Manager.IsDark,
            IsAgentWorking,
            _elapsedSeconds,
            overlays));
    }

    /// <summary>Direct Skia renderer entry point used by both live compositor frames and headless render tests.</summary>
    internal static void RenderToCanvas(
        SKCanvas canvas,
        Rect hostRect,
        double cornerRadius,
        bool isDark,
        bool isAgentWorking,
        double elapsedSeconds,
        IReadOnlyList<PluginOverlaySpec> overlays,
        float inheritedOpacity = 1f)
    {
        var w = (float)hostRect.Width;
        var h = (float)hostRect.Height;
        var r = (float)Math.Clamp(cornerRadius, 0.0, Math.Min(w, h) * 0.5);

        // Render anchors in deterministic z-order: inside (clipped) -> border -> above -> workspace background.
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
                if (spec.Anchor != anchor) continue;
                var masterOpacity = Math.Clamp(spec.Opacity * inheritedOpacity, 0f, 1f);
                if (masterOpacity <= 0.005f) continue;

                var clipInside = anchor == OverlayAnchor.ComposerInside;
                if (clipInside)
                {
                    canvas.Save();
                    canvas.ClipRoundRect(new SKRoundRect(new SKRect(0.5f, 0.5f, w - 0.5f, h - 0.5f), Math.Max(0, r - 0.5f)), SKClipOperation.Intersect, antialias: true);
                }

                try
                {
                    foreach (var layer in spec.Layers)
                    {
                        // C# 15 exhaustive closed hierarchy dispatch over OverlayLayerSpec.
                        switch (layer)
                        {
                            case ParticleLayerSpec particles:
                                RenderParticles(canvas, anchor, w, h, isDark, isAgentWorking, elapsedSeconds, particles, masterOpacity, spec.PluginId, spec.OverlayId);
                                break;
                            case GradientBorderLayerSpec border:
                                RenderGradientBorder(canvas, w, h, r, elapsedSeconds, border, masterOpacity);
                                break;
                            case CanvasLayerSpec vectorCanvas:
                                RenderCanvasOps(canvas, w, h, vectorCanvas, masterOpacity);
                                break;
                        }
                    }
                }
                finally
                {
                    if (clipInside) canvas.Restore();
                }
            }
        }
    }

    private static void RenderParticles(
        SKCanvas canvas,
        OverlayAnchor anchor,
        float w,
        float h,
        bool isDark,
        bool isAgentWorking,
        double elapsed,
        ParticleLayerSpec spec,
        float masterOpacity,
        string pluginId,
        string overlayId)
    {
        var opacity = Math.Clamp(spec.Opacity * masterOpacity, 0f, 1f);
        if (opacity <= 0.005f) return;

        var palette = ResolvePalette(spec.Colors, isDark);
        var bandTop = anchor == OverlayAnchor.ComposerAbove ? -spec.BandHeight : 0f;
        var bandHeight = anchor == OverlayAnchor.ComposerAbove ? spec.BandHeight + 2f : h;
        var speedMul = spec.Speed * (isAgentWorking && spec.AccelerateOnAgentWorking ? 1.35f : 1f);

        var seed = HashSeed(pluginId, overlayId);
        using var paint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill };
        using var strokePaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeCap = SKStrokeCap.Round };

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

            var v = (float)((v0 + (elapsed * baseSpeed) / Math.Max(24f, bandHeight)) % 1.0);
            var driftU = (float)((u0 + (elapsed * spec.Wind * 24f * depth) / Math.Max(120f, w)) % 1.0);
            if (driftU < 0f) driftU += 1f;

            var sway = MathF.Sin((float)elapsed * (0.7f + ToUnit(h3) * 1.4f) + v0 * 6.283f) * (6f * spec.Sway * depth);
            var x = driftU * w + sway;
            if (x < 0f) x += w;
            else if (x > w) x -= w;
            var y = bandTop + v * bandHeight;

            var topFade = SmoothStep(0f, 0.25f, v);
            var bottomFade = SmoothStep(1f, 0.85f, v);
            var edgeFade = MathF.Min(SmoothStep(0f, 18f, x), SmoothStep(0f, 18f, w - x));
            var alpha = opacity * (0.35f + 0.65f * depth) * topFade * bottomFade * edgeFade;
            if (alpha <= 0.01f) continue;

            var color = palette[(int)(h3 % (uint)palette.Length)].WithAlpha(ToByte(alpha));
            paint.Color = color;

            switch (spec.Shape)
            {
                case OverlayParticleShape.Rain:
                    strokePaint.Color = color;
                    strokePaint.StrokeWidth = Math.Clamp(size * 0.45f, 0.6f, 2f);
                    var len = 5f + size * 2.5f;
                    var dx = spec.Wind * len * 0.45f;
                    canvas.DrawLine(x, y - len * 0.5f, x + dx, y + len * 0.5f, strokePaint);
                    break;
                case OverlayParticleShape.Petal:
                    canvas.Save();
                    canvas.Translate(x, y);
                    canvas.RotateDegrees((float)(elapsed * (35f + 40f * depth) + h0 % 360));
                    canvas.DrawOval(0, 0, size * 1.35f, size * 0.72f, paint);
                    canvas.Restore();
                    break;
                case OverlayParticleShape.Star:
                case OverlayParticleShape.Snowflake:
                    strokePaint.Color = color;
                    strokePaint.StrokeWidth = Math.Clamp(size * 0.34f, 0.55f, 1.5f);
                    var arm = size * 1.35f;
                    var diag = arm * 0.707f;
                    canvas.DrawLine(x - arm, y, x + arm, y, strokePaint);
                    canvas.DrawLine(x, y - arm, x, y + arm, strokePaint);
                    canvas.DrawLine(x - diag, y - diag, x + diag, y + diag, strokePaint);
                    canvas.DrawLine(x - diag, y + diag, x + diag, y - diag, strokePaint);
                    break;
                case OverlayParticleShape.Spark:
                    paint.Color = color.WithAlpha(ToByte(alpha * 0.3f));
                    canvas.DrawCircle(x, y, size * 2.2f, paint);
                    paint.Color = color;
                    canvas.DrawCircle(x, y, size * 0.85f, paint);
                    break;
                default:
                    canvas.DrawCircle(x, y, size, paint);
                    break;
            }
        }
    }

    private static void RenderGradientBorder(
        SKCanvas canvas,
        float w,
        float h,
        float r,
        double elapsed,
        GradientBorderLayerSpec spec,
        float masterOpacity)
    {
        var opacity = Math.Clamp(spec.Opacity * masterOpacity, 0f, 1f);
        if (opacity <= 0.01f) return;

        var palette = ResolvePalette(spec.Colors, isDark: true);
        var stops = new SKColor[palette.Length + 1];
        for (var i = 0; i < palette.Length; i++) stops[i] = palette[i];
        stops[^1] = palette[0];

        var angle = spec.Animated ? (float)((elapsed * 75.0 * spec.Speed) % 360.0) : 0f;
        var matrix = SKMatrix.CreateRotationDegrees(angle, w * 0.5f, h * 0.5f);
        using var shader = SKShader.CreateSweepGradient(new SKPoint(w * 0.5f, h * 0.5f), stops, null, SKShaderTileMode.Clamp, 0, 360);
        using var rotated = shader.WithLocalMatrix(matrix);
        using var pen = new SKPaint
        {
            Style = SKPaintStyle.Stroke,
            IsAntialias = true,
            Shader = rotated,
        };

        if (spec.Glow > 0.05f)
        {
            pen.StrokeWidth = spec.Thickness * 3.8f;
            pen.Color = SKColors.White.WithAlpha(ToByte(opacity * spec.Glow * 0.28f));
            canvas.DrawRoundRect(new SKRect(-0.8f, -0.8f, w + 0.8f, h + 0.8f), r + 0.8f, r + 0.8f, pen);
        }

        pen.StrokeWidth = spec.Thickness;
        pen.Color = SKColors.White.WithAlpha(ToByte(opacity));
        canvas.DrawRoundRect(new SKRect(0, 0, w, h), r, r, pen);
    }

    private static void RenderCanvasOps(SKCanvas canvas, float w, float h, CanvasLayerSpec spec, float masterOpacity)
    {
        var layerOpacity = Math.Clamp(spec.Opacity * masterOpacity, 0f, 1f);
        if (layerOpacity <= 0.005f) return;

        var rel = spec.CoordinateSpace == OverlayCoordinateSpace.Relative;
        float X(float v) => rel ? v * w : v;
        float Y(float v) => rel ? v * h : v;

        using var fillPaint = new SKPaint { Style = SKPaintStyle.Fill, IsAntialias = true };
        using var strokePaint = new SKPaint { Style = SKPaintStyle.Stroke, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round, IsAntialias = true };

        foreach (var op in spec.Ops)
        {
            // C# 15 exhaustive closed hierarchy dispatch over CanvasDrawOp.
            switch (op)
            {
                case CanvasCircleOp c:
                {
                    var cx = X(c.X);
                    var cy = Y(c.Y);
                    var opAlpha = Math.Clamp(c.Opacity * layerOpacity, 0f, 1f);
                    if (TryParseColor(c.Fill, opAlpha, out var fc))
                    {
                        fillPaint.Color = fc;
                        canvas.DrawCircle(cx, cy, c.Radius, fillPaint);
                    }
                    if (TryParseColor(c.Stroke, opAlpha, out var sc))
                    {
                        strokePaint.Color = sc;
                        strokePaint.StrokeWidth = c.StrokeWidth;
                        canvas.DrawCircle(cx, cy, c.Radius, strokePaint);
                    }
                    break;
                }
                case CanvasRectOp rc:
                {
                    var rect = new SKRect(X(rc.X), Y(rc.Y), X(rc.X) + X(rc.Width), Y(rc.Y) + Y(rc.Height));
                    var opAlpha = Math.Clamp(rc.Opacity * layerOpacity, 0f, 1f);
                    if (TryParseColor(rc.Fill, opAlpha, out var fc))
                    {
                        fillPaint.Color = fc;
                        canvas.DrawRoundRect(rect, rc.Radius, rc.Radius, fillPaint);
                    }
                    if (TryParseColor(rc.Stroke, opAlpha, out var sc))
                    {
                        strokePaint.Color = sc;
                        strokePaint.StrokeWidth = rc.StrokeWidth;
                        canvas.DrawRoundRect(rect, rc.Radius, rc.Radius, strokePaint);
                    }
                    break;
                }
                case CanvasLineOp ln:
                {
                    var opAlpha = Math.Clamp(ln.Opacity * layerOpacity, 0f, 1f);
                    if (TryParseColor(ln.Color, opAlpha, out var sc))
                    {
                        strokePaint.Color = sc;
                        strokePaint.StrokeWidth = ln.StrokeWidth;
                        canvas.DrawLine(X(ln.X1), Y(ln.Y1), X(ln.X2), Y(ln.Y2), strokePaint);
                    }
                    break;
                }
                case CanvasPathOp p:
                {
                    using var path = SKPath.ParseSvgPathData(p.SvgPath);
                    if (path is null) break;
                    if (rel)
                    {
                        var scale = SKMatrix.CreateScale(w, h);
                        path.Transform(scale);
                    }
                    var opAlpha = Math.Clamp(p.Opacity * layerOpacity, 0f, 1f);
                    if (TryParseColor(p.Fill, opAlpha, out var fc))
                    {
                        fillPaint.Color = fc;
                        canvas.DrawPath(path, fillPaint);
                    }
                    if (TryParseColor(p.Stroke, opAlpha, out var sc))
                    {
                        strokePaint.Color = sc;
                        strokePaint.StrokeWidth = p.StrokeWidth;
                        canvas.DrawPath(path, strokePaint);
                    }
                    break;
                }
                case CanvasLinearGradientRectOp lg:
                {
                    var opAlpha = Math.Clamp(lg.Opacity * layerOpacity, 0f, 1f);
                    var colors = new SKColor[lg.Stops.Count];
                    var offsets = new float[lg.Stops.Count];
                    for (var i = 0; i < lg.Stops.Count; i++)
                    {
                        TryParseColor(lg.Stops[i].Color, opAlpha, out colors[i]);
                        offsets[i] = lg.Stops[i].Position;
                    }
                    var rect = new SKRect(X(lg.X), Y(lg.Y), X(lg.X) + X(lg.Width), Y(lg.Y) + Y(lg.Height));
                    using var shader = SKShader.CreateLinearGradient(
                        new SKPoint(X(lg.X0), Y(lg.Y0)),
                        new SKPoint(X(lg.X1), Y(lg.Y1)),
                        colors,
                        offsets,
                        SKShaderTileMode.Clamp);
                    using var gradPaint = new SKPaint { Shader = shader, IsAntialias = true };
                    canvas.DrawRoundRect(rect, lg.Radius, lg.Radius, gradPaint);
                    break;
                }
                case CanvasRadialGlowOp rg:
                {
                    var opAlpha = Math.Clamp(rg.Opacity * layerOpacity, 0f, 1f);
                    if (!TryParseColor(rg.Color, opAlpha, out var col)) break;
                    var cx = X(rg.X);
                    var cy = Y(rg.Y);
                    using var shader = SKShader.CreateRadialGradient(
                        new SKPoint(cx, cy),
                        rg.Radius,
                        [col, col.WithAlpha(0)],
                        [0f, 1f],
                        SKShaderTileMode.Clamp);
                    using var glowPaint = new SKPaint { Shader = shader, IsAntialias = true };
                    canvas.DrawCircle(cx, cy, rg.Radius, glowPaint);
                    break;
                }
            }
        }
    }

    private static SKColor[] ResolvePalette(IReadOnlyList<string>? hexes, bool isDark)
    {
        if (hexes is { Count: > 0 })
        {
            List<SKColor> parsed = [with(capacity: hexes.Count)];
            foreach (var h in hexes)
            {
                if (ThemeColor.TryParse(h, out var c)) parsed.Add(new SKColor(c.R, c.G, c.B, c.A));
            }
            if (parsed.Count > 0) return [.. parsed];
        }
        return isDark
            ? [new SKColor(0xFF, 0xFF, 0xFF), new SKColor(0xD8, 0xEC, 0xFF)]
            : [new SKColor(0x60, 0xA5, 0xFA), new SKColor(0x93, 0xC5, 0xFD)];
    }

    private static bool TryParseColor(string? hex, float opacity, out SKColor color)
    {
        if (ThemeColor.TryParse(hex, out var parsed))
        {
            var alpha = (byte)Math.Clamp((int)Math.Round(parsed.A * opacity), 0, 255);
            color = new SKColor(parsed.R, parsed.G, parsed.B, alpha);
            return alpha > 0;
        }
        color = default;
        return false;
    }

    private static uint HashSeed(string a, string b)
    {
        var h = 2166136261u;
        foreach (var ch in a) h = (h ^ ch) * 16777619u;
        h = (h ^ ':') * 16777619u;
        foreach (var ch in b) h = (h ^ ch) * 16777619u;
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
        if (MathF.Abs(edge1 - edge0) < 1e-6f) return x >= edge1 ? 1f : 0f;
        var t = Math.Clamp((x - edge0) / (edge1 - edge0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static byte ToByte(float unit) => (byte)Math.Clamp((int)Math.Round(unit * 255f), 0, 255);

    private sealed class OverlayDrawOperation(
        Rect bounds,
        Rect hostRect,
        double cornerRadius,
        bool isDark,
        bool isAgentWorking,
        double elapsedSeconds,
        IReadOnlyList<PluginOverlaySpec> overlays) : ICustomDrawOperation
    {
        public Rect Bounds { get; } = bounds;
        public bool HitTest(Point p) => false;
        public bool Equals(ICustomDrawOperation? other) => false;
        public void Dispose() { }

        public void Render(ImmediateDrawingContext context)
        {
            var feature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (feature is null) return;
            using var lease = feature.Lease();
            var started = Stopwatch.GetTimestamp();
            RenderToCanvas(
                lease.SkCanvas,
                hostRect,
                cornerRadius,
                isDark,
                isAgentWorking,
                elapsedSeconds,
                overlays,
                (float)lease.CurrentOpacity);
            var elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            PluginOverlays.Current?.RecordFrameTiming(elapsedMs, overlays);
        }
    }
}
