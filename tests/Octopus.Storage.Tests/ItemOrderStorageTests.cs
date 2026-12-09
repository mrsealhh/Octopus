using Octopus.Core.Projects;
using Octopus.Core.Settings;
using Xunit;

namespace Octopus.Storage.Tests;

public sealed class ItemOrderStorageTests
{
    [Fact]
    public async Task Manual_order_pins_and_activity_timestamps_round_trip_through_JsonProjectStore()
    {
        using var paths = new TempPaths();
        var ct = TestContext.Current.CancellationToken;
        var parent = new ProjectItem
        {
            Id = "lead-1",
            Kind = ProjectItemKind.Agent,
            AgentId = "claude",
            Title = "Lead",
            LastActivityAt = new DateTimeOffset(2026, 5, 1, 10, 0, 0, TimeSpan.Zero),
        };
        var child = new ProjectItem
        {
            Id = "child-1",
            Kind = ProjectItemKind.Agent,
            AgentId = "codex",
            Title = "Worker",
            ParentItemId = parent.Id,
            LastActivityAt = new DateTimeOffset(2026, 5, 1, 10, 5, 0, TimeSpan.Zero),
        };
        var solo = new ProjectItem
        {
            Id = "solo-1",
            Kind = ProjectItemKind.Agent,
            AgentId = "codex",
            Title = "Solo CLI",
        };

        var doc = new ProjectsDocument
        {
            ActiveProjectId = "p1",
            Projects =
            [
                new Project
                {
                    Id = "p1",
                    Name = "Demo",
                    Path = "/tmp/demo",
                    Items = [solo, parent, child],
                    ItemSortMode = ProjectItemSortMode.Manual,
                    PinnedItemIds = [solo.Id, "stale-id", child.Id, solo.Id],
                    ManualItemOrder = [solo.Id, parent.Id, "stale-id", child.Id],
                    // Also include a secret env key so SanitizeForSave exercises its Project clone path.
                    RunConfigurations =
                    [
                        new ProjectRunConfiguration
                        {
                            Id = "rc1",
                            Name = "Dev",
                            Command = "npm run dev",
                            Env = new Dictionary<string, string>(StringComparer.Ordinal) { ["SECRET"] = "strip-me" },
                            SecretEnvKeys = ["SECRET"],
                        },
                    ],
                },
            ],
        };

        var store = new JsonProjectStore(paths);
        await store.SaveAsync(doc, ct);
        var loaded = await store.LoadAsync(ct);

        var project = Assert.Single(loaded.Projects);
        Assert.Equal(ProjectItemSortMode.Manual, project.ItemSortMode);
        Assert.Equal([solo.Id], project.PinnedItemIds);
        Assert.Equal([solo.Id, parent.Id], project.ManualItemOrder);
        Assert.Equal(parent.LastActivityAt, project.Items.Single(i => i.Id == parent.Id).LastActivityAt);
        Assert.Equal(child.LastActivityAt, project.Items.Single(i => i.Id == child.Id).LastActivityAt);
        Assert.Null(project.Items.Single(i => i.Id == solo.Id).LastActivityAt);
    }

    [Fact]
    public async Task Legacy_projects_json_without_sort_fields_defaults_to_auto_mode()
    {
        using var paths = new TempPaths();
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(paths.DataDirectory);
        await File.WriteAllTextAsync(
            paths.ProjectsFile,
            """{ "version": 1, "projects": [ { "id": "p1", "name": "Legacy", "path": "/tmp/legacy" } ] }""",
            ct);

        var loaded = await new JsonProjectStore(paths).LoadAsync(ct);
        var project = Assert.Single(loaded.Projects);
        Assert.Equal(ProjectItemSortMode.Auto, project.ItemSortMode);
        Assert.NotNull(project.PinnedItemIds);
        Assert.Empty(project.PinnedItemIds);
        Assert.NotNull(project.ManualItemOrder);
        Assert.Empty(project.ManualItemOrder);
    }

    [Fact]
    public async Task Completion_metadata_round_trips_with_camelCase_enum_and_omits_nulls()
    {
        using var paths = new TempPaths();
        var ct = TestContext.Current.CancellationToken;
        var completedAt = new DateTimeOffset(2026, 6, 1, 12, 30, 0, TimeSpan.Zero);
        var erroredAt = new DateTimeOffset(2026, 6, 1, 12, 45, 0, TimeSpan.Zero);

        var completed = new ProjectItem
        {
            Id = "done-1",
            Kind = ProjectItemKind.Agent,
            AgentId = "claude",
            Title = "Done",
            LastCompletedAt = completedAt,
            LastOutcome = SessionOutcome.Completed,
        };
        var errored = new ProjectItem
        {
            Id = "err-1",
            Kind = ProjectItemKind.Agent,
            AgentId = "codex",
            Title = "Errored",
            LastCompletedAt = erroredAt,
            LastOutcome = SessionOutcome.Error,
        };
        var cancelled = new ProjectItem
        {
            Id = "cancel-1",
            Kind = ProjectItemKind.Agent,
            AgentId = "claude",
            Title = "Cancelled",
            LastOutcome = SessionOutcome.Cancelled,
        };
        var fresh = new ProjectItem
        {
            Id = "fresh-1",
            Kind = ProjectItemKind.Agent,
            AgentId = "claude",
            Title = "Fresh",
        };

        var doc = new ProjectsDocument
        {
            Projects =
            [
                new Project
                {
                    Id = "p1",
                    Name = "Demo",
                    Path = "/tmp/demo",
                    Items = [completed, errored, cancelled, fresh],
                },
            ],
        };

        var store = new JsonProjectStore(paths);
        await store.SaveAsync(doc, ct);

        var rawJson = await File.ReadAllTextAsync(paths.ProjectsFile, ct);
        Assert.Contains("\"lastOutcome\": \"completed\"", rawJson, StringComparison.Ordinal);
        Assert.Contains("\"lastOutcome\": \"error\"", rawJson, StringComparison.Ordinal);
        Assert.Contains("\"lastOutcome\": \"cancelled\"", rawJson, StringComparison.Ordinal);

        var loaded = await store.LoadAsync(ct);
        var project = Assert.Single(loaded.Projects);

        var loadedDone = project.Items.Single(i => i.Id == completed.Id);
        Assert.Equal(completedAt, loadedDone.LastCompletedAt);
        Assert.Equal(SessionOutcome.Completed, loadedDone.LastOutcome);

        var loadedErr = project.Items.Single(i => i.Id == errored.Id);
        Assert.Equal(erroredAt, loadedErr.LastCompletedAt);
        Assert.Equal(SessionOutcome.Error, loadedErr.LastOutcome);

        var loadedCancelled = project.Items.Single(i => i.Id == cancelled.Id);
        Assert.Null(loadedCancelled.LastCompletedAt);
        Assert.Equal(SessionOutcome.Cancelled, loadedCancelled.LastOutcome);

        var loadedFresh = project.Items.Single(i => i.Id == fresh.Id);
        Assert.Null(loadedFresh.LastCompletedAt);
        Assert.Null(loadedFresh.LastOutcome);
    }

    [Fact]
    public async Task Sidebar_project_status_filters_round_trip_and_omit_All_entries()
    {
        using var paths = new TempPaths();
        var store = new JsonSettingsStore(paths);
        store.Load();
        store.Update(s =>
        {
            s.Sidebar.ProjectStatusFilters["p-working"] = SessionStatusFilter.Working;
            s.Sidebar.ProjectStatusFilters["p-completed"] = SessionStatusFilter.Completed;
            s.Sidebar.ProjectStatusFilters["p-all"] = SessionStatusFilter.All;
        });
        store.Flush();

        var rawJson = await File.ReadAllTextAsync(paths.SettingsFile, TestContext.Current.CancellationToken);
        Assert.Contains("\"p-working\": \"working\"", rawJson, StringComparison.Ordinal);
        Assert.Contains("\"p-completed\": \"completed\"", rawJson, StringComparison.Ordinal);
        Assert.DoesNotContain("\"p-all\"", rawJson, StringComparison.Ordinal);

        var reloaded = new JsonSettingsStore(paths);
        reloaded.Load();
        Assert.Equal(2, reloaded.Current.Sidebar.ProjectStatusFilters.Count);
        Assert.Equal(SessionStatusFilter.Working, reloaded.Current.Sidebar.ProjectStatusFilters["p-working"]);
        Assert.Equal(SessionStatusFilter.Completed, reloaded.Current.Sidebar.ProjectStatusFilters["p-completed"]);
        Assert.False(reloaded.Current.Sidebar.ProjectStatusFilters.ContainsKey("p-all"));
    }
}
