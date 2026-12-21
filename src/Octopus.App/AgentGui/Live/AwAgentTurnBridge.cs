using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using Octopus.Acp.Client;
using Octopus.Acp.Protocol;
using Octopus.Agents.Sessions;
using Octopus.App.Activity;
using Octopus.App.Common.Icons;
using Octopus.App.Localization;
using Octopus.App.Platform;
using Octopus.Core.Agents;
using Octopus.Git;
using StreamMark.AwAUI;
using StreamMark.AwAUI.Extensions;

namespace Octopus.App.AgentGui.Live;

/// <summary>Tracks how the current timeline messages were populated so late ACP replays never duplicate or wipe history.</summary>
public enum AwTimelineHydrationSource
{
    None,
    SavedMultiAgentTimeline,
    LocalTranscript,
    LiveAcp,
}

/// <summary>
/// Unified FIFO event pump and state mutator bridging <see cref="AcpRuntimeEvent"/> streams and interactive
/// approval callbacks into <see cref="AwAgentGuiTabState"/> without rebuilding parent timeline containers.
/// Implements turn/idle epoch tracking, #405 trailing late-event dropping, streaming <see cref="MarkdownStream"/>
/// updates, tool/diff/terminal projection, Plan/Tool/UserInput/URL approval cards with timeout/cancellation,
/// and full <see cref="AwActivityTrayState"/> lifecycle management.
/// </summary>
public sealed class AwAgentTurnBridge : IDisposable
{
    private enum QueuedEventKind
    {
        TextDelta,
        ToolStdoutDelta,
        RuntimeEvent,
        BarrierAction,
    }

    private sealed class QueuedUiEvent
    {
        public QueuedEventKind Kind;
        public long SessionGeneration;
        public long TurnEpoch;
        public bool IsTurnScoped;
        public bool IsReplay;
        public string? Channel;
        public string? MessageId;
        public string? SessionId;
        public string? ToolCallId;
        public bool IsTerminalOutput;
        public StringBuilder? TextBuffer;
        public AcpRuntimeEvent? RuntimeEvent;
        public Action? BarrierAction;
    }

    private sealed class PendingApprovalEntry
    {
        public required AwApprovalCardState Card { get; init; }

        public required Action<string> CancelAction { get; init; }
    }

    public const int MaxToolOutputChars = 64 * 1024;
    public const int MaxToolStderrChars = 32 * 1024;
    public const int MaxToolDiffLines = 400;
    public const int MaxToolDiffTextChars = 256 * 1024;
    public const int MaxThinkingChars = 64 * 1024;
    public const int MaxRetainedCompletedStreams = 2;
    public const int MaxEditedContextChars = 24_000;
    public const int MaxSubagentTraceLines = 200;
    private const int MaxWarmDeltaPushChars = 4_096;
    private static readonly TimeSpan ThinkingFlushInterval = TimeSpan.FromMilliseconds(120);

    private sealed class ImpactedFileDetail
    {
        public required string DisplayPath { get; set; }

        public string Status { get; set; } = "M";

        public string? DiffOriginal { get; set; }

        public string? DiffModified { get; set; }

        public long Sequence { get; set; }
    }

    private readonly AwAgentGuiTabState _state;
    private readonly AwUiDispatcher? _dispatcher;
    private readonly MarkdownServices _markdownServices;
    private readonly TimeProvider _timeProvider;
    private readonly object _queueGate = new();
    private readonly object _replayGate = new();
    private readonly List<AcpRuntimeEvent> _replayBuffer = [];
    private readonly Dictionary<(string StepId, string Path), (int Added, int Removed)> _impactedDiffStats = new();
    private readonly Dictionary<string, ImpactedFileDetail> _impactedFileDetails = new(StringComparer.Ordinal);
    private long _impactedFileSequence;
    private readonly List<string> _effortOptionValues = [];
    private readonly List<MarkdownStream> _ownedStreams = [];
    private readonly Queue<(AwTimelineMessageItem Item, MarkdownStream Stream)> _completedStreams = new();
    private readonly Dictionary<string, StringBuilder> _activeToolOutputBuffers = new(StringComparer.Ordinal);
    private readonly HashSet<string> _spilledToolOutputIds = new(StringComparer.Ordinal);
    private readonly AwToolOutputSpillStore _outputSpillStore = new();
    private readonly HashSet<string> _autonomousTurnTaskIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _trackedSubagentToolIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _subagentChildSessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PendingApprovalEntry> _pendingApprovals = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Action> _pendingUrlServerCompletions = new(StringComparer.Ordinal);

    private List<QueuedUiEvent> _eventQueue = [];
    private List<QueuedUiEvent> _drainBuffer = [];
    private bool _flushPosted;

    private long _sessionGeneration;
    private long _replayGeneration;
    private bool _acceptReplay;
    private bool _replaceHydratedOnReplay;
    private bool _replayWindowOpen;
    private long _turnEpochCounter;
    private long _currentTurnEpoch;
    private long _uiActiveTurnEpoch;
    private long _cancelledTurnEpoch;
    private int _protocolVersion = AcpProtocolConstants.DefaultPreferredProtocolVersion;
    private bool _v2AutonomousTurnActive;
    private bool _hasSettledTurn;
    private bool _syncingComposer;
    private long _droppedTrailingEventCount;
    private int _sequenceCounter;

    private AgentDefinition? _agentDefinition;
    private AcpSessionModeState? _lastSessionModes;
    private AcpSessionModelState? _lastSessionModels;
    private IReadOnlyList<AcpSessionConfigOption> _lastConfigOptions = [];

    private AwTimelineMessageItem? _activeAssistantItem;
    private StringBuilder? _activeMarkdownBuffer;
    private StringBuilder? _pendingHiddenMarkdownDelta;
    private StringBuilder? _activeThinkingBuffer;
    private long _lastThinkingFlushTimestamp;
    private bool _hasUnflushedThinking;
    private AwTimelineMessageItem? _replayUserItem;
    private string? _replayUserMessageId;
    private AwTimelineMessageItem? _replayAssistantItem;
    private string? _latestSessionCursorId;
    private bool _disposed;

    public AwAgentTurnBridge(
        AwAgentGuiTabState state,
        AwUiDispatcher? dispatcher = null,
        MarkdownServices? markdownServices = null,
        TimeProvider? timeProvider = null)
    {
        _state = state ?? throw new ArgumentNullException(nameof(state));
        _dispatcher = dispatcher;
        _markdownServices = markdownServices ?? AwMarkdownServicesFactory.Shared;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _state.HostVisibilityChanged += OnHostVisibilityChanged;
    }

    /// <summary>Maximum time an interactive approval card waits before timing out and cancelling cleanly.</summary>
    public TimeSpan ApprovalTimeout { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Optional predicate marking first-party tool calls auto-approved without prompting the user.</summary>
    public Func<AcpToolCallUpdate, bool>? AutoApproveToolCall { get; set; }

    /// <summary>Optional callback invoked when the user requests plan revisions with feedback text.</summary>
    public Action<string>? OnPlanRevisionFeedback { get; set; }

    /// <summary>Optional UI-thread callback invoked when session activity transitions (Working / Waiting / Done / Error / Idle).</summary>
    public Action<ItemActivity>? OnActivityChanged { get; set; }

    /// <summary>Optional UI-thread callback invoked when an active turn is cancelled by the user.</summary>
    public Action? OnTurnCancelledActivity { get; set; }

    /// <summary>Latest ACP session cursor id observed on live or replayed events (for native rewind/fork).</summary>
    public string? LatestSessionCursorId
    {
        get => _latestSessionCursorId;
        set => _latestSessionCursorId = value;
    }

    /// <summary>Tracks how the current timeline messages were populated (none, saved timeline, local transcript, or live ACP).</summary>
    public AwTimelineHydrationSource HydrationSource { get; private set; }

    /// <summary>Current session generation stamped onto incoming runtime events.</summary>
    public long SessionGeneration => Volatile.Read(ref _sessionGeneration);

    /// <summary>True while a user prompt turn or autonomous agent turn is actively running.</summary>
    public bool IsTurnActive =>
        Volatile.Read(ref _currentTurnEpoch) != 0
        || _uiActiveTurnEpoch != 0
        || _v2AutonomousTurnActive
        || _autonomousTurnTaskIds.Count > 0;

    /// <summary>Count of trailing or stale-epoch root-session events discarded by the #405 guard.</summary>
    public long DroppedTrailingEventCount => Interlocked.Read(ref _droppedTrailingEventCount);

    internal int OwnedStreamCount => _ownedStreams.Count;

    /// <summary>Currently unresolved approval cards awaiting user decision, timeout, or cancellation.</summary>
    public IReadOnlyList<AwApprovalCardState> PendingApprovals =>
        _pendingApprovals.Values.Select(static e => e.Card).ToList();

    /// <summary>True while live ACP session state is being synchronized into <see cref="AwComposerState"/>.</summary>
    public bool IsSyncingComposer => _syncingComposer;

    /// <summary>ACP config option id mapped to the model picker, when models come from <c>configOptions</c>.</summary>
    public string? ModelConfigId { get; private set; }

    /// <summary>ACP config option id mapped to the mode picker, when modes come from <c>configOptions</c>.</summary>
    public string? ModeConfigId { get; private set; }

    /// <summary>ACP config option id mapped to the permission picker, when permissions come from <c>configOptions</c>.</summary>
    public string? PermissionConfigId { get; private set; }

    /// <summary>ACP config option id mapped to the reasoning effort slider.</summary>
    public string? EffortConfigId { get; private set; }

    /// <summary>Ordered wire values backing <see cref="AwComposerState.EffortLabels"/>.</summary>
    public IReadOnlyList<string> EffortOptionValues => _effortOptionValues;

    /// <summary>ACP config option id mapped to the fast-mode toggle.</summary>
    public string? FastConfigId { get; private set; }

    /// <summary>True when <see cref="FastConfigId"/> expects a boolean payload rather than a select string.</summary>
    public bool FastConfigIsBoolean { get; private set; }

    /// <summary>ACP config option id mapped to the thinking toggle.</summary>
    public string? ThinkingConfigId { get; private set; }

    /// <summary>True once the connected ACP session has reported live model choices.</summary>
    public bool HasLiveSessionModels { get; private set; }

    /// <summary>True once the connected ACP session has reported a live effort/thought_level option.</summary>
    public bool HasLiveEffort { get; private set; }

    /// <summary>Raised when the ACP session reports a new conversation title.</summary>
    public event EventHandler<string>? TitleUpdated;

    /// <summary>Attaches catalog metadata so ACP permission/mode folding matches the agent definition.</summary>
    public void SetAgentDefinition(AgentDefinition? definition) => _agentDefinition = definition;

    /// <summary>Starts a new transport session generation and resets per-session tracking state.</summary>
    public long BeginSession(int protocolVersion)
    {
        var generation = Interlocked.Increment(ref _sessionGeneration);
        Volatile.Write(ref _protocolVersion, protocolVersion > 0 ? protocolVersion : AcpProtocolConstants.DefaultPreferredProtocolVersion);
        Volatile.Write(ref _currentTurnEpoch, 0);
        Volatile.Write(ref _cancelledTurnEpoch, 0);

        lock (_replayGate)
        {
            _replayBuffer.Clear();
            _replayWindowOpen = false;
            _acceptReplay = false;
            _replaceHydratedOnReplay = false;
            _replayGeneration = 0;
        }

        RunOnUiSync(() =>
        {
            _uiActiveTurnEpoch = 0;
            _v2AutonomousTurnActive = false;
            _hasSettledTurn = false;
            _autonomousTurnTaskIds.Clear();
            _trackedSubagentToolIds.Clear();
            _subagentChildSessions.Clear();
            _spilledToolOutputIds.Clear();
            _activeAssistantItem = null;
            _activeMarkdownBuffer = null;
            _pendingHiddenMarkdownDelta = null;
            _activeThinkingBuffer = null;
            _lastThinkingFlushTimestamp = 0;
            _hasUnflushedThinking = false;
            _replayUserItem = null;
            _replayUserMessageId = null;
            _replayAssistantItem = null;
            _latestSessionCursorId = null;
            _lastSessionModes = null;
            _lastSessionModels = null;
            _lastConfigOptions = [];
            if (_state.Messages.Count == 0)
            {
                _impactedDiffStats.Clear();
                _impactedFileDetails.Clear();
                RefreshImpactedStatsOnUi();
            }

            _state.IsBusy = false;
            _state.Composer.IsTurnActive = false;
            _state.Composer.PromptSuggestion = null;
            _state.ErrorBanner = null;
            _state.IsAuthRequired = false;
            _state.StatusText = AppLangResources.Get(AppLangResourceKind.AgentGuiStatusReady);
        });

        return generation;
    }

    /// <summary>
    /// Opens the <c>session/load</c> replay buffer window for <paramref name="generation"/> before
    /// <see cref="IAwAgentTransport.StartAsync"/> begins so replayed history chunks are captured in order without
    /// spawning live streaming timers or being dropped by the #405 trailing-event guard.
    /// </summary>
    public void BeginHistoryReplay(long generation, bool acceptReplay, bool replaceExistingOnNonEmptyReplay = false)
    {
        lock (_replayGate)
        {
            _replayGeneration = generation;
            _acceptReplay = acceptReplay;
            _replaceHydratedOnReplay = replaceExistingOnNonEmptyReplay;
            _replayWindowOpen = true;
            _replayBuffer.Clear();
        }
    }

    /// <summary>
    /// Closes the <c>session/load</c> replay buffer window and materializes all buffered replay events into
    /// <see cref="AwAgentGuiTabState.Messages"/> in a single UI batch unless <paramref name="discard"/> is true.
    /// </summary>
    public void FinishHistoryReplay(long generation, bool discard = false)
    {
        List<AcpRuntimeEvent>? events = null;
        var replaceExisting = false;
        lock (_replayGate)
        {
            if (_replayGeneration == generation)
            {
                if (!discard && _acceptReplay && _replayBuffer.Count > 0)
                {
                    events = [.. _replayBuffer];
                    replaceExisting = _replaceHydratedOnReplay;
                }

                _replayBuffer.Clear();
                _acceptReplay = false;
                _replaceHydratedOnReplay = false;
                _replayWindowOpen = false;
            }
        }

        if (events is null || events.Count == 0)
        {
            return;
        }

        RunOnUiSync(() => MaterializeReplayEventsOnUi(events, replaceExisting));
    }

    /// <summary>Clears the conversation timeline and header diff telemetry (used when loading a different history session).</summary>
    public void ResetTimeline()
    {
        RunOnUiSync(() =>
        {
            CompleteActiveAssistantOnUi(removeIfEmpty: false);
            _replayUserItem = null;
            _replayUserMessageId = null;
            _replayAssistantItem = null;
            _latestSessionCursorId = null;
            _state.Messages.Clear();
            _impactedDiffStats.Clear();
            _impactedFileDetails.Clear();
            RefreshImpactedStatsOnUi();
            HydrationSource = AwTimelineHydrationSource.None;
        });
    }

    /// <summary>
    /// Materializes a saved multi-agent or forked timeline snapshot (<c>timeline.json</c>) into
    /// <see cref="AwAgentGuiTabState.Messages"/> synchronously on the UI thread, restoring user turns,
    /// assistant markdown, thinking blocks, tool call steps with diff statistics, and agent switch dividers.
    /// </summary>
    public int HydrateSavedTimeline(AwSavedTimelineDocument document, bool replaceExisting = false)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.Entries.Count == 0)
        {
            return 0;
        }

        var addedCount = 0;
        RunOnUiSync(() =>
        {
            if (!replaceExisting && _state.Messages.Count > 0)
            {
                return;
            }

            _state.BeginMessageBatch();
            try
            {
                if (replaceExisting)
                {
                    CompleteActiveAssistantOnUi(removeIfEmpty: false);
                    _replayUserItem = null;
                    _replayUserMessageId = null;
                    _replayAssistantItem = null;
                    _state.Messages.Clear();
                    _impactedDiffStats.Clear();
                    _impactedFileDetails.Clear();
                }

                var pathComparer = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
                var isZh = AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);

                foreach (var entry in document.Entries)
                {
                    switch (entry.Kind)
                    {
                        case "user":
                        {
                            var userItem = new AwTimelineMessageItem
                            {
                                Id = NextId("msg-user"),
                                Kind = AwTimelineItemKind.User,
                                AuthorName = "You",
                                Text = entry.Text ?? string.Empty,
                                TimestampText = FormatTimestamp(document.SavedAt),
                            };

                            if (entry.Attachments is { Count: > 0 })
                            {
                                foreach (var att in entry.Attachments)
                                {
                                    var label = !string.IsNullOrWhiteSpace(att.Label)
                                        ? att.Label
                                        : (!string.IsNullOrWhiteSpace(att.Path) ? Path.GetFileName(att.Path) : "file");
                                    userItem.Attachments.Add(new AwAttachmentChip(
                                        Id: NextId("att"),
                                        Label: label,
                                        FullPath: string.IsNullOrWhiteSpace(att.Path) ? null : att.Path,
                                        IsImage: string.Equals(att.Kind, "image", StringComparison.OrdinalIgnoreCase),
                                        CanRemove: false));
                                }
                            }

                            _state.Messages.Add(userItem);
                            addedCount++;
                            break;
                        }

                        case "assistant":
                        {
                            var agentId = !string.IsNullOrWhiteSpace(entry.AgentId) ? entry.AgentId : _state.AgentId;
                            var authorName = !string.IsNullOrWhiteSpace(entry.AgentName)
                                ? entry.AgentName
                                : (!string.IsNullOrWhiteSpace(entry.AgentId) ? entry.AgentId : _state.AgentName);

                            var assistantItem = new AwTimelineMessageItem
                            {
                                Id = NextId("msg-assistant"),
                                Kind = AwTimelineItemKind.Assistant,
                                AgentId = agentId,
                                AuthorName = authorName,
                                ThinkingText = entry.Thought ?? string.Empty,
                                MarkdownText = entry.Text ?? string.Empty,
                                TimestampText = FormatTimestamp(document.SavedAt),
                                IsStreaming = false,
                            };

                            if (entry.Tools is { Count: > 0 })
                            {
                                foreach (var savedTool in entry.Tools)
                                {
                                    var stepId = string.IsNullOrWhiteSpace(savedTool.ToolCallId)
                                        ? NextId("saved-tool")
                                        : savedTool.ToolCallId;
                                    var step = new AwToolCallStep
                                    {
                                        Id = stepId,
                                        Title = !string.IsNullOrWhiteSpace(savedTool.Title)
                                            ? savedTool.Title
                                            : (!string.IsNullOrWhiteSpace(savedTool.Kind) ? savedTool.Kind : "Tool"),
                                        Target = !string.IsNullOrWhiteSpace(savedTool.PrimaryPath)
                                            ? savedTool.PrimaryPath
                                            : (savedTool.InputSummary ?? string.Empty),
                                        Status = MapToolStatus(string.IsNullOrWhiteSpace(savedTool.Status) ? "completed" : savedTool.Status),
                                        CommandPreview = savedTool.CommandText ?? string.Empty,
                                        TerminalOutput = savedTool.OutputText ?? string.Empty,
                                    };

                                    if (!string.IsNullOrWhiteSpace(savedTool.DiffText))
                                    {
                                        var (added, removed) = ApplySavedDiffTextToToolStep(step, savedTool.PrimaryPath, savedTool.DiffText);
                                        if (!string.IsNullOrWhiteSpace(savedTool.PrimaryPath) && (added > 0 || removed > 0))
                                        {
                                            var normalized = savedTool.PrimaryPath.Trim();
                                            var pathKey = OperatingSystem.IsLinux() ? normalized : normalized.ToLowerInvariant();
                                            var key = (stepId, pathKey);
                                            _impactedDiffStats[key] = (added, removed);
                                            RecordImpactedFileDetailOnUi(pathKey, normalized, status: added > 0 && removed == 0 ? "A" : "M", diffOriginal: step.DiffOriginal, diffModified: step.DiffModified);
                                        }
                                    }

                                    assistantItem.ToolCalls.Add(step);
                                }
                            }

                            var hasBody = !string.IsNullOrWhiteSpace(assistantItem.MarkdownText)
                                || !string.IsNullOrWhiteSpace(assistantItem.ThinkingText)
                                || assistantItem.ToolCalls.Count > 0;
                            if (hasBody)
                            {
                                _state.Messages.Add(assistantItem);
                                addedCount++;
                            }

                            if (!string.IsNullOrWhiteSpace(entry.ErrorText))
                            {
                                _state.Messages.Add(new AwTimelineMessageItem
                                {
                                    Id = NextId("msg-error"),
                                    Kind = AwTimelineItemKind.Error,
                                    Text = entry.ErrorText,
                                    TimestampText = FormatTimestamp(document.SavedAt),
                                });
                                addedCount++;
                            }

                            break;
                        }

                        case "agent_switch":
                        {
                            var fromName = !string.IsNullOrWhiteSpace(entry.FromAgentName)
                                ? entry.FromAgentName
                                : (entry.FromAgentId ?? "Agent");
                            var toName = !string.IsNullOrWhiteSpace(entry.ToAgentName)
                                ? entry.ToAgentName
                                : (entry.ToAgentId ?? "Agent");

                            var detail = string.Empty;
                            if (entry.TurnCount > 0 || entry.ChangedFileCount > 0)
                            {
                                var parts = new List<string>(2);
                                if (entry.TurnCount > 0)
                                {
                                    parts.Add(isZh
                                        ? $"{entry.TurnCount.ToString(CultureInfo.InvariantCulture)} 轮"
                                        : $"{entry.TurnCount.ToString(CultureInfo.InvariantCulture)} turns");
                                }

                                if (entry.ChangedFileCount > 0)
                                {
                                    parts.Add(isZh
                                        ? $"{entry.ChangedFileCount.ToString(CultureInfo.InvariantCulture)} 个文件"
                                        : $"{entry.ChangedFileCount.ToString(CultureInfo.InvariantCulture)} files");
                                }

                                detail = " · " + string.Join(" · ", parts);
                            }

                            _state.Messages.Add(new AwTimelineMessageItem
                            {
                                Id = NextId("msg-switch"),
                                Kind = AwTimelineItemKind.System,
                                AgentId = entry.ToAgentId ?? string.Empty,
                                AuthorName = toName,
                                Text = $"{fromName} → {toName}{detail}",
                                TimestampText = FormatTimestamp(document.SavedAt),
                            });
                            addedCount++;
                            break;
                        }
                    }
                }

                RefreshImpactedStatsOnUi(pathComparer);
                if (addedCount > 0)
                {
                    HydrationSource = AwTimelineHydrationSource.SavedMultiAgentTimeline;
                }
            }
            finally
            {
                _state.EndMessageBatch();
            }
        });

        return addedCount;
    }

    /// <summary>
    /// Materializes locally parsed transcript turns (fallback when an ACP adapter loads or resumes an existing
    /// session without replaying prior turns over the wire) into <see cref="AwAgentGuiTabState.Messages"/>.
    /// </summary>
    public int HydrateSessionTurns(IReadOnlyList<SessionTurn> turns, bool replaceExisting = false)
    {
        ArgumentNullException.ThrowIfNull(turns);
        if (turns.Count == 0)
        {
            return 0;
        }

        var addedCount = 0;
        RunOnUiSync(() =>
        {
            if (!replaceExisting && _state.Messages.Count > 0)
            {
                return;
            }

            _state.BeginMessageBatch();
            try
            {
                if (replaceExisting)
                {
                    CompleteActiveAssistantOnUi(removeIfEmpty: false);
                    _replayUserItem = null;
                    _replayUserMessageId = null;
                    _replayAssistantItem = null;
                    _state.Messages.Clear();
                    _impactedDiffStats.Clear();
                    _impactedFileDetails.Clear();
                    RefreshImpactedStatsOnUi();
                }

                AwTimelineMessageItem? currentAssistant = null;
                var toolSeq = 0;

                AwTimelineMessageItem EnsureAssistant(DateTimeOffset? timestamp)
                {
                    if (currentAssistant is not null)
                    {
                        return currentAssistant;
                    }

                    currentAssistant = new AwTimelineMessageItem
                    {
                        Id = NextId("msg-assistant"),
                        Kind = AwTimelineItemKind.Assistant,
                        AgentId = _state.AgentId,
                        AuthorName = _state.AgentName,
                        TimestampText = FormatTimestamp(timestamp),
                        IsStreaming = false,
                    };
                    _state.Messages.Add(currentAssistant);
                    addedCount++;
                    return currentAssistant;
                }

                foreach (var turn in turns)
                {
                    switch (turn.Role)
                    {
                        case SessionTurnRole.User:
                            currentAssistant = null;
                            if (!string.IsNullOrWhiteSpace(turn.Text))
                            {
                                _state.Messages.Add(new AwTimelineMessageItem
                                {
                                    Id = NextId("msg-user"),
                                    Kind = AwTimelineItemKind.User,
                                    AuthorName = "You",
                                    Text = turn.Text,
                                    TimestampText = FormatTimestamp(turn.Timestamp),
                                });
                                addedCount++;
                            }

                            break;

                        case SessionTurnRole.Assistant:
                            if (!string.IsNullOrWhiteSpace(turn.Text))
                            {
                                var assistant = EnsureAssistant(turn.Timestamp);
                                assistant.MarkdownText = string.IsNullOrEmpty(assistant.MarkdownText)
                                    ? turn.Text
                                    : assistant.MarkdownText + "\n\n" + turn.Text;
                            }

                            break;

                        case SessionTurnRole.Tool:
                        {
                            var assistant = EnsureAssistant(turn.Timestamp);
                            var hasToolName = !string.IsNullOrWhiteSpace(turn.ToolName);
                            var title = hasToolName
                                ? turn.ToolName!
                                : (!string.IsNullOrWhiteSpace(turn.Text) ? turn.Text : "Tool");
                            var target = hasToolName && !string.IsNullOrWhiteSpace(turn.Text)
                                ? turn.Text
                                : (turn.Files?.FirstOrDefault() ?? string.Empty);
                            var stepId = $"local-tool-{++toolSeq}";
                            assistant.ToolCalls.Add(new AwToolCallStep
                            {
                                Id = stepId,
                                Title = title,
                                Target = target,
                                Status = "done",
                                TerminalOutput = turn.Output ?? string.Empty,
                            });

                            if (turn.Files is { Count: > 0 })
                            {
                                foreach (var file in turn.Files)
                                {
                                    if (string.IsNullOrWhiteSpace(file))
                                    {
                                        continue;
                                    }

                                    var normalized = file.Trim();
                                    var key = (stepId, OperatingSystem.IsLinux() ? normalized : normalized.ToLowerInvariant());
                                    _impactedDiffStats.TryAdd(key, (0, 0));
                                }
                            }

                            break;
                        }
                    }
                }

                if (_impactedDiffStats.Count > 0)
                {
                    RefreshImpactedStatsOnUi();
                }

                if (addedCount > 0)
                {
                    HydrationSource = AwTimelineHydrationSource.LocalTranscript;
                }
            }
            finally
            {
                _state.EndMessageBatch();
            }
        });

        return addedCount;
    }

    /// <summary>Applies initial session modes, models, config options, and slash commands to <see cref="AwComposerState"/>.</summary>
    public void ApplySessionStart(
        AcpSessionStartResult start,
        string? sourceLabel = null,
        int? protocolVersion = null,
        AcpInitializeResult? initialized = null)
    {
        ArgumentNullException.ThrowIfNull(start);
        if (protocolVersion is { } pv && pv > 0)
        {
            Volatile.Write(ref _protocolVersion, pv);
        }

        RunOnUiSync(() =>
        {
            if (!string.IsNullOrWhiteSpace(sourceLabel))
            {
                _state.SourceLabel = sourceLabel;
            }

            _state.AcpProtocolBadgeText = Volatile.Read(ref _protocolVersion) >= 2 ? "ACP v2" : "ACP";

            var modes = start.Modes ?? _lastSessionModes;
            var models = start.Models ?? _lastSessionModels;
            var configOptions = start.ConfigOptions.Count > 0 ? start.ConfigOptions : _lastConfigOptions;

            _lastSessionModes = modes;
            _lastSessionModels = models;
            _lastConfigOptions = configOptions;

            ApplyComposerFromSessionOnUi(initialized, modes, models, configOptions, isInitialStart: true);

            if (start.AvailableCommands is { Count: > 0 } commands)
            {
                ApplyCommandsOnUi(commands);
            }

            _state.SessionMcpServers.Clear();
            if (start.McpAttachments.Count > 0)
            {
                foreach (var mcp in start.McpAttachments)
                {
                    var stateText = mcp.State switch
                    {
                        AcpMcpAttachmentState.Loaded => "loaded",
                        AcpMcpAttachmentState.FailedAndDropped => "failed",
                        _ => "skipped",
                    };
                    var transport = !string.IsNullOrWhiteSpace(mcp.EffectiveTransport)
                        ? mcp.EffectiveTransport
                        : mcp.RequestedTransport;
                    _state.SessionMcpServers.Add(new AwSessionMcpItem(
                        Name: mcp.Name,
                        Transport: transport,
                        State: stateText,
                        Reason: mcp.Reason));
                }

                _state.McpServerCount = start.McpAttachments.Count(static m => m.State == AcpMcpAttachmentState.Loaded);
                _state.HasMcpIssues = start.McpAttachments.Any(static m => m.State != AcpMcpAttachmentState.Loaded);
            }
            else
            {
                _state.McpServerCount = 0;
                _state.HasMcpIssues = false;
            }

            _state.ErrorBanner = null;
            _state.IsAuthRequired = false;
            _state.StatusText = AppLangResources.Get(AppLangResourceKind.AgentGuiStatusReady);
        });
    }

    /// <summary>
    /// Truncates the timeline at <paramref name="messageId"/> (removing that user message and everything after it)
    /// for edit-and-resend (#215), outputting its tracked pre-turn cursor id and a bounded
    /// <c>&lt;octopus-edited-context&gt;</c> preamble summarizing the kept prefix turns.
    /// Returns the index where truncation occurred, or <c>-1</c> if the message was not found.
    /// </summary>
    public int TruncateTimelineAtMessage(
        string messageId,
        out string? beforeTurnCursorId,
        out string? editedContextPreamble)
    {
        var editIndex = -1;
        string? capturedCursor = null;
        string? capturedPreamble = null;

        RunOnUiSync(() =>
        {
            for (var i = 0; i < _state.Messages.Count; i++)
            {
                if (string.Equals(_state.Messages[i].Id, messageId, StringComparison.Ordinal))
                {
                    editIndex = i;
                    break;
                }
            }

            if (editIndex < 0)
            {
                return;
            }

            capturedCursor = _state.Messages[editIndex].BeforeTurnCursorId;
            capturedPreamble = BuildEditedContextPreamble(_state.Messages, editIndex);

            _state.BeginMessageBatch();
            try
            {
                for (var i = _state.Messages.Count - 1; i >= editIndex; i--)
                {
                    var removed = _state.Messages[i];
                    if (ReferenceEquals(_activeAssistantItem, removed))
                    {
                        CompleteActiveAssistantOnUi(removeIfEmpty: false);
                        _uiActiveTurnEpoch = 0;
                    }

                    if (ReferenceEquals(_replayUserItem, removed))
                    {
                        _replayUserItem = null;
                        _replayUserMessageId = null;
                    }

                    if (ReferenceEquals(_replayAssistantItem, removed))
                    {
                        _replayAssistantItem = null;
                    }

                    _state.Messages.RemoveAt(i);
                }

                _state.ContextUsedTokens = 0;
                _state.ContextWindowTokens = 0;
                _state.ContextUsageLabel = string.Empty;
                _state.ContextUsagePercent = 0;
                _latestSessionCursorId = capturedCursor;
            }
            finally
            {
                _state.EndMessageBatch();
            }
        });

        beforeTurnCursorId = capturedCursor;
        editedContextPreamble = capturedPreamble;
        return editIndex;
    }

    internal static string? BuildEditedContextPreamble(
        IReadOnlyList<AwTimelineMessageItem> timeline,
        int exclusiveEndIndex)
    {
        if (exclusiveEndIndex <= 0 || timeline.Count == 0)
        {
            return null;
        }

        var limit = Math.Min(exclusiveEndIndex, timeline.Count);
        var entries = new List<string>(limit);
        for (var i = 0; i < limit; i++)
        {
            var item = timeline[i];
            if (item.Kind == AwTimelineItemKind.User)
            {
                var visible = item.VisibleUserText.Trim();
                if (visible.Length > 0)
                {
                    entries.Add($"[User]\n{visible}");
                }
            }
            else if (item.Kind == AwTimelineItemKind.Assistant)
            {
                var reply = item.MarkdownText?.Trim() ?? string.Empty;
                if (reply.Length > 0)
                {
                    entries.Add($"[Assistant]\n{reply}");
                }
            }
        }

        if (entries.Count == 0)
        {
            return null;
        }

        var kept = new List<string>(entries.Count);
        var remaining = MaxEditedContextChars;
        for (var i = entries.Count - 1; i >= 0; i--)
        {
            var entry = entries[i];
            if (entry.Length > remaining)
            {
                if (kept.Count == 0 && remaining > 200)
                {
                    kept.Add("…\n" + entry[^(remaining - 2)..]);
                }

                break;
            }

            kept.Add(entry);
            remaining -= entry.Length + 2;
        }

        kept.Reverse();
        var sb = new StringBuilder();
        sb.AppendLine("<octopus-edited-context>");
        sb.AppendLine("The user edited a previous message in this conversation. Here is the kept prior conversation before the edited message:");
        sb.AppendLine();
        for (var i = 0; i < kept.Count; i++)
        {
            if (i > 0)
            {
                sb.AppendLine();
            }

            sb.AppendLine(kept[i]);
        }

        sb.AppendLine("</octopus-edited-context>");
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Opens a new user turn on the UI timeline, appends the visible user message and a fresh streaming
    /// assistant message backed by a live <see cref="MarkdownStream"/>, and returns the new turn epoch.
    /// </summary>
    public long BeginUserTurn(string visibleUserText, IReadOnlyList<AwAttachmentChip>? attachments = null)
    {
        var epoch = Interlocked.Increment(ref _turnEpochCounter);
        Volatile.Write(ref _currentTurnEpoch, epoch);

        RunOnUiSync(() =>
        {
            // Settle any autonomous lingering turn before opening the explicit user turn.
            _v2AutonomousTurnActive = false;
            CloseLingeringAssistantOnUi();

            var timestamp = FormatTimestamp();
            var userMsg = new AwTimelineMessageItem
            {
                Id = NextId("msg-user"),
                Kind = AwTimelineItemKind.User,
                AuthorName = "You",
                Text = visibleUserText,
                TimestampText = timestamp,
                BeforeTurnCursorId = _latestSessionCursorId,
            };

            if (attachments is { Count: > 0 })
            {
                foreach (var chip in attachments)
                {
                    userMsg.Attachments.Add(chip with { CanRemove = false });
                }
            }

            MarkdownStream? stream = null;
            if (_state.IsHostVisible)
            {
                stream = AwMarkdownServicesFactory.CreateStream(_markdownServices, smooth: true);
                _ownedStreams.Add(stream);
            }

            var assistantMsg = new AwTimelineMessageItem
            {
                Id = NextId("msg-assistant"),
                Kind = AwTimelineItemKind.Assistant,
                AgentId = _state.AgentId,
                AuthorName = _state.AgentName,
                TimestampText = timestamp,
                MarkdownStream = stream,
                IsStreaming = true,
            };

            _state.Messages.Add(userMsg);
            _state.Messages.Add(assistantMsg);
            HydrationSource = AwTimelineHydrationSource.LiveAcp;

            _activeAssistantItem = assistantMsg;
            _activeMarkdownBuffer = new StringBuilder();
            _pendingHiddenMarkdownDelta = null;
            _activeThinkingBuffer = new StringBuilder();
            _lastThinkingFlushTimestamp = 0;
            _hasUnflushedThinking = false;
            _uiActiveTurnEpoch = epoch;
            _state.SessionTurnCount++;
            _state.ErrorBanner = null;
            _state.IsAuthRequired = false;
            _state.IsBusy = true;
            _state.Composer.IsTurnActive = true;
            _state.Composer.PromptSuggestion = null;
            _state.StatusText = AppLangResources.Get(AppLangResourceKind.AgentGuiStatusThinking);
            OnActivityChanged?.Invoke(ItemActivity.Working);
        });

        return epoch;
    }

    /// <summary>Drains remaining events for <paramref name="epoch"/> and settles the turn into idle state.</summary>
    public void EndUserTurn(long epoch, AcpPromptResult? result = null)
    {
        // Flush any events queued before EndUserTurn while the turn epoch is still open on UI.
        RunOnUiSync(() =>
        {
            DrainEventQueueOnUi();

            if (_uiActiveTurnEpoch == epoch)
            {
                _uiActiveTurnEpoch = 0;
            }

            if (Volatile.Read(ref _currentTurnEpoch) == epoch)
            {
                Volatile.Write(ref _currentTurnEpoch, 0);
            }

            _hasSettledTurn = true;
            CompleteActiveAssistantOnUi(removeIfEmpty: false);

            if (result?.Usage is { } usage)
            {
                ApplyTokenUsageOnUi(usage);
            }

            _state.IsBusy = false;
            _state.Composer.IsTurnActive = false;
            _state.StatusText = AppLangResources.Get(AppLangResourceKind.AgentGuiStatusReady);
            OnActivityChanged?.Invoke(ItemActivity.Done);
        });
    }

    /// <summary>Marks <paramref name="epoch"/> cancelled so late events are dropped and settles the active turn.</summary>
    public void CancelUserTurn(long epoch, string? reason = null)
    {
        if (epoch > 0)
        {
            Volatile.Write(ref _cancelledTurnEpoch, epoch);
            if (Volatile.Read(ref _currentTurnEpoch) == epoch)
            {
                Volatile.Write(ref _currentTurnEpoch, 0);
            }
        }
        else
        {
            var active = Interlocked.Exchange(ref _currentTurnEpoch, 0);
            if (active > 0)
            {
                Volatile.Write(ref _cancelledTurnEpoch, active);
            }
        }

        CancelAllPendingApprovals(AppLangResources.Get(AppLangResourceKind.AgentGuiPermissionCancel));

        RunOnUiSync(() =>
        {
            _uiActiveTurnEpoch = 0;
            _v2AutonomousTurnActive = false;
            _hasSettledTurn = true;
            CompleteActiveAssistantOnUi(removeIfEmpty: false);

            var interruptedText = string.IsNullOrWhiteSpace(reason)
                ? AppLangResources.Get(AppLangResourceKind.AgentGuiInterruptedTurnMessage)
                : reason;

            _state.Messages.Add(new AwTimelineMessageItem
            {
                Id = NextId("msg-interrupted"),
                Kind = AwTimelineItemKind.Interrupted,
                Text = interruptedText,
                TimestampText = FormatTimestamp(),
            });

            _state.IsBusy = false;
            _state.Composer.IsTurnActive = false;
            _state.StatusText = AppLangResources.Get(AppLangResourceKind.AgentGuiStatusReady);
            if (OnTurnCancelledActivity is not null)
            {
                OnTurnCancelledActivity.Invoke();
            }
            else
            {
                OnActivityChanged?.Invoke(ItemActivity.Idle);
            }
        });
    }

    /// <summary>Appends an error banner to the timeline and resets busy state when a turn fails.</summary>
    public void FailUserTurn(long epoch, string errorMessage)
    {
        if (epoch > 0 && Volatile.Read(ref _currentTurnEpoch) == epoch)
        {
            Volatile.Write(ref _currentTurnEpoch, 0);
        }

        CancelAllPendingApprovals(AppLangResources.Get(AppLangResourceKind.AgentGuiPermissionCancel));

        RunOnUiSync(() =>
        {
            DrainEventQueueOnUi();
            if (_uiActiveTurnEpoch == epoch)
            {
                _uiActiveTurnEpoch = 0;
            }

            _hasSettledTurn = true;
            CompleteActiveAssistantOnUi(removeIfEmpty: false);

            var summary = FormatErrorBannerSummary(errorMessage);
            _state.Messages.Add(new AwTimelineMessageItem
            {
                Id = NextId("msg-error"),
                Kind = AwTimelineItemKind.Error,
                Text = string.IsNullOrWhiteSpace(summary) ? errorMessage : summary,
                TimestampText = FormatTimestamp(),
            });

            _state.AppendDiagnosticLine(errorMessage);
            _state.ErrorBanner = summary;
            _state.IsBusy = false;
            _state.Composer.IsTurnActive = false;
            _state.StatusText = FormatErrorStatusText(summary);
            OnActivityChanged?.Invoke(ItemActivity.Error);
        });
    }

    /// <summary>Enqueues an <see cref="AcpRuntimeEvent"/> into the unified FIFO pump.</summary>
    public void EnqueueEvent(AcpRuntimeEvent evt, long? sessionGenerationOverride = null)
    {
        ArgumentNullException.ThrowIfNull(evt);
        if (_disposed)
        {
            return;
        }

        var generation = sessionGenerationOverride ?? Volatile.Read(ref _sessionGeneration);

        if (evt is AcpReplayResetEvent)
        {
            var handledInWindow = false;
            lock (_replayGate)
            {
                if (_replayWindowOpen && _replayGeneration == generation)
                {
                    _replayBuffer.Clear();
                    handledInWindow = true;
                }
            }

            if (handledInWindow)
            {
                return;
            }

            EnqueueRuntimeEvent(evt, turnEpoch: 0, generation, isTurnScoped: false, isReplay: true);
            return;
        }

        if (IsReplayContentEvent(evt))
        {
            var capturedInReplay = false;
            lock (_replayGate)
            {
                if (_replayWindowOpen && _replayGeneration == generation)
                {
                    if (_acceptReplay)
                    {
                        _replayBuffer.Add(evt);
                    }

                    capturedInReplay = true;
                }
            }

            if (capturedInReplay)
            {
                return;
            }
        }

        var isReplay = evt.IsReplay || evt is AcpUserMessageEvent or AcpUserImageEvent;
        var turnScoped = IsTurnScopedEvent(evt);
        var epoch = turnScoped && !isReplay ? Volatile.Read(ref _currentTurnEpoch) : 0;

        if (evt is AcpTextDeltaEvent textDelta)
        {
            EnqueueTextDelta(textDelta, epoch, generation, turnScoped, isReplay);
            return;
        }

        if (evt is AcpToolCallEvent toolCall && !isReplay && IsPureStdoutDeltaToolCall(toolCall))
        {
            EnqueueToolStdoutDelta(toolCall, epoch, generation, turnScoped, isReplay);
            return;
        }

        EnqueueRuntimeEvent(evt, epoch, generation, turnScoped, isReplay);
    }

    /// <summary>Flushes all queued events synchronously on the UI thread.</summary>
    public void FlushPendingEvents()
    {
        RunOnUiSync(DrainEventQueueOnUi);
    }

    /// <summary>Dismisses a single background async activity row from <see cref="AwActivityTrayState"/>.</summary>
    public bool DismissBackgroundActivity(string id)
    {
        var removed = false;
        RunOnUiSync(() => removed = _state.ActivityTray.DismissBackgroundActivity(id));
        return removed;
    }

    /// <summary>Clears all background async activities from <see cref="AwActivityTrayState"/>.</summary>
    public void ClearBackgroundActivities()
    {
        RunOnUiSync(() => _state.ActivityTray.ClearBackgroundActivities());
    }

    /// <summary>Handles an ACP permission or plan approval request by rendering an interactive approval card.</summary>
    public async Task<string?> HandlePermissionRequestAsync(AcpPermissionRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var isPlan = request.IsPlanApproval
            || string.Equals(request.ToolCall.Name, "ExitPlanMode", StringComparison.OrdinalIgnoreCase)
            || string.Equals(request.ToolCall.WorkflowAction, "exit_plan", StringComparison.OrdinalIgnoreCase);

        var requireManualApproval = isPlan || !string.IsNullOrWhiteSpace(request.WarningMessage);
        if (!requireManualApproval)
        {
            if (AutoApproveToolCall?.Invoke(request.ToolCall) == true)
            {
                return SelectAllowOptionId(request.Options);
            }

            var normalizedMode = NormalizePermissionMode(_state.Composer.SelectedPermissionId);
            var autoOption = AcpPermissionCoordinator.TryAutoSelectOptionId(
                request,
                normalizedMode,
                AcpPermissionStrategy.ClientApproval,
                requireManualApproval: false);
            if (!string.IsNullOrEmpty(autoOption))
            {
                return autoOption;
            }
        }

        var cardId = string.IsNullOrWhiteSpace(request.RequestId) ? NextId("approval") : request.RequestId;
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

        var card = new AwApprovalCardState
        {
            Id = cardId,
            Kind = isPlan ? AwApprovalKind.Plan : AwApprovalKind.ToolPermission,
            Title = isPlan
                ? AppLangResources.Get(AppLangResourceKind.AgentGuiPlanTitle)
                : (request.ToolCall.Title ?? request.ToolCall.Name ?? AppLangResources.Get(AppLangResourceKind.AgentGuiPermissionTitle)),
            Description = BuildPermissionDescription(request, isPlan),
            ToolName = request.ToolCall.Name ?? request.ToolCall.Title ?? string.Empty,
            ToolArguments = BuildToolArgumentsPreview(request.ToolCall),
            SupportsApproveAlways = !isPlan && request.Options.Any(static o => o.Kind == "allow_always"),
        };

        if (isPlan)
        {
            PopulatePlanSteps(card, request.PlanMarkdown ?? request.ToolCall.PlanMarkdown);
        }

        card.OnApprove = c =>
        {
            var allowId = SelectAllowOptionId(request.Options);
            CompleteApprovalCard(c, AppLangResources.Get(AppLangResourceKind.AgentGuiToolDone));
            _pendingApprovals.TryRemove(cardId, out _);
            NotifyPostApprovalActivityOnUi();
            tcs.TrySetResult(allowId);
        };

        card.OnApproveAlways = c =>
        {
            var allowAlwaysId = SelectAllowAlwaysOptionId(request.Options);
            var label = AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
                ? "始终允许"
                : "Allow always";
            CompleteApprovalCard(c, label);
            _pendingApprovals.TryRemove(cardId, out _);
            NotifyPostApprovalActivityOnUi();
            tcs.TrySetResult(allowAlwaysId);
        };

        card.OnReject = c =>
        {
            var rejectId = SelectRejectOptionId(request.Options);
            CompleteApprovalCard(c, AppLangResources.Get(AppLangResourceKind.AgentGuiPermissionCancel));
            _pendingApprovals.TryRemove(cardId, out _);
            NotifyPostApprovalActivityOnUi();
            tcs.TrySetResult(rejectId);
        };

        if (isPlan)
        {
            card.OnRequestRevisions = (c, feedback) =>
            {
                var trimmed = feedback?.Trim() ?? string.Empty;
                var rejectId = SelectRejectOptionId(request.Options);
                CompleteApprovalCard(
                    c,
                    string.IsNullOrWhiteSpace(trimmed)
                        ? AppLangResources.Get(AppLangResourceKind.AgentGuiPlanReviseToggle)
                        : trimmed);
                _pendingApprovals.TryRemove(cardId, out _);
                NotifyPostApprovalActivityOnUi();
                tcs.TrySetResult(rejectId);
                if (!string.IsNullOrWhiteSpace(trimmed))
                {
                    OnPlanRevisionFeedback?.Invoke(trimmed);
                }
            };
        }

        return await RunApprovalCardAsync(card, tcs, fallbackOnCancelOrTimeout: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Handles an ACP structured user question request.</summary>
    public async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>?> HandleQuestionRequestAsync(
        AcpQuestionRequest request,
        CancellationToken cancellationToken = default)
    {
        var response = await HandleFormElicitationRequestAsync(request, cancellationToken).ConfigureAwait(false);
        return response.Action == AcpElicitationAction.Accept ? response.Answers : null;
    }

    /// <summary>Handles an ACP form elicitation (<c>elicitation/create</c> mode=form) request.</summary>
    public async Task<AcpFormElicitationResponse> HandleFormElicitationRequestAsync(
        AcpQuestionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var cardId = !string.IsNullOrWhiteSpace(request.RequestId)
            ? request.RequestId
            : (!string.IsNullOrWhiteSpace(request.ElicitationId) ? request.ElicitationId : NextId("question"));

        var firstQuestion = request.Questions.FirstOrDefault();
        var tcs = new TaskCompletionSource<AcpFormElicitationResponse>(TaskCreationOptions.RunContinuationsAsynchronously);

        var card = new AwApprovalCardState
        {
            Id = cardId,
            Kind = AwApprovalKind.UserInput,
            Title = !string.IsNullOrWhiteSpace(request.Title)
                ? request.Title
                : AppLangResources.Get(AppLangResourceKind.AgentGuiStatusWaiting),
            Description = string.Empty,
            QuestionPrompt = firstQuestion?.Prompt ?? request.Title,
            FreeTextAnswer = firstQuestion?.DefaultValue ?? string.Empty,
        };

        for (var i = 0; i < request.Questions.Count; i++)
        {
            var q = request.Questions[i];
            var qId = string.IsNullOrWhiteSpace(q.Id)
                ? $"q{(i + 1).ToString(CultureInfo.InvariantCulture)}"
                : q.Id;
            var qState = new AwApprovalQuestionState
            {
                Id = qId,
                Prompt = q.Prompt,
                MultiSelect = q.MultiSelect,
                AllowFreeText = q.AllowFreeText || q.Options.Count == 0,
                FreeTextAnswer = q.DefaultValue ?? string.Empty,
            };

            foreach (var opt in q.Options)
            {
                var optId = string.IsNullOrWhiteSpace(opt.Id) ? opt.Label : opt.Id;
                var optLabel = string.IsNullOrWhiteSpace(opt.Label) ? opt.Id : opt.Label;
                qState.Options.Add(new AwChoiceItem(
                    Id: optId,
                    Label: optLabel,
                    Description: opt.Description));
            }

            if (!string.IsNullOrWhiteSpace(q.DefaultValue))
            {
                var matchedOpt = qState.Options.FirstOrDefault(o =>
                    string.Equals(o.Id, q.DefaultValue, StringComparison.Ordinal)
                    || string.Equals(o.Label, q.DefaultValue, StringComparison.Ordinal));
                if (matchedOpt is not null)
                {
                    qState.ToggleOption(matchedOpt.Id);
                    qState.FreeTextAnswer = string.Empty;
                }
            }

            card.Questions.Add(qState);
        }

        if (firstQuestion is not null)
        {
            foreach (var opt in firstQuestion.Options)
            {
                card.QuestionOptions.Add(string.IsNullOrWhiteSpace(opt.Label) ? opt.Id : opt.Label);
            }
        }

        card.OnSubmitAnswers = (c, answers) =>
        {
            var normalized = NormalizeQuestionAnswerMap(request, answers);
            var summary = BuildAnswerSummary(c, normalized);
            CompleteApprovalCard(c, string.IsNullOrWhiteSpace(summary) ? AppLangResources.Get(AppLangResourceKind.AgentGuiToolDone) : summary);
            _pendingApprovals.TryRemove(cardId, out _);
            NotifyPostApprovalActivityOnUi();
            tcs.TrySetResult(new AcpFormElicitationResponse(AcpElicitationAction.Accept, normalized));
        };

        card.OnSubmitAnswer = (c, answer) =>
        {
            var resolvedAnswer = answer ?? string.Empty;
            var map = BuildQuestionAnswerMap(request, resolvedAnswer);
            CompleteApprovalCard(c, string.IsNullOrWhiteSpace(resolvedAnswer) ? AppLangResources.Get(AppLangResourceKind.AgentGuiToolDone) : resolvedAnswer);
            _pendingApprovals.TryRemove(cardId, out _);
            NotifyPostApprovalActivityOnUi();
            tcs.TrySetResult(new AcpFormElicitationResponse(AcpElicitationAction.Accept, map));
        };

        card.OnApprove = c =>
        {
            if (c.Questions.Count > 0)
            {
                var collected = CollectQuestionAnswersFromCard(c);
                c.OnSubmitAnswers?.Invoke(c, collected);
                return;
            }

            var answer = !string.IsNullOrWhiteSpace(c.FreeTextAnswer) ? c.FreeTextAnswer : c.SelectedOption;
            c.OnSubmitAnswer?.Invoke(c, answer);
        };

        card.OnReject = c =>
        {
            CompleteApprovalCard(c, AppLangResources.Get(AppLangResourceKind.AgentGuiQuestionCancel));
            _pendingApprovals.TryRemove(cardId, out _);
            NotifyPostApprovalActivityOnUi();
            tcs.TrySetResult(new AcpFormElicitationResponse(AcpElicitationAction.Decline));
        };

        return await RunApprovalCardAsync(
            card,
            tcs,
            fallbackOnCancelOrTimeout: new AcpFormElicitationResponse(AcpElicitationAction.Cancel),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Handles an ACP URL elicitation (<c>elicitation/create</c> mode=url) request.</summary>
    public async Task<AcpElicitationAction> HandleUrlElicitationRequestAsync(
        AcpUrlElicitationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var cardId = !string.IsNullOrWhiteSpace(request.RequestId)
            ? request.RequestId
            : (!string.IsNullOrWhiteSpace(request.ElicitationId) ? request.ElicitationId : NextId("url-auth"));

        var tcs = new TaskCompletionSource<AcpElicitationAction>(TaskCreationOptions.RunContinuationsAsynchronously);

        var card = new AwApprovalCardState
        {
            Id = cardId,
            Kind = AwApprovalKind.UrlAuth,
            Title = AppLangResources.Get(AppLangResourceKind.AgentGuiAuthRequiredTitle),
            Description = request.Message,
            Url = request.Url,
        };

        card.OnApprove = c =>
        {
            CompleteApprovalCard(c, AppLangResources.Get(AppLangResourceKind.AgentGuiToolDone));
            _pendingApprovals.TryRemove(cardId, out _);
            if (!string.IsNullOrWhiteSpace(request.ElicitationId))
            {
                _pendingUrlServerCompletions.TryRemove(request.ElicitationId, out _);
            }

            NotifyPostApprovalActivityOnUi();
            tcs.TrySetResult(AcpElicitationAction.Accept);
        };

        card.OnReject = c =>
        {
            CompleteApprovalCard(c, AppLangResources.Get(AppLangResourceKind.AgentGuiPermissionCancel));
            _pendingApprovals.TryRemove(cardId, out _);
            if (!string.IsNullOrWhiteSpace(request.ElicitationId))
            {
                _pendingUrlServerCompletions.TryRemove(request.ElicitationId, out _);
            }

            NotifyPostApprovalActivityOnUi();
            tcs.TrySetResult(AcpElicitationAction.Decline);
        };

        if (!string.IsNullOrWhiteSpace(request.ElicitationId))
        {
            _pendingUrlServerCompletions[request.ElicitationId] = () => card.OnApprove?.Invoke(card);
        }

        try
        {
            return await RunApprovalCardAsync(
                card,
                tcs,
                fallbackOnCancelOrTimeout: AcpElicitationAction.Cancel,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(request.ElicitationId))
            {
                _pendingUrlServerCompletions.TryRemove(request.ElicitationId, out _);
            }
        }
    }

    /// <summary>Programmatically approves a pending approval card by id (or the first pending card when null).</summary>
    public bool TryApprove(string? cardId = null)
    {
        if (!TryFindPendingCard(cardId, out var card))
        {
            return false;
        }

        RunOnUiSync(() => card.OnApprove?.Invoke(card));
        return true;
    }

    /// <summary>Programmatically approves a pending approval card with "Always Allow" by id (or the first pending card when null).</summary>
    public bool TryApproveAlways(string? cardId = null)
    {
        if (!TryFindPendingCard(cardId, out var card))
        {
            return false;
        }

        RunOnUiSync(() =>
        {
            if (card.OnApproveAlways is not null)
            {
                card.OnApproveAlways.Invoke(card);
            }
            else
            {
                card.OnApprove?.Invoke(card);
            }
        });
        return true;
    }

    /// <summary>Programmatically submits plan revision feedback for a pending plan approval card.</summary>
    public bool TryRequestPlanRevisions(string feedback, string? cardId = null)
    {
        if (!TryFindPendingCard(cardId, out var card))
        {
            return false;
        }

        RunOnUiSync(() =>
        {
            card.RevisionFeedbackText = feedback ?? string.Empty;
            if (card.OnRequestRevisions is not null)
            {
                card.OnRequestRevisions.Invoke(card, card.RevisionFeedbackText);
            }
            else
            {
                card.OnReject?.Invoke(card);
            }
        });
        return true;
    }

    /// <summary>Programmatically submits structured multi-question answers for a pending question card.</summary>
    public bool TrySubmitAnswers(IReadOnlyDictionary<string, IReadOnlyList<string>> answers, string? cardId = null)
    {
        ArgumentNullException.ThrowIfNull(answers);
        if (!TryFindPendingCard(cardId, out var card))
        {
            return false;
        }

        RunOnUiSync(() => card.OnSubmitAnswers?.Invoke(card, answers));
        return true;
    }

    /// <summary>Programmatically rejects a pending approval card by id (or the first pending card when null).</summary>
    public bool TryReject(string? cardId = null)
    {
        if (!TryFindPendingCard(cardId, out var card))
        {
            return false;
        }

        RunOnUiSync(() => card.OnReject?.Invoke(card));
        return true;
    }

    /// <summary>Programmatically submits a user input answer for a pending question card.</summary>
    public bool TrySubmitAnswer(string answer, string? cardId = null)
    {
        if (!TryFindPendingCard(cardId, out var card))
        {
            return false;
        }

        RunOnUiSync(() =>
        {
            card.FreeTextAnswer = answer;
            card.OnSubmitAnswer?.Invoke(card, answer);
        });
        return true;
    }

    /// <summary>Cancels all currently pending approval cards with the supplied resolution label.</summary>
    public void CancelAllPendingApprovals(string? resolutionText = null)
    {
        var label = string.IsNullOrWhiteSpace(resolutionText)
            ? AppLangResources.Get(AppLangResourceKind.AgentGuiPermissionCancel)
            : resolutionText;

        foreach (var key in _pendingApprovals.Keys.ToArray())
        {
            if (_pendingApprovals.TryRemove(key, out var entry))
            {
                entry.CancelAction(label);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _state.HostVisibilityChanged -= OnHostVisibilityChanged;
        CancelAllPendingApprovals();

        RunOnUiSync(() =>
        {
            CompleteActiveAssistantOnUi(removeIfEmpty: false);
            _completedStreams.Clear();
            _activeToolOutputBuffers.Clear();
            _spilledToolOutputIds.Clear();
            foreach (var stream in _ownedStreams)
            {
                stream.Dispose();
            }

            _ownedStreams.Clear();
        });

        _outputSpillStore.Dispose();
    }

    private async Task<TResult> RunApprovalCardAsync<TResult>(
        AwApprovalCardState card,
        TaskCompletionSource<TResult> tcs,
        TResult fallbackOnCancelOrTimeout,
        CancellationToken cancellationToken)
    {
        _pendingApprovals[card.Id] = new PendingApprovalEntry
        {
            Card = card,
            CancelAction = label =>
            {
                RunOnUiSync(() => CompleteApprovalCard(card, label));
                tcs.TrySetResult(fallbackOnCancelOrTimeout);
            },
        };

        // Enqueue as a FIFO barrier so all preceding streaming text/tool calls materialize above the card.
        EnqueueBarrierAction(() =>
        {
            if (_disposed)
            {
                return;
            }

            _state.Messages.Add(new AwTimelineMessageItem
            {
                Id = NextId("msg-approval"),
                Kind = AwTimelineItemKind.Approval,
                Approval = card,
                TimestampText = FormatTimestamp(),
            });
            _state.StatusText = AppLangResources.Get(AppLangResourceKind.AgentGuiStatusWaiting);
            OnActivityChanged?.Invoke(ItemActivity.Waiting);
        });

        using var timeoutCts = ApprovalTimeout > TimeSpan.Zero && ApprovalTimeout != Timeout.InfiniteTimeSpan
            ? new CancellationTokenSource(ApprovalTimeout, _timeProvider)
            : null;
        using var linkedCts = timeoutCts is not null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token)
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        using var reg = linkedCts.Token.Register(() =>
        {
            var timedOut = timeoutCts?.IsCancellationRequested == true && !cancellationToken.IsCancellationRequested;
            var label = timedOut
                ? $"{AppLangResources.Get(AppLangResourceKind.AgentGuiPermissionCancel)} (timeout)"
                : AppLangResources.Get(AppLangResourceKind.AgentGuiPermissionCancel);

            if (_pendingApprovals.TryRemove(card.Id, out var entry))
            {
                entry.CancelAction(label);
            }
            else
            {
                tcs.TrySetResult(fallbackOnCancelOrTimeout);
            }
        });

        return await tcs.Task.ConfigureAwait(false);
    }

    private bool TryFindPendingCard(string? cardId, [NotNullWhen(true)] out AwApprovalCardState? card)
    {
        if (!string.IsNullOrWhiteSpace(cardId))
        {
            if (_pendingApprovals.TryGetValue(cardId, out var exact))
            {
                card = exact.Card;
                return true;
            }

            card = null;
            return false;
        }

        foreach (var entry in _pendingApprovals.Values)
        {
            card = entry.Card;
            return true;
        }

        card = null;
        return false;
    }

    private static void CompleteApprovalCard(AwApprovalCardState card, string resolutionText)
    {
        if (card.IsResolved)
        {
            return;
        }

        card.IsResolved = true;
        card.ResolutionText = resolutionText;
    }

    private void EnqueueTextDelta(AcpTextDeltaEvent textDelta, long turnEpoch, long sessionGeneration, bool isTurnScoped, bool isReplay)
    {
        if (string.IsNullOrEmpty(textDelta.Text))
        {
            return;
        }

        var shouldPost = false;
        lock (_queueGate)
        {
            if (_eventQueue.Count > 0
                && _eventQueue[^1] is { Kind: QueuedEventKind.TextDelta } last
                && last.SessionGeneration == sessionGeneration
                && last.TurnEpoch == turnEpoch
                && last.IsTurnScoped == isTurnScoped
                && last.IsReplay == isReplay
                && string.Equals(last.Channel, textDelta.Channel, StringComparison.Ordinal)
                && string.Equals(last.MessageId, textDelta.MessageId, StringComparison.Ordinal)
                && string.Equals(last.SessionId, textDelta.SessionId, StringComparison.Ordinal))
            {
                last.TextBuffer?.Append(textDelta.Text);
            }
            else
            {
                _eventQueue.Add(new QueuedUiEvent
                {
                    Kind = QueuedEventKind.TextDelta,
                    SessionGeneration = sessionGeneration,
                    TurnEpoch = turnEpoch,
                    IsTurnScoped = isTurnScoped,
                    IsReplay = isReplay,
                    Channel = textDelta.Channel,
                    MessageId = textDelta.MessageId,
                    SessionId = textDelta.SessionId,
                    TextBuffer = new StringBuilder(textDelta.Text),
                });
            }

            if (!_flushPosted)
            {
                _flushPosted = true;
                shouldPost = true;
            }
        }

        if (shouldPost)
        {
            DispatchDrain();
        }
    }

    private void EnqueueToolStdoutDelta(AcpToolCallEvent toolCall, long turnEpoch, long sessionGeneration, bool isTurnScoped, bool isReplay)
    {
        var delta = toolCall.Update.StdoutDelta;
        if (string.IsNullOrEmpty(delta))
        {
            return;
        }

        var shouldPost = false;
        lock (_queueGate)
        {
            if (_eventQueue.Count > 0
                && _eventQueue[^1] is { Kind: QueuedEventKind.ToolStdoutDelta } last
                && last.SessionGeneration == sessionGeneration
                && last.TurnEpoch == turnEpoch
                && last.IsTurnScoped == isTurnScoped
                && last.IsReplay == isReplay
                && last.IsTerminalOutput == toolCall.IsTerminalOutput
                && string.Equals(last.ToolCallId, toolCall.Update.ToolCallId, StringComparison.Ordinal)
                && string.Equals(last.SessionId, toolCall.SessionId, StringComparison.Ordinal))
            {
                last.TextBuffer?.Append(delta);
            }
            else
            {
                _eventQueue.Add(new QueuedUiEvent
                {
                    Kind = QueuedEventKind.ToolStdoutDelta,
                    SessionGeneration = sessionGeneration,
                    TurnEpoch = turnEpoch,
                    IsTurnScoped = isTurnScoped,
                    IsReplay = isReplay,
                    ToolCallId = toolCall.Update.ToolCallId,
                    SessionId = toolCall.SessionId,
                    IsTerminalOutput = toolCall.IsTerminalOutput,
                    TextBuffer = new StringBuilder(delta),
                });
            }

            if (!_flushPosted)
            {
                _flushPosted = true;
                shouldPost = true;
            }
        }

        if (shouldPost)
        {
            DispatchDrain();
        }
    }

    private void EnqueueRuntimeEvent(AcpRuntimeEvent evt, long turnEpoch, long sessionGeneration, bool isTurnScoped, bool isReplay)
    {
        var shouldPost = false;
        lock (_queueGate)
        {
            _eventQueue.Add(new QueuedUiEvent
            {
                Kind = QueuedEventKind.RuntimeEvent,
                SessionGeneration = sessionGeneration,
                TurnEpoch = turnEpoch,
                IsTurnScoped = isTurnScoped,
                IsReplay = isReplay,
                RuntimeEvent = evt,
            });

            if (!_flushPosted)
            {
                _flushPosted = true;
                shouldPost = true;
            }
        }

        if (shouldPost)
        {
            DispatchDrain();
        }
    }

    private void EnqueueBarrierAction(Action action)
    {
        var epoch = Volatile.Read(ref _currentTurnEpoch);
        var generation = Volatile.Read(ref _sessionGeneration);
        var shouldPost = false;
        lock (_queueGate)
        {
            _eventQueue.Add(new QueuedUiEvent
            {
                Kind = QueuedEventKind.BarrierAction,
                SessionGeneration = generation,
                TurnEpoch = epoch,
                IsTurnScoped = false,
                BarrierAction = action,
            });

            if (!_flushPosted)
            {
                _flushPosted = true;
                shouldPost = true;
            }
        }

        if (shouldPost)
        {
            DispatchDrain();
        }
    }

    private void DispatchDrain()
    {
        if (_dispatcher is null)
        {
            DrainEventQueueOnUi();
        }
        else
        {
            _dispatcher.Post(DrainEventQueueOnUi);
        }
    }

    private void DrainEventQueueOnUi()
    {
        List<QueuedUiEvent> batch;
        lock (_queueGate)
        {
            _flushPosted = false;
            if (_eventQueue.Count == 0)
            {
                return;
            }

            batch = _eventQueue;
            _eventQueue = _drainBuffer;
            _eventQueue.Clear();
            _drainBuffer = batch;
        }

        if (_disposed)
        {
            batch.Clear();
            return;
        }

        try
        {
            var activeGeneration = Volatile.Read(ref _sessionGeneration);
            for (var i = 0; i < batch.Count; i++)
            {
                if (_disposed)
                {
                    return;
                }

                var item = batch[i];

                if (item.SessionGeneration > 0 && item.SessionGeneration != activeGeneration)
                {
                    Interlocked.Increment(ref _droppedTrailingEventCount);
                    continue;
                }

                if (item.IsTurnScoped && item.TurnEpoch > 0)
                {
                    var cancelledEpoch = Volatile.Read(ref _cancelledTurnEpoch);
                    if (item.TurnEpoch == cancelledEpoch || _uiActiveTurnEpoch == 0 || item.TurnEpoch != _uiActiveTurnEpoch)
                    {
                        Interlocked.Increment(ref _droppedTrailingEventCount);
                        continue;
                    }
                }

                var itemSessionId = item.Kind switch
                {
                    QueuedEventKind.TextDelta or QueuedEventKind.ToolStdoutDelta => item.SessionId,
                    QueuedEventKind.RuntimeEvent => item.RuntimeEvent?.SessionId,
                    _ => null,
                };
                string? ownerSubagentId = null;
                var isChildSessionItem = !string.IsNullOrEmpty(itemSessionId)
                    && _subagentChildSessions.TryGetValue(itemSessionId, out ownerSubagentId);

                if (isChildSessionItem && item.Kind == QueuedEventKind.ToolStdoutDelta)
                {
                    var stdoutSnippet = item.TextBuffer?.ToString();
                    if (!string.IsNullOrWhiteSpace(stdoutSnippet))
                    {
                        AppendSubagentTraceOnUi(ownerSubagentId!, stdoutSnippet.Trim());
                    }
                }

                if (isChildSessionItem && item.Kind is QueuedEventKind.TextDelta or QueuedEventKind.RuntimeEvent)
                {
                    if (item.Kind == QueuedEventKind.TextDelta)
                    {
                        var textSnippet = item.TextBuffer?.ToString();
                        if (!string.IsNullOrWhiteSpace(textSnippet))
                        {
                            var snippet = textSnippet.Trim();
                            var isThought = string.Equals(item.Channel, "reasoning", StringComparison.Ordinal);
                            AppendSubagentTraceOnUi(ownerSubagentId!, isThought ? $"[thought] {snippet}" : snippet);
                        }
                    }

                    // Child subagent session text/metadata never mutates parent conversation timeline.
                    if (item.RuntimeEvent is not (AcpToolCallEvent or AcpSubagentUpdatedEvent))
                    {
                        continue;
                    }
                }

                // #405 guard: root-session turn-scoped events arriving while idle (no active user turn,
                // no unowned v2 running state, and no autonomous "turn" task) are trailing notifications
                // from an already-settled turn and must be dropped without spawning an orphan turn.
                // Replayed session/load events (IsReplay == true) are explicitly exempt.
                if (item.IsTurnScoped && !item.IsReplay && !isChildSessionItem && item.TurnEpoch == 0 && !HasActiveRootTurnOnUi())
                {
                    var protocolVersion = Volatile.Read(ref _protocolVersion);
                    if (protocolVersion >= 2)
                    {
                        Interlocked.Increment(ref _droppedTrailingEventCount);
                        continue;
                    }

                    if (item.Kind == QueuedEventKind.ToolStdoutDelta && _activeAssistantItem is null)
                    {
                        Interlocked.Increment(ref _droppedTrailingEventCount);
                        continue;
                    }

                    if (item.Kind == QueuedEventKind.TextDelta && _hasSettledTurn && _activeAssistantItem is null)
                    {
                        Interlocked.Increment(ref _droppedTrailingEventCount);
                        continue;
                    }
                }

                switch (item.Kind)
                {
                    case QueuedEventKind.TextDelta:
                    {
                        var text = item.TextBuffer?.ToString();
                        if (string.IsNullOrEmpty(text))
                        {
                            break;
                        }

                        if (item.IsReplay)
                        {
                            AppendReplayTextOnUi(item.Channel, text);
                            break;
                        }

                        var assistant = EnsureActiveAssistantOnUi();
                        if (string.Equals(item.Channel, "reasoning", StringComparison.Ordinal))
                        {
                            _activeThinkingBuffer ??= new StringBuilder(assistant.ThinkingText);
                            AppendBounded(_activeThinkingBuffer, text, MaxThinkingChars, "… (earlier thinking truncated)\n");
                            _hasUnflushedThinking = true;

                            // Throttle ThinkingText property sync during streaming to avoid O(N^2) string
                            // allocations and per-chunk row rebuilds; hidden agents flush only the first chunk
                            // (so HasThinking turns true) and defer the rest until visible or turn completion.
                            var nowTicks = _timeProvider.GetTimestamp();
                            var shouldFlushThinking = assistant.ThinkingText.Length == 0
                                || (_state.IsHostVisible
                                    && (_lastThinkingFlushTimestamp == 0
                                        || _timeProvider.GetElapsedTime(_lastThinkingFlushTimestamp, nowTicks) >= ThinkingFlushInterval));
                            if (shouldFlushThinking)
                            {
                                _lastThinkingFlushTimestamp = nowTicks;
                                _hasUnflushedThinking = false;
                                assistant.ThinkingText = _activeThinkingBuffer.ToString();
                            }
                        }
                        else if (assistant.MarkdownStream is { } activeStream && _state.IsHostVisible)
                        {
                            // Push incrementally to StreamMark and buffer in StringBuilder without
                            // O(N^2) MarkdownText allocations or per-chunk MessageRow rebuilds.
                            activeStream.Push(text);
                            _activeMarkdownBuffer ??= new StringBuilder(assistant.MarkdownText);
                            _activeMarkdownBuffer.Append(text);
                            _state.NotifyStreamingChunkReceived();
                        }
                        else
                        {
                            // Hidden/background agent: buffer at O(1) cost without driving StreamMark AST
                            // parsing, Monarch highlighting, or StreamPacer timers while invisible.
                            _activeMarkdownBuffer ??= new StringBuilder(assistant.MarkdownText);
                            _activeMarkdownBuffer.Append(text);
                            if (assistant.MarkdownStream is not null)
                            {
                                _pendingHiddenMarkdownDelta ??= new StringBuilder();
                                _pendingHiddenMarkdownDelta.Append(text);
                            }
                            else if (_state.IsHostVisible)
                            {
                                assistant.MarkdownText = _activeMarkdownBuffer.ToString();
                            }
                        }

                        break;
                    }

                    case QueuedEventKind.ToolStdoutDelta:
                    {
                        var text = item.TextBuffer?.ToString();
                        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(item.ToolCallId))
                        {
                            break;
                        }

                        var coalesced = new AcpToolCallEvent(new AcpToolCallUpdate
                        {
                            ToolCallId = item.ToolCallId,
                            StdoutDelta = text,
                        })
                        {
                            SessionId = item.SessionId,
                            IsTerminalOutput = item.IsTerminalOutput,
                            IsToolCallUpdate = true,
                        };
                        ProcessRuntimeEventOnUi(coalesced);
                        break;
                    }

                    case QueuedEventKind.RuntimeEvent when item.RuntimeEvent is { } runtimeEvent:
                    {
                        ProcessRuntimeEventOnUi(runtimeEvent);
                        break;
                    }

                    case QueuedEventKind.BarrierAction when item.BarrierAction is { } barrier:
                    {
                        barrier();
                        break;
                    }
                }
            }
        }
        finally
        {
            batch.Clear();
        }
    }

    private void ProcessRuntimeEventOnUi(AcpRuntimeEvent evt)
    {
        switch (evt)
        {
            case AcpAsyncTaskEvent taskUpdate:
                _state.ActivityTray.ApplyAsyncTask(taskUpdate);
                HandleAutonomousTurnTaskOnUi(taskUpdate);
                break;

            case AcpSessionStateEvent stateEvt:
                HandleSessionStateOnUi(stateEvt);
                break;

            case AcpSubagentUpdatedEvent subEvt:
                HandleSubagentUpdateOnUi(subEvt.Update);
                break;

            case AcpToolCallEvent toolEvt:
                HandleToolCallEventOnUi(toolEvt);
                break;

            case AcpPlanEvent planEvt:
                SyncWorkflowTasksOnUi(planEvt.Entries);
                break;

            case AcpPlanRemovedEvent:
                if (_state.ActivityTray.WorkflowTasks.Count > 0)
                {
                    _state.ActivityTray.WorkflowTasks.Clear();
                    _state.ActivityTray.NotifyDerivedChanged();
                }

                break;

            case AcpReplayResetEvent:
                if (HydrationSource is AwTimelineHydrationSource.LocalTranscript or AwTimelineHydrationSource.SavedMultiAgentTimeline)
                {
                    _replayUserItem = null;
                    _replayUserMessageId = null;
                    _replayAssistantItem = null;
                    _state.Messages.Clear();
                    _impactedDiffStats.Clear();
                    _impactedFileDetails.Clear();
                    RefreshImpactedStatsOnUi();
                    HydrationSource = AwTimelineHydrationSource.LiveAcp;
                }

                break;

            case AcpUserMessageEvent userEvt:
                AppendReplayUserMessageOnUi(userEvt.Text, userEvt.MessageId);
                break;

            case AcpUserImageEvent userImgEvt:
                AppendReplayUserImageOnUi(userImgEvt.Image, userImgEvt.MessageId);
                break;

            case AcpModesUpdatedEvent modesEvt:
                _lastSessionModes = modesEvt.Modes;
                ApplyComposerFromSessionOnUi(initialized: null, _lastSessionModes, _lastSessionModels, _lastConfigOptions, isInitialStart: false);
                break;

            case AcpModelsUpdatedEvent modelsEvt:
                _lastSessionModels = modelsEvt.Models;
                ApplyComposerFromSessionOnUi(initialized: null, _lastSessionModes, _lastSessionModels, _lastConfigOptions, isInitialStart: false);
                break;

            case AcpConfigOptionsUpdatedEvent configEvt:
                _lastConfigOptions = configEvt.Options;
                ApplyComposerFromSessionOnUi(initialized: null, _lastSessionModes, _lastSessionModels, _lastConfigOptions, isInitialStart: false);
                break;

            case AcpCommandsUpdatedEvent commandsEvt:
                ApplyCommandsOnUi(commandsEvt.Commands);
                break;

            case AcpUsageEvent usageEvt:
                ApplyContextUsageOnUi(usageEvt.Usage);
                break;

            case AcpCumulativeUsageEvent cumUsageEvt:
                ApplyTokenUsageOnUi(cumUsageEvt.Usage);
                break;

            case AcpTitleUpdatedEvent titleEvt:
                if (!string.IsNullOrWhiteSpace(titleEvt.Title))
                {
                    TitleUpdated?.Invoke(this, titleEvt.Title.Trim());
                }

                break;

            case AcpSessionInfoUpdatedEvent infoEvt:
                if (!string.IsNullOrWhiteSpace(infoEvt.Info.Title))
                {
                    TitleUpdated?.Invoke(this, infoEvt.Info.Title.Trim());
                }

                break;

            case AcpPromptSuggestionsUpdatedEvent suggestionsEvt:
                if (_state.Composer.EnablePromptSuggestions)
                {
                    var first = suggestionsEvt.Suggestions.FirstOrDefault(static s => !string.IsNullOrWhiteSpace(s))?.Trim();
                    _state.Composer.PromptSuggestion = string.IsNullOrWhiteSpace(first) ? null : first;
                }
                else
                {
                    _state.Composer.PromptSuggestion = null;
                }

                break;

            case AcpCompactionEvent compactionEvt:
                if (!string.IsNullOrWhiteSpace(compactionEvt.Update.Summary))
                {
                    _state.Messages.Add(new AwTimelineMessageItem
                    {
                        Id = NextId("msg-compaction"),
                        Kind = AwTimelineItemKind.System,
                        Text = compactionEvt.Update.Summary,
                        TimestampText = FormatTimestamp(),
                    });
                }

                break;

            case AcpSessionNoticeEvent noticeEvt:
                var text = noticeEvt.Notice.FormatDisplayText();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    _state.Messages.Add(new AwTimelineMessageItem
                    {
                        Id = NextId("msg-notice"),
                        Kind = string.Equals(noticeEvt.Notice.Severity, "error", StringComparison.OrdinalIgnoreCase)
                            ? AwTimelineItemKind.Error
                            : AwTimelineItemKind.System,
                        Text = text,
                        TimestampText = FormatTimestamp(),
                    });
                }

                break;

            case AcpElicitationCompletedEvent completedEvt:
                if (!string.IsNullOrWhiteSpace(completedEvt.ElicitationId)
                    && _pendingUrlServerCompletions.TryRemove(completedEvt.ElicitationId, out var completeAction))
                {
                    completeAction();
                }

                break;

            case AcpCursorUpdatedEvent cursorEvt:
                if (!string.IsNullOrWhiteSpace(cursorEvt.Cursor.CursorId))
                {
                    _latestSessionCursorId = cursorEvt.Cursor.CursorId;
                }

                break;

            case AcpDiagnosticEvent diagnosticEvt:
                _state.AppendDiagnosticLine(diagnosticEvt.Message);
                break;

            case AcpClosedEvent closedEvt:
                _v2AutonomousTurnActive = false;
                _autonomousTurnTaskIds.Clear();
                _uiActiveTurnEpoch = 0;
                Volatile.Write(ref _currentTurnEpoch, 0);
                CancelAllPendingApprovals(AppLangResources.Get(AppLangResourceKind.AgentGuiStatusDisconnected));
                CompleteActiveAssistantOnUi(removeIfEmpty: false);
                _state.IsBusy = false;
                _state.Composer.IsTurnActive = false;
                _state.StatusText = AppLangResources.Get(AppLangResourceKind.AgentGuiStatusDisconnected);
                OnActivityChanged?.Invoke(string.IsNullOrWhiteSpace(closedEvt.Reason.Message) ? ItemActivity.Idle : ItemActivity.Error);
                if (!string.IsNullOrWhiteSpace(closedEvt.Reason.Message))
                {
                    var rawReason = closedEvt.Reason.Message;
                    var summary = FormatErrorBannerSummary(rawReason);
                    _state.AppendDiagnosticLine(rawReason);
                    if (string.IsNullOrWhiteSpace(_state.ErrorBanner))
                    {
                        _state.ErrorBanner = summary;
                    }

                    _state.Messages.Add(new AwTimelineMessageItem
                    {
                        Id = NextId("msg-closed"),
                        Kind = AwTimelineItemKind.System,
                        Text = string.IsNullOrWhiteSpace(summary) ? rawReason : summary,
                        TimestampText = FormatTimestamp(),
                    });
                }

                break;
        }
    }

    private void HandleToolCallEventOnUi(AcpToolCallEvent toolEvt)
    {
        var update = toolEvt.Update;
        var suppressOrphanTurn = !toolEvt.IsReplay
            && !HasActiveRootTurnOnUi()
            && _activeAssistantItem is null
            && (toolEvt.IsToolCallUpdate
                || toolEvt.IsTerminalOutput
                || update.Status is "completed" or "failed");

        var isTrackedSubagent = !string.IsNullOrWhiteSpace(update.ToolCallId)
            && _trackedSubagentToolIds.Contains(update.ToolCallId);

        if (suppressOrphanTurn && !update.IsSubagentLaunch && !isTrackedSubagent)
        {
            Interlocked.Increment(ref _droppedTrailingEventCount);
            return;
        }

        if (update.WorkflowTasks.Count > 0)
        {
            SyncWorkflowTasksOnUi(update.WorkflowTasks);
        }

        if (!toolEvt.IsReplay && (update.IsSubagentLaunch || isTrackedSubagent))
        {
            var id = string.IsNullOrWhiteSpace(update.ToolCallId) ? NextId("subagent") : update.ToolCallId;
            _trackedSubagentToolIds.Add(id);
            if (!string.IsNullOrWhiteSpace(update.SubagentChildSessionId))
            {
                _subagentChildSessions[update.SubagentChildSessionId] = id;
            }

            var isRunning = update.Status is null or "pending" or "in_progress"
                || (update.SubagentRunsAsynchronously && update.Status == "completed");
            UpsertSubagentOnUi(
                new AwSubagentActivityItem(
                    Id: id,
                    Name: update.SubagentType ?? update.Title ?? update.Name ?? "Subagent",
                    AgentId: _state.AgentId,
                    StatusText: update.Description ?? update.Status ?? "running",
                    IsRunning: isRunning),
                BuildSubagentToolTraceLine(update));
        }
        else if (!toolEvt.IsReplay
            && !string.IsNullOrEmpty(toolEvt.SessionId)
            && _subagentChildSessions.TryGetValue(toolEvt.SessionId, out var childOwnerSubagentId))
        {
            var childTrace = BuildChildToolTraceLine(update);
            if (!string.IsNullOrWhiteSpace(childTrace))
            {
                AppendSubagentTraceOnUi(childOwnerSubagentId, childTrace);
            }
        }

        if (!toolEvt.IsReplay && update.IsBackground)
        {
            var shellId = !string.IsNullOrWhiteSpace(update.BackgroundTaskId)
                ? update.BackgroundTaskId
                : (!string.IsNullOrWhiteSpace(update.ToolCallId) ? update.ToolCallId : NextId("shell"));
            var isFailed = string.Equals(update.Status, "failed", StringComparison.OrdinalIgnoreCase);
            var isRunning = update.Status is null or "pending" or "in_progress";
            UpsertBackgroundShellOnUi(new AwBackgroundShellItem(
                Id: shellId,
                Command: update.Command ?? update.Title ?? "Background Shell",
                StatusText: isFailed
                    ? AppLangResources.Get(AppLangResourceKind.AgentGuiToolFailed)
                    : (isRunning
                        ? AppLangResources.Get(AppLangResourceKind.AgentGuiToolRunning)
                        : AppLangResources.Get(AppLangResourceKind.AgentGuiToolDone)),
                IsRunning: isRunning,
                IsFailed: isFailed));
        }

        if (suppressOrphanTurn)
        {
            return;
        }

        var assistant = toolEvt.IsReplay ? EnsureReplayAssistantOnUi() : EnsureActiveAssistantOnUi();
        UpsertToolCallOnAssistantOnUi(assistant, update, isReplay: toolEvt.IsReplay);
    }

    private void UpsertToolCallOnAssistantOnUi(AwTimelineMessageItem assistant, AcpToolCallUpdate update, bool isReplay)
    {
        var stepId = string.IsNullOrWhiteSpace(update.ToolCallId) ? NextId("tool") : update.ToolCallId;
        var step = assistant.ToolCalls.FirstOrDefault(t => string.Equals(t.Id, stepId, StringComparison.Ordinal));
        var effectiveStatus = string.IsNullOrWhiteSpace(update.Status) && isReplay
            ? "done"
            : MapToolStatus(update.Status);
        if (step is null)
        {
            step = new AwToolCallStep
            {
                Id = stepId,
                Title = update.Title ?? update.Name ?? update.Kind ?? "Tool",
                Target = ResolveToolTarget(update),
                Status = effectiveStatus,
                CommandPreview = update.Command ?? string.Empty,
            };
            assistant.ToolCalls.Add(step);
            if (!isReplay)
            {
                _state.SessionToolCallCount++;
            }
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(update.Title) || !string.IsNullOrWhiteSpace(update.Name))
            {
                step.Title = update.Title ?? update.Name ?? step.Title;
            }

            var target = ResolveToolTarget(update);
            if (!string.IsNullOrWhiteSpace(target)
                && (string.IsNullOrWhiteSpace(step.Target) || update.Locations.Count > 0))
            {
                step.Target = target;
            }

            if (!string.IsNullOrWhiteSpace(update.Status))
            {
                step.Status = MapToolStatus(update.Status);
            }

            if (!string.IsNullOrWhiteSpace(update.Command))
            {
                step.CommandPreview = update.Command;
            }
        }

        if (!string.IsNullOrEmpty(update.StdoutDelta))
        {
            if (!_activeToolOutputBuffers.TryGetValue(step.Id, out var outBuf))
            {
                outBuf = new StringBuilder(step.TerminalOutput);
                _activeToolOutputBuffers[step.Id] = outBuf;
            }

            if (_spilledToolOutputIds.Contains(step.Id))
            {
                var spillPath = _outputSpillStore.AppendChunks(
                    BuildToolSpillKey(step.Id),
                    initialPrefix: null,
                    [update.StdoutDelta],
                    separateWithNewline: false);
                if (string.IsNullOrWhiteSpace(step.FullOutputFilePath) && !string.IsNullOrWhiteSpace(spillPath))
                {
                    step.FullOutputFilePath = spillPath;
                }
            }
            else if (outBuf.Length + update.StdoutDelta.Length > MaxToolOutputChars)
            {
                var spillPath = _outputSpillStore.AppendChunks(
                    BuildToolSpillKey(step.Id),
                    initialPrefix: outBuf.ToString(),
                    [update.StdoutDelta],
                    separateWithNewline: false);
                if (!string.IsNullOrWhiteSpace(spillPath))
                {
                    _spilledToolOutputIds.Add(step.Id);
                    step.FullOutputFilePath = spillPath;
                }
            }

            AppendBounded(outBuf, update.StdoutDelta, MaxToolOutputChars, "… (output truncated)\n");
            step.TerminalOutput = outBuf.ToString();
        }
        else if (!string.IsNullOrEmpty(update.Stdout))
        {
            if (update.Stdout.Length > MaxToolOutputChars)
            {
                var spillPath = _outputSpillStore.WriteSnapshot(BuildToolSpillKey(step.Id), update.Stdout);
                if (!string.IsNullOrWhiteSpace(spillPath))
                {
                    _spilledToolOutputIds.Add(step.Id);
                    step.FullOutputFilePath = spillPath;
                }
            }

            var bounded = TruncateHeadTail(update.Stdout, MaxToolOutputChars, "… (output truncated)\n");
            step.TerminalOutput = bounded;
            _activeToolOutputBuffers.Remove(step.Id);
        }
        else if (update.TextOutputs.Count > 0)
        {
            var joined = string.Join("\n", update.TextOutputs);
            if (joined.Length > MaxToolOutputChars)
            {
                var spillPath = _outputSpillStore.WriteSnapshot(BuildToolSpillKey(step.Id), joined);
                if (!string.IsNullOrWhiteSpace(spillPath))
                {
                    _spilledToolOutputIds.Add(step.Id);
                    step.FullOutputFilePath = spillPath;
                }
            }

            step.TerminalOutput = TruncateHeadTail(joined, MaxToolOutputChars, "… (output truncated)\n");
            _activeToolOutputBuffers.Remove(step.Id);
        }

        if (!string.IsNullOrEmpty(update.Stderr))
        {
            step.StderrOutput = TruncateHeadTail(update.Stderr, MaxToolStderrChars, "… (stderr truncated)\n");
        }

        if (update.Diffs.Count > 0)
        {
            ApplyDiffToToolStep(step, update.Diffs[0]);
            RecordImpactedDiffsOnUi(step.Id, update.Diffs);
        }
    }

    private void HandleSessionStateOnUi(AcpSessionStateEvent stateEvt)
    {
        if (string.Equals(stateEvt.State, "running", StringComparison.Ordinal))
        {
            if (_uiActiveTurnEpoch == 0 && Volatile.Read(ref _currentTurnEpoch) == 0)
            {
                _v2AutonomousTurnActive = true;
                _state.IsBusy = true;
                _state.Composer.IsTurnActive = true;
                _state.StatusText = AppLangResources.Get(AppLangResourceKind.AgentGuiStatusThinking);
                OnActivityChanged?.Invoke(ItemActivity.Working);
            }

            return;
        }

        if (!string.Equals(stateEvt.State, "idle", StringComparison.Ordinal))
        {
            return;
        }

        _v2AutonomousTurnActive = false;
        _hasSettledTurn = true;
        if (_uiActiveTurnEpoch != 0 || Volatile.Read(ref _currentTurnEpoch) != 0)
        {
            return;
        }

        CloseLingeringAssistantOnUi();
        _state.IsBusy = false;
        _state.Composer.IsTurnActive = false;
        _state.StatusText = AppLangResources.Get(AppLangResourceKind.AgentGuiStatusReady);
        OnActivityChanged?.Invoke(ItemActivity.Done);
    }

    private void HandleAutonomousTurnTaskOnUi(AcpAsyncTaskEvent update)
    {
        if (string.Equals(update.TaskType, "turn", StringComparison.OrdinalIgnoreCase))
        {
            _autonomousTurnTaskIds.Add(update.Id);
            if (_uiActiveTurnEpoch == 0 && Volatile.Read(ref _currentTurnEpoch) == 0)
            {
                _state.IsBusy = true;
                _state.Composer.IsTurnActive = true;
                OnActivityChanged?.Invoke(ItemActivity.Working);
            }
        }

        if (update.State is "completed" or "failed" or "stopped"
            && _autonomousTurnTaskIds.Remove(update.Id)
            && !HasActiveRootTurnOnUi())
        {
            _hasSettledTurn = true;
            CloseLingeringAssistantOnUi();
            _state.IsBusy = false;
            _state.Composer.IsTurnActive = false;
            _state.StatusText = AppLangResources.Get(AppLangResourceKind.AgentGuiStatusReady);
            OnActivityChanged?.Invoke(update.State is "failed" ? ItemActivity.Error : ItemActivity.Done);
        }
    }

    private void HandleSubagentUpdateOnUi(AcpSubagentUpdate update)
    {
        if (string.IsNullOrWhiteSpace(update.ChildSessionId))
        {
            return;
        }

        _subagentChildSessions[update.ChildSessionId] = update.ChildSessionId;
        var isRunning = update.State is null or "running" or "requires_action";
        var statusText = update.ErrorMessage ?? update.Description ?? update.State ?? "running";
        var traceLine = !string.IsNullOrWhiteSpace(update.ErrorMessage)
            ? $"[error] {update.ErrorMessage}"
            : (!string.IsNullOrWhiteSpace(update.Description)
                ? update.Description
                : (!string.IsNullOrWhiteSpace(update.State) ? $"state: {update.State}" : null));

        UpsertSubagentOnUi(
            new AwSubagentActivityItem(
                Id: update.ChildSessionId,
                Name: update.Title ?? update.ChildSessionId,
                AgentId: _state.AgentId,
                StatusText: statusText,
                IsRunning: isRunning),
            traceLine);
    }

    private void UpsertSubagentOnUi(AwSubagentActivityItem item, string? traceLine = null)
    {
        var now = _timeProvider.GetUtcNow();
        var existing = _state.ActivityTray.Subagents.FirstOrDefault(s => string.Equals(s.Id, item.Id, StringComparison.Ordinal));
        if (existing is not null)
        {
            var traceLines = existing.TraceLines ?? [];
            AppendTraceLineBounded(traceLines, traceLine);
            var startedAt = existing.StartedAt ?? item.StartedAt ?? now;
            var completedAt = item.IsRunning
                ? (DateTimeOffset?)null
                : (existing.CompletedAt ?? item.CompletedAt ?? now);
            var updated = item with
            {
                DurationText = item.DurationText ?? existing.DurationText,
                TraceLines = traceLines,
                StartedAt = startedAt,
                CompletedAt = completedAt,
            };

            var idx = _state.ActivityTray.Subagents.IndexOf(existing);
            _state.ActivityTray.Subagents[idx] = updated;
        }
        else
        {
            var traceLines = item.TraceLines ?? [];
            AppendTraceLineBounded(traceLines, traceLine);
            var created = item with
            {
                TraceLines = traceLines,
                StartedAt = item.StartedAt ?? now,
                CompletedAt = item.IsRunning ? null : (item.CompletedAt ?? now),
            };
            _state.ActivityTray.Subagents.Insert(0, created);
        }

        _state.ActivityTray.NotifyDerivedChanged();
    }

    private void AppendSubagentTraceOnUi(string subagentId, string? line)
    {
        if (string.IsNullOrWhiteSpace(subagentId) || string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        var existing = _state.ActivityTray.Subagents.FirstOrDefault(s => string.Equals(s.Id, subagentId, StringComparison.Ordinal));
        if (existing is null)
        {
            return;
        }

        var traceLines = existing.TraceLines ?? [];
        if (!AppendTraceLineBounded(traceLines, line))
        {
            return;
        }

        if (existing.TraceLines is null)
        {
            var idx = _state.ActivityTray.Subagents.IndexOf(existing);
            _state.ActivityTray.Subagents[idx] = existing with { TraceLines = traceLines };
        }

        _state.ActivityTray.NotifyDerivedChanged();
    }

    private static bool AppendTraceLineBounded(ObservableCollection<string> traceLines, string? rawLine)
    {
        if (string.IsNullOrWhiteSpace(rawLine))
        {
            return false;
        }

        var normalized = rawLine.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
        if (normalized.Length == 0)
        {
            return false;
        }

        if (normalized.Length > 500)
        {
            normalized = normalized[..499] + "…";
        }

        if (traceLines.Count > 0 && string.Equals(traceLines[^1], normalized, StringComparison.Ordinal))
        {
            return false;
        }

        traceLines.Add(normalized);
        while (traceLines.Count > MaxSubagentTraceLines)
        {
            traceLines.RemoveAt(0);
        }

        return true;
    }

    private static string? BuildSubagentToolTraceLine(AcpToolCallUpdate update)
    {
        if (!string.IsNullOrWhiteSpace(update.StdoutDelta))
        {
            return update.StdoutDelta.Trim();
        }

        if (!string.IsNullOrWhiteSpace(update.Stdout))
        {
            return update.Stdout.Trim();
        }

        if (update.TextOutputs.Count > 0)
        {
            return string.Join(" ", update.TextOutputs).Trim();
        }

        if (!string.IsNullOrWhiteSpace(update.Description))
        {
            return update.Description.Trim();
        }

        if (!string.IsNullOrWhiteSpace(update.SubagentPrompt))
        {
            return $"Prompt: {update.SubagentPrompt.Trim()}";
        }

        if (!string.IsNullOrWhiteSpace(update.Status))
        {
            return $"status: {update.Status}";
        }

        return null;
    }

    private static string? BuildChildToolTraceLine(AcpToolCallUpdate update)
    {
        var toolLabel = update.Title ?? update.Name ?? update.Kind;
        var target = ResolveToolTarget(update);
        if (!string.IsNullOrWhiteSpace(toolLabel))
        {
            var status = string.IsNullOrWhiteSpace(update.Status) ? string.Empty : $" [{update.Status}]";
            return string.IsNullOrWhiteSpace(target)
                ? $"• {toolLabel}{status}"
                : $"• {toolLabel} {target}{status}";
        }

        if (!string.IsNullOrWhiteSpace(update.StdoutDelta))
        {
            return update.StdoutDelta.Trim();
        }

        if (!string.IsNullOrWhiteSpace(update.Description))
        {
            return update.Description.Trim();
        }

        return null;
    }

    private static string BuildToolSpillKey(string stepId) => $"tool-{stepId}.log";

    private void UpsertBackgroundShellOnUi(AwBackgroundShellItem item)
    {
        var existing = _state.ActivityTray.BackgroundShells.FirstOrDefault(s => string.Equals(s.Id, item.Id, StringComparison.Ordinal));
        if (existing is not null)
        {
            var idx = _state.ActivityTray.BackgroundShells.IndexOf(existing);
            _state.ActivityTray.BackgroundShells[idx] = item;
        }
        else
        {
            _state.ActivityTray.BackgroundShells.Insert(0, item);
        }

        _state.ActivityTray.NotifyDerivedChanged();
    }

    private void SyncWorkflowTasksOnUi(IReadOnlyList<AcpPlanEntry> entries)
    {
        _state.ActivityTray.WorkflowTasks.Clear();
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var id = string.IsNullOrWhiteSpace(entry.Id) ? (i + 1).ToString(CultureInfo.InvariantCulture) : entry.Id;
            var blockedBy = entry.BlockedBy.Count > 0 ? string.Join(", ", entry.BlockedBy) : null;
            _state.ActivityTray.WorkflowTasks.Add(new AwWorkflowTaskItem(
                Id: id,
                DisplayId: $"#{id}",
                DisplayTitle: entry.Content,
                Status: entry.Status,
                ActiveForm: entry.ActiveForm,
                Owner: entry.Owner,
                BlockedByText: blockedBy));
        }

        _state.ActivityTray.NotifyDerivedChanged();
    }

    private void MaterializeReplayEventsOnUi(List<AcpRuntimeEvent> events, bool replaceExisting = false)
    {
        var shouldReplace = _state.Messages.Count > 0
            && (replaceExisting
                || HydrationSource is AwTimelineHydrationSource.LocalTranscript or AwTimelineHydrationSource.SavedMultiAgentTimeline);
        var previousDiffs = shouldReplace
            ? new Dictionary<(string StepId, string Path), (int Added, int Removed)>(_impactedDiffStats)
            : null;
        if (shouldReplace)
        {
            _impactedDiffStats.Clear();
        }

        var built = new List<AwTimelineMessageItem>();
        AwTimelineMessageItem? currentUser = null;
        string? currentUserMsgId = null;
        StringBuilder? userBuf = null;
        AwTimelineMessageItem? currentAssistant = null;
        StringBuilder? assistantMarkdownBuf = null;
        StringBuilder? assistantThinkingBuf = null;
        StringBuilder? replayDeltaBuf = null;
        string? replayDeltaChannel = null;
        string? replayDeltaMessageId = null;
        string? replayDeltaSessionId = null;

        void CommitUser()
        {
            if (currentUser is null)
            {
                return;
            }

            if (userBuf is not null)
            {
                currentUser.Text = userBuf.ToString();
                userBuf = null;
            }

            built.Add(currentUser);
            currentUser = null;
            currentUserMsgId = null;
        }

        void CommitAssistant()
        {
            if (currentAssistant is null)
            {
                return;
            }

            if (assistantThinkingBuf is { Length: > 0 })
            {
                currentAssistant.ThinkingText = assistantThinkingBuf.ToString();
            }

            if (assistantMarkdownBuf is { Length: > 0 })
            {
                currentAssistant.MarkdownText = assistantMarkdownBuf.ToString();
            }

            currentAssistant.IsStreaming = false;
            currentAssistant = null;
            assistantMarkdownBuf = null;
            assistantThinkingBuf = null;
        }

        AwTimelineMessageItem EnsureAssistant()
        {
            CommitUser();
            if (currentAssistant is not null)
            {
                return currentAssistant;
            }

            currentAssistant = new AwTimelineMessageItem
            {
                Id = NextId("msg-assistant"),
                Kind = AwTimelineItemKind.Assistant,
                AgentId = _state.AgentId,
                AuthorName = _state.AgentName,
                TimestampText = FormatTimestamp(),
                IsStreaming = false,
            };
            built.Add(currentAssistant);
            assistantMarkdownBuf = new StringBuilder();
            assistantThinkingBuf = new StringBuilder();
            return currentAssistant;
        }

        void FlushReplayTextDelta()
        {
            if (replayDeltaBuf is null || replayDeltaBuf.Length == 0)
            {
                return;
            }

            var text = replayDeltaBuf.ToString();
            replayDeltaBuf.Clear();
            var assistant = EnsureAssistant();
            if (string.Equals(replayDeltaChannel, "reasoning", StringComparison.Ordinal))
            {
                assistantThinkingBuf ??= new StringBuilder(assistant.ThinkingText);
                AppendBounded(assistantThinkingBuf, text, MaxThinkingChars, "… (earlier thinking truncated)\n");
            }
            else
            {
                assistantMarkdownBuf ??= new StringBuilder(assistant.MarkdownText);
                assistantMarkdownBuf.Append(text);
            }
        }

        for (var i = 0; i < events.Count; i++)
        {
            var evt = events[i];
            if (!string.IsNullOrWhiteSpace(evt.SessionId) && _subagentChildSessions.ContainsKey(evt.SessionId))
            {
                continue;
            }

            if (evt is AcpTextDeltaEvent delta)
            {
                if (string.IsNullOrEmpty(delta.Text))
                {
                    continue;
                }

                if (replayDeltaBuf is { Length: > 0 }
                    && string.Equals(replayDeltaChannel, delta.Channel, StringComparison.Ordinal)
                    && string.Equals(replayDeltaSessionId ?? string.Empty, delta.SessionId ?? string.Empty, StringComparison.Ordinal)
                    && (string.IsNullOrEmpty(replayDeltaMessageId)
                        || string.IsNullOrEmpty(delta.MessageId)
                        || string.Equals(replayDeltaMessageId, delta.MessageId, StringComparison.Ordinal)))
                {
                    if (string.IsNullOrEmpty(replayDeltaMessageId) && !string.IsNullOrEmpty(delta.MessageId))
                    {
                        replayDeltaMessageId = delta.MessageId;
                    }

                    replayDeltaBuf.Append(delta.Text);
                }
                else
                {
                    FlushReplayTextDelta();
                    replayDeltaChannel = delta.Channel;
                    replayDeltaMessageId = delta.MessageId;
                    replayDeltaSessionId = delta.SessionId;
                    (replayDeltaBuf ??= new StringBuilder(Math.Max(256, delta.Text.Length))).Append(delta.Text);
                }

                continue;
            }

            FlushReplayTextDelta();

            switch (evt)
            {
                case AcpUserMessageEvent user:
                    CommitAssistant();
                    if (currentUser is not null
                        && (string.IsNullOrEmpty(user.MessageId)
                            || string.Equals(user.MessageId, currentUserMsgId, StringComparison.Ordinal)))
                    {
                        userBuf ??= new StringBuilder(currentUser.Text);
                        userBuf.Append(user.Text);
                    }
                    else
                    {
                        CommitUser();
                        currentUserMsgId = user.MessageId;
                        currentUser = new AwTimelineMessageItem
                        {
                            Id = NextId("msg-user"),
                            Kind = AwTimelineItemKind.User,
                            AuthorName = "You",
                            Text = user.Text,
                            TimestampText = FormatTimestamp(),
                            BeforeTurnCursorId = _latestSessionCursorId,
                        };
                    }

                    break;

                case AcpCursorUpdatedEvent cursorEvt:
                    if (!string.IsNullOrWhiteSpace(cursorEvt.Cursor.CursorId))
                    {
                        _latestSessionCursorId = cursorEvt.Cursor.CursorId;
                    }

                    break;

                case AcpUserImageEvent userImg:
                    CommitAssistant();
                    if (currentUser is not null
                        && !string.IsNullOrEmpty(userImg.MessageId)
                        && !string.Equals(userImg.MessageId, currentUserMsgId, StringComparison.Ordinal))
                    {
                        CommitUser();
                    }

                    currentUser ??= new AwTimelineMessageItem
                    {
                        Id = NextId("msg-user"),
                        Kind = AwTimelineItemKind.User,
                        AuthorName = "You",
                        Text = string.Empty,
                        TimestampText = FormatTimestamp(),
                    };
                    currentUserMsgId ??= userImg.MessageId;
                    currentUser.Attachments.Add(new AwAttachmentChip(
                        Id: NextId("att-img"),
                        Label: string.IsNullOrWhiteSpace(userImg.Image.AltText) ? "image" : userImg.Image.AltText,
                        FullPath: userImg.Image.FilePath ?? userImg.Image.Uri,
                        IsImage: true,
                        CanRemove: false));
                    break;

                case AcpToolCallEvent tc:
                {
                    var update = tc.Update;
                    if (!string.IsNullOrWhiteSpace(update.ParentToolCallId))
                    {
                        break;
                    }

                    if (update.WorkflowAction is "task_create" or "task_update" or "tracker_sync" or "todo_clear"
                        or "background_output" or "background_stop"
                        or "subagent_stop" or "subagent_stop_all" or "subagent_wait" or "subagent_interact"
                        or "subagent_resume" or "subagent_complete" or "subagent_list")
                    {
                        break;
                    }

                    if (update.WorkflowTasks.Count > 0)
                    {
                        SyncWorkflowTasksOnUi(update.WorkflowTasks);
                        if (string.Equals(update.WorkflowAction, "todo_write", StringComparison.Ordinal))
                        {
                            break;
                        }
                    }

                    var assistant = EnsureAssistant();
                    UpsertToolCallOnAssistantOnUi(assistant, update, isReplay: true);
                    break;
                }

                case AcpPlanEvent planEvt:
                    SyncWorkflowTasksOnUi(planEvt.Entries);
                    break;

                case AcpPlanRemovedEvent:
                    if (_state.ActivityTray.WorkflowTasks.Count > 0)
                    {
                        _state.ActivityTray.WorkflowTasks.Clear();
                        _state.ActivityTray.NotifyDerivedChanged();
                    }

                    break;

                case AcpCompactionEvent comp:
                    if (!string.IsNullOrWhiteSpace(comp.Update.Summary))
                    {
                        CommitUser();
                        CommitAssistant();
                        built.Add(new AwTimelineMessageItem
                        {
                            Id = NextId("msg-compaction"),
                            Kind = AwTimelineItemKind.System,
                            Text = comp.Update.Summary,
                            TimestampText = FormatTimestamp(),
                        });
                    }

                    break;
            }
        }

        FlushReplayTextDelta();
        CommitUser();
        CommitAssistant();

        if (built.Count == 0)
        {
            if (previousDiffs is not null)
            {
                _impactedDiffStats.Clear();
                foreach (var (key, stats) in previousDiffs)
                {
                    _impactedDiffStats[key] = stats;
                }

                RefreshImpactedStatsOnUi();
            }

            return;
        }

        if (shouldReplace)
        {
            _state.Messages.Clear();
        }

        foreach (var msg in built)
        {
            _state.Messages.Add(msg);
        }

        HydrationSource = AwTimelineHydrationSource.LiveAcp;
    }

    private void AppendReplayUserMessageOnUi(string text, string? messageId)
    {
        _replayAssistantItem = null;
        if (_replayUserItem is not null
            && (string.IsNullOrEmpty(messageId) || string.Equals(messageId, _replayUserMessageId, StringComparison.Ordinal)))
        {
            _replayUserItem.Text += text;
            return;
        }

        _replayUserMessageId = messageId;
        _replayUserItem = new AwTimelineMessageItem
        {
            Id = NextId("msg-user"),
            Kind = AwTimelineItemKind.User,
            AuthorName = "You",
            Text = text,
            TimestampText = FormatTimestamp(),
            BeforeTurnCursorId = _latestSessionCursorId,
        };
        _state.Messages.Add(_replayUserItem);
    }

    private void AppendReplayUserImageOnUi(AcpImageContent image, string? messageId)
    {
        _replayAssistantItem = null;
        if (_replayUserItem is not null
            && !string.IsNullOrEmpty(messageId)
            && !string.Equals(messageId, _replayUserMessageId, StringComparison.Ordinal))
        {
            _replayUserItem = null;
        }

        if (_replayUserItem is null)
        {
            _replayUserMessageId = messageId;
            _replayUserItem = new AwTimelineMessageItem
            {
                Id = NextId("msg-user"),
                Kind = AwTimelineItemKind.User,
                AuthorName = "You",
                Text = string.Empty,
                TimestampText = FormatTimestamp(),
                BeforeTurnCursorId = _latestSessionCursorId,
            };
            _state.Messages.Add(_replayUserItem);
        }

        _replayUserItem.Attachments.Add(new AwAttachmentChip(
            Id: NextId("att-img"),
            Label: string.IsNullOrWhiteSpace(image.AltText) ? "image" : image.AltText,
            FullPath: image.FilePath ?? image.Uri,
            IsImage: true,
            CanRemove: false));
    }

    private void AppendReplayTextOnUi(string? channel, string text)
    {
        var assistant = EnsureReplayAssistantOnUi();
        if (string.Equals(channel, "reasoning", StringComparison.Ordinal))
        {
            assistant.ThinkingText += text;
        }
        else
        {
            assistant.MarkdownText += text;
        }
    }

    private AwTimelineMessageItem EnsureReplayAssistantOnUi()
    {
        _replayUserItem = null;
        _replayUserMessageId = null;
        if (_replayAssistantItem is not null)
        {
            return _replayAssistantItem;
        }

        var created = new AwTimelineMessageItem
        {
            Id = NextId("msg-assistant"),
            Kind = AwTimelineItemKind.Assistant,
            AgentId = _state.AgentId,
            AuthorName = _state.AgentName,
            TimestampText = FormatTimestamp(),
            IsStreaming = false,
        };
        _state.Messages.Add(created);
        _replayAssistantItem = created;
        return created;
    }

    private void ApplyComposerFromSessionOnUi(
        AcpInitializeResult? initialized,
        AcpSessionModeState? modes,
        AcpSessionModelState? models,
        IReadOnlyList<AcpSessionConfigOption> configOptions,
        bool isInitialStart)
    {
        _syncingComposer = true;
        try
        {
            if (initialized is not null)
            {
                _state.Composer.SupportsImageAttachments = initialized.AgentCapabilities.PromptCapabilities.Image;
            }

            AcpSessionConfigOption? permOpt = null;
            AcpSessionConfigOption? modeOpt = null;
            AcpSessionConfigOption? modelOpt = null;
            AcpSessionConfigOption? effortOpt = null;
            AcpSessionConfigOption? fastOpt = null;
            AcpSessionConfigOption? thinkingOpt = null;

            var permConfigId = _agentDefinition?.Acp?.PermissionConfigId;
            foreach (var opt in configOptions)
            {
                if ((!string.IsNullOrWhiteSpace(permConfigId)
                        && string.Equals(opt.Id, permConfigId, StringComparison.OrdinalIgnoreCase))
                    || string.Equals(opt.Category, "_permission", StringComparison.OrdinalIgnoreCase))
                {
                    permOpt ??= opt;
                }
                else if (string.Equals(opt.Category, "mode", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(opt.Id, "mode", StringComparison.OrdinalIgnoreCase))
                {
                    modeOpt ??= opt;
                }
                else if (string.Equals(opt.Category, "model", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(opt.Category, "model_config", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(opt.Id, "model", StringComparison.OrdinalIgnoreCase))
                {
                    modelOpt ??= opt;
                }
                else if (IsEffortOption(opt))
                {
                    effortOpt ??= opt;
                }
                else if (string.Equals(opt.Id, "fast", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(opt.Category, "fast", StringComparison.OrdinalIgnoreCase))
                {
                    fastOpt ??= opt;
                }
                else if (string.Equals(opt.Id, "thinking", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(opt.Category, "thinking", StringComparison.OrdinalIgnoreCase))
                {
                    thinkingOpt ??= opt;
                }
            }

            PermissionConfigId = permOpt?.Id;
            if (permOpt is not null && !string.IsNullOrWhiteSpace(permOpt.CurrentValue))
            {
                if (TryMapAgentPermissionToUiId(permOpt.CurrentValue, out var uiPerm))
                {
                    _state.Composer.SelectPermission(uiPerm);
                }
            }

            var permValues = _agentDefinition?.Acp?.PermissionModes?.Values.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var effortValues = effortOpt is { Options.Count: > 0 }
                ? effortOpt.Options.Select(static o => o.Value).ToHashSet(StringComparer.OrdinalIgnoreCase)
                : null;
            var effortNames = effortOpt is { Options.Count: > 0 }
                ? effortOpt.Options.Select(static o => o.Name).Where(static n => !string.IsNullOrWhiteSpace(n)).ToHashSet(StringComparer.OrdinalIgnoreCase)
                : null;

            bool IsEffortDuplicate(string id, string? name) =>
                (effortValues is { Count: > 0 } && effortValues.Contains(id))
                || (effortNames is { Count: > 0 } && !string.IsNullOrWhiteSpace(name) && effortNames.Contains(name));

            // 1. Modes (fold into Permission or drop when adapter mirrors permissions/efforts into modes)
            ModeConfigId = null;
            if (modeOpt is { Options.Count: > 0 })
            {
                var allModesArePermission = permValues is { Count: > 0 }
                    && modeOpt.Options.All(m => permValues.Contains(m.Value));
                var allModesAreEffort = effortValues is { Count: > 0 }
                    && modeOpt.Options.All(m => IsEffortDuplicate(m.Value, m.Name));

                if (allModesArePermission)
                {
                    _state.Composer.ShowModeSelector = false;
                    _state.Composer.ModeChoices.Clear();
                    if (permOpt is null && !string.IsNullOrWhiteSpace(modeOpt.CurrentValue)
                        && TryMapAgentPermissionToUiId(modeOpt.CurrentValue, out var uiPerm))
                    {
                        _state.Composer.SelectPermission(uiPerm);
                    }
                }
                else if (allModesAreEffort)
                {
                    _state.Composer.ShowModeSelector = false;
                    _state.Composer.ModeChoices.Clear();
                }
                else if (modeOpt.Options.Count > 1)
                {
                    ModeConfigId = modeOpt.Id;
                    ApplyModeListOnUi(
                        modeOpt.Options.Select(static o => (o.Value, string.IsNullOrWhiteSpace(o.Name) ? o.Value : o.Name, o.Description)),
                        modeOpt.CurrentValue ?? modeOpt.Options[0].Value);
                }
                else
                {
                    _state.Composer.ShowModeSelector = false;
                    _state.Composer.ModeChoices.Clear();
                }
            }
            else if (modes is { AvailableModes.Count: > 0 })
            {
                var allModesArePermission = permValues is { Count: > 0 }
                    && modes.AvailableModes.All(m => permValues.Contains(m.Id));
                var allModesAreEffort = effortValues is { Count: > 0 }
                    && modes.AvailableModes.All(m => IsEffortDuplicate(m.Id, m.Name));

                if (allModesArePermission)
                {
                    _state.Composer.ShowModeSelector = false;
                    _state.Composer.ModeChoices.Clear();
                    if (permOpt is null && !string.IsNullOrWhiteSpace(modes.CurrentModeId)
                        && TryMapAgentPermissionToUiId(modes.CurrentModeId, out var uiPerm))
                    {
                        _state.Composer.SelectPermission(uiPerm);
                    }
                }
                else if (allModesAreEffort)
                {
                    _state.Composer.ShowModeSelector = false;
                    _state.Composer.ModeChoices.Clear();
                }
                else if (modes.AvailableModes.Count > 1)
                {
                    var currentModeId = string.IsNullOrEmpty(modes.CurrentModeId) ? modes.AvailableModes[0].Id : modes.CurrentModeId;
                    ApplyModeListOnUi(
                        modes.AvailableModes.Select(static m => (m.Id, string.IsNullOrWhiteSpace(m.Name) ? m.Id : m.Name, m.Description)),
                        currentModeId);
                }
                else
                {
                    _state.Composer.ShowModeSelector = false;
                    _state.Composer.ModeChoices.Clear();
                }
            }
            else if (isInitialStart)
            {
                _state.Composer.ShowModeSelector = false;
                _state.Composer.ModeChoices.Clear();
            }

            // 2. Models (replace active engine's static fallbacks with real live ACP models)
            if (modelOpt is { Options.Count: > 0 })
            {
                ModelConfigId = modelOpt.Id;
                HasLiveSessionModels = true;
                var currentModelId = string.IsNullOrWhiteSpace(modelOpt.CurrentValue)
                    ? modelOpt.Options[0].Value
                    : modelOpt.CurrentValue;
                ReplaceActiveEngineModelsOnUi(
                    modelOpt.Options.Select(static o => (
                        Id: o.Value,
                        Label: string.IsNullOrWhiteSpace(o.Name) ? o.Value : o.Name,
                        o.Description,
                        Meta: o.GroupName)),
                    currentModelId);
            }
            else if (models is { AvailableModels.Count: > 0 })
            {
                ModelConfigId = null;
                HasLiveSessionModels = true;
                var currentModelId = string.IsNullOrWhiteSpace(models.CurrentModelId)
                    ? models.AvailableModels[0].ModelId
                    : models.CurrentModelId;
                ReplaceActiveEngineModelsOnUi(
                    models.AvailableModels.Select(static m => (
                        Id: m.ModelId,
                        Label: string.IsNullOrWhiteSpace(m.Name) ? m.ModelId : m.Name,
                        m.Description,
                        Meta: (string?)null)),
                    currentModelId);
            }

            // 3. Effort / thought_level slider
            if (effortOpt is not null)
            {
                HasLiveEffort = true;
                EffortConfigId = effortOpt.Id;
                _effortOptionValues.Clear();
                _state.Composer.EffortLabels.Clear();
                _state.Composer.EnginePicker.EffortLabels.Clear();

                if (effortOpt.Options.Count > 0)
                {
                    var selectedIdx = 0;
                    for (var i = 0; i < effortOpt.Options.Count; i++)
                    {
                        var opt = effortOpt.Options[i];
                        var label = string.IsNullOrWhiteSpace(opt.Name) ? opt.Value : opt.Name;
                        _effortOptionValues.Add(opt.Value);
                        _state.Composer.EffortLabels.Add(label);
                        _state.Composer.EnginePicker.EffortLabels.Add(label);
                        if (string.Equals(opt.Value, effortOpt.CurrentValue, StringComparison.OrdinalIgnoreCase))
                        {
                            selectedIdx = i;
                        }
                    }

                    _state.Composer.SelectedEffortIndex = selectedIdx;
                    _state.Composer.EnginePicker.EffortIndex = selectedIdx;
                    _state.Composer.ShowEffortSelector = effortOpt.Options.Count > 1;
                }
                else
                {
                    _state.Composer.ShowEffortSelector = false;
                }
            }
            else if (isInitialStart)
            {
                // Connected ACP server has no live effort/thought_level option (e.g. agy encodes effort in model variants).
                HasLiveEffort = false;
                EffortConfigId = null;
                _effortOptionValues.Clear();
                _state.Composer.EffortLabels.Clear();
                _state.Composer.EnginePicker.EffortLabels.Clear();
                _state.Composer.ShowEffortSelector = false;
            }

            // 4. Fast & Thinking toggles
            if (fastOpt is not null)
            {
                FastConfigId = fastOpt.Id;
                FastConfigIsBoolean = string.Equals(fastOpt.Type, "boolean", StringComparison.OrdinalIgnoreCase);
                var isFast = fastOpt.CurrentBoolValue
                    ?? (string.Equals(fastOpt.CurrentValue, "true", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(fastOpt.CurrentValue, "on", StringComparison.OrdinalIgnoreCase));
                _state.Composer.FastMode = isFast;
                _state.Composer.EnginePicker.FastMode = isFast;
                _state.Composer.ShowFastToggle = true;
                _state.Composer.EnginePicker.SupportsFastMode = true;
            }
            else if (isInitialStart)
            {
                FastConfigId = null;
                _state.Composer.ShowFastToggle = false;
                _state.Composer.EnginePicker.SupportsFastMode = false;
            }

            if (thinkingOpt is not null)
            {
                ThinkingConfigId = thinkingOpt.Id;
                var isThinking = thinkingOpt.CurrentBoolValue
                    ?? !string.Equals(thinkingOpt.CurrentValue, "false", StringComparison.OrdinalIgnoreCase);
                _state.Composer.ThinkingEnabled = isThinking;
                _state.Composer.EnginePicker.ThinkingEnabled = isThinking;
                _state.Composer.ShowThinkingToggle = true;
                _state.Composer.EnginePicker.SupportsThinkingToggle = true;
            }
            else if (isInitialStart)
            {
                ThinkingConfigId = null;
                _state.Composer.ShowThinkingToggle = false;
                _state.Composer.EnginePicker.SupportsThinkingToggle = false;
            }

            // 5. Remaining unmapped ACP config options -> CustomConfigOptions
            _state.Composer.CustomConfigOptions.Clear();
            foreach (var opt in configOptions)
            {
                if (ReferenceEquals(opt, permOpt)
                    || ReferenceEquals(opt, modeOpt)
                    || ReferenceEquals(opt, modelOpt)
                    || ReferenceEquals(opt, effortOpt)
                    || ReferenceEquals(opt, fastOpt)
                    || ReferenceEquals(opt, thinkingOpt))
                {
                    continue;
                }

                if (!string.Equals(opt.Type, "boolean", StringComparison.OrdinalIgnoreCase) && opt.Options.Count == 0)
                {
                    continue;
                }

                var item = new AwCustomConfigOption
                {
                    Id = opt.Id,
                    Name = string.IsNullOrWhiteSpace(opt.Name) ? opt.Id : opt.Name,
                    Description = opt.Description,
                    IsBoolean = string.Equals(opt.Type, "boolean", StringComparison.OrdinalIgnoreCase),
                    BoolValue = opt.CurrentBoolValue ?? false,
                    SelectedChoiceId = opt.CurrentValue ?? string.Empty,
                };

                foreach (var choice in opt.Options)
                {
                    item.Choices.Add(new AwChoiceItem(
                        Id: choice.Value,
                        Label: string.IsNullOrWhiteSpace(choice.Name) ? choice.Value : choice.Name,
                        Description: choice.Description,
                        IsSelected: string.Equals(choice.Value, opt.CurrentValue, StringComparison.Ordinal)));
                }

                _state.Composer.CustomConfigOptions.Add(item);
            }
        }
        finally
        {
            _syncingComposer = false;
        }
    }

    private void ApplyModeListOnUi(IEnumerable<(string Id, string Label, string? Description)> items, string currentModeId)
    {
        _state.Composer.ModeChoices.Clear();
        foreach (var (id, label, description) in items)
        {
            var selected = string.Equals(id, currentModeId, StringComparison.Ordinal);
            _state.Composer.ModeChoices.Add(new AwChoiceItem(
                Id: id,
                Label: label,
                Description: description,
                IsSelected: selected));
            if (selected && string.IsNullOrWhiteSpace(_state.Composer.SelectedCustomAgentId))
            {
                _state.Composer.SelectedModeId = id;
                _state.Composer.SelectedModeLabel = label;
            }
        }

        _state.Composer.ShowModeSelector = _state.Composer.ModeChoices.Count > 1;
    }

    private void ReplaceActiveEngineModelsOnUi(
        IEnumerable<(string Id, string Label, string? Description, string? Meta)> items,
        string currentModelId)
    {
        var pinnedIds = new HashSet<string>(StringComparer.Ordinal);
        for (var i = _state.Composer.EnginePicker.Models.Count - 1; i >= 0; i--)
        {
            var existing = _state.Composer.EnginePicker.Models[i];
            if (string.Equals(existing.EngineId, _state.AgentId, StringComparison.OrdinalIgnoreCase))
            {
                if (existing.IsPinned)
                {
                    pinnedIds.Add(existing.Id);
                }

                _state.Composer.EnginePicker.Models.RemoveAt(i);
            }
        }

        var insertIndex = 0;
        AwEngineModelItem? matched = null;
        foreach (var (id, label, description, meta) in items)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                continue;
            }

            var selected = string.Equals(id, currentModelId, StringComparison.Ordinal);
            var iconKey = ModelIcons.KeyFor(id) ?? ModelIcons.KeyFor(label) ?? _state.AgentId;
            var modelItem = new AwEngineModelItem(
                Id: id,
                EngineId: _state.AgentId,
                Label: label,
                Description: description,
                Meta: meta,
                ModelIconKey: iconKey,
                IsPinned: pinnedIds.Contains(id),
                IsSelected: selected);
            _state.Composer.EnginePicker.Models.Insert(insertIndex++, modelItem);
            if (selected)
            {
                matched = modelItem;
            }
        }

        if (matched is null && insertIndex > 0)
        {
            matched = _state.Composer.EnginePicker.Models[0];
            _state.Composer.EnginePicker.Models[0] = matched with { IsSelected = true };
        }

        if (matched is not null)
        {
            _state.Composer.SelectedModelId = matched.Id;
            _state.Composer.SelectedModelLabel = matched.Label;
            _state.Composer.SelectedModelIconKey = matched.ModelIconKey ?? _state.AgentId;
            _state.Composer.EnginePicker.SelectedEngineId = _state.AgentId;
            _state.Composer.EnginePicker.SelectModel(matched.Id);
            _state.Composer.ShowModelSelector = true;
        }
    }

    private void ApplyContextUsageOnUi(AcpContextUsage usage)
    {
        if (usage.Used > 0)
        {
            _state.ContextUsedTokens = usage.Used;
        }

        if (usage.Size > 0)
        {
            _state.ContextWindowTokens = usage.Size;
            var pct = Math.Clamp(Math.Round(usage.Used * 100.0 / usage.Size), 0.0, 100.0);
            _state.ContextUsagePercent = pct;
            _state.ContextUsageLabel = $"{((int)pct).ToString(CultureInfo.InvariantCulture)}%";
        }
        else if (usage.Used > 0)
        {
            _state.ContextUsagePercent = 0.0;
            _state.ContextUsageLabel = FormatTokenCount(usage.Used);
        }

        if (usage.CostAmount is > 0.0)
        {
            _state.SessionCostAmount = usage.CostAmount.Value;
            if (!string.IsNullOrWhiteSpace(usage.CostCurrency))
            {
                _state.SessionCostCurrency = usage.CostCurrency;
            }
        }
    }

    private void ApplyTokenUsageOnUi(AcpUsage usage)
    {
        var total = usage.TotalTokens > 0 ? usage.TotalTokens : usage.InputTokens + usage.OutputTokens;
        if (usage.InputTokens > 0)
        {
            _state.SessionInputTokens = usage.InputTokens;
        }

        if (usage.OutputTokens > 0)
        {
            _state.SessionOutputTokens = usage.OutputTokens;
        }

        if (total > 0)
        {
            _state.SessionTotalTokens = total;
            if (!_state.ContextUsageLabel.EndsWith('%'))
            {
                _state.ContextUsageLabel = FormatTokenCount(total);
            }
        }

        if (usage.CachedReadTokens is > 0)
        {
            _state.SessionCacheReadTokens = usage.CachedReadTokens.Value;
            _state.Composer.CacheUsageText = $"Cache {FormatTokenCount(usage.CachedReadTokens.Value)}";
        }

        if (usage.CachedWriteTokens is > 0)
        {
            _state.SessionCacheWriteTokens = usage.CachedWriteTokens.Value;
        }
    }

    private void RecordImpactedDiffsOnUi(string stepId, IReadOnlyList<AcpToolDiff> diffs)
    {
        var pathComparer = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        for (var i = 0; i < diffs.Count; i++)
        {
            var diff = diffs[i];
            if (string.IsNullOrWhiteSpace(diff.Path))
            {
                continue;
            }

            var normalizedPath = diff.Path.Trim();
            var pathKey = OperatingSystem.IsLinux() ? normalizedPath : normalizedPath.ToLowerInvariant();
            var (added, removed) = CountDiffLines(diff);
            var key = (stepId, pathKey);
            _impactedDiffStats[key] = (added, removed);

            var status = string.IsNullOrEmpty(diff.OldText) && !string.IsNullOrEmpty(diff.NewText)
                ? "A"
                : (!string.IsNullOrEmpty(diff.OldText) && string.IsNullOrEmpty(diff.NewText) ? "D" : "M");
            var boundedOriginal = diff.OldText is { Length: > MaxToolDiffTextChars }
                ? diff.OldText[..MaxToolDiffTextChars]
                : diff.OldText;
            var boundedModified = diff.NewText is { Length: > MaxToolDiffTextChars }
                ? diff.NewText[..MaxToolDiffTextChars]
                : diff.NewText;
            RecordImpactedFileDetailOnUi(pathKey, normalizedPath, status, boundedOriginal, boundedModified);
        }

        RefreshImpactedStatsOnUi(pathComparer);
    }

    private void RecordImpactedFileDetailOnUi(
        string pathKey,
        string displayPath,
        string status,
        string? diffOriginal,
        string? diffModified)
    {
        var seq = ++_impactedFileSequence;
        if (_impactedFileDetails.TryGetValue(pathKey, out var detail))
        {
            detail.DisplayPath = displayPath;
            detail.Sequence = seq;
            if (string.Equals(status, "D", StringComparison.Ordinal))
            {
                detail.Status = "D";
            }
            else if (!string.Equals(detail.Status, "A", StringComparison.Ordinal))
            {
                detail.Status = status;
            }

            if (detail.DiffOriginal is null && diffOriginal is not null)
            {
                detail.DiffOriginal = diffOriginal;
            }

            if (diffModified is not null)
            {
                detail.DiffModified = diffModified;
            }
        }
        else
        {
            _impactedFileDetails[pathKey] = new ImpactedFileDetail
            {
                DisplayPath = displayPath,
                Status = status,
                DiffOriginal = diffOriginal,
                DiffModified = diffModified,
                Sequence = seq,
            };
        }
    }

    private void RefreshImpactedStatsOnUi(StringComparer? pathComparer = null)
    {
        if (_impactedDiffStats.Count == 0)
        {
            _state.ImpactedFilesCount = 0;
            _state.ImpactedAdded = 0;
            _state.ImpactedRemoved = 0;
            if (_state.ImpactedFiles.Count > 0)
            {
                _state.ImpactedFiles.Clear();
            }

            return;
        }

        var comparer = pathComparer ?? (OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        var perFileTotals = new Dictionary<string, (int Added, int Removed)>(comparer);
        var totalAdded = 0;
        var totalRemoved = 0;
        foreach (var (key, stats) in _impactedDiffStats)
        {
            if (perFileTotals.TryGetValue(key.Path, out var existing))
            {
                perFileTotals[key.Path] = (existing.Added + stats.Added, existing.Removed + stats.Removed);
            }
            else
            {
                perFileTotals[key.Path] = stats;
            }

            totalAdded += stats.Added;
            totalRemoved += stats.Removed;
        }

        _state.ImpactedFilesCount = perFileTotals.Count;
        _state.ImpactedAdded = totalAdded;
        _state.ImpactedRemoved = totalRemoved;

        var rows = new List<(long Seq, AwImpactedFileItem Item)>(perFileTotals.Count);
        var workDir = _state.WorkingDirectory;
        foreach (var (pathKey, totals) in perFileTotals)
        {
            _impactedFileDetails.TryGetValue(pathKey, out var detail);
            var rawPath = detail?.DisplayPath ?? pathKey;
            var displayRel = rawPath;
            if (!string.IsNullOrWhiteSpace(workDir) && Path.IsPathRooted(rawPath))
            {
                try
                {
                    var rel = Path.GetRelativePath(workDir, rawPath).Replace('\\', '/');
                    if (!rel.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(rel))
                    {
                        displayRel = rel;
                    }
                }
                catch (ArgumentException)
                {
                }
            }

            var normalizedDisplay = displayRel.Replace('\\', '/');
            var lastSlash = normalizedDisplay.LastIndexOf('/');
            var fileName = lastSlash >= 0 ? normalizedDisplay[(lastSlash + 1)..] : normalizedDisplay;
            var dirPath = lastSlash > 0 ? normalizedDisplay[..lastSlash] : string.Empty;
            rows.Add((
                detail?.Sequence ?? 0,
                new AwImpactedFileItem(
                    Path: rawPath,
                    FileName: fileName,
                    DirectoryPath: dirPath,
                    Status: detail?.Status ?? "M",
                    Added: totals.Added,
                    Removed: totals.Removed,
                    DiffOriginal: detail?.DiffOriginal,
                    DiffModified: detail?.DiffModified)));
        }

        rows.Sort(static (a, b) => b.Seq.CompareTo(a.Seq));

        _state.ImpactedFiles.Clear();
        var limit = Math.Min(rows.Count, 200);
        for (var i = 0; i < limit; i++)
        {
            _state.ImpactedFiles.Add(rows[i].Item);
        }
    }

    private bool TryMapAgentPermissionToUiId(string agentPermissionValue, out string uiPermissionId)
    {
        if (_agentDefinition?.Acp?.PermissionModes is { Count: > 0 } permMap)
        {
            foreach (var (unifiedKey, wireValue) in permMap)
            {
                if (string.Equals(wireValue, agentPermissionValue, StringComparison.OrdinalIgnoreCase))
                {
                    uiPermissionId = ToUiPermissionId(unifiedKey);
                    return true;
                }
            }
        }

        var candidate = ToUiPermissionId(agentPermissionValue);
        uiPermissionId = candidate;
        return _state.Composer.PermissionStops.Any(s => string.Equals(s.Id, candidate, StringComparison.Ordinal));
    }

    private static bool IsEffortOption(AcpSessionConfigOption opt) =>
        string.Equals(opt.Category, "thought_level", StringComparison.OrdinalIgnoreCase)
        || string.Equals(opt.Category, "reasoning_effort", StringComparison.OrdinalIgnoreCase)
        || string.Equals(opt.Category, "effort", StringComparison.OrdinalIgnoreCase)
        || string.Equals(opt.Id, "thought_level", StringComparison.OrdinalIgnoreCase)
        || string.Equals(opt.Id, "reasoning_effort", StringComparison.OrdinalIgnoreCase)
        || string.Equals(opt.Id, "effort", StringComparison.OrdinalIgnoreCase);

    private static string ToUiPermissionId(string? mode) =>
        mode?.Trim() switch
        {
            PermissionModes.Full or "bypassPermissions" => "bypassPermissions",
            PermissionModes.AcceptEdits => "acceptEdits",
            PermissionModes.Plan => "plan",
            PermissionModes.Auto => "auto",
            PermissionModes.DontAsk => "dontAsk",
            _ => "default",
        };

    private static string FormatTokenCount(long tokens)
    {
        if (tokens >= 1_000_000)
        {
            return $"{(tokens / 1_000_000.0).ToString("0.#", CultureInfo.InvariantCulture)}M tok";
        }

        if (tokens >= 10_000)
        {
            return $"{(tokens / 1_000.0).ToString("0.#", CultureInfo.InvariantCulture)}k tok";
        }

        return $"{tokens.ToString(CultureInfo.InvariantCulture)} tok";
    }

    private static (int Added, int Removed) CountDiffLines(AcpToolDiff diff)
    {
        var added = 0;
        var removed = 0;
        if (!string.IsNullOrWhiteSpace(diff.GitPatch))
        {
            foreach (var raw in diff.GitPatch.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
            {
                if (raw.StartsWith("+++", StringComparison.Ordinal) || raw.StartsWith("---", StringComparison.Ordinal))
                {
                    continue;
                }

                if (raw.StartsWith('+'))
                {
                    added++;
                }
                else if (raw.StartsWith('-'))
                {
                    removed++;
                }
            }

            return (added, removed);
        }

        if (!string.IsNullOrEmpty(diff.OldText) && !string.IsNullOrEmpty(diff.NewText))
        {
            var hunks = GitLineDiff.ComputeHunks(diff.OldText, diff.NewText);
            foreach (var hunk in hunks)
            {
                switch (hunk.Kind)
                {
                    case GitLineHunkKind.Added:
                        added += Math.Max(0, hunk.EndLine - hunk.StartLine + 1);
                        break;
                    case GitLineHunkKind.Deleted:
                        removed += Math.Max(0, hunk.OldEndLine - hunk.OldStartLine + 1);
                        break;
                    case GitLineHunkKind.Modified:
                        added += Math.Max(0, hunk.EndLine - hunk.StartLine + 1);
                        removed += Math.Max(0, hunk.OldEndLine - hunk.OldStartLine + 1);
                        break;
                }
            }

            return (added, removed);
        }

        if (!string.IsNullOrEmpty(diff.OldText))
        {
            removed = diff.OldText.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Length;
        }

        if (!string.IsNullOrEmpty(diff.NewText))
        {
            added = diff.NewText.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Length;
        }

        return (added, removed);
    }

    private void ApplyCommandsOnUi(IReadOnlyList<AcpAvailableCommand> commands)
    {
        for (var i = _state.Composer.MentionPicker.AllItems.Count - 1; i >= 0; i--)
        {
            if (_state.Composer.MentionPicker.AllItems[i].Category == AwMentionCategory.Commands)
            {
                _state.Composer.MentionPicker.AllItems.RemoveAt(i);
            }
        }

        foreach (var cmd in commands)
        {
            if (string.IsNullOrWhiteSpace(cmd.Name))
            {
                continue;
            }

            var slash = cmd.Name.StartsWith('/') ? cmd.Name : "/" + cmd.Name;
            _state.Composer.MentionPicker.AllItems.Add(new AwMentionRow(
                Id: "cmd-" + cmd.Name,
                Title: slash,
                InsertText: slash,
                Category: AwMentionCategory.Commands,
                Subtitle: cmd.Description));
        }
    }

    private bool HasActiveRootTurnOnUi() =>
        _uiActiveTurnEpoch != 0
        || _v2AutonomousTurnActive
        || _autonomousTurnTaskIds.Count > 0;

    private AwTimelineMessageItem EnsureActiveAssistantOnUi()
    {
        if (_activeAssistantItem is { } existing)
        {
            return existing;
        }

        MarkdownStream? stream = null;
        if (_state.IsHostVisible)
        {
            stream = AwMarkdownServicesFactory.CreateStream(_markdownServices, smooth: true);
            _ownedStreams.Add(stream);
        }

        var created = new AwTimelineMessageItem
        {
            Id = NextId("msg-assistant"),
            Kind = AwTimelineItemKind.Assistant,
            AgentId = _state.AgentId,
            AuthorName = _state.AgentName,
            TimestampText = FormatTimestamp(),
            MarkdownStream = stream,
            IsStreaming = true,
        };

        _state.Messages.Add(created);
        _activeAssistantItem = created;
        _activeMarkdownBuffer = new StringBuilder();
        _pendingHiddenMarkdownDelta = null;
        _activeThinkingBuffer = new StringBuilder();
        _lastThinkingFlushTimestamp = 0;
        _hasUnflushedThinking = false;
        return created;
    }

    private void OnHostVisibilityChanged(object? sender, bool visible)
    {
        if (_disposed || !visible)
        {
            // When going hidden, keep any existing MarkdownStream AST warm so rapid tab switches
            // only push the small hidden delta rather than re-parsing the entire document.
            return;
        }

        RunOnUiSync(() =>
        {
            if (_disposed || _activeAssistantItem is not { IsStreaming: true } active)
            {
                return;
            }

            if (_hasUnflushedThinking && _activeThinkingBuffer is { Length: > 0 } thinking)
            {
                _lastThinkingFlushTimestamp = _timeProvider.GetTimestamp();
                _hasUnflushedThinking = false;
                active.ThinkingText = thinking.ToString();
            }

            var pushedBacklog = false;
            if (active.MarkdownStream is { } existingStream)
            {
                if (_pendingHiddenMarkdownDelta is { Length: > 0 } delta)
                {
                    if (delta.Length <= MaxWarmDeltaPushChars)
                    {
                        try
                        {
                            existingStream.Push(delta.ToString());
                            delta.Clear();
                            pushedBacklog = true;
                        }
                        catch (ArgumentOutOfRangeException)
                        {
                            ReplaceActiveStreamWithCatchupOnUi(active, existingStream);
                            pushedBacklog = true;
                        }
                    }
                    else
                    {
                        // Large hidden delta: replace with an instant catch-up stream seeded from the full buffer
                        // rather than dumping thousands of chars into a smooth StreamPacer.
                        ReplaceActiveStreamWithCatchupOnUi(active, existingStream);
                        pushedBacklog = true;
                    }
                }
            }
            else
            {
                var backlog = _activeMarkdownBuffer is { Length: > 0 } buf ? buf.ToString() : null;
                var resumedStream = AwMarkdownServicesFactory.CreateStream(_markdownServices, smooth: backlog is null);
                _ownedStreams.Add(resumedStream);
                if (backlog is not null)
                {
                    resumedStream.Push(backlog);
                    pushedBacklog = true;
                }

                _pendingHiddenMarkdownDelta?.Clear();
                active.MarkdownStream = resumedStream;
            }

            if (pushedBacklog)
            {
                _state.NotifyStreamingChunkReceived();
            }
        });
    }

    private void ReplaceActiveStreamWithCatchupOnUi(AwTimelineMessageItem active, MarkdownStream staleStream)
    {
        _ownedStreams.Remove(staleStream);
        staleStream.Dispose();

        var backlog = _activeMarkdownBuffer is { Length: > 0 } buf ? buf.ToString() : null;
        var catchupStream = AwMarkdownServicesFactory.CreateStream(_markdownServices, smooth: false);
        _ownedStreams.Add(catchupStream);
        if (backlog is not null)
        {
            catchupStream.Push(backlog);
        }

        _pendingHiddenMarkdownDelta?.Clear();
        active.MarkdownStream = catchupStream;
    }

    private void CloseLingeringAssistantOnUi()
    {
        CompleteActiveAssistantOnUi(removeIfEmpty: true);
    }

    private void CompleteActiveAssistantOnUi(bool removeIfEmpty)
    {
        if (_activeAssistantItem is not { } item)
        {
            return;
        }

        if (_activeMarkdownBuffer is { Length: > 0 } md)
        {
            item.MarkdownText = md.ToString();
        }

        if (_activeThinkingBuffer is { Length: > 0 } thinking)
        {
            item.ThinkingText = thinking.ToString();
        }

        var completedStream = item.MarkdownStream;
        string? pendingDeltaText = null;
        if (completedStream is not null && _pendingHiddenMarkdownDelta is { Length: > 0 } pendingDelta)
        {
            if (_state.IsHostVisible)
            {
                pendingDeltaText = pendingDelta.ToString();
            }
            else
            {
                // Completed while hidden with un-pushed delta: detach stale stream so MarkdownText renders cleanly.
                item.MarkdownStream = null;
                _ownedStreams.Remove(completedStream);
                completedStream.Dispose();
                completedStream = null;
            }

            pendingDelta.Clear();
        }

        if (completedStream is not null)
        {
            try
            {
                if (pendingDeltaText is not null)
                {
                    completedStream.Push(pendingDeltaText);
                }

                completedStream.Complete();
            }
            catch (ArgumentOutOfRangeException)
            {
                // Upstream StreamMark StreamPacer can throw negative-length Array.Copy under
                // high-frequency concurrent push/completion; item.MarkdownText already holds the full text.
                item.MarkdownStream = null;
                _ownedStreams.Remove(completedStream);
                completedStream.Dispose();
                completedStream = null;
            }
        }

        item.IsStreaming = false;

        var removed = removeIfEmpty
            && string.IsNullOrWhiteSpace(item.MarkdownText)
            && string.IsNullOrWhiteSpace(item.ThinkingText)
            && item.ToolCalls.Count == 0;

        if (removed)
        {
            _state.Messages.Remove(item);
            if (completedStream is not null)
            {
                item.MarkdownStream = null;
                _ownedStreams.Remove(completedStream);
                completedStream.Dispose();
            }
        }
        else if (completedStream is not null)
        {
            _completedStreams.Enqueue((item, completedStream));
            PruneCompletedStreamsOnUi();
        }

        _activeAssistantItem = null;
        _activeMarkdownBuffer = null;
        _pendingHiddenMarkdownDelta = null;
        _activeThinkingBuffer = null;
        _lastThinkingFlushTimestamp = 0;
        _hasUnflushedThinking = false;
        _activeToolOutputBuffers.Clear();
    }

    private void PruneCompletedStreamsOnUi()
    {
        while (_completedStreams.Count > MaxRetainedCompletedStreams)
        {
            var (oldItem, oldStream) = _completedStreams.Dequeue();
            if (ReferenceEquals(oldItem.MarkdownStream, oldStream))
            {
                oldItem.MarkdownStream = null;
            }

            _ownedStreams.Remove(oldStream);
            oldStream.Dispose();
        }
    }

    private static void AppendBounded(StringBuilder buffer, string delta, int maxChars, string truncationPrefix)
    {
        buffer.Append(delta);
        if (buffer.Length <= maxChars)
        {
            return;
        }

        var keep = Math.Max(1, maxChars - truncationPrefix.Length);
        var removeCount = buffer.Length - keep;
        var scanLimit = Math.Min(buffer.Length, removeCount + 128);
        for (var i = removeCount; i < scanLimit; i++)
        {
            if (buffer[i] == '\n')
            {
                removeCount = i + 1;
                break;
            }
        }

        if (removeCount > 0 && removeCount < buffer.Length)
        {
            buffer.Remove(0, removeCount);
        }

        if (buffer.Length < truncationPrefix.Length
            || !buffer.ToString(0, truncationPrefix.Length).Equals(truncationPrefix, StringComparison.Ordinal))
        {
            buffer.Insert(0, truncationPrefix);
        }
    }

    private static string TruncateHeadTail(string text, int maxChars, string truncationPrefix)
    {
        if (text.Length <= maxChars)
        {
            return text;
        }

        var keep = Math.Max(1, maxChars - truncationPrefix.Length);
        var start = text.Length - keep;
        var nl = text.IndexOf('\n', start);
        if (nl >= start && nl + 1 < text.Length && nl - start < 128)
        {
            start = nl + 1;
        }

        return truncationPrefix + text[start..];
    }

    private void RunOnUiSync(Action action)
    {
        if (_dispatcher is null || _dispatcher.CheckAccess())
        {
            action();
            return;
        }

        _dispatcher.InvokeAsync(action).GetAwaiter().GetResult();
    }

    private string NextId(string prefix) =>
        $"{prefix}-{Interlocked.Increment(ref _sequenceCounter).ToString(CultureInfo.InvariantCulture)}";

    private string FormatTimestamp(DateTimeOffset? timestamp = null) =>
        (timestamp?.ToLocalTime() ?? _timeProvider.GetLocalNow()).ToString("HH:mm", CultureInfo.InvariantCulture);

    private static bool IsReplayContentEvent(AcpRuntimeEvent evt) =>
        evt is AcpUserMessageEvent
            or AcpUserImageEvent
            or AcpTextDeltaEvent
            or AcpImageEvent
            or AcpAudioEvent
            or AcpToolCallEvent
            or AcpPlanEvent
            or AcpPlanRemovedEvent
            or AcpCompactionEvent
            or AcpCursorUpdatedEvent;

    private static bool IsTurnScopedEvent(AcpRuntimeEvent evt) =>
        evt is AcpTextDeltaEvent
            or AcpImageEvent
            or AcpAudioEvent
            or AcpToolCallEvent
            or AcpPlanEvent
            or AcpCompactionEvent;

    private static bool IsPureStdoutDeltaToolCall(AcpToolCallEvent evt)
    {
        var u = evt.Update;
        return !string.IsNullOrEmpty(u.StdoutDelta)
            && !string.IsNullOrEmpty(u.ToolCallId)
            && u.Status is null
            && u.Title is null
            && u.Name is null
            && u.Command is null
            && u.Diffs.Count == 0
            && u.TextOutputs.Count == 0
            && u.WorkflowTasks.Count == 0
            && !u.IsSubagentLaunch
            && !u.IsBackground;
    }

    private static string ResolveToolTarget(AcpToolCallUpdate update)
    {
        if (update.Diffs.Count > 0 && !string.IsNullOrWhiteSpace(update.Diffs[0].Path))
        {
            return update.Diffs[0].Path;
        }

        if (update.Locations.Count > 0 && !string.IsNullOrWhiteSpace(update.Locations[0].Path))
        {
            var loc = update.Locations[0];
            return loc.Line is { } line ? $"{loc.Path}:{line.ToString(CultureInfo.InvariantCulture)}" : loc.Path;
        }

        return update.Description ?? update.WorkingDirectory ?? string.Empty;
    }

    private static string MapToolStatus(string? status) =>
        status?.ToLowerInvariant() switch
        {
            "completed" or "done" => "done",
            "failed" or "error" => "failed",
            _ => "running",
        };

    private static (int Added, int Removed) ApplySavedDiffTextToToolStep(AwToolCallStep step, string? primaryPath, string diffText)
    {
        step.DiffFilePath = primaryPath ?? string.Empty;
        step.DiffLines.Clear();

        var lines = diffText.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var hasDiffMarkers = false;
        foreach (var raw in lines)
        {
            if (raw.StartsWith('+') || raw.StartsWith('-'))
            {
                hasDiffMarkers = true;
                break;
            }
        }

        var added = 0;
        var removed = 0;
        foreach (var raw in lines)
        {
            if (hasDiffMarkers)
            {
                if (raw.StartsWith("+++", StringComparison.Ordinal)
                    || raw.StartsWith("---", StringComparison.Ordinal)
                    || raw.StartsWith("@@", StringComparison.Ordinal)
                    || raw.StartsWith("diff --git", StringComparison.Ordinal))
                {
                    step.DiffLines.Add(new AwDiffLine(AwDiffLineKind.Context, raw));
                    continue;
                }

                if (raw.StartsWith('+'))
                {
                    step.DiffLines.Add(new AwDiffLine(AwDiffLineKind.Add, raw));
                    added++;
                }
                else if (raw.StartsWith('-'))
                {
                    step.DiffLines.Add(new AwDiffLine(AwDiffLineKind.Remove, raw));
                    removed++;
                }
                else
                {
                    step.DiffLines.Add(new AwDiffLine(AwDiffLineKind.Context, raw));
                }
            }
            else
            {
                step.DiffLines.Add(new AwDiffLine(AwDiffLineKind.Add, "+ " + raw));
                added++;
            }
        }

        return (added, removed);
    }

    private static void ApplyDiffToToolStep(AwToolCallStep step, AcpToolDiff diff)
    {
        step.DiffFilePath = diff.Path;
        step.DiffOriginal = diff.OldText is { Length: > MaxToolDiffTextChars }
            ? diff.OldText[..MaxToolDiffTextChars]
            : (diff.OldText ?? string.Empty);
        step.DiffModified = diff.NewText is { Length: > MaxToolDiffTextChars }
            ? diff.NewText[..MaxToolDiffTextChars]
            : diff.NewText;
        step.DiffLines.Clear();

        if (!string.IsNullOrWhiteSpace(diff.GitPatch))
        {
            var truncated = false;
            foreach (var raw in diff.GitPatch.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
            {
                if (raw.StartsWith("+++", StringComparison.Ordinal) || raw.StartsWith("---", StringComparison.Ordinal))
                {
                    continue;
                }

                if (step.DiffLines.Count >= MaxToolDiffLines)
                {
                    truncated = true;
                    break;
                }

                if (raw.StartsWith('+'))
                {
                    step.DiffLines.Add(new AwDiffLine(AwDiffLineKind.Add, raw));
                }
                else if (raw.StartsWith('-'))
                {
                    step.DiffLines.Add(new AwDiffLine(AwDiffLineKind.Remove, raw));
                }
                else
                {
                    step.DiffLines.Add(new AwDiffLine(AwDiffLineKind.Context, raw));
                }
            }

            if (truncated)
            {
                step.DiffLines.Add(new AwDiffLine(AwDiffLineKind.Context, "… (diff preview truncated — open diff tab for full view)"));
            }

            return;
        }

        var truncatedInline = false;
        if (!string.IsNullOrEmpty(diff.OldText))
        {
            foreach (var oldLine in diff.OldText.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
            {
                if (step.DiffLines.Count >= MaxToolDiffLines)
                {
                    truncatedInline = true;
                    break;
                }

                step.DiffLines.Add(new AwDiffLine(AwDiffLineKind.Remove, "- " + oldLine));
            }
        }

        if (!truncatedInline && !string.IsNullOrEmpty(diff.NewText))
        {
            foreach (var newLine in diff.NewText.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
            {
                if (step.DiffLines.Count >= MaxToolDiffLines)
                {
                    truncatedInline = true;
                    break;
                }

                step.DiffLines.Add(new AwDiffLine(AwDiffLineKind.Add, "+ " + newLine));
            }
        }

        if (truncatedInline)
        {
            step.DiffLines.Add(new AwDiffLine(AwDiffLineKind.Context, "… (diff preview truncated — open diff tab for full view)"));
        }
    }

    private static string BuildPermissionDescription(AcpPermissionRequest request, bool isPlan)
    {
        if (isPlan && !string.IsNullOrWhiteSpace(request.ActionDetail))
        {
            return request.ActionDetail;
        }

        var parts = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(request.WarningMessage))
        {
            parts.Add(request.WarningMessage);
        }

        if (!string.IsNullOrWhiteSpace(request.ActionDetail))
        {
            parts.Add(request.ActionDetail);
        }

        if (!string.IsNullOrWhiteSpace(request.ToolCall.Description))
        {
            parts.Add(request.ToolCall.Description);
        }

        return string.Join(" — ", parts);
    }

    private static string BuildToolArgumentsPreview(AcpToolCallUpdate toolCall)
    {
        if (!string.IsNullOrWhiteSpace(toolCall.Command))
        {
            return toolCall.Command;
        }

        if (toolCall.Locations.Count > 0)
        {
            return toolCall.Locations[0].Path;
        }

        return toolCall.RawInput?.GetRawText() ?? string.Empty;
    }

    private static void PopulatePlanSteps(AwApprovalCardState card, string? planMarkdown)
    {
        if (string.IsNullOrWhiteSpace(planMarkdown))
        {
            return;
        }

        var lines = planMarkdown.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        foreach (var raw in lines)
        {
            var trimmed = raw.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
            {
                continue;
            }

            if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal))
            {
                trimmed = trimmed[2..].Trim();
            }
            else if (trimmed.Length > 2 && char.IsDigit(trimmed[0]))
            {
                var dot = trimmed.IndexOf('.');
                if (dot > 0 && dot < 4 && dot + 1 < trimmed.Length)
                {
                    trimmed = trimmed[(dot + 1)..].Trim();
                }
            }

            if (trimmed.Length > 0)
            {
                card.PlanSteps.Add(trimmed);
            }
        }
    }

    private void NotifyPostApprovalActivityOnUi()
    {
        if (_pendingApprovals.IsEmpty && IsTurnActive)
        {
            RunOnUiSync(() =>
            {
                _state.StatusText = AppLangResources.Get(AppLangResourceKind.AgentGuiStatusThinking);
                OnActivityChanged?.Invoke(ItemActivity.Working);
            });
        }
    }

    private static string SelectAllowOptionId(IReadOnlyList<AcpPermissionOption> options) =>
        AcpPermissionCoordinator.SelectAllowOptionId(options)
        ?? options.FirstOrDefault()?.OptionId
        ?? "allow_once";

    private static string SelectAllowAlwaysOptionId(IReadOnlyList<AcpPermissionOption> options) =>
        options.FirstOrDefault(static o => o.Kind == "allow_always")?.OptionId
        ?? SelectAllowOptionId(options);

    private static string? SelectRejectOptionId(IReadOnlyList<AcpPermissionOption> options) =>
        options.FirstOrDefault(static o => o.Kind == "reject_once")?.OptionId
        ?? options.FirstOrDefault(static o => o.Kind == "reject_always")?.OptionId;

    private static string NormalizePermissionMode(string? permissionId) =>
        permissionId switch
        {
            "bypassPermissions" => PermissionModes.Full,
            "acceptEdits" => PermissionModes.AcceptEdits,
            "dontAsk" => PermissionModes.DontAsk,
            "plan" => PermissionModes.Plan,
            "auto" => PermissionModes.Auto,
            _ => PermissionModes.Default,
        };

    private static Dictionary<string, IReadOnlyList<string>> BuildQuestionAnswerMap(AcpQuestionRequest request, string answer)
    {
        var map = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        if (request.Questions.Count == 0)
        {
            map["answer"] = [answer];
            return map;
        }

        foreach (var q in request.Questions)
        {
            var key = string.IsNullOrWhiteSpace(q.Id) ? "answer" : q.Id;
            map[key] = [answer];
        }

        return map;
    }

    private static Dictionary<string, IReadOnlyList<string>> CollectQuestionAnswersFromCard(AwApprovalCardState card)
    {
        var map = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var q in card.Questions)
        {
            var key = string.IsNullOrWhiteSpace(q.Id) ? "answer" : q.Id;
            map[key] = q.BuildAnswers();
        }

        return map;
    }

    private static Dictionary<string, IReadOnlyList<string>> NormalizeQuestionAnswerMap(
        AcpQuestionRequest request,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? answers)
    {
        var map = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        if (answers is not null)
        {
            foreach (var (key, values) in answers)
            {
                if (!string.IsNullOrWhiteSpace(key))
                {
                    map[key] = values ?? [];
                }
            }
        }

        foreach (var q in request.Questions)
        {
            var key = string.IsNullOrWhiteSpace(q.Id) ? "answer" : q.Id;
            if (!map.ContainsKey(key))
            {
                map[key] = [];
            }
        }

        return map;
    }

    private static string BuildAnswerSummary(
        AwApprovalCardState card,
        IReadOnlyDictionary<string, IReadOnlyList<string>> answers)
    {
        if (card.Questions.Count > 0)
        {
            var summaries = new List<string>(card.Questions.Count);
            foreach (var q in card.Questions)
            {
                var s = q.BuildDisplaySummary();
                if (!string.IsNullOrWhiteSpace(s))
                {
                    summaries.Add(s);
                }
            }

            if (summaries.Count > 0)
            {
                return string.Join(" · ", summaries);
            }
        }

        var flat = new List<string>();
        foreach (var (_, values) in answers)
        {
            foreach (var val in values)
            {
                if (!string.IsNullOrWhiteSpace(val))
                {
                    flat.Add(val);
                }
            }
        }

        return string.Join(" · ", flat);
    }

    internal const int MaxErrorBannerSummaryLength = 220;
    internal const int MaxErrorStatusLength = 64;

    /// <summary>
    /// Extracts a concise headline (1–2 meaningful error lines, capped at <see cref="MaxErrorBannerSummaryLength"/> chars)
    /// from raw ACP/CLI error output while stripping noisy timestamped diagnostic/telemetry lines.
    /// </summary>
    internal static string FormatErrorBannerSummary(string? rawError)
    {
        if (string.IsNullOrWhiteSpace(rawError))
        {
            return string.Empty;
        }

        var normalized = rawError.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var rawLines = normalized.Split('\n');

        var allLines = new List<string>(rawLines.Length);
        var meaningful = new List<string>(2);

        foreach (var rawLine in rawLines)
        {
            var cleaned = CollapseWhitespace(StripAnsi(rawLine));
            if (cleaned.Length == 0)
            {
                continue;
            }

            allLines.Add(cleaned);

            if (meaningful.Count < 2 && !IsNoisyDiagnosticLine(cleaned, rawLine))
            {
                if (meaningful.Count == 0 || !string.Equals(meaningful[^1], cleaned, StringComparison.Ordinal))
                {
                    meaningful.Add(cleaned);
                }
            }
        }

        if (allLines.Count == 0)
        {
            return string.Empty;
        }

        var headline = meaningful.Count > 0
            ? string.Join(" ", meaningful)
            : allLines[0];

        return TruncateWithEllipsis(headline, MaxErrorBannerSummaryLength);
    }

    /// <summary>
    /// Formats a concise header status string for error states so raw multi-line stderr never bloats the header bar.
    /// </summary>
    internal static string FormatErrorStatusText(string? rawError)
    {
        var prefix = AppLangResources.Get(AppLangResourceKind.AgentGuiStatusError);
        var summary = FormatErrorBannerSummary(rawError);
        if (string.IsNullOrWhiteSpace(summary))
        {
            return prefix;
        }

        return TruncateWithEllipsis($"{prefix}: {summary}", MaxErrorStatusLength);
    }

    private static bool IsNoisyDiagnosticLine(string cleaned, string rawLine)
    {
        var span = cleaned.AsSpan();

        if (span.StartsWith("[stderr]", StringComparison.OrdinalIgnoreCase))
        {
            span = span[8..].TrimStart();
        }
        else if (span.StartsWith("stderr:", StringComparison.OrdinalIgnoreCase))
        {
            span = span[7..].TrimStart();
        }

        if (span.Length == 0)
        {
            return true;
        }

        if (span.Length >= 3 && IsDividerLine(span))
        {
            return true;
        }

        if ((rawLine.Length > 0 && char.IsWhiteSpace(rawLine[0]) && span.StartsWith("at ", StringComparison.Ordinal))
            || span.StartsWith("--- End of ", StringComparison.Ordinal))
        {
            return true;
        }

        if (TrySkipIsoTimestamp(span, out var afterTimestamp))
        {
            var levelToken = ReadLeadingLevelToken(afterTimestamp, out _);
            if (IsErrorLevelToken(levelToken))
            {
                return false;
            }

            if (IsNoisyLevelToken(levelToken))
            {
                return true;
            }

            var headerWindow = afterTimestamp.Length > 64 ? afterTimestamp[..64] : afterTimestamp;
            if (ContainsWordToken(headerWindow, "ERROR")
                || ContainsWordToken(headerWindow, "FATAL")
                || ContainsWordToken(headerWindow, "PANIC")
                || ContainsWordToken(headerWindow, "CRIT")
                || ContainsWordToken(headerWindow, "CRITICAL"))
            {
                return false;
            }

            if (ContainsWordToken(headerWindow, "INFO")
                || ContainsWordToken(headerWindow, "WARN")
                || ContainsWordToken(headerWindow, "WARNING")
                || ContainsWordToken(headerWindow, "DEBUG")
                || ContainsWordToken(headerWindow, "TRACE"))
            {
                return true;
            }
        }

        var leadingToken = ReadLeadingLevelToken(span, out var wasBracketed);
        if (leadingToken.Length > 0 && (wasBracketed || IsAllAsciiUpper(leadingToken)) && IsNoisyLevelToken(leadingToken))
        {
            return true;
        }

        return false;
    }

    private static bool TrySkipIsoTimestamp(ReadOnlySpan<char> span, out ReadOnlySpan<char> remainder)
    {
        var i = 0;
        if (i < span.Length && span[i] == '[')
        {
            i++;
        }

        if (span.Length - i < 10)
        {
            remainder = default;
            return false;
        }

        var d = span[i..];
        var isDate = char.IsAsciiDigit(d[0])
            && char.IsAsciiDigit(d[1])
            && char.IsAsciiDigit(d[2])
            && char.IsAsciiDigit(d[3])
            && (d[4] is '-' or '/')
            && char.IsAsciiDigit(d[5])
            && char.IsAsciiDigit(d[6])
            && d[7] == d[4]
            && char.IsAsciiDigit(d[8])
            && char.IsAsciiDigit(d[9]);

        if (!isDate)
        {
            remainder = default;
            return false;
        }

        i += 10;
        if (i < span.Length && span[i] is not ('T' or 't' or ' ' or ']'))
        {
            remainder = default;
            return false;
        }

        if (i < span.Length && span[i] is 'T' or 't' or ' ')
        {
            var timeStart = i + 1;
            if (timeStart + 4 < span.Length
                && char.IsAsciiDigit(span[timeStart])
                && char.IsAsciiDigit(span[timeStart + 1])
                && span[timeStart + 2] == ':')
            {
                i = timeStart;
                while (i < span.Length && !char.IsWhiteSpace(span[i]) && span[i] != ']')
                {
                    i++;
                }
            }
        }

        if (i < span.Length && span[i] == ']')
        {
            i++;
        }

        remainder = span[i..].TrimStart();
        return true;
    }

    private static ReadOnlySpan<char> ReadLeadingLevelToken(ReadOnlySpan<char> span, out bool wasBracketed)
    {
        wasBracketed = false;
        var i = 0;
        while (i < span.Length && span[i] is ' ' or '\t' or '|' or '-')
        {
            i++;
        }

        if (i < span.Length && span[i] is '[' or '(')
        {
            wasBracketed = true;
            i++;
            while (i < span.Length && char.IsWhiteSpace(span[i]))
            {
                i++;
            }
        }

        var start = i;
        while (i < span.Length && char.IsAsciiLetter(span[i]))
        {
            i++;
        }

        if (i == start)
        {
            return default;
        }

        if (i < span.Length && span[i] is not (' ' or '\t' or ':' or ']' or ')' or '|' or '-'))
        {
            return default;
        }

        return span[start..i];
    }

    private static bool IsNoisyLevelToken(ReadOnlySpan<char> token) =>
        token.Equals("INFO", StringComparison.OrdinalIgnoreCase)
        || token.Equals("WARN", StringComparison.OrdinalIgnoreCase)
        || token.Equals("WARNING", StringComparison.OrdinalIgnoreCase)
        || token.Equals("DEBUG", StringComparison.OrdinalIgnoreCase)
        || token.Equals("TRACE", StringComparison.OrdinalIgnoreCase)
        || token.Equals("INF", StringComparison.OrdinalIgnoreCase)
        || token.Equals("WRN", StringComparison.OrdinalIgnoreCase)
        || token.Equals("DBG", StringComparison.OrdinalIgnoreCase)
        || token.Equals("TRC", StringComparison.OrdinalIgnoreCase);

    private static bool IsErrorLevelToken(ReadOnlySpan<char> token) =>
        token.Equals("ERROR", StringComparison.OrdinalIgnoreCase)
        || token.Equals("ERR", StringComparison.OrdinalIgnoreCase)
        || token.Equals("FATAL", StringComparison.OrdinalIgnoreCase)
        || token.Equals("PANIC", StringComparison.OrdinalIgnoreCase)
        || token.Equals("CRIT", StringComparison.OrdinalIgnoreCase)
        || token.Equals("CRITICAL", StringComparison.OrdinalIgnoreCase);

    private static bool IsAllAsciiUpper(ReadOnlySpan<char> token)
    {
        for (var i = 0; i < token.Length; i++)
        {
            if (!char.IsAsciiLetterUpper(token[i]))
            {
                return false;
            }
        }

        return token.Length > 0;
    }

    private static bool ContainsWordToken(ReadOnlySpan<char> text, string word)
    {
        var idx = 0;
        while (idx <= text.Length - word.Length)
        {
            var found = text[idx..].IndexOf(word.AsSpan(), StringComparison.OrdinalIgnoreCase);
            if (found < 0)
            {
                return false;
            }

            var start = idx + found;
            var end = start + word.Length;
            var leftOk = start == 0 || !IsWordChar(text[start - 1]);
            var rightOk = end == text.Length || !IsWordChar(text[end]);
            if (leftOk && rightOk)
            {
                return true;
            }

            idx = start + 1;
        }

        return false;
    }

    private static bool IsWordChar(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';

    private static bool IsDividerLine(ReadOnlySpan<char> span)
    {
        for (var i = 0; i < span.Length; i++)
        {
            if (span[i] is not ('-' or '=' or '*' or '_' or '─'))
            {
                return false;
            }
        }

        return true;
    }

    private static string StripAnsi(string input)
    {
        if (!input.Contains('\u001b'))
        {
            return input;
        }

        var sb = new StringBuilder(input.Length);
        var i = 0;
        while (i < input.Length)
        {
            if (input[i] == '\u001b' && i + 1 < input.Length && input[i + 1] == '[')
            {
                i += 2;
                while (i < input.Length && input[i] is not (>= '@' and <= '~'))
                {
                    i++;
                }

                if (i < input.Length)
                {
                    i++;
                }

                continue;
            }

            sb.Append(input[i]);
            i++;
        }

        return sb.ToString();
    }

    private static string CollapseWhitespace(string input)
    {
        var trimmed = input.Trim();
        if (trimmed.Length == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder(trimmed.Length);
        var previousWasSpace = false;
        foreach (var ch in trimmed)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!previousWasSpace)
                {
                    sb.Append(' ');
                    previousWasSpace = true;
                }
            }
            else
            {
                sb.Append(ch);
                previousWasSpace = false;
            }
        }

        return sb.ToString();
    }

    private static string TruncateWithEllipsis(string text, int maxLength)
    {
        if (text.Length <= maxLength)
        {
            return text;
        }

        if (maxLength <= 1)
        {
            return "…";
        }

        var cut = maxLength - 1;
        var lastSpace = text.LastIndexOf(' ', cut);
        if (lastSpace > cut - 24 && lastSpace > 0)
        {
            cut = lastSpace;
        }

        var prefix = text[..cut].TrimEnd(' ', ',', ';', ':');
        if (prefix.Length == 0)
        {
            prefix = text[..(maxLength - 1)].TrimEnd();
        }

        return prefix + "…";
    }
}
