using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Octopus.Core.Plugins;
using Octopus.Plugins.Catalog;
using Octopus.Storage;

namespace Octopus.Plugins.Runtime;

/// <summary>Restart and budget policy (design/plugins/02-运行时.md §5–6). Tests shorten the delays.</summary>
public sealed class PluginManagerOptions
{
    public TurnBudgets Budgets { get; init; } = TurnBudgets.Default;
    /// <summary>Delay before the first, second and later automatic restarts after a crash.</summary>
    public IReadOnlyList<TimeSpan> RestartDelays { get; init; } = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30)];
    /// <summary>This many crashes within <see cref="CrashWindow"/> stop the plugin until the user starts it again.</summary>
    public int MaxCrashes { get; init; } = 3;
    /// <summary>
    /// Internal engine faults (the JS engine or the host side of the native bridge failed, not the plugin's own code) are
    /// counted apart from <see cref="MaxCrashes"/> and tolerated longer, so a host-side race does not switch a healthy
    /// plugin off after three unlucky moments (#289). They still stop a plugin that keeps faulting the engine.
    /// </summary>
    public int MaxEngineFaults { get; init; } = 10;
    public TimeSpan CrashWindow { get; init; } = TimeSpan.FromMinutes(5);
}

/// <summary>Asks the user for a permission a plugin requests at run time. The default refuses; the app shows a dialog.</summary>
public interface IPluginConsent
{
    Task<bool> RequestPermissionAsync(PluginHost plugin, PermissionRequest request, string? reason, CancellationToken cancellationToken);
}

public sealed class DenyingPluginConsent : IPluginConsent
{
    public Task<bool> RequestPermissionAsync(PluginHost plugin, PermissionRequest request, string? reason, CancellationToken cancellationToken) =>
        Task.FromResult(false);
}

/// <summary>Metadata for a host built-in <c>octopus.*</c> command surfaced by <c>commands.list()</c>.</summary>
public sealed record AppCommandInfo(string Id, string Title, string Category);

/// <summary>Runs Octopus's own commands (<c>octopus.*</c>) for plugins; set by the app.</summary>
public interface IAppCommandExecutor
{
    IReadOnlyList<AppCommandInfo> BuiltinCommands => [];
    bool CanExecute(string commandId);
    Task<JsonNode?> ExecuteAsync(string commandId, JsonArray args, CancellationToken cancellationToken);
}

/// <summary>
/// All plugins at run time: one <see cref="PluginHost"/> per enabled plugin with code, activated on its activation
/// events, restarted after a crash with back-off and stopped after <see cref="PluginManagerOptions.MaxCrashes"/>.
/// </summary>
public sealed class PluginManager : IPluginHostOwner, IAsyncDisposable, IDisposable
{
    private readonly IPluginCatalog _catalog;
    private readonly IPluginStateStore _state;
    private readonly PluginManagerOptions _options;
    private readonly IPluginConsent _consent;
    private readonly ConcurrentDictionary<string, PluginHost> _hosts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, List<DateTimeOffset>> _crashes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, List<DateTimeOffset>> _engineFaults = new(StringComparer.Ordinal);
    private readonly Lock _interopGate = new();
    private readonly List<(string CallerId, string TargetId)> _activeExportEdges = [];
    private readonly CancellationTokenSource _shutdown = new();
    private string? _currentProjectPath;
    private volatile bool _appVisible = true;

    public PluginManager(
        IPluginCatalog catalog,
        IPluginStateStore state,
        IPluginRuntimeFactory runtimeFactory,
        IEnumerable<IPluginApiModule> modules,
        PluginPaths paths,
        PluginManagerOptions? options = null,
        IPluginConsent? consent = null)
    {
        _catalog = catalog;
        _state = state;
        _options = options ?? new PluginManagerOptions();
        _consent = consent ?? new DenyingPluginConsent();
        RuntimeFactory = runtimeFactory;
        Paths = paths;
        Router = new PluginApiRouter([new ManagerModule(this), .. modules]);
        _state.Changed += OnStateChanged;
    }

    private int _disposed;

    private void OnStateChanged(object? sender, EventArgs e) => RefreshGrants();

    public PluginApiRouter Router { get; }
    public IPluginRuntimeFactory RuntimeFactory { get; }
    public PluginPaths Paths { get; }
    public TurnBudgets Budgets => _options.Budgets;

    /// <summary>Runs <c>octopus.*</c> commands for plugins; null until the app sets it.</summary>
    public IAppCommandExecutor? AppCommands { get; set; }

    /// <summary>Opens a plugin view tab for its <c>&lt;view id&gt;.open</c> command; set by the app.</summary>
    public Func<PluginHost, ViewContribution, JsonArray, Task>? ViewOpener { get; set; }

    public IReadOnlyCollection<PluginHost> Hosts => _hosts.Values.ToList();

    /// <summary>A host was added or removed, or changed state.</summary>
    public event EventHandler<PluginHost>? HostChanged;

    /// <summary>A plugin registered or dropped commands or providers.</summary>
    public event EventHandler<PluginHost>? RegistrationsChanged;

    public PluginHost? Find(string id) => _hosts.GetValueOrDefault(id);

    // ---------------------------------------------------------------- start and stop

    /// <summary>Reads the catalog, creates the hosts of enabled plugins and activates those that ask for <c>onStartup</c>.</summary>
    public async Task StartAsync()
    {
        _catalog.Refresh();
        SyncHosts();
        var startup = _hosts.Values.Where(h => h.Manifest.Activation.Contains("onStartup")).ToList();
        if (startup.Count <= 1)
        {
            foreach (var host in startup) await ActivateQuietlyAsync(host).ConfigureAwait(false);
            return;
        }
        // Bound concurrent JS engine cold-starts so many onStartup plugins do not saturate CPU during app boot.
        using var gate = new SemaphoreSlim(Math.Clamp(Environment.ProcessorCount / 2, 2, 4));
        await Task.WhenAll(startup.Select(async host =>
        {
            await gate.WaitAsync().ConfigureAwait(false);
            try { await ActivateQuietlyAsync(host).ConfigureAwait(false); }
            finally { gate.Release(); }
        })).ConfigureAwait(false);
    }

    /// <summary>Creates hosts for newly enabled plugins and removes hosts of plugins that are gone or disabled.</summary>
    public void SyncHosts()
    {
        var wanted = _catalog.Packages
            .Where(p => p.Status == PluginStatus.Enabled && p.Manifest?.Main is not null)
            .ToDictionary(p => p.Id, StringComparer.Ordinal);
        foreach (var (id, host) in _hosts)
        {
            if (!wanted.TryGetValue(id, out var package) || package.Directory != host.Package.Directory || package.Manifest!.Version != host.Manifest.Version)
            {
                if (_hosts.TryRemove(id, out _))
                {
                    _ = RetireAsync(host);
                }
            }
        }
        MigrateLegacyRecords(wanted.Values);
        foreach (var (id, package) in wanted)
        {
            if (_hosts.ContainsKey(id)) continue;
            var host = new PluginHost(package, GrantsFor(package), this);
            if (!_appVisible) host.SetBackgroundThrottled(true);
            if (_hosts.TryAdd(id, host)) HostChanged?.Invoke(this, host);
        }
    }

    private void MigrateLegacyRecords(IEnumerable<PluginPackage> packages)
    {
        var pending = packages
            .Where(p => p.Manifest is not null
                && PluginGrants.NeedsLegacyMigration(_state.Current.Find(p.Id), p.Manifest, p.Source))
            .ToList();
        if (pending.Count == 0) return;

        _state.Update(d =>
        {
            foreach (var package in pending)
            {
                if (d.Find(package.Id) is { } record && package.Manifest is not null)
                {
                    PluginGrants.TryMigrateLegacyRecord(record, package.Manifest, package.Source);
                }
            }
        });
    }

    private async Task RetireAsync(PluginHost host)
    {
        await host.DeactivateAsync(PluginHostState.Stopped).ConfigureAwait(false);
        await host.DisposeAsync().ConfigureAwait(false);
        HostChanged?.Invoke(this, host);
    }

    /// <summary>Switches a plugin on or off and saves the choice.</summary>
    public async Task SetEnabledAsync(string id, bool enabled)
    {
        var package = _catalog.Find(id);
        _state.Update(d =>
        {
            var record = d.Find(id) ?? (d.Plugins[id] = new PluginRecord { Source = package?.Source ?? PluginSource.File, Version = package?.Manifest?.Version, InstalledAt = DateTimeOffset.Now });
            record.Enabled = enabled;
        });
        _crashes.TryRemove(id, out _);
        _engineFaults.TryRemove(id, out _);
        _catalog.Refresh();
        SyncHosts();
        if (enabled && _hosts.TryGetValue(id, out var host) && host.Manifest.Activation.Contains("onStartup"))
        {
            await ActivateQuietlyAsync(host).ConfigureAwait(false);
        }
    }

    /// <summary>Stops and starts a plugin again (also after it was stopped for crashing too often).</summary>
    public async Task ReloadAsync(string id)
    {
        _crashes.TryRemove(id, out _);
        _engineFaults.TryRemove(id, out _);
        if (_hosts.TryRemove(id, out var host))
        {
            await RetireAsync(host).ConfigureAwait(false);
        }
        _catalog.Refresh();
        SyncHosts();
        if (_hosts.TryGetValue(id, out var fresh))
        {
            await ActivateQuietlyAsync(fresh).ConfigureAwait(false);
        }
    }

    /// <summary>For containers that dispose synchronously (the app's, at exit): waits up to 1 second off the caller's context.</summary>
    public void Dispose()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        Task.Run(() => DisposeAsync().AsTask()).GetAwaiter().GetResult();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _state.Changed -= OnStateChanged;
        try { _shutdown.Cancel(); } catch (ObjectDisposedException) { }
        var hosts = _hosts.Values.ToList();
        _hosts.Clear();
        if (hosts.Count > 0)
        {
            var all = Task.WhenAll(hosts.Select(async h =>
            {
                await h.DeactivateAsync(PluginHostState.Stopped).ConfigureAwait(false);
                await h.DisposeAsync().ConfigureAwait(false);
            }));
            try
            {
                await all.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Bounded shutdown: stop waiting after 1 second.
            }
        }
        _shutdown.Dispose();
    }

    // ---------------------------------------------------------------- activation

    /// <summary>Updates background timer throttling across active plugins when the main app window hides or minimizes.</summary>
    public void SetAppVisibility(bool visible)
    {
        if (_appVisible == visible) return;
        _appVisible = visible;
        foreach (var host in _hosts.Values)
        {
            host.SetBackgroundThrottled(!visible);
        }
    }

    /// <summary>Activates a plugin if needed; returns its host once running, null when it cannot run.</summary>
    public Task<PluginHost?> EnsureActiveAsync(string id, CancellationToken cancellationToken = default) =>
        EnsureActiveAsync(id, waitForActivation: false, cancellationToken);

    /// <summary>Optionally waits for <c>activate()</c> to finish. Reentrant callers use the overload that only waits for the runtime.</summary>
    public Task<PluginHost?> EnsureActiveAsync(string id, bool waitForActivation, CancellationToken cancellationToken = default) =>
        EnsureActiveCoreAsync(id, waitForActivation, new HashSet<string>(StringComparer.Ordinal), cancellationToken);

    private async Task<PluginHost?> EnsureActiveCoreAsync(string id, bool waitForActivation, HashSet<string> chain, CancellationToken cancellationToken)
    {
        if (!_hosts.TryGetValue(id, out var host)) return null;
        if (host.State is PluginHostState.Stopped or PluginHostState.Failed) return null;
        if (!chain.Add(id))
        {
            host.Write(PluginLogLevel.Warn, $"Circular extensionDependencies detected while activating \"{id}\"; breaking cycle.");
            return host.State == PluginHostState.Running ? host : null;
        }
        try
        {
            if (host.State == PluginHostState.Inactive && host.Manifest.ExtensionDependencies.Count > 0)
            {
                foreach (var depId in host.Manifest.ExtensionDependencies)
                {
                    if (!_hosts.ContainsKey(depId))
                    {
                        host.Write(PluginLogLevel.Warn, $"extensionDependency \"{depId}\" is not installed or enabled.");
                        continue;
                    }
                    await EnsureActiveCoreAsync(depId, waitForActivation: true, chain, cancellationToken).ConfigureAwait(false);
                }
            }
            if (waitForActivation || host.State != PluginHostState.Running)
            {
                await host.ActivateAsync(cancellationToken, onlyIfAvailable: waitForActivation).ConfigureAwait(false);
            }
            return host.State == PluginHostState.Running ? host : null;
        }
        finally
        {
            chain.Remove(id);
        }
    }

    /// <summary>
    /// An activation event happened (design/plugins/03-清单与生命周期.md §4.2): <c>onProject</c>, <c>onTerminal</c>,
    /// <c>onAgent:&lt;id&gt;</c>, <c>onAgentInstalled:&lt;id&gt;</c>, <c>onFile:&lt;path&gt;</c>.
    /// </summary>
    public Task FireAsync(string activationEvent)
    {
        var hosts = _hosts.Values.Where(h => h.State == PluginHostState.Inactive && Matches(h.Manifest.Activation, activationEvent)).ToList();
        return Task.WhenAll(hosts.Select(h => ActivateQuietlyAsync(h)));
    }

    /// <summary>The current project changed: fires <c>onProject</c> and the <c>onProject:contains:</c> events that match it.</summary>
    public async Task ProjectOpenedAsync(string? projectPath)
    {
        _currentProjectPath = projectPath;
        if (projectPath is null) return;
        var waiting = _hosts.Values.Where(h => h.State == PluginHostState.Inactive).ToList();
        var activations = waiting.Where(h => h.Manifest.Activation.Contains("onProject")).Select(ActivateQuietlyAsync).ToList();
        var checks = waiting.Where(h => !h.Manifest.Activation.Contains("onProject") && h.Manifest.Activation.Any(IsContains)).ToList();
        if (checks.Count > 0)
        {
            // The contains checks read the project directory: not on the caller's thread, which is the UI thread at a
            // project switch.
            var matched = await Task.Run(() => checks.Where(h => h.Manifest.Activation.Any(a =>
                IsContains(a) && ProjectContains(projectPath, a[ContainsPrefix.Length..]))).ToList()).ConfigureAwait(false);
            activations.AddRange(matched.Select(ActivateQuietlyAsync));
        }
        await Task.WhenAll(activations).ConfigureAwait(false);
    }

    private const string ContainsPrefix = "onProject:contains:";

    private static bool IsContains(string activation) => activation.StartsWith(ContainsPrefix, StringComparison.Ordinal);

    private static bool Matches(IReadOnlyList<string> activation, string fired) =>
        activation.Any(a => a == fired || (a.StartsWith("onFile:", StringComparison.Ordinal) && fired.StartsWith("onFile:", StringComparison.Ordinal)
            && Glob.IsMatch(a["onFile:".Length..], Path.GetFileName(fired["onFile:".Length..]))));

    /// <summary>Looks at the project root and its direct sub-directories only (an activation check must stay cheap).</summary>
    private static bool ProjectContains(string root, string glob)
    {
        try
        {
            if (Directory.EnumerateFileSystemEntries(root).Any(e => Glob.IsMatch(glob, Path.GetFileName(e)))) return true;
            return Directory.EnumerateDirectories(root).Take(200)
                .Any(d => Directory.EnumerateFileSystemEntries(d).Any(e => Glob.IsMatch(glob, $"{Path.GetFileName(d)}/{Path.GetFileName(e)}")));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private async Task ActivateQuietlyAsync(PluginHost host)
    {
        try
        {
            await EnsureActiveCoreAsync(host.Id, waitForActivation: false, new HashSet<string>(StringComparer.Ordinal), _shutdown.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    // ---------------------------------------------------------------- commands

    /// <summary>Commands contributed by enabled plugins (declared in their manifests; available before activation).</summary>
    public IEnumerable<(PluginHost Host, CommandContribution Command)> Commands =>
        _hosts.Values.SelectMany(h => h.Manifest.Contributes.Commands.Select(c => (h, c)));

    /// <summary>Runs a plugin command, activating its plugin first; or an Octopus command when the id starts with <c>octopus.</c>.</summary>
    public async Task<JsonNode?> ExecuteCommandAsync(string commandId, JsonArray? args = null, CancellationToken cancellationToken = default)
    {
        args ??= [];
        // Built-in plugins have ids under "octopus." too, so a declared plugin command is looked for first.
        var owner = _hosts.Values.FirstOrDefault(h =>
            h.Manifest.Contributes.Commands.Any(c => c.Id == commandId) || h.Manifest.Contributes.Views.Any(v => $"{v.Id}.open" == commandId));
        if (owner is null)
        {
            if (AppCommands is { } app && app.CanExecute(commandId)) return await app.ExecuteAsync(commandId, args, cancellationToken).ConfigureAwait(false);
            throw new PluginApiException("NotFound", $"No enabled plugin provides the command \"{commandId}\".");
        }
        // "<view id>.open" is generated for every view (design/plugins/06-标签与渲染.md §3): the app opens the tab,
        // and the tab activates the plugin when it is shown.
        if (owner.Manifest.Contributes.Views.FirstOrDefault(v => $"{v.Id}.open" == commandId) is { } view
            && !owner.Manifest.Contributes.Commands.Any(c => c.Id == commandId))
        {
            if (ViewOpener is null) throw PluginApiException.Unsupported("Opening plugin views");
            await ViewOpener(owner, view, args).ConfigureAwait(false);
            return null;
        }
        var host = await EnsureActiveAsync(owner.Id, cancellationToken).ConfigureAwait(false)
            ?? throw new PluginApiException("Unavailable", $"The plugin {owner.Id} is not running: {owner.LastError}");
        if (!host.Commands.Contains(commandId))
        {
            throw new PluginApiException("NotFound", $"{host.Id} declares \"{commandId}\" but did not register a handler for it in activate().");
        }
        var result = await host.InvokeAsync($"command:{commandId}", args, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        return JsonNode.Parse(result);
    }

    // ---------------------------------------------------------------- events to every plugin

    /// <summary>Sends an event to every running plugin that subscribed to it.</summary>
    public void Broadcast(string @event, JsonNode? payload, Func<JsonNode?, bool>? matches = null)
    {
        foreach (var host in _hosts.Values)
        {
            if (host.State == PluginHostState.Running) host.Emit(@event, payload, matches);
        }
    }

    // ---------------------------------------------------------------- grants

    private PluginGrants GrantsFor(PluginPackage package) =>
        new(package.Manifest!, _state.Current.Find(package.Id), package.Source == PluginSource.Builtin, package.Source);

    private void RefreshGrants()
    {
        foreach (var host in _hosts.Values)
        {
            host.Grants = GrantsFor(host.Package);
            if (host.State == PluginHostState.Running) host.Emit("permissions.changed", null);
        }
    }

    // ---------------------------------------------------------------- IPluginHostOwner

    void IPluginHostOwner.OnFault(PluginHost host, PluginFault fault) => _ = HandleCrashAsync(host, fault);

    private async Task HandleCrashAsync(PluginHost host, PluginFault fault)
    {
        await host.CrashAsync(fault.Message).ConfigureAwait(false);
        var now = DateTimeOffset.Now;
        // An engine-internal fault is not the plugin's script failing: it has its own, larger budget (#289).
        var engineFault = fault.Kind == PluginFaultKind.Internal;
        var recent = (engineFault ? _engineFaults : _crashes).GetOrAdd(host.Id, _ => []);
        int count;
        lock (recent)
        {
            recent.Add(now);
            recent.RemoveAll(t => now - t > _options.CrashWindow);
            count = recent.Count;
        }
        _state.Update(d =>
        {
            if (d.Find(host.Id) is { } record) record.Crashes.Add(now);
        });
        if (engineFault ? count >= _options.MaxEngineFaults : count >= _options.MaxCrashes)
        {
            var what = engineFault ? "internal engine errors" : "crashes";
            host.MarkStopped($"Stopped after {count} {what} within {_options.CrashWindow.TotalMinutes:0} minutes. Last: {fault.Message}");
            return;
        }
        var delay = _options.RestartDelays[Math.Min(count - 1, _options.RestartDelays.Count - 1)];
        try
        {
            await Task.Delay(delay, _shutdown.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (_hosts.TryGetValue(host.Id, out var current) && current == host && host.State == PluginHostState.Crashed)
        {
            await ActivateQuietlyAsync(host).ConfigureAwait(false);
        }
    }

    void IPluginHostOwner.OnRegistrationsChanged(PluginHost host) => RegistrationsChanged?.Invoke(this, host);

    void IPluginHostOwner.OnStateChanged(PluginHost host) => HostChanged?.Invoke(this, host);

    private bool WouldFormExportCycleLocked(string callerId, string targetId)
    {
        // BFS from targetId along active call edges; if callerId is reachable, adding callerId -> targetId closes a cycle.
        var visited = new HashSet<string>(StringComparer.Ordinal) { targetId };
        var queue = new Queue<string>();
        queue.Enqueue(targetId);
        while (queue.Count > 0)
        {
            var curr = queue.Dequeue();
            if (string.Equals(curr, callerId, StringComparison.Ordinal)) return true;
            foreach (var (from, to) in _activeExportEdges)
            {
                if (string.Equals(from, curr, StringComparison.Ordinal) && visited.Add(to))
                {
                    queue.Enqueue(to);
                }
            }
        }
        return false;
    }

    private int ComputeCallDepthLocked(string callerId)
    {
        var depth = 0;
        var current = callerId;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (visited.Add(current))
        {
            var found = false;
            foreach (var (from, to) in _activeExportEdges)
            {
                if (string.Equals(to, current, StringComparison.Ordinal))
                {
                    depth++;
                    current = from;
                    found = true;
                    break;
                }
            }
            if (!found) break;
        }
        return depth;
    }

    // ---------------------------------------------------------------- the manager's own API

    private sealed class ManagerModule(PluginManager manager) : IPluginApiModule
    {
        public void Register(PluginApiRouter router)
        {
            router.Request("commands.execute", async (call, ct) =>
            {
                var id = call.RequiredString("id");
                var args = call["args"] as JsonArray ?? [];
                var result = await manager.ExecuteCommandAsync(id, (JsonArray)args.DeepClone(), ct).ConfigureAwait(false);
                return PluginReply.Of(result);
            });
            router.Request("commands.list", (call, _) =>
            {
                var list = new JsonArray();
                foreach (var (host, command) in manager.Commands)
                {
                    list.Add((JsonNode)new JsonObject { ["id"] = command.Id, ["title"] = command.Title, ["category"] = command.Category, ["plugin"] = host.Id });
                }
                if (manager.AppCommands is { } app)
                {
                    foreach (var builtin in app.BuiltinCommands)
                    {
                        list.Add((JsonNode)new JsonObject { ["id"] = builtin.Id, ["title"] = builtin.Title, ["category"] = builtin.Category, ["plugin"] = "octopus" });
                    }
                }
                return Task.FromResult(PluginReply.Of(list));
            });
            router.Sync("permissions.has", call => call.Plugin.Grants.Has(call.RequiredString("permission")) ? "true" : "false");
            router.Notify("plugins.exports.publish", call =>
            {
                if (call["methods"] is JsonArray arr)
                {
                    var methods = new List<string>(arr.Count);
                    foreach (var item in arr)
                    {
                        if (item is JsonValue v && v.TryGetValue<string>(out var name) && !string.IsNullOrWhiteSpace(name))
                        {
                            methods.Add(name);
                        }
                    }
                    call.Plugin.SetExportedMethods(methods);
                }
            });
            router.Request("plugins.list", (_, _) =>
            {
                var list = new JsonArray();
                foreach (var host in manager.Hosts)
                {
                    var methods = new JsonArray();
                    foreach (var m in host.ExportedMethods) methods.Add((JsonNode?)JsonValue.Create(m));
                    list.Add((JsonNode)new JsonObject
                    {
                        ["id"] = host.Id,
                        ["name"] = host.Manifest.Name,
                        ["version"] = host.Manifest.Version,
                        ["active"] = host.State == PluginHostState.Running,
                        ["exportMethods"] = methods,
                    });
                }
                return Task.FromResult(PluginReply.Of(list));
            });
            router.Request("plugins.exports.describe", async (call, ct) =>
            {
                var targetId = call.RequiredString("targetId").Trim();
                if (string.Equals(targetId, call.Plugin.Id, StringComparison.Ordinal))
                {
                    throw PluginApiException.Invalid("A plugin cannot call plugins.getExports on itself.");
                }
                var target = manager.Find(targetId);
                if (target is null || target.State is PluginHostState.Stopped or PluginHostState.Failed)
                {
                    return PluginReply.Of((JsonNode?)null);
                }
                if (call.Plugin.IsActivatingLifecycle && target.IsActivatingLifecycle)
                {
                    throw new PluginApiException("CycleDetected", $"Circular activation between \"{call.Plugin.Id}\" and \"{targetId}\".");
                }
                var active = await manager.EnsureActiveAsync(targetId, waitForActivation: true, ct).ConfigureAwait(false);
                if (active is null) return PluginReply.Of((JsonNode?)null);

                var methods = new JsonArray();
                foreach (var m in active.ExportedMethods) methods.Add((JsonNode?)JsonValue.Create(m));
                return PluginReply.Of(new JsonObject
                {
                    ["id"] = active.Id,
                    ["active"] = true,
                    ["methods"] = methods,
                });
            });
            router.Request("plugins.exports.call", async (call, ct) =>
            {
                const int maxExportCallDepth = 4;
                var targetId = call.RequiredString("targetId").Trim();
                var method = call.RequiredString("method").Trim();
                var args = call["args"] as JsonArray ?? [];
                if (string.Equals(targetId, call.Plugin.Id, StringComparison.Ordinal))
                {
                    throw PluginApiException.Invalid("A plugin cannot invoke its own exported methods via IPC.");
                }
                var target = manager.Find(targetId)
                    ?? throw new PluginApiException("NotFound", $"Plugin \"{targetId}\" is not enabled.");
                if (target.State != PluginHostState.Running)
                {
                    target = await manager.EnsureActiveAsync(targetId, waitForActivation: true, ct).ConfigureAwait(false)
                        ?? throw new PluginApiException("Unavailable", $"Plugin \"{targetId}\" is not running.");
                }
                if (!target.ExportedMethods.Contains(method, StringComparer.Ordinal))
                {
                    throw new PluginApiException("NotFound", $"Plugin \"{targetId}\" does not export method \"{method}\".");
                }

                var edge = (call.Plugin.Id, targetId);
                lock (manager._interopGate)
                {
                    if (manager.WouldFormExportCycleLocked(call.Plugin.Id, targetId))
                    {
                        throw new PluginApiException("CycleDetected", $"Circular cross-plugin export call detected ({call.Plugin.Id} -> {targetId}).");
                    }
                    if (manager._activeExportEdges.Count(e => string.Equals(e.CallerId, call.Plugin.Id, StringComparison.Ordinal)) >= maxExportCallDepth
                        || manager.ComputeCallDepthLocked(call.Plugin.Id) >= maxExportCallDepth)
                    {
                        throw new PluginApiException("LimitExceeded", $"Cross-plugin export call depth exceeded limit ({maxExportCallDepth}).");
                    }
                    manager._activeExportEdges.Add(edge);
                }
                try
                {
                    var resultJson = await target.InvokeAsync(
                        "plugins.export.call",
                        new JsonArray(JsonValue.Create(method), args.DeepClone()),
                        TimeSpan.FromSeconds(5),
                        ct).ConfigureAwait(false);
                    return PluginReply.Of(string.IsNullOrWhiteSpace(resultJson) ? null : JsonNode.Parse(resultJson));
                }
                catch (PluginInvokeException ex)
                {
                    throw new PluginApiException(ex.Code, ex.Message);
                }
                catch (TimeoutException ex)
                {
                    throw new PluginApiException("Timeout", ex.Message);
                }
                finally
                {
                    lock (manager._interopGate)
                    {
                        manager._activeExportEdges.Remove(edge);
                    }
                }
            });
            router.Request("permissions.request", async (call, ct) =>
            {
                var key = call.RequiredString("permission");
                var grants = call.Plugin.Grants;
                var matching = grants.Manifest.Permissions.Requests.Where(r => r.Key == key).ToList();
                if (matching.Count == 0) return PluginReply.Of(false);
                var ungranted = matching.Where(r => !grants.IsGranted(r)).ToList();
                if (ungranted.Count == 0) return PluginReply.Of(true);

                var reason = call.String("reason");
                var allGranted = true;
                foreach (var request in ungranted)
                {
                    if (call.Plugin.Grants.IsGranted(request)) continue;
                    if (call.Plugin.Grants.IsDenied(request))
                    {
                        allGranted = false;
                        continue;
                    }
                    var granted = await manager._consent.RequestPermissionAsync(call.Plugin, request, reason, ct).ConfigureAwait(false);
                    manager._state.Update(d =>
                    {
                        var record = d.Find(call.Plugin.Id) ?? (d.Plugins[call.Plugin.Id] = new PluginRecord { Enabled = true, Source = call.Plugin.Package.Source, Version = call.Plugin.Manifest.Version });
                        PluginGrants.SetGrant(record, call.Plugin.Manifest, request, granted, call.Plugin.Package.Source);
                    });
                    if (!granted)
                    {
                        allGranted = false;
                        break;
                    }
                }
                return PluginReply.Of(allGranted);
            });
        }
    }
}
