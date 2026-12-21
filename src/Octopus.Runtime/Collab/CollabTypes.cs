using System.Text.Json.Nodes;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Core.Terminals;
using Octopus.FileSystem;

namespace Octopus.App.Collab;

/// <summary>The lifecycle fact behind an aborted turn or session; batch exception rules use this rather than a failure flag alone.</summary>
public enum CollabAbortKind
{
    /// <summary>The provider reported an error (or authentication ended the turn).</summary>
    Error,
    /// <summary>The process exited unexpectedly without a user action.</summary>
    ProcessExit,
    /// <summary>The channel or terminal link closed or failed to connect.</summary>
    Disconnect,
    /// <summary>The user stopped the turn or removed its queued prompt; not an exceptional batch fact.</summary>
    UserStop,
}

public enum CollabTaskStatus
{
    Queued,
    Running,
    WaitingApproval,
    Completed,
    Failed,
    Cancelled,
}

/// <summary>Where a negotiation thread stands. <see cref="CollabThreadStatusKeys"/> gives the wire / persisted spelling.</summary>
public enum CollabThreadStatus
{
    /// <summary>Open: a reply is expected or may follow.</summary>
    Active,
    /// <summary>Both sides consider it settled (also the outcome of an implicit end-of-turn report).</summary>
    Agreed,
    /// <summary>The responder cannot proceed.</summary>
    Blocked,
    /// <summary>The task behind it was cancelled, or a participant stopped or went away.</summary>
    Cancelled,
    /// <summary>Octopus restarted while it was open.</summary>
    Interrupted,
    /// <summary>Its hop budget is used up; the user can extend it.</summary>
    PausedBudget,
}

public static class CollabThreadStatusKeys
{
    /// <summary>The spelling used in tool results, the ledger file and the UI (<c>paused_budget</c>).</summary>
    public static string ToKey(this CollabThreadStatus status) => status switch
    {
        CollabThreadStatus.Agreed => "agreed",
        CollabThreadStatus.Blocked => "blocked",
        CollabThreadStatus.Cancelled => "cancelled",
        CollabThreadStatus.Interrupted => "interrupted",
        CollabThreadStatus.PausedBudget => "paused_budget",
        _ => "active",
    };

    public static CollabThreadStatus Parse(string? key) => key switch
    {
        "agreed" => CollabThreadStatus.Agreed,
        "blocked" => CollabThreadStatus.Blocked,
        "cancelled" => CollabThreadStatus.Cancelled,
        "interrupted" => CollabThreadStatus.Interrupted,
        "paused_budget" => CollabThreadStatus.PausedBudget,
        "active" => CollabThreadStatus.Active,
        _ => CollabThreadStatus.Interrupted,
    };
}

/// <summary>The typed reply vocabulary (PRIM-03) and its mapping to the legacy thread status.</summary>
public static class CollabResults
{
    public const string Agreed = "agreed";
    public const string Continue = "continue";
    public const string Blocked = "blocked";
    public const string NeedsInput = "needs_input";
    /// <summary>A turn ended without reply_thread: attributed, but not a definite outcome.</summary>
    public const string TentativeImplicitReport = "tentative_implicit_report";
    /// <summary>A PTY finished without a typed result: screen text cannot prove the task outcome.</summary>
    public const string AmbiguousTerminalOutput = "ambiguous_terminal_output";

    public static string? NormalizeOutcome(string? value)
    {
        var key = value?.Trim().ToLowerInvariant();
        return key is Agreed or Continue or Blocked or NeedsInput ? key : null;
    }

    /// <summary>Wire outcomes plus the two conservative attribution values; never invents an agreement.</summary>
    public static string? NormalizeReportOutcome(string? value)
    {
        var normalized = NormalizeOutcome(value);
        if (normalized is not null) return normalized;
        var key = value?.Trim().ToLowerInvariant();
        return key switch
        {
            TentativeImplicitReport => TentativeImplicitReport,
            AmbiguousTerminalOutput => AmbiguousTerminalOutput,
            _ => null,
        };
    }

    public static string? NormalizeStatus(string? value)
    {
        var key = value?.Trim().ToLowerInvariant();
        return key is Continue or Agreed or Blocked ? key : null;
    }

    public static string? OutcomeFromStatus(string status) => status switch
    {
        Agreed => Agreed,
        Blocked => Blocked,
        _ => Continue,
    };

    /// <summary><c>needs_input</c> keeps the thread open, so it uses the legacy <c>continue</c> status.</summary>
    public static string StatusFromOutcome(string? outcome) => outcome switch
    {
        Agreed => Agreed,
        Blocked => Blocked,
        _ => Continue,
    };

    /// <summary>A terminal reason only when the report ends this attempt; <c>continue</c> keeps it open.</summary>
    public static string? ExitReasonForOutcome(string? outcome) => outcome switch
    {
        Agreed => Agreed,
        Blocked => Blocked,
        NeedsInput => NeedsInput,
        _ => null,
    };
}

/// <summary>
/// Typed reasons a delegated task reached a terminal state, as reported by the surface that saw it. Null means the
/// path could not say; callers must not infer more than the surface proved.
/// </summary>
public static class CollabExitReasons
{
    /// <summary>The delegate reported or ended its turn normally.</summary>
    public const string Agreed = "agreed";
    /// <summary>The delegate reported that it needs the caller's answer; the task stays open.</summary>
    public const string NeedsInput = "needs_input";
    /// <summary>A person stopped the delegate (locally or through a scoped collaboration cancel).</summary>
    public const string CancelledByUser = "cancelled_by_user";
    /// <summary>The agent's process or session failed or went away mid-task.</summary>
    public const string ProcessExited = "process_exited";
    /// <summary>The connection to the other computer was lost.</summary>
    public const string ConnectFailed = "connect_failed";
    /// <summary>The delegate replied blocked.</summary>
    public const string Blocked = "blocked";
    /// <summary>The result could not be attributed or recovered; a person should check the session.</summary>
    public const string Ambiguous = "ambiguous_terminal_output";
}

public static class CollabTerminalExit
{
    public static string Describe(TerminalExit exit) => exit.Signal is { } signal
        ? $"Terminal session was terminated by signal {signal} before the task reported a result."
        : exit.ExitCode switch
        {
            0 => "Terminal session ended normally before the task reported a result (code 0).",
            { } code => $"Terminal session exited unexpectedly before the task reported a result (code {code}).",
            _ => "Terminal session ended before the task reported a result.",
        };
}

public sealed class CollabTaskRecord
{
    public required string TaskId { get; init; }
    public required string CallerItemId { get; init; }
    public required string TargetItemId { get; init; }
    public required string TargetAgentId { get; init; }
    public required string Title { get; init; }
    public required string Goal { get; init; }
    public required CollabIsolationMode Isolation { get; init; }
    public string? WorktreeBranch { get; init; }
    public string? WorktreePath { get; init; }
    /// <summary>The local project's <see cref="Octopus.Core.Projects.ProjectWorkspace.Id"/> for this delegated worktree (local or remote device).</summary>
    public string? WorkspaceId { get; init; }
    /// <summary>The controller's HEAD commit sha the remote device worktree was created from; null for local/shared tasks.</summary>
    public string? BaseCommit { get; init; }
    /// <summary>When true, automatically fetches a completed remote device worktree into local refs/heads/octopus/device/...</summary>
    public bool AutoFetch { get; init; }
    /// <summary>Local branch created/updated by fetch_workspace or auto_fetch (refs/heads/octopus/device/...).</summary>
    public string? FetchedLocalBranch { get; set; }
    /// <summary>Commit sha last fetched locally for this task's remote workspace.</summary>
    public string? FetchedHeadSha { get; set; }
    /// <summary>Diff stat reported by the last workspace fetch.</summary>
    public string? FetchedDiffStat { get; set; }
    /// <summary>Uncommitted file count left on the remote workspace at the time of the last fetch.</summary>
    public int? FetchedLeftUncommitted { get; set; }
    /// <summary>Error text when auto_fetch failed on completion (non-fatal; caller can retry fetch_workspace).</summary>
    public string? AutoFetchError { get; set; }
    /// <summary>Canonical local workspace path approved for artifact reads at delegation; null means no artifact access.</summary>
    public string? ArtifactWorkspacePath { get; init; }
    /// <summary>The exact workspace object approved for artifact reads at delegation. In-memory only; restored tasks have none.</summary>
    public ProjectWorkspace? ArtifactWorkspace { get; init; }
    public string? ArtifactWorkspaceId { get; init; }
    public string? ArtifactWorkspaceBranch { get; init; }
    /// <summary>Filesystem object identity of <see cref="ArtifactWorkspacePath"/> at delegation; null means unverified.</summary>
    public FileSystemObjectIdentity? ArtifactWorkspaceIdentity { get; init; }
    /// <summary>True when this delegation was admitted under the independent-judge policy.</summary>
    public bool IndependentJudgeRequested { get; init; }
    /// <summary>True once durable independent-judge prompt-write confirmation has been persisted for this task's lifecycle.</summary>
    public bool IndependentJudgeConfirmed { get; set; }
    /// <summary>Event id of the durable confirmation event; used to keep publication deferred until commit completes.</summary>
    public string? IndependentJudgeConfirmationEventId { get; set; }
    /// <summary>Durable recovery intent for a successful judge report held while confirmation was in flight.</summary>
    public CollabHeldJudgeReport? HeldJudgeReport { get; set; }
    /// <summary>The immutable dispatch-time independent-judge classification used for idempotent keyed retries.</summary>
    public string? IndependentJudgeReceiptJson { get; set; }
    public string? ThreadId { get; init; }
    public CollabTaskStatus Status { get; set; } = CollabTaskStatus.Running;
    public string? LatestActivity { get; set; }
    public string? ResultSummary { get; set; }
    /// <summary>The summary carried by the latest structured report; lifecycle status changes must not rewrite it.</summary>
    public string? ReportedSummary { get; set; }
    /// <summary>The delivery that created this task (creation identity); the latest report is <see cref="ResultDeliveryId"/>.</summary>
    public string? DeliveryId { get; init; }
    /// <summary>The delivery of the latest explicit report, including follow-ups; null before any report.</summary>
    public string? ResultDeliveryId { get; set; }
    /// <summary>The typed outcome of the latest explicit report (agreed, continue, blocked, needs_input); null when unreported.</summary>
    public string? Outcome { get; set; }
    /// <summary>Why the reported attempt ended (<see cref="CollabExitReasons"/>); null while it can still progress or when unconfirmed.</summary>
    public string? ExitReason { get; set; }
    /// <summary>References reported by the delegate (stored verbatim; never read by the host).</summary>
    public List<string> Artifacts { get; set; } = [];
    /// <summary>Files the delegate said it changed (stored verbatim; never read by the host).</summary>
    public List<string> ModifiedFiles { get; set; } = [];
    /// <summary>The account this delegation was launched under; null means the launch default was not named.</summary>
    public string? AccountId { get; init; }
    /// <summary>The paired host or Octopus Cloud device id running this task; null for tasks on this computer.</summary>
    public string? RemoteHostId { get; init; }
    /// <summary>The exact snapshot receipt this delegation was materialized from; null for ordinary unpinned delegation.</summary>
    public string? SourceSnapshotId { get; init; }
    public string? SourceSnapshotFingerprint { get; init; }
    public string? SourceSnapshotHead { get; init; }
    /// <summary>The ordered context file names carried in the delegation envelope; part of exact retry identity.</summary>
    public List<string> ContextFiles { get; init; } = [];
    /// <summary>Caller-controlled retry correlation key; without one a pinned request intentionally creates a fresh seat.</summary>
    public string? DedupKey { get; init; }
    /// <summary>Hash of the full first-prompt and batch context an independent-judge key is bound to; in-memory/ledger metadata for retry equality.</summary>
    public string? IndependentJudgeContextHash { get; init; }
    /// <summary>The normalized batch input used when this keyed request was admitted; part of exact retry identity.</summary>
    public string? BatchId { get; init; }
    /// <summary>The normalized batch stage input used when this keyed request was admitted; part of exact retry identity.</summary>
    public string? Stage { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? CompletedAt { get; set; }

    /// <summary>Coordinator event sequence of the last change; lets <c>await_events</c> report each change exactly once.</summary>
    public long UpdatedSeq { get; set; }

    public bool IsFinished => Status is CollabTaskStatus.Completed or CollabTaskStatus.Failed or CollabTaskStatus.Cancelled;
}

/// <summary>
/// Durable recovery intent for an automatic or in-flight independent-judge final report withheld until
/// durable confirmation exists. Persisted on the task record so a restart after confirmation can replay
/// and settle the report cleanly instead of cancelling the task as interrupted.
/// </summary>
public sealed class CollabHeldJudgeReport
{
    public required string ResponderItemId { get; init; }
    public required string ThreadId { get; init; }
    public required string Message { get; init; }
    public required string Status { get; init; }
    public bool IsImplicitFallback { get; init; }
    public string? Outcome { get; init; }
    public string? Summary { get; init; }
    public List<string> Artifacts { get; init; } = [];
    public List<string> ModifiedFiles { get; init; } = [];
    public string? ExplicitDeliveryId { get; init; }
    public string? ResolvedDeliveryId { get; init; }
    public bool SettlementResolved { get; init; }
    public string? LinkedCallerItemId { get; init; }
    public string? LinkedTaskId { get; init; }
    public string? RecipientOverride { get; init; }
    public string? ExitReason { get; init; }
    public bool FromTurnCompletion { get; init; }
    public string? DurableEventId { get; init; }
    public string? MessageId { get; init; }
    public int? ReservedRound { get; init; }
    public bool Dispatch { get; init; } = true;
    public bool DeferDurableDeliveryState { get; init; }
}

public sealed class CollabMessageRecord
{
    public required string MessageId { get; init; }
    public required string ThreadId { get; init; }
    public required string FromItemId { get; init; }
    public required string FromLabel { get; init; }
    public string? FromAgentId { get; init; }
    public string? ToItemId { get; init; }
    public string? ToLabel { get; init; }
    public int Round { get; init; }
    public required string Text { get; init; }
    public string Status { get; init; } = "continue";
    /// <summary>The typed outcome this reply reported; null for a delegation message or an implicit turn-end report.</summary>
    public string? Outcome { get; init; }
    /// <summary>A concise result summary distinct from the reply text; null for legacy messages.</summary>
    public string? Summary { get; init; }
    public List<string> Artifacts { get; init; } = [];
    public List<string> ModifiedFiles { get; init; } = [];
    /// <summary>The delivery this reply settled: explicit, inferred from the open turn, or kept from the same report turn.</summary>
    public string? DeliveryId { get; init; }
    /// <summary>Why the reported attempt ended (agreed, blocked, needs_input, tentative_implicit_report, ambiguous_terminal_output).</summary>
    public string? ExitReason { get; init; }
    public bool IsUserInterjection { get; init; }
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
}

public sealed class CollabThreadRecord
{
    public required string ThreadId { get; init; }
    public required string Title { get; set; }
    public required string InitiatorItemId { get; init; }
    public List<string> ParticipantItemIds { get; init; } = [];
    public int Hops { get; set; }
    public int MaxHops { get; set; } = CollabSettings.DefaultMaxNegotiationHops;
    public CollabThreadStatus Status { get; set; } = CollabThreadStatus.Active;
    public string StatusKey => Status.ToKey();
    public List<CollabMessageRecord> Messages { get; init; } = [];
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Coordinator event sequence of the last change; lets <c>await_events</c> report each change exactly once.</summary>
    public long UpdatedSeq { get; set; }

    /// <summary>True once the thread can no longer progress without a new message (agreed, blocked, cancelled, interrupted, out of budget).</summary>
    public bool IsClosed => Status != CollabThreadStatus.Active;
}

public sealed class CollabBubbledApproval
{
    private readonly Action<bool> _respond;
    private int _resolved;

    public CollabBubbledApproval(
        string approvalId,
        string parentItemId,
        string childItemId,
        string childAgentId,
        string childTitle,
        string toolTitle,
        string? detail,
        string? warningMessage,
        Action<bool> respond)
    {
        ApprovalId = approvalId;
        ParentItemId = parentItemId;
        ChildItemId = childItemId;
        ChildAgentId = childAgentId;
        ChildTitle = childTitle;
        ToolTitle = toolTitle;
        Detail = detail;
        WarningMessage = warningMessage;
        _respond = respond;
    }

    public string ApprovalId { get; }
    public string ParentItemId { get; }
    public string ChildItemId { get; }
    public string ChildAgentId { get; }
    public string ChildTitle { get; }
    public string ToolTitle { get; }
    public string? Detail { get; }
    public string? WarningMessage { get; }
    public bool IsResolved => Volatile.Read(ref _resolved) != 0;

    public bool TryRespond(bool allow)
    {
        if (Interlocked.Exchange(ref _resolved, 1) != 0) return false;
        _respond(allow);
        return true;
    }
}

/// <summary>Explicit identity of a collaboration turn or queued delivery.</summary>
public sealed record CollabTurnRef(
    string? ThreadId = null,
    string? TaskId = null,
    string? DeliveryId = null,
    string? ExternalTurnKey = null,
    string? CallerLabel = null,
    string? CallerDevice = null)
{
    public bool HasIdentity =>
        !string.IsNullOrWhiteSpace(ThreadId)
        || !string.IsNullOrWhiteSpace(TaskId)
        || !string.IsNullOrWhiteSpace(DeliveryId);
}

/// <summary>Single explicit delivery request passed to production <see cref="ICollabSessionBridge"/> implementations.</summary>
public sealed record CollabDeliveryRequest(
    string PromptText,
    string? ThreadId = null,
    string? TaskId = null,
    string? DeliveryId = null,
    bool ExpectReply = false,
    Func<bool>? ShouldCommit = null,
    /// <summary>A terminal bridge rejects the prompt while its program is working instead of pasting into the turn.</summary>
    bool RequireIdle = false,
    bool CompleteLandedPaste = false,
    /// <summary>
    /// True for internal agent-to-agent wakeup signals (replies, completions, batch settlements). GUI tabs keep these in
    /// a hidden coalesced wakeup lane rather than the user's visible send queue (<c>QueuedPrompts</c>).
    /// </summary>
    bool IsInternalWakeup = false)
{
    public CollabTurnRef Turn => new(ThreadId, TaskId, DeliveryId);
}

/// <summary>
/// The launch facts a live session actually started with. Held as one immutable record so a reader cannot mix
/// fields from two different connections.
/// </summary>
public sealed record CollabLaunchEvidence(
    string? AccountDirectory,
    string? WorkingDirectory,
    string? AccountId,
    string? BackendRef,
    string? Home = null,
    bool AccountEnvironmentPresent = false,
    string? ModelVendor = null,
    string? ModelVendorSource = null,
    long? Generation = null,
    string? RuntimeSessionId = null);

/// <summary>What a reporting surface did with a structured result for the mirrored turn.</summary>
public enum CollabReportPublication
{
    /// <summary>The bridge has no publication path (or did not attempt one).</summary>
    NotAttempted = 0,
    /// <summary>A live, matching turn accepted the result; it will ride that turn to the other computer.</summary>
    Published = 1,
    /// <summary>No turn is running on the bridge that could carry the result.</summary>
    NoActiveTurn = 2,
    /// <summary>The matching turn already ended, so attaching the result would rewrite a finished answer.</summary>
    TurnClosed = 3,
}


/// <summary>Immutable authority captured by the runtime that wrote an independent-judge initial prompt.</summary>
public sealed record IndependentJudgeWriteAuthority(
    ICollabSessionBridge Bridge,
    long Generation,
    string? RuntimeSessionId,
    long Claim);

/// <summary>Live collaboration handle implemented by an open ACP GUI tab, terminal bridge, or remote conversation mirror.</summary>
public interface ICollabSessionBridge
{
    string ItemId { get; }
    string AgentId { get; }
    string DisplayTitle { get; }
    string WorkingDirectory { get; }
    bool IsBusy { get; }
    bool IsConnected { get; }
    string? CurrentStatusDetail { get; }

    /// <summary>
    /// For env-directory accounts: the config directory the live connection actually launched with, captured from
    /// its effective launch plan at successful start and scoped to that connection/generation. Null when unknown.
    /// Used only for an internal identity check; never copied into a task, response or other receipt.
    /// </summary>
    string? LaunchedAccountDirectory => null;

    /// <summary>The working directory the live connection's process was actually started in, captured from its plan.</summary>
    string? LaunchedWorkingDirectory => null;

    /// <summary>The subscription account id the live connection actually resolved at start. Null when unknown.</summary>
    string? LaunchedAccountId => null;

    /// <summary>The backend reference the live connection actually resolved at start. Null when unknown.</summary>
    string? LaunchedBackendRef => null;

    /// <summary>The model id currently active on this live session (composer selection or confirmed/desired model). Null when unknown.</summary>
    string? ActiveModelId => null;

    /// <summary>The reasoning effort id currently active on this live session. Null when unknown.</summary>
    string? ActiveEffortId => null;

    /// <summary>
    /// All launch facts of the live connection as one snapshot, or null when the connection is not live or its
    /// evidence belongs to an older generation. Preferred over reading the four properties separately.
    /// </summary>
    CollabLaunchEvidence? LaunchedEvidence => null;

    /// <summary>
    /// The live connection runtime generation of this exact bridge instance, read without taking any lock so it is
    /// safe inside coordinator critical sections. A reconnect on the same session instance increments it, so an
    /// authority pinned to an earlier generation can never match a retired runtime. Null when the bridge has no
    /// generation concept.
    /// </summary>
    long? CurrentSessionGeneration => null;

    /// <summary>True when this bridge tracks which turn is currently running (for example, a live ACP GUI tab).</summary>
    bool TracksActiveTurn => false;

    /// <summary>True when a bridge without active-turn tracking may safely infer delegation ownership from the head pending task.</summary>
    bool CanInferPendingOwnership => true;

    /// <summary>
    /// Attaches a structured report to the running turn so remote mirrors receive it with the turn's result. The result
    /// says whether a live, mirrorable turn accepted it; a bridge that cannot publish reports
    /// <see cref="CollabReportPublication.NotAttempted"/> so the caller does not promise a mirror that will never appear.
    /// </summary>
    CollabReportPublication ReportStructuredResult(CollabTurnRef turn, Octopus.Remote.Protocol.AcpStructuredResultMessage result) =>
        CollabReportPublication.NotAttempted;

    /// <summary>
    /// True when an end-of-turn answer can become a definite structured result. PTY bridges read screen text rather than
    /// typed tool arguments, so they report false and their unattributed results stay ambiguous.
    /// </summary>
    bool CanReportStructuredResult => true;

    /// <summary>Called when the last child task that deferred a finished turn is done, so mirrors can receive its answer.</summary>
    void NotifyDeferredTurnReady(CollabTurnRef turn) { }

    /// <summary>True while a turn is actively running on this bridge (when <see cref="TracksActiveTurn"/> is true).</summary>
    bool HasActiveTurn => false;

    /// <summary>
    /// Identity of the currently active collaboration turn when <see cref="HasActiveTurn"/> is true,
    /// or null when idle or running an ordinary user turn.
    /// </summary>
    CollabTurnRef? ActiveCollabTurn => null;

    /// <summary>True when <see cref="ActiveTurnDeliveryId"/> is evidence for the foreground turn on this bridge.</summary>
    bool TracksActiveDelivery => false;

    /// <summary>The delivery id admitted to the foreground turn, or null when none. Used to bind an omitted report.</summary>
    string? ActiveTurnDeliveryId => null;

    /// <summary>True when this bridge withdraws queued prompts by exact delivery id without falling back to broad thread/task deletion.</summary>
    bool SupportsExactDeliveryWithdrawal => false;

    /// <summary>Delivers a collaboration prompt or thread message into this session's prompt queue.</summary>
    Task<bool> DeliverCollabPromptAsync(string promptText, string? threadId = null, string? taskId = null, CancellationToken cancellationToken = default);

    /// <summary>Delivers a collaboration prompt using an explicit request carrying delivery identity, reply expectation, and freshness guard.</summary>
    Task<bool> DeliverCollabPromptAsync(CollabDeliveryRequest request, CancellationToken cancellationToken = default) =>
        request.ShouldCommit is not null && !request.ShouldCommit()
            ? Task.FromResult(false)
            : DeliverCollabPromptAsync(request.PromptText, request.ThreadId, request.TaskId, cancellationToken);

    /// <summary>Removes any still-queued (not yet dispatched) collaboration prompts matching the given thread or task.</summary>
    int CancelQueuedCollabPrompts(string? threadId = null, string? taskId = null) => 0;

    /// <summary>
    /// Removes still-queued collaboration prompts matching <paramref name="target"/>.
    /// When <see cref="CollabTurnRef.DeliveryId"/> is non-empty, bridges that do not override this method do not fall
    /// back to broad thread- or task-wide deletion.
    /// </summary>
    int CancelQueuedCollabPrompts(CollabTurnRef target) =>
        string.IsNullOrWhiteSpace(target.DeliveryId)
            ? CancelQueuedCollabPrompts(target.ThreadId, target.TaskId)
            : 0;

    /// <summary>Stops the session's running turn, as if the user pressed Stop. Used when a delegated task is cancelled.</summary>
    Task CancelActiveTurnAsync() => Task.CompletedTask;

    /// <summary>Stops the session's running turn only if it matches <paramref name="target"/> (or unconditionally when <see cref="CollabTurnRef.HasIdentity"/> is false).</summary>
    Task CancelActiveTurnAsync(CollabTurnRef target) => CancelActiveTurnAsync();

    /// <summary>Produces a concise summary of recent conversation turns for peer inspection without waking the model.</summary>
    string ReadRecentSummary(int maxTurns = 5);
}

/// <summary>Dispatches authenticated MCP tool calls from <see cref="CollabMcpServer"/> into the coordinator.</summary>
public interface ICollabToolHandler
{
    Task<JsonObject> CallToolAsync(string callerItemId, string toolName, JsonObject? arguments, CancellationToken cancellationToken);

    /// <summary>The <c>tools/list</c> schemas; null lets the server use the tools it was created with.</summary>
    JsonArray? ListTools() => null;
}

/// <summary>Read-only descriptor for one active peer session in the workspace.</summary>
public sealed record CollabPeerInfo(
    string ItemId,
    string AgentId,
    string AgentName,
    string Title,
    string Surface,
    string Status,
    string WorkingDirectory,
    string? Branch,
    string? ParentItemId,
    string? Isolation,
    string? Summary,
    string? Host = null,
    string? ModelVendor = null,
    string? ModelVendorSource = null,
    string? BackendRefKind = null,
    string? ProjectId = null,
    string? ProjectName = null);

/// <summary>Read-only descriptor for one installed agent definition that can be spawned for delegation.</summary>
public sealed record CollabAvailableAgentInfo(
    string AgentId,
    string Name,
    bool SupportsAcp,
    string DefaultSurface,
    string[] Aliases,
    string? ModelVendor = null,
    string? ModelVendorSource = null,
    string? BackendRefKind = null,
    string? DefaultModel = null);

/// <summary>Descriptor of a structured mention inserted in the composer.</summary>
public sealed record CollabMentionReference(
    string Kind,
    string TargetId,
    string DisplayLabel,
    string? AgentId = null,
    string? Branch = null);
