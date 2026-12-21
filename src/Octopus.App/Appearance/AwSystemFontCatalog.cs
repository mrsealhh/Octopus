using System.Buffers.Binary;
using System.Text;

namespace Octopus.App.Appearance;

/// <summary>Enumerates locally installed font families for interface and terminal customization.</summary>
public interface ISystemFontCatalog
{
    IReadOnlyList<string> GetInstalledFontFamilies();

    IReadOnlyList<string> GetMonospacedFontFamilies();
}

/// <summary>
/// NativeAOT-safe OS font directory catalog scanning platform font roots and parsing OpenType/TrueType
/// (<c>.ttf</c>, <c>.otf</c>, <c>.ttc</c>, <c>.otc</c>) family metadata and fixed-pitch flags without
/// reflection or native GUI toolkit dependencies.
/// </summary>
public sealed class AwSystemFontCatalog : ISystemFontCatalog
{
    private const uint TrueTypeTag = 0x00010000;
    private const uint OpenTypeCffTag = 0x4F54544F; // 'OTTO'
    private const uint TrueTag = 0x74727565;        // 'true'
    private const uint CollectionTag = 0x74746366;  // 'ttcf'
    private const uint NameTableTag = 0x6E616D65;   // 'name'
    private const uint PostTableTag = 0x706F7374;   // 'post'
    private const uint Os2TableTag = 0x4F532F32;    // 'OS/2'

    private const int MaxCollectionFontsToProbe = 32;
    private const int MaxTableRecords = 128;

    private static readonly string[] MonospaceNameMarkers =
    [
        "mono",
        "code",
        "console",
        "courier",
        "menlo",
        "monaco",
        "consolas",
        "iosevka",
        "hack",
        "fira",
        "cascadia",
        "jetbrains",
        "meslo",
        "terminus",
        "inconsolata",
        "source code",
        "sarasa",
        "fixed",
        "proggy",
        "fantasque",
        "victor",
        "maple",
        "berkeley",
        "pragmata",
        "input",
    ];

    private static readonly HashSet<string> FontFileExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ttf",
        ".otf",
        ".ttc",
        ".otc",
    };

    private readonly Func<IReadOnlyList<string>> _directoriesProvider;
    private readonly Lock _cacheLock = new();
    private IReadOnlyList<string>? _installedFonts;
    private IReadOnlyList<string>? _monospacedFonts;

    public AwSystemFontCatalog()
        : this(GetDefaultFontDirectories)
    {
    }

    public AwSystemFontCatalog(IEnumerable<string> fontDirectories)
    {
        ArgumentNullException.ThrowIfNull(fontDirectories);
        var copy = fontDirectories.Where(static d => !string.IsNullOrWhiteSpace(d)).ToArray();
        _directoriesProvider = () => copy;
    }

    private AwSystemFontCatalog(Func<IReadOnlyList<string>> directoriesProvider)
    {
        _directoriesProvider = directoriesProvider;
    }

    /// <summary>Shared process-wide font catalog scanning the current OS font directories.</summary>
    public static AwSystemFontCatalog Shared { get; } = new();

    /// <summary>Returns the default OS font directories scanned on macOS, Windows, or Linux.</summary>
    public static IReadOnlyList<string> GetDefaultFontDirectories()
    {
        var dirs = new List<string>(4);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        if (OperatingSystem.IsMacOS())
        {
            dirs.Add("/System/Library/Fonts");
            dirs.Add("/Library/Fonts");
            if (!string.IsNullOrWhiteSpace(home))
            {
                dirs.Add(Path.Combine(home, "Library", "Fonts"));
            }
        }
        else if (OperatingSystem.IsWindows())
        {
            var windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            dirs.Add(string.IsNullOrWhiteSpace(windowsDir)
                ? @"C:\Windows\Fonts"
                : Path.Combine(windowsDir, "Fonts"));

            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                dirs.Add(Path.Combine(localAppData, "Microsoft", "Windows", "Fonts"));
            }
        }
        else
        {
            dirs.Add("/usr/share/fonts");
            dirs.Add("/usr/local/share/fonts");
            if (!string.IsNullOrWhiteSpace(home))
            {
                dirs.Add(Path.Combine(home, ".local", "share", "fonts"));
                dirs.Add(Path.Combine(home, ".fonts"));
            }
        }

        return dirs;
    }

    /// <summary>
    /// Trims, removes blank entries, macOS private dot-prefixed system families, and Windows vertical CJK families
    /// (<c>@*</c>), deduplicates case-insensitively, and sorts alphabetically.
    /// </summary>
    public static IReadOnlyList<string> FilterAndSort(IEnumerable<string?> rawNames)
    {
        ArgumentNullException.ThrowIfNull(rawNames);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        foreach (var raw in rawNames)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var name = raw.Trim();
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

        EnsureScanned();
        return Volatile.Read(ref _installedFonts) ?? [];
    }

    public IReadOnlyList<string> GetMonospacedFontFamilies()
    {
        var cached = Volatile.Read(ref _monospacedFonts);
        if (cached is not null)
        {
            return cached;
        }

        EnsureScanned();
        return Volatile.Read(ref _monospacedFonts) ?? [];
    }

    /// <summary>Clears cached UI and monospace font lists so the next lookup rescans OS font directories.</summary>
    public void InvalidateCache()
    {
        lock (_cacheLock)
        {
            Volatile.Write(ref _installedFonts, null);
            Volatile.Write(ref _monospacedFonts, null);
        }
    }

    private void EnsureScanned()
    {
        lock (_cacheLock)
        {
            if (_installedFonts is not null && _monospacedFonts is not null)
            {
                return;
            }

            var allFamilies = new List<string>();
            var monoFamilies = new List<string>();

            var directories = _directoriesProvider();
            var enumerationOptions = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.System,
            };

            foreach (var dir in directories)
            {
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                {
                    continue;
                }

                IEnumerable<string> files;
                try
                {
                    files = Directory.EnumerateFiles(dir, "*", enumerationOptions);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                foreach (var filePath in files)
                {
                    var ext = Path.GetExtension(filePath);
                    if (!FontFileExtensions.Contains(ext))
                    {
                        continue;
                    }

                    ProbeFontFile(filePath, allFamilies, monoFamilies);
                }
            }

            var sortedAll = FilterAndSort(allFamilies);
            var sortedMono = FilterAndSort(monoFamilies);
            Volatile.Write(ref _installedFonts, sortedAll);
            Volatile.Write(ref _monospacedFonts, sortedMono);
        }
    }

    private static void ProbeFontFile(string filePath, List<string> allFamilies, List<string> monoFamilies)
    {
        var extractedAny = false;
        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            Span<byte> header = stackalloc byte[12];
            if (stream.ReadAtLeast(header, 12, throwOnEndOfStream: false) < 12)
            {
                return;
            }

            var tag = BinaryPrimitives.ReadUInt32BigEndian(header);
            if (tag == CollectionTag)
            {
                var count = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(header[8..12]), MaxCollectionFontsToProbe);
                var offsets = new uint[count];
                Span<byte> offsetBuf = stackalloc byte[4];
                for (var i = 0; i < count; i++)
                {
                    if (stream.ReadAtLeast(offsetBuf, 4, throwOnEndOfStream: false) < 4)
                    {
                        count = i;
                        break;
                    }

                    offsets[i] = BinaryPrimitives.ReadUInt32BigEndian(offsetBuf);
                }

                for (var i = 0; i < count; i++)
                {
                    if (TryReadSfntFace(stream, offsets[i], out var family, out var isFixedPitch))
                    {
                        extractedAny = true;
                        AddDiscoveredFamily(family, isFixedPitch, allFamilies, monoFamilies);
                    }
                }
            }
            else if (tag is TrueTypeTag or OpenTypeCffTag or TrueTag)
            {
                if (TryReadSfntFace(stream, 0, out var family, out var isFixedPitch))
                {
                    extractedAny = true;
                    AddDiscoveredFamily(family, isFixedPitch, allFamilies, monoFamilies);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException)
        {
        }

        if (!extractedAny)
        {
            var fallback = CleanFallbackFileName(Path.GetFileNameWithoutExtension(filePath));
            if (!string.IsNullOrWhiteSpace(fallback))
            {
                AddDiscoveredFamily(fallback, isFixedPitch: false, allFamilies, monoFamilies);
            }
        }
    }

    private static void AddDiscoveredFamily(
        string family,
        bool isFixedPitch,
        List<string> allFamilies,
        List<string> monoFamilies)
    {
        if (string.IsNullOrWhiteSpace(family))
        {
            return;
        }

        allFamilies.Add(family);
        if (isFixedPitch || LooksLikeMonospaceName(family))
        {
            monoFamilies.Add(family);
        }
    }

    private static bool TryReadSfntFace(FileStream stream, long faceOffset, out string familyName, out bool isFixedPitch)
    {
        familyName = string.Empty;
        isFixedPitch = false;

        if (faceOffset < 0 || faceOffset + 12 > stream.Length)
        {
            return false;
        }

        stream.Seek(faceOffset, SeekOrigin.Begin);
        Span<byte> sfntHeader = stackalloc byte[12];
        if (stream.ReadAtLeast(sfntHeader, 12, throwOnEndOfStream: false) < 12)
        {
            return false;
        }

        var sfntTag = BinaryPrimitives.ReadUInt32BigEndian(sfntHeader);
        if (sfntTag is not (TrueTypeTag or OpenTypeCffTag or TrueTag))
        {
            return false;
        }

        var numTables = Math.Min((int)BinaryPrimitives.ReadUInt16BigEndian(sfntHeader[4..6]), MaxTableRecords);
        var nameOffset = -1L;
        var nameLength = 0U;
        var postOffset = -1L;
        var postLength = 0U;
        var os2Offset = -1L;
        var os2Length = 0U;

        Span<byte> record = stackalloc byte[16];
        for (var i = 0; i < numTables; i++)
        {
            if (stream.ReadAtLeast(record, 16, throwOnEndOfStream: false) < 16)
            {
                break;
            }

            var tableTag = BinaryPrimitives.ReadUInt32BigEndian(record);
            var tableOffset = BinaryPrimitives.ReadUInt32BigEndian(record[8..12]);
            var tableLength = BinaryPrimitives.ReadUInt32BigEndian(record[12..16]);

            if (tableTag == NameTableTag)
            {
                nameOffset = tableOffset;
                nameLength = tableLength;
            }
            else if (tableTag == PostTableTag)
            {
                postOffset = tableOffset;
                postLength = tableLength;
            }
            else if (tableTag == Os2TableTag)
            {
                os2Offset = tableOffset;
                os2Length = tableLength;
            }
        }

        if (nameOffset < 0 || nameLength < 6 || nameOffset + nameLength > stream.Length)
        {
            return false;
        }

        familyName = ReadFamilyNameFromNameTable(stream, nameOffset, nameLength);
        if (string.IsNullOrWhiteSpace(familyName))
        {
            return false;
        }

        if (postOffset >= 0 && postLength >= 16 && postOffset + 16 <= stream.Length)
        {
            stream.Seek(postOffset + 12, SeekOrigin.Begin);
            Span<byte> fixedBuf = stackalloc byte[4];
            if (stream.ReadAtLeast(fixedBuf, 4, throwOnEndOfStream: false) == 4
                && BinaryPrimitives.ReadUInt32BigEndian(fixedBuf) != 0)
            {
                isFixedPitch = true;
            }
        }

        if (!isFixedPitch && os2Offset >= 0 && os2Length >= 42 && os2Offset + 42 <= stream.Length)
        {
            // OS/2 panose starts at byte offset 32; panose[3] (bProportion) == 9 means Monospaced.
            stream.Seek(os2Offset + 35, SeekOrigin.Begin);
            var bProportion = stream.ReadByte();
            if (bProportion == 9)
            {
                isFixedPitch = true;
            }
        }

        return true;
    }

    private static string ReadFamilyNameFromNameTable(FileStream stream, long tableOffset, uint tableLength)
    {
        var maxRead = (int)Math.Min(tableLength, 256 * 1024);
        var buffer = new byte[maxRead];
        stream.Seek(tableOffset, SeekOrigin.Begin);
        var read = stream.ReadAtLeast(buffer, maxRead, throwOnEndOfStream: false);
        if (read < 6)
        {
            return string.Empty;
        }

        var count = BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(2, 2));
        var stringStorageOffset = BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(4, 2));

        string? preferredFamily = null;
        string? legacyFamily = null;
        var preferredPriority = -1;
        var legacyPriority = -1;

        for (var i = 0; i < count; i++)
        {
            var recPos = 6 + (i * 12);
            if (recPos + 12 > read)
            {
                break;
            }

            var platformId = BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(recPos, 2));
            var encodingId = BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(recPos + 2, 2));
            var languageId = BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(recPos + 4, 2));
            var nameId = BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(recPos + 6, 2));
            if (nameId is not (1 or 16))
            {
                continue;
            }

            var length = BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(recPos + 8, 2));
            var strOffset = BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(recPos + 10, 2));
            var start = stringStorageOffset + strOffset;
            if (length == 0 || start < 0 || start + length > read)
            {
                continue;
            }

            var decoded = DecodeNameString(buffer.AsSpan(start, length), platformId, encodingId);
            if (string.IsNullOrWhiteSpace(decoded))
            {
                continue;
            }

            var priority = ScoreNameRecord(platformId, languageId);
            if (nameId == 16 && priority > preferredPriority)
            {
                preferredPriority = priority;
                preferredFamily = decoded.Trim();
            }
            else if (nameId == 1 && priority > legacyPriority)
            {
                legacyPriority = priority;
                legacyFamily = decoded.Trim();
            }
        }

        return !string.IsNullOrWhiteSpace(preferredFamily) ? preferredFamily : (legacyFamily ?? string.Empty);
    }

    private static string DecodeNameString(ReadOnlySpan<byte> bytes, ushort platformId, ushort encodingId)
    {
        if (platformId == 3 || platformId == 0 || (platformId == 2 && encodingId == 1))
        {
            return Encoding.BigEndianUnicode.GetString(bytes);
        }

        if (platformId == 1 && encodingId == 0)
        {
            return Encoding.Latin1.GetString(bytes);
        }

        return string.Empty;
    }

    private static int ScoreNameRecord(ushort platformId, ushort languageId)
    {
        var score = platformId switch
        {
            3 => 30,
            0 => 20,
            1 => 10,
            _ => 0,
        };

        if (languageId is 0x0409 or 0)
        {
            score += 5;
        }

        return score;
    }

    private static bool LooksLikeMonospaceName(string familyName)
    {
        foreach (var marker in MonospaceNameMarkers)
        {
            if (familyName.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string CleanFallbackFileName(string? stem)
    {
        if (string.IsNullOrWhiteSpace(stem))
        {
            return string.Empty;
        }

        var cleaned = stem.Replace('_', ' ').Trim();
        var dashIndex = cleaned.IndexOf('-', StringComparison.Ordinal);
        if (dashIndex > 2)
        {
            cleaned = cleaned[..dashIndex].Trim();
        }

        return cleaned;
    }
}
