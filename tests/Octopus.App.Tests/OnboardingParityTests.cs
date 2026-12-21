using AwAUI;
using AwAUI.UI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.App.Composition;
using Octopus.App.Onboarding;
using Octopus.App.Runtime;
using Octopus.App.Shell;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Core.Settings;
using Octopus.Platform;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// Parity &amp; regression tests for the 6-stage fullscreen First-Run Onboarding experience
/// (<see cref="AwOnboardingView"/>, <see cref="AwAgentOrbitShowcase"/>, <see cref="AwOnboardingBackdrop"/>,
/// <see cref="AwA.Arc.Special.DotGrid"/>, <see cref="AwA.Arc.Special.GlassCard"/>,
/// <see cref="AwA.Arc.Special.CelebrateButton"/>, and <see cref="OctopusAwShell"/> fullscreen hosting).
/// </summary>
public sealed class OnboardingParityTests
{
    [Fact]
    public void WelcomeStage_MountsFluidBackdrop_OrbitShowcase_FullSizeMascot_And3GlassCards()
    {
        using var session = AwTestApp.Fresh();
        var view = new AwOnboardingView
        {
            Settings = session.Settings,
            ThemeService = session.ThemeService,
            PlatformServices = session.PlatformServices,
        };

        using var handle = session.MountNode(view, new Size(1280, 820));
        session.PumpFrames(6);

        var root = handle.Root.RootElement;
        Assert.NotNull(FindBySlot(root, "onboarding-view"));
        Assert.NotNull(FindBySlot(root, "onboarding-welcome-stage"));
        Assert.NotNull(FindBySlot(root, "onboarding-backdrop-fluid"));
        Assert.NotNull(FindBySlot(root, "onboarding-welcome-headline"));
        Assert.NotNull(FindBySlot(root, "onboarding-header"));
        Assert.NotNull(FindBySlot(root, "onboarding-lang-switch"));

        // Verify AwAgentOrbitShowcase renders all 8 orbiting agent nodes + 78x78 Octopus mascot.
        var orbitEl = FindBySlot(root, "onboarding-orbit-showcase");
        Assert.NotNull(orbitEl);
        Assert.Equal("claude", orbitEl.GetAttribute("data-selected-agent"));

        var orbitNodes = FindAllBySlot(root, "onboarding-orbit-node");
        Assert.Equal(8, orbitNodes.Count);

        var centerLogo = FindBySlot(FindBySlot(root, "onboarding-orbit-center")!, "octopus-brand-logo");
        Assert.NotNull(centerLogo);
        var logoRect = centerLogo.GetBoundingRect();
        Assert.True(logoRect.Width >= 70f, $"Expected 78px Octopus mascot, got {logoRect.Width}px");
        Assert.True(logoRect.Height >= 70f, $"Expected 78px Octopus mascot, got {logoRect.Height}px");

        // Verify 3 interactive GlassCard tutorial cards exist on Stage 0.
        var glassCards = FindAllByClassContains(root, "octo-onb-glass-card-arc");
        Assert.Equal(3, glassCards.Count);

        // Verify interactive fluid pointer swirl + frame pumping run cleanly without throwing.
        var backdrop = new AwOnboardingBackdrop { IsWelcomeMode = true, IsDarkTheme = true };
        using var backdropHandle = session.MountNode(backdrop, new Size(1280, 820));
        backdrop.PushPointerSwirl(320f, 240f);
        backdrop.PushPointerSwirl(420f, 280f);
        session.PumpFrames(8);
    }

    [Fact]
    public async Task WizardSteps_1Through5_MountDotGrid_LayoutWireframes_AndCompleteLaunch()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        var layoutState = new LayoutCustomizerState(session.Settings);
        var projectDir = Path.Combine(session.Paths.DataDirectory, "sample-repo");
        Directory.CreateDirectory(projectDir);

        AwOnboardingLaunchRequest? capturedRequest = null;
        var completedCount = 0;

        var view = new AwOnboardingView
        {
            Settings = session.Settings,
            ThemeService = session.ThemeService,
            LayoutState = layoutState,
            PlatformServices = session.PlatformServices,
            OnFirstSessionRequested = req => capturedRequest = req,
            OnCompleted = () => completedCount++,
        };

        using var handle = session.MountNode(view, new Size(1280, 820));
        var root = handle.Root.RootElement;

        // Stage 1: Workbench Layout (DotGrid backdrop + Classic/Codex wireframe cards + Stepper)
        view.GoToStep(AwOnboardingView.StepLayout);
        session.PumpFrames(4);
        Assert.NotNull(FindBySlot(root, "onboarding-layout-stage"));
        Assert.Single(FindAllByClassContains(root, "octo-onb-dotgrid-layer"));
        Assert.NotNull(FindBySlot(root, "onboarding-aurora-wizard"));
        Assert.NotNull(FindBySlot(root, "onboarding-stepper"));
        Assert.NotNull(FindBySlot(root, "onboarding-layout-classic"));
        Assert.NotNull(FindBySlot(root, "onboarding-layout-codex"));
        Assert.NotNull(FindBySlot(root, "onboarding-footer"));

        view.SelectLayout(WorkbenchLayoutPresets.Codex);
        session.PumpFrames(2);
        Assert.Equal(WorkbenchLayoutPresets.Codex, view.CurrentLayoutPreset);
        Assert.Equal(SidebarLayoutModes.CodexTree, session.Settings.Current.Layout.SidebarMode);
        Assert.False(session.Settings.Current.Layout.ShowActivityBar);

        view.SelectLayout(WorkbenchLayoutPresets.Classic);
        session.PumpFrames(2);
        Assert.Equal(WorkbenchLayoutPresets.Classic, view.CurrentLayoutPreset);
        Assert.Equal(SidebarLayoutModes.Classic, session.Settings.Current.Layout.SidebarMode);
        Assert.True(session.Settings.Current.Layout.ShowActivityBar);

        // Stage 2: Project directory
        view.GoToStep(AwOnboardingView.StepProject);
        session.PumpFrames(4);
        Assert.NotNull(FindBySlot(root, "onboarding-project-stage"));
        Assert.NotNull(FindBySlot(root, "onboarding-browse-folder"));

        // Stage 3: Agent CLI (MorphLoader + TextShimmer scan bar)
        view.GoToStep(AwOnboardingView.StepAgent);
        session.PumpFrames(4);
        Assert.NotNull(FindBySlot(root, "onboarding-agent-stage"));
        Assert.Single(FindAllByClassContains(root, "octo-onb-scan-bar"));

        // Stage 4: Model Backend (Native / NextCoWork / BYOK)
        view.GoToStep(AwOnboardingView.StepBackend);
        session.PumpFrames(4);
        Assert.NotNull(FindBySlot(root, "onboarding-backend-stage"));

        // Stage 5: Launch & CelebrateButton
        view.GoToStep(AwOnboardingView.StepLaunch);
        session.PumpFrames(4);
        Assert.NotNull(FindBySlot(root, "onboarding-launch-stage"));
        Assert.NotNull(FindBySlot(root, "onboarding-footer"));
        Assert.NotNull(FindBySlot(root, "onboarding-surface-gui"));
        Assert.NotNull(FindBySlot(root, "onboarding-surface-terminal"));

        // Complete onboarding and assert settings persistence + launch payload.
        var launchReq = await view.CompleteOnboardingAsync(ct);
        session.PumpFrames(2);
        Assert.NotNull(launchReq);
        Assert.NotNull(capturedRequest);
        Assert.Equal(1, completedCount);
        Assert.Equal(OnboardingStatus.Completed, session.Settings.Current.Onboarding.Status);
        Assert.Equal(OnboardingStep.Launch, session.Settings.Current.Onboarding.Step);
        Assert.Equal(WorkbenchLayoutPresets.Classic, launchReq.LayoutPreset);
    }

    [Fact]
    public async Task Shell_HostsOnboardingFullscreen_AndLaunchesFirstSessionIntoProjectDock()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        var projectDir = Path.Combine(session.Paths.DataDirectory, "first-project");
        Directory.CreateDirectory(projectDir);

        AwAppHost.Reset();
        try
        {
            AwAppHost.PlatformBackend = null;
            AwAppHost.ConfigureOverrides = services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IAppPaths>(session.Paths));
                services.Replace(ServiceDescriptor.Singleton<ISettingsStore>(session.Settings));
                services.Replace(ServiceDescriptor.Singleton<IAutoStartService, NoAutoStartService>());
                services.Replace(ServiceDescriptor.Singleton<ISecretStore>(new FileSecretStore(session.Paths)));
            };

            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            await runtime.InitializeAsync(ct);
            runtime.OpenOnboarding();

            var shell = new OctopusAwShell
            {
                Runtime = runtime,
                Settings = runtime.Settings,
                ThemeService = runtime.ThemeService,
            };

            using var shellSession = AwTestApp.Fresh();
            using (var handle = shellSession.MountNode(shell, new Size(1280, 820)))
            {
                shellSession.PumpFrames(4);

                var overlay = FindBySlot(handle.Root.RootElement, "octopus-onboarding-overlay");
                Assert.NotNull(overlay);
                var overlayRect = overlay.GetBoundingRect();
                Assert.True(overlayRect.Width >= 1270f, $"Onboarding overlay must be fullscreen, got width={overlayRect.Width}");
                Assert.True(overlayRect.Height >= 810f, $"Onboarding overlay must be fullscreen, got height={overlayRect.Height}");
            }

            await runtime.LaunchOnboardingFirstSessionAsync(
                new AwOnboardingLaunchRequest(
                    ProjectId: null,
                    ProjectPath: projectDir,
                    ProjectName: "first-project",
                    AgentId: "codex-stub",
                    BackendRef: null,
                    Surface: AgentSurface.Gui,
                    MakeDefault: true,
                    LayoutPreset: WorkbenchLayoutPresets.Codex),
                closeOnboarding: true,
                cancellationToken: ct);

            Assert.False(runtime.IsOnboardingOpen);
            Assert.NotNull(runtime.CurrentProject);
            Assert.Equal(projectDir, runtime.CurrentProject.Path);
            Assert.Equal(WorkbenchLayoutPresets.Codex, runtime.LayoutState.ActivePreset);
            Assert.Contains(runtime.CurrentProject.Items, static i => i.Kind == ProjectItemKind.Agent && i.AgentId == "codex-stub");
            runtime.Dispose();
        }
        finally
        {
            AwAppHost.Reset();
        }
    }

    [Fact]
    public void OrbitShowcase_SelectAgent_AndReducedMotion_WorkDeterministically()
    {
        using var session = AwTestApp.Fresh();
        var showcase = new AwAgentOrbitShowcase { ReduceMotion = true };

        using var handle = session.MountNode(showcase, new Size(400, 400));
        session.PumpFrames(2);

        var stage = FindBySlot(handle.Root.RootElement, "onboarding-orbit-showcase");
        Assert.NotNull(stage);
        Assert.Equal("claude", stage.GetAttribute("data-selected-agent"));

        showcase.SelectAgent("gemini");
        session.PumpFrames(2);
        Assert.Equal("gemini", showcase.SelectedAgentId);
        Assert.Equal("gemini", FindBySlot(handle.Root.RootElement, "onboarding-orbit-showcase")!.GetAttribute("data-selected-agent"));
    }

    private static Element? FindBySlot(Element root, string slot)
    {
        if (string.Equals(root.GetAttribute("data-slot"), slot, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            var found = FindBySlot(child, slot);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private static List<Element> FindAllBySlot(Element root, string slot)
    {
        var results = new List<Element>();
        CollectBySlot(root, slot, results);
        return results;
    }

    private static void CollectBySlot(Element el, string slot, List<Element> results)
    {
        if (string.Equals(el.GetAttribute("data-slot"), slot, StringComparison.Ordinal))
        {
            results.Add(el);
        }

        foreach (var child in el.Children)
        {
            CollectBySlot(child, slot, results);
        }
    }

    private static List<Element> FindAllByClassContains(Element root, string token)
    {
        var results = new List<Element>();
        CollectByClassContains(root, token, results);
        return results;
    }

    private static void CollectByClassContains(Element el, string token, List<Element> results)
    {
        if (el.Classes.Contains(token))
        {
            results.Add(el);
        }

        foreach (var child in el.Children)
        {
            CollectByClassContains(child, token, results);
        }
    }
}
