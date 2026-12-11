using Avalonia.Threading;
using Octopus.Agents;
using Octopus.App.AgentGui;
using Octopus.App.Bots;
using Octopus.App.Collab;
using Octopus.App.Terminals;
using Octopus.App.Windows;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Storage;

namespace Octopus.App.Services;

/// <summary>Input specification for creating or updating a project-level scheduled agent task (Issue #285).</summary>
public sealed record ProjectScheduleSpec(
    string ProjectId,
    string Title,
    string AgentId,
    string Prompt,
    ProjectScheduleKind Kind,
    DateTimeOffset? RunAt = null,
    string? TimeOfDay = null,
    IReadOnlyList<int>? DaysOfWeek = null,
    string? Cron = null,
    string? TimeZoneId = null,
    ProjectScheduleMisfirePolicy MisfirePolicy = ProjectScheduleMisfirePolicy.Skip,
    string? Model = null,
    string? Effort = null,
    bool Enabled = true);

/// <summary>Outcome of launching an agent session for a scheduled task (used by scheduler and unit-test hooks).</summary>
public sealed record ScheduledSessionLaunchResult(
    bool Succeeded,
    string? SessionItemId = null,
    string? Summary = null,
    string? Error = null,
    bool IsCompletedSynchronously = false);

/// <summary>Manages CRUD, due evaluation, deduplication, run history, and session launch for project-level scheduled tasks.</summary>
public interface IProjectScheduler
{
    event EventHandler? Changed;
    void Start();
    IReadOnlyList<ProjectSchedule> List(string? projectId = null);
    ProjectSchedule? Find(string id);
    ProjectSchedule Create(ProjectScheduleSpec spec, string? createdBy = null);
    ProjectSchedule? Update(string id, ProjectScheduleSpec spec);
    bool SetEnabled(string id, bool enabled);
    bool Delete(string id);
    Task<ProjectScheduleRunRecord?> RunNowAsync(string id, CancellationToken cancellationToken = default);
    Task TickAsync(CancellationToken cancellationToken = default);
    bool OpenRunSession(string sessionItemId);
}

/// <summary>
/// Singleton background scheduler for project-level agent tasks (Issue #285).
/// Persists trigger state atomically before launching each session so restarts cannot double-fire, respects
/// <see cref="ProjectScheduleMisfirePolicy"/>, and picks up external CLI mutations via <see cref="IProjectScheduleStore.Changed"/>.
/// </summary>
public sealed class ProjectScheduler : IProjectScheduler, IDisposable
{
    public static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(20);
    public const int MaxSchedulesPerProject = 50;

    private readonly IProjectScheduleStore _store;
    private readonly IProjectService _projects;
    private readonly IAgentCatalog _catalog;
    private readonly IItemOpener _opener;
    private readonly Func<ITabContentRegistry?> _tabs;
    private readonly IBotService? _bots;
    private readonly IDetachedWindowService? _detachedWindows;
    private readonly TimeProvider _time;
    private readonly Func<Project, ProjectSchedule, ProjectScheduleRunRecord, CancellationToken, Task<ScheduledSessionLaunchResult>>? _launchOverride;

    private DispatcherTimer? _timer;
    private bool _started;
    private bool _ticking;
    private bool _disposed;

    public ProjectScheduler(
        IProjectScheduleStore store,
        IProjectService projects,
        IAgentCatalog catalog,
        IItemOpener opener,
        Func<ITabContentRegistry?> tabs,
        IBotService? bots = null,
        IDetachedWindowService? detachedWindows = null,
        TimeProvider? timeProvider = null,
        Func<Project, ProjectSchedule, ProjectScheduleRunRecord, CancellationToken, Task<ScheduledSessionLaunchResult>>? launchOverride = null)
    {
        _store = store;
        _projects = projects;
        _catalog = catalog;
        _opener = opener;
        _tabs = tabs;
        _bots = bots;
        _detachedWindows = detachedWindows;
        _time = timeProvider ?? TimeProvider.System;
        _launchOverride = launchOverride;
        _store.Changed += OnStoreChanged;
    }

    public event EventHandler? Changed;

    public void Start()
    {
        if (_disposed || _started) return;
        _started = true;
        _store.Load();

        if (Dispatcher.UIThread.CheckAccess())
        {
            StartTimerOnUi();
        }
        else
        {
            Dispatcher.UIThread.Post(StartTimerOnUi);
        }
    }

    private void StartTimerOnUi()
    {
        if (_disposed || _timer is not null) return;
        _timer = new DispatcherTimer(TickInterval, DispatcherPriority.Background, (_, _) => _ = TickAsync());
        _timer.Start();
        // Run an initial check right away so any misfired tasks or pending CLI run-now requests are processed.
        _ = TickAsync();
    }

    public IReadOnlyList<ProjectSchedule> List(string? projectId = null)
    {
        var all = _store.Current.Schedules;
        if (string.IsNullOrWhiteSpace(projectId))
        {
            return [.. all];
        }
        return [.. all.Where(s => string.Equals(s.ProjectId, projectId, StringComparison.Ordinal))];
    }

    public ProjectSchedule? Find(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        return _store.Current.Schedules.FirstOrDefault(s => string.Equals(s.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    public ProjectSchedule Create(ProjectScheduleSpec spec, string? createdBy = null)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ValidateSpec(spec, checkProjectLimit: true);

        var now = _time.GetUtcNow();
        var tzId = string.IsNullOrWhiteSpace(spec.TimeZoneId) ? _time.LocalTimeZone.Id : spec.TimeZoneId.Trim();
        var schedule = new ProjectSchedule
        {
            Id = Guid.NewGuid().ToString("N")[..8],
            ProjectId = spec.ProjectId.Trim(),
            Title = string.IsNullOrWhiteSpace(spec.Title) ? DefaultTitle(spec.Prompt) : spec.Title.Trim(),
            AgentId = spec.AgentId.Trim(),
            Model = string.IsNullOrWhiteSpace(spec.Model) ? null : spec.Model.Trim(),
            Effort = string.IsNullOrWhiteSpace(spec.Effort) ? null : spec.Effort.Trim(),
            Prompt = spec.Prompt.Trim(),
            Kind = spec.Kind,
            RunAt = spec.Kind == ProjectScheduleKind.Once ? spec.RunAt : null,
            TimeOfDay = spec.Kind is ProjectScheduleKind.Daily or ProjectScheduleKind.Weekly ? spec.TimeOfDay?.Trim() : null,
            DaysOfWeek = spec.Kind == ProjectScheduleKind.Weekly ? ProjectScheduleCalculator.NormalizeDays(spec.DaysOfWeek) : null,
            Cron = spec.Kind == ProjectScheduleKind.Cron ? spec.Cron?.Trim() : null,
            TimeZoneId = tzId,
            MisfirePolicy = spec.MisfirePolicy,
            Enabled = spec.Enabled,
            IsCompleted = false,
            CreatedBy = string.IsNullOrWhiteSpace(createdBy) ? "user" : createdBy.Trim(),
            CreatedAt = now,
            UpdatedAt = now,
        };
        schedule.NextRunAt = ProjectScheduleCalculator.ComputeNextRun(schedule, now);

        _store.Update(doc => doc.Schedules.Add(schedule));
        return Find(schedule.Id) ?? schedule;
    }

    public ProjectSchedule? Update(string id, ProjectScheduleSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ValidateSpec(spec, checkProjectLimit: false);

        var now = _time.GetUtcNow();
        ProjectSchedule? updated = null;
        _store.TryUpdate(doc =>
        {
            var existing = doc.Schedules.FirstOrDefault(s => string.Equals(s.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));
            if (existing is null) return false;

            var triggerChanged = existing.Kind != spec.Kind
                || existing.RunAt != spec.RunAt
                || !string.Equals(existing.TimeOfDay, spec.TimeOfDay?.Trim(), StringComparison.Ordinal)
                || !string.Equals(existing.Cron, spec.Cron?.Trim(), StringComparison.Ordinal)
                || !string.Equals(existing.TimeZoneId, string.IsNullOrWhiteSpace(spec.TimeZoneId) ? _time.LocalTimeZone.Id : spec.TimeZoneId.Trim(), StringComparison.Ordinal);

            existing.ProjectId = spec.ProjectId.Trim();
            existing.Title = string.IsNullOrWhiteSpace(spec.Title) ? DefaultTitle(spec.Prompt) : spec.Title.Trim();
            existing.AgentId = spec.AgentId.Trim();
            existing.Model = string.IsNullOrWhiteSpace(spec.Model) ? null : spec.Model.Trim();
            existing.Effort = string.IsNullOrWhiteSpace(spec.Effort) ? null : spec.Effort.Trim();
            existing.Prompt = spec.Prompt.Trim();
            existing.Kind = spec.Kind;
            existing.RunAt = spec.Kind == ProjectScheduleKind.Once ? spec.RunAt : null;
            existing.TimeOfDay = spec.Kind is ProjectScheduleKind.Daily or ProjectScheduleKind.Weekly ? spec.TimeOfDay?.Trim() : null;
            existing.DaysOfWeek = spec.Kind == ProjectScheduleKind.Weekly ? ProjectScheduleCalculator.NormalizeDays(spec.DaysOfWeek) : null;
            existing.Cron = spec.Kind == ProjectScheduleKind.Cron ? spec.Cron?.Trim() : null;
            existing.TimeZoneId = string.IsNullOrWhiteSpace(spec.TimeZoneId) ? _time.LocalTimeZone.Id : spec.TimeZoneId.Trim();
            existing.MisfirePolicy = spec.MisfirePolicy;
            existing.Enabled = spec.Enabled;
            existing.UpdatedAt = now;
            if (triggerChanged && existing.Kind == ProjectScheduleKind.Once && existing.RunAt > now)
            {
                existing.IsCompleted = false;
                existing.LastTriggeredScheduledAt = null;
            }
            else if (existing.IsRecurring)
            {
                existing.IsCompleted = false;
            }
            existing.NextRunAt = ProjectScheduleCalculator.ComputeNextRun(existing, now);
            updated = existing;
            return true;
        });

        return updated;
    }

    public bool SetEnabled(string id, bool enabled)
    {
        var now = _time.GetUtcNow();
        return _store.TryUpdate(doc =>
        {
            var s = doc.Schedules.FirstOrDefault(x => string.Equals(x.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));
            if (s is null) return false;
            s.Enabled = enabled;
            s.UpdatedAt = now;
            if (enabled)
            {
                if (s.IsRecurring || (s.RunAt is { } runAt && runAt > now))
                {
                    s.IsCompleted = false;
                }
                s.NextRunAt = ProjectScheduleCalculator.ComputeNextRun(s, now);
            }
            else
            {
                s.NextRunAt = null;
            }
            return true;
        });
    }

    public bool Delete(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        return _store.TryUpdate(doc => doc.Schedules.RemoveAll(s => string.Equals(s.Id, id.Trim(), StringComparison.OrdinalIgnoreCase)) > 0);
    }

    public async Task<ProjectScheduleRunRecord?> RunNowAsync(string id, CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(id)) return null;
        var now = _time.GetUtcNow();
        ProjectSchedule? snapshot = null;
        ProjectScheduleRunRecord? record = null;

        var reserved = _store.TryUpdate(doc =>
        {
            var s = doc.Schedules.FirstOrDefault(x => string.Equals(x.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));
            if (s is null) return false;

            record = new ProjectScheduleRunRecord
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
            AppendRun(s, record);
            snapshot = CloneSnapshot(s);
            return true;
        });

        if (!reserved || snapshot is null || record is null) return null;
        await LaunchAndTrackAsync(snapshot, record, cancellationToken).ConfigureAwait(false);
        return record;
    }

    public async Task TickAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || _ticking) return;
        _ticking = true;
        try
        {
            var now = _time.GetUtcNow();

            // Fast read-only pre-check to avoid disk lock when nothing needs work.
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
                var mutated = false;
                foreach (var s in doc.Schedules)
                {
                    // 1. Honor external CLI immediate run request (`octopus schedule run <id>`).
                    if (s.RunNowRequestedAt is not null)
                    {
                        s.RunNowRequestedAt = null;
                        var runRecord = new ProjectScheduleRunRecord
                        {
                            ScheduledAt = now,
                            ExecutedAt = now,
                            Status = ProjectScheduleRunStatus.Started,
                        };
                        s.LastRunAt = now;
                        s.LastRunStatus = ProjectScheduleRunStatus.Started;
                        s.LastRunError = null;
                        s.RunCount++;
                        AppendRun(s, runRecord);
                        dueToLaunch.Add((CloneSnapshot(s), runRecord));
                        mutated = true;
                        continue;
                    }

                    if (!s.Enabled || s.IsCompleted) continue;

                    if (s.NextRunAt is null)
                    {
                        var computed = ProjectScheduleCalculator.ComputeNextRun(s, now);
                        if (computed is not null)
                        {
                            s.NextRunAt = computed;
                            mutated = true;
                        }
                        continue;
                    }

                    var action = ProjectScheduleCalculator.EvaluateDue(s, now);
                    if (action == ProjectScheduleDueAction.NotDue) continue;

                    var scheduledAt = s.NextRunAt.Value;
                    s.LastTriggeredScheduledAt = scheduledAt;

                    if (action == ProjectScheduleDueAction.SkipMissed)
                    {
                        var missed = new ProjectScheduleRunRecord
                        {
                            ScheduledAt = scheduledAt,
                            ExecutedAt = now,
                            Status = ProjectScheduleRunStatus.Missed,
                            Error = "Skipped because Octopus was offline or asleep past the scheduled window.",
                        };
                        s.LastRunStatus = ProjectScheduleRunStatus.Missed;
                        s.LastRunError = missed.Error;
                        AppendRun(s, missed);
                        AdvanceScheduleAfterTrigger(s, now);
                        mutated = true;
                        continue;
                    }

                    // RunOnTime or RunMissedCatchUp: persist advancement & dedup marker BEFORE launching session!
                    var record = new ProjectScheduleRunRecord
                    {
                        ScheduledAt = scheduledAt,
                        ExecutedAt = now,
                        Status = ProjectScheduleRunStatus.Started,
                    };
                    s.LastRunAt = now;
                    s.LastRunStatus = ProjectScheduleRunStatus.Started;
                    s.LastRunError = null;
                    s.RunCount++;
                    AppendRun(s, record);
                    AdvanceScheduleAfterTrigger(s, now);
                    dueToLaunch.Add((CloneSnapshot(s), record));
                    mutated = true;
                }
                return mutated;
            });

            foreach (var (schedule, record) in dueToLaunch)
            {
                if (cancellationToken.IsCancellationRequested || _disposed) break;
                await LaunchAndTrackAsync(schedule, record, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _ticking = false;
        }
    }

    public bool OpenRunSession(string sessionItemId)
    {
        if (string.IsNullOrWhiteSpace(sessionItemId)) return false;
        if (_detachedWindows?.FocusIfOpen(DetachedWindowKeys.ForItem(sessionItemId)) == true)
        {
            return true;
        }
        if (_bots?.IsBotMode == true)
        {
            _bots.SetBotMode(false);
        }
        if (_projects.FindProjectOf(sessionItemId) is null)
        {
            return false;
        }
        _projects.ActivateItem(sessionItemId);
        return true;
    }

    private async Task LaunchAndTrackAsync(
        ProjectSchedule schedule,
        ProjectScheduleRunRecord record,
        CancellationToken cancellationToken)
    {
        var project = _projects.Projects.FirstOrDefault(p => string.Equals(p.Id, schedule.ProjectId, StringComparison.Ordinal));
        if (project is null)
        {
            RecordRunOutcome(schedule.Id, record.Id, ProjectScheduleRunStatus.Failed, sessionItemId: null, summary: null, error: $"Project '{schedule.ProjectId}' not found.");
            return;
        }

        if (_launchOverride is not null)
        {
            try
            {
                var res = await _launchOverride(project, schedule, record, cancellationToken).ConfigureAwait(false);
                var status = !res.Succeeded
                    ? ProjectScheduleRunStatus.Failed
                    : (res.IsCompletedSynchronously ? ProjectScheduleRunStatus.Completed : ProjectScheduleRunStatus.Started);
                RecordRunOutcome(schedule.Id, record.Id, status, res.SessionItemId, res.Summary, res.Error);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                RecordRunOutcome(schedule.Id, record.Id, ProjectScheduleRunStatus.Failed, null, null, ex.Message);
            }
            return;
        }

        if (!ProjectLocation.CanRunAgents(project))
        {
            RecordRunOutcome(schedule.Id, record.Id, ProjectScheduleRunStatus.Failed, null, null, $"Project '{project.Name}' does not support local agent execution.");
            return;
        }

        if (_catalog.Find(schedule.AgentId) is null)
        {
            RecordRunOutcome(schedule.Id, record.Id, ProjectScheduleRunStatus.Failed, null, null, $"Agent '{schedule.AgentId}' is not in the catalog.");
            return;
        }

        try
        {
            var title = string.IsNullOrWhiteSpace(schedule.Title)
                ? $"[Scheduled] {schedule.AgentId}"
                : schedule.Title;

            // Permission is intentionally null so the session inherits the agent's/project's configured permission & approval policy.
            var launch = new AgentLaunchOptions
            {
                Model = schedule.Model,
                Effort = schedule.Effort,
                Permission = null,
                Prompt = schedule.Prompt,
            };

            ProjectItem? created = null;
            AgentGuiTabViewModel? guiVm = null;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                created = _opener.OpenAgentInProject(
                    project,
                    schedule.AgentId,
                    launch,
                    customTitle: title,
                    activate: false);

                if (created is null) return;
                var registry = _tabs();
                if (registry is null) return;

                if (created.Surface == AgentSurface.Gui)
                {
                    if (registry.TryEnsureAgentGuiStartedHeadless(project, created))
                    {
                        guiVm = registry.GetOpenAgentGuis().FirstOrDefault(v => string.Equals(((ICollabSessionBridge)v).ItemId, created.Id, StringComparison.Ordinal));
                    }
                    else
                    {
                        var ctrl = registry.GetOrCreate(project, created);
                        guiVm = ctrl.DataContext as AgentGuiTabViewModel;
                    }
                }
                else
                {
                    var ctrl = registry.GetOrCreate(project, created);
                    if (ctrl is TerminalTabView termView)
                    {
                        termView.EnsureStarted(startWhenHidden: true);
                    }
                }
            });

            if (created is null)
            {
                RecordRunOutcome(schedule.Id, record.Id, ProjectScheduleRunStatus.Failed, null, null, $"Failed to create agent session for '{schedule.AgentId}'.");
                return;
            }

            RecordRunOutcome(schedule.Id, record.Id, ProjectScheduleRunStatus.Started, created.Id, summary: null, error: null);

            if (guiVm is not null)
            {
                var scheduleId = schedule.Id;
                var runId = record.Id;
                var itemId = created.Id;
                void OnFinished(string finishedItemId, string? finishedOpId, string? finalMarkdown, bool cancelled, string? turnError)
                {
                    if (!string.Equals(finishedItemId, itemId, StringComparison.Ordinal)) return;
                    guiVm.TurnFinished -= OnFinished;
                    var succeeded = !cancelled && string.IsNullOrWhiteSpace(turnError);
                    var finalStatus = succeeded ? ProjectScheduleRunStatus.Completed : ProjectScheduleRunStatus.Failed;
                    var summary = TruncateSummary(finalMarkdown);
                    var error = succeeded
                        ? null
                        : !string.IsNullOrWhiteSpace(turnError)
                            ? turnError
                            : "Agent turn cancelled.";
                    RecordRunOutcome(scheduleId, runId, finalStatus, itemId, summary, error);
                }
                guiVm.TurnFinished += OnFinished;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            RecordRunOutcome(schedule.Id, record.Id, ProjectScheduleRunStatus.Failed, null, null, ex.Message);
        }
    }

    private void RecordRunOutcome(
        string scheduleId,
        string runId,
        ProjectScheduleRunStatus status,
        string? sessionItemId,
        string? summary,
        string? error)
    {
        _store.TryUpdate(doc =>
        {
            var s = doc.Schedules.FirstOrDefault(x => string.Equals(x.Id, scheduleId, StringComparison.OrdinalIgnoreCase));
            if (s is null) return false;
            var rec = s.RecentRuns.FirstOrDefault(r => string.Equals(r.Id, runId, StringComparison.OrdinalIgnoreCase));
            if (rec is not null)
            {
                rec.Status = status;
                if (!string.IsNullOrWhiteSpace(sessionItemId)) rec.SessionItemId = sessionItemId;
                if (!string.IsNullOrWhiteSpace(summary)) rec.Summary = summary;
                rec.Error = error;
            }
            s.LastRunStatus = status;
            s.LastRunError = error;
            if (!string.IsNullOrWhiteSpace(sessionItemId))
            {
                s.LastSessionItemId = sessionItemId;
            }
            return true;
        });
    }

    private static void AdvanceScheduleAfterTrigger(ProjectSchedule s, DateTimeOffset now)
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

    private void ValidateSpec(ProjectScheduleSpec spec, bool checkProjectLimit)
    {
        if (string.IsNullOrWhiteSpace(spec.ProjectId))
        {
            throw new ArgumentException("ProjectId is required.", nameof(spec));
        }
        if (string.IsNullOrWhiteSpace(spec.AgentId))
        {
            throw new ArgumentException("AgentId is required.", nameof(spec));
        }
        if (string.IsNullOrWhiteSpace(spec.Prompt))
        {
            throw new ArgumentException("Prompt is required.", nameof(spec));
        }
        if (checkProjectLimit && List(spec.ProjectId).Count >= MaxSchedulesPerProject)
        {
            throw new InvalidOperationException($"Maximum of {MaxSchedulesPerProject} scheduled tasks per project reached.");
        }

        var probe = new ProjectSchedule
        {
            Kind = spec.Kind,
            RunAt = spec.RunAt,
            TimeOfDay = spec.TimeOfDay,
            DaysOfWeek = spec.DaysOfWeek is null ? null : [.. spec.DaysOfWeek],
            Cron = spec.Cron,
            TimeZoneId = string.IsNullOrWhiteSpace(spec.TimeZoneId) ? _time.LocalTimeZone.Id : spec.TimeZoneId.Trim(),
        };
        if (!ProjectScheduleCalculator.TryValidateTrigger(probe, out _, out var error))
        {
            throw new ArgumentException(error ?? "Invalid schedule trigger.", nameof(spec));
        }
    }

    private static string DefaultTitle(string prompt)
    {
        var single = prompt.Trim().ReplaceLineEndings(" ");
        return single.Length <= 48 ? single : single[..48] + "…";
    }

    private static string? TruncateSummary(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var flat = text.Trim().ReplaceLineEndings(" ");
        return flat.Length <= 200 ? flat : flat[..200] + "…";
    }

    private static ProjectSchedule CloneSnapshot(ProjectSchedule s) => new()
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
        Changed?.Invoke(this, EventArgs.Empty);
        if (_started && !_disposed && _store.Current.Schedules.Any(s => s.RunNowRequestedAt is not null))
        {
            Dispatcher.UIThread.Post(() => _ = TickAsync());
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _store.Changed -= OnStoreChanged;
        if (_timer is { } timer)
        {
            _timer = null;
            timer.Stop();
        }
    }
}
