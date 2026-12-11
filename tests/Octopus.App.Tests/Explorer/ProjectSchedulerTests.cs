using Avalonia.Headless.XUnit;
using Octopus.Agents;
using Octopus.App.Composition;
using Octopus.App.Explorer.Schedules;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests.Explorer;

public sealed class ProjectSchedulerTests
{
    private sealed class MutableTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtc;
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void SetUtcNow(DateTimeOffset utcNow) => _utcNow = utcNow;
        public void Advance(TimeSpan delta) => _utcNow += delta;
    }

    private sealed class RecordingItemOpener(IProjectService projects) : IItemOpener
    {
        public List<(Project Project, string AgentId, AgentLaunchOptions? Launch, string? CustomTitle, bool Activate)> Opened { get; } = [];

        public ProjectItem? OpenTerminal(string? workspaceId = null, string? workingDirectory = null) => null;

        public ProjectItem? OpenAgent(string agentId, AgentLaunchOptions? launch = null, string? workspaceId = null, string? workingDirectory = null, string? parentItemId = null) =>
            projects.Current is { } p ? OpenAgentInProject(p, agentId, launch, workspaceId, workingDirectory, parentItemId, customTitle: null, activate: true) : null;

        public ProjectItem? OpenAgentInProject(Project project, string agentId, AgentLaunchOptions? launch = null, string? workspaceId = null, string? workingDirectory = null, string? parentItemId = null, string? customTitle = null, bool activate = true)
        {
            Opened.Add((project, agentId, launch, customTitle, activate));
            var item = new ProjectItem
            {
                Kind = ProjectItemKind.Agent,
                Title = customTitle ?? agentId,
                AgentId = agentId,
                Launch = launch,
            };
            projects.AddItem(project, item, activate: activate);
            return item;
        }

        public ProjectItem? OpenFile(string path) => null;
        public Task<ProjectItem?> OpenRemoteFileAsync(string remotePath) => Task.FromResult<ProjectItem?>(null);
        public ProjectItem? OpenView(string viewId, string title, PluginViewState? state = null) => null;
        public Task<ProjectItem?> PickAndOpenFileAsync(string? workspaceId = null) => Task.FromResult<ProjectItem?>(null);
        public Task<Project?> PickAndAddProjectAsync() => Task.FromResult<Project?>(null);
        public ProjectItem? OpenDefaultAgent(string? workspaceId = null, AgentLaunchOptions? launch = null) => null;
        public ProjectItem? OpenRunConfiguration(ProjectRunConfiguration configuration, string? workspaceId = null, IReadOnlyDictionary<string, string>? resolvedEnvironment = null) => null;
    }

    [AvaloniaFact]
    public async Task Scheduler_fires_due_task_once_and_never_duplicates_across_restart()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new InMemoryProjectScheduleStore();
        var projects = AppHost.Get<IProjectService>();
        var catalog = AppHost.Get<IAgentCatalog>();
        var opener = new RecordingItemOpener(projects);
        var projectDir = Directory.CreateTempSubdirectory("octopus-sched-test-").FullName;
        try
        {
            var project = projects.AddProject(projectDir, "sched-demo");
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 9, 8, 55, 0, TimeSpan.Zero));
            var launches = new List<(string ScheduleId, string Prompt)>();

            using var firstScheduler = new ProjectScheduler(
                store,
                projects,
                catalog,
                opener,
                () => null,
                timeProvider: clock,
                launchOverride: (proj, sched, _, _) =>
                {
                    launches.Add((sched.Id, sched.Prompt));
                    var item = opener.OpenAgentInProject(
                        proj,
                        sched.AgentId,
                        new AgentLaunchOptions
                        {
                            Model = sched.Model,
                            Effort = sched.Effort,
                            Permission = null,
                            Prompt = sched.Prompt,
                        },
                        customTitle: sched.Title,
                        activate: false);
                    return Task.FromResult(new ScheduledSessionLaunchResult(
                        Succeeded: true,
                        SessionItemId: item?.Id,
                        Summary: "All checks green",
                        IsCompletedSynchronously: true));
                });

            var schedule = firstScheduler.Create(new ProjectScheduleSpec(
                ProjectId: project.Id,
                Title: "Daily check",
                AgentId: "claude",
                Prompt: "Run tests",
                Kind: ProjectScheduleKind.Daily,
                TimeOfDay: "09:00",
                TimeZoneId: "UTC",
                MisfirePolicy: ProjectScheduleMisfirePolicy.Skip,
                Model: "claude-sonnet-4-5",
                Effort: "high"));

            // Not due yet at 08:55Z.
            await firstScheduler.TickAsync(ct);
            Assert.Empty(launches);

            // Advance to 09:00:30Z -> due once.
            clock.SetUtcNow(new DateTimeOffset(2026, 12, 9, 9, 0, 30, TimeSpan.Zero));
            await firstScheduler.TickAsync(ct);
            Assert.Single(launches);

            // Verify permission was NOT overridden (must inherit existing permission settings).
            Assert.Single(opener.Opened);
            Assert.Null(opener.Opened[0].Launch?.Permission);
            Assert.Equal("claude-sonnet-4-5", opener.Opened[0].Launch?.Model);
            Assert.Equal("high", opener.Opened[0].Launch?.Effort);
            Assert.False(opener.Opened[0].Activate);

            // Simulate app restart at 09:01:00Z with a fresh scheduler reading the same store -> must NOT duplicate.
            clock.SetUtcNow(new DateTimeOffset(2026, 12, 9, 9, 1, 0, TimeSpan.Zero));
            using var restartedScheduler = new ProjectScheduler(
                store,
                projects,
                catalog,
                opener,
                () => null,
                timeProvider: clock,
                launchOverride: (_, sched, _, _) =>
                {
                    launches.Add((sched.Id, sched.Prompt));
                    return Task.FromResult(new ScheduledSessionLaunchResult(true, IsCompletedSynchronously: true));
                });

            await restartedScheduler.TickAsync(ct);
            Assert.Single(launches);

            var persisted = restartedScheduler.Find(schedule.Id);
            Assert.NotNull(persisted);
            Assert.Single(persisted!.RecentRuns);
            Assert.Equal(ProjectScheduleRunStatus.Completed, persisted.RecentRuns[0].Status);
            Assert.Equal("All checks green", persisted.RecentRuns[0].Summary);
            Assert.Equal(new DateTimeOffset(2026, 12, 10, 9, 0, 0, TimeSpan.Zero), persisted.NextRunAt);

            // Clicking a run history record focuses the created session tab.
            var sessionId = persisted.RecentRuns[0].SessionItemId;
            Assert.False(string.IsNullOrWhiteSpace(sessionId));
            Assert.True(restartedScheduler.OpenRunSession(sessionId!));
            Assert.Equal(sessionId, projects.Current?.ActiveItemId);
        }
        finally
        {
            try { Directory.Delete(projectDir, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Scheduler_applies_skip_and_run_once_misfire_policies_and_completes_once_tasks()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new InMemoryProjectScheduleStore();
        var projects = AppHost.Get<IProjectService>();
        var catalog = AppHost.Get<IAgentCatalog>();
        var opener = new RecordingItemOpener(projects);
        var projectDir = Directory.CreateTempSubdirectory("octopus-sched-misfire-").FullName;
        try
        {
            var project = projects.AddProject(projectDir, "misfire-demo");
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 9, 8, 0, 0, TimeSpan.Zero));
            var launchedIds = new List<string>();

            using var scheduler = new ProjectScheduler(
                store,
                projects,
                catalog,
                opener,
                () => null,
                timeProvider: clock,
                launchOverride: (_, sched, _, _) =>
                {
                    launchedIds.Add(sched.Id);
                    return Task.FromResult(new ScheduledSessionLaunchResult(true, "sess_" + launchedIds.Count, "ok", IsCompletedSynchronously: true));
                });

            var skipSched = scheduler.Create(new ProjectScheduleSpec(
                ProjectId: project.Id,
                Title: "Skip task",
                AgentId: "claude",
                Prompt: "Skip if missed",
                Kind: ProjectScheduleKind.Daily,
                TimeOfDay: "09:00",
                TimeZoneId: "UTC",
                MisfirePolicy: ProjectScheduleMisfirePolicy.Skip));

            var catchUpSched = scheduler.Create(new ProjectScheduleSpec(
                ProjectId: project.Id,
                Title: "Catch-up task",
                AgentId: "claude",
                Prompt: "Run once if missed",
                Kind: ProjectScheduleKind.Daily,
                TimeOfDay: "09:00",
                TimeZoneId: "UTC",
                MisfirePolicy: ProjectScheduleMisfirePolicy.RunOnce));

            var onceSched = scheduler.Create(new ProjectScheduleSpec(
                ProjectId: project.Id,
                Title: "One-shot task",
                AgentId: "claude",
                Prompt: "Run exactly once",
                Kind: ProjectScheduleKind.Once,
                RunAt: new DateTimeOffset(2026, 12, 9, 9, 0, 0, TimeSpan.Zero),
                TimeZoneId: "UTC",
                MisfirePolicy: ProjectScheduleMisfirePolicy.RunOnce));

            // App was asleep for 3 days (until 2026-12-12 11:00Z).
            clock.SetUtcNow(new DateTimeOffset(2026, 12, 12, 11, 0, 0, TimeSpan.Zero));
            await scheduler.TickAsync(ct);

            // Skip task was NOT launched, recorded as Missed, and advanced to 2026-12-13 09:00Z.
            Assert.DoesNotContain(skipSched.Id, launchedIds);
            var afterSkip = scheduler.Find(skipSched.Id)!;
            Assert.Equal(ProjectScheduleRunStatus.Missed, afterSkip.RecentRuns[0].Status);
            Assert.Equal(new DateTimeOffset(2026, 12, 13, 9, 0, 0, TimeSpan.Zero), afterSkip.NextRunAt);

            // Catch-up task collapsed 3 missed days into 1 run and advanced to 2026-12-13 09:00Z.
            Assert.Equal(1, launchedIds.Count(id => id == catchUpSched.Id));
            var afterCatchUp = scheduler.Find(catchUpSched.Id)!;
            Assert.Equal(ProjectScheduleRunStatus.Completed, afterCatchUp.RecentRuns[0].Status);
            Assert.Equal(new DateTimeOffset(2026, 12, 13, 9, 0, 0, TimeSpan.Zero), afterCatchUp.NextRunAt);

            // One-shot task ran once and auto-disabled.
            Assert.Equal(1, launchedIds.Count(id => id == onceSched.Id));
            var afterOnce = scheduler.Find(onceSched.Id)!;
            Assert.False(afterOnce.Enabled);
            Assert.Null(afterOnce.NextRunAt);

            // Pause and resume recomputes NextRunAt cleanly.
            Assert.True(scheduler.SetEnabled(catchUpSched.Id, false));
            Assert.False(scheduler.Find(catchUpSched.Id)!.Enabled);
            Assert.True(scheduler.SetEnabled(catchUpSched.Id, true));
            Assert.True(scheduler.Find(catchUpSched.Id)!.Enabled);
            Assert.Equal(new DateTimeOffset(2026, 12, 13, 9, 0, 0, TimeSpan.Zero), scheduler.Find(catchUpSched.Id)!.NextRunAt);
        }
        finally
        {
            try { Directory.Delete(projectDir, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Scheduler_executes_external_cli_run_now_request()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new InMemoryProjectScheduleStore();
        var projects = AppHost.Get<IProjectService>();
        var catalog = AppHost.Get<IAgentCatalog>();
        var opener = new RecordingItemOpener(projects);
        var projectDir = Directory.CreateTempSubdirectory("octopus-sched-runnow-").FullName;
        try
        {
            var project = projects.AddProject(projectDir, "runnow-demo");
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 9, 8, 0, 0, TimeSpan.Zero));
            var launched = 0;

            using var scheduler = new ProjectScheduler(
                store,
                projects,
                catalog,
                opener,
                () => null,
                timeProvider: clock,
                launchOverride: (_, _, _, _) =>
                {
                    launched++;
                    return Task.FromResult(new ScheduledSessionLaunchResult(true, "sess_now", "Triggered", IsCompletedSynchronously: true));
                });

            var schedule = scheduler.Create(new ProjectScheduleSpec(
                ProjectId: project.Id,
                Title: "Nightly review",
                AgentId: "claude",
                Prompt: "Review PRs",
                Kind: ProjectScheduleKind.Daily,
                TimeOfDay: "23:00",
                TimeZoneId: "UTC"));

            // Simulate `octopus schedule run <id>` setting RunNowRequestedAt in schedules.json.
            store.Update(doc =>
            {
                doc.Schedules.First(s => s.Id == schedule.Id).RunNowRequestedAt = clock.GetUtcNow();
            });

            await scheduler.TickAsync(ct);
            Assert.Equal(1, launched);
            var updated = scheduler.Find(schedule.Id)!;
            Assert.Null(updated.RunNowRequestedAt);
            Assert.Single(updated.RecentRuns);
            Assert.Equal(ProjectScheduleRunStatus.Completed, updated.RecentRuns[0].Status);
        }
        finally
        {
            try { Directory.Delete(projectDir, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public void Schedules_panel_view_model_validates_creates_edits_and_deletes_tasks()
    {
        var store = new InMemoryProjectScheduleStore();
        var projects = AppHost.Get<IProjectService>();
        var catalog = AppHost.Get<IAgentCatalog>();
        var opener = new RecordingItemOpener(projects);
        var projectDir = Directory.CreateTempSubdirectory("octopus-sched-vm-").FullName;
        try
        {
            var project = projects.AddProject(projectDir, "vm-demo");
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 9, 8, 0, 0, TimeSpan.Zero));
            using var scheduler = new ProjectScheduler(store, projects, catalog, opener, () => null, timeProvider: clock);
            using var vm = new SchedulesPanelViewModel(scheduler, catalog, timeProvider: clock);

            vm.SetProject(project.Id);
            Assert.True(vm.IsEmpty);
            Assert.Equal(0, vm.ActiveCount);

            // Create via editor form (validation rejects empty prompt).
            vm.BeginCreate();
            Assert.True(vm.IsEditing);
            vm.FormTitle = "Morning triage";
            vm.FormAgentId = "claude";
            vm.FormKind = "weekly";
            vm.FormTimeOfDay = "09:15";
            vm.FormDaysOfWeek = "mon,wed,fri";
            vm.FormTimeZoneId = "Asia/Shanghai";
            vm.FormMisfirePolicy = "runOnce";
            vm.FormPrompt = "";
            Assert.False(vm.TrySaveEditor());
            Assert.True(vm.HasFormError);

            vm.FormPrompt = "Triage newly opened issues";
            Assert.True(vm.TrySaveEditor());
            Assert.False(vm.IsEditing);
            Assert.False(vm.IsEmpty);
            Assert.Equal(1, vm.ActiveCount);
            Assert.Single(vm.Schedules);
            Assert.Equal("Morning triage", vm.Schedules[0].Title);

            // Pause via row toggle.
            vm.Schedules[0].IsEnabled = false;
            Assert.Equal(0, vm.ActiveCount);

            // Edit existing schedule.
            vm.BeginEdit(vm.Schedules[0].Schedule);
            Assert.True(vm.IsEditExisting);
            vm.FormTitle = "Updated triage";
            vm.FormKind = "cron";
            vm.FormCron = "30 8 * * 1-5";
            Assert.True(vm.TrySaveEditor());
            Assert.Equal("Updated triage", vm.Schedules[0].Title);

            // Delete via row command.
            vm.Schedules[0].DeleteCommand.Execute(null);
            Assert.True(vm.IsEmpty);
        }
        finally
        {
            try { Directory.Delete(projectDir, recursive: true); } catch (IOException) { }
        }
    }
}
