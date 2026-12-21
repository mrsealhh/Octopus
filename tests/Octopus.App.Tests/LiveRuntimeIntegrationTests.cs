using System.Diagnostics;
using AwA.Arc;
using AwA.Arc.Fonts;
using AwAUI.Desktop;
using AwAUI.Headless;
using AwAUI.Platform;
using AwAUI.Render;
using AwAUI.Text;
using AwAUI.UI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Octopus.App.Appearance;
using Octopus.App.Appearance.Overlays;
using Octopus.App.Bots.Live;
using Octopus.App.Composition;
using Octopus.App.Dialogs;
using Octopus.App.Explorer;
using Octopus.App.Files;
using Octopus.App.Files.Live;
using Octopus.App.Platform;
using Octopus.App.Plugins;
using Octopus.App.Plugins.Live;
using Octopus.App.Preview;
using Octopus.App.Remote;
using Octopus.App.Runtime;
using Octopus.App.Shell;
using Octopus.App.Sidebar;
using Octopus.App.Terminals;
using Octopus.App.Workspace;
using Octopus.App.Bots;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Plugins.Customizations;
using Octopus.Plugins.Jaunt;
using Octopus.Plugins.Security;
using Octopus.Ssh;
using Octopus.Storage;
using Octopus.Terminal;
using Octopus.Terminal.MiniPty;
using Xunit;

namespace Octopus.App.Tests;

public sealed class LiveRuntimeIntegrationTests
{
    [Fact]
    public async Task LiveRuntime_persists_projects_scans_real_git_and_files_and_opens_code_diff_and_preview_tabs()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new IsolatedHostEnv();
        var projectDir = CreateSampleGitProject(env.Root, "demo-repo");

        try
        {
            env.ConfigureHost();
            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            await runtime.InitializeAsync(ct);

            // 1. Add project -> persists to isolated projects.json (never ~/.octopus) and refreshes Sidebar
            var project = await runtime.AddProjectAsync(projectDir, "Demo Repo", activate: true, ct);
            Assert.Equal("Demo Repo", project.Name);
            Assert.Single(runtime.SidebarState.Projects);
            Assert.Equal(project.Id, runtime.SidebarState.CurrentProject?.Id);
            Assert.True(File.Exists(Path.Combine(env.Paths.DataDirectory, "projects.json")));

            // 2. Explorer scans real local files and real Git repository status
            Assert.Contains(runtime.ExplorerState.RootFiles, static n => n.Name == "Program.cs");
            Assert.Contains(runtime.ExplorerState.RootFiles, static n => n.Name == "README.md");
            Assert.Contains(runtime.ExplorerState.RootFiles, static n => n.Name == "index.html");
            Assert.True(runtime.ExplorerState.HasGitRepositories);

            var repo = Assert.Single(runtime.ExplorerState.GitRepositories);
            Assert.False(string.IsNullOrWhiteSpace(repo.Branch));
            Assert.Contains(repo.UnstagedChanges, static c => c.Path == "Program.cs");
            Assert.Contains(repo.UnstagedChanges, static c => c.Path == "notes.txt");
            Assert.NotEmpty(repo.RecentCommits);

            // 3. Real content search via IFileSearchService
            await runtime.SearchInProjectAsync("HelloAwAUI", ct);
            Assert.Contains(runtime.ExplorerState.SearchResults, static g => g.RelativePath == "Program.cs");

            // 4. Open real local code file tab -> reads real disk content and saves edits back to disk
            var programPath = Path.Combine(projectDir, "Program.cs");
            var filePane = runtime.OpenFileTab(programPath);
            Assert.NotNull(filePane);
            var fileView = Assert.IsType<AwFileTabView>(filePane!.Content);
            Assert.Contains("HelloAwAUI", fileView.State.Text, StringComparison.Ordinal);
            Assert.False(fileView.State.HasUnsavedChanges);

            fileView.State.ApplyEditorText(fileView.State.Text + "\n// Saved from AwAUI\n");
            Assert.True(fileView.State.HasUnsavedChanges);
            Assert.True(await fileView.State.SaveAsync(ct));
            Assert.False(fileView.State.HasUnsavedChanges);
            Assert.Contains("Saved from AwAUI", await File.ReadAllTextAsync(programPath, ct), StringComparison.Ordinal);

            // 5. Open real Git diff tab
            var programChange = repo.UnstagedChanges.First(static c => c.Path == "Program.cs");
            var diffPane = await runtime.OpenGitDiffTabAsync(repo.RootPath, programChange, ct);
            Assert.NotNull(diffPane);
            var diffView = Assert.IsType<AwDiffTabView>(diffPane!.Content);
            Assert.Contains("InitialVersion", diffView.State.OriginalText, StringComparison.Ordinal);
            Assert.Contains("HelloAwAUI", diffView.State.ModifiedText, StringComparison.Ordinal);

            // 6. Open real HTML preview tab -> AutoFreezeOnOverlay unconditionally true
            var htmlPath = Path.Combine(projectDir, "index.html");
            var previewPane = runtime.OpenWebPreviewTab(localFilePath: htmlPath);
            Assert.NotNull(previewPane);
            var previewView = Assert.IsType<AwWebPreviewTabView>(previewPane!.Content);
            Assert.True(previewView.IsAutoFreezeOnOverlayEnabled);
            Assert.True(previewView.State.IsLocalHtmlFile);
            Assert.Equal("index.html", previewView.State.LocalFileName);

            // 7. Create a real Git branch worktree and verify sidebar updates
            var worktree = await runtime.CreateWorktreeAsync(
                project.Id,
                "feat/live-wiring",
                baseBranch: repo.Branch,
                cancellationToken: ct);
            Assert.NotNull(worktree);
            Assert.True(Directory.Exists(worktree!.Path));
            Assert.Contains(
                runtime.SidebarState.GetWorkspaces(project.Id),
                ws => string.Equals(ws.DisplayName, "feat/live-wiring", StringComparison.Ordinal));
        }
        finally
        {
            CleanupGlobalState();
        }
    }

    [Fact]
    public async Task LiveRuntime_wires_agent_catalog_custom_agents_terminal_minpty_and_warm_agent_docking()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new IsolatedHostEnv();
        var projectDir = CreateSampleGitProject(env.Root, "agent-project");

        try
        {
            env.ConfigureHost();
            var catalog = AwAppHost.Get<IAgentCatalog>();
            Assert.True(catalog.Definitions.Count >= 62, $"Expected >= 62 built-in agents, got {catalog.Definitions.Count}.");

            var connectionFactory = AwAppHost.Get<ITerminalConnectionFactory>();
            Assert.IsType<MiniPtyConnectionFactory>(connectionFactory);

            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            await runtime.InitializeAsync(ct);
            await runtime.AddProjectAsync(projectDir, "Agent Project", activate: true, ct);

            // 1. Open first AgentGui tab -> wired with active ACP engine + project custom agent (.github/agents/reviewer.agent.md)
            //    without dumping all 62+ uninstalled static agents into the engine picker bar.
            var agentPane1 = runtime.OpenAgentTab("claude");
            Assert.NotNull(agentPane1);
            var agentView1 = Assert.IsType<AwAgentGuiTabView>(agentPane1!.Content);
            Assert.Contains(
                agentView1.State.Composer.EnginePicker.Engines,
                static e => string.Equals(e.Id, "claude", StringComparison.OrdinalIgnoreCase));
            Assert.True(agentView1.State.Composer.EnginePicker.Engines.Count < 62);
            Assert.Contains(
                agentView1.State.Composer.CustomAgentChoices,
                static c => string.Equals(c.Id, "reviewer", StringComparison.OrdinalIgnoreCase));

            // 2. Open second AgentGui tab and a Terminal tab (MiniPty + ITerminalLaunchPlanner)
            var agentPane2 = runtime.OpenAgentTab("codex");
            Assert.NotNull(agentPane2);
            var termPane = runtime.OpenTerminalTab();
            Assert.NotNull(termPane);
            var termView = Assert.IsType<AwTerminalTabView>(termPane!.Content);
            Assert.NotNull(termView.State.LaunchSpec);
            Assert.Same(connectionFactory, termView.State.ConnectionFactory);

            // 3. Switch back to first AgentGui tab -> AwWarmAgentDocking preserves the exact Node instance
            var dock = Assert.IsType<AwProjectDockController>(runtime.ActiveProjectDock);
            Assert.True(dock.ActivateTab(agentPane1.Id));
            Assert.Same(agentView1, agentPane1.Content);
            Assert.True(runtime.WarmDocking.Contains(agentPane1.Id));
            Assert.True(runtime.WarmDocking.Contains(agentPane2!.Id));
        }
        finally
        {
            CleanupGlobalState();
        }
    }

    [Fact]
    public async Task LiveRuntime_persists_theme_accent_density_language_and_projects_across_host_restart()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new IsolatedHostEnv();
        var projectDir = CreateSampleGitProject(env.Root, "persisted-project");

        try
        {
            // Boot #1: mutate theme, accent, density, language, and add a project, then flush & reset host
            env.ConfigureHost();
            var runtime1 = AwAppHost.Get<AwWorkbenchRuntime>();
            await runtime1.InitializeAsync(ct);
            await runtime1.AddProjectAsync(projectDir, "Persisted Project", activate: true, ct);

            runtime1.SetTheme("dark");
            runtime1.SetAccent(ArcAccentPreset.Blue);
            runtime1.SetDensity("comfortable");
            runtime1.SetLanguage("en-US");

            Assert.True(runtime1.ThemeService.IsDark);
            Assert.Equal("comfortable", runtime1.ThemeService.Density);
            Assert.Equal("en-US", AppLangResources.CurrentLanguage);

            await AwAppHost.FlushStoresAsync();
            Assert.True(File.Exists(Path.Combine(env.Paths.DataDirectory, "settings.json")));
            Assert.True(File.Exists(Path.Combine(env.Paths.DataDirectory, "projects.json")));

            runtime1.Dispose();
            AwAppHost.Reset();

            // Reset process globals so recovery must come strictly from persisted disk files
            AppLangResources.SetLanguage("zh-CN");
            ArcThemeManager.Apply(ArcThemeState.Default);

            // Boot #2: fresh host pointing to the exact same isolated DataDirectory
            env.ConfigureHost();
            var runtime2 = AwAppHost.Get<AwWorkbenchRuntime>();
            await runtime2.InitializeAsync(ct);

            var restoredSettings = AwAppHost.Get<ISettingsStore>().Current.Appearance;
            Assert.Equal("dark", restoredSettings.Theme);
            Assert.Equal("comfortable", restoredSettings.Density);
            Assert.Equal("en-US", restoredSettings.Language);
            Assert.False(string.IsNullOrWhiteSpace(restoredSettings.Accent));

            Assert.True(runtime2.ThemeService.IsDark);
            Assert.Equal("comfortable", runtime2.ThemeService.Density);
            Assert.Equal("en-US", AppLangResources.CurrentLanguage);
            Assert.Equal("blue", ArcThemeManager.Tokens.AccentPreset, StringComparer.OrdinalIgnoreCase);

            var restoredProject = Assert.Single(runtime2.ProjectService.Projects);
            Assert.Equal("Persisted Project", restoredProject.Name);
            Assert.Single(runtime2.SidebarState.Projects);
            Assert.Equal(restoredProject.Id, runtime2.SidebarState.CurrentProject?.Id);
        }
        finally
        {
            CleanupGlobalState();
        }
    }

    [Fact]
    public void LiveApplication_mounts_full_shell_with_explorer_settings_bots_account_launcher_onboarding_and_updates()
    {
        using var env = new IsolatedHostEnv();
        var projectDir = CreateSampleGitProject(env.Root, "desktop-live");
        var platform = new HeadlessPlatform();
        using var renderer = new SoftwareRenderBackend();
        var fonts = ArcFonts.CreateFontCollection(includeSystemFonts: true);
        var textEngine = new DefaultTextEngine(fonts);

        try
        {
            env.ConfigureHost(platform);
            var application = OctopusAwApplication.CreateLive(
                platform: platform,
                shutdownMode: ShutdownMode.OnExplicitShutdown);

            Exception? captured = null;
            var verified = false;

            using var builder = AwAppBuilder.Create()
                .UsePlatform(platform)
                .UseRenderer(renderer)
                .UseTextEngine(textEngine)
                .UseShutdownMode(ShutdownMode.OnExplicitShutdown)
                .ConfigureHost(host =>
                {
                    host.Root.UseArcFonts();
                    application.ThemeService?.Attach(host.Root);

                    platform.Dispatcher.Post(() =>
                    {
                        try
                        {
                            PumpFrames(platform, 2);
                            var runtime = Assert.IsType<AwWorkbenchRuntime>(application.Runtime);
                            runtime.AddProjectAsync(projectDir, "Desktop Live", activate: true).GetAwaiter().GetResult();

                            // Open secondary sidebar (Explorer)
                            runtime.LayoutState.ToggleSecondarySidebar();
                            PumpFrames(platform, 2);
                            var root = host.Root.RootElement;
                            Assert.NotNull(FindByAttr(root, "data-slot", "octopus-shell"));
                            Assert.NotNull(FindByAttr(root, "data-slot", "explorer-panel-view"));

                            // Open Settings Center (Appearance)
                            runtime.OpenSettings("appearance");
                            PumpFrames(platform, 2);
                            Assert.NotNull(FindByAttr(root, "data-slot", "settings-view"));
                            Assert.NotNull(FindByAttr(root, "data-slot", "settings-appearance-page"));
                            runtime.CloseSettings();

                            // Enter Bots mode
                            runtime.SidebarState.EnterBotMode();
                            PumpFrames(platform, 2);
                            Assert.NotNull(FindByAttr(root, "data-slot", "bots-workspace-view"));
                            runtime.SidebarState.SelectProject(runtime.CurrentProject!.Id);

                            // Open Quick Launcher, Account QR Pairing, Onboarding, Update Card
                            runtime.OpenLauncher();
                            PumpFrames(platform, 2);
                            Assert.NotNull(FindByAttr(root, "data-slot", "launcher-menu-view"));
                            runtime.CloseLauncher();

                            runtime.OpenQrPairing();
                            PumpFrames(platform, 2);
                            Assert.NotNull(FindByAttr(root, "data-slot", "account-qr-pairing-view"));
                            runtime.CloseQrPairing();

                            runtime.OpenOnboarding();
                            PumpFrames(platform, 2);
                            Assert.NotNull(FindByAttr(root, "data-slot", "onboarding-view"));
                            runtime.CloseOnboarding();

                            runtime.ShowUpdateCard("2.2.0", "available", "## Live Release Notes");
                            PumpFrames(platform, 2);
                            Assert.NotNull(FindByAttr(root, "data-slot", "update-card-view"));
                            runtime.DismissUpdateCard();

                            verified = true;
                        }
                        catch (Exception ex)
                        {
                            captured = ex;
                        }
                        finally
                        {
                            application.Lifetime?.Shutdown(0);
                        }
                    });
                });

            var exitCode = builder.RunApplication(application);
            if (captured is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(captured).Throw();
            }

            Assert.Equal(0, exitCode);
            Assert.True(verified);
            Assert.False(AwAppHost.IsInitialized);
        }
        finally
        {
            CleanupGlobalState();
        }
    }

    [Fact]
    public async Task LiveRuntime_switches_and_removes_projects_and_registers_real_debounced_stores()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new IsolatedHostEnv();
        var projectDirA = CreateSampleGitProject(env.Root, "proj-alpha");
        var projectDirB = CreateSampleGitProject(env.Root, "proj-beta");

        try
        {
            env.ConfigureHost();

            // Verify real debounced JSON stores and platform isolation are registered in AwAppHost
            Assert.IsType<JsonPluginStateStore>(AwAppHost.Get<IPluginStateStore>());
            Assert.IsType<JsonAccountStore>(AwAppHost.Get<IAccountStore>());
            Assert.IsType<JsonProviderStore>(AwAppHost.Get<IProviderStore>());
            Assert.IsType<JsonSandboxStore>(AwAppHost.Get<ISandboxStore>());
            Assert.IsType<NoAutoStartService>(AwAppHost.Get<IAutoStartService>());

            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            await runtime.InitializeAsync(ct);

            var projA = await runtime.AddProjectAsync(projectDirA, "Alpha", activate: true, ct);
            var projB = await runtime.AddProjectAsync(projectDirB, "Beta", activate: true, ct);
            Assert.Equal(2, runtime.SidebarState.Projects.Count);
            Assert.Equal(projB.Id, runtime.SidebarState.CurrentProject?.Id);

            await runtime.SelectProjectAsync(projA.Id, ct);
            Assert.Equal(projA.Id, runtime.SidebarState.CurrentProject?.Id);
            Assert.Equal(Path.GetFullPath(projectDirA), runtime.ExplorerState.ProjectPath);

            await runtime.RemoveProjectAsync(projA.Id, ct);
            Assert.Single(runtime.SidebarState.Projects);
            Assert.Equal(projB.Id, runtime.SidebarState.CurrentProject?.Id);
        }
        finally
        {
            CleanupGlobalState();
        }
    }

    [Fact]
    public async Task Wave4_live_bridges_resolve_from_AwAppHost_and_wire_into_AwWorkbenchRuntime_with_project_mode_default()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new IsolatedHostEnv();

        try
        {
            env.ConfigureHost();

            // Resolve every Wave 4 live bridge from AwAppHost DI container
            var pluginHost = AwAppHost.Get<AwPluginRuntimeHost>();
            var botBridge = AwAppHost.Get<AwBotRuntimeBridge>();
            var remoteHost = AwAppHost.Get<AwRemoteHostBridge>();
            var devicePairing = AwAppHost.Get<AwDevicePairingBridge>();
            var lspHost = AwAppHost.Get<AwLspHostBridge>();
            var fileWatchBridge = AwAppHost.Get<AwRemoteFileWatchBridge>();
            var collabBridge = AwAppHost.Get<AwCollabBridge>();
            var transportFactory = AwAppHost.Get<IAwAgentTransportFactory>();
            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();

            Assert.IsType<JauntPluginRuntimeFactory>(pluginHost.RuntimeFactory);
            Assert.IsType<AwAcpAgentTransportFactory>(transportFactory);

            Assert.Same(pluginHost, runtime.PluginHost);
            Assert.Same(botBridge, runtime.BotBridge);
            Assert.Same(remoteHost, runtime.RemoteHost);
            Assert.Same(devicePairing, runtime.DevicePairing);
            Assert.Same(lspHost, runtime.LspHost);
            Assert.Same(fileWatchBridge, runtime.FileWatchBridge);
            Assert.Same(collabBridge, runtime.CollabBridge);

            // Even if Bot mode was toggled on prior to startup on an empty workspace, InitializeAsync enforces Project mode
            botBridge.SetBotMode(true);
            Assert.True(runtime.SidebarState.IsBotMode);

            await runtime.InitializeAsync(ct);

            Assert.False(runtime.SidebarState.IsBotMode);
            Assert.Empty(runtime.Bots);
            Assert.Equal(0, runtime.SidebarState.BotCount);
            Assert.False(string.IsNullOrWhiteSpace(remoteHost.LocalDeviceId));

            // Real IBotStore mutations flow through BotBridge into runtime.Bots and SidebarState.BotCount
            var created = botBridge.CreateBot(new NewBotRequest(
                Name: "Release Watcher",
                AgentId: "claude",
                Color: "#D97757",
                TemplateId: null,
                Soul: "Monitor CI builds"));
            Assert.Single(runtime.Bots);
            Assert.Equal(1, runtime.SidebarState.BotCount);
            Assert.Equal(created.Id, runtime.Bots[0].Id);

            Assert.True(botBridge.DeleteBot(created.Id));
            Assert.Empty(runtime.Bots);
            Assert.Equal(0, runtime.SidebarState.BotCount);

            runtime.Dispose();
        }
        finally
        {
            CleanupGlobalState();
        }
    }

    [Fact]
    public async Task Live_shell_entering_bot_mode_auto_opens_selected_bot_chat_tab_without_empty_onboarding()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new IsolatedHostEnv();

        try
        {
            env.ConfigureHost();
            var botBridge = AwAppHost.Get<AwBotRuntimeBridge>();
            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            await runtime.InitializeAsync(ct);

            var botA = botBridge.CreateBot(new NewBotRequest(
                Name: "Product PM",
                AgentId: "claude",
                Color: "#5B5BD6",
                TemplateId: null,
                Soul: "Track milestones"));
            var botB = botBridge.CreateBot(new NewBotRequest(
                Name: "XiaoLi",
                AgentId: "claude",
                Color: "#10B981",
                TemplateId: null,
                Soul: "Daily watch"));
            botBridge.SelectBot(botB.Id);
            runtime.SidebarState.ExitBotMode();

            using var session = AwTestApp.Fresh();
            var shell = new OctopusAwShell
            {
                Runtime = runtime,
                ThemeService = runtime.ThemeService,
            };

            using var mounted = session.MountNode(shell, new AwAUI.Size(1280, 800));
            session.PumpFrames(2);

            Assert.False(runtime.SidebarState.IsBotMode);
            runtime.SidebarState.EnterBotMode();
            session.PumpFrames(3);

            var dockB = runtime.GetBotDock(botB.Id);
            var dockA = runtime.GetBotDock(botA.Id);
            Assert.True(dockB.PaneCount > 0);
            Assert.Equal(0, dockA.PaneCount);
            Assert.Null(FindByAttr(mounted.Root.RootElement, "data-slot", "bot-workspace-empty-first"));

            // Switching to botA opens botA's own isolated dock without mixing botB's tabs
            shell.SelectBot(botA.Id);
            session.PumpFrames(3);
            Assert.True(dockA.PaneCount > 0);
            Assert.NotSame(dockA.Workspace, dockB.Workspace);

            runtime.Dispose();
        }
        finally
        {
            CleanupGlobalState();
        }
    }

    [Fact]
    public async Task Wave4_agent_tab_uses_real_AwAcpSessionController_streams_turns_tracks_lifecycle_and_degrades_gracefully()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new IsolatedHostEnv();
        var projectDir = CreateSampleGitProject(env.Root, "acp-wired-project");

        try
        {
            var fakeFactory = new FakeStreamingTransportFactory();
            env.ConfigureHost(extraOverrides: services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IAwAgentTransportFactory>(fakeFactory));
            });

            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            await runtime.InitializeAsync(ct);
            await runtime.AddProjectAsync(projectDir, "ACP Wired", activate: true, ct);

            // 1. Live streaming turn through AwAcpSessionController + AwAgentTurnBridge + AwCollabBridge
            var pane = runtime.OpenAgentTab("claude");
            Assert.NotNull(pane);
            var view = Assert.IsType<AwAgentGuiTabView>(pane!.Content);
            var controller = runtime.FindAgentSession(pane.Id);
            Assert.NotNull(controller);
            Assert.Equal(1, runtime.ActiveAgentSessionCount);
            Assert.Same(controller, runtime.CollabBridge!.FindSession(pane.Id));

            var sent = await runtime.SendAgentPromptAsync(pane.Id, CreateSendPayload("Explain AwAUI wiring"), ct);
            Assert.True(sent);
            Assert.True(controller!.IsConnected);
            Assert.Equal(2, view.State.Messages.Count);
            Assert.Equal(AwTimelineItemKind.User, view.State.Messages[0].Kind);
            Assert.Equal("Explain AwAUI wiring", view.State.Messages[0].Text);
            Assert.Equal(AwTimelineItemKind.Assistant, view.State.Messages[1].Kind);
            Assert.Contains("Streamed reply from claude", view.State.Messages[1].EffectiveSearchableText, StringComparison.Ordinal);

            // Closing the tab disposes the tracked AwAcpSessionController and unregisters it from CollabBridge
            var dock = Assert.IsType<AwProjectDockController>(runtime.ActiveProjectDock);
            Assert.True(await dock.CloseTabAsync(pane.Id, force: true));
            Assert.Equal(0, runtime.ActiveAgentSessionCount);
            Assert.Null(runtime.FindAgentSession(pane.Id));
            Assert.Null(runtime.CollabBridge.FindSession(pane.Id));

            // 2. Graceful degradation when CLI binary/transport fails to start (no crash, structured error + install hint)
            fakeFactory.FailStart = true;
            var failingPane = runtime.OpenAgentTab("codex");
            Assert.NotNull(failingPane);
            var failingView = Assert.IsType<AwAgentGuiTabView>(failingPane!.Content);

            var failedResult = await runtime.SendAgentPromptAsync(failingPane.Id, CreateSendPayload("Run build"), ct);
            Assert.False(failedResult);
            Assert.False(failingView.State.IsBusy);
            Assert.Equal(2, failingView.State.Messages.Count);
            Assert.Equal(AwTimelineItemKind.User, failingView.State.Messages[0].Kind);
            Assert.Equal(AwTimelineItemKind.Error, failingView.State.Messages[1].Kind);
            Assert.Contains("not installed", failingView.State.Messages[1].Text, StringComparison.OrdinalIgnoreCase);

            runtime.Dispose();
            Assert.Equal(0, runtime.ActiveAgentSessionCount);
        }
        finally
        {
            CleanupGlobalState();
        }
    }

    [Fact]
    public async Task Wave4_plugin_view_tab_and_file_watch_wire_into_AwWorkbenchRuntime()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new IsolatedHostEnv();
        var projectDir = CreateSampleGitProject(env.Root, "plugin-watch-project");
        var builtinPluginsDir = Path.Combine(env.Root, "test-builtin-plugins");
        CreateSampleDeclarativeViewPlugin(builtinPluginsDir);

        try
        {
            env.ConfigureHost(extraOverrides: services =>
            {
                services.Replace(ServiceDescriptor.Singleton(sp => new AwPluginRuntimeHost(new AwPluginRuntimeHostOptions
                {
                    BuiltinPluginRoots = [builtinPluginsDir],
                    Paths = sp.GetRequiredService<IAppPaths>(),
                    StateStore = sp.GetRequiredService<IPluginStateStore>(),
                    Settings = sp.GetRequiredService<ISettingsStore>(),
                    ThemeService = sp.GetRequiredService<AwThemeService>(),
                    EffectsState = sp.GetRequiredService<AwThemeEffectsState>(),
                    ExplorerState = sp.GetRequiredService<AwExplorerPanelState>(),
                    ProjectService = sp.GetRequiredService<IProjectService>(),
                    PlatformServices = sp.GetRequiredService<AwPlatformServices>(),
                })));
            });

            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            await runtime.InitializeAsync(ct);
            await runtime.AddProjectAsync(projectDir, "Plugin & Watch", activate: true, ct);

            // 1. Open plugin-contributed panel/view tab -> renders real AwPluginPanelHost backed by Jaunt JS plugin
            Assert.True(runtime.IsPluginHostStarted);
            Assert.NotNull(runtime.PluginHost!.Panels.Find("test.live-panel.panel"));

            var pluginPane = runtime.OpenPluginViewTab("test.live-panel.panel");
            Assert.NotNull(pluginPane);
            var panelHost = Assert.IsType<AwPluginPanelHost>(pluginPane!.Content);
            Assert.Equal("test.live-panel.panel", panelHost.PanelId);

            await WaitUntilAsync(() => !panelHost.IsLoading && panelHost.Tree is not null, ct);
            Assert.Null(panelHost.ErrorMessage);
            Assert.NotNull(panelHost.EventSink);
            Assert.Contains("Hello from live Jaunt plugin", panelHost.Tree!.ToJsonString(), StringComparison.Ordinal);

            // 2. File tab connects to AwRemoteFileWatchBridge: clean auto-refresh & dirty conflict protection
            var programPath = Path.Combine(projectDir, "Program.cs");
            var filePane = runtime.OpenFileTab(programPath);
            Assert.NotNull(filePane);
            var fileView = Assert.IsType<AwFileTabView>(filePane!.Content);
            Assert.Equal(1, runtime.FileWatchBridge!.WatchedFileCount);

            await File.WriteAllTextAsync(programPath, "Console.WriteLine(\"RefreshedByWatch\");\n", ct);
            runtime.FileWatchBridge.NotifyHostPathsChanged(projectDir, [programPath]);
            await runtime.FileWatchBridge.FlushNowAsync(ct);
            Assert.Contains("RefreshedByWatch", fileView.State.Text, StringComparison.Ordinal);
            Assert.False(fileView.State.HasRemoteConflict);

            // Unsaved local edits must trigger conflict banner instead of overwriting buffer
            fileView.State.ApplyEditorText("Console.WriteLine(\"UnsavedLocalEdit\");\n");
            Assert.True(fileView.State.HasUnsavedChanges);
            await File.WriteAllTextAsync(programPath, "Console.WriteLine(\"ExternalConflict\");\n", ct);
            runtime.FileWatchBridge.NotifyHostPathsChanged(projectDir, [programPath]);
            await runtime.FileWatchBridge.FlushNowAsync(ct);
            Assert.True(fileView.State.HasRemoteConflict);
            Assert.Contains("UnsavedLocalEdit", fileView.State.Text, StringComparison.Ordinal);

            // Closing the file tab disposes the watch handle cleanly
            var dock = Assert.IsType<AwProjectDockController>(runtime.ActiveProjectDock);
            Assert.True(await dock.CloseTabAsync(filePane.Id, force: true));
            Assert.Equal(0, runtime.FileWatchBridge.WatchedFileCount);

            runtime.Dispose();
        }
        finally
        {
            CleanupGlobalState();
        }
    }

    [Fact]
    public async Task LiveRuntime_wires_marketplace_sidebar_events_TryGet_and_clean_dispose()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new IsolatedHostEnv();
        var projectDir = CreateSampleGitProject(env.Root, "sidebar-events-project");

        try
        {
            env.ConfigureHost();
            Assert.NotNull(AwAppHost.TryGet<IProjectService>());
            Assert.NotNull(AwAppHost.TryGet<ISshHostCatalog>());
            Assert.Null(AwAppHost.TryGet<UnregisteredProbeService>());

            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            await runtime.InitializeAsync(ct);
            var project = await runtime.AddProjectAsync(projectDir, "Sidebar Events", activate: true, ct);

            // Clicking Plugin Marketplace icon on AwProjectRailView toggles standalone Plugin Marketplace mode
            runtime.SidebarState.RequestPluginMarketplace();
            Assert.True(runtime.IsPluginMarketplaceMode);
            Assert.False(runtime.IsSettingsOpen);
            Assert.True(runtime.SidebarState.IsPluginMarketplaceActive);

            // Entering Bot mode exits Plugin Marketplace cleanly
            runtime.SidebarState.EnterBotMode();
            Assert.True(runtime.SidebarState.IsBotMode);
            Assert.True(runtime.BotBridge!.IsBotMode);
            Assert.False(runtime.IsPluginMarketplaceMode);
            Assert.False(runtime.SidebarState.IsPluginMarketplaceActive);

            // Re-entering Plugin Marketplace exits Bot mode and ClosePluginMarketplace restores normal workspace
            runtime.SidebarState.RequestPluginMarketplace();
            Assert.True(runtime.IsPluginMarketplaceMode);
            Assert.False(runtime.SidebarState.IsBotMode);

            runtime.ClosePluginMarketplace();
            Assert.False(runtime.IsPluginMarketplaceMode);
            Assert.False(runtime.SidebarState.IsPluginMarketplaceActive);

            // SettingsRequested opens Settings("general")
            runtime.SidebarState.RequestSettings();
            Assert.True(runtime.IsSettingsOpen);
            Assert.Equal("general", runtime.SettingsSection);
            runtime.CloseSettings();

            // Entering Bot mode syncs to BotBridge, and selecting a project exits Bot mode
            runtime.SidebarState.EnterBotMode();
            Assert.True(runtime.SidebarState.IsBotMode);
            Assert.True(runtime.BotBridge!.IsBotMode);

            runtime.SidebarState.SelectProject(project.Id);
            Assert.False(runtime.SidebarState.IsBotMode);

            // NewSessionRequested opens a real Agent tab and SessionClosed removes it cleanly
            runtime.SidebarState.RequestNewSession();
            var session = Assert.Single(runtime.SidebarState.GetAllSessions(project.Id));
            Assert.Equal(1, runtime.ActiveAgentSessionCount);

            runtime.SidebarState.CloseSession(session);
            Assert.Empty(runtime.SidebarState.GetAllSessions(project.Id));

            // Disposing runtime unsubscribes all Sidebar events cleanly
            runtime.Dispose();
            runtime.SidebarState.RequestPluginMarketplace();
            Assert.False(runtime.IsSettingsOpen);
        }
        finally
        {
            CleanupGlobalState();
        }
    }

    [Fact]
    public async Task LiveRuntime_wires_explorer_run_configs_terminal_launch_stop_and_persistence()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new IsolatedHostEnv();
        var projectDir = CreateSampleGitProject(env.Root, "runconfigs-project");
        var subDir = Path.Combine(projectDir, "scripts");
        Directory.CreateDirectory(subDir);

        try
        {
            // Boot #1: add a RunConfig via ExplorerState.RunConfigs, run it in a real Terminal tab, stop it, and persist
            env.ConfigureHost();
            var runtime1 = AwAppHost.Get<AwWorkbenchRuntime>();
            await runtime1.InitializeAsync(ct);
            var project = await runtime1.AddProjectAsync(projectDir, "RunConfigs Repo", activate: true, ct);

            var runConfigs = runtime1.ExplorerState.RunConfigs;
            Assert.Equal(Path.GetFullPath(projectDir), Path.GetFullPath(runConfigs.TargetWorkspacePath));

            runConfigs.StartAdd();
            runConfigs.EditName = "Build API";
            runConfigs.EditCommand = "echo hello-runconfig";
            runConfigs.EditWorkingDirectory = "scripts";
            runConfigs.AddEnvRow(isSecret: false);
            runConfigs.EditEnvRows[0].Key = "RUN_TARGET";
            runConfigs.EditEnvRows[0].Value = "awaui";
            Assert.True(runConfigs.SaveEdit());

            var savedConfig = Assert.Single(runConfigs.Configurations);
            Assert.Single(project.RunConfigurations);
            Assert.Equal("Build API", project.RunConfigurations[0].Name);
            Assert.Equal("echo hello-runconfig", project.RunConfigurations[0].Command);
            Assert.Equal("awaui", project.RunConfigurations[0].Env["RUN_TARGET"]);

            // Start the RunConfig -> launches a real MiniPty-backed Terminal tab with LaunchSpec for the command & env
            Assert.True(runConfigs.Start(savedConfig.Id));
            Assert.True(runConfigs.IsRunning(savedConfig.Id));
            var dock = Assert.IsType<AwProjectDockController>(runtime1.ActiveProjectDock);
            Assert.NotNull(dock.ActivePane);
            var termView = Assert.IsType<AwTerminalTabView>(dock.ActivePane!.Content);
            Assert.NotNull(termView.State.LaunchSpec);
            Assert.NotNull(termView.State.LaunchSpec!.WorkingDirectory);
            Assert.Equal(Path.GetFullPath(subDir), Path.GetFullPath(termView.State.LaunchSpec.WorkingDirectory!));
            Assert.Equal("awaui", termView.State.LaunchSpec.Environment["RUN_TARGET"]);
            Assert.Contains(
                termView.State.LaunchSpec.Arguments,
                static a => a.Contains("hello-runconfig", StringComparison.Ordinal));

            // Stop the RunConfig -> closes the launched terminal tab
            Assert.True(runConfigs.Stop(savedConfig.Id));
            Assert.False(runConfigs.IsRunning(savedConfig.Id));
            Assert.Equal(0, dock.PaneCount);

            await runtime1.FlushAsync();
            runtime1.Dispose();
            AwAppHost.Reset();

            // Boot #2: fresh host reloads persisted RunConfigs from projects.json and deletes cleanly
            env.ConfigureHost();
            var runtime2 = AwAppHost.Get<AwWorkbenchRuntime>();
            await runtime2.InitializeAsync(ct);

            var reloadedConfig = Assert.Single(runtime2.ExplorerState.RunConfigs.Configurations);
            Assert.Equal("Build API", reloadedConfig.Name);
            Assert.Equal("echo hello-runconfig", reloadedConfig.Command);
            Assert.Equal("scripts", reloadedConfig.WorkingDirectory);
            Assert.Equal("awaui", reloadedConfig.Env["RUN_TARGET"]);

            Assert.True(runtime2.ExplorerState.RunConfigs.Delete(reloadedConfig.Id));
            Assert.Empty(runtime2.CurrentProject!.RunConfigurations);
            await runtime2.FlushAsync();
            runtime2.Dispose();
        }
        finally
        {
            CleanupGlobalState();
        }
    }

    [Fact]
    public async Task LiveRuntime_wires_tunnels_preview_and_explorer_plugin_panel_rendering()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new IsolatedHostEnv();
        var projectDir = CreateSampleGitProject(env.Root, "tunnels-plugins-project");
        var builtinPluginsDir = Path.Combine(env.Root, "test-explorer-plugins");
        CreateSampleDeclarativeViewPlugin(builtinPluginsDir);

        try
        {
            env.ConfigureHost(extraOverrides: services =>
            {
                services.Replace(ServiceDescriptor.Singleton(sp => new AwPluginRuntimeHost(new AwPluginRuntimeHostOptions
                {
                    BuiltinPluginRoots = [builtinPluginsDir],
                    Paths = sp.GetRequiredService<IAppPaths>(),
                    StateStore = sp.GetRequiredService<IPluginStateStore>(),
                    Settings = sp.GetRequiredService<ISettingsStore>(),
                    ThemeService = sp.GetRequiredService<AwThemeService>(),
                    EffectsState = sp.GetRequiredService<AwThemeEffectsState>(),
                    ExplorerState = sp.GetRequiredService<AwExplorerPanelState>(),
                    ProjectService = sp.GetRequiredService<IProjectService>(),
                    PlatformServices = sp.GetRequiredService<AwPlatformServices>(),
                })));
            });

            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            await runtime.InitializeAsync(ct);
            await runtime.AddProjectAsync(projectDir, "Tunnels & Plugins", activate: true, ct);

            // 1. Plugin panels are synced into ExplorerState and rendered via RenderExplorerPluginPanel
            Assert.Contains(
                runtime.ExplorerState.PluginPanels,
                static p => string.Equals(p.Id, "test.live-panel.panel", StringComparison.Ordinal));
            Assert.Null(runtime.RenderExplorerPluginPanel("unknown.panel"));

            var renderedNode = runtime.RenderExplorerPluginPanel("test.live-panel.panel");
            var panelHost = Assert.IsType<AwPluginPanelHost>(renderedNode);
            Assert.Equal("test.live-panel.panel", panelHost.PanelId);
            await WaitUntilAsync(() => !panelHost.IsLoading && panelHost.Tree is not null, ct);
            Assert.Null(panelHost.ErrorMessage);
            Assert.Contains("Hello from live Jaunt plugin", panelHost.Tree!.ToJsonString(), StringComparison.Ordinal);

            // RequestOpen opens the right panel and selects the plugin tab
            Assert.True(runtime.PluginHost!.Panels.RequestOpen("test.live-panel.panel"));
            Assert.True(runtime.LayoutState.ShowSecondarySidebar);
            Assert.Equal(AwExplorerTabKind.Plugin, runtime.ExplorerState.ActiveTab);
            Assert.Equal("test.live-panel.panel", runtime.ExplorerState.ActivePluginPanelId);

            // 2. Tunnels on an SSH project sync into ExplorerState, ToggleTunnel calls ITunnelService,
            //    and OpenTunnelPreview opens AwWebPreviewTabView with AutoFreezeOnOverlay = true
            var sshProject = runtime.ProjectService.AddProject("/srv/web", "Remote Web", sshHost: "dev-box", activate: true);
            var tunnelSpec = new TunnelSpec
            {
                Id = "tun-web",
                Name = "Dev Server",
                Kind = TunnelKind.Local,
                BindAddress = "127.0.0.1",
                ListenPort = 5173,
                TargetHost = "127.0.0.1",
                TargetPort = 5173,
            };
            runtime.ProjectService.AddTunnel(sshProject, tunnelSpec);

            Assert.True(runtime.ExplorerState.ShowTunnelsTab);
            Assert.True(runtime.ExplorerState.IsRemoteWorkspace);
            Assert.Equal("SSH · dev-box", runtime.ExplorerState.RemoteHostLabel);
            var row = Assert.Single(runtime.ExplorerState.Tunnels);
            Assert.False(row.IsRunning);

            runtime.ToggleTunnel(row);
            Assert.True(row.IsRunning);

            var previewPane = runtime.OpenTunnelPreview(row.LocalPreviewUrl!);
            Assert.NotNull(previewPane);
            var previewView = Assert.IsType<AwWebPreviewTabView>(previewPane!.Content);
            Assert.True(previewView.IsAutoFreezeOnOverlayEnabled);
            Assert.Equal("http://127.0.0.1:5173", previewView.State.AddressText);

            runtime.ToggleTunnel(row);
            Assert.False(row.IsRunning);
            Assert.Equal("Stopped", row.StatusText);

            runtime.Dispose();
        }
        finally
        {
            CleanupGlobalState();
        }
    }

    [Fact]
    public async Task LiveRuntime_wires_account_state_sign_out_and_quick_jump_sources_and_commands()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new IsolatedHostEnv();
        var projectDir = CreateSampleGitProject(env.Root, "quickjump-account-project");

        try
        {
            env.ConfigureHost();
            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            await runtime.InitializeAsync(ct);

            // 1. Account state starts signed-out and syncs reactively from IAccountStore + SignOut()
            Assert.False(runtime.IsAccountSignedIn);
            Assert.Equal("Octopus", runtime.AccountDisplayName);
            Assert.Equal(string.Empty, runtime.AccountEmail);
            Assert.Equal("offline", runtime.AccountRelayState);

            var accountStore = AwAppHost.Get<IAccountStore>();
            accountStore.Update(static doc =>
            {
                doc.Accounts.Add(new AgentAccountRecord
                {
                    Id = "acct-main",
                    AgentId = "octopus",
                    Label = "Alice Dev",
                    Identity = "alice@octoterm.si",
                });
                doc.ActiveGlobalAccounts["octopus"] = "acct-main";
            });

            Assert.True(runtime.IsAccountSignedIn);
            Assert.Equal("Alice Dev", runtime.AccountDisplayName);
            Assert.Equal("alice@octoterm.si", runtime.AccountEmail);

            runtime.OpenAccountMenu();
            Assert.True(runtime.IsAccountMenuOpen);
            runtime.SignOut();
            Assert.False(runtime.IsAccountSignedIn);
            Assert.False(runtime.IsAccountMenuOpen);
            Assert.Equal("Octopus", runtime.AccountDisplayName);
            Assert.Equal(string.Empty, runtime.AccountEmail);
            Assert.Equal("offline", runtime.AccountRelayState);

            // 2. QuickJump contains live Projects, Sessions, Files, Bots, Devices, and all required '>' commands
            await runtime.AddProjectAsync(projectDir, "QuickJump Repo", activate: true, ct);
            var openedTerm = runtime.OpenTerminalTab(title: "Dev Shell");
            Assert.NotNull(openedTerm);
            runtime.BotBridge!.CreateBot(new NewBotRequest(
                Name: "Triage Bot",
                AgentId: "claude",
                Color: "#2563EB",
                TemplateId: null,
                Soul: "Triage incoming issues"));

            var qj = runtime.QuickJumpState;
            qj.Open(commandMode: false);

            qj.SetQuery("QuickJump Repo");
            Assert.Contains(qj.Results, static i => i.Kind == QuickJumpItemKind.Project && i.Title == "QuickJump Repo");

            qj.SetQuery("Dev Shell");
            Assert.Contains(qj.Results, static i => i.Kind == QuickJumpItemKind.Session && i.Title == "Dev Shell");

            qj.SetQuery("Program.cs");
            Assert.Contains(qj.Results, static i => i.Kind == QuickJumpItemKind.File && i.Title == "Program.cs");

            qj.SetQuery("Triage Bot");
            Assert.Contains(qj.Results, static i => i.Kind == QuickJumpItemKind.Bot && i.Title == "Triage Bot");

            qj.SetQuery("device");
            Assert.Contains(qj.Results, static i => i.Kind == QuickJumpItemKind.Device);

            // Verify every built-in '>' command exists and executes live state transitions
            var requiredCommandIds = new[]
            {
                "cmd:new-terminal",
                "cmd:new-agent",
                "cmd:settings",
                "cmd:toggle-sidebar",
                "cmd:toggle-right-panel",
                "cmd:toggle-theme",
                "cmd:bots-mode",
                "cmd:new-project",
            };
            qj.Open(commandMode: true);
            foreach (var cmdId in requiredCommandIds)
            {
                Assert.Contains(qj.Results, item => string.Equals(item.Id, cmdId, StringComparison.Ordinal));
            }

            var initialDark = runtime.ThemeService.IsDark;
            qj.ExecuteItem(qj.Results.First(static i => i.Id == "cmd:toggle-theme"));
            Assert.NotEqual(initialDark, runtime.ThemeService.IsDark);

            var initialRightPanel = runtime.LayoutState.ShowSecondarySidebar;
            qj.Open(commandMode: true);
            qj.ExecuteItem(qj.Results.First(static i => i.Id == "cmd:toggle-right-panel"));
            Assert.NotEqual(initialRightPanel, runtime.LayoutState.ShowSecondarySidebar);

            qj.Open(commandMode: true);
            qj.ExecuteItem(qj.Results.First(static i => i.Id == "cmd:settings"));
            Assert.True(runtime.IsSettingsOpen);
            runtime.CloseSettings();

            qj.Open(commandMode: true);
            qj.ExecuteItem(qj.Results.First(static i => i.Id == "cmd:bots-mode"));
            Assert.True(runtime.SidebarState.IsBotMode);

            runtime.Dispose();
        }
        finally
        {
            CleanupGlobalState();
        }
    }

    [Fact]
    public async Task LiveRuntime_dialog_flows_persist_project_workspace_and_ssh_host_and_refresh_all_surfaces()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new IsolatedHostEnv();
        var projectDir = CreateSampleGitProject(env.Root, "dialog-flow-repo");

        try
        {
            env.ConfigureHost();
            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            await runtime.InitializeAsync(ct);

            // 1. OpenNewProjectDialogAsync persists project and refreshes Sidebar + Explorer + QuickJump
            var addProjectTask = runtime.OpenNewProjectDialogAsync(cancellationToken: ct);
            Assert.Equal(AwDialogKind.NewProject, runtime.Dialogs.ActiveKind);
            runtime.Dialogs.Complete(new AwNewProjectDialogResult(projectDir, "Dialog Repo"));
            var project = await addProjectTask;
            Assert.NotNull(project);
            Assert.Equal("Dialog Repo", project!.Name);
            Assert.Equal(project.Id, runtime.SidebarState.CurrentProject?.Id);
            Assert.Contains(runtime.ExplorerState.RootFiles, static f => f.Name == "Program.cs");

            // 2. OpenWorkspaceCreateDialogAsync persists worktree and refreshes Sidebar + RunConfigs workspaces
            var baseBranch = runtime.ExplorerState.GitRepositories.First().Branch;
            var createWsTask = runtime.OpenWorkspaceCreateDialogAsync(ct);
            await WaitUntilAsync(() => runtime.Dialogs.ActiveKind == AwDialogKind.CreateWorkspace, ct);
            runtime.Dialogs.Complete(new AwCreateWorkspaceDialogResult("feat/dialog-ws", baseBranch));
            var ws = await createWsTask;
            Assert.NotNull(ws);
            Assert.Contains(
                runtime.SidebarState.GetWorkspaces(project.Id),
                w => string.Equals(w.DisplayName, "feat/dialog-ws", StringComparison.Ordinal));
            Assert.Contains(
                runtime.ExplorerState.RunConfigs.Workspaces,
                w => string.Equals(w.Label, "feat/dialog-ws", StringComparison.Ordinal));

            // 3. OpenSshHostDialogAsync persists host to isolated ~/.ssh/config and refreshes Devices + QuickJump
            var sshTask = runtime.OpenSshHostDialogAsync(cancellationToken: ct);
            Assert.Equal(AwDialogKind.SshHost, runtime.Dialogs.ActiveKind);
            runtime.Dialogs.Complete(new AwSshHostDialogResult("prod-box", "10.0.0.42", User: "deploy", Port: 2222));
            var sshResult = await sshTask;
            Assert.NotNull(sshResult);
            Assert.True(File.Exists(Path.Combine(env.Paths.Home, ".ssh", "config")));
            Assert.Contains(
                runtime.SidebarState.Devices,
                static d => d.Kind == AwDeviceKind.Ssh && string.Equals(d.Name, "prod-box", StringComparison.Ordinal));

            runtime.QuickJumpState.Open(commandMode: false);
            runtime.QuickJumpState.SetQuery("prod-box");
            Assert.Contains(
                runtime.QuickJumpState.Results,
                static i => i.Kind == QuickJumpItemKind.Device && string.Equals(i.Title, "prod-box", StringComparison.Ordinal));

            runtime.Dispose();
        }
        finally
        {
            CleanupGlobalState();
        }
    }

    [Fact]
    public async Task LiveRuntime_auto_connects_resumes_session_load_replay_replaces_static_models_and_coalesces_startup()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new IsolatedHostEnv();
        var projectDir = CreateSampleGitProject(env.Root, "acp-replay-project");

        try
        {
            var replayFactory = new ReplayAndConfigTransportFactory();
            env.ConfigureHost(extraOverrides: services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IAwAgentTransportFactory>(replayFactory));
            });

            var accountStore = AwAppHost.Get<IAccountStore>();
            accountStore.Update(static doc =>
            {
                doc.Accounts.Add(new AgentAccountRecord
                {
                    Id = "agy-pro",
                    AgentId = "agy",
                    Label = "Pro Account",
                    Identity = "pro@antigravity.dev",
                });
                doc.ActiveGlobalAccounts["agy"] = "agy-pro";
            });

            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            await runtime.InitializeAsync(ct);
            var project = await runtime.AddProjectAsync(projectDir, "ACP Replay Repo", activate: true, ct);

            // Seed a persisted restored Antigravity CLI item with a saved AcpSessionId.
            var restoredItem = new ProjectItem
            {
                Id = "agent-agy-restored",
                Kind = ProjectItemKind.Agent,
                Title = "Antigravity CLI",
                AgentId = "agy",
                Surface = AgentSurface.Gui,
                WorkingDirectory = projectDir,
                AcpSessionId = "agy-sess-42",
            };
            runtime.ProjectService.AddItem(project, restoredItem, activate: true);

            // Gate transport start so we can verify fallback models (no "(High)"/"(XHigh)" suffixes) AND concurrent send coalescing!
            var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            replayFactory.StartGate = startGate.Task;

            var dock = Assert.IsType<AwProjectDockController>(runtime.ActiveProjectDock);
            var pane = dock.OpenItem(restoredItem, activate: true);
            var view = Assert.IsType<AwAgentGuiTabView>(pane.Content);
            var controller = runtime.FindAgentSession(restoredItem.Id);
            Assert.NotNull(controller);

            // Before live ACP finishes connecting:
            // - Engine picker does NOT dump all 62+ static engines
            // - Fallback agy models do NOT keep "(High)" / "(XHigh)" / "(Low)" effort suffixes
            // - Active account badge is populated from IAccountStore
            Assert.Equal("Pro Account", view.State.Composer.RunningBackendLabel);
            Assert.DoesNotContain(
                view.State.Composer.EnginePicker.Models,
                static m => m.Label.Contains("(High)", StringComparison.OrdinalIgnoreCase)
                    || m.Label.Contains("(XHigh)", StringComparison.OrdinalIgnoreCase));

            await WaitUntilAsync(() => replayFactory.StartCallCount == 1, ct);
            Assert.Equal("agy-sess-42", replayFactory.LastResumeSessionId);

            // Concurrently invoke EnsureStartedAsync AND SendAgentPromptAsync while background auto-connect is still in flight ->
            // MUST coalesce onto the single in-flight start without double-starting!
            var concurrentEnsureTask = controller!.EnsureStartedAsync(cancellationToken: ct);
            var sendTask = runtime.SendAgentPromptAsync(restoredItem.Id, CreateSendPayload("Follow-up after replay"), ct);

            // Release the in-flight start: transport replays prior user + assistant + tool/diff + usage + live models & configOptions.
            startGate.TrySetResult();

            var started = await concurrentEnsureTask;
            Assert.Equal("agy-sess-42-live", started.SessionId);
            Assert.True(await sendTask);

            // Exactly ONE StartAsync call happened across background auto-connect + concurrent EnsureStartedAsync + SendAgentPromptAsync!
            Assert.Equal(1, replayFactory.StartCallCount);

            // Persisted AcpSessionId updated to live returned SessionId
            Assert.Equal("agy-sess-42-live", restoredItem.AcpSessionId);

            // Replayed history materialized BEFORE the follow-up user prompt:
            // [0] Replayed User, [1] Replayed Assistant (with thinking, markdown, tool call + diff), [2] Follow-up User, [3] Follow-up Assistant
            Assert.Equal(4, view.State.Messages.Count);
            Assert.Equal(AwTimelineItemKind.User, view.State.Messages[0].Kind);
            Assert.Equal("Inspect layout engine", view.State.Messages[0].Text);

            var replayedAssistant = view.State.Messages[1];
            Assert.Equal(AwTimelineItemKind.Assistant, replayedAssistant.Kind);
            Assert.False(replayedAssistant.IsStreaming);
            Assert.Equal("Checking AwDocking layout...", replayedAssistant.ThinkingText);
            Assert.Equal("Found the issue in `AwTabContentRegistry.cs`.", replayedAssistant.MarkdownText);
            var replayedTool = Assert.Single(replayedAssistant.ToolCalls);
            Assert.Equal("done", replayedTool.Status);
            Assert.True(replayedTool.HasDiff);
            Assert.Equal("src/AwTabContentRegistry.cs", replayedTool.DiffFilePath);

            // Header diff stats + context usage populated from replayed tool diffs & AcpUsageEvent
            Assert.True(view.State.HasImpactedFiles);
            Assert.Equal(1, view.State.ImpactedFilesCount);
            Assert.Equal(2, view.State.ImpactedAdded);
            Assert.Equal(1, view.State.ImpactedRemoved);
            Assert.Equal("42%", view.State.Composer.ContextUsageText);

            // Live ACP models & effort configOptions replaced static catalog fallbacks!
            var agyModels = view.State.Composer.EnginePicker.Models
                .Where(static m => string.Equals(m.EngineId, "agy", StringComparison.OrdinalIgnoreCase))
                .ToList();
            Assert.Equal(2, agyModels.Count);
            Assert.Contains(agyModels, static m => m.Id == "live-gemini-pro" && m.Label == "Gemini Live Pro");
            Assert.Contains(agyModels, static m => m.Id == "live-claude-opus" && m.Label == "Claude Live Opus");
            Assert.Equal("live-gemini-pro", view.State.Composer.SelectedModelId);
            Assert.Equal("Gemini Live Pro", view.State.Composer.SelectedModelLabel);

            Assert.True(view.State.Composer.ShowEffortSelector);
            Assert.Equal(["Low", "Medium", "High", "Extra"], view.State.Composer.EffortLabels);
            Assert.Equal(2, view.State.Composer.SelectedEffortIndex);

            runtime.Dispose();
        }
        finally
        {
            CleanupGlobalState();
        }
    }

    [Fact]
    public async Task LiveRuntime_tab_handles_expose_CreateView_factories_bound_to_same_live_state_for_popout()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new IsolatedHostEnv();
        var projectDir = CreateSampleGitProject(env.Root, "view-factory-project");

        try
        {
            var fakeFactory = new FakeStreamingTransportFactory();
            env.ConfigureHost(extraOverrides: services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IAwAgentTransportFactory>(fakeFactory));
            });

            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            await runtime.InitializeAsync(ct);
            await runtime.AddProjectAsync(projectDir, "ViewFactory Repo", activate: true, ct);

            // 1. Agent tab: CreateView() creates a distinct AwAgentGuiTabView bound to the SAME State and wired OnSend
            var agentPane = runtime.OpenAgentTab("claude");
            Assert.NotNull(agentPane);
            var agentHandle = runtime.TabRegistry.Find(agentPane!.Id);
            Assert.NotNull(agentHandle);
            var agentView1 = Assert.IsType<AwAgentGuiTabView>(agentHandle!.View);
            var agentView2 = Assert.IsType<AwAgentGuiTabView>(agentHandle.CreateView());
            Assert.NotSame(agentView1, agentView2);
            Assert.Same(agentView1.State, agentView2.State);
            Assert.NotNull(agentView2.OnSend);
            Assert.NotNull(agentView2.OnStop);
            Assert.NotNull(agentView2.OnOpenHistory);

            // 2. File tab: CreateView() creates a distinct AwFileTabView sharing the same AwFileTabState
            var filePane = runtime.OpenFileTab(Path.Combine(projectDir, "Program.cs"));
            Assert.NotNull(filePane);
            var fileHandle = runtime.TabRegistry.Find(filePane!.Id);
            Assert.NotNull(fileHandle);
            var fileView1 = Assert.IsType<AwFileTabView>(fileHandle!.View);
            var fileView2 = Assert.IsType<AwFileTabView>(fileHandle.CreateView());
            Assert.NotSame(fileView1, fileView2);
            Assert.Same(fileView1.State, fileView2.State);

            // 3. Diff tab: CreateView() creates a distinct AwDiffTabView sharing the same AwDiffTabState
            var diffPane = runtime.OpenDiffTab(Path.Combine(projectDir, "Program.cs"), "old\n", "new\n");
            Assert.NotNull(diffPane);
            var diffHandle = runtime.TabRegistry.Find(diffPane!.Id);
            Assert.NotNull(diffHandle);
            var diffView1 = Assert.IsType<AwDiffTabView>(diffHandle!.View);
            var diffView2 = Assert.IsType<AwDiffTabView>(diffHandle.CreateView());
            Assert.NotSame(diffView1, diffView2);
            Assert.Same(diffView1.State, diffView2.State);

            // 4. Terminal tab: CreateView() creates a distinct AwTerminalTabView sharing the same AwTerminalTabState
            var termPane = runtime.OpenTerminalTab();
            Assert.NotNull(termPane);
            var termHandle = runtime.TabRegistry.Find(termPane!.Id);
            Assert.NotNull(termHandle);
            var termView1 = Assert.IsType<AwTerminalTabView>(termHandle!.View);
            var termView2 = Assert.IsType<AwTerminalTabView>(termHandle.CreateView());
            Assert.NotSame(termView1, termView2);
            Assert.Same(termView1.State, termView2.State);

            // 5. WebPreview tab: CreateView() creates a distinct AwWebPreviewTabView sharing the same AwWebPreviewTabState
            var previewPane = runtime.OpenWebPreviewTab(localFilePath: Path.Combine(projectDir, "index.html"));
            Assert.NotNull(previewPane);
            var previewHandle = runtime.TabRegistry.Find(previewPane!.Id);
            Assert.NotNull(previewHandle);
            var previewView1 = Assert.IsType<AwWebPreviewTabView>(previewHandle!.View);
            var previewView2 = Assert.IsType<AwWebPreviewTabView>(previewHandle.CreateView());
            Assert.NotSame(previewView1, previewView2);
            Assert.Same(previewView1.State, previewView2.State);

            runtime.Dispose();
        }
        finally
        {
            CleanupGlobalState();
        }
    }

    [Fact]
    public async Task LiveRuntime_git_stage_unstage_discard_and_commit_operate_on_real_repository()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new IsolatedHostEnv();
        var projectDir = CreateSampleGitProject(env.Root, "git-ops-repo");

        try
        {
            env.ConfigureHost(extraOverrides: services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IAwAgentTransportFactory>(new FakeStreamingTransportFactory()));
            });
            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            await runtime.InitializeAsync(ct);
            await runtime.AddProjectAsync(projectDir, "Git Ops", activate: true, ct);

            var repo = Assert.Single(runtime.ExplorerState.GitRepositories);
            var initialCommitCount = repo.RecentCommits.Count;
            var programChange = Assert.Single(repo.UnstagedChanges, static c => c.Path == "Program.cs");
            var untrackedChange = Assert.Single(repo.UnstagedChanges, static c => c.Path == "notes.txt");

            // 1. Stage single modified file -> moves from UnstagedChanges to StagedChanges via real git
            await runtime.StageGitChangeAsync(repo, programChange, ct);
            Assert.Contains(repo.StagedChanges, static c => c.Path == "Program.cs");
            Assert.DoesNotContain(repo.UnstagedChanges, static c => c.Path == "Program.cs");

            // 2. Unstage single file -> moves back to UnstagedChanges
            var stagedProgram = Assert.Single(repo.StagedChanges, static c => c.Path == "Program.cs");
            await runtime.UnstageGitChangeAsync(repo, stagedProgram, ct);
            Assert.DoesNotContain(repo.StagedChanges, static c => c.Path == "Program.cs");
            Assert.Contains(repo.UnstagedChanges, static c => c.Path == "Program.cs");

            // 3. Stage all & unstage all
            await runtime.StageAllGitChangesAsync(repo, ct);
            Assert.Empty(repo.UnstagedChanges);
            Assert.Equal(2, repo.StagedChanges.Count);

            await runtime.UnstageAllGitChangesAsync(repo, ct);
            Assert.Empty(repo.StagedChanges);
            Assert.Equal(2, repo.UnstagedChanges.Count);

            // 4. Discard untracked file via DeleteUntrackedAsync
            untrackedChange = Assert.Single(repo.UnstagedChanges, static c => c.Path == "notes.txt");
            await runtime.DiscardGitChangeAsync(repo, untrackedChange, ct);
            Assert.False(File.Exists(Path.Combine(projectDir, "notes.txt")));
            Assert.DoesNotContain(repo.UnstagedChanges, static c => c.Path == "notes.txt");

            // 5. Stage Program.cs and commit via real git
            programChange = Assert.Single(repo.UnstagedChanges, static c => c.Path == "Program.cs");
            await runtime.StageGitChangeAsync(repo, programChange, ct);
            await runtime.CommitGitRepositoryAsync(repo, "feat: live git commit from AwAUI", ct);

            Assert.Empty(repo.StagedChanges);
            Assert.Empty(repo.UnstagedChanges);
            Assert.Equal(string.Empty, repo.CommitMessage);
            Assert.True(repo.RecentCommits.Count > initialCommitCount);
            Assert.Equal("feat: live git commit from AwAUI", repo.RecentCommits[0].Subject);

            runtime.Dispose();
        }
        finally
        {
            CleanupGlobalState();
        }
    }

    [Fact]
    public async Task LiveRuntime_projects_explorer_collab_schedules_sessions_and_locates_active_file()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new IsolatedHostEnv();
        var projectDir = CreateSampleGitProject(env.Root, "explorer-live-repo");

        try
        {
            env.ConfigureHost(extraOverrides: services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IAwAgentTransportFactory>(new FakeStreamingTransportFactory()));
            });
            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            await runtime.InitializeAsync(ct);
            await runtime.AddProjectAsync(projectDir, "Explorer Live", activate: true, ct);

            // 1. Open an Agent tab and verify RefreshExplorerCollab projects it cleanly
            var agentPane = runtime.OpenAgentTab("claude", title: "Review Session");
            Assert.NotNull(agentPane);
            runtime.RefreshExplorerCollab();
            Assert.Contains(
                runtime.ExplorerState.Collab.StandaloneTasks,
                t => string.Equals(t.TaskId, agentPane!.Id, StringComparison.Ordinal)
                    && string.Equals(t.AgentId, "claude", StringComparison.OrdinalIgnoreCase));

            // 2. Add a Bot + BotSchedule via BotBridge and verify RefreshExplorerSchedules projects it cleanly
            var bot = runtime.BotBridge!.CreateBot(new NewBotRequest(
                Name: "Nightly Auditor",
                AgentId: "claude",
                Color: "#6366F1",
                TemplateId: null,
                Soul: "Run nightly checks"));
            Assert.True(runtime.BotBridge.UpsertSchedule(bot.Id, new BotSchedule
            {
                Id = "sched-1",
                Title = "Morning Digest",
                Prompt = "Summarize open PRs",
                Cron = "0 9 * * *",
                Enabled = true,
            }));

            runtime.RefreshExplorerSchedules();
            var scheduleRow = Assert.Single(runtime.ExplorerState.Schedules.Schedules);
            Assert.Equal("Morning Digest", scheduleRow.Title);
            Assert.Equal("0 9 * * *", scheduleRow.TriggerSummary);
            Assert.Equal("Summarize open PRs", scheduleRow.PromptPreview);
            Assert.True(scheduleRow.IsEnabled);

            // 3. Open a File tab, switch Explorer away to Git, then LocateActiveFileInExplorer selects the file and Files tab
            var readmePath = Path.GetFullPath(Path.Combine(projectDir, "README.md"));
            var filePane = runtime.OpenFileTab(readmePath);
            Assert.NotNull(filePane);
            runtime.ExplorerState.SelectBuiltInTab(AwExplorerTabKind.Git);
            Assert.Equal(AwExplorerTabKind.Git, runtime.ExplorerState.ActiveTab);

            runtime.LocateActiveFileInExplorer();
            Assert.Equal(AwExplorerTabKind.Files, runtime.ExplorerState.ActiveTab);
            Assert.Equal(readmePath, runtime.ExplorerState.SelectedFilePath);

            // 4. RevealPathInFileManager must not throw for missing or empty paths
            runtime.RevealPathInFileManager(null);
            runtime.RevealPathInFileManager(Path.Combine(projectDir, "does-not-exist-404.txt"));

            // 5. ContinueExplorerSession opens an Agent tab with the requested session id and title
            runtime.ContinueExplorerSession(new AwSessionItemRow(
                SessionId: "saved-session-42",
                AgentId: "codex",
                Title: "Resumed Refactor",
                WhenText: "5m",
                MetaText: "10 msgs"));
            var resumedItem = runtime.CurrentProject!.Items.FirstOrDefault(static i =>
                string.Equals(i.AcpSessionId, "saved-session-42", StringComparison.Ordinal));
            Assert.NotNull(resumedItem);
            Assert.Equal("codex", resumedItem!.AgentId);
            Assert.Equal("Resumed Refactor", resumedItem.Title);

            runtime.Dispose();
        }
        finally
        {
            CleanupGlobalState();
        }
    }

    [Fact]
    public async Task LiveRuntime_wires_agent_gui_path_check_export_queue_collab_and_custom_agent_callbacks()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new IsolatedHostEnv();
        using var session = AwTestApp.Fresh();
        using var mounted = session.MountNode(new Div());
        var projectDir = CreateSampleGitProject(env.Root, "agent-callbacks-repo");

        try
        {
            var fakeFactory = new FakeStreamingTransportFactory();
            env.ConfigureHost(extraOverrides: services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IAwAgentTransportFactory>(fakeFactory));
                services.Replace(ServiceDescriptor.Singleton(_ => new AwPlatformServices(platform: null, root: mounted.Host.Root)));
            });
            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            await runtime.InitializeAsync(ct);
            await runtime.AddProjectAsync(projectDir, "Agent Callbacks", activate: true, ct);

            var pane = runtime.OpenAgentTab("claude");
            Assert.NotNull(pane);
            var view = Assert.IsType<AwAgentGuiTabView>(pane!.Content);

            // 1. PathExistsCheck resolves both relative and absolute paths against workingDir
            Assert.NotNull(view.PathExistsCheck);
            Assert.True(view.PathExistsCheck!("Program.cs"));
            Assert.True(view.PathExistsCheck!(Path.Combine(projectDir, "README.md")));
            Assert.True(view.PathExistsCheck!(".github/agents"));
            Assert.False(view.PathExistsCheck!("nonexistent-file-xyz.cs"));

            // 2. OnExportConversation exports Markdown transcript to clipboard and updates StatusText
            view.State.Messages.Add(new AwTimelineMessageItem
            {
                Id = "u1",
                Kind = AwTimelineItemKind.User,
                AuthorName = "You",
                Text = "Inspect Program.cs",
                TimestampText = "10:00",
            });
            view.State.Messages.Add(new AwTimelineMessageItem
            {
                Id = "a1",
                Kind = AwTimelineItemKind.Assistant,
                AuthorName = "Claude",
                MarkdownText = "Checked `Program.cs` and everything looks good.",
                TimestampText = "10:01",
            });

            Assert.NotNull(view.OnExportConversation);
            view.OnExportConversation!();
            Assert.False(string.IsNullOrWhiteSpace(view.State.StatusText));
            var exported = await runtime.PlatformServices.Clipboard.GetTextAsync(ct);
            Assert.NotNull(exported);
            Assert.Contains("Inspect Program.cs", exported!, StringComparison.Ordinal);
            Assert.Contains("Checked `Program.cs`", exported!, StringComparison.Ordinal);

            // 3. OnRemoveQueuedItem & OnClearQueue mutate State.QueuedPrompts cleanly
            view.State.QueuedPrompts.QueuedPrompts.Add(new AwQueuedPromptItem("q1", "First queued prompt", "First queued prompt"));
            view.State.QueuedPrompts.QueuedPrompts.Add(new AwQueuedPromptItem("q2", "Second queued prompt", "Second queued prompt"));
            view.State.QueuedPrompts.NotifyChanged();
            Assert.Equal(2, view.State.QueuedPrompts.QueuedPrompts.Count);

            Assert.NotNull(view.OnRemoveQueuedItem);
            view.OnRemoveQueuedItem!("q1");
            Assert.Single(view.State.QueuedPrompts.QueuedPrompts);
            Assert.Equal("q2", view.State.QueuedPrompts.QueuedPrompts[0].Id);

            Assert.NotNull(view.OnClearQueue);
            view.OnClearQueue!();
            Assert.Empty(view.State.QueuedPrompts.QueuedPrompts);

            // 4. OnOpenCollab switches Explorer to Collab and projects live sessions
            Assert.NotNull(view.OnOpenCollab);
            view.OnOpenCollab!();
            Assert.Equal(AwExplorerTabKind.Collab, runtime.ExplorerState.ActiveTab);
            Assert.Contains(
                runtime.ExplorerState.Collab.StandaloneTasks,
                t => string.Equals(t.TaskId, pane.Id, StringComparison.Ordinal));

            // 5. OnEditCustomAgent opens the discovered custom agent markdown file as a File tab
            Assert.NotNull(view.OnEditCustomAgent);
            view.OnEditCustomAgent!("reviewer");
            var activeFileView = Assert.IsType<AwFileTabView>(runtime.ActiveProjectDock!.ActivePane!.Content);
            Assert.EndsWith("reviewer.agent.md", activeFileView.State.Location.FilePath, StringComparison.OrdinalIgnoreCase);

            // 6. OnFocusTaskOwner reactivates the Agent tab cleanly
            Assert.NotNull(view.OnFocusTaskOwner);
            view.OnFocusTaskOwner!(pane.Id);
            Assert.Equal(pane.Id, runtime.ActiveProjectDock.ActivePane!.Id);

            // 7. OnCreateCustomAgent opens Settings at skills-locations
            Assert.NotNull(view.OnCreateCustomAgent);
            view.OnCreateCustomAgent!();
            Assert.True(runtime.IsSettingsOpen);
            Assert.Equal("skills-locations", runtime.SettingsSection);
            runtime.CloseSettings();

            // 8. OnForkSession opens a forked Agent tab with cloned messages and fork banner
            Assert.NotNull(view.OnForkSession);
            view.OnForkSession!();
            var forkedPane = runtime.ActiveProjectDock.ActivePane!;
            Assert.NotEqual(pane.Id, forkedPane.Id);
            var forkedView = Assert.IsType<AwAgentGuiTabView>(forkedPane.Content);
            Assert.Equal(2, forkedView.State.Messages.Count);
            Assert.True(forkedView.State.HasForkBanner);

            // 9. OnContinueInTerminal launches a real CLI terminal tab with RunCommand (not an empty shell)
            Assert.NotNull(view.OnContinueInTerminal);
            view.OnContinueInTerminal!();
            var termPane = runtime.ActiveProjectDock.ActivePane!;
            var termItem = runtime.CurrentProject!.Items.First(i => string.Equals(i.Id, termPane.Id, StringComparison.Ordinal));
            Assert.Equal(ProjectItemKind.Terminal, termItem.Kind);
            Assert.False(string.IsNullOrWhiteSpace(termItem.RunCommand));
            Assert.Contains("claude", termItem.RunCommand!, StringComparison.OrdinalIgnoreCase);

            // 10. ReplaceAllInExplorerAsync replaces matches on disk and re-runs search cleanly
            var targetFile = Path.Combine(projectDir, "ReplaceSample.cs");
            File.WriteAllText(targetFile, "var alpha = 1;\nvar beta = alpha + 2;\n");
            await runtime.SearchInProjectAsync("alpha", ct);
            Assert.NotEmpty(runtime.ExplorerState.SearchResults);
            var replacedCount = await runtime.ReplaceAllInExplorerAsync("omega", ct);
            Assert.Equal(2, replacedCount);
            Assert.Equal("var omega = 1;\nvar beta = omega + 2;\n", File.ReadAllText(targetFile));

            runtime.Dispose();
        }
        finally
        {
            CleanupGlobalState();
        }
    }

    private sealed class UnregisteredProbeService
    {
    }

    private static string CreateSampleGitProject(string parentRoot, string name)
    {
        var dir = Path.Combine(parentRoot, name);
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(Path.Combine(dir, ".github", "agents"));

        File.WriteAllText(Path.Combine(dir, "Program.cs"), "Console.WriteLine(\"InitialVersion\");\n");
        File.WriteAllText(Path.Combine(dir, "README.md"), "# Sample Project\n");
        File.WriteAllText(Path.Combine(dir, "index.html"), "<!doctype html><html><body><h1>Preview</h1></body></html>\n");
        File.WriteAllText(
            Path.Combine(dir, ".github", "agents", "reviewer.agent.md"),
            """
            ---
            name: Code Reviewer
            description: Audits C# nullability and NativeAOT safety.
            ---

            Review code carefully.
            """);

        RunGit(dir, "init");
        RunGit(dir, "config user.email test@octopus.local");
        RunGit(dir, "config user.name OctopusTest");
        RunGit(dir, "add .");
        RunGit(dir, "commit -m \"Initial commit\"");

        // Introduce both a tracked modification and an untracked file for live git status + diff checks.
        File.WriteAllText(Path.Combine(dir, "Program.cs"), "Console.WriteLine(\"HelloAwAUI\");\n");
        File.WriteAllText(Path.Combine(dir, "notes.txt"), "Untracked working note\n");

        return dir;
    }

    private static void RunGit(string workingDirectory, string arguments)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "git",
                Arguments = arguments,
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            },
        };
        process.Start();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"git {arguments} failed ({process.ExitCode}): {stderr}");
        }
    }

    private static void PumpFrames(HeadlessPlatform platform, int count)
    {
        for (var i = 0; i < count; i++)
        {
            platform.RunFrame();
        }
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

    private static void CleanupGlobalState()
    {
        AwAppHost.Reset();
        AwAppHost.ConfigureOverrides = null;
        AwAppHost.PlatformBackend = null;
        AppLangResources.SetLanguage("zh-CN");
        ArcThemeManager.Apply(ArcThemeState.Default);
    }

    private sealed class IsolatedHostEnv : IDisposable
    {
        public IsolatedHostEnv()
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

        public void ConfigureHost(PlatformBackend? platform = null, Action<IServiceCollection>? extraOverrides = null)
        {
            AwAppHost.Reset();
            AwAppHost.PlatformBackend = platform;
            AwAppHost.ConfigureOverrides = services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IAppPaths>(Paths));
                services.Replace(ServiceDescriptor.Singleton<IAutoStartService, NoAutoStartService>());
                services.Replace(ServiceDescriptor.Singleton<ISecretStore>(new FileSecretStore(Paths)));
                services.Replace(ServiceDescriptor.Singleton(new UserHome(Paths.Home)));
                services.Replace(ServiceDescriptor.Singleton(new AgentCustomizationService(Paths.Home)));
                extraOverrides?.Invoke(services);
            };
        }

        public void Dispose() => Paths.Dispose();
    }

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

    private static async Task WaitUntilAsync(Func<bool> predicate, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (predicate())
            {
                return;
            }

            await Task.Delay(20, cancellationToken);
        }

        Assert.True(predicate(), "Timed out waiting for async integration condition.");
    }

    private static void CreateSampleDeclarativeViewPlugin(string builtinRoot)
    {
        var pluginDir = Path.Combine(builtinRoot, "test.live-panel");
        Directory.CreateDirectory(pluginDir);

        File.WriteAllText(
            Path.Combine(pluginDir, "plugin.json"),
            """
            {
              "schema": 1,
              "id": "test.live-panel",
              "name": "Live Panel Test",
              "version": "1.0.0",
              "description": "Integration test plugin for AwWorkbenchRuntime panel wiring.",
              "publisher": "Octopus",
              "engines": { "api": 0, "engine": ">=2.6.0" },
              "main": "main.js",
              "builtin": true,
              "activation": ["onStartup"],
              "contributes": {
                "panels": [
                  {
                    "id": "test.live-panel.panel",
                    "title": "Live Panel View",
                    "icon": "lucide:activity",
                    "scope": "global",
                    "order": 1
                  }
                ]
              }
            }
            """);

        File.WriteAllText(
            Path.Combine(pluginDir, "main.js"),
            """
            import { panels, ui } from 'octopus';

            export function activate(ctx) {
              ctx.subscriptions.push(
                panels.register('test.live-panel.panel', {
                  open() {
                    return {
                      render() {
                        return ui.column({ gap: 2 }, [
                          ui.text('Hello from live Jaunt plugin'),
                        ]);
                      },
                    };
                  },
                })
              );
            }
            """);
    }

    private sealed class FakeStreamingTransportFactory : IAwAgentTransportFactory
    {
        public bool FailStart { get; set; }

        public IAwAgentTransport Create(string agentId) => new FakeStreamingTransport(agentId, () => FailStart);

        private sealed class FakeStreamingTransport(string agentId, Func<bool> shouldFailStart) : IAwAgentTransport
        {
            private bool _connected;

            public event Action<AcpRuntimeEvent>? EventReceived;

            public bool IsConnected => _connected;

            public string? SessionId => _connected ? "sess-" + agentId : null;

            public int ProtocolVersion => 2;

            public string SourceLabel => "FakeACP";

            public AcpSessionModeState? Modes => null;

            public AcpSessionModelState? Models => null;

            public IReadOnlyList<AcpSessionConfigOption> ConfigOptions => [];

            public IReadOnlyList<AcpAvailableCommand> AvailableCommands => [];

            public Task<AcpSessionStartResult> StartAsync(
                AwAgentTransportStartRequest request,
                AcpSessionCallbacks callbacks,
                CancellationToken cancellationToken = default)
            {
                if (shouldFailStart())
                {
                    return Task.FromException<AcpSessionStartResult>(
                        new FileNotFoundException($"CLI binary for '{agentId}' is not installed on PATH."));
                }

                _connected = true;
                return Task.FromResult(new AcpSessionStartResult
                {
                    SessionId = "sess-" + agentId,
                });
            }

            public Task<AcpPromptResult> PromptAsync(
                string text,
                IReadOnlyList<AcpPromptAttachment>? attachments = null,
                Action? onPromptWritten = null,
                CancellationToken cancellationToken = default)
            {
                onPromptWritten?.Invoke();
                EventReceived?.Invoke(new AcpTextDeltaEvent("message", $"Streamed reply from {agentId}: {text}", "m-1"));
                return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
            }

            public Task CancelAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

            public Task SetModeAsync(string modeId, CancellationToken cancellationToken = default) => Task.CompletedTask;

            public Task SetModelAsync(string modelId, CancellationToken cancellationToken = default) => Task.CompletedTask;

            public Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default) => Task.CompletedTask;

            public Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken = default) => Task.CompletedTask;

            public ValueTask DisposeAsync()
            {
                _connected = false;
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class ReplayAndConfigTransportFactory : IAwAgentTransportFactory
    {
        private int _startCallCount;

        public int StartCallCount => Volatile.Read(ref _startCallCount);

        public string? LastResumeSessionId { get; private set; }

        public Task? StartGate { get; set; }

        public IAwAgentTransport Create(string agentId) => new ReplayTransport(this, agentId);

        private sealed class ReplayTransport(ReplayAndConfigTransportFactory owner, string agentId) : IAwAgentTransport
        {
            private bool _connected;

            public event Action<AcpRuntimeEvent>? EventReceived;

            public bool IsConnected => _connected;

            public string? SessionId => _connected ? (owner.LastResumeSessionId ?? "sess") + "-live" : null;

            public int ProtocolVersion => 2;

            public string SourceLabel => $"{agentId} acp";

            public AcpSessionModeState? Modes => null;

            public AcpSessionModelState? Models => null;

            public IReadOnlyList<AcpSessionConfigOption> ConfigOptions => [];

            public IReadOnlyList<AcpAvailableCommand> AvailableCommands => [];

            public async Task<AcpSessionStartResult> StartAsync(
                AwAgentTransportStartRequest request,
                AcpSessionCallbacks callbacks,
                CancellationToken cancellationToken = default)
            {
                Interlocked.Increment(ref owner._startCallCount);
                owner.LastResumeSessionId = request.ResumeSessionId;

                if (owner.StartGate is { } gate)
                {
                    await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                }

                // Emit session/load replay events BEFORE returning StartAsync (just like real AcpSessionRuntime).
                EventReceived?.Invoke(new AcpReplayResetEvent { IsReplay = true });
                EventReceived?.Invoke(new AcpUserMessageEvent("Inspect ", "u-1") { IsReplay = true });
                EventReceived?.Invoke(new AcpUserMessageEvent("layout engine", "u-1") { IsReplay = true });
                EventReceived?.Invoke(new AcpTextDeltaEvent("reasoning", "Checking AwDocking layout...", "a-1") { IsReplay = true });
                EventReceived?.Invoke(new AcpToolCallEvent(new AcpToolCallUpdate
                {
                    ToolCallId = "tc-replay-1",
                    Name = "Edit",
                    Title = "Edit AwTabContentRegistry.cs",
                    Status = "completed",
                    Diffs =
                    [
                        new AcpToolDiff
                        {
                            Path = "src/AwTabContentRegistry.cs",
                            OldText = "public Node CreateView() => View;",
                            NewText = "public Node CreateView() => _viewFactory is not null ? _viewFactory() : View;\n// popout-safe",
                        },
                    ],
                })
                {
                    IsReplay = true,
                });
                EventReceived?.Invoke(new AcpTextDeltaEvent("message", "Found the issue in `AwTabContentRegistry.cs`.", "a-1") { IsReplay = true });
                EventReceived?.Invoke(new AcpUsageEvent(new AcpContextUsage { Used = 42_000, Size = 100_000 }));

                var configOptions = new List<AcpSessionConfigOption>
                {
                    new()
                    {
                        Id = "model",
                        Name = "Model",
                        Category = "model",
                        Type = "select",
                        CurrentValue = "live-gemini-pro",
                        Options =
                        [
                            new AcpConfigSelectOption { Value = "live-gemini-pro", Name = "Gemini Live Pro", Description = "Real ACP model" },
                            new AcpConfigSelectOption { Value = "live-claude-opus", Name = "Claude Live Opus", Description = "Real ACP model" },
                        ],
                    },
                    new()
                    {
                        Id = "thought_level",
                        Name = "Effort",
                        Category = "thought_level",
                        Type = "select",
                        CurrentValue = "high",
                        Options =
                        [
                            new AcpConfigSelectOption { Value = "low", Name = "Low" },
                            new AcpConfigSelectOption { Value = "medium", Name = "Medium" },
                            new AcpConfigSelectOption { Value = "high", Name = "High" },
                            new AcpConfigSelectOption { Value = "extra", Name = "Extra" },
                        ],
                    },
                };

                _connected = true;
                return new AcpSessionStartResult
                {
                    Kind = "load",
                    SessionId = (request.ResumeSessionId ?? "sess") + "-live",
                    ConfigOptions = configOptions,
                };
            }

            public Task<AcpPromptResult> PromptAsync(
                string text,
                IReadOnlyList<AcpPromptAttachment>? attachments = null,
                Action? onPromptWritten = null,
                CancellationToken cancellationToken = default)
            {
                onPromptWritten?.Invoke();
                EventReceived?.Invoke(new AcpTextDeltaEvent("message", "Follow-up reply: " + text, "a-2"));
                return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
            }

            public Task CancelAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

            public Task SetModeAsync(string modeId, CancellationToken cancellationToken = default) => Task.CompletedTask;

            public Task SetModelAsync(string modelId, CancellationToken cancellationToken = default) => Task.CompletedTask;

            public Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default) => Task.CompletedTask;

            public Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken = default) => Task.CompletedTask;

            public ValueTask DisposeAsync()
            {
                _connected = false;
                return ValueTask.CompletedTask;
            }
        }
    }
}
