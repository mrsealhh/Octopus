using System.Globalization;

namespace Octopus.App.Collab;

/// <summary>Delivery lifecycle state for inter-agent messages, fan-out dispatches, and bot delegations.</summary>
public enum AwCollabDeliveryStatus
{
    Queued,
    Delivered,
    Acknowledged,
    TimedOut,
    Failed,
}

/// <summary>Category of collaboration dispatch tracked by <see cref="AwCollabDeliveryTracker"/>.</summary>
public enum AwCollabDeliveryKind
{
    Message,
    FanOut,
    Delegation,
    BotDelegation,
    Convergence,
}

/// <summary>Immutable snapshot of one tracked collaboration delivery.</summary>
public sealed record AwCollabDeliveryRecord(
    string DeliveryId,
    AwCollabDeliveryKind Kind,
    string SourceId,
    string TargetId,
    string? TaskId,
    string? Summary,
    AwCollabDeliveryStatus Status,
    int AttemptCount,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? ErrorMessage = null)
{
    public bool IsTerminal => Status is AwCollabDeliveryStatus.Acknowledged
        or AwCollabDeliveryStatus.TimedOut
        or AwCollabDeliveryStatus.Failed;

    public bool IsPending => Status == AwCollabDeliveryStatus.Queued;
}

/// <summary>Immutable aggregate delivery counts produced by <see cref="AwCollabDeliveryTracker"/>.</summary>
public sealed record AwCollabDeliveryMetrics(
    int TotalTracked,
    int PendingCount,
    int DeliveredCount,
    int AcknowledgedCount,
    int TimedOutCount,
    int FailedCount,
    int BotDelegationCount)
{
    public int TotalDeliveredOrAcknowledged => DeliveredCount + AcknowledgedCount;

    public int TotalFailedOrTimedOut => FailedCount + TimedOutCount;
}

/// <summary>
/// Thread-safe bounded tracker for inter-agent messages, fan-out dispatches, and bot delegations.
/// Tracks transitions across <see cref="AwCollabDeliveryStatus"/>, retries, and summary metrics.
/// </summary>
public sealed class AwCollabDeliveryTracker
{
    public const int DefaultMaxHistory = 256;

    private readonly object _gate = new();
    private readonly TimeProvider _timeProvider;
    private readonly int _maxHistory;
    private readonly Dictionary<string, AwCollabDeliveryRecord> _records = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _order = new();
    private readonly Dictionary<string, LinkedListNode<string>> _orderNodes = new(StringComparer.Ordinal);
    private long _sequence;

    public AwCollabDeliveryTracker(int maxHistory = DefaultMaxHistory, TimeProvider? timeProvider = null)
    {
        _maxHistory = Math.Max(1, maxHistory);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public int MaxHistory => _maxHistory;

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _records.Count;
            }
        }
    }

    /// <summary>Queues a new collaboration delivery and evicts the oldest entry if history exceeds <see cref="MaxHistory"/>.</summary>
    public AwCollabDeliveryRecord Enqueue(
        string sourceId,
        string targetId,
        AwCollabDeliveryKind kind = AwCollabDeliveryKind.Message,
        string? taskId = null,
        string? summary = null,
        string? deliveryId = null)
    {
        var normalizedSource = string.IsNullOrWhiteSpace(sourceId) ? "unknown" : sourceId.Trim();
        var normalizedTarget = string.IsNullOrWhiteSpace(targetId) ? "unknown" : targetId.Trim();
        var normalizedTaskId = string.IsNullOrWhiteSpace(taskId) ? null : taskId.Trim();
        var normalizedSummary = string.IsNullOrWhiteSpace(summary) ? null : summary.Trim();

        lock (_gate)
        {
            var id = string.IsNullOrWhiteSpace(deliveryId)
                ? NextDeliveryIdLocked()
                : deliveryId.Trim();
            var now = _timeProvider.GetUtcNow();

            var record = new AwCollabDeliveryRecord(
                DeliveryId: id,
                Kind: kind,
                SourceId: normalizedSource,
                TargetId: normalizedTarget,
                TaskId: normalizedTaskId,
                Summary: normalizedSummary,
                Status: AwCollabDeliveryStatus.Queued,
                AttemptCount: 1,
                CreatedAt: now,
                UpdatedAt: now);

            if (_orderNodes.TryGetValue(id, out var existingNode))
            {
                _order.Remove(existingNode);
            }

            var node = _order.AddLast(id);
            _orderNodes[id] = node;
            _records[id] = record;

            while (_order.Count > _maxHistory)
            {
                var oldestId = _order.First!.Value;
                _order.RemoveFirst();
                _orderNodes.Remove(oldestId);
                _records.Remove(oldestId);
            }

            return record;
        }
    }

    /// <summary>Transitions <paramref name="deliveryId"/> to <see cref="AwCollabDeliveryStatus.Delivered"/>.</summary>
    public AwCollabDeliveryRecord? MarkDelivered(string deliveryId, string? summary = null) =>
        Transition(deliveryId, AwCollabDeliveryStatus.Delivered, summary: summary, errorMessage: null, clearError: true);

    /// <summary>Transitions <paramref name="deliveryId"/> to <see cref="AwCollabDeliveryStatus.Acknowledged"/>.</summary>
    public AwCollabDeliveryRecord? MarkAcknowledged(string deliveryId, string? summary = null) =>
        Transition(deliveryId, AwCollabDeliveryStatus.Acknowledged, summary: summary, errorMessage: null, clearError: true);

    /// <summary>Transitions <paramref name="deliveryId"/> to <see cref="AwCollabDeliveryStatus.TimedOut"/>.</summary>
    public AwCollabDeliveryRecord? MarkTimedOut(string deliveryId, string? reason = null) =>
        Transition(
            deliveryId,
            AwCollabDeliveryStatus.TimedOut,
            summary: null,
            errorMessage: string.IsNullOrWhiteSpace(reason) ? "Delivery timed out." : reason.Trim(),
            clearError: false);

    /// <summary>Transitions <paramref name="deliveryId"/> to <see cref="AwCollabDeliveryStatus.Failed"/>.</summary>
    public AwCollabDeliveryRecord? MarkFailed(string deliveryId, string? errorMessage = null) =>
        Transition(
            deliveryId,
            AwCollabDeliveryStatus.Failed,
            summary: null,
            errorMessage: string.IsNullOrWhiteSpace(errorMessage) ? "Delivery failed." : errorMessage.Trim(),
            clearError: false);

    /// <summary>Increments attempt count and returns <paramref name="deliveryId"/> to <see cref="AwCollabDeliveryStatus.Queued"/>.</summary>
    public AwCollabDeliveryRecord? RecordRetry(string deliveryId, string? summary = null)
    {
        if (string.IsNullOrWhiteSpace(deliveryId))
        {
            return null;
        }

        lock (_gate)
        {
            var id = deliveryId.Trim();
            if (!_records.TryGetValue(id, out var existing))
            {
                return null;
            }

            var updated = existing with
            {
                Status = AwCollabDeliveryStatus.Queued,
                AttemptCount = existing.AttemptCount + 1,
                Summary = string.IsNullOrWhiteSpace(summary) ? existing.Summary : summary.Trim(),
                ErrorMessage = null,
                UpdatedAt = _timeProvider.GetUtcNow(),
            };
            _records[id] = updated;
            return updated;
        }
    }

    /// <summary>Looks up a tracked delivery by id.</summary>
    public AwCollabDeliveryRecord? Get(string deliveryId)
    {
        if (string.IsNullOrWhiteSpace(deliveryId))
        {
            return null;
        }

        lock (_gate)
        {
            return _records.GetValueOrDefault(deliveryId.Trim());
        }
    }

    /// <summary>Finds the most recent tracked delivery associated with <paramref name="taskId"/>.</summary>
    public AwCollabDeliveryRecord? GetLatestForTask(string taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId))
        {
            return null;
        }

        var trimmed = taskId.Trim();
        lock (_gate)
        {
            for (var node = _order.Last; node is not null; node = node.Previous)
            {
                if (_records.TryGetValue(node.Value, out var record)
                    && string.Equals(record.TaskId, trimmed, StringComparison.Ordinal))
                {
                    return record;
                }
            }

            return null;
        }
    }

    /// <summary>Returns all tracked deliveries in chronological order (oldest first).</summary>
    public IReadOnlyList<AwCollabDeliveryRecord> GetAll()
    {
        lock (_gate)
        {
            var list = new List<AwCollabDeliveryRecord>(_order.Count);
            foreach (var id in _order)
            {
                if (_records.TryGetValue(id, out var record))
                {
                    list.Add(record);
                }
            }

            return list;
        }
    }

    /// <summary>Returns up to <paramref name="maxCount"/> most recent deliveries (newest first).</summary>
    public IReadOnlyList<AwCollabDeliveryRecord> GetRecent(int maxCount = 50)
    {
        var limit = Math.Max(0, maxCount);
        if (limit == 0)
        {
            return [];
        }

        lock (_gate)
        {
            var list = new List<AwCollabDeliveryRecord>(Math.Min(limit, _order.Count));
            for (var node = _order.Last; node is not null && list.Count < limit; node = node.Previous)
            {
                if (_records.TryGetValue(node.Value, out var record))
                {
                    list.Add(record);
                }
            }

            return list;
        }
    }

    /// <summary>Computes a lock-safe aggregate metrics snapshot across all tracked deliveries.</summary>
    public AwCollabDeliveryMetrics GetMetrics()
    {
        lock (_gate)
        {
            var pending = 0;
            var delivered = 0;
            var acked = 0;
            var timedOut = 0;
            var failed = 0;
            var botDelegations = 0;

            foreach (var record in _records.Values)
            {
                switch (record.Status)
                {
                    case AwCollabDeliveryStatus.Queued:
                        pending++;
                        break;
                    case AwCollabDeliveryStatus.Delivered:
                        delivered++;
                        break;
                    case AwCollabDeliveryStatus.Acknowledged:
                        acked++;
                        break;
                    case AwCollabDeliveryStatus.TimedOut:
                        timedOut++;
                        break;
                    case AwCollabDeliveryStatus.Failed:
                        failed++;
                        break;
                }

                if (record.Kind == AwCollabDeliveryKind.BotDelegation)
                {
                    botDelegations++;
                }
            }

            return new AwCollabDeliveryMetrics(
                TotalTracked: _records.Count,
                PendingCount: pending,
                DeliveredCount: delivered,
                AcknowledgedCount: acked,
                TimedOutCount: timedOut,
                FailedCount: failed,
                BotDelegationCount: botDelegations);
        }
    }

    /// <summary>Clears all tracked delivery records and returns how many were removed.</summary>
    public int Clear()
    {
        lock (_gate)
        {
            var count = _records.Count;
            _records.Clear();
            _order.Clear();
            _orderNodes.Clear();
            return count;
        }
    }

    private AwCollabDeliveryRecord? Transition(
        string deliveryId,
        AwCollabDeliveryStatus status,
        string? summary,
        string? errorMessage,
        bool clearError)
    {
        if (string.IsNullOrWhiteSpace(deliveryId))
        {
            return null;
        }

        lock (_gate)
        {
            var id = deliveryId.Trim();
            if (!_records.TryGetValue(id, out var existing))
            {
                return null;
            }

            var updated = existing with
            {
                Status = status,
                Summary = string.IsNullOrWhiteSpace(summary) ? existing.Summary : summary.Trim(),
                ErrorMessage = clearError ? null : (errorMessage ?? existing.ErrorMessage),
                UpdatedAt = _timeProvider.GetUtcNow(),
            };
            _records[id] = updated;
            return updated;
        }
    }

    private string NextDeliveryIdLocked()
    {
        _sequence++;
        return string.Create(CultureInfo.InvariantCulture, $"dlv-{_sequence:D4}");
    }
}
