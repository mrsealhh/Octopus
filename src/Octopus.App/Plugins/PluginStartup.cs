using System.Text.Json.Nodes;
using Avalonia.Threading;
using Octopus.Agents;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.Plugins.Runtime;
using TKCode.Arc;

namespace Octopus.App.Plugins;

/// <summary>
/// Starts the plugins after the window is up and keeps them informed: the current project (activation events and
/// <c>projects.onDidChangeCurrent</c>), the active tab, installed agents (<c>onAgentInstalled:&lt;id&gt;</c>) and the theme.
/// </summary>
public static class PluginStartup
{
    /// <summary>
    /// False keeps the app from starting plugins and the signal hub by itself (the headless test host, whose tests
    /// start them when they test them).
    /// </summary>
    public static bool AutoStart { get; set; } = true;

    public static async Task StartAsync(bool applyThemes = true)
    {
        if (!AutoStart) return;
        try
        {
            var manager = AppHost.Get<PluginManager>();
            _ = AppHost.Get<PluginWorkbench>(); // sets the manager's view opener
            var projects = AppHost.Get<IProjectService>();
            var workbench = AppHost.Get<WorkbenchModule>();
            var context = AppHost.Get<AppProjectContext>();

            var windowAccessor = AppHost.Get<IWindowAccessor>();
            Avalonia.Controls.Window? window = null;
            var lastInput = DateTimeOffset.Now;

            JsonObject PublishState()
            {
                var isDesktop = Avalonia.Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime;
                var visible = window is not null
                    ? (window.IsVisible && window.WindowState != Avalonia.Controls.WindowState.Minimized)
                    : !isDesktop;
                manager.SetAppVisibility(visible);
                var state = new JsonObject
                {
                    ["focused"] = window?.IsActive ?? !isDesktop,
                    ["visible"] = visible,
                    ["idleSeconds"] = (long)(DateTimeOffset.Now - lastInput).TotalSeconds,
                    ["appearance"] = ArcTheme.Manager.IsDark ? "dark" : "light",
                    ["language"] = PluginText.Language,
                    ["activeItem"] = WorkbenchModule.DescribeActive(projects.Current),
                    ["projectId"] = projects.Current?.Id,
                };
                workbench.SetAppState(state);
                return state;
            }

            void StateChanged() => manager.Broadcast("app.state", PublishState());

            void OnWindowActivatedOrDeactivated(object? _, EventArgs __) => StateChanged();
            void OnWindowPropertyChanged(object? _, Avalonia.AvaloniaPropertyChangedEventArgs e)
            {
                if (e.Property == Avalonia.Controls.Window.WindowStateProperty
                    || e.Property == Avalonia.Controls.Window.IsVisibleProperty)
                {
                    StateChanged();
                }
            }
            void OnWindowKeyDown(object? _, Avalonia.Input.KeyEventArgs __) => lastInput = DateTimeOffset.Now;
            void OnWindowPointerPressed(object? _, Avalonia.Input.PointerPressedEventArgs __) => lastInput = DateTimeOffset.Now;

            void AttachWindow(Avalonia.Controls.Window? candidate, bool broadcast)
            {
                if (ReferenceEquals(window, candidate)) return;
                if (window is not null)
                {
                    window.Activated -= OnWindowActivatedOrDeactivated;
                    window.Deactivated -= OnWindowActivatedOrDeactivated;
                    window.PropertyChanged -= OnWindowPropertyChanged;
                    window.RemoveHandler(Avalonia.Input.InputElement.KeyDownEvent, OnWindowKeyDown);
                    window.RemoveHandler(Avalonia.Input.InputElement.PointerPressedEvent, OnWindowPointerPressed);
                }
                window = candidate;
                if (window is not null)
                {
                    // Focus, visibility and minimizing drive the plugins' "only when visible" schedules (scheduler.every).
                    window.Activated += OnWindowActivatedOrDeactivated;
                    window.Deactivated += OnWindowActivatedOrDeactivated;
                    window.PropertyChanged += OnWindowPropertyChanged;
                    window.AddHandler(Avalonia.Input.InputElement.KeyDownEvent, OnWindowKeyDown, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
                    window.AddHandler(Avalonia.Input.InputElement.PointerPressedEvent, OnWindowPointerPressed, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
                }
                if (broadcast)
                {
                    StateChanged();
                }
            }

            AttachWindow(windowAccessor.Window as Avalonia.Controls.Window, broadcast: false);
            windowAccessor.WindowChanged += (_, topLevel) => AttachWindow(topLevel as Avalonia.Controls.Window, broadcast: true);
            // A sleep shows up as a gap in a one-minute clock; plugins hear app.onDidWake and refresh.
            var tick = DateTimeOffset.Now;
            var wakeTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
            wakeTimer.Tick += (_, _) =>
            {
                var now = DateTimeOffset.Now;
                if (now - tick > TimeSpan.FromMinutes(3)) manager.Broadcast("app.wake", null);
                tick = now;
                PublishState();
            };
            wakeTimer.Start();

            PublishState();
            var projectSwitchVersion = 0;
            projects.Changed += (_, e) =>
            {
                switch (e.Kind)
                {
                    case ProjectChangeKind.CurrentProject:
                    case ProjectChangeKind.Projects when e.PreviousPath is not null && ReferenceEquals(e.Project, projects.Current):
                        var switchVersion = Interlocked.Increment(ref projectSwitchVersion);
                        var targetPath = projects.Current?.Path;
                        var targetInfo = context.Current;
                        _ = Task.Run(async () =>
                        {
                            // Brief settle window so rapid A→B→C switches don't trigger plugin activation or IPC bursts on intermediate projects.
                            await Task.Delay(120).ConfigureAwait(false);
                            if (Volatile.Read(ref projectSwitchVersion) != switchVersion) return;
                            Dispatcher.UIThread.Post(() =>
                            {
                                if (Volatile.Read(ref projectSwitchVersion) != switchVersion) return;
                                PublishState();
                                _ = manager.ProjectOpenedAsync(targetPath);
                                manager.Broadcast("projects.current", targetInfo is { } p
                                    ? new JsonObject { ["id"] = p.Id, ["name"] = p.Name, ["path"] = p.Path }
                                    : null);
                            }, DispatcherPriority.Background);
                        });
                        break;
                    case ProjectChangeKind.Active:
                        PublishState();
                        manager.Broadcast("workspace.activeItem", WorkbenchModule.DescribeActive(projects.Current));
                        break;
                    case ProjectChangeKind.Items when e.Item is { } item && e.Project is { } project:
                        var open = project.Items.Contains(item);
                        manager.Broadcast(open ? "workspace.opened" : "workspace.closed", new JsonObject { ["id"] = item.Id, ["kind"] = item.Kind.ToString().ToLowerInvariant(), ["title"] = item.DisplayTitle });
                        break;
                }
            };
            ArcTheme.Manager.StateChanged += (_, e) =>
            {
                PublishState();
                if (e.WasDark != e.IsDark) manager.Broadcast("theme.changed", new JsonObject { ["appearance"] = e.IsDark ? "dark" : "light" });
            };

            // Claude configurations the user connected (Settings → Plugins): their last status line, then each new one.
            try { AppHost.Get<Octopus.Agents.Signals.ClaudeStatusLineWatcher>().Start(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }

            // Off the UI thread: reading packages and starting engines is not the window's work.
            await Task.Run(manager.StartAsync);
            await AppHost.Get<Bots.Channels.BotChannelRuntime>().StartAsync();
            if (applyThemes && Avalonia.Application.Current is not null)
            {
                await Dispatcher.UIThread.InvokeAsync(() => AppHost.Get<PluginThemes>().Apply());
            }
            await manager.ProjectOpenedAsync(projects.Current?.Path);

            var scanner = AppHost.Get<IAgentScanner>();
            await FireInstalledAsync(manager, scanner);
            scanner.Changed += (_, _) => _ = FireInstalledAsync(manager, scanner);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // Plugins never keep Octopus from starting; the settings page shows each plugin's state and log.
            Console.Error.WriteLine($"Plugins did not start: {e}");
        }
    }

    private static Task FireInstalledAsync(PluginManager manager, IAgentScanner scanner) =>
        Task.WhenAll(scanner.Current.Installations.Select(i => manager.FireAsync($"onAgentInstalled:{i.AgentId}")));
}
