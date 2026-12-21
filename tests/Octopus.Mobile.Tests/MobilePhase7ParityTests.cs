using System.Net;
using System.Text;
using System.Text.Json;
using Octopus.Mobile.Common;
using Octopus.Mobile.Diagnostics;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Notifications;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Teams;
using Octopus.Mobile.Voice;
using Xunit;

namespace Octopus.Mobile.Tests;

public sealed class MobilePhase7ParityTests
{
    private static readonly byte[] FakeWavBytes =
    [
        (byte)'R', (byte)'I', (byte)'F', (byte)'F', 0x24, 0x00, 0x00, 0x00,
        (byte)'W', (byte)'A', (byte)'V', (byte)'E', (byte)'f', (byte)'m', (byte)'t', (byte)' ',
        0x10, 0x00, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00,
        0x80, 0x3E, 0x00, 0x00, 0x00, 0x7D, 0x00, 0x00,
        0x02, 0x00, 0x10, 0x00, (byte)'d', (byte)'a', (byte)'t', (byte)'a',
        0x04, 0x00, 0x00, 0x00, 0x01, 0x02, 0x03, 0x04,
    ];

    [Fact]
    public void NotificationRouter_EnforcesQuietHoursTiersCategoriesHostMuteAndRedaction()
    {
        var prefs = new MobilePreferences();
        var clock = new TestTimeProvider(new DateTimeOffset(2026, 12, 19, 23, 30, 0, TimeSpan.Zero));
        var router = new MobileNotificationRouter(prefs, clock);

        var dispatched = new List<MobileNotificationItem>();
        MobileLiveActivitySnapshot? liveSnapshot = null;
        var prevDispatch = MobileHost.OnNotificationDispatched;
        var prevLive = MobileHost.OnLiveActivitySync;
        MobileHost.OnNotificationDispatched = dispatched.Add;
        MobileHost.OnLiveActivitySync = s => liveSnapshot = s;

        try
        {
            var approvalEvent = new MobileNotificationEvent(
                MobileNotificationEventKind.ApprovalRequired,
                "Approval needed on MacBook",
                "Run deploy with Bearer super-secret-jwt-token-12345 and sk-proj-secretkey987654321",
                HostId: "mac",
                HostName: "MacBook Pro",
                SessionId: "sess-1");
            var completedEvent = new MobileNotificationEvent(
                MobileNotificationEventKind.TurnCompleted,
                "Build completed",
                "All tests green",
                HostId: "mac",
                HostName: "MacBook Pro",
                SessionId: "sess-1");
            var failedEvent = new MobileNotificationEvent(
                MobileNotificationEventKind.TurnFailed,
                "Build failed",
                "Compile error",
                HostId: "mac",
                HostName: "MacBook Pro",
                SessionId: "sess-1");
            var botEvent = new MobileNotificationEvent(
                MobileNotificationEventKind.BotMessage,
                "Release Guardian",
                "Daily check complete",
                HostId: "mac",
                BotId: "bot-ops");

            // 1. Overnight Quiet Hours: 22:00 -> 07:00
            prefs.QuietHoursEnabled = true;
            prefs.QuietHoursStartHour = 22;
            prefs.QuietHoursEndHour = 7;

            Assert.True(router.IsInQuietHours());
            Assert.Equal(MobileNotificationDispatchOutcome.SuppressedQuietHours, router.Route(approvalEvent).Outcome);
            Assert.Empty(dispatched);

            clock.SetLocalNow(new DateTimeOffset(2026, 12, 20, 6, 45, 0, TimeSpan.Zero));
            Assert.True(router.IsInQuietHours());
            Assert.Equal(MobileNotificationDispatchOutcome.SuppressedQuietHours, router.Route(approvalEvent).Outcome);

            clock.SetLocalNow(new DateTimeOffset(2026, 12, 20, 7, 0, 0, TimeSpan.Zero));
            Assert.False(router.IsInQuietHours());
            var dispatchedResult = router.Route(approvalEvent);
            Assert.True(dispatchedResult.Dispatched);
            Assert.NotNull(dispatchedResult.Item);
            Assert.DoesNotContain("super-secret-jwt-token-12345", dispatchedResult.Item!.Body, StringComparison.Ordinal);
            Assert.DoesNotContain("sk-proj-secretkey987654321", dispatchedResult.Item.Body, StringComparison.Ordinal);
            Assert.Single(dispatched);

            // 2. Same-day Quiet Hours: 13:00 -> 15:00
            prefs.QuietHoursStartHour = 13;
            prefs.QuietHoursEndHour = 15;

            clock.SetLocalNow(new DateTimeOffset(2026, 12, 20, 12, 59, 0, TimeSpan.Zero));
            Assert.False(router.IsInQuietHours());

            clock.SetLocalNow(new DateTimeOffset(2026, 12, 20, 13, 15, 0, TimeSpan.Zero));
            Assert.True(router.IsInQuietHours());
            Assert.Equal(MobileNotificationDispatchOutcome.SuppressedQuietHours, router.Route(completedEvent).Outcome);

            clock.SetLocalNow(new DateTimeOffset(2026, 12, 20, 15, 0, 0, TimeSpan.Zero));
            Assert.False(router.IsInQuietHours());
            prefs.QuietHoursEnabled = false;

            // 3. Notification Tiers: ActionRequiredOnly & Silent
            prefs.NotificationTier = MobileNotificationTier.ActionRequiredOnly;
            Assert.Equal(MobileNotificationDispatchOutcome.SuppressedTier, router.Route(completedEvent).Outcome);
            Assert.Equal(MobileNotificationDispatchOutcome.SuppressedTier, router.Route(botEvent).Outcome);
            Assert.True(router.Route(failedEvent).Dispatched);
            Assert.True(router.Route(approvalEvent with { Id = "appr-2" }).Dispatched);

            prefs.NotificationTier = MobileNotificationTier.Silent;
            Assert.Equal(MobileNotificationDispatchOutcome.SuppressedTier, router.Route(approvalEvent).Outcome);
            Assert.Equal(MobileNotificationDispatchOutcome.SuppressedTier, router.Route(failedEvent).Outcome);

            // 4. Category toggles under All
            prefs.NotificationTier = MobileNotificationTier.All;
            prefs.NotifyCompleted = false;
            Assert.Equal(MobileNotificationDispatchOutcome.SuppressedCategory, router.Route(completedEvent).Outcome);
            prefs.NotifyCompleted = true;
            Assert.True(router.Route(completedEvent).Dispatched);
            Assert.True(router.Route(botEvent).Dispatched);

            prefs.NotifyApprovals = false;
            Assert.Equal(MobileNotificationDispatchOutcome.SuppressedCategory, router.Route(approvalEvent).Outcome);
            prefs.NotifyApprovals = true;

            prefs.NotifyFailed = false;
            Assert.Equal(MobileNotificationDispatchOutcome.SuppressedCategory, router.Route(failedEvent).Outcome);
            prefs.NotifyFailed = true;

            // 5. Per-host mute & Master disable
            prefs.SetHostNotificationMuted("mac", true);
            Assert.Equal(MobileNotificationDispatchOutcome.SuppressedHostMuted, router.Route(approvalEvent).Outcome);
            prefs.SetHostNotificationMuted("mac", false);

            prefs.BackgroundNotificationsEnabled = false;
            Assert.Equal(MobileNotificationDispatchOutcome.SuppressedDisabled, router.Route(approvalEvent).Outcome);
            prefs.BackgroundNotificationsEnabled = true;

            // 6. Unread tracking, MarkRead, MarkAllRead, ClearAll, LiveActivity sync
            Assert.True(router.UnreadCount >= 4);
            var firstId = router.Items[0].Id;
            var countBefore = router.UnreadCount;
            Assert.True(router.MarkRead(firstId));
            Assert.Equal(countBefore - 1, router.UnreadCount);

            router.MarkAllRead();
            Assert.Equal(0, router.UnreadCount);

            var demoWorkspace = new Demo.DemoWorkspace();
            var synced = router.SyncLiveActivity(demoWorkspace);
            Assert.NotNull(liveSnapshot);
            Assert.Equal(synced, liveSnapshot);
            Assert.True(synced.WaitingApprovalCount >= 1);

            router.ClearAll();
            Assert.Empty(router.Items);
        }
        finally
        {
            MobileHost.OnNotificationDispatched = prevDispatch;
            MobileHost.OnLiveActivitySync = prevLive;
        }
    }

    [Fact]
    public void NotificationsPage_RendersInboxNavigatesToSessionAndBotAndIsReachableFromTabsAndSettings()
    {
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        using var phone = session.LaunchPhone();

        var host = session.Workspace.Hosts[0];
        var targetSession = host.Projects[0].Sessions[0];
        var targetBot = host.Bots[0];

        var sessionNotif = MobileHost.Notifications.Route(new MobileNotificationEvent(
            MobileNotificationEventKind.ApprovalRequired,
            "Approval requested",
            "Confirm dotnet test",
            HostId: host.Id,
            HostName: host.Name,
            ProjectId: host.Projects[0].Id,
            SessionId: targetSession.Id,
            Id: "n-sess"));
        var botNotif = MobileHost.Notifications.Route(new MobileNotificationEvent(
            MobileNotificationEventKind.BotMessage,
            "Release Guardian",
            "CI summary ready",
            HostId: host.Id,
            HostName: host.Name,
            BotId: targetBot.Id,
            Id: "n-bot"));
        Assert.True(sessionNotif.Dispatched);
        Assert.True(botNotif.Dispatched);
        Assert.Equal(2, MobileHost.Notifications.UnreadCount);

        // Reachable from MainTabsPage Activity header, Account tab, and SettingsPage.
        var mainTabs = Assert.IsType<MainTabsPage>(phone.Shell.MainTabs);
        session.PumpFrames(2);
        phone.Host.RunFrame();
        Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "main-tabs-notifications-btn"));

        mainTabs.SelectTab(MainTabsPage.TabAccountId);
        session.PumpFrames(2);
        phone.Host.RunFrame();
        Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "account-notifications-row"));

        phone.Shell.ShowSettings();
        session.PumpFrames(2);
        phone.Host.RunFrame();
        Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "settings-notifications-inbox-row"));

        // Open NotificationsPage and verify inbox items render.
        phone.Shell.ShowNotifications();
        session.PumpFrames(3);
        phone.Host.RunFrame();

        var page = Assert.IsType<NotificationsPage>(phone.Shell.TopPage);
        Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "notifications-page"));
        Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "notifications-summary"));
        Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "notification-item-n-sess"));
        Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "notification-item-n-bot"));

        // Tap session notification -> marks read and navigates to session page.
        Assert.True(page.TapNotification("n-sess"));
        session.PumpFrames(2);
        phone.Host.RunFrame();
        Assert.Equal(1, MobileHost.Notifications.UnreadCount);
        Assert.IsNotType<NotificationsPage>(phone.Shell.TopPage);

        // Navigate back and tap bot notification -> opens BotDetailPage.
        phone.Shell.Back();
        session.PumpFrames(2);
        Assert.True(page.TapNotification("n-bot"));
        session.PumpFrames(2);
        phone.Host.RunFrame();
        Assert.Equal(0, MobileHost.Notifications.UnreadCount);
        Assert.IsType<Bots.BotDetailPage>(phone.Shell.TopPage);
    }

    [Fact]
    public async Task TeamsPage_ListsTeamsSwitchesActiveSpaceRendersMachinesAndOpensTeamHostAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        using var phone = session.LaunchPhone();

        // Entry points on AccountTabView and DevicesTabView when signed in.
        var mainTabs = Assert.IsType<MainTabsPage>(phone.Shell.MainTabs);
        mainTabs.SelectTab(MainTabsPage.TabHostsId);
        session.PumpFrames(2);
        phone.Host.RunFrame();
        Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "devices-teams-entry"));

        mainTabs.SelectTab(MainTabsPage.TabAccountId);
        session.PumpFrames(2);
        phone.Host.RunFrame();
        Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "account-teams-row"));

        // Open TeamsPage via INavigator.ShowTeams()
        phone.Shell.ShowTeams();
        session.PumpFrames(3);
        phone.Host.RunFrame();

        var teamsPage = Assert.IsType<TeamsPage>(phone.Shell.TopPage);
        await teamsPage.RefreshAsync(ct);
        session.PumpFrames(3);
        phone.Host.RunFrame();

        Assert.Equal(2, teamsPage.Teams.Count);
        Assert.Equal("team-eng", teamsPage.ActiveTeamId);
        Assert.Equal(2, teamsPage.Machines.Count);
        Assert.Single(teamsPage.Sessions);
        Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "teams-space-list"));
        Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "team-space-team-eng"));
        Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "team-space-team-mobile"));
        Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "team-machine-tcm-build-01"));
        Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "team-machine-tsh-gpu-01"));
        Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "team-session-tsess-1"));

        // Switch active team space -> updates machines & sessions
        await teamsPage.SelectTeamAsync("team-mobile", ct);
        session.PumpFrames(3);
        phone.Host.RunFrame();

        Assert.Equal("team-mobile", session.Workspace.ActiveTeamId);
        Assert.Equal("team-mobile", teamsPage.ActiveTeamId);
        Assert.Single(teamsPage.Machines);
        Assert.Equal("tsh-mac-01", teamsPage.Machines[0].Id);
        Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "team-machine-tsh-mac-01"));

        // Open team machine -> navigates to HostPage
        var openedHost = await teamsPage.OpenMachineAsync(teamsPage.Machines[0], ct);
        session.PumpFrames(3);
        phone.Host.RunFrame();
        Assert.NotNull(openedHost);
        Assert.IsType<HostPage>(phone.Shell.TopPage);
    }

    [Fact]
    public async Task DiagnosticsServiceAndPage_CollectsSnapshotRedactsSecretsCopiesAndExportsToTempDirAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), $"octopus-mob-diag-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            // Seed a fake crash log containing secrets AND an outbox file in tempDir before initializing UI thread affinity.
            var crashPath = Path.Combine(tempDir, "crash-20261219.log");
            File.WriteAllText(
                crashPath,
                "InvalidOperationException: failed Authorization: Bearer top-secret-access-token-999 api_key=sk-ant-verysecret123456789");

            var outboxRecords = new List<QuickDispatchOutboxRecord>
            {
                new()
                {
                    Id = "out-1",
                    TargetKey = "proj:mac:p1",
                    TargetKind = "project",
                    HostId = "mac",
                    HostName = "MacBook Pro",
                    TargetId = "p1",
                    TargetLabel = "Octopus",
                    Prompt = "Run CI",
                    CreatedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                },
            };
            File.WriteAllText(
                Path.Combine(tempDir, MainTabsPage.OutboxFileName),
                JsonSerializer.Serialize(outboxRecords, QuickDispatchOutboxJsonContext.Default.ListQuickDispatchOutboxRecord));

            using var session = MobileAwTestApp.Fresh(signedIn: true);

            var clock = new TestTimeProvider(new DateTimeOffset(2026, 12, 19, 10, 0, 0, TimeSpan.Zero));
            var diagService = new MobileDiagnosticsService(capacity: 32, timeProvider: clock)
            {
                LatencyProbe = (host, _) => Task.FromResult<int?>(host.IsOnline ? 42 : null),
            };

            const string secretBearer = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiJ1c2VyIn0.signature123";
            const string secretRefresh = "refresh_secret_value_abc123";
            const string secretPassword = "MySuperPassword!99";
            const string secretPat = "octo_pat_live_1234567890abcdef";
            const string secretPem = "-----BEGIN PRIVATE KEY-----\nMIIEvQIBADANBgkqhkiG9w0BAQEFAASCBKcwggSj\n-----END PRIVATE KEY-----";

            diagService.Info("NET", $"Connected with Authorization: Bearer {secretBearer}");
            diagService.Warn("AUTH", $"refresh_token={secretRefresh} password={secretPassword} token={secretPat}");
            diagService.Error("SEC", $"Key leak attempt: {secretPem} octopus://pair?secret=pairing999");

            MobileHost.Diagnostics = diagService;
            using var phone = session.LaunchPhone();

            var snapshot = await diagService.CollectSnapshotAsync(session.Workspace, session.Account, tempDir, ct);
            Assert.Equal(1, snapshot.PendingOutboxCount);
            Assert.True(snapshot.ActiveSessionCount > 0);
            Assert.Single(snapshot.CrashLogSummaries);
            Assert.Equal(3, snapshot.RecentLogs.Count);
            Assert.Contains(snapshot.Hosts, h => h.LatencyMs == 42);

            var report = diagService.FormatReport(snapshot);

            // Strict secret redaction assertions across formatted report
            Assert.DoesNotContain(secretBearer, report, StringComparison.Ordinal);
            Assert.DoesNotContain(secretRefresh, report, StringComparison.Ordinal);
            Assert.DoesNotContain(secretPassword, report, StringComparison.Ordinal);
            Assert.DoesNotContain(secretPat, report, StringComparison.Ordinal);
            Assert.DoesNotContain("MIIEvQIBADANBgkqhkiG9w0BAQEFAASCBKcwggSj", report, StringComparison.Ordinal);
            Assert.DoesNotContain("pairing999", report, StringComparison.Ordinal);
            Assert.DoesNotContain("top-secret-access-token-999", report, StringComparison.Ordinal);
            Assert.DoesNotContain("sk-ant-verysecret123456789", report, StringComparison.Ordinal);
            Assert.Contains("[REDACTED]", report, StringComparison.Ordinal);

            // Headless UI: Settings entry -> DiagnosticsPage -> Copy -> Export -> Clear Logs
            phone.Shell.ShowSettings();
            session.PumpFrames(2);
            phone.Host.RunFrame();
            Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "settings-diagnostics-row"));

            phone.Shell.ShowDiagnostics();
            session.PumpFrames(3);
            phone.Host.RunFrame();

            var diagPage = Assert.IsType<DiagnosticsPage>(phone.Shell.TopPage);
            diagPage.DataDirectory = tempDir;
            diagPage.ExportDirectory = Path.Combine(tempDir, "exports");

            string? copiedText = null;
            diagPage.CopyToClipboardAsync = text =>
            {
                copiedText = text;
                return Task.FromResult(true);
            };

            await diagPage.RefreshAsync(ct);
            session.PumpFrames(3);
            phone.Host.RunFrame();

            Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "diagnostics-overview"));
            Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "diagnostics-hosts"));
            Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "diagnostics-crashes"));
            Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "diagnostics-logs"));

            var copied = await diagPage.CopyReportAsync(ct);
            Assert.True(copied);
            Assert.NotNull(copiedText);
            Assert.DoesNotContain(secretRefresh, copiedText!, StringComparison.Ordinal);

            var exported = await diagPage.ExportReportAsync(ct);
            Assert.True(File.Exists(exported.FilePath));
            var diskContent = await File.ReadAllTextAsync(exported.FilePath, ct);
            Assert.DoesNotContain(secretBearer, diskContent, StringComparison.Ordinal);
            Assert.DoesNotContain(secretPassword, diskContent, StringComparison.Ordinal);
            Assert.Contains("Octopus Mobile Diagnostics Report", diskContent, StringComparison.Ordinal);

            diagPage.ClearLogs();
            Assert.Empty(diagService.GetRecentLogs());
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); }
                catch (IOException) { }
            }
        }
    }

    [Fact]
    public async Task VoiceService_OpenAiWhisper_PostsMultipartFormAndParsesTranscriptAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        Uri? capturedUri = null;
        string? capturedAuth = null;
        string? capturedBody = null;

        using var handler = new StubHttpMessageHandler(async (req, token) =>
        {
            capturedUri = req.RequestUri;
            capturedAuth = req.Headers.Authorization?.ToString();
            capturedBody = req.Content is null ? null : await req.Content.ReadAsStringAsync(token);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"text":"Deploy Octopus release to staging"}""", Encoding.UTF8, "application/json"),
            };
        });

        using var voice = new MobileVoiceService(handler)
        {
            Engine = VoiceEngineKind.OpenAi,
            OpenAiEndpoint = "https://api.example.test/v1",
            OpenAiApiKey = "sk-test-openai-key",
            OpenAiModel = "whisper-1",
            Language = "en-US",
            Hotwords = "Octopus, AwAUI",
            CaptureAudioAsync = _ => Task.FromResult(FakeWavBytes),
        };

        string? committedEvent = null;
        voice.TranscriptCommitted += t => committedEvent = t;

        voice.BeginHoldToTalk();
        Assert.Equal(VoiceCaptureState.Listening, voice.State);

        var transcript = await voice.FinishHoldToTalkAsync(ct);
        Assert.Equal("Deploy Octopus release to staging", transcript);
        Assert.Equal("Deploy Octopus release to staging", committedEvent);
        Assert.Equal(VoiceCaptureState.Idle, voice.State);
        Assert.Equal(VoiceErrorCode.None, voice.ErrorCode);

        Assert.Equal(new Uri("https://api.example.test/v1/audio/transcriptions"), capturedUri);
        Assert.Equal("Bearer sk-test-openai-key", capturedAuth);
        Assert.NotNull(capturedBody);
        Assert.Contains("name=model", capturedBody!, StringComparison.Ordinal);
        Assert.Contains("whisper-1", capturedBody!, StringComparison.Ordinal);
        Assert.Contains("Octopus, AwAUI", capturedBody!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task VoiceService_Deepgram_PostsAudioWithTokenHeaderAndParsesTranscriptAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        Uri? capturedUri = null;
        string? capturedAuth = null;
        byte[]? capturedBytes = null;

        using var handler = new StubHttpMessageHandler(async (req, token) =>
        {
            capturedUri = req.RequestUri;
            capturedAuth = req.Headers.Authorization?.ToString();
            capturedBytes = req.Content is null ? null : await req.Content.ReadAsByteArrayAsync(token);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"results":{"channels":[{"alternatives":[{"transcript":"Run mobile parity suite"}]}]}}""",
                    Encoding.UTF8,
                    "application/json"),
            };
        });

        using var voice = new MobileVoiceService(handler)
        {
            Engine = VoiceEngineKind.Deepgram,
            DeepgramApiKey = "dg-secret-key-123",
            DeepgramModel = "nova-2",
            Language = "en-US",
        };

        var result = await voice.TranscribeAudioAsync(FakeWavBytes, ct);
        Assert.True(result.Succeeded);
        Assert.Equal("Run mobile parity suite", result.Transcript);
        Assert.Equal(VoiceCaptureState.Idle, voice.State);
        Assert.Equal("Token dg-secret-key-123", capturedAuth);
        Assert.NotNull(capturedUri);
        Assert.Equal("api.deepgram.com", capturedUri!.Host);
        Assert.Equal("/v1/listen", capturedUri.AbsolutePath);
        Assert.Contains("model=nova-2", capturedUri.Query, StringComparison.Ordinal);
        Assert.Contains("language=en", capturedUri.Query, StringComparison.Ordinal);
        Assert.Equal(FakeWavBytes, capturedBytes);
    }

    [Fact]
    public async Task VoiceService_AzureSpeech_PostsAudioWithSubscriptionKeyAndParsesDisplayTextAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        Uri? capturedUri = null;
        string? capturedKey = null;

        using var handler = new StubHttpMessageHandler((req, _) =>
        {
            capturedUri = req.RequestUri;
            capturedKey = req.Headers.TryGetValues("Ocp-Apim-Subscription-Key", out var vals) ? vals.FirstOrDefault() : null;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"RecognitionStatus":"Success","DisplayText":"Inspect diagnostics report."}""",
                    Encoding.UTF8,
                    "application/json"),
            });
        });

        using var voice = new MobileVoiceService(handler)
        {
            Engine = VoiceEngineKind.AzureSpeech,
            AzureSpeechRegion = "eastus",
            AzureSpeechKey = "azure-sub-key-456",
            Language = "zh-CN",
        };

        var result = await voice.TranscribeAudioAsync(FakeWavBytes, ct);
        Assert.True(result.Succeeded);
        Assert.Equal("Inspect diagnostics report.", result.Transcript);
        Assert.Equal("azure-sub-key-456", capturedKey);
        Assert.NotNull(capturedUri);
        Assert.Equal("eastus.stt.speech.microsoft.com", capturedUri!.Host);
        Assert.Contains("language=zh-CN", capturedUri.Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task VoiceService_NativeDelegateErrorsAndCancellation_AreHandledCleanlyAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var prevNative = MobileHost.NativeVoiceRecognizer;

        try
        {
            // 1. Native OS delegate invoked with configured language
            string? receivedLang = null;
            MobileHost.NativeVoiceRecognizer = (lang, _) =>
            {
                receivedLang = lang;
                return Task.FromResult("Hello from native recognizer");
            };

            using var nativeVoice = new MobileVoiceService
            {
                Engine = VoiceEngineKind.System,
                Language = "zh-CN",
            };
            nativeVoice.BeginHoldToTalk();
            var nativeText = await nativeVoice.FinishHoldToTalkAsync(ct);
            Assert.Equal("zh-CN", receivedLang);
            Assert.Equal("Hello from native recognizer", nativeText);

            // 2. Native unavailable when no delegate & no partial transcript
            MobileHost.NativeVoiceRecognizer = null;
            nativeVoice.BeginHoldToTalk();
            var missingText = await nativeVoice.FinishHoldToTalkAsync(ct);
            Assert.Null(missingText);
            Assert.Equal(VoiceCaptureState.Error, nativeVoice.State);
            Assert.Equal(VoiceErrorCode.Unavailable, nativeVoice.ErrorCode);
            Assert.False(string.IsNullOrWhiteSpace(nativeVoice.ErrorMessage));

            // 3. Missing API key returns NotConfigured
            using var missingKeyVoice = new MobileVoiceService
            {
                Engine = VoiceEngineKind.OpenAi,
                OpenAiApiKey = "",
            };
            var notConfigured = await missingKeyVoice.TranscribeAudioAsync(FakeWavBytes, ct);
            Assert.False(notConfigured.Succeeded);
            Assert.Equal(VoiceErrorCode.NotConfigured, notConfigured.ErrorCode);

            // 4. HTTP 401 returns Unauthorized with provider error message
            using var unauthHandler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("""{"error":{"message":"Invalid API key provided"}}""", Encoding.UTF8, "application/json"),
            }));
            using var unauthVoice = new MobileVoiceService(unauthHandler)
            {
                Engine = VoiceEngineKind.OpenAi,
                OpenAiApiKey = "bad-key",
            };
            var unauth = await unauthVoice.TranscribeAudioAsync(FakeWavBytes, ct);
            Assert.False(unauth.Succeeded);
            Assert.Equal(VoiceErrorCode.Unauthorized, unauth.ErrorCode);
            Assert.Contains("Invalid API key", unauth.ErrorMessage, StringComparison.Ordinal);

            // 5. Cancellation produces Cancelled state & error code cleanly
            using var slowHandler = new StubHttpMessageHandler(async (_, token) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(10), token);
                return new HttpResponseMessage(HttpStatusCode.OK);
            });
            using var cancelVoice = new MobileVoiceService(slowHandler)
            {
                Engine = VoiceEngineKind.Deepgram,
                DeepgramApiKey = "dg-key",
            };
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            var cancelled = await cancelVoice.TranscribeAudioAsync(FakeWavBytes, cts.Token);
            Assert.False(cancelled.Succeeded);
            Assert.Equal(VoiceErrorCode.Cancelled, cancelled.ErrorCode);
            Assert.Equal(VoiceCaptureState.Cancelled, cancelVoice.State);
        }
        finally
        {
            MobileHost.NativeVoiceRecognizer = prevNative;
        }
    }

    private sealed class TestTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _now = initialUtc;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public override DateTimeOffset GetUtcNow() => _now;

        public void SetLocalNow(DateTimeOffset value) => _now = value;
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request, cancellationToken);
    }
}
