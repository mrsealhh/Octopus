using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Octopus.Acp.Protocol;
using Octopus.Agents.Providers;
using Octopus.App.AgentGui;
using Octopus.App.Appearance;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Storage;
using TKCode.Arc;
using Xunit;

namespace Octopus.App.Tests.AgentGui;

/// <summary>Regression tests for the redesigned model selector: favorites tab, inline effort bars, sleek slider, and footer permissions overlay.</summary>
public sealed class EnginePickerRedesignTests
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

    private static (AgentGuiTabView View, AgentGuiTabViewModel Vm, Window Window, string TempDir) OpenGuiTab(string agentId = "codex")
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-picker-redesign-").FullName;
        AppHost.Get<ISettingsStore>().Update(s => s.Agents.DefaultSurface = AgentSurface.Gui);
        var project = AppHost.Get<IProjectService>().AddProject(tempDir, "picker-redesign-test");
        var item = AppHost.Get<IItemOpener>().OpenAgent(agentId)!;
        var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 960, Height = 680, Content = view };
        window.Show();
        return (view, vm, window, tempDir);
    }

    private static void SeedRichSession(AgentComposerCapabilities composer) =>
        composer.UpdateFromSession(
            new AcpInitializeResult(),
            modes: new AcpSessionModeState
            {
                CurrentModeId = "build",
                AvailableModes =
                [
                    new() { Id = "build", Name = "Build", Description = "Edit files and run commands" },
                    new() { Id = "plan", Name = "Plan", Description = "Read-only planning mode" },
                ],
            },
            models: new AcpSessionModelState
            {
                CurrentModelId = "gpt-5.4",
                AvailableModels =
                [
                    new AcpModelInfo { ModelId = "gpt-5.4", Name = "GPT-5.4" },
                    new AcpModelInfo { ModelId = "gpt-5.4-mini", Name = "GPT-5.4 Mini" },
                    new AcpModelInfo { ModelId = "o3", Name = "o3" },
                ],
            },
            configOptions:
            [
                new AcpSessionConfigOption
                {
                    Id = "reasoning_effort",
                    Category = "thought_level",
                    Name = "Reasoning Effort",
                    Type = "select",
                    CurrentValue = "medium",
                    Options =
                    [
                        new() { Value = "low", Name = "Low" },
                        new() { Value = "medium", Name = "Medium" },
                        new() { Value = "high", Name = "High" },
                        new() { Value = "xhigh", Name = "Extra High" },
                        new() { Value = "max", Name = "Max" },
                    ],
                },
            ],
            commands: []);

    [AvaloniaFact]
    public async Task Favorites_tab_filters_pinned_models_and_exits_when_selecting_agent()
    {
        AppHost.Get<FakeAcpSessionFactory>().ConfigureNext = _ => { };
        var (_, vm, window, tempDir) = OpenGuiTab();
        try
        {
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready);
            SeedRichSession(vm.Composer);
            var picker = Assert.IsType<EnginePickerViewModel>(vm.EnginePicker);
            vm.Composer.IsModelPickerOpen = true;

            // Ensure no stale pins from earlier tests in the same process.
            foreach (var pinned in vm.Composer.PinnedModelChoices.ToList())
            {
                vm.Composer.TogglePinModel(pinned.Id);
            }

            picker.ToggleFavoritesCommand.Execute(null);
            Assert.True(picker.IsFavoritesMode);
            Assert.True(picker.ShowNoModels);
            Assert.Empty(picker.VisibleModels);

            // Pinning a model populates Favorites live.
            vm.Composer.TogglePinModel("o3");
            Assert.False(picker.ShowNoModels);
            Assert.Equal(["o3"], picker.VisibleModels.Select(m => m.Id));

            // Selecting an agent tile exits Favorites mode back to the full model list.
            picker.PreviewAgent(vm.AgentId);
            Assert.False(picker.IsFavoritesMode);
            Assert.Equal(3, picker.VisibleModels.Count());

            vm.Composer.TogglePinModel("o3");
        }
        finally
        {
            window.Close();
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [AvaloniaFact]
    public async Task Inline_effort_commit_updates_model_and_effort_in_one_step()
    {
        AppHost.Get<FakeAcpSessionFactory>().ConfigureNext = _ => { };
        var (_, vm, window, tempDir) = OpenGuiTab();
        try
        {
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready);
            SeedRichSession(vm.Composer);
            var picker = Assert.IsType<EnginePickerViewModel>(vm.EnginePicker);
            vm.Composer.IsModelPickerOpen = true;

            Assert.True(picker.ShowInlineRowEffort);
            Assert.Equal("GPT-5.4", picker.EffortHeaderModelLabel);
            Assert.Equal(1, picker.EffortIndex);

            await picker.CommitModelWithEffortAsync("o3", 4);

            Assert.Equal("o3", vm.Composer.SelectedModelId);
            Assert.Equal(4, vm.Composer.SelectedEffortIndex);
            Assert.Equal("Max", vm.Composer.SelectedEffortLabel);
            Assert.False(picker.IsOpen);
        }
        finally
        {
            window.Close();
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [AvaloniaFact]
    public async Task Footer_permissions_and_mode_overlays_are_mutually_exclusive_and_keep_picker_open()
    {
        AppHost.Get<FakeAcpSessionFactory>().ConfigureNext = _ => { };
        var (_, vm, window, tempDir) = OpenGuiTab();
        try
        {
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready);
            SeedRichSession(vm.Composer);
            var picker = Assert.IsType<EnginePickerViewModel>(vm.EnginePicker);
            vm.Composer.IsModelPickerOpen = true;

            Assert.True(picker.ShowFooterBar);
            Assert.True(vm.Composer.ShowPermissionSelector);
            Assert.True(vm.Composer.ShowModeSelector);

            // Opening Permissions overlay and hovering previews the hovered mode's label & description.
            picker.TogglePermissionsPopupCommand.Execute(null);
            Assert.True(picker.IsPermissionsPopupOpen);
            Assert.True(picker.HasOpenSubOverlay);

            var fullChoice = vm.Composer.PermissionChoices.First(c => c.Id == PermissionModes.Full);
            vm.Composer.HoveredPermissionId = fullChoice.Id;
            Assert.Equal(fullChoice.Label, vm.Composer.DisplayedPermissionLabel);
            Assert.Equal(fullChoice.Description, vm.Composer.DisplayedPermissionDescription);

            // Selecting from overlay closes only the overlay, keeping the main picker open.
            picker.SelectPermissionFromOverlay(fullChoice.Id);
            Assert.Equal(PermissionModes.Full, vm.Composer.SelectedPermissionId);
            Assert.False(picker.IsPermissionsPopupOpen);
            Assert.True(picker.IsOpen);

            // Opening Mode overlay then Permissions overlay enforces mutual exclusion.
            picker.ToggleModeListCommand.Execute(null);
            Assert.True(picker.IsModeListOpen);
            picker.TogglePermissionsPopupCommand.Execute(null);
            Assert.False(picker.IsModeListOpen);
            Assert.True(picker.IsPermissionsPopupOpen);

            // CloseSubOverlays folds overlays without closing the outer picker.
            Assert.True(picker.CloseSubOverlays());
            Assert.False(picker.HasOpenSubOverlay);
            Assert.True(picker.IsOpen);
        }
        finally
        {
            window.Close();
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [AvaloniaFact]
    public void InlineEffortBars_and_sleek_SteppedPillSlider_render_and_handle_pointer_clicks()
    {
        string? pickedModel = null;
        var pickedIndex = -1;

        var bars = new InlineEffortBars
        {
            Labels = ["Low", "Medium", "High", "Extra High", "Max"],
            SelectedIndex = 1,
            ModelId = "gpt-5.4",
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
        };
        bars.EffortPicked += (_, e) =>
        {
            pickedModel = e.ModelId;
            pickedIndex = e.EffortIndex;
        };

        var slider = new SteppedPillSlider
        {
            Labels = ["Low", "Medium", "High", "Extra High", "Max"],
            SelectedIndex = 2,
            SleekStyle = true,
            Width = 320,
        };

        var panel = new StackPanel
        {
            Spacing = 12,
            Margin = new Thickness(12),
            Children = { bars, slider },
        };
        var window = new Window { Width = 400, Height = 160, Content = panel };
        window.Show();
        try
        {
            Frames.Pump();
            window.UpdateLayout();

            Assert.True(bars.Bounds.Width > 40);
            Assert.True(slider.Bounds.Height >= 40);

            // Move pointer over the rightmost bar ("Max") and click it.
            var rightBarPoint = new Point(bars.Bounds.Width - 2.0, bars.Bounds.Height * 0.5);
            var winPoint = bars.TranslatePoint(rightBarPoint, window)!.Value;
            window.MouseMove(winPoint);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(4, bars.HoveredIndex);

            window.MouseDown(winPoint, MouseButton.Left);
            window.MouseUp(winPoint, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal("gpt-5.4", pickedModel);
            Assert.Equal(4, pickedIndex);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void Pi_thinking_modes_mirrored_into_acp_modes_collapse_into_effort_without_duplicate_mode_selector()
    {
        var catalog = AppHost.Get<Octopus.Agents.IAgentCatalog>();
        var dialects = AppHost.Get<Octopus.Acp.Dialects.AcpDialectRegistry>();
        var pi = catalog.Find("pi")!;
        var composer = new AgentComposerCapabilities(pi, dialects.Resolve(pi.Acp?.Dialect), PermissionModes.Default, null, null, null);

        composer.UpdateFromSession(
            new AcpInitializeResult(),
            modes: new AcpSessionModeState
            {
                CurrentModeId = "max",
                AvailableModes =
                [
                    new() { Id = "off", Name = "Thinking: off" },
                    new() { Id = "low", Name = "Thinking: low" },
                    new() { Id = "medium", Name = "Thinking: medium" },
                    new() { Id = "high", Name = "Thinking: high" },
                    new() { Id = "max", Name = "Thinking: max" },
                ],
            },
            models: new AcpSessionModelState
            {
                CurrentModelId = "magpie/Deepseek-V4.1-Flash",
                AvailableModels = [new AcpModelInfo { ModelId = "magpie/Deepseek-V4.1-Flash", Name = "magpie/Deepseek-V4.1-Flash" }],
            },
            configOptions:
            [
                new AcpSessionConfigOption
                {
                    Id = "thought_level",
                    Category = "thought_level",
                    Name = "Thinking",
                    Type = "select",
                    CurrentValue = "max",
                    Options =
                    [
                        new() { Value = "off", Name = "Thinking: off" },
                        new() { Value = "low", Name = "Thinking: low" },
                        new() { Value = "medium", Name = "Thinking: medium" },
                        new() { Value = "high", Name = "Thinking: high" },
                        new() { Value = "max", Name = "Thinking: max" },
                    ],
                },
            ],
            commands: []);

        Assert.True(composer.ShowEffortSelector);
        Assert.Equal("Thinking: max", composer.SelectedEffortLabel);
        Assert.False(composer.ShowModeSelector);
        Assert.Empty(composer.ModeChoices);
    }

    [AvaloniaFact]
    public void Backend_items_distinguish_accounts_providers_and_tunnels_by_icon()
    {
        var account = new EnginePickerBackendItem("account:work", "Work", "dev@example.com", _ => { }, Octopus.Agents.Engine.EngineBackendKind.Account);
        var provider = new EnginePickerBackendItem("provider:p1", "WorkBuddy AI", "Anthropic", _ => { }, Octopus.Agents.Engine.EngineBackendKind.Provider);
        var tunnel = new EnginePickerBackendItem("tunnel:p2", "Home Proxy", "OpenAI", _ => { }, Octopus.Agents.Engine.EngineBackendKind.Tunnel);

        Assert.Equal(TKCode.Arc.Icons.Lucide.LucideIconKind.UserRound, account.Icon);
        Assert.Equal(TKCode.Arc.Icons.Lucide.LucideIconKind.Plug, provider.Icon);
        Assert.Equal(TKCode.Arc.Icons.Lucide.LucideIconKind.Zap, tunnel.Icon);
    }

    [AvaloniaFact]
    public async Task Capture_visual_snapshots_when_requested()
    {
        var visualDir = Environment.GetEnvironmentVariable("OCTOPUS_PICKER_VISUAL_DIR");
        if (string.IsNullOrWhiteSpace(visualDir)) return;
        Directory.CreateDirectory(visualDir);

        ArcTheme.Apply(t => t.Appearance(ArcAppearance.Dark));
        WorkbenchThemeResources.Apply(Application.Current!, null);
        // Add a real managed provider so the footer showcases Octopus's Provider channel switcher (官方默认 / WorkBuddy AI).
        await AppHost.Get<IModelProviderService>().SaveAsync(new ModelProviderRecord
        {
            Name = "WorkBuddy AI",
            Protocol = ProviderProtocol.OpenAIResponses,
            BaseUrl = "https://api.workbuddy.example/v1",
            Models =
            [
                new ManagedModelSpec { Id = "gpt-5.4", DisplayName = "GPT-5.4" },
                new ManagedModelSpec { Id = "deepseek-v4.1-flash", DisplayName = "DeepSeek V4.1 Flash" },
            ],
        });
        AppHost.Get<FakeAcpSessionFactory>().ConfigureNext = _ => { };
        var (view, vm, window, tempDir) = OpenGuiTab("codex");
        try
        {
            window.Width = 760;
            window.Height = 680;
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready);

            // Realistic Codex session: Models + Effort + Fast + Permissions + Provider switcher (no fake modes).
            vm.Composer.UpdateFromRemote(
                new Octopus.Remote.Protocol.AcpComposerMessage
                {
                    Permission = PermissionModes.Default,
                    Permissions =
                    [
                        new() { Id = PermissionModes.Default, Label = "默认权限" },
                        new() { Id = PermissionModes.AcceptEdits, Label = "接受编辑" },
                        new() { Id = PermissionModes.Auto, Label = "自动" },
                        new() { Id = PermissionModes.Full, Label = "完全访问" },
                    ],
                    Model = "gpt-5.4",
                    Models =
                    [
                        new() { Id = "gpt-5.4", Label = "GPT-5.4" },
                        new() { Id = "gpt-5.4-mini", Label = "GPT-5.4 Mini" },
                        new() { Id = "o3", Label = "o3" },
                        new() { Id = "claude-sonnet-4-5", Label = "Claude Sonnet 4.5" },
                        new() { Id = "gemini-3-pro", Label = "Gemini 3 Pro" },
                        new() { Id = "deepseek-r1", Label = "DeepSeek R1" },
                    ],
                    Effort = "medium",
                    Efforts =
                    [
                        new() { Id = "low", Label = "Low" },
                        new() { Id = "medium", Label = "Medium" },
                        new() { Id = "high", Label = "High" },
                        new() { Id = "xhigh", Label = "Extra High" },
                        new() { Id = "max", Label = "Max" },
                    ],
                    ShowFastToggle = true,
                    FastMode = false,
                });

            var picker = Assert.IsType<EnginePickerViewModel>(vm.EnginePicker);
            vm.Composer.IsModelPickerOpen = true;
            if (picker.Agents.Count <= 1)
            {
                picker.Agents.Add(new EnginePickerAgentItem("claude", "Claude Code", null, false, false, _ => { }));
                picker.Agents.Add(new EnginePickerAgentItem("opencode", "OpenCode", null, false, false, _ => { }));
                picker.Agents.Add(new EnginePickerAgentItem("cursor", "Cursor", null, false, false, _ => { }));
            }

            void PumpFrames()
            {
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                Frames.Pump();
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
            }

            PumpFrames();
            var gptRow = vm.Composer.FilteredModelChoices.First(c => c.Id == "gpt-5.4");
            gptRow.IsKeyboardFocused = true;
            PumpFrames();
            Frames.Save(window, Path.Combine(visualDir, "01-picker-main-dark.png"));

            // Floating Permissions overlay with Fast mode enabled.
            gptRow.IsKeyboardFocused = false;
            vm.Composer.FastMode = true;
            picker.TogglePermissionsPopupCommand.Execute(null);
            PumpFrames();
            Frames.Save(window, Path.Combine(visualDir, "02-picker-permissions-overlay.png"));

            // Select Auto permission and High effort.
            picker.SelectPermissionFromOverlay(PermissionModes.Auto);
            picker.EffortIndex = 2;
            for (var i = 0; i < 6; i++)
            {
                await Task.Delay(40);
                PumpFrames();
            }
            Frames.Save(window, Path.Combine(visualDir, "03-picker-auto-high.png"));

            // Light theme preview as well.
            ArcTheme.Apply(t => t.Appearance(ArcAppearance.Light));
            WorkbenchThemeResources.Apply(Application.Current!, null);
            PumpFrames();
            Frames.Save(window, Path.Combine(visualDir, "04-picker-light.png"));
        }
        finally
        {
            ArcTheme.Apply(t => t.Appearance(ArcAppearance.Dark));
            WorkbenchThemeResources.Apply(Application.Current!, null);
            window.Close();
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }
}
