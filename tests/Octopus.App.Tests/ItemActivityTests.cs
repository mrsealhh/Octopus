using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.Agents.Signals;
using Octopus.App.Activity;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Shell;
using Octopus.App.Workspace;
using Octopus.Core.Projects;
using TKCode.Arc;
using Xunit;

namespace Octopus.App.Tests;

public class SessionTitleTests
{
    [Theory]
    [InlineData("✳ Fix the login test", "Fix the login test", false)]
    [InlineData("⠂ Fix the login test", "Fix the login test", true)]
    [InlineData("⠐ Fix the login test", "Fix the login test", true)]
    [InlineData("◐ Reviewing", "Reviewing", true)]
    [InlineData("✳ Claude Code", "Claude Code", false)]
    [InlineData("token@mac:~/code", "token@mac:~/code", false)]
    [InlineData("* star.txt", "star.txt", false)]
    [InlineData("*.txt in vim", "*.txt in vim", false)]
    [InlineData("⠂", "", true)]
    [InlineData("  ", "", false)]
    [InlineData(null, "", false)]
    [InlineData("pwsh.exe", "", false)]
    [InlineData(@"C:\Program Files\PowerShell\7\pwsh.exe", "", false)]
    [InlineData("Windows PowerShell", "Windows PowerShell", false)]
    [InlineData("notes for foo.exe", "notes for foo.exe", false)]
    public void The_status_mark_is_split_from_the_name(string? raw, string text, bool working)
    {
        Assert.Equal(new SessionTitle(text, working), SessionTitle.Parse(raw));
    }
}

public class SessionNameTests
{
    [Theory]
    [InlineData("您好", "您好")]
    [InlineData("  fix   the\tlogin test \nsecond line", "fix the login test")]
    [InlineData("\n\n  second  ", "second")]
    [InlineData("/model", "")]
    [InlineData("", "")]
    [InlineData(null, "")]
    [InlineData("0123456789012345678901234567890123456789XYZ", "0123456789012345678901234567890123456789…")]
    public void A_prompt_becomes_a_short_title(string? prompt, string title)
    {
        Assert.Equal(title, SessionName.FromPrompt(prompt));
    }

    [Fact]
    public void The_payload_gives_the_prompt_and_the_transcript()
    {
        Assert.Equal(
            new SessionPayload("hi", "/t.jsonl", "x"),
            SessionName.ReadPayload("""{"prompt":"hi","transcript_path":"/t.jsonl","session_id":"x"}"""));
        Assert.Equal(
            new SessionPayload("反重力的标签没有拿到会话标题", "/a/brain/c1/.system_generated/logs/transcript.jsonl", "c1", "/a/brain/c1"),
            SessionName.ReadPayload("""{"lastUserInput":"反重力的标签没有拿到会话标题","transcriptPath":"/a/brain/c1/.system_generated/logs/transcript.jsonl","conversationId":"c1","artifactDirectoryPath":"/a/brain/c1"}"""));
        Assert.Equal(
            new SessionPayload(null, null, "codex-thread-1"),
            SessionName.ReadPayload("""{"thread-id":"codex-thread-1"}"""));
        Assert.Equal(default, SessionName.ReadPayload("not json"));
        Assert.Equal(default, SessionName.ReadPayload("""{"prompt":3}"""));
    }

    [Fact]
    public void The_latest_ai_title_of_the_transcript_wins()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllLines(path,
            [
                """{"type":"user","message":{"content":"\"ai-title\" in a prompt"}}""",
                """{"type":"ai-title","aiTitle":"First topic","sessionId":"s"}""",
                """{"type":"last-prompt","lastPrompt":"x"}""",
                """{"type":"ai-title","aiTitle":"Second topic","sessionId":"s"}""",
                """{"type":"ai-title","aiTitle":"broken""",
            ]);
            Assert.Equal("Second topic", SessionName.ReadTranscriptTitle(path));
            File.WriteAllText(path, """{"type":"last-prompt","lastPrompt":"您好"}""");
            Assert.Null(SessionName.ReadTranscriptTitle(path));
            Assert.Null(SessionName.ReadTranscriptTitle(path + ".missing"));
        }
        finally
        {
            File.Delete(path);
        }
    }
}

/// <summary>The session title of a terminal becomes the item's title, and its spinner the item's "working" state.</summary>
public class ItemActivityTests
{
    [AvaloniaFact, FreshApp]
    public void The_title_and_the_spinner_follow_the_terminal()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-activity-").FullName;
        var window = new MainWindow();
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var project = projects.AddProject(dir);
            var agent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Claude Code" };
            projects.AddItem(project, agent);
            Frames.Pump();

            var activity = AppHost.Get<IItemActivityService>();
            var panel = AppHost.Get<ShellViewModel>().Panel;
            var pane = window.GetVisualDescendants().OfType<DockLayout>().Single().Workspace.FindPane(agent.Id)!;
            var restIcon = pane.Icon;
            Assert.Null(restIcon);

            // Working: the name without the mark, a spinner in the row and a turning ring on the tab.
            activity.ReportTitle(agent.Id, "⠂ Fix the login test");
            Frames.Pump();
            Assert.Equal("Fix the login test", agent.Title);
            Assert.Equal("Fix the login test", pane.Title);
            Assert.True(panel.Items.Single().IsWorking);
            Assert.Equal(ItemActivity.Working, activity.Of(agent.Id));
            Assert.NotSame(restIcon, pane.Icon);

            // The next spinner frame is no news; the rest mark ends the work.
            var changes = 0;
            activity.Changed += (_, _) => changes++;
            activity.ReportTitle(agent.Id, "⠐ Fix the login test");
            Assert.Equal(0, changes);
            activity.ReportTitle(agent.Id, "✳ Fix the login test");
            Frames.Pump();
            Assert.Equal(1, changes);
            Assert.False(panel.Items.Single().IsWorking);
            Assert.Same(restIcon, pane.Icon);

            // A name the user gave stays; the session's name is kept underneath.
            projects.RenameItem(agent.Id, "Reviewer");
            activity.ReportTitle(agent.Id, "⠂ Another task");
            Frames.Pump();
            Assert.Equal("Reviewer", pane.Title);
            Assert.Equal("Another task", agent.Title);

            // Exit ends the work.
            activity.ReportExit(agent.Id);
            Assert.Equal(ItemActivity.Idle, activity.Of(agent.Id));
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact, FreshApp]
    public void An_agent_that_asks_shows_a_yellow_dot_on_its_row_and_its_project()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-activity-").FullName;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir);
        var agent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Claude Code" };
        projects.AddItem(project, agent);
        var row = AppHost.Get<ShellViewModel>().Panel.Items.Single();
        var chip = AppHost.Get<Octopus.App.Sidebar.ProjectRailViewModel>().Chips.Single(c => c.Id == project.Id);
        var hub = AppHost.Get<ISignalHub>();
        AgentSignal Signal(string channel) => new("claude", channel, agent.Id, "", 0, 0, "{}");

        // A permission request or a question: waiting, yellow; the project's square says so too.
        hub.Publish(Signal("permission-request"));
        Frames.Pump();
        Assert.True(row.IsWaiting);
        Assert.False(row.HasError);
        Assert.True(chip.NeedsInput);

        // Answered: the next turn starts, and the dots go.
        hub.Publish(Signal("prompt-submit"));
        Frames.Pump();
        Assert.False(row.IsWaiting);
        Assert.False(chip.NeedsInput);
        Assert.True(chip.IsWorking);

        // A failed turn is red, and is not "waiting".
        hub.Publish(Signal("stop-failure"));
        Frames.Pump();
        Assert.True(row.HasError);
        Assert.False(row.IsWaiting);
        Assert.False(chip.NeedsInput);
    }

    [AvaloniaFact, FreshApp]
    public void A_turn_that_finished_out_of_sight_stays_marked_until_the_tab_is_viewed()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-activity-").FullName;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir);
        var first = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Claude Code" };
        var second = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Claude Code" };
        projects.AddItem(project, first);
        projects.AddItem(project, second);
        projects.ActivateItem(second.Id);
        var activity = AppHost.Get<IItemActivityService>();
        var rows = AppHost.Get<ShellViewModel>().Panel.Items;
        var chip = AppHost.Get<Octopus.App.Sidebar.ProjectRailViewModel>().Chips.Single(c => c.Id == project.Id);
        var hub = AppHost.Get<ISignalHub>();
        AgentSignal Signal(ProjectItem item, string channel) => new("claude", channel, item.Id, "", 0, 0, "{}");

        // The tab in front finishes: the user saw it, nothing to mark.
        hub.Publish(Signal(second, "prompt-submit"));
        hub.Publish(Signal(second, "stop"));
        Frames.Pump();
        Assert.Equal(ItemActivity.Idle, activity.Of(second.Id));
        Assert.False(chip.IsDone);

        // Another tab finishes while the user looks at this one: green dot on its row and on the project, until it is viewed.
        hub.Publish(Signal(first, "prompt-submit"));
        Frames.Pump();
        Assert.True(chip.IsWorking);
        hub.Publish(Signal(first, "stop"));
        Frames.Pump();
        Assert.Equal(ItemActivity.Done, activity.Of(first.Id));
        Assert.True(rows.Single(r => r.Id == first.Id).IsDone);
        Assert.False(rows.Single(r => r.Id == first.Id).IsWorking);
        Assert.True(chip.IsDone);
        Assert.False(chip.IsWorking);

        // A repeated end of turn does not wipe the mark; the next turn replaces it; viewing the tab clears it.
        hub.Publish(Signal(first, "stop"));
        Assert.Equal(ItemActivity.Done, activity.Of(first.Id));
        projects.ActivateItem(first.Id);
        Frames.Pump();
        Assert.Equal(ItemActivity.Idle, activity.Of(first.Id));
        Assert.False(rows.Single(r => r.Id == first.Id).IsDone);
        Assert.False(chip.IsDone);
    }

    [AvaloniaFact, FreshApp]
    public void A_session_the_agent_never_names_is_titled_after_its_prompt_then_its_transcript()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-activity-").FullName;
        var transcript = Path.Combine(dir, "session.jsonl");
        File.WriteAllText(transcript, """{"type":"last-prompt","lastPrompt":"您好"}""" + "\n");
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir);
        var agent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Claude Code" };
        projects.AddItem(project, agent);
        var activity = AppHost.Get<IItemActivityService>();
        var hub = AppHost.Get<ISignalHub>();
        AgentSignal Signal(string channel, string payload) => new("claude", channel, agent.Id, "", 0, 0, payload);

        // The first prompt stands in for the name; Claude repeating its own name does not undo it.
        hub.Publish(Signal("prompt-submit", $$"""{"prompt":"您好","transcript_path":{{System.Text.Json.JsonSerializer.Serialize(transcript)}}}"""));
        Frames.Pump();
        Assert.Equal("您好", agent.Title);
        activity.ReportTitle(agent.Id, "✳ Claude Code");
        Assert.Equal("您好", agent.Title);
        hub.Publish(Signal("prompt-submit", """{"prompt":"second prompt"}"""));
        Frames.Pump();
        Assert.Equal("您好", agent.Title);

        // Once the transcript has a title, the end of a turn picks it up.
        File.AppendAllText(transcript, """{"type":"ai-title","aiTitle":"登录测试修复"}""" + "\n");
        hub.Publish(Signal("stop", $$"""{"transcript_path":{{System.Text.Json.JsonSerializer.Serialize(transcript)}}}"""));
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (agent.Title != "登录测试修复" && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(20);
            Dispatcher.UIThread.RunJobs();
        }
        Assert.Equal("登录测试修复", agent.Title);
        activity.ReportTitle(agent.Id, "✳ Claude Code");
        Assert.Equal("登录测试修复", agent.Title);

        // A real terminal title still wins.
        activity.ReportTitle(agent.Id, "✳ Another topic");
        Assert.Equal("Another topic", agent.Title);
    }

    [AvaloniaFact, FreshApp]
    public void An_antigravity_session_is_titled_from_lastUserInput_then_conversation_summaries_and_resets_on_session_switch()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-agy-activity-").FullName;
        var dbPath = Path.Combine(dir, "conversation_summaries.db");
        void UpsertSummary(string id, string title, string preview)
        {
            var cs = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString();
            using var conn = new Microsoft.Data.Sqlite.SqliteConnection(cs);
            conn.Open();
            using var create = conn.CreateCommand();
            create.CommandText = """
                CREATE TABLE IF NOT EXISTS conversation_summaries (
                    conversation_id text PRIMARY KEY,
                    title text NOT NULL DEFAULT "",
                    preview text NOT NULL DEFAULT ""
                );
                """;
            create.ExecuteNonQuery();
            using var upsert = conn.CreateCommand();
            upsert.CommandText = """
                INSERT INTO conversation_summaries (conversation_id, title, preview)
                VALUES ($id, $title, $preview)
                ON CONFLICT(conversation_id) DO UPDATE SET title = excluded.title, preview = excluded.preview;
                """;
            upsert.Parameters.AddWithValue("$id", id);
            upsert.Parameters.AddWithValue("$title", title);
            upsert.Parameters.AddWithValue("$preview", preview);
            upsert.ExecuteNonQuery();
        }

        string TranscriptOf(string id) => Path.Combine(dir, "brain", id, ".system_generated", "logs", "transcript.jsonl");
        string ArtifactsOf(string id) => Path.Combine(dir, "brain", id);

        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir);
        var agent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "agy", Title = "Antigravity CLI" };
        projects.AddItem(project, agent);
        _ = AppHost.Get<IItemActivityService>();
        var hub = AppHost.Get<ISignalHub>();
        AgentSignal Signal(string channel, object payload) =>
            new("agy", channel, agent.Id, "", 0, 0, System.Text.Json.JsonSerializer.Serialize(payload));

        void WaitTitle(string expected)
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (agent.Title != expected && DateTime.UtcNow < deadline)
            {
                Thread.Sleep(20);
                Dispatcher.UIThread.RunJobs();
            }
            Assert.Equal(expected, agent.Title);
        }

        // SessionStart on a fresh conversation leaves the default name until a prompt or stored title exists.
        hub.Publish(Signal("session-start", new { conversationId = "conv-1", transcriptPath = TranscriptOf("conv-1"), artifactDirectoryPath = ArtifactsOf("conv-1") }));
        Frames.Pump();
        Assert.Equal("Antigravity CLI", agent.Title);

        // First PreInvocation titles the tab immediately from lastUserInput.
        hub.Publish(Signal("invocation", new
        {
            conversationId = "conv-1",
            transcriptPath = TranscriptOf("conv-1"),
            artifactDirectoryPath = ArtifactsOf("conv-1"),
            lastUserInput = "反重力的标签没有拿到会话标题",
        }));
        Frames.Pump();
        Assert.Equal("反重力的标签没有拿到会话标题", agent.Title);

        // Once agy writes the generated title to conversation_summaries.db, Stop picks it up.
        UpsertSummary("conv-1", "Anti-Gravity Label Missing", "反重力的标签没有拿到会话标题");
        hub.Publish(Signal("stop", new
        {
            conversationId = "conv-1",
            transcriptPath = TranscriptOf("conv-1"),
            artifactDirectoryPath = ArtifactsOf("conv-1"),
            lastUserInput = "反重力的标签没有拿到会话标题",
        }));
        WaitTitle("Anti-Gravity Label Missing");

        // Follow-up prompts in the same conversation do not clobber the generated title.
        hub.Publish(Signal("invocation", new
        {
            conversationId = "conv-1",
            transcriptPath = TranscriptOf("conv-1"),
            artifactDirectoryPath = ArtifactsOf("conv-1"),
            lastUserInput = "再检查一下边界情况",
        }));
        Frames.Pump();
        Assert.Equal("Anti-Gravity Label Missing", agent.Title);

        // Switching to another conversation (/resume or /new) resets naming and picks up the new conversation's title.
        UpsertSummary("conv-2", "", "登陆的弹窗需要优化一下");
        hub.Publish(Signal("session-start", new
        {
            conversationId = "conv-2",
            transcriptPath = TranscriptOf("conv-2"),
            artifactDirectoryPath = ArtifactsOf("conv-2"),
        }));
        WaitTitle("登陆的弹窗需要优化一下");

        UpsertSummary("conv-2", "Login Dialog Polish", "登陆的弹窗需要优化一下");
        hub.Publish(Signal("stop", new
        {
            conversationId = "conv-2",
            transcriptPath = TranscriptOf("conv-2"),
            artifactDirectoryPath = ArtifactsOf("conv-2"),
        }));
        WaitTitle("Login Dialog Polish");
    }

    [AvaloniaFact, FreshApp]
    public void A_resumed_session_keeps_its_title_across_follow_up_prompts_and_generic_agent_titles()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-resumed-activity-").FullName;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir);
        var agent = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "agy",
            Title = "登陆的弹窗需要优化一下",
            Launch = new Octopus.Core.Agents.AgentLaunchOptions { SessionId = "conv-resumed" },
        };
        projects.AddItem(project, agent);
        var activity = AppHost.Get<IItemActivityService>();
        var hub = AppHost.Get<ISignalHub>();

        // Generic agent title or follow-up prompt in the same resumed session must not overwrite its title.
        activity.ReportTitle(agent.Id, "Antigravity CLI");
        hub.Publish(new AgentSignal("agy", "invocation", agent.Id, "", 0, 0,
            """{"conversationId":"conv-resumed","lastUserInput":"继续"}"""));
        Frames.Pump();
        Assert.Equal("登陆的弹窗需要优化一下", agent.Title);

        // Starting a different session in the same tab replaces the old title and updates the persisted session id.
        hub.Publish(new AgentSignal("agy", "invocation", agent.Id, "", 0, 0,
            """{"conversationId":"conv-new","lastUserInput":"修复标签标题"}"""));
        Frames.Pump();
        Assert.Equal("修复标签标题", agent.Title);
        Assert.Equal("conv-new", agent.Launch?.SessionId);
    }

    [AvaloniaFact, FreshApp]
    public void A_claude_session_stays_working_while_a_dynamic_workflow_is_running()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-workflow-activity-").FullName;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir);
        var active = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Monaco参考设计与代码" };
        var other = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Other" };
        projects.AddItem(project, active);
        projects.AddItem(project, other);
        projects.ActivateItem(other.Id);

        var activity = AppHost.Get<IItemActivityService>();
        var rows = AppHost.Get<ShellViewModel>().Panel.Items;
        var chip = AppHost.Get<Octopus.App.Sidebar.ProjectRailViewModel>().Chips.Single(c => c.Id == project.Id);
        var hub = AppHost.Get<ISignalHub>();
        AgentSignal Signal(string channel, string payload) => new("claude", channel, active.Id, "", 0, 0, payload);

        // Turn starts and terminal title spins while Claude launches a dynamic workflow.
        hub.Publish(Signal("prompt-submit", """{"prompt":"continue workflow"}"""));
        activity.ReportTitle(active.Id, "◐ Monaco参考设计与代码");
        Frames.Pump();
        Assert.Equal(ItemActivity.Working, activity.Of(active.Id));
        Assert.True(rows.Single(r => r.Id == active.Id).IsWorking);
        Assert.True(chip.IsWorking);

        // Main turn pauses waiting for the workflow: Stop carries background_tasks with the running workflow.
        hub.Publish(Signal("stop",
            """{"hook_event_name":"Stop","background_tasks":[{"id":"w12345678","type":"workflow","status":"running","name":"code-editor-remaining-phases","description":"Run remaining phases"}]}"""));
        Frames.Pump();
        Assert.Equal(ItemActivity.Working, activity.Of(active.Id));
        Assert.True(rows.Single(r => r.Id == active.Id).IsWorking);
        Assert.False(rows.Single(r => r.Id == active.Id).IsDone);
        Assert.True(chip.IsWorking);
        Assert.False(chip.IsDone);

        // Once the workflow finishes and the follow-up turn stops with empty background_tasks, the hidden tab marks Done.
        hub.Publish(Signal("stop", """{"hook_event_name":"Stop","background_tasks":[]}"""));
        activity.ReportTitle(active.Id, "✳ Monaco参考设计与代码");
        Frames.Pump();
        Assert.Equal(ItemActivity.Done, activity.Of(active.Id));
        Assert.False(rows.Single(r => r.Id == active.Id).IsWorking);
        Assert.True(rows.Single(r => r.Id == active.Id).IsDone);
        Assert.False(chip.IsWorking);
        Assert.True(chip.IsDone);

        // If the user cancels a running workflow manually (no follow-up Stop), the resting title stops the spinner.
        projects.ActivateItem(active.Id);
        hub.Publish(Signal("prompt-submit", """{"prompt":"run workflow"}"""));
        activity.ReportTitle(active.Id, "◐ Monaco参考设计与代码");
        hub.Publish(Signal("stop",
            """{"hook_event_name":"Stop","background_tasks":[{"id":"w87654321","type":"workflow","status":"running","name":"code-editor-remaining-phases"}]}"""));
        Frames.Pump();
        Assert.Equal(ItemActivity.Working, activity.Of(active.Id));
        activity.ReportTitle(active.Id, "✳ Monaco参考设计与代码");
        Frames.Pump();
        Assert.Equal(ItemActivity.Idle, activity.Of(active.Id));
        Assert.False(rows.Single(r => r.Id == active.Id).IsWorking);

        // Cloud session keeps working while the title still spins, and stops when resting.
        hub.Publish(Signal("prompt-submit", """{"prompt":"cloud workflow"}"""));
        activity.ReportTitle(active.Id, "◐ Monaco参考设计与代码");
        hub.Publish(Signal("stop",
            """{"hook_event_name":"Stop","background_tasks":[{"id":"r12345678","type":"cloud session","status":"running","description":"Cloud dynamic workflow"}]}"""));
        Frames.Pump();
        Assert.Equal(ItemActivity.Working, activity.Of(active.Id));
        activity.ReportTitle(active.Id, "✳ Monaco参考设计与代码");
        hub.Publish(Signal("stop",
            """{"hook_event_name":"Stop","background_tasks":[{"id":"r12345678","type":"cloud session","status":"running","description":"Long running autofix-pr"}]}"""));
        Frames.Pump();
        Assert.Equal(ItemActivity.Idle, activity.Of(active.Id));
    }

    [AvaloniaFact, FreshApp]
    public void Tab_loading_spinner_rotates_smoothly_in_both_tab_strip_and_overflow_dropdown()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-tab-spinner-").FullName;
        var window = new MainWindow { Width = 1000, Height = 700 };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var project = projects.AddProject(dir);
            ProjectItem? working = null;
            for (var i = 0; i < 16; i++)
            {
                var item = new ProjectItem
                {
                    Kind = ProjectItemKind.Agent,
                    AgentId = "claude",
                    Title = i == 0 ? "Bot Group Input Box" : $"Session {i + 1}",
                };
                projects.AddItem(project, item);
                if (i == 0)
                {
                    working = item;
                }
            }
            projects.ActivateItem(working!.Id);
            Frames.Pump();

            var activity = AppHost.Get<IItemActivityService>();
            var layout = window.GetVisualDescendants().OfType<DockLayout>().Single();
            var pane = layout.Workspace.FindPane(working.Id)!;
            var restIcon = pane.Icon;
            Assert.Null(restIcon);

            activity.ReportTitle(working.Id, "⠂ Bot Group Input Box");
            Frames.Pump();

            // Pane icon stays a single constant spinner geometry (no per-frame Icon churn).
            Assert.Same(TabSpinnerMotion.Icon, pane.Icon);
            Assert.NotSame(restIcon, pane.Icon);

            var tabIcon = window.GetVisualDescendants()
                .OfType<ArcGlyph>()
                .First(g => ReferenceEquals(g.Data, TabSpinnerMotion.Icon));
            var tabRotate = Assert.IsType<RotateTransform>(tabIcon.RenderTransform);
            var tabStartAngle = tabRotate.Angle;
            Assert.True(
                Frames.Until(() => Math.Abs(tabRotate.Angle - tabStartAngle) > 5.0),
                $"Expected tab spinner angle to advance from {tabStartAngle}, stayed at {tabRotate.Angle}");
            Assert.Same(TabSpinnerMotion.Icon, pane.Icon);

            // Open the overflow tab dropdown and verify the working tab's MenuEntry icon also spins.
            var overflow = window.GetVisualDescendants()
                .OfType<Control>()
                .First(c => c.Name == "PART_Overflow");
            Assert.True(overflow.IsVisible);
            overflow.RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            Frames.Pump();

            IEnumerable<MenuEntry> FindOpenMenuEntries()
            {
                foreach (var entry in window.GetVisualDescendants().OfType<MenuEntry>())
                {
                    yield return entry;
                }
                foreach (var owned in window.OwnedWindows)
                {
                    foreach (var entry in owned.GetVisualDescendants().OfType<MenuEntry>())
                    {
                        yield return entry;
                    }
                }
            }

            MenuEntry? workingEntry = null;
            Assert.True(
                Frames.Until(() =>
                {
                    workingEntry = FindOpenMenuEntries().FirstOrDefault(e => ReferenceEquals(e.Icon, TabSpinnerMotion.Icon));
                    return workingEntry is not null && workingEntry.GetVisualDescendants().OfType<ArcGlyph>().Any(g => ReferenceEquals(g.Data, TabSpinnerMotion.Icon));
                }),
                "Expected overflow dropdown to show a MenuEntry with the tab spinner icon.");

            var menuIcon = workingEntry!.GetVisualDescendants()
                .OfType<ArcGlyph>()
                .First(g => ReferenceEquals(g.Data, TabSpinnerMotion.Icon));
            var menuRotate = Assert.IsType<RotateTransform>(menuIcon.RenderTransform);
            var menuStartAngle = menuRotate.Angle;
            Assert.True(
                Frames.Until(() => Math.Abs(menuRotate.Angle - menuStartAngle) > 5.0),
                $"Expected overflow dropdown spinner angle to advance from {menuStartAngle}, stayed at {menuRotate.Angle}");

            // Returning to idle restores the rest icon and removes the spin transform.
            activity.ReportTitle(working.Id, "✳ Bot Group Input Box");
            Frames.Pump();
            Assert.Same(restIcon, pane.Icon);
            Assert.Null(tabIcon.RenderTransform);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Gui_agent_activity_ignores_terminal_signals_and_osc_titles_and_marshals_off_ui_thread()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-activity-gui-").FullName;
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var activity = AppHost.Get<IItemActivityService>();
            var signals = AppHost.Get<ISignalHub>();
            var project = projects.AddProject(dir);
            var guiAgent = new ProjectItem
            {
                Kind = ProjectItemKind.Agent,
                AgentId = "claude",
                Title = "Codex Child",
                Surface = Octopus.Core.Agents.AgentSurface.Gui,
            };
            projects.AddItem(project, guiAgent);

            // Terminal OSC title and leaked CLI hook signals must never flip a GUI agent's activity to Working (issue #228).
            activity.ReportTitle(guiAgent.Id, "⠂ Leaked terminal spinner");
            Frames.Pump();
            Assert.Equal(ItemActivity.Idle, activity.Of(guiAgent.Id));
            Assert.Equal("Codex Child", guiAgent.Title);

            signals.Publish(new AgentSignal("claude", "prompt-submit", guiAgent.Id, "", 0, 0, "{}"));
            Frames.Pump();
            Assert.Equal(ItemActivity.Idle, activity.Of(guiAgent.Id));

            // Off-UI-thread ReportStatus calls marshal safely to the UI thread and notify subscribers on the UI thread.
            var notifiedOnUiThread = false;
            activity.Changed += (_, id) =>
            {
                if (id == guiAgent.Id)
                {
                    notifiedOnUiThread = Dispatcher.UIThread.CheckAccess();
                }
            };

            await Task.Run(() => activity.ReportStatus(guiAgent.Id, ItemActivity.Working));
            Assert.True(Frames.Until(() => activity.Of(guiAgent.Id) == ItemActivity.Working));
            Assert.True(notifiedOnUiThread);

            await Task.Run(() => activity.ReportStatus(guiAgent.Id, ItemActivity.Idle));
            Assert.True(Frames.Until(() => activity.Of(guiAgent.Id) is ItemActivity.Idle or ItemActivity.Done));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public void Completion_metadata_is_recorded_independently_of_unread_Done_dot_and_lifecycle_edge_cases()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-activity-completion-").FullName;
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var activity = AppHost.Get<IItemActivityService>();
            var project = projects.AddProject(dir);

            var viewed = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Viewed", Surface = Octopus.Core.Agents.AgentSurface.Gui };
            var background = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Background", Surface = Octopus.Core.Agents.AgentSurface.Gui };
            var errored = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Errored", Surface = Octopus.Core.Agents.AgentSurface.Gui };
            var cancelled = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Cancelled", Surface = Octopus.Core.Agents.AgentSurface.Gui };
            var exited = new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "Exited Shell" };

            projects.AddItem(project, viewed);
            projects.AddItem(project, background);
            projects.AddItem(project, errored);
            projects.AddItem(project, cancelled);
            projects.AddItem(project, exited);
            projects.ActivateItem(viewed.Id);
            Frames.Pump();

            // 1. Viewed tab completing: records LastCompletedAt + Completed EVEN though IsViewed == true, while activity stays Idle (no green dot).
            activity.ReportStatus(viewed.Id, ItemActivity.Working);
            activity.ReportStatus(viewed.Id, ItemActivity.Idle);
            Frames.Pump();
            Assert.Equal(ItemActivity.Idle, activity.Of(viewed.Id));
            Assert.NotNull(viewed.LastCompletedAt);
            Assert.Equal(SessionOutcome.Completed, viewed.LastOutcome);
            Assert.NotNull(viewed.LastActivityAt);

            // 2. Background tab completing from Waiting: sets Done dot + records LastCompletedAt; MarkSeen clears Done dot ONLY.
            activity.ReportStatus(background.Id, ItemActivity.Waiting);
            activity.ReportStatus(background.Id, ItemActivity.Idle);
            Frames.Pump();
            Assert.Equal(ItemActivity.Done, activity.Of(background.Id));
            var completedTs = background.LastCompletedAt;
            Assert.NotNull(completedTs);
            Assert.Equal(SessionOutcome.Completed, background.LastOutcome);

            activity.MarkSeen(background.Id);
            Frames.Pump();
            Assert.Equal(ItemActivity.Idle, activity.Of(background.Id));
            Assert.Equal(completedTs, background.LastCompletedAt);
            Assert.Equal(SessionOutcome.Completed, background.LastOutcome);

            // 3. Transition to Error records LastCompletedAt + SessionOutcome.Error.
            activity.ReportStatus(errored.Id, ItemActivity.Working);
            activity.ReportStatus(errored.Id, ItemActivity.Error);
            Frames.Pump();
            Assert.Equal(ItemActivity.Error, activity.Of(errored.Id));
            Assert.NotNull(errored.LastCompletedAt);
            Assert.Equal(SessionOutcome.Error, errored.LastOutcome);

            // 4. ReportCancelled records SessionOutcome.Cancelled WITHOUT setting LastCompletedAt.
            activity.ReportStatus(cancelled.Id, ItemActivity.Working);
            activity.ReportCancelled(cancelled.Id);
            Frames.Pump();
            Assert.Equal(ItemActivity.Idle, activity.Of(cancelled.Id));
            Assert.Null(cancelled.LastCompletedAt);
            Assert.Equal(SessionOutcome.Cancelled, cancelled.LastOutcome);

            // 5. ReportExit does NOT record completion.
            activity.ReportStatus(exited.Id, ItemActivity.Working);
            activity.ReportExit(exited.Id);
            Frames.Pump();
            Assert.Equal(ItemActivity.Idle, activity.Of(exited.Id));
            Assert.Null(exited.LastCompletedAt);
            Assert.Null(exited.LastOutcome);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }
}
