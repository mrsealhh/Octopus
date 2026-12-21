using AwAUI;
using AwAUI.Graphics;
using AwAUI.UI;

namespace Octopus.App.Common.Icons;

/// <summary>
/// Draws a <see cref="PixelIcon"/> in one solid color on a <see cref="DrawingSurface"/> with crisp aliased edges.
/// Pixels are drawn at whole device-independent multiples when the surface is at least 24 px, centered; below 24 px
/// they scale smoothly to fit.
/// </summary>
public sealed class PixelIconView : Component
{
    private readonly Action<DrawingSurfacePaintContext> _draw;

    public PixelIconView()
    {
        _draw = DrawCore;
    }

    public PixelIcon? Icon { get; set; }

    public double Size { get; set; } = PixelIcon.Size;

    public Color? Foreground { get; set; }

    public ClassValue Class { get; set; }

    protected override Node Build()
    {
        var side = (float)Math.Max(0, Size);
        var paintVersion = HashCode.Combine(Icon?.Id, Foreground, side);
        return new DrawingSurface(_draw)
        {
            Width = side,
            Height = side,
            PaintVersion = paintVersion,
            Class = Class.IsEmpty ? (ClassValue)"octopus-icon-inline" : (ClassValue)("octopus-icon-inline " + Class),
        };
    }

    protected override bool PropsEqual(Component other) =>
        other is PixelIconView o
        && ReferenceEquals(o.Icon, Icon)
        && o.Size.Equals(Size)
        && o.Foreground == Foreground
        && o.Class == Class;

    protected override void AdoptProps(Component other)
    {
        var o = (PixelIconView)other;
        Icon = o.Icon;
        Size = o.Size;
        Foreground = o.Foreground;
        Class = o.Class;
    }

    private void DrawCore(DrawingSurfacePaintContext ctx)
    {
        if (Icon is not { } icon)
        {
            return;
        }

        var box = ctx.ContentBox;
        if (box.Width <= 0 || box.Height <= 0)
        {
            return;
        }

        var color = Foreground ?? ctx.Style.Color.Resolve(Color.White);
        var paint = new Paint(color, antiAlias: false);

        var side = Math.Min(box.Width, box.Height);
        var unit = side / PixelIcon.Size;
        if (unit >= 1f)
        {
            unit = MathF.Floor(unit);
        }

        var x0 = box.X + MathF.Round((box.Width - unit * PixelIcon.Size) / 2f);
        var y0 = box.Y + MathF.Round((box.Height - unit * PixelIcon.Size) / 2f);
        foreach (var r in icon.Rects)
        {
            var rect = new Rect(x0 + r.X * unit, y0 + r.Y * unit, r.Width * unit, r.Height * unit);
            ctx.DrawingContext.FillRect(rect, paint);
        }
    }
}
