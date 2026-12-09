namespace Octopus.App.Collab;

/// <summary>Constants and helpers for human-initiated multi-agent fan-out dispatches.</summary>
public static class CollabFanOut
{
    public const int MinSeats = 2;
    public const int MaxSeats = 4;
    public const string HumanOwnerPrefix = "human:";

    /// <summary>Returns the canonical non-agent batch/task owner key for a project's human fan-out.</summary>
    public static string HumanOwnerKey(string projectId) => $"{HumanOwnerPrefix}{projectId}";

    /// <summary>Returns true when <paramref name="ownerKey"/> identifies a human-owned project batch rather than an agent session.</summary>
    public static bool IsHumanOwnerKey(string? ownerKey) =>
        !string.IsNullOrWhiteSpace(ownerKey)
        && ownerKey.StartsWith(HumanOwnerPrefix, StringComparison.Ordinal)
        && ownerKey.Length > HumanOwnerPrefix.Length;
}

/// <summary>One parallel candidate seat in a human-initiated fan-out dispatch.</summary>
public sealed record HumanFanOutSeat(
    string AgentId,
    string? ModelId = null,
    string? Effort = null,
    string? AccountId = null,
    string? Label = null);

/// <summary>Request payload for dispatching a shared prompt across 2–4 isolated local worktree candidates.</summary>
public sealed record HumanFanOutRequest(
    string Prompt,
    IReadOnlyList<HumanFanOutSeat> Seats,
    bool IncludeUncommittedChanges = false,
    string? Title = null,
    string? Permission = null);

/// <summary>Per-seat outcome of a human-initiated fan-out dispatch.</summary>
public sealed record HumanFanOutCandidateResult(
    int SeatIndex,
    string AgentId,
    string? ModelId,
    string? Effort,
    string? AccountId,
    bool Succeeded,
    string? TaskId = null,
    string? SessionId = null,
    string? ThreadId = null,
    string? WorkspaceId = null,
    string? WorktreeBranch = null,
    string? WorktreePath = null,
    string? Error = null);

/// <summary>Aggregate result returned by <see cref="ICollabCoordinator.DispatchHumanFanOutAsync"/>.</summary>
public sealed record HumanFanOutResult(
    bool Succeeded,
    string? BatchId,
    string OwnerKey,
    string? SnapshotId,
    string? SnapshotHead,
    string? SnapshotFingerprint,
    IReadOnlyList<HumanFanOutCandidateResult> Candidates,
    string? Error = null);
