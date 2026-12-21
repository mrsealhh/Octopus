namespace Octopus.Platform;

/// <summary>
/// Prevents macOS App Nap from throttling background timers and standing network connections (such as the relay host
/// control WebSocket) while the app is minimized or hidden in the menu bar. Does not block explicit sleep or lid close.
/// </summary>
public interface IAppNapInhibitor : IDisposable
{
    /// <summary>Default diagnostic reason reported to OS activity monitors.</summary>
    const string DefaultReason = "Octopus is keeping remote host connectivity active";

    /// <summary>Whether App Nap inhibition is supported on the current operating system.</summary>
    bool IsSupported { get; }

    /// <summary>Whether an App Nap inhibition activity token is currently held.</summary>
    bool IsActive { get; }

    /// <summary>
    /// Enables or disables App Nap inhibition. Safe to call repeatedly and from any thread. Never throws.
    /// </summary>
    bool SetActive(bool active, string? reason = null);
}

/// <summary>No-op stand-in for platforms without macOS App Nap (Windows, Linux, tests).</summary>
public sealed class NoAppNapInhibitor : IAppNapInhibitor
{
    public bool IsSupported => false;

    public bool IsActive => false;

    public bool SetActive(bool active, string? reason = null) => !active;

    public void Dispose()
    {
    }
}
