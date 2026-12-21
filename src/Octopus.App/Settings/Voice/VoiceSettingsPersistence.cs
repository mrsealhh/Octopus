using System.Text.Json;
using System.Text.Json.Serialization;

namespace Octopus.App.Settings.Voice;

internal sealed class VoiceInputPreferences
{
    public bool Enabled { get; set; } = true;
    public string Engine { get; set; } = "whisper-local";
    public string SpokenLanguage { get; set; } = "auto";
    public string InputDevice { get; set; } = "default";
    public bool AutoSend { get; set; }
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(VoiceInputPreferences))]
internal sealed partial class VoiceSettingsJsonContext : JsonSerializerContext;

internal static class VoiceSettingsPersistence
{
    private const string FileName = "voice-settings.json";

    public static VoiceInputPreferences Load(string? dataDirectory)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory))
        {
            return new VoiceInputPreferences();
        }

        var path = Path.Combine(dataDirectory, FileName);
        if (!File.Exists(path))
        {
            return new VoiceInputPreferences();
        }

        try
        {
            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize(json, VoiceSettingsJsonContext.Default.VoiceInputPreferences)
                ?? new VoiceInputPreferences();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new VoiceInputPreferences();
        }
    }

    public static void Save(string? dataDirectory, VoiceInputPreferences prefs)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory))
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(dataDirectory);
            var path = Path.Combine(dataDirectory, FileName);
            var temp = path + ".tmp";
            var json = JsonSerializer.Serialize(prefs, VoiceSettingsJsonContext.Default.VoiceInputPreferences);
            File.WriteAllText(temp, json);
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
