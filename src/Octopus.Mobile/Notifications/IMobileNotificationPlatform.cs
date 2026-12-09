namespace Octopus.Mobile.Notifications;

/// <summary>Current OS-level permission state for local system notifications.</summary>
public enum NotificationPermissionStatus
{
    Unknown = 0,
    Granted = 1,
    Denied = 2,
    NotDetermined = 3,
}

/// <summary>High-level category of a local background notification, controlling OS channel/priority and user filtering.</summary>
public enum MobileNotificationCategory
{
    Approval = 0,
    Completed = 1,
    Failed = 2,
}

/// <summary>
/// A local system notification to deliver while the mobile app is backgrounded.
/// </summary>
/// <param name="Identifier">Stable deduplication &amp; cancellation key (e.g. <c>{hostId}:{itemId}:{entryId ?? category}</c>).</param>
/// <param name="Category">Notification category (approval, completed, or failed).</param>
/// <param name="Title">Short headline shown in the notification shade.</param>
/// <param name="Body">Concise lock-screen-safe summary (never raw prompts, code, or secrets).</param>
/// <param name="DeepLinkUri"><c>octopus://session?…</c> URI opened when the user taps the notification.</param>
public sealed record MobileLocalNotification(
    string Identifier,
    MobileNotificationCategory Category,
    string Title,
    string Body,
    string DeepLinkUri);

/// <summary>
/// Platform seam for local OS notifications (Android <c>NotificationManagerCompat</c>, iOS <c>UNUserNotificationCenter</c>).
/// Headless tests and desktop preview use <see cref="NoOpMobileNotificationPlatform"/>.
/// </summary>
public interface IMobileNotificationPlatform
{
    Task<NotificationPermissionStatus> GetPermissionStatusAsync(CancellationToken cancellationToken = default);
    Task<NotificationPermissionStatus> RequestPermissionAsync(CancellationToken cancellationToken = default);
    void Show(MobileLocalNotification notification);
    void Cancel(string identifier);
    void CancelAll();
}

/// <summary>No-op notification platform used by headless tests and desktop preview heads.</summary>
public sealed class NoOpMobileNotificationPlatform : IMobileNotificationPlatform
{
    public static NoOpMobileNotificationPlatform Instance { get; } = new();

    public Task<NotificationPermissionStatus> GetPermissionStatusAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(NotificationPermissionStatus.Unknown);

    public Task<NotificationPermissionStatus> RequestPermissionAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(NotificationPermissionStatus.Unknown);

    public void Show(MobileLocalNotification notification) { }

    public void Cancel(string identifier) { }

    public void CancelAll() { }
}
