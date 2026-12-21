using Octopus.Remote.Protocol;

namespace Octopus.Remote.Host;

/// <summary>
/// Tracks per-session team ownership, Single-Driver Lease (<c>HandoffEpoch</c>), live spectators,
/// and pending handoff requests across concurrent <see cref="HostConnection"/> peers (<c>design/team/05</c> §2–3).
/// </summary>
public sealed class TeamSessionCoordinator
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, SessionState> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<Action<TeamSessionMetaMessage>>> _listeners = new(StringComparer.Ordinal);

    private sealed class SessionState
    {
        public required string ItemId { get; init; }
        public required string TeamId { get; init; }
        public required string OwnerAccountId { get; init; }
        public required string OwnerDisplayName { get; init; }
        public required string ActiveDriverAccountId { get; set; }
        public required string ActiveDriverDisplayName { get; set; }
        public string Visibility { get; set; } = "team_readonly";
        public long HandoffEpoch { get; set; }
        public string? PendingHandoffRequesterId { get; set; }
        public string? PendingHandoffRequesterName { get; set; }
        public string? PendingHandoffReason { get; set; }
        public Dictionary<string, (string AccountId, string DisplayName, string AccessLevel)> Spectators { get; } = new(StringComparer.Ordinal);
    }

    public TeamSessionMetaMessage RegisterSession(string itemId, TeamConnectionPrincipal owner, string visibility = "team_readonly")
    {
        TeamSessionMetaMessage snapshot;
        lock (_gate)
        {
            if (!_sessions.TryGetValue(itemId, out var state))
            {
                state = new SessionState
                {
                    ItemId = itemId,
                    TeamId = owner.TeamId,
                    OwnerAccountId = owner.AccountId,
                    OwnerDisplayName = owner.DisplayName,
                    ActiveDriverAccountId = owner.AccountId,
                    ActiveDriverDisplayName = owner.DisplayName,
                    Visibility = visibility,
                };
                _sessions[itemId] = state;
            }

            snapshot = ToMetaLocked(state);
        }

        Broadcast(itemId, snapshot);
        return snapshot;
    }

    public TeamSessionMetaMessage? GetMeta(string itemId)
    {
        lock (_gate)
        {
            return _sessions.TryGetValue(itemId, out var state) ? ToMetaLocked(state) : null;
        }
    }

    public (string? OwnerAccountId, string? ActiveDriverAccountId, string? Visibility) GetOwnership(string itemId)
    {
        lock (_gate)
        {
            return _sessions.TryGetValue(itemId, out var state)
                ? (state.OwnerAccountId, state.ActiveDriverAccountId, state.Visibility)
                : (null, null, null);
        }
    }

    public TeamSessionMetaMessage JoinSpectator(string itemId, string connectionKey, TeamConnectionPrincipal principal)
    {
        TeamSessionMetaMessage snapshot;
        lock (_gate)
        {
            if (!_sessions.TryGetValue(itemId, out var state))
            {
                // A read-only spectator attaching to an untracked session must not claim ownership or the driver lease
                // and lock out operators who have session.interact.
                var canDrive = principal.HasLevel(HostRpcAccessPolicy.LevelOperator) && principal.HasPermission("session.interact");
                state = new SessionState
                {
                    ItemId = itemId,
                    TeamId = principal.TeamId,
                    OwnerAccountId = canDrive ? principal.AccountId : "",
                    OwnerDisplayName = canDrive ? principal.DisplayName : "",
                    ActiveDriverAccountId = canDrive ? principal.AccountId : "",
                    ActiveDriverDisplayName = canDrive ? principal.DisplayName : "",
                    Visibility = "team_readonly",
                };
                _sessions[itemId] = state;
            }
            else if (string.IsNullOrWhiteSpace(state.ActiveDriverAccountId)
                && principal.HasLevel(HostRpcAccessPolicy.LevelOperator)
                && principal.HasPermission("session.interact"))
            {
                state.ActiveDriverAccountId = principal.AccountId;
                state.ActiveDriverDisplayName = principal.DisplayName;
            }

            state.Spectators[connectionKey] = (principal.AccountId, principal.DisplayName, principal.AccessLevel);
            snapshot = ToMetaLocked(state);
        }

        Broadcast(itemId, snapshot);
        return snapshot;
    }

    public void LeaveSpectator(string itemId, string connectionKey)
    {
        TeamSessionMetaMessage? snapshot = null;
        lock (_gate)
        {
            if (_sessions.TryGetValue(itemId, out var state) && state.Spectators.Remove(connectionKey))
            {
                snapshot = ToMetaLocked(state);
            }
        }

        if (snapshot is not null)
        {
            Broadcast(itemId, snapshot);
        }
    }

    public void LeaveAllSpectators(string connectionKey)
    {
        List<(string ItemId, TeamSessionMetaMessage Snapshot)>? updates = null;
        lock (_gate)
        {
            foreach (var (itemId, state) in _sessions)
            {
                if (state.Spectators.Remove(connectionKey))
                {
                    updates ??= [];
                    updates.Add((itemId, ToMetaLocked(state)));
                }
            }
        }

        if (updates is not null)
        {
            foreach (var (itemId, snap) in updates)
            {
                Broadcast(itemId, snap);
            }
        }
    }

    public (bool Allowed, string? Reason, TeamSessionMetaMessage? Snapshot) UpdateVisibility(
        string itemId,
        TeamConnectionPrincipal actor,
        string visibility)
    {
        var normalized = visibility?.Trim().ToLowerInvariant() ?? "";
        if (normalized is not ("private" or "team_readonly" or "team_collaborative" or "restricted"))
        {
            return (false, "invalid_visibility", null);
        }

        TeamSessionMetaMessage snapshot;
        lock (_gate)
        {
            if (!_sessions.TryGetValue(itemId, out var state))
            {
                state = new SessionState
                {
                    ItemId = itemId,
                    TeamId = actor.TeamId,
                    OwnerAccountId = actor.AccountId,
                    OwnerDisplayName = actor.DisplayName,
                    ActiveDriverAccountId = actor.AccountId,
                    ActiveDriverDisplayName = actor.DisplayName,
                };
                _sessions[itemId] = state;
            }

            var isOwnerOrMaintainer = string.Equals(state.OwnerAccountId, actor.AccountId, StringComparison.Ordinal)
                || actor.HasLevel(HostRpcAccessPolicy.LevelMaintainer)
                || actor.HasPermission("session.approve_team");
            if (!isOwnerOrMaintainer)
            {
                return (false, "session_owner_required", null);
            }

            state.Visibility = normalized;
            snapshot = ToMetaLocked(state);
        }

        Broadcast(itemId, snapshot);
        return (true, null, snapshot);
    }

    public (bool Allowed, string? Reason, TeamSessionMetaMessage? Snapshot) RequestHandoff(
        string itemId,
        TeamConnectionPrincipal requester,
        string? reason,
        bool force)
    {
        TeamSessionMetaMessage snapshot;
        lock (_gate)
        {
            if (!_sessions.TryGetValue(itemId, out var state))
            {
                return (false, "session_not_tracked", null);
            }

            if (string.Equals(state.ActiveDriverAccountId, requester.AccountId, StringComparison.Ordinal))
            {
                return (true, null, ToMetaLocked(state));
            }

            var canForce = requester.HasLevel(HostRpcAccessPolicy.LevelMaintainer) || requester.HasPermission("session.approve_team");
            if (force && canForce)
            {
                state.ActiveDriverAccountId = requester.AccountId;
                state.ActiveDriverDisplayName = requester.DisplayName;
                state.HandoffEpoch++;
                state.PendingHandoffRequesterId = null;
                state.PendingHandoffRequesterName = null;
                state.PendingHandoffReason = null;
                snapshot = ToMetaLocked(state);
            }
            else if (string.Equals(state.Visibility, "team_readonly", StringComparison.Ordinal) && !canForce)
            {
                return (false, "session_readonly_spectator", null);
            }
            else
            {
                state.PendingHandoffRequesterId = requester.AccountId;
                state.PendingHandoffRequesterName = requester.DisplayName;
                state.PendingHandoffReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
                snapshot = ToMetaLocked(state);
            }
        }

        Broadcast(itemId, snapshot);
        return (true, null, snapshot);
    }

    public (bool Allowed, string? Reason, TeamSessionMetaMessage? Snapshot) RespondHandoff(
        string itemId,
        TeamConnectionPrincipal responder,
        string requesterAccountId,
        bool approve)
    {
        TeamSessionMetaMessage snapshot;
        lock (_gate)
        {
            if (!_sessions.TryGetValue(itemId, out var state))
            {
                return (false, "session_not_tracked", null);
            }

            var canDecide = string.Equals(state.ActiveDriverAccountId, responder.AccountId, StringComparison.Ordinal)
                || string.Equals(state.OwnerAccountId, responder.AccountId, StringComparison.Ordinal)
                || responder.HasLevel(HostRpcAccessPolicy.LevelMaintainer)
                || responder.HasPermission("session.approve_team");
            if (!canDecide)
            {
                return (false, "handoff_response_denied", null);
            }

            if (approve)
            {
                var nextName = state.PendingHandoffRequesterId == requesterAccountId
                    ? state.PendingHandoffRequesterName ?? requesterAccountId
                    : state.Spectators.Values.FirstOrDefault(s => string.Equals(s.AccountId, requesterAccountId, StringComparison.Ordinal)).DisplayName ?? requesterAccountId;
                state.ActiveDriverAccountId = requesterAccountId;
                state.ActiveDriverDisplayName = nextName;
                state.HandoffEpoch++;
            }

            if (string.Equals(state.PendingHandoffRequesterId, requesterAccountId, StringComparison.Ordinal))
            {
                state.PendingHandoffRequesterId = null;
                state.PendingHandoffRequesterName = null;
                state.PendingHandoffReason = null;
            }

            snapshot = ToMetaLocked(state);
        }

        Broadcast(itemId, snapshot);
        return (true, null, snapshot);
    }

    public IDisposable Subscribe(string itemId, Action<TeamSessionMetaMessage> listener)
    {
        lock (_gate)
        {
            if (!_listeners.TryGetValue(itemId, out var list))
            {
                list = [];
                _listeners[itemId] = list;
            }

            list.Add(listener);
        }

        return new Subscription(this, itemId, listener);
    }

    private void Unsubscribe(string itemId, Action<TeamSessionMetaMessage> listener)
    {
        lock (_gate)
        {
            if (_listeners.TryGetValue(itemId, out var list))
            {
                list.Remove(listener);
                if (list.Count == 0)
                {
                    _listeners.Remove(itemId);
                }
            }
        }
    }

    private void Broadcast(string itemId, TeamSessionMetaMessage snapshot)
    {
        Action<TeamSessionMetaMessage>[] targets;
        lock (_gate)
        {
            if (!_listeners.TryGetValue(itemId, out var list) || list.Count == 0)
            {
                return;
            }

            targets = [.. list];
        }

        foreach (var target in targets)
        {
            try
            {
                target(snapshot);
            }
            catch
            {
                // Listener may be closing.
            }
        }
    }

    private static TeamSessionMetaMessage ToMetaLocked(SessionState state)
    {
        var deduped = new Dictionary<string, TeamSessionSpectatorMessage>(StringComparer.Ordinal);
        foreach (var s in state.Spectators.Values)
        {
            deduped[s.AccountId] = new TeamSessionSpectatorMessage
            {
                AccountId = s.AccountId,
                DisplayName = s.DisplayName,
                AccessLevel = s.AccessLevel,
                IsDriver = string.Equals(s.AccountId, state.ActiveDriverAccountId, StringComparison.Ordinal),
            };
        }

        return new TeamSessionMetaMessage
        {
            ItemId = state.ItemId,
            TeamId = state.TeamId,
            OwnerAccountId = state.OwnerAccountId,
            OwnerDisplayName = state.OwnerDisplayName,
            ActiveDriverAccountId = state.ActiveDriverAccountId,
            ActiveDriverDisplayName = state.ActiveDriverDisplayName,
            Visibility = state.Visibility,
            HandoffEpoch = state.HandoffEpoch,
            PendingHandoffRequesterId = state.PendingHandoffRequesterId,
            PendingHandoffRequesterName = state.PendingHandoffRequesterName,
            PendingHandoffReason = state.PendingHandoffReason,
            Spectators = [.. deduped.Values],
        };
    }

    private sealed class Subscription(TeamSessionCoordinator owner, string itemId, Action<TeamSessionMetaMessage> listener) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.Unsubscribe(itemId, listener);
            }
        }
    }
}
