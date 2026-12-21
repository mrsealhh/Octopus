using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using AwAUI;
using AwAUI.Svg;

namespace Octopus.App.Common.Icons;

/// <summary>Parsed VS Code style file or folder icon graphic backed by an immutable <see cref="SvgDocument"/>.</summary>
public sealed class FileIconGraphic(Rect viewBox, SvgDocument document, int shapeCount)
{
    public Rect ViewBox { get; } = viewBox;
    public SvgDocument Document { get; } = document;
    public int ShapeCount { get; } = shapeCount;
}

/// <summary>
/// Loads the built-in VS Code style colored file icon bundle (<c>Assets/FileIcons/file-icons.json</c>) once and
/// parses each icon's <see cref="SvgDocument"/> lazily on first use. NativeAOT-safe via source-generated JSON.
/// </summary>
public sealed partial class FileIconStore
{
    private const string ResourceName = "Octopus.App.Assets.FileIcons.file-icons.json";

    public static FileIconStore Instance { get; } = new();

    private readonly string _defaultFile = "file";
    private readonly string _defaultFolder = "folder";
    private readonly string _defaultFolderOpen = "folder-open";
    private readonly Dictionary<string, string> _fileNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _fileExtensions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _folderNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _lightVariants = new(StringComparer.Ordinal);
    private readonly HashSet<string> _knownIconIds = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, RawIcon> _rawIcons = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, FileIconGraphic?> _graphics = new(StringComparer.Ordinal);

    private FileIconStore()
    {
        try
        {
            using var stream = typeof(FileIconStore).Assembly.GetManifestResourceStream(ResourceName);
            if (stream is null)
            {
                return;
            }

            var bundle = JsonSerializer.Deserialize(stream, FileIconJsonContext.Default.RawBundle);
            if (bundle is null)
            {
                return;
            }

            if (!string.IsNullOrEmpty(bundle.DefaultFile)) _defaultFile = bundle.DefaultFile;
            if (!string.IsNullOrEmpty(bundle.DefaultFolder)) _defaultFolder = bundle.DefaultFolder;
            if (!string.IsNullOrEmpty(bundle.DefaultFolderOpen)) _defaultFolderOpen = bundle.DefaultFolderOpen;

            if (bundle.FileNames is not null)
            {
                foreach (var (k, v) in bundle.FileNames) _fileNames[k] = v;
            }

            if (bundle.FileExtensions is not null)
            {
                foreach (var (k, v) in bundle.FileExtensions) _fileExtensions[k] = v;
            }

            if (bundle.FolderNames is not null)
            {
                foreach (var (k, v) in bundle.FolderNames) _folderNames[k] = v;
            }

            if (bundle.LightVariants is not null)
            {
                foreach (var (k, v) in bundle.LightVariants) _lightVariants[k] = v;
            }

            if (bundle.Icons is not null)
            {
                foreach (var (k, v) in bundle.Icons)
                {
                    _knownIconIds.Add(k);
                    _rawIcons[k] = v;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException)
        {
            // Missing or broken resource falls back cleanly without crashing the app.
        }
    }

    public IReadOnlyCollection<string> AllIconIds => _knownIconIds;

    /// <summary>
    /// Resolves the icon key for a file or folder name using VS Code's 3-tier order:
    /// exact filename → longest compound extension → single extension → fallback.
    /// </summary>
    public string ResolveKey(string name, bool isDirectory, bool isExpanded = false)
    {
        if (string.IsNullOrEmpty(name))
        {
            return isDirectory ? (isExpanded ? _defaultFolderOpen : _defaultFolder) : _defaultFile;
        }

        if (isDirectory)
        {
            var trimmed = name.TrimEnd('/', '\\');
            if (_folderNames.TryGetValue(trimmed, out var folderIcon))
            {
                if (isExpanded)
                {
                    var openKey = folderIcon + "-open";
                    if (_knownIconIds.Contains(openKey))
                    {
                        return openKey;
                    }
                }

                return folderIcon;
            }

            return isExpanded ? _defaultFolderOpen : _defaultFolder;
        }

        if (_fileNames.TryGetValue(name, out var exact))
        {
            return exact;
        }

        var dot = name.IndexOf('.');
        while (dot >= 0 && dot < name.Length - 1)
        {
            var ext = name[(dot + 1)..];
            if (_fileExtensions.TryGetValue(ext, out var matched))
            {
                return matched;
            }

            dot = name.IndexOf('.', dot + 1);
        }

        return _defaultFile;
    }

    public FileIconGraphic? Get(string? key, bool isLight = false)
    {
        if (string.IsNullOrEmpty(key))
        {
            return null;
        }

        var resolved = isLight && _lightVariants.TryGetValue(key, out var lightKey) ? lightKey : key;
        return _graphics.GetOrAdd(resolved, ParseGraphic);
    }

    private FileIconGraphic? ParseGraphic(string id)
    {
        if (!_rawIcons.TryRemove(id, out var raw)
            || raw.ViewBox is not { Length: 4 } vb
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

            pathSpecs.Add(new SvgPathSpec(
                Data: p.D,
                Fill: p.Fill,
                EvenOdd: p.EvenOdd,
                Stroke: p.Stroke,
                StrokeWidth: p.StrokeWidth,
                Opacity: p.Opacity,
                Matrix: p.Matrix));
        }

        var document = SvgIconBuilder.Build(vb, pathSpecs, out var shapeCount, out _, out _);
        return document is null
            ? null
            : new FileIconGraphic(new Rect((float)vb[0], (float)vb[1], (float)vb[2], (float)vb[3]), document, shapeCount);
    }

    internal sealed class RawBundle
    {
        [JsonPropertyName("defaultFile")] public string? DefaultFile { get; set; }
        [JsonPropertyName("defaultFolder")] public string? DefaultFolder { get; set; }
        [JsonPropertyName("defaultFolderOpen")] public string? DefaultFolderOpen { get; set; }
        [JsonPropertyName("fileNames")] public Dictionary<string, string>? FileNames { get; set; }
        [JsonPropertyName("fileExtensions")] public Dictionary<string, string>? FileExtensions { get; set; }
        [JsonPropertyName("folderNames")] public Dictionary<string, string>? FolderNames { get; set; }
        [JsonPropertyName("lightVariants")] public Dictionary<string, string>? LightVariants { get; set; }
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
        [JsonPropertyName("s")] public string? Stroke { get; set; }
        [JsonPropertyName("sw")] public double? StrokeWidth { get; set; }
        [JsonPropertyName("eo")] public bool EvenOdd { get; set; }
        [JsonPropertyName("o")] public double? Opacity { get; set; }
        [JsonPropertyName("m")] public double[]? Matrix { get; set; }
    }

    [JsonSerializable(typeof(RawBundle))]
    internal sealed partial class FileIconJsonContext : JsonSerializerContext;
}
