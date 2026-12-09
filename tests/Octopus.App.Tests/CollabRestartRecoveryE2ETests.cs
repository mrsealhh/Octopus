using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Octopus.Agents;
using Octopus.App.Collab;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class CollabRestartRecoveryE2ETests
{
    [AvaloniaFact]
    public async Task Sealed_batch_recovers_one_owner_event_and_one_aggregate_wake_across_two_restarts()
    {
        using var fixture = new Fixture();
        var firstParent = fixture.Register(fixture.Parent);
        fixture.Register(fixture.Worker);
        var completingWorker = fixture.AddSession("Completing worker", "codex");
        fixture.Register(completingWorker);

        var batch = await fixture.CallAsync(fixture.Parent, "batch_open", new JsonObject
        {
            ["title"] = "Restart batch",
            ["join_policy"] = "all",
            ["wake_policy"] = "idle_only",
        });
        var batchId = batch["batch_id"]!.GetValue<string>();
        var completed = await fixture.DelegateAsync(completingWorker, batchId);
        var interrupted = await fixture.DelegateAsync(fixture.Worker, batchId);
        var report = await fixture.CallAsync(completingWorker, "reply_thread", new JsonObject
        {
            ["thread_id"] = completed.ThreadId,
            ["delivery_id"] = completed.DeliveryId,
            ["message"] = "First member finished.",
            ["outcome"] = "agreed",
            ["idempotency_key"] = "first-member-result",
        });
        Assert.True(report["recorded"]!.GetValue<bool>());
        Assert.Equal("batched_pending_seal", report["delivery"]!.GetValue<string>());

        var seal = await fixture.CallAsync(fixture.Parent, "batch_seal", new JsonObject
        {
            ["batch_id"] = batchId,
            ["expected_count"] = 2,
        });
        Assert.Equal("sealed", seal["state"]!.GetValue<string>());
        Assert.False(seal["triggered"]!.GetValue<bool>());
        Assert.Empty(firstParent.Prompts);

        fixture.Restart();
        var taskInbox = await fixture.ReadInboxAsync(fixture.Parent, [interrupted.TaskId]);
        var recovery = AssertInterruption(taskInbox, fixture, interrupted, batchId);
        var seq = recovery["seq"]!.GetValue<long>();
        Assert.Equal(seq, taskInbox["cursor"]!.GetValue<long>());

        var threadInbox = await fixture.ReadInboxAsync(fixture.Parent, [interrupted.ThreadId]);
        Assert.True(JsonNode.DeepEquals(recovery, Assert.Single(Events(threadInbox))));
        var unfilteredInbox = await fixture.ReadInboxAsync(fixture.Parent, []);
        Assert.True(JsonNode.DeepEquals(recovery, Assert.Single(Events(unfilteredInbox), IsInterruption)));
        var afterRecovery = await fixture.ReadInboxAsync(fixture.Parent, [interrupted.TaskId], afterSeq: seq);
        Assert.Empty(Events(afterRecovery));
        Assert.Equal(seq, afterRecovery["cursor"]!.GetValue<long>());
        await fixture.AssertInboxIsPrivateAsync(interrupted.TaskId);

        var reconnectedParent = fixture.Register(fixture.Parent);
        var wake = await fixture.AssertSingleWakeAsync(reconnectedParent);
        Assert.StartsWith("[Octopus Collab Batch", wake, StringComparison.Ordinal);
        Assert.Contains(batchId, wake, StringComparison.Ordinal);
        Assert.Contains("1/2 tasks settled", wake, StringComparison.Ordinal);
        Assert.Contains("First member finished.", wake, StringComparison.Ordinal);
        Assert.DoesNotContain("[Octopus Collab Reply", wake, StringComparison.Ordinal);

        fixture.Restart();
        var thirdParent = fixture.Register(fixture.Parent);
        var reread = await fixture.ReadInboxAsync(fixture.Parent, [interrupted.TaskId]);
        Assert.True(JsonNode.DeepEquals(recovery, Assert.Single(Events(reread))));
        var allAfterSecondRestart = await fixture.ReadInboxAsync(fixture.Parent, []);
        Assert.True(JsonNode.DeepEquals(recovery, Assert.Single(Events(allAfterSecondRestart), IsInterruption)));
        await fixture.AssertNoWakeAsync(thirdParent);
    }

    [AvaloniaFact]
    public async Task Standalone_task_recovers_one_owner_event_and_one_interruption_wake_across_two_restarts()
    {
        using var fixture = new Fixture();
        var firstParent = fixture.Register(fixture.Parent);
        fixture.Register(fixture.Worker);
        var task = await fixture.DelegateAsync(fixture.Worker, batchId: null);
        Assert.Empty(firstParent.Prompts);

        fixture.Restart();
        var taskInbox = await fixture.ReadInboxAsync(fixture.Parent, [task.TaskId]);
        var recovery = AssertInterruption(taskInbox, fixture, task, batchId: null);
        await fixture.AssertInboxIsPrivateAsync(task.TaskId);

        var reconnectedParent = fixture.Register(fixture.Parent);
        var wake = await fixture.AssertSingleWakeAsync(reconnectedParent);
        Assert.StartsWith("[Octopus Collab Reply", wake, StringComparison.Ordinal);
        Assert.Contains(task.ThreadId, wake, StringComparison.Ordinal);
        Assert.Contains("restarted", wake, StringComparison.Ordinal);

        fixture.Restart();
        var thirdParent = fixture.Register(fixture.Parent);
        var reread = await fixture.ReadInboxAsync(fixture.Parent, [task.TaskId]);
        var delivered = Assert.Single(Events(reread))!.AsObject();
        Assert.Equal("delivered", delivered["state"]!.GetValue<string>());
        recovery["state"] = "delivered";
        Assert.True(JsonNode.DeepEquals(recovery, delivered));
        await fixture.AssertNoWakeAsync(thirdParent);
    }

    private static JsonArray Events(JsonObject inbox) => inbox["events"]!.AsArray();

    private static bool IsInterruption(JsonNode? entry) => entry?["kind"]?.GetValue<string>() == "task_interrupted";

    private static JsonObject AssertInterruption(JsonObject inbox, Fixture fixture, Delegation task, string? batchId)
    {
        var entry = Assert.Single(Events(inbox))!.AsObject();
        Assert.Equal("task_interrupted", entry["kind"]!.GetValue<string>());
        Assert.Equal("recorded", entry["state"]!.GetValue<string>());
        Assert.Equal(fixture.Parent.Id, entry["owner_session_id"]!.GetValue<string>());
        Assert.Equal(fixture.Worker.Id, entry["actor_session_id"]!.GetValue<string>());
        Assert.Equal(task.TaskId, entry["task_id"]!.GetValue<string>());
        Assert.Equal(task.ThreadId, entry["thread_id"]!.GetValue<string>());
        Assert.Equal(task.DeliveryId, entry["delivery_id"]!.GetValue<string>());
        var payload = entry["payload"]!.AsObject();
        Assert.Equal("interrupted_by_restart", payload["reason"]!.GetValue<string>());
        Assert.Equal("cancelled", payload["status"]!.GetValue<string>());
        Assert.Equal(batchId, payload["batch_id"]?.GetValue<string>());
        return entry;
    }

    private sealed record Delegation(string TaskId, string ThreadId, string DeliveryId);

    private sealed record StorePaths(string DataDirectory, string CacheDirectory) : IAppPaths;

    private sealed class Fixture : IDisposable
    {
        private static readonly HttpClient Http = new(new SocketsHttpHandler { UseProxy = false });
        private static readonly TimeSpan WakeObservation = TimeSpan.FromMilliseconds(300);
        private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
        private readonly IProjectService _projects = AppHost.Get<IProjectService>();
        private readonly Project _project;
        private readonly CollabStateStore _store;
        private CollabCoordinator _coordinator;

        public Fixture()
        {
            var paths = AppHost.Get<IAppPaths>();
            var directory = Directory.CreateDirectory(Path.Combine(paths.CacheDirectory, "restart-project"));
            _project = _projects.AddProject(directory.FullName);
            Parent = AddSession("Parent", "claude");
            Worker = AddSession("Worker", "codex");
            Stranger = AddSession("Stranger", "gemini");
            _store = new CollabStateStore(new StorePaths(Path.Combine(paths.DataDirectory, "restart-test"), paths.CacheDirectory));
            _coordinator = Start();
        }

        public ProjectItem Parent { get; }
        public ProjectItem Worker { get; }
        public ProjectItem Stranger { get; }

        public ProjectItem AddSession(string title, string agentId)
        {
            var session = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = agentId, Title = title, Surface = AgentSurface.Gui };
            _projects.AddItem(_project, session, activate: false);
            return session;
        }

        public RecordingBridge Register(ProjectItem session)
        {
            var bridge = new RecordingBridge(session, _project.Path);
            _coordinator.RegisterGuiSession(bridge);
            return bridge;
        }

        public void Restart()
        {
            Dispose();
            _coordinator = Start();
        }

        private CollabCoordinator Start()
        {
            var coordinator = new CollabCoordinator(
                _projects,
                AppHost.Get<IAgentCatalog>(),
                AppHost.Get<IAgentScanner>(),
                AppHost.Get<ISettingsStore>(),
                new CollabMcpServer(),
                store: _store);
            Assert.True(coordinator.Server.Start(), "The Collab MCP server could not bind to loopback.");
            return coordinator;
        }

        public async Task<Delegation> DelegateAsync(ProjectItem worker, string? batchId)
        {
            var args = new JsonObject { ["target"] = worker.Id, ["goal"] = "Run the delegated work." };
            if (batchId is not null) args["batch_id"] = batchId;
            var result = await CallAsync(Parent, "delegate_task", args);
            Assert.Equal("running", result["status"]!.GetValue<string>());
            Assert.Equal(worker.Id, result["session_id"]!.GetValue<string>());
            return new Delegation(
                result["task_id"]!.GetValue<string>(),
                result["thread_id"]!.GetValue<string>(),
                result["delivery_id"]!.GetValue<string>());
        }

        public Task<JsonObject> ReadInboxAsync(ProjectItem caller, string[] ids, long afterSeq = 0) =>
            CallAsync(caller, "await_events", new JsonObject
            {
                ["after_seq"] = afterSeq,
                ["ids"] = new JsonArray([.. ids.Select(id => JsonValue.Create(id))]),
                ["timeout_seconds"] = 0,
            });

        public async Task AssertInboxIsPrivateAsync(string taskId)
        {
            var strangerInbox = await ReadInboxAsync(Stranger, [taskId]);
            Assert.Empty(Events(strangerInbox));
            Assert.Equal(taskId, Assert.Single(strangerInbox["unknown_ids"]!.AsArray())!.GetValue<string>());
            Assert.Empty(Events(await ReadInboxAsync(Worker, [taskId])));
        }

        public async Task<JsonObject> CallAsync(ProjectItem caller, string tool, JsonObject args)
        {
            var server = _coordinator.Server;
            using var request = new HttpRequestMessage(HttpMethod.Post, server.EndpointUrl);
            request.Headers.Authorization = new("Bearer", server.IssueToken(caller.Id));
            request.Content = new StringContent(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 1,
                ["method"] = "tools/call",
                ["params"] = new JsonObject { ["name"] = tool, ["arguments"] = args },
            }.ToJsonString(), Encoding.UTF8, "application/json");
            using var response = await Http.SendAsync(request, _ct);
            response.EnsureSuccessStatusCode();
            var envelope = JsonNode.Parse(await response.Content.ReadAsStringAsync(_ct))!.AsObject();
            Assert.False(envelope.ContainsKey("error"), envelope.ToJsonString());
            var result = envelope["result"]!.AsObject();
            var body = result["content"]![0]!["text"]!.GetValue<string>();
            Assert.False(result["isError"]?.GetValue<bool>() == true, body);
            return JsonNode.Parse(body)!.AsObject();
        }

        public async Task<string> AssertSingleWakeAsync(RecordingBridge bridge)
        {
            await bridge.FirstPrompt.WaitAsync(TimeSpan.FromSeconds(5), _ct);
            await Task.Delay(WakeObservation, _ct);
            return Assert.Single(bridge.Prompts);
        }

        public async Task AssertNoWakeAsync(RecordingBridge bridge)
        {
            await Task.Delay(WakeObservation, _ct);
            Assert.Empty(bridge.Prompts);
        }

        public void Dispose()
        {
            _coordinator.Server.Dispose();
            _coordinator.Dispose();
        }
    }

    private sealed class RecordingBridge(ProjectItem session, string cwd) : ICollabSessionBridge
    {
        private readonly TaskCompletionSource _firstPrompt = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ConcurrentQueue<string> Prompts { get; } = new();
        public Task FirstPrompt => _firstPrompt.Task;
        public string ItemId => session.Id;
        public string AgentId => session.AgentId ?? "";
        public string DisplayTitle => session.Title;
        public string WorkingDirectory => cwd;
        public bool IsBusy => false;
        public bool IsConnected => true;
        public string? CurrentStatusDetail => null;

        public Task<bool> DeliverCollabPromptAsync(
            string promptText,
            string? threadId = null,
            string? taskId = null,
            CancellationToken cancellationToken = default)
        {
            Prompts.Enqueue(promptText);
            _firstPrompt.TrySetResult();
            return Task.FromResult(true);
        }

        public string ReadRecentSummary(int maxTurns = 5) => "summary";
    }
}
