using System.Text;
using AwAUI.Platform;
using AwAUI.UI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.Agents;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Octopus.App.Bots;
using Octopus.App.Bots.Groups;
using Octopus.App.Bots.Live;
using Octopus.App.Collab;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Explorer;
using Octopus.App.Files;
using Octopus.App.Platform;
using Octopus.App.Remote;
using Octopus.App.RunConfigs;
using Octopus.App.Runtime;
using Octopus.App.Shell;
using Octopus.App.Sidebar;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Mcp;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Plugins.Customizations;
using Octopus.Plugins.Security;
using Octopus.Plugins.Skills;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// Headless, deterministic Phase 1–5 audit parity regression tests verifying platform attachment, deferred dock
/// hydration and warm-view LRU eviction, lazy remote host activation, keyboard shortcut overrides, toast capping,
/// edit-and-resend timeline rewind, queued prompt draining, atomic BOM/CRLF file saves, 3-way merge conflict
/// resolution and exact LCS diff stats, Explorer search exclude globs and replace undo, run-config cwd traversal
/// guards, BotShareCodec roundtrip, SKILL.md frontmatter roundtrip, and Phase 5B Collab/MCP wiring.
/// </summary>
public sealed class AuditParityRegressionTests
{
    // ---------------------------------------------------------------- Phase 1

    [Fact]
    public void AwPlatformServices_Attach_dynamically_binds_dispatcher_and_fires_PlatformAttached()
    {
        using var session = AwTestApp.Fresh();
        using var services = new AwPlatformServices(platform: null);

        Assert.Null(services.Platform);
        Assert.False(services.Dispatcher.IsAttached);

        var attachedCount = 0;
        services.PlatformAttached += () => attachedCount++;

        services.Attach(session.Platform);

        Assert.Same(session.Platform, services.Platform);
        Assert.True(services.Dispatcher.IsAttached);
        Assert.Equal(1, attachedCount);

        // Re-attaching the same backend instance must not fire duplicate notifications.
        services.Attach(session.Platform);
        Assert.Equal(1, attachedCount);

        var postedRan = false;
        services.Dispatcher.Post(() => postedRan = true);
        session.PumpFrames(2);
        Assert.True(postedRan);
    }

    [Fact]
    public void AwProjectDockController_defers_non_visible_tabs_persists_layout_and_evicts_hidden_warm_views()
    {
        var item1 = new ProjectItem
        {
            Id = "agent-1",
            Kind = ProjectItemKind.Agent,
            Title = "Agent One",
            AgentId = "claude",
            TabClosed = false,
        };
        var item2 = new ProjectItem
        {
            Id = "agent-2",
            Kind = ProjectItemKind.Agent,
            Title = "Agent Two",
            AgentId = "codex",
            TabClosed = false,
        };
        var item3 = new ProjectItem
        {
            Id = "agent-3",
            Kind = ProjectItemKind.Agent,
            Title = "Agent Three",
            AgentId = "gemini",
            TabClosed = false,
        };

        var project = new Project
        {
            Id = "proj-dock-audit",
            Name = "Dock Audit",
            Path = Path.Combine(Path.GetTempPath(), "octopus-dock-audit"),
            ActiveItemId = item1.Id,
            Items = [item1, item2, item3],
        };

        var createdIds = new List<string>();
        var registry = new AwTabContentRegistry((_, item) =>
        {
            createdIds.Add(item.Id);
            return new AwTabContentHandle(item.Id, item.Kind, new Div { Children = [new Text(item.Title)] });
        });

        var warmDocking = new AwWarmAgentDocking(maxWarmHiddenViews: 1);
        var evictedIds = new List<string>();
        warmDocking.ViewEvicted += (_, evictedId) => evictedIds.Add(evictedId);

        var savedLayouts = new List<string?>();
        using var dock = new AwProjectDockController(
            project,
            registry,
            warmDocking: warmDocking,
            onLayoutSaved: layout => savedLayouts.Add(layout));

        // Only the active visible tab is hydrated initially; hidden siblings stay deferred.
        Assert.Equal(item1.Id, dock.ActivePane?.Id);
        Assert.False(dock.IsPaneDeferred(item1.Id));
        Assert.True(dock.IsPaneDeferred(item2.Id));
        Assert.True(dock.IsPaneDeferred(item3.Id));
        Assert.Equal(2, dock.DeferredPaneCount);
        Assert.Single(createdIds);
        Assert.Equal(item1.Id, createdIds[0]);

        // Activating tab 2 hydrates it, moves tab 1 to the hidden warm cache (capacity 1), and persists layout.
        Assert.True(dock.ActivateTab(item2.Id));
        Assert.False(dock.IsPaneDeferred(item2.Id));
        Assert.True(dock.IsPaneDeferred(item3.Id));
        Assert.True(warmDocking.Contains(item1.Id));
        Assert.Equal(1, warmDocking.HiddenCount);
        Assert.NotEmpty(savedLayouts);

        // Activating tab 3 hydrates it and evicts the LRU hidden warm view (tab 1) back to deferred state because maxWarmHiddenViews == 1.
        Assert.True(dock.ActivateTab(item3.Id));
        Assert.Equal(1, dock.DeferredPaneCount);
        Assert.True(dock.IsPaneDeferred(item1.Id));
        Assert.False(dock.IsPaneDeferred(item3.Id));
        Assert.Contains(item1.Id, evictedIds);
        Assert.False(warmDocking.Contains(item1.Id));
        Assert.True(warmDocking.Contains(item2.Id));

        var serializedLayout = dock.SaveLayout();
        Assert.Contains(item1.Id, serializedLayout, StringComparison.Ordinal);
        Assert.Contains(item2.Id, serializedLayout, StringComparison.Ordinal);
        Assert.Contains(item3.Id, serializedLayout, StringComparison.Ordinal);
    }

    [Fact]
    public void AwRemoteHostBridge_lazy_host_runtime_stays_uninitialized_when_hosting_disabled()
    {
        using var session = AwTestApp.Fresh();
        session.Settings.Update(static s =>
        {
            s.Remote.LanEnabled = false;
            s.Remote.RelayHostEnabled = false;
        });

        var secrets = new FileSecretStore(session.Paths);
        var identityProvider = new RemoteIdentityProvider(session.Paths, secrets);
        var factoryInvoked = false;
        var lazyHost = new Lazy<RemoteHostRuntime>(() =>
        {
            factoryInvoked = true;
            throw new InvalidOperationException("RemoteHostRuntime must remain lazy when hosting is disabled.");
        });

        using var bridge = new AwRemoteHostBridge(
            lazyHost,
            identityProvider,
            session.Settings,
            dispatcher: session.PlatformServices.Dispatcher);

        Assert.False(bridge.IsHostRuntimeInitialized);
        Assert.False(factoryInvoked);
        Assert.False(lazyHost.IsValueCreated);
        Assert.Null(bridge.HostRuntime);
        Assert.False(bridge.IsHostRuntimeInitialized);
    }

    [Fact]
    public void AwShellKeyboardDispatcher_honors_ShortcutOverrides_and_resolves_Tab_and_NewDefaultAgent_commands()
    {
        // Default macOS bindings for Tab1..Tab9 and NewDefaultAgent (Cmd+N / Cmd+Alt+T).
        Assert.Equal(
            AwShellShortcutCommand.NewDefaultAgent,
            AwShellKeyboardDispatcher.ResolveCommand(PhysicalKey.KeyN, "n", KeyModifiers.Meta, useMacConventions: true));
        Assert.Equal(
            AwShellShortcutCommand.NewDefaultAgent,
            AwShellKeyboardDispatcher.ResolveCommand(PhysicalKey.KeyT, "t", KeyModifiers.Meta | KeyModifiers.Alt, useMacConventions: true));
        Assert.Equal(
            AwShellShortcutCommand.Tab3,
            AwShellKeyboardDispatcher.ResolveCommand(PhysicalKey.Digit3, "3", KeyModifiers.Meta, useMacConventions: true));

        // ShortcutOverrides rebinds commands and suppresses their superseded defaults.
        var overrides = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["quickJump"] = "Cmd+K",
            ["newDefaultAgent"] = "Cmd+Shift+N",
            ["tab2"] = "Cmd+Alt+2",
        };

        Assert.Equal(
            AwShellShortcutCommand.None,
            AwShellKeyboardDispatcher.ResolveCommand(PhysicalKey.KeyP, "p", KeyModifiers.Meta, overrides, useMacConventions: true));
        Assert.Equal(
            AwShellShortcutCommand.OpenQuickJump,
            AwShellKeyboardDispatcher.ResolveCommand(PhysicalKey.KeyK, "k", KeyModifiers.Meta, overrides, useMacConventions: true));
        Assert.Equal(
            AwShellShortcutCommand.NewDefaultAgent,
            AwShellKeyboardDispatcher.ResolveCommand(
                PhysicalKey.KeyN,
                "n",
                KeyModifiers.Meta | KeyModifiers.Shift,
                overrides,
                useMacConventions: true));
        Assert.Equal(
            AwShellShortcutCommand.Tab2,
            AwShellKeyboardDispatcher.ResolveCommand(
                PhysicalKey.Digit2,
                "2",
                KeyModifiers.Meta | KeyModifiers.Alt,
                overrides,
                useMacConventions: true));

        var selectedTabIndex = 0;
        var defaultAgentCount = 0;
        var actions = new AwShellShortcutActions
        {
            SelectTab = idx => selectedTabIndex = idx,
            NewDefaultAgent = () => defaultAgentCount++,
        };

        Assert.True(AwShellKeyboardDispatcher.Execute(AwShellShortcutCommand.Tab3, actions));
        Assert.Equal(3, selectedTabIndex);
        Assert.True(AwShellKeyboardDispatcher.Execute(AwShellShortcutCommand.NewDefaultAgent, actions));
        Assert.Equal(1, defaultAgentCount);
    }

    [Fact]
    public void AwToastService_enqueues_caps_at_five_and_dismisses()
    {
        using var service = new AwToastService();

        for (var i = 1; i <= 7; i++)
        {
            _ = service.Show(
                message: $"Toast message {i}",
                title: $"Title {i}",
                severity: AwToastSeverity.Info,
                autoDismissMs: 0,
                id: $"toast-{i}");
        }

        Assert.Equal(AwToastService.MaxVisibleToasts, service.Count);
        Assert.Equal(5, service.Items.Count);
        Assert.DoesNotContain(service.Items, static t => t.Id == "toast-1");
        Assert.DoesNotContain(service.Items, static t => t.Id == "toast-2");
        Assert.Contains(service.Items, static t => t.Id == "toast-7");

        Assert.True(service.Dismiss("toast-5"));
        Assert.Equal(4, service.Count);
        Assert.False(service.Dismiss("toast-5"));

        service.Clear();
        Assert.Empty(service.Items);
    }

    // ---------------------------------------------------------------- Phase 2

    [Fact]
    public void AwAgentGuiTabState_BeginEditUserTurn_saves_and_restores_draft_and_CancelEditTurn_clears_state()
    {
        var state = new AwAgentGuiTabState();
        var userItem = new AwTimelineMessageItem
        {
            Id = "user-msg-1",
            Kind = AwTimelineItemKind.User,
            Text = "Initial sent prompt",
        };
        state.Messages.Add(userItem);
        state.Composer.InputText = "Unsent composer draft";

        state.BeginEditUserTurn(userItem.Id, userItem.VisibleUserText);

        Assert.True(state.IsEditingTurn);
        Assert.Equal(userItem.Id, state.EditingTurnId);
        Assert.True(state.Composer.IsEditingTurn);
        Assert.Equal("Initial sent prompt", state.Composer.InputText);
        Assert.True(userItem.IsBeingEdited);

        state.CancelEditTurn();

        Assert.False(state.IsEditingTurn);
        Assert.Null(state.EditingTurnId);
        Assert.Equal(string.Empty, state.EditingTurnPreview);
        Assert.False(state.Composer.IsEditingTurn);
        Assert.Equal("Unsent composer draft", state.Composer.InputText);
        Assert.False(userItem.IsBeingEdited);
    }

    [Fact]
    public void AwAgentTurnBridge_TruncateTimelineAtMessage_and_BuildEditedContextPreamble_rewind_cleanly()
    {
        var state = new AwAgentGuiTabState();
        state.Messages.Add(new AwTimelineMessageItem
        {
            Id = "u-1",
            Kind = AwTimelineItemKind.User,
            Text = "Explain the architecture",
            BeforeTurnCursorId = "cursor-0",
        });
        state.Messages.Add(new AwTimelineMessageItem
        {
            Id = "a-1",
            Kind = AwTimelineItemKind.Assistant,
            MarkdownText = "It uses a layered .NET 11 design.",
        });
        state.Messages.Add(new AwTimelineMessageItem
        {
            Id = "u-2",
            Kind = AwTimelineItemKind.User,
            Text = "Now rewrite the wrong file",
            BeforeTurnCursorId = "cursor-1",
        });
        state.Messages.Add(new AwTimelineMessageItem
        {
            Id = "a-2",
            Kind = AwTimelineItemKind.Assistant,
            MarkdownText = "Rewriting now...",
        });

        using var bridge = new AwAgentTurnBridge(state);

        var truncatedAt = bridge.TruncateTimelineAtMessage("u-2", out var beforeTurnCursorId, out var preamble);

        Assert.Equal(2, truncatedAt);
        Assert.Equal("cursor-1", beforeTurnCursorId);
        Assert.Equal(2, state.Messages.Count);
        Assert.Equal("u-1", state.Messages[0].Id);
        Assert.Equal("a-1", state.Messages[1].Id);

        Assert.NotNull(preamble);
        Assert.Contains("Explain the architecture", preamble, StringComparison.Ordinal);
        Assert.Contains("It uses a layered .NET 11 design.", preamble, StringComparison.Ordinal);
        Assert.DoesNotContain("Now rewrite the wrong file", preamble, StringComparison.Ordinal);

        Assert.Null(AwAgentTurnBridge.BuildEditedContextPreamble(state.Messages, exclusiveEndIndex: 0));
    }

    [Fact]
    public void AwAgentGuiTabState_EnqueuePrompt_and_Queue_drain_and_AlwaysAllow_and_MultiQuestion_state()
    {
        var state = new AwAgentGuiTabState();
        var first = state.EnqueuePrompt(CreateSendPayload("First queued follow-up"));
        var second = state.EnqueuePrompt(CreateSendPayload("Second queued follow-up"));

        Assert.True(state.QueuedPrompts.HasQueuedPrompts);
        Assert.Equal(2, state.QueuedPrompts.QueuedPrompts.Count);

        var dequeued1 = state.QueuedPrompts.DequeueFirst();
        Assert.Equal(first.Id, dequeued1?.Id);
        Assert.Equal("First queued follow-up", dequeued1?.Payload?.Text);

        var dequeued2 = state.QueuedPrompts.DequeueFirst();
        Assert.Equal(second.Id, dequeued2?.Id);
        Assert.Null(state.QueuedPrompts.DequeueFirst());
        Assert.False(state.QueuedPrompts.HasQueuedPrompts);

        // Always-Allow approval card state
        var alwaysAllowInvoked = false;
        var approval = new AwApprovalCardState
        {
            Id = "perm-1",
            Kind = AwApprovalKind.ToolPermission,
            ToolName = "run_shell",
            SupportsApproveAlways = true,
            OnApproveAlways = card =>
            {
                alwaysAllowInvoked = true;
                card.IsResolved = true;
                card.ResolutionText = "Always allowed";
            },
        };
        approval.OnApproveAlways?.Invoke(approval);
        Assert.True(alwaysAllowInvoked);
        Assert.True(approval.IsResolved);

        // Multi-select question state + free-text answer
        var question = new AwApprovalQuestionState
        {
            Id = "q-targets",
            Prompt = "Select build targets",
            MultiSelect = true,
            AllowFreeText = true,
        };
        question.Options.Add(new AwChoiceItem("macos", "macOS"));
        question.Options.Add(new AwChoiceItem("linux", "Linux"));
        question.Options.Add(new AwChoiceItem("windows", "Windows"));

        question.ToggleOption("macos");
        question.ToggleOption("linux");
        question.FreeTextAnswer = "freebsd";

        var answers = question.BuildAnswers();
        Assert.Equal(3, answers.Count);
        Assert.Contains("macos", answers);
        Assert.Contains("linux", answers);
        Assert.Contains("freebsd", answers);

        // Toggling an already selected option in multi-select removes it.
        question.ToggleOption("macos");
        Assert.False(question.IsOptionSelected("macos"));
        Assert.True(question.IsOptionSelected("linux"));
    }

    // ---------------------------------------------------------------- Phase 3

    [Fact]
    public async Task AwFileTabState_SaveAsync_writes_atomically_preserving_CRLF_and_BOM_and_converts_non_utf8()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), "octopus-audit-file-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);

        try
        {
            // 1. UTF-8 with BOM + CRLF preservation across atomic save
            var crlfPath = Path.Combine(tempDir, "sample.cs");
            var utf8Bom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
            byte[] originalBytes = [.. utf8Bom.GetPreamble(), .. utf8Bom.GetBytes("line1\r\nline2\r\n")];
            await File.WriteAllBytesAsync(crlfPath, originalBytes, ct);

            using var state = new AwFileTabState(AwFileLocation.Of(crlfPath, tempDir));
            state.LoadRawBytes(await File.ReadAllBytesAsync(crlfPath, ct));

            Assert.True(state.HasBom);
            Assert.Equal("\r\n", state.LineEnding);
            Assert.False(state.HasEncodingWarning);

            state.ApplyEditorText("line1\nline2\nline3\n");
            Assert.True(state.HasUnsavedChanges);
            Assert.True(await state.SaveAsync(ct));
            Assert.False(state.HasUnsavedChanges);

            var savedBytes = await File.ReadAllBytesAsync(crlfPath, ct);
            Assert.True(savedBytes.Length >= 3);
            Assert.Equal((byte)0xEF, savedBytes[0]);
            Assert.Equal((byte)0xBB, savedBytes[1]);
            Assert.Equal((byte)0xBF, savedBytes[2]);
            var savedText = Encoding.UTF8.GetString(savedBytes, 3, savedBytes.Length - 3);
            Assert.Equal("line1\r\nline2\r\nline3\r\n", savedText);

            // 2. Non-UTF-8 bytes lock editing until explicitly converted to UTF-8 and saved
            var nonUtf8Path = Path.Combine(tempDir, "legacy.txt");
            byte[] invalidUtf8 = [0x48, 0x65, 0x6C, 0x6C, 0x6F, 0x20, 0xFF, 0xFE];
            await File.WriteAllBytesAsync(nonUtf8Path, invalidUtf8, ct);

            using var nonUtf8State = new AwFileTabState(AwFileLocation.Of(nonUtf8Path, tempDir));
            nonUtf8State.LoadRawBytes(invalidUtf8);

            Assert.True(nonUtf8State.HasEncodingWarning);
            Assert.True(nonUtf8State.CanConvertToUtf8);
            Assert.True(nonUtf8State.IsReadOnly);

            Assert.True(nonUtf8State.ConvertToUtf8());
            Assert.False(nonUtf8State.HasEncodingWarning);
            Assert.False(nonUtf8State.IsReadOnly);
            Assert.True(nonUtf8State.HasUnsavedChanges);
            Assert.True(await nonUtf8State.SaveAsync(ct));

            var convertedBytes = await File.ReadAllBytesAsync(nonUtf8Path, ct);
            var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            var roundtripped = strictUtf8.GetString(convertedBytes);
            Assert.Contains("Hello", roundtripped, StringComparison.Ordinal);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public void AwDiffTabState_parses_and_resolves_three_way_merge_conflicts_and_computes_exact_LCS_stats()
    {
        // Exact LCS line diff stats: "a,b,c,d" -> "a,x,c,d,e" has LCS "a,c,d" => -1 removed, +2 added.
        using var statsDiff = new AwDiffTabState(
            AwFileLocation.Of("/tmp/stats.cs"),
            originalText: "a\nb\nc\nd",
            modifiedText: "a\nx\nc\nd\ne");

        Assert.Equal(1, statsDiff.RemovedLines);
        Assert.Equal(2, statsDiff.AddedLines);
        Assert.Equal("-1", statsDiff.RemovedText);
        Assert.Equal("+2", statsDiff.AddedText);

        // 3-way diff3 conflict marker parsing and resolution.
        const string conflicted =
            "header\n" +
            "<<<<<<< HEAD\n" +
            "ours-line\n" +
            "||||||| base\n" +
            "base-line\n" +
            "=======\n" +
            "theirs-line\n" +
            ">>>>>>> feature\n" +
            "footer";

        using var mergeDiff = new AwDiffTabState(
            AwFileLocation.Of("/tmp/conflict.cs"),
            originalText: "header\nbase-line\nfooter",
            modifiedText: conflicted)
        {
            IsReadOnly = false,
        };

        Assert.True(mergeDiff.IsConflictMode);
        Assert.True(mergeDiff.HasMergeConflicts);
        var hunk = Assert.Single(mergeDiff.MergeConflictHunks);
        Assert.Equal("HEAD", hunk.OursLabel);
        Assert.Equal("feature", hunk.TheirsLabel);
        Assert.Equal("ours-line", Assert.Single(hunk.OursLines));
        Assert.NotNull(hunk.BaseLines);
        Assert.Equal("base-line", Assert.Single(hunk.BaseLines));
        Assert.Equal("theirs-line", Assert.Single(hunk.TheirsLines));

        Assert.True(mergeDiff.ResolveConflictHunk(0, AwMergeConflictResolution.Both));
        Assert.False(mergeDiff.HasMergeConflicts);
        Assert.Equal("header\nours-line\ntheirs-line\nfooter", mergeDiff.ModifiedText);
    }

    [Fact]
    public async Task AwWorkbenchRuntime_SearchInProject_honors_ExcludeGlob_and_ReplaceAll_supports_UndoLastReplace()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new IsolatedAuditHostEnv();
        var projectDir = Path.Combine(env.Root, "search-repo");
        var srcDir = Path.Combine(projectDir, "src");
        var ignoredDir = Path.Combine(projectDir, "ignored");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(ignoredDir);

        var includedFile = Path.Combine(srcDir, "app.cs");
        var excludedFile = Path.Combine(ignoredDir, "skip.cs");
        await File.WriteAllTextAsync(includedFile, "var token = OldAuditToken;\n", ct);
        await File.WriteAllTextAsync(excludedFile, "var skip = OldAuditToken;\n", ct);

        try
        {
            env.ConfigureHost();
            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            await runtime.InitializeAsync(ct);
            await runtime.AddProjectAsync(projectDir, "Search Repo", activate: true, ct);

            runtime.ExplorerState.SearchExcludeGlob = "ignored/**";
            await runtime.SearchInProjectAsync("OldAuditToken", ct);

            var group = Assert.Single(runtime.ExplorerState.SearchResults);
            Assert.Equal("src/app.cs", group.RelativePath);

            var replaced = await runtime.ReplaceAllInExplorerAsync("NewAuditToken", ct, confirm: false);
            Assert.Equal(1, replaced);
            Assert.True(runtime.CanUndoLastReplace);
            Assert.Contains("NewAuditToken", await File.ReadAllTextAsync(includedFile, ct), StringComparison.Ordinal);
            Assert.Contains("OldAuditToken", await File.ReadAllTextAsync(excludedFile, ct), StringComparison.Ordinal);

            var undone = await runtime.UndoLastReplaceAsync(ct);
            Assert.Equal(1, undone);
            Assert.False(runtime.CanUndoLastReplace);
            Assert.Contains("OldAuditToken", await File.ReadAllTextAsync(includedFile, ct), StringComparison.Ordinal);
        }
        finally
        {
            AwAppHost.Reset();
        }
    }

    // ---------------------------------------------------------------- Phase 4

    [Fact]
    public void AwRunConfigsState_rejects_working_directory_path_traversal_outside_project_root()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "octopus-audit-rc-" + Guid.NewGuid().ToString("N")[..8]);
        var projectRoot = Path.Combine(tempRoot, "project");
        var subDir = Path.Combine(projectRoot, "tools");
        Directory.CreateDirectory(subDir);

        try
        {
            var state = new AwRunConfigsState(projectRoot);
            state.StartAdd();
            state.EditName = "EscapeAttempt";
            state.EditCommand = "echo hi";
            state.EditWorkingDirectory = "../../outside";

            Assert.True(state.HasCwdError);
            Assert.False(state.SaveEdit());
            Assert.Empty(state.Configurations);
            Assert.False(string.IsNullOrWhiteSpace(state.EditorError));

            // Absolute path outside the project root is also rejected.
            state.EditWorkingDirectory = tempRoot;
            Assert.True(state.HasCwdError);
            Assert.False(state.SaveEdit());
            Assert.Empty(state.Configurations);

            // Relative subdirectory inside project root is accepted.
            state.EditWorkingDirectory = "tools";
            Assert.False(state.HasCwdError);
            Assert.True(state.SaveEdit());
            var saved = Assert.Single(state.Configurations);
            Assert.Equal("tools", saved.WorkingDirectory);

            // Starting a tampered configuration with a traversal cwd is blocked before launch.
            var launched = false;
            state.OnStartConfiguration = (_, _) => launched = true;
            var tampered = new ProjectRunConfiguration
            {
                Id = "rc-tampered",
                Name = "Tampered",
                Command = "echo bad",
                WorkingDirectory = "../outside",
            };
            state.Configurations.Add(tampered);

            Assert.False(state.Start(tampered.Id));
            Assert.False(launched);
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void AwBotRuntimeBridge_BotShareCodec_roundtrips_export_and_import_bundle()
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

        var created = bridge.CreateBot(new NewBotRequest(
            Name: "Audit Bot",
            AgentId: "claude",
            Color: "#5B5BD6",
            TemplateId: "blank",
            Soul: "Checks regression suites and reports concise findings."));

        var exported = bridge.ExportShareBundle(created.Id, includeMemory: false, setupNotes: "Requires no tokens");
        Assert.NotNull(exported);
        Assert.StartsWith("octopus://", exported.ShareUri, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Audit Bot", exported.Payload.Name);

        var (decodedFromUri, uriError) = AwBotRuntimeBridge.DecodeShareBundle(exported.ShareUri);
        Assert.Null(uriError);
        Assert.NotNull(decodedFromUri);
        Assert.Equal("Audit Bot", decodedFromUri.Payload.Name);
        Assert.Equal("Requires no tokens", decodedFromUri.Payload.SetupNotes);

        var (decodedFromJson, jsonError) = bridge.PreviewImport(exported.Json);
        Assert.Null(jsonError);
        Assert.NotNull(decodedFromJson);
        Assert.Equal("Audit Bot", decodedFromJson.Payload.Name);

        var imported = bridge.CommitImport(decodedFromUri);
        Assert.NotEqual(created.Id, imported.Id);
        Assert.Equal("Audit Bot", imported.Name);
        Assert.Equal(2, bridge.Bots.Count);
    }

    [Fact]
    public void AwSkills_frontmatter_edit_roundtrip_does_not_duplicate_yaml_header()
    {
        const string rawSkillMarkdown =
            "---\n" +
            "name: audit-skill\n" +
            "description: First draft\n" +
            "version: 1.0.0\n" +
            "source: local\n" +
            "---\n\n" +
            "# Instructions\n\n" +
            "Follow the verification checklist.\n";

        var parsed1 = SkillMarkdownCodec.Parse(rawSkillMarkdown);
        Assert.Equal("audit-skill", parsed1.Name);
        Assert.Equal("First draft", parsed1.Description);
        Assert.DoesNotContain("---", parsed1.Body, StringComparison.Ordinal);

        var edited1 = parsed1 with
        {
            Description = "Updated draft",
            Body = parsed1.Body + "\nVerify all tests pass.",
        };
        var formatted1 = SkillMarkdownCodec.Format(edited1);

        var parsed2 = SkillMarkdownCodec.Parse(formatted1);
        var formatted2 = SkillMarkdownCodec.Format(parsed2);

        var delimiterLines = formatted2
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split('\n')
            .Count(static line => string.Equals(line.Trim(), "---", StringComparison.Ordinal));
        Assert.Equal(2, delimiterLines);
        Assert.Equal("Updated draft", parsed2.Description);
        Assert.Contains("Verify all tests pass.", parsed2.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("name: audit-skill", parsed2.Body, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- Phase 5B

    [Fact]
    public async Task AwWorkbenchRuntime_ResolveSessionMcpServers_includes_user_and_running_collab_server()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new IsolatedAuditHostEnv();
        var projectDir = Path.Combine(env.Root, "mcp-repo");
        Directory.CreateDirectory(projectDir);

        try
        {
            env.ConfigureHost();
            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            await runtime.InitializeAsync(ct);

            runtime.Settings.Update(static s =>
            {
                s.Agents.Collab.Enabled = true;
                s.Agents.McpServers.Add(new McpServerRecord
                {
                    Name = "audit-local-mcp",
                    Transport = McpTransportKinds.Stdio,
                    Command = "echo",
                    Enabled = true,
                });
            });

            var collabServer = AwAppHost.Get<CollabMcpServer>();
            Assert.True(collabServer.Start());

            var project = await runtime.AddProjectAsync(projectDir, "MCP Repo", activate: true, ct);
            var item = new ProjectItem
            {
                Id = "agent-mcp-1",
                Kind = ProjectItemKind.Agent,
                Title = "MCP Agent",
                AgentId = "claude",
            };

            var resolved = runtime.ResolveSessionMcpServers("claude", projectDir, project, item);
            Assert.Contains(resolved, static s => string.Equals(s.Name, "audit-local-mcp", StringComparison.Ordinal));
            Assert.Contains(resolved, static s => string.Equals(s.Name, CollabMcpServer.ServerName, StringComparison.Ordinal));
        }
        finally
        {
            AwAppHost.Reset();
        }
    }

    [Fact]
    public async Task AwCollabBridge_focuses_and_cancels_registered_collab_tasks()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new IsolatedAuditHostEnv();
        var projectDir = Path.Combine(env.Root, "collab-repo");
        Directory.CreateDirectory(projectDir);

        try
        {
            env.ConfigureHost();
            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            await runtime.InitializeAsync(ct);
            await runtime.AddProjectAsync(projectDir, "Collab Repo", activate: true, ct);

            var bridge = runtime.CollabBridge;
            Assert.NotNull(bridge);

            var fakeSession = new FakeCollabSessionBridge("task-item-1", "claude", "Worker One", projectDir);
            bridge.RegisterSession(fakeSession);

            string? focusedItemId = null;
            bridge.FocusTaskRequested += (_, id) => focusedItemId = id;

            var taskRow = new AwCollabTaskRow(
                TaskId: "task-item-1",
                Title: "Worker One",
                AgentId: "claude",
                StatusLabel: "Running",
                CanFocus: true,
                CanCancel: true);

            Assert.True(bridge.FocusCollabTask(taskRow));
            Assert.Equal("task-item-1", focusedItemId);

            Assert.True(bridge.CancelCollabTask(taskRow));
            Assert.Equal(1, fakeSession.CancelledQueuedCount);
            Assert.True(fakeSession.CancelActiveTurnCalled);
        }
        finally
        {
            AwAppHost.Reset();
        }
    }

    // ---------------------------------------------------------------- Helpers

    private static AwComposerSendPayload CreateSendPayload(string text) => new(
        Text: text,
        Attachments: [],
        ModeId: "default",
        CustomAgentId: null,
        ModelId: "claude-sonnet-4",
        PermissionId: "default",
        EffortIndex: 1,
        FastMode: false,
        ThinkingEnabled: true);

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    private sealed class IsolatedAuditHostEnv : IDisposable
    {
        public IsolatedAuditHostEnv()
        {
            Paths = new TempAppPaths();
            Directory.CreateDirectory(Paths.DataDirectory);
            Directory.CreateDirectory(Paths.CacheDirectory);
            Directory.CreateDirectory(Paths.Home);

            var realOctopus = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".octopus");
            Assert.False(Paths.DataDirectory.StartsWith(realOctopus, StringComparison.OrdinalIgnoreCase));
        }

        public TempAppPaths Paths { get; }

        public string Root => Paths.Root;

        public void ConfigureHost()
        {
            AwAppHost.Reset();
            AwAppHost.PlatformBackend = null;
            AwAppHost.ConfigureOverrides = services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IAppPaths>(Paths));
                services.Replace(ServiceDescriptor.Singleton<IAutoStartService, NoAutoStartService>());
                services.Replace(ServiceDescriptor.Singleton<ISecretStore>(new FileSecretStore(Paths)));
                services.Replace(ServiceDescriptor.Singleton(new UserHome(Paths.Home)));
                services.Replace(ServiceDescriptor.Singleton(new AgentCustomizationService(Paths.Home)));
            };
        }

        public void Dispose() => Paths.Dispose();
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

    private sealed class FakeCollabSessionBridge(string itemId, string agentId, string title, string cwd) : ICollabSessionBridge
    {
        public string ItemId => itemId;

        public string AgentId => agentId;

        public string DisplayTitle => title;

        public string WorkingDirectory => cwd;

        public bool IsBusy => true;

        public bool IsConnected => true;

        public string? CurrentStatusDetail => "Running";

        public int CancelledQueuedCount { get; private set; }

        public bool CancelActiveTurnCalled { get; private set; }

        public Task<bool> DeliverCollabPromptAsync(
            string promptText,
            string? threadId = null,
            string? taskId = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public int CancelQueuedCollabPrompts(string? threadId = null, string? taskId = null)
        {
            CancelledQueuedCount++;
            return 1;
        }

        public Task CancelActiveTurnAsync()
        {
            CancelActiveTurnCalled = true;
            return Task.CompletedTask;
        }

        public string ReadRecentSummary(int maxTurns = 5) => string.Empty;
    }
}
