using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Octopus.Mobile.Notifications;

namespace Octopus.Mobile.Ohos;

/// <summary>
/// AOT-safe HarmonyOS notification bridge wired to <see cref="MobileHost.OnNotificationDispatched"/>.
/// Persists the latest dispatched notification payload into the Ohos data directory for the ArkTS
/// EntryAbility (<c>@kit.NotificationKit</c>) and forwards to <see cref="OctopusOhosHostBridge.NotificationDispatched"/>
/// when registered. Never throws.
/// </summary>
internal sealed class OhosNotificationBridge(string dataDirectory, OctopusOhosHostBridge? hostBridge)
{
    public const string LatestNotificationFileName = "latest-notification.json";

    private readonly string _notificationPath = Path.Combine(dataDirectory, "notifications", LatestNotificationFileName);
    private readonly Lock _fileGate = new();

    public void Dispatch(MobileNotificationItem item)
    {
        if (item is null) return;

        try
        {
            var payload = new OhosNotificationPayload(
                Id: string.IsNullOrWhiteSpace(item.Id) ? "octopus-alert" : item.Id,
                Kind: item.Kind.ToString(),
                Title: string.IsNullOrWhiteSpace(item.Title) ? "Octopus" : item.Title,
                Body: item.Body ?? string.Empty,
                DeepLink: string.IsNullOrWhiteSpace(item.DeepLink) ? "octopus://activity" : item.DeepLink,
                TimestampUnixMs: item.Timestamp.ToUnixTimeMilliseconds());

            var bytes = JsonSerializer.SerializeToUtf8Bytes(
                payload,
                OhosBridgeJsonContext.Default.OhosNotificationPayload);

            lock (_fileGate)
            {
                OhosMobileStore.WriteFileAtomically(_notificationPath, bytes);
            }

            hostBridge?.NotificationDispatched?.Invoke(item);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Debug.WriteLine($"[OHOS NOTIFY] Failed to dispatch notification: {ex.Message}");
        }
    }
}

/// <summary>
/// AOT-safe HarmonyOS Live Activity / Form Kit snapshot bridge wired to <see cref="MobileHost.OnLiveActivitySync"/>.
/// Persists a compact JSON snapshot atomically into the Ohos data directory and notifies
/// <see cref="OctopusOhosHostBridge.LiveActivitySynced"/> when registered. Never throws.
/// </summary>
internal sealed class OhosLiveActivityBridge(string dataDirectory, OctopusOhosHostBridge? hostBridge)
{
    public const string SnapshotFileName = "live-activity-snapshot.json";

    private readonly string _snapshotPath = Path.Combine(dataDirectory, SnapshotFileName);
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

            var payload = new OhosLiveActivitySnapshotPayload(
                SchemaVersion: 1,
                Stage: stage,
                RunningCount: Math.Max(0, snapshot.RunningCount),
                WaitingApprovalCount: Math.Max(0, snapshot.WaitingApprovalCount),
                ErrorCount: Math.Max(0, snapshot.ErrorCount),
                UnreadCount: Math.Max(0, snapshot.UnreadCount),
                Headline: snapshot.Headline ?? string.Empty,
                Subtitle: snapshot.Subtitle ?? string.Empty,
                UpdatedAtUnixMs: snapshot.UpdatedAtUtc.ToUnixTimeMilliseconds(),
                DeepLink: string.IsNullOrWhiteSpace(snapshot.DeepLink) ? "octopus://activity" : snapshot.DeepLink);

            var bytes = JsonSerializer.SerializeToUtf8Bytes(
                payload,
                OhosBridgeJsonContext.Default.OhosLiveActivitySnapshotPayload);

            lock (_fileGate)
            {
                OhosMobileStore.WriteFileAtomically(_snapshotPath, bytes);
            }

            hostBridge?.LiveActivitySynced?.Invoke(snapshot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Debug.WriteLine($"[OHOS LIVE_STATUS] Failed to sync live activity snapshot: {ex.Message}");
        }
    }
}

/// <summary>
/// AOT-safe HarmonyOS voice bridge backing <see cref="MobileHost.NativeVoiceRecognizer"/> and
/// <see cref="MobileHost.CaptureAudioAsync"/>. Delegates to ArkTS/NAPI handlers on
/// <see cref="OctopusOhosHostBridge"/> when installed and otherwise fails cleanly with
/// <see cref="InvalidOperationException"/> or <see cref="OperationCanceledException"/>.
/// </summary>
internal sealed class OhosVoiceBridge(OctopusOhosHostBridge? hostBridge)
{
    public bool IsAvailable =>
        hostBridge?.RecognizeSpeechHandler is not null || hostBridge?.CaptureAudioHandler is not null;

    public Task<string> RecognizeAsync(string language, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (hostBridge?.RecognizeSpeechHandler is { } handler)
        {
            return handler(language, cancellationToken);
        }

        return Task.FromException<string>(
            new InvalidOperationException("HarmonyOS native speech recognition is unavailable on this device."));
    }

    public Task<byte[]> CaptureAudioAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (hostBridge?.CaptureAudioHandler is { } handler)
        {
            return handler(cancellationToken);
        }

        return Task.FromException<byte[]>(
            new InvalidOperationException("HarmonyOS microphone audio capture is unavailable on this device."));
    }
}

internal sealed record OhosNotificationPayload(
    string Id,
    string Kind,
    string Title,
    string Body,
    string DeepLink,
    long TimestampUnixMs);

internal sealed record OhosLiveActivitySnapshotPayload(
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
[JsonSerializable(typeof(OhosNotificationPayload))]
[JsonSerializable(typeof(OhosLiveActivitySnapshotPayload))]
internal sealed partial class OhosBridgeJsonContext : JsonSerializerContext;
