namespace Octopus.Mobile.Notifications;

/// <summary>Event category evaluated by <see cref="MobileNotificationRouter"/>.</summary>
public enum MobileNotificationEventKind
{
    ApprovalRequired = 0,
    TurnCompleted = 1,
    TurnFailed = 2,
    BotMessage = 3,
}

/// <summary>Policy decision returned when evaluating an incoming mobile notification event.</summary>
public enum MobileNotificationDispatchOutcome
{
    Dispatched = 0,
    SuppressedDisabled = 1,
    SuppressedTier = 2,
    SuppressedCategory = 3,
    SuppressedQuietHours = 4,
    SuppressedHostMuted = 5,
}

/// <summary>Incoming agent or bot event submitted to <see cref="MobileNotificationRouter"/>.</summary>
public sealed record MobileNotificationEvent(
    MobileNotificationEventKind Kind,
    string Title,
    string Body,
    string? HostId = null,
    string? HostName = null,
    string? ProjectId = null,
    string? SessionId = null,
    string? BotId = null,
    string? DeepLink = null,
    string? Id = null,
    DateTimeOffset? Timestamp = null);

/// <summary>Delivered notification entry persisted in the mobile inbox.</summary>
public sealed record MobileNotificationItem(
    string Id,
    MobileNotificationEventKind Kind,
    string Title,
    string Body,
    string? HostId,
    string? HostName,
    string? ProjectId,
    string? SessionId,
    string? BotId,
    string? DeepLink,
    DateTimeOffset Timestamp,
    bool IsRead = false);

/// <summary>Result of routing a single <see cref="MobileNotificationEvent"/>.</summary>
public sealed record MobileNotificationRouteResult(
    bool Dispatched,
    MobileNotificationDispatchOutcome Outcome,
    MobileNotificationItem? Item);

/// <summary>Aggregated live activity snapshot synced to OS capsules (iOS Live Activities / Android Live Updates).</summary>
public sealed record MobileLiveActivitySnapshot(
    int RunningCount,
    int WaitingApprovalCount,
    int ErrorCount,
    int UnreadCount,
    string Headline,
    string Subtitle,
    DateTimeOffset UpdatedAtUtc,
    string? DeepLink);
