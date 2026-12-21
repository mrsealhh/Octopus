using System.Net.Sockets;
using System.Runtime;
using Octopus.Agents;
using Octopus.Agents.Signals;
using Octopus.App.Bots;
using Octopus.App.Bots.Channels;
using Octopus.App.Bots.Groups;
using Octopus.App.Collab;
using Octopus.App.Plugins;
using Octopus.App.Remote;
using Octopus.App.Services;
using Octopus.Plugins.Runtime;
using Octopus.Runtime.Services;
using Octopus.Storage;

namespace Octopus.Runtime.Headless;

/// <summary>
/// Coordinates the non-UI background subsystems of a headless Octopus host (<c>Octopus.Host</c> and CLI daemon):
/// <list type="bullet">
/// <item>Fast synchronous core startup (signal hub, Collab/Bot/Plugin MCP gateways, status-line watcher, tunnels)
/// before Relay connects.</item>
/// <item>Parallel non-blocking background activation (live agent CLI scan + 5-minute periodic rescan, Jaunt plugins,
/// IM Bot Channels, Bot &amp; Project schedulers, pending Bot Group deliveries, and post-startup GC compaction) so the
/// host comes online on Relay immediately.</item>
/// <item>Deterministic graceful shutdown that stops child processes/timers and flushes every store to disk.</item>
/// </list>
/// </summary>
public sealed class HeadlessRuntimeBootstrapper : IAsyncDisposable
{
    public static readonly TimeSpan PeriodicAgentScanInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan PostStartupCompactionDelay = TimeSpan.FromSeconds(12);

    private readonly IProjectService _projects;
    private readonly IAgentScanner _scanner;
    private readonly HeadlessHostWorkspace _workspace;
    private readonly ISettingsStore _settings;
    private readonly IPluginStateStore? _pluginState;
    private readonly ISignalHub? _signalHub;
    private readonly ClaudeStatusLineWatcher? _claudeStatusLine;
    private readonly CollabMcpServer? _collabMcp;
    private readonly HeadlessCollabHandler? _collabHandler;
    private readonly BotScheduleMcpServer? _botScheduleMcp;
    private readonly PluginMcpServer? _pluginMcp;
    private readonly ITunnelService? _tunnels;
    private readonly PluginManager? _plugins;
    private readonly BotChannelRuntime? _channels;
    private readonly BotScheduler? _botScheduler;
    private readonly HeadlessProjectScheduler? _projectScheduler;
    private readonly IBotGroupService? _botGroups;
    private readonly IBotStore? _botStore;
    private readonly IBotGroupStore? _botGroupStore;
    private readonly IBotChannelStore? _botChannelStore;
    private readonly IProjectScheduleStore? _projectScheduleStore;
    private readonly RemoteHostRuntime? _hostRuntime;
    private readonly SleepPreventionService? _sleepPrevention;

    private CancellationTokenSource? _backgroundCts;
    private IDisposable? _agentRescanTimer;
    private bool _coreStarted;
    private bool _backgroundStarted;
    private bool _scannerSubscribed;
    private int _disposed;

    public HeadlessRuntimeBootstrapper(
        IProjectService projects,
        IAgentScanner scanner,
        HeadlessHostWorkspace workspace,
        ISettingsStore settings,
        IPluginStateStore? pluginState = null,
        ISignalHub? signalHub = null,
        ClaudeStatusLineWatcher? claudeStatusLine = null,
        CollabMcpServer? collabMcp = null,
        HeadlessCollabHandler? collabHandler = null,
        BotScheduleMcpServer? botScheduleMcp = null,
        PluginMcpServer? pluginMcp = null,
        ITunnelService? tunnels = null,
        PluginManager? plugins = null,
        BotChannelRuntime? channels = null,
        BotScheduler? botScheduler = null,
        HeadlessProjectScheduler? projectScheduler = null,
        IBotGroupService? botGroups = null,
        IBotStore? botStore = null,
        IBotGroupStore? botGroupStore = null,
        IBotChannelStore? botChannelStore = null,
        IProjectScheduleStore? projectScheduleStore = null,
        RemoteHostRuntime? hostRuntime = null,
        SleepPreventionService? sleepPrevention = null)
    {
        _projects = projects;
        _scanner = scanner;
        _workspace = workspace;
        _settings = settings;
        _pluginState = pluginState;
        _signalHub = signalHub;
        _claudeStatusLine = claudeStatusLine;
        _collabMcp = collabMcp;
        _collabHandler = collabHandler;
        _botScheduleMcp = botScheduleMcp;
        _pluginMcp = pluginMcp;
        _tunnels = tunnels;
        _plugins = plugins;
        _channels = channels;
        _botScheduler = botScheduler;
        _projectScheduler = projectScheduler;
        _botGroups = botGroups;
        _botStore = botStore;
        _botGroupStore = botGroupStore;
        _botChannelStore = botChannelStore;
        _projectScheduleStore = projectScheduleStore;
        _hostRuntime = hostRuntime;
        _sleepPrevention = sleepPrevention;
    }

    /// <summary>
    /// Starts fast, local-only listeners (signal hub, MCP loopback servers, status-line watcher, tunnels) before
    /// connecting to the Relay so any agent launched immediately has full signal &amp; MCP integration.
    /// </summary>
    public void StartCoreServices()
    {
        if (Volatile.Read(ref _disposed) != 0 || _coreStarted) return;
        _coreStarted = true;

        TryStart("plugin-state", () => _pluginState?.Load());
        TryStart("signal-hub", () => _signalHub?.Start());
        TryStart("collab-mcp", () =>
        {
            if (_collabMcp is not null)
            {
                if (_collabHandler is not null)
                {
                    _collabMcp.AttachHandler(_collabHandler);
                }
                _collabMcp.Start();
            }
        });
        TryStart("bot-schedule-mcp", () => _botScheduleMcp?.Start());
        TryStart("plugin-mcp", () => _pluginMcp?.Start());
        TryStart("claude-statusline", () => _claudeStatusLine?.Start());
        TryStart("tunnels", () => _tunnels?.Initialize());
        TryStart("sleep-prevention", () => _sleepPrevention?.Start());
    }

    /// <summary>
    /// Starts heavier background work (agent scanning, JS plugin runtime, IM Bot channels, schedulers, pending
    /// group deliveries) concurrently without blocking Relay online readiness.
    /// </summary>
    public Task StartBackgroundServicesAsync(bool enablePlugins = true, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0 || _backgroundStarted) return Task.CompletedTask;
        _backgroundStarted = true;
        _backgroundCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var ct = _backgroundCts.Token;

        var agentTask = RunAgentScanAndRescanAsync(ct);
        var pluginTask = enablePlugins ? StartPluginsAndChannelsAsync(ct) : Task.CompletedTask;
        var schedulerTask = StartSchedulersAndGroupsAsync();

        var all = Task.WhenAll(agentTask, pluginTask, schedulerTask);
        _ = SchedulePostStartupCompactionAsync(all, ct);
        return all;
    }

    private async Task RunAgentScanAndRescanAsync(CancellationToken ct)
    {
        await _workspace.RefreshAgentScanAsync(ct).ConfigureAwait(false);
        if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0) return;

        _agentRescanTimer = HostDispatcher.StartPeriodic(
            PeriodicAgentScanInterval,
            () => _workspace.RefreshAgentScanAsync(ct));
    }

    private async Task StartPluginsAndChannelsAsync(CancellationToken ct)
    {
        if (_plugins is null) return;
        try
        {
            // Headless hosts have no desktop window; mark visibility true so periodic plugin timers
            // (e.g. agent-usage quota polling) run normally.
            _plugins.SetAppVisibility(true);
            await _plugins.StartAsync().ConfigureAwait(false);
            if (ct.IsCancellationRequested) return;

            if (_channels is not null)
            {
                await _channels.StartAsync(ct).ConfigureAwait(false);
            }

            if (_projects.Current?.Path is { Length: > 0 } currentPath)
            {
                await _plugins.ProjectOpenedAsync(currentPath).ConfigureAwait(false);
            }

            await FireInstalledAgentsAsync().ConfigureAwait(false);
            if (!_scannerSubscribed)
            {
                _scannerSubscribed = true;
                _scanner.Changed += OnScannerChanged;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Console.Error.WriteLine($"[octopus-host] plugins/channels startup warning: {ex.Message}");
        }
    }

    private Task StartSchedulersAndGroupsAsync()
    {
        return Task.Run(async () =>
        {
            TryStart("bot-scheduler", () => _botScheduler?.Start());
            TryStart("project-scheduler", () => _projectScheduler?.Start());
            if (_botGroups is not null)
            {
                try
                {
                    await _botGroups.ResumePendingDeliveriesAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Console.Error.WriteLine($"[octopus-host] bot-groups resume warning: {ex.Message}");
                }
            }
        });
    }

    private async Task SchedulePostStartupCompactionAsync(Task startupTask, CancellationToken ct)
    {
        try
        {
            await startupTask.ConfigureAwait(false);
            await Task.Delay(PostStartupCompactionDelay, ct).ConfigureAwait(false);
            if (Volatile.Read(ref _disposed) != 0 || ct.IsCancellationRequested) return;
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: false, compacting: true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
        }
    }

    private void OnScannerChanged(object? sender, EventArgs e)
    {
        if (Volatile.Read(ref _disposed) == 0)
        {
            _ = FireInstalledAgentsAsync();
        }
    }

    private Task FireInstalledAgentsAsync()
    {
        if (_plugins is null) return Task.CompletedTask;
        var installs = _scanner.Current.Installations;
        if (installs.Count == 0) return Task.CompletedTask;
        var tasks = new Task[installs.Count];
        for (var i = 0; i < installs.Count; i++)
        {
            tasks[i] = _plugins.FireAsync($"onAgentInstalled:{installs[i].AgentId}");
        }
        return Task.WhenAll(tasks);
    }

    public async ValueTask ShutdownAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        if (_scannerSubscribed)
        {
            _scannerSubscribed = false;
            _scanner.Changed -= OnScannerChanged;
        }

        try { _backgroundCts?.Cancel(); } catch (ObjectDisposedException) { }
        _agentRescanTimer?.Dispose();
        _agentRescanTimer = null;

        SafeRun(() => _botScheduler?.Dispose());
        SafeRun(() => _projectScheduler?.Dispose());
        SafeRun(() => _sleepPrevention?.Dispose());
        SafeRun(() => _tunnels?.StopAll());

        if (_channels is not null)
        {
            try { await _channels.DisposeAsync().ConfigureAwait(false); }
            catch (Exception) { }
        }

        if (_plugins is not null)
        {
            try { await _plugins.DisposeAsync().ConfigureAwait(false); }
            catch (Exception) { }
        }

        SafeRun(() => _pluginMcp?.Dispose());
        SafeRun(() => _botScheduleMcp?.Dispose());
        SafeRun(() => _collabMcp?.Dispose());
        SafeRun(() => _claudeStatusLine?.Dispose());
        SafeRun(() => _signalHub?.Dispose());
        SafeRun(() => _hostRuntime?.Dispose());

        try { await _projects.FlushAsync().ConfigureAwait(false); }
        catch (Exception) { }
        SafeRun(() => _settings.Flush());
        SafeRun(() => _botStore?.Flush());
        SafeRun(() => _botGroupStore?.Flush());
        SafeRun(() => _botChannelStore?.Flush());
        SafeRun(() => _projectScheduleStore?.Flush());

        _backgroundCts?.Dispose();
        _backgroundCts = null;
    }

    public ValueTask DisposeAsync() => ShutdownAsync();

    private static void TryStart(string name, Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SocketException or InvalidOperationException)
        {
            Console.Error.WriteLine($"[octopus-host] {name} startup warning: {ex.Message}");
        }
    }

    private static void SafeRun(Action action)
    {
        try { action(); }
        catch (Exception) { }
    }
}
