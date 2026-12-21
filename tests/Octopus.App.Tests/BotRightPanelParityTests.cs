using AwA.Arc;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.App.Bots;
using Octopus.App.Bots.Channels;
using Octopus.App.Localization;
using Octopus.Core.Bots;
using Xunit;

namespace Octopus.App.Tests;

public sealed class BotRightPanelParityTests
{
    private static readonly string[] AllTabSlots =
    [
        "bot-tab-home",
        "bot-tab-channels",
        "bot-tab-connectors",
        "bot-tab-chats",
        "bot-tab-files",
    ];

    [Fact]
    public void AwBotRightPanelView_renders_5_tab_ExplorerTabStrip_warning_NeedsCount_badge_and_TopBarTrailing()
    {
        using var session = AwTestApp.Fresh();
        var bot = CreateSampleBot(needsItems: 2, needsChats: 1);

        var trailingSlot = new Div
        {
            Attributes = { ["data-slot"] = "bot-topbar-trailing-control" },
            Children = { new Text("Close") },
        };

        var panel = new AwBotRightPanelView
        {
            Bot = bot,
            TopBarTrailing = trailingSlot,
        };

        using var handle = session.MountNode(panel, new Size(360, 760));
        var root = handle.Root.RootElement;

        // Top bar container preserves data-slot="bot-right-tabs" and TopBarTrailing.
        var topBar = FindByAttr(root, "data-slot", "bot-right-tabs");
        Assert.NotNull(topBar);
        Assert.NotNull(FindByAttr(topBar!, "data-slot", "explorer-tab-strip"));
        Assert.NotNull(FindByAttr(topBar, "data-slot", "explorer-tab-indicator"));
        Assert.NotNull(FindByAttr(topBar, "data-slot", "bot-topbar-trailing-control"));

        // Exact 5 tabs in Avalonia order: home, channels, connectors, chats, files.
        var tabButtons = CollectTabKeys(topBar);
        Assert.Equal(["home", "channels", "connectors", "chats", "files"], tabButtons);
        foreach (var slot in AllTabSlots)
        {
            Assert.NotNull(FindByAttr(topBar, "data-slot", slot));
        }

        // Home tab renders NeedsCount warning badge (2 work items + 1 chat = 3) in var(--arc-warning).
        Assert.Equal(3, panel.NeedsCount);
        var badgeEl = FindByAttr(topBar, "data-slot", "bot-tab-home-count");
        Assert.NotNull(badgeEl);
        Assert.Equal("3", badgeEl!.TextContent?.Trim());
        Assert.Equal("var(--arc-warning)", badgeEl.GetAttribute("data-badge-color"));

        // Only the active tab label is expanded while inactive tabs stay icon-only.
        AssertOnlyTabLabelExpanded(root, "bot-tab-home");

        // Closed work item has strikethrough class; active work item does not.
        var closedCard = FindByAttr(root, "data-status", "done");
        Assert.NotNull(closedCard);
        var closedTitle = FindByAttr(closedCard!, "data-slot", "bot-workitem-title");
        Assert.NotNull(closedTitle);
        Assert.Contains("closed", closedTitle!.ClassName ?? string.Empty, StringComparison.Ordinal);

        // Switching across all 5 tabs keeps only the active label expanded.
        var sequence = new[]
        {
            ("channels", "bot-tab-channels"),
            ("connectors", "bot-tab-connectors"),
            ("chats", "bot-tab-chats"),
            ("files", "bot-tab-files"),
            ("home", "bot-tab-home"),
        };

        foreach (var (tabKey, slot) in sequence)
        {
            panel.SelectTab(tabKey);
            session.PumpFrames(2);
            Assert.Equal(tabKey, panel.CurrentTab);
            AssertOnlyTabLabelExpanded(root, slot);
            Assert.False(panel.IsStageAnimating);
        }
    }

    [Fact]
    public void AwBotRightPanelView_glides_indicator_pill_and_animates_stage_on_ArcSpring_Settle()
    {
        using var session = AwTestApp.Fresh();
        var clock = new ManualUIClock();
        var bot = CreateSampleBot(needsItems: 1, needsChats: 0);

        var panel = new AwBotRightPanelView
        {
            Bot = bot,
            ClockOverride = clock,
            MotionLevelOverride = static () => ArcMotionLevel.Full,
        };

        using var handle = session.MountNode(panel, new Size(380, 760));
        var strip = panel.TabStrip;
        Assert.NotNull(strip);

        // Initial mount snaps cleanly without animating.
        Assert.False(strip!.IsPillGliding);
        Assert.False(strip.IsLabelAnimating);
        Assert.False(panel.IsStageAnimating);
        Assert.Equal(1.0, strip.GetLabelOpenness("home"), precision: 3);
        Assert.Equal(0.0, strip.GetLabelOpenness("channels"), precision: 3);
        Assert.Equal(0, clock.PendingCount);

        // Switch home -> channels -> connectors -> chats -> files and verify glide + stage motion.
        var targets = new[] { "channels", "connectors", "chats", "files" };
        var previousKey = "home";
        foreach (var nextKey in targets)
        {
            var prevX = strip.IndicatorX;
            panel.SelectTab(nextKey);
            session.PumpFrames(2);

            Assert.True(strip.IsPillGliding, $"Expected pill glide when switching {previousKey} -> {nextKey}.");
            Assert.True(strip.IsLabelAnimating, $"Expected label reveal when switching {previousKey} -> {nextKey}.");
            Assert.True(panel.IsStageAnimating, $"Expected stage entrance animation when switching {previousKey} -> {nextKey}.");
            Assert.True(strip.TargetIndicatorX > prevX, $"Expected pill target X to advance right for {previousKey} -> {nextKey}.");

            // Mid-flight step: indicator is partway through the spring glide.
            AdvanceClock(clock, steps: 6, stepMs: 16);
            session.PumpFrames(1);
            Assert.True(strip.IndicatorX > prevX && strip.IndicatorX < strip.TargetIndicatorX);
            Assert.InRange(strip.GetLabelOpenness(nextKey), 0.05, 0.99);

            // Advance to settlement: pill, labels, and stage settle with zero lingering timers.
            AdvanceClock(clock, steps: 80, stepMs: 16);
            session.PumpFrames(2);
            Assert.False(strip.IsPillGliding);
            Assert.False(strip.IsLabelAnimating);
            Assert.False(panel.IsStageAnimating);
            Assert.Equal(1.0, strip.GetLabelOpenness(nextKey), precision: 2);
            Assert.Equal(0.0, strip.GetLabelOpenness(previousKey), precision: 2);
            Assert.InRange(Math.Abs(strip.IndicatorX - strip.TargetIndicatorX), 0.0, 1.0);
            Assert.Equal(0, clock.PendingCount);

            previousKey = nextKey;
        }

        // Unmounting mid-glide cleans up all scheduled clock timers.
        panel.SelectTab("home");
        session.PumpFrames(1);
        Assert.True(clock.PendingCount > 0);
        handle.Dispose();
        Assert.Equal(0, clock.PendingCount);
    }

    [Fact]
    public void AwBotRightPanelView_empty_state_preserves_top_drag_bar_and_TopBarTrailing_and_hides_zero_badge()
    {
        using var session = AwTestApp.Fresh();

        // 1. Empty state (no bot selected) still mounts flush top bar + TopBarTrailing.
        var emptyPanel = new AwBotRightPanelView
        {
            Bot = null,
            TopBarTrailing = new Div
            {
                Attributes = { ["data-slot"] = "empty-topbar-trailing" },
                Children = { new Text("Close") },
            },
        };

        using (var emptyHandle = session.MountNode(emptyPanel, new Size(340, 680)))
        {
            var root = emptyHandle.Root.RootElement;
            var topBar = FindByAttr(root, "data-slot", "bot-right-tabs");
            Assert.NotNull(topBar);
            Assert.NotNull(FindByAttr(topBar!, "data-slot", "empty-topbar-trailing"));
            Assert.Null(FindByAttr(topBar, "data-slot", "explorer-tab-strip"));
            Assert.NotNull(FindByAttr(root, "data-slot", "bot-right-empty"));
        }

        // 2. Bot with zero needs omits the warning badge on Home tab.
        var calmBot = CreateSampleBot(needsItems: 0, needsChats: 0);
        var calmPanel = new AwBotRightPanelView { Bot = calmBot };
        using (var calmHandle = session.MountNode(calmPanel, new Size(340, 680)))
        {
            Assert.Equal(0, calmPanel.NeedsCount);
            Assert.Null(FindByAttr(calmHandle.Root.RootElement, "data-slot", "bot-tab-home-count"));
        }
    }

    [Theory]
    [InlineData(ArcMotionLevel.Reduced)]
    [InlineData(ArcMotionLevel.Off)]
    public void AwBotRightPanelView_snaps_tab_strip_under_reduced_and_off_motion(ArcMotionLevel level)
    {
        using var session = AwTestApp.Fresh();
        var clock = new ManualUIClock();
        var panel = new AwBotRightPanelView
        {
            Bot = CreateSampleBot(needsItems: 0, needsChats: 0),
            ClockOverride = clock,
            MotionLevelOverride = () => level,
        };

        using var handle = session.MountNode(panel, new Size(360, 720));
        var strip = panel.TabStrip;
        Assert.NotNull(strip);
        var initialX = strip!.IndicatorX;

        panel.SelectTab("chats");
        session.PumpFrames(2);

        Assert.False(strip.IsPillGliding);
        Assert.False(strip.IsLabelAnimating);
        Assert.Equal(0.0, strip.GetLabelOpenness("home"), precision: 3);
        Assert.Equal(1.0, strip.GetLabelOpenness("chats"), precision: 3);
        Assert.True(strip.IndicatorX > initialX);

        if (level == ArcMotionLevel.Reduced)
        {
            // Reduced motion runs 150ms opacity-only stage fade and settles cleanly.
            AdvanceClock(clock, steps: 15, stepMs: 16);
            session.PumpFrames(2);
        }

        Assert.False(panel.IsStageAnimating);
        Assert.Equal(0, clock.PendingCount);
    }

    [Fact]
    public void AwBotRightPanelView_files_tab_renders_recursive_directory_tree_search_filter_and_reveal_home_folder()
    {
        using var session = AwTestApp.Fresh();
        var botHome = Path.Combine(session.Paths.DataDirectory, "bots", "release-guardian");
        Directory.CreateDirectory(Path.Combine(botHome, "memory"));
        Directory.CreateDirectory(Path.Combine(botHome, "skills", "deploy"));
        Directory.CreateDirectory(Path.Combine(botHome, "tools"));
        Directory.CreateDirectory(Path.Combine(botHome, ".claude"));

        File.WriteAllText(Path.Combine(botHome, "SOUL.md"), "# Soul");
        File.WriteAllText(Path.Combine(botHome, "MEMORY.md"), "# Memory");
        File.WriteAllText(Path.Combine(botHome, "BOT.md"), "# Bot");
        File.WriteAllText(Path.Combine(botHome, "AGENTS.md"), "# Agents");
        File.WriteAllText(Path.Combine(botHome, "bot.json"), "{}");
        File.WriteAllText(Path.Combine(botHome, "memory", "2026-12-19.md"), "Daily note");
        File.WriteAllText(Path.Combine(botHome, "skills", "deploy", "SKILL.md"), "Deploy skill");
        File.WriteAllText(Path.Combine(botHome, "tools", "lint.sh"), "#!/bin/sh");
        File.WriteAllText(Path.Combine(botHome, ".claude", "settings.json"), "{}");

        var bot = CreateSampleBot(needsItems: 0, needsChats: 0);
        bot.WorkingDirectory = botHome;

        string? openedFile = null;
        string? revealedPath = null;
        var authorizedRootsOpened = 0;

        var panel = new AwBotRightPanelView
        {
            Bot = bot,
            OnOpenFile = path => openedFile = path,
            OnRevealHomeFolder = path => revealedPath = path,
            OnOpenAuthorizedRoots = () => authorizedRootsOpened++,
        };

        using var handle = session.MountNode(panel, new Size(320, 760));
        var root = handle.Root.RootElement;

        panel.SelectTab("files");
        session.PumpFrames(2);

        // Header shows slug + 3 icon buttons (Collapse All, Refresh, Reveal Home Folder) + SearchField.
        var filesRoot = FindByAttr(root, "data-slot", "bot-right-files");
        Assert.NotNull(filesRoot);
        Assert.Contains("release-guardian", CollectAllText(filesRoot!), StringComparison.Ordinal);
        Assert.NotNull(FindByAttr(filesRoot!, "data-action", "files-collapse-all"));
        Assert.NotNull(FindByAttr(filesRoot!, "data-action", "files-refresh"));
        var revealBtn = FindByAttr(filesRoot!, "data-action", "files-reveal-home");
        Assert.NotNull(revealBtn);
        Assert.NotNull(FindByAttr(filesRoot!, "data-slot", "bot-files-search"));

        // Recursive tree shows all real subdirectories alongside root files, and skips bot.json.
        var tree = FindByAttr(filesRoot!, "data-slot", "bot-files-tree");
        Assert.NotNull(tree);
        Assert.NotNull(FindByAttr(tree!, "data-file-path", "memory"));
        Assert.NotNull(FindByAttr(tree!, "data-file-path", "skills"));
        Assert.NotNull(FindByAttr(tree!, "data-file-path", "tools"));
        Assert.NotNull(FindByAttr(tree!, "data-file-path", ".claude"));
        Assert.NotNull(FindByAttr(tree!, "data-file-path", "SOUL.md"));
        Assert.Null(FindByAttr(tree!, "data-file-path", "bot.json"));
        Assert.Null(FindByAttr(tree!, "data-file-path", "memory/2026-12-19.md"));

        // Clicking memory directory expands it and reveals nested files.
        var memoryRow = FindByAttr(tree!, "data-file-path", "memory");
        Assert.NotNull(memoryRow);
        ClickElement(handle, memoryRow!);

        var expandedMemory = FindByAttr(root, "data-file-path", "memory");
        Assert.NotNull(expandedMemory);
        Assert.Equal("true", expandedMemory!.GetAttribute("data-expanded"));

        var nestedNote = FindByAttr(root, "data-file-path", "memory/2026-12-19.md");
        Assert.NotNull(nestedNote);
        ClickElement(handle, nestedNote!);
        Assert.Equal(Path.Combine(botHome, "memory", "2026-12-19.md"), openedFile);

        // Collapse All collapses expanded directories.
        var collapseBtn = FindByAttr(root, "data-action", "files-collapse-all");
        Assert.NotNull(collapseBtn);
        ClickElement(handle, collapseBtn!);
        Assert.Null(FindByAttr(root, "data-file-path", "memory/2026-12-19.md"));

        // Search filter displays flat matching relative paths across nested subdirectories.
        panel.SetFileSearchQuery("SKILL");
        session.PumpFrames(2);
        var skillMatch = FindByAttr(root, "data-file-path", "skills/deploy/SKILL.md");
        Assert.NotNull(skillMatch);
        Assert.Null(FindByAttr(root, "data-file-path", "SOUL.md"));
        ClickElement(handle, skillMatch!);
        Assert.Equal(Path.Combine(botHome, "skills", "deploy", "SKILL.md"), openedFile);

        // Reveal Home Folder invokes OnRevealHomeFolder with the resolved bot home root.
        ClickElement(handle, FindByAttr(root, "data-action", "files-reveal-home")!);
        Assert.Equal(botHome, revealedPath);
        Assert.Equal(0, authorizedRootsOpened);
    }

    [Fact]
    public void AwChannelSetupDialogView_renders_all_9_official_localized_channels_qr_and_dynamic_form_fields()
    {
        var previousLanguage = AppLangResources.CurrentLanguage;
        try
        {
            AppLangResources.SetLanguage("zh-CN");
            using var session = AwTestApp.Fresh();

            var marketplaceClicks = 0;
            string? openedHelpUrl = null;
            AwBotChannelEntry? createdChannel = null;

            var wizard = new AwChannelSetupDialogView
            {
                OnOpenMarketplace = () => marketplaceClicks++,
                OnOpenHelpUrl = url => openedHelpUrl = url,
                OnChannelCreated = entry => createdChannel = entry,
            };

            using var handle = session.MountNode(wizard, new Size(580, 740));
            var root = handle.Root.RootElement;

            // Step 1 lists all 9 official Octopus channel plugins with localized titles and auth badges.
            var providerList = FindByAttr(root, "data-slot", "channel-provider-list");
            Assert.NotNull(providerList);
            var providerIds = CollectAttrValues(providerList!, "data-provider-id");
            Assert.Equal(
                ["wechat-clawbot", "feishu", "dingtalk", "wecom", "qqbot", "telegram", "discord", "slack", "bridge"],
                providerIds);

            var step1Text = CollectAllText(root);
            Assert.Contains("微信 ClawBot", step1Text, StringComparison.Ordinal);
            Assert.Contains("飞书", step1Text, StringComparison.Ordinal);
            Assert.Contains("钉钉", step1Text, StringComparison.Ordinal);
            Assert.Contains("企业微信", step1Text, StringComparison.Ordinal);
            Assert.Contains("QQ 机器人", step1Text, StringComparison.Ordinal);
            Assert.Contains("Telegram", step1Text, StringComparison.Ordinal);
            Assert.Contains("Discord", step1Text, StringComparison.Ordinal);
            Assert.Contains("Slack", step1Text, StringComparison.Ordinal);
            Assert.Contains("本机桥接", step1Text, StringComparison.Ordinal);
            Assert.Contains("扫码登录", step1Text, StringComparison.Ordinal);
            Assert.Contains("表单配置", step1Text, StringComparison.Ordinal);

            // Marketplace button invokes OnOpenMarketplace.
            var marketplaceBtn = FindByAttr(root, "data-action", "browse-marketplace");
            Assert.NotNull(marketplaceBtn);
            ClickElement(handle, marketplaceBtn!);
            Assert.Equal(1, marketplaceClicks);

            // Step 2 for WeChat ClawBot renders QR code login instead of form fields.
            var wechatRow = FindByAttr(root, "data-provider-id", "wechat-clawbot");
            Assert.NotNull(wechatRow);
            ClickElement(handle, wechatRow!);
            Assert.Equal(2, wizard.CurrentStep);
            Assert.NotNull(FindByAttr(root, "data-slot", "channel-qr-auth"));
            Assert.Null(FindByAttr(root, "data-slot", "channel-form-auth"));

            // Step 2 for Feishu renders dynamic plain + secret fields, help text, and Get Token link.
            wizard.SelectProvider("feishu");
            session.PumpFrames(2);
            Assert.Equal(2, wizard.CurrentStep);
            var formAuth = FindByAttr(root, "data-slot", "channel-form-auth");
            Assert.NotNull(formAuth);
            var appIdField = FindByAttr(formAuth!, "data-field-key", "appId");
            var appSecretField = FindByAttr(formAuth!, "data-field-key", "appSecret");
            Assert.NotNull(appIdField);
            Assert.NotNull(appSecretField);
            Assert.Equal("false", appIdField!.GetAttribute("data-is-secret"));
            Assert.Equal("true", appSecretField!.GetAttribute("data-is-secret"));
            Assert.Contains("飞书开放平台", CollectAllText(formAuth!), StringComparison.Ordinal);

            var helpLink = FindByAttr(appIdField!, "data-action", "open-help-url");
            Assert.NotNull(helpLink);
            ClickElement(handle, helpLink!);
            Assert.Equal("https://open.feishu.cn/app", openedHelpUrl);

            // Verifying with blank fields displays error banner; filling values succeeds.
            ClickElement(handle, FindByAttr(root, "data-action", "channel-verify")!);
            var errorBanner = FindByAttr(root, "data-slot", "channel-verify-banner");
            Assert.NotNull(errorBanner);
            Assert.Equal("error", errorBanner!.GetAttribute("data-verify-state"));

            wizard.SetAuthField("appId", "cli_test_123");
            wizard.SetAuthField("appSecret", "sec_test_456");
            session.PumpFrames(2);
            ClickElement(handle, FindByAttr(root, "data-action", "channel-verify")!);
            var successBanner = FindByAttr(root, "data-slot", "channel-verify-banner");
            Assert.NotNull(successBanner);
            Assert.Equal("success", successBanner!.GetAttribute("data-verify-state"));

            Assert.Null(createdChannel);
        }
        finally
        {
            AppLangResources.SetLanguage(previousLanguage);
        }
    }

    [Fact]
    public void AwBotRightPanelView_channels_tab_localizes_status_and_opens_inline_AwChannelDetailView()
    {
        var previousLanguage = AppLangResources.CurrentLanguage;
        try
        {
            AppLangResources.SetLanguage("zh-CN");
            using var session = AwTestApp.Fresh();

            var bot = CreateSampleBot(needsItems: 0, needsChats: 0);
            AwBotChannelEntry[] channels =
            [
                new("ch-feishu", "feishu", "飞书研发群", "stream_edit", "mention_only", "ask", IsConnected: true, IsRemoteHost: false, "Enabled"),
                new("ch-wechat", "wechat-clawbot", "微信私聊", "block", "off", "read_only", IsConnected: false, IsRemoteHost: false, "Disabled"),
            ];

            var addChannelClicks = 0;
            (AwBotChannelEntry Entry, bool Enabled)? toggled = null;
            AwBotChannelEntry? deleted = null;

            var panel = new AwBotRightPanelView
            {
                Bot = bot,
                Channels = channels,
                OnAddChannel = () => addChannelClicks++,
                OnToggleChannel = (entry, enabled) => toggled = (entry, enabled),
                OnDeleteChannel = entry => deleted = entry,
            };

            using var handle = session.MountNode(panel, new Size(280, 760));
            var root = handle.Root.RootElement;

            panel.SelectTab("channels");
            session.PumpFrames(2);

            var channelsPane = FindByAttr(root, "data-slot", "bot-right-channels");
            Assert.NotNull(channelsPane);
            var listText = CollectAllText(channelsPane!);
            Assert.Contains("已启用", listText, StringComparison.Ordinal);
            Assert.Contains("已停用", listText, StringComparison.Ordinal);
            Assert.DoesNotContain("Enabled", listText, StringComparison.Ordinal);
            Assert.DoesNotContain("Disabled", listText, StringComparison.Ordinal);

            // Clicking an existing channel card opens AwChannelDetailView inline instead of the Add Channel wizard.
            var feishuCard = FindByAttr(channelsPane!, "data-channel-id", "ch-feishu");
            Assert.NotNull(feishuCard);
            ClickElement(handle, feishuCard!);
            Assert.Equal(0, addChannelClicks);

            var detailView = FindByAttr(root, "data-slot", "channel-detail-view");
            Assert.NotNull(detailView);
            Assert.Equal("true", detailView!.GetAttribute("data-inline"));
            Assert.NotNull(FindByAttr(detailView!, "data-slot", "channel-detail-back-bar"));

            var detailText = CollectAllText(detailView!);
            Assert.Contains("飞书研发群", detailText, StringComparison.Ordinal);
            Assert.Contains("已启用", detailText, StringComparison.Ordinal);
            Assert.Contains("流式编辑", detailText, StringComparison.Ordinal);

            // Toggling the channel switch wires OnToggleChannel.
            var toggleWrap = FindByAttr(detailView!, "data-slot", "channel-detail-toggle");
            Assert.NotNull(toggleWrap);
            ClickElement(handle, toggleWrap!);
            Assert.NotNull(toggled);
            Assert.Equal("ch-feishu", toggled!.Value.Entry.Id);
            Assert.False(toggled.Value.Enabled);

            // Clicking Back returns cleanly to the channels list.
            var backBtn = FindByAttr(detailView!, "data-action", "channel-detail-back");
            Assert.NotNull(backBtn);
            ClickElement(handle, backBtn!);
            Assert.Null(FindByAttr(root, "data-slot", "channel-detail-view"));

            // Reopen and click Delete -> invokes OnDeleteChannel and exits detail view.
            ClickElement(handle, FindByAttr(root, "data-channel-id", "ch-feishu")!);
            var deleteBtn = FindByAttr(root, "data-action", "channel-detail-delete");
            Assert.NotNull(deleteBtn);
            ClickElement(handle, deleteBtn!);
            Assert.NotNull(deleted);
            Assert.Equal("ch-feishu", deleted!.Id);
            Assert.Null(FindByAttr(root, "data-slot", "channel-detail-view"));
        }
        finally
        {
            AppLangResources.SetLanguage(previousLanguage);
        }
    }

    private static BotDefinition CreateSampleBot(int needsItems, int needsChats)
    {
        var items = new List<BotWorkItem>
        {
            new()
            {
                Id = "wi-done",
                Number = 1,
                Title = "Ship release notes",
                Status = BotWorkItemStatus.Done,
            },
        };

        for (var i = 0; i < needsItems; i++)
        {
            items.Add(new BotWorkItem
            {
                Id = $"wi-need-{i}",
                Number = i + 2,
                Title = $"Approve deployment #{i + 1}",
                Status = BotWorkItemStatus.NeedsYou,
                Question = "Ready to roll out to production?",
            });
        }

        var chats = new List<BotChat>
        {
            new()
            {
                Id = "chat-home",
                Kind = BotChatKind.Home,
                Title = "Home",
                Status = BotChatStatus.Idle,
            },
        };

        for (var i = 0; i < needsChats; i++)
        {
            chats.Add(new BotChat
            {
                Id = $"chat-need-{i}",
                Kind = BotChatKind.Chat,
                Title = $"Pending review #{i + 1}",
                Status = BotChatStatus.NeedsYou,
            });
        }

        return new BotDefinition
        {
            Id = "bot-parity-1",
            Name = "Release Guardian",
            Slug = "release-guardian",
            AgentId = "claude",
            Color = "#5B5BD6",
            Icon = "rocket",
            HomeChatId = "chat-home",
            ActiveChatId = "chat-home",
            Items = items,
            Chats = chats,
        };
    }

    private static void AdvanceClock(ManualUIClock clock, int steps, double stepMs)
    {
        var delta = TimeSpan.FromMilliseconds(stepMs);
        for (var i = 0; i < steps; i++)
        {
            clock.Advance(delta);
        }
    }

    private static void AssertOnlyTabLabelExpanded(Element root, string activeSlot)
    {
        foreach (var slot in AllTabSlots)
        {
            var labelEl = FindByAttr(root, "data-slot", $"{slot}-label");
            Assert.NotNull(labelEl);
            var expectedExpanded = string.Equals(slot, activeSlot, StringComparison.Ordinal);
            Assert.Equal(expectedExpanded ? "true" : "false", labelEl!.GetAttribute("data-expanded"));

            var width = labelEl.GetBoundingRect().Width;
            if (expectedExpanded)
            {
                Assert.True(width > 10.0, $"Expected active tab '{slot}' label clip to have positive width, got {width}.");
            }
            else
            {
                Assert.True(width <= 0.5, $"Expected inactive tab '{slot}' label clip to collapse to 0px, got {width}.");
            }
        }
    }

    private static List<string> CollectTabKeys(Element root)
    {
        var keys = new List<string>();
        Walk(root, keys);
        return keys;

        static void Walk(Element el, List<string> list)
        {
            if (el.GetAttribute("data-tab-key") is { Length: > 0 } key)
            {
                list.Add(key);
            }

            foreach (var child in el.Children)
            {
                Walk(child, list);
            }
        }
    }

    private static void ClickElement(AwMountedNodeHandle handle, Element element)
    {
        var rect = element.GetBoundingRect();
        Assert.True(rect.Width > 0 && rect.Height > 0, $"Expected clickable element to have positive bounds, got {rect.Width}x{rect.Height}.");
        var center = new Point((float)(rect.X + (rect.Width * 0.5)), (float)(rect.Y + (rect.Height * 0.5)));
        var down = new RawPointerEvent(
            RawPointerEventType.Down,
            PointerType.Mouse,
            pointerId: 1,
            center,
            PointerButtons.Left,
            PointerButtons.Left,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(10));
        var up = new RawPointerEvent(
            RawPointerEventType.Up,
            PointerType.Mouse,
            pointerId: 1,
            center,
            PointerButtons.Left,
            PointerButtons.None,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(20));
        handle.Window.SendPointer(in down);
        handle.Window.SendPointer(in up);
        handle.Session.PumpFrames(2);
    }

    private static List<string> CollectAttrValues(Element root, string attrName)
    {
        var values = new List<string>();
        Walk(root, attrName, values);
        return values;

        static void Walk(Element el, string name, List<string> list)
        {
            if (el.GetAttribute(name) is { Length: > 0 } value)
            {
                list.Add(value);
            }

            foreach (var child in el.Children)
            {
                Walk(child, name, list);
            }
        }
    }

    private static string CollectAllText(Element root)
    {
        var parts = new List<string>();
        Walk(root, parts);
        return string.Join(" | ", parts);

        static void Walk(Element el, List<string> list)
        {
            if (!string.IsNullOrWhiteSpace(el.TextContent))
            {
                list.Add(el.TextContent);
            }

            foreach (var child in el.Children)
            {
                Walk(child, list);
            }
        }
    }

    private static Element? FindByAttr(Element root, string name, string expectedValue)
    {
        if (string.Equals(root.GetAttribute(name), expectedValue, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindByAttr(child, name, expectedValue) is { } found)
            {
                return found;
            }
        }

        return null;
    }
}
