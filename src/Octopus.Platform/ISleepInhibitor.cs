namespace Octopus.Platform;

/// <summary>
/// Prevents the operating system from entering idle sleep while held active (macOS IOKit
/// <c>IOPMAssertionCreateWithName</c>, Windows <c>PowerCreateRequest</c>, Linux <c>systemd-inhibit</c> /
/// <c>gnome-session-inhibit</c> / <c>kde-inhibit</c>). Does not override explicit lid close or manual sleep.
/// </summary>
public interface ISleepInhibitor : IDisposable
{
    /// <summary>Default assertion reason reported to OS power diagnostics (e.g. <c>pmset -g assertions</c>, <c>powercfg /requests</c>).</summary>
    const string DefaultReason = "Octopus is keeping the system awake";

    /// <summary>Whether idle-sleep inhibition is supported on the current machine.</summary>
    bool IsSupported { get; }

    /// <summary>Whether an idle-sleep assertion is currently held active.</summary>
    bool IsActive { get; }

    /// <summary>
    /// Enables or disables idle-sleep prevention. Safe to call repeatedly with the same state and from any thread.
    /// Returns true when the requested state is now active (or already was); returns false if unsupported or if the OS
    /// rejected the request. Never throws.
    /// </summary>
    bool SetActive(bool active, string? reason = null);
}

/// <summary>No-op stand-in for tests or environments where idle-sleep inhibition is unsupported.</summary>
public sealed class NoSleepInhibitor : ISleepInhibitor
{
    public bool IsSupported => false;

    public bool IsActive => false;

    public bool SetActive(bool active, string? reason = null) => !active;

    public void Dispose()
    {
    }
}
