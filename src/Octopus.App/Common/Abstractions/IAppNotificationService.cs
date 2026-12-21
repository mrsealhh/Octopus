namespace Octopus.App.Common.Abstractions;

/// <summary>Payload for an OS-level desktop notification.</summary>
public sealed record AppNotificationRequest(
    string Title,
    string Body,
    bool PlaySound = true,
    string? ActionId = null);

/// <summary>UI-framework-agnostic OS notification abstraction.</summary>
public interface IAppNotificationService
{
    event EventHandler<string?>? Activated;

    void Initialize();

    void Send(AppNotificationRequest notification);

    void Send(string title, string body, bool playSound = true, string? actionId = null) =>
        Send(new AppNotificationRequest(title, body, playSound, actionId));
}
