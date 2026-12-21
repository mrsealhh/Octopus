using Octopus.Mobile.Common;
using Octopus.Mobile.Diagnostics;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;

namespace Octopus.Mobile.Notifications;

/// <summary>
/// Evaluates incoming agent/bot notification events against <see cref="MobilePreferences"/>
/// (master toggle, tier, category toggles, per-host mute, and overnight/same-day Quiet Hours),
/// maintains an unread notification inbox, navigates to target sessions/bots on tap, and fans
/// out dispatched alerts and Live Activity snapshots to <see cref="MobileHost"/> platform sinks.
/// </summary>
public sealed class MobileNotificationRouter
{
    public const int DefaultMaxItems = 200;

    private readonly MobilePreferences _preferences;
    private readonly TimeProvider _timeProvider;
    private readonly int _maxItems;
    private readonly Lock _gate = new();
    private readonly List<MobileNotificationItem> _items = [];
    private int _nextSeq;

    public MobileNotificationRouter(
        MobilePreferences? preferences = null,
        TimeProvider? timeProvider = null,
        int maxItems = DefaultMaxItems)
    {
        _preferences = preferences ?? MobilePreferences.Current;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _maxItems = Math.Max(10, maxItems);
    }

    public event Action? Changed;

    public IReadOnlyList<MobileNotificationItem> Items
    {
        get
        {
            lock (_gate)
            {
                return [.. _items];
            }
        }
    }

    public int UnreadCount
    {
        get
        {
            lock (_gate)
            {
                return _items.Count(static item => !item.IsRead);
            }
        }
    }

    public bool IsInQuietHours(DateTimeOffset? localNowOverride = null) =>
        _preferences.IsInQuietHours(localNowOverride ?? _timeProvider.GetLocalNow());

    /// <summary>Evaluates notification policy for <paramref name="evt"/> without mutating the inbox.</summary>
    public MobileNotificationDispatchOutcome EvaluatePolicy(
        MobileNotificationEvent evt,
        DateTimeOffset? localNowOverride = null)
    {
        ArgumentNullException.ThrowIfNull(evt);

        if (!_preferences.BackgroundNotificationsEnabled)
        {
            return MobileNotificationDispatchOutcome.SuppressedDisabled;
        }

        if (_preferences.IsHostNotificationMuted(evt.HostId))
        {
            return MobileNotificationDispatchOutcome.SuppressedHostMuted;
        }

        if (_preferences.NotificationTier == MobileNotificationTier.Silent)
        {
            return MobileNotificationDispatchOutcome.SuppressedTier;
        }

        if (_preferences.NotificationTier == MobileNotificationTier.ActionRequiredOnly
            && evt.Kind is not (MobileNotificationEventKind.ApprovalRequired or MobileNotificationEventKind.TurnFailed))
        {
            return MobileNotificationDispatchOutcome.SuppressedTier;
        }

        var categoryAllowed = evt.Kind switch
        {
            MobileNotificationEventKind.ApprovalRequired => _preferences.NotifyApprovals,
            MobileNotificationEventKind.TurnCompleted => _preferences.NotifyCompleted,
            MobileNotificationEventKind.TurnFailed => _preferences.NotifyFailed,
            MobileNotificationEventKind.BotMessage => true,
            _ => false,
        };
        if (!categoryAllowed)
        {
            return MobileNotificationDispatchOutcome.SuppressedCategory;
        }

        if (IsInQuietHours(localNowOverride))
        {
            return MobileNotificationDispatchOutcome.SuppressedQuietHours;
        }

        return MobileNotificationDispatchOutcome.Dispatched;
    }

    /// <summary>
    /// Evaluates <paramref name="evt"/> and, if allowed by policy, sanitizes and stores it in the unread inbox,
    /// invokes <see cref="MobileHost.OnNotificationDispatched"/>, and optionally syncs Live Activity state.
    /// </summary>
    public MobileNotificationRouteResult Route(
        MobileNotificationEvent evt,
        IRemoteWorkspace? workspaceForLiveActivity = null)
    {
        ArgumentNullException.ThrowIfNull(evt);

        var outcome = EvaluatePolicy(evt);
        if (outcome != MobileNotificationDispatchOutcome.Dispatched)
        {
            return new MobileNotificationRouteResult(false, outcome, null);
        }

        var id = !string.IsNullOrWhiteSpace(evt.Id)
            ? evt.Id.Trim()
            : $"notif-{Interlocked.Increment(ref _nextSeq)}";
        var timestamp = evt.Timestamp ?? _timeProvider.GetUtcNow();
        var safeTitle = SanitizeBannerText(evt.Title, 80);
        var safeBody = SanitizeBannerText(evt.Body, 200);
        var deepLink = !string.IsNullOrWhiteSpace(evt.DeepLink)
            ? evt.DeepLink.Trim()
            : BuildDefaultDeepLink(evt);

        var item = new MobileNotificationItem(
            Id: id,
            Kind: evt.Kind,
            Title: safeTitle,
            Body: safeBody,
            HostId: evt.HostId,
            HostName: evt.HostName,
            ProjectId: evt.ProjectId,
            SessionId: evt.SessionId,
            BotId: evt.BotId,
            DeepLink: deepLink,
            Timestamp: timestamp,
            IsRead: false);

        lock (_gate)
        {
            _items.RemoveAll(existing => string.Equals(existing.Id, item.Id, StringComparison.Ordinal));
            _items.Insert(0, item);
            if (_items.Count > _maxItems)
            {
                _items.RemoveRange(_maxItems, _items.Count - _maxItems);
            }
        }

        Changed?.Invoke();
        MobileHost.OnNotificationDispatched?.Invoke(item);

        if (workspaceForLiveActivity is not null)
        {
            SyncLiveActivity(workspaceForLiveActivity);
        }

        return new MobileNotificationRouteResult(true, MobileNotificationDispatchOutcome.Dispatched, item);
    }

    public bool MarkRead(string notificationId)
    {
        if (string.IsNullOrWhiteSpace(notificationId)) return false;
        var changed = false;
        lock (_gate)
        {
            for (var i = 0; i < _items.Count; i++)
            {
                if (string.Equals(_items[i].Id, notificationId, StringComparison.Ordinal) && !_items[i].IsRead)
                {
                    _items[i] = _items[i] with { IsRead = true };
                    changed = true;
                    break;
                }
            }
        }
        if (changed)
        {
            Changed?.Invoke();
        }
        return changed;
    }

    public void MarkAllRead()
    {
        var changed = false;
        lock (_gate)
        {
            for (var i = 0; i < _items.Count; i++)
            {
                if (!_items[i].IsRead)
                {
                    _items[i] = _items[i] with { IsRead = true };
                    changed = true;
                }
            }
        }
        if (changed)
        {
            Changed?.Invoke();
        }
    }

    public void ClearAll()
    {
        var hadItems = false;
        lock (_gate)
        {
            if (_items.Count > 0)
            {
                _items.Clear();
                hadItems = true;
            }
        }
        if (hadItems)
        {
            Changed?.Invoke();
        }
    }

    /// <summary>Marks <paramref name="notificationId"/> read and navigates to its target session, bot, or deep link.</summary>
    public bool OpenNotification(string notificationId, IRemoteWorkspace workspace, INavigator navigator)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(navigator);

        MobileNotificationItem? item;
        lock (_gate)
        {
            item = _items.FirstOrDefault(n => string.Equals(n.Id, notificationId, StringComparison.Ordinal));
        }

        if (item is null) return false;
        MarkRead(item.Id);

        if (!string.IsNullOrWhiteSpace(item.SessionId))
        {
            var session = FindSession(workspace, item.HostId, item.SessionId);
            if (session is not null)
            {
                navigator.ShowSession(session);
                return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(item.BotId))
        {
            var bot = FindBot(workspace, item.HostId, item.BotId);
            if (bot is not null)
            {
                navigator.ShowBot(bot);
                return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(item.DeepLink) && Uri.TryCreate(item.DeepLink, UriKind.Absolute, out var uri))
        {
            MobileHost.HandleDeepLink(uri);
            return true;
        }

        navigator.ShowTab(MainTabsPage.TabActivityId);
        return true;
    }

    /// <summary>Builds a live activity summary from workspace state and dispatches it to <see cref="MobileHost.OnLiveActivitySync"/>.</summary>
    public MobileLiveActivitySnapshot SyncLiveActivity(IRemoteWorkspace workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);

        var running = 0;
        var waiting = 0;
        var errors = 0;
        RemoteSession? primary = null;

        foreach (var host in workspace.Hosts)
        {
            if (!host.IsOnline || _preferences.IsHostNotificationMuted(host.Id)) continue;
            foreach (var project in host.Projects)
            {
                foreach (var session in project.Sessions)
                {
                    switch (session.Activity)
                    {
                        case SessionActivity.Waiting:
                            waiting++;
                            primary ??= session;
                            break;
                        case SessionActivity.Error:
                            errors++;
                            primary ??= session;
                            break;
                        case SessionActivity.Working:
                            running++;
                            primary ??= session;
                            break;
                    }
                }
            }
        }

        var effectiveWaiting = Math.Max(waiting, workspace.PendingApprovals.Count);
        var unread = UnreadCount;
        var headline = effectiveWaiting > 0
            ? $"{effectiveWaiting} approval{(effectiveWaiting == 1 ? "" : "s")} pending"
            : errors > 0
                ? $"{errors} session error{(errors == 1 ? "" : "s")}"
                : running > 0
                    ? $"{running} agent{(running == 1 ? "" : "s")} running"
                    : unread > 0
                        ? $"{unread} unread notification{(unread == 1 ? "" : "s")}"
                        : "All quiet";

        var subtitle = primary is not null
            ? $"{primary.Project.Host.Name} · {primary.Project.Name}"
            : "Octopus Mobile";

        var deepLink = primary is not null
            ? $"octopus://session?id={Uri.EscapeDataString(primary.Id)}&host={Uri.EscapeDataString(primary.Project.Host.Id)}"
            : "octopus://activity";

        var snapshot = new MobileLiveActivitySnapshot(
            RunningCount: running,
            WaitingApprovalCount: effectiveWaiting,
            ErrorCount: errors,
            UnreadCount: unread,
            Headline: headline,
            Subtitle: subtitle,
            UpdatedAtUtc: _timeProvider.GetUtcNow(),
            DeepLink: deepLink);

        MobileHost.OnLiveActivitySync?.Invoke(snapshot);
        return snapshot;
    }

    private static RemoteSession? FindSession(IRemoteWorkspace workspace, string? hostId, string sessionId)
    {
        foreach (var host in workspace.Hosts)
        {
            if (!string.IsNullOrWhiteSpace(hostId) && !string.Equals(host.Id, hostId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            foreach (var project in host.Projects)
            {
                var match = project.Sessions.FirstOrDefault(s => string.Equals(s.Id, sessionId, StringComparison.OrdinalIgnoreCase));
                if (match is not null) return match;
            }
            foreach (var bot in host.Bots)
            {
                var match = bot.Sessions.FirstOrDefault(s => string.Equals(s.Id, sessionId, StringComparison.OrdinalIgnoreCase));
                if (match is not null) return match;
            }
        }
        return null;
    }

    private static RemoteBot? FindBot(IRemoteWorkspace workspace, string? hostId, string botId)
    {
        foreach (var host in workspace.Hosts)
        {
            if (!string.IsNullOrWhiteSpace(hostId) && !string.Equals(host.Id, hostId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            var match = host.Bots.FirstOrDefault(b => string.Equals(b.Id, botId, StringComparison.OrdinalIgnoreCase));
            if (match is not null) return match;
        }
        return null;
    }

    private static string BuildDefaultDeepLink(MobileNotificationEvent evt)
    {
        if (!string.IsNullOrWhiteSpace(evt.SessionId))
        {
            var hostParam = !string.IsNullOrWhiteSpace(evt.HostId)
                ? $"&host={Uri.EscapeDataString(evt.HostId)}"
                : string.Empty;
            return $"octopus://session?id={Uri.EscapeDataString(evt.SessionId)}{hostParam}";
        }
        if (!string.IsNullOrWhiteSpace(evt.BotId))
        {
            return "octopus://bots";
        }
        return "octopus://activity";
    }

    private static string SanitizeBannerText(string? raw, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var clean = MobileDiagnosticsRedactor.RedactSecrets(raw)
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim();
        if (clean.Length <= maxLength) return clean;
        return clean[..(maxLength - 1)].TrimEnd() + "…";
    }
}
