namespace Octopus.Core.Agents;

/// <summary>Canonical agent lifecycle event kinds persisted for resumable external consumption (Issue #367).</summary>
public static class AgentLifecycleEventKind
{
    public const string SessionStarted = "session_started";
    public const string SessionEnded = "session_ended";
    public const string TurnStarted = "turn_started";
    public const string TurnWaiting = "turn_waiting";
    public const string TurnResumed = "turn_resumed";
    public const string TurnCompleted = "turn_completed";
    public const string TurnFailed = "turn_failed";
    public const string TurnCancelled = "turn_cancelled";

    public static bool IsValid(string? kind) => kind is
        SessionStarted or SessionEnded or TurnStarted or TurnWaiting
        or TurnResumed or TurnCompleted or TurnFailed or TurnCancelled;
}

/// <summary>Structured reason why a session entered the waiting state (privacy-minimal; no prompt or tool text).</summary>
public static class AgentWaitReason
{
    public const string ToolApproval = "tool_approval";
    public const string PlanApproval = "plan_approval";
    public const string UserInput = "user_input";
    public const string UrlElicitation = "url_elicitation";
    public const string AuthRequired = "auth_required";
    public const string Unspecified = "unspecified";

    public static string Normalize(string? reason) => reason switch
    {
        ToolApproval => ToolApproval,
        PlanApproval => PlanApproval,
        UserInput => UserInput,
        UrlElicitation => UrlElicitation,
        AuthRequired => AuthRequired,
        _ => Unspecified,
    };
}

/// <summary>Coarse, non-PII error classification for <see cref="AgentLifecycleEventKind.TurnFailed"/>.</summary>
public static class AgentLifecycleFailureKind
{
    public const string AuthRequired = "auth_required";
    public const string TransportLost = "transport_lost";
    public const string AgentError = "agent_error";
    public const string Unknown = "unknown";

    public static string Normalize(string? kind) => kind switch
    {
        AuthRequired => AuthRequired,
        TransportLost => TransportLost,
        AgentError => AgentError,
        _ => Unknown,
    };
}

/// <summary>Execution surface where the lifecycle transition was observed.</summary>
public static class AgentLifecycleSurface
{
    public const string Gui = "gui";
    public const string Terminal = "terminal";
    public const string Remote = "remote";

    public static string Normalize(string? surface) => surface switch
    {
        Gui => Gui,
        Terminal => Terminal,
        Remote => Remote,
        _ => Gui,
    };
}

/// <summary>Coarse session state used in reconciliation snapshots when a consumer's cursor has expired.</summary>
public static class AgentLifecycleSessionState
{
    public const string Idle = "idle";
    public const string Working = "working";
    public const string Waiting = "waiting";
    public const string Error = "error";
    public const string Ended = "ended";
}

/// <summary>Input fields for recording a privacy-minimal agent lifecycle event.</summary>
public sealed record AgentLifecycleEventInput(
    string ProjectId,
    string SessionId,
    string AgentId,
    string Surface,
    string Kind,
    string? TurnId = null,
    string? WaitReason = null,
    string? FailureKind = null,
    DateTimeOffset? OccurredAt = null);

/// <summary>
/// Persisted, privacy-minimal agent lifecycle event carrying a stable <see cref="EventId"/> and monotonic
/// <see cref="Cursor"/>. Intentionally excludes prompts, transcripts, tool arguments, file paths, and raw errors.
/// </summary>
public sealed record AgentLifecycleEvent(
    long Sequence,
    string Cursor,
    string EventId,
    DateTimeOffset OccurredAt,
    string ProjectId,
    string SessionId,
    string AgentId,
    string Surface,
    string Kind,
    string? TurnId = null,
    string? WaitReason = null,
    string? FailureKind = null,
    int SchemaVersion = 1);

/// <summary>Minimal live state of one session used to reconcile consumers after cursor expiry or initial attach.</summary>
public sealed record LifecycleSessionSnapshot(
    string ProjectId,
    string SessionId,
    string AgentId,
    string Surface,
    string State,
    string? TurnId,
    string? WaitReason,
    DateTimeOffset UpdatedAt);

/// <summary>Page returned by <see cref="ILifecycleEventStore.Read"/> and the read-only plugin lifecycle API.</summary>
public sealed record LifecycleEventReadResult(
    IReadOnlyList<AgentLifecycleEvent> Events,
    string NextCursor,
    bool HasMore,
    bool CursorExpired,
    string? OldestCursor,
    long LatestSequence,
    int RetentionDays,
    IReadOnlyList<LifecycleSessionSnapshot>? Reconciliation = null);

/// <summary>Persistent, cursor-resumable append-only store for privacy-minimal agent lifecycle events.</summary>
public interface ILifecycleEventStore
{
    int RetentionDays { get; }
    int MaxEvents { get; }

    /// <summary>Appends one event and returns its persisted representation with monotonic sequence, cursor, and stable id.</summary>
    AgentLifecycleEvent Append(AgentLifecycleEventInput input);

    /// <summary>
    /// Reads events strictly after <paramref name="cursor"/> filtered to <paramref name="allowedProjectIds"/>.
    /// When <paramref name="cursor"/> is null or empty, returns an empty page positioned at the current tail cursor
    /// (unless <paramref name="fromStart"/> is true, in which case reading begins at the oldest retained event).
    /// </summary>
    LifecycleEventReadResult Read(
        string? cursor,
        IReadOnlyCollection<string> allowedProjectIds,
        int limit = 100,
        bool fromStart = false);

    /// <summary>Returns the current tail cursor representing all events persisted so far.</summary>
    string GetTailCursor();

    /// <summary>Immediately deletes all persisted lifecycle events belonging to <paramref name="projectId"/>.</summary>
    int PurgeProject(string projectId);

    /// <summary>Applies TTL and max-row retention limits immediately.</summary>
    int Prune();
}
