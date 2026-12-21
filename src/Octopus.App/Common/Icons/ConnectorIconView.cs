using System.Globalization;
using AwA.Arc;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Svg;
using AwAUI.UI;

namespace Octopus.App.Common.Icons;

/// <summary>
/// Renders a product brand logo for a Bot connector inside a crisp rounded tile via <see cref="DrawingSurface"/>,
/// or falls back to a colored letter badge for custom URL connectors or unknown app ids.
/// </summary>
public sealed class ConnectorIconView : Component
{
    private static readonly Color DefaultFallbackColor = Color.Parse("#5B5BD6");
    private static readonly Color DefaultLightTile = Color.Parse("#FFFFFF");
    private static readonly Color DefaultDarkTile = Color.Parse("#232328");
    private static readonly Color DefaultLightBorder = Color.Parse("#E4E4E7");
    private static readonly Color DefaultDarkBorder = Color.Parse("#32323A");
    private static readonly Stroke TileBorderStroke = new(1f);

    private readonly Action<DrawingSurfacePaintContext> _draw;
    private bool _isDark;

    public ConnectorIconView()
    {
        _draw = DrawBrandTile;
    }

    public string? AppId { get; set; }

    public double Size { get; set; } = 32;

    public double CornerRadius { get; set; } = 8;

    public double IconPadding { get; set; } = 6;

    public Color? TileBackground { get; set; }

    public Color? TileBorderColor { get; set; }

    public string? FallbackText { get; set; }

    public Color? FallbackColor { get; set; }

    public ClassValue Class { get; set; }

    protected override Node Build()
    {
        _isDark = ArcThemeManager.Appearance == ArcAppearance.Dark;
        var side = Math.Max(0, Size);
        var graphic = ConnectorIconStore.Instance.Get(AppId);
        if (graphic is null)
        {
            return BuildFallbackBadge(side);
        }

        var paintVersion = HashCode.Combine(
            AppId,
            _isDark,
            side,
            CornerRadius,
            IconPadding,
            TileBackground,
            TileBorderColor);

        return new DrawingSurface(_draw)
        {
            Width = (float)side,
            Height = (float)side,
            PaintVersion = paintVersion,
            Class = Class.IsEmpty ? (ClassValue)"octopus-icon-inline" : (ClassValue)("octopus-icon-inline " + Class),
        };
    }

    protected override bool PropsEqual(Component other) =>
        other is ConnectorIconView o
        && string.Equals(o.AppId, AppId, StringComparison.Ordinal)
        && o.Size.Equals(Size)
        && o.CornerRadius.Equals(CornerRadius)
        && o.IconPadding.Equals(IconPadding)
        && o.TileBackground == TileBackground
        && o.TileBorderColor == TileBorderColor
        && string.Equals(o.FallbackText, FallbackText, StringComparison.Ordinal)
        && o.FallbackColor == FallbackColor
        && o.Class == Class;

    protected override void AdoptProps(Component other)
    {
        var o = (ConnectorIconView)other;
        AppId = o.AppId;
        Size = o.Size;
        CornerRadius = o.CornerRadius;
        IconPadding = o.IconPadding;
        TileBackground = o.TileBackground;
        TileBorderColor = o.TileBorderColor;
        FallbackText = o.FallbackText;
        FallbackColor = o.FallbackColor;
        Class = o.Class;
    }

    private void DrawBrandTile(DrawingSurfacePaintContext ctx)
    {
        var box = ctx.ContentBox;
        if (box.Width <= 0 || box.Height <= 0)
        {
            return;
        }

        var graphic = ConnectorIconStore.Instance.Get(AppId);
        if (graphic is null)
        {
            return;
        }

        var radius = (float)Math.Clamp(CornerRadius, 0, Math.Min(box.Width, box.Height) / 2.0);
        var bg = TileBackground ?? (_isDark ? DefaultDarkTile : DefaultLightTile);
        var border = TileBorderColor ?? (_isDark ? DefaultDarkBorder : DefaultLightBorder);

        var tileRect = new Rect(box.X + 0.5f, box.Y + 0.5f, Math.Max(0f, box.Width - 1f), Math.Max(0f, box.Height - 1f));
        var roundRect = new RoundRect(tileRect, radius);
        ctx.DrawingContext.FillRoundRect(roundRect, bg);
        ctx.DrawingContext.StrokeRoundRect(roundRect, border, TileBorderStroke);

        var pad = (float)Math.Clamp(IconPadding, 0, Math.Min(box.Width, box.Height) * 0.4);
        var innerW = Math.Max(1f, box.Width - pad * 2f);
        var innerH = Math.Max(1f, box.Height - pad * 2f);
        var innerRect = new Rect(box.X + pad, box.Y + pad, innerW, innerH);

        var fallbackFg = _isDark ? Color.White : Color.Black;
        var currentColor = ctx.Style.Color.Resolve(fallbackFg);
        graphic.Document.Draw(ctx.DrawingContext, innerRect, new SvgRenderOptions { CurrentColor = currentColor });
    }

    private Node BuildFallbackBadge(double side)
    {
        var radius = Math.Clamp(CornerRadius, 0, side / 2.0);
        var label = string.IsNullOrWhiteSpace(FallbackText) ? "URL" : FallbackText.Trim();
        var fontSize = Math.Max(9, Math.Round(side * (label.Length > 2 ? 0.30 : 0.36)));
        var bgHex = Appearance.AwThemeChoices.ToCssHex(FallbackColor ?? DefaultFallbackColor);

        var badge = new Div
        {
            Class = Class.IsEmpty ? (ClassValue)"octopus-agent-tile" : (ClassValue)("octopus-agent-tile " + Class),
            Style = $"width:{Px(side)};height:{Px(side)};border-radius:{Px(radius)};background-color:{bgHex};font-size:{Px(fontSize)};",
            Children = [new Text(label)],
        };
        badge.Attributes["data-connector-icon"] = "fallback";
        badge.Attributes["aria-hidden"] = "true";
        return badge;
    }

    private static string Px(double value) =>
        value.ToString("0.##", CultureInfo.InvariantCulture) + "px";
}
