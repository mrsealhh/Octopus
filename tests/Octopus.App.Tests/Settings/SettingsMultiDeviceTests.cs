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
using TKCode.Arc;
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

            // Seed a CoWork provider and a read-only team provider on the remote host and reload.
            await remoteProviderService.SaveAsync(new ModelProviderRecord
            {
                Id = CoWorkProviderIds.Anthropic,
                Name = "CoWork (Anthropic)",
                Protocol = ProviderProtocol.Anthropic,
                BaseUrl = "http://127.0.0.1:43117",
                Enabled = true,
                Models = [new ManagedModelSpec { Id = "claude-sonnet-4-6" }],
            });
            await remoteProviderService.SaveAsync(new ModelProviderRecord
            {
                Id = TeamProviderIds.Anthropic("team-99"),
                Name = "Team Anthropic",
                Protocol = ProviderProtocol.Anthropic,
                BaseUrl = "https://team.internal",
                Source = TeamProviderIds.SourceTag,
                Enabled = true,
                Models = [new ManagedModelSpec { Id = "claude-opus-4-6" }],
            });

            vm.SetTarget(targetDevice, "providers");
            await WaitOnUiAsync(vm.LoadAsync());

            var customRow = Assert.Single(vm.Providers, p => p.Id == "custom-anthropic");
            var coworkRow = Assert.Single(vm.Providers, p => p.Id == CoWorkProviderIds.Anthropic);
            var teamRow = Assert.Single(vm.Providers, p => p.Id == TeamProviderIds.Anthropic("team-99"));

            Assert.True(customRow.CanEdit);
            Assert.True(customRow.CanDelete);
            Assert.True(customRow.HasSecret);
            Assert.True(coworkRow.CanEdit);
            Assert.True(coworkRow.IsCoWork);
            Assert.False(coworkRow.CanToggleTunnel);
            Assert.False(teamRow.CanEdit);
            Assert.False(teamRow.CanDelete);
            Assert.False(teamRow.CanToggleEnabled);

            // Render RemoteDeviceSettingsView with the inline provider edit panel expanded.
            customRow.ToggleEditCommand.Execute(null);
            Assert.True(customRow.IsEditing);
            Assert.Equal("Anthropic Custom", customRow.EditName);
            Assert.Equal("https://api.anthropic.com", customRow.EditBaseUrl);
            Assert.Equal("claude-sonnet-4-6", customRow.EditModelsText);

            var remoteView = new RemoteDeviceSettingsView { DataContext = vm };
            var window = new Window { Width = 1100, Height = 800, Content = remoteView };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            try
            {
                // Modify provider configuration through the inline row editor and save over RPC.
                customRow.EditName = "Anthropic Relay";
                customRow.EditProtocol = ProviderProtocolNames.Anthropic;
                customRow.EditBaseUrl = "https://relay.anthropic.test";
                customRow.EditApiKey = "sk-ant-updated";
                customRow.EditModelsText = "claude-sonnet-4-6, claude-opus-4-6";
                customRow.EditModelVendor = "anthropic";
                customRow.EditAuthEnvPreference = "ANTHROPIC_API_KEY";
                customRow.EditIsolateConfigDir = false;
                customRow.EditAllowRemoteTunnel = false;
                customRow.EditEnableAutoModeServer = true;

                await WaitOnUiAsync(customRow.SaveEditCommand.ExecuteAsync(null));
                Dispatcher.UIThread.RunJobs();
            }
            finally
            {
                window.Close();
            }

            var updatedRecord = remoteProviderService.Find("custom-anthropic");
            Assert.NotNull(updatedRecord);
            Assert.Equal("Anthropic Relay", updatedRecord!.Name);
            Assert.Equal("https://relay.anthropic.test", updatedRecord.BaseUrl);
            Assert.Equal("anthropic", updatedRecord.ModelVendor);
            Assert.Equal("ANTHROPIC_API_KEY", updatedRecord.AuthEnvPreference);
            Assert.False(updatedRecord.IsolateConfigDir);
            Assert.False(updatedRecord.AllowRemoteTunnel);
            Assert.True(updatedRecord.EnableAutoModeServer);
            Assert.Equal(["claude-sonnet-4-6", "claude-opus-4-6"], updatedRecord.Models.Select(m => m.Id));
            Assert.Equal("sk-ant-updated", await remoteProviderService.ReadSecretAsync("custom-anthropic"));

            // Clear API key via inline editor.
            var refreshedRow = Assert.Single(vm.Providers, p => p.Id == "custom-anthropic");
            refreshedRow.ToggleEditCommand.Execute(null);
            refreshedRow.ClearApiKey = true;
            await WaitOnUiAsync(refreshedRow.SaveEditCommand.ExecuteAsync(null));

            Assert.Null(await remoteProviderService.ReadSecretAsync("custom-anthropic"));
            var clearedRow = Assert.Single(vm.Providers, p => p.Id == "custom-anthropic");
            Assert.False(clearedRow.HasSecret);

            // Delete provider via two-step inline confirmation.
            clearedRow.ToggleEditCommand.Execute(null);
            clearedRow.RequestDeleteCommand.Execute(null);
            Assert.True(clearedRow.IsConfirmingDelete);
            await WaitOnUiAsync(clearedRow.ConfirmDeleteCommand.ExecuteAsync(null));

            Assert.Null(remoteProviderService.Find("custom-anthropic"));
            Assert.DoesNotContain(vm.Providers, p => p.Id == "custom-anthropic");
        }
        finally
        {
            workspace.Dispose();
            try { Directory.Delete(remoteTempDir, recursive: true); } catch { }
        }
    }

    private static async Task WaitOnUiAsync(Task task, int timeoutMs = 8000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!task.IsCompleted && Environment.TickCount64 < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5);
        }
        Assert.True(task.IsCompleted, "Timed out waiting for async remote settings task.");
        await task;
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

    [Fact]
    public async Task Remote_provider_row_preserves_models_when_older_host_omits_model_ids()
    {
        HostProviderUpsertMessage? captured = null;
        var row = new RemoteProviderRowViewModel(
            new HostProviderSummaryMessage
            {
                Id = "legacy-prov",
                Name = "Legacy Host Provider",
                Protocol = "OpenAIResponses",
                BaseUrl = "https://legacy.example/v1",
                Enabled = true,
                HasSecret = true,
                ModelCount = 12,
                ModelIds = [],
                AllowRemoteTunnel = true,
            },
            [new SelectOption(ProviderProtocolNames.OpenAIResponses, "OpenAI Responses")],
            [new SelectOption("ANTHROPIC_AUTH_TOKEN", "ANTHROPIC_AUTH_TOKEN")],
            (_, _) => Task.CompletedTask,
            (_, _) => Task.CompletedTask,
            _ => { },
            upsert =>
            {
                captured = upsert;
                return Task.FromResult(true);
            },
            (_, _) => Task.FromResult(true));

        Assert.True(row.HasLegacyMissingModels);
        Assert.Equal(ProviderProtocolNames.OpenAIResponses, row.Protocol);

        row.ToggleEditCommand.Execute(null);
        row.EditBaseUrl = "https://updated.example/v1";
        await row.SaveEditCommand.ExecuteAsync(null);

        Assert.NotNull(captured);
        Assert.Equal("legacy-prov", captured!.Id);
        Assert.Equal("https://updated.example/v1", captured.BaseUrl);
        Assert.False(captured.ReplaceModels);
        Assert.Empty(captured.ModelIds);
        Assert.Null(captured.Models);
        Assert.Null(captured.ApiKey);
        Assert.Null(captured.ClearApiKey);
    }

    [AvaloniaFact]
    public async Task Remote_cowork_provider_can_disable_individual_models_over_rpc_and_preserve_them_in_editor()
    {
        var remoteTempDir = Path.Combine(Path.GetTempPath(), "octopus-remote-cowork-models-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(remoteTempDir);
        var remotePaths = new TempAppPaths(remoteTempDir);
        var remoteSettingsStore = new JsonSettingsStore(remotePaths);
        remoteSettingsStore.Update(s =>
        {
            s.Remote.DeviceName = "Cloud-CoWork";
            s.Remote.RelayHostEnabled = true;
        });
        var remoteProviderService = new ModelProviderService(new JsonProviderStore(remotePaths), new InMemorySecretStore());
        await remoteProviderService.SaveAsync(new ModelProviderRecord
        {
            Id = CoWorkProviderIds.Anthropic,
            Name = "CoWork (Anthropic)",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "http://127.0.0.1:43117",
            Enabled = true,
            AllowRemoteTunnel = true,
            Models =
            [
                new ManagedModelSpec { Id = "claude-opus-4-6", DisplayName = "Claude Opus 4.6", Enabled = true, Tier = ModelSlotTier.Flagship },
                new ManagedModelSpec { Id = "claude-sonnet-4-6", DisplayName = "Claude Sonnet 4.6", Enabled = true, Tier = ModelSlotTier.Balanced },
                new ManagedModelSpec { Id = "deepseek-chat", DisplayName = "DeepSeek Chat", Enabled = true, Tier = ModelSlotTier.None },
            ],
        });

        using var hostIdentity = DeviceIdentity.Create();
        using var clientIdentity = DeviceIdentity.Create();
        var hostPeers = new PairedPeerStore(null);
        hostPeers.Add(clientIdentity.PublicKey, new DeviceDescription("Controller-Mac", DeviceKind.Desktop));

        var workspace = new HostWorkspace(
            AppHost.Get<IProjectService>(),
            AppHost.Get<IItemLaunchService>(),
            AppHost.Get<ITerminalConnectionFactory>(),
            AppHost.Get<TerminalSessionRegistry>(),
            AppHost.Get<ITabContentRegistry>(),
            AppHost.Get<IItemActivityService>(),
            AppHost.Get<IAgentCatalog>(),
            new SettingsTestSupport.FakeScanner("claude"),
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
            () => new DeviceDescription("Cloud-CoWork", DeviceKind.Cloud),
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
            using var vm = new RemoteDeviceSettingsViewModel(
                remoteRuntime: null,
                cloud: null,
                localSettings: AppHost.Get<ISettingsStore>(),
                localProviders: AppHost.Get<IModelProviderService>(),
                switchToLocal: () => { },
                openLocalTerminal: () => { },
                openSyncFromLocal: () => { },
                clientOverride: id => id == hostIdentity.Id ? client : null);

            var targetDevice = new SettingsDeviceOption(
                key: SettingsDeviceOption.RemoteKey(hostIdentity.Id),
                hostId: hostIdentity.Id,
                kind: SettingsDeviceKind.Cloud,
                name: "Cloud-CoWork",
                subtitle: "Octopus Cloud · Running",
                statusBadge: "Cloud",
                isOnline: true,
                isConnecting: false,
                isHibernated: false,
                cloudMachineId: null,
                select: _ => { });

            vm.SetTarget(targetDevice, "providers");
            await WaitUntilAsync(() => vm.IsLoaded);

            var coworkRow = Assert.Single(vm.Providers, p => p.Id == CoWorkProviderIds.Anthropic);
            coworkRow.ToggleEditCommand.Execute(null);
            Assert.Equal(3, coworkRow.EditModels.Count);
            Assert.Equal("3 / 3", coworkRow.EnabledModelsCountText);

            var remoteView = new RemoteDeviceSettingsView { DataContext = vm };
            var window = new Window { Width = 1100, Height = 800, Content = remoteView };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            try
            {
                var deepseekRow = Assert.Single(coworkRow.EditModels, m => m.Id == "deepseek-chat");
                deepseekRow.IsEnabled = false;
                Assert.Equal("2 / 3", coworkRow.EnabledModelsCountText);

                await WaitOnUiAsync(coworkRow.SaveEditCommand.ExecuteAsync(null));
                Dispatcher.UIThread.RunJobs();
            }
            finally
            {
                window.Close();
            }

            var stored = remoteProviderService.Find(CoWorkProviderIds.Anthropic);
            Assert.NotNull(stored);
            Assert.True(stored!.AllowRemoteTunnel);
            Assert.Equal(3, stored.Models.Count);
            Assert.True(Assert.Single(stored.Models, m => m.Id == "claude-opus-4-6").Enabled);
            Assert.True(Assert.Single(stored.Models, m => m.Id == "claude-sonnet-4-6").Enabled);
            Assert.False(Assert.Single(stored.Models, m => m.Id == "deepseek-chat").Enabled);

            var refreshedRow = Assert.Single(vm.Providers, p => p.Id == CoWorkProviderIds.Anthropic);
            Assert.Contains("2/3", refreshedRow.Subtitle, StringComparison.Ordinal);
            refreshedRow.ToggleEditCommand.Execute(null);
            Assert.Equal("2 / 3", refreshedRow.EnabledModelsCountText);
            Assert.False(Assert.Single(refreshedRow.EditModels, m => m.Id == "deepseek-chat").IsEnabled);

            // Bulk disable & enable commands work on filtered models.
            refreshedRow.DisableAllModelsCommand.Execute(null);
            Assert.Equal("0 / 3", refreshedRow.EnabledModelsCountText);
            refreshedRow.EnableAllModelsCommand.Execute(null);
            Assert.Equal("3 / 3", refreshedRow.EnabledModelsCountText);

            // Adding a custom model appends it as enabled.
            refreshedRow.NewEditModelId = "claude-haiku-4-5";
            refreshedRow.AddEditModelCommand.Execute(null);
            Assert.Equal("4 / 4", refreshedRow.EnabledModelsCountText);
            Assert.Contains(refreshedRow.EditModels, m => m.Id == "claude-haiku-4-5" && m.IsEnabled);
        }
        finally
        {
            workspace.Dispose();
            try { Directory.Delete(remoteTempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Remote_provider_row_disables_models_on_older_host_that_only_returns_model_ids()
    {
        HostProviderUpsertMessage? captured = null;
        var row = new RemoteProviderRowViewModel(
            new HostProviderSummaryMessage
            {
                Id = CoWorkProviderIds.Anthropic,
                Name = "CoWork (Anthropic)",
                Protocol = ProviderProtocolNames.Anthropic,
                BaseUrl = "http://127.0.0.1:43117",
                Enabled = true,
                HasSecret = false,
                ModelCount = 2,
                ModelIds = ["claude-sonnet-4-6", "deepseek-chat"],
                Models = [],
                AllowRemoteTunnel = true,
            },
            [new SelectOption(ProviderProtocolNames.Anthropic, "Anthropic")],
            [new SelectOption("ANTHROPIC_AUTH_TOKEN", "ANTHROPIC_AUTH_TOKEN")],
            (_, _) => Task.CompletedTask,
            (_, _) => Task.CompletedTask,
            _ => { },
            upsert =>
            {
                captured = upsert;
                return Task.FromResult(true);
            },
            (_, _) => Task.FromResult(true));

        Assert.False(row.HasLegacyMissingModels);
        row.ToggleEditCommand.Execute(null);
        Assert.Equal(2, row.EditModels.Count);

        var deepseek = Assert.Single(row.EditModels, m => m.Id == "deepseek-chat");
        deepseek.IsEnabled = false;
        await row.SaveEditCommand.ExecuteAsync(null);

        Assert.NotNull(captured);
        Assert.True(captured!.ReplaceModels);
        Assert.Equal(["claude-sonnet-4-6"], captured.ModelIds);
        Assert.NotNull(captured.Models);
        Assert.True(Assert.Single(captured.Models!, m => m.Id == "claude-sonnet-4-6").Enabled);
        Assert.False(Assert.Single(captured.Models!, m => m.Id == "deepseek-chat").Enabled);
    }

    [AvaloniaFact]
    public async Task Switching_to_online_remote_device_on_agents_section_does_not_trigger_update_storm()
    {
        var remoteTempDir = Path.Combine(Path.GetTempPath(), "octopus-remote-repro-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(remoteTempDir);
        var remotePaths = new TempAppPaths(remoteTempDir);
        var remoteSettingsStore = new JsonSettingsStore(remotePaths);
        remoteSettingsStore.Update(s =>
        {
            s.Remote.DeviceName = "Cloud-Repro";
            s.Remote.RelayHostEnabled = true;
            s.Agents.DefaultSurface = AgentSurface.Gui;
            s.Agents.DefaultPermission = PermissionModes.Default;
        });
        var remoteProviderService = new ModelProviderService(new JsonProviderStore(remotePaths), new InMemorySecretStore());
        await remoteProviderService.SaveAsync(new ModelProviderRecord
        {
            Id = "custom-anthropic",
            Name = "Anthropic Custom",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "https://api.anthropic.com",
            Enabled = true,
            Models = [new ManagedModelSpec { Id = "claude-sonnet-4-6" }],
        });

        var updateCount = 0;
        remoteSettingsStore.Changed += (_, _) => Interlocked.Increment(ref updateCount);

        using var hostIdentity = DeviceIdentity.Create();
        using var clientIdentity = DeviceIdentity.Create();
        var hostPeers = new PairedPeerStore(null);
        hostPeers.Add(clientIdentity.PublicKey, new DeviceDescription("Controller-Mac", DeviceKind.Desktop));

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
            () => new DeviceDescription("Cloud-Repro", DeviceKind.Cloud),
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
            using var vm = new RemoteDeviceSettingsViewModel(
                remoteRuntime: null,
                cloud: null,
                localSettings: AppHost.Get<ISettingsStore>(),
                localProviders: AppHost.Get<IModelProviderService>(),
                switchToLocal: () => { },
                openLocalTerminal: () => { },
                openSyncFromLocal: () => { },
                clientOverride: id => id == hostIdentity.Id ? client : null);

            var targetDevice = new SettingsDeviceOption(
                key: SettingsDeviceOption.RemoteKey(hostIdentity.Id),
                hostId: hostIdentity.Id,
                kind: SettingsDeviceKind.Cloud,
                name: "Cloud-Repro",
                subtitle: "Octopus Cloud · Running",
                statusBadge: "Cloud",
                isOnline: true,
                isConnecting: false,
                isHibernated: false,
                cloudMachineId: null,
                select: _ => { });

            var remoteView = new RemoteDeviceSettingsView { DataContext = vm };
            var window = new Window { Width = 1100, Height = 800, Content = remoteView };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            try
            {
                vm.SetTarget(targetDevice, "agents");
                await WaitUntilAsync(() => vm.IsLoaded);

                for (var i = 0; i < 10; i++)
                {
                    Dispatcher.UIThread.RunJobs();
                    await Task.Delay(15, TestContext.Current.CancellationToken);
                }

                // Loading the agents section with 60+ rows (most without managed providers) must not
                // trigger SelectingItemsControl SelectedValue=null writeback loops.
                Assert.True(vm.Agents.Count > 10);
                Assert.Equal(0, Volatile.Read(ref updateCount));

                // Explicit user backend selection still saves cleanly (exactly one update, no loop).
                var claudeRow = Assert.Single(vm.Agents, row => row.Id == "claude");
                Assert.True(claudeRow.HasProviderOptions);
                var expectedRef = AgentBackendRefs.Provider("custom-anthropic");
                claudeRow.SelectedBackendRef = expectedRef;
                await WaitUntilAsync(() => remoteSettingsStore.Current.Agents.ProfileOf("claude").DefaultBackend == expectedRef);
                for (var i = 0; i < 6; i++)
                {
                    Dispatcher.UIThread.RunJobs();
                    await Task.Delay(15, TestContext.Current.CancellationToken);
                }
                Assert.Equal(1, Volatile.Read(ref updateCount));

                // Simulated SelectingItemsControl null writeback (e.g. during detach/reset) must be ignored.
                var refreshedClaude = Assert.Single(vm.Agents, row => row.Id == "claude");
                refreshedClaude.SelectedBackendRef = null;
                for (var i = 0; i < 4; i++)
                {
                    Dispatcher.UIThread.RunJobs();
                    await Task.Delay(15, TestContext.Current.CancellationToken);
                }
                Assert.Equal(1, Volatile.Read(ref updateCount));
                Assert.Equal(expectedRef, remoteSettingsStore.Current.Agents.ProfileOf("claude").DefaultBackend);

                // Explicit switch back to "Default provider" ("") clears the remote backend override cleanly.
                refreshedClaude.SelectedBackendRef = "";
                await WaitUntilAsync(() => remoteSettingsStore.Current.Agents.ProfileOf("claude").DefaultBackend is null);
                for (var i = 0; i < 6; i++)
                {
                    Dispatcher.UIThread.RunJobs();
                    await Task.Delay(15, TestContext.Current.CancellationToken);
                }
                Assert.Equal(2, Volatile.Read(ref updateCount));
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            workspace.Dispose();
            try { Directory.Delete(remoteTempDir, recursive: true); } catch { }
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
