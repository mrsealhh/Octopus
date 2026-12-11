using Avalonia.Headless.XUnit;
using Octopus.Agents;
using Octopus.App.Bots;
using Octopus.App.Bots.Remote;
using Octopus.App.Composition;
using Octopus.App.Launcher;
using Octopus.App.Settings;
using Octopus.Core.Agents;
using Octopus.Remote.Protocol;
using Octopus.Runtime.Remote;
using Xunit;

namespace Octopus.App.Tests;

public sealed class CloudHostProviderSelectionTests
{
    [AvaloniaFact]
    public void Remote_launcher_lists_cloud_host_providers_and_emits_provider_backend_ref()
    {
        var catalog = AppHost.Get<IAgentCatalog>();
        var compiler = AppHost.Get<IAgentCommandCompiler>();
        var discovery = AppHost.Get<IModelDiscovery>();
        var claude = catalog.Find("claude")!;

        var cloudProvider = new ModelProviderRecord
        {
            Id = "cloud-relay",
            Name = "Cloud Relay",
            Protocol = ProviderProtocol.Anthropic,
            Enabled = true,
            Models =
            [
                new ManagedModelSpec { Id = "claude-sonnet-4-6", DisplayName = "Sonnet 4.6", Enabled = true },
            ],
        };
        var tunnelProvider = new ModelProviderRecord
        {
            Id = "local-key",
            Name = "Local Tunnel",
            Protocol = ProviderProtocol.Anthropic,
            Enabled = true,
            AllowRemoteTunnel = true,
            Models =
            [
                new ManagedModelSpec { Id = "claude-opus-4-6", DisplayName = "Opus 4.6", Enabled = true },
            ],
        };

        var panel = new AgentLaunchViewModel(
            claude,
            new AgentProfile(),
            PermissionModes.Default,
            compiler,
            discovery,
            executable: null,
            launch: _ => { },
            compatibleProviders: [tunnelProvider],
            preferredBackendRef: AgentBackendRefs.Provider("cloud-relay"),
            isRemoteHostProject: true,
            remoteHostProviders: [cloudProvider]);

        try
        {
            Assert.True(panel.HasBackends);
            Assert.Equal(AgentBackendRefs.Provider("cloud-relay"), panel.SelectedBackendRef);
            Assert.False(panel.IsTunnelSelected);
            Assert.Contains(panel.BackendOptions, o => Equals(o.Value, AgentBackendRefs.Provider("cloud-relay")));
            Assert.Contains(panel.BackendOptions, o => Equals(o.Value, AgentBackendRefs.Tunnel("local-key")));
            Assert.Contains(panel.Models, m => m.Id == "claude-sonnet-4-6");

            var launch = panel.BuildOptions();
            Assert.Equal(AgentBackendRefs.Provider("cloud-relay"), launch.BackendRef);
        }
        finally
        {
            panel.Dispose();
        }
    }

    [Fact]
    public void Remote_agent_settings_row_filters_compatible_providers_and_persists_selection()
    {
        var saved = new List<(string AgentId, string? Backend)>();
        var hostProviders = new List<HostProviderSummaryMessage>
        {
            new() { Id = "anth-1", Name = "Anthropic Cloud", Protocol = "anthropic", Enabled = true },
            new() { Id = "oai-1", Name = "OpenAI Cloud", Protocol = "openai_responses", Enabled = true },
            new() { Id = "disabled-1", Name = "Disabled Anth", Protocol = "anthropic", Enabled = false },
        };
        var claudeSetting = new HostAgentSettingMessage
        {
            Id = "claude",
            Name = "Claude Code",
            Installed = true,
            Enabled = true,
            DefaultBackend = AgentBackendRefs.Provider("anth-1"),
        };
        var claudeDef = AgentCatalog.FindBuiltInDefinition("claude")!;
        var options = new List<TKCode.Arc.SelectOption> { new("", "Default") };
        foreach (var p in hostProviders.Where(p => p.Enabled && claudeDef.ProviderSupport!.SupportsProtocol(HostProviderSettingsHelper.ParseProviderProtocol(p.Protocol))))
        {
            options.Add(new TKCode.Arc.SelectOption(AgentBackendRefs.Provider(p.Id), p.Name));
        }

        var row = new RemoteAgentRowViewModel(
            claudeSetting,
            onToggle: (_, _) => Task.CompletedTask,
            onModelSave: (_, _) => Task.CompletedTask,
            providerOptions: options,
            onBackendSave: (id, backend) =>
            {
                saved.Add((id, backend));
                return Task.CompletedTask;
            });

        Assert.True(row.HasProviderOptions);
        Assert.Equal(AgentBackendRefs.Provider("anth-1"), row.SelectedBackendRef);
        Assert.DoesNotContain(row.ProviderOptions, o => Equals(o.Value, AgentBackendRefs.Provider("oai-1")));
        Assert.DoesNotContain(row.ProviderOptions, o => Equals(o.Value, AgentBackendRefs.Provider("disabled-1")));

        row.SelectedBackendRef = "";
        Assert.Single(saved);
        Assert.Equal(("claude", ""), saved[0]);
    }

    [Fact]
    public void Remote_bot_provider_and_model_options_follow_selected_cloud_provider()
    {
        var agent = new AgentMessage
        {
            Id = "claude",
            Name = "Claude Code",
            DefaultBackend = AgentBackendRefs.Provider("cloud-a"),
            SupportsAcp = true,
            DefaultSurface = ItemSurfaces.Gui,
            Providers =
            [
                new AgentProviderChoiceMessage
                {
                    Id = "cloud-a",
                    Name = "Cloud A",
                    Protocol = "anthropic",
                    Models = [new AgentProviderModelChoiceMessage { Id = "model-a1", Label = "Model A1" }],
                },
                new AgentProviderChoiceMessage
                {
                    Id = "cloud-b",
                    Name = "Cloud B",
                    Protocol = "anthropic",
                    Models = [new AgentProviderModelChoiceMessage { Id = "model-b1", Label = "Model B1" }],
                },
            ],
        };

        var providerOptions = NewBotDialogViewModel.BuildRemoteProviderSelectOptions(agent);
        Assert.Equal(3, providerOptions.Count);
        Assert.Contains("Cloud A", providerOptions[0].Label);
        Assert.Equal(AgentBackendRefs.Provider("cloud-a"), providerOptions[1].Value);
        Assert.Equal(AgentBackendRefs.Provider("cloud-b"), providerOptions[2].Value);

        var filteredModels = NewBotDialogViewModel.BuildRemoteModelSelectOptions(
            agent,
            currentModel: null,
            includeCustom: false,
            backendRef: AgentBackendRefs.Provider("cloud-b"));
        Assert.Contains(filteredModels, o => Equals(o.Value, "model-b1"));
        Assert.DoesNotContain(filteredModels, o => Equals(o.Value, "model-a1"));

        var allModels = NewBotDialogViewModel.BuildRemoteModelSelectOptions(agent, currentModel: null, includeCustom: false);
        Assert.Contains(allModels, o => Equals(o.Value, "model-a1"));
        Assert.Contains(allModels, o => Equals(o.Value, "model-b1"));
    }

    [Fact]
    public void Bot_settings_patch_tracks_backend_ref_and_hides_it_for_legacy_hosts()
    {
        var original = new BotMessage { Id = "bot", Name = "Bot", AgentId = "claude", BackendRef = AgentBackendRefs.Provider("p1") };
        var changed = new BotMessage { Id = "bot", Name = "Bot", AgentId = "claude", BackendRef = AgentBackendRefs.Provider("p2") };
        var patch = BotSettingsPatch.Create(original, changed);

        Assert.True(BotSettingsPatch.HasChanges(patch));
        Assert.Equal(AgentBackendRefs.Provider("p2"), patch.BackendRef);

        var cleared = new BotMessage { Id = "bot", Name = "Bot", AgentId = "claude", BackendRef = null };
        var clearPatch = BotSettingsPatch.Create(original, cleared);
        Assert.True(BotSettingsPatch.HasChanges(clearPatch));
        Assert.Equal("", clearPatch.BackendRef);

        var legacy = BotSettingsPatch.ForLegacyHost(patch);
        Assert.Null(legacy.BackendRef);
    }

    [AvaloniaFact]
    public void Bot_service_persists_backend_ref_and_propagates_to_backing_chat_launch()
    {
        var bots = AppHost.Get<IBotService>();
        var created = bots.CreateBot(new NewBotRequest(
            "Cloud Test Bot",
            "claude",
            "#5b5bd6",
            "blank",
            null,
            BackendRef: AgentBackendRefs.Provider("cloud-prov")));

        Assert.Equal(AgentBackendRefs.Provider("cloud-prov"), created.BackendRef);
        var backing = bots.GetBackingProject(created);
        var homeItem = backing.Items.First(i => i.Id == created.HomeChatId);
        Assert.Equal(AgentBackendRefs.Provider("cloud-prov"), homeItem.Launch?.BackendRef);

        bots.UpdateBotSettings(created.Id, b => b.BackendRef = AgentBackendRefs.Provider("cloud-prov-2"));
        var updated = bots.Bots.First(b => b.Id == created.Id);
        Assert.Equal(AgentBackendRefs.Provider("cloud-prov-2"), updated.BackendRef);
        Assert.Equal(AgentBackendRefs.Provider("cloud-prov-2"), homeItem.Launch?.BackendRef);

        bots.UpdateBotSettings(created.Id, b => b.AgentId = "codex");
        var switched = bots.Bots.First(b => b.Id == created.Id);
        Assert.Null(switched.BackendRef);
    }
}
