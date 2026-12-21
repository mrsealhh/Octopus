using AwAUI.UI;
using Octopus.Core.Updates;
using Octopus.Mobile.Account;
using Octopus.Mobile.Bots;
using Octopus.Mobile.Common;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Settings;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Protocol;
using Xunit;

namespace Octopus.Mobile.Tests;

public sealed class MobilePhase6DParityTests
{
    [Fact]
    public async Task WalletPage_LoadsBreakdownSwitchesTeamLaunchesCheckoutAndPollsOrderAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        var prevTopUp = MobileHost.SupportsExternalTopUp;
        MobileHost.SupportsExternalTopUp = true;
        Uri? openedUri = null;
        MobileHost.OpenBrowser = uri => openedUri = uri;

        try
        {
            using var phone = session.LaunchPhone();
            phone.Shell.ShowWallet();
            session.PumpFrames(3);
            phone.Host.RunFrame();

            var walletPage = Assert.IsType<WalletPage>(phone.Shell.TopPage);
            await walletPage.RefreshAsync(ct);
            session.PumpFrames(3);
            phone.Host.RunFrame();

            Assert.NotNull(walletPage.Status?.Wallet);
            Assert.NotNull(walletPage.Teams);
            Assert.NotNull(walletPage.RechargeOptions);
            Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "wallet-breakdown"));
            Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "wallet-team-switcher"));
            Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "wallet-recharge-card"));

            // Switch billing team
            await walletPage.SelectTeamAsync("team-eng", ct);
            session.PumpFrames(2);
            Assert.Equal("team-eng", walletPage.Status?.SelectedTeamId);

            // Pick currency + preset tier and launch Stripe Checkout
            walletPage.SelectCurrency("HKD");
            walletPage.SelectAmount(50m);
            await walletPage.StartRechargeAsync(ct);
            session.PumpFrames(3);
            phone.Host.RunFrame();

            Assert.NotNull(openedUri);
            Assert.StartsWith("https://checkout.stripe.com/", openedUri!.AbsoluteUri, StringComparison.Ordinal);
            Assert.NotNull(walletPage.ActiveOrder);
            Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "wallet-order-card"));

            var balanceBefore = walletPage.Status!.Wallet!.AvailableBalance;

            // Poll order status -> settles and credits balance
            await walletPage.CheckOrderStatusAsync(ct);
            session.PumpFrames(3);
            phone.Host.RunFrame();

            Assert.True(walletPage.ActiveOrder!.IsSettled);
            Assert.True(walletPage.Status!.Wallet!.AvailableBalance > balanceBefore);
        }
        finally
        {
            MobileHost.SupportsExternalTopUp = prevTopUp;
        }
    }

    [Fact]
    public async Task CloudMachines_LifecycleAndCardsRenderOnDevicesAndAccountTabsAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        using var phone = session.LaunchPhone();

        var mainTabs = Assert.IsType<MainTabsPage>(phone.Shell.MainTabs);

        // Devices tab renders Cloud Machine card
        mainTabs.SelectTab(MainTabsPage.TabHostsId);
        session.PumpFrames(3);
        phone.Host.RunFrame();
        Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "devices-cloud-card"));

        // Account tab renders Cloud Machine card
        mainTabs.SelectTab(MainTabsPage.TabAccountId);
        session.PumpFrames(3);
        phone.Host.RunFrame();
        Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "account-cloud-card"));

        // Wake -> Connect -> Stop -> Provision
        var wokenHost = await session.Workspace.WakeCloudAsync(cancellationToken: ct);
        Assert.NotNull(wokenHost);
        Assert.True(wokenHost!.IsCloud);
        Assert.True(session.Workspace.CloudMachine!.IsRunning);

        var connected = await session.Workspace.ConnectCloudHostAsync(wokenHost, ct);
        Assert.NotNull(connected);
        Assert.True(connected!.IsOnline);

        await session.Workspace.StopCloudAsync(session.Workspace.CloudMachine!.Id, ct);
        Assert.True(session.Workspace.CloudMachine!.IsHibernated);

        var provisioned = await session.Workspace.ProvisionCloudAsync("My Cloud Box", ct);
        Assert.NotNull(provisioned);
        Assert.Equal("My Cloud Box", provisioned!.Name);
        Assert.True(provisioned.IsRunning);
    }

    [Fact]
    public async Task PlatformPages_UsageTunnelsAndDesktopSettings_NavigateRenderAndMutateAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        using var phone = session.LaunchPhone();

        var host = session.Workspace.Hosts[0];

        // 1. UsagePage
        phone.Shell.ShowUsage(host);
        session.PumpFrames(3);
        phone.Host.RunFrame();

        var usagePage = Assert.IsType<UsagePage>(phone.Shell.TopPage);
        await usagePage.RefreshAsync(forceRefresh: true, ct);
        session.PumpFrames(3);
        phone.Host.RunFrame();

        Assert.NotNull(usagePage.Summary);
        Assert.True(usagePage.Summary!.Agents.Count >= 2);
        Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "usage-agent-card-claude"));
        Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "usage-agent-card-codex"));

        // 2. TunnelsPage
        phone.Shell.ShowTunnels(host);
        session.PumpFrames(3);
        phone.Host.RunFrame();

        var tunnelsPage = Assert.IsType<TunnelsPage>(phone.Shell.TopPage);
        await tunnelsPage.RefreshAsync(ct);
        session.PumpFrames(3);
        phone.Host.RunFrame();

        Assert.NotEmpty(tunnelsPage.SshHosts);
        Assert.NotEmpty(tunnelsPage.Tunnels);

        var runningTunnel = tunnelsPage.Tunnels.First(static t => t.IsActive);
        await tunnelsPage.StopTunnelAsync(runningTunnel, ct);
        Assert.False(tunnelsPage.Tunnels.First(t => t.TunnelId == runningTunnel.TunnelId).IsActive);

        await tunnelsPage.StartTunnelAsync(runningTunnel, ct);
        Assert.True(tunnelsPage.Tunnels.First(t => t.TunnelId == runningTunnel.TunnelId).IsActive);

        var createdTunnel = await tunnelsPage.CreateTunnelAsync(
            new CreateRemoteTunnelRequest("prod-api", "Redis Local", IsRemote: false, "127.0.0.1", 6379, "127.0.0.1", 6379),
            ct);
        Assert.NotNull(createdTunnel);
        Assert.Contains(tunnelsPage.Tunnels, t => t.TunnelId == createdTunnel!.TunnelId);

        await tunnelsPage.DeleteTunnelAsync(createdTunnel!, ct);
        Assert.DoesNotContain(tunnelsPage.Tunnels, t => t.TunnelId == createdTunnel!.TunnelId);

        // 3. DesktopSettingsPage
        phone.Shell.ShowDesktopSettings(host);
        session.PumpFrames(3);
        phone.Host.RunFrame();

        var desktopSettingsPage = Assert.IsType<DesktopSettingsPage>(phone.Shell.TopPage);
        await desktopSettingsPage.LoadAsync(ct);
        session.PumpFrames(3);
        phone.Host.RunFrame();

        Assert.NotNull(desktopSettingsPage.Settings);
        var originalCollab = desktopSettingsPage.Settings!.CollabEnabled;
        await desktopSettingsPage.UpdateAsync(new UpdateHostSettingsMessage { CollabEnabled = !originalCollab }, ct);
        session.PumpFrames(2);
        Assert.Equal(!originalCollab, desktopSettingsPage.Settings!.CollabEnabled);

        await desktopSettingsPage.RunCleanupAsync(ct);
        session.PumpFrames(2);
        Assert.Equal(0, desktopSettingsPage.Settings!.CleanupCandidateCount);
    }

    [Fact]
    public async Task BotDetailPage_EditsSoulMemoryCreatesChatAndTogglesPauseChannelWorkItemAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        using var phone = session.LaunchPhone();

        var bot = session.Workspace.Hosts[0].Bots[0];
        phone.Shell.ShowBot(bot, BotDetailTab.Home);
        session.PumpFrames(3);
        phone.Host.RunFrame();

        var detail = Assert.IsType<BotDetailPage>(phone.Shell.TopPage);
        Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "bot-doc-editor-card"));

        // Edit and save SOUL.md
        await detail.LoadDocumentAsync("SOUL.md", ct);
        detail.DocumentDraft = "# Updated Soul\nKeep builds green.";
        await detail.SaveDocumentAsync(ct);
        Assert.Equal("# Updated Soul\nKeep builds green.", bot.SoulMarkdown);

        // Edit and save MEMORY.md
        await detail.LoadDocumentAsync("MEMORY.md", ct);
        detail.DocumentDraft = "- Remember Phase 6D parity";
        await detail.SaveDocumentAsync(ct);
        Assert.Equal("- Remember Phase 6D parity", bot.MemoryMarkdown);

        // Toggle Pause / Resume
        await detail.TogglePausedAsync(true, ct);
        Assert.True(bot.IsPaused);
        Assert.False(bot.IsOnline);

        await detail.TogglePausedAsync(false, ct);
        Assert.False(bot.IsPaused);
        Assert.True(bot.IsOnline);

        // Toggle Channel enabled/disabled
        var channel = bot.Channels[0];
        await detail.ToggleChannelAsync(channel, false, ct);
        Assert.False(bot.Channels[0].Connected);

        await detail.ToggleChannelAsync(bot.Channels[0], true, ct);
        Assert.True(bot.Channels[0].Connected);

        // Toggle Work Item resolved
        var workItem = bot.Items[0];
        Assert.False(workItem.IsClosed);
        await detail.ToggleWorkItemAsync(workItem, ct);
        Assert.True(workItem.IsClosed);

        // Create Chat
        var beforeCount = bot.Sessions.Count;
        var chat = await detail.CreateChatAsync("Release Triage", ct);
        Assert.NotNull(chat);
        Assert.Equal(beforeCount + 1, bot.Sessions.Count);
        Assert.Equal("Release Triage", chat!.Title);
    }

    [Fact]
    public async Task BotCalendarPage_RendersSevenDayWeekStripAndMarksWorkItemsDoneAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        using var phone = session.LaunchPhone();

        var bot = session.Workspace.Hosts[0].Bots[0];
        phone.Shell.ShowBotCalendar(bot);
        session.PumpFrames(3);
        phone.Host.RunFrame();

        var calendar = Assert.IsType<BotCalendarPage>(phone.Shell.TopPage);
        Assert.Equal(7, calendar.WeekDays.Count);
        Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "bot-calendar-week-strip"));
        for (var i = 0; i < 7; i++)
        {
            Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, $"bot-calendar-day-{i}"));
        }

        // Unscheduled tasks section is projected by BotCalendarProjector
        Assert.NotEmpty(calendar.UnscheduledItems);
        Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "bot-calendar-unscheduled-header"));

        // Mark Done resolves item and removes it from unscheduled active list
        var unscheduled = calendar.UnscheduledItems[0];
        await calendar.MarkDoneAsync(unscheduled.Bot, unscheduled.Item, ct);
        session.PumpFrames(3);
        phone.Host.RunFrame();
        Assert.True(unscheduled.Item.IsClosed);

        // Week navigation shifts by 7 days
        var initialWeekStart = calendar.WeekStart;
        calendar.NextWeek();
        Assert.Equal(initialWeekStart.AddDays(7), calendar.WeekStart);
        calendar.PreviousWeek();
        Assert.Equal(initialWeekStart, calendar.WeekStart);
    }

    [Fact]
    public void SettingsPage_PersistsAllNewTogglesQuietHoursDeferAndClearsCache()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "octopus-mobile-prefs-6d-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var session = MobileAwTestApp.Fresh(signedIn: true);
            MobilePreferences.Current.Load(tempDir);

            var cacheDir = Path.Combine(tempDir, "cache");
            Directory.CreateDirectory(cacheDir);
            File.WriteAllText(Path.Combine(cacheDir, "thumb.bin"), "cached");

            using var phone = session.LaunchPhone();
            phone.Shell.ShowSettings();
            session.PumpFrames(3);
            phone.Host.RunFrame();

            var settingsPage = Assert.IsType<SettingsPage>(phone.Shell.TopPage);
            Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "settings-performance-group"));
            Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "settings-prefer-lan-mac"));
            Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "settings-clear-cache-btn"));
            Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "settings-update-defer"));

            // Mutate all newly exposed preference toggles
            MobilePreferences.Current.SuspendStreamInBackground = false;
            MobilePreferences.Current.SnapshotResyncOnResume = false;
            MobilePreferences.Current.NotifyApprovals = false;
            MobilePreferences.Current.NotifyCompleted = false;
            MobilePreferences.Current.NotifyFailed = false;
            MobilePreferences.Current.QuietHoursEnabled = true;
            MobilePreferences.Current.QuietHoursStartHour = 22;
            MobilePreferences.Current.QuietHoursEndHour = 7;
            MobilePreferences.Current.UpdateDeferDays = UpdateSettingValues.Defer7Days;

            session.PumpFrames(3);
            phone.Host.RunFrame();
            Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "settings-quiet-hours-controls"));

            // Clear cache removes cache folder and shows toast
            settingsPage.ClearCache();
            session.PumpFrames(2);
            phone.Host.RunFrame();
            Assert.False(Directory.Exists(cacheDir));
            Assert.False(string.IsNullOrWhiteSpace(settingsPage.StatusToast));

            // Reload from disk and verify persistence
            MobilePreferences.Current.ResetToDefaults();
            MobilePreferences.Current.Load(tempDir);
            Assert.False(MobilePreferences.Current.SuspendStreamInBackground);
            Assert.False(MobilePreferences.Current.SnapshotResyncOnResume);
            Assert.False(MobilePreferences.Current.NotifyApprovals);
            Assert.False(MobilePreferences.Current.NotifyCompleted);
            Assert.False(MobilePreferences.Current.NotifyFailed);
            Assert.True(MobilePreferences.Current.QuietHoursEnabled);
            Assert.Equal(22, MobilePreferences.Current.QuietHoursStartHour);
            Assert.Equal(7, MobilePreferences.Current.QuietHoursEndHour);
            Assert.Equal(UpdateSettingValues.Defer7Days, MobilePreferences.Current.UpdateDeferDays);
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    [Fact]
    public void HostPage_FiltersBySearchAndStatus_AndExposesPlatformAndSessionPickers()
    {
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        using var phone = session.LaunchPhone();

        var host = session.Workspace.Hosts[0];
        phone.Shell.ShowHost(host);
        session.PumpFrames(3);
        phone.Host.RunFrame();

        var hostPage = Assert.IsType<HostPage>(phone.Shell.TopPage);
        Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "host-platform-actions"));
        Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "host-open-usage"));
        Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "host-open-tunnels"));
        Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "host-open-desktop-settings"));

        var allSessions = hostPage.GetFilteredSessions();
        Assert.True(allSessions.Count >= 3);

        hostPage.SetStatusFilter("attention");
        var attentionSessions = hostPage.GetFilteredSessions();
        Assert.NotEmpty(attentionSessions);
        Assert.All(attentionSessions, static s => Assert.True(s.Activity is SessionActivity.Waiting or SessionActivity.Error));

        hostPage.SetStatusFilter("working");
        var workingSessions = hostPage.GetFilteredSessions();
        Assert.NotEmpty(workingSessions);
        Assert.All(workingSessions, static s => Assert.Equal(SessionActivity.Working, s.Activity));

        hostPage.SetStatusFilter("all");
        hostPage.SetSearchQuery("dotnet watch");
        var searched = hostPage.GetFilteredSessions();
        Assert.Single(searched);
        Assert.Equal("dotnet watch", searched[0].Title);

        hostPage.SelectProject(host.Projects[1].Id);
        hostPage.SelectAgent("codex");
        Assert.Equal(host.Projects[1].Id, hostPage.SelectedProjectId);
        Assert.Equal("codex", hostPage.SelectedAgentId);
    }

    [Fact]
    public async Task QuickDispatch_QueuesOfflineOutboxToDiskAndSupportsResendAndDiscardAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), "octopus-mobile-outbox-6d-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var session = MobileAwTestApp.Fresh(signedIn: true);
            var offlineHost = session.Workspace.Hosts.First(static h => h.IsPaired && !h.IsOnline);
            var offlineProject = new RemoteProject(offlineHost, "proj-offline-1", "OfflineApp", "~/offline", "#64748B");
            offlineHost.Projects.Add(offlineProject);

            using var phone = session.LaunchPhone();
            var mainTabs = Assert.IsType<MainTabsPage>(phone.Shell.MainTabs);
            mainTabs.OutboxDirectory = tempDir;

            var targets = mainTabs.BuildQuickDispatchTargets(session.Workspace);
            Assert.Contains(targets, static t => t.Kind == QuickDispatchTargetKind.Bot);
            Assert.Contains(targets, static t => t.Kind == QuickDispatchTargetKind.Project);

            var offlineTarget = targets.First(t => t.HostId == offlineHost.Id);
            mainTabs.OpenQuickDispatch();
            mainTabs.SelectQuickDispatchTarget(offlineTarget.Key);
            mainTabs.ApplyQuickPrompt("Run nightly diagnostics");
            await mainTabs.DispatchOrQueueAsync(ct);
            session.PumpFrames(3);
            phone.Host.RunFrame();

            // Persisted to quick-dispatch-outbox.json
            var outboxFile = Path.Combine(tempDir, MainTabsPage.OutboxFileName);
            Assert.True(File.Exists(outboxFile));
            Assert.Single(mainTabs.OutboxItems);
            var queuedId = mainTabs.OutboxItems[0].Id;

            // Reload from disk verifies persistence
            mainTabs.ReloadOutbox();
            Assert.Single(mainTabs.OutboxItems);
            Assert.Equal("Run nightly diagnostics", mainTabs.OutboxItems[0].Prompt);

            // Queue a second item and discard it
            mainTabs.OpenQuickDispatch("Second queued draft");
            mainTabs.SelectQuickDispatchTarget(offlineTarget.Key);
            await mainTabs.DispatchOrQueueAsync(ct);
            Assert.Equal(2, mainTabs.OutboxItems.Count);
            var discardId = mainTabs.OutboxItems[1].Id;
            mainTabs.DiscardOutboxItem(discardId);
            Assert.Single(mainTabs.OutboxItems);

            // Bring host online and Resend queued item
            offlineHost.Link = HostLink.Lan;
            var resent = await mainTabs.ResendOutboxItemAsync(queuedId, ct);
            Assert.True(resent);
            Assert.Empty(mainTabs.OutboxItems);
            Assert.Single(offlineProject.Sessions);
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    [Fact]
    public void MobileAssets_BuildAgentBadge_RendersEmbeddedSvgForKnownAgentsAndTileForFallback()
    {
        var claudeDoc = MobileAssets.TryGetAgentLogoDocument("claude");
        Assert.NotNull(claudeDoc);
        Assert.False(claudeDoc!.IsEmpty);

        var codexDoc = MobileAssets.TryGetAgentLogoDocument("codex");
        Assert.NotNull(codexDoc);
        Assert.False(codexDoc!.IsEmpty);

        var claudeBadge = MobileAssets.BuildAgentBadge("claude", "Claude", size: 32);
        var claudeDiv = Assert.IsType<Div>(claudeBadge);
        Assert.Equal("logo", claudeDiv.Attributes["data-agent-icon"]);
        Assert.Contains(claudeDiv.Children, static child => child is Svg);

        var unknownBadge = MobileAssets.BuildAgentBadge("nonexistent-custom-agent", "Custom Bot", "#123456", size: 32);
        var unknownDiv = Assert.IsType<Div>(unknownBadge);
        Assert.Equal("tile", unknownDiv.Attributes["data-agent-icon"]);
        Assert.DoesNotContain(unknownDiv.Children, static child => child is Svg);
    }
}
