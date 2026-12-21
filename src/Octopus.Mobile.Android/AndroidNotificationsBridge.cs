using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Android;
using Android.Content;
using Android.Content.PM;
using Android.Util;
using Octopus.Mobile.Notifications;

namespace Octopus.Mobile.Android;

/// <summary>
/// Android local notification bridge wired to <see cref="MobileHost.OnNotificationDispatched"/>.
/// Creates the <c>octopus_agent_alerts</c> <see cref="NotificationChannel"/> on API 26+ and guards
/// delivery against missing <c>POST_NOTIFICATIONS</c> permission on API 33+.
/// </summary>
internal sealed class AndroidNotificationBridge
{
    public const string AgentAlertsChannelId = "octopus_agent_alerts";
    private const string LogTag = "OctopusNotify";

    private readonly Context _context;
    private volatile bool _channelCreated;

    public AndroidNotificationBridge(Context context)
    {
        _context = context.ApplicationContext ?? context;
        EnsureChannel();
    }

    public void Dispatch(MobileNotificationItem item)
    {
        if (item is null) return;

        try
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(33)
                && _context.CheckSelfPermission(Manifest.Permission.PostNotifications) != Permission.Granted)
            {
                return;
            }

            if (_context.GetSystemService(Context.NotificationService) is not NotificationManager manager)
            {
                return;
            }

            if (!manager.AreNotificationsEnabled())
            {
                return;
            }

            EnsureChannel();

            var identifier = string.IsNullOrWhiteSpace(item.Id) ? "octopus-alert" : item.Id;
            var notificationId = NotificationIdOf(identifier);
            var deepLink = ResolveDeepLink(item.DeepLink);
            var pendingIntent = CreateDeepLinkPendingIntent(deepLink, notificationId);

            using var builder = OperatingSystem.IsAndroidVersionAtLeast(26)
                ? new Notification.Builder(_context, AgentAlertsChannelId)
                : CreateLegacyBuilder(_context);

            builder.SetSmallIcon(Resource.Mipmap.octopus);
            builder.SetContentTitle(string.IsNullOrWhiteSpace(item.Title) ? "Octopus" : item.Title);
            builder.SetContentText(item.Body);
            builder.SetAutoCancel(true);
            builder.SetCategory(item.Kind == MobileNotificationEventKind.ApprovalRequired
                ? Notification.CategoryReminder
                : Notification.CategoryStatus);
            builder.SetVisibility(NotificationVisibility.Private);
            builder.SetStyle(new Notification.BigTextStyle().BigText(item.Body));

            if (pendingIntent is not null)
            {
                builder.SetContentIntent(pendingIntent);
            }

            using var built = builder.Build();
            if (built is not null)
            {
                manager.Notify(identifier, notificationId, built);
            }
        }
        catch (Exception ex) when (ex is Java.Lang.SecurityException or Java.Lang.RuntimeException or InvalidOperationException)
        {
            Log.Warn(LogTag, $"Android notification dispatch failed: {ex.Message}");
        }
    }

    private void EnsureChannel()
    {
        if (_channelCreated || !OperatingSystem.IsAndroidVersionAtLeast(26)) return;

        try
        {
            if (_context.GetSystemService(Context.NotificationService) is not NotificationManager manager)
            {
                return;
            }

            using var channel = new NotificationChannel(AgentAlertsChannelId, "Agent alerts", NotificationImportance.High)
            {
                Description = "Remote agent approvals, task completions, and error alerts",
            };
            channel.EnableVibration(true);
            channel.SetShowBadge(true);

            manager.CreateNotificationChannel(channel);
            _channelCreated = true;
        }
        catch (Exception ex) when (ex is Java.Lang.SecurityException or Java.Lang.RuntimeException or InvalidOperationException)
        {
            Log.Warn(LogTag, $"Failed to create Android notification channel: {ex.Message}");
        }
    }

    private PendingIntent? CreateDeepLinkPendingIntent(string deepLink, int requestCode)
    {
        var intent = new Intent(_context, typeof(MainActivity));
        intent.SetAction(Intent.ActionView);
        intent.SetData(global::Android.Net.Uri.Parse(deepLink));
        intent.AddFlags(ActivityFlags.SingleTop | ActivityFlags.ClearTop);

        return PendingIntent.GetActivity(
            _context,
            requestCode,
            intent,
            PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
    }

#pragma warning disable CA1422 // API 24-25 fallback; API 26+ uses the NotificationChannel constructor above.
    private static Notification.Builder CreateLegacyBuilder(Context context) => new(context);
#pragma warning restore CA1422

    private static string ResolveDeepLink(string? raw) =>
        !string.IsNullOrWhiteSpace(raw) && raw.StartsWith("octopus://", StringComparison.OrdinalIgnoreCase)
            ? raw
            : "octopus://activity";

    private static int NotificationIdOf(string identifier)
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

/// <summary>
/// Persists compact <see cref="MobileLiveActivitySnapshot"/> JSON into Android <see cref="ISharedPreferences"/>
/// and the app files directory for ongoing-notification / widget readers without ever throwing.
/// </summary>
internal sealed class AndroidLiveActivityBridge
{
    public const string SharedPrefsName = "octopus_live_activity";
    public const string SnapshotJsonKey = "snapshot_json";
    public const string UpdatedAtMsKey = "updated_at_ms";
    public const string SnapshotFileName = "live-activity-snapshot.json";
    private const string LogTag = "OctopusLiveActivity";

    private readonly Context _context;
    private readonly string _snapshotPath;
    private readonly Lock _fileGate = new();

    public AndroidLiveActivityBridge(Context context, string dataDirectory)
    {
        _context = context.ApplicationContext ?? context;
        _snapshotPath = Path.Combine(dataDirectory, SnapshotFileName);
    }

    public void Sync(MobileLiveActivitySnapshot snapshot)
    {
        if (snapshot is null) return;

        try
        {
            var stage = snapshot.WaitingApprovalCount > 0
                ? "waiting_approval"
                : snapshot.ErrorCount > 0
                    ? "error"
                    : snapshot.RunningCount > 0
                        ? "running"
                        : "idle";

            var updatedAtUnixMs = snapshot.UpdatedAtUtc.ToUnixTimeMilliseconds();
            var payload = new AndroidLiveActivitySnapshotPayload(
                SchemaVersion: 1,
                Stage: stage,
                RunningCount: Math.Max(0, snapshot.RunningCount),
                WaitingApprovalCount: Math.Max(0, snapshot.WaitingApprovalCount),
                ErrorCount: Math.Max(0, snapshot.ErrorCount),
                UnreadCount: Math.Max(0, snapshot.UnreadCount),
                Headline: snapshot.Headline ?? string.Empty,
                Subtitle: snapshot.Subtitle ?? string.Empty,
                UpdatedAtUnixMs: updatedAtUnixMs,
                DeepLink: string.IsNullOrWhiteSpace(snapshot.DeepLink) ? "octopus://activity" : snapshot.DeepLink);

            var json = JsonSerializer.Serialize(
                payload,
                AndroidLiveActivityJsonContext.Default.AndroidLiveActivitySnapshotPayload);

            PersistSharedPreferences(json, updatedAtUnixMs);
            PersistFileAtomically(json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Java.Lang.RuntimeException or InvalidOperationException)
        {
            Log.Warn(LogTag, $"Failed to sync Android live activity snapshot: {ex.Message}");
        }
    }

    private void PersistSharedPreferences(string json, long updatedAtUnixMs)
    {
        try
        {
            using var prefs = _context.GetSharedPreferences(SharedPrefsName, FileCreationMode.Private);
            using var editor = prefs?.Edit();
            if (editor is null) return;
            editor.PutString(SnapshotJsonKey, json);
            editor.PutLong(UpdatedAtMsKey, updatedAtUnixMs);
            editor.Apply();
        }
        catch (Exception ex) when (ex is Java.Lang.RuntimeException or InvalidOperationException)
        {
            Log.Warn(LogTag, $"Failed to persist Android live activity SharedPreferences: {ex.Message}");
        }
    }

    private void PersistFileAtomically(string json)
    {
        lock (_fileGate)
        {
            var directory = Path.GetDirectoryName(_snapshotPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var tempPath = $"{_snapshotPath}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(tempPath, json, Encoding.UTF8);
                File.Move(tempPath, _snapshotPath, overwrite: true);
            }
            catch
            {
                try
                {
                    if (File.Exists(tempPath)) File.Delete(tempPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
                throw;
            }
        }
    }
}

internal sealed record AndroidLiveActivitySnapshotPayload(
    int SchemaVersion,
    string Stage,
    int RunningCount,
    int WaitingApprovalCount,
    int ErrorCount,
    int UnreadCount,
    string Headline,
    string Subtitle,
    long UpdatedAtUnixMs,
    string DeepLink);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AndroidLiveActivitySnapshotPayload))]
internal sealed partial class AndroidLiveActivityJsonContext : JsonSerializerContext;
