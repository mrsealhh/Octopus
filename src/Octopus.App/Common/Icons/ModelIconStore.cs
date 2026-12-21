using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using AwAUI;
using AwAUI.Svg;

namespace Octopus.App.Common.Icons;

/// <summary>Parsed AI model/provider or connector brand icon backed by an immutable <see cref="SvgDocument"/>.</summary>
public sealed class ModelIconGraphic(Rect viewBox, SvgDocument document, int shapeCount, bool hasGradient)
{
    public Rect ViewBox { get; } = viewBox;
    public SvgDocument Document { get; } = document;
    public int ShapeCount { get; } = shapeCount;
    public bool HasGradient { get; } = hasGradient;
}

/// <summary>
/// Loads the built-in LobeHub AI model/provider icon bundle (<c>Assets/ModelIcons/model-icons.json</c>) once and
/// parses each icon's <see cref="SvgDocument"/> lazily on first use. NativeAOT-safe via source-generated JSON.
/// </summary>
public sealed partial class ModelIconStore
{
    private const string ResourceName = "Octopus.App.Assets.ModelIcons.model-icons.json";

    public static ModelIconStore Instance { get; } = new();

    private readonly HashSet<string> _knownIconIds = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, RawIcon> _rawIcons = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ModelIconGraphic?> _graphics = new(StringComparer.Ordinal);

    private ModelIconStore()
    {
        try
        {
            using var stream = typeof(ModelIconStore).Assembly.GetManifestResourceStream(ResourceName);
            if (stream is null)
            {
                return;
            }

            var bundle = JsonSerializer.Deserialize(stream, ModelIconJsonContext.Default.RawBundle);
            if (bundle?.Icons is null)
            {
                return;
            }

            foreach (var (k, v) in bundle.Icons)
            {
                _knownIconIds.Add(k);
                _rawIcons[k] = v;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException)
        {
            // Missing or broken resource falls back cleanly to the default sparkle glyph.
        }
    }

    public IReadOnlyCollection<string> AllIconIds => _knownIconIds;

    public bool Contains(string? key) => !string.IsNullOrEmpty(key) && _knownIconIds.Contains(key);

    public ModelIconGraphic? Get(string? key)
    {
        if (string.IsNullOrEmpty(key))
        {
            return null;
        }

        return _graphics.GetOrAdd(key, ParseGraphic);
    }

    private ModelIconGraphic? ParseGraphic(string id) =>
        _rawIcons.TryRemove(id, out var raw) ? ParseRawGraphic(raw) : null;

    internal static ModelIconGraphic? ParseRawGraphic(RawIcon raw)
    {
        if (raw.ViewBox is not { Length: 4 } vb
            || vb[2] <= 0 || vb[3] <= 0
            || raw.Paths is not { Count: > 0 })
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
                    var isRadial = string.Equals(p.Gradient.Kind, "r", StringComparison.OrdinalIgnoreCase);
                    gradient = new SvgGradientSpec(isRadial, p.Gradient.UserSpace, pts, stopSpecs);
                }
            }

            pathSpecs.Add(new SvgPathSpec(
                Data: p.D,
                Fill: p.Fill,
                Gradient: gradient,
                EvenOdd: p.EvenOdd,
                Stroke: p.Stroke,
                StrokeWidth: p.StrokeWidth,
                Opacity: p.Opacity,
                Matrix: p.Matrix));
        }

        var document = SvgIconBuilder.Build(vb, pathSpecs, out var shapeCount, out var hasGradient, out _);
        return document is null
            ? null
            : new ModelIconGraphic(new Rect((float)vb[0], (float)vb[1], (float)vb[2], (float)vb[3]), document, shapeCount, hasGradient);
    }

    internal sealed class RawBundle
    {
        [JsonPropertyName("icons")] public Dictionary<string, RawIcon>? Icons { get; set; }
    }

    internal sealed class RawIcon
    {
        [JsonPropertyName("vb")] public double[]? ViewBox { get; set; }
        [JsonPropertyName("p")] public List<RawPath>? Paths { get; set; }
    }

    internal sealed class RawPath
    {
        [JsonPropertyName("d")] public string? D { get; set; }
        [JsonPropertyName("f")] public string? Fill { get; set; }
        [JsonPropertyName("g")] public RawGradient? Gradient { get; set; }
        [JsonPropertyName("s")] public string? Stroke { get; set; }
        [JsonPropertyName("sw")] public double? StrokeWidth { get; set; }
        [JsonPropertyName("eo")] public bool EvenOdd { get; set; }
        [JsonPropertyName("o")] public double? Opacity { get; set; }
        [JsonPropertyName("m")] public double[]? Matrix { get; set; }
    }

    internal sealed class RawGradient
    {
        [JsonPropertyName("k")] public string? Kind { get; set; }
        [JsonPropertyName("u")] public bool UserSpace { get; set; }
        [JsonPropertyName("pts")] public double[]? Points { get; set; }
        [JsonPropertyName("st")] public List<RawStop>? Stops { get; set; }
    }

    internal sealed class RawStop
    {
        [JsonPropertyName("t")] public double Offset { get; set; }
        [JsonPropertyName("c")] public string? Color { get; set; }
        [JsonPropertyName("o")] public double? Opacity { get; set; }
    }

    [JsonSerializable(typeof(RawBundle))]
    internal sealed partial class ModelIconJsonContext : JsonSerializerContext;
}
