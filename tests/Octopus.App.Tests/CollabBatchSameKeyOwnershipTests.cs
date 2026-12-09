using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Octopus.Agents;
using Octopus.App.Activity;
using Octopus.App.Collab;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Remote.Protocol;
using Octopus.Storage;
using Octopus.Terminal.Avalonia;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// Targeted regressions for live same-key ownership during keyed reply projection/wake dispatch,
/// crash-window projection recovery without a live owner, local-versus-durable outcome-flush
/// consistency, and independent local-batch + cross-host mirror cursor composition.
/// </summary>
public sealed class CollabBatchSameKeyOwnershipTests
{
    private sealed class FakeBridge(string itemId, string agentId, string title, string cwd) : ICollabSessionBridge
    {
        public string ItemId => itemId;
        public string AgentId => agentId;
        public string DisplayTitle => title;
        public string WorkingDirectory => cwd;
        public bool IsBusy { get; set; }
        public bool IsConnected { get; set; } = true;
        public string? CurrentStatusDetail { get; set; }
        public bool TracksActiveDelivery { get; set; }
        public string? ActiveTurnDeliveryId { get; set; }
        public CollabTurnRef? ActiveCollabTurn { get; set; }
        public Action? BeforeProjection { get; set; }
        public Action? BeforeWake { get; set; }
        public bool BlockReportPublication { get; set; }
        public ManualResetEventSlim ReportPublicationEntered { get; } = new(false);
        public ManualResetEventSlim ReportPublicationRelease { get; } = new(false);
        public List<(CollabTurnRef Turn, AcpStructuredResultMessage Result)> PublishedResults { get; } = [];
        public List<string> DeliveredPrompts { get; } = [];

        public bool CanReportStructuredResult
        {
            get
            {
                BeforeProjection?.Invoke();
                return false;
            }
        }

        public CollabReportPublication ReportStructuredResult(CollabTurnRef turn, AcpStructuredResultMessage result)
        {
            if (BlockReportPublication)
            {
                ReportPublicationEntered.Set();
                ReportPublicationRelease.Wait(TimeSpan.FromSeconds(15));
            }
            lock (PublishedResults) PublishedResults.Add((turn, result));
            return CollabReportPublication.Published;
        }

        public Task<bool> DeliverCollabPromptAsync(
            string promptText,
            string? threadId = null,
            string? taskId = null,
            CancellationToken cancellationToken = default)
        {
            BeforeWake?.Invoke();
            lock (DeliveredPrompts) DeliveredPrompts.Add(promptText);
            return Task.FromResult(true);
        }

        public int CancelQueuedCollabPrompts(string? threadId = null, string? taskId = null) => 0;
        public string ReadRecentSummary(int maxTurns = 5) => "summary";

        public List<string> Prompts()
        {
            lock (DeliveredPrompts) return [.. DeliveredPrompts];
        }
    }

    private sealed class TempPaths(string root) : IAppPaths, IDisposable
    {
        private string _dataDirectory = Path.Combine(root, "data");
        private int _blockNext;
        private int _failFromRead;
        private int _reads;

        public ManualResetEventSlim BlockEntered { get; } = new(false);
        public ManualResetEventSlim BlockRelease { get; } = new(false);

        public string DataDirectory
        {
            get
            {
                var read = Interlocked.Increment(ref _reads);
                var failFrom = Volatile.Read(ref _failFromRead);
                if (failFrom != 0 && read >= failFrom)
                {
                    throw new IOException("injected store failure");
                }
                if (Interlocked.CompareExchange(ref _blockNext, 0, read) == read)
                {
                    BlockEntered.Set();
                    BlockRelease.Wait(TimeSpan.FromSeconds(15));
                }
                return _dataDirectory;
            }
            set => _dataDirectory = value;
        }

        public string CacheDirectory => Path.Combine(root, "cache");
        public void Arm() => Interlocked.Exchange(ref _reads, 0);
        public void FailFromSave(int number) => Interlocked.Exchange(ref _failFromRead, number);
        public void ClearInjectedFailures() => Interlocked.Exchange(ref _failFromRead, 0);

        public void BlockNextSave(int number = 1)
        {
            BlockEntered.Reset();
            BlockRelease.Reset();
            Arm();
            Interlocked.Exchange(ref _blockNext, number);
        }

        public void Dispose()
        {
            BlockRelease.Set();
            BlockEntered.Dispose();
            BlockRelease.Dispose();
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    private static JsonObject Body(JsonObject toolResult) =>
        JsonNode.Parse(toolResult["content"]![0]!["text"]!.GetValue<string>())!.AsObject();

    private static CollabCoordinator NewCoordinator(CollabStateStore store) => new(
        AppHost.Get<IProjectService>(),
        AppHost.Get<IAgentCatalog>(),
        AppHost.Get<IAgentScanner>(),
        AppHost.Get<ISettingsStore>(),
        new CollabMcpServer(),
        activity: AppHost.Get<IItemActivityService>(),
        terminalSessions: AppHost.Get<TerminalSessionRegistry>(),
        store: store);

    private static (ProjectItem Parent, ProjectItem Worker, FakeBridge ParentBridge, FakeBridge WorkerBridge) CreatePair(string dir)
    {
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir);
        var parent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Lead", Surface = AgentSurface.Gui };
        var worker = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Worker", Surface = AgentSurface.Gui };
        projects.AddItem(project, parent);
        projects.AddItem(project, worker, activate: false);
        return (
            parent,
            worker,
            new FakeBridge(parent.Id, "claude", parent.Title, dir),
            new FakeBridge(worker.Id, "codex", worker.Title, dir));
    }

    private static ProjectItem AddWorker(string dir, string title)
    {
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir, activate: false);
        var worker = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = title, Surface = AgentSurface.Gui };
        projects.AddItem(project, worker, activate: false);
        return worker;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline) throw new TimeoutException("Condition was not met in time.");
            await Task.Delay(20, ct);
        }
    }

    private static async Task<(string BatchId, string TaskId, JsonObject ReportArgs)> PrepareSealedSingleMemberBatchAsync(
        CollabCoordinator coordinator,
        ProjectItem parent,
        ProjectItem worker,
        string key,
        CancellationToken ct)
    {
        var opened = Body(await coordinator.CallToolAsync(parent.Id, "batch_open", new JsonObject
        {
            ["title"] = "Single-member batch",
            ["join_policy"] = "all",
            ["wake_policy"] = "idle_only",
        }, ct));
        var batchId = opened["batch_id"]!.GetValue<string>();
        var delegated = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", new JsonObject
        {
            ["target"] = worker.Id,
            ["goal"] = "Synthetic batch report",
            ["batch_id"] = batchId,
        }, ct));
        var sealedBatch = Body(await coordinator.CallToolAsync(parent.Id, "batch_seal", new JsonObject
        {
            ["batch_id"] = batchId,
            ["expected_count"] = 1,
        }, ct));
        Assert.Equal("sealed", sealedBatch["state"]!.GetValue<string>());
        var args = new JsonObject
        {
            ["thread_id"] = delegated["thread_id"]!.GetValue<string>(),
            ["delivery_id"] = delegated["delivery_id"]!.GetValue<string>(),
            ["message"] = "Final batch report",
            ["outcome"] = "agreed",
            ["idempotency_key"] = key,
        };
        return (batchId, delegated["task_id"]!.GetValue<string>(), args);
    }

    [AvaloniaFact, FreshApp]
    public async Task Same_key_retry_during_preprojection_keeps_live_owner_single_aggregate_and_zero_individual_wakes()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-batch-samekey-").FullName;
        var (parent, worker, parentBridge, workerBridge) = CreatePair(dir);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-batch-samekey-store-").FullName);
        var store = new CollabStateStore(paths);
        using var coordinator = NewCoordinator(store);
        coordinator.RegisterGuiSession(parentBridge);
        coordinator.RegisterGuiSession(workerBridge);
        var (_, _, report) = await PrepareSealedSingleMemberBatchAsync(coordinator, parent, worker, "same-key-live", ct);

        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var calls = 0;
        workerBridge.BeforeProjection = () =>
        {
            if (Interlocked.Increment(ref calls) != 1) return;
            entered.Set();
            Assert.True(release.Wait(TimeSpan.FromSeconds(8)));
        };

        var firstTask = Task.Run(() => coordinator.CallToolAsync(worker.Id, "reply_thread", report.DeepClone().AsObject(), ct));
        JsonObject duplicateResult;
        int promptsBeforeRelease;
        try
        {
            Assert.True(await Task.Run(() => entered.Wait(TimeSpan.FromSeconds(4))));
            duplicateResult = await coordinator.CallToolAsync(worker.Id, "reply_thread", report.DeepClone().AsObject(), ct);
            promptsBeforeRelease = parentBridge.Prompts().Count;
        }
        finally
        {
            release.Set();
        }

        var first = Body(await firstTask);
        var duplicate = Body(duplicateResult);

        Assert.Equal(0, promptsBeforeRelease);
        Assert.True(duplicate["recorded"]!.GetValue<bool>());
        Assert.True(duplicate["deduplicated"]!.GetValue<bool>());
        Assert.Equal(first["event_id"]!.GetValue<string>(), duplicate["event_id"]!.GetValue<string>());
        Assert.Equal("ambiguous", duplicate["delivery"]!.GetValue<string>());
        Assert.False(duplicate["wakeup_delivered"]!.GetValue<bool>());
        Assert.Contains("in flight", duplicate["note"]!.GetValue<string>(), StringComparison.Ordinal);

        Assert.False(first["deduplicated"]!.GetValue<bool>());
        Assert.Equal("delivered", first["delivery"]!.GetValue<string>());
        Assert.True(first["wakeup_delivered"]!.GetValue<bool>());

        var prompts = parentBridge.Prompts();
        var onlyPrompt = Assert.Single(prompts);
        Assert.StartsWith("[Octopus Collab Batch", onlyPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain(prompts, p => p.StartsWith("[Octopus Collab Reply", StringComparison.Ordinal));

        var settledReplay = Body(await coordinator.CallToolAsync(worker.Id, "reply_thread", report.DeepClone().AsObject(), ct));
        Assert.True(settledReplay["deduplicated"]!.GetValue<bool>());
        Assert.Equal(first["event_id"]!.GetValue<string>(), settledReplay["event_id"]!.GetValue<string>());
        Assert.Equal("delivered", settledReplay["delivery"]!.GetValue<string>());
        Assert.Single(parentBridge.Prompts());

        using var restarted = NewCoordinator(store);
        var restartedBridge = new FakeBridge(parent.Id, "claude", parent.Title, dir);
        restarted.RegisterGuiSession(restartedBridge);
        var afterRestart = Body(await restarted.CallToolAsync(worker.Id, "reply_thread", report.DeepClone().AsObject(), ct));
        Assert.True(afterRestart["deduplicated"]!.GetValue<bool>());
        Assert.Equal(first["event_id"]!.GetValue<string>(), afterRestart["event_id"]!.GetValue<string>());
        Assert.Equal("delivered", afterRestart["delivery"]!.GetValue<string>());
        Assert.Empty(restartedBridge.Prompts());
    }

    [AvaloniaFact, FreshApp]
    public async Task Crash_window_without_live_owner_still_recovers_batch_projection_without_waking()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-batch-crash-proj-").FullName;
        var (parent, worker, parentBridge, workerBridge) = CreatePair(dir);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-batch-crash-proj-store-").FullName);
        var store = new CollabStateStore(paths);
        string firstWriteSnapshot;
        string batchId;
        string taskId;
        JsonObject report;
        using (var coordinator = NewCoordinator(store))
        {
            coordinator.RegisterGuiSession(parentBridge);
            coordinator.RegisterGuiSession(workerBridge);
            (batchId, taskId, report) = await PrepareSealedSingleMemberBatchAsync(coordinator, parent, worker, "crash-proj-key", ct);

            // Pause on save #2 (dispatching + batch trigger) so we capture disk right after save #1 (reserving, pre-projection).
            paths.BlockNextSave(2);
            var inFlight = Task.Run(() => coordinator.CallToolAsync(worker.Id, "reply_thread", report.DeepClone().AsObject(), ct));
            Assert.True(await Task.Run(() => paths.BlockEntered.Wait(TimeSpan.FromSeconds(5))));
            firstWriteSnapshot = File.ReadAllText(store.FilePath);
            paths.BlockRelease.Set();
            await inFlight;
        }

        Assert.Equal("reserving", JsonNode.Parse(firstWriteSnapshot)!["inbox"]![0]!["state"]!.GetValue<string>());

        using var crashPaths = new TempPaths(Directory.CreateTempSubdirectory("octopus-batch-crash-proj-restart-").FullName);
        var crashStore = new CollabStateStore(crashPaths);
        Directory.CreateDirectory(Path.GetDirectoryName(crashStore.FilePath)!);
        File.WriteAllText(crashStore.FilePath, firstWriteSnapshot);

        using var restarted = NewCoordinator(crashStore);
        var restartedBridge = new FakeBridge(parent.Id, "claude", parent.Title, dir);
        restarted.RegisterGuiSession(restartedBridge);

        var threadId = report["thread_id"]!.GetValue<string>();
        Assert.DoesNotContain(restarted.FindThread(threadId)!.Messages, m => m.Text.Contains("Final batch report", StringComparison.Ordinal));

        var recovered = Body(await restarted.CallToolAsync(worker.Id, "reply_thread", report.DeepClone().AsObject(), ct));
        Assert.True(recovered["deduplicated"]!.GetValue<bool>());
        Assert.Equal("skipped", recovered["delivery"]!.GetValue<string>());
        Assert.Empty(restartedBridge.Prompts());

        var thread = restarted.FindThread(threadId);
        Assert.NotNull(thread);
        Assert.Contains(thread!.Messages, m => m.Text.Contains("Final batch report", StringComparison.Ordinal));
        var task = restarted.GetTasksForItem(worker.Id).FirstOrDefault(t => string.Equals(t.TaskId, taskId, StringComparison.Ordinal));
        Assert.NotNull(task);
        Assert.True(task!.IsFinished);

        // With the lost projection recovered, retrying batch_seal settles the batch once with one aggregate wake.
        var reseal = Body(await restarted.CallToolAsync(parent.Id, "batch_seal", new JsonObject { ["batch_id"] = batchId }, ct));
        Assert.Equal("settled", reseal["state"]!.GetValue<string>());
        Assert.Equal("delivered", reseal["delivery"]!.GetValue<string>());
        var onlyPrompt = Assert.Single(restartedBridge.Prompts());
        Assert.StartsWith("[Octopus Collab Batch", onlyPrompt, StringComparison.Ordinal);
    }

    [AvaloniaFact, FreshApp]
    public async Task Local_batch_outcome_flush_failure_reflects_saved_dispatch_marker_live_and_after_restart()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-batch-outcome-flush-").FullName;
        var (parent, worker, parentBridge, workerBridge) = CreatePair(dir);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-batch-outcome-flush-store-").FullName);
        var store = new CollabStateStore(paths);
        var originalPath = store.FilePath;
        using var coordinator = NewCoordinator(store);
        coordinator.RegisterGuiSession(parentBridge);
        coordinator.RegisterGuiSession(workerBridge);
        var (_, _, report) = await PrepareSealedSingleMemberBatchAsync(coordinator, parent, worker, "outcome-flush-key", ct);

        // Local-versus-durable contract: once the dispatching marker is flushed before wake delivery, if the post-wake
        // outcome flush fails, the live caller, live cursor/replay, and post-restart replay all conservatively report
        // "ambiguous" instead of claiming durable "delivered", and no second wake is ever sent.
        parentBridge.BeforeWake = () =>
        {
            paths.Arm();
            paths.FailFromSave(1);
        };

        var first = Body(await coordinator.CallToolAsync(worker.Id, "reply_thread", report.DeepClone().AsObject(), ct));
        var onlyPrompt = Assert.Single(parentBridge.Prompts());
        Assert.StartsWith("[Octopus Collab Batch", onlyPrompt, StringComparison.Ordinal);
        Assert.Equal("ambiguous", first["delivery"]!.GetValue<string>());
        Assert.False(first["wakeup_delivered"]!.GetValue<bool>());
        Assert.Equal("delivery_outcome_not_saved", first["delivery_error"]!.GetValue<string>());

        var snapshot = File.ReadAllText(originalPath);
        var stored = Assert.Single(JsonNode.Parse(snapshot)!["inbox"]!.AsArray())!;
        Assert.Equal("dispatching", stored["state"]!.GetValue<string>());

        var liveCursor = Body(await coordinator.CallToolAsync(
            parent.Id,
            "await_events",
            new JsonObject { ["after_seq"] = 0, ["timeout_seconds"] = 1 },
            ct));
        var ev = Assert.Single(liveCursor["events"]!.AsArray())!;
        Assert.Equal(first["event_id"]!.GetValue<string>(), ev["event_id"]!.GetValue<string>());
        Assert.Equal("ambiguous", ev["state"]!.GetValue<string>());
        Assert.Equal("ambiguous", ev["payload"]!["delivery"]!.GetValue<string>());

        var liveReplay = Body(await coordinator.CallToolAsync(worker.Id, "reply_thread", report.DeepClone().AsObject(), ct));
        Assert.True(liveReplay["deduplicated"]!.GetValue<bool>());
        Assert.Equal("ambiguous", liveReplay["delivery"]!.GetValue<string>());
        Assert.Single(parentBridge.Prompts());

        using var restartPaths = new TempPaths(Directory.CreateTempSubdirectory("octopus-batch-outcome-flush-restart-").FullName);
        var restartStore = new CollabStateStore(restartPaths);
        Directory.CreateDirectory(Path.GetDirectoryName(restartStore.FilePath)!);
        File.WriteAllText(restartStore.FilePath, snapshot);

        using var restarted = NewCoordinator(restartStore);
        var restartedBridge = new FakeBridge(parent.Id, "claude", parent.Title, dir);
        restarted.RegisterGuiSession(restartedBridge);
        var restartReplay = Body(await restarted.CallToolAsync(worker.Id, "reply_thread", report.DeepClone().AsObject(), ct));
        Assert.True(restartReplay["deduplicated"]!.GetValue<bool>());
        Assert.Equal("ambiguous", restartReplay["delivery"]!.GetValue<string>());
        Assert.False(restartReplay["wakeup_delivered"]!.GetValue<bool>());
        Assert.Empty(restartedBridge.Prompts());
    }

    [AvaloniaFact, FreshApp]
    public async Task Local_batch_settles_while_independent_foreign_mirror_remains_cursor_deferred()
    {
        var ct = TestContext.Current.CancellationToken;
        var remoteDir = Directory.CreateTempSubdirectory("octopus-batch-mirror-remote-").FullName;
        var (_, remoteWorker, _, remoteWorkerBridge) = CreatePair(remoteDir);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-batch-mirror-store-").FullName);
        var store = new CollabStateStore(paths);
        const string threadId = "thr_remote_compose";
        const string taskId = "task_remote_compose";
        const string deliveryId = "dlv_remote_compose";
        const string remoteCaller = "remote:Peer A:Remote Lead";

        remoteWorkerBridge.TracksActiveDelivery = true;
        remoteWorkerBridge.ActiveTurnDeliveryId = deliveryId;
        remoteWorkerBridge.ActiveCollabTurn = new CollabTurnRef(threadId, taskId, deliveryId, CallerLabel: "Remote Lead", CallerDevice: "Peer A");
        remoteWorkerBridge.BlockReportPublication = true;

        using var coordinator = NewCoordinator(store);
        coordinator.RegisterGuiSession(remoteWorkerBridge);
        var (localParent, localWorker, localOwnerBridge, localWorkerBridge) = CreatePair(
            Directory.CreateTempSubdirectory("octopus-batch-mirror-local-").FullName);
        coordinator.RegisterGuiSession(localOwnerBridge);
        coordinator.RegisterGuiSession(localWorkerBridge);
        var (_, _, localReport) = await PrepareSealedSingleMemberBatchAsync(coordinator, localParent, localWorker, "local-compose-key", ct);

        var remoteReplyTask = Task.Run(() => coordinator.CallToolAsync(
            remoteWorker.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "Remote cursor report.",
                ["outcome"] = "agreed",
                ["summary"] = "Remote cursor summary.",
                ["delivery_id"] = deliveryId,
                ["idempotency_key"] = "remote-compose-key",
            },
            ct));
        Assert.True(await Task.Run(() => remoteWorkerBridge.ReportPublicationEntered.Wait(TimeSpan.FromSeconds(5))));

        var local = Body(await coordinator.CallToolAsync(localWorker.Id, "reply_thread", localReport.DeepClone().AsObject(), ct));
        Assert.Equal("delivered", local["delivery"]!.GetValue<string>());
        Assert.Null(local["local_publication"]);
        Assert.Single(localOwnerBridge.Prompts());

        var localReplay = Body(await coordinator.CallToolAsync(localWorker.Id, "reply_thread", localReport.DeepClone().AsObject(), ct));
        Assert.True(localReplay["deduplicated"]!.GetValue<bool>());
        Assert.Equal("delivered", localReplay["delivery"]!.GetValue<string>());
        Assert.Single(localOwnerBridge.Prompts());

        var during = Body(await coordinator.CallToolAsync(
            remoteCaller,
            "await_events",
            new JsonObject { ["after_seq"] = 0, ["timeout_seconds"] = 1 },
            ct));
        Assert.Empty(during["events"]!.AsArray());
        Assert.Equal(0L, during["cursor"]!.GetValue<long>());

        remoteWorkerBridge.ReportPublicationRelease.Set();
        var remoteFirst = Body(await remoteReplyTask);
        Assert.Equal("awaiting_mirror", remoteFirst["delivery"]!.GetValue<string>());
        Assert.Equal("accepted", remoteFirst["local_publication"]!.GetValue<string>());

        var settled = Body(await coordinator.CallToolAsync(
            remoteCaller,
            "await_events",
            new JsonObject { ["after_seq"] = 0, ["timeout_seconds"] = 1 },
            ct));
        var ev = Assert.Single(settled["events"]!.AsArray())!;
        Assert.Equal(remoteFirst["event_id"]!.GetValue<string>(), ev["event_id"]!.GetValue<string>());
        Assert.Equal("skipped", ev["state"]!.GetValue<string>());
        Assert.Equal("awaiting_mirror", ev["payload"]!["delivery"]!.GetValue<string>());
        Assert.Equal("accepted", ev["payload"]!["local_publication"]!.GetValue<string>());
        Assert.Single(remoteWorkerBridge.PublishedResults);
        Assert.Single(localOwnerBridge.Prompts());
    }

    [AvaloniaFact, FreshApp]
    public async Task Same_key_retry_during_preprojection_on_normal_non_batch_reply_sends_single_individual_wake()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-nonbatch-samekey-").FullName;
        var (parent, worker, parentBridge, workerBridge) = CreatePair(dir);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-nonbatch-samekey-store-").FullName);
        var store = new CollabStateStore(paths);
        using var coordinator = NewCoordinator(store);
        coordinator.RegisterGuiSession(parentBridge);
        coordinator.RegisterGuiSession(workerBridge);

        var delegated = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", new JsonObject
        {
            ["target"] = worker.Id,
            ["goal"] = "Ordinary non-batch task",
        }, ct));
        var report = new JsonObject
        {
            ["thread_id"] = delegated["thread_id"]!.GetValue<string>(),
            ["delivery_id"] = delegated["delivery_id"]!.GetValue<string>(),
            ["message"] = "Ordinary final report",
            ["outcome"] = "agreed",
            ["idempotency_key"] = "ordinary-same-key",
        };

        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var calls = 0;
        workerBridge.BeforeProjection = () =>
        {
            if (Interlocked.Increment(ref calls) != 1) return;
            entered.Set();
            Assert.True(release.Wait(TimeSpan.FromSeconds(8)));
        };

        var firstTask = Task.Run(() => coordinator.CallToolAsync(worker.Id, "reply_thread", report.DeepClone().AsObject(), ct));
        JsonObject duplicateResult;
        int promptsBeforeRelease;
        try
        {
            Assert.True(await Task.Run(() => entered.Wait(TimeSpan.FromSeconds(4))));
            duplicateResult = await coordinator.CallToolAsync(worker.Id, "reply_thread", report.DeepClone().AsObject(), ct);
            promptsBeforeRelease = parentBridge.Prompts().Count;
        }
        finally
        {
            release.Set();
        }

        var first = Body(await firstTask);
        var duplicate = Body(duplicateResult);
        Assert.Equal(0, promptsBeforeRelease);
        Assert.True(duplicate["deduplicated"]!.GetValue<bool>());
        Assert.Equal("ambiguous", duplicate["delivery"]!.GetValue<string>());
        Assert.Equal("delivered", first["delivery"]!.GetValue<string>());

        var onlyPrompt = Assert.Single(parentBridge.Prompts());
        Assert.StartsWith("[Octopus Collab Reply", onlyPrompt, StringComparison.Ordinal);

        var replay = Body(await coordinator.CallToolAsync(worker.Id, "reply_thread", report.DeepClone().AsObject(), ct));
        Assert.True(replay["deduplicated"]!.GetValue<bool>());
        Assert.Equal("delivered", replay["delivery"]!.GetValue<string>());
        Assert.Single(parentBridge.Prompts());
    }

    [AvaloniaFact, FreshApp]
    public async Task Non_batch_keyed_reply_with_sustained_marker_and_outcome_save_failures_reports_skipped_and_never_wakes()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-nonbatch-marker-fail-").FullName;
        var (parent, worker, parentBridge, workerBridge) = CreatePair(dir);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-nonbatch-marker-fail-store-").FullName);
        var store = new CollabStateStore(paths);
        var originalPath = store.FilePath;
        using var coordinator = NewCoordinator(store);
        coordinator.RegisterGuiSession(parentBridge);
        coordinator.RegisterGuiSession(workerBridge);

        var delegated = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", new JsonObject
        {
            ["target"] = worker.Id,
            ["goal"] = "Ordinary task with sustained store failure after reservation",
        }, ct));
        var report = new JsonObject
        {
            ["thread_id"] = delegated["thread_id"]!.GetValue<string>(),
            ["delivery_id"] = delegated["delivery_id"]!.GetValue<string>(),
            ["message"] = "Ordinary report with unsaved dispatch marker",
            ["outcome"] = "agreed",
            ["idempotency_key"] = "nonbatch-marker-fail-key",
        };

        // Save #1 (reservation) succeeds; save #2 (dispatching marker) and save #3 (final state) both fail.
        paths.Arm();
        paths.FailFromSave(2);

        var first = Body(await coordinator.CallToolAsync(worker.Id, "reply_thread", report.DeepClone().AsObject(), ct));
        Assert.Empty(parentBridge.Prompts());
        Assert.True(first["recorded"]!.GetValue<bool>());
        Assert.False(first["deduplicated"]!.GetValue<bool>());
        Assert.Equal("skipped", first["delivery"]!.GetValue<string>());
        Assert.False(first["wakeup_delivered"]!.GetValue<bool>());
        Assert.Null(first["delivery_error"]);
        Assert.Contains("dispatch marker could not be saved", first["note"]!.GetValue<string>(), StringComparison.Ordinal);

        var snapshot = File.ReadAllText(originalPath);
        var stored = Assert.Single(JsonNode.Parse(snapshot)!["inbox"]!.AsArray())!;
        Assert.Equal("reserving", stored["state"]!.GetValue<string>());

        var liveCursor = Body(await coordinator.CallToolAsync(
            parent.Id,
            "await_events",
            new JsonObject { ["after_seq"] = 0, ["timeout_seconds"] = 1 },
            ct));
        var ev = Assert.Single(liveCursor["events"]!.AsArray())!;
        Assert.Equal(first["event_id"]!.GetValue<string>(), ev["event_id"]!.GetValue<string>());
        Assert.Equal("skipped", ev["state"]!.GetValue<string>());
        Assert.Equal("skipped", ev["payload"]!["delivery"]!.GetValue<string>());

        var liveReplay = Body(await coordinator.CallToolAsync(worker.Id, "reply_thread", report.DeepClone().AsObject(), ct));
        Assert.True(liveReplay["deduplicated"]!.GetValue<bool>());
        Assert.Equal("skipped", liveReplay["delivery"]!.GetValue<string>());
        Assert.False(liveReplay["wakeup_delivered"]!.GetValue<bool>());
        Assert.Empty(parentBridge.Prompts());

        using var restartPaths = new TempPaths(Directory.CreateTempSubdirectory("octopus-nonbatch-marker-fail-restart-").FullName);
        var restartStore = new CollabStateStore(restartPaths);
        Directory.CreateDirectory(Path.GetDirectoryName(restartStore.FilePath)!);
        File.WriteAllText(restartStore.FilePath, snapshot);

        using var restarted = NewCoordinator(restartStore);
        var restartedBridge = new FakeBridge(parent.Id, "claude", parent.Title, dir);
        restarted.RegisterGuiSession(restartedBridge);
        var restartReplay = Body(await restarted.CallToolAsync(worker.Id, "reply_thread", report.DeepClone().AsObject(), ct));
        Assert.True(restartReplay["deduplicated"]!.GetValue<bool>());
        Assert.Equal("skipped", restartReplay["delivery"]!.GetValue<string>());
        Assert.False(restartReplay["wakeup_delivered"]!.GetValue<bool>());
        Assert.Empty(restartedBridge.Prompts());
    }

    [AvaloniaFact, FreshApp]
    public async Task Non_batch_keyed_reply_post_wake_outcome_flush_failure_stays_ambiguous_live_and_after_restart()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-nonbatch-outcome-fail-").FullName;
        var (parent, worker, parentBridge, workerBridge) = CreatePair(dir);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-nonbatch-outcome-fail-store-").FullName);
        var store = new CollabStateStore(paths);
        var originalPath = store.FilePath;
        using var coordinator = NewCoordinator(store);
        coordinator.RegisterGuiSession(parentBridge);
        coordinator.RegisterGuiSession(workerBridge);

        var delegated = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", new JsonObject
        {
            ["target"] = worker.Id,
            ["goal"] = "Ordinary task with post-wake outcome flush failure",
        }, ct));
        var report = new JsonObject
        {
            ["thread_id"] = delegated["thread_id"]!.GetValue<string>(),
            ["delivery_id"] = delegated["delivery_id"]!.GetValue<string>(),
            ["message"] = "Ordinary report after saved dispatch marker",
            ["outcome"] = "agreed",
            ["idempotency_key"] = "nonbatch-outcome-fail-key",
        };

        // Save #1 (reservation) and save #2 (dispatching marker) succeed; save #3 (final outcome) fails.
        paths.Arm();
        paths.FailFromSave(3);

        var first = Body(await coordinator.CallToolAsync(worker.Id, "reply_thread", report.DeepClone().AsObject(), ct));
        var onlyPrompt = Assert.Single(parentBridge.Prompts());
        Assert.StartsWith("[Octopus Collab Reply", onlyPrompt, StringComparison.Ordinal);
        Assert.Equal("ambiguous", first["delivery"]!.GetValue<string>());
        Assert.False(first["wakeup_delivered"]!.GetValue<bool>());
        Assert.Equal("delivery_outcome_not_saved", first["delivery_error"]!.GetValue<string>());

        var snapshot = File.ReadAllText(originalPath);
        var stored = Assert.Single(JsonNode.Parse(snapshot)!["inbox"]!.AsArray())!;
        Assert.Equal("dispatching", stored["state"]!.GetValue<string>());

        var liveReplay = Body(await coordinator.CallToolAsync(worker.Id, "reply_thread", report.DeepClone().AsObject(), ct));
        Assert.True(liveReplay["deduplicated"]!.GetValue<bool>());
        Assert.Equal("ambiguous", liveReplay["delivery"]!.GetValue<string>());
        Assert.Single(parentBridge.Prompts());

        using var restartPaths = new TempPaths(Directory.CreateTempSubdirectory("octopus-nonbatch-outcome-fail-restart-").FullName);
        var restartStore = new CollabStateStore(restartPaths);
        Directory.CreateDirectory(Path.GetDirectoryName(restartStore.FilePath)!);
        File.WriteAllText(restartStore.FilePath, snapshot);

        using var restarted = NewCoordinator(restartStore);
        var restartedBridge = new FakeBridge(parent.Id, "claude", parent.Title, dir);
        restarted.RegisterGuiSession(restartedBridge);
        var restartReplay = Body(await restarted.CallToolAsync(worker.Id, "reply_thread", report.DeepClone().AsObject(), ct));
        Assert.True(restartReplay["deduplicated"]!.GetValue<bool>());
        Assert.Equal("ambiguous", restartReplay["delivery"]!.GetValue<string>());
        Assert.False(restartReplay["wakeup_delivered"]!.GetValue<bool>());
        Assert.Empty(restartedBridge.Prompts());
    }

    [AvaloniaFact, FreshApp]
    public async Task Pre_projection_exception_releases_delivery_claim_for_subsequent_report()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-preproj-claim-").FullName;
        var (parent, worker, parentBridge, workerBridge) = CreatePair(dir);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-preproj-claim-store-").FullName);
        var store = new CollabStateStore(paths);
        using var coordinator = NewCoordinator(store);
        coordinator.RegisterGuiSession(parentBridge);
        coordinator.RegisterGuiSession(workerBridge);

        var delegated = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", new JsonObject
        {
            ["target"] = worker.Id,
            ["goal"] = "Task whose first keyed reply throws before projection",
        }, ct));
        var threadId = delegated["thread_id"]!.GetValue<string>();
        var deliveryId = delegated["delivery_id"]!.GetValue<string>();

        workerBridge.BeforeProjection = () => throw new InvalidOperationException("injected pre-projection failure");
        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["delivery_id"] = deliveryId,
                ["message"] = "Aborted before projection",
                ["outcome"] = "agreed",
                ["idempotency_key"] = "preproj-boom-key",
            },
            ct));
        Assert.Empty(parentBridge.Prompts());

        workerBridge.BeforeProjection = null;
        var followUpResult = await coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["delivery_id"] = deliveryId,
                ["message"] = "Clean report after pre-projection failure",
                ["outcome"] = "agreed",
                ["idempotency_key"] = "preproj-followup-key",
            },
            ct);
        Assert.False(followUpResult["isError"]?.GetValue<bool>() == true, followUpResult["content"]![0]!["text"]!.GetValue<string>());
        var followUp = Body(followUpResult);
        Assert.Equal("delivered", followUp["delivery"]!.GetValue<string>());
        Assert.Equal(deliveryId, followUp["delivery_id"]!.GetValue<string>());
        var onlyPrompt = Assert.Single(parentBridge.Prompts());
        Assert.StartsWith("[Octopus Collab Reply", onlyPrompt, StringComparison.Ordinal);
    }

    [AvaloniaFact, FreshApp]
    public async Task Unprojected_terminal_replay_restores_a_restart_interrupted_member_and_settles_the_mixed_batch()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-batch-replay-").FullName;
        var (parent, first, parentBridge, firstBridge) = CreatePair(dir);
        var second = AddWorker(dir, "Worker 2");
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-batch-replay-store-").FullName);
        var store = new CollabStateStore(paths);

        string batchId;
        string firstTaskId;
        string secondTaskId;
        string threadId;
        JsonObject report;
        string snapshot;
        using (var coordinator = NewCoordinator(store))
        {
            coordinator.RegisterGuiSession(parentBridge);
            coordinator.RegisterGuiSession(firstBridge);
            coordinator.RegisterGuiSession(new FakeBridge(second.Id, "codex", second.Title, dir));
            var opened = Body(await coordinator.CallToolAsync(parent.Id, "batch_open", new JsonObject
            {
                ["title"] = "Mixed replay batch",
                ["join_policy"] = "all",
                ["wake_policy"] = "idle_only",
            }, ct));
            batchId = opened["batch_id"]!.GetValue<string>();
            var firstDelegated = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", new JsonObject
            {
                ["target"] = first.Id,
                ["goal"] = "Recovered half.",
                ["batch_id"] = batchId,
            }, ct));
            var secondDelegated = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", new JsonObject
            {
                ["target"] = second.Id,
                ["goal"] = "Interrupted half.",
                ["batch_id"] = batchId,
            }, ct));
            Body(await coordinator.CallToolAsync(parent.Id, "batch_seal", new JsonObject
            {
                ["batch_id"] = batchId,
                ["expected_count"] = 2,
            }, ct));
            firstTaskId = firstDelegated["task_id"]!.GetValue<string>();
            secondTaskId = secondDelegated["task_id"]!.GetValue<string>();
            threadId = firstDelegated["thread_id"]!.GetValue<string>();
            report = new JsonObject
            {
                ["thread_id"] = threadId,
                ["delivery_id"] = firstDelegated["delivery_id"]!.GetValue<string>(),
                ["message"] = "Recovered final report",
                ["outcome"] = "agreed",
                ["idempotency_key"] = "mixed-replay-key",
            };

            // Capture disk right after save #1 (reserving, before projection) to model a crash in that window.
            paths.BlockNextSave(2);
            var inFlight = Task.Run(() => coordinator.CallToolAsync(first.Id, "reply_thread", report.DeepClone().AsObject(), ct));
            Assert.True(await Task.Run(() => paths.BlockEntered.Wait(TimeSpan.FromSeconds(5))));
            snapshot = File.ReadAllText(store.FilePath);
            paths.BlockRelease.Set();
            await inFlight;
        }
        Assert.Equal("reserving", JsonNode.Parse(snapshot)!["inbox"]![0]!["state"]!.GetValue<string>());

        using var crashPaths = new TempPaths(Directory.CreateTempSubdirectory("octopus-batch-replay-restart-").FullName);
        var crashStore = new CollabStateStore(crashPaths);
        Directory.CreateDirectory(Path.GetDirectoryName(crashStore.FilePath)!);
        File.WriteAllText(crashStore.FilePath, snapshot);

        using var restarted = NewCoordinator(crashStore);
        var restartedParent = new FakeBridge(parent.Id, "claude", parent.Title, dir);
        restarted.RegisterGuiSession(restartedParent);

        Assert.Equal(CollabTaskStatus.Cancelled, restarted.GetTasksForItem(first.Id).Single(t => t.TaskId == firstTaskId).Status);
        Assert.Equal(CollabTaskStatus.Cancelled, restarted.GetTasksForItem(second.Id).Single(t => t.TaskId == secondTaskId).Status);
        Assert.DoesNotContain(
            restarted.FindThread(threadId)!.Messages,
            m => m.Text.Contains("Recovered final report", StringComparison.Ordinal));

        var recovered = Body(await restarted.CallToolAsync(first.Id, "reply_thread", report.DeepClone().AsObject(), ct));
        Assert.True(recovered["deduplicated"]!.GetValue<bool>());
        Assert.True(recovered["recorded"]!.GetValue<bool>());
        Assert.Contains(
            restarted.FindThread(threadId)!.Messages,
            m => m.Text.Contains("Recovered final report", StringComparison.Ordinal));
        var firstTask = restarted.GetTasksForItem(first.Id).Single(t => t.TaskId == firstTaskId);
        Assert.Equal(CollabTaskStatus.Completed, firstTask.Status);
        Assert.Equal("agreed", firstTask.Outcome);
        Assert.Equal("Recovered final report", firstTask.ReportedSummary);

        await WaitUntilAsync(() => restartedParent.Prompts().Count > 0, ct);
        var prompt = Assert.Single(restartedParent.Prompts());
        Assert.StartsWith("[Octopus Collab Batch", prompt, StringComparison.Ordinal);
        Assert.Contains("Recovered final report", prompt, StringComparison.Ordinal);
        Assert.Contains("1/2 tasks settled", prompt, StringComparison.Ordinal);
        var recoveredLine = prompt.Split('\n').Single(line => line.Contains(first.Id, StringComparison.Ordinal));
        Assert.Contains("completed", recoveredLine, StringComparison.Ordinal);
        Assert.DoesNotContain("cancelled", recoveredLine, StringComparison.Ordinal);

        var seal = Body(await restarted.CallToolAsync(parent.Id, "batch_seal", new JsonObject { ["batch_id"] = batchId }, ct));
        Assert.Equal("settled", seal["state"]!.GetValue<string>());
        await Task.Delay(200, ct);
        Assert.Single(restartedParent.Prompts());
    }

    [AvaloniaFact, FreshApp]
    public async Task Unprojected_terminal_replay_then_parent_reconnect_settles_the_mixed_batch_with_the_report()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-batch-replay-reconnect-").FullName;
        var (parent, first, parentBridge, firstBridge) = CreatePair(dir);
        var second = AddWorker(dir, "Worker 2");
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-batch-replay-reconnect-store-").FullName);
        var store = new CollabStateStore(paths);

        string firstTaskId;
        string threadId;
        JsonObject report;
        string snapshot;
        using (var coordinator = NewCoordinator(store))
        {
            coordinator.RegisterGuiSession(parentBridge);
            coordinator.RegisterGuiSession(firstBridge);
            coordinator.RegisterGuiSession(new FakeBridge(second.Id, "codex", second.Title, dir));
            var opened = Body(await coordinator.CallToolAsync(parent.Id, "batch_open", new JsonObject
            {
                ["title"] = "Mixed reconnect batch",
                ["join_policy"] = "all",
                ["wake_policy"] = "idle_only",
            }, ct));
            var batchId = opened["batch_id"]!.GetValue<string>();
            var firstDelegated = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", new JsonObject
            {
                ["target"] = first.Id,
                ["goal"] = "Recovered half.",
                ["batch_id"] = batchId,
            }, ct));
            Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", new JsonObject
            {
                ["target"] = second.Id,
                ["goal"] = "Interrupted half.",
                ["batch_id"] = batchId,
            }, ct));
            Body(await coordinator.CallToolAsync(parent.Id, "batch_seal", new JsonObject
            {
                ["batch_id"] = batchId,
                ["expected_count"] = 2,
            }, ct));
            firstTaskId = firstDelegated["task_id"]!.GetValue<string>();
            threadId = firstDelegated["thread_id"]!.GetValue<string>();
            report = new JsonObject
            {
                ["thread_id"] = threadId,
                ["delivery_id"] = firstDelegated["delivery_id"]!.GetValue<string>(),
                ["message"] = "Recovered final report",
                ["outcome"] = "agreed",
                ["idempotency_key"] = "mixed-reconnect-key",
            };

            paths.BlockNextSave(2);
            var inFlight = Task.Run(() => coordinator.CallToolAsync(first.Id, "reply_thread", report.DeepClone().AsObject(), ct));
            Assert.True(await Task.Run(() => paths.BlockEntered.Wait(TimeSpan.FromSeconds(5))));
            snapshot = File.ReadAllText(store.FilePath);
            paths.BlockRelease.Set();
            await inFlight;
        }

        using var crashPaths = new TempPaths(Directory.CreateTempSubdirectory("octopus-batch-replay-reconnect-restart-").FullName);
        var crashStore = new CollabStateStore(crashPaths);
        Directory.CreateDirectory(Path.GetDirectoryName(crashStore.FilePath)!);
        File.WriteAllText(crashStore.FilePath, snapshot);

        using (var restarted = NewCoordinator(crashStore))
        {
            var restartedParent = new FakeBridge(parent.Id, "claude", parent.Title, dir);
            restarted.RegisterGuiSession(restartedParent);
            var recovered = Body(await restarted.CallToolAsync(first.Id, "reply_thread", report.DeepClone().AsObject(), ct));
            Assert.True(recovered["deduplicated"]!.GetValue<bool>());

            await WaitUntilAsync(() => restartedParent.Prompts().Count > 0, ct);
            var prompt = Assert.Single(restartedParent.Prompts());
            Assert.StartsWith("[Octopus Collab Batch", prompt, StringComparison.Ordinal);
            Assert.Contains("1/2 tasks settled", prompt, StringComparison.Ordinal);
            Assert.Contains("Recovered final report", prompt, StringComparison.Ordinal);
            var recoveredLine = prompt.Split('\n').Single(line => line.Contains(first.Id, StringComparison.Ordinal));
            Assert.Contains("completed", recoveredLine, StringComparison.Ordinal);
            Assert.DoesNotContain("cancelled", recoveredLine, StringComparison.Ordinal);
        }

        using var reconnected = NewCoordinator(crashStore);
        var reconnectedParent = new FakeBridge(parent.Id, "claude", parent.Title, dir);
        reconnected.RegisterGuiSession(reconnectedParent);
        await Task.Delay(500, ct);
        Assert.Empty(reconnectedParent.Prompts());
        Assert.Contains(reconnected.GetTasksForItem(first.Id), t => t.TaskId == firstTaskId && t.Status == CollabTaskStatus.Completed);
    }
}
