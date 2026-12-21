using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AwAUI;
using AwAUI.Svg;
using AwAUI.UI;

namespace Octopus.Mobile.Common;

/// <summary>
/// Loads shared embedded assets linked from <c>src/Octopus.App/Assets/</c>
/// (logo PNG, pixel icons, model icons, connector icons, and agent logos) without duplicating files,
/// and renders vector agent brand marks via <see cref="AwAUI.Svg.SvgDocument"/> (NativeAOT-safe).
/// </summary>
public static class MobileAssets
{
    private const string AgentLogoPrefix = "Octopus.Mobile.Assets.AgentLogos.";
    private const string AgentLogoSuffix = ".json";

    private static readonly Assembly ResourceAssembly = typeof(MobileAssets).Assembly;
    private static readonly Lock LogoCacheGate = new();
    private static readonly Dictionary<string, SvgDocument?> LogoCache = new(StringComparer.Ordinal);

    private static readonly Lazy<IReadOnlyList<string>> AgentLogoIdsLazy = new(() =>
    {
        return ResourceAssembly.GetManifestResourceNames()
            .Where(static n => n.StartsWith(AgentLogoPrefix, StringComparison.Ordinal) && n.EndsWith(AgentLogoSuffix, StringComparison.Ordinal))
            .Select(static n => n[AgentLogoPrefix.Length..^AgentLogoSuffix.Length])
            .OrderBy(static n => n, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    });

    public static IReadOnlyList<string> AgentLogoIds => AgentLogoIdsLazy.Value;

    public static bool HasLogoPng => ResourceAssembly.GetManifestResourceInfo("Octopus.Mobile.Assets.logo.png") is not null;

    public static bool HasPixelIconsJson => ResourceAssembly.GetManifestResourceInfo("Octopus.Mobile.Assets.PixelIcons.pixel-icons.json") is not null;

    public static bool HasModelIconsJson => ResourceAssembly.GetManifestResourceInfo("Octopus.Mobile.Assets.ModelIcons.model-icons.json") is not null;

    public static bool HasConnectorIconsJson => ResourceAssembly.GetManifestResourceInfo("Octopus.Mobile.Assets.ConnectorIcons.connector-icons.json") is not null;

    public static Stream? OpenResource(string logicalName) => ResourceAssembly.GetManifestResourceStream(logicalName);

    public static int CountJsonArrayOrObjectEntries(string logicalName)
    {
        using var stream = OpenResource(logicalName);
        if (stream is null) return 0;
        using var doc = JsonDocument.Parse(stream);
        return doc.RootElement.ValueKind switch
        {
            JsonValueKind.Array => doc.RootElement.GetArrayLength(),
            JsonValueKind.Object => doc.RootElement.EnumerateObject().Count(),
            _ => 0,
        };
    }

    /// <summary>Loads and caches the vector <see cref="SvgDocument"/> for an embedded agent logo JSON asset, or null if absent.</summary>
    public static SvgDocument? TryGetAgentLogoDocument(string? agentId)
    {
        if (string.IsNullOrWhiteSpace(agentId)) return null;
        var normalized = agentId.Trim().ToLowerInvariant();
        if (!IsSafeLogoKey(normalized)) return null;

        lock (LogoCacheGate)
        {
            if (LogoCache.TryGetValue(normalized, out var cached))
            {
                return cached;
            }

            var loaded = LoadAgentLogoDocument(normalized);
            LogoCache[normalized] = loaded;
            return loaded;
        }
    }

    public static Node BuildAgentBadge(string? agentId, string? agentName, string? fallbackColor = null, double size = 32)
    {
        var clampedSize = Math.Max(14, size);
        var sizePx = $"{clampedSize:0}px";
        var logoDoc = TryGetAgentLogoDocument(agentId);
        if (logoDoc is not null)
        {
            var innerSize = Math.Max(12, Math.Round(clampedSize * 0.72));
            var innerPx = $"{innerSize:0}px";
            var svg = new Svg(logoDoc)
            {
                Class = "mob-agent-svg",
                Style = $"width: {innerPx}; height: {innerPx}; flex-shrink: 0;",
            };
            svg.Attributes["data-agent-icon"] = "logo";
            svg.Attributes["data-agent-id"] = agentId ?? string.Empty;
            svg.Attributes["aria-hidden"] = "true";

            var container = new Div
            {
                Class = "mob-avatar mob-avatar-svg",
                Style = $"width: {sizePx}; height: {sizePx}; min-width: {sizePx};",
                Children = [svg],
            };
            container.Attributes["data-agent-id"] = agentId ?? string.Empty;
            container.Attributes["data-agent-icon"] = "logo";
            return container;
        }

        var (color, letter) = ResolveAgentVisual(agentId, agentName, fallbackColor);
        var fontPx = $"{Math.Max(11, clampedSize * 0.45):0}px";
        var tile = new Div
        {
            Class = "mob-avatar",
            Style = $"width: {sizePx}; height: {sizePx}; min-width: {sizePx}; background-color: {color}; font-size: {fontPx};",
            Children = [new Text(letter)],
        };
        tile.Attributes["data-agent-id"] = agentId ?? string.Empty;
        tile.Attributes["data-agent-icon"] = "tile";
        return tile;
    }

    public static (string Color, string Letter) ResolveAgentVisual(string? agentId, string? agentName, string? fallbackColor = null)
    {
        (string? Color, string? Letter) known = agentId?.ToLowerInvariant() switch
        {
            "claude" => ("#D97757", "C"),
            "codex" => ("#10A37F", "X"),
            "gemini" => ("#4285F4", "G"),
            "cursor" => ("#2563EB", "▲"),
            "copilot" => ("#8250DF", "P"),
            "qwen" => ("#615CED", "Q"),
            "agy" => ("#4F46E5", "A"),
            _ => (null, null),
        };
        if (known.Color is not null && known.Letter is not null)
        {
            return (known.Color, known.Letter);
        }

        var label = !string.IsNullOrWhiteSpace(agentName) ? agentName : agentId ?? "?";
        var letter = char.ToUpperInvariant(label.Trim()[0]).ToString();
        return (string.IsNullOrWhiteSpace(fallbackColor) ? "#5B5BD6" : fallbackColor, letter);
    }

    private static bool IsSafeLogoKey(string key)
    {
        foreach (var ch in key)
        {
            if (!(ch is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_'))
            {
                return false;
            }
        }
        return key.Length > 0;
    }

    private static SvgDocument? LoadAgentLogoDocument(string normalizedId)
    {
        try
        {
            using var stream = OpenResource(AgentLogoPrefix + normalizedId + AgentLogoSuffix);
            if (stream is null) return null;

            var raw = JsonSerializer.Deserialize(stream, MobileAgentLogoJsonContext.Default.RawAgentLogo);
            return raw is null ? null : BuildSvgDocument(raw);
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static SvgDocument? BuildSvgDocument(RawAgentLogo raw)
    {
        if (raw.ViewBox is not { Length: 4 } vb || vb[2] <= 0 || vb[3] <= 0 || raw.Paths is not { Count: > 0 })
        {
            return null;
        }

        var defs = new StringBuilder();
        var body = new StringBuilder();
        var gradientIndex = 0;
        var shapeCount = 0;

        foreach (var path in raw.Paths)
        {
            if (string.IsNullOrWhiteSpace(path.D)) continue;

            string? fillAttr = null;
            if (path.Gradient is { Points: { Length: >= 4 } pts, Stops: { Count: > 0 } stops }
                && TryAppendLinearGradient(defs, path.Gradient.UserSpace, pts, stops, gradientIndex, out var gradId))
            {
                gradientIndex++;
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

            if (fillAttr is null && strokeAttr is null) continue;

            shapeCount++;
            body.Append("<path d=\"");
            AppendXmlEscaped(body, path.D);
            body.Append("\" fill=\"").Append(fillAttr ?? "none").Append('"');

            if (string.Equals(path.FillRule, "evenodd", StringComparison.OrdinalIgnoreCase))
            {
                body.Append(" fill-rule=\"evenodd\"");
            }

            if (strokeAttr is not null)
            {
                var strokeWidth = path.StrokeWidth is > 0 ? path.StrokeWidth.Value : 1.0;
                body.Append(" stroke=\"").Append(strokeAttr)
                    .Append("\" stroke-width=\"").Append(FormatNum(strokeWidth)).Append('"');
                if (!string.IsNullOrWhiteSpace(path.StrokeLineCap))
                {
                    body.Append(" stroke-linecap=\"").Append(NormalizeLineCap(path.StrokeLineCap)).Append('"');
                }
                if (!string.IsNullOrWhiteSpace(path.StrokeLineJoin))
                {
                    body.Append(" stroke-linejoin=\"").Append(NormalizeLineJoin(path.StrokeLineJoin)).Append('"');
                }
            }

            if (path.Opacity is >= 0 and < 0.999)
            {
                body.Append(" opacity=\"").Append(FormatNum(path.Opacity.Value)).Append('"');
            }

            body.Append("/>");
        }

        if (shapeCount == 0) return null;

        var svg = new StringBuilder(defs.Length + body.Length + 128);
        svg.Append("<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"")
            .Append(FormatNum(vb[0])).Append(' ')
            .Append(FormatNum(vb[1])).Append(' ')
            .Append(FormatNum(vb[2])).Append(' ')
            .Append(FormatNum(vb[3]))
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

    private static bool TryAppendLinearGradient(
        StringBuilder defs,
        bool userSpace,
        double[] points,
        List<RawAgentGradientStop> stops,
        int index,
        out string id)
    {
        id = $"g{index}";
        var stopMarkup = new StringBuilder();
        var validStops = 0;
        foreach (var stop in stops)
        {
            if (!IsSafeColor(stop.Color)) continue;
            validStops++;
            stopMarkup.Append("<stop offset=\"")
                .Append(FormatNum(Math.Clamp(stop.Offset, 0.0, 1.0)))
                .Append("\" stop-color=\"")
                .Append(stop.Color!.Trim())
                .Append('"');
            if (stop.Opacity is >= 0 and < 1)
            {
                stopMarkup.Append(" stop-opacity=\"").Append(FormatNum(stop.Opacity.Value)).Append('"');
            }
            stopMarkup.Append("/>");
        }

        if (validStops == 0) return false;

        var units = userSpace ? "userSpaceOnUse" : "objectBoundingBox";
        defs.Append("<linearGradient id=\"").Append(id)
            .Append("\" gradientUnits=\"").Append(units)
            .Append("\" x1=\"").Append(FormatNum(points[0]))
            .Append("\" y1=\"").Append(FormatNum(points[1]))
            .Append("\" x2=\"").Append(FormatNum(points[2]))
            .Append("\" y2=\"").Append(FormatNum(points[3]))
            .Append("\">")
            .Append(stopMarkup)
            .Append("</linearGradient>");
        return true;
    }

    private static bool IsSafeColor(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var trimmed = raw.Trim();
        if (Color.TryParse(trimmed, out _)) return true;
        foreach (var ch in trimmed)
        {
            if (ch is '"' or '\'' or '<' or '>' or '&' or ';') return false;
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

    private static string FormatNum(double value) => value.ToString("0.####", CultureInfo.InvariantCulture);
}

internal sealed class RawAgentLogo
{
    [JsonPropertyName("viewBox")] public double[]? ViewBox { get; set; }
    [JsonPropertyName("paths")] public List<RawAgentPath>? Paths { get; set; }
}

internal sealed class RawAgentPath
{
    [JsonPropertyName("d")] public string? D { get; set; }
    [JsonPropertyName("fill")] public string? Fill { get; set; }
    [JsonPropertyName("fillRule")] public string? FillRule { get; set; }
    [JsonPropertyName("gradient")] public RawAgentGradient? Gradient { get; set; }
    [JsonPropertyName("stroke")] public string? Stroke { get; set; }
    [JsonPropertyName("strokeWidth")] public double? StrokeWidth { get; set; }
    [JsonPropertyName("strokeLineCap")] public string? StrokeLineCap { get; set; }
    [JsonPropertyName("strokeLineJoin")] public string? StrokeLineJoin { get; set; }
    [JsonPropertyName("opacity")] public double? Opacity { get; set; }
}

internal sealed class RawAgentGradient
{
    [JsonPropertyName("userSpace")] public bool UserSpace { get; set; }
    [JsonPropertyName("points")] public double[]? Points { get; set; }
    [JsonPropertyName("stops")] public List<RawAgentGradientStop>? Stops { get; set; }
}

internal sealed class RawAgentGradientStop
{
    [JsonPropertyName("offset")] public double Offset { get; set; }
    [JsonPropertyName("color")] public string? Color { get; set; }
    [JsonPropertyName("opacity")] public double? Opacity { get; set; }
}

[JsonSerializable(typeof(RawAgentLogo))]
internal sealed partial class MobileAgentLogoJsonContext : JsonSerializerContext;
