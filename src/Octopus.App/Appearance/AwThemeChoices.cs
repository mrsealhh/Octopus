using System.Globalization;
using AwA.Arc;
using AwAUI;

namespace Octopus.App.Appearance;

/// <summary>Maps between Arc accent presets, seed colors, CSS hex strings, and persisted settings values.</summary>
public static class AwThemeChoices
{
    /// <summary>All eight Arc accent presets (Neutral plus seven chromatic accents).</summary>
    public static IReadOnlyList<ArcAccentPreset> AllAccents { get; } =
    [
        ArcAccentPreset.Neutral,
        ArcAccentPreset.Violet,
        ArcAccentPreset.Blue,
        ArcAccentPreset.Green,
        ArcAccentPreset.Amber,
        ArcAccentPreset.Orange,
        ArcAccentPreset.Coral,
        ArcAccentPreset.Rose,
    ];

    /// <summary>Returns the preset whose seed matches <paramref name="seed"/>, or null for a custom accent.</summary>
    public static string? AccentName(Color? seed)
    {
        if (seed is not { } s)
        {
            return null;
        }

        var r = ToByte(s.R);
        var g = ToByte(s.G);
        var b = ToByte(s.B);
        foreach (var preset in AllAccents)
        {
            var presetSeed = ArcPalette.GetSeed(preset);
            if (ToByte(presetSeed.R) == r && ToByte(presetSeed.G) == g && ToByte(presetSeed.B) == b)
            {
                return preset.ToString();
            }
        }

        return null;
    }

    /// <summary>Matches a preset enum value from a seed color, or returns null when custom.</summary>
    public static ArcAccentPreset? TryMatchPreset(Color? seed)
    {
        if (seed is not { } s)
        {
            return null;
        }

        var r = ToByte(s.R);
        var g = ToByte(s.G);
        var b = ToByte(s.B);
        foreach (var preset in AllAccents)
        {
            var presetSeed = ArcPalette.GetSeed(preset);
            if (ToByte(presetSeed.R) == r && ToByte(presetSeed.G) == g && ToByte(presetSeed.B) == b)
            {
                return preset;
            }
        }

        return null;
    }

    /// <summary>
    /// Parses a persisted <c>AppearanceSettings.Accent</c> value into a seed color.
    /// Accepts preset names (e.g. <c>Violet</c>), CSS <c>#RRGGBB</c>, and Avalonia's persisted <c>#AARRGGBB</c>.
    /// </summary>
    public static bool TryParseAccent(string? raw, out Color color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var trimmed = raw.Trim();
        if (Enum.TryParse<ArcAccentPreset>(trimmed, ignoreCase: true, out var preset))
        {
            color = ArcPalette.GetSeed(preset);
            return true;
        }

        if (trimmed[0] != '#')
        {
            return false;
        }

        var hex = trimmed.AsSpan(1);
        if (hex.Length == 6 && uint.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var rgb))
        {
            color = Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
            return true;
        }

        if (hex.Length == 8 && uint.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var argb))
        {
            // AppearanceSettings.Accent is persisted by Avalonia in #AARRGGBB order (e.g. #FF7747FF).
            var a = (byte)(argb >> 24);
            var r = (byte)(argb >> 16);
            var g = (byte)(argb >> 8);
            var b = (byte)argb;
            color = Color.FromRgba(r, g, b, a);
            return true;
        }

        return false;
    }

    /// <summary>Formats a color as <c>#AARRGGBB</c> to stay 100% compatible with existing <c>settings.json</c> files.</summary>
    public static string FormatSettingsAccent(Color color) =>
        $"#{ToByte(color.A):X2}{ToByte(color.R):X2}{ToByte(color.G):X2}{ToByte(color.B):X2}";

    /// <summary>Formats a color as lowercase CSS <c>#rrggbb</c> (or <c>#rrggbbaa</c> when alpha &lt; 255), matching <c>AwA.Arc</c>.</summary>
    public static string ToCssHex(Color color)
    {
        var r = ToByte(color.R);
        var g = ToByte(color.G);
        var b = ToByte(color.B);
        var a = ToByte(color.A);
        return a == 255 ? $"#{r:x2}{g:x2}{b:x2}" : $"#{r:x2}{g:x2}{b:x2}{a:x2}";
    }

    internal static byte ToByte(float channel) =>
        (byte)Math.Clamp(Math.Round(channel * 255.0), 0.0, 255.0);
}
