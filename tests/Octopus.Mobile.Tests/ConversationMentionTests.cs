using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Octopus.App.Common.Mentions;
using Octopus.Core.Agents;
using Octopus.Mobile.Bots;
using Octopus.Mobile.Conversations;
using Octopus.Mobile.Demo;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Protocol;
using Octopus.Remote.Tests;
using TKCode.Arc.Mobile;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>Inline @session / @agent / @device-agent / @file / @skill mentions and cross-device task dispatch in the phone composer.</summary>
public class ConversationMentionTests
{
    private static (ConversationPage Page, ConversationViewModel ViewModel) OpenDemoConversation(Phone phone)
    {
        phone.Workspace.ConversationStep = TimeSpan.FromMilliseconds(40);
        var station = phone.Workspace.Hosts.Single(host => host.Id == "station");
        var gui = station.Projects[0].Sessions.Single(session => session.IsGui);
        phone.Shell.ShowHost(station);
        phone.Shell.ShowSession(gui);
        Assert.True(Phone.Until(() => phone.Top<ConversationPage>().DataContext is ConversationViewModel { IsLoaded: true }));
        var page = phone.Top<ConversationPage>();
        return (page, (ConversationViewModel)page.DataContext!);
    }

    [AvaloniaFact]
    public void At_button_and_typed_queries_write_several_inline_tokens_that_travel_with_the_prompt()
    {
        using var phone = new Phone();
        var (page, vm) = OpenDemoConversation(phone);
        var field = page.FindControl<TextArea>("PromptField")!;

        Assert.True(vm.SupportsMentions);
        // No dedicated @ button on the left; users trigger mentions by typing '@' directly in the input field.
        Assert.Null(page.FindControl<Control>("MentionButton"));

        // Typing '@' opens the mention suggestion strip and writes the token.
        vm.PromptText = "请 @";
        vm.PromptCaretIndex = vm.PromptText.Length;
        Assert.True(Phone.Until(() => vm.IsMentionStripOpen));
        vm.InsertMentionCommand.Execute(vm.MentionSuggestions.First(t => t.TargetId == "claude"));
        Assert.Equal("请 @Claude Code ", vm.PromptText);
        Assert.False(vm.IsMentionStripOpen);

        // A second one typed by hand later in the sentence: several targets in one prompt.
        vm.PromptText += "和 @co";
        vm.PromptCaretIndex = vm.PromptText.Length;
        Assert.True(Phone.Until(() => vm.IsMentionStripOpen));
        vm.InsertMentionCommand.Execute(vm.MentionSuggestions.First(t => t.TargetId == "codex"));
        vm.PromptText += "一起看看";
        Phone.Pump();

        Assert.Equal(vm.PromptText, field.Text);
        Assert.Equal(2, MentionEditing.GetSpans(field).Count);
        Assert.Contains(TopLevel.GetTopLevel(page)!.GetVisualDescendants(), v => v is MentionHighlightLayer);

        vm.SendCommand.Execute(null);
        var demo = (DemoWorkspace.DemoConversation)vm.Conversation!;
        Assert.True(Phone.Until(() => demo.Sent.Count > 0));
        Assert.Equal("请 @Claude Code 和 @Codex 一起看看", demo.Sent[^1]);
        Assert.Equal(["claude", "codex"], demo.SentMentions[^1].Select(m => m.TargetId).ToArray());
        Assert.Empty(vm.MentionTokens);
    }

    [AvaloniaFact]
    public void Mention_picker_supports_category_switching_workspace_files_and_skills()
    {
        using var phone = new Phone();
        var (page, vm) = OpenDemoConversation(phone);

        vm.PromptText = "@";
        vm.PromptCaretIndex = 1;
        Assert.True(Phone.Until(() => vm.IsMentionStripOpen && vm.MentionCategories.Count == 6));
        Assert.Equal(MentionCategory.All, vm.SelectedMentionCategory);
        Assert.NotNull(page.FindControl<Control>("MentionPanel"));
        Assert.NotNull(page.FindControl<Control>("MentionCategoryTabs"));

        // Switch to Devices: lists other paired online machines' ACP agents (MacBook Pro/Claude, MacBook Pro/Codex).
        vm.SelectMentionCategoryByKind(MentionCategory.Devices);
        Phone.Pump();
        Assert.Equal(MentionCategory.Devices, vm.SelectedMentionCategory);
        Assert.NotEmpty(vm.MentionSuggestions);
        Assert.All(vm.MentionSuggestions, t => Assert.Equal(MentionCategory.Devices, t.Category));
        Assert.Contains(vm.MentionSuggestions, t => t.HostId == "mac" && t.AgentId == "claude");

        // Switch to Agents: lists local host agents.
        vm.SelectMentionCategoryByKind(MentionCategory.Agents);
        Phone.Pump();
        Assert.All(vm.MentionSuggestions, t => Assert.Equal(MentionCategory.Agents, t.Category));
        Assert.Contains(vm.MentionSuggestions, t => t.TargetId == "claude");

        // Switch to Files: loads project files and picking one attaches it to PendingAttachments (matching Desktop).
        vm.SelectMentionCategoryByKind(MentionCategory.Files);
        Assert.True(Phone.Until(() => vm.MentionSuggestions.Any(t => t.IsFile)));
        var fileTarget = vm.MentionSuggestions.First(t => t.IsFile);
        vm.InsertMentionCommand.Execute(fileTarget);
        Assert.False(vm.IsMentionStripOpen);
        Assert.Equal("", vm.PromptText);
        Assert.Contains(vm.PendingAttachments, a => a.RemotePath == fileTarget.FileRemotePath);

        // Switch to Skills: lists skills and picking one inserts its token.
        vm.PromptText = "请运行 @";
        vm.PromptCaretIndex = vm.PromptText.Length;
        Assert.True(Phone.Until(() => vm.IsMentionStripOpen));
        vm.SelectMentionCategoryByKind(MentionCategory.Skills);
        Phone.Pump();
        Assert.NotEmpty(vm.MentionSuggestions);
        var reviewSkill = vm.MentionSuggestions.First(t => t.IsSkill && t.TargetId == "review");
        vm.InsertMentionCommand.Execute(reviewSkill);
        Assert.Equal("请运行 /review ", vm.PromptText);
        Assert.False(vm.IsMentionStripOpen);
    }

    [AvaloniaFact]
    public void Mentioning_another_device_agent_directly_spawns_root_session_on_that_machine_with_jump_banner()
    {
        using var phone = new Phone();
        var (_, vm) = OpenDemoConversation(phone);
        var mac = phone.Workspace.Hosts.Single(h => h.Id == "mac");
        var initialMacSessions = mac.Projects.SelectMany(p => p.Sessions).Count();
        var stationDemo = (DemoWorkspace.DemoConversation)vm.Conversation!;

        vm.PromptText = "@";
        vm.PromptCaretIndex = 1;
        Assert.True(Phone.Until(() => vm.IsMentionStripOpen));
        vm.SelectMentionCategoryByKind(MentionCategory.Devices);
        Phone.Pump();

        var macClaude = vm.MentionSuggestions.First(t => t.Kind == MobileMentionKinds.RemoteDeviceAgent && t.HostId == "mac" && t.AgentId == "claude");
        vm.InsertMentionCommand.Execute(macClaude);
        Assert.True(vm.HasDirectDispatchMentions);
        Assert.NotEmpty(vm.DirectDispatchBannerText);

        vm.PromptText += "帮我运行后端单元测试";
        vm.PromptCaretIndex = vm.PromptText.Length;
        Phone.Pump();

        vm.SendCommand.Execute(null);
        Assert.True(Phone.Until(() => vm.HasLastDispatchedTask));

        // Dispatched straight to MacBook Pro as a new root GUI session without burning a turn on station.
        Assert.Empty(stationDemo.Sent);
        Assert.Equal(initialMacSessions + 1, mac.Projects.SelectMany(p => p.Sessions).Count());
        var dispatched = vm.LastDispatchedTask!;
        Assert.True(dispatched.CreatedNewSession);
        Assert.Equal("MacBook Pro", dispatched.HostName);
        Assert.True(dispatched.Session.IsGui);
        Assert.Equal("claude", dispatched.Session.AgentId);
        Assert.Null(dispatched.Session.ParentItemId);
        Assert.Contains("帮我运行后端单元测试", dispatched.Session.Title, StringComparison.Ordinal);

        // One-tap jump navigates directly to the dispatched remote session.
        vm.OpenDispatchedSessionCommand.Execute(null);
        Phone.Settle();
        var opened = phone.Top<ConversationPage>();
        Assert.Equal(dispatched.Session.Id, opened.ViewModel.Session.Id);
    }

    [AvaloniaFact]
    public void Mentioning_another_device_root_session_dispatches_prompt_directly_to_that_session()
    {
        using var phone = new Phone(useBotHomeRoot: true);
        var homePage = phone.Top<BotHomePage>();
        Assert.True(Phone.Until(() => homePage.ViewModel.HasActiveBot && homePage.ViewModel.HasActiveSession));
        var vm = homePage.EmbeddedConversation!.ViewModel;
        Assert.True(Phone.Until(() => vm.IsLoaded));

        var station = phone.Workspace.Hosts.Single(h => h.Id == "station");
        var stationGui = station.Projects[0].Sessions.Single(s => s.IsGui);

        vm.PromptText = "@";
        vm.PromptCaretIndex = 1;
        Assert.True(Phone.Until(() => vm.IsMentionStripOpen));
        vm.SelectMentionCategoryByKind(MentionCategory.Sessions);
        Phone.Pump();

        var remoteRoot = vm.MentionSuggestions.First(t => t.Kind == MobileMentionKinds.RemoteSession && t.TargetSession?.Id == stationGui.Id);
        vm.InsertMentionCommand.Execute(remoteRoot);
        Assert.True(vm.HasDirectDispatchMentions);

        vm.PromptText += "补齐 OpenAPI 错误码说明";
        vm.PromptCaretIndex = vm.PromptText.Length;
        Phone.Pump();

        vm.SendCommand.Execute(null);
        Assert.True(Phone.Until(() => vm.HasLastDispatchedTask));

        Assert.False(vm.LastDispatchedTask!.CreatedNewSession);
        Assert.Equal(stationGui.Id, vm.LastDispatchedTask.Session.Id);
        Assert.True(phone.Workspace.Conversations.TryGetValue(stationGui.Id, out var stationConv));
        Assert.Contains(stationConv!.Sent, s => s.Contains("补齐 OpenAPI 错误码说明", StringComparison.Ordinal));
    }

    [AvaloniaFact]
    public async Task Remote_wire_surfaces_host_device_agent_mentions_and_sends_device_agent_token_to_host()
    {
        await using var relay = new FakeRelay();
        await using var studio = await Computer.StartAsync(relay, advertiseAcpMentions: true);
        var project = studio.Workspace.AddProject("Octopus", "/home/ada/code/Octopus");
        var item = studio.Workspace.AddItem(project, "主会话", "claude", surface: ItemSurfaces.Gui);
        var hostConversation = studio.Workspace.ConversationOf(item.Id);
        studio.Workspace.MentionTargets.Add(new AcpMentionTargetMessage
        {
            Kind = CollabMentionKinds.DeviceAgent,
            TargetId = CollabMentionKinds.DeviceAgentTarget("mac-mini", "codex"),
            Name = "Mac mini/Codex",
            AgentId = "codex",
            Subtitle = "将在 Mac mini 新建分支执行",
        });
        studio.Workspace.MentionTargets.Add(new AcpMentionTargetMessage
        {
            Kind = CollabMentionKinds.Agent,
            TargetId = "claude",
            Name = "Claude Code",
            AgentId = "claude",
            Subtitle = "gui",
        });

        using var phone = new RealPhone(relay);
        phone.SignIn(relay);
        phone.Pair(studio);
        phone.Model<HostsViewModel>().Online.Single().OpenCommand.Execute(null);
        Assert.True(Phone.Until(() => phone.Shell.Top is HostPage));
        var host = phone.Model<HostViewModel>().Host;
        Assert.True(Phone.Until(() => host.Projects.Count == 1 && host.Projects[0].Sessions.Count == 1));
        phone.Shell.ShowSession(host.Projects[0].Sessions.Single());
        Assert.True(Phone.Until(() => phone.Shell.Top is ConversationPage));
        var vm = phone.Model<ConversationViewModel>();
        Assert.True(Phone.Until(() => vm.IsLoaded && vm.SupportsMentions));

        vm.PromptText = "@";
        vm.PromptCaretIndex = 1;
        Assert.True(Phone.Until(() => vm.IsMentionStripOpen && vm.MentionSuggestions.Any(t => t.Kind == CollabMentionKinds.DeviceAgent)));

        vm.SelectMentionCategoryByKind(MentionCategory.Devices);
        Phone.Pump();
        var deviceTarget = Assert.Single(vm.MentionSuggestions);
        Assert.Equal(CollabMentionKinds.DeviceAgent, deviceTarget.Kind);
        Assert.Equal("mac-mini/codex", deviceTarget.TargetId);

        vm.InsertMentionCommand.Execute(deviceTarget);
        Assert.False(vm.HasDirectDispatchMentions); // Host-managed device-agent travels through host CollabCoordinator.
        vm.PromptText += "在新分支修复 CI";
        vm.PromptCaretIndex = vm.PromptText.Length;
        Phone.Pump();

        vm.SendCommand.Execute(null);
        AcpPromptMessage? received = null;
        Assert.True(Phone.Until(() => hostConversation.Prompts.TryDequeue(out received)));
        Assert.NotNull(received);
        Assert.Equal("@Mac mini/Codex 在新分支修复 CI", received!.Text);
        var sentMention = Assert.Single(received.Mentions!);
        Assert.Equal(CollabMentionKinds.DeviceAgent, sentMention.Kind);
        Assert.Equal("mac-mini/codex", sentMention.TargetId);
        Assert.Equal("@Mac mini/Codex", sentMention.Text);
        Assert.Equal("codex", sentMention.AgentId);
    }

    [AvaloniaFact]
    public async Task Remote_wire_matches_agy_mentions_by_id_name_and_chinese_alias()
    {
        await using var relay = new FakeRelay();
        await using var studio = await Computer.StartAsync(relay, advertiseAcpMentions: true);
        var project = studio.Workspace.AddProject("Octopus", "/home/ada/code/Octopus");
        var item = studio.Workspace.AddItem(project, "主会话", "claude", surface: ItemSurfaces.Gui);
        studio.Workspace.MentionTargets.Add(new AcpMentionTargetMessage
        {
            Kind = CollabMentionKinds.Agent,
            TargetId = "agy",
            Name = "Antigravity CLI",
            AgentId = "agy",
            Subtitle = "gui",
            Aliases = ["agy", "antigravity", "antigravity-cli", "反重力", "反重力cli"],
        });

        using var phone = new RealPhone(relay);
        phone.SignIn(relay);
        phone.Pair(studio);
        phone.Model<HostsViewModel>().Online.Single().OpenCommand.Execute(null);
        Assert.True(Phone.Until(() => phone.Shell.Top is HostPage));
        var host = phone.Model<HostViewModel>().Host;
        Assert.True(Phone.Until(() => host.Projects.Count == 1 && host.Projects[0].Sessions.Count == 1));
        phone.Shell.ShowSession(host.Projects[0].Sessions.Single());
        Assert.True(Phone.Until(() => phone.Shell.Top is ConversationPage));
        var vm = phone.Model<ConversationViewModel>();
        Assert.True(Phone.Until(() => vm.IsLoaded && vm.SupportsMentions));

        vm.PromptText = "@";
        vm.PromptCaretIndex = 1;
        Assert.True(Phone.Until(() => vm.IsMentionStripOpen && vm.MentionSuggestions.Any(t => t.TargetId == "agy")));

        foreach (var query in new[] { "@agy", "@antigravity", "@反重力" })
        {
            vm.PromptText = query;
            vm.PromptCaretIndex = query.Length;
            Phone.Pump();
            Assert.True(vm.IsMentionStripOpen, $"Expected mention strip open for {query}");
            Assert.Contains(vm.MentionSuggestions, t => t.Kind == CollabMentionKinds.Agent && t.TargetId == "agy");
        }
    }
}
