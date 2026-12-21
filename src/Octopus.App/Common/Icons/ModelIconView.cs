using AwA.Arc;
using AwAUI;
using AwAUI.Svg;
using AwAUI.UI;

namespace Octopus.App.Common.Icons;

/// <summary>
/// Renders a LobeHub AI model/provider icon directly onto a <see cref="DrawingSurface"/>. When
/// <see cref="IconKey"/> is null or unknown, renders the neutral Lucide sparkles glyph in <c>currentColor</c>.
/// </summary>
public sealed class ModelIconView : Component
{
    private static readonly SvgDocument FallbackSparkles = SvgDocument.Parse(
        """
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none">
            <path d="M 11.017 2.814 A 1 1 0 0 1 12.983 2.814 L 14.034 6.071 A 2 2 0 0 0 15.929 7.966 L 19.186 9.017 A 1 1 0 0 1 19.186 10.983 L 15.929 12.034 A 2 2 0 0 0 14.034 13.929 L 12.983 17.186 A 1 1 0 0 1 11.017 17.186 L 9.966 13.929 A 2 2 0 0 0 8.071 12.034 L 4.814 10.983 A 1 1 0 0 1 4.814 9.017 L 8.071 7.966 A 2 2 0 0 0 9.966 6.071 Z" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" />
            <path d="M 20 2 V 6 M 22 4 H 18" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" />
            <path d="M 4 17 A 1 1 0 1 0 4 19 A 1 1 0 1 0 4 17 Z" fill="currentColor" />
        </svg>
        """);

    private readonly Action<DrawingSurfacePaintContext> _draw;
    private bool _isDark;

    public ModelIconView()
    {
        _draw = DrawCore;
    }

    public string? IconKey { get; set; }

    public double Size { get; set; } = 14;

    public ClassValue Class { get; set; }

    protected override Node Build()
    {
        _isDark = ArcThemeManager.Appearance == ArcAppearance.Dark;
        var side = (float)Math.Max(0, Size);
        var paintVersion = HashCode.Combine(IconKey, _isDark, side);

        return new DrawingSurface(_draw)
        {
            Width = side,
            Height = side,
            PaintVersion = paintVersion,
            Class = Class.IsEmpty ? (ClassValue)"octopus-icon-inline" : (ClassValue)("octopus-icon-inline " + Class),
        };
    }

    protected override bool PropsEqual(Component other) =>
        other is ModelIconView o
        && string.Equals(o.IconKey, IconKey, StringComparison.Ordinal)
        && o.Size.Equals(Size)
        && o.Class == Class;

    protected override void AdoptProps(Component other)
    {
        var o = (ModelIconView)other;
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

        var fallback = _isDark ? Color.FromRgb(0xB4, 0xB4, 0xB4) : Color.FromRgb(0x58, 0x58, 0x58);
        var currentColor = ctx.Style.Color.Resolve(fallback);
        var doc = ModelIconStore.Instance.Get(IconKey)?.Document ?? FallbackSparkles;
        doc.Draw(ctx.DrawingContext, box, new SvgRenderOptions { CurrentColor = currentColor });
    }
}
