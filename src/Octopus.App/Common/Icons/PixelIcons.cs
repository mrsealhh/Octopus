using System.Text.Json;

namespace Octopus.App.Common.Icons;

/// <summary>One filled rectangle of a pixel icon, in pixels of its 24 x 24 grid.</summary>
public readonly record struct PixelRect(int X, int Y, int Width, int Height);

/// <summary>
/// A built-in pixel icon a project square can show: a 24 x 24 bitmap kept as merged filled rectangles
/// so it can be drawn cleanly at whole multiples of its pixel size.
/// </summary>
public sealed class PixelIcon
{
    public const int Size = 24;

    private readonly uint[] _rows;
    private IReadOnlyList<PixelRect>? _rects;

    internal PixelIcon(string id, string name, string category, string source, uint[] rows)
    {
        Id = id;
        Name = name;
        Category = category;
        Source = source;
        _rows = rows;
    }

    /// <summary>Unique: the pixelarticons name, or "hn-" and the HackerNoon name.</summary>
    public string Id { get; }

    /// <summary>The English name the search matches ("t-rex").</summary>
    public string Name { get; }

    /// <summary>One of <see cref="PixelIcons.Categories"/>.</summary>
    public string Category { get; }

    /// <summary>"pixelarticons" or "hackernoon".</summary>
    public string Source { get; }

    public IReadOnlyList<PixelRect> Rects => _rects ??= Merge(_rows);

    /// <summary>Whether the pixel at column <paramref name="x"/>, row <paramref name="y"/> is set.</summary>
    public bool this[int x, int y] => (_rows[y] >> (Size - 1 - x) & 1) != 0;

    /// <summary>The set pixels as rectangles: runs of a row joined with the same run of the rows below.</summary>
    private static List<PixelRect> Merge(uint[] rows)
    {
        var done = new List<PixelRect>();
        List<PixelRect> open = [with(capacity: 8)];
        List<PixelRect> next = [with(capacity: 8)];
        for (var y = 0; y < Size; y++)
        {
            var row = rows[y];
            for (var x = 0; x < Size;)
            {
                if ((row >> (Size - 1 - x) & 1) == 0)
                {
                    x++;
                    continue;
                }

                var start = x;
                while (x < Size && (row >> (Size - 1 - x) & 1) != 0)
                {
                    x++;
                }

                var width = x - start;
                var matched = false;
                for (var i = 0; i < open.Count; i++)
                {
                    var rect = open[i];
                    if (rect.X == start && rect.Width == width)
                    {
                        next.Add(rect with { Height = rect.Height + 1 });
                        open.RemoveAt(i);
                        matched = true;
                        break;
                    }
                }

                if (!matched)
                {
                    next.Add(new PixelRect(start, y, width, 1));
                }
            }

            done.AddRange(open);
            open.Clear();
            (open, next) = (next, open);
        }

        done.AddRange(open);
        return done;
    }
}

/// <summary>
/// Built-in pixel icons loaded once from embedded <c>Assets/PixelIcons/pixel-icons.json</c>.
/// Projects store one as <c>pixel:&lt;id&gt;</c> alongside Lucide icon names.
/// </summary>
public static class PixelIcons
{
    public const string Prefix = "pixel:";
    private const string ResourceName = "Octopus.App.Assets.PixelIcons.pixel-icons.json";

    /// <summary>The categories, in the order the icon picker shows them.</summary>
    public static IReadOnlyList<string> Categories { get; } = ["fun", "nature", "life", "work", "dev", "brands", "letters", "other"];

    private static readonly Lazy<(IReadOnlyList<PixelIcon> All, Dictionary<string, PixelIcon> ById)> Icons = new(Load);

    public static IReadOnlyList<PixelIcon> All => Icons.Value.All;

    public static PixelIcon? Find(string? id) => id is not null && Icons.Value.ById.TryGetValue(id, out var icon) ? icon : null;

    /// <summary>The pixel icon a stored value names ("pixel:t-rex"); null for anything else.</summary>
    public static PixelIcon? Parse(string? stored) =>
        stored is not null && stored.StartsWith(Prefix, StringComparison.Ordinal) ? Find(stored[Prefix.Length..]) : null;

    /// <summary>The value to store for the icon.</summary>
    public static string Reference(PixelIcon icon)
    {
        ArgumentNullException.ThrowIfNull(icon);
        return Prefix + icon.Id;
    }

    private static (IReadOnlyList<PixelIcon>, Dictionary<string, PixelIcon>) Load()
    {
        var list = new List<PixelIcon>();
        var byId = new Dictionary<string, PixelIcon>(StringComparer.Ordinal);
        try
        {
            using var stream = typeof(PixelIcons).Assembly.GetManifestResourceStream(ResourceName);
            if (stream is null)
            {
                return (list, byId);
            }

            using var document = JsonDocument.Parse(stream);
            foreach (var entry in document.RootElement.GetProperty("icons").EnumerateArray())
            {
                var id = entry.GetProperty("id").GetString();
                var bits = Convert.FromBase64String(entry.GetProperty("bits").GetString() ?? "");
                if (string.IsNullOrEmpty(id) || bits.Length != PixelIcon.Size * 3 || byId.ContainsKey(id))
                {
                    continue;
                }

                var rows = new uint[PixelIcon.Size];
                for (var y = 0; y < PixelIcon.Size; y++)
                {
                    rows[y] = (uint)(bits[y * 3] << 16 | bits[y * 3 + 1] << 8 | bits[y * 3 + 2]);
                }

                var icon = new PixelIcon(
                    id,
                    entry.GetProperty("name").GetString() ?? id,
                    entry.GetProperty("category").GetString() ?? "other",
                    entry.GetProperty("source").GetString() ?? "",
                    rows);
                list.Add(icon);
                byId[id] = icon;
            }
        }
        catch (Exception e) when (e is IOException or JsonException or FormatException or KeyNotFoundException or InvalidOperationException)
        {
            // No icons rather than no app: the picker then offers the line icons only.
        }

        return (list, byId);
    }
}
