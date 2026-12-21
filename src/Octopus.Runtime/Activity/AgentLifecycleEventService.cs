using System.Collections.Concurrent;
using Octopus.Agents.Signals;
using Octopus.App.Activity;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;

namespace Octopus.Runtime.Activity;

/// <summary>
/// Central coordinator for persistent, cursor-resumable, privacy-minimal agent lifecycle events (Issue #367).
/// Enforces per-project opt-in, purges history on revocation, maintains live session snapshots for expired-cursor
/// reconciliation, and fans out live persisted events to read-only subscribers.
/// </summary>
public interface IAgentLifecycleEventService
{
    int RetentionDays { get; }

    /// <summary>True when <paramref name="projectId"/> currently opts in to lifecycle event recording.</summary>
    bool IsProjectEnabled(string projectId);

    /// <summary>
    /// Enables or revokes lifecycle event recording for <paramref name="projectId"/>.
    /// Revoking immediately stops recording and purges all persisted events for that project.
    /// </summary>
    void SetProjectEnabled(string projectId, bool enabled);

    /// <summary>
    /// Records a privacy-minimal lifecycle event if <see cref="AgentLifecycleEventInput.ProjectId"/> is opted in.
    /// Returns null without writing to disk when the project has not opted in.
    /// </summary>
    AgentLifecycleEvent? Record(AgentLifecycleEventInput input);

    /// <summary>
    /// Reads persisted events strictly after <paramref name="cursor"/> across opted-in projects (optionally narrowed
    /// to <paramref name="projectId"/>). When <see cref="LifecycleEventReadResult.CursorExpired"/> is true, populates
    /// <see cref="LifecycleEventReadResult.Reconciliation"/> with active session snapshots for authorized projects.
    /// </summary>
    LifecycleEventReadResult Read(
        string? cursor,
        string? projectId = null,
        int limit = 100,
        bool fromStart = false);

    /// <summary>Returns the current tail cursor paired with live active session snapshots for opted-in projects.</summary>
    (string Cursor, IReadOnlyList<LifecycleSessionSnapshot> Sessions) GetSnapshot(string? projectId = null);

    /// <summary>Raised synchronously after a persisted event is committed for an opted-in project.</summary>
    event Action<AgentLifecycleEvent>? EventRecorded;
}

public sealed class AgentLifecycleEventService : IAgentLifecycleEventService, IDisposable
{
    private readonly ILifecycleEventStore _store;
    private readonly IProjectService _projects;
    private readonly IItemActivityService? _activity;
    private readonly IDisposable? _signalSubscription;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<string, LifecycleSessionSnapshot> _snapshots = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TerminalSessionTracker> _terminalTrackers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _pendingTerminalWaitReason = new(StringComparer.Ordinal);
    private readonly Lock _optInGate = new();
    private HashSet<string> _knownProjectIds = new(StringComparer.Ordinal);
    private bool _disposed;

    public AgentLifecycleEventService(
        ILifecycleEventStore store,
        IProjectService projects,
        IItemActivityService? activity = null,
        ISignalHub? signals = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(projects);
        _store = store;
        _projects = projects;
        _activity = activity;
        _timeProvider = timeProvider ?? TimeProvider.System;

        foreach (var project in _projects.Projects)
        {
            _knownProjectIds.Add(project.Id);
        }

        _projects.Changed += OnProjectsChanged;
        _signalSubscription = signals?.Subscribe(null, null, OnSignalReceived);
        if (_activity is not null)
        {
            _activity.Changed += OnActivityChanged;
            _activity.TurnCancelled += OnActivityTurnCancelled;
        }
    }

    public int RetentionDays => _store.RetentionDays;

    public event Action<AgentLifecycleEvent>? EventRecorded;

    public bool IsProjectEnabled(string projectId)
    {
        if (string.IsNullOrWhiteSpace(projectId)) return false;
        foreach (var project in _projects.Projects)
        {
            if (string.Equals(project.Id, projectId, StringComparison.Ordinal))
            {
                return project.LifecycleEventsEnabled;
            }
        }
        return false;
    }

    public void SetProjectEnabled(string projectId, bool enabled)
    {
        if (string.IsNullOrWhiteSpace(projectId)) return;
        _projects.SetLifecycleEventsEnabled(projectId, enabled);
        if (!enabled)
        {
            PurgeProjectState(projectId);
        }
    }

    public AgentLifecycleEvent? Record(AgentLifecycleEventInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (_disposed || !IsProjectEnabled(input.ProjectId)) return null;

        var recorded = _store.Append(input);
        UpdateSnapshot(recorded);
        EventRecorded?.Invoke(recorded);
        return recorded;
    }

    public LifecycleEventReadResult Read(
        string? cursor,
        string? projectId = null,
        int limit = 100,
        bool fromStart = false)
    {
        if (_disposed)
        {
            return new LifecycleEventReadResult([], "", false, false, null, 0, _store.RetentionDays);
        }

        var allowed = ResolveAllowedProjectIds(projectId);
        var result = _store.Read(cursor, allowed, limit, fromStart);
        if (!result.CursorExpired) return result;

        var snapshots = CollectSnapshots(allowed);
        return result with { Reconciliation = snapshots };
    }

    public (string Cursor, IReadOnlyList<LifecycleSessionSnapshot> Sessions) GetSnapshot(string? projectId = null)
    {
        if (_disposed) return ("", []);
        var allowed = ResolveAllowedProjectIds(projectId);
        var cursor = _store.GetTailCursor();
        return (cursor, CollectSnapshots(allowed));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _projects.Changed -= OnProjectsChanged;
        _signalSubscription?.Dispose();
        if (_activity is not null)
        {
            _activity.Changed -= OnActivityChanged;
            _activity.TurnCancelled -= OnActivityTurnCancelled;
        }
    }

    private HashSet<string> ResolveAllowedProjectIds(string? filterProjectId)
    {
        var allowed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var project in _projects.Projects)
        {
            if (!project.LifecycleEventsEnabled) continue;
            if (!string.IsNullOrWhiteSpace(filterProjectId)
                && !string.Equals(project.Id, filterProjectId.Trim(), StringComparison.Ordinal))
            {
                continue;
            }
            allowed.Add(project.Id);
        }
        return allowed;
    }

    private IReadOnlyList<LifecycleSessionSnapshot> CollectSnapshots(HashSet<string> allowedProjects)
    {
        if (allowedProjects.Count == 0 || _snapshots.IsEmpty) return [];
        var list = new List<LifecycleSessionSnapshot>();
        foreach (var snapshot in _snapshots.Values)
        {
            if (allowedProjects.Contains(snapshot.ProjectId)
                && !string.Equals(snapshot.State, AgentLifecycleSessionState.Ended, StringComparison.Ordinal))
            {
                list.Add(snapshot);
            }
        }
        list.Sort(static (a, b) => a.UpdatedAt.CompareTo(b.UpdatedAt));
        return list;
    }

    private void UpdateSnapshot(AgentLifecycleEvent ev)
    {
        if (ev.Kind == AgentLifecycleEventKind.SessionEnded)
        {
            _snapshots.TryRemove(ev.SessionId, out _);
            return;
        }

        var nextState = ev.Kind switch
        {
            AgentLifecycleEventKind.TurnStarted or AgentLifecycleEventKind.TurnResumed => AgentLifecycleSessionState.Working,
            AgentLifecycleEventKind.TurnWaiting => AgentLifecycleSessionState.Waiting,
            AgentLifecycleEventKind.TurnFailed => AgentLifecycleSessionState.Error,
            _ => AgentLifecycleSessionState.Idle,
        };

        var activeTurnId = ev.Kind is AgentLifecycleEventKind.TurnStarted or AgentLifecycleEventKind.TurnWaiting or AgentLifecycleEventKind.TurnResumed
            ? ev.TurnId
            : null;
        var waitReason = ev.Kind == AgentLifecycleEventKind.TurnWaiting ? ev.WaitReason : null;

        _snapshots[ev.SessionId] = new LifecycleSessionSnapshot(
            ProjectId: ev.ProjectId,
            SessionId: ev.SessionId,
            AgentId: ev.AgentId,
            Surface: ev.Surface,
            State: nextState,
            TurnId: activeTurnId,
            WaitReason: waitReason,
            UpdatedAt: ev.OccurredAt);
    }

    private void PurgeProjectState(string projectId)
    {
        _store.PurgeProject(projectId);
        foreach (var (sessionId, snapshot) in _snapshots)
        {
            if (string.Equals(snapshot.ProjectId, projectId, StringComparison.Ordinal))
            {
                _snapshots.TryRemove(sessionId, out _);
            }
        }
        foreach (var (sessionId, tracker) in _terminalTrackers)
        {
            if (string.Equals(tracker.ProjectId, projectId, StringComparison.Ordinal))
            {
                _terminalTrackers.TryRemove(sessionId, out _);
                _pendingTerminalWaitReason.TryRemove(sessionId, out _);
            }
        }
    }

    private void OnProjectsChanged(object? sender, ProjectChangedEventArgs e)
    {
        if (_disposed) return;

        if (e.Kind == ProjectChangeKind.Projects)
        {
            List<string> toPurge = [];
            lock (_optInGate)
            {
                var currentIds = new HashSet<string>(StringComparer.Ordinal);
                foreach (var project in _projects.Projects)
                {
                    currentIds.Add(project.Id);
                    if (!project.LifecycleEventsEnabled && e.Project is not null && string.Equals(e.Project.Id, project.Id, StringComparison.Ordinal))
                    {
                        toPurge.Add(project.Id);
                    }
                }
                foreach (var previousId in _knownProjectIds)
                {
                    if (!currentIds.Contains(previousId))
                    {
                        toPurge.Add(previousId);
                    }
                }
                _knownProjectIds = currentIds;
            }
            foreach (var projectId in toPurge)
            {
                PurgeProjectState(projectId);
            }
        }
        else if (e.Kind == ProjectChangeKind.Items && e.Project is { LifecycleEventsEnabled: true } proj && e.Item is { } removedItem)
        {
            if (!proj.Items.Any(i => string.Equals(i.Id, removedItem.Id, StringComparison.Ordinal))
                && _snapshots.TryRemove(removedItem.Id, out var ended))
            {
                _terminalTrackers.TryRemove(removedItem.Id, out _);
                _pendingTerminalWaitReason.TryRemove(removedItem.Id, out _);
                Record(new AgentLifecycleEventInput(
                    ProjectId: ended.ProjectId,
                    SessionId: ended.SessionId,
                    AgentId: ended.AgentId,
                    Surface: ended.Surface,
                    Kind: AgentLifecycleEventKind.SessionEnded,
                    OccurredAt: _timeProvider.GetUtcNow()));
            }
        }
    }

    private void OnSignalReceived(AgentSignal signal)
    {
        if (_disposed || string.IsNullOrWhiteSpace(signal.ItemId)) return;
        var channel = signal.Channel?.Trim().ToLowerInvariant();
        if (channel is "permission-request" or "approval-request")
        {
            _pendingTerminalWaitReason[signal.ItemId] = AgentWaitReason.ToolApproval;
        }
        else if (channel is "notification" or "user-input" or "elicitation")
        {
            _pendingTerminalWaitReason[signal.ItemId] = AgentWaitReason.UserInput;
        }
    }

    private void OnActivityChanged(object? sender, string itemId)
    {
        if (_disposed || _activity is null) return;
        var (project, item) = FindProjectItem(itemId);
        if (project is not { LifecycleEventsEnabled: true } || item is not { Kind: ProjectItemKind.Agent }) return;

        // Local GUI and remote mirrored sessions emit higher-fidelity events directly with exact wait reasons and turn ids.
        if (item.Surface == AgentSurface.Gui || !string.IsNullOrEmpty(project.RemoteHost)) return;

        var activity = _activity.Of(itemId);
        var agentId = item.AgentId ?? "unknown";
        var tracker = _terminalTrackers.GetOrAdd(item.Id, _ => new TerminalSessionTracker(project.Id));
        var now = _timeProvider.GetUtcNow();

        lock (tracker.Gate)
        {
            var prev = tracker.Activity;
            if (prev == activity) return;
            tracker.Activity = activity;

            switch (activity)
            {
                case ItemActivity.Working:
                    if (prev == ItemActivity.Waiting && !string.IsNullOrEmpty(tracker.TurnId))
                    {
                        Record(new AgentLifecycleEventInput(project.Id, item.Id, agentId, AgentLifecycleSurface.Terminal,
                            AgentLifecycleEventKind.TurnResumed, TurnId: tracker.TurnId, OccurredAt: now));
                    }
                    else
                    {
                        tracker.TurnId = Guid.NewGuid().ToString("N");
                        Record(new AgentLifecycleEventInput(project.Id, item.Id, agentId, AgentLifecycleSurface.Terminal,
                            AgentLifecycleEventKind.TurnStarted, TurnId: tracker.TurnId, OccurredAt: now));
                    }
                    break;

                case ItemActivity.Waiting:
                    tracker.TurnId ??= Guid.NewGuid().ToString("N");
                    var waitReason = _pendingTerminalWaitReason.TryRemove(item.Id, out var hinted)
                        ? hinted
                        : AgentWaitReason.Unspecified;
                    Record(new AgentLifecycleEventInput(project.Id, item.Id, agentId, AgentLifecycleSurface.Terminal,
                        AgentLifecycleEventKind.TurnWaiting, TurnId: tracker.TurnId, WaitReason: waitReason, OccurredAt: now));
                    break;

                case ItemActivity.Error:
                    Record(new AgentLifecycleEventInput(project.Id, item.Id, agentId, AgentLifecycleSurface.Terminal,
                        AgentLifecycleEventKind.TurnFailed, TurnId: tracker.TurnId, FailureKind: AgentLifecycleFailureKind.AgentError, OccurredAt: now));
                    tracker.TurnId = null;
                    break;

                case ItemActivity.Done:
                case ItemActivity.Idle:
                    if (prev is ItemActivity.Working or ItemActivity.Waiting)
                    {
                        var cancelled = tracker.Cancelled;
                        tracker.Cancelled = false;
                        Record(new AgentLifecycleEventInput(
                            project.Id,
                            item.Id,
                            agentId,
                            AgentLifecycleSurface.Terminal,
                            cancelled ? AgentLifecycleEventKind.TurnCancelled : AgentLifecycleEventKind.TurnCompleted,
                            TurnId: tracker.TurnId,
                            OccurredAt: now));
                        tracker.TurnId = null;
                    }
                    break;
            }
        }
    }

    private void OnActivityTurnCancelled(object? sender, string itemId)
    {
        if (_disposed) return;
        if (_terminalTrackers.TryGetValue(itemId, out var tracker))
        {
            lock (tracker.Gate)
            {
                tracker.Cancelled = true;
            }
        }
    }

    private (Project? Project, ProjectItem? Item) FindProjectItem(string itemId)
    {
        foreach (var project in _projects.Projects)
        {
            foreach (var item in project.Items)
            {
                if (string.Equals(item.Id, itemId, StringComparison.Ordinal))
                {
                    return (project, item);
                }
            }
        }
        return (null, null);
    }

    private sealed class TerminalSessionTracker(string projectId)
    {
        public string ProjectId { get; } = projectId;
        public Lock Gate { get; } = new();
        public ItemActivity Activity { get; set; } = ItemActivity.Idle;
        public string? TurnId { get; set; }
        public bool Cancelled { get; set; }
    }
}
