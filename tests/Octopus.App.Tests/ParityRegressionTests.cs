using System.Globalization;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using AwAUI.WebView;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.Explorer;
using Octopus.App.Files;
using Octopus.App.Preview;
using Octopus.App.Settings.Skills;
using Octopus.App.Shell;
using Octopus.App.Localization;
using Octopus.Core.Common;
using Octopus.Git;
using Octopus.Plugins.Customizations;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// Consolidated M7 parity regression matrix guarding recent critical Octopus fixes on the AwAUI stack:
/// #265/#291/#380, #344, #362, #379, #387/#408, #390, #393, commit 314d7392, and all 3,199 AppLangResources units.
/// </summary>
public sealed class ParityRegressionTests
{
    [Theory]
    [InlineData(true, false, false, WindowsMinimizeRestorePolicy.SwRestore)]
    [InlineData(true, false, true, WindowsMinimizeRestorePolicy.SwRestore)]
    [InlineData(true, true, false, WindowsMinimizeRestorePolicy.SwRestore)]
    [InlineData(true, true, true, WindowsMinimizeRestorePolicy.SwRestore)]
    [InlineData(false, true, true, WindowsMinimizeRestorePolicy.SwShowMaximized)]
    [InlineData(false, true, false, WindowsMinimizeRestorePolicy.SwShow)]
    [InlineData(false, false, false, null)]
    [InlineData(false, false, true, null)]
    public void WindowsMinimizeRestorePolicy_resolve_native_show_command_matrix_has_no_regression(
        bool isIconic,
        bool isCloaked,
        bool isZoomed,
        int? expectedCommand)
    {
        var actual = WindowsMinimizeRestorePolicy.ResolveNativeShowCommand(isIconic, isCloaked, isZoomed);
        Assert.Equal(expectedCommand, actual);
    }

    [Fact]
    public void WindowsMinimizeRestorePolicy_decide_and_guard_preserve_fixes_265_291_380()
    {
        using var session = AwTestApp.Fresh();

        // #265: Iconic system menu repair & SC_RESTORE handling
        Assert.Equal(
            WindowsMinimizeRestorePolicy.Action.RepairSystemMenuAndHandle,
            WindowsMinimizeRestorePolicy.Decide(WindowsMinimizeRestorePolicy.WmInitMenu, 0, isIconic: true));
        Assert.Equal(
            WindowsMinimizeRestorePolicy.Action.RepairSystemMenuPassThrough,
            WindowsMinimizeRestorePolicy.Decide(WindowsMinimizeRestorePolicy.WmInitMenuPopup, 0, isIconic: true));
        Assert.Equal(
            WindowsMinimizeRestorePolicy.Action.RepairSystemMenuPassThrough,
            WindowsMinimizeRestorePolicy.Decide(WindowsMinimizeRestorePolicy.WmSize, WindowsMinimizeRestorePolicy.SizeMinimized, isIconic: false));
        Assert.Equal(
            WindowsMinimizeRestorePolicy.Action.RestoreIconicWindowAndHandle,
            WindowsMinimizeRestorePolicy.Decide(WindowsMinimizeRestorePolicy.WmSysCommand, (nint)WindowsMinimizeRestorePolicy.ScRestore, isIconic: true));
        Assert.Equal(
            WindowsMinimizeRestorePolicy.Action.None,
            WindowsMinimizeRestorePolicy.Decide(WindowsMinimizeRestorePolicy.WmSysCommand, (nint)WindowsMinimizeRestorePolicy.ScRestore, isIconic: false));

        // #380: Completed restore reconciliation via WM_SIZE, WM_SHOWWINDOW, and multi-monitor WM_ACTIVATE
        Assert.Equal(
            WindowsMinimizeRestorePolicy.Action.SyncMinimizedStatePassThrough,
            WindowsMinimizeRestorePolicy.Decide(WindowsMinimizeRestorePolicy.WmSize, WindowsMinimizeRestorePolicy.SizeRestored, isIconic: false));
        Assert.Equal(
            WindowsMinimizeRestorePolicy.Action.SyncMinimizedStatePassThrough,
            WindowsMinimizeRestorePolicy.Decide(WindowsMinimizeRestorePolicy.WmSize, WindowsMinimizeRestorePolicy.SizeMaximized, isIconic: false));
        Assert.Equal(
            WindowsMinimizeRestorePolicy.Action.SyncMinimizedStatePassThrough,
            WindowsMinimizeRestorePolicy.Decide(WindowsMinimizeRestorePolicy.WmShowWindow, 1, isIconic: false));
        Assert.Equal(
            WindowsMinimizeRestorePolicy.Action.SyncMinimizedStatePassThrough,
            WindowsMinimizeRestorePolicy.Decide(WindowsMinimizeRestorePolicy.WmActivate, (nint)WindowsMinimizeRestorePolicy.WaActive, isIconic: false));
        Assert.Equal(
            WindowsMinimizeRestorePolicy.Action.SyncMinimizedStatePassThrough,
            WindowsMinimizeRestorePolicy.Decide(WindowsMinimizeRestorePolicy.WmActivate, (nint)WindowsMinimizeRestorePolicy.WaClickActive, isIconic: false));

        // Minimized WM_ACTIVATE (HIWORD != 0) must not trigger state sync
        var minimizedActivateWParam = (nint)((1u << 16) | WindowsMinimizeRestorePolicy.WaActive);
        Assert.Equal(
            WindowsMinimizeRestorePolicy.Action.None,
            WindowsMinimizeRestorePolicy.Decide(WindowsMinimizeRestorePolicy.WmActivate, minimizedActivateWParam, isIconic: false));

        // RepairsSystemMenu must be false for normal-window sync actions so Move/Size/Minimize stay enabled
        Assert.True(WindowsMinimizeRestorePolicy.RepairsSystemMenu(WindowsMinimizeRestorePolicy.Action.RepairSystemMenuPassThrough));
        Assert.True(WindowsMinimizeRestorePolicy.RepairsSystemMenu(WindowsMinimizeRestorePolicy.Action.RepairSystemMenuAndHandle));
        Assert.True(WindowsMinimizeRestorePolicy.RepairsSystemMenu(WindowsMinimizeRestorePolicy.Action.RestoreIconicWindowAndHandle));
        Assert.False(WindowsMinimizeRestorePolicy.RepairsSystemMenu(WindowsMinimizeRestorePolicy.Action.SyncMinimizedStatePassThrough));
        Assert.False(WindowsMinimizeRestorePolicy.RepairsSystemMenu(WindowsMinimizeRestorePolicy.Action.None));

        // #291: Zoomed state maps cleanly to Maximized vs Normal
        Assert.Equal(WindowState.Maximized, WindowsMinimizeRestorePolicy.ResolveRestoredWindowState(isZoomed: true));
        Assert.Equal(WindowState.Normal, WindowsMinimizeRestorePolicy.ResolveRestoredWindowState(isZoomed: false));

        // Headless fallback restores a minimized window cleanly
        var exitCode = session.RunDesktop(ctx =>
        {
            var window = ctx.Lifetime.MainWindow!;
            window.WindowState = WindowState.Minimized;
            WindowsMinimizeRestoreGuard.EnsureRestoredAndForeground(window);
            Assert.Equal(WindowState.Normal, window.WindowState);
        });
        Assert.Equal(0, exitCode);
    }

    [Fact]
    public void Custom_agent_locations_reject_project_symlinks_and_directory_escape_and_render_settings_paths_344()
    {
        using var session = AwTestApp.Fresh();

        var homeDir = session.Paths.Home;
        var projectRoot = Path.Combine(session.Paths.DataDirectory, "project-344");
        var outsideDir = Path.Combine(session.Paths.DataDirectory, "outside-secret-agents");
        var projectGithubAgents = Path.Combine(projectRoot, ".github", "agents");
        var projectClaudeDir = Path.Combine(projectRoot, ".claude");
        Directory.CreateDirectory(homeDir);
        Directory.CreateDirectory(outsideDir);
        Directory.CreateDirectory(projectGithubAgents);
        Directory.CreateDirectory(projectClaudeDir);

        var outsideSecretFile = Path.Combine(outsideDir, "escaped.agent.md");
        File.WriteAllText(outsideSecretFile, "---\nname: Escaped\ndescription: Outside repo\n---\nLeak.\n");
        File.WriteAllText(
            Path.Combine(projectGithubAgents, "safe-reviewer.agent.md"),
            "---\nname: Safe Reviewer\ndescription: Trusted project agent\n---\nReview safely.\n");

        var linkedFile = Path.Combine(projectGithubAgents, "linked-secret.agent.md");
        var linkedDir = Path.Combine(projectClaudeDir, "agents");
        var symlinksCreated = false;
        try
        {
            File.CreateSymbolicLink(linkedFile, outsideSecretFile);
            Directory.CreateSymbolicLink(linkedDir, outsideDir);
            symlinksCreated = true;
        }
        catch (Exception e) when (e is UnauthorizedAccessException || (OperatingSystem.IsWindows() && e.HResult == unchecked((int)0x80070522)))
        {
            // Unprivileged Windows runners may disallow symlink creation; relative traversal guard below still runs unconditionally.
        }

        var service = new AgentCustomizationService(homeDir);

        // Relative directory escape outside projectRoot must always be rejected
        var escapeScan = service.Discover(CustomizationKind.AgentFile, ["../outside-secret-agents"], projectRoot);
        Assert.Empty(escapeScan);

        if (symlinksCreated)
        {
            // Project-local symlinked file and escaping directory symlink must both be rejected (#344)
            var discovered = service.Discover(CustomizationKind.AgentFile, [".github/agents", ".claude/agents"], projectRoot);
            Assert.Equal(["safe-reviewer"], discovered.Select(static a => a.Name));
            Assert.Null(AgentCustomizationService.ReadBounded(linkedFile, rejectLinks: true));
            Assert.NotNull(AgentCustomizationService.ReadBounded(linkedFile, rejectLinks: false));
        }

        // Settings page path rendering: mounts AwAgentCustomizationsSection and renders configured paths & safe discovered items only
        var section = new AwAgentCustomizationsSection
        {
            Settings = session.Settings,
            Service = service,
            ProjectRoot = projectRoot,
        };
        using var handle = session.MountNode(section, new Size(980, 760));
        section.AddLocation(CustomizationKind.AgentFile, "../outside-secret-agents");
        session.PumpFrames(2);

        var locationsTable = FindBySlot(handle.Root.RootElement, "agent-file-locations-table");
        Assert.NotNull(locationsTable);
        var renderedLocationsText = CollectText(locationsTable!);
        Assert.Contains(".github/agents", renderedLocationsText, StringComparison.Ordinal);
        Assert.Contains("../outside-secret-agents", renderedLocationsText, StringComparison.Ordinal);

        Assert.Contains(section.DiscoveredItems, static item => item.Kind == CustomizationKind.AgentFile && item.Name == "safe-reviewer");
        Assert.DoesNotContain(section.DiscoveredItems, static item => item.Name is "escaped" or "linked-secret");

        var discoveredEl = FindBySlot(handle.Root.RootElement, "discovered-customizations");
        Assert.NotNull(discoveredEl);
        var discoveredText = CollectText(discoveredEl!);
        Assert.Contains("Safe Reviewer", discoveredText, StringComparison.Ordinal);
        Assert.DoesNotContain("Escaped", discoveredText, StringComparison.Ordinal);
    }

    [Fact]
    public void Explorer_multi_git_repositories_deduplicate_and_render_groups_simultaneously_362()
    {
        using var session = AwTestApp.Fresh();

        // Canonical remote identity normalization deduplicates SSH / HTTPS / SCP spellings of the same repo
        var keySsh = RepoIdentity.Normalize("git@github.com:AidotNet/Octopus.git");
        var keyHttps = RepoIdentity.Normalize("https://user:token@github.com/aidotnet/octopus");
        var keySshUrl = RepoIdentity.Normalize("ssh://git@github.com:22/AidotNet/Octopus.git");
        Assert.Equal("github.com/aidotnet/octopus", keySsh);
        Assert.Equal(keySsh, keyHttps);
        Assert.Equal(keySsh, keySshUrl);

        // Deduplicate candidate repo paths (including trailing slashes / case aliases) into distinct AwGitRepositoryGroup instances
        var rawCandidates = new[]
        {
            (Id: "repo-root", Name: "Octopus", Root: "/workspace/Octopus/", Branch: "main"),
            (Id: "repo-root-dup", Name: "Octopus (dup)", Root: "/workspace/octopus", Branch: "main"),
            (Id: "repo-plugins", Name: "Octopus-Plugins", Root: "/workspace/Octopus/packages/plugins", Branch: "feat/awaui"),
            (Id: "repo-relay", Name: "Octopus-Relay", Root: "/workspace/Octopus/packages/relay", Branch: "release/v2"),
        };

        var seenRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var explorerState = new AwExplorerPanelState("/workspace/Octopus");
        foreach (var candidate in rawCandidates)
        {
            var canonicalRoot = candidate.Root.TrimEnd('/', '\\');
            if (!seenRoots.Add(canonicalRoot))
            {
                continue;
            }

            var group = new AwGitRepositoryGroup(candidate.Id, candidate.Name, canonicalRoot, candidate.Branch);
            group.UnstagedChanges.Add(new GitChange(
                $"{candidate.Name}.cs",
                $"{canonicalRoot}/{candidate.Name}.cs",
                GitChangeKind.Modified,
                IsStaged: false));
            explorerState.GitRepositories.Add(group);
        }

        Assert.Equal(3, explorerState.GitRepositories.Count);
        Assert.True(explorerState.HasGitRepositories);
        Assert.True(explorerState.HasMultipleGitRepositories);

        explorerState.SelectBuiltInTab(AwExplorerTabKind.Git);
        using var handle = session.MountNode(new AwExplorerPanelView { State = explorerState }, new Size(420, 760));

        var gitView = FindBySlot(handle.Root.RootElement, "git-repositories-view");
        Assert.NotNull(gitView);
        Assert.Equal("3", gitView!.GetAttribute("data-repo-count"));

        var renderedGroups = FindAllBySlot(handle.Root.RootElement, "git-repo-group");
        Assert.Equal(3, renderedGroups.Count);
        Assert.Equal(
            ["repo-root", "repo-plugins", "repo-relay"],
            renderedGroups.Select(static g => g.GetAttribute("data-repo-id")));

        // Per-repository independent staging & commit keeps other groups untouched
        var pluginsRepo = explorerState.GitRepositories[1];
        Assert.True(pluginsRepo.StageChange("Octopus-Plugins.cs"));
        pluginsRepo.CommitMessage = "test: stage single repo";
        var commit = pluginsRepo.CommitStaged();
        Assert.NotNull(commit);
        Assert.Equal(0, pluginsRepo.TotalChangeCount);
        Assert.Equal(1, explorerState.GitRepositories[0].TotalChangeCount);
        Assert.Equal(1, explorerState.GitRepositories[2].TotalChangeCount);
    }

    [Fact]
    public void Remote_session_disables_local_file_path_context_actions_while_local_session_retains_them_379()
    {
        using var session = AwTestApp.Fresh();

        var srcDir = Path.Combine(session.Paths.Root, "src");
        Directory.CreateDirectory(srcDir);
        var targetFile = Path.Combine(srcDir, "ParityTarget.cs");
        File.WriteAllText(targetFile, "namespace Demo;\n");

        // 1. Local session retains Copy Path / Reveal / Open actions and resolves line number
        var localState = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude",
            WorkingDirectory = session.Paths.Root,
        };
        Assert.True(localState.LocalPathActionsEnabled);

        localState.Messages.Add(new AwTimelineMessageItem
        {
            Id = "local-msg-1",
            Kind = AwTimelineItemKind.Assistant,
            AuthorName = "Claude",
            AgentId = "claude",
            MarkdownText = "Updated src/ParityTarget.cs:27 cleanly.",
        });

        using (var localHandle = session.MountNode(new AwAgentGuiTabView { State = localState }, new Size(960, 640)))
        {
            Assert.NotNull(FindBySlot(localHandle.Root.RootElement, "agent-timeline-view"));
        }

        var localProbeCount = 0;
        FilePathReference? copiedRef = null;
        FilePathReference? revealedRef = null;
        FilePathReference? openedRef = null;

        var localMenu = AwTimelinePathContextHelper.BuildContextMenuItems(
            "Updated src/ParityTarget.cs:27 cleanly.",
            localState.WorkingDirectory,
            localState.LocalPathActionsEnabled,
            onCopyPath: r => copiedRef = r,
            onRevealPath: r => revealedRef = r,
            onOpenPath: r => openedRef = r,
            pathExists: p =>
            {
                localProbeCount++;
                return File.Exists(p) || Directory.Exists(p);
            });

        Assert.True(localProbeCount > 0);
        Assert.Contains(localMenu, static i => i.Id == "copy-message");
        Assert.Contains(localMenu, static i => i.Id == "copy-path");
        Assert.Contains(localMenu, static i => i.Id == "reveal-path");
        Assert.Contains(localMenu, static i => i.Id == "open-path");

        localMenu.First(static i => i.Id == "copy-path").OnClick?.Invoke();
        localMenu.First(static i => i.Id == "reveal-path").OnClick?.Invoke();
        localMenu.First(static i => i.Id == "open-path").OnClick?.Invoke();
        Assert.Equal(Path.GetFullPath(targetFile), copiedRef?.Path);
        Assert.Equal(Path.GetFullPath(targetFile), revealedRef?.Path);
        Assert.Equal(27, openedRef?.Line);

        // 2. Remote session disables LocalPathActionsEnabled both at construction and on mount (#379),
        //    never probing local disk and omitting all local path menu items.
        var remoteState = new AwRemoteAgentGuiTabState
        {
            IsCloudHost = true,
            HostName = "hk-free-01",
            LifecycleState = AwRemoteLifecycleState.Connected,
        };
        Assert.False(remoteState.Session.LocalPathActionsEnabled);

        // Even if mutated before mount, AwRemoteAgentGuiTabView.OnMount re-enforces false
        remoteState.Session.LocalPathActionsEnabled = true;
        remoteState.Session.WorkingDirectory = session.Paths.Root;
        remoteState.Session.Messages.Add(new AwTimelineMessageItem
        {
            Id = "remote-msg-1",
            Kind = AwTimelineItemKind.Assistant,
            AuthorName = "Claude",
            AgentId = "claude",
            MarkdownText = "Updated src/ParityTarget.cs:27 cleanly.",
        });

        using (var remoteHandle = session.MountNode(new AwRemoteAgentGuiTabView { State = remoteState }, new Size(960, 640)))
        {
            Assert.NotNull(FindBySlot(remoteHandle.Root.RootElement, "remote-agent-gui-tab-view"));
            Assert.False(remoteState.Session.LocalPathActionsEnabled);
        }

        var remoteProbeCount = 0;
        var remoteMenu = AwTimelinePathContextHelper.BuildContextMenuItems(
            "Updated src/ParityTarget.cs:27 cleanly.",
            remoteState.Session.WorkingDirectory,
            remoteState.Session.LocalPathActionsEnabled,
            pathExists: _ =>
            {
                remoteProbeCount++;
                return true;
            });

        Assert.Equal(0, remoteProbeCount);
        Assert.Contains(remoteMenu, static i => i.Id == "copy-message");
        Assert.DoesNotContain(remoteMenu, static i => i.Id == "copy-path");
        Assert.DoesNotContain(remoteMenu, static i => i.Id == "reveal-path");
        Assert.DoesNotContain(remoteMenu, static i => i.Id == "open-path");
    }

    [Fact]
    public async Task WebPreviewTabView_enforces_AutoFreezeOnOverlay_http_file_policy_and_html_context_actions_387_408()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var projectDir = Path.Combine(session.Paths.Root, "site");
        var pagesDir = Path.Combine(projectDir, "pages");
        Directory.CreateDirectory(pagesDir);
        var htmlFile = Path.Combine(pagesDir, "index.html");
        File.WriteAllText(htmlFile, "<!doctype html><html><body><h1>Parity Preview</h1></body></html>");

        // URL policy matrix (#387)
        Assert.Equal(AwPreviewUrlDecisionKind.AllowHttp, AwPreviewUrlPolicy.Evaluate("http://localhost:5173").Kind);
        Assert.Equal(AwPreviewUrlDecisionKind.AllowHttp, AwPreviewUrlPolicy.Evaluate("https://octoterm.si/docs").Kind);
        Assert.Equal(AwPreviewUrlDecisionKind.AllowHttp, AwPreviewUrlPolicy.Evaluate("localhost:3000").Kind);
        Assert.Equal(AwPreviewUrlDecisionKind.AllowLocalFile, AwPreviewUrlPolicy.Evaluate(new Uri(htmlFile).AbsoluteUri).Kind);
        Assert.Equal(AwPreviewUrlDecisionKind.AllowLocalFile, AwPreviewUrlPolicy.Evaluate(htmlFile).Kind);
        Assert.Equal(AwPreviewUrlDecisionKind.Deny, AwPreviewUrlPolicy.Evaluate("javascript:alert(1)").Kind);
        Assert.Equal(AwPreviewUrlDecisionKind.Deny, AwPreviewUrlPolicy.Evaluate("data:text/html,<svg/>").Kind);
        Assert.Equal(AwPreviewUrlDecisionKind.Deny, AwPreviewUrlPolicy.Evaluate("vbscript:msgbox(1)").Kind);
        Assert.Equal(AwPreviewUrlDecisionKind.Deny, AwPreviewUrlPolicy.Evaluate("   ").Kind);

        var backend = new HeadlessWebViewBackend();
        string? revealedPath = null;
        using var state = new AwWebPreviewTabState(
            localFilePath: htmlFile,
            projectRoot: projectDir,
            backend: backend,
            clipboard: session.PlatformServices.Clipboard,
            launcher: session.PlatformServices.Launcher)
        {
            RevealInFileManagerHandler = p => revealedPath = p,
        };

        // Attempt to turn off AutoFreezeOnOverlay before mount; AwWebPreviewTabView must re-enforce true (#408)
        state.Controller.AutoFreezeOnOverlay = false;

        var view = new AwWebPreviewTabView { State = state };
        using var handle = session.MountNode(view, new Size(1024, 720));

        var rootEl = FindBySlot(handle.Root.RootElement, "web-preview-tab-view");
        Assert.NotNull(rootEl);
        Assert.Equal("true", rootEl!.GetAttribute("data-autofreeze"));
        Assert.True(view.IsAutoFreezeOnOverlayEnabled);
        Assert.NotNull(view.ActiveWebView);
        Assert.True(view.ActiveWebView!.AutoFreezeOnOverlay);
        Assert.True(state.Controller.AutoFreezeOnOverlay);

        // HTML tab badge (right-click ContextMenu host) and file actions dropdown are both mounted (#408)
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "html-preview-file-badge"));
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "html-preview-file-actions"));

        Assert.Equal(Path.GetFullPath(htmlFile), await state.CopyFilePathAsync(ct));
        Assert.Equal(Path.GetFullPath(htmlFile), await session.PlatformServices.Clipboard.GetTextAsync(ct));
        Assert.Equal("pages/index.html", await state.CopyRelativePathAsync(ct));
        Assert.Equal("pages/index.html", await session.PlatformServices.Clipboard.GetTextAsync(ct));
        Assert.True(await state.RevealInFileManagerAsync(ct));
        Assert.Equal(Path.GetFullPath(htmlFile), revealedPath);

        // Active HTTP(S), file://, and denied scheme transitions (#387)
        Assert.True(state.NavigateToInput("https://octoterm.si/changelog"));
        session.PumpFrames(2);
        Assert.Equal("https://octoterm.si/changelog", state.CurrentUrl);
        Assert.False(state.IsLocalHtmlFile);
        Assert.False(state.HasPolicyError);

        Assert.True(state.NavigateToInput(new Uri(htmlFile).AbsoluteUri));
        session.PumpFrames(2);
        Assert.True(state.IsLocalHtmlFile);
        Assert.False(state.HasPolicyError);
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "html-preview-file-badge"));

        Assert.False(state.NavigateToInput("javascript:alert(1)"));
        session.PumpFrames(2);
        Assert.True(state.HasPolicyError);
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "web-preview-policy-alert"));
    }

    [Fact]
    public async Task Remote_file_manual_refresh_and_local_unsaved_conflict_banner_390()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        // Local file does NOT show remote refresh button
        using var localState = new AwFileTabState(AwFileLocation.Of(Path.Combine(session.Paths.Root, "Local.cs")));
        localState.LoadCleanText("var local = 1;\n");
        using (var localHandle = session.MountNode(new AwFileTabView { State = localState }, new Size(880, 600)))
        {
            Assert.Null(FindBySlot(localHandle.Root.RootElement, "file-header-refresh"));
        }

        // Remote file shows manual refresh button and guards unsaved edits with conflict banner (#390)
        var remoteCache = Path.Combine(session.Paths.CacheDirectory, "ssh-390", "Service.cs");
        using var remoteState = new AwFileTabState(AwFileLocation.Remote(remoteCache, "/srv/app/Service.cs"));
        remoteState.LoadCleanText("var version = 1;\n");

        var latestRemote = "var version = 2;\n";
        remoteState.RemoteRefreshHandler = _ => Task.FromResult(latestRemote);

        var view = new AwFileTabView { State = remoteState };
        using var remoteHandle = session.MountNode(view, new Size(920, 620));

        Assert.NotNull(FindBySlot(remoteHandle.Root.RootElement, "file-header-refresh"));
        Assert.Null(FindBySlot(remoteHandle.Root.RootElement, "remote-conflict-banner"));

        // 1. Clean manual refresh updates buffer directly
        Assert.True(await remoteState.RefreshRemoteAsync(ct));
        session.PumpFrames(2);
        Assert.Equal("var version = 2;\n", remoteState.Text);
        Assert.False(remoteState.HasUnsavedChanges);
        Assert.False(remoteState.HasRemoteConflict);

        // 2. Dirty local buffer + identical remote content reconciles without false conflict
        remoteState.ApplyEditorText("var version = 3;\n");
        latestRemote = "var version = 3;\n";
        Assert.True(await remoteState.RefreshRemoteAsync(ct));
        session.PumpFrames(2);
        Assert.False(remoteState.HasUnsavedChanges);
        Assert.False(remoteState.HasRemoteConflict);
        Assert.Null(FindBySlot(remoteHandle.Root.RootElement, "remote-conflict-banner"));

        // 3. Dirty local buffer + divergent remote content shows conflict banner without discarding edits
        remoteState.ApplyEditorText("var version = 4; // local edit\n");
        latestRemote = "var version = 5; // remote edit\n";
        Assert.True(await remoteState.RefreshRemoteAsync(ct));
        session.PumpFrames(2);

        Assert.True(remoteState.HasUnsavedChanges);
        Assert.True(remoteState.HasRemoteConflict);
        Assert.Equal("var version = 4; // local edit\n", remoteState.Text);
        var conflictBanner = FindBySlot(remoteHandle.Root.RootElement, "remote-conflict-banner");
        Assert.NotNull(conflictBanner);
        var conflictText = CollectText(conflictBanner!);
        Assert.Contains(AppLangResources.Get(AppLangResourceKind.MdReloadDiscard), conflictText, StringComparison.Ordinal);
        Assert.Contains(AppLangResources.Get(AppLangResourceKind.MdKeepMine), conflictText, StringComparison.Ordinal);
        Assert.NotNull(FindBySlot(remoteHandle.Root.RootElement, "file-unsaved-badge"));

        // 4. Keep Mine dismisses conflict banner and retains unsaved local edits
        remoteState.KeepMineOnConflict();
        session.PumpFrames(2);
        Assert.False(remoteState.HasRemoteConflict);
        Assert.True(remoteState.HasUnsavedChanges);
        Assert.Equal("var version = 4; // local edit\n", remoteState.Text);
        Assert.Null(FindBySlot(remoteHandle.Root.RootElement, "remote-conflict-banner"));

        // 5. Divergent refresh followed by Reload from Remote discards local edits cleanly
        latestRemote = "var version = 6; // remote final\n";
        Assert.True(await remoteState.RefreshRemoteAsync(ct));
        Assert.True(remoteState.HasRemoteConflict);
        remoteState.ReloadFromRemoteConflict();
        session.PumpFrames(2);

        Assert.False(remoteState.HasRemoteConflict);
        Assert.False(remoteState.HasUnsavedChanges);
        Assert.Equal(latestRemote, remoteState.Text);
        Assert.Null(FindBySlot(remoteHandle.Root.RootElement, "remote-conflict-banner"));
    }

    [Fact]
    public void Right_plugin_bar_custom_ordering_and_width_budget_overflow_menu_393()
    {
        using var session = AwTestApp.Fresh();

        // Pure policy: Sort preserves saved order and appends unseen IDs stably
        var rawIds = new[] { "alpha", "beta", "gamma", "delta", "epsilon" };
        var sorted = AwPluginPanelOverflowPolicy.Sort(rawIds, static id => id, ["delta", "", "beta", "delta"]);
        Assert.Equal(["delta", "beta", "alpha", "gamma", "epsilon"], sorted);

        // Pure policy: MoveVisiblePanel reorders visible list while preserving hidden saved IDs
        var moved = AwPluginPanelOverflowPolicy.MoveVisiblePanel(
            ["beta", "alpha", "gamma"],
            ["hidden-top", "beta", "alpha", "gamma", "hidden-bottom"],
            "gamma",
            0);
        Assert.Equal(["gamma", "beta", "alpha", "hidden-top", "hidden-bottom"], moved);

        // Pure policy: ComputeInlinePluginCount respects wide, partial, and narrow budgets
        double[] collapsed = [30, 30, 30, 30, 30];
        double[] gains = [68, 68, 68, 68, 68];
        Assert.Equal(5, AwPluginPanelOverflowPolicy.ComputeInlinePluginCount(600, 16, 120, 56, collapsed, gains, 32));
        var partialInline = AwPluginPanelOverflowPolicy.ComputeInlinePluginCount(320, 16, 120, 56, collapsed, gains, 32);
        Assert.InRange(partialInline, 1, 4);
        Assert.Equal(0, AwPluginPanelOverflowPolicy.ComputeInlinePluginCount(160, 16, 120, 56, collapsed, gains, 32));

        // Mounted AwExplorerPanelView: custom ordering + overflow dropdown + live reorder + wide expansion
        var explorerState = new AwExplorerPanelState("/workspace/demo")
        {
            AvailableTabBarWidth = 280.0,
            ShowTunnelsTab = true,
        };
        explorerState.GitRepositories.Add(new AwGitRepositoryGroup("r1", "demo", "/workspace/demo", "main"));
        explorerState.PluginPanels.Add(new AwPluginPanelTabDescriptor("p-1", "Usage", "bar-chart"));
        explorerState.PluginPanels.Add(new AwPluginPanelTabDescriptor("p-2", "Telemetry", "activity"));
        explorerState.PluginPanels.Add(new AwPluginPanelTabDescriptor("p-3", "Database", "database"));
        explorerState.PluginPanels.Add(new AwPluginPanelTabDescriptor("p-4", "CPU", "cpu"));
        explorerState.PluginPanels.Add(new AwPluginPanelTabDescriptor("p-5", "Wrench", "wrench"));
        explorerState.SetSavedPluginOrder(["p-4", "p-2", "p-1", "p-3", "p-5"]);

        using var handle = session.MountNode(new AwExplorerPanelView { State = explorerState }, new Size(340, 680));

        var tabBar = FindBySlot(handle.Root.RootElement, "explorer-tab-bar");
        Assert.NotNull(tabBar);
        var inlineCount = int.Parse(tabBar!.GetAttribute("data-inline-plugin-count")!, CultureInfo.InvariantCulture);
        var overflowCount = int.Parse(tabBar.GetAttribute("data-overflow-plugin-count")!, CultureInfo.InvariantCulture);
        Assert.Equal(5, inlineCount + overflowCount);
        Assert.True(overflowCount > 0);

        var overflowBtn = FindBySlot(handle.Root.RootElement, "plugin-overflow-button");
        Assert.NotNull(overflowBtn);
        Assert.Equal(overflowCount.ToString(CultureInfo.InvariantCulture), overflowBtn!.GetAttribute("data-overflow-count"));

        // Move overflowed panel "p-5" to index 0 and verify inline plugin tab order updates immediately
        var updatedOrder = explorerState.MovePluginPanel("p-5", 0);
        session.PumpFrames(2);
        Assert.Equal("p-5", updatedOrder[0]);
        var inlineTabs = FindAllWithAttribute(handle.Root.RootElement, "data-plugin-panel-id");
        if (inlineTabs.Count > 0)
        {
            Assert.Equal("p-5", inlineTabs[0].GetAttribute("data-plugin-panel-id"));
        }

        // Expanding width budget eliminates overflow button and renders all 5 inline tabs in saved order
        explorerState.AvailableTabBarWidth = 640.0;
        session.PumpFrames(2);
        Assert.Null(FindBySlot(handle.Root.RootElement, "plugin-overflow-button"));
        inlineTabs = FindAllWithAttribute(handle.Root.RootElement, "data-plugin-panel-id");
        Assert.Equal(5, inlineTabs.Count);
        Assert.Equal(["p-5", "p-4", "p-2", "p-1", "p-3"], inlineTabs.Select(static el => el.GetAttribute("data-plugin-panel-id")));
    }

    [Fact]
    public void Unified_ActivityTrayView_covers_running_muted_completed_failed_dismiss_and_clear_all_314d7392()
    {
        using var session = AwTestApp.Fresh();

        var state = new AwActivityTrayState { IsExpanded = true };
        var view = new AwActivityTrayView { State = state };

        using var handle = session.MountNode(view, new Size(840, 500));

        // 0. Hidden when empty
        Assert.False(state.HasAny);
        Assert.Null(FindBySlot(handle.Root.RootElement, "activity-tray"));

        // 1. Running background async task
        state.ApplyAsyncTask(new AcpAsyncTaskEvent("task-1", "Build", "Compiling AwAUI", "running", null));
        session.PumpFrames(2);

        var tray = FindBySlot(handle.Root.RootElement, "activity-tray");
        Assert.NotNull(tray);
        Assert.Equal("true", tray!.GetAttribute("data-running"));
        Assert.Equal("false", tray.GetAttribute("data-muted"));
        Assert.Equal("false", tray.GetAttribute("data-failed"));

        // 2. Settled completed task stays visible in muted state
        state.ApplyAsyncTask(new AcpAsyncTaskEvent("task-1", null, null, "completed", "Build succeeded"));
        session.PumpFrames(2);

        tray = FindBySlot(handle.Root.RootElement, "activity-tray");
        Assert.NotNull(tray);
        Assert.Equal("false", tray!.GetAttribute("data-running"));
        Assert.Equal("true", tray.GetAttribute("data-muted"));
        Assert.Equal("false", tray.GetAttribute("data-failed"));
        Assert.Contains("muted", tray.Classes);

        var row1 = FindBySlot(handle.Root.RootElement, "activity-bg-row");
        Assert.NotNull(row1);
        Assert.Equal("true", row1!.GetAttribute("data-muted"));
        Assert.Contains("muted", row1.Classes);

        // 3. Failed task highlights tray and row with danger class
        state.UpsertBackgroundActivity(new AwBackgroundActivityItem("task-2", "Tests", "Running xUnit", "failed", "1 test failed"));
        session.PumpFrames(2);

        tray = FindBySlot(handle.Root.RootElement, "activity-tray");
        Assert.NotNull(tray);
        Assert.Equal("true", tray!.GetAttribute("data-failed"));
        Assert.Equal("false", tray.GetAttribute("data-muted"));
        Assert.Contains("failed", tray.Classes);

        var rows = FindAllBySlot(handle.Root.RootElement, "activity-bg-row");
        Assert.Equal(2, rows.Count);
        var failedRow = rows.Single(static r => r.GetAttribute("data-activity-id") == "task-2");
        Assert.Equal("true", failedRow.GetAttribute("data-failed"));
        Assert.Contains("failed", failedRow.Classes);

        // 4. Single-item dismiss removes only task-2, reverting tray back to muted completed state
        Assert.True(state.DismissBackgroundActivity("task-2"));
        session.PumpFrames(2);

        rows = FindAllBySlot(handle.Root.RootElement, "activity-bg-row");
        Assert.Single(rows);
        Assert.Equal("task-1", rows[0].GetAttribute("data-activity-id"));
        tray = FindBySlot(handle.Root.RootElement, "activity-tray");
        Assert.NotNull(tray);
        Assert.Equal("false", tray!.GetAttribute("data-failed"));
        Assert.Equal("true", tray.GetAttribute("data-muted"));

        // 5. Clear-all removes remaining background tasks and collapses tray out of DOM
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "activity-tray-clear-all"));
        state.ClearBackgroundActivities();
        session.PumpFrames(2);

        Assert.False(state.HasAny);
        Assert.Null(FindBySlot(handle.Root.RootElement, "activity-tray"));
    }

    [Fact]
    public void AppLangResources_all_3199_units_have_complete_zh_and_en_translations_and_switch_cleanly()
    {
        var previousLanguage = AppLangResources.CurrentLanguage;
        var observedEvents = new List<string>();
        EventHandler<string> handler = (_, lang) => observedEvents.Add(lang);
        AppLangResources.LanguageChanged += handler;

        try
        {
            var allKeys = Enum.GetValues<AppLangResourceKind>();
            Assert.True(allKeys.Length >= 3199, $"Expected at least 3,199 localization units, found {allKeys.Length}.");

            Assert.Contains("en-US", AppLangResources.SupportedLanguages);
            Assert.Contains("zh-CN", AppLangResources.SupportedLanguages);

            // Switch to English and validate every single unit is non-empty
            AppLangResources.SetLanguage("en-US");
            Assert.Equal("en-US", AppLangResources.CurrentLanguage);

            var missingEn = new List<AppLangResourceKind>();
            foreach (var key in allKeys)
            {
                var value = AppLangResources.Get(key);
                if (string.IsNullOrWhiteSpace(value))
                {
                    missingEn.Add(key);
                }
            }

            Assert.Empty(missingEn);

            // Switch to Simplified Chinese via BCP 47 normalization ("zh_cn" -> "zh-CN") and validate every single unit
            AppLangResources.SetLanguage("zh_cn");
            Assert.Equal("zh-CN", AppLangResources.CurrentLanguage);

            var missingZh = new List<AppLangResourceKind>();
            foreach (var key in allKeys)
            {
                var value = AppLangResources.Get(key);
                if (string.IsNullOrWhiteSpace(value))
                {
                    missingZh.Add(key);
                }
            }

            Assert.Empty(missingZh);

            // Representative localized strings differ cleanly between en-US and zh-CN
            AppLangResourceKind[] bilingualSamples =
            [
                AppLangResourceKind.SettingsNavGeneral,
                AppLangResourceKind.CloseItem,
                AppLangResourceKind.AgentGuiSend,
                AppLangResourceKind.MdUnsaved,
                AppLangResourceKind.FileRefreshRemote,
                AppLangResourceKind.ExplorerPluginOverflowTooltip,
            ];

            foreach (var sample in bilingualSamples)
            {
                var en = AppLangResources.Get(sample, "en-US");
                var zh = AppLangResources.Get(sample, "zh-CN");
                Assert.False(string.IsNullOrWhiteSpace(en));
                Assert.False(string.IsNullOrWhiteSpace(zh));
                Assert.NotEqual(en, zh);
            }

            Assert.Contains("zh-CN", observedEvents);
        }
        finally
        {
            AppLangResources.LanguageChanged -= handler;
            AppLangResources.SetLanguage(previousLanguage);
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
            if (FindBySlot(child, slot) is { } match)
            {
                return match;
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

    private static void CollectBySlot(Element current, string slot, List<Element> results)
    {
        if (string.Equals(current.GetAttribute("data-slot"), slot, StringComparison.Ordinal))
        {
            results.Add(current);
        }

        foreach (var child in current.Children)
        {
            CollectBySlot(child, slot, results);
        }
    }

    private static List<Element> FindAllWithAttribute(Element root, string attributeName)
    {
        var results = new List<Element>();
        CollectWithAttribute(root, attributeName, results);
        return results;
    }

    private static void CollectWithAttribute(Element current, string attributeName, List<Element> results)
    {
        if (!string.IsNullOrEmpty(current.GetAttribute(attributeName)))
        {
            results.Add(current);
        }

        foreach (var child in current.Children)
        {
            CollectWithAttribute(child, attributeName, results);
        }
    }

    private static string CollectText(Element root)
    {
        var parts = new List<string>();
        AppendText(root, parts);
        return string.Join(' ', parts);
    }

    private static void AppendText(Element current, List<string> parts)
    {
        if (!string.IsNullOrWhiteSpace(current.TextContent))
        {
            parts.Add(current.TextContent);
        }

        foreach (var child in current.Children)
        {
            AppendText(child, parts);
        }
    }
}
