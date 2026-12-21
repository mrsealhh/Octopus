namespace Octopus.App.Collab;

/// <summary>
/// Immutable point-in-time diagnostic snapshot of desktop multi-agent collaboration state,
/// combining session counts, delivery tracker metrics, policy summary, and recent ledger entries.
/// </summary>
public sealed record AwCollabDiagnosticsSnapshot(
    DateTimeOffset CapturedAt,
    int TotalSessions,
    int ActiveWorkers,
    int PendingApprovals,
    int PendingDeliveries,
    int FailedDeliveries,
    int BotDelegations,
    AwCollabPolicySummary PolicySummary,
    IReadOnlyList<AwCollabLedgerEntry> RecentLedgerEntries,
    AwCollabDeliveryMetrics? DeliveryMetrics = null)
{
    public int AttentionCount => ActiveWorkers + PendingApprovals + FailedDeliveries;
}
