using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Octopus.App.Collab;
using Octopus.Core.Bots;
using Octopus.Runtime;

namespace Octopus.App.Bots;

/// <summary>
/// Fires bots' schedules: at each due time the schedule's prompt is sent into a chat of the bot, whatever agent runs
/// it. Schedules are saved with the bot, so they survive closing the chat and restarting Octopus; they only fire while
/// Octopus runs. Also turns the look-around (巡视) and memory-maintenance (记忆维护) switches into real schedules.
/// All methods run on the UI thread.
/// </summary>
public sealed class BotScheduler : IDisposable
{
    /// <summary>A bot's own schedule that was due longer ago than this (Octopus was not running) is skipped, not run late.</summary>
    public static readonly TimeSpan MaxLateness = TimeSpan.FromHours(12);
    public static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(20);
    public const int MaxSchedulesPerBot = 50;
    public const int MaxRecentRuns = 30;
    public const int MaxCompletedSchedulesPerBot = 100;
    public static readonly TimeSpan CompletedRetention = TimeSpan.FromDays(90);
    public const string MemoryMaintenanceCron = "0 3 * * *";
    public const int DefaultAutoCompactThresholdPercent = 80;
    public const int MinAutoCompactThresholdPercent = 50;
    public const int MaxAutoCompactThresholdPercent = 95;

    internal const string AutoCompactPrompt =
        "/compact Preserve the current patrol objective, recent findings, pending work items, MEMORY.md references, and the latest user or system instructions.";

    internal const string LookAroundPrompt =
        "Look around: check your connected apps, open work items and recent chats for anything new that needs the owner's attention. " +
        "Report only what needs action, briefly. If nothing needs attention, reply with one short line saying so. " +
        "Record durable findings in MEMORY.md.";

    internal const string MemoryMaintenancePrompt =
        "Memory maintenance: tidy up MEMORY.md. Merge duplicates, remove entries that are stale or wrong, keep one durable fact " +
        "or preference per line, and move long notes into memory/. Do not invent facts. Reply with a one-line summary of what changed.";

    private readonly IBotService _bots;
    private readonly Func<IRuntimeSessionHost?> _tabs;
    private readonly TimeProvider _time;
    private readonly Func<Channels.BotChannelRuntime?>? _channelRuntime;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _chatRunGates = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Task, byte> _activeRuns = new();
    private readonly Lock _timerGate = new();
    private IDisposable? _timer;
    private bool _started;
    private bool _disposed;
    private bool _ticking;
    private bool _syncing;

    /// <summary>Maximum time allowed for an automatic compaction turn before falling back to a fresh session (#351).</summary>
    internal TimeSpan CompactTurnTimeout { get; set; } = TimeSpan.FromMinutes(3);
    /// <summary>Maximum time allowed for one scheduled patrol turn before cancelling so future runs never stall (#351).</summary>
    internal TimeSpan ScheduleTurnTimeout { get; set; } = TimeSpan.FromMinutes(15);

    public static int ClampAutoCompactThreshold(int percent) =>
        Math.Clamp(percent, MinAutoCompactThresholdPercent, MaxAutoCompactThresholdPercent);

    /// <summary>Returns true when an agent turn error indicates the conversation hit its context/token window limit (#351).</summary>
    public static bool IsContextLimitError(string? error)
    {
        if (string.IsNullOrWhiteSpace(error)) return false;
        var lower = error.ToLowerInvariant();
        if (lower.Contains("context_length_exceeded", StringComparison.Ordinal)
            || lower.Contains("context length", StringComparison.Ordinal)
            || lower.Contains("context window", StringComparison.Ordinal)
            || lower.Contains("maximum context", StringComparison.Ordinal)
            || lower.Contains("prompt is too long", StringComparison.Ordinal)
            || lower.Contains("input is too long", StringComparison.Ordinal)
            || lower.Contains("too many tokens", StringComparison.Ordinal)
            || lower.Contains("token limit", StringComparison.Ordinal)
            || lower.Contains("exceeds the maximum", StringComparison.Ordinal)
            || lower.Contains("maximum token", StringComparison.Ordinal)
            || lower.Contains("max_tokens", StringComparison.Ordinal)
            || lower.Contains("request too large", StringComparison.Ordinal)
            || lower.Contains("content too large", StringComparison.Ordinal)
            || lower.Contains("上下文超", StringComparison.Ordinal)
            || lower.Contains("上下文长度", StringComparison.Ordinal)
            || lower.Contains("上下文已满", StringComparison.Ordinal)
            || lower.Contains("上下文达到上限", StringComparison.Ordinal))
        {
            return true;
        }
        return lower.Contains("413", StringComparison.Ordinal)
            && (lower.Contains("token", StringComparison.Ordinal) || lower.Contains("context", StringComparison.Ordinal) || lower.Contains("length", StringComparison.Ordinal));
    }

    internal Task WaitForActiveRunsAsync(CancellationToken cancellationToken = default) =>
        Task.WhenAll(_activeRuns.Keys).WaitAsync(cancellationToken);

    public BotScheduler(
        IBotService bots,
        Func<IRuntimeSessionHost?> tabs,
        TimeProvider? time = null,
        Func<Channels.BotChannelRuntime?>? channelRuntime = null)
    {
        _bots = bots;
        _tabs = tabs;
        _time = time ?? TimeProvider.System;
        _channelRuntime = channelRuntime;
        _bots.Changed += OnBotsChanged;
    }

    /// <summary>Replaces delivery in tests: (bot, chat id, prompt text) → delivered.</summary>
    internal Func<BotDefinition, string, string, Task<bool>>? DeliverOverride { get; set; }

    public void Start()
    {
        lock (_timerGate)
        {
            if (_disposed) return;
            _started = true;
        }
        foreach (var bot in _bots.Bots.ToList())
        {
            SyncBuiltIns(bot.Id);
        }
        SyncTimer();
        if (HasActiveSchedules())
        {
            _ = TickAsync();
        }
    }

    private bool HasActiveSchedules()
    {
        var bots = _bots.Bots;
        for (var b = 0; b < bots.Count; b++)
        {
            var schedules = bots[b].Schedules;
            for (var i = 0; i < schedules.Count; i++)
            {
                var s = schedules[i];
                if (s.Enabled && !s.IsCompleted)
                {
                    return true;
                }
            }
        }
        return false;
    }

    private void SyncTimer()
    {
        IDisposable? toDispose = null;
        lock (_timerGate)
        {
            if (_disposed || !_started) return;
            if (HasActiveSchedules())
            {
                _timer ??= HostDispatcher.StartPeriodic(TickInterval, TickAsync, _time);
            }
            else if (_timer is { } timer)
            {
                _timer = null;
                toDispose = timer;
            }
        }
        toDispose?.Dispose();
    }

    /// <summary>Fires every schedule that is due. Safe to call at any time; overlapping calls do nothing.</summary>
    public async Task TickAsync()
    {
        if (_ticking) return;
        _ticking = true;
        try
        {
            var now = _time.GetUtcNow();
            foreach (var bot in _bots.Bots.ToList())
            {
                // Fast read-only pre-check: avoid calling MutateSchedules (and JsonBotStore.Update + Normalize) when nothing needs action.
                var needsMutation = false;
                for (var i = 0; i < bot.Schedules.Count; i++)
                {
                    var s = bot.Schedules[i];
                    if (!s.Enabled || s.IsCompleted) continue;
                    if (s.NextRunAt is null || (s.NextRunAt <= now && !bot.IsPaused))
                    {
                        needsMutation = true;
                        break;
                    }
                }
                if (!needsMutation) continue;

                var due = new List<(BotSchedule Schedule, DateTimeOffset RunAt)>();
                _bots.MutateSchedules(bot.Id, list =>
                {
                    var changed = false;
                    foreach (var s in list.ToList())
                    {
                        if (!s.Enabled || s.IsCompleted) continue;
                        if (s.NextRunAt is null)
                        {
                            s.NextRunAt = ComputeNext(s, now, _time.LocalTimeZone);
                            if (s.NextRunAt is null)
                            {
                                s.Enabled = false;
                                if (!s.IsBuiltIn) s.IsCompleted = true;
                            }
                            changed = true;
                            continue;
                        }
                        if (s.NextRunAt > now || bot.IsPaused) continue;

                        var scheduledAt = s.NextRunAt.Value;
                        var late = now - scheduledAt;
                        s.LastRunAt = now;
                        if (!s.IsBuiltIn && late > MaxLateness)
                        {
                            s.LastRunStatus = BotScheduleRunStatus.Missed;
                            s.LastRunError = null;
                            AppendRunRecord(s, scheduledAt, now, BotScheduleRunStatus.Missed, summary: null, error: null);
                        }
                        else
                        {
                            s.LastRunStatus = BotScheduleRunStatus.Sent;
                            s.LastRunError = null;
                            s.RunCount++;
                            AppendRunRecord(s, scheduledAt, now, BotScheduleRunStatus.Sent, summary: null, error: null);
                            due.Add((s, now));
                        }

                        if (s.IsRecurring)
                        {
                            // Missed occurrences collapse into this one run.
                            s.NextRunAt = ComputeNext(s, now, _time.LocalTimeZone);
                            if (s.NextRunAt is null)
                            {
                                s.Enabled = false;
                                if (!s.IsBuiltIn) s.IsCompleted = true;
                            }
                        }
                        else
                        {
                            s.NextRunAt = null;
                            s.Enabled = false;
                            if (s.LastRunStatus == BotScheduleRunStatus.Sent)
                            {
                                s.IsCompleted = true;
                            }
                        }
                        changed = true;
                    }
                    changed |= PruneCompletedHistory(list, now);
                    return changed;
                });

                foreach (var (schedule, executedAt) in due)
                {
                    var (ok, error) = await DeliverAsync(bot.Id, schedule, executedAt).ConfigureAwait(true);
                    if (!ok)
                    {
                        RecordFailure(bot.Id, schedule, error, executedAt);
                    }
                }
            }
        }
        finally
        {
            _ticking = false;
        }
    }

    /// <summary>Adds a bot-made or owner-made schedule. Throws <see cref="ArgumentException"/> with a readable reason.</summary>
    public BotSchedule Create(
        string botId,
        string prompt,
        string? cron,
        DateTimeOffset? runAt,
        string? title = null,
        string? chatId = null,
        string createdBy = "agent",
        string? deliverToChannel = null,
        string? workItemId = null,
        DateTimeOffset? startsAt = null,
        DateTimeOffset? endsAt = null,
        int? maxRuns = null,
        bool stopWhenWorkItemClosed = true)
    {
        if (string.IsNullOrWhiteSpace(prompt)) throw new ArgumentException("prompt is required.");
        var hasCron = !string.IsNullOrWhiteSpace(cron);
        if (hasCron == runAt.HasValue) throw new ArgumentException("Give exactly one of cron (recurring) or run_at (one-shot).");

        var now = _time.GetUtcNow();
        if (hasCron && !CronExpression.TryParse(cron, out _))
        {
            throw new ArgumentException($"'{cron}' is not a valid 5-field cron expression (minute hour day-of-month month day-of-week).");
        }
        if (runAt is { } at && at <= now)
        {
            throw new ArgumentException("run_at is in the past.");
        }
        if (startsAt is { } sAt && endsAt is { } eAt && eAt < sAt)
        {
            throw new ArgumentException("ends_at must be on or after starts_at.");
        }
        if (hasCron && endsAt is { } end && end <= now)
        {
            throw new ArgumentException("ends_at is in the past.");
        }
        if (maxRuns is <= 0)
        {
            throw new ArgumentException("max_runs must be a positive integer.");
        }

        var schedule = new BotSchedule
        {
            Kind = BotScheduleKinds.Custom,
            Title = string.IsNullOrWhiteSpace(title) ? null : title.Trim(),
            Prompt = prompt.Trim(),
            Cron = hasCron ? cron!.Trim() : null,
            RunAt = runAt,
            ChatId = string.IsNullOrWhiteSpace(chatId) ? null : chatId,
            DeliverToChannel = string.IsNullOrWhiteSpace(deliverToChannel) ? null : deliverToChannel.Trim(),
            WorkItemId = string.IsNullOrWhiteSpace(workItemId) ? null : workItemId.Trim(),
            StartsAt = hasCron ? startsAt : null,
            EndsAt = hasCron ? endsAt : null,
            MaxRuns = hasCron ? maxRuns : null,
            StopWhenWorkItemClosed = stopWhenWorkItemClosed,
            CreatedBy = createdBy,
            CreatedAt = now,
        };
        schedule.NextRunAt = ComputeNext(schedule, now, _time.LocalTimeZone)
            ?? throw new ArgumentException($"'{cron}' never matches a date within the configured time window.");

        var full = false;
        var added = _bots.MutateSchedules(botId, list =>
        {
            if (list.Count(s => !s.IsBuiltIn && !s.IsCompleted) >= MaxSchedulesPerBot)
            {
                full = true;
                return false;
            }
            while (list.Any(s => s.Id == schedule.Id))
            {
                schedule.Id = Guid.NewGuid().ToString("N")[..8];
            }
            list.Add(schedule);
            return true;
        });
        if (full) throw new ArgumentException($"This bot already has {MaxSchedulesPerBot} active schedules. Delete or complete some first.");
        if (!added) throw new ArgumentException("Unknown bot.");
        return schedule;
    }

    /// <summary>Updates an existing custom schedule in place, preserving its execution history.</summary>
    public BotSchedule Update(
        string botId,
        string scheduleId,
        string? title = null,
        bool updateTitle = false,
        string? prompt = null,
        string? cron = null,
        bool updateCron = false,
        DateTimeOffset? runAt = null,
        bool updateRunAt = false,
        DateTimeOffset? startsAt = null,
        bool updateStartsAt = false,
        DateTimeOffset? endsAt = null,
        bool updateEndsAt = false,
        int? maxRuns = null,
        bool updateMaxRuns = false,
        bool? enabled = null,
        string? workItemId = null,
        bool updateWorkItemId = false,
        bool? stopWhenWorkItemClosed = null,
        string? deliverToChannel = null,
        bool updateDeliverToChannel = false)
    {
        var bot = _bots.Bots.FirstOrDefault(b => b.Id == botId)
            ?? throw new ArgumentException("Unknown bot.");
        var existing = bot.Schedules.FirstOrDefault(s => s.Id == scheduleId)
            ?? throw new ArgumentException($"No schedule with id {scheduleId}.");
        if (existing.IsBuiltIn)
        {
            throw new ArgumentException("Built-in automations are controlled via bot settings.");
        }

        var nextPrompt = prompt is not null ? prompt.Trim() : existing.Prompt;
        if (string.IsNullOrWhiteSpace(nextPrompt)) throw new ArgumentException("prompt cannot be empty.");

        var nextCron = updateCron ? (string.IsNullOrWhiteSpace(cron) ? null : cron.Trim()) : existing.Cron;
        var nextRunAt = updateRunAt ? runAt : existing.RunAt;
        if (updateCron && !string.IsNullOrWhiteSpace(nextCron) && !updateRunAt) nextRunAt = null;
        if (updateRunAt && nextRunAt.HasValue && !updateCron) nextCron = null;

        var hasCron = !string.IsNullOrWhiteSpace(nextCron);
        if (hasCron == nextRunAt.HasValue)
        {
            throw new ArgumentException("Schedule must have exactly one of cron (recurring) or run_at (one-shot).");
        }
        if (hasCron && !CronExpression.TryParse(nextCron, out _))
        {
            throw new ArgumentException($"'{nextCron}' is not a valid 5-field cron expression.");
        }

        var nextStartsAt = hasCron ? (updateStartsAt ? startsAt : existing.StartsAt) : null;
        var nextEndsAt = hasCron ? (updateEndsAt ? endsAt : existing.EndsAt) : null;
        var nextMaxRuns = hasCron ? (updateMaxRuns ? maxRuns : existing.MaxRuns) : null;
        if (nextStartsAt is { } sAt && nextEndsAt is { } eAt && eAt < sAt)
        {
            throw new ArgumentException("ends_at must be on or after starts_at.");
        }
        if (nextMaxRuns is <= 0)
        {
            throw new ArgumentException("max_runs must be a positive integer.");
        }

        var now = _time.GetUtcNow();
        BotSchedule? updated = null;
        _bots.MutateSchedules(botId, list =>
        {
            if (list.FirstOrDefault(s => s.Id == scheduleId) is not { } target) return false;
            if (updateTitle) target.Title = string.IsNullOrWhiteSpace(title) ? null : title.Trim();
            target.Prompt = nextPrompt;
            target.Cron = nextCron;
            target.RunAt = nextRunAt;
            target.StartsAt = nextStartsAt;
            target.EndsAt = nextEndsAt;
            target.MaxRuns = nextMaxRuns;
            if (updateWorkItemId) target.WorkItemId = string.IsNullOrWhiteSpace(workItemId) ? null : workItemId.Trim();
            if (stopWhenWorkItemClosed is { } stop) target.StopWhenWorkItemClosed = stop;
            if (updateDeliverToChannel) target.DeliverToChannel = string.IsNullOrWhiteSpace(deliverToChannel) ? null : deliverToChannel.Trim();
            if (enabled is { } nextEnabled) target.Enabled = nextEnabled;

            if (target.Enabled)
            {
                target.IsCompleted = false;
                target.NextRunAt = ComputeNext(target, now, _time.LocalTimeZone);
                if (target.NextRunAt is null)
                {
                    target.Enabled = false;
                    target.IsCompleted = true;
                }
            }
            else
            {
                target.NextRunAt = null;
            }
            updated = target;
            return true;
        });

        return updated ?? existing;
    }

    /// <summary>Removes a bot-made or owner-made schedule. Built-in automations are switched off instead.</summary>
    public bool Delete(string botId, string scheduleId) =>
        _bots.MutateSchedules(botId, list => list.RemoveAll(s => s.Id == scheduleId && !s.IsBuiltIn) > 0);

    public void SetEnabled(string botId, string scheduleId, bool enabled)
    {
        var bot = _bots.Bots.FirstOrDefault(b => b.Id == botId);
        var schedule = bot?.Schedules.FirstOrDefault(s => s.Id == scheduleId);
        if (bot is null || schedule is null) return;

        switch (schedule.Kind)
        {
            case BotScheduleKinds.LookAround:
                _bots.UpdateBotSettings(botId, b => b.LookAroundEnabled = enabled);
                return;
            case BotScheduleKinds.MemoryMaintenance:
                _bots.UpdateBotSettings(botId, b => b.TidyUpMemoryEnabled = enabled);
                return;
        }

        var now = _time.GetUtcNow();
        _bots.MutateSchedules(botId, list =>
        {
            if (list.FirstOrDefault(s => s.Id == scheduleId) is not { } s || (s.Enabled == enabled && !(enabled && s.IsCompleted))) return false;
            s.Enabled = enabled;
            if (enabled)
            {
                s.IsCompleted = false;
                // Re-enabling starts from now: runs missed while it was off are not made up.
                s.NextRunAt = ComputeNext(s, now, _time.LocalTimeZone);
                if (s.NextRunAt is null)
                {
                    s.Enabled = false;
                    s.IsCompleted = true;
                }
            }
            else
            {
                s.NextRunAt = null;
            }
            return true;
        });
    }

    /// <summary>Sends the schedule's prompt right away, without moving its next run.</summary>
    public async Task<bool> RunNowAsync(string botId, string scheduleId)
    {
        var schedule = _bots.Bots.FirstOrDefault(b => b.Id == botId)?.Schedules.FirstOrDefault(s => s.Id == scheduleId);
        if (schedule is null) return false;
        var now = _time.GetUtcNow();
        _bots.MutateSchedules(botId, list =>
        {
            if (list.FirstOrDefault(s => s.Id == scheduleId) is not { } s) return false;
            s.LastRunAt = now;
            s.LastRunStatus = BotScheduleRunStatus.Sent;
            s.LastRunError = null;
            s.RunCount++;
            AppendRunRecord(s, now, now, BotScheduleRunStatus.Sent, summary: null, error: null);
            return true;
        });
        var (ok, error) = await DeliverAsync(botId, schedule, now).ConfigureAwait(true);
        if (!ok) RecordFailure(botId, schedule, error, now);
        return ok;
    }

    /// <summary>The next due time strictly after <paramref name="now"/>; null when there is none.</summary>
    public static DateTimeOffset? ComputeNext(BotSchedule schedule, DateTimeOffset now, TimeZoneInfo? timeZone = null)
    {
        if (schedule.IsCompleted) return null;
        if (schedule.IsRecurring)
        {
            if (schedule.MaxRuns is { } max && schedule.RunCount >= max) return null;
            if (!CronExpression.TryParse(schedule.Cron, out var expr) || expr is null) return null;
            var tz = timeZone ?? TimeZoneInfo.Local;
            var anchor = schedule.StartsAt is { } start && start > now ? start.AddMinutes(-1) : now;
            var next = expr.Next(anchor, tz);
            if (next is { } c && schedule.StartsAt is { } startBound && c < startBound)
            {
                next = expr.Next(c, tz);
            }
            if (next is { } n && schedule.EndsAt is { } end && n > end) return null;
            return next;
        }
        return schedule.RunAt is { } at && at > now ? at : null;
    }

    /// <summary>The chat that receives a schedule's runs: its own chat while it exists, else the Home chat.</summary>
    public static string? ResolveTargetChatId(BotDefinition bot, BotSchedule schedule)
    {
        if (!string.IsNullOrWhiteSpace(schedule.ChatId) && bot.Chats.Any(c => c.Id == schedule.ChatId))
        {
            return schedule.ChatId;
        }
        if (!string.IsNullOrWhiteSpace(bot.HomeChatId) && bot.Chats.Any(c => c.Id == bot.HomeChatId))
        {
            return bot.HomeChatId;
        }
        return bot.Chats.FirstOrDefault()?.Id;
    }

    internal static string BuildEnvelope(BotSchedule schedule, BotDefinition? bot = null, DateTimeOffset? now = null, TimeZoneInfo? timeZone = null)
    {
        var label = schedule.Kind switch
        {
            BotScheduleKinds.LookAround => "look-around",
            BotScheduleKinds.MemoryMaintenance => "memory maintenance",
            _ => string.IsNullOrWhiteSpace(schedule.Title) ? $"schedule {schedule.Id}" : $"schedule {schedule.Id} “{schedule.Title}”",
        };
        if (!string.IsNullOrWhiteSpace(schedule.WorkItemId)
            && bot?.Items.FirstOrDefault(i => string.Equals(i.Id, schedule.WorkItemId, StringComparison.Ordinal)) is { } wi)
        {
            var tz = timeZone ?? TimeZoneInfo.Local;
            var parts = new List<string> { $"status={wi.Status.ToString().ToLowerInvariant()}" };
            if (wi.DueAt is { } due)
            {
                var localDue = TimeZoneInfo.ConvertTime(due, tz).ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
                parts.Add($"due={localDue}");
                if (now is { } current)
                {
                    var delta = due - current;
                    parts.Add(delta < TimeSpan.Zero
                        ? $"overdue={FormatCompactSpan(-delta)}"
                        : $"remaining={FormatCompactSpan(delta)}");
                }
            }
            if (wi.Progress is { } prog)
            {
                parts.Add($"progress={prog}%");
            }
            label += $" | Linked WorkItem #{wi.Number} “{wi.Title}” ({string.Join(", ", parts)})";
        }
        return $"[Octopus scheduled run: {label}]\n{schedule.Prompt}";
    }

    private static string FormatCompactSpan(TimeSpan span)
    {
        if (span.TotalDays >= 1) return $"{(int)span.TotalDays}d {span.Hours}h";
        if (span.TotalHours >= 1) return $"{(int)span.TotalHours}h {span.Minutes}m";
        return $"{Math.Max(1, (int)span.TotalMinutes)}m";
    }

    private async Task<(bool Ok, string? Error)> DeliverAsync(string botId, BotSchedule schedule, DateTimeOffset executedAt)
    {
        var bot = _bots.Bots.FirstOrDefault(b => b.Id == botId);
        if (bot is null) return (false, "The bot no longer exists.");
        var chatId = ResolveTargetChatId(bot, schedule);
        if (chatId is null) return (false, "The bot has no chat to run in.");
        var text = BuildEnvelope(schedule, bot, executedAt, _time.LocalTimeZone);

        try
        {
            if (DeliverOverride is { } over)
            {
                return await over(bot, chatId, text).ConfigureAwait(true) ? (true, null) : (false, "Delivery failed.");
            }

            var item = _bots.EnsureChatOpenInBackground(botId, chatId);
            var updated = _bots.Bots.FirstOrDefault(b => b.Id == botId);
            if (item is null || updated is null) return (false, "The chat no longer exists.");
            var project = _bots.GetBackingProject(updated);
            var host = _tabs();
            var target = host?.GetOrCreateConversationTarget(project, item);
            if (target is not null)
            {
                var deliverTarget = string.IsNullOrWhiteSpace(schedule.DeliverToChannel) ? null : schedule.DeliverToChannel;
                var runtime = deliverTarget is not null ? _channelRuntime?.Invoke() : null;
                var autoCompactEnabled = updated.AutoCompactEnabled;
                var autoCompactThreshold = ClampAutoCompactThreshold(updated.AutoCompactThresholdPercent);
                var runTask = ExecuteConversationScheduleAsync(
                    botId,
                    chatId,
                    schedule,
                    text,
                    executedAt,
                    target,
                    autoCompactEnabled,
                    autoCompactThreshold,
                    deliverTarget,
                    runtime);
                _activeRuns[runTask] = 0;
                _ = runTask.ContinueWith(static (t, state) => ((ConcurrentDictionary<Task, byte>)state!).TryRemove(t, out _), _activeRuns, TaskScheduler.Default);
                return (true, null);
            }

            if (host?.GetOrCreateCollabBridge(project, item) is not ICollabSessionBridge session)
            {
                return (false, "This chat runs in a terminal; scheduled runs need a chat in the Octopus conversation view.");
            }

            var ok = await session.DeliverCollabPromptAsync(text).ConfigureAwait(true);
            return ok ? (true, null) : (false, "The chat did not accept the prompt.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return (false, ex.Message);
        }
    }

    private readonly record struct ScheduledTurnOutcome(bool Accepted, bool TimedOut, bool Aborted, string? FinalMarkdown, string? Error);

    private async Task ExecuteConversationScheduleAsync(
        string botId,
        string chatId,
        BotSchedule schedule,
        string text,
        DateTimeOffset executedAt,
        IAgentConversationTarget target,
        bool autoCompactEnabled,
        int autoCompactThresholdPercent,
        string? deliverTarget,
        Channels.BotChannelRuntime? channelRuntime)
    {
        var gateKey = $"{botId}:{chatId}";
        var gate = _chatRunGates.GetOrAdd(gateKey, static _ => new SemaphoreSlim(1, 1));
        var acquired = false;
        try
        {
            acquired = await gate.WaitAsync(ScheduleTurnTimeout).ConfigureAwait(false);
            if (!acquired)
            {
                HostDispatcher.Post(() => RecordRunSummary(botId, schedule.Id, executedAt, summary: null, error: "Previous scheduled run did not finish in time; skipped to avoid blocking future runs."));
                return;
            }

            string? compactNote = null;
            var compactedBeforeRun = false;

            // 1. Proactive pre-check before starting the patrol turn (#351).
            if (autoCompactEnabled)
            {
                var usageBefore = target.GetContextUsage();
                if (usageBefore.UsagePercent is { } pct && pct >= autoCompactThresholdPercent)
                {
                    var (compactedOk, note, compactErr) = await TryCompactOrResetAsync(
                        target,
                        botId,
                        schedule.Id,
                        executedAt,
                        usageBefore,
                        $"threshold {pct.ToString("F0", CultureInfo.InvariantCulture)}% >= {autoCompactThresholdPercent}%").ConfigureAwait(false);
                    compactedBeforeRun = compactedOk;
                    compactNote = note;
                    if (!compactedOk && !string.IsNullOrWhiteSpace(compactErr))
                    {
                        HostDispatcher.Post(() => RecordRunSummary(botId, schedule.Id, executedAt, summary: note, error: compactErr));
                        return;
                    }
                }
            }

            // 2. Execute the patrol turn with a bounded timeout so hung runs never block subsequent ticks.
            var outcome = await RunTurnWithTimeoutAsync(target, text, schedule.Id, "sched", ScheduleTurnTimeout).ConfigureAwait(false);

            // 3. Emergency compaction + single retry if the agent reports a context-limit error (#351).
            if (autoCompactEnabled && !compactedBeforeRun && !outcome.TimedOut && IsContextLimitError(outcome.Error))
            {
                var usageAtError = target.GetContextUsage();
                var (recovered, note, compactErr) = await TryCompactOrResetAsync(
                    target,
                    botId,
                    schedule.Id,
                    executedAt,
                    usageAtError,
                    $"context-limit error: {outcome.Error}").ConfigureAwait(false);
                compactNote = note;
                if (!recovered)
                {
                    var combinedErr = string.IsNullOrWhiteSpace(compactErr)
                        ? outcome.Error
                        : $"上下文压缩失败 ({compactErr}); 原错误: {outcome.Error}";
                    HostDispatcher.Post(() => RecordRunSummary(botId, schedule.Id, executedAt, summary: note, error: combinedErr));
                    return;
                }

                outcome = await RunTurnWithTimeoutAsync(target, text, schedule.Id, "schedr", ScheduleTurnTimeout).ConfigureAwait(false);
            }

            if (!outcome.Accepted)
            {
                HostDispatcher.Post(() => RecordRunSummary(botId, schedule.Id, executedAt, summary: compactNote, error: "The chat did not accept the prompt."));
                return;
            }
            if (outcome.TimedOut)
            {
                HostDispatcher.Post(() => RecordRunSummary(botId, schedule.Id, executedAt, summary: compactNote, error: $"Scheduled run timed out after {(int)Math.Max(1, Math.Ceiling(ScheduleTurnTimeout.TotalMinutes))}m and was cancelled so subsequent runs can continue."));
                return;
            }

            var replySummary = SummarizeReply(outcome.FinalMarkdown);
            var finalSummary = string.IsNullOrWhiteSpace(compactNote)
                ? replySummary
                : string.IsNullOrWhiteSpace(replySummary) ? compactNote : $"{compactNote} | {replySummary}";
            if (!string.IsNullOrWhiteSpace(finalSummary) || !string.IsNullOrWhiteSpace(outcome.Error))
            {
                HostDispatcher.Post(() => RecordRunSummary(botId, schedule.Id, executedAt, finalSummary, outcome.Error));
            }

            if (deliverTarget is not null && channelRuntime is not null && !string.IsNullOrWhiteSpace(outcome.FinalMarkdown) && string.IsNullOrWhiteSpace(outcome.Error))
            {
                var (sent, err) = await channelRuntime.SendProactiveMessageAsync(botId, outcome.FinalMarkdown, deliverTarget).ConfigureAwait(false);
                if (!sent && !string.IsNullOrWhiteSpace(err))
                {
                    HostDispatcher.Post(() => RecordFailure(botId, schedule, $"Channel push failed: {err}", executedAt));
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            HostDispatcher.Post(() => RecordRunSummary(botId, schedule.Id, executedAt, summary: null, error: ex.Message));
        }
        finally
        {
            if (acquired) gate.Release();
        }
    }

    private async Task<(bool Ok, string StatusNote, string? Error)> TryCompactOrResetAsync(
        IAgentConversationTarget target,
        string botId,
        string scheduleId,
        DateTimeOffset executedAt,
        ConversationContextUsage usageBefore,
        string reason)
    {
        Trace.TraceInformation($"[BotScheduler] compact:start bot={botId} schedule={scheduleId} used={usageBefore.Used} size={usageBefore.Size} supportsCompact={usageBefore.SupportsCompaction} reason={reason}");
        HostDispatcher.Post(() => RecordRunSummary(botId, scheduleId, executedAt, summary: "正在压缩上下文…", error: null));

        if (usageBefore.SupportsCompaction)
        {
            var compactOutcome = await RunTurnWithTimeoutAsync(target, AutoCompactPrompt, scheduleId, "cmpct", CompactTurnTimeout).ConfigureAwait(false);
            if (compactOutcome.Accepted && !compactOutcome.TimedOut && !compactOutcome.Aborted && string.IsNullOrWhiteSpace(compactOutcome.Error))
            {
                var usageAfter = target.GetContextUsage();
                Trace.TraceInformation($"[BotScheduler] compact:done bot={botId} schedule={scheduleId} before={usageBefore.Used}/{usageBefore.Size} after={usageAfter.Used}/{usageAfter.Size}");
                var note = usageBefore.Size > 0
                    ? $"[上下文已自动压缩: {usageBefore.Used}/{usageBefore.Size} → {usageAfter.Used}/{usageAfter.Size}]"
                    : "[上下文已自动压缩]";
                HostDispatcher.Post(() => RecordRunSummary(botId, scheduleId, executedAt, summary: note, error: null));
                return (true, note, null);
            }

            var compactReason = compactOutcome.TimedOut
                ? "compaction timed out"
                : !compactOutcome.Accepted
                    ? "compaction prompt rejected"
                    : compactOutcome.Error ?? "compaction aborted";
            Trace.TraceWarning($"[BotScheduler] compact:fallback-reset bot={botId} schedule={scheduleId} reason={compactReason}");
        }

        // Fallback when /compact is unsupported, fails, or times out: start a clean session so the patrol never wedges.
        try
        {
            await target.PrepareFreshSessionRetryAsync().ConfigureAwait(false);
            Trace.TraceInformation($"[BotScheduler] compact:reset-ok bot={botId} schedule={scheduleId}");
            var resetNote = "[上下文压缩回退：已自动重置会话继续巡检]";
            HostDispatcher.Post(() => RecordRunSummary(botId, scheduleId, executedAt, summary: resetNote, error: null));
            return (true, resetNote, null);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Trace.TraceError($"[BotScheduler] compact:failed bot={botId} schedule={scheduleId} err={ex.Message}");
            return (false, "[上下文压缩失败]", ex.Message);
        }
    }

    private static async Task<ScheduledTurnOutcome> RunTurnWithTimeoutAsync(
        IAgentConversationTarget target,
        string prompt,
        string scheduleId,
        string prefix,
        TimeSpan timeout)
    {
        var opId = $"{prefix}_{scheduleId}_{Guid.NewGuid():N}";
        if (opId.Length > 24) opId = opId[..24];

        var completion = new TaskCompletionSource<(string? FinalMarkdown, bool Aborted, string? Error)>(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnFinished(string finishedItemId, string? finishedOpId, string? finalMarkdown, bool aborted, string? turnError)
        {
            if (!string.Equals(finishedOpId, opId, StringComparison.Ordinal)) return;
            completion.TrySetResult((finalMarkdown, aborted, turnError));
        }

        target.TurnFinished += OnFinished;
        try
        {
            var accepted = await target.DeliverPromptAsync(prompt, attachments: null, opId: opId, permissionOverride: null, CancellationToken.None).ConfigureAwait(false);
            if (!accepted)
            {
                return new ScheduledTurnOutcome(Accepted: false, TimedOut: false, Aborted: false, FinalMarkdown: null, Error: null);
            }

            using var timeoutCts = new CancellationTokenSource(timeout);
            try
            {
                var (finalMarkdown, aborted, turnError) = await completion.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
                return new ScheduledTurnOutcome(Accepted: true, TimedOut: false, Aborted: aborted, FinalMarkdown: finalMarkdown, Error: turnError);
            }
            catch (OperationCanceledException)
            {
                try { target.CancelActiveTurn(); } catch { }
                return new ScheduledTurnOutcome(Accepted: true, TimedOut: true, Aborted: true, FinalMarkdown: null, Error: null);
            }
        }
        finally
        {
            target.TurnFinished -= OnFinished;
        }
    }

    private void RecordRunSummary(string botId, string scheduleId, DateTimeOffset executedAt, string? summary, string? error)
    {
        _bots.MutateSchedules(botId, list =>
        {
            var target = list.FirstOrDefault(s => s.Id == scheduleId);
            if (target is null) return false;
            var record = target.RecentRuns.LastOrDefault(r => r.ExecutedAt == executedAt)
                ?? target.RecentRuns.LastOrDefault();
            if (record is null) return false;
            var changed = false;
            if (!string.IsNullOrWhiteSpace(summary) && !string.Equals(record.Summary, summary, StringComparison.Ordinal))
            {
                record.Summary = summary;
                changed = true;
            }
            if (record.DurationMs is null)
            {
                var elapsed = (_time.GetUtcNow() - record.ExecutedAt).TotalMilliseconds;
                if (elapsed >= 0)
                {
                    record.DurationMs = (int)Math.Min(elapsed, int.MaxValue);
                    changed = true;
                }
            }
            if (!string.IsNullOrWhiteSpace(error))
            {
                record.Status = BotScheduleRunStatus.Failed;
                record.Error = error;
                target.LastRunStatus = BotScheduleRunStatus.Failed;
                target.LastRunError = error;
                changed = true;
            }
            return changed;
        });
    }

    internal static string? SummarizeReply(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return null;
        var lines = markdown.Replace("\r\n", "\n")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var raw in lines)
        {
            if (raw.StartsWith("```", StringComparison.Ordinal)) continue;
            var clean = raw.TrimStart('#', '-', '*', '>', ' ').Replace("**", "", StringComparison.Ordinal).Replace("`", "", StringComparison.Ordinal).Trim();
            if (clean.Length == 0) continue;
            return clean.Length > 200 ? clean[..200] + "…" : clean;
        }
        return null;
    }

    private void RecordFailure(string botId, BotSchedule schedule, string? error, DateTimeOffset executedAt)
    {
        _bots.MutateSchedules(botId, list =>
        {
            var target = list.FirstOrDefault(s => s.Id == schedule.Id);
            if (target is null)
            {
                target = schedule;
                target.Enabled = false;
                list.Add(target);
            }
            target.IsCompleted = false;
            target.LastRunStatus = BotScheduleRunStatus.Failed;
            target.LastRunError = error;
            var record = target.RecentRuns.LastOrDefault(r => r.ExecutedAt == executedAt);
            if (record is not null)
            {
                record.Status = BotScheduleRunStatus.Failed;
                record.Error = error;
            }
            else
            {
                AppendRunRecord(target, executedAt, executedAt, BotScheduleRunStatus.Failed, summary: null, error: error);
            }
            return true;
        });
    }

    private static void AppendRunRecord(
        BotSchedule schedule,
        DateTimeOffset scheduledAt,
        DateTimeOffset executedAt,
        string status,
        string? summary,
        string? error)
    {
        schedule.RecentRuns.Add(new BotScheduleRunRecord
        {
            ScheduledAt = scheduledAt,
            ExecutedAt = executedAt,
            Status = status,
            Summary = summary,
            Error = error,
        });
        while (schedule.RecentRuns.Count > MaxRecentRuns)
        {
            schedule.RecentRuns.RemoveAt(0);
        }
    }

    private static bool PruneCompletedHistory(List<BotSchedule> list, DateTimeOffset now)
    {
        var cutoff = now - CompletedRetention;
        var removed = list.RemoveAll(s => !s.IsBuiltIn && s.IsCompleted && (s.LastRunAt ?? s.CreatedAt) < cutoff) > 0;
        var completed = list.Where(s => !s.IsBuiltIn && s.IsCompleted)
            .OrderByDescending(s => s.LastRunAt ?? s.CreatedAt)
            .ToList();
        if (completed.Count > MaxCompletedSchedulesPerBot)
        {
            var toDrop = completed.Skip(MaxCompletedSchedulesPerBot).Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
            removed |= list.RemoveAll(s => toDrop.Contains(s.Id)) > 0;
        }
        return removed;
    }

    private void OnBotsChanged(object? sender, BotChangedEventArgs e)
    {
        // Settings toggles and new bots arrive as Bots changes; our own writes arrive as Schedules changes.
        if (e.Kind == BotChangeKind.Bots)
        {
            if (e.Bot is { } bot)
            {
                SyncBuiltIns(bot.Id);
            }
            else
            {
                foreach (var b in _bots.Bots.ToList()) SyncBuiltIns(b.Id);
            }
        }
        if (e.Kind is BotChangeKind.Bots or BotChangeKind.Schedules)
        {
            SyncTimer();
        }
    }

    /// <summary>Keeps the built-in schedules in line with the bot's look-around and memory-maintenance settings.</summary>
    internal void SyncBuiltIns(string botId)
    {
        if (_syncing) return;
        var bot = _bots.Bots.FirstOrDefault(b => b.Id == botId);
        if (bot is null) return;
        _syncing = true;
        try
        {
            var now = _time.GetUtcNow();
            _bots.MutateSchedules(botId, list =>
                SyncBuiltIn(list, BotScheduleKinds.LookAround, bot.LookAroundEnabled, LookAroundCron(bot.LookAroundIntervalHours), LookAroundPrompt, now)
                | SyncBuiltIn(list, BotScheduleKinds.MemoryMaintenance, bot.TidyUpMemoryEnabled, MemoryMaintenanceCron, MemoryMaintenancePrompt, now));
        }
        finally
        {
            _syncing = false;
        }
    }

    public static string LookAroundCron(int intervalHours)
    {
        var step = Math.Clamp(intervalHours, 1, 24);
        return step switch
        {
            1 => "0 * * * *",
            24 => "0 0 * * *",
            _ => $"0 */{step} * * *",
        };
    }

    private static bool SyncBuiltIn(List<BotSchedule> list, string kind, bool enabled, string cron, string prompt, DateTimeOffset now)
    {
        var s = list.FirstOrDefault(x => x.Kind == kind);
        if (s is null)
        {
            list.Add(new BotSchedule
            {
                Id = kind,
                Kind = kind,
                Prompt = prompt,
                Cron = cron,
                Enabled = enabled,
                CreatedBy = "octopus",
                CreatedAt = now,
                NextRunAt = enabled && CronExpression.TryParse(cron, out var e) ? e!.Next(now) : null,
            });
            return true;
        }

        var changed = false;
        if (s.Prompt != prompt)
        {
            s.Prompt = prompt;
            changed = true;
        }
        if (s.Cron != cron || s.Enabled != enabled)
        {
            s.Cron = cron;
            s.Enabled = enabled;
            // A new interval, or switching back on, starts from now.
            s.NextRunAt = enabled && CronExpression.TryParse(cron, out var e) ? e!.Next(now) : null;
            changed = true;
        }
        return changed;
    }

    public void Dispose()
    {
        IDisposable? timer;
        lock (_timerGate)
        {
            if (_disposed) return;
            _disposed = true;
            timer = _timer;
            _timer = null;
        }
        _bots.Changed -= OnBotsChanged;
        timer?.Dispose();
    }
}
