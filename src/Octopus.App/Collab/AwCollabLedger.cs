using System.Globalization;
using System.Text;

namespace Octopus.App.Collab;

/// <summary>Event categories stored in <see cref="AwCollabLedger"/>.</summary>
public enum AwCollabLedgerEventKind
{
    FanOut,
    Delegation,
    Approval,
    Convergence,
    Delivery,
    Error,
}

/// <summary>Immutable collaboration event entry recorded in <see cref="AwCollabLedger"/>.</summary>
public sealed record AwCollabLedgerEntry(
    long Sequence,
    DateTimeOffset Timestamp,
    AwCollabLedgerEventKind Kind,
    string Actor,
    string? Target,
    string Summary,
    string? Status = null,
    string? TaskId = null,
    string? DeliveryId = null);

/// <summary>
/// Thread-safe bounded append-only collaboration event ledger with deterministic <see cref="TimeProvider"/>
/// timestamps and Markdown diagnostic export.
/// </summary>
public sealed class AwCollabLedger
{
    public const int DefaultMaxEntries = 500;

    private readonly object _gate = new();
    private readonly TimeProvider _timeProvider;
    private readonly int _maxEntries;
    private readonly Queue<AwCollabLedgerEntry> _entries = new();
    private long _sequence;

    public AwCollabLedger(int maxEntries = DefaultMaxEntries, TimeProvider? timeProvider = null)
    {
        _maxEntries = Math.Max(1, maxEntries);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Raised after an entry is appended to the ledger (invoked outside the ledger lock).</summary>
    public event EventHandler<AwCollabLedgerEntry>? EntryAppended;

    public int MaxEntries => _maxEntries;

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    public long LastSequence
    {
        get
        {
            lock (_gate)
            {
                return _sequence;
            }
        }
    }

    /// <summary>Appends a new immutable event entry, evicting the oldest entry if retention exceeds <see cref="MaxEntries"/>.</summary>
    public AwCollabLedgerEntry Append(
        AwCollabLedgerEventKind kind,
        string actor,
        string summary,
        string? target = null,
        string? status = null,
        string? taskId = null,
        string? deliveryId = null)
    {
        var normalizedActor = string.IsNullOrWhiteSpace(actor) ? "system" : actor.Trim();
        var normalizedSummary = string.IsNullOrWhiteSpace(summary) ? kind.ToString() : summary.Trim();
        var normalizedTarget = string.IsNullOrWhiteSpace(target) ? null : target.Trim();
        var normalizedStatus = string.IsNullOrWhiteSpace(status) ? null : status.Trim();
        var normalizedTaskId = string.IsNullOrWhiteSpace(taskId) ? null : taskId.Trim();
        var normalizedDeliveryId = string.IsNullOrWhiteSpace(deliveryId) ? null : deliveryId.Trim();

        AwCollabLedgerEntry entry;
        lock (_gate)
        {
            _sequence++;
            entry = new AwCollabLedgerEntry(
                Sequence: _sequence,
                Timestamp: _timeProvider.GetUtcNow(),
                Kind: kind,
                Actor: normalizedActor,
                Target: normalizedTarget,
                Summary: normalizedSummary,
                Status: normalizedStatus,
                TaskId: normalizedTaskId,
                DeliveryId: normalizedDeliveryId);

            _entries.Enqueue(entry);
            while (_entries.Count > _maxEntries)
            {
                _entries.Dequeue();
            }
        }

        EntryAppended?.Invoke(this, entry);
        return entry;
    }

    /// <summary>Returns all retained ledger entries in chronological order (oldest first).</summary>
    public IReadOnlyList<AwCollabLedgerEntry> GetEntries()
    {
        lock (_gate)
        {
            return [.. _entries];
        }
    }

    /// <summary>Returns up to <paramref name="maxCount"/> most recent entries (newest first).</summary>
    public IReadOnlyList<AwCollabLedgerEntry> GetRecent(int maxCount = 20)
    {
        var limit = Math.Max(0, maxCount);
        if (limit == 0)
        {
            return [];
        }

        AwCollabLedgerEntry[] snapshot;
        lock (_gate)
        {
            snapshot = [.. _entries];
        }

        var take = Math.Min(limit, snapshot.Length);
        var result = new AwCollabLedgerEntry[take];
        for (var i = 0; i < take; i++)
        {
            result[i] = snapshot[snapshot.Length - 1 - i];
        }

        return result;
    }

    /// <summary>Returns retained entries matching <paramref name="kind"/> in chronological order.</summary>
    public IReadOnlyList<AwCollabLedgerEntry> QueryByKind(AwCollabLedgerEventKind kind)
    {
        lock (_gate)
        {
            var result = new List<AwCollabLedgerEntry>();
            foreach (var entry in _entries)
            {
                if (entry.Kind == kind)
                {
                    result.Add(entry);
                }
            }

            return result;
        }
    }

    /// <summary>Exports the retained ledger (and optional policy/delivery metadata) as a Markdown diagnostic report.</summary>
    public string ExportMarkdown(
        string? title = null,
        AwCollabPolicySummary? policy = null,
        AwCollabDeliveryMetrics? deliveryMetrics = null)
    {
        var entries = GetEntries();
        var generatedAt = _timeProvider.GetUtcNow();
        var heading = string.IsNullOrWhiteSpace(title) ? "Collaboration Diagnostic Ledger" : title.Trim();

        var sb = new StringBuilder(512);
        sb.Append("# ").Append(heading).Append('\n');
        sb.Append('\n');
        sb.Append("- Generated: ").Append(generatedAt.ToString("O", CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("- Entries: ")
            .Append(entries.Count.ToString(CultureInfo.InvariantCulture))
            .Append(" / ")
            .Append(_maxEntries.ToString(CultureInfo.InvariantCulture))
            .Append('\n');

        if (policy is not null)
        {
            sb.Append("- Policy: ")
                .Append(policy.PillLabel)
                .Append(" (Isolation=")
                .Append(policy.IsolationMode)
                .Append(", MaxDepth=")
                .Append(policy.MaxDelegationDepth.ToString(CultureInfo.InvariantCulture))
                .Append(", MaxFanOut=")
                .Append(policy.MaxConcurrentFanOut.ToString(CultureInfo.InvariantCulture))
                .Append(", AutoApproveRO=")
                .Append(policy.AutoApproveReadOnly ? "true" : "false")
                .Append(")\n");
        }

        if (deliveryMetrics is not null)
        {
            sb.Append("- Deliveries: ")
                .Append("Pending=").Append(deliveryMetrics.PendingCount.ToString(CultureInfo.InvariantCulture))
                .Append(", Delivered=").Append(deliveryMetrics.DeliveredCount.ToString(CultureInfo.InvariantCulture))
                .Append(", Acknowledged=").Append(deliveryMetrics.AcknowledgedCount.ToString(CultureInfo.InvariantCulture))
                .Append(", TimedOut=").Append(deliveryMetrics.TimedOutCount.ToString(CultureInfo.InvariantCulture))
                .Append(", Failed=").Append(deliveryMetrics.FailedCount.ToString(CultureInfo.InvariantCulture))
                .Append(", BotDelegations=").Append(deliveryMetrics.BotDelegationCount.ToString(CultureInfo.InvariantCulture))
                .Append('\n');
        }

        sb.Append('\n');
        if (entries.Count == 0)
        {
            sb.Append("_No collaboration events recorded._\n");
            return sb.ToString();
        }

        sb.Append("| # | Time (UTC) | Kind | Actor | Target | Status | Summary |\n");
        sb.Append("| --- | --- | --- | --- | --- | --- | --- |\n");
        foreach (var entry in entries)
        {
            sb.Append("| ")
                .Append(entry.Sequence.ToString(CultureInfo.InvariantCulture))
                .Append(" | ")
                .Append(entry.Timestamp.ToUniversalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture))
                .Append(" | ")
                .Append(entry.Kind)
                .Append(" | ")
                .Append(EscapeCell(entry.Actor))
                .Append(" | ")
                .Append(EscapeCell(entry.Target ?? "-"))
                .Append(" | ")
                .Append(EscapeCell(entry.Status ?? "-"))
                .Append(" | ")
                .Append(EscapeCell(entry.Summary))
                .Append(" |\n");
        }

        return sb.ToString();
    }

    private static string EscapeCell(string value) =>
        value
            .Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal)
            .Replace("\r", " ", StringComparison.Ordinal)
            .Replace("|", "\\|", StringComparison.Ordinal);
}
