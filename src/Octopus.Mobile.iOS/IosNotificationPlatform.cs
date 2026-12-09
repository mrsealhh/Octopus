using Octopus.Mobile.Diagnostics;
using Octopus.Mobile.Notifications;
using UserNotifications;

namespace Octopus.Mobile.iOS;

/// <summary>
/// iOS local system notification platform backed by <see cref="UNUserNotificationCenter"/>:
/// suppresses banners while foregrounded, routes notification taps via <c>userInfo["deepLink"]</c> into
/// <see cref="MobileHost.HandleDeepLink"/>, and delivers immediate local notifications with stable identifiers.
/// </summary>
internal sealed class IosNotificationPlatform : IMobileNotificationPlatform
{
    private static readonly NSString DeepLinkKey = new("deepLink");

    // Strongly held so the Objective-C weak UNUserNotificationCenter.Delegate reference stays alive.
    private readonly NotificationCenterDelegate _delegate = new();
    private volatile bool _delegateInstalled;

    /// <summary>Installs the <see cref="UNUserNotificationCenterDelegate"/> on the main thread during app launch.</summary>
    public void InstallDelegate()
    {
        if (_delegateInstalled) return;
        _delegateInstalled = true;
        UIApplication.SharedApplication.BeginInvokeOnMainThread(() =>
        {
            try
            {
                UNUserNotificationCenter.Current.Delegate = _delegate;
            }
            catch (Exception ex)
            {
                MobileDiagnostics.Warn("NOTIFY", $"Failed to install iOS notification delegate: {ex.Message}");
            }
        });
    }

    public async Task<NotificationPermissionStatus> GetPermissionStatusAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var settings = await UNUserNotificationCenter.Current.GetNotificationSettingsAsync().ConfigureAwait(false);
            return settings.AuthorizationStatus switch
            {
                UNAuthorizationStatus.Authorized => NotificationPermissionStatus.Granted,
                UNAuthorizationStatus.Provisional => NotificationPermissionStatus.Granted,
                UNAuthorizationStatus.Ephemeral => NotificationPermissionStatus.Granted,
                UNAuthorizationStatus.Denied => NotificationPermissionStatus.Denied,
                UNAuthorizationStatus.NotDetermined => NotificationPermissionStatus.NotDetermined,
                _ => NotificationPermissionStatus.Unknown,
            };
        }
        catch (Exception ex)
        {
            MobileDiagnostics.Warn("NOTIFY", $"iOS notification settings query failed: {ex.Message}");
            return NotificationPermissionStatus.Unknown;
        }
    }

    public async Task<NotificationPermissionStatus> RequestPermissionAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            InstallDelegate();
            var (granted, _) = await UNUserNotificationCenter.Current
                .RequestAuthorizationAsync(UNAuthorizationOptions.Alert | UNAuthorizationOptions.Sound | UNAuthorizationOptions.Badge)
                .ConfigureAwait(false);
            if (granted) return NotificationPermissionStatus.Granted;
            return await GetPermissionStatusAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            MobileDiagnostics.Warn("NOTIFY", $"iOS notification authorization request failed: {ex.Message}");
            return NotificationPermissionStatus.Unknown;
        }
    }

    public void Show(MobileLocalNotification notification)
    {
        try
        {
            InstallDelegate();
            using var content = new UNMutableNotificationContent
            {
                Title = notification.Title,
                Body = notification.Body,
                Sound = UNNotificationSound.Default,
                ThreadIdentifier = SessionDeepLink.CategoryKey(notification.Category),
                UserInfo = NSDictionary.FromObjectAndKey(new NSString(notification.DeepLinkUri), DeepLinkKey),
            };

            // Null trigger delivers immediately while keeping the stable identifier for deduplication & cancellation.
            using var request = UNNotificationRequest.FromIdentifier(notification.Identifier, content, trigger: null);
            UNUserNotificationCenter.Current.AddNotificationRequest(request, error =>
            {
                if (error is not null)
                {
                    MobileDiagnostics.Warn("NOTIFY", $"iOS notification scheduling failed: {error.LocalizedDescription}");
                }
            });
        }
        catch (Exception ex)
        {
            MobileDiagnostics.Warn("NOTIFY", $"iOS notification delivery failed: {ex.Message}");
        }
    }

    public void Cancel(string identifier)
    {
        try
        {
            var ids = new[] { identifier };
            UNUserNotificationCenter.Current.RemovePendingNotificationRequests(ids);
            UNUserNotificationCenter.Current.RemoveDeliveredNotifications(ids);
        }
        catch (Exception ex)
        {
            MobileDiagnostics.Warn("NOTIFY", $"iOS notification cancel failed: {ex.Message}");
        }
    }

    public void CancelAll()
    {
        try
        {
            UNUserNotificationCenter.Current.RemoveAllPendingNotificationRequests();
            UNUserNotificationCenter.Current.RemoveAllDeliveredNotifications();
        }
        catch (Exception ex)
        {
            MobileDiagnostics.Warn("NOTIFY", $"iOS notification cancel-all failed: {ex.Message}");
        }
    }

    private sealed class NotificationCenterDelegate : UNUserNotificationCenterDelegate
    {
        public override void WillPresentNotification(
            UNUserNotificationCenter center,
            UNNotification notification,
            Action<UNNotificationPresentationOptions> completionHandler)
        {
            // Suppress local notification banners while the app is already active in the foreground.
            var options = MobileHost.IsBackgrounded
                ? UNNotificationPresentationOptions.Banner | UNNotificationPresentationOptions.Sound | UNNotificationPresentationOptions.List
                : UNNotificationPresentationOptions.None;
            completionHandler(options);
        }

        public override void DidReceiveNotificationResponse(
            UNUserNotificationCenter center,
            UNNotificationResponse response,
            Action completionHandler)
        {
            try
            {
                if (response.Notification.Request.Content.UserInfo is { } userInfo
                    && userInfo.TryGetValue(DeepLinkKey, out var raw)
                    && raw is NSString rawString
                    && Uri.TryCreate(rawString.ToString(), UriKind.Absolute, out var uri))
                {
                    MobileHost.HandleDeepLink(uri);
                }
            }
            catch (Exception ex)
            {
                MobileDiagnostics.Warn("NOTIFY", $"iOS notification tap dispatch failed: {ex.Message}");
            }
            finally
            {
                completionHandler();
            }
        }
    }
}
