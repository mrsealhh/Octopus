using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Octopus.Agents;
using Octopus.Agents.Providers;
using Octopus.App.Activity;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Remote;
using Octopus.App.Services;
using Octopus.App.Settings;
using Octopus.App.Settings.Appearance;
using Octopus.App.Settings.Wallet;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Mcp;
using Octopus.Core.Usage;
using Octopus.Platform;
using Octopus.Remote.Client;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;
using Octopus.Storage;
using Octopus.Terminal;
using Octopus.Terminal.Avalonia;
using Xunit;

namespace Octopus.App.Tests.Settings;

public class SettingsMultiDeviceTests
{
    public SettingsMultiDeviceTests() => SettingsTestSupport.Reset();

    [Fact]
    public void Navigation_uses_dual_domain_five_group_layout_preserving_all_twenty_sections()
    {
        using var model = new SettingsViewModel(AppHost.Services);

        Assert.Equal(5, model.Groups.Count);
        Assert.Equal(3, model.Groups.Count(g => g.IsDeviceScoped));
        Assert.Equal(2, model.Groups.Count(g => !g.IsDeviceScoped));
        Assert.Equal(13, model.All.Count(s => s.IsDeviceScoped));
        Assert.Equal(6, model.All.Count(s => !s.IsDeviceScoped));
        Assert.Equal(19, model.All.Count());

        Assert.Equal(["agents", "providers", "mcp", "skills", "budget"], model.DeviceAi.Select(s => s.Key));
        Assert.Equal(["workspace-cleanup", "sandboxes", "terminal", "ssh", "plugins"], model.DeviceEnvironment.Select(s => s.Key));
        Assert.Equal(["general", "remote", "about"], model.DeviceSystem.Select(s => s.Key));
        Assert.Equal(["appearance", "shortcuts", "experiments"], model.ClientInterface.Select(s => s.Key));
        Assert.Equal(["account-devices", "wallet", "remote-hosts"], model.AccountAndLinks.Select(s => s.Key));
    }

    [AvaloniaFact]
    public void Switching_to_remote_device_scopes_device_pages_and_keeps_global_pages_local()
    {
        var remoteRuntime = AppHost.Get<RemoteClientRuntime>();
        using var peerIdentity = DeviceIdentity.Create();
        remoteRuntime.Hosts.Add(
            peerIdentity.PublicKey,
            new DeviceDescription("Office-Linux-Dev", DeviceKind.Desktop),
            ["ws://127.0.0.1:47600"]);

        using var model = new SettingsViewModel(AppHost.Services);
        Assert.True(model.HasMultipleDevices);
        Assert.Contains(model.Devices, d => d.HostId == peerIdentity.Id && d.Name == "Office-Linux-Dev");

        // Select remote offline peer on device-scoped section ("agents").
        model.SelectDeviceByKey(SettingsDeviceOption.RemoteKey(peerIdentity.Id));
        Assert.True(model.IsRemoteDeviceSelected);
        Assert.True(model.ShowRemoteContextBar);
        Assert.False(model.ShowGlobalScopeNotice);
        Assert.Same(model.RemoteSettings, model.Page);
        Assert.True(model.RemoteSettings.ShowOfflineGate);
        Assert.Contains("Office-Linux-Dev", model.Groups[0].Header);

        // Switching to client-local page ("appearance") keeps native local page + shows scope notice.
        model.Show("appearance");
        Assert.False(model.ShowRemoteContextBar);
        Assert.True(model.ShowGlobalScopeNotice);
        Assert.IsType<AppearanceSettingsViewModel>(model.Page);

        // Switching to account-global page ("wallet") also keeps native page + shows scope notice.
        model.Show("wallet");
        Assert.True(model.ShowGlobalScopeNotice);
        Assert.IsType<WalletSettingsViewModel>(model.Page);

        // Returning to device-scoped page restores RemoteDeviceSettingsViewModel.
        model.ReturnToRemoteDeviceSectionCommand.Execute(null);
        Assert.Equal("agents", model.Selected.Key);
        Assert.Same(model.RemoteSettings, model.Page);

        // Switching back to local computer restores native local pages.
        model.SwitchToLocalDeviceCommand.Execute(null);
        Assert.False(model.IsRemoteDeviceSelected);
        Assert.False(model.ShowRemoteContextBar);
        Assert.IsType<Octopus.App.Settings.Agents.AgentsSettingsViewModel>(model.Page);
    }

    [AvaloniaFact]
    public void Escape_closes_device_picker_popup_before_closing_settings_view()
    {
        var view = new SettingsView { InitialSection = "agents" };
        var window = new Window { Width = 1280, Height = 800, Content = view };
        var closed = false;
        view.CloseRequested += (_, _) => closed = true;

        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var vm = Assert.IsType<SettingsViewModel>(view.DataContext);
            vm.IsDevicePickerOpen = true;
            Dispatcher.UIThread.RunJobs();

            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();

            Assert.False(vm.IsDevicePickerOpen);
            Assert.False(closed);

            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();

            Assert.True(closed);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Remote_settings_view_model_edits_and_pushes_settings_over_real_host_rpc()
    {
        // Build an isolated in-memory remote host store & provider service.
        var remoteTempDir = Path.Combine(Path.GetTempPath(), "octopus-remote-settings-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(remoteTempDir);
        var remotePaths = new TempAppPaths(remoteTempDir);
        var remoteSettingsStore = new JsonSettingsStore(remotePaths);
        remoteSettingsStore.Update(s =>
        {
            s.Remote.DeviceName = "Cloud-Box";
            s.Remote.LanEnabled = true;
            s.Remote.RelayHostEnabled = true;
            s.Agents.DefaultSurface = AgentSurface.Terminal;
            s.Agents.DefaultPermission = PermissionModes.Default;
        });
        var remoteSecrets = new InMemorySecretStore();
        var remoteProviderService = new ModelProviderService(new JsonProviderStore(remotePaths), remoteSecrets);

        using var hostIdentity = DeviceIdentity.Create();
        using var clientIdentity = DeviceIdentity.Create();
        var hostPeers = new PairedPeerStore(null);
        hostPeers.Add(
            clientIdentity.PublicKey,
            new DeviceDescription("Controller-Mac", DeviceKind.Desktop));

        var workspace = new HostWorkspace(
            AppHost.Get<IProjectService>(),
            AppHost.Get<IItemLaunchService>(),
            AppHost.Get<ITerminalConnectionFactory>(),
            AppHost.Get<TerminalSessionRegistry>(),
            AppHost.Get<ITabContentRegistry>(),
            AppHost.Get<IItemActivityService>(),
            AppHost.Get<IAgentCatalog>(),
            new SettingsTestSupport.FakeScanner("claude", "codex"),
            remoteSettingsStore,
            AppHost.Get<IShellResolver>(),
            AppHost.Get<Octopus.FileSystem.IFileTreeService>(),
            AppHost.Get<Octopus.Git.IGitService>(),
            AppHost.Get<PathComparer>(),
            providers: remoteProviderService,
            appPaths: remotePaths);

        var hello = new HelloMessage
        {
            AppVersion = "1.4.2-test",
            Capabilities = [RemoteMethods.CapabilityWorkspace, RemoteMethods.CapabilityHostSettings],
        };
        await using var hostService = new RemoteHostService(
            hostIdentity,
            () => new DeviceDescription("Cloud-Box", DeviceKind.Cloud),
            hostPeers,
            workspace,
            hello);

        var (a, b) = InMemoryTransport.CreatePair();
        _ = hostService.ServeAsync(b);
        await using var client = await WaitOnUiAsync(RemoteHostClient.ConnectAsync(
            a,
            clientIdentity,
            new DeviceDescription("Controller-Mac", DeviceKind.Desktop),
            PeerExpectation.Paired(hostIdentity.PublicKey),
            hello));

        try
        {
            // Seed local providers & MCP servers for Push-from-Local sync test.
            var localSettings = AppHost.Get<ISettingsStore>();
            localSettings.Update(s =>
            {
                s.Agents.DefaultSurface = AgentSurface.Gui;
                s.Agents.DefaultPermission = PermissionModes.Full;
                s.Agents.McpServers.Add(new McpServerRecord
                {
                    Id = "mcp-github",
                    Name = "GitHub MCP",
                    Transport = McpTransportKinds.Stdio,
                    Command = "npx",
                    Args = ["-y", "@modelcontextprotocol/server-github"],
                    Enabled = true,
                });
            });
            var localProviders = AppHost.Get<IModelProviderService>();
            await localProviders.SaveAsync(new ModelProviderRecord
            {
                Id = "custom-anthropic",
                Name = "Anthropic Custom",
                Protocol = ProviderProtocol.Anthropic,
                BaseUrl = "https://api.anthropic.com",
                Enabled = true,
                AllowRemoteTunnel = true,
                Models = [new ManagedModelSpec { Id = "claude-sonnet-4-6", DisplayName = "Claude Sonnet 4.6" }],
            }, newApiKey: "sk-ant-test-secret");

            using var vm = new RemoteDeviceSettingsViewModel(
                remoteRuntime: null,
                cloud: null,
                localSettings: localSettings,
                localProviders: localProviders,
                switchToLocal: () => { },
                openLocalTerminal: () => { },
                openSyncFromLocal: () => { },
                clientOverride: id => id == hostIdentity.Id ? client : null);

            var targetDevice = new SettingsDeviceOption(
                key: SettingsDeviceOption.RemoteKey(hostIdentity.Id),
                hostId: hostIdentity.Id,
                kind: SettingsDeviceKind.Cloud,
                name: "Cloud-Box",
                subtitle: "Octopus Cloud · Running",
                statusBadge: "Cloud",
                isOnline: true,
                isConnecting: false,
                isHibernated: false,
                cloudMachineId: null,
                select: _ => { });

            vm.SetTarget(targetDevice, "agents");
            await WaitUntilAsync(() => vm.IsLoaded);

            Assert.Equal("Cloud-Box", vm.HostDeviceName);
            Assert.Equal("terminal", vm.DefaultSurface);
            Assert.True(vm.HostLanEnabled);
            Assert.True(vm.HostRelayHostEnabled);

            // Edit remote settings over RPC (agents, budget, workspaces, terminal, rename).
            var updated = await WaitOnUiAsync(vm.ApplyUpdateAsync(new UpdateHostSettingsMessage
            {
                DeviceName = "Cloud-Box-HK",
                DefaultSurface = "gui",
                DefaultPermission = PermissionModes.AcceptEdits,
                DefaultModel = "claude-sonnet-4-6",
                CollabDefaultIsolation = "worktree",
                WorkspaceRootDirectory = "/data/worktrees",
                CleanupDeleteMerged = true,
                ScrollbackLines = 25000,
                EnableShellIntegration = false,
                Budget = new HostBudgetSettingsMessage
                {
                    Enabled = true,
                    DailyLimitUsd = 20,
                    Action = UsageBudgetActions.FallbackModel,
                    FallbackModelId = "claude-haiku-4-5",
                },
            }));
            Assert.True(updated);

            Assert.Equal("Cloud-Box-HK", remoteSettingsStore.Current.Remote.DeviceName);
            Assert.Equal(AgentSurface.Gui, remoteSettingsStore.Current.Agents.DefaultSurface);
            Assert.Equal(PermissionModes.AcceptEdits, remoteSettingsStore.Current.Agents.DefaultPermission);
            Assert.Equal("claude-sonnet-4-6", remoteSettingsStore.Current.Agents.DefaultModel);
            Assert.Equal(CollabIsolationMode.Worktree, remoteSettingsStore.Current.Agents.Collab.DefaultIsolation);
            Assert.Equal("/data/worktrees", remoteSettingsStore.Current.Workspaces.RootDirectory);
            Assert.True(remoteSettingsStore.Current.WorkspaceCleanup.DeleteMerged);
            Assert.Equal(25000, remoteSettingsStore.Current.Terminal.ScrollbackLines);
            Assert.False(remoteSettingsStore.Current.Terminal.EnableShellIntegration);
            Assert.True(remoteSettingsStore.Current.UsageBudget.Enabled);
            Assert.Equal(20, remoteSettingsStore.Current.UsageBudget.DailyLimitUsd);
            Assert.Equal("claude-haiku-4-5", remoteSettingsStore.Current.UsageBudget.FallbackModelId);

            // Safety guardrail: remote updates can never turn off LanEnabled or RelayHostEnabled.
            Assert.True(remoteSettingsStore.Current.Remote.LanEnabled);
            Assert.True(remoteSettingsStore.Current.Remote.RelayHostEnabled);

            // Push local providers (with secret), MCP servers, and agent defaults to the remote host.
            var pushed = await WaitOnUiAsync(vm.PushFromLocalAsync(pushProviders: true, pushMcp: true, pushAgentDefaults: true));
            Assert.True(pushed);

            Assert.Contains(remoteProviderService.ListProviders(), p => p.Id == "custom-anthropic" && p.Name == "Anthropic Custom");
            Assert.Equal("sk-ant-test-secret", await remoteProviderService.ReadSecretAsync("custom-anthropic"));
            Assert.Contains(remoteSettingsStore.Current.Agents.McpServers, m => m.Id == "mcp-github" && m.Name == "GitHub MCP");
            Assert.Equal(PermissionModes.Full, remoteSettingsStore.Current.Agents.DefaultPermission);
        }
        finally
        {
            workspace.Dispose();
            try { Directory.Delete(remoteTempDir, recursive: true); } catch { }
        }
    }

    private static async Task<T> WaitOnUiAsync<T>(Task<T> task, int timeoutMs = 8000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!task.IsCompleted && Environment.TickCount64 < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5);
        }
        Assert.True(task.IsCompleted, "Timed out waiting for async remote settings task.");
        return await task;
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 8000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!predicate() && Environment.TickCount64 < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5);
        }
        Assert.True(predicate(), "Timed out waiting for expected state.");
    }

    [AvaloniaFact]
    public void Plugins_nav_entry_is_hidden_for_local_device_but_section_remains_navigable()
    {
        using var model = new SettingsViewModel(AppHost.Services);

        Assert.False(model.IsRemoteDeviceSelected);
        // The environment group in the nav never contains "plugins" for the local computer.
        foreach (var group in model.Groups)
        {
            Assert.DoesNotContain(group.Sections, s => s.Key == "plugins");
        }

        // Direct navigation (search, quick jump, deep links) still reaches the page.
        model.Show("plugins");
        Assert.Equal("plugins", model.Selected.Key);
    }

    [AvaloniaFact]
    public void Plugins_nav_entry_appears_for_remote_device_and_switching_back_to_local_redirects()
    {
        var remoteRuntime = AppHost.Get<RemoteClientRuntime>();
        using var peerIdentity = DeviceIdentity.Create();
        remoteRuntime.Hosts.Add(
            peerIdentity.PublicKey,
            new DeviceDescription("Office-Linux-Dev", DeviceKind.Desktop),
            ["ws://127.0.0.1:47600"]);

        using var model = new SettingsViewModel(AppHost.Services);
        model.SelectDeviceByKey(SettingsDeviceOption.RemoteKey(peerIdentity.Id));

        Assert.True(model.IsRemoteDeviceSelected);
        var environmentGroup = model.Groups.First(g => g.Sections.Any(s => s.Key == "plugins"));
        Assert.Contains(environmentGroup.Sections, s => s.Key == "plugins");

        model.Show("plugins");
        Assert.Equal("plugins", model.Selected.Key);

        // Switching back to the local computer leaves the hidden plugins page for a visible neighbor.
        model.SwitchToLocalDeviceCommand.Execute(null);
        Assert.False(model.IsRemoteDeviceSelected);
        Assert.NotEqual("plugins", model.Selected.Key);
        foreach (var group in model.Groups)
        {
            Assert.DoesNotContain(group.Sections, s => s.Key == "plugins");
        }
    }

    private sealed class TempAppPaths(string root) : IAppPaths
    {
        public string DataDirectory { get; } = root;
        public string CacheDirectory { get; } = Path.Combine(root, "cache");
        public string LogDirectory { get; } = Path.Combine(root, "logs");
    }

    private sealed class InMemorySecretStore : ISecretStore
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
        public bool IsAvailable => true;
        public Task<string?> GetAsync(string service, string account, CancellationToken cancellationToken = default) =>
            Task.FromResult(_values.TryGetValue($"{service}:{account}", out var value) ? value : null);
        public Task SetAsync(string service, string account, string secret, CancellationToken cancellationToken = default)
        {
            _values[$"{service}:{account}"] = secret;
            return Task.CompletedTask;
        }
        public Task DeleteAsync(string service, string account, CancellationToken cancellationToken = default)
        {
            _values.Remove($"{service}:{account}");
            return Task.CompletedTask;
        }
    }
}
