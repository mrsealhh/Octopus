namespace Octopus.Platform;

/// <summary>Reports the operating system's preferred light/dark appearance and notifies when it changes.</summary>
public interface ISystemAppearance : IDisposable
{
    /// <summary>True when the operating system is currently configured for dark appearance.</summary>
    bool PrefersDark { get; }

    /// <summary>Raised whenever the operating system appearance flips between light and dark.</summary>
    event Action<bool>? PrefersDarkChanged;
}

/// <summary>Fallback <see cref="ISystemAppearance"/> used on hosts without native appearance integration.</summary>
public sealed class NoSystemAppearance : ISystemAppearance
{
    public bool PrefersDark => false;

    public event Action<bool>? PrefersDarkChanged
    {
        add { }
        remove { }
    }

    public void Dispose()
    {
    }
}
