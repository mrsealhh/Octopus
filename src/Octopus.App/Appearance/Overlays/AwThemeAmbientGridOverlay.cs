using AwAUI;
using AwAUI.Graphics;
using AwAUI.UI;
using Octopus.Core.Plugins;
using Octopus.Plugins.Themes;

namespace Octopus.App.Appearance.Overlays;

/// <summary>
/// Renders declarative background layers behind the workspace:
/// sci-fi grid / dot matrix (<see cref="AmbientGridEffect"/>) and Apple Liquid Glass fallback atmospheric mesh,
/// subtle frost micro-grain, and inactive-window breathing veil (<see cref="GlassEffect"/>).
/// Zero cost when neither effect is enabled. 1:1 AwAUI counterpart of <c>ThemeAmbientGridOverlay</c>.
/// </summary>
public sealed class AwThemeAmbientGridOverlay : Component
{
    private static readonly Color FlatDarkColor = Color.FromRgb(0x14, 0x17, 0x20);
    private static readonly Color FlatLightColor = Color.FromRgb(0xE6, 0xEC, 0xF5);
    private static readonly Color VeilDarkColor = Color.FromRgba(20, 23, 32, 24);
    private static readonly Color VeilLightColor = Color.FromRgba(240, 244, 250, 32);

    private readonly Action<DrawingSurfacePaintContext> _draw;
    private int _version;

    public AwThemeAmbientGridOverlay()
    {
        _draw = DrawCore;
    }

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

    private bool IsEffectActive() =>
        State.Effects is { } fx && (fx.Glass is not null || fx.AmbientGrid is { Opacity: > 0.001 });

    protected override Node Build()
    {
        if (!IsEffectActive())
        {
            var placeholder = new Div { Style = "display: none;" };
            placeholder.Attributes["data-overlay"] = "ambient-grid";
            placeholder.Attributes["aria-hidden"] = "true";
            return placeholder;
        }

        var paintVersion = HashCode.Combine(
            _version,
            State.Effects,
            State.AccentHex,
            State.IsDark,
            State.IsWindowActive,
            State.IsNativeGlassBackdropActive,
            State.IsReduceTransparencyEnabled);

        var surface = new DrawingSurface(_draw)
        {
            PaintVersion = paintVersion,
            ClipToBounds = true,
            Class = Class.IsEmpty ? (ClassValue)"octopus-overlay-layer" : (ClassValue)("octopus-overlay-layer " + Class),
        };
        surface.Attributes["data-overlay"] = "ambient-grid";
        surface.Attributes["aria-hidden"] = "true";
        return surface;
    }

    protected override bool PropsEqual(Component other) =>
        other is AwThemeAmbientGridOverlay o
        && ReferenceEquals(o.EffectsState, EffectsState)
        && o.Class == Class;

    protected override void AdoptProps(Component other)
    {
        var o = (AwThemeAmbientGridOverlay)other;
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

        Class = o.Class;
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

        if (fx.Glass is { } glass)
        {
            RenderGlassBackdrop(ctx.DrawingContext, box, glass, state);
        }

        var grid = fx.AmbientGrid;
        if (grid is null || grid.Opacity <= 0.001)
        {
            return;
        }

        byte tintR = 0x38;
        byte tintG = 0xBD;
        byte tintB = 0xF8;
        if (ThemeColor.TryParse(state.AccentHex, out var acc))
        {
            tintR = acc.R;
            tintG = acc.G;
            tintB = acc.B;
        }

        var alpha = (byte)Math.Clamp((int)Math.Round(255 * grid.Opacity), 1, 80);
        var color = Color.FromRgba(tintR, tintG, tintB, alpha);
        var dc = ctx.DrawingContext;

        if (string.Equals(grid.Pattern, "dots", StringComparison.OrdinalIgnoreCase))
        {
            const float step = 24f;
            var paint = new Paint(color, BlendMode.SrcOver, antiAlias: true);
            for (var y = box.Top + step * 0.5f; y < box.Bottom; y += step)
            {
                for (var x = box.Left + step * 0.5f; x < box.Right; x += step)
                {
                    dc.FillCircle(new Point(x, y), 1.0f, paint);
                }
            }

            return;
        }

        const float cell = 28f;
        var stroke = new Stroke(1.0f, StrokeCap.Butt, StrokeJoin.Miter, 4f, null, 0f);
        for (var x = box.Left + cell; x < box.Right; x += cell)
        {
            dc.DrawLine(new Point(x, box.Top), new Point(x, box.Bottom), color, stroke);
        }

        for (var y = box.Top + cell; y < box.Bottom; y += cell)
        {
            dc.DrawLine(new Point(box.Left, y), new Point(box.Right, y), color, stroke);
        }
    }

    private static void RenderGlassBackdrop(DrawingContext dc, Rect rect, GlassEffect glass, AwThemeEffectsState state)
    {
        var isDark = state.IsDark;
        var reduceTransparency = state.IsReduceTransparencyEnabled;
        var nativeBackdrop = state.IsNativeGlassBackdropActive;

        if (!nativeBackdrop)
        {
            if (reduceTransparency || !glass.FallbackMesh)
            {
                dc.FillRect(rect, isDark ? FlatDarkColor : FlatLightColor);
            }
            else
            {
                DrawAtmosphericMesh(dc, rect, isDark);
            }
        }

        if (glass.FrostNoiseOpacity > 0.001 && !reduceTransparency)
        {
            // Lightweight deterministic frost micro-dots avoiding heavy per-frame bitmap uploads.
            var alpha = (byte)Math.Clamp((int)Math.Round(glass.FrostNoiseOpacity * 255.0 * 0.5), 1, 20);
            var grainColor = isDark ? Color.FromRgba(255, 255, 255, alpha) : Color.FromRgba(15, 23, 42, alpha);
            const float stride = 16f;
            var seed = 0x5EED1234u;
            var maxDots = 384;
            var drawn = 0;
            for (var y = rect.Top + 4f; y < rect.Bottom && drawn < maxDots; y += stride)
            {
                for (var x = rect.Left + 4f; x < rect.Right && drawn < maxDots; x += stride)
                {
                    seed ^= seed << 13;
                    seed ^= seed >> 17;
                    seed ^= seed << 5;
                    var dx = (seed & 0xF) - 7.5f;
                    var dy = ((seed >> 4) & 0xF) - 7.5f;
                    dc.FillRect(new Rect(x + dx, y + dy, 1.2f, 1.2f), grainColor);
                    drawn++;
                }
            }
        }

        if (!state.IsWindowActive && nativeBackdrop && !reduceTransparency)
        {
            dc.FillRect(rect, isDark ? VeilDarkColor : VeilLightColor);
        }
    }

    private static void DrawAtmosphericMesh(DrawingContext dc, Rect rect, bool isDark)
    {
        ReadOnlySpan<GradientStop> baseStops = isDark
            ? [
                new GradientStop(0f, Color.FromRgb(0x0C, 0x15, 0x2B)),
                new GradientStop(0.52f, Color.FromRgb(0x14, 0x1E, 0x3B)),
                new GradientStop(1f, Color.FromRgb(0x0E, 0x14, 0x26)),
              ]
            : [
                new GradientStop(0f, Color.FromRgb(0xDC, 0xEC, 0xFD)),
                new GradientStop(0.52f, Color.FromRgb(0xE8, 0xEA, 0xFC)),
                new GradientStop(1f, Color.FromRgb(0xD8, 0xF0, 0xF8)),
              ];

        var baseBrush = new LinearGradientBrush(rect.TopLeft, rect.BottomRight, baseStops, SpreadMode.Pad, null);
        dc.FillRect(rect, new Paint(baseBrush));

        var maxDim = MathF.Max(rect.Width, rect.Height);
        if (isDark)
        {
            DrawMeshOrb(dc, rect, 0.18f, 0.16f, maxDim * 0.62f, Color.FromRgba(0x38, 0xBD, 0xF8, 72));
            DrawMeshOrb(dc, rect, 0.84f, 0.22f, maxDim * 0.56f, Color.FromRgba(0x81, 0x8C, 0xF8, 62));
            DrawMeshOrb(dc, rect, 0.50f, 0.90f, maxDim * 0.68f, Color.FromRgba(0x0E, 0xA5, 0xE9, 54));
        }
        else
        {
            DrawMeshOrb(dc, rect, 0.16f, 0.18f, maxDim * 0.62f, Color.FromRgba(0x7D, 0xD3, 0xFC, 95));
            DrawMeshOrb(dc, rect, 0.84f, 0.18f, maxDim * 0.58f, Color.FromRgba(0xC4, 0xB5, 0xFD, 88));
            DrawMeshOrb(dc, rect, 0.54f, 0.90f, maxDim * 0.66f, Color.FromRgba(0x67, 0xE8, 0xF9, 82));
        }
    }

    private static void DrawMeshOrb(DrawingContext dc, Rect rect, float nx, float ny, float radius, Color color)
    {
        var center = new Point(rect.X + rect.Width * nx, rect.Y + rect.Height * ny);
        ReadOnlySpan<GradientStop> stops =
        [
            new GradientStop(0f, color),
            new GradientStop(1f, color.WithAlpha(0f)),
        ];
        var brush = new RadialGradientBrush(center, radius, stops, SpreadMode.Pad, null);
        dc.FillRect(rect, new Paint(brush));
    }
}
