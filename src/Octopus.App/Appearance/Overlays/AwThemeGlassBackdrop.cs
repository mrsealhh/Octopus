using System.Collections.Concurrent;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.UI;

namespace Octopus.App.Appearance.Overlays;

/// <summary>
/// Renders real-time Apple Liquid Glass frosted blur (<see cref="DrawingContext.DrawBackdrop"/> with
/// subtle vibrancy saturation boost) plus a luminous top-to-bottom glass surface sheen.
/// Does zero work when no glass theme is active. 1:1 AwAUI counterpart of <c>ThemeGlassBackdrop</c>.
/// </summary>
public sealed class AwThemeGlassBackdrop : Component
{
    private static readonly ConcurrentDictionary<int, Filter> BlurFilters = new();
    private readonly Action<DrawingSurfacePaintContext> _draw;
    private int _version;

    public AwThemeGlassBackdrop()
    {
        _draw = DrawCore;
    }

    public double CornerRadius { get; set; } = 16.0;

    public double BlurSigma { get; set; } = 16.0;

    public double SheenOpacity { get; set; } = 1.0;

    public AwThemeEffectsState? EffectsState { get; set; }

    public ClassValue Class { get; set; }

    private AwThemeEffectsState State => EffectsState ?? AwThemeEffectsState.Current;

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
        if (State.Glass is null)
        {
            var placeholder = new Div { Style = "display: none;" };
            placeholder.Attributes["data-overlay"] = "glass-backdrop";
            placeholder.Attributes["aria-hidden"] = "true";
            return placeholder;
        }

        var paintVersion = HashCode.Combine(
            _version,
            CornerRadius,
            BlurSigma,
            SheenOpacity,
            true,
            State.IsDark,
            State.IsWindowActive,
            State.IsReduceTransparencyEnabled);

        var surface = new DrawingSurface(_draw)
        {
            PaintVersion = paintVersion,
            ClipToBounds = true,
            Class = Class.IsEmpty ? (ClassValue)"octopus-overlay-layer" : (ClassValue)("octopus-overlay-layer " + Class),
        };
        surface.Attributes["data-overlay"] = "glass-backdrop";
        surface.Attributes["aria-hidden"] = "true";
        return surface;
    }

    protected override bool PropsEqual(Component other) =>
        other is AwThemeGlassBackdrop o
        && o.CornerRadius.Equals(CornerRadius)
        && o.BlurSigma.Equals(BlurSigma)
        && o.SheenOpacity.Equals(SheenOpacity)
        && ReferenceEquals(o.EffectsState, EffectsState)
        && o.Class == Class;

    protected override void AdoptProps(Component other)
    {
        var o = (AwThemeGlassBackdrop)other;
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
        BlurSigma = o.BlurSigma;
        SheenOpacity = o.SheenOpacity;
        Class = o.Class;
    }

    private void DrawCore(DrawingSurfacePaintContext ctx)
    {
        var state = State;
        if (state.Glass is null)
        {
            return;
        }

        var box = ctx.ContentBox;
        if (box.Width < 6f || box.Height < 6f)
        {
            return;
        }

        var isDark = state.IsDark;
        var sigma = state.IsReduceTransparencyEnabled ? 0f : (float)Math.Clamp(BlurSigma, 0.0, 28.0);
        var radius = (float)Math.Clamp(CornerRadius, 0.0, Math.Min(box.Width, box.Height) * 0.5);
        var sheen = (float)Math.Clamp(SheenOpacity * (state.IsWindowActive ? 1.0 : 0.6), 0.0, 1.5);
        var rrect = new RoundRect(box, radius);

        var dc = ctx.DrawingContext;
        dc.Save();
        dc.ClipRoundRect(in rrect, antiAlias: true);

        if (sigma > 0.5f)
        {
            var filter = GetOrCreateBackdropFilter(sigma);
            dc.DrawBackdrop(in rrect, filter, 1f);
        }

        if (sheen > 0.01f)
        {
            var topAlpha = (byte)Math.Clamp((int)((isDark ? 18 : 88) * sheen), 0, isDark ? 72 : 175);
            var midAlpha = (byte)Math.Clamp((int)((isDark ? 3 : 18) * sheen), 0, isDark ? 32 : 96);
            var botAlpha = (byte)Math.Clamp((int)((isDark ? 12 : 46) * sheen), 0, isDark ? 56 : 130);

            ReadOnlySpan<GradientStop> stops =
            [
                new GradientStop(0f, Color.FromRgba(255, 255, 255, topAlpha)),
                new GradientStop(0.45f, Color.FromRgba(255, 255, 255, midAlpha)),
                new GradientStop(1f, Color.FromRgba(255, 255, 255, botAlpha)),
            ];
            var brush = new LinearGradientBrush(
                new Point(box.Left, box.Top),
                new Point(box.Left, box.Bottom),
                stops,
                SpreadMode.Pad,
                null);
            dc.FillRoundRect(in rrect, new Paint(brush));
        }

        dc.Restore();
    }

    private static Filter GetOrCreateBackdropFilter(float sigma)
    {
        var key = Math.Clamp((int)Math.Round(sigma * 2f), 2, 60);
        return BlurFilters.GetOrAdd(key, static k =>
        {
            var s = k / 2f;
            return FilterBuilder.Create(
            [
                FilterOperation.Blur(s),
                FilterOperation.Saturate(1.35f),
            ]);
        });
    }
}
