using Octopus.App.Activity;
using Octopus.App.Collab.Ledger;
using Octopus.Core.Agents;

namespace Octopus.App.Collab;

public sealed partial class CollabCoordinator
{
    private sealed record TaskLedgerCopy(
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
        int PendingCount,
        int ActiveWakeupCount);

    private sealed record BatchLedgerCopy(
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
        DateTimeOffset CreatedAt,
        DateTimeOffset? SealedAt,
        DateTimeOffset? SettledAt,
        BatchEvaluation Evaluation,
        IReadOnlyList<string> MemberTaskIds);

    /// <summary>
    /// Lock-safe point-in-time diagnostic snapshot of collaboration runtime state for <paramref name="projectId"/>.
    /// Reads <see cref="CollabLedger"/> under <c>_ledger.Gate</c>, copies immutable records, releases the lock, and
    /// then joins live <see cref="ISessionTelemetryService"/> metrics outside the ledger lock.
    /// </summary>
    public CollabProjectDiagnosticsSnapshot GetProjectDiagnosticsSnapshot(string projectId)
    {
        var now = DateTimeOffset.UtcNow;
        if (string.IsNullOrWhiteSpace(projectId))
        {
            return new CollabProjectDiagnosticsSnapshot("", now, [], [], [], 0, 0);
        }

        // Snapshot project membership lock-free via CollabProjectIndex BEFORE acquiring _ledger.Gate.
        var humanOwnerKey = CollabFanOut.HumanOwnerKey(projectId);
        var projectItems = _index.ItemsOf(projectId);
        var projectWorkspaces = _index.WorkspacesOf(projectId);

        var itemIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in projectItems)
        {
            itemIds.Add(item.Id);
        }
        var workspaceIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var ws in projectWorkspaces)
        {
            workspaceIds.Add(ws.Id);
        }

        List<BatchLedgerCopy> batchCopies;
        List<TaskLedgerCopy> taskCopies;
        List<CollabBubbledApproval> approvals;
        int totalPending;
        int totalWakeups;

        lock (_ledger.Gate)
        {
            var matchedBatchIds = new HashSet<string>(StringComparer.Ordinal);
            batchCopies = [];
            foreach (var batch in _ledger.Batches.Values)
            {
                var belongs = string.Equals(batch.CallerItemId, humanOwnerKey, StringComparison.Ordinal)
                    || itemIds.Contains(batch.CallerItemId)
                    || batch.Members.Any(m => itemIds.Contains(m.SessionId));
                if (!belongs) continue;

                matchedBatchIds.Add(batch.BatchId);
                batchCopies.Add(new BatchLedgerCopy(
                    batch.BatchId,
                    batch.CallerItemId,
                    batch.Title,
                    batch.JoinPolicy,
                    batch.WakePolicy,
                    batch.State,
                    batch.Paused,
                    batch.Triggered,
                    batch.TriggeredReason,
                    batch.WakeDeliveryState,
                    batch.CreatedAt,
                    batch.SealedAt,
                    batch.SettledAt,
                    _ledger.EvaluateBatch(batch),
                    batch.Members.Select(m => m.TaskId).ToArray()));
            }

            var pendingCountsByItem = new Dictionary<string, int>(StringComparer.Ordinal);
            var wakeupCountsByItem = new Dictionary<string, int>(StringComparer.Ordinal);

            totalPending = 0;
            foreach (var (targetId, list) in _ledger.Pending)
            {
                var count = list.Count;
                if (count == 0) continue;
                pendingCountsByItem[targetId] = count;
                if (itemIds.Contains(targetId))
                {
                    totalPending += count;
                }
            }

            totalWakeups = 0;
            foreach (var (targetId, list) in _ledger.ActiveWakeups)
            {
                var count = list.Count;
                if (count == 0) continue;
                wakeupCountsByItem[targetId] = count;
                if (itemIds.Contains(targetId))
                {
                    totalWakeups += count;
                }
            }

            taskCopies = [];
            foreach (var task in _ledger.Tasks.Values)
            {
                var belongs = string.Equals(task.CallerItemId, humanOwnerKey, StringComparison.Ordinal)
                    || itemIds.Contains(task.CallerItemId)
                    || itemIds.Contains(task.TargetItemId)
                    || (!string.IsNullOrWhiteSpace(task.WorkspaceId) && workspaceIds.Contains(task.WorkspaceId))
                    || (!string.IsNullOrWhiteSpace(task.BatchId) && matchedBatchIds.Contains(task.BatchId));
                if (!belongs) continue;

                var summary = !string.IsNullOrWhiteSpace(task.ReportedSummary)
                    ? task.ReportedSummary
                    : !string.IsNullOrWhiteSpace(task.ResultSummary)
                        ? task.ResultSummary
                        : task.LatestActivity;

                taskCopies.Add(new TaskLedgerCopy(
                    task.TaskId,
                    task.CallerItemId,
                    task.TargetItemId,
                    task.TargetAgentId,
                    task.Title,
                    task.Goal,
                    task.Isolation,
                    task.Status,
                    task.Outcome,
                    task.ExitReason,
                    task.LatestActivity,
                    summary,
                    task.BatchId,
                    task.Stage,
                    task.WorkspaceId,
                    task.WorktreeBranch,
                    task.WorktreePath,
                    task.ThreadId,
                    task.AccountId,
                    task.SourceSnapshotId,
                    task.CreatedAt,
                    task.CompletedAt,
                    pendingCountsByItem.GetValueOrDefault(task.TargetItemId),
                    wakeupCountsByItem.GetValueOrDefault(task.TargetItemId)));
            }

            approvals = _ledger.Approvals.Values
                .Where(a => !a.IsResolved
                    && (string.Equals(a.ParentItemId, humanOwnerKey, StringComparison.Ordinal)
                        || itemIds.Contains(a.ParentItemId)
                        || itemIds.Contains(a.ChildItemId)))
                .ToList();
        }

        // Join live telemetry OUTSIDE _ledger.Gate so locks never nest.
        var taskDiagnostics = new List<CollabTaskDiagnostic>(taskCopies.Count);
        var taskById = new Dictionary<string, CollabTaskDiagnostic>(taskCopies.Count, StringComparer.Ordinal);
        foreach (var copy in taskCopies
            .OrderBy(t => t.Status is CollabTaskStatus.Completed or CollabTaskStatus.Failed or CollabTaskStatus.Cancelled)
            .ThenByDescending(t => t.CreatedAt))
        {
            var telemetry = _telemetry?.Get(copy.TargetItemId);
            var diag = new CollabTaskDiagnostic(
                copy.TaskId,
                copy.CallerItemId,
                copy.TargetItemId,
                copy.TargetAgentId,
                copy.Title,
                copy.Goal,
                copy.Isolation,
                copy.Status,
                copy.Outcome,
                copy.ExitReason,
                copy.LatestActivity,
                copy.Summary,
                copy.BatchId,
                copy.Stage,
                copy.WorkspaceId,
                copy.WorktreeBranch,
                copy.WorktreePath,
                copy.ThreadId,
                copy.AccountId,
                copy.SourceSnapshotId,
                copy.CreatedAt,
                copy.CompletedAt,
                CollabFanOut.IsHumanOwnerKey(copy.CallerItemId),
                copy.PendingCount,
                copy.ActiveWakeupCount,
                telemetry);
            taskDiagnostics.Add(diag);
            taskById[diag.TaskId] = diag;
        }

        var batchDiagnostics = new List<CollabBatchDiagnostic>(batchCopies.Count);
        foreach (var copy in batchCopies
            .OrderBy(b => b.State is CollabBatchState.Settled or CollabBatchState.Cancelled)
            .ThenByDescending(b => b.CreatedAt))
        {
            var members = new List<CollabTaskDiagnostic>(copy.MemberTaskIds.Count);
            foreach (var memberTaskId in copy.MemberTaskIds)
            {
                if (taskById.TryGetValue(memberTaskId, out var memberDiag))
                {
                    members.Add(memberDiag);
                }
            }
            batchDiagnostics.Add(new CollabBatchDiagnostic(
                copy.BatchId,
                copy.CallerItemId,
                copy.Title,
                copy.JoinPolicy,
                copy.WakePolicy,
                copy.State,
                copy.Paused,
                copy.Triggered,
                copy.TriggeredReason,
                copy.WakeDeliveryState,
                CollabFanOut.IsHumanOwnerKey(copy.CallerItemId),
                copy.CreatedAt,
                copy.SealedAt,
                copy.SettledAt,
                copy.Evaluation,
                members));
        }

        return new CollabProjectDiagnosticsSnapshot(
            projectId,
            now,
            batchDiagnostics,
            taskDiagnostics,
            approvals,
            totalPending,
            totalWakeups);
    }

    /// <summary>
    /// Resumes a paused or sealed-manual batch on behalf of the local human user from the diagnostics panel.
    /// Delegates to <see cref="BatchResumeAsync"/> with the batch's recorded owner key so MCP agent ownership rules stay intact.
    /// </summary>
    public async Task<bool> ResumeBatchAsHumanAsync(string batchId, string? note = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(batchId)) return false;

        string? ownerId;
        bool canResume;
        lock (_ledger.Gate)
        {
            if (_ledger.FindBatch(batchId) is not { } batch) return false;
            ownerId = batch.CallerItemId;
            canResume = !batch.Triggered
                && (batch.Paused
                    || batch.State == CollabBatchState.Paused
                    || (batch.State == CollabBatchState.Sealed && batch.JoinPolicy == CollabBatchJoinPolicy.Manual));
        }

        if (!canResume || string.IsNullOrWhiteSpace(ownerId)) return false;

        var result = await BatchResumeAsync(
            ownerId,
            batchId,
            string.IsNullOrWhiteSpace(note) ? "Resumed by user from Collab Diagnostics." : note.Trim(),
            ct).ConfigureAwait(false);
        var ok = result["isError"]?.GetValue<bool>() != true;
        if (ok)
        {
            RaiseChanged(ownerId);
        }
        return ok;
    }

    /// <summary>
    /// Cancels all unfinished tasks in <paramref name="batchId"/> and marks the batch cancelled on behalf of the local human user.
    /// </summary>
    public async Task<bool> CancelBatchAsHumanAsync(string batchId, string reason, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(batchId)) return false;

        string? ownerId;
        List<string> activeTaskIds;
        var batchStillOpen = false;
        lock (_ledger.Gate)
        {
            if (_ledger.FindBatch(batchId) is not { } batch) return false;
            ownerId = batch.CallerItemId;
            activeTaskIds = batch.Members
                .Select(m => m.TaskId)
                .Where(tid => _ledger.Tasks.TryGetValue(tid, out var t) && !t.IsFinished)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            batchStillOpen = !batch.IsFinished;
        }

        var effectiveReason = string.IsNullOrWhiteSpace(reason)
            ? "Cancelled by user from Collab Diagnostics."
            : reason.Trim();

        var cancelledAny = false;
        foreach (var taskId in activeTaskIds)
        {
            if (await CancelTaskAsync(taskId, effectiveReason, ct).ConfigureAwait(false))
            {
                cancelledAny = true;
            }
        }

        if (batchStillOpen)
        {
            lock (_ledger.Gate)
            {
                if (_ledger.FindBatch(batchId) is { } batch && !batch.IsFinished)
                {
                    batch.Paused = false;
                    _ledger.SetBatchState(batch, CollabBatchState.Cancelled);
                    cancelledAny = true;
                }
            }
            _ledger.Flush();
        }

        if (cancelledAny)
        {
            RaiseChanged(ownerId);
        }
        return cancelledAny;
    }
}
