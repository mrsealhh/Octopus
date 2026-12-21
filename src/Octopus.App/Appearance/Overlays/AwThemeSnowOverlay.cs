using AwAUI;
using AwAUI.Graphics;
using AwAUI.UI;
using Octopus.Core.Plugins;
using Octopus.Plugins.Themes;

namespace Octopus.App.Appearance.Overlays;

/// <summary>
/// Renders declarative winter snowfall, an undulating top-edge snowdrift cap, and inner corner frost crystals
/// around a composer input card (<see cref="ComposerSnowEffect"/>) using <see cref="DrawingSurface"/> + <c>[Motion]</c>.
/// Does zero work when no active theme enables <c>effects.composerSnow</c>.
/// 1:1 AwAUI counterpart of <c>ThemeSnowOverlay</c>.
/// </summary>
public sealed partial class AwThemeSnowOverlay : Component
{
    private const int MaxParticles = 72;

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

    private SnowParticle[]? _particles;
    private readonly Action<DrawingSurfacePaintContext> _draw;
    private int _version;

    public AwThemeSnowOverlay()
    {
        _draw = DrawCore;
    }

    public bool IsAgentWorking { get; set; }

    public double CornerRadius { get; set; } = 10.0;

    public AwThemeEffectsState? EffectsState { get; set; }

    public ClassValue Class { get; set; }

    private AwThemeEffectsState State => EffectsState ?? AwThemeEffectsState.Current;

    protected override void OnMount()
    {
        State.EffectsChanged += OnEffectsChanged;
        UpdateMotionState();
    }

    protected override void OnUnmount()
    {
        State.EffectsChanged -= OnEffectsChanged;
        ElapsedMotion.Stop();
        _particles = null;
    }

    private void OnEffectsChanged(object? sender, EventArgs e)
    {
        _version++;
        UpdateMotionState();
        Invalidate();
    }

    private ComposerSnowEffect? ResolveEffect()
    {
        var snow = State.Effects?.ComposerSnow;
        return snow is { Enabled: true } && ClampFinite(snow.Opacity, 0.0, 1.0, 0.0) > 0.005 ? snow : null;
    }

    private bool NeedsAnimation()
    {
        var state = State;
        if (!IsMounted || !state.IsWindowActive || state.IsReduceMotionEnabled)
        {
            return false;
        }

        var effect = ResolveEffect();
        return effect is not null
            && ClampFinite(effect.Density, 0.0, 1.0, 0.0) > 0.005
            && ClampFinite(effect.FallSpeed, 0.0, 3.0, 0.0) > 0.005;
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
        var effect = ResolveEffect();
        if (effect is null)
        {
            _particles = null;
            var placeholder = new Div { Style = "display: none;" };
            placeholder.Attributes["data-overlay"] = "composer-snow";
            placeholder.Attributes["aria-hidden"] = "true";
            return placeholder;
        }

        _particles ??= CreateInitialParticles();

        var paintVersion = HashCode.Combine(
            _version,
            IsAgentWorking,
            CornerRadius,
            effect,
            State.IsDark);

        var surface = new DrawingSurface(_draw)
        {
            PaintVersion = paintVersion,
            AlwaysRepaint = NeedsAnimation(),
            ClipToBounds = false,
            Class = Class.IsEmpty ? (ClassValue)"octopus-overlay-layer" : (ClassValue)("octopus-overlay-layer " + Class),
        };
        surface.Attributes["data-overlay"] = "composer-snow";
        surface.Attributes["aria-hidden"] = "true";
        return surface;
    }

    protected override bool PropsEqual(Component other) =>
        other is AwThemeSnowOverlay o
        && o.IsAgentWorking == IsAgentWorking
        && o.CornerRadius.Equals(CornerRadius)
        && ReferenceEquals(o.EffectsState, EffectsState)
        && o.Class == Class;

    protected override void AdoptProps(Component other)
    {
        var o = (AwThemeSnowOverlay)other;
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

        IsAgentWorking = o.IsAgentWorking;
        CornerRadius = o.CornerRadius;
        Class = o.Class;
        if (IsMounted)
        {
            UpdateMotionState();
        }
    }

    internal static int ComputeActiveParticleCount(double density, double width)
    {
        var clamped = ClampFinite(density, 0.0, 1.0, 0.0);
        if (clamped <= 0.005)
        {
            return 0;
        }

        var widthScale = ClampFinite(width / 540.0, 0.45, 1.35, 0.45);
        return Math.Clamp((int)Math.Round(MaxParticles * clamped * widthScale), 6, MaxParticles);
    }

    private void DrawCore(DrawingSurfacePaintContext ctx)
    {
        var effect = ResolveEffect();
        if (effect is null)
        {
            return;
        }

        var box = ctx.ContentBox;
        if (box.Width < 24f || box.Height < 20f)
        {
            return;
        }

        var opacity = (float)ClampFinite(effect.Opacity, 0.0, 1.0, 0.0);
        var radius = (float)ClampFinite(CornerRadius, 0.0, Math.Min(box.Width, box.Height) * 0.5, 0.0);
        var driftHeight = (float)ClampFinite(effect.DriftHeight, 0.0, 14.0, 0.0);
        var skyHeight = (float)ClampFinite(effect.SkyHeight, 24.0, 160.0, 24.0);
        var frostIntensity = (float)ClampFinite(effect.FrostIntensity, 0.0, 1.0, 0.0);
        var fallSpeed = (float)ClampFinite(effect.FallSpeed, 0.0, 3.0, 0.0) * (IsAgentWorking ? 1.16f : 1.0f);
        var windPxPerSec = (float)ClampFinite(effect.Wind, -1.0, 1.0, 0.0) * 28f;
        var isDark = State.IsDark;
        var snowBase = ResolveSnowColor(effect, isDark);
        var frostBase = ResolveFrostColor(effect, isDark);
        var dc = ctx.DrawingContext;

        // 1. Inner corner frost haze & crystalline rim.
        if (frostIntensity > 0.005f)
        {
            RenderInnerFrost(dc, box, radius, isDark, frostIntensity * opacity, frostBase);
        }

        // 2. Falling snow particles above the composer card.
        var activeCount = ComputeActiveParticleCount(effect.Density, box.Width);
        if (activeCount > 0)
        {
            RenderFallingSnow(dc, box, skyHeight, driftHeight, fallSpeed, windPxPerSec, activeCount, isDark, opacity, snowBase);
        }

        // 3. Undulating top-edge snowdrift cap.
        if (driftHeight > 0.25f)
        {
            RenderSnowdriftCap(dc, box, radius, driftHeight, isDark, opacity, snowBase);
        }
    }

    private static void RenderInnerFrost(DrawingContext dc, Rect box, float radius, bool isDark, float intensity, Color frostColor)
    {
        var clipRr = new RoundRect(box, radius);
        dc.Save();
        dc.ClipRoundRect(in clipRr, antiAlias: true);

        var hazeScale = isDark ? 0.28f : 0.19f;
        DrawCornerHaze(dc, box.Right + 2f, box.Top - 2f, MathF.Min(155f, box.Width * 0.32f), frostColor, intensity * hazeScale);
        DrawCornerHaze(dc, box.Left - 2f, box.Bottom + 2f, MathF.Min(115f, box.Width * 0.24f), frostColor, intensity * hazeScale * 0.80f);
        DrawCornerHaze(dc, box.Right + 2f, box.Bottom + 2f, MathF.Min(110f, box.Width * 0.23f), frostColor, intensity * hazeScale * 0.65f);
        DrawCornerHaze(dc, box.Left - 2f, box.Top - 2f, MathF.Min(68f, box.Width * 0.14f), frostColor, intensity * hazeScale * 0.28f);

        // Icy top-edge chill rim.
        var chillHeight = MathF.Min(16f, box.Height * 0.25f);
        ReadOnlySpan<GradientStop> chillStops =
        [
            new GradientStop(0f, frostColor.WithAlpha(intensity * (isDark ? 0.14f : 0.10f))),
            new GradientStop(1f, frostColor.WithAlpha(0f)),
        ];
        var chillBrush = new LinearGradientBrush(
            new Point(box.Left, box.Top),
            new Point(box.Left, box.Top + chillHeight),
            chillStops,
            SpreadMode.Pad,
            null);
        dc.FillRect(new Rect(box.Left, box.Top, box.Width, chillHeight), new Paint(chillBrush));

        dc.Restore();
    }

    private static void DrawCornerHaze(DrawingContext dc, float cx, float cy, float radius, Color color, float alpha)
    {
        if (radius < 10f || alpha <= 0.005f)
        {
            return;
        }

        ReadOnlySpan<GradientStop> stops =
        [
            new GradientStop(0f, color.WithAlpha(alpha)),
            new GradientStop(0.45f, color.WithAlpha(alpha * 0.34f)),
            new GradientStop(1f, color.WithAlpha(0f)),
        ];
        var brush = new RadialGradientBrush(new Point(cx, cy), radius, stops, SpreadMode.Pad, null);
        dc.FillCircle(new Point(cx, cy), radius, new Paint(brush));
    }

    private void RenderFallingSnow(
        DrawingContext dc,
        Rect box,
        float skyHeight,
        float driftHeight,
        float speedMul,
        float windPxPerSec,
        int activeCount,
        bool isDark,
        float opacity,
        Color snowColor)
    {
        var elapsed = ElapsedMotion.Peek();
        var settleSpan = MathF.Max(8f, driftHeight + 6f);
        var marginFade = MathF.Min(22f, box.Width * 0.06f);
        var lightHaloColor = Color.FromRgb(0x7A, 0xAC, 0xDC);
        var coreColor = isDark ? snowColor : Color.Lerp(snowColor, Color.FromRgb(0xE8, 0xF3, 0xFF), 0.35f);

        var particles = _particles ??= CreateInitialParticles();
        for (var i = 0; i < activeCount; i++)
        {
            ref readonly var p = ref particles[i];
            var v = (float)((p.V + (elapsed * p.Speed * speedMul) / skyHeight) % 1.0);
            var u = (float)((p.U + (elapsed * windPxPerSec * (0.42f + 0.58f * p.DepthFactor)) / MathF.Max(120f, box.Width)) % 1.0);
            if (u < 0f)
            {
                u += 1f;
            }

            var sway = MathF.Sin(elapsed * p.SwayFreq + p.Phase) * p.SwayAmp;
            var localX = (u * box.Width + sway) % box.Width;
            if (localX < 0f)
            {
                localX += box.Width;
            }

            var localY = -skyHeight + v * (skyHeight + 1.5f);
            var topAlpha = SmoothStep(0f, 0.30f, v);
            var bottomAlpha = SmoothStep(-1.5f, settleSpan, -localY);
            var edgeAlpha = MathF.Min(SmoothStep(0f, marginFade, localX), SmoothStep(0f, marginFade, box.Width - localX));
            var alpha = p.BaseAlpha * topAlpha * bottomAlpha * edgeAlpha * opacity;
            if (alpha <= 0.01f)
            {
                continue;
            }

            var pt = new Point(box.Left + localX, box.Top + localY);
            if (p.DepthLayer == 2)
            {
                var halo = isDark ? snowColor : lightHaloColor;
                dc.FillCircle(pt, p.Radius * 1.95f, halo.WithAlpha(alpha * (isDark ? 0.24f : 0.36f)));
            }
            else if (!isDark)
            {
                dc.FillCircle(pt, p.Radius * 1.35f, lightHaloColor.WithAlpha(alpha * 0.30f));
            }

            dc.FillCircle(pt, p.Radius, coreColor.WithAlpha(alpha));
        }
    }

    private static void RenderSnowdriftCap(
        DrawingContext dc,
        Rect box,
        float radius,
        float driftHeight,
        bool isDark,
        float opacity,
        Color snowColor)
    {
        var pb = new PathBuilder();
        var startX = box.Left + MathF.Min(radius * 0.45f, 8f);
        var endX = box.Right - MathF.Min(radius * 0.45f, 8f);
        var span = MathF.Max(16f, endX - startX);
        const int segments = 16;

        pb.MoveTo(startX, box.Top + 1.5f);
        for (var i = 0; i <= segments; i++)
        {
            var t = i / (float)segments;
            var x = startX + span * t;
            var taper = MathF.Sin(t * MathF.PI);
            var undulation = 0.65f + 0.22f * MathF.Sin(t * MathF.PI * 3.1f + 0.4f) + 0.13f * MathF.Cos(t * MathF.PI * 5.7f);
            var y = box.Top - driftHeight * taper * undulation;
            pb.LineTo(x, y);
        }

        pb.LineTo(endX, box.Top + 1.5f);
        pb.Close();
        var driftPath = pb.ToPath();

        var topTone = Color.Lerp(snowColor, Color.White, 0.35f).WithAlpha(opacity * (isDark ? 0.96f : 0.98f));
        var baseTone = Color.Lerp(snowColor, Color.FromRgb(0xC6, 0xD8, 0xEC), 0.48f).WithAlpha(opacity * (isDark ? 0.92f : 0.94f));
        ReadOnlySpan<GradientStop> stops =
        [
            new GradientStop(0f, topTone),
            new GradientStop(1f, baseTone),
        ];
        var brush = new LinearGradientBrush(
            new Point(box.Left, box.Top - driftHeight),
            new Point(box.Left, box.Top + 2f),
            stops,
            SpreadMode.Pad,
            null);
        dc.FillPath(driftPath, new Paint(brush));

        if (!isDark)
        {
            var outlineColor = Color.FromRgba(0x94, 0xB4, 0xD4, (byte)Math.Clamp((int)(opacity * 110f), 0, 255));
            dc.StrokePath(driftPath, outlineColor, new Stroke(0.85f, StrokeCap.Round, StrokeJoin.Round, 4f, null, 0f));
        }
    }

    private static Color ResolveSnowColor(ComposerSnowEffect effect, bool isDark)
    {
        if (ThemeColor.TryParse(effect.SnowColor, out var tc))
        {
            return Color.FromRgba(tc.R, tc.G, tc.B, tc.A);
        }

        return isDark ? Color.FromRgb(0xF4, 0xF8, 0xFF) : Color.FromRgb(0xFF, 0xFF, 0xFF);
    }

    private static Color ResolveFrostColor(ComposerSnowEffect effect, bool isDark)
    {
        if (ThemeColor.TryParse(effect.FrostColor, out var tc))
        {
            return Color.FromRgba(tc.R, tc.G, tc.B, tc.A);
        }

        return isDark ? Color.FromRgb(0xBA, 0xE6, 0xFD) : Color.FromRgb(0x7D, 0xD3, 0xFC);
    }

    private static double ClampFinite(double value, double min, double max, double fallback) =>
        double.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;

    private static float SmoothStep(float edge0, float edge1, float x)
    {
        if (edge1 <= edge0)
        {
            return x >= edge1 ? 1f : 0f;
        }

        var t = Math.Clamp((x - edge0) / (edge1 - edge0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static SnowParticle[] CreateInitialParticles()
    {
        var list = new SnowParticle[MaxParticles];
        var state = 0x5EED_5A01u;
        float NextFloat()
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            return (state & 0x00FF_FFFFu) / (float)0x0100_0000u;
        }

        for (var i = 0; i < MaxParticles; i++)
        {
            var roll = NextFloat();
            byte layer;
            float radius;
            float speed;
            float alpha;
            float swayAmp;
            float depthFactor;
            if (roll < 0.24f)
            {
                layer = 2;
                depthFactor = 1.0f;
                radius = 1.35f + NextFloat() * 0.75f;
                speed = 24f + NextFloat() * 12f;
                alpha = 0.68f + NextFloat() * 0.27f;
                swayAmp = 8f + NextFloat() * 8f;
            }
            else if (roll < 0.64f)
            {
                layer = 1;
                depthFactor = 0.62f;
                radius = 0.85f + NextFloat() * 0.50f;
                speed = 15f + NextFloat() * 10f;
                alpha = 0.40f + NextFloat() * 0.28f;
                swayAmp = 5f + NextFloat() * 6f;
            }
            else
            {
                layer = 0;
                depthFactor = 0.30f;
                radius = 0.48f + NextFloat() * 0.38f;
                speed = 9f + NextFloat() * 7f;
                alpha = 0.18f + NextFloat() * 0.22f;
                swayAmp = 3f + NextFloat() * 4f;
            }

            list[i] = new SnowParticle(
                U: NextFloat(),
                V: NextFloat(),
                Radius: radius,
                Speed: speed,
                BaseAlpha: alpha,
                SwayAmp: swayAmp,
                SwayFreq: 0.55f + NextFloat() * 1.15f,
                Phase: NextFloat() * MathF.PI * 2f,
                DepthFactor: depthFactor,
                DepthLayer: layer);
        }

        return list;
    }

    private readonly record struct SnowParticle(
        float U,
        float V,
        float Radius,
        float Speed,
        float BaseAlpha,
        float SwayAmp,
        float SwayFreq,
        float Phase,
        float DepthFactor,
        byte DepthLayer);
}
