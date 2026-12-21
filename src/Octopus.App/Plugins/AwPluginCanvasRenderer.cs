using System.Globalization;
using System.Text.Json.Nodes;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Graphics.Text;
using AwAUI.Platform;
using AwAUI.Text;
using AwAUI.UI;
using Octopus.Plugins.Themes;
using static Octopus.App.Plugins.AwPluginUiProps;

namespace Octopus.App.Plugins;

/// <summary>
/// Declarative 2D vector canvas renderer for <c>ui.canvas</c> plugin nodes using native <see cref="AwAUI.Graphics"/>
/// (<see cref="DrawingContext"/>, <see cref="PathBuilder"/>, <see cref="Stroke"/>, <see cref="Paint"/>) and
/// <see cref="TextEngine"/>. Supports <c>clear</c>, <c>rect</c>, <c>fillRect</c>, <c>strokeRect</c>, <c>circle</c>,
/// <c>arc</c>, <c>line</c>, <c>polyline</c>, <c>polygon</c>, <c>path</c>, <c>linearGradientRect</c>,
/// <c>radialGlow</c>, and <c>text</c> ops.
/// </summary>
public static class AwPluginCanvasRenderer
{
    public const int MaxOps = 256;
    private const int MaxPathLength = 4096;
    private const int MaxPolylinePoints = 512;

    /// <summary>Compiles declarative canvas props into a live <see cref="DrawingSurface"/> node.</summary>
    public static DrawingSurface CreateSurface(
        JsonObject props,
        Action<string, JsonNode?>? fireEvent = null)
    {
        ArgumentNullException.ThrowIfNull(props);

        var width = (float)Math.Clamp(Num(props, "width") ?? 240.0, 16.0, 2000.0);
        var height = (float)Math.Clamp(Num(props, "height") ?? 120.0, 16.0, 2000.0);
        var relative = string.Equals(Str(props, "coords"), "relative", StringComparison.OrdinalIgnoreCase);
        var background = TryResolveColor(Str(props, "background"), 1f, out var bgColor) ? bgColor : (Color?)null;

        var rawOps = Arr(props, "ops") ?? Arr(props, "commands") ?? Arr(props, "drawOps");
        var compiled = CompileOps(rawOps);
        var paintVersion = ComputePaintVersion(width, height, relative, background, rawOps);

        var hasClick = fireEvent is not null && (Handler(props, "onClick") is not null || Str(props, "command") is not null);
        var hasHover = fireEvent is not null && Handler(props, "onHover") is not null;

        var surface = new DrawingSurface(ctx => PaintCanvas(ctx, compiled, relative, background))
        {
            Width = width,
            Height = height,
            PaintVersion = paintVersion,
            ClipToBounds = true,
            Style = hasClick ? "cursor: pointer;" : string.Empty,
        };

        surface.Attributes["data-plugin-type"] = "Canvas";
        surface.Attributes["data-canvas-ops"] = compiled.Count.ToString(CultureInfo.InvariantCulture);

        if (hasClick && fireEvent is not null)
        {
            surface.OnPointerDown = e =>
            {
                var button = e.Button switch
                {
                    PointerButtons.Right => "right",
                    PointerButtons.Middle => "middle",
                    _ => "left",
                };
                fireEvent("onClick", BuildPointerPayload(e, width, height, relative, button));
            };
        }

        if (hasHover && fireEvent is not null)
        {
            surface.OnPointerMove = e =>
                fireEvent("onHover", BuildPointerPayload(e, width, height, relative, button: null));
        }

        return surface;
    }

    /// <summary>Compiles a raw JSON draw-ops array into immutable drawing commands.</summary>
    internal static IReadOnlyList<CompiledCanvasOp> CompileOps(JsonArray? rawOps)
    {
        if (rawOps is null || rawOps.Count == 0)
        {
            return [];
        }

        var compiled = new List<CompiledCanvasOp>(Math.Min(rawOps.Count, MaxOps));
        foreach (var item in rawOps)
        {
            if (compiled.Count >= MaxOps)
            {
                break;
            }

            if (item is JsonObject obj && CompileOp(obj) is { } op)
            {
                compiled.Add(op);
            }
        }

        return compiled;
    }

    internal static void PaintCanvas(
        DrawingSurfacePaintContext ctx,
        IReadOnlyList<CompiledCanvasOp> ops,
        bool relative,
        Color? background)
    {
        var box = ctx.ContentBox;
        if (box.Width <= 0f || box.Height <= 0f)
        {
            return;
        }

        var dc = ctx.DrawingContext;
        dc.Save();
        dc.ClipRect(box);
        try
        {
            if (background is { } bg)
            {
                dc.FillRect(box, bg);
            }

            var sx = relative ? box.Width : 1f;
            var sy = relative ? box.Height : 1f;
            var sr = relative ? MathF.Min(box.Width, box.Height) : 1f;

            for (var i = 0; i < ops.Count; i++)
            {
                ops[i].Draw(dc, ctx.TextEngine, box, sx, sy, sr);
            }
        }
        finally
        {
            dc.Restore();
        }
    }

    private static int ComputePaintVersion(float width, float height, bool relative, Color? background, JsonArray? rawOps)
    {
        var hc = new HashCode();
        hc.Add(width);
        hc.Add(height);
        hc.Add(relative);
        hc.Add(background);
        hc.Add(rawOps?.ToJsonString() ?? string.Empty, StringComparer.Ordinal);
        return hc.ToHashCode();
    }

    private static JsonObject BuildPointerPayload(PointerEvent e, float fallbackW, float fallbackH, bool relative, string? button)
    {
        var rect = e.CurrentTarget?.GetBoundingClientRect() ?? default;
        var w = rect.Width > 1f ? rect.Width : MathF.Max(1f, fallbackW);
        var h = rect.Height > 1f ? rect.Height : MathF.Max(1f, fallbackH);
        var localX = rect.Width > 1f ? e.Position.X - rect.Left : e.Position.X;
        var localY = rect.Height > 1f ? e.Position.Y - rect.Top : e.Position.Y;
        var x = relative ? Math.Clamp(localX / w, 0.0, 1.0) : localX;
        var y = relative ? Math.Clamp(localY / h, 0.0, 1.0) : localY;

        var payload = new JsonObject
        {
            ["x"] = Math.Round(x, 4),
            ["y"] = Math.Round(y, 4),
            ["width"] = Math.Round(w, 2),
            ["height"] = Math.Round(h, 2),
        };
        if (button is not null)
        {
            payload["button"] = button;
        }

        return payload;
    }

    private static CompiledCanvasOp? CompileOp(JsonObject o)
    {
        var opacity = (float)Math.Clamp(Num(o, "opacity") ?? 1.0, 0.0, 1.0);
        if (opacity <= 0.001f)
        {
            return null;
        }

        var opName = (Str(o, "op") ?? Str(o, "type") ?? string.Empty).Trim();
        if (opName.Length == 0)
        {
            return null;
        }

        return opName.ToLowerInvariant() switch
        {
            "clear" => CompileClear(o, opacity),
            "rect" => CompileRect(o, opacity, forceFillOnly: false, forceStrokeOnly: false),
            "fillrect" => CompileRect(o, opacity, forceFillOnly: true, forceStrokeOnly: false),
            "strokerect" => CompileRect(o, opacity, forceFillOnly: false, forceStrokeOnly: true),
            "circle" => CompileCircle(o, opacity),
            "arc" => CompileArc(o, opacity),
            "line" => CompileLine(o, opacity),
            "polyline" => CompilePolyline(o, opacity, defaultClosed: false),
            "polygon" => CompilePolyline(o, opacity, defaultClosed: true),
            "path" => CompilePath(o, opacity),
            "lineargradientrect" => CompileLinearGradientRect(o, opacity),
            "radialglow" => CompileRadialGlow(o, opacity),
            "text" => CompileText(o, opacity),
            _ => null,
        };
    }

    private static CompiledCanvasOp CompileClear(JsonObject o, float opacity)
    {
        var color = TryResolveColor(Str(o, "color") ?? Str(o, "fill"), opacity, out var parsed)
            ? parsed
            : Color.FromRgba(0, 0, 0, 0);
        return new ClearOp(color);
    }

    private static CompiledCanvasOp? CompileRect(JsonObject o, float opacity, bool forceFillOnly, bool forceStrokeOnly)
    {
        var fillRaw = forceStrokeOnly ? null : (Str(o, "fill") ?? (forceFillOnly ? Str(o, "color") : null));
        var strokeRaw = forceFillOnly ? null : (Str(o, "stroke") ?? (forceStrokeOnly ? Str(o, "color") : null));
        var fill = TryResolveColor(fillRaw, opacity, out var fc) ? fc : (Color?)null;
        var stroke = TryResolveColor(strokeRaw, opacity, out var sc) ? sc : (Color?)null;
        if (fill is null && stroke is null)
        {
            return null;
        }

        var strokeWidth = ClampF(Num(o, "strokeWidth") ?? Num(o, "lineWidth"), 0.2f, 24f, 1f);
        return new RectOp(
            ClampCoord(Num(o, "x")),
            ClampCoord(Num(o, "y")),
            ClampF(Num(o, "width") ?? Num(o, "w"), 0f, 4000f, 0f),
            ClampF(Num(o, "height") ?? Num(o, "h"), 0f, 4000f, 0f),
            ClampF(Num(o, "radius") ?? Num(o, "r") ?? Num(o, "rx"), 0f, 200f, 0f),
            fill,
            stroke,
            strokeWidth);
    }

    private static CompiledCanvasOp? CompileCircle(JsonObject o, float opacity)
    {
        var fill = TryResolveColor(Str(o, "fill") ?? (Str(o, "stroke") is null ? Str(o, "color") : null), opacity, out var fc)
            ? fc
            : (Color?)null;
        var stroke = TryResolveColor(Str(o, "stroke"), opacity, out var sc) ? sc : (Color?)null;
        if (fill is null && stroke is null)
        {
            return null;
        }

        var strokeWidth = ClampF(Num(o, "strokeWidth") ?? Num(o, "lineWidth"), 0.2f, 24f, 1f);
        return new CircleOp(
            ClampCoord(Num(o, "x") ?? Num(o, "cx")),
            ClampCoord(Num(o, "y") ?? Num(o, "cy")),
            ClampF(Num(o, "radius") ?? Num(o, "r"), 0.25f, 2000f, 4f),
            fill,
            stroke,
            strokeWidth);
    }

    private static CompiledCanvasOp? CompileArc(JsonObject o, float opacity)
    {
        var fill = TryResolveColor(Str(o, "fill"), opacity, out var fc) ? fc : (Color?)null;
        var stroke = TryResolveColor(Str(o, "stroke") ?? Str(o, "color"), opacity, out var sc) ? sc : (Color?)null;
        if (fill is null && stroke is null)
        {
            return null;
        }

        var startDeg = (float)(Num(o, "startAngle") ?? 0.0);
        var sweepRaw = Num(o, "sweepAngle") ?? (Num(o, "endAngle") is { } endDeg ? endDeg - startDeg : 90.0);
        var sweepDeg = (float)Math.Clamp(sweepRaw, -359.9, 359.9);
        if (MathF.Abs(sweepDeg) < 0.01f)
        {
            return null;
        }

        var strokeWidth = ClampF(Num(o, "strokeWidth") ?? Num(o, "lineWidth"), 0.2f, 24f, 2f);
        return new ArcOp(
            ClampCoord(Num(o, "x") ?? Num(o, "cx")),
            ClampCoord(Num(o, "y") ?? Num(o, "cy")),
            ClampF(Num(o, "radius") ?? Num(o, "r"), 0.5f, 2000f, 16f),
            startDeg,
            sweepDeg,
            fill,
            stroke,
            strokeWidth);
    }

    private static CompiledCanvasOp? CompileLine(JsonObject o, float opacity)
    {
        if (!TryResolveColor(Str(o, "color") ?? Str(o, "stroke"), opacity, out var sc))
        {
            return null;
        }

        var strokeWidth = ClampF(Num(o, "strokeWidth") ?? Num(o, "lineWidth"), 0.2f, 24f, 1f);
        return new LineOp(
            ClampCoord(Num(o, "x1")),
            ClampCoord(Num(o, "y1")),
            ClampCoord(Num(o, "x2")),
            ClampCoord(Num(o, "y2")),
            sc,
            strokeWidth);
    }

    private static CompiledCanvasOp? CompilePolyline(JsonObject o, float opacity, bool defaultClosed)
    {
        if (Arr(o, "points") is not { Count: >= 2 } rawPoints)
        {
            return null;
        }

        var pts = new List<(float X, float Y)>(Math.Min(rawPoints.Count, MaxPolylinePoints));
        foreach (var entry in rawPoints)
        {
            if (pts.Count >= MaxPolylinePoints)
            {
                break;
            }

            if (entry is JsonObject obj)
            {
                pts.Add((ClampCoord(Num(obj, "x")), ClampCoord(Num(obj, "y"))));
            }
            else if (entry is JsonArray pair && pair.Count >= 2
                && TryReadDouble(pair[0], out var px)
                && TryReadDouble(pair[1], out var py))
            {
                pts.Add((ClampCoord(px), ClampCoord(py)));
            }
        }

        if (pts.Count < 2)
        {
            return null;
        }

        var closed = Bool(o, "closed") ?? defaultClosed;
        var fill = TryResolveColor(Str(o, "fill"), opacity, out var fc) ? fc : (Color?)null;
        var stroke = TryResolveColor(Str(o, "stroke") ?? Str(o, "color"), opacity, out var sc) ? sc : (Color?)null;
        if (fill is null && stroke is null)
        {
            return null;
        }

        var strokeWidth = ClampF(Num(o, "strokeWidth") ?? Num(o, "lineWidth"), 0.2f, 24f, 1.5f);
        return new PolylineOp(pts, closed, fill, stroke, strokeWidth);
    }

    private static CompiledCanvasOp? CompilePath(JsonObject o, float opacity)
    {
        var d = Str(o, "d");
        if (string.IsNullOrWhiteSpace(d) || d.Length > MaxPathLength)
        {
            return null;
        }

        var fill = TryResolveColor(Str(o, "fill"), opacity, out var fc) ? fc : (Color?)null;
        var stroke = TryResolveColor(Str(o, "stroke") ?? Str(o, "color"), opacity, out var sc) ? sc : (Color?)null;
        if (fill is null && stroke is null)
        {
            return null;
        }

        var strokeWidth = ClampF(Num(o, "strokeWidth") ?? Num(o, "lineWidth"), 0.2f, 24f, 1.5f);
        return new PathOp(d, fill, stroke, strokeWidth);
    }

    private static CompiledCanvasOp? CompileLinearGradientRect(JsonObject o, float opacity)
    {
        if (Arr(o, "stops") is not { Count: >= 2 } rawStops)
        {
            return null;
        }

        var stops = new List<GradientStop>(Math.Min(rawStops.Count, 8));
        foreach (var item in rawStops)
        {
            if (stops.Count >= 8)
            {
                break;
            }

            if (item is JsonObject s && TryResolveColor(Str(s, "color"), opacity, out var col))
            {
                var offset = ClampF(Num(s, "offset") ?? Num(s, "position"), 0f, 1f, stops.Count == 0 ? 0f : 1f);
                stops.Add(new GradientStop(offset, col));
            }
        }

        if (stops.Count < 2)
        {
            return null;
        }

        return new LinearGradientRectOp(
            ClampCoord(Num(o, "x")),
            ClampCoord(Num(o, "y")),
            ClampF(Num(o, "width") ?? Num(o, "w"), 0f, 4000f, 0f),
            ClampF(Num(o, "height") ?? Num(o, "h"), 0f, 4000f, 0f),
            ClampF(Num(o, "radius") ?? Num(o, "r"), 0f, 200f, 0f),
            ClampF(Num(o, "x0"), 0f, 1f, 0f),
            ClampF(Num(o, "y0"), 0f, 1f, 0f),
            ClampF(Num(o, "x1"), 0f, 1f, 1f),
            ClampF(Num(o, "y1"), 0f, 1f, 1f),
            stops.ToArray());
    }

    private static CompiledCanvasOp? CompileRadialGlow(JsonObject o, float opacity)
    {
        if (!TryResolveColor(Str(o, "color") ?? Str(o, "fill"), opacity, out var col))
        {
            return null;
        }

        return new RadialGlowOp(
            ClampCoord(Num(o, "x") ?? Num(o, "cx")),
            ClampCoord(Num(o, "y") ?? Num(o, "cy")),
            ClampF(Num(o, "radius") ?? Num(o, "r"), 1f, 1200f, 60f),
            col);
    }

    private static CompiledCanvasOp? CompileText(JsonObject o, float opacity)
    {
        var text = Str(o, "text") ?? Str(o, "value");
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        if (text.Length > 256)
        {
            text = text[..256];
        }

        var color = TryResolveColor(Str(o, "color") ?? Str(o, "fill") ?? "default", opacity, out var parsed)
            ? parsed
            : Color.FromRgb(0xE2, 0xE8, 0xF0).WithAlpha(opacity);
        var fontSize = ClampF(Num(o, "fontSize") ?? Num(o, "size"), 6f, 96f, 12f);
        var bold = Bool(o, "bold") ?? string.Equals(Str(o, "fontWeight"), "bold", StringComparison.OrdinalIgnoreCase);
        var alignFactor = (Str(o, "align") ?? string.Empty).ToLowerInvariant() switch
        {
            "center" => 0.5f,
            "right" or "end" => 1.0f,
            _ => 0.0f,
        };

        return new TextOp(ClampCoord(Num(o, "x")), ClampCoord(Num(o, "y")), text, color, fontSize, bold, alignFactor);
    }

    internal static bool TryResolveColor(string? raw, float opacity, out Color color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var trimmed = raw.Trim();
        if (ThemeColor.TryParse(trimmed, out var tc))
        {
            var alpha = Math.Clamp((tc.A / 255f) * opacity, 0f, 1f);
            color = Color.FromRgb(tc.R, tc.G, tc.B).WithAlpha(alpha);
            return true;
        }

        Color? semantic = trimmed.ToLowerInvariant() switch
        {
            "transparent" => Color.FromRgba(0, 0, 0, 0),
            "white" => Color.FromRgb(0xFF, 0xFF, 0xFF),
            "black" => Color.FromRgb(0x00, 0x00, 0x00),
            "accent" or "info" => Color.FromRgb(0x3B, 0x82, 0xF6),
            "success" => Color.FromRgb(0x22, 0xC5, 0x5E),
            "warning" => Color.FromRgb(0xF5, 0x9E, 0x0B),
            "danger" or "error" => Color.FromRgb(0xEF, 0x44, 0x44),
            "muted" or "secondary" => Color.FromRgb(0x94, 0xA3, 0xB8),
            "default" or "foreground" => Color.FromRgb(0xE2, 0xE8, 0xF0),
            _ => null,
        };

        if (semantic is { } s)
        {
            color = s.A <= 0f ? s : s.WithAlpha(Math.Clamp(opacity, 0f, 1f));
            return true;
        }

        return false;
    }

    private static float ClampCoord(double? v) => v is { } d ? (float)Math.Clamp(d, -2000.0, 4000.0) : 0f;

    private static float ClampF(double? v, float min, float max, float fallback) =>
        v is { } d ? (float)Math.Clamp(d, min, max) : fallback;

    private static bool TryReadDouble(JsonNode? node, out double value)
    {
        value = 0;
        if (node is not JsonValue jv)
        {
            return false;
        }

        if (jv.TryGetValue<double>(out var d) && double.IsFinite(d))
        {
            value = d;
            return true;
        }

        if (jv.TryGetValue<long>(out var l))
        {
            value = l;
            return true;
        }

        if (jv.TryGetValue<int>(out var i))
        {
            value = i;
            return true;
        }

        return false;
    }

    private static Stroke RoundStroke(float width) =>
        new(width, StrokeCap.Round, StrokeJoin.Round, 4f, null, 0f);

    private static VectorPath? ParseSvgPath(string svgPath, Rect box, float sx, float sy)
    {
        var pb = new PathBuilder();
        var tokens = TokenizeSvgPath(svgPath);
        var idx = 0;
        var cmd = '\0';
        var curX = 0f;
        var curY = 0f;
        var startX = 0f;
        var startY = 0f;

        float MapX(float x) => box.Left + (x * sx);
        float MapY(float y) => box.Top + (y * sy);

        while (idx < tokens.Count)
        {
            var token = tokens[idx];
            if (token.Length == 1 && char.IsLetter(token[0]))
            {
                cmd = token[0];
                idx++;
                if (cmd is 'Z' or 'z')
                {
                    pb.Close();
                    curX = startX;
                    curY = startY;
                }

                continue;
            }

            switch (cmd)
            {
                case 'M' or 'm' or 'L' or 'l' when idx + 1 < tokens.Count
                    && TryParseFloat(tokens[idx], out var px)
                    && TryParseFloat(tokens[idx + 1], out var py):
                {
                    var isRel = char.IsLower(cmd);
                    var nx = isRel ? curX + px : px;
                    var ny = isRel ? curY + py : py;
                    if (cmd is 'M' or 'm')
                    {
                        pb.MoveTo(MapX(nx), MapY(ny));
                        startX = nx;
                        startY = ny;
                        cmd = isRel ? 'l' : 'L';
                    }
                    else
                    {
                        pb.LineTo(MapX(nx), MapY(ny));
                    }

                    curX = nx;
                    curY = ny;
                    idx += 2;
                    break;
                }
                case 'H' or 'h' when TryParseFloat(tokens[idx], out var hx):
                {
                    curX = cmd == 'h' ? curX + hx : hx;
                    pb.LineTo(MapX(curX), MapY(curY));
                    idx++;
                    break;
                }
                case 'V' or 'v' when TryParseFloat(tokens[idx], out var vy):
                {
                    curY = cmd == 'v' ? curY + vy : vy;
                    pb.LineTo(MapX(curX), MapY(curY));
                    idx++;
                    break;
                }
                case 'Q' or 'q' when idx + 3 < tokens.Count
                    && TryParseFloat(tokens[idx], out var qx1)
                    && TryParseFloat(tokens[idx + 1], out var qy1)
                    && TryParseFloat(tokens[idx + 2], out var qx)
                    && TryParseFloat(tokens[idx + 3], out var qy):
                {
                    var isRel = cmd == 'q';
                    var c1x = isRel ? curX + qx1 : qx1;
                    var c1y = isRel ? curY + qy1 : qy1;
                    var ex = isRel ? curX + qx : qx;
                    var ey = isRel ? curY + qy : qy;
                    pb.QuadTo(new Point(MapX(c1x), MapY(c1y)), new Point(MapX(ex), MapY(ey)));
                    curX = ex;
                    curY = ey;
                    idx += 4;
                    break;
                }
                default:
                    idx++;
                    break;
            }
        }

        var path = pb.ToPath();
        return path.IsEmpty ? null : path;
    }

    private static List<string> TokenizeSvgPath(string d)
    {
        var tokens = new List<string>();
        var i = 0;
        while (i < d.Length)
        {
            var ch = d[i];
            if (char.IsWhiteSpace(ch) || ch == ',')
            {
                i++;
                continue;
            }

            if (char.IsLetter(ch))
            {
                tokens.Add(ch.ToString());
                i++;
                continue;
            }

            var start = i;
            if (ch is '+' or '-')
            {
                i++;
            }

            while (i < d.Length && (char.IsDigit(d[i]) || d[i] == '.'))
            {
                i++;
            }

            if (i < d.Length && d[i] is 'e' or 'E')
            {
                i++;
                if (i < d.Length && d[i] is '+' or '-')
                {
                    i++;
                }

                while (i < d.Length && char.IsDigit(d[i]))
                {
                    i++;
                }
            }

            if (i > start)
            {
                tokens.Add(d[start..i]);
            }
            else
            {
                i++;
            }
        }

        return tokens;
    }

    private static bool TryParseFloat(string s, out float value) =>
        float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && float.IsFinite(value);

    // ── Compiled Ops ──────────────────────────────────────────────────────────

    internal abstract class CompiledCanvasOp
    {
        public abstract void Draw(DrawingContext dc, TextEngine? textEngine, Rect box, float sx, float sy, float sr);
    }

    private sealed class ClearOp(Color color) : CompiledCanvasOp
    {
        public override void Draw(DrawingContext dc, TextEngine? textEngine, Rect box, float sx, float sy, float sr)
        {
            if (color.A > 0f)
            {
                dc.FillRect(box, color);
            }
        }
    }

    private sealed class RectOp(float x, float y, float w, float h, float radius, Color? fill, Color? stroke, float strokeWidth) : CompiledCanvasOp
    {
        public override void Draw(DrawingContext dc, TextEngine? textEngine, Rect box, float sx, float sy, float sr)
        {
            var rect = new Rect(box.Left + (x * sx), box.Top + (y * sy), w * sx, h * sy);
            var r = radius * sr;
            var rr = new RoundRect(rect, r);
            if (fill is { } fc)
            {
                if (r > 0.01f)
                {
                    dc.FillRoundRect(in rr, fc);
                }
                else
                {
                    dc.FillRect(rect, fc);
                }
            }

            if (stroke is { } sc)
            {
                dc.StrokeRoundRect(in rr, sc, RoundStroke(strokeWidth));
            }
        }
    }

    private sealed class CircleOp(float x, float y, float radius, Color? fill, Color? stroke, float strokeWidth) : CompiledCanvasOp
    {
        public override void Draw(DrawingContext dc, TextEngine? textEngine, Rect box, float sx, float sy, float sr)
        {
            var center = new Point(box.Left + (x * sx), box.Top + (y * sy));
            var r = radius * sr;
            if (fill is { } fc)
            {
                dc.FillCircle(center, r, fc);
            }

            if (stroke is { } sc)
            {
                var rr = RoundRect.FromEllipse(new Rect(center.X - r, center.Y - r, r * 2f, r * 2f));
                dc.StrokeRoundRect(in rr, sc, RoundStroke(strokeWidth));
            }
        }
    }

    private sealed class ArcOp(float x, float y, float radius, float startDeg, float sweepDeg, Color? fill, Color? stroke, float strokeWidth) : CompiledCanvasOp
    {
        public override void Draw(DrawingContext dc, TextEngine? textEngine, Rect box, float sx, float sy, float sr)
        {
            var cx = box.Left + (x * sx);
            var cy = box.Top + (y * sy);
            var r = radius * sr;
            var startRad = startDeg * MathF.PI / 180f;
            var sweepRad = sweepDeg * MathF.PI / 180f;

            if (fill is { } fc)
            {
                var fillBuilder = new PathBuilder();
                var steps = Math.Clamp((int)MathF.Ceiling(MathF.Abs(sweepDeg) / 4f), 4, 180);
                fillBuilder.MoveTo(cx, cy);
                for (var i = 0; i <= steps; i++)
                {
                    var angle = startRad + (sweepRad * (i / (float)steps));
                    fillBuilder.LineTo(cx + (r * MathF.Cos(angle)), cy + (r * MathF.Sin(angle)));
                }

                fillBuilder.Close();
                dc.FillPath(fillBuilder.ToPath(), fc);
            }

            if (stroke is { } sc)
            {
                var strokeBuilder = new PathBuilder();
                strokeBuilder.AddArc(new Point(cx, cy), r, r, startRad, sweepRad);
                dc.StrokePath(strokeBuilder.ToPath(), sc, RoundStroke(strokeWidth));
            }
        }
    }

    private sealed class LineOp(float x1, float y1, float x2, float y2, Color color, float strokeWidth) : CompiledCanvasOp
    {
        public override void Draw(DrawingContext dc, TextEngine? textEngine, Rect box, float sx, float sy, float sr) =>
            dc.DrawLine(
                new Point(box.Left + (x1 * sx), box.Top + (y1 * sy)),
                new Point(box.Left + (x2 * sx), box.Top + (y2 * sy)),
                color,
                RoundStroke(strokeWidth));
    }

    private sealed class PolylineOp(IReadOnlyList<(float X, float Y)> points, bool closed, Color? fill, Color? stroke, float strokeWidth) : CompiledCanvasOp
    {
        public override void Draw(DrawingContext dc, TextEngine? textEngine, Rect box, float sx, float sy, float sr)
        {
            var pb = new PathBuilder();
            pb.MoveTo(box.Left + (points[0].X * sx), box.Top + (points[0].Y * sy));
            for (var i = 1; i < points.Count; i++)
            {
                pb.LineTo(box.Left + (points[i].X * sx), box.Top + (points[i].Y * sy));
            }

            if (closed)
            {
                pb.Close();
            }

            var path = pb.ToPath();
            if (fill is { } fc)
            {
                dc.FillPath(path, fc);
            }

            if (stroke is { } sc)
            {
                dc.StrokePath(path, sc, RoundStroke(strokeWidth));
            }
        }
    }

    private sealed class PathOp(string svgPath, Color? fill, Color? stroke, float strokeWidth) : CompiledCanvasOp
    {
        public override void Draw(DrawingContext dc, TextEngine? textEngine, Rect box, float sx, float sy, float sr)
        {
            var path = ParseSvgPath(svgPath, box, sx, sy);
            if (path is null)
            {
                return;
            }

            if (fill is { } fc)
            {
                dc.FillPath(path, fc);
            }

            if (stroke is { } sc)
            {
                dc.StrokePath(path, sc, RoundStroke(strokeWidth));
            }
        }
    }

    private sealed class LinearGradientRectOp(
        float x,
        float y,
        float w,
        float h,
        float radius,
        float x0,
        float y0,
        float x1,
        float y1,
        GradientStop[] stops) : CompiledCanvasOp
    {
        public override void Draw(DrawingContext dc, TextEngine? textEngine, Rect box, float sx, float sy, float sr)
        {
            var rect = new Rect(box.Left + (x * sx), box.Top + (y * sy), w * sx, h * sy);
            var rr = new RoundRect(rect, radius * sr);
            var brush = new LinearGradientBrush(
                new Point(rect.Left + (x0 * rect.Width), rect.Top + (y0 * rect.Height)),
                new Point(rect.Left + (x1 * rect.Width), rect.Top + (y1 * rect.Height)),
                stops,
                SpreadMode.Pad,
                null);
            dc.FillRoundRect(in rr, new Paint(brush));
        }
    }

    private sealed class RadialGlowOp(float x, float y, float radius, Color color) : CompiledCanvasOp
    {
        public override void Draw(DrawingContext dc, TextEngine? textEngine, Rect box, float sx, float sy, float sr)
        {
            var center = new Point(box.Left + (x * sx), box.Top + (y * sy));
            var r = radius * sr;
            ReadOnlySpan<GradientStop> stops =
            [
                new GradientStop(0f, color),
                new GradientStop(1f, color.WithAlpha(0f)),
            ];
            var brush = new RadialGradientBrush(center, r, stops, SpreadMode.Pad, null);
            dc.FillCircle(center, r, new Paint(brush));
        }
    }

    private sealed class TextOp(float x, float y, string text, Color color, float fontSize, bool bold, float alignFactor) : CompiledCanvasOp
    {
        public override void Draw(DrawingContext dc, TextEngine? textEngine, Rect box, float sx, float sy, float sr)
        {
            if (textEngine is null)
            {
                return;
            }

            var style = new ParagraphStyle
            {
                TextStyle = new TextStyle
                {
                    FontSize = fontSize,
                    FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal,
                    Color = color,
                },
                MaxLines = 1,
            };
            var layout = textEngine.CreateLayout(text, style);
            var dx = box.Left + (x * sx) - (layout.Width * alignFactor);
            var dy = box.Top + (y * sy);
            layout.Paint(dc, new Point(dx, dy));
        }
    }
}
