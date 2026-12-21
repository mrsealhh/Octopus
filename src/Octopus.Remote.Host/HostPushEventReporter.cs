using Octopus.Remote.Protocol;
using Octopus.Remote.Relay;

namespace Octopus.Remote.Host;

/// <summary>
/// Debounced zero-plaintext event reporter used by desktop and headless hosts to notify <c>Octopus-Server</c>
/// (<c>POST /v1/hosts/me/events/notify</c>) when approvals arrive, tasks fail/complete, or live capsule counts change.
/// Urgent events (<c>approval</c>, <c>failed</c>) send immediately; high-frequency <c>live_status</c> updates coalesce
/// within a 2-second window and deduplicate identical counts.
/// </summary>
public sealed class HostPushEventReporter : IDisposable
{
    public static readonly TimeSpan DefaultLiveStatusDebounce = TimeSpan.FromSeconds(2);

    private readonly string _hostName;
    private readonly Func<HostNotifyEventPayload, CancellationToken, Task<HostNotifyEventResult?>> _sender;
    private readonly TimeSpan _liveStatusDebounce;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _gate = new();

    private (int Running, int PendingApprovals, int Errors)? _lastSentCounts;
    private HostNotifyEventPayload? _pendingLiveStatus;
    private CancellationTokenSource? _debounceCts;
    private bool _disposed;

    public HostPushEventReporter(
        string hostName,
        Func<HostNotifyEventPayload, CancellationToken, Task<HostNotifyEventResult?>> sender,
        TimeSpan? liveStatusDebounce = null,
        TimeProvider? timeProvider = null)
    {
        _hostName = SanitizeHostName(hostName);
        _sender = sender;
        _liveStatusDebounce = liveStatusDebounce ?? DefaultLiveStatusDebounce;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Creates a reporter backed by a live <see cref="RelaySession"/>.</summary>
    public static HostPushEventReporter CreateForRelay(string hostName, Func<CancellationToken, Task<RelayEndpoint?>> endpointProvider) =>
        new(hostName, async (payload, ct) =>
        {
            var endpoint = await endpointProvider(ct).ConfigureAwait(false);
            if (endpoint is null) return null;
            return await RelayPushClient.SendHostEventAsync(endpoint, payload, ct).ConfigureAwait(false);
        });

    /// <summary>Reports an urgent approval/failed or completed transition immediately (zero plaintext, opaque IDs only).</summary>
    public Task ReportTransitionAsync(
        string eventKind,
        string? risk,
        int runningCount,
        int pendingApprovalCount,
        int errorCount,
        string? projectId = null,
        string? itemId = null,
        string? entryId = null,
        CancellationToken cancellationToken = default)
    {
        var payload = new HostNotifyEventPayload
        {
            EventKind = eventKind,
            HostName = _hostName,
            Risk = risk,
            RunningCount = Math.Max(0, runningCount),
            PendingApprovalCount = Math.Max(0, pendingApprovalCount),
            ErrorCount = Math.Max(0, errorCount),
            ProjectId = projectId,
            ItemId = itemId,
            EntryId = entryId,
        };

        lock (_gate)
        {
            if (_disposed) return Task.CompletedTask;
            CancelDebounceLocked();
            _lastSentCounts = (payload.RunningCount, payload.PendingApprovalCount, payload.ErrorCount);
        }

        return SendSafelyAsync(payload, cancellationToken);
    }

    /// <summary>Coalesces high-frequency live capsule count updates within <see cref="DefaultLiveStatusDebounce"/>.</summary>
    public void ReportLiveStatus(int runningCount, int pendingApprovalCount, int errorCount)
    {
        var counts = (Math.Max(0, runningCount), Math.Max(0, pendingApprovalCount), Math.Max(0, errorCount));
        CancellationTokenSource cts;
        lock (_gate)
        {
            if (_disposed) return;
            if (_lastSentCounts == counts && _pendingLiveStatus is null) return;
            _pendingLiveStatus = new HostNotifyEventPayload
            {
                EventKind = "live_status",
                HostName = _hostName,
                RunningCount = counts.Item1,
                PendingApprovalCount = counts.Item2,
                ErrorCount = counts.Item3,
            };
            CancelDebounceLocked();
            cts = new CancellationTokenSource();
            _debounceCts = cts;
        }

        _ = FlushLiveStatusAfterDelayAsync(cts);
    }

    private async Task FlushLiveStatusAfterDelayAsync(CancellationTokenSource cts)
    {
        try
        {
            if (_liveStatusDebounce > TimeSpan.Zero)
            {
                await Task.Delay(_liveStatusDebounce, _timeProvider, cts.Token).ConfigureAwait(false);
            }
            if (cts.IsCancellationRequested) return;

            HostNotifyEventPayload? toSend;
            lock (_gate)
            {
                if (_disposed || !ReferenceEquals(_debounceCts, cts)) return;
                toSend = _pendingLiveStatus;
                _pendingLiveStatus = null;
                _debounceCts = null;
                if (toSend is null) return;
                var nextCounts = (toSend.RunningCount, toSend.PendingApprovalCount, toSend.ErrorCount);
                if (_lastSentCounts == nextCounts) return;
                _lastSentCounts = nextCounts;
            }

            await SendSafelyAsync(toSend, CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task SendSafelyAsync(HostNotifyEventPayload payload, CancellationToken cancellationToken)
    {
        try
        {
            await _sender(payload, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or RelayException or OperationCanceledException or ObjectDisposedException)
        {
            // Push reporting is best-effort and must never disturb core host E2EE session traffic.
        }
    }

    private void CancelDebounceLocked()
    {
        var existing = _debounceCts;
        _debounceCts = null;
        if (existing is null) return;
        try { existing.Cancel(); } catch (ObjectDisposedException) { }
        try { existing.Dispose(); } catch (ObjectDisposedException) { }
    }

    private static string SanitizeHostName(string raw)
    {
        var trimmed = string.IsNullOrWhiteSpace(raw) ? "Octopus Host" : raw.Trim();
        var clean = new string(trimmed.Where(c => !char.IsControl(c)).ToArray());
        return clean.Length <= 64 ? clean : clean[..64];
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _pendingLiveStatus = null;
            CancelDebounceLocked();
        }
    }
}

/// <summary>
/// Observes an <see cref="IHostWorkspace"/> on desktop or headless cloud hosts and translates session activity
/// transitions (<c>Working -&gt; Waiting/Error/Idle</c>) and aggregate live counts into zero-plaintext calls on
/// <see cref="HostPushEventReporter"/> (never emits code, commands, prompts, or chat text).
/// </summary>
public sealed class HostWorkspacePushObserver : IDisposable
{
    private readonly IHostWorkspace _workspace;
    private readonly HostPushEventReporter _reporter;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, string> _activities = new(StringComparer.Ordinal);
    private bool _disposed;

    public HostWorkspacePushObserver(IHostWorkspace workspace, HostPushEventReporter reporter)
    {
        _workspace = workspace;
        _reporter = reporter;
        _workspace.ItemChanged += OnItemChanged;
        _workspace.Changed += OnWorkspaceChanged;
    }

    private void OnItemChanged(ItemMessage item)
    {
        if (string.IsNullOrWhiteSpace(item.Id)) return;

        string? previous;
        int running;
        int waiting;
        int errors;

        lock (_gate)
        {
            if (_disposed) return;
            _activities.TryGetValue(item.Id, out previous);
            var next = item.Activity ?? ItemActivities.Idle;
            _activities[item.Id] = next;
            (running, waiting, errors) = CountLocked();
        }

        var activity = item.Activity ?? ItemActivities.Idle;
        if (string.Equals(previous, activity, StringComparison.Ordinal))
        {
            return;
        }

        if (string.Equals(activity, ItemActivities.Waiting, StringComparison.Ordinal))
        {
            _ = ReportApprovalAsync(item, running, waiting, errors);
        }
        else if (string.Equals(activity, ItemActivities.Error, StringComparison.Ordinal))
        {
            _ = _reporter.ReportTransitionAsync(
                "failed",
                "high",
                running,
                waiting,
                errors,
                projectId: item.ProjectId,
                itemId: item.Id);
        }
        else if (string.Equals(previous, ItemActivities.Working, StringComparison.Ordinal)
                 && string.Equals(activity, ItemActivities.Idle, StringComparison.Ordinal))
        {
            _ = _reporter.ReportTransitionAsync(
                "completed",
                "low",
                running,
                waiting,
                errors,
                projectId: item.ProjectId,
                itemId: item.Id);
        }
        else
        {
            _reporter.ReportLiveStatus(running, waiting, errors);
        }
    }

    private void OnWorkspaceChanged()
    {
        _ = SyncSnapshotCountsAsync();
    }

    /// <summary>Seeds or refreshes tracked session counts from the host workspace snapshot.</summary>
    public async Task SyncSnapshotCountsAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) return;
        try
        {
            var projects = await _workspace.ListProjectsAsync().ConfigureAwait(false);
            Dictionary<string, string> fresh = new(StringComparer.Ordinal);
            foreach (var project in projects)
            {
                if (cancellationToken.IsCancellationRequested || _disposed) return;
                var items = await _workspace.ListItemsAsync(project.Id).ConfigureAwait(false);
                foreach (var item in items)
                {
                    if (!string.IsNullOrWhiteSpace(item.Id))
                    {
                        fresh[item.Id] = item.Activity ?? ItemActivities.Idle;
                    }
                }
            }

            int running;
            int waiting;
            int errors;
            lock (_gate)
            {
                if (_disposed) return;
                _activities.Clear();
                foreach (var kv in fresh) _activities[kv.Key] = kv.Value;
                (running, waiting, errors) = CountLocked();
            }

            _reporter.ReportLiveStatus(running, waiting, errors);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    private async Task ReportApprovalAsync(ItemMessage item, int running, int waiting, int errors)
    {
        string? entryId = null;
        var risk = "medium";
        var pendingApprovals = Math.Max(1, waiting);

        try
        {
            var approvals = await _workspace.ListPendingApprovalsAsync().ConfigureAwait(false);
            if (approvals.Count > 0)
            {
                pendingApprovals = approvals.Count;
                var match = approvals.FirstOrDefault(a => string.Equals(a.ItemId, item.Id, StringComparison.Ordinal))
                    ?? approvals[0];
                entryId = match.EntryId;
                if (!string.IsNullOrWhiteSpace(match.Risk))
                {
                    risk = match.Risk!;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
        }

        await _reporter.ReportTransitionAsync(
            "approval",
            risk,
            running,
            pendingApprovals,
            errors,
            projectId: item.ProjectId,
            itemId: item.Id,
            entryId: entryId).ConfigureAwait(false);
    }

    private (int Running, int Waiting, int Errors) CountLocked()
    {
        var running = 0;
        var waiting = 0;
        var errors = 0;
        foreach (var state in _activities.Values)
        {
            switch (state)
            {
                case ItemActivities.Working: running++; break;
                case ItemActivities.Waiting: waiting++; break;
                case ItemActivities.Error: errors++; break;
            }
        }
        return (running, waiting, errors);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _activities.Clear();
        }
        _workspace.ItemChanged -= OnItemChanged;
        _workspace.Changed -= OnWorkspaceChanged;
    }
}
