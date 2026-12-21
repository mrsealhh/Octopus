using AwAUI;
using AwAUI.Graphics;
using AwAUI.UI;
using Octopus.Core.Plugins;
using Octopus.Plugins.Themes;

namespace Octopus.App.Appearance.Overlays;

/// <summary>
/// Renders declarative theme effects around a composer input card:
/// sci-fi animated/static border glow (<see cref="InputGlowEffect"/>), HUD corner brackets
/// (<see cref="ThemeEffects.HudCorners"/>), and Apple Liquid Glass double-rim specular refraction
/// with calm Apple Intelligence iridescent shimmer while an agent is working.
/// Uses <c>[Motion]</c> for zero-rebuild animation. 1:1 AwAUI counterpart of <c>ThemeInputGlowOverlay</c>.
/// </summary>
public sealed partial class AwThemeInputGlowOverlay : Component
{
    private static readonly Color[] AppleIridescentPalette =
    [
        Color.FromRgb(0x64, 0xD2, 0xFF),
        Color.FromRgb(0xBF, 0x5A, 0xF2),
        Color.FromRgb(0xFF, 0x64, 0x82),
        Color.FromRgb(0xFF, 0xD6, 0x0A),
    ];

    private float _phase;
    private MotionHandle PhaseMotion => __GetMotionHandle(0, 1);

    protected override void __WriteMotionSlotField(int slot, float value)
    {
        if (slot == 0)
        {
            _phase = value;
            return;
        }

        base.__WriteMotionSlotField(slot, value);
    }

    protected override float __ReadMotionSlotField(int slot) =>
        slot == 0 ? _phase : base.__ReadMotionSlotField(slot);

    private readonly Action<DrawingSurfacePaintContext> _draw;
    private int _version;
    private Point? _pointerNorm;

    public AwThemeInputGlowOverlay()
    {
        _draw = DrawCore;
    }

    public bool IsAgentWorking { get; set; }

    public bool IsTargetFocused { get; set; }

    public double CornerRadius { get; set; } = 10.0;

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
        UpdateMotionState();
    }

    protected override void OnUnmount()
    {
        State.EffectsChanged -= OnEffectsChanged;
        PhaseMotion.Stop();
    }

    private void OnEffectsChanged(object? sender, EventArgs e)
    {
        _version++;
        UpdateMotionState();
        Invalidate();
    }

    private bool NeedsAnimation()
    {
        var state = State;
        if (!IsMounted || !state.IsWindowActive || state.IsReduceMotionEnabled)
        {
            return false;
        }

        var fx = state.Effects;
        if (fx is null)
        {
            return false;
        }

        if (fx.Glass is { AgentIridescentShimmer: true } && IsAgentWorking)
        {
            return true;
        }

        var glow = fx.InputGlow;
        if (glow is null || glow.Intensity <= 0.001)
        {
            return false;
        }

        return glow.Style switch
        {
            InputGlowStyle.Orbit => true,
            InputGlowStyle.Pulse => true,
            InputGlowStyle.Focus => IsTargetFocused || (IsAgentWorking && glow.AccelerateOnAgentWorking),
            _ => false,
        };
    }

    private void UpdateMotionState()
    {
        if (!NeedsAnimation())
        {
            PhaseMotion.Stop();
            return;
        }

        if (!PhaseMotion.IsAnimating)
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

        var fast = State.Effects?.InputGlow is { AccelerateOnAgentWorking: true } && IsAgentWorking;
        var duration = fast ? 1.8f : 3.6f;
        var current = PhaseMotion.Peek();
        PhaseMotion.TweenTo(current + 1f, duration, StartNextCycle);
    }

    private bool IsEffectActive() =>
        State.Effects is { } fx
        && (fx.Glass is not null || fx.InputGlow is { Intensity: > 0.001 } || fx.HudCorners);

    protected override Node Build()
    {
        if (!IsEffectActive())
        {
            var placeholder = new Div { Style = "display: none;" };
            placeholder.Attributes["data-overlay"] = "input-glow";
            placeholder.Attributes["aria-hidden"] = "true";
            return placeholder;
        }

        var paintVersion = HashCode.Combine(
            _version,
            IsAgentWorking,
            IsTargetFocused,
            CornerRadius,
            State.Effects,
            State.IsDark,
            State.IsWindowActive,
            _pointerNorm);

        var surface = new DrawingSurface(_draw)
        {
            PaintVersion = paintVersion,
            AlwaysRepaint = NeedsAnimation(),
            ClipToBounds = false,
            Class = Class.IsEmpty ? (ClassValue)"octopus-overlay-layer" : (ClassValue)("octopus-overlay-layer " + Class),
        };
        surface.Attributes["data-overlay"] = "input-glow";
        surface.Attributes["aria-hidden"] = "true";
        return surface;
    }

    protected override bool PropsEqual(Component other) =>
        other is AwThemeInputGlowOverlay o
        && o.IsAgentWorking == IsAgentWorking
        && o.IsTargetFocused == IsTargetFocused
        && o.CornerRadius.Equals(CornerRadius)
        && ReferenceEquals(o.EffectsState, EffectsState)
        && o.Class == Class;

    protected override void AdoptProps(Component other)
    {
        var o = (AwThemeInputGlowOverlay)other;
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
        IsTargetFocused = o.IsTargetFocused;
        CornerRadius = o.CornerRadius;
        Class = o.Class;
        if (IsMounted)
        {
            UpdateMotionState();
        }
    }

    private void DrawCore(DrawingSurfacePaintContext ctx)
    {
        var state = State;
        var fx = state.Effects;
        if (fx is null)
        {
            return;
        }

        var box = ctx.ContentBox;
        if (box.Width < 8f || box.Height < 8f)
        {
            return;
        }

        var phase = PhaseMotion.Peek();
        var angleDeg = (phase * 360f) % 360f;
        var pulseRad = phase * MathF.PI * 2f;
        var radius = (float)Math.Max(0.0, CornerRadius);
        var dc = ctx.DrawingContext;

        if (fx.Glass is { } glass)
        {
            RenderGlassComposerEffects(dc, box, radius, glass, state, angleDeg, pulseRad);
        }

        if (fx.InputGlow is { Intensity: > 0.001 } glow)
        {
            var palette = ResolveColors(glow.Colors, state.AccentHex);
            RenderGlowBorder(dc, box, radius, glow, palette, angleDeg, pulseRad);
        }

        if (fx.HudCorners)
        {
            var palette = ResolveColors(fx.InputGlow?.Colors, state.AccentHex);
            RenderHudCorners(dc, box, palette[0]);
        }
    }

    private void RenderGlassComposerEffects(
        DrawingContext dc,
        Rect rect,
        float radius,
        GlassEffect glass,
        AwThemeEffectsState state,
        float angleDeg,
        float pulseRad)
    {
        var isDark = state.IsDark;
        var inactiveScale = state.IsWindowActive ? 1.0f : 0.55f;
        if (glass.SpecularRim is { Enabled: true, Intensity: > 0.001 } rim)
        {
            var intensity = (float)Math.Clamp(rim.Intensity * inactiveScale * (IsTargetFocused ? 1.12 : 1.0), 0.0, 1.0);
            var pointer = rim.PointerFollow && !state.IsReduceMotionEnabled ? _pointerNorm : null;
            AwThemeGlassRimOverlay.DrawDoubleRim(dc, rect, radius, isDark, intensity, pointer, boosted: IsTargetFocused);
        }

        if (IsAgentWorking && glass.AgentIridescentShimmer)
        {
            var breath = 0.85f + 0.15f * MathF.Sin(pulseRad);
            var baseAlpha = (isDark ? 0.42f : 0.36f) * inactiveScale * breath;
            DrawConicHalo(dc, rect, radius, AppleIridescentPalette, angleDeg, baseAlpha, [7.5f, 3.6f, 1.6f], [1.6f, 0.6f, 0f], [0.24f, 0.48f, 1f]);
        }
    }

    private void RenderGlowBorder(
        DrawingContext dc,
        Rect rect,
        float radius,
        InputGlowEffect glow,
        Color[] palette,
        float angleDeg,
        float pulseRad)
    {
        var focusActive = IsTargetFocused;
        var workingBoost = IsAgentWorking && glow.AccelerateOnAgentWorking;
        var baseIntensity = (float)Math.Clamp(glow.Intensity, 0.0, 1.2);

        var factor = glow.Style switch
        {
            InputGlowStyle.Focus => (focusActive || workingBoost) ? 1.0f : 0.18f,
            InputGlowStyle.Pulse => 0.55f + 0.45f * (0.5f + 0.5f * MathF.Sin(pulseRad)),
            _ => 1.0f,
        };
        if (focusActive)
        {
            factor *= 1.35f;
        }

        if (workingBoost)
        {
            factor *= 1.28f;
        }

        var alphaScale = Math.Clamp(baseIntensity * factor, 0f, 1f);
        if (alphaScale <= 0.01f)
        {
            return;
        }

        var rimThickness = focusActive || workingBoost ? 1.65f : 1.35f;
        ReadOnlySpan<float> thicknesses = [9.0f, 5.0f, 2.5f, rimThickness];
        ReadOnlySpan<float> inflates = [1.5f, 0.8f, 0.25f, 0f];
        ReadOnlySpan<float> opacities = [0.16f, 0.28f, 0.48f, 1.0f];

        if (glow.Style is InputGlowStyle.Static or InputGlowStyle.Pulse)
        {
            var c0 = palette[0];
            var c1 = palette.Length > 1 ? palette[1] : c0;
            var c2 = palette.Length > 2 ? palette[2] : c1;
            for (var i = 0; i < thicknesses.Length; i++)
            {
                var a = alphaScale * opacities[i];
                ReadOnlySpan<GradientStop> stops =
                [
                    new GradientStop(0f, c0.WithAlpha(a)),
                    new GradientStop(0.52f, c1.WithAlpha(a)),
                    new GradientStop(1f, c2.WithAlpha(a * 0.72f)),
                ];
                var brush = new LinearGradientBrush(rect.TopLeft, rect.BottomRight, stops, SpreadMode.Pad, null);
                var rr = new RoundRect(rect.Inflate(inflates[i]), radius + inflates[i]);
                dc.StrokeRoundRect(in rr, new Paint(brush), new Stroke(thicknesses[i], StrokeCap.Butt, StrokeJoin.Round, 4f, null, 0f));
            }
        }
        else
        {
            DrawConicHalo(dc, rect, radius, palette, angleDeg, alphaScale, thicknesses, inflates, opacities);
        }
    }

    private static void DrawConicHalo(
        DrawingContext dc,
        Rect rect,
        float radius,
        Color[] palette,
        float angleDeg,
        float alphaScale,
        ReadOnlySpan<float> thicknesses,
        ReadOnlySpan<float> inflates,
        ReadOnlySpan<float> opacities)
    {
        var c0 = palette[0];
        var c1 = palette.Length > 1 ? palette[1] : c0;
        var c2 = palette.Length > 2 ? palette[2] : c1;
        var c3 = palette.Length > 3 ? palette[3] : c0;

        for (var i = 0; i < thicknesses.Length; i++)
        {
            var a = alphaScale * opacities[i];
            ReadOnlySpan<GradientStop> stops =
            [
                new GradientStop(0.00f, c0.WithAlpha(a)),
                new GradientStop(0.28f, c1.WithAlpha(a)),
                new GradientStop(0.56f, c2.WithAlpha(a)),
                new GradientStop(0.80f, c3.WithAlpha(a)),
                new GradientStop(1.00f, c0.WithAlpha(a)),
            ];
            var brush = new ConicGradientBrush(rect.Center, angleDeg, stops, null);
            var rr = new RoundRect(rect.Inflate(inflates[i]), radius + inflates[i]);
            dc.StrokeRoundRect(in rr, new Paint(brush), new Stroke(thicknesses[i], StrokeCap.Butt, StrokeJoin.Round, 4f, null, 0f));
        }
    }

    private void RenderHudCorners(DrawingContext dc, Rect rect, Color primary)
    {
        var alpha = IsTargetFocused || IsAgentWorking ? 0.82f : 0.48f;
        var color = primary.WithAlpha(alpha);
        var stroke = new Stroke(1.5f, StrokeCap.Round, StrokeJoin.Round, 4f, null, 0f);
        const float pad = 4f;
        const float len = 10f;

        var left = rect.Left - pad;
        var top = rect.Top - pad;
        var right = rect.Right + pad;
        var bottom = rect.Bottom + pad;

        dc.DrawLine(new Point(left, top + len), new Point(left, top), color, stroke);
        dc.DrawLine(new Point(left, top), new Point(left + len, top), color, stroke);

        dc.DrawLine(new Point(right - len, top), new Point(right, top), color, stroke);
        dc.DrawLine(new Point(right, top), new Point(right, top + len), color, stroke);

        dc.DrawLine(new Point(left, bottom - len), new Point(left, bottom), color, stroke);
        dc.DrawLine(new Point(left, bottom), new Point(left + len, bottom), color, stroke);

        dc.DrawLine(new Point(right - len, bottom), new Point(right, bottom), color, stroke);
        dc.DrawLine(new Point(right, bottom), new Point(right, bottom - len), color, stroke);
    }

    private static Color[] ResolveColors(IReadOnlyList<string>? hexes, string? accentHex)
    {
        var list = new List<Color>();
        if (hexes is not null)
        {
            foreach (var h in hexes)
            {
                if (ThemeColor.TryParse(h, out var tc))
                {
                    list.Add(Color.FromRgb(tc.R, tc.G, tc.B));
                }
            }
        }

        if (list.Count == 0 && ThemeColor.TryParse(accentHex, out var acc))
        {
            list.Add(Color.FromRgb(acc.R, acc.G, acc.B));
        }

        if (list.Count == 0)
        {
            list.Add(Color.FromRgb(0x22, 0xD3, 0xEE));
            list.Add(Color.FromRgb(0x38, 0xBD, 0xF8));
            list.Add(Color.FromRgb(0x81, 0x8C, 0xF8));
        }

        return [.. list];
    }
}
