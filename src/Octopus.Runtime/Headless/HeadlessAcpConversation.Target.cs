using System.Text;
using Octopus.Acp.Process;
using Octopus.App.AgentGui;
using Octopus.App.Bots.Groups;
using Octopus.App.Collab;
using Octopus.App.Services;
using Octopus.Core.Bots;
using Octopus.Remote.Protocol;

namespace Octopus.Runtime.Headless;

public sealed partial class HeadlessAcpConversation
{
    public event Action<string, string?>? TurnStarted;
    public event Action<string, string?, string>? TurnStreaming;
    public event Action<string, string?, string, string>? TurnActivity;
    public event Action<string, string?, string?, bool, string?>? TurnFinished;
    public event Action<AgentGuiPendingApproval>? PermissionApprovalAdded;
    public event Action<string>? PermissionApprovalCleared;

    // ------------------------------------------------------------------ IChannelTurnTarget & ICollabSessionBridge

    public string ItemId => _item.Id;
    public string AgentId => _definition.Id;
    public string DisplayTitle
    {
        get
        {
            lock (_gate) { return string.IsNullOrWhiteSpace(_title) ? _definition.Name : _title; }
        }
    }

    public string WorkingDirectory => AgentLaunchPaths.EffectiveWorkingDirectory(_project, _item);

    public bool IsBusy
    {
        get
        {
            lock (_gate) { return _isTurnActive || _queuedPrompts.Count > 0; }
        }
    }

    public bool IsConnected
    {
        get
        {
            lock (_gate) { return !_disposed && _session is { IsConnected: true }; }
        }
    }

    public string? CurrentStatusDetail
    {
        get
        {
            lock (_gate) { return _statusDetail; }
        }
    }

    public CollabLaunchEvidence? LaunchedEvidence
    {
        get
        {
            lock (_gate) { return _session is { IsConnected: true } ? _launchedEvidence : null; }
        }
    }

    public string? LaunchedWorkingDirectory => LaunchedEvidence?.WorkingDirectory;
    public string? LaunchedAccountId => LaunchedEvidence?.AccountId;
    public string? LaunchedBackendRef => LaunchedEvidence?.BackendRef;
    public string? LaunchedAccountDirectory => LaunchedEvidence?.AccountDirectory;
    public string? ActiveModelId
    {
        get
        {
            lock (_gate) { return Blank(_composer.Model) ?? _selectedModelId; }
        }
    }
    public string? ActiveEffortId
    {
        get
        {
            lock (_gate) { return Blank(_composer.Effort) ?? _selectedEffortId; }
        }
    }
    public long? CurrentSessionGeneration => Volatile.Read(ref _sessionGeneration);
    public bool TracksActiveTurn => true;
    public bool HasActiveTurn => IsTurnActive;
    public bool TracksActiveDelivery => true;
    public bool SupportsExactDeliveryWithdrawal => true;

    public CollabTurnRef? ActiveCollabTurn
    {
        get
        {
            lock (_gate)
            {
                if (!_isTurnActive || _activePrompt is null) return null;
                var p = _activePrompt;
                if (string.IsNullOrWhiteSpace(p.CollabThreadId) && string.IsNullOrWhiteSpace(p.CollabTaskId) && string.IsNullOrWhiteSpace(p.CollabDeliveryId))
                {
                    return null;
                }
                return new CollabTurnRef(p.CollabThreadId, p.CollabTaskId, p.CollabDeliveryId);
            }
        }
    }

    public string? ActiveTurnDeliveryId
    {
        get
        {
            lock (_gate) { return _isTurnActive ? _activePrompt?.CollabDeliveryId : null; }
        }
    }

    public IReadOnlyList<AgentGuiPendingApproval> PendingApprovals
    {
        get
        {
            lock (_gate)
            {
                if (_pendingPermissions.Count == 0) return [];
                var list = new List<AgentGuiPendingApproval>(_pendingPermissions.Count);
                foreach (var p in _pendingPermissions.Values)
                {
                    if (!p.Approval.IsResolved) list.Add(p.Approval);
                }
                return list;
            }
        }
    }

    public Task<bool> DeliverPromptAsync(
        string text,
        IEnumerable<string>? attachments,
        string? opId,
        string? permissionOverride,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested) return Task.FromResult(false);
        var attachmentList = attachments?.Where(static a => !string.IsNullOrWhiteSpace(a)).ToList();
        if (string.IsNullOrWhiteSpace(text) && (attachmentList is null || attachmentList.Count == 0))
        {
            return Task.FromResult(false);
        }

        return EnqueueInternalAsync(
            text ?? "",
            attachmentList,
            immediate: false,
            operationId: Blank(opId),
            collabThreadId: null,
            collabTaskId: null,
            collabDeliveryId: null,
            permissionOverride: Blank(permissionOverride));
    }

    public void CancelActiveTurn() => _ = CancelTurnAsync();

    public Task<bool> DeliverCollabPromptAsync(
        string promptText,
        string? threadId = null,
        string? taskId = null,
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested || string.IsNullOrWhiteSpace(promptText))
        {
            return Task.FromResult(false);
        }
        return EnqueueInternalAsync(
            promptText,
            attachments: null,
            immediate: false,
            operationId: Blank(taskId),
            collabThreadId: Blank(threadId),
            collabTaskId: Blank(taskId),
            collabDeliveryId: null,
            permissionOverride: null);
    }

    public Task<bool> DeliverCollabPromptAsync(CollabDeliveryRequest request, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested || string.IsNullOrWhiteSpace(request.PromptText))
        {
            return Task.FromResult(false);
        }
        if (request.ShouldCommit is not null && !request.ShouldCommit())
        {
            return Task.FromResult(false);
        }
        return EnqueueInternalAsync(
            request.PromptText,
            attachments: null,
            immediate: false,
            operationId: Blank(request.TaskId) ?? Blank(request.DeliveryId),
            collabThreadId: Blank(request.ThreadId),
            collabTaskId: Blank(request.TaskId),
            collabDeliveryId: Blank(request.DeliveryId),
            permissionOverride: null);
    }

    public int CancelQueuedCollabPrompts(string? threadId = null, string? taskId = null) =>
        CancelQueuedCollabPrompts(new CollabTurnRef(threadId, taskId));

    public int CancelQueuedCollabPrompts(CollabTurnRef target)
    {
        AcpUpdateMessage? update = null;
        int removed;
        lock (_gate)
        {
            if (_queuedPrompts.Count == 0) return 0;
            removed = _queuedPrompts.RemoveAll(q => MatchesCollabTarget(q, target));
            if (removed > 0 && _subscribers.Count > 0)
            {
                update = BuildQueueUpdateLocked();
            }
        }
        if (update is not null) Broadcast(update);
        return removed;
    }

    public Task CancelActiveTurnAsync() => CancelTurnAsync();

    public Task CancelActiveTurnAsync(CollabTurnRef target)
    {
        if (!target.HasIdentity)
        {
            return CancelTurnAsync();
        }
        bool matches;
        lock (_gate)
        {
            matches = _isTurnActive && _activePrompt is not null && MatchesCollabTarget(_activePrompt, target);
        }
        return matches ? CancelTurnAsync() : Task.CompletedTask;
    }

    public string ReadRecentSummary(int maxTurns = 5)
    {
        var limit = Math.Clamp(maxTurns, 1, 20);
        lock (_gate)
        {
            if (_entries.Count == 0) return "";
            var sb = new StringBuilder();
            var start = Math.Max(0, _entries.Count - (limit * 2));
            for (var i = start; i < _entries.Count; i++)
            {
                var entry = _entries[i];
                if (entry.Kind == AcpEntryKinds.User && !string.IsNullOrWhiteSpace(entry.Text))
                {
                    sb.Append("User: ").AppendLine(TruncateText(entry.Text, 800));
                }
                else if (entry.Kind == AcpEntryKinds.Assistant)
                {
                    var text = ExtractFinalMarkdown(entry);
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        sb.Append("Assistant: ").AppendLine(TruncateText(text, 1200));
                    }
                }
            }
            return sb.ToString().Trim();
        }
    }

    public void SetPermissionMode(string permissionMode)
    {
        if (string.IsNullOrWhiteSpace(permissionMode)) return;
        _ = SetOptionAsync(new AcpSetOptionMessage
        {
            ItemId = _item.Id,
            Kind = AcpOptionKinds.Permission,
            Value = permissionMode,
        });
    }

    public async Task ReconnectAsync(bool clearResumeSession = false)
    {
        IAcpSession? oldSession;
        lock (_gate)
        {
            if (_disposed) return;
            if (clearResumeSession)
            {
                _resumeSessionId = null;
                _contextUsed = 0;
                _contextSize = 0;
            }
            if (_connectTask is not null)
            {
                return;
            }
            oldSession = _session;
            _session = null;
        }

        if (oldSession is not null)
        {
            oldSession.EventReceived -= OnRuntimeEvent;
            try { await oldSession.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        DisposeSessionMcpLeases();
        EnsureConnectStarted();
    }

    public Task PrepareFreshSessionRetryAsync() => ReconnectAsync(clearResumeSession: true);

    public ConversationContextUsage GetContextUsage()
    {
        lock (_gate)
        {
            var supportsCompaction = _session is null
                || _session.Initialized?.AgentCapabilities.SessionCapabilities.SupportsCompaction == true
                || !string.IsNullOrEmpty(_session.Dialect.CompactCommand)
                || _availableCommands.Count == 0
                || _availableCommands.Any(c =>
                    string.Equals(c.Name, "compact", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(c.Name, "compress", StringComparison.OrdinalIgnoreCase));
            return new ConversationContextUsage(_contextUsed, _contextSize, supportsCompaction);
        }
    }

    public List<BotGroupFileChange> ExtractLiveFileChanges(bool latestTurnOnly)
    {
        var result = new List<BotGroupFileChange>();
        var byPath = new Dictionary<string, BotGroupFileChange>(StringComparer.OrdinalIgnoreCase);
        lock (_gate)
        {
            var start = 0;
            if (latestTurnOnly)
            {
                start = _entries.Count;
                for (var i = _entries.Count - 1; i >= 0; i--)
                {
                    if (_entries[i].Kind == AcpEntryKinds.Assistant)
                    {
                        start = i;
                        break;
                    }
                }
            }
            for (var i = start; i < _entries.Count; i++)
            {
                var entry = _entries[i];
                if (entry.Kind != AcpEntryKinds.Assistant || entry.Tools is not { Count: > 0 } tools) continue;
                for (var j = 0; j < tools.Count; j++)
                {
                    var tc = tools[j];
                    if (string.IsNullOrWhiteSpace(tc.Path)) continue;
                    var hasDiff = tc.Diff is { Count: > 0 } || tc.Added > 0 || tc.Removed > 0;
                    if (!hasDiff && tc.Kind is not ("edit" or "write" or "create" or "delete" or "move")) continue;
                    var path = tc.Path.Trim();
                    var kind = tc.Kind is "delete" or "move" or "create"
                        ? tc.Kind
                        : tc.Kind == "write" ? "create" : "edit";
                    if (byPath.TryGetValue(path, out var existing))
                    {
                        existing.Kind = kind;
                        existing.AddedLines += tc.Added;
                        existing.RemovedLines += tc.Removed;
                    }
                    else
                    {
                        var fc = new BotGroupFileChange
                        {
                            Path = path,
                            Kind = kind,
                            AddedLines = tc.Added,
                            RemovedLines = tc.Removed,
                        };
                        byPath[path] = fc;
                        result.Add(fc);
                    }
                }
            }
        }
        return result;
    }

    public (bool IsStreaming, string? CurrentToolTitle, int ToolCallCount) GetLiveTurnSummary(bool includeToolTitle)
    {
        lock (_gate)
        {
            for (var i = _entries.Count - 1; i >= 0; i--)
            {
                var entry = _entries[i];
                if (entry.Kind != AcpEntryKinds.Assistant) continue;
                var tools = entry.Tools;
                var count = tools?.Count ?? 0;
                string? title = null;
                if ((includeToolTitle || entry.IsStreaming) && tools is { Count: > 0 })
                {
                    AcpToolMessage? active = null;
                    for (var j = tools.Count - 1; j >= 0; j--)
                    {
                        if (string.Equals(tools[j].Status, "in_progress", StringComparison.OrdinalIgnoreCase))
                        {
                            active = tools[j];
                            break;
                        }
                    }
                    active ??= tools[^1];
                    title = Blank(active.Title) ?? Blank(active.Path);
                }
                return (entry.IsStreaming, title, count);
            }
            return (false, null, 0);
        }
    }

    public IReadOnlyList<BotGroupTraceStep> GetGroupTraceSteps()
    {
        var steps = new List<BotGroupTraceStep>();
        lock (_gate)
        {
            var assistantIndices = new List<int>(2);
            for (var i = _entries.Count - 1; i >= 0 && assistantIndices.Count < 2; i--)
            {
                if (_entries[i].Kind == AcpEntryKinds.Assistant) assistantIndices.Add(i);
            }
            assistantIndices.Reverse();
            var seq = 0;
            foreach (var idx in assistantIndices)
            {
                var entry = _entries[idx];
                if (!string.IsNullOrWhiteSpace(entry.Thought))
                {
                    seq++;
                    var thought = entry.Thought.Trim();
                    if (thought.Length > 1200) thought = thought[..1200] + "…";
                    steps.Add(new BotGroupTraceStep(
                        $"thought-{seq}",
                        IsThought: true,
                        Title: "Thinking",
                        StatusLabel: entry.IsStreaming ? "Running" : "Done",
                        Body: thought,
                        IsRunning: entry.IsStreaming,
                        IsFailed: false));
                }
                if (entry.Tools is { Count: > 0 } tools)
                {
                    for (var j = 0; j < tools.Count; j++)
                    {
                        seq++;
                        var tool = tools[j];
                        var running = string.Equals(tool.Status, "in_progress", StringComparison.OrdinalIgnoreCase);
                        var failed = string.Equals(tool.Status, "failed", StringComparison.OrdinalIgnoreCase)
                            || (tool.ExitCode is { } code && code != 0);
                        var body = Blank(tool.Command) ?? Blank(tool.Path) ?? Blank(tool.Output) ?? "";
                        if (body.Length > 600) body = body[..600] + "…";
                        steps.Add(new BotGroupTraceStep(
                            $"tool-{seq}",
                            IsThought: false,
                            Title: Blank(tool.Title) ?? tool.Kind,
                            StatusLabel: running ? "Running" : failed ? "Failed" : "Done",
                            Body: body,
                            IsRunning: running,
                            IsFailed: failed));
                    }
                }
            }
        }
        return steps;
    }

    private Task<bool> EnqueueInternalAsync(
        string text,
        List<string>? attachments,
        bool immediate,
        string? operationId,
        string? collabThreadId,
        string? collabTaskId,
        string? collabDeliveryId,
        string? permissionOverride)
    {
        var queuedItem = new QueuedPromptItem(
            Id: $"q{Interlocked.Increment(ref _queueSeq)}",
            Text: text,
            Attachments: attachments,
            OperationId: operationId,
            CollabThreadId: collabThreadId,
            CollabTaskId: collabTaskId,
            CollabDeliveryId: collabDeliveryId,
            PermissionOverride: permissionOverride);

        var needsConnect = false;
        var cancelActive = false;
        AcpUpdateMessage? queueUpdate = null;

        lock (_gate)
        {
            if (_disposed)
            {
                return Task.FromResult(false);
            }

            if (immediate && _isTurnActive)
            {
                _queuedPrompts.Insert(0, queuedItem);
                cancelActive = true;
            }
            else
            {
                _queuedPrompts.Add(queuedItem);
            }

            if (_subscribers.Count > 0)
            {
                queueUpdate = BuildQueueUpdateLocked();
            }

            if (_session is null or { IsConnected: false } && _connectTask is null)
            {
                needsConnect = true;
            }
        }

        if (queueUpdate is not null) Broadcast(queueUpdate);
        if (cancelActive) _ = CancelTurnAsync();
        if (needsConnect) EnsureConnectStarted();
        else EnsurePumpStarted();

        return Task.FromResult(true);
    }

    private static bool MatchesCollabTarget(QueuedPromptItem item, CollabTurnRef target)
    {
        if (!string.IsNullOrWhiteSpace(target.DeliveryId))
        {
            return string.Equals(item.CollabDeliveryId, target.DeliveryId, StringComparison.Ordinal);
        }
        var matchThread = !string.IsNullOrWhiteSpace(target.ThreadId)
            && string.Equals(item.CollabThreadId, target.ThreadId, StringComparison.Ordinal);
        var matchTask = !string.IsNullOrWhiteSpace(target.TaskId)
            && (string.Equals(item.CollabTaskId, target.TaskId, StringComparison.Ordinal)
                || string.Equals(item.OperationId, target.TaskId, StringComparison.Ordinal));
        return matchThread || matchTask;
    }

    private static string? ExtractFinalMarkdown(AcpEntryMessage entry)
    {
        if (entry.Blocks is { Count: > 0 } blocks)
        {
            for (var i = blocks.Count - 1; i >= 0; i--)
            {
                if (string.Equals(blocks[i].Kind, AcpBlockKinds.Markdown, StringComparison.Ordinal)
                    && !string.IsNullOrWhiteSpace(blocks[i].Text))
                {
                    return blocks[i].Text;
                }
            }
        }
        return Blank(entry.Text);
    }

    private void DisposeSessionMcpLeases()
    {
        List<IDisposable> toDispose;
        lock (_gate)
        {
            if (_sessionMcpLeases.Count == 0) return;
            toDispose = [.. _sessionMcpLeases];
            _sessionMcpLeases.Clear();
        }
        for (var i = 0; i < toDispose.Count; i++)
        {
            try { toDispose[i].Dispose(); } catch { }
        }
    }
}
