using System.Text;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Octopus.App.Bots;
using Octopus.App.Bots.Live;
using Octopus.App.Bots.Remote;
using Octopus.App.Common;
using Octopus.App.Files;
using Octopus.App.Localization;
using Octopus.App.Sidebar;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Core.Plugins;
using Octopus.Platform;
using Octopus.Plugins.Themes;
using Octopus.Remote.Protocol;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class Phase7ParityTests
{
    [Fact]
    public async Task Ghost_text_inline_completion_triggers_cycles_accepts_dismisses_and_respects_enabled_flag()
    {
        var ct = TestContext.Current.CancellationToken;
        using var state = new AwFileTabState(AwFileLocation.Of("/repo/Program.cs", "/repo"));
        state.LoadCleanText("var message = ");

        var receivedRequests = new List<AwInlineCompletionRequest>();
        state.InlineCompletionHandler = (req, _) =>
        {
            receivedRequests.Add(req);
            var suggestion = req.CandidateIndex switch
            {
                0 => "\"hello\";",
                1 => "\"world\";",
                _ => "\"fallback\";",
            };
            return Task.FromResult<string?>(suggestion);
        };

        // 1. AutoCompleteEnabled = false blocks scheduled trigger and reports IsGhostCompletionAllowed = false.
        state.AutoCompleteEnabled = false;
        Assert.False(state.IsGhostCompletionAllowed);
        state.ScheduleInlineCompletion(cursorLine: 1, cursorColumn: 15, cursorOffset: state.Text.Length);
        await Task.Delay(30, ct);
        Assert.Empty(receivedRequests);
        Assert.False(state.HasGhostCompletion);

        // 2. Re-enable and trigger candidate 0 directly.
        state.AutoCompleteEnabled = true;
        Assert.True(state.IsGhostCompletionAllowed);

        var first = await state.TriggerInlineCompletionAsync(
            cursorLine: 1,
            cursorColumn: 15,
            cursorOffset: state.Text.Length,
            ct: ct);
        Assert.Equal("\"hello\";", first);
        Assert.True(state.HasGhostCompletion);
        Assert.Equal("\"hello\";", state.GhostCompletionText);
        Assert.Equal(0, state.GhostCompletionCandidateIndex);
        Assert.Equal(1, state.GhostCompletionCandidateCount);
        Assert.Single(receivedRequests);
        Assert.Equal(0, receivedRequests[0].CandidateIndex);

        // 3. Cycle requests candidate 1 with previous candidates passed through.
        var second = await state.CycleGhostCompletionAsync(ct);
        Assert.Equal("\"world\";", second);
        Assert.Equal(1, state.GhostCompletionCandidateIndex);
        Assert.Equal(2, state.GhostCompletionCandidateCount);
        Assert.Equal(2, receivedRequests.Count);
        Assert.Equal(1, receivedRequests[1].CandidateIndex);
        Assert.NotNull(receivedRequests[1].PreviousCandidates);
        Assert.Contains("\"hello\";", receivedRequests[1].PreviousCandidates!);

        // 4. Dismiss clears visual state cleanly.
        state.DismissGhostCompletion();
        Assert.False(state.HasGhostCompletion);
        Assert.Null(state.GhostCompletionText);

        // 5. Trigger again and accept inserts text at the cursor anchor and clears ghost state.
        var fresh = await state.TriggerInlineCompletionAsync(
            cursorLine: 1,
            cursorColumn: 15,
            cursorOffset: state.Text.Length,
            ct: ct);
        Assert.Equal("\"hello\";", fresh);
        Assert.True(state.AcceptGhostCompletion());
        Assert.Equal("var message = \"hello\";", state.Text);
        Assert.False(state.HasGhostCompletion);
        Assert.Null(state.GhostCompletionText);
    }

    [Fact]
    public async Task Current_file_editor_chat_streams_turns_renders_panel_and_inserts_into_editor()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        using var state = new AwFileTabState(AwFileLocation.Of("/repo/Calculator.cs", "/repo"));
        state.LoadCleanText("public static int Add(int a, int b) => a + b;\n");

        var streamedDeltas = new List<string>();
        AwEditorChatRequest? capturedRequest = null;
        state.EditorChatHandler = (request, token) =>
        {
            capturedRequest = request;
            string[] chunks = ["Use this helper:\n\n```csharp\n", "public static int Sub(int a, int b) => a - b;\n", "```"];
            var sb = new StringBuilder();
            foreach (var chunk in chunks)
            {
                token.ThrowIfCancellationRequested();
                streamedDeltas.Add(chunk);
                sb.Append(chunk);
                request.OnStreamChunk?.Invoke(chunk);
            }

            return Task.FromResult(sb.ToString());
        };

        Assert.False(state.IsEditorChatOpen);
        state.ToggleEditorChat();
        Assert.True(state.IsEditorChatOpen);

        var copiedTexts = new List<string>();
        var fileView = new AwFileTabView
        {
            State = state,
            OnCopyText = text => copiedTexts.Add(text),
        };

        using var mounted = session.MountNode(fileView, new Size(1180, 760));
        session.PumpFrames(2);

        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "editor-chat-header"));

        state.EditorChatInput = "Add a Sub method";
        var submitted = await state.SubmitEditorChatAsync(ct);
        session.PumpFrames(3);

        Assert.True(submitted);
        Assert.NotNull(capturedRequest);
        Assert.Equal("Add a Sub method", capturedRequest!.UserMessage);
        Assert.Equal(3, streamedDeltas.Count);
        Assert.Equal(2, state.EditorChatTurns.Count);
        Assert.Equal("user", state.EditorChatTurns[0].Role);
        Assert.Equal("Add a Sub method", state.EditorChatTurns[0].Content);
        Assert.Equal("assistant", state.EditorChatTurns[1].Role);
        Assert.False(state.EditorChatTurns[1].IsStreaming);
        Assert.Contains("public static int Sub(int a, int b) => a - b;", state.EditorChatTurns[1].Content, StringComparison.Ordinal);

        // Verify copy & insert-into-editor controls inside AwEditorChatPanel mounted inside AwFileTabView.
        var actionsBar = FindBySlot(mounted.Root.RootElement, "editor-chat-turn-actions");
        Assert.NotNull(actionsBar);
        Assert.True(actionsBar!.Children.Count >= 2);
        var copyBtn = FindBySlot(actionsBar, "editor-chat-copy") ?? actionsBar.Children[0];
        var insertBtn = FindBySlot(actionsBar, "editor-chat-insert") ?? actionsBar.Children[1];

        ClickElement(mounted, copyBtn);
        session.PumpFrames(2);
        Assert.Single(copiedTexts);
        Assert.Contains("public static int Sub(int a, int b) => a - b;", copiedTexts[0], StringComparison.Ordinal);

        ClickElement(mounted, insertBtn);
        session.PumpFrames(2);
        Assert.Contains("public static int Sub(int a, int b) => a - b;", state.Text, StringComparison.Ordinal);

        // ClearEditorChat clears turns and any error state.
        state.ClearEditorChat();
        session.PumpFrames(2);
        Assert.Empty(state.EditorChatTurns);
        Assert.False(state.HasEditorChatTurns);
        Assert.Null(state.EditorChatError);
    }

    [Fact]
    public async Task Pr_review_submitter_maps_verdicts_builds_args_formats_body_and_surfaces_errors()
    {
        var ct = TestContext.Current.CancellationToken;

        Assert.Equal("--approve", AwPrReviewSubmitter.MapVerdictFlag(AwPrReviewVerdict.Approve));
        Assert.Equal("--request-changes", AwPrReviewSubmitter.MapVerdictFlag(AwPrReviewVerdict.RequestChanges));
        Assert.Equal("--comment", AwPrReviewSubmitter.MapVerdictFlag(AwPrReviewVerdict.Comment));

        var argsWithPr = AwPrReviewSubmitter.BuildReviewArguments(
            AwPrReviewVerdict.Approve,
            "Looks great!",
            pullRequestNumber: 42);
        Assert.Equal(["pr", "review", "42", "--approve", "--body", "Looks great!"], argsWithPr);

        var argsWithBodyFile = AwPrReviewSubmitter.BuildReviewArguments(
            AwPrReviewVerdict.RequestChanges,
            formattedBody: "ignored",
            pullRequestNumber: null,
            bodyFilePath: "/tmp/review.md");
        Assert.Equal(["pr", "review", "--request-changes", "--body-file", "/tmp/review.md"], argsWithBodyFile);

        AwPrReviewComment[] mixedComments =
        [
            new("c1", "alice", "src/Foo.cs", "Already posted", IsPending: false, LineNumber: 12),
            new("c2", "bob", "src/Bar.cs", "Please check nullability", IsPending: true, LineNumber: 28),
        ];
        var formatted = AwPrReviewSubmitter.FormatReviewBody("Needs one fix", mixedComments);
        Assert.Contains("Needs one fix", formatted, StringComparison.Ordinal);
        Assert.Contains("### Review Comments", formatted, StringComparison.Ordinal);
        Assert.Contains("src/Bar.cs:L28", formatted, StringComparison.Ordinal);
        Assert.Contains("Please check nullability", formatted, StringComparison.Ordinal);
        Assert.DoesNotContain("Already posted", formatted, StringComparison.Ordinal);

        string? capturedFileName = null;
        string[]? capturedArgs = null;
        string? capturedWorkDir = null;

        var successHandler = AwPrReviewSubmitter.CreateHandler(
            repoRoot: "/repo/demo",
            pullRequestNumber: 108,
            processRunner: (fileName, args, workDir, _) =>
            {
                capturedFileName = fileName;
                capturedArgs = args;
                capturedWorkDir = workDir;
                return Task.FromResult((0, "Review submitted", string.Empty));
            });

        await successHandler(AwPrReviewVerdict.RequestChanges, "Needs fix", mixedComments, ct);

        Assert.Equal("gh", capturedFileName);
        Assert.Equal("/repo/demo", capturedWorkDir);
        Assert.NotNull(capturedArgs);
        Assert.Equal("pr", capturedArgs![0]);
        Assert.Equal("review", capturedArgs[1]);
        Assert.Equal("108", capturedArgs[2]);
        Assert.Equal("--request-changes", capturedArgs[3]);
        Assert.Equal("--body", capturedArgs[4]);
        Assert.Contains("Please check nullability", capturedArgs[5], StringComparison.Ordinal);

        var failingHandler = AwPrReviewSubmitter.CreateHandler(
            repoRoot: "/repo/demo",
            pullRequestNumber: 108,
            processRunner: (_, _, _, _) => Task.FromResult((1, string.Empty, "gh: pull request not found")));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => failingHandler(AwPrReviewVerdict.Comment, "Hello", [], ct));
        Assert.Contains("pull request not found", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Quote_chips_add_remove_clear_format_and_render_in_composer_view()
    {
        using var session = AwTestApp.Fresh();
        var state = new AwComposerState();

        var q1 = state.AddQuote("assistant", "Line one\nLine two", messageId: "m-1");
        var q2 = state.AddQuote("user", "Follow up detail", messageId: "m-2");
        Assert.NotNull(q1);
        Assert.NotNull(q2);
        Assert.True(state.HasQuotes);
        Assert.True(state.HasMultipleQuotes);
        Assert.Equal(2, state.Quotes.Count);

        var formatted = state.FormatQuotedPrompt("Explain this");
        Assert.Contains("> Line one", formatted, StringComparison.Ordinal);
        Assert.Contains("> Line two", formatted, StringComparison.Ordinal);
        Assert.Contains("> Follow up detail", formatted, StringComparison.Ordinal);
        Assert.Contains("Explain this", formatted, StringComparison.Ordinal);

        AwComposerSendPayload? submittedPayload = null;
        var view = new AwAgentComposerView
        {
            State = state,
            OnSend = payload => submittedPayload = payload,
        };

        using var mounted = session.MountNode(view, new Size(760, 260));
        session.PumpFrames(2);

        var chips = FindAllBySlot(mounted.Root.RootElement, "composer-quote-chip");
        Assert.Equal(2, chips.Count);

        // Remove the first quote chip and verify UI updates.
        Assert.True(state.RemoveQuote(q1!.Id));
        session.PumpFrames(2);
        chips = FindAllBySlot(mounted.Root.RootElement, "composer-quote-chip");
        Assert.Single(chips);

        // Submit through the composer send button: formatted blockquote text is delivered and quotes are cleared.
        state.InputText = "Please fix";
        session.PumpFrames(2);
        var sendBtn = FindBySlot(mounted.Root.RootElement, "composer-send-btn");
        Assert.NotNull(sendBtn);
        ClickElement(mounted, sendBtn!);
        session.PumpFrames(2);

        Assert.NotNull(submittedPayload);
        Assert.Contains("> Follow up detail", submittedPayload!.Text, StringComparison.Ordinal);
        Assert.Contains("Please fix", submittedPayload.Text, StringComparison.Ordinal);
        Assert.False(state.HasQuotes);
        Assert.Empty(state.Quotes);
        Assert.Empty(FindAllBySlot(mounted.Root.RootElement, "composer-quote-chip"));

        // ClearQuotes clears multiple queued quotes cleanly.
        _ = state.AddQuote("assistant", "Snippet A");
        _ = state.AddQuote("assistant", "Snippet B");
        Assert.Equal(2, state.Quotes.Count);
        state.ClearQuotes();
        Assert.Empty(state.Quotes);
        Assert.False(state.HasQuotes);
    }

    [Fact]
    public async Task BotScheduleMcpServer_injection_builds_config_and_deduplicates_mcp_servers()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        Directory.CreateDirectory(session.Paths.DataDirectory);
        Directory.CreateDirectory(session.Paths.Home);

        var catalog = new AgentCatalog(session.Paths);
        var scanner = new StubAgentScanner();
        var pathComparer = new PathComparer(ignoreCase: OperatingSystem.IsMacOS() || OperatingSystem.IsWindows());
        var sidebar = new AwSidebarState();

        using var botStore = new JsonBotStore(session.Paths);
        var home = new BotHomeManager(new BotRootOptions(session.Paths.Home));
        var botService = new BotService(botStore, catalog, scanner, session.Settings, pathComparer, home);
        using var scheduler = new BotScheduler(botService, static () => null, TimeProvider.System);
        using var botMcp = new BotScheduleMcpServer(botService, scheduler);
        using var bridge = new AwBotRuntimeBridge(
            botService,
            botStore,
            groups: null,
            sidebarState: sidebar,
            dispatcher: session.PlatformServices.Dispatcher,
            timeProvider: TimeProvider.System,
            scheduler: scheduler,
            botScheduleMcp: botMcp);

        bridge.Load();
        var bot = bridge.CreateBot(new NewBotRequest(
            Name: "Schedule Bot",
            AgentId: "claude",
            Color: "#5B5BD6",
            TemplateId: "blank",
            Soul: "Manages schedules.",
            HostDeviceKey: "local"));
        var chatId = bot.HomeChatId ?? bot.Chats[0].Id;

        var extraServers = bridge.BuildBotExtraMcpServers(bot.Id, chatId);
        Assert.Single(extraServers);
        Assert.Equal(BotScheduleMcpServer.ServerName, extraServers[0].Name);
        Assert.False(string.IsNullOrWhiteSpace(extraServers[0].Url));

        // Verify AwAcpSessionController merges McpServerResolver + ExtraMcpServersProvider + BotScheduleMcp
        // without duplicating server names (e.g. octopus-bot appears exactly once).
        var transportFactory = new RecordingAgentTransportFactory();
        var tabState = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude",
            WorkingDirectory = home.GetHomePath(bot),
        };

        await using var controller = new AwAcpSessionController(
            tabState,
            transportFactory,
            catalog: catalog,
            settings: session.Settings,
            dispatcher: session.PlatformServices.Dispatcher,
            itemId: chatId,
            botScheduleMcp: botMcp)
        {
            McpServerResolver = (_, _) =>
            [
                new AcpMcpServerConfig { Name = "shared-tools", Transport = "http", Url = "http://127.0.0.1:9999/mcp", Enabled = true },
            ],
            ExtraMcpServersProvider = () => bridge.BuildBotExtraMcpServers(bot.Id, chatId),
        };

        _ = await controller.EnsureStartedAsync(cancellationToken: ct);

        var startRequest = Assert.Single(transportFactory.StartRequests);
        Assert.NotNull(startRequest.McpServers);
        var serverNames = startRequest.McpServers!.Select(static s => s.Name).ToList();
        Assert.Contains("shared-tools", serverNames, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(1, serverNames.Count(static n => string.Equals(n, BotScheduleMcpServer.ServerName, StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public async Task Live_remote_bot_conversation_renders_real_timeline_without_fake_echo_and_surfaces_errors()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var remoteBot = new BotDefinition
        {
            Id = "bot-remote-live",
            Name = "Cloud Reviewer",
            Slug = "cloud-reviewer",
            AgentId = "claude",
            HostDeviceKey = "remote:gpu-node-01",
            Chats =
            [
                new BotChat
                {
                    Id = "chat-remote-1",
                    Kind = BotChatKind.Home,
                    Title = "Home",
                    Status = BotChatStatus.Idle,
                    IsOpen = true,
                },
            ],
            HomeChatId = "chat-remote-1",
            ActiveChatId = "chat-remote-1",
        };

        var sentPrompts = new List<string>();
        var failNextSend = false;

        var view = new AwRemoteBotConversationView
        {
            Bot = remoteBot,
            RemoteHostId = "gpu-node-01",
            RemoteItemId = "chat-remote-1",
            BotName = remoteBot.Name,
            HostName = "GPU Node 01",
            MarkdownServices = AwMarkdownServicesFactory.Shared,
            OnSendPromptAsync = (prompt, _) =>
            {
                if (failNextSend)
                {
                    throw new InvalidOperationException("Remote host disconnected");
                }

                sentPrompts.Add(prompt);
                return Task.CompletedTask;
            },
        };

        using var mounted = session.MountNode(view, new Size(920, 680));
        session.PumpFrames(2);

        // 1. Apply initial snapshot from remote host.
        view.ApplySnapshot(new AcpSnapshotMessage
        {
            ItemId = "chat-remote-1",
            Sequence = 1,
            State = AcpStates.Ready,
            AgentName = "Cloud Reviewer",
            Entries =
            [
                new AcpEntryMessage
                {
                    Id = "e-1",
                    Kind = AcpEntryKinds.User,
                    Text = "Check build status",
                },
                new AcpEntryMessage
                {
                    Id = "e-2",
                    Kind = AcpEntryKinds.Assistant,
                    Text = "Build is green on gpu-node-01.",
                    IsStreaming = false,
                },
            ],
        });
        session.PumpFrames(3);

        Assert.True(view.IsConnected);
        Assert.Equal(2, view.SessionState.Messages.Count);
        Assert.Equal(AwTimelineItemKind.User, view.SessionState.Messages[0].Kind);
        Assert.Equal("Check build status", view.SessionState.Messages[0].MarkdownText);
        Assert.Equal(AwTimelineItemKind.Assistant, view.SessionState.Messages[1].Kind);
        Assert.Equal("Build is green on gpu-node-01.", view.SessionState.Messages[1].MarkdownText);
        var renderedText = CollectAllText(mounted.Root.RootElement);
        Assert.Contains("Check build status", renderedText, StringComparison.Ordinal);
        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "remote-bot-timeline"));
        Assert.Null(FindBySlot(mounted.Root.RootElement, "remote-bot-conversation-empty"));

        // 2. SendPromptAsync forwards to callback and does NOT fabricate a fake assistant echo.
        var countBeforeSend = view.SessionState.Messages.Count;
        await view.SendPromptAsync("Run smoke tests", ct);
        session.PumpFrames(2);

        Assert.Single(sentPrompts);
        Assert.Equal("Run smoke tests", sentPrompts[0]);
        Assert.Equal(countBeforeSend, view.SessionState.Messages.Count);

        // 3. Real update arriving from remote host appends live assistant entry & status.
        view.ApplyUpdate(new AcpUpdateMessage
        {
            ItemId = "chat-remote-1",
            Sequence = 2,
            State = AcpStates.Working,
            StatusDetail = "Running smoke tests…",
            Upserts =
            [
                new AcpEntryMessage
                {
                    Id = "e-3",
                    Kind = AcpEntryKinds.Assistant,
                    Text = "All 42 smoke tests passed.",
                    IsStreaming = false,
                },
            ],
        });
        session.PumpFrames(3);

        Assert.True(view.IsWorking);
        Assert.Equal(3, view.SessionState.Messages.Count);
        Assert.Equal("All 42 smoke tests passed.", view.SessionState.Messages[2].MarkdownText);
        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "remote-bot-status"));

        // 4. Errors thrown during send surface cleanly in ErrorBanner.
        failNextSend = true;
        await view.SendPromptAsync("Trigger failure", ct);
        session.PumpFrames(2);

        Assert.Equal("Remote host disconnected", view.ErrorBanner);
        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "remote-bot-error-banner"));
    }

    [Fact]
    public void Desktop_tray_status_header_and_window_glass_mapping_reflect_runtime_state()
    {
        using var session = AwTestApp.Fresh();

        var previousLang = AppLangResources.CurrentLanguage;
        try
        {
            AppLangResources.TrySetLanguage("en-US");

            var idle = OctopusAwApplication.FormatTrayStatus(workingCount: 0, waitingCount: 0);
            Assert.Equal("Octopus · Ready", idle.StatusHeader);
            Assert.Equal("Octopus", idle.ToolTip);

            var working = OctopusAwApplication.FormatTrayStatus(workingCount: 2, waitingCount: 0);
            Assert.Contains("2 active", working.StatusHeader, StringComparison.Ordinal);
            Assert.Equal(working.StatusHeader, working.ToolTip);

            var waiting = OctopusAwApplication.FormatTrayStatus(workingCount: 1, waitingCount: 3);
            Assert.Contains("3", waiting.StatusHeader, StringComparison.Ordinal);
            Assert.Contains("1 running", waiting.StatusHeader, StringComparison.Ordinal);

            // Verify MapWindowGlass maps backdrop/material and honors ReduceTransparency.
            var liquidGlass = new GlassEffect(GlassBackdropKind.Vibrancy, GlassMaterialKind.Liquid);
            var normal = OctopusAwApplication.MapWindowGlass(liquidGlass, PlatformAccessibilityState.Default);
            Assert.Equal(WindowBackdrop.Vibrancy, normal.Backdrop);
            Assert.Equal(WindowGlassMaterial.Liquid, normal.Material);

            var reduced = OctopusAwApplication.MapWindowGlass(
                liquidGlass,
                new PlatformAccessibilityState(ReduceTransparency: true, ReduceMotion: true));
            Assert.Equal(WindowBackdrop.None, reduced.Backdrop);
            Assert.Equal(WindowGlassMaterial.None, reduced.Material);

            // Verify desktop application attaches dynamic tray menu + applies glass cleanly.
            var exitCode = session.RunDesktop(ctx =>
            {
                var fakeGlass = new FakeWindowGlass(new PlatformAccessibilityState(ReduceTransparency: false, ReduceMotion: true));
                ctx.Application.WindowGlassOverride = fakeGlass;

                Assert.True(ctx.Application.AttachTray(ctx.Lifetime));
                var trayIcon = ctx.Application.PlatformServices!.Tray.CurrentIcon;
                Assert.NotNull(trayIcon);
                Assert.NotNull(trayIcon!.Menu);
                Assert.NotEmpty(trayIcon.Menu!.Items);
                Assert.False(trayIcon.Menu.Items[0].IsEnabled);
                Assert.Equal("Octopus · Ready", trayIcon.Menu.Items[0].Text);

                var glassTheme = new ComposedTheme(
                    Appearance: ThemeAppearance.Dark,
                    Accent: null,
                    Corners: 8,
                    Density: ThemeDensity.Comfortable,
                    FontScale: 1.0,
                    Colors: new Dictionary<string, string>(),
                    Controls: new Dictionary<string, IReadOnlyDictionary<string, string>>(),
                    Terminal: null,
                    Syntax: new Dictionary<string, string>(),
                    App: new Dictionary<string, string>(),
                    UiFont: null,
                    MonoFont: null,
                    Problems: [],
                    Effects: new ThemeEffects(Glass: new GlassEffect(GlassBackdropKind.Vibrancy, GlassMaterialKind.Sidebar)));
                ctx.Application.ThemeService!.SetPluginComposedThemes(glassTheme, glassTheme);
                ctx.Application.ApplyWindowGlass();

                Assert.Equal(WindowBackdrop.Vibrancy, ctx.Lifetime.MainWindow!.Backdrop);
                Assert.True(ctx.Application.ThemeService.WindowGlassRuntime.ReduceMotion);
            });

            Assert.Equal(0, exitCode);
        }
        finally
        {
            AppLangResources.TrySetLanguage(previousLang);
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
            if (FindBySlot(child, slot) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static List<Element> FindAllBySlot(Element root, string slot)
    {
        var results = new List<Element>();
        CollectBySlot(root, slot, results);
        return results;
    }

    private static void CollectBySlot(Element node, string slot, List<Element> results)
    {
        if (string.Equals(node.GetAttribute("data-slot"), slot, StringComparison.Ordinal))
        {
            results.Add(node);
        }

        foreach (var child in node.Children)
        {
            CollectBySlot(child, slot, results);
        }
    }

    private static string CollectAllText(Element root)
    {
        var sb = new StringBuilder();
        CollectTextCore(root, sb);
        return sb.ToString();
    }

    private static void CollectTextCore(Element node, StringBuilder sb)
    {
        if (!string.IsNullOrWhiteSpace(node.TextContent))
        {
            sb.Append(node.TextContent).Append('\n');
        }

        foreach (var child in node.Children)
        {
            CollectTextCore(child, sb);
        }
    }

    private static void ClickElement(AwMountedNodeHandle handle, Element element)
    {
        var rect = element.GetBoundingRect();
        var center = new Point(rect.X + (rect.Width * 0.5f), rect.Y + (rect.Height * 0.5f));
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

    private sealed class FakeWindowGlass(PlatformAccessibilityState accessibility) : IWindowGlass
    {
        public List<(IntPtr Handle, WindowGlassMaterial Material, bool Dark)> Calls { get; } = [];

        public PlatformAccessibilityState GetAccessibilityState() => accessibility;

        public void Apply(IntPtr nativeWindowHandle, WindowGlassMaterial material, bool dark) =>
            Calls.Add((nativeWindowHandle, material, dark));
    }

    private sealed class RecordingAgentTransportFactory : IAwAgentTransportFactory
    {
        public List<AwAgentTransportStartRequest> StartRequests { get; } = [];

        public IAwAgentTransport Create(string agentId) => new RecordingAgentTransport(StartRequests);
    }

    private sealed class RecordingAgentTransport(List<AwAgentTransportStartRequest> startRequests) : IAwAgentTransport
    {
        public event Action<AcpRuntimeEvent>? EventReceived
        {
            add { }
            remove { }
        }

        public bool IsConnected { get; private set; }

        public string? SessionId { get; private set; }

        public int ProtocolVersion => 1;

        public string SourceLabel => "Test";

        public AcpSessionModeState? Modes => null;

        public AcpSessionModelState? Models => null;

        public IReadOnlyList<AcpSessionConfigOption> ConfigOptions => [];

        public IReadOnlyList<AcpAvailableCommand> AvailableCommands => [];

        public Task<AcpSessionStartResult> StartAsync(
            AwAgentTransportStartRequest request,
            AcpSessionCallbacks callbacks,
            CancellationToken cancellationToken = default)
        {
            startRequests.Add(request);
            IsConnected = true;
            SessionId = "test-session-1";
            return Task.FromResult(new AcpSessionStartResult
            {
                SessionId = SessionId,
            });
        }

        public Task<AcpPromptResult> PromptAsync(
            string text,
            IReadOnlyList<AcpPromptAttachment>? attachments = null,
            Action? onPromptWritten = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });

        public Task CancelAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetModeAsync(string modeId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetModelAsync(string modelId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public ValueTask DisposeAsync()
        {
            IsConnected = false;
            return ValueTask.CompletedTask;
        }
    }
}
