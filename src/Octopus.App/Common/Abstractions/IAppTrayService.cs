namespace Octopus.App.Common.Abstractions;

/// <summary>UI-framework-agnostic system tray icon state and visibility abstraction.</summary>
public interface IAppTrayService
{
    bool CanHideToTray { get; }

    bool HidesOnClose { get; }

    bool AsksOnClose { get; }

    bool IsVisible { get; set; }

    string? ToolTipText { get; set; }

    void ShowMainWindow();
}
