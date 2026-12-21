using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;
using AwA.Arc;
using AwAUI;
using AwAUI.UI;
using AwAUI.WebView;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.App.Activity;
using Octopus.App.Appearance.Overlays;
using Octopus.App.Explorer;
using Octopus.App.Files;
using Octopus.App.Plugins;
using Octopus.App.Plugins.Live;
using Octopus.Core.Agents;
using Octopus.Core.Plugins;
using Octopus.Plugins.Catalog;
using Octopus.Plugins.Jaunt;
using Octopus.Plugins.Runtime;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// End-to-end tests executing real JavaScript plugins (including built-in <c>octopus.session-telemetry</c>,
/// <c>octopus.git-gutter</c>, <c>octopus.agent-usage</c>, and <c>octopus.channel-telegram</c>) on
/// <see cref="JauntPluginRuntimeFactory"/> via <see cref="AwPluginRuntimeHost"/> and rendering their live
/// contributions through <c>AwAUI.Headless</c>.
/// </summary>
public sealed class LivePluginHostTests
{
    [Fact]
    public Task SessionTelemetry_builtin_plugin_activates_updates_status_bar_renders_popover_copies_diagnostics_and_cleans_up() =>
        RunOnUiThreadAsync(async ct =>
    {
        using var session = AwTestApp.Fresh();
        using var builtinRoot = CopyBuiltinPlugins("octopus.session-telemetry");
        using var telemetry = new SessionTelemetryService();

        await using var host = new AwPluginRuntimeHost(new AwPluginRuntimeHostOptions
        {
            BuiltinPluginRoots = [builtinRoot.Path],
            Paths = session.Paths,
            Settings = session.Settings,
            ThemeService = session.ThemeService,
            PlatformServices = session.PlatformServices,
            TelemetryService = telemetry,
        });

        Assert.IsType<JauntPluginRuntimeFactory>(host.RuntimeFactory);

        await host.StartAsync(ct);

        var telemetryPlugin = host.Manager.Find("octopus.session-telemetry");
        Assert.NotNull(telemetryPlugin);
        Assert.Equal(PluginHostState.Running, telemetryPlugin!.State);
        Assert.Null(telemetryPlugin.LastError);

        // Drive real SessionTelemetryService snapshots (high TPS + cache hit + 92% context pressure).
        telemetry.RegisterSession("sess-1", "claude", "Claude Code", "claude-sonnet-4");
        telemetry.SetActiveItem("sess-1");
        telemetry.RecordTurnStart("sess-1", "claude", "Claude Code", "claude-sonnet-4");
        telemetry.RecordTurnComplete(
            "sess-1",
            "claude",
            "Claude Code",
            "claude-sonnet-4",
            new AcpUsage
            {
                InputTokens = 1_200,
                CachedReadTokens = 3_600,
                OutputTokens = 480,
                TotalTokens = 5_280,
            },
            elapsedSeconds: 4.0);
        telemetry.RecordContextUsage("sess-1", used: 184_000, size: 200_000, costAmount: 0.042, costCurrency: "USD");

        await WaitUntilAsync(
            () => host.StatusBar.VisibleItems.Any(static i =>
                i.Id == "octopus.session-telemetry.metrics"
                && i.Text.Contains("tok/s", StringComparison.Ordinal)),
            timeoutMs: 5000,
            ct);

        var barItem = Assert.Single(host.StatusBar.VisibleItems, static i => i.Id == "octopus.session-telemetry.metrics");
        Assert.Equal("octopus.session-telemetry", barItem.PluginId);
        Assert.Equal(AwPluginStatusBarAlignment.Left, barItem.Alignment);
        Assert.Contains("tok/s", barItem.Text, StringComparison.Ordinal);
        Assert.Equal("zap", barItem.IconName);

        // High context usage (>=85%) should also emit item decoration and (>=90%) warning notification.
        await WaitUntilAsync(
            () => host.ItemDecorations.Any(static d => d.ItemId == "sess-1" && d.Badge == "92%")
                && host.Notifications.Any(static n => n.PluginId == "octopus.session-telemetry"),
            timeoutMs: 5000,
            ct);

        // Mount AwPluginStatusBar in AwAUI.Headless and confirm the live pill renders.
        using (var barHandle = session.MountNode(host.StatusBar.CreateStatusBarComponent(), new Size(640, 40)))
        {
            var pill = FindByAttribute(barHandle.Root.RootElement, "data-item-id", "octopus.session-telemetry.metrics");
            Assert.NotNull(pill);
            Assert.Equal("octopus.session-telemetry", pill!.GetAttribute("data-plugin-id"));
        }

        // Click the status bar item -> renders real JS telemetry HUD popover through AwPluginPanelHost + AwPluginUiRenderer.
        await using (var popover = await host.StatusBar.ClickStatusBarItemAsync("octopus.session-telemetry.metrics", ct))
        {
            Assert.NotNull(popover);
            Assert.NotNull(popover!.Tree);
            using var popoverHandle = session.MountNode(popover.CreatePanelHost(), new Size(420, 560));
            Assert.NotNull(FindByAttribute(popoverHandle.Root.RootElement, "data-slot", "plugin-panel-host"));
            Assert.NotNull(FindByAttribute(popoverHandle.Root.RootElement, "data-plugin-type", "Ring"));
            Assert.NotNull(FindByAttribute(popoverHandle.Root.RootElement, "data-plugin-type", "Section"));
        }

        // Execute real diagnostics copy command -> writes clipboard + emits ui.toast renderable by AwPluginToastBody.
        var copyResult = await host.ExecuteCommandAsync("octopus.session-telemetry.copyDiagnostics", null, ct);
        Assert.True(copyResult is JsonValue copied && copied.TryGetValue<bool>(out var ok) && ok);

        var clipboardText = await session.PlatformServices.Clipboard.GetTextAsync(ct);
        Assert.NotNull(clipboardText);
        Assert.Contains("claude-sonnet-4", clipboardText!, StringComparison.Ordinal);

        await WaitUntilAsync(() => host.Toasts.Any(static t => t.PluginId == "octopus.session-telemetry"), timeoutMs: 3000, ct);
        var toastRecord = host.Toasts.Last(static t => t.PluginId == "octopus.session-telemetry");
        using (var toastHandle = session.MountNode(host.WorkbenchModule.CreateToastBody(toastRecord, telemetryPlugin), new Size(420, 140)))
        {
            Assert.NotNull(FindByAttribute(toastHandle.Root.RootElement, "data-slot", "plugin-toast-body"));
        }

        // Unload plugin -> all status bar items, decorations, and surfaces must be cleaned up with zero leaks.
        await host.UnloadPluginAsync("octopus.session-telemetry", ct);
        Assert.Null(host.Manager.Find("octopus.session-telemetry"));
        Assert.Empty(host.StatusBar.VisibleItems);
        Assert.Empty(host.ItemDecorations);
        Assert.Equal(0, host.Surfaces.ActiveSurfaceCount);
    });

    [Fact]
    public Task GitGutter_builtin_plugin_activates_maps_real_git_diff_hunks_to_code_editor_renders_slot_and_viewzone_and_reverts() =>
        RunOnUiThreadAsync(async ct =>
    {
        using var session = AwTestApp.Fresh();
        using var builtinRoot = CopyBuiltinPlugins("octopus.git-gutter");
        using var repo = CreateGitRepoWithUnstagedChanges();

        await using var host = new AwPluginRuntimeHost(new AwPluginRuntimeHostOptions
        {
            BuiltinPluginRoots = [builtinRoot.Path],
            Paths = session.Paths,
            Settings = session.Settings,
            ThemeService = session.ThemeService,
            PlatformServices = session.PlatformServices,
            ProjectContext = new SingleProjectContext(repo.RepoRoot),
        });

        await host.StartAsync(ct);

        // Mount a real AwFileTabView (CodeEditor) displaying the modified tracked file.
        using var fileState = new AwFileTabState(AwFileLocation.Of(repo.DemoFilePath));
        fileState.LoadCleanText(await File.ReadAllTextAsync(repo.DemoFilePath, ct));
        CodeEditor? liveEditor = null;
        var fileView = new AwFileTabView
        {
            State = fileState,
            OnCodeEditorReady = editor => liveEditor = editor,
        };

        using var editorHandle = session.MountNode(fileView, new Size(900, 520));
        Assert.NotNull(liveEditor);

        // Registering the editor fires `onEditor`, which activates real octopus.git-gutter.
        host.RegisterEditor("ed-demo", repo.DemoFilePath, liveEditor!, languageId: "csharp");

        await WaitUntilAsync(
            () => host.Manager.Find("octopus.git-gutter")?.State == PluginHostState.Running,
            timeoutMs: 8000,
            ct);
        var gitGutter = host.Manager.Find("octopus.git-gutter");
        Assert.NotNull(gitGutter);
        Assert.Null(gitGutter!.LastError);

        // Wait for real git.diffHunks -> all textEditor.setDecorations calls (added + modified) + context update.
        await WaitUntilAsync(
            () =>
            {
                var current = liveEditor!.GetGitLineChanges();
                return current.Any(static c => c.Kind == CodeEditorGitChangeKind.Modified)
                    && current.Any(static c => c.Kind == CodeEditorGitChangeKind.Added)
                    && host.Context.EvaluateWhen("octopus.git-gutter.hasHunks");
            },
            timeoutMs: 8000,
            ct);

        var changes = liveEditor!.GetGitLineChanges();
        Assert.Contains(changes, static c => c.Kind == CodeEditorGitChangeKind.Modified);
        Assert.Contains(changes, static c => c.Kind == CodeEditorGitChangeKind.Added);
        Assert.True(host.Context.EvaluateWhen("octopus.git-gutter.hasHunks"));

        // Render the real `file.header.actions` slot contributed by octopus.git-gutter.
        var slotSurfaces = await host.Slots.RenderSlotAsync(
            "file.header.actions",
            new JsonObject { ["filePath"] = repo.DemoFilePath },
            ct);
        Assert.Single(slotSurfaces);
        await using (var slotSurface = slotSurfaces[0])
        {
            using var slotHandle = session.MountNode(slotSurface.RenderNode(), new Size(420, 80));
            Assert.NotNull(FindByAttribute(slotHandle.Root.RootElement, "data-plugin-type", "Row"));
            Assert.NotNull(FindByAttribute(slotHandle.Root.RootElement, "data-plugin-type", "Button"));
        }

        // Trigger real `octopus.git-gutter.previewHunk` command -> opens a declarative inline ViewZone.
        await host.ExecuteCommandAsync("octopus.git-gutter.previewHunk", null, ct);
        await WaitUntilAsync(() => host.TextEditors.GetViewZones("ed-demo").Count > 0, timeoutMs: 5000, ct);
        var zone = Assert.Single(host.TextEditors.GetViewZones("ed-demo"));
        Assert.Equal("git-hunk-preview", zone.ZoneId);
        Assert.NotNull(zone.Tree);
        using (var zoneHandle = session.MountNode(new AwPluginUiRenderer(zone.EventSink).Render(zone.Tree), new Size(560, 260)))
        {
            Assert.NotNull(FindByAttribute(zoneHandle.Root.RootElement, "data-plugin-type", "Card"));
        }

        // Trigger real `octopus.git-gutter.revertHunk` command -> applies range edit directly onto CodeEditor.
        var beforeRevert = liveEditor.GetText();
        await host.ExecuteCommandAsync("octopus.git-gutter.revertHunk", null, ct);
        await WaitUntilAsync(() => !string.Equals(liveEditor.GetText(), beforeRevert, StringComparison.Ordinal), timeoutMs: 5000, ct);
        Assert.Contains("return \"v1\";", liveEditor.GetText(), StringComparison.Ordinal);

        // Unload git-gutter -> all CodeEditor gutter decorations, ViewZones, slots, and context keys are cleared.
        await host.UnloadPluginAsync("octopus.git-gutter", ct);
        Assert.Empty(liveEditor.GetGitLineChanges());
        Assert.Empty(host.TextEditors.GetViewZones("ed-demo"));
        Assert.False(host.Context.EvaluateWhen("octopus.git-gutter.hasHunks"));
        Assert.Empty(host.Slots.EntriesFor("file.header.actions"));
    });

    [Fact]
    public Task AgentUsage_and_channel_builtin_plugins_activate_publish_usage_render_indicator_popover_and_history_view() =>
        RunOnUiThreadAsync(async ct =>
    {
        using var session = AwTestApp.Fresh();
        using var builtinRoot = CopyBuiltinPlugins("octopus.agent-usage", "octopus.channel-telegram");
        var scanner = new StubAgentScanner(
            new AgentInstallation
            {
                AgentId = "grok",
                Path = "/usr/local/bin/grok",
                Version = "1.0.0",
            });

        await using var host = new AwPluginRuntimeHost(new AwPluginRuntimeHostOptions
        {
            BuiltinPluginRoots = [builtinRoot.Path],
            Paths = session.Paths,
            Settings = session.Settings,
            ThemeService = session.ThemeService,
            PlatformServices = session.PlatformServices,
            AgentScanner = scanner,
        });

        await host.StartAsync(ct);

        // Confirm both built-in plugins were discovered by PluginCatalog.
        var telegramPkg = host.Catalog.Find("octopus.channel-telegram");
        Assert.NotNull(telegramPkg);
        Assert.Equal(PluginStatus.Enabled, telegramPkg!.Status);
        Assert.Contains(telegramPkg.Manifest!.Contributes.Channels, static c => c.Id == "telegram");

        // Fire `onAgentInstalled:grok` -> activates real octopus.agent-usage without spawning external CLI processes.
        await host.FireActivationEventAsync("onAgentInstalled:grok", ct);

        await WaitUntilAsync(
            () => host.Manager.Find("octopus.agent-usage")?.State == PluginHostState.Running,
            timeoutMs: 8000,
            ct);
        var usagePlugin = host.Manager.Find("octopus.agent-usage");
        Assert.NotNull(usagePlugin);
        Assert.Null(usagePlugin!.LastError);

        // Verify usage provider claimed grok and published indicator state.
        await WaitUntilAsync(
            () => host.StatusBar.Indicators.Any(static i => i.Id == "octopus.agent-usage.indicator")
                && string.Equals(host.UsageRegistry.ProviderOf("grok"), "octopus.agent-usage", StringComparison.Ordinal),
            timeoutMs: 5000,
            ct);

        var indicator = Assert.Single(host.StatusBar.Indicators, static i => i.Id == "octopus.agent-usage.indicator");
        Assert.True(indicator.Visible);
        Assert.Equal("gauge", indicator.IconName);

        // Click the indicator -> renders real tabbed usage popover tree through AwPluginPanelHost + AwAUI.Headless.
        await using (var popover = await host.StatusBar.ClickIndicatorAsync("octopus.agent-usage.indicator", ct))
        {
            Assert.NotNull(popover);
            Assert.NotNull(popover!.Tree);
            using var popoverHandle = session.MountNode(popover.CreatePanelHost(), new Size(420, 520));
            Assert.NotNull(FindByAttribute(popoverHandle.Root.RootElement, "data-slot", "plugin-panel-host"));
            Assert.NotNull(FindByAttribute(popoverHandle.Root.RootElement, "data-plugin-type", "Column"));
        }

        // Open real `octopus.agent-usage.history` view via `<viewId>.open` command and render in AwAUI.Headless.
        await host.ExecuteCommandAsync("octopus.agent-usage.history.open", null, ct);
        var historyView = Assert.Single(host.Views.OpenViews, static v => v.ViewId == "octopus.agent-usage.history");
        Assert.NotNull(historyView.Tree);
        using (var historyHandle = session.MountNode(historyView.CreatePanelHost(), new Size(760, 540)))
        {
            Assert.NotNull(FindByAttribute(historyHandle.Root.RootElement, "data-slot", "plugin-panel-host"));
        }

        await historyView.DisposeAsync();

        // Unload agent-usage -> indicator and usage provider registration are released cleanly.
        await host.UnloadPluginAsync("octopus.agent-usage", ct);
        Assert.Empty(host.StatusBar.Indicators);
        Assert.Null(host.UsageRegistry.ProviderOf("grok"));
        Assert.Empty(host.Views.OpenViews);
    });

    [Fact]
    public Task LivePluginHost_bridges_panels_sidebar_menus_themes_overlays_custom_editor_and_webview_with_event_roundtrip_and_cleanup() =>
        RunOnUiThreadAsync(async ct =>
    {
        using var session = AwTestApp.Fresh();
        using var pluginRoot = CreateComprehensiveFeaturePlugin();
        var explorerState = new AwExplorerPanelState("/tmp/demo-project");
        var effectsState = new AwThemeEffectsState();

        var targetCsv = Path.Combine(session.Paths.Root, "metrics.csv");
        await File.WriteAllTextAsync(targetCsv, "name,value\nalpha,10\n", ct);

        await using var host = new AwPluginRuntimeHost(new AwPluginRuntimeHostOptions
        {
            BuiltinPluginRoots = [pluginRoot.Path],
            Paths = session.Paths,
            Settings = session.Settings,
            ThemeService = session.ThemeService,
            EffectsState = effectsState,
            ExplorerState = explorerState,
            PlatformServices = session.PlatformServices,
        });

        await host.StartAsync(ct);

        var plugin = host.Manager.Find("demo.full-host");
        Assert.NotNull(plugin);
        Assert.Equal(PluginHostState.Running, plugin!.State);
        Assert.Null(plugin.LastError);

        // 1. Panel synced to AwExplorerPanelState + interactive button click event round-trip (view.event -> view.update).
        Assert.Contains(explorerState.PluginPanels, static p => p.Id == "demo.full-host.panel");
        await WaitUntilAsync(
            () => host.Panels.Find("demo.full-host.panel")?.Badge == "NEW",
            timeoutMs: 3000,
            ct);

        await using (var panelSurface = await host.Panels.OpenPanelAsync("demo.full-host.panel", null, ct))
        {
            var initialJson = panelSurface.Tree?.ToJsonString() ?? string.Empty;
            Assert.Contains("Count: 0", initialJson, StringComparison.Ordinal);

            using (var panelHandle = session.MountNode(panelSurface.CreatePanelHost(), new Size(460, 420)))
            {
                Assert.NotNull(FindByAttribute(panelHandle.Root.RootElement, "data-slot", "plugin-panel-host"));
                Assert.NotNull(FindByAttribute(panelHandle.Root.RootElement, "data-plugin-type", "Button"));
            }

            // Locate the button's $h handler id and fire it back into the Jaunt runtime.
            var handlerId = FindFirstHandlerId(panelSurface.Tree, "onClick");
            Assert.NotNull(handlerId);
            await panelSurface.FireEventAsync(handlerId!, null, ct);

            await WaitUntilAsync(
                () => (panelSurface.Tree?.ToJsonString() ?? string.Empty).Contains("Count: 1", StringComparison.Ordinal),
                timeoutMs: 3000,
                ct);
        }

        // 2. Sidebar section items & activation callback.
        Assert.Contains(host.Sidebar.Sections, static s => s.Id == "demo.full-host.section");
        var sectionItems = await host.Sidebar.GetSectionItemsAsync("demo.full-host.section", ct);
        Assert.Single(sectionItems);
        await host.Sidebar.ActivateSectionItemAsync("demo.full-host.section", "item-1", ct);
        await WaitUntilAsync(() => host.Toasts.Any(static t => t.Message.Contains("Activated item-1", StringComparison.Ordinal)), timeoutMs: 3000, ct);

        // 3. Menus & command execution.
        var menuEntries = host.Menus.GetEntries(AwPluginMenusHost.EditorContext);
        var menuEntry = Assert.Single(menuEntries, static m => m.CommandId == "demo.full-host.ping");
        var pingResult = await host.Menus.ExecuteAsync(menuEntry, new JsonObject { ["source"] = "editor" }, ct);
        Assert.Equal("pong:editor", pingResult?.GetValue<string>());

        // 4. Theme registration + override -> drives AwThemeService & AwThemeEffectsState.
        Assert.Contains(host.Themes.Available, static t => t.Key == "demo.full-host/aurora");
        host.Themes.Choose(ThemeAppearance.Light, "demo.full-host/aurora");
        Assert.NotNull(session.ThemeService.ActiveComposedTheme);
        Assert.Equal("#0EA5E9", session.ThemeService.ActiveComposedTheme!.Accent, StringComparer.OrdinalIgnoreCase);

        // 5. Overlay registration -> drives AwThemeEffectsState & renders AwPluginOverlayLayer in AwAUI.Headless.
        await WaitUntilAsync(() => effectsState.PluginOverlays.Any(static o => o.OverlayId == "aurora-rim"), timeoutMs: 3000, ct);
        using (var overlayHandle = session.MountNode(new AwPluginOverlayLayer { IsComposerHost = true, EffectsState = effectsState }, new Size(480, 140)))
        {
            Assert.NotNull(FindByAttribute(overlayHandle.Root.RootElement, "data-overlay", "plugin-composer"));
        }

        // 6. Custom file editor -> reads/writes scoped document & renders AwPluginCustomEditorView in AwAUI.Headless.
        Assert.Contains(host.CustomEditors.MatchFile(targetCsv), static e => e.Id == "demo.full-host.csv");
        await using (var customEditorSession = await host.CustomEditors.OpenCustomEditorAsync("demo.full-host.csv", targetCsv, cancellationToken: ct))
        {
            Assert.Contains("alpha,10", customEditorSession.Surface.Tree?.ToJsonString() ?? string.Empty, StringComparison.Ordinal);
            using var customHandle = session.MountNode(customEditorSession.CreateView(), new Size(640, 420));
            Assert.NotNull(FindByAttribute(customHandle.Root.RootElement, "data-slot", "plugin-custom-editor"));

            Assert.True(await customEditorSession.Surface.SaveAsync(ct));
            Assert.Contains("saved-by-plugin", await File.ReadAllTextAsync(targetCsv, ct), StringComparison.Ordinal);
        }

        // 7. Custom WebView panel -> enforces AutoFreezeOnOverlay == true & bidirectional postMessage bridge.
        var webBackend = new HeadlessWebViewBackend();
        await using (var webSession = await host.Panels.OpenWebviewPanelAsync("demo.full-host.webpanel", null, ct))
        {
            var webHost = webSession.CreateWebviewHost(webBackend);
            using var webHandle = session.MountNode(webHost, new Size(540, 360));
            Assert.True(webHost.IsAutoFreezeOnOverlayEnabled);
            Assert.NotNull(webHost.ActiveWebView);
            Assert.True(webHost.ActiveWebView!.AutoFreezeOnOverlay);
            Assert.Contains("Demo Webview", webSession.Html ?? string.Empty, StringComparison.Ordinal);

            // Simulate message from webview JS -> plugin JS -> plugin replies via webview.postMessage.
            webSession.ForwardMessageToPlugin("""{"type":"hello","value":42}""");
            await WaitUntilAsync(
                () => webSession.MessagesToWebview.Any(static m => m.Contains("\"echo\":42", StringComparison.Ordinal)),
                timeoutMs: 3000,
                ct);
        }

        // 8. Unload plugin -> verify zero leaks across EVERY bridge.
        await host.UnloadPluginAsync("demo.full-host", ct);
        Assert.Empty(host.Panels.Items);
        Assert.Empty(explorerState.PluginPanels);
        Assert.Empty(host.Sidebar.Sections);
        Assert.Empty(host.Menus.All);
        Assert.Empty(effectsState.PluginOverlays);
        Assert.Empty(host.CustomEditors.Editors);
        Assert.Equal(0, host.Webviews.ActiveSessionCount);
        Assert.Equal(0, host.Surfaces.ActiveSurfaceCount);
        Assert.DoesNotContain(host.Themes.Available, static t => t.PluginId == "demo.full-host");
    });

    // ---------------------------------------------------------------- helpers

    /// <summary>
    /// Runs an async test body with a single-threaded <see cref="SynchronizationContext"/> so every continuation
    /// resumes on the same UI thread that created <see cref="AwTestApp.Fresh"/> and <c>HeadlessPlatform</c>.
    /// </summary>
    private static Task RunOnUiThreadAsync(Func<CancellationToken, Task> body)
    {
        var ct = TestContext.Current.CancellationToken;
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            using var syncContext = new SingleThreadSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(syncContext);
            try
            {
                var task = body(ct);
                task.ContinueWith(
                    _ => syncContext.Complete(),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                syncContext.Pump();
                task.GetAwaiter().GetResult();
                tcs.SetResult();
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(null);
            }
        })
        {
            IsBackground = true,
            Name = "AwAUI-LivePluginTest-UI",
        };
        thread.Start();
        return tcs.Task;
    }

    private sealed class SingleThreadSynchronizationContext : SynchronizationContext, IDisposable
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = [];

        public override void Post(SendOrPostCallback d, object? state)
        {
            try
            {
                _queue.Add((d, state));
            }
            catch (InvalidOperationException)
            {
            }
        }

        public void Complete() => _queue.CompleteAdding();

        public void Pump()
        {
            foreach (var (callback, state) in _queue.GetConsumingEnumerable())
            {
                callback(state);
            }
        }

        public void Dispose() => _queue.Dispose();
    }

    private static string ResolveRepoBuiltinPluginsRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "Octopus.App", "BuiltinPlugins");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate src/Octopus.App/BuiltinPlugins from test base directory.");
    }

    private static TempDir CopyBuiltinPlugins(params string[] pluginIds)
    {
        var sourceRoot = ResolveRepoBuiltinPluginsRoot();
        var temp = new TempDir("octopus-awaui-builtins-");
        foreach (var id in pluginIds)
        {
            var src = Path.Combine(sourceRoot, id);
            var dst = Path.Combine(temp.Path, id);
            CopyDirectory(src, dst);
        }

        return temp;
    }

    private static void CopyDirectory(string sourceDir, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);
        foreach (var file in Directory.EnumerateFiles(sourceDir))
        {
            File.Copy(file, Path.Combine(destinationDir, Path.GetFileName(file)), overwrite: true);
        }

        foreach (var subDir in Directory.EnumerateDirectories(sourceDir))
        {
            CopyDirectory(subDir, Path.Combine(destinationDir, Path.GetFileName(subDir)));
        }
    }

    private static TempGitRepo CreateGitRepoWithUnstagedChanges()
    {
        var temp = new TempDir("octopus-awaui-gitgutter-");
        var demoFile = Path.Combine(temp.Path, "Demo.cs");
        RunGit(temp.Path, "init");
        RunGit(temp.Path, "config user.email test@octopus.local");
        RunGit(temp.Path, "config user.name TestUser");
        File.WriteAllText(
            demoFile,
            "public sealed class Demo\n{\n    public string Run()\n    {\n        return \"v1\";\n    }\n}\n");
        RunGit(temp.Path, "add Demo.cs");
        RunGit(temp.Path, "commit -m initial");

        // Modify line 5 and append an extra helper method so we get both Modified and Added hunks.
        File.WriteAllText(
            demoFile,
            "public sealed class Demo\n{\n    public string Run()\n    {\n        return \"v2-modified\";\n    }\n\n    public int Extra() => 42;\n}\n");

        return new TempGitRepo(temp, demoFile);
    }

    private static void RunGit(string workingDir, string arguments)
    {
        var psi = new ProcessStartInfo("git", arguments)
        {
            WorkingDirectory = workingDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start git process.");
        proc.WaitForExit(15_000);
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"git {arguments} failed: {proc.StandardError.ReadToEnd()}");
        }
    }

    private static TempDir CreateComprehensiveFeaturePlugin()
    {
        var temp = new TempDir("octopus-awaui-demo-plugin-");
        var pluginDir = Path.Combine(temp.Path, "demo.full-host");
        Directory.CreateDirectory(pluginDir);

        File.WriteAllText(
            Path.Combine(pluginDir, "plugin.json"),
            """
            {
              "schema": 1,
              "id": "demo.full-host",
              "name": "Demo Full Host Plugin",
              "version": "1.0.0",
              "description": "Exercises panels, sidebar, menus, themes, overlays, custom editors, and webview.",
              "publisher": "Octopus",
              "engines": { "api": 0, "engine": ">=2.6.0" },
              "main": "main.js",
              "builtin": true,
              "activation": ["onStartup"],
              "permissions": {
                "theme": true,
                "webview": true
              },
              "contributes": {
                "commands": [
                  { "id": "demo.full-host.ping", "title": "Ping Demo", "icon": "lucide:zap", "category": "Demo" }
                ],
                "menus": {
                  "editor/context": [
                    { "command": "demo.full-host.ping", "group": "demo", "order": 1 }
                  ]
                },
                "panels": [
                  { "id": "demo.full-host.panel", "title": "Demo Panel", "icon": "lucide:activity", "scope": "global", "order": 1 },
                  { "id": "demo.full-host.webpanel", "title": "Demo Web", "icon": "lucide:globe", "scope": "global", "order": 2, "renderer": "webview", "entry": "panel.html" }
                ],
                "sidebarSections": [
                  { "id": "demo.full-host.section", "title": "Demo Section", "icon": "lucide:list" }
                ],
                "editors": [
                  { "id": "demo.full-host.csv", "title": "CSV Inspector", "icon": "lucide:file-text", "selector": ["*.csv"], "priority": "option", "access": "readwrite" }
                ]
              }
            }
            """);

        File.WriteAllText(
            Path.Combine(pluginDir, "panel.html"),
            "<!doctype html><html><body><h1>Demo Webview</h1></body></html>");

        File.WriteAllText(
            Path.Combine(pluginDir, "main.js"),
            """
            import { commands, editors, overlays, panels, sidebar, theme, ui } from 'octopus';

            export function activate(ctx) {
              ctx.subscriptions.push(
                commands.register('demo.full-host.ping', arg => `pong:${arg?.source ?? 'none'}`)
              );

              panels.setBadge('demo.full-host.panel', 'NEW', { color: 'accent', tooltip: 'Demo badge' });
              ctx.subscriptions.push(
                panels.register('demo.full-host.panel', {
                  open() {
                    const count = ui.state(0);
                    return {
                      render() {
                        return ui.column({ gap: 2 }, [
                          ui.text(`Count: ${count.get()}`),
                          ui.button({ label: 'Increment', variant: 'primary', onClick: () => count.set(count.get() + 1) }),
                        ]);
                      },
                    };
                  },
                })
              );

              ctx.subscriptions.push(
                panels.register('demo.full-host.webpanel', {
                  open(viewCtx) {
                    const sub = viewCtx.webview?.onDidReceiveMessage(msg => {
                      viewCtx.webview.postMessage({ echo: msg?.value ?? null });
                    });
                    return {
                      render() { return ui.text('Webview fallback'); },
                      dispose() { sub?.dispose(); },
                    };
                  },
                })
              );

              ctx.subscriptions.push(
                sidebar.registerSection('demo.full-host.section', {
                  getItems: () => [{ id: 'item-1', label: 'First Item' }],
                  onActivate: id => ui.toast(`Activated ${id}`, { kind: 'info' }),
                })
              );

              ctx.subscriptions.push(
                theme.register('aurora', {
                  name: 'Aurora Light',
                  appearance: 'light',
                  accent: '#0EA5E9',
                  colors: {
                    Background: '#FFFFFF',
                    Surface: '#F8FAFC',
                    Foreground: '#0F172A',
                  },
                })
              );

              ctx.subscriptions.push(
                overlays.register('aurora-rim', {
                  anchor: 'composer.border',
                  opacity: 0.85,
                  layers: [
                    { kind: 'gradientBorder', colors: ['#38BDF8', '#818CF8'], thickness: 1.5, animated: true },
                  ],
                })
              );

              ctx.subscriptions.push(
                editors.register('demo.full-host.csv', {
                  async open(doc) {
                    const content = await doc.readText();
                    return {
                      render() {
                        return ui.column({ gap: 1 }, [
                          ui.text(`CSV: ${doc.name}`),
                          ui.text(content),
                        ]);
                      },
                      async save() {
                        await doc.writeText(`${content}saved-by-plugin,1\n`);
                      },
                    };
                  },
                })
              );
            }
            """);

        return temp;
    }

    private static string? FindFirstHandlerId(JsonNode? node, string propName)
    {
        if (node is JsonObject obj)
        {
            if (obj["p"] is JsonObject props
                && props[propName] is JsonObject handlerObj
                && handlerObj["$h"] is JsonValue val
                && val.TryGetValue<string>(out var id))
            {
                return id;
            }

            if (obj["c"] is JsonArray children)
            {
                foreach (var child in children)
                {
                    if (FindFirstHandlerId(child, propName) is { } found)
                    {
                        return found;
                    }
                }
            }
        }

        return null;
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs, CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (predicate())
            {
                return;
            }

            await Task.Delay(25, cancellationToken);
        }

        Assert.True(predicate(), $"Condition was not satisfied within {timeoutMs} ms.");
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

    private sealed class TempDir : IDisposable
    {
        public TempDir(string prefix)
        {
            Path = Directory.CreateTempSubdirectory(prefix).FullName;
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private sealed class TempGitRepo(TempDir dir, string demoFilePath) : IDisposable
    {
        public string RepoRoot { get; } = dir.Path;

        public string DemoFilePath { get; } = demoFilePath;

        public void Dispose() => dir.Dispose();
    }

    private sealed class SingleProjectContext : IPluginProjectContext
    {
        public SingleProjectContext(string path)
        {
            Current = new PluginProjectInfo("proj-git-demo", "GitDemo", path, null);
            All = [Current];
        }

        public PluginProjectInfo? Current { get; }

        public IReadOnlyList<PluginProjectInfo> All { get; }

        public event EventHandler? CurrentChanged
        {
            add { }
            remove { }
        }

        public event EventHandler? ProjectsChanged
        {
            add { }
            remove { }
        }
    }

    private sealed class StubAgentScanner : IAgentScanner
    {
        private readonly AgentScanResult _result;

        public StubAgentScanner(params AgentInstallation[] installations)
        {
            _result = new AgentScanResult
            {
                ScannedAt = DateTimeOffset.UtcNow,
                Installations = installations.ToList(),
            };
        }

        public AgentScanResult Current => _result;

        public bool IsScanning => false;

        public event EventHandler? Changed
        {
            add { }
            remove { }
        }

        public AgentInstallation? Find(string agentId) =>
            _result.Installations.FirstOrDefault(i => string.Equals(i.AgentId, agentId, StringComparison.OrdinalIgnoreCase));

        public Task LoadCacheAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<AgentScanResult> ScanAsync(CancellationToken cancellationToken = default) => Task.FromResult(_result);
    }
}
