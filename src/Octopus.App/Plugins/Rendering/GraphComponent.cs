using System.Globalization;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using TKCode.Arc;
using TKCode.Arc.DesignTokens;
using static Octopus.App.Plugins.Rendering.UiProps;

namespace Octopus.App.Plugins.Rendering;

internal enum GraphTone
{
    Neutral,
    Accent,
    Success,
    Warning,
    Danger,
}

internal sealed record GraphNode(
    string Id,
    string Title,
    string? Subtitle,
    double X,
    double Y,
    double Width,
    double Height,
    string Kind,
    GraphTone Color,
    bool Selected,
    string? Tooltip);

internal sealed record GraphEdge(
    string From,
    string To,
    string? Label,
    bool Dashed,
    GraphTone Color);

/// <summary>
/// The parsed, defensive form of a <c>Graph</c> node tree: the first 500 valid nodes (unique ids, finite positions
/// and clamped sizes) and the first 2000 valid edges that reference two known distinct nodes. Missing or malformed
/// fields never throw; they fall back to defaults or are skipped.
/// </summary>
internal sealed class GraphModel
{
    public const int MaxNodes = 500;
    public const int MaxEdges = 2000;
    public const double DefaultNodeWidth = 200;
    public const double DefaultNodeHeight = 56;
    public const double MinNodeWidth = 80;
    public const double MaxNodeWidth = 600;
    public const double MinNodeHeight = 32;
    public const double MaxNodeHeight = 240;
    public const double MaxCoordinate = 100_000;

    public static readonly GraphModel Empty = new([], [], 0, 0);

    private GraphModel(IReadOnlyList<GraphNode> nodes, IReadOnlyList<GraphEdge> edges, double contentWidth, double contentHeight)
    {
        Nodes = nodes;
        Edges = edges;
        ContentWidth = contentWidth;
        ContentHeight = contentHeight;
    }

    public IReadOnlyList<GraphNode> Nodes { get; }
    public IReadOnlyList<GraphEdge> Edges { get; }
    public double ContentWidth { get; }
    public double ContentHeight { get; }

    public static GraphModel Parse(JsonObject? props)
    {
        if (props is null) return Empty;
        List<GraphNode> nodes = [];
        Dictionary<string, GraphNode> byId = [with(StringComparer.Ordinal)];
        var maxX = 0d;
        var maxY = 0d;

        var rawNodes = Arr(props, "nodes");
        if (rawNodes is not null)
        {
            var count = Math.Min(rawNodes.Count, MaxNodes);
            for (var i = 0; i < count; i++)
            {
                if (rawNodes[i] is not JsonObject item) continue;
                if (Str(item, "id") is not { } id || string.IsNullOrWhiteSpace(id)) continue;
                if (byId.ContainsKey(id)) continue;

                var x = Math.Clamp(FiniteNum(item, "x") ?? 0, 0, MaxCoordinate);
                var y = Math.Clamp(FiniteNum(item, "y") ?? 0, 0, MaxCoordinate);
                var width = Math.Clamp(FiniteNum(item, "width") ?? DefaultNodeWidth, MinNodeWidth, MaxNodeWidth);
                var height = Math.Clamp(FiniteNum(item, "height") ?? DefaultNodeHeight, MinNodeHeight, MaxNodeHeight);
                var kind = NormalizeKind(Str(item, "kind"));
                var color = ParseTone(Str(item, "color")) ?? ToneForKind(kind);
                var title = Str(item, "title");
                if (string.IsNullOrWhiteSpace(title)) title = id;
                var subtitle = Str(item, "subtitle");
                if (string.IsNullOrWhiteSpace(subtitle)) subtitle = null;
                var tooltip = Str(item, "tooltip");
                if (string.IsNullOrWhiteSpace(tooltip)) tooltip = null;

                var node = new GraphNode(
                    id,
                    title,
                    subtitle,
                    x,
                    y,
                    width,
                    height,
                    kind,
                    color,
                    Bool(item, "selected") == true,
                    tooltip);
                nodes.Add(node);
                byId[id] = node;
                maxX = Math.Max(maxX, x + width);
                maxY = Math.Max(maxY, y + height);
            }
        }

        List<GraphEdge> edges = [];
        var rawEdges = Arr(props, "edges");
        if (rawEdges is not null)
        {
            var count = Math.Min(rawEdges.Count, MaxEdges);
            for (var i = 0; i < count; i++)
            {
                if (rawEdges[i] is not JsonObject item) continue;
                if (Str(item, "from") is not { } from || Str(item, "to") is not { } to) continue;
                if (from.Length == 0 || to.Length == 0 || from == to) continue;
                if (!byId.ContainsKey(from) || !byId.ContainsKey(to)) continue;
                var label = Str(item, "label");
                if (string.IsNullOrWhiteSpace(label)) label = null;
                edges.Add(new GraphEdge(
                    from,
                    to,
                    label,
                    Bool(item, "dashed") == true,
                    ParseTone(Str(item, "color")) ?? GraphTone.Neutral));
            }
        }

        return new GraphModel(nodes, edges, maxX, maxY);
    }

    public GraphNode? Find(string? id)
    {
        if (id is null) return null;
        foreach (var node in Nodes)
        {
            if (string.Equals(node.Id, id, StringComparison.Ordinal)) return node;
        }
        return null;
    }

    private static double? FiniteNum(JsonObject props, string name)
    {
        var value = Num(props, name);
        return value is { } d && double.IsFinite(d) ? d : null;
    }

    private static string NormalizeKind(string? kind) => kind?.Trim().ToLowerInvariant() switch
    {
        "project" => "project",
        "trunk" => "trunk",
        "wave" => "wave",
        "worktree" => "worktree",
        "session" => "session",
        _ => "generic",
    };

    private static GraphTone ToneForKind(string kind) => kind switch
    {
        "project" => GraphTone.Accent,
        "trunk" => GraphTone.Neutral,
        "wave" => GraphTone.Warning,
        "worktree" => GraphTone.Success,
        "session" => GraphTone.Accent,
        _ => GraphTone.Neutral,
    };

    private static GraphTone? ParseTone(string? color) => color?.Trim().ToLowerInvariant() switch
    {
        "neutral" => GraphTone.Neutral,
        "accent" => GraphTone.Accent,
        "success" => GraphTone.Success,
        "warning" => GraphTone.Warning,
        "danger" => GraphTone.Danger,
        _ => null,
    };
}

/// <summary>
/// The <c>Graph</c> canvas: a scrollable node-link diagram sized to its content. Edges draw behind the rounded
/// node cards, node clicks fire <c>onNodeClick(id)</c>, and the viewport height comes from the <c>height</c> prop.
/// </summary>
internal sealed class GraphComponent : IUiComponent
{
    public const double DefaultHeight = 360;
    public const double MinHeight = 80;
    public const double MaxHeight = 2000;

    public bool OwnsHeight => true;

    private sealed record Parts(ScrollArea Scroll, Border Surface, GraphCanvasControl Canvas, TextBlock Hint);

    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);

    public Control Create(NodeState state, UiRenderer renderer)
    {
        var scroll = new ScrollArea
        {
            Orientation = ScrollAreaOrientation.Both,
            FadeLength = 0,
        };
        var canvas = new GraphCanvasControl();
        var surface = new Border
        {
            Background = Brushes.Transparent,
            Child = canvas,
        };
        string? pressedId = null;
        surface.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            pressedId = null;
            if (!e.GetCurrentPoint(surface).Properties.IsLeftButtonPressed) return;
            pressedId = canvas.HitNode(e.GetPosition(canvas));
        }, RoutingStrategies.Bubble);
        surface.AddHandler(InputElement.PointerReleasedEvent, (_, e) =>
        {
            var pressed = pressedId;
            pressedId = null;
            if (e.InitialPressMouseButton != MouseButton.Left || pressed is null) return;
            if (!string.Equals(canvas.HitNode(e.GetPosition(canvas)), pressed, StringComparison.Ordinal)) return;
            renderer.Fire(state, "onNodeClick", JsonValue.Create(pressed));
            e.Handled = true;
        }, RoutingStrategies.Bubble);
        surface.AddHandler(InputElement.PointerMovedEvent, (_, e) =>
        {
            var point = e.GetPosition(canvas);
            var id = canvas.HitNode(point);
            canvas.HoverId = id;
            var node = id is null ? null : canvas.Model.Find(id);
            ToolTip.SetTip(surface, node?.Tooltip);
            var cursor = id is not null && canvas.ShowHandCursor ? HandCursor : null;
            if (!ReferenceEquals(surface.Cursor, cursor)) surface.Cursor = cursor;
        }, RoutingStrategies.Bubble);
        surface.AddHandler(InputElement.PointerExitedEvent, (_, _) =>
        {
            canvas.HoverId = null;
            ToolTip.SetTip(surface, null);
            if (surface.Cursor is not null) surface.Cursor = null;
        }, RoutingStrategies.Bubble);

        var hint = new TextBlock
        {
            Text = "Graph is empty",
            Margin = new Thickness(14),
            VerticalAlignment = VerticalAlignment.Center,
        };
        state.Extra = new Parts(scroll, surface, canvas, hint);
        return scroll;
    }

    public void Update(Control control, NodeState state, UiRenderer renderer)
    {
        var parts = (Parts)state.Extra!;
        var p = state.Props;
        parts.Scroll.Height = Math.Clamp(Num(p, "height") ?? DefaultHeight, MinHeight, MaxHeight);

        var model = GraphModel.Parse(p);
        parts.Canvas.ShowHandCursor = UiRenderer.Handler(p, "onNodeClick") is not null;
        parts.Canvas.HoverId = null;
        ToolTip.SetTip(parts.Surface, null);
        parts.Canvas.Model = model;

        if (model.Nodes.Count == 0)
        {
            if (!ReferenceEquals(parts.Scroll.Content, parts.Hint)) parts.Scroll.Content = parts.Hint;
            UiRenderer.BindToken(state, parts.Hint, TextBlock.ForegroundProperty, ArcDesignTokenKind.TextMuted);
        }
        else if (!ReferenceEquals(parts.Scroll.Content, parts.Surface))
        {
            parts.Scroll.Content = parts.Surface;
        }
    }
}

/// <summary>The custom-drawn graph surface; layout size is the content extent, coordinates are logical pixels.</summary>
internal sealed class GraphCanvasControl : Control
{
    public const double CanvasPadding = 20;
    private const double MinContentWidth = 240;
    private const double MinContentHeight = 120;

    private GraphModel _model = GraphModel.Empty;
    private string? _hoverId;

    public GraphCanvasControl()
    {
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    public GraphModel Model
    {
        get => _model;
        set
        {
            _model = value ?? GraphModel.Empty;
            InvalidateMeasure();
            InvalidateVisual();
        }
    }

    public bool ShowHandCursor { get; set; }

    public string? HoverId
    {
        get => _hoverId;
        set
        {
            if (string.Equals(_hoverId, value, StringComparison.Ordinal)) return;
            _hoverId = value;
            InvalidateVisual();
        }
    }

    /// <summary>The topmost node containing <paramref name="point"/> in canvas coordinates, or null.</summary>
    public string? HitNode(Point point)
    {
        var nodes = _model.Nodes;
        for (var i = nodes.Count - 1; i >= 0; i--)
        {
            var node = nodes[i];
            if (new Rect(
                    node.X + CanvasPadding,
                    node.Y + CanvasPadding,
                    node.Width,
                    node.Height).Contains(point))
            {
                return node.Id;
            }
        }
        return null;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (_model.Nodes.Count == 0) return new Size(0, 0);
        return new Size(
            Math.Max(MinContentWidth, _model.ContentWidth + CanvasPadding * 2),
            Math.Max(MinContentHeight, _model.ContentHeight + CanvasPadding * 2));
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var model = _model;
        if (model.Nodes.Count == 0) return;

        var palette = Palette.Resolve(this);
        var typeface = Typeface.Default;
        var regular = typeface;
        var semibold = new Typeface(typeface.FontFamily, FontStyle.Normal, FontWeight.SemiBold);

        var rects = new Dictionary<string, Rect>(model.Nodes.Count, StringComparer.Ordinal);
        foreach (var node in model.Nodes)
        {
            rects[node.Id] = new Rect(
                node.X + CanvasPadding,
                node.Y + CanvasPadding,
                node.Width,
                node.Height);
        }

        // Edges (lines, arrowheads and labels) stay behind the node cards.
        foreach (var edge in model.Edges)
        {
            if (!rects.TryGetValue(edge.From, out var fromRect)) continue;
            if (!rects.TryGetValue(edge.To, out var toRect)) continue;
            var fromCenter = fromRect.Center;
            var toCenter = toRect.Center;
            var start = BoundaryPoint(fromRect, toCenter);
            var end = BoundaryPoint(toRect, fromCenter);
            var color = palette.Tone(edge.Color);
            if (edge.Color == GraphTone.Neutral) color = Blend(palette.Border, palette.Muted, 0.55);
            var lineColor = WithAlpha(color, 215);
            var brush = new SolidColorBrush(lineColor);
            IPen pen = edge.Dashed
                ? new Pen(brush, 1.6, new DashStyle([4, 3], 0))
                : new Pen(brush, 1.6);
            context.DrawLine(pen, start, end);
            DrawArrow(context, end, start, color);
        }

        foreach (var edge in model.Edges)
        {
            if (edge.Label is null) continue;
            if (!rects.TryGetValue(edge.From, out var fromRect)) continue;
            if (!rects.TryGetValue(edge.To, out var toRect)) continue;
            var fromCenter = fromRect.Center;
            var toCenter = toRect.Center;
            var start = BoundaryPoint(fromRect, toCenter);
            var end = BoundaryPoint(toRect, fromCenter);
            var mid = new Point((start.X + end.X) / 2, (start.Y + end.Y) / 2);
            var text = FormattedTextFor(edge.Label, regular, 10, palette.Foreground, 160);
            var textWidth = Math.Clamp(text.WidthIncludingTrailingWhitespace, 8, 160);
            var pillWidth = textWidth + 10;
            var pillHeight = text.Height + 4;
            var pill = new Rect(mid.X - pillWidth / 2, mid.Y - pillHeight / 2, pillWidth, pillHeight);
            var tone = palette.Tone(edge.Color);
            if (edge.Color == GraphTone.Neutral) tone = palette.Border;
            context.DrawRectangle(
                new SolidColorBrush(WithAlpha(palette.Surface, 240)),
                new Pen(new SolidColorBrush(WithAlpha(tone, 150)), 1),
                pill,
                pillHeight / 2,
                pillHeight / 2);
            context.DrawText(text, new Point(pill.X + 5, pill.Y + 2));
        }

        foreach (var node in model.Nodes)
        {
            if (!rects.TryGetValue(node.Id, out var rect)) continue;
            DrawNode(context, node, rect, palette, regular, semibold);
        }
    }

    private void DrawNode(
        DrawingContext context,
        GraphNode node,
        Rect rect,
        Palette palette,
        Typeface regular,
        Typeface semibold)
    {
        var tone = palette.Tone(node.Color);
        var hovered = string.Equals(_hoverId, node.Id, StringComparison.Ordinal);
        var selected = node.Selected;
        var radius = Math.Min(10, Math.Min(rect.Width, rect.Height) / 4);

        if (selected)
        {
            var halo = new Rect(rect.X - 3, rect.Y - 3, rect.Width + 6, rect.Height + 6);
            context.DrawRectangle(
                new SolidColorBrush(WithAlpha(palette.Accent, 55)),
                null,
                halo,
                radius + 2,
                radius + 2);
        }

        var fillColor = Blend(palette.Surface, tone, selected ? 0.16 : 0.06);
        var borderColor = selected
            ? palette.Accent
            : hovered
                ? Blend(palette.Accent, tone, 0.35)
                : Blend(palette.Border, tone, 0.35);
        var borderThickness = selected ? 2.0 : hovered ? 1.6 : 1.0;
        context.DrawRectangle(
            new SolidColorBrush(WithAlpha(fillColor, 255)),
            new Pen(new SolidColorBrush(borderColor), borderThickness),
            rect,
            radius,
            radius);

        // Tone stripe on the left edge.
        var stripeHeight = Math.Max(8, rect.Height - 16);
        context.DrawRectangle(
            new SolidColorBrush(tone),
            null,
            new Rect(rect.X + 5, rect.Y + (rect.Height - stripeHeight) / 2, 3.5, stripeHeight),
            1.75,
            1.75);

        var textLeft = rect.X + 16;
        var innerWidth = Math.Max(8, rect.Width - 16 - 10);
        var title = FormattedTextFor(node.Title, semibold, 12.5, palette.Foreground, innerWidth);
        var titleHeight = title.Height;
        if (node.Subtitle is { } subtitleText)
        {
            var subtitle = FormattedTextFor(subtitleText, regular, 10.5, palette.Muted, innerWidth);
            var gap = 2.0;
            var total = titleHeight + gap + subtitle.Height;
            if (total <= rect.Height - 8)
            {
                var top = rect.Y + (rect.Height - total) / 2;
                context.DrawText(title, new Point(textLeft, top));
                context.DrawText(subtitle, new Point(textLeft, top + titleHeight + gap));
                return;
            }
        }
        context.DrawText(title, new Point(textLeft, rect.Y + (rect.Height - titleHeight) / 2));
    }

    private static FormattedText FormattedTextFor(
        string text,
        Typeface typeface,
        double fontSize,
        Color color,
        double maxWidth) => new(
            text,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            typeface,
            fontSize,
            new SolidColorBrush(color))
        {
            MaxTextWidth = Math.Max(1, maxWidth),
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis,
        };

    private static Point BoundaryPoint(Rect rect, Point toward)
    {
        var cx = rect.X + rect.Width / 2;
        var cy = rect.Y + rect.Height / 2;
        var dx = toward.X - cx;
        var dy = toward.Y - cy;
        if (Math.Abs(dx) < 1e-6 && Math.Abs(dy) < 1e-6) return new Point(cx, cy);
        var sx = Math.Abs(dx) < 1e-6 ? double.PositiveInfinity : (rect.Width / 2) / Math.Abs(dx);
        var sy = Math.Abs(dy) < 1e-6 ? double.PositiveInfinity : (rect.Height / 2) / Math.Abs(dy);
        var scale = Math.Min(sx, sy);
        if (!double.IsFinite(scale)) return new Point(cx, cy);
        return new Point(cx + dx * scale, cy + dy * scale);
    }

    private static void DrawArrow(DrawingContext context, Point tip, Point from, Color color)
    {
        var dx = tip.X - from.X;
        var dy = tip.Y - from.Y;
        var length = Math.Sqrt(dx * dx + dy * dy);
        if (length < 1e-6) return;
        var ux = dx / length;
        var uy = dy / length;
        const double size = 8;
        const double half = size * 0.45;
        var baseX = tip.X - ux * size;
        var baseY = tip.Y - uy * size;
        var p1 = new Point(baseX - uy * half, baseY + ux * half);
        var p2 = new Point(baseX + uy * half, baseY - ux * half);
        var geometry = new StreamGeometry();
        using (var stream = geometry.Open())
        {
            stream.BeginFigure(tip, true);
            stream.LineTo(p1);
            stream.LineTo(p2);
            stream.EndFigure(true);
        }
        context.DrawGeometry(new SolidColorBrush(WithAlpha(color, 235)), null, geometry);
    }

    private static Color WithAlpha(Color color, byte alpha) => Color.FromArgb(alpha, color.R, color.G, color.B);

    private static Color Blend(Color from, Color to, double amount)
    {
        var t = Math.Clamp(amount, 0, 1);
        return Color.FromArgb(
            (byte)Math.Round(from.A + (to.A - from.A) * t),
            (byte)Math.Round(from.R + (to.R - from.R) * t),
            (byte)Math.Round(from.G + (to.G - from.G) * t),
            (byte)Math.Round(from.B + (to.B - from.B) * t));
    }

    private sealed class Palette
    {
        public Color Foreground { get; private init; }
        public Color Muted { get; private init; }
        public Color Surface { get; private init; }
        public Color Border { get; private init; }
        public Color Accent { get; private init; }
        public Color Success { get; private init; }
        public Color Warning { get; private init; }
        public Color Danger { get; private init; }

        public static Palette Resolve(Control control) => new()
        {
            Foreground = TelemetryChartHelpers.ResolveTokenColor(control, ArcDesignTokenKind.Foreground, Color.Parse("#1F2937")),
            Muted = TelemetryChartHelpers.ResolveTokenColor(control, ArcDesignTokenKind.TextMuted, Color.Parse("#6B7280")),
            Surface = TelemetryChartHelpers.ResolveTokenColor(control, ArcDesignTokenKind.SurfaceRaised, Color.Parse("#FFFFFF")),
            Border = TelemetryChartHelpers.ResolveTokenColor(control, ArcDesignTokenKind.Border, Color.Parse("#D1D5DB")),
            Accent = TelemetryChartHelpers.ResolveTokenColor(control, ArcDesignTokenKind.Accent, Color.Parse("#3B82F6")),
            Success = TelemetryChartHelpers.ResolveTokenColor(control, ArcDesignTokenKind.Success, Color.Parse("#10B981")),
            Warning = TelemetryChartHelpers.ResolveTokenColor(control, ArcDesignTokenKind.Warning, Color.Parse("#F59E0B")),
            Danger = TelemetryChartHelpers.ResolveTokenColor(control, ArcDesignTokenKind.Danger, Color.Parse("#EF4444")),
        };

        public Color Tone(GraphTone tone) => tone switch
        {
            GraphTone.Accent => Accent,
            GraphTone.Success => Success,
            GraphTone.Warning => Warning,
            GraphTone.Danger => Danger,
            _ => Muted,
        };
    }
}
