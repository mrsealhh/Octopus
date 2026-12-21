using AwA.Arc;
using AwAUI;
using AwAUI.UI;
using Octopus.App.Account;
using Octopus.App.AgentLauncher;
using Octopus.App.Bots;
using Octopus.App.Bots.Calendar;
using Octopus.App.Import;
using Octopus.App.Onboarding;
using Octopus.App.Prompts;
using Octopus.App.Settings;
using Octopus.App.Settings.Appearance;
using Octopus.App.Settings.General;
using Octopus.App.Settings.Skills;
using Octopus.App.Updates;
using Octopus.App.Localization;
using Octopus.Core.Settings;
using Octopus.Plugins.Customizations;
using Xunit;

namespace Octopus.App.Tests;

public sealed class SettingsBotsTests
{
    [Fact]
    public void Settings_view_mounts_and_switches_across_all_sections_and_devices()
    {
        using var session = AwTestApp.Fresh();
        var customizationService = new AgentCustomizationService(session.Paths.Home);
        var settingsView = new AwSettingsView
        {
            Settings = session.Settings,
            ThemeService = session.ThemeService,
            CustomizationService = customizationService,
            ProjectRoot = session.Paths.DataDirectory,
        };

        using var handle = session.MountNode(settingsView, new Size(1200, 800));

        string[] sections =
        [
            "general",
            "appearance",
            "agents",
            "providers",
            "mcp",
            "skills",
            "skills-locations",
            "budget",
            "workspace-cleanup",
            "sandboxes",
            "terminal",
            "ssh",
            "plugins",
            "voice",
            "remote",
            "account-devices",
            "remote-hosts",
            "shortcuts",
            "wallet",
            "experiments",
            "about",
        ];

        foreach (var section in sections)
        {
            settingsView.SelectSection(section);
            session.PumpFrames(2);
            var expected = section == "skills-locations" ? "skills" : section;
            Assert.Equal(expected, settingsView.ActiveSectionKey);
            var rootSlot = FindBySlot(handle.Root.RootElement, "settings-view");
            Assert.NotNull(rootSlot);
            Assert.Equal(expected, rootSlot.GetAttribute("data-active-section"));
        }

        // Switching to remote/cloud target device shows remote context bar on device-scoped pages.
        settingsView.SelectSection("agents");
        settingsView.SelectDevice(AwSettingsDeviceOption.RemoteKey("cloud-hk-01"));
        session.PumpFrames(2);
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "settings-remote-context-bar"));

        // Switching back to local restores local settings view cleanly.
        settingsView.SelectDevice(AwSettingsDeviceOption.LocalKey);
        session.PumpFrames(2);
        Assert.Null(FindBySlot(handle.Root.RootElement, "settings-remote-context-bar"));
    }

    [Fact]
    public void General_and_appearance_pages_switch_language_theme_accent_density_and_replay_stream_preview()
    {
        var previousLanguage = AppLangResources.CurrentLanguage;
        try
        {
            using var session = AwTestApp.Fresh();
            var general = new AwGeneralPageView { Settings = session.Settings };
            using (var genHandle = session.MountNode(general, new Size(900, 700)))
            {
                general.SetLanguage("en-US");
                session.PumpFrames(2);
                Assert.Equal("en-US", AppLangResources.CurrentLanguage);
                Assert.Equal("en-US", session.Settings.Current.Appearance.Language);

                general.SetLanguage("zh-CN");
                session.PumpFrames(2);
                Assert.Equal("zh-CN", AppLangResources.CurrentLanguage);
                Assert.Equal("zh-CN", session.Settings.Current.Appearance.Language);
                Assert.NotNull(FindBySlot(genHandle.Root.RootElement, "settings-general-page"));
            }

            var appearance = new AwAppearancePageView { ThemeService = session.ThemeService };
            using var appHandle = session.MountNode(appearance, new Size(960, 760));

            appearance.SelectThemeMode("dark");
            appearance.SelectAccent(ArcAccentPreset.Violet);
            appearance.SelectDensity(UiDensityValues.Comfortable);
            appearance.ReplayStreamPreview();
            session.PumpFrames(3);

            Assert.True(session.ThemeService.IsDark);
            Assert.Equal("dark", appHandle.Root.RootElement.GetAttribute("data-arc-theme"));
            Assert.Equal("violet", appHandle.Root.RootElement.GetAttribute("data-arc-accent"));
            Assert.Equal("comfortable", appHandle.Root.RootElement.GetAttribute("data-arc-density"));
            Assert.NotNull(FindBySlot(appHandle.Root.RootElement, "stream-reveal-preview"));

            appearance.SelectThemeMode("light");
            appearance.SelectAccent(ArcAccentPreset.Blue);
            session.PumpFrames(2);
            Assert.False(session.ThemeService.IsDark);
            Assert.Equal("light", appHandle.Root.RootElement.GetAttribute("data-arc-theme"));
            Assert.Equal("blue", appHandle.Root.RootElement.GetAttribute("data-arc-accent"));
        }
        finally
        {
            AppLangResources.SetLanguage(previousLanguage);
        }
    }

    [Fact]
    public void Custom_agent_and_skill_locations_page_discovers_and_syncs_in_isolated_temp_dirs()
    {
        using var session = AwTestApp.Fresh();
        var tempHome = session.Paths.Home;
        var projectRoot = Path.Combine(session.Paths.DataDirectory, "demo-repo");
        var skillDir = Path.Combine(tempHome, "my-skills", "review-guard");
        var agentDir = Path.Combine(projectRoot, ".github", "agents");
        Directory.CreateDirectory(skillDir);
        Directory.CreateDirectory(agentDir);
        File.WriteAllText(Path.Combine(skillDir, "SKILL.md"), "---\nname: Review Guard\ndescription: Checks strict analyzer rules\n---\n# Review Guard\n");
        File.WriteAllText(Path.Combine(agentDir, "migrator.agent.md"), "---\nname: Migrator\ndescription: AwAUI migration helper\n---\nYou help migrate views.\n");

        var customizationService = new AgentCustomizationService(tempHome);
        var section = new AwAgentCustomizationsSection
        {
            Settings = session.Settings,
            Service = customizationService,
            ProjectRoot = projectRoot,
        };

        using var handle = session.MountNode(section, new Size(960, 760));
        section.AddLocation(CustomizationKind.Skill, "~/my-skills");
        section.AddLocation(CustomizationKind.AgentFile, ".github/agents");
        session.PumpFrames(2);

        Assert.NotNull(FindBySlot(handle.Root.RootElement, "agent-customizations-section"));
        Assert.Contains(section.DiscoveredItems, i => i.Kind == CustomizationKind.Skill && i.Name == "review-guard");
        Assert.Contains(section.DiscoveredItems, i => i.Kind == CustomizationKind.AgentFile && i.Name == "migrator");

        var syncResult = section.RunSyncNow();
        session.PumpFrames(2);
        Assert.Equal(0, syncResult.FailedCount);
    }

    [Fact]
    public void Bots_workspace_and_calendar_views_mount_and_switch_modes_cleanly()
    {
        using var session = AwTestApp.Fresh();
        var workspace = new AwBotsWorkspaceView();
        using (var wsHandle = session.MountNode(workspace, new Size(1240, 800)))
        {
            Assert.NotNull(FindBySlot(wsHandle.Root.RootElement, "bots-workspace-view"));

            foreach (var mode in new[] { "bot", "group", "calendar", "connectors", "roots" })
            {
                workspace.SwitchMode(mode);
                session.PumpFrames(2);
                Assert.Equal(mode, workspace.CurrentMode);
            }

            // #406 Remote host IM channel wizard modal mounts cleanly with QR & remote guidance.
            workspace.OpenChannelWizard(isRemote: true);
            session.PumpFrames(2);
            Assert.NotNull(FindBySlot(wsHandle.Root.RootElement, "channel-setup-dialog"));
        }

        var calendar = new AwBotCalendarView { Bots = AwBotSampleData.CreateDefaultBots() };
        using var calHandle = session.MountNode(calendar, new Size(1160, 760));
        Assert.NotNull(FindBySlot(calHandle.Root.RootElement, "bot-calendar-view"));

        foreach (var view in new[] { "timeline", "week", "month", "tasks", "routines" })
        {
            calendar.SwitchView(view);
            session.PumpFrames(2);
            Assert.Equal(view, calendar.ActiveView);
        }
    }

    [Fact]
    public void Account_qr_pairing_and_onboarding_and_dialogs_render_without_exceptions()
    {
        using var session = AwTestApp.Fresh();

        // 1. Account QR Pairing (AwA.Arc.QrCode) + 8-char access password rotation.
        var qrPairing = new AwAccountQrPairingView { HostName = "Test-MacBook" };
        using (var qrHandle = session.MountNode(qrPairing, new Size(800, 640)))
        {
            Assert.NotNull(FindBySlot(qrHandle.Root.RootElement, "account-qr-pairing-view"));
            var initialUri = qrPairing.CurrentPairingPayload;
            Assert.StartsWith("octopus://pair?", initialUri, StringComparison.Ordinal);

            qrPairing.RefreshPairingCode();
            session.PumpFrames(2);
            Assert.Equal(9, qrPairing.CurrentAccessPassword.Length); // XXXX-XXXX
        }

        // 2. 4-step Onboarding Wizard.
        var onboarding = new AwOnboardingView { Settings = session.Settings, ThemeService = session.ThemeService };
        using (var onbHandle = session.MountNode(onboarding, new Size(1024, 720)))
        {
            Assert.NotNull(FindBySlot(onbHandle.Root.RootElement, "onboarding-view"));
            for (var step = 0; step <= 3; step++)
            {
                onboarding.GoToStep(step);
                session.PumpFrames(2);
                Assert.Equal(step, onboarding.CurrentStepIndex);
            }
        }

        // 3. OPIP v1 deep-link Provider Import dialog with masked API key redaction.
        const string deepLink = "octopus://provider/import?v=1&name=DemoRelay&protocol=anthropic&baseUrl=https%3A%2F%2Fapi.demo.dev&apiKey=sk-ant-secret-99887766";
        var providerImport = new AwProviderImportDialogView { ImportUriText = deepLink };
        using (var importHandle = session.MountNode(providerImport, new Size(640, 720)))
        {
            Assert.NotNull(FindBySlot(importHandle.Root.RootElement, "provider-import-dialog"));
            Assert.Equal("api.demo.dev", providerImport.TargetHostSummary);
            Assert.False(providerImport.HasInsecureHttp);
            Assert.DoesNotContain("secret", providerImport.MaskedApiKey, StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith("sk-a", providerImport.MaskedApiKey, StringComparison.Ordinal);
            Assert.EndsWith("7766", providerImport.MaskedApiKey, StringComparison.Ordinal);
        }

        // 4. Account Sign-In, Menu, Launcher, External Import, Updates, and Prompts.
        using (var h1 = session.MountNode(new AwAccountSignInOverlay(), new Size(600, 520)))
        {
            Assert.NotNull(FindBySlot(h1.Root.RootElement, "account-signin-overlay"));
        }

        using (var h2 = session.MountNode(new AwAccountMenuView(), new Size(340, 320)))
        {
            Assert.NotNull(FindBySlot(h2.Root.RootElement, "account-menu-view"));
        }

        using (var h3 = session.MountNode(new AwAgentLaunchPanel(), new Size(440, 640)))
        {
            Assert.NotNull(FindBySlot(h3.Root.RootElement, "agent-launch-panel"));
        }

        using (var h4 = session.MountNode(new AwLauncherMenuView(), new Size(360, 420)))
        {
            Assert.NotNull(FindBySlot(h4.Root.RootElement, "launcher-menu-view"));
        }

        using (var h5 = session.MountNode(new AwExternalImportDialogView(), new Size(540, 420)))
        {
            Assert.NotNull(FindBySlot(h5.Root.RootElement, "external-import-dialog"));
        }

        using (var h6 = session.MountNode(new AwUpdateCardView(), new Size(420, 260)))
        {
            Assert.NotNull(FindBySlot(h6.Root.RootElement, "update-card-view"));
        }

        using (var h7 = session.MountNode(new AwUpdateNotesDialogView(), new Size(600, 480)))
        {
            Assert.NotNull(FindBySlot(h7.Root.RootElement, "update-notes-dialog"));
        }

        using (var h8 = session.MountNode(new AwStarPromptView { Settings = session.Settings }, new Size(480, 160)))
        {
            Assert.NotNull(FindBySlot(h8.Root.RootElement, "star-prompt-view"));
        }

        using (var h9 = session.MountNode(new AwCoWorkPromptView { Settings = session.Settings }, new Size(480, 160)))
        {
            Assert.NotNull(FindBySlot(h9.Root.RootElement, "cowork-prompt-view"));
        }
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
}
