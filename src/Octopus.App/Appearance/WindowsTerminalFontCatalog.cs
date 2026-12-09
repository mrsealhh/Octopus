using System.Text.Json;

namespace Octopus.App.Appearance;

/// <summary>Supplies fonts explicitly configured in Windows Terminal without changing the saved terminal choice.</summary>
public interface IWindowsTerminalFontCatalog
{
    IReadOnlyList<string> GetPreferredFontFamilies();
}

/// <summary>Reads Windows Terminal's user settings and fragment profiles on Windows; returns no fonts elsewhere.</summary>
public sealed class WindowsTerminalFontCatalog : IWindowsTerminalFontCatalog
{
    private const string PackageStatePath = "Packages/Microsoft.WindowsTerminal_8wekyb3d8bbwe/LocalState";
    private const string PreviewPackageStatePath = "Packages/Microsoft.WindowsTerminalPreview_8wekyb3d8bbwe/LocalState";
    private const string LegacyStatePath = "Microsoft/Windows Terminal";
    private const string ProgramDataFragmentsPath = "Microsoft/Windows Terminal/Fragments";

    private static readonly JsonDocumentOptions JsoncOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly EnumerationOptions FragmentEnumerationOptions = new()
    {
        IgnoreInaccessible = true,
        RecurseSubdirectories = true,
    };

    public IReadOnlyList<string> GetPreferredFontFamilies()
    {
        if (!OperatingSystem.IsWindows())
        {
            return [];
        }

        try
        {
            var fonts = new List<string>();
            var localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localData))
            {
                var packagedState = Path.Combine(localData, PackageStatePath);
                var previewState = Path.Combine(localData, PreviewPackageStatePath);
                var legacyState = Path.Combine(localData, LegacyStatePath);
                AddSettingsFonts(fonts, Path.Combine(packagedState, "settings.json"));
                AddSettingsFonts(fonts, Path.Combine(previewState, "settings.json"));
                AddSettingsFonts(fonts, Path.Combine(legacyState, "settings.json"));
                AddFragmentFonts(fonts, Path.Combine(packagedState, "Fragments"));
                AddFragmentFonts(fonts, Path.Combine(previewState, "Fragments"));
                AddFragmentFonts(fonts, Path.Combine(legacyState, "Fragments"));
            }

            var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            if (!string.IsNullOrWhiteSpace(programData))
            {
                AddFragmentFonts(fonts, Path.Combine(programData, ProgramDataFragmentsPath));
            }

            return fonts;
        }
        catch (Exception)
        {
            return [];
        }
    }

    internal static IReadOnlyList<string> ReadFromFiles(string? settingsPath, IEnumerable<string> fragmentPaths)
    {
        var fonts = new List<string>();
        AddSettingsFonts(fonts, settingsPath);
        foreach (var fragment in fragmentPaths.Order(StringComparer.OrdinalIgnoreCase))
        {
            AddFragmentFonts(fonts, fragment);
        }
        return fonts;
    }

    private static void AddSettingsFonts(List<string> fonts, string? settingsPath)
    {
        using var document = ReadJson(settingsPath);
        if (document is null || document.RootElement.ValueKind != JsonValueKind.Object)
        {
            return;
        }
        if (!document.RootElement.TryGetProperty("profiles", out var profiles))
        {
            return;
        }

        if (profiles.ValueKind == JsonValueKind.Object)
        {
            if (profiles.TryGetProperty("defaults", out var defaults))
            {
                AddFace(fonts, defaults);
            }
            if (profiles.TryGetProperty("list", out var list))
            {
                AddProfiles(fonts, list);
            }
        }
        else if (profiles.ValueKind == JsonValueKind.Array)
        {
            // Older Windows Terminal settings.json files stored "profiles" directly as an array.
            AddProfiles(fonts, profiles);
        }
    }

    private static void AddFragmentFonts(List<string> fonts, string? fragmentPath)
    {
        if (string.IsNullOrWhiteSpace(fragmentPath))
        {
            return;
        }

        if (Directory.Exists(fragmentPath))
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(fragmentPath, "*.json", FragmentEnumerationOptions)
                             .Order(StringComparer.OrdinalIgnoreCase))
                {
                    AddFragmentFonts(fonts, file);
                }
            }
            catch (Exception)
            {
                // A missing or unreadable fragment directory must not hide fonts from readable fragments.
            }
            return;
        }

        using var document = ReadJson(fragmentPath);
        if (document is null || document.RootElement.ValueKind != JsonValueKind.Object)
        {
            return;
        }
        if (document.RootElement.TryGetProperty("profiles", out var profiles))
        {
            AddProfiles(fonts, profiles);
        }
    }

    private static void AddProfiles(List<string> fonts, JsonElement profiles)
    {
        if (profiles.ValueKind != JsonValueKind.Array)
        {
            return;
        }
        foreach (var profile in profiles.EnumerateArray())
        {
            AddFace(fonts, profile);
        }
    }

    private static void AddFace(List<string> fonts, JsonElement profile)
    {
        if (profile.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        string? face = null;
        if (profile.TryGetProperty("font", out var font)
            && font.ValueKind == JsonValueKind.Object
            && font.TryGetProperty("face", out var faceElement)
            && faceElement.ValueKind == JsonValueKind.String)
        {
            face = faceElement.GetString();
        }

        if (string.IsNullOrWhiteSpace(face)
            && profile.TryGetProperty("fontFace", out var legacyFace)
            && legacyFace.ValueKind == JsonValueKind.String)
        {
            face = legacyFace.GetString();
        }

        if (string.IsNullOrWhiteSpace(face))
        {
            return;
        }

        var name = face.Trim();
        if (fonts.Any(fontName => string.Equals(fontName, name, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }
        fonts.Add(name);
    }

    private static JsonDocument? ReadJson(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        try
        {
            // Windows Terminal may rewrite its settings while the picker is open.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonDocument.Parse(stream, JsoncOptions);
        }
        catch (Exception)
        {
            return null;
        }
    }
}
