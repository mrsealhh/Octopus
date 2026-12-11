using Avalonia.Media;
using SkiaSharp;

namespace Octopus.App.Appearance;

/// <summary>Enumerates locally installed font families for interface and terminal customization.</summary>
public interface ISystemFontCatalog
{
    IReadOnlyList<string> GetInstalledFontFamilies();
    IReadOnlyList<string> GetMonospacedFontFamilies() => GetInstalledFontFamilies();
}

/// <summary>Reads locally installed font families from Avalonia's <see cref="FontManager"/> and Skia.</summary>
public sealed class SystemFontCatalog : ISystemFontCatalog
{
    private const string MonospaceProbeSample = "ilmW0 ";
    private const float MonospaceProbeSize = 16f;
    private const float MonospaceWidthTolerance = 0.01f;

    private readonly Lock _installedLock = new();
    private readonly Lock _monospacedLock = new();
    private IReadOnlyList<string>? _installedFonts;
    private IReadOnlyList<string>? _monospacedFonts;

    /// <summary>
    /// Trims, removes blank entries and macOS private dot-prefixed system families, deduplicates case-insensitively,
    /// and sorts alphabetically.
    /// </summary>
    public static IReadOnlyList<string> FilterAndSort(IEnumerable<string?> rawNames)
    {
        HashSet<string> seen = [with(StringComparer.OrdinalIgnoreCase)];
        var list = new List<string>();
        foreach (var raw in rawNames)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }
            var name = raw.Trim();
            // Skip macOS CoreText internal hidden fonts (e.g. ".AppleSystemUIFont") and Windows vertical CJK fonts ("@Microsoft YaHei").
            if (name.StartsWith('.') || name.StartsWith('@'))
            {
                continue;
            }
            if (seen.Add(name))
            {
                list.Add(name);
            }
        }
        list.Sort(StringComparer.CurrentCultureIgnoreCase);
        return list;
    }

    public IReadOnlyList<string> GetInstalledFontFamilies()
    {
        var cached = Volatile.Read(ref _installedFonts);
        if (cached is not null)
        {
            return cached;
        }

        lock (_installedLock)
        {
            if (_installedFonts is not null)
            {
                return _installedFonts;
            }

            try
            {
                var fonts = FontManager.Current?.SystemFonts;
                if (fonts is null)
                {
                    return [];
                }
                var filtered = FilterAndSort(fonts.Select(f => f.Name));
                if (filtered.Count > 0)
                {
                    Volatile.Write(ref _installedFonts, filtered);
                }
                return filtered;
            }
            catch (Exception)
            {
                return [];
            }
        }
    }

    /// <summary>Lists only monospace families, leaving the interface font catalog unrestricted.</summary>
    public IReadOnlyList<string> GetMonospacedFontFamilies()
    {
        var cached = Volatile.Read(ref _monospacedFonts);
        if (cached is not null)
        {
            return cached;
        }

        lock (_monospacedLock)
        {
            if (_monospacedFonts is not null)
            {
                return _monospacedFonts;
            }

            if (TryReadMonospacedFontFamilies(out var fonts))
            {
                if (fonts.Count > 0)
                {
                    Volatile.Write(ref _monospacedFonts, fonts);
                }
                return fonts;
            }

            return [];
        }
    }

    /// <summary>
    /// Detects monospace typefaces via <see cref="SKTypeface.IsFixedPitch"/> or equal positive advance widths across
    /// representative ASCII glyphs, so Nerd Fonts and CJK monospace families with an unset fixed-pitch flag still match.
    /// </summary>
    internal static bool IsMonospacedTypeface(SKTypeface typeface)
    {
        if (typeface.IsFixedPitch)
        {
            return true;
        }

        using var font = new SKFont(typeface, MonospaceProbeSize);
        Span<ushort> glyphs = stackalloc ushort[MonospaceProbeSample.Length];
        font.GetGlyphs(MonospaceProbeSample.AsSpan(), glyphs);
        for (var i = 0; i < glyphs.Length; i++)
        {
            if (glyphs[i] == 0)
            {
                return false;
            }
        }

        Span<float> widths = stackalloc float[MonospaceProbeSample.Length];
        font.GetGlyphWidths(glyphs, widths, Span<SKRect>.Empty);
        var expected = widths[0];
        if (!float.IsFinite(expected) || expected <= 0f)
        {
            return false;
        }

        for (var i = 1; i < widths.Length; i++)
        {
            var width = widths[i];
            if (!float.IsFinite(width) || MathF.Abs(width - expected) > MonospaceWidthTolerance)
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryReadMonospacedFontFamilies(out IReadOnlyList<string> monospaced)
    {
        try
        {
            var manager = SKFontManager.Default;
            if (manager is null)
            {
                monospaced = [];
                return false;
            }

            // Filter blank, macOS private (.SF*), and Windows vertical (@*) names before probing Skia, and dispose
            // every SKTypeface immediately so Avalonia's global glyph typeface cache is never polluted.
            var candidates = FilterAndSort(manager.FontFamilies);
            var result = new List<string>();
            foreach (var name in candidates)
            {
                try
                {
                    using var typeface = manager.MatchFamily(name);
                    if (typeface is not null && IsMonospacedTypeface(typeface))
                    {
                        result.Add(name);
                    }
                }
                catch (Exception)
                {
                    // Skip unreadable or corrupt fonts so one bad family never aborts the entire scan.
                }
            }

            monospaced = result;
            return true;
        }
        catch (Exception)
        {
            monospaced = [];
            return false;
        }
    }
}
