using Octopus.Core.Settings;

namespace Octopus.Storage;

/// <summary>Reads and writes settings.json and holds the settings of this run.</summary>
public interface ISettingsStore
{
    AppSettingsModel Current { get; }

    /// <summary>Raised after <see cref="Update"/> or <see cref="Load"/> changed <see cref="Current"/>.</summary>
    event EventHandler? Changed;

    /// <summary>Reads the file (synchronously: the theme of the first frame needs it). Defaults when missing or damaged.</summary>
    void Load();

    /// <summary>Changes <see cref="Current"/> and raises <see cref="Changed"/> at once; the file is written shortly after.</summary>
    void Update(Action<AppSettingsModel> mutate);

    /// <summary>
    /// Changes <see cref="Current"/> and schedules writing the file without raising <see cref="Changed"/>.
    /// Use for pure UI persistence (such as active tab or panel sizes) that no other subsystem subscribes to.
    /// </summary>
    void UpdateQuiet(Action<AppSettingsModel> mutate) => Update(mutate);

    /// <summary>Writes a change that is still waiting to be written, before returning (the end of the app).</summary>
    void Flush();
}
