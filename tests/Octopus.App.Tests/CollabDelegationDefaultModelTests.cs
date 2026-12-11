using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.Agents.Providers;
using Octopus.App.Collab;
using Octopus.App.Collab.Tools;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Remote.Protocol;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class CollabDelegationDefaultModelTests
{
    private sealed class FakeCallerBridge(string itemId, string agentId, string title, string cwd) : ICollabSessionBridge
    {
        public string ItemId => itemId;
        public string AgentId => agentId;
        public string DisplayTitle => title;
        public string WorkingDirectory => cwd;
        public bool IsBusy => false;
        public bool IsConnected => true;
        public string? CurrentStatusDetail => null;
        public Task<bool> DeliverCollabPromptAsync(string promptText, string? threadId = null, string? taskId = null, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public int CancelQueuedCollabPrompts(string? threadId = null, string? taskId = null) => 0;
        public string ReadRecentSummary(int maxTurns = 5) => "";
    }

    private sealed class StubDeviceRemoteHost : ICollabRemoteHost
    {
        public bool SupportsAcpGui => true;
        public Task Completion { get; } = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task;
        public event Action<AcpUpdateMessage>? AcpUpdated { add { } remove { } }
        public List<CreateItemMessage> CreatedItems { get; } = [];

        public Task<ItemMessage> CreateItemAsync(CreateItemMessage request, CancellationToken ct)
        {
            CreatedItems.Add(request);
            return Task.FromResult(new ItemMessage
            {
                Id = $"remote-{CreatedItems.Count}",
                Kind = request.Kind,
                AgentId = request.AgentId,
                Title = request.Title ?? "Remote",
                Surface = ItemSurfaces.Gui,
                Model = request.Model,
                Effort = request.Effort,
            });
        }

        public Task<AcpSnapshotMessage> AttachConversationAsync(string itemId, CancellationToken ct) =>
            Task.FromResult(new AcpSnapshotMessage { ItemId = itemId, State = AcpStates.Ready });

        public Task DetachConversationAsync(string itemId, CancellationToken ct) => Task.CompletedTask;
        public Task SendPromptAsync(string itemId, string text, CancellationToken ct) => Task.CompletedTask;
        public Task CancelTurnAsync(string itemId, CancellationToken ct) => Task.CompletedTask;
        public Task RespondAsync(AcpRespondMessage answer, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class StubDeviceRemoteHosts(
        string hostId,
        string hostName,
        StubDeviceRemoteHost host,
        LlmTunnelProviderMessage? tunnelProvider,
        string? backendRef) : ICollabRemoteHosts
    {
        public Task<ICollabRemoteHost> ConnectAsync(string id, CancellationToken ct) => Task.FromResult<ICollabRemoteHost>(host);
        public string HostName(string id) => hostName;
        public void RequestSync(string id) { }

        public IReadOnlyList<CollabDeviceInfo> ListDevices() =>
        [
            new CollabDeviceInfo(hostId, hostName, Online: true, [new CollabDeviceAgentInfo("codex", "Codex CLI", IsDefault: true)]),
        ];

        public Task<CollabDeviceWorkspace> PrepareDeviceWorkspaceAsync(
            Project project,
            string id,
            string agentId,
            string branch,
            string baseDirectory,
            CancellationToken ct)
        {
            var ws = new ProjectWorkspace
            {
                Id = $"ws-{Guid.NewGuid().ToString("N")[..6]}",
                Name = branch,
                Branch = branch,
                Path = "/remote/worktree",
                InitialHead = "abcdef123456",
                Device = new WorkspaceDeviceBinding { HostId = hostId, HostName = hostName, RemoteProjectId = "remote-proj-1", RemoteWorkspaceId = "remote-ws-1" },
            };
            return Task.FromResult(new CollabDeviceWorkspace(ws, "abcdef123456", tunnelProvider, backendRef));
        }
    }

    private static JsonObject Body(JsonObject toolResult) =>
        JsonNode.Parse(toolResult["content"]![0]!["text"]!.GetValue<string>())!.AsObject();

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(5));
        while (DateTime.UtcNow < deadline)
        {
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            if (predicate()) return;
            await Task.Delay(15);
        }
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.True(predicate(), "Timed out waiting for condition.");
    }

    private static (Project Project, ProjectItem Parent, CollabCoordinator Coordinator, string Dir) SetUpParent(string prefix)
    {
        var dir = Directory.CreateTempSubdirectory(prefix).FullName;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir);
        var parent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Lead", Surface = AgentSurface.Gui };
        projects.AddItem(project, parent);
        var coordinator = (CollabCoordinator)AppHost.Get<ICollabCoordinator>();
        coordinator.Server.Start();
        coordinator.RegisterGuiSession(new FakeCallerBridge(parent.Id, "claude", parent.Title, dir));
        return (project, parent, coordinator, dir);
    }

    [AvaloniaTheory, FreshApp]
    [InlineData(null, null)]
    [InlineData("", "")]
    [InlineData("   ", "   ")]
    [InlineData("default", "default")]
    [InlineData("DEFAULT", "Default")]
    public async Task Delegate_task_normalizes_blank_and_default_model_and_effort_to_use_agent_profile_defaults(
        string? rawModel,
        string? rawEffort)
    {
        var ct = TestContext.Current.CancellationToken;
        var settings = AppHost.Get<ISettingsStore>();
        settings.Update(s =>
        {
            s.Agents.DefaultSurface = AgentSurface.Gui;
            s.Agents.Profiles["codex"] = new AgentProfile
            {
                Model = "gpt-6.2-astra",
                Effort = "high",
                DefaultBackend = AgentBackendRefs.Account(AgentAccountRecord.DefaultId),
            };
        });

        var (project, parent, coordinator, dir) = SetUpParent("octopus-collab-default-model-");
        var fakeFactory = (FakeAcpSessionFactory)AppHost.Get<IAcpSessionFactory>();
        FakeAcpSession? created = null;
        fakeFactory.ConfigureNext = session =>
        {
            created = session;
            session.EmitConfigOptionsOnSet = true;
            session.MutableConfigOptions =
            [
                new AcpSessionConfigOption
                {
                    Id = "model",
                    Category = "model",
                    Name = "Model",
                    Type = "select",
                    CurrentValue = "gpt-6.2-sol",
                    Options =
                    [
                        new AcpConfigSelectOption { Value = "gpt-6.2-sol", Name = "GPT-6.2 Sol" },
                        new AcpConfigSelectOption { Value = "gpt-6.2-astra", Name = "GPT-6.2 Astra" },
                    ],
                },
                new AcpSessionConfigOption
                {
                    Id = "reasoning_effort",
                    Category = "thought_level",
                    Name = "Reasoning effort",
                    Type = "select",
                    CurrentValue = "medium",
                    Options =
                    [
                        new AcpConfigSelectOption { Value = "medium", Name = "Medium" },
                        new AcpConfigSelectOption { Value = "high", Name = "High" },
                    ],
                },
            ];
            session.PromptHandler = (_, _, _, _) => Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
        };

        try
        {
            var args = new JsonObject
            {
                ["target"] = "codex",
                ["goal"] = "Audit the model selection path.",
                ["surface"] = "gui",
            };
            if (rawModel is not null) args["model"] = rawModel;
            if (rawEffort is not null) args["effort"] = rawEffort;

            var res = await coordinator.CallToolAsync(parent.Id, "delegate_task", args, ct);
            Assert.Null(res["isError"]);
            var childId = Body(res)["session_id"]!.GetValue<string>();
            var child = Assert.Single(project.Items, i => i.Id == childId);

            Assert.Null(child.Launch?.Model);
            Assert.Null(child.Launch?.Effort);

            await WaitUntilAsync(() => created is not null && created.SentPrompts.Count == 1);
            Assert.NotNull(created);
            Assert.True(created!.Plan.Environment.TryGetValue("CODEX_CONFIG", out var codexCfg));
            using (var doc = JsonDocument.Parse(codexCfg!))
            {
                Assert.Equal("gpt-6.2-astra", doc.RootElement.GetProperty("model").GetString());
                Assert.Equal("high", doc.RootElement.GetProperty("model_reasoning_effort").GetString());
            }
            Assert.Contains(("model", "gpt-6.2-astra"), created.SetConfigs);
            Assert.Contains(("reasoning_effort", "high"), created.SetConfigs);

            // Terminal launch compilation for the same delegated item also preserves profile defaults.
            var launcher = AppHost.Get<IItemLaunchService>();
            var cliPlan = launcher.Plan(project, child, allowResume: false);
            var joinedCliArgs = string.Join(" ", cliPlan.Arguments);
            Assert.Contains("-m", joinedCliArgs, StringComparison.Ordinal);
            Assert.Contains("gpt-6.2-astra", joinedCliArgs, StringComparison.Ordinal);
            Assert.Contains("model_reasoning_effort", joinedCliArgs, StringComparison.Ordinal);
            Assert.Contains("high", joinedCliArgs, StringComparison.Ordinal);
        }
        finally
        {
            fakeFactory.ConfigureNext = null;
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Delegate_task_schema_and_list_peers_communicate_target_agent_default_model()
    {
        var ct = TestContext.Current.CancellationToken;
        var settings = AppHost.Get<ISettingsStore>();
        settings.Update(s =>
        {
            s.Agents.Profiles["codex"] = new AgentProfile { Model = "gpt-6.2-astra" };
        });

        var (_, parent, coordinator, dir) = SetUpParent("octopus-collab-schema-default-");
        try
        {
            var tool = new DelegateTaskTool();
            var props = tool.InputSchema["properties"]!.AsObject();
            var modelDesc = props["model"]!["description"]!.GetValue<string>();
            var effortDesc = props["effort"]!["description"]!.GetValue<string>();
            Assert.Contains("Omit", modelDesc, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("default model", modelDesc, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Omit", effortDesc, StringComparison.OrdinalIgnoreCase);

            var peersRes = await coordinator.CallToolAsync(parent.Id, "list_peers", new JsonObject(), ct);
            Assert.Null(peersRes["isError"]);
            var agents = Body(peersRes)["available_agents"]!.AsArray().Cast<JsonObject>()
                .ToDictionary(a => a["agent_id"]!.GetValue<string>(), StringComparer.Ordinal);
            Assert.Equal("gpt-6.2-astra", agents["codex"]["default_model"]?.GetValue<string>());
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Delegated_gui_agent_with_managed_provider_prefix_applies_prefixed_default_model()
    {
        var ct = TestContext.Current.CancellationToken;
        var providers = AppHost.Get<IModelProviderService>();
        var savedProvider = await providers.SaveAsync(new ModelProviderRecord
        {
            Name = "Managed OpenCode Gateway",
            Protocol = ProviderProtocol.OpenAIChat,
            BaseUrl = "https://gw.example/v1",
            Models =
            [
                new ManagedModelSpec { Id = "deepseek-v4-pro", DisplayName = "DeepSeek V4 Pro", Enabled = true },
            ],
        }, "sk-opencode-test", ct);

        var settings = AppHost.Get<ISettingsStore>();
        settings.Update(s =>
        {
            s.Agents.DefaultSurface = AgentSurface.Gui;
            s.Agents.Profiles["opencode"] = new AgentProfile
            {
                Model = "deepseek-v4-pro",
                DefaultBackend = AgentBackendRefs.Provider(savedProvider.Id),
            };
        });

        var (_, parent, coordinator, dir) = SetUpParent("octopus-collab-prefix-model-");
        var fakeFactory = (FakeAcpSessionFactory)AppHost.Get<IAcpSessionFactory>();
        FakeAcpSession? created = null;
        fakeFactory.ConfigureNext = session =>
        {
            created = session;
            session.Models = new AcpSessionModelState
            {
                CurrentModelId = "opencode/big-pickle",
                AvailableModels =
                [
                    new AcpModelInfo { ModelId = "opencode/big-pickle", Name = "Big Pickle" },
                    new AcpModelInfo { ModelId = "octopus/deepseek-v4-pro", Name = "DeepSeek V4 Pro" },
                ],
            };
            session.PromptHandler = (_, _, _, _) => Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
        };

        try
        {
            var res = await coordinator.CallToolAsync(parent.Id, "delegate_task", new JsonObject
            {
                ["target"] = "opencode",
                ["goal"] = "Run prefixed model check.",
                ["surface"] = "gui",
            }, ct);
            Assert.Null(res["isError"]);

            await WaitUntilAsync(() => created is not null && created.SentPrompts.Count == 1);
            Assert.Contains("octopus/deepseek-v4-pro", created!.SetModels);
            Assert.DoesNotContain("deepseek-v4-pro", created.SetModels);
        }
        finally
        {
            fakeFactory.ConfigureNext = null;
            await providers.RemoveAsync(savedProvider.Id, ct);
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Delegated_claude_with_custom_profile_model_without_managed_provider_keeps_env_backed_default()
    {
        var ct = TestContext.Current.CancellationToken;
        var settings = AppHost.Get<ISettingsStore>();
        settings.Update(s =>
        {
            s.Agents.DefaultSurface = AgentSurface.Gui;
            s.Agents.Profiles["claude"] = new AgentProfile
            {
                Model = "custom-proxy-model-x",
                DefaultBackend = AgentBackendRefs.Account(AgentAccountRecord.DefaultId),
            };
        });

        var (_, parent, coordinator, dir) = SetUpParent("octopus-collab-custom-claude-");
        var fakeFactory = (FakeAcpSessionFactory)AppHost.Get<IAcpSessionFactory>();
        FakeAcpSession? created = null;
        fakeFactory.ConfigureNext = session =>
        {
            created = session;
            session.RejectUnknownConfigValues = true;
            session.EmitConfigOptionsOnSet = true;
            session.MutableConfigOptions =
            [
                new AcpSessionConfigOption
                {
                    Id = "model",
                    Category = "model",
                    Name = "Model",
                    Type = "select",
                    CurrentValue = "opus",
                    Options =
                    [
                        new AcpConfigSelectOption { Value = "default", Name = "Default" },
                        new AcpConfigSelectOption { Value = "opus", Name = "Opus" },
                        new AcpConfigSelectOption { Value = "sonnet", Name = "Sonnet" },
                    ],
                },
            ];
            session.PromptHandler = (_, _, _, _) => Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
        };

        try
        {
            var res = await coordinator.CallToolAsync(parent.Id, "delegate_task", new JsonObject
            {
                ["target"] = "claude",
                ["goal"] = "Use custom env-backed default model.",
                ["surface"] = "gui",
            }, ct);
            Assert.Null(res["isError"]);
            var childId = Body(res)["session_id"]!.GetValue<string>();

            await WaitUntilAsync(() => created is not null && created.SentPrompts.Count == 1);
            Assert.Equal("custom-proxy-model-x", created!.Plan.Environment["ANTHROPIC_MODEL"]);
            Assert.Contains(("model", "default"), created.SetConfigs);
            Assert.DoesNotContain(created.SetConfigs, c => c.Value == "custom-proxy-model-x");

            var tabs = AppHost.Get<ITabContentRegistry>();
            var vm = Assert.Single(tabs.GetOpenAgentGuis(), m => m.Item.Id == childId);
            Assert.Equal("custom-proxy-model-x", vm.Composer.SelectedModelId);
        }
        finally
        {
            fakeFactory.ConfigureNext = null;
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Delegate_to_device_with_tunnel_provider_forwards_matching_local_default_model_only()
    {
        var ct = TestContext.Current.CancellationToken;
        var settings = AppHost.Get<ISettingsStore>();
        var remoteHost = new StubDeviceRemoteHost();
        var tunnel = new LlmTunnelProviderMessage
        {
            GrantToken = "grant-1",
            DisplayName = "Local Tunnel",
            Protocol = "openaiResponses",
            Models =
            [
                new LlmTunnelModelMessage { Id = "gpt-6.2-sol", DisplayName = "GPT-6.2 Sol" },
                new LlmTunnelModelMessage { Id = "gpt-6.2-astra", DisplayName = "GPT-6.2 Astra" },
            ],
        };
        var remotes = new StubDeviceRemoteHosts("dev-1", "BuildBox", remoteHost, tunnel, "tunnel:p1");

        var dir = Directory.CreateTempSubdirectory("octopus-collab-device-model-").FullName;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir);
        var parent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Lead", Surface = AgentSurface.Gui };
        projects.AddItem(project, parent);

        using var mcpServer = new CollabMcpServer();
        using var coordinator = new CollabCoordinator(
            projects,
            AppHost.Get<IAgentCatalog>(),
            AppHost.Get<IAgentScanner>(),
            settings,
            mcpServer,
            remoteHostsFactory: () => remotes);
        coordinator.RegisterGuiSession(new FakeCallerBridge(parent.Id, "claude", parent.Title, dir));

        try
        {
            settings.Update(s =>
            {
                s.Agents.Collab.Devices["dev-1"] = new CollabDeviceOptions { Mentionable = true };
                s.Agents.Profiles["codex"] = new AgentProfile { Model = "gpt-6.2-astra" };
            });

            var matched = await coordinator.CallToolAsync(parent.Id, "delegate_task", new JsonObject
            {
                ["target"] = "codex",
                ["device"] = "dev-1",
                ["goal"] = "Use matching local default model on tunnel.",
                ["model"] = "",
            }, ct);
            Assert.Null(matched["isError"]);
            Assert.Equal("gpt-6.2-astra", remoteHost.CreatedItems[0].Model);

            settings.Update(s => s.Agents.Profiles["codex"] = new AgentProfile { Model = "unrelated-local-model" });
            var unmatched = await coordinator.CallToolAsync(parent.Id, "delegate_task", new JsonObject
            {
                ["target"] = "codex",
                ["device"] = "dev-1",
                ["goal"] = "Do not forward unrelated model to tunnel.",
                ["model"] = "default",
            }, ct);
            Assert.Null(unmatched["isError"]);
            Assert.Null(remoteHost.CreatedItems[1].Model);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }
}
