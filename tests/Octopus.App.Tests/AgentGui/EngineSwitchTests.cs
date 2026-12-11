using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.Acp.Protocol;
using Octopus.Agents.Engine;
using Octopus.Agents.Providers;
using Octopus.App.AgentGui;
using Octopus.App.Composition;
using Octopus.App.Remote;
using Octopus.Remote.Protocol;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests.AgentGui;

/// <summary>
/// Mid-conversation switching of the backend (managed provider / account) of one agent, and the unified engine picker
/// that drives it: browsing previews only, a model click applies the whole choice in one step.
/// </summary>
public sealed class EngineSwitchTests
{
    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 4000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition() && Environment.TickCount64 < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(15);
        }
        Dispatcher.UIThread.RunJobs();
        Assert.True(condition(), $"Timed out after {timeoutMs}ms waiting for condition.");
    }

    private static async Task<ModelProviderRecord> AddGatewayAsync(string name = "Gateway") =>
        await AppHost.Get<IModelProviderService>().SaveAsync(new ModelProviderRecord
        {
            Name = name,
            Protocol = ProviderProtocol.OpenAIChat,
            BaseUrl = "https://gw.example/v1",
            Models =
            [
                new ManagedModelSpec { Id = "gw-fast", DisplayName = "Gateway Fast" },
                new ManagedModelSpec { Id = "gw-deep", DisplayName = "Gateway Deep" },
            ],
        });

    private static (AgentGuiTabView View, AgentGuiTabViewModel Vm, Window Window, string TempDir, ProjectItem Item) OpenGuiTab(string agentId = "opencode")
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-engine-switch-").FullName;
        AppHost.Get<ISettingsStore>().Update(s => s.Agents.DefaultSurface = AgentSurface.Gui);
        var project = AppHost.Get<IProjectService>().AddProject(tempDir, "engine-switch-test");
        var item = AppHost.Get<IItemOpener>().OpenAgent(agentId)!;
        var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 960, Height = 680, Content = view };
        window.Show();
        return (view, vm, window, tempDir, item);
    }

    private static void Configure(FakeAcpSession session, string acpSessionId, List<string?> resumeIds, List<(string Tag, string Prompt)>? prompts = null, string tag = "")
    {
        session.SessionId = acpSessionId;
        session.StartAsyncHandler = (_, resumeId, _) =>
        {
            resumeIds.Add(resumeId);
            return Task.FromResult(new AcpSessionStartResult
            {
                SessionId = acpSessionId,
                Kind = resumeId is null ? "new" : "load",
            });
        };
        session.PromptHandler = (s, prompt, _, _) =>
        {
            prompts?.Add((tag, prompt));
            s.Emit(new AcpTextDeltaEvent("assistant", $"[{tag}] ok", null));
            return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
        };
    }

    [AvaloniaFact]
    public async Task Switching_provider_on_the_same_agent_restarts_with_it_and_labels_the_divider()
    {
        var provider = await AddGatewayAsync();
        var backendRef = AgentBackendRefs.Provider(provider.Id);
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        var resumeIds = new List<string?>();
        fakeFactory.ConfigureNext = s => Configure(s, "oc-native", resumeIds, tag: "native");
        var (_, vm, window, tempDir, item) = OpenGuiTab();
        try
        {
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready);
            vm.InputText = "First turn on the native login";
            await vm.SendPromptAsync();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && vm.Timeline.Count == 2);
            Assert.Equal("", vm.CurrentBackendRef);

            fakeFactory.ConfigureNext = s => Configure(s, "oc-gateway", resumeIds, tag: "gateway");
            Assert.True(await vm.CommitEngineAsync("opencode", new SessionEngineTarget(backendRef, ApplyBackend: true, ModelId: "gw-fast")));

            // Same agent, new backend: the process restarted with the provider materialized into its environment.
            Assert.Equal("opencode", vm.AgentId);
            Assert.Equal(backendRef, item.Launch!.BackendRef);
            Assert.True(item.Launch.BackendPinned);
            Assert.Equal("gw-fast", item.Launch.Model);
            Assert.Equal(2, fakeFactory.Created.Count);
            Assert.True(fakeFactory.Created[^1].Plan.Environment.ContainsKey(ProviderMaterializer.OpenCodeConfigContentEnv));
            Assert.Null(resumeIds[^1]);

            // The conversation keeps going with a handoff and a divider that names the provider.
            Assert.True(vm.HasPendingHandoff);
            var divider = Assert.IsType<AgentSwitchDividerItem>(vm.Timeline[2]);
            Assert.Contains("Gateway", divider.ToAgentName);
            Assert.DoesNotContain("Gateway", divider.FromAgentName);
            Assert.Equal("Gateway", vm.CurrentBackendLabel);
            Assert.Equal(backendRef, item.AgentSegments![^1].BackendRef);
            Assert.Equal(2, item.AgentSegments.Count);
        }
        finally
        {
            window.Close();
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [AvaloniaFact]
    public async Task Returning_to_the_first_backend_resumes_its_native_session_with_only_the_interim_turns()
    {
        var provider = await AddGatewayAsync();
        var backendRef = AgentBackendRefs.Provider(provider.Id);
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        var resumeIds = new List<string?>();
        var prompts = new List<(string Tag, string Prompt)>();
        fakeFactory.ConfigureNext = s => Configure(s, "oc-native", resumeIds, prompts, "native");
        var (_, vm, window, tempDir, _) = OpenGuiTab();
        try
        {
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready);
            vm.InputText = "TURN_ONE_NATIVE_ONLY";
            await vm.SendPromptAsync();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && vm.Timeline.Count == 2);

            fakeFactory.ConfigureNext = s => Configure(s, "oc-gateway", resumeIds, prompts, "gateway");
            Assert.True(await vm.CommitEngineAsync("opencode", new SessionEngineTarget(backendRef, true, "gw-deep")));
            vm.InputText = "TURN_TWO_GATEWAY_INTERIM";
            await vm.SendPromptAsync();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && vm.Timeline.Count == 5);

            // Back to the native login: its own session id comes back, and the handoff carries only what it missed.
            fakeFactory.ConfigureNext = s => Configure(s, "oc-native", resumeIds, prompts, "native");
            Assert.True(await vm.CommitEngineAsync("opencode", new SessionEngineTarget("", ApplyBackend: true)));

            Assert.Equal("oc-native", resumeIds[^1]);
            Assert.NotNull(vm.PendingHandoff);
            Assert.True(vm.PendingHandoff!.IsDelta);
            Assert.Contains("TURN_TWO_GATEWAY_INTERIM", vm.PendingHandoff.PromptPrelude);
            Assert.Equal(2, vm.PendingHandoff.TurnCount);
            Assert.DoesNotContain("[native] ok", vm.PendingHandoff.PromptPrelude);
            Assert.Equal("", vm.CurrentBackendRef);
        }
        finally
        {
            window.Close();
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [AvaloniaFact]
    public async Task Same_engine_commit_changes_only_the_model_without_restarting()
    {
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        fakeFactory.ConfigureNext = _ => { };
        var (_, vm, window, tempDir, _) = OpenGuiTab();
        try
        {
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready);
            var sessions = fakeFactory.Created.Count;

            Assert.True(await vm.CommitEngineAsync("opencode", new SessionEngineTarget(vm.CurrentBackendRef, ApplyBackend: true, ModelId: "custom/one")));

            Assert.Equal(sessions, fakeFactory.Created.Count);
            Assert.Equal("custom/one", vm.Composer.SelectedModelId);
            Assert.Empty(vm.Timeline);
        }
        finally
        {
            window.Close();
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [AvaloniaFact]
    public async Task Picker_browses_providers_without_switching_and_one_model_click_applies_everything()
    {
        var provider = await AddGatewayAsync();
        var backendRef = AgentBackendRefs.Provider(provider.Id);
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        var resumeIds = new List<string?>();
        fakeFactory.ConfigureNext = s => Configure(s, "oc-native", resumeIds, tag: "native");
        var (_, vm, window, tempDir, item) = OpenGuiTab();
        try
        {
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready);
            var picker = Assert.IsType<EnginePickerViewModel>(vm.EnginePicker);

            vm.Composer.IsModelPickerOpen = true;
            Assert.True(picker.IsOpen);
            Assert.True(picker.IsPreviewCurrentEngine);
            Assert.Equal(EngineBackendSwitch.Available, picker.BackendSwitch);
            Assert.Contains(picker.Backends, b => b.BackendRef == backendRef && b.Label == "Gateway");

            // Previewing the provider swaps the list for its models and touches nothing running.
            picker.PreviewBackend(backendRef);
            Assert.False(picker.IsPreviewCurrentEngine);
            Assert.Equal(["gw-fast", "gw-deep"], picker.VisibleModels.Select(m => m.Id));
            Assert.Single(fakeFactory.Created);
            Assert.Equal("", vm.CurrentBackendRef);
            Assert.True(picker.ShowApplyBar);

            // One click on a model restarts once with the provider and that model.
            fakeFactory.ConfigureNext = s => Configure(s, "oc-gateway", resumeIds, tag: "gateway");
            picker.VisibleModels.First(m => m.Id == "gw-deep").SelectCommand.Execute(null);
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && item.Launch?.BackendRef == backendRef);

            Assert.Equal("gw-deep", item.Launch!.Model);
            Assert.Equal(2, fakeFactory.Created.Count);
            Assert.False(picker.IsOpen);
            Assert.Equal("Gateway", vm.CurrentBackendLabel);
        }
        finally
        {
            window.Close();
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [AvaloniaFact]
    public async Task Picker_search_finds_models_of_other_providers_and_applies_them()
    {
        var provider = await AddGatewayAsync();
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        var resumeIds = new List<string?>();
        fakeFactory.ConfigureNext = s => Configure(s, "oc-native", resumeIds);
        var (_, vm, window, tempDir, item) = OpenGuiTab();
        try
        {
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready);
            var picker = vm.EnginePicker!;
            vm.Composer.IsModelPickerOpen = true;

            picker.SearchQuery = "gateway deep";
            // Other agents that can use the same provider match too; the running agent's own hit is the one applied.
            var hit = Assert.Single(picker.Hits, h => h.AgentId == "opencode");
            Assert.Equal("gw-deep", hit.ModelId);
            Assert.Equal("Gateway", hit.BackendLabel);

            fakeFactory.ConfigureNext = s => Configure(s, "oc-gateway", resumeIds);
            hit.SelectCommand.Execute(null);
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && item.Launch?.BackendRef == AgentBackendRefs.Provider(provider.Id));

            Assert.Equal("gw-deep", item.Launch!.Model);
        }
        finally
        {
            window.Close();
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [AvaloniaFact]
    public async Task Picker_hides_the_provider_switcher_when_the_agent_has_no_choice()
    {
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        fakeFactory.ConfigureNext = _ => { };
        var (_, vm, window, tempDir, _) = OpenGuiTab();
        try
        {
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready);
            vm.Composer.IsModelPickerOpen = true;

            var picker = vm.EnginePicker!;
            Assert.Equal(EngineBackendSwitch.Unavailable, picker.BackendSwitch);
            Assert.False(picker.ShowProviderBar);
            Assert.False(picker.ShowProviderLock);
        }
        finally
        {
            window.Close();
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [AvaloniaFact]
    public async Task Host_mirrors_backends_models_and_the_running_backend_for_a_controlling_device()
    {
        var provider = await AddGatewayAsync();
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        fakeFactory.ConfigureNext = _ => { };
        var (_, vm, window, tempDir, _) = OpenGuiTab();
        try
        {
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready);
            List<AcpSwitchableAgentMessage> agents = [new() { Id = "opencode", Name = "OpenCode", IsCurrent = true }];

            HostEngineOptions.Describe(agents, vm);

            var opencode = agents[0];
            Assert.Equal("available", opencode.BackendSwitch);
            Assert.Equal("", opencode.CurrentBackendRef);
            var gateway = Assert.Single(opencode.Backends!, b => b.Kind == AcpSwitchableBackendKinds.Provider);
            Assert.Equal(AgentBackendRefs.Provider(provider.Id), gateway.Ref);
            Assert.Equal(["gw-fast", "gw-deep"], gateway.Models!.Select(m => m.Id));
            Assert.All(gateway.Models!, m => Assert.Equal("Gateway", m.ProviderName));
            Assert.NotNull(opencode.Models);
        }
        finally
        {
            window.Close();
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }
}
