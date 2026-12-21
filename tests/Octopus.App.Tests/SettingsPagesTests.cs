using AwAUI;
using AwAUI.UI;
using Octopus.Agents.Providers;
using Octopus.App.Import;
using Octopus.App.Settings;
using Octopus.App.Settings.Appearance;
using Octopus.App.Settings.Budget;
using Octopus.App.Settings.General;
using Octopus.App.Settings.Mcp;
using Octopus.App.Settings.Plugins;
using Octopus.App.Settings.Providers;
using Octopus.App.Settings.Remote;
using Octopus.App.Settings.Sandboxes;
using Octopus.App.Settings.Ssh;
using Octopus.App.Settings.Wallet;
using Octopus.Core.Agents;
using Octopus.Core.Mcp;
using Octopus.Core.Plugins;
using Octopus.Core.Sandboxes;
using Octopus.Core.Settings;
using Octopus.Core.Updates;
using Octopus.Platform;
using Octopus.Ssh;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class SettingsPagesTests
{
    [Fact]
    public async Task Providers_page_has_no_fake_rows_and_persists_crud_to_provider_and_secret_stores()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        var providerStore = new InMemoryProviderStore();
        var secretStore = new MemorySecretStore();
        var importRequested = 0;

        var page = new AwProvidersPageView
        {
            Settings = session.Settings,
            ProviderStore = providerStore,
            SecretStore = secretStore,
            OnImportDeepLinkRequested = () => importRequested++,
        };

        using var handle = session.MountNode(page, new Size(920, 720));

        // 0 fake providers when store is empty.
        Assert.Equal(0, page.ProviderCount);
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "providers-empty-state"));
        var initialText = CollectText(handle.Root.RootElement);
        Assert.DoesNotContain("api.example.com", initialText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("OpenRouter Aggregator", initialText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Anthropic Official", initialText, StringComparison.OrdinalIgnoreCase);

        // Save persists metadata to IProviderStore and API key strictly to ISecretStore.
        var saved = page.SaveProvider(
            "My Gateway",
            ProviderProtocol.Anthropic,
            "https://gateway.internal.test/v1",
            apiKey: "sk-ant-real-secret-1234",
            modelsCsv: "claude-sonnet-4-5, claude-opus-4-5",
            allowRemoteTunnel: true);
        Assert.True(saved);
        session.PumpFrames(2);

        Assert.Equal(1, page.ProviderCount);
        Assert.Single(providerStore.Current.Providers);
        var record = providerStore.Current.Providers[0];
        Assert.Equal("My Gateway", record.Name);
        Assert.Equal(ProviderProtocol.Anthropic, record.Protocol);
        Assert.Equal("https://gateway.internal.test/v1", record.BaseUrl);
        Assert.Equal(2, record.Models.Count);
        Assert.True(record.Enabled);
        Assert.Null(FindBySlot(handle.Root.RootElement, "providers-empty-state"));
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "provider-row"));

        var storedSecret = await secretStore.GetAsync(ModelProviderService.SecretServiceName, record.Id, ct);
        Assert.Equal("sk-ant-real-secret-1234", storedSecret);

        // Toggle enabled persists to IProviderStore.
        page.ToggleProvider(record.Id, false);
        session.PumpFrames(2);
        Assert.False(providerStore.Current.Providers[0].Enabled);

        // Delete removes from IProviderStore and restores clean empty state.
        page.RemoveProvider(record.Id);
        session.PumpFrames(2);
        Assert.Equal(0, page.ProviderCount);
        Assert.Empty(providerStore.Current.Providers);
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "providers-empty-state"));
        Assert.Equal(0, importRequested);
    }

    [Fact]
    public void Mcp_page_has_no_fake_rows_and_persists_to_settings_store()
    {
        using var session = AwTestApp.Fresh();
        var page = new AwMcpPageView { Settings = session.Settings };
        using var handle = session.MountNode(page, new Size(920, 720));

        // 0 fake servers when settings store is empty.
        Assert.Equal(0, page.ServerCount);
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "mcp-empty-state"));
        var emptyText = CollectText(handle.Root.RootElement);
        Assert.DoesNotContain("mcp.context7.com", emptyText, StringComparison.OrdinalIgnoreCase);

        // Add stdio and http servers -> persisted into AppSettingsModel.Agents.McpServers.
        Assert.True(page.AddServer("local-fs", McpTransportKinds.Stdio, "npx -y @modelcontextprotocol/server-filesystem ."));
        Assert.True(page.AddServer("docs-http", McpTransportKinds.Http, "https://docs.internal.test/mcp"));
        session.PumpFrames(2);

        Assert.Equal(2, page.ServerCount);
        Assert.Equal(2, session.Settings.Current.Agents.McpServers.Count);
        var stdioSrv = session.Settings.Current.Agents.McpServers[0];
        Assert.Equal("local-fs", stdioSrv.Name);
        Assert.Equal("npx", stdioSrv.Command);
        Assert.Equal(["-y", "@modelcontextprotocol/server-filesystem", "."], stdioSrv.Args);
        var httpSrv = session.Settings.Current.Agents.McpServers[1];
        Assert.Equal("https://docs.internal.test/mcp", httpSrv.Url);

        // Toggle enabled & remove persist back to ISettingsStore.
        page.ToggleServer(stdioSrv.Id, false);
        session.PumpFrames(2);
        Assert.False(session.Settings.Current.Agents.McpServers[0].Enabled);

        page.RemoveServer(stdioSrv.Id);
        page.RemoveServer(httpSrv.Id);
        session.PumpFrames(2);
        Assert.Equal(0, page.ServerCount);
        Assert.Empty(session.Settings.Current.Agents.McpServers);
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "mcp-empty-state"));
    }

    [Fact]
    public void Plugins_page_reads_and_toggles_real_plugin_state_store_without_fake_entries()
    {
        using var session = AwTestApp.Fresh();
        using var pluginStore = new JsonPluginStateStore(session.Paths);
        pluginStore.Load();

        var page = new AwPluginsPageView
        {
            Settings = session.Settings,
            PluginStateStore = pluginStore,
        };
        using var handle = session.MountNode(page, new Size(920, 720));

        // 0 fake plugins when store is empty.
        Assert.Equal(0, page.PluginCount);
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "plugins-empty-state"));
        var emptyText = CollectText(handle.Root.RootElement);
        Assert.DoesNotContain("Telegram Bot Bridge", emptyText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Feishu / Lark Bridge", emptyText, StringComparison.OrdinalIgnoreCase);

        // Permissions tab also shows clean empty state with no fake grants.
        page.SelectTab("permissions");
        session.PumpFrames(2);
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "plugins-permissions-empty-state"));

        // Seed a real plugin entry with a permission grant in IPluginStateStore.
        pluginStore.Update(doc =>
        {
            doc.Plugins["acme.custom-tool"] = new PluginRecord
            {
                Enabled = true,
                Version = "1.2.3",
                Source = PluginSource.File,
                Grants = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["storage:kv"] = "granted",
                },
            };
        });
        session.PumpFrames(2);

        page.SelectTab("installed");
        session.PumpFrames(2);
        Assert.Equal(1, page.PluginCount);
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "plugin-row"));
        Assert.Single(page.PermissionEntries);

        // Toggling plugin enabled state persists to IPluginStateStore.
        page.TogglePlugin("acme.custom-tool", false);
        session.PumpFrames(2);
        Assert.False(pluginStore.Current.Plugins["acme.custom-tool"].Enabled);
    }

    [Fact]
    public void Ssh_and_remote_hosts_pages_have_zero_fake_hosts_and_ssh_persists_to_catalog()
    {
        using var session = AwTestApp.Fresh();
        Directory.CreateDirectory(session.Paths.Home);
        var sshCatalog = new SshHostCatalog(session.Paths.Home);

        var sshPage = new AwSshPageView
        {
            Settings = session.Settings,
            SshHostCatalog = sshCatalog,
        };
        using (var sshHandle = session.MountNode(sshPage, new Size(920, 720)))
        {
            Assert.Equal(0, sshPage.HostCount);
            Assert.NotNull(FindBySlot(sshHandle.Root.RootElement, "ssh-empty-state"));
            var sshText = CollectText(sshHandle.Root.RootElement);
            Assert.DoesNotContain("192.168.", sshText, StringComparison.Ordinal);
            Assert.DoesNotContain("ubuntu@", sshText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("dev-box", sshText, StringComparison.OrdinalIgnoreCase);

            // Adding a host writes cleanly into isolated temp ~/.ssh/config and reloads.
            Assert.True(sshPage.AddHost("build-node", "10.20.30.40", "ci", "2222"));
            session.PumpFrames(2);
            Assert.Equal(1, sshPage.HostCount);
            Assert.Single(sshCatalog.Current.Hosts);
            Assert.Equal("build-node", sshCatalog.Current.Hosts[0].Alias);

            // Removing the host updates ~/.ssh/config and restores empty state.
            sshPage.RemoveHost("build-node");
            session.PumpFrames(2);
            Assert.Equal(0, sshPage.HostCount);
            Assert.Empty(sshCatalog.Current.Hosts);
            Assert.NotNull(FindBySlot(sshHandle.Root.RootElement, "ssh-empty-state"));
        }

        var remotePage = new AwRemoteHostsPageView { Settings = session.Settings };
        using var remoteHandle = session.MountNode(remotePage, new Size(920, 720));
        Assert.Equal(0, remotePage.HostCount);
        Assert.NotNull(FindBySlot(remoteHandle.Root.RootElement, "remote-hosts-empty-state"));
        var remoteText = CollectText(remoteHandle.Root.RootElement);
        Assert.DoesNotContain("192.168.", remoteText, StringComparison.Ordinal);
        Assert.DoesNotContain("hk-free-01", remoteText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Sandboxes_page_persists_default_policy_and_custom_profiles_to_sandbox_store()
    {
        using var session = AwTestApp.Fresh();
        var sandboxStore = new InMemorySandboxStore();
        var page = new AwSandboxesPageView
        {
            Settings = session.Settings,
            SandboxStore = sandboxStore,
        };
        using var handle = session.MountNode(page, new Size(920, 720));

        Assert.Equal(0, page.ProfileCount);
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "sandboxes-empty-state"));

        page.SetDefaultImage("ubuntu:24.04");
        page.SetNetworkPolicy(SandboxNetworkPolicy.Deny);
        page.SetMemoryLimitGb(8);
        page.SetBlockSensitiveMounts(true);
        session.PumpFrames(2);

        Assert.Single(sandboxStore.Current.Profiles);
        var defaultProfile = sandboxStore.Current.Profiles[0];
        Assert.Equal("ubuntu:24.04", defaultProfile.Image);
        Assert.Equal(SandboxNetworkPolicy.Deny, defaultProfile.NetworkPolicy);
        Assert.Equal(8192, defaultProfile.Resources.MemoryMb);
        Assert.True(defaultProfile.MountPolicy.BlockSensitiveHostPaths);
        Assert.Equal(defaultProfile.Id, sandboxStore.Current.DefaultProfileId);

        Assert.True(page.AddProfile("Podman Dev", SandboxProviderKind.Podman, "node:22-bookworm"));
        session.PumpFrames(2);
        Assert.Equal(2, page.ProfileCount);
        Assert.Equal(2, sandboxStore.Current.Profiles.Count);
    }

    [Fact]
    public void General_appearance_budget_and_wallet_pages_bind_cleanly_without_fake_metrics()
    {
        using var session = AwTestApp.Fresh();

        var general = new AwGeneralPageView { Settings = session.Settings };
        using (var genHandle = session.MountNode(general, new Size(920, 720)))
        {
            general.SetCloseAction(TrayCloseActions.MinimizeToTray);
            general.SetUpdateMode(UpdateSettingValues.Notify);
            general.SetUpdateChannel(UpdateSettingValues.Preview);
            session.PumpFrames(2);

            Assert.Equal(TrayCloseActions.MinimizeToTray, session.Settings.Current.Tray.CloseAction);
            Assert.True(session.Settings.Current.Tray.CloseToTray);
            Assert.Equal(UpdateSettingValues.Notify, session.Settings.Current.Updates.Mode);
            Assert.Equal(UpdateSettingValues.Preview, session.Settings.Current.Updates.Channel);
            Assert.NotNull(FindBySlot(genHandle.Root.RootElement, "settings-general-page"));
        }

        var appearance = new AwAppearancePageView
        {
            ThemeService = session.ThemeService,
            Settings = session.Settings,
        };
        using (var appHandle = session.MountNode(appearance, new Size(920, 720)))
        {
            appearance.SelectLayoutPreset(WorkbenchLayoutPresets.Codex);
            session.PumpFrames(2);
            Assert.Equal(WorkbenchLayoutPresets.Codex, session.Settings.Current.Layout.Preset);
            Assert.False(session.Settings.Current.Layout.ShowActivityBar);
            Assert.NotNull(FindBySlot(appHandle.Root.RootElement, "settings-appearance-page"));
        }

        var budget = new AwBudgetPageView { Settings = session.Settings };
        using (var budgetHandle = session.MountNode(budget, new Size(920, 720)))
        {
            var budgetText = CollectText(budgetHandle.Root.RootElement);
            Assert.DoesNotContain("$4.20", budgetText, StringComparison.Ordinal);
            Assert.DoesNotContain("$38.60", budgetText, StringComparison.Ordinal);
        }

        var wallet = new AwWalletPageView { Settings = session.Settings };
        using (var walletHandle = session.MountNode(wallet, new Size(920, 720)))
        {
            var walletText = CollectText(walletHandle.Root.RootElement);
            Assert.DoesNotContain("$12.50", walletText, StringComparison.Ordinal);
            Assert.DoesNotContain("1.4 GB", walletText, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Settings_view_wires_external_import_and_provider_import_dialogs_with_real_persistence()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        var providerStore = new InMemoryProviderStore();
        var secretStore = new MemorySecretStore();

        var settingsView = new AwSettingsView
        {
            Settings = session.Settings,
            ThemeService = session.ThemeService,
            ProviderStore = providerStore,
            SecretStore = secretStore,
        };
        using var handle = session.MountNode(settingsView, new Size(1200, 820));

        // Device picker contains only the local machine when no remote hosts are paired (zero fake cloud-hk-01).
        Assert.Single(settingsView.EffectiveDevices);
        Assert.True(settingsView.EffectiveDevices[0].IsLocal);

        // 1. Open External Import dialog from SettingsView (Orca / T3Code).
        settingsView.OpenExternalImportDialog("t3code");
        session.PumpFrames(2);
        Assert.True(settingsView.IsExternalImportDialogOpen);
        var extModal = FindBySlot(handle.Root.RootElement, "settings-external-import-modal");
        Assert.NotNull(extModal);
        var extDialog = FindBySlot(extModal!, "external-import-dialog");
        Assert.NotNull(extDialog);
        Assert.Equal("t3code", extDialog!.GetAttribute("data-source"));

        settingsView.CloseImportDialogs();
        session.PumpFrames(2);
        Assert.False(settingsView.IsExternalImportDialogOpen);
        Assert.Null(FindBySlot(handle.Root.RootElement, "settings-external-import-modal"));

        // 2. Open Provider Import dialog with no pre-filled link -> starts on clean paste input step (zero fake api.example.com).
        settingsView.SelectSection("providers");
        settingsView.OpenProviderImportDialog();
        session.PumpFrames(2);
        Assert.True(settingsView.IsProviderImportDialogOpen);
        var provModal = FindBySlot(handle.Root.RootElement, "settings-provider-import-modal");
        Assert.NotNull(provModal);
        Assert.NotNull(FindBySlot(provModal!, "provider-import-input-step"));
        Assert.DoesNotContain("api.example.com", CollectText(provModal!), StringComparison.OrdinalIgnoreCase);
        settingsView.CloseImportDialogs();
        session.PumpFrames(2);

        // 3. Parse & confirm an OPIP v1 deep link directly through AwProviderImportDialogView wired to IProviderStore & ISecretStore.
        const string deepLink = "octopus://provider/import?v=1&name=RelayProd&protocol=anthropic&baseUrl=https%3A%2F%2Frelay.company.test&apiKey=sk-ant-prod-secret-4321";
        IReadOnlyList<ModelProviderRecord>? persisted = null;
        var importDialog = new AwProviderImportDialogView
        {
            ProviderStore = providerStore,
            SecretStore = secretStore,
            OnProvidersPersisted = list => persisted = list,
        };
        using (var importHandle = session.MountNode(importDialog, new Size(640, 720)))
        {
            Assert.False(importDialog.HasParsedPayload);
            Assert.NotNull(FindBySlot(importHandle.Root.RootElement, "provider-import-input-step"));

            // Invalid input shows validation feedback and does not fabricate a payload.
            Assert.False(importDialog.ParseInput("not-a-valid-link"));
            Assert.False(importDialog.HasParsedPayload);

            // Valid OPIP v1 deep link parses cleanly and masks the API key.
            Assert.True(importDialog.ParseInput(deepLink));
            session.PumpFrames(2);
            Assert.True(importDialog.HasParsedPayload);
            Assert.Equal("relay.company.test", importDialog.TargetHostSummary);
            Assert.DoesNotContain("prod-secret", importDialog.MaskedApiKey, StringComparison.OrdinalIgnoreCase);

            // Confirming import persists provider record to IProviderStore and secret to ISecretStore.
            var created = importDialog.ConfirmImport();
            Assert.Single(created);
            Assert.NotNull(persisted);
            Assert.Single(providerStore.Current.Providers);
            Assert.Equal("RelayProd", providerStore.Current.Providers[0].Name);
            var savedKey = await secretStore.GetAsync(ModelProviderService.SecretServiceName, created[0].Id, ct);
            Assert.Equal("sk-ant-prod-secret-4321", savedKey);
        }

        // AwProvidersPageView inside AwSettingsView automatically reflects the newly imported provider!
        session.PumpFrames(2);
        var providersPage = FindBySlot(handle.Root.RootElement, "settings-providers-page");
        Assert.NotNull(providersPage);
        Assert.Equal("1", providersPage!.GetAttribute("data-provider-count"));
        Assert.Contains("RelayProd", CollectText(providersPage), StringComparison.Ordinal);
    }

    private static Element? FindBySlot(Element root, string slot)
    {
        if (string.Equals(root.GetAttribute("data-slot"), slot, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindBySlot(child, slot) is { } match)
            {
                return match;
            }
        }

        return null;
    }

    private static string CollectText(Element root)
    {
        var sb = new System.Text.StringBuilder();
        AppendText(root, sb);
        return sb.ToString();
    }

    private static void AppendText(Element element, System.Text.StringBuilder sb)
    {
        if (!string.IsNullOrWhiteSpace(element.TextContent))
        {
            sb.Append(element.TextContent).Append(' ');
        }

        foreach (var child in element.Children)
        {
            AppendText(child, sb);
        }
    }
}
