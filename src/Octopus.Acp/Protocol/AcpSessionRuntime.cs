using System.Buffers;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.Acp.Client;
using Octopus.Acp.Dialects;
using Octopus.Acp.Transport;
using Octopus.Core.Agents;

namespace Octopus.Acp.Protocol;

/// <summary>Event emitted by <see cref="AcpSessionRuntime"/> as the agent streams updates or requests input.</summary>
public closed record AcpRuntimeEvent
{
    /// <summary>True when this content event replays prior conversation history (session/load or <c>_meta.isReplay</c>).</summary>
    public bool IsReplay { get; init; }
    /// <summary>ACP session id attached to the notification envelope, when present.</summary>
    public string? SessionId { get; init; }
}

/// <summary>A user prompt chunk; only emitted for replayed history (live prompts are rendered by the client itself).</summary>
public sealed record AcpUserMessageEvent(string Text, string? MessageId) : AcpRuntimeEvent;
public sealed record AcpUserImageEvent(AcpImageContent Image, string? MessageId) : AcpRuntimeEvent;
public sealed record AcpTextDeltaEvent(string Channel, string Text, string? MessageId) : AcpRuntimeEvent;
public sealed record AcpImageEvent(AcpImageContent Image, string? MessageId) : AcpRuntimeEvent;
public sealed record AcpAudioEvent(AcpAudioContent Audio, string? MessageId) : AcpRuntimeEvent;
public sealed record AcpToolCallEvent(AcpToolCallUpdate Update) : AcpRuntimeEvent
{
    public bool IsTerminalOutput { get; init; }
    /// <summary>True when produced by a patch <c>tool_call_update</c> frame rather than an initial <c>tool_call</c> creation.</summary>
    public bool IsToolCallUpdate { get; init; }
}
/// <summary>Root-session ACP v2 <c>state_update</c> arriving outside an owned <c>session/prompt</c> turn.</summary>
public sealed record AcpSessionStateEvent(string State, string? StopReason) : AcpRuntimeEvent;
public sealed record AcpAsyncTaskEvent(string Id, string? Name, string? Description, string? State, string? Summary) : AcpRuntimeEvent
{
    /// <summary>
    /// Sent only on <c>async_task_spawned</c>. <c>turn</c> marks a model turn the agent started with no prompt open
    /// (claude-agent-acp: a reply to a background task notification or a scheduled wakeup); its terminal state is the
    /// only end signal such a turn has.
    /// </summary>
    public string? TaskType { get; init; }

    internal static AcpAsyncTaskEvent? Parse(JsonElement update)
    {
        var id = AcpProtocolParser.TryStr(update, "asyncTaskId");
        if (string.IsNullOrWhiteSpace(id)) return null;
        return new(id, AcpProtocolParser.TryStr(update, "name"), AcpProtocolParser.TryStr(update, "description"),
            AcpProtocolParser.TryStr(update, "state"), AcpProtocolParser.TryStr(update, "summary"))
        {
            TaskType = AcpProtocolParser.TryStr(update, "taskType"),
        };
    }
}
public sealed record AcpPlanEvent(IReadOnlyList<AcpPlanEntry> Entries, string? Markdown = null) : AcpRuntimeEvent;
public sealed record AcpPlanRemovedEvent() : AcpRuntimeEvent;
public sealed record AcpUsageEvent(AcpContextUsage Usage) : AcpRuntimeEvent;
/// <summary>Cumulative token usage reported by an agent for the whole session (Devin <c>turn_stats</c>).</summary>
public sealed record AcpCumulativeUsageEvent(AcpUsage Usage) : AcpRuntimeEvent;
public sealed record AcpCommandsUpdatedEvent(IReadOnlyList<AcpAvailableCommand> Commands) : AcpRuntimeEvent;
public sealed record AcpModesUpdatedEvent(AcpSessionModeState Modes) : AcpRuntimeEvent;
public sealed record AcpConfigOptionsUpdatedEvent(IReadOnlyList<AcpSessionConfigOption> Options) : AcpRuntimeEvent;
public sealed record AcpModelsUpdatedEvent(AcpSessionModelState Models) : AcpRuntimeEvent;
public sealed record AcpTitleUpdatedEvent(string Title) : AcpRuntimeEvent;
public sealed record AcpSessionInfoUpdatedEvent(AcpSessionInfoUpdate Info) : AcpRuntimeEvent;
public sealed record AcpSessionNoticeEvent(AcpSessionNotice Notice) : AcpRuntimeEvent;
public sealed record AcpPromptSuggestionsUpdatedEvent(IReadOnlyList<string> Suggestions) : AcpRuntimeEvent
{
    public bool AfterV2Idle { get; init; }
    public bool AfterV1PromptResponse { get; init; }
    public bool AfterTurnSettled => AfterV2Idle || AfterV1PromptResponse;
}
public sealed record AcpElicitationCompletedEvent(string ElicitationId) : AcpRuntimeEvent;
public sealed record AcpCompactionEvent(AcpCompactionUpdate Update) : AcpRuntimeEvent;
public sealed record AcpCursorUpdatedEvent(AcpCursorUpdate Cursor) : AcpRuntimeEvent;
public sealed record AcpSubagentUpdatedEvent(AcpSubagentUpdate Update) : AcpRuntimeEvent;
public sealed record AcpSessionMessageEvent(AcpSessionMessageUpdate Message) : AcpRuntimeEvent;
/// <summary>Signals that a new <c>session/load</c> attempt is starting and any buffered replay events from a failed prior attempt (e.g. pre-auth replay) should be discarded.</summary>
public sealed record AcpReplayResetEvent() : AcpRuntimeEvent;
public sealed record AcpDiagnosticEvent(string Message) : AcpRuntimeEvent;
public sealed record AcpClosedEvent(Exception Reason) : AcpRuntimeEvent;

/// <summary>Options controlling an <see cref="AcpSessionRuntime"/> instance.</summary>
public sealed class AcpSessionRuntimeOptions
{
    public IAcpDialect Dialect { get; init; } = GenericAcpDialect.Instance;
    public AcpPermissionStrategy PermissionStrategy { get; init; } = AcpPermissionStrategy.ClientApproval;
    public int PreferredProtocolVersion { get; init; } = AcpProtocolConstants.DefaultPreferredProtocolVersion;
    public bool EnableFormElicitation { get; init; } = true;
    public bool EnableUrlElicitation { get; init; } = true;
    public bool EnablePromptSuggestions { get; init; } = true;
    public bool EnableClientFileSystem { get; init; }
    public bool EnableClientTerminal { get; init; }
    public bool EnableTerminalAuth { get; init; } = true;
    /// <summary>Opt-in wire-level JSON-RPC trace logging (also enabled when <c>OCTOPUS_ACP_WIRE_LOG=1</c>).</summary>
    public bool EnableWireLogging { get; init; }
    /// <summary>Optional sink for sanitized wire-log lines (in addition to <see cref="AcpDiagnosticEvent"/>).</summary>
    public Action<string>? OnWireLog { get; init; }
    public string? AgentVersion { get; init; }
    public TimeSpan InitializeTimeout { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan CancelDeliveryTimeout { get; init; } = TimeSpan.FromSeconds(5);
    public Func<CancellationToken, Task<string?>>? DescribeEofCloseAsync { get; init; }
    /// <summary>Retry delays when <c>session/load</c> fails because another client/process still holds an active writer lock.</summary>
    public IReadOnlyList<TimeSpan>? SessionBusyRetryDelays { get; init; }
    /// <summary>Maximum time a new prompt waits for a locally-aborted prior prompt's server response before sending anyway.</summary>
    public TimeSpan PriorPromptSettleTimeout { get; init; } = TimeSpan.FromSeconds(5);
    /// <summary>Retry delays when a prompt sent right after cancellation receives a spurious zero-output cancel or busy response.</summary>
    public IReadOnlyList<TimeSpan>? PostCancelRetryDelays { get; init; }
    public IReadOnlyDictionary<string, string> Environment { get; init; } = new Dictionary<string, string>();
    public IReadOnlyList<AcpMcpServerConfig> McpServers { get; init; } = [];
    public IAcpFileSystemHandler? FileSystemHandler { get; init; }
    public IAcpTerminalHandler? TerminalHandler { get; init; }
    public Func<string>? GetActivePermissionMode { get; init; }
    /// <summary>
    /// Predicate marking first-party tool calls (such as the host's own collaboration MCP server) that are approved
    /// without involving the user, whatever the active permission mode is. Plan approvals and requests the dialect
    /// flags as requiring manual approval are never auto-approved through it.
    /// </summary>
    public Func<AcpToolCallUpdate, bool>? AutoApproveToolCall { get; init; }
    public Func<AcpPermissionRequest, CancellationToken, Task<string?>>? OnPermissionRequest { get; init; }
    public Func<AcpQuestionRequest, CancellationToken, Task<IReadOnlyDictionary<string, IReadOnlyList<string>>?>>? OnQuestionRequest { get; init; }
    public Func<AcpQuestionRequest, CancellationToken, Task<AcpFormElicitationResponse>>? OnFormElicitationRequest { get; init; }
    public Func<AcpUrlElicitationRequest, CancellationToken, Task<AcpElicitationAction>>? OnUrlElicitationRequest { get; init; }
}

/// <summary>
/// Full ACP v1/v2-preview session runtime over a bidirectional <see cref="AcpJsonRpcPeer"/>.
/// Handles initialize, authenticate/logout, session/new|load|resume|list|fork|close|delete|archive,
/// prompt streaming, live mode/model/config changes, client fs/* and terminal/* callbacks,
/// and safe permission + form/URL elicitation callbacks.
/// </summary>
public sealed class AcpSessionRuntime : IAsyncDisposable
{
    private readonly AcpJsonRpcPeer _peer;
    private readonly AcpSessionRuntimeOptions _options;
    private AcpInitializeResult? _initialized;
    private AcpSessionStartResult? _started;
    private readonly object _stateRevisionGate = new();
    private long _modesAuthoritativeRevision;
    private readonly Dictionary<string, long> _configOptionAuthoritativeRevisions = new(StringComparer.OrdinalIgnoreCase);
    private long _modesSnapshotSeq;
    private long _configOptionsSnapshotSeq;
    private AcpSessionModeState? _modes;
    private List<AcpSessionConfigOption> _configOptions = [];
    private AcpSessionModelState? _models;
    private List<AcpAvailableCommand> _commands = [];
    private volatile bool _isLoadingHistory;
    private volatile string? _loadingSessionId;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _knownChildSessionIds = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _detachedSessionIds = new(StringComparer.Ordinal);
    private readonly object _terminalTrackingGate = new();
    private readonly Dictionary<string, AgentOwnedTerminalState> _agentOwnedTerminals = [];
    private readonly Dictionary<int, HashSet<string>> _turnTerminalIds = [];
    private readonly HashSet<int> _activeTurnEpochs = [];
    private readonly HashSet<int> _cancelledTurnEpochs = [];
    private readonly HashSet<string> _terminalCancelRequests = [];
    private readonly Dictionary<string, (string? Kind, string? Name)> _knownToolCalls = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _sessionInfoNoticeFingerprints = new(StringComparer.Ordinal);
    private int _nextTurnEpoch;
    private int _cancelScope;
    private Task? _previousPromptServerSettled;
    private long _lastCancelTimestamp;
    private CancellationTokenSource? _activeTurnCancelSignal;
    private V2PromptTurn? _v2PromptTurn;
    private long _v2PromptSeq;
    private long _v2IdleSeq;
    private string? _v2IdleSessionId;
    private long _v1PromptSeq;
    private long _v1SettledSeq;
    private string? _v1SettledSessionId;
    private readonly object _pullPromptSuggestionGate = new();
    private long _pullPromptSuggestionGeneration;
    private CancellationTokenSource? _pullPromptSuggestionCts;
    private bool _disposed;
    private readonly CancelDeliveryTracker _cancelDeliveryTracker;
    private int _activeTurnOutputCount;
    private volatile bool _suppressingPriorTurnEvents;

    private sealed class AgentOwnedTerminalState
    {
        public bool Cancellable { get; set; }
        public bool Exited { get; set; }
        public Decoder Utf8Decoder { get; } = Encoding.UTF8.GetDecoder();
    }

    private sealed class V2PromptTurn(string sessionId, long seq)
    {
        public string SessionId { get; } = sessionId;
        public long Seq { get; } = seq;
        public volatile bool Started;
        public int CancelSent;
        public Exception? DrainError { get; set; }
        public TaskCompletionSource<JsonElement?> Idle { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Settled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public AcpSessionRuntime(Stream input, Stream output, AcpSessionRuntimeOptions? options = null)
        : this(new AcpStreamTransport(input, output), options)
    {
    }

    public AcpSessionRuntime(IAcpTransport transport, AcpSessionRuntimeOptions? options = null)
    {
        _options = options ?? new AcpSessionRuntimeOptions();
        _cancelDeliveryTracker = new CancelDeliveryTracker(_options.CancelDeliveryTimeout);
        var wireEnabled = _options.EnableWireLogging || IsWireLoggingEnvEnabled();
        var wireFile = wireEnabled ? Environment.GetEnvironmentVariable("OCTOPUS_ACP_WIRE_LOG_FILE") : null;
        _peer = new AcpJsonRpcPeer(transport, new AcpPeerHandlers
        {
            OnRequest = HandleIncomingRequestAsync,
            OnNotification = HandleNotification,
            // Close the replay window in read order so updates after the session/load or session/resume reply are treated as live.
            OnResponse = method =>
            {
                if (method is "session/load" or "session/resume") _isLoadingHistory = false;
                if (method == "session/prompt")
                {
                    if (Volatile.Read(ref _v2PromptTurn) is { } turn)
                    {
                        turn.Started = true;
                    }
                    else if (_initialized?.UsesV2WireFormat != true)
                    {
                        Volatile.Write(ref _v1SettledSessionId, _started?.SessionId);
                        Volatile.Write(ref _v1SettledSeq, Volatile.Read(ref _v1PromptSeq));
                    }
                }
            },
            OnOtherLine = HandleNonJsonStdoutLine,
            OnDiagnostic = msg => Emit(new AcpDiagnosticEvent(msg)),
            OnWireTrace = wireEnabled
                ? (direction, json) => EmitWireTrace(direction, json, wireFile)
                : null,
            OnClose = err =>
            {
                Volatile.Read(ref _v2PromptTurn)?.Idle.TrySetResult(null);
                Volatile.Write(ref _v1SettledSessionId, null);
                Volatile.Write(ref _v1SettledSeq, 0);
                CancelPendingPullPromptSuggestion();
                _cancelDeliveryTracker.CancelPending();
                Emit(new AcpClosedEvent(err));
            },
            DescribeEofCloseAsync = _options.DescribeEofCloseAsync,
        });
        _cancelDeliveryTracker.Expired += error =>
        {
            try { _peer.Close(error); }
            catch { }
        };
    }

    public event Action<AcpRuntimeEvent>? EventReceived;

    public bool IsClosed => _peer.IsClosed;
    public Exception? ClosedError => _peer.ClosedError;
    internal bool IsClosingOrClosed => _peer.IsClosed || _peer.HasObservedEof;
    public AcpInitializeResult? Initialized => _initialized;
    public string? SessionId => _started?.SessionId;
    public IReadOnlyList<AcpMcpAttachmentStatus> McpAttachments => _started?.McpAttachments ?? [];
    public AcpSessionModeState? Modes => _modes;
    public IReadOnlyList<AcpSessionConfigOption> ConfigOptions => _configOptions;
    public AcpSessionModelState? Models => _models;
    public IReadOnlyList<AcpAvailableCommand> AvailableCommands => _commands;
    public IAcpDialect Dialect => _options.Dialect;

    public void Start() => _peer.Start();

    public async Task<AcpInitializeResult> InitializeAsync(CancellationToken cancellationToken = default)
    {
        _peer.Start();
        if (_initialized is not null) return _initialized;

        var fsEnabled = _options.EnableClientFileSystem && _options.FileSystemHandler is not null;
        var termEnabled = _options.EnableClientTerminal && _options.TerminalHandler is not null;

        var clientCaps = new JsonObject
        {
            ["fs"] = new JsonObject { ["readTextFile"] = fsEnabled, ["writeTextFile"] = fsEnabled },
            ["terminal"] = termEnabled,
        };

        var elicitCaps = new JsonObject();
        if (_options.EnableFormElicitation && _options.Dialect.AdvertiseFormElicitation)
        {
            elicitCaps["form"] = new JsonObject();
        }
        if (_options.EnableUrlElicitation)
        {
            elicitCaps["url"] = new JsonObject();
        }
        if (elicitCaps.Count > 0)
        {
            clientCaps["elicitation"] = elicitCaps;
        }
        if (_options.EnableTerminalAuth)
        {
            clientCaps["auth"] = new JsonObject { ["terminal"] = true };
        }
        var clientInfo = _options.Dialect.OverrideClientInfo(_options.AgentVersion)
            ?? new AcpImplementation { Name = "octopus", Title = "Octopus", Version = "1.0.0" };

        var requestedVersion = Math.Clamp(
            _options.PreferredProtocolVersion,
            AcpProtocolConstants.MinSupportedVersion,
            AcpProtocolConstants.MaxSupportedVersion);

        JsonObject BuildInitializeRequest(int version)
        {
            var v2 = version >= 2 && _options.Dialect.UsesV2InitializeSchema;
            var capabilities = (JsonObject)clientCaps.DeepClone();
            if (v2)
            {
                capabilities.Remove("fs");
                capabilities.Remove("terminal");
                if (_options.EnableTerminalAuth)
                {
                    capabilities["auth"] = new JsonObject { ["terminal"] = new JsonObject() };
                }
            }
            if (_options.EnablePromptSuggestions && _options.Dialect.AdvertisePromptSuggestions)
            {
                var sessionCaps = capabilities["session"] as JsonObject ?? new JsonObject();
                sessionCaps["promptSuggestions"] = new JsonObject();
                capabilities["session"] = sessionCaps;
            }
            if (v2 && _options.Dialect.AdvertiseSessionNotices)
            {
                var sessionCaps = capabilities["session"] as JsonObject ?? new JsonObject();
                sessionCaps["notices"] = new JsonObject();
                capabilities["session"] = sessionCaps;
            }
            if (_options.Dialect.ExtraClientCapabilitiesMeta is { Count: > 0 } extraMeta)
            {
                var metaObj = new JsonObject();
                foreach (var (k, v) in extraMeta)
                {
                    metaObj[k] = v.DeepClone();
                }
                capabilities["_meta"] = metaObj;
            }
            return new JsonObject
            {
                ["protocolVersion"] = version,
                [v2 ? "capabilities" : "clientCapabilities"] = capabilities,
                [v2 ? "info" : "clientInfo"] = new JsonObject
                {
                    ["name"] = clientInfo.Name,
                    ["title"] = clientInfo.Title ?? clientInfo.Name,
                    ["version"] = clientInfo.Version,
                },
            };
        }

        JsonElement raw;
        try
        {
            raw = await _peer.RequestAsync("initialize", BuildInitializeRequest(requestedVersion), _options.InitializeTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (AcpRpcException ex) when (
            requestedVersion > AcpProtocolConstants.MinSupportedVersion
            && !_peer.IsClosed
            && ex.Code != -32601
            && !_options.Dialect.IsAuthenticationRequired(ex))
        {
            Emit(new AcpDiagnosticEvent(
                $"ACP initialize with protocolVersion={requestedVersion} failed ({ex.Code}: {ex.Message}); retrying with protocolVersion={AcpProtocolConstants.MinSupportedVersion}."));
            raw = await _peer.RequestAsync("initialize", BuildInitializeRequest(AcpProtocolConstants.MinSupportedVersion), _options.InitializeTimeout, cancellationToken).ConfigureAwait(false);
        }

        var parsed = AcpProtocolParser.ParseInitialize(raw);
        if (parsed.ProtocolVersion < AcpProtocolConstants.MinSupportedVersion
            || parsed.ProtocolVersion > AcpProtocolConstants.MaxSupportedVersion)
        {
            var err = new AcpRpcException(-32602, $"Unsupported ACP protocol version: {parsed.ProtocolVersion}");
            _peer.Close(err);
            throw err;
        }
        _initialized = parsed;
        return parsed;
    }

    public async Task<AcpSessionStartResult> StartSessionAsync(
        string workingDirectory,
        IReadOnlyList<string>? additionalDirectories = null,
        string? resumeSessionId = null,
        CancellationToken cancellationToken = default)
    {
        var init = await InitializeAsync(cancellationToken).ConfigureAwait(false);
        var (mcpServers, initialMcpReport) = AcpProtocolParser.SerializeMcpServersWithReport(
            _options.McpServers,
            init.AgentCapabilities.McpCapabilities,
            init.ProtocolVersion);

        async Task<AcpSessionStartResult> OpenAsync()
        {
            var baseParams = new JsonObject
            {
                ["cwd"] = workingDirectory,
                ["mcpServers"] = mcpServers.DeepClone(),
            };
            if (additionalDirectories is { Count: > 0 } && init.AgentCapabilities.SessionCapabilities.SupportsAdditionalDirectories)
            {
                var dirs = new JsonArray();
                foreach (var d in additionalDirectories) dirs.Add((JsonNode)JsonValue.Create(d));
                baseParams["additionalDirectories"] = dirs;
            }

            string? resumeFallbackReason = null;
            var currentMcpServers = mcpServers;
            Dictionary<string, string> droppedMcpReasons = [with(StringComparer.OrdinalIgnoreCase)];
            if (!string.IsNullOrWhiteSpace(resumeSessionId))
            {
                var tryResumeAfterLoad = true;
                if (init.AgentCapabilities.LoadSession)
                {
                    var retryDelays = _options.SessionBusyRetryDelays ?? DefaultSessionBusyRetryDelays;
                    var attempt = 0;
                    while (true)
                    {
                        var loadParams = (JsonObject)baseParams.DeepClone();
                        loadParams["sessionId"] = resumeSessionId;
                        Emit(new AcpReplayResetEvent { IsReplay = true, SessionId = resumeSessionId });
                        _loadingSessionId = resumeSessionId;
                        _isLoadingHistory = true;
                        try
                        {
                            var loaded = await _peer.RequestAsync("session/load", loadParams, TimeSpan.FromSeconds(60), cancellationToken).ConfigureAwait(false);
                            var loadedResult = AcpProtocolParser.ParseSessionStart("load", resumeSessionId, loaded, _options.Dialect);
                            loadedResult.McpAttachments = BuildFinalMcpReport(initialMcpReport, currentMcpServers, droppedMcpReasons);
                            return loadedResult;
                        }
                        catch (AcpRpcException ex) when (!_options.Dialect.IsAuthenticationRequired(ex))
                        {
                            if (TryPrepareMcpFallback(currentMcpServers, ex, "session/load", droppedMcpReasons, out var fallbackServers))
                            {
                                currentMcpServers = fallbackServers;
                                baseParams["mcpServers"] = currentMcpServers.DeepClone();
                                continue;
                            }
                            if (IsSessionBusyError(ex))
                            {
                                if (attempt < retryDelays.Count && !_peer.IsClosed)
                                {
                                    var delay = retryDelays[attempt++];
                                    Emit(new AcpDiagnosticEvent(
                                        $"session/load reported active writer for '{resumeSessionId}'; retrying ({attempt}/{retryDelays.Count})..."));
                                    if (delay > TimeSpan.Zero)
                                    {
                                        await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                                    }
                                    continue;
                                }
                                throw EnrichRpcError(ex);
                            }
                            if (IsNonFallbackLoadError(ex))
                            {
                                var nonFallback = EnrichRpcError(ex);
                                Emit(new AcpDiagnosticEvent($"session/load failed for '{resumeSessionId}' (code {nonFallback.Code}): {nonFallback.Message}"));
                                throw nonFallback;
                            }

                            var detail = ExtractDetailedErrorMessage(ex);
                            if (_peer.IsClosed)
                            {
                                var closedRpc = EnrichRpcError(ex);
                                Emit(new AcpDiagnosticEvent($"session/load failed for '{resumeSessionId}' (code {closedRpc.Code}: {detail}) and peer closed; cannot fall back to session/new."));
                                throw closedRpc;
                            }

                            var isStaleSession = IsSessionNotFoundError(ex);
                            resumeFallbackReason = detail;
                            Emit(new AcpDiagnosticEvent(
                                isStaleSession
                                    ? $"session/load reported stale/missing session '{resumeSessionId}' (code {ex.Code}: {detail}); falling back to fresh session/new."
                                    : $"session/load failed for '{resumeSessionId}' (code {ex.Code}: {detail}); falling back."));
                            // Only try session/resume when the agent rejected the method itself; a missing/stale session id
                            // would fail session/resume as well and should start fresh via session/new.
                            tryResumeAfterLoad = ex.Code == -32601 && !isStaleSession;
                            break;
                        }
                        finally
                        {
                            _isLoadingHistory = false;
                            _loadingSessionId = null;
                        }
                    }
                }
                if (tryResumeAfterLoad && init.AgentCapabilities.SessionCapabilities.SupportsResume)
                {
                    var retryDelays = _options.SessionBusyRetryDelays ?? DefaultSessionBusyRetryDelays;
                    var attempt = 0;
                    while (true)
                    {
                        var resumeParams = (JsonObject)baseParams.DeepClone();
                        resumeParams["sessionId"] = resumeSessionId;
                        if (init.UsesV2WireFormat)
                        {
                            resumeParams["replayFrom"] = new JsonObject { ["type"] = "start" };
                            Emit(new AcpReplayResetEvent { IsReplay = true, SessionId = resumeSessionId });
                            _loadingSessionId = resumeSessionId;
                            _isLoadingHistory = true;
                        }
                        try
                        {
                            var resumed = await _peer.RequestAsync("session/resume", resumeParams, TimeSpan.FromSeconds(60), cancellationToken).ConfigureAwait(false);
                            var resumedResult = AcpProtocolParser.ParseSessionStart("resume", resumeSessionId, resumed, _options.Dialect);
                            resumedResult.McpAttachments = BuildFinalMcpReport(initialMcpReport, currentMcpServers, droppedMcpReasons);
                            return resumedResult;
                        }
                        catch (AcpRpcException ex) when (!_options.Dialect.IsAuthenticationRequired(ex))
                        {
                            if (TryPrepareMcpFallback(currentMcpServers, ex, "session/resume", droppedMcpReasons, out var fallbackServers))
                            {
                                currentMcpServers = fallbackServers;
                                baseParams["mcpServers"] = currentMcpServers.DeepClone();
                                continue;
                            }
                            if (IsSessionBusyError(ex))
                            {
                                if (attempt < retryDelays.Count && !_peer.IsClosed)
                                {
                                    var delay = retryDelays[attempt++];
                                    Emit(new AcpDiagnosticEvent(
                                        $"session/resume reported active writer for '{resumeSessionId}'; retrying ({attempt}/{retryDelays.Count})..."));
                                    if (delay > TimeSpan.Zero)
                                    {
                                        await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                                    }
                                    continue;
                                }
                                var enrichedBusy = EnrichRpcError(ex);
                                Emit(new AcpDiagnosticEvent($"session/resume failed for '{resumeSessionId}' (code {enrichedBusy.Code}): {enrichedBusy.Message}"));
                                throw enrichedBusy;
                            }
                            if (IsNonFallbackLoadError(ex) || _peer.IsClosed)
                            {
                                var enrichedResume = EnrichRpcError(ex);
                                Emit(new AcpDiagnosticEvent($"session/resume failed for '{resumeSessionId}' (code {enrichedResume.Code}): {enrichedResume.Message}"));
                                throw enrichedResume;
                            }
                            var detail = ExtractDetailedErrorMessage(ex);
                            resumeFallbackReason = detail;
                            Emit(new AcpDiagnosticEvent($"session/resume failed for '{resumeSessionId}' (code {ex.Code}: {detail}); falling back to session/new."));
                            break;
                        }
                        finally
                        {
                            _isLoadingHistory = false;
                            _loadingSessionId = null;
                        }
                    }
                }
            }

            JsonElement created;
            while (true)
            {
                try
                {
                    created = await _peer.RequestAsync("session/new", baseParams.DeepClone(), TimeSpan.FromSeconds(60), cancellationToken).ConfigureAwait(false);
                    break;
                }
                catch (AcpRpcException ex) when (!_options.Dialect.IsAuthenticationRequired(ex))
                {
                    if (TryPrepareMcpFallback(currentMcpServers, ex, "session/new", droppedMcpReasons, out var fallbackServers))
                    {
                        currentMcpServers = fallbackServers;
                        baseParams["mcpServers"] = currentMcpServers.DeepClone();
                        continue;
                    }

                    var enriched = EnrichRpcError(ex);
                    Emit(new AcpDiagnosticEvent($"session/new failed (code {enriched.Code}, mcpServers={currentMcpServers.Count}): {enriched.Message}"));
                    throw enriched;
                }
            }
            var startedNew = AcpProtocolParser.ParseSessionStart("new", null, created, _options.Dialect);
            startedNew.ResumeFallbackReason = resumeFallbackReason;
            startedNew.McpAttachments = BuildFinalMcpReport(initialMcpReport, currentMcpServers, droppedMcpReasons);
            return startedNew;
        }

        AcpSessionStartResult started;
        try
        {
            started = await OpenAsync().ConfigureAwait(false);
        }
        catch (AcpRpcException ex) when (_options.Dialect.IsAuthenticationRequired(ex))
        {
            var authId = _options.Dialect.SelectAuthMethod(init.AuthMethods, _options.Environment);
            if (string.IsNullOrEmpty(authId))
            {
                throw new AcpAuthRequiredException(ex.Message, init.AuthMethods, ex.ErrorData);
            }
            await AuthenticateAsync(authId, meta: null, cancellationToken).ConfigureAwait(false);
            started = await OpenAsync().ConfigureAwait(false);
        }

        ApplyStartedState(started);
        return started;
    }

    public async Task AuthenticateAsync(
        string methodId,
        IReadOnlyDictionary<string, string>? meta = null,
        CancellationToken cancellationToken = default)
    {
        var init = await InitializeAsync(cancellationToken).ConfigureAwait(false);
        var req = new JsonObject { ["methodId"] = methodId };
        if (meta is { Count: > 0 })
        {
            var metaObj = new JsonObject();
            foreach (var (k, v) in meta) metaObj[k] = v;
            req["_meta"] = metaObj;
        }
        await _peer.RequestAsync(init.UsesV2WireFormat ? "auth/login" : "authenticate", req, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
    }

    public async Task LogoutAsync(CancellationToken cancellationToken = default)
    {
        var init = await InitializeAsync(cancellationToken).ConfigureAwait(false);
        if (!init.AgentCapabilities.AuthCapabilities.Logout)
        {
            throw new AcpRpcException(-32601, "ACP agent does not advertise auth.logout capability.");
        }
        await _peer.RequestAsync("auth/logout", new JsonObject(), TimeSpan.FromSeconds(20), cancellationToken).ConfigureAwait(false);
    }

    public async Task<AcpSessionListResult> ListSessionsAsync(
        string? workingDirectory = null,
        string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        var init = await InitializeAsync(cancellationToken).ConfigureAwait(false);
        if (!init.AgentCapabilities.SessionCapabilities.SupportsList)
        {
            throw new AcpRpcException(-32601, "ACP agent does not advertise sessionCapabilities.list.");
        }
        var req = new JsonObject();
        if (!string.IsNullOrWhiteSpace(workingDirectory)) req["cwd"] = workingDirectory;
        if (!string.IsNullOrWhiteSpace(cursor)) req["cursor"] = cursor;
        var raw = await _peer.RequestAsync("session/list", req, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        return AcpProtocolParser.ParseSessionListResult(raw);
    }

    public async Task<AcpSessionStartResult> ForkSessionAsync(
        string? sessionId = null,
        string? workingDirectory = null,
        string? cursorId = null,
        CancellationToken cancellationToken = default)
    {
        var init = await InitializeAsync(cancellationToken).ConfigureAwait(false);
        if (!init.AgentCapabilities.SessionCapabilities.SupportsFork)
        {
            throw new AcpRpcException(-32601, "ACP agent does not advertise sessionCapabilities.fork.");
        }
        var sourceId = string.IsNullOrWhiteSpace(sessionId) ? RequireSessionId() : sessionId;
        var req = new JsonObject
        {
            ["sessionId"] = sourceId,
            ["mcpServers"] = AcpProtocolParser.SerializeMcpServers(_options.McpServers, init.AgentCapabilities.McpCapabilities, init.ProtocolVersion),
        };
        if (!string.IsNullOrWhiteSpace(workingDirectory)) req["cwd"] = workingDirectory;
        if (!string.IsNullOrWhiteSpace(cursorId)) req["cursorId"] = cursorId;

        var raw = await _peer.RequestAsync("session/fork", req, TimeSpan.FromSeconds(60), cancellationToken).ConfigureAwait(false);
        var forked = AcpProtocolParser.ParseSessionStart("fork", null, raw, _options.Dialect);

        // This runtime only owns its primary session; the caller loads the forked session in a separate
        // process/tab. Close the newly opened fork handle here so agents with single-writer session locks
        // (such as codex-acp) release the writer lock and do not leak an orphaned open session.
        if (!string.IsNullOrWhiteSpace(forked.SessionId)
            && !string.Equals(forked.SessionId, sourceId, StringComparison.Ordinal)
            && !string.Equals(forked.SessionId, _started?.SessionId, StringComparison.Ordinal))
        {
            _detachedSessionIds[forked.SessionId] = 0;
            _knownChildSessionIds.TryRemove(forked.SessionId, out _);
            if (init.AgentCapabilities.SessionCapabilities.SupportsClose)
            {
                try
                {
                    await CloseSessionAsync(forked.SessionId, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is AcpException or IOException or ObjectDisposedException)
                {
                    Emit(new AcpDiagnosticEvent(
                        $"session/close after session/fork failed for '{forked.SessionId}': {ex.Message}"));
                }
            }
        }

        return forked;
    }

    public async Task CloseSessionAsync(string? sessionId = null, CancellationToken cancellationToken = default)
    {
        var id = string.IsNullOrWhiteSpace(sessionId) ? _started?.SessionId : sessionId;
        if (string.IsNullOrWhiteSpace(id)) return;
        if (_initialized?.AgentCapabilities.SessionCapabilities.SupportsClose != true) return;

        await _peer.RequestAsync(
            "session/close",
            new JsonObject { ["sessionId"] = id },
            TimeSpan.FromSeconds(5),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        var init = await InitializeAsync(cancellationToken).ConfigureAwait(false);
        if (!init.AgentCapabilities.SessionCapabilities.SupportsDelete)
        {
            throw new AcpRpcException(-32601, "ACP agent does not advertise sessionCapabilities.delete.");
        }
        try
        {
            await _peer.RequestAsync(
                "session/delete",
                new JsonObject { ["sessionId"] = sessionId },
                TimeSpan.FromSeconds(20),
                cancellationToken).ConfigureAwait(false);
        }
        catch (AcpRpcException ex) when (ex.Code == -32002)
        {
            // Per ACP spec, -32002 (resource not found) on session/delete is idempotent success.
        }
    }

    public async Task ArchiveSessionAsync(string? sessionId = null, CancellationToken cancellationToken = default)
    {
        var init = await InitializeAsync(cancellationToken).ConfigureAwait(false);
        if (!init.AgentCapabilities.SessionCapabilities.SupportsArchive)
        {
            throw new AcpRpcException(-32601, "ACP agent does not advertise sessionCapabilities.archive.");
        }
        var id = string.IsNullOrWhiteSpace(sessionId) ? RequireSessionId() : sessionId;
        await _peer.RequestAsync(
            "session/archive",
            new JsonObject { ["sessionId"] = id },
            TimeSpan.FromSeconds(20),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<AcpPromptResult> PromptAsync(
        string text,
        IReadOnlyList<AcpPromptAttachment>? attachments = null,
        CancellationToken cancellationToken = default,
        Action? onPromptWritten = null)
    {
        var sessionId = RequireSessionId();
        var effectiveText = RewritePromptCommand(text);
        var promptCaps = _initialized?.AgentCapabilities.PromptCapabilities;
        var imageSupported = promptCaps?.Image == true;
        var audioSupported = promptCaps?.Audio == true;
        var embeddedSupported = promptCaps?.EmbeddedContext == true;
        var blocks = AcpProtocolParser.BuildPromptBlocks(
            effectiveText,
            attachments,
            _options.Dialect,
            imageSupported,
            audioSupported,
            embeddedSupported);

        using var turnCancelSignal = new CancellationTokenSource();
        using var combinedCancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, turnCancelSignal.Token);
        var (turnEpoch, priorServerSettled, hadRecentCancel) = BeginTurnTracking(turnCancelSignal);
        CancelPendingPullPromptSuggestion();
        var v2 = _initialized?.UsesV2WireFormat == true;
        var v2PromptSeq = v2 ? Interlocked.Increment(ref _v2PromptSeq) : 0;
        var v1PromptSeq = 0L;
        try
        {
            // If a previous locally-aborted prompt has not yet received its server reply, wait briefly
            // so we don't send an overlapping session/prompt while the agent is still unwinding Turn 1.
            if (priorServerSettled is { IsCompleted: false } && _options.PriorPromptSettleTimeout > TimeSpan.Zero)
            {
                Emit(new AcpDiagnosticEvent("Waiting for previous cancelled prompt to settle on ACP agent before sending next prompt."));
                _suppressingPriorTurnEvents = true;
                try
                {
                    await priorServerSettled.WaitAsync(_options.PriorPromptSettleTimeout, combinedCancel.Token).ConfigureAwait(false);
                    hadRecentCancel = true;
                }
                catch (TimeoutException)
                {
                    if (v2) throw new AcpException("Previous ACP v2 turn has not returned to idle.");
                    Emit(new AcpDiagnosticEvent("Previous cancelled prompt did not settle within timeout; proceeding with next prompt."));
                    hadRecentCancel = true;
                }
                catch (OperationCanceledException) when (turnCancelSignal.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    return new AcpPromptResult { StopReason = "cancelled" };
                }
                finally
                {
                    _suppressingPriorTurnEvents = false;
                }
            }

            var retryDelays = _options.PostCancelRetryDelays ?? DefaultPostCancelRetryDelays;
            var attempt = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var req = new JsonObject
                {
                    ["sessionId"] = sessionId,
                    ["prompt"] = blocks.DeepClone(),
                };
                Volatile.Write(ref _activeTurnOutputCount, 0);
                var written = attempt == 0 ? onPromptWritten : null;

                AcpPromptResult? parsed = null;
                AcpRpcException? rpcError = null;
                try
                {
                    if (v2)
                    {
                        var completion = SendV2PromptAsync(sessionId, req, written, v2PromptSeq);
                        try
                        {
                            parsed = await completion.WaitAsync(cancellationToken).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            _ = ObserveCancelledV2PromptAsync(completion);
                            try { await CancelAsync().ConfigureAwait(false); } catch (AcpConnectionClosedException) { }
                            throw;
                        }
                    }
                    else
                    {
                        v1PromptSeq = Interlocked.Increment(ref _v1PromptSeq);
                        var (responseTask, serverSettled) = _peer.SendRequestWithSettlement(
                            "session/prompt", req, timeout: null, cancellationToken, onWritten: written);
                        SetCurrentPromptServerSettled(serverSettled);
                        parsed = AcpProtocolParser.ParsePromptResult(await responseTask.ConfigureAwait(false));
                    }
                }
                catch (AcpAuthRequiredException)
                {
                    throw;
                }
                catch (AcpRpcException ex) when (_options.Dialect.IsAuthenticationRequired(ex))
                {
                    throw new AcpAuthRequiredException(ex.Message, _initialized?.AuthMethods, ex.ErrorData);
                }
                catch (AcpRpcException ex)
                {
                    rpcError = ex;
                }

                var sawOutput = Volatile.Read(ref _activeTurnOutputCount) > 0;
                var turnWasCancelled = cancellationToken.IsCancellationRequested
                    || turnCancelSignal.IsCancellationRequested
                    || IsTurnEpochCancelled(turnEpoch);

                var isSpuriousCancelled = parsed is { StopReason: "cancelled" } && !turnWasCancelled && !sawOutput;
                var isSpuriousCancelledRpc = rpcError is { Code: -32800 } && !turnWasCancelled && !sawOutput;
                var isPromptBusyRpc = rpcError is not null && !turnWasCancelled && !sawOutput && IsPromptBusyError(rpcError);

                if (!v2 && (isSpuriousCancelled || isSpuriousCancelledRpc || isPromptBusyRpc)
                    && hadRecentCancel)
                {
                    if (attempt < retryDelays.Count && !_peer.IsClosed)
                    {
                        Volatile.Write(ref _v1SettledSessionId, null);
                        Volatile.Write(ref _v1SettledSeq, 0);
                        var delay = retryDelays[attempt++];
                        var reason = parsed is not null
                            ? $"stopReason={parsed.StopReason}"
                            : $"{rpcError!.Code}: {rpcError.Message}";
                        Emit(new AcpDiagnosticEvent(
                            $"ACP prompt right after cancel returned transient {reason} with no output; retrying ({attempt}/{retryDelays.Count})..."));
                        if (delay > TimeSpan.Zero)
                        {
                            try
                            {
                                await Task.Delay(delay, combinedCancel.Token).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException) when (turnCancelSignal.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                            {
                                return new AcpPromptResult { StopReason = "cancelled" };
                            }
                        }
                        if (cancellationToken.IsCancellationRequested || turnCancelSignal.IsCancellationRequested || IsTurnEpochCancelled(turnEpoch))
                        {
                            return new AcpPromptResult { StopReason = "cancelled" };
                        }
                        continue;
                    }

                    if (isSpuriousCancelled || isSpuriousCancelledRpc)
                    {
                        throw rpcError is not null
                            ? new AcpException($"ACP agent cancelled the follow-up prompt right after interrupting the previous turn ({rpcError.Message}).", rpcError)
                            : new AcpException("ACP agent cancelled the follow-up prompt right after interrupting the previous turn.");
                    }
                }

                if (rpcError is not null)
                {
                    if (_options.Dialect.FormatPromptError(rpcError) is { Length: > 0 } formatted
                        && !string.Equals(formatted, rpcError.Message, StringComparison.Ordinal))
                    {
                        throw new AcpRpcException(rpcError.Code, formatted, rpcError.ErrorData);
                    }
                    throw EnrichRpcError(rpcError);
                }

                if (parsed!.StopReason == "cancelled" || turnWasCancelled)
                {
                    RecordCancelTimestamp();
                }
                else
                {
                    ClearCancelTimestamp();
                    if (string.Equals(parsed.StopReason, "end_turn", StringComparison.OrdinalIgnoreCase))
                    {
                        TriggerPullPromptSuggestionsIfSupported(sessionId, v2, v2PromptSeq, v1PromptSeq);
                    }
                }
                return parsed;
            }
        }
        catch (OperationCanceledException)
        {
            RecordCancelTimestamp();
            throw;
        }
        catch (AcpRpcException ex) when (ex.Code == -32800)
        {
            RecordCancelTimestamp();
            throw;
        }
        finally
        {
            EndTurnTracking(turnEpoch, turnCancelSignal);
        }
    }

    private async Task<AcpPromptResult> SendV2PromptAsync(string sessionId, JsonObject request, Action? onWritten, long seq)
    {
        var turn = new V2PromptTurn(sessionId, seq);
        if (Interlocked.CompareExchange(ref _v2PromptTurn, turn, null) is not null)
        {
            throw new AcpException("A previous ACP v2 prompt is still settling.");
        }

        SetCurrentPromptServerSettled(turn.Settled.Task);
        try
        {
            // V2 acknowledges insertion before the turn finishes. Keep reading the remote outcome even if the
            // caller stops waiting, so a later prompt cannot inherit the cancelled turn's idle notification.
            var (response, _) = _peer.SendRequestWithSettlement("session/prompt", request, onWritten: onWritten);
            var accepted = await response.ConfigureAwait(false);
            if (AcpProtocolParser.TryStr(accepted, "messageId") is not { Length: > 0 })
            {
                throw new AcpException("ACP v2 did not return the inserted prompt's message id.");
            }

            if (await turn.Idle.Task.ConfigureAwait(false) is not { } idle)
            {
                throw turn.DrainError ?? new AcpConnectionClosedException();
            }
            if (AcpProtocolParser.TryStr(idle, "stopReason") == "error")
            {
                var error = AcpProtocolParser.TryObj(idle, "error");
                JsonElement? errorData = error is { } errObj && errObj.TryGetProperty("data", out var dataEl)
                    ? dataEl.Clone()
                    : null;
                throw new AcpRpcException(
                    AcpProtocolParser.TryInt(error, "code") ?? -32603,
                    AcpProtocolParser.TryStr(error, "message") ?? "ACP v2 turn failed.",
                    errorData);
            }
            return AcpProtocolParser.ParsePromptResult(idle);
        }
        finally
        {
            Interlocked.CompareExchange(ref _v2PromptTurn, null, turn);
            turn.Settled.TrySetResult();
        }
    }

    private static async Task ObserveCancelledV2PromptAsync(Task<AcpPromptResult> completion)
    {
        try { await completion.ConfigureAwait(false); }
        catch (Exception) { }
    }

    public Task CancelAsync()
    {
        if (_started is null) return Task.CompletedTask;
        Volatile.Write(ref _v1SettledSessionId, null);
        Volatile.Write(ref _v1SettledSeq, 0);
        CancelPendingPullPromptSuggestion();
        List<string> cancellableNow;
        bool hasActiveTurn;
        bool hasUnsettledPriorPrompt;
        int cancelScope;
        V2PromptTurn? v2Turn;
        CancellationTokenSource? activeTurnCancelSignal;
        lock (_terminalTrackingGate)
        {
            hasActiveTurn = _activeTurnEpochs.Count > 0;
            cancelScope = _cancelScope;
            v2Turn = Volatile.Read(ref _v2PromptTurn);
            hasUnsettledPriorPrompt = _previousPromptServerSettled is { IsCompleted: false };
            foreach (var epoch in _activeTurnEpochs)
            {
                _cancelledTurnEpochs.Add(epoch);
            }
            cancellableNow = CancellableCancelledTurnTerminalsLocked();
            activeTurnCancelSignal = _activeTurnCancelSignal;
            if (hasActiveTurn || hasUnsettledPriorPrompt)
            {
                _lastCancelTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
            }
        }

        try { activeTurnCancelSignal?.Cancel(); } catch (ObjectDisposedException) { }
        var hadIncoming = _peer.HasIncomingRequests;
        _peer.CancelIncomingRequests();
        foreach (var terminalId in cancellableNow)
        {
            RequestAgentOwnedTerminalCancel(_started.SessionId, terminalId);
        }

        // Do not emit an orphan session/cancel when no prompt turn is active or awaiting server settlement:
        // an unattached session/cancel sent right after Turn 1 already replied can race and cancel Turn 2.
        if (!hasActiveTurn && !hadIncoming && !hasUnsettledPriorPrompt)
        {
            return Task.CompletedTask;
        }
        lock (_terminalTrackingGate)
        {
            if (_cancelScope != cancelScope)
            {
                return Task.CompletedTask;
            }
            v2Turn ??= Volatile.Read(ref _v2PromptTurn);
        }
        if (v2Turn is not null && Interlocked.CompareExchange(ref v2Turn.CancelSent, 1, 0) != 0)
        {
            return Task.CompletedTask;
        }
        if (!_cancelDeliveryTracker.TryBegin(cancelScope, out var releaseDeliveryDeadline))
        {
            if (v2Turn is not null)
            {
                Volatile.Write(ref v2Turn.CancelSent, 0);
            }
            return Task.CompletedTask;
        }
        Task notifyTask;
        try
        {
            notifyTask = _peer.NotifyAsync(
                "session/cancel",
                new JsonObject { ["sessionId"] = _started.SessionId },
                releaseDeliveryDeadline);
        }
        catch
        {
            if (v2Turn is not null)
            {
                Volatile.Write(ref v2Turn.CancelSent, 0);
            }
            _cancelDeliveryTracker.CancelScope(cancelScope);
            throw;
        }
        if (notifyTask.IsFaulted)
        {
            if (v2Turn is not null)
            {
                Volatile.Write(ref v2Turn.CancelSent, 0);
            }
            _cancelDeliveryTracker.CancelScope(cancelScope);
        }
        return notifyTask;
    }

    private (int Epoch, Task? PriorServerSettled, bool HadRecentCancel) BeginTurnTracking(CancellationTokenSource turnCancelSignal)
    {
        lock (_terminalTrackingGate)
        {
            var epoch = ++_nextTurnEpoch;
            var priorSettled = _previousPromptServerSettled;
            var hadRecentCancel = (_lastCancelTimestamp != 0
                    && System.Diagnostics.Stopwatch.GetElapsedTime(_lastCancelTimestamp) <= PostCancelGuardWindow)
                || priorSettled is { IsCompleted: false };
            _activeTurnEpochs.Add(epoch);
            _cancelScope = epoch;
            _activeTurnCancelSignal = turnCancelSignal;
            _turnTerminalIds[epoch] = [];
            foreach (var staleEpoch in _turnTerminalIds.Keys.Where(epochKey =>
                !_activeTurnEpochs.Contains(epochKey) && !_cancelledTurnEpochs.Contains(epochKey)).ToArray())
            {
                _turnTerminalIds.Remove(staleEpoch);
            }
            List<string>? exitedTerminalIds = null;
            foreach (var kv in _agentOwnedTerminals)
            {
                if (kv.Value.Exited)
                {
                    exitedTerminalIds ??= [];
                    exitedTerminalIds.Add(kv.Key);
                }
            }
            if (exitedTerminalIds is not null)
            {
                for (var i = 0; i < exitedTerminalIds.Count; i++)
                {
                    var exitedId = exitedTerminalIds[i];
                    _agentOwnedTerminals.Remove(exitedId);
                    _terminalCancelRequests.Remove(exitedId);
                }
            }
            return (epoch, priorSettled, hadRecentCancel);
        }
    }

    private void EndTurnTracking(int epoch, CancellationTokenSource turnCancelSignal)
    {
        lock (_terminalTrackingGate)
        {
            _activeTurnEpochs.Remove(epoch);
            if (ReferenceEquals(_activeTurnCancelSignal, turnCancelSignal))
            {
                _activeTurnCancelSignal = null;
            }
        }
    }

    private void SetCurrentPromptServerSettled(Task serverSettled)
    {
        lock (_terminalTrackingGate)
        {
            _previousPromptServerSettled = serverSettled;
        }
    }

    private bool IsTurnEpochCancelled(int epoch)
    {
        lock (_terminalTrackingGate)
        {
            return _cancelledTurnEpochs.Contains(epoch);
        }
    }

    private void RecordCancelTimestamp()
    {
        lock (_terminalTrackingGate)
        {
            _lastCancelTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        }
    }

    private void ClearCancelTimestamp()
    {
        lock (_terminalTrackingGate)
        {
            _lastCancelTimestamp = 0;
        }
    }

    private HashSet<int> OwnershipEpochsLocked()
    {
        if (_activeTurnEpochs.Count == 1) return [.. _activeTurnEpochs];
        return _activeTurnEpochs.Count == 0 ? [.. _cancelledTurnEpochs] : [];
    }

    private void TrackTurnTerminal(string terminalId, string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(terminalId)) return;
        var cancelNow = false;
        lock (_terminalTrackingGate)
        {
            foreach (var epoch in OwnershipEpochsLocked())
            {
                if (!_turnTerminalIds.TryGetValue(epoch, out var ids))
                {
                    ids = [];
                    _turnTerminalIds[epoch] = ids;
                }
                ids.Add(terminalId);
                if (_cancelledTurnEpochs.Contains(epoch)
                    && _agentOwnedTerminals.TryGetValue(terminalId, out var terminal)
                    && terminal.Cancellable
                    && !terminal.Exited
                    && _terminalCancelRequests.Add(terminalId))
                {
                    cancelNow = true;
                }
            }
        }
        if (cancelNow)
        {
            RequestAgentOwnedTerminalCancel(sessionId ?? _started?.SessionId, terminalId);
        }
    }

    private List<string> CancellableCancelledTurnTerminalsLocked()
    {
        List<string> result = [];
        foreach (var epoch in _cancelledTurnEpochs)
        {
            if (!_turnTerminalIds.TryGetValue(epoch, out var ids)) continue;
            foreach (var terminalId in ids)
            {
                if (_agentOwnedTerminals.TryGetValue(terminalId, out var terminal)
                    && terminal.Cancellable
                    && !terminal.Exited
                    && _terminalCancelRequests.Add(terminalId))
                {
                    result.Add(terminalId);
                }
            }
        }
        return result;
    }

    private void TrackAgentOwnedTerminalUpdate(JsonElement update, string? sessionId)
    {
        if (AcpProtocolParser.TryStr(update, "terminalId") is not { Length: > 0 } terminalId) return;

        List<string> cancellableNow;
        lock (_terminalTrackingGate)
        {
            if (!_agentOwnedTerminals.TryGetValue(terminalId, out var terminal))
            {
                terminal = new AgentOwnedTerminalState();
                _agentOwnedTerminals[terminalId] = terminal;
            }

            if (update.TryGetProperty("capabilities", out var capabilities))
            {
                terminal.Cancellable = capabilities.ValueKind == JsonValueKind.Object
                    && capabilities.TryGetProperty("cancel", out var cancel)
                    && cancel.ValueKind == JsonValueKind.Object;
            }
            if (update.TryGetProperty("exitStatus", out var exitStatus))
            {
                terminal.Exited = exitStatus.ValueKind == JsonValueKind.Object;
            }

            cancellableNow = terminal.Cancellable && !terminal.Exited
                ? CancellableCancelledTurnTerminalsLocked()
                : [];
        }

        foreach (var cancellableTerminalId in cancellableNow)
        {
            RequestAgentOwnedTerminalCancel(sessionId ?? _started?.SessionId, cancellableTerminalId);
        }
    }

    private void EmitCodexV2TerminalOutput(JsonElement update, string? sessionId, bool isReplay, bool append)
    {
        // The Codex adapter uses the tool call id as its terminal id. Other dialects need an explicit association.
        if (_initialized?.UsesV2WireFormat != true || !_options.Dialect.UsesV2InitializeSchema
            || (!isReplay && _suppressingPriorTurnEvents)
            || AcpProtocolParser.TryStr(update, "terminalId") is not { Length: > 0 } terminalId)
        {
            return;
        }

        var data = AcpProtocolParser.TryStr(append ? update : AcpProtocolParser.TryObj(update, "output"), "data");
        var exitStatus = AcpProtocolParser.TryObj(update, "exitStatus");
        if (data is null && exitStatus is null) return;

        byte[]? rentedBytes = null;
        var byteCount = 0;
        if (data is not null)
        {
            var maxDecodedBytes = (data.Length / 4) * 3 + 4;
            rentedBytes = ArrayPool<byte>.Shared.Rent(Math.Max(16, maxDecodedBytes));
            if (!Convert.TryFromBase64String(data, rentedBytes, out byteCount))
            {
                ArrayPool<byte>.Shared.Return(rentedBytes);
                return;
            }
        }

        string? output = null;
        try
        {
            lock (_terminalTrackingGate)
            {
                if (!_agentOwnedTerminals.TryGetValue(terminalId, out var terminal))
                {
                    terminal = new AgentOwnedTerminalState();
                    _agentOwnedTerminals[terminalId] = terminal;
                }

                if (rentedBytes is not null)
                {
                    if (!append)
                    {
                        terminal.Utf8Decoder.Reset();
                    }
                    output = DecodeTerminalUtf8(terminal.Utf8Decoder, rentedBytes.AsSpan(0, byteCount), flush: exitStatus is not null);
                }
                else if (exitStatus is not null)
                {
                    output = DecodeTerminalUtf8(terminal.Utf8Decoder, ReadOnlySpan<byte>.Empty, flush: true);
                    if (output.Length == 0) output = null;
                }

                if (exitStatus is not null)
                {
                    terminal.Exited = true;
                    _agentOwnedTerminals.Remove(terminalId);
                    _terminalCancelRequests.Remove(terminalId);
                }
            }
        }
        finally
        {
            if (rentedBytes is not null)
            {
                ArrayPool<byte>.Shared.Return(rentedBytes);
            }
        }

        if (append && output is { Length: 0 } && exitStatus is null)
        {
            return;
        }

        if (!isReplay) Interlocked.Increment(ref _activeTurnOutputCount);
        Emit(new AcpToolCallEvent(new AcpToolCallUpdate
        {
            ToolCallId = terminalId,
            Stdout = append || data is null ? null : output,
            StdoutDelta = append || (exitStatus is not null && data is null) ? output : null,
            ExitCode = AcpProtocolParser.TryInt(exitStatus, "exitCode"),
        })
        { IsReplay = isReplay, SessionId = sessionId, IsTerminalOutput = true });
    }

    private static string DecodeTerminalUtf8(Decoder decoder, ReadOnlySpan<byte> bytes, bool flush)
    {
        var maxChars = Math.Max(8, decoder.GetCharCount(bytes, flush));
        var chars = ArrayPool<char>.Shared.Rent(maxChars);
        try
        {
            var written = decoder.GetChars(bytes, chars, flush);
            return written == 0 ? "" : new string(chars, 0, written);
        }
        finally
        {
            ArrayPool<char>.Shared.Return(chars);
        }
    }

    private void RequestAgentOwnedTerminalCancel(string? sessionId, string terminalId)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || _initialized?.ProtocolVersion < 2) return;
        _ = CancelAgentOwnedTerminalAsync(sessionId, terminalId);
    }

    private async Task CancelAgentOwnedTerminalAsync(string sessionId, string terminalId)
    {
        Exception? lastError = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                await _peer.RequestAsync(
                    "terminal/cancel",
                    new JsonObject
                    {
                        ["sessionId"] = sessionId,
                        ["terminalId"] = terminalId,
                    },
                    TimeSpan.FromSeconds(10),
                    CancellationToken.None).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (ex is AcpException or IOException or ObjectDisposedException)
            {
                lastError = ex;
                if (_peer.IsClosed) break;
                if (attempt < 2) await Task.Delay(250, CancellationToken.None).ConfigureAwait(false);
            }
        }
        if (lastError is not null)
        {
            Emit(new AcpDiagnosticEvent($"terminal/cancel failed for '{terminalId}': {lastError.Message}"));
        }
    }

    /// <summary>Rejects pending outgoing calls while still allowing trailing stdout notifications to drain before closing.</summary>
    public void DrainNotifications(Exception? error = null)
    {
        if (Volatile.Read(ref _v2PromptTurn) is { } turn)
        {
            turn.DrainError = error;
            turn.Idle.TrySetResult(null);
        }
        _peer.DrainNotifications(error);
    }

    public async Task SetModeAsync(string modeId, CancellationToken cancellationToken = default)
    {
        var sessionId = RequireSessionId();
        // Prefer configOptions category == "mode" if present, else session/set_mode.
        var modeOpt = _configOptions.FirstOrDefault(c =>
            string.Equals(c.Category, "mode", StringComparison.OrdinalIgnoreCase)
            || string.Equals(c.Id, "mode", StringComparison.OrdinalIgnoreCase));
        if (modeOpt is not null)
        {
            await SetConfigOptionAsync(modeOpt.Id, modeId, cancellationToken).ConfigureAwait(false);
            return;
        }
        long modesRevisionBefore;
        lock (_stateRevisionGate)
        {
            modesRevisionBefore = _modesAuthoritativeRevision;
        }
        await _peer.RequestAsync(
            "session/set_mode",
            new JsonObject { ["sessionId"] = sessionId, ["modeId"] = modeId },
            TimeSpan.FromSeconds(20),
            cancellationToken).ConfigureAwait(false);
        AcpSessionModeState? synthesized = null;
        long emitSeq = 0;
        lock (_stateRevisionGate)
        {
            if (_modes is not null && _modesAuthoritativeRevision == modesRevisionBefore)
            {
                synthesized = WithCurrentModeId(_modes, modeId);
                _modes = synthesized;
                emitSeq = Interlocked.Increment(ref _modesSnapshotSeq);
            }
        }
        if (synthesized is not null && Volatile.Read(ref _modesSnapshotSeq) == emitSeq)
        {
            Emit(new AcpModesUpdatedEvent(synthesized));
        }
    }

    public async Task SetModelAsync(string modelId, CancellationToken cancellationToken = default)
    {
        var sessionId = RequireSessionId();
        var mapped = _options.Dialect.ChatModelIdAliases?.GetValueOrDefault(modelId) ?? modelId;
        var modelOpt = _configOptions.FirstOrDefault(c => c.Category == "model" || c.Id == "model");
        if (modelOpt is not null)
        {
            await SetConfigOptionAsync(modelOpt.Id, mapped, cancellationToken).ConfigureAwait(false);
            return;
        }
        await _peer.RequestAsync(
            "session/set_model",
            new JsonObject { ["sessionId"] = sessionId, ["modelId"] = mapped },
            TimeSpan.FromSeconds(20),
            cancellationToken).ConfigureAwait(false);
        if (_models is not null)
        {
            _models.CurrentModelId = mapped;
            Emit(new AcpModelsUpdatedEvent(_models));
        }
    }

    public async Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default)
    {
        var sessionId = RequireSessionId();
        var mapped = value;
        if (configId.Contains("effort", StringComparison.OrdinalIgnoreCase) || configId.Contains("thought", StringComparison.OrdinalIgnoreCase))
        {
            mapped = _options.Dialect.ChatEffortIdAliases?.GetValueOrDefault(value) ?? value;
        }
        else if (_configOptions.FirstOrDefault(c =>
            string.Equals(c.Id, configId, StringComparison.OrdinalIgnoreCase)
            && (string.Equals(c.Category, "model", StringComparison.OrdinalIgnoreCase)
                || string.Equals(c.Category, "model_config", StringComparison.OrdinalIgnoreCase)
                || string.Equals(c.Id, "model", StringComparison.OrdinalIgnoreCase))) is { } modelOpt)
        {
            var aliased = _options.Dialect.ChatModelIdAliases?.GetValueOrDefault(value) ?? value;
            mapped = _options.Dialect.ResolveModelConfigValue(aliased, modelOpt.Options) ?? aliased;
        }
        var parameters = new JsonObject { ["sessionId"] = sessionId, ["configId"] = configId, ["value"] = mapped };
        if ((_initialized?.ProtocolVersion ?? AcpProtocolConstants.MinSupportedVersion) >= 2)
        {
            parameters["type"] = "id";
        }
        long configRevisionBefore;
        lock (_stateRevisionGate)
        {
            configRevisionBefore = GetConfigOptionRevisionLocked(configId);
        }
        var raw = await _peer.RequestAsync(
            "session/set_config_option",
            parameters,
            TimeSpan.FromSeconds(20),
            cancellationToken).ConfigureAwait(false);
        if (AcpProtocolParser.TryArr(raw, "configOptions") is { } arr)
        {
            var parsed = AcpProtocolParser.ParseConfigOptions(arr);
            long emitSeq;
            lock (_stateRevisionGate)
            {
                ApplyAuthoritativeConfigOptionsLocked(parsed, targetConfigId: configId);
                emitSeq = Interlocked.Increment(ref _configOptionsSnapshotSeq);
            }
            if (Volatile.Read(ref _configOptionsSnapshotSeq) == emitSeq)
            {
                Emit(new AcpConfigOptionsUpdatedEvent(parsed));
            }
        }
        else
        {
            List<AcpSessionConfigOption>? synthesized = null;
            long emitSeq = 0;
            lock (_stateRevisionGate)
            {
                if (GetConfigOptionRevisionLocked(configId) == configRevisionBefore)
                {
                    var candidate = WithConfigOptionValue(_configOptions, configId, mapped, out var updated);
                    if (updated)
                    {
                        _configOptions = candidate;
                        synthesized = candidate;
                        emitSeq = Interlocked.Increment(ref _configOptionsSnapshotSeq);
                    }
                }
            }
            if (synthesized is not null && Volatile.Read(ref _configOptionsSnapshotSeq) == emitSeq)
            {
                Emit(new AcpConfigOptionsUpdatedEvent(synthesized));
            }
        }
    }

    public async Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken = default)
    {
        var sessionId = RequireSessionId();
        long configRevisionBefore;
        lock (_stateRevisionGate)
        {
            configRevisionBefore = GetConfigOptionRevisionLocked(configId);
        }
        var raw = await _peer.RequestAsync(
            "session/set_config_option",
            new JsonObject { ["sessionId"] = sessionId, ["configId"] = configId, ["value"] = value, ["type"] = "boolean" },
            TimeSpan.FromSeconds(20),
            cancellationToken).ConfigureAwait(false);
        if (AcpProtocolParser.TryArr(raw, "configOptions") is { } arr)
        {
            var parsed = AcpProtocolParser.ParseConfigOptions(arr);
            long emitSeq;
            lock (_stateRevisionGate)
            {
                ApplyAuthoritativeConfigOptionsLocked(parsed, targetConfigId: configId);
                emitSeq = Interlocked.Increment(ref _configOptionsSnapshotSeq);
            }
            if (Volatile.Read(ref _configOptionsSnapshotSeq) == emitSeq)
            {
                Emit(new AcpConfigOptionsUpdatedEvent(parsed));
            }
        }
        else
        {
            List<AcpSessionConfigOption>? synthesized = null;
            long emitSeq = 0;
            lock (_stateRevisionGate)
            {
                if (GetConfigOptionRevisionLocked(configId) == configRevisionBefore)
                {
                    var candidate = WithBooleanConfigOptionValue(_configOptions, configId, value, out var updated);
                    if (updated)
                    {
                        _configOptions = candidate;
                        synthesized = candidate;
                        emitSeq = Interlocked.Increment(ref _configOptionsSnapshotSeq);
                    }
                }
            }
            if (synthesized is not null && Volatile.Read(ref _configOptionsSnapshotSeq) == emitSeq)
            {
                Emit(new AcpConfigOptionsUpdatedEvent(synthesized));
            }
        }
    }

    private long GetConfigOptionRevisionLocked(string configId) =>
        _configOptionAuthoritativeRevisions.TryGetValue(configId, out var rev) ? rev : 0;

    private void IncrementConfigOptionRevisionLocked(string configId)
    {
        if (string.IsNullOrWhiteSpace(configId)) return;
        _configOptionAuthoritativeRevisions[configId] = GetConfigOptionRevisionLocked(configId) + 1;
    }

    private void ApplyAuthoritativeConfigOptionsLocked(List<AcpSessionConfigOption> parsed, string? targetConfigId = null)
    {
        var previous = _configOptions;
        _configOptions = parsed;

        if (string.IsNullOrWhiteSpace(targetConfigId))
        {
            // Unsolicited config_option_update notifications and startup snapshots are authoritative
            // for every option they carry, even when an option's value matches the prior cache.
            foreach (var nextOpt in parsed)
            {
                IncrementConfigOptionRevisionLocked(nextOpt.Id);
            }
            return;
        }

        IncrementConfigOptionRevisionLocked(targetConfigId);
        foreach (var nextOpt in parsed)
        {
            if (string.Equals(nextOpt.Id, targetConfigId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            var prevOpt = previous.FirstOrDefault(p => string.Equals(p.Id, nextOpt.Id, StringComparison.OrdinalIgnoreCase));
            var changed = prevOpt is null
                || !string.Equals(prevOpt.CurrentValue, nextOpt.CurrentValue, StringComparison.Ordinal)
                || prevOpt.CurrentBoolValue != nextOpt.CurrentBoolValue;
            if (changed)
            {
                IncrementConfigOptionRevisionLocked(nextOpt.Id);
            }
        }
    }

    private static List<AcpSessionConfigOption> WithBooleanConfigOptionValue(
        List<AcpSessionConfigOption> source,
        string configId,
        bool value,
        out bool updated)
    {
        updated = false;
        var next = new List<AcpSessionConfigOption>(source.Count);
        foreach (var opt in source)
        {
            if (!updated && string.Equals(opt.Id, configId, StringComparison.OrdinalIgnoreCase))
            {
                updated = true;
                next.Add(new AcpSessionConfigOption
                {
                    Id = opt.Id,
                    Name = opt.Name,
                    Description = opt.Description,
                    Category = opt.Category,
                    Type = opt.Type,
                    CurrentValue = opt.CurrentValue,
                    CurrentBoolValue = value,
                    Options = [.. opt.Options],
                });
            }
            else
            {
                next.Add(opt);
            }
        }
        return next;
    }

    private static List<AcpSessionConfigOption> WithConfigOptionValue(
        List<AcpSessionConfigOption> source,
        string configId,
        string value,
        out bool updated)
    {
        updated = false;
        var next = new List<AcpSessionConfigOption>(source.Count);
        foreach (var opt in source)
        {
            if (!updated && string.Equals(opt.Id, configId, StringComparison.OrdinalIgnoreCase))
            {
                updated = true;
                next.Add(new AcpSessionConfigOption
                {
                    Id = opt.Id,
                    Name = opt.Name,
                    Description = opt.Description,
                    Category = opt.Category,
                    Type = opt.Type,
                    CurrentValue = value,
                    CurrentBoolValue = opt.CurrentBoolValue,
                    Options = [.. opt.Options],
                });
            }
            else
            {
                next.Add(opt);
            }
        }
        return next;
    }

    private static AcpSessionModeState WithCurrentModeId(AcpSessionModeState? source, string modeId) => new()
    {
        CurrentModeId = modeId,
        AvailableModes = source is not null ? [.. source.AvailableModes] : [],
    };

    public async ValueTask DisposeAsync()
    {
        CancelPendingPullPromptSuggestion(markDisposed: true);
        _cancelDeliveryTracker.Dispose();
        await _peer.DisposeAsync().ConfigureAwait(false);
    }

    private void ApplyStartedState(AcpSessionStartResult started)
    {
        _started = started;
        lock (_stateRevisionGate)
        {
            _sessionInfoNoticeFingerprints.Clear();
        }
        Volatile.Write(ref _v1SettledSessionId, null);
        Volatile.Write(ref _v1SettledSeq, 0);
        CancelPendingPullPromptSuggestion();
        if (started.Modes is not null)
        {
            long emitSeq;
            lock (_stateRevisionGate)
            {
                _modes = started.Modes;
                _modesAuthoritativeRevision++;
                emitSeq = Interlocked.Increment(ref _modesSnapshotSeq);
            }
            if (Volatile.Read(ref _modesSnapshotSeq) == emitSeq)
            {
                Emit(new AcpModesUpdatedEvent(started.Modes) { SessionId = started.SessionId });
            }
        }
        if (started.ConfigOptions.Count > 0)
        {
            long emitSeq;
            lock (_stateRevisionGate)
            {
                ApplyAuthoritativeConfigOptionsLocked(started.ConfigOptions);
                emitSeq = Interlocked.Increment(ref _configOptionsSnapshotSeq);
            }
            if (Volatile.Read(ref _configOptionsSnapshotSeq) == emitSeq)
            {
                Emit(new AcpConfigOptionsUpdatedEvent(started.ConfigOptions) { SessionId = started.SessionId });
            }
        }
        if (started.Models is not null)
        {
            _models = started.Models;
            Emit(new AcpModelsUpdatedEvent(started.Models) { SessionId = started.SessionId });
        }
        if (started.AvailableCommands is not null)
        {
            _commands = started.AvailableCommands;
            Emit(new AcpCommandsUpdatedEvent(_commands) { SessionId = started.SessionId });
        }
    }

    private string RequireSessionId() =>
        _started?.SessionId is { Length: > 0 } id ? id : throw new AcpException("ACP session has not started.");

    private string RewritePromptCommand(string text)
    {
        if (_options.Dialect.CompactCommand is { Length: > 0 } compact
            && text.TrimStart().StartsWith("/compact", StringComparison.OrdinalIgnoreCase))
        {
            var trimmed = text.TrimStart();
            var rest = trimmed.Length > 8 ? trimmed[8..] : "";
            return compact + rest;
        }
        return text;
    }

    private async Task<JsonNode?> HandleIncomingRequestAsync(string method, JsonElement? parameters, AcpRequestContext context)
    {
        if (_suppressingPriorTurnEvents)
        {
            if (method == "session/request_permission")
            {
                return AcpPermissionCoordinator.BuildCancelledReply();
            }
            if (method == "elicitation/create")
            {
                return new JsonObject { ["action"] = "decline" };
            }
        }

        // 1. Dialect custom request / override hook (questions, Cursor plan, Qwen queue drain, security warnings).
        var dialectHandled = _options.Dialect.TryHandleRequest(method, parameters, context.RawId);
        if (dialectHandled is not null)
        {
            if (dialectHandled.ImmediateReply is not null)
            {
                if (dialectHandled.ClearPlan)
                {
                    if (!_suppressingPriorTurnEvents)
                    {
                        Interlocked.Increment(ref _activeTurnOutputCount);
                        Emit(new AcpPlanRemovedEvent { SessionId = _started?.SessionId });
                    }
                }
                else if (dialectHandled.PlanEntries is { Count: > 0 } || !string.IsNullOrWhiteSpace(dialectHandled.PlanMarkdown))
                {
                    if (!_suppressingPriorTurnEvents)
                    {
                        Interlocked.Increment(ref _activeTurnOutputCount);
                        Emit(new AcpPlanEvent(dialectHandled.PlanEntries ?? [], dialectHandled.PlanMarkdown) { SessionId = _started?.SessionId });
                    }
                }
                if (dialectHandled.ToolCallUpdate is not null)
                {
                    if (!_suppressingPriorTurnEvents)
                    {
                        Interlocked.Increment(ref _activeTurnOutputCount);
                        Emit(new AcpToolCallEvent(dialectHandled.ToolCallUpdate) { SessionId = _started?.SessionId });
                    }
                }
                return dialectHandled.ImmediateReply;
            }
            if (dialectHandled.Question is not null && dialectHandled.BuildQuestionReply is not null)
            {
                if (_suppressingPriorTurnEvents)
                {
                    return dialectHandled.BuildQuestionReply(null);
                }
                Interlocked.Increment(ref _activeTurnOutputCount);
                IReadOnlyDictionary<string, IReadOnlyList<string>>? answers = null;
                if (_options.OnFormElicitationRequest is not null)
                {
                    var resp = await _options.OnFormElicitationRequest(dialectHandled.Question, context.CancellationToken).ConfigureAwait(false);
                    answers = resp.Action == AcpElicitationAction.Accept ? resp.Answers : null;
                }
                else if (_options.OnQuestionRequest is not null)
                {
                    answers = await _options.OnQuestionRequest(dialectHandled.Question, context.CancellationToken).ConfigureAwait(false);
                }
                return dialectHandled.BuildQuestionReply(answers);
            }
        }

        // 2. Standard ACP elicitation (form & url modes, never auto-approved).
        if (method == "elicitation/create")
        {
            Interlocked.Increment(ref _activeTurnOutputCount);
            if (AcpProtocolParser.ParseUrlElicitation(parameters, context.RawId) is { } urlReq)
            {
                if (!_options.EnableUrlElicitation || _options.OnUrlElicitationRequest is null)
                {
                    return AcpProtocolParser.BuildUrlElicitationReply(AcpElicitationAction.Decline);
                }
                var action = await _options.OnUrlElicitationRequest(urlReq, context.CancellationToken).ConfigureAwait(false);
                return AcpProtocolParser.BuildUrlElicitationReply(action);
            }

            var question = AcpProtocolParser.ParseFormElicitation(parameters, context.RawId);
            if (question is null)
            {
                return new JsonObject { ["action"] = "decline" };
            }
            if (_options.OnFormElicitationRequest is not null)
            {
                var resp = await _options.OnFormElicitationRequest(question, context.CancellationToken).ConfigureAwait(false);
                return AcpProtocolParser.BuildFormElicitationReply(question, resp);
            }
            var answers = _options.OnQuestionRequest is not null
                ? await _options.OnQuestionRequest(question, context.CancellationToken).ConfigureAwait(false)
                : null;
            return AcpProtocolParser.BuildFormElicitationReply(question, answers);
        }

        // 3. Standard ACP permission request.
        if (method == "session/request_permission")
        {
            Interlocked.Increment(ref _activeTurnOutputCount);
            var req = AcpProtocolParser.ParsePermissionRequest(parameters, context.RawId, _options.Dialect, _initialized?.UsesV2WireFormat == true)
                ?? throw new AcpRpcException(-32602, "Invalid ACP permission request.");
            if (_started is not null && !string.IsNullOrEmpty(req.SessionId) && !IsKnownSessionId(req.SessionId))
            {
                return AcpPermissionCoordinator.BuildCancelledReply();
            }
            if (dialectHandled?.ApprovalNotice is { Length: > 0 } notice)
            {
                if (dialectHandled.RequireManualApproval) req.WarningMessage = notice;
                else req.ActionDetail = notice;
            }
            if (dialectHandled?.IsPlanApproval == true)
            {
                req.IsPlanApproval = true;
                req.PlanMarkdown ??= dialectHandled.PlanMarkdown ?? req.ToolCall.PlanMarkdown;
            }
            else if (string.Equals(req.ToolCall.WorkflowAction, "exit_plan", StringComparison.Ordinal))
            {
                req.IsPlanApproval = true;
                req.PlanMarkdown ??= req.ToolCall.PlanMarkdown
                    ?? (req.ToolCall.TextOutputs.Count > 0 ? string.Join("\n\n", req.ToolCall.TextOutputs) : null);
            }
            // First-party tools (the host's own MCP servers) never depend on the active permission mode: they are
            // the client's own IPC, and gating them behind interactive or remote-reviewed approval would break
            // unattended collaboration. Manual-approval requirements and plan gates still win.
            if (!req.IsPlanApproval
                && !req.RequireManualApproval
                && dialectHandled?.RequireManualApproval != true
                && _options.AutoApproveToolCall?.Invoke(req.ToolCall) == true
                && AcpPermissionCoordinator.SelectAllowOptionId(req.Options) is { } firstPartyAllow)
            {
                return AcpPermissionCoordinator.BuildSelectedReply(firstPartyAllow);
            }
            var mode = _options.GetActivePermissionMode?.Invoke() ?? PermissionModes.Default;
            var auto = AcpPermissionCoordinator.TryAutoSelectOptionId(
                req, mode, _options.PermissionStrategy,
                requireManualApproval: req.RequireManualApproval || dialectHandled?.RequireManualApproval == true || req.IsPlanApproval);
            if (auto is not null)
            {
                return AcpPermissionCoordinator.BuildSelectedReply(auto);
            }
            if (_options.OnPermissionRequest is null)
            {
                return AcpPermissionCoordinator.BuildCancelledReply();
            }
            var chosen = await _options.OnPermissionRequest(req, context.CancellationToken).ConfigureAwait(false);
            return string.IsNullOrEmpty(chosen)
                ? AcpPermissionCoordinator.BuildCancelledReply()
                : AcpPermissionCoordinator.BuildSelectedReply(chosen);
        }

        // 4. Client-hosted filesystem callbacks (fs/read_text_file, fs/write_text_file) when explicitly enabled.
        if (_options.EnableClientFileSystem && _options.FileSystemHandler is { } fsHandler)
        {
            if (method == "fs/read_text_file")
            {
                if (parameters is not { ValueKind: JsonValueKind.Object } obj)
                    throw new AcpRpcException(-32602, "Invalid fs/read_text_file params.");
                var sid = AcpProtocolParser.TryStr(obj, "sessionId") ?? "";
                var path = AcpProtocolParser.TryStr(obj, "path") ?? "";
                var line = AcpProtocolParser.TryInt(obj, "line");
                var limit = AcpProtocolParser.TryInt(obj, "limit");
                var content = await fsHandler.ReadTextFileAsync(sid, path, line, limit, context.CancellationToken).ConfigureAwait(false);
                return new JsonObject { ["content"] = content };
            }
            if (method == "fs/write_text_file")
            {
                if (parameters is not { ValueKind: JsonValueKind.Object } obj)
                    throw new AcpRpcException(-32602, "Invalid fs/write_text_file params.");
                var sid = AcpProtocolParser.TryStr(obj, "sessionId") ?? "";
                var path = AcpProtocolParser.TryStr(obj, "path") ?? "";
                var content = AcpProtocolParser.TryStr(obj, "content")
                    ?? throw new AcpRpcException(-32602, "fs/write_text_file requires string content.");
                await fsHandler.WriteTextFileAsync(sid, path, content, context.CancellationToken).ConfigureAwait(false);
                return new JsonObject();
            }
        }

        // 5. Client-hosted terminal callbacks (terminal/*) when explicitly enabled.
        if (_options.EnableClientTerminal && _options.TerminalHandler is { } termHandler)
        {
            if (method == "terminal/create")
            {
                if (parameters is not { ValueKind: JsonValueKind.Object } obj)
                    throw new AcpRpcException(-32602, "Invalid terminal/create params.");
                var sid = AcpProtocolParser.TryStr(obj, "sessionId") ?? "";
                var command = AcpProtocolParser.TryStr(obj, "command") ?? "";
                List<string>? args = null;
                if (AcpProtocolParser.TryArr(obj, "args") is { } argsEl)
                {
                    args = argsEl.EnumerateArray()
                        .Where(e => e.ValueKind == JsonValueKind.String)
                        .Select(e => e.GetString()!)
                        .ToList();
                }
                Dictionary<string, string>? env = null;
                if (AcpProtocolParser.TryArr(obj, "env") is { } envArr)
                {
                    env = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var entry in envArr.EnumerateArray())
                    {
                        var name = AcpProtocolParser.TryStr(entry, "name");
                        var val = AcpProtocolParser.TryStr(entry, "value");
                        if (!string.IsNullOrWhiteSpace(name) && val is not null) env[name] = val;
                    }
                }
                else if (AcpProtocolParser.TryObj(obj, "env") is { } envObj)
                {
                    env = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var prop in envObj.EnumerateObject())
                    {
                        if (prop.Value.ValueKind == JsonValueKind.String) env[prop.Name] = prop.Value.GetString()!;
                    }
                }
                var cwd = AcpProtocolParser.TryStr(obj, "cwd");
                var byteLimit = AcpProtocolParser.TryInt(obj, "outputByteLimit");
                var termId = await termHandler.CreateAsync(sid, command, args, env, cwd, byteLimit, context.CancellationToken).ConfigureAwait(false);
                return new JsonObject { ["terminalId"] = termId };
            }
            if (method == "terminal/output")
            {
                if (parameters is not { ValueKind: JsonValueKind.Object } obj)
                    throw new AcpRpcException(-32602, "Invalid terminal/output params.");
                var sid = AcpProtocolParser.TryStr(obj, "sessionId") ?? "";
                var termId = AcpProtocolParser.TryStr(obj, "terminalId") ?? "";
                var res = await termHandler.GetOutputAsync(sid, termId, context.CancellationToken).ConfigureAwait(false);
                var reply = new JsonObject
                {
                    ["output"] = res.Output,
                    ["truncated"] = res.Truncated,
                };
                if (res.ExitStatus is { } exit)
                {
                    reply["exitStatus"] = SerializeExitStatus(exit);
                }
                return reply;
            }
            if (method == "terminal/wait_for_exit")
            {
                if (parameters is not { ValueKind: JsonValueKind.Object } obj)
                    throw new AcpRpcException(-32602, "Invalid terminal/wait_for_exit params.");
                var sid = AcpProtocolParser.TryStr(obj, "sessionId") ?? "";
                var termId = AcpProtocolParser.TryStr(obj, "terminalId") ?? "";
                var exit = await termHandler.WaitForExitAsync(sid, termId, context.CancellationToken).ConfigureAwait(false);
                return SerializeExitStatus(exit);
            }
            if (method == "terminal/kill")
            {
                if (parameters is not { ValueKind: JsonValueKind.Object } obj)
                    throw new AcpRpcException(-32602, "Invalid terminal/kill params.");
                var sid = AcpProtocolParser.TryStr(obj, "sessionId") ?? "";
                var termId = AcpProtocolParser.TryStr(obj, "terminalId") ?? "";
                await termHandler.KillAsync(sid, termId, context.CancellationToken).ConfigureAwait(false);
                return new JsonObject();
            }
            if (method == "terminal/release")
            {
                if (parameters is not { ValueKind: JsonValueKind.Object } obj)
                    throw new AcpRpcException(-32602, "Invalid terminal/release params.");
                var sid = AcpProtocolParser.TryStr(obj, "sessionId") ?? "";
                var termId = AcpProtocolParser.TryStr(obj, "terminalId") ?? "";
                await termHandler.ReleaseAsync(sid, termId, context.CancellationToken).ConfigureAwait(false);
                return new JsonObject();
            }
        }

        throw new AcpRpcException(-32601, $"Unsupported ACP client method: {method}");
    }

    private static JsonObject SerializeExitStatus(AcpTerminalExitStatus exit)
    {
        var obj = new JsonObject();
        if (exit.ExitCode.HasValue) obj["exitCode"] = exit.ExitCode.Value;
        if (!string.IsNullOrEmpty(exit.Signal)) obj["signal"] = exit.Signal;
        return obj;
    }

    private void HandleNotification(string method, JsonElement? parameters)
    {
        if (method == "elicitation/complete")
        {
            if (parameters is { ValueKind: JsonValueKind.Object } elObj
                && AcpProtocolParser.TryStr(elObj, "elicitationId") is { Length: > 0 } elicitId)
            {
                Emit(new AcpElicitationCompletedEvent(elicitId) { SessionId = _started?.SessionId });
            }
            return;
        }

        if (method != "session/update")
        {
            if (_options.Dialect.TryTranslateNotification(method, parameters) is { } translated)
            {
                if (!string.IsNullOrEmpty(translated.SessionId) && _detachedSessionIds.ContainsKey(translated.SessionId))
                {
                    return;
                }
                if (translated is AcpPromptSuggestionsUpdatedEvent promptSuggestions)
                {
                    var targetSessionId = promptSuggestions.SessionId;
                    if (!string.IsNullOrEmpty(targetSessionId)
                        && !string.IsNullOrEmpty(_started?.SessionId)
                        && !string.Equals(targetSessionId, _started.SessionId, StringComparison.Ordinal))
                    {
                        return;
                    }
                    EmitPromptSuggestions(
                        promptSuggestions.Suggestions,
                        targetSessionId ?? _started?.SessionId,
                        promptSuggestions.IsReplay || _isLoadingHistory);
                }
                else
                {
                    Emit(translated);
                }
            }
            return;
        }

        if (parameters is not { ValueKind: JsonValueKind.Object } env) return;
        if (AcpProtocolParser.TryObj(env, "update") is not { } upd) return;
        var kind = AcpProtocolParser.TryStr(upd, "sessionUpdate");
        if (string.IsNullOrEmpty(kind)) return;

        var sessionId = AcpProtocolParser.TryStr(env, "sessionId") ?? _started?.SessionId;
        if (!string.IsNullOrEmpty(sessionId) && _detachedSessionIds.ContainsKey(sessionId))
        {
            return;
        }
        var isChildSession = IsChildSessionId(sessionId);

        // During session/load the agent replays the prior conversation; forward it tagged as replay so the
        // client can rebuild an empty timeline (and skip it when the history is already on screen).
        var isReplay = _isLoadingHistory
            || AcpProtocolParser.TryBool(AcpProtocolParser.TryObj(env, "_meta"), "isReplay") == true;

        if (!isReplay && IsTurnScopedSessionUpdate(kind))
        {
            if (_suppressingPriorTurnEvents)
            {
                return;
            }
            if (!isChildSession)
            {
                Interlocked.Increment(ref _activeTurnOutputCount);
            }
        }

        switch (kind)
        {
            case "async_task_spawned":
            case "async_task_progress":
            case "async_task_state_update":
                if (!isReplay && AcpAsyncTaskEvent.Parse(upd) is { } taskUpdate)
                {
                    Emit(taskUpdate with { SessionId = sessionId });
                }
                break;
            case "state_update":
            {
                if (isChildSession && !string.IsNullOrEmpty(sessionId))
                {
                    if (AcpProtocolParser.ParseChildStateUpdate(upd, sessionId) is { } childState)
                    {
                        _knownChildSessionIds[sessionId] = 0;
                        Emit(new AcpSubagentUpdatedEvent(childState) { IsReplay = isReplay, SessionId = sessionId });
                    }
                    break;
                }
                if (!isReplay && Volatile.Read(ref _v2PromptTurn) is { } turn && turn.SessionId == sessionId)
                {
                    var state = AcpProtocolParser.TryStr(upd, "state");
                    if (state == "running") turn.Started = true;
                    if (state == "idle" && turn.Started && AcpProtocolParser.TryStr(upd, "stopReason") is { Length: > 0 })
                    {
                        Volatile.Write(ref _v2IdleSessionId, sessionId);
                        Volatile.Write(ref _v2IdleSeq, turn.Seq);
                        turn.Idle.TrySetResult(upd.Clone());
                    }
                }
                else if (!isReplay)
                {
                    var state = AcpProtocolParser.TryStr(upd, "state");
                    var stopReason = AcpProtocolParser.TryStr(upd, "stopReason");
                    if (string.Equals(state, "idle", StringComparison.Ordinal)
                        && string.Equals(stopReason, "error", StringComparison.Ordinal))
                    {
                        // Unowned / background / resumed turn failed outside an active session/prompt wait.
                        var errObj = AcpProtocolParser.TryObj(upd, "error");
                        var errCode = AcpProtocolParser.TryInt(errObj, "code") ?? -32603;
                        JsonElement? errData = errObj is { } eo && eo.TryGetProperty("data", out var dataEl)
                            ? dataEl.Clone()
                            : null;
                        var rawMsg = AcpProtocolParser.TryStr(errObj, "message") ?? "ACP turn failed.";
                        var enriched = EnrichRpcError(new AcpRpcException(errCode, rawMsg, errData));
                        var notice = new AcpSessionNotice
                        {
                            Severity = "error",
                            Title = enriched.Message,
                            Code = errCode.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            Meta = upd.Clone(),
                        };
                        Emit(new AcpDiagnosticEvent($"ACP state_update error ({errCode}): {notice.Title}"));
                        Emit(new AcpSessionNoticeEvent(notice) { SessionId = sessionId });
                    }
                    if (state is "running" or "idle")
                    {
                        Emit(new AcpSessionStateEvent(state, stopReason) { SessionId = sessionId });
                    }
                }
                break;
            }
            case "notice":
            {
                if (!isReplay && !isChildSession && AcpProtocolParser.ParseSessionNotice(upd) is { } notice)
                {
                    if (notice.Severity is "warning" or "error")
                    {
                        Emit(new AcpDiagnosticEvent($"ACP {notice.Severity} notice: {notice.FormatDisplayText()}"));
                    }
                    Emit(new AcpSessionNoticeEvent(notice) { SessionId = sessionId });
                }
                break;
            }
            case "subagent_update":
            {
                if (AcpProtocolParser.ParseSubagentUpdate(upd, sessionId) is { } subUpdate)
                {
                    _knownChildSessionIds[subUpdate.ChildSessionId] = 0;
                    Emit(new AcpSubagentUpdatedEvent(subUpdate) { IsReplay = isReplay, SessionId = sessionId });
                }
                break;
            }
            case "subagent_spawned":
            {
                if (AcpProtocolParser.ParseSubagentSpawned(upd, sessionId) is { } spawned)
                {
                    _knownChildSessionIds[spawned.ChildSessionId] = 0;
                    Emit(new AcpSubagentUpdatedEvent(spawned) { IsReplay = isReplay, SessionId = sessionId });
                }
                break;
            }
            case "subagent_state_update":
            {
                if (AcpProtocolParser.ParseSubagentStateUpdate(upd, sessionId) is { } stateUpdate)
                {
                    _knownChildSessionIds[stateUpdate.ChildSessionId] = 0;
                    Emit(new AcpSubagentUpdatedEvent(stateUpdate) { IsReplay = isReplay, SessionId = sessionId });
                }
                break;
            }
            case "session_message":
            case "session_message_chunk":
            {
                if (AcpProtocolParser.ParseSessionMessage(kind, upd) is { } msg)
                {
                    Emit(new AcpSessionMessageEvent(msg) { IsReplay = isReplay, SessionId = sessionId });
                }
                break;
            }
            case "user_message_chunk" when isReplay:
            {
                var msgId = AcpProtocolParser.TryStr(upd, "messageId");
                if (AcpProtocolParser.TryObj(upd, "content") is { } block)
                {
                    if (AcpProtocolParser.ExtractImageContent(block) is { } img)
                    {
                        Emit(new AcpUserImageEvent(img, msgId) { IsReplay = true, SessionId = sessionId });
                    }
                    else
                    {
                        var text = AcpProtocolParser.ExtractContentBlockText(block);
                        if (!string.IsNullOrEmpty(text))
                        {
                            Emit(new AcpUserMessageEvent(text, msgId) { IsReplay = true, SessionId = sessionId });
                        }
                    }
                }
                break;
            }
            case "agent_message_chunk":
            case "agent_thought_chunk":
            {
                var channel = kind == "agent_thought_chunk" ? "reasoning" : "assistant";
                var messageId = AcpProtocolParser.TryStr(upd, "messageId");
                if (AcpProtocolParser.TryObj(upd, "content") is { } block)
                {
                    if (kind == "agent_message_chunk" && AcpProtocolParser.ExtractImageContent(block) is { } img)
                    {
                        Emit(new AcpImageEvent(img, messageId) { IsReplay = isReplay, SessionId = sessionId });
                    }
                    else if (kind == "agent_message_chunk" && AcpProtocolParser.ExtractAudioContent(block) is { } audio)
                    {
                        Emit(new AcpAudioEvent(audio, messageId) { IsReplay = isReplay, SessionId = sessionId });
                    }
                    else
                    {
                        var text = AcpProtocolParser.ExtractContentBlockText(block);
                        if (!string.IsNullOrEmpty(text))
                        {
                            Emit(new AcpTextDeltaEvent(channel, text, messageId) { IsReplay = isReplay, SessionId = sessionId });
                        }
                    }
                }
                break;
            }
            case "tool_call":
            case "tool_call_update":
            {
                var toolCallId = AcpProtocolParser.TryStr(upd, "toolCallId");
                var knownKey = !string.IsNullOrEmpty(toolCallId)
                    ? (string.IsNullOrEmpty(sessionId) ? toolCallId : $"{sessionId}\0{toolCallId}")
                    : null;
                string? knownKind = null;
                string? knownName = null;
                if (knownKey is not null && _knownToolCalls.TryGetValue(knownKey, out var known))
                {
                    knownKind = known.Kind;
                    knownName = known.Name;
                }
                var tc = AcpProtocolParser.ParseToolCallUpdate(upd, _options.Dialect, knownKind, knownName);
                if (!string.IsNullOrEmpty(tc.ToolCallId))
                {
                    var storeKey = string.IsNullOrEmpty(sessionId) ? tc.ToolCallId : $"{sessionId}\0{tc.ToolCallId}";
                    var mergedKind = !string.IsNullOrWhiteSpace(tc.Kind) ? tc.Kind : knownKind;
                    var mergedName = !string.IsNullOrWhiteSpace(tc.Name) ? tc.Name : knownName;
                    if (mergedKind is not null || mergedName is not null)
                    {
                        if (_knownToolCalls.Count >= 512 && !_knownToolCalls.ContainsKey(storeKey))
                        {
                            _knownToolCalls.Clear();
                        }
                        _knownToolCalls[storeKey] = (mergedKind, mergedName);
                    }
                }
                if (!isReplay)
                {
                    foreach (var terminalId in tc.TerminalIds)
                    {
                        TrackTurnTerminal(terminalId, sessionId);
                    }
                }
                Emit(new AcpToolCallEvent(tc)
                {
                    IsReplay = isReplay,
                    SessionId = sessionId,
                    IsToolCallUpdate = kind == "tool_call_update",
                });
                break;
            }
            case "terminal_update":
            {
                if (!isReplay)
                {
                    TrackAgentOwnedTerminalUpdate(upd, sessionId);
                }
                EmitCodexV2TerminalOutput(upd, sessionId, isReplay, append: false);
                break;
            }
            case "terminal_output_chunk":
            {
                EmitCodexV2TerminalOutput(upd, sessionId, isReplay, append: true);
                break;
            }
            case "image_generation_begin":
            case "image_generation_partial":
            case "image_generation_update":
            case "image_generation_end":
            {
                var tc = AcpProtocolParser.ParseImageGenerationNotification(kind, upd, _options.Dialect);
                Emit(new AcpToolCallEvent(tc) { IsReplay = isReplay, SessionId = sessionId });
                break;
            }
            case "plan":
            {
                if (AcpProtocolParser.TryArr(upd, "entries") is { } entries)
                {
                    Emit(new AcpPlanEvent(AcpProtocolParser.ParsePlanEntries(entries)) { IsReplay = isReplay, SessionId = sessionId });
                }
                break;
            }
            case "plan_update":
            {
                if (AcpProtocolParser.TryObj(upd, "plan") is { } plan)
                {
                    var pType = AcpProtocolParser.TryStr(plan, "type");
                    if (pType == "items" && AcpProtocolParser.TryArr(plan, "entries") is { } entries)
                    {
                        Emit(new AcpPlanEvent(AcpProtocolParser.ParsePlanEntries(entries)) { IsReplay = isReplay, SessionId = sessionId });
                    }
                    else if (pType == "markdown" && AcpProtocolParser.TryStr(plan, "content") is { Length: > 0 } md)
                    {
                        Emit(new AcpPlanEvent([], md) { IsReplay = isReplay, SessionId = sessionId });
                    }
                }
                break;
            }
            case "plan_removed":
            {
                Emit(new AcpPlanRemovedEvent { IsReplay = isReplay, SessionId = sessionId });
                break;
            }
            case "usage_update":
            {
                Emit(new AcpUsageEvent(AcpProtocolParser.ParseUsageUpdate(upd)) { SessionId = sessionId });
                break;
            }
            case "available_commands_update":
            case "commands_update":
            {
                if (isChildSession) break;
                if ((AcpProtocolParser.TryArr(upd, "availableCommands") ?? AcpProtocolParser.TryArr(upd, "commands")) is { } cmds)
                {
                    _commands = AcpProtocolParser.ParseAvailableCommands(cmds, _options.Dialect);
                    Emit(new AcpCommandsUpdatedEvent(_commands) { SessionId = sessionId });
                }
                break;
            }
            case "current_mode_update":
            {
                if (isChildSession) break;
                var modeId = AcpProtocolParser.TryStr(upd, "currentModeId");
                if (!string.IsNullOrEmpty(modeId))
                {
                    AcpSessionModeState nextModes;
                    long emitSeq;
                    lock (_stateRevisionGate)
                    {
                        nextModes = WithCurrentModeId(_modes, modeId);
                        _modes = nextModes;
                        _modesAuthoritativeRevision++;
                        emitSeq = Interlocked.Increment(ref _modesSnapshotSeq);
                    }
                    if (Volatile.Read(ref _modesSnapshotSeq) == emitSeq)
                    {
                        Emit(new AcpModesUpdatedEvent(nextModes) { SessionId = sessionId });
                    }
                }
                break;
            }
            case "current_model_update":
            {
                if (isChildSession) break;
                var modelId = AcpProtocolParser.TryStr(upd, "currentModelId") ?? AcpProtocolParser.TryStr(upd, "modelId");
                if (!string.IsNullOrEmpty(modelId))
                {
                    _models ??= new AcpSessionModelState();
                    _models.CurrentModelId = modelId;
                    Emit(new AcpModelsUpdatedEvent(_models) { SessionId = sessionId });
                }
                break;
            }
            case "config_option_update":
            {
                if (AcpProtocolParser.TryArr(upd, "configOptions") is { } opts)
                {
                    var parsed = AcpProtocolParser.ParseConfigOptions(opts);
                    if (isChildSession)
                    {
                        Emit(new AcpConfigOptionsUpdatedEvent(parsed) { IsReplay = isReplay, SessionId = sessionId });
                        break;
                    }
                    long emitSeq;
                    lock (_stateRevisionGate)
                    {
                        ApplyAuthoritativeConfigOptionsLocked(parsed);
                        emitSeq = Interlocked.Increment(ref _configOptionsSnapshotSeq);
                    }
                    if (Volatile.Read(ref _configOptionsSnapshotSeq) == emitSeq)
                    {
                        Emit(new AcpConfigOptionsUpdatedEvent(parsed) { SessionId = sessionId });
                    }
                }
                break;
            }
            case "prompt_suggestions_update":
            {
                if (AcpProtocolParser.TryParsePromptSuggestionsUpdate(upd, out var suggestions))
                {
                    EmitPromptSuggestions(suggestions, sessionId, isReplay);
                }
                break;
            }
            case "session_info_update":
            {
                var info = AcpProtocolParser.ParseSessionInfoUpdate(upd);
                Emit(new AcpSessionInfoUpdatedEvent(info) { SessionId = sessionId });
                if (!string.IsNullOrWhiteSpace(info.Title))
                {
                    Emit(new AcpTitleUpdatedEvent(info.Title.Trim()) { SessionId = sessionId });
                }
                if (AcpProtocolParser.TryExtractPromptSuggestionsFromMeta(info.Meta, out var metaSuggestions))
                {
                    EmitPromptSuggestions(metaSuggestions, sessionId, isReplay);
                }
                if (!isReplay && !isChildSession)
                {
                    EmitSessionInfoNotices(info, sessionId);
                }
                break;
            }
            case "compaction_update":
            case "compaction_summary_chunk":
            {
                var comp = AcpProtocolParser.ParseCompactionUpdate(kind, upd);
                Emit(new AcpCompactionEvent(comp) { IsReplay = isReplay, SessionId = sessionId });
                break;
            }
            case "cursor_update":
            {
                if (AcpProtocolParser.ParseCursorUpdate(upd) is { } cursor)
                {
                    Emit(new AcpCursorUpdatedEvent(cursor) { IsReplay = isReplay, SessionId = sessionId });
                }
                break;
            }
        }
    }

    private static readonly TimeSpan PostCancelGuardWindow = TimeSpan.FromSeconds(15);

    private static readonly TimeSpan[] DefaultPostCancelRetryDelays =
    [
        TimeSpan.FromMilliseconds(150),
        TimeSpan.FromMilliseconds(350),
        TimeSpan.FromMilliseconds(700),
        TimeSpan.FromMilliseconds(1200),
    ];

    private static readonly TimeSpan[] DefaultSessionBusyRetryDelays =
    [
        TimeSpan.FromMilliseconds(400),
        TimeSpan.FromMilliseconds(800),
        TimeSpan.FromMilliseconds(1200),
    ];

    private void EmitSessionInfoNotices(AcpSessionInfoUpdate info, string? sessionId)
    {
        var candidates = _options.Dialect.ExtractSessionInfoNotices(info);
        if (candidates.Count == 0) return;

        List<AcpSessionNotice>? toEmit = null;
        lock (_stateRevisionGate)
        {
            for (var i = 0; i < candidates.Count; i++)
            {
                var candidate = candidates[i];
                if (candidate.Notice is null || string.IsNullOrEmpty(candidate.Fingerprint))
                {
                    _sessionInfoNoticeFingerprints.Remove(candidate.Key);
                    continue;
                }
                if (_sessionInfoNoticeFingerprints.TryGetValue(candidate.Key, out var previous)
                    && string.Equals(previous, candidate.Fingerprint, StringComparison.Ordinal))
                {
                    continue;
                }
                _sessionInfoNoticeFingerprints[candidate.Key] = candidate.Fingerprint;
                (toEmit ??= []).Add(candidate.Notice);
            }
        }

        if (toEmit is null) return;
        for (var i = 0; i < toEmit.Count; i++)
        {
            var notice = toEmit[i];
            if (notice.Severity is "warning" or "error")
            {
                Emit(new AcpDiagnosticEvent($"ACP session {notice.Severity}: {notice.FormatDisplayText()}"));
            }
            Emit(new AcpSessionNoticeEvent(notice) { SessionId = sessionId });
        }
    }

    private void EmitPromptSuggestions(IReadOnlyList<string> suggestions, string? sessionId, bool isReplay)
    {
        var activeSeq = Volatile.Read(ref _v2PromptSeq);
        var idleSeq = Volatile.Read(ref _v2IdleSeq);
        var afterV2Idle = !isReplay && _initialized?.UsesV2WireFormat == true
            && sessionId is not null && sessionId == _started?.SessionId
            && activeSeq > 0 && idleSeq == activeSeq
            && string.Equals(Volatile.Read(ref _v2IdleSessionId), sessionId, StringComparison.Ordinal);
        var v1ActiveSeq = Volatile.Read(ref _v1PromptSeq);
        var v1SettledSeq = Volatile.Read(ref _v1SettledSeq);
        var afterV1PromptResponse = !isReplay && _initialized?.UsesV2WireFormat != true
            && sessionId is not null && sessionId == _started?.SessionId
            && v1ActiveSeq > 0 && v1SettledSeq == v1ActiveSeq
            && string.Equals(Volatile.Read(ref _v1SettledSessionId), sessionId, StringComparison.Ordinal);
        Emit(new AcpPromptSuggestionsUpdatedEvent(suggestions)
        {
            SessionId = sessionId,
            IsReplay = isReplay,
            AfterV2Idle = afterV2Idle,
            AfterV1PromptResponse = afterV1PromptResponse,
        });
    }

    private void TriggerPullPromptSuggestionsIfSupported(string sessionId, bool isV2, long v2PromptSeq, long v1PromptSeq)
    {
        if (!_options.EnablePromptSuggestions || _peer.IsClosed)
        {
            return;
        }

        long generation;
        AcpPromptSuggestionPullRequest? pullRequest;
        CancellationTokenSource cts;
        lock (_pullPromptSuggestionGate)
        {
            if (_disposed || _peer.IsClosed)
            {
                return;
            }
            generation = Interlocked.Increment(ref _pullPromptSuggestionGeneration);
            pullRequest = _options.Dialect.BuildPromptSuggestionPullRequest(sessionId, generation);
            if (pullRequest is null)
            {
                return;
            }
            if (_pullPromptSuggestionCts is { } previous)
            {
                _pullPromptSuggestionCts = null;
                try { previous.Cancel(); } catch (ObjectDisposedException) { }
            }
            cts = new CancellationTokenSource();
            _pullPromptSuggestionCts = cts;
        }

        _ = PullPromptSuggestionsAsync(pullRequest, sessionId, generation, isV2, v2PromptSeq, v1PromptSeq, cts);
    }

    private async Task PullPromptSuggestionsAsync(
        AcpPromptSuggestionPullRequest pullRequest,
        string sessionId,
        long generation,
        bool isV2,
        long v2PromptSeq,
        long v1PromptSeq,
        CancellationTokenSource cts)
    {
        try
        {
            var timeout = pullRequest.Timeout ?? TimeSpan.FromSeconds(15);
            var response = await _peer.RequestAsync(pullRequest.Method, pullRequest.Params, timeout, cts.Token).ConfigureAwait(false);
            if (cts.IsCancellationRequested || _peer.IsClosed)
            {
                return;
            }
            if (Volatile.Read(ref _pullPromptSuggestionGeneration) != generation
                || !string.Equals(_started?.SessionId, sessionId, StringComparison.Ordinal))
            {
                return;
            }
            if (isV2)
            {
                if (Volatile.Read(ref _v2PromptSeq) != v2PromptSeq || Volatile.Read(ref _v2IdleSeq) != v2PromptSeq)
                {
                    return;
                }
            }
            else if (Volatile.Read(ref _v1PromptSeq) != v1PromptSeq || Volatile.Read(ref _v1SettledSeq) != v1PromptSeq)
            {
                return;
            }

            if (_options.Dialect.TryParsePromptSuggestionPullResponse(response, generation, out var suggestions))
            {
                EmitPromptSuggestions(suggestions, sessionId, isReplay: false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (AcpConnectionClosedException)
        {
        }
        catch (Exception ex) when (ex is AcpException or JsonException)
        {
            Emit(new AcpDiagnosticEvent($"Follow-up prompt suggestion request '{pullRequest.Method}' failed: {ex.Message}"));
        }
        finally
        {
            lock (_pullPromptSuggestionGate)
            {
                if (ReferenceEquals(_pullPromptSuggestionCts, cts))
                {
                    _pullPromptSuggestionCts = null;
                }
            }
            cts.Dispose();
        }
    }

    private void CancelPendingPullPromptSuggestion(bool markDisposed = false)
    {
        lock (_pullPromptSuggestionGate)
        {
            if (markDisposed)
            {
                _disposed = true;
            }
            Interlocked.Increment(ref _pullPromptSuggestionGeneration);
            if (_pullPromptSuggestionCts is { } cts)
            {
                _pullPromptSuggestionCts = null;
                try { cts.Cancel(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private bool IsChildSessionId(string? sessionId)
    {
        var root = _started?.SessionId ?? _loadingSessionId;
        return !string.IsNullOrWhiteSpace(root)
            && !string.IsNullOrWhiteSpace(sessionId)
            && !string.Equals(sessionId, root, StringComparison.Ordinal);
    }

    private bool IsKnownSessionId(string sessionId)
    {
        var root = _started?.SessionId ?? _loadingSessionId;
        return string.Equals(sessionId, root, StringComparison.Ordinal)
            || _knownChildSessionIds.ContainsKey(sessionId);
    }

    private static bool IsTurnScopedSessionUpdate(string kind) => kind is
        "agent_message_chunk"
        or "agent_thought_chunk"
        or "tool_call"
        or "tool_call_update"
        or "image_generation_begin"
        or "image_generation_partial"
        or "image_generation_update"
        or "image_generation_end"
        or "plan"
        or "plan_update"
        or "plan_removed"
        or "compaction_update"
        or "compaction_summary_chunk";

    private static bool IsPromptBusyError(AcpRpcException ex)
    {
        if (IsSessionBusyError(ex))
        {
            return true;
        }
        var combined = ExtractDetailedErrorMessage(ex);
        return combined.Contains("already has an active prompt", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("already has an active turn", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("prompt already in progress", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("turn already in progress", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("session is busy", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("another prompt is", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("concurrent prompt", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("already processing", StringComparison.OrdinalIgnoreCase)
            || (combined.Contains("in progress", StringComparison.OrdinalIgnoreCase)
                && (combined.Contains("prompt", StringComparison.OrdinalIgnoreCase)
                    || combined.Contains("turn", StringComparison.OrdinalIgnoreCase)
                    || combined.Contains("cancel", StringComparison.OrdinalIgnoreCase)))
            || ((combined.Contains("cancelling", StringComparison.OrdinalIgnoreCase)
                    || combined.Contains("canceling", StringComparison.OrdinalIgnoreCase))
                && (combined.Contains("session", StringComparison.OrdinalIgnoreCase)
                    || combined.Contains("prompt", StringComparison.OrdinalIgnoreCase)
                    || combined.Contains("turn", StringComparison.OrdinalIgnoreCase)));
    }

    private static bool IsSessionBusyError(AcpRpcException ex)
    {
        if (ex.Code == -32015)
        {
            return true;
        }
        if (ex.ErrorData is { ValueKind: JsonValueKind.Object } data)
        {
            var reason = AcpProtocolParser.TryStr(data, "reason");
            if (string.Equals(reason, "thread_active_writer", StringComparison.OrdinalIgnoreCase)
                || string.Equals(reason, "session_locked", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            var cognitionKind = AcpProtocolParser.TryStr(data, "cognition.ai/errorKind");
            if (string.Equals(cognitionKind, "session_locked", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            var details = AcpProtocolParser.TryStr(data, "details");
            if (!string.IsNullOrEmpty(details)
                && (details.Contains("already has an active writer", StringComparison.OrdinalIgnoreCase)
                    || details.Contains("already open in another process", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }
        return ex.Message.Contains("already has an active writer", StringComparison.OrdinalIgnoreCase)
            || ex.Message.Contains("in use by another Codex client", StringComparison.OrdinalIgnoreCase)
            || ex.Message.Contains("already open in another process", StringComparison.OrdinalIgnoreCase)
            || ex.Message.Contains("session is locked", StringComparison.OrdinalIgnoreCase);
    }

    private bool TryPrepareMcpFallback(
        JsonArray currentMcpServers,
        AcpRpcException ex,
        string rpcMethod,
        Dictionary<string, string> droppedMcpReasons,
        out JsonArray fallbackServers)
    {
        if (currentMcpServers.Count == 0)
        {
            fallbackServers = currentMcpServers;
            return false;
        }

        if (_options.Dialect.DropFailedMcpServersOnStartup
            && IsMcpServerStartupError(ex)
            && TryCreateMcpStartupFallbackServers(currentMcpServers, ex, out fallbackServers, out var failureSummary))
        {
            RecordDroppedMcpServers(currentMcpServers, fallbackServers, droppedMcpReasons, $"MCP server startup failed: {failureSummary}");
            Emit(new AcpDiagnosticEvent(
                $"{rpcMethod} failed to start MCP server(s) ({failureSummary}); retrying {rpcMethod} without the failed MCP server(s) " +
                $"({currentMcpServers.Count} -> {fallbackServers.Count})."));
            return true;
        }

        if (IsNonAbsoluteMcpCommandError(ex)
            && TryCreateNonAbsoluteMcpCommandFallbackServers(currentMcpServers, ex, out fallbackServers, out var skippedSummary))
        {
            RecordDroppedMcpServers(currentMcpServers, fallbackServers, droppedMcpReasons, $"Rejected non-absolute command: {skippedSummary}");
            Emit(new AcpDiagnosticEvent(
                $"{rpcMethod} rejected non-absolute MCP server command ({skippedSummary}); retrying {rpcMethod} without unresolved MCP server(s) " +
                $"({currentMcpServers.Count} -> {fallbackServers.Count})."));
            return true;
        }

        fallbackServers = currentMcpServers;
        return false;
    }

    private static void RecordDroppedMcpServers(
        JsonArray before,
        JsonArray after,
        Dictionary<string, string> droppedReasons,
        string reason)
    {
        HashSet<string> surviving = [with(StringComparer.OrdinalIgnoreCase)];
        foreach (var node in after)
        {
            var name = TryGetMcpServerName(node);
            if (!string.IsNullOrEmpty(name)) surviving.Add(name);
        }
        foreach (var node in before)
        {
            var name = TryGetMcpServerName(node);
            if (!string.IsNullOrEmpty(name) && !surviving.Contains(name))
            {
                droppedReasons.TryAdd(name, reason);
            }
        }
    }

    private static List<AcpMcpAttachmentStatus> BuildFinalMcpReport(
        IReadOnlyList<AcpMcpAttachmentStatus> initialReport,
        JsonArray finalMcpServers,
        IReadOnlyDictionary<string, string> droppedReasons)
    {
        if (initialReport.Count == 0) return [];
        HashSet<string> surviving = [with(StringComparer.OrdinalIgnoreCase)];
        foreach (var node in finalMcpServers)
        {
            var name = TryGetMcpServerName(node);
            if (!string.IsNullOrEmpty(name)) surviving.Add(name);
        }

        var result = new List<AcpMcpAttachmentStatus>(initialReport.Count);
        foreach (var entry in initialReport)
        {
            if (entry.State == AcpMcpAttachmentState.Loaded && !surviving.Contains(entry.Name))
            {
                droppedReasons.TryGetValue(entry.Name, out var reason);
                result.Add(entry with
                {
                    State = AcpMcpAttachmentState.FailedAndDropped,
                    Reason = reason ?? "Dropped during MCP startup fallback.",
                });
            }
            else
            {
                result.Add(entry);
            }
        }
        return result;
    }

    private static bool IsNonAbsoluteMcpCommandError(AcpRpcException ex)
    {
        var combined = ExtractDetailedErrorMessage(ex);
        return combined.Contains("MCP server command must be an absolute path", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryCreateNonAbsoluteMcpCommandFallbackServers(
        JsonArray servers,
        AcpRpcException ex,
        out JsonArray fallbackServers,
        out string skippedSummary)
    {
        var rejectedCommand = TryExtractRejectedNonAbsoluteCommand(ex);

        fallbackServers = new JsonArray();
        var skipped = new List<string>();
        var removedAny = false;
        foreach (var server in servers)
        {
            var command = TryGetMcpServerCommand(server);
            if (command is not null)
            {
                var matchesReported = rejectedCommand is not null
                    && string.Equals(command, rejectedCommand, StringComparison.Ordinal);
                var isNonAbsolute = !Path.IsPathFullyQualified(command) && !command.StartsWith('/');
                if (matchesReported || isNonAbsolute)
                {
                    var name = TryGetMcpServerName(server);
                    skipped.Add(string.IsNullOrEmpty(name) ? command : $"{name} ({command})");
                    removedAny = true;
                    continue;
                }
            }
            fallbackServers.Add(server?.DeepClone());
        }

        skippedSummary = skipped.Count == 0 ? rejectedCommand ?? "unknown" : string.Join(", ", skipped);
        return removedAny;
    }

    private static string? TryExtractRejectedNonAbsoluteCommand(AcpRpcException ex)
    {
        const string marker = "MCP server command must be an absolute path:";

        static string? ExtractFrom(string? text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }
            var markerIdx = text.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (markerIdx < 0)
            {
                return null;
            }
            var tail = text[(markerIdx + marker.Length)..].Trim();
            var lineEnd = tail.IndexOfAny(['\r', '\n']);
            if (lineEnd >= 0)
            {
                tail = tail[..lineEnd].Trim();
            }
            return string.IsNullOrEmpty(tail) ? null : tail;
        }

        if (ex.ErrorData is { } data && ExtractFrom(ExtractErrorDataText(data)) is { } fromData)
        {
            return fromData;
        }
        return ExtractFrom(ex.Message);
    }

    private static string? TryGetMcpServerCommand(JsonNode? server)
    {
        if (server is not JsonObject obj
            || !obj.TryGetPropertyValue("command", out var cmdNode)
            || cmdNode is not JsonValue value
            || !value.TryGetValue<string>(out var command))
        {
            return null;
        }
        return command;
    }

    private static bool IsMcpServerStartupError(AcpRpcException ex)
    {
        if (ex.ErrorData is { ValueKind: JsonValueKind.Object } data)
        {
            var reason = AcpProtocolParser.TryStr(data, "reason");
            if (string.Equals(reason, "mcp_server_start_failed", StringComparison.OrdinalIgnoreCase)
                || string.Equals(reason, "mcp_start_timeout", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        var combined = ExtractDetailedErrorMessage(ex);
        return combined.Contains("mcp_server_start_failed", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("MCP server startup failed", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("mcp_start_timeout", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("MCP servers did not become ready in time", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryCreateMcpStartupFallbackServers(
        JsonArray servers,
        AcpRpcException ex,
        out JsonArray fallbackServers,
        out string failureSummary)
    {
        var failures = ExtractMcpStartupFailures(ex);
        fallbackServers = new JsonArray();
        failureSummary = failures.Count == 0
            ? "no per-server details"
            : string.Join(", ", failures.Select(f =>
                string.IsNullOrWhiteSpace(f.ErrorCode)
                    ? $"{f.Name} [{f.State ?? "failed"}]"
                    : $"{f.Name} [{f.State ?? "failed"}, errorCode={f.ErrorCode}]"));

        if (failures.Count == 0)
        {
            // Some agents report the startup class without naming the server. Keeping the session usable is safer
            // than failing the whole session; the diagnostic above records that MCP was disabled for this attempt.
            return true;
        }

        var failedNames = new HashSet<string>(failures.Select(f => f.Name), StringComparer.Ordinal);
        var removedAny = false;
        foreach (var server in servers)
        {
            var name = TryGetMcpServerName(server);
            if (!string.IsNullOrEmpty(name) && failedNames.Contains(name))
            {
                removedAny = true;
                continue;
            }
            fallbackServers.Add(server?.DeepClone());
        }
        return removedAny;
    }

    private static string? TryGetMcpServerName(JsonNode? server)
    {
        if (server is not JsonObject obj
            || !obj.TryGetPropertyValue("name", out var nameNode)
            || nameNode is not JsonValue value
            || !value.TryGetValue<string>(out var name))
        {
            return null;
        }
        return name;
    }

    private static IReadOnlyList<(string Name, string? State, string? ErrorCode)> ExtractMcpStartupFailures(AcpRpcException ex)
    {
        if (ex.ErrorData is not { ValueKind: JsonValueKind.Object } data
            || !data.TryGetProperty("servers", out var serversElement)
            || serversElement.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var failures = new List<(string Name, string? State, string? ErrorCode)>();
        foreach (var entry in serversElement.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object
                || !entry.TryGetProperty("name", out var nameElement)
                || nameElement.ValueKind != JsonValueKind.String)
            {
                continue;
            }
            var name = nameElement.GetString();
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }
            var state = entry.TryGetProperty("state", out var stateElement) && stateElement.ValueKind == JsonValueKind.String
                ? stateElement.GetString()
                : null;
            // Timeout/startup snapshots may include already-ready servers alongside stuck ones; keep ready servers.
            if (string.Equals(state, "READY", StringComparison.OrdinalIgnoreCase)
                || string.Equals(state, "CONNECTED", StringComparison.OrdinalIgnoreCase)
                || string.Equals(state, "RUNNING", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            var errorCode = entry.TryGetProperty("errorCode", out var errorCodeElement) && errorCodeElement.ValueKind == JsonValueKind.String
                ? errorCodeElement.GetString()
                : null;
            failures.Add((name, state, errorCode));
        }
        return failures;
    }

    private static bool IsNonFallbackLoadError(AcpRpcException ex)
    {
        if (IsSessionNotFoundError(ex))
        {
            return false;
        }
        string? details = null;
        if (ex.ErrorData is { ValueKind: JsonValueKind.Object } data)
        {
            var reason = AcpProtocolParser.TryStr(data, "reason");
            if (string.Equals(reason, "archived", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            details = ExtractErrorDataText(data);
        }
        else if (ex.ErrorData is { ValueKind: JsonValueKind.String } strData)
        {
            details = strData.GetString();
        }
        var combined = string.IsNullOrEmpty(details) ? ex.Message : $"{ex.Message} {details}";
        return combined.Contains("model provider", StringComparison.OrdinalIgnoreCase)
            && combined.Contains("no longer configured", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsSessionNotFoundError(AcpRpcException ex)
    {
        if (ex.Code == -32002)
        {
            return true;
        }

        string? reason = null;
        string? details = null;
        if (ex.ErrorData is { ValueKind: JsonValueKind.Object } data)
        {
            reason = AcpProtocolParser.TryStr(data, "reason") ?? AcpProtocolParser.TryStr(data, "code");
            details = ExtractErrorDataText(data);
        }
        else if (ex.ErrorData is { ValueKind: JsonValueKind.String } strData)
        {
            details = strData.GetString();
        }

        if (!string.IsNullOrWhiteSpace(reason)
            && (string.Equals(reason, "session_not_found", StringComparison.OrdinalIgnoreCase)
                || string.Equals(reason, "session-not-found", StringComparison.OrdinalIgnoreCase)
                || string.Equals(reason, "not_found", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        var combined = string.IsNullOrEmpty(details) ? ex.Message : $"{ex.Message} {details}";
        return combined.Contains("session not found", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("no session found", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("unknown session", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("session does not exist", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("session doesn't exist", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("session_not_found", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("session-not-found", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("no rollout found", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("rollout not found", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("conversation not found", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("thread not found", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("session expired", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("invalid session", StringComparison.OrdinalIgnoreCase)
            || (combined.Contains("session", StringComparison.OrdinalIgnoreCase)
                && (combined.Contains("not found", StringComparison.OrdinalIgnoreCase)
                    || combined.Contains("enoent", StringComparison.OrdinalIgnoreCase)
                    || combined.Contains("no such file", StringComparison.OrdinalIgnoreCase)));
    }

    private static string? ExtractErrorDataText(JsonElement data)
    {
        if (data.ValueKind == JsonValueKind.String)
        {
            return data.GetString();
        }
        if (data.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        var direct = AcpProtocolParser.TryStr(data, "details")
            ?? AcpProtocolParser.TryStr(data, "additionalDetails")
            ?? AcpProtocolParser.TryStr(data, "message")
            ?? AcpProtocolParser.TryStr(data, "error")
            ?? AcpProtocolParser.TryStr(data, "cause");
        if (!string.IsNullOrWhiteSpace(direct))
        {
            return direct;
        }
        foreach (var nestedKey in (ReadOnlySpan<string>)["details", "error", "cause"])
        {
            if (data.TryGetProperty(nestedKey, out var nested) && nested.ValueKind == JsonValueKind.Object)
            {
                var nestedText = AcpProtocolParser.TryStr(nested, "message")
                    ?? AcpProtocolParser.TryStr(nested, "details")
                    ?? AcpProtocolParser.TryStr(nested, "error");
                if (!string.IsNullOrWhiteSpace(nestedText))
                {
                    return nestedText;
                }
            }
        }
        return AcpProtocolParser.TryStr(data, "reason");
    }

    private static string ExtractDetailedErrorMessage(AcpRpcException ex)
    {
        if (ex.ErrorData is { } data)
        {
            var details = ExtractErrorDataText(data);
            if (!string.IsNullOrWhiteSpace(details))
            {
                var trimmed = details.Trim();
                if (string.IsNullOrWhiteSpace(ex.Message)
                    || string.Equals(ex.Message, "Internal error", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(ex.Message, "Invalid request", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(ex.Message, "ACP RPC error", StringComparison.OrdinalIgnoreCase))
                {
                    return trimmed;
                }
                if (!ex.Message.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    return $"{ex.Message} ({trimmed})";
                }
            }
        }
        return ex.Message;
    }

    private static AcpRpcException EnrichRpcError(AcpRpcException ex)
    {
        var detailed = ExtractDetailedErrorMessage(ex);
        return string.Equals(detailed, ex.Message, StringComparison.Ordinal)
            ? ex
            : new AcpRpcException(ex.Code, detailed, ex.ErrorData);
    }

    private static bool IsWireLoggingEnvEnabled()
    {
        var val = Environment.GetEnvironmentVariable("OCTOPUS_ACP_WIRE_LOG");
        return !string.IsNullOrWhiteSpace(val)
            && (val.Equals("1", StringComparison.OrdinalIgnoreCase)
                || val.Equals("true", StringComparison.OrdinalIgnoreCase)
                || val.Equals("yes", StringComparison.OrdinalIgnoreCase));
    }

    private void EmitWireTrace(string direction, string rawJson, string? wireFile)
    {
        var line = $"[ACP {direction}] {SanitizeWireMessage(rawJson)}";
        try { _options.OnWireLog?.Invoke(line); } catch { }
        if (!string.IsNullOrWhiteSpace(wireFile))
        {
            try
            {
                File.AppendAllText(wireFile, $"{DateTimeOffset.UtcNow:O} {line}{Environment.NewLine}");
            }
            catch { /* Opt-in file logging cannot break protocol traffic. */ }
        }
        Emit(new AcpDiagnosticEvent(AcpSignInUrlRedactor.Redact(line)));
    }

    internal static string SanitizeWireMessage(string rawJson, int maxLength = 2048)
    {
        if (string.IsNullOrEmpty(rawJson)) return "";
        string sanitized;
        try
        {
            using var document = JsonDocument.Parse(rawJson);
            sanitized = SerializeSanitizedJson(document.RootElement);
        }
        catch
        {
            sanitized = AcpSignInUrlRedactor.Redact(rawJson);
        }
        if (sanitized.Length > maxLength)
        {
            return sanitized[..maxLength] + $"… ({sanitized.Length} chars)";
        }
        return sanitized;
    }

    private static string SerializeSanitizedJson(JsonElement root)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteSanitizedJsonElement(root, writer);
            writer.Flush();
        }
        return System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteSanitizedJsonElement(JsonElement element, Utf8JsonWriter writer)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var redactNamedValue = false;
                foreach (var property in element.EnumerateObject())
                {
                    if (property.NameEquals("name")
                        && property.Value.ValueKind == JsonValueKind.String
                        && IsSensitiveKey(property.Value.GetString() ?? ""))
                    {
                        redactNamedValue = true;
                        break;
                    }
                }

                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject())
                {
                    writer.WritePropertyName(AcpSignInUrlRedactor.Redact(property.Name));
                    if ((redactNamedValue && property.NameEquals("value")) || IsSensitiveKey(property.Name))
                    {
                        writer.WriteStringValue("[REDACTED]");
                    }
                    else
                    {
                        WriteSanitizedJsonElement(property.Value, writer);
                    }
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteSanitizedJsonElement(item, writer);
                }
                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                writer.WriteStringValue(AcpSignInUrlRedactor.Redact(element.GetString()));
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }

    private static bool IsSensitiveKey(string key) =>
        key.Contains("authorization", StringComparison.OrdinalIgnoreCase)
        || key.Contains("token", StringComparison.OrdinalIgnoreCase)
        || key.Contains("secret", StringComparison.OrdinalIgnoreCase)
        || key.Contains("api_key", StringComparison.OrdinalIgnoreCase)
        || key.Contains("api-key", StringComparison.OrdinalIgnoreCase)
        || key.Contains("apikey", StringComparison.OrdinalIgnoreCase)
        || key.Contains("password", StringComparison.OrdinalIgnoreCase)
        || key.Contains("cookie", StringComparison.OrdinalIgnoreCase);

    private void HandleNonJsonStdoutLine(string line)
    {
        var handling = _options.Dialect.ClassifyNonJsonStdoutLine(line);
        if (handling?.FatalErrorMessage is { Length: > 0 } fatal)
        {
            if (!string.IsNullOrWhiteSpace(handling.DiagnosticReplacement))
            {
                Emit(new AcpDiagnosticEvent(handling.DiagnosticReplacement));
            }
            _peer.Close(new AcpConnectionClosedException(fatal));
            return;
        }
        if (handling?.RedactFromDiagnostics == true)
        {
            if (!string.IsNullOrWhiteSpace(handling.DiagnosticReplacement))
            {
                Emit(new AcpDiagnosticEvent(handling.DiagnosticReplacement));
            }
            return;
        }
        Emit(new AcpDiagnosticEvent(AcpSignInUrlRedactor.Redact(line)));
    }

    private void Emit(AcpRuntimeEvent evt)
    {
        try { EventReceived?.Invoke(evt); }
        catch { /* Listeners cannot break notification dispatch. */ }
    }

    private sealed class CancelDeliveryTracker : IDisposable
    {
        private const int MaxTimerDelayMilliseconds = int.MaxValue - 1;

        private sealed class PendingCancel(int scope, long dueAtTimestamp)
        {
            public int Scope { get; } = scope;
            public long DueAtTimestamp { get; } = dueAtTimestamp;
        }

        private readonly object _gate = new();
        private readonly Dictionary<int, PendingCancel> _pending = [];
        private readonly TimeSpan _timeout;
        private readonly bool _trackingTime;
        private readonly long _timeoutTimestampDelta;
        private Timer? _timer;
        private bool _stopped;
        private bool _disposed;

        public CancelDeliveryTracker(TimeSpan timeout)
        {
            _timeout = timeout;
            _trackingTime = timeout > TimeSpan.Zero;
            if (_trackingTime)
            {
                var clampedMs = ClampDelayMilliseconds(timeout.TotalMilliseconds);
                _timeoutTimestampDelta = (long)Math.Ceiling(clampedMs * (Stopwatch.Frequency / 1000.0));
            }
        }

        public event Action<Exception>? Expired;

        public bool TryBegin(int scope, out Action? onWritten)
        {
            onWritten = null;
            PendingCancel pending;
            lock (_gate)
            {
                if (_stopped || _disposed || _pending.ContainsKey(scope)) return false;
                var dueAt = 0L;
                if (_trackingTime)
                {
                    var now = Stopwatch.GetTimestamp();
                    dueAt = now <= long.MaxValue - _timeoutTimestampDelta ? now + _timeoutTimestampDelta : long.MaxValue;
                }
                pending = new PendingCancel(scope, dueAt);
                _pending.Add(scope, pending);
                if (_trackingTime)
                {
                    _timer ??= new Timer(
                        static state => ((CancelDeliveryTracker)state!).OnTimer(),
                        this,
                        Timeout.Infinite,
                        Timeout.Infinite);
                    RescheduleTimerLocked();
                }
            }
            onWritten = () => Complete(pending);
            return true;
        }

        public void CancelScope(int scope)
        {
            lock (_gate)
            {
                if (!_pending.Remove(scope)) return;
                RescheduleTimerLocked();
            }
        }

        public void CancelPending()
        {
            lock (_gate)
            {
                _pending.Clear();
                _stopped = true;
                TryChangeTimerLocked(Timeout.Infinite);
            }
        }

        public void Dispose()
        {
            Timer? timer;
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                _stopped = true;
                _pending.Clear();
                timer = _timer;
                _timer = null;
            }
            timer?.Dispose();
        }

        private void Complete(PendingCancel pending)
        {
            lock (_gate)
            {
                if (!_pending.Remove(pending.Scope, out var current) || !ReferenceEquals(current, pending)) return;
                RescheduleTimerLocked();
            }
        }

        private void RescheduleTimerLocked()
        {
            if (_timer is null) return;
            if (_stopped || _disposed || _pending.Count == 0)
            {
                TryChangeTimerLocked(Timeout.Infinite);
                return;
            }
            var now = Stopwatch.GetTimestamp();
            var earliest = _pending.Values.MinBy(item => item.DueAtTimestamp);
            if (earliest is null)
            {
                TryChangeTimerLocked(Timeout.Infinite);
                return;
            }
            var remainingMs = earliest.DueAtTimestamp <= now
                ? 0
                : Math.Max(1, ClampDelayMilliseconds((earliest.DueAtTimestamp - now) * 1000.0 / Stopwatch.Frequency));
            TryChangeTimerLocked(remainingMs);
        }

        private void TryChangeTimerLocked(int dueTimeMs)
        {
            if (_timer is null) return;
            try
            {
                _ = _timer.Change(dueTimeMs, Timeout.Infinite);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private void OnTimer()
        {
            List<PendingCancel>? expired = null;
            lock (_gate)
            {
                if (_stopped || _disposed) return;
                var now = Stopwatch.GetTimestamp();
                foreach (var item in _pending.Values)
                {
                    if (item.DueAtTimestamp <= now)
                    {
                        expired ??= [];
                        expired.Add(item);
                    }
                }
                if (expired is not null)
                {
                    foreach (var item in expired)
                    {
                        _pending.Remove(item.Scope);
                    }
                }
                RescheduleTimerLocked();
            }

            if (expired is null) return;
            foreach (var _ in expired)
            {
                try
                {
                    Expired?.Invoke(new AcpConnectionClosedException(
                        $"Cancel request could not be delivered to the ACP transport within {_timeout.TotalSeconds:0.#} seconds; closing the session process."));
                }
                catch { }
            }
        }

        private static int ClampDelayMilliseconds(double milliseconds)
        {
            if (double.IsNaN(milliseconds) || milliseconds <= 0) return 0;
            if (double.IsPositiveInfinity(milliseconds) || milliseconds >= MaxTimerDelayMilliseconds)
            {
                return MaxTimerDelayMilliseconds;
            }
            var ceiled = Math.Ceiling(milliseconds);
            return ceiled >= MaxTimerDelayMilliseconds ? MaxTimerDelayMilliseconds : (int)ceiled;
        }
    }
}
