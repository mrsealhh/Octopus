using Octopus.Agents;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Storage;

namespace Octopus.Runtime.Headless;

/// <summary>
/// Pure-.NET background scheduler for project-level agent tasks (<c>project-schedules.json</c>) on headless hosts
/// (<c>Octopus.Host</c> and CLI daemon). Uses <see cref="PeriodicTimer"/> via <see cref="HostDispatcher"/> with
/// zero UI-thread overhead and fast read-only pre-checks so idle ticks allocate nothing.
/// </summary>
public sealed class HeadlessProjectScheduler : IDisposable
{
    public static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(20);

    private readonly IProjectScheduleStore _store;
    private readonly IProjectService _projects;
    private readonly IAgentCatalog _catalog;
    private readonly Func<IRuntimeSessionHost?> _sessions;
    private readonly TimeProvider _time;

    private IDisposable? _timer;
    private bool _started;
    private int _ticking;
    private bool _disposed;

    public HeadlessProjectScheduler(
        IProjectScheduleStore store,
        IProjectService projects,
        IAgentCatalog catalog,
        Func<IRuntimeSessionHost?> sessions,
        TimeProvider? timeProvider = null)
    {
        _store = store;
        _projects = projects;
        _catalog = catalog;
        _sessions = sessions;
        _time = timeProvider ?? TimeProvider.System;
        _store.Changed += OnStoreChanged;
    }

    public void Start()
    {
        if (_disposed || _started) return;
        _started = true;
        _store.Load();
        _timer = HostDispatcher.StartPeriodic(TickInterval, () => TickAsync(), _time);
        _ = TickAsync();
    }

    public async Task TickAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || Interlocked.CompareExchange(ref _ticking, 1, 0) != 0) return;
        try
        {
            var now = _time.GetUtcNow();
            var current = _store.Current.Schedules;
            var anyWork = false;
            for (var i = 0; i < current.Count; i++)
            {
                var s = current[i];
                if (s.RunNowRequestedAt is not null
                    || (s.Enabled && !s.IsCompleted && (s.NextRunAt is null || s.NextRunAt <= now)))
                {
                    anyWork = true;
                    break;
                }
            }
            if (!anyWork) return;

            var dueToLaunch = new List<(ProjectSchedule Schedule, ProjectScheduleRunRecord Record)>();
            _store.TryUpdate(doc =>
            {
                var changed = false;
                for (var i = 0; i < doc.Schedules.Count; i++)
                {
                    var s = doc.Schedules[i];

                    if (s.RunNowRequestedAt is not null)
                    {
                        var rec = new ProjectScheduleRunRecord
                        {
                            ScheduledAt = now,
                            ExecutedAt = now,
                            Status = ProjectScheduleRunStatus.Started,
                        };
                        s.RunNowRequestedAt = null;
                        s.LastRunAt = now;
                        s.LastRunStatus = ProjectScheduleRunStatus.Started;
                        s.LastRunError = null;
                        s.RunCount++;
                        AppendRun(s, rec);
                        dueToLaunch.Add((Clone(s), rec));
                        changed = true;
                        continue;
                    }

                    if (!s.Enabled || s.IsCompleted) continue;

                    if (s.NextRunAt is null)
                    {
                        s.NextRunAt = ProjectScheduleCalculator.ComputeNextRun(s, now);
                        if (s.NextRunAt is null)
                        {
                            s.Enabled = false;
                            s.IsCompleted = true;
                        }
                        changed = true;
                        continue;
                    }

                    if (s.NextRunAt > now) continue;

                    var scheduledAt = s.NextRunAt.Value;
                    var isMisfired = now - scheduledAt > ProjectScheduleCalculator.DefaultGraceWindow;
                    if (isMisfired && s.MisfirePolicy == ProjectScheduleMisfirePolicy.Skip)
                    {
                        AppendRun(s, new ProjectScheduleRunRecord
                        {
                            ScheduledAt = scheduledAt,
                            ExecutedAt = now,
                            Status = ProjectScheduleRunStatus.Missed,
                            Summary = "Missed (host was offline past misfire grace window).",
                        });
                        s.LastTriggeredScheduledAt = scheduledAt;
                        AdvanceSchedule(s, now);
                        changed = true;
                        continue;
                    }

                    var runRecord = new ProjectScheduleRunRecord
                    {
                        ScheduledAt = scheduledAt,
                        ExecutedAt = now,
                        Status = ProjectScheduleRunStatus.Started,
                    };
                    s.LastTriggeredScheduledAt = scheduledAt;
                    s.LastRunAt = now;
                    s.LastRunStatus = ProjectScheduleRunStatus.Started;
                    s.LastRunError = null;
                    s.RunCount++;
                    AppendRun(s, runRecord);
                    AdvanceSchedule(s, now);
                    dueToLaunch.Add((Clone(s), runRecord));
                    changed = true;
                }
                return changed;
            });

            foreach (var (schedule, record) in dueToLaunch)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await LaunchAsync(schedule, record, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            Volatile.Write(ref _ticking, 0);
        }
    }

    private async Task LaunchAsync(ProjectSchedule schedule, ProjectScheduleRunRecord record, CancellationToken ct)
    {
        var project = _projects.Projects.FirstOrDefault(p => string.Equals(p.Id, schedule.ProjectId, StringComparison.Ordinal));
        if (project is null)
        {
            RecordOutcome(schedule.Id, record.Id, ProjectScheduleRunStatus.Failed, null, null, $"Project '{schedule.ProjectId}' was not found.");
            return;
        }
        var def = _catalog.Find(schedule.AgentId);
        if (def is null || !def.SupportsAcp)
        {
            RecordOutcome(schedule.Id, record.Id, ProjectScheduleRunStatus.Failed, null, null, $"Agent '{schedule.AgentId}' does not support headless ACP execution.");
            return;
        }

        try
        {
            var title = string.IsNullOrWhiteSpace(schedule.Title) ? $"[Scheduled] {schedule.AgentId}" : schedule.Title;
            var item = new ProjectItem
            {
                Kind = ProjectItemKind.Agent,
                AgentId = def.Id,
                Title = title,
                Surface = AgentSurface.Gui,
                Launch = new AgentLaunchOptions
                {
                    Model = schedule.Model,
                    Effort = schedule.Effort,
                },
            };
            _projects.AddItem(project, item);
            await _projects.FlushAsync().ConfigureAwait(false);

            var target = _sessions()?.GetOrCreateConversationTarget(project, item);
            if (target is null)
            {
                RecordOutcome(schedule.Id, record.Id, ProjectScheduleRunStatus.Failed, item.Id, null, "Headless session host is unavailable.");
                return;
            }

            RecordOutcome(schedule.Id, record.Id, ProjectScheduleRunStatus.Started, item.Id, null, null);
            var opId = $"psched_{schedule.Id}_{record.Id}";

            void OnFinished(string finishedItemId, string? finishedOpId, string? finalMarkdown, bool cancelled, string? turnError)
            {
                if (!string.Equals(finishedOpId, opId, StringComparison.Ordinal)) return;
                target.TurnFinished -= OnFinished;
                var ok = !cancelled && string.IsNullOrWhiteSpace(turnError);
                var status = ok ? ProjectScheduleRunStatus.Completed : ProjectScheduleRunStatus.Failed;
                var summary = string.IsNullOrWhiteSpace(finalMarkdown)
                    ? null
                    : finalMarkdown.Trim().ReplaceLineEndings(" ") is { Length: > 200 } flat ? flat[..200] + "…" : finalMarkdown.Trim().ReplaceLineEndings(" ");
                RecordOutcome(schedule.Id, record.Id, status, item.Id, summary, ok ? null : (turnError ?? "Agent turn cancelled."));
            }

            target.TurnFinished += OnFinished;
            var accepted = await target.DeliverPromptAsync(schedule.Prompt, attachments: null, opId: opId, permissionOverride: null, ct).ConfigureAwait(false);
            if (!accepted)
            {
                target.TurnFinished -= OnFinished;
                RecordOutcome(schedule.Id, record.Id, ProjectScheduleRunStatus.Failed, item.Id, null, "Agent session did not accept the scheduled prompt.");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            RecordOutcome(schedule.Id, record.Id, ProjectScheduleRunStatus.Failed, null, null, ex.Message);
        }
    }

    private void RecordOutcome(string scheduleId, string runId, ProjectScheduleRunStatus status, string? itemId, string? summary, string? error)
    {
        _store.TryUpdate(doc =>
        {
            var s = doc.Schedules.FirstOrDefault(x => string.Equals(x.Id, scheduleId, StringComparison.OrdinalIgnoreCase));
            if (s is null) return false;
            var rec = s.RecentRuns.FirstOrDefault(r => string.Equals(r.Id, runId, StringComparison.OrdinalIgnoreCase));
            if (rec is not null)
            {
                rec.Status = status;
                if (!string.IsNullOrWhiteSpace(itemId)) rec.SessionItemId = itemId;
                if (!string.IsNullOrWhiteSpace(summary)) rec.Summary = summary;
                rec.Error = error;
            }
            s.LastRunStatus = status;
            s.LastRunError = error;
            if (!string.IsNullOrWhiteSpace(itemId)) s.LastSessionItemId = itemId;
            return true;
        });
    }

    private static void AdvanceSchedule(ProjectSchedule s, DateTimeOffset now)
    {
        if (!s.IsRecurring)
        {
            s.NextRunAt = null;
            s.Enabled = false;
            s.IsCompleted = true;
            return;
        }
        s.NextRunAt = ProjectScheduleCalculator.ComputeNextRun(s, now);
        if (s.NextRunAt is null)
        {
            s.Enabled = false;
            s.IsCompleted = true;
        }
    }

    private static void AppendRun(ProjectSchedule s, ProjectScheduleRunRecord record)
    {
        s.RecentRuns.Add(record);
        if (s.RecentRuns.Count > ProjectScheduleCalculator.MaxRecentRuns)
        {
            s.RecentRuns.RemoveRange(0, s.RecentRuns.Count - ProjectScheduleCalculator.MaxRecentRuns);
        }
    }

    private static ProjectSchedule Clone(ProjectSchedule s) => new()
    {
        Id = s.Id,
        ProjectId = s.ProjectId,
        Title = s.Title,
        AgentId = s.AgentId,
        Model = s.Model,
        Effort = s.Effort,
        Prompt = s.Prompt,
        Kind = s.Kind,
        RunAt = s.RunAt,
        TimeOfDay = s.TimeOfDay,
        DaysOfWeek = s.DaysOfWeek is null ? null : [.. s.DaysOfWeek],
        Cron = s.Cron,
        TimeZoneId = s.TimeZoneId,
        MisfirePolicy = s.MisfirePolicy,
        Enabled = s.Enabled,
        IsCompleted = s.IsCompleted,
        CreatedBy = s.CreatedBy,
        CreatedAt = s.CreatedAt,
        UpdatedAt = s.UpdatedAt,
        NextRunAt = s.NextRunAt,
        LastRunAt = s.LastRunAt,
        LastTriggeredScheduledAt = s.LastTriggeredScheduledAt,
        LastRunStatus = s.LastRunStatus,
        LastRunError = s.LastRunError,
        LastSessionItemId = s.LastSessionItemId,
        RunCount = s.RunCount,
    };

    private void OnStoreChanged(object? sender, EventArgs e)
    {
        if (_started && !_disposed && _store.Current.Schedules.Any(static s => s.RunNowRequestedAt is not null))
        {
            _ = TickAsync();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _store.Changed -= OnStoreChanged;
        _timer?.Dispose();
        _timer = null;
    }
}
