using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using AwA.Arc.Editor.Lsp;
using AwA.Arc.QrCode;
using AwAUI;
using AwAUI.UI;
using Octopus.Agents;
using Octopus.App.Bots.Live;
using Octopus.App.Files;
using Octopus.App.Files.Live;
using Octopus.App.Remote;
using Octopus.App.Sidebar;
using Octopus.App.Bots;
using Octopus.App.Bots.Groups;
using Octopus.App.Common;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Platform;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class LiveBotRemoteLspTests
{
    [Fact]
    public void BotRuntimeBridge_drives_real_BotService_enforces_391_and_394_and_syncs_groups_and_calendar()
    {
        using var session = AwTestApp.Fresh();
        Directory.CreateDirectory(session.Paths.DataDirectory);
        Directory.CreateDirectory(session.Paths.Home);

        var realOctopus = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".octopus");
        Assert.False(session.Paths.Home.StartsWith(realOctopus, StringComparison.OrdinalIgnoreCase));

        var catalog = new AgentCatalog(session.Paths);
        var scanner = new StubAgentScanner();
        var pathComparer = new PathComparer(ignoreCase: OperatingSystem.IsMacOS() || OperatingSystem.IsWindows());
        var sidebar = new AwSidebarState();

        using var botStore = new JsonBotStore(session.Paths);
        using var groupStore = new JsonBotGroupStore(session.Paths);
        var home = new BotHomeManager(new BotRootOptions(session.Paths.Home));
        var botService = new BotService(botStore, catalog, scanner, session.Settings, pathComparer, home);
        var groupService = new BotGroupService(groupStore, botService, static () => null);
        using var bridge = new AwBotRuntimeBridge(
            botService,
            botStore,
            groupService,
            sidebar,
            session.PlatformServices.Dispatcher);

        bridge.Load();

        // 1. Create real Bots -> creates home files (SOUL.md, MEMORY.md, AGENTS.md, bot.json) on isolated disk.
        var botA = bridge.CreateBot(new NewBotRequest(
            Name: "PR Auditor",
            AgentId: "claude",
            Color: "#5B5BD6",
            TemplateId: "blank",
            Soul: "Audits pull requests and analyzer cleanliness."));
        var botB = bridge.CreateBot(new NewBotRequest(
            Name: "Release Shepherd",
            AgentId: "codex",
            Color: "#0284C7",
            TemplateId: "blank",
            Soul: "Tracks release checklists and nightly schedules."));

        Assert.Equal(2, bridge.Bots.Count);
        Assert.Equal(2, sidebar.BotCount);
        Assert.True(File.Exists(home.GetSoulPath(botA)));
        Assert.True(File.Exists(home.GetMemoryPath(botA)));
        Assert.True(File.Exists(home.GetAgentsPath(botA)));
        Assert.True(File.Exists(home.GetManifestPath(botA)));

        // 2. Add dated work item & cron schedule -> verify calendar snapshot + ICS export + AwBotCalendarView mount.
        var now = DateTimeOffset.UtcNow;
        var workItem = bridge.AddWorkItem(
            botA.Id,
            "Verify Wave 4 AwAUI Bridges",
            status: BotWorkItemStatus.Working,
            startAt: now.AddHours(-1),
            dueAt: now.AddHours(8),
            priority: BotWorkItemPriority.High,
            progress: 50);
        Assert.NotNull(workItem);

        var schedule = new BotSchedule
        {
            Id = "sch-nightly",
            Title = "Nightly NativeAOT Check",
            Prompt = "Check zero-reflection NativeAOT build health.",
            Cron = "0 9 * * *",
            Enabled = true,
            Kind = BotScheduleKinds.Custom,
            NextRunAt = now.AddHours(3),
        };
        Assert.True(bridge.UpsertSchedule(botA.Id, schedule));

        var snapshot = bridge.BuildCalendarSnapshot(now.AddDays(-1), now.AddDays(7));
        Assert.Contains(snapshot.ScheduledTasks, t => string.Equals(t.Item.Id, workItem!.Id, StringComparison.Ordinal));
        var ics = bridge.ExportCalendarIcs(botA.Id);
        Assert.Contains("BEGIN:VCALENDAR", ics, StringComparison.Ordinal);
        Assert.Contains("Verify Wave 4 AwAUI Bridges", ics, StringComparison.Ordinal);
        Assert.Contains("Nightly NativeAOT Check", ics, StringComparison.Ordinal);

        // 3. Create Bot Group and mount live AwBotsWorkspaceView, AwBotDetailView, AwBotGroupRoomView, AwBotCalendarView.
        var group = bridge.CreateGroup(new CreateBotGroupRequest("Wave 4 War Room", [botA.Id, botB.Id]));
        Assert.NotNull(group);
        Assert.Single(bridge.Groups);
        Assert.Equal(2, bridge.Groups[0].MemberBotIds.Count);

        using (var wsHandle = session.MountNode(bridge.CreateWorkspaceView("bot"), new Size(1200, 760)))
        {
            Assert.NotNull(FindByAttr(wsHandle.Root.RootElement, "data-slot", "bots-workspace-view"));
        }

        using (var detailHandle = session.MountNode(bridge.CreateBotDetailView(botA.Id), new Size(960, 680)))
        {
            var detail = FindByAttr(detailHandle.Root.RootElement, "data-slot", "bot-detail-view");
            Assert.NotNull(detail);
            Assert.Equal(botA.Id, detail!.GetAttribute("data-bot-id"));
        }

        using (var groupHandle = session.MountNode(bridge.CreateGroupRoomView(group!.Id), new Size(960, 680)))
        {
            Assert.NotNull(FindByAttr(groupHandle.Root.RootElement, "data-slot", "bot-group-room"));
        }

        using (var calHandle = session.MountNode(bridge.CreateCalendarView(), new Size(1100, 720)))
        {
            Assert.NotNull(FindByAttr(calHandle.Root.RootElement, "data-slot", "bot-calendar-view"));
        }

        // 4. #391: Closing a Bot chat keeps it closed across passive attach attempts and passive syncs.
        var homeChatId = botA.HomeChatId;
        Assert.False(string.IsNullOrWhiteSpace(homeChatId));
        Assert.True(bridge.TryPassiveAttachChat(botA.Id, homeChatId!, out var openBackingItem));
        Assert.NotNull(openBackingItem);

        bridge.CloseChat(botA.Id, homeChatId!);
        bridge.PassiveSync();

        var closedChat = bridge.Bots.Single(b => b.Id == botA.Id).Chats.Single(c => c.Id == homeChatId);
        Assert.False(closedChat.IsOpen);
        Assert.Equal(BotChatStatus.Closed, closedChat.Status);

        // Passive attach must return false and NEVER reopen the closed chat (#391).
        Assert.False(bridge.TryPassiveAttachChat(botA.Id, homeChatId!, out var passiveAfterClose));
        Assert.Null(passiveAfterClose);
        var stillClosed = bridge.Bots.Single(b => b.Id == botA.Id).Chats.Single(c => c.Id == homeChatId);
        Assert.False(stillClosed.IsOpen);
        Assert.Equal(BotChatStatus.Closed, stillClosed.Status);

        // Explicit user open reopens the chat.
        bridge.OpenChatExplicitly(botA.Id, homeChatId!);
        var reopened = bridge.Bots.Single(b => b.Id == botA.Id).Chats.Single(c => c.Id == homeChatId);
        Assert.True(reopened.IsOpen);
        Assert.NotEqual(BotChatStatus.Closed, reopened.Status);

        // 5. #394: Deleting a Bot clears its disk bot.json manifest, flushes bots.json, and never resurrects on reload.
        var manifestPath = home.GetManifestPath(botA);
        var registryPath = Path.Combine(session.Paths.DataDirectory, "bots.json");
        Assert.True(File.Exists(manifestPath));
        Assert.True(bridge.DeleteBot(botA.Id));
        Assert.False(File.Exists(manifestPath));
        Assert.True(File.Exists(registryPath));
        Assert.False(bridge.CanRecoverOrphanFromDisk(registryPath, botA));
        Assert.DoesNotContain(bridge.Bots, b => b.Id == botA.Id);
        Assert.Single(bridge.Bots);

        // Simulate full restart: reload a brand-new JsonBotStore + BotService + AwBotRuntimeBridge from disk.
        using var restartedStore = new JsonBotStore(session.Paths);
        var restartedHome = new BotHomeManager(new BotRootOptions(session.Paths.Home));
        var restartedService = new BotService(restartedStore, catalog, scanner, session.Settings, pathComparer, restartedHome);
        using var restartedBridge = new AwBotRuntimeBridge(restartedService, restartedStore);
        restartedBridge.Load();

        Assert.Single(restartedBridge.Bots);
        Assert.DoesNotContain(restartedBridge.Bots, b => b.Id == botA.Id);
        Assert.Contains(restartedBridge.Bots, b => b.Id == botB.Id);
    }

    [Fact]
    public void RemoteHostAndPairingBridges_perform_real_E2E_crypto_pairing_and_drive_QR_and_DeviceSwitcher()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        Directory.CreateDirectory(session.Paths.DataDirectory);

        // 1. Real ECDSA P-256 identity generation and persistence across fresh providers.
        var secrets = new FileSecretStore(session.Paths);
        var identityProvider1 = new RemoteIdentityProvider(session.Paths, secrets);
        var hostIdentity1 = WaitFor(identityProvider1.GetAsync(), session, TimeSpan.FromSeconds(5), ct);
        Assert.Equal(26, hostIdentity1.Id.Length);

        var identityProvider2 = new RemoteIdentityProvider(session.Paths, secrets);
        var hostIdentity2 = WaitFor(identityProvider2.GetAsync(), session, TimeSpan.FromSeconds(5), ct);
        Assert.Equal(hostIdentity1.Id, hostIdentity2.Id);
        Assert.Equal(hostIdentity1.PublicKey, hostIdentity2.PublicKey);

        // 2. Host service + AwRemoteHostBridge + AwDevicePairingBridge over real Octopus.Remote.Host.
        var hostPeers = new PairedPeerStore(Path.Combine(session.Paths.DataDirectory, "remote", "devices.json"));
        var workspace = new StubHostWorkspace();
        var hello = new HelloMessage
        {
            Protocol = RemoteProtocol.Version,
            MinProtocol = RemoteProtocol.Version,
            MaxProtocol = RemoteProtocol.LatestVersion,
            AppVersion = "2.0.0-test",
            Capabilities = [RemoteMethods.CapabilityWorkspace, RemoteMethods.CapabilityFiles],
        };

        var hostService = new RemoteHostService(
            hostIdentity1,
            () => new DeviceDescription("Studio-Mac", DeviceKind.Desktop),
            hostPeers,
            workspace,
            hello);

        try
        {
            var sidebarState = new AwSidebarState();
            using var hostBridge = new AwRemoteHostBridge(
                hostService,
                "Studio-Mac",
                sidebarState: sidebarState,
                dispatcher: session.PlatformServices.Dispatcher);
            using var pairingBridge = new AwDevicePairingBridge(hostBridge, session.PlatformServices.Dispatcher);

            var localInfo = WaitFor(hostBridge.EnsureIdentityAsync(ct), session, TimeSpan.FromSeconds(5), ct);
            Assert.Equal(hostIdentity1.Id, localInfo.DeviceId);
            Assert.Equal(64, localInfo.FingerprintHex.Length);

            // 3. 8-char access password generation, rotation, validation, and secret-free ToString().
            var password1 = WaitFor(hostBridge.GetFormattedAccessPasswordAsync(ct), session, TimeSpan.FromSeconds(5), ct);
            Assert.Equal(9, password1.Length); // XXXX-XXXX
            Assert.Equal('-', password1[4]);
            var password2 = WaitFor(pairingBridge.RegenerateAccessPasswordAsync(cancellationToken: ct), session, TimeSpan.FromSeconds(5), ct);
            Assert.Equal(9, password2.Length);
            Assert.NotEqual(password1, password2);

            Assert.Throws<ArgumentException>(() =>
                WaitFor(hostBridge.SetAccessPasswordAsync("short", cancellationToken: ct), session, TimeSpan.FromSeconds(5), ct));

            // Verify diagnostic summaries never leak passwords or tokens.
            Assert.DoesNotContain(password2, hostBridge.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(password2, pairingBridge.ToString(), StringComparison.Ordinal);

            // 4. Open pairing window -> real PairingLink URI + token rotation + AwAccountQrPairingView mount.
            var link1 = WaitFor(
                pairingBridge.OpenPairingSessionAsync(overrideAddresses: ["ws://127.0.0.1:49200"], cancellationToken: ct),
                session,
                TimeSpan.FromSeconds(5),
                ct);
            var uri1 = pairingBridge.PairingUri;
            Assert.StartsWith("octopus://pair?v=1&id=", uri1, StringComparison.Ordinal);
            Assert.Equal(QrCodeStatus.Active, pairingBridge.QrStatus);
            Assert.True(AwDevicePairingBridge.TryParsePairingUri(uri1, out var parsed1));
            Assert.NotNull(parsed1);
            Assert.Equal(hostIdentity1.Id, parsed1!.DeviceId);
            Assert.Equal(hostIdentity1.PublicKey.Fingerprint(), parsed1.Fingerprint);

            var link2 = WaitFor(
                pairingBridge.RefreshPairingSessionAsync(overrideAddresses: ["ws://127.0.0.1:49200"], cancellationToken: ct),
                session,
                TimeSpan.FromSeconds(5),
                ct);
            Assert.NotEqual(link1.Token, link2.Token);
            Assert.NotEqual(uri1, pairingBridge.PairingUri);

            var qrView = pairingBridge.CreateQrPairingView();
            using (var qrHandle = session.MountNode(qrView, new Size(820, 640)))
            {
                Assert.NotNull(FindByAttr(qrHandle.Root.RootElement, "data-slot", "account-qr-pairing-view"));
                Assert.Equal(pairingBridge.PairingUri, qrView.CurrentPairingPayload);
            }

            // 5. Real E2E encrypted pairing handshake (ECDSA P-256 + ECDH + HKDF-SHA256 + AES-256-GCM) via PairingLink URI.
            using var clientIdentity = DeviceIdentity.Create();
            var clientHosts = new PairedPeerStore(Path.Combine(session.Paths.DataDirectory, "remote", "hosts.json"));
            var (clientTransport, hostTransport) = InMemoryTransport.CreatePair();
            var serveTask = hostService.ServeAsync(hostTransport, cancellationToken: ct);

            var paired = WaitFor(
                AwDevicePairingBridge.PairWithUriAsync(
                    pairingBridge.PairingUri,
                    clientIdentity,
                    new DeviceDescription("iPhone-Companion", DeviceKind.Phone),
                    (_, _) => Task.FromResult<IMessageTransport>(clientTransport),
                    clientHostStore: clientHosts,
                    clientHello: hello,
                    cancellationToken: ct),
                session,
                TimeSpan.FromSeconds(10),
                ct);

            Assert.True(paired.WasPaired);
            Assert.Equal(hostIdentity1.Id, paired.Peer.Id);
            Assert.NotNull(hostPeers.Find(clientIdentity.Id));
            Assert.NotNull(clientHosts.Find(hostIdentity1.Id));

            // Sync hostBridge -> AwDeviceSwitcherView mounts and renders the local + paired device rows.
            pairingBridge.SyncDeviceSwitcher(sidebarState);
            session.PumpFrames(2);
            Assert.Contains(sidebarState.Devices, d => string.Equals(d.Id, "local", StringComparison.Ordinal));
            Assert.Contains(sidebarState.Devices, d => string.Equals(d.Id, clientIdentity.Id, StringComparison.Ordinal));

            var switcher = pairingBridge.CreateDeviceSwitcherView(sidebarState);
            using (var swHandle = session.MountNode(switcher, new Size(380, 480)))
            {
                Assert.NotNull(FindByAttr(swHandle.Root.RootElement, "data-slot", "device-switcher"));
                Assert.NotNull(FindByAttr(swHandle.Root.RootElement, "data-device-row", "local"));
                Assert.NotNull(FindByAttr(swHandle.Root.RootElement, "data-device-row", clientIdentity.Id));
            }

            // 6. Real E2E encrypted handshake using the 8-char AccessPassword (and reject wrong password).
            using var passwordClientIdentity = DeviceIdentity.Create();
            var (pwClientTransport, pwHostTransport) = InMemoryTransport.CreatePair();
            var pwServeTask = hostService.ServeAsync(pwHostTransport, cancellationToken: ct);

            var pwResult = WaitFor(
                AwDevicePairingBridge.ConnectWithPasswordAsync(
                    hostIdentity1.Id,
                    password2,
                    passwordClientIdentity,
                    new DeviceDescription("Work-Laptop", DeviceKind.Desktop),
                    pwClientTransport,
                    clientHello: hello,
                    cancellationToken: ct),
                session,
                TimeSpan.FromSeconds(10),
                ct);
            Assert.True(pwResult.WasPaired);
            Assert.Equal(PairedVia.Password, pwResult.Peer.Via);

            using var badClientIdentity = DeviceIdentity.Create();
            var (badClientTransport, badHostTransport) = InMemoryTransport.CreatePair();
            var badServeTask = hostService.ServeAsync(badHostTransport, cancellationToken: ct);
            var badEx = Assert.Throws<HandshakeException>(() => WaitFor(
                AwDevicePairingBridge.ConnectWithPasswordAsync(
                    hostIdentity1.Id,
                    "ZZZZ-9999",
                    badClientIdentity,
                    new DeviceDescription("Untrusted-Box", DeviceKind.Desktop),
                    badClientTransport,
                    clientHello: hello,
                    cancellationToken: ct),
                session,
                TimeSpan.FromSeconds(10),
                ct));
            Assert.Equal(HandshakeStatus.WrongPassword, badEx.Status);

            WaitFor(paired.Client.DisposeAsync().AsTask(), session, TimeSpan.FromSeconds(5), ct);
            WaitFor(pwResult.Client.DisposeAsync().AsTask(), session, TimeSpan.FromSeconds(5), ct);
            WaitFor(Task.WhenAll(serveTask, pwServeTask, badServeTask), session, TimeSpan.FromSeconds(5), ct);
        }
        finally
        {
            WaitFor(hostService.DisposeAsync().AsTask(), session, TimeSpan.FromSeconds(5), ct);
        }
    }

    [Fact]
    public void RemoteFileWatchBridge_coalesces_500ms_bursts_and_protects_dirty_edits_with_conflict_banner()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var localCopy = Path.Combine(session.Paths.CacheDirectory, "remote", "App.cs");
        var location = AwFileLocation.Remote(localCopy, "/srv/workspace/src/App.cs", "/srv/workspace");
        using var tabState = new AwFileTabState(location);
        tabState.LoadCleanText("public sealed class App { /* v1 */ }\n");

        var currentRemoteText = "public sealed class App { /* v2-coalesced */ }\n";
        var fetchCount = 0;
        tabState.RemoteRefreshHandler = _ =>
        {
            Interlocked.Increment(ref fetchCount);
            return Task.FromResult(currentRemoteText);
        };

        var tabView = new AwFileTabView { State = tabState };
        using var mounted = session.MountNode(tabView, new Size(960, 640));

        // Use real default 500ms debounce window (#390).
        using var watchBridge = new AwRemoteFileWatchBridge(
            dispatcher: session.PlatformServices.Dispatcher,
            debounceWindow: AwRemoteFileWatchBridge.DefaultDebounceWindow);
        Assert.Equal(TimeSpan.FromMilliseconds(500), watchBridge.DebounceWindow);

        var flushedBatches = new List<AwRemoteWatchBatchEventArgs>();
        var refreshedTcs = new TaskCompletionSource<AwRemoteFileRefreshEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        watchBridge.BatchFlushed += (_, e) =>
        {
            lock (flushedBatches)
            {
                flushedBatches.Add(e);
            }
        };
        watchBridge.FileRefreshed += (_, e) => refreshedTcs.TrySetResult(e);

        using var watchHandle = watchBridge.WatchFile(tabState, "/srv/workspace/src/App.cs", watchedRoot: "/srv/workspace");

        // 1. Rapid burst of 20 notifications within a single 500ms window must coalesce into 1 debounced batch & 1 fetch.
        for (var i = 0; i < 20; i++)
        {
            watchBridge.NotifyHostPathsChanged(
                "/srv/workspace",
                [i % 2 == 0 ? "/srv/workspace/src/App.cs" : "/srv/workspace/src/Other.cs"]);
        }

        Assert.Equal(1, watchBridge.PendingBatchCount);
        var cleanOutcome = WaitFor(refreshedTcs.Task, session, TimeSpan.FromSeconds(5), ct);
        session.PumpFrames(2);

        Assert.False(cleanOutcome.HadConflict);
        Assert.False(cleanOutcome.SkippedUnchanged);
        Assert.Equal(1, Volatile.Read(ref fetchCount));
        Assert.Equal(currentRemoteText, tabState.Text);
        Assert.False(tabState.HasUnsavedChanges);
        Assert.False(tabState.HasRemoteConflict);
        Assert.Null(FindByAttr(mounted.Root.RootElement, "data-slot", "remote-conflict-banner"));
        lock (flushedBatches)
        {
            Assert.Single(flushedBatches);
            Assert.NotNull(flushedBatches[0].CoalescedPaths);
            Assert.Equal(2, flushedBatches[0].CoalescedPaths!.Count);
        }

        // 2. Overflow (>64 unique paths) degrades coalesced paths to null wildcard and still refreshes clean file.
        var overflowTcs = new TaskCompletionSource<AwRemoteFileRefreshEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnOverflowRefresh(object? _, AwRemoteFileRefreshEventArgs e) => overflowTcs.TrySetResult(e);
        watchBridge.FileRefreshed += OnOverflowRefresh;
        currentRemoteText = "public sealed class App { /* v3-overflow */ }\n";
        var manyPaths = Enumerable.Range(0, 70).Select(i => $"/srv/workspace/src/Gen{i}.cs").ToArray();
        watchBridge.NotifyHostPathsChanged("/srv/workspace", manyPaths);

        var overflowOutcome = WaitFor(overflowTcs.Task, session, TimeSpan.FromSeconds(5), ct);
        watchBridge.FileRefreshed -= OnOverflowRefresh;
        session.PumpFrames(2);
        Assert.False(overflowOutcome.HadConflict);
        Assert.Equal(currentRemoteText, tabState.Text);
        lock (flushedBatches)
        {
            Assert.Equal(2, flushedBatches.Count);
            Assert.Null(flushedBatches[1].CoalescedPaths);
        }

        // 3. #390: Dirty local edits must NEVER be overwritten; conflict banner is shown on AwFileTabView.
        const string localDirtyText = "public sealed class App { /* local-unsaved-work */ }\n";
        tabState.ApplyEditorText(localDirtyText);
        Assert.True(tabState.HasUnsavedChanges);

        var conflictTcs = new TaskCompletionSource<AwRemoteFileRefreshEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        watchBridge.ConflictDetected += (_, e) => conflictTcs.TrySetResult(e);
        currentRemoteText = "public sealed class App { /* v4-remote-conflict */ }\n";
        watchBridge.NotifyHostPathsChanged("/srv/workspace", ["/srv/workspace/src/App.cs"]);

        var conflictOutcome = WaitFor(conflictTcs.Task, session, TimeSpan.FromSeconds(5), ct);
        session.PumpFrames(2);

        Assert.True(conflictOutcome.HadConflict);
        Assert.Equal(localDirtyText, tabState.Text);
        Assert.True(tabState.HasUnsavedChanges);
        Assert.True(tabState.HasRemoteConflict);
        Assert.Equal(currentRemoteText, tabState.PendingRemoteContent);
        Assert.NotNull(FindByAttr(mounted.Root.RootElement, "data-slot", "remote-conflict-banner"));

        // Reloading from the conflict banner applies the remote content and clears the banner.
        tabState.ReloadFromRemoteConflict();
        session.PumpFrames(2);
        Assert.False(tabState.HasRemoteConflict);
        Assert.False(tabState.HasUnsavedChanges);
        Assert.Equal(currentRemoteText, tabState.Text);
        Assert.Null(FindByAttr(mounted.Root.RootElement, "data-slot", "remote-conflict-banner"));
    }

    [Fact]
    public void LspHostBridge_captures_UI_sync_context_binds_CodeEditor_syncs_diagnostics_and_manages_lifecycle()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var workspaceRoot = Path.Combine(session.Paths.Root, "lsp-project");
        Directory.CreateDirectory(workspaceRoot);
        var fileA = Path.Combine(workspaceRoot, "Program.cs");
        var fileB = Path.Combine(workspaceRoot, "Helper.cs");
        File.WriteAllText(fileA, "Console.WriteLine(\"hello\");\n");
        File.WriteAllText(fileB, "public static class Helper { }\n");

        using var tabStateA = new AwFileTabState(AwFileLocation.Of(fileA, workspaceRoot));
        tabStateA.LoadCleanText("Console.WriteLine(\"hello\");\n");
        var tabViewA = new AwFileTabView { State = tabStateA };
        using var mountedA = session.MountNode(tabViewA, new Size(960, 640));
        Assert.NotNull(tabViewA.ActiveCodeEditor);

        using var tabStateB = new AwFileTabState(AwFileLocation.Of(fileB, workspaceRoot));
        tabStateB.LoadCleanText("public static class Helper { }\n");
        var tabViewB = new AwFileTabView { State = tabStateB };
        using var mountedB = session.MountNode(tabViewB, new Size(960, 640));
        Assert.NotNull(tabViewB.ActiveCodeEditor);

        var serverStarts = 0;
        var openedUris = new List<string>();
        var activeServers = new List<InProcessLspServer>();

        var lspBridge = new AwLspHostBridge(
            settings: session.Settings,
            dispatcher: session.PlatformServices.Dispatcher,
            transportFactory: (req, token) =>
            {
                Interlocked.Increment(ref serverStarts);
                var server = new InProcessLspServer(uri =>
                {
                    lock (openedUris)
                    {
                        openedUris.Add(uri);
                    }
                });
                lock (activeServers)
                {
                    activeServers.Add(server);
                }

                server.Start();
                return Task.FromResult<AwLspTransportSession?>(server.CreateClientTransport());
            },
            idleShutdownDelay: TimeSpan.FromMilliseconds(150));

        try
        {
            // Verify URI alignment helper (#401) handles Windows drive prefixes on remote paths cleanly.
            var winRemoteUri = AwLspHostBridge.BuildDocumentUri("C:\\repo\\src\\Main.cs", isRemote: true);
            Assert.Equal("C:/repo/src/Main.cs", AwLspHostBridge.ExtractRemotePathFromUri(winRemoteUri));

            var diagReceivedTcs = new TaskCompletionSource<(AwLspDiagnosticsSnapshot Snapshot, bool OnUiThread)>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            lspBridge.DiagnosticsChanged += (_, snap) =>
            {
                if (snap.Diagnostics.Count > 0)
                {
                    diagReceivedTcs.TrySetResult((snap, session.PlatformServices.Dispatcher.CheckAccess()));
                }
            };

            // Verify opt-in Experiments.LanguageServer gate returns null while disabled.
            session.Settings.Update(static s =>
            {
                s.Experiments.CodeEditor = true;
                s.Experiments.LanguageServer = false;
            });
            var disabledHandle = WaitFor(
                lspBridge.AttachFileTabAsync(tabStateA, tabViewA.ActiveCodeEditor, workspaceRoot, cancellationToken: ct),
                session,
                TimeSpan.FromSeconds(5),
                ct);
            Assert.Null(disabledHandle);
            Assert.Equal(0, Volatile.Read(ref serverStarts));

            session.Settings.Update(static s =>
            {
                s.Experiments.CodeEditor = true;
                s.Experiments.LanguageServer = true;
            });

            // #401: Invoke AttachFileTabAsync from a ThreadPool background thread (SynchronizationContext.Current == null)
            // and verify UI SynchronizationContext capture + CodeEditor binding + diagnostics marshalling.
            var attachTaskA = Task.Run(
                () => lspBridge.AttachFileTabAsync(tabStateA, tabViewA.ActiveCodeEditor, workspaceRoot, cancellationToken: ct),
                ct);
            using var handleA = WaitFor(attachTaskA, session, TimeSpan.FromSeconds(5), ct);
            Assert.NotNull(handleA);
            Assert.Equal(1, Volatile.Read(ref serverStarts));
            Assert.Equal(1, lspBridge.RunningServerCount);
            Assert.True(handleA!.Client.IsRunning);
            Assert.True(tabStateA.IsLspAttached);
            Assert.Equal(AwLspHostBridge.BuildDocumentUri(fileA), tabStateA.LspDocumentUri);

            // Wait for didOpen -> publishDiagnostics round-trip over real AwA.Arc.Editor.Lsp.LanguageClient!
            var (diagSnapshot, dispatchedOnUiThread) = WaitFor(diagReceivedTcs.Task, session, TimeSpan.FromSeconds(5), ct);
            Assert.True(dispatchedOnUiThread);
            Assert.Equal(AwLspHostBridge.BuildDocumentUri(fileA), diagSnapshot.DocumentUri);
            Assert.Equal(1, diagSnapshot.ErrorCount);
            Assert.Equal(1, diagSnapshot.WarningCount);
            Assert.Equal(2, lspBridge.GetDiagnostics(diagSnapshot.DocumentUri).Count);
            Assert.Equal(1, lspBridge.TotalErrorCount);
            Assert.Equal(1, lspBridge.TotalWarningCount);

            lock (openedUris)
            {
                Assert.Contains(AwLspHostBridge.BuildDocumentUri(fileA).AbsoluteUri, openedUris);
            }

            // Second file in the same (host, server, workspace) reuses the exact same LanguageClient instance.
            var attachTaskB = lspBridge.AttachFileTabAsync(tabStateB, tabViewB.ActiveCodeEditor, workspaceRoot, cancellationToken: ct);
            var handleB = WaitFor(attachTaskB, session, TimeSpan.FromSeconds(5), ct);
            Assert.NotNull(handleB);
            Assert.Same(handleA.Client, handleB!.Client);
            Assert.Equal(1, Volatile.Read(ref serverStarts));
            Assert.Equal(1, lspBridge.RunningServerCount);

            // Dispose both handles and verify idle shutdown cleans up the server automatically.
            handleB.Dispose();
            handleA.Dispose();
            Assert.Null(tabStateA.LanguageClient);
            Assert.Null(tabStateB.LanguageClient);

            var shutdownDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (DateTime.UtcNow < shutdownDeadline && (lspBridge.RunningServerCount > 0 || handleA.Client.IsRunning))
            {
                session.PumpFrames(1);
                Thread.Sleep(20);
            }

            Assert.Equal(0, lspBridge.RunningServerCount);
            Assert.False(handleA.Client.IsRunning);
        }
        finally
        {
            WaitFor(lspBridge.DisposeAsync().AsTask(), session, TimeSpan.FromSeconds(5), ct);
            foreach (var srv in activeServers)
            {
                WaitFor(srv.DisposeAsync().AsTask(), session, TimeSpan.FromSeconds(5), ct);
            }
        }
    }

    private static T WaitFor<T>(
        Task<T> task,
        AwTestSession session,
        TimeSpan timeout,
        CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!task.IsCompleted)
        {
            ct.ThrowIfCancellationRequested();
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException($"Timed out after {timeout.TotalSeconds:0.0}s waiting for async operation.");
            }

            session.PumpFrames(1);
            Thread.Sleep(10);
        }

        session.PumpFrames(1);
        return task.GetAwaiter().GetResult();
    }

    private static void WaitFor(
        Task task,
        AwTestSession session,
        TimeSpan timeout,
        CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!task.IsCompleted)
        {
            ct.ThrowIfCancellationRequested();
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException($"Timed out after {timeout.TotalSeconds:0.0}s waiting for async operation.");
            }

            session.PumpFrames(1);
            Thread.Sleep(10);
        }

        session.PumpFrames(1);
        task.GetAwaiter().GetResult();
    }

    private static Element? FindByAttr(Element root, string name, string expected)
    {
        if (string.Equals(root.GetAttribute(name), expected, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindByAttr(child, name, expected) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private sealed class StubAgentScanner : IAgentScanner
    {
        public AgentScanResult Current { get; } = new();

        public bool IsScanning => false;

        public event EventHandler? Changed
        {
            add { }
            remove { }
        }

        public Task LoadCacheAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<AgentScanResult> ScanAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);

        public AgentInstallation? Find(string agentId) => null;
    }

    private sealed class StubHostWorkspace : IHostWorkspace
    {
        public HostInfoMessage Info { get; } = new()
        {
            Name = "Studio-Mac",
            Os = "macos",
            AppVersion = "2.0.0-test",
            Home = "/tmp/studio",
        };

        public event Action? Changed
        {
            add { }
            remove { }
        }

        public event Action<ItemMessage>? ItemChanged
        {
            add { }
            remove { }
        }

        public Task<IReadOnlyList<ProjectMessage>> ListProjectsAsync() => Task.FromResult<IReadOnlyList<ProjectMessage>>([]);
        public Task<ProjectMessage> CreateProjectAsync(CreateProjectMessage request) => throw new NotSupportedException();
        public Task<IReadOnlyList<ItemMessage>> ListItemsAsync(string projectId) => Task.FromResult<IReadOnlyList<ItemMessage>>([]);
        public Task<ItemMessage> CreateItemAsync(CreateItemMessage request) => throw new NotSupportedException();
        public Task RemoveItemAsync(string itemId) => Task.CompletedTask;
        public Task RenameItemAsync(string itemId, string? title) => Task.CompletedTask;
        public Task<IReadOnlyList<AgentMessage>> ListAgentsAsync() => Task.FromResult<IReadOnlyList<AgentMessage>>([]);
        public Task<ISessionAttachment> AttachAsync(string itemId, int columns, int rows, bool nativeSnapshot, bool claimSize, ISessionSink sink) => throw new NotSupportedException();
        public Task RestartAsync(string itemId) => Task.CompletedTask;
        public Task<string> ResolveAsync(string path) => Task.FromResult(path);
        public Task<IReadOnlyList<FileEntryMessage>> ListAsync(string directory) => Task.FromResult<IReadOnlyList<FileEntryMessage>>([]);
        public Task<bool> ExistsAsync(string path) => Task.FromResult(true);
        public Task<(byte[] Data, long Size)> ReadAsync(string path, long offset, int length) => Task.FromResult((Array.Empty<byte>(), 0L));
        public Task WriteAsync(string path, string upload, byte[] data, bool last) => Task.CompletedTask;
        public Task CreateFileAsync(string path) => Task.CompletedTask;
        public Task CreateDirectoryAsync(string path) => Task.CompletedTask;
        public Task RenameAsync(string path, string newPath) => Task.CompletedTask;
        public Task DeleteAsync(string path, bool isDirectory) => Task.CompletedTask;
        public Task<IDisposable> WatchAsync(string folder, Action changed) => Task.FromResult<IDisposable>(new NoopDisposable());
        public Task<BrowseFolderResultMessage> BrowseFolderAsync(BrowseFolderMessage request) => Task.FromResult(new BrowseFolderResultMessage());
        public Task<string> BrowseCreateDirectoryAsync(CreateBrowseFolderMessage request) => Task.FromResult("/tmp/studio");
        public Task<string> GitAsync(string method, string arguments) => Task.FromResult("{}");

        private sealed class NoopDisposable : IDisposable
        {
            public void Dispose()
            {
            }
        }
    }

    /// <summary>
    /// Minimal in-process LSP JSON-RPC 2.0 server over paired <see cref="Pipe"/> streams for deterministic testing
    /// of real <see cref="LanguageClient"/> handshake, <c>didOpen</c>, <c>publishDiagnostics</c>, and shutdown.
    /// </summary>
    private sealed class InProcessLspServer : IAsyncDisposable
    {
        private readonly Pipe _clientToServer = new();
        private readonly Pipe _serverToClient = new();
        private readonly Action<string> _onDidOpen;
        private readonly CancellationTokenSource _cts = new();
        private Task? _loop;
        private int _disposed;

        public InProcessLspServer(Action<string> onDidOpen)
        {
            _onDidOpen = onDidOpen;
        }

        public AwLspTransportSession CreateClientTransport() => new(
            _serverToClient.Reader.AsStream(),
            _clientToServer.Writer.AsStream(),
            () => DisposeAsync());

        public void Start() => _loop = Task.Run(() => RunLoopAsync(_cts.Token));

        private async Task RunLoopAsync(CancellationToken ct)
        {
            await using var readerStream = _clientToServer.Reader.AsStream();
            await using var writerStream = _serverToClient.Writer.AsStream();
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var payload = await ReadMessageAsync(readerStream, ct).ConfigureAwait(false);
                    if (payload is null)
                    {
                        break;
                    }

                    using var doc = JsonDocument.Parse(payload);
                    var root = doc.RootElement;
                    var method = root.TryGetProperty("method", out var methodProp) ? methodProp.GetString() : null;
                    var hasId = root.TryGetProperty("id", out var idProp);

                    if (string.Equals(method, "initialize", StringComparison.Ordinal) && hasId)
                    {
                        var idJson = idProp.GetRawText();
                        var reply = $$$$"""{"jsonrpc":"2.0","id":{{{{idJson}}}},"result":{"capabilities":{"textDocumentSync":1,"hoverProvider":true,"definitionProvider":true},"serverInfo":{"name":"inproc-lsp","version":"1.0"}}}""";
                        await WriteMessageAsync(writerStream, reply, ct).ConfigureAwait(false);
                    }
                    else if (string.Equals(method, "textDocument/didOpen", StringComparison.Ordinal))
                    {
                        if (root.TryGetProperty("params", out var p)
                            && p.TryGetProperty("textDocument", out var td)
                            && td.TryGetProperty("uri", out var uriProp)
                            && uriProp.GetString() is { } docUri)
                        {
                            _onDidOpen(docUri);
                            var escapedUri = JsonEncodedText.Encode(docUri).ToString();
                            var diagNotification = $$$"""{"jsonrpc":"2.0","method":"textDocument/publishDiagnostics","params":{"uri":"{{{escapedUri}}}","diagnostics":[{"range":{"start":{"line":0,"character":0},"end":{"line":0,"character":7}},"severity":1,"code":"CS0001","source":"inproc-lsp","message":"Synthetic LSP error"},{"range":{"start":{"line":0,"character":8},"end":{"line":0,"character":12}},"severity":2,"code":"CS0002","source":"inproc-lsp","message":"Synthetic LSP warning"}]}}""";
                            await WriteMessageAsync(writerStream, diagNotification, ct).ConfigureAwait(false);
                        }
                    }
                    else if (string.Equals(method, "shutdown", StringComparison.Ordinal) && hasId)
                    {
                        var idJson = idProp.GetRawText();
                        var reply = $$"""{"jsonrpc":"2.0","id":{{idJson}},"result":null}""";
                        await WriteMessageAsync(writerStream, reply, ct).ConfigureAwait(false);
                    }
                    else if (string.Equals(method, "exit", StringComparison.Ordinal))
                    {
                        break;
                    }
                    else if (hasId)
                    {
                        var idJson = idProp.GetRawText();
                        var reply = $$"""{"jsonrpc":"2.0","id":{{idJson}},"result":null}""";
                        await WriteMessageAsync(writerStream, reply, ct).ConfigureAwait(false);
                    }
                }
            }
            catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException or JsonException)
            {
            }
        }

        private static async Task<string?> ReadMessageAsync(Stream stream, CancellationToken ct)
        {
            var headerBytes = new List<byte>(128);
            var buf = new byte[1];
            var contentLength = -1;

            while (true)
            {
                var read = await stream.ReadAsync(buf.AsMemory(0, 1), ct).ConfigureAwait(false);
                if (read == 0)
                {
                    return null;
                }

                headerBytes.Add(buf[0]);
                var n = headerBytes.Count;
                if (n >= 4
                    && headerBytes[n - 4] == '\r'
                    && headerBytes[n - 3] == '\n'
                    && headerBytes[n - 2] == '\r'
                    && headerBytes[n - 1] == '\n')
                {
                    var headers = Encoding.ASCII.GetString(headerBytes.ToArray());
                    foreach (var line in headers.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)
                            && int.TryParse(line["Content-Length:".Length..].Trim(), out var parsed))
                        {
                            contentLength = parsed;
                        }
                    }

                    break;
                }
            }

            if (contentLength <= 0)
            {
                return null;
            }

            var body = new byte[contentLength];
            var offset = 0;
            while (offset < contentLength)
            {
                var read = await stream.ReadAsync(body.AsMemory(offset, contentLength - offset), ct).ConfigureAwait(false);
                if (read == 0)
                {
                    return null;
                }

                offset += read;
            }

            return Encoding.UTF8.GetString(body);
        }

        private static async Task WriteMessageAsync(Stream stream, string json, CancellationToken ct)
        {
            var body = Encoding.UTF8.GetBytes(json);
            var header = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");
            await stream.WriteAsync(header, ct).ConfigureAwait(false);
            await stream.WriteAsync(body, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            await _cts.CancelAsync().ConfigureAwait(false);
            await _clientToServer.Writer.CompleteAsync().ConfigureAwait(false);
            await _serverToClient.Writer.CompleteAsync().ConfigureAwait(false);
            if (_loop is not null)
            {
                try
                {
                    await _loop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                }
                catch (Exception e) when (e is TimeoutException or OperationCanceledException)
                {
                }
            }

            _cts.Dispose();
        }
    }
}
