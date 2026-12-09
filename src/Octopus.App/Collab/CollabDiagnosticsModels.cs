using Octopus.App.Activity;
using Octopus.App.Collab.Ledger;
using Octopus.Core.Agents;

namespace Octopus.App.Collab;

/// <summary>Immutable point-in-time diagnostic view of one collaboration task joined with live session telemetry.</summary>
public sealed record CollabTaskDiagnostic(
    string TaskId,
    string CallerItemId,
    string TargetItemId,
    string TargetAgentId,
    string Title,
    string Goal,
    CollabIsolationMode Isolation,
    CollabTaskStatus Status,
    string? Outcome,
    string? ExitReason,
    string? LatestActivity,
    string? Summary,
    string? BatchId,
    string? Stage,
    string? WorkspaceId,
    string? WorktreeBranch,
    string? WorktreePath,
    string? ThreadId,
    string? AccountId,
    string? SourceSnapshotId,
    DateTimeOffset CreatedAt,
    DateTimeOffset? CompletedAt,
    bool IsHumanOwned,
    int PendingExpectationCount,
    int ActiveWakeupCount,
    SessionTelemetrySnapshot? Telemetry)
{
    public bool IsFinished => Status is CollabTaskStatus.Completed or CollabTaskStatus.Failed or CollabTaskStatus.Cancelled;

    public TimeSpan ElapsedDuration =>
        (CompletedAt ?? DateTimeOffset.UtcNow) - CreatedAt is var delta && delta > TimeSpan.Zero
            ? delta
            : TimeSpan.Zero;
}

/// <summary>Immutable point-in-time diagnostic view of one collaboration batch and its evaluation counts.</summary>
public sealed record CollabBatchDiagnostic(
    string BatchId,
    string CallerItemId,
    string Title,
    CollabBatchJoinPolicy JoinPolicy,
    CollabBatchWakePolicy WakePolicy,
    CollabBatchState State,
    bool Paused,
    bool Triggered,
    string? TriggeredReason,
    string? WakeDeliveryState,
    bool IsHumanOwned,
    DateTimeOffset CreatedAt,
    DateTimeOffset? SealedAt,
    DateTimeOffset? SettledAt,
    BatchEvaluation Evaluation,
    IReadOnlyList<CollabTaskDiagnostic> Members)
{
    public bool IsFinished => State is CollabBatchState.Settled or CollabBatchState.Cancelled;

    public bool CanResume =>
        !Triggered
        && (Paused
            || State == CollabBatchState.Paused
            || (State == CollabBatchState.Sealed && JoinPolicy == CollabBatchJoinPolicy.Manual));

    public bool CanCancel =>
        !IsFinished
        || Members.Any(m => !m.IsFinished);

    public long TotalTokens => Members.Sum(m => m.Telemetry?.TotalTokens ?? 0);

    public double? TotalCostUsd
    {
        get
        {
            double sum = 0;
            var any = false;
            foreach (var member in Members)
            {
                if (member.Telemetry?.CostAmount is { } cost)
                {
                    sum += cost;
                    any = true;
                }
            }
            return any ? sum : null;
        }
    }
}

/// <summary>Lock-safe snapshot of collaboration runtime state for one project.</summary>
public sealed record CollabProjectDiagnosticsSnapshot(
    string ProjectId,
    DateTimeOffset CapturedAt,
    IReadOnlyList<CollabBatchDiagnostic> Batches,
    IReadOnlyList<CollabTaskDiagnostic> Tasks,
    IReadOnlyList<CollabBubbledApproval> PendingApprovals,
    int PendingExpectationCount,
    int ActiveWakeupCount)
{
    public int ActiveTaskCount => Tasks.Count(t => !t.IsFinished);
    public int ActiveBatchCount => Batches.Count(b => !b.IsFinished);
    public int PendingApprovalCount => PendingApprovals.Count;
    public int AttentionCount => ActiveTaskCount + PendingApprovalCount;
}
