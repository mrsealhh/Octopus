using AwA.Arc;
using AwAUI;
using AwAUI.Svg;
using AwAUI.UI;

namespace Octopus.App.Common.Icons;

/// <summary>
/// Renders a VS Code style colored file or folder icon directly onto a <see cref="DrawingSurface"/> with zero
/// child visual nodes so virtualized tree and list rows recycle smoothly.
/// </summary>
public sealed class FileIconView : Component
{
    private readonly Action<DrawingSurfacePaintContext> _draw;
    private bool _isLight;

    public FileIconView()
    {
        _draw = DrawCore;
    }

    public string? IconKey { get; set; }

    public double Size { get; set; } = 16;

    public ClassValue Class { get; set; }

    protected override Node Build()
    {
        _isLight = ArcThemeManager.Appearance == ArcAppearance.Light;
        var side = (float)Math.Max(0, Size);
        var paintVersion = HashCode.Combine(IconKey, _isLight, side);

        return new DrawingSurface(_draw)
        {
            Width = side,
            Height = side,
            PaintVersion = paintVersion,
            Class = Class.IsEmpty ? (ClassValue)"octopus-icon-inline" : (ClassValue)("octopus-icon-inline " + Class),
        };
    }

    protected override bool PropsEqual(Component other) =>
        other is FileIconView o
        && string.Equals(o.IconKey, IconKey, StringComparison.Ordinal)
        && o.Size.Equals(Size)
        && o.Class == Class;

    protected override void AdoptProps(Component other)
    {
        var o = (FileIconView)other;
        IconKey = o.IconKey;
        Size = o.Size;
        Class = o.Class;
    }

    private void DrawCore(DrawingSurfacePaintContext ctx)
    {
        var box = ctx.ContentBox;
        if (box.Width <= 0 || box.Height <= 0)
        {
            return;
        }

        var graphic = FileIconStore.Instance.Get(IconKey, _isLight);
        if (graphic is null)
        {
            return;
        }

        var fallback = _isLight ? Color.FromRgb(0x58, 0x58, 0x58) : Color.FromRgb(0xB4, 0xB4, 0xB4);
        var currentColor = ctx.Style.Color.Resolve(fallback);
        graphic.Document.Draw(ctx.DrawingContext, box, new SvgRenderOptions { CurrentColor = currentColor });
    }
}
