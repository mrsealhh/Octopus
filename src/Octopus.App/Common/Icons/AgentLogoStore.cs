using System.Text.Json;
using System.Text.Json.Serialization;
using AwAUI;

namespace Octopus.App.Common.Icons;

/// <summary>
/// Loads agent brand logos from embedded <c>Assets/AgentLogos/&lt;id&gt;.json</c> resources once per id.
/// Missing or malformed logos resolve to null (so <see cref="AgentIcon"/> falls back to a colored letter tile).
/// NativeAOT-safe via source-generated JSON.
/// </summary>
public sealed partial class AgentLogoStore
{
    private const string ResourcePrefix = "Octopus.App.Assets.AgentLogos.";
    private const string ResourceSuffix = ".json";

    public static AgentLogoStore Instance { get; } = new();

    private readonly Dictionary<string, AgentLogo?> _cache = new(StringComparer.Ordinal);
    private readonly Lazy<IReadOnlyList<string>> _allIds = new(DiscoverAllIds);

    /// <summary>All embedded agent logo ids bundled into the assembly.</summary>
    public IReadOnlyList<string> AllLogoIds => _allIds.Value;

    public AgentLogo? Get(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        var normalized = id.Trim().ToLowerInvariant();
        if (!IsSafeKey(normalized))
        {
            return null;
        }

        lock (_cache)
        {
            if (!_cache.TryGetValue(normalized, out var logo))
            {
                logo = Load(normalized);
                _cache[normalized] = logo;
            }

            return logo;
        }
    }

    private static IReadOnlyList<string> DiscoverAllIds()
    {
        var ids = new List<string>();
        foreach (var name in typeof(AgentLogoStore).Assembly.GetManifestResourceNames())
        {
            if (name.StartsWith(ResourcePrefix, StringComparison.Ordinal)
                && name.EndsWith(ResourceSuffix, StringComparison.Ordinal))
            {
                var id = name[ResourcePrefix.Length..^ResourceSuffix.Length];
                if (id.Length > 0)
                {
                    ids.Add(id);
                }
            }
        }

        ids.Sort(StringComparer.Ordinal);
        return ids;
    }

    private static bool IsSafeKey(string id)
    {
        foreach (var c in id)
        {
            if (!(c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_'))
            {
                return false;
            }
        }

        return true;
    }

    private static AgentLogo? Load(string id)
    {
        try
        {
            var resourceName = ResourcePrefix + id + ResourceSuffix;
            using var stream = typeof(AgentLogoStore).Assembly.GetManifestResourceStream(resourceName);
            if (stream is null)
            {
                return null;
            }

            var raw = JsonSerializer.Deserialize(stream, LogoJsonContext.Default.RawLogo);
            return raw is null ? null : Convert(raw);
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static AgentLogo? Convert(RawLogo raw)
    {
        if (raw.ViewBox is not { Length: 4 } vb || vb[2] <= 0 || vb[3] <= 0 || raw.Paths is not { Count: > 0 })
        {
            return null;
        }

        var pathSpecs = new List<SvgPathSpec>(raw.Paths.Count);
        foreach (var p in raw.Paths)
        {
            if (string.IsNullOrWhiteSpace(p.D))
            {
                continue;
            }

            SvgGradientSpec? gradient = null;
            if (p.Gradient is { Points: { Length: >= 4 } pts, Stops: { Count: > 0 } stops })
            {
                var stopSpecs = new List<SvgGradientStopSpec>(stops.Count);
                foreach (var s in stops)
                {
                    if (!string.IsNullOrWhiteSpace(s.Color))
                    {
                        stopSpecs.Add(new SvgGradientStopSpec(s.Offset, s.Color, s.Opacity));
                    }
                }

                if (stopSpecs.Count > 0)
                {
                    gradient = new SvgGradientSpec(IsRadial: false, p.Gradient.UserSpace, pts, stopSpecs);
                }
            }

            pathSpecs.Add(new SvgPathSpec(
                Data: p.D,
                Fill: p.Fill,
                Gradient: gradient,
                EvenOdd: string.Equals(p.FillRule, "evenodd", StringComparison.OrdinalIgnoreCase),
                Stroke: p.Stroke,
                StrokeWidth: p.StrokeWidth,
                StrokeLineCap: p.StrokeLineCap,
                StrokeLineJoin: p.StrokeLineJoin,
                Opacity: p.Opacity));
        }

        var document = SvgIconBuilder.Build(vb, pathSpecs, out var shapeCount, out var hasGradient, out var hasStroke);
        return document is null
            ? null
            : new AgentLogo(new Rect((float)vb[0], (float)vb[1], (float)vb[2], (float)vb[3]), document, shapeCount, hasGradient, hasStroke);
    }

    internal sealed class RawLogo
    {
        [JsonPropertyName("viewBox")] public double[]? ViewBox { get; set; }
        [JsonPropertyName("paths")] public List<RawPath>? Paths { get; set; }
    }

    internal sealed class RawPath
    {
        [JsonPropertyName("d")] public string? D { get; set; }
        [JsonPropertyName("fill")] public string? Fill { get; set; }
        [JsonPropertyName("fillRule")] public string? FillRule { get; set; }
        [JsonPropertyName("gradient")] public RawGradient? Gradient { get; set; }
        [JsonPropertyName("stroke")] public string? Stroke { get; set; }
        [JsonPropertyName("strokeWidth")] public double? StrokeWidth { get; set; }
        [JsonPropertyName("strokeLineCap")] public string? StrokeLineCap { get; set; }
        [JsonPropertyName("strokeLineJoin")] public string? StrokeLineJoin { get; set; }
        [JsonPropertyName("opacity")] public double? Opacity { get; set; }
    }

    internal sealed class RawGradient
    {
        [JsonPropertyName("userSpace")] public bool UserSpace { get; set; }
        [JsonPropertyName("points")] public double[]? Points { get; set; }
        [JsonPropertyName("stops")] public List<RawGradientStop>? Stops { get; set; }
    }

    internal sealed class RawGradientStop
    {
        [JsonPropertyName("offset")] public double Offset { get; set; }
        [JsonPropertyName("color")] public string? Color { get; set; }
        [JsonPropertyName("opacity")] public double? Opacity { get; set; }
    }

    [JsonSerializable(typeof(RawLogo))]
    internal sealed partial class LogoJsonContext : JsonSerializerContext;
}
