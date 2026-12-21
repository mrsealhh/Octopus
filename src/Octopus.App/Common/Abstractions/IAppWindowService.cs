namespace Octopus.App.Common.Abstractions;

/// <summary>UI-framework-agnostic main window presentation state.</summary>
public enum AppWindowState
{
    Normal = 0,
    Minimized = 1,
    Maximized = 2,
    FullScreen = 3,
    Hidden = 4,
}

/// <summary>UI-framework-agnostic 2D size in logical pixels.</summary>
public readonly record struct AppWindowSize(double Width, double Height);

/// <summary>UI-framework-agnostic window position and logical size.</summary>
public readonly record struct AppWindowBounds(double X, double Y, double Width, double Height);

/// <summary>UI-framework-agnostic main window lifecycle, foreground activation, and geometry abstraction.</summary>
public interface IAppWindowService
{
    bool HasMainWindow { get; }

    bool IsVisible { get; }

    bool IsActive { get; }

    bool IsHeadless { get; }

    AppWindowState State { get; }

    AppWindowSize ClientSize { get; }

    AppWindowBounds? Bounds { get; }

    event EventHandler? MainWindowChanged;

    void Show();

    void Hide();

    void Activate();

    void RestoreAndActivate();

    void Close();
}
