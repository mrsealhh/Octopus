using System.Globalization;
using System.Text;
using AwAUI;
using AwAUI.Svg;

namespace Octopus.App.Common.Icons;

internal sealed record SvgGradientStopSpec(double Offset, string Color, double? Opacity = null);

internal sealed record SvgGradientSpec(
    bool IsRadial,
    bool UserSpace,
    double[] Points,
    IReadOnlyList<SvgGradientStopSpec> Stops);

internal sealed record SvgPathSpec(
    string Data,
    string? Fill = null,
    SvgGradientSpec? Gradient = null,
    bool EvenOdd = false,
    string? Stroke = null,
    double? StrokeWidth = null,
    string? StrokeLineCap = null,
    string? StrokeLineJoin = null,
    double? Opacity = null,
    double[]? Matrix = null);

/// <summary>
/// Builds a canonical <see cref="SvgDocument"/> from normalized JSON icon path/gradient definitions so all
/// vector assets reuse <c>AwAUI.Svg</c>'s full SVG 2 path, fill-rule, gradient, transform, and <c>currentColor</c> engine.
/// </summary>
internal static class SvgIconBuilder
{
    public static SvgDocument? Build(
        double[] viewBox,
        IReadOnlyList<SvgPathSpec> paths,
        out int shapeCount,
        out bool hasGradient,
        out bool hasStroke)
    {
        shapeCount = 0;
        hasGradient = false;
        hasStroke = false;

        if (viewBox is not { Length: 4 } || viewBox[2] <= 0 || viewBox[3] <= 0 || paths.Count == 0)
        {
            return null;
        }

        var defs = new StringBuilder();
        var body = new StringBuilder();
        var gradientIndex = 0;

        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path.Data))
            {
                continue;
            }

            string? fillAttr = null;
            if (path.Gradient is { } grad && TryAppendGradient(defs, grad, gradientIndex, out var gradId))
            {
                gradientIndex++;
                hasGradient = true;
                fillAttr = $"url(#{gradId})";
            }
            else if (!string.IsNullOrWhiteSpace(path.Fill)
                && !string.Equals(path.Fill, "none", StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(path.Fill, "currentColor", StringComparison.OrdinalIgnoreCase))
                {
                    fillAttr = "currentColor";
                }
                else if (IsSafeColor(path.Fill))
                {
                    fillAttr = path.Fill.Trim();
                }
            }

            string? strokeAttr = null;
            if (!string.IsNullOrWhiteSpace(path.Stroke)
                && !string.Equals(path.Stroke, "none", StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(path.Stroke, "currentColor", StringComparison.OrdinalIgnoreCase))
                {
                    strokeAttr = "currentColor";
                }
                else if (IsSafeColor(path.Stroke))
                {
                    strokeAttr = path.Stroke.Trim();
                }
            }

            if (fillAttr is null && strokeAttr is null)
            {
                continue;
            }

            shapeCount++;
            body.Append("<path d=\"");
            AppendXmlEscaped(body, path.Data);
            body.Append("\" fill=\"");
            body.Append(fillAttr ?? "none");
            body.Append('"');

            if (path.EvenOdd)
            {
                body.Append(" fill-rule=\"evenodd\"");
            }

            if (strokeAttr is not null)
            {
                hasStroke = true;
                var strokeWidth = path.StrokeWidth is > 0 ? path.StrokeWidth.Value : 1.0;
                body.Append(" stroke=\"");
                body.Append(strokeAttr);
                body.Append("\" stroke-width=\"");
                body.Append(Num(strokeWidth));
                body.Append('"');

                if (!string.IsNullOrWhiteSpace(path.StrokeLineCap))
                {
                    body.Append(" stroke-linecap=\"");
                    body.Append(NormalizeLineCap(path.StrokeLineCap));
                    body.Append('"');
                }

                if (!string.IsNullOrWhiteSpace(path.StrokeLineJoin))
                {
                    body.Append(" stroke-linejoin=\"");
                    body.Append(NormalizeLineJoin(path.StrokeLineJoin));
                    body.Append('"');
                }
            }

            if (path.Opacity is >= 0 and < 0.999)
            {
                body.Append(" opacity=\"");
                body.Append(Num(path.Opacity.Value));
                body.Append('"');
            }

            if (path.Matrix is { Length: 6 } m)
            {
                body.Append(" transform=\"matrix(");
                body.Append(Num(m[0])).Append(' ')
                    .Append(Num(m[1])).Append(' ')
                    .Append(Num(m[2])).Append(' ')
                    .Append(Num(m[3])).Append(' ')
                    .Append(Num(m[4])).Append(' ')
                    .Append(Num(m[5]))
                    .Append(")\"");
            }

            body.Append("/>");
        }

        if (shapeCount == 0)
        {
            return null;
        }

        var svg = new StringBuilder(defs.Length + body.Length + 160);
        svg.Append("<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"")
            .Append(Num(viewBox[0])).Append(' ')
            .Append(Num(viewBox[1])).Append(' ')
            .Append(Num(viewBox[2])).Append(' ')
            .Append(Num(viewBox[3]))
            .Append("\">");

        if (defs.Length > 0)
        {
            svg.Append("<defs>").Append(defs).Append("</defs>");
        }

        svg.Append(body).Append("</svg>");

        return SvgDocument.TryParse(svg.ToString(), out var document, out _) && document is { IsEmpty: false }
            ? document
            : null;
    }

    private static bool TryAppendGradient(StringBuilder defs, SvgGradientSpec grad, int index, out string id)
    {
        id = $"g{index}";
        if (grad.Stops.Count == 0)
        {
            return false;
        }

        var stopMarkup = new StringBuilder();
        var validStops = 0;
        foreach (var stop in grad.Stops)
        {
            if (!IsSafeColor(stop.Color))
            {
                continue;
            }

            validStops++;
            stopMarkup.Append("<stop offset=\"")
                .Append(Num(Math.Clamp(stop.Offset, 0.0, 1.0)))
                .Append("\" stop-color=\"")
                .Append(stop.Color.Trim())
                .Append('"');
            if (stop.Opacity is >= 0 and < 1)
            {
                stopMarkup.Append(" stop-opacity=\"").Append(Num(stop.Opacity.Value)).Append('"');
            }

            stopMarkup.Append("/>");
        }

        if (validStops == 0)
        {
            return false;
        }

        var units = grad.UserSpace ? "userSpaceOnUse" : "objectBoundingBox";
        if (grad.IsRadial)
        {
            if (grad.Points.Length < 5)
            {
                return false;
            }

            var radius = Math.Max(0.001, grad.Points[2]);
            defs.Append("<radialGradient id=\"").Append(id)
                .Append("\" gradientUnits=\"").Append(units)
                .Append("\" cx=\"").Append(Num(grad.Points[0]))
                .Append("\" cy=\"").Append(Num(grad.Points[1]))
                .Append("\" r=\"").Append(Num(radius))
                .Append("\" fx=\"").Append(Num(grad.Points[3]))
                .Append("\" fy=\"").Append(Num(grad.Points[4]))
                .Append("\">")
                .Append(stopMarkup)
                .Append("</radialGradient>");
            return true;
        }

        if (grad.Points.Length < 4)
        {
            return false;
        }

        defs.Append("<linearGradient id=\"").Append(id)
            .Append("\" gradientUnits=\"").Append(units)
            .Append("\" x1=\"").Append(Num(grad.Points[0]))
            .Append("\" y1=\"").Append(Num(grad.Points[1]))
            .Append("\" x2=\"").Append(Num(grad.Points[2]))
            .Append("\" y2=\"").Append(Num(grad.Points[3]))
            .Append("\">")
            .Append(stopMarkup)
            .Append("</linearGradient>");
        return true;
    }

    private static bool IsSafeColor(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var trimmed = raw.Trim();
        if (Color.TryParse(trimmed, out _))
        {
            return true;
        }

        foreach (var c in trimmed)
        {
            if (c is '"' or '\'' or '<' or '>' or '&' or ';')
            {
                return false;
            }
        }

        return true;
    }

    private static string NormalizeLineCap(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "round" => "round",
        "square" => "square",
        _ => "butt",
    };

    private static string NormalizeLineJoin(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "round" => "round",
        "bevel" => "bevel",
        _ => "miter",
    };

    private static void AppendXmlEscaped(StringBuilder sb, string text)
    {
        foreach (var ch in text)
        {
            switch (ch)
            {
                case '&':
                    sb.Append("&amp;");
                    break;
                case '"':
                    sb.Append("&quot;");
                    break;
                case '<':
                    sb.Append("&lt;");
                    break;
                case '>':
                    sb.Append("&gt;");
                    break;
                default:
                    sb.Append(ch);
                    break;
            }
        }
    }

    private static string Num(double value) => value.ToString("0.####", CultureInfo.InvariantCulture);
}
