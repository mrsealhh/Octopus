using System.Collections.Concurrent;
using System.Diagnostics;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Acp.Transport;
using Octopus.Agents;
using Octopus.Agents.Mcp;
using Octopus.Agents.Providers;
using Octopus.App.Activity;
using Octopus.App.AgentGui;
using Octopus.App.Bots;
using Octopus.App.Collab;
using Octopus.App.Plugins;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Common;
using Octopus.Core.Projects;
using Octopus.Core.Settings;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Storage;

namespace Octopus.Runtime.Headless;

/// <summary>
/// Manages headless ACP GUI conversations for <see cref="HeadlessHostWorkspace"/>, allowing mobile, desktop,
/// Bot Channels, Bot Scheduler, Bot Groups, Project Scheduler, and Collab to launch, stream, approve, and steer
/// ACP agent sessions on a lightweight headless host without Avalonia or UI-thread dependencies.
/// </summary>
public sealed class HeadlessAcpManager : IAsyncDisposable
{
    private readonly ISettingsStore _settings;
    private readonly IAgentCatalog _catalog;
    private readonly IAgentBackendResolver _backendResolver;
    private readonly McpConfigInjector _mcpInjector;
    private readonly AcpLaunchResolver _launchResolver;
    private readonly IAcpSessionFactory _sessionFactory;
    private readonly ITeamConfigService? _teamConfig;
    private readonly Func<IBotService?>? _bots;
    private readonly Func<BotScheduleMcpServer?>? _botScheduleMcp;
    private readonly Func<PluginMcpServer?>? _pluginMcp;
    private readonly Func<CollabMcpServer?>? _collabMcp;
    private readonly ISessionTelemetryService? _telemetry;
    private readonly ConcurrentDictionary<string, HeadlessAcpConversation> _conversations = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task> _inFlightReleases = new(StringComparer.Ordinal);

    public HeadlessAcpManager(
        ISettingsStore settings,
        IAgentCatalog catalog,
        IAgentBackendResolver backendResolver,
        McpConfigInjector mcpInjector,
        AcpLaunchResolver launchResolver,
        IAcpSessionFactory sessionFactory,
        ITeamConfigService? teamConfig = null,
        Func<IBotService?>? bots = null,
        Func<BotScheduleMcpServer?>? botScheduleMcp = null,
        Func<PluginMcpServer?>? pluginMcp = null,
        Func<CollabMcpServer?>? collabMcp = null,
        ISessionTelemetryService? telemetry = null)
    {
        _settings = settings;
        _catalog = catalog;
        _backendResolver = backendResolver;
        _mcpInjector = mcpInjector;
        _launchResolver = launchResolver;
        _sessionFactory = sessionFactory;
        _teamConfig = teamConfig;
        _bots = bots;
        _botScheduleMcp = botScheduleMcp;
        _pluginMcp = pluginMcp;
        _collabMcp = collabMcp;
        _telemetry = telemetry;
    }

    public event Action<string>? ActivityChanged;
    public event Action<string, string>? TitleChanged;

    /// <summary>Optional callback supplying switchable agents and host-side provider/account backends for ACP snapshots.</summary>
    public Func<Project, ProjectItem, string?, string?, List<AcpSwitchableAgentMessage>>? SwitchableAgentsProvider { get; set; }

    public int Count => _conversations.Count;
    public int ActiveCount => _conversations.Values.Count(static c => c.IsRunning);
    public bool HasActiveAgentTurns => _conversations.Values.Any(static c => c.IsTurnActive);

    public void RefreshSwitchableAgents()
    {
        foreach (var conversation in _conversations.Values)
        {
            conversation.PushSwitchableAgents();
        }
    }

    public HeadlessAcpConversation? Find(string itemId) =>
        _conversations.TryGetValue(itemId, out var conv) ? conv : null;

    public HeadlessAcpConversation GetOrCreate(
        Project project,
        ProjectItem item,
        AgentInstallation? installation,
        Func<string, bool> isAllowedAttachmentPath)
    {
        return _conversations.GetOrAdd(item.Id, _ =>
        {
            var agentId = item.AgentId ?? "";
            var definition = _catalog.Find(agentId)
                ?? throw new RemoteException(RemoteMethods.NotFound, $"Unknown agent: {agentId}");
            if (!definition.SupportsAcp)
            {
                throw new RemoteException(RemoteMethods.NotAllowed, $"The agent '{definition.Name}' does not support GUI conversations.");
            }

            var conversation = new HeadlessAcpConversation(
                project,
                item,
                definition,
                installation,
                _settings,
                _backendResolver,
                _mcpInjector,
                _launchResolver,
                _sessionFactory,
                isAllowedAttachmentPath,
                _teamConfig,
                _bots?.Invoke(),
                _botScheduleMcp?.Invoke(),
                _pluginMcp?.Invoke(),
                _collabMcp?.Invoke(),
                _telemetry,
                () => SwitchableAgentsProvider);

            conversation.ActivityChanged += () => ActivityChanged?.Invoke(item.Id);
            conversation.TitleChanged += title => TitleChanged?.Invoke(item.Id, title);
            return conversation;
        });
    }

    public Func<Task>? CaptureForRelease(string itemId)
    {
        if (!_conversations.TryRemove(itemId, out var conversation))
        {
            return null;
        }
        return () =>
        {
            var releaseTask = DisposeConversationAsync(itemId, conversation);
            _inFlightReleases[itemId] = releaseTask;
            return releaseTask;
        };
    }

    public Task WaitForReleaseAsync(string itemId) =>
        _inFlightReleases.TryGetValue(itemId, out var task) ? task : Task.CompletedTask;

    private async Task DisposeConversationAsync(string itemId, HeadlessAcpConversation conversation)
    {
        try
        {
            await conversation.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            _inFlightReleases.TryRemove(itemId, out _);
        }
    }

    public IReadOnlyList<PendingApprovalMessage> ListPendingApprovals()
    {
        var results = new List<PendingApprovalMessage>();
        foreach (var (_, conversation) in _conversations)
        {
            results.AddRange(conversation.GetPendingApprovals());
        }
        return results;
    }

    public async Task CloseAsync(string itemId)
    {
        if (_conversations.TryRemove(itemId, out var conversation))
        {
            await conversation.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        var all = _conversations.Values.ToArray();
        _conversations.Clear();
        foreach (var conversation in all)
        {
            try { await conversation.DisposeAsync().ConfigureAwait(false); } catch { }
        }
    }
}

/// <summary>
/// Pure .NET headless ACP GUI conversation state machine backing one <see cref="ProjectItem"/> of surface
/// <see cref="AgentSurface.Gui"/>. Projects ACP runtime events into remote <see cref="AcpSnapshotMessage"/> and
/// <see cref="AcpUpdateMessage"/> frames (supporting both v1 fields and v2 chronological blocks/deltas).
/// </summary>
public sealed partial class HeadlessAcpConversation : IAgentConversationTarget, IAsyncDisposable
{
    private const int MaxRetainedEntries = 500;
    private const int MaxImageAttachmentBytes = 10 * 1024 * 1024;
    private const long TurnStreamingIntervalMs = 80;

    private readonly Project _project;
    private readonly ProjectItem _item;
    private readonly AgentDefinition _definition;
    private readonly AgentInstallation? _installation;
    private readonly ISettingsStore _settings;
    private readonly IAgentBackendResolver _backendResolver;
    private readonly McpConfigInjector _mcpInjector;
    private readonly AcpLaunchResolver _launchResolver;
    private readonly IAcpSessionFactory _sessionFactory;
    private readonly Func<string, bool> _isAllowedAttachmentPath;
    private readonly ITeamConfigService? _teamConfig;
    private readonly IBotService? _bots;
    private readonly BotScheduleMcpServer? _botScheduleMcp;
    private readonly PluginMcpServer? _pluginMcp;
    private readonly CollabMcpServer? _collabMcp;
    private readonly ISessionTelemetryService? _telemetry;
    private readonly Func<Func<Project, ProjectItem, string?, string?, List<AcpSwitchableAgentMessage>>?>? _switchableAgentsProvider;

    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _lifecycleCts = new();
    private readonly List<AcpEntryMessage> _entries = [];
    private readonly List<QueuedPromptItem> _queuedPrompts = [];
    private readonly List<Action<AcpUpdateMessage>> _subscribers = [];
    private readonly Dictionary<string, PendingPermission> _pendingPermissions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingQuestion> _pendingQuestions = new(StringComparer.Ordinal);
    private readonly List<IDisposable> _sessionMcpLeases = [];

    private IAcpSession? _session;
    private Task? _connectTask;
    private Task? _pumpTask;
    private CancellationTokenSource? _activeTurnCts;
    private QueuedPromptItem? _activePrompt;
    private long _sessionGeneration;
    private CollabLaunchEvidence? _launchedEvidence;
    private long _lastTurnStreamTickMs;
    private int _entrySeq;
    private int _blockSeq;
    private int _queueSeq;
    private bool _disposed;
    private bool _isTurnActive;
    private bool _manualStopRequested;
    private string? _pendingInitialPrompt;
    private string? _resumeSessionId;

    private string _state = AcpStates.Connecting;
    private string? _statusDetail = "Starting agent...";
    private string? _errorText;
    private string _title;
    private string _permissionMode;
    private string? _selectedModelId;
    private string? _selectedModeId;
    private string? _selectedEffortId;
    private bool _fastMode;
    private bool _thinkingEnabled = true;

    private string? _modelConfigId;
    private string? _modeConfigId;
    private string? _permissionConfigId;
    private string? _effortConfigId;
    private string? _fastConfigId;
    private string? _thinkingConfigId;
    private bool _hasSeparateModes;
    private AcpPermissionStrategy _permissionStrategy = AcpPermissionStrategy.ClientApproval;
    private readonly Dictionary<string, AcpSessionConfigOption> _customConfigs = new(StringComparer.OrdinalIgnoreCase);

    private AcpSessionModelState? _modelsState;
    private AcpSessionModeState? _modesState;
    private ModelProviderRecord? _resolvedProvider;
    private string? _resolvedModelPrefix;
    private IReadOnlyList<AcpSessionConfigOption> _configOptions = [];
    private IReadOnlyList<AcpAvailableCommand> _availableCommands = [];
    private string? _promptSuggestion;
    private long _contextUsed;
    private long _contextSize;
    private List<AcpWorkflowTaskMessage>? _tasks;
    private AcpComposerMessage _composer = new();

    private AcpEntryMessage? _activeAssistant;
    private Stopwatch? _activeTurnWatch;

    public HeadlessAcpConversation(
        Project project,
        ProjectItem item,
        AgentDefinition definition,
        AgentInstallation? installation,
        ISettingsStore settings,
        IAgentBackendResolver backendResolver,
        McpConfigInjector mcpInjector,
        AcpLaunchResolver launchResolver,
        IAcpSessionFactory sessionFactory,
        Func<string, bool> isAllowedAttachmentPath,
        ITeamConfigService? teamConfig = null,
        IBotService? bots = null,
        BotScheduleMcpServer? botScheduleMcp = null,
        PluginMcpServer? pluginMcp = null,
        CollabMcpServer? collabMcp = null,
        ISessionTelemetryService? telemetry = null,
        Func<Func<Project, ProjectItem, string?, string?, List<AcpSwitchableAgentMessage>>?>? switchableAgentsProvider = null)
    {
        _project = project;
        _item = item;
        _definition = definition;
        _installation = installation;
        _settings = settings;
        _backendResolver = backendResolver;
        _mcpInjector = mcpInjector;
        _launchResolver = launchResolver;
        _sessionFactory = sessionFactory;
        _switchableAgentsProvider = switchableAgentsProvider;
        _isAllowedAttachmentPath = isAllowedAttachmentPath;
        _teamConfig = teamConfig;
        _bots = bots;
        _botScheduleMcp = botScheduleMcp;
        _pluginMcp = pluginMcp;
        _collabMcp = collabMcp;
        _telemetry = telemetry;

        _title = item.Title;
        _resumeSessionId = Blank(item.AcpSessionId) ?? Blank(item.Launch?.SessionId);
        var profile = settings.Current.Agents.ProfileOf(definition.Id);
        _permissionMode = NormalizePermissionMode(item.Launch?.Permission ?? profile.Permission ?? settings.Current.Agents.DefaultPermission);
        _selectedModelId = item.Launch?.ModelPinned == true
            ? Blank(item.Launch.Model)
            : Blank(item.Launch?.Model) ?? Blank(profile.Model) ?? Blank(settings.Current.Agents.DefaultModel);
        _selectedEffortId = item.Launch?.EffortPinned == true
            ? Blank(item.Launch.Effort)
            : Blank(item.Launch?.Effort) ?? Blank(profile.Effort);
        _pendingInitialPrompt = Blank(item.Launch?.Prompt);
        _composer = BuildComposerLocked();
        _telemetry?.RegisterSession(item.Id, definition.Id, definition.Name, _selectedModelId);
    }

    public event Action? ActivityChanged;
    public event Action<string>? TitleChanged;

    public bool IsRunning
    {
        get
        {
            lock (_gate)
            {
                return !_disposed && _state is AcpStates.Connecting or AcpStates.Ready or AcpStates.Working or AcpStates.Waiting;
            }
        }
    }

    /// <summary>True only while a prompt turn is actively executing (used by cloud host idle hibernation).</summary>
    public bool IsTurnActive
    {
        get
        {
            lock (_gate)
            {
                return !_disposed && (_isTurnActive || _state is AcpStates.Working or AcpStates.Waiting);
            }
        }
    }

    public string Activity
    {
        get
        {
            lock (_gate)
            {
                return _state switch
                {
                    AcpStates.Working or AcpStates.Connecting => ItemActivities.Working,
                    AcpStates.Waiting => ItemActivities.Waiting,
                    AcpStates.Error => ItemActivities.Error,
                    _ => ItemActivities.Idle,
                };
            }
        }
    }

    public IAcpAttachment Attach(Action<AcpUpdateMessage> updated)
    {
        ArgumentNullException.ThrowIfNull(updated);

        AcpSnapshotMessage snapshot;
        var shouldStart = false;
        lock (_gate)
        {
            if (_disposed)
            {
                throw new RemoteException(RemoteMethods.NotFound, $"Conversation closed: {_item.Id}");
            }

            _subscribers.Add(updated);
            if (_session is null && _connectTask is null && _state == AcpStates.Connecting)
            {
                shouldStart = true;
            }
            snapshot = BuildSnapshotLocked();
        }

        if (shouldStart)
        {
            EnsureConnectStarted();
        }

        return new Subscription(this, updated, snapshot);
    }

    public AcpHistoryMessage ReadHistory(AcpHistoryRequestMessage request)
    {
        var limit = Math.Clamp(request.Limit <= 0 ? AcpLimits.SnapshotEntries : request.Limit, 1, AcpLimits.SnapshotEntries);
        lock (_gate)
        {
            var endIndex = _entries.Count;
            if (!string.IsNullOrWhiteSpace(request.BeforeId))
            {
                var found = _entries.FindIndex(e => string.Equals(e.Id, request.BeforeId, StringComparison.Ordinal));
                endIndex = found >= 0 ? found : 0;
            }

            var startIndex = Math.Max(0, endIndex - limit);
            var slice = new List<AcpEntryMessage>(endIndex - startIndex);
            for (var i = startIndex; i < endIndex; i++)
            {
                slice.Add(CloneEntry(_entries[i]));
            }

            return new AcpHistoryMessage
            {
                ItemId = _item.Id,
                Entries = slice,
                HasEarlier = startIndex > 0,
            };
        }
    }

    public Task EnqueuePromptAsync(AcpPromptMessage prompt, string? agentText = null)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        var text = prompt.Text ?? "";
        List<string>? attachments = prompt.Attachments is { Count: > 0 } list ? [.. list] : null;
        if (string.IsNullOrWhiteSpace(text) && attachments is null)
        {
            return Task.CompletedTask;
        }

        var queuedItem = new QueuedPromptItem(
            Id: $"q{Interlocked.Increment(ref _queueSeq)}",
            Text: text,
            Attachments: attachments,
            AgentText: agentText);

        var needsConnect = false;
        var cancelActive = false;
        AcpUpdateMessage? queueUpdate = null;

        lock (_gate)
        {
            if (_disposed)
            {
                throw new RemoteException(RemoteMethods.NotFound, $"Conversation closed: {_item.Id}");
            }

            if (prompt.Immediate && _isTurnActive)
            {
                _queuedPrompts.Insert(0, queuedItem);
                cancelActive = true;
            }
            else
            {
                _queuedPrompts.Add(queuedItem);
            }

            AcpComposerMessage? clearedComposer = null;
            if (_promptSuggestion is not null)
            {
                _promptSuggestion = null;
                _composer = BuildComposerLocked();
                clearedComposer = CloneComposer(_composer);
            }

            queueUpdate = new AcpUpdateMessage
            {
                ItemId = _item.Id,
                QueuedCount = _queuedPrompts.Count,
                QueuedPrompts = BuildQueuedPromptsLocked(),
                Composer = clearedComposer,
            };

            if (_session is null or { IsConnected: false } && _connectTask is null)
            {
                needsConnect = true;
            }
        }

        Broadcast(queueUpdate);

        if (cancelActive)
        {
            _ = CancelTurnAsync();
        }

        if (needsConnect)
        {
            EnsureConnectStarted();
        }
        else
        {
            EnsurePumpStarted();
        }

        return Task.CompletedTask;
    }

    public async Task CancelTurnAsync()
    {
        IAcpSession? session;
        CancellationTokenSource? turnCts;
        lock (_gate)
        {
            if (!_isTurnActive)
            {
                return;
            }

            _manualStopRequested = true;
            session = _session;
            turnCts = _activeTurnCts;
        }

        if (session is { IsConnected: true })
        {
            try { await session.CancelAsync().ConfigureAwait(false); } catch { }
        }

        try { turnCts?.Cancel(); } catch { }
    }

    public Task RespondAsync(AcpRespondMessage answer)
    {
        ArgumentNullException.ThrowIfNull(answer);
        if (string.IsNullOrWhiteSpace(answer.EntryId))
        {
            return Task.CompletedTask;
        }

        PendingPermission? permission = null;
        PendingQuestion? question = null;
        AcpUpdateMessage? update = null;
        var activityChanged = false;

        lock (_gate)
        {
            if (_pendingPermissions.Remove(answer.EntryId, out permission))
            {
                var option = permission.Request.Options.FirstOrDefault(o =>
                    string.Equals(o.OptionId, answer.OptionId, StringComparison.Ordinal));
                var summary = option?.Name
                    ?? (string.IsNullOrWhiteSpace(answer.OptionId) ? "Cancelled" : answer.OptionId);

                if (permission.Entry.Permission is not null)
                {
                    permission.Entry.Permission.IsResolved = true;
                    permission.Entry.Permission.ResolvedSummary = summary;
                }

                var nextState = ComputeInteractiveStateLocked();
                var stateChanged = !string.Equals(_state, nextState, StringComparison.Ordinal);
                _state = nextState;
                activityChanged = stateChanged;
                update = new AcpUpdateMessage
                {
                    ItemId = _item.Id,
                    Upserts = [CloneEntry(permission.Entry)],
                    State = stateChanged ? nextState : null,
                };
            }
            else if (_pendingQuestions.Remove(answer.EntryId, out question))
            {
                var mergedAnswers = MergeQuestionAnswers(question.Request, answer);
                if (question.Entry.Question is not null)
                {
                    question.Entry.Question.IsResolved = true;
                    question.Entry.Question.ResolvedSummary = mergedAnswers.Count > 0 ? "Submitted" : "Cancelled";
                }

                var nextState = ComputeInteractiveStateLocked();
                var stateChanged = !string.Equals(_state, nextState, StringComparison.Ordinal);
                _state = nextState;
                activityChanged = stateChanged;
                update = new AcpUpdateMessage
                {
                    ItemId = _item.Id,
                    Upserts = [CloneEntry(question.Entry)],
                    State = stateChanged ? nextState : null,
                };
                question.ResolvedPayload = mergedAnswers.Count > 0
                    ? new AcpFormElicitationResponse(AcpElicitationAction.Accept, mergedAnswers)
                    : new AcpFormElicitationResponse(AcpElicitationAction.Cancel);
            }
        }

        if (permission is not null)
        {
            permission.Tcs.TrySetResult(Blank(answer.OptionId));
            PermissionApprovalCleared?.Invoke(permission.Approval.ApprovalId);
        }
        else
        {
            question?.Tcs.TrySetResult(question.ResolvedPayload ?? new AcpFormElicitationResponse(AcpElicitationAction.Cancel));
        }

        if (update is not null)
        {
            Broadcast(update);
        }
        if (activityChanged)
        {
            ActivityChanged?.Invoke();
        }

        return Task.CompletedTask;
    }

    public async Task SetOptionAsync(AcpSetOptionMessage option)
    {
        ArgumentNullException.ThrowIfNull(option);

        IAcpSession? session;
        string kind;
        string? modelConfigId;
        string? modeConfigId;
        string? permissionConfigId;
        string? effortConfigId;
        string? fastConfigId;
        string? thinkingConfigId;
        bool hasSeparateModes;
        AcpPermissionStrategy permissionStrategy;
        AcpSessionConfigOption? customConfig = null;

        lock (_gate)
        {
            session = _session;
            kind = option.Kind;
            modelConfigId = _modelConfigId;
            modeConfigId = _modeConfigId;
            permissionConfigId = _permissionConfigId;
            effortConfigId = _effortConfigId;
            fastConfigId = _fastConfigId;
            thinkingConfigId = _thinkingConfigId;
            hasSeparateModes = _hasSeparateModes;
            permissionStrategy = _permissionStrategy;

            if (string.Equals(kind, AcpOptionKinds.Mode, StringComparison.OrdinalIgnoreCase) && !hasSeparateModes)
            {
                kind = AcpOptionKinds.Permission;
            }

            if (string.Equals(kind, AcpOptionKinds.Custom, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(option.ConfigId))
            {
                _customConfigs.TryGetValue(option.ConfigId, out customConfig);
            }
        }

        switch (kind.ToLowerInvariant())
        {
            case AcpOptionKinds.Model:
                lock (_gate) { _selectedModelId = Blank(option.Value); }
                if (session is { IsConnected: true } && !string.IsNullOrWhiteSpace(option.Value))
                {
                    if (!string.IsNullOrWhiteSpace(modelConfigId))
                    {
                        await session.SetConfigOptionAsync(modelConfigId, option.Value, _lifecycleCts.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        await session.SetModelAsync(option.Value, _lifecycleCts.Token).ConfigureAwait(false);
                    }
                }
                break;

            case AcpOptionKinds.Mode:
                lock (_gate) { _selectedModeId = Blank(option.Value); }
                if (session is { IsConnected: true } && !string.IsNullOrWhiteSpace(option.Value))
                {
                    if (!string.IsNullOrWhiteSpace(modeConfigId))
                    {
                        await session.SetConfigOptionAsync(modeConfigId, option.Value, _lifecycleCts.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        await session.SetModeAsync(option.Value, _lifecycleCts.Token).ConfigureAwait(false);
                    }
                }
                break;

            case AcpOptionKinds.Permission:
                var normalized = NormalizePermissionMode(option.Value);
                lock (_gate) { _permissionMode = normalized; }
                if (session is { IsConnected: true } && permissionStrategy == AcpPermissionStrategy.AgentMode)
                {
                    await ApplyAgentModePermissionAsync(session, normalized, permissionConfigId, _lifecycleCts.Token).ConfigureAwait(false);
                }
                break;

            case AcpOptionKinds.Effort:
                lock (_gate) { _selectedEffortId = Blank(option.Value); }
                if (session is { IsConnected: true } && !string.IsNullOrWhiteSpace(effortConfigId) && !string.IsNullOrWhiteSpace(option.Value))
                {
                    await session.SetConfigOptionAsync(effortConfigId, option.Value, _lifecycleCts.Token).ConfigureAwait(false);
                }
                break;

            case AcpOptionKinds.Fast:
                var fastVal = ParseBool(option.Value);
                lock (_gate) { _fastMode = fastVal; }
                if (session is { IsConnected: true } && !string.IsNullOrWhiteSpace(fastConfigId))
                {
                    await session.SetBooleanConfigOptionAsync(fastConfigId, fastVal, _lifecycleCts.Token).ConfigureAwait(false);
                }
                break;

            case AcpOptionKinds.Thinking:
                var thinkingVal = ParseBool(option.Value);
                lock (_gate) { _thinkingEnabled = thinkingVal; }
                if (session is { IsConnected: true } && !string.IsNullOrWhiteSpace(thinkingConfigId))
                {
                    await session.SetBooleanConfigOptionAsync(thinkingConfigId, thinkingVal, _lifecycleCts.Token).ConfigureAwait(false);
                }
                break;

            case AcpOptionKinds.Custom:
                if (session is { IsConnected: true } && !string.IsNullOrWhiteSpace(option.ConfigId))
                {
                    if (string.Equals(customConfig?.Type, "boolean", StringComparison.OrdinalIgnoreCase))
                    {
                        await session.SetBooleanConfigOptionAsync(option.ConfigId, ParseBool(option.Value), _lifecycleCts.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        await session.SetConfigOptionAsync(option.ConfigId, option.Value, _lifecycleCts.Token).ConfigureAwait(false);
                    }
                }
                break;
        }

        BroadcastComposerUpdate();
    }

    public Task ManageQueueAsync(AcpQueueActionMessage action)
    {
        ArgumentNullException.ThrowIfNull(action);

        var cancelActive = false;
        AcpUpdateMessage? update = null;

        lock (_gate)
        {
            switch (action.Action)
            {
                case AcpQueueActions.Clear:
                    if (_queuedPrompts.Count > 0)
                    {
                        _queuedPrompts.Clear();
                        update = BuildQueueUpdateLocked();
                    }
                    break;

                case AcpQueueActions.Remove:
                    if (!string.IsNullOrWhiteSpace(action.PromptId)
                        && _queuedPrompts.RemoveAll(q => string.Equals(q.Id, action.PromptId, StringComparison.Ordinal)) > 0)
                    {
                        update = BuildQueueUpdateLocked();
                    }
                    break;

                case AcpQueueActions.MoveUp:
                    if (!string.IsNullOrWhiteSpace(action.PromptId))
                    {
                        var idx = _queuedPrompts.FindIndex(q => string.Equals(q.Id, action.PromptId, StringComparison.Ordinal));
                        if (idx > 0)
                        {
                            (_queuedPrompts[idx - 1], _queuedPrompts[idx]) = (_queuedPrompts[idx], _queuedPrompts[idx - 1]);
                            update = BuildQueueUpdateLocked();
                        }
                    }
                    break;

                case AcpQueueActions.MoveDown:
                    if (!string.IsNullOrWhiteSpace(action.PromptId))
                    {
                        var idx = _queuedPrompts.FindIndex(q => string.Equals(q.Id, action.PromptId, StringComparison.Ordinal));
                        if (idx >= 0 && idx < _queuedPrompts.Count - 1)
                        {
                            (_queuedPrompts[idx], _queuedPrompts[idx + 1]) = (_queuedPrompts[idx + 1], _queuedPrompts[idx]);
                            update = BuildQueueUpdateLocked();
                        }
                    }
                    break;

                case AcpQueueActions.SendNow:
                    if (!string.IsNullOrWhiteSpace(action.PromptId))
                    {
                        var idx = _queuedPrompts.FindIndex(q => string.Equals(q.Id, action.PromptId, StringComparison.Ordinal));
                        if (idx > 0)
                        {
                            var chosen = _queuedPrompts[idx];
                            _queuedPrompts.RemoveAt(idx);
                            _queuedPrompts.Insert(0, chosen);
                            update = BuildQueueUpdateLocked();
                        }
                        if (idx >= 0 && _isTurnActive)
                        {
                            cancelActive = true;
                        }
                    }
                    break;
            }
        }

        if (update is not null)
        {
            Broadcast(update);
        }

        if (cancelActive)
        {
            _ = CancelTurnAsync();
        }
        else
        {
            EnsurePumpStarted();
        }

        return Task.CompletedTask;
    }

    public IReadOnlyList<PendingApprovalMessage> GetPendingApprovals()
    {
        lock (_gate)
        {
            if (_pendingPermissions.Count == 0)
            {
                return [];
            }

            var list = new List<PendingApprovalMessage>(_pendingPermissions.Count);
            foreach (var (entryId, pending) in _pendingPermissions)
            {
                var kind = pending.Request.IsPlanApproval ? "plan" : "permission";
                var title = pending.Entry.Permission?.Title ?? pending.Request.ToolCall.Title ?? _definition.Name;
                var detail = pending.Entry.Permission?.Detail;
                var warning = pending.Entry.Permission?.Warning;
                list.Add(new PendingApprovalMessage
                {
                    ItemId = _item.Id,
                    ProjectId = _project.Id,
                    ProjectName = _project.Name,
                    SessionTitle = _title,
                    AgentId = _definition.Id,
                    EntryId = entryId,
                    Kind = kind,
                    Title = title,
                    Detail = detail,
                    Warning = warning,
                    Risk = ApprovalProtocolMetadata.ClassifyRisk(title, detail, warning, kind),
                    Summary = ApprovalProtocolMetadata.BuildSummary(title, detail, kind),
                    CreatedAtMs = pending.CreatedAtMs,
                    Options = [.. (pending.Entry.Permission?.Options ?? []).Select(CloneOption)],
                });
            }
            return list;
        }
    }

    public async ValueTask DisposeAsync()
    {
        IAcpSession? session;
        List<PendingPermission> permissions;
        List<PendingQuestion> questions;

        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            session = _session;
            _session = null;
            _subscribers.Clear();
            permissions = [.. _pendingPermissions.Values];
            _pendingPermissions.Clear();
            questions = [.. _pendingQuestions.Values];
            _pendingQuestions.Clear();
        }

        foreach (var p in permissions)
        {
            p.Tcs.TrySetResult(null);
            PermissionApprovalCleared?.Invoke(p.Approval.ApprovalId);
        }
        foreach (var q in questions)
        {
            q.Tcs.TrySetResult(new AcpFormElicitationResponse(AcpElicitationAction.Cancel));
        }

        try { _lifecycleCts.Cancel(); } catch { }

        if (session is not null)
        {
            session.EventReceived -= OnRuntimeEvent;
            try { await session.DisposeAsync().ConfigureAwait(false); } catch { }
        }

        DisposeSessionMcpLeases();
        _telemetry?.Remove(_item.Id);
        _lifecycleCts.Dispose();
    }

    private void EnsureConnectStarted()
    {
        AcpComposerMessage? clearedComposer = null;
        lock (_gate)
        {
            if (_disposed || _connectTask is not null)
            {
                return;
            }
            if (_promptSuggestion is not null)
            {
                _promptSuggestion = null;
                _composer = BuildComposerLocked();
                clearedComposer = CloneComposer(_composer);
            }
            _state = AcpStates.Connecting;
            _statusDetail = $"Starting {_definition.Name}...";
            _errorText = null;
            _connectTask = Task.Run(ConnectCoreAsync);
        }

        Broadcast(new AcpUpdateMessage
        {
            ItemId = _item.Id,
            State = AcpStates.Connecting,
            StatusDetail = $"Starting {_definition.Name}...",
            ErrorText = "",
            Composer = clearedComposer,
        });
        ActivityChanged?.Invoke();
    }

    private async Task ConnectCoreAsync()
    {
        IAcpSession? createdSession = null;
        try
        {
            var ct = _lifecycleCts.Token;
            var agentSettings = _settings.Current.Agents;
            var profile = agentSettings.ProfileOf(_definition.Id);

            string permissionMode;
            string? initialModel;
            string? initialEffort;
            string? resumeSessionId;
            lock (_gate)
            {
                permissionMode = _permissionMode;
                initialModel = _selectedModelId;
                initialEffort = _selectedEffortId;
                resumeSessionId = _resumeSessionId;
            }

            var backend = await _backendResolver.ResolveAsync(
                _definition,
                profile,
                _project,
                _item.Launch,
                ct,
                defaultModel: agentSettings.DefaultModel).ConfigureAwait(false);

            var resolvedModel = !string.IsNullOrWhiteSpace(initialModel) && !string.IsNullOrWhiteSpace(backend.ModelPrefix)
                && !initialModel.StartsWith(backend.ModelPrefix, StringComparison.OrdinalIgnoreCase)
                ? backend.ModelPrefix + initialModel
                : initialModel;

            var workingDirectory = AgentLaunchPaths.EffectiveWorkingDirectory(_project, _item);
            DisposeSessionMcpLeases();
            var (mcpServers, pluginEnv) = await BuildMcpServersAsync(agentSettings, _definition.Id, workingDirectory, ct).ConfigureAwait(false);

            IReadOnlyDictionary<string, string>? mergedLaunchEnv = _item.Launch?.Env;
            if (pluginEnv is { Count: > 0 })
            {
                var combined = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var (k, v) in pluginEnv) combined[k] = v;
                if (_item.Launch?.Env is { Count: > 0 } existing)
                {
                    foreach (var (k, v) in existing) combined[k] = v;
                }
                mergedLaunchEnv = combined;
            }

            var plan = await _launchResolver.ResolveAsync(
                _definition,
                _installation,
                agentSettings,
                workingDirectory,
                permissionMode,
                accountEnv: backend.Environment,
                launchEnv: mergedLaunchEnv,
                unsetEnv: backend.UnsetEnvironment,
                cancellationToken: ct,
                onProgress: status => UpdateStatusDetail(status),
                initialModelId: resolvedModel,
                initialEffortId: initialEffort,
                extraArgs: backend.ExtraArgs).ConfigureAwait(false);

            var callbacks = new AcpSessionCallbacks
            {
                EnableClientFileSystem = true,
                EnableClientTerminal = true,
                EnablePromptSuggestions = agentSettings.IsPromptSuggestionsEnabled(_definition.Id),
                AllowedFileSystemRoots = string.Equals(workingDirectory, _project.Path, StringComparison.Ordinal)
                    ? [_project.Path]
                    : [_project.Path, workingDirectory],
                McpServers = mcpServers,
                GetActivePermissionMode = () =>
                {
                    lock (_gate) { return _permissionMode; }
                },
                OnPermissionRequest = HandlePermissionRequestAsync,
                OnQuestionRequest = HandleQuestionRequestAsync,
                OnFormElicitationRequest = HandleFormElicitationRequestAsync,
            };

            createdSession = _sessionFactory.Create(plan, callbacks);
            createdSession.EventReceived += OnRuntimeEvent;

            UpdateStatusDetail($"Connecting to {_definition.Name}...");
            var started = await createdSession.StartAsync(
                workingDirectory,
                resumeSessionId: resumeSessionId,
                cancellationToken: ct).ConfigureAwait(false);

            var launchedWithFullArgs = string.Equals(permissionMode, PermissionModes.Full, StringComparison.OrdinalIgnoreCase)
                && _definition.Acp?.FullAccessArgs is { Count: > 0 };

            lock (_gate)
            {
                if (_disposed)
                {
                    throw new OperationCanceledException();
                }

                _session = createdSession;
                _permissionStrategy = plan.PermissionStrategy;
                _resumeSessionId = Blank(started.SessionId) ?? _resumeSessionId;
                var gen = Interlocked.Increment(ref _sessionGeneration);
                _launchedEvidence = new CollabLaunchEvidence(
                    AccountDirectory: null,
                    WorkingDirectory: workingDirectory,
                    AccountId: _item.Launch?.AccountId,
                    BackendRef: backend.BackendRef,
                    Generation: gen,
                    RuntimeSessionId: _resumeSessionId);
                _modelsState = started.Models ?? createdSession.Models;
                _modesState = started.Modes ?? createdSession.Modes;
                _resolvedProvider = backend.Provider;
                _resolvedModelPrefix = backend.ModelPrefix;
                _configOptions = started.ConfigOptions.Count > 0 ? started.ConfigOptions : createdSession.ConfigOptions;
                _availableCommands = createdSession.AvailableCommands;
                _composer = BuildComposerLocked();
            }

            if (!string.IsNullOrWhiteSpace(_resumeSessionId))
            {
                _item.AcpSessionId = _resumeSessionId;
                _bots?.SetChatSessionId(_item.Id, _resumeSessionId, isAcp: true);
            }

            // Apply initial AgentMode permission before declaring Ready (matching Desktop startup semantics).
            if (plan.PermissionStrategy == AcpPermissionStrategy.AgentMode && !launchedWithFullArgs)
            {
                string? permConfigId;
                lock (_gate) { permConfigId = _permissionConfigId; }
                try
                {
                    await ApplyAgentModePermissionAsync(createdSession, permissionMode, permConfigId, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    // Non-fatal: keep connecting with server's default mode if rejected.
                }
            }

            // Apply initial model override when the runtime supports it and differs from the session default.
            if (!string.IsNullOrWhiteSpace(resolvedModel))
            {
                string? currentModel;
                string? modelConfigId;
                lock (_gate)
                {
                    currentModel = _composer.Model;
                    modelConfigId = _modelConfigId;
                }
                if (!string.Equals(currentModel, resolvedModel, StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        if (!string.IsNullOrWhiteSpace(modelConfigId))
                        {
                            await createdSession.SetConfigOptionAsync(modelConfigId, resolvedModel, ct).ConfigureAwait(false);
                        }
                        else
                        {
                            await createdSession.SetModelAsync(resolvedModel, ct).ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch
                    {
                        // Non-fatal if the agent rejects or ignores the initial model choice.
                    }
                }
            }

            AcpComposerMessage readyComposer;
            string? initialPrompt;
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _modelsState = createdSession.Models ?? _modelsState;
                _modesState = createdSession.Modes ?? _modesState;
                if (createdSession.ConfigOptions.Count > 0) _configOptions = createdSession.ConfigOptions;
                if (createdSession.AvailableCommands.Count > 0) _availableCommands = createdSession.AvailableCommands;
                _composer = BuildComposerLocked();
                readyComposer = CloneComposer(_composer);

                _state = ComputeInteractiveStateLocked();
                _statusDetail = null;
                _errorText = null;
                _connectTask = null;

                initialPrompt = _pendingInitialPrompt;
                _pendingInitialPrompt = null;
                if (!string.IsNullOrWhiteSpace(initialPrompt))
                {
                    _queuedPrompts.Insert(0, new QueuedPromptItem($"q{Interlocked.Increment(ref _queueSeq)}", initialPrompt, null));
                }
            }

            Broadcast(new AcpUpdateMessage
            {
                ItemId = _item.Id,
                State = AcpStates.Ready,
                StatusDetail = "",
                ErrorText = "",
                Composer = readyComposer,
                QueuedCount = GetQueuedCount(),
                QueuedPrompts = GetQueuedPromptsSnapshot(),
            });
            ActivityChanged?.Invoke();

            EnsurePumpStarted();
        }
        catch (AcpAuthRequiredException authEx)
        {
            if (createdSession is not null)
            {
                createdSession.EventReceived -= OnRuntimeEvent;
                try { await createdSession.DisposeAsync().ConfigureAwait(false); } catch { }
            }

            var methods = authEx.AuthMethods.Count > 0
                ? $" ({string.Join(", ", authEx.AuthMethods.Select(static m => string.IsNullOrWhiteSpace(m.Name) ? m.Id : m.Name))})"
                : "";
            var message = $"{_definition.Name} requires authentication on the host{methods}. Please sign in on the server and try again.";
            SetConnectError(message);
        }
        catch (OperationCanceledException) when (_lifecycleCts.IsCancellationRequested)
        {
            if (createdSession is not null)
            {
                createdSession.EventReceived -= OnRuntimeEvent;
                try { await createdSession.DisposeAsync().ConfigureAwait(false); } catch { }
            }
            lock (_gate) { _connectTask = null; }
        }
        catch (Exception ex)
        {
            if (createdSession is not null)
            {
                createdSession.EventReceived -= OnRuntimeEvent;
                try { await createdSession.DisposeAsync().ConfigureAwait(false); } catch { }
            }
            SetConnectError(ex.Message);
        }
    }

    private void SetConnectError(string message)
    {
        List<QueuedPromptItem> dropped;
        lock (_gate)
        {
            _connectTask = null;
            if (_disposed) return;
            _session = null;
            _state = AcpStates.Error;
            _statusDetail = null;
            _errorText = message;
            dropped = [.. _queuedPrompts];
            _queuedPrompts.Clear();
        }

        for (var i = 0; i < dropped.Count; i++)
        {
            if (dropped[i].OperationId is { Length: > 0 } opId)
            {
                TurnFinished?.Invoke(_item.Id, opId, null, false, message);
            }
        }

        Broadcast(new AcpUpdateMessage
        {
            ItemId = _item.Id,
            State = AcpStates.Error,
            StatusDetail = "",
            ErrorText = message,
            QueuedCount = 0,
            QueuedPrompts = [],
        });
        ActivityChanged?.Invoke();
    }

    private void EnsurePumpStarted()
    {
        lock (_gate)
        {
            if (_disposed || _pumpTask is not null || _queuedPrompts.Count == 0 || _session is not { IsConnected: true })
            {
                return;
            }
            _pumpTask = Task.Run(RunPumpAsync);
        }
    }

    private async Task RunPumpAsync()
    {
        try
        {
            while (true)
            {
                QueuedPromptItem next;
                IAcpSession session;
                AcpUpdateMessage queueUpdate;

                lock (_gate)
                {
                    if (_disposed || _queuedPrompts.Count == 0 || _session is not { IsConnected: true })
                    {
                        _pumpTask = null;
                        return;
                    }

                    next = _queuedPrompts[0];
                    _queuedPrompts.RemoveAt(0);
                    session = _session;
                    _isTurnActive = true;
                    _manualStopRequested = false;
                    queueUpdate = BuildQueueUpdateLocked();
                }

                Broadcast(queueUpdate);
                await ExecuteTurnAsync(session, next).ConfigureAwait(false);
            }
        }
        catch
        {
            lock (_gate)
            {
                _isTurnActive = false;
                _pumpTask = null;
            }
        }
    }

    private async Task ExecuteTurnAsync(IAcpSession session, QueuedPromptItem prompt)
    {
        var attachments = BuildPromptAttachments(prompt.Attachments);
        var attachmentNames = attachments.Count > 0 ? attachments.Select(static a => a.DisplayName).ToList() : null;

        AcpEntryMessage userEntry;
        AcpEntryMessage assistantEntry;
        AcpUpdateMessage? startUpdate = null;
        string? afterUserId;
        string? previousPermission = null;
        string? selectedModel;
        using var turnCts = CancellationTokenSource.CreateLinkedTokenSource(_lifecycleCts.Token);

        lock (_gate)
        {
            _activeTurnCts = turnCts;
            _activePrompt = prompt;
            _activeTurnWatch = Stopwatch.StartNew();
            _lastTurnStreamTickMs = 0;
            selectedModel = _selectedModelId;
            if (!string.IsNullOrWhiteSpace(prompt.PermissionOverride))
            {
                previousPermission = _permissionMode;
                _permissionMode = NormalizePermissionMode(prompt.PermissionOverride);
            }

            afterUserId = _entries.Count > 0 ? _entries[^1].Id : null;
            userEntry = new AcpEntryMessage
            {
                Id = NextEntryIdLocked(),
                Kind = AcpEntryKinds.User,
                AfterId = afterUserId,
                Text = TruncateText(prompt.Text, AcpLimits.TextChars),
                Attachments = attachmentNames,
            };
            AppendEntryLocked(userEntry);

            assistantEntry = new AcpEntryMessage
            {
                Id = NextEntryIdLocked(),
                Kind = AcpEntryKinds.Assistant,
                AfterId = userEntry.Id,
                IsStreaming = true,
                AgentId = _definition.Id,
                AgentName = _definition.Name,
                Blocks = [],
            };
            AppendEntryLocked(assistantEntry);
            _activeAssistant = assistantEntry;
            _state = AcpStates.Working;
            _statusDetail = null;
            _errorText = null;

            AcpComposerMessage? clearedComposer = null;
            if (_promptSuggestion is not null)
            {
                _promptSuggestion = null;
                _composer = BuildComposerLocked();
                clearedComposer = CloneComposer(_composer);
            }

            if (_subscribers.Count > 0)
            {
                startUpdate = new AcpUpdateMessage
                {
                    ItemId = _item.Id,
                    Upserts = [CloneEntry(userEntry), CloneEntry(assistantEntry)],
                    State = AcpStates.Working,
                    StatusDetail = "",
                    ErrorText = "",
                    Composer = clearedComposer,
                };
            }
        }

        if (startUpdate is not null) Broadcast(startUpdate);
        _telemetry?.RecordTurnStart(_item.Id, _definition.Id, _definition.Name, selectedModel);
        TurnStarted?.Invoke(_item.Id, prompt.OperationId);
        ActivityChanged?.Invoke();

        string? stopReason = null;
        string? stopKind = null;
        string? errorText = null;
        var transportLost = false;
        AcpUsage? turnUsage = null;

        try
        {
            var result = await session.PromptAsync(prompt.AgentText ?? prompt.Text, attachments.Count > 0 ? attachments : null, turnCts.Token).ConfigureAwait(false);
            stopReason = Blank(result.StopReason);
            stopKind = ClassifyStopKind(stopReason, _manualStopRequested);
            turnUsage = result.Usage;
        }
        catch (OperationCanceledException)
        {
            stopReason = "cancelled";
            stopKind = _manualStopRequested ? AcpStopKinds.ManualStop : AcpStopKinds.Cancelled;
        }
        catch (Exception ex)
        {
            errorText = ex.Message;
            transportLost = !session.IsConnected || ex is AcpConnectionClosedException;
            stopKind = transportLost ? AcpStopKinds.TransportLost : AcpStopKinds.Error;
        }

        AcpEntryMessage? finishedSnapshot = null;
        string nextState;
        string? finalMarkdown;
        double elapsedSeconds;
        var wasCancelled = string.Equals(stopKind, AcpStopKinds.ManualStop, StringComparison.Ordinal)
            || string.Equals(stopKind, AcpStopKinds.Cancelled, StringComparison.Ordinal);

        lock (_gate)
        {
            _activeTurnCts = null;
            _activePrompt = null;
            _isTurnActive = false;
            if (previousPermission is not null)
            {
                _permissionMode = previousPermission;
            }

            var elapsed = _activeTurnWatch?.Elapsed ?? TimeSpan.Zero;
            elapsedSeconds = elapsed.TotalSeconds;
            _activeTurnWatch = null;

            assistantEntry.IsStreaming = false;
            assistantEntry.Duration = FormatDuration(elapsed);
            if (!string.IsNullOrWhiteSpace(stopReason) && !string.Equals(stopReason, "end_turn", StringComparison.OrdinalIgnoreCase))
            {
                assistantEntry.StopReason = stopReason;
            }
            assistantEntry.StopKind = stopKind;
            if (!string.IsNullOrWhiteSpace(errorText))
            {
                assistantEntry.ErrorText = errorText;
            }

            if (assistantEntry.Blocks is { Count: > 0 })
            {
                foreach (var b in assistantEntry.Blocks)
                {
                    b.IsStreaming = false;
                }
            }

            _activeAssistant = null;
            finalMarkdown = ExtractFinalMarkdown(assistantEntry);
            if (_subscribers.Count > 0)
            {
                finishedSnapshot = CloneEntry(assistantEntry);
            }

            if (transportLost || _session is not { IsConnected: true })
            {
                _state = AcpStates.Error;
                _errorText = errorText ?? _errorText ?? "Agent connection closed.";
            }
            else
            {
                _state = ComputeInteractiveStateLocked();
            }
            nextState = _state;
        }

        if (finishedSnapshot is not null)
        {
            Broadcast(new AcpUpdateMessage
            {
                ItemId = _item.Id,
                Upserts = [finishedSnapshot],
                State = nextState,
                ErrorText = nextState == AcpStates.Error ? (_errorText ?? "") : null,
            });
        }
        if (wasCancelled)
        {
            _telemetry?.RecordTurnCancelled(_item.Id);
        }
        else
        {
            _telemetry?.RecordTurnComplete(_item.Id, _definition.Id, _definition.Name, selectedModel, turnUsage, elapsedSeconds);
        }
        TurnFinished?.Invoke(_item.Id, prompt.OperationId, finalMarkdown, wasCancelled, errorText);
        ActivityChanged?.Invoke();
    }

    private bool IsChildSession(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return false;
        string? root;
        lock (_gate)
        {
            root = _session?.SessionId ?? _item.AcpSessionId;
        }
        return !string.IsNullOrWhiteSpace(root) && !string.Equals(sessionId, root, StringComparison.Ordinal);
    }

    private void OnRuntimeEvent(AcpRuntimeEvent evt)
    {
        if (evt is AcpSubagentUpdatedEvent or AcpSessionMessageEvent)
        {
            return;
        }
        if (IsChildSession(evt.SessionId))
        {
            return;
        }
        switch (evt)
        {
            case AcpReplayResetEvent:
                HandleReplayReset();
                break;

            case AcpUserMessageEvent userMsg when !string.IsNullOrEmpty(userMsg.Text):
                HandleReplayedUserMessage(userMsg.Text);
                break;

            case AcpTextDeltaEvent textDelta when !string.IsNullOrEmpty(textDelta.Text):
                HandleTextDelta(textDelta);
                break;

            case AcpImageEvent imgEvent:
                HandleImageEvent(imgEvent);
                break;

            case AcpToolCallEvent toolEvent:
                HandleToolCallEvent(toolEvent);
                break;

            case AcpPlanEvent planEvent:
                HandlePlanEvent(planEvent);
                break;

            case AcpPlanRemovedEvent:
                HandlePlanRemoved();
                break;

            case AcpCommandsUpdatedEvent cmds:
                lock (_gate)
                {
                    _availableCommands = cmds.Commands;
                    _composer = BuildComposerLocked();
                }
                BroadcastComposerUpdate();
                break;

            case AcpModesUpdatedEvent modes:
                lock (_gate)
                {
                    _modesState = modes.Modes;
                    _composer = BuildComposerLocked();
                }
                BroadcastComposerUpdate();
                break;

            case AcpConfigOptionsUpdatedEvent opts:
                lock (_gate)
                {
                    _configOptions = opts.Options;
                    _composer = BuildComposerLocked();
                }
                BroadcastComposerUpdate();
                break;

            case AcpModelsUpdatedEvent models:
                lock (_gate)
                {
                    _modelsState = models.Models;
                    _composer = BuildComposerLocked();
                }
                BroadcastComposerUpdate();
                break;

            case AcpPromptSuggestionsUpdatedEvent suggestions:
                HandlePromptSuggestionsUpdated(suggestions);
                break;

            case AcpTitleUpdatedEvent titleEvt when !string.IsNullOrWhiteSpace(titleEvt.Title):
                var cleanTitle = titleEvt.Title.Trim();
                var changed = false;
                lock (_gate)
                {
                    if (!string.Equals(_title, cleanTitle, StringComparison.Ordinal))
                    {
                        _title = cleanTitle;
                        changed = true;
                    }
                }
                if (changed)
                {
                    TitleChanged?.Invoke(cleanTitle);
                }
                break;

            case AcpSessionNoticeEvent noticeEvt:
                HandleSessionNotice(noticeEvt.Notice);
                break;

            case AcpUsageEvent usageEvt:
                lock (_gate)
                {
                    _contextUsed = usageEvt.Usage.Used;
                    _contextSize = usageEvt.Usage.Size;
                }
                _telemetry?.RecordContextUsage(_item.Id, usageEvt.Usage.Used, usageEvt.Usage.Size, usageEvt.Usage.CostAmount, usageEvt.Usage.CostCurrency);
                BroadcastTelemetry();
                break;

            case AcpCompactionEvent compactionEvt:
                if (string.Equals(compactionEvt.Update.Status, "completed", StringComparison.OrdinalIgnoreCase))
                {
                    lock (_gate)
                    {
                        _contextUsed = compactionEvt.Update.PostTokens ?? 0;
                    }
                }
                break;

            case AcpClosedEvent closedEvt:
                HandleTransportClosed(closedEvt.Reason);
                break;
        }
    }

    private void HandlePromptSuggestionsUpdated(AcpPromptSuggestionsUpdatedEvent evt)
    {
        if (evt.IsReplay) return;
        var next = evt.Suggestions
            .Select(AcpProtocolParser.ValidatePromptSuggestionText)
            .FirstOrDefault(static text => !string.IsNullOrEmpty(text));
        var enabled = _settings.Current.Agents.IsPromptSuggestionsEnabled(_definition.Id);
        var changed = false;
        lock (_gate)
        {
            if (_disposed) return;
            var acceptNonEmpty = enabled
                && _queuedPrompts.Count == 0
                && _session is { IsConnected: true }
                && (!_isTurnActive || evt.AfterTurnSettled);
            if (next is not null && !acceptNonEmpty) return;
            if (string.Equals(_promptSuggestion, next, StringComparison.Ordinal)) return;
            _promptSuggestion = next;
            _composer = BuildComposerLocked();
            changed = true;
        }
        if (changed)
        {
            BroadcastComposerUpdate();
        }
    }

    private void HandleReplayReset()
    {
        List<string> removed;
        AcpComposerMessage? clearedComposer = null;
        lock (_gate)
        {
            if (_promptSuggestion is not null)
            {
                _promptSuggestion = null;
                _composer = BuildComposerLocked();
                clearedComposer = CloneComposer(_composer);
            }
            if (_entries.Count == 0 && clearedComposer is null) return;
            removed = [.. _entries.Select(static e => e.Id)];
            _entries.Clear();
            _activeAssistant = null;
        }

        Broadcast(new AcpUpdateMessage
        {
            ItemId = _item.Id,
            Removed = removed,
            Composer = clearedComposer,
        });
    }

    private void HandleSessionNotice(AcpSessionNotice notice)
    {
        var text = notice.FormatDisplayText();
        if (string.IsNullOrWhiteSpace(text)) return;

        var isError = string.Equals(notice.Severity, "error", StringComparison.OrdinalIgnoreCase);
        AcpUpdateMessage? update = null;
        lock (_gate)
        {
            if (notice.WillRetry || !isError)
            {
                _statusDetail = text;
                if (_subscribers.Count > 0)
                {
                    update = new AcpUpdateMessage
                    {
                        ItemId = _item.Id,
                        StatusDetail = text,
                    };
                }
            }
            else if (_activeAssistant is { IsStreaming: true } active)
            {
                active.ErrorText = text;
                _statusDetail = text;
                if (_subscribers.Count > 0)
                {
                    update = new AcpUpdateMessage
                    {
                        ItemId = _item.Id,
                        Upserts = [CloneEntry(active)],
                        StatusDetail = text,
                    };
                }
            }
            else
            {
                _errorText = text;
                if (_subscribers.Count > 0)
                {
                    update = new AcpUpdateMessage
                    {
                        ItemId = _item.Id,
                        ErrorText = text,
                    };
                }
            }
        }

        if (update is not null) Broadcast(update);
    }

    private void HandleReplayedUserMessage(string text)
    {
        AcpEntryMessage entry;
        lock (_gate)
        {
            var afterId = _entries.Count > 0 ? _entries[^1].Id : null;
            entry = new AcpEntryMessage
            {
                Id = NextEntryIdLocked(),
                Kind = AcpEntryKinds.User,
                AfterId = afterId,
                Text = TruncateText(text, AcpLimits.TextChars),
            };
            AppendEntryLocked(entry);
            _activeAssistant = null;
        }

        Broadcast(new AcpUpdateMessage
        {
            ItemId = _item.Id,
            Upserts = [CloneEntry(entry)],
        });
    }

    private void HandleTextDelta(AcpTextDeltaEvent evt)
    {
        var isReasoning = string.Equals(evt.Channel, "reasoning", StringComparison.OrdinalIgnoreCase);
        var blockKind = isReasoning ? AcpBlockKinds.Thought : AcpBlockKinds.Markdown;

        AcpUpdateMessage? update = null;
        string? streamPreview = null;
        string? activeOpId = null;
        var hasTurnStreamingListener = !isReasoning && TurnStreaming is not null;

        lock (_gate)
        {
            var entry = EnsureAssistantEntryLocked(out var createdEntry);

            if (isReasoning)
            {
                entry.Thought = AppendBounded(entry.Thought, evt.Text, AcpLimits.TextChars);
            }
            else
            {
                entry.Text = AppendBounded(entry.Text, evt.Text, AcpLimits.TextChars);
            }

            entry.Blocks ??= [];
            AcpBlockMessage block;
            string? afterBlockId = null;
            if (entry.Blocks.Count > 0 && string.Equals(entry.Blocks[^1].Kind, blockKind, StringComparison.Ordinal))
            {
                block = entry.Blocks[^1];
                block.Text = AppendBounded(block.Text, evt.Text, AcpLimits.TextChars);
                block.IsStreaming = entry.IsStreaming;
            }
            else
            {
                if (entry.Blocks.Count > 0)
                {
                    entry.Blocks[^1].IsStreaming = false;
                    afterBlockId = entry.Blocks[^1].Id;
                }
                block = new AcpBlockMessage
                {
                    Id = NextBlockIdLocked(),
                    Kind = blockKind,
                    Text = TruncateText(evt.Text, AcpLimits.TextChars),
                    IsStreaming = entry.IsStreaming,
                };
                entry.Blocks.Add(block);
            }

            if (hasTurnStreamingListener)
            {
                var nowTick = Environment.TickCount64;
                if (nowTick - _lastTurnStreamTickMs >= TurnStreamingIntervalMs)
                {
                    _lastTurnStreamTickMs = nowTick;
                    streamPreview = ExtractFinalMarkdown(entry);
                    activeOpId = _activePrompt?.OperationId;
                }
            }

            // Skip expensive deep-clone and AcpUpdateMessage allocation when no remote client is attached.
            if (_subscribers.Count > 0)
            {
                var entrySnapshot = CloneEntry(entry);
                if (createdEntry)
                {
                    update = new AcpUpdateMessage
                    {
                        ItemId = _item.Id,
                        Upserts = [entrySnapshot],
                    };
                }
                else
                {
                    update = new AcpUpdateMessage
                    {
                        ItemId = _item.Id,
                        BlockDeltas =
                        [
                            new AcpBlockDeltaMessage
                            {
                                EntryId = entry.Id,
                                BlockId = block.Id,
                                Kind = blockKind,
                                AfterBlockId = afterBlockId,
                                AppendText = evt.Text,
                                IsStreaming = block.IsStreaming,
                            },
                        ],
                        LegacyFallbackUpserts = [entrySnapshot],
                    };
                }
            }
        }

        _telemetry?.RecordStreamChunk(_item.Id, evt.Text, isReasoning);
        if (update is not null) Broadcast(update);
        if (streamPreview is not null)
        {
            TurnStreaming?.Invoke(_item.Id, activeOpId, streamPreview);
        }
    }

    private void HandleImageEvent(AcpImageEvent evt)
    {
        AcpEntryMessage snapshot;
        lock (_gate)
        {
            var entry = EnsureAssistantEntryLocked(out _);
            entry.Blocks ??= [];
            entry.Blocks.Add(new AcpBlockMessage
            {
                Id = NextBlockIdLocked(),
                Kind = AcpBlockKinds.Image,
                Image = new AcpImageMessage
                {
                    Id = NextBlockIdLocked(),
                    Status = "done",
                    AltText = evt.Image.AltText,
                    FilePath = evt.Image.FilePath,
                    Uri = evt.Image.Uri,
                },
            });
            snapshot = CloneEntry(entry);
        }

        Broadcast(new AcpUpdateMessage
        {
            ItemId = _item.Id,
            Upserts = [snapshot],
        });
    }

    private void HandleToolCallEvent(AcpToolCallEvent evt)
    {
        var toolUpdate = evt.Update;
        if (string.IsNullOrWhiteSpace(toolUpdate.ToolCallId)
            || !string.IsNullOrWhiteSpace(toolUpdate.ParentToolCallId)
            || toolUpdate.WorkflowAction is "subagent_stop" or "subagent_stop_all" or "subagent_wait"
                or "subagent_interact" or "subagent_resume" or "subagent_complete" or "subagent_list")
        {
            return;
        }

        AcpEntryMessage? snapshot = null;
        List<AcpWorkflowTaskMessage>? tasksUpdate = null;
        string? activityOpId = null;
        string? activityKind = null;
        string? activityLabel = null;

        lock (_gate)
        {
            var entry = EnsureAssistantEntryLocked(out _);
            entry.Tools ??= [];
            entry.Blocks ??= [];

            // Fold any pending assistant prose into Notes before the new tool call so v1 clients don't duplicate it.
            if (!string.IsNullOrWhiteSpace(entry.Text))
            {
                entry.Notes ??= [];
                entry.Notes.Add(new AcpWorkNoteMessage { Text = entry.Text, BeforeToolIndex = entry.Tools.Count });
                entry.Text = null;
            }

            var tool = entry.Tools.FirstOrDefault(t => string.Equals(t.Id, toolUpdate.ToolCallId, StringComparison.Ordinal));
            if (tool is null)
            {
                tool = new AcpToolMessage
                {
                    Id = toolUpdate.ToolCallId,
                    Title = toolUpdate.Title ?? toolUpdate.Name ?? "Tool",
                    Kind = Blank(toolUpdate.Kind) ?? "other",
                    Status = Blank(toolUpdate.Status) ?? "in_progress",
                };
                entry.Tools.Add(tool);

                if (entry.Blocks.Count > 0)
                {
                    entry.Blocks[^1].IsStreaming = false;
                }
                entry.Blocks.Add(new AcpBlockMessage
                {
                    Id = NextBlockIdLocked(),
                    Kind = AcpBlockKinds.Tool,
                    ToolId = tool.Id,
                });
            }

            if (!string.IsNullOrWhiteSpace(toolUpdate.Title)) tool.Title = toolUpdate.Title;
            else if (string.IsNullOrWhiteSpace(tool.Title) && !string.IsNullOrWhiteSpace(toolUpdate.Name)) tool.Title = toolUpdate.Name;
            if (!string.IsNullOrWhiteSpace(toolUpdate.Kind)) tool.Kind = toolUpdate.Kind;
            if (!string.IsNullOrWhiteSpace(toolUpdate.Status)) tool.Status = toolUpdate.Status;
            if (!string.IsNullOrWhiteSpace(toolUpdate.Command)) tool.Command = toolUpdate.Command;
            if (toolUpdate.ExitCode.HasValue) tool.ExitCode = toolUpdate.ExitCode;

            var path = toolUpdate.Locations.FirstOrDefault()?.Path ?? toolUpdate.Diffs.FirstOrDefault()?.Path;
            if (!string.IsNullOrWhiteSpace(path))
            {
                tool.Path = path;
            }

            if (!string.IsNullOrEmpty(toolUpdate.StdoutDelta))
            {
                tool.Output = TailBounded((tool.Output ?? "") + toolUpdate.StdoutDelta, AcpLimits.ToolOutputChars);
            }
            else if (!string.IsNullOrEmpty(toolUpdate.Stdout) || !string.IsNullOrEmpty(toolUpdate.Stderr))
            {
                var combined = string.IsNullOrEmpty(toolUpdate.Stderr)
                    ? toolUpdate.Stdout
                    : string.IsNullOrEmpty(toolUpdate.Stdout)
                        ? toolUpdate.Stderr
                        : $"{toolUpdate.Stdout}\n{toolUpdate.Stderr}";
                tool.Output = TailBounded(combined ?? "", AcpLimits.ToolOutputChars);
            }
            else if (toolUpdate.TextOutputs.Count > 0)
            {
                tool.Output = TailBounded(string.Join("\n", toolUpdate.TextOutputs), AcpLimits.ToolOutputChars);
            }

            if (toolUpdate.Diffs.Count > 0)
            {
                var diffLines = BuildDiffLines(toolUpdate.Diffs, out var added, out var removed);
                tool.Diff = diffLines;
                tool.Added = added;
                tool.Removed = removed;
            }

            if (toolUpdate.WorkflowTasks.Count > 0)
            {
                _tasks = MapWorkflowTasks(toolUpdate.WorkflowTasks);
                if (_subscribers.Count > 0)
                {
                    tasksUpdate = [.. _tasks.Select(CloneWorkflowTask)];
                }
            }

            if (TurnActivity is not null)
            {
                activityOpId = _activePrompt?.OperationId;
                activityKind = tool.Kind;
                activityLabel = Blank(tool.Title) ?? Blank(tool.Path) ?? tool.Kind;
            }

            if (_subscribers.Count > 0)
            {
                snapshot = CloneEntry(entry);
            }
        }

        if (snapshot is not null)
        {
            Broadcast(new AcpUpdateMessage
            {
                ItemId = _item.Id,
                Upserts = [snapshot],
                Tasks = tasksUpdate,
            });
        }
        if (activityLabel is not null)
        {
            TurnActivity?.Invoke(_item.Id, activityOpId, activityKind ?? "tool", activityLabel);
        }
    }

    private void HandlePlanEvent(AcpPlanEvent evt)
    {
        AcpEntryMessage snapshot;
        List<AcpWorkflowTaskMessage> tasksUpdate;

        lock (_gate)
        {
            var entry = EnsureAssistantEntryLocked(out _);
            entry.Plan = [.. evt.Entries.Select(static e => new AcpPlanEntryMessage
            {
                Content = e.Content,
                Status = e.Status,
            })];

            entry.Blocks ??= [];
            if (!entry.Blocks.Any(static b => string.Equals(b.Kind, AcpBlockKinds.Plan, StringComparison.Ordinal)))
            {
                entry.Blocks.Add(new AcpBlockMessage
                {
                    Id = NextBlockIdLocked(),
                    Kind = AcpBlockKinds.Plan,
                    Text = evt.Markdown,
                });
            }

            _tasks = MapWorkflowTasks(evt.Entries);
            tasksUpdate = [.. _tasks.Select(CloneWorkflowTask)];
            snapshot = CloneEntry(entry);
        }

        Broadcast(new AcpUpdateMessage
        {
            ItemId = _item.Id,
            Upserts = [snapshot],
            Tasks = tasksUpdate,
        });
    }

    private void HandlePlanRemoved()
    {
        lock (_gate)
        {
            _tasks = null;
        }

        Broadcast(new AcpUpdateMessage
        {
            ItemId = _item.Id,
            Tasks = [],
        });
    }

    private void HandleTransportClosed(Exception reason)
    {
        List<PendingPermission> permissions;
        List<PendingQuestion> questions;
        AcpEntryMessage? finishedEntry = null;
        AcpComposerMessage? clearedComposer = null;
        var errorMessage = Blank(reason.Message) ?? "Agent connection closed.";

        lock (_gate)
        {
            if (_disposed) return;

            if (_promptSuggestion is not null)
            {
                _promptSuggestion = null;
                _composer = BuildComposerLocked();
                clearedComposer = CloneComposer(_composer);
            }

            permissions = [.. _pendingPermissions.Values];
            _pendingPermissions.Clear();
            questions = [.. _pendingQuestions.Values];
            _pendingQuestions.Clear();

            if (_activeAssistant is { IsStreaming: true } active)
            {
                active.IsStreaming = false;
                active.ErrorText ??= errorMessage;
                active.StopKind ??= AcpStopKinds.TransportLost;
                finishedEntry = CloneEntry(active);
            }

            _state = AcpStates.Error;
            _statusDetail = null;
            _errorText = errorMessage;
        }

        foreach (var p in permissions)
        {
            p.Tcs.TrySetResult(null);
            PermissionApprovalCleared?.Invoke(p.Approval.ApprovalId);
        }
        foreach (var q in questions) q.Tcs.TrySetResult(new AcpFormElicitationResponse(AcpElicitationAction.Cancel));

        var update = new AcpUpdateMessage
        {
            ItemId = _item.Id,
            State = AcpStates.Error,
            StatusDetail = "",
            ErrorText = errorMessage,
            Composer = clearedComposer,
        };
        if (finishedEntry is not null)
        {
            update.Upserts.Add(finishedEntry);
        }
        Broadcast(update);
        ActivityChanged?.Invoke();
    }

    private async Task<string?> HandlePermissionRequestAsync(AcpPermissionRequest request, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        AcpEntryMessage entry;
        AgentGuiPendingApproval approval;

        lock (_gate)
        {
            if (_disposed) return null;

            var afterId = _entries.Count > 0 ? _entries[^1].Id : null;
            var title = request.IsPlanApproval
                ? "Approve plan"
                : Blank(request.ToolCall.Title) ?? Blank(request.ToolCall.Name) ?? "Permission required";
            var detail = request.IsPlanApproval
                ? Blank(request.PlanMarkdown) ?? Blank(request.ActionDetail)
                : Blank(request.ActionDetail) ?? Blank(request.ToolCall.Command) ?? request.ToolCall.Locations.FirstOrDefault()?.Path;

            var entryId = NextEntryIdLocked();
            entry = new AcpEntryMessage
            {
                Id = entryId,
                Kind = AcpEntryKinds.Permission,
                AfterId = afterId,
                Permission = new AcpPermissionMessage
                {
                    Title = title,
                    Detail = detail,
                    Warning = Blank(request.WarningMessage),
                    Options = [.. request.Options.Select(static o => new AcpOptionMessage
                    {
                        Id = o.OptionId,
                        Label = string.IsNullOrWhiteSpace(o.Name) ? o.OptionId : o.Name,
                        Detail = o.Kind,
                    })],
                },
            };
            AppendEntryLocked(entry);
            approval = new AgentGuiPendingApproval(
                entryId,
                _item.Id,
                title,
                detail,
                Blank(request.WarningMessage),
                request.Options,
                optionId => _ = RespondAsync(new AcpRespondMessage
                {
                    ItemId = _item.Id,
                    EntryId = entryId,
                    OptionId = optionId,
                }));
            _pendingPermissions[entryId] = new PendingPermission(request, entry, tcs, approval, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            _state = AcpStates.Waiting;
        }

        PermissionApprovalAdded?.Invoke(approval);
        Broadcast(new AcpUpdateMessage
        {
            ItemId = _item.Id,
            Upserts = [CloneEntry(entry)],
            State = AcpStates.Waiting,
        });
        ActivityChanged?.Invoke();

        using var reg = ct.Register(() =>
        {
            CancelPendingPermission(entry.Id);
            tcs.TrySetResult(null);
        });

        return await tcs.Task.ConfigureAwait(false);
    }

    private async Task<AcpFormElicitationResponse> HandleFormElicitationRequestAsync(AcpQuestionRequest request, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<AcpFormElicitationResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        AcpEntryMessage entry;

        lock (_gate)
        {
            if (_disposed) return new AcpFormElicitationResponse(AcpElicitationAction.Cancel);

            var afterId = _entries.Count > 0 ? _entries[^1].Id : null;
            entry = new AcpEntryMessage
            {
                Id = NextEntryIdLocked(),
                Kind = AcpEntryKinds.Question,
                AfterId = afterId,
                Question = new AcpQuestionMessage
                {
                    Title = Blank(request.Title) ?? "Question",
                    Fields = [.. request.Questions.Select(static q => new AcpQuestionFieldMessage
                    {
                        Id = q.Id,
                        Prompt = q.Prompt,
                        MultiSelect = q.MultiSelect,
                        AllowFreeText = q.AllowFreeText || q.Options.Count == 0,
                        Choices = [.. q.Options.Select(static o => new AcpOptionMessage
                        {
                            Id = o.Id,
                            Label = string.IsNullOrWhiteSpace(o.Label) ? o.Id : o.Label,
                            Detail = o.Description,
                        })],
                    })],
                },
            };
            AppendEntryLocked(entry);
            _pendingQuestions[entry.Id] = new PendingQuestion(request, entry, tcs);
            _state = AcpStates.Waiting;
        }

        Broadcast(new AcpUpdateMessage
        {
            ItemId = _item.Id,
            Upserts = [CloneEntry(entry)],
            State = AcpStates.Waiting,
        });
        ActivityChanged?.Invoke();

        using var reg = ct.Register(() =>
        {
            CancelPendingQuestion(entry.Id);
            tcs.TrySetResult(new AcpFormElicitationResponse(AcpElicitationAction.Cancel));
        });

        return await tcs.Task.ConfigureAwait(false);
    }

    private async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>?> HandleQuestionRequestAsync(AcpQuestionRequest request, CancellationToken ct)
    {
        var response = await HandleFormElicitationRequestAsync(request, ct).ConfigureAwait(false);
        return response.Action == AcpElicitationAction.Accept ? response.Answers : null;
    }

    private void CancelPendingPermission(string entryId)
    {
        AcpUpdateMessage? update = null;
        var activityChanged = false;
        lock (_gate)
        {
            if (_pendingPermissions.Remove(entryId, out var pending) && pending.Entry.Permission is not null)
            {
                pending.Entry.Permission.IsResolved = true;
                pending.Entry.Permission.ResolvedSummary = "Cancelled";
                var nextState = ComputeInteractiveStateLocked();
                activityChanged = !string.Equals(_state, nextState, StringComparison.Ordinal);
                _state = nextState;
                update = new AcpUpdateMessage
                {
                    ItemId = _item.Id,
                    Upserts = [CloneEntry(pending.Entry)],
                    State = activityChanged ? nextState : null,
                };
            }
        }
        if (update is not null) Broadcast(update);
        PermissionApprovalCleared?.Invoke(entryId);
        if (activityChanged) ActivityChanged?.Invoke();
    }

    private void CancelPendingQuestion(string entryId)
    {
        AcpUpdateMessage? update = null;
        var activityChanged = false;
        lock (_gate)
        {
            if (_pendingQuestions.Remove(entryId, out var pending) && pending.Entry.Question is not null)
            {
                pending.Entry.Question.IsResolved = true;
                pending.Entry.Question.ResolvedSummary = "Cancelled";
                var nextState = ComputeInteractiveStateLocked();
                activityChanged = !string.Equals(_state, nextState, StringComparison.Ordinal);
                _state = nextState;
                update = new AcpUpdateMessage
                {
                    ItemId = _item.Id,
                    Upserts = [CloneEntry(pending.Entry)],
                    State = activityChanged ? nextState : null,
                };
            }
        }
        if (update is not null) Broadcast(update);
        if (activityChanged) ActivityChanged?.Invoke();
    }

    private string? TryGetReportedNativePermissionMode(IAcpSession session, string? permissionConfigId)
    {
        var permOpt = session.ConfigOptions.FirstOrDefault(c =>
            (!string.IsNullOrWhiteSpace(permissionConfigId) && string.Equals(c.Id, permissionConfigId, StringComparison.OrdinalIgnoreCase))
            || string.Equals(c.Category, "_permission", StringComparison.OrdinalIgnoreCase));
        if (permOpt is not null)
        {
            return Blank(permOpt.CurrentValue);
        }

        var permValues = _definition.Acp?.PermissionModes?.Values.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var modeOpt = session.ConfigOptions.FirstOrDefault(c =>
            string.Equals(c.Category, "mode", StringComparison.OrdinalIgnoreCase)
            || string.Equals(c.Id, "mode", StringComparison.OrdinalIgnoreCase));
        if (Blank(modeOpt?.CurrentValue) is { } modeValue
            && permValues is { Count: > 0 }
            && (modeOpt!.Options.Count > 0 ? modeOpt.Options.All(o => permValues.Contains(o.Value)) : permValues.Contains(modeValue)))
        {
            return modeValue;
        }

        if (session.Modes is { } modes
            && Blank(modes.CurrentModeId) is { } currentMode
            && permValues is { Count: > 0 }
            && (modes.AvailableModes.Count > 0 ? modes.AvailableModes.All(m => permValues.Contains(m.Id)) : permValues.Contains(currentMode)))
        {
            return currentMode;
        }

        return null;
    }

    private async Task ApplyAgentModePermissionAsync(
        IAcpSession session,
        string permissionMode,
        string? permissionConfigId,
        CancellationToken ct)
    {
        if (_definition.Acp?.PermissionModes is not { Count: > 0 } map)
        {
            return;
        }

        string? nativeMode;
        if (map.TryGetValue(permissionMode, out var mapped) && !string.IsNullOrWhiteSpace(mapped))
        {
            nativeMode = mapped;
        }
        else if (string.Equals(permissionMode, PermissionModes.Full, StringComparison.OrdinalIgnoreCase)
            && _definition.Acp.FullAccessArgs is { Count: > 0 }
            && map.TryGetValue(PermissionModes.Default, out var nativeDefaultMode)
            && !string.IsNullOrWhiteSpace(nativeDefaultMode))
        {
            var reportedMode = TryGetReportedNativePermissionMode(session, permissionConfigId);
            if (string.IsNullOrWhiteSpace(reportedMode))
            {
                return;
            }
            var matched = map.FirstOrDefault(kv => string.Equals(kv.Value, reportedMode, StringComparison.OrdinalIgnoreCase)).Key;
            if (matched is PermissionModes.Default or PermissionModes.AcceptEdits)
            {
                return;
            }
            nativeMode = nativeDefaultMode;
        }
        else
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(permissionConfigId))
        {
            await session.SetConfigOptionAsync(permissionConfigId, nativeMode, ct).ConfigureAwait(false);
        }
        else
        {
            await session.SetModeAsync(nativeMode, ct).ConfigureAwait(false);
        }
    }

    private AcpComposerMessage BuildComposerLocked()
    {
        _modelConfigId = null;
        _modeConfigId = null;
        _permissionConfigId = null;
        _effortConfigId = null;
        _fastConfigId = null;
        _thinkingConfigId = null;
        _customConfigs.Clear();

        AcpSessionConfigOption? modelOpt = null;
        AcpSessionConfigOption? modeOpt = null;
        AcpSessionConfigOption? permOpt = null;
        AcpSessionConfigOption? effortOpt = null;
        AcpSessionConfigOption? fastOpt = null;
        AcpSessionConfigOption? thinkingOpt = null;
        var customList = new List<AcpCustomOptionMessage>();

        foreach (var opt in _configOptions)
        {
            if ((_definition.Acp?.PermissionConfigId is { Length: > 0 } cfgPermId
                    && string.Equals(opt.Id, cfgPermId, StringComparison.OrdinalIgnoreCase))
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
            else if (string.Equals(opt.Category, "thought_level", StringComparison.OrdinalIgnoreCase)
                || string.Equals(opt.Id, "reasoning_effort", StringComparison.OrdinalIgnoreCase)
                || string.Equals(opt.Id, "effort", StringComparison.OrdinalIgnoreCase))
            {
                effortOpt ??= opt;
            }
            else if (string.Equals(opt.Type, "boolean", StringComparison.OrdinalIgnoreCase)
                && opt.Id.Contains("fast", StringComparison.OrdinalIgnoreCase))
            {
                fastOpt ??= opt;
            }
            else if (string.Equals(opt.Type, "boolean", StringComparison.OrdinalIgnoreCase)
                && opt.Id.Contains("think", StringComparison.OrdinalIgnoreCase))
            {
                thinkingOpt ??= opt;
            }
            else
            {
                _customConfigs[opt.Id] = opt;
                customList.Add(new AcpCustomOptionMessage
                {
                    Id = opt.Id,
                    Name = string.IsNullOrWhiteSpace(opt.Name) ? opt.Id : opt.Name,
                    Description = Blank(opt.Description),
                    IsBoolean = string.Equals(opt.Type, "boolean", StringComparison.OrdinalIgnoreCase),
                    BoolValue = opt.CurrentBoolValue == true,
                    SelectedValue = opt.CurrentValue,
                    Choices = opt.Options.Count > 0
                        ? [.. opt.Options.Select(static o => new AcpOptionMessage
                        {
                            Id = o.Value,
                            Label = string.IsNullOrWhiteSpace(o.Name) ? o.Value : o.Name,
                            Detail = Blank(o.Description),
                            Meta = Blank(o.GroupName),
                        })]
                        : null,
                });
            }
        }

        var composer = new AcpComposerMessage();

        // Models
        if (modelOpt is { Options.Count: > 0 })
        {
            _modelConfigId = modelOpt.Id;
            composer.Models = MergeProviderModels(
                [.. modelOpt.Options.Select(static o => new AcpOptionMessage
                {
                    Id = o.Value,
                    Label = string.IsNullOrWhiteSpace(o.Name) ? o.Value : o.Name,
                    Detail = Blank(o.Description),
                    Meta = Blank(o.GroupName),
                })],
                _resolvedProvider,
                _resolvedModelPrefix);
            composer.Model = Blank(modelOpt.CurrentValue) ?? _selectedModelId;
        }
        else if (_modelsState is { AvailableModels.Count: > 0 })
        {
            composer.Models = MergeProviderModels(
                [.. _modelsState.AvailableModels.Select(static m => new AcpOptionMessage
                {
                    Id = m.ModelId,
                    Label = string.IsNullOrWhiteSpace(m.Name) ? m.ModelId : m.Name,
                    Detail = Blank(m.Description),
                })],
                _resolvedProvider,
                _resolvedModelPrefix);
            composer.Model = Blank(_modelsState.CurrentModelId) ?? _selectedModelId;
        }
        else
        {
            composer.Models = MergeProviderModels([], _resolvedProvider, _resolvedModelPrefix);
            if (!string.IsNullOrWhiteSpace(_selectedModelId))
            {
                composer.Model = _selectedModelId;
            }
        }

        // Permissions
        var permMap = _definition.Acp?.PermissionModes;
        var permValues = permMap?.Values.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var supportsClientFull = permMap?.ContainsKey(PermissionModes.Full) != true
            && (_definition.Acp?.FullAccessArgs is { Count: > 0 }
                || _definition.Capabilities.Permission?.Modes.ContainsKey(PermissionModes.Full) == true);
        var supportedPerms = permMap is { Count: > 0 }
            ? PermissionModes.All.Where(p => permMap.ContainsKey(p) || (p == PermissionModes.Full && supportsClientFull)).ToList()
            : [PermissionModes.Default, PermissionModes.AcceptEdits, PermissionModes.DontAsk, PermissionModes.Full];

        if (permOpt is not null)
        {
            _permissionConfigId = permOpt.Id;
            if (!string.IsNullOrWhiteSpace(permOpt.CurrentValue) && permMap is { Count: > 0 })
            {
                var matched = permMap.FirstOrDefault(kv => string.Equals(kv.Value, permOpt.CurrentValue, StringComparison.OrdinalIgnoreCase)).Key;
                if (!string.IsNullOrEmpty(matched)
                    && !(supportsClientFull
                        && string.Equals(_permissionMode, PermissionModes.Full, StringComparison.OrdinalIgnoreCase)
                        && matched is PermissionModes.Default or PermissionModes.AcceptEdits))
                {
                    _permissionMode = matched;
                }
            }
        }

        composer.Permissions = [.. supportedPerms.Select(static p => new AcpOptionMessage
        {
            Id = p,
            Label = FormatPermissionLabel(p),
        })];
        composer.Permission = _permissionMode;

        var effortValues = effortOpt is { Options.Count: > 0 }
            ? effortOpt.Options.Select(o => o.Value).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;
        var effortNames = effortOpt is { Options.Count: > 0 }
            ? effortOpt.Options.Select(o => o.Name).Where(n => !string.IsNullOrWhiteSpace(n)).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;

        bool IsEffortDuplicate(string id, string? name) =>
            (effortValues is { Count: > 0 } && effortValues.Contains(id))
            || (effortNames is { Count: > 0 } && !string.IsNullOrWhiteSpace(name) && effortNames.Contains(name));

        // Modes (distinguish dedicated modes vs permission-backed or effort-mirrored modes)
        _hasSeparateModes = false;
        if (modeOpt is { Options.Count: > 1 }
            && !(permValues is { Count: > 0 } && modeOpt.Options.All(m => permValues.Contains(m.Value)))
            && !(effortValues is { Count: > 0 } && modeOpt.Options.All(m => IsEffortDuplicate(m.Value, m.Name))))
        {
            _modeConfigId = modeOpt.Id;
            _hasSeparateModes = true;
            composer.Modes = [.. modeOpt.Options.Select(static o => new AcpOptionMessage
            {
                Id = o.Value,
                Label = string.IsNullOrWhiteSpace(o.Name) ? o.Value : o.Name,
                Detail = Blank(o.Description),
            })];
            composer.Mode = Blank(modeOpt.CurrentValue) ?? _selectedModeId;
        }
        else if (_modesState is { AvailableModes.Count: > 1 }
            && !(permValues is { Count: > 0 } && _modesState.AvailableModes.All(m => permValues.Contains(m.Id)))
            && !(effortValues is { Count: > 0 } && _modesState.AvailableModes.All(m => IsEffortDuplicate(m.Id, m.Name))))
        {
            _hasSeparateModes = true;
            composer.Modes = [.. _modesState.AvailableModes.Select(static m => new AcpOptionMessage
            {
                Id = m.Id,
                Label = string.IsNullOrWhiteSpace(m.Name) ? m.Id : m.Name,
                Detail = Blank(m.Description),
            })];
            composer.Mode = Blank(_modesState.CurrentModeId) ?? _selectedModeId;
        }
        else
        {
            // Mobile reads Modes/Mode when no separate Modes exist; mirror Permissions so mobile can switch permissions.
            composer.Modes = [.. composer.Permissions.Select(CloneOption)];
            composer.Mode = composer.Permission;
        }

        // Effort
        if (effortOpt is { Options.Count: > 0 })
        {
            _effortConfigId = effortOpt.Id;
            composer.Efforts = [.. effortOpt.Options.Select(static o => new AcpOptionMessage
            {
                Id = o.Value,
                Label = string.IsNullOrWhiteSpace(o.Name) ? o.Value : o.Name,
                Detail = Blank(o.Description),
            })];
            composer.Effort = Blank(effortOpt.CurrentValue) ?? _selectedEffortId;
        }

        // Fast / Thinking toggles
        if (fastOpt is not null)
        {
            _fastConfigId = fastOpt.Id;
            _fastMode = fastOpt.CurrentBoolValue == true;
            composer.ShowFastToggle = true;
            composer.FastMode = _fastMode;
        }
        if (thinkingOpt is not null)
        {
            _thinkingConfigId = thinkingOpt.Id;
            _thinkingEnabled = thinkingOpt.CurrentBoolValue ?? true;
            composer.ShowThinkingToggle = true;
            composer.ThinkingEnabled = _thinkingEnabled;
        }

        if (customList.Count > 0)
        {
            composer.CustomOptions = customList;
        }

        if (_availableCommands.Count > 0)
        {
            var cmds = new List<AcpSlashCommandMessage>(Math.Min(_availableCommands.Count, AcpLimits.ComposerCommands));
            foreach (var cmd in _availableCommands)
            {
                if (cmds.Count >= AcpLimits.ComposerCommands) break;
                if (string.IsNullOrWhiteSpace(cmd.Name)) continue;
                cmds.Add(new AcpSlashCommandMessage
                {
                    Name = TruncateText(cmd.Name.Trim(), AcpLimits.ComposerCommandNameChars),
                    Description = TruncateText(cmd.Description ?? "", AcpLimits.ComposerCommandDescriptionChars),
                    InputHint = Blank(cmd.InputHint),
                    IsSkill = cmd.IsSkill,
                    Prefix = "/",
                });
            }
            if (cmds.Count > 0)
            {
                composer.Commands = cmds;
            }
        }

        if (!string.IsNullOrEmpty(_promptSuggestion))
        {
            composer.PromptSuggestion = _promptSuggestion;
        }

        return composer;
    }

    internal static List<AcpOptionMessage> MergeProviderModels(
        IReadOnlyList<AcpOptionMessage> sessionModels,
        ModelProviderRecord? provider,
        string? modelPrefix)
    {
        if (provider is null)
        {
            return [.. sessionModels];
        }

        var disabledIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var enabledProviderModels = new List<AcpOptionMessage>();
        foreach (var spec in provider.Models)
        {
            var rawId = spec.Id?.Trim();
            if (string.IsNullOrEmpty(rawId)) continue;
            var prefixedId = !string.IsNullOrWhiteSpace(modelPrefix) && !rawId.StartsWith(modelPrefix, StringComparison.OrdinalIgnoreCase)
                ? modelPrefix + rawId
                : rawId;

            if (!spec.Enabled)
            {
                disabledIds.Add(rawId);
                disabledIds.Add(prefixedId);
                continue;
            }

            enabledProviderModels.Add(new AcpOptionMessage
            {
                Id = prefixedId,
                Label = spec.EffectiveLabel,
                Meta = Blank(provider.Name),
            });
        }

        var result = new List<AcpOptionMessage>(sessionModels.Count + enabledProviderModels.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in sessionModels)
        {
            if (string.IsNullOrWhiteSpace(item.Id)) continue;
            if (disabledIds.Contains(item.Id)) continue;
            if (seen.Add(item.Id))
            {
                result.Add(item);
            }
        }

        foreach (var item in enabledProviderModels)
        {
            if (seen.Add(item.Id))
            {
                result.Add(item);
            }
        }

        return result;
    }

    private AcpSnapshotMessage BuildSnapshotLocked()
    {
        var count = Math.Min(_entries.Count, AcpLimits.SnapshotEntries);
        var start = _entries.Count - count;
        var entries = new List<AcpEntryMessage>(count);
        for (var i = start; i < _entries.Count; i++)
        {
            entries.Add(CloneEntry(_entries[i]));
        }

        var switchable = BuildSwitchableAgentsLocked();
        return new AcpSnapshotMessage
        {
            ItemId = _item.Id,
            ProtocolVersion = AcpProtocolVersions.V2,
            Sequence = 0,
            State = _state,
            StatusDetail = _statusDetail,
            ErrorText = _errorText,
            AgentId = _definition.Id,
            AgentName = _definition.Name,
            Entries = entries,
            HasEarlier = start > 0,
            QueuedCount = _queuedPrompts.Count,
            QueuedPrompts = BuildQueuedPromptsLocked(),
            Composer = CloneComposer(_composer),
            Tasks = _tasks is { Count: > 0 } ? [.. _tasks.Select(CloneWorkflowTask)] : null,
            SwitchableAgents = switchable is { Count: > 0 } ? switchable : null,
            Telemetry = BuildTelemetryLocked(),
            CanFork = _session?.Initialized?.AgentCapabilities?.SessionCapabilities?.SupportsFork == true,
            CanListSessions = _session?.Initialized?.AgentCapabilities?.SessionCapabilities?.SupportsList == true,
        };
    }

    private AcpTelemetryMessage? BuildTelemetryLocked()
    {
        var live = _telemetry?.Get(_item.Id);
        if (live is null && _contextUsed <= 0 && _contextSize <= 0)
        {
            return null;
        }
        return new AcpTelemetryMessage
        {
            CurrentTps = live is { CurrentTps: > 0 } ? Math.Round(live.CurrentTps, 2) : null,
            IsTpsEstimated = live?.IsTpsEstimated ?? false,
            AverageTps = live is { AverageTps: > 0 } ? Math.Round(live.AverageTps, 2) : null,
            CacheHitRate = live?.CacheHitRate,
            SessionCacheHitRate = live?.SessionCacheHitRate,
            IsStreaming = live?.IsStreaming ?? _state == AcpStates.Working,
            TurnCount = live?.TurnCount ?? 0,
            InputTokens = live?.TotalInputTokens ?? 0,
            OutputTokens = live?.TotalOutputTokens ?? 0,
            CachedTokens = live?.TotalCachedReadTokens ?? 0,
            ThoughtTokens = live?.TotalThoughtTokens ?? 0,
            TotalTokens = live?.TotalTokens ?? 0,
            LastTurnDurationSeconds = live is { LastTurnDurationSeconds: > 0 } ? Math.Round(live.LastTurnDurationSeconds, 2) : null,
            ContextUsed = _contextUsed > 0 ? _contextUsed : live is { ContextUsed: > 0 } ? live.ContextUsed : null,
            ContextSize = _contextSize > 0 ? _contextSize : live is { ContextSize: > 0 } ? live.ContextSize : null,
            CostAmount = live?.CostAmount is { } c ? (decimal)c : null,
            CostCurrency = live?.CostCurrency,
            ModelId = live?.ModelId ?? _composer.Model,
            AgentName = live?.AgentName ?? _definition.Name,
        };
    }

    private void BroadcastTelemetry()
    {
        AcpTelemetryMessage? telemetry;
        lock (_gate)
        {
            if (_disposed) return;
            telemetry = BuildTelemetryLocked();
        }
        if (telemetry is not null)
        {
            Broadcast(new AcpUpdateMessage
            {
                ItemId = _item.Id,
                Telemetry = telemetry,
            });
        }
    }

    public async Task<AcpSessionStartResult> ForkSessionAsync(CancellationToken cancellationToken = default)
    {
        IAcpSession? session;
        lock (_gate) session = _session;
        if (session is not { IsConnected: true })
        {
            throw new RemoteException(RemoteMethods.NotAllowed, "The conversation is not connected.");
        }
        return await session.ForkSessionAsync(_project.Path, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task<AcpSessionListMessage> ListSessionsAsync(CancellationToken cancellationToken = default)
    {
        IAcpSession? session;
        string? currentSessionId;
        lock (_gate)
        {
            session = _session;
            currentSessionId = _session?.SessionId ?? _item.AcpSessionId;
        }
        if (session is not { IsConnected: true } || session.Initialized?.AgentCapabilities?.SessionCapabilities?.SupportsList != true)
        {
            return new AcpSessionListMessage { Supported = false };
        }
        var listed = await session.ListSessionsAsync(_project.Path, cancellationToken: cancellationToken).ConfigureAwait(false);
        return new AcpSessionListMessage
        {
            Supported = true,
            Sessions =
            [
                .. listed.Sessions.Select(s => new AcpSessionSummaryMessage
                {
                    SessionId = s.SessionId,
                    Title = s.Title,
                    Cwd = s.Cwd,
                    UpdatedAt = s.UpdatedAt?.ToString("O"),
                    IsCurrent = string.Equals(s.SessionId, currentSessionId, StringComparison.Ordinal),
                }),
            ],
        };
    }

    public async Task LoadSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            throw new RemoteException(RemoteProtocol.InvalidParams, "Session id is required.");
        }
        IAcpSession? session;
        lock (_gate) session = _session;
        if (session is not { IsConnected: true })
        {
            throw new RemoteException(RemoteMethods.NotAllowed, "The conversation is not connected.");
        }
        var started = await session.StartAsync(_project.Path, resumeSessionId: sessionId.Trim(), cancellationToken: cancellationToken).ConfigureAwait(false);
        _item.AcpSessionId = started.SessionId;
        BroadcastTelemetry();
    }

    public void PushSwitchableAgents()
    {
        List<AcpSwitchableAgentMessage>? switchable;
        lock (_gate)
        {
            if (_disposed) return;
            switchable = BuildSwitchableAgentsLocked();
        }
        if (switchable is { Count: > 0 })
        {
            Broadcast(new AcpUpdateMessage
            {
                ItemId = _item.Id,
                SwitchableAgents = switchable,
            });
        }
    }

    private List<AcpSwitchableAgentMessage>? BuildSwitchableAgentsLocked()
    {
        var provider = _switchableAgentsProvider?.Invoke();
        if (provider is null) return null;
        var backendRef = _launchedEvidence?.BackendRef ?? _item.Launch?.BackendRef;
        var backendLabel = _resolvedProvider?.Name;
        return provider(_project, _item, backendRef, backendLabel);
    }

    private List<AcpQueuedPromptMessage> BuildQueuedPromptsLocked() =>
        [.. _queuedPrompts.Select(static q => new AcpQueuedPromptMessage
        {
            Id = q.Id,
            Text = q.Text,
            Attachments = q.Attachments is { Count: > 0 } a
                ? [.. a.Select(static p => Path.GetFileName(p)).OfType<string>().Where(static n => n.Length > 0)]
                : null,
        })];

    private AcpUpdateMessage BuildQueueUpdateLocked() => new()
    {
        ItemId = _item.Id,
        QueuedCount = _queuedPrompts.Count,
        QueuedPrompts = BuildQueuedPromptsLocked(),
    };

    private int GetQueuedCount()
    {
        lock (_gate) { return _queuedPrompts.Count; }
    }

    private List<AcpQueuedPromptMessage> GetQueuedPromptsSnapshot()
    {
        lock (_gate) { return BuildQueuedPromptsLocked(); }
    }

    private string ComputeInteractiveStateLocked()
    {
        if (_pendingPermissions.Count > 0 || _pendingQuestions.Count > 0)
        {
            return AcpStates.Waiting;
        }
        return _isTurnActive ? AcpStates.Working : AcpStates.Ready;
    }

    private AcpEntryMessage EnsureAssistantEntryLocked(out bool created)
    {
        if (_activeAssistant is not null)
        {
            created = false;
            return _activeAssistant;
        }

        created = true;
        var afterId = _entries.Count > 0 ? _entries[^1].Id : null;
        var entry = new AcpEntryMessage
        {
            Id = NextEntryIdLocked(),
            Kind = AcpEntryKinds.Assistant,
            AfterId = afterId,
            IsStreaming = _isTurnActive,
            AgentId = _definition.Id,
            AgentName = _definition.Name,
            Blocks = [],
        };
        AppendEntryLocked(entry);
        _activeAssistant = entry;
        return entry;
    }

    private void AppendEntryLocked(AcpEntryMessage entry)
    {
        _entries.Add(entry);
        if (_entries.Count > MaxRetainedEntries)
        {
            _entries.RemoveRange(0, _entries.Count - MaxRetainedEntries);
        }
    }

    private void UpdateStatusDetail(string? detail)
    {
        var clean = Blank(detail);
        lock (_gate)
        {
            if (_disposed || _state != AcpStates.Connecting) return;
            _statusDetail = clean;
        }

        Broadcast(new AcpUpdateMessage
        {
            ItemId = _item.Id,
            StatusDetail = clean ?? "",
        });
    }

    private void BroadcastComposerUpdate()
    {
        AcpComposerMessage composer;
        lock (_gate)
        {
            _composer = BuildComposerLocked();
            composer = CloneComposer(_composer);
        }

        Broadcast(new AcpUpdateMessage
        {
            ItemId = _item.Id,
            Composer = composer,
        });
    }

    private void Broadcast(AcpUpdateMessage update)
    {
        Action<AcpUpdateMessage>[] targets;
        lock (_gate)
        {
            if (_subscribers.Count == 0) return;
            targets = [.. _subscribers];
        }

        foreach (var target in targets)
        {
            try { target(update); } catch { }
        }
    }

    private void Unsubscribe(Action<AcpUpdateMessage> updated)
    {
        lock (_gate)
        {
            _subscribers.Remove(updated);
        }
    }

    private List<AcpPromptAttachment> BuildPromptAttachments(List<string>? paths)
    {
        if (paths is not { Count: > 0 }) return [];
        var list = new List<AcpPromptAttachment>(paths.Count);
        foreach (var rawPath in paths)
        {
            if (string.IsNullOrWhiteSpace(rawPath)) continue;
            string full;
            try { full = Path.GetFullPath(rawPath.Trim()); }
            catch { continue; }

            if (!_isAllowedAttachmentPath(full) || !File.Exists(full)) continue;
            var fileName = Path.GetFileName(full);
            var ext = Path.GetExtension(full).ToLowerInvariant();
            var mime = ext switch
            {
                ".png" => "image/png",
                ".jpg" or ".jpeg" => "image/jpeg",
                ".gif" => "image/gif",
                ".webp" => "image/webp",
                _ => null,
            };

            if (mime is not null)
            {
                try
                {
                    var info = new FileInfo(full);
                    if (info.Length <= MaxImageAttachmentBytes)
                    {
                        var bytes = File.ReadAllBytes(full);
                        list.Add(new AcpPromptAttachment
                        {
                            Kind = "image",
                            Path = full,
                            DisplayName = fileName,
                            MimeType = ImageMimeSniffer.Sniff(bytes) ?? mime,
                            Base64Data = Convert.ToBase64String(bytes),
                        });
                        continue;
                    }
                }
                catch
                {
                }
            }

            list.Add(new AcpPromptAttachment
            {
                Kind = "file",
                Path = full,
                DisplayName = fileName,
            });
        }
        return list;
    }

    private async Task<(List<AcpMcpServerConfig> Servers, IReadOnlyDictionary<string, string>? PluginEnv)> BuildMcpServersAsync(
        AgentSettings agentSettings,
        string agentId,
        string projectPath,
        CancellationToken ct)
    {
        var list = new List<AcpMcpServerConfig>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var effectiveMcpServers = _teamConfig is not null
            ? _teamConfig.ResolveEffectiveMcpServers(_project, projectPath)
            : agentSettings.McpServers;
        var sessionMcpNames = _item.Launch?.McpServers;
        foreach (var cfg in _mcpInjector.ResolveForAgent(effectiveMcpServers, agentId, projectPath, sessionMcpNames))
        {
            if (seen.Add(cfg.Name)) list.Add(cfg);
        }
        var legacyAcpServers = Octopus.Agents.Mcp.McpConfigInjector.FilterLegacyAcpServers(agentSettings.AcpMcpServers, sessionMcpNames);
        foreach (var cfg in legacyAcpServers)
        {
            if (cfg.Enabled && !string.IsNullOrWhiteSpace(cfg.Name) && seen.Add(cfg.Name))
            {
                list.Add(cfg);
            }
        }

        // Bot connectors & octopus-bot schedule/work-item MCP server when running inside a Bot backing project.
        if (_project.Id.StartsWith(BotService.BackingProjectPrefix, StringComparison.Ordinal))
        {
            var botId = _project.Id[BotService.BackingProjectPrefix.Length..];
            if (_bots is not null)
            {
                try
                {
                    var botMcps = await _bots.BuildAcpMcpServersAsync(botId, ct).ConfigureAwait(false);
                    for (var i = 0; i < botMcps.Count; i++)
                    {
                        if (seen.Add(botMcps[i].Name)) list.Add(botMcps[i]);
                    }
                }
                catch (Exception)
                {
                }
            }
            if (_botScheduleMcp is not null)
            {
                try
                {
                    var issued = await _botScheduleMcp.TryBuildAcpServerConfigLeaseAsync(_item.Id, ct).ConfigureAwait(false);
                    if (issued is { } botLease)
                    {
                        lock (_gate) { _sessionMcpLeases.Add(botLease.Lease); }
                        if (seen.Add(botLease.Config.Name)) list.Add(botLease.Config);
                    }
                }
                catch (Exception)
                {
                }
            }
        }

        var forwarder = ItemLaunchService.ResolveForwarderPath();

        // Collab MCP server when multi-agent collaboration is enabled.
        if (_collabMcp is { IsRunning: true } && agentSettings.Collab.Enabled)
        {
            if (_collabMcp.TryBuildAcpServerConfigLease(_item.Id, forwarder) is { } collabLease)
            {
                lock (_gate) { _sessionMcpLeases.Add(collabLease.Lease); }
                if (seen.Add(collabLease.Config.Name)) list.Add(collabLease.Config);
            }
        }

        // Plugin MCP tools, external MCP servers, and pre-launch contributors.
        IReadOnlyDictionary<string, string>? pluginEnv = null;
        if (_pluginMcp is not null)
        {
            try
            {
                var externalPluginMcps = await _pluginMcp.ResolveExternalMcpServersAsync(agentId, projectPath, _item.Id, ct).ConfigureAwait(false);
                for (var i = 0; i < externalPluginMcps.Count; i++)
                {
                    if (seen.Add(externalPluginMcps[i].Name)) list.Add(externalPluginMcps[i]);
                }

                var aug = await _pluginMcp.RunLaunchContributorsAsync(agentId, projectPath, _item.Id, ct).ConfigureAwait(false);
                if (aug.McpServers.Count > 0)
                {
                    for (var i = 0; i < aug.McpServers.Count; i++)
                    {
                        if (seen.Add(aug.McpServers[i].Name)) list.Add(aug.McpServers[i]);
                    }
                }
                if (aug.Environment.Count > 0)
                {
                    pluginEnv = aug.Environment;
                }
                if (_pluginMcp.TryBuildAcpGatewayLease(_item.Id, agentId, projectPath, forwarder) is { } pluginLease)
                {
                    lock (_gate) { _sessionMcpLeases.Add(pluginLease.Lease); }
                    if (seen.Add(pluginLease.Config.Name)) list.Add(pluginLease.Config);
                }
            }
            catch (Exception)
            {
            }
        }

        return (list, pluginEnv);
    }

    private string NextEntryIdLocked() => $"e{++_entrySeq}";
    private string NextBlockIdLocked() => $"b{++_blockSeq}";

    private static Dictionary<string, IReadOnlyList<string>> MergeQuestionAnswers(AcpQuestionRequest request, AcpRespondMessage answer)
    {
        var result = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var field in request.Questions)
        {
            var selected = new List<string>();
            if (answer.Answers is not null && answer.Answers.TryGetValue(field.Id, out var ids))
            {
                selected.AddRange(ids.Where(static s => !string.IsNullOrWhiteSpace(s)));
            }
            if (answer.FreeText is not null && answer.FreeText.TryGetValue(field.Id, out var free) && !string.IsNullOrWhiteSpace(free))
            {
                selected.Add(free.Trim());
            }
            if (selected.Count > 0)
            {
                result[field.Id] = selected;
            }
        }
        return result;
    }

    private static List<AcpWorkflowTaskMessage> MapWorkflowTasks(IReadOnlyList<AcpPlanEntry> entries)
    {
        var list = new List<AcpWorkflowTaskMessage>(entries.Count);
        for (var i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            list.Add(new AcpWorkflowTaskMessage
            {
                Id = string.IsNullOrWhiteSpace(e.Id) ? $"t{i + 1}" : e.Id,
                Title = e.Content,
                Status = Blank(e.Status) ?? "pending",
                ActiveForm = Blank(e.ActiveForm),
                Owner = Blank(e.Owner),
                BlockedBy = e.BlockedBy.Count > 0 ? [.. e.BlockedBy] : null,
            });
        }
        return list;
    }

    private static List<string> BuildDiffLines(IReadOnlyList<AcpToolDiff> diffs, out int added, out int removed)
    {
        var lines = new List<string>();
        added = 0;
        removed = 0;
        foreach (var diff in diffs)
        {
            if (!string.IsNullOrEmpty(diff.GitPatch))
            {
                foreach (var raw in diff.GitPatch.Split('\n'))
                {
                    var line = raw.TrimEnd('\r');
                    if (line.StartsWith('+') && !line.StartsWith("+++", StringComparison.Ordinal)) added++;
                    else if (line.StartsWith('-') && !line.StartsWith("---", StringComparison.Ordinal)) removed++;
                    if (lines.Count < AcpLimits.DiffLines) lines.Add(line);
                }
                continue;
            }

            if (!string.IsNullOrEmpty(diff.OldText))
            {
                foreach (var raw in diff.OldText.Split('\n'))
                {
                    removed++;
                    if (lines.Count < AcpLimits.DiffLines) lines.Add("-" + raw.TrimEnd('\r'));
                }
            }
            if (!string.IsNullOrEmpty(diff.NewText))
            {
                foreach (var raw in diff.NewText.Split('\n'))
                {
                    added++;
                    if (lines.Count < AcpLimits.DiffLines) lines.Add("+" + raw.TrimEnd('\r'));
                }
            }
        }
        return lines;
    }

    private static string ClassifyStopKind(string? stopReason, bool manualStop)
    {
        if (manualStop) return AcpStopKinds.ManualStop;
        return stopReason?.ToLowerInvariant() switch
        {
            null or "" or "end_turn" => AcpStopKinds.EndTurn,
            "cancelled" or "canceled" => AcpStopKinds.Cancelled,
            "max_tokens" => AcpStopKinds.MaxTokens,
            "max_turn_requests" => AcpStopKinds.MaxTurnRequests,
            "refusal" => AcpStopKinds.Refusal,
            _ => AcpStopKinds.EndTurn,
        };
    }

    private static string FormatDuration(TimeSpan elapsed) =>
        elapsed.TotalMinutes >= 1
            ? $"{(int)elapsed.TotalMinutes}m {elapsed.Seconds}s"
            : $"{Math.Max(1, (int)Math.Round(elapsed.TotalSeconds))}s";

    private static string NormalizePermissionMode(string? mode) =>
        !string.IsNullOrWhiteSpace(mode) && PermissionModes.All.Contains(mode.Trim(), StringComparer.OrdinalIgnoreCase)
            ? PermissionModes.All.First(p => string.Equals(p, mode.Trim(), StringComparison.OrdinalIgnoreCase))
            : PermissionModes.Default;

    private static string FormatPermissionLabel(string permissionMode) => permissionMode switch
    {
        PermissionModes.Default => "Default",
        PermissionModes.AcceptEdits => "Accept Edits",
        PermissionModes.Plan => "Plan",
        PermissionModes.Auto => "Auto",
        PermissionModes.DontAsk => "Don't Ask",
        PermissionModes.Full => "Full Access",
        _ => permissionMode,
    };

    private static bool ParseBool(string? value) =>
        string.Equals(value, "true", StringComparison.OrdinalIgnoreCase)
        || string.Equals(value, "1", StringComparison.Ordinal);

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static string TruncateText(string text, int maxChars) =>
        text.Length <= maxChars ? text : text[..maxChars];

    private static string AppendBounded(string? existing, string delta, int maxChars)
    {
        if (string.IsNullOrEmpty(existing)) return TruncateText(delta, maxChars);
        if (existing.Length >= maxChars) return existing;
        var remaining = maxChars - existing.Length;
        return delta.Length <= remaining ? existing + delta : existing + delta[..remaining];
    }

    private static string TailBounded(string text, int maxChars) =>
        text.Length <= maxChars ? text : text[^maxChars..];

    private static AcpOptionMessage CloneOption(AcpOptionMessage o) => new()
    {
        Id = o.Id,
        Label = o.Label,
        Detail = o.Detail,
        Meta = o.Meta,
    };

    private static AcpWorkflowTaskMessage CloneWorkflowTask(AcpWorkflowTaskMessage t) => new()
    {
        Id = t.Id,
        Title = t.Title,
        Status = t.Status,
        ActiveForm = t.ActiveForm,
        Owner = t.Owner,
        BlockedBy = t.BlockedBy is not null ? [.. t.BlockedBy] : null,
    };

    private static AcpComposerMessage CloneComposer(AcpComposerMessage c) => new()
    {
        Models = [.. c.Models.Select(CloneOption)],
        Model = c.Model,
        Modes = [.. c.Modes.Select(CloneOption)],
        Mode = c.Mode,
        Efforts = [.. c.Efforts.Select(CloneOption)],
        Effort = c.Effort,
        Permissions = c.Permissions is not null ? [.. c.Permissions.Select(CloneOption)] : null,
        Permission = c.Permission,
        ShowFastToggle = c.ShowFastToggle,
        FastMode = c.FastMode,
        ShowThinkingToggle = c.ShowThinkingToggle,
        ThinkingEnabled = c.ThinkingEnabled,
        CustomOptions = c.CustomOptions is not null
            ? [.. c.CustomOptions.Select(static co => new AcpCustomOptionMessage
            {
                Id = co.Id,
                Name = co.Name,
                Description = co.Description,
                IsBoolean = co.IsBoolean,
                BoolValue = co.BoolValue,
                SelectedValue = co.SelectedValue,
                Choices = co.Choices is not null ? [.. co.Choices.Select(CloneOption)] : null,
            })]
            : null,
        Commands = c.Commands is not null
            ? [.. c.Commands.Select(static cmd => new AcpSlashCommandMessage
            {
                Name = cmd.Name,
                Description = cmd.Description,
                InputHint = cmd.InputHint,
                IsSkill = cmd.IsSkill,
                Prefix = cmd.Prefix,
            })]
            : null,
        PromptSuggestion = c.PromptSuggestion,
    };

    private static AcpEntryMessage CloneEntry(AcpEntryMessage e) => new()
    {
        Id = e.Id,
        Kind = e.Kind,
        AfterId = e.AfterId,
        Text = e.Text,
        Thought = e.Thought,
        IsStreaming = e.IsStreaming,
        ErrorText = e.ErrorText,
        StopReason = e.StopReason,
        StopKind = e.StopKind,
        Duration = e.Duration,
        Attachments = e.Attachments is not null ? [.. e.Attachments] : null,
        Tools = e.Tools is not null
            ? [.. e.Tools.Select(static t => new AcpToolMessage
            {
                Id = t.Id,
                Title = t.Title,
                Kind = t.Kind,
                Status = t.Status,
                Command = t.Command,
                Path = t.Path,
                Added = t.Added,
                Removed = t.Removed,
                ExitCode = t.ExitCode,
                Output = t.Output,
                Diff = t.Diff is not null ? [.. t.Diff] : null,
            })]
            : null,
        Notes = e.Notes is not null
            ? [.. e.Notes.Select(static n => new AcpWorkNoteMessage { Text = n.Text, BeforeToolIndex = n.BeforeToolIndex })]
            : null,
        Plan = e.Plan is not null
            ? [.. e.Plan.Select(static p => new AcpPlanEntryMessage { Content = p.Content, Status = p.Status })]
            : null,
        Blocks = e.Blocks is not null
            ? [.. e.Blocks.Select(static b => new AcpBlockMessage
            {
                Id = b.Id,
                Kind = b.Kind,
                Text = b.Text,
                ToolId = b.ToolId,
                IsStreaming = b.IsStreaming,
                NoticeKind = b.NoticeKind,
                Image = b.Image is not null
                    ? new AcpImageMessage
                    {
                        Id = b.Image.Id,
                        Status = b.Image.Status,
                        Progress = b.Image.Progress,
                        AspectRatio = b.Image.AspectRatio,
                        Prompt = b.Image.Prompt,
                        AltText = b.Image.AltText,
                        FilePath = b.Image.FilePath,
                        Uri = b.Image.Uri,
                        ErrorMessage = b.Image.ErrorMessage,
                    }
                    : null,
            })]
            : null,
        Permission = e.Permission is not null
            ? new AcpPermissionMessage
            {
                Title = e.Permission.Title,
                Detail = e.Permission.Detail,
                Warning = e.Permission.Warning,
                Options = [.. e.Permission.Options.Select(CloneOption)],
                IsResolved = e.Permission.IsResolved,
                ResolvedSummary = e.Permission.ResolvedSummary,
            }
            : null,
        Question = e.Question is not null
            ? new AcpQuestionMessage
            {
                Title = e.Question.Title,
                Fields = [.. e.Question.Fields.Select(static f => new AcpQuestionFieldMessage
                {
                    Id = f.Id,
                    Prompt = f.Prompt,
                    MultiSelect = f.MultiSelect,
                    AllowFreeText = f.AllowFreeText,
                    Choices = [.. f.Choices.Select(CloneOption)],
                })],
                IsResolved = e.Question.IsResolved,
                ResolvedSummary = e.Question.ResolvedSummary,
            }
            : null,
        AgentId = e.AgentId,
        AgentName = e.AgentName,
    };

    private sealed record QueuedPromptItem(
        string Id,
        string Text,
        List<string>? Attachments,
        string? OperationId = null,
        string? CollabThreadId = null,
        string? CollabTaskId = null,
        string? CollabDeliveryId = null,
        string? PermissionOverride = null,
        // What the model receives when it differs from Text (the display text): e.g. the prompt plus the mention block.
        string? AgentText = null);

    private sealed record PendingPermission(
        AcpPermissionRequest Request,
        AcpEntryMessage Entry,
        TaskCompletionSource<string?> Tcs,
        AgentGuiPendingApproval Approval,
        long CreatedAtMs);

    private sealed class PendingQuestion(
        AcpQuestionRequest request,
        AcpEntryMessage entry,
        TaskCompletionSource<AcpFormElicitationResponse> tcs)
    {
        public AcpQuestionRequest Request { get; } = request;
        public AcpEntryMessage Entry { get; } = entry;
        public TaskCompletionSource<AcpFormElicitationResponse> Tcs { get; } = tcs;
        public AcpFormElicitationResponse? ResolvedPayload { get; set; }
    }

    private sealed class Subscription(
        HeadlessAcpConversation owner,
        Action<AcpUpdateMessage> callback,
        AcpSnapshotMessage snapshot) : IAcpAttachment
    {
        private int _disposed;

        public AcpSnapshotMessage Snapshot { get; } = snapshot;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            owner.Unsubscribe(callback);
        }
    }
}
