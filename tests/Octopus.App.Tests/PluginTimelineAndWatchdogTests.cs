using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.App.Composition;
using Octopus.App.Plugins;
using Octopus.App.Plugins.Settings;
using Octopus.App.Services;
using Octopus.Platform;
using Octopus.Plugins;
using Octopus.Plugins.Catalog;
using Octopus.Plugins.Jaunt;
using Octopus.Plugins.Marketplace;
using Octopus.Plugins.Packages;
using Octopus.Plugins.Runtime;
using Octopus.Plugins.Runtime.Modules;
using Octopus.Plugins.Skills;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class PluginTimelineAndWatchdogTests
{
    [Fact]
    public void Watchdog_classifies_health_grades_and_auto_pauses_overbudget_overlays()
    {
        // Healthy running plugin.
        var (healthy, healthyReason) = PluginWatchdog.EvaluateHealth(
            PluginHostState.Running,
            isEnabled: true,
            new PluginRuntimeStats(Turns: 25, Mailbox: 0, LongestTurnMs: 12.5, TrackedBytes: 512_000, TotalTurnMs: 100, CoalescedDropped: 18),
            activeTimers: 2,
            overlayAutoPaused: false,
            lastError: null);
        Assert.Equal(PluginHealthGrade.Healthy, healthy);
        Assert.Null(healthyReason);

        // Warning: elevated peak turn latency.
        var (warn, warnReason) = PluginWatchdog.EvaluateHealth(
            PluginHostState.Running,
            isEnabled: true,
            new PluginRuntimeStats(Turns: 10, Mailbox: 0, LongestTurnMs: 320, TrackedBytes: 1_000_000, TotalTurnMs: 400),
            activeTimers: 1,
            overlayAutoPaused: false,
            lastError: null);
        Assert.Equal(PluginHealthGrade.Warning, warn);
        Assert.NotNull(warnReason);

        // Critical: mailbox backpressure.
        var (critical, criticalReason) = PluginWatchdog.EvaluateHealth(
            PluginHostState.Running,
            isEnabled: true,
            new PluginRuntimeStats(Turns: 100, Mailbox: 1200, LongestTurnMs: 20, TrackedBytes: 1_000_000),
            activeTimers: 1,
            overlayAutoPaused: false,
            lastError: null);
        Assert.Equal(PluginHealthGrade.Critical, critical);
        Assert.NotNull(criticalReason);

        // Overlay frame-budget circuit breaker: 12 consecutive overruns auto-pause the offending plugin.
        var overlays = new PluginOverlays();
        const string pluginId = "acme.heavy-overlay";
        Assert.True(overlays.Set(pluginId, "fx", JsonNode.Parse("""
            {"anchor":"composer.above","layers":[{"kind":"particles","shape":"spark","count":16,"speed":1.0}]}
            """)));
        var active = overlays.Snapshot;
        Assert.Single(active);

        for (var i = 0; i < PluginOverlays.AutoPauseConsecutiveOverruns; i++)
        {
            overlays.RecordFrameTiming(14.5, active);
        }

        Assert.True(overlays.IsPluginPaused(pluginId));
        Assert.True(overlays.IsPluginAutoPaused(pluginId));
        Assert.Empty(overlays.Snapshot);

        // Watchdog reflects auto-paused overlay as Critical.
        var (overlayCrit, _) = PluginWatchdog.EvaluateHealth(
            PluginHostState.Running,
            isEnabled: true,
            new PluginRuntimeStats(1, 0, 1, 0),
            activeTimers: 0,
            overlayAutoPaused: true,
            lastError: null);
        Assert.Equal(PluginHealthGrade.Critical, overlayCrit);

        // Manual resume restores overlay into active snapshot.
        overlays.SetPluginPaused(pluginId, paused: false);
        Assert.False(overlays.IsPluginPaused(pluginId));
        Assert.False(overlays.IsPluginAutoPaused(pluginId));
        Assert.Single(overlays.Snapshot);
    }

    [AvaloniaFact]
    public async Task Timeline_action_strip_and_card_host_render_plugin_contributions_and_clean_up()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "octopus-timeline-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        var builtinRoot = Path.Combine(tempRoot, "builtin");
        var pluginDir = Path.Combine(builtinRoot, "acme.timeline");
        Directory.CreateDirectory(pluginDir);

        File.WriteAllText(Path.Combine(pluginDir, "plugin.json"), """
            {
              "schema": 1,
              "id": "acme.timeline",
              "name": "Timeline Demo",
              "version": "1.0.0",
              "engines": { "api": 0 },
              "main": "main.js",
              "activation": ["onStartup"],
              "contributes": {
                "timelineActions": [
                  { "id": "acme.timeline.copy-sql", "title": "Copy SQL", "icon": "lucide:database", "role": "assistant", "order": 10 }
                ],
                "timelineCards": [
                  { "id": "acme.timeline.summary", "title": "Summary Card", "role": "assistant", "order": 10 }
                ]
              }
            }
            """);
        File.WriteAllText(Path.Combine(pluginDir, "main.js"), """
            import { timeline, ui } from 'octopus';
            export function activate(ctx) {
              ctx.subscriptions.push(
                timeline.registerAction('acme.timeline.copy-sql', () => null),
                timeline.registerCard('acme.timeline.summary', msg => {
                  if (!msg.text || !msg.text.includes('SELECT')) return null;
                  return ui.row({ gap: 2 }, [ui.text('SQL detected: ' + msg.role)]);
                }),
              );
            }
            """);

        var appPaths = new TestAppPaths(Path.Combine(tempRoot, "data"));
        var paths = new PluginPaths(appPaths);
        var state = new JsonPluginStateStore(appPaths);
        state.Load();
        var catalog = new PluginCatalog(paths, state, PluginHostInfo.Current(new SemanticVersion(1, 0, 0)),
            new PluginCatalogOptions { BuiltinRoots = [builtinRoot] });

        var timelineService = new PluginTimelineService();
        var testModule = new TimelineRouterTestModule(timelineService);
        await using var manager = new PluginManager(catalog, state, new JauntPluginRuntimeFactory(), [testModule], paths);

        var strip = new PluginTimelineActionStrip { Role = "assistant", MessageText = "SELECT 1", IsTurnComplete = true };
        var cardHost = new PluginTimelineCardHost { Role = "assistant", MessageText = "SELECT 1", IsTurnComplete = true };
        var window = new Window
        {
            Width = 500,
            Height = 300,
            Content = new StackPanel { Children = { strip, cardHost } },
        };
        window.Show();

        try
        {
            Dispatcher.UIThread.RunJobs();
            Assert.False(strip.IsVisible);
            Assert.False(cardHost.IsVisible);

            await manager.StartAsync();

            var deadline = DateTime.UtcNow.AddSeconds(4);
            while ((strip.ButtonCount == 0 || cardHost.RenderedCardCount == 0) && DateTime.UtcNow < deadline)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(25);
            }

            Assert.True(strip.IsVisible);
            Assert.Equal(1, strip.ButtonCount);
            Assert.True(cardHost.IsVisible);
            Assert.Equal(1, cardHost.RenderedCardCount);

            // Stopping/removing plugin cleans up both strip and card host immediately.
            var host = manager.Find("acme.timeline")!;
            timelineService.RemoveAll(host);
            Dispatcher.UIThread.RunJobs();
            Assert.False(strip.IsVisible);
            Assert.Equal(0, strip.ButtonCount);
            Assert.False(cardHost.IsVisible);
            Assert.Equal(0, cardHost.RenderedCardCount);
        }
        finally
        {
            window.Close();
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [AvaloniaFact]
    public async Task Plugins_settings_performance_tab_timer_runs_only_while_tab_is_active()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "octopus-perf-tab-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        var builtinRoot = Path.Combine(tempRoot, "builtin");
        var pluginDir = Path.Combine(builtinRoot, "acme.diag");
        Directory.CreateDirectory(pluginDir);

        File.WriteAllText(Path.Combine(pluginDir, "plugin.json"), """
            {
              "schema": 1,
              "id": "acme.diag",
              "name": "Diag Plugin",
              "version": "1.0.0",
              "engines": { "api": 0 },
              "main": "main.js",
              "activation": ["onStartup"]
            }
            """);
        File.WriteAllText(Path.Combine(pluginDir, "main.js"), "export function activate() {}");

        var appPaths = new TestAppPaths(Path.Combine(tempRoot, "data"));
        var paths = new PluginPaths(appPaths);
        var state = new JsonPluginStateStore(appPaths);
        state.Load();
        var catalog = new PluginCatalog(paths, state, PluginHostInfo.Current(new SemanticVersion(1, 0, 0)),
            new PluginCatalogOptions { BuiltinRoots = [builtinRoot] });
        await using var manager = new PluginManager(catalog, state, new JauntPluginRuntimeFactory(), [], paths);
        await manager.StartAsync();

        using var http = new HttpClient(new StubHttpHandler());
        var overlays = new PluginOverlays();
        var timeline = new PluginTimelineService();
        try
        {
            using var vm = new PluginsSettingsViewModel(
                catalog, state, manager, new PluginInstaller(paths), paths,
                AppHost.Get<IWindowAccessor>(), AppHost.Get<PluginThemes>(), new PluginConfigStore(paths),
                new PluginMarketplaceClient(http), new PluginSkillInstaller(null, http),
                AppHost.Get<ISettingsStore>(), AppHost.Get<IProjectService>(),
                overlays, timeline);

            // Default tab is "installed": watchdog polling timer must not run.
            Assert.False(vm.IsPerformanceTab);
            Assert.False(vm.IsPerformanceTimerRunning);

            // Switching to "performance" starts the timer and populates diagnostics.
            vm.ActiveTab = "performance";
            Assert.True(vm.IsPerformanceTab);
            Assert.True(vm.IsPerformanceTimerRunning);
            var item = Assert.Single(vm.PerformanceItems, p => p.Id == "acme.diag");
            Assert.Equal(PluginHealthGrade.Healthy, item.Health);

            // Leaving "performance" immediately stops the timer (zero background overhead).
            vm.ActiveTab = "installed";
            Assert.False(vm.IsPerformanceTab);
            Assert.False(vm.IsPerformanceTimerRunning);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Jaunt_runtime_tracks_average_turn_ms_coalesced_drops_and_peak_reset()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "octopus-jaunt-diag-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "main.js"), "export function activate() {}");
            await using var runtime = new JauntPluginRuntime();
            var ct = TestContext.Current.CancellationToken;
            await runtime.StartAsync(new PluginRuntimeOptions("acme.diag", tempDir, "main.js", false, TurnBudgets.Default), new NullRuntimeSink(), ct);

            for (var i = 0; i < 64; i++)
            {
                runtime.PostCoalesced("sessions.telemetry", new PluginInbound(InboundKind.Event, 0, "sessions.telemetry", $"{{\"tick\":{i}}}"));
            }

            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (runtime.Stats.Turns == 0 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(15, ct);
            }

            var stats = runtime.Stats;
            Assert.True(stats.Turns >= 1);
            Assert.True(stats.TotalTurnMs >= 0);
            Assert.True(stats.AverageTurnMs >= 0);

            runtime.ResetPeakStats();
            Assert.Equal(0, runtime.Stats.LongestTurnMs);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private sealed class NullRuntimeSink : IPluginRuntimeSink
    {
        public void OnOutbound(in PluginOutbound message) { }
        public void OnLog(PluginLogLevel level, string text) { }
        public string OnSync(string method, string json) => "";
        public void OnFault(PluginFault fault) { }
    }

    private sealed class TimelineRouterTestModule(PluginTimelineService service) : IPluginApiModule
    {
        public void Register(PluginApiRouter router)
        {
            router.Notify("timeline.action.register", call => service.RegisterAction(call.Plugin, call.RequiredString("id")));
            router.Notify("timeline.action.unregister", call => service.UnregisterAction(call.Plugin, call.RequiredString("id")));
            router.Notify("timeline.card.register", call => service.RegisterCard(call.Plugin, call.RequiredString("id")));
            router.Notify("timeline.card.unregister", call => service.UnregisterCard(call.Plugin, call.RequiredString("id")));
            router.Notify("timeline.card.refresh", call => service.RefreshCards(call.Plugin, call.String("id")));
        }

        public void Reset(PluginHost plugin) => service.RemoveAll(plugin);
    }

    private sealed class TestAppPaths(string root) : IAppPaths
    {
        public string DataDirectory => root;
        public string CacheDirectory => Path.Combine(root, "cache");
    }

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"total":0,"page":1,"pageSize":24,"items":[]}""", Encoding.UTF8, "application/json"),
            });
    }
}
