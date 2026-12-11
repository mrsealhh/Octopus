using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Octopus.Agents;
using Octopus.App.Appearance;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Shell;

namespace Octopus.App;

/// <summary>
/// The application. Arc needs nothing here: no base class, no App.axaml and no styles. UseArcApp() (AppSetup.cs)
/// registers the themes. Services come from <see cref="AppHost"/>.
/// </summary>
public class App : Application
{
    public App()
    {
        StartupTrace.Log("app:ctor");
        // The name the platform shows for the process: on macOS Avalonia passes it to [NSProcessInfo setProcessName:]
        // (menu bar, Dock, Activity Monitor, the app menu's Hide/Quit items). Unset, that is "Avalonia Application".
        Name = "Octopus";
    }

    public override void OnFrameworkInitializationCompleted()
    {
        StartupTrace.Log("app:initialize:begin");
        // Created through its class, not loaded by URI: the URI lookup finds the compiled XAML by reflection, which a
        // trimmed (NativeAOT) build does not keep.
        Styles.Add(new Common.AppStyles());
        StartupTrace.Log("app:initialize:styles");
        AppHost.Get<ThemeService>().Track();
        StartupTrace.Log("app:initialize:theme");
        // The projects are read before the first frame; the agent scan runs in the background (its cached result first).
        // Task.Run: this thread has Avalonia's SynchronizationContext, so awaiting LoadAsync here would post its
        // continuation back to this (blocked) thread and deadlock before the window is ever created.
        var projects = AppHost.Get<IProjectService>();
        Task.Run(projects.LoadAsync).GetAwaiter().GetResult();
        StartupTrace.Log("app:initialize:projects-loaded", projects.Current?.Name);
        AppHost.Get<Bots.IBotService>().Load();
        StartupTrace.Log("app:initialize:bots-loaded");
        _ = StartAgentScanAsync();
        // The signal channel's private endpoint (design/plugins/11 §1.3); agents launched from now on report to it.
        if (Plugins.PluginStartup.AutoStart)
        {
            try { AppHost.Get<Octopus.Agents.Signals.ISignalHub>().Start(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Net.Sockets.SocketException)
            {
                StartupTrace.LogException("app:initialize:signal-hub", e);
            }
            try
            {
                // Initialize coordinator first so the MCP server has its handler attached before accepting connections.
                _ = AppHost.Get<Collab.ICollabCoordinator>();
                AppHost.Get<Collab.CollabMcpServer>().Start();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Net.Sockets.SocketException)
            {
                StartupTrace.LogException("app:initialize:collab-mcp", e);
            }
            try
            {
                // Bots' own schedules (and the look-around / memory-maintenance switches), plus the bot-only MCP tools to make them.
                AppHost.Get<Bots.BotScheduleMcpServer>().Start();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Net.Sockets.SocketException)
            {
                StartupTrace.LogException("app:initialize:bot-schedule-mcp", e);
            }
        }
        StartupTrace.Log("app:initialize:signal-hub");
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var settingsStore = AppHost.Get<Octopus.Storage.ISettingsStore>();
            var startInTray = ShouldStartInTray(desktop.Args, settingsStore.Current);
            var promptsStarted = false;
            var quittingWithoutWindow = false;

            void StartWindowPromptsOnce()
            {
                if (promptsStarted) return;
                promptsStarted = true;
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    StartupTrace.Log("app:background:star-prompt:begin");
                    AppHost.Get<StarPrompt.StarPromptViewModel>().Start();
                    AppHost.Get<CoWorkPrompt.CoWorkPromptViewModel>().Start();
                    AppHost.Get<Onboarding.OnboardingViewModel>().Start();
                    StartupTrace.Log("app:background:star-prompt:end");
                }, Avalonia.Threading.DispatcherPriority.Background);
            }

            Avalonia.Controls.Window EnsureMainWindow()
            {
                if (desktop.MainWindow is { } existing)
                {
                    return existing;
                }
                var created = new MainWindow();
                desktop.MainWindow = created;
                StartupTrace.Log("app:initialize:main-window", startInTray ? "lazy" : "eager");
                created.Closed += (_, _) =>
                {
                    if (created.IsShutDown && desktop.ShutdownMode == Avalonia.Controls.ShutdownMode.OnExplicitShutdown)
                    {
                        desktop.Shutdown();
                    }
                };
                StartWindowPromptsOnce();
                return created;
            }

            async Task QuitWithoutWindowAsync()
            {
                if (quittingWithoutWindow) return;
                quittingWithoutWindow = true;
                try
                {
                    var registry = AppHost.Get<Workspace.ITabContentRegistry>();
                    if (await registry.AnyRunningChildAsync())
                    {
                        // Confirmation dialog needs a host window.
                        quittingWithoutWindow = false;
                        var window = EnsureMainWindow();
                        BringToFront(window);
                        window.Close();
                        return;
                    }
                    try
                    {
                        await projects.FlushAsync();
                    }
                    catch (Exception)
                    {
                        // A failed save must not keep the app open.
                    }
                    var pluginShutdown = Task.CompletedTask;
                    if (AppHost.Services.GetService(typeof(Octopus.Plugins.Runtime.PluginManager)) is Octopus.Plugins.Runtime.PluginManager plugins)
                    {
                        pluginShutdown = plugins.DisposeAsync().AsTask();
                    }
                    await Task.WhenAll(registry.ReleaseAllAsync(), pluginShutdown);
                    desktop.Shutdown();
                }
                catch (Exception)
                {
                    quittingWithoutWindow = false;
                    desktop.Shutdown();
                }
            }

            if (startInTray)
            {
                // Keep the desktop loop alive with only the tray icon until the user opens the window or quits.
                desktop.ShutdownMode = Avalonia.Controls.ShutdownMode.OnExplicitShutdown;
                StartupTrace.Log("app:initialize:start-in-tray");
            }
            else
            {
                _ = EnsureMainWindow();
            }

            // Defer non-first-frame startup I/O (leftover tunnel cleanup, bot scheduler & bot groups hydration)
            // until after MainWindow is constructed (or tray startup finishes) so startup stays responsive.
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                StartupTrace.Log("app:background:tunnels-and-bots:begin");
                AppHost.Get<Octopus.App.Services.ITunnelService>().Initialize();
                StartHeadlessServices();
                StartupTrace.Log("app:background:tunnels-and-bots:end");
            }, Avalonia.Threading.DispatcherPriority.Background);
            var protocolServer = ProtocolActivation.StartServer(
                uri => HandleProtocolUri(EnsureMainWindow, uri),
                () => ActivateMainWindow(EnsureMainWindow),
                ProtocolActivation.ResolvePipeName());
            StartupTrace.Log("app:initialize:protocol-server");
            if (TryGetFeature(typeof(IActivatableLifetime)) is IActivatableLifetime activatable)
            {
                activatable.Activated += (_, e) =>
                {
                    if (e is ProtocolActivatedEventArgs { Uri: { } uri }) HandleProtocolUri(EnsureMainWindow, uri);
                };
            }
            if (desktop.Args is { Length: > 0 } args && ProtocolActivation.TryParseProtocolUri(args) is { } startupUri)
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(
                    () => HandleProtocolUri(EnsureMainWindow, startupUri),
                    Avalonia.Threading.DispatcherPriority.Background);
            }
            var tray = AppHost.Get<Shell.TrayService>();
            tray.SetWindowLifecycle(EnsureMainWindow, QuitWithoutWindowAsync);
            tray.Start(this);
            StartupTrace.Log("app:initialize:tray");
            AppHost.Get<Activity.AgentAttentionNotifier>().Start();
            StartupTrace.Log("app:initialize:attention-notifier");
            // Projects on other computers: kept in line with their hosts from now on; the host of the one on screen is
            // connected in the background.
            var remoteProjects = AppHost.Get<Remote.RemoteProjects>();
            if (projects.Current is { RemoteHost: { } remoteHost }) _ = Task.Run(() => remoteProjects.ConnectQuietlyAsync(remoteHost));
            // Remote access that was left on listens again from the start; off, nothing of it is even created.
            if (settingsStore.Current.Remote is { LanEnabled: true } or { RelayHostEnabled: true })
            {
                _ = Task.Run(AppHost.Get<Remote.RemoteHostRuntime>().ApplyAsync);
            }
            // Automatically prewarm/start the user's Octopus Cloud machine when signed in (default on).
            AppHost.Get<Remote.CloudAutoStartService>().Start();
            // Synchronize Octopus Team membership, cloud config, enforced policy, and read-only Team Providers.
            AppHost.Get<Remote.TeamSyncService>().Start();
            // Plugins start once the window/tray is up.
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                StartupTrace.Log("app:background:plugins:begin");
                _ = Plugins.PluginStartup.StartAsync();
                StartupTrace.Log("app:background:plugins:end");
            }, Avalonia.Threading.DispatcherPriority.Background);
            // The updater starts once startup completes: its first check waits a while anyway (design/10-自动更新.md §7).
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                StartupTrace.Log("app:background:updates:begin");
                Updates.UpdateLifecycle.Start();
                StartupTrace.Log("app:background:updates:end");
            }, Avalonia.Threading.DispatcherPriority.Background);
            // Scheduled branch workspace cleanup & activity tracking starts after startup.
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                StartupTrace.Log("app:background:cleanup:begin");
                AppHost.Get<Octopus.App.Services.Workspaces.IWorkspaceCleanupService>().Start();
                AppHost.Get<Octopus.App.Services.Sandboxes.SandboxLifecycleCoordinator>().Start();
                StartupTrace.Log("app:background:cleanup:end");
            }, Avalonia.Threading.DispatcherPriority.Background);
            // Synchronize the OS login item with the user's LaunchAtLogin preference (enabled by default).
            _ = Task.Run(() =>
            {
                try
                {
                    var autoStart = AppHost.Get<Octopus.Platform.IAutoStartService>();
                    if (autoStart.IsSupported)
                    {
                        var enabled = settingsStore.Current.Startup.LaunchAtLogin;
                        autoStart.SetEnabled(enabled);
                    }
                }
                catch (Exception e)
                {
                    StartupTrace.LogException("app:background:autostart", e);
                }
            });
            StartupTrace.Log("app:initialize:scheduled-background-work");
            // SIGTERM (kill, logout, an installer) quits like the Quit menu item, so Exit below still runs and saves.
            StartupTrace.SetShutdownHandler(() => Avalonia.Threading.Dispatcher.UIThread.Post(() => desktop.Shutdown()));
            // The window is gone and everything saved: hand a ready update to its installer, then let go of what the
            // services hold (file watchers, timers).
            desktop.Exit += (_, _) =>
            {
                StartupTrace.Log("desktop:exit");
                protocolServer.Dispose();
                // No ssh process of a tunnel outlives the app (an installer that starts now may replace the files they run from).
                AppHost.Get<Octopus.App.Services.ITunnelService>().StopAll();
                // Settings and bots are written a moment after each change: the last ones go to disk before an installer starts.
                AppHost.Get<Octopus.Storage.ISettingsStore>().Flush();
                AppHost.Get<Octopus.Storage.IBotStore>().Flush();
                AppHost.Get<Octopus.Storage.IBotGroupStore>().Flush();
                AppHost.Get<Octopus.Storage.IBotChannelStore>().Flush();
                AppHost.Get<Octopus.Storage.IProjectScheduleStore>().Flush();
                Updates.UpdateLifecycle.InstallOnExit();
                AppHost.Reset();
            };
        }
        else
        {
            // Headless / windowless startup: still run bot scheduler, bot groups, plugins, and channel runtime
            // without touching Avalonia UI theme resources on a background thread.
            StartHeadlessServices();
            if (Plugins.PluginStartup.AutoStart)
            {
                _ = Plugins.PluginStartup.StartAsync(applyThemes: false);
            }
        }
        base.OnFrameworkInitializationCompleted();
        StartupTrace.Log("app:initialize:end");
    }

    private static void StartHeadlessServices()
    {
        if (!Plugins.PluginStartup.AutoStart) return;
        try
        {
            AppHost.Get<Bots.BotScheduler>().Start();
            AppHost.Get<Services.IProjectScheduler>().Start();
            var botGroups = AppHost.Get<Bots.Groups.IBotGroupService>();
            botGroups.Load();
            _ = botGroups.ResumePendingDeliveriesAsync();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Net.Sockets.SocketException)
        {
            StartupTrace.LogException("app:background:bot-scheduler", e);
        }
    }

    internal static bool HasBackgroundFlag(string[]? args)
    {
        if (args is null || args.Length == 0) return false;
        foreach (var arg in args)
        {
            if (string.Equals(arg, "--background", StringComparison.OrdinalIgnoreCase)
                || string.Equals(arg, "--start-hidden", StringComparison.OrdinalIgnoreCase)
                || string.Equals(arg, "--minimized", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    internal static bool ShouldStartInTray(string[]? args, Octopus.Core.Settings.AppSettingsModel settings)
    {
        if (!settings.Tray.Enabled) return false;
        if (args is { Length: > 0 } && ProtocolActivation.TryParseProtocolUri(args) is not null) return false;
        return HasBackgroundFlag(args) || settings.Startup.StartInTray;
    }

    private static void ActivateMainWindow(Func<Avalonia.Controls.Window> ensureMainWindow)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            BringToFront(ensureMainWindow());
            Updates.UpdateLifecycle.PresentNotes();
        });
    }

    private static void HandleProtocolUri(Func<Avalonia.Controls.Window> ensureMainWindow, Uri uri)
    {
        if (!string.Equals(uri.Scheme, "octopus", StringComparison.OrdinalIgnoreCase)) return;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            BringToFront(ensureMainWindow());
            DeepLinkRouter.Dispatch(uri);
        });
    }

    private static void BringToFront(Avalonia.Controls.Window? window)
    {
        if (window is null) return;
        if (!window.IsVisible) window.Show();
        if (window.WindowState == Avalonia.Controls.WindowState.Minimized)
        {
            window.WindowState = Avalonia.Controls.WindowState.Normal;
        }
        window.Activate();
        if (!OperatingSystem.IsMacOS())
        {
            var wasTopmost = window.Topmost;
            window.Topmost = true;
            window.Topmost = wasTopmost;
        }
    }

    private static readonly TimeSpan ScanDelayWithCache = TimeSpan.FromSeconds(4);

    private static async Task StartAgentScanAsync()
    {
        try
        {
            var scanner = AppHost.Get<IAgentScanner>();
            await scanner.LoadCacheAsync();
            // With a cached result the launcher already lists the agents: the rescan (one version run per installed agent,
            // a Node start each for most CLIs) waits until the window is up instead of competing with the first frames.
            if (scanner.Current.ScannedAt != default) await Task.Delay(ScanDelayWithCache);
            await scanner.ScanAsync();
        }
        catch
        {
            // A failed scan only means the launcher lists no agents.
        }
        finally
        {
            if (Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime)
            {
                AppHost.Get<BackgroundMemoryTrimService>().SchedulePostStartupCompaction();
            }
        }
    }
}
