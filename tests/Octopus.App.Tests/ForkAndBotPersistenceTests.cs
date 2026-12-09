using System.Collections.Concurrent;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.Acp.Protocol;
using Octopus.Agents.Providers;
using Octopus.App.AgentGui;
using Octopus.App.Bots;
using Octopus.App.Bots.Remote;
using Octopus.App.Composition;
using Octopus.App.Remote;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class ForkAndBotPersistenceTests
{
    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            if (predicate()) return;
            await Task.Delay(15);
        }
        Dispatcher.UIThread.RunJobs();
        Assert.True(predicate(), "Timed out waiting for condition.");
    }

    private static void ConfigureForkableSession(FakeAcpSession session, string forkedSessionId = "sess-forked-1")
    {
        session.Initialized = new AcpInitializeResult
        {
            ProtocolVersion = 1,
            AgentCapabilities = new AcpAgentCapabilities
            {
                SessionCapabilities = new AcpSessionCapabilities { SupportsFork = true },
            },
        };
        session.ForkSessionHandler = (_, _, _, _) => Task.FromResult(new AcpSessionStartResult
        {
            Kind = "fork",
            SessionId = forkedSessionId,
        });
    }

    [AvaloniaFact, FreshApp]
    public async Task Fork_inherits_provider_backend_permission_effort_env_and_pins_instead_of_falling_back_to_cowork()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-fork-inherit-").FullName;
        var providers = AppHost.Get<IModelProviderService>();
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        var settings = AppHost.Get<ISettingsStore>();
        settings.Update(s => s.Agents.DefaultSurface = AgentSurface.Gui);

        var routin = await providers.SaveAsync(new ModelProviderRecord
        {
            Id = "routin-custom",
            Name = "Routin.ai",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "https://api.routin.example/anthropic",
            Models = [new ManagedModelSpec { Id = "claude-opus-5-5", Enabled = true, Tier = ModelSlotTier.Flagship }],
        }, "sk-routin-secret");

        fakeFactory.ConfigureNext = s => ConfigureForkableSession(s, "sess-forked-routin");

        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir, "fork-test");
        var opener = AppHost.Get<IItemOpener>();
        var tabs = AppHost.Get<ITabContentRegistry>();
        var item = opener.OpenAgent("claude", new AgentLaunchOptions
        {
            Surface = AgentSurface.Gui,
            BackendRef = AgentBackendRefs.Provider(routin.Id),
            BackendPinned = true,
            Model = "claude-opus-5-5",
            ModelPinned = true,
            Effort = "high",
            EffortPinned = true,
            Permission = PermissionModes.Full,
            Env = new Dictionary<string, string>(StringComparer.Ordinal) { ["CUSTOM_FLAG"] = "1" },
        })!;

        var view = Assert.IsType<AgentGuiTabView>(tabs.GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 960, Height = 640, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && vm.CanForkSession);

            await vm.ForkSessionAsync();

            var forkedItem = project.Items[^1];
            Assert.NotEqual(item.Id, forkedItem.Id);
            Assert.NotNull(forkedItem.Launch);
            Assert.Equal("sess-forked-routin", forkedItem.Launch!.SessionId);
            Assert.Equal(AgentBackendRefs.Provider(routin.Id), forkedItem.Launch.BackendRef);
            Assert.True(forkedItem.Launch.BackendPinned);
            Assert.Equal("claude-opus-5-5", forkedItem.Launch.Model);
            Assert.True(forkedItem.Launch.ModelPinned);
            Assert.Equal("high", forkedItem.Launch.Effort);
            Assert.True(forkedItem.Launch.EffortPinned);
            Assert.Equal(PermissionModes.Full, forkedItem.Launch.Permission);
            Assert.Equal("1", forkedItem.Launch.Env?["CUSTOM_FLAG"]);
        }
        finally
        {
            await vm.CloseAsync();
            vm.Dispose();
            await tabs.ReleaseAllAsync();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Fork_inherits_resolved_launched_backend_when_original_launch_omitted_backend_ref()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-fork-evidence-").FullName;
        var providers = AppHost.Get<IModelProviderService>();
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        var settings = AppHost.Get<ISettingsStore>();

        var routin = await providers.SaveAsync(new ModelProviderRecord
        {
            Id = "routin-profile-default",
            Name = "Routin Profile",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "https://api.routin.example/anthropic",
            Models = [new ManagedModelSpec { Id = "claude-opus-5-5", Enabled = true, Tier = ModelSlotTier.Flagship }],
        }, "sk-routin-profile");

        settings.Update(s =>
        {
            s.Agents.DefaultSurface = AgentSurface.Gui;
            s.Agents.Profiles["claude"] = new AgentProfile { DefaultBackend = AgentBackendRefs.Provider(routin.Id) };
        });

        fakeFactory.ConfigureNext = s => ConfigureForkableSession(s, "sess-forked-evidence");

        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir, "fork-evidence-test");
        var opener = AppHost.Get<IItemOpener>();
        var tabs = AppHost.Get<ITabContentRegistry>();
        var item = opener.OpenAgent("claude", new AgentLaunchOptions { Surface = AgentSurface.Gui })!;

        var view = Assert.IsType<AgentGuiTabView>(tabs.GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 960, Height = 640, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && vm.CanForkSession);

            await vm.ForkSessionAsync();

            var forkedItem = project.Items[^1];
            Assert.Equal("sess-forked-evidence", forkedItem.Launch?.SessionId);
            Assert.Equal(AgentBackendRefs.Provider(routin.Id), forkedItem.Launch?.BackendRef);
        }
        finally
        {
            await vm.CloseAsync();
            vm.Dispose();
            await tabs.ReleaseAllAsync();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Fork_and_continue_in_terminal_inside_bot_create_bot_chats_with_inherited_launch_options()
    {
        var projDir = Directory.CreateTempSubdirectory("octopus-fork-other-proj-").FullName;
        var providers = AppHost.Get<IModelProviderService>();
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        var settings = AppHost.Get<ISettingsStore>();
        settings.Update(s => s.Agents.DefaultSurface = AgentSurface.Gui);

        var routin = await providers.SaveAsync(new ModelProviderRecord
        {
            Id = "routin-bot",
            Name = "Routin Bot",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "https://api.routin.example/anthropic",
            Models = [new ManagedModelSpec { Id = "claude-opus-5-5", Enabled = true, Tier = ModelSlotTier.Flagship }],
        }, "sk-routin-bot");

        settings.Update(s => s.Agents.Profiles["claude"] = new AgentProfile { DefaultBackend = AgentBackendRefs.Provider(routin.Id) });
        fakeFactory.ConfigureNext = s => ConfigureForkableSession(s, "sess-bot-forked");

        var projects = AppHost.Get<IProjectService>();
        var unrelatedProject = projects.AddProject(projDir, "unrelated-project");
        var unrelatedCountBefore = unrelatedProject.Items.Count;

        var bots = AppHost.Get<IBotService>();
        var bot = bots.CreateBot(new NewBotRequest("CloudBot", "claude", "#3b82d6", "blank", null, Model: "claude-opus-5-5"));
        var backing = bots.GetBackingProject(bot);
        var homeItem = backing.Items.Single(i => i.Id == bot.HomeChatId);

        var tabs = AppHost.Get<ITabContentRegistry>();
        var view = Assert.IsType<AgentGuiTabView>(tabs.GetOrCreate(backing, homeItem));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 960, Height = 640, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && vm.CanForkSession);

            // Resolved backend must be persisted onto the Bot's home chat so restarts/reopens preserve it.
            var persistedHome = bots.Bots.Single(b => b.Id == bot.Id).Chats.Single(c => c.Id == bot.HomeChatId);
            Assert.Equal(AgentBackendRefs.Provider(routin.Id), persistedHome.BackendRef);

            await vm.ForkSessionAsync();

            // Must NOT leak into the unrelated regular project.
            Assert.Equal(unrelatedCountBefore, unrelatedProject.Items.Count);
            var forkedChat = bots.Bots.Single(b => b.Id == bot.Id).Chats
                .Single(c => string.Equals(c.AcpSessionId, "sess-bot-forked", StringComparison.Ordinal));
            Assert.Equal(AgentBackendRefs.Provider(routin.Id), forkedChat.BackendRef);
            Assert.Equal("claude-opus-5-5", forkedChat.Model);

            // ContinueInTerminal inside a Bot must also stay inside that Bot and inherit BackendRef.
            vm.ContinueInTerminalCommand.Execute(null);
            Assert.Equal(unrelatedCountBefore, unrelatedProject.Items.Count);
            var terminalChat = bots.Bots.Single(b => b.Id == bot.Id).Chats
                .Single(c => c.Surface == AgentSurface.Terminal);
            Assert.Equal(AgentBackendRefs.Provider(routin.Id), terminalChat.BackendRef);
        }
        finally
        {
            await vm.CloseAsync();
            vm.Dispose();
            await tabs.ReleaseAllAsync();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            try { Directory.Delete(projDir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Bot_chat_persists_runtime_model_effort_permission_and_restores_them_after_close_and_reopen()
    {
        var settings = AppHost.Get<ISettingsStore>();
        settings.Update(s => s.Agents.DefaultSurface = AgentSurface.Gui);
        var bots = AppHost.Get<IBotService>();
        var bot = bots.CreateBot(new NewBotRequest("PersistBot", "codex", "#22c55e", "blank", null));
        var chat = bots.CreateChat(bot.Id, "codex", "Task Chat", activate: true)!;

        Assert.True(bots.UpdateChatLaunch(chat.Id, c =>
        {
            c.Model = "gpt-6.2-astra";
            c.Effort = "low";
            c.Fast = true;
            c.Permission = PermissionModes.Full;
            c.BackendRef = AgentBackendRefs.Provider("routin-codex");
        }));

        bots.CloseChat(bot.Id, chat.Id);
        bots.OpenChat(bot.Id, chat.Id);

        var backing = bots.GetBackingProject(bots.Bots.Single(b => b.Id == bot.Id));
        var restoredItem = backing.Items.Single(i => i.Id == chat.Id);
        Assert.NotNull(restoredItem.Launch);
        Assert.Equal("gpt-6.2-astra", restoredItem.Launch!.Model);
        Assert.Equal("low", restoredItem.Launch.Effort);
        Assert.True(restoredItem.Launch.Fast);
        Assert.Equal(PermissionModes.Full, restoredItem.Launch.Permission);
        Assert.Equal(AgentBackendRefs.Provider("routin-codex"), restoredItem.Launch.BackendRef);
        await Task.CompletedTask;
    }

    [AvaloniaFact, FreshApp]
    public async Task Bot_chat_never_persists_anonymous_default_account_or_ephemeral_tunnel_backend_ref()
    {
        var settings = AppHost.Get<ISettingsStore>();
        settings.Update(s => s.Agents.DefaultSurface = AgentSurface.Gui);
        var bots = AppHost.Get<IBotService>();
        var bot = bots.CreateBot(new NewBotRequest("CleanBackendBot", "claude", "#3b82d6", "blank", null));
        var backing = bots.GetBackingProject(bot);
        var homeItem = backing.Items.Single(i => i.Id == bot.HomeChatId);

        // 1. Connecting on anonymous default fallback must NOT lock BotChat.BackendRef to "account:default".
        var tabs = AppHost.Get<ITabContentRegistry>();
        var view = Assert.IsType<AgentGuiTabView>(tabs.GetOrCreate(backing, homeItem));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 960, Height = 640, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready);
            var persistedHome = bots.Bots.Single(b => b.Id == bot.Id).Chats.Single(c => c.Id == bot.HomeChatId);
            Assert.Null(persistedHome.BackendRef);
        }
        finally
        {
            await vm.CloseAsync();
            vm.Dispose();
            await tabs.ReleaseAllAsync();
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }

        // 2. Creating a chat with an ephemeral tunnel ref must strip tunnel:* from persisted BotChat.BackendRef
        // while keeping the live transient TunnelProvider on the backing ProjectItem.
        var tunnelSpec = new RemoteTunnelProviderSpec
        {
            GrantToken = "grant-ephemeral",
            DisplayName = "Local Routin",
            Protocol = ProviderProtocol.Anthropic,
        };
        var tunnelChat = bots.CreateChat(bot.Id, "claude", "Tunnel Chat", activate: false, new AgentLaunchOptions
        {
            Surface = AgentSurface.Gui,
            BackendRef = AgentBackendRefs.Tunnel("grant-ephemeral"),
            TunnelProvider = tunnelSpec,
            TunnelLoopbackBaseUrl = "http://127.0.0.1:49999/anthropic",
        })!;
        var persistedTunnel = bots.Bots.Single(b => b.Id == bot.Id).Chats.Single(c => c.Id == tunnelChat.Id);
        Assert.Null(persistedTunnel.BackendRef);
        var liveTunnelItem = bots.GetBackingProject(bots.Bots.Single(b => b.Id == bot.Id)).Items.Single(i => i.Id == tunnelChat.Id);
        Assert.Same(tunnelSpec, liveTunnelItem.Launch?.TunnelProvider);
        Assert.Null(liveTunnelItem.Launch?.BackendRef);
    }

    [AvaloniaFact, FreshApp]
    public async Task Codex_resume_rematerializes_provider_home_and_ignores_stale_tunnel_home()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-codex-resume-").FullName;
        var providers = AppHost.Get<IModelProviderService>();
        var paths = AppHost.Get<IAppPaths>();
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        var settings = AppHost.Get<ISettingsStore>();
        settings.Update(s => s.Agents.DefaultSurface = AgentSurface.Gui);

        var routin = await providers.SaveAsync(new ModelProviderRecord
        {
            Id = "routin-codex-live",
            Name = "Routin Codex",
            Protocol = ProviderProtocol.OpenAIResponses,
            BaseUrl = "https://api.routin.example/v1",
            Models = [new ManagedModelSpec { Id = "gpt-6.2-astra", Enabled = true, Tier = ModelSlotTier.Flagship }],
        }, "sk-codex-live-key");

        // 1. Seed a Codex rollout inside provider-homes/codex/routin-codex-live with a STALE config.toml.
        var providerSessionId = "019d9999-aaaa-7bbb-cccc-111122223333";
        var providerHome = Path.Combine(paths.DataDirectory, "provider-homes", "codex", routin.Id);
        var providerSessionsDir = Path.Combine(providerHome, "sessions", "2026", "12", "09");
        Directory.CreateDirectory(providerSessionsDir);
        File.WriteAllText(Path.Combine(providerHome, "config.toml"), "base_url = \"http://127.0.0.1:1/stale\"\n");
        File.WriteAllText(Path.Combine(providerSessionsDir, $"rollout-2026-12-09T00-00-00-{providerSessionId}.jsonl"), "{}\n");

        // 2. Seed a second rollout inside a STALE ephemeral tunnel home (tunnel_deadgrant).
        var staleTunnelSessionId = "019d9999-aaaa-7bbb-cccc-444455556666";
        var staleTunnelHome = Path.Combine(paths.DataDirectory, "provider-homes", "codex", "tunnel_deadgrant");
        var staleTunnelSessionsDir = Path.Combine(staleTunnelHome, "sessions", "2026", "12", "09");
        Directory.CreateDirectory(staleTunnelSessionsDir);
        File.WriteAllText(Path.Combine(staleTunnelHome, "config.toml"), "base_url = \"http://127.0.0.1:1/t/deadgrant\"\n");
        File.WriteAllText(Path.Combine(staleTunnelSessionsDir, $"rollout-2026-12-09T00-00-00-{staleTunnelSessionId}.jsonl"), "{}\n");

        var created = new List<FakeAcpSession>();
        fakeFactory.ConfigureNext = s => created.Add(s);

        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir, "codex-resume");
        var tabs = AppHost.Get<ITabContentRegistry>();

        // Case A: resuming the provider-home session without BackendRef must re-materialize the provider (live key + fresh base_url).
        var itemProvider = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "codex",
            Title = "Codex Provider Resume",
            Surface = AgentSurface.Gui,
            AcpSessionId = providerSessionId,
        };
        projects.AddItem(project, itemProvider);
        var viewA = Assert.IsType<AgentGuiTabView>(tabs.GetOrCreate(project, itemProvider));
        var vmA = Assert.IsType<AgentGuiTabViewModel>(viewA.DataContext);
        var windowA = new Window { Width = 960, Height = 640, Content = viewA };
        windowA.Show();

        // Case B: resuming a stale tunnel_* rollout must NOT redirect CODEX_HOME to tunnel_deadgrant.
        var itemStaleTunnel = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "codex",
            Title = "Codex Stale Tunnel Resume",
            Surface = AgentSurface.Gui,
            AcpSessionId = staleTunnelSessionId,
        };
        projects.AddItem(project, itemStaleTunnel);
        var viewB = Assert.IsType<AgentGuiTabView>(tabs.GetOrCreate(project, itemStaleTunnel));
        var vmB = Assert.IsType<AgentGuiTabViewModel>(viewB.DataContext);
        var windowB = new Window { Width = 960, Height = 640, Content = viewB };
        windowB.Show();

        try
        {
            await WaitUntilAsync(() => vmA.State == AgentGuiState.Ready && vmB.State == AgentGuiState.Ready && created.Count == 2);

            var sessionA = created.Single(s => s.Plan.Environment.TryGetValue("CODEX_HOME", out var h) && string.Equals(h, providerHome, StringComparison.Ordinal));
            Assert.Equal("sk-codex-live-key", sessionA.Plan.Environment[ProviderMaterializer.ProviderKeyEnvName]);
            var rewrittenConfig = File.ReadAllText(Path.Combine(providerHome, "config.toml"));
            Assert.Contains("https://api.routin.example/v1", rewrittenConfig);

            var sessionB = created.Single(s => !ReferenceEquals(s, sessionA));
            Assert.NotEqual(staleTunnelHome, sessionB.Plan.Environment.GetValueOrDefault("CODEX_HOME"));
        }
        finally
        {
            await vmA.CloseAsync();
            await vmB.CloseAsync();
            vmA.Dispose();
            vmB.Dispose();
            await tabs.ReleaseAllAsync();
            windowA.Close();
            windowB.Close();
            Dispatcher.UIThread.RunJobs();
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task RemoteBotConversation_shows_reconnect_on_host_error_and_sends_reconnect_true()
    {
        var runtime = AppHost.Get<RemoteClientRuntime>();
        var identity = await AppHost.Get<RemoteIdentityProvider>().GetAsync();
        using var hostIdentity = DeviceIdentity.Create();
        var devices = new PairedPeerStore(null);
        devices.Add(identity.PublicKey, new DeviceDescription("Controller", DeviceKind.Desktop));
        var hostWorkspace = new ErroringBotHostWorkspace();
        await using var hostService = new RemoteHostService(
            hostIdentity,
            () => new DeviceDescription("CloudHost", DeviceKind.Desktop),
            devices,
            hostWorkspace,
            RemoteHostRuntime.Hello);

        runtime.Dial = (_, _) =>
        {
            var (device, host) = InMemoryTransport.CreatePair();
            _ = hostService.ServeAsync(host);
            return Task.FromResult<IMessageTransport>(device);
        };
        runtime.Hosts.Add(hostIdentity.PublicKey, new DeviceDescription("CloudHost", DeviceKind.Desktop), ["ws://192.0.2.55:47600/"]);

        using var vm = new RemoteBotConversationViewModel(runtime);
        try
        {
            var openTask = vm.OpenAsync(hostIdentity.Id, "bot-1", "chat-1", "Home Chat");
            await WaitUntilAsync(() => openTask.IsCompleted);
            await openTask;

            Assert.True(vm.IsConnected);
            Assert.Equal("ACP transport closed.", vm.ErrorText);
            Assert.True(vm.ShowReconnect);
            Assert.True(hostWorkspace.AttachCalls.TryDequeue(out var first));
            Assert.True(first.Reconnect);

            hostWorkspace.NextState = AcpStates.Ready;
            hostWorkspace.NextError = null;
            var reconnectTask = vm.ReconnectCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => reconnectTask.IsCompleted);
            await reconnectTask;

            Assert.True(hostWorkspace.AttachCalls.TryDequeue(out var second));
            Assert.True(second.Reconnect);
            Assert.Null(vm.ErrorText);
            Assert.False(vm.ShowReconnect);
        }
        finally
        {
            var disconnectTask = runtime.DisconnectAllAsync();
            await WaitUntilAsync(() => disconnectTask.IsCompleted);
            await disconnectTask;
        }
    }

    private sealed class ErroringBotHostWorkspace : IHostWorkspace
    {
        public ConcurrentQueue<(string ItemId, bool Reconnect)> AttachCalls { get; } = new();
        public string NextState { get; set; } = AcpStates.Error;
        public string? NextError { get; set; } = "ACP transport closed.";

        public HostInfoMessage Info => new() { Name = "CloudHost", Os = "linux", AppVersion = "1.0.3035", Home = "/home/octo" };
        public event Action? Changed { add { } remove { } }
        public event Action? AgentCatalogChanged { add { } remove { } }
        public event Action<ItemMessage>? ItemChanged { add { } remove { } }
        public Task<IReadOnlyList<AgentMessage>> ListAgentsAsync() => Task.FromResult<IReadOnlyList<AgentMessage>>(
            [new AgentMessage { Id = "codex", Name = "Codex", SupportsAcp = true, IsDefault = true, DefaultSurface = ItemSurfaces.Gui }]);
        public Task<IReadOnlyList<ProjectMessage>> ListProjectsAsync() => Task.FromResult<IReadOnlyList<ProjectMessage>>([]);
        public Task<IReadOnlyList<ItemMessage>> ListItemsAsync(string projectId) => Task.FromResult<IReadOnlyList<ItemMessage>>([]);
        public Task<ProjectMessage> CreateProjectAsync(CreateProjectMessage request) => throw new NotSupportedException();
        public Task<ItemMessage> CreateItemAsync(CreateItemMessage request) => throw new NotSupportedException();
        public Task RemoveItemAsync(string itemId) => throw new NotSupportedException();
        public Task RenameItemAsync(string itemId, string? title) => throw new NotSupportedException();
        public Task<ISessionAttachment> AttachAsync(string itemId, int columns, int rows, bool nativeSnapshot, bool claimSize, ISessionSink sink) => throw new NotSupportedException();
        public Task RestartAsync(string itemId) => throw new NotSupportedException();
        public Task<string> ResolveAsync(string path) => throw new NotSupportedException();
        public Task<IReadOnlyList<FileEntryMessage>> ListAsync(string directory) => throw new NotSupportedException();
        public Task<bool> ExistsAsync(string path) => throw new NotSupportedException();
        public Task<(byte[] Data, long Size)> ReadAsync(string path, long offset, int length) => throw new NotSupportedException();
        public Task WriteAsync(string path, string upload, byte[] data, bool last) => throw new NotSupportedException();
        public Task CreateFileAsync(string path) => throw new NotSupportedException();
        public Task CreateDirectoryAsync(string path) => throw new NotSupportedException();
        public Task RenameAsync(string path, string newPath) => throw new NotSupportedException();
        public Task DeleteAsync(string path, bool isDirectory) => throw new NotSupportedException();
        public Task<IDisposable> WatchAsync(string folder, Action changed) => throw new NotSupportedException();
        public Task<BrowseFolderResultMessage> BrowseFolderAsync(BrowseFolderMessage request) => throw new NotSupportedException();
        public Task<string> BrowseCreateDirectoryAsync(CreateBrowseFolderMessage request) => throw new NotSupportedException();
        public Task<string> GitAsync(string method, string arguments) => throw new NotSupportedException();

        public Task<BotChatMessage> OpenBotChatAsync(string botId, string chatId) =>
            Task.FromResult(new BotChatMessage { Id = chatId, Kind = "home", Title = "Home Chat", IsOpen = true });

        public Task<IAcpAttachment> AttachConversationAsync(string itemId, Action<AcpUpdateMessage> updated) =>
            AttachConversationAsync(itemId, updated, tunnelProvider: null, reconnect: false);

        public Task<IAcpAttachment> AttachConversationAsync(string itemId, Action<AcpUpdateMessage> updated, LlmTunnelProviderMessage? tunnelProvider, bool reconnect)
        {
            AttachCalls.Enqueue((itemId, reconnect));
            return Task.FromResult<IAcpAttachment>(new StubAttachment(new AcpSnapshotMessage
            {
                ItemId = itemId,
                Sequence = 1,
                State = NextState,
                ErrorText = NextError,
                AgentName = "Codex",
            }));
        }

        private sealed class StubAttachment(AcpSnapshotMessage snapshot) : IAcpAttachment
        {
            public AcpSnapshotMessage Snapshot { get; } = snapshot;
            public void Dispose() { }
        }
    }
}
