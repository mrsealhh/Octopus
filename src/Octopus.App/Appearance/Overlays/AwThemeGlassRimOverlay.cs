using AwAUI;
using AwAUI.Graphics;
using AwAUI.UI;

namespace Octopus.App.Appearance.Overlays;

/// <summary>
/// Renders Apple Liquid Glass concentric double-rim specular highlights (outer hairline silhouette +
/// curved top lip bevel + directional Fresnel specular edge + optional pointer-following glint).
/// Strictly event-driven with zero idle timers. 1:1 AwAUI counterpart of <c>ThemeGlassRimOverlay</c>.
/// </summary>
public sealed class AwThemeGlassRimOverlay : Component
{
    private readonly Action<DrawingSurfacePaintContext> _draw;
    private int _version;
    private Point? _pointerNorm;

    public AwThemeGlassRimOverlay()
    {
        _draw = DrawCore;
    }

    public double CornerRadius { get; set; } = 12.0;

    public double IntensityScale { get; set; } = 1.0;

    public AwThemeEffectsState? EffectsState { get; set; }

    public ClassValue Class { get; set; }

    private AwThemeEffectsState State => EffectsState ?? AwThemeEffectsState.Current;

    public void UpdatePointerNormalized(Point? normalized)
    {
        if (_pointerNorm == normalized)
        {
            return;
        }

        _pointerNorm = normalized;
        _version++;
        Invalidate();
    }

    protected override void OnMount()
    {
        State.EffectsChanged += OnEffectsChanged;
    }

    protected override void OnUnmount()
    {
        State.EffectsChanged -= OnEffectsChanged;
    }

    private void OnEffectsChanged(object? sender, EventArgs e)
    {
        _version++;
        Invalidate();
    }

    protected override Node Build()
    {
        var rim = State.Glass?.SpecularRim;
        if (rim is null || !rim.Enabled || rim.Intensity <= 0.001)
        {
            var placeholder = new Div { Style = "display: none;" };
            placeholder.Attributes["data-overlay"] = "glass-rim";
            placeholder.Attributes["aria-hidden"] = "true";
            return placeholder;
        }

        var paintVersion = HashCode.Combine(
            _version,
            CornerRadius,
            IntensityScale,
            rim,
            State.IsDark,
            State.IsWindowActive,
            _pointerNorm);

        var surface = new DrawingSurface(_draw)
        {
            PaintVersion = paintVersion,
            ClipToBounds = false,
            Class = Class.IsEmpty ? (ClassValue)"octopus-overlay-layer" : (ClassValue)("octopus-overlay-layer " + Class),
        };
        surface.Attributes["data-overlay"] = "glass-rim";
        surface.Attributes["aria-hidden"] = "true";
        return surface;
    }

    protected override bool PropsEqual(Component other) =>
        other is AwThemeGlassRimOverlay o
        && o.CornerRadius.Equals(CornerRadius)
        && o.IntensityScale.Equals(IntensityScale)
        && ReferenceEquals(o.EffectsState, EffectsState)
        && o.Class == Class;

    protected override void AdoptProps(Component other)
    {
        var o = (AwThemeGlassRimOverlay)other;
        if (!ReferenceEquals(EffectsState, o.EffectsState) && IsMounted)
        {
            State.EffectsChanged -= OnEffectsChanged;
            EffectsState = o.EffectsState;
            State.EffectsChanged += OnEffectsChanged;
        }
        else
        {
            EffectsState = o.EffectsState;
        }

        CornerRadius = o.CornerRadius;
        IntensityScale = o.IntensityScale;
        Class = o.Class;
    }

    private void DrawCore(DrawingSurfacePaintContext ctx)
    {
        var state = State;
        var rim = state.Glass?.SpecularRim;
        if (rim is null || !rim.Enabled || rim.Intensity <= 0.001)
        {
            return;
        }

        var box = ctx.ContentBox;
        if (box.Width < 6f || box.Height < 6f)
        {
            return;
        }

        var inactiveScale = state.IsWindowActive ? 1.0 : 0.55;
        var intensity = Math.Clamp(rim.Intensity * IntensityScale * inactiveScale, 0.0, 1.0);
        var radius = (float)Math.Clamp(CornerRadius, 0.0, Math.Min(box.Width, box.Height) * 0.5);
        var pointer = rim.PointerFollow && !state.IsReduceMotionEnabled ? _pointerNorm : null;
        DrawDoubleRim(ctx.DrawingContext, box, radius, state.IsDark, (float)intensity, pointer);
    }

    internal static void DrawDoubleRim(
        DrawingContext dc,
        Rect rect,
        float radius,
        bool isDark,
        float intensity,
        Point? pointerNorm,
        bool boosted = false)
    {
        if (intensity <= 0.01f)
        {
            return;
        }

        // 1. Concentric outer hairline contour strictly inside rect.
        const float outerInset = 0.45f;
        var outerRect = rect.Inflate(-outerInset);
        var outerRadius = MathF.Max(0f, radius - outerInset);
        if (!boosted && outerRect.Width > 2f && outerRect.Height > 2f)
        {
            var outerAlpha = (byte)Math.Clamp((int)Math.Round((isDark ? 112 : 30) * Math.Max(0.55f, intensity)), 12, 140);
            var outerColor = isDark
                ? Color.FromRgba(0, 0, 0, outerAlpha)
                : Color.FromRgba(15, 23, 42, outerAlpha);
            var outerRr = new RoundRect(outerRect, outerRadius);
            dc.StrokeRoundRect(in outerRr, outerColor, new Stroke(isDark ? 0.9f : 0.85f, StrokeCap.Butt, StrokeJoin.Miter, 4f, null, 0f));
        }

        // 2. Curved top lip bevel.
        var bevelHeight = MathF.Min(18f, rect.Height * 0.12f);
        if (rect.Width > 6f && bevelHeight > 2f)
        {
            var innerClip = new RoundRect(rect.Inflate(-1f), MathF.Max(0f, radius - 1f));
            var bevelRect = new Rect(rect.X + 1f, rect.Y + 1f, MathF.Max(0f, rect.Width - 2f), bevelHeight);
            var bevelAlpha = (byte)Math.Clamp((int)Math.Round((isDark ? 16 : 44) * intensity), 3, 64);
            ReadOnlySpan<GradientStop> bevelStops =
            [
                new GradientStop(0f, Color.FromRgba(255, 255, 255, bevelAlpha)),
                new GradientStop(1f, Color.FromRgba(255, 255, 255, 0)),
            ];
            var bevelBrush = new LinearGradientBrush(
                new Point(bevelRect.X, bevelRect.Top),
                new Point(bevelRect.X, bevelRect.Bottom),
                bevelStops,
                SpreadMode.Pad,
                null);
            dc.Save();
            dc.ClipRoundRect(in innerClip, antiAlias: true);
            dc.FillRect(bevelRect, new Paint(bevelBrush));
            dc.Restore();
        }

        // 3. Concentric inner directional Fresnel specular rim.
        const float rimInset = 1.25f;
        var rimRect = rect.Inflate(-rimInset);
        var rimRadius = MathF.Max(0f, radius - rimInset);
        if (rimRect.Width <= 2f || rimRect.Height <= 2f)
        {
            return;
        }

        var focusScale = boosted ? 0.65f : 1.0f;
        var peakAlpha = (byte)Math.Clamp((int)Math.Round((isDark ? 108 : 215) * intensity * focusScale), 12, 235);
        var upperMidAlpha = (byte)Math.Clamp((int)Math.Round((isDark ? 28 : 96) * intensity * focusScale), 5, 115);
        var lowerMidAlpha = (byte)Math.Clamp((int)Math.Round((isDark ? 18 : 62) * intensity * focusScale), 4, 80);
        var tailAlpha = (byte)Math.Clamp((int)Math.Round((isDark ? 66 : 162) * intensity * focusScale), 10, 190);
        ReadOnlySpan<GradientStop> fresnelStops =
        [
            new GradientStop(0.00f, Color.FromRgba(255, 255, 255, peakAlpha)),
            new GradientStop(0.30f, Color.FromRgba(255, 255, 255, upperMidAlpha)),
            new GradientStop(0.66f, Color.FromRgba(255, 255, 255, lowerMidAlpha)),
            new GradientStop(1.00f, Color.FromRgba(255, 255, 255, tailAlpha)),
        ];
        var fresnelBrush = new LinearGradientBrush(
            rimRect.TopLeft,
            rimRect.BottomRight,
            fresnelStops,
            SpreadMode.Pad,
            null);
        var rimRr = new RoundRect(rimRect, rimRadius);
        dc.StrokeRoundRect(in rimRr, new Paint(fresnelBrush), new Stroke(1.0f, StrokeCap.Butt, StrokeJoin.Miter, 4f, null, 0f));

        // 4. Optional cursor-following specular glint.
        if (pointerNorm is { } pt)
        {
            var glintAlpha = (byte)Math.Clamp((int)Math.Round((isDark ? 150 : 235) * intensity * focusScale), 16, 245);
            var center = new Point(
                rimRect.X + Math.Clamp(pt.X, 0f, 1f) * rimRect.Width,
                rimRect.Y + Math.Clamp(pt.Y, 0f, 1f) * rimRect.Height);
            var glintRadius = MathF.Max(48f, MathF.Min(150f, MathF.Max(rimRect.Width, rimRect.Height) * 0.45f));
            ReadOnlySpan<GradientStop> glintStops =
            [
                new GradientStop(0.00f, Color.FromRgba(255, 255, 255, glintAlpha)),
                new GradientStop(0.48f, Color.FromRgba(255, 255, 255, (byte)(glintAlpha / 4))),
                new GradientStop(1.00f, Color.FromRgba(255, 255, 255, 0)),
            ];
            var glintBrush = new RadialGradientBrush(center, glintRadius, glintStops, SpreadMode.Pad, null);
            dc.StrokeRoundRect(in rimRr, new Paint(glintBrush), new Stroke(1.25f, StrokeCap.Butt, StrokeJoin.Miter, 4f, null, 0f));
        }
    }
}
