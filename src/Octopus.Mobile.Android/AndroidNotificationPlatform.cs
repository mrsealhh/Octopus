using Android.Content;
using Android.Content.PM;
using AndroidX.Core.App;
using AndroidX.Core.Content;
using Octopus.Mobile.Diagnostics;
using Octopus.Mobile.Notifications;

namespace Octopus.Mobile.Android;

/// <summary>
/// Android local system notification platform: manages <c>octopus_approvals</c> (High) and <c>octopus_agent_status</c>
/// (Default) channels on API 26+, runtime <c>POST_NOTIFICATIONS</c> permission on API 33+, and <see cref="PendingIntent"/>
/// deep-link routing into <see cref="MainActivity"/> for both cold and warm notification taps.
/// </summary>
internal sealed class AndroidNotificationPlatform : IMobileNotificationPlatform
{
    public const string ApprovalsChannelId = "octopus_approvals";
    public const string AgentStatusChannelId = "octopus_agent_status";

    private readonly Context _context;
    private volatile bool _channelsCreated;
    private volatile bool _requestedOnce;

    public AndroidNotificationPlatform(Context context)
    {
        _context = context.ApplicationContext ?? context;
        EnsureChannels();
    }

    public Task<NotificationPermissionStatus> GetPermissionStatusAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var notificationsEnabled = NotificationManagerCompat.From(_context)?.AreNotificationsEnabled() ?? false;
            if (OperatingSystem.IsAndroidVersionAtLeast(33))
            {
                var granted = ContextCompat.CheckSelfPermission(_context, global::Android.Manifest.Permission.PostNotifications) == Permission.Granted;
                if (granted)
                {
                    return Task.FromResult(notificationsEnabled
                        ? NotificationPermissionStatus.Granted
                        : NotificationPermissionStatus.Denied);
                }

                var shouldShowRationale = MainActivity.Current is { } current
                    && current.TryGetTarget(out var activity)
                    && activity.ShouldShowRequestPermissionRationale(global::Android.Manifest.Permission.PostNotifications);
                return Task.FromResult(_requestedOnce || shouldShowRationale
                    ? NotificationPermissionStatus.Denied
                    : NotificationPermissionStatus.NotDetermined);
            }

            return Task.FromResult(notificationsEnabled
                ? NotificationPermissionStatus.Granted
                : NotificationPermissionStatus.Denied);
        }
        catch (Exception ex)
        {
            MobileDiagnostics.Warn("NOTIFY", $"Android notification permission query failed: {ex.Message}");
            return Task.FromResult(NotificationPermissionStatus.Unknown);
        }
    }

    public async Task<NotificationPermissionStatus> RequestPermissionAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(33))
            {
                _requestedOnce = true;
                var granted = await AndroidPermissions.EnsureAsync(global::Android.Manifest.Permission.PostNotifications).ConfigureAwait(false);
                if (!granted) return NotificationPermissionStatus.Denied;
            }

            EnsureChannels();
            return (NotificationManagerCompat.From(_context)?.AreNotificationsEnabled() ?? false)
                ? NotificationPermissionStatus.Granted
                : NotificationPermissionStatus.Denied;
        }
        catch (Exception ex)
        {
            MobileDiagnostics.Warn("NOTIFY", $"Android notification permission request failed: {ex.Message}");
            return NotificationPermissionStatus.Unknown;
        }
    }

    public void Show(MobileLocalNotification notification)
    {
        try
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(33)
                && ContextCompat.CheckSelfPermission(_context, global::Android.Manifest.Permission.PostNotifications) != Permission.Granted)
            {
                return;
            }

            var manager = NotificationManagerCompat.From(_context);
            if (manager is null || !manager.AreNotificationsEnabled()) return;

            EnsureChannels();

            var notificationId = NotificationIdOf(notification.Identifier);
            var intent = new Intent(_context, typeof(MainActivity));
            intent.SetAction(Intent.ActionView);
            intent.SetData(global::Android.Net.Uri.Parse(notification.DeepLinkUri));
            intent.AddFlags(ActivityFlags.SingleTop | ActivityFlags.ClearTop);

            var pendingIntent = PendingIntent.GetActivity(
                _context,
                notificationId,
                intent,
                PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);

            var channelId = notification.Category == MobileNotificationCategory.Approval
                ? ApprovalsChannelId
                : AgentStatusChannelId;

            var builder = new NotificationCompat.Builder(_context, channelId);
            builder.SetSmallIcon(Resource.Mipmap.octopus);
            builder.SetContentTitle(notification.Title);
            builder.SetContentText(notification.Body);
            builder.SetAutoCancel(true);
            builder.SetCategory(notification.Category == MobileNotificationCategory.Approval
                ? NotificationCompat.CategoryReminder
                : NotificationCompat.CategoryStatus);
            builder.SetPriority(notification.Category == MobileNotificationCategory.Approval
                ? NotificationCompat.PriorityHigh
                : NotificationCompat.PriorityDefault);
            builder.SetVisibility(NotificationCompat.VisibilityPrivate);

            var style = new NotificationCompat.BigTextStyle();
            style.BigText(notification.Body);
            builder.SetStyle(style);

            if (pendingIntent is not null)
            {
                builder.SetContentIntent(pendingIntent);
            }

            if (builder.Build() is { } built)
            {
                manager.Notify(notification.Identifier, notificationId, built);
            }
        }
        catch (Exception ex)
        {
            MobileDiagnostics.Warn("NOTIFY", $"Android notification delivery failed: {ex.Message}");
        }
    }

    public void Cancel(string identifier)
    {
        try
        {
            NotificationManagerCompat.From(_context)?.Cancel(identifier, NotificationIdOf(identifier));
        }
        catch (Exception ex)
        {
            MobileDiagnostics.Warn("NOTIFY", $"Android notification cancel failed: {ex.Message}");
        }
    }

    public void CancelAll()
    {
        try
        {
            NotificationManagerCompat.From(_context)?.CancelAll();
        }
        catch (Exception ex)
        {
            MobileDiagnostics.Warn("NOTIFY", $"Android notification cancel-all failed: {ex.Message}");
        }
    }

    private void EnsureChannels()
    {
        if (_channelsCreated || !OperatingSystem.IsAndroidVersionAtLeast(26)) return;
        try
        {
            if (_context.GetSystemService(Context.NotificationService) is not NotificationManager manager) return;

            var approvals = new NotificationChannel(ApprovalsChannelId, "Approvals", NotificationImportance.High)
            {
                Description = "Remote agent approval and decision requests",
            };
            approvals.EnableVibration(true);
            approvals.SetShowBadge(true);

            var status = new NotificationChannel(AgentStatusChannelId, "Agent status", NotificationImportance.Default)
            {
                Description = "Remote agent task completion and error alerts",
            };

            manager.CreateNotificationChannel(approvals);
            manager.CreateNotificationChannel(status);
            _channelsCreated = true;
        }
        catch (Exception ex)
        {
            MobileDiagnostics.Warn("NOTIFY", $"Failed to create Android notification channels: {ex.Message}");
        }
    }

    /// <summary>Deterministic positive 32-bit FNV-1a hash so notification cancel/replace IDs remain stable across launches.</summary>
    internal static int NotificationIdOf(string identifier)
    {
        unchecked
        {
            const uint offsetBasis = 2166136261u;
            const uint prime = 16777619u;
            var hash = offsetBasis;
            foreach (var ch in identifier)
            {
                hash ^= ch;
                hash *= prime;
            }
            return (int)(hash & 0x7fffffff);
        }
    }
}
