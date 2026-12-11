using Avalonia.Headless.XUnit;
using Octopus.Agents;
using Octopus.App.Bots;
using Octopus.App.Collab;
using Octopus.App.Collab.Tools;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class CollabBotDelegationTests
{
    [AvaloniaFact]
    public async Task LocalBotDelegationCreatesSeparateChatsAndContinuesBySession()
    {
        var home = Directory.CreateTempSubdirectory("octopus-collab-bot-test-");
        try
        {
            var catalog = AppHost.Get<IAgentCatalog>();
            var scanner = AppHost.Get<IAgentScanner>();
            var settings = new InMemorySettingsStore();
            settings.Update(s => s.Agents.DefaultSurface = AgentSurface.Gui);
            var bots = new BotService(new InMemoryBotStore(), catalog, scanner, settings, new PathComparer(false),
                new BotHomeManager(new BotRootOptions(home.FullName)));
            var social = bots.CreateBot(new NewBotRequest("Social", "codex", "#000000", null, "Social role"));
            var manager = bots.CreateBot(new NewBotRequest("Manager", "codex", "#000000", null, "Manager role", Model: "manager-model"));
            var worker = bots.CreateBot(new NewBotRequest("Research", "claude", "#000000", null, "Research role", Model: "research-model"));
            var other = bots.CreateBot(new NewBotRequest("Unrelated", "codex", "#000000", null, null));
            var source = social.HomeChatId!;
            var active = bots.CurrentBot?.Id;
            using var coordinator = new CollabCoordinator(AppHost.Get<IProjectService>(), catalog, scanner,
                settings, new CollabMcpServer(), botsFactory: () => bots);
            var bridges = new Dictionary<string, RecordingBridge>();
            var socialBridge = new RecordingBridge(source, social.AgentId, home.FullName);
            coordinator.RegisterGuiSession(socialBridge);
            foreach (var bot in new[] { manager, worker, other })
                coordinator.RegisterGuiSession(new RecordingBridge(bot.HomeChatId!, bot.AgentId, home.FullName));
            var rejectFirstDelivery = false;
            var throwOnFirstDelivery = false;
            bots.Changed += (_, e) =>
            {
                if (e is not { Kind: BotChangeKind.Chats, Chat: not null, Item: not null } || bridges.ContainsKey(e.Chat.Id)) return;
                var bridge = new RecordingBridge(e.Chat.Id, e.Item.AgentId!, e.Item.WorkingDirectory!)
                {
                    Reject = rejectFirstDelivery,
                    ThrowOnDeliver = throwOnFirstDelivery,
                };
                bridges.Add(e.Chat.Id, bridge);
                coordinator.RegisterGuiSession(bridge);
            };

            Assert.Empty(await coordinator.ListDelegatableBotsAsync(source, default));
            Assert.True(IsError(await coordinator.DelegateTaskAsync(source, new($"bot:{manager.Id}", "denied"), default)));
            bots.UpdateBotSettings(social.Id, b => b.AllowLocalBotDelegation = true);
            bots.UpdateBotSettings(manager.Id, b => b.AllowLocalBotDelegation = true);
            bots.UpdateBotSettings(worker.Id, b => b.AllowLocalBotDelegation = true);
            Assert.Equal(2, (await coordinator.ListDelegatableBotsAsync(source, default)).Count);
            Assert.True(IsError(await coordinator.DelegateTaskAsync(source,
                new($"bot:{manager.Id}", "deny override") { Account = "different" }, default)));

            Assert.Empty(coordinator.ListPeers(source));
            Assert.Empty(coordinator.ListAvailableAgents(source));
            Assert.True(IsError(await coordinator.DelegateTaskAsync(source, new("codex", "no generic spawn"), default)));
            Assert.True(IsError(await coordinator.PrepareSourceSnapshotAsync(source, false, default)));

            var request = new CollabDelegateRequest($"bot:{manager.Id}", "first assignment") { DedupKey = "dispatch-once" };
            var first = Payload(await coordinator.DelegateTaskAsync(source, request, default));
            var managerSession = first["session_id"]!.GetValue<string>();
            Assert.Equal(manager.Id, first["bot_id"]!.GetValue<string>());
            Assert.False(first["reused_existing_session"]!.GetValue<bool>());
            Assert.NotEqual(manager.HomeChatId, managerSession);
            Assert.Equal("manager-model", bots.FindItem(managerSession)!.Launch!.Model);
            Assert.Equal(active, bots.CurrentBot?.Id);
            Assert.Contains("first assignment", Assert.Single(bridges[managerSession].Prompts));
            var retry = Payload(await coordinator.DelegateTaskAsync(source, request, default));
            Assert.Equal(managerSession, retry["session_id"]!.GetValue<string>());
            Assert.Single(bridges[managerSession].Prompts);
            Assert.Contains(coordinator.GetSpawnedChildren(source), item => item.Id == managerSession);
            Assert.True(IsError(await coordinator.ReadSessionAsync(managerSession, manager.HomeChatId!, 5, default)));
            Assert.True(IsError(await coordinator.DelegateTaskAsync(managerSession, new("codex", "not a Bot chat"), default)));

            Assert.True(IsError(await coordinator.DelegateTaskAsync(managerSession, new($"bot:{social.Id}", "cycle"), default)));
            var second = Payload(await coordinator.DelegateTaskAsync(managerSession, new($"bot:{worker.Id}", "research task"), default));
            var workerSession = second["session_id"]!.GetValue<string>();
            Assert.NotEqual(worker.HomeChatId, workerSession);
            Assert.Equal("research-model", bots.FindItem(workerSession)!.Launch!.Model);
            Assert.Contains("research task", Assert.Single(bridges[workerSession].Prompts));
            bots.UpdateBotSettings(other.Id, b => b.AllowLocalBotDelegation = true);
            var thirdHop = await coordinator.DelegateTaskAsync(workerSession, new($"bot:{other.Id}", "third hop"), default);
            Assert.True(IsError(thirdHop));
            Assert.Contains("depth limit", thirdHop.ToJsonString(), StringComparison.Ordinal);

            Assert.True(IsError(await coordinator.SendMessageAsync(other.HomeChatId!, new(managerSession, "unrelated"), default)));
            Assert.True(IsError(await coordinator.SendMessageAsync(source, new(managerSession, "missing thread"), default)));
            Assert.True(IsError(await coordinator.SendMessageAsync(source, new(managerSession, "unknown thread") { ThreadId = "not-a-task" }, default)));
            var followup = await coordinator.SendMessageAsync(source, new(managerSession, "amended requirements")
            {
                ThreadId = first["thread_id"]!.GetValue<string>(),
            }, default);
            Assert.False(IsError(followup), followup.ToJsonString());
            Assert.Contains("amended requirements", bridges[managerSession].Prompts.Last());
            Assert.Equal(2, bridges.Count);

            bots.SetBotPaused(worker.Id, true);
            Assert.True(IsError(await coordinator.DelegateTaskAsync(managerSession, new($"bot:{worker.Id}", "paused target"), default)));
            Assert.True(IsError(await coordinator.DelegateTaskAsync(managerSession, new(workerSession, "cannot bypass pause"), default)));
            Assert.True(IsError(await coordinator.SendMessageAsync(managerSession, new(workerSession, "follow-up while paused")
            {
                ThreadId = second["thread_id"]!.GetValue<string>(),
            }, default)));
            var reply = await coordinator.ReplyThreadAsync(workerSession,
                new(second["thread_id"]!.GetValue<string>(), "research result")
                { Status = "agreed", DeliveryId = second["delivery_id"]!.GetValue<string>() }, default);
            Assert.False(IsError(reply), reply.ToJsonString());
            Assert.Contains(bridges[managerSession].Prompts, prompt => prompt.Contains("research result", StringComparison.Ordinal));
            var final = await coordinator.ReplyThreadAsync(managerSession,
                new(first["thread_id"]!.GetValue<string>(), "consolidated result")
                { Status = "agreed", DeliveryId = first["delivery_id"]!.GetValue<string>() }, default);
            Assert.False(IsError(final), final.ToJsonString());
            Assert.Contains("consolidated result", Assert.Single(socialBridge.Prompts), StringComparison.Ordinal);
            bots.SetBotPaused(worker.Id, false);
            bots.CloseChat(manager.Id, managerSession);
            Assert.True(IsError(await coordinator.SendMessageAsync(source, new(managerSession, "closed"), default)));

            var taskCount = coordinator.GetTasksForItem(source).Count;
            var firstChatCount = bots.Bots.Single(b => b.Id == manager.Id).Chats.Count;
            settings.Update(s => s.Agents.Collab.DefaultIsolation = CollabIsolationMode.Worktree);
            Assert.True(IsError(await coordinator.DelegateTaskAsync(source, new($"bot:{manager.Id}", "cannot imply shared"), default)));
            Assert.Equal(firstChatCount, bots.Bots.Single(b => b.Id == manager.Id).Chats.Count);
            rejectFirstDelivery = true;
            Assert.True(IsError(await coordinator.DelegateTaskAsync(source, new($"bot:{manager.Id}", "failed dispatch") { Isolation = "shared" }, default)));
            Assert.Equal(firstChatCount, bots.Bots.Single(b => b.Id == manager.Id).Chats.Count);
            Assert.Equal(taskCount, coordinator.GetTasksForItem(source).Count);
            rejectFirstDelivery = false;

            // Uncertain bridge exception retains the newly created chat and surfaces its session_id for inspection.
            throwOnFirstDelivery = true;
            var uncertain = await coordinator.DelegateTaskAsync(source, new($"bot:{manager.Id}", "uncertain dispatch") { Isolation = "shared" }, default);
            Assert.True(IsError(uncertain));
            var uncertainText = uncertain["content"]![0]!["text"]!.GetValue<string>();
            Assert.Contains("session_id", uncertainText, StringComparison.Ordinal);
            Assert.Equal(firstChatCount + 1, bots.Bots.Single(b => b.Id == manager.Id).Chats.Count);
            throwOnFirstDelivery = false;

            // Closing the caller chat mid-task cancels the orphaned child task.
            var parentChat = bots.CreateChat(social.Id, title: "Ephemeral Caller", activate: false)!;
            var delegated = Payload(await coordinator.DelegateTaskAsync(parentChat.Id, new($"bot:{manager.Id}", "orphan check") { Isolation = "shared" }, default));
            var delegatedTaskId = delegated["task_id"]!.GetValue<string>();
            bots.CloseChat(social.Id, parentChat.Id);
            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (DateTime.UtcNow < deadline
                && coordinator.GetTasksForItem(parentChat.Id).FirstOrDefault(t => t.TaskId == delegatedTaskId)?.Status != CollabTaskStatus.Cancelled)
            {
                await Task.Delay(25);
            }
            Assert.Equal(CollabTaskStatus.Cancelled,
                coordinator.GetTasksForItem(parentChat.Id).Single(t => t.TaskId == delegatedTaskId).Status);
        }
        finally
        {
            home.Delete(recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task BotDelegationBindsAChosenLocalProjectAndListPeersOffersIt()
    {
        var home = Directory.CreateTempSubdirectory("octopus-collab-bot-folder-");
        var projectDir = Directory.CreateTempSubdirectory("octopus-collab-bot-bound-");
        try
        {
            var catalog = AppHost.Get<IAgentCatalog>();
            var scanner = AppHost.Get<IAgentScanner>();
            var projects = AppHost.Get<IProjectService>();
            var settings = new InMemorySettingsStore();
            settings.Update(s => s.Agents.DefaultSurface = AgentSurface.Gui);
            var bots = new BotService(new InMemoryBotStore(), catalog, scanner, settings, new PathComparer(false),
                new BotHomeManager(new BotRootOptions(home.FullName)));
            var callerBot = bots.CreateBot(new NewBotRequest("Dispatcher", "codex", "#000000", null, "Dispatch role"));
            var targetBot = bots.CreateBot(new NewBotRequest("Worker", "codex", "#000000", null, "Worker role"));
            var source = callerBot.HomeChatId!;
            using var coordinator = new CollabCoordinator(projects, catalog, scanner, settings, new CollabMcpServer(), botsFactory: () => bots);
            var bridges = new Dictionary<string, RecordingBridge>();
            var sourceBridge = new RecordingBridge(source, callerBot.AgentId, home.FullName);
            coordinator.RegisterGuiSession(sourceBridge);
            coordinator.RegisterGuiSession(new RecordingBridge(targetBot.HomeChatId!, targetBot.AgentId, home.FullName));
            bots.Changed += (_, e) =>
            {
                if (e is not { Kind: BotChangeKind.Chats, Chat: not null, Item: not null } || bridges.ContainsKey(e.Chat.Id)) return;
                var bridge = new RecordingBridge(e.Chat.Id, e.Item.AgentId!, e.Item.WorkingDirectory!);
                bridges.Add(e.Chat.Id, bridge);
                coordinator.RegisterGuiSession(bridge);
            };
            bots.UpdateBotSettings(targetBot.Id, b => b.AllowLocalBotDelegation = true);

            var project = projects.AddProject(projectDir.FullName, "Bound project", activate: false);
            Assert.Contains(coordinator.ListLocalProjects(source), p => p.ProjectId == project.Id && p.Path == projectDir.FullName);
            // An ordinary session already has its own project, so it is never offered a list to choose from.
            Assert.Empty(coordinator.ListLocalProjects("not-a-bot-session"));

            var peers = Payload(await new ListPeersTool().CallAsync(coordinator, source, new CollabToolArgs(null), default));
            Assert.Contains(peers["projects"]!.AsArray(), p => p!["project_id"]!.GetValue<string>() == project.Id);

            var bound = Payload(await coordinator.DelegateTaskAsync(source,
                new($"bot:{targetBot.Id}", "bounded task") { ProjectId = project.Id, Isolation = "shared" }, default));
            var boundChat = bots.Bots.Single(b => b.Id == targetBot.Id).Chats.Single(c => c.Id == bound["session_id"]!.GetValue<string>());
            Assert.Equal(project.Id, boundChat.ProjectId);
            Assert.Equal(projectDir.FullName, boundChat.WorkingDirectory);
            Assert.Equal(source, boundChat.ParentChatId);
            Assert.Contains("bounded task", Assert.Single(bridges[boundChat.Id].Prompts));

            var missing = await coordinator.DelegateTaskAsync(source, new($"bot:{targetBot.Id}", "missing project")
            {
                ProjectId = "not-a-project",
                Isolation = "shared",
            }, default);
            Assert.True(IsError(missing));
            Assert.Contains("not a local project", missing.ToJsonString(), StringComparison.Ordinal);

            var remote = projects.AddProject(projectDir.FullName, "Remote project", sshHost: "build-box", activate: false);
            var rejected = await coordinator.DelegateTaskAsync(source, new($"bot:{targetBot.Id}", "ssh project")
            {
                ProjectId = remote.Id,
                Isolation = "shared",
            }, default);
            Assert.True(IsError(rejected));
            Assert.Contains("not a local project", rejected.ToJsonString(), StringComparison.Ordinal);
        }
        finally
        {
            home.Delete(recursive: true);
            projectDir.Delete(recursive: true);
        }
    }

    private static bool IsError(System.Text.Json.Nodes.JsonObject result) =>
        result["isError"]?.GetValue<bool>() == true;
    private static System.Text.Json.Nodes.JsonObject Payload(System.Text.Json.Nodes.JsonObject result)
    {
        Assert.False(IsError(result), result.ToJsonString());
        return System.Text.Json.Nodes.JsonNode.Parse(result["content"]![0]!["text"]!.GetValue<string>())!.AsObject();
    }

    private sealed class RecordingBridge(string itemId, string agentId, string cwd) : ICollabSessionBridge
    {
        public string ItemId => itemId;
        public string AgentId => agentId;
        public string DisplayTitle => agentId;
        public string WorkingDirectory => cwd;
        public bool IsBusy => false;
        public bool IsConnected => true;
        public string? CurrentStatusDetail => null;
        public List<string> Prompts { get; } = [];
        public bool Reject { get; init; }
        public bool ThrowOnDeliver { get; init; }
        public Task<bool> DeliverCollabPromptAsync(CollabDeliveryRequest request, CancellationToken cancellationToken = default)
        {
            if (ThrowOnDeliver) throw new InvalidOperationException("Simulated bridge transport failure");
            if (Reject) return Task.FromResult(false);
            Prompts.Add(request.PromptText);
            return Task.FromResult(true);
        }
        public Task<bool> DeliverCollabPromptAsync(string text, string? threadId = null, string? taskId = null, CancellationToken cancellationToken = default)
            => DeliverCollabPromptAsync(new CollabDeliveryRequest(text, threadId, taskId), cancellationToken);
        public int CancelQueuedCollabPrompts(string? threadId = null, string? taskId = null) => 0;
        public string ReadRecentSummary(int maxTurns = 5) => "";
    }
}
