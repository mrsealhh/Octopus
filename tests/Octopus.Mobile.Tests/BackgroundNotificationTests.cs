using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Octopus.Mobile.Common;
using Octopus.Mobile.Demo;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Notifications;
using Octopus.Mobile.Settings;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Terminals;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Protocol;
using Octopus.Remote.Tests;
using Octopus.Terminal;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>
/// Comprehensive unit and headless regression tests for Issue #138 Phase 1:
/// background local system notifications, transition monitor (foreground suppression, initial-sync suppression,
/// debounce &amp; cooldown deduplication, auto-cancel on resolution/foreground, preference toggles &amp; Settings UI),
/// <c>octopus://session</c> warm/cold deep-link routing, and mandatory stale-approval revalidation.
/// </summary>
public class BackgroundNotificationTests
{
    private sealed class RecordingNotificationPlatform : IMobileNotificationPlatform
    {
        public NotificationPermissionStatus CurrentStatus { get; set; } = NotificationPermissionStatus.NotDetermined;
        public NotificationPermissionStatus RequestResult { get; set; } = NotificationPermissionStatus.Granted;
        public int GetStatusCallCount { get; private set; }
        public int RequestPermissionCallCount { get; private set; }
        public ConcurrentQueue<MobileLocalNotification> Shown { get; } = new();
        public ConcurrentQueue<string> Cancelled { get; } = new();
        public int CancelAllCount { get; private set; }

        public Task<NotificationPermissionStatus> GetPermissionStatusAsync(CancellationToken cancellationToken = default)
        {
            GetStatusCallCount++;
            return Task.FromResult(CurrentStatus);
        }

        public Task<NotificationPermissionStatus> RequestPermissionAsync(CancellationToken cancellationToken = default)
        {
            RequestPermissionCallCount++;
            CurrentStatus = RequestResult;
            return Task.FromResult(RequestResult);
        }

        public void Show(MobileLocalNotification notification) => Shown.Enqueue(notification);

        public void Cancel(string identifier) => Cancelled.Enqueue(identifier);

        public void CancelAll() => CancelAllCount++;
    }

    private sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _utcNow = start;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow += delta;
    }

    private sealed class ControllableWorkspace : IRemoteWorkspace
    {
        public ObservableCollection<RemoteHost> Hosts { get; } = [];
        public ObservableCollection<AccountDevice> OtherDevices { get; } = [];
        public bool MirrorsTerminals => true;

        public Func<string, CancellationToken, Task<IReadOnlyList<RemotePendingApproval>>>? PendingApprovalsLookup { get; set; }
        public Func<RemoteHost, bool>? SupportsInboxPredicate { get; set; }
        public Func<RemoteHost, bool>? SupportsConversationsPredicate { get; set; }
        public Func<RemoteSession, CancellationToken, Task<RemoteConversation>>? OpenConversationHandler { get; set; }
        public Action? OnRefresh { get; set; }
        public int RefreshCount { get; private set; }
        public int ForegroundedCount { get; private set; }
        public int RespondApprovalCallCount { get; private set; }

        public event Action<BackgroundSessionActivityEvent>? BackgroundActivityChanged;

        public void EmitTransition(BackgroundSessionActivityEvent evt) => BackgroundActivityChanged?.Invoke(evt);

        public bool SupportsAcpInbox(RemoteHost host) => SupportsInboxPredicate?.Invoke(host) ?? true;

        public bool SupportsConversations(RemoteHost host) => SupportsConversationsPredicate?.Invoke(host) ?? false;

        public Task<IReadOnlyList<RemotePendingApproval>> ListPendingApprovalsAsync(RemoteHost host, CancellationToken cancellationToken = default) =>
            ListPendingApprovalsByHostIdAsync(host.Id, cancellationToken);

        public Task<IReadOnlyList<RemotePendingApproval>> ListPendingApprovalsByHostIdAsync(string hostId, CancellationToken cancellationToken = default) =>
            PendingApprovalsLookup is not null
                ? PendingApprovalsLookup(hostId, cancellationToken)
                : Task.FromResult<IReadOnlyList<RemotePendingApproval>>([]);

        public Task RespondPendingApprovalAsync(RemotePendingApproval approval, string optionId, CancellationToken cancellationToken = default)
        {
            RespondApprovalCallCount++;
            return Task.CompletedTask;
        }

        public Task<RemoteConversation> OpenConversationAsync(RemoteSession session, CancellationToken cancellationToken = default) =>
            OpenConversationHandler is not null
                ? OpenConversationHandler(session, cancellationToken)
                : throw new IOException("GUI conversations are not supported.");

        public Task<AccessOutcome> AccessWithPasswordAsync(RemoteHost host, string password, CancellationToken cancellationToken = default) =>
            Task.FromResult(AccessOutcome.Granted);

        public Task<RemoteSession> CreateSessionAsync(RemoteProject project, NewSessionRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public ITerminalConnectionFactory OpenTerminal(RemoteSession session) =>
            new DemoTerminalFactory(() => new DemoTerminalConnection("ready\r\n$ ", _ => null));

        public Task ClaimSizeAsync(RemoteSession session, int columns, int rows) => Task.CompletedTask;

        public Task ReleaseSizeAsync(RemoteSession session) => Task.CompletedTask;

        public PairingAttempt BeginPairing(RemoteHost host) => throw new NotSupportedException();

        public PairingAttempt AddHost(string target) => throw new NotSupportedException();

        public Task RefreshAsync()
        {
            RefreshCount++;
            OnRefresh?.Invoke();
            return Task.CompletedTask;
        }

        public void OnAppForegrounded() => ForegroundedCount++;
    }

    private sealed class StubConversation(RemoteSession session) : RemoteConversation(session)
    {
        public int RespondCallCount { get; private set; }
        public override Task SendAsync(string text, IReadOnlyList<string>? attachments = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public override Task CancelAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public override Task RespondAsync(ConversationPermissionEntry card, string optionId, CancellationToken cancellationToken = default)
        {
            RespondCallCount++;
            return Task.CompletedTask;
        }
        public override Task AnswerAsync(ConversationQuestionEntry card, IReadOnlyDictionary<string, IReadOnlyList<string>> answers, IReadOnlyDictionary<string, string> freeText, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public override Task SetOptionAsync(ConversationOptionKind kind, string value, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private static void ResetTestGlobals()
    {
        MobileHost.Notifications = NoOpMobileNotificationPlatform.Instance;
        MobileHost.NotifyForegrounded();
        MobileHost.ResetDeepLinkDeduplicationForTests();
        MobileHost.TakePendingDeepLink();
        MobilePreferences.Current.ResetToDefaults();
    }

    [Fact]
    public void SessionDeepLink_builds_parses_and_handles_invalid_uris_cleanly()
    {
        var uriText = SessionDeepLink.BuildUri("host/1", "proj 2", "item:3", "entry&4", MobileNotificationCategory.Approval);
        Assert.True(Uri.TryCreate(uriText, UriKind.Absolute, out var uri));
        Assert.True(SessionDeepLink.TryParse(uri, out var parsed));
        Assert.NotNull(parsed);
        Assert.Equal("host/1", parsed!.HostId);
        Assert.Equal("proj 2", parsed.ProjectId);
        Assert.Equal("item:3", parsed.ItemId);
        Assert.Equal("entry&4", parsed.EntryId);
        Assert.Equal("approval", parsed.Kind);

        Assert.Equal("host/1:item:3:entry&4", SessionDeepLink.BuildNotificationIdentifier("host/1", "item:3", "entry&4", MobileNotificationCategory.Approval));
        Assert.Equal("host/1:item:3:completed", SessionDeepLink.BuildNotificationIdentifier("host/1", "item:3", null, MobileNotificationCategory.Completed));
        Assert.Equal("host/1:item:3:failed", SessionDeepLink.BuildNotificationIdentifier("host/1", "item:3", "", MobileNotificationCategory.Failed));

        // Missing hostId or wrong scheme/host must be rejected.
        Assert.False(SessionDeepLink.TryParse(new Uri("octopus://session?itemId=i1"), out _));
        Assert.False(SessionDeepLink.TryParse(new Uri("https://session?hostId=h1"), out _));
        Assert.False(SessionDeepLink.TryParse(new Uri("octopus://pair?hostId=h1"), out _));
    }

    [Fact]
    public void Preferences_roundtrip_notification_flags_and_default_true_for_legacy_files()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-prefs-notify-").FullName;
        try
        {
            // Legacy file missing the new notification properties must default all 4 flags to true.
            File.WriteAllText(Path.Combine(dir, "mobile-prefs.json"), """{"compactDensity":false}""");
            MobilePreferences.Current.Load(dir);
            Assert.False(MobilePreferences.Current.CompactDensity);
            Assert.True(MobilePreferences.Current.BackgroundNotificationsEnabled);
            Assert.True(MobilePreferences.Current.NotifyApprovals);
            Assert.True(MobilePreferences.Current.NotifyCompleted);
            Assert.True(MobilePreferences.Current.NotifyFailed);

            // Persist custom values and reload from disk (source-gen NativeAOT JSON).
            MobilePreferences.Current.BackgroundNotificationsEnabled = false;
            MobilePreferences.Current.NotifyApprovals = false;
            MobilePreferences.Current.NotifyCompleted = true;
            MobilePreferences.Current.NotifyFailed = false;

            MobilePreferences.Current.ResetToDefaults();
            Assert.True(MobilePreferences.Current.BackgroundNotificationsEnabled);

            MobilePreferences.Current.Load(dir);
            Assert.False(MobilePreferences.Current.BackgroundNotificationsEnabled);
            Assert.False(MobilePreferences.Current.NotifyApprovals);
            Assert.True(MobilePreferences.Current.NotifyCompleted);
            Assert.False(MobilePreferences.Current.NotifyFailed);
        }
        finally
        {
            ResetTestGlobals();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Foreground_transitions_never_emit_notifications()
    {
        ResetTestGlobals();
        var workspace = new ControllableWorkspace();
        var platform = new RecordingNotificationPlatform();
        using var monitor = new BackgroundNotificationMonitor(
            workspace,
            platform,
            isBackgrounded: () => false,
            completedDebounce: TimeSpan.FromMilliseconds(20),
            sessionCooldown: TimeSpan.Zero,
            subscribeHostForegrounded: false);

        workspace.EmitTransition(new("h1", "Studio", "p1", "Octopus", "i1", "Build", SessionActivity.Working, SessionActivity.Waiting));
        workspace.EmitTransition(new("h1", "Studio", "p1", "Octopus", "i2", "Test", SessionActivity.Working, SessionActivity.Error));
        workspace.EmitTransition(new("h1", "Studio", "p1", "Octopus", "i3", "Lint", SessionActivity.Working, SessionActivity.Idle));

        await Task.Delay(80, TestContext.Current.CancellationToken);
        Assert.Empty(platform.Shown);
    }

    [Fact]
    public async Task Background_transitions_emit_approval_failed_completed_with_safe_body_and_fallback()
    {
        ResetTestGlobals();
        try
        {
            var host = new RemoteHost("h1", "Studio", HostLink.Lan, isPaired: true);
            var workspace = new ControllableWorkspace
            {
                PendingApprovalsLookup = (hostId, ct) =>
                {
                    if (hostId == "h1")
                    {
                        return Task.FromResult<IReadOnlyList<RemotePendingApproval>>(
                        [
                            new RemotePendingApproval(
                                host,
                                "i-approval",
                                "p1",
                                "Octopus",
                                "Deploy pipeline",
                                "claude",
                                "entry-42",
                                "permission",
                                "Run command with token=supersecret123456",
                                Detail: "curl -H 'Authorization: Bearer sk-verysecret123456789' https://internal",
                                Warning: null,
                                Options: []),
                        ]);
                    }
                    // Simulate slow host timing out on h2 so approval falls back cleanly.
                    return Task.Delay(Timeout.InfiniteTimeSpan, ct).ContinueWith<IReadOnlyList<RemotePendingApproval>>(_ => [], ct);
                },
            };
            var platform = new RecordingNotificationPlatform();
            using var monitor = new BackgroundNotificationMonitor(
                workspace,
                platform,
                isBackgrounded: () => true,
                completedDebounce: TimeSpan.FromMilliseconds(40),
                sessionCooldown: TimeSpan.Zero,
                approvalLookupTimeout: TimeSpan.FromMilliseconds(80),
                subscribeHostForegrounded: false);

            // 1. Any -> Waiting with ACP Inbox enrichment (entryId + sanitized summary, never dumping Detail/secrets).
            workspace.EmitTransition(new("h1", "Studio", "p1", "Octopus", "i-approval", "Deploy pipeline", SessionActivity.Working, SessionActivity.Waiting));
            Assert.True(WaitUntil(() => platform.Shown.Any(n => n.Identifier == "h1:i-approval:entry-42")));
            var approval = platform.Shown.Single(n => n.Identifier == "h1:i-approval:entry-42");
            Assert.Equal(MobileNotificationCategory.Approval, approval.Category);
            Assert.Contains("Octopus · Deploy pipeline", approval.Body);
            Assert.DoesNotContain("supersecret123456", approval.Body);
            Assert.DoesNotContain("sk-verysecret123456789", approval.Body);
            Assert.DoesNotContain("curl", approval.Body);
            Assert.Contains("entryId=entry-42", approval.DeepLinkUri);
            Assert.Contains("kind=approval", approval.DeepLinkUri);

            // 2. Any -> Waiting when lookup times out -> clean fallback to "{ProjectName} · {SessionTitle}" and category key.
            workspace.EmitTransition(new("h2", "MacBook", "p2", "Server", "i-fallback", "Fix race", SessionActivity.Idle, SessionActivity.Waiting));
            Assert.True(WaitUntil(() => platform.Shown.Any(n => n.Identifier == "h2:i-fallback:approval")));
            var fallback = platform.Shown.Single(n => n.Identifier == "h2:i-fallback:approval");
            Assert.Equal("Server · Fix race", fallback.Body);
            Assert.DoesNotContain("entryId=", fallback.DeepLinkUri);

            // 3. Working -> Error fires Failed immediately.
            workspace.EmitTransition(new("h1", "Studio", "p1", "Octopus", "i-err", "Compile", SessionActivity.Working, SessionActivity.Error));
            var failed = Assert.Single(platform.Shown, n => n.Category == MobileNotificationCategory.Failed);
            Assert.Equal("h1:i-err:failed", failed.Identifier);
            Assert.Equal("Octopus · Compile", failed.Body);
            Assert.Contains("kind=failed", failed.DeepLinkUri);

            // 4. Working -> Idle fires Completed after debounce.
            workspace.EmitTransition(new("h1", "Studio", "p1", "Octopus", "i-done", "Refactor", SessionActivity.Working, SessionActivity.Idle));
            Assert.True(WaitUntil(() => platform.Shown.Any(n => n.Identifier == "h1:i-done:completed")));
            var completed = platform.Shown.Single(n => n.Identifier == "h1:i-done:completed");
            Assert.Equal(MobileNotificationCategory.Completed, completed.Category);
            Assert.Equal("Octopus · Refactor", completed.Body);
            Assert.Contains("kind=completed", completed.DeepLinkUri);
        }
        finally
        {
            ResetTestGlobals();
        }
    }

    [Fact]
    public async Task Debounce_filters_transient_flickers_and_cooldown_deduplicates_per_session()
    {
        ResetTestGlobals();
        try
        {
            var clock = new ManualTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
            var workspace = new ControllableWorkspace();
            var platform = new RecordingNotificationPlatform();
            using var monitor = new BackgroundNotificationMonitor(
                workspace,
                platform,
                isBackgrounded: () => true,
                completedDebounce: TimeSpan.FromMilliseconds(400),
                sessionCooldown: TimeSpan.FromSeconds(5),
                timeProvider: clock,
                subscribeHostForegrounded: false);

            // Transient Working -> Idle -> Working flicker within debounce must NOT notify.
            workspace.EmitTransition(new("h1", "Studio", "p1", "Octopus", "i-flicker", "Watch", SessionActivity.Working, SessionActivity.Idle));
            await Task.Delay(30, TestContext.Current.CancellationToken);
            workspace.EmitTransition(new("h1", "Studio", "p1", "Octopus", "i-flicker", "Watch", SessionActivity.Idle, SessionActivity.Working));
            await Task.Delay(500, TestContext.Current.CancellationToken);
            Assert.Empty(platform.Shown);

            // First notification on session i-1 fires immediately (Failed).
            workspace.EmitTransition(new("h1", "Studio", "p1", "Octopus", "i-1", "Task 1", SessionActivity.Working, SessionActivity.Error));
            Assert.Single(platform.Shown);

            // Second transition on SAME session i-1 within 5s cooldown is suppressed.
            clock.Advance(TimeSpan.FromSeconds(2));
            workspace.EmitTransition(new("h1", "Studio", "p1", "Octopus", "i-1", "Task 1", SessionActivity.Error, SessionActivity.Waiting));
            await Task.Delay(50, TestContext.Current.CancellationToken);
            Assert.Single(platform.Shown);

            // Different session i-2 within same window STILL notifies (cooldown is per-session).
            workspace.EmitTransition(new("h1", "Studio", "p1", "Octopus", "i-2", "Task 2", SessionActivity.Working, SessionActivity.Error));
            Assert.Equal(2, platform.Shown.Count);

            // After 5s cooldown expires, i-1 can notify for a new category/identifier,
            // while repeating the exact same active identifier ("h1:i-1:failed") stays deduplicated.
            clock.Advance(TimeSpan.FromSeconds(4));
            workspace.EmitTransition(new("h1", "Studio", "p1", "Octopus", "i-1", "Task 1", SessionActivity.Working, SessionActivity.Error));
            Assert.Equal(2, platform.Shown.Count);

            workspace.EmitTransition(new("h1", "Studio", "p1", "Octopus", "i-1", "Task 1", SessionActivity.Working, SessionActivity.Waiting));
            Assert.True(WaitUntil(() => platform.Shown.Count == 3));
        }
        finally
        {
            ResetTestGlobals();
        }
    }

    [Fact]
    public async Task Approval_resolution_and_foregrounding_cancel_stale_notifications_without_spurious_completed()
    {
        ResetTestGlobals();
        try
        {
            var host = new RemoteHost("h1", "Studio", HostLink.Lan, isPaired: true);
            var workspace = new ControllableWorkspace
            {
                PendingApprovalsLookup = (_, _) => Task.FromResult<IReadOnlyList<RemotePendingApproval>>(
                [
                    new RemotePendingApproval(host, "i1", "p1", "Octopus", "Agent", "claude", "e-99", "permission", "Run tests", null, null, []),
                ]),
            };
            var platform = new RecordingNotificationPlatform();
            var backgrounded = true;
            using var monitor = new BackgroundNotificationMonitor(
                workspace,
                platform,
                isBackgrounded: () => backgrounded,
                completedDebounce: TimeSpan.FromMilliseconds(40),
                sessionCooldown: TimeSpan.Zero,
                subscribeHostForegrounded: false);

            // Emit Approval notification.
            workspace.EmitTransition(new("h1", "Studio", "p1", "Octopus", "i1", "Agent", SessionActivity.Working, SessionActivity.Waiting));
            Assert.True(WaitUntil(() => platform.Shown.Any(n => n.Identifier == "h1:i1:e-99")));

            // Waiting -> Idle resolves the approval: cancels the approval notification and must NOT emit Completed.
            workspace.EmitTransition(new("h1", "Studio", "p1", "Octopus", "i1", "Agent", SessionActivity.Waiting, SessionActivity.Idle));
            Assert.Contains("h1:i1:e-99", platform.Cancelled);
            await Task.Delay(100, TestContext.Current.CancellationToken);
            Assert.DoesNotContain(platform.Shown, n => n.Category == MobileNotificationCategory.Completed);

            // Emit Completed on i2, then return to foreground -> cleared automatically on foreground.
            workspace.EmitTransition(new("h1", "Studio", "p1", "Octopus", "i2", "Build", SessionActivity.Working, SessionActivity.Idle));
            Assert.True(WaitUntil(() => platform.Shown.Any(n => n.Identifier == "h1:i2:completed")));

            backgrounded = false;
            monitor.OnForegrounded();
            Assert.Contains("h1:i2:completed", platform.Cancelled);
        }
        finally
        {
            ResetTestGlobals();
        }
    }

    [Fact]
    public async Task Preference_toggles_selectively_suppress_master_and_per_category_notifications()
    {
        ResetTestGlobals();
        try
        {
            var workspace = new ControllableWorkspace();
            var platform = new RecordingNotificationPlatform();
            using var monitor = new BackgroundNotificationMonitor(
                workspace,
                platform,
                isBackgrounded: () => true,
                completedDebounce: TimeSpan.FromMilliseconds(20),
                sessionCooldown: TimeSpan.Zero,
                subscribeHostForegrounded: false);

            // Master switch off suppresses everything.
            MobilePreferences.Current.BackgroundNotificationsEnabled = false;
            workspace.EmitTransition(new("h1", "Studio", "p1", "Octopus", "i1", "A", SessionActivity.Working, SessionActivity.Waiting));
            workspace.EmitTransition(new("h1", "Studio", "p1", "Octopus", "i2", "B", SessionActivity.Working, SessionActivity.Error));
            workspace.EmitTransition(new("h1", "Studio", "p1", "Octopus", "i3", "C", SessionActivity.Working, SessionActivity.Idle));
            await Task.Delay(80, TestContext.Current.CancellationToken);
            Assert.Empty(platform.Shown);

            // Master on, only Failed enabled.
            MobilePreferences.Current.BackgroundNotificationsEnabled = true;
            MobilePreferences.Current.NotifyApprovals = false;
            MobilePreferences.Current.NotifyCompleted = false;
            MobilePreferences.Current.NotifyFailed = true;

            workspace.EmitTransition(new("h1", "Studio", "p1", "Octopus", "i1", "A", SessionActivity.Working, SessionActivity.Waiting));
            workspace.EmitTransition(new("h1", "Studio", "p1", "Octopus", "i2", "B", SessionActivity.Working, SessionActivity.Error));
            workspace.EmitTransition(new("h1", "Studio", "p1", "Octopus", "i3", "C", SessionActivity.Working, SessionActivity.Idle));
            await Task.Delay(80, TestContext.Current.CancellationToken);

            var only = Assert.Single(platform.Shown);
            Assert.Equal(MobileNotificationCategory.Failed, only.Category);
        }
        finally
        {
            ResetTestGlobals();
        }
    }

    [AvaloniaFact]
    public void Settings_page_requests_notification_permission_surfaces_denied_and_resets_defaults()
    {
        ResetTestGlobals();
        var platform = new RecordingNotificationPlatform
        {
            CurrentStatus = NotificationPermissionStatus.NotDetermined,
            RequestResult = NotificationPermissionStatus.Denied,
        };
        MobileHost.Notifications = platform;

        try
        {
            using var phone = new Phone();
            phone.Shell.ShowSettings();
            Phone.Settle();

            var settingsPage = phone.Top<SettingsPage>();
            var vm = (SettingsViewModel)settingsPage.DataContext!;
            List<string> toasts = [];
            vm.ToastRequested += toasts.Add;

            Assert.NotNull(settingsPage.FindControl<Control>("BackgroundNotificationsSwitch"));
            Assert.NotNull(settingsPage.FindControl<Control>("NotifyApprovalsSwitch"));
            Assert.NotNull(settingsPage.FindControl<Control>("NotifyCompletedSwitch"));
            Assert.NotNull(settingsPage.FindControl<Control>("NotifyFailedSwitch"));
            Assert.True(vm.BackgroundNotificationsEnabled);
            Assert.False(vm.IsNotificationPermissionDenied);

            // Toggle master switch off, then back on -> requests OS permission and surfaces Denied status cleanly.
            vm.BackgroundNotificationsEnabled = false;
            Assert.False(MobilePreferences.Current.BackgroundNotificationsEnabled);
            vm.BackgroundNotificationsEnabled = true;
            Assert.True(Phone.Until(() => vm.IsNotificationPermissionDenied));
            Assert.Equal(1, platform.RequestPermissionCallCount);
            Assert.Contains(toasts, t => t == MobileLangResources.Get(MobileLangResourceKind.SettingsNotificationPermissionDenied));
            Assert.True(settingsPage.FindControl<Control>("NotificationPermissionDeniedRow")!.IsVisible);

            // Per-category toggles update preferences and ResetDefaults restores them to true.
            vm.NotifyApprovals = false;
            vm.NotifyCompleted = false;
            vm.NotifyFailed = false;
            Assert.False(MobilePreferences.Current.NotifyApprovals);
            Assert.False(MobilePreferences.Current.NotifyCompleted);
            Assert.False(MobilePreferences.Current.NotifyFailed);

            vm.ResetDefaultsCommand.Execute(null);
            Phone.Pump();
            Assert.True(MobilePreferences.Current.BackgroundNotificationsEnabled);
            Assert.True(MobilePreferences.Current.NotifyApprovals);
            Assert.True(MobilePreferences.Current.NotifyCompleted);
            Assert.True(MobilePreferences.Current.NotifyFailed);
        }
        finally
        {
            ResetTestGlobals();
        }
    }

    [AvaloniaFact]
    public async Task RemoteWorkspace_suppresses_initial_sync_and_notifies_live_background_transitions_without_touching_ui()
    {
        ResetTestGlobals();
        var platform = new RecordingNotificationPlatform();
        MobileHost.Notifications = platform;

        await using var relay = new FakeRelay();
        await using var studio = await Computer.StartAsync(relay);
        var project = studio.Workspace.AddProject("Octopus", "/home/ada/code/Octopus");
        // Seed an item ALREADY Waiting before initial sync + a Working item that will transition while backgrounded.
        _ = studio.Workspace.AddItem(project, "已有审批会话", "claude", activity: ItemActivities.Waiting, surface: ItemSurfaces.Gui);
        var activeItem = studio.Workspace.AddItem(project, "后台任务", "claude", activity: ItemActivities.Working, surface: ItemSurfaces.Gui);
        _ = studio.Workspace.ConversationOf(activeItem.Id);

        using var phone = new RealPhone(relay);
        using var monitor = new BackgroundNotificationMonitor(
            phone.Remote.Workspace,
            platform,
            completedDebounce: TimeSpan.FromMilliseconds(60),
            sessionCooldown: TimeSpan.Zero,
            approvalLookupTimeout: TimeSpan.FromSeconds(3));

        phone.SignIn(relay);
        phone.Pair(studio);

        var host = phone.Remote.Workspace.Hosts.Single(h => h.Id == studio.Identity.Id);
        Assert.True(Phone.Until(() => host.Projects.Count == 1 && host.Projects[0].Sessions.Count == 2));

        try
        {
            // Initial host sync with an already-Waiting session must NOT have fired any notification.
            Assert.Empty(platform.Shown);

            // Background the phone: UI session activity stays untouched while backgrounded,
            // yet live Working -> Waiting emits an Approval notification enriched with entryId="p1".
            MobileHost.NotifyBackgrounded();
            phone.Remote.Workspace.OnAppBackgrounded();

            studio.Workspace.SetActivity(activeItem, ItemActivities.Waiting);

            Assert.True(Phone.Until(() => platform.Shown.Any(n => n.Category == MobileNotificationCategory.Approval), 5_000));
            var shown = platform.Shown.Single(n => n.Category == MobileNotificationCategory.Approval);
            Assert.Equal($"{studio.Identity.Id}:{activeItem.Id}:p1", shown.Identifier);
            Assert.Contains("Octopus · 后台任务", shown.Body);
            Assert.Contains("entryId=p1", shown.DeepLinkUri);

            // UI session collection must not have been mutated while backgrounded.
            var uiSession = host.Projects[0].Sessions.Single(s => s.Id == activeItem.Id);
            Assert.Equal(SessionActivity.Working, uiSession.Activity);

            // Resolving Waiting -> Working while backgrounded auto-cancels the stale approval notification.
            studio.Workspace.SetActivity(activeItem, ItemActivities.Working);
            Assert.True(Phone.Until(() => platform.Cancelled.Contains(shown.Identifier), 5_000));
        }
        finally
        {
            ResetTestGlobals();
        }
    }

    [AvaloniaFact]
    public void Session_deep_link_warm_and_cold_launch_routes_to_session_or_host_and_cancels_notification()
    {
        ResetTestGlobals();
        var platform = new RecordingNotificationPlatform();
        MobileHost.Notifications = platform;

        try
        {
            // Warm launch while signed in: routes directly to target session and cancels notification.
            using (var phone = new Phone(signedIn: true))
            {
                var mac = phone.Workspace.Hosts[0];
                var project = mac.Projects[0];
                var session = project.Sessions[1];
                var uri = new Uri(SessionDeepLink.BuildUri(mac.Id, project.Id, session.Id, entryId: null, MobileNotificationCategory.Completed));

                MobileHost.HandleDeepLink(uri);
                Assert.True(Phone.Until(() => phone.Shell.PendingSessionDeepLinkTask?.IsCompleted == true));
                Phone.Settle(200);

                var term = phone.Top<TerminalPage>();
                Assert.Same(session, ((TerminalViewModel)term.DataContext!).Session);
                Assert.Contains($"{mac.Id}:{session.Id}:completed", platform.Cancelled);

                // Closed / unknown session falls back cleanly to HostPage.
                MobileHost.ResetDeepLinkDeduplicationForTests();
                var closedUri = new Uri(SessionDeepLink.BuildUri(mac.Id, project.Id, "missing-session", entryId: null, MobileNotificationCategory.Completed));
                MobileHost.HandleDeepLink(closedUri);
                Assert.True(Phone.Until(() => phone.Shell.PendingSessionDeepLinkTask?.IsCompleted == true));
                Phone.Settle(200);

                var hostPage = phone.Top<HostPage>();
                Assert.Same(mac, ((HostViewModel)hostPage.DataContext!).Host);
            }

            // Cold launch before MobileShell attaches and before sign-in: queues until attached & signed in.
            MobileHost.ResetDeepLinkDeduplicationForTests();
            var coldWorkspace = new DemoWorkspace();
            var coldHost = coldWorkspace.Hosts[0];
            var coldProject = coldHost.Projects[0];
            var targetSession = coldProject.Sessions[1];
            var coldUri = new Uri(SessionDeepLink.BuildUri(coldHost.Id, coldProject.Id, targetSession.Id, entryId: null, MobileNotificationCategory.Failed));
            MobileHost.HandleDeepLink(coldUri);

            var coldAccount = new DemoAccount();
            coldAccount.SignOut();
            var coldShell = new MobileShell(coldWorkspace, coldAccount, useBotHomeRoot: false);
            var coldWindow = new Window { Width = MobileApp.PreviewWidth, Height = MobileApp.PreviewHeight, Content = coldShell };
            coldWindow.Show();
            Phone.Pump();
            try
            {
                // Still on WelcomePage while signed out.
                Assert.IsType<Account.WelcomePage>(coldShell.Top);

                // Sign in -> queued cold-launch deep link runs automatically!
                coldAccount.VerifyEmailSignInAsync("demo@example.com", "123456").GetAwaiter().GetResult();
                Assert.True(Phone.Until(() => coldShell.PendingSessionDeepLinkTask?.IsCompleted == true));
                Phone.Settle(200);

                var term = Assert.IsType<TerminalPage>(coldShell.Top);
                Assert.Same(targetSession, ((TerminalViewModel)term.DataContext!).Session);
            }
            finally
            {
                coldWindow.Close();
            }
        }
        finally
        {
            ResetTestGlobals();
        }
    }

    [AvaloniaFact]
    public void Stale_approval_revalidation_never_auto_approves_and_flags_handled_or_offline_approvals()
    {
        ResetTestGlobals();
        var platform = new RecordingNotificationPlatform();
        MobileHost.Notifications = platform;

        try
        {
            var workspace = new ControllableWorkspace();
            var host = new RemoteHost("h1", "Studio", HostLink.Lan, isPaired: true);
            var project = new RemoteProject(host, "p1", "Octopus", "/code/Octopus");
            var session = new RemoteSession(project, "i1", SessionKind.Agent, "Deploy") { IsGui = true, Activity = SessionActivity.Waiting };
            project.Sessions.Add(session);
            host.Projects.Add(project);
            workspace.Hosts.Add(host);

            var liveApproval = new RemotePendingApproval(
                host, "i1", "p1", "Octopus", "Deploy", "claude", "entry-live", "permission", "Run tests", null, null,
                [new RemoteApprovalOption("allow_once", "Allow", "allow_once")]);
            var activeApprovals = new List<RemotePendingApproval> { liveApproval };
            workspace.PendingApprovalsLookup = (_, _) => Task.FromResult<IReadOnlyList<RemotePendingApproval>>([.. activeApprovals]);

            var account = new DemoAccount();
            var shell = new MobileShell(workspace, account, useBotHomeRoot: false)
            {
                SessionDeepLinkSyncTimeout = TimeSpan.FromMilliseconds(300),
            };
            var window = new Window { Width = MobileApp.PreviewWidth, Height = MobileApp.PreviewHeight, Content = shell };
            window.Show();
            Phone.Pump();

            try
            {
                // 1. Entry STILL pending on host: navigates to session, NEVER auto-approves, no expired warning.
                var liveUri = new Uri(SessionDeepLink.BuildUri("h1", "p1", "i1", "entry-live", MobileNotificationCategory.Approval));
                MobileHost.HandleDeepLink(liveUri);
                Assert.True(Phone.Until(() => shell.PendingSessionDeepLinkTask?.IsCompleted == true));
                Phone.Pump();

                Assert.Equal(0, workspace.RespondApprovalCallCount);
                Assert.Null(shell.LastNoticeMessage);
                Assert.True(workspace.RefreshCount >= 1);
                Assert.True(workspace.ForegroundedCount >= 1);

                // 2. Entry ALREADY handled / removed on host: shows clear expired notice and never permits stale approval.
                activeApprovals.Clear();
                MobileHost.ResetDeepLinkDeduplicationForTests();
                var staleUri = new Uri(SessionDeepLink.BuildUri("h1", "p1", "i1", "entry-live", MobileNotificationCategory.Approval));
                MobileHost.HandleDeepLink(staleUri);
                Assert.True(Phone.Until(() => shell.PendingSessionDeepLinkTask?.IsCompleted == true));
                Phone.Pump();

                Assert.Equal(0, workspace.RespondApprovalCallCount);
                Assert.Equal(MobileLangResources.Get(MobileLangResourceKind.NotificationApprovalExpired), shell.LastNoticeMessage);

                // 3. Host offline when notification tapped: shows clear expired notice and never permits stale approval.
                host.Link = HostLink.Offline;
                MobileHost.ResetDeepLinkDeduplicationForTests();
                var offlineUri = new Uri(SessionDeepLink.BuildUri("h1", "p1", "i1", "entry-other", MobileNotificationCategory.Approval));
                MobileHost.HandleDeepLink(offlineUri);
                Assert.True(Phone.Until(() => shell.PendingSessionDeepLinkTask?.IsCompleted == true));
                Phone.Pump();

                Assert.Equal(0, workspace.RespondApprovalCallCount);
                Assert.Equal(MobileLangResources.Get(MobileLangResourceKind.NotificationApprovalExpired), shell.LastNoticeMessage);

                // 4. Fallback revalidation via AttachConversationAsync (OpenConversationAsync) when host lacks ACP Inbox.
                host.Link = HostLink.Lan;
                workspace.SupportsInboxPredicate = _ => false;
                workspace.SupportsConversationsPredicate = _ => true;
                var resolvedCard = new ConversationPermissionEntry("entry-conv-stale") { Title = "Run", IsResolved = true };
                var stubConv = new StubConversation(session);
                stubConv.Entries.Add(resolvedCard);
                workspace.OpenConversationHandler = (_, _) => Task.FromResult<RemoteConversation>(stubConv);

                MobileHost.ResetDeepLinkDeduplicationForTests();
                var convStaleUri = new Uri(SessionDeepLink.BuildUri("h1", "p1", "i1", "entry-conv-stale", MobileNotificationCategory.Approval));
                MobileHost.HandleDeepLink(convStaleUri);
                Assert.True(Phone.Until(() => shell.PendingSessionDeepLinkTask?.IsCompleted == true));
                Phone.Pump();

                Assert.Equal(0, stubConv.RespondCallCount);
                Assert.Equal(MobileLangResources.Get(MobileLangResourceKind.NotificationApprovalExpired), shell.LastNoticeMessage);
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            ResetTestGlobals();
        }
    }

    private sealed class UtcManualTimeProvider(DateTimeOffset startUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = startUtc;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void SetUtcNow(DateTimeOffset value) => _utcNow = value;
    }

    [Fact]
    public void Monitor_respects_three_tier_notification_presets_and_quiet_hours()
    {
        ResetTestGlobals();
        try
        {
            var workspace = new ControllableWorkspace();
            var platform = new RecordingNotificationPlatform();
            // 14:00 UTC (outside default 23:00–08:00 quiet hours).
            var clock = new UtcManualTimeProvider(new DateTimeOffset(2026, 6, 1, 14, 0, 0, TimeSpan.Zero));
            using var monitor = new BackgroundNotificationMonitor(
                workspace,
                platform,
                isBackgrounded: () => true,
                completedDebounce: TimeSpan.FromMilliseconds(10),
                sessionCooldown: TimeSpan.Zero,
                timeProvider: clock,
                subscribeHostForegrounded: false);

            // 1. ActionRequiredOnly suppresses Completed, still delivers Failed & Approval.
            MobilePreferences.Current.NotificationTier = MobileNotificationTier.ActionRequiredOnly;
            workspace.EmitTransition(new BackgroundSessionActivityEvent("h1", "Mac", "p1", "App", "s-done", "DoneTask", SessionActivity.Working, SessionActivity.Idle));
            Thread.Sleep(50);
            Assert.Empty(platform.Shown);

            workspace.EmitTransition(new BackgroundSessionActivityEvent("h1", "Mac", "p1", "App", "s-fail", "FailTask", SessionActivity.Working, SessionActivity.Error));
            Assert.True(WaitUntil(() => platform.Shown.Count == 1));
            Assert.Equal(MobileNotificationCategory.Failed, platform.Shown.First().Category);

            // 2. Silent tier suppresses even Failed and Approval banners.
            MobilePreferences.Current.NotificationTier = MobileNotificationTier.Silent;
            workspace.EmitTransition(new BackgroundSessionActivityEvent("h1", "Mac", "p1", "App", "s-fail-2", "FailTask2", SessionActivity.Working, SessionActivity.Error));
            Thread.Sleep(50);
            Assert.Single(platform.Shown);

            // 3. All tier + QuietHours enabled blocks banners at 23:30 and 07:30, allows at 08:05.
            MobilePreferences.Current.NotificationTier = MobileNotificationTier.All;
            MobilePreferences.Current.QuietHoursEnabled = true;
            clock.SetUtcNow(new DateTimeOffset(2026, 6, 1, 23, 30, 0, TimeSpan.Zero));
            workspace.EmitTransition(new BackgroundSessionActivityEvent("h1", "Mac", "p1", "App", "s-night-1", "NightFail", SessionActivity.Working, SessionActivity.Error));
            Thread.Sleep(50);
            Assert.Single(platform.Shown);

            clock.SetUtcNow(new DateTimeOffset(2026, 6, 2, 7, 30, 0, TimeSpan.Zero));
            workspace.EmitTransition(new BackgroundSessionActivityEvent("h1", "Mac", "p1", "App", "s-night-2", "EarlyFail", SessionActivity.Working, SessionActivity.Error));
            Thread.Sleep(50);
            Assert.Single(platform.Shown);

            clock.SetUtcNow(new DateTimeOffset(2026, 6, 2, 8, 5, 0, TimeSpan.Zero));
            workspace.EmitTransition(new BackgroundSessionActivityEvent("h1", "Mac", "p1", "App", "s-day-1", "DayFail", SessionActivity.Working, SessionActivity.Error));
            Assert.True(WaitUntil(() => platform.Shown.Count == 2));
        }
        finally
        {
            ResetTestGlobals();
        }
    }

    private static bool WaitUntil(Func<bool> predicate, int timeoutMs = 3000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (predicate()) return true;
            Thread.Sleep(15);
        }
        return predicate();
    }
}
