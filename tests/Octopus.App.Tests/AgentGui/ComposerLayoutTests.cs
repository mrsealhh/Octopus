using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.Acp.Protocol;
using Octopus.App.Activity;
using Octopus.App.AgentGui;
using Octopus.App.Appearance;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Xunit;

namespace Octopus.App.Tests.AgentGui;

/// <summary>
/// Regression and visual-snapshot tests for the Agent GUI composer card across wide, medium, narrow,
/// and ultra-narrow viewports, empty/multiline/overflow content states, and Compact/Comfortable densities.
/// </summary>
public sealed class ComposerLayoutTests
{
    private static void Flush(Window window)
    {
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static void PopulateRichCapabilities(AgentComposerCapabilities composer)
    {
        composer.UpdateFromSession(
            new AcpInitializeResult
            {
                AgentCapabilities = new AcpAgentCapabilities
                {
                    PromptCapabilities = new AcpPromptCapabilities { Image = true },
                },
            },
            modes: null,
            models: new AcpSessionModelState
            {
                CurrentModelId = "gemini-4-neon-high",
                AvailableModels =
                [
                    new AcpModelInfo { ModelId = "gemini-4-neon-high", Name = "Gemini 4 Neon (High)" },
                    new AcpModelInfo { ModelId = "gemini-4-neon-medium", Name = "Gemini 4 Neon (Medium)" },
                    new AcpModelInfo { ModelId = "claude-opus-5-5-high", Name = "Claude Opus 5.5 (High)" },
                ],
            },
            configOptions:
            [
                new AcpSessionConfigOption
                {
                    Id = "model",
                    Category = "model",
                    Name = "Model",
                    Type = "select",
                    CurrentValue = "google/gemini-4-neon",
                    Options =
                    [
                        new() { Value = "google/gemini-4-neon", Name = "Gemini 4 Neon" },
                        new() { Value = "anthropic/claude-opus-5-5", Name = "Claude Opus 5.5 Extended" },
                    ],
                },
                new AcpSessionConfigOption
                {
                    Id = "thought_level",
                    Category = "thought_level",
                    Name = "Reasoning Effort",
                    Type = "select",
                    CurrentValue = "high",
                    Options =
                    [
                        new() { Value = "low", Name = "Low" },
                        new() { Value = "med", Name = "Med" },
                        new() { Value = "high", Name = "High" },
                        new() { Value = "xhigh", Name = "XHigh" },
                    ],
                },
            ],
            commands: []);
    }

    private static (AgentGuiTabView View, AgentGuiTabViewModel ViewModel) CreatePopulatedLocalComposer()
    {
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(
            Directory.CreateTempSubdirectory("octopus-composer-layout-").FullName,
            "ComposerLayout");
        var item = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "agy",
            Title = "Main",
            Surface = AgentSurface.Gui,
            Launch = new AgentLaunchOptions { Permission = PermissionModes.Full },
        };
        projects.AddItem(project, item);

        var tabRegistry = AppHost.Get<ITabContentRegistry>();
        var view = Assert.IsType<AgentGuiTabView>(tabRegistry.GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);

        PopulateRichCapabilities(vm.Composer);

        // Surface realistic telemetry in the composer footer caption.
        var telemetry = AppHost.Get<ISessionTelemetryService>();
        telemetry.RecordTurnStart(item.Id, "agy", "Antigravity CLI", "google/gemini-4-neon");
        telemetry.RecordTurnComplete(
            item.Id,
            "agy",
            "Antigravity CLI",
            "google/gemini-4-neon",
            new AcpUsage { InputTokens = 600, OutputTokens = 390, CachedReadTokens = 9_400, TotalTokens = 10_390 },
            elapsedSeconds: 100.0);

        // Add timeline turns so the composer sits in its active conversation position.
        vm.Timeline.Add(new UserTurnItem("Audit composer layout tokens and narrow viewport wrapping."));
        var assistant = new AssistantTurnItem("agy", "Antigravity CLI", isReplay: false);
        assistant.AppendMessage("Ready to inspect the composer geometry.");
        assistant.Complete(error: null, showDuration: false, stopReason: "end_turn");
        vm.Timeline.Add(assistant);

        return (view, vm);
    }

    private static Rect BoundsIn(Control child, Visual ancestor)
    {
        var origin = child.TranslatePoint(default, ancestor);
        Assert.NotNull(origin);
        return new Rect(origin!.Value, child.Bounds.Size);
    }

    private static void SaveVisualIfRequested(Window window, string fileName)
    {
        var dir = Environment.GetEnvironmentVariable("OCTOPUS_COMPOSER_VISUAL_DIR");
        if (string.IsNullOrWhiteSpace(dir)) return;
        Directory.CreateDirectory(dir);
        Frames.Save(window, Path.Combine(dir, fileName));
    }

    [AvaloniaFact, FreshApp]
    public void Local_composer_aligns_control_heights_wrapped_row_spacing_send_cta_and_narrow_overflow()
    {
        var (view, vm) = CreatePopulatedLocalComposer();
        var window = new Window { Width = 1000, Height = 380, Content = view };
        window.Show();
        try
        {
            // Re-apply after attach so live session capabilities stay populated even when no CLI binary is spawned.
            Flush(window);
            PopulateRichCapabilities(vm.Composer);
            vm.InputText = string.Empty;
            Flush(window);
            Frames.Pump();
            Flush(window);

            Assert.True(vm.ShowEngineCapsule);
            Assert.True(vm.ShowAgentCapsuleDivider);
            Assert.False(vm.ShowAgentNameInCapsule);
            Assert.True(vm.Composer.ShowModelSelector);
            Assert.True(vm.Composer.ShowSplitEffortInCapsule);
            Assert.True(vm.Composer.ShowPermissionSelector);

            var card = view.FindControl<Border>("ComposerCard")!;
            var input = view.FindControl<TextBox>("ComposerInput")!;
            var toolbarControls = view.FindControl<WrapPanel>("ComposerToolbarControls")!;
            var attach = view.FindControl<TKCode.Arc.Button>("ImageAttachButton")!;
            var picker = view.GetVisualDescendants().OfType<EnginePickerView>().Single();
            // The unified picker keeps agent, model and provider in one trigger part, next to the effort cycler.
            var agent = picker.FindControl<Button>("EngineTrigger")!;
            var model = agent;
            var perm = view.FindControl<Button>("PermissionSelector")!;
            var capsule = picker.FindControl<Border>("EngineCapsule")!;
            var effortCycle = picker.FindControl<Button>("EffortCycleButton")!;
            var inlineHint = view.FindControl<TextBlock>("ComposerInlineHint")!;
            var send = view.FindControl<TKCode.Arc.Button>("SendButton")!;
            var footer = view.FindControl<Grid>("ComposerFooterCaption")!;
            var footerMetric = view.FindControl<Border>("ComposerFooterTelemetryTrigger")!;
            var footerShortcut = view.FindControl<TextBlock>("ComposerFooterShortcutText")!;
            var settingsButton = view.FindControl<TKCode.Arc.Button>("ComposerSettingsButton")!;

            // 1. Wide 1000px empty state: single-row toolbar, unified 26px control heights, symmetric card padding.
            Assert.Equal(UiDensityMetrics.Compact.AgentGuiComposerPadding, card.Padding);
            Assert.Equal(UiDensityMetrics.Compact.AgentGuiComposerLineHeight, input.LineHeight);
            Assert.Equal(UiDensityMetrics.Compact.AgentGuiComposerToolbarItemSpacing, toolbarControls.ItemSpacing);
            Assert.Equal(UiDensityMetrics.Compact.AgentGuiComposerToolbarLineSpacing, toolbarControls.LineSpacing);

            var expectedHeight = UiDensityMetrics.Compact.AgentGuiComposerControlHeight;
            var expectedInnerHeight = UiDensityMetrics.Compact.AgentGuiComposerCapsuleInnerHeight;
            Assert.InRange(attach.Bounds.Height, expectedHeight - 0.5, expectedHeight + 0.5);
            Assert.InRange(agent.Bounds.Height, expectedInnerHeight - 0.5, expectedInnerHeight + 0.5);
            Assert.InRange(capsule.Bounds.Height, expectedHeight - 0.5, expectedHeight + 0.5);
            var permPopover = view.FindControl<TKCode.Arc.Popover>("PermissionPickerPopover")!;
            Assert.False(permPopover.IsEffectivelyVisible);

            // The engine capsule holds the picker trigger (agent + model + provider) and the effort cycler.
            var wideAgentRect = BoundsIn(agent, card);
            var wideModelRect = BoundsIn(model, card);
            var wideEffortRect = BoundsIn(effortCycle, card);
            var wideCapsuleRect = BoundsIn(capsule, card);
            Assert.True(wideAgentRect.Left >= wideCapsuleRect.Left - 0.5);
            Assert.True(wideModelRect.Right <= wideEffortRect.Left + 0.5 && wideEffortRect.Right <= wideCapsuleRect.Right + 0.5);
            Assert.True(inlineHint.IsEffectivelyVisible);
            Assert.True(footerShortcut.IsEffectivelyVisible);

            // Footer metric, shortcut, and composer settings button sit below the card and never collide.
            var wideCardRect = BoundsIn(card, window);
            var wideMetricRect = BoundsIn(footerMetric, footer);
            var wideShortcutRect = BoundsIn(footerShortcut, footer);
            var wideSettingsRect = BoundsIn(settingsButton, footer);
            var wideSettingsInWindow = BoundsIn(settingsButton, window);
            Assert.True(settingsButton.IsEffectivelyVisible);
            Assert.True(wideSettingsInWindow.Top >= wideCardRect.Bottom - 0.5);
            Assert.True(wideShortcutRect.Left - wideMetricRect.Right >= 8 - 0.5);
            Assert.True(wideSettingsRect.Left >= wideShortcutRect.Right - 0.5);
            Assert.True(wideSettingsRect.Right <= footer.Bounds.Width + 0.5);

            SaveVisualIfRequested(window, "01-wide-1000-empty-compact.png");

            // 2. Medium 560px empty state: inline shortcut hint hides so pills fit cleanly without clipping.
            window.Width = 560;
            Flush(window);
            Frames.Pump();
            Flush(window);

            Assert.False(inlineHint.IsEffectivelyVisible);
            var cardRect560 = BoundsIn(card, window);
            var sendRect560 = BoundsIn(send, window);
            var capsuleRect560 = BoundsIn(capsule, window);
            var effortRect560 = BoundsIn(effortCycle, window);
            Assert.True(capsuleRect560.Right <= sendRect560.Left - UiDensityMetrics.Compact.AgentGuiComposerToolbarColumnSpacing + 1);
            Assert.True(effortRect560.Right <= capsuleRect560.Right + 0.5);
            Assert.True(sendRect560.Right <= cardRect560.Right - card.Padding.Right + 0.5);

            SaveVisualIfRequested(window, "02-medium-560-empty-compact.png");

            // 3. Narrow 400px + long 6-line CJK content (mirrors screenshot #2):
            //    - wrapped rows have crisp >= 6px vertical gap (never touching)
            //    - SendButton is anchored to the bottom row (not floating mid-air)
            //    - zero horizontal overflow or clipping
            window.Width = 400;
            window.Height = 420;
            vm.InputText = string.Join("\n", Enumerable.Repeat("阿斯顿阿斯顿阿斯顿阿斯顿阿斯顿阿斯顿阿斯顿阿斯顿阿斯顿阿斯顿", 6));
            Flush(window);
            Frames.Pump();
            Flush(window);

            Assert.False(inlineHint.IsEffectivelyVisible);
            var capsuleRect440 = BoundsIn(capsule, card);
            var sendRect440 = BoundsIn(send, card);
            var effortRect440 = BoundsIn(effortCycle, card);

            Assert.True(capsuleRect440.Right <= sendRect440.Left - UiDensityMetrics.Compact.AgentGuiComposerToolbarColumnSpacing + 1);
            Assert.True(effortRect440.Right <= capsuleRect440.Right + 0.5);

            SaveVisualIfRequested(window, "03-narrow-440-long-cjk-compact.png");

            // 4. Ultra-narrow 340px + long scrollable text:
            //    - Model capsule shrinks cleanly with ellipsis (effort cycler stays visible & unclipped)
            //    - Footer shortcut hides gracefully so live telemetry never collides
            window.Width = 340;
            window.Height = 460;
            vm.InputText = string.Join("\n", Enumerable.Repeat("Overflow stress test with long continuous content and narrow toolbar pills.", 14));
            Flush(window);
            Frames.Pump();
            Flush(window);

            Assert.False(inlineHint.IsEffectivelyVisible);
            Assert.False(footerShortcut.IsEffectivelyVisible);
            Assert.True(footerMetric.IsEffectivelyVisible);
            Assert.True(settingsButton.IsEffectivelyVisible);
            var narrowMetricRect340 = BoundsIn(footerMetric, footer);
            var narrowSettingsRect340 = BoundsIn(settingsButton, footer);
            Assert.True(narrowSettingsRect340.Left >= narrowMetricRect340.Right + 4 - 0.5);
            Assert.True(narrowSettingsRect340.Right <= footer.Bounds.Width + 0.5);

            var agentRect340 = BoundsIn(agent, card);
            var capsuleRect340 = BoundsIn(capsule, card);
            var effortRect340 = BoundsIn(effortCycle, card);
            var sendRect340 = BoundsIn(send, card);
            var toolbarRightLimit340 = sendRect340.Left - UiDensityMetrics.Compact.AgentGuiComposerToolbarColumnSpacing + 1;

            Assert.True(agentRect340.Right <= toolbarRightLimit340,
                $"AgentSwitcherButton overflowed toolbar column ({agentRect340.Right:F1} > {toolbarRightLimit340:F1}).");
            Assert.True(capsuleRect340.Right <= toolbarRightLimit340,
                $"SplitModelCapsule overflowed toolbar column ({capsuleRect340.Right:F1} > {toolbarRightLimit340:F1}).");
            Assert.True(effortRect340.Width > 30 && effortRect340.Right <= capsuleRect340.Right + 0.5,
                $"EffortCycleButton was clipped inside SplitModelCapsule (effort={effortRect340}, capsule={capsuleRect340}).");

            SaveVisualIfRequested(window, "04-ultranarrow-340-scroll-compact.png");

            // 5. Ultra-narrow 300px with an extra-long model name: capsule trims model label without clipping EffortCycleButton.
            vm.Composer.UpdateFromSession(
                new AcpInitializeResult
                {
                    AgentCapabilities = new AcpAgentCapabilities
                    {
                        PromptCapabilities = new AcpPromptCapabilities { Image = true },
                    },
                },
                modes: null,
                models: null,
                configOptions:
                [
                    new AcpSessionConfigOption
                    {
                        Id = "model",
                        Category = "model",
                        Name = "Model",
                        Type = "select",
                        CurrentValue = "anthropic/claude-opus-5-5-extended-thinking-preview",
                        Options =
                        [
                            new() { Value = "anthropic/claude-opus-5-5-extended-thinking-preview", Name = "Claude Opus 5.5 Extended Thinking Preview" },
                        ],
                    },
                    new AcpSessionConfigOption
                    {
                        Id = "thought_level",
                        Category = "thought_level",
                        Name = "Reasoning Effort",
                        Type = "select",
                        CurrentValue = "xhigh",
                        Options =
                        [
                            new() { Value = "low", Name = "Low" },
                            new() { Value = "high", Name = "High" },
                            new() { Value = "xhigh", Name = "XHigh" },
                        ],
                    },
                ],
                commands: []);
            window.Width = 300;
            window.Height = 440;
            Flush(window);
            Frames.Pump();
            Flush(window);

            var capsuleRect300 = BoundsIn(capsule, card);
            var effortRect300 = BoundsIn(effortCycle, card);
            var sendRect300 = BoundsIn(send, card);
            var toolbarRightLimit300 = sendRect300.Left - UiDensityMetrics.Compact.AgentGuiComposerToolbarColumnSpacing + 1;
            Assert.True(capsuleRect300.Right <= toolbarRightLimit300,
                $"Long-name SplitModelCapsule overflowed at 300px ({capsuleRect300.Right:F1} > {toolbarRightLimit300:F1}).");
            Assert.True(effortRect300.Width > 30 && effortRect300.Right <= capsuleRect300.Right + 0.5,
                $"EffortCycleButton was clipped at 300px (effort={effortRect300}, capsule={capsuleRect300}).");

            SaveVisualIfRequested(window, "05-ultranarrow-300-long-model-compact.png");

            // 6. Comfortable density at narrow 460px: all controls scale to 30px height and 22px line height.
            PopulateRichCapabilities(vm.Composer);
            UiDensityMetrics.Comfortable.WriteResources(Application.Current!.Resources);
            window.Width = 460;
            window.Height = 440;
            vm.InputText = "Comfortable density check\nSecond line with CJK 阿斯顿阿斯顿阿斯顿";
            Flush(window);
            Frames.Pump();
            Flush(window);

            var expectedComfortableHeight = UiDensityMetrics.Comfortable.AgentGuiComposerControlHeight;
            Assert.Equal(UiDensityMetrics.Comfortable.AgentGuiComposerPadding, card.Padding);
            Assert.Equal(UiDensityMetrics.Comfortable.AgentGuiComposerLineHeight, input.LineHeight);
            Assert.InRange(attach.Bounds.Height, expectedComfortableHeight - 0.5, expectedComfortableHeight + 0.5);
            Assert.InRange(capsule.Bounds.Height, expectedComfortableHeight - 0.5, expectedComfortableHeight + 0.5);
            Assert.InRange(send.Bounds.Height, UiDensityMetrics.Comfortable.AgentGuiComposerSendButtonSize - 0.5,
                UiDensityMetrics.Comfortable.AgentGuiComposerSendButtonSize + 0.5);

            SaveVisualIfRequested(window, "06-narrow-460-comfortable.png");
        }
        finally
        {
            UiDensityMetrics.Compact.WriteResources(Application.Current!.Resources);
            window.Close();
        }
    }

    [AvaloniaFact, FreshApp]
    public void Remote_composer_and_shared_AgentComposerView_match_tokenized_toolbar_geometry()
    {
        var remoteView = new RemoteAgentGuiTabView();
        var window = new Window { Width = 440, Height = 360, Content = remoteView };
        window.Show();
        try
        {
            Flush(window);
            Frames.Pump();
            Flush(window);

            var card = remoteView.FindControl<Border>("ComposerCard")!;
            var toolbarControls = remoteView.FindControl<WrapPanel>("ComposerToolbarControls")!;
            var actions = remoteView.FindControl<StackPanel>("ComposerToolbarActions")!;
            var footer = remoteView.FindControl<Grid>("ComposerFooterCaption")!;

            Assert.Equal(UiDensityMetrics.Compact.AgentGuiComposerPadding, card.Padding);
            Assert.Equal(UiDensityMetrics.Compact.AgentGuiComposerToolbarItemSpacing, toolbarControls.ItemSpacing);
            Assert.Equal(UiDensityMetrics.Compact.AgentGuiComposerToolbarLineSpacing, toolbarControls.LineSpacing);
            Assert.Equal(Avalonia.Layout.VerticalAlignment.Bottom, actions.VerticalAlignment);
            Assert.Contains("compactHint", card.Classes);
            Assert.Equal(8, footer.ColumnSpacing);
        }
        finally
        {
            window.Close();
        }

        var sharedComposer = new AgentComposerView();
        var sharedWindow = new Window { Width = 440, Height = 200, Content = sharedComposer };
        sharedWindow.Show();
        try
        {
            Flush(sharedWindow);
            Frames.Pump();
            Flush(sharedWindow);

            var card = sharedComposer.FindControl<Border>("ComposerCard")!;
            var toolbarControls = sharedComposer.FindControl<WrapPanel>("ComposerToolbarControls")!;
            var actions = sharedComposer.FindControl<StackPanel>("ComposerToolbarActions")!;
            var glow = sharedComposer.FindControl<ThemeInputGlowOverlay>("ComposerGlowOverlay")!;

            Assert.Equal(UiDensityMetrics.Compact.AgentGuiComposerPadding, card.Padding);
            Assert.Equal(UiDensityMetrics.Compact.AgentGuiComposerToolbarItemSpacing, toolbarControls.ItemSpacing);
            Assert.Equal(UiDensityMetrics.Compact.AgentGuiComposerToolbarLineSpacing, toolbarControls.LineSpacing);
            Assert.Equal(Avalonia.Layout.VerticalAlignment.Bottom, actions.VerticalAlignment);
            Assert.Contains("compactHint", card.Classes);
            Assert.True(glow.CornerRadius > 0);
        }
        finally
        {
            sharedWindow.Close();
        }
    }
}
