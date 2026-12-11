using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.Acp.Dialects;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.App.Activity;
using Octopus.App.AgentGui;
using Octopus.App.Bots;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.App.Shell;
using Octopus.App.Sidebar;
using Octopus.App.Workspace;
using Octopus.Core.Bots;
using Octopus.Core.Projects;
using Octopus.Storage;
using TKCode.Arc;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>Regression tests for Issue #230 (manual session/chat rename in sidebar &amp; tab bar + reliable first-turn auto-title).</summary>
public sealed class SessionTitleManagementTests
{
    private static MainWindow OpenMainWindow()
    {
        var window = new MainWindow();
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    [Fact]
    public void SessionName_FromPromptWithCustomLimit_And_DefaultTitleDetection()
    {
        Assert.Equal("排查 Pi Chat 标题不更新问题", SessionName.FromPrompt("  排查   Pi Chat\t标题不更新问题\n第二行细节", maxLength: 60));
        Assert.Equal("", SessionName.FromPrompt("/model gpt-5", maxLength: 60));
        Assert.Equal("", SessionName.FromPrompt("   \n  ", maxLength: 60));

        var longPrompt = new string('a', 75);
        var truncated = SessionName.FromPrompt(longPrompt, maxLength: 60);
        Assert.Equal(new string('a', 60) + "…", truncated);
        Assert.True(truncated.Length <= 80);

        Assert.True(SessionName.IsDefaultTitle("Pi Chat", "Pi", "pi"));
        Assert.True(SessionName.IsDefaultTitle("Pi", "Pi", "pi"));
        Assert.True(SessionName.IsDefaultTitle("pi chat", "Pi", "pi"));
        Assert.True(SessionName.IsDefaultTitle("Chat", "Pi", "pi"));
        Assert.True(SessionName.IsDefaultTitle("  ", "Pi", "pi"));
        Assert.False(SessionName.IsDefaultTitle("排查登录超时", "Pi", "pi"));
    }

    [AvaloniaFact, FreshApp]
    public void BotService_AutoTitle_CustomTitlePriority_And_BlankHandling()
    {
        var bots = AppHost.Get<IBotService>();
        var bot = bots.CreateBot(new NewBotRequest("PiBot", "pi", "#2f9e63", "blank", null));
        var home = bot.Chats.Single(c => c.Kind == BotChatKind.Home);
        var chat = bots.CreateChat(bot.Id, "pi")!;

        Assert.Equal("Pi Chat", chat.Title);
        Assert.Equal("Pi Chat", chat.DisplayTitle);

        // Regular chat auto-titles cleanly; Home Chat is never overwritten by auto-title.
        Assert.True(bots.SetChatTitle(chat.Id, "排查数据库连接池泄漏"));
        Assert.True(bots.SetChatTitle(home.Id, "Should not overwrite home"));

        var updatedBot = bots.Bots.Single(b => b.Id == bot.Id);
        var updatedChat = updatedBot.Chats.Single(c => c.Id == chat.Id);
        var updatedHome = updatedBot.Chats.Single(c => c.Id == home.Id);
        Assert.Equal("排查数据库连接池泄漏", updatedChat.Title);
        Assert.Equal("排查数据库连接池泄漏", updatedChat.DisplayTitle);
        Assert.Equal("Home Chat", updatedHome.Title);
        Assert.Equal("Home Chat", updatedHome.DisplayTitle);
        Assert.Equal("排查数据库连接池泄漏", bots.FindItem(chat.Id)!.DisplayTitle);

        // Manual rename sets CustomTitle (collapsing whitespace/newlines) and takes priority over later auto-titles.
        bots.RenameChat(bot.Id, chat.Id, "  Release   Checklist\nItem  ");
        updatedChat = bots.Bots.Single(b => b.Id == bot.Id).Chats.Single(c => c.Id == chat.Id);
        Assert.Equal("Release Checklist Item", updatedChat.CustomTitle);
        Assert.Equal("Release Checklist Item", updatedChat.DisplayTitle);
        Assert.Equal("Release Checklist Item", bots.FindItem(chat.Id)!.DisplayTitle);

        // Subsequent auto-title updates underlying Title without overwriting CustomTitle.
        Assert.True(bots.SetChatTitle(chat.Id, "后续模型总结标题"));
        updatedChat = bots.Bots.Single(b => b.Id == bot.Id).Chats.Single(c => c.Id == chat.Id);
        Assert.Equal("后续模型总结标题", updatedChat.Title);
        Assert.Equal("Release Checklist Item", updatedChat.CustomTitle);
        Assert.Equal("Release Checklist Item", updatedChat.DisplayTitle);

        // Submitting blank clears CustomTitle and restores underlying auto-title (never empty string).
        bots.RenameChat(bot.Id, chat.Id, "   ");
        updatedChat = bots.Bots.Single(b => b.Id == bot.Id).Chats.Single(c => c.Id == chat.Id);
        Assert.Null(updatedChat.CustomTitle);
        Assert.Equal("后续模型总结标题", updatedChat.DisplayTitle);
        Assert.Equal("后续模型总结标题", bots.FindItem(chat.Id)!.DisplayTitle);

        // Unknown item id returns false so callers can fall through to ProjectService.
        Assert.False(bots.SetChatTitle("non-existent-id", "Ignored"));
    }

    [AvaloniaFact, FreshApp]
    public void ItemActivityService_ReportTitle_UpdatesBotChatAndRespectsCustomTitle()
    {
        var bots = AppHost.Get<IBotService>();
        var activity = AppHost.Get<IItemActivityService>();
        var bot = bots.CreateBot(new NewBotRequest("TerminalBot", "pi", "#2f9e63", "blank", null));
        var chat = bots.CreateChat(bot.Id, "pi")!;

        activity.ReportTitle(chat.Id, "⠂ Refactor auth middleware");
        var current = bots.Bots.Single(b => b.Id == bot.Id).Chats.Single(c => c.Id == chat.Id);
        Assert.Equal("Refactor auth middleware", current.Title);
        Assert.Equal("Refactor auth middleware", current.DisplayTitle);

        bots.RenameChat(bot.Id, chat.Id, "My Auth Review");
        activity.ReportTitle(chat.Id, "✳ Another terminal title");
        current = bots.Bots.Single(b => b.Id == bot.Id).Chats.Single(c => c.Id == chat.Id);
        Assert.Equal("Another terminal title", current.Title);
        Assert.Equal("My Auth Review", current.CustomTitle);
        Assert.Equal("My Auth Review", current.DisplayTitle);
    }

    [AvaloniaFact, FreshApp]
    public void BotSidebar_InlineRename_CommitsOnEnter_CancelsOnEscape_AndSyncsTopTab()
    {
        var window = OpenMainWindow();
        try
        {
            var bots = AppHost.Get<IBotService>();
            var panel = AppHost.Get<BotPanelViewModel>();
            var workspace = AppHost.Get<WorkspaceViewModel>();

            var bot = bots.CreateBot(new NewBotRequest("PiHelper", "pi", "#2f9e63", "blank", null));
            var chat = bots.CreateChat(bot.Id, "pi")!;
            bots.SetBotMode(true);
            Frames.Pump();

            var botPanelView = window.GetVisualDescendants().OfType<BotPanelView>().Single();
            var dockLayout = Assert.IsType<DockLayout>(workspace.CurrentLayout);
            var pane = dockLayout.Workspace.FindPane(chat.Id)!;
            Assert.Equal("Pi Chat", pane.Title);

            // Context menu has Open -> Open in New Window -> Rename -> Delete (destructive).
            var row = panel.BotNodes.Single().Chats.Single(c => c.ChatId == chat.Id);
            var btn = new Avalonia.Controls.Button();
            BotContextMenus.AttachChatMenu(btn, row);
            var menu = Assert.IsType<MenuSurface>(TKCode.Arc.ContextMenu.GetMenu(btn));
            Assert.Equal(4, menu.Items.Count);
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.BotChatOpen), Assert.IsType<MenuEntry>(menu.Items[0]).Header);
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.OpenInNewWindow), Assert.IsType<MenuEntry>(menu.Items[1]).Header);
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.Rename), Assert.IsType<MenuEntry>(menu.Items[2]).Header);
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.BotChatDelete), Assert.IsType<MenuEntry>(menu.Items[3]).Header);

            // Trigger inline rename via command and commit with Enter.
            row.BeginRenameCommand.Execute(null);
            Frames.Pump();
            Assert.True(row.IsRenaming);

            var editor = botPanelView.GetVisualDescendants()
                .OfType<TextBox>()
                .Single(tb => tb.Classes.Contains("chat-rename-input") && ReferenceEquals(tb.DataContext, row));
            Assert.True(editor.IsVisible);
            editor.Text = "Sprint Planning";
            Frames.Pump();
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Frames.Pump();

            Assert.Equal("Sprint Planning", bots.Bots.Single(b => b.Id == bot.Id).Chats.Single(c => c.Id == chat.Id).DisplayTitle);
            Assert.Equal("Sprint Planning", panel.BotNodes.Single().Chats.Single(c => c.ChatId == chat.Id).Title);
            Assert.Equal("Sprint Planning", pane.Title);

            // Escape cancels without changing title.
            row = panel.BotNodes.Single().Chats.Single(c => c.ChatId == chat.Id);
            row.BeginRenameCommand.Execute(null);
            Frames.Pump();
            editor = botPanelView.GetVisualDescendants()
                .OfType<TextBox>()
                .Single(tb => tb.Classes.Contains("chat-rename-input") && ReferenceEquals(tb.DataContext, row));
            editor.Text = "Should Be Discarded";
            Frames.Pump();
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Frames.Pump();

            Assert.False(row.IsRenaming);
            Assert.Equal("Sprint Planning", bots.Bots.Single(b => b.Id == bot.Id).Chats.Single(c => c.Id == chat.Id).DisplayTitle);
            Assert.Equal("Sprint Planning", pane.Title);

            // Blank input clears CustomTitle and restores underlying Title ("Pi Chat").
            row.BeginRenameCommand.Execute(null);
            Frames.Pump();
            editor = botPanelView.GetVisualDescendants()
                .OfType<TextBox>()
                .Single(tb => tb.Classes.Contains("chat-rename-input") && ReferenceEquals(tb.DataContext, row));
            editor.Text = "   ";
            Frames.Pump();
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Frames.Pump();

            var reverted = bots.Bots.Single(b => b.Id == bot.Id).Chats.Single(c => c.Id == chat.Id);
            Assert.Null(reverted.CustomTitle);
            Assert.Equal("Pi Chat", reverted.DisplayTitle);
            Assert.Equal("Pi Chat", pane.Title);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact, FreshApp]
    public void File_tab_context_menu_offers_reveal_and_copy_path()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-file-tab-menu-").FullName;
        var filePath = Path.Combine(dir, "appsettings.json");
        File.WriteAllText(filePath, "{}");

        var window = OpenMainWindow();
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var workspaceVm = AppHost.Get<WorkspaceViewModel>();
            var workspaceView = window.GetVisualDescendants().OfType<WorkspaceView>().Single();

            var project = projects.AddProject(dir);
            var file = new ProjectItem { Kind = ProjectItemKind.File, Title = "appsettings.json", FilePath = filePath };
            projects.AddItem(project, file);
            projects.ActivateItem(file.Id);
            Frames.Pump();

            var target = workspaceVm.GetPaneFile(file.Id);
            Assert.NotNull(target);
            Assert.Equal(filePath, target.Address);
            Assert.False(target.IsRemoteCopy);

            var layout = Assert.IsType<DockLayout>(workspaceVm.CurrentLayout);
            var pane = layout.Workspace.FindPane(file.Id)!;
            var dockTab = layout.GetVisualDescendants()
                .OfType<Control>()
                .First(c => c.GetType().Name == "DockTab"
                    && ReferenceEquals(c.GetType().GetProperty("Pane")?.GetValue(c), pane));

            // A file tab cannot be renamed, so the menu starts with the folder actions and then Close.
            var menu = workspaceView.BuildTabContextMenu(layout, dockTab, pane);
            var headers = menu.Items.OfType<MenuEntry>().Select(e => e.Header as string).ToList();
            Assert.DoesNotContain(AppLangResources.Get(AppLangResourceKind.Rename), headers);
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.RevealInFileManager), headers[0]);
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.ExplorerCopyPath), headers[1]);
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.CloseItem), headers[2]);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
            Directory.Delete(dir, recursive: true);
        }
    }

    [AvaloniaFact, FreshApp]
    public void TopTabBar_ContextMenuAndInlineRename_SyncsProjectAndBotSessions()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-tab-rename-").FullName;
        var filePath = Path.Combine(dir, "README.md");
        File.WriteAllText(filePath, "# hi");

        var window = OpenMainWindow();
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var bots = AppHost.Get<IBotService>();
            var workspaceVm = AppHost.Get<WorkspaceViewModel>();
            var workspaceView = window.GetVisualDescendants().OfType<WorkspaceView>().Single();
            var projectPanel = AppHost.Get<ProjectPanelViewModel>();

            var project = projects.AddProject(dir);
            var agent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "pi", Title = "Pi" };
            var file = new ProjectItem { Kind = ProjectItemKind.File, Title = "README.md", FilePath = filePath };
            projects.AddItem(project, agent);
            projects.AddItem(project, file);
            projects.ActivateItem(agent.Id);
            Frames.Pump();

            Assert.True(workspaceVm.CanRenamePane(agent.Id));
            Assert.False(workspaceVm.CanRenamePane(file.Id));

            var projectLayout = Assert.IsType<DockLayout>(workspaceVm.CurrentLayout);
            var agentPane = projectLayout.Workspace.FindPane(agent.Id)!;
            var dockTab = projectLayout.GetVisualDescendants()
                .OfType<Control>()
                .First(c => c.GetType().Name == "DockTab"
                    && ReferenceEquals(c.GetType().GetProperty("Pane")?.GetValue(c), agentPane));

            // Right-click menu puts Rename first, followed by Close / Close others / Close all / Move to.
            var menu = workspaceView.BuildTabContextMenu(projectLayout, dockTab, agentPane);
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.Rename), Assert.IsType<MenuEntry>(menu.Items[0]).Header);
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.CloseItem), Assert.IsType<MenuEntry>(menu.Items[1]).Header);
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.TabMenuCloseOthers), Assert.IsType<MenuEntry>(menu.Items[2]).Header);
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.TabMenuCloseAll), Assert.IsType<MenuEntry>(menu.Items[3]).Header);
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.TabMenuMoveTo), Assert.IsType<MenuEntry>(menu.Items[4]).Header);

            // Inline rename on project tab commits via Enter and syncs sidebar + tab + model.
            workspaceView.BeginTabRename(dockTab, agentPane);
            Frames.Pump();
            Assert.True(workspaceView.IsRenamingTab);

            var tabInput = workspaceView.FindControl<TextBox>("TabRenameInput")!;
            Assert.Equal("Pi", tabInput.Text);
            tabInput.Text = "API Refactor";
            Frames.Pump();
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Frames.Pump();

            Assert.False(workspaceView.IsRenamingTab);
            Assert.Equal("API Refactor", agent.CustomTitle);
            Assert.Equal("API Refactor", agentPane.Title);
            Assert.Equal("API Refactor", projectPanel.Items.Single(r => r.Id == agent.Id).Title);

            // Escape cancels tab rename without mutating title.
            workspaceView.BeginTabRename(dockTab, agentPane);
            Frames.Pump();
            tabInput.Text = "Canceled Title";
            Frames.Pump();
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Frames.Pump();
            Assert.False(workspaceView.IsRenamingTab);
            Assert.Equal("API Refactor", agent.DisplayTitle);
            Assert.Equal("API Refactor", agentPane.Title);

            // Now test Bot mode top tab bar rename.
            var bot = bots.CreateBot(new NewBotRequest("TabBot", "pi", "#2f9e63", "blank", null));
            var chat = bots.CreateChat(bot.Id, "pi")!;
            bots.SetBotMode(true);
            Frames.Pump();

            Assert.True(workspaceVm.CanRenamePane(chat.Id));
            var botLayout = Assert.IsType<DockLayout>(workspaceVm.CurrentLayout);
            var botPane = botLayout.Workspace.FindPane(chat.Id)!;
            var botTab = botLayout.GetVisualDescendants()
                .OfType<Control>()
                .First(c => c.GetType().Name == "DockTab"
                    && ReferenceEquals(c.GetType().GetProperty("Pane")?.GetValue(c), botPane));

            workspaceView.BeginTabRename(botTab, botPane);
            Frames.Pump();
            tabInput.Text = "Bot Release Notes";
            Frames.Pump();
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Frames.Pump();

            Assert.Equal("Bot Release Notes", bots.Bots.Single(b => b.Id == bot.Id).Chats.Single(c => c.Id == chat.Id).DisplayTitle);
            Assert.Equal("Bot Release Notes", botPane.Title);
            Assert.Equal("Bot Release Notes", AppHost.Get<BotPanelViewModel>().BotNodes.Single().Chats.Single(c => c.ChatId == chat.Id).Title);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact, FreshApp]
    public void ProjectSidebar_ManualRename_PreservesDragOrderAndChildCollapseState()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-rename-order-").FullName;
        var projects = AppHost.Get<IProjectService>();
        var panel = AppHost.Get<ProjectPanelViewModel>();

        var project = projects.AddProject(dir);
        var first = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "First" };
        var child = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Worker", ParentItemId = first.Id };
        var second = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "pi", Title = "Second" };
        projects.AddItem(project, first);
        projects.AddItem(project, child);
        projects.AddItem(project, second);
        projects.MoveItem(second.Id, first.Id, after: false);
        Frames.Pump();

        Assert.Equal([second.Id, first.Id], panel.Items.Select(r => r.Id).ToArray());
        var parentRow = panel.Items.Single(r => r.Id == first.Id);
        Assert.Single(parentRow.SpawnedChildren);
        parentRow.ToggleChildrenExpandedCommand.Execute(null);
        Assert.False(parentRow.IsChildrenExpanded);

        // Renaming parent updates title in-place without disturbing manual order or collapsed child state.
        projects.RenameItem(first.Id, "Coordinator");
        Frames.Pump();

        Assert.Equal([second.Id, first.Id], panel.Items.Select(r => r.Id).ToArray());
        var refreshedParent = panel.Items.Single(r => r.Id == first.Id);
        Assert.Same(parentRow, refreshedParent);
        Assert.Equal("Coordinator", refreshedParent.Title);
        Assert.False(refreshedParent.IsChildrenExpanded);
        Assert.Single(refreshedParent.SpawnedChildren);
    }

    [AvaloniaFact, FreshApp]
    public async Task AgentGuiTab_PiBotChat_AutoTitlesOnFirstPromptOnce_PreservesCustomTitle_AndExportsDisplayTitle()
    {
        var bots = AppHost.Get<IBotService>();
        var projects = AppHost.Get<IProjectService>();
        var settings = AppHost.Get<ISettingsStore>();
        var scanner = AppHost.Get<IAgentScanner>();
        var compiler = AppHost.Get<IAgentCommandCompiler>();
        var launchResolver = AppHost.Get<AcpLaunchResolver>();
        var dialects = AppHost.Get<AcpDialectRegistry>();
        var opener = AppHost.Get<IItemOpener>();
        var catalog = AppHost.Get<IAgentCatalog>();

        var bot = bots.CreateBot(new NewBotRequest("PiCoder", "pi", "#2f9e63", "blank", null));
        var chat = bots.CreateChat(bot.Id, "pi")!;
        var backingProject = bots.GetBackingProject(bot);
        var backingItem = bots.FindItem(chat.Id)!;
        var piDef = catalog.Find("pi")!;

        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        var beforeCount = fakeFactory.Created.Count;

        using var vm = new AgentGuiTabViewModel(
            backingProject,
            backingItem,
            piDef,
            settings,
            scanner,
            compiler,
            launchResolver,
            fakeFactory,
            dialects,
            projects,
            opener,
            bots: bots);

        var view = new AgentGuiTabView { DataContext = vm };
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        try
        {
            // Wait until ACP session finishes initializing.
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (vm.State != AgentGuiState.Ready && DateTime.UtcNow < deadline)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(15);
            }
            Assert.Equal(AgentGuiState.Ready, vm.State);
            var fakeSession = fakeFactory.Created[beforeCount];

            // Slash command does NOT consume first-turn auto-title.
            vm.InputText = "/model gpt-5";
            await vm.SendPromptAsync();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("Pi Chat", bots.Bots.Single(b => b.Id == bot.Id).Chats.Single(c => c.Id == chat.Id).DisplayTitle);

            // First real prompt auto-titles the Pi Bot chat (single line, whitespace collapsed).
            vm.InputText = "  修复   Pi Chat 首轮不自动命名问题\n附带详细复现步骤";
            await vm.SendPromptAsync();
            Dispatcher.UIThread.RunJobs();
            var afterFirst = bots.Bots.Single(b => b.Id == bot.Id).Chats.Single(c => c.Id == chat.Id);
            Assert.Equal("修复 Pi Chat 首轮不自动命名问题", afterFirst.Title);
            Assert.Equal("修复 Pi Chat 首轮不自动命名问题", afterFirst.DisplayTitle);
            Assert.Equal("修复 Pi Chat 首轮不自动命名问题", backingItem.DisplayTitle);

            // Second user message must NOT jump/overwrite the title.
            vm.InputText = "顺便检查一下单元测试覆盖率";
            await vm.SendPromptAsync();
            Dispatcher.UIThread.RunJobs();
            var afterSecond = bots.Bots.Single(b => b.Id == bot.Id).Chats.Single(c => c.Id == chat.Id);
            Assert.Equal("修复 Pi Chat 首轮不自动命名问题", afterSecond.Title);

            // Manual rename wins over subsequent AcpTitleUpdatedEvent, and export uses CustomTitle.
            bots.RenameChat(bot.Id, chat.Id, "Issue #230 修复记录");
            fakeSession.Emit(new AcpTitleUpdatedEvent("Agent Summary Title"));
            Dispatcher.UIThread.RunJobs();
            var afterManual = bots.Bots.Single(b => b.Id == bot.Id).Chats.Single(c => c.Id == chat.Id);
            Assert.Equal("Agent Summary Title", afterManual.Title);
            Assert.Equal("Issue #230 修复记录", afterManual.CustomTitle);
            Assert.Equal("Issue #230 修复记录", afterManual.DisplayTitle);

            var exportedMarkdown = vm.ExportTranscript();
            Assert.Contains("# Issue #230 修复记录", exportedMarkdown);
        }
        finally
        {
            await vm.CloseAsync();
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact, FreshApp]
    public void CodexSidebar_SessionContextMenuAndInlineRename_UpdatesProjectTitle()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-codex-rename-").FullName;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir);
        var item = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "pi", Title = "Pi" };
        projects.AddItem(project, item);

        var codex = AppHost.Get<CodexSidebarViewModel>();
        codex.IsActive = true;
        Dispatcher.UIThread.RunJobs();

        var session = codex.VisibleProjects.Single(p => p.Id == project.Id).Sessions.Single(s => s.ItemId == item.Id);
        Assert.True(session.CanRename);
        session.BeginRenameCommand.Execute(null);
        Assert.True(session.IsRenaming);
        session.CommitRename("Backend API");
        Dispatcher.UIThread.RunJobs();

        Assert.False(session.IsRenaming);
        Assert.Equal("Backend API", item.CustomTitle);
        Assert.Equal("Backend API", item.DisplayTitle);
        Assert.Equal("Backend API", codex.VisibleProjects.Single(p => p.Id == project.Id).Sessions.Single(s => s.ItemId == item.Id).Title);
    }

    [AvaloniaFact, FreshApp]
    public void TopTabBar_RightClickRename_RealizesTextPresenterAcceptsTypingAndHandlesPointerClicks()
    {
        string? dir = null;
        MainWindow? window = null;
        try
        {
            dir = Directory.CreateTempSubdirectory("octopus-tab-rename-ui-").FullName;
            window = OpenMainWindow();
            var projects = AppHost.Get<IProjectService>();
            var workspaceVm = AppHost.Get<WorkspaceViewModel>();
            var workspaceView = window.GetVisualDescendants().OfType<WorkspaceView>().Single();

            var project = projects.AddProject(dir);
            var activeAgent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "pi", Title = "Active Session" };
            var targetAgent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "pi", Title = "Review All PRs" };
            projects.AddItem(project, activeAgent);
            projects.AddItem(project, targetAgent);
            projects.ActivateItem(activeAgent.Id);
            Frames.Pump();

            var projectLayout = Assert.IsType<DockLayout>(workspaceVm.CurrentLayout);
            var targetPane = projectLayout.Workspace.FindPane(targetAgent.Id)!;
            var targetTab = projectLayout.GetVisualDescendants()
                .OfType<Control>()
                .First(c => c.GetType().Name == "DockTab"
                    && ReferenceEquals(c.GetType().GetProperty("Pane")?.GetValue(c), targetPane));

            // 1. Right-click an inactive tab and click the Rename entry in the opened MenuSurface.
            var ctxArgs = new ContextRequestedEventArgs
            {
                RoutedEvent = Control.ContextRequestedEvent,
                Source = targetTab,
            };
            targetTab.RaiseEvent(ctxArgs);
            Frames.Pump();
            Assert.True(ctxArgs.Handled);

            var menu = window.OwnedWindows
                .SelectMany(w => w.GetVisualDescendants().OfType<MenuSurface>())
                .FirstOrDefault()
                ?? window.GetVisualDescendants().OfType<MenuSurface>().FirstOrDefault();
            Assert.NotNull(menu);
            Assert.True(menu.IsOpen);

            var renameHeader = AppLangResources.Get(AppLangResourceKind.Rename);
            var renameEntry = Assert.Single(
                menu.Items.OfType<MenuEntry>(),
                entry => string.Equals(entry.Header?.ToString(), renameHeader, StringComparison.Ordinal));
            Assert.True(renameEntry.Bounds.Width > 0 && renameEntry.Bounds.Height > 0);
            var entryTop = Assert.IsAssignableFrom<WindowBase>(TopLevel.GetTopLevel(renameEntry));
            var entryPt = Avalonia.VisualExtensions.TranslatePoint(
                renameEntry,
                new Avalonia.Point(renameEntry.Bounds.Width / 2, renameEntry.Bounds.Height / 2),
                entryTop)!.Value;
            entryTop.MouseDown(entryPt, MouseButton.Left);
            entryTop.MouseUp(entryPt, MouseButton.Left);
            Frames.Pump();
            Frames.Pump();

            // 2. Rename editor must render a real TextPresenter (not a blank untemplated TextBox), hold focus, and auto-select text.
            var host = workspaceView.FindControl<Border>("TabRenameHost")!;
            var tabInput = workspaceView.FindControl<TextBox>("TabRenameInput")!;
            Assert.True(host.IsVisible,
                $"Expected TabRenameHost visible. menuOpen={menu.IsOpen}, entryPt={entryPt}, entryBounds={renameEntry.Bounds}, " +
                $"isRenaming={workspaceView.IsRenamingTab}, tabText='{tabInput.Text}', focused={window.FocusManager?.GetFocusedElement()?.GetType().Name}, " +
                $"activeTitle='{activeAgent.DisplayTitle}', targetTitle='{targetAgent.DisplayTitle}', targetCustom='{targetAgent.CustomTitle}'");
            Assert.True(workspaceView.IsRenamingTab);
            Assert.NotNull(tabInput.Template);
            var presenter = tabInput.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.TextPresenter>().FirstOrDefault();
            Assert.NotNull(presenter);
            Assert.Equal("Review All PRs", presenter.Text);
            Assert.True(presenter.Bounds.Width > 0 && presenter.Bounds.Height > 0);
            Assert.True(tabInput.IsFocused);
            Assert.Equal("Review All PRs", tabInput.SelectedText);

            // 3. Clicking inside TabRenameHost (both on its inner padding and on the text box) keeps the rename editor active and focused.
            var hostPadPt = Avalonia.VisualExtensions.TranslatePoint(host, new Avalonia.Point(2, host.Bounds.Height / 2), window)!.Value;
            window.MouseDown(hostPadPt, MouseButton.Left);
            window.MouseUp(hostPadPt, MouseButton.Left);
            Frames.Pump();
            Assert.True(workspaceView.IsRenamingTab);
            Assert.True(tabInput.IsFocused);

            var inputCenterPt = Avalonia.VisualExtensions.TranslatePoint(tabInput, new Avalonia.Point(tabInput.Bounds.Width / 2, tabInput.Bounds.Height / 2), window)!.Value;
            window.MouseDown(inputCenterPt, MouseButton.Left);
            window.MouseUp(inputCenterPt, MouseButton.Left);
            Frames.Pump();
            Assert.True(workspaceView.IsRenamingTab);
            Assert.True(tabInput.IsFocused);

            // 4. Typing replaces the selected text and Enter commits to model + tab.
            tabInput.SelectAll();
            window.KeyTextInput("PR Triage");
            Frames.Pump();
            Assert.Equal("PR Triage", tabInput.Text);
            Assert.Equal("PR Triage", presenter.Text);

            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Frames.Pump();
            Assert.False(workspaceView.IsRenamingTab);
            Assert.False(host.IsVisible);
            Assert.Equal("PR Triage", targetAgent.CustomTitle);
            Assert.Equal("PR Triage", targetPane.Title);

            // 5. Clicking outside TabRenameHost on the workspace commits the active rename.
            workspaceView.BeginTabRename(targetTab, targetPane);
            Frames.Pump();
            Assert.True(workspaceView.IsRenamingTab);
            tabInput.Text = "Click Outside Commit";
            Frames.Pump();
            var outsidePt = Avalonia.VisualExtensions.TranslatePoint(workspaceView, new Avalonia.Point(workspaceView.Bounds.Width - 10, workspaceView.Bounds.Height - 10), window)!.Value;
            window.MouseDown(outsidePt, MouseButton.Left);
            window.MouseUp(outsidePt, MouseButton.Left);
            Frames.Pump();
            Assert.False(workspaceView.IsRenamingTab);
            Assert.False(host.IsVisible);
            Assert.Equal("Click Outside Commit", targetAgent.CustomTitle);
            Assert.Equal("Click Outside Commit", targetPane.Title);
        }
        finally
        {
            if (window is not null)
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
            if (dir is not null)
            {
                try
                {
                    if (Directory.Exists(dir))
                    {
                        Directory.Delete(dir, recursive: true);
                    }
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }
    }
}
