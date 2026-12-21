using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Octopus.Core.Plugins;
using Octopus.Plugins.Catalog;

namespace Octopus.Plugins.Runtime;

public enum PluginHostState
{
    /// <summary>Enabled but its code has not run yet (no activation event so far).</summary>
    Inactive,
    Activating,
    Running,
    /// <summary>The engine faulted; a restart is scheduled.</summary>
    Crashed,
    /// <summary>Crashed too often, or deactivated; needs the user (or a new activation) to start again.</summary>
    Stopped,
    /// <summary>The code could not be loaded or activate() failed; see <see cref="PluginHost.LastError"/>.</summary>
    Failed,
}

public sealed record PluginLogEntry(DateTimeOffset Time, PluginLogLevel Level, string Text);

/// <summary>Raised by <see cref="PluginHost.InvokeAsync"/> when the plugin's handler threw or the plugin is not running.</summary>
public sealed class PluginInvokeException(string code, string message, string? stack = null) : Exception(message)
{
    public string Code { get; } = code;
    public string? PluginStack { get; } = stack;
}

/// <summary>What a host needs from the manager that owns it.</summary>
internal interface IPluginHostOwner
{
    PluginApiRouter Router { get; }
    IPluginRuntimeFactory RuntimeFactory { get; }
    PluginPaths Paths { get; }
    TurnBudgets Budgets { get; }
    void OnFault(PluginHost host, PluginFault fault);
    void OnRegistrationsChanged(PluginHost host);
    void OnStateChanged(PluginHost host);
}

/// <summary>
/// One plugin at run time: its runtime, the calls in flight both ways, its timers, event subscriptions and what it
/// registered (design/plugins/02-运行时.md). Everything the plugin registered is dropped when it stops, whatever
/// the plugin itself cleaned up.
/// </summary>
public sealed class PluginHost : IPluginRuntimeSink, IAsyncDisposable
{
    public const int LogCapacity = 2000;
    public const long LogFileLimit = 2 * 1024 * 1024;
    public static readonly TimeSpan ActivateTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan DefaultInvokeTimeout = TimeSpan.FromSeconds(5);

    private readonly IPluginHostOwner _owner;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<string>> _calls = new();
    private readonly ConcurrentDictionary<long, CancellationTokenSource> _requests = new();
    private readonly PluginTimerScheduler _timers;
    private readonly ConcurrentDictionary<string, PluginSubscription> _subscriptions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _commands = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string Kind, string Id), long> _providers = new();
    private long _providerRegistrationVersion;
    private readonly LinkedList<PluginLogEntry> _log = new();
    private readonly Channel<PluginLogEntry> _logFile = Channel.CreateUnbounded<PluginLogEntry>(new UnboundedChannelOptions { SingleReader = true });
    private int _logWriterStarted;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private IPluginRuntime? _runtime;
    private long _nextCall;
    private int _activationVersion;
    private int _activatingLifecycle;
    private volatile IReadOnlyList<string> _exportedMethods = [];
    private PluginHostState _state = PluginHostState.Inactive;

    internal PluginHost(PluginPackage package, PluginGrants grants, IPluginHostOwner owner)
    {
        Package = package;
        Manifest = package.Manifest ?? throw new ArgumentException("The package has no manifest.", nameof(package));
        Grants = grants;
        _owner = owner;
        _timers = new PluginTimerScheduler(
            id => _runtime?.Post(new PluginInbound(InboundKind.Timer, id, "", "")),
            warning => Write(PluginLogLevel.Warn, warning));
    }

    public string Id => Manifest.Id;
    public PluginPackage Package { get; }
    public PluginManifest Manifest { get; }
    public PluginGrants Grants { get; internal set; }
    public string? LastError { get; private set; }
    public DateTimeOffset? ActivatedAt { get; private set; }

    /// <summary>Changes each time this host starts a new runtime, including after a crash.</summary>
    public int ActivationVersion => Volatile.Read(ref _activationVersion);

    public PluginHostState State
    {
        get => _state;
        private set
        {
            if (_state == value) return;
            _state = value;
            _owner.OnStateChanged(this);
        }
    }

    public IReadOnlyCollection<string> Commands => _commands.Keys.ToList();
    public IReadOnlyCollection<(string Kind, string Id)> Providers => _providers.Keys.ToList();
    /// <summary>Callable method names published by this plugin's <c>activate()</c> return value (<c>plugins.exports</c>).</summary>
    public IReadOnlyList<string> ExportedMethods => _exportedMethods;
    /// <summary>True while <c>activate()</c> is actively running inside the JS worker.</summary>
    internal bool IsActivatingLifecycle => Volatile.Read(ref _activatingLifecycle) != 0;

    internal void SetExportedMethods(IReadOnlyList<string> methods)
    {
        var cleaned = methods
            .Where(static m => !string.IsNullOrWhiteSpace(m))
            .Select(static m => m.Trim())
            .Distinct(StringComparer.Ordinal)
            .Take(64)
            .ToArray();
        _exportedMethods = cleaned;
    }

    /// <summary>The current registration of one provider, including replacements for the same id.</summary>
    public long? GetProviderRegistrationVersion(string kind, string id) =>
        _providers.TryGetValue((kind, id), out var version) ? version : null;
    public IReadOnlyCollection<PluginSubscription> Subscriptions => _subscriptions.Values.ToList();
    public PluginRuntimeStats? Stats => _runtime?.Stats;
    public int ActiveTimerCount => _timers.ActiveCount;
    public bool IsBackgroundThrottled => _timers.IsBackgroundThrottled;
    public int SubscriptionCount => _subscriptions.Count;
    public int CommandCount => _commands.Count;
    public int ProviderCount => _providers.Count;
    public void ResetPeakStats() => (_runtime as IPluginRuntimeDiagnostics)?.ResetPeakStats();

    public IReadOnlyList<PluginLogEntry> Log
    {
        get { lock (_log) return _log.ToList(); }
    }

    public event EventHandler<PluginLogEntry>? Logged;

    public string DataDirectory => _owner.Paths.DataDirectoryOf(Id);
    public string FilesDirectory => _owner.Paths.FilesDirectoryOf(Id);
    public string BinariesDirectory => _owner.Paths.BinariesDirectoryOf(Id);
    public string TempDirectory => _owner.Paths.TempDirectoryOf(Id);

    // ---------------------------------------------------------------- lifecycle

    /// <summary>Loads the code and runs <c>activate()</c>. Safe to call while already running.</summary>
    internal async Task ActivateAsync(CancellationToken cancellationToken, bool onlyIfAvailable = false)
    {
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (State == PluginHostState.Running || Manifest.Main is null)
            {
                return;
            }
            // The host can fail or crash while an activation waiter is queued for the lifecycle lock.
            if (onlyIfAvailable && State is PluginHostState.Failed or PluginHostState.Stopped or PluginHostState.Crashed) return;
            Interlocked.Increment(ref _activationVersion);
            State = PluginHostState.Activating;
            LastError = null;
            Directory.CreateDirectory(DataDirectory);
            var runtime = _owner.RuntimeFactory.Create();
            try
            {
                var options = new PluginRuntimeOptions(Id, Package.Directory, Manifest.Main, Manifest.UnsafeEval, _owner.Budgets);
                await Task.Run(() => runtime.StartAsync(options, this, cancellationToken), cancellationToken).ConfigureAwait(false);
            }
            catch (PluginLoadException e)
            {
                await runtime.DisposeAsync().ConfigureAwait(false);
                Fail(e.Line > 0 ? $"{e.SourceName}:{e.Line}:{e.Column} {e.Message}" : e.Message);
                return;
            }
            _runtime = runtime;
            State = PluginHostState.Running;
            try
            {
                Directory.CreateDirectory(_owner.Paths.FilesDirectoryOf(Id));
                Directory.CreateDirectory(TempDirectory);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Write(PluginLogLevel.Warn, $"Could not create the plugin's directories: {e.Message}");
            }
            var context = new JsonObject
            {
                ["id"] = Id,
                ["version"] = Manifest.Version,
                ["pluginPath"] = Package.Directory,
                ["dataPath"] = _owner.Paths.FilesDirectoryOf(Id),
                ["tmpPath"] = TempDirectory,
            };
            Volatile.Write(ref _activatingLifecycle, 1);
            try
            {
                await CallAsync(InboundKind.Lifecycle, "activate", context.ToJsonString(), ActivateTimeout, cancellationToken).ConfigureAwait(false);
                ActivatedAt = DateTimeOffset.Now;
            }
            catch (Exception e) when (e is PluginInvokeException or TimeoutException)
            {
                await StopRuntimeAsync().ConfigureAwait(false);
                Fail($"activate() failed: {e.Message}");
            }
            finally
            {
                Volatile.Write(ref _activatingLifecycle, 0);
            }
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    /// <summary>Runs <c>deactivate()</c> (2 seconds at most) and stops the runtime.</summary>
    internal async Task DeactivateAsync(PluginHostState after = PluginHostState.Inactive)
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (State == PluginHostState.Running)
            {
                try
                {
                    await CallAsync(InboundKind.Lifecycle, "deactivate", "", TimeSpan.FromSeconds(2), CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception e) when (e is PluginInvokeException or TimeoutException)
                {
                    Write(PluginLogLevel.Warn, $"deactivate() did not finish cleanly: {e.Message}");
                }
            }
            await StopRuntimeAsync().ConfigureAwait(false);
            State = after;
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    /// <summary>After a fault: drop the runtime and everything registered; the owner decides about a restart.</summary>
    internal async Task CrashAsync(string reason)
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            LastError = reason;
            await StopRuntimeAsync().ConfigureAwait(false);
            State = PluginHostState.Crashed;
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    internal void MarkStopped(string reason)
    {
        LastError = reason;
        State = PluginHostState.Stopped;
    }

    private void Fail(string message)
    {
        LastError = message;
        Write(PluginLogLevel.Error, message);
        State = PluginHostState.Failed;
    }

    private async Task StopRuntimeAsync()
    {
        var runtime = Interlocked.Exchange(ref _runtime, null);
        _timers.ClearAll();
        foreach (var (_, cts) in _requests) cts.Cancel();
        _requests.Clear();
        foreach (var (_, call) in _calls) call.TrySetException(new PluginInvokeException("Stopped", "The plugin stopped."));
        _calls.Clear();
        foreach (var subscription in _subscriptions.Values)
        {
            foreach (var module in _owner.Router.Modules) module.Unsubscribed(this, subscription);
        }
        _subscriptions.Clear();
        var hadRegistrations = !_commands.IsEmpty || !_providers.IsEmpty;
        _commands.Clear();
        _providers.Clear();
        _exportedMethods = [];
        foreach (var module in _owner.Router.Modules)
        {
            try { module.Reset(this); } catch (Exception e) { Write(PluginLogLevel.Error, $"Reset failed in {module.GetType().Name}: {e.Message}"); }
        }
        if (hadRegistrations) _owner.OnRegistrationsChanged(this);
        if (runtime is not null) await runtime.DisposeAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await StopRuntimeAsync().ConfigureAwait(false);
        _timers.Dispose();
        _logFile.Writer.TryComplete();
    }

    // ---------------------------------------------------------------- calling the plugin

    /// <summary>
    /// Runs a handler the plugin registered (a command, a view method…) and returns its result as JSON.
    /// </summary>
    /// <exception cref="PluginInvokeException">The handler threw, or the plugin is not running.</exception>
    /// <exception cref="TimeoutException">No answer within <paramref name="timeout"/>.</exception>
    public Task<string> InvokeAsync(string handler, JsonArray? args = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        CallAsync(InboundKind.Invoke, handler, (args ?? []).ToJsonString(), timeout ?? DefaultInvokeTimeout, cancellationToken);

    private async Task<string> CallAsync(InboundKind kind, string name, string json, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (_runtime is not { } runtime || State is not (PluginHostState.Running or PluginHostState.Activating))
        {
            throw new PluginInvokeException("NotRunning", $"The plugin {Id} is not running.");
        }
        var id = Interlocked.Increment(ref _nextCall);
        var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _calls[id] = completion;
        runtime.Post(new PluginInbound(kind, id, name, json));
        try
        {
            return await completion.Task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"{Id} did not answer \"{name}\" within {timeout.TotalSeconds:0.#} s.");
        }
        finally
        {
            _calls.TryRemove(id, out _);
        }
    }

    /// <summary>Sends an event to the plugin's subscriptions of <paramref name="event"/> whose arguments <paramref name="matches"/>.</summary>
    public void Emit(string @event, JsonNode? payload, Func<JsonNode?, bool>? matches = null)
    {
        if (IsCoalescableSnapshotEvent(@event))
        {
            EmitCoalesced(@event, payload, matches);
            return;
        }
        if (_runtime is not { } runtime) return;
        string? json = null;
        foreach (var (_, subscription) in _subscriptions)
        {
            if (subscription.Event != @event || (matches is not null && !matches(subscription.Args))) continue;
            json ??= payload?.ToJsonString() ?? "null";
            runtime.Post(new PluginInbound(InboundKind.Event, 0, subscription.Key, json));
        }
    }

    /// <summary>
    /// Sends a state-snapshot event, replacing any unconsumed queued snapshot for the same subscription key
    /// (optionally scoped by <paramref name="coalesceScope"/>, e.g. an editor id or repository root) when the runtime supports coalescing.
    /// </summary>
    public void EmitCoalesced(string @event, JsonNode? payload, Func<JsonNode?, bool>? matches = null, string? coalesceScope = null)
    {
        if (_runtime is not { } runtime) return;
        var coalescing = runtime as IPluginCoalescingRuntime;
        string? json = null;
        foreach (var (_, subscription) in _subscriptions)
        {
            if (subscription.Event != @event || (matches is not null && !matches(subscription.Args))) continue;
            json ??= payload?.ToJsonString() ?? "null";
            var inbound = new PluginInbound(InboundKind.Event, 0, subscription.Key, json);
            if (coalescing is not null)
            {
                var key = string.IsNullOrEmpty(coalesceScope) ? subscription.Key : $"{subscription.Key}\0{coalesceScope}";
                coalescing.PostCoalesced(key, inbound);
            }
            else
            {
                runtime.Post(inbound);
            }
        }
    }

    private static bool IsCoalescableSnapshotEvent(string @event) =>
        @event is "sessions.telemetry" or "layout.changed" or "app.state" or "theme.changed";

    /// <summary>Throttles short repeating timers while the app window is hidden/minimized (exempting messaging channel plugins).</summary>
    internal void SetBackgroundThrottled(bool throttled)
    {
        if (throttled && Manifest.Contributes.Channels.Count > 0) return;
        _timers.SetBackgroundThrottled(throttled);
    }

    /// <summary>Sends an event to one subscription key (when a module tracks the key itself, e.g. a file watcher).</summary>
    public void EmitTo(string key, JsonNode? payload)
    {
        if (_runtime is { } runtime && _subscriptions.ContainsKey(key))
        {
            runtime.Post(new PluginInbound(InboundKind.Event, 0, key, payload?.ToJsonString() ?? "null"));
        }
    }

    public bool IsSubscribed(string @event)
    {
        foreach (var (_, subscription) in _subscriptions)
        {
            if (subscription.Event == @event) return true;
        }
        return false;
    }

    // ---------------------------------------------------------------- the plugin calling the host

    void IPluginRuntimeSink.OnOutbound(in PluginOutbound message)
    {
        switch (message.Kind)
        {
            case OutboundKind.Result:
                if (_calls.TryGetValue(message.Id, out var done)) done.TrySetResult(message.Json);
                return;
            case OutboundKind.Error:
                if (_calls.TryGetValue(message.Id, out var failed))
                {
                    var error = Parse(message.Json);
                    failed.TrySetException(new PluginInvokeException(
                        error?["code"]?.GetValue<string>() ?? "PluginError",
                        error?["message"]?.GetValue<string>() ?? "The plugin's handler failed.",
                        error?["stack"]?.GetValue<string>()));
                }
                return;
            case OutboundKind.Notify:
                HandleNotify(message.Method, message.Json, message.Text);
                return;
            case OutboundKind.Request:
                StartRequest(message.Id, message.Method, message.Json, message.Text);
                return;
        }
    }

    private void StartRequest(long id, string method, string json, string text)
    {
        var runtime = _runtime;
        if (runtime is null) return;
        var handler = _owner.Router.FindRequest(method);
        if (handler is null)
        {
            runtime.Post(new PluginInbound(InboundKind.Reject, id, "", PluginApiException.Unsupported($"\"{method}\"").ToJson()));
            return;
        }
        var cts = new CancellationTokenSource();
        _requests[id] = cts;
        _ = Task.Run(async () =>
        {
            PluginInbound answer;
            try
            {
                var reply = await handler(new PluginCall(this, method, json, text), cts.Token).ConfigureAwait(false);
                answer = new PluginInbound(InboundKind.Resolve, id, "", reply.Json, reply.Text);
            }
            catch (PluginApiException e)
            {
                answer = new PluginInbound(InboundKind.Reject, id, "", e.ToJson());
            }
            catch (OperationCanceledException)
            {
                answer = new PluginInbound(InboundKind.Reject, id, "", new PluginApiException("Cancelled", "The operation was cancelled.").ToJson());
            }
            catch (Exception e)
            {
                Write(PluginLogLevel.Error, $"{method} failed in the host: {e.GetType().Name}: {e.Message}");
                answer = new PluginInbound(InboundKind.Reject, id, "", new PluginApiException("Internal", $"{method} failed.").ToJson());
            }
            finally
            {
                _requests.TryRemove(id, out _);
                cts.Dispose();
            }
            _runtime?.Post(answer);
        });
    }

    private void HandleNotify(string method, string json, string text)
    {
        if (FastControlNotify.TryParse(method, json, out var fast))
        {
            switch (fast)
            {
                case TimerSetOp(var id, var ms, var repeat):
                    _timers.Set(id, ms, repeat);
                    break;
                case TimerClearOp(var id):
                    _timers.Clear(id);
                    break;
                case RequestCancelOp(var id):
                    if (_requests.TryGetValue(id, out var cts)) cts.Cancel();
                    break;
                case null:
                    break;
            }
            return;
        }
        switch (method)
        {
            case "events.subscribe":
                if (Parse(json) is { } subArgs && subArgs["key"]?.GetValue<string>() is { } key && subArgs["event"]?.GetValue<string>() is { } ev)
                {
                    var subscription = new PluginSubscription(ev, key, subArgs["args"]?.DeepClone());
                    _subscriptions[key] = subscription;
                    foreach (var module in _owner.Router.Modules) module.Subscribed(this, subscription);
                }
                return;
            case "events.unsubscribe":
                if (Parse(json)?["key"]?.GetValue<string>() is { } oldKey && _subscriptions.TryRemove(oldKey, out var old))
                {
                    foreach (var module in _owner.Router.Modules) module.Unsubscribed(this, old);
                }
                return;
            case "commands.register":
                if (Parse(json)?["id"]?.GetValue<string>() is { } command)
                {
                    if (IsOwnCommand(command)) { _commands[command] = 0; _owner.OnRegistrationsChanged(this); }
                    else
                    {
                        Write(PluginLogLevel.Warn, $"commands.register: \"{command}\" must be declared in plugin.json contributes.commands");
                    }
                }
                return;
            case "commands.unregister":
                if (Parse(json)?["id"]?.GetValue<string>() is { } gone && _commands.TryRemove(gone, out _)) _owner.OnRegistrationsChanged(this);
                return;
            case "providers.register":
                if (Parse(json) is { } regArgs && regArgs["kind"]?.GetValue<string>() is { } kind && regArgs["id"]?.GetValue<string>() is { } providerId)
                {
                    if (IsDeclaredProvider(kind, providerId))
                    {
                        _providers[(kind, providerId)] = Interlocked.Increment(ref _providerRegistrationVersion);
                        _owner.OnRegistrationsChanged(this);
                    }
                    else
                    {
                        Write(PluginLogLevel.Warn, $"{kind} \"{providerId}\" must be declared in plugin.json contributes");
                    }
                }
                return;
            case "providers.unregister":
                if (Parse(json) is { } unregArgs && unregArgs["kind"]?.GetValue<string>() is { } k && unregArgs["id"]?.GetValue<string>() is { } p && _providers.TryRemove((k, p), out _))
                    _owner.OnRegistrationsChanged(this);
                return;
        }
        if (_owner.Router.FindNotify(method) is { } notify)
        {
            try
            {
                notify(new PluginCall(this, method, json, text));
            }
            catch (PluginApiException e)
            {
                Write(PluginLogLevel.Warn, $"{method}: {e.Message}");
            }
            catch (Exception e)
            {
                Write(PluginLogLevel.Error, $"{method} failed in the host: {e.GetType().Name}: {e.Message}");
            }
        }
        else
        {
            Write(PluginLogLevel.Warn, $"\"{method}\" is not available in this version of Octopus.");
        }
    }

    private bool IsOwnCommand(string command) =>
        Manifest.Contributes.Commands.Any(c => c.Id == command) || Manifest.Contributes.Views.Any(v => $"{v.Id}.open" == command);

    private bool IsDeclaredProvider(string kind, string id)
    {
        var c = Manifest.Contributes;
        return kind switch
        {
            "view" => c.Views.Any(v => v.Id == id),
            "editor" => c.Editors.Any(e => e.Id == id),
            "panel" => c.Panels.Any(p => p.Id == id),
            "sidebarSection" => c.SidebarSections.Any(s => s.Id == id),
            "sidebarLayout" => c.SidebarLayouts.Any(l => l.Id == id),
            "mcpTool" => c.McpTools.Any(t => t.Id == id),
            "mcpServer" => c.McpServers.Any(s => s.Id == id),
            "contextProvider" => c.ContextProviders.Any(p => p.Id == id),
            "launchContributor" => c.LaunchContributors.Any(l => l.Id == id),
            "approvalHook" => c.ApprovalHooks.Any(a => a.Id == id),
            "channel" or "channels" => c.Channels.Any(ch => ch.Id == id),
            "composerAction" => c.ComposerActions.Any(a => a.Id == id),
            "slashCommand" => c.SlashCommands.Any(s => s.Id == id),
            "timelineAction" => c.TimelineActions.Any(a => a.Id == id),
            "timelineCard" => c.TimelineCards.Any(card => card.Id == id),
            _ => false,
        };
    }

    string IPluginRuntimeSink.OnSync(string method, string json)
    {
        var handler = _owner.Router.FindSync(method);
        if (handler is null) return "";
        try
        {
            return handler(new PluginCall(this, method, json, ""));
        }
        catch (Exception e)
        {
            Write(PluginLogLevel.Warn, $"{method}: {e.Message}");
            return "";
        }
    }

    void IPluginRuntimeSink.OnLog(PluginLogLevel level, string text) => Write(level, text);

    void IPluginRuntimeSink.OnFault(PluginFault fault)
    {
        Write(PluginLogLevel.Error, $"The plugin stopped: {fault.Message}");
        _owner.OnFault(this, fault);
    }

    private static JsonNode? Parse(string json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        try { return JsonNode.Parse(json); }
        catch (System.Text.Json.JsonException) { return null; }
    }

    // ---------------------------------------------------------------- log

    /// <summary>Adds a line to the plugin's log (memory ring and <c>plugin-data/&lt;id&gt;/log.txt</c>).</summary>
    public void Write(PluginLogLevel level, string text)
    {
        var entry = new PluginLogEntry(DateTimeOffset.Now, level, text);
        lock (_log)
        {
            _log.AddLast(entry);
            while (_log.Count > LogCapacity) _log.RemoveFirst();
        }
        _logFile.Writer.TryWrite(entry);
        if (Interlocked.CompareExchange(ref _logWriterStarted, 1, 0) == 0)
        {
            _ = Task.Run(WriteLogFileAsync);
        }
        Logged?.Invoke(this, entry);
    }

    private async Task WriteLogFileAsync()
    {
        var reader = _logFile.Reader;
        List<PluginLogEntry> batch = [with(capacity: 16)];
        while (await reader.WaitToReadAsync().ConfigureAwait(false))
        {
            batch.Clear();
            while (batch.Count < 256 && reader.TryRead(out var entry))
            {
                batch.Add(entry);
            }
            if (batch.Count == 0) continue;

            try
            {
                Directory.CreateDirectory(DataDirectory);
                var file = Path.Combine(DataDirectory, "log.txt");
                if (File.Exists(file) && new FileInfo(file).Length > LogFileLimit)
                {
                    File.Move(file, Path.Combine(DataDirectory, "log.1.txt"), overwrite: true);
                }
                await using var stream = new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, 4096, useAsync: true);
                await using var writer = new StreamWriter(stream, System.Text.Encoding.UTF8);
                foreach (var entry in batch)
                {
                    await writer.WriteLineAsync($"{entry.Time:yyyy-MM-dd HH:mm:ss.fff} {entry.Level.ToString().ToUpperInvariant(),-5} {entry.Text}").ConfigureAwait(false);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // The log file is a convenience; the in-memory log still has the line.
            }
        }
    }
}
