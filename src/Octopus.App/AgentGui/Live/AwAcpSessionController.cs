using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Acp.Transport;
using Octopus.Agents;
using Octopus.Agents.Mcp;
using Octopus.Agents.Sessions;
using Octopus.App.Activity;
using Octopus.App.Bots;
using Octopus.App.Collab;
using Octopus.App.Common.Icons;
using Octopus.App.Localization;
using Octopus.App.Platform;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Core.Settings;
using Octopus.Plugins.Customizations;
using Octopus.Plugins.Skills;
using Octopus.Storage;
using StreamMark.AwAUI.Extensions;

namespace Octopus.App.AgentGui.Live;

/// <summary>
/// Live ACP &amp; CLI conversation session controller for <c>Octopus.App</c>.
/// Bridges <see cref="IAwAgentTransport"/>, <see cref="IAgentCatalog"/>, <see cref="AgentCustomizationService"/>,
/// <see cref="CustomAgentPromptTracker"/>, and <see cref="AwCollabBridge"/> into <see cref="AwAgentGuiTabState"/>
/// via <see cref="AwAgentTurnBridge"/>.
/// </summary>
public sealed class AwAcpSessionController : ICollabSessionBridge, IAsyncDisposable
{
    private readonly IAwAgentTransportFactory _transportFactory;
    private readonly IAgentCatalog? _catalog;
    private readonly AgentCustomizationService? _customizations;
    private readonly ISettingsStore? _settings;
    private readonly AwCollabBridge? _collabBridge;
    private readonly AwUiDispatcher? _dispatcher;
    private readonly IItemActivityService? _activityService;
    private readonly CustomAgentPromptTracker _customAgentPrompt = new();
    private readonly object _turnGate = new();
    private readonly object _connectGate = new();
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly Dictionary<string, DiscoveredCustomization> _discoveredCustomAgents = new(StringComparer.OrdinalIgnoreCase);

    private IAwAgentTransport? _transport;
    private Action<AcpRuntimeEvent>? _transportEventHandler;
    private Task<AcpSessionStartResult>? _connectTask;
    private AcpSessionStartResult? _lastStartResult;
    private CancellationTokenSource? _activeTurnCts;
    private long _activeTurnEpoch;
    private bool _manualCancelRequested;
    private bool _suppressPauseQueueOnCancel;
    private bool _syncingComposerFromController;
    private IReadOnlyList<string>? _customAgentLocationsOverride;
    private string? _pendingEditedContextPreamble;
    private int _queueDraining;
    private int _historyLoadDepth;
    private bool _disposed;

    public AwAcpSessionController(
        AwAgentGuiTabState state,
        IAwAgentTransport transport,
        IAgentCatalog? catalog = null,
        AgentCustomizationService? customizations = null,
        ISettingsStore? settings = null,
        AwCollabBridge? collabBridge = null,
        AwUiDispatcher? dispatcher = null,
        MarkdownServices? markdownServices = null,
        TimeProvider? timeProvider = null,
        string? itemId = null,
        IItemActivityService? activityService = null,
        BotScheduleMcpServer? botScheduleMcp = null,
        Func<IReadOnlyList<AcpMcpServerConfig>>? extraMcpServersProvider = null)
        : this(
            state,
            new SingleTransportFactory(transport ?? throw new ArgumentNullException(nameof(transport))),
            catalog,
            customizations,
            settings,
            collabBridge,
            dispatcher,
            markdownServices,
            timeProvider,
            itemId,
            activityService,
            botScheduleMcp,
            extraMcpServersProvider)
    {
    }

    public AwAcpSessionController(
        AwAgentGuiTabState state,
        IAwAgentTransportFactory transportFactory,
        IAgentCatalog? catalog = null,
        AgentCustomizationService? customizations = null,
        ISettingsStore? settings = null,
        AwCollabBridge? collabBridge = null,
        AwUiDispatcher? dispatcher = null,
        MarkdownServices? markdownServices = null,
        TimeProvider? timeProvider = null,
        string? itemId = null,
        IItemActivityService? activityService = null,
        BotScheduleMcpServer? botScheduleMcp = null,
        Func<IReadOnlyList<AcpMcpServerConfig>>? extraMcpServersProvider = null)
    {
        State = state ?? throw new ArgumentNullException(nameof(state));
        _transportFactory = transportFactory ?? throw new ArgumentNullException(nameof(transportFactory));
        _catalog = catalog;
        _customizations = customizations;
        _settings = settings;
        _collabBridge = collabBridge;
        _dispatcher = dispatcher;
        _activityService = activityService;
        BotScheduleMcp = botScheduleMcp;
        ExtraMcpServersProvider = extraMcpServersProvider;
        ItemId = string.IsNullOrWhiteSpace(itemId) ? "aw-agent-" + Guid.NewGuid().ToString("N")[..8] : itemId;
        Bridge = new AwAgentTurnBridge(State, dispatcher, markdownServices, timeProvider);
        Bridge.SetAgentDefinition(_catalog?.Find(State.AgentId));
        Bridge.TitleUpdated += HandleBridgeTitleUpdated;
        Bridge.OnPlanRevisionFeedback = HandlePlanRevisionFeedback;
        if (_activityService is not null)
        {
            Bridge.OnActivityChanged = activity => _activityService.ReportStatus(ItemId, activity);
            Bridge.OnTurnCancelledActivity = () => _activityService.ReportCancelled(ItemId);
        }

        if (_settings is not null)
        {
            SyncSettingsToComposer();
            _settings.Changed += HandleSettingsChanged;
        }

        State.Composer.PropertyChanged += HandleComposerPropertyChanged;
    }

    public AwAgentGuiTabState State { get; }

    public AwAgentTurnBridge Bridge { get; }

    public string ItemId { get; }

    public string AgentId => State.AgentId;

    public string DisplayTitle => string.IsNullOrWhiteSpace(State.AgentName) ? State.AgentId : State.AgentName;

    public string WorkingDirectory => State.WorkingDirectory;

    public bool IsBusy => State.IsBusy || Bridge.IsTurnActive;

    public bool IsConnected => _transport?.IsConnected ?? false;

    public string? CurrentStatusDetail => State.StatusText;

    public string? SessionId => _transport?.SessionId;

    public string? ActiveModelId => State.Composer.SelectedModelId;

    public long? CurrentSessionGeneration => Bridge.SessionGeneration;

    public bool TracksActiveTurn => true;

    public bool HasActiveTurn => Bridge.IsTurnActive;

    /// <summary>Custom agents discovered from the configured agent file locations.</summary>
    public IReadOnlyList<DiscoveredCustomization> DiscoveredCustomAgents =>
        _discoveredCustomAgents.Values.ToList();

    /// <summary>Persisted ACP session id to resume on initial connect or reconnect.</summary>
    public string? ConfiguredResumeSessionId { get; set; }

    /// <summary>Optional account-isolation environment variables forwarded to <see cref="AcpLaunchResolver"/>.</summary>
    public IReadOnlyDictionary<string, string>? AccountEnvironment { get; set; }

    /// <summary>Optional host environment variables to unset for account isolation.</summary>
    public IReadOnlyList<string>? UnsetEnvironment { get; set; }

    /// <summary>Optional application data directory used when searching alternate managed account folders for local transcripts.</summary>
    public string? AppDataDirectory { get; set; }

    /// <summary>Optional user home directory override for local transcript discovery (isolated in tests).</summary>
    public string? UserHomeDirectory { get; set; }

    /// <summary>True when the session spans multiple agents (e.g. restored from a multi-agent <c>timeline.json</c> or switched in place).</summary>
    public bool HasMultiAgentHistory { get; set; }

    /// <summary>True when turns should be persisted back to <c>&lt;DataDirectory&gt;/sessions/&lt;itemId&gt;/timeline.json</c>.</summary>
    public bool PersistMultiAgentTimeline { get; set; }

    /// <summary>Optional per-session MCP server allowlist (normalized names) overriding global defaults.</summary>
    public IReadOnlyList<string>? SessionMcpServerNames { get; set; }

    /// <summary>Optional custom MCP server resolver invoked when starting an ACP session.</summary>
    public Func<string, string, IReadOnlyList<AcpMcpServerConfig>>? McpServerResolver { get; set; }

    /// <summary>Optional provider of extra session-scoped MCP servers (e.g. bot schedule/team/collab servers).</summary>
    public Func<IReadOnlyList<AcpMcpServerConfig>>? ExtraMcpServersProvider { get; set; }

    /// <summary>Optional <see cref="BotScheduleMcpServer"/> injected automatically for open Bot chats.</summary>
    public BotScheduleMcpServer? BotScheduleMcp { get; set; }

    /// <summary>
    /// Staged handoff context (<c>&lt;session_handoff&gt;</c>) injected automatically on the next prompt
    /// after switching agents or forking.
    /// </summary>
    public string? PendingHandoffContext { get; set; }

    /// <summary>Raised whenever an ACP session successfully connects or reconnects.</summary>
    public event EventHandler<AcpSessionStartResult>? SessionStarted;

    /// <summary>Raised when the live ACP session reports an updated conversation title.</summary>
    public event EventHandler<string>? SessionTitleUpdated;

    /// <summary>
    /// Ensures the underlying ACP transport is connected, coalescing concurrent startup and send callers onto a
    /// single in-flight connect task so a tab never tears down and double-starts while initial connect is running.
    /// </summary>
    public async Task<AcpSessionStartResult> EnsureStartedAsync(
        string? resumeSessionId = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        Task<AcpSessionStartResult> task;
        lock (_connectGate)
        {
            if (_transport is { IsConnected: true } && _lastStartResult is { } cached)
            {
                return cached;
            }

            if (_connectTask is { IsCompleted: false } inFlight)
            {
                task = inFlight;
            }
            else
            {
                var effectiveResume = !string.IsNullOrWhiteSpace(resumeSessionId)
                    ? resumeSessionId
                    : ConfiguredResumeSessionId;
                task = StartAndTrackAsync(effectiveResume, _lifetimeCts.Token);
                _connectTask = task;
            }
        }

        return await task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Starts (or reconnects) the underlying <see cref="IAwAgentTransport"/> session, wires interactive approval
    /// callbacks, populates composer options, discovers custom agents, and registers with <see cref="AwCollabBridge"/>.
    /// </summary>
    public async Task<AcpSessionStartResult> StartAsync(
        string? resumeSessionId = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        Task<AcpSessionStartResult> task;
        lock (_connectGate)
        {
            task = StartAndTrackAsync(resumeSessionId, cancellationToken);
            _connectTask = task;
        }

        return await task.ConfigureAwait(false);
    }

    /// <summary>Reconnects the current ACP session (preserving the session id) to refresh live models and config options.</summary>
    public Task<AcpSessionStartResult> RefreshModelsAsync(CancellationToken cancellationToken = default) =>
        StartAsync(resumeSessionId: SessionId ?? ConfiguredResumeSessionId, cancellationToken: cancellationToken);

    /// <summary>
    /// Lists past sessions for this agent and working directory, combining live ACP <c>session/list</c> entries
    /// (when connected) with locally discovered transcripts from <see cref="IAgentSessionService"/> / local sources.
    /// </summary>
    public async Task<IReadOnlyList<AcpSessionInfo>> ListHistorySessionsAsync(
        IAgentSessionService? sessionService = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var byId = new Dictionary<string, AcpSessionInfo>(StringComparer.Ordinal);

        if (_transport is { IsConnected: true } transport)
        {
            try
            {
                var listed = await transport.ListSessionsAsync(State.WorkingDirectory, cancellationToken: cancellationToken).ConfigureAwait(false);
                foreach (var info in listed.Sessions)
                {
                    if (!string.IsNullOrWhiteSpace(info.SessionId))
                    {
                        byId[info.SessionId] = info;
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
            }
        }

        var localSessions = await ListLocalSessionsAsync(sessionService, cancellationToken).ConfigureAwait(false);
        foreach (var local in localSessions)
        {
            if (string.IsNullOrWhiteSpace(local.SessionId) || byId.ContainsKey(local.SessionId))
            {
                continue;
            }

            byId[local.SessionId] = new AcpSessionInfo
            {
                SessionId = local.SessionId,
                Cwd = local.WorkingDirectory ?? State.WorkingDirectory,
                Title = local.Title,
                Summary = local.Summary,
                SummaryRole = local.SummaryRole,
                Model = local.Model,
                MessageCount = local.MessageCount,
                GitBranch = local.GitBranch,
                CreatedAt = local.StartedAt,
                UpdatedAt = local.UpdatedAt,
            };
        }

        return byId.Values
            .OrderByDescending(static s => s.UpdatedAt ?? s.CreatedAt ?? DateTimeOffset.MinValue)
            .ToList();
    }

    /// <summary>
    /// Loads a past session by <paramref name="sessionId"/>, resetting the current timeline and resuming via ACP
    /// <c>session/load</c> with automatic fallback to local transcript hydration.
    /// </summary>
    public async Task<bool> LoadHistorySessionAsync(
        string sessionId,
        IAgentSessionService? sessionService = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        if (IsBusy)
        {
            await CancelTurnAsync(cancellationToken).ConfigureAwait(false);
        }

        BeginHistoryLoading();
        try
        {
            Bridge.ResetTimeline();
            ConfiguredResumeSessionId = sessionId;

            try
            {
                await StartAsync(resumeSessionId: sessionId, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // Even when the live CLI cannot connect, try hydrating the local transcript from disk so history is visible.
            }

            if (State.Messages.Count == 0)
            {
                await TryHydrateLocalTranscriptFallbackAsync(
                    sessionId,
                    _transport?.LaunchEnvironment,
                    replaceExisting: false,
                    sessionService: sessionService,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            return State.Messages.Count > 0 || IsConnected;
        }
        finally
        {
            EndHistoryLoading();
        }
    }

    /// <summary>
    /// Hydrates a persisted <c>timeline.json</c> snapshot immediately into <see cref="State"/> without waiting
    /// for ACP transport startup. Multi-agent timelines lock replay replacement so single-agent <c>session/load</c>
    /// replays never wipe prior agents' turns.
    /// </summary>
    public int HydrateSavedTimeline(AwSavedTimelineDocument document, bool replaceExisting = false)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (_disposed)
        {
            return 0;
        }

        var added = Bridge.HydrateSavedTimeline(document, replaceExisting);
        if (added > 0)
        {
            PersistMultiAgentTimeline = true;
            if (AwMultiAgentTimelineLoader.IsMultiAgentDocument(document))
            {
                HasMultiAgentHistory = true;
            }
        }

        return added;
    }

    /// <summary>Persists the current conversation timeline to <c>&lt;DataDirectory&gt;/sessions/&lt;itemId&gt;/timeline.json</c>.</summary>
    public async Task PersistSavedTimelineAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed
            || string.IsNullOrWhiteSpace(AppDataDirectory)
            || (!HasMultiAgentHistory && !PersistMultiAgentTimeline))
        {
            return;
        }

        AwSavedTimelineDocument? doc = null;
        RunOnUi(() =>
        {
            if (State.Messages.Count > 0)
            {
                doc = AwMultiAgentTimelineLoader.Capture(ItemId, State.Messages);
            }
        });

        if (doc is { Entries.Count: > 0 })
        {
            await AwMultiAgentTimelineLoader.SaveAsync(AppDataDirectory, doc, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Fallback that reads locally persisted transcript turns from disk when an ACP adapter loaded or resumed an
    /// existing session without replaying prior turns (or when opening a restored tab offline).
    /// </summary>
    public async Task<int> TryHydrateLocalTranscriptFallbackAsync(
        string sessionId,
        IReadOnlyDictionary<string, string>? environment = null,
        bool replaceExisting = false,
        IAgentSessionService? sessionService = null,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(sessionId))
        {
            return 0;
        }

        if (!replaceExisting && State.Messages.Count > 0)
        {
            return 0;
        }

        BeginHistoryLoading();
        try
        {
            IReadOnlyList<SessionTurn>? turns = null;
            try
            {
                turns = await ReadLocalTranscriptTurnsAsync(sessionId, environment, sessionService, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
            {
                return 0;
            }

            if (turns is null || turns.Count == 0 || _disposed)
            {
                return 0;
            }

            return Bridge.HydrateSessionTurns(turns, replaceExisting);
        }
        finally
        {
            EndHistoryLoading();
        }
    }

    private async Task<AcpSessionStartResult> StartAndTrackAsync(
        string? resumeSessionId,
        CancellationToken cancellationToken,
        bool preserveExistingTimeline = false)
    {
        var currentTask = StartCoreAsync(resumeSessionId, cancellationToken, preserveExistingTimeline);
        try
        {
            return await currentTask.ConfigureAwait(false);
        }
        finally
        {
            lock (_connectGate)
            {
                if (_connectTask is { IsCompleted: true })
                {
                    _connectTask = null;
                }
            }
        }
    }

    private async Task<AcpSessionStartResult> StartCoreAsync(
        string? resumeSessionId,
        CancellationToken cancellationToken,
        bool preserveExistingTimeline = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        await DisposeTransportAsync().ConfigureAwait(false);
        lock (_connectGate)
        {
            _lastStartResult = null;
        }

        var definition = _catalog?.Find(State.AgentId);
        Bridge.SetAgentDefinition(definition);
        UpdateAgentMetadataOnUi(State.AgentId);
        RunOnUi(() =>
        {
            State.ErrorBanner = null;
            State.IsAuthRequired = false;
            State.StatusText = AppLangResources.Get(AppLangResourceKind.AgentGuiStatusConnecting);
        });

        var transport = _transportFactory.Create(State.AgentId);
        var generation = Bridge.BeginSession(transport.ProtocolVersion);
        var hasReplaceablePreHydration = !preserveExistingTimeline
            && State.Messages.Count > 0
            && (Bridge.HydrationSource == AwTimelineHydrationSource.LocalTranscript
                || (Bridge.HydrationSource == AwTimelineHydrationSource.SavedMultiAgentTimeline && !HasMultiAgentHistory));
        var acceptReplay = !preserveExistingTimeline && (State.Messages.Count == 0 || hasReplaceablePreHydration);
        Bridge.BeginHistoryReplay(generation, acceptReplay, replaceExistingOnNonEmptyReplay: hasReplaceablePreHydration);

        void OnTransportEvent(AcpRuntimeEvent evt) => Bridge.EnqueueEvent(evt, generation);
        transport.EventReceived += OnTransportEvent;
        _transport = transport;
        _transportEventHandler = OnTransportEvent;

        var agentSettings = _settings?.Current.Agents;
        var enablePromptSuggestions = agentSettings?.IsPromptSuggestionsEnabled(State.AgentId) ?? true;
        RunOnUi(() =>
        {
            State.Composer.EnablePromptSuggestions = enablePromptSuggestions;
            if (!enablePromptSuggestions)
            {
                State.Composer.PromptSuggestion = null;
            }
        });

        var resolvedMcpServers = ResolveSessionMcpServers();
        var callbacks = new AcpSessionCallbacks
        {
            PreferredProtocolVersion = AcpProtocolConstants.DefaultPreferredProtocolVersion,
            EnableFormElicitation = agentSettings?.AcpEnableFormElicitation ?? true,
            EnableUrlElicitation = agentSettings?.AcpEnableUrlElicitation ?? true,
            EnablePromptSuggestions = enablePromptSuggestions,
            EnableClientFileSystem = agentSettings?.AcpEnableClientFileSystem ?? false,
            EnableClientTerminal = agentSettings?.AcpEnableClientTerminal ?? false,
            McpServers = resolvedMcpServers,
            AllowedFileSystemRoots = string.IsNullOrWhiteSpace(State.WorkingDirectory) ? null : [State.WorkingDirectory],
            GetActivePermissionMode = () => NormalizePermissionMode(State.Composer.SelectedPermissionId),
            AutoApproveToolCall = Bridge.AutoApproveToolCall,
            OnPermissionRequest = Bridge.HandlePermissionRequestAsync,
            OnQuestionRequest = Bridge.HandleQuestionRequestAsync,
            OnFormElicitationRequest = Bridge.HandleFormElicitationRequestAsync,
            OnUrlElicitationRequest = Bridge.HandleUrlElicitationRequestAsync,
        };

        var initialEffortId = ResolveSelectedEffortWireValue();
        var request = new AwAgentTransportStartRequest(
            AgentId: State.AgentId,
            WorkingDirectory: State.WorkingDirectory,
            ResumeSessionId: resumeSessionId,
            PermissionMode: NormalizePermissionMode(State.Composer.SelectedPermissionId),
            InitialModelId: string.IsNullOrWhiteSpace(State.Composer.SelectedModelId) ? null : State.Composer.SelectedModelId,
            InitialEffortId: initialEffortId,
            AccountEnvironment: AccountEnvironment,
            UnsetEnvironment: UnsetEnvironment,
            McpServers: resolvedMcpServers);

        AcpSessionStartResult started;
        try
        {
            started = await transport.StartAsync(request, callbacks, cancellationToken).ConfigureAwait(false);
        }
        catch (AcpAuthRequiredException ex)
        {
            Bridge.FinishHistoryReplay(generation, discard: true);
            await DisposeTransportAsync().ConfigureAwait(false);
            RunOnUi(() =>
            {
                State.IsAuthRequired = true;
                State.AppendDiagnosticLine(ex.Message);
                State.ErrorBanner = FormatErrorBannerSummary(ex.Message);
                State.StatusText = AppLangResources.Get(AppLangResourceKind.AgentGuiAuthRequiredTitle);
                _activityService?.ReportStatus(ItemId, ItemActivity.Waiting);
            });
            throw;
        }
        catch (Exception ex)
        {
            Bridge.FinishHistoryReplay(generation, discard: true);
            await DisposeTransportAsync().ConfigureAwait(false);
            RunOnUi(() =>
            {
                State.AppendDiagnosticLine(ex.Message);
                var summary = FormatErrorBannerSummary(ex.Message);
                State.ErrorBanner = summary;
                State.StatusText = AwAgentTurnBridge.FormatErrorStatusText(summary);
                _activityService?.ReportStatus(ItemId, ItemActivity.Error);
            });
            throw;
        }

        var fellBackToNew = !string.IsNullOrWhiteSpace(resumeSessionId)
            && string.Equals(started.Kind, "new", StringComparison.OrdinalIgnoreCase);
        Bridge.FinishHistoryReplay(generation, discard: fellBackToNew);
        Bridge.ApplySessionStart(started, transport.SourceLabel, transport.ProtocolVersion, transport.Initialized);

        if (!string.IsNullOrWhiteSpace(started.SessionId))
        {
            ConfiguredResumeSessionId = started.SessionId;
        }

        lock (_connectGate)
        {
            _lastStartResult = started;
        }

        if (!string.IsNullOrWhiteSpace(resumeSessionId) && State.Messages.Count == 0)
        {
            // If session/load fell back to session/new, started.SessionId is a brand-new empty id while the
            // saved transcript on disk still lives under resumeSessionId. Always try to hydrate so restored
            // sessions never remain empty when local history exists.
            var primaryId = !fellBackToNew && !string.IsNullOrWhiteSpace(started.SessionId)
                ? started.SessionId
                : resumeSessionId;
            var hydrated = await TryHydrateLocalTranscriptFallbackAsync(
                primaryId,
                transport.LaunchEnvironment,
                replaceExisting: false,
                sessionService: null,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (hydrated == 0 && !string.Equals(primaryId, resumeSessionId, StringComparison.Ordinal))
            {
                await TryHydrateLocalTranscriptFallbackAsync(
                    resumeSessionId,
                    transport.LaunchEnvironment,
                    replaceExisting: false,
                    sessionService: null,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }
        }

        RefreshCustomAgents(_customAgentLocationsOverride);
        _collabBridge?.RegisterSession(this);
        SessionStarted?.Invoke(this, started);
        return started;
    }

    /// <summary>Sends a prompt produced by <see cref="AwAgentComposerView"/>.</summary>
    public Task<AcpPromptResult> SendPromptAsync(
        AwComposerSendPayload payload,
        IReadOnlyList<CollabMentionReference>? mentions = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (!string.IsNullOrWhiteSpace(payload.CustomAgentId))
        {
            SelectCustomAgent(payload.CustomAgentId);
        }

        var promptText = payload.Text ?? string.Empty;
        if (payload.Quotes is { Count: > 0 } quotes && !AwComposerState.HasFormattedQuotePrefix(promptText))
        {
            promptText = AwComposerState.FormatQuotedPrompt(quotes, promptText);
        }

        if (State.Composer.HasQuotes)
        {
            RunOnUi(() => State.Composer.ClearQuotes());
        }

        var effectiveMentions = mentions is { Count: > 0 } ? mentions : payload.Mentions;
        return SendPromptAsync(promptText, payload.Attachments, effectiveMentions, cancellationToken);
    }

    /// <summary>
    /// Edits a previously sent user message and rewinds the conversation (#215): cancels any active turn,
    /// clears queued prompts on the abandoned branch, truncates <see cref="AwAgentGuiTabState.Messages"/> at
    /// <paramref name="messageId"/>, rewinds the backend ACP session via native <c>session/fork</c> at the
    /// tracked pre-turn cursor (or starts a fresh session carrying an <c>&lt;octopus-edited-context&gt;</c>
    /// preamble of the kept prior turns), and sends the edited prompt.
    /// </summary>
    public async Task SendEditedTurnAsync(
        string messageId,
        AwComposerSendPayload payload,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
        ArgumentNullException.ThrowIfNull(payload);

        if (IsBusy)
        {
            lock (_turnGate)
            {
                _suppressPauseQueueOnCancel = true;
            }

            try
            {
                await CancelTurnAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                lock (_turnGate)
                {
                    _suppressPauseQueueOnCancel = false;
                }
            }
        }

        if (_disposed)
        {
            return;
        }

        RunOnUi(() =>
        {
            State.QueuedPrompts.Clear();
            State.ClearEditingTurnState(restoreDraft: false);
        });

        var editIndex = Bridge.TruncateTimelineAtMessage(messageId, out var priorCursorId, out var priorContextPreamble);
        if (editIndex < 0)
        {
            await SendPromptAsync(payload, payload.Mentions, cancellationToken).ConfigureAwait(false);
            return;
        }

        var hasPriorTurns = !string.IsNullOrEmpty(priorContextPreamble);
        string? forkedSessionId = null;

        if (hasPriorTurns
            && !string.IsNullOrWhiteSpace(priorCursorId)
            && _transport is { IsConnected: true, Initialized.AgentCapabilities.SessionCapabilities.SupportsFork: true } currentTransport)
        {
            try
            {
                var forked = await currentTransport.ForkSessionAsync(
                    State.WorkingDirectory,
                    cursorId: priorCursorId,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(forked.SessionId))
                {
                    forkedSessionId = forked.SessionId;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or IOException or ObjectDisposedException)
            {
                // Fall back to starting a fresh session with an <octopus-edited-context> preamble.
            }
        }

        if (!string.IsNullOrWhiteSpace(forkedSessionId))
        {
            ConfiguredResumeSessionId = forkedSessionId;
            _pendingEditedContextPreamble = null;
            await StartWithTimelinePreservationAsync(forkedSessionId, cancellationToken).ConfigureAwait(false);
            Bridge.LatestSessionCursorId = priorCursorId;
        }
        else
        {
            ConfiguredResumeSessionId = null;
            _customAgentPrompt.Reset();
            _pendingEditedContextPreamble = hasPriorTurns ? priorContextPreamble : null;
            await StartWithTimelinePreservationAsync(resumeSessionId: null, cancellationToken).ConfigureAwait(false);
            Bridge.LatestSessionCursorId = null;
        }

        if (_disposed)
        {
            return;
        }

        await SendPromptAsync(payload, payload.Mentions, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Enqueues a prompt to be sent automatically when the active turn finishes (or immediately if idle).</summary>
    public AwQueuedPromptItem EnqueuePrompt(AwComposerSendPayload payload)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(payload);

        AwQueuedPromptItem? item = null;
        RunOnUi(() => item = State.EnqueuePrompt(payload));

        if (!IsBusy && !State.QueuedPrompts.IsQueuePaused)
        {
            ScheduleQueueDrainIfReady();
        }

        return item ?? new AwQueuedPromptItem(
            Id: "queued-" + Guid.NewGuid().ToString("N")[..8],
            PreviewText: AwAgentGuiTabState.BuildSingleLinePreview(payload.Text, 120),
            FullTooltip: payload.Text ?? string.Empty,
            AttachmentCount: payload.Attachments.Count,
            Payload: payload);
    }

    /// <summary>
    /// Interrupts/cancels any running turn and immediately sends the queued prompt identified by
    /// <paramref name="queuedId"/> (steer-while-running).
    /// </summary>
    public async Task SendQueuedNowAsync(string queuedId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(queuedId))
        {
            return;
        }

        AwQueuedPromptItem? queued = null;
        RunOnUi(() => queued = State.QueuedPrompts.TakeById(queuedId));
        if (queued is null)
        {
            return;
        }

        if (IsBusy)
        {
            lock (_turnGate)
            {
                _suppressPauseQueueOnCancel = true;
            }

            try
            {
                await CancelTurnAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                lock (_turnGate)
                {
                    _suppressPauseQueueOnCancel = false;
                }
            }
        }

        if (_disposed)
        {
            return;
        }

        if (!IsConnected)
        {
            await EnsureStartedAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        var payload = queued.Payload ?? BuildFallbackPayload(queued);
        if (string.IsNullOrWhiteSpace(payload.Text) && payload.Attachments.Count == 0)
        {
            return;
        }

        await SendPromptAsync(payload, payload.Mentions, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Resumes a paused prompt queue and drains the next queued item if no turn is active.</summary>
    public Task ResumeQueueAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        RunOnUi(() => State.QueuedPrompts.Resume());
        if (!IsBusy && State.QueuedPrompts.QueuedPrompts.Count > 0)
        {
            return DrainQueuedPromptsAsync(cancellationToken);
        }

        return Task.CompletedTask;
    }

    /// <summary>Pauses automatic sending of queued prompts without clearing them.</summary>
    public void PauseQueue() => RunOnUi(() => State.QueuedPrompts.Pause());

    /// <summary>Removes all queued prompts.</summary>
    public void ClearQueue() => RunOnUi(() => State.QueuedPrompts.Clear());

    /// <summary>Removes a single queued prompt by id.</summary>
    public bool RemoveQueuedPrompt(string queuedId)
    {
        var removed = false;
        RunOnUi(() => removed = State.QueuedPrompts.Remove(queuedId));
        return removed;
    }

    /// <summary>
    /// Builds a concise, sanitized <c>&lt;session_handoff&gt;</c> summary from the current timeline
    /// (modeled on <c>TimelineHandoffBuilder</c>, excluding private thinking scratchpads) suitable for
    /// switching agents in place or forking a session into a new tab.
    /// </summary>
    public string BuildHandoffContext(int? maxMessages = null) =>
        BuildHandoffContext(maxMessages, fromAgentName: DisplayTitle, toAgentName: DisplayTitle, isFork: true);

    private string BuildHandoffContext(
        int? maxMessages,
        string? fromAgentName,
        string? toAgentName,
        bool isFork)
    {
        const int maxPromptChars = 12_000;
        const int maxTurnChars = 1_500;
        const int maxToolLineChars = 180;
        const int maxToolOutputChars = 400;
        const int recentToolOutputs = 6;

        List<AwTimelineMessageItem> snapshot = [];
        List<string> impactedFiles = [];
        RunOnUi(() =>
        {
            snapshot = State.Messages.ToList();
            foreach (var file in State.ImpactedFiles)
            {
                if (!string.IsNullOrWhiteSpace(file.Path))
                {
                    impactedFiles.Add(file.Path);
                }
            }
        });

        if (snapshot.Count == 0)
        {
            return string.Empty;
        }

        if (maxMessages is { } limit && limit > 0 && snapshot.Count > limit)
        {
            snapshot = snapshot.GetRange(snapshot.Count - limit, limit);
        }

        var blocks = new List<string>(snapshot.Count * 2);
        var changedFiles = new SortedSet<string>(impactedFiles, StringComparer.Ordinal);
        string? firstUserGoal = null;
        var toolBlockIndices = new List<int>();

        foreach (var msg in snapshot)
        {
            if (msg.Kind == AwTimelineItemKind.User)
            {
                var visible = msg.VisibleUserText.Trim();
                if (visible.Length == 0 && msg.Attachments.Count > 0)
                {
                    visible = $"[Attachments: {string.Join(", ", msg.Attachments.Select(static a => a.Label))}]";
                }

                if (visible.Length == 0)
                {
                    continue;
                }

                firstUserGoal ??= visible;
                blocks.Add($"**User:**\n{TruncateHandoffText(visible, maxTurnChars)}");
            }
            else if (msg.Kind == AwTimelineItemKind.Assistant)
            {
                // Deliberately omit private ThinkingText scratchpads so model-specific reasoning does not pollute the next agent.
                foreach (var tool in msg.ToolCalls)
                {
                    if (!string.IsNullOrWhiteSpace(tool.DiffFilePath))
                    {
                        changedFiles.Add(tool.DiffFilePath.Trim());
                    }

                    var target = !string.IsNullOrWhiteSpace(tool.CommandPreview)
                        ? tool.CommandPreview
                        : (!string.IsNullOrWhiteSpace(tool.Target) ? tool.Target : tool.Title);
                    var exitSuffix = tool.ExitCode is { } code && code != 0 ? $" [exit {code}]" : string.Empty;
                    var targetPreview = TruncateHandoffText(
                        AwAgentGuiTabState.BuildSingleLinePreview(target, maxToolLineChars),
                        maxToolLineChars);
                    var line = $"- {tool.Title}: {targetPreview}{exitSuffix}";
                    if (!string.IsNullOrWhiteSpace(tool.TerminalOutput))
                    {
                        toolBlockIndices.Add(blocks.Count);
                        line += "\n```\n" + TruncateHandoffText(tool.TerminalOutput.Trim(), maxToolOutputChars) + "\n```";
                    }

                    blocks.Add(line);
                }

                var reply = msg.MarkdownText?.Trim() ?? string.Empty;
                if (reply.Length > 0)
                {
                    var speaker = string.IsNullOrWhiteSpace(msg.AuthorName) ? "Assistant" : $"Assistant ({msg.AuthorName})";
                    blocks.Add($"**{speaker}:**\n{TruncateHandoffText(reply, maxTurnChars)}");
                }
            }
        }

        if (blocks.Count == 0)
        {
            return string.Empty;
        }

        if (toolBlockIndices.Count > recentToolOutputs)
        {
            var stripCount = toolBlockIndices.Count - recentToolOutputs;
            for (var i = 0; i < stripCount; i++)
            {
                var idx = toolBlockIndices[i];
                var nl = blocks[idx].IndexOf('\n');
                if (nl > 0)
                {
                    blocks[idx] = blocks[idx][..nl];
                }
            }
        }

        var fromLabel = string.IsNullOrWhiteSpace(fromAgentName) ? DisplayTitle : fromAgentName;
        var toLabel = string.IsNullOrWhiteSpace(toAgentName) ? DisplayTitle : toAgentName;
        var head = new StringBuilder();
        head.AppendLine("<session_handoff>");
        head.AppendLine(isFork
            ? $"Forked conversation handoff from {fromLabel} in `{State.WorkingDirectory}`. Continue from the context below."
            : $"Conversation handoff from {fromLabel} to {toLabel} in `{State.WorkingDirectory}`. Continue seamlessly from the context below.");

        if (!string.IsNullOrWhiteSpace(firstUserGoal))
        {
            head.AppendLine().AppendLine("### Goal").AppendLine(TruncateHandoffText(firstUserGoal, 1_500));
        }

        if (changedFiles.Count > 0)
        {
            head.AppendLine().AppendLine("### Changed Files");
            foreach (var file in changedFiles.Take(40))
            {
                head.Append("- `").Append(file).AppendLine("`");
            }
        }

        const string tailText = "</session_handoff>";
        const string convHeader = "\n### Conversation\n";
        var headText = head.ToString().TrimEnd();
        var remaining = maxPromptChars - headText.Length - tailText.Length - convHeader.Length - 32;
        if (remaining <= 200)
        {
            return $"{headText}\n\n{tailText}";
        }

        var kept = new List<string>(blocks.Count);
        var used = 0;
        for (var i = blocks.Count - 1; i >= 0; i--)
        {
            var block = blocks[i];
            var cost = block.Length + 2;
            if (used + cost > remaining && kept.Count > 0)
            {
                break;
            }

            if (cost > remaining)
            {
                kept.Add(TruncateHandoffText(block, Math.Max(120, remaining - 4)));
                break;
            }

            kept.Add(block);
            used += cost;
        }

        kept.Reverse();
        var sb = new StringBuilder();
        sb.Append(headText).Append(convHeader);
        if (kept.Count < blocks.Count)
        {
            sb.AppendLine($"({blocks.Count - kept.Count} earlier items omitted)").AppendLine();
        }

        for (var i = 0; i < kept.Count; i++)
        {
            if (i > 0)
            {
                sb.AppendLine();
            }

            sb.AppendLine(kept[i]);
        }

        sb.AppendLine(tailText);
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Sends a user prompt over the active transport, applying custom agent instruction injection/change detection (#344)
    /// and <c>&lt;octopus-mentions&gt;</c> context assembly (#370/#372) to the wire prompt while keeping the visible
    /// user timeline bubble clean.
    /// </summary>
    public async Task<AcpPromptResult> SendPromptAsync(
        string text,
        IReadOnlyList<AwAttachmentChip>? attachments = null,
        IReadOnlyList<CollabMentionReference>? mentions = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var transport = _transport ?? throw new InvalidOperationException("Session has not been started.");

        var visibleText = text ?? string.Empty;
        RunOnUi(() => State.RecordSentPrompt(visibleText));

        var selectedCustomAgent = ResolveSelectedCustomAgent();
        CustomAgentPromptTracker.PendingPrompt? pendingAgentPrompt;
        try
        {
            pendingAgentPrompt = PrepareCustomAgentPrompt(selectedCustomAgent);
        }
        catch (InvalidDataException ex)
        {
            RunOnUi(() =>
            {
                State.Messages.Add(new AwTimelineMessageItem
                {
                    Id = "msg-error-" + Guid.NewGuid().ToString("N")[..8],
                    Kind = AwTimelineItemKind.Error,
                    Text = ex.Message,
                });
                State.StatusText = AppLangResources.Get(AppLangResourceKind.AgentGuiStatusError);
                _activityService?.ReportStatus(ItemId, ItemActivity.Error);
            });
            throw;
        }

        var wirePrompt = visibleText;
        if (mentions is { Count: > 0 } && _collabBridge is not null)
        {
            wirePrompt = _collabBridge.AppendMentionContext(ItemId, wirePrompt, mentions, linkSessions: true);
        }

        var editedContextPreamble = Interlocked.Exchange(ref _pendingEditedContextPreamble, null);
        if (!string.IsNullOrWhiteSpace(editedContextPreamble))
        {
            wirePrompt = editedContextPreamble + "\n\n" + wirePrompt;
        }

        var handoffContext = PendingHandoffContext;
        if (!string.IsNullOrWhiteSpace(handoffContext))
        {
            PendingHandoffContext = null;
            wirePrompt = handoffContext + "\n\n" + wirePrompt;
        }

        if (pendingAgentPrompt is not null)
        {
            wirePrompt = pendingAgentPrompt.Text + "\n\n" + wirePrompt;
        }

        var acpAttachments = ConvertAttachments(attachments);
        var epoch = Bridge.BeginUserTurn(visibleText, attachments);

        CancellationTokenSource turnCts;
        lock (_turnGate)
        {
            _activeTurnCts?.Dispose();
            turnCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _activeTurnCts = turnCts;
            _activeTurnEpoch = epoch;
            _manualCancelRequested = false;
        }

        var promptWrittenConfirmed = 0;
        Action? onPromptWritten = pendingAgentPrompt is null
            ? null
            : () =>
            {
                if (Interlocked.Exchange(ref promptWrittenConfirmed, 1) == 0)
                {
                    pendingAgentPrompt.ConfirmWritten();
                }
            };

        var completedNormally = false;
        try
        {
            var result = await transport.PromptAsync(wirePrompt, acpAttachments, onPromptWritten, turnCts.Token).ConfigureAwait(false);
            Bridge.EndUserTurn(epoch, result);
            completedNormally = true;
            if (HasMultiAgentHistory || PersistMultiAgentTimeline)
            {
                _ = PersistSavedTimelineAsync();
            }

            return result;
        }
        catch (OperationCanceledException) when (WasManuallyCancelled() || cancellationToken.IsCancellationRequested)
        {
            Bridge.CancelUserTurn(epoch);
            if (!ShouldSuppressQueuePauseOnCancel())
            {
                RunOnUi(() =>
                {
                    if (State.QueuedPrompts.HasQueuedPrompts)
                    {
                        State.QueuedPrompts.Pause();
                    }
                });
            }

            throw;
        }
        catch (Exception ex)
        {
            Bridge.FailUserTurn(epoch, ex.Message);
            RunOnUi(() =>
            {
                if (State.QueuedPrompts.HasQueuedPrompts)
                {
                    State.QueuedPrompts.Pause();
                }
            });
            throw;
        }
        finally
        {
            lock (_turnGate)
            {
                if (ReferenceEquals(_activeTurnCts, turnCts))
                {
                    _activeTurnCts = null;
                    _activeTurnEpoch = 0;
                }
            }

            turnCts.Dispose();

            if (completedNormally && !_disposed)
            {
                ScheduleQueueDrainIfReady();
            }
        }
    }

    /// <summary>Interrupts the running turn, cancels pending approvals, and drops late trailing events.</summary>
    public async Task CancelTurnAsync(CancellationToken cancellationToken = default)
    {
        CancellationTokenSource? cts;
        long epoch;
        lock (_turnGate)
        {
            _manualCancelRequested = true;
            cts = _activeTurnCts;
            epoch = _activeTurnEpoch;
        }

        Bridge.CancelAllPendingApprovals(AppLangResources.Get(AppLangResourceKind.AgentGuiPermissionCancel));

        if (cts is not null)
        {
            try
            {
                await cts.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
            }
        }
        else if (Bridge.IsTurnActive)
        {
            Bridge.CancelUserTurn(epoch);
        }

        if (_transport is { } transport)
        {
            try
            {
                await transport.CancelAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or InvalidOperationException)
            {
            }
        }
    }

    /// <summary>Switches the active agent in place, restarting the transport and resetting custom-agent prompt state.</summary>
    public Task<AcpSessionStartResult> SwitchAgentAsync(
        string agentId,
        CancellationToken cancellationToken = default) =>
        SwitchAgentAsync(agentId, modelId: null, cancellationToken);

    /// <summary>
    /// Switches the active agent in place, restarting the transport, resetting custom-agent prompt state,
    /// recording an agent-switch divider when prior turns exist, and optionally selecting <paramref name="modelId"/>.
    /// </summary>
    public async Task<AcpSessionStartResult> SwitchAgentAsync(
        string agentId,
        string? modelId,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);

        if (IsBusy)
        {
            await CancelTurnAsync(cancellationToken).ConfigureAwait(false);
        }

        await DisposeTransportAsync().ConfigureAwait(false);
        _customAgentPrompt.Reset();
        ConfiguredResumeSessionId = null;

        var previousAgentId = State.AgentId;
        var previousAgentName = DisplayTitle;
        var isAgentChange = !string.Equals(previousAgentId, agentId, StringComparison.OrdinalIgnoreCase);

        UpdateAgentMetadataOnUi(agentId, modelId);

        if (isAgentChange && State.Messages.Count > 0)
        {
            HasMultiAgentHistory = true;
            PersistMultiAgentTimeline = true;
            var handoff = BuildHandoffContext(
                maxMessages: null,
                fromAgentName: previousAgentName,
                toAgentName: State.AgentName,
                isFork: false);
            if (!string.IsNullOrWhiteSpace(handoff))
            {
                PendingHandoffContext = handoff;
            }

            RunOnUi(() =>
            {
                State.Messages.Add(new AwTimelineMessageItem
                {
                    Id = "msg-switch-" + Guid.NewGuid().ToString("N")[..8],
                    Kind = AwTimelineItemKind.System,
                    AgentId = State.AgentId,
                    AuthorName = State.AgentName,
                    Text = $"{previousAgentName} → {State.AgentName}",
                    TimestampText = DateTimeOffset.Now.ToString("HH:mm", CultureInfo.InvariantCulture),
                });
            });
        }

        var started = await StartAsync(resumeSessionId: null, cancellationToken: cancellationToken).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(modelId)
            && !string.Equals(State.Composer.SelectedModelId, modelId, StringComparison.Ordinal))
        {
            try
            {
                await SelectModelAsync(modelId, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or ObjectDisposedException)
            {
            }
        }

        if (HasMultiAgentHistory || PersistMultiAgentTimeline)
        {
            await PersistSavedTimelineAsync(cancellationToken).ConfigureAwait(false);
        }

        return started;
    }

    /// <summary>Switches the active model on the live transport and updates <see cref="AwComposerState"/>.</summary>
    public async Task SelectModelAsync(string modelId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);

        if (_transport is { IsConnected: true } transport)
        {
            if (!string.IsNullOrWhiteSpace(Bridge.ModelConfigId))
            {
                await transport.SetConfigOptionAsync(Bridge.ModelConfigId, modelId, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await transport.SetModelAsync(modelId, cancellationToken).ConfigureAwait(false);
            }
        }

        RunOnUi(() =>
        {
            _syncingComposerFromController = true;
            try
            {
                State.Composer.EnginePicker.SelectModel(modelId);
                var matched = State.Composer.EnginePicker.Models.FirstOrDefault(m => string.Equals(m.Id, modelId, StringComparison.Ordinal));
                State.Composer.SelectedModelId = modelId;
                State.Composer.SelectedModelLabel = matched?.Label ?? modelId;
            }
            finally
            {
                _syncingComposerFromController = false;
            }
        });
    }

    /// <summary>Switches the active ACP session mode on the live transport and updates <see cref="AwComposerState"/>.</summary>
    public async Task SelectModeAsync(string modeId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(modeId);

        if (_transport is { IsConnected: true } transport)
        {
            if (!string.IsNullOrWhiteSpace(Bridge.ModeConfigId))
            {
                await transport.SetConfigOptionAsync(Bridge.ModeConfigId, modeId, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await transport.SetModeAsync(modeId, cancellationToken).ConfigureAwait(false);
            }
        }

        RunOnUi(() =>
        {
            _syncingComposerFromController = true;
            try
            {
                State.Composer.SelectMode(modeId);
            }
            finally
            {
                _syncingComposerFromController = false;
            }
        });
    }

    /// <summary>Updates the active permission level and forwards supported mode/config changes to the transport.</summary>
    public async Task SelectPermissionAsync(string permissionId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(permissionId);

        RunOnUi(() =>
        {
            _syncingComposerFromController = true;
            try
            {
                State.Composer.SelectPermission(permissionId);
            }
            finally
            {
                _syncingComposerFromController = false;
            }
        });

        await ForwardPermissionToTransportAsync(permissionId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Selects or clears a custom agent file so the next prompt injects activation/deactivation instructions.</summary>
    public void SelectCustomAgent(string? customAgentId)
    {
        RunOnUi(() =>
        {
            if (string.IsNullOrWhiteSpace(customAgentId))
            {
                State.Composer.SelectMode(State.Composer.SelectedModeId);
            }
            else
            {
                State.Composer.SelectCustomAgent(customAgentId);
            }
        });
    }

    /// <summary>
    /// Rescans configured custom agent file locations via <see cref="AgentCustomizationService"/> (enforcing
    /// #344 project-local symlink and escaping directory link rejection) and refreshes <see cref="AwComposerState.CustomAgentChoices"/>.
    /// </summary>
    public IReadOnlyList<DiscoveredCustomization> RefreshCustomAgents(IReadOnlyList<string>? enabledLocations = null)
    {
        if (enabledLocations is not null)
        {
            _customAgentLocationsOverride = enabledLocations;
        }

        if (_customizations is null)
        {
            return [];
        }

        var locations = enabledLocations
            ?? _customAgentLocationsOverride
            ?? GetConfiguredAgentFileLocations();

        var discovered = _customizations.Discover(CustomizationKind.AgentFile, locations, State.WorkingDirectory);

        RunOnUi(() =>
        {
            _discoveredCustomAgents.Clear();
            State.Composer.CustomAgentChoices.Clear();

            var selectedId = State.Composer.SelectedCustomAgentId;
            foreach (var item in discovered)
            {
                _discoveredCustomAgents[item.Name] = item;
                State.Composer.CustomAgentChoices.Add(new AwChoiceItem(
                    Id: item.Name,
                    Label: item.DisplayName,
                    Description: item.Description,
                    Meta: item.Scope == SkillInstallScope.ProjectLocal ? "Project" : "User",
                    IsSelected: string.Equals(item.Name, selectedId, StringComparison.OrdinalIgnoreCase),
                    IsCustomAgent: true));
            }
        });

        return discovered;
    }

    /// <summary>Dismisses one background async task entry from <see cref="AwActivityTrayState"/>.</summary>
    public bool DismissBackgroundActivity(string id) => Bridge.DismissBackgroundActivity(id);

    /// <summary>Clears all background async task entries from <see cref="AwActivityTrayState"/>.</summary>
    public void ClearBackgroundActivities() => Bridge.ClearBackgroundActivities();

    /// <summary>Populates <see cref="AwComposerState.MentionPicker"/> via <see cref="AwCollabBridge"/>.</summary>
    public void RefreshMentionPicker(string? query = null)
    {
        if (_collabBridge is null)
        {
            return;
        }

        RunOnUi(() => _collabBridge.PopulateMentionPicker(State.Composer.MentionPicker, ItemId, query));
    }

    /// <summary>Binds UI callbacks on an <see cref="AwAgentGuiTabView"/> to this live session controller.</summary>
    public void BindToTabView(AwAgentGuiTabView tabView)
    {
        ArgumentNullException.ThrowIfNull(tabView);
        tabView.State = State;
        tabView.OnSend = payload => _ = SendPromptAsync(payload);
        tabView.OnEditTurnSubmitted = (messageId, payload) => _ = SendEditedTurnAsync(messageId, payload);
        tabView.OnEnqueuePrompt = payload => EnqueuePrompt(payload);
        tabView.OnSendQueuedNow = item =>
        {
            if (item is not null)
            {
                _ = SendQueuedNowAsync(item.Id);
            }
        };
        tabView.OnResumeQueue = () => _ = ResumeQueueAsync();
        tabView.OnClearQueue = ClearQueue;
        tabView.OnRemoveQueuedItem = id => RemoveQueuedPrompt(id);
        tabView.OnStop = () => _ = CancelTurnAsync();
        tabView.OnDismissBackgroundActivity = id => DismissBackgroundActivity(id);
        tabView.OnClearBackgroundActivities = ClearBackgroundActivities;
        tabView.OnReconnect = () => _ = RefreshModelsAsync();
    }

    Task<bool> ICollabSessionBridge.DeliverCollabPromptAsync(
        string promptText,
        string? threadId,
        string? taskId,
        CancellationToken cancellationToken) =>
        DeliverCollabPromptInternalAsync(promptText, cancellationToken);

    Task ICollabSessionBridge.CancelActiveTurnAsync() => CancelTurnAsync();

    public string ReadRecentSummary(int maxTurns = 5)
    {
        var sb = new StringBuilder();
        var count = 0;
        for (var i = State.Messages.Count - 1; i >= 0 && count < maxTurns; i--)
        {
            var msg = State.Messages[i];
            if (msg.Kind is not (AwTimelineItemKind.User or AwTimelineItemKind.Assistant))
            {
                continue;
            }

            var text = msg.EffectiveSearchableText.Trim();
            if (text.Length == 0)
            {
                continue;
            }

            var preview = text.Length > 200 ? text[..200] + "…" : text;
            sb.Insert(0, $"[{msg.Kind}] {preview}\n");
            count++;
        }

        return sb.ToString().TrimEnd();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        State.Composer.PropertyChanged -= HandleComposerPropertyChanged;
        _settings?.Changed -= HandleSettingsChanged;

        Bridge.TitleUpdated -= HandleBridgeTitleUpdated;
        try
        {
            await _lifetimeCts.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
        }

        _collabBridge?.UnregisterSession(ItemId);
        await CancelTurnAsync().ConfigureAwait(false);
        await DisposeTransportAsync().ConfigureAwait(false);
        if (_activityService is not null)
        {
            RunOnUi(() => _activityService.ReportExit(ItemId));
        }

        _lifetimeCts.Dispose();
        Bridge.Dispose();
    }

    private async Task<bool> DeliverCollabPromptInternalAsync(string promptText, CancellationToken cancellationToken)
    {
        if (_disposed || !IsConnected)
        {
            return false;
        }

        try
        {
            await SendPromptAsync(promptText, cancellationToken: cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private DiscoveredCustomization? ResolveSelectedCustomAgent()
    {
        var selectedId = State.Composer.SelectedCustomAgentId;
        if (string.IsNullOrWhiteSpace(selectedId))
        {
            return null;
        }

        if (_discoveredCustomAgents.TryGetValue(selectedId, out var found))
        {
            return found;
        }

        // Rescan on demand if the selection was set before RefreshCustomAgents ran.
        RefreshCustomAgents(_customAgentLocationsOverride);
        return _discoveredCustomAgents.GetValueOrDefault(selectedId);
    }

    private CustomAgentPromptTracker.PendingPrompt? PrepareCustomAgentPrompt(DiscoveredCustomization? agent)
    {
        try
        {
            var rejectLinks = agent?.Scope == SkillInstallScope.ProjectLocal;
            return _customAgentPrompt.Prepare(
                agent?.Name,
                agent?.DisplayName,
                agent?.SourcePath,
                path => AgentCustomizationService.ReadBounded(path, rejectLinks));
        }
        catch (InvalidDataException ex) when (agent is not null)
        {
            throw new InvalidDataException(
                AppLangResources.Format(AppLangResourceKind.AgentGuiCustomAgentUnreadable, (object?)agent.DisplayName),
                ex);
        }
    }

    private IReadOnlyList<string> GetConfiguredAgentFileLocations()
    {
        if (_settings is null)
        {
            return [];
        }

        return _settings.Current.Agents.Customizations.AgentFileLocations
            .Where(static l => l.Enabled && !string.IsNullOrWhiteSpace(l.Path))
            .Select(static l => l.Path)
            .ToList();
    }

    private void UpdateAgentMetadataOnUi(string agentId, string? requestedModelId = null)
    {
        var def = _catalog?.Find(agentId);
        var resolvedId = def?.Id ?? agentId;
        var resolvedName = def?.Name ?? resolvedId;

        RunOnUi(() =>
        {
            _syncingComposerFromController = true;
            try
            {
                State.AgentId = resolvedId;
                State.AgentName = resolvedName;
                if (def is not null)
                {
                    State.AcpProtocolBadgeText = def.SupportsAcp ? "ACP" : "CLI";
                    State.SourceLabel = def.OriginName ?? (def.IsCustom ? "Custom" : "Built-in");
                }

                State.Composer.EnginePicker.SelectedEngineId = resolvedId;

                if (State.Composer.EnginePicker.Engines.Count == 0)
                {
                    State.Composer.EnginePicker.Engines.Add(new AwEngineTabItem(
                        Id: resolvedId,
                        Name: resolvedName,
                        AgentId: resolvedId,
                        IsRunning: true));
                }

                if (!string.IsNullOrWhiteSpace(requestedModelId))
                {
                    var matched = State.Composer.EnginePicker.Models.FirstOrDefault(m =>
                        string.Equals(m.EngineId, resolvedId, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(m.Id, requestedModelId, StringComparison.Ordinal));
                    State.Composer.SelectedModelId = requestedModelId;
                    State.Composer.SelectedModelLabel = matched?.Label ?? requestedModelId;
                    State.Composer.SelectedModelIconKey = matched?.ModelIconKey
                        ?? ModelIcons.KeyFor(requestedModelId)
                        ?? resolvedId;
                    State.Composer.EnginePicker.SelectModel(requestedModelId);
                    State.Composer.ShowModelSelector = true;
                }
                else
                {
                    State.Composer.SelectedModelIconKey = ModelIcons.KeyFor(State.Composer.SelectedModelId)
                        ?? resolvedId;
                }
            }
            finally
            {
                _syncingComposerFromController = false;
            }
        });
    }

    private void HandleBridgeTitleUpdated(object? sender, string title) =>
        SessionTitleUpdated?.Invoke(this, title);

    private void HandleComposerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_disposed || _syncingComposerFromController || Bridge.IsSyncingComposer || !IsConnected)
        {
            return;
        }

        switch (e.PropertyName)
        {
            case nameof(AwComposerState.SelectedModelId):
                var modelId = State.Composer.SelectedModelId;
                if (!string.IsNullOrWhiteSpace(modelId))
                {
                    _ = ForwardSafelyAsync(() =>
                    {
                        var transport = _transport;
                        if (transport is not { IsConnected: true })
                        {
                            return Task.CompletedTask;
                        }

                        return !string.IsNullOrWhiteSpace(Bridge.ModelConfigId)
                            ? transport.SetConfigOptionAsync(Bridge.ModelConfigId, modelId, _lifetimeCts.Token)
                            : transport.SetModelAsync(modelId, _lifetimeCts.Token);
                    });
                }

                break;

            case nameof(AwComposerState.SelectedModeId):
                var modeId = State.Composer.SelectedModeId;
                if (!string.IsNullOrWhiteSpace(modeId))
                {
                    _ = ForwardSafelyAsync(() =>
                    {
                        var transport = _transport;
                        if (transport is not { IsConnected: true })
                        {
                            return Task.CompletedTask;
                        }

                        return !string.IsNullOrWhiteSpace(Bridge.ModeConfigId)
                            ? transport.SetConfigOptionAsync(Bridge.ModeConfigId, modeId, _lifetimeCts.Token)
                            : transport.SetModeAsync(modeId, _lifetimeCts.Token);
                    });
                }

                break;

            case nameof(AwComposerState.SelectedPermissionId):
                var permId = State.Composer.SelectedPermissionId;
                if (!string.IsNullOrWhiteSpace(permId))
                {
                    _ = ForwardSafelyAsync(() => ForwardPermissionToTransportAsync(permId, _lifetimeCts.Token));
                }

                break;

            case nameof(AwComposerState.SelectedEffortIndex):
                if (!string.IsNullOrWhiteSpace(Bridge.EffortConfigId)
                    && ResolveSelectedEffortWireValue() is { Length: > 0 } effortValue)
                {
                    var configId = Bridge.EffortConfigId;
                    _ = ForwardSafelyAsync(() =>
                        _transport is { IsConnected: true } t
                            ? t.SetConfigOptionAsync(configId, effortValue, _lifetimeCts.Token)
                            : Task.CompletedTask);
                }

                break;

            case nameof(AwComposerState.FastMode):
                if (!string.IsNullOrWhiteSpace(Bridge.FastConfigId))
                {
                    var fastConfigId = Bridge.FastConfigId;
                    var isFast = State.Composer.FastMode;
                    _ = ForwardSafelyAsync(() =>
                    {
                        if (_transport is not { IsConnected: true } t)
                        {
                            return Task.CompletedTask;
                        }

                        return Bridge.FastConfigIsBoolean
                            ? t.SetBooleanConfigOptionAsync(fastConfigId, isFast, _lifetimeCts.Token)
                            : t.SetConfigOptionAsync(fastConfigId, isFast ? "true" : "false", _lifetimeCts.Token);
                    });
                }

                break;

            case nameof(AwComposerState.ThinkingEnabled):
                if (!string.IsNullOrWhiteSpace(Bridge.ThinkingConfigId))
                {
                    var thinkingConfigId = Bridge.ThinkingConfigId;
                    var thinking = State.Composer.ThinkingEnabled;
                    _ = ForwardSafelyAsync(() =>
                        _transport is { IsConnected: true } t
                            ? t.SetBooleanConfigOptionAsync(thinkingConfigId, thinking, _lifetimeCts.Token)
                            : Task.CompletedTask);
                }

                break;
        }
    }

    private async Task ForwardPermissionToTransportAsync(string permissionId, CancellationToken cancellationToken)
    {
        if (_transport is not { IsConnected: true } transport)
        {
            return;
        }

        var normalized = NormalizePermissionMode(permissionId);
        var mappedWireValue = permissionId;
        if (_catalog?.Find(State.AgentId)?.Acp?.PermissionModes is { Count: > 0 } permMap
            && permMap.TryGetValue(normalized, out var wire)
            && !string.IsNullOrWhiteSpace(wire))
        {
            mappedWireValue = wire;
        }

        if (!string.IsNullOrWhiteSpace(Bridge.PermissionConfigId))
        {
            await transport.SetConfigOptionAsync(Bridge.PermissionConfigId, mappedWireValue, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (transport.Modes?.AvailableModes.Any(m => string.Equals(m.Id, mappedWireValue, StringComparison.OrdinalIgnoreCase)) == true)
        {
            await transport.SetModeAsync(mappedWireValue, cancellationToken).ConfigureAwait(false);
        }
        else if (transport.Modes?.AvailableModes.Any(m => string.Equals(m.Id, permissionId, StringComparison.Ordinal)) == true)
        {
            await transport.SetModeAsync(permissionId, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task ForwardSafelyAsync(Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or InvalidOperationException or IOException)
        {
        }
    }

    private string? ResolveSelectedEffortWireValue()
    {
        var idx = State.Composer.SelectedEffortIndex;
        if (Bridge.EffortOptionValues.Count > 0 && idx >= 0 && idx < Bridge.EffortOptionValues.Count)
        {
            return Bridge.EffortOptionValues[idx];
        }

        var catalogEfforts = _catalog?.Find(State.AgentId)?.Capabilities.Effort?.Options;
        if (catalogEfforts is { Count: > 0 } && idx >= 0 && idx < catalogEfforts.Count)
        {
            return catalogEfforts[idx].Id;
        }

        return null;
    }

    private async Task<IReadOnlyList<AgentSessionInfo>> ListLocalSessionsAsync(
        IAgentSessionService? sessionService,
        CancellationToken cancellationToken)
    {
        var definition = _catalog?.Find(State.AgentId);
        if (sessionService is not null && definition is not null && sessionService.CanRead(definition.Id))
        {
            try
            {
                var group = await sessionService.ListAsync(definition, State.WorkingDirectory, cancellationToken).ConfigureAwait(false);
                return group.Accounts.SelectMany(static a => a.Sessions).ToList();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
            }
        }

        var home = ResolveUserHome();
        if (string.Equals(State.AgentId, AgySessionSource.Id, StringComparison.OrdinalIgnoreCase))
        {
            var agy = new AgySessionSource();
            var dir = ResolveEnvValue(_transport?.LaunchEnvironment ?? AccountEnvironment, "ANTIGRAVITY_CLI_HOME")
                ?? ResolveEnvValue(_transport?.LaunchEnvironment ?? AccountEnvironment, "AGY_HOME")
                ?? agy.DefaultDirectory(home);
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
            {
                return await agy.ListAsync(dir, State.WorkingDirectory, cancellationToken).ConfigureAwait(false);
            }
        }
        else if (string.Equals(State.AgentId, "claude", StringComparison.OrdinalIgnoreCase))
        {
            var dir = ResolveEnvValue(_transport?.LaunchEnvironment, "CLAUDE_CONFIG_DIR") ?? Path.Combine(home, ".claude");
            if (Directory.Exists(dir))
            {
                return await new ClaudeSessionSource().ListAsync(dir, State.WorkingDirectory, cancellationToken).ConfigureAwait(false);
            }
        }
        else if (string.Equals(State.AgentId, "codex", StringComparison.OrdinalIgnoreCase))
        {
            var dir = ResolveEnvValue(_transport?.LaunchEnvironment, "CODEX_HOME") ?? Path.Combine(home, ".codex");
            if (Directory.Exists(dir))
            {
                return await new CodexSessionSource().ListAsync(dir, State.WorkingDirectory, cancellationToken).ConfigureAwait(false);
            }
        }
        else if (string.Equals(State.AgentId, GrokSessionSource.Id, StringComparison.OrdinalIgnoreCase))
        {
            var dir = ResolveEnvValue(_transport?.LaunchEnvironment, "GROK_HOME") ?? Path.Combine(home, ".grok");
            if (Directory.Exists(dir))
            {
                return await new GrokSessionSource().ListAsync(dir, State.WorkingDirectory, cancellationToken).ConfigureAwait(false);
            }
        }

        return [];
    }

    private async Task<IReadOnlyList<SessionTurn>?> ReadLocalTranscriptTurnsAsync(
        string sessionId,
        IReadOnlyDictionary<string, string>? environment,
        IAgentSessionService? sessionService,
        CancellationToken cancellationToken)
    {
        var effectiveEnv = environment ?? AccountEnvironment;
        var home = ResolveUserHome();

        if (string.Equals(State.AgentId, AgySessionSource.Id, StringComparison.OrdinalIgnoreCase))
        {
            var agySource = new AgySessionSource();
            var agyDir = ResolveEnvValue(effectiveEnv, "ANTIGRAVITY_CLI_HOME")
                ?? ResolveEnvValue(effectiveEnv, "AGY_HOME")
                ?? agySource.DefaultDirectory(home);
            if (!string.IsNullOrWhiteSpace(agyDir))
            {
                var transcriptPath = Path.Combine(agyDir, "brain", sessionId, ".system_generated", "logs", "transcript.jsonl");
                if (File.Exists(transcriptPath))
                {
                    var now = DateTimeOffset.UtcNow;
                    var stub = new AgentSessionInfo(AgySessionSource.Id, agyDir, sessionId, sessionId, now, now, 0, null, null, transcriptPath, State.WorkingDirectory);
                    var transcript = await agySource.ReadAsync(stub, cancellationToken).ConfigureAwait(false);
                    return transcript.Turns;
                }
            }
        }

        if (string.Equals(State.AgentId, "codex", StringComparison.OrdinalIgnoreCase))
        {
            return await Task.Run(() =>
            {
                var codexHome = ResolveEnvValue(effectiveEnv, "CODEX_HOME") ?? Path.Combine(home, ".codex");
                var rolloutPath = CodexSessionLocator.FindRolloutFile(codexHome, sessionId);
                if (rolloutPath is null)
                {
                    var other = CodexSessionLocator.FindOtherDirectory(home, AppDataDirectory, codexHome, sessionId);
                    if (other is not null)
                    {
                        rolloutPath = CodexSessionLocator.FindRolloutFile(other, sessionId);
                    }
                }

                return rolloutPath is null ? null : CodexSessionSource.ReadTurnsFromFile(rolloutPath, cancellationToken);
            }, cancellationToken).ConfigureAwait(false);
        }

        if (string.Equals(State.AgentId, "claude", StringComparison.OrdinalIgnoreCase))
        {
            return await Task.Run(() =>
            {
                var configDir = ResolveEnvValue(effectiveEnv, "CLAUDE_CONFIG_DIR");
                var effectiveDir = string.IsNullOrWhiteSpace(configDir) ? Path.Combine(home, ".claude") : configDir;
                var transcriptPath = ClaudeSessionLocator.FindTranscriptFile(effectiveDir, State.WorkingDirectory, sessionId);
                if (transcriptPath is null)
                {
                    var other = ClaudeSessionLocator.FindOtherDirectory(home, configDir, State.WorkingDirectory, sessionId, AppDataDirectory);
                    if (other is not null)
                    {
                        transcriptPath = ClaudeSessionLocator.FindTranscriptFile(other, State.WorkingDirectory, sessionId);
                    }
                }

                return transcriptPath is null ? null : ClaudeSessionSource.ReadTurnsFromFile(transcriptPath, cancellationToken);
            }, cancellationToken).ConfigureAwait(false);
        }

        if (string.Equals(State.AgentId, GrokSessionSource.Id, StringComparison.OrdinalIgnoreCase))
        {
            return await Task.Run(() =>
            {
                var grokHome = ResolveEnvValue(effectiveEnv, "GROK_HOME") ?? Path.Combine(home, ".grok");
                var updatesPath = GrokSessionSource.FindUpdatesFile(grokHome, sessionId);
                return updatesPath is null ? null : GrokSessionSource.ReadTurnsFromFile(updatesPath, cancellationToken);
            }, cancellationToken).ConfigureAwait(false);
        }

        if (sessionService is not null && _catalog?.Find(State.AgentId) is { } def && sessionService.CanRead(def.Id))
        {
            var group = await sessionService.ListAsync(def, State.WorkingDirectory, cancellationToken).ConfigureAwait(false);
            var matched = group.Accounts
                .SelectMany(static a => a.Sessions)
                .FirstOrDefault(s => string.Equals(s.SessionId, sessionId, StringComparison.Ordinal));
            if (matched is not null)
            {
                var transcript = await sessionService.ReadAsync(matched, cancellationToken).ConfigureAwait(false);
                return transcript.Turns;
            }
        }

        return null;
    }

    private string ResolveUserHome() =>
        !string.IsNullOrWhiteSpace(UserHomeDirectory)
            ? UserHomeDirectory
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private static string? ResolveEnvValue(IReadOnlyDictionary<string, string>? env, string key)
    {
        if (env is null || env.Count == 0)
        {
            return null;
        }

        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        foreach (var (k, v) in env)
        {
            if (comparer.Equals(k, key) && !string.IsNullOrWhiteSpace(v))
            {
                return v;
            }
        }

        return null;
    }

    private static string NormalizePermissionMode(string? permissionId) =>
        permissionId?.Trim() switch
        {
            "bypassPermissions" or "full" => PermissionModes.Full,
            "acceptEdits" => PermissionModes.AcceptEdits,
            "dontAsk" => PermissionModes.DontAsk,
            "plan" => PermissionModes.Plan,
            "auto" => PermissionModes.Auto,
            _ => PermissionModes.Default,
        };

    private bool WasManuallyCancelled()
    {
        lock (_turnGate)
        {
            return _manualCancelRequested;
        }
    }

    private bool ShouldSuppressQueuePauseOnCancel()
    {
        lock (_turnGate)
        {
            return _suppressPauseQueueOnCancel;
        }
    }

    private Task<AcpSessionStartResult> StartWithTimelinePreservationAsync(
        string? resumeSessionId,
        CancellationToken cancellationToken)
    {
        Task<AcpSessionStartResult> task;
        lock (_connectGate)
        {
            task = StartAndTrackAsync(resumeSessionId, cancellationToken, preserveExistingTimeline: true);
            _connectTask = task;
        }

        return task;
    }

    private IReadOnlyList<AcpMcpServerConfig> ResolveSessionMcpServers()
    {
        var merged = new List<AcpMcpServerConfig>();
        var indexByName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        void AddRange(IReadOnlyList<AcpMcpServerConfig>? list)
        {
            if (list is null || list.Count == 0)
            {
                return;
            }

            foreach (var cfg in list)
            {
                if (cfg is null || !cfg.Enabled || string.IsNullOrWhiteSpace(cfg.Name))
                {
                    continue;
                }

                var key = BotCatalog.NormalizeMcpServerName(cfg.Name);
                if (string.IsNullOrWhiteSpace(key))
                {
                    continue;
                }

                if (indexByName.TryGetValue(key, out var existingIdx))
                {
                    merged[existingIdx] = cfg;
                }
                else
                {
                    indexByName[key] = merged.Count;
                    merged.Add(cfg);
                }
            }
        }

        if (_settings is { Current.Agents: { } agentSettings })
        {
            var legacy = McpConfigInjector.FilterLegacyAcpServers(agentSettings.AcpMcpServers, SessionMcpServerNames);
            var user = new McpConfigInjector().ResolveForAgent(
                agentSettings.McpServers,
                State.AgentId,
                State.WorkingDirectory,
                SessionMcpServerNames);
            AddRange(legacy);
            AddRange(user);
        }

        if (McpServerResolver is not null)
        {
            AddRange(McpServerResolver(State.AgentId, State.WorkingDirectory));
        }

        if (ExtraMcpServersProvider is { } extraProvider)
        {
            try
            {
                AddRange(extraProvider());
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or ObjectDisposedException)
            {
                State.AppendDiagnosticLine($"Extra MCP server provider skipped: {ex.Message}");
            }
        }

        if (BotScheduleMcp is { } botScheduleMcp)
        {
            try
            {
                botScheduleMcp.Start();
                if (botScheduleMcp.BuildAcpServerConfig(ItemId) is { } botConfig)
                {
                    AddRange([botConfig]);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or ObjectDisposedException)
            {
                State.AppendDiagnosticLine($"Bot schedule MCP server skipped: {ex.Message}");
            }
        }

        return merged;
    }

    private void HandlePlanRevisionFeedback(string feedback)
    {
        if (_disposed || string.IsNullOrWhiteSpace(feedback))
        {
            return;
        }

        var payload = new AwComposerSendPayload(
            Text: feedback,
            Attachments: [],
            ModeId: State.Composer.SelectedModeId,
            CustomAgentId: State.Composer.SelectedCustomAgentId,
            ModelId: State.Composer.SelectedModelId,
            PermissionId: State.Composer.SelectedPermissionId,
            EffortIndex: State.Composer.SelectedEffortIndex,
            FastMode: State.Composer.FastMode,
            ThinkingEnabled: State.Composer.ThinkingEnabled);

        RunOnUi(() =>
        {
            State.QueuedPrompts.Resume();
            State.EnqueuePrompt(payload);
        });

        if (!IsBusy)
        {
            ScheduleQueueDrainIfReady();
        }
    }

    private void ScheduleQueueDrainIfReady()
    {
        if (_disposed || IsBusy)
        {
            return;
        }

        var hasReadyItem = false;
        RunOnUi(() => hasReadyItem = !State.QueuedPrompts.IsQueuePaused && State.QueuedPrompts.QueuedPrompts.Count > 0);
        if (!hasReadyItem)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _queueDraining, 1, 0) != 0)
        {
            return;
        }

        _ = DrainQueuedPromptsCoreAsync(_lifetimeCts.Token);
    }

    private Task DrainQueuedPromptsAsync(CancellationToken cancellationToken)
    {
        if (_disposed || IsBusy)
        {
            return Task.CompletedTask;
        }

        if (Interlocked.CompareExchange(ref _queueDraining, 1, 0) != 0)
        {
            return Task.CompletedTask;
        }

        return DrainQueuedPromptsCoreAsync(cancellationToken);
    }

    private async Task DrainQueuedPromptsCoreAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!_disposed && !cancellationToken.IsCancellationRequested && !IsBusy)
            {
                AwQueuedPromptItem? next = null;
                RunOnUi(() =>
                {
                    if (!State.QueuedPrompts.IsQueuePaused && State.QueuedPrompts.QueuedPrompts.Count > 0)
                    {
                        next = State.QueuedPrompts.DequeueFirst();
                    }
                });

                if (next is null)
                {
                    break;
                }

                var payload = next.Payload ?? BuildFallbackPayload(next);
                if (string.IsNullOrWhiteSpace(payload.Text) && payload.Attachments.Count == 0)
                {
                    continue;
                }

                if (!IsConnected)
                {
                    await EnsureStartedAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
                }

                await SendPromptAsync(payload, payload.Mentions, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or InvalidOperationException or IOException)
        {
        }
        finally
        {
            Volatile.Write(ref _queueDraining, 0);
        }
    }

    private AwComposerSendPayload BuildFallbackPayload(AwQueuedPromptItem item)
    {
        var text = !string.IsNullOrWhiteSpace(item.FullTooltip) ? item.FullTooltip : item.PreviewText;
        return new AwComposerSendPayload(
            Text: text,
            Attachments: [],
            ModeId: State.Composer.SelectedModeId,
            CustomAgentId: State.Composer.SelectedCustomAgentId,
            ModelId: State.Composer.SelectedModelId,
            PermissionId: State.Composer.SelectedPermissionId,
            EffortIndex: State.Composer.SelectedEffortIndex,
            FastMode: State.Composer.FastMode,
            ThinkingEnabled: State.Composer.ThinkingEnabled);
    }

    private void HandleSettingsChanged(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        SyncSettingsToComposer();
    }

    private void SyncSettingsToComposer()
    {
        if (_settings is null)
        {
            return;
        }

        var normalizedShortcut = ComposerSendShortcuts.Normalize(_settings.Current.ComposerSendShortcut);
        var enablePromptSuggestions = _settings.Current.Agents.IsPromptSuggestionsEnabled(State.AgentId);
        RunOnUi(() =>
        {
            State.Composer.SendShortcut = normalizedShortcut;
            State.Composer.EnablePromptSuggestions = enablePromptSuggestions;
            if (!enablePromptSuggestions)
            {
                State.Composer.PromptSuggestion = null;
            }
        });
    }

    private static string TruncateHandoffText(string text, int maxChars)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxChars)
        {
            return text;
        }

        return maxChars > 1 ? text[..(maxChars - 1)].TrimEnd() + "…" : "…";
    }

    private async Task DisposeTransportAsync()
    {
        var transport = Interlocked.Exchange(ref _transport, null);
        var handler = Interlocked.Exchange(ref _transportEventHandler, null);
        if (transport is null)
        {
            return;
        }

        if (handler is not null)
        {
            transport.EventReceived -= handler;
        }

        await transport.DisposeAsync().ConfigureAwait(false);
    }

    private void BeginHistoryLoading()
    {
        if (Interlocked.Increment(ref _historyLoadDepth) == 1 && !_disposed)
        {
            RunOnUi(() =>
            {
                State.IsLoadingHistory = true;
                State.LoadingStatusText = AppLangResources.Get(AppLangResourceKind.SessionsLoading);
            });
        }
    }

    private void EndHistoryLoading()
    {
        if (Interlocked.Decrement(ref _historyLoadDepth) <= 0)
        {
            Interlocked.Exchange(ref _historyLoadDepth, 0);
            if (!_disposed)
            {
                RunOnUi(() =>
                {
                    State.IsLoadingHistory = false;
                    State.LoadingStatusText = string.Empty;
                });
            }
        }
    }

    private void RunOnUi(Action action)
    {
        if (_dispatcher is null || _dispatcher.CheckAccess())
        {
            action();
            return;
        }

        _dispatcher.InvokeAsync(action).GetAwaiter().GetResult();
    }

    private static IReadOnlyList<AcpPromptAttachment>? ConvertAttachments(IReadOnlyList<AwAttachmentChip>? chips)
    {
        if (chips is not { Count: > 0 })
        {
            return null;
        }

        var list = new List<AcpPromptAttachment>(chips.Count);
        foreach (var chip in chips)
        {
            list.Add(new AcpPromptAttachment
            {
                Kind = chip.IsImage ? "image" : "file",
                Path = chip.FullPath ?? chip.Label,
                DisplayName = chip.Label,
            });
        }

        return list;
    }

    internal static string FormatErrorBannerSummary(string? rawError) =>
        AwAgentTurnBridge.FormatErrorBannerSummary(rawError);

    private sealed class SingleTransportFactory(IAwAgentTransport transport) : IAwAgentTransportFactory
    {
        public IAwAgentTransport Create(string agentId) => transport;
    }
}
