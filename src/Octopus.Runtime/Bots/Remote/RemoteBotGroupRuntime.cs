using System.Collections.Concurrent;
using System.Threading.Channels;
using Octopus.Acp.Protocol;
using Octopus.App.Bots.Groups;
using Octopus.App.Remote;
using Octopus.Platform;
using Octopus.Remote.Protocol;

namespace Octopus.App.Bots.Remote;

/// <summary>
/// Runs group members through the existing paired ACP connection. Each logical member session owns a separate
/// persisted host chat. The legacy protocol has no operation id or queued-prompt withdrawal: ambiguous sends are
/// never retried, group turns wait in a per-member client queue, and an unexpected user turn fails instead of borrowing its response.
/// </summary>
public sealed class RemoteBotGroupRuntime : IBotGroupRemoteRuntime, IDisposable
{
    private readonly Func<string, CancellationToken, Task<IRemoteBotGroupPeer>> _connect;
    private readonly RemoteBotGroupSessionStore _store;
    private readonly ConcurrentDictionary<(string Host, string Bot, string Chat), MemberQueue> _queues = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TimeSpan _turnTimeout;
    private readonly TimeSpan _pollInterval;

    public RemoteBotGroupRuntime(RemoteClientRuntime runtime, IAppPaths paths)
        : this(async (host, ct) => new RemoteBotGroupPeer(await runtime.ConnectAsync(host).WaitAsync(ct).ConfigureAwait(false)),
            Path.Combine(paths.DataDirectory, "remote", "group-sessions"), TimeSpan.FromMinutes(30), TimeSpan.FromSeconds(5))
    {
    }

    internal RemoteBotGroupRuntime(Func<string, CancellationToken, Task<IRemoteBotGroupPeer>> connect, string folder,
        TimeSpan turnTimeout, TimeSpan? pollInterval = null)
    {
        _connect = connect;
        _store = new RemoteBotGroupSessionStore(folder);
        _turnTimeout = turnTimeout;
        _pollInterval = pollInterval ?? TimeSpan.FromSeconds(5);
    }

    public event Action<string, string, string>? InspectorRequested;

    public string? ResolveChatId(string hostId, string botId, string logicalChatId) => _store.Read(hostId, botId, logicalChatId)?.ActualChatId;

    public void OpenInspector(string hostId, string botId, string chatId)
    {
        if (ResolveChatId(hostId, botId, chatId) is { } actual) InspectorRequested?.Invoke(hostId, botId, actual);
    }

    public async Task<bool> DeliverAsync(BotGroupRemoteTurn turn, BotGroupRemoteCallbacks callbacks, CancellationToken cancellationToken = default)
    {
        _lifetime.Token.ThrowIfCancellationRequested();
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(turn.Prompt) || string.IsNullOrWhiteSpace(turn.OperationId))
        {
            throw new ArgumentException("A remote group turn requires a prompt and an operation id.", nameof(turn));
        }
        var key = (turn.HostId, turn.BotId, turn.ChatId);
        var queue = _queues.GetOrAdd(key, _ => new MemberQueue(turn.GroupId, turn.ThreadId));
        Run run;
        bool queued;
        // Admission is synchronous so the group's Stop watermark and this queue share the same ordering.
        lock (queue)
        {
            if (queue.GroupId != turn.GroupId || queue.ThreadId != turn.ThreadId)
            {
                throw new InvalidOperationException("This remote member session already belongs to a different group room.");
            }
            if (queue.Admitted.TryGetValue(turn.OperationId, out var existing))
            {
                if (!existing.Matches(turn)) throw new InvalidOperationException("A group operation id was reused for a different prompt.");
                return true;
            }
            if (queue.Withdrawn.Contains(turn.OperationId)) throw new InvalidOperationException("This queued group turn was already cancelled.");
            run = new Run(this, turn, callbacks, cancellationToken);
            queue.Admitted.Add(turn.OperationId, run);
            queued = queue.Active is not null;
            if (queued) queue.Waiting.AddLast(run);
            else queue.Active = run;
        }
        run.RegisterQueueCancellation(() => CancelWaiting(queue, run));
        if (queued) return true;
        try
        {
            await run.StartAsync().ConfigureAwait(false);
            _ = ObserveAsync(queue, run);
            return true;
        }
        catch
        {
            await run.CancelIfSentAsync().ConfigureAwait(false);
            Advance(queue, run);
            throw;
        }
    }

    private async Task ObserveAsync(MemberQueue queue, Run run)
    {
        // Completion callbacks may need the group lock held by DeliverAsync's caller.
        await Task.Yield();
        try { await run.ObserveAsync().ConfigureAwait(false); }
        finally
        {
            Advance(queue, run);
        }
    }

    private async Task StartQueuedAsync(MemberQueue queue, Run run)
    {
        await Task.Yield();
        try
        {
            try { await run.StartAsync(waitForPreviousTurn: true).ConfigureAwait(false); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                var cancellation = await run.CancelIfSentAsync().ConfigureAwait(false);
                await run.RejectAsync(error, cancellation).ConfigureAwait(false);
                return;
            }
            await run.ObserveAsync().ConfigureAwait(false);
        }
        finally { Advance(queue, run); }
    }

    private void Advance(MemberQueue queue, Run finished)
    {
        Run? next = null;
        lock (queue)
        {
            if (ReferenceEquals(queue.Active, finished))
            {
                queue.Active = null;
                queue.Admitted.Remove(finished.OperationId);
                if (queue.Waiting.First is { } first)
                {
                    next = first.Value;
                    queue.Waiting.RemoveFirst();
                    queue.Active = next;
                }
            }
        }
        finished.Dispose();
        if (next is not null) _ = StartQueuedAsync(queue, next);
    }

    private static void CancelWaiting(MemberQueue queue, Run run)
    {
        lock (queue)
        {
            if (!queue.Waiting.Remove(run)) return;
            queue.Admitted.Remove(run.OperationId);
            queue.Withdrawn.Add(run.OperationId);
        }
        _ = SettleWithdrawnAsync(run);
    }

    private static async Task SettleWithdrawnAsync(Run run)
    {
        // Stop holds the group lock; its completion callback must run after returning from cancellation.
        await Task.Yield();
        try { await run.RejectAsync(new OperationCanceledException(), "").ConfigureAwait(false); }
        finally { run.Dispose(); }
    }

    public Task StopAsync(string hostId, string botId, string chatId, string roomKey, CancellationToken cancellationToken = default)
    {
        if (_queues.TryGetValue((hostId, botId, chatId), out var queue))
        {
            Run[] affected;
            lock (queue) affected = queue.Admitted.Values.Where(run => run.RoomKey == roomKey).ToArray();
            foreach (var run in affected) run.Stop();
        }
        // Do not await Settled here: the caller may hold the group lock needed by that callback.
        return Task.CompletedTask;
    }

    public void Dispose() => _lifetime.Cancel();

    private sealed class MemberQueue(string groupId, string? threadId)
    {
        public string GroupId { get; } = groupId;
        public string? ThreadId { get; } = threadId;
        public Run? Active;
        public LinkedList<Run> Waiting { get; } = [];
        public Dictionary<string, Run> Admitted { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Withdrawn { get; } = new(StringComparer.Ordinal);
    }

    private sealed class Run : IDisposable
    {
        private readonly RemoteBotGroupRuntime _owner;
        private readonly BotGroupRemoteTurn _turn;
        private readonly BotGroupRemoteCallbacks _callbacks;
        private readonly CancellationTokenSource _cancel;
        private readonly CancellationToken _callerCancellation;
        private CancellationTokenRegistration _queueCancellation;
        private readonly Channel<AcpUpdateMessage> _updates = Channel.CreateBounded<AcpUpdateMessage>(new BoundedChannelOptions(512)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
        });
        private readonly RemoteBotTimeline _timeline = new();
        private readonly HashSet<string> _baseline = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, byte> _responding = new(StringComparer.Ordinal);
        private IRemoteBotGroupPeer? _peer;
        private string? _chatId;
        private string? _userId;
        private string? _assistantId;
        private string? _preview;
        private string _approvalSignature = "";
        private bool _sent;
        private bool _stopped;
        private bool _foreignTurn;
        private int _disposed;

        public Run(RemoteBotGroupRuntime owner, BotGroupRemoteTurn turn, BotGroupRemoteCallbacks callbacks, CancellationToken ct)
        {
            (_owner, _turn, _callbacks) = (owner, turn, callbacks);
            _callerCancellation = ct;
            _cancel = CancellationTokenSource.CreateLinkedTokenSource(owner._lifetime.Token, ct);
        }

        public string RoomKey => $"bot-group:{_turn.GroupId}:{_turn.ThreadId ?? "main"}";
        public string OperationId => _turn.OperationId;
        public bool Matches(BotGroupRemoteTurn turn) => _turn.Prompt == turn.Prompt && _turn.GroupId == turn.GroupId && _turn.ThreadId == turn.ThreadId;
        public void RegisterQueueCancellation(Action cancel) => _queueCancellation = _cancel.Token.Register(cancel);

        public async Task StartAsync(bool waitForPreviousTurn = false)
        {
            var ct = _cancel.Token;
            ct.ThrowIfCancellationRequested();
            // Waiting behind another member turn does not consume this turn's execution time limit.
            _cancel.CancelAfter(_owner._turnTimeout);
            var state = _owner._store.Read(_turn.HostId, _turn.BotId, _turn.ChatId);
            state?.Validate(_turn);
            _peer = await _owner._connect(_turn.HostId, ct).ConfigureAwait(false);
            if (!_peer.SupportsExecution) throw new NotSupportedException("The member host must support Bots and ACP GUI conversations.");
            await ValidateBotAsync(null, ct).ConfigureAwait(false);
            if (state is null)
            {
                var chat = await _peer.CreateChatAsync(_turn.BotId, $"{_turn.GroupName} · {_turn.BotName} · Group", ct).ConfigureAwait(false);
                CheckChat(chat);
                state = new RemoteBotGroupSessionState
                {
                    HostId = _turn.HostId,
                    BotId = _turn.BotId,
                    LogicalChatId = _turn.ChatId,
                    ActualChatId = chat.Id,
                    GroupId = _turn.GroupId,
                    ThreadId = _turn.ThreadId,
                };
                // A lost create response can leave an unused chat, but can never cause a duplicate prompt.
                _owner._store.Save(state);
            }
            _chatId = state.ActualChatId;
            var opened = await _peer.OpenChatAsync(_turn.BotId, _chatId, ct).ConfigureAwait(false);
            CheckChat(opened);
            _peer.Updated += OnUpdated;
            await RefreshAsync(ct).ConfigureAwait(false);
            while (_timeline.State == AcpStates.Connecting
                || (waitForPreviousTurn && _timeline.QueuedCount == 0 && _timeline.State is AcpStates.Working or AcpStates.Waiting))
            {
                await ReadAsync(ct).ConfigureAwait(false);
            }
            // Starting an agent can take time. Recheck live pause/deletion/agent changes before sending.
            await ValidateBotAsync(opened.AgentId, ct).ConfigureAwait(false);
            await RefreshAsync(ct).ConfigureAwait(false);
            if (_timeline.State != AcpStates.Ready || _timeline.QueuedCount != 0 || PendingCards().Count > 0)
            {
                throw new InvalidOperationException(_timeline.Error ?? "The dedicated member conversation is busy or awaiting approval. Inspect it before retrying.");
            }
            _baseline.UnionWith(_timeline.Entries.Select(e => e.Id));
            ct.ThrowIfCancellationRequested();
            state.AttemptedOperations.Add(_turn.OperationId);
            _owner._store.Save(state);
            ct.ThrowIfCancellationRequested();
            _sent = true;
            await _peer.PromptAsync(_chatId, _turn.Prompt, ct).ConfigureAwait(false);
        }

        private async Task ValidateBotAsync(string? chatAgentId, CancellationToken ct)
        {
            var bots = _peer!.ListBotsAsync(ct);
            var agents = _peer.ListAgentsAsync(ct);
            await Task.WhenAll(bots, agents).ConfigureAwait(false);
            var bot = bots.Result.FirstOrDefault(b => b.Id == _turn.BotId)
                ?? throw new InvalidOperationException("The remote Bot no longer exists.");
            if (bot.IsPaused) throw new InvalidOperationException("The remote Bot is paused.");
            if (!agents.Result.Any(a => a.Id == bot.AgentId && a.SupportsAcp && a.DefaultSurface == ItemSurfaces.Gui)
                || (chatAgentId is not null && !agents.Result.Any(a => a.Id == chatAgentId && a.SupportsAcp && a.DefaultSurface == ItemSurfaces.Gui)))
            {
                throw new NotSupportedException("The remote Bot's current agent must support ACP GUI conversations.");
            }
        }

        private static void CheckChat(BotChatMessage chat)
        {
            if (string.IsNullOrWhiteSpace(chat.Id) || chat.Surface != ItemSurfaces.Gui)
            {
                throw new NotSupportedException("The remote group member requires a GUI agent conversation.");
            }
        }

        private void OnUpdated(AcpUpdateMessage update)
        {
            if (update.ItemId == _chatId) _updates.Writer.TryWrite(update);
        }

        private async Task RefreshAsync(CancellationToken ct)
        {
            // Reattach also repairs a missed update or another view detaching this same item on the shared connection.
            _timeline.Reset();
            while (true)
            {
                var snapshot = await _peer!.AttachAsync(_chatId!, ct).ConfigureAwait(false);
                if (snapshot.ItemId != _chatId) throw new InvalidDataException("The host returned a different member conversation.");
                _timeline.ApplySnapshot(snapshot);
                while (_updates.Reader.TryRead(out var update))
                {
                    if (!_timeline.Apply(update)) break;
                }
                if (_timeline.HasSnapshot) return;
            }
        }

        private async Task ReadAsync(CancellationToken ct)
        {
            using var poll = CancellationTokenSource.CreateLinkedTokenSource(ct);
            poll.CancelAfter(_owner._pollInterval);
            var available = _updates.Reader.WaitToReadAsync(poll.Token).AsTask();
            var finished = await Task.WhenAny(available, _peer!.Completion).ConfigureAwait(false);
            if (finished == _peer.Completion)
            {
                throw new IOException("The member host disconnected. Its turn may still be running; the prompt will not be resent.");
            }
            try { await available.ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                await RefreshAsync(ct).ConfigureAwait(false);
                return;
            }
            while (_updates.Reader.TryRead(out var update))
            {
                if (!_timeline.Apply(update))
                {
                    await RefreshAsync(ct).ConfigureAwait(false);
                    break;
                }
            }
        }

        public async Task ObserveAsync()
        {
            string? text = null;
            string? error = null;
            var cancelled = false;
            try
            {
                while (true)
                {
                    await ReadAsync(_cancel.Token).ConfigureAwait(false);
                    if (Evaluate() is { } result)
                    {
                        (text, error) = result;
                        break;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                cancelled = _stopped || _owner._lifetime.IsCancellationRequested || _callerCancellation.IsCancellationRequested;
                error = cancelled ? "The remote group turn was stopped." : "The remote group turn timed out.";
                error += await CancelIfSentAsync().ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                error = e.Message;
                error += await CancelIfSentAsync().ConfigureAwait(false);
            }
            finally
            {
                _callbacks.ApprovalChanged(null);
            }
            await _callbacks.Settled(text, cancelled, error).ConfigureAwait(false);
        }

        public Task RejectAsync(Exception error, string cancellationDetail)
        {
            var cancelled = error is OperationCanceledException && (_stopped || _owner._lifetime.IsCancellationRequested || _callerCancellation.IsCancellationRequested);
            var message = cancelled
                ? _sent ? "The remote group turn was stopped while sending; inspect its conversation to confirm the outcome."
                    : "The queued remote group turn was stopped before it was sent."
                : error is OperationCanceledException
                    ? _sent ? "The remote group turn timed out while sending; its prompt will not be resent."
                        : "The queued remote group turn timed out before it could be sent."
                : error.Message;
            _callbacks.ApprovalChanged(null);
            return _callbacks.Settled(null, cancelled, message + cancellationDetail);
        }

        private static string? Tail(string? text, int max)
        {
            if (text is null || text.Length <= max) return text;
            var start = text.Length - (max - 1);
            if (char.IsLowSurrogate(text[start])) start++;
            return "…" + text[start..];
        }

        private (string? Text, string? Error)? Evaluate()
        {
            var fresh = _timeline.Entries.Where(e => !_baseline.Contains(e.Id)).ToList();
            foreach (var user in fresh.Where(e => e.Kind == AcpEntryKinds.User))
            {
                if (_userId == user.Id) continue;
                var expected = Tail(_turn.Prompt.Trim(), AcpLimits.TextChars);
                // Use the same clipping rule as the host, including its ellipsis and surrogate handling.
                if (_userId is not null || user.Text != expected)
                {
                    _foreignTurn = true;
                    throw new InvalidOperationException("Another prompt appeared in the dedicated member conversation. Its response cannot be assigned to this group turn.");
                }
                _userId = user.Id;
            }
            if (_timeline.QueuedCount > 0)
            {
                throw new InvalidOperationException("The member host queued a prompt. This host version cannot withdraw queued prompts; inspect its conversation before continuing.");
            }
            if (_timeline.State == AcpStates.Error) return (null, _timeline.Error ?? "The remote member agent failed.");
            if (_userId is null) return null;
            var userIndex = fresh.FindIndex(e => e.Id == _userId);
            var assistant = fresh.Skip(userIndex + 1).FirstOrDefault(e => e.Kind == AcpEntryKinds.Assistant);
            if (assistant is not null)
            {
                if (_assistantId is not null && _assistantId != assistant.Id)
                {
                    throw new InvalidOperationException("The member host replaced the active response; inspect its conversation.");
                }
                _assistantId = assistant.Id;
                if (assistant.Text != _preview)
                {
                    _preview = assistant.Text;
                    _callbacks.Streaming(_preview ?? "");
                }
            }
            PublishApprovals();
            if (_timeline.State != AcpStates.Ready || assistant is null || assistant.IsStreaming || PendingCards().Count > 0) return null;
            if (!string.IsNullOrWhiteSpace(assistant.ErrorText)) return (null, assistant.ErrorText);
            // No invented fallback reply: a tool-only/empty turn is not a successful group answer.
            return string.IsNullOrWhiteSpace(assistant.Text)
                ? (null, "The remote member finished without a text reply. Inspect its tools and conversation.")
                : (assistant.Text, null);
        }

        private List<AcpEntryMessage> PendingCards() => _timeline.Entries.Where(e =>
            e.Permission is { IsResolved: false } || e.Question is { IsResolved: false }).ToList();

        private void PublishApprovals()
        {
            var cards = PendingCards().Where(e => !_baseline.Contains(e.Id)).ToList();
            var signature = string.Join('\n', cards.Select(e => e.Id));
            if (signature == _approvalSignature) return;
            _approvalSignature = signature;
            _callbacks.ApprovalChanged(null);
            foreach (var entry in cards)
            {
                var permission = entry.Permission;
                _callbacks.ApprovalChanged(new BotGroupRemoteApproval(
                    $"{_turn.OperationId}:{entry.Id}", permission?.Title ?? entry.Question?.Title ?? "Question",
                    permission?.Detail, permission?.Warning ?? (entry.Question is null ? null : "Open the member conversation to answer this question."),
                    permission?.Options.Select(o => new AcpPermissionOption { OptionId = o.Id, Name = o.Label, Kind = o.Detail ?? "" }).ToList() ?? [],
                    option => Respond(entry, option)));
            }
        }

        private bool Respond(AcpEntryMessage entry, string? option)
        {
            if (_cancel.IsCancellationRequested || _disposed != 0 || entry.Permission is null
                || (option is not null && entry.Permission.Options.All(o => o.Id != option)) || !_responding.TryAdd(entry.Id, 0))
            {
                return false;
            }
            _ = RespondAsync(entry, option);
            // A synchronous callback cannot confirm an asynchronous RPC. Keep the card until the host resolves it.
            return false;
        }

        private async Task RespondAsync(AcpEntryMessage entry, string? option)
        {
            try
            {
                await _peer!.RespondAsync(new AcpRespondMessage { ItemId = _chatId!, EntryId = entry.Id, OptionId = option }, _cancel.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                // Leave the original card unresolved and retryable. The next snapshot remains authoritative.
            }
            finally { _responding.TryRemove(entry.Id, out _); }
        }

        public void Stop()
        {
            _stopped = true;
            try { _cancel.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        public async Task<string> CancelIfSentAsync()
        {
            if (!_sent || _foreignTurn || _peer is null || _chatId is null) return "";
            if (_peer.Completion.IsCompleted) return " The host is unreachable; cancellation could not be confirmed.";
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try
            {
                await _peer.CancelAsync(_chatId, timeout.Token).ConfigureAwait(false);
                return _timeline.QueuedCount > 0 ? " Queued prompts cannot be withdrawn by this host version." : "";
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                return " Cancellation could not be confirmed: " + e.Message;
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _peer?.Updated -= OnUpdated;
            // ACP attachment is shared per connection/item: detaching here could disconnect an open inspector.
            _queueCancellation.Dispose();
            _cancel.Dispose();
        }
    }
}
