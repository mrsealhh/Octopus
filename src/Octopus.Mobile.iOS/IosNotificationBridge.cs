using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Octopus.Mobile.Common;
using Octopus.Mobile.Notifications;
using UserNotifications;

namespace Octopus.Mobile.iOS;

/// <summary>
/// iOS local notification bridge wired to <see cref="MobileHost.OnNotificationDispatched"/> via
/// <see cref="UNUserNotificationCenter"/>. Suppresses banners while foregrounded and routes notification
/// taps via <c>userInfo["deepLink"]</c> into <see cref="MobileHost.HandleDeepLink"/>.
/// </summary>
internal sealed class IosNotificationBridge
{
    private static readonly NSString DeepLinkKey = new("deepLink");

    // Strongly held so Objective-C's weak UNUserNotificationCenter.Delegate reference stays alive.
    private readonly NotificationCenterDelegate _delegate = new();
    private int _delegateInstalled;

    public void InstallDelegate()
    {
        if (Interlocked.Exchange(ref _delegateInstalled, 1) != 0) return;

        UIApplication.SharedApplication.BeginInvokeOnMainThread(() =>
        {
            try
            {
                UNUserNotificationCenter.Current.Delegate = _delegate;
            }
            catch (Exception ex) when (ex is InvalidOperationException or NSErrorException or ObjCRuntime.ObjCException)
            {
                Debug.WriteLine($"[iOS NOTIFY] Failed to install notification delegate: {ex.Message}");
            }
        });
    }

    public void Dispatch(MobileNotificationItem item)
    {
        if (item is null) return;

        try
        {
            InstallDelegate();

            var identifier = string.IsNullOrWhiteSpace(item.Id) ? "octopus-alert" : item.Id;
            var deepLink = ResolveDeepLink(item.DeepLink);

            using var content = new UNMutableNotificationContent
            {
                Title = string.IsNullOrWhiteSpace(item.Title) ? "Octopus" : item.Title,
                Body = item.Body,
                Sound = UNNotificationSound.Default,
                ThreadIdentifier = CategoryKey(item.Kind),
                UserInfo = NSDictionary.FromObjectAndKey(new NSString(deepLink), DeepLinkKey),
            };

            using var request = UNNotificationRequest.FromIdentifier(identifier, content, trigger: null);
            UNUserNotificationCenter.Current.AddNotificationRequest(request, static error =>
            {
                if (error is not null)
                {
                    Debug.WriteLine($"[iOS NOTIFY] Notification scheduling failed: {error.LocalizedDescription}");
                }
            });
        }
        catch (Exception ex) when (ex is InvalidOperationException or NSErrorException or ObjCRuntime.ObjCException)
        {
            Debug.WriteLine($"[iOS NOTIFY] Notification dispatch failed: {ex.Message}");
        }
    }

    private static string CategoryKey(MobileNotificationEventKind kind) => kind switch
    {
        MobileNotificationEventKind.ApprovalRequired => "approval",
        MobileNotificationEventKind.TurnFailed => "error",
        MobileNotificationEventKind.BotMessage => "bot",
        _ => "status",
    };

    private static string ResolveDeepLink(string? raw) =>
        !string.IsNullOrWhiteSpace(raw) && raw.StartsWith("octopus://", StringComparison.OrdinalIgnoreCase)
            ? raw
            : "octopus://activity";

    private sealed class NotificationCenterDelegate : UNUserNotificationCenterDelegate
    {
        public override void WillPresentNotification(
            UNUserNotificationCenter center,
            UNNotification notification,
            Action<UNNotificationPresentationOptions> completionHandler)
        {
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
            catch (Exception ex) when (ex is InvalidOperationException or NSErrorException or ObjCRuntime.ObjCException)
            {
                Debug.WriteLine($"[iOS NOTIFY] Notification tap routing failed: {ex.Message}");
            }
            finally
            {
                completionHandler();
            }
        }
    }
}

/// <summary>
/// Persists <see cref="MobileLiveActivitySnapshot"/> into the App Group <see cref="NSUserDefaults"/> suite
/// (<see cref="IosLiveActivityBridge.AppGroupId"/>) and shared <c>widget-snapshot.json</c> file read by
/// <c>OctopusWidgetSharedStore.swift</c>, then notifies ActivityKit and WidgetKit cleanly.
/// </summary>
internal sealed class IosLiveActivitySyncBridge(string fallbackDirectory)
{
    public const string SnapshotDefaultsKey = "widget-snapshot.json";
    public const string SnapshotFileName = "widget-snapshot.json";

    private readonly Lock _fileGate = new();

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

            var shortChip = snapshot.WaitingApprovalCount > 0
                ? $"{snapshot.WaitingApprovalCount}!"
                : snapshot.ErrorCount > 0
                    ? $"{snapshot.ErrorCount} err"
                    : snapshot.RunningCount > 0
                        ? $"{snapshot.RunningCount} run"
                        : string.Empty;

            var deepLink = !string.IsNullOrWhiteSpace(snapshot.DeepLink)
                && snapshot.DeepLink.StartsWith("octopus://", StringComparison.OrdinalIgnoreCase)
                ? snapshot.DeepLink
                : "octopus://activity";

            var prefs = MobilePreferences.Current;
            var isMuted = !prefs.BackgroundNotificationsEnabled || prefs.NotificationTier == MobileNotificationTier.Silent;

            var payload = new IosWidgetSnapshotPayload(
                SchemaVersion: 2,
                Stage: stage,
                RunningCount: Math.Max(0, snapshot.RunningCount),
                PendingApprovalCount: Math.Max(0, snapshot.WaitingApprovalCount),
                ErrorCount: Math.Max(0, snapshot.ErrorCount),
                IsMuted: isMuted,
                Headline: snapshot.Headline ?? string.Empty,
                Subtitle: snapshot.Subtitle ?? string.Empty,
                ShortChip: shortChip,
                PrimaryDeepLink: deepLink,
                DispatchDeepLink: "octopus://dispatch",
                VoiceDispatchDeepLink: "octopus://dispatch?mode=voice",
                ScanDeepLink: "octopus://scan",
                UpdatedAtUnixMs: snapshot.UpdatedAtUtc.ToUnixTimeMilliseconds());

            var json = JsonSerializer.Serialize(payload, IosLiveActivityJsonContext.Default.IosWidgetSnapshotPayload);

            PersistToAppGroupUserDefaults(json);
            PersistToAppGroupFile(json);

            var hasActiveWork = snapshot.RunningCount > 0 || snapshot.WaitingApprovalCount > 0 || snapshot.ErrorCount > 0;
            if (IosLiveActivityBridge.IsSupported())
            {
                if (hasActiveWork)
                {
                    var progress = snapshot.WaitingApprovalCount > 0 ? 70 : snapshot.ErrorCount > 0 ? 100 : 40;
                    IosLiveActivityBridge.Upsert(
                        stage: stage,
                        runningCount: Math.Max(0, snapshot.RunningCount),
                        pendingApprovalCount: Math.Max(0, snapshot.WaitingApprovalCount),
                        errorCount: Math.Max(0, snapshot.ErrorCount),
                        headline: snapshot.Headline ?? "Octopus",
                        subtitle: snapshot.Subtitle ?? string.Empty,
                        shortChipText: shortChip,
                        progressPercent: progress,
                        isIndeterminate: snapshot.RunningCount > 0 && snapshot.WaitingApprovalCount == 0 && snapshot.ErrorCount == 0,
                        startedAtUtc: snapshot.UpdatedAtUtc,
                        deepLinkUri: deepLink);
                }
                else
                {
                    IosLiveActivityBridge.Clear();
                }
            }

            IosLiveActivityBridge.ReloadWidgets();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or NSErrorException or ObjCRuntime.ObjCException)
        {
            Debug.WriteLine($"[iOS LIVE_STATUS] Snapshot sync failed: {ex.Message}");
        }
    }

    private static void PersistToAppGroupUserDefaults(string json)
    {
        try
        {
            using var defaults = new NSUserDefaults(IosLiveActivityBridge.AppGroupId, NSUserDefaultsType.SuiteName);
            defaults.SetString(json, SnapshotDefaultsKey);
        }
        catch (Exception ex) when (ex is InvalidOperationException or NSErrorException or ObjCRuntime.ObjCException)
        {
            Debug.WriteLine($"[iOS LIVE_STATUS] App Group NSUserDefaults write failed: {ex.Message}");
        }
    }

    private void PersistToAppGroupFile(string json)
    {
        lock (_fileGate)
        {
            var directory = IosLiveActivityBridge.ResolveWidgetSnapshotDirectory(fallbackDirectory);
            Directory.CreateDirectory(directory);
            var targetPath = Path.Combine(directory, SnapshotFileName);
            var tempPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";

            try
            {
                File.WriteAllText(tempPath, json, Encoding.UTF8);
                File.Move(tempPath, targetPath, overwrite: true);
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

internal sealed record IosWidgetSnapshotPayload(
    int SchemaVersion,
    string Stage,
    int RunningCount,
    int PendingApprovalCount,
    int ErrorCount,
    bool IsMuted,
    string Headline,
    string Subtitle,
    string ShortChip,
    string PrimaryDeepLink,
    string DispatchDeepLink,
    string VoiceDispatchDeepLink,
    string ScanDeepLink,
    long UpdatedAtUnixMs);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(IosWidgetSnapshotPayload))]
internal sealed partial class IosLiveActivityJsonContext : JsonSerializerContext;
