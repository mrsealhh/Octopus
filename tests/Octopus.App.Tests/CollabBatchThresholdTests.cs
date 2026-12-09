using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Octopus.Agents;
using Octopus.App.Collab;
using Octopus.App.Collab.Ledger;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// The <c>any</c> and <c>milestone</c> join policies on the modern keyed-report ledger: the first valid explicit
/// report settles <c>any</c>; count, ratio, named member or stage alternatives settle <c>milestone</c>. Each batch
/// still suppresses member wakes and sends at most one aggregate wake to the task owner.
/// </summary>
public sealed class CollabBatchThresholdTests
{
    private sealed class RecordingBridge(string itemId, string agentId, string title, string cwd) : ICollabSessionBridge
    {
        private readonly object _gate = new();

        public string ItemId => itemId;
        public string AgentId => agentId;
        public string DisplayTitle => title;
        public string WorkingDirectory => cwd;
        public bool IsBusy { get; set; }
        public bool IsConnected { get; set; } = true;
        public string? CurrentStatusDetail { get; set; }
        public List<string> DeliveredPrompts { get; } = [];

        public Task<bool> DeliverCollabPromptAsync(CollabDeliveryRequest request, CancellationToken cancellationToken = default) =>
            DeliverCollabPromptAsync(request.PromptText, request.ThreadId, request.TaskId, cancellationToken);

        public Task<bool> DeliverCollabPromptAsync(string promptText, string? threadId = null, string? taskId = null, CancellationToken cancellationToken = default)
        {
            lock (_gate) DeliveredPrompts.Add(promptText);
            return Task.FromResult(true);
        }

        public int CancelQueuedCollabPrompts(string? threadId = null, string? taskId = null) => 0;
        public string ReadRecentSummary(int maxTurns = 5) => "Summary";
    }

    private sealed class TempPaths(string root) : IAppPaths, IDisposable
    {
        public string DataDirectory { get; set; } = Path.Combine(root, "data");
        public string CacheDirectory => Path.Combine(root, "cache");

        public void Dispose()
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    private static JsonObject Body(JsonObject toolResult)
    {
        var text = toolResult["content"]![0]!["text"]!.GetValue<string>();
        try
        {
            return JsonNode.Parse(text)!.AsObject();
        }
        catch (Exception ex)
        {
            throw new InvalidDataException($"Tool result is not a JSON object: {text}", ex);
        }
    }

    private static string Message(JsonObject result) =>
        result["content"]![0]!["text"]!.GetValue<string>();

    private sealed record Fixture(
        Project Project,
        ProjectItem Parent,
        RecordingBridge ParentBridge,
        ProjectItem[] Workers,
        RecordingBridge[] WorkerBridges,
        CollabCoordinator Coordinator,
        CollabStateStore Store);

    private static async Task<Fixture> CreateAsync(int workerCount, CollabStateStore? store = null)
    {
        await Task.Yield();
        var dir = Directory.CreateTempSubdirectory("octopus-0c-batch-threshold-").FullName;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir);
        var parent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Parent", Surface = AgentSurface.Gui };
        projects.AddItem(project, parent);
        var workers = new ProjectItem[workerCount];
        var bridges = new RecordingBridge[workerCount];
        for (var i = 0; i < workerCount; i++)
        {
            workers[i] = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = $"Worker {i + 1}", Surface = AgentSurface.Gui };
            projects.AddItem(project, workers[i], activate: false);
            bridges[i] = new RecordingBridge(workers[i].Id, "codex", workers[i].Title, dir);
        }
        var effectiveStore = store ?? AppHost.Get<CollabStateStore>();
        var coordinator = store is null
            ? (CollabCoordinator)AppHost.Get<ICollabCoordinator>()
            : new CollabCoordinator(
                projects,
                AppHost.Get<IAgentCatalog>(),
                AppHost.Get<IAgentScanner>(),
                AppHost.Get<ISettingsStore>(),
                new CollabMcpServer(),
                store: store);
        coordinator.Server.Start();
        var parentBridge = new RecordingBridge(parent.Id, "claude", parent.Title, dir);
        coordinator.RegisterGuiSession(parentBridge);
        foreach (var bridge in bridges) coordinator.RegisterGuiSession(bridge);
        return new Fixture(project, parent, parentBridge, workers, bridges, coordinator, effectiveStore);
    }

    private static CollabCoordinator NewCoordinator(CollabStateStore store) =>
        new(
            AppHost.Get<IProjectService>(),
            AppHost.Get<IAgentCatalog>(),
            AppHost.Get<IAgentScanner>(),
            AppHost.Get<ISettingsStore>(),
            new CollabMcpServer(),
            store: store);

    private static CollabBatchRecord? ReadBatch(CollabStateStore store, string batchId)
    {
        using var ledger = new CollabLedger(store);
        ledger.Restore();
        return ledger.FindBatch(batchId);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct, int timeoutMs = 4000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline) throw new TimeoutException("Condition was not met in time.");
            await Task.Delay(20, ct);
        }
    }

    private static async Task<string> OpenAsync(CollabCoordinator coordinator, ProjectItem parent, JsonObject extra, CancellationToken ct)
    {
        extra["title"] = "Threshold";
        extra["join_policy"] ??= "milestone";
        extra["wake_policy"] ??= "idle_only";
        var result = await coordinator.CallToolAsync(parent.Id, "batch_open", extra, ct);
        Assert.False(result["isError"]?.GetValue<bool>() == true, Message(result));
        return Body(result)["batch_id"]!.GetValue<string>();
    }

    private static async Task<JsonObject> DelegateAsync(
        CollabCoordinator coordinator,
        ProjectItem parent,
        ProjectItem worker,
        string goal,
        string batchId,
        string? stage,
        CancellationToken ct)
    {
        var result = await coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            new JsonObject
            {
                ["target"] = worker.Id,
                ["goal"] = goal,
                ["batch_id"] = batchId,
                ["stage"] = stage,
            },
            ct);
        Assert.False(result["isError"]?.GetValue<bool>() == true, Message(result));
        return Body(result);
    }

    private static async Task<JsonObject> ReportAsync(
        CollabCoordinator coordinator,
        ProjectItem worker,
        string threadId,
        string message,
        string status,
        CancellationToken ct,
        string? key = null,
        string? deliveryId = null)
    {
        var args = new JsonObject
        {
            ["thread_id"] = threadId,
            ["message"] = message,
            ["status"] = status,
        };
        if (key is not null) args["idempotency_key"] = key;
        if (deliveryId is not null) args["delivery_id"] = deliveryId;
        var result = await coordinator.CallToolAsync(worker.Id, "reply_thread", args, ct);
        Assert.False(result["isError"]?.GetValue<bool>() == true, Message(result));
        return Body(result);
    }

    private static Task<JsonObject> SealAsync(CollabCoordinator coordinator, ProjectItem parent, string batchId, CancellationToken ct, string? key = null)
    {
        var args = new JsonObject { ["batch_id"] = batchId };
        if (key is not null) args["idempotency_key"] = key;
        return coordinator.CallToolAsync(parent.Id, "batch_seal", args, ct);
    }

    [AvaloniaFact, FreshApp]
    public async Task Any_settles_on_the_first_explicit_report_and_never_wakes_again()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(3);
        using var _ = f.Coordinator;
        var batchId = await OpenAsync(f.Coordinator, f.Parent, new JsonObject { ["join_policy"] = "any" }, ct);
        var tasks = new List<JsonObject>();
        foreach (var worker in f.Workers)
        {
            tasks.Add(await DelegateAsync(f.Coordinator, f.Parent, worker, "Part of the wave.", batchId, stage: null, ct));
        }
        var sealedResult = Body(await SealAsync(f.Coordinator, f.Parent, batchId, ct));
        Assert.Equal("sealed", sealedResult["state"]!.GetValue<string>());
        Assert.False(sealedResult["triggered"]!.GetValue<bool>());

        // A 'continue' reply is still a valid explicit report for 'any'; it settles the batch immediately.
        var first = await ReportAsync(f.Coordinator, f.Workers[1], tasks[1]["thread_id"]!.GetValue<string>(), "Partial result.", "continue", ct);
        Assert.Equal("delivered", first["delivery"]!.GetValue<string>());
        var prompt = Assert.Single(f.ParentBridge.DeliveredPrompts);
        Assert.Contains("Partial result.", prompt, StringComparison.Ordinal);

        await ReportAsync(f.Coordinator, f.Workers[0], tasks[0]["thread_id"]!.GetValue<string>(), "Later one.", "agreed", ct);
        await ReportAsync(f.Coordinator, f.Workers[2], tasks[2]["thread_id"]!.GetValue<string>(), "Later two.", "agreed", ct);
        Assert.Single(f.ParentBridge.DeliveredPrompts);
    }

    [AvaloniaFact, FreshApp]
    public async Task Any_report_before_seal_settles_at_seal_and_preserves_the_progress_text_on_disk()
    {
        var ct = TestContext.Current.CancellationToken;
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-threshold-progress-store-").FullName);
        var store = new CollabStateStore(paths);
        var f = await CreateAsync(1, store);
        using var _ = f.Coordinator;
        var batchId = await OpenAsync(f.Coordinator, f.Parent, new JsonObject { ["join_policy"] = "any" }, ct);
        var task = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Report progress first.", batchId, stage: null, ct);

        var progress = await ReportAsync(f.Coordinator, f.Workers[0], task["thread_id"]!.GetValue<string>(), "Best progress so far.", "continue", ct, key: "progress-1");
        Assert.Equal("batched_pending_seal", progress["delivery"]!.GetValue<string>());
        Assert.Empty(f.ParentBridge.DeliveredPrompts);

        var sealedResult = Body(await SealAsync(f.Coordinator, f.Parent, batchId, ct));
        Assert.True(sealedResult["triggered"]!.GetValue<bool>());
        var prompt = Assert.Single(f.ParentBridge.DeliveredPrompts);
        Assert.Contains("Best progress so far.", prompt, StringComparison.Ordinal);

        var raw = JsonNode.Parse(File.ReadAllText(store.FilePath))!.AsObject();
        var batch = Assert.Single(raw["batches"]!.AsArray(), b => b!["batch_id"]!.GetValue<string>() == batchId);
        var member = Assert.Single(batch!["members"]!.AsArray());
        Assert.Equal("Best progress so far.", member!["report_text"]!.GetValue<string>());
    }

    [AvaloniaFact, FreshApp]
    public async Task Milestone_count_settles_at_the_named_number_of_members()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(4);
        using var _ = f.Coordinator;
        var batchId = await OpenAsync(f.Coordinator, f.Parent, new JsonObject { ["milestone_count"] = 2 }, ct);
        var tasks = new List<JsonObject>();
        foreach (var worker in f.Workers)
        {
            tasks.Add(await DelegateAsync(f.Coordinator, f.Parent, worker, "One of four.", batchId, stage: null, ct));
        }
        await SealAsync(f.Coordinator, f.Parent, batchId, ct);

        await ReportAsync(f.Coordinator, f.Workers[0], tasks[0]["thread_id"]!.GetValue<string>(), "First.", "agreed", ct);
        Assert.Empty(f.ParentBridge.DeliveredPrompts);
        await ReportAsync(f.Coordinator, f.Workers[2], tasks[2]["thread_id"]!.GetValue<string>(), "Second.", "agreed", ct);
        Assert.Single(f.ParentBridge.DeliveredPrompts);

        await ReportAsync(f.Coordinator, f.Workers[1], tasks[1]["thread_id"]!.GetValue<string>(), "Third.", "agreed", ct);
        await ReportAsync(f.Coordinator, f.Workers[3], tasks[3]["thread_id"]!.GetValue<string>(), "Fourth.", "agreed", ct);
        Assert.Single(f.ParentBridge.DeliveredPrompts);
    }

    [AvaloniaFact, FreshApp]
    public async Task Milestone_ratio_rounds_up_to_whole_members()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(3);
        using var _ = f.Coordinator;
        var batchId = await OpenAsync(f.Coordinator, f.Parent, new JsonObject { ["milestone_ratio"] = 0.5 }, ct);
        var tasks = new List<JsonObject>();
        foreach (var worker in f.Workers)
        {
            tasks.Add(await DelegateAsync(f.Coordinator, f.Parent, worker, "One of three.", batchId, stage: null, ct));
        }
        await SealAsync(f.Coordinator, f.Parent, batchId, ct);
        await ReportAsync(f.Coordinator, f.Workers[0], tasks[0]["thread_id"]!.GetValue<string>(), "First.", "agreed", ct);
        Assert.Empty(f.ParentBridge.DeliveredPrompts);
        await ReportAsync(f.Coordinator, f.Workers[1], tasks[1]["thread_id"]!.GetValue<string>(), "Second.", "agreed", ct);
        Assert.Single(f.ParentBridge.DeliveredPrompts);
    }

    [AvaloniaFact, FreshApp]
    public async Task Milestone_named_session_settles_when_that_member_reports()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(2);
        using var _ = f.Coordinator;
        var batchId = await OpenAsync(
            f.Coordinator,
            f.Parent,
            new JsonObject { ["milestone_tasks"] = new JsonArray(f.Workers[1].Id) },
            ct);
        var first = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Not the named one.", batchId, stage: null, ct);
        var named = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[1], "The named one.", batchId, stage: null, ct);
        await SealAsync(f.Coordinator, f.Parent, batchId, ct);

        await ReportAsync(f.Coordinator, f.Workers[0], first["thread_id"]!.GetValue<string>(), "Wrong member.", "agreed", ct);
        Assert.Empty(f.ParentBridge.DeliveredPrompts);
        await ReportAsync(f.Coordinator, f.Workers[1], named["thread_id"]!.GetValue<string>(), "Named member.", "agreed", ct);
        var prompt = Assert.Single(f.ParentBridge.DeliveredPrompts);
        Assert.Contains("Named member.", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void Milestone_named_task_counts_a_reported_member_even_when_its_session_is_not_named()
    {
        using var ledger = new CollabLedger(store: null);
        var batch = new CollabBatchRecord
        {
            BatchId = "batch-named-task",
            CallerItemId = "owner",
            Title = "Named task",
            JoinPolicy = CollabBatchJoinPolicy.Milestone,
            MilestoneTasks = ["task-named"],
        };
        var member = new CollabBatchMember
        {
            TaskId = "task-named",
            SessionId = "session-not-named",
            ThreadId = "thread-named",
            Reported = true,
            ReportStatus = "continue",
        };
        lock (ledger.Gate)
        {
            ledger.Add(new CollabTaskRecord
            {
                TaskId = member.TaskId,
                CallerItemId = batch.CallerItemId,
                TargetItemId = member.SessionId,
                TargetAgentId = "codex",
                Title = "Named",
                Goal = "Named",
                Isolation = CollabIsolationMode.Shared,
                ThreadId = member.ThreadId,
                Status = CollabTaskStatus.Running,
            });
            ledger.AddBatch(batch);
            Assert.True(ledger.AddBatchMember(batch, member));
            ledger.SealBatch(batch, 1);
            var evaluation = ledger.EvaluateBatch(batch);
            Assert.True(evaluation.ShouldTrigger);
            Assert.Equal("milestone_task", evaluation.Reason);
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Milestone_stage_settles_when_a_member_in_that_stage_reports()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(2);
        using var _ = f.Coordinator;
        var batchId = await OpenAsync(f.Coordinator, f.Parent, new JsonObject { ["milestone_stage"] = "review" }, ct);
        var dev = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Build it.", batchId, stage: "build", ct);
        var review = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[1], "Review it.", batchId, stage: "review", ct);
        await SealAsync(f.Coordinator, f.Parent, batchId, ct);

        await ReportAsync(f.Coordinator, f.Workers[0], dev["thread_id"]!.GetValue<string>(), "Built.", "agreed", ct);
        Assert.Empty(f.ParentBridge.DeliveredPrompts);
        await ReportAsync(f.Coordinator, f.Workers[1], review["thread_id"]!.GetValue<string>(), "Reviewed.", "agreed", ct);
        Assert.Single(f.ParentBridge.DeliveredPrompts);
    }

    [AvaloniaFact, FreshApp]
    public async Task Criterionless_misplaced_and_out_of_range_milestones_are_rejected_before_anything_is_recorded()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(1);
        using var _ = f.Coordinator;
        var invalid = await f.Coordinator.CallToolAsync(
            f.Parent.Id,
            "batch_open",
            new JsonObject { ["join_policy"] = "milestone" },
            ct);
        Assert.True(invalid["isError"]!.GetValue<bool>());
        Assert.Contains("at least one", Message(invalid), StringComparison.OrdinalIgnoreCase);

        var misplaced = await f.Coordinator.CallToolAsync(
            f.Parent.Id,
            "batch_open",
            new JsonObject { ["join_policy"] = "all", ["milestone_count"] = 2 },
            ct);
        Assert.True(misplaced["isError"]!.GetValue<bool>());
        Assert.Contains("require join_policy", Message(misplaced), StringComparison.OrdinalIgnoreCase);

        foreach (var args in new[]
        {
            new JsonObject { ["join_policy"] = "milestone", ["milestone_count"] = 0 },
            new JsonObject { ["join_policy"] = "milestone", ["milestone_ratio"] = 0 },
            new JsonObject { ["join_policy"] = "milestone", ["milestone_ratio"] = 1.01 },
        })
        {
            var result = await f.Coordinator.CallToolAsync(f.Parent.Id, "batch_open", args, ct);
            Assert.True(result["isError"]!.GetValue<bool>());
        }

        var all = Body(await f.Coordinator.CallToolAsync(
            f.Parent.Id, "batch_open", new JsonObject { ["join_policy"] = "all" }, ct));
        Assert.False(string.IsNullOrWhiteSpace(all["batch_id"]?.GetValue<string>()));
    }

    [AvaloniaFact, FreshApp]
    public async Task Impossible_milestone_criteria_are_rejected_at_seal_only_when_no_or_criterion_is_reachable()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(2);
        using var _ = f.Coordinator;
        var impossibleCount = await OpenAsync(f.Coordinator, f.Parent, new JsonObject { ["milestone_count"] = 3 }, ct);
        await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Only member.", impossibleCount, stage: null, ct);
        await DelegateAsync(f.Coordinator, f.Parent, f.Workers[1], "Second member.", impossibleCount, stage: null, ct);
        var countSeal = await SealAsync(f.Coordinator, f.Parent, impossibleCount, ct);
        Assert.True(countSeal["isError"]!.GetValue<bool>());
        Assert.Contains("milestone_count", Message(countSeal), StringComparison.Ordinal);

        var impossibleNamed = await OpenAsync(
            f.Coordinator,
            f.Parent,
            new JsonObject { ["milestone_tasks"] = new JsonArray("session-not-in-batch") },
            ct);
        await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Different member.", impossibleNamed, stage: null, ct);
        var namedSeal = await SealAsync(f.Coordinator, f.Parent, impossibleNamed, ct);
        Assert.True(namedSeal["isError"]!.GetValue<bool>());
        Assert.Contains("No milestone criterion", Message(namedSeal), StringComparison.Ordinal);
        Assert.Empty(f.ParentBridge.DeliveredPrompts);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_reachable_or_criterion_keeps_an_out_of_reach_count_valid()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(1);
        using var _ = f.Coordinator;
        var batchId = await OpenAsync(
            f.Coordinator,
            f.Parent,
            new JsonObject { ["milestone_count"] = 3, ["milestone_stage"] = "review" },
            ct);
        var job = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Review this.", batchId, stage: "review", ct);
        var seal = Body(await SealAsync(f.Coordinator, f.Parent, batchId, ct));
        Assert.Equal("sealed", seal["state"]!.GetValue<string>());
        Assert.Empty(f.ParentBridge.DeliveredPrompts);

        await ReportAsync(f.Coordinator, f.Workers[0], job["thread_id"]!.GetValue<string>(), "Reviewed.", "agreed", ct);
        var prompt = Assert.Single(f.ParentBridge.DeliveredPrompts);
        Assert.Contains("Reviewed.", prompt, StringComparison.Ordinal);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_failed_member_does_not_count_toward_a_milestone_and_its_abort_does_not_wake()
    {
        var ct = TestContext.Current.CancellationToken;
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-threshold-abort-store-").FullName);
        var store = new CollabStateStore(paths);
        var f = await CreateAsync(2, store);
        using var _ = f.Coordinator;
        var batchId = await OpenAsync(f.Coordinator, f.Parent, new JsonObject { ["milestone_count"] = 1 }, ct);
        var failing = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Will fail.", batchId, stage: null, ct);
        var good = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[1], "Will report.", batchId, stage: null, ct);
        await SealAsync(f.Coordinator, f.Parent, batchId, ct);

        f.Coordinator.NotifyTurnAborted(f.Workers[0].Id, "Process exited unexpectedly.", failed: true);
        await WaitUntilAsync(() => f.Coordinator.GetTasksForItem(f.Parent.Id)
            .Any(t => t.TaskId == failing["task_id"]!.GetValue<string>() && t.Status == CollabTaskStatus.Failed), ct);
        Assert.Empty(f.ParentBridge.DeliveredPrompts);
        Assert.False(ReadBatch(store, batchId)!.Triggered);

        await ReportAsync(f.Coordinator, f.Workers[1], good["thread_id"]!.GetValue<string>(), "Good result.", "agreed", ct);
        var prompt = Assert.Single(f.ParentBridge.DeliveredPrompts);
        Assert.Contains("Good result.", prompt, StringComparison.Ordinal);
    }

    [AvaloniaFact, FreshApp]
    public async Task An_implicit_turn_end_is_tentative_and_does_not_settle_any()
    {
        var ct = TestContext.Current.CancellationToken;
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-threshold-implicit-store-").FullName);
        var store = new CollabStateStore(paths);
        var f = await CreateAsync(1, store);
        using var _ = f.Coordinator;
        var batchId = await OpenAsync(f.Coordinator, f.Parent, new JsonObject { ["join_policy"] = "any" }, ct);
        var task = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Work explicitly.", batchId, stage: null, ct);
        var threadId = task["thread_id"]!.GetValue<string>();
        await SealAsync(f.Coordinator, f.Parent, batchId, ct);

        f.Coordinator.NotifyTurnCompleted(f.Workers[0].Id, "I think this is done.");
        await WaitUntilAsync(() => f.Coordinator.FindThread(threadId)!.Messages.Count == 2, ct);
        await WaitUntilAsync(() => ReadBatch(store, batchId)?.Members.SingleOrDefault()?.TentativeReported == true, ct);
        Assert.False(ReadBatch(store, batchId)!.Triggered);
        Assert.Empty(f.ParentBridge.DeliveredPrompts);

        await ReportAsync(f.Coordinator, f.Workers[0], threadId, "Explicit progress.", "continue", ct, key: "explicit-progress");
        var prompt = Assert.Single(f.ParentBridge.DeliveredPrompts);
        Assert.Contains("Explicit progress.", prompt, StringComparison.Ordinal);
    }

    [AvaloniaFact, FreshApp]
    public async Task Keyed_any_report_attributes_the_owner_deduplicates_replay_and_preserves_the_owner_cursor_across_restart()
    {
        var ct = TestContext.Current.CancellationToken;
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-threshold-keyed-store-").FullName);
        var store = new CollabStateStore(paths);
        var f = await CreateAsync(1, store);
        var batchId = await OpenAsync(f.Coordinator, f.Parent, new JsonObject { ["join_policy"] = "any" }, ct);
        var task = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Keyed batch work.", batchId, stage: null, ct);
        var threadId = task["thread_id"]!.GetValue<string>();
        var taskDeliveryId = task["delivery_id"]!.GetValue<string>();

        // A third participant is the latest writer to the worker. Owner attribution must still come from the task's caller.
        var peer = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Peer", Surface = AgentSurface.Gui };
        AppHost.Get<IProjectService>().AddItem(f.Project, peer, activate: false);
        var peerBridge = new RecordingBridge(peer.Id, "claude", peer.Title, f.Project.Path);
        f.Coordinator.RegisterGuiSession(peerBridge);
        var peerPromptsBefore = peerBridge.DeliveredPrompts.Count;
        var peerFollowUp = await f.Coordinator.CallToolAsync(
            peer.Id,
            "send_message",
            new JsonObject
            {
                ["target_session_id"] = f.Workers[0].Id,
                ["thread_id"] = threadId,
                ["message"] = "Independent peer follow-up.",
            },
            ct);
        Assert.False(peerFollowUp["isError"]?.GetValue<bool>() == true, Message(peerFollowUp));

        var sealedResult = Body(await SealAsync(f.Coordinator, f.Parent, batchId, ct, key: "seal-any-keyed"));
        Assert.Equal("sealed", sealedResult["state"]!.GetValue<string>());
        var reported = await ReportAsync(
            f.Coordinator,
            f.Workers[0],
            threadId,
            "Keyed partial result.",
            "continue",
            ct,
            key: "any-report-key",
            deliveryId: taskDeliveryId);
        Assert.Equal("delivered", reported["delivery"]!.GetValue<string>());
        Assert.Equal(f.Parent.Id, reported["recipient_session_id"]!.GetValue<string>());
        var eventId = reported["event_id"]!.GetValue<string>();
        var seq = reported["seq"]!.GetValue<long>();
        var wakeId = ReadBatch(store, batchId)!.WakeDeliveryId;
        Assert.NotNull(wakeId);
        Assert.Single(f.ParentBridge.DeliveredPrompts);
        Assert.Equal(peerPromptsBefore, peerBridge.DeliveredPrompts.Count);

        using (var check = new CollabLedger(store))
        {
            check.Restore();
            lock (check.Gate)
            {
                var durable = Assert.Single(check.Inbox, e => e.EventId == eventId);
                Assert.Equal(f.Parent.Id, durable.OwnerItemId);
                Assert.NotEqual(peer.Id, durable.OwnerItemId);
                Assert.Contains(check.ReadEventsAfter(f.Parent.Id, 0, 20), e => e.EventId == eventId);
                Assert.DoesNotContain(check.ReadEventsAfter(peer.Id, 0, 20), e => e.EventId == eventId);
                var afterReportCursor = check.ReadEventsAfter(f.Parent.Id, seq, 20);
                Assert.DoesNotContain(afterReportCursor, e => e.EventId == eventId);
                var interrupted = Assert.Single(afterReportCursor);
                Assert.Equal("task_interrupted", interrupted.Kind);
            }
        }

        var replay = await ReportAsync(f.Coordinator, f.Workers[0], threadId, "Changed retry text.", "agreed", ct, key: "any-report-key");
        Assert.True(replay["deduplicated"]!.GetValue<bool>());
        Assert.Equal(eventId, replay["event_id"]!.GetValue<string>());
        Assert.Single(f.ParentBridge.DeliveredPrompts);
        var sealReplay = Body(await SealAsync(f.Coordinator, f.Parent, batchId, ct, key: "seal-any-keyed"));
        Assert.True(sealReplay["deduplicated"]!.GetValue<bool>());
        Assert.Equal(wakeId, sealReplay["wake_delivery"]!.GetValue<string>());
        Assert.Single(f.ParentBridge.DeliveredPrompts);

        f.Coordinator.Dispose();
        var reopened = NewCoordinator(store);
        reopened.Server.Start();
        using var _ = reopened;
        var freshParent = new RecordingBridge(f.Parent.Id, "claude", f.Parent.Title, f.Project.Path);
        reopened.RegisterGuiSession(freshParent);
        reopened.RegisterGuiSession(new RecordingBridge(f.Workers[0].Id, "codex", f.Workers[0].Title, f.Project.Path));

        var restartedReplay = Body(await reopened.CallToolAsync(
            f.Workers[0].Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "Retry after restart.",
                ["status"] = "agreed",
                ["idempotency_key"] = "any-report-key",
            },
            ct));
        Assert.True(restartedReplay["deduplicated"]!.GetValue<bool>());
        Assert.Equal(eventId, restartedReplay["event_id"]!.GetValue<string>());
        var restartedSeal = Body(await SealAsync(reopened, f.Parent, batchId, ct, key: "seal-any-keyed"));
        Assert.True(restartedSeal["deduplicated"]!.GetValue<bool>());
        Assert.Equal(wakeId, restartedSeal["wake_delivery"]!.GetValue<string>());
        Assert.Empty(freshParent.DeliveredPrompts);

        using (var restored = new CollabLedger(store))
        {
            restored.Restore();
            lock (restored.Gate)
            {
                Assert.Contains(restored.ReadEventsAfter(f.Parent.Id, 0, 20), e => e.EventId == eventId);
                var afterReportCursor = restored.ReadEventsAfter(f.Parent.Id, seq, 20);
                Assert.DoesNotContain(afterReportCursor, e => e.EventId == eventId);
                var interrupted = Assert.Single(afterReportCursor);
                Assert.Equal("task_interrupted", interrupted.Kind);
                Assert.DoesNotContain(restored.ReadEventsAfter(peer.Id, 0, 20), e => e.EventId == eventId);
            }
        }
    }

    private static void AssertTruthfulPostSettlementReceipt(JsonObject receipt, bool? deduplicated)
    {
        Assert.Equal("skipped", receipt["delivery"]!.GetValue<string>());
        if (deduplicated is { } expected)
        {
            Assert.Equal(expected, receipt["deduplicated"]!.GetValue<bool>());
        }
        Assert.False(receipt["wakeup_delivered"]!.GetValue<bool>());
        Assert.Null(receipt["delivered_to"]);
        Assert.False(receipt.ContainsKey("delivery_error"), receipt.ToJsonString());
        var note = receipt["note"]?.GetValue<string>() ?? "";
        Assert.DoesNotContain("batch_settlement_wake_not_delivered", receipt.ToJsonString(), StringComparison.Ordinal);
        Assert.DoesNotContain("in flight", note, StringComparison.Ordinal);
        Assert.DoesNotContain("unconfirmed", note, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("could not be delivered", note, StringComparison.OrdinalIgnoreCase);
    }

    private static (CollabCoordinator Coordinator, RecordingBridge ParentBridge) RestartedCoordinator(Fixture f)
    {
        var reopened = NewCoordinator(f.Store);
        reopened.Server.Start();
        var parentBridge = new RecordingBridge(f.Parent.Id, "claude", f.Parent.Title, f.Project.Path);
        reopened.RegisterGuiSession(parentBridge);
        foreach (var worker in f.Workers)
        {
            reopened.RegisterGuiSession(new RecordingBridge(worker.Id, "codex", worker.Title, f.Project.Path));
        }
        return (reopened, parentBridge);
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("any")]
    [InlineData("milestone")]
    public async Task Late_final_reports_after_early_settlement_are_truthful_and_same_key_replays_survive_restart(string policy)
    {
        var ct = TestContext.Current.CancellationToken;
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-threshold-late-receipt-store-").FullName);
        var store = new CollabStateStore(paths);
        var f = await CreateAsync(3, store);
        var openArgs = new JsonObject { ["join_policy"] = policy };
        if (policy == "milestone") openArgs["milestone_count"] = 1;
        var batchId = await OpenAsync(f.Coordinator, f.Parent, openArgs, ct);
        var tasks = new List<JsonObject>();
        foreach (var worker in f.Workers)
        {
            tasks.Add(await DelegateAsync(f.Coordinator, f.Parent, worker, "Ordinary batch completion.", batchId, stage: null, ct));
        }
        await SealAsync(f.Coordinator, f.Parent, batchId, ct);

        var triggering = await ReportAsync(
            f.Coordinator,
            f.Workers[0],
            tasks[0]["thread_id"]!.GetValue<string>(),
            "The triggering final result.",
            "agreed",
            ct,
            key: policy + "-triggering-report",
            deliveryId: tasks[0]["delivery_id"]!.GetValue<string>());
        Assert.Equal("delivered", triggering["delivery"]!.GetValue<string>());
        var prompt = Assert.Single(f.ParentBridge.DeliveredPrompts);
        Assert.Contains("The triggering final result.", prompt, StringComparison.Ordinal);

        var ordinaryLate = await ReportAsync(
            f.Coordinator,
            f.Workers[1],
            tasks[1]["thread_id"]!.GetValue<string>(),
            "An ordinary late final result.",
            "agreed",
            ct,
            deliveryId: tasks[1]["delivery_id"]!.GetValue<string>());
        AssertTruthfulPostSettlementReceipt(ordinaryLate, deduplicated: null);
        Assert.Contains("already been triggered", ordinaryLate["note"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("did not dispatch", ordinaryLate["note"]!.GetValue<string>(), StringComparison.Ordinal);

        var keyedLateKey = policy + "-late-keyed-report";
        var keyedLate = await ReportAsync(
            f.Coordinator,
            f.Workers[2],
            tasks[2]["thread_id"]!.GetValue<string>(),
            "A keyed late final result.",
            "agreed",
            ct,
            key: keyedLateKey,
            deliveryId: tasks[2]["delivery_id"]!.GetValue<string>());
        AssertTruthfulPostSettlementReceipt(keyedLate, deduplicated: false);
        Assert.Contains("already been triggered", keyedLate["note"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("did not dispatch", keyedLate["note"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Single(f.ParentBridge.DeliveredPrompts);
        var lateEventId = keyedLate["event_id"]!.GetValue<string>();

        using (var check = new CollabLedger(store))
        {
            check.Restore();
            lock (check.Gate)
            {
                var durable = Assert.Single(check.Inbox, e => e.EventId == lateEventId);
                Assert.Equal("skipped", durable.State);
                var payload = JsonNode.Parse(durable.Payload!)!.AsObject();
                Assert.Equal("skipped", payload["delivery"]!.GetValue<string>());
            }
        }

        var liveReplay = await ReportAsync(
            f.Coordinator,
            f.Workers[2],
            tasks[2]["thread_id"]!.GetValue<string>(),
            "Changed retry text must not replace the durable report.",
            "agreed",
            ct,
            key: keyedLateKey,
            deliveryId: tasks[2]["delivery_id"]!.GetValue<string>());
        AssertTruthfulPostSettlementReceipt(liveReplay, deduplicated: true);
        Assert.Equal(lateEventId, liveReplay["event_id"]!.GetValue<string>());
        Assert.Single(f.ParentBridge.DeliveredPrompts);

        f.Coordinator.Dispose();
        var restarted = RestartedCoordinator(f);
        using var restartedCoordinator = restarted.Coordinator;
        var restartReplay = await ReportAsync(
            restarted.Coordinator,
            f.Workers[2],
            tasks[2]["thread_id"]!.GetValue<string>(),
            "Post-restart retry text must remain deduplicated.",
            "agreed",
            ct,
            key: keyedLateKey,
            deliveryId: tasks[2]["delivery_id"]!.GetValue<string>());
        AssertTruthfulPostSettlementReceipt(restartReplay, deduplicated: true);
        Assert.Equal(lateEventId, restartReplay["event_id"]!.GetValue<string>());
        Assert.Single(f.ParentBridge.DeliveredPrompts);
        Assert.Empty(restarted.ParentBridge.DeliveredPrompts);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_non_finite_milestone_ratio_is_rejected_before_anything_is_recorded()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(1);
        using var _ = f.Coordinator;
        var result = await f.Coordinator.CallToolAsync(
            f.Parent.Id,
            "batch_open",
            new JsonObject { ["join_policy"] = "milestone", ["milestone_ratio"] = double.NaN },
            ct);
        Assert.True(result["isError"]!.GetValue<bool>());
    }

    [AvaloniaTheory, FreshApp]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_any_batch_whose_members_are_all_terminal_without_a_report_fails_seal(bool failed)
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(1);
        using var _ = f.Coordinator;
        var batchId = await OpenAsync(f.Coordinator, f.Parent, new JsonObject { ["join_policy"] = "any" }, ct);
        await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Stop before seal.", batchId, stage: null, ct);

        f.Coordinator.NotifyTurnAborted(f.Workers[0].Id, failed ? "The worker errored." : "The worker was cancelled.", failed);

        var seal = await SealAsync(f.Coordinator, f.Parent, batchId, ct);
        Assert.True(seal["isError"]?.GetValue<bool>() == true, seal.ToJsonString());
        Assert.Contains("can still report", Message(seal), StringComparison.Ordinal);
    }

    [AvaloniaTheory, FreshApp]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_terminal_member_without_an_explicit_report_makes_an_unreachable_count_fail_seal(bool failed)
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(2);
        using var _ = f.Coordinator;
        var batchId = await OpenAsync(f.Coordinator, f.Parent, new JsonObject { ["milestone_count"] = 2 }, ct);
        var terminal = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Stop before seal.", batchId, stage: null, ct);
        await DelegateAsync(f.Coordinator, f.Parent, f.Workers[1], "Keep running.", batchId, stage: null, ct);

        f.Coordinator.NotifyTurnAborted(f.Workers[0].Id, failed ? "The worker errored." : "The worker was cancelled.", failed);
        Assert.Equal(
            failed ? CollabTaskStatus.Failed : CollabTaskStatus.Cancelled,
            f.Coordinator.GetTasksForItem(f.Parent.Id).Single(t => t.TaskId == terminal["task_id"]!.GetValue<string>()).Status);

        var seal = await SealAsync(f.Coordinator, f.Parent, batchId, ct);
        Assert.True(seal["isError"]?.GetValue<bool>() == true, seal.ToJsonString());
        Assert.Contains("No milestone criterion", Message(seal), StringComparison.Ordinal);
    }

    [AvaloniaFact, FreshApp]
    public async Task Implicit_tentative_turn_end_text_is_not_countable_evidence_for_seal_reachability()
    {
        var ct = TestContext.Current.CancellationToken;
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-threshold-tentative-reachability-store-").FullName);
        var store = new CollabStateStore(paths);
        var f = await CreateAsync(2, store);
        using var _ = f.Coordinator;
        var batchId = await OpenAsync(f.Coordinator, f.Parent, new JsonObject { ["milestone_count"] = 2 }, ct);
        var tentative = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "End implicitly before seal.", batchId, stage: null, ct);
        await DelegateAsync(f.Coordinator, f.Parent, f.Workers[1], "Keep running.", batchId, stage: null, ct);
        var tentativeTaskId = tentative["task_id"]!.GetValue<string>();

        f.Coordinator.NotifyTurnCompleted(f.Workers[0].Id, "This looks finished, but it was not an explicit report.");
        await WaitUntilAsync(
            () => ReadBatch(store, batchId)?.Members.SingleOrDefault(m => m.TaskId == tentativeTaskId)?.TentativeReported == true,
            ct);
        f.Coordinator.NotifySessionAborted(f.Workers[0].Id, "The implicit turn then failed before seal.", failed: true);
        Assert.Equal(
            CollabTaskStatus.Failed,
            f.Coordinator.GetTasksForItem(f.Parent.Id).Single(t => t.TaskId == tentativeTaskId).Status);

        var seal = await SealAsync(f.Coordinator, f.Parent, batchId, ct);
        Assert.True(seal["isError"]?.GetValue<bool>() == true, seal.ToJsonString());
        Assert.Contains("No milestone criterion", Message(seal), StringComparison.Ordinal);
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("session")]
    [InlineData("stage")]
    public async Task A_terminal_unreported_matching_member_makes_a_named_or_stage_criterion_unreachable(string criterion)
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(2);
        using var _ = f.Coordinator;
        var openArgs = new JsonObject();
        if (criterion == "session")
        {
            openArgs["milestone_tasks"] = new JsonArray(f.Workers[0].Id);
        }
        else
        {
            openArgs["milestone_stage"] = "review";
        }
        var batchId = await OpenAsync(f.Coordinator, f.Parent, openArgs, ct);
        var matchingStage = criterion == "stage" ? "review" : null;
        var matching = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "The only matching member.", batchId, matchingStage, ct);
        await DelegateAsync(
            f.Coordinator,
            f.Parent,
            f.Workers[1],
            "A non-matching member.",
            batchId,
            criterion == "stage" ? "build" : null,
            ct);

        f.Coordinator.NotifyTurnAborted(f.Workers[0].Id, "The matching worker errored before seal.", failed: true);
        Assert.Equal(
            CollabTaskStatus.Failed,
            f.Coordinator.GetTasksForItem(f.Parent.Id).Single(t => t.TaskId == matching["task_id"]!.GetValue<string>()).Status);

        var seal = await SealAsync(f.Coordinator, f.Parent, batchId, ct);
        Assert.True(seal["isError"]?.GetValue<bool>() == true, seal.ToJsonString());
        Assert.Contains("No milestone criterion", Message(seal), StringComparison.Ordinal);
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("continue")]
    [InlineData("blocked")]
    public async Task Explicit_continue_and_blocked_reports_remain_counted_evidence_when_the_member_is_terminal_at_seal(string status)
    {
        var ct = TestContext.Current.CancellationToken;
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-threshold-explicit-evidence-store-").FullName);
        var store = new CollabStateStore(paths);
        var f = await CreateAsync(2, store);
        using var _ = f.Coordinator;
        var batchId = await OpenAsync(f.Coordinator, f.Parent, new JsonObject { ["milestone_count"] = 2 }, ct);
        var explicitTask = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Report before stopping.", batchId, stage: null, ct);
        var running = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[1], "Finish after seal.", batchId, stage: null, ct);
        var explicitTaskId = explicitTask["task_id"]!.GetValue<string>();

        var report = await ReportAsync(
            f.Coordinator,
            f.Workers[0],
            explicitTask["thread_id"]!.GetValue<string>(),
            "Explicit evidence before the terminal state.",
            status,
            ct,
            deliveryId: explicitTask["delivery_id"]!.GetValue<string>());
        Assert.Equal("batched_pending_seal", report["delivery"]!.GetValue<string>());
        if (status == "continue")
        {
            f.Coordinator.NotifySessionAborted(f.Workers[0].Id, "The worker failed after explicitly reporting.", failed: true);
        }
        Assert.Equal(
            CollabTaskStatus.Failed,
            f.Coordinator.GetTasksForItem(f.Parent.Id).Single(t => t.TaskId == explicitTaskId).Status);
        Assert.True(ReadBatch(store, batchId)!.Members.Single(m => m.TaskId == explicitTaskId).Reported);

        var seal = Body(await SealAsync(f.Coordinator, f.Parent, batchId, ct));
        Assert.Equal("sealed", seal["state"]!.GetValue<string>());
        Assert.Empty(f.ParentBridge.DeliveredPrompts);

        var final = await ReportAsync(
            f.Coordinator,
            f.Workers[1],
            running["thread_id"]!.GetValue<string>(),
            "The second counted report.",
            "agreed",
            ct,
            deliveryId: running["delivery_id"]!.GetValue<string>());
        Assert.Equal("delivered", final["delivery"]!.GetValue<string>());
        var prompt = Assert.Single(f.ParentBridge.DeliveredPrompts);
        Assert.Contains("The second counted report.", prompt, StringComparison.Ordinal);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_reachable_stage_alternative_still_allows_seal_when_terminal_members_make_the_count_impossible()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(2);
        using var _ = f.Coordinator;
        var batchId = await OpenAsync(
            f.Coordinator,
            f.Parent,
            new JsonObject { ["milestone_count"] = 2, ["milestone_stage"] = "review" },
            ct);
        await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Fail in the build stage.", batchId, stage: "build", ct);
        var review = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[1], "Review after seal.", batchId, stage: "review", ct);
        f.Coordinator.NotifyTurnAborted(f.Workers[0].Id, "The build worker failed before seal.", failed: true);

        var seal = Body(await SealAsync(f.Coordinator, f.Parent, batchId, ct));
        Assert.Equal("sealed", seal["state"]!.GetValue<string>());
        Assert.Empty(f.ParentBridge.DeliveredPrompts);

        await ReportAsync(
            f.Coordinator,
            f.Workers[1],
            review["thread_id"]!.GetValue<string>(),
            "Review evidence reaches the stage alternative.",
            "agreed",
            ct,
            deliveryId: review["delivery_id"]!.GetValue<string>());
        var prompt = Assert.Single(f.ParentBridge.DeliveredPrompts);
        Assert.Contains("Review evidence reaches the stage alternative.", prompt, StringComparison.Ordinal);
    }

    [AvaloniaFact, FreshApp]
    public async Task Milestone_ratio_exact_decimal_boundary_uses_the_exact_ceiling_for_seal_and_settlement()
    {
        var ct = TestContext.Current.CancellationToken;
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-threshold-ratio-boundary-store-").FullName);
        var store = new CollabStateStore(paths);
        var f = await CreateAsync(25, store);
        using var _ = f.Coordinator;
        var batchId = await OpenAsync(f.Coordinator, f.Parent, new JsonObject { ["milestone_ratio"] = 0.28 }, ct);
        var tasks = new List<JsonObject>();
        foreach (var worker in f.Workers)
        {
            tasks.Add(await DelegateAsync(f.Coordinator, f.Parent, worker, "Ratio boundary member.", batchId, stage: null, ct));
        }
        for (var i = 0; i < 18; i++)
        {
            f.Coordinator.NotifyTurnAborted(f.Workers[i].Id, "This ratio member failed before seal.", failed: true);
        }
        Assert.Equal(
            18,
            f.Coordinator.GetTasksForItem(f.Parent.Id).Count(t => t.Status == CollabTaskStatus.Failed));

        var seal = Body(await SealAsync(f.Coordinator, f.Parent, batchId, ct));
        Assert.Equal("sealed", seal["state"]!.GetValue<string>());

        for (var i = 18; i < 24; i++)
        {
            await ReportAsync(
                f.Coordinator,
                f.Workers[i],
                tasks[i]["thread_id"]!.GetValue<string>(),
                $"Reached member {i - 17}.",
                "agreed",
                ct,
                deliveryId: tasks[i]["delivery_id"]!.GetValue<string>());
        }
        Assert.False(ReadBatch(store, batchId)!.Triggered);
        Assert.Empty(f.ParentBridge.DeliveredPrompts);

        await ReportAsync(
            f.Coordinator,
            f.Workers[24],
            tasks[24]["thread_id"]!.GetValue<string>(),
            "The exact seventh of twenty-five.",
            "agreed",
            ct,
            deliveryId: tasks[24]["delivery_id"]!.GetValue<string>());
        var batch = ReadBatch(store, batchId)!;
        Assert.True(batch.Triggered, "0.28 of 25 is exactly 7, so the seventh reached member must settle the batch.");
        Assert.Equal("milestone_ratio", batch.TriggeredReason);
        var prompt = Assert.Single(f.ParentBridge.DeliveredPrompts);
        Assert.Contains("The exact seventh of twenty-five.", prompt, StringComparison.Ordinal);
    }

}
