using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Octopus.App.Collab;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Runtime;

namespace Octopus.App.Bots;

/// <summary>
/// The <c>octopus-bot</c> MCP server: lets a bot schedule its own future work through <see cref="BotScheduler"/>, the
/// same way for every agent. Only bot chats get it: tokens are issued for bot chats alone, and every call checks again
/// that the caller is a chat of a bot.
/// </summary>
public sealed class BotScheduleMcpServer : ICollabToolHandler, IDisposable
{
    public const string ServerName = "octopus-bot";

    private const string Instructions =
        "Octopus bot tools. " +
        "Scheduling & Calendar: use schedule_create / schedule_update to run a prompt in this bot later or on a recurring cron schedule " +
        "(reminders, daily reports, periodic checks), optionally bound to a work item (`work_item_id`) with `starts_at`, `ends_at`, `max_runs`, and automatic stop when the work item closes. " +
        "Octopus saves schedules with the bot and delivers each run into this chat, so they survive closing the chat and restarting. Prefer these over any built-in, session-only cron tool. " +
        "Use schedule_list to see schedules, schedule_delete to cancel one, and calendar_list to inspect scheduled tasks and upcoming/past checkpoints. " +
        "Work items: use work_item_create (supports `start_at`, `due_at`, `all_day`, `priority`, `progress`, and inline `follow_up` to create a task + linked schedule atomically), " +
        "work_item_list, work_item_update, work_item_set_status, and work_item_delete to track tasks, progress, schedules, and decisions needing the owner on this bot's Home panel and Calendar. All tools are strictly scoped to this bot.";

    private readonly object _gate = new();
    private Dictionary<string, string> _openChatOwners = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _chatCloseEpochs = new(StringComparer.Ordinal);
    private readonly CollabMcpServer _server;
    private readonly IBotService _bots;
    private readonly BotScheduler _scheduler;
    private readonly Func<Channels.BotChannelRuntime?>? _channelRuntime;
    private readonly TimeProvider _time;
    private bool _disposed;

    public BotScheduleMcpServer(
        IBotService bots,
        BotScheduler scheduler,
        TimeProvider? time = null,
        Func<Channels.BotChannelRuntime?>? channelRuntime = null)
    {
        _bots = bots;
        _scheduler = scheduler;
        _channelRuntime = channelRuntime;
        _time = time ?? TimeProvider.System;
        _server = new CollabMcpServer(ServerName, Instructions, BuildToolSchemas);
        _server.AttachHandler(this);
        RefreshOpenChatsSnapshot(revokedBot: null, revokedChatId: null);
        _bots.Changed += OnBotsChanged;
    }

    public bool Start() => _server.Start();

    /// <summary>The MCP server entry for one open bot chat's ACP session, or null when the chat is closed, unowned, or shutting down.</summary>
    public AcpMcpServerConfig? BuildAcpServerConfig(string chatId) =>
        BuildAcpServerConfigOnUi(chatId, CollabMcpServer.AcpDefaultLeaseId)?.Config;

    private sealed class PendingLeaseHandoff
    {
        private const int StatePending = 0;
        private const int StateDelivered = 1;
        private const int StateCanceled = 2;

        private int _state = StatePending;
        private readonly TaskCompletionSource<(AcpMcpServerConfig Config, IDisposable Lease)?> _tcs =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<(AcpMcpServerConfig Config, IDisposable Lease)?> Task => _tcs.Task;

        public bool IsCanceled => Volatile.Read(ref _state) == StateCanceled;

        public void Cancel(CancellationToken cancellationToken)
        {
            if (Interlocked.CompareExchange(ref _state, StateCanceled, StatePending) == StatePending)
            {
                _tcs.TrySetCanceled(cancellationToken);
            }
        }

        public void Complete((AcpMcpServerConfig Config, IDisposable Lease)? issued)
        {
            if (Interlocked.CompareExchange(ref _state, StateDelivered, StatePending) == StatePending)
            {
                if (!_tcs.TrySetResult(issued))
                {
                    issued?.Lease.Dispose();
                }
            }
            else
            {
                issued?.Lease.Dispose();
            }
        }

        public void Fail(Exception exception)
        {
            if (Interlocked.CompareExchange(ref _state, StateDelivered, StatePending) == StatePending)
            {
                _tcs.TrySetException(exception);
            }
        }
    }

    internal int GetActiveLeaseCount(string chatId) => _server.GetActiveLeaseCount(chatId);

    internal Task<(AcpMcpServerConfig Config, IDisposable Lease)?> TryBuildAcpServerConfigLeaseAsync(
        string chatId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(chatId))
        {
            return Task.FromResult<(AcpMcpServerConfig Config, IDisposable Lease)?>(null);
        }
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<(AcpMcpServerConfig Config, IDisposable Lease)?>(cancellationToken);
        }
        if (HostDispatcher.CheckAccess())
        {
            var issued = BuildAcpServerConfigOnUi(chatId, leaseId: null, cancellationToken);
            if (cancellationToken.IsCancellationRequested)
            {
                issued?.Lease.Dispose();
                return Task.FromCanceled<(AcpMcpServerConfig Config, IDisposable Lease)?>(cancellationToken);
            }
            return Task.FromResult(issued);
        }
        // Inspect IBotService on the owner thread so concurrent bot/chat list mutations cannot throw InvalidOperationException.
        return MarshalLeaseIssuanceAsync(
            ct => BuildAcpServerConfigOnUi(chatId, leaseId: null, ct),
            static (work, ct) => HostDispatcher.InvokeAsync(work, ct),
            cancellationToken);
    }

    internal static async Task<(AcpMcpServerConfig Config, IDisposable Lease)?> MarshalLeaseIssuanceAsync(
        Func<CancellationToken, (AcpMcpServerConfig Config, IDisposable Lease)?> issueOnOwnerThread,
        Func<Action, CancellationToken, Task> scheduleOnOwnerThread,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var handoff = new PendingLeaseHandoff();
        using var registration = cancellationToken.Register(
            static state =>
            {
                var (h, ct) = ((PendingLeaseHandoff, CancellationToken))state!;
                h.Cancel(ct);
            },
            (handoff, cancellationToken));

        Task scheduled;
        try
        {
            scheduled = scheduleOnOwnerThread(() =>
            {
                if (handoff.IsCanceled || cancellationToken.IsCancellationRequested)
                {
                    handoff.Cancel(cancellationToken);
                    return;
                }
                try
                {
                    var issued = issueOnOwnerThread(cancellationToken);
                    handoff.Complete(issued);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    handoff.Cancel(cancellationToken);
                }
                catch (Exception ex)
                {
                    handoff.Fail(ex);
                }
            }, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            handoff.Cancel(cancellationToken);
            throw;
        }
        catch (Exception ex)
        {
            handoff.Fail(ex);
            throw;
        }

        _ = scheduled.ContinueWith(
            static (t, state) =>
            {
                var (h, ct) = ((PendingLeaseHandoff, CancellationToken))state!;
                if (t.IsCanceled)
                {
                    h.Cancel(ct);
                }
                else if (t.IsFaulted && t.Exception is { } agg)
                {
                    h.Fail(agg.InnerException ?? agg);
                }
                else
                {
                    h.Complete(null);
                }
            },
            (handoff, cancellationToken),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        var accepted = await handoff.Task.ConfigureAwait(false);
        if (cancellationToken.IsCancellationRequested)
        {
            accepted?.Lease.Dispose();
            cancellationToken.ThrowIfCancellationRequested();
        }
        return accepted;
    }

    private (AcpMcpServerConfig Config, IDisposable Lease)? BuildAcpServerConfigOnUi(
        string chatId,
        string? leaseId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(chatId) || cancellationToken.IsCancellationRequested) return null;
        var forwarder = ItemLaunchService.ResolveForwarderPath();
        lock (_gate)
        {
            if (_disposed || cancellationToken.IsCancellationRequested || !_openChatOwners.ContainsKey(chatId)) return null;
            var epochBefore = _chatCloseEpochs.GetValueOrDefault(chatId);
            var issued = _server.TryBuildAcpServerConfigLease(chatId, forwarder, leaseId);
            if (issued is null) return null;
            if (_disposed
                || cancellationToken.IsCancellationRequested
                || _chatCloseEpochs.GetValueOrDefault(chatId) != epochBefore
                || !_openChatOwners.ContainsKey(chatId))
            {
                issued.Value.Lease.Dispose();
                return null;
            }
            return issued;
        }
    }

    /// <summary>Revokes all schedule MCP bearer tokens bound to <paramref name="chatId"/>.</summary>
    public void RevokeToken(string chatId)
    {
        if (string.IsNullOrWhiteSpace(chatId)) return;
        lock (_gate)
        {
            _server.RevokeToken(chatId);
        }
    }

    private void OnBotsChanged(object? sender, BotChangedEventArgs e)
    {
        if (e.Kind is not (BotChangeKind.Bots or BotChangeKind.Chats or BotChangeKind.ActiveChat))
        {
            return;
        }
        var removedBot = e.Kind == BotChangeKind.Bots && e.Bot is { } bot && _bots.Bots.All(b => b.Id != bot.Id)
            ? bot
            : null;
        var closedChatId = e.Kind == BotChangeKind.Chats ? e.Chat?.Id : null;
        RefreshOpenChatsSnapshot(removedBot, closedChatId);
    }

    private void RefreshOpenChatsSnapshot(BotDefinition? revokedBot, string? revokedChatId)
    {
        // Build the immutable open-chat snapshot on the mutating/UI thread so background ACP startup calls never
        // enumerate live mutable List<T> collections in JsonBotStore.Current.Bots.
        Dictionary<string, string> next = [with(StringComparer.Ordinal)];
        foreach (var bot in _bots.Bots)
        {
            foreach (var chat in bot.Chats)
            {
                if (IsEligibleChat(chat))
                {
                    next[chat.Id] = bot.Id;
                }
            }
        }

        lock (_gate)
        {
            if (_disposed) return;
            foreach (var (chatId, previousOwner) in _openChatOwners)
            {
                if (!next.TryGetValue(chatId, out var currentOwner)
                    || !string.Equals(previousOwner, currentOwner, StringComparison.Ordinal))
                {
                    BumpChatCloseEpochLocked(chatId);
                    _server.RevokeToken(chatId);
                }
            }
            if (!string.IsNullOrWhiteSpace(revokedChatId) && !next.ContainsKey(revokedChatId))
            {
                BumpChatCloseEpochLocked(revokedChatId);
                _server.RevokeToken(revokedChatId);
            }
            if (revokedBot is not null)
            {
                foreach (var chat in revokedBot.Chats)
                {
                    if (!next.ContainsKey(chat.Id))
                    {
                        BumpChatCloseEpochLocked(chat.Id);
                        _server.RevokeToken(chat.Id);
                    }
                }
            }
            _openChatOwners = next;
        }
    }

    private void BumpChatCloseEpochLocked(string chatId) =>
        _chatCloseEpochs[chatId] = _chatCloseEpochs.GetValueOrDefault(chatId) + 1;
    private static bool IsEligibleChat(BotChat chat) =>
        chat.Status != BotChatStatus.Closed && (chat.IsOpen || chat.Kind == BotChatKind.GroupMember);

    private BotDefinition? FindOpenBotByChatId(string chatId)
    {
        if (string.IsNullOrWhiteSpace(chatId)) return null;
        var bot = _bots.FindBotByChatId(chatId);
        if (bot is null) return null;
        var chat = bot.Chats.FirstOrDefault(c => string.Equals(c.Id, chatId, StringComparison.Ordinal));
        return chat is not null && IsEligibleChat(chat) ? bot : null;
    }

    public async Task<JsonObject> CallToolAsync(string callerItemId, string toolName, JsonObject? arguments, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (HostDispatcher.CheckAccess())
        {
            return await CallOnUiAsync(callerItemId, toolName, arguments).ConfigureAwait(true);
        }
        return await HostDispatcher.InvokeAsync(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return CallOnUiAsync(callerItemId, toolName, arguments);
        }).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    internal Task<JsonObject> CallOnUiAsync(string callerItemId, string toolName, JsonObject? args)
    {
        var bot = FindOpenBotByChatId(callerItemId);
        if (bot is null)
        {
            return Task.FromResult(Error("These tools are only available inside an open Octopus bot chat."));
        }

        try
        {
            return toolName switch
            {
                "schedule_create" => Task.FromResult(Create(bot, callerItemId, args)),
                "schedule_update" => Task.FromResult(UpdateSchedule(bot, args)),
                "schedule_list" => Task.FromResult(List(bot.Id)),
                "schedule_delete" => Task.FromResult(Delete(bot.Id, Str(args, "id"))),
                "calendar_list" => Task.FromResult(ListCalendar(bot, args)),
                "work_item_create" => Task.FromResult(CreateWorkItem(bot, callerItemId, args)),
                "work_item_list" => Task.FromResult(ListWorkItems(bot.Id, args)),
                "work_item_update" => Task.FromResult(UpdateWorkItem(bot.Id, args)),
                "work_item_set_status" => Task.FromResult(SetWorkItemStatus(bot.Id, args)),
                "work_item_delete" => Task.FromResult(DeleteWorkItem(bot.Id, args)),
                "channel_send_file" => ChannelSendFileAsync(callerItemId, args),
                "channel_send_message" => ChannelSendMessageAsync(bot.Id, callerItemId, args),
                "channel_list_conversations" => Task.FromResult(ChannelListConversations(bot.Id)),
                _ => Task.FromResult(Error($"Unknown tool: {toolName}")),
            };
        }
        catch (ArgumentException ex)
        {
            return Task.FromResult(Error(ex.Message));
        }
    }

    private async Task<JsonObject> ChannelSendFileAsync(string chatId, JsonObject? args)
    {
        var path = Str(args, "path");
        if (string.IsNullOrWhiteSpace(path)) return Error("path is required.");
        var runtime = _channelRuntime?.Invoke();
        if (runtime is null) return Error("Channel runtime is unavailable.");
        var (ok, message) = await runtime.SendFileFromAgentAsync(chatId, path, Str(args, "caption")).ConfigureAwait(false);
        return ok ? Text(message) : Error(message);
    }

    private async Task<JsonObject> ChannelSendMessageAsync(string botId, string callerChatId, JsonObject? args)
    {
        var text = Str(args, "text");
        if (string.IsNullOrWhiteSpace(text)) return Error("text is required.");
        var runtime = _channelRuntime?.Invoke();
        if (runtime is null) return Error("Channel runtime is unavailable.");
        var (ok, message) = await runtime.SendProactiveMessageAsync(botId, text, Str(args, "conversation"), callerChatId).ConfigureAwait(false);
        return ok ? Text(message) : Error(message);
    }

    private JsonObject ChannelListConversations(string botId)
    {
        var runtime = _channelRuntime?.Invoke();
        if (runtime is null) return Error("Channel runtime is unavailable.");
        var items = runtime.ListConversationsForBot(botId);
        if (items.Count == 0) return Text("No channel conversations yet.");
        var sb = new StringBuilder();
        foreach (var (bindingName, providerId, conv) in items)
        {
            sb.Append("- [").Append(bindingName).Append("] ")
                .Append(conv.Key)
                .Append(" (").Append(conv.Type).Append(", \"").Append(conv.Title).Append("\")")
                .Append(" last inbound: ").AppendLine(conv.LastInboundAt.ToString("O"));
        }
        return Text(sb.ToString().TrimEnd());
    }

    private JsonObject Create(BotDefinition bot, string chatId, JsonObject? args)
    {
        var prompt = Str(args, "prompt") ?? "";
        var cron = Str(args, "cron");
        var runAt = ParseOptionalTimeArg(args, "run_at");
        var startsAt = ParseOptionalTimeArg(args, "starts_at");
        var endsAt = ParseOptionalTimeArg(args, "ends_at", isEndBoundary: true);
        var maxRuns = Int(args, "max_runs");
        var stopWhenClosed = Bool(args, "stop_when_closed", defaultValue: true);
        var workItemId = ResolveWorkItemRef(bot, Str(args, "work_item_id"));

        var deliverTo = Str(args, "deliver_to");
        var schedule = _scheduler.Create(
            bot.Id,
            prompt,
            cron,
            runAt,
            Str(args, "title"),
            chatId,
            createdBy: "agent",
            deliverToChannel: deliverTo,
            workItemId: workItemId,
            startsAt: startsAt,
            endsAt: endsAt,
            maxRuns: maxRuns,
            stopWhenWorkItemClosed: stopWhenClosed);
        var next = schedule.NextRunAt is { } n ? FormatLocal(n) : "unknown";
        var kind = schedule.IsRecurring ? $"recurring ({schedule.Cron})" : "one-shot";
        var deliverNote = string.IsNullOrWhiteSpace(schedule.DeliverToChannel) ? "" : $" Results will also be pushed to channel conversation \"{schedule.DeliverToChannel}\".";
        var endNote = schedule.EndsAt is { } end ? $" Ends at {FormatLocal(end)}." : "";
        var linkNote = !string.IsNullOrWhiteSpace(schedule.WorkItemId)
            && bot.Items.FirstOrDefault(i => i.Id == schedule.WorkItemId) is { } linked
            ? $" Linked to work item #{linked.Number} \"{linked.Title}\"."
            : "";
        return Text($"Scheduled {kind} run {schedule.Id}. Next run: {next} (local time).{endNote}{linkNote} Octopus will send the prompt into this chat; it is saved with the bot and shown in the bot panel and calendar.{deliverNote} Cancel with schedule_delete id={schedule.Id}.");
    }

    private JsonObject UpdateSchedule(BotDefinition bot, JsonObject? args)
    {
        var id = Str(args, "id")?.Trim();
        if (string.IsNullOrWhiteSpace(id)) return Error("id is required.");

        var hasTitle = HasArg(args, "title");
        var hasPrompt = HasArg(args, "prompt");
        var hasCron = HasArg(args, "cron");
        var hasRunAt = HasArg(args, "run_at");
        var hasStartsAt = HasArg(args, "starts_at");
        var hasEndsAt = HasArg(args, "ends_at");
        var hasMaxRuns = HasArg(args, "max_runs");
        var hasEnabled = HasArg(args, "enabled");
        var hasWorkItem = HasArg(args, "work_item_id");
        var hasStopWhenClosed = HasArg(args, "stop_when_closed");
        var hasDeliverTo = HasArg(args, "deliver_to");

        if (!hasTitle && !hasPrompt && !hasCron && !hasRunAt && !hasStartsAt && !hasEndsAt
            && !hasMaxRuns && !hasEnabled && !hasWorkItem && !hasStopWhenClosed && !hasDeliverTo)
        {
            return Error("Provide at least one field to update.");
        }

        var workItemId = hasWorkItem ? ResolveWorkItemRef(bot, Str(args, "work_item_id"), allowEmpty: true) : null;
        var updated = _scheduler.Update(
            bot.Id,
            id,
            title: hasTitle ? Str(args, "title") : null,
            updateTitle: hasTitle,
            prompt: hasPrompt ? Str(args, "prompt") : null,
            cron: hasCron ? Str(args, "cron") : null,
            updateCron: hasCron,
            runAt: hasRunAt ? ParseOptionalTimeArg(args, "run_at") : null,
            updateRunAt: hasRunAt,
            startsAt: hasStartsAt ? ParseOptionalTimeArg(args, "starts_at") : null,
            updateStartsAt: hasStartsAt,
            endsAt: hasEndsAt ? ParseOptionalTimeArg(args, "ends_at", isEndBoundary: true) : null,
            updateEndsAt: hasEndsAt,
            maxRuns: hasMaxRuns ? Int(args, "max_runs") : null,
            updateMaxRuns: hasMaxRuns,
            enabled: hasEnabled ? Bool(args, "enabled", true) : null,
            workItemId: workItemId,
            updateWorkItemId: hasWorkItem,
            stopWhenWorkItemClosed: hasStopWhenClosed ? Bool(args, "stop_when_closed", true) : null,
            deliverToChannel: hasDeliverTo ? Str(args, "deliver_to") : null,
            updateDeliverToChannel: hasDeliverTo);

        var nextText = updated.NextRunAt is { } n ? $"next {FormatLocal(n)}" : (updated.IsCompleted ? "completed" : "off");
        return Text($"Updated schedule {updated.Id} ({nextText}).");
    }

    private JsonObject List(string botId)
    {
        var bot = _bots.Bots.FirstOrDefault(b => b.Id == botId);
        var schedules = bot?.Schedules ?? [];
        if (schedules.Count == 0) return Text("No schedules.");

        var itemNumbers = bot?.Items.ToDictionary(i => i.Id, i => i.Number, StringComparer.Ordinal)
            ?? new Dictionary<string, int>(StringComparer.Ordinal);
        var sb = new StringBuilder();
        foreach (var s in schedules.OrderBy(s => s.IsCompleted).ThenBy(s => s.IsBuiltIn).ThenBy(s => s.NextRunAt ?? DateTimeOffset.MaxValue))
        {
            sb.Append("- ").Append(s.Id);
            if (s.IsBuiltIn) sb.Append(" [built-in, owner controls it]");
            if (s.IsCompleted) sb.Append(" [completed]");
            sb.Append(s.IsRecurring ? $" cron \"{s.Cron}\"" : $" once at {(s.RunAt is { } at ? FormatLocal(at) : "?")}");
            if (s.StartsAt is { } start) sb.Append($", starts {FormatLocal(start)}");
            if (s.EndsAt is { } end) sb.Append($", ends {FormatLocal(end)}");
            if (s.MaxRuns is { } max) sb.Append($", runs {s.RunCount}/{max}");
            sb.Append(s.Enabled ? (s.NextRunAt is { } n ? $", next {FormatLocal(n)}" : "") : ", off");
            if (!string.IsNullOrWhiteSpace(s.WorkItemId) && itemNumbers.TryGetValue(s.WorkItemId, out var num))
            {
                sb.Append($", work_item #{num}");
            }
            if (s.LastRunStatus is { } status) sb.Append($", last run {status}");
            if (!string.IsNullOrWhiteSpace(s.Title)) sb.Append($", title \"{s.Title}\"");
            sb.Append(": ").AppendLine(Shorten(s.Prompt, 160));
        }
        return Text(sb.ToString().TrimEnd());
    }

    private JsonObject ListCalendar(BotDefinition bot, JsonObject? args)
    {
        var now = _time.GetUtcNow();
        var tz = _time.LocalTimeZone;
        var localToday = TimeZoneInfo.ConvertTime(now, tz).Date;
        var defaultStart = new DateTimeOffset(localToday, tz.GetUtcOffset(localToday));
        var from = ParseOptionalTimeArg(args, "from") ?? defaultStart;
        var to = ParseOptionalTimeArg(args, "to", isEndBoundary: true) ?? from.AddDays(14).AddMinutes(-1);
        if (to < from) return Error("to must be on or after from.");

        var includeCompleted = Bool(args, "include_completed", defaultValue: false);
        var includeBuiltIn = Bool(args, "include_built_in", defaultValue: false);
        var snapshot = BotCalendarProjector.Project(
            [bot],
            new BotCalendarQuery(from, to, tz, bot.Id, includeCompleted, includeBuiltIn),
            now);

        var sb = new StringBuilder();
        sb.AppendLine($"Calendar for {bot.Name} ({FormatLocal(from)} to {FormatLocal(to)}):");

        if (snapshot.ScheduledTasks.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("[Scheduled Tasks]");
            foreach (var bar in snapshot.ScheduledTasks)
            {
                sb.Append("- #").Append(bar.Item.Number)
                    .Append(" [").Append(FormatWorkItemStatus(bar.Item.Status)).Append("] ")
                    .Append(bar.Item.Title)
                    .Append(" | ").Append(FormatLocal(bar.EffectiveStart))
                    .Append(" -> ").Append(FormatLocal(bar.EffectiveEnd));
                if (bar.IsOverdue) sb.Append(" [OVERDUE]");
                if (bar.Item.Progress is { } p) sb.Append($" | progress {p}%");
                sb.AppendLine();

                foreach (var sch in bar.LinkedSchedules)
                {
                    if (!includeBuiltIn && sch.IsBuiltIn) continue;
                    var timing = sch.IsRecurring ? $"cron \"{sch.Cron}\"" : $"once {(sch.RunAt is { } r ? FormatLocal(r) : "?")}";
                    var state = sch.IsCompleted ? "completed" : (sch.Enabled ? (sch.NextRunAt is { } n ? $"next {FormatLocal(n)}" : "on") : "paused");
                    sb.Append("  - schedule ").Append(sch.Id).Append(": ").Append(timing).Append(" (").Append(state).Append(')');
                    if (sch.EndsAt is { } end) sb.Append($" until {FormatLocal(end)}");
                    sb.AppendLine();
                }
            }
        }

        if (snapshot.StandaloneCheckpoints.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("[Standalone Scheduled Runs]");
            foreach (var cp in snapshot.StandaloneCheckpoints.Take(40))
            {
                var tag = cp.IsPast ? $"past:{cp.RunStatus ?? "sent"}" : "upcoming";
                sb.Append("- ").Append(FormatLocal(cp.At))
                    .Append(" [").Append(tag).Append("] ")
                    .Append(cp.Title)
                    .Append(" (schedule=").Append(cp.ScheduleId).Append(')');
                if (!string.IsNullOrWhiteSpace(cp.Summary))
                {
                    sb.Append(" | ").Append(Shorten(cp.Summary, 100));
                }
                sb.AppendLine();
            }
        }

        if (snapshot.UnscheduledTasks.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("[Unscheduled Tasks]");
            foreach (var u in snapshot.UnscheduledTasks)
            {
                sb.Append("- #").Append(u.Item.Number)
                    .Append(" [").Append(FormatWorkItemStatus(u.Item.Status)).Append("] ")
                    .AppendLine(u.Item.Title);
            }
        }

        if (snapshot.ScheduledTasks.Count == 0 && snapshot.StandaloneCheckpoints.Count == 0 && snapshot.UnscheduledTasks.Count == 0)
        {
            sb.AppendLine("No scheduled tasks or runs in this window.");
        }

        return Text(sb.ToString().TrimEnd());
    }

    private JsonObject Delete(string botId, string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return Error("id is required.");
        var schedule = _bots.Bots.FirstOrDefault(b => b.Id == botId)?.Schedules.FirstOrDefault(s => s.Id == id);
        if (schedule is null) return Error($"No schedule with id {id}.");
        if (schedule.IsBuiltIn) return Error("Built-in automations (look-around, memory maintenance) are switched on and off by the owner in the bot panel.");
        _scheduler.Delete(botId, id);
        return Text($"Deleted schedule {id}.");
    }

    private JsonObject CreateWorkItem(BotDefinition bot, string chatId, JsonObject? args)
    {
        var title = Str(args, "title")?.Trim();
        if (string.IsNullOrWhiteSpace(title)) return Error("title is required.");

        var statusText = Str(args, "status");
        var status = string.IsNullOrWhiteSpace(statusText)
            ? BotWorkItemStatus.Planned
            : ParseWorkItemStatus(statusText);
        var question = Str(args, "question");
        var options = ParseStringArray(args, "options");
        var meta = Str(args, "meta");
        var startAt = ParseOptionalTimeArg(args, "start_at");
        var dueAt = ParseOptionalTimeArg(args, "due_at", isEndBoundary: true);
        var isAllDay = Bool(args, "all_day", defaultValue: false);
        var priorityText = Str(args, "priority");
        var priority = string.IsNullOrWhiteSpace(priorityText)
            ? BotWorkItemPriority.Normal
            : ParseWorkItemPriority(priorityText);
        var progress = Int(args, "progress");
        if (progress is < 0 or > 100)
        {
            throw new ArgumentException("progress must be an integer between 0 and 100.");
        }
        var dependsOn = ResolveWorkItemRefs(bot.Id, ParseStringArray(args, "depends_on"));

        JsonObject? followUpObj = null;
        if (args?["follow_up"] is JsonNode followNode)
        {
            followUpObj = followNode as JsonObject
                ?? throw new ArgumentException("follow_up must be an object with prompt and cron or run_at.");
        }

        var item = _bots.AddWorkItem(
            bot.Id,
            title,
            status,
            question,
            options,
            chatId,
            meta,
            startAt: startAt,
            dueAt: dueAt,
            isAllDay: isAllDay,
            priority: priority,
            progress: progress,
            dependsOn: dependsOn);
        if (item is null) return Error("Could not create work item.");

        string? followNote = null;
        if (followUpObj is not null)
        {
            try
            {
                var fuPrompt = Str(followUpObj, "prompt");
                if (string.IsNullOrWhiteSpace(fuPrompt))
                {
                    fuPrompt = $"Follow up on work item #{item.Number} \"{item.Title}\": check latest progress, update status/progress, and report blockers.";
                }
                var fuCron = Str(followUpObj, "cron");
                var fuRunAt = ParseOptionalTimeArg(followUpObj, "run_at");
                var fuStartsAt = ParseOptionalTimeArg(followUpObj, "starts_at") ?? startAt;
                var fuEndsAt = ParseOptionalTimeArg(followUpObj, "ends_at", isEndBoundary: true) ?? (dueAt is { } d && d > _time.GetUtcNow() ? d : null);
                var fuMaxRuns = Int(followUpObj, "max_runs");
                var fuStopWhenClosed = Bool(followUpObj, "stop_when_closed", defaultValue: true);
                var fuTitle = Str(followUpObj, "title") ?? $"Follow up: {item.Title}";
                var fuDeliverTo = Str(followUpObj, "deliver_to");

                var sch = _scheduler.Create(
                    bot.Id,
                    fuPrompt,
                    fuCron,
                    fuRunAt,
                    fuTitle,
                    chatId,
                    createdBy: "agent",
                    deliverToChannel: fuDeliverTo,
                    workItemId: item.Id,
                    startsAt: fuStartsAt,
                    endsAt: fuEndsAt,
                    maxRuns: fuMaxRuns,
                    stopWhenWorkItemClosed: fuStopWhenClosed);
                var nextStr = sch.NextRunAt is { } n ? FormatLocal(n) : "unknown";
                followNote = $" Linked follow-up schedule {sch.Id} (next: {nextStr}).";
            }
            catch (ArgumentException)
            {
                _bots.DeleteWorkItem(bot.Id, item.Id);
                throw;
            }
        }

        var rangeNote = FormatWorkItemRange(item);
        return Text($"Created work item #{item.Number} (id={item.Id}, status={FormatWorkItemStatus(item.Status)}{rangeNote}): {item.Title}.{followNote}");
    }

    private JsonObject ListWorkItems(string botId, JsonObject? args)
    {
        var bot = _bots.Bots.FirstOrDefault(b => b.Id == botId);
        var items = bot?.Items ?? [];

        BotWorkItemStatus? statusFilter = null;
        var statusText = Str(args, "status");
        if (!string.IsNullOrWhiteSpace(statusText))
        {
            statusFilter = ParseWorkItemStatus(statusText);
        }
        var includeClosed = Bool(args, "include_closed", defaultValue: true);

        IEnumerable<BotWorkItem> filtered = items;
        if (statusFilter is { } target)
        {
            filtered = filtered.Where(i => i.Status == target);
        }
        else if (!includeClosed)
        {
            filtered = filtered.Where(i => i.Status is not (BotWorkItemStatus.Done or BotWorkItemStatus.Canceled));
        }

        var list = filtered.ToList();
        if (list.Count == 0) return Text("No work items.");

        var now = _time.GetUtcNow();
        var sb = new StringBuilder();
        foreach (var item in list)
        {
            sb.Append("- #").Append(item.Number)
                .Append(" [").Append(FormatWorkItemStatus(item.Status)).Append("] ")
                .Append(item.Title)
                .Append(" (id=").Append(item.Id).Append(')');
            if (item.StartAt is not null || item.DueAt is not null)
            {
                sb.Append(" | schedule: ");
                sb.Append(item.StartAt is { } s ? FormatLocal(s) : "?");
                sb.Append(" -> ");
                sb.Append(item.DueAt is { } d ? FormatLocal(d) : "?");
                if (BotCalendarProjector.IsOverdue(item, now)) sb.Append(" [OVERDUE]");
            }
            if (item.Progress is { } prog)
            {
                sb.Append($" | progress: {prog}%");
            }
            if (item.DependsOn.Count > 0)
            {
                sb.Append(" | depends_on: [").Append(string.Join(", ", item.DependsOn)).Append(']');
            }
            var linkedIds = bot?.Schedules
                .Where(s => !s.IsBuiltIn && string.Equals(s.WorkItemId, item.Id, StringComparison.Ordinal))
                .Select(s => s.Id)
                .ToList();
            if (linkedIds is { Count: > 0 })
            {
                sb.Append(" | schedules: [").Append(string.Join(", ", linkedIds)).Append(']');
            }
            if (!string.IsNullOrWhiteSpace(item.Question))
            {
                sb.Append(" | details: ").Append(Shorten(item.Question, 200));
            }
            if (item.Options.Count > 0)
            {
                sb.Append(" | options: [").Append(string.Join(", ", item.Options)).Append(']');
            }
            if (!string.IsNullOrWhiteSpace(item.Meta))
            {
                sb.Append(" | note: ").Append(Shorten(item.Meta, 120));
            }
            sb.AppendLine();
        }
        return Text(sb.ToString().TrimEnd());
    }

    private JsonObject UpdateWorkItem(string botId, JsonObject? args)
    {
        var existing = ResolveBotWorkItem(botId, args, out var error);
        if (existing is null) return Error(error!);

        var hasTitle = HasArg(args, "title");
        var hasStatus = HasArg(args, "status");
        var hasQuestion = HasArg(args, "question");
        var hasOptions = HasArg(args, "options");
        var hasMeta = HasArg(args, "meta");
        var hasStartAt = HasArg(args, "start_at");
        var hasDueAt = HasArg(args, "due_at");
        var hasAllDay = HasArg(args, "all_day");
        var hasPriority = HasArg(args, "priority");
        var hasProgress = HasArg(args, "progress");
        var hasDependsOn = HasArg(args, "depends_on");
        if (!hasTitle && !hasStatus && !hasQuestion && !hasOptions && !hasMeta
            && !hasStartAt && !hasDueAt && !hasAllDay && !hasPriority && !hasProgress && !hasDependsOn)
        {
            return Error("Provide at least one field to update: title, status, question, options, meta, start_at, due_at, all_day, priority, progress, or depends_on.");
        }

        string? title = null;
        if (hasTitle)
        {
            title = Str(args, "title")?.Trim();
            if (string.IsNullOrWhiteSpace(title)) return Error("title cannot be empty.");
        }

        BotWorkItemStatus? status = null;
        if (hasStatus)
        {
            var statusText = Str(args, "status");
            if (string.IsNullOrWhiteSpace(statusText)) return Error("status cannot be empty.");
            status = ParseWorkItemStatus(statusText);
        }

        BotWorkItemPriority? priority = null;
        if (hasPriority)
        {
            var priorityText = Str(args, "priority");
            if (string.IsNullOrWhiteSpace(priorityText)) return Error("priority cannot be empty.");
            priority = ParseWorkItemPriority(priorityText);
        }

        int? progress = null;
        if (hasProgress)
        {
            progress = Int(args, "progress");
            if (progress is < 0 or > 100)
            {
                return Error("progress must be between 0 and 100.");
            }
        }

        var question = hasQuestion ? Str(args, "question") : null;
        var options = hasOptions ? ParseStringArray(args, "options") : null;
        var meta = hasMeta ? Str(args, "meta") : null;
        var startAt = hasStartAt ? ParseOptionalTimeArg(args, "start_at") : null;
        var dueAt = hasDueAt ? ParseOptionalTimeArg(args, "due_at", isEndBoundary: true) : null;
        bool? allDay = hasAllDay ? Bool(args, "all_day", defaultValue: false) : null;
        var dependsOn = hasDependsOn ? ResolveWorkItemRefs(botId, ParseStringArray(args, "depends_on")) : null;

        var updated = _bots.UpdateWorkItem(
            botId,
            existing.Id,
            title: title,
            status: status,
            question: question,
            updateQuestion: hasQuestion,
            options: options,
            updateOptions: hasOptions,
            meta: meta,
            updateMeta: hasMeta,
            startAt: startAt,
            updateStartAt: hasStartAt,
            dueAt: dueAt,
            updateDueAt: hasDueAt,
            isAllDay: allDay,
            priority: priority,
            progress: progress,
            updateProgress: hasProgress,
            dependsOn: dependsOn,
            updateDependsOn: hasDependsOn);
        if (updated is null) return Error($"Could not update work item {existing.Id}.");

        var rangeNote = FormatWorkItemRange(updated);
        return Text($"Updated work item #{updated.Number} (id={updated.Id}, status={FormatWorkItemStatus(updated.Status)}{rangeNote}): {updated.Title}");
    }

    private JsonObject SetWorkItemStatus(string botId, JsonObject? args)
    {
        var existing = ResolveBotWorkItem(botId, args, out var error);
        if (existing is null) return Error(error!);

        var statusText = Str(args, "status");
        if (string.IsNullOrWhiteSpace(statusText)) return Error("status is required.");
        var status = ParseWorkItemStatus(statusText);
        var hasMeta = HasArg(args, "meta");
        var meta = hasMeta ? Str(args, "meta") : null;

        var updated = _bots.SetWorkItemStatus(botId, existing.Id, status, meta, updateMeta: hasMeta);
        if (updated is null) return Error($"Could not update status for work item {existing.Id}.");

        return Text($"Set work item #{updated.Number} (id={updated.Id}) status to {FormatWorkItemStatus(updated.Status)}.");
    }

    private JsonObject DeleteWorkItem(string botId, JsonObject? args)
    {
        var existing = ResolveBotWorkItem(botId, args, out var error);
        if (existing is null) return Error(error!);

        if (!_bots.DeleteWorkItem(botId, existing.Id))
        {
            return Error($"No work item with id {existing.Id}.");
        }
        return Text($"Deleted work item #{existing.Number} (id={existing.Id}).");
    }

    private BotWorkItem? ResolveBotWorkItem(string botId, JsonObject? args, out string? error)
    {
        error = null;
        var id = Str(args, "id")?.Trim();
        var number = Int(args, "number");
        if (string.IsNullOrWhiteSpace(id) && number is null)
        {
            error = "Either id or number is required.";
            return null;
        }

        var items = _bots.Bots.FirstOrDefault(b => b.Id == botId)?.Items;
        if (items is null || items.Count == 0)
        {
            error = string.IsNullOrWhiteSpace(id)
                ? $"No work item #{number}."
                : $"No work item with id {id}.";
            return null;
        }

        BotWorkItem? match = null;
        if (!string.IsNullOrWhiteSpace(id))
        {
            match = items.FirstOrDefault(i => string.Equals(i.Id, id, StringComparison.Ordinal));
            if (match is null)
            {
                error = $"No work item with id {id}.";
                return null;
            }
        }
        else if (number is { } n)
        {
            match = items.FirstOrDefault(i => i.Number == n);
            if (match is null)
            {
                error = $"No work item #{n}.";
                return null;
            }
        }
        return match;
    }

    private List<string>? ResolveWorkItemRefs(string botId, IReadOnlyList<string>? refs)
    {
        if (refs is null) return null;
        var items = _bots.Bots.FirstOrDefault(b => b.Id == botId)?.Items;
        if (items is null || items.Count == 0 || refs.Count == 0) return [];
        var resolved = new List<string>(refs.Count);
        foreach (var raw in refs)
        {
            var token = raw?.Trim();
            if (string.IsNullOrWhiteSpace(token)) continue;
            BotWorkItem? match = null;
            if (token.StartsWith('#') && int.TryParse(token.AsSpan(1), CultureInfo.InvariantCulture, out var num))
            {
                match = items.FirstOrDefault(i => i.Number == num);
            }
            else if (int.TryParse(token, CultureInfo.InvariantCulture, out var bareNum))
            {
                match = items.FirstOrDefault(i => i.Number == bareNum)
                    ?? items.FirstOrDefault(i => string.Equals(i.Id, token, StringComparison.Ordinal));
            }
            else
            {
                match = items.FirstOrDefault(i => string.Equals(i.Id, token, StringComparison.Ordinal));
            }
            if (match is not null)
            {
                resolved.Add(match.Id);
            }
        }
        return resolved;
    }

    private static BotWorkItemPriority ParseWorkItemPriority(string value) => value.Trim().ToLowerInvariant() switch
    {
        "low" => BotWorkItemPriority.Low,
        "normal" or "medium" => BotWorkItemPriority.Normal,
        "high" or "urgent" => BotWorkItemPriority.High,
        _ => throw new ArgumentException($"Unknown priority '{value}'. Valid values: low, normal, high."),
    };

    private string? ResolveWorkItemRef(BotDefinition bot, string? rawRef, bool allowEmpty = false)
    {
        if (string.IsNullOrWhiteSpace(rawRef)) return allowEmpty ? null : null;
        var trimmed = rawRef.Trim();
        var byId = bot.Items.FirstOrDefault(i => string.Equals(i.Id, trimmed, StringComparison.Ordinal));
        if (byId is not null) return byId.Id;
        if (int.TryParse(trimmed.TrimStart('#'), NumberStyles.Integer, CultureInfo.InvariantCulture, out var num))
        {
            var byNum = bot.Items.FirstOrDefault(i => i.Number == num);
            if (byNum is not null) return byNum.Id;
        }
        throw new ArgumentException($"No work item matching '{rawRef}' in this bot.");
    }

    private DateTimeOffset? ParseOptionalTimeArg(JsonObject? args, string name, bool isEndBoundary = false)
    {
        var text = Str(args, name);
        if (string.IsNullOrWhiteSpace(text)) return null;
        var trimmed = text.Trim();
        if (isEndBoundary && DateOnly.TryParseExact(trimmed, ["yyyy-MM-dd", "yyyy/MM/dd"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var dateOnly))
        {
            var endOfDay = dateOnly.ToDateTime(new TimeOnly(23, 59, 59));
            var unspecified = DateTime.SpecifyKind(endOfDay, DateTimeKind.Unspecified);
            return new DateTimeOffset(unspecified, _time.LocalTimeZone.GetUtcOffset(unspecified));
        }
        return ParseLocalTime(trimmed)
            ?? throw new ArgumentException($"{name} '{text}' is not an ISO 8601 date-time such as 2026-12-10T09:00 or 2026-12-10.");
    }

    private string FormatWorkItemRange(BotWorkItem item)
    {
        if (!item.StartAt.HasValue && !item.DueAt.HasValue) return "";
        var s = item.StartAt is { } start ? FormatLocal(start) : "?";
        var d = item.DueAt is { } due ? FormatLocal(due) : "?";
        return $", schedule={s} -> {d}";
    }

    private static BotWorkItemStatus ParseWorkItemStatus(string value) => value.Trim().ToLowerInvariant() switch
    {
        "planned" => BotWorkItemStatus.Planned,
        "working" or "in_progress" or "inprogress" => BotWorkItemStatus.Working,
        "needsyou" or "needs_you" or "needs-you" => BotWorkItemStatus.NeedsYou,
        "done" or "completed" => BotWorkItemStatus.Done,
        "canceled" or "cancelled" => BotWorkItemStatus.Canceled,
        _ => throw new ArgumentException($"Unknown work item status '{value}'. Valid values: planned, working, needsYou, done, canceled."),
    };

    private static string FormatWorkItemStatus(BotWorkItemStatus status) => status switch
    {
        BotWorkItemStatus.Working => "working",
        BotWorkItemStatus.NeedsYou => "needsYou",
        BotWorkItemStatus.Done => "done",
        BotWorkItemStatus.Canceled => "canceled",
        _ => "planned",
    };

    private static bool HasArg(JsonObject? args, string name) => args is not null && args.ContainsKey(name);

    private static int? Int(JsonObject? args, string name)
    {
        if (args?[name] is not JsonValue v) return null;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<long>(out var l) && l is >= int.MinValue and <= int.MaxValue) return (int)l;
        if (v.TryGetValue<string>(out var s) && int.TryParse(s.Trim().TrimStart('#'), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)) return parsed;
        throw new ArgumentException($"{name} must be an integer.");
    }

    private static bool Bool(JsonObject? args, string name, bool defaultValue)
    {
        if (args?[name] is null) return defaultValue;
        if (args[name] is JsonValue v)
        {
            if (v.TryGetValue<bool>(out var b)) return b;
            if (v.TryGetValue<string>(out var s) && bool.TryParse(s, out var parsed)) return parsed;
        }
        throw new ArgumentException($"{name} must be a boolean.");
    }

    private static IReadOnlyList<string>? ParseStringArray(JsonObject? args, string name)
    {
        if (args is null || !args.ContainsKey(name) || args[name] is null) return null;
        if (args[name] is not JsonArray arr)
        {
            throw new ArgumentException($"{name} must be an array of strings.");
        }
        List<string> result = [with(capacity: arr.Count)];
        foreach (var node in arr)
        {
            if (node is null) continue;
            if (node is JsonValue v && v.TryGetValue<string>(out var s))
            {
                if (!string.IsNullOrWhiteSpace(s)) result.Add(s.Trim());
            }
            else
            {
                throw new ArgumentException($"{name} entries must be strings.");
            }
        }
        return result;
    }

    private DateTimeOffset? ParseLocalTime(string text)
    {
        var styles = DateTimeStyles.AllowWhiteSpaces;
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, styles, out var withOffset)
            && (text.EndsWith('Z') || text.LastIndexOfAny(['+', '-']) > 9))
        {
            return withOffset;
        }
        if (DateTime.TryParse(text, CultureInfo.InvariantCulture, styles, out var local))
        {
            var unspecified = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
            return new DateTimeOffset(unspecified, _time.LocalTimeZone.GetUtcOffset(unspecified));
        }
        return null;
    }

    private string FormatLocal(DateTimeOffset at) =>
        TimeZoneInfo.ConvertTime(at, _time.LocalTimeZone).ToString("yyyy-MM-dd HH:mm (ddd)", CultureInfo.InvariantCulture);

    private static string Shorten(string text, int max)
    {
        var single = text.Replace("\r", " ").Replace("\n", " ").Trim();
        return single.Length > max ? single[..max] + "…" : single;
    }

    private static string? Str(JsonObject? args, string name)
    {
        if (args?[name] is not JsonValue v) return null;
        return v.TryGetValue<string>(out var s) ? s : v.ToJsonString();
    }

    private static JsonObject Text(string text) => new()
    {
        ["content"] = new JsonArray { (JsonNode)new JsonObject { ["type"] = "text", ["text"] = text } },
    };

    private static JsonObject Error(string text)
    {
        var result = Text(text);
        result["isError"] = true;
        return result;
    }

    public static JsonArray BuildToolSchemas() => new(
        Tool(
            "schedule_create",
            "Schedule a prompt to run in this bot later. Give `cron` for a recurring run (standard 5-field cron in the owner's local time, e.g. \"3 9 * * *\" every day at 09:03, \"0 9 * * 1-5\" weekdays at 09:00) or `run_at` for a single run (ISO 8601 local date-time, e.g. \"2026-12-10T15:30\"). Optionally bind to a work item (`work_item_id`) and set `starts_at`, `ends_at`, `max_runs`, and `stop_when_closed` (default true) so follow-ups appear on the Bot calendar and stop automatically when done.",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["prompt"] = new JsonObject { ["type"] = "string", ["description"] = "What to do at each run." },
                    ["cron"] = new JsonObject { ["type"] = "string", ["description"] = "Recurring: 5-field cron in local time." },
                    ["run_at"] = new JsonObject { ["type"] = "string", ["description"] = "One-shot: ISO 8601 local date-time." },
                    ["title"] = new JsonObject { ["type"] = "string", ["description"] = "Short label for the owner's panel and calendar (optional)." },
                    ["work_item_id"] = new JsonObject { ["type"] = "string", ["description"] = "Optional work item id or #number to bind this follow-up schedule to." },
                    ["starts_at"] = new JsonObject { ["type"] = "string", ["description"] = "Optional recurring start boundary (ISO 8601 local date or date-time)." },
                    ["ends_at"] = new JsonObject { ["type"] = "string", ["description"] = "Optional recurring end boundary (ISO 8601 local date or date-time). Schedule completes automatically afterwards." },
                    ["max_runs"] = new JsonObject { ["type"] = "integer", ["description"] = "Optional maximum number of runs before automatically completing." },
                    ["stop_when_closed"] = new JsonObject { ["type"] = "boolean", ["description"] = "Auto-stop when linked work item becomes done or canceled (default: true)." },
                    ["deliver_to"] = new JsonObject { ["type"] = "string", ["description"] = "Optional channel conversation key or title (from channel_list_conversations) to push each run's final reply to." },
                },
                ["required"] = new JsonArray("prompt"),
            }),
        Tool(
            "schedule_update",
            "Update an existing custom schedule in place (reschedule, extend ends_at, pause/resume, or rebind work_item_id) without losing its execution history.",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["id"] = new JsonObject { ["type"] = "string", ["description"] = "Schedule id from schedule_create or schedule_list." },
                    ["title"] = new JsonObject { ["type"] = "string", ["description"] = "New short label (pass empty string to clear)." },
                    ["prompt"] = new JsonObject { ["type"] = "string", ["description"] = "New prompt text." },
                    ["cron"] = new JsonObject { ["type"] = "string", ["description"] = "New 5-field cron expression." },
                    ["run_at"] = new JsonObject { ["type"] = "string", ["description"] = "New one-shot ISO 8601 local date-time." },
                    ["starts_at"] = new JsonObject { ["type"] = "string", ["description"] = "New start boundary (pass empty string to clear)." },
                    ["ends_at"] = new JsonObject { ["type"] = "string", ["description"] = "New end boundary (pass empty string to clear)." },
                    ["max_runs"] = new JsonObject { ["type"] = "integer", ["description"] = "New max runs limit." },
                    ["enabled"] = new JsonObject { ["type"] = "boolean", ["description"] = "Enable or pause the schedule." },
                    ["work_item_id"] = new JsonObject { ["type"] = "string", ["description"] = "Bind to work item id or #number (pass empty string to unlink)." },
                    ["stop_when_closed"] = new JsonObject { ["type"] = "boolean", ["description"] = "Auto-stop when linked work item closes." },
                    ["deliver_to"] = new JsonObject { ["type"] = "string", ["description"] = "Channel conversation target (pass empty string to clear)." },
                },
                ["required"] = new JsonArray("id"),
            }),
        Tool(
            "schedule_list",
            "List this bot's schedules with their ids, timing, boundaries, linked work items, next run and last result.",
            new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() }),
        Tool(
            "schedule_delete",
            "Cancel one of this bot's schedules by id.",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["id"] = new JsonObject { ["type"] = "string", ["description"] = "Schedule id from schedule_create or schedule_list." },
                },
                ["required"] = new JsonArray("id"),
            }),
        Tool(
            "calendar_list",
            "Inspect this bot's calendar: scheduled work items (with start/due dates, overdue status, and linked follow-ups), standalone scheduled runs, and unscheduled active tasks within a date range.",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["from"] = new JsonObject { ["type"] = "string", ["description"] = "Range start (ISO 8601 local date or date-time; defaults to start of today)." },
                    ["to"] = new JsonObject { ["type"] = "string", ["description"] = "Range end (ISO 8601 local date or date-time; defaults to 14 days after from)." },
                    ["include_completed"] = new JsonObject { ["type"] = "boolean", ["description"] = "Include completed work items and finished runs (default: false)." },
                    ["include_built_in"] = new JsonObject { ["type"] = "boolean", ["description"] = "Include built-in look-around and memory maintenance schedules (default: false)." },
                },
            }),
        Tool(
            "work_item_create",
            "Create a work item (to-do, active tracked task, or decision request) on this bot's Home panel and Calendar. Pass `start_at`/`due_at` to schedule it on the calendar, and optionally `follow_up` to atomically attach a linked recurring/one-shot follow-up schedule.",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["title"] = new JsonObject { ["type"] = "string", ["description"] = "Concise title of the work item." },
                    ["status"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["enum"] = new JsonArray("planned", "working", "needsYou", "done", "canceled"),
                        ["description"] = "Initial status (default: planned). Use needsYou when the owner needs to decide or act.",
                    },
                    ["question"] = new JsonObject { ["type"] = "string", ["description"] = "Optional details, description, or question for the owner." },
                    ["options"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["items"] = new JsonObject { ["type"] = "string" },
                        ["description"] = "Optional quick-action choice buttons shown when status is needsYou (e.g. [\"Merge\", \"Hold\"]).",
                    },
                    ["meta"] = new JsonObject { ["type"] = "string", ["description"] = "Optional short note or resolution metadata." },
                    ["start_at"] = new JsonObject { ["type"] = "string", ["description"] = "Optional start date/time (ISO 8601 local, e.g. \"2026-12-10\" or \"2026-12-10T09:00\")." },
                    ["due_at"] = new JsonObject { ["type"] = "string", ["description"] = "Optional end/due date/time (ISO 8601 local, e.g. \"2026-12-15T18:00\")." },
                    ["all_day"] = new JsonObject { ["type"] = "boolean", ["description"] = "True when start_at/due_at are whole calendar days (default: false)." },
                    ["priority"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("low", "normal", "high"), ["description"] = "Task priority (default: normal)." },
                    ["progress"] = new JsonObject { ["type"] = "integer", ["description"] = "Optional progress percentage 0..100." },
                    ["depends_on"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["items"] = new JsonObject { ["type"] = "string" },
                        ["description"] = "Optional prerequisite work item ids or #numbers (e.g. [\"#1\", \"#2\"]) drawn as dependency links on the Gantt timeline.",
                    },
                    ["follow_up"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["description"] = "Optional linked follow-up schedule created atomically with this work item (defaults starts_at=start_at, ends_at=due_at, stop_when_closed=true).",
                        ["properties"] = new JsonObject
                        {
                            ["prompt"] = new JsonObject { ["type"] = "string", ["description"] = "Prompt executed at each follow-up (defaults to checking this work item)." },
                            ["cron"] = new JsonObject { ["type"] = "string", ["description"] = "Recurring 5-field cron in local time." },
                            ["run_at"] = new JsonObject { ["type"] = "string", ["description"] = "One-shot ISO 8601 local date-time." },
                            ["title"] = new JsonObject { ["type"] = "string", ["description"] = "Short label for the follow-up." },
                            ["starts_at"] = new JsonObject { ["type"] = "string", ["description"] = "Override follow-up start boundary." },
                            ["ends_at"] = new JsonObject { ["type"] = "string", ["description"] = "Override follow-up end boundary." },
                            ["max_runs"] = new JsonObject { ["type"] = "integer", ["description"] = "Optional max follow-up runs." },
                            ["stop_when_closed"] = new JsonObject { ["type"] = "boolean", ["description"] = "Auto-stop when work item closes (default: true)." },
                            ["deliver_to"] = new JsonObject { ["type"] = "string", ["description"] = "Optional channel target for results." },
                        },
                    },
                },
                ["required"] = new JsonArray("title"),
            }),
        Tool(
            "work_item_list",
            "List this bot's work items with their ids, numbers, statuses, schedules, progress, linked schedules, details, and options.",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["status"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["enum"] = new JsonArray("planned", "working", "needsYou", "done", "canceled"),
                        ["description"] = "Optional status filter.",
                    },
                    ["include_closed"] = new JsonObject
                    {
                        ["type"] = "boolean",
                        ["description"] = "Include done and canceled items when status is omitted (default: true).",
                    },
                },
            }),
        Tool(
            "work_item_update",
            "Update an existing work item of this bot (title, status, details/question, options, note/meta, start_at, due_at, all_day, priority, or progress). Identify the item by id or number.",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["id"] = new JsonObject { ["type"] = "string", ["description"] = "Work item id from work_item_create or work_item_list." },
                    ["number"] = new JsonObject { ["type"] = "integer", ["description"] = "Work item # number (alternative to id)." },
                    ["title"] = new JsonObject { ["type"] = "string", ["description"] = "New title." },
                    ["status"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["enum"] = new JsonArray("planned", "working", "needsYou", "done", "canceled"),
                        ["description"] = "New status.",
                    },
                    ["question"] = new JsonObject { ["type"] = "string", ["description"] = "New details or question (pass empty string to clear)." },
                    ["options"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["items"] = new JsonObject { ["type"] = "string" },
                        ["description"] = "Replace quick-action choice buttons (pass [] to clear).",
                    },
                    ["meta"] = new JsonObject { ["type"] = "string", ["description"] = "New note or resolution metadata (pass empty string to clear)." },
                    ["start_at"] = new JsonObject { ["type"] = "string", ["description"] = "New start date/time (pass empty string to clear)." },
                    ["due_at"] = new JsonObject { ["type"] = "string", ["description"] = "New due/end date/time (pass empty string to clear)." },
                    ["all_day"] = new JsonObject { ["type"] = "boolean", ["description"] = "Toggle all-day mode." },
                    ["priority"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("low", "normal", "high"), ["description"] = "New priority." },
                    ["progress"] = new JsonObject { ["type"] = "integer", ["description"] = "New progress 0..100." },
                    ["depends_on"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["items"] = new JsonObject { ["type"] = "string" },
                        ["description"] = "Replace prerequisite work item ids or #numbers (pass [] to clear).",
                    },
                },
            }),
        Tool(
            "work_item_set_status",
            "Change the status of one of this bot's work items (planned, working, needsYou, done, canceled). Identify the item by id or number.",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["id"] = new JsonObject { ["type"] = "string", ["description"] = "Work item id." },
                    ["number"] = new JsonObject { ["type"] = "integer", ["description"] = "Work item # number (alternative to id)." },
                    ["status"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["enum"] = new JsonArray("planned", "working", "needsYou", "done", "canceled"),
                        ["description"] = "Target status.",
                    },
                    ["meta"] = new JsonObject { ["type"] = "string", ["description"] = "Optional resolution note (pass empty string to clear)." },
                },
                ["required"] = new JsonArray("status"),
            }),
        Tool(
            "work_item_delete",
            "Permanently delete one of this bot's work items by id or number.",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["id"] = new JsonObject { ["type"] = "string", ["description"] = "Work item id." },
                    ["number"] = new JsonObject { ["type"] = "integer", ["description"] = "Work item # number (alternative to id)." },
                },
            }),
        Tool(
            "channel_send_file",
            "Send a local file (inside this bot's home or working directory) to the external IM conversation that initiated the current turn.",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["path"] = new JsonObject { ["type"] = "string", ["description"] = "Relative or absolute path within the bot home or working directory." },
                    ["caption"] = new JsonObject { ["type"] = "string", ["description"] = "Optional caption for the file." },
                },
                ["required"] = new JsonArray("path"),
            }),
        Tool(
            "channel_send_message",
            "Send a proactive message to an external IM conversation when the channel supports proactive messaging.",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["text"] = new JsonObject { ["type"] = "string", ["description"] = "Message text to send." },
                    ["conversation"] = new JsonObject { ["type"] = "string", ["description"] = "Optional conversation key or title from channel_list_conversations." },
                },
                ["required"] = new JsonArray("text"),
            }),
        Tool(
            "channel_list_conversations",
            "List known external IM conversations mapped to this bot's channels.",
            new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() }));

    private static JsonObject Tool(string name, string description, JsonObject inputSchema) => new()
    {
        ["name"] = name,
        ["description"] = description,
        ["inputSchema"] = inputSchema,
    };

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _server.Dispose();
        }
        _bots.Changed -= OnBotsChanged;
    }
}
