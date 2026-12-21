using System.Text.Json.Nodes;
using AwA.Arc;
using AwAUI;
using AwAUI.Media;
using AwAUI.Platform;
using AwAUI.UI;
using AwAUI.WebView;
using Octopus.App.Explorer;
using Octopus.App.Files;
using Octopus.App.Plugins;
using Octopus.App.Preview;
using Octopus.App.RunConfigs;
using Octopus.Core.Projects;
using Octopus.Git;
using Xunit;

namespace Octopus.App.Tests;

public sealed class FilesExplorerPluginsTests
{
    [Fact]
    public async Task AwFileTabView_renders_code_editor_and_handles_remote_refresh_conflict_banner()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var localCache = Path.Combine(session.Paths.CacheDirectory, "remote", "Program.cs");
        var location = AwFileLocation.Remote(localCache, "/srv/app/Program.cs");
        using var state = new AwFileTabState(location);
        state.LoadCleanText("Console.WriteLine(\"v1\");\n");
        state.GitLineChanges = [new CodeEditorGitLineChange(1, 1, CodeEditorGitChangeKind.Modified)];

        var remoteVersion = "Console.WriteLine(\"v2-remote\");\n";
        state.RemoteRefreshHandler = _ => Task.FromResult(remoteVersion);

        var view = new AwFileTabView { State = state };
        using var handle = session.MountNode(view, new Size(960, 640));

        Assert.NotNull(FindByAttribute(handle.Root.RootElement, "data-slot", "file-tab-view"));
        Assert.NotNull(FindByAttribute(handle.Root.RootElement, "data-slot", "file-header-refresh"));
        Assert.Null(FindByAttribute(handle.Root.RootElement, "data-slot", "remote-conflict-banner"));
        Assert.NotNull(view.ActiveCodeEditor);
        Assert.Single(view.ActiveCodeEditor!.GetGitLineChanges());

        // Clean remote refresh applies seamlessly without showing the conflict banner.
        Assert.True(await state.RefreshRemoteAsync(ct));
        session.PumpFrames(2);
        Assert.Equal(remoteVersion, state.Text);
        Assert.False(state.HasUnsavedChanges);
        Assert.Null(FindByAttribute(handle.Root.RootElement, "data-slot", "remote-conflict-banner"));

        // Local edits make the tab dirty; a newer remote version triggers the conflict banner (#390).
        state.ApplyEditorText("Console.WriteLine(\"local-dirty\");\n");
        remoteVersion = "Console.WriteLine(\"v3-remote\");\n";
        Assert.True(await state.RefreshRemoteAsync(ct));
        session.PumpFrames(2);

        Assert.True(state.HasUnsavedChanges);
        Assert.True(state.HasRemoteConflict);
        Assert.NotNull(FindByAttribute(handle.Root.RootElement, "data-slot", "remote-conflict-banner"));
        Assert.NotNull(FindByAttribute(handle.Root.RootElement, "data-slot", "file-unsaved-badge"));

        // Keep Mine dismisses conflict while preserving dirty text.
        state.KeepMineOnConflict();
        session.PumpFrames(2);
        Assert.False(state.HasRemoteConflict);
        Assert.Equal("Console.WriteLine(\"local-dirty\");\n", state.Text);
        Assert.Null(FindByAttribute(handle.Root.RootElement, "data-slot", "remote-conflict-banner"));

        // Another remote change followed by Reload discards local edits and loads remote content.
        remoteVersion = "Console.WriteLine(\"v4-remote\");\n";
        Assert.True(await state.RefreshRemoteAsync(ct));
        state.ReloadFromRemoteConflict();
        session.PumpFrames(2);

        Assert.False(state.HasRemoteConflict);
        Assert.False(state.HasUnsavedChanges);
        Assert.Equal(remoteVersion, state.Text);
    }

    [Fact]
    public void AwFileTabView_dispatches_markdown_svg_and_video_with_aspect_fit()
    {
        using var session = AwTestApp.Fresh();

        // Markdown dispatch
        using var mdState = new AwFileTabState(AwFileLocation.Of("README.md"));
        mdState.LoadCleanText("# Octopus AwAUI\n\n```csharp\nvar x = 42;\n```\n");
        using (var mdHandle = session.MountNode(new AwFileTabView { State = mdState }, new Size(900, 600)))
        {
            var root = FindByAttribute(mdHandle.Root.RootElement, "data-slot", "file-tab-view");
            Assert.NotNull(root);
            Assert.Equal("markdown", root!.GetAttribute("data-file-kind"));
            Assert.NotNull(FindByAttribute(mdHandle.Root.RootElement, "data-slot", "markdown-preview"));
        }

        // SVG dispatch via AwAUI.Svg
        using var svgState = new AwFileTabState(AwFileLocation.Of("logo.svg"));
        svgState.LoadCleanText("<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 24 24\"><circle cx=\"12\" cy=\"12\" r=\"10\" /></svg>");
        using (var svgHandle = session.MountNode(new AwFileTabView { State = svgState }, new Size(900, 600)))
        {
            var root = FindByAttribute(svgHandle.Root.RootElement, "data-slot", "file-tab-view");
            Assert.Equal("svg", root?.GetAttribute("data-file-kind"));
            Assert.NotNull(FindByAttribute(svgHandle.Root.RootElement, "data-slot", "svg-preview"));
        }

        // Video dispatch via AwAUI.Media.Video + HeadlessMediaBackend + aspect-ratio container
        var mediaBackend = new HeadlessMediaBackend
        {
            DefaultVideoSize = new MediaVideoSize(1920, 1080),
        };
        using var videoState = new AwFileTabState(AwFileLocation.Of("demo.mp4"))
        {
            MediaSource = MediaSource.FromUri(new Uri("https://example.invalid/demo.mp4")),
            MediaBackend = mediaBackend,
            VideoPixelWidth = 1920,
            VideoPixelHeight = 1080,
        };
        var videoView = new AwFileTabView
        {
            State = videoState,
            VideoViewportWidth = 640f,
            VideoViewportHeight = 480f,
        };
        using (var videoHandle = session.MountNode(videoView, new Size(900, 600)))
        {
            var preview = FindByAttribute(videoHandle.Root.RootElement, "data-slot", "video-preview");
            Assert.NotNull(preview);
            Assert.Equal("640x360", preview!.GetAttribute("data-aspect-fit"));
            Assert.NotNull(FindByAttribute(videoHandle.Root.RootElement, "data-slot", "video-aspect-box"));
            Assert.NotNull(videoView.ActiveVideoPlayer);
        }
    }

    [Fact]
    public void AwDiffTabView_renders_diff_editor_pr_review_drawer_and_inline_ai_bar()
    {
        using var session = AwTestApp.Fresh();

        var original = "public sealed class Greeter\n{\n    public string Hello() => \"hi\";\n}\n";
        var modified = "public sealed class Greeter\n{\n    public string Hello(string name) => $\"hello {name}\";\n}\n";

        var diffState = new AwDiffTabState(AwFileLocation.Of("src/Greeter.cs"), original, modified)
        {
            IsReadOnly = false,
            HasActivePrReview = true,
            IsPrReviewOpen = true,
            ShowInlineAiReviewBar = true,
            InlineAiPromptSummary = "Add name parameter",
        };
        diffState.NewCommentLineText = "3";
        diffState.NewCommentBody = "Looks cleaner with interpolation.";
        Assert.True(diffState.AddPendingReviewComment("Reviewer"));

        var accepted = false;
        diffState.OnAcceptInlineAi = () => accepted = true;

        var diffView = new AwDiffTabView { State = diffState };
        using var handle = session.MountNode(diffView, new Size(1100, 680));

        var root = FindByAttribute(handle.Root.RootElement, "data-slot", "diff-tab-view");
        Assert.NotNull(root);
        Assert.Equal("side-by-side", root!.GetAttribute("data-diff-mode"));
        Assert.NotNull(FindByAttribute(handle.Root.RootElement, "data-slot", "inline-ai-diff-bar"));
        Assert.NotNull(FindByAttribute(handle.Root.RootElement, "data-slot", "pr-review-drawer"));
        Assert.NotNull(FindByAttribute(handle.Root.RootElement, "data-slot", "pr-review-comment"));
        Assert.NotNull(diffView.ActiveDiffEditor);

        // Toggle to inline diff mode and verify re-render.
        diffState.RenderSideBySide = false;
        session.PumpFrames(2);
        root = FindByAttribute(handle.Root.RootElement, "data-slot", "diff-tab-view");
        Assert.Equal("inline", root?.GetAttribute("data-diff-mode"));

        // Verify diff navigation and review submission hooks.
        _ = diffView.GoToNextDiff();
        _ = diffView.GoToPreviousDiff();
        AwPrReviewVerdict? verdict = null;
        diffState.OnSubmitPrReview = (v, _, _) => verdict = v;
        diffState.SubmitPrReview(AwPrReviewVerdict.Approve);
        Assert.Equal(AwPrReviewVerdict.Approve, verdict);

        diffState.OnAcceptInlineAi();
        Assert.True(accepted);
    }

    [Fact]
    public async Task AwWebPreviewTabView_enforces_AutoFreezeOnOverlay_active_browsing_and_html_file_actions()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var projectDir = Path.Combine(session.Paths.Root, "demo-web");
        var htmlDir = Path.Combine(projectDir, "dist");
        Directory.CreateDirectory(htmlDir);
        var htmlFile = Path.Combine(htmlDir, "index.html");
        File.WriteAllText(htmlFile, "<!doctype html><html><body><h1>Octopus Preview</h1></body></html>");

        var webBackend = new HeadlessWebViewBackend();
        string? revealedPath = null;
        using var previewState = new AwWebPreviewTabState(
            localFilePath: htmlFile,
            projectRoot: projectDir,
            backend: webBackend,
            clipboard: session.PlatformServices.Clipboard,
            launcher: session.PlatformServices.Launcher)
        {
            RevealInFileManagerHandler = path => revealedPath = path,
        };

        var previewView = new AwWebPreviewTabView { State = previewState };
        using var handle = session.MountNode(previewView, new Size(1024, 700));

        // Unconditional AutoFreezeOnOverlay == true (zero airspace occlusion #408).
        Assert.True(previewView.IsAutoFreezeOnOverlayEnabled);
        Assert.NotNull(previewView.ActiveWebView);
        Assert.True(previewView.ActiveWebView!.AutoFreezeOnOverlay);
        Assert.True(previewState.Controller.AutoFreezeOnOverlay);
        Assert.NotNull(FindByAttribute(handle.Root.RootElement, "data-slot", "html-preview-file-badge"));
        Assert.NotNull(FindByAttribute(handle.Root.RootElement, "data-slot", "html-preview-file-actions"));

        // HTML preview file actions (#408): copy full path, copy relative path, reveal in file manager.
        var fullCopied = await previewState.CopyFilePathAsync(ct);
        Assert.Equal(Path.GetFullPath(htmlFile), fullCopied);
        Assert.Equal(Path.GetFullPath(htmlFile), await session.PlatformServices.Clipboard.GetTextAsync(ct));

        var relCopied = await previewState.CopyRelativePathAsync(ct);
        Assert.Equal("dist/index.html", relCopied);
        Assert.Equal("dist/index.html", await session.PlatformServices.Clipboard.GetTextAsync(ct));

        Assert.True(await previewState.RevealInFileManagerAsync(ct));
        Assert.Equal(Path.GetFullPath(htmlFile), revealedPath);

        // Active HTTP(S) browsing (#387) and DevTools call.
        Assert.True(previewState.NavigateToInput("https://octoterm.si/docs"));
        session.PumpFrames(2);
        Assert.Equal("https://octoterm.si/docs", previewState.CurrentUrl);
        Assert.False(previewState.HasPolicyError);

        previewState.OpenDevTools();

        // Active file:// browsing (#387).
        Assert.True(previewState.NavigateToInput(new Uri(htmlFile).AbsoluteUri));
        session.PumpFrames(2);
        Assert.True(previewState.IsLocalHtmlFile);
        Assert.False(previewState.HasPolicyError);

        // Blocked scheme displays policy alert.
        Assert.False(previewState.NavigateToInput("javascript:alert(1)"));
        session.PumpFrames(2);
        Assert.True(previewState.HasPolicyError);
        Assert.NotNull(FindByAttribute(handle.Root.RootElement, "data-slot", "web-preview-policy-alert"));

        // HeadlessWebViewBackend recorded the created instance and DevTools call.
        Assert.NotEmpty(webBackend.Instances);
        Assert.True(webBackend.Instances[0].OpenDevToolsCount >= 1);
    }

    [Fact]
    public void AwExplorerPanelView_renders_multi_git_repositories_and_plugin_bar_ordering_overflow()
    {
        using var session = AwTestApp.Fresh();

        var explorerState = new AwExplorerPanelState("/workspace/monorepo")
        {
            AvailableTabBarWidth = 280.0,
            ShowTunnelsTab = true,
        };

        // Populate File Tree (#407 drag-to-session attribute).
        var srcDir = new AwFileTreeNode("/workspace/monorepo/src", "src", "src", isDirectory: true, depth: 0) { IsExpanded = true };
        srcDir.Children.Add(new AwFileTreeNode("/workspace/monorepo/src/App.cs", "App.cs", "src/App.cs", isDirectory: false, depth: 1, gitStatusLetter: "M"));
        explorerState.RootFiles.Add(srcDir);

        // Populate multiple Git repositories (#362).
        var repoA = new AwGitRepositoryGroup("repo-root", "monorepo", "/workspace/monorepo", "main");
        repoA.UnstagedChanges.Add(new GitChange("src/App.cs", "/workspace/monorepo/src/App.cs", GitChangeKind.Modified, IsStaged: false));
        var repoB = new AwGitRepositoryGroup("repo-sub", "packages/sdk", "/workspace/monorepo/packages/sdk", "feat/awaui");
        repoB.StagedChanges.Add(new GitChange("Sdk.cs", "/workspace/monorepo/packages/sdk/Sdk.cs", GitChangeKind.Added, IsStaged: true));
        explorerState.GitRepositories.Add(repoA);
        explorerState.GitRepositories.Add(repoB);

        // Populate 4 plugin tabs so narrow width forces inline + overflow split (#393).
        explorerState.PluginPanels.Add(new AwPluginPanelTabDescriptor("p-usage", "Usage", "bar-chart", "octopus.usage"));
        explorerState.PluginPanels.Add(new AwPluginPanelTabDescriptor("p-telemetry", "Telemetry", "activity", "octopus.telemetry"));
        explorerState.PluginPanels.Add(new AwPluginPanelTabDescriptor("p-docker", "Docker", "box", "octopus.docker"));
        explorerState.PluginPanels.Add(new AwPluginPanelTabDescriptor("p-notes", "Notes", "file-text", "octopus.notes"));
        explorerState.SetSavedPluginOrder(["p-notes", "p-usage", "p-telemetry", "p-docker"]);

        var ordered = explorerState.GetOrderedPluginPanels();
        Assert.Equal(["p-notes", "p-usage", "p-telemetry", "p-docker"], ordered.Select(static p => p.Id));

        var (inlinePlugins, overflowPlugins) = explorerState.SplitPluginPanels();
        Assert.True(overflowPlugins.Count > 0, "Expected overflow plugin tabs when width budget is constrained.");
        Assert.Equal(4, inlinePlugins.Count + overflowPlugins.Count);

        // Switch to Git tab and verify both repositories render simultaneously (#362).
        explorerState.SelectBuiltInTab(AwExplorerTabKind.Git);
        var explorerView = new AwExplorerPanelView { State = explorerState };
        using var handle = session.MountNode(explorerView, new Size(340, 720));

        var gitView = FindByAttribute(handle.Root.RootElement, "data-slot", "git-repositories-view");
        Assert.NotNull(gitView);
        Assert.Equal("2", gitView!.GetAttribute("data-repo-count"));
        var repoGroups = FindAllByAttribute(handle.Root.RootElement, "data-slot", "git-repo-group");
        Assert.Equal(2, repoGroups.Count);
        Assert.NotNull(FindByAttribute(handle.Root.RootElement, "data-slot", "plugin-overflow-button"));

        // Stage & commit on repoA.
        Assert.True(repoA.StageChange("src/App.cs"));
        repoA.CommitMessage = "feat: migrate explorer";
        var commit = repoA.CommitStaged();
        Assert.NotNull(commit);
        Assert.Empty(repoA.StagedChanges);
        Assert.Single(repoA.RecentCommits);

        // Reorder plugin panel (#393) and verify new order persists.
        var reordered = explorerState.MovePluginPanel("p-docker", 0);
        Assert.Equal("p-docker", reordered[0]);
        Assert.Equal("p-docker", explorerState.GetOrderedPluginPanels()[0].Id);

        // Switch to Files tab and verify draggable file rows (#407).
        explorerState.SelectBuiltInTab(AwExplorerTabKind.Files);
        session.PumpFrames(2);
        var draggableRows = FindAllByAttribute(handle.Root.RootElement, "data-draggable", "true");
        Assert.Equal(2, draggableRows.Count);
    }

    [Fact]
    public void AwRunConfigsView_lists_runs_and_edits_configurations()
    {
        using var session = AwTestApp.Fresh();

        var state = new AwRunConfigsState("/workspace/octopus");
        var started = new List<string>();
        var stopped = new List<string>();
        state.OnStartConfiguration = (cfg, _) => started.Add(cfg.Id);
        state.OnStopConfiguration = cfg => stopped.Add(cfg.Id);
        state.Configurations.Add(new ProjectRunConfiguration
        {
            Id = "dev",
            Name = "Dev Server",
            Command = "dotnet run --project src/Octopus.App",
        });

        var view = new AwRunConfigsView { State = state };
        using var handle = session.MountNode(view, new Size(420, 540));

        Assert.NotNull(FindByAttribute(handle.Root.RootElement, "data-slot", "run-configs-view"));
        Assert.Single(FindAllByAttribute(handle.Root.RootElement, "data-slot", "run-config-card"));

        // Start & stop toggle
        Assert.True(state.ToggleRun("dev"));
        session.PumpFrames(2);
        Assert.True(state.IsRunning("dev"));
        Assert.Single(started, "dev");
        Assert.NotNull(FindByAttribute(handle.Root.RootElement, "data-slot", "run-config-running-badge"));

        Assert.True(state.ToggleRun("dev"));
        session.PumpFrames(2);
        Assert.False(state.IsRunning("dev"));
        Assert.Single(stopped, "dev");

        // Add new config via inline edit form
        state.StartAdd();
        session.PumpFrames(2);
        Assert.NotNull(FindByAttribute(handle.Root.RootElement, "data-slot", "run-config-edit-form"));
        state.EditName = "Tests";
        state.EditCommand = "dotnet test";
        state.AddEnvRow(isSecret: true);
        state.EditEnvRows[0].Key = "API_TOKEN";
        Assert.True(state.SaveEdit());
        session.PumpFrames(2);

        Assert.Equal(2, state.Configurations.Count);
        Assert.Contains("API_TOKEN", state.Configurations[1].SecretEnvKeys ?? []);
    }

    [Fact]
    public void AwPluginUiRenderer_renders_declarative_arc_and_charts_tree_and_bridges_editor_decorations()
    {
        using var session = AwTestApp.Fresh();
        var sink = new RecordingPluginEventSink();

        var tree = JsonNode.Parse("""
        {
          "t": "Column",
          "p": { "gap": 2, "padding": 2 },
          "c": [
            {
              "t": "Card",
              "c": [
                { "t": "Stat", "p": { "label": "Tokens", "value": "12.4k", "delta": "+8%" } },
                { "t": "Badge", "p": { "text": "Live", "tone": "success", "dot": true } },
                { "t": "Button", "p": { "label": "Refresh", "variant": "primary", "onClick": { "$h": "h-refresh" } } }
              ]
            },
            {
              "t": "BarChart",
              "p": {
                "title": "Daily Cost",
                "width": 300,
                "height": 140,
                "data": [
                  { "label": "Mon", "value": 12 },
                  { "label": "Tue", "value": 19 }
                ]
              }
            },
            {
              "t": "LineChart",
              "p": {
                "title": "Latency",
                "width": 300,
                "height": 140,
                "points": [10, 14, 9, 12]
              }
            },
            {
              "t": "UnknownFutureWidget",
              "p": {}
            }
          ]
        }
        """);

        var panelHost = new AwPluginPanelHost
        {
            PanelId = "octopus.telemetry.panel",
            Title = "Session Telemetry",
            Tree = tree,
            EventSink = sink,
        };

        using (var panelHandle = session.MountNode(panelHost, new Size(520, 680)))
        {
            Assert.NotNull(FindByAttribute(panelHandle.Root.RootElement, "data-slot", "plugin-panel-host"));
            Assert.NotNull(FindByAttribute(panelHandle.Root.RootElement, "data-plugin-type", "Card"));
            Assert.NotNull(FindByAttribute(panelHandle.Root.RootElement, "data-plugin-type", "BarChart"));
            Assert.NotNull(FindByAttribute(panelHandle.Root.RootElement, "data-plugin-type", "LineChart"));
            Assert.NotNull(FindByAttribute(panelHandle.Root.RootElement, "data-slot", "plugin-ui-placeholder"));
        }

        // Verify AwPluginTextEditorBridge maps git-gutter & breakpoint decorations onto CodeEditor (#356).
        using var fileState = new AwFileTabState(AwFileLocation.Of("src/Demo.cs"));
        fileState.LoadCleanText("line 1\nline 2\nline 3\nline 4\n");
        using var bridge = new AwPluginTextEditorBridge();

        var fileView = new AwFileTabView
        {
            State = fileState,
            OnCodeEditorReady = editor => bridge.RegisterEditor("ed-1", editor),
        };
        using (var edHandle = session.MountNode(fileView, new Size(800, 500)))
        {
            Assert.NotNull(fileView.ActiveCodeEditor);
            bridge.SetGitGutterDecorations("ed-1", "octopus.git-gutter",
            [
                new AwPluginGutterChange(2, 3, CodeEditorGitChangeKind.Added),
                new AwPluginGutterChange(4, 4, CodeEditorGitChangeKind.Modified),
            ]);
            bridge.SetBreakpointDecorations("ed-1", "octopus.debugger",
            [
                new AwPluginBreakpointDecoration(2, CodeEditorBreakpointVisualState.Verified, "BP1"),
            ]);

            var appliedGit = fileView.ActiveCodeEditor!.GetGitLineChanges();
            Assert.Equal(2, appliedGit.Count);
            Assert.Equal(CodeEditorGitChangeKind.Added, appliedGit[0].Kind);
            Assert.True(fileView.ActiveCodeEditor.ShowGlyphMargin);
            Assert.Single(fileView.ActiveCodeEditor.BreakpointMarkers);

            bridge.ClearPluginDecorations("octopus.git-gutter");
            Assert.Empty(fileView.ActiveCodeEditor.GetGitLineChanges());
        }

        // Verify AwPluginWebviewHost enforces AutoFreezeOnOverlay == true, plus StatusBar, ToastBody, and CustomEditorView.
        var pluginWebBackend = new HeadlessWebViewBackend();
        var webHost = new AwPluginWebviewHost
        {
            PluginId = "octopus.diagram",
            ViewId = "diagram-preview",
            Html = "<html><body>Plugin WebView</body></html>",
            Backend = pluginWebBackend,
        };
        using (var webHandle = session.MountNode(webHost, new Size(640, 420)))
        {
            Assert.True(webHost.IsAutoFreezeOnOverlayEnabled);
            Assert.NotNull(webHost.ActiveWebView);
            Assert.True(webHost.ActiveWebView!.AutoFreezeOnOverlay);
        }

        var statusBar = new AwPluginStatusBar
        {
            Items =
            [
                new AwPluginStatusBarItem("usage", "octopus.usage", "$0.42", IconName: "gauge"),
                new AwPluginStatusBarItem("branch", "octopus.git", "main", IconName: "git-branch", Alignment: AwPluginStatusBarAlignment.Left),
            ],
        };
        using (var statusHandle = session.MountNode(statusBar, new Size(640, 48)))
        {
            Assert.Equal(2, FindAllByAttribute(statusHandle.Root.RootElement, "data-slot", "plugin-status-bar-item").Count);
        }

        var toastBody = new AwPluginToastBody
        {
            PluginId = "octopus.usage",
            Title = "Usage Alert",
            Description = "Quota reached 80%.",
            Tone = ToastTone.Warning,
            CustomBodyTree = JsonNode.Parse("""{ "t": "Badge", "p": { "text": "80%", "tone": "warning" } }"""),
            EventSink = sink,
        };
        using (var toastHandle = session.MountNode(toastBody, new Size(420, 160)))
        {
            Assert.NotNull(FindByAttribute(toastHandle.Root.RootElement, "data-slot", "plugin-toast-body"));
            Assert.NotNull(FindByAttribute(toastHandle.Root.RootElement, "data-slot", "plugin-toast-custom-content"));
        }

        var customEditor = new AwPluginCustomEditorView
        {
            PluginId = "octopus.csv",
            EditorType = "csv-table",
            Location = AwFileLocation.Of("data/metrics.csv"),
            HasUnsavedChanges = true,
            DeclarativeTree = JsonNode.Parse("""{ "t": "Text", "p": { "text": "CSV Table Body" } }"""),
            EventSink = sink,
        };
        using (var customHandle = session.MountNode(customEditor, new Size(640, 400)))
        {
            Assert.NotNull(FindByAttribute(customHandle.Root.RootElement, "data-slot", "plugin-custom-editor"));
            Assert.NotNull(FindByAttribute(customHandle.Root.RootElement, "data-slot", "file-unsaved-badge"));
        }
    }

    [Fact]
    public void AwGitRepositoriesView_renders_loading_busy_spinners_and_dismissible_status_banner()
    {
        using var session = AwTestApp.Fresh();

        // 1. Initial empty loading state shows centered Git loading spinner.
        var explorerState = new AwExplorerPanelState("/workspace/git-demo")
        {
            ActiveTab = AwExplorerTabKind.Git,
            IsLoadingGit = true,
        };
        var explorerView = new AwExplorerPanelView { State = explorerState };
        using var handle = session.MountNode(explorerView, new Size(340, 640));

        var gitView = FindByAttribute(handle.Root.RootElement, "data-slot", "git-repositories-view");
        Assert.NotNull(gitView);
        Assert.Equal("true", gitView!.GetAttribute("data-loading"));
        Assert.NotNull(FindByAttribute(handle.Root.RootElement, "data-slot", "explorer-git-loading"));

        // 2. Populate repository and verify busy spinners for commit, pull, and push actions.
        var repo = new AwGitRepositoryGroup("repo-main", "git-demo", "/workspace/git-demo", "main");
        repo.StagedChanges.Add(new GitChange("Program.cs", "/workspace/git-demo/Program.cs", GitChangeKind.Modified, IsStaged: true));
        repo.CommitMessage = "feat: spinner check";
        explorerState.GitRepositories.Add(repo);
        explorerState.IsLoadingGit = false;
        session.PumpFrames(2);

        Assert.Null(FindByAttribute(handle.Root.RootElement, "data-slot", "explorer-git-loading"));

        repo.IsBusy = true;
        repo.BusyAction = "commit";
        session.PumpFrames(2);
        var commitBtn = FindByAttribute(handle.Root.RootElement, "data-slot", "git-commit-btn");
        Assert.NotNull(commitBtn);
        Assert.Equal("commit", commitBtn!.GetAttribute("data-busy-action"));

        repo.BusyAction = "pull";
        session.PumpFrames(2);
        var pullBtn = FindByAttribute(handle.Root.RootElement, "data-slot", "git-pull-btn");
        Assert.NotNull(pullBtn);
        Assert.Equal("pull", pullBtn!.GetAttribute("data-busy-action"));

        repo.BusyAction = "push";
        session.PumpFrames(2);
        var pushBtn = FindByAttribute(handle.Root.RootElement, "data-slot", "git-push-btn");
        Assert.NotNull(pushBtn);
        Assert.Equal("push", pushBtn!.GetAttribute("data-busy-action"));

        // 3. Inline success banner renders with success tone.
        repo.IsBusy = false;
        repo.BusyAction = null;
        repo.StatusIsError = false;
        repo.StatusMessage = "Commit · abc1234";
        session.PumpFrames(2);

        var statusBanner = FindByAttribute(handle.Root.RootElement, "data-slot", "git-repo-status");
        Assert.NotNull(statusBanner);
        Assert.Equal("success", statusBanner!.GetAttribute("data-status-tone"));

        // 4. Inline error banner renders with error tone and dismiss button clears it.
        repo.StatusIsError = true;
        repo.StatusMessage = "Authentication failed";
        session.PumpFrames(2);

        statusBanner = FindByAttribute(handle.Root.RootElement, "data-slot", "git-repo-status");
        Assert.NotNull(statusBanner);
        Assert.Equal("error", statusBanner!.GetAttribute("data-status-tone"));

        var dismissBtn = FindByAttribute(handle.Root.RootElement, "data-slot", "git-repo-status-dismiss");
        Assert.NotNull(dismissBtn);
        ClickElement(handle, dismissBtn!);

        Assert.Null(repo.StatusMessage);
        Assert.False(repo.StatusIsError);
        Assert.Null(FindByAttribute(handle.Root.RootElement, "data-slot", "git-repo-status"));
    }

    [Fact]
    public void AwSessionsPanelView_renders_loading_spinner_when_loading()
    {
        using var session = AwTestApp.Fresh();

        var sessionsState = new AwSessionsPanelState { IsLoading = true };
        var view = new AwSessionsPanelView { State = sessionsState };
        using var handle = session.MountNode(view, new Size(340, 560));

        Assert.NotNull(FindByAttribute(handle.Root.RootElement, "data-slot", "sessions-loading"));
        var refreshBtn = FindByAttribute(handle.Root.RootElement, "data-slot", "sessions-refresh-btn");
        Assert.NotNull(refreshBtn);
        Assert.Equal("true", refreshBtn!.GetAttribute("data-loading"));
        Assert.Null(FindByAttribute(handle.Root.RootElement, "data-slot", "sessions-empty-state"));

        sessionsState.IsLoading = false;
        session.PumpFrames(2);

        Assert.Null(FindByAttribute(handle.Root.RootElement, "data-slot", "sessions-loading"));
        refreshBtn = FindByAttribute(handle.Root.RootElement, "data-slot", "sessions-refresh-btn");
        Assert.NotNull(refreshBtn);
        Assert.Equal("false", refreshBtn!.GetAttribute("data-loading"));
        Assert.NotNull(FindByAttribute(handle.Root.RootElement, "data-slot", "sessions-empty-state"));
    }

    [Fact]
    public void AwFileTreeView_and_AwSearchPanelView_render_loading_spinners()
    {
        using var session = AwTestApp.Fresh();

        var explorerState = new AwExplorerPanelState("/workspace/loading-demo")
        {
            ActiveTab = AwExplorerTabKind.Files,
            IsLoadingFiles = true,
        };
        var explorerView = new AwExplorerPanelView { State = explorerState };
        using var handle = session.MountNode(explorerView, new Size(340, 600));

        // 1. Empty Files tree with IsLoading = true renders explorer-files-loading spinner.
        Assert.NotNull(FindByAttribute(handle.Root.RootElement, "data-slot", "explorer-files-loading"));

        // 2. Non-empty Files tree with IsLoading = true spins the refresh button instead.
        explorerState.RootFiles.Add(new AwFileTreeNode("/workspace/loading-demo/README.md", "README.md", "README.md", isDirectory: false));
        session.PumpFrames(2);

        Assert.Null(FindByAttribute(handle.Root.RootElement, "data-slot", "explorer-files-loading"));
        var refreshBtn = FindByAttribute(handle.Root.RootElement, "data-slot", "file-tree-refresh");
        Assert.NotNull(refreshBtn);
        Assert.Equal("true", refreshBtn!.GetAttribute("data-loading"));

        explorerState.IsLoadingFiles = false;
        session.PumpFrames(2);
        refreshBtn = FindByAttribute(handle.Root.RootElement, "data-slot", "file-tree-refresh");
        Assert.Equal("false", refreshBtn!.GetAttribute("data-loading"));

        // 3. Search tab with IsSearching = true renders explorer-search-loading spinner.
        explorerState.SelectBuiltInTab(AwExplorerTabKind.Search);
        explorerState.SearchQuery = "ProgressRing";
        explorerState.IsSearching = true;
        session.PumpFrames(2);

        var searchView = FindByAttribute(handle.Root.RootElement, "data-slot", "search-panel-view");
        Assert.NotNull(searchView);
        Assert.Equal("true", searchView!.GetAttribute("data-searching"));
        Assert.NotNull(FindByAttribute(handle.Root.RootElement, "data-slot", "explorer-search-loading"));

        explorerState.IsSearching = false;
        session.PumpFrames(2);
        Assert.Null(FindByAttribute(handle.Root.RootElement, "data-slot", "explorer-search-loading"));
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

    private static Element? FindByAttribute(Element root, string name, string expectedValue)
    {
        if (string.Equals(root.GetAttribute(name), expectedValue, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindByAttribute(child, name, expectedValue) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static List<Element> FindAllByAttribute(Element root, string name, string expectedValue)
    {
        var matches = new List<Element>();
        Collect(root, name, expectedValue, matches);
        return matches;

        static void Collect(Element node, string attrName, string attrVal, List<Element> output)
        {
            if (string.Equals(node.GetAttribute(attrName), attrVal, StringComparison.Ordinal))
            {
                output.Add(node);
            }

            foreach (var child in node.Children)
            {
                Collect(child, attrName, attrVal, output);
            }
        }
    }

    private sealed class RecordingPluginEventSink : IAwPluginUiEventSink
    {
        public List<(string HandlerId, JsonArray Args)> Fired { get; } = [];
        public List<(string CommandId, JsonArray Args)> Commands { get; } = [];

        public void Fire(string handlerId, JsonArray args) => Fired.Add((handlerId, args));

        public void ExecuteCommand(string commandId, JsonArray args) => Commands.Add((commandId, args));

        public Task<string?> PickPathAsync(bool folder, string? title) => Task.FromResult<string?>("/tmp/picked");
    }
}
