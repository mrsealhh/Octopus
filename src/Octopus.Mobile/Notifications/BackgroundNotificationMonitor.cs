using System.Text.RegularExpressions;
using Octopus.Core.Common;
using Octopus.Mobile.Common;
using Octopus.Mobile.Diagnostics;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Workspace;

namespace Octopus.Mobile.Notifications;

/// <summary>
/// Lightweight thread-safe session activity transition emitted by <see cref="IRemoteWorkspace"/> without
/// touching UI collections or the Avalonia dispatcher.
/// </summary>
public sealed record BackgroundSessionActivityEvent(
    string HostId,
    string HostName,
    string ProjectId,
    string ProjectName,
    string ItemId,
    string SessionTitle,
    SessionActivity PreviousActivity,
    SessionActivity CurrentActivity,
    bool IsSyncResolutionOnly = false);

/// <summary>
/// Monitors background remote session activity transitions and emits debounced, deduplicated, lock-screen-safe
/// local OS notifications through <see cref="IMobileNotificationPlatform"/>.
/// </summary>
public sealed partial class BackgroundNotificationMonitor : IDisposable
{
    public static readonly TimeSpan DefaultCompletedDebounce = TimeSpan.FromMilliseconds(1500);
    public static readonly TimeSpan DefaultSessionCooldown = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan DefaultApprovalLookupTimeout = TimeSpan.FromSeconds(3);

    private readonly IRemoteWorkspace _workspace;
    private readonly Func<IMobileNotificationPlatform> _platformProvider;
    private readonly Func<bool> _isBackgrounded;
    private readonly TimeSpan _completedDebounce;
    private readonly TimeSpan _sessionCooldown;
    private readonly TimeSpan _approvalLookupTimeout;
    private readonly TimeProvider _timeProvider;
    private readonly bool _subscribeHostForegrounded;

    private readonly Lock _gate = new();
    private readonly Dictionary<(string HostId, string ItemId), CancellationTokenSource> _completedDebounces = [];
    private readonly Dictionary<(string HostId, string ItemId), SessionActivity> _latestActivity = [];
    private readonly Dictionary<string, TrackedNotification> _activeNotifications = new(StringComparer.Ordinal);
    private readonly Dictionary<(string HostId, string ItemId), DateTimeOffset> _lastNotifiedAt = [];
    private bool _disposed;

    private readonly record struct TrackedNotification(string HostId, string ItemId, MobileNotificationCategory Category);

    public BackgroundNotificationMonitor(
        IRemoteWorkspace workspace,
        Func<IMobileNotificationPlatform> platformProvider,
        Func<bool>? isBackgrounded = null,
        TimeSpan? completedDebounce = null,
        TimeSpan? sessionCooldown = null,
        TimeSpan? approvalLookupTimeout = null,
        TimeProvider? timeProvider = null,
        bool subscribeHostForegrounded = true)
    {
        _workspace = workspace;
        _platformProvider = platformProvider;
        _isBackgrounded = isBackgrounded ?? (static () => MobileHost.IsBackgrounded);
        _completedDebounce = completedDebounce ?? DefaultCompletedDebounce;
        _sessionCooldown = sessionCooldown ?? DefaultSessionCooldown;
        _approvalLookupTimeout = approvalLookupTimeout ?? DefaultApprovalLookupTimeout;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _subscribeHostForegrounded = subscribeHostForegrounded;

        _workspace.BackgroundActivityChanged += OnBackgroundActivityChanged;
        if (_subscribeHostForegrounded)
        {
            MobileHost.Foregrounded += OnForegrounded;
        }
    }

    public BackgroundNotificationMonitor(
        IRemoteWorkspace workspace,
        IMobileNotificationPlatform platform,
        Func<bool>? isBackgrounded = null,
        TimeSpan? completedDebounce = null,
        TimeSpan? sessionCooldown = null,
        TimeSpan? approvalLookupTimeout = null,
        TimeProvider? timeProvider = null,
        bool subscribeHostForegrounded = true)
        : this(
            workspace,
            () => platform,
            isBackgrounded,
            completedDebounce,
            sessionCooldown,
            approvalLookupTimeout,
            timeProvider,
            subscribeHostForegrounded)
    {
    }

    /// <summary>Clears pending debounces and cancels resolved notifications when the app returns to the foreground.</summary>
    public void OnForegrounded()
    {
        List<CancellationTokenSource> debouncesToCancel = [];
        List<string> idsToCancel = [];
        lock (_gate)
        {
            if (_disposed) return;
            foreach (var cts in _completedDebounces.Values)
            {
                debouncesToCancel.Add(cts);
            }
            _completedDebounces.Clear();

            foreach (var (id, tracked) in _activeNotifications.ToList())
            {
                var isResolved = tracked.Category != MobileNotificationCategory.Approval
                    || (_latestActivity.TryGetValue((tracked.HostId, tracked.ItemId), out var current) && current != SessionActivity.Waiting);
                if (isResolved)
                {
                    _activeNotifications.Remove(id);
                    idsToCancel.Add(id);
                }
            }
        }

        foreach (var cts in debouncesToCancel)
        {
            CancelAndDispose(cts);
        }
        var platform = _platformProvider();
        foreach (var id in idsToCancel)
        {
            platform.Cancel(id);
        }
    }

    /// <summary>Cancels all tracked active notifications and pending debounces for a specific session (e.g. when opened via deep link).</summary>
    public void CancelForSession(string hostId, string itemId)
    {
        CancellationTokenSource? debounce = null;
        List<string> idsToCancel = [];
        var key = (hostId, itemId);
        lock (_gate)
        {
            if (_completedDebounces.Remove(key, out var existing))
            {
                debounce = existing;
            }
            foreach (var (id, tracked) in _activeNotifications.ToList())
            {
                if (string.Equals(tracked.HostId, hostId, StringComparison.Ordinal)
                    && string.Equals(tracked.ItemId, itemId, StringComparison.Ordinal))
                {
                    _activeNotifications.Remove(id);
                    idsToCancel.Add(id);
                }
            }
        }

        if (debounce is not null) CancelAndDispose(debounce);
        var platform = _platformProvider();
        foreach (var id in idsToCancel)
        {
            platform.Cancel(id);
        }
    }

    private void OnBackgroundActivityChanged(BackgroundSessionActivityEvent evt)
    {
        var key = (evt.HostId, evt.ItemId);
        CancellationTokenSource? debounceToCancel = null;
        List<string>? approvalIdsToCancel = null;

        lock (_gate)
        {
            if (_disposed) return;
            _latestActivity[key] = evt.CurrentActivity;

            // Any non-Idle transition cancels an in-flight Working -> Idle debounce (filters transient flickers).
            if (evt.CurrentActivity != SessionActivity.Idle && _completedDebounces.Remove(key, out var pending))
            {
                debounceToCancel = pending;
            }

            // Waiting -> Working/Idle resolves the pending approval and cancels stale approval notifications.
            if (evt.PreviousActivity == SessionActivity.Waiting
                && evt.CurrentActivity is SessionActivity.Working or SessionActivity.Idle)
            {
                if (_completedDebounces.Remove(key, out var pendingCompleted))
                {
                    debounceToCancel ??= pendingCompleted;
                    if (!ReferenceEquals(debounceToCancel, pendingCompleted))
                    {
                        CancelAndDispose(pendingCompleted);
                    }
                }
                foreach (var (id, tracked) in _activeNotifications.ToList())
                {
                    if (tracked.Category == MobileNotificationCategory.Approval
                        && string.Equals(tracked.HostId, evt.HostId, StringComparison.Ordinal)
                        && string.Equals(tracked.ItemId, evt.ItemId, StringComparison.Ordinal))
                    {
                        _activeNotifications.Remove(id);
                        (approvalIdsToCancel ??= []).Add(id);
                    }
                }
            }
        }

        if (debounceToCancel is not null) CancelAndDispose(debounceToCancel);
        if (approvalIdsToCancel is not null)
        {
            var platform = _platformProvider();
            foreach (var id in approvalIdsToCancel)
            {
                platform.Cancel(id);
            }
            return;
        }

        if (evt.IsSyncResolutionOnly) return;

        // Waiting -> Working/Idle is a resolution, never a new notification.
        if (evt.PreviousActivity == SessionActivity.Waiting
            && evt.CurrentActivity is SessionActivity.Working or SessionActivity.Idle)
        {
            return;
        }

        if (!_isBackgrounded()) return;

        if (evt.CurrentActivity == SessionActivity.Waiting)
        {
            if (!IsCategoryEnabled(MobileNotificationCategory.Approval)) return;
            _ = HandleApprovalTransitionAsync(evt);
            return;
        }

        if (evt.PreviousActivity == SessionActivity.Working && evt.CurrentActivity == SessionActivity.Error)
        {
            if (!IsCategoryEnabled(MobileNotificationCategory.Failed)) return;
            EmitSimpleNotification(evt, MobileNotificationCategory.Failed);
            return;
        }

        if (evt.PreviousActivity == SessionActivity.Working && evt.CurrentActivity == SessionActivity.Idle)
        {
            if (!IsCategoryEnabled(MobileNotificationCategory.Completed)) return;
            ScheduleCompletedNotification(evt);
        }
    }

    private async Task HandleApprovalTransitionAsync(BackgroundSessionActivityEvent evt)
    {
        RemotePendingApproval? match = null;
        try
        {
            using var cts = new CancellationTokenSource(_approvalLookupTimeout, _timeProvider);
            var pending = await _workspace.ListPendingApprovalsByHostIdAsync(evt.HostId, cts.Token).ConfigureAwait(false);
            match = pending.FirstOrDefault(a => string.Equals(a.ItemId, evt.ItemId, StringComparison.Ordinal));
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // Fall back cleanly to project/session title when the host does not respond within the 3s budget.
        }
        catch (Exception ex)
        {
            MobileDiagnostics.Warn("NOTIFY", $"Pending approval lookup failed for {evt.HostId}: {ex.Message}");
        }

        var key = (evt.HostId, evt.ItemId);
        lock (_gate)
        {
            if (_disposed) return;
            // Re-verify the session is still Waiting after the async lookup so a resolved approval never fires late.
            if (!_latestActivity.TryGetValue(key, out var latest) || latest != SessionActivity.Waiting) return;
        }

        if (!_isBackgrounded() || !IsCategoryEnabled(MobileNotificationCategory.Approval)) return;

        var projectName = !string.IsNullOrWhiteSpace(match?.ProjectName) ? match.ProjectName : evt.ProjectName;
        var sessionTitle = !string.IsNullOrWhiteSpace(match?.SessionTitle) ? match.SessionTitle : evt.SessionTitle;
        var projectId = !string.IsNullOrWhiteSpace(match?.ProjectId) ? match.ProjectId : evt.ProjectId;
        var entryId = !string.IsNullOrWhiteSpace(match?.EntryId) ? match.EntryId : null;

        var title = FormatNotificationTitle(MobileNotificationCategory.Approval, evt.HostName);
        var body = BuildApprovalBody(projectName, sessionTitle, evt.HostName, match?.Title);
        var identifier = SessionDeepLink.BuildNotificationIdentifier(evt.HostId, evt.ItemId, entryId, MobileNotificationCategory.Approval);
        var deepLink = SessionDeepLink.BuildUri(evt.HostId, projectId, evt.ItemId, entryId, MobileNotificationCategory.Approval);

        TryEmitNotification(key, identifier, MobileNotificationCategory.Approval, title, body, deepLink);
    }

    private void ScheduleCompletedNotification(BackgroundSessionActivityEvent evt)
    {
        var key = (evt.HostId, evt.ItemId);
        var cts = new CancellationTokenSource();
        CancellationTokenSource? previous = null;
        lock (_gate)
        {
            if (_disposed)
            {
                cts.Dispose();
                return;
            }
            if (_completedDebounces.TryGetValue(key, out var existing))
            {
                previous = existing;
            }
            _completedDebounces[key] = cts;
        }

        if (previous is not null) CancelAndDispose(previous);
        _ = RunCompletedDebounceAsync(evt, key, cts);
    }

    private async Task RunCompletedDebounceAsync(
        BackgroundSessionActivityEvent evt,
        (string HostId, string ItemId) key,
        CancellationTokenSource cts)
    {
        try
        {
            if (_completedDebounce > TimeSpan.Zero)
            {
                await Task.Delay(_completedDebounce, _timeProvider, cts.Token).ConfigureAwait(false);
            }
            lock (_gate)
            {
                if (_disposed || cts.IsCancellationRequested) return;
                if (_completedDebounces.TryGetValue(key, out var current) && ReferenceEquals(current, cts))
                {
                    _completedDebounces.Remove(key);
                }
                else
                {
                    return;
                }
                if (!_latestActivity.TryGetValue(key, out var latest) || latest != SessionActivity.Idle) return;
            }

            if (!_isBackgrounded() || !IsCategoryEnabled(MobileNotificationCategory.Completed)) return;
            EmitSimpleNotification(evt, MobileNotificationCategory.Completed);
        }
        catch (OperationCanceledException)
        {
            // Debounced completion cancelled because the session resumed working or app foregrounded.
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            cts.Dispose();
        }
    }

    private void EmitSimpleNotification(BackgroundSessionActivityEvent evt, MobileNotificationCategory category)
    {
        var key = (evt.HostId, evt.ItemId);
        var title = FormatNotificationTitle(category, evt.HostName);
        var body = FormatSessionSummary(evt.ProjectName, evt.SessionTitle, evt.HostName);
        var identifier = SessionDeepLink.BuildNotificationIdentifier(evt.HostId, evt.ItemId, entryId: null, category);
        var deepLink = SessionDeepLink.BuildUri(evt.HostId, evt.ProjectId, evt.ItemId, entryId: null, category);
        TryEmitNotification(key, identifier, category, title, body, deepLink);
    }

    private bool TryEmitNotification(
        (string HostId, string ItemId) key,
        string identifier,
        MobileNotificationCategory category,
        string title,
        string body,
        string deepLink)
    {
        lock (_gate)
        {
            if (_disposed || !_isBackgrounded() || !IsCategoryEnabled(category)) return false;
            if (_activeNotifications.ContainsKey(identifier)) return false;

            var now = _timeProvider.GetUtcNow();
            if (_sessionCooldown > TimeSpan.Zero
                && _lastNotifiedAt.TryGetValue(key, out var last)
                && now - last < _sessionCooldown)
            {
                return false;
            }

            _lastNotifiedAt[key] = now;
            _activeNotifications[identifier] = new TrackedNotification(key.HostId, key.ItemId, category);
        }

        try
        {
            _platformProvider().Show(new MobileLocalNotification(identifier, category, title, body, deepLink));
            return true;
        }
        catch (Exception ex)
        {
            MobileDiagnostics.Warn("NOTIFY", $"Failed to display local notification '{identifier}': {ex.Message}");
            lock (_gate)
            {
                _activeNotifications.Remove(identifier);
            }
            return false;
        }
    }

    private bool IsCategoryEnabled(MobileNotificationCategory category)
    {
        var prefs = MobilePreferences.Current;
        if (!prefs.BackgroundNotificationsEnabled) return false;
        if (prefs.IsInQuietHours(_timeProvider.GetLocalNow())) return false;
        switch (prefs.NotificationTier)
        {
            case MobileNotificationTier.Silent:
                return false;
            case MobileNotificationTier.ActionRequiredOnly:
                if (category == MobileNotificationCategory.Completed) return false;
                break;
        }
        return category switch
        {
            MobileNotificationCategory.Approval => prefs.NotifyApprovals,
            MobileNotificationCategory.Completed => prefs.NotifyCompleted,
            MobileNotificationCategory.Failed => prefs.NotifyFailed,
            _ => false,
        };
    }

    private static string FormatNotificationTitle(MobileNotificationCategory category, string hostName)
    {
        var safeHost = SanitizeLockScreenText(hostName, 36);
        return (category, safeHost.Length > 0) switch
        {
            (MobileNotificationCategory.Approval, true) => MobileLangResources.Format(MobileLangResourceKind.NotificationApprovalTitle, safeHost),
            (MobileNotificationCategory.Approval, false) => MobileLangResources.Get(MobileLangResourceKind.NotificationApprovalTitleGeneric),
            (MobileNotificationCategory.Completed, true) => MobileLangResources.Format(MobileLangResourceKind.NotificationCompletedTitle, safeHost),
            (MobileNotificationCategory.Completed, false) => MobileLangResources.Get(MobileLangResourceKind.NotificationCompletedTitleGeneric),
            (MobileNotificationCategory.Failed, true) => MobileLangResources.Format(MobileLangResourceKind.NotificationFailedTitle, safeHost),
            _ => MobileLangResources.Get(MobileLangResourceKind.NotificationFailedTitleGeneric),
        };
    }

    private static string BuildApprovalBody(string projectName, string sessionTitle, string hostName, string? approvalSummary)
    {
        var baseSummary = FormatSessionSummary(projectName, sessionTitle, hostName);
        var safeApproval = SanitizeLockScreenText(approvalSummary, 56);
        if (safeApproval.Length == 0) return baseSummary;
        if (baseSummary.Length == 0) return safeApproval;
        return SanitizeLockScreenText($"{baseSummary} · {safeApproval}", 120);
    }

    internal static string FormatSessionSummary(string projectName, string sessionTitle, string hostName)
    {
        var project = SanitizeLockScreenText(projectName, 40);
        var title = SanitizeLockScreenText(sessionTitle, 64);
        if (project.Length > 0 && title.Length > 0) return $"{project} · {title}";
        if (title.Length > 0) return title;
        if (project.Length > 0) return project;
        var host = SanitizeLockScreenText(hostName, 40);
        return host.Length > 0 ? host : "Octopus";
    }

    /// <summary>
    /// Collapses whitespace/control characters, redacts deep-link queries and obvious credential/token shapes,
    /// and clamps length so lock-screen notification banners never leak raw code, prompts, or secrets.
    /// </summary>
    internal static string SanitizeLockScreenText(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var redacted = DeepLinkRedactor.RedactText(value);
        redacted = SecretTokenRegex().Replace(redacted, "[REDACTED]");
        redacted = WhitespaceRegex().Replace(redacted, " ").Trim();
        if (redacted.Length <= maxLength) return redacted;
        return maxLength <= 1 ? redacted[..maxLength] : redacted[..(maxLength - 1)].TrimEnd() + "…";
    }

    [GeneratedRegex(@"(?i)\b(?:sk-[a-z0-9_-]{12,}|gh[pousr]_[a-z0-9]{16,}|bearer\s+[a-z0-9._~+/-]{12,}|(?:api[_-]?key|token|secret|password)\s*[:=]\s*\S+)", RegexOptions.CultureInvariant)]
    private static partial Regex SecretTokenRegex();

    [GeneratedRegex(@"[\r\n\t\p{Cc}]+|\s{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRegex();

    private static void CancelAndDispose(CancellationTokenSource cts)
    {
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
        try { cts.Dispose(); }
        catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        List<CancellationTokenSource> debounces;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            debounces = [.. _completedDebounces.Values];
            _completedDebounces.Clear();
            _activeNotifications.Clear();
            _latestActivity.Clear();
            _lastNotifiedAt.Clear();
        }

        _workspace.BackgroundActivityChanged -= OnBackgroundActivityChanged;
        if (_subscribeHostForegrounded)
        {
            MobileHost.Foregrounded -= OnForegrounded;
        }
        foreach (var cts in debounces)
        {
            CancelAndDispose(cts);
        }
    }
}
