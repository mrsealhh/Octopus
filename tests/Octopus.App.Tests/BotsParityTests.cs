using AwA.Arc;
using AwAUI;
using AwAUI.UI;
using Octopus.Agents;
using Octopus.App.Bots;
using Octopus.App.Bots.Calendar;
using Octopus.App.Bots.Groups;
using Octopus.App.Bots.Live;
using Octopus.App.Bots.Remote;
using Octopus.App.Common;
using Octopus.App.Localization;
using Octopus.App.Settings;
using Octopus.App.Sidebar;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class BotsParityTests
{
    private static readonly string[] ForbiddenDemoTokens =
    [
        "PR Guardian",
        "Cloud Ops Bot",
        "Release War Room",
        "Release Squad",
        "octopus_ops_bot",
    ];

    [Fact]
    public void Empty_bots_views_contain_zero_fake_demo_data_and_render_localized_empty_states()
    {
        Assert.Empty(AwBotSampleData.CreateDefaultBots());
        Assert.Empty(AwBotSampleData.CreateDefaultGroups());
        Assert.Empty(AwBotSampleData.CreateDefaultChannels());
        Assert.Empty(AwBotSampleData.CreateDefaultAuthorizedRoots());

        using var session = AwTestApp.Fresh();

        var workspace = new AwBotsWorkspaceView();
        using (var wsHandle = session.MountNode(workspace, new Size(1240, 800)))
        {
            var root = wsHandle.Root.RootElement;
            var wsSlot = FindBySlot(root, "bots-workspace-view");
            Assert.NotNull(wsSlot);
            Assert.Equal("0", wsSlot.GetAttribute("data-bot-count"));

            Assert.NotNull(FindBySlot(root, "bot-panel-empty"));
            Assert.NotNull(FindBySlot(root, "bots-workspace-empty"));
            Assert.NotNull(FindBySlot(root, "bot-right-empty"));
            Assert.NotNull(FindBySlot(root, "bot-panel-footer"));

            var allText = CollectAllText(root);
            Assert.Contains(AppLangResources.Get(AppLangResourceKind.BotEmptyTitle), allText, StringComparison.Ordinal);
            Assert.Contains(AppLangResources.Get(AppLangResourceKind.BotRightEmptyTitle), allText, StringComparison.Ordinal);
            foreach (var forbidden in ForbiddenDemoTokens)
            {
                Assert.DoesNotContain(forbidden, allText, StringComparison.OrdinalIgnoreCase);
            }
        }

        var calendar = new AwBotCalendarView();
        using (var calHandle = session.MountNode(calendar, new Size(1100, 720)))
        {
            var calText = CollectAllText(calHandle.Root.RootElement);
            Assert.Contains(AppLangResources.Get(AppLangResourceKind.BotCalendarEmptyTitle), calText, StringComparison.Ordinal);
            foreach (var forbidden in ForbiddenDemoTokens)
            {
                Assert.DoesNotContain(forbidden, calText, StringComparison.OrdinalIgnoreCase);
            }
        }

        using (var detailHandle = session.MountNode(new AwBotDetailView(), new Size(920, 680)))
        {
            Assert.NotNull(FindBySlot(detailHandle.Root.RootElement, "bot-detail-empty"));
        }

        using (var groupHandle = session.MountNode(new AwBotGroupRoomView(), new Size(920, 680)))
        {
            Assert.NotNull(FindBySlot(groupHandle.Root.RootElement, "bot-group-room-empty"));
        }

        using (var remoteHandle = session.MountNode(new AwSharedBotWorkspaceView(), new Size(920, 680)))
        {
            var remoteText = CollectAllText(remoteHandle.Root.RootElement);
            foreach (var forbidden in ForbiddenDemoTokens)
            {
                Assert.DoesNotContain(forbidden, remoteText, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [Fact]
    public void BotRightPanelView_renders_empty_state_when_null_and_exact_4_tabs_matching_Avalonia()
    {
        var previousLanguage = AppLangResources.CurrentLanguage;
        try
        {
            AppLangResources.SetLanguage("zh-CN");
            using var session = AwTestApp.Fresh();

            // 1. Null bot renders Avalonia empty state.
            var emptyPanel = new AwBotRightPanelView { Bot = null };
            using (var emptyHandle = session.MountNode(emptyPanel, new Size(340, 760)))
            {
                var panelSlot = FindBySlot(emptyHandle.Root.RootElement, "bot-right-panel");
                Assert.NotNull(panelSlot);
                Assert.Equal("false", panelSlot.GetAttribute("data-has-bot"));
                Assert.NotNull(FindBySlot(emptyHandle.Root.RootElement, "bot-right-empty"));
                var emptyText = CollectAllText(emptyHandle.Root.RootElement);
                Assert.Contains(AppLangResources.Get(AppLangResourceKind.BotRightEmptyTitle), emptyText, StringComparison.Ordinal);
                Assert.Contains(AppLangResources.Get(AppLangResourceKind.BotRightEmptyDescription), emptyText, StringComparison.Ordinal);
            }

            // 2. Real bot renders exact 4 localized tabs: 主页 | 连接器 | 聊天 | 文件.
            var homeChat = new BotChat { Id = "chat-home", Kind = BotChatKind.Home, Title = "Home", Status = BotChatStatus.Idle };
            var activeChat = new BotChat { Id = "chat-work", Kind = BotChatKind.Chat, Title = "Audit PR #42", Status = BotChatStatus.Working };
            var bot = new BotDefinition
            {
                Id = "bot-alpha",
                Name = "Alpha Reviewer",
                Slug = "alpha-reviewer",
                AgentId = "claude",
                Model = "claude-sonnet-4",
                WorkingDirectory = "/tmp/alpha-repo",
                Color = "#5B5BD6",
                HomeChatId = homeChat.Id,
                ActiveChatId = activeChat.Id,
                Chats = [homeChat, activeChat],
                Items =
                [
                    new BotWorkItem
                    {
                        Id = "wi-alpha-1",
                        Number = 1,
                        Title = "Check analyzer rules",
                        Status = BotWorkItemStatus.Working,
                        Progress = 60,
                    },
                ],
                Schedules =
                [
                    new BotSchedule
                    {
                        Id = "sch-alpha-1",
                        Title = "Daily Digest",
                        Prompt = "Summarize repository activity",
                        Cron = "0 9 * * 1-5",
                        Enabled = true,
                    },
                ],
            };

            AwBotChannelEntry[] channels =
            [
                new("ch-feishu", "feishu", "Feishu Engineering", "final_only", "mention_only", "ask", IsConnected: true, IsRemoteHost: false, "Online"),
            ];

            var rightPanel = new AwBotRightPanelView
            {
                Bot = bot,
                Channels = channels,
                SelectedChatId = activeChat.Id,
            };

            using var handle = session.MountNode(rightPanel, new Size(340, 760));
            var root = handle.Root.RootElement;

            var tabText = CollectAllText(FindBySlot(root, "bot-right-tabs")!);
            Assert.Contains("主页", tabText, StringComparison.Ordinal);
            Assert.Contains("连接器", tabText, StringComparison.Ordinal);
            Assert.Contains("聊天", tabText, StringComparison.Ordinal);
            Assert.Contains("文件", tabText, StringComparison.Ordinal);

            // Tab 1: Home overview + identity header + quick info + work items + schedules.
            Assert.NotNull(FindBySlot(root, "bot-right-home"));
            Assert.NotNull(FindBySlot(root, "bot-identity-header"));
            Assert.NotNull(FindBySlot(root, "bot-quick-info"));
            var homeText = CollectAllText(root);
            Assert.Contains("Alpha Reviewer", homeText, StringComparison.Ordinal);
            Assert.Contains("Check analyzer rules", homeText, StringComparison.Ordinal);
            Assert.Contains("Daily Digest", homeText, StringComparison.Ordinal);

            // In-panel settings subpage works inside Home tab.
            rightPanel.OpenSettingsSubpage();
            session.PumpFrames(2);
            Assert.NotNull(FindBySlot(root, "bot-right-settings"));

            // Tab 2: Connectors (IM channels + connectors).
            rightPanel.SelectTab("connectors");
            session.PumpFrames(2);
            Assert.Equal("connectors", rightPanel.CurrentTab);
            Assert.NotNull(FindBySlot(root, "bot-right-connectors"));
            Assert.Contains("Feishu Engineering", CollectAllText(root), StringComparison.Ordinal);

            // Tab 3: Chats.
            rightPanel.SelectTab("chats");
            session.PumpFrames(2);
            Assert.Equal("chats", rightPanel.CurrentTab);
            Assert.NotNull(FindBySlot(root, "bot-right-chats"));
            Assert.Contains("Audit PR #42", CollectAllText(root), StringComparison.Ordinal);

            // Tab 4: Files (SOUL.md, MEMORY.md, BOT.md, AGENTS.md).
            rightPanel.SelectTab("files");
            session.PumpFrames(2);
            Assert.Equal("files", rightPanel.CurrentTab);
            Assert.NotNull(FindBySlot(root, "bot-right-files"));
            var filesText = CollectAllText(root);
            Assert.Contains("SOUL.md", filesText, StringComparison.Ordinal);
            Assert.Contains("MEMORY.md", filesText, StringComparison.Ordinal);
            Assert.Contains("BOT.md", filesText, StringComparison.Ordinal);
        }
        finally
        {
            AppLangResources.SetLanguage(previousLanguage);
        }
    }

    [Fact]
    public void BotPanelView_renders_groups_with_avatar_cluster_bots_chats_and_sticky_footer()
    {
        using var session = AwTestApp.Fresh();

        var localBot = new BotDefinition
        {
            Id = "bot-local-1",
            Name = "Code Helper",
            Slug = "code-helper",
            AgentId = "claude",
            HostDeviceKey = "local",
            Group = "Core",
            Color = "#5B5BD6",
            IsExpanded = true,
            Chats =
            [
                new BotChat { Id = "c-open", Kind = BotChatKind.Home, Title = "Main Chat", Status = BotChatStatus.Working, IsOpen = true },
                new BotChat { Id = "c-closed", Kind = BotChatKind.Chat, Title = "Closed Thread", Status = BotChatStatus.Closed, IsOpen = false },
            ],
        };

        var remoteBot = new BotDefinition
        {
            Id = "bot-remote-1",
            Name = "Node Watcher",
            Slug = "node-watcher",
            AgentId = "codex",
            HostDeviceKey = "remote:edge-01",
            Group = "Infra",
            Color = "#0284C7",
            IsPaused = true,
            IsExpanded = true,
            Chats =
            [
                new BotChat { Id = "c-rem", Kind = BotChatKind.Home, Title = "Home", Status = BotChatStatus.Idle, IsOpen = true },
            ],
        };

        AwBotGroupEntry[] groups =
        [
            new("grp-core", "Core Council", "local", [localBot.Id, remoteBot.Id], "", PendingApprovals: 2),
        ];

        // When only local bots exist, no bulky host-filter is rendered.
        var localOnlyPanel = new AwBotPanelView { Bots = [localBot] };
        using (var localHandle = session.MountNode(localOnlyPanel, new Size(244, 720)))
        {
            Assert.Null(FindBySlot(localHandle.Root.RootElement, "bot-panel-host-filter"));
            Assert.Null(FindBySlot(localHandle.Root.RootElement, "bot-panel-plus-menu"));

            localOnlyPanel.TogglePlusMenu();
            session.PumpFrames(2);
            Assert.NotNull(FindBySlot(localHandle.Root.RootElement, "bot-panel-plus-menu"));
        }

        // With groups + local & remote bots: groups avatar cluster, bots with open chats (closed hidden), sticky footer.
        var fullPanel = new AwBotPanelView
        {
            Bots = [localBot, remoteBot],
            Groups = groups,
            SelectedBotId = localBot.Id,
            SelectedChatId = "c-open",
        };
        using var fullHandle = session.MountNode(fullPanel, new Size(244, 720));
        var root = fullHandle.Root.RootElement;

        Assert.NotNull(FindBySlot(root, "bot-panel-host-filter"));
        Assert.NotNull(FindBySlot(root, "bot-panel-groups"));
        Assert.NotNull(FindBySlot(root, "group-avatar-cluster"));
        Assert.NotNull(FindBySlot(root, "bot-panel-bots"));
        Assert.NotNull(FindBySlot(root, "bot-panel-footer"));
        Assert.NotNull(FindByAttr(root, "data-bot-nav", "calendar"));
        Assert.NotNull(FindByAttr(root, "data-bot-nav", "connectors"));

        // #391: open chat is visible, closed chat is excluded from sidebar tree.
        Assert.NotNull(FindByAttr(root, "data-chat-id", "c-open"));
        Assert.Null(FindByAttr(root, "data-chat-id", "c-closed"));

        var text = CollectAllText(root);
        Assert.Contains("Core Council", text, StringComparison.Ordinal);
        Assert.Contains("Code Helper", text, StringComparison.Ordinal);
        Assert.Contains("Node Watcher", text, StringComparison.Ordinal);
        Assert.Contains(AppLangResources.Get(AppLangResourceKind.BotCalendarTitle), text, StringComparison.Ordinal);
        Assert.Contains(AppLangResources.Get(AppLangResourceKind.BotRightTabConnectors), text, StringComparison.Ordinal);
    }

    [Fact]
    public void Bridge_binding_reactively_updates_workspace_panel_right_panel_and_calendar_with_real_BotService()
    {
        using var session = AwTestApp.Fresh();
        Directory.CreateDirectory(session.Paths.DataDirectory);
        Directory.CreateDirectory(session.Paths.Home);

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

        var workspace = new AwBotsWorkspaceView { Bridge = bridge };
        using var wsHandle = session.MountNode(workspace, new Size(1240, 800));
        var root = wsHandle.Root.RootElement;

        // Starts completely empty with zero fabricated bots.
        Assert.Equal("0", FindBySlot(root, "bots-workspace-view")!.GetAttribute("data-bot-count"));
        Assert.NotNull(FindBySlot(root, "bot-panel-empty"));
        Assert.NotNull(FindBySlot(root, "bot-right-empty"));

        // Creating a real bot via Bridge reactively populates workspace, sidebar, detail, and right panel.
        var created = bridge.CreateBot(new NewBotRequest(
            Name: "Build Guardian",
            AgentId: "claude",
            Color: "#16A34A",
            TemplateId: "blank",
            Soul: "Watches CI builds and reports failures."));
        bridge.AddWorkItem(created.Id, "Verify AwAUI Bots parity", BotWorkItemStatus.Working);
        session.PumpFrames(3);

        Assert.Equal("1", FindBySlot(root, "bots-workspace-view")!.GetAttribute("data-bot-count"));
        Assert.Null(FindBySlot(root, "bot-panel-empty"));
        Assert.NotNull(FindBySlot(root, "bot-detail-view"));
        Assert.NotNull(FindBySlot(root, "bot-right-home"));
        var liveText = CollectAllText(root);
        Assert.Contains("Build Guardian", liveText, StringComparison.Ordinal);
        Assert.Contains("Verify AwAUI Bots parity", liveText, StringComparison.Ordinal);

        // Right panel bound directly to Bridge reads live files from isolated Bot home directory.
        var rightPanel = new AwBotRightPanelView { Bridge = bridge };
        using (var rpHandle = session.MountNode(rightPanel, new Size(340, 760)))
        {
            rightPanel.SelectTab("files");
            session.PumpFrames(2);
            Assert.NotNull(FindByAttr(rpHandle.Root.RootElement, "data-file-name", "SOUL.md"));
            Assert.NotNull(FindByAttr(rpHandle.Root.RootElement, "data-file-name", "MEMORY.md"));
            Assert.NotNull(FindByAttr(rpHandle.Root.RootElement, "data-file-name", "AGENTS.md"));
        }

        // Deleting the bot via Bridge returns workspace cleanly to empty state.
        Assert.True(bridge.DeleteBot(created.Id));
        session.PumpFrames(3);
        Assert.Equal("0", FindBySlot(root, "bots-workspace-view")!.GetAttribute("data-bot-count"));
        Assert.NotNull(FindBySlot(root, "bot-panel-empty"));
    }

    [Fact]
    public void BotDialogs_And_SettingsRow_InputsNeverCollapseOrOverflow()
    {
        using var session = AwTestApp.Fresh();
        AwBotsStyles.EnsureRegistered();
        AwSettingsStyles.EnsureRegistered();

        // 1. AwNewBotDialogView: stacked full-width inputs + 2-column Agent/Host grid.
        var newBotDialog = new AwNewBotDialogView();
        using (var handle = session.MountNode(newBotDialog, new Size(900, 820)))
        {
            session.PumpFrames(2);
            var dialog = FindBySlot(handle.Root.RootElement, "new-bot-dialog")!;
            var dialogRect = dialog.GetBoundingRect();
            Assert.True(dialogRect.Width >= 500f && dialogRect.Width <= 540f, $"Unexpected dialog width: {dialogRect.Width}px");

            var inputs = FindAllByTag(dialog, "input");
            Assert.Equal(2, inputs.Count);
            foreach (var input in inputs)
            {
                var r = input.GetBoundingRect();
                Assert.True(r.Width >= 340f, $"Expected full-width NewBot input (>= 340px), got {r.Width}px.");
                Assert.True(
                    r.X >= dialogRect.X - 1f && (r.X + r.Width) <= (dialogRect.X + dialogRect.Width + 1f),
                    $"Input ({r.X}..{r.X + r.Width}) overflowed dialog ({dialogRect.X}..{dialogRect.X + dialogRect.Width}).");
            }

            var agentField = FindByAttr(dialog, "data-field", "bot-agent")!.GetBoundingRect();
            var hostField = FindByAttr(dialog, "data-field", "bot-host")!.GetBoundingRect();
            Assert.True(Math.Abs(agentField.Y - hostField.Y) < 4f, $"Expected Agent/Host side-by-side, got Y={agentField.Y} vs {hostField.Y}.");
            Assert.True(hostField.X >= agentField.X + agentField.Width, "Expected Host column to the right of Agent column.");
            Assert.True(agentField.Width >= 180f && hostField.Width >= 180f, $"Expected 2-column selectors >= 180px, got {agentField.Width}px / {hostField.Width}px.");
        }

        // 2. AwBotGroupDialogView: full-width name and shared directory inputs inside dialog bounds.
        var groupDialog = new AwBotGroupDialogView();
        using (var handle = session.MountNode(groupDialog, new Size(900, 820)))
        {
            session.PumpFrames(2);
            var dialog = FindBySlot(handle.Root.RootElement, "bot-group-dialog")!;
            var dialogRect = dialog.GetBoundingRect();
            var inputs = FindAllByTag(dialog, "input");
            Assert.Equal(2, inputs.Count);
            foreach (var input in inputs)
            {
                var r = input.GetBoundingRect();
                Assert.True(r.Width >= 340f, $"Expected full-width GroupDialog input (>= 340px), got {r.Width}px.");
                Assert.True(
                    r.X >= dialogRect.X - 1f && (r.X + r.Width) <= (dialogRect.X + dialogRect.Width + 1f),
                    $"GroupDialog input overflowed dialog ({r.X + r.Width} > {dialogRect.X + dialogRect.Width}).");
            }
        }

        // 3. AwBotWorkItemDialogView: modal mode (side-by-side dates) and inline 280px right-panel mode.
        var workItemModal = new AwBotWorkItemDialogView();
        using (var handle = session.MountNode(workItemModal, new Size(900, 820)))
        {
            session.PumpFrames(2);
            var dialog = FindBySlot(handle.Root.RootElement, "bot-work-item-dialog")!;
            var dialogRect = dialog.GetBoundingRect();
            var inputs = FindAllByTag(dialog, "input");
            Assert.Equal(4, inputs.Count);
            foreach (var input in inputs)
            {
                var r = input.GetBoundingRect();
                Assert.True(r.Width >= 180f, $"Expected WorkItem modal input >= 180px, got {r.Width}px.");
                Assert.True(
                    r.X >= dialogRect.X - 1f && (r.X + r.Width) <= (dialogRect.X + dialogRect.Width + 1f),
                    $"WorkItem modal input overflowed dialog ({r.X + r.Width} > {dialogRect.X + dialogRect.Width}).");
            }

            var startField = FindByAttr(dialog, "data-field", "work-item-start")!.GetBoundingRect();
            var dueField = FindByAttr(dialog, "data-field", "work-item-due")!.GetBoundingRect();
            Assert.True(Math.Abs(startField.Y - dueField.Y) < 4f, $"Expected Start/Due fields side-by-side, got Y={startField.Y} vs {dueField.Y}.");
        }

        var workItemInline = new AwBotWorkItemDialogView { Inline = true };
        using (var handle = session.MountNode(workItemInline, new Size(280, 820)))
        {
            session.PumpFrames(2);
            var dialog = FindBySlot(handle.Root.RootElement, "bot-work-item-dialog")!;
            var dialogRect = dialog.GetBoundingRect();
            Assert.True(dialogRect.Width <= 281f, $"Expected inline WorkItem card to fit 280px sidebar, got {dialogRect.Width}px.");
            var inputs = FindAllByTag(dialog, "input");
            Assert.Equal(4, inputs.Count);
            foreach (var input in inputs)
            {
                var r = input.GetBoundingRect();
                Assert.True(r.Width >= 180f, $"Expected inline WorkItem input >= 180px, got {r.Width}px.");
                Assert.True(
                    (r.X + r.Width) <= 281f,
                    $"Inline WorkItem input overflowed 280px sidebar ({r.X + r.Width} > 281).");
            }
        }

        // 4. Bare AwA.Arc.Input directly inside AwSettingsRow must never collapse or overflow its 520px row.
        var bareRowHost = new Div
        {
            Style = "width: 520px; padding: 12px; box-sizing: border-box;",
            Children =
            [
                new AwSettingsRow
                {
                    Header = "Name",
                    Children =
                    [
                        new AwA.Arc.Input
                        {
                            Value = "",
                            Placeholder = "e.g. PR Reviewer",
                            Size = ControlSize.Small,
                        },
                    ],
                },
            ],
        };
        using (var handle = session.MountNode(bareRowHost, new Size(640, 200)))
        {
            session.PumpFrames(2);
            var row = FindBySlot(handle.Root.RootElement, "settings-row")!;
            var rowRect = row.GetBoundingRect();
            var inputs = FindAllByTag(row, "input");
            Assert.Single(inputs);
            var inputRect = inputs[0].GetBoundingRect();
            Assert.True(inputRect.Width >= 180f, $"Expected bare AwSettingsRow input >= 180px, got {inputRect.Width}px.");
            Assert.True(
                (inputRect.X + inputRect.Width) <= (rowRect.X + rowRect.Width + 1f),
                $"Bare AwSettingsRow input overflowed row ({inputRect.X + inputRect.Width} > {rowRect.X + rowRect.Width}).");
        }
    }

    private static List<Element> FindAllByTag(Element root, string tag)
    {
        var results = new List<Element>();
        CollectByTag(root, tag, results);
        return results;
    }

    private static void CollectByTag(Element element, string tag, List<Element> results)
    {
        if (string.Equals(element.Tag, tag, StringComparison.OrdinalIgnoreCase))
        {
            results.Add(element);
        }

        foreach (var child in element.Children)
        {
            CollectByTag(child, tag, results);
        }
    }

    private static Element? FindBySlot(Element root, string slot) =>
        FindByAttr(root, "data-slot", slot);

    private static Element? FindByAttr(Element root, string attrName, string expectedValue)
    {
        if (string.Equals(root.GetAttribute(attrName), expectedValue, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindByAttr(child, attrName, expectedValue) is { } match)
            {
                return match;
            }
        }

        return null;
    }

    private static string CollectAllText(Element root)
    {
        var parts = new List<string>();
        CollectTextRecursive(root, parts);
        return string.Join(" | ", parts);
    }

    private static void CollectTextRecursive(Element element, List<string> parts)
    {
        if (!string.IsNullOrWhiteSpace(element.TextContent))
        {
            parts.Add(element.TextContent);
        }

        foreach (var child in element.Children)
        {
            CollectTextRecursive(child, parts);
        }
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
}
