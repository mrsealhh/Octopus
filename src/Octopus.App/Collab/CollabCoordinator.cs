using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.Agents;
using Octopus.Agents.Accounts;
using Octopus.Agents.Signals;
using Octopus.App.Activity;
using Octopus.App.Collab.Ledger;
using Octopus.App.Collab.Sessions;
using Octopus.App.Collab.Snapshots;
using Octopus.App.Collab.Tools;
using Octopus.App.Services;
using Octopus.App.Services.Workspaces;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.FileSystem;
using Octopus.Git;
using Octopus.Remote.Protocol;
using Octopus.Storage;
using Octopus.Terminal.Avalonia;

namespace Octopus.App.Collab;

/// <summary>Category of collaboration change raised to item-scoped UI observers.</summary>
public enum CollabChangeKind
{
    Topology,
    Activity,
    Title,
}

/// <summary>
/// Central runtime orchestrating cross-agent task delegation, @-mention routing, cross-session negotiation threads,
/// ACP GUI + native Terminal PTY bridging, git worktree isolation, and child permission bubbling.
/// </summary>
public interface ICollabCoordinator
{
    event Action<string?>? Changed;

    CollabMcpServer Server { get; }
    bool IsEnabled { get; }

    /// <summary>Builds the built-in <c>octopus-collab</c> MCP server config for an ACP GUI session, or null when disabled/stopped.</summary>
    AcpMcpServerConfig? BuildAcpMcpServer(string itemId);

    /// <summary>Builds a process-scoped <c>octopus-collab</c> MCP server config and credential lease for one ACP session.</summary>
    internal (AcpMcpServerConfig Config, IDisposable? Lease)? TryBuildAcpMcpServerLease(string itemId, string? leaseId = null) =>
        BuildAcpMcpServer(itemId) is { } config ? (config, null) : null;

    void RegisterGuiSession(ICollabSessionBridge bridge);
    void UnregisterGuiSession(string itemId);

    /// <summary>
    /// Unregisters a specific GUI bridge instance without disturbing a replacement bridge for the same item,
    /// settling only the deliveries owned by that bridge when provided.
    /// </summary>
    void UnregisterGuiSession(ICollabSessionBridge bridge, IReadOnlySet<string>? ownedDeliveryIds = null) =>
        UnregisterGuiSession(bridge.ItemId);

    /// <summary>Returns null when the first prompt may proceed, otherwise the independent-judge violation.</summary>
    string? ValidateIndependentJudgeLaunch(string itemId, CollabLaunchEvidence? actualEvidence, ICollabSessionBridge? bridge = null) => null;

    /// <summary>Captures the immutable write authority for the exact validated judge runtime.</summary>
    IndependentJudgeWriteAuthority? CaptureIndependentJudgeWriteAuthority(string itemId, ICollabSessionBridge bridge) => null;

    /// <summary>
    /// Durable once-only confirmation that the initial judge prompt was written to the validated session transport.
    /// Implementations must publish positive evidence only after the persisted transition succeeds.
    /// </summary>
    void ConfirmIndependentJudgePromptWritten(string itemId, string? taskId, string? threadId, string? deliveryId, IndependentJudgeWriteAuthority? writeAuthority = null) { }

    /// <summary>Called when an ACP GUI session finishes a turn; triggers implicit reply fallback and caller wakeup if applicable.</summary>
    void NotifyTurnCompleted(string itemId, string? finalAssistantText);

    /// <summary>
    /// Called when a session finishes a turn with explicit correlation. When <paramref name="turn"/> is non-null with
    /// no identity, the turn was a manual/unrelated turn and does not consume pending collaboration expectations.
    /// </summary>
    void NotifyTurnCompleted(string itemId, string? finalAssistantText, CollabTurnRef? turn) =>
        NotifyTurnCompleted(itemId, finalAssistantText);

    /// <summary>Correlated completion that also carries the reporting surface's typed result, when it has one.</summary>
    void NotifyTurnCompleted(string itemId, string? finalAssistantText, CollabTurnRef? turn, AcpStructuredResultMessage? structuredResult) =>
        NotifyTurnCompleted(itemId, finalAssistantText, turn);

    /// <summary>Correlated completion with the surface's typed exit reason for an ordinary (unstructured) turn.</summary>
    void NotifyTurnCompleted(string itemId, string? finalAssistantText, CollabTurnRef? turn, AcpStructuredResultMessage? structuredResult, string? exitReason) =>
        NotifyTurnCompleted(itemId, finalAssistantText, turn, structuredResult);

    /// <summary>Marks a turn's pending expectation as deferred while child delegations spawned by that turn are still running.</summary>
    void NotifyTurnDeferred(string itemId, CollabTurnRef turn) { }

    /// <summary>
    /// Records typed progress from a remote turn that is not final (continue/needs_input) without settling it. #86 owns
    /// this conservative consumer state; the canonical public reply contract remains #88.
    /// </summary>
    void NotifyTurnProgress(string itemId, CollabTurnRef turn, AcpStructuredResultMessage result) { }

    /// <summary>
    /// Called when a session's turn ends without an answer: stopped by the user (<paramref name="failed"/> false) or broken
    /// by an error (true). Settles any task waiting on that session and tells its delegator. With
    /// <paramref name="cancelDelegationsSince"/>, also cancels the tasks this session delegated since that moment.
    /// </summary>
    void NotifyTurnAborted(string itemId, string reason, bool failed, DateTimeOffset? cancelDelegationsSince = null, CollabAbortKind? kind = null);

    /// <summary>Correlated variant of <see cref="NotifyTurnAborted(string, string, bool, DateTimeOffset?)"/>.</summary>
    void NotifyTurnAborted(string itemId, string reason, bool failed, CollabTurnRef? turn, DateTimeOffset? cancelDelegationsSince = null, CollabAbortKind? kind = null) =>
        NotifyTurnAborted(itemId, reason, failed, cancelDelegationsSince, kind);

    /// <summary>
    /// Correlated variant that also carries the surface's typed terminal reason (<see cref="CollabExitReasons"/>).
    /// A null reason means the surface could not classify the stop; callers stay conservative.
    /// </summary>
    void NotifyTurnAborted(string itemId, string reason, bool failed, CollabTurnRef? turn, string? exitReason, DateTimeOffset? cancelDelegationsSince = null, AcpStructuredResultMessage? structuredResult = null, bool clearStructured = false, CollabAbortKind? kind = null) =>
        NotifyTurnAborted(itemId, reason, failed, turn, cancelDelegationsSince, kind);

    /// <summary>
    /// Called when an entire session disconnects, fails to connect, or exits unexpectedly.
    /// Optional <paramref name="onlyDeliveryIds"/> / <paramref name="onlyOwnerLinkIds"/> restrict settlement to specific deliveries or terminal links.
    /// <paramref name="exitReason"/> is the surface's typed terminal reason (<see cref="CollabExitReasons"/>), when it knows one.
    /// </summary>
    void NotifySessionAborted(
        string itemId,
        string reason,
        bool failed,
        IReadOnlySet<string>? onlyDeliveryIds = null,
        IReadOnlySet<string>? onlyOwnerLinkIds = null,
        string? exitReason = null,
        bool clearStructured = false,
        CollabAbortKind? kind = null) =>
        NotifyTurnAborted(itemId, reason, failed, kind: kind);

    /// <summary>
    /// When the user manually sends a continuation prompt (e.g. "继续") in a remote/Cloud child tab whose task failed
    /// with <see cref="CollabExitReasons.ConnectFailed"/>, re-opens the task and re-attaches the remote mirror so the
    /// completed recovery turn reports back and wakes up the parent automatically.
    /// </summary>
    Task<string?> TryResumeDisconnectedRemoteTaskAsync(string itemId, CancellationToken ct = default) =>
        Task.FromResult<string?>(null);

    /// <summary>The item that may receive a batch-member approval when the member has no structural parent.</summary>
    string? FindBatchOwnerForItem(string itemId);

    /// <summary>Atomically checks freshness and marks a pending collaboration delivery accepted by <paramref name="itemId"/>.</summary>
    bool TryAcceptCollabDelivery(string itemId, CollabDeliveryRequest request) =>
        request.ShouldCommit?.Invoke() ?? true;

    /// <summary>Claims a previously accepted collaboration delivery right before dispatching its turn on <paramref name="itemId"/>.</summary>
    bool TryClaimCollabDelivery(string itemId, CollabTurnRef turn, Func<bool>? shouldDispatch = null) =>
        shouldDispatch?.Invoke() ?? true;

    /// <summary>Releases tracking for a one-way or abandoned collaboration delivery on <paramref name="itemId"/>.</summary>
    void ReleaseCollabDelivery(string itemId, string? deliveryId) { }

    /// <summary>Returns true when the initial delegated prompt for <paramref name="itemId"/> has already been cancelled or settled.</summary>
    bool IsInitialLaunchDeliveryCancelled(string itemId, CollabTurnRef turn) => false;

    /// <summary>Returns true when <paramref name="turn"/> on <paramref name="itemId"/> still has unfinished child delegations.</summary>
    bool HasUnfinishedDelegationsForTurn(string itemId, CollabTurnRef turn) => false;

    /// <summary>Returns true when a change affecting <paramref name="changedItemId"/> is relevant to <paramref name="observerItemId"/>.</summary>
    bool IsRelevantChange(string observerItemId, string? changedItemId) =>
        string.IsNullOrEmpty(changedItemId) || string.Equals(observerItemId, changedItemId, StringComparison.Ordinal);

    /// <summary>Subscribes to collaboration changes relevant to <paramref name="observerItemId"/>.</summary>
    IDisposable SubscribeItemChanges(string observerItemId, Action<string?, CollabChangeKind> handler)
    {
        Action<string?> forward = changedId =>
        {
            if (IsRelevantChange(observerItemId, changedId))
            {
                handler(changedId, CollabChangeKind.Topology);
            }
        };
        Changed += forward;
        return new ActionDisposable(() => Changed -= forward);
    }

    /// <summary>Cancels a delegated task, stops its delegate, and cascades to the tasks that delegate spawned in turn.</summary>
    Task<bool> CancelTaskAsync(string taskId, string reason, CancellationToken ct = default);

    /// <summary>Reports a live permission approval request from a spawned child agent so its parent can approve in-place.</summary>
    void ReportChildApproval(CollabBubbledApproval approval);

    /// <summary>Clears any pending bubbled approval for <paramref name="childItemId"/> (resolved or cancelled).</summary>
    void ClearChildApproval(string childItemId, string? approvalId = null);

    IReadOnlyList<CollabBubbledApproval> GetBubbledApprovalsForParent(string parentItemId);

    /// <summary>Lists peer sessions visible from <paramref name="callerItemId"/> (current project or merged group).</summary>
    IReadOnlyList<CollabPeerInfo> ListPeers(string callerItemId, string scope = "group");

    /// <summary>Lists installed agents eligible for delegation (with search aliases such as <c>agy</c> / <c>反重力</c>).</summary>
    IReadOnlyList<CollabAvailableAgentInfo> ListAvailableAgents(string? callerItemId = null);

    /// <summary>Paired computers whose agents may be mentioned (their switch is on), with their agents.</summary>
    IReadOnlyList<CollabDeviceInfo> ListDevices() => [];

    /// <summary>Lists direct child <see cref="ProjectItem"/>s spawned by <paramref name="parentItemId"/>, in any project (a delegate on another computer too).</summary>
    IReadOnlyList<ProjectItem> GetSpawnedChildren(string parentItemId);

    /// <summary>
    /// The paired host's name when <paramref name="itemId"/> lives in a project of another computer; null for a session
    /// here. Reads the projects: call it on the UI thread.
    /// </summary>
    string? HostNameOf(string itemId);

    /// <summary>Lists active collaboration threads involving <paramref name="itemId"/>.</summary>
    IReadOnlyList<CollabThreadRecord> GetThreadsForItem(string itemId);

    /// <summary>Lists active tasks delegated by or targeting <paramref name="itemId"/>.</summary>
    IReadOnlyList<CollabTaskRecord> GetTasksForItem(string itemId);

    CollabThreadRecord? FindThread(string threadId);

    /// <summary>Delivers a user-initiated direct message to another session (bypassing the current model).</summary>
    Task<CollabThreadRecord?> SendUserDirectMessageAsync(string fromItemId, string targetItemId, string text, CancellationToken ct = default);

    /// <summary>
    /// Delivers one user message to several sessions at once (bypassing the current model): one shared thread, each
    /// target told who else was addressed. One target behaves like <see cref="SendUserDirectMessageAsync"/>.
    /// </summary>
    Task<CollabThreadRecord?> SendUserBroadcastAsync(string fromItemId, IReadOnlyList<string> targetItemIds, string text, CancellationToken ct = default);

    /// <summary>User interjection inside a negotiation thread: records the message and broadcasts to participants.</summary>
    Task<bool> InterjectInThreadAsync(string threadId, string text, bool extendBudget = false, CancellationToken ct = default);

    /// <summary>Formats structured mention metadata appended to a user prompt when sessions/agents are @-mentioned.</summary>
    string FormatMentionContextBlock(string callerItemId, IReadOnlyList<CollabMentionReference> mentions);

    /// <summary>Resolves well-known aliases (e.g. <c>反重力</c> -> <c>agy</c>, <c>cc</c> -> <c>claude</c>).</summary>
    string? ResolveAgentAlias(string input);

    /// <summary>Returns well-known mention aliases for <paramref name="agentId"/> (e.g. <c>agy</c> -> <c>反重力</c>, <c>antigravity</c>).</summary>
    IReadOnlyList<string> GetAgentAliases(string agentId) => [];

    /// <summary>
    /// Dispatches a human-initiated fan-out across 2–4 isolated local worktree candidates backed by a human-owned batch.
    /// Does not alter agent-to-agent MCP ownership rules.
    /// </summary>
    Task<HumanFanOutResult> DispatchHumanFanOutAsync(Project project, HumanFanOutRequest request, CancellationToken ct = default) =>
        Task.FromResult(new HumanFanOutResult(
            Succeeded: false,
            BatchId: null,
            OwnerKey: CollabFanOut.HumanOwnerKey(project.Id),
            SnapshotId: null,
            SnapshotHead: null,
            SnapshotFingerprint: null,
            Candidates: [],
            Error: "Human fan-out dispatch is not supported by this coordinator."));

    /// <summary>Returns a lock-safe diagnostic snapshot of batches, tasks, approvals, pending expectations, and wakeups for a project.</summary>
    CollabProjectDiagnosticsSnapshot GetProjectDiagnosticsSnapshot(string projectId) =>
        new(projectId, DateTimeOffset.UtcNow, [], [], [], 0, 0);

    /// <summary>Resumes a paused or sealed-manual batch on behalf of the local human user from diagnostics UI.</summary>
    Task<bool> ResumeBatchAsHumanAsync(string batchId, string? note = null, CancellationToken ct = default) =>
        Task.FromResult(false);

    /// <summary>Cancels all unfinished tasks in a batch and marks the batch cancelled on behalf of the local human user.</summary>
    Task<bool> CancelBatchAsHumanAsync(string batchId, string reason, CancellationToken ct = default) =>
        Task.FromResult(false);

    private sealed class ActionDisposable(Action dispose) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) dispose();
        }
    }
}

public sealed partial class CollabCoordinator : ICollabCoordinator, ICollabToolHandler, ICollabOperations, IDisposable
{
    private static readonly Dictionary<string, string[]> ExtraAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["claude"] = ["claude", "cc", "claude-code", "claudecode", "克劳德"],
        ["codex"] = ["codex", "codex-cli", "openai"],
        ["agy"] = ["agy", "antigravity", "antigravity-cli", "反重力", "反重力cli"],
        ["gemini"] = ["gemini", "gemini-cli"],
        ["cursor"] = ["cursor", "cursor-agent"],
        ["opencode"] = ["opencode"],
        ["copilot"] = ["copilot", "github-copilot"],
        ["qwen"] = ["qwen", "qwen-code", "通义"],
        ["kimi"] = ["kimi", "kimi-code"],
        ["minimax"] = ["minimax", "mcode", "minimax-code"],
        ["doubao"] = ["doubao", "doubao-cli", "豆包", "豆包cli"],
    };

    internal enum ReplyDeliveryOutcome
    {
        Delivered,
        DeliveredViaAwait,
        /// <summary>Recorded here; the origin follows this turn through its mirror and there is no local recipient to wake.</summary>
        AwaitingMirror,
        Failed,
        /// <summary>A dispatch marker was saved, but the delivery outcome could not be durably confirmed.</summary>
        Ambiguous,
        Skipped,
        /// <summary>A batch owns this wake; the report is recorded and no per-report prompt was sent.</summary>
        BatchedPendingSeal,
        /// <summary>The batch settled, and its one aggregate is queued for a busy terminal owner until it is idle.</summary>
        QueuedForIdle,
    }

    private sealed record SourceSnapshotAuthority(
        string OwnerItemId,
        object? Bridge,
        object? TerminalSession,
        long TerminalGeneration,
        string? TerminalLinkId,
        string SourceDirectory,
        string SourceGitDirectory,
        string SourceCommonDirectory);

    private sealed record OwnedWorkspaceIdentity(
        string WorkspaceId,
        string Path,
        string Branch,
        string InitialHead,
        string GitDirectory,
        string CommonDirectory);

    private sealed class KeyedAsyncGate
    {
        private readonly object _sync = new();
        private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

        public async Task<IDisposable> AcquireAsync(string key, CancellationToken ct)
        {
            Entry entry;
            lock (_sync)
            {
                if (!_entries.TryGetValue(key, out var found))
                {
                    entry = new Entry();
                    _entries[key] = entry;
                }
                else
                {
                    entry = found;
                }
                entry.References++;
            }

            try
            {
                await entry.Semaphore.WaitAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                ReleaseReference(key, entry);
                throw;
            }

            return new Lease(() =>
            {
                entry.Semaphore.Release();
                ReleaseReference(key, entry);
            });
        }

        private void ReleaseReference(string key, Entry entry)
        {
            lock (_sync)
            {
                if (--entry.References == 0 && _entries.TryGetValue(key, out var current) && ReferenceEquals(current, entry))
                {
                    _entries.Remove(key);
                }
            }
        }

        private sealed class Entry
        {
            public readonly SemaphoreSlim Semaphore = new(1, 1);
            public int References;
        }

        private sealed class Lease(Action dispose) : IDisposable
        {
            private int _disposed;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0) dispose();
            }
        }
    }

    private readonly IProjectService _projects;
    // Thread-safe reads of the projects; _projects itself is only used to change them (on the UI thread) and for events.
    private readonly CollabProjectIndex _index;
    private readonly IAgentCatalog _catalog;
    private readonly IAgentScanner _scanner;
    private readonly ISettingsStore _settings;
    private readonly CollabMcpServer _server;
    private readonly CollabCliMcpInjector? _cliInjector;
    private readonly IItemActivityService? _activity;
    private readonly TerminalSessionRegistry? _terminalSessions;
    private readonly Func<ITabContentRegistry?>? _tabRegistryFactory;
    private readonly Func<IWorkspaceManager?>? _workspaceManagerFactory;
    private readonly Func<IWorkspaceCleanupService?>? _workspaceCleanupFactory;
    private readonly ICollabSourceSnapshotService? _sourceSnapshots;
    private readonly object _snapshotAuthorityGate = new();
    private readonly Dictionary<string, SourceSnapshotAuthority> _snapshotAuthorities = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IndependentJudgeExpectation> _independentJudgeExpectations = new(StringComparer.Ordinal);
    private readonly IGitService? _git;
    private readonly Octopus.Agents.Providers.IModelProviderService? _modelProviders;

    // Every session the bus talks to (GUI tabs, terminals, conversations on other computers), reached through providers.
    private readonly CollabSessions _sessions = new();
    private readonly RemoteSessionProvider _remoteProvider;
    private readonly TerminalSessionProvider _terminalProvider;
    // Tasks, threads, open cards, owed answers, blocked await_events and read marks; persisted (collab/state.json).
    private readonly CollabLedger _ledger;
    // Per-bridge delivery ownership & lifetime tracker (leaf lock; never holds _ledger.Gate).
    private readonly CollabDeliveryTracker _deliveryTracker = new();
    private readonly KeyedAsyncGate _batchOperationGates = new();
    private readonly KeyedAsyncGate _worktreeCreationGates = new();
    private readonly ISessionTelemetryService? _telemetry;
    // The MCP tools agents see; each maps its JSON arguments to one of the ICollabOperations below.
    private readonly CollabToolRegistry _tools;
    // Rules product decisions may change (wake-ups, cascades, budgets, limits); defaults follow the user's settings.
    private readonly ICollabPolicy _policy;
    private readonly Func<ICollabRemoteHosts?>? _remoteHostsFactory;
    private readonly Octopus.Core.Usage.IUsageBudgetGuard? _budgetGuard;
    private readonly IAgentAccountService? _accounts;
    private readonly Octopus.Agents.Providers.IAgentBackendResolver? _backends;
    private readonly Octopus.Sandbox.ISandboxManager? _sandboxes;
    private readonly Octopus.Acp.Process.AcpLaunchResolver? _acpLaunchResolver;
    private readonly Octopus.Platform.ITerminalEnvironment? _terminalEnvironment;
    // Item-scoped observers for targeted UI ribbon invalidation (PERF-01).
    private readonly object _observerGate = new();
    private readonly Dictionary<string, List<Action<string?, CollabChangeKind>>> _itemObservers = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _lifecycleCts = new();
    // Captured before any Dispose can run, so scheduling work after shutdown never reads a disposed source.
    private readonly CancellationToken _lifecycleToken;
    private readonly object _restartRecoveryGate = new();
    private readonly HashSet<string> _restartRecoveryDeferred = new(StringComparer.Ordinal);
    private readonly HashSet<string> _resumingRemoteTasks = new(StringComparer.Ordinal);
    private ICollabRemoteHosts? _subscribedRemoteHosts;
    private const int MaxStructuredReferences = 64;
    private const int MaxStructuredReferenceChars = 512;
    private volatile bool _disposed;

    public CollabCoordinator(
        IProjectService projects,
        IAgentCatalog catalog,
        IAgentScanner scanner,
        ISettingsStore settings,
        CollabMcpServer server,
        CollabCliMcpInjector? cliInjector = null,
        IItemActivityService? activity = null,
        ISignalHub? signals = null,
        TerminalSessionRegistry? terminalSessions = null,
        Func<ITabContentRegistry?>? tabRegistryFactory = null,
        Func<IWorkspaceManager?>? workspaceManagerFactory = null,
        CollabStateStore? store = null,
        Func<ICollabRemoteHosts?>? remoteHostsFactory = null,
        IEnumerable<ICollabTool>? tools = null,
        ICollabPolicy? policy = null,
        Octopus.Core.Usage.IUsageBudgetGuard? budgetGuard = null,
        IAgentAccountService? accounts = null,
        Octopus.Agents.Providers.IAgentBackendResolver? backends = null,
        Octopus.Sandbox.ISandboxManager? sandboxes = null,
        Octopus.Acp.Process.AcpLaunchResolver? acpLaunchResolver = null,
        Octopus.Platform.ITerminalEnvironment? terminalEnvironment = null,
        Func<IWorkspaceCleanupService?>? workspaceCleanupFactory = null,
        ICollabSourceSnapshotService? sourceSnapshots = null,
        Octopus.Agents.Providers.IModelProviderService? modelProviders = null,
        IGitService? git = null,
        ISessionTelemetryService? telemetry = null,
        Func<Octopus.App.Bots.IBotService?>? botsFactory = null)
    {
        _projects = projects;
        // Subscribed before this coordinator's own handler, so that handler already sees the new snapshot.
        _index = new CollabProjectIndex(projects);
        _catalog = catalog;
        _scanner = scanner;
        _settings = settings;
        _server = server;
        _cliInjector = cliInjector;
        _activity = activity;
        _terminalSessions = terminalSessions;
        _tabRegistryFactory = tabRegistryFactory;
        _workspaceManagerFactory = workspaceManagerFactory;
        _remoteHostsFactory = remoteHostsFactory;
        _budgetGuard = budgetGuard;
        _accounts = accounts;
        _backends = backends;
        _sandboxes = sandboxes;
        _acpLaunchResolver = acpLaunchResolver;
        _terminalEnvironment = terminalEnvironment;
        _workspaceCleanupFactory = workspaceCleanupFactory;
        _sourceSnapshots = sourceSnapshots;
        _modelProviders = modelProviders;
        _git = git;
        _telemetry = telemetry;
        _botsFactory = botsFactory;
        _lifecycleToken = _lifecycleCts.Token;
        _tools = new CollabToolRegistry(tools ?? CollabToolRegistry.BuiltIn);
        _policy = policy ?? new DefaultCollabPolicy(settings);
        _ledger = new CollabLedger(store);
        // Subscribe before Restore: restart cancellation settles restored tasks while the ledger is being loaded.
        _ledger.TaskSettled += OnTaskSettled;
        _ledger.PersistenceRecovered += OnLedgerPersistenceRecovered;

        // Providers must exist before Restore so a deferred restart-recovery delivery can reach a GUI session that
        // reconnects after the ledger is loaded.
        // First match wins: another computer's project or branch workspace, then a GUI tab here, then a terminal here.
        _remoteProvider = new RemoteSessionProvider(_sessions, () => RemoteHosts, this, id => RaiseChanged(id), () => _remoteHostsFactory?.Invoke());
        _sessions.AddProvider(_remoteProvider);
        _sessions.AddProvider(new LocalGuiSessionProvider(_sessions, tabRegistryFactory));
        _terminalProvider = new TerminalSessionProvider(
            _sessions,
            _index,
            terminalSessions,
            tabRegistryFactory,
            settings,
            catalog,
            signals,
            activity,
            NotifyTurnCompleted,
            (itemId, reason, failed, onlyDeliveryIds, onlyOwnerLinkIds) =>
                NotifySessionAborted(itemId, reason, failed, onlyDeliveryIds, onlyOwnerLinkIds,
                    exitReason: CollabExitReasons.ProcessExited, kind: CollabAbortKind.ProcessExit),
            NotifyTerminalSessionClosed,
            NotifyTerminalSessionRetired,
            NotifyTerminalLinkStopped,
            NotifyTerminalDeliveryAccepted,
            ReleaseCollabDelivery);
        _sessions.AddProvider(_terminalProvider);

        _ledger.Restore();
        var hasRestoredRemoteTasks = RestoreRemoteTaskExpectations();
        var restoredHeldJudgeTaskIds = CollectRestoredHeldJudgeReportTasks();

        _server.AttachHandler(this);
        _projects.Changed += OnProjectsChanged;
        _activity?.Changed += OnActivityChanged;
        _budgetGuard?.Tripped += OnBudgetTripped;
        if (hasRestoredRemoteTasks)
        {
            ScheduleRemoteTaskRecovery(filterHostId: null);
        }
        if (restoredHeldJudgeTaskIds.Count > 0)
        {
            ScheduleHeldJudgeReportRecovery(restoredHeldJudgeTaskIds);
        }
    }

    private IGitService? GitForOwnershipChecks() =>
        _git ?? (_workspaceManagerFactory?.Invoke() as WorkspaceManager)?.GitForOwnershipChecks;

    private void OnBudgetTripped(object? sender, Octopus.Core.Usage.UsageBudgetStatus status)
    {
        if (status.Action is not (Octopus.Core.Usage.UsageBudgetActions.PauseAllAgents or Octopus.Core.Usage.UsageBudgetActions.PauseBackgroundOnly))
            return;

        List<string> activeTaskIds;
        lock (_ledger.Gate)
        {
            activeTaskIds = _ledger.Tasks.Values
                .Where(t => !t.IsFinished)
                .Select(t => t.TaskId)
                .ToList();
        }
        foreach (var taskId in activeTaskIds)
        {
            _ = CancelTaskAsync(taskId, $"Usage budget limit reached: {status.SummaryReason}", CancellationToken.None);
        }
    }

    public event Action<string?>? Changed;

    public CollabMcpServer Server => _server;

    /// <summary>Number of await_events calls currently blocked (diagnostics and tests).</summary>
    internal int PendingAwaitCount
    {
        get
        {
            lock (_ledger.Gate) return _ledger.Waiters.Count;
        }
    }

    /// <summary>Number of tracked active deliveries in <see cref="CollabDeliveryTracker"/> (diagnostics and tests).</summary>
    internal int TrackedDeliveryCount => _deliveryTracker.TrackedDeliveryCount;

    /// <summary>Number of queued wakeups still waiting for their recipient to finish a turn (diagnostics and tests).</summary>
    internal int ActiveWakeupCount
    {
        get
        {
            lock (_ledger.Gate)
            {
                var count = 0;
                foreach (var list in _ledger.ActiveWakeups.Values) count += list.Count;
                return count;
            }
        }
    }

    public bool IsEnabled => _settings.Current.Agents.Collab.Enabled && _server.IsRunning;

    /// <summary>The most recent end-of-delegation worktree audit, for diagnostics and tests.</summary>
    internal Task? LastWorktreeAudit { get; private set; }

    /// <summary>
    /// Runs the worktree lifecycle audit after a delegated task settles. Dirty, ahead, untracked or uncertain work is
    /// retained by the cleanup service; clean work follows the user's existing cleanup settings. Never merges or removes.
    /// </summary>
    private void OnTaskSettled(CollabTaskRecord task)
    {
        if (string.IsNullOrWhiteSpace(task.WorktreePath)) return;
        if (_workspaceCleanupFactory?.Invoke() is not { } cleanup) return;
        var project = _index.FindProjectOf(task.TargetItemId) ?? _index.FindProjectOf(task.CallerItemId);
        if (project is null) return;

        var path = task.WorktreePath;
        var branch = task.WorktreeBranch;
        LastWorktreeAudit = Task.Run(async () =>
        {
            try
            {
                await cleanup.AuditDelegatedWorktreeAsync(project, path, branch, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // The audit is advisory; a git or UI failure must never fail the settled delegation.
            }
        });
    }

    public AcpMcpServerConfig? BuildAcpMcpServer(string itemId)
    {
        if (!IsEnabled) return null;
        return _server.BuildAcpServerConfig(itemId, ItemLaunchService.ResolveForwarderPath());
    }

    (AcpMcpServerConfig Config, IDisposable? Lease)? ICollabCoordinator.TryBuildAcpMcpServerLease(string itemId, string? leaseId) =>
        TryBuildAcpMcpServerLease(itemId, leaseId);


    private void RetireSourceSnapshotsForOwner(
        string itemId,
        object? bridge = null,
        object? terminalSession = null,
        IReadOnlySet<string>? terminalLinkIds = null)
    {
        string[] ids;
        lock (_snapshotAuthorityGate)
        {
            ids = _snapshotAuthorities
                .Where(pair => pair.Value.OwnerItemId == itemId
                    && ((bridge is not null && ReferenceEquals(pair.Value.Bridge, bridge))
                        || (terminalSession is not null && ReferenceEquals(pair.Value.TerminalSession, terminalSession))
                        || (terminalLinkIds is not null
                            && pair.Value.TerminalLinkId is not null
                            && terminalLinkIds.Contains(pair.Value.TerminalLinkId))))
                .Select(pair => pair.Key)
                .ToArray();
            foreach (var id in ids) _snapshotAuthorities.Remove(id);
        }
        foreach (var id in ids) _sourceSnapshots?.Retire(id);
    }

    private void RetireExactSourceSnapshot(string snapshotId)
    {
        lock (_snapshotAuthorityGate)
        {
            _snapshotAuthorities.Remove(snapshotId);
        }
        _sourceSnapshots?.Retire(snapshotId);
    }

    internal (AcpMcpServerConfig Config, IDisposable Lease)? TryBuildAcpMcpServerLease(string itemId, string? leaseId = null)
    {
        if (!IsEnabled) return null;
        return _server.TryBuildAcpServerConfigLease(itemId, ItemLaunchService.ResolveForwarderPath(), leaseId);
    }

    public void RegisterGuiSession(ICollabSessionBridge bridge)
    {
        _deliveryTracker.MarkRegistered(bridge);
        lock (_snapshotAuthorityGate)
        {
            _sessions.Register(bridge);
        }
        RaiseChanged(bridge.ItemId);
        ScheduleRestartRecoveryWake(bridge);
    }

    /// <summary>
    /// A reconnected GUI session may be the owner of work interrupted by the previous run. Recovery runs off the UI
    /// thread so registration never blocks on delivery; the captured lifecycle token and <see cref="_disposed"/> guard
    /// shutdown. The exact bridge is carried through so a tab that closes again is never resurrected.
    /// </summary>
    private void ScheduleRestartRecoveryWake(ICollabSessionBridge bridge)
    {
        var ct = _lifecycleToken;
        if (_disposed || ct.IsCancellationRequested) return;
        if (!_settings.Current.Agents.Collab.Enabled) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await DispatchRestartRecoveryWakesAsync(bridge, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // Recovery is best effort: a failed wake must never break the reconnected session.
            }
        }, CancellationToken.None);
    }

    /// <summary>
    /// A replay that just restored one member of a sealed batch may be the last thing its owner was waiting for: the
    /// recovery pass that ran at reconnect skipped the batch because that report was unconfirmed. A multi-member batch
    /// whose other members still depend on restart recovery gets a fresh pass, so the connected owner receives the
    /// single aggregate wake. A single-member batch keeps the documented manual <c>batch_seal</c> recovery path.
    /// </summary>
    private void ScheduleRecoveryForReplayedBatchMember(CollabBatchRecord batch, string replayedTaskId)
    {
        if (_disposed || _lifecycleToken.IsCancellationRequested) return;
        string callerItemId;
        lock (_ledger.Gate)
        {
            if (batch.State != CollabBatchState.Sealed || batch.Paused || batch.Triggered) return;
            if (!_ledger.EvaluateBatch(batch).ShouldTrigger) return;
            if (batch.Members.Any(m => _ledger.HasUnconfirmedReportForTask(m.TaskId))) return;
            var otherMemberStillInterrupted = batch.Members.Any(m =>
                !string.Equals(m.TaskId, replayedTaskId, StringComparison.Ordinal)
                && _ledger.Tasks.TryGetValue(m.TaskId, out var task)
                && _ledger.WasInterruptedByRestart(task));
            if (!otherMemberStillInterrupted) return;
            callerItemId = batch.CallerItemId;
        }
        if (_sessions.Find(callerItemId) is { } owner) ScheduleRestartRecoveryWake(owner);
    }

    private async Task DispatchRestartRecoveryWakesAsync(ICollabSessionBridge bridge, CancellationToken ct)
    {
        if (_disposed || ct.IsCancellationRequested) return;
        if (!_settings.Current.Agents.Collab.Enabled) return;
        if (!IsCurrentBridge(bridge)) return;

        ClearRestartRecoveryDeferred(bridge.ItemId);
        // Isolation: one failed batch or task must never stop the remaining recovery work. A failed save is deferred
        // and handed off by NoteRecoverySaveFailure, which owns the deferred set and the replacement wake.
        try
        {
            await SettleRestartInterruptedBatchesAsync(bridge, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
        }

        if (_disposed || ct.IsCancellationRequested) return;
        try
        {
            await WakeRestartInterruptedTasksAsync(bridge, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
        }
    }

    private bool IsCurrentBridge(ICollabSessionBridge bridge) =>
        ReferenceEquals(_sessions.Find(bridge.ItemId), bridge);

    private void MarkRestartRecoveryDeferred(string itemId)
    {
        lock (_restartRecoveryGate) _restartRecoveryDeferred.Add(itemId);
    }

    private void ClearRestartRecoveryDeferred(string itemId)
    {
        lock (_restartRecoveryGate) _restartRecoveryDeferred.Remove(itemId);
    }

    internal IReadOnlyCollection<string> SnapshotDeferredRestartRecoveryItems()
    {
        lock (_restartRecoveryGate) return [.. _restartRecoveryDeferred];
    }

    /// <summary>
    /// Registers deferred recovery the moment a save fails. A concurrent successful save may already have raised
    /// <see cref="CollabLedger.PersistenceRecovered"/> before this item was in the deferred set, so a success version
    /// that advanced since the attempt re-drives the work now instead of waiting for another save. The live owner is
    /// whatever bridge currently owns the item: a replacement registered while this attempt was in flight must be
    /// woken, because its own recovery pass already skipped the claim this attempt had staged.
    /// </summary>
    private void NoteRecoverySaveFailure(ICollabSessionBridge bridge, long persistVersionBefore)
    {
        var current = _sessions.Find(bridge.ItemId);
        // A closed tab is not deferred: its next registration schedules a fresh recovery pass instead of leaving a
        // stale owner in the set that no recovery sweep can ever deliver.
        if (current is null) return;
        MarkRestartRecoveryDeferred(bridge.ItemId);
        if (_ledger.PersistSuccessVersion <= persistVersionBefore && ReferenceEquals(current, bridge)) return;
        ClearRestartRecoveryDeferred(bridge.ItemId);
        ScheduleRestartRecoveryWake(current);
    }

    private void HandOffRestartRecovery(ICollabSessionBridge bridge)
    {
        if (_disposed || _lifecycleToken.IsCancellationRequested) return;
        if (_sessions.Find(bridge.ItemId) is { } replacement && !ReferenceEquals(replacement, bridge))
        {
            ScheduleRestartRecoveryWake(replacement);
        }
    }

    private void OnLedgerPersistenceRecovered()
    {
        if (_disposed) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await ResumeDeferredRestartRecoveryAsync(_lifecycleToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
            }
        }, CancellationToken.None);
    }

    private async Task ResumeDeferredRestartRecoveryAsync(CancellationToken ct)
    {
        string[] itemIds;
        lock (_restartRecoveryGate)
        {
            if (_restartRecoveryDeferred.Count == 0) return;
            itemIds = [.. _restartRecoveryDeferred];
        }
        foreach (var itemId in itemIds)
        {
            if (_disposed || ct.IsCancellationRequested) return;
            if (_sessions.Find(itemId) is not { } bridge)
            {
                ClearRestartRecoveryDeferred(itemId);
                continue;
            }
            await DispatchRestartRecoveryWakesAsync(bridge, ct).ConfigureAwait(false);
        }
    }

    private async Task SettleRestartInterruptedBatchesAsync(ICollabSessionBridge bridge, CancellationToken ct)
    {
        List<CollabBatchRecord> ready = [];
        lock (_ledger.Gate)
        {
            foreach (var batch in _ledger.Batches.Values)
            {
                if (!string.Equals(batch.CallerItemId, bridge.ItemId, StringComparison.Ordinal)) continue;
                if (batch.State != CollabBatchState.Sealed || batch.Paused || batch.Triggered) continue;
                if (batch.Members.Any(m => _ledger.HasUnconfirmedReportForTask(m.TaskId))) continue;
                if (!_ledger.EvaluateBatch(batch).ShouldTrigger) continue;
                ready.Add(batch);
            }
        }

        foreach (var batch in ready)
        {
            if (_disposed || ct.IsCancellationRequested) return;
            if (!IsCurrentBridge(bridge))
            {
                HandOffRestartRecovery(bridge);
                return;
            }
            var persistVersionBefore = _ledger.PersistSuccessVersion;
            try
            {
                var settlement = await TrySettleBatchForExistingOwnerAsync(
                    batch,
                    durableReportEventId: null,
                    ct,
                    bridge).ConfigureAwait(false);
                if (settlement.SaveFailed)
                {
                    NoteRecoverySaveFailure(bridge, persistVersionBefore);
                }
                else if (!settlement.Triggered && !IsCurrentBridge(bridge))
                {
                    HandOffRestartRecovery(bridge);
                    return;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // The batch attempt already recorded an uncertain wake; one failure must not stop the other batches.
                if (!IsCurrentBridge(bridge))
                {
                    HandOffRestartRecovery(bridge);
                    return;
                }
            }
        }
    }

    /// <summary>
    /// Standalone tasks interrupted by the restart get one deferred interruption wake when their owner reconnects.
    /// Each event is claimed, persisted, delivered and finalized on its own, so a crash or rejection never leaves a
    /// later, never-attempted event looking ambiguous.
    /// </summary>
    private async Task WakeRestartInterruptedTasksAsync(ICollabSessionBridge bridge, CancellationToken ct)
    {
        if (!_policy.WakeCallerOnReply) return;

        List<(string EventId, string TaskId, string TargetItemId, string TaskTitle, string? ThreadId, string? ThreadTitle, int ThreadHops, int ThreadMaxHops, string? ResultSummary, long UpdatedSeq)> candidates = [];
        lock (_ledger.Gate)
        {
            var seen = _ledger.Seen.GetValueOrDefault(bridge.ItemId);
            foreach (var e in _ledger.Inbox)
            {
                if (!string.Equals(e.OwnerItemId, bridge.ItemId, StringComparison.Ordinal)) continue;
                if (!string.Equals(e.Kind, "task_interrupted", StringComparison.Ordinal)) continue;
                if (!string.Equals(e.State, "recorded", StringComparison.Ordinal)) continue;
                if (string.IsNullOrWhiteSpace(e.TaskId)) continue;
                if (_ledger.FindBatchForTask(e.TaskId) is not null) continue;
                if (!_ledger.Tasks.TryGetValue(e.TaskId, out var task)) continue;
                var thread = !string.IsNullOrWhiteSpace(task.ThreadId)
                    && _ledger.Threads.TryGetValue(task.ThreadId, out var found)
                        ? found
                        : null;
                if (IsAlreadySeen(seen, task, thread)) continue;
                if (_ledger.HasUnconfirmedReportForTask(task.TaskId)) continue;
                var threadId = thread?.ThreadId is { Length: > 0 } known
                    ? known
                    : string.IsNullOrWhiteSpace(task.ThreadId) ? null : task.ThreadId;
                candidates.Add((
                    e.EventId,
                    task.TaskId,
                    task.TargetItemId,
                    task.Title,
                    threadId,
                    thread?.Title,
                    thread?.Hops ?? 0,
                    thread?.MaxHops ?? CollabSettings.DefaultMaxNegotiationHops,
                    task.ResultSummary,
                    task.UpdatedSeq));
            }
        }

        foreach (var candidate in candidates)
        {
            if (_disposed || ct.IsCancellationRequested) return;
            if (!IsCurrentBridge(bridge))
            {
                HandOffRestartRecovery(bridge);
                return;
            }
            var persistVersionBefore = _ledger.PersistSuccessVersion;
            switch (ClaimRestartWakeEvent(candidate.EventId))
            {
                case RestartWakeClaim.NotEligible:
                    continue;
                case RestartWakeClaim.StorageFailed:
                    NoteRecoverySaveFailure(bridge, persistVersionBefore);
                    continue;
            }

            var threadId = candidate.ThreadId;
            var fromLabel = _index.FindItem(candidate.TargetItemId)?.DisplayTitle ?? candidate.TargetItemId;
            var body = candidate.ResultSummary ?? RestartInterruptionText;
            var envelope = threadId is not null
                ? CollabEnvelope.Reply(
                    threadId,
                    candidate.ThreadTitle ?? candidate.TaskTitle,
                    fromLabel,
                    candidate.ThreadHops,
                    candidate.ThreadMaxHops,
                    "blocked",
                    body)
                : $"[Octopus Collab Reply · From @{fromLabel} · Task #{candidate.TaskId} · Status: blocked]\n{body}";
            var wakeup = new QueuedWakeup(
                _ledger.NextId("wkp"),
                threadId ?? candidate.TaskId,
                candidate.UpdatedSeq,
                [(candidate.TaskId, candidate.UpdatedSeq)]);
            var attempted = false;
            var uncertain = false;
            string finalState;
            try
            {
                var delivered = await DeliverEnvelopeCoreAsync(
                    bridge.ItemId,
                    envelope,
                    threadId,
                    taskId: null,
                    expectReply: false,
                    callerItemId: candidate.TargetItemId,
                    wakeup: wakeup,
                    reopenCompletedTask: false,
                    ct: ct,
                    requiredExistingBridge: bridge,
                    onDeliveryAttempt: () => attempted = true,
                    onUncertainDelivery: () => uncertain = true).ConfigureAwait(false);
                if (uncertain)
                {
                    // The owner closed after the prompt was handed to the bridge. Acceptance is uncertain, so the
                    // receipt must stay ambiguous; releasing it would let the next registration resend the wake.
                    SetDurableEventState(candidate.EventId, "ambiguous");
                    if (!IsCurrentBridge(bridge))
                    {
                        HandOffRestartRecovery(bridge);
                        return;
                    }
                    continue;
                }
                if (!delivered && !attempted)
                {
                    ReleaseRestartWakeClaim(candidate.EventId);
                    if (!IsCurrentBridge(bridge))
                    {
                        HandOffRestartRecovery(bridge);
                        return;
                    }
                    continue;
                }
                if (!delivered && !IsCurrentBridge(bridge))
                {
                    // The replaced bridge rejected the prompt before acceptance; leave it for the replacement.
                    ReleaseRestartWakeClaim(candidate.EventId);
                    HandOffRestartRecovery(bridge);
                    return;
                }
                finalState = delivered ? "delivered" : "failed";
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                if (!attempted)
                {
                    ReleaseRestartWakeClaim(candidate.EventId);
                    return;
                }
                SetDurableEventState(candidate.EventId, "ambiguous");
                return;
            }
            catch (Exception)
            {
                if (!attempted)
                {
                    ReleaseRestartWakeClaim(candidate.EventId);
                    if (!IsCurrentBridge(bridge))
                    {
                        HandOffRestartRecovery(bridge);
                        return;
                    }
                    continue;
                }
                // Any post-attempt exception, including a bridge-local cancellation, leaves acceptance uncertain.
                SetDurableEventState(candidate.EventId, "ambiguous");
                if (!IsCurrentBridge(bridge))
                {
                    HandOffRestartRecovery(bridge);
                    return;
                }
                continue;
            }
            SetDurableEventState(candidate.EventId, finalState);
        }
        return;
    }

    private enum RestartWakeClaim
    {
        NotEligible,
        StorageFailed,
        Claimed,
    }

    /// <summary>
    /// Moves one recorded event to dispatching in a single atomic persistence transition. A save failure rolls the
    /// marker back inside the persistence gate, so no concurrent flush ever observes an uncommitted dispatch.
    /// </summary>
    private RestartWakeClaim ClaimRestartWakeEvent(string eventId)
    {
        var committed = _ledger.TryCommitEventTransition(
            () =>
            {
                var found = _ledger.FindEvent(eventId);
                return found is { State: "recorded" } && _ledger.TrySetEventState(eventId, "dispatching") ? found : null;
            },
            id => _ledger.TrySetEventState(id, "recorded"),
            onCommittedLocked: null,
            out var staged);
        if (!staged) return RestartWakeClaim.NotEligible;
        return committed ? RestartWakeClaim.Claimed : RestartWakeClaim.StorageFailed;
    }

    private void ReleaseRestartWakeClaim(string eventId)
    {
        _ledger.TryCommitEventTransition(
            () =>
            {
                var found = _ledger.FindEvent(eventId);
                return found is { State: "dispatching" } && _ledger.TrySetEventState(eventId, "recorded") ? found : null;
            },
            rollbackLocked: _ => { },
            onCommittedLocked: null,
            out _);
    }

    /// <summary>
    /// A restart-interrupted task is already seen only when the stored task sequence covers the post-restart revision,
    /// or when restore itself advanced the thread to that revision. An unchanged non-active thread (for example a
    /// paused-budget one) keeps its pre-restart sequence and must never suppress the fresh interruption wake.
    /// </summary>
    private static bool IsAlreadySeen(
        Dictionary<string, long>? seen,
        CollabTaskRecord task,
        CollabThreadRecord? thread)
    {
        if (seen is null) return false;
        if (seen.TryGetValue(task.TaskId, out var taskSeq) && taskSeq >= task.UpdatedSeq) return true;
        return thread is not null
            && thread.Status == CollabThreadStatus.Interrupted
            && thread.UpdatedSeq >= task.UpdatedSeq
            && seen.TryGetValue(thread.ThreadId, out var threadSeq)
            && threadSeq >= thread.UpdatedSeq;
    }

    private const string RestartInterruptionText =
        "Octopus restarted before this task finished; the delegate's turn was not resumed. Delegate it again if it is still needed.";

    public void UnregisterGuiSession(string itemId)
    {
        IndependentJudgeExpectation? unfulfilledJudge = null;
        ICollabSessionBridge? current;
        bool removed;
        lock (_snapshotAuthorityGate)
        {
            current = _sessions.Find(itemId);
            removed = _sessions.Unregister(itemId);
            if (removed) _independentJudgeExpectations.Remove(itemId, out unfulfilledJudge);
        }
        if (!removed) return;
        RetireSourceSnapshotsForOwner(itemId, bridge: current);
        var trackedDeliveries = _deliveryTracker.UnregisterExistingBridge(current);
        ClearChildApproval(itemId);
        // The session is gone, so whatever it was asked to answer will never be answered. No wake-up: this also runs
        // while the app shuts down, and the delegator learns the outcome from await_events or the persisted ledger.
        if (unfulfilledJudge is not null)
        {
            FailIndependentJudgeExpectationDirectly(itemId, unfulfilledJudge, "The delegate session was closed before required independent-judge evidence existed.");
        }
        AbortTasksForTarget(
            itemId,
            "The delegate session was closed before it answered.",
            failed: false,
            allOpenTasks: false,
            wakeCaller: false,
            onlyDeliveryIds: trackedDeliveries.Count > 0 ? trackedDeliveries : null);
        ClearRestartRecoveryDeferred(itemId);
        RaiseChanged(itemId);
    }

    public void UnregisterGuiSession(ICollabSessionBridge bridge, IReadOnlySet<string>? ownedDeliveryIds = null)
    {
        var itemId = bridge.ItemId;
        bool removedCurrent;
        IndependentJudgeExpectation? unfulfilledJudge = null;
        lock (_snapshotAuthorityGate)
        {
            removedCurrent = _sessions.Unregister(bridge);
            if (removedCurrent) _independentJudgeExpectations.Remove(itemId, out unfulfilledJudge);
        }
        RetireSourceSnapshotsForOwner(itemId, bridge: bridge);
        var trackedDeliveries = _deliveryTracker.UnregisterBridge(bridge);

        HashSet<string>? scopedDeliveries = null;
        if (ownedDeliveryIds is { Count: > 0 } || trackedDeliveries.Count > 0)
        {
            scopedDeliveries = new HashSet<string>(StringComparer.Ordinal);
            if (ownedDeliveryIds is not null) scopedDeliveries.UnionWith(ownedDeliveryIds);
            scopedDeliveries.UnionWith(trackedDeliveries);
        }

        if (!removedCurrent)
        {
            // Another bridge already replaced this one for itemId; only settle deliveries owned by this retiring instance.
            if (scopedDeliveries is { Count: > 0 })
            {
                AbortTasksForTarget(
                    itemId,
                    "The delegate session was closed before it answered.",
                    failed: false,
                    allOpenTasks: false,
                    wakeCaller: false,
                    onlyDeliveryIds: scopedDeliveries);
            }
            return;
        }

        ClearChildApproval(itemId);
        if (unfulfilledJudge is not null)
        {
            FailIndependentJudgeExpectationDirectly(itemId, unfulfilledJudge, "The delegate session was closed before required independent-judge evidence existed.");
        }
        AbortTasksForTarget(
            itemId,
            "The delegate session was closed before it answered.",
            failed: false,
            allOpenTasks: false,
            wakeCaller: false,
            onlyDeliveryIds: scopedDeliveries);
        if (_sessions.Find(itemId) is null) ClearRestartRecoveryDeferred(itemId);
        RaiseChanged(itemId);
    }

    public void ReportChildApproval(CollabBubbledApproval approval)
    {
        List<(CollabBatchRecord Batch, string TaskId)> batchHits = [];
        lock (_ledger.Gate)
        {
            _ledger.SetApproval(approval);
            foreach (var task in _ledger.Tasks.Values)
            {
                if (task.TargetItemId == approval.ChildItemId && task.Status == CollabTaskStatus.Running)
                {
                    _ledger.SetTaskStatus(task, CollabTaskStatus.WaitingApproval, $"Waiting approval: {approval.ToolTitle}");
                }
                if (task.TargetItemId == approval.ChildItemId
                    && !task.IsFinished
                    && _ledger.FindBatchForTask(task.TaskId) is { } batch
                    && string.Equals(batch.CallerItemId, approval.ParentItemId, StringComparison.Ordinal)
                    && batchHits.All(hit => !ReferenceEquals(hit.Batch, batch) || hit.TaskId != task.TaskId))
                {
                    batchHits.Add((batch, task.TaskId));
                }
            }
        }
        _ledger.SignalWaiters();
        RaiseChangedForItems(CollabChangeKind.Topology, approval.ParentItemId, approval.ChildItemId);
        if (batchHits.Count > 0)
        {
            _ = Task.Run(async () =>
            {
                foreach (var (batch, taskId) in batchHits)
                {
                    await ApplyBatchExceptionAsync(
                        batch,
                        CollabBatchExceptionKind.ApprovalRequired,
                        string.IsNullOrWhiteSpace(approval.Detail) ? approval.ToolTitle : $"{approval.ToolTitle}: {approval.Detail}",
                        approval.ChildItemId,
                        taskId,
                        CancellationToken.None).ConfigureAwait(false);
                }
            });
        }
    }

    public void ClearChildApproval(string childItemId, string? approvalId = null)
    {
        HashSet<string>? affectedParents = null;
        lock (_ledger.Gate)
        {
            var (cleared, hasRemaining) = _ledger.ClearApprovals(childItemId, approvalId);
            if (cleared.Count > 0)
            {
                affectedParents = new HashSet<string>(StringComparer.Ordinal);
                foreach (var existing in cleared)
                {
                    affectedParents.Add(existing.ParentItemId);
                }
            }
            // The task waits as long as any card of that child is still open.
            if (cleared.Count > 0 && !hasRemaining)
            {
                foreach (var task in _ledger.Tasks.Values)
                {
                    if (task.TargetItemId == childItemId && task.Status == CollabTaskStatus.WaitingApproval)
                    {
                        _ledger.SetTaskStatus(task, CollabTaskStatus.Running);
                    }
                }
            }
        }
        if (affectedParents is not null)
        {
            affectedParents.Add(childItemId);
            RaiseChangedForItems(CollabChangeKind.Topology, affectedParents);
        }
    }

    public IReadOnlyList<CollabBubbledApproval> GetBubbledApprovalsForParent(string parentItemId)
    {
        lock (_ledger.Gate)
        {
            return _ledger.Approvals.Values
                .Where(a => a.ParentItemId == parentItemId && !a.IsResolved)
                .ToList();
        }
    }

    public IReadOnlyList<ProjectItem> GetSpawnedChildren(string parentItemId)
    {
        if (_index.FindProjectOf(parentItemId) is not { } home) return [];
        if (IsBotProject(home))
        {
            return _botDelegationCallers.Keys.Where(id => IsDirectBotTask(parentItemId, id))
                .Select(_index.FindItem).OfType<ProjectItem>().ToList();
        }
        // Children in the parent's own project first (sidebar order), then delegates on other computers.
        return _index.ItemsOf(home)
            .Concat(_index.Projects.Where(p => !ReferenceEquals(p, home)).SelectMany(_index.ItemsOf))
            .Where(i => string.Equals(i.ParentItemId, parentItemId, StringComparison.Ordinal))
            .ToList();
    }

    public string? HostNameOf(string itemId)
    {
        var project = _index.FindProjectOf(itemId);
        var item = _index.FindItem(itemId);
        if (project is null || item is null) return null;
        var target = ExecutionTargets.For(project, item);
        return target.IsRemote && target.HostId is { Length: > 0 } hostId
            ? _remoteHostsFactory?.Invoke()?.HostName(hostId) ?? hostId
            : null;
    }

    /// <summary>This computer's name as paired devices see it (Settings → Remote), for "delegated from" labels.</summary>
    private string LocalDeviceName =>
        _settings.Current.Remote.DeviceName is { } named && !string.IsNullOrWhiteSpace(named) ? named.Trim() : Environment.MachineName;

    public IReadOnlyList<CollabThreadRecord> GetThreadsForItem(string itemId)
    {
        lock (_ledger.Gate)
        {
            return _ledger.GetThreadsForParticipant(itemId);
        }
    }

    public IReadOnlyList<CollabTaskRecord> GetTasksForItem(string itemId)
    {
        lock (_ledger.Gate)
        {
            return _ledger.Tasks.Values
                .Where(t => t.CallerItemId == itemId || t.TargetItemId == itemId)
                .OrderByDescending(t => t.CreatedAt)
                .ToList();
        }
    }

    public CollabThreadRecord? FindThread(string threadId)
    {
        lock (_ledger.Gate)
        {
            return _ledger.Threads.GetValueOrDefault(threadId);
        }
    }

    public bool IsRelevantChange(string observerItemId, string? changedItemId)
    {
        if (string.IsNullOrEmpty(changedItemId) || string.Equals(observerItemId, changedItemId, StringComparison.Ordinal))
        {
            return true;
        }
        var observer = _index.FindItem(observerItemId);
        if (observer is not null && string.Equals(observer.ParentItemId, changedItemId, StringComparison.Ordinal))
        {
            return true;
        }
        var changed = _index.FindItem(changedItemId);
        if (changed is not null && string.Equals(changed.ParentItemId, observerItemId, StringComparison.Ordinal))
        {
            return true;
        }
        lock (_ledger.Gate)
        {
            return _ledger.HasSharedThread(observerItemId, changedItemId)
                || _ledger.HasApproval(observerItemId, changedItemId);
        }
    }

    public IDisposable SubscribeItemChanges(string observerItemId, Action<string?, CollabChangeKind> handler)
    {
        if (string.IsNullOrEmpty(observerItemId))
        {
            return new ObserverSubscription(() => { });
        }
        lock (_observerGate)
        {
            if (!_itemObservers.TryGetValue(observerItemId, out var list))
            {
                list = [];
                _itemObservers[observerItemId] = list;
            }
            list.Add(handler);
        }
        return new ObserverSubscription(() =>
        {
            lock (_observerGate)
            {
                if (_itemObservers.TryGetValue(observerItemId, out var list))
                {
                    list.Remove(handler);
                    if (list.Count == 0) _itemObservers.Remove(observerItemId);
                }
            }
        });
    }

    private sealed class ObserverSubscription(Action dispose) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) dispose();
        }
    }

    /* ==================== Delivery Acceptance & Claiming ==================== */

    public bool TryAcceptCollabDelivery(string itemId, CollabDeliveryRequest request)
    {
        // Evaluate external freshness predicate OUTSIDE _ledger.Gate (No callbacks under lock).
        if (request.ShouldCommit is not null && !request.ShouldCommit())
        {
            return false;
        }

        var currentBridge = _sessions.Find(itemId);
        string? callerItemId = null;
        lock (_ledger.Gate)
        {
            var peek = _ledger.FindPendingForDelivery(itemId, request.ThreadId, request.TaskId, request.DeliveryId);
            callerItemId = peek?.CallerItemId;
        }

        // Snapshot caller terminal state OUTSIDE _ledger.Gate so stale check never calls external registries under lock.
        var callerTerminalSnapshot = !string.IsNullOrWhiteSpace(callerItemId)
            ? _terminalSessions?.Find(callerItemId)
            : null;

        bool accepted;
        lock (_ledger.Gate)
        {
            if (_ledger.FindPendingForDelivery(itemId, request.ThreadId, request.TaskId, request.DeliveryId) is { } pending)
            {
                accepted = AcceptPendingDeliveryLocked(itemId, pending, currentBridge, callerTerminalSnapshot, markDispatched: false);
            }
            else if (!string.IsNullOrWhiteSpace(request.DeliveryId) && _ledger.HasActiveWakeupByDeliveryId(itemId, request.DeliveryId))
            {
                accepted = true;
            }
            else if (!request.ExpectReply)
            {
                accepted = true;
            }
            else
            {
                accepted = false;
            }
        }

        if (!accepted && !string.IsNullOrWhiteSpace(request.DeliveryId))
        {
            _deliveryTracker.UntrackDelivery(currentBridge, request.DeliveryId);
        }
        return accepted;
    }

    public bool TryClaimCollabDelivery(string itemId, CollabTurnRef turn, Func<bool>? shouldDispatch = null)
    {
        // Evaluate external dispatch predicate OUTSIDE _ledger.Gate.
        if (shouldDispatch is not null && !shouldDispatch())
        {
            return false;
        }

        var currentBridge = _sessions.Find(itemId);
        string? callerItemId = null;
        lock (_ledger.Gate)
        {
            var peek = _ledger.FindPendingForDelivery(itemId, turn.ThreadId, turn.TaskId, turn.DeliveryId);
            callerItemId = peek?.CallerItemId;
        }
        var callerTerminalSnapshot = !string.IsNullOrWhiteSpace(callerItemId)
            ? _terminalSessions?.Find(callerItemId)
            : null;

        bool claimed;
        lock (_ledger.Gate)
        {
            if (!string.IsNullOrWhiteSpace(turn.DeliveryId))
            {
                var pending = _ledger.FindPendingForDelivery(itemId, turn.ThreadId, turn.TaskId, turn.DeliveryId);
                if (pending is not null)
                {
                    if (!pending.Accepted
                        && !AcceptPendingDeliveryLocked(itemId, pending, currentBridge, callerTerminalSnapshot, markDispatched: true))
                    {
                        claimed = false;
                    }
                    else if (IsPendingDeliverySupersededLocked(itemId, pending))
                    {
                        _ledger.RemovePending(itemId, pending);
                        claimed = false;
                    }
                    else
                    {
                        pending.Dispatched = true;
                        pending.Deferred = false;
                        _ledger.MarkDeliveryDispatched(itemId, turn.DeliveryId);
                        claimed = true;
                    }
                }
                else if (_ledger.HasActiveWakeupByDeliveryId(itemId, turn.DeliveryId))
                {
                    _ledger.MarkDeliveryDispatched(itemId, turn.DeliveryId);
                    claimed = true;
                }
                else if (_deliveryTracker.WasDispatched(turn.DeliveryId))
                {
                    // Already dispatched / claimed previously (e.g. Send Now steering or one-way delivery).
                    claimed = false;
                }
                else
                {
                    // If the task associated with this delivery was cancelled/finished, refuse to dispatch a stale prompt.
                    if (!string.IsNullOrWhiteSpace(turn.TaskId)
                        && _ledger.Tasks.TryGetValue(turn.TaskId, out var task)
                        && task.Status == CollabTaskStatus.Cancelled)
                    {
                        claimed = false;
                    }
                    else
                    {
                        claimed = true;
                    }
                }
            }
            else if (turn.HasIdentity)
            {
                var pending = _ledger.FindPendingForDelivery(itemId, turn.ThreadId, turn.TaskId, deliveryId: null);
                if (pending is not null)
                {
                    if (!pending.Accepted
                        && !AcceptPendingDeliveryLocked(itemId, pending, currentBridge, callerTerminalSnapshot, markDispatched: true))
                    {
                        claimed = false;
                    }
                    else
                    {
                        pending.Dispatched = true;
                        pending.Deferred = false;
                        claimed = true;
                    }
                }
                else if (!string.IsNullOrWhiteSpace(turn.TaskId)
                    && _ledger.Tasks.TryGetValue(turn.TaskId, out var task)
                    && task.Status == CollabTaskStatus.Cancelled)
                {
                    claimed = false;
                }
                else
                {
                    claimed = true;
                }
            }
            else
            {
                claimed = true;
            }
        }

        if (claimed && !TryConfirmIndependentJudgeFirstDelivery(itemId, turn, currentBridge))
        {
            claimed = false;
        }
        if (claimed)
        {
            _deliveryTracker.MarkDispatched(turn.DeliveryId);
        }
        else if (!string.IsNullOrWhiteSpace(turn.DeliveryId))
        {
            _deliveryTracker.UntrackDelivery(currentBridge, turn.DeliveryId);
        }
        return claimed;
    }

    public void ReleaseCollabDelivery(string itemId, string? deliveryId)
    {
        if (string.IsNullOrWhiteSpace(deliveryId)) return;
        lock (_ledger.Gate)
        {
            _ledger.RemoveActiveWakeupByDeliveryId(itemId, deliveryId);
        }
        _deliveryTracker.UntrackDelivery(_sessions.Find(itemId), deliveryId);
    }

    public bool IsInitialLaunchDeliveryCancelled(string itemId, CollabTurnRef turn)
    {
        if (!turn.HasIdentity) return false;
        lock (_ledger.Gate)
        {
            if (!string.IsNullOrWhiteSpace(turn.TaskId)
                && _ledger.Tasks.TryGetValue(turn.TaskId, out var task))
            {
                if (task.IsFinished) return true;
                if (!string.IsNullOrWhiteSpace(turn.DeliveryId)
                    && !_ledger.HasActivePendingDelivery(itemId, turn.DeliveryId, turn.ThreadId, turn.TaskId))
                {
                    return true;
                }
                return false;
            }
            // A local taskless steering turn has a thread this ledger owns: if its delivery was withdrawn or settled,
            // that is still a local cancellation. A foreign delivery has neither a local task nor a local thread.
            if (!string.IsNullOrWhiteSpace(turn.ThreadId) && _ledger.Threads.ContainsKey(turn.ThreadId))
            {
                return !string.IsNullOrWhiteSpace(turn.DeliveryId)
                    && !_ledger.HasActivePendingDelivery(itemId, turn.DeliveryId, turn.ThreadId, turn.TaskId)
                    && !_ledger.HasActiveWakeupByDeliveryId(itemId, turn.DeliveryId);
            }
            return false;
        }
    }

    public bool HasUnfinishedDelegationsForTurn(string itemId, CollabTurnRef turn)
    {
        lock (_ledger.Gate)
        {
            if (!string.IsNullOrWhiteSpace(turn.ExternalTurnKey)
                && _ledger.HasUnfinishedExternalTurnChild(turn.ExternalTurnKey))
            {
                return true;
            }
            if (!string.IsNullOrWhiteSpace(turn.TaskId)
                && _ledger.HasUnfinishedChildTask(turn.TaskId))
            {
                return true;
            }
            if (_ledger.HasUnfinishedDeferredTurnChild(turn))
            {
                return true;
            }
            if (!string.IsNullOrWhiteSpace(turn.ThreadId))
            {
                var pending = _ledger.FindPendingForDelivery(itemId, turn.ThreadId, turn.TaskId, turn.DeliveryId);
                if (pending?.TaskId is { Length: > 0 } pendingTaskId && _ledger.HasUnfinishedChildTask(pendingTaskId))
                {
                    return true;
                }
            }
            return false;
        }
    }

    public void NotifyTurnDeferred(string itemId, CollabTurnRef turn)
    {
        if (!turn.HasIdentity) return;
        lock (_ledger.Gate)
        {
            _ledger.MarkPendingDeferred(itemId, turn.ThreadId, turn.TaskId, turn.DeliveryId);
        }
    }

    public void NotifyTurnProgress(string itemId, CollabTurnRef turn, AcpStructuredResultMessage result)
    {
        var outcome = CollabResults.NormalizeOutcome(result.Outcome);
        if (outcome is not CollabResults.Continue and not CollabResults.NeedsInput) return;
        string? notifyCallerId = null;
        var updated = false;
        lock (_ledger.Gate)
        {
            var pending = turn.HasIdentity
                ? _ledger.FindPendingForDelivery(itemId, turn.ThreadId, turn.TaskId, turn.DeliveryId)
                : null;
            // A delivery-identified progress report must belong to an open pending delivery; a closed/stale delivery
            // must neither overwrite an owner's task nor append to a thread.
            if (pending is null && !string.IsNullOrWhiteSpace(turn.DeliveryId))
            {
                return;
            }

            CollabTaskRecord? task = null;
            if (pending is not null)
            {
                if (pending.TaskId is { Length: > 0 } pendingTaskId
                    && _ledger.Tasks.TryGetValue(pendingTaskId, out var pendingTask)
                    && !pendingTask.IsFinished
                    && pendingTask.TargetItemId == itemId
                    && string.Equals(pendingTask.CallerItemId, pending.CallerItemId, StringComparison.Ordinal))
                {
                    task = pendingTask;
                }
                else if (pending.TaskId is null && pending.ThreadId is { Length: > 0 } pendingThreadId)
                {
                    // A reopened-task follow-up has no TaskId until settled, but it belongs to pending.CallerItemId.
                    // A second participant's taskless delivery on a shared thread must never overwrite the owner task.
                    var ownedTasks = _ledger.Tasks.Values
                        .Where(t => !t.IsFinished
                            && t.TargetItemId == itemId
                            && t.ThreadId == pendingThreadId
                            && string.Equals(t.CallerItemId, pending.CallerItemId, StringComparison.Ordinal))
                        .ToList();
                    if (ownedTasks.Count == 1) task = ownedTasks[0];
                }
            }
            else if (turn.TaskId is { Length: > 0 } explicitTaskId
                && _ledger.Tasks.TryGetValue(explicitTaskId, out var byId)
                && !byId.IsFinished
                && byId.TargetItemId == itemId)
            {
                task = byId;
            }

            var progressThreadId = !string.IsNullOrWhiteSpace(pending?.ThreadId)
                ? pending.ThreadId
                : !string.IsNullOrWhiteSpace(turn.ThreadId)
                    ? turn.ThreadId
                    : task?.ThreadId;
            CollabThreadRecord? progressThread = null;
            var hasProgressThread = progressThreadId is { Length: > 0 }
                && _ledger.Threads.TryGetValue(progressThreadId, out progressThread);
            if (task is null && !hasProgressThread) return;

            var progressSummary = TruncateBody(
                string.IsNullOrWhiteSpace(result.Summary) ? outcome : result.Summary.Trim(),
                _policy.MaxReplyChars);
            var exitReason = !string.IsNullOrWhiteSpace(result.ExitReason)
                ? result.ExitReason.Trim()
                : outcome == CollabResults.NeedsInput ? CollabResults.NeedsInput : null;
            var messageDeliveryId = !string.IsNullOrWhiteSpace(turn.DeliveryId)
                ? turn.DeliveryId
                : !string.IsNullOrWhiteSpace(pending?.DeliveryId)
                    ? pending.DeliveryId
                    : task?.ResultDeliveryId;
            var recipientId = pending?.CallerItemId ?? task?.CallerItemId;

            if (task is not null)
            {
                ApplyStructuredResult(task, result);
                task.Outcome = outcome;
                task.ExitReason = exitReason;
                if (!string.IsNullOrWhiteSpace(messageDeliveryId)) task.ResultDeliveryId = messageDeliveryId;
                task.LatestActivity = outcome == CollabResults.NeedsInput ? "Waiting for caller input" : "Continuing";
                if (!string.IsNullOrWhiteSpace(result.Summary)) task.ResultSummary = progressSummary;
                task.ReportedSummary = progressSummary;
                _ledger.Touch(task);
                updated = true;
            }

            if (hasProgressThread)
            {
                var responder = _index.FindItem(itemId);
                var messageArtifacts = task is not null ? task.Artifacts : ExactStructuredReferences(result.Artifacts);
                var messageModifiedFiles = task is not null ? task.ModifiedFiles : ExactStructuredReferences(result.ModifiedFiles);
                _ledger.AppendMessage(progressThread!, new CollabMessageRecord
                {
                    MessageId = _ledger.NextId("msg"),
                    ThreadId = progressThreadId!,
                    FromItemId = itemId,
                    FromLabel = responder is not null ? FormatCallerLabel(responder) : itemId,
                    FromAgentId = responder?.AgentId,
                    ToItemId = recipientId,
                    ToLabel = recipientId is not null && _index.FindItem(recipientId) is { } rec ? FormatCallerLabel(rec) : null,
                    Round = progressThread!.Hops,
                    Text = progressSummary,
                    Status = "continue",
                    Outcome = outcome,
                    Summary = progressSummary,
                    Artifacts = [.. messageArtifacts],
                    ModifiedFiles = [.. messageModifiedFiles],
                    DeliveryId = string.IsNullOrWhiteSpace(messageDeliveryId) ? null : messageDeliveryId,
                    ExitReason = exitReason,
                });
                updated = true;
            }
            notifyCallerId = recipientId;
        }
        if (!updated) return;
        _ledger.SignalWaiters();
        RaiseChangedForItems(CollabChangeKind.Topology, notifyCallerId, itemId);
    }

    /// <summary>Asks the host turn's own session to publish its final answer once its last child task finished.</summary>
    private void FlushReadyDeferredTurns()
    {
        List<DeferredTurnOwner> ready;
        lock (_ledger.Gate)
        {
            ready = _ledger.TakeReadyDeferredTurns();
        }
        foreach (var owner in ready)
        {
            if (_sessions.Find(owner.CallerItemId) is { } bridge)
            {
                bridge.NotifyDeferredTurnReady(owner.Turn);
            }
        }
    }

    /// <summary>
    /// Marks <paramref name="pending"/> accepted ONLY after validating that it is not stale.
    /// Must be called under <c>_ledger.Gate</c> with <paramref name="callerTerminalSnapshot"/> read beforehand.
    /// </summary>
    private bool AcceptPendingDeliveryLocked(
        string targetItemId,
        PendingExpectation pending,
        object? bridgeOwner,
        TerminalSession? callerTerminalSnapshot,
        bool markDispatched)
    {
        if (pending.Accepted)
        {
            if (markDispatched)
            {
                pending.Dispatched = true;
                _ledger.RecordDispatchedDelivery(targetItemId, pending.ThreadId, pending.AcceptedSeq);
            }
            return true;
        }
        if (pending.SettledExplicitly)
        {
            return false;
        }

        // Check staleness BEFORE mutating pending.Accepted so rejected deliveries never remain corrupted.
        if (IsStaleUnacceptedDeliveryLocked(targetItemId, pending, callerTerminalSnapshot))
        {
            _ledger.RemovePending(targetItemId, pending);
            _ledger.RemoveActiveWakeupByDeliveryId(targetItemId, pending.DeliveryId);
            return false;
        }

        pending.Accepted = true;
        pending.AcceptedSeq = _ledger.RecordAcceptedDelivery(targetItemId, pending.ThreadId, markDispatched);
        if (markDispatched)
        {
            pending.Dispatched = true;
        }
        if (!string.IsNullOrWhiteSpace(pending.ThreadId))
        {
            pending.AcceptedThreadRevision = _ledger.GetThreadTurnRevision(pending.ThreadId);
        }
        if (bridgeOwner is not null)
        {
            pending.BridgeOwner = bridgeOwner;
        }

        List<string>? reopenedTaskIds = null;
        if (pending.ReopenCompletedTask && pending.TaskId is { Length: > 0 } reopenTaskId
            && _ledger.Tasks.TryGetValue(reopenTaskId, out var taskToReopen)
            && CanReopenSettledTask(taskToReopen, pending))
        {
            _ledger.SetTaskStatus(taskToReopen, CollabTaskStatus.Running, "Follow-up accepted");
            (reopenedTaskIds ??= []).Add(taskToReopen.TaskId);
        }
        else if (pending.ReopenCompletedTask && pending.ThreadId is { Length: > 0 } reopenThreadId)
        {
            foreach (var t in _ledger.Tasks.Values)
            {
                if (t.ThreadId == reopenThreadId && t.TargetItemId == targetItemId && CanReopenSettledTask(t, pending))
                {
                    _ledger.SetTaskStatus(t, CollabTaskStatus.Running, "Follow-up accepted");
                    (reopenedTaskIds ??= []).Add(t.TaskId);
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(pending.CallerTerminalLinkId))
        {
            if (pending.TransferCallerTerminalOwnership && pending.TaskId is { Length: > 0 } ownedTaskId)
            {
                _ledger.SetCallerTerminalLink(ownedTaskId, pending.CallerTerminalLinkId);
            }
            if (reopenedTaskIds is not null)
            {
                // The accepted successor now owns the task it reopened, so closing that link cancels it too.
                foreach (var reopenedTaskId in reopenedTaskIds)
                {
                    _ledger.SetCallerTerminalLink(reopenedTaskId, pending.CallerTerminalLinkId);
                }
            }
        }

        return true;
    }

    /// <summary>A follow-up reopens its own completed task, or one its caller's terminal retirement cancelled for a successor link.</summary>
    private bool CanReopenSettledTask(CollabTaskRecord task, PendingExpectation pending) =>
        (task.Status == CollabTaskStatus.Completed
            && string.Equals(task.CallerItemId, pending.CallerItemId, StringComparison.Ordinal))
        || (task.Status == CollabTaskStatus.Failed
            && string.Equals(task.ExitReason, CollabExitReasons.ConnectFailed, StringComparison.Ordinal)
            && string.Equals(task.CallerItemId, pending.CallerItemId, StringComparison.Ordinal))
        || (task.Status == CollabTaskStatus.Cancelled
            && _ledger.CanReopenFromCallerTerminalRetirement(task.TaskId, pending.CallerTerminalLinkId, pending.CallerItemId));

    private bool IsStaleUnacceptedDeliveryLocked(
        string targetItemId,
        PendingExpectation pending,
        TerminalSession? callerTerminalSnapshot)
    {
        if (pending.ExpectedInitialTaskOwnershipEpoch is { } expectedEpoch
            && pending.TaskId is { Length: > 0 } taskId)
        {
            if (!_ledger.Tasks.TryGetValue(taskId, out var task)) return true;
            if (task.IsFinished)
            {
                if (string.IsNullOrWhiteSpace(pending.CallerTerminalLinkId)
                    || !_ledger.CanReopenFromCallerTerminalRetirement(taskId, pending.CallerTerminalLinkId, pending.CallerItemId))
                {
                    return true;
                }
            }
            if (_ledger.GetTaskOwnershipEpoch(taskId) != expectedEpoch)
            {
                return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(pending.CallerTerminalLinkId))
        {
            if (IsCallerTerminalLinkRetired(pending.CallerTerminalSession, pending.CallerTerminalLinkId, callerTerminalSnapshot))
            {
                return true;
            }
        }

        if (pending.DispatchedAcceptedSeq > 0
            && _ledger.HasNewerAcceptedDelivery(targetItemId, pending.ThreadId, pending.DispatchedAcceptedSeq))
        {
            return true;
        }

        if (pending.WakeupSeq is not null
            && !string.IsNullOrWhiteSpace(pending.DeliveryId)
            && !_ledger.HasActiveWakeupByDeliveryId(targetItemId, pending.DeliveryId))
        {
            return true;
        }

        return false;
    }

    private static bool IsCallerTerminalLinkRetired(
        object? expectedSession,
        string callerTerminalLinkId,
        TerminalSession? currentSession)
    {
        if (currentSession is null) return expectedSession is not null;
        if (expectedSession is not null && !ReferenceEquals(expectedSession, currentSession)) return true;
        return !string.Equals(currentSession.CurrentLinkId, callerTerminalLinkId, StringComparison.Ordinal);
    }

    private bool IsPendingDeliverySupersededLocked(string targetItemId, PendingExpectation pending)
    {
        if (pending.SettledExplicitly) return true;
        if (!string.IsNullOrWhiteSpace(pending.ThreadId)
            && pending.AcceptedThreadRevision is { } rev
            && _ledger.GetThreadTurnRevision(pending.ThreadId) > rev)
        {
            return true;
        }
        return _ledger.HasNewerAcceptedPendingOnDifferentBridge(targetItemId, pending.ThreadId, pending);
    }

    /* ==================== Peer & Agent Discovery ==================== */

    public IReadOnlyList<CollabPeerInfo> ListPeers(string callerItemId, string scope = "group")
    {
        // Synthetic Bot backing projects do not participate in ordinary workspace discovery.
        var visibleProjects = ResolveVisibleProjects(callerItemId, scope);
        var result = new List<CollabPeerInfo>();
        foreach (var project in visibleProjects)
        {
            foreach (var item in _index.ItemsOf(project))
            {
                if (item.Kind is not (ProjectItemKind.Agent or ProjectItemKind.Terminal)) continue;
                var agentId = item.AgentId ?? "terminal";
                var agentName = item.AgentId is not null ? (_catalog.Find(item.AgentId)?.Name ?? item.AgentId) : "Terminal";
                var surface = item.Kind == ProjectItemKind.Agent && item.Surface == AgentSurface.Gui ? "gui" : "terminal";
                var status = DescribeStatus(item.Id);
                var cwd = string.IsNullOrWhiteSpace(item.WorkingDirectory) ? project.Path : item.WorkingDirectory!;
                var ws = item.WorkspaceId is { } wid ? _index.FindWorkspace(project, wid) : null;
                var branch = ws?.Branch;
                var target = ExecutionTargets.For(project, item);
                var itemHost = target.IsRemote && target.HostId is { Length: > 0 } hid
                    ? _remoteHostsFactory?.Invoke()?.HostName(hid) ?? ws?.Device?.HostName ?? hid
                    : null;
                var summary = BuildOneLineSummary(item.Id);
                var definition = item.AgentId is null ? null : _catalog.Find(item.AgentId);
                var liveBridge = _sessions.Find(item.Id);
                var liveEvidence = liveBridge?.LaunchedEvidence;
                var vendor = liveEvidence is null
                    ? new CollabVendorEvidence(null, "unknown", "unknown")
                    : VendorEvidenceFor(definition, liveEvidence.BackendRef, liveEvidence);
                result.Add(new CollabPeerInfo(
                    item.Id,
                    agentId,
                    agentName,
                    item.DisplayTitle,
                    target.IsRemote ? "remote" : surface,
                    status,
                    cwd,
                    branch,
                    item.ParentItemId,
                    item.CollabIsolation,
                    summary,
                    Host: itemHost,
                    ModelVendor: vendor.Vendor,
                    ModelVendorSource: vendor.Source,
                    BackendRefKind: vendor.BackendKind));
            }
        }
        if (!CanUseProjectTools(callerItemId)) return result;
        var remotes = RemoteHosts;
        foreach (var project in VisibleRemoteProjects())
        {
            var hostName = remotes!.HostName(project.RemoteHost!);
            foreach (var item in _index.ItemsOf(project))
            {
                if (item.Kind is not (ProjectItemKind.Agent or ProjectItemKind.Terminal)) continue;
                result.Add(new CollabPeerInfo(
                    item.Id,
                    item.AgentId ?? "terminal",
                    item.AgentId is not null ? (_catalog.Find(item.AgentId)?.Name ?? item.AgentId) : "Terminal",
                    item.DisplayTitle,
                    "remote",
                    DescribeStatus(item.Id),
                    project.Path,
                    null,
                    item.ParentItemId,
                    item.CollabIsolation,
                    BuildOneLineSummary(item.Id),
                    hostName));
            }
        }
        return result;
    }

    /// <summary>
    /// Paired computers whose agents may be mentioned and delegated to: their switch is on here (design/27 D1). Not
    /// gated by <see cref="CollabSettings.AllowRemoteHosts"/>, which governs sessions of remote projects only.
    /// </summary>
    public IReadOnlyList<CollabDeviceInfo> ListDevices()
    {
        var collab = _settings.Current.Agents.Collab;
        if (!collab.Enabled || _remoteHostsFactory?.Invoke() is not { } remotes) return [];
        return [.. remotes.ListDevices().Where(d => collab.IsDeviceMentionable(d.DeviceId))];
    }

    private ICollabRemoteHosts? RemoteHosts =>
        _settings.Current.Agents.Collab.AllowRemoteHosts ? _remoteHostsFactory?.Invoke() : null;

    /// <summary>Projects on paired hosts that the user added to this computer's sidebar; their sessions are reachable peers.</summary>
    private IReadOnlyList<Project> VisibleRemoteProjects() =>
        RemoteHosts is null
            ? []
            : _index.Projects.Where(p => ProjectLocation.IsOnRemoteHost(p) && p.RemoteHost is { Length: > 0 } && p.RemoteId is { Length: > 0 }).ToList();

    private sealed record CollabVendorEvidence(string? Vendor, string Source, string BackendKind);
    private enum JudgeConfirmationState { AwaitingWrite, Queued, Persisting, Failed }
    private static readonly TimeSpan JudgeConfirmationTimeout = TimeSpan.FromSeconds(30);
    private const string JudgeConfirmationTimeoutReason = "The independent-judge evidence did not reach the collaboration ledger within 30 seconds.";
    private const int MaxHeldJudgeReportReplayAttempts = 3;
    private static readonly TimeSpan HeldJudgeReportReplayRetryBaseDelay = TimeSpan.FromMilliseconds(150);
    private const string HeldJudgeReportReplayFailedExitReason = "independent_judge_held_report_replay_failed";
    private readonly HashSet<string> _activeJudgeReportReplays = new(StringComparer.Ordinal);

    private sealed class IndependentJudgeExpectation(
        string parentVendor,
        string parentVendorSource,
        string parentBackendKind,
        string expectedJudgeVendor,
        string judgeVendorSource,
        string judgeBackendKind,
        string? plannedBackendRef,
        string taskId,
        string threadId,
        string deliveryId)
    {
        public string ParentVendor { get; } = parentVendor;
        public string ParentVendorSource { get; } = parentVendorSource;
        public string ParentBackendKind { get; } = parentBackendKind;
        public string ExpectedJudgeVendor { get; } = expectedJudgeVendor;
        public string JudgeVendorSource { get; } = judgeVendorSource;
        public string JudgeBackendKind { get; } = judgeBackendKind;
        public string? PlannedBackendRef { get; } = plannedBackendRef;
        public string TaskId { get; } = taskId;
        public string ThreadId { get; } = threadId;
        public string DeliveryId { get; } = deliveryId;
        public bool LaunchValidated { get; set; }
        public long? ValidatedGeneration { get; set; }
        public ICollabSessionBridge? ValidatedBridge { get; set; }
        public string? ValidatedRuntimeSessionId { get; set; }
        public JudgeConfirmationState ConfirmationState { get; set; }
        public TaskCompletionSource<bool> ConfirmationOutcome { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        /// <summary>
        /// Monotonic claim token of the in-progress confirmation transaction. Validation/revalidation increments it,
        /// so a finalizer carrying an older token can neither publish a displaced claim nor clear replacement authority.
        /// </summary>
        public long ConfirmationClaim { get; set; }
        public bool ConfirmationPublished { get; set; }
        public string? HeldDurableEventId { get; set; }
    }

    internal sealed class IndependentJudgeTestHooks
    {
        public Action? OnLaunchInputsResolved { get; init; }
        public Action? OnDedupAdmissionWaiting { get; init; }
        public Action? OnCommitStage { get; init; }
        public Action<string, int>? OnHeldReportReplayAttempt { get; init; }
        public Func<string, bool>? ShouldStartHeldReportReplay { get; init; }
        public TimeSpan? HeldReportReplayRetryDelay { get; init; }
    }

    internal IndependentJudgeTestHooks? IndependentJudgeHooksForTests { get; set; }
    internal CollabLedger LedgerForTests => _ledger;
    private readonly SemaphoreSlim[] _dedupAdmissionStripes = [.. Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1))];

    private async Task<IDisposable> AcquireDedupAdmissionAsync(string callerItemId, string targetAgentId, string key, CancellationToken ct)
    {
        // Striped serialization: exact same-key admissions never overlap, and unrelated keys only share a stripe.
        var stripeKey = callerItemId + "\u001f" + targetAgentId + "\u001f" + key;
        var index = (int)(uint)(stripeKey.GetHashCode() & int.MaxValue) % _dedupAdmissionStripes.Length;
        var stripe = _dedupAdmissionStripes[index];
        IndependentJudgeHooksForTests?.OnDedupAdmissionWaiting?.Invoke();
        await stripe.WaitAsync(ct).ConfigureAwait(false);
        return new DedupAdmissionRelease(stripe);
    }

    private sealed class DedupAdmissionRelease(SemaphoreSlim stripe) : IDisposable
    {
        public void Dispose() => stripe.Release();
    }

    private static string IndependentJudgeContextHash(
        string trimmedGoal,
        string? title,
        IReadOnlyList<string>? contextFiles,
        string? batchId,
        string? memberStage,
        CollabSourceSnapshotState? sourceSnapshot,
        AgentSurface surface,
        string? permission,
        string? model,
        string? effort,
        string? accountId,
        string? backendRef,
        CollabIsolationMode isolation)
    {
        var canonical = new JsonObject
        {
            ["goal"] = trimmedGoal,
            ["title"] = title,
            ["context_files"] = new JsonArray((contextFiles ?? []).Select(f => JsonValue.Create(f)).ToArray<JsonNode?>()),
            ["batch_id"] = batchId,
            ["stage"] = memberStage,
            ["snapshot_id"] = sourceSnapshot?.Info.SnapshotId,
            ["snapshot_fingerprint"] = sourceSnapshot?.Info.Fingerprint,
            ["snapshot_head"] = sourceSnapshot?.Info.Head,
            ["surface"] = surface.ToString(),
            ["permission"] = permission,
            ["model"] = model,
            ["effort"] = effort,
            ["account_id"] = accountId,
            ["backend_ref"] = backendRef,
            ["isolation"] = isolation.ToString(),
        };
        var bytes = System.Text.Encoding.UTF8.GetBytes(canonical.ToJsonString());
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
    }

    private static string IndependentJudgeError(string message, JsonObject? receipt = null)
    {
        var error = new JsonObject
        {
            ["error"] = "independent_judge_unavailable",
            ["message"] = message,
        };
        if (receipt is not null) error["independent_judge"] = receipt;
        return error.ToJsonString();
    }

    private CollabVendorEvidence VendorEvidenceFor(AgentDefinition? definition, string? backendRef, CollabLaunchEvidence? launchEvidence = null)
    {
        if (definition is null)
        {
            return new CollabVendorEvidence(null, "unknown", "unknown");
        }
        var kind = "native_or_account";
        string? vendor = null;
        var source = "unknown";
        var isProvider = AgentBackendRefs.TryParseProvider(backendRef, out var providerId)
            || AgentBackendRefs.TryParseTunnel(backendRef, out providerId);
        if (isProvider)
        {
            kind = AgentBackendRefs.TryParseTunnel(backendRef, out _) ? "tunnel" : "managed_provider";
        }
        else if (AgentBackendRefs.TryParseAccount(backendRef, out _))
        {
            kind = "account";
        }

        if (launchEvidence is not null)
        {
            vendor = NormalizeModelVendor(launchEvidence.ModelVendor);
            source = vendor is null ? "unknown" : launchEvidence.ModelVendorSource ?? "unknown";
        }
        else if (isProvider)
        {
            var provider = _modelProviders?.Find(providerId);
            vendor = NormalizeModelVendor(provider?.ModelVendor);
            source = vendor is null ? "unknown" : "managed_provider_metadata";
        }
        else if (!string.IsNullOrWhiteSpace(backendRef))
        {
            vendor = NormalizeModelVendor(definition.ModelVendor);
            source = vendor is null ? "unknown" : "agent_catalog";
        }
        return new CollabVendorEvidence(vendor, source, kind);
    }

    private static string? NormalizeModelVendor(string? raw)
    {
        var vendor = raw?.Trim().ToLowerInvariant();
        return string.IsNullOrWhiteSpace(vendor) ? null : vendor;
    }

    public IReadOnlyList<CollabAvailableAgentInfo> ListAvailableAgents(string? callerItemId = null)
    {
        if (callerItemId is not null && !CanUseProjectTools(callerItemId)) return [];
        var callerProject = callerItemId is null ? null : _index.FindProjectOf(callerItemId);
        var installedIds = new HashSet<string>(_scanner.Current.Installations.Select(i => i.AgentId), StringComparer.OrdinalIgnoreCase);
        var settings = _settings.Current.Agents;
        var list = new List<CollabAvailableAgentInfo>();

        foreach (var def in _catalog.Definitions)
        {
            if (!settings.ProfileOf(def.Id).Enabled) continue;
            // Show installed agents first (and always allow known scanned ones; when no scan ran yet in tests, include verified catalog items).
            if (installedIds.Count > 0 && !installedIds.Contains(def.Id)) continue;
            var surface = AgentSurfaceResolver.Resolve(def, settings, acpAvailable: true);
            var aliases = ExtraAliases.TryGetValue(def.Id, out var a) ? a : [def.Id];
            var profile = settings.ProfileOf(def.Id);
            var backendRef = _backends?.ResolvePreferredBackendRef(def, profile, callerProject);
            var vendor = VendorEvidenceFor(def, backendRef);
            var defaultModel = NormalizeDelegationSelector(profile.Model)
                ?? NormalizeDelegationSelector(settings.DefaultModel);
            list.Add(new CollabAvailableAgentInfo(
                def.Id,
                def.Name,
                def.SupportsAcp,
                surface == AgentSurface.Gui ? "gui" : "terminal",
                aliases,
                vendor.Vendor,
                vendor.Source,
                vendor.BackendKind,
                defaultModel));
        }
        return list;
    }

    public IReadOnlyList<string> GetAgentAliases(string agentId) =>
        !string.IsNullOrWhiteSpace(agentId) && ExtraAliases.TryGetValue(agentId, out var aliases)
            ? aliases
            : [];

    public string? ResolveAgentAlias(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        var needle = input.Trim().TrimStart('@');
        if (_catalog.Find(needle) is { } exact) return exact.Id;

        foreach (var (agentId, aliases) in ExtraAliases)
        {
            if (aliases.Any(a => string.Equals(a, needle, StringComparison.OrdinalIgnoreCase))
                && _catalog.Find(agentId) is not null)
            {
                return agentId;
            }
        }
        var byName = _catalog.Definitions.FirstOrDefault(d =>
            string.Equals(d.Name, needle, StringComparison.OrdinalIgnoreCase)
            || d.Name.Contains(needle, StringComparison.OrdinalIgnoreCase));
        return byName?.Id;
    }

    public string FormatMentionContextBlock(string callerItemId, IReadOnlyList<CollabMentionReference> mentions)
    {
        if (mentions.Count == 0) return "";
        var sb = new StringBuilder();
        sb.AppendLine();
        sb.AppendLine("<octopus-mentions>");
        var order = 0;
        foreach (var m in mentions)
        {
            if (m.Kind == "session")
            {
                var status = DescribeStatus(m.TargetId);
                var item = _index.FindItem(m.TargetId);
                var surface = item?.Surface == AgentSurface.Gui ? "gui" : "terminal";
                sb.Append("  <session order=\"").Append(++order)
                  .Append("\" id=\"").Append(EscapeXml(m.TargetId))
                  .Append("\" label=\"").Append(EscapeXml(m.DisplayLabel))
                  .Append("\" agent=\"").Append(EscapeXml(m.AgentId ?? item?.AgentId ?? "terminal"))
                  .Append("\" surface=\"").Append(surface)
                  .Append("\" status=\"").Append(status).Append('"');
                if (!string.IsNullOrWhiteSpace(m.Branch))
                {
                    sb.Append(" branch=\"").Append(EscapeXml(m.Branch)).Append('"');
                }
                sb.AppendLine(" />");
            }
            else if (m.Kind == CollabMentionKinds.DeviceAgent
                     && CollabMentionKinds.TryParseDeviceAgent(m.TargetId, out var deviceHost, out var deviceAgent))
            {
                var deviceName = _remoteHostsFactory?.Invoke()?.HostName(deviceHost) ?? deviceHost;
                sb.Append("  <device-agent order=\"").Append(++order)
                  .Append("\" device_id=\"").Append(EscapeXml(deviceHost))
                  .Append("\" device=\"").Append(EscapeXml(deviceName))
                  .Append("\" agent=\"").Append(EscapeXml(deviceAgent))
                  .Append("\" label=\"").Append(EscapeXml(m.DisplayLabel))
                  .AppendLine("\" action=\"delegate\" />");
            }
            else if (m.Kind == "agent")
            {
                sb.Append("  <agent order=\"").Append(++order)
                  .Append("\" id=\"").Append(EscapeXml(m.TargetId))
                  .Append("\" label=\"").Append(EscapeXml(m.DisplayLabel))
                  .AppendLine("\" action=\"delegate_or_spawn\" />");
            }
        }
        if (order > 1)
        {
            sb.AppendLine("  <!-- The user addressed these participants inline (each label appears verbatim in the message). Give each the part the sentence assigns to it, dispatch them in parallel, then await_events for their results. -->");
        }
        sb.AppendLine("  <!-- Use octopus-collab MCP tools: send_message(target_session_id, ...) or read_session(target_session_id) for <session>, and delegate_task(target, goal) for <agent> (omit model/effort unless the user explicitly asked for an override so the target agent uses its configured default model). -->");
        if (mentions.Any(m => m.Kind == CollabMentionKinds.DeviceAgent))
        {
            sb.AppendLine("  <!-- For <device-agent>, call delegate_task(target=<agent>, device=<device_id>, goal): it runs on that computer in a new git worktree of this project. -->");
        }
        sb.Append("</octopus-mentions>");
        return sb.ToString();
    }

    public async Task<CollabThreadRecord?> SendUserDirectMessageAsync(string fromItemId, string targetItemId, string text, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var res = await SendMessageInternalAsync(
            callerItemId: fromItemId,
            targetItemId: targetItemId,
            message: text.Trim(),
            threadId: null,
            title: TruncateTitle(text.Trim()),
            expectReply: false,
            maxTurnsOverride: null,
            isDirectUserRelay: true,
            ct: ct).ConfigureAwait(false);
        return res.Thread;
    }

    public async Task<CollabThreadRecord?> SendUserBroadcastAsync(string fromItemId, IReadOnlyList<string> targetItemIds, string text, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var targets = targetItemIds
            .Where(id => !string.IsNullOrWhiteSpace(id) && !string.Equals(id, fromItemId, StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (targets.Count == 0) return null;
        if (targets.Count == 1) return await SendUserDirectMessageAsync(fromItemId, targets[0], text, ct).ConfigureAwait(false);

        var body = text.Trim();
        var labels = targets.Select(id => _index.FindItem(id) is { } item ? "@" + FormatCallerLabel(item) : id).ToList();
        // Every delivery counts as a hop; widen the new thread's budget so the fan-out itself does not eat the replies'.
        var defaultMaxHops = _policy.DefaultMaxHops;
        CollabThreadRecord? thread = null;
        for (var i = 0; i < targets.Count; i++)
        {
            var others = labels.Where((_, j) => j != i);
            var message = $"{body}\n\n(Also addressed in this message: {string.Join(", ", others)}.)";
            var res = await SendMessageInternalAsync(
                callerItemId: fromItemId,
                targetItemId: targets[i],
                message: message,
                threadId: thread?.ThreadId,
                title: TruncateTitle(body),
                expectReply: false,
                maxTurnsOverride: thread is null ? defaultMaxHops + targets.Count - 1 : null,
                isDirectUserRelay: true,
                ct: ct).ConfigureAwait(false);
            thread ??= res.Thread;
        }
        return thread;
    }

    public async Task<bool> InterjectInThreadAsync(string threadId, string text, bool extendBudget = false, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        List<string> participants;
        int round;
        lock (_ledger.Gate)
        {
            if (!_ledger.Threads.TryGetValue(threadId, out var thread)) return false;
            if (extendBudget)
            {
                thread.MaxHops = Math.Min(CollabSettings.MaxAllowedNegotiationHops, thread.MaxHops + 4);
                if (thread.Status == CollabThreadStatus.PausedBudget) _ledger.SetThreadStatus(thread, CollabThreadStatus.Active);
            }
            round = thread.Hops;
            _ledger.AppendMessage(thread, new CollabMessageRecord
            {
                MessageId = _ledger.NextId("msg"),
                ThreadId = threadId,
                FromItemId = "user",
                FromLabel = "User",
                Round = round,
                Text = text.Trim(),
                IsUserInterjection = true,
            });
            participants = [.. thread.ParticipantItemIds];
        }

        var envelope = CollabEnvelope.Interjection(threadId, text);
        foreach (var pid in participants)
        {
            await DeliverEnvelopeAsync(pid, envelope, threadId, taskId: null, expectReply: false, callerItemId: "user", ct).ConfigureAwait(false);
        }
        _ledger.SignalWaiters();
        RaiseChangedForItems(CollabChangeKind.Topology, participants);
        return true;
    }

    /* ==================== MCP Tool Dispatch ==================== */

    public async Task<JsonObject> CallToolAsync(string callerItemId, string toolName, JsonObject? arguments, CancellationToken cancellationToken)
    {
        if (!_settings.Current.Agents.Collab.Enabled)
        {
            return ToolError("Multi-agent collaboration is currently disabled in Octopus Settings → Agents.");
        }

        if (_tools.Find(toolName) is not { } tool)
        {
            return CollabToolResult.Error($"Unknown collaboration tool: {toolName}");
        }
        return await tool.CallAsync(this, callerItemId, new CollabToolArgs(arguments), cancellationToken).ConfigureAwait(false);
    }

    public JsonArray ListTools() => _tools.Schemas();

    /// <summary>
    /// Whether this host can substantiate a strict isolation boundary for a delegate. It offers worktree, read_only and
    /// shared workspaces, none of which it can prove confines the child process, so the capability stays false.
    /// </summary>
    private const bool HostCanSubstantiateStrictIsolation = false;

    /// <summary>
    /// Strict isolation is opt-in and refused when the host cannot substantiate it. Ordinary worktree and read_only
    /// isolation remain best-effort and are never reported or accepted as strict confinement.
    /// </summary>
    public JsonObject DescribeCapabilities() => new()
    {
        ["strict_isolation"] = HostCanSubstantiateStrictIsolation,
    };

    public CollabIsolationMode DefaultIsolation => _settings.Current.Agents.Collab.DefaultIsolation;

    public IReadOnlyList<CollabRemoteProjectInfo> ListRemoteProjects()
    {
        if (RemoteHosts is not { } remotes) return [];
        return [.. VisibleRemoteProjects().Select(p => new CollabRemoteProjectInfo(p.Id, p.Name, remotes.HostName(p.RemoteHost!), p.Path))];
    }

    public async Task<JsonObject> ReadSessionAsync(string callerItemId, string targetSessionId, int maxTurns, CancellationToken ct)
    {
        var targetId = targetSessionId;
        if (string.IsNullOrWhiteSpace(targetId))
        {
            return ToolError("target_session_id is required.");
        }
        if (!IsPeerVisible(callerItemId, targetId))
        {
            return ToolError($"Session '{targetId}' is not found in your current project or merged workspace group.");
        }

        var item = _index.FindItem(targetId)!;
        if (_index.FindProjectOf(targetId) is { } targetProject && ExecutionTargets.For(targetProject, item).IsRemote)
        {
            await _sessions.EnsureAsync(targetProject, item, ct).ConfigureAwait(false);
        }
        var summary = ReadSessionContent(item, maxTurns);

        CancelStaleWakeupsForPeer(callerItemId, targetId);

        return ToolOk(new JsonObject
        {
            ["session_id"] = item.Id,
            ["agent_id"] = item.AgentId ?? "terminal",
            ["title"] = item.DisplayTitle,
            ["surface"] = item.Surface == AgentSurface.Gui ? "gui" : "terminal",
            ["status"] = DescribeStatus(item.Id),
            ["summary"] = summary,
        });
    }

    internal static string? NormalizeDelegationSelector(string? value)
    {
        var trimmed = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        return trimmed is null || string.Equals(trimmed, "default", StringComparison.OrdinalIgnoreCase)
            ? null
            : trimmed;
    }

    private bool DelegationConfigurationMatches(CollabTaskRecord task, AgentSurface surface, string? permission, string? model, string? effort, bool compareModelEffort = true)
    {
        // For independent-judge retries the effective configuration snapshot is already compared through the
        // admission hash: raw selector comparison would falsely refuse an explicit value equal to the original
        // omitted default, and add nothing the hash does not already cover. Ordinary dedup keeps the raw compare.
        var item = _index.FindItem(task.TargetItemId);
        return item is not null
            && item.Surface == surface
            && string.Equals(item.Launch?.Permission, permission, StringComparison.Ordinal)
            && (!compareModelEffort
                || (string.Equals(NormalizeDelegationSelector(item.Launch?.Model), NormalizeDelegationSelector(model), StringComparison.Ordinal)
                    && string.Equals(NormalizeDelegationSelector(item.Launch?.Effort), NormalizeDelegationSelector(effort), StringComparison.Ordinal)));
    }

    private static async Task<string?> HashFileSha256Async(string path, CancellationToken cancellationToken)
    {
        try
        {
            await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var hash = await SHA256.HashDataAsync(input, cancellationToken).ConfigureAwait(false);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            return null;
        }
    }

    private static async Task<bool?> ContainsIgnoredFilesystemEntryAsync(IGitService git, string root, CancellationToken cancellationToken)
    {
        const int maxEntries = 16384;
        var relativePaths = new List<string>();
        var pending = new List<(string FullPath, string RelativePath)> { (root, "") };
        var visited = 0;
        while (pending.Count > 0)
        {
            var next = new List<(string FullPath, string RelativePath)>();
            foreach (var (directory, relativeDirectory) in pending)
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
                {
                    var name = Path.GetFileName(entry);
                    var relative = string.IsNullOrEmpty(relativeDirectory) ? name : relativeDirectory + "/" + name;
                    if (relative == ".git" || relative.StartsWith(".git/", StringComparison.Ordinal)) continue;
                    visited++;
                    if (visited > maxEntries) return null;
                    relativePaths.Add(relative);
                    var directoryInfo = new DirectoryInfo(entry);
                    if (directoryInfo.LinkTarget is null && Directory.Exists(entry)) next.Add((entry, relative));
                }
            }
            pending = next;
        }
        foreach (var batch in relativePaths.Chunk(200))
        {
            var ignored = await git.FilterIgnoredPathsAsync(root, batch, cancellationToken).ConfigureAwait(false);
            if (ignored is null) return null;
            if (ignored.Count != 0) return true;
        }
        return false;
    }

    private static bool SameFilesystemPath(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(
            Octopus.App.Common.RealPath.Resolve(Path.GetFullPath(left)).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Octopus.App.Common.RealPath.Resolve(Path.GetFullPath(right)).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            comparison);
    }

    private static string SourceDirectoryOf(ICollabSessionBridge? bridge, ProjectItem callerItem, Project callerProject) =>
        bridge?.LaunchedEvidence?.WorkingDirectory
        ?? bridge?.LaunchedWorkingDirectory
        ?? bridge?.WorkingDirectory
        ?? callerItem.WorkingDirectory
        ?? callerProject.Path;

    private static bool SourceSnapshotAuthorityMatches(
        SourceSnapshotAuthority authority,
        string callerItemId,
        ProjectItem callerItem,
        Project callerProject,
        ICollabSessionBridge? currentBridge,
        TerminalSession? currentTerminal)
    {
        var currentSourceDirectory = SourceDirectoryOf(currentBridge, callerItem, callerProject);
        return string.Equals(authority.OwnerItemId, callerItemId, StringComparison.Ordinal)
            && ReferenceEquals(authority.Bridge, currentBridge)
            && ReferenceEquals(authority.TerminalSession, currentTerminal)
            && authority.TerminalGeneration == (currentTerminal?.Generation ?? 0)
            && string.Equals(authority.TerminalLinkId, currentTerminal?.CurrentLinkId, StringComparison.Ordinal)
            && string.Equals(Path.GetFullPath(authority.SourceDirectory), Path.GetFullPath(currentSourceDirectory),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    private bool CurrentSourceSnapshotAuthorityMatches(
        SourceSnapshotAuthority authority,
        string callerItemId,
        ProjectItem callerItem,
        Project callerProject,
        out ICollabSessionBridge? currentBridge,
        out TerminalSession? currentTerminal)
    {
        currentBridge = _sessions.Find(callerItemId);
        currentTerminal = _terminalSessions?.Find(callerItemId);
        return SourceSnapshotAuthorityMatches(authority, callerItemId, callerItem, callerProject, currentBridge, currentTerminal);
    }

    private async Task<bool> ValidateSourceSnapshotAuthorityAsync(
        string callerItemId,
        ProjectItem callerItem,
        Project callerProject,
        string sourceSnapshotId,
        bool validateGitIdentity,
        CancellationToken ct)
    {
        SourceSnapshotAuthority? authority;
        lock (_snapshotAuthorityGate)
        {
            _snapshotAuthorities.TryGetValue(sourceSnapshotId, out authority);
        }
        if (authority is null
            || !CurrentSourceSnapshotAuthorityMatches(authority, callerItemId, callerItem, callerProject, out _, out _))
        {
            return false;
        }
        if (!validateGitIdentity) return true;

        var currentBridge = _sessions.Find(callerItemId);
        var currentSourceDirectory = SourceDirectoryOf(currentBridge, callerItem, callerProject);
        var currentIdentity = GitForOwnershipChecks() is not { } ownershipGit
            ? null
            : await ownershipGit.GetGitDirectoriesUncachedAsync(currentSourceDirectory, ct).ConfigureAwait(false);
        return currentIdentity is not null
            && SameFilesystemPath(currentIdentity.GitDirectory, authority.SourceGitDirectory)
            && SameFilesystemPath(currentIdentity.CommonDirectory, authority.SourceCommonDirectory);
    }

    public async Task<JsonObject> ReleaseSourceSnapshotAsync(string callerItemId, string snapshotId, CancellationToken ct)
    {
        var callerProject = _index.FindProjectOf(callerItemId);
        var callerItem = _index.FindItem(callerItemId);
        if (callerProject is null || callerItem is null || _sourceSnapshots?.Find(snapshotId) is not { } state
            || !string.Equals(state.OwnerItemId, callerItemId, StringComparison.Ordinal)
            || !await ValidateSourceSnapshotAuthorityAsync(callerItemId, callerItem, callerProject, snapshotId,
                validateGitIdentity: false, ct).ConfigureAwait(false))
        {
            return ToolError(SourceSnapshotError("source_snapshot_unavailable",
                "The snapshot is unavailable to this caller. Only the owning session can release it."));
        }

        RetireExactSourceSnapshot(snapshotId);
        return ToolOk(new JsonObject { ["snapshot_id"] = snapshotId, ["released"] = true });
    }

    public async Task<JsonObject> PrepareSourceSnapshotAsync(string callerItemId, bool includeUncommitted, CancellationToken ct)
    {
        if (!CanUseProjectTools(callerItemId))
        {
            return ToolError(SourceSnapshotError("source_snapshot_unavailable", "Source snapshots require a regular project session."));
        }
        var callerProject = _index.FindProjectOf(callerItemId);
        var callerItem = _index.FindItem(callerItemId);
        if (callerProject is null || callerItem is null)
        {
            return ToolError(SourceSnapshotError("source_snapshot_unavailable", "Caller session project could not be resolved."));
        }
        if (!ProjectLocation.IsOnThisComputer(callerProject))
        {
            return ToolError(SourceSnapshotError("source_snapshot_unavailable", "Source snapshots are local-only; remote projects and devices are not supported."));
        }
        if (_sourceSnapshots is null)
        {
            return ToolError(SourceSnapshotError("source_snapshot_unavailable", "This host does not provide verified source snapshots."));
        }
        var bridge = _sessions.Find(callerItemId);
        var sourceTerminal = _terminalSessions?.Find(callerItemId);
        var sourceDirectory = SourceDirectoryOf(bridge, callerItem, callerProject);
        var ownershipGit = GitForOwnershipChecks();
        var beforeIdentity = ownershipGit is null ? null : await ownershipGit.GetGitDirectoriesUncachedAsync(sourceDirectory, ct).ConfigureAwait(false);
        if (beforeIdentity is null)
        {
            return ToolError(SourceSnapshotError("source_snapshot_unavailable", "The source checkout identity could not be read; no pin was created."));
        }
        var prepared = await _sourceSnapshots.PrepareAsync(callerItemId, sourceDirectory, callerProject.Path, includeUncommitted, ct).ConfigureAwait(false);
        if (!prepared.Succeeded || prepared.Snapshot is null)
        {
            return ToolError(SourceSnapshotError(prepared.ErrorKind ?? "source_snapshot_unavailable", prepared.Error ?? "Source snapshot preparation failed."));
        }

        var info = prepared.Snapshot;
        var authority = new SourceSnapshotAuthority(
            callerItemId,
            bridge,
            sourceTerminal,
            sourceTerminal?.Generation ?? 0,
            sourceTerminal?.CurrentLinkId,
            Path.GetFullPath(sourceDirectory),
            Path.GetFullPath(beforeIdentity.GitDirectory),
            Path.GetFullPath(beforeIdentity.CommonDirectory));
        string? publicationFailure = null;
        try
        {
            var afterIdentity = await ownershipGit!.GetGitDirectoriesUncachedAsync(sourceDirectory, ct).ConfigureAwait(false);
            if (afterIdentity is null
                || !SameFilesystemPath(afterIdentity.GitDirectory, beforeIdentity.GitDirectory)
                || !SameFilesystemPath(afterIdentity.CommonDirectory, beforeIdentity.CommonDirectory))
            {
                publicationFailure = "The source checkout identity changed while the snapshot was being prepared; no pin was certified.";
            }
            else if (!CurrentSourceSnapshotAuthorityMatches(authority, callerItemId, callerItem, callerProject, out _, out _))
            {
                publicationFailure = "The caller bridge or terminal generation changed while the snapshot was being prepared; no pin was certified.";
            }
        }
        catch
        {
            RetireExactSourceSnapshot(info.SnapshotId);
            throw;
        }
        if (publicationFailure is null)
        {
            lock (_snapshotAuthorityGate)
            {
                if (CurrentSourceSnapshotAuthorityMatches(authority, callerItemId, callerItem, callerProject, out _, out _))
                {
                    _snapshotAuthorities[info.SnapshotId] = authority;
                }
                else
                {
                    publicationFailure = "The caller bridge or terminal generation changed while the snapshot was being published; no pin was certified.";
                }
            }
        }
        if (publicationFailure is not null)
        {
            RetireExactSourceSnapshot(info.SnapshotId);
            return ToolError(SourceSnapshotError("source_snapshot_unavailable", publicationFailure));
        }
        return ToolOk(new JsonObject
        {
            ["snapshot_id"] = info.SnapshotId,
            ["fingerprint"] = info.Fingerprint,
            ["head"] = info.Head,
            ["staged_patch_sha256"] = info.StagedPatchSha256,
            ["unstaged_patch_sha256"] = info.UnstagedPatchSha256,
            ["untracked_file_count"] = info.UntrackedFileCount,
            ["untracked_bytes"] = info.UntrackedBytes,
            ["include_uncommitted"] = info.IncludeUncommitted,
            ["snapshot_storage"] = "in_run_host_memory_private_temp_store",
            ["read_only_enforcement"] = "worktree_copy_with_agent_plan_mode",
        });
    }

    public async Task<JsonObject> DelegateTaskAsync(string callerItemId, CollabDelegateRequest request, CancellationToken ct)
    {
        var target = request.Target;
        var goal = request.Goal;
        if (string.IsNullOrWhiteSpace(target) || string.IsNullOrWhiteSpace(goal))
        {
            return ToolError("Both 'target' and 'goal' are required.");
        }
        if (request.SourceSnapshotSpecified && string.IsNullOrWhiteSpace(request.SourceSnapshotId))
        {
            return ToolError(SourceSnapshotError("source_snapshot_unavailable", "source_snapshot_id is present but null, empty, or malformed; omit the property to use ordinary shared state."));
        }
        var sourceSnapshotId = request.SourceSnapshotSpecified ? request.SourceSnapshotId!.Trim() : null;
        if (sourceSnapshotId is not null)
        {
            var snapshotIsolation = ParseIsolation(request.Isolation);
            if (snapshotIsolation is not (CollabIsolationMode.Worktree or CollabIsolationMode.ReadOnly))
            {
                return ToolError(SourceSnapshotError("source_snapshot_unavailable", "source_snapshot_id requires explicit isolation 'worktree' for a candidate or 'read_only' for a reviewer; shared/default isolation cannot prove snapshot parity."));
            }
            if (!string.IsNullOrWhiteSpace(request.Device) || !string.IsNullOrWhiteSpace(request.ProjectId))
            {
                return ToolError(SourceSnapshotError("source_snapshot_unavailable", "source_snapshot_id is local-only and cannot be used with device or project_id delegation."));
            }
        }

        if (request.ExpectIndependentJudge)
        {
            var eligibleSurface = request.Surface is null || string.Equals(request.Surface.Trim(), "gui", StringComparison.OrdinalIgnoreCase);
            if (sourceSnapshotId is null
                || ParseIsolation(request.Isolation) != CollabIsolationMode.ReadOnly
                || !eligibleSurface
                || !string.IsNullOrWhiteSpace(request.Device)
                || !string.IsNullOrWhiteSpace(request.ProjectId))
            {
                return ToolError(IndependentJudgeError("expect_independent_judge is valid only for a newly spawned local GUI read_only delegate with source_snapshot_id; the request was refused before any delivery."));
            }
        }

        // The guard runs before target resolution, reuse, remote connection, worktree creation or any process/UI side
        // effect, and never degrades a strict request into worktree, read_only or shared.
        if (request.StrictIsolation && !HostCanSubstantiateStrictIsolation)
        {
            return ToolError("""{"error":"isolation_unavailable","message":"Strict isolation was requested, but this host cannot guarantee that a delegate stays inside its workspace. Worktree, read_only and shared isolation are best-effort. Retry with strict_isolation omitted or false if best-effort isolation is acceptable."}""");
        }
        if (request.Account is not null && string.IsNullOrWhiteSpace(request.Account))
        {
            return ToolError("'account' must be a nonblank string when present.");
        }
        var requestedPermission = ValidateOptionalPermission(request.Permission, out var permissionError);
        if (permissionError is not null)
        {
            return ToolError(permissionError);
        }

        var isBotTarget = target.StartsWith(BotTargetPrefix, StringComparison.Ordinal);
        if (!isBotTarget && !CanUseProjectTools(callerItemId))
        {
            return ToolError("Bot sessions can only start tasks in opted-in Bots. Use send_message with the returned task session and thread for follow-ups.");
        }
        if (!isBotTarget && CanUseProjectTools(callerItemId) && _budgetGuard is not null)
        {
            var callerProjectPath = _index.FindProjectOf(callerItemId)?.Path;
            var budgetDecision = _budgetGuard.CheckLaunch(ResolveAgentAlias(target) ?? target, callerProjectPath, isBackground: true, consumeOneTimeBypass: false);
            if (!budgetDecision.Allowed)
            {
                return ToolError($"Usage budget limit reached: {budgetDecision.BlockedReason}");
            }
        }

        var collabCfg = _settings.Current.Agents.Collab;
        var batchId = string.IsNullOrWhiteSpace(request.BatchId) ? null : request.BatchId.Trim();
        var memberStage = string.IsNullOrWhiteSpace(request.Stage) ? null : request.Stage.Trim();
        using var batchOperationGate = batchId is null
            ? null
            : await AcquireBatchOperationGateAsync(callerItemId, batchId, ct).ConfigureAwait(false);
        if (batchId is not null)
        {
            lock (_ledger.Gate)
            {
                if (ValidateBatchForDelegationLocked(callerItemId, batchId) is { } batchError)
                {
                    return ToolError(batchError);
                }
            }
        }
        var depth = ComputeDelegationDepth(callerItemId);
        if (depth >= _policy.MaxDelegationDepth)
        {
            return ToolError($"Delegation depth limit ({_policy.MaxDelegationDepth}) reached; complete the task directly or ask the user.");
        }

        // Snapshot caller ownership context before acquiring _ledger.Gate.
        var callerActiveTurn = ReadCallerActiveTurn(callerItemId);
        var callerTerminal = _terminalSessions?.Find(callerItemId);
        var callerTerminalLinkId = callerTerminal?.CurrentLinkId;

        string? delegatedBotId = null;
        var botDedupKey = isBotTarget && !string.IsNullOrWhiteSpace(request.DedupKey) ? request.DedupKey.Trim() : null;
        using var botGate = isBotTarget ? await _botDispatchGate.AcquireAsync(callerItemId, ct).ConfigureAwait(false) : null;
        await using var newBotChat = new BotChatRollback(this);
        if (isBotTarget)
        {
            if (!AllowsBotChatRequest(request)) return ToolError(BotLaunchOptionsError);
            if (botDedupKey is not null && FindPriorBotDispatch(callerItemId, request, botDedupKey) is { } prior) return prior;
            var prepared = await PrepareBotDelegationAsync(callerItemId, request, ct).ConfigureAwait(false);
            if (prepared.Error is not null) return ToolError(prepared.Error);
            target = prepared.SessionId!;
            delegatedBotId = prepared.BotId;
            newBotChat.Own(delegatedBotId!, target);
        }

        // An agent of another computer, in a new branch workspace of the caller's project there (design/27 §7.4).
        if (!string.IsNullOrWhiteSpace(request.Device))
        {
            if (batchId is not null)
            {
                return ToolError("batch_id is not supported for delegations to other computers; delegate locally within the batch.");
            }
            if (!string.IsNullOrWhiteSpace(request.Account))
            {
                return ToolError("Account selection applies to agents started on this computer; another computer uses its own accounts.");
            }
            if (!string.IsNullOrWhiteSpace(request.ProjectId))
            {
                return ToolError("Pass either 'device' (a branch workspace of your project on that computer) or 'project_id' (a remote project), not both.");
            }
            return await DelegateToDeviceAsync(callerItemId, request.Device.Trim(), target, request, callerActiveTurn, callerTerminalLinkId, ct).ConfigureAwait(false);
        }

        // Case 1: Target matches an existing visible session id -> route directly into that session.
        if (_index.FindItem(target) is { } existingItem && IsPeerVisible(callerItemId, existingItem.Id))
        {
            if (sourceSnapshotId is not null)
            {
                return ToolError(SourceSnapshotError("source_snapshot_unavailable", "source_snapshot_id requires spawning a new independent local worker; an existing or reused session cannot receive a verified first snapshot."));
            }
            if (existingItem.Id == callerItemId)
            {
                return ToolError("Cannot delegate a task to yourself.");
            }
            var targetProject = _index.FindProjectOf(existingItem.Id);
            var targetExec = targetProject is not null ? ExecutionTargets.For(targetProject, existingItem) : ExecutionTarget.Local;
            if (targetExec.IsRemote)
            {
                if (batchId is not null)
                {
                    return ToolError("batch_id is not supported for remote sessions or projects; delegate locally within the batch.");
                }
                if (!string.IsNullOrWhiteSpace(request.Account))
                {
                    return ToolError("Account selection applies to agents started on this computer; a remote project uses the remote host's accounts.");
                }
            }
            if (request.RemoteGuarantees is { Count: > 0 })
            {
                if (ValidateGuaranteeNames(request.RemoteGuarantees) is { } reusedNameError)
                {
                    return ToolError(reusedNameError);
                }
                if (!targetExec.IsRemote || targetExec.HostId is not { Length: > 0 } targetHostId)
                {
                    return ToolError("'remote_guarantees' applies only to a delegate running on another computer; omit it for local sessions.");
                }
                // The host-wide capability is not enough: a reused terminal item has no attributed GUI turns.
                var effectiveGui = existingItem.Surface == AgentSurface.Gui
                    || (existingItem.Surface is null
                        && existingItem.Kind == ProjectItemKind.Agent
                        && existingItem.Launch?.CollabDeliveryId is not null);
                var targetRemotes = ProjectLocation.IsOnRemoteHost(targetProject!) ? RemoteHosts : _remoteHostsFactory?.Invoke();
                if (!effectiveGui)
                {
                    return ToolError($"'{existingItem.Id}' on {targetRemotes?.HostName(targetHostId) ?? targetHostId} is a terminal session, so {string.Join(", ", request.RemoteGuarantees)} cannot be guaranteed there; delegate to a new GUI agent on that computer, or omit remote_guarantees.");
                }
                if (targetRemotes is null)
                {
                    return ToolError("Delegating to other computers is turned off in Octopus settings (Agents → collaboration).");
                }
                ICollabRemoteHost targetHost;
                try
                {
                    targetHost = await targetRemotes.ConnectAsync(targetHostId, ct).ConfigureAwait(false);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    return ToolError($"{targetRemotes.HostName(targetHostId)} cannot be reached right now ({e.Message}).");
                }
                if (CheckRemoteGuarantees(targetHost, targetRemotes.HostName(targetHostId), request.RemoteGuarantees) is { } guaranteeError)
                {
                    return ToolError(guaranteeError);
                }
            }
            if (targetProject is not null
                && existingItem.AgentId is { } directAgentId
                && _catalog.Find(directAgentId) is { } directDefinition
                && StoppedTerminalBridgeConflict(targetProject, existingItem, directDefinition) is { } directBridgeConflict)
            {
                return ToolError(directBridgeConflict);
            }
            AgentAccountRecord? existingAccount = null;
            if (!string.IsNullOrWhiteSpace(request.Account))
            {
                if (existingItem.AgentId is not { } existingAgentId || _catalog.Find(existingAgentId) is not { } existingDefinition)
                {
                    return ToolError("Account selection is unavailable for this existing session.");
                }
                var (account, error) = ResolveDelegationAccount(
                    existingDefinition,
                    request.Account,
                    existingItem.Launch?.AccountId);
                if (error is not null) return ToolError(error);
                existingAccount = account!;
                if (await ValidateExistingTargetAccountAsync(existingItem, existingAccount, ct).ConfigureAwait(false) is { } conflict)
                {
                    return ToolError(conflict);
                }
            }
            var title = request.Title ?? TruncateTitle(goal);
            var taskId = _ledger.NextId("task");
            var threadId = _ledger.NextId("t");
            var reusedDeliveryId = _ledger.NextId("dlv");
            var taskRecord = new CollabTaskRecord
            {
                TaskId = taskId,
                CallerItemId = callerItemId,
                TargetItemId = existingItem.Id,
                TargetAgentId = existingItem.AgentId ?? "terminal",
                Title = title,
                Goal = goal,
                DedupKey = botDedupKey,
                Isolation = CollabIsolationMode.Shared,
                ThreadId = threadId,
                DeliveryId = reusedDeliveryId,
                AccountId = existingAccount?.Id,
                Status = CollabTaskStatus.Running,
                LatestActivity = delegatedBotId is null ? "Dispatched to existing session" : "Dispatched to a new Bot chat",
            };
            lock (_ledger.Gate)
            {
                if (batchId is not null)
                {
                    if (ValidateBatchForDelegationLocked(callerItemId, batchId) is { } batchError)
                    {
                        return ToolError(batchError);
                    }
                    if (!_ledger.AddBatchMember(_ledger.FindBatch(batchId)!, new CollabBatchMember
                    {
                        TaskId = taskId,
                        SessionId = existingItem.Id,
                        ThreadId = threadId,
                        Stage = memberStage,
                    }))
                    {
                        return ToolError($"Could not add the task to batch '{batchId}'; delegate a new task.");
                    }
                }
                _ledger.Add(taskRecord);
                RecordDelegatedChildOwnershipLocked(callerItemId, taskId, callerActiveTurn, callerTerminalLinkId);
            }
            if (batchId is not null && !_ledger.Flush())
            {
                lock (_ledger.Gate)
                {
                    _ledger.RemoveTask(taskId);
                    _ledger.RemoveThread(threadId);
                }
                RaiseChanged(callerItemId);
                return ToolError($"Could not save the membership of batch '{batchId}'; nothing was delivered. Retry the delegation.");
            }
            (bool Succeeded, CollabThreadRecord? Thread, string? Error) sent;
            try
            {
                sent = await SendMessageInternalAsync(
                    callerItemId,
                    existingItem.Id,
                    CollabEnvelope.TaskBody(taskId, goal, request.ContextFiles),
                    threadId: threadId,
                    title: title,
                    expectReply: true,
                    maxTurnsOverride: null,
                    isDirectUserRelay: false,
                    taskId: taskId,
                    deliveryId: reusedDeliveryId,
                    ct: ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (delegatedBotId is not null)
                {
                    // A bridge exception after dispatch does not prove the prompt was never accepted.
                    newBotChat.Commit();
                    AbortTasksForTarget(existingItem.Id, "The first delivery outcome is uncertain; inspect the task chat before retrying.", failed: true, allOpenTasks: true, wakeCaller: false);
                    if (ex is OperationCanceledException)
                    {
                        throw;
                    }
                    return ToolError($"First delivery outcome is uncertain for task '{taskId}' (session_id '{existingItem.Id}'). Inspect the retained task chat via read_session before retrying.");
                }
                var rolledBack = false;
                lock (_ledger.Gate)
                {
                    if (_ledger.Tasks.TryGetValue(taskId, out var existing) && !existing.IsFinished)
                    {
                        _ledger.RemoveTask(taskId);
                        _ledger.RemoveThread(threadId);
                        rolledBack = true;
                    }
                }
                if (rolledBack && batchId is not null) _ledger.Flush();
                RaiseChanged(callerItemId);
                throw;
            }
            if (!sent.Succeeded)
            {
                var wasCancelled = false;
                var rolledBack = false;
                lock (_ledger.Gate)
                {
                    if (_ledger.Tasks.TryGetValue(taskId, out var existing) && existing.IsFinished)
                    {
                        wasCancelled = existing.Status == CollabTaskStatus.Cancelled;
                    }
                    else
                    {
                        rolledBack = true;
                    }
                    if (rolledBack || delegatedBotId is not null)
                    {
                        _ledger.RemoveTask(taskId);
                        _ledger.RemoveThread(threadId);
                        rolledBack = true;
                    }
                }
                if (rolledBack && batchId is not null) _ledger.Flush();
                RaiseChanged(callerItemId);
                return ToolError(wasCancelled
                    ? "Task was cancelled before delivery completed."
                    : (sent.Error ?? "Failed to deliver task to existing session."));
            }
            CollabTaskStatus currentStatus;
            lock (_ledger.Gate)
            {
                currentStatus = _ledger.Tasks.TryGetValue(taskId, out var current) ? current.Status : taskRecord.Status;
            }
            RaiseChangedForItems(CollabChangeKind.Topology, callerItemId, existingItem.Id);
            var existingResponse = new JsonObject
            {
                ["task_id"] = taskId,
                ["session_id"] = existingItem.Id,
                ["thread_id"] = sent.Thread?.ThreadId ?? threadId,
                ["delivery_id"] = reusedDeliveryId,
                ["reused_existing_session"] = delegatedBotId is null,
                ["status"] = currentStatus.ToString().ToLowerInvariant(),
                // Strict confinement is never substantiated here; this receipt is a best-effort delegation.
                ["isolation_enforced"] = false,
            };
            if (existingAccount is not null)
            {
                existingResponse["account_id"] = existingAccount.Id;
                existingResponse["account_label"] = existingAccount.Label;
            }
            if (batchId is not null) existingResponse["batch_id"] = batchId;
            if (request.RemoteGuarantees is { Count: > 0 } reusedGuarantees)
            {
                existingResponse["guarantees"] = new JsonArray([.. reusedGuarantees
                    .Select(g => g.Trim().ToLowerInvariant())
                    .Distinct(StringComparer.Ordinal)
                    .Select(g => (JsonNode)JsonValue.Create(g))]);
            }
            if (delegatedBotId is not null)
            {
                newBotChat.Commit();
                existingResponse["bot_id"] = delegatedBotId;
            }
            return ToolOk(existingResponse);
        }

        // Case 2: Spawn a new child agent session nested under callerItemId.
        var agentId = ResolveAgentAlias(target);
        if (agentId is null || _catalog.Find(agentId) is not { } definition)
        {
            return ToolError($"Unknown target session or agent '{target}'. Call list_peers to see valid session_ids and available agents.");
        }
        if (!string.IsNullOrWhiteSpace(request.Account) && definition.Accounts is null)
        {
            return ToolError($"Agent '{definition.Name}' does not support account selection.");
        }
        if (!string.IsNullOrWhiteSpace(request.Account) && _accounts is null)
        {
            return ToolError("Account selection is unavailable on this computer.");
        }

        if (request.ProjectId is { Length: > 0 } projectId)
        {
            var remoteProject = VisibleRemoteProjects().FirstOrDefault(p => p.Id == projectId);
            if (remoteProject is not null)
            {
                if (batchId is not null)
                {
                    return ToolError("batch_id is not supported for remote projects; delegate locally within the batch.");
                }
                if (!string.IsNullOrWhiteSpace(request.Account))
                {
                    return ToolError("Account selection applies to agents started on this computer; a remote project uses the remote host's accounts.");
                }
                return await DelegateToRemoteAsync(callerItemId, remoteProject, definition, request, callerActiveTurn, callerTerminalLinkId, ct).ConfigureAwait(false);
            }
            if (_index.FindProjectOf(callerItemId)?.Id != projectId)
            {
                return ToolError($"project_id '{projectId}' is neither a remote project from list_peers nor your own project.");
            }
        }
        if (request.RemoteGuarantees is { Count: > 0 })
        {
            return ToolError("'remote_guarantees' applies only to a delegate running on another computer; omit it for local work.");
        }

        var callerProject = _index.FindProjectOf(callerItemId);
        var callerItem = _index.FindItem(callerItemId);
        if (callerProject is null || callerItem is null)
        {
            return ToolError("Caller session project could not be resolved.");
        }
        if (!ProjectLocation.CanRunAgents(callerProject))
        {
            return ToolError("Agents cannot be spawned inside this remote/SSH project.");
        }

        CollabSourceSnapshotState? sourceSnapshot = null;
        if (sourceSnapshotId is not null)
        {
            sourceSnapshot = _sourceSnapshots?.Find(sourceSnapshotId);
            if (sourceSnapshot is null || !string.Equals(sourceSnapshot.OwnerItemId, callerItemId, StringComparison.Ordinal))
            {
                return ToolError(SourceSnapshotError("source_snapshot_unavailable", "The source snapshot id is unknown, released, owned by another caller, or belongs to a prior host run."));
            }
            if (!await ValidateSourceSnapshotAuthorityAsync(callerItemId, callerItem, callerProject, sourceSnapshotId, validateGitIdentity: true, ct).ConfigureAwait(false))
            {
                return ToolError(SourceSnapshotError("source_snapshot_unavailable", "The source snapshot belongs to a replaced caller bridge, terminal generation, or working tree; prepare a fresh snapshot for this source."));
            }
        }

        string? childPermission = null;
        AgentAccountRecord? selectedAccount = null;
        if (!string.IsNullOrWhiteSpace(request.Account))
        {
            var (account, error) = ResolveDelegationAccount(definition, request.Account);
            if (error is not null) return ToolError(error);
            selectedAccount = account!;
        }

        var isolation = ParseIsolation(request.Isolation) ?? collabCfg.DefaultIsolation;
        var isolationKey = IsolationToKey(isolation);
        var dedupKey = string.IsNullOrWhiteSpace(request.DedupKey) ? null : request.DedupKey.Trim();
        var trimmedGoal = goal.Trim();
        var requestedSurfaceForDedup = ParseSurface(request.Surface);
        var taskTitle = request.Title?.Trim();
        if (string.IsNullOrWhiteSpace(taskTitle))
        {
            taskTitle = $"{definition.Name} · {TruncateTitle(goal, 28)}";
        }
        var dedupSurface = AgentSurfaceResolver.Resolve(
            definition,
            _settings.Current.Agents,
            requestedSurfaceForDedup,
            acpAvailable: ProjectLocation.IsOnThisComputer(callerProject)
                && CanUseSandboxGui(callerProject, callerItem.WorkspaceId));
        childPermission = isolation == CollabIsolationMode.ReadOnly ? PermissionModes.Plan : requestedPermission;
        var dedupPermission = childPermission;

        // The effective title is the one initial creation would use, so a keyed retry matches on the same value.
        using var dedupAdmission = dedupKey is null
            ? null
            : await AcquireDedupAdmissionAsync(callerItemId, definition.Id, dedupKey, ct).ConfigureAwait(false);

        // The effective in-run route binds only after serialized admission, so a keyed retry queued behind the
        // original admission cannot carry a default/profile/backend snapshot read before it waited. Snapshot retries
        // still compare their full ordered admission identity below; the stripe is acquired once, never nested.
        var judgeAdmissionProfile = request.ExpectIndependentJudge ? _settings.Current.Agents.ProfileOf(definition.Id) : null;
        var effectiveJudgeBackendRef = !request.ExpectIndependentJudge
            ? null
            : selectedAccount is not null
                ? AgentBackendRefs.Account(selectedAccount.Id)
                : _backends?.ResolvePreferredBackendRef(definition, judgeAdmissionProfile!, callerProject);
        static string? NormalizeSelector(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        var requestedModel = NormalizeDelegationSelector(request.Model);
        var requestedEffort = NormalizeDelegationSelector(request.Effort);
        var effectiveJudgeModel = !request.ExpectIndependentJudge
            ? null
            : requestedModel
                ?? NormalizeSelector(judgeAdmissionProfile?.Model)
                ?? NormalizeSelector(_settings.Current.Agents.DefaultModel);
        var effectiveJudgeEffort = !request.ExpectIndependentJudge
            ? null
            : requestedEffort ?? NormalizeSelector(judgeAdmissionProfile?.Effort);
        var independentJudgeContextHash = request.ExpectIndependentJudge
            ? IndependentJudgeContextHash(
                trimmedGoal,
                taskTitle,
                request.ContextFiles,
                batchId,
                memberStage,
                sourceSnapshot,
                dedupSurface,
                dedupPermission,
                effectiveJudgeModel,
                effectiveJudgeEffort,
                selectedAccount?.Id,
                effectiveJudgeBackendRef,
                isolation)
            : null;
        IndependentJudgeHooksForTests?.OnLaunchInputsResolved?.Invoke();

        var taskIdNew = _ledger.NextId("task");
        var exactFeatureRetry = dedupKey is not null || sourceSnapshotId is not null || request.ExpectIndependentJudge;
        CollabTaskRecord? dup = null;
        if (dedupKey is not null || sourceSnapshotId is null)
        {
            lock (_ledger.Gate)
            {
                dup = _ledger.Tasks.Values.FirstOrDefault(t =>
                    !t.IsFinished
                    && t.CallerItemId == callerItemId
                    && string.Equals(t.TargetAgentId, definition.Id, StringComparison.OrdinalIgnoreCase)
                    && t.Isolation == isolation
                    && string.Equals(t.AccountId, selectedAccount?.Id, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(t.DedupKey, dedupKey, StringComparison.Ordinal)
                    && string.Equals(t.SourceSnapshotId, sourceSnapshotId, StringComparison.Ordinal)
                    && string.Equals(t.Goal.Trim(), trimmedGoal, StringComparison.Ordinal)
                    && (!exactFeatureRetry || t.ContextFiles.SequenceEqual(request.ContextFiles, StringComparer.Ordinal))
                    && (dedupKey is null
                        || (string.Equals(t.Title, taskTitle, StringComparison.Ordinal)
                            && string.Equals(t.BatchId, batchId, StringComparison.Ordinal)
                            && string.Equals(t.Stage, memberStage, StringComparison.Ordinal)))
                    && t.IndependentJudgeRequested == request.ExpectIndependentJudge
                    && (!request.ExpectIndependentJudge || string.Equals(t.IndependentJudgeContextHash, independentJudgeContextHash, StringComparison.Ordinal))
                    && (!exactFeatureRetry || DelegationConfigurationMatches(t, dedupSurface, dedupPermission, requestedModel, requestedEffort, compareModelEffort: !request.ExpectIndependentJudge)));
            }
        }
        if (dup is null && dedupKey is not null)
        {
            List<CollabTaskRecord> keyedJudgeConflicts;
            lock (_ledger.Gate)
            {
                keyedJudgeConflicts = [.. _ledger.Tasks.Values.Where(t =>
                    !t.IsFinished
                    && t.CallerItemId == callerItemId
                    && string.Equals(t.TargetAgentId, definition.Id, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(t.DedupKey, dedupKey, StringComparison.Ordinal)
                    && (t.IndependentJudgeRequested || request.ExpectIndependentJudge))];
            }
            if (keyedJudgeConflicts.Count > 0)
            {
                return request.ExpectIndependentJudge
                    ? ToolError(IndependentJudgeError("The dedup_key matches an existing delegation whose identity or independent-judge policy differs; the request was refused before reuse, startup, delivery, or batch membership changed."))
                    : ToolError(IndependentJudgeError("dedup_key matches an existing independent-judge delegation with a different policy; use a new dedup_key or wait for that task."));
            }
        }
        if (dup is not null
            && _index.FindItem(dup.TargetItemId) is { } dupItem
            && _index.FindProjectOf(dup.TargetItemId) is { } dupProject)
        {
            if (request.ExpectIndependentJudge)
            {
                if (!dup.IndependentJudgeRequested || string.IsNullOrWhiteSpace(dup.IndependentJudgeReceiptJson))
                {
                    return ToolError(IndependentJudgeError("The matching task was not admitted under the independent-judge guard; the request was refused before reuse, startup, delivery, or batch membership changed."));
                }
                if (batchId is not null)
                {
                    lock (_ledger.Gate)
                    {
                        if (ValidateBatchForDelegationLocked(callerItemId, batchId) is { } batchError)
                        {
                            return ToolError(batchError);
                        }
                        var owningBatch = _ledger.FindBatchForTask(dup.TaskId);
                        if (!string.Equals(owningBatch?.BatchId, batchId, StringComparison.Ordinal))
                        {
                            return ToolError(IndependentJudgeError("The matching independent judge is not already a member of this batch; joining it would be a new state change, so the keyed retry was refused."));
                        }
                    }
                }
                if (JsonNode.Parse(dup.IndependentJudgeReceiptJson) is not JsonObject classifiedReceipt)
                {
                    return ToolError(IndependentJudgeError("The original independent-judge classification is unavailable; the keyed retry was refused."));
                }
                if (classifiedReceipt["status"]?.GetValue<string>() != "planned")
                {
                    return ToolError(IndependentJudgeError("The original task was not admitted with verified vendor independence.", classifiedReceipt));
                }
                var judgeRetryResponse = new JsonObject
                {
                    ["task_id"] = dup.TaskId,
                    ["session_id"] = dup.TargetItemId,
                    ["thread_id"] = dup.ThreadId,
                    ["delivery_id"] = dup.DeliveryId,
                    ["agent_id"] = dup.TargetAgentId,
                    ["title"] = dup.Title,
                    ["status"] = dup.Status.ToString().ToLowerInvariant(),
                    ["deduplicated"] = true,
                    ["permission"] = dupItem.Launch?.Permission ?? "default",
                    ["isolation_enforced"] = false,
                    ["independent_judge"] = classifiedReceipt,
                    ["note"] = "An identical independent-judge task is already running; this is its original classified receipt, not a fresh judge or a new delivery.",
                };
                if (dup.SourceSnapshotId is not null)
                {
                    judgeRetryResponse["source_snapshot"] = new JsonObject
                    {
                        ["snapshot_id"] = dup.SourceSnapshotId,
                        ["fingerprint"] = dup.SourceSnapshotFingerprint,
                        ["head"] = dup.SourceSnapshotHead,
                    };
                }
                if (batchId is not null) judgeRetryResponse["batch_id"] = batchId;
                if (dup.AccountId is not null) judgeRetryResponse["account_id"] = dup.AccountId;
                return ToolOk(judgeRetryResponse);
            }
            // A stopped terminal would be launched again; the current bridge setting decides whether collaboration can
            // deliver its original prompt, for omitted selectors too.
            if (StoppedTerminalBridgeConflict(dupProject, dupItem, definition) is { } bridgeConflict)
            {
                return ToolError(bridgeConflict);
            }
            // A named retry must acknowledge and wake the child it actually reuses. Validate that child before any
            // prospective new-launch check, starting a stopped tab, or returning the ledger's account id.
            if (selectedAccount is not null
                && await ValidateExistingTargetAccountAsync(dupItem, selectedAccount, ct).ConfigureAwait(false) is { } dupConflict)
            {
                return ToolError(dupConflict);
            }
            var memberClaimed = false;
            var alreadyInBatch = false;
            if (batchId is not null)
            {
                lock (_ledger.Gate)
                {
                    if (ValidateBatchForDelegationLocked(callerItemId, batchId) is { } batchError)
                    {
                        return ToolError(batchError);
                    }
                    var owningBatch = _ledger.FindBatchForTask(dup.TaskId);
                    if (owningBatch is not null
                        && !string.Equals(owningBatch.BatchId, batchId, StringComparison.Ordinal))
                    {
                        return ToolError($"Task '{dup.TaskId}' already belongs to batch '{owningBatch.BatchId}'; delegate a new task for batch '{batchId}'.");
                    }
                    memberClaimed = _ledger.AddBatchMember(_ledger.FindBatch(batchId)!, new CollabBatchMember
                    {
                        TaskId = dup.TaskId,
                        SessionId = dup.TargetItemId,
                        ThreadId = dup.ThreadId,
                        Stage = memberStage,
                    });
                    alreadyInBatch = string.Equals(_ledger.FindBatchForTask(dup.TaskId)?.BatchId, batchId, StringComparison.Ordinal);
                }
                if (!memberClaimed && !alreadyInBatch)
                {
                    return ToolError($"Could not add task '{dup.TaskId}' to batch '{batchId}'; delegate a new task.");
                }
                if (!_ledger.Flush())
                {
                    if (memberClaimed) lock (_ledger.Gate) { _ledger.RemoveBatchMember(dup.TaskId); }
                    return ToolError($"Could not save the membership of batch '{batchId}'; nothing was delivered. Retry the delegation.");
                }
            }
            await InvokeOnUiAsync(() =>
            {
                var registry = _tabRegistryFactory?.Invoke();
                if (registry is null || registry.TryEnsureAgentGuiStartedHeadless(dupProject, dupItem))
                {
                    return;
                }
                var control = registry.GetOrCreate(dupProject, dupItem);
                if (control is AgentGui.AgentGuiTabView guiView)
                {
                    guiView.EnsureStarted();
                }
                else if (control is Terminals.TerminalTabView termView)
                {
                    termView.EnsureStarted(startWhenHidden: true);
                }
            }).ConfigureAwait(false);
            var dupResponse = new JsonObject
            {
                ["task_id"] = dup.TaskId,
                ["session_id"] = dup.TargetItemId,
                ["thread_id"] = dup.ThreadId,
                ["delivery_id"] = dup.DeliveryId,
                ["agent_id"] = dup.TargetAgentId,
                ["title"] = dup.Title,
                ["status"] = dup.Status.ToString().ToLowerInvariant(),
                ["deduplicated"] = true,
                ["isolation_enforced"] = false,
                ["note"] = "An identical task is already running on this agent; wait for it with await_events or cancel it with cancel_task before re-delegating.",
            };
            if (dup.SourceSnapshotId is not null)
            {
                dupResponse["source_snapshot"] = new JsonObject
                {
                    ["snapshot_id"] = dup.SourceSnapshotId,
                    ["fingerprint"] = dup.SourceSnapshotFingerprint,
                    ["head"] = dup.SourceSnapshotHead,
                };
            }
            if (batchId is not null) dupResponse["batch_id"] = batchId;
            if (dup.AccountId is not null)
            {
                dupResponse["account_id"] = dup.AccountId;
                var label = _accounts?.GetAccounts(definition)
                    .FirstOrDefault(a => string.Equals(a.Id, dup.AccountId, StringComparison.OrdinalIgnoreCase))?.Label;
                if (!string.IsNullOrWhiteSpace(label))
                {
                    dupResponse["account_label"] = label;
                }
            }
            return ToolOk(dupResponse);
        }

        // No duplicate: this request will create a child. A machine-wide keychain account is shared by every session;
        // switching it here would change other live tabs. This check runs after dedup so a named retry of the child
        // that is already running keeps working after the user switches the active account.
        if (selectedAccount is not null && definition.Accounts is { Mode: AccountModes.GlobalKeyring })
        {
            var active = _accounts!.GetActiveGlobalAccountId(definition.Id);
            if (!string.Equals(active, selectedAccount.Id, StringComparison.OrdinalIgnoreCase))
            {
                return ToolError($"Account '{selectedAccount.Id}' is a machine-wide keychain account for '{definition.Name}'. Delegating would change the active account used by other sessions; switch it in Settings first.");
            }
        }

        var requestedSurface = ParseSurface(request.Surface);
        var resolvedSurface = AgentSurfaceResolver.Resolve(
            definition,
            _settings.Current.Agents,
            requestedSurface,
            acpAvailable: ProjectLocation.IsOnThisComputer(callerProject)
                && CanUseSandboxGui(callerProject, callerItem.WorkspaceId));
        var targetCwd = AgentLaunchPaths.EffectiveWorkingDirectory(callerProject, callerItem.WorkingDirectory);

        // No duplicate: this request will create a child, so check the launch the resolved surface will build.
        if (selectedAccount is not null)
        {
            var profile = _settings.Current.Agents.ProfileOf(definition.Id);
            var launchForCheck = new AgentLaunchOptions
            {
                Model = requestedModel,
                Effort = requestedEffort,
                AccountId = selectedAccount.Id,
                BackendRef = effectiveJudgeBackendRef,
                BackendPinned = request.ExpectIndependentJudge,
                Permission = isolation == CollabIsolationMode.ReadOnly ? PermissionModes.Plan : requestedPermission,
            };
            var effectiveAccountId = EffectiveAccountId(definition, profile, callerProject, launchForCheck);
            if (!AccountIdsEqual(effectiveAccountId, selectedAccount.Id))
            {
                return ToolError(BackendAccountConflict(selectedAccount.Id, effectiveAccountId));
            }
            if (ColdLaunchAccountConflict(
                    definition,
                    profile,
                    selectedAccount,
                    WithAccountId(launchForCheck, effectiveAccountId),
                    callerProject,
                    resolvedSurface,
                    targetCwd,
                    relativeWorkingDirectoryKnown: isolation != CollabIsolationMode.Worktree,
                    selectedAccount.IsDefaultOrigin
                        ? await InheritedLaunchEnvironmentAsync(resolvedSurface, ct).ConfigureAwait(false)
                        : null) is { } launchConflict)
            {
                return ToolError(launchConflict);
            }
        }

        if (resolvedSurface == AgentSurface.Terminal && !collabCfg.EnableTerminalBridge)
        {
            return ToolError($"Agent '{definition.Name}' resolves to Terminal mode, but Terminal CLI collaboration bridge is disabled in settings.");
        }

        var threadIdNew = _ledger.NextId("t");
        var initialDeliveryId = _ledger.NextId("dlv");
        JsonObject? independentJudgeReceipt = null;
        IndependentJudgeExpectation? independentJudgeExpectation = null;
        string? independentJudgeBackendRef = null;
        if (request.ExpectIndependentJudge)
        {
            if (sourceSnapshot is null || isolation != CollabIsolationMode.ReadOnly || resolvedSurface != AgentSurface.Gui)
            {
                return ToolError(IndependentJudgeError("expect_independent_judge is valid only for a newly spawned local GUI read_only delegate with source_snapshot_id."));
            }
            var callerBridge = _sessions.Find(callerItemId);
            var parentLaunchEvidence = callerBridge?.LaunchedEvidence;
            var parentEvidence = parentLaunchEvidence is null
                ? new CollabVendorEvidence(null, "unknown", "unknown")
                : VendorEvidenceFor(_catalog.Find(callerItem.AgentId ?? ""), parentLaunchEvidence.BackendRef, parentLaunchEvidence);
            var judgeBackendRef = effectiveJudgeBackendRef;
            independentJudgeBackendRef = judgeBackendRef;
            var judgeEvidence = VendorEvidenceFor(definition, judgeBackendRef);
            independentJudgeReceipt = new JsonObject
            {
                ["requested"] = true,
                ["parent_vendor"] = parentEvidence.Vendor,
                ["parent_vendor_source"] = parentEvidence.Source,
                ["parent_backend_ref_kind"] = parentEvidence.BackendKind,
                ["judge_vendor"] = judgeEvidence.Vendor,
                ["judge_vendor_source"] = judgeEvidence.Source,
                ["judge_backend_ref_kind"] = judgeEvidence.BackendKind,
            };
            if (parentEvidence.Vendor is null)
            {
                independentJudgeReceipt["status"] = "refused";
                independentJudgeReceipt["reason"] = "parent_vendor_unknown";
                return ToolError(IndependentJudgeError("The caller has no verified model vendor. Start the caller with a backend whose vendor is known before requesting an independent judge.", independentJudgeReceipt));
            }
            else if (judgeEvidence.Vendor is null)
            {
                independentJudgeReceipt["status"] = "refused";
                independentJudgeReceipt["reason"] = "judge_vendor_unknown";
                var guidance = AgentBackendRefs.TryParseProvider(judgeBackendRef, out var providerId)
                    && Octopus.Agents.Providers.CoWorkProviderIds.IsCoWorkProvider(providerId)
                    ? "CoWork can route to multiple vendors. A wire protocol cannot establish the vendor. Choose a route with verified vendor metadata, or explicitly select the judge's native account with 'account' if available."
                    : "Configure explicit provider ModelVendor metadata or choose a judge whose vendor is known.";
                return ToolError(IndependentJudgeError($"The selected judge backend has no explicit verified vendor metadata, so it cannot be proven independent of this known-vendor parent. {guidance}", independentJudgeReceipt));
            }
            else if (string.Equals(parentEvidence.Vendor, judgeEvidence.Vendor, StringComparison.Ordinal))
            {
                independentJudgeReceipt["status"] = "refused";
                independentJudgeReceipt["reason"] = "same_vendor";
                return ToolError(IndependentJudgeError($"The selected judge resolves to vendor '{judgeEvidence.Vendor}', the same vendor as the parent. Choose a different-vendor judge; Octopus will not silently weaken this boundary.", independentJudgeReceipt));
            }
            else
            {
                independentJudgeReceipt["status"] = "planned";
                independentJudgeReceipt["confirmation"] = "pending_first_prompt";
                independentJudgeExpectation = new IndependentJudgeExpectation(
                    parentEvidence.Vendor,
                    parentEvidence.Source,
                    parentEvidence.BackendKind,
                    judgeEvidence.Vendor,
                    judgeEvidence.Source,
                    judgeEvidence.BackendKind,
                    judgeBackendRef,
                    taskIdNew,
                    threadIdNew,
                    initialDeliveryId);
            }
        }

        // Avoid allocating a worktree for a batch that already rejects admission.
        if (batchId is not null)
        {
            lock (_ledger.Gate)
            {
                if (ValidateBatchForDelegationLocked(callerItemId, batchId) is { } batchError)
                {
                    return ToolError(batchError);
                }
            }
        }

        // Resolve the workspace & optional Git Worktree isolation.
        var targetWorkspaceId = callerItem.WorkspaceId;
        string? worktreeBranch = null;
        string? worktreeNote = null;
        ProjectWorkspace? ownedPartialWorkspace = null;
        IWorkspaceManager? ownedPartialWorkspaceManager = null;
        OwnedWorkspaceIdentity? ownedPartialIdentity = null;

        async Task<string> RemoveOwnedPartialWorkspaceAsync()
        {
            const string retainedUnproven = "retained_unproven";
            var ownershipGit = GitForOwnershipChecks();
            if (ownedPartialWorkspace is null || ownedPartialWorkspaceManager is null) return "not_created";
            if (ownedPartialIdentity is null || ownershipGit is null) return retainedUnproven;
            var identity = ownedPartialIdentity;
            var current = callerProject.Workspaces.FirstOrDefault(workspace => workspace.Id == identity.WorkspaceId);
            if (!ReferenceEquals(current, ownedPartialWorkspace)
                || !current.IsDelegated
                || !string.Equals(current.Path, identity.Path, StringComparison.Ordinal)
                || !string.Equals(current.Branch, identity.Branch, StringComparison.Ordinal)
                || !string.Equals(current.InitialHead, identity.InitialHead, StringComparison.Ordinal)
                || callerProject.Items.Any(item => string.Equals(item.WorkspaceId, current.Id, StringComparison.Ordinal)))
            {
                return retainedUnproven;
            }
            string? patchProbeDirectory = null;
            try
            {
                if (!Directory.Exists(identity.Path)) return retainedUnproven;
                var repoRoot = await ownershipGit.FindRepositoryRootAsync(callerProject.Path, CancellationToken.None).ConfigureAwait(false);
                if (repoRoot is null) return retainedUnproven;
                var worktrees = await ownershipGit.GetWorktreesAsync(repoRoot, CancellationToken.None).ConfigureAwait(false);
                var match = worktrees.FirstOrDefault(worktree =>
                    !worktree.IsMain && !worktree.IsBare && !worktree.IsPrunable && SameFilesystemPath(worktree.Path, identity.Path));
                if (match is null
                    || !string.Equals(match.Branch, identity.Branch, StringComparison.Ordinal)
                    || !string.Equals(match.Head, identity.InitialHead, StringComparison.OrdinalIgnoreCase))
                {
                    return retainedUnproven;
                }
                var currentIdentity = await ownershipGit.GetGitDirectoriesUncachedAsync(identity.Path, CancellationToken.None).ConfigureAwait(false);
                if (currentIdentity is null
                    || !SameFilesystemPath(currentIdentity.GitDirectory, identity.GitDirectory)
                    || !SameFilesystemPath(currentIdentity.CommonDirectory, identity.CommonDirectory))
                {
                    return retainedUnproven;
                }
                var status = await ownershipGit.GetStatusAsync(identity.Path, CancellationToken.None).ConfigureAwait(false);
                if (status is null) return retainedUnproven;
                if (status.Changes.Count != 0)
                {
                    if (sourceSnapshot?.SourceIndexEntriesNul is not { } expectedIndex) return retainedUnproven;
                    var currentIndex = await ownershipGit.ListIndexEntriesNulAsync(identity.Path, CancellationToken.None).ConfigureAwait(false);
                    if (!string.Equals(currentIndex, expectedIndex, StringComparison.Ordinal)) return retainedUnproven;

                    patchProbeDirectory = Directory.CreateTempSubdirectory("octopus-partial-patch-probe-").FullName;
                    var stagedProbe = Path.Combine(patchProbeDirectory, "staged.patch");
                    var unstagedProbe = Path.Combine(patchProbeDirectory, "unstaged.patch");
                    var stagedResult = await ownershipGit.WriteWorktreePatchAsync(identity.Path, stagedProbe, staged: true, CancellationToken.None).ConfigureAwait(false);
                    var unstagedResult = await ownershipGit.WriteWorktreePatchAsync(identity.Path, unstagedProbe, staged: false, CancellationToken.None).ConfigureAwait(false);
                    if (!stagedResult.Succeeded || !unstagedResult.Succeeded) return retainedUnproven;
                    var stagedSha = await HashFileSha256Async(stagedProbe, CancellationToken.None).ConfigureAwait(false);
                    var unstagedSha = await HashFileSha256Async(unstagedProbe, CancellationToken.None).ConfigureAwait(false);
                    if (!string.Equals(stagedSha, sourceSnapshot.Info.StagedPatchSha256, StringComparison.Ordinal)
                        || !string.Equals(unstagedSha, sourceSnapshot.Info.UnstagedPatchSha256, StringComparison.Ordinal))
                    {
                        return retainedUnproven;
                    }

                    foreach (var change in status.Changes.Where(change => change.Kind == GitChangeKind.Untracked))
                    {
                        var relative = change.Path.Replace('\\', '/');
                        var snapshotEntry = sourceSnapshot.Entries.FirstOrDefault(entry => string.Equals(entry.RelativePath, relative, StringComparison.Ordinal));
                        if (snapshotEntry is null || change.IsDirectory) return retainedUnproven;
                        var fullPath = Path.Combine(identity.Path, relative.Replace('/', Path.DirectorySeparatorChar));
                        var file = new FileInfo(fullPath);
                        if (!file.Exists || file.LinkTarget is not null || (file.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0) return retainedUnproven;
                        var sha = await HashFileSha256Async(fullPath, CancellationToken.None).ConfigureAwait(false);
                        if (!string.Equals(sha, snapshotEntry.Sha256, StringComparison.Ordinal)) return retainedUnproven;
                    }
                }
                var ignoredContent = await ContainsIgnoredFilesystemEntryAsync(ownershipGit, identity.Path, CancellationToken.None).ConfigureAwait(false);
                if (ignoredContent is true) return "retained_independent_content";
                if (ignoredContent is null) return retainedUnproven;
                var removal = await ownedPartialWorkspaceManager.RemoveWorkspaceAsync(callerProject, current, force: false, cancellationToken: CancellationToken.None).ConfigureAwait(false);
                return removal.Succeeded ? "removed" : "retained_removal_failed";
            }
            catch
            {
                // Cleanup is best-effort; retaining an unproven delegated partial worktree is safer than touching user work.
                return retainedUnproven;
            }
            finally
            {
                if (patchProbeDirectory is not null)
                {
                    try { Directory.Delete(patchProbeDirectory, recursive: true); } catch { }
                }
            }
        }

        if (isolation == CollabIsolationMode.Worktree || (sourceSnapshot is not null && isolation == CollabIsolationMode.ReadOnly))
        {
            var wm = _workspaceManagerFactory?.Invoke();
            if (wm is not null)
            {
                var branchSuffix = $"{definition.Id}-{taskIdNew[^4..]}";
                var branchName = $"collab/{branchSuffix}";
                try
                {
                    var wtResult = await wm.CreateAsync(
                        callerProject,
                        new CreateWorkspaceRequest(
                            CreateBranch: true,
                            BranchName: branchName,
                            BaseRef: sourceSnapshot?.Info.Head,
                            IsRemoteBranch: false,
                            Task: null,
                            InjectTaskPrompt: false,
                            AfterCreate: WorkspaceAfterCreate.None),
                        ct).ConfigureAwait(false);
                    if (wtResult.Succeeded && wtResult.Workspace is { } ws)
                    {
                        targetWorkspaceId = ws.Id;
                        targetCwd = ws.Path;
                        worktreeBranch = ws.Branch;
                        ownedPartialWorkspace = ws;
                        ownedPartialWorkspaceManager = wm;
                        // Mark at creation: even if the settle audit never runs (restart, git failure), scheduled
                        // cleanup must keep unmerged or unresolved work in a delegated worktree.
                        await InvokeOnUiAsync(() =>
                        {
                            if (ws.IsDelegated) return;
                            ws.IsDelegated = true;
                            _projects.UpdateWorkspace(callerProject, ws);
                        }).ConfigureAwait(false);
                        if (GitForOwnershipChecks() is { } ownershipGit)
                        {
                            var creationGit = await ownershipGit.GetGitDirectoriesUncachedAsync(ws.Path, ct).ConfigureAwait(false);
                            var creationHead = ws.InitialHead ?? await ownershipGit.GetHeadHashAsync(ws.Path, ct).ConfigureAwait(false);
                            if (creationGit is not null && !string.IsNullOrWhiteSpace(creationHead))
                            {
                                ownedPartialIdentity = new OwnedWorkspaceIdentity(
                                    ws.Id,
                                    Path.GetFullPath(ws.Path),
                                    ws.Branch,
                                    creationHead,
                                    Path.GetFullPath(creationGit.GitDirectory),
                                    Path.GetFullPath(creationGit.CommonDirectory));
                            }
                        }
                        if (sourceSnapshot is not null)
                        {
                            var materialized = await _sourceSnapshots!.MaterializeAsync(sourceSnapshot.Info.SnapshotId, targetCwd, ct).ConfigureAwait(false);
                            if (!materialized.Succeeded)
                            {
                                var cleanupOutcome = await RemoveOwnedPartialWorkspaceAsync().ConfigureAwait(false);
                                return ToolError(SourceSnapshotError(
                                    materialized.ErrorKind ?? "source_snapshot_mismatch",
                                    materialized.Error ?? "The pinned source snapshot could not be materialized in the delegate worktree.",
                                    cleanupOutcome));
                            }
                        }
                    }
                    else if (sourceSnapshot is not null)
                    {
                        return ToolError(SourceSnapshotError(
                            "source_snapshot_unavailable",
                            $"Could not create the independent worktree required for the pinned source snapshot: {wtResult.Error ?? "not a git repo"}. No shared fallback was used."));
                    }
                    else
                    {
                        worktreeNote = $"Worktree unavailable ({wtResult.Error ?? "not a git repo"}); fell back to shared workspace.";
                        isolation = CollabIsolationMode.Shared;
                        isolationKey = IsolationToKey(isolation);
                    }
                }
                catch (Exception ex)
                {
                    var cleanupOutcome = await RemoveOwnedPartialWorkspaceAsync().ConfigureAwait(false);
                    if (sourceSnapshot is not null)
                    {
                        return ToolError(SourceSnapshotError(
                            "source_snapshot_unavailable",
                            $"Worktree creation failed before the delegate prompt ({ex.Message}). No shared fallback was used.",
                            cleanupOutcome));
                    }
                    worktreeNote = $"Worktree creation failed ({ex.Message}); fell back to shared workspace.";
                    isolation = CollabIsolationMode.Shared;
                    isolationKey = IsolationToKey(isolation);
                }
            }
            else if (sourceSnapshot is not null)
            {
                return ToolError(SourceSnapshotError("source_snapshot_unavailable", "WorkspaceManager is unavailable, so the pinned source snapshot cannot be materialized."));
            }
            else
            {
                worktreeNote = "WorkspaceManager unavailable; fell back to shared workspace.";
                isolation = CollabIsolationMode.Shared;
                isolationKey = IsolationToKey(isolation);
            }
        }

        if (ct.IsCancellationRequested)
        {
            var cleanupOutcome = await RemoveOwnedPartialWorkspaceAsync().ConfigureAwait(false);
            return ToolError(new JsonObject
            {
                ["error"] = "delegation_cancelled",
                ["message"] = "The delegation was cancelled before its task, child session, or first prompt was admitted; no partial child state was committed.",
                ["partial_worktree_cleanup"] = cleanupOutcome,
            }.ToJsonString());
        }

        if (sourceSnapshot is not null
            && !await ValidateSourceSnapshotAuthorityAsync(callerItemId, callerItem, callerProject, sourceSnapshot.Info.SnapshotId, validateGitIdentity: true, ct).ConfigureAwait(false))
        {
            var cleanupOutcome = await RemoveOwnedPartialWorkspaceAsync().ConfigureAwait(false);
            return ToolError(SourceSnapshotError(
                "source_snapshot_unavailable",
                "The source snapshot caller bridge, terminal generation, or working tree changed before admission; no child session or first prompt was published.",
                cleanupOutcome));
        }

        var callerLabel = FormatCallerLabel(callerItem);
        var contextFiles = request.ContextFiles;
        var initialPrompt = CollabEnvelope.Delegation(
            taskIdNew, threadIdNew, callerLabel, goal, contextFiles,
            worktreeBranch: worktreeBranch, readOnly: isolation == CollabIsolationMode.ReadOnly,
            deliveryId: initialDeliveryId);

        var childItem = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = definition.Id,
            Title = taskTitle,
            Surface = resolvedSurface,
            WorkspaceId = targetWorkspaceId,
            WorkingDirectory = targetCwd,
            ParentItemId = callerItemId,
            CollabIsolation = isolationKey,
            Launch = new AgentLaunchOptions
            {
                // A pinned judge launches exactly what admission resolved and hashed: the effective selectors are
                // materialized so a default drifting between admission and construction cannot change what launches.
                Model = request.ExpectIndependentJudge ? effectiveJudgeModel : requestedModel,
                Effort = request.ExpectIndependentJudge ? effectiveJudgeEffort : requestedEffort,
                AccountId = selectedAccount?.Id,
                BackendRef = independentJudgeBackendRef,
                ModelPinned = request.ExpectIndependentJudge,
                EffortPinned = request.ExpectIndependentJudge,
                BackendPinned = request.ExpectIndependentJudge,
                Permission = childPermission,
                Surface = resolvedSurface,
                Prompt = initialPrompt,
                CollabThreadId = threadIdNew,
                CollabTaskId = taskIdNew,
                CollabDeliveryId = initialDeliveryId,
            },
        };

        var thread = new CollabThreadRecord
        {
            ThreadId = threadIdNew,
            Title = taskTitle,
            InitiatorItemId = callerItemId,
            ParticipantItemIds = [callerItemId, childItem.Id],
            Hops = 1,
            MaxHops = _policy.DefaultMaxHops,
            Messages =
            [
                new CollabMessageRecord
                {
                    MessageId = _ledger.NextId("msg"),
                    ThreadId = threadIdNew,
                    FromItemId = callerItemId,
                    FromLabel = callerLabel,
                    FromAgentId = callerItem.AgentId,
                    ToItemId = childItem.Id,
                    ToLabel = taskTitle,
                    Round = 1,
                    Text = goal,
                },
            ],
        };

        string? artifactWorkspacePath = null;
        ProjectWorkspace? artifactWorkspace = null;
        FileSystemObjectIdentity? artifactWorkspaceIdentity = null;
        if (worktreeBranch is not null && ownedPartialWorkspace is not null)
        {
            artifactWorkspacePath = ResolveDirectoryIdentity(targetCwd);
            if (artifactWorkspacePath is not null
                && OwnedDirectoryReader.TryOpen(artifactWorkspacePath, out var artifactProbe, out _)
                && artifactProbe is not null)
            {
                artifactWorkspace = ownedPartialWorkspace;
                artifactWorkspaceIdentity = artifactProbe.Identity;
                artifactProbe.Dispose();
            }
        }

        var record = new CollabTaskRecord
        {
            TaskId = taskIdNew,
            CallerItemId = callerItemId,
            TargetItemId = childItem.Id,
            TargetAgentId = definition.Id,
            Title = taskTitle,
            Goal = goal,
            Isolation = isolation,
            WorktreeBranch = worktreeBranch,
            WorktreePath = worktreeBranch is not null ? targetCwd : null,
            WorkspaceId = worktreeBranch is not null ? targetWorkspaceId : null,
            ArtifactWorkspacePath = artifactWorkspacePath,
            ArtifactWorkspace = artifactWorkspace,
            ArtifactWorkspaceId = artifactWorkspace?.Id,
            ArtifactWorkspaceBranch = artifactWorkspace?.Branch,
            ArtifactWorkspaceIdentity = artifactWorkspaceIdentity,
            IndependentJudgeRequested = request.ExpectIndependentJudge,
            IndependentJudgeReceiptJson = independentJudgeReceipt?.ToJsonString(),
            IndependentJudgeContextHash = independentJudgeContextHash,
            ThreadId = threadIdNew,
            DeliveryId = initialDeliveryId,
            AccountId = selectedAccount?.Id,
            SourceSnapshotId = sourceSnapshot?.Info.SnapshotId,
            SourceSnapshotFingerprint = sourceSnapshot?.Info.Fingerprint,
            SourceSnapshotHead = sourceSnapshot?.Info.Head,
            ContextFiles = request.ContextFiles.ToList(),
            DedupKey = dedupKey,
            BatchId = batchId,
            Stage = memberStage,
            Status = CollabTaskStatus.Running,
            LatestActivity = $"Starting {definition.Name} ({resolvedSurface})",
        };

        PendingExpectation? initialPending = null;
        string? admissionError = null;
        lock (_ledger.Gate)
        {
            if (batchId is not null)
            {
                admissionError = ValidateBatchForDelegationLocked(callerItemId, batchId);
                if (admissionError is null
                    && !_ledger.AddBatchMember(_ledger.FindBatch(batchId)!, new CollabBatchMember
                    {
                        TaskId = taskIdNew,
                        SessionId = childItem.Id,
                        ThreadId = threadIdNew,
                        Stage = memberStage,
                    }))
                {
                    admissionError = $"Could not add the task to batch '{batchId}'; delegate a new task.";
                }
            }
            if (admissionError is null)
            {
                _ledger.Add(thread);
                _ledger.Add(record);
                RecordDelegatedChildOwnershipLocked(callerItemId, taskIdNew, callerActiveTurn, callerTerminalLinkId);
                initialPending = new PendingExpectation(
                    callerItemId,
                    taskIdNew,
                    threadIdNew,
                    DateTimeOffset.UtcNow,
                    deliveryId: initialDeliveryId)
                {
                    Accepted = true,
                    AcceptedSeq = _ledger.RecordAcceptedDelivery(childItem.Id, threadIdNew),
                    AcceptedThreadRevision = _ledger.GetThreadTurnRevision(threadIdNew),
                };
                _ledger.EnqueuePending(childItem.Id, initialPending);
                _ledger.SetTaskOwnerDelivery(taskIdNew, initialDeliveryId);
            }
        }
        if (initialPending is not null && batchId is not null && !_ledger.Flush())
        {
            lock (_ledger.Gate)
            {
                _ledger.RemovePending(childItem.Id, initialPending);
                _ledger.RemoveTask(taskIdNew);
                _ledger.RemoveThread(threadIdNew);
            }
            RaiseChanged(callerItemId);
            admissionError = $"Could not save the membership of batch '{batchId}'; nothing was delivered. Retry the delegation.";
        }
        if (admissionError is not null)
        {
            var cleanup = await RemoveOwnedPartialWorkspaceAsync().ConfigureAwait(false);
            return ToolError(cleanup == "not_created" ? admissionError : $"{admissionError} Partial worktree cleanup: {cleanup}.");
        }

        if (independentJudgeExpectation is not null)
        {
            lock (_snapshotAuthorityGate)
            {
                _independentJudgeExpectations[childItem.Id] = independentJudgeExpectation;
            }
        }

        // Mount the spawned agent underneath its parent in the sidebar and start its session behind the scenes.
        await InvokeOnUiAsync(() =>
        {
            _projects.AddItem(callerProject, childItem, activate: false);
            var registry = _tabRegistryFactory?.Invoke();
            if (registry is null || registry.TryEnsureAgentGuiStartedHeadless(callerProject, childItem))
            {
                return;
            }
            var control = registry.GetOrCreate(callerProject, childItem);
            if (control is AgentGui.AgentGuiTabView guiView)
            {
                guiView.EnsureStarted();
            }
            else if (control is Terminals.TerminalTabView termView)
            {
                termView.EnsureStarted(startWhenHidden: true);
            }
        }).ConfigureAwait(false);

        RaiseChangedForItems(CollabChangeKind.Topology, callerItemId, childItem.Id);

        var response = new JsonObject
        {
            ["task_id"] = taskIdNew,
            ["session_id"] = childItem.Id,
            ["thread_id"] = threadIdNew,
            ["delivery_id"] = initialDeliveryId,
            ["agent_id"] = definition.Id,
            ["title"] = taskTitle,
            ["surface"] = resolvedSurface == AgentSurface.Gui ? "gui" : "terminal",
            ["isolation"] = isolationKey,
            ["permission"] = childPermission ?? "default",
            ["permission_mode"] = childPermission ?? "default",
            ["working_directory"] = targetCwd,
            ["status"] = "running",
            // Spawned worktree/read_only/shared work is best-effort; strict confinement is refused before this point.
            ["isolation_enforced"] = false,
        };
        if (sourceSnapshot is not null)
        {
            response["source_snapshot"] = new JsonObject
            {
                ["snapshot_id"] = sourceSnapshot.Info.SnapshotId,
                ["fingerprint"] = sourceSnapshot.Info.Fingerprint,
                ["head"] = sourceSnapshot.Info.Head,
                ["staged_patch_sha256"] = sourceSnapshot.Info.StagedPatchSha256,
                ["unstaged_patch_sha256"] = sourceSnapshot.Info.UnstagedPatchSha256,
                ["untracked_file_count"] = sourceSnapshot.Info.UntrackedFileCount,
                ["include_uncommitted"] = sourceSnapshot.Info.IncludeUncommitted,
                ["materialized"] = true,
                ["read_only_enforcement"] = "worktree_copy_with_agent_plan_mode",
            };
        }
        if (independentJudgeReceipt is not null) response["independent_judge"] = independentJudgeReceipt;
        if (worktreeBranch is not null)
        {
            response["worktree_branch"] = worktreeBranch;
            if (targetWorkspaceId is not null) response["workspace_id"] = targetWorkspaceId;
        }
        if (worktreeNote is not null) response["note"] = worktreeNote;
        if (batchId is not null) response["batch_id"] = batchId;
        if (selectedAccount is not null)
        {
            response["account_id"] = selectedAccount.Id;
            response["account_label"] = selectedAccount.Label;
        }
        return ToolOk(response);
    }

    /// <summary>Validates the launched backend of an expected independent judge immediately before its first prompt.</summary>
    public string? ValidateIndependentJudgeLaunch(string itemId, CollabLaunchEvidence? actualEvidence, ICollabSessionBridge? bridge = null)
    {
        IndependentJudgeExpectation? expectation;
        lock (_snapshotAuthorityGate)
        {
            if (!_independentJudgeExpectations.TryGetValue(itemId, out expectation)) return null;
        }
        if (ValidateIndependentJudgeEvidence(expectation, actualEvidence) is { } violation)
        {
            RejectIndependentJudgeExpectation(itemId, violation);
            return violation;
        }
        // Evidence and authority must come from one registration: the bridge that presented the launch evidence
        // is pinned, and it is valid only while it is the exact instance still registered for this item. A lookup
        // independent of the evidence source could pin one instance while the generation belongs to another,
        // whose counters are instance-local.
        var registered = _sessions.Find(itemId);
        if (bridge is null || !ReferenceEquals(registered, bridge))
        {
            const string registrationViolation =
                "The launched judge session is not the session registered for its item; first-delivery confirmation cannot be correlated.";
            RejectIndependentJudgeExpectation(itemId, registrationViolation);
            return registrationViolation;
        }
        lock (_snapshotAuthorityGate)
        {
            if (!_independentJudgeExpectations.TryGetValue(itemId, out var current) || !ReferenceEquals(current, expectation)
                || current.ConfirmationState == JudgeConfirmationState.Failed)
            {
                return "The independent-judge confirmation is no longer active for this delivery.";
            }
            expectation.LaunchValidated = true;
            expectation.ValidatedGeneration = actualEvidence!.Generation;
            expectation.ValidatedBridge = bridge;
            expectation.ValidatedRuntimeSessionId = actualEvidence.RuntimeSessionId;
            // A validation pin belongs to exactly one launch generation: any earlier write-capture is void here.
            expectation.ConfirmationState = JudgeConfirmationState.AwaitingWrite;
            expectation.ConfirmationClaim++;
        }
        return null;
    }

    /// <summary>Captures the immutable authority tuple after validation for one prompt write.</summary>
    private bool HasUnresolvedIndependentJudgeEvidence(string itemId, string? deliveryId, string? threadId, string? taskId)
    {
        lock (_snapshotAuthorityGate)
        {
            return _independentJudgeExpectations.TryGetValue(itemId, out var expectation)
                && !expectation.ConfirmationPublished
                && (deliveryId is null || string.Equals(expectation.DeliveryId, deliveryId, StringComparison.Ordinal))
                && (threadId is null || string.Equals(expectation.ThreadId, threadId, StringComparison.Ordinal))
                && (taskId is null || string.Equals(expectation.TaskId, taskId, StringComparison.Ordinal));
        }
    }

    private async Task<string?> WaitForIndependentJudgeReportAsync(
        string itemId, string threadId, string? deliveryId, CancellationToken ct)
    {
        Task<bool>? outcome = null;
        lock (_snapshotAuthorityGate)
        {
            if (_independentJudgeExpectations.TryGetValue(itemId, out var expectation)
                && string.Equals(expectation.ThreadId, threadId, StringComparison.Ordinal)
                && (deliveryId is null || string.Equals(expectation.DeliveryId, deliveryId, StringComparison.Ordinal)))
            {
                outcome = expectation.ConfirmationOutcome.Task;
            }
        }
        if (outcome is null)
        {
            // A restarted or retired judge can have a task receipt but no active confirmation producer.
            lock (_ledger.Gate)
            {
                var judge = _ledger.Tasks.Values.FirstOrDefault(t => t.IndependentJudgeRequested
                    && t.TargetItemId == itemId && t.ThreadId == threadId);
                return judge is null || HasDurableIndependentJudgeEvidenceLocked(judge.TaskId, itemId)
                    ? null
                    : "No durable independent-judge confirmation exists for this task; this final report was not recorded.";
            }
        }
        try
        {
            return await outcome.WaitAsync(JudgeConfirmationTimeout, ct).ConfigureAwait(false)
                ? null
                : "The independent-judge confirmation failed; this final report was not recorded.";
        }
        catch (TimeoutException)
        {
            return "Independent-judge confirmation is still pending; this final report was not recorded. Retry with the same idempotency key once confirmation is available.";
        }
    }

    private bool HasDurableIndependentJudgeEvidenceLocked(string taskId, string itemId)
    {
        if (_ledger.Tasks.TryGetValue(taskId, out var task)
            && string.Equals(task.TargetItemId, itemId, StringComparison.Ordinal)
            && task.IndependentJudgeConfirmed
            && (string.IsNullOrWhiteSpace(task.IndependentJudgeConfirmationEventId)
                || !_ledger.IsEventPublicationDeferred(task.IndependentJudgeConfirmationEventId)))
        {
            return true;
        }
        return _ledger.Inbox.Any(e => e.Kind == "independent_judge_confirmed" && e.TaskId == taskId
            && e.ActorItemId == itemId && !_ledger.IsEventPublicationDeferred(e.EventId));
    }

    public IndependentJudgeWriteAuthority? CaptureIndependentJudgeWriteAuthority(string itemId, ICollabSessionBridge bridge)
    {
        lock (_snapshotAuthorityGate)
        {
            if (!_independentJudgeExpectations.TryGetValue(itemId, out var expectation)
                || !expectation.LaunchValidated
                || expectation.ConfirmationPublished
                || !ReferenceEquals(expectation.ValidatedBridge, bridge)
                || !ReferenceEquals(_sessions.Find(itemId), bridge)
                || expectation.ValidatedGeneration is not { } generation
                || bridge.CurrentSessionGeneration != generation)
            {
                return null;
            }
            return new IndependentJudgeWriteAuthority(bridge, generation, expectation.ValidatedRuntimeSessionId, expectation.ConfirmationClaim);
        }
    }

    private static string? ValidateIndependentJudgeEvidence(IndependentJudgeExpectation expectation, CollabLaunchEvidence? actualEvidence)
    {
        var actualBackendRef = actualEvidence?.BackendRef;
        if (!string.Equals(expectation.PlannedBackendRef, actualBackendRef, StringComparison.Ordinal))
        {
            return $"The launched judge backend '{actualBackendRef ?? "unknown"}' is not the dispatch-pinned backend '{expectation.PlannedBackendRef ?? "unknown"}'.";
        }
        var actualVendor = NormalizeModelVendor(actualEvidence?.ModelVendor);
        if (actualVendor is null)
        {
            return "The launched judge backend has unknown vendor evidence, so the independent-judge boundary cannot be proven.";
        }
        if (!string.Equals(actualVendor, expectation.ExpectedJudgeVendor, StringComparison.Ordinal))
        {
            return $"The launched judge vendor '{actualVendor}' is not the dispatch-planned vendor '{expectation.ExpectedJudgeVendor}'.";
        }
        if (string.Equals(actualVendor, expectation.ParentVendor, StringComparison.Ordinal))
        {
            return $"The launched judge backend resolves to vendor '{actualVendor}', the same vendor as the parent.";
        }
        if (actualEvidence?.Generation is null)
        {
            return "The launched judge session generation is unknown, so first-delivery confirmation cannot be correlated.";
        }
        return null;
    }

    private void RejectIndependentJudgeExpectation(string itemId, string message)
    {
        IndependentJudgeExpectation? expectation = null;
        lock (_snapshotAuthorityGate)
        {
            if (_independentJudgeExpectations.Remove(itemId, out var removed))
            {
                expectation = removed;
                _judgeHeldCompletions.Remove(removed.TaskId);
            }
        }
        if (expectation is not null)
        {
            FailIndependentJudgeExpectationDirectly(itemId, expectation, message);
        }
        else
        {
            lock (_ledger.Gate)
            {
                var task = _ledger.Tasks.Values.FirstOrDefault(t => string.Equals(t.TargetItemId, itemId, StringComparison.Ordinal) && !t.IsFinished);
                if (task is not null && !task.IsFinished)
                {
                    _ledger.SetTaskStatus(task, CollabTaskStatus.Failed, "Failed", message);
                }
            }
        }
        _ledger.SignalWaiters();
        RaiseChanged(itemId);
    }

    private bool TryConfirmIndependentJudgeFirstDelivery(string itemId, CollabTurnRef turn, ICollabSessionBridge? bridge)
    {
        // Claim time is only a guard: confirmation evidence is published exclusively by
        // ConfirmIndependentJudgePromptWritten after the prompt write completes and persists.
        IndependentJudgeExpectation? expectation;
        lock (_snapshotAuthorityGate)
        {
            if (!_independentJudgeExpectations.TryGetValue(itemId, out expectation)) return true;
        }
        if (!string.Equals(turn.TaskId, expectation.TaskId, StringComparison.Ordinal)
            || !string.Equals(turn.ThreadId, expectation.ThreadId, StringComparison.Ordinal)
            || !string.Equals(turn.DeliveryId, expectation.DeliveryId, StringComparison.Ordinal))
        {
            return true;
        }
        if (!expectation.LaunchValidated || expectation.ConfirmationPublished) return false;
        var evidence = bridge?.LaunchedEvidence;
        var violation = expectation.ValidatedBridge is not null && bridge is not null && !ReferenceEquals(bridge, expectation.ValidatedBridge)
            ? "The judge session bridge was replaced before its first delivery."
            : ValidateIndependentJudgeEvidence(expectation, evidence);
        if (violation is null && evidence!.Generation != expectation.ValidatedGeneration)
        {
            violation = "The judge session generation changed before its first delivery; the launch pin was not carried to the accepted prompt.";
        }
        if (violation is not null)
        {
            RejectIndependentJudgeExpectation(itemId, violation);
            return false;
        }
        return true;
    }

    /// <summary>
    /// Records the durable independent-judge confirmation for an initial-prompt transport write. Eligibility is
    /// captured synchronously at the write moment (bounded lock work only, safe inside the shared ACP write loop):
    /// the write must carry the exact immutable originating generation pinned at validation, and the validated
    /// bridge must still be the registered session. A task that already completed accepts the write - completion is
    /// only possible once the prompt was written - while a cancelled or failed task rejects it as a stale write.
    /// The durable append, persistence, inclusion check, publication and rollback then run as one coherent ledger
    /// transaction; ordering with judge settlement is irrelevant because eligibility was fixed at the write moment.
    /// </summary>
    public void ConfirmIndependentJudgePromptWritten(string itemId, string? taskId, string? threadId, string? deliveryId, IndependentJudgeWriteAuthority? writeAuthority = null)
    {
        if (_disposed || writeAuthority is null) return;
        IndependentJudgeExpectation? expectation;
        lock (_snapshotAuthorityGate)
        {
            if (!_independentJudgeExpectations.TryGetValue(itemId, out expectation)
                || !expectation.LaunchValidated
                || expectation.ConfirmationState != JudgeConfirmationState.AwaitingWrite
                || expectation.ConfirmationClaim != writeAuthority.Claim
                || !ReferenceEquals(expectation.ValidatedBridge, writeAuthority.Bridge)
                || expectation.ValidatedGeneration != writeAuthority.Generation
                || !string.Equals(expectation.ValidatedRuntimeSessionId ?? "", writeAuthority.RuntimeSessionId ?? "", StringComparison.Ordinal)
                || !string.Equals(taskId, expectation.TaskId, StringComparison.Ordinal)
                || !string.Equals(threadId, expectation.ThreadId, StringComparison.Ordinal)
                || !string.Equals(deliveryId, expectation.DeliveryId, StringComparison.Ordinal))
            {
                return;
            }
        }

        lock (_ledger.Gate)
        {
            if (!_ledger.Tasks.TryGetValue(expectation.TaskId, out var task)
                || !string.Equals(task.TargetItemId, itemId, StringComparison.Ordinal)
                || !string.Equals(task.DeliveryId, expectation.DeliveryId, StringComparison.Ordinal)
                || task.Status is CollabTaskStatus.Cancelled or CollabTaskStatus.Failed)
            {
                return;
            }
        }

        lock (_snapshotAuthorityGate)
        {
            if (!_independentJudgeExpectations.TryGetValue(itemId, out var current)
                || !ReferenceEquals(current, expectation)
                || current.ConfirmationState != JudgeConfirmationState.AwaitingWrite
                || current.ConfirmationClaim != writeAuthority.Claim)
            {
                return;
            }
            current.ConfirmationState = JudgeConfirmationState.Queued;
        }

        // The durable transaction is multi-megabyte ledger I/O: never inside the shared transport write loop.
        _ = ObserveIndependentJudgeConfirmationAsync(itemId, expectation, writeAuthority);
    }

    private async Task ObserveIndependentJudgeConfirmationAsync(
        string itemId, IndependentJudgeExpectation expectation, IndependentJudgeWriteAuthority authority)
    {
        var queuedAt = Stopwatch.GetTimestamp();
        var commit = Task.Run(() => CommitIndependentJudgeConfirmation(itemId, expectation, authority, queuedAt));
        try
        {
            try
            {
                await commit.WaitAsync(JudgeConfirmationTimeout).ConfigureAwait(false);
            }
            catch (TimeoutException) when (!commit.IsCompleted)
            {
                FailIndependentJudgeConfirmation(itemId, expectation, authority, JudgeConfirmationTimeoutReason, queuedOnly: true);
                StartupTrace.Log("collab:judge-confirmation-timeout", expectation.TaskId);
                // Once a filesystem commit has started it owns the durable result. Observe it even if callers
                // have stopped waiting so an in-progress write cannot be reported as definitely rolled back.
                await commit.ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            StartupTrace.LogException("collab:judge-confirmation", ex);
            FailIndependentJudgeConfirmation(itemId, expectation, authority,
                "The independent-judge confirmation failed unexpectedly; no positive evidence was published.");
        }
    }

    private void CommitIndependentJudgeConfirmation(
        string itemId, IndependentJudgeExpectation expectation, IndependentJudgeWriteAuthority writeAuthority, long queuedAt)
    {
        var payload = new JsonObject
        {
            ["confirmation"] = "initial_prompt_submitted",
            ["transport_milestone"] = "acp_jsonrpc_session_prompt_write_completed",
            ["persistence"] = "durable_before_publication",
            ["parent_vendor"] = expectation.ParentVendor,
            ["parent_vendor_source"] = expectation.ParentVendorSource,
            ["parent_backend_ref_kind"] = expectation.ParentBackendKind,
            ["judge_vendor"] = expectation.ExpectedJudgeVendor,
            ["judge_vendor_source"] = expectation.JudgeVendorSource,
            ["judge_backend_ref_kind"] = expectation.JudgeBackendKind,
            ["session_generation"] = writeAuthority.Generation,
        };
        var idempotencyKey = expectation.TaskId + "/" + expectation.DeliveryId;
        string? ownerItemId = null;
        var appendRejected = false;
        var replayedExisting = false;
        var queueExpired = false;
        // Commit/retirement ordering: retirement, reconnect and replacement take effect at the revalidation inside
        // the persistence-gate critical section below. Once staging passes, the write is durable truth because it
        // completed while the exact pinned authority was still live; a later revalidated launch replays through the
        // same idempotency key instead of displacing the committed event.
        var committed = _ledger.TryCommitEventTransition(
            stageLocked: () =>
            {
                // Commit-boundary revalidation: the exact validated generation pin, claim token and live runtime
                // generation of the exact registered bridge instance must all still be in force.
                // _snapshotAuthorityGate nests inside _ledger.Gate here only; the reverse ordering does not exist
                // anywhere in this class.
                // Registration replacement and commit-boundary validation share _snapshotAuthorityGate. Keep it
                // held through validation and append so the immutable bridge/runtime/claim observation and the
                // selected event inclusion boundary are one atomic observation rather than adjacent mutable reads.
                lock (_snapshotAuthorityGate)
                {
                    if (_disposed) return null;
                    IndependentJudgeHooksForTests?.OnCommitStage?.Invoke();
                    if (!_independentJudgeExpectations.TryGetValue(itemId, out var current)
                        || !ReferenceEquals(current, expectation)
                        || current.ConfirmationState != JudgeConfirmationState.Queued
                        || current.ConfirmationClaim != writeAuthority.Claim
                        || current.ValidatedBridge is null
                        || current.ValidatedGeneration is null)
                    {
                        return null;
                    }
                    var validatedBridge = current.ValidatedBridge;
                    var validatedGeneration = current.ValidatedGeneration.Value;
                    var validatedRuntimeSessionId = current.ValidatedRuntimeSessionId;
                    if (!ReferenceEquals(validatedBridge, writeAuthority.Bridge)
                        || validatedGeneration != writeAuthority.Generation
                        || !string.Equals(validatedRuntimeSessionId ?? "", writeAuthority.RuntimeSessionId ?? "", StringComparison.Ordinal)
                        || !ReferenceEquals(_sessions.Find(itemId), validatedBridge)
                        || validatedBridge.CurrentSessionGeneration != validatedGeneration)
                    {
                        return null;
                    }
                    if (!_ledger.Tasks.TryGetValue(expectation.TaskId, out var task)
                        || !string.Equals(task.TargetItemId, itemId, StringComparison.Ordinal)
                        || !string.Equals(task.DeliveryId, expectation.DeliveryId, StringComparison.Ordinal)
                        || task.Status is CollabTaskStatus.Cancelled or CollabTaskStatus.Failed)
                    {
                        return null;
                    }
                    if (Stopwatch.GetElapsedTime(queuedAt) >= JudgeConfirmationTimeout)
                    {
                        queueExpired = true;
                        return null;
                    }
                    current.ConfirmationState = JudgeConfirmationState.Persisting;
                    ownerItemId = task.CallerItemId;
                    // An already committed event for this exact key is durable evidence: this transition is a replay.
                    // The persistence gate serializes transitions, so any transaction that inserted it has fully
                    // committed and published (or rolled it back, in which case it would not be here). A replay must
                    // never defer, re-save or roll back that committed event on its own failure.
                    if (HasDurableIndependentJudgeEvidenceLocked(expectation.TaskId, itemId)
                        || _ledger.FindIdempotentEvent(itemId, "independent_judge_confirmation", idempotencyKey) is not null)
                    {
                        replayedExisting = true;
                        return null;
                    }
                    try
                    {
                        var appended = _ledger.AppendEvent(
                            ownerItemId,
                            itemId,
                            "independent_judge_confirmed",
                            expectation.ThreadId,
                            expectation.TaskId,
                            expectation.DeliveryId,
                            "recorded",
                            payload.ToJsonString(),
                            tool: "independent_judge_confirmation",
                            idempotencyKey: idempotencyKey);
                        _ledger.DeferEventPublication(appended.EventId);
                        task.IndependentJudgeConfirmed = true;
                        task.IndependentJudgeConfirmationEventId = appended.EventId;
                        return appended;
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
                    {
                        // A read-only or otherwise unwritable ledger is a persistence failure, not a stale-write veto.
                        appendRejected = true;
                        return null;
                    }
                }
            },
            rollbackLocked: eventId =>
            {
                _ledger.RemoveEvent(eventId);
                if (_ledger.Tasks.TryGetValue(expectation.TaskId, out var task)
                    && string.Equals(task.IndependentJudgeConfirmationEventId, eventId, StringComparison.Ordinal))
                {
                    task.IndependentJudgeConfirmed = false;
                    task.IndependentJudgeConfirmationEventId = null;
                }
            },
            onCommittedLocked: eventId =>
            {
                _ledger.ReleaseEventPublication(eventId);
            },
            out var staged,
            verifyDocumentLocked: (doc, _) => doc.Tasks.Any(t =>
                string.Equals(t.TaskId, expectation.TaskId, StringComparison.Ordinal)
                && t.IndependentJudgeConfirmed == true));

        if (_disposed) return;
        if (!staged && replayedExisting)
        {
            // Replay of an already committed durable confirmation: succeed without touching the committed event.
            goto publicationSucceeded;
        }

        if (!staged && !appendRejected)
        {
            // A revalidated launch owns a different claim. If there is no successor claim, resolve this delivery
            // as failed so a stale session cannot leave the judge (and its waiters) pending indefinitely.
            FailIndependentJudgeConfirmation(itemId, expectation, writeAuthority,
                queueExpired ? JudgeConfirmationTimeoutReason
                    : "The judge session changed before its prompt-write confirmation could be committed.",
                queuedOnly: true);
            return;
        }

        if (!committed || !staged)
        {
            FailIndependentJudgeConfirmation(itemId, expectation, writeAuthority,
                "The independent-judge confirmation could not be persisted; no positive evidence was published.");
            return;
        }

    publicationSucceeded:
        lock (_snapshotAuthorityGate)
        {
            expectation.ConfirmationPublished = true;
            expectation.ConfirmationOutcome.TrySetResult(true);
            if (_independentJudgeExpectations.TryGetValue(itemId, out var current)
                && ReferenceEquals(current, expectation)
                && current.ConfirmationClaim == writeAuthority.Claim)
            {
                _independentJudgeExpectations.Remove(itemId);
            }
        }
        // Settlement ordering: a successful judge completion held for this evidence outcome is released only now,
        // after the confirmation is durable and published; a failed save never releases it (the failure path above
        // fails the task through the ordinary cleanup contract instead).
        ReleaseJudgeHeldCompletion(expectation.TaskId, expectation);
        _ledger.SignalWaiters(expectation.ThreadId, [expectation.TaskId]);
        RaiseChangedForItems(CollabChangeKind.Activity, ownerItemId, itemId);
    }

    private void FailIndependentJudgeConfirmation(
        string itemId, IndependentJudgeExpectation expectation, IndependentJudgeWriteAuthority authority,
        string reason, bool queuedOnly = false)
    {
        lock (_snapshotAuthorityGate)
        {
            if (!_independentJudgeExpectations.TryGetValue(itemId, out var current)
                || !ReferenceEquals(current, expectation)
                || current.ConfirmationClaim != authority.Claim
                || current.ConfirmationPublished
                || current.ConfirmationState == JudgeConfirmationState.Failed
                || (queuedOnly && current.ConfirmationState != JudgeConfirmationState.Queued))
            {
                return;
            }
            current.ConfirmationState = JudgeConfirmationState.Failed;
        }

        // Keep the guard installed until ordinary failure settlement has closed the exact delivery.
        var settled = false;
        try
        {
            FailIndependentJudgeExpectationDirectly(itemId, expectation, reason);
            settled = true;
        }
        catch (Exception ex)
        {
            StartupTrace.LogException("collab:judge-confirmation-settlement", ex);
        }
        finally
        {
            lock (_snapshotAuthorityGate)
            {
                if (settled && _independentJudgeExpectations.TryGetValue(itemId, out var current) && ReferenceEquals(current, expectation))
                {
                    _independentJudgeExpectations.Remove(itemId);
                }
            }
            DiscardJudgeHeldCompletion(expectation.TaskId);
            _ledger.SignalWaiters(expectation.ThreadId, [expectation.TaskId]);
            RaiseChanged(itemId);
        }
    }

    /// <summary>
    /// Failure of required judge evidence settles the exact admitted task/thread/delivery from the retained
    /// expectation, even when a fast report already consumed or explicitly settled that pending delivery.
    /// </summary>
    private void FailIndependentJudgeExpectationDirectly(string itemId, IndependentJudgeExpectation expectation, string reason)
    {
        try
        {
            DiscardJudgeHeldCompletion(expectation.TaskId);
            if (expectation.HeldDurableEventId is { } heldEventId)
            {
                FinishDurableEventPublication(heldEventId);
            }
            AbortTasksForTarget(
                itemId,
                reason,
                failed: true,
                allOpenTasks: false,
                wakeCaller: true,
                turn: new CollabTurnRef(expectation.ThreadId, expectation.TaskId, expectation.DeliveryId),
                exitReason: "independent_judge_confirmation_unavailable",
                exactTaskIds: new HashSet<string>(StringComparer.Ordinal) { expectation.TaskId });
        }
        finally
        {
            expectation.ConfirmationOutcome.TrySetResult(false);
        }
    }

    private readonly Dictionary<string, (string Label, string? Summary, string? ExitReason)> _judgeHeldCompletions = new(StringComparer.Ordinal);

    /// <summary>
    /// A successful judge outcome is held while its required confirmation transaction is in flight, so a fast
    /// explicit or implicit report can never surface a completed task whose evidence save later fails.
    /// Call with <see cref="CollabLedger.Gate"/> held.
    /// </summary>
    private bool TryHoldJudgeCompletionLocked(CollabTaskRecord task, string label, string? summary, string? exitReason)
    {
        lock (_snapshotAuthorityGate)
        {
            var inFlight = _independentJudgeExpectations.Values.Any(e =>
                !e.ConfirmationPublished
                && string.Equals(e.TaskId, task.TaskId, StringComparison.Ordinal));
            if (!inFlight) return false;
            _judgeHeldCompletions[task.TaskId] = (label, summary, exitReason);
            return true;
        }
    }

    private List<string> CollectRestoredHeldJudgeReportTasks()
    {
        List<string> taskIds = [];
        lock (_ledger.Gate)
        {
            foreach (var task in _ledger.Tasks.Values)
            {
                if (!task.IsFinished
                    && task.HeldJudgeReport is not null
                    && HasDurableIndependentJudgeEvidenceLocked(task.TaskId, task.TargetItemId))
                {
                    taskIds.Add(task.TaskId);
                }
            }
        }
        return taskIds;
    }

    private void ScheduleHeldJudgeReportRecovery(IReadOnlyList<string> taskIds)
    {
        foreach (var taskId in taskIds)
        {
            ScheduleHeldJudgeReportReplay(taskId, isStartupRecovery: true);
        }
    }

    private void ReleaseJudgeHeldCompletion(string taskId, IndependentJudgeExpectation? expectation = null)
    {
        var hasHeldReport = false;
        lock (_ledger.Gate)
        {
            hasHeldReport = _ledger.Tasks.TryGetValue(taskId, out var task)
                && !task.IsFinished
                && task.HeldJudgeReport is not null;
        }
        if (hasHeldReport)
        {
            // Ensure any held-report intent staged while confirmation was saving is persisted before releasing replay.
            _ledger.Flush();
            ScheduleHeldJudgeReportReplay(taskId, isStartupRecovery: false);
            return;
        }
        (string Label, string? Summary, string? ExitReason) held;
        lock (_snapshotAuthorityGate)
        {
            if (!_judgeHeldCompletions.Remove(taskId, out held)) return;
        }
        lock (_ledger.Gate)
        {
            if (!_ledger.Tasks.TryGetValue(taskId, out var task) || task.IsFinished) return;
            _ledger.SetTaskStatus(task, CollabTaskStatus.Completed, held.Label, held.Summary, held.ExitReason);
            _ledger.Touch(task);
        }
        _ledger.Flush();
        _ledger.SignalWaiters();
    }

    private void ScheduleHeldJudgeReportReplay(string taskId, bool isStartupRecovery)
    {
        if (_disposed) return;
        if (!isStartupRecovery
            && IndependentJudgeHooksForTests?.ShouldStartHeldReportReplay is { } shouldStart
            && !shouldStart(taskId))
        {
            return;
        }
        CancellationToken lifecycleToken;
        try
        {
            lifecycleToken = _lifecycleCts.Token;
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        if (lifecycleToken.IsCancellationRequested) return;
        lock (_snapshotAuthorityGate)
        {
            if (!_activeJudgeReportReplays.Add(taskId)) return;
        }
        _ = Task.Run(() => ReplayHeldJudgeReportAsync(taskId, isStartupRecovery, lifecycleToken));
    }

    private async Task ReplayHeldJudgeReportAsync(string taskId, bool isStartupRecovery, CancellationToken lifecycleToken)
    {
        try
        {
            if (!isStartupRecovery)
            {
                _ledger.Flush();
            }

            CollabHeldJudgeReport? lastHeld = null;
            string? lastFailure = null;
            for (var attempt = 1; attempt <= MaxHeldJudgeReportReplayAttempts; attempt++)
            {
                if (_disposed || lifecycleToken.IsCancellationRequested) return;

                CollabHeldJudgeReport? held;
                var hasEvidence = false;
                var alreadyFinished = false;
                string? finishedHeldDurableEventId = null;
                lock (_ledger.Gate)
                {
                    if (!_ledger.Tasks.TryGetValue(taskId, out var task))
                    {
                        return;
                    }
                    held = task.HeldJudgeReport;
                    if (task.IsFinished)
                    {
                        alreadyFinished = true;
                        if (held is not null)
                        {
                            finishedHeldDurableEventId = held.DurableEventId;
                            task.HeldJudgeReport = null;
                            _ledger.MarkDirtyLocked();
                        }
                    }
                    else if (held is not null)
                    {
                        hasEvidence = HasDurableIndependentJudgeEvidenceLocked(taskId, held.ResponderItemId);
                    }
                }
                if (alreadyFinished)
                {
                    if (finishedHeldDurableEventId is not null) FinishDurableEventPublication(finishedHeldDurableEventId);
                    if (held is not null) _ledger.Flush();
                    return;
                }
                if (held is null) return;
                lastHeld = held;

                if (!hasEvidence)
                {
                    SettleFailedHeldJudgeReport(
                        held,
                        taskId,
                        "No durable independent-judge confirmation exists for the held report.");
                    return;
                }

                try
                {
                    IndependentJudgeHooksForTests?.OnHeldReportReplayAttempt?.Invoke(taskId, attempt);

                    if (held.DurableEventId is not null)
                    {
                        lock (_ledger.Gate)
                        {
                            if (_ledger.FindEvent(held.DurableEventId) is { } heldEvent)
                            {
                                var payload = ParseEventPayload(heldEvent.Payload) ?? new JsonObject();
                                payload["message"] = held.Message;
                                payload["status"] = held.Status;
                                payload["outcome"] = held.Outcome;
                                payload["summary"] = held.Summary;
                                payload["artifacts"] = ToJsonArray(held.Artifacts);
                                payload["modified_files"] = ToJsonArray(held.ModifiedFiles);
                                payload["exit_reason"] = held.ExitReason;
                                payload.Remove("judge_evidence_held");
                                _ledger.TrySetEventState(held.DurableEventId, "recorded", payload.ToJsonString());
                            }
                        }
                    }

                    var result = await RecordReplyAndWakeAsync(
                        held.ResponderItemId,
                        held.ThreadId,
                        held.Message,
                        held.Status,
                        held.IsImplicitFallback,
                        held.Outcome,
                        held.Summary,
                        held.Artifacts,
                        held.ModifiedFiles,
                        held.ExplicitDeliveryId,
                        held.ResolvedDeliveryId,
                        held.SettlementResolved,
                        held.LinkedCallerItemId,
                        held.LinkedTaskId,
                        held.RecipientOverride,
                        pureConversation: false,
                        structuredResult: null,
                        wireExitReason: held.ExitReason,
                        fromTurnCompletion: held.FromTurnCompletion,
                        taskProjectionBlocked: false,
                        supersededDeliveryId: null,
                        durableEventId: held.DurableEventId,
                        messageId: held.MessageId,
                        reservedRound: held.ReservedRound,
                        dispatch: held.Dispatch,
                        deferDurableDeliveryState: held.DeferDurableDeliveryState,
                        ct: lifecycleToken).ConfigureAwait(false);

                    if (result.Succeeded && !result.JudgeEvidenceHeld)
                    {
                        lock (_ledger.Gate)
                        {
                            if (_ledger.Tasks.TryGetValue(taskId, out var settledTask))
                            {
                                settledTask.HeldJudgeReport = null;
                                _ledger.MarkDirtyLocked();
                                if (isStartupRecovery && !settledTask.IsFinished)
                                {
                                    _ledger.SetTaskStatus(
                                        settledTask,
                                        CollabTaskStatus.Cancelled,
                                        "Interrupted by restart",
                                        "Octopus restarted before this task finished; the delegate's turn was not resumed. Delegate it again if it is still needed.");
                                }
                            }
                        }
                        if (held.DurableEventId is not null) FinishDurableEventPublication(held.DurableEventId);
                        _ledger.Flush();
                        return;
                    }

                    var taskClosedConcurrently = false;
                    lock (_ledger.Gate)
                    {
                        if (!_ledger.Tasks.TryGetValue(taskId, out var currentTask) || currentTask.IsFinished)
                        {
                            if (currentTask is not null && currentTask.HeldJudgeReport is not null)
                            {
                                currentTask.HeldJudgeReport = null;
                                _ledger.MarkDirtyLocked();
                            }
                            taskClosedConcurrently = true;
                        }
                    }
                    if (taskClosedConcurrently)
                    {
                        if (held.DurableEventId is not null) FinishDurableEventPublication(held.DurableEventId);
                        _ledger.Flush();
                        return;
                    }

                    lastFailure = result.Error ?? "Held independent-judge report replay did not succeed.";
                    StartupTrace.Log("collab:judge-held-report-retry", $"{taskId}:attempt={attempt}:{lastFailure}");
                }
                catch (OperationCanceledException) when (_disposed || lifecycleToken.IsCancellationRequested)
                {
                    // Process is shutting down: preserve the durable held-report intent so the next startup recovers it.
                    return;
                }
                catch (ObjectDisposedException) when (_disposed)
                {
                    return;
                }
                catch (Exception ex)
                {
                    lastFailure = ex.Message;
                    StartupTrace.LogException("collab:judge-held-report", ex);
                }

                if (attempt < MaxHeldJudgeReportReplayAttempts)
                {
                    var delay = IndependentJudgeHooksForTests?.HeldReportReplayRetryDelay
                        ?? TimeSpan.FromMilliseconds(HeldJudgeReportReplayRetryBaseDelay.TotalMilliseconds * attempt);
                    if (delay > TimeSpan.Zero)
                    {
                        try
                        {
                            await Task.Delay(delay, lifecycleToken).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (_disposed || lifecycleToken.IsCancellationRequested)
                        {
                            return;
                        }
                    }
                }
            }

            if (lastHeld is not null && !_disposed && !lifecycleToken.IsCancellationRequested)
            {
                var detail = string.IsNullOrWhiteSpace(lastFailure) ? "unknown replay error" : lastFailure;
                SettleFailedHeldJudgeReport(
                    lastHeld,
                    taskId,
                    $"Replaying the held independent-judge report failed after {MaxHeldJudgeReportReplayAttempts} attempts: {detail}");
            }
        }
        finally
        {
            lock (_snapshotAuthorityGate)
            {
                _activeJudgeReportReplays.Remove(taskId);
            }
        }
    }

    private void SettleFailedHeldJudgeReport(CollabHeldJudgeReport held, string taskId, string reason)
    {
        string? taskDeliveryId = null;
        lock (_ledger.Gate)
        {
            if (_ledger.Tasks.TryGetValue(taskId, out var task))
            {
                taskDeliveryId = task.DeliveryId;
                if (task.HeldJudgeReport is not null)
                {
                    task.HeldJudgeReport = null;
                    _ledger.MarkDirtyLocked();
                }
            }
        }
        if (held.DurableEventId is not null)
        {
            FinishDurableEventPublication(held.DurableEventId);
        }
        AbortTasksForTarget(
            held.ResponderItemId,
            reason,
            failed: true,
            allOpenTasks: false,
            wakeCaller: true,
            turn: new CollabTurnRef(held.ThreadId, taskId, held.ResolvedDeliveryId ?? held.ExplicitDeliveryId ?? taskDeliveryId),
            exitReason: HeldJudgeReportReplayFailedExitReason,
            exactTaskIds: new HashSet<string>(StringComparer.Ordinal) { taskId });
        _ledger.Flush();
        _ledger.SignalWaiters(held.ThreadId, [taskId]);
        RaiseChangedForItems(CollabChangeKind.Topology, held.LinkedCallerItemId, held.ResponderItemId);
    }

    private void DiscardJudgeHeldCompletion(string taskId)
    {
        lock (_snapshotAuthorityGate)
        {
            _judgeHeldCompletions.Remove(taskId);
        }
        lock (_ledger.Gate)
        {
            if (_ledger.Tasks.TryGetValue(taskId, out var task) && task.HeldJudgeReport is not null)
            {
                task.HeldJudgeReport = null;
                _ledger.MarkDirtyLocked();
            }
        }
    }

    private static string? ResolveDirectoryIdentity(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            // Restart after any jump: a symlink target may itself sit behind symlinks (stock macOS /var), and
            // capture and open must resolve both forms to the same canonical identity.
            for (var rounds = 0; rounds < 16; rounds++)
            {
                var root = Path.GetPathRoot(full);
                if (string.IsNullOrWhiteSpace(root)) return null;
                var current = root;
                var jumped = false;
                foreach (var part in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
                {
                    current = Path.Combine(current, part);
                    for (var links = 0; links < 16; links++)
                    {
                        if (!Directory.Exists(current)) return null;
                        var info = new DirectoryInfo(current);
                        if (info.LinkTarget is not { } target) break;
                        current = Path.GetFullPath(Path.IsPathRooted(target) ? target : Path.Combine(info.Parent?.FullName ?? current, target));
                        jumped = true;
                        if (links == 15) return null;
                    }
                }
                if (!jumped) return Directory.Exists(current) ? current : null;
                full = current;
            }
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    public async Task<JsonObject> ReadDelegatedArtifactAsync(string callerItemId, string taskId, string path, int? maxBytes, CancellationToken ct)
    {
        const int defaultLimit = 64 * 1024;
        const int maximumLimit = 256 * 1024;
        var limit = Math.Clamp(maxBytes ?? defaultLimit, 1, maximumLimit);
        static JsonObject Refuse(string message) => CollabToolResult.Error(new JsonObject { ["error"] = "artifact_unavailable", ["message"] = message }.ToJsonString());
        if (string.IsNullOrWhiteSpace(taskId) || string.IsNullOrWhiteSpace(path)) return Refuse("task_id and path are required.");
        if (path.Contains('\0') || Path.IsPathRooted(path) || path.Contains('\\')) return Refuse("path must be a relative artifact path inside the delegate workspace.");
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts.Any(part => part is "." or ".." || part.Equals(".git", StringComparison.OrdinalIgnoreCase))) return Refuse("path must be a normal relative artifact path outside repository metadata.");
        if (!OwnedDirectoryReader.IsSupported) return Refuse("Verified delegated artifact reads are available on macOS arm64/x64 and Linux x64.");

        string? childItemId = null;
        string? targetAgentId = null;
        string? approvedRoot = null;
        string? workspaceId = null;
        string? workspaceBranch = null;
        ProjectWorkspace? workspace = null;
        FileSystemObjectIdentity? expectedIdentity = null;
        lock (_ledger.Gate)
        {
            if (!_ledger.Tasks.TryGetValue(taskId, out var task)
                || !string.Equals(task.CallerItemId, callerItemId, StringComparison.Ordinal))
            {
                return Refuse("task_id is unknown or was not delegated by this caller.");
            }
            childItemId = task.TargetItemId;
            targetAgentId = task.TargetAgentId;
            approvedRoot = task.ArtifactWorkspacePath;
            workspace = task.ArtifactWorkspace;
            workspaceId = task.ArtifactWorkspaceId;
            workspaceBranch = task.ArtifactWorkspaceBranch;
            expectedIdentity = task.ArtifactWorkspaceIdentity;
        }
        if (string.IsNullOrWhiteSpace(approvedRoot)
            || !Path.IsPathFullyQualified(approvedRoot)
            || workspace is null
            || string.IsNullOrWhiteSpace(workspaceId)
            || string.IsNullOrWhiteSpace(workspaceBranch)
            || expectedIdentity is null)
        {
            return Refuse("this task has no verified local isolated workspace captured at delegation.");
        }

        var project = childItemId is null ? null : _index.FindProjectOf(childItemId);
        project ??= _index.FindProjectOf(callerItemId);
        var currentWorkspace = project?.Workspaces.FirstOrDefault(candidate => ReferenceEquals(candidate, workspace));
        if (currentWorkspace is null
            || !string.Equals(currentWorkspace.Id, workspaceId, StringComparison.Ordinal)
            || !string.Equals(currentWorkspace.Branch, workspaceBranch, StringComparison.Ordinal)
            || !currentWorkspace.IsDelegated
            || !string.Equals(ResolveDirectoryIdentity(currentWorkspace.Path), approvedRoot, StringComparison.Ordinal))
        {
            return Refuse("the delegate workspace is missing, stale, or no longer the object captured for this task.");
        }

        ct.ThrowIfCancellationRequested();
        var fullRoot = approvedRoot;
        var currentRootIdentity = ResolveDirectoryIdentity(fullRoot);
        if (currentRootIdentity is null || !string.Equals(currentRootIdentity, fullRoot, StringComparison.Ordinal)) return Refuse("the delegate workspace no longer matches the identity captured at delegation.");
        var fullPath = Path.GetFullPath(Path.Combine([fullRoot, .. parts]));
        var rootPrefix = fullRoot.EndsWith(Path.DirectorySeparatorChar) ? fullRoot : fullRoot + Path.DirectorySeparatorChar;
        if (!fullPath.StartsWith(rootPrefix, StringComparison.Ordinal)) return Refuse("path escapes the delegate workspace.");

        try
        {
            if (!OwnedDirectoryReader.TryOpen(fullRoot, out var openedRoot, out var openError)
                || openedRoot is null)
            {
                return Refuse($"the delegate workspace filesystem identity is unverifiable: {openError}");
            }
            using (openedRoot)
            {
                if (openedRoot.Identity != expectedIdentity.Value)
                {
                    return Refuse("the delegate workspace filesystem object is not the one captured at delegation.");
                }
                ct.ThrowIfCancellationRequested();
                if (!openedRoot.TryReadExactFile(parts, limit, out var bytes, out var readError))
                {
                    return Refuse(readError);
                }

                if (!OwnedDirectoryReader.TryOpen(fullRoot, out var verificationRoot, out _)
                    || verificationRoot is null
                    || verificationRoot.Identity != expectedIdentity.Value)
                {
                    verificationRoot?.Dispose();
                    return Refuse("the delegate workspace changed while the artifact was read; the unverified read was discarded.");
                }
                // Dispose before the cancellation check: a throw between open and dispose would leak the descriptor.
                verificationRoot.Dispose();
                ct.ThrowIfCancellationRequested();

                var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
                var result = new JsonObject
                {
                    ["task_id"] = taskId,
                    ["session_id"] = childItemId,
                    ["target_agent_id"] = targetAgentId,
                    ["artifact_workspace"] = fullRoot,
                    ["path"] = string.Join('/', parts),
                    ["sha256"] = sha,
                    ["byte_count"] = bytes.Length,
                    ["truncated"] = false,
                };
                try
                {
                    var text = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes);
                    if (text.Contains('\0')) throw new DecoderFallbackException();
                    result["encoding"] = "utf-8";
                    result["content"] = text;
                }
                catch (DecoderFallbackException)
                {
                    result["encoding"] = "base64";
                    result["content_base64"] = Convert.ToBase64String(bytes);
                }
                return ToolOk(result);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FileAccessException)
        {
            return Refuse(ex.Message);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
    }

    public async Task<JsonObject> SendMessageAsync(string callerItemId, CollabSendRequest request, CancellationToken ct)
    {
        var targetId = request.TargetSessionId;
        var message = request.Message;
        if (string.IsNullOrWhiteSpace(targetId) || string.IsNullOrWhiteSpace(message))
        {
            return ToolError("Both 'target_session_id' and 'message' are required.");
        }
        var threadId = request.ThreadId;
        var title = request.Title;
        var expectReply = request.ExpectReply;
        var maxTurns = request.MaxTurns;
        if (IsDirectBotTask(callerItemId, targetId))
        {
            lock (_ledger.Gate)
            {
                if (string.IsNullOrWhiteSpace(threadId) || !_ledger.Threads.ContainsKey(threadId))
                {
                    return ToolError("A Bot follow-up requires the existing delegation thread_id.");
                }
            }
            if (await ValidateBotFollowUpAsync(callerItemId, targetId, ct).ConfigureAwait(false) is { } followUpError)
            {
                return ToolError(followUpError);
            }
        }

        var sent = await SendMessageInternalAsync(
            callerItemId, targetId, message, threadId, title, expectReply, maxTurns, isDirectUserRelay: false, ct: ct).ConfigureAwait(false);

        if (!sent.Succeeded)
        {
            return ToolError(sent.Error ?? "Message delivery failed.");
        }

        return ToolOk(new JsonObject
        {
            ["thread_id"] = sent.Thread!.ThreadId,
            ["target_session_id"] = targetId,
            ["round"] = sent.Thread.Hops,
            ["max_hops"] = sent.Thread.MaxHops,
            ["status"] = "delivered",
            ["expect_reply"] = expectReply,
        });
    }

    /// <summary>
    /// True when this thread was initiated by a session on this computer (or already has a local task). Its report is
    /// recorded by the local ledger and must never be duplicated into a synthetic <c>remote:</c> task.
    /// </summary>
    private bool IsLocallyOwnedThreadLocked(CollabThreadRecord thread, string responderItemId)
    {
        if (!string.IsNullOrWhiteSpace(thread.InitiatorItemId)
            && !thread.InitiatorItemId.StartsWith("remote:", StringComparison.Ordinal)
            && !string.Equals(thread.InitiatorItemId, "user", StringComparison.Ordinal))
        {
            return true;
        }
        foreach (var task in _ledger.Tasks.Values)
        {
            if (string.Equals(task.ThreadId, thread.ThreadId, StringComparison.Ordinal)
                && string.Equals(task.TargetItemId, responderItemId, StringComparison.Ordinal)
                && !task.CallerItemId.StartsWith("remote:", StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private static bool CanReopenHostRemoteTask(CollabTaskRecord task, string? deliveryId) =>
        (string.IsNullOrWhiteSpace(deliveryId)
            || !string.Equals(task.ResultDeliveryId, deliveryId, StringComparison.Ordinal))
        && task.Status == CollabTaskStatus.Completed;

    private const string TypedReportRequiresOpenTurn =
        "This turn's delivery is already closed; a typed report needs an open turn or a new follow-up.";

    private static string? ConflictingReplyDeliveryId(string threadId, string? deliveryId, CollabTurnRef? active) =>
        !string.IsNullOrWhiteSpace(deliveryId)
        && active is { HasIdentity: true }
        && string.Equals(active.ThreadId, threadId, StringComparison.Ordinal)
        && !string.IsNullOrWhiteSpace(active.DeliveryId)
        && !string.Equals(deliveryId, active.DeliveryId, StringComparison.Ordinal)
            ? active.DeliveryId
            : null;

    private string? PrepareNewStructuredReply(string responderItemId, string threadId, string? requestedDeliveryId)
    {
        var bridge = _sessions.Find(responderItemId);
        if (bridge?.ActiveCollabTurn is not { HasIdentity: true } active
            || !string.Equals(active.ThreadId, threadId, StringComparison.Ordinal))
        {
            return null;
        }
        if (ConflictingReplyDeliveryId(threadId, requestedDeliveryId, active) is { } conflictingDeliveryId)
        {
            return $"delivery_id '{requestedDeliveryId}' is not the active turn; the admitted delivery is '{conflictingDeliveryId}'.";
        }
        // A caller-supplied id cannot admit a tracked turn whose prompt did not provide one.
        if (bridge.TracksActiveDelivery && string.IsNullOrWhiteSpace(active.DeliveryId))
        {
            return TypedReportRequiresOpenTurn;
        }

        var deliveryId = !string.IsNullOrWhiteSpace(active.DeliveryId) ? active.DeliveryId : requestedDeliveryId;
        EnsureRemoteThreadForActiveTurn(responderItemId, threadId, active, deliveryId);
        return null;
    }

    /// <summary>
    /// Gives a host GUI turn whose parent lives on another computer a local thread/task to report against. Only the
    /// active turn's exact thread and delivery may be adopted; a locally owned thread, conflicting delivery, or closed
    /// final delivery is never adopted or reopened.
    /// </summary>
    private void EnsureRemoteThreadForActiveTurn(string responderItemId, string threadId, CollabTurnRef active, string? deliveryId)
    {
        var item = _index.FindItem(responderItemId);
        if (item is null) return;

        var callerLabel = active.CallerLabel;
        var callerId = !string.IsNullOrWhiteSpace(callerLabel)
            ? "remote:" + (string.IsNullOrWhiteSpace(active.CallerDevice) ? "unknown" : active.CallerDevice) + ":" + callerLabel
            : "remote:thread:" + threadId;
        lock (_ledger.Gate)
        {
            if (_ledger.Threads.TryGetValue(threadId, out var existingThread))
            {
                if (IsLocallyOwnedThreadLocked(existingThread, responderItemId)) return;
                if (!string.IsNullOrWhiteSpace(deliveryId) && HasFinalReportForDelivery(existingThread, deliveryId))
                {
                    return;
                }
                _ledger.AddThreadParticipant(existingThread, callerId);
            }
            else
            {
                _ledger.Add(new CollabThreadRecord
                {
                    ThreadId = threadId,
                    Title = $"{item.DisplayTitle} · remote delegate",
                    InitiatorItemId = callerId,
                    ParticipantItemIds = [callerId, responderItemId],
                    Hops = 1,
                    MaxHops = _policy.DefaultMaxHops,
                    Messages = [],
                });
            }

            var task = _ledger.Tasks.Values.FirstOrDefault(t =>
                string.Equals(t.ThreadId, threadId, StringComparison.Ordinal)
                && string.Equals(t.TargetItemId, responderItemId, StringComparison.Ordinal)
                && string.Equals(t.CallerItemId, callerId, StringComparison.Ordinal));
            if (task is null)
            {
                var taskId = !string.IsNullOrWhiteSpace(active.TaskId) && !_ledger.Tasks.ContainsKey(active.TaskId)
                    ? active.TaskId
                    : _ledger.NextId("task");
                task = new CollabTaskRecord
                {
                    TaskId = taskId,
                    CallerItemId = callerId,
                    TargetItemId = responderItemId,
                    TargetAgentId = item.AgentId ?? "terminal",
                    Title = $"{item.DisplayTitle} · remote delegate",
                    Goal = "A delegated turn from another computer.",
                    Isolation = CollabIsolationMode.Shared,
                    ThreadId = threadId,
                    DeliveryId = deliveryId,
                    Status = CollabTaskStatus.Running,
                    LatestActivity = "Remote delegator awaits this turn's report",
                };
                _ledger.Add(task);
            }
            else if (task.IsFinished)
            {
                if (!CanReopenHostRemoteTask(task, deliveryId))
                {
                    return;
                }
                _ledger.SetTaskStatus(task, CollabTaskStatus.Running, "Remote follow-up", result: null);
            }

            var alreadyPending = _ledger.Pending.TryGetValue(responderItemId, out var pending)
                && pending.Any(p => !p.SettledExplicitly
                    && string.Equals(p.ThreadId, threadId, StringComparison.Ordinal)
                    && (deliveryId is null || string.Equals(p.DeliveryId, deliveryId, StringComparison.Ordinal)));
            var alreadyAnchoredOnOpenTurn = !string.IsNullOrWhiteSpace(deliveryId)
                && (string.Equals(task.ResultDeliveryId, deliveryId, StringComparison.Ordinal)
                    || _ledger.FindSettledPendingByDelivery(responderItemId, threadId, deliveryId) is not null);
            if (!alreadyPending && !alreadyAnchoredOnOpenTurn)
            {
                var expectation = new PendingExpectation(
                    task.CallerItemId,
                    task.TaskId,
                    threadId,
                    DateTimeOffset.UtcNow,
                    deliveryId: deliveryId)
                {
                    Accepted = true,
                    AcceptedSeq = _ledger.RecordAcceptedDelivery(responderItemId, threadId),
                    AcceptedThreadRevision = _ledger.GetThreadTurnRevision(threadId),
                };
                _ledger.EnqueuePending(responderItemId, expectation);
            }
            if (!string.IsNullOrWhiteSpace(deliveryId)) _ledger.SetTaskOwnerDelivery(task.TaskId, deliveryId);
            _ledger.Touch(task);
            if (_ledger.Threads.TryGetValue(threadId, out var thread)) _ledger.Touch(thread);
        }
    }

    public async Task<JsonObject> ReplyThreadAsync(string callerItemId, CollabReplyRequest request, CancellationToken ct)
    {
        var threadId = request.ThreadId;
        var message = request.Message;
        if (string.IsNullOrWhiteSpace(threadId) || string.IsNullOrWhiteSpace(message))
        {
            return ToolError("Both 'thread_id' and 'message' are required.");
        }
        if (request.DeliveryId is not null && string.IsNullOrWhiteSpace(request.DeliveryId))
        {
            return ToolError("'delivery_id' must not be blank; omit it to use the open turn or pass an open delivery id.");
        }
        if (request.IdempotencyKey is not null && string.IsNullOrWhiteSpace(request.IdempotencyKey))
        {
            return ToolError("'idempotency_key' must not be blank; omit it for an unkeyed reply or pass a non-blank key.");
        }

        var status = CollabResults.NormalizeStatus(request.Status);
        // An unrecognised legacy status keeps its old meaning: continue.
        var outcome = CollabResults.NormalizeOutcome(request.Outcome);
        if (!string.IsNullOrWhiteSpace(request.Outcome) && outcome is null)
        {
            return ToolError($"Invalid outcome '{request.Outcome}'. Use 'agreed', 'continue', 'blocked' or 'needs_input'.");
        }
        if (status is null && outcome is null) status = "continue";
        outcome ??= CollabResults.OutcomeFromStatus(status!);
        var expectedStatus = CollabResults.StatusFromOutcome(outcome);
        if (status is not null && !string.Equals(status, expectedStatus, StringComparison.Ordinal))
        {
            return ToolError($"outcome '{outcome}' is not compatible with status '{status}'; omit one or send '{expectedStatus}'.");
        }
        status = expectedStatus;

        // Bound the summary once at the tool boundary so receipt, durable event and thread/task projections match.
        var summary = TruncateBody(
            string.IsNullOrWhiteSpace(request.Summary) ? message.Trim() : request.Summary.Trim(),
            _policy.MaxReplyChars);
        var referenceError = ValidateStructuredReferences(request.Artifacts, "artifacts")
            ?? ValidateStructuredReferences(request.ModifiedFiles, "modified_files");
        if (referenceError is not null) return ToolError(referenceError);
        var artifacts = ExactStructuredReferences(request.Artifacts);
        var modifiedFiles = ExactStructuredReferences(request.ModifiedFiles);
        var pureConversation = request.DeliveryId is null
            && string.IsNullOrWhiteSpace(request.Status)
            && string.IsNullOrWhiteSpace(request.Outcome)
            && string.IsNullOrWhiteSpace(request.Summary)
            && request.Artifacts.Count == 0
            && request.ModifiedFiles.Count == 0;

        if (!pureConversation && outcome is not (CollabResults.Continue or CollabResults.NeedsInput or CollabResults.Blocked)
            && await WaitForIndependentJudgeReportAsync(callerItemId, threadId, request.DeliveryId, ct).ConfigureAwait(false) is { } evidenceError)
        {
            return ToolError(IndependentJudgeError(evidenceError));
        }

        var key = string.IsNullOrWhiteSpace(request.IdempotencyKey) ? null : request.IdempotencyKey.Trim();
        if (key is not null)
        {
            return await ReplyThreadDurableAsync(
                callerItemId,
                threadId,
                message.Trim(),
                status,
                outcome!,
                summary,
                artifacts,
                modifiedFiles,
                request.DeliveryId,
                key,
                pureConversation,
                ct).ConfigureAwait(false);
        }

        if (!pureConversation && PrepareNewStructuredReply(callerItemId, threadId, request.DeliveryId) is { } preparationError)
        {
            return ToolError(preparationError);
        }

        var result = await RecordReplyAndWakeAsync(
            callerItemId,
            threadId,
            message.Trim(),
            status,
            isImplicitFallback: false,
            outcome: outcome,
            summary: summary,
            artifacts: artifacts,
            modifiedFiles: modifiedFiles,
            explicitDeliveryId: request.DeliveryId,
            pureConversation: pureConversation,
            ct: ct).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            return ToolError(result.Error ?? "Failed to reply to thread.");
        }

        if (result.JudgeEvidenceHeld)
        {
            return ToolError(IndependentJudgeError("Independent-judge confirmation is still pending; no final report was acknowledged."));
        }

        // Mirror the locally recorded reply with its exact delivery id and result.
        var publishedDeliveryId = result.BoundDeliveryId ?? request.DeliveryId;
        var publication = PublishStructuredReply(callerItemId, threadId, publishedDeliveryId, pureConversation, result);

        var foreignHostReport = result.RecipientItemId?.StartsWith("remote:", StringComparison.Ordinal) == true;
        var mirrorPublished = publication == CollabReportPublication.Published;
        var deliveryState = foreignHostReport
            ? (mirrorPublished ? "awaiting_mirror" : "failed")
            : result.DeliveryOutcome switch
            {
                ReplyDeliveryOutcome.Delivered => "delivered",
                ReplyDeliveryOutcome.DeliveredViaAwait => "delivered_via_await",
                ReplyDeliveryOutcome.AwaitingMirror => "awaiting_mirror",
                ReplyDeliveryOutcome.Failed => "failed",
                ReplyDeliveryOutcome.Ambiguous => "ambiguous",
                ReplyDeliveryOutcome.BatchedPendingSeal => "batched_pending_seal",
                ReplyDeliveryOutcome.QueuedForIdle => "queued_for_idle",
                _ => "skipped",
            };
        var recorded = result.BatchReport ? _ledger.Flush() : true;
        var delivered = result.DeliveryOutcome is ReplyDeliveryOutcome.Delivered or ReplyDeliveryOutcome.DeliveredViaAwait;
        var payload = new JsonObject
        {
            ["thread_id"] = threadId,
            ["round"] = result.Round,
            ["status"] = status,
            ["recorded"] = recorded,
            ["delivery"] = deliveryState,
            ["delivered_to"] = delivered ? result.RecipientItemId : null,
            ["recipient_session_id"] = result.RecipientItemId,
            ["wakeup_delivered"] = delivered,
            ["reply_id"] = result.MessageId,
            ["delivery_id"] = result.BoundDeliveryId,
            ["outcome"] = result.Outcome,
            ["summary"] = result.Summary,
            ["artifacts"] = ToJsonArray(result.Artifacts),
            ["modified_files"] = ToJsonArray(result.ModifiedFiles),
            ["exit_reason"] = result.ExitReason,
            ["structured_result"] = StructuredResultJson(result.Outcome, result.Summary, result.Artifacts, result.ModifiedFiles),
        };
        if (foreignHostReport)
        {
            payload["recipient_id"] = result.RecipientItemId;
            payload["local_publication"] = mirrorPublished ? "accepted" : "not_published";
            if (mirrorPublished)
            {
                payload["note"] = "Reply recorded; the originating computer receives it through its mirrored turn. No remote acknowledgment is implied.";
            }
            else
            {
                payload["delivery_error"] = publication == CollabReportPublication.TurnClosed
                    ? "mirror_turn_closed"
                    : "mirror_not_published";
                payload["note"] = publication == CollabReportPublication.TurnClosed
                    ? "Reply recorded in the host ledger, but its GUI turn had already ended; nothing was published to the originating computer. No remote acknowledgment is implied."
                    : "Reply recorded in the host ledger, but no live GUI turn accepted it for publication; nothing was published to the originating computer. No remote acknowledgment is implied.";
            }
        }
        else if (!recorded)
        {
            payload["delivery"] = "failed";
            payload["delivery_error"] = "storage_not_saved";
            payload["retryable"] = true;
            payload["note"] = "The report and batch state could not be saved; no wake was sent. After storage recovers, "
                + "call batch_seal again to persist the report and settle the batch once; do not resend the report.";
        }
        else if (result.StorageFailed)
        {
            payload["settlement_saved"] = false;
            payload["retryable"] = true;
            payload["note"] = "Reply recorded in thread, but the batch settlement could not be saved; no wake was sent. "
                + "After storage recovers, call batch_seal again; it will settle the batch once.";
        }
        else if (result.DeliveryOutcome == ReplyDeliveryOutcome.Ambiguous)
        {
            payload["recipient_id"] = result.RecipientItemId;
            payload["delivery_error"] = result.DeliveryError ?? "delivery_outcome_not_saved";
            payload["note"] = "Reply recorded in thread, but the wakeup delivery outcome could not be durably confirmed; do not resend it as a new report. The parent can read the recorded thread state with await_events.";
        }
        else if (result.DeliveryOutcome == ReplyDeliveryOutcome.Failed)
        {
            payload["recipient_id"] = result.RecipientItemId;
            payload["delivery_error"] = result.DeliveryError ?? "Wakeup prompt could not be delivered to the recipient session.";
            payload["note"] = "Reply recorded in thread, but wakeup prompt could not be delivered to the recipient session.";
        }
        else if (result.DeliveryOutcome == ReplyDeliveryOutcome.BatchedPendingSeal)
        {
            payload["note"] = "Reply recorded in thread; the owning batch sends its single aggregate wake when the batch settles.";
        }
        else if (result.DeliveryOutcome == ReplyDeliveryOutcome.QueuedForIdle)
        {
            payload["note"] = "Reply recorded in thread; the batch settled and its single aggregate wake is queued until the owner's terminal turn ends.";
        }
        else if (result.DeliveryOutcome == ReplyDeliveryOutcome.Skipped && result.BatchWakeAlreadyTriggered)
        {
            payload["note"] = "Reply recorded in thread; the batch aggregate wake had already been triggered by another settlement call, "
                + "so this call did not dispatch a wake or send a second one.";
        }
        else if (result.DeliveryOutcome == ReplyDeliveryOutcome.Skipped && result.RecipientItemId is not null)
        {
            payload["note"] = "Reply recorded in thread; recipient wake-up was skipped by policy.";
        }
        return ToolOk(payload);
    }

    private CollabReportPublication PublishStructuredReply(
        string callerItemId,
        string threadId,
        string? publishedDeliveryId,
        bool pureConversation,
        ReplyRecord result)
    {
        if (pureConversation || string.IsNullOrWhiteSpace(publishedDeliveryId))
        {
            return CollabReportPublication.NotAttempted;
        }
        return _sessions.Find(callerItemId)?.ReportStructuredResult(
            new CollabTurnRef(threadId, null, publishedDeliveryId),
            new AcpStructuredResultMessage
            {
                Outcome = result.Outcome,
                Summary = result.Summary,
                Artifacts = result.Artifacts.Count > 0 ? [.. result.Artifacts] : null,
                ModifiedFiles = result.ModifiedFiles.Count > 0 ? [.. result.ModifiedFiles] : null,
                DeliveryId = publishedDeliveryId,
                ExitReason = result.ExitReason,
            }) ?? CollabReportPublication.NotAttempted;
    }

    private const string ReplyThreadToolName = "reply_thread";

    private sealed record DurableReplyReservation(
        string EventId,
        long Seq,
        string ThreadId,
        string MessageId,
        int Round,
        bool Duplicate,
        string Message,
        string Status,
        string? Outcome,
        string Summary,
        IReadOnlyList<string> Artifacts,
        IReadOnlyList<string> ModifiedFiles,
        string? DeliveryId,
        string? ExitReason,
        string? TaskOwnerCallerId,
        string? TaskOwnerTaskId,
        bool TaskProjectionBlocked,
        bool PureConversation,
        JsonObject Payload);

    /// <summary>
    /// Records an explicit keyed report durably before acknowledging it: the event (and its idempotency key) is flushed
    /// first, then the thread/task projection happens, then any wakeup. A failed first write records nothing and returns
    /// an error. A retried key returns the original event and its stored structured result without appending or waking again.
    /// </summary>
    private async Task<JsonObject> ReplyThreadDurableAsync(
        string callerItemId,
        string threadId,
        string message,
        string status,
        string outcome,
        string summary,
        IReadOnlyList<string> artifacts,
        IReadOnlyList<string> modifiedFiles,
        string? requestedDeliveryId,
        string key,
        bool pureConversation,
        CancellationToken ct)
    {
        var deliveryId = requestedDeliveryId?.Trim();
        var responderBridge = _sessions.Find(callerItemId);

        DurableReplyReservation reservation;
        string? publicationDeferredEventId = null;
        var liveOwnerActive = false;
        lock (_ledger.Gate)
        {
            var existing = _ledger.FindIdempotentEvent(callerItemId, ReplyThreadToolName, key);
            if (existing is null && !pureConversation
                && PrepareNewStructuredReply(callerItemId, threadId, requestedDeliveryId) is { } preparationError)
            {
                return ToolError(preparationError);
            }
            if (!_ledger.Threads.TryGetValue(threadId, out var thread))
            {
                return ToolError($"Unknown collaboration thread '{threadId}'.");
            }
            if (!thread.ParticipantItemIds.Contains(callerItemId, StringComparer.Ordinal))
            {
                return ToolError($"You are not a participant of thread '{threadId}'.");
            }

            if (existing is not null)
            {
                if (string.Equals(existing.State, "reserving", StringComparison.Ordinal))
                {
                    // The first call with this key has not finished its durable write. Acknowledging it here would be a
                    // false success if that write fails, and mutating the thread here could duplicate it.
                    return ToolError("A report with this idempotency_key is still being saved; retry shortly.");
                }
                if (!string.IsNullOrWhiteSpace(existing.ThreadId)
                    && !string.Equals(existing.ThreadId, threadId, StringComparison.Ordinal))
                {
                    return ToolError($"idempotency_key '{key}' was already used for thread '{existing.ThreadId}'; use a new key for a different thread.");
                }
                var stored = ParseEventPayload(existing.Payload);
                var storedMessage = stored?["message"]?.GetValue<string>() ?? message;
                var durableSummary = stored?["summary"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(durableSummary)) durableSummary = storedMessage;
                liveOwnerActive = _ledger.IsEventPublicationDeferred(existing.EventId);
                reservation = new DurableReplyReservation(
                    existing.EventId,
                    existing.Seq,
                    string.IsNullOrWhiteSpace(existing.ThreadId) ? threadId : existing.ThreadId,
                    stored?["message_id"]?.GetValue<string>() ?? "",
                    stored?["round"]?.GetValue<int>() ?? thread.Hops,
                    Duplicate: true,
                    storedMessage,
                    stored?["status"]?.GetValue<string>() ?? status,
                    stored?["outcome"]?.GetValue<string>(),
                    durableSummary,
                    ParseStringArray(stored, "artifacts"),
                    ParseStringArray(stored, "modified_files"),
                    stored?["delivery_id"]?.GetValue<string>() ?? existing.DeliveryId,
                    stored?["exit_reason"]?.GetValue<string>(),
                    stored?["task_owner"]?.GetValue<string>(),
                    stored?["task_owner_task"]?.GetValue<string>(),
                    stored?["task_projection_blocked"]?.GetValue<bool>() ?? false,
                    stored?["pure_conversation"]?.GetValue<bool>() ?? false,
                    stored ?? []);
            }
            else
            {
                if (_ledger.IsStorePreserved)
                {
                    return ToolError("Could not save the report to the collaboration ledger because the existing store could not be safely read or round-tripped; nothing was recorded.");
                }

                var tracksActiveDelivery = responderBridge is { TracksActiveDelivery: true };
                var activeTurnDeliveryId = responderBridge?.ActiveTurnDeliveryId;
                var runningTasks = _ledger.Tasks.Values
                    .Where(t => t.ThreadId == threadId && t.TargetItemId == callerItemId && !t.IsFinished)
                    .OrderByDescending(t => t.UpdatedSeq)
                    .ToList();
                var admittedDeliveryId = tracksActiveDelivery ? activeTurnDeliveryId : null;
                var admittedOpen = !string.IsNullOrWhiteSpace(admittedDeliveryId)
                    && !HasFinalReportForDelivery(thread, admittedDeliveryId);
                if (!pureConversation && tracksActiveDelivery && !admittedOpen)
                {
                    return ToolError(TypedReportRequiresOpenTurn);
                }

                var taskProjectionBlocked = false;
                string? effectiveDeliveryId = null;
                string? taskOwnerCallerId = null;
                string? taskOwnerTaskId = null;
                string? settledRecipientId = null;

                if (!string.IsNullOrWhiteSpace(deliveryId))
                {
                    if (tracksActiveDelivery
                        && !string.IsNullOrWhiteSpace(admittedDeliveryId)
                        && !string.Equals(deliveryId, admittedDeliveryId, StringComparison.Ordinal))
                    {
                        return ToolError($"delivery_id '{deliveryId}' is not the active turn; the admitted delivery is '{admittedDeliveryId}'.");
                    }
                    if (_ledger.IsDeliveryClaimedByOther(deliveryId))
                    {
                        return ToolError($"delivery_id '{deliveryId}' is already being settled by another report; no reply was recorded.");
                    }
                    var bound = _ledger.FindPendingByDelivery(callerItemId, threadId, deliveryId);
                    if (bound is not null)
                    {
                        effectiveDeliveryId = bound.DeliveryId;
                        taskOwnerCallerId = bound.CallerItemId;
                        taskOwnerTaskId = bound.TaskId;
                        settledRecipientId = bound.CallerItemId;
                    }
                    else
                    {
                        var anchored = runningTasks.FirstOrDefault(t =>
                            string.Equals(t.ResultDeliveryId, deliveryId, StringComparison.Ordinal)
                            || string.Equals(t.DeliveryId, deliveryId, StringComparison.Ordinal));
                        if (anchored is not null)
                        {
                            effectiveDeliveryId = deliveryId;
                            taskOwnerCallerId = anchored.CallerItemId;
                            taskOwnerTaskId = anchored.TaskId;
                            settledRecipientId = anchored.CallerItemId;
                        }
                        else if (_ledger.Tasks.Values.Any(t =>
                                     t.ThreadId == threadId
                                     && t.TargetItemId == callerItemId
                                     && t.IsFinished
                                     && (string.Equals(t.ResultDeliveryId, deliveryId, StringComparison.Ordinal)
                                         || string.Equals(t.DeliveryId, deliveryId, StringComparison.Ordinal))))
                        {
                            return ToolError($"delivery_id '{deliveryId}' was already settled for this turn; a new turn needs a new delivery.");
                        }
                        else if (tracksActiveDelivery
                            && admittedOpen
                            && string.Equals(deliveryId, admittedDeliveryId, StringComparison.Ordinal)
                            && _ledger.FindSettledPendingByDelivery(callerItemId, threadId, deliveryId) is { } prior)
                        {
                            effectiveDeliveryId = deliveryId;
                            taskOwnerCallerId = prior.CallerItemId;
                            taskOwnerTaskId = prior.TaskId;
                            settledRecipientId = prior.CallerItemId;
                        }
                        else
                        {
                            return ToolError($"delivery_id '{deliveryId}' is not an open delivery for this thread; no reply was recorded.");
                        }
                    }
                }
                else if (!pureConversation && tracksActiveDelivery)
                {
                    // Resolve the admitted foreground turn before flushing so later requests cannot be stolen.
                    var pending = _ledger.FindPendingByDelivery(callerItemId, threadId, admittedDeliveryId!);
                    if (pending is not null)
                    {
                        if (_ledger.IsDeliveryClaimedByOther(pending.DeliveryId))
                        {
                            taskProjectionBlocked = true;
                            taskOwnerCallerId = pending.CallerItemId;
                            taskOwnerTaskId = pending.TaskId;
                        }
                        else
                        {
                            effectiveDeliveryId = pending.DeliveryId;
                            taskOwnerCallerId = pending.CallerItemId;
                            taskOwnerTaskId = pending.TaskId;
                            settledRecipientId = pending.CallerItemId;
                        }
                    }
                    else if (_ledger.IsDeliveryClaimedByOther(admittedDeliveryId))
                    {
                        taskProjectionBlocked = true;
                    }
                    else
                    {
                        effectiveDeliveryId = admittedDeliveryId;
                        var prior = _ledger.FindSettledPendingByDelivery(callerItemId, threadId, admittedDeliveryId!);
                        if (prior is not null)
                        {
                            taskOwnerCallerId = prior.CallerItemId;
                            taskOwnerTaskId = prior.TaskId;
                            settledRecipientId = prior.CallerItemId;
                        }
                        else if (runningTasks.FirstOrDefault(t =>
                            string.Equals(t.ResultDeliveryId, admittedDeliveryId, StringComparison.Ordinal)
                            || string.Equals(t.DeliveryId, admittedDeliveryId, StringComparison.Ordinal)) is { } task)
                        {
                            taskOwnerCallerId = task.CallerItemId;
                            taskOwnerTaskId = task.TaskId;
                            settledRecipientId = task.CallerItemId;
                        }
                    }
                }
                else if (!pureConversation && runningTasks.Count == 1)
                {
                    var task = runningTasks[0];
                    var pending = _ledger.FindPendingForTaskOrCaller(callerItemId, threadId, task.TaskId, task.CallerItemId);
                    if (pending is not null)
                    {
                        if (_ledger.IsDeliveryClaimedByOther(pending.DeliveryId))
                        {
                            // Another durable writer already holds this turn; persist the blocked decision so neither
                            // this projection nor any replay can finish the claimed task.
                            taskProjectionBlocked = true;
                            taskOwnerCallerId = pending.CallerItemId;
                            taskOwnerTaskId = pending.TaskId;
                        }
                        else
                        {
                            effectiveDeliveryId = pending.DeliveryId;
                            taskOwnerCallerId = pending.CallerItemId;
                            taskOwnerTaskId = pending.TaskId;
                            settledRecipientId = pending.CallerItemId;
                        }
                    }
                    else
                    {
                        var anchor = string.IsNullOrWhiteSpace(task.ResultDeliveryId) ? task.DeliveryId : task.ResultDeliveryId;
                        if (!string.IsNullOrWhiteSpace(anchor))
                        {
                            if (_ledger.IsDeliveryClaimedByOther(anchor))
                            {
                                taskProjectionBlocked = true;
                                taskOwnerCallerId = task.CallerItemId;
                                taskOwnerTaskId = task.TaskId;
                            }
                            else
                            {
                                effectiveDeliveryId = anchor;
                                taskOwnerCallerId = task.CallerItemId;
                                taskOwnerTaskId = task.TaskId;
                                settledRecipientId = task.CallerItemId;
                            }
                        }
                    }
                }
                else if (!pureConversation)
                {
                    // Resolve any open turn now, before the flush. A delivery that arrives while this write is pending
                    // belongs to a later request, not to this report.
                    PendingExpectation? bound = null;
                    if (runningTasks.Count > 1)
                    {
                        var runningTaskIds = runningTasks.Select(t => t.TaskId).ToHashSet(StringComparer.Ordinal);
                        bound = _ledger.FindPendingForRunningTasks(callerItemId, threadId, runningTaskIds);
                    }
                    if (bound is null && !string.IsNullOrWhiteSpace(activeTurnDeliveryId))
                    {
                        bound = _ledger.FindPendingByDelivery(callerItemId, threadId, activeTurnDeliveryId);
                    }
                    if (bound is null)
                    {
                        bound = _ledger.FindPendingForExplicitSettlement(callerItemId, threadId, null);
                    }
                    if (bound is not null && _ledger.IsDeliveryClaimedByOther(bound.DeliveryId))
                    {
                        taskProjectionBlocked = true;
                        taskOwnerCallerId = bound.CallerItemId;
                        taskOwnerTaskId = bound.TaskId;
                    }
                    else if (bound is not null)
                    {
                        effectiveDeliveryId = bound.DeliveryId;
                        taskOwnerCallerId = bound.CallerItemId;
                        taskOwnerTaskId = bound.TaskId;
                        settledRecipientId = bound.CallerItemId;
                    }
                }

                var recipientId = !string.IsNullOrWhiteSpace(settledRecipientId)
                    && !string.Equals(settledRecipientId, callerItemId, StringComparison.Ordinal)
                    && thread.ParticipantItemIds.Contains(settledRecipientId, StringComparer.Ordinal)
                        ? settledRecipientId
                        : ResolveReplyRecipientLocked(thread, callerItemId);
                if (!pureConversation && !taskProjectionBlocked
                    && outcome is not (CollabResults.Continue or CollabResults.NeedsInput or CollabResults.Blocked)
                    && HasUnresolvedIndependentJudgeEvidence(callerItemId, effectiveDeliveryId, threadId, taskOwnerTaskId))
                {
                    return ToolError(IndependentJudgeError("Independent-judge confirmation is still pending; no final report was recorded."));
                }
                var messageId = _ledger.NextId("msg");
                var round = thread.Hops + 1;
                var exitReason = CollabResults.ExitReasonForOutcome(outcome);
                var eventPayload = new JsonObject
                {
                    ["message"] = message,
                    ["status"] = status,
                    ["round"] = round,
                    ["message_id"] = messageId,
                    ["recipient"] = recipientId,
                    ["outcome"] = outcome,
                    ["summary"] = summary,
                    ["artifacts"] = ToJsonArray(artifacts),
                    ["modified_files"] = ToJsonArray(modifiedFiles),
                    ["delivery_id"] = effectiveDeliveryId,
                    ["exit_reason"] = exitReason,
                    ["task_owner"] = taskOwnerCallerId,
                    ["task_owner_task"] = taskOwnerTaskId,
                    ["task_projection_blocked"] = taskProjectionBlocked ? true : null,
                    ["pure_conversation"] = pureConversation ? true : null,
                };
                CollabInboxEvent created;
                try
                {
                    created = _ledger.AppendEvent(
                        recipientId ?? callerItemId,
                        callerItemId,
                        "report",
                        threadId,
                        taskId: taskOwnerTaskId,
                        deliveryId: effectiveDeliveryId,
                        // "reserving" is not an acknowledgement: a concurrent retry must wait until the flush succeeds.
                        state: "reserving",
                        payload: eventPayload.ToJsonString(),
                        tool: ReplyThreadToolName,
                        idempotencyKey: key);
                }
                catch (InvalidOperationException ex)
                {
                    return ToolError(ex.Message);
                }
                if (!_ledger.TryClaimDelivery(created.EventId, effectiveDeliveryId))
                {
                    _ledger.RemoveEvent(created.EventId);
                    return ToolError($"delivery_id '{effectiveDeliveryId}' is already being settled by another report; no reply was recorded.");
                }
                _ledger.DeferEventPublication(created.EventId);
                publicationDeferredEventId = created.EventId;
                reservation = new DurableReplyReservation(
                    created.EventId,
                    created.Seq,
                    threadId,
                    messageId,
                    round,
                    Duplicate: false,
                    message,
                    status,
                    outcome,
                    summary,
                    artifacts,
                    modifiedFiles,
                    effectiveDeliveryId,
                    exitReason,
                    taskOwnerCallerId,
                    taskOwnerTaskId,
                    taskProjectionBlocked,
                    pureConversation,
                    eventPayload);
            }
        }

        // A live writer still owns this event's projection and wake/mirror delivery; return the deduplicated receipt
        // without stealing projection, releasing its delivery claim, or dispatching a second notification.
        if (reservation.Duplicate && liveOwnerActive)
        {
            return BuildDurableReplyReplay(reservation, reservation.Round);
        }

        // A replay for an earlier delivery must leave the newer turn untouched, including when the original event
        // reached disk before its thread projection did.
        if (reservation.Duplicate
            && ConflictingReplyDeliveryId(reservation.ThreadId, reservation.DeliveryId, responderBridge?.ActiveCollabTurn) is not null)
        {
            return BuildDurableReplyReplay(reservation, reservation.Round);
        }

        var recipientBeforeProjection = reservation.Payload["recipient"]?.GetValue<string>()?.StartsWith("remote:", StringComparison.Ordinal) == true;
        var releasePublicationAfterMirror = publicationDeferredEventId is not null && recipientBeforeProjection;
        var recordReplyCompleted = false;
        var judgeEvidenceHeld = false;
        ReplyRecord result;
        try
        {
            if (!reservation.Duplicate)
            {
                if (!_ledger.Flush())
                {
                    lock (_ledger.Gate) { _ledger.RemoveEvent(reservation.EventId); }
                    return ToolError("Could not save the report to the collaboration ledger; nothing was recorded. Retry with the same idempotency_key.");
                }
                lock (_ledger.Gate)
                {
                    _ledger.TrySetEventState(reservation.EventId, "recorded");
                }
            }

            result = await RecordReplyAndWakeAsync(
                callerItemId,
                reservation.ThreadId,
                reservation.Message,
                reservation.Status,
                isImplicitFallback: false,
                outcome: reservation.Outcome,
                summary: reservation.Summary,
                artifacts: reservation.Artifacts,
                modifiedFiles: reservation.ModifiedFiles,
                resolvedDeliveryId: reservation.DeliveryId,
                settlementResolved: true,
                linkedCallerItemId: reservation.TaskOwnerCallerId,
                linkedTaskId: reservation.TaskOwnerTaskId,
                recipientOverride: reservation.Payload["recipient"]?.GetValue<string>(),
                pureConversation: reservation.PureConversation,
                taskProjectionBlocked: reservation.TaskProjectionBlocked,
                durableEventId: reservation.EventId,
                messageId: string.IsNullOrWhiteSpace(reservation.MessageId) ? null : reservation.MessageId,
                reservedRound: reservation.Round,
                dispatch: !reservation.Duplicate,
                deferDurableDeliveryState: recipientBeforeProjection,
                ct: ct).ConfigureAwait(false);
            recordReplyCompleted = true;
            judgeEvidenceHeld = result.JudgeEvidenceHeld;
        }
        finally
        {
            if (publicationDeferredEventId is not null && !judgeEvidenceHeld && (!releasePublicationAfterMirror || !recordReplyCompleted))
            {
                FinishDurableEventPublication(publicationDeferredEventId);
            }
        }
        if (!result.Succeeded)
        {
            if (publicationDeferredEventId is not null && releasePublicationAfterMirror)
            {
                FinishDurableEventPublication(publicationDeferredEventId);
            }
            return ToolError(result.Error ?? "Failed to reply to thread.");
        }

        if (judgeEvidenceHeld)
        {
            lock (_ledger.Gate) { _ledger.ReleaseEventPublication(reservation.EventId); }
            return ToolError(IndependentJudgeError("Independent-judge confirmation is still pending; no final report was acknowledged."));
        }

        var recipient = reservation.Payload["recipient"]?.GetValue<string>();
        var storedOutcome = reservation.Outcome;
        var storedSummary = reservation.Summary;
        var structuredResult = StructuredResultJson(storedOutcome, storedSummary, reservation.Artifacts, reservation.ModifiedFiles);
        var foreignHostReport = recipient?.StartsWith("remote:", StringComparison.Ordinal) == true;
        var publishedDeliveryId = result.BoundDeliveryId ?? reservation.DeliveryId;
        (CollabReportPublication Publication, bool MirrorPublished, string DeliveryState, string PublicationError, string LocalPublication) PublishAndPersistMirrorOutcome()
        {
            var mirrorPublicationAllowed = !foreignHostReport || result.DeliveryOutcome == ReplyDeliveryOutcome.AwaitingMirror;
            var attemptedPublication = reservation.Duplicate || !mirrorPublicationAllowed
                ? CollabReportPublication.NotAttempted
                : PublishStructuredReply(callerItemId, reservation.ThreadId, publishedDeliveryId, pureConversation: false, result);
            var published = attemptedPublication == CollabReportPublication.Published;
            var state = foreignHostReport && result.DeliveryOutcome == ReplyDeliveryOutcome.AwaitingMirror
                ? (published ? "awaiting_mirror" : "failed")
                : result.DeliveryOutcome switch
                {
                    ReplyDeliveryOutcome.Delivered => "delivered",
                    ReplyDeliveryOutcome.DeliveredViaAwait => "delivered_via_await",
                    ReplyDeliveryOutcome.AwaitingMirror => "awaiting_mirror",
                    ReplyDeliveryOutcome.Failed => "failed",
                    ReplyDeliveryOutcome.Ambiguous => "ambiguous",
                    ReplyDeliveryOutcome.BatchedPendingSeal => "batched_pending_seal",
                    ReplyDeliveryOutcome.QueuedForIdle => "queued_for_idle",
                    _ => "skipped",
                };
            var error = attemptedPublication == CollabReportPublication.TurnClosed
                ? "mirror_turn_closed"
                : attemptedPublication == CollabReportPublication.NotAttempted && result.DeliveryError is not null
                    ? result.DeliveryError
                    : "mirror_not_published";
            var localPublication = published ? "accepted" : "not_published";
            if (!reservation.Duplicate && foreignHostReport)
            {
                var outcomePersisted = SetDurableEventState(
                    reservation.EventId,
                    state == "failed" ? "failed" : "skipped",
                    state,
                    localPublication,
                    published ? null : error);
                if (!outcomePersisted)
                {
                    state = "ambiguous";
                    error = "mirror_outcome_not_saved";
                    localPublication = "unknown";
                    SetDurableEventState(reservation.EventId, "ambiguous", state, localPublication, error);
                }
            }
            return (attemptedPublication, published, state, error, localPublication);
        }

        var mirrorOutcome = releasePublicationAfterMirror
            ? PublishAndPersistMirrorOutcomeWithRelease()
            : PublishAndPersistMirrorOutcome();
        var publication = mirrorOutcome.Publication;
        var mirrorPublished = mirrorOutcome.MirrorPublished;
        var deliveryState = mirrorOutcome.DeliveryState;
        var publicationError = mirrorOutcome.PublicationError;
        var localPublication = mirrorOutcome.LocalPublication;

        (CollabReportPublication Publication, bool MirrorPublished, string DeliveryState, string PublicationError, string LocalPublication) PublishAndPersistMirrorOutcomeWithRelease()
        {
            try
            {
                return PublishAndPersistMirrorOutcome();
            }
            finally
            {
                if (publicationDeferredEventId is not null)
                {
                    FinishDurableEventPublication(publicationDeferredEventId);
                }
            }
        }
        if (reservation.Duplicate)
        {
            // A duplicate may recover a projection lost in the crash window, but it never dispatches a wakeup.
            _ledger.Flush();
            return BuildDurableReplyReplay(reservation, result.Round);
        }
        var delivered = result.DeliveryOutcome is ReplyDeliveryOutcome.Delivered or ReplyDeliveryOutcome.DeliveredViaAwait;
        var payload = new JsonObject
        {
            ["thread_id"] = reservation.ThreadId,
            ["round"] = result.Round,
            ["status"] = reservation.Status,
            ["recorded"] = true,
            ["deduplicated"] = false,
            ["event_id"] = reservation.EventId,
            ["seq"] = reservation.Seq,
            ["delivery"] = deliveryState,
            ["delivered_to"] = delivered ? result.RecipientItemId : null,
            ["recipient_session_id"] = result.RecipientItemId,
            ["wakeup_delivered"] = delivered,
            ["reply_id"] = result.MessageId ?? reservation.MessageId,
            ["delivery_id"] = result.BoundDeliveryId,
            ["outcome"] = storedOutcome,
            ["summary"] = storedSummary,
            ["artifacts"] = ToJsonArray(reservation.Artifacts),
            ["modified_files"] = ToJsonArray(reservation.ModifiedFiles),
            ["exit_reason"] = reservation.ExitReason,
            ["structured_result"] = structuredResult,
        };
        if (foreignHostReport)
        {
            payload["recipient_id"] = result.RecipientItemId;
            payload["local_publication"] = localPublication;
            if (deliveryState == "ambiguous")
            {
                payload["delivery_error"] = publicationError;
                payload["note"] = "Reply recorded durably, but the mirror publication outcome could not be durably confirmed; do not resend it as a new report. The parent can read the recorded thread state with await_events.";
            }
            else if (mirrorPublished)
            {
                payload["note"] = "Reply recorded durably; the originating computer receives it through its mirrored turn. No remote acknowledgment is implied.";
            }
            else
            {
                payload["delivery_error"] = publicationError;
                payload["note"] = publicationError == "dispatch_marker_not_saved"
                    ? "Reply recorded durably; mirror publication was not attempted because its dispatch marker could not be saved. The parent can read the recorded thread state with await_events."
                    : publication == CollabReportPublication.TurnClosed
                        ? "Reply recorded durably in the host ledger, but its GUI turn had already ended; nothing was published to the originating computer. No remote acknowledgment is implied."
                        : "Reply recorded durably in the host ledger, but no live GUI turn accepted it for publication; nothing was published to the originating computer. No remote acknowledgment is implied.";
            }
        }
        else if (result.StorageFailed)
        {
            payload["settlement_saved"] = false;
            payload["retryable"] = true;
            payload["note"] = "Reply recorded durably, but the batch settlement could not be saved; no wake was sent. "
                + "After storage recovers, call batch_seal again; it will settle the batch once.";
        }
        else if (result.DeliveryOutcome == ReplyDeliveryOutcome.Ambiguous)
        {
            payload["recipient_id"] = result.RecipientItemId;
            payload["delivery_error"] = result.DeliveryError ?? "delivery_outcome_not_saved";
            payload["note"] = "Reply recorded durably, but the wakeup delivery outcome could not be durably confirmed; do not resend it as a new report. The parent can read the recorded thread state with await_events.";
        }
        else if (result.DeliveryOutcome == ReplyDeliveryOutcome.Failed)
        {
            payload["recipient_id"] = result.RecipientItemId;
            payload["delivery_error"] = result.DeliveryError ?? "Wakeup prompt could not be delivered to the recipient session.";
            payload["note"] = "Reply recorded durably, but the wakeup prompt could not be delivered to the recipient session.";
        }
        else if (result.DeliveryOutcome == ReplyDeliveryOutcome.BatchedPendingSeal)
        {
            payload["note"] = "Reply recorded durably; the owning batch sends its single aggregate wake when the batch settles.";
        }
        else if (result.DeliveryOutcome == ReplyDeliveryOutcome.QueuedForIdle)
        {
            payload["note"] = "Reply recorded durably; the batch settled and its single aggregate wake is queued until the owner's terminal turn ends.";
        }
        else if (result.DeliveryOutcome == ReplyDeliveryOutcome.Skipped && result.BatchWakeAlreadyTriggered)
        {
            payload["note"] = "Reply recorded durably; the batch aggregate wake had already been triggered by another settlement call, "
                + "so this call did not dispatch a wake or send a second one. The parent can read the recorded thread state with await_events.";
        }
        else if (result.DeliveryError == "dispatch_marker_not_saved")
        {
            payload["note"] = "Reply recorded durably; the wakeup was not attempted because its dispatch marker could not be saved. The parent can read the recorded thread state with await_events.";
        }
        else if (result.DeliveryOutcome == ReplyDeliveryOutcome.Skipped && result.RecipientItemId is not null)
        {
            payload["note"] = "Reply recorded durably; recipient wake-up was skipped by policy. The parent can read the recorded thread state with await_events.";
        }
        return ToolOk(payload);
    }

    private JsonObject BuildDurableReplyReplay(DurableReplyReservation reservation, int round)
    {
        var recipient = reservation.Payload["recipient"]?.GetValue<string>();
        var foreignHostReport = recipient?.StartsWith("remote:", StringComparison.Ordinal) == true;
        var (state, storedPayload, liveOwnerActive) = ReadEventStateAndPayload(reservation.EventId);
        var effectiveState = state ?? "recorded";
        var eventPayload = storedPayload ?? reservation.Payload;
        var inFlightBeforeDispatch = liveOwnerActive
            && string.Equals(effectiveState, "recorded", StringComparison.Ordinal)
            && eventPayload?["delivery"]?.GetValue<string>() is not ("batched_pending_seal" or "queued_for_idle");
        var delivery = inFlightBeforeDispatch
            ? "ambiguous"
            : DeliveryStateFromEvent(effectiveState, eventPayload);
        var duplicateDelivered = delivery is "delivered" or "delivered_via_await";
        var duplicate = new JsonObject
        {
            ["thread_id"] = reservation.ThreadId,
            ["round"] = round,
            ["status"] = reservation.Status,
            ["recorded"] = true,
            ["deduplicated"] = true,
            ["event_id"] = reservation.EventId,
            ["seq"] = reservation.Seq,
            ["delivery"] = delivery,
            ["delivered_to"] = duplicateDelivered ? recipient : null,
            ["recipient_session_id"] = recipient,
            ["wakeup_delivered"] = duplicateDelivered,
            ["reply_id"] = reservation.MessageId,
            ["delivery_id"] = reservation.DeliveryId,
            ["outcome"] = reservation.Outcome,
            ["summary"] = reservation.Summary,
            ["artifacts"] = ToJsonArray(reservation.Artifacts),
            ["modified_files"] = ToJsonArray(reservation.ModifiedFiles),
            ["exit_reason"] = reservation.ExitReason,
            ["structured_result"] = StructuredResultJson(reservation.Outcome, reservation.Summary, reservation.Artifacts, reservation.ModifiedFiles),
        };
        if (foreignHostReport)
        {
            duplicate["recipient_id"] = recipient;
            duplicate["local_publication"] = eventPayload?["local_publication"]?.GetValue<string>()
                ?? (delivery == "ambiguous" ? "unknown" : "not_published");
        }
        duplicate["note"] = effectiveState switch
        {
            "ambiguous" or "dispatching" => foreignHostReport
                ? "The original report was recorded and mirror publication may have completed when the app stopped; its outcome is unconfirmed and it was not resent. The parent can read the recorded thread state with await_events."
                : "The original report was recorded and a wakeup was in flight when the app stopped; its outcome is unconfirmed and it was not resent. The parent can read the recorded thread state with await_events.",
            "recorded" when delivery == "queued_for_idle" => "Duplicate report (same idempotency_key): the original event was returned; the batch aggregate wake remains the only wake and no second one was sent.",
            "recorded" when delivery == "batched_pending_seal" => "Duplicate report (same idempotency_key): the original event was returned; the owning batch still controls the wake and no second one was sent.",
            "recorded" when inFlightBeforeDispatch => foreignHostReport
                ? "Duplicate report (same idempotency_key): the original report is recorded and mirror publication is still in flight; it was not resent. The parent can read the recorded thread state with await_events."
                : "Duplicate report (same idempotency_key): the original report is recorded and its projection and delivery are still in flight; it was not resent. The parent can read the recorded thread state with await_events.",
            "recorded" => foreignHostReport
                ? "The original report is recorded but mirror publication was never attempted; it was not resent. The parent can read the recorded thread state with await_events."
                : "The original report is recorded but no wakeup was ever dispatched; it was not resent. The parent can read the recorded thread state with await_events.",
            _ => "Duplicate report (same idempotency_key): the original event was returned; no second message or wakeup was sent.",
        };
        return ToolOk(duplicate);
    }

    private static IReadOnlyList<string> ParseStringArray(JsonObject? payload, string key)
    {
        if (payload?[key] is not JsonArray arr) return [];
        var values = new List<string>();
        foreach (var item in arr)
        {
            if (item is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text))
            {
                values.Add(text);
            }
        }
        return values;
    }

    private static JsonObject? ParseEventPayload(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload)) return null;
        try
        {
            using var document = JsonDocument.Parse(payload);
            return document.RootElement.ValueKind == JsonValueKind.Object
                ? EventObjectFromElement(document.RootElement)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Builds an event payload with last-write-wins properties. Constructing a <see cref="JsonObject"/> straight from
    /// the document throws on duplicate property names as soon as a property is removed or replaced.
    /// </summary>
    private static JsonObject EventObjectFromElement(JsonElement element)
    {
        var obj = new JsonObject();
        foreach (var property in element.EnumerateObject()) obj[property.Name] = EventElementToNode(property.Value);
        return obj;
    }

    private static JsonNode? EventElementToNode(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => EventObjectFromElement(element),
        JsonValueKind.Array => new JsonArray([.. element.EnumerateArray().Select(EventElementToNode).ToArray<JsonNode?>()]),
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        _ => JsonNode.Parse(element.GetRawText()),
    };

    private (string? State, JsonObject? Payload, bool LiveOwnerActive) ReadEventStateAndPayload(string eventId)
    {
        lock (_ledger.Gate)
        {
            var found = _ledger.FindEvent(eventId);
            var liveOwner = _ledger.IsEventPublicationDeferred(eventId);
            return found is null ? (null, null, false) : (found.State, ParseEventPayload(found.Payload), liveOwner);
        }
    }

    private void UpdateDurableEventPayloadLocked(string eventId, Action<JsonObject> mutate)
    {
        if (_ledger.FindEvent(eventId) is not { } existing) return;
        var payload = ParseEventPayload(existing.Payload) ?? new JsonObject();
        mutate(payload);
        _ledger.TrySetEventState(eventId, existing.State, payload.ToJsonString());
    }

    private bool SetDurableEventState(
        string eventId,
        string state,
        string? delivery = null,
        string? localPublication = null,
        string? deliveryError = null)
    {
        lock (_ledger.Gate)
        {
            string? updatedPayload = null;
            if ((!string.IsNullOrWhiteSpace(delivery) || !string.IsNullOrWhiteSpace(localPublication) || !string.IsNullOrWhiteSpace(deliveryError))
                && _ledger.FindEvent(eventId) is { } existing)
            {
                var payload = ParseEventPayload(existing.Payload) ?? new JsonObject();
                if (!string.IsNullOrWhiteSpace(delivery)) payload["delivery"] = delivery;
                if (!string.IsNullOrWhiteSpace(localPublication)) payload["local_publication"] = localPublication;
                if (!string.IsNullOrWhiteSpace(deliveryError)) payload["delivery_error"] = deliveryError;
                updatedPayload = payload.ToJsonString();
            }
            _ledger.TrySetEventState(eventId, state, updatedPayload);
        }
        return _ledger.Flush();
    }

    private void FinishDurableEventPublication(string eventId)
    {
        var madeAmbiguous = false;
        lock (_ledger.Gate)
        {
            if (_ledger.FindEvent(eventId) is { } existing
                && string.Equals(existing.State, "dispatching", StringComparison.Ordinal))
            {
                _ledger.TrySetEventState(eventId, "ambiguous");
                madeAmbiguous = true;
            }
            _ledger.ReleaseDeliveryClaim(eventId);
            _ledger.ReleaseEventPublication(eventId);
        }
        if (madeAmbiguous) _ledger.Flush();
    }

    private static string DeliveryStateFromEvent(string state, JsonObject? payload = null) => state switch
    {
        "delivered" => string.Equals(payload?["delivery"]?.GetValue<string>(), "delivered_via_await", StringComparison.Ordinal)
            ? "delivered_via_await"
            : "delivered",
        "delivered_via_await" => "delivered_via_await",
        "failed" => "failed",
        "ambiguous" or "dispatching" => "ambiguous",
        "skipped" => string.Equals(payload?["delivery"]?.GetValue<string>(), "awaiting_mirror", StringComparison.Ordinal)
            ? "awaiting_mirror"
            : "skipped",
        "recorded" => payload?["delivery"]?.GetValue<string>() is "batched_pending_seal" or "queued_for_idle"
            ? payload["delivery"]!.GetValue<string>()
            : "skipped",
        _ => "skipped",
    };

    public async Task<JsonObject> AwaitEventsAsync(
        string callerItemId,
        IReadOnlyCollection<string> ids,
        int timeoutSeconds,
        CancellationToken ct,
        long? afterSeq = null)
    {
        if (afterSeq is { } cursor)
        {
            return ReadDurableEvents(callerItemId, ids, Math.Max(0, cursor));
        }

        var watched = new HashSet<string>(ids, StringComparer.Ordinal);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(timeoutSeconds);

        while (true)
        {
            EventWaiter? waiter = null;
            AwaitSnapshot snap;
            lock (_ledger.Gate)
            {
                snap = BuildAwaitSnapshotLocked(callerItemId, watched);
                var done = snap.HasUpdate || !snap.HasPending || DateTimeOffset.UtcNow >= deadline;
                if (done)
                {
                    _ledger.MarkSeen(callerItemId, snap.Reported);
                }
                else
                {
                    // Registered under the same lock as the snapshot, so no change can slip in between.
                    waiter = new EventWaiter(
                        callerItemId,
                        watched,
                        new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously),
                        ct);
                    _ledger.Waiters.Add(waiter);
                }
            }

            if (waiter is null)
            {
                return FinishAwait(callerItemId, snap);
            }

            try
            {
                var remaining = deadline - DateTimeOffset.UtcNow;
                if (remaining > TimeSpan.Zero)
                {
                    await waiter.Tcs.Task.WaitAsync(remaining, ct).ConfigureAwait(false);
                }
            }
            catch (TimeoutException)
            {
                // Fall through: the next loop iteration takes a final snapshot past the deadline and returns it.
            }
            finally
            {
                lock (_ledger.Gate) { _ledger.Waiters.Remove(waiter); }
            }
        }
    }

    private JsonObject FinishAwait(string callerItemId, AwaitSnapshot snap)
    {
        if (snap.HasUpdate)
        {
            CancelConsumedWakeups(callerItemId, snap.ObservedThreadSeqs, snap.ObservedTaskSeqs);
        }
        if (!snap.HasUpdate && !snap.HasPending)
        {
            snap.Payload["note"] = "Nothing is pending for this session: no delegated task is still running and no thread awaits a reply.";
        }
        return ToolOk(snap.Payload);
    }

    private sealed record AwaitSnapshot(
        JsonObject Payload,
        bool HasUpdate,
        bool HasPending,
        List<(string Id, long Seq)> Reported,
        Dictionary<string, long> ObservedThreadSeqs,
        Dictionary<string, long> ObservedTaskSeqs);

    private const int MaxEventsPerRead = 200;

    private sealed record DurableEventSnapshot(
        string EventId,
        long Seq,
        string Kind,
        string State,
        string OwnerItemId,
        string? ActorItemId,
        DateTimeOffset At,
        string? ThreadId,
        string? TaskId,
        string? DeliveryId,
        string? Payload);

    /// <summary>
    /// The opt-in cursor view of await_events: durable events owned by <paramref name="callerItemId"/> with a sequence
    /// after <paramref name="afterSeq"/>. It never waits, never marks the legacy seen state and never consumes a wakeup,
    /// so a fresh session can recover reports recorded before a restart. IDs of other sessions are reported as unknown.
    /// </summary>
    private JsonObject ReadDurableEvents(string callerItemId, IReadOnlyCollection<string> ids, long afterSeq)
    {
        var watched = new HashSet<string>(ids, StringComparer.Ordinal);
        List<DurableEventSnapshot> events;
        List<string> unknown;
        bool storePreserved;
        bool futureVersion;
        lock (_ledger.Gate)
        {
            storePreserved = _ledger.IsStorePreserved;
            futureVersion = _ledger.HasUnsupportedFutureDocument;
            if (storePreserved)
            {
                events = [];
                unknown = [];
            }
            else
            {
                HashSet<string> known = [with(StringComparer.Ordinal)];
                foreach (var task in _ledger.Tasks.Values)
                {
                    if (string.Equals(task.CallerItemId, callerItemId, StringComparison.Ordinal)) known.Add(task.TaskId);
                }
                foreach (var thread in _ledger.Threads.Values)
                {
                    if (thread.ParticipantItemIds.Contains(callerItemId, StringComparer.Ordinal)) known.Add(thread.ThreadId);
                }
                foreach (var e in _ledger.Inbox)
                {
                    if (!string.Equals(e.OwnerItemId, callerItemId, StringComparison.Ordinal)
                        || string.Equals(e.State, "reserving", StringComparison.Ordinal))
                    {
                        continue;
                    }
                    if (!string.IsNullOrWhiteSpace(e.ThreadId)) known.Add(e.ThreadId);
                    if (!string.IsNullOrWhiteSpace(e.TaskId)
                        && (!_ledger.Tasks.TryGetValue(e.TaskId, out var ownedTask)
                            || string.Equals(ownedTask.CallerItemId, callerItemId, StringComparison.Ordinal)))
                    {
                        known.Add(e.TaskId);
                    }
                }
                unknown = ids.Where(id => !known.Contains(id)).Distinct(StringComparer.Ordinal).ToList();

                List<CollabInboxEvent> rawEvents;
                if (watched.Count == 0)
                {
                    rawEvents = _ledger.ReadEventsAfter(callerItemId, afterSeq, MaxEventsPerRead, filterIds: null);
                }
                else
                {
                    HashSet<string> allowedFilter = [with(StringComparer.Ordinal)];
                    foreach (var id in watched)
                    {
                        if (known.Contains(id)) allowedFilter.Add(id);
                    }
                    rawEvents = allowedFilter.Count == 0
                        ? []
                        : _ledger.ReadEventsAfter(callerItemId, afterSeq, MaxEventsPerRead, allowedFilter);
                }

                events = new List<DurableEventSnapshot>(rawEvents.Count);
                foreach (var e in rawEvents)
                {
                    // Guard against disclosing an unrelated caller's task id if a 3-party thread race tagged one.
                    var visibleTaskId = !string.IsNullOrWhiteSpace(e.TaskId)
                        && (!_ledger.Tasks.TryGetValue(e.TaskId, out var linkedTask)
                            || string.Equals(linkedTask.CallerItemId, callerItemId, StringComparison.Ordinal)
                            || string.Equals(linkedTask.TargetItemId, callerItemId, StringComparison.Ordinal))
                        ? e.TaskId
                        : null;
                    events.Add(new DurableEventSnapshot(
                        e.EventId,
                        e.Seq,
                        e.Kind,
                        e.State,
                        e.OwnerItemId,
                        e.ActorItemId,
                        e.At,
                        e.ThreadId,
                        visibleTaskId,
                        e.DeliveryId,
                        e.Payload));
                }
            }
        }

        if (storePreserved)
        {
            return ToolError(futureVersion
                ? "The collaboration ledger on disk was written by a newer app version and was not read; this inbox is unavailable, not empty. Upgrade Octopus to read it."
                : "The collaboration ledger on disk could not be safely read or round-tripped; this inbox is unavailable, not empty.");
        }

        var eventsArray = new JsonArray();
        var cursor = afterSeq;
        foreach (var e in events)
        {
            var item = new JsonObject
            {
                ["event_id"] = e.EventId,
                ["seq"] = e.Seq,
                ["kind"] = e.Kind,
                ["state"] = e.State,
                ["owner_session_id"] = e.OwnerItemId,
                ["actor_session_id"] = e.ActorItemId,
                ["at"] = e.At,
            };
            if (!string.IsNullOrWhiteSpace(e.ThreadId)) item["thread_id"] = e.ThreadId;
            if (!string.IsNullOrWhiteSpace(e.TaskId)) item["task_id"] = e.TaskId;
            if (!string.IsNullOrWhiteSpace(e.DeliveryId)) item["delivery_id"] = e.DeliveryId;
            if (ParsePublicEventPayload(e.Payload) is { } payload) item["payload"] = payload;
            else if (!string.IsNullOrWhiteSpace(e.Payload)) item["payload"] = e.Payload;
            eventsArray.Add((JsonNode)item);
            if (e.Seq > cursor) cursor = e.Seq;
        }

        var result = new JsonObject
        {
            ["events"] = eventsArray,
            ["cursor"] = cursor,
        };
        if (events.Count == 0) result["note"] = "No durable events after this cursor for this session.";
        if (unknown.Count > 0)
        {
            var arr = new JsonArray();
            foreach (var id in unknown) arr.Add((JsonNode)JsonValue.Create(id));
            result["unknown_ids"] = arr;
        }
        return ToolOk(result);
    }

    private static JsonObject? ParsePublicEventPayload(string? payload)
    {
        var parsed = ParseEventPayload(payload);
        if (parsed is null) return null;
        parsed.Remove("task_owner");
        parsed.Remove("task_owner_task");
        parsed.Remove("task_projection_blocked");
        parsed.Remove("pure_conversation");
        return parsed;
    }

    /// <summary>
    /// Builds the await_events view for <paramref name="callerItemId"/>. A task or thread counts as an update only when it
    /// changed since this caller last saw it, so finished work is reported once instead of on every later call. Finished,
    /// already-seen items are omitted unless named in <paramref name="filterIds"/>.
    /// </summary>
    private AwaitSnapshot BuildAwaitSnapshotLocked(string callerItemId, HashSet<string> filterIds)
    {
        var seen = _ledger.Seen.GetValueOrDefault(callerItemId);
        var hasUpdate = false;
        var hasPending = false;
        List<(string, long)> reported = [];
        var observedThreads = new Dictionary<string, long>(StringComparer.Ordinal);
        var observedTasks = new Dictionary<string, long>(StringComparer.Ordinal);
        HashSet<string> matchedIds = [with(StringComparer.Ordinal)];
        var tasksArr = new JsonArray();
        var threadsArr = new JsonArray();

        foreach (var t in _ledger.Tasks.Values.OrderBy(t => t.CreatedAt))
        {
            if (t.CallerItemId != callerItemId) continue;
            var explicitlyNamed = filterIds.Contains(t.TaskId) || (t.ThreadId is not null && filterIds.Contains(t.ThreadId));
            if (filterIds.Count > 0 && !explicitlyNamed) continue;
            if (filterIds.Contains(t.TaskId)) matchedIds.Add(t.TaskId);

            var isNew = t.UpdatedSeq > (seen?.GetValueOrDefault(t.TaskId) ?? 0);
            if (!t.IsFinished)
            {
                hasPending = true;
                // An explicit needs_input report keeps the task open; a task-only waiter must still see it now.
                if (isNew && t.Outcome is not null)
                {
                    hasUpdate = true;
                    observedTasks[t.TaskId] = t.UpdatedSeq;
                    if (t.ThreadId is { Length: > 0 } pendingTid && _ledger.Threads.TryGetValue(pendingTid, out var pendingThread))
                    {
                        observedThreads[pendingTid] = Math.Max(observedThreads.GetValueOrDefault(pendingTid), pendingThread.UpdatedSeq);
                    }
                }
            }
            else if (isNew)
            {
                hasUpdate = true;
                observedTasks[t.TaskId] = t.UpdatedSeq;
                if (t.ThreadId is { Length: > 0 } tid && _ledger.Threads.TryGetValue(tid, out var thForTask))
                {
                    observedThreads[tid] = Math.Max(observedThreads.GetValueOrDefault(tid), thForTask.UpdatedSeq);
                }
            }
            if (!explicitlyNamed && t.IsFinished && !isNew) continue;

            reported.Add((t.TaskId, t.UpdatedSeq));
            var taskPayload = new JsonObject
            {
                ["task_id"] = t.TaskId,
                ["session_id"] = t.TargetItemId,
                ["agent_id"] = t.TargetAgentId,
                ["title"] = t.Title,
                ["status"] = t.Status.ToString().ToLowerInvariant(),
                ["new"] = isNew,
                ["latest_activity"] = t.LatestActivity,
                ["result"] = t.ResultSummary,
                ["delivery_id"] = t.DeliveryId,
                ["result_delivery_id"] = t.ResultDeliveryId,
                ["outcome"] = t.Outcome,
                ["exit_reason"] = t.ExitReason,
                ["artifacts"] = t.Artifacts.Count > 0 ? ToJsonArray(t.Artifacts) : null,
                ["modified_files"] = t.ModifiedFiles.Count > 0 ? ToJsonArray(t.ModifiedFiles) : null,
                ["account_id"] = t.AccountId,
            };
            if (!string.IsNullOrWhiteSpace(t.WorkspaceId)) taskPayload["workspace_id"] = t.WorkspaceId;
            if (!string.IsNullOrWhiteSpace(t.RemoteHostId)) taskPayload["device_id"] = t.RemoteHostId;
            if (!string.IsNullOrWhiteSpace(t.WorktreeBranch)) taskPayload["worktree_branch"] = t.WorktreeBranch;
            if (t.AutoFetch) taskPayload["auto_fetch"] = true;
            if (!string.IsNullOrWhiteSpace(t.FetchedLocalBranch)) taskPayload["local_branch"] = t.FetchedLocalBranch;
            if (!string.IsNullOrWhiteSpace(t.FetchedHeadSha)) taskPayload["fetched_head_sha"] = t.FetchedHeadSha;
            if (!string.IsNullOrWhiteSpace(t.FetchedDiffStat)) taskPayload["diff_stat"] = t.FetchedDiffStat;
            if (t.FetchedLeftUncommitted is { } leftDirty) taskPayload["left_uncommitted"] = leftDirty;
            if (!string.IsNullOrWhiteSpace(t.AutoFetchError)) taskPayload["auto_fetch_error"] = t.AutoFetchError;
            // A structured result is report content: an outcome, exact references, or the two conservative
            // attribution values. A transport stop (connect_failed, max_tokens, cancelled_by_user, ...) is a
            // disposition on its own and must not be projected as one.
            if (t.Outcome is not null || t.Artifacts.Count > 0 || t.ModifiedFiles.Count > 0
                || t.ExitReason is CollabResults.TentativeImplicitReport or CollabResults.AmbiguousTerminalOutput)
            {
                taskPayload["structured_result"] = StructuredResultJson(
                    t.Outcome,
                    t.ReportedSummary ?? t.ResultSummary ?? "",
                    t.Artifacts,
                    t.ModifiedFiles);
            }
            tasksArr.Add((JsonNode)taskPayload);
        }

        foreach (var th in _ledger.Threads.Values.OrderBy(th => th.UpdatedAt))
        {
            if (!th.ParticipantItemIds.Contains(callerItemId, StringComparer.Ordinal)) continue;
            var explicitlyNamed = filterIds.Contains(th.ThreadId);
            if (filterIds.Count > 0 && !explicitlyNamed) continue;
            if (explicitlyNamed) matchedIds.Add(th.ThreadId);

            var latest = th.Messages.LastOrDefault();
            var isNew = th.UpdatedSeq > (seen?.GetValueOrDefault(th.ThreadId) ?? 0);
            if (isNew && latest is not null && latest.FromItemId != callerItemId)
            {
                hasUpdate = true;
                observedThreads[th.ThreadId] = Math.Max(observedThreads.GetValueOrDefault(th.ThreadId), th.UpdatedSeq);
            }
            // Still waiting on the other side: the caller spoke last and the thread is open.
            if (!th.IsClosed && latest?.FromItemId == callerItemId) hasPending = true;
            if (!explicitlyNamed && !isNew && (th.IsClosed || latest?.FromItemId != callerItemId)) continue;

            reported.Add((th.ThreadId, th.UpdatedSeq));
            var threadPayload = new JsonObject
            {
                ["thread_id"] = th.ThreadId,
                ["title"] = th.Title,
                ["status"] = th.StatusKey,
                ["new"] = isNew,
                ["hops"] = th.Hops,
                ["max_hops"] = th.MaxHops,
                ["latest_from"] = latest?.FromLabel,
                ["latest_message"] = latest?.Text,
                ["delivery_id"] = latest?.DeliveryId,
                ["exit_reason"] = latest?.ExitReason,
            };
            if (latest is not null
                && (latest.Outcome is not null || latest.Artifacts.Count > 0 || latest.ModifiedFiles.Count > 0
                    || latest.ExitReason is CollabResults.TentativeImplicitReport or CollabResults.AmbiguousTerminalOutput))
            {
                threadPayload["structured_result"] = StructuredResultJson(
                    latest.Outcome,
                    latest.Summary ?? latest.Text,
                    latest.Artifacts,
                    latest.ModifiedFiles);
            }
            threadsArr.Add((JsonNode)threadPayload);
        }

        var payload = new JsonObject
        {
            ["tasks"] = tasksArr,
            ["threads"] = threadsArr,
        };
        // A task id from before a restart that was pruned, or a typo: say so rather than waiting on it forever.
        var unknown = filterIds.Where(id => !matchedIds.Contains(id) && !_ledger.Tasks.Values.Any(t => t.ThreadId == id)).ToList();
        if (unknown.Count > 0)
        {
            var arr = new JsonArray();
            foreach (var id in unknown) arr.Add((JsonNode)JsonValue.Create(id));
            payload["unknown_ids"] = arr;
        }
        return new AwaitSnapshot(payload, hasUpdate, hasPending, reported, observedThreads, observedTasks);
    }

    public async Task<JsonObject> CancelDelegatedTaskAsync(string callerItemId, string taskId, string? reason, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(taskId))
        {
            return ToolError("task_id is required.");
        }
        CollabTaskStatus status;
        lock (_ledger.Gate)
        {
            if (!_ledger.Tasks.TryGetValue(taskId, out var task))
            {
                return ToolError($"Unknown task '{taskId}'.");
            }
            if (task.CallerItemId != callerItemId)
            {
                return ToolError($"Task '{taskId}' was delegated by another session; only its delegator can cancel it.");
            }
            status = task.Status;
        }
        if (status is CollabTaskStatus.Completed or CollabTaskStatus.Failed or CollabTaskStatus.Cancelled)
        {
            return ToolOk(new JsonObject
            {
                ["task_id"] = taskId,
                ["status"] = status.ToString().ToLowerInvariant(),
                ["note"] = "Task had already finished; nothing to cancel.",
            });
        }

        var cancelResult = await CancelTaskTreeCoreAsync(
            taskId,
            string.IsNullOrWhiteSpace(reason) ? "Cancelled by the delegating agent." : reason,
            ct).ConfigureAwait(false);
        var payload = new JsonObject
        {
            ["task_id"] = taskId,
            ["status"] = "cancelled",
            ["cancelled_count"] = cancelResult.CancelledCount,
        };
        if (cancelResult.UnstoppedLegacyHosts.Count > 0)
        {
            payload["warning"] = $"Remote host(s) ({string.Join(", ", cancelResult.UnstoppedLegacyHosts)}) do not support scoped collab cancel; local tracking was cancelled without interrupting unrelated remote turns.";
        }
        return ToolOk(payload);
    }

    private void CancelConsumedWakeups(
        string callerItemId,
        IReadOnlyDictionary<string, long> observedThreadSeqs,
        IReadOnlyDictionary<string, long> observedTaskSeqs)
    {
        var bridge = _sessions.Find(callerItemId);
        var activeDeliveryId = bridge is { TracksActiveTurn: true, HasActiveTurn: true }
            ? bridge.ActiveCollabTurn?.DeliveryId
            : null;
        List<(string ThreadId, string DeliveryId)> consumed;
        lock (_ledger.Gate)
        {
            consumed = _ledger.ConsumeWakeupsAtOrBelow(callerItemId, observedThreadSeqs, observedTaskSeqs, activeDeliveryId);
        }
        if (consumed.Count == 0) return;

        foreach (var (threadId, deliveryId) in consumed)
        {
            _deliveryTracker.CancelInFlightDelivery(deliveryId);
            _deliveryTracker.UntrackDelivery(bridge, deliveryId);
            bridge?.CancelQueuedCollabPrompts(new CollabTurnRef(threadId, TaskId: null, DeliveryId: deliveryId));
        }
    }

    private void CancelStaleWakeupsForPeer(string callerItemId, string peerItemId)
    {
        var observedThreads = new Dictionary<string, long>(StringComparer.Ordinal);
        var observedTasks = new Dictionary<string, long>(StringComparer.Ordinal);
        lock (_ledger.Gate)
        {
            foreach (var t in _ledger.Tasks.Values)
            {
                if (t.CallerItemId == callerItemId
                    && t.TargetItemId == peerItemId
                    && t.Status is CollabTaskStatus.Completed or CollabTaskStatus.Failed or CollabTaskStatus.Cancelled)
                {
                    observedTasks[t.TaskId] = t.UpdatedSeq;
                    if (t.ThreadId is { Length: > 0 } tid && _ledger.Threads.TryGetValue(tid, out var thForTask))
                    {
                        observedThreads[tid] = Math.Max(observedThreads.GetValueOrDefault(tid), thForTask.UpdatedSeq);
                    }
                }
            }
            foreach (var th in _ledger.GetThreadsForParticipant(callerItemId))
            {
                if (th.ParticipantItemIds.Contains(peerItemId, StringComparer.Ordinal)
                    && th.Messages.LastOrDefault()?.FromItemId == peerItemId)
                {
                    observedThreads[th.ThreadId] = Math.Max(observedThreads.GetValueOrDefault(th.ThreadId), th.UpdatedSeq);
                }
            }
        }
        if (observedThreads.Count > 0 || observedTasks.Count > 0)
        {
            CancelConsumedWakeups(callerItemId, observedThreads, observedTasks);
        }
    }


    /* ==================== Opt-in batches ==================== */

    private static CollabBatchJoinPolicy? ParseBatchJoinPolicy(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        null or "" or "all" => CollabBatchJoinPolicy.All,
        "any" => CollabBatchJoinPolicy.Any,
        "milestone" => CollabBatchJoinPolicy.Milestone,
        "manual" => CollabBatchJoinPolicy.Manual,
        _ => null,
    };

    private static CollabBatchWakePolicy? ParseBatchWakePolicy(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        null or "" or "idle_only" => CollabBatchWakePolicy.IdleOnly,
        _ => null,
    };

    private static string BatchOpenGateKey(string callerItemId, string key) =>
        $"batch-open:{callerItemId.Length}:{callerItemId}{key.Length}:{key}";

    private static string BatchOperationGateKey(string callerItemId, string batchId) =>
        $"batch:{callerItemId.Length}:{callerItemId}{batchId.Length}:{batchId}";

    private Task<IDisposable> AcquireBatchOperationGateAsync(string callerItemId, string batchId, CancellationToken ct) =>
        _batchOperationGates.AcquireAsync(BatchOperationGateKey(callerItemId, batchId), ct);

    public async Task<JsonObject> BatchOpenAsync(string callerItemId, CollabBatchOpenRequest request, CancellationToken ct)
    {
        var joinPolicy = ParseBatchJoinPolicy(request.JoinPolicy);
        if (joinPolicy is null)
        {
            return ToolError("join_policy must be \"all\", \"any\", \"milestone\", or \"manual\".");
        }
        var milestoneTasks = request.MilestoneTasks.Select(t => t.Trim()).Where(t => t.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        var milestoneStage = string.IsNullOrWhiteSpace(request.MilestoneStage) ? null : request.MilestoneStage.Trim();
        var milestoneConfigured = request.MilestoneCount is not null
            || request.MilestoneRatio is not null
            || milestoneTasks.Count > 0
            || milestoneStage is not null;
        if (joinPolicy.Value != CollabBatchJoinPolicy.Milestone && milestoneConfigured)
        {
            return ToolError("milestone_count, milestone_ratio, milestone_tasks and milestone_stage require join_policy \"milestone\".");
        }
        if (joinPolicy.Value == CollabBatchJoinPolicy.Milestone && !milestoneConfigured)
        {
            return ToolError("A milestone batch requires at least one criterion: milestone_count, milestone_ratio, milestone_tasks or milestone_stage.");
        }
        if (request.MilestoneCount is <= 0)
        {
            return ToolError("milestone_count must be at least 1.");
        }
        if (request.MilestoneRatio is { } milestoneRatio
            && (!double.IsFinite(milestoneRatio) || milestoneRatio <= 0 || milestoneRatio > 1))
        {
            return ToolError("milestone_ratio must be greater than 0 and at most 1.");
        }
        var wakePolicy = ParseBatchWakePolicy(request.WakePolicy);
        if (wakePolicy is null)
        {
            return ToolError(
                "wake_policy must be \"idle_only\" in this build; \"immediate\" and \"none\" are not implemented yet.");
        }
        var rules = CollabBatchKeys.DefaultExceptionalRules(joinPolicy.Value);
        foreach (var (ruleName, policyName) in request.ExceptionalRules)
        {
            var exceptionKind = CollabBatchKeys.ParseExceptionKind(ruleName);
            if (exceptionKind is null)
            {
                return ToolError($"Unknown exception rule '{ruleName}'. Supported kinds: error, process_exit, disconnect, timeout, retries_exhausted, approval_required.");
            }
            if (string.IsNullOrWhiteSpace(policyName))
            {
                return ToolError($"Exception policy for rule '{ruleName}' must be one of: record_only, wake_immediately, fail_fast_cancel_batch, pause_for_human.");
            }
            var policy = CollabBatchKeys.ParseExceptionPolicy(policyName);
            if (policy is null)
            {
                return ToolError($"Unknown policy '{policyName}' for exception rule '{ruleName}'. Supported policies: record_only, wake_immediately, fail_fast_cancel_batch, pause_for_human.");
            }
            rules[exceptionKind.Value] = policy.Value;
        }
        var key = string.IsNullOrWhiteSpace(request.IdempotencyKey) ? null : request.IdempotencyKey.Trim();
        var title = string.IsNullOrWhiteSpace(request.Title) ? "Batch" : request.Title.Trim();

        using var openGate = key is null
            ? null
            : await _batchOperationGates.AcquireAsync(BatchOpenGateKey(callerItemId, key), ct).ConfigureAwait(false);

        CollabBatchRecord batch;
        lock (_ledger.Gate)
        {
            if (key is not null && _ledger.FindBatchByOpenKey(callerItemId, key) is { } existing)
            {
                return ToolOk(new JsonObject
                {
                    ["batch_id"] = existing.BatchId,
                    ["state"] = existing.State.ToKey(),
                    ["join_policy"] = existing.JoinPolicy.ToKey(),
                    ["wake_policy"] = existing.WakePolicy.ToKey(),
                    ["deduplicated"] = true,
                });
            }
            batch = new CollabBatchRecord
            {
                BatchId = _ledger.NextId("batch"),
                CallerItemId = callerItemId,
                Title = title,
                JoinPolicy = joinPolicy.Value,
                WakePolicy = wakePolicy.Value,
                MilestoneCount = request.MilestoneCount,
                MilestoneRatio = request.MilestoneRatio,
                MilestoneTasks = milestoneTasks,
                MilestoneStage = milestoneStage,
                ExceptionalRules = rules,
                OpenKey = key,
            };
            _ledger.AddBatch(batch);
        }

        if (!_ledger.Flush())
        {
            lock (_ledger.Gate) { _ledger.RemoveBatch(batch.BatchId); }
            return ToolError(
                "Could not save the batch to the collaboration ledger; nothing was recorded. Retry with the same idempotency_key.");
        }

        RaiseChanged(callerItemId);
        return ToolOk(new JsonObject
        {
            ["batch_id"] = batch.BatchId,
            ["state"] = batch.State.ToKey(),
            ["join_policy"] = batch.JoinPolicy.ToKey(),
            ["wake_policy"] = batch.WakePolicy.ToKey(),
            ["deduplicated"] = false,
        });
    }

    public async Task<JsonObject> BatchSealAsync(
        string callerItemId,
        string batchId,
        int? expectedCount,
        string? idempotencyKey,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(batchId)) return ToolError("batch_id is required.");
        var key = string.IsNullOrWhiteSpace(idempotencyKey) ? null : idempotencyKey.Trim();

        CollabBatchRecord batch;
        var retrySettlement = false;
        var deduplicated = false;
        var previousState = CollabBatchState.Open;
        string? previousSealKey = null;
        DateTimeOffset? previousSealedAt = null;
        var previousExpected = 0;
        using (await AcquireBatchOperationGateAsync(callerItemId, batchId, ct).ConfigureAwait(false))
        {
            lock (_ledger.Gate)
            {
                if (key is not null
                    && _ledger.FindBatchBySealKey(callerItemId, key) is { } sealedEarlier
                    && !string.Equals(sealedEarlier.BatchId, batchId, StringComparison.Ordinal))
                {
                    return ToolError($"idempotency_key '{key}' was already used for batch '{sealedEarlier.BatchId}'; use a new key for a different batch.");
                }

                if (_ledger.FindBatch(batchId) is not { } found
                    || !string.Equals(found.CallerItemId, callerItemId, StringComparison.Ordinal))
                {
                    return ToolError($"Unknown batch '{batchId}'.");
                }
                batch = found;

                if (batch.State != CollabBatchState.Open)
                {
                    deduplicated = key is not null && string.Equals(batch.SealKey, key, StringComparison.Ordinal);
                    var evaluation = _ledger.EvaluateBatch(batch);
                    retrySettlement = batch.State == CollabBatchState.Sealed
                        && !batch.Triggered
                        && evaluation.ShouldTrigger;
                    if (!retrySettlement)
                    {
                        return ToolOk(BatchSealPayload(batch, evaluation, deduplicated));
                    }
                }
                else
                {
                    if (batch.Members.Count == 0)
                    {
                        return ToolError($"Batch '{batchId}' has no members; delegate at least one task before sealing.");
                    }
                    if (expectedCount is { } expected && expected != batch.Members.Count)
                    {
                        return ToolError($"expected_count {expected} does not match the {batch.Members.Count} members in batch '{batchId}'.");
                    }
                    if (batch.JoinPolicy == CollabBatchJoinPolicy.Any
                        && !_ledger.AnyCriterionReachable(batch))
                    {
                        return ToolError($"No member of batch '{batchId}' has reported or can still report; delegate a task that is still running before sealing an any batch.");
                    }
                    if (batch.JoinPolicy == CollabBatchJoinPolicy.Milestone
                        && !_ledger.MilestoneCriterionReachable(batch))
                    {
                        return ToolError($"No milestone criterion can be reached by the {batch.Members.Count} members in batch '{batchId}'; adjust milestone_count, milestone_ratio, milestone_tasks or milestone_stage before sealing.");
                    }

                    previousState = batch.State;
                    previousSealKey = batch.SealKey;
                    previousSealedAt = batch.SealedAt;
                    previousExpected = batch.ExpectedMemberCount;
                    if (key is not null) batch.SealKey = key;
                    _ledger.SealBatch(batch, batch.Members.Count);
                }
            }

            if (!retrySettlement && !_ledger.Flush())
            {
                lock (_ledger.Gate)
                {
                    batch.State = previousState;
                    batch.SealKey = previousSealKey;
                    batch.SealedAt = previousSealedAt;
                    batch.ExpectedMemberCount = previousExpected;
                    _ledger.Touch(batch);
                }
                return ToolError($"Could not save the seal of batch '{batchId}'; it is still open. Retry with the same idempotency_key.");
            }
        }

        var settlement = await TrySettleBatchAsync(batch, durableReportEventId: null, ct: ct).ConfigureAwait(false);
        var payload = BatchSealPayload(batch, settlement.Evaluation, deduplicated);
        if (settlement.SaveFailed)
        {
            payload["settlement_saved"] = false;
            payload["retryable"] = true;
            payload["note"] = "The settlement could not be saved; no wake was sent. After storage recovers, call batch_seal again to settle it once.";
        }
        else if (settlement.Triggered)
        {
            payload["wake_delivery"] = settlement.Delivered || settlement.Deferred || settlement.Uncertain ? settlement.WakeDeliveryId : null;
            payload["wake_delivered"] = settlement.Delivered;
            payload["delivery"] = settlement.Delivered ? "delivered"
                : settlement.Deferred ? "queued_for_idle"
                : settlement.Uncertain ? "ambiguous"
                : "failed";
            if (settlement.Uncertain)
            {
                payload["note"] = "The batch settled, but its one wake outcome is unconfirmed and was not resent. Read the member threads or use await_events.";
            }
            else if (settlement.Deferred)
            {
                payload["note"] = "The single aggregate wake is queued and will be sent when the owner's terminal is idle.";
            }
        }
        return ToolOk(payload);
    }

    public async Task<JsonObject> BatchResumeAsync(string callerItemId, string batchId, string? note, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(batchId))
        {
            return ToolError("batch_id is required.");
        }

        CollabBatchRecord batch;
        var resumedPause = false;
        var previousState = CollabBatchState.Open;
        var previousPaused = false;
        using (await AcquireBatchOperationGateAsync(callerItemId, batchId, ct).ConfigureAwait(false))
        {
            lock (_ledger.Gate)
            {
                if (_ledger.FindBatch(batchId) is not { } found
                    || !string.Equals(found.CallerItemId, callerItemId, StringComparison.Ordinal))
                {
                    return ToolError($"Unknown batch '{batchId}'.");
                }
                batch = found;

                var effectivelyPaused = batch.Paused || batch.State == CollabBatchState.Paused;
                if (effectivelyPaused && !batch.Triggered)
                {
                    previousState = batch.State;
                    previousPaused = batch.Paused;
                    batch.Paused = false;
                    if (batch.State == CollabBatchState.Paused) _ledger.SetBatchState(batch, CollabBatchState.Sealed);
                    _ledger.Touch(batch);
                    resumedPause = true;
                }
                else if (batch.JoinPolicy != CollabBatchJoinPolicy.Manual)
                {
                    return ToolError(
                        $"Batch '{batchId}' settles automatically under join_policy '{batch.JoinPolicy.ToKey()}'; batch_resume is for manual or paused batches.");
                }
                else if (batch.Triggered || batch.State == CollabBatchState.Settled)
                {
                    var evaluation = _ledger.EvaluateBatch(batch);
                    var settledReceipt = CaptureBatchWakeReceipt(batch);
                    var existingWakeState = settledReceipt.WakeDeliveryState;
                    var existingWakeInFlight = existingWakeState is null && settledReceipt.WakeAttemptInFlight;
                    var already = BatchResumePayload(batch.BatchId, settledReceipt, evaluation, deduplicated: true, delivered: existingWakeState == "delivered");
                    already["delivery"] = existingWakeState ?? (existingWakeInFlight ? "in_flight" : "unknown");
                    already["note"] = BatchSettledWakeNote(existingWakeState, existingWakeInFlight);
                    return ToolOk(already);
                }
                else if (batch.State == CollabBatchState.Open)
                {
                    return ToolError($"Batch '{batchId}' is still open; seal it before resuming.");
                }
                else if (batch.State != CollabBatchState.Sealed)
                {
                    return ToolError($"Batch '{batchId}' is {batch.State.ToKey()}; only a sealed manual batch or a paused batch can be resumed.");
                }
            }

            if (resumedPause && !_ledger.Flush())
            {
                lock (_ledger.Gate)
                {
                    batch.Paused = previousPaused;
                    if (previousState == CollabBatchState.Paused)
                    {
                        _ledger.SetBatchState(batch, CollabBatchState.Paused);
                    }
                    else
                    {
                        _ledger.Touch(batch);
                    }
                }
                return ToolError($"Could not save the resume of batch '{batchId}'; it is still paused.");
            }
        }

        var settlement = await TrySettleBatchAsync(
            batch,
            durableReportEventId: null,
            ct: ct,
            force: batch.State == CollabBatchState.Sealed && batch.JoinPolicy == CollabBatchJoinPolicy.Manual,
            forcedReason: "manual_resume",
            wakeNote: note).ConfigureAwait(false);
        if (settlement.SaveFailed)
        {
            var retryTool = batch.JoinPolicy == CollabBatchJoinPolicy.Manual ? "batch_resume" : "batch_seal";
            return ToolError(
                $"The settlement of batch '{batchId}' could not be saved; no wake was sent. Retry {retryTool} after storage recovers.");
        }
        var nonOwningOverlap = settlement.Triggered && !settlement.WakeAttemptedByThisCall;
        var receipt = CaptureBatchWakeReceipt(batch);
        var wakeState = receipt.WakeDeliveryState;
        var wakeInFlight = wakeState is null && receipt.WakeAttemptInFlight;
        var payload = BatchResumePayload(
            batch.BatchId,
            receipt,
            settlement.Evaluation,
            deduplicated: nonOwningOverlap,
            delivered: nonOwningOverlap ? wakeState == "delivered" : settlement.Delivered);
        payload["delivery"] = !settlement.Triggered ? "still_running"
            : nonOwningOverlap ? wakeState ?? (wakeInFlight ? "in_flight" : "unknown")
            : settlement.Delivered ? "delivered"
            : settlement.Deferred ? "queued_for_idle"
            : settlement.Uncertain ? "ambiguous"
            : batch.WakePolicy == CollabBatchWakePolicy.IdleOnly ? "failed"
            : "skipped";
        if (nonOwningOverlap)
        {
            payload["note"] = BatchSettledWakeNote(wakeState, wakeInFlight);
        }
        else if (settlement.Uncertain)
        {
            payload["note"] = "The batch settled, but its one wake outcome is unconfirmed and was not resent. Read the member threads or use await_events.";
        }
        else if (settlement.Deferred)
        {
            payload["note"] = "The single aggregate wake is queued and will be sent when the owner's terminal is idle.";
        }
        return ToolOk(payload);
    }

    private static string BatchSettledWakeNote(string? wakeState, bool wakeInFlight) => wakeState switch
    {
        "delivered" => "This batch already settled and its one wake was delivered; no new wake was sent.",
        "failed" => "This batch already settled but its one wake was not accepted; it was not resent. Read the member threads or use await_events.",
        "queued_for_idle" => "This batch already settled and its one wake was recorded as queued for the owner's idle turn; no new wake was sent.",
        "skipped" => "This batch already settled without a wake by policy; no new wake was sent.",
        "ambiguous" => "This batch already settled, but its one wake outcome is unconfirmed; it was not resent. Read the member threads or use await_events.",
        _ => wakeInFlight
            ? "The single aggregate wake is still in flight under another overlapping batch operation; no new wake was sent."
            : "This batch already settled; its wake outcome is unknown and it was not resent.",
    };

    private static JsonObject BatchResumePayload(
        string batchId,
        BatchWakeReceipt receipt,
        BatchEvaluation evaluation,
        bool deduplicated,
        bool delivered)
    {
        return new JsonObject
        {
            ["batch_id"] = batchId,
            ["state"] = receipt.Triggered ? "settled" : receipt.State.ToKey(),
            ["expected_count"] = evaluation.Expected,
            ["settled_count"] = evaluation.Settled,
            ["failed_count"] = evaluation.Failed,
            ["running_count"] = evaluation.Running,
            ["queued_count"] = evaluation.Queued,
            ["triggered"] = receipt.Triggered,
            ["wake_delivery"] = receipt.Triggered ? receipt.WakeDeliveryId : null,
            ["wake_delivery_state"] = receipt.WakeDeliveryState,
            ["wake_delivered"] = delivered,
            ["deduplicated"] = deduplicated,
        };
    }

    private static JsonObject BatchSealPayload(CollabBatchRecord batch, BatchEvaluation evaluation, bool deduplicated)
    {
        var payload = new JsonObject
        {
            ["batch_id"] = batch.BatchId,
            ["state"] = batch.Triggered ? "settled" : batch.State.ToKey(),
            ["expected_count"] = evaluation.Expected,
            ["settled_count"] = evaluation.Settled,
            ["failed_count"] = evaluation.Failed,
            ["running_count"] = evaluation.Running,
            ["queued_count"] = evaluation.Queued,
            ["triggered"] = batch.Triggered,
            ["wake_delivery"] = batch.WakeDeliveryId,
            ["wake_delivery_state"] = batch.WakeDeliveryState,
            ["deduplicated"] = deduplicated,
        };
        if (deduplicated)
        {
            payload["note"] = "This idempotency_key already sealed the batch; counts are the latest member state and no second wake is sent.";
        }
        return payload;
    }

    private sealed record BatchWakeReceipt(
        CollabBatchState State,
        bool Triggered,
        string? WakeDeliveryId,
        string? WakeDeliveryState,
        bool WakeAttemptInFlight);

    private sealed record BatchSettlementResult(
        bool Triggered,
        bool Delivered,
        bool Deferred,
        bool SaveFailed,
        string? WakeDeliveryId,
        BatchEvaluation Evaluation,
        bool WakeAttemptedByThisCall,
        bool Uncertain = false);

    private sealed record BatchDeliveryResult(bool Delivered, bool Deferred, bool Uncertain = false);

    private sealed record DeferredBatchWake(
        string TargetItemId,
        string Envelope,
        string WakeDeliveryId,
        TerminalSession Session,
        long Generation);

    private readonly object _deferredBatchWakeGate = new();
    private readonly Dictionary<string, DeferredBatchWake> _deferredBatchWakes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _batchWakeAttemptsInFlight = new(StringComparer.Ordinal);

    private sealed record DeferredBatchNotice(
        string TargetItemId,
        string Envelope,
        string NoticeKey,
        string DeliveryId,
        TerminalSession Session,
        long Generation);

    private readonly object _deferredBatchNoticeGate = new();
    private readonly Dictionary<string, DeferredBatchNotice> _deferredBatchNotices = new(StringComparer.Ordinal);

    /// <summary>
    /// Evaluates a batch and, when its policy is met for the first time, persists the one-shot latch and sends the single
    /// aggregate wake. Nothing is delivered when the latch cannot be saved; a later seal retry can settle it. Once the
    /// latch is durable, delivery is intentionally at-most-once: a crash after that flush but before the wake is accepted
    /// (or before a keyed report's final delivery state is written) is not replayed after restart, so replay evidence can
    /// remain recorded/ambiguous rather than proving delivery.
    /// </summary>
    private Task<BatchSettlementResult> TrySettleBatchAsync(
        CollabBatchRecord batch,
        string? durableReportEventId,
        CancellationToken ct,
        bool force = false,
        string? forcedReason = null,
        string? wakeNote = null) =>
        TrySettleBatchCoreAsync(batch, durableReportEventId, ct, force, forcedReason, wakeNote, forceSilent: false);

    private Task<BatchSettlementResult> TrySettleBatchForExistingOwnerAsync(
        CollabBatchRecord batch,
        string? durableReportEventId,
        CancellationToken ct,
        ICollabSessionBridge bridge) =>
        TrySettleBatchCoreAsync(
            batch,
            durableReportEventId,
            ct,
            force: false,
            forcedReason: null,
            wakeNote: null,
            forceSilent: false,
            requiredExistingBridge: bridge);

    private async Task<BatchSettlementResult> TrySettleBatchCoreAsync(
        CollabBatchRecord batch,
        string? durableReportEventId,
        CancellationToken ct,
        bool force = false,
        string? forcedReason = null,
        string? wakeNote = null,
        bool forceSilent = false,
        ICollabSessionBridge? requiredExistingBridge = null)
    {
        BatchEvaluation evaluation = null!;
        string? wakeDeliveryId = null;
        string? reportEventStateBeforeDispatch = null;
        var previousState = CollabBatchState.Sealed;
        var reportEventFound = false;
        var reportEventMarkedDispatching = false;
        var missingDurableReportEvent = false;
        var alreadyTriggered = false;
        var blockedByUnconfirmedReport = false;
        string? existingWakeDeliveryId = null;
        var sendWake = false;
        var wakeAttemptInFlight = false;

        // Retrying a seal evaluates only the members' terminal states. A member whose durable terminal report has not
        // reached its projection yet counts as still running here, so the seal waits for the recovered report instead
        // of settling the batch with the restart cancellation as the member's result. The reporting member's own
        // receipt is excluded — it just projected — while any other member's unprojected final still blocks.
        bool UnconfirmedMemberReportLocked() =>
            !force
            && batch.Members.Any(m => _ledger.HasUnconfirmedReportForTask(m.TaskId, excludeEventId: durableReportEventId));

        using (await AcquireBatchOperationGateAsync(batch.CallerItemId, batch.BatchId, ct).ConfigureAwait(false))
        {
            lock (_ledger.Gate)
            {
                evaluation = _ledger.EvaluateBatch(batch);
                blockedByUnconfirmedReport = !batch.Triggered && UnconfirmedMemberReportLocked();
                if (batch.Triggered || blockedByUnconfirmedReport || (!force && !evaluation.ShouldTrigger))
                {
                    return new BatchSettlementResult(
                        batch.Triggered,
                        false,
                        false,
                        false,
                        batch.WakeDeliveryId,
                        blockedByUnconfirmedReport ? evaluation with { ShouldTrigger = false } : evaluation,
                        false);
                }
            }
            if (requiredExistingBridge is not null && !IsCurrentBridge(requiredExistingBridge))
            {
                return new BatchSettlementResult(false, false, false, false, null, evaluation, false);
            }

            var committed = _ledger.TryCommitBatchTransition(
                batch.BatchId,
                stageLocked: () =>
                {
                    evaluation = _ledger.EvaluateBatch(batch);
                    blockedByUnconfirmedReport = !batch.Triggered && UnconfirmedMemberReportLocked();
                    if (batch.Triggered || blockedByUnconfirmedReport || (!force && !evaluation.ShouldTrigger))
                    {
                        alreadyTriggered = batch.Triggered;
                        existingWakeDeliveryId = batch.WakeDeliveryId;
                        return false;
                    }
                    var reason = force ? forcedReason ?? "manual_resume" : evaluation.Reason;
                    evaluation = evaluation with { ShouldTrigger = true, Reason = reason };
                    sendWake = !forceSilent && batch.WakePolicy == CollabBatchWakePolicy.IdleOnly;
                    if (durableReportEventId is not null && _ledger.FindEvent(durableReportEventId) is { } reportEvent)
                    {
                        reportEventFound = true;
                        reportEventStateBeforeDispatch = reportEvent.State;
                        if (sendWake)
                        {
                            reportEventMarkedDispatching = _ledger.TrySetEventState(durableReportEventId, "dispatching");
                        }
                    }
                    if (durableReportEventId is not null && (!reportEventFound || (sendWake && !reportEventMarkedDispatching)))
                    {
                        missingDurableReportEvent = true;
                        return false;
                    }
                    previousState = batch.State;
                    wakeDeliveryId = sendWake ? _ledger.NextId("bwake") : null;
                    batch.WakeDeliveryId = wakeDeliveryId;
                    _ledger.MarkBatchTriggered(batch, reason);
                    return true;
                },
                rollbackLocked: () =>
                {
                    if (reportEventMarkedDispatching)
                    {
                        _ledger.TrySetEventState(durableReportEventId!, reportEventStateBeforeDispatch ?? "recorded");
                    }
                    batch.Triggered = false;
                    batch.TriggeredReason = null;
                    batch.State = previousState;
                    batch.SettledAt = null;
                    batch.WakeDeliveryId = null;
                    _ledger.Touch(batch);
                },
                onCommittedLocked: () =>
                {
                    if (sendWake)
                    {
                        _batchWakeAttemptsInFlight.Add(batch.BatchId);
                        wakeAttemptInFlight = true;
                    }
                },
                out var staged);

            if (!staged)
            {
                if (missingDurableReportEvent)
                {
                    return new BatchSettlementResult(false, false, false, true, null, evaluation with { ShouldTrigger = true }, false);
                }
                return new BatchSettlementResult(
                    alreadyTriggered,
                    false,
                    false,
                    false,
                    existingWakeDeliveryId,
                    blockedByUnconfirmedReport ? evaluation with { ShouldTrigger = false } : evaluation,
                    false);
            }
            if (!committed)
            {
                return new BatchSettlementResult(false, false, false, true, null, evaluation with { ShouldTrigger = true }, false);
            }
        }

        try
        {
            RaiseChangedForItems(CollabChangeKind.Topology, batch.CallerItemId);
            if (!sendWake)
            {
                SetBatchWakeState(batch, "skipped");
                return new BatchSettlementResult(true, false, false, false, null, evaluation, true);
            }
            BatchDeliveryResult delivery;
            try
            {
                delivery = await DeliverBatchSettlementAsync(
                    batch,
                    evaluation,
                    wakeDeliveryId!,
                    ct,
                    wakeNote,
                    requiredExistingBridge).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                SetBatchWakeState(batch, "ambiguous");
                throw;
            }
            catch (Exception)
            {
                // The bridge may have accepted part or all of the aggregate before failing; never resend it. The
                // batch stays triggered with an ambiguous wake, and the caller still learns that the wake failed.
                SetBatchWakeState(batch, "ambiguous");
                throw;
            }
            if (delivery.Uncertain)
            {
                // The owner closed after the aggregate reached the bridge. Acceptance is uncertain, so the batch must
                // keep its one-shot wake as ambiguous instead of rolling back for a duplicate resend.
                SetBatchWakeState(batch, "ambiguous");
                return new BatchSettlementResult(true, false, false, false, wakeDeliveryId, evaluation, true, Uncertain: true);
            }
            if (!delivery.Delivered && !delivery.Deferred
                && requiredExistingBridge is not null
                && !IsCurrentBridge(requiredExistingBridge))
            {
                // The tab closed before the aggregate was accepted. Nothing was delivered, so the batch must stay
                // eligible for the next registration instead of permanently exhausting its one-shot wake.
                RollbackBatchTriggerForMissingOwner(batch, previousState, ref wakeAttemptInFlight);
                return new BatchSettlementResult(false, false, false, false, null, evaluation, false);
            }
            SetBatchWakeState(batch, delivery.Delivered ? "delivered" : delivery.Deferred ? "queued_for_idle" : "failed");
            return new BatchSettlementResult(true, delivery.Delivered, delivery.Deferred, false, wakeDeliveryId, evaluation, true);
        }
        finally
        {
            if (wakeAttemptInFlight)
            {
                lock (_ledger.Gate) _batchWakeAttemptsInFlight.Remove(batch.BatchId);
            }
        }
    }

    private void RollbackBatchTriggerForMissingOwner(
        CollabBatchRecord batch,
        CollabBatchState previousState,
        ref bool wakeAttemptInFlight)
    {
        lock (_ledger.Gate)
        {
            batch.Triggered = false;
            batch.TriggeredReason = null;
            batch.State = previousState;
            batch.SettledAt = null;
            batch.WakeDeliveryId = null;
            batch.WakeDeliveryState = null;
            _batchWakeAttemptsInFlight.Remove(batch.BatchId);
            wakeAttemptInFlight = false;
            _ledger.Touch(batch);
        }
        _ledger.Flush();
    }

    private BatchWakeReceipt CaptureBatchWakeReceipt(CollabBatchRecord batch)
    {
        lock (_ledger.Gate)
        {
            return new BatchWakeReceipt(
                batch.State,
                batch.Triggered,
                batch.WakeDeliveryId,
                batch.WakeDeliveryState,
                _batchWakeAttemptsInFlight.Contains(batch.BatchId));
        }
    }

    private static bool IsTerminalBatchWakeState(string? state) =>
        state is "delivered" or "failed" or "skipped" or "ambiguous";

    /// <summary>Remembers what became of the one aggregate wake, so a later resume or reseal reports it truthfully.</summary>
    private void SetBatchWakeState(CollabBatchRecord batch, string state)
    {
        lock (_ledger.Gate)
        {
            if (state == "queued_for_idle" && IsTerminalBatchWakeState(batch.WakeDeliveryState)) return;
            batch.WakeDeliveryState = state;
            _ledger.Touch(batch);
        }
        _ledger.Flush();
    }

    /// <summary>Updates the owning batch when a deferred aggregate is finally accepted, declined or requeued.</summary>
    private void UpdateBatchWakeState(string wakeDeliveryId, string state)
    {
        if (string.IsNullOrWhiteSpace(wakeDeliveryId)) return;
        CollabBatchRecord? owner;
        lock (_ledger.Gate)
        {
            owner = _ledger.Batches.Values.FirstOrDefault(b =>
                string.Equals(b.WakeDeliveryId, wakeDeliveryId, StringComparison.Ordinal));
        }
        if (owner is not null) SetBatchWakeState(owner, state);
    }

    private async Task<BatchDeliveryResult> DeliverBatchSettlementAsync(
        CollabBatchRecord batch,
        BatchEvaluation evaluation,
        string wakeDeliveryId,
        CancellationToken ct,
        string? note = null,
        ICollabSessionBridge? requiredExistingBridge = null)
    {
        string title;
        string joinPolicy;
        List<(string SessionId, string Status, bool Tentative, string? Result)> members = [];
        lock (_ledger.Gate)
        {
            title = batch.Title;
            joinPolicy = batch.JoinPolicy.ToKey();
            foreach (var member in batch.Members)
            {
                _ledger.Tasks.TryGetValue(member.TaskId, out var task);
                members.Add((
                    member.SessionId,
                    task is not null
                        ? task.Status.ToString().ToLowerInvariant()
                        : member.Reported
                            ? (member.ReportStatus == "blocked" ? "failed" : "completed")
                            : "cancelled",
                    member.TentativeReported && !member.Reported,
                    task?.ResultSummary ?? member.ReportText));
            }
        }

        var envelope = CollabEnvelope.BatchSettlement(
            batch.BatchId,
            title,
            joinPolicy,
            evaluation.Expected,
            evaluation.Settled,
            evaluation.Failed,
            [.. members.Select(m => new CollabEnvelope.BatchSettlementMember(
                _index.FindItem(m.SessionId)?.DisplayTitle ?? m.SessionId,
                m.SessionId,
                m.Status,
                m.Tentative,
                m.Result))],
            note);
        if (requiredExistingBridge is null && TryDeferBatchWake(batch.CallerItemId, wakeDeliveryId, envelope))
        {
            return new BatchDeliveryResult(false, true);
        }
        var uncertain = false;
        var delivered = await DeliverEnvelopeCoreAsync(
            batch.CallerItemId,
            envelope,
            threadId: null,
            taskId: null,
            expectReply: false,
            callerItemId: "",
            wakeup: null,
            reopenCompletedTask: false,
            ct: ct,
            reservedDeliveryId: wakeDeliveryId,
            requireIdle: true,
            requiredExistingBridge: requiredExistingBridge,
            onUncertainDelivery: () => uncertain = true).ConfigureAwait(false);
        if (uncertain)
        {
            return new BatchDeliveryResult(false, false, Uncertain: true);
        }
        if (!delivered && requiredExistingBridge is null && TryDeferBatchWake(batch.CallerItemId, wakeDeliveryId, envelope))
        {
            return new BatchDeliveryResult(false, true);
        }
        return new BatchDeliveryResult(delivered, false);
    }

    /// <summary>
    /// A terminal owner cannot queue a prompt itself, so a running PTY would receive the aggregate in the middle of its
    /// turn. Hold it here and send it from the owner's idle activity event instead.
    /// </summary>
    private bool TryDeferBatchWake(string ownerItemId, string wakeDeliveryId, string envelope)
    {
        if (_activity is null || _terminalSessions is null) return false;
        if (_index.FindItem(ownerItemId) is not { } owner) return false;
        if (_index.FindProjectOf(ownerItemId) is not { } project) return false;
        var bridge = _sessions.Find(ownerItemId) ?? _sessions.TryAttach(project, owner);
        if (bridge is not TerminalCollabSession { IsBusy: true }) return false;
        if (_terminalSessions.Find(ownerItemId) is not { IsRunning: true } session) return false;
        lock (_deferredBatchWakeGate)
        {
            if (_disposed) return false;
            _deferredBatchWakes[wakeDeliveryId] = new DeferredBatchWake(
                ownerItemId, envelope, wakeDeliveryId, session, session.Generation);
        }
        if (_activity.Of(ownerItemId) is ItemActivity.Idle or ItemActivity.Done)
        {
            bool removed;
            lock (_deferredBatchWakeGate) { removed = _deferredBatchWakes.Remove(wakeDeliveryId); }
            if (removed) return false;
        }
        return true;
    }

    /// <summary>
    /// Holds one exception notice for a busy terminal owner in memory only. Unlike the aggregate wake there is no
    /// durable receipt: the idle activity event gets one real delivery attempt, and only a still-busy race requeues it.
    /// </summary>
    private bool TryDeferBatchNotice(string ownerItemId, string noticeKey, string deliveryId, string envelope)
    {
        if (_activity is null || _terminalSessions is null) return false;
        if (_index.FindItem(ownerItemId) is not { } owner) return false;
        if (_index.FindProjectOf(ownerItemId) is not { } project) return false;
        var bridge = _sessions.Find(ownerItemId) ?? _sessions.TryAttach(project, owner);
        if (bridge is not TerminalCollabSession { IsBusy: true }) return false;
        if (_terminalSessions.Find(ownerItemId) is not { IsRunning: true } session) return false;
        lock (_deferredBatchNoticeGate)
        {
            if (_disposed) return false;
            _deferredBatchNotices[noticeKey] = new DeferredBatchNotice(
                ownerItemId, envelope, noticeKey, deliveryId, session, session.Generation);
        }
        if (_activity.Of(ownerItemId) is ItemActivity.Idle or ItemActivity.Done)
        {
            bool removed;
            lock (_deferredBatchNoticeGate) { removed = _deferredBatchNotices.Remove(noticeKey); }
            if (removed) return false;
        }
        return true;
    }

    /// <summary>Runs the settle check for every batch a changed task belongs to. Safe to call with none.</summary>
    private void SettleBatchesForTasks(IReadOnlyCollection<string> taskIds, string? skipBatchId = null)
    {
        if (taskIds.Count == 0) return;
        List<CollabBatchRecord> batches = [];
        lock (_ledger.Gate)
        {
            foreach (var taskId in taskIds)
            {
                var batch = _ledger.FindBatchForTask(taskId);
                if (batch is not null
                    && !string.Equals(batch.BatchId, skipBatchId, StringComparison.Ordinal)
                    && batches.All(b => !ReferenceEquals(b, batch)))
                {
                    batches.Add(batch);
                }
            }
        }
        if (batches.Count == 0) return;
        _ = Task.Run(async () =>
        {
            foreach (var batch in batches)
            {
                await TrySettleBatchAsync(batch, durableReportEventId: null, ct: CancellationToken.None).ConfigureAwait(false);
            }
        });
    }

    /// <summary>The owner of the newest active batch this item belongs to, used for approvals without a structural parent.</summary>
    public string? FindBatchOwnerForItem(string itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId)) return null;
        lock (_ledger.Gate)
        {
            CollabBatchRecord? newest = null;
            foreach (var batch in _ledger.Batches.Values)
            {
                if (batch.Triggered || batch.State is CollabBatchState.Settled or CollabBatchState.Cancelled) continue;
                if (!batch.Members.Any(m => string.Equals(m.SessionId, itemId, StringComparison.Ordinal))) continue;
                if (newest is null || batch.CreatedAt > newest.CreatedAt) newest = batch;
            }
            return newest?.CallerItemId;
        }
    }

    /// <summary>Applies the configured exception rule for each batch hit by an abort, then runs the ordinary settle check once.</summary>
    private void HandleBatchesForAbortedTasks(IReadOnlyCollection<string> taskIds, CollabAbortKind abortKind, string detail)
    {
        if (taskIds.Count == 0) return;
        List<(CollabBatchRecord Batch, string TaskId, string SessionId)> hits = [];
        lock (_ledger.Gate)
        {
            foreach (var taskId in taskIds.Distinct(StringComparer.Ordinal))
            {
                var batch = _ledger.FindBatchForTask(taskId);
                var member = batch?.Members.FirstOrDefault(m => string.Equals(m.TaskId, taskId, StringComparison.Ordinal));
                if (batch is not null && member is not null
                    && hits.All(h => !ReferenceEquals(h.Batch, batch) || h.TaskId != taskId))
                {
                    hits.Add((batch, taskId, member.SessionId));
                }
            }
        }
        if (hits.Count == 0) return;
        _ = Task.Run(async () =>
        {
            List<CollabBatchRecord> affectedBatches = [];
            HashSet<string> affectedBatchIds = new(StringComparer.Ordinal);
            foreach (var hit in hits)
            {
                if (affectedBatchIds.Add(hit.Batch.BatchId))
                {
                    affectedBatches.Add(hit.Batch);
                }
                if (abortKind == CollabAbortKind.UserStop) continue;
                var exceptionKind = abortKind switch
                {
                    CollabAbortKind.Error => CollabBatchExceptionKind.Error,
                    CollabAbortKind.ProcessExit => CollabBatchExceptionKind.ProcessExit,
                    CollabAbortKind.Disconnect => CollabBatchExceptionKind.Disconnect,
                    _ => CollabBatchExceptionKind.Error,
                };
                await ApplyBatchExceptionAsync(
                    hit.Batch,
                    exceptionKind,
                    detail,
                    hit.SessionId,
                    hit.TaskId,
                    CancellationToken.None,
                    runOrdinarySettle: false).ConfigureAwait(false);
            }
            foreach (var batch in affectedBatches)
            {
                await TrySettleBatchAsync(batch, durableReportEventId: null, ct: CancellationToken.None).ConfigureAwait(false);
            }
        });
    }

    /// <summary>Records one exceptional fact once and performs only the policy explicitly configured for it.</summary>
    private async Task<BatchSettlementResult?> ApplyBatchExceptionAsync(
        CollabBatchRecord batch,
        CollabBatchExceptionKind exceptionKind,
        string detail,
        string memberSessionId,
        string faultingTaskId,
        CancellationToken ct,
        string? durableReportEventId = null,
        bool runOrdinarySettle = true)
    {
        CollabBatchExceptionPolicy policy;
        string memberLabel;
        var wasPaused = false;
        var factKey = $"{faultingTaskId}:{exceptionKind.ToKey()}";
        lock (_ledger.Gate)
        {
            if (batch.Triggered || batch.ExceptionalEvents.Contains(factKey, StringComparer.Ordinal)) return null;
            batch.ExceptionalEvents.Add(factKey);
            policy = batch.ExceptionalRules.TryGetValue(exceptionKind, out var configured)
                ? configured
                : CollabBatchExceptionPolicy.RecordOnly;
            memberLabel = _index.FindItem(memberSessionId)?.DisplayTitle ?? memberSessionId;
            if (policy == CollabBatchExceptionPolicy.PauseForHuman)
            {
                wasPaused = batch.Paused;
                batch.Paused = true;
            }
            _ledger.Touch(batch);
        }
        if (!_ledger.Flush())
        {
            lock (_ledger.Gate)
            {
                batch.ExceptionalEvents.Remove(factKey);
                if (policy == CollabBatchExceptionPolicy.PauseForHuman) batch.Paused = wasPaused;
                _ledger.Touch(batch);
            }
            return null;
        }
        RaiseChangedForItems(CollabChangeKind.Topology, batch.CallerItemId);

        if (policy is CollabBatchExceptionPolicy.WakeImmediately or CollabBatchExceptionPolicy.PauseForHuman)
        {
            await DeliverBatchNoticeAsync(batch, exceptionKind, policy, memberLabel, detail, factKey, ct).ConfigureAwait(false);
        }
        if (policy == CollabBatchExceptionPolicy.FailFastCancelBatch)
        {
            await CancelRemainingBatchMembersAsync(batch, faultingTaskId, detail, ct).ConfigureAwait(false);
            var silent = batch.JoinPolicy == CollabBatchJoinPolicy.Manual;
            return await TrySettleBatchCoreAsync(
                batch,
                durableReportEventId,
                ct: ct,
                force: true,
                forcedReason: $"fail_fast:{exceptionKind.ToKey()}",
                forceSilent: silent).ConfigureAwait(false);
        }
        if (runOrdinarySettle)
        {
            return await TrySettleBatchAsync(batch, durableReportEventId: null, ct: ct).ConfigureAwait(false);
        }
        return null;
    }

    private async Task DeliverBatchNoticeAsync(
        CollabBatchRecord batch,
        CollabBatchExceptionKind exceptionKind,
        CollabBatchExceptionPolicy policy,
        string memberLabel,
        string detail,
        string factKey,
        CancellationToken ct)
    {
        string batchId;
        string title;
        lock (_ledger.Gate)
        {
            batchId = batch.BatchId;
            title = batch.Title;
        }
        var envelope = CollabEnvelope.BatchNotice(
            batchId,
            title,
            exceptionKind.ToKey(),
            policy.ToKey(),
            memberLabel,
            string.IsNullOrWhiteSpace(detail) ? "The member needs attention." : detail.Trim());
        var noticeKey = $"{batchId}:{factKey}";
        var deliveryId = _ledger.NextId("bnotice");
        try
        {
            if (TryDeferBatchNotice(batch.CallerItemId, noticeKey, deliveryId, envelope))
            {
                return;
            }
            var delivered = await DeliverEnvelopeCoreAsync(
                batch.CallerItemId,
                envelope,
                threadId: null,
                taskId: null,
                expectReply: false,
                callerItemId: "",
                wakeup: null,
                reopenCompletedTask: false,
                ct: ct,
                reservedDeliveryId: deliveryId,
                requireIdle: true).ConfigureAwait(false);
            if (!delivered)
            {
                TryDeferBatchNotice(batch.CallerItemId, noticeKey, deliveryId, envelope);
            }
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
        }
    }

    /// <summary>Cancels every unfinished member except the member whose fact triggered fail-fast.</summary>
    private async Task CancelRemainingBatchMembersAsync(CollabBatchRecord batch, string faultingTaskId, string detail, CancellationToken ct)
    {
        List<string> remaining;
        lock (_ledger.Gate)
        {
            remaining = [.. batch.Members
                .Where(m => !string.Equals(m.TaskId, faultingTaskId, StringComparison.Ordinal)
                    && _ledger.Tasks.TryGetValue(m.TaskId, out var task)
                    && !task.IsFinished)
                .Select(m => m.TaskId)];
        }
        var reason = $"Batch '{batch.Title}' failed fast after another member needed attention: {detail}";
        foreach (var taskId in remaining)
        {
            await CancelTaskTreeCoreAsync(taskId, reason, ct, skipBatchId: batch.BatchId).ConfigureAwait(false);
        }
    }

    /* ==================== Routing, Wakeup & Delivery ==================== */

    private async Task<(bool Succeeded, CollabThreadRecord? Thread, string? Error)> SendMessageInternalAsync(
        string callerItemId,
        string targetItemId,
        string message,
        string? threadId,
        string? title,
        bool expectReply,
        int? maxTurnsOverride,
        bool isDirectUserRelay,
        string? taskId = null,
        string? deliveryId = null,
        CancellationToken ct = default)
    {
        if (callerItemId == targetItemId)
        {
            return (false, null, "Cannot send a collaboration message to yourself.");
        }
        if (!IsPeerVisible(callerItemId, targetItemId))
        {
            return (false, null, $"Target session '{targetItemId}' is not visible in this project/group.");
        }

        var callerItem = _index.FindItem(callerItemId);
        var targetItem = _index.FindItem(targetItemId);
        if (callerItem is null || targetItem is null)
        {
            return (false, null, "Source or target session no longer exists.");
        }

        var callerLabel = isDirectUserRelay ? $"User (via {FormatCallerLabel(callerItem)})" : FormatCallerLabel(callerItem);
        var targetLabel = FormatCallerLabel(targetItem);
        var defaultMaxHops = _policy.DefaultMaxHops;
        var callerTerminalLinkId = _terminalSessions?.Find(callerItemId)?.CurrentLinkId;

        CollabThreadRecord thread;
        int round;
        var reopenCompletedTask = false;
        lock (_ledger.Gate)
        {
            if (!string.IsNullOrWhiteSpace(threadId) && _ledger.Threads.TryGetValue(threadId, out var existing))
            {
                if ((IsBotProject(_index.FindProjectOf(callerItemId)) || IsBotProject(_index.FindProjectOf(targetItemId)))
                    && (existing.InitiatorItemId != callerItemId || existing.ParticipantItemIds.Count != 2
                        || !existing.ParticipantItemIds.Contains(callerItemId) || !existing.ParticipantItemIds.Contains(targetItemId)))
                {
                    return (false, null, "This thread does not belong to this Bot delegation.");
                }
                thread = existing;
                _ledger.AddThreadParticipant(thread, callerItemId);
                _ledger.AddThreadParticipant(thread, targetItemId);
            }
            else
            {
                var newId = string.IsNullOrWhiteSpace(threadId) ? _ledger.NextId("t") : threadId;
                thread = new CollabThreadRecord
                {
                    ThreadId = newId,
                    Title = string.IsNullOrWhiteSpace(title) ? TruncateTitle(message, 36) : title.Trim(),
                    InitiatorItemId = callerItemId,
                    ParticipantItemIds = [callerItemId, targetItemId],
                    MaxHops = maxTurnsOverride is { } m
                        ? Math.Clamp(m, CollabSettings.MinNegotiationHops, CollabSettings.MaxAllowedNegotiationHops)
                        : defaultMaxHops,
                };
                _ledger.Add(thread);
            }

            if (thread.Hops >= thread.MaxHops)
            {
                _ledger.SetThreadStatus(thread, CollabThreadStatus.PausedBudget);
                RaiseChanged(callerItemId);
                return (false, thread, $"Negotiation thread '{thread.ThreadId}' reached its hop budget ({thread.Hops}/{thread.MaxHops}). Ask the user to review or extend the thread.");
            }

            thread.Hops++;
            round = thread.Hops;
            thread.Status = CollabThreadStatus.Active;
            _ledger.AppendMessage(thread, new CollabMessageRecord
            {
                MessageId = _ledger.NextId("msg"),
                ThreadId = thread.ThreadId,
                FromItemId = isDirectUserRelay ? "user" : callerItemId,
                FromLabel = callerLabel,
                FromAgentId = callerItem.AgentId,
                ToItemId = targetItemId,
                ToLabel = targetLabel,
                Round = round,
                Text = message,
                IsUserInterjection = isDirectUserRelay,
            });

            foreach (var task in _ledger.Tasks.Values)
            {
                if (task.ThreadId != thread.ThreadId || task.TargetItemId != targetItemId) continue;
                // A different participant's follow-up may use the thread, but it does not own this caller's completed task.
                if (task.Status == CollabTaskStatus.Completed
                    && !string.Equals(task.CallerItemId, callerItemId, StringComparison.Ordinal))
                {
                    continue;
                }
                // A successor terminal link may take over work its predecessor's retirement cancelled; a user
                // cancellation has no retirement marker and stays final.
                if (task.Status == CollabTaskStatus.Completed
                    || (task.Status == CollabTaskStatus.Failed
                        && string.Equals(task.ExitReason, CollabExitReasons.ConnectFailed, StringComparison.Ordinal))
                    || (task.Status == CollabTaskStatus.Cancelled
                        && _ledger.CanReopenFromCallerTerminalRetirement(task.TaskId, callerTerminalLinkId, callerItemId)))
                {
                    reopenCompletedTask = true;
                    break;
                }
            }
        }

        var targetIsRemote = _index.FindProjectOf(targetItemId) is { } tp
            && _index.FindItem(targetItemId) is { } ti
            && ExecutionTargets.For(tp, ti).IsRemote;
        var envelopeDeliveryId = string.IsNullOrWhiteSpace(deliveryId) ? _ledger.NextId("dlv") : deliveryId;
        var envelope = CollabEnvelope.Message(thread.ThreadId, callerLabel, round, thread.MaxHops, message, expectReply, targetIsRemote, envelopeDeliveryId);
        var delivered = await DeliverEnvelopeCoreAsync(
            targetItemId,
            envelope,
            thread.ThreadId,
            taskId: taskId,
            expectReply: expectReply,
            callerItemId: callerItemId,
            wakeup: null,
            reopenCompletedTask: reopenCompletedTask,
            reservedDeliveryId: envelopeDeliveryId,
            ct: ct).ConfigureAwait(false);
        if (!delivered)
        {
            return (false, thread, $"Could not deliver message to '{targetLabel}' (session not running).");
        }

        lock (_ledger.Gate)
        {
            MarkNeedsInputAnsweredLocked(thread.ThreadId, targetItemId, callerItemId, expectReply);
        }
        _ledger.SignalWaiters();
        RaiseChangedForItems(CollabChangeKind.Topology, callerItemId, targetItemId);
        return (true, thread, null);
    }

    /// <summary>The caller's answer reached the child: clear the open question and show the next activity.</summary>
    private void MarkNeedsInputAnsweredLocked(string threadId, string targetItemId, string callerItemId, bool expectsResponse)
    {
        foreach (var task in _ledger.Tasks.Values)
        {
            if (task.ThreadId == threadId
                && task.TargetItemId == targetItemId
                && task.CallerItemId == callerItemId
                && !task.IsFinished
                && task.Outcome == CollabResults.NeedsInput)
            {
                // Keep ResultDeliveryId so an inline answer's own final report can still bind to this turn.
                _ledger.ClearReportedResult(task, keepResultDeliveryId: true);
                task.LatestActivity = expectsResponse ? "Caller answered; waiting for delegate response" : "Caller replied";
                _ledger.Touch(task);
            }
        }
    }

    internal sealed record ReplyRecord(
        bool Succeeded,
        string? Error,
        int Round,
        string? RecipientItemId,
        ReplyDeliveryOutcome DeliveryOutcome,
        string? DeliveryError,
        string? MessageId,
        string? BoundDeliveryId,
        string? Outcome,
        string Summary,
        IReadOnlyList<string> Artifacts,
        IReadOnlyList<string> ModifiedFiles,
        string? ExitReason,
        bool BatchReport,
        bool StorageFailed,
        bool BatchWakeAlreadyTriggered = false,
        bool JudgeEvidenceHeld = false)
    {
        public static ReplyRecord Fail(string error) =>
            new(false, error, 0, null, ReplyDeliveryOutcome.Failed, null, null, null, null, "", [], [], null, false, false);
    }

    private static JsonArray ToJsonArray(IReadOnlyList<string> values)
    {
        var arr = new JsonArray();
        foreach (var value in values) arr.Add((JsonNode)JsonValue.Create(value));
        return arr;
    }

    private static JsonObject StructuredResultJson(
        string? outcome,
        string summary,
        IReadOnlyList<string> artifacts,
        IReadOnlyList<string> modifiedFiles) => new()
        {
            ["outcome"] = outcome,
            ["summary"] = summary,
            ["artifacts"] = ToJsonArray(artifacts),
            ["modified_files"] = ToJsonArray(modifiedFiles),
        };

    /// <summary>Opaque references are stored exactly as sent: no trimming, truncation, or deduplication.</summary>
    private static IReadOnlyList<string> ExactStructuredReferences(IEnumerable<string>? values)
    {
        if (values is null) return [];
        var exact = new List<string>();
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value)) exact.Add(value);
        }
        return exact;
    }

    /// <summary>Rejects over-limit submissions before any state changes; accepted values are never altered.</summary>
    private static string? ValidateStructuredReferences(IEnumerable<string>? values, string field)
    {
        if (values is null) return null;
        var count = 0;
        foreach (var value in values)
        {
            if (string.IsNullOrWhiteSpace(value)) continue;
            count++;
            if (value.Length > MaxStructuredReferenceChars)
            {
                return $"'{field}' entry is longer than {MaxStructuredReferenceChars} characters; nothing was recorded.";
            }
        }
        return count > MaxStructuredReferences
            ? $"'{field}' has more than {MaxStructuredReferences} entries; nothing was recorded."
            : null;
    }

    private static bool HasFinalReportForDelivery(CollabThreadRecord thread, string deliveryId) =>
        thread.Messages.Any(message =>
            string.Equals(message.DeliveryId, deliveryId, StringComparison.Ordinal)
            && message.Outcome is CollabResults.Agreed or CollabResults.Blocked);

    internal async Task<ReplyRecord> RecordReplyAndWakeAsync(
        string responderItemId,
        string threadId,
        string message,
        string status,
        bool isImplicitFallback,
        string? outcome = null,
        string? summary = null,
        IReadOnlyList<string>? artifacts = null,
        IReadOnlyList<string>? modifiedFiles = null,
        string? explicitDeliveryId = null,
        string? resolvedDeliveryId = null,
        bool settlementResolved = false,
        string? linkedCallerItemId = null,
        string? linkedTaskId = null,
        string? recipientOverride = null,
        bool pureConversation = false,
        AcpStructuredResultMessage? structuredResult = null,
        string? wireExitReason = null,
        bool fromTurnCompletion = false,
        bool taskProjectionBlocked = false,
        string? supersededDeliveryId = null,
        string? durableEventId = null,
        string? messageId = null,
        int? reservedRound = null,
        bool dispatch = true,
        bool deferDurableDeliveryState = false,
        CancellationToken ct = default)
    {
        var responderItem = _index.FindItem(responderItemId);
        var responderLabel = responderItem is not null ? FormatCallerLabel(responderItem) : responderItemId;
        var responderBridge = _sessions.Find(responderItemId);
        var canReportStructured = responderBridge?.CanReportStructuredResult ?? false;
        var tracksActiveDelivery = responderBridge is { TracksActiveDelivery: true };
        var activeTurnDeliveryId = responderBridge?.ActiveTurnDeliveryId;
        var structuredOutcome = CollabResults.NormalizeReportOutcome(structuredResult?.Outcome);
        var effectiveOutcome = isImplicitFallback ? null : outcome ?? structuredOutcome;
        var effectiveSummary = summary ?? structuredResult?.Summary;
        var effectiveArtifacts = artifacts ?? structuredResult?.Artifacts;
        var effectiveModifiedFiles = modifiedFiles ?? structuredResult?.ModifiedFiles;
        var recordOutcome = isImplicitFallback ? null : effectiveOutcome;
        var exitReason = wireExitReason
            ?? (isImplicitFallback
                ? (canReportStructured ? CollabResults.TentativeImplicitReport : CollabResults.AmbiguousTerminalOutput)
                : CollabResults.ExitReasonForOutcome(effectiveOutcome) ?? structuredResult?.ExitReason);
        var recordArtifacts = ExactStructuredReferences(effectiveArtifacts);
        var recordModifiedFiles = ExactStructuredReferences(effectiveModifiedFiles);
        var recordSummary = TruncateBody(string.IsNullOrWhiteSpace(effectiveSummary) ? message : effectiveSummary.Trim(), _policy.MaxReplyChars);
        var expectsResponse = !isImplicitFallback && !pureConversation
            && recordOutcome is CollabResults.Continue or CollabResults.NeedsInput;

        string? recipientId = null;
        var settledRecipientId = isImplicitFallback ? linkedCallerItemId : null;
        var settledCallerItemId = linkedCallerItemId;
        var settledTaskId = linkedTaskId;
        int round;
        int maxHops;
        string threadTitle;
        long replySeq;
        string? appendedMessageId = null;
        List<(string TaskId, long Seq)> matchingTasks = [];
        List<string>? extraRetiredDeliveries = null;
        List<string>? retiredTaskDeliveries = null;
        string? settledDeliveryId = null;
        var callerActivelyAwaiting = false;
        var alreadyProjected = false;
        CollabBatchRecord? reportBatch = null;
        string? replayRestoredTaskId = null;
        var suppressIndividualWake = false;
        ReplyRecord? heldReply = null;
        var flushHeldReport = false;
        round = 0;
        maxHops = 0;
        threadTitle = "";
        replySeq = 0;

        lock (_ledger.Gate)
        {
            if (!_ledger.Threads.TryGetValue(threadId, out var thread))
            {
                if (durableEventId is not null) _ledger.ReleaseDeliveryClaim(durableEventId);
                return ReplyRecord.Fail($"Unknown collaboration thread '{threadId}'.");
            }
            if (!thread.ParticipantItemIds.Contains(responderItemId, StringComparer.Ordinal))
            {
                if (durableEventId is not null) _ledger.ReleaseDeliveryClaim(durableEventId);
                return ReplyRecord.Fail($"You are not a participant of thread '{threadId}'.");
            }

            if (!string.IsNullOrWhiteSpace(supersededDeliveryId)
                && _ledger.FindPendingByDelivery(responderItemId, threadId, supersededDeliveryId) is null)
            {
                // This automatic fallback observed a turn that an explicit report already settled. It may have been
                // scheduled before that report acknowledged, but applying it last must not rewrite the authoritative
                // thread result, summary, delivery or status.
                return new ReplyRecord(
                    true, null, thread.Hops, null, ReplyDeliveryOutcome.Skipped, null, null, null, null, "", [], [], null, false, false);
            }

            // A racing cancel may settle the task while this reply is queued. Do not then flip the thread to agreed,
            // append its message or wake the owner: the cancellation owns the whole terminal transition.
            var threadTasks = _ledger.Tasks.Values
                .Where(t => t.ThreadId == threadId && t.TargetItemId == responderItemId)
                .ToList();

            bool MatchesSettledTask(CollabTaskRecord task) =>
                !string.IsNullOrWhiteSpace(settledTaskId)
                    ? string.Equals(task.TaskId, settledTaskId, StringComparison.Ordinal)
                    : !string.IsNullOrWhiteSpace(resolvedDeliveryId)
                        && (string.Equals(task.ResultDeliveryId, resolvedDeliveryId, StringComparison.Ordinal)
                            || string.Equals(task.DeliveryId, resolvedDeliveryId, StringComparison.Ordinal));
            bool CanRestoreInterruptedTask(CollabTaskRecord task) =>
                durableEventId is not null
                && !dispatch
                && !pureConversation
                && !taskProjectionBlocked
                && (recordOutcome is CollabResults.Agreed or CollabResults.Blocked
                    || status is CollabResults.Agreed or CollabResults.Blocked)
                && _ledger.WasInterruptedByRestart(task)
                && MatchesSettledTask(task);

            // A retry of a durable report whose message already reached the thread (or aged out of the 40-message
            // persisted tail) must not append or settle again. The aged-out heuristic is only safe for an already
            // projected report: a restart-interrupted task still needs a terminal replay to restore its result and
            // member. An aged-out progress replay must never re-append the old hop or rewrite the thread status.
            var projectedMessage = !string.IsNullOrWhiteSpace(messageId)
                ? thread.Messages.FirstOrDefault(m => string.Equals(m.MessageId, messageId, StringComparison.Ordinal))
                : null;
            var agedOutOfRetainedTail = !string.IsNullOrWhiteSpace(messageId)
                && reservedRound is { } rr
                && thread.Messages.Count > 0
                && rr < thread.Messages[0].Round;
            var replayRestoresInterruptedTask = agedOutOfRetainedTail && threadTasks.Any(CanRestoreInterruptedTask);
            alreadyProjected = projectedMessage is not null || (agedOutOfRetainedTail && !replayRestoresInterruptedTask);

            if (fromTurnCompletion && threadTasks.Count > 0 && threadTasks.All(t => t.IsFinished))
            {
                return ReplyRecord.Fail("The task for this reply was already settled; no thread message or wakeup was recorded.");
            }

            // Judge evidence gate: a successful final report is not merely a delayed task status. Until the
            // admission-time confirmation is durable, persist a redacted/reserved recovery intent on the task and
            // project no reply/thread/batch/parent-readiness milestone as success. Confirmation (or startup recovery
            // after confirmation) re-drives this same ordinary path once.
            var heldJudgeTaskId = settledTaskId
                ?? threadTasks.FirstOrDefault(t => t.IndependentJudgeRequested && !t.IsFinished)?.TaskId;
            var successfulFinalReport = !pureConversation
                && !taskProjectionBlocked
                && recordOutcome is not (CollabResults.Continue or CollabResults.NeedsInput or CollabResults.Blocked);
            if (successfulFinalReport && !string.IsNullOrWhiteSpace(heldJudgeTaskId))
            {
                IndependentJudgeExpectation? unresolved = null;
                var heldMessageId = messageId;
                lock (_snapshotAuthorityGate)
                {
                    unresolved = _independentJudgeExpectations.Values.FirstOrDefault(e =>
                        string.Equals(e.TaskId, heldJudgeTaskId, StringComparison.Ordinal)
                        && !e.ConfirmationPublished);
                    if (unresolved is not null
                        && _ledger.Tasks.TryGetValue(heldJudgeTaskId, out var heldTask)
                        && !heldTask.IsFinished)
                    {
                        if (heldTask.HeldJudgeReport is null)
                        {
                            heldMessageId = string.IsNullOrWhiteSpace(messageId) ? _ledger.NextId("msg") : messageId;
                            var heldSettlementResolved = settlementResolved
                                || (fromTurnCompletion && !isImplicitFallback && !string.IsNullOrWhiteSpace(explicitDeliveryId));
                            var heldResolvedDeliveryId = resolvedDeliveryId
                                ?? (heldSettlementResolved ? explicitDeliveryId : null);
                            heldTask.HeldJudgeReport = new CollabHeldJudgeReport
                            {
                                ResponderItemId = responderItemId,
                                ThreadId = threadId,
                                Message = message,
                                Status = status,
                                IsImplicitFallback = isImplicitFallback,
                                Outcome = recordOutcome,
                                Summary = recordSummary,
                                Artifacts = [.. recordArtifacts],
                                ModifiedFiles = [.. recordModifiedFiles],
                                ExplicitDeliveryId = explicitDeliveryId,
                                ResolvedDeliveryId = heldResolvedDeliveryId,
                                SettlementResolved = heldSettlementResolved,
                                LinkedCallerItemId = linkedCallerItemId,
                                LinkedTaskId = linkedTaskId ?? heldJudgeTaskId,
                                RecipientOverride = recipientOverride ?? (heldSettlementResolved ? linkedCallerItemId : null),
                                ExitReason = exitReason,
                                FromTurnCompletion = fromTurnCompletion,
                                DurableEventId = durableEventId,
                                MessageId = heldMessageId,
                                ReservedRound = reservedRound,
                                Dispatch = dispatch,
                                DeferDurableDeliveryState = deferDurableDeliveryState,
                            };
                            _ledger.MarkDirtyLocked();
                            flushHeldReport = true;
                        }
                        else
                        {
                            heldMessageId = heldTask.HeldJudgeReport.MessageId ?? heldMessageId;
                        }
                        unresolved.HeldDurableEventId ??= durableEventId;
                    }
                }
                if (unresolved is not null)
                {
                    heldReply = new ReplyRecord(
                        true,
                        null,
                        thread.Hops,
                        recipientOverride,
                        ReplyDeliveryOutcome.Skipped,
                        null,
                        heldMessageId,
                        resolvedDeliveryId ?? explicitDeliveryId,
                        recordOutcome,
                        recordSummary,
                        recordArtifacts,
                        recordModifiedFiles,
                        exitReason,
                        false,
                        false,
                        JudgeEvidenceHeld: true);
                    goto finishHeldReply;
                }
                if (_ledger.Tasks.TryGetValue(heldJudgeTaskId, out var judge) && judge.IndependentJudgeRequested
                    && !HasDurableIndependentJudgeEvidenceLocked(judge.TaskId, responderItemId))
                {
                    return ReplyRecord.Fail("No durable independent-judge confirmation exists for this task.");
                }
            }
            if (alreadyProjected)
            {
                round = projectedMessage?.Round ?? reservedRound ?? thread.Hops;
                maxHops = thread.MaxHops;
                threadTitle = thread.Title;
                recipientId = !string.IsNullOrWhiteSpace(recipientOverride)
                    && !string.Equals(recipientOverride, responderItemId, StringComparison.Ordinal)
                    && thread.ParticipantItemIds.Contains(recipientOverride, StringComparer.Ordinal)
                        ? recipientOverride
                        : ResolveReplyRecipientLocked(thread, responderItemId);
                replySeq = thread.UpdatedSeq;
                appendedMessageId = messageId;
                settledDeliveryId = resolvedDeliveryId;
                if (!pureConversation && !taskProjectionBlocked)
                {
                    CollabTaskRecord? projectedTask = null;
                    if (!string.IsNullOrWhiteSpace(settledTaskId))
                    {
                        _ledger.Tasks.TryGetValue(settledTaskId, out projectedTask);
                    }
                    else if (!string.IsNullOrWhiteSpace(settledDeliveryId))
                    {
                        projectedTask = threadTasks.FirstOrDefault(t =>
                            string.Equals(t.ResultDeliveryId, settledDeliveryId, StringComparison.Ordinal)
                            || string.Equals(t.DeliveryId, settledDeliveryId, StringComparison.Ordinal));
                    }
                    else if (!string.IsNullOrWhiteSpace(settledCallerItemId))
                    {
                        projectedTask = threadTasks.FirstOrDefault(t =>
                            string.Equals(t.CallerItemId, settledCallerItemId, StringComparison.Ordinal));
                    }
                    if (projectedTask is not null
                        && _ledger.FindBatchForTask(projectedTask.TaskId) is { } memberBatch
                        && string.Equals(memberBatch.CallerItemId, projectedTask.CallerItemId, StringComparison.Ordinal))
                    {
                        reportBatch = memberBatch;
                    }
                }
            }
            else
            {
                void ApplySettled(PendingExpectation settled)
                {
                    settled.SettledExplicitly = true;
                    settledDeliveryId = settled.DeliveryId;
                    settledCallerItemId = settled.CallerItemId;
                    settledTaskId = settled.TaskId;
                    settledRecipientId = settled.CallerItemId;
                    _ledger.RemoveActiveWakeupByDeliveryId(responderItemId, settled.DeliveryId);
                }

                var runningTasks = _ledger.Tasks.Values
                    .Where(t => t.ThreadId == threadId && t.TargetItemId == responderItemId && !t.IsFinished)
                    .OrderByDescending(t => t.UpdatedSeq)
                    .ToList();
                var admittedDeliveryId = tracksActiveDelivery ? activeTurnDeliveryId : null;
                var admittedOpen = !string.IsNullOrWhiteSpace(admittedDeliveryId)
                    && !HasFinalReportForDelivery(thread, admittedDeliveryId);

                // Mark matching pending expectation settled so an explicit reply_thread won't fire again at end_turn
                // while preserving queued follow-ups for other threads/tasks on the same worker.
                if (isImplicitFallback)
                {
                    if (!string.IsNullOrWhiteSpace(explicitDeliveryId)
                        && _ledger.IsDeliveryClaimedByOther(explicitDeliveryId, durableEventId))
                    {
                        taskProjectionBlocked = true;
                        settledDeliveryId = null;
                    }
                    else
                    {
                        settledDeliveryId = string.IsNullOrWhiteSpace(explicitDeliveryId) ? null : explicitDeliveryId;
                    }
                }
                else if (pureConversation)
                {
                    // A pure conversational reply answers the latest speaker; it does not consume a delivery or change a task.
                }
                else if (settlementResolved)
                {
                    // A durable report resolved its settlement before the flush (including "no delivery"); it must
                    // never infer a delivery that arrived later.
                    if (!string.IsNullOrWhiteSpace(resolvedDeliveryId))
                    {
                        var intended = _ledger.FindPendingByDelivery(responderItemId, threadId, resolvedDeliveryId);
                        if (intended is not null)
                        {
                            if (_ledger.IsDeliveryClaimedByOther(intended.DeliveryId, durableEventId))
                            {
                                taskProjectionBlocked = true;
                                settledCallerItemId ??= intended.CallerItemId;
                                settledTaskId ??= intended.TaskId;
                            }
                            else
                            {
                                ApplySettled(intended);
                            }
                        }
                        else if (!taskProjectionBlocked)
                        {
                            settledDeliveryId = resolvedDeliveryId;
                        }
                    }
                }
                else if (tracksActiveDelivery && !admittedOpen)
                {
                    // A typed repeat of a closed turn must not append, advance hops, rewrite thread outcome or wake a
                    // different participant. A genuine follow-up needs a new admitted delivery (send_message or a new turn).
                    return ReplyRecord.Fail(TypedReportRequiresOpenTurn);
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(explicitDeliveryId))
                    {
                        if (tracksActiveDelivery
                            && !string.IsNullOrWhiteSpace(admittedDeliveryId)
                            && !string.Equals(explicitDeliveryId, admittedDeliveryId, StringComparison.Ordinal))
                        {
                            return ReplyRecord.Fail(
                                $"delivery_id '{explicitDeliveryId}' is not the active turn; the admitted delivery is '{admittedDeliveryId}'.");
                        }
                        if (_ledger.IsDeliveryClaimedByOther(explicitDeliveryId, durableEventId))
                        {
                            return ReplyRecord.Fail(
                                $"delivery_id '{explicitDeliveryId}' is already being settled by another report; no reply was recorded.");
                        }
                        var settled = _ledger.FindPendingByDelivery(responderItemId, threadId, explicitDeliveryId);
                        if (settled is not null)
                        {
                            ApplySettled(settled);
                        }
                        else
                        {
                            var anchored = runningTasks.FirstOrDefault(t =>
                                string.Equals(t.ResultDeliveryId, explicitDeliveryId, StringComparison.Ordinal)
                                || string.Equals(t.DeliveryId, explicitDeliveryId, StringComparison.Ordinal));
                            if (anchored is not null)
                            {
                                // The same turn may report progress and then a final result under one delivery.
                                settledDeliveryId = explicitDeliveryId;
                                settledCallerItemId = anchored.CallerItemId;
                                settledTaskId = anchored.TaskId;
                                settledRecipientId = anchored.CallerItemId;
                            }
                            else if (!string.IsNullOrWhiteSpace(linkedTaskId)
                                && runningTasks.FirstOrDefault(t => string.Equals(t.TaskId, linkedTaskId, StringComparison.Ordinal)) is { } linkedTask)
                            {
                                // A caller answer opens a new follow-up delivery on the still-running task; turn completion
                                // links that task explicitly, so the new delivery settles it without widening reply_thread.
                                settledDeliveryId = explicitDeliveryId;
                                settledCallerItemId = linkedTask.CallerItemId;
                                settledTaskId = linkedTask.TaskId;
                                settledRecipientId = linkedTask.CallerItemId;
                            }
                            else if (fromTurnCompletion && !string.IsNullOrWhiteSpace(linkedCallerItemId))
                            {
                                // Turn completion already popped the caller's follow-up pending (for example after reopening
                                // a completed task or on a thread-only remote turn). Keep its exact delivery and caller.
                                settledDeliveryId = explicitDeliveryId;
                                settledCallerItemId = linkedCallerItemId;
                                settledRecipientId = linkedCallerItemId;
                                var callerRunning = runningTasks
                                    .Where(t => string.Equals(t.CallerItemId, linkedCallerItemId, StringComparison.Ordinal))
                                    .ToList();
                                if (callerRunning.Count == 1)
                                {
                                    settledTaskId = callerRunning[0].TaskId;
                                }
                            }
                            else if (_ledger.Tasks.Values.Any(t =>
                                         t.ThreadId == threadId
                                         && t.TargetItemId == responderItemId
                                         && t.IsFinished
                                         && (string.Equals(t.ResultDeliveryId, explicitDeliveryId, StringComparison.Ordinal)
                                             || string.Equals(t.DeliveryId, explicitDeliveryId, StringComparison.Ordinal))))
                            {
                                return ReplyRecord.Fail(
                                    $"delivery_id '{explicitDeliveryId}' was already settled for this turn; a new turn needs a new delivery.");
                            }
                            else if (tracksActiveDelivery
                                && admittedOpen
                                && string.Equals(explicitDeliveryId, admittedDeliveryId, StringComparison.Ordinal)
                                && _ledger.FindSettledPendingByDelivery(responderItemId, threadId, explicitDeliveryId) is { } prior)
                            {
                                // The same admitted turn reported progress already; its final may still use that id.
                                settledDeliveryId = explicitDeliveryId;
                                settledCallerItemId = prior.CallerItemId;
                                settledTaskId = prior.TaskId;
                                settledRecipientId = prior.CallerItemId;
                            }
                            else
                            {
                                return ReplyRecord.Fail($"delivery_id '{explicitDeliveryId}' is not an open delivery for this thread; no reply was recorded.");
                            }
                        }
                    }
                    else if (tracksActiveDelivery)
                    {
                        // A live local GUI/PTY has active-turn evidence. An omitted report binds only to the admitted
                        // turn, stays bound through progress, and becomes unbound after that turn's final/end-turn.
                        if (admittedOpen)
                        {
                            var pending = _ledger.FindPendingByDelivery(responderItemId, threadId, admittedDeliveryId!);
                            if (pending is not null)
                            {
                                if (_ledger.IsDeliveryClaimedByOther(pending.DeliveryId, durableEventId))
                                {
                                    taskProjectionBlocked = true;
                                }
                                else
                                {
                                    ApplySettled(pending);
                                }
                            }
                            else if (_ledger.IsDeliveryClaimedByOther(admittedDeliveryId, durableEventId))
                            {
                                taskProjectionBlocked = true;
                            }
                            else
                            {
                                settledDeliveryId = admittedDeliveryId;
                                var prior = _ledger.FindSettledPendingByDelivery(responderItemId, threadId, admittedDeliveryId!);
                                if (prior is not null)
                                {
                                    settledCallerItemId = prior.CallerItemId;
                                    settledTaskId = prior.TaskId;
                                    settledRecipientId = prior.CallerItemId;
                                }
                                else
                                {
                                    var task = runningTasks.FirstOrDefault(t =>
                                        string.Equals(t.ResultDeliveryId, admittedDeliveryId, StringComparison.Ordinal)
                                        || string.Equals(t.DeliveryId, admittedDeliveryId, StringComparison.Ordinal));
                                    if (task is not null)
                                    {
                                        settledCallerItemId = task.CallerItemId;
                                        settledTaskId = task.TaskId;
                                        settledRecipientId = task.CallerItemId;
                                    }
                                }
                            }
                        }
                    }
                    else if (runningTasks.Count == 1)
                    {
                        var task = runningTasks[0];
                        var pending = _ledger.FindPendingForTaskOrCaller(responderItemId, threadId, task.TaskId, task.CallerItemId);
                        if (pending is not null)
                        {
                            if (_ledger.IsDeliveryClaimedByOther(pending.DeliveryId, durableEventId))
                            {
                                // Another durable writer holds this turn: append unbound text without finishing the task.
                                taskProjectionBlocked = true;
                            }
                            else
                            {
                                ApplySettled(pending);
                            }
                        }
                        else
                        {
                            // Inline answers consume no new pending. Keep the running turn's delivery as the anchor for its
                            // own final report instead of falling through to an unrelated participant's pending.
                            var anchor = string.IsNullOrWhiteSpace(task.ResultDeliveryId) ? task.DeliveryId : task.ResultDeliveryId;
                            if (!string.IsNullOrWhiteSpace(anchor))
                            {
                                if (_ledger.IsDeliveryClaimedByOther(anchor, durableEventId))
                                {
                                    taskProjectionBlocked = true;
                                }
                                else
                                {
                                    settledDeliveryId = anchor;
                                    settledCallerItemId = task.CallerItemId;
                                    settledTaskId = task.TaskId;
                                    settledRecipientId = task.CallerItemId;
                                }
                            }
                        }
                    }
                    else
                    {
                        PendingExpectation? settled = null;
                        if (runningTasks.Count > 1)
                        {
                            var runningTaskIds = runningTasks.Select(t => t.TaskId).ToHashSet(StringComparer.Ordinal);
                            settled = _ledger.FindPendingForRunningTasks(responderItemId, threadId, runningTaskIds);
                        }
                        if (settled is null && !string.IsNullOrWhiteSpace(activeTurnDeliveryId))
                        {
                            // Only the turn actually admitted to the foreground can be reported without an explicit id.
                            settled = _ledger.FindPendingByDelivery(responderItemId, threadId, activeTurnDeliveryId);
                        }
                        if (settled is null && !tracksActiveDelivery)
                        {
                            // Legacy/remote bridges have no active-turn evidence; keep their old thread fallback.
                            settled = _ledger.FindPendingForExplicitSettlement(responderItemId, threadId, null);
                        }
                        if (settled is not null)
                        {
                            if (_ledger.IsDeliveryClaimedByOther(settled.DeliveryId, durableEventId))
                            {
                                taskProjectionBlocked = true;
                            }
                            else
                            {
                                ApplySettled(settled);
                            }
                        }
                        // No active delivery match: keep this an unbound supplemental reply. Never fall through to another
                        // participant's queued pending expectation.
                    }
                }

                // A late report may append its message, but it must not turn a cancelled negotiation back into a
                // successful one; cancellation is already the authoritative outcome for this thread.
                if (thread.Status != CollabThreadStatus.Cancelled)
                {
                    thread.Status = status switch
                    {
                        "continue" when thread.Hops >= thread.MaxHops => CollabThreadStatus.PausedBudget,
                        "agreed" => CollabThreadStatus.Agreed,
                        "blocked" => CollabThreadStatus.Blocked,
                        _ => CollabThreadStatus.Active,
                    };
                }

                // A durable report reserved its round before the event was flushed; keep it when it is still the next one.
                var nextRound = Math.Max(thread.Hops + 1, reservedRound ?? 0);
                thread.Hops = nextRound;
                round = nextRound;
                maxHops = thread.MaxHops;
                threadTitle = thread.Title;
                var preferredRecipient = !string.IsNullOrWhiteSpace(recipientOverride) ? recipientOverride : settledRecipientId;
                recipientId = !string.IsNullOrWhiteSpace(preferredRecipient)
                    && !string.Equals(preferredRecipient, responderItemId, StringComparison.Ordinal)
                    && thread.ParticipantItemIds.Contains(preferredRecipient, StringComparer.Ordinal)
                        ? preferredRecipient
                        : ResolveReplyRecipientLocked(thread, responderItemId);

                appendedMessageId = messageId ?? _ledger.NextId("msg");
                _ledger.AppendMessage(thread, new CollabMessageRecord
                {
                    MessageId = appendedMessageId,
                    ThreadId = threadId,
                    FromItemId = responderItemId,
                    FromLabel = responderLabel,
                    FromAgentId = responderItem?.AgentId,
                    ToItemId = recipientId,
                    ToLabel = recipientId is not null && _index.FindItem(recipientId) is { } rec ? FormatCallerLabel(rec) : null,
                    Round = round,
                    Text = TruncateBody(message, _policy.MaxReplyChars),
                    Status = status,
                    Outcome = recordOutcome,
                    Summary = recordSummary,
                    Artifacts = [.. recordArtifacts],
                    ModifiedFiles = [.. recordModifiedFiles],
                    DeliveryId = settledDeliveryId,
                    ExitReason = exitReason,
                });
                replySeq = thread.UpdatedSeq;

                if (durableEventId is not null && round != reservedRound)
                {
                    // A concurrent message advanced the thread while save #1 was in flight; persist the settled round
                    // so live and post-restart replays match the first acknowledgement.
                    UpdateDurableEventPayloadLocked(durableEventId, p => p["round"] = round);
                }

                // A reply answers one delivery. Only that delivery's task, or a thread-only follow-up from the same
                // caller, may change; a pure conversation, a claimed turn or another participant's request leaves tasks alone.
                var taskOwnerItemId = settledCallerItemId;
                if (!pureConversation && !taskProjectionBlocked)
                {
                    // A durable replay of a terminal report may complete the task the restart cancelled before that
                    // report's projection was lost. Nothing else may reopen a finished task here.
                    foreach (var task in _ledger.Tasks.Values)
                    {
                        if (task.ThreadId != threadId || task.TargetItemId != responderItemId) continue;
                        var canRestoreInterruptedTask = CanRestoreInterruptedTask(task);
                        if (task.IsFinished && !canRestoreInterruptedTask) continue;
                        if (!string.IsNullOrWhiteSpace(settledTaskId))
                        {
                            if (!string.Equals(task.TaskId, settledTaskId, StringComparison.Ordinal)) continue;
                        }
                        else if (!canRestoreInterruptedTask
                            && (string.IsNullOrWhiteSpace(taskOwnerItemId)
                                || !string.Equals(task.CallerItemId, taskOwnerItemId, StringComparison.Ordinal)))
                        {
                            continue;
                        }

                        var memberBatch = _ledger.FindBatchForTask(task.TaskId);
                        var ownedMember = memberBatch is not null
                            && string.Equals(memberBatch.CallerItemId, task.CallerItemId, StringComparison.Ordinal);
                        var isHumanFanOut = CollabFanOut.IsHumanOwnerKey(task.CallerItemId);
                        if (ownedMember && _ledger.WasInterruptedByRestart(task)) replayRestoredTaskId = task.TaskId;
                        var batchFinal = ownedMember && (!isImplicitFallback || isHumanFanOut)
                            && recordOutcome is not (CollabResults.NeedsInput or CollabResults.Continue);
                        if (ownedMember && !batchFinal)
                        {
                            // A batch member's progress or tentative end-of-turn text is recorded, but only an explicit
                            // final report settles its task for an all batch.
                            _ledger.SetTaskStatus(task, CollabTaskStatus.Running, "Progress reported", recordSummary);
                        }
                        else if (recordOutcome is CollabResults.NeedsInput or CollabResults.Continue)
                        {
                            task.LatestActivity = recordOutcome == CollabResults.NeedsInput
                                ? "Waiting for caller input"
                                : "Continuing";
                            task.ResultSummary = recordSummary;
                        }
                        else
                        {
                            var settlementLabel = isImplicitFallback ? "Turn ended (reported automatically)" : status == "agreed" ? "Agreed & completed" : "Blocked";
                            var settlementStatus = status == "blocked" ? CollabTaskStatus.Failed : CollabTaskStatus.Completed;
                            // Order settlement with the evidence outcome: a successful judge outcome is held while
                            // its required confirmation transaction is in flight and is released only after the
                            // durable publication completes; a failed save routes the task through ordinary cleanup
                            // instead, so a missing confirmation can never leave a successful judge outcome.
                            var held = settlementStatus == CollabTaskStatus.Completed
                                && TryHoldJudgeCompletionLocked(task, settlementLabel, recordSummary, exitReason);
                            if (!held)
                            {
                                _ledger.SetTaskStatus(task, settlementStatus, settlementLabel, recordSummary, exitReason);
                            }
                            // Drop any superseded deferred/follow-up pending bound strictly to this now-finished task.
                            _ledger.RemovePendingByTaskId(responderItemId, task.TaskId, retiredTaskDeliveries ??= [], onlyDeferred: true);
                        }
                        if (ownedMember)
                        {
                            var member = memberBatch!.Members.FirstOrDefault(m => string.Equals(m.TaskId, task.TaskId, StringComparison.Ordinal));
                            if (member is not null)
                            {
                                // A turn-end fallback is only tentative; it must never replace an explicit report.
                                if (isImplicitFallback)
                                {
                                    member.TentativeReported = true;
                                }
                                else
                                {
                                    member.Reported = true;
                                }
                                if (!isImplicitFallback || !member.Reported)
                                {
                                    member.ReportStatus = status;
                                    member.ReportText = recordSummary;
                                    member.ReportedAt = DateTimeOffset.UtcNow;
                                }
                                _ledger.Touch(memberBatch);
                            }
                            reportBatch = memberBatch;
                        }
                        task.Outcome = recordOutcome;
                        task.ExitReason = exitReason;
                        task.ReportedSummary = recordSummary;
                        task.ResultDeliveryId = settledDeliveryId;
                        task.Artifacts = [.. recordArtifacts];
                        task.ModifiedFiles = [.. recordModifiedFiles];
                        _ledger.Touch(task);
                        matchingTasks.Add((task.TaskId, task.UpdatedSeq));
                    }
                }
            }

            suppressIndividualWake = reportBatch is not null;

            if (retiredTaskDeliveries is { Count: > 0 })
            {
                extraRetiredDeliveries = retiredTaskDeliveries;
            }

            // The reservation has done its job once the thread projection is decided; failed writes and failed
            // projections released it earlier.
            if (durableEventId is not null) _ledger.ReleaseDeliveryClaim(durableEventId);
        }
    finishHeldReply:
        if (heldReply is not null)
        {
            if (flushHeldReport) _ledger.Flush();
            return heldReply;
        }
        FlushReadyDeferredTurns();

        if (reportBatch is not null && replayRestoredTaskId is not null && durableEventId is not null && !dispatch)
        {
            ScheduleRecoveryForReplayedBatchMember(reportBatch, replayRestoredTaskId);
        }

        if (!alreadyProjected && !string.IsNullOrWhiteSpace(settledDeliveryId))
        {
            _deliveryTracker.UntrackDelivery(_sessions.Find(responderItemId), settledDeliveryId);
        }
        if (extraRetiredDeliveries is { Count: > 0 })
        {
            _deliveryTracker.UntrackDeliveries(_sessions.Find(responderItemId), extraRetiredDeliveries);
        }

        if (!alreadyProjected && matchingTasks.Count > 0)
        {
            await TryAutoFetchCompletedTasksAsync([.. matchingTasks.Select(m => m.TaskId)], ct).ConfigureAwait(false);
        }

        if (!alreadyProjected)
        {
            var settledTaskIds = matchingTasks.Count > 0 ? matchingTasks.Select(m => m.TaskId).ToList() : null;
            var signaledWaiters = _ledger.SignalWaiters(threadId, settledTaskIds);
            // Only skip queueing a wakeup when an active, non-cancelled await_events waiter for the recipient
            // was actually signaled here — checking earlier (before auto-fetch) races with waiter timeout/cancel
            // and can drop the wakeup altogether, leaving the parent waiting indefinitely.
            if (recipientId is not null && dispatch && !suppressIndividualWake)
            {
                callerActivelyAwaiting = signaledWaiters.Any(w =>
                    !w.IsCancelled && string.Equals(w.CallerItemId, recipientId, StringComparison.Ordinal));
                if (callerActivelyAwaiting && !pureConversation)
                {
                    lock (_ledger.Gate)
                    {
                        MarkNeedsInputAnsweredLocked(threadId, recipientId, responderItemId, expectsResponse);
                    }
                }
            }
            RaiseChangedForItems(CollabChangeKind.Topology, responderItemId, recipientId);
        }
        else if (recipientId is not null && dispatch && !suppressIndividualWake)
        {
            var taskIds = matchingTasks.Select(m => m.TaskId).ToList();
            lock (_ledger.Gate)
            {
                callerActivelyAwaiting = _ledger.Waiters.Any(w =>
                    !w.IsCancelled && w.CallerItemId == recipientId && w.Matches(threadId, taskIds));
                if (callerActivelyAwaiting && !pureConversation)
                {
                    MarkNeedsInputAnsweredLocked(threadId, recipientId, responderItemId, expectsResponse);
                }
            }
        }

        var batchWakeDelivered = false;
        var batchWakeDeferred = false;
        var batchWakeUncertain = false;
        var batchWakeFailed = false;
        var batchWakeSkipped = false;
        var batchWakeAlreadyTriggered = false;
        var settlementSaveFailed = false;
        var persistedDispatchMarker = false;
        if (reportBatch is not null && dispatch)
        {
            BatchSettlementResult? exceptionSettlement = null;
            if (!isImplicitFallback && status == "blocked")
            {
                exceptionSettlement = await ApplyBatchExceptionAsync(
                    reportBatch,
                    CollabBatchExceptionKind.Error,
                    recordSummary,
                    responderItemId,
                    matchingTasks.FirstOrDefault().TaskId,
                    ct,
                    durableReportEventId: durableEventId,
                    runOrdinarySettle: false).ConfigureAwait(false);
            }
            var settlement = exceptionSettlement
                ?? await TrySettleBatchAsync(reportBatch, durableEventId, ct).ConfigureAwait(false);
            batchWakeDelivered = settlement.Delivered;
            batchWakeDeferred = settlement.Deferred;
            batchWakeUncertain = settlement.Triggered && settlement.WakeAttemptedByThisCall && settlement.Uncertain;
            settlementSaveFailed = settlement.SaveFailed;
            batchWakeAlreadyTriggered = settlement.Triggered && !settlement.WakeAttemptedByThisCall;
            batchWakeSkipped = settlement.Triggered
                && settlement.WakeAttemptedByThisCall
                && settlement.WakeDeliveryId is null;
            batchWakeFailed = settlement.Triggered
                && settlement.WakeAttemptedByThisCall
                && settlement.WakeDeliveryId is not null
                && !settlement.Delivered
                && !settlement.Deferred
                && !settlement.Uncertain;
            persistedDispatchMarker = durableEventId is not null
                && settlement.WakeAttemptedByThisCall
                && settlement.WakeDeliveryId is not null;
        }

        var dispatchMarkerSaved = true;
        if (durableEventId is not null && dispatch && !suppressIndividualWake)
        {
            // Written before the bridge is called: after a crash this becomes "ambiguous", never a silent re-send.
            // If it cannot be saved, roll back the in-memory state and do not dispatch: an untracked wake could never
            // be recovered as ambiguous, and a stale in-memory "dispatching" marker must not misclassify skipped reports.
            string? priorState;
            lock (_ledger.Gate) { priorState = _ledger.FindEvent(durableEventId)?.State; }
            dispatchMarkerSaved = SetDurableEventState(durableEventId, "dispatching");
            if (!dispatchMarkerSaved && priorState is not null)
            {
                lock (_ledger.Gate) { _ledger.TrySetEventState(durableEventId, priorState); }
            }
            persistedDispatchMarker = dispatchMarkerSaved;
        }

        var deliveryOutcome = ReplyDeliveryOutcome.Skipped;
        string? deliveryError = null;
        if (recipientId is not null && dispatch)
        {
            if (suppressIndividualWake)
            {
                if (batchWakeDelivered)
                {
                    deliveryOutcome = ReplyDeliveryOutcome.Delivered;
                }
                else if (batchWakeDeferred)
                {
                    deliveryOutcome = ReplyDeliveryOutcome.QueuedForIdle;
                }
                else if (batchWakeUncertain)
                {
                    deliveryOutcome = ReplyDeliveryOutcome.Ambiguous;
                    deliveryError = "batch_settlement_wake_uncertain";
                }
                else if (batchWakeFailed)
                {
                    deliveryOutcome = ReplyDeliveryOutcome.Failed;
                    deliveryError = "batch_settlement_wake_not_delivered";
                }
                else if (batchWakeAlreadyTriggered || batchWakeSkipped)
                {
                    deliveryOutcome = ReplyDeliveryOutcome.Skipped;
                }
                else
                {
                    deliveryOutcome = ReplyDeliveryOutcome.BatchedPendingSeal;
                }
            }
            else if (recipientId.StartsWith("remote:", StringComparison.Ordinal))
            {
                if (!dispatchMarkerSaved)
                {
                    deliveryError = "dispatch_marker_not_saved";
                }
                else
                {
                    deliveryOutcome = ReplyDeliveryOutcome.AwaitingMirror;
                }
            }
            else if (callerActivelyAwaiting)
            {
                deliveryOutcome = ReplyDeliveryOutcome.DeliveredViaAwait;
            }
            else if (!dispatchMarkerSaved)
            {
                deliveryError = "dispatch_marker_not_saved";
            }
            else if (_policy.WakeCallerOnReply)
            {
                var workspaceNotice = BuildWakeupWorkspaceNotice(matchingTasks);
                var wakeup = CollabEnvelope.Reply(
                    threadId, threadTitle, responderLabel, round, maxHops, status, TruncateBody(message, _policy.MaxReplyChars),
                    autoReportedFromSessionId: isImplicitFallback ? responderItemId : null,
                    workspaceNotice: workspaceNotice);
                var shouldExpectFollowUp = status == "continue" && round < maxHops;
                var wakeupDeliveryId = _ledger.NextId("wkp");
                var queuedWakeup = new QueuedWakeup(
                    wakeupDeliveryId,
                    threadId,
                    replySeq,
                    matchingTasks,
                    sessionEpoch: 0);
                var delivered = await DeliverEnvelopeCoreAsync(
                    recipientId,
                    wakeup,
                    threadId,
                    taskId: null,
                    expectReply: shouldExpectFollowUp,
                    callerItemId: responderItemId,
                    wakeup: queuedWakeup,
                    reopenCompletedTask: shouldExpectFollowUp,
                    ct: ct).ConfigureAwait(false);
                if (delivered)
                {
                    deliveryOutcome = ReplyDeliveryOutcome.Delivered;
                    lock (_ledger.Gate)
                    {
                        if (!pureConversation)
                        {
                            MarkNeedsInputAnsweredLocked(threadId, recipientId, responderItemId, expectsResponse);
                        }
                    }
                    _ledger.SignalWaiters();
                    RaiseChangedForItems(CollabChangeKind.Topology, responderItemId, recipientId);
                }
                else
                {
                    deliveryOutcome = ReplyDeliveryOutcome.Failed;
                    deliveryError = "wakeup_not_accepted";
                }
            }
        }

        if (durableEventId is not null && dispatch && !deferDurableDeliveryState)
        {
            var finalState = deliveryOutcome switch
            {
                ReplyDeliveryOutcome.Delivered or ReplyDeliveryOutcome.DeliveredViaAwait => "delivered",
                ReplyDeliveryOutcome.Failed => "failed",
                ReplyDeliveryOutcome.Ambiguous => "ambiguous",
                ReplyDeliveryOutcome.BatchedPendingSeal or ReplyDeliveryOutcome.QueuedForIdle => "recorded",
                _ => "skipped",
            };
            var finalDelivery = deliveryOutcome switch
            {
                ReplyDeliveryOutcome.Delivered => "delivered",
                ReplyDeliveryOutcome.DeliveredViaAwait => "delivered_via_await",
                ReplyDeliveryOutcome.Failed => "failed",
                ReplyDeliveryOutcome.Ambiguous => "ambiguous",
                ReplyDeliveryOutcome.BatchedPendingSeal => "batched_pending_seal",
                ReplyDeliveryOutcome.QueuedForIdle => "queued_for_idle",
                _ => "skipped",
            };
            var outcomePersisted = SetDurableEventState(
                durableEventId,
                finalState,
                finalDelivery,
                deliveryError: deliveryOutcome == ReplyDeliveryOutcome.Ambiguous ? deliveryError : null);
            if (!outcomePersisted && persistedDispatchMarker)
            {
                deliveryOutcome = ReplyDeliveryOutcome.Ambiguous;
                deliveryError = "delivery_outcome_not_saved";
                SetDurableEventState(durableEventId, "ambiguous", "ambiguous", deliveryError: deliveryError);
            }
        }

        return new ReplyRecord(
            true,
            null,
            round,
            recipientId,
            deliveryOutcome,
            deliveryError,
            appendedMessageId,
            settledDeliveryId,
            recordOutcome,
            recordSummary,
            recordArtifacts,
            recordModifiedFiles,
            exitReason,
            reportBatch is not null,
            settlementSaveFailed,
            batchWakeAlreadyTriggered);
    }

    public void NotifyTurnCompleted(string itemId, string? finalAssistantText) =>
        NotifyTurnCompletedCore(itemId, finalAssistantText, turn: null, structuredResult: null, exitReason: null);

    public void NotifyTurnCompleted(string itemId, string? finalAssistantText, CollabTurnRef? turn) =>
        NotifyTurnCompletedCore(itemId, finalAssistantText, turn, structuredResult: null, exitReason: null);

    public void NotifyTurnCompleted(string itemId, string? finalAssistantText, CollabTurnRef? turn, AcpStructuredResultMessage? structuredResult) =>
        NotifyTurnCompletedCore(itemId, finalAssistantText, turn, structuredResult, exitReason: null);

    public void NotifyTurnCompleted(string itemId, string? finalAssistantText, CollabTurnRef? turn, AcpStructuredResultMessage? structuredResult, string? exitReason) =>
        NotifyTurnCompletedCore(itemId, finalAssistantText, turn, structuredResult, exitReason);

    private void NotifyTurnCompletedCore(string itemId, string? finalAssistantText, CollabTurnRef? turn, AcpStructuredResultMessage? structuredResult, string? exitReason)
    {
        var hasTurnIdentity = turn is not null;
        // When a bridge explicitly reports a manual/unrelated turn (non-null CollabTurnRef with no identity),
        // never consume any pending collaboration expectation.
        if (hasTurnIdentity && !turn!.HasIdentity)
        {
            return;
        }

        PendingExpectation? pending = null;
        PendingExpectation? claimedPending = null;
        var deferred = false;
        lock (_ledger.Gate)
        {
            var candidate = hasTurnIdentity
                ? _ledger.FindPendingForDelivery(itemId, turn!.ThreadId, turn.TaskId, turn.DeliveryId)
                : (_ledger.Pending.TryGetValue(itemId, out var list)
                    ? list.FirstOrDefault(p => !p.SettledExplicitly && !p.Deferred)
                    : null);
            if (candidate is not null && _ledger.IsDeliveryClaimedByOther(candidate.DeliveryId))
            {
                // A durable report is already reserving this turn. Do not consume the pending or finish its task;
                // record the automatic text as an unbound tentative message and leave settlement to the owner.
                claimedPending = candidate;
            }
            else if (candidate is { TaskId: { Length: > 0 } candidateTaskId } && _ledger.HasUnfinishedChildTask(candidateTaskId))
            {
                candidate.Deferred = true;
                deferred = true;
            }
            else
            {
                pending = _ledger.TakePendingForTurn(
                    itemId,
                    turn?.ThreadId,
                    turn?.TaskId,
                    hasTurnIdentity: hasTurnIdentity,
                    deliveryId: turn?.DeliveryId);
            }
        }
        if (deferred) return;

        var summary = structuredResult?.Summary is { } structuredSummary && !string.IsNullOrWhiteSpace(structuredSummary)
            ? TruncateBody(structuredSummary.Trim(), _policy.MaxReplyChars)
            : string.IsNullOrWhiteSpace(finalAssistantText)
                ? "(Target session finished its turn with no final text output.)"
                : TruncateBody(finalAssistantText.Trim(), _policy.MaxReplyChars);

        if (claimedPending is not null)
        {
            if (claimedPending.ThreadId is { Length: > 0 } claimedThreadId)
            {
                RunBackgroundReplyAndWake(() => RecordReplyAndWakeAsync(
                    itemId,
                    claimedThreadId,
                    summary,
                    status: _policy.ImplicitReplyStatus,
                    isImplicitFallback: true,
                    linkedCallerItemId: claimedPending.CallerItemId,
                    linkedTaskId: claimedPending.TaskId,
                    taskProjectionBlocked: true,
                    supersededDeliveryId: claimedPending.DeliveryId,
                    dispatch: false,
                    ct: CancellationToken.None));
            }
            return;
        }

        var currentBridge = _sessions.Find(itemId);
        _deliveryTracker.UntrackDelivery(currentBridge, pending?.DeliveryId);
        if (!string.IsNullOrWhiteSpace(turn?.DeliveryId)
            && !string.Equals(turn.DeliveryId, pending?.DeliveryId, StringComparison.Ordinal))
        {
            _deliveryTracker.UntrackDelivery(currentBridge, turn.DeliveryId);
        }

        if (pending is null)
        {
            // Open remote progress keeps its pending expectation deferred until the final report; a turn completion
            // with no matching open pending is already closed/consumed and must not settle another active delivery.
            return;
        }

        var outcome = CollabResults.NormalizeReportOutcome(structuredResult?.Outcome);
        var status = outcome is not null ? CollabResults.StatusFromOutcome(outcome) : _policy.ImplicitReplyStatus;
        if (pending.ThreadId is { } tid)
        {
            RunBackgroundReplyAndWake(() => RecordReplyAndWakeAsync(
                itemId,
                tid,
                summary,
                status,
                isImplicitFallback: outcome is null,
                explicitDeliveryId: pending.DeliveryId,
                linkedCallerItemId: pending.CallerItemId,
                linkedTaskId: pending.TaskId,
                structuredResult: structuredResult,
                wireExitReason: exitReason,
                fromTurnCompletion: true,
                ct: CancellationToken.None));
            return;
        }

        if (pending.TaskId is { } taskId)
        {
            lock (_ledger.Gate)
            {
                if (_ledger.Tasks.TryGetValue(taskId, out var task) && !task.IsFinished)
                {
                    if (structuredResult is not null) ApplyStructuredResult(task, structuredResult);
                    var exit = structuredResult?.ExitReason;
                    if (string.IsNullOrWhiteSpace(exit)) exit = exitReason;
                    if (string.IsNullOrWhiteSpace(exit)) exit = outcome == CollabResults.Agreed ? CollabExitReasons.Agreed : null;
                    _ledger.SetTaskStatus(task, CollabTaskStatus.Completed, "Completed", summary, exit);
                    _ledger.Touch(task);
                }
            }
            FlushReadyDeferredTurns();
            _ledger.SignalWaiters();
            RaiseChangedForItems(CollabChangeKind.Topology, pending.CallerItemId, itemId);
            SettleBatchesForTasks([taskId]);
        }
    }

    private void RunBackgroundReplyAndWake(Func<Task> action)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await action().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[CollabCoordinator] Background turn-completion reply failed: {ex}");
                _ledger.SignalWaiters();
            }
        });
    }

    private Task<bool> DeliverEnvelopeAsync(
        string targetItemId,
        string envelope,
        string? threadId,
        string? taskId,
        bool expectReply,
        string callerItemId,
        CancellationToken ct) =>
        DeliverEnvelopeCoreAsync(
            targetItemId,
            envelope,
            threadId,
            taskId,
            expectReply,
            callerItemId,
            wakeup: null,
            reopenCompletedTask: false,
            ct: ct);

    private async Task<bool> DeliverEnvelopeCoreAsync(
        string targetItemId,
        string envelope,
        string? threadId,
        string? taskId,
        bool expectReply,
        string callerItemId,
        QueuedWakeup? wakeup,
        bool reopenCompletedTask,
        CancellationToken ct,
        string? reservedDeliveryId = null,
        bool requireIdle = false,
        ICollabSessionBridge? requiredExistingBridge = null,
        Action? onDeliveryAttempt = null,
        Action? onUncertainDelivery = null)
    {
        if (_index.FindItem(targetItemId) is not { } targetItem || _index.FindProjectOf(targetItemId) is not { } targetProject) return false;
        ICollabSessionBridge? bridge;
        if (requiredExistingBridge is not null)
        {
            // Never resurrect a closed tab for deferred recovery: use only the exact instance that is still registered.
            bridge = ReferenceEquals(_sessions.Find(requiredExistingBridge.ItemId), requiredExistingBridge)
                ? requiredExistingBridge
                : null;
        }
        else
        {
            bridge = await _sessions.EnsureAsync(targetProject, targetItem, ct).ConfigureAwait(false);
        }
        if (bridge is null) return false;

        var deliveryId = wakeup?.DeliveryId ?? reservedDeliveryId ?? _ledger.NextId("dlv");
        var lifetime = _deliveryTracker.GetOrCreateLifetime(bridge);
        if (!_deliveryTracker.TryBeginDelivery(lifetime, targetItemId, deliveryId, ct, out var capturedGen, out var inFlight)
            || inFlight is null)
        {
            return false;
        }

        var callerTerminal = !string.IsNullOrWhiteSpace(callerItemId) && callerItemId != "user"
            ? _terminalSessions?.Find(callerItemId)
            : null;
        var callerTerminalLinkId = callerTerminal?.CurrentLinkId;

        PendingExpectation? expectation = null;
        var shouldProceed = true;
        var abortedBeforeDelivery = false;
        lock (_ledger.Gate)
        {
            if (!string.IsNullOrWhiteSpace(taskId)
                && _ledger.Tasks.TryGetValue(taskId, out var existingTask)
                && existingTask.IsFinished)
            {
                shouldProceed = false;
                abortedBeforeDelivery = true;
            }
            else if (wakeup is not null)
            {
                if (_ledger.IsWakeupReadConsumed(targetItemId, wakeup))
                {
                    shouldProceed = false;
                }
                else
                {
                    _ledger.AddActiveWakeup(targetItemId, wakeup);
                }
            }

            if (shouldProceed && expectReply)
            {
                // A caller's follow-up/answer on a thread with exactly one running task it owns belongs to that task.
                // Without this, the new delivery would be taskless and its final could not settle the open task.
                var expectationTaskId = taskId;
                if (string.IsNullOrWhiteSpace(expectationTaskId) && !string.IsNullOrWhiteSpace(threadId))
                {
                    var owned = _ledger.Tasks.Values
                        .Where(t => !t.IsFinished
                            && t.ThreadId == threadId
                            && t.TargetItemId == targetItemId
                            && string.Equals(t.CallerItemId, callerItemId, StringComparison.Ordinal))
                        .ToList();
                    if (owned.Count == 1) expectationTaskId = owned[0].TaskId;
                }
                var dispatchedAcceptedSeq = _ledger.GetLatestAcceptedDeliverySeq(targetItemId, threadId);
                expectation = new PendingExpectation(
                    callerItemId,
                    expectationTaskId,
                    threadId,
                    DateTimeOffset.UtcNow,
                    deliveryId: deliveryId,
                    wakeupSeq: wakeup?.ReplySeq,
                    reopenCompletedTask: reopenCompletedTask,
                    callerTerminalLinkId: callerTerminalLinkId,
                    transferCallerTerminalOwnership: !string.IsNullOrWhiteSpace(expectationTaskId) && !string.IsNullOrWhiteSpace(callerTerminalLinkId),
                    expectedInitialTaskOwnershipEpoch: !string.IsNullOrWhiteSpace(expectationTaskId) ? _ledger.GetTaskOwnershipEpoch(expectationTaskId) : null,
                    callerTerminalSession: callerTerminal,
                    dispatchedAcceptedSeq: dispatchedAcceptedSeq);
                _ledger.EnqueuePending(targetItemId, expectation);
            }
        }

        if (!shouldProceed)
        {
            _deliveryTracker.EndInFlight(targetItemId, deliveryId, inFlight);
            _deliveryTracker.UntrackDeliveryForOwner(lifetime, deliveryId);
            return !abortedBeforeDelivery; // Already read via await_events/read_session -> true; task cancelled before delivery -> false.
        }

        bool ShouldCommit()
        {
            if (inFlight.IsCancelled || !lifetime.IsActive(capturedGen)) return false;
            if (wakeup is not null && wakeup.Revoked) return false;
            if (requiredExistingBridge is not null
                && !ReferenceEquals(_sessions.Find(targetItemId), requiredExistingBridge))
            {
                return false;
            }
            return true;
        }

        var request = new CollabDeliveryRequest(
            PromptText: envelope,
            ThreadId: threadId,
            TaskId: taskId,
            DeliveryId: deliveryId,
            ExpectReply: expectReply,
            ShouldCommit: ShouldCommit,
            RequireIdle: requireIdle,
            CompleteLandedPaste: wakeup is not null && !expectReply,
            IsInternalWakeup: wakeup is not null);

        var delivered = false;
        var cancelledByDeliverySignal = false;
        try
        {
            onDeliveryAttempt?.Invoke();
            delivered = await bridge.DeliverCollabPromptAsync(request, inFlight.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (inFlight.IsCancelled && !ct.IsCancellationRequested)
        {
            cancelledByDeliverySignal = true;
            delivered = false;
        }
        catch
        {
            lock (_ledger.Gate)
            {
                if (expectation is not null) _ledger.RemovePending(targetItemId, expectation);
                if (wakeup is not null) _ledger.RemoveActiveWakeup(targetItemId, wakeup);
            }
            _deliveryTracker.UntrackDeliveryForOwner(lifetime, deliveryId);
            throw;
        }
        finally
        {
            _deliveryTracker.EndInFlight(targetItemId, deliveryId, inFlight);
        }

        if (cancelledByDeliverySignal)
        {
            lock (_ledger.Gate)
            {
                if (expectation is not null) _ledger.RemovePending(targetItemId, expectation);
                if (wakeup is not null) _ledger.RemoveActiveWakeup(targetItemId, wakeup);
            }
            _deliveryTracker.UntrackDeliveryForOwner(lifetime, deliveryId);
            // Close-time cancellation arrived after the prompt reached the bridge. The caller cannot know whether it
            // was accepted, so it must record an uncertain outcome instead of a definite rejection.
            onUncertainDelivery?.Invoke();
            return false;
        }

        var callerTerminalAfter = !string.IsNullOrWhiteSpace(callerItemId) && callerItemId != "user"
            ? _terminalSessions?.Find(callerItemId)
            : null;

        if (delivered)
        {
            var stillValid = true;
            lock (_ledger.Gate)
            {
                if (expectation is not null)
                {
                    if (_ledger.HasPendingReference(targetItemId, expectation) && !expectation.Accepted)
                    {
                        stillValid = AcceptPendingDeliveryLocked(
                            targetItemId,
                            expectation,
                            bridge,
                            callerTerminalAfter,
                            markDispatched: false);
                    }
                    else if (!_ledger.HasPendingReference(targetItemId, expectation))
                    {
                        // Pending was already explicitly settled or removed while DeliverCollabPromptAsync ran (e.g., #40).
                        stillValid = true;
                    }
                }
                if (wakeup is not null && stillValid)
                {
                    _ledger.MarkWakeupManagedLifetime(targetItemId, deliveryId);
                }
            }

            if (!stillValid)
            {
                bridge.CancelQueuedCollabPrompts(new CollabTurnRef(threadId, taskId, deliveryId));
                _deliveryTracker.UntrackDeliveryForOwner(lifetime, deliveryId);
                return false;
            }

            // One-way deliveries without pending expectations or active wakeups don't need lifetime retention once dispatched.
            if (!expectReply && wakeup is null)
            {
                _deliveryTracker.UntrackDeliveryForOwner(lifetime, deliveryId);
            }
            return true;
        }

        // Delivery rejected by bridge -> roll back expectation & wakeup and release lifetime tracking.
        lock (_ledger.Gate)
        {
            if (expectation is not null)
            {
                _ledger.RemovePending(targetItemId, expectation);
            }
            if (wakeup is not null)
            {
                _ledger.RemoveActiveWakeup(targetItemId, wakeup);
            }
        }
        _deliveryTracker.UntrackDeliveryForOwner(lifetime, deliveryId);
        return false;
    }


    private string? ValidateBatchForDelegationLocked(string callerItemId, string? batchId)
    {
        if (string.IsNullOrWhiteSpace(batchId)) return null;
        if (_ledger.FindBatch(batchId) is not { } batch
            || !string.Equals(batch.CallerItemId, callerItemId, StringComparison.Ordinal))
        {
            return $"Unknown batch '{batchId}'.";
        }
        if (batch.State != CollabBatchState.Open)
        {
            return $"Batch '{batchId}' is {batch.State.ToKey()}; delegate before batch_seal.";
        }
        return null;
    }

    /* ==================== Nested Delegation Ownership ==================== */

    private CollabTurnRef? ReadCallerActiveTurn(string callerItemId)
    {
        var bridge = _sessions.Find(callerItemId);
        if (bridge is { TracksActiveTurn: true })
        {
            if (!bridge.HasActiveTurn) return null;
            return bridge.ActiveCollabTurn ?? new CollabTurnRef(ExternalTurnKey: $"manual:{callerItemId}");
        }
        if (bridge is { CanInferPendingOwnership: false })
        {
            return null;
        }
        lock (_ledger.Gate)
        {
            if (_ledger.Pending.TryGetValue(callerItemId, out var list))
            {
                var head = list.FirstOrDefault(p => !p.SettledExplicitly && !p.Deferred);
                if (head is not null)
                {
                    return new CollabTurnRef(head.ThreadId, head.TaskId, head.DeliveryId);
                }
            }
        }
        return null;
    }

    private void RecordDelegatedChildOwnershipLocked(
        string callerItemId,
        string childTaskId,
        CollabTurnRef? callerActiveTurn,
        string? callerTerminalLinkId)
    {
        if (!string.IsNullOrWhiteSpace(callerTerminalLinkId))
        {
            _ledger.SetCallerTerminalLink(childTaskId, callerTerminalLinkId);
        }
        if (callerActiveTurn is null) return;

        if (!string.IsNullOrWhiteSpace(callerActiveTurn.ExternalTurnKey))
        {
            _ledger.SetExternalTurnOwner(childTaskId, callerActiveTurn.ExternalTurnKey);
        }

        // The parent task may exist only on the origin computer; the child still belongs to this host turn.
        _ledger.SetDeferredTurnOwner(childTaskId, callerItemId, callerActiveTurn);

        if (!string.IsNullOrWhiteSpace(callerActiveTurn.TaskId)
            && _ledger.Tasks.TryGetValue(callerActiveTurn.TaskId, out var explicitParent)
            && !explicitParent.IsFinished)
        {
            _ledger.SetParentTask(childTaskId, explicitParent.TaskId);
            return;
        }

        if (!string.IsNullOrWhiteSpace(callerActiveTurn.ThreadId))
        {
            var matchingParent = _ledger.Tasks.Values.FirstOrDefault(t =>
                !t.IsFinished
                && string.Equals(t.TargetItemId, callerItemId, StringComparison.Ordinal)
                && string.Equals(t.ThreadId, callerActiveTurn.ThreadId, StringComparison.Ordinal));
            if (matchingParent is not null)
            {
                _ledger.SetParentTask(childTaskId, matchingParent.TaskId);
            }
        }
    }

    /* ==================== Remote Hosts ==================== */

    /// <summary>The caller needs the mirror to follow its delivery through the host's structured turn attribution.</summary>
    private const string RemoteGuaranteeReplyCorrelation = "reply_correlation";
    /// <summary>The caller needs a typed stop kind so a manual stop, ordinary end and lost agent stay distinct.</summary>
    private const string RemoteGuaranteeStopReasons = "stop_reasons";

    /// <summary>
    /// Checks what a remote delegate needs against what the host advertised in hello. Null when every guarantee is
    /// available (or none was asked for); otherwise a message naming the missing guarantees and the capability.
    /// </summary>
    private static string? ValidateGuaranteeNames(IReadOnlyList<string>? guarantees)
    {
        if (guarantees is not { Count: > 0 }) return null;
        foreach (var raw in guarantees)
        {
            var key = raw.Trim().ToLowerInvariant();
            if (key.Length == 0) continue;
            if (key is not (RemoteGuaranteeReplyCorrelation or RemoteGuaranteeStopReasons))
            {
                return $"Unknown remote guarantee '{raw}'. Supported guarantees: {RemoteGuaranteeReplyCorrelation}, {RemoteGuaranteeStopReasons}.";
            }
        }
        return null;
    }

    private static string? CheckRemoteGuarantees(ICollabRemoteHost host, string hostName, IReadOnlyList<string>? guarantees)
    {
        if (guarantees is not { Count: > 0 }) return null;
        List<string> missing = [];
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (var raw in guarantees)
        {
            var key = raw.Trim().ToLowerInvariant();
            if (key.Length > 0 && !seen.Add(key)) continue;
            switch (key)
            {
                case RemoteGuaranteeReplyCorrelation:
                    if (!host.SupportsCollabRemote) missing.Add(key);
                    break;
                case RemoteGuaranteeStopReasons:
                    if (!host.SupportsCollabStopReasons) missing.Add(key);
                    break;
                case "":
                    break;
                default:
                    return $"Unknown remote guarantee '{raw}'. Supported guarantees: {RemoteGuaranteeReplyCorrelation}, {RemoteGuaranteeStopReasons}.";
            }
        }
        if (missing.Count == 0) return null;
        var capability = missing.Contains(RemoteGuaranteeStopReasons, StringComparer.Ordinal)
            ? RemoteMethods.CapabilityCollabStopReasons
            : RemoteMethods.CapabilityCollabRemote;
        return $"{hostName} cannot promise {string.Join(", ", missing)}: Octopus there does not advertise {capability}. Update Octopus on that computer, or omit remote_guarantees.";
    }

    /// <summary>
    /// Starts <paramref name="definition"/> in a project of a paired host and follows it like a spawned child: same task,
    /// thread and wake-up, its permission cards raised here, its answer taken from the host's timeline.
    /// </summary>
    private async Task<JsonObject> DelegateToRemoteAsync(
        string callerItemId,
        Project project,
        AgentDefinition definition,
        CollabDelegateRequest request,
        CollabTurnRef? callerActiveTurn,
        string? callerTerminalLinkId,
        CancellationToken ct,
        DeviceDelegation? device = null)
    {
        var goal = request.Goal;
        // A device delegation has its own switch (checked by the caller); a remote project needs remote hosts on.
        var remotes = device is null ? RemoteHosts : _remoteHostsFactory?.Invoke();
        if (remotes is null)
        {
            return ToolError("Delegating to other computers is turned off in Octopus settings (Agents → collaboration).");
        }
        var hostId = device?.HostId ?? project.RemoteHost!;
        var hostName = remotes.HostName(hostId);
        var remoteProjectId = device?.Workspace.Device!.RemoteProjectId ?? project.RemoteId!;
        var workingDirectory = device?.Workspace.Path ?? project.Path;
        var isolationKey = device is null ? "shared" : "worktree";
        // The host has no plan mode or collab worktrees over the wire yet; refuse rather than silently widen access.
        var requestedIsolation = device is null ? ParseIsolation(request.Isolation) : CollabIsolationMode.Worktree;
        if (device is null && requestedIsolation is { } wanted && !_policy.AllowsRemoteIsolation(wanted))
        {
            return ToolError($"Isolation '{IsolationToKey(wanted)}' cannot be enforced on {hostName}; omit isolation there, or delegate locally to use it.");
        }
        var callerItem = _index.FindItem(callerItemId);
        if (callerItem is null)
        {
            return ToolError("Caller session could not be resolved.");
        }

        ICollabRemoteHost host;
        try
        {
            host = await remotes.ConnectAsync(hostId, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return ToolError($"{hostName} cannot be reached right now ({e.Message}).");
        }
        EnsureRemoteHostsSubscribed();
        if (!host.SupportsAcpGui)
        {
            return ToolError($"{hostName} runs an Octopus version without GUI conversations, so a delegate there cannot be followed. Update Octopus on that computer.");
        }
        if (ValidateGuaranteeNames(request.RemoteGuarantees) is { } nameError)
        {
            return ToolError(nameError);
        }
        if (ParseSurface(request.Surface) == AgentSurface.Terminal && request.RemoteGuarantees is { Count: > 0 } terminalGuarantees)
        {
            var names = terminalGuarantees.Select(g => g.Trim().ToLowerInvariant()).Distinct(StringComparer.Ordinal);
            return ToolError($"A terminal delegate on {hostName} cannot provide {string.Join(", ", names)} over the remote protocol; request a GUI delegate or omit remote_guarantees.");
        }
        if (CheckRemoteGuarantees(host, hostName, request.RemoteGuarantees) is { } guaranteeError)
        {
            return ToolError(guaranteeError);
        }

        var taskId = _ledger.NextId("task");
        var threadId = _ledger.NextId("t");
        var initialDeliveryId = _ledger.NextId("dlv");
        var title = request.Title?.Trim();
        if (string.IsNullOrWhiteSpace(title)) title = $"{definition.Name} · {TruncateTitle(goal, 28)}";
        var callerLabel = FormatCallerLabel(callerItem);
        if (device is not null)
        {
            goal += $"\n\n(You run on {hostName}, in the git worktree {workingDirectory} on branch {device.Workspace.Branch}, "
                + $"made from {ShortSha(device.BaseCommit)} of the caller's checkout. Commit your work on that branch; nothing is merged automatically.)";
        }
        var prompt = CollabEnvelope.Delegation(taskId, threadId, callerLabel, goal, request.ContextFiles, fromDevice: LocalDeviceName, deliveryId: initialDeliveryId);

        var remoteIsolation = device is null ? CollabIsolationMode.Shared : CollabIsolationMode.Worktree;
        var remotePermission = ResolveRemoteDelegationPermission(request, remoteIsolation);
        var autoFetch = device is not null && (request.AutoFetch ?? _settings.Current.Agents.Collab.AutoFetchDeviceWorkspaces);
        var remoteModel = NormalizeDelegationSelector(request.Model);
        var remoteEffort = NormalizeDelegationSelector(request.Effort);
        if (remoteModel is null && device?.TunnelProvider is { Models.Count: > 0 } tunnelProvider)
        {
            var localDefaultModel = NormalizeDelegationSelector(_settings.Current.Agents.ProfileOf(definition.Id).Model)
                ?? NormalizeDelegationSelector(_settings.Current.Agents.DefaultModel);
            if (localDefaultModel is not null
                && tunnelProvider.Models.Any(m => string.Equals(m.Id, localDefaultModel, StringComparison.OrdinalIgnoreCase)))
            {
                remoteModel = localDefaultModel;
            }
        }

        ItemMessage created;
        try
        {
            created = await host.CreateItemAsync(new CreateItemMessage
            {
                ProjectId = remoteProjectId,
                WorkspaceId = device?.Workspace.Device!.RemoteWorkspaceId,
                TunnelProvider = device?.TunnelProvider,
                Kind = ItemKinds.Agent,
                AgentId = definition.Id,
                Model = remoteModel,
                Effort = remoteEffort,
                Permission = remotePermission,
                Prompt = prompt,
                CollabDeliveryId = initialDeliveryId,
                Surface = ItemSurfaces.Gui,
                Title = title,
                OriginDevice = LocalDeviceName,
                OriginDeviceId = remotes.LocalDeviceId,
                OriginSession = callerLabel,
                OriginSessionId = callerItemId,
            }, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return ToolError($"{hostName} could not start {definition.Name}: {e.Message}");
        }

        // Mirror the item here now (the sidebar sync would add it too, without its parent), nested under the caller.
        await InvokeOnUiAsync(() =>
        {
            if (_index.FindItem(created.Id) is { } mirrored)
            {
                _projects.UpdateItemCollaboration(
                    mirrored.Id,
                    callerItemId,
                    isolationKey,
                    device?.Workspace.Id,
                    device?.Workspace.Path,
                    SurfaceOf(created.Surface));
                // Keep in-memory fields aligned even when test fakes omit UpdateItemCollaboration.
                mirrored.ParentItemId = callerItemId;
                mirrored.CollabIsolation = isolationKey;
                if (device is not null)
                {
                    mirrored.WorkspaceId = device.Workspace.Id;
                    mirrored.WorkingDirectory = device.Workspace.Path;
                }
                if (mirrored.Surface is null) mirrored.Surface = SurfaceOf(created.Surface);
            }
            else
            {
                _projects.AddItem(project, new ProjectItem
                {
                    Id = created.Id,
                    Kind = ProjectItemKind.Agent,
                    AgentId = definition.Id,
                    Title = title,
                    Surface = SurfaceOf(created.Surface),
                    ParentItemId = callerItemId,
                    CollabIsolation = isolationKey,
                    WorkspaceId = device?.Workspace.Id,
                    WorkingDirectory = device?.Workspace.Path,
                    Launch = new AgentLaunchOptions
                    {
                        BackendRef = device?.BackendRef,
                        Model = created.Model,
                        Effort = created.Effort,
                        Permission = remotePermission,
                        CollabThreadId = threadId,
                        CollabTaskId = taskId,
                        CollabDeliveryId = initialDeliveryId,
                    },
                }, activate: false);
            }
        }).ConfigureAwait(false);

        var maxHops = _policy.DefaultMaxHops;
        lock (_ledger.Gate)
        {
            var thread = new CollabThreadRecord
            {
                ThreadId = threadId,
                Title = title,
                InitiatorItemId = callerItemId,
                ParticipantItemIds = [callerItemId, created.Id],
                Hops = 1,
                MaxHops = maxHops,
                Messages =
                [
                    new CollabMessageRecord
                    {
                        MessageId = _ledger.NextId("msg"),
                        ThreadId = threadId,
                        FromItemId = callerItemId,
                        FromLabel = callerLabel,
                        FromAgentId = callerItem.AgentId,
                        ToItemId = created.Id,
                        ToLabel = $"{title} @ {hostName}",
                        Round = 1,
                        Text = goal,
                    },
                ],
            };
            var record = new CollabTaskRecord
            {
                TaskId = taskId,
                CallerItemId = callerItemId,
                TargetItemId = created.Id,
                TargetAgentId = definition.Id,
                Title = title,
                Goal = goal,
                Isolation = remoteIsolation,
                // The worktree is on that computer: its branch is recorded, its path is not one to audit here.
                WorktreeBranch = device?.Workspace.Branch,
                WorkspaceId = device?.Workspace.Id,
                BaseCommit = device?.BaseCommit,
                AutoFetch = autoFetch,
                ThreadId = threadId,
                DeliveryId = initialDeliveryId,
                RemoteHostId = hostId,
                Status = CollabTaskStatus.Running,
                LatestActivity = $"Starting {definition.Name} on {hostName}",
            };
            _ledger.Add(thread);
            _ledger.Add(record);
            RecordDelegatedChildOwnershipLocked(callerItemId, taskId, callerActiveTurn, callerTerminalLinkId);
            // Set before following the session, so an answer already in its first snapshot is taken as this task's.
            var initialPending = new PendingExpectation(
                callerItemId,
                taskId,
                threadId,
                DateTimeOffset.UtcNow,
                deliveryId: initialDeliveryId)
            {
                Accepted = true,
                AcceptedSeq = _ledger.RecordAcceptedDelivery(created.Id, threadId),
                AcceptedThreadRevision = _ledger.GetThreadTurnRevision(threadId),
            };
            _ledger.EnqueuePending(created.Id, initialPending);
            _ledger.SetTaskOwnerDelivery(taskId, initialDeliveryId);
        }

        var followed = await _remoteProvider.FollowAsync(
            host,
            hostName,
            device is null ? project : new Project { Id = project.Id, Name = project.Name, Path = workingDirectory },
            created.Id,
            definition.Id,
            title,
            callerItemId,
            fresh: true,
            ct,
            initialThreadId: threadId,
            initialTaskId: taskId,
            initialDeliveryId: initialDeliveryId).ConfigureAwait(false);
        if (!followed)
        {
            AbortTasksForTarget(
                created.Id,
                $"Started {definition.Name} on {hostName}, but could not follow its conversation; check it on that computer.",
                failed: true,
                allOpenTasks: false,
                wakeCaller: false,
                exitReason: CollabExitReasons.ConnectFailed);
        }
        remotes.RequestSync(hostId);
        RaiseChangedForItems(CollabChangeKind.Topology, callerItemId, created.Id);

        var response = new JsonObject
        {
            ["task_id"] = taskId,
            ["session_id"] = created.Id,
            ["thread_id"] = threadId,
            ["delivery_id"] = initialDeliveryId,
            ["agent_id"] = definition.Id,
            ["title"] = title,
            ["surface"] = "gui",
            ["isolation"] = isolationKey,
            ["host"] = hostName,
            ["working_directory"] = workingDirectory,
            ["status"] = followed ? "running" : "failed",
            // The host cannot enforce confinement over the wire; this is a best-effort remote delegation.
            ["isolation_enforced"] = false,
        };
        if (request.RemoteGuarantees is { Count: > 0 } confirmedGuarantees)
        {
            response["guarantees"] = new JsonArray([.. confirmedGuarantees.Select(g => (JsonNode)JsonValue.Create(g.Trim().ToLowerInvariant()))]);
        }
        if (remotePermission is not null)
        {
            response["permission"] = remotePermission;
        }
        if (device is not null)
        {
            response["device_id"] = hostId;
            response["workspace_id"] = device.Workspace.Id;
            response["worktree_branch"] = device.Workspace.Branch;
            response["base_commit"] = device.BaseCommit;
            response["auto_fetch"] = autoFetch;
            response["note"] = autoFetch
                ? $"The work runs on {hostName} in branch {device.Workspace.Branch} (workspace_id: {device.Workspace.Id}) and will auto-fetch into a local octopus/device/... branch on completion. Use workspace_status / fetch_workspace / remove_workspace via octopus-collab MCP to inspect, fetch, or clean up; nothing is merged automatically."
                : $"The work runs on {hostName} in branch {device.Workspace.Branch} (workspace_id: {device.Workspace.Id}). Use workspace_status / fetch_workspace / remove_workspace via octopus-collab MCP to inspect, fetch into a local branch, or clean up; nothing is merged automatically.";
        }
        else if (requestedIsolation is null && _settings.Current.Agents.Collab.DefaultIsolation != CollabIsolationMode.Shared)
        {
            response["note"] = $"Your default isolation does not apply on {hostName}; the delegate works directly in {project.Path} there.";
        }
        return ToolOk(response);
    }

    /// <summary>A branch workspace of the caller's project made on another computer for one delegate.</summary>
    private sealed record DeviceDelegation(string HostId, ProjectWorkspace Workspace, string BaseCommit, LlmTunnelProviderMessage? TunnelProvider, string? BackendRef);

    private static string ShortSha(string sha) => sha.Length > 10 ? sha[..10] : sha;

    /// <summary>
    /// Starts an agent of another computer for the caller (design/27 §7.4): checks the device's switch and that it is
    /// online with that agent, makes a branch workspace of the caller's project there from the HEAD of the caller's own
    /// checkout (sending the commits it lacks), then follows the agent there like any remote delegate.
    /// </summary>
    private async Task<JsonObject> DelegateToDeviceAsync(
        string callerItemId,
        string deviceId,
        string target,
        CollabDelegateRequest request,
        CollabTurnRef? callerActiveTurn,
        string? callerTerminalLinkId,
        CancellationToken ct)
    {
        if (_remoteHostsFactory?.Invoke() is not { } remotes)
        {
            return ToolError("Other computers are not available in this build of Octopus.");
        }
        var device = ListDevices().FirstOrDefault(d => string.Equals(d.DeviceId, deviceId, StringComparison.Ordinal)
                                                       || string.Equals(d.Name, deviceId, StringComparison.OrdinalIgnoreCase));
        if (device is null)
        {
            return ToolError($"'{deviceId}' is not a computer you may delegate to. Call list_peers for 'devices'; the user turns a computer on in Settings → Agents → collaboration.");
        }
        if (!device.Online)
        {
            return ToolError($"{device.Name} is offline right now.");
        }
        var isolation = ParseIsolation(request.Isolation);
        if (isolation is { } asked && asked != CollabIsolationMode.Worktree)
        {
            return ToolError($"A delegate on {device.Name} always works in its own git worktree there; omit isolation or pass 'worktree'.");
        }
        // The device's own agent ids; aliases of this computer (agy, 反重力) name the same agents.
        var wanted = ResolveAgentAlias(target) ?? target.Trim();
        var agent = device.Agents.FirstOrDefault(a => string.Equals(a.AgentId, wanted, StringComparison.OrdinalIgnoreCase))
                    ?? device.Agents.FirstOrDefault(a => string.Equals(a.Name, target.Trim(), StringComparison.OrdinalIgnoreCase));
        if (agent is null)
        {
            var offered = device.Agents.Count == 0 ? "none reported yet" : string.Join(", ", device.Agents.Select(a => a.AgentId));
            return ToolError($"{device.Name} does not offer '{target}' (it offers: {offered}).");
        }
        var project = _index.FindProjectOf(callerItemId);
        var callerItem = _index.FindItem(callerItemId);
        if (project is null || callerItem is null || !ProjectLocation.IsOnThisComputer(project))
        {
            return ToolError("Delegating to another computer starts from a project on this computer; your session is not in one.");
        }
        var callerWorkspace = ExecutionTargets.FindWorkspace(project, callerItem.WorkspaceId);
        if (callerWorkspace?.IsOnOtherDevice() == true)
        {
            return ToolError("Your session already runs on another computer; delegate from there, or from a session on this computer.");
        }
        var baseDirectory = callerWorkspace?.Path ?? callerItem.WorkingDirectory ?? project.Path;
        var branch = $"collab/{agent.AgentId.ToLowerInvariant()}-{Guid.NewGuid().ToString("N")[..4]}";

        var callerLabel = FormatCallerLabel(callerItem);
        CollabDeviceWorkspace prepared;
        try
        {
            prepared = await remotes.PrepareDeviceWorkspaceAsync(project, device.DeviceId, agent.AgentId, branch, baseDirectory, callerLabel, callerItemId, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return ToolError($"Could not prepare a branch workspace on {device.Name}: {e.Message}");
        }
        // The follow-up only needs the agent's id and name; it may be one this computer does not have.
        var definition = _catalog.Find(agent.AgentId) ?? new AgentDefinition { Id = agent.AgentId, Name = agent.Name };
        return await DelegateToRemoteAsync(
            callerItemId, project, definition, request, callerActiveTurn, callerTerminalLinkId, ct,
            new DeviceDelegation(device.DeviceId, prepared.Workspace, prepared.BaseCommit, prepared.TunnelProvider, prepared.BackendRef)).ConfigureAwait(false);
    }

    /* ==================== Cancellation, Terminal Lifecycle & Aborted Turns ==================== */

    public void NotifyTurnAborted(string itemId, string reason, bool failed, DateTimeOffset? cancelDelegationsSince = null, CollabAbortKind? kind = null) =>
        NotifyTurnAbortedCore(itemId, reason, failed, turn: null, cancelDelegationsSince, exitReason: null, structuredResult: null, kind: kind);

    public void NotifyTurnAborted(string itemId, string reason, bool failed, CollabTurnRef? turn, DateTimeOffset? cancelDelegationsSince = null, CollabAbortKind? kind = null) =>
        NotifyTurnAbortedCore(itemId, reason, failed, turn, cancelDelegationsSince, exitReason: null, structuredResult: null, kind: kind);

    public void NotifyTurnAborted(string itemId, string reason, bool failed, CollabTurnRef? turn, string? exitReason, DateTimeOffset? cancelDelegationsSince = null, AcpStructuredResultMessage? structuredResult = null, bool clearStructured = false, CollabAbortKind? kind = null) =>
        NotifyTurnAbortedCore(itemId, reason, failed, turn, cancelDelegationsSince, exitReason, structuredResult, clearStructured, kind);

    private void NotifyTurnAbortedCore(string itemId, string reason, bool failed, CollabTurnRef? turn, DateTimeOffset? cancelDelegationsSince, string? exitReason, AcpStructuredResultMessage? structuredResult, bool clearStructured = false, CollabAbortKind? kind = null)
    {
        var hasTurnIdentity = turn is not null;
        if (!hasTurnIdentity || turn!.HasIdentity)
        {
            AbortTasksForTarget(
                itemId,
                reason,
                failed,
                allOpenTasks: false,
                wakeCaller: true,
                turn: turn,
                exitReason: exitReason,
                structuredResult: structuredResult,
                clearStructured: clearStructured,
                kind: kind);
        }

        if (!_policy.CancelDelegationsWhenStopped) return;

        List<string> delegated;
        lock (_ledger.Gate)
        {
            HashSet<string> ids = [with(StringComparer.Ordinal)];
            if (turn is { TaskId: { Length: > 0 } parentTaskId })
            {
                foreach (var childId in _ledger.GetUnfinishedChildTaskIds(parentTaskId))
                {
                    ids.Add(childId);
                }
            }
            if (cancelDelegationsSince is { } since)
            {
                foreach (var t in _ledger.Tasks.Values)
                {
                    if (t.CallerItemId == itemId && !t.IsFinished && t.CreatedAt >= since)
                    {
                        // If this abort is for a specific turn, avoid cancelling unrelated tasks owned by another parent turn.
                        if (hasTurnIdentity && !string.IsNullOrWhiteSpace(turn!.TaskId)
                            && _ledger.GetParentTaskId(t.TaskId) is { Length: > 0 } ownerParent
                            && !string.Equals(ownerParent, turn.TaskId, StringComparison.Ordinal))
                        {
                            continue;
                        }
                        ids.Add(t.TaskId);
                    }
                }
            }
            delegated = [.. ids];
        }
        if (delegated.Count == 0) return;
        _ = Task.Run(async () =>
        {
            foreach (var taskId in delegated)
            {
                await CancelTaskTreeCoreAsync(taskId, "The delegating session's turn was stopped by the user.", CancellationToken.None).ConfigureAwait(false);
            }
        });
    }

    public void NotifySessionAborted(
        string itemId,
        string reason,
        bool failed,
        IReadOnlySet<string>? onlyDeliveryIds = null,
        IReadOnlySet<string>? onlyOwnerLinkIds = null,
        string? exitReason = null,
        bool clearStructured = false,
        CollabAbortKind? kind = null)
    {
        AbortTasksForTarget(
            itemId,
            reason,
            failed,
            allOpenTasks: onlyDeliveryIds is null && onlyOwnerLinkIds is null,
            wakeCaller: true,
            onlyDeliveryIds: onlyDeliveryIds,
            onlyOwnerLinkIds: onlyOwnerLinkIds,
            exitReason: exitReason,
            clearStructured: clearStructured,
            kind: kind);

        if (onlyOwnerLinkIds is { Count: > 0 } && _policy.CancelDelegationsWhenStopped)
        {
            CancelOutboundTerminalDelegations(itemId, onlyOwnerLinkIds, reason);
        }
    }

    private void NotifyTerminalSessionClosed(string itemId, TerminalSession? closedSession)
    {
        HashSet<string>? closedLinks = null;
        if (closedSession is not null)
        {
            var links = closedSession.SnapshotLinkIds();
            if (links.Count > 0)
            {
                closedLinks = new HashSet<string>(links, StringComparer.Ordinal);
            }
            else if (!string.IsNullOrWhiteSpace(closedSession.LastLinkId))
            {
                closedLinks = new HashSet<string>(StringComparer.Ordinal) { closedSession.LastLinkId };
            }
        }
        RetireSourceSnapshotsForOwner(itemId, terminalSession: closedSession, terminalLinkIds: closedLinks);

        AbortTasksForTarget(
            itemId,
            "The terminal session was closed before it answered.",
            failed: false,
            allOpenTasks: false,
            wakeCaller: true,
            onlyOwnerLinkIds: closedLinks);

        if (closedLinks is { Count: > 0 } && _policy.CancelDelegationsWhenStopped)
        {
            CancelOutboundTerminalDelegations(itemId, closedLinks, "The delegating terminal session was closed.");
        }
    }

    private void NotifyTerminalSessionRetired(
        string itemId,
        IReadOnlySet<string>? retiredDeliveryIds,
        IReadOnlySet<string>? retiredLinkIds)
    {
        RetireSourceSnapshotsForOwner(itemId, terminalLinkIds: retiredLinkIds);
        AbortTasksForTarget(
            itemId,
            "The terminal session restarted before it answered.",
            failed: true,
            allOpenTasks: false,
            wakeCaller: true,
            onlyDeliveryIds: retiredDeliveryIds,
            onlyOwnerLinkIds: retiredLinkIds);

        if (retiredLinkIds is { Count: > 0 } && _policy.CancelDelegationsWhenStopped)
        {
            CancelOutboundTerminalDelegations(itemId, retiredLinkIds, "The delegating terminal session restarted.");
        }
    }

    private void NotifyTerminalLinkStopped(string itemId, string stoppedLinkId)
    {
        HashSet<string> links = [with(StringComparer.Ordinal), stoppedLinkId];
        AbortTasksForTarget(
            itemId,
            "The terminal link stopped before it answered.",
            failed: false,
            allOpenTasks: false,
            wakeCaller: true,
            onlyOwnerLinkIds: links);

        if (_policy.CancelDelegationsWhenStopped)
        {
            CancelOutboundTerminalDelegations(itemId, links, "The delegating terminal link stopped.");
        }
    }

    private void NotifyTerminalDeliveryAccepted(string itemId, string deliveryId, string ownerLinkId)
    {
        lock (_ledger.Gate)
        {
            _ledger.SetPendingOwnerLink(itemId, deliveryId, ownerLinkId);
        }
    }

    private void CancelOutboundTerminalDelegations(string callerItemId, IReadOnlySet<string> retiredCallerLinks, string reason)
    {
        List<string> outbound;
        lock (_ledger.Gate)
        {
            outbound = _ledger.GetUnfinishedOutboundTasksForCallerLinks(callerItemId, retiredCallerLinks);
            var retiredLink = retiredCallerLinks.FirstOrDefault();
            foreach (var taskId in outbound)
            {
                _ledger.MarkCancelledByCallerTerminalRetirement(taskId, retiredLink);
            }
        }
        if (outbound.Count == 0) return;
        _ = Task.Run(async () =>
        {
            foreach (var taskId in outbound)
            {
                await CancelTaskTreeCoreAsync(taskId, reason, CancellationToken.None).ConfigureAwait(false);
            }
        });
    }

    public async Task<bool> CancelTaskAsync(string taskId, string reason, CancellationToken ct = default) =>
        (await CancelTaskTreeCoreAsync(taskId, reason, ct).ConfigureAwait(false)).CancelledCount > 0;

    /// <summary>
    /// Settles the tasks that <paramref name="targetItemId"/> owed an answer: a specific <paramref name="turn"/>,
    /// specific <paramref name="onlyDeliveryIds"/> / <paramref name="onlyOwnerLinkIds"/>, the head pending task
    /// (<paramref name="allOpenTasks"/> false), or every open one (true, used when the session is removed or fails).
    /// </summary>
    private void AbortTasksForTarget(
        string targetItemId,
        string reason,
        bool failed,
        bool allOpenTasks,
        bool wakeCaller,
        CollabTurnRef? turn = null,
        IReadOnlySet<string>? onlyDeliveryIds = null,
        IReadOnlySet<string>? onlyOwnerLinkIds = null,
        string? exitReason = null,
        AcpStructuredResultMessage? structuredResult = null,
        bool clearStructured = false,
        CollabAbortKind? kind = null,
        IReadOnlySet<string>? exactTaskIds = null)
    {
        var newStatus = failed ? CollabTaskStatus.Failed : CollabTaskStatus.Cancelled;
        var threadStatus = failed ? CollabThreadStatus.Blocked : CollabThreadStatus.Cancelled;
        List<(string CallerId, string? ThreadId, string Title, int Round, int MaxHops, bool Awaiting, long ReplySeq, List<(string TaskId, long Seq)> MatchingTasks)> notify = [];
        var responderLabel = _index.FindItem(targetItemId) is { } responder ? FormatCallerLabel(responder) : targetItemId;
        List<string> removedDeliveryIds = [];
        List<string> settledTaskIds = [];
        var scopedFilter = onlyDeliveryIds is not null || onlyOwnerLinkIds is not null;

        lock (_ledger.Gate)
        {
            List<PendingExpectation> drained;
            if (turn is not null && turn.HasIdentity)
            {
                var taken = _ledger.TakePendingForTurn(targetItemId, turn.ThreadId, turn.TaskId, hasTurnIdentity: true, deliveryId: turn.DeliveryId);
                drained = taken is not null ? [taken] : [];
                if (taken?.DeliveryId is { Length: > 0 } takenDelivery) removedDeliveryIds.Add(takenDelivery);
                if (!string.IsNullOrWhiteSpace(turn.DeliveryId)) removedDeliveryIds.Add(turn.DeliveryId);
            }
            else if (allOpenTasks || scopedFilter)
            {
                drained = _ledger.TakeAllPending(targetItemId, onlyDeliveryIds, onlyOwnerLinkIds, removedDeliveryIds);
            }
            else
            {
                var taken = _ledger.TakePendingForTurn(targetItemId, threadId: null, taskId: null, hasTurnIdentity: false);
                drained = taken is not null ? [taken] : [];
                if (taken?.DeliveryId is { Length: > 0 } takenDelivery) removedDeliveryIds.Add(takenDelivery);
            }

            var skipMutations = exactTaskIds is not { Count: > 0 } && drained.Count == 0 && !allOpenTasks && !string.IsNullOrWhiteSpace(turn?.DeliveryId);
            if (!skipMutations && exactTaskIds is not { Count: > 0 } && drained.Count == 0 && !allOpenTasks)
            {
                // Still untrack any delivery IDs we drained from wakeups outside the lock.
                if (removedDeliveryIds.Count == 0) return;
            }

            List<(string TaskId, long Seq, string? ThreadId, bool BatchMember)> settledTasks = [];
            var applyStructured = !clearStructured && structuredResult is not null;
            var structuredOutcome = applyStructured ? CollabResults.NormalizeReportOutcome(structuredResult!.Outcome) : null;
            var structuredSummary = applyStructured && !string.IsNullOrWhiteSpace(structuredResult!.Summary)
                ? TruncateBody(structuredResult.Summary.Trim(), _policy.MaxReplyChars)
                : null;
            var structuredArtifacts = applyStructured ? ExactStructuredReferences(structuredResult!.Artifacts) : [];
            var structuredModifiedFiles = applyStructured ? ExactStructuredReferences(structuredResult!.ModifiedFiles) : [];
            var effectiveAbortExitReason = !string.IsNullOrWhiteSpace(exitReason)
                ? exitReason.Trim()
                : applyStructured && !string.IsNullOrWhiteSpace(structuredResult!.ExitReason)
                    ? structuredResult.ExitReason.Trim()
                    : null;
            var abortDeliveryId = applyStructured
                ? (!string.IsNullOrWhiteSpace(turn?.DeliveryId)
                    ? turn.DeliveryId
                    : !string.IsNullOrWhiteSpace(structuredResult!.DeliveryId)
                        ? structuredResult.DeliveryId.Trim()
                        : drained.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p.DeliveryId))?.DeliveryId)
                : null;
            if (!skipMutations)
            {
                foreach (var task in _ledger.Tasks.Values)
                {
                    if (task.TargetItemId != targetItemId || task.IsFinished) continue;
                    var exactRetainedTask = exactTaskIds?.Contains(task.TaskId) == true;
                    var owed = exactRetainedTask
                        || (allOpenTasks && !scopedFilter)
                        || drained.Any(p =>
                            (p.TaskId is not null && task.TaskId == p.TaskId)
                            || (p.TaskId is null && p.ThreadId is not null && task.ThreadId == p.ThreadId
                                && string.Equals(p.CallerItemId, task.CallerItemId, StringComparison.Ordinal)))
                        || (turn is { HasIdentity: true }
                            && string.IsNullOrWhiteSpace(turn.DeliveryId)
                            && ((turn.TaskId is not null && task.TaskId == turn.TaskId)
                                || (turn.ThreadId is not null && task.ThreadId == turn.ThreadId)));
                    if (!owed) continue;
                    if (!exactRetainedTask && scopedFilter && _ledger.HasUnsettledPendingFor(targetItemId, task.ThreadId, task.TaskId)) continue;
                    if (!applyStructured)
                    {
                        // A terminal abort without a structured report (disconnect, manual stop, generic cancel,
                        // max_tokens, process exit, removed session) retires any superseded progress state atomically.
                        _ledger.ClearReportedResult(task, keepResultDeliveryId: false);
                    }
                    else
                    {
                        ApplyStructuredResult(task, structuredResult!);
                        task.Outcome = structuredOutcome;
                        task.ReportedSummary = structuredSummary ?? TruncateBody(reason, _policy.MaxReplyChars);
                        task.Artifacts = [.. structuredArtifacts];
                        task.ModifiedFiles = [.. structuredModifiedFiles];
                        var taskAbortDeliveryId = abortDeliveryId
                            ?? drained.FirstOrDefault(p =>
                                (p.TaskId is not null && p.TaskId == task.TaskId)
                                || (p.TaskId is null && p.ThreadId is not null && p.ThreadId == task.ThreadId
                                    && string.Equals(p.CallerItemId, task.CallerItemId, StringComparison.Ordinal)))?.DeliveryId;
                        task.ResultDeliveryId = string.IsNullOrWhiteSpace(taskAbortDeliveryId) ? null : taskAbortDeliveryId;
                    }
                    var batchMember = _ledger.FindBatchForTask(task.TaskId) is not null;
                    _ledger.SetTaskStatus(task, newStatus, failed ? "Failed" : "Stopped", reason, effectiveAbortExitReason);
                    _ledger.RemovePendingByTaskId(targetItemId, task.TaskId, removedDeliveryIds);
                    settledTasks.Add((task.TaskId, task.UpdatedSeq, task.ThreadId, batchMember));
                    settledTaskIds.Add(task.TaskId);
                }

                // Close the thread(s) the target owed a reply on, recording why, so the other side sees the outcome.
                HashSet<string> threadIds = [with(StringComparer.Ordinal)];
                foreach (var p in drained)
                {
                    if (p.ThreadId is { } pendingThread) threadIds.Add(pendingThread);
                }
                foreach (var settled in settledTasks)
                {
                    if (settled.ThreadId is { Length: > 0 } settledThread) threadIds.Add(settledThread);
                }
                if (turn?.ThreadId is { Length: > 0 } turnThread && string.IsNullOrWhiteSpace(turn.DeliveryId))
                {
                    threadIds.Add(turnThread);
                }
                if (allOpenTasks && !scopedFilter)
                {
                    foreach (var th in _ledger.GetThreadsForParticipant(targetItemId))
                    {
                        if (!th.IsClosed) threadIds.Add(th.ThreadId);
                    }
                }
                foreach (var threadId in threadIds)
                {
                    if (!_ledger.Threads.TryGetValue(threadId, out var thread) || thread.IsClosed) continue;
                    if (scopedFilter && _ledger.HasUnsettledPendingFor(targetItemId, threadId, taskId: null)) continue;
                    var callerId = drained.FirstOrDefault(p => p.ThreadId == threadId)?.CallerItemId
                        ?? ResolveReplyRecipientLocked(thread, targetItemId);
                    var settledTask = settledTasks.FirstOrDefault(t => string.Equals(t.ThreadId, threadId, StringComparison.Ordinal));
                    var settledRecord = settledTask.TaskId is not null && _ledger.Tasks.TryGetValue(settledTask.TaskId, out var sr)
                        ? sr
                        : null;
                    var keepThreadOpenForOtherTask = settledRecord is null
                        && !allOpenTasks
                        && _ledger.Tasks.Values.Any(t =>
                            !t.IsFinished
                            && t.TargetItemId == targetItemId
                            && string.Equals(t.ThreadId, threadId, StringComparison.Ordinal));
                    if (!keepThreadOpenForOtherTask)
                    {
                        thread.Status = threadStatus;
                    }
                    _ledger.AppendMessage(thread, new CollabMessageRecord
                    {
                        MessageId = _ledger.NextId("msg"),
                        ThreadId = threadId,
                        FromItemId = targetItemId,
                        FromLabel = responderLabel,
                        ToItemId = callerId,
                        Round = thread.Hops,
                        Text = reason,
                        Status = threadStatus.ToKey(),
                        Outcome = applyStructured ? (settledRecord?.Outcome ?? structuredOutcome) : null,
                        Summary = applyStructured ? (settledRecord?.ReportedSummary ?? structuredSummary ?? reason) : null,
                        Artifacts = applyStructured
                            ? (settledRecord is not null ? [.. settledRecord.Artifacts] : [.. structuredArtifacts])
                            : [],
                        ModifiedFiles = applyStructured
                            ? (settledRecord is not null ? [.. settledRecord.ModifiedFiles] : [.. structuredModifiedFiles])
                            : [],
                        DeliveryId = applyStructured ? (settledRecord?.ResultDeliveryId ?? abortDeliveryId) : null,
                        ExitReason = settledRecord?.ExitReason ?? effectiveAbortExitReason,
                    });
                    if (callerId is not null && callerId != "user")
                    {
                        var matchingSettled = settledTasks
                            .Where(t => string.Equals(t.ThreadId, threadId, StringComparison.Ordinal))
                            .ToList();
                        var batchOwned = matchingSettled.Count > 0 && matchingSettled.All(t => t.BatchMember);
                        if (!batchOwned)
                        {
                            var matchingForThread = matchingSettled.Select(t => (t.TaskId, t.Seq)).ToList();
                            var taskIds = matchingForThread.Select(t => t.TaskId).ToList();
                            var awaiting = _ledger.Waiters.Any(w => !w.IsCancelled && w.CallerItemId == callerId && w.Matches(threadId, taskIds));
                            notify.Add((callerId, threadId, thread.Title, thread.Hops, thread.MaxHops, awaiting, thread.UpdatedSeq, matchingForThread));
                        }
                    }
                }
            }
        }

        if (removedDeliveryIds.Count > 0)
        {
            _deliveryTracker.CancelInFlightDeliveries(removedDeliveryIds);
            _deliveryTracker.UntrackDeliveries(_sessions.Find(targetItemId), removedDeliveryIds);
        }

        HandleBatchesForAbortedTasks(
            settledTaskIds,
            kind ?? (failed ? CollabAbortKind.Error : CollabAbortKind.UserStop),
            reason);
        FlushReadyDeferredTurns();
        _ledger.SignalWaiters();
        HashSet<string> affectedItems = [with(StringComparer.Ordinal), targetItemId];
        foreach (var n in notify) affectedItems.Add(n.CallerId);
        RaiseChangedForItems(CollabChangeKind.Topology, affectedItems);

        foreach (var n in notify)
        {
            if (!wakeCaller || n.Awaiting || !_policy.WakeCallerOnReply) continue;
            var envelope = CollabEnvelope.Reply(n.ThreadId!, n.Title, responderLabel, n.Round, n.MaxHops, threadStatus.ToKey(), reason);
            var queuedWakeup = new QueuedWakeup(_ledger.NextId("wkp"), n.ThreadId!, n.ReplySeq, n.MatchingTasks);
            _ = Task.Run(() => DeliverEnvelopeCoreAsync(
                n.CallerId,
                envelope,
                n.ThreadId,
                taskId: null,
                expectReply: false,
                callerItemId: targetItemId,
                wakeup: queuedWakeup,
                reopenCompletedTask: false,
                ct: CancellationToken.None));
        }
    }

    /// <summary>
    /// Stores what a remote reporting surface proved about a task. References stay opaque; an unknown or absent
    /// outcome leaves the previous value alone, so a late/old peer cannot turn ambiguity into success.
    /// </summary>
    private static void ApplyStructuredResult(CollabTaskRecord task, AcpStructuredResultMessage result)
    {
        var rawOutcome = result.Outcome?.Trim();
        if (!string.IsNullOrWhiteSpace(rawOutcome))
        {
            var normalized = CollabResults.NormalizeOutcome(rawOutcome)
                ?? (string.Equals(rawOutcome, CollabResults.AmbiguousTerminalOutput, StringComparison.OrdinalIgnoreCase)
                    ? CollabResults.AmbiguousTerminalOutput
                    : string.Equals(rawOutcome, CollabResults.TentativeImplicitReport, StringComparison.OrdinalIgnoreCase)
                        ? CollabResults.TentativeImplicitReport
                        : null);
            if (normalized is not null) task.Outcome = normalized;
        }
        if (!string.IsNullOrWhiteSpace(result.Summary)) task.ResultSummary = result.Summary.Trim();
        if (result.Artifacts is { } artifacts)
        {
            // Opaque references are exact; an explicit empty list clears earlier progress references.
            task.Artifacts = [.. artifacts.Where(a => !string.IsNullOrWhiteSpace(a))];
        }
        if (result.ModifiedFiles is { } modified)
        {
            task.ModifiedFiles = [.. modified.Where(f => !string.IsNullOrWhiteSpace(f))];
        }
        if (!string.IsNullOrWhiteSpace(result.ExitReason)) task.ExitReason = result.ExitReason.Trim();
    }

    private sealed record CancelTreeResult(int CancelledCount, List<string> UnstoppedLegacyHosts);

    /// <summary>Cancels <paramref name="rootTaskId"/> and everything its delegate delegated further. Returns count and legacy host warnings.</summary>
    private Task<CancelTreeResult> CancelTaskTreeCoreAsync(string rootTaskId, string reason, CancellationToken ct, string? skipBatchId = null) =>
        Task.FromResult(CancelTaskTree(rootTaskId, reason, ct, skipBatchId));

    private CancelTreeResult CancelTaskTree(string rootTaskId, string reason, CancellationToken ct, string? skipBatchId = null)
    {
        // Check cancellation ONLY before mutating the ledger so we never leave half-cancelled state without StopDelegate/SignalWaiters.
        ct.ThrowIfCancellationRequested();

        var count = 0;
        List<string> unstoppedLegacyHosts = [];
        var queue = new Queue<(string TaskId, string Reason)>();
        queue.Enqueue((rootTaskId, reason));
        HashSet<string> visited = [with(StringComparer.Ordinal)];
        HashSet<string> affectedItems = [with(StringComparer.Ordinal)];
        List<string> cancelledTaskIds = [];

        try
        {
            while (queue.TryDequeue(out var next))
            {
                if (!visited.Add(next.TaskId)) continue;
                CollabTaskRecord task;
                bool interruptByLedgerOrder;
                bool wasDeferred;
                List<string> removedDeliveryIds;
                List<string> nested;
                lock (_ledger.Gate)
                {
                    if (!_ledger.Tasks.TryGetValue(next.TaskId, out var found) || found.IsFinished) continue;
                    task = found;
                    // A cancellation wins over any prior progress report: retire its typed state with the status.
                    _ledger.ClearReportedResult(task, keepResultDeliveryId: false);
                    _ledger.SetTaskStatus(task, CollabTaskStatus.Cancelled, "Cancelled", next.Reason);

                    var pendingRemoval = _ledger.RemovePendingForTask(task.TargetItemId, task.ThreadId, task.TaskId);
                    wasDeferred = pendingRemoval.WasDeferred;
                    removedDeliveryIds = pendingRemoval.RemovedDeliveryIds;

                    if (task.ThreadId is { } tid && _ledger.Threads.TryGetValue(tid, out var thread) && !thread.IsClosed)
                    {
                        _ledger.SetThreadStatus(thread, CollabThreadStatus.Cancelled);
                        var callerItem = _index.FindItem(task.CallerItemId);
                        _ledger.AppendMessage(thread, new CollabMessageRecord
                        {
                            MessageId = _ledger.NextId("msg"),
                            ThreadId = tid,
                            FromItemId = task.CallerItemId,
                            FromLabel = callerItem is not null ? FormatCallerLabel(callerItem) : task.CallerItemId,
                            FromAgentId = callerItem?.AgentId,
                            ToItemId = task.TargetItemId,
                            Round = thread.Hops,
                            Text = next.Reason,
                            Status = CollabThreadStatus.Cancelled.ToKey(),
                        });
                    }

                    // A spawned child exists only for this task: stop it and everything it delegated.
                    // A pre-existing session that was merely asked something is only interrupted when this task was at the head
                    // (not queued behind an earlier task and not deferred waiting on its own children).
                    var isDedicatedChild = _index.FindItem(task.TargetItemId)?.ParentItemId == task.CallerItemId;
                    interruptByLedgerOrder = !wasDeferred && (pendingRemoval.WasHead || (isDedicatedChild && !pendingRemoval.HasEarlierPending));

                    var childIds = new HashSet<string>(_ledger.GetUnfinishedChildTaskIds(task.TaskId), StringComparer.Ordinal);
                    if (isDedicatedChild)
                    {
                        foreach (var t in _ledger.Tasks.Values)
                        {
                            if (t.CallerItemId == task.TargetItemId && !t.IsFinished)
                            {
                                childIds.Add(t.TaskId);
                            }
                        }
                    }
                    nested = [.. childIds];
                }

                count++;
                cancelledTaskIds.Add(task.TaskId);
                affectedItems.Add(task.CallerItemId);
                affectedItems.Add(task.TargetItemId);

                // Signal each specific in-flight delivery token BEFORE stopping/untracking so an unsubmitted PTY paste
                // cancels cleanly without sending submit (\r) or spurious Esc (\x1b).
                HashSet<string>? cancelledInFlightIds = null;
                foreach (var id in removedDeliveryIds)
                {
                    if (_deliveryTracker.CancelInFlightDelivery(id))
                    {
                        (cancelledInFlightIds ??= new HashSet<string>(StringComparer.Ordinal)).Add(id);
                    }
                }
                if (removedDeliveryIds.Count > 0)
                {
                    _deliveryTracker.UntrackDeliveries(_sessions.Find(task.TargetItemId), removedDeliveryIds);
                }

                foreach (var id in nested) queue.Enqueue((id, "Its delegating task was cancelled."));
                if (StopDelegate(task, interruptByLedgerOrder, wasDeferred, cancelledInFlightIds, removedDeliveryIds, out var legacyHostName)
                    && !string.IsNullOrWhiteSpace(legacyHostName)
                    && !unstoppedLegacyHosts.Contains(legacyHostName, StringComparer.Ordinal))
                {
                    unstoppedLegacyHosts.Add(legacyHostName);
                }
            }
        }
        finally
        {
            if (count > 0)
            {
                _ledger.SignalWaiters();
                RaiseChangedForItems(CollabChangeKind.Topology, affectedItems);
            }
        }

        FlushReadyDeferredTurns();
        SettleBatchesForTasks(cancelledTaskIds, skipBatchId);
        return new CancelTreeResult(count, unstoppedLegacyHosts);
    }

    /// <summary>
    /// Withdraws queued prompts and (only when appropriate) cancels the active turn on the target delegate.
    /// Returns true if a legacy remote host lacked scoped cancellation and could not safely be interrupted.
    /// </summary>
    private bool StopDelegate(
        CollabTaskRecord task,
        bool interruptByLedgerOrder,
        bool wasDeferred,
        IReadOnlySet<string>? cancelledInFlightIds,
        IReadOnlyList<string> removedDeliveryIds,
        out string? legacyHostName)
    {
        legacyHostName = null;
        if (_index.FindItem(task.TargetItemId) is not { } item || _index.FindProjectOf(task.TargetItemId) is not { } project)
        {
            return false;
        }
        if (item.ParentItemId == task.CallerItemId && item.Launch is not null)
        {
            item.Launch.Prompt = null;
        }
        if (_sessions.TryAttach(project, item) is not { } bridge)
        {
            return false;
        }

        // Build exact CollabTurnRef target(s) for each removed delivery ID so cancelling multiple expectations
        // never widens to a thread-level wildcard that could withdraw unrelated one-way siblings.
        List<CollabTurnRef> targets = [];
        if (removedDeliveryIds.Count > 0)
        {
            HashSet<string> seen = [with(StringComparer.Ordinal)];
            foreach (var deliveryId in removedDeliveryIds)
            {
                if (!string.IsNullOrWhiteSpace(deliveryId) && seen.Add(deliveryId))
                {
                    targets.Add(new CollabTurnRef(task.ThreadId, task.TaskId, deliveryId));
                }
            }
        }
        if (targets.Count == 0)
        {
            targets.Add(new CollabTurnRef(task.ThreadId, task.TaskId));
        }

        // Withdraw queued prompts using exact CollabTurnRef(s); never fall back to broad 2-arg deletion
        // on bridges supporting exact delivery withdrawal.
        var removedQueued = 0;
        foreach (var target in targets)
        {
            removedQueued += bridge.CancelQueuedCollabPrompts(target);
        }
        if (removedQueued == 0
            && !bridge.SupportsExactDeliveryWithdrawal
            && removedDeliveryIds.Count > 0
            && !string.IsNullOrWhiteSpace(task.TaskId))
        {
            removedQueued = bridge.CancelQueuedCollabPrompts(task.ThreadId, task.TaskId);
        }

        // Skip active-turn cancellation for deliveries that were still in flight inside DeliverCollabPromptAsync
        // and were just signalled via their per-delivery CancellationToken (not yet submitted).
        var activeTargets = cancelledInFlightIds is { Count: > 0 }
            ? targets.Where(t => string.IsNullOrWhiteSpace(t.DeliveryId) || !cancelledInFlightIds.Contains(t.DeliveryId)).ToList()
            : targets;
        if (activeTargets.Count == 0)
        {
            return false;
        }

        List<CollabTurnRef> interruptTargets = [];
        if (wasDeferred)
        {
            // Deferred turns have no active foreground work to stop.
        }
        else if (bridge.TracksActiveTurn)
        {
            // Only interrupt a tracking bridge when its active turn actually matches a removed delivery.
            // Idle, manual, one-way sibling, or successor turns are NEVER interrupted even if removedQueued == 0.
            if (bridge.HasActiveTurn && bridge.ActiveCollabTurn is { } active)
            {
                foreach (var target in activeTargets)
                {
                    if (CollabDeliveryTracker.MatchesTurn(active, target))
                    {
                        interruptTargets.Add(target);
                        break;
                    }
                }
            }
        }
        else if (bridge is RemoteCollabSession remote)
        {
            if (remote.SupportsScopedCancel)
            {
                // Scoped remote host withdraws queued prompts and cancels active turn only when target matches on the host.
                if (interruptByLedgerOrder || removedDeliveryIds.Count > 0)
                {
                    interruptTargets.AddRange(activeTargets);
                }
            }
            else
            {
                // Clear local mirror tracking without interrupting unrelated turns on a legacy remote host.
                foreach (var target in activeTargets)
                {
                    _ = remote.CancelActiveTurnAsync(target);
                }
                if (interruptByLedgerOrder)
                {
                    legacyHostName = remote.HostName;
                    return true;
                }
            }
        }
        else if (interruptByLedgerOrder)
        {
            if (bridge is Sessions.TerminalCollabSession)
            {
                interruptTargets.AddRange(activeTargets);
            }
            else
            {
                interruptTargets.Add(activeTargets[0]);
            }
        }

        if (interruptTargets.Count == 0) return false;

        // Don't wait out the agent's cancel grace period inside an MCP call.
        _ = Task.Run(async () =>
        {
            foreach (var target in interruptTargets)
            {
                try { await bridge.CancelActiveTurnAsync(target).ConfigureAwait(false); }
                catch { /* best effort */ }
            }
        }, CancellationToken.None);
        return false;
    }

    /* ==================== Helpers & Observers ==================== */

    /// <summary>
    /// Who a reply on <paramref name="thread"/> from <paramref name="responderItemId"/> goes to: the session that last wrote
    /// to the responder (so in a three-way thread the answer reaches whoever asked), else the thread's initiator.
    /// A user relay (from "user") is answered to the session the user typed in, which is the initiator.
    /// </summary>
    private static string? ResolveReplyRecipientLocked(CollabThreadRecord thread, string responderItemId)
    {
        for (var i = thread.Messages.Count - 1; i >= 0; i--)
        {
            var m = thread.Messages[i];
            if (m.ToItemId == responderItemId && m.FromItemId != responderItemId && m.FromItemId != "user")
            {
                return m.FromItemId;
            }
        }
        if (thread.InitiatorItemId != responderItemId && thread.InitiatorItemId.Length > 0)
        {
            return thread.InitiatorItemId;
        }
        return thread.ParticipantItemIds.FirstOrDefault(id => id != responderItemId);
    }

    private IReadOnlyList<Project> ResolveVisibleProjects(string callerItemId, string scope)
    {
        var current = _index.FindProjectOf(callerItemId);
        if (current is null || IsBotProject(current)) return [];
        if (string.Equals(scope, "project", StringComparison.OrdinalIgnoreCase) || current.GroupId is null)
        {
            return [current];
        }
        var group = _index.Groups.FirstOrDefault(g => g.Id == current.GroupId);
        if (group is null || !group.MergeWorkspaces)
        {
            return [current];
        }
        return _index.Projects
            .Where(p => p.GroupId == group.Id && ProjectLocation.IsOnThisComputer(p))
            .ToList();
    }

    private bool IsPeerVisible(string callerItemId, string targetItemId)
    {
        if (IsBotProject(_index.FindProjectOf(targetItemId)) || !CanUseProjectTools(callerItemId))
        {
            return IsDirectBotTask(callerItemId, targetItemId);
        }
        var visibleProjects = ResolveVisibleProjects(callerItemId, "group");
        // One lookup instead of scanning every visible project's items.
        return _index.FindProjectOf(targetItemId) is { } owner
            && (visibleProjects.Contains(owner) || VisibleRemoteProjects().Contains(owner));
    }

    private int ComputeDelegationDepth(string itemId)
    {
        var depth = 0;
        HashSet<string> seen = [with(StringComparer.Ordinal)];
        var cur = _index.FindItem(itemId);
        while (cur?.ParentItemId is { Length: > 0 } parentId && seen.Add(parentId) && depth < 16)
        {
            depth++;
            cur = _index.FindItem(parentId);
        }
        return depth;
    }

    private string DescribeStatus(string itemId)
    {
        if (_sessions.Find(itemId) is { } gui)
        {
            bool hasAcceptedUndispatchedCollabWork;
            lock (_ledger.Gate)
            {
                if (_ledger.Approvals.Any(kv => kv.Key.Child == itemId && !kv.Value.IsResolved)) return "waiting_approval";
                hasAcceptedUndispatchedCollabWork = _ledger.Pending.TryGetValue(itemId, out var pending)
                    && pending.Any(p => p.Accepted && !p.Dispatched && !p.SettledExplicitly);
            }
            return gui.IsBusy && (!gui.TracksActiveTurn || gui.HasActiveTurn || hasAcceptedUndispatchedCollabWork) ? "working" : (gui.IsConnected ? "idle" : "disconnected");
        }
        return (_activity?.Of(itemId) ?? ItemActivity.Idle) switch
        {
            ItemActivity.Working => "working",
            ItemActivity.Waiting => "waiting_approval",
            ItemActivity.Done => "done",
            ItemActivity.Error => "error",
            _ => "idle",
        };
    }

    private string? BuildOneLineSummary(string itemId)
    {
        lock (_ledger.Gate)
        {
            var task = _ledger.Tasks.Values.LastOrDefault(t => t.TargetItemId == itemId);
            if (!string.IsNullOrWhiteSpace(task?.LatestActivity)) return task.LatestActivity;
        }
        if (_sessions.Find(itemId) is { } gui && !string.IsNullOrWhiteSpace(gui.CurrentStatusDetail))
        {
            return gui.CurrentStatusDetail;
        }
        return null;
    }

    private string ReadSessionContent(ProjectItem item, int maxTurns) =>
        _index.FindProjectOf(item.Id) is { } project && _sessions.TryAttach(project, item) is { } bridge
            ? bridge.ReadRecentSummary(maxTurns)
            : "(Session is not active in memory yet.)";

    private void OnActivityChanged(object? sender, string itemId)
    {
        if (_disposed || string.IsNullOrEmpty(itemId)) return;
        NotifyRelatedItemObservers(itemId, CollabChangeKind.Activity);
        if (_activity?.Of(itemId) is not (ItemActivity.Idle or ItemActivity.Done)) return;

        List<DeferredBatchNotice> readyNotices = [];
        lock (_deferredBatchNoticeGate)
        {
            foreach (var notice in _deferredBatchNotices.Values.ToList())
            {
                if (!string.Equals(notice.TargetItemId, itemId, StringComparison.Ordinal)) continue;
                readyNotices.Add(notice);
                _deferredBatchNotices.Remove(notice.NoticeKey);
            }
        }
        if (readyNotices.Count > 0)
        {
            _ = Task.Run(async () =>
            {
                foreach (var notice in readyNotices)
                {
                    await DeliverDeferredBatchNoticeAsync(notice).ConfigureAwait(false);
                }
            });
        }

        List<DeferredBatchWake> ready = [];
        lock (_deferredBatchWakeGate)
        {
            foreach (var wake in _deferredBatchWakes.Values.ToList())
            {
                if (!string.Equals(wake.TargetItemId, itemId, StringComparison.Ordinal)) continue;
                ready.Add(wake);
                _deferredBatchWakes.Remove(wake.WakeDeliveryId);
            }
        }
        if (ready.Count == 0) return;
        _ = Task.Run(async () =>
        {
            foreach (var wake in ready)
            {
                await DeliverDeferredBatchWakeAsync(wake).ConfigureAwait(false);
            }
        });
    }

    private async Task DeliverDeferredBatchWakeAsync(DeferredBatchWake wake)
    {
        if (_disposed) return;
        var current = _terminalSessions?.Find(wake.TargetItemId);
        if (current is null
            || !ReferenceEquals(current, wake.Session)
            || current.Generation != wake.Generation
            || !current.IsRunning)
        {
            UpdateBatchWakeState(wake.WakeDeliveryId, "failed");
            return;
        }
        if (_activity?.Of(wake.TargetItemId) is ItemActivity.Working or ItemActivity.Waiting)
        {
            RequeueDeferredBatchWake(wake);
            return;
        }
        bool delivered;
        try
        {
            delivered = await DeliverEnvelopeCoreAsync(
                wake.TargetItemId,
                wake.Envelope,
                threadId: null,
                taskId: null,
                expectReply: false,
                callerItemId: "",
                wakeup: null,
                reopenCompletedTask: false,
                ct: CancellationToken.None,
                reservedDeliveryId: wake.WakeDeliveryId,
                requireIdle: true).ConfigureAwait(false);
        }
        catch
        {
            UpdateBatchWakeState(wake.WakeDeliveryId, "ambiguous");
            return;
        }
        if (!delivered)
        {
            var after = _terminalSessions?.Find(wake.TargetItemId);
            if (after is not null
                && ReferenceEquals(after, wake.Session)
                && after.Generation == wake.Generation
                && after.IsRunning
                && _activity?.Of(wake.TargetItemId) is ItemActivity.Working or ItemActivity.Waiting)
            {
                RequeueDeferredBatchWake(wake);
                return;
            }
            UpdateBatchWakeState(wake.WakeDeliveryId, "failed");
            return;
        }
        UpdateBatchWakeState(wake.WakeDeliveryId, "delivered");
    }

    private void RequeueDeferredBatchWake(DeferredBatchWake wake)
    {
        lock (_deferredBatchWakeGate)
        {
            if (_disposed) return;
            _deferredBatchWakes[wake.WakeDeliveryId] = wake;
        }
    }

    private async Task DeliverDeferredBatchNoticeAsync(DeferredBatchNotice notice)
    {
        if (_disposed) return;
        var current = _terminalSessions?.Find(notice.TargetItemId);
        if (current is null
            || !ReferenceEquals(current, notice.Session)
            || current.Generation != notice.Generation
            || !current.IsRunning)
        {
            return;
        }
        if (_activity?.Of(notice.TargetItemId) is ItemActivity.Working or ItemActivity.Waiting)
        {
            RequeueDeferredBatchNotice(notice);
            return;
        }
        bool delivered;
        try
        {
            delivered = await DeliverEnvelopeCoreAsync(
                notice.TargetItemId,
                notice.Envelope,
                threadId: null,
                taskId: null,
                expectReply: false,
                callerItemId: "",
                wakeup: null,
                reopenCompletedTask: false,
                ct: CancellationToken.None,
                reservedDeliveryId: notice.DeliveryId,
                requireIdle: true).ConfigureAwait(false);
        }
        catch
        {
            return;
        }
        if (!delivered)
        {
            var after = _terminalSessions?.Find(notice.TargetItemId);
            if (after is not null
                && ReferenceEquals(after, notice.Session)
                && after.Generation == notice.Generation
                && after.IsRunning
                && _activity?.Of(notice.TargetItemId) is ItemActivity.Working or ItemActivity.Waiting)
            {
                RequeueDeferredBatchNotice(notice);
            }
        }
    }

    private void RequeueDeferredBatchNotice(DeferredBatchNotice notice)
    {
        lock (_deferredBatchNoticeGate)
        {
            if (_disposed) return;
            _deferredBatchNotices[notice.NoticeKey] = notice;
        }
    }

    private void OnProjectsChanged(object? sender, ProjectChangedEventArgs e)
    {
        if (_disposed) return;
        if (e.Kind == ProjectChangeKind.ItemTitle && e.Item is { } renamed)
        {
            NotifyRelatedItemObservers(renamed.Id, CollabChangeKind.Title);
            return;
        }
        if (e.Kind == ProjectChangeKind.Items && e.Item is { } removed && _index.FindItem(removed.Id) is null)
        {
            CleanupRemovedItem(removed, notifyParent: true);
        }
        else if (e.Kind == ProjectChangeKind.Projects && e.Project is { } goneProject
            && _projects.Projects.All(p => p.Id != goneProject.Id))
        {
            var removedIds = new HashSet<string>(goneProject.Items.Select(i => i.Id), StringComparer.Ordinal);
            HashSet<string>? survivingParents = null;
            foreach (var item in goneProject.Items)
            {
                if (_index.FindItem(item.Id) is null)
                {
                    CleanupRemovedItem(item, notifyParent: false);
                }
                if (!string.IsNullOrEmpty(item.ParentItemId) && !removedIds.Contains(item.ParentItemId))
                {
                    (survivingParents ??= new HashSet<string>(StringComparer.Ordinal)).Add(item.ParentItemId);
                }
            }
            if (survivingParents is not null)
            {
                foreach (var parentId in survivingParents)
                {
                    RaiseChanged(parentId);
                }
            }
        }
        if (HasPendingRestoredRemoteTasks())
        {
            ScheduleRemoteTaskRecovery(filterHostId: null);
        }
    }

    private bool RestoreRemoteTaskExpectations()
    {
        var found = false;
        lock (_ledger.Gate)
        {
            foreach (var task in _ledger.Tasks.Values)
            {
                if (task.IsFinished || string.IsNullOrWhiteSpace(task.RemoteHostId)) continue;
                found = true;
                var deliveryId = task.DeliveryId;
                var threadId = task.ThreadId;
                var pending = new PendingExpectation(
                    task.CallerItemId,
                    task.TaskId,
                    threadId,
                    task.CreatedAt,
                    deliveryId: deliveryId)
                {
                    Accepted = true,
                    AcceptedSeq = _ledger.RecordAcceptedDelivery(task.TargetItemId, threadId),
                    AcceptedThreadRevision = string.IsNullOrWhiteSpace(threadId) ? 0 : _ledger.GetThreadTurnRevision(threadId),
                };
                _ledger.EnqueuePending(task.TargetItemId, pending);
                if (!string.IsNullOrWhiteSpace(deliveryId))
                {
                    _ledger.SetTaskOwnerDelivery(task.TaskId, deliveryId);
                }
            }
        }
        return found;
    }

    private bool HasPendingRestoredRemoteTasks()
    {
        lock (_ledger.Gate)
        {
            foreach (var task in _ledger.Tasks.Values)
            {
                if (!task.IsFinished && !string.IsNullOrWhiteSpace(task.RemoteHostId))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private ICollabRemoteHosts? EnsureRemoteHostsSubscribed()
    {
        if (_disposed) return null;
        var hosts = _remoteHostsFactory?.Invoke();
        if (hosts is null) return null;
        lock (_resumingRemoteTasks)
        {
            if (_disposed || ReferenceEquals(_subscribedRemoteHosts, hosts)) return hosts;
            _subscribedRemoteHosts?.HostConnected -= OnRemoteHostConnected;
            _subscribedRemoteHosts = hosts;
            hosts.HostConnected += OnRemoteHostConnected;
            return hosts;
        }
    }

    public async Task<string?> TryResumeDisconnectedRemoteTaskAsync(string itemId, CancellationToken ct = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(itemId)) return null;
        if (_index.FindItem(itemId) is not { } item || _index.FindProjectOf(itemId) is not { } project) return null;
        if (!ExecutionTargets.For(project, item).IsRemote) return null;

        CollabTaskRecord? candidate;
        lock (_ledger.Gate)
        {
            if (_ledger.Tasks.Values.Any(t => string.Equals(t.TargetItemId, itemId, StringComparison.Ordinal) && !t.IsFinished))
            {
                return null;
            }
            candidate = _ledger.Tasks.Values
                .Where(t => string.Equals(t.TargetItemId, itemId, StringComparison.Ordinal))
                .OrderByDescending(t => t.CreatedAt)
                .FirstOrDefault();
            if (candidate is null
                || candidate.Status != CollabTaskStatus.Failed
                || !string.Equals(candidate.ExitReason, CollabExitReasons.ConnectFailed, StringComparison.Ordinal))
            {
                return null;
            }
        }

        if (await _sessions.EnsureAsync(project, item, ct).ConfigureAwait(false) is not RemoteCollabSession remoteSession)
        {
            return null;
        }

        string deliveryId;
        string? threadId;
        string taskId;
        string callerItemId;
        lock (_ledger.Gate)
        {
            if (candidate.Status != CollabTaskStatus.Failed
                || !string.Equals(candidate.ExitReason, CollabExitReasons.ConnectFailed, StringComparison.Ordinal))
            {
                return null;
            }
            deliveryId = _ledger.NextId("dlv");
            threadId = candidate.ThreadId;
            taskId = candidate.TaskId;
            callerItemId = candidate.CallerItemId;
            _ledger.SetTaskStatus(candidate, CollabTaskStatus.Running, $"Resumed by user on {remoteSession.HostName}");
            if (!string.IsNullOrWhiteSpace(threadId)
                && _ledger.Threads.TryGetValue(threadId, out var thread)
                && thread.Status is CollabThreadStatus.Blocked or CollabThreadStatus.Interrupted)
            {
                _ledger.SetThreadStatus(thread, CollabThreadStatus.Active);
            }
            var pending = new PendingExpectation(
                callerItemId,
                taskId,
                threadId,
                DateTimeOffset.UtcNow,
                deliveryId: deliveryId)
            {
                Accepted = true,
                AcceptedSeq = _ledger.RecordAcceptedDelivery(itemId, threadId),
                AcceptedThreadRevision = string.IsNullOrWhiteSpace(threadId) ? 0 : _ledger.GetThreadTurnRevision(threadId),
            };
            _ledger.EnqueuePending(itemId, pending);
            _ledger.SetTaskOwnerDelivery(taskId, deliveryId);
            _ledger.Touch(candidate);
        }

        remoteSession.TrackManualContinuationDelivery(threadId, taskId, deliveryId);
        _ledger.SignalWaiters();
        RaiseChangedForItems(CollabChangeKind.Topology, callerItemId, itemId);
        return deliveryId;
    }

    private void OnRemoteHostConnected(string hostId)
    {
        if (_disposed || string.IsNullOrWhiteSpace(hostId)) return;
        ScheduleRemoteTaskRecovery(hostId);
    }

    /// <summary>
    /// Re-attaches restored unfinished remote/Cloud delegations asynchronously so closing or crashing the desktop
    /// never cancels work running on Cloud, and reopening the desktop automatically catches up on live progress or
    /// finished results.
    /// </summary>
    internal Task ScheduleRemoteTaskRecovery(string? filterHostId)
    {
        if (_disposed) return Task.CompletedTask;
        return Task.Run(() => ResumeRestoredRemoteTasksAsync(filterHostId, _lifecycleCts.Token));
    }

    private static readonly TimeSpan ReconnectSelfHealWindow = TimeSpan.FromMinutes(30);

    private async Task ResumeRestoredRemoteTasksAsync(string? filterHostId, CancellationToken ct)
    {
        if (_disposed || ct.IsCancellationRequested) return;
        var reconnectCutoff = DateTimeOffset.UtcNow - ReconnectSelfHealWindow;
        List<CollabTaskRecord> candidates;
        List<CollabTaskRecord> disconnectedCandidates = [];
        lock (_ledger.Gate)
        {
            candidates = _ledger.Tasks.Values
                .Where(t => !t.IsFinished
                    && !string.IsNullOrWhiteSpace(t.RemoteHostId)
                    && (filterHostId is null || string.Equals(t.RemoteHostId, filterHostId, StringComparison.Ordinal)))
                .ToList();

            // When a paired host or Octopus Cloud reconnects live after a transient link drop, self-heal recent
            // connect_failed remote tasks by re-attaching so in-flight or already-finished work reports back cleanly.
            if (filterHostId is not null)
            {
                disconnectedCandidates = _ledger.Tasks.Values
                    .Where(t => t.Status == CollabTaskStatus.Failed
                        && string.Equals(t.ExitReason, CollabExitReasons.ConnectFailed, StringComparison.Ordinal)
                        && string.Equals(t.RemoteHostId, filterHostId, StringComparison.Ordinal)
                        && (t.CompletedAt ?? t.CreatedAt) >= reconnectCutoff
                        && !_ledger.Tasks.Values.Any(other =>
                            !other.IsFinished && string.Equals(other.TargetItemId, t.TargetItemId, StringComparison.Ordinal)))
                    .OrderByDescending(t => t.CreatedAt)
                    .GroupBy(t => t.TargetItemId, StringComparer.Ordinal)
                    .Select(g => g.First())
                    .ToList();
            }
        }
        if (candidates.Count == 0 && disconnectedCandidates.Count == 0) return;

        var hosts = EnsureRemoteHostsSubscribed();
        if (hosts is null) return;

        foreach (var task in candidates)
        {
            if (_disposed || ct.IsCancellationRequested) break;
            if (_sessions.Find(task.TargetItemId) is { IsConnected: true }) continue;
            lock (_resumingRemoteTasks)
            {
                if (!_resumingRemoteTasks.Add(task.TaskId)) continue;
            }
            try
            {
                await ResumeOneRemoteTaskAsync(hosts, task, ct).ConfigureAwait(false);
            }
            finally
            {
                lock (_resumingRemoteTasks) _resumingRemoteTasks.Remove(task.TaskId);
            }
        }

        foreach (var task in disconnectedCandidates)
        {
            if (_disposed || ct.IsCancellationRequested) break;
            if (_sessions.Find(task.TargetItemId) is { IsConnected: true }) continue;
            lock (_resumingRemoteTasks)
            {
                if (!_resumingRemoteTasks.Add(task.TaskId)) continue;
            }
            try
            {
                await SelfHealDisconnectedRemoteTaskAsync(hosts, task, ct).ConfigureAwait(false);
            }
            finally
            {
                lock (_resumingRemoteTasks) _resumingRemoteTasks.Remove(task.TaskId);
            }
        }
    }

    private async Task SelfHealDisconnectedRemoteTaskAsync(ICollabRemoteHosts hosts, CollabTaskRecord task, CancellationToken ct)
    {
        var hostId = task.RemoteHostId!;
        var hostName = hosts.HostName(hostId);
        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectCts.CancelAfter(TimeSpan.FromSeconds(15));

        ICollabRemoteHost host;
        try
        {
            host = await hosts.ConnectAsync(hostId, connectCts.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return;
        }
        if (!host.SupportsAcpGui || _disposed || ct.IsCancellationRequested) return;

        lock (_ledger.Gate)
        {
            if (task.Status != CollabTaskStatus.Failed
                || !string.Equals(task.ExitReason, CollabExitReasons.ConnectFailed, StringComparison.Ordinal))
            {
                return;
            }
            _ledger.SetTaskStatus(task, CollabTaskStatus.Running, $"Reconnected to {hostName}; catching up…");
            if (!string.IsNullOrWhiteSpace(task.ThreadId)
                && _ledger.Threads.TryGetValue(task.ThreadId, out var thread)
                && thread.Status is CollabThreadStatus.Blocked or CollabThreadStatus.Interrupted)
            {
                _ledger.SetThreadStatus(thread, CollabThreadStatus.Active);
            }
            var pending = new PendingExpectation(
                task.CallerItemId,
                task.TaskId,
                task.ThreadId,
                DateTimeOffset.UtcNow,
                deliveryId: task.DeliveryId)
            {
                Accepted = true,
                AcceptedSeq = _ledger.RecordAcceptedDelivery(task.TargetItemId, task.ThreadId),
                AcceptedThreadRevision = string.IsNullOrWhiteSpace(task.ThreadId) ? 0 : _ledger.GetThreadTurnRevision(task.ThreadId),
            };
            _ledger.EnqueuePending(task.TargetItemId, pending);
            if (!string.IsNullOrWhiteSpace(task.DeliveryId))
            {
                _ledger.SetTaskOwnerDelivery(task.TaskId, task.DeliveryId);
            }
            _ledger.Touch(task);
        }

        var project = _index.FindProjectOf(task.TargetItemId)
            ?? new Project { Id = "", Name = task.Title, Path = "" };
        var followed = false;
        try
        {
            followed = await _remoteProvider.FollowAsync(
                host,
                hostName,
                project,
                task.TargetItemId,
                task.TargetAgentId,
                task.Title,
                task.CallerItemId,
                fresh: true,
                connectCts.Token,
                initialThreadId: task.ThreadId,
                initialTaskId: task.TaskId,
                initialDeliveryId: task.DeliveryId).ConfigureAwait(false);
        }
        catch (Exception)
        {
            followed = false;
        }
        if (followed)
        {
            hosts.RequestSync(hostId);
            _ledger.SignalWaiters(task.ThreadId, [task.TaskId]);
            RaiseChangedForItems(CollabChangeKind.Topology, task.CallerItemId, task.TargetItemId);
        }
    }

    private async Task ResumeOneRemoteTaskAsync(ICollabRemoteHosts hosts, CollabTaskRecord task, CancellationToken ct)
    {
        var hostId = task.RemoteHostId!;
        var hostName = hosts.HostName(hostId);
        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectCts.CancelAfter(TimeSpan.FromSeconds(15));

        ICollabRemoteHost host;
        try
        {
            host = await hosts.ConnectAsync(hostId, connectCts.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            lock (_ledger.Gate)
            {
                if (!task.IsFinished)
                {
                    task.LatestActivity = $"Waiting for {hostName} to reconnect…";
                }
            }
            RaiseChangedForItems(CollabChangeKind.Activity, task.CallerItemId, task.TargetItemId);
            return;
        }

        if (!host.SupportsAcpGui || _disposed || ct.IsCancellationRequested) return;
        var project = _index.FindProjectOf(task.TargetItemId)
            ?? new Project { Id = "", Name = task.Title, Path = "" };
        bool followed;
        try
        {
            followed = await _remoteProvider.FollowAsync(
                host,
                hostName,
                project,
                task.TargetItemId,
                task.TargetAgentId,
                task.Title,
                task.CallerItemId,
                fresh: true,
                connectCts.Token,
                initialThreadId: task.ThreadId,
                initialTaskId: task.TaskId,
                initialDeliveryId: task.DeliveryId).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            followed = false;
        }
        if (followed)
        {
            hosts.RequestSync(hostId);
            RaiseChangedForItems(CollabChangeKind.Topology, task.CallerItemId, task.TargetItemId);
        }
        else if (!_disposed && !ct.IsCancellationRequested)
        {
            lock (_ledger.Gate)
            {
                if (!task.IsFinished)
                {
                    task.LatestActivity = $"Waiting for {hostName} to reconnect…";
                }
            }
            RaiseChangedForItems(CollabChangeKind.Activity, task.CallerItemId, task.TargetItemId);
        }
    }

    private void CleanupRemovedItem(ProjectItem removed, bool notifyParent)
    {
        _server.RevokeToken(removed.Id);
        _cliInjector?.CleanupItem(removed.Id);
        var existingBridge = _sessions.Find(removed.Id);
        _sessions.Remove(removed.Id);
        _deliveryTracker.UnregisterExistingBridge(existingBridge);
        ClearChildApproval(removed.Id);
        // A removed session can never answer: settle every open task it owed, so its delegator stops waiting on it.
        AbortTasksForTarget(removed.Id, "The delegate session was removed before it answered.", failed: false, allOpenTasks: true, wakeCaller: false);
        if (notifyParent)
        {
            RaiseChangedForItems(CollabChangeKind.Topology, removed.Id, removed.ParentItemId);
        }
        else
        {
            RaiseChanged(removed.Id);
        }
    }

    private string FormatCallerLabel(ProjectItem item)
    {
        var agent = item.AgentId is not null ? (_catalog.Find(item.AgentId)?.Name ?? item.AgentId) : "Terminal";
        var label = string.Equals(item.DisplayTitle, agent, StringComparison.OrdinalIgnoreCase)
            ? agent
            : $"{agent} · {item.DisplayTitle}";
        // A session on another computer says where it runs, in every envelope and thread that names it. Read from the
        // sessions followed here (thread-safe) rather than by walking the projects, which belong to the UI thread.
        return _sessions.Find(item.Id) is RemoteCollabSession remote ? $"{label} @ {remote.HostName}" : label;
    }

    private static Task InvokeOnUiAsync(Action action) => CollabUi.InvokeAsync(action);

    private void RaiseChanged(string? itemId, CollabChangeKind kind = CollabChangeKind.Topology)
    {
        _ledger.SchedulePersist();
        if (string.IsNullOrEmpty(itemId))
        {
            NotifyAllItemObservers(null, kind);
        }
        else
        {
            NotifyRelatedItemObservers(itemId, kind);
        }
        Changed?.Invoke(itemId);
    }

    private void RaiseChangedForItems(CollabChangeKind kind, params string?[] itemIds)
    {
        HashSet<string> unique = [with(StringComparer.Ordinal)];
        foreach (var id in itemIds)
        {
            if (!string.IsNullOrWhiteSpace(id)) unique.Add(id);
        }
        RaiseChangedForItems(kind, unique);
    }

    private void RaiseChangedForItems(CollabChangeKind kind, IReadOnlyCollection<string> itemIds)
    {
        _ledger.SchedulePersist();
        if (itemIds.Count == 0)
        {
            NotifyAllItemObservers(null, kind);
            Changed?.Invoke(null);
            return;
        }

        HashSet<string> targets = [with(StringComparer.Ordinal)];
        foreach (var id in itemIds)
        {
            CollectRelatedObservers(id, targets);
        }

        List<Action<string?, CollabChangeKind>> callbacks = [];
        lock (_observerGate)
        {
            foreach (var observerId in targets)
            {
                if (_itemObservers.TryGetValue(observerId, out var list))
                {
                    callbacks.AddRange(list);
                }
            }
        }
        var representative = itemIds.FirstOrDefault();
        foreach (var cb in callbacks)
        {
            cb(representative, kind);
        }
        foreach (var id in itemIds)
        {
            Changed?.Invoke(id);
        }
    }

    private void NotifyAllItemObservers(string? changedItemId, CollabChangeKind kind)
    {
        List<Action<string?, CollabChangeKind>> callbacks = [];
        lock (_observerGate)
        {
            foreach (var list in _itemObservers.Values)
            {
                callbacks.AddRange(list);
            }
        }
        foreach (var cb in callbacks)
        {
            cb(changedItemId, kind);
        }
    }

    private void NotifyRelatedItemObservers(string changedItemId, CollabChangeKind kind)
    {
        HashSet<string> targets = [with(StringComparer.Ordinal)];
        CollectRelatedObservers(changedItemId, targets);
        List<Action<string?, CollabChangeKind>> callbacks = [];
        lock (_observerGate)
        {
            foreach (var observerId in targets)
            {
                if (_itemObservers.TryGetValue(observerId, out var list))
                {
                    callbacks.AddRange(list);
                }
            }
        }
        foreach (var cb in callbacks)
        {
            cb(changedItemId, kind);
        }
    }

    private void CollectRelatedObservers(string changedItemId, HashSet<string> targets)
    {
        targets.Add(changedItemId);
        if (_index.FindItem(changedItemId) is { ParentItemId: { Length: > 0 } parentId })
        {
            targets.Add(parentId);
        }
        foreach (var child in GetSpawnedChildren(changedItemId))
        {
            targets.Add(child.Id);
        }
        lock (_ledger.Gate)
        {
            _ledger.CollectRelatedItemsLocked(changedItemId, targets);
        }
    }

    private static JsonObject ToolOk(JsonObject payload) => CollabToolResult.Ok(payload);

    private static string SourceSnapshotError(string kind, string message, string? partialWorktreeCleanup = null)
    {
        var error = new JsonObject { ["error"] = kind, ["message"] = message };
        if (partialWorktreeCleanup is not null) error["partial_worktree_cleanup"] = partialWorktreeCleanup;
        return error.ToJsonString();
    }

    private static JsonObject ToolError(string message) => CollabToolResult.Error(message);

    private static AgentSurface? SurfaceOf(string? surface) => surface switch
    {
        ItemSurfaces.Gui => AgentSurface.Gui,
        ItemSurfaces.Terminal => AgentSurface.Terminal,
        _ => null,
    };

    internal static CollabIsolationMode? ParseIsolation(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "shared" => CollabIsolationMode.Shared,
        "worktree" => CollabIsolationMode.Worktree,
        "read_only" or "readonly" or "plan" => CollabIsolationMode.ReadOnly,
        _ => null,
    };

    public static string IsolationToKey(CollabIsolationMode mode) => mode switch
    {
        CollabIsolationMode.Worktree => "worktree",
        CollabIsolationMode.ReadOnly => "read_only",
        _ => "shared",
    };

    private static AgentSurface? ParseSurface(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "gui" or "acp" => AgentSurface.Gui,
        "terminal" or "cli" => AgentSurface.Terminal,
        _ => null,
    };

    /// <summary>
    /// Checks the final configuration directory an explicit account selection would launch with on the resolved
    /// surface. The launch builders apply the account environment first, then feature, profile and per-tab overrides;
    /// the ACP builder applies the definition's ACP environment last. Only the last value of the account variable
    /// decides the directory. Values are resolved against the child working directory and keys follow the platform's
    /// environment comparison. An empty result means the requested account is the effective identity.
    /// </summary>
    private string? ColdLaunchAccountConflict(
        AgentDefinition definition,
        AgentProfile profile,
        AgentAccountRecord account,
        AgentLaunchOptions? launch,
        Project project,
        AgentSurface surface,
        string workingDirectory,
        bool relativeWorkingDirectoryKnown,
        IReadOnlyDictionary<string, string>? inheritedEnvironment)
    {
        if (definition.Accounts is not { Mode: AccountModes.EnvDir, Env: { Length: > 0 } envName }
            || string.IsNullOrWhiteSpace(account.Directory))
        {
            return null;
        }

        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var resolved = _accounts!.Describe(definition, profile, project, launch);
        string? effective = null;
        var protectedKey = false;
        var homeEnvironment = new Dictionary<string, string>(comparer);

        void ApplyHome(IReadOnlyDictionary<string, string>? environment)
        {
            if (environment is null)
            {
                return;
            }
            foreach (var name in new[] { "HOME", "USERPROFILE" })
            {
                if (TryGetPlatformEnvironment(environment, name, comparer, out var value))
                {
                    homeEnvironment[name] = value;
                }
            }
        }

        void Apply(IReadOnlyDictionary<string, string>? environment)
        {
            if (environment is not null && TryGetPlatformEnvironment(environment, envName, comparer, out var value))
            {
                effective = value;
                protectedKey = true;
            }
        }

        // The ACP resolver and the terminal planner both start from the inherited login/shell environment; it is not
        // a protected layer, so an account-isolation unset removes it unless a later layer sets the variable.
        ApplyHome(inheritedEnvironment);
        if (inheritedEnvironment is not null
            && TryGetPlatformEnvironment(inheritedEnvironment, envName, comparer, out var inheritedValue))
        {
            effective = inheritedValue;
        }
        ApplyHome(definition.Capabilities.BaseEnv);
        Apply(definition.Capabilities.BaseEnv);
        ApplyHome(resolved.Environment);
        Apply(resolved.Environment);
        var accountKeyUnset = resolved.UnsetEnvironment?.Any(name => comparer.Equals(name, envName)) == true;

        if (surface == AgentSurface.Terminal)
        {
            var permissionEnvironment = TerminalPermissionEnvironment(definition, profile, launch);
            ApplyHome(permissionEnvironment);
            Apply(permissionEnvironment);
        }
        ApplyHome(FeatureEnvironment(definition.Capabilities.Features, profile, "HOME", comparer));
        ApplyHome(FeatureEnvironment(definition.Capabilities.Features, profile, "USERPROFILE", comparer));
        Apply(FeatureEnvironment(definition.Capabilities.Features, profile, envName, comparer));
        ApplyHome(profile.Env);
        Apply(profile.Env);
        ApplyHome(launch?.Env);
        Apply(launch?.Env);
        if (surface == AgentSurface.Gui)
        {
            ApplyHome(definition.Acp?.Env);
            Apply(definition.Acp?.Env);
        }

        if (account.IsDefaultOrigin)
        {
            // An explicit default selection keeps CLAUDE_CONFIG_DIR absent; what remains is the home directory the
            // child will read ~/.claude.json from. A profile/launch HOME override selects a different account identity.
            var expectedHome = AgentLaunchEnvironment.HomeOfDirectory(account.Directory);
            var effectiveHome = AgentLaunchEnvironment.EffectiveHome(homeEnvironment);
            if (expectedHome is not null
                && (effectiveHome is null || !LaunchPathIdentity.Same(effectiveHome, expectedHome, workingDirectory)))
            {
                return $"The launch configures a different home directory than the default account's authentication home; account '{account.Id}' cannot be guaranteed. Clear the HOME/USERPROFILE override or select the matching account.";
            }
            return null;
        }

        // The ACP resolver strips account-isolation unsets after all overrides; the terminal compiler keeps a
        // variable that any layer already set.
        if (accountKeyUnset && !protectedKey)
        {
            effective = null;
        }

        if (effective is null)
        {
            return $"The launch for account '{account.Id}' would leave '{envName}' unset; the requested account cannot be guaranteed. Clear the launch override or select the matching account.";
        }
        if (string.IsNullOrWhiteSpace(effective))
        {
            return $"The launch would select a blank configuration directory ('{envName}') for account '{account.Id}'; the requested account cannot be guaranteed. Clear the launch override or select the matching account.";
        }
        if (!relativeWorkingDirectoryKnown && !Path.IsPathFullyQualified(effective))
        {
            return $"The launch would resolve a relative configuration directory ('{envName}') in a worktree that does not exist yet; account '{account.Id}' cannot be guaranteed before creation. Use the account's absolute directory or a shared launch.";
        }
        if (!LaunchPathIdentity.Same(effective, account.Directory, workingDirectory))
        {
            return $"The launch would select a different configuration directory ('{envName}') than account '{account.Id}'; the requested account cannot be guaranteed. Clear the launch override or select the matching account.";
        }
        return null;
    }

    /// <summary>The permission-mode environment the terminal compiler applies before feature and profile values.</summary>
    private IReadOnlyDictionary<string, string>? TerminalPermissionEnvironment(
        AgentDefinition definition,
        AgentProfile profile,
        AgentLaunchOptions? launch)
    {
        var capability = definition.Capabilities.Permission;
        if (capability is null)
        {
            return null;
        }
        var wanted = string.IsNullOrEmpty(profile.Permission)
            ? _settings.Current.Agents.DefaultPermission
            : profile.Permission;
        var permission = !string.IsNullOrEmpty(wanted) && capability.Modes.ContainsKey(wanted)
            ? wanted
            : capability.Default;
        if (!string.IsNullOrEmpty(launch?.Permission) && capability.Modes.ContainsKey(launch.Permission))
        {
            permission = launch.Permission;
        }
        return permission is not null && capability.Modes.TryGetValue(permission, out var spec) ? spec.Env : null;
    }

    private static IReadOnlyDictionary<string, string>? FeatureEnvironment(
        IReadOnlyList<AgentFeature> features,
        AgentProfile profile,
        string envName,
        StringComparer comparer)
    {
        Dictionary<string, string>? environment = null;
        foreach (var feature in features)
        {
            if (string.IsNullOrEmpty(feature.Env)
                || !comparer.Equals(feature.Env, envName)
                || !AgentLaunchEnvironment.TryGetFeatureValue(feature, profile, out var value))
            {
                continue;
            }
            (environment ??= new(StringComparer.Ordinal))[feature.Env] = value;
        }
        return environment;
    }

    private static bool TryGetPlatformEnvironment(
        IReadOnlyDictionary<string, string> environment,
        string name,
        StringComparer comparer,
        out string value)
    {
        if (environment.TryGetValue(name, out value!))
        {
            return true;
        }
        if (!ReferenceEquals(comparer, StringComparer.Ordinal))
        {
            foreach (var (key, candidate) in environment)
            {
                if (comparer.Equals(key, name))
                {
                    value = candidate;
                    return true;
                }
            }
        }
        return false;
    }

    private string? EffectiveAccountId(
        AgentDefinition definition,
        AgentProfile profile,
        Project project,
        AgentLaunchOptions? launch)
    {
        if (_backends is not null)
        {
            return _backends.ResolveEffectiveAccountId(definition, profile, project, launch);
        }
        if (AgentBackendRefs.TryParseAccount(launch?.BackendRef, out var backendAccount)
            && (_accounts?.GetAccounts(definition).Any(a => string.Equals(a.Id, backendAccount, StringComparison.OrdinalIgnoreCase)) ?? false))
        {
            return backendAccount;
        }
        return launch?.AccountId;
    }

    private static bool AccountIdsEqual(string? effective, string requested) =>
        string.Equals(effective, requested, StringComparison.OrdinalIgnoreCase);

    private static string BackendAccountConflict(string requested, string? effective) =>
        effective is null
            ? $"The saved launch backend selects a provider or tunnel, not account '{requested}'; the requested account cannot be guaranteed. Select the matching backend or a new session."
            : $"The saved launch backend selects account '{effective}', not '{requested}'; the requested account cannot be guaranteed. Select the matching account or a new session.";

    private static AgentLaunchOptions WithAccountId(AgentLaunchOptions? source, string? accountId) => new()
    {
        Model = source?.Model,
        Effort = source?.Effort,
        ModelPinned = source?.ModelPinned == true,
        EffortPinned = source?.EffortPinned == true,
        BackendPinned = source?.BackendPinned == true,
        Fast = source?.Fast,
        Permission = source?.Permission,
        AccountId = accountId,
        BackendRef = source?.BackendRef,
        Surface = source?.Surface,
        Prompt = source?.Prompt,
        CollabThreadId = source?.CollabThreadId,
        CollabTaskId = source?.CollabTaskId,
        CollabDeliveryId = source?.CollabDeliveryId,
        Resume = source?.Resume ?? false,
        SessionId = source?.SessionId,
        Env = source?.Env,
        TunnelProvider = source?.TunnelProvider,
        TunnelLoopbackBaseUrl = source?.TunnelLoopbackBaseUrl,
    };

    private string? CachedGuiWorkingDirectory(ProjectItem item)
    {
        var registry = _tabRegistryFactory?.Invoke();
        if (registry is null)
        {
            return null;
        }
        foreach (var model in registry.GetOpenAgentGuis())
        {
            if (string.Equals(model.Item.Id, item.Id, StringComparison.Ordinal))
            {
                return model.WorkingDirectory;
            }
        }
        return null;
    }

    private async Task<IReadOnlyDictionary<string, string>?> InheritedLaunchEnvironmentAsync(
        AgentSurface surface,
        CancellationToken cancellationToken)
    {
        if (surface == AgentSurface.Gui && _acpLaunchResolver is not null)
        {
            return await _acpLaunchResolver.GetLoginEnvironmentAsync(cancellationToken).ConfigureAwait(false);
        }
        if (surface == AgentSurface.Terminal && _terminalEnvironment is not null)
        {
            return _terminalEnvironment.Build();
        }
        return null;
    }

    private string? StoppedTerminalBridgeConflict(Project project, ProjectItem item, AgentDefinition definition)
    {
        // The terminal bridge setting is local to this computer. A session on another host is delivered by that
        // host's own bridge, so this setting must not reject direct reuse of it.
        if (ExecutionTargets.For(project, item).IsRemote)
        {
            return null;
        }
        if (_settings.Current.Agents.Collab.EnableTerminalBridge)
        {
            return null;
        }
        var surface = Workspace.AgentTabSurface.Resolve(
            project,
            item,
            definition,
            CanUseSandboxGui(project, item));
        if (surface != AgentSurface.Terminal || IsSessionRunning(item))
        {
            return null;
        }
        return $"Agent '{definition.Name}' resolves to Terminal mode, but Terminal CLI collaboration bridge is disabled in settings.";
    }

    private bool CanUseSandboxGui(Project project, ProjectItem item) =>
        CanUseSandboxGui(project, item.WorkspaceId);

    private bool CanUseSandboxGui(Project project, string? workspaceId)
    {
        if (_sandboxes is null)
        {
            return true;
        }
        var workspace = !string.IsNullOrEmpty(workspaceId)
            ? project.Workspaces.FirstOrDefault(w => w.Id == workspaceId)
            : null;
        return !_sandboxes.IsSandboxed(project, workspace) || _sandboxes.SupportsAcpStdio(project, workspace);
    }

    /// <summary>
    /// Verifies that an existing target's actual surface, backend and config directory match the account a receipt
    /// would name. Shared by direct routing and named deduplication so both re-check the child they touch.
    /// </summary>
    private async Task<string?> ValidateExistingTargetAccountAsync(
        ProjectItem item,
        AgentAccountRecord requested,
        CancellationToken cancellationToken)
    {
        if (item.AgentId is not { } agentId || _catalog.Find(agentId) is not { } definition)
        {
            return "Account selection is unavailable for this existing session.";
        }
        var currentAccountId = item.Launch?.AccountId;
        if (string.IsNullOrWhiteSpace(currentAccountId))
        {
            // A null launch account is the user's default, but it does not record which account that was.
            return $"Session '{item.Id}' started without an explicit account; its running identity cannot be verified. Delegate a new session to select an account.";
        }
        if (!string.Equals(currentAccountId, requested.Id, StringComparison.OrdinalIgnoreCase))
        {
            return $"This session already uses account '{currentAccountId}'; a running session keeps its identity. Delegate a new session to use '{requested.Id}'.";
        }
        var project = _index.FindProjectOf(item.Id);
        if (project is null)
        {
            return "Session project could not be resolved.";
        }
        var profile = _settings.Current.Agents.ProfileOf(definition.Id);
        if (!IsSessionRunning(item))
        {
            var effectiveAccountId = EffectiveAccountId(definition, profile, project, item.Launch);
            if (!AccountIdsEqual(effectiveAccountId, requested.Id))
            {
                return BackendAccountConflict(requested.Id, effectiveAccountId);
            }
            var surface = Workspace.AgentTabSurface.Resolve(
                project,
                item,
                definition,
                CanUseSandboxGui(project, item));
            var workingDirectory = surface == AgentSurface.Gui
                ? CachedGuiWorkingDirectory(item)
                    ?? AgentLaunchPaths.EffectiveWorkingDirectory(project, item)
                : AgentLaunchPaths.EffectiveWorkingDirectory(project, item);
            var inheritedEnvironment = requested.IsDefaultOrigin
                ? await InheritedLaunchEnvironmentAsync(surface, cancellationToken).ConfigureAwait(false)
                : null;
            var conflict = ColdLaunchAccountConflict(
                definition,
                profile,
                requested,
                WithAccountId(item.Launch, effectiveAccountId),
                project,
                surface,
                workingDirectory,
                relativeWorkingDirectoryKnown: true,
                inheritedEnvironment);
            if (conflict is not null)
            {
                return conflict;
            }
            if (definition.Accounts is { Mode: AccountModes.GlobalKeyring })
            {
                var active = _accounts!.GetActiveGlobalAccountId(definition.Id);
                if (!string.Equals(active, requested.Id, StringComparison.OrdinalIgnoreCase))
                {
                    return $"Session '{item.Id}' is stopped with saved account '{requested.Id}', but the active machine-wide keychain account for '{definition.Name}' is '{active ?? "none"}'. Switch it in Settings before waking this session.";
                }
            }
            return null;
        }
        if (definition.Accounts is null)
        {
            return null;
        }
        // GlobalKeyring sessions carry account identity and backend in their evidence too: a running child launched
        // through a managed provider or tunnel must not be accepted as the requested keychain account.
        var envName = definition.Accounts is { Mode: AccountModes.EnvDir, Env: { Length: > 0 } variable }
            ? variable
            : null;
        return WarmLaunchAccountConflict(item, requested, envName);
    }

    private string? WarmLaunchAccountConflict(ProjectItem item, AgentAccountRecord account, string? envName)
    {
        var evidence = LaunchedEvidence(item, envName ?? account.Directory ?? "");
        if (evidence is null)
        {
            return $"Session '{item.Id}' is running, but its launch evidence is unavailable; account '{account.Id}' cannot be verified. Delegate a new session to use that account.";
        }
        var evidenceAccountId = evidence.AccountId;
        if (!string.IsNullOrWhiteSpace(evidence.BackendRef)
            && !AgentBackendRefs.TryParseAccount(evidence.BackendRef, out _))
        {
            return $"Session '{item.Id}' was launched through a non-account backend; account '{account.Id}' cannot be verified. Delegate a new session to use that account.";
        }
        if (evidenceAccountId is null && AgentBackendRefs.TryParseAccount(evidence.BackendRef, out var backendAccount))
        {
            evidenceAccountId = backendAccount;
        }
        if (!string.IsNullOrWhiteSpace(evidenceAccountId)
            && !string.Equals(evidenceAccountId, account.Id, StringComparison.OrdinalIgnoreCase))
        {
            return BackendAccountConflict(account.Id, evidenceAccountId);
        }
        if (envName is null && string.IsNullOrWhiteSpace(evidenceAccountId) && string.IsNullOrWhiteSpace(evidence.BackendRef))
        {
            return $"Session '{item.Id}' is running without a recorded account identity; account '{account.Id}' cannot be verified. Delegate a new session to use that account.";
        }
        if (envName is not null && account.IsDefaultOrigin)
        {
            var expectedHome = AgentLaunchEnvironment.HomeOfDirectory(account.Directory);
            if (evidence.AccountEnvironmentPresent)
            {
                return $"Session '{item.Id}' is running with '{envName}' set, which redirects Claude's default authentication file; account '{account.Id}' cannot be verified. Delegate a new session to use that account.";
            }
            if (string.IsNullOrWhiteSpace(evidence.Home)
                || (expectedHome is not null && !LaunchPathIdentity.Same(
                    evidence.Home,
                    expectedHome,
                    evidence.WorkingDirectory ?? Environment.CurrentDirectory)))
            {
                return $"Session '{item.Id}' is running with a home directory that does not belong to default account '{account.Id}'; the running account cannot be verified. Delegate a new session to use that account.";
            }
        }
        if (envName is null || string.IsNullOrWhiteSpace(account.Directory))
        {
            return null;
        }
        if (string.IsNullOrWhiteSpace(evidence.AccountDirectory))
        {
            return evidence.AccountDirectory is null
                ? $"Session '{item.Id}' was launched with a different configuration directory than account '{account.Id}'; the running account cannot be verified. Delegate a new session to use that account."
                : $"Session '{item.Id}' was launched with a blank configuration directory; account '{account.Id}' cannot be verified. Delegate a new session to use that account.";
        }
        if (string.IsNullOrWhiteSpace(evidence.WorkingDirectory) && !Path.IsPathFullyQualified(evidence.AccountDirectory))
        {
            return $"Session '{item.Id}' was launched with a relative configuration directory and no recorded working directory; account '{account.Id}' cannot be verified. Delegate a new session to use that account.";
        }
        if (!LaunchPathIdentity.Same(
                evidence.AccountDirectory,
                account.Directory,
                evidence.WorkingDirectory ?? Environment.CurrentDirectory))
        {
            return $"Session '{item.Id}' was launched with a different configuration directory than account '{account.Id}'; the running account cannot be verified. Delegate a new session to use that account.";
        }
        return null;
    }

    private sealed record LaunchEvidence(
        string? AccountDirectory,
        string? WorkingDirectory,
        string? AccountId,
        string? BackendRef,
        string? Home,
        bool AccountEnvironmentPresent);

    private LaunchEvidence? LaunchedEvidence(ProjectItem item, string envName)
    {
        // A live terminal owns the spec of its actual process, so it wins when the app also has a bus entry for the
        // item. Otherwise a connected GUI bridge carries the plan it started with.
        var terminal = _terminalSessions?.Find(item.Id);
        if (terminal is { IsRunning: true })
        {
            var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var configured = TryGetPlatformEnvironment(terminal.Spec.Environment, envName, comparer, out var configuredValue);
            var directory = terminal.Spec.AccountDirectory
                ?? (configured ? configuredValue : null);
            return new LaunchEvidence(
                directory,
                terminal.Spec.WorkingDirectory,
                terminal.Spec.AccountId,
                terminal.Spec.BackendRef,
                AgentLaunchEnvironment.EffectiveHome(terminal.Spec.Environment),
                configured);
        }
        if (_sessions.Find(item.Id) is not { IsConnected: true } bridge)
        {
            return null;
        }
        // One snapshot, so all the facts always describe the same connection/generation.
        var snapshot = bridge.LaunchedEvidence;
        return snapshot is not null
            ? new LaunchEvidence(
                snapshot.AccountDirectory,
                snapshot.WorkingDirectory,
                snapshot.AccountId,
                snapshot.BackendRef,
                snapshot.Home,
                snapshot.AccountEnvironmentPresent)
            : new LaunchEvidence(
                bridge.LaunchedAccountDirectory,
                bridge.LaunchedWorkingDirectory,
                bridge.LaunchedAccountId,
                bridge.LaunchedBackendRef,
                null,
                false);
    }

    /// <summary>
    /// A GUI bridge that is not connected and a terminal without a live connection are both stopped for the purpose
    /// of warming an existing tab; only a live session keeps its already-recorded identity without a new launch.
    /// </summary>
    private bool IsSessionRunning(ProjectItem item)
    {
        if (_sessions.Find(item.Id) is { IsConnected: true })
        {
            return true;
        }
        return _terminalSessions?.Find(item.Id)?.IsRunning == true;
    }

    /// <summary>
    /// Resolves a requested account id through the agent catalog and account service. Only non-secret metadata is used;
    /// a running session keeps the identity it started with.
    /// </summary>
    private (AgentAccountRecord? Account, string? Error) ResolveDelegationAccount(
        AgentDefinition definition,
        string? requestedId,
        string? currentAccountId = null)
    {
        if (string.IsNullOrWhiteSpace(requestedId)) return (null, null);
        if (definition.Accounts is null)
        {
            return (null, $"Agent '{definition.Name}' does not support account selection.");
        }
        if (_accounts is null)
        {
            return (null, "Account selection is unavailable on this computer.");
        }

        var available = _accounts.GetAccounts(definition);
        if (available.Count == 0)
        {
            return (null, $"Agent '{definition.Id}' has no configured accounts to select.");
        }
        var account = available.FirstOrDefault(a => string.Equals(a.Id, requestedId.Trim(), StringComparison.OrdinalIgnoreCase));
        if (account is null)
        {
            return (null, $"Unknown account '{requestedId}' for agent '{definition.Id}'. Known account ids: {string.Join(", ", available.Select(a => a.Id))}.");
        }
        if (!string.IsNullOrWhiteSpace(currentAccountId)
            && !string.Equals(currentAccountId, account.Id, StringComparison.OrdinalIgnoreCase))
        {
            return (null, $"This session already uses account '{currentAccountId}'; a running session keeps its identity. Delegate a new session to use '{account.Id}'.");
        }
        return (account, null);
    }

    private static string TruncateTitle(string text, int max = 32)
    {
        var firstLine = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";
        return firstLine.Length <= max ? firstLine : firstLine[..max] + "…";
    }

    private static string TruncateBody(string text, int max) =>
        text.Length <= max ? text : text[..max] + "\n…(truncated)";

    private static string EscapeXml(string value) =>
        value.Replace("&", "&amp;", StringComparison.Ordinal)
             .Replace("\"", "&quot;", StringComparison.Ordinal)
             .Replace("<", "&lt;", StringComparison.Ordinal)
             .Replace(">", "&gt;", StringComparison.Ordinal);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _lifecycleCts.Cancel(); } catch (ObjectDisposedException) { }
        lock (_resumingRemoteTasks)
        {
            _subscribedRemoteHosts?.HostConnected -= OnRemoteHostConnected;
            _subscribedRemoteHosts = null;
        }
        _projects.Changed -= OnProjectsChanged;
        _activity?.Changed -= OnActivityChanged;
        _budgetGuard?.Tripped -= OnBudgetTripped;
        _ledger.TaskSettled -= OnTaskSettled;
        _ledger.PersistenceRecovered -= OnLedgerPersistenceRecovered;
        lock (_observerGate)
        {
            _itemObservers.Clear();
        }
        lock (_botSubscriptionGate)
        {
            _subscribedDelegationBots?.Changed -= OnDelegationBotsChanged;
            _subscribedDelegationBots = null;
        }
        _index.Dispose();
        _ledger.SignalWaiters();
        _ledger.Dispose();
        _sessions.Dispose();
        _lifecycleCts.Dispose();
        _sourceSnapshots?.Dispose();
    }
}
