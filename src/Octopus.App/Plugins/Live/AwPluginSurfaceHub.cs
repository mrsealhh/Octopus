using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using AwAUI.UI;
using Octopus.Plugins.Runtime;

namespace Octopus.App.Plugins.Live;

/// <summary>Live surface target receiving <c>view.update</c>, <c>view.chrome</c>, <c>view.error</c>, and <c>view.saveState</c>.</summary>
public interface IAwPluginLiveSurfaceReceiver
{
    void OnTreeUpdated(JsonNode? tree);

    void OnChromeChanged(JsonObject change) { }

    void OnError(string message) { }

    void OnSaveState(JsonNode? state) { }
}

/// <summary>
/// Routes declarative plugin view updates (<c>view.update</c>, <c>view.chrome</c>, <c>view.error</c>, <c>view.saveState</c>)
/// to mounted AwAUI surfaces and supplies <see cref="IAwPluginUiEventSink"/> instances that dispatch control events
/// back into the live Jaunt <see cref="PluginHost"/>.
/// </summary>
public sealed class AwPluginSurfaceHub
{
    private readonly Func<PluginManager> _managerAccessor;
    private readonly Func<bool, string?, Task<string?>> _pickPathAsync;
    private readonly ConcurrentDictionary<(string PluginId, string InstanceId), IAwPluginLiveSurfaceReceiver> _surfaces = new();

    public AwPluginSurfaceHub(
        Func<PluginManager> managerAccessor,
        Func<bool, string?, Task<string?>>? pickPathAsync = null)
    {
        ArgumentNullException.ThrowIfNull(managerAccessor);
        _managerAccessor = managerAccessor;
        _pickPathAsync = pickPathAsync ?? (static (_, _) => Task.FromResult<string?>(null));
    }

    public int ActiveSurfaceCount => _surfaces.Count;

    public void Attach(string pluginId, string instanceId, IAwPluginLiveSurfaceReceiver receiver)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);
        ArgumentNullException.ThrowIfNull(receiver);
        _surfaces[(pluginId, instanceId)] = receiver;
    }

    public void Detach(string pluginId, string instanceId, IAwPluginLiveSurfaceReceiver receiver) =>
        _surfaces.TryRemove(new KeyValuePair<(string, string), IAwPluginLiveSurfaceReceiver>((pluginId, instanceId), receiver));

    public void DetachPlugin(string pluginId)
    {
        foreach (var key in _surfaces.Keys.Where(k => string.Equals(k.PluginId, pluginId, StringComparison.Ordinal)).ToList())
        {
            _surfaces.TryRemove(key, out _);
        }
    }

    public void PostTree(string pluginId, string instanceId, JsonNode? tree)
    {
        if (_surfaces.TryGetValue((pluginId, instanceId), out var receiver))
        {
            receiver.OnTreeUpdated(tree);
        }
    }

    public void PostChrome(string pluginId, string instanceId, JsonObject change)
    {
        if (_surfaces.TryGetValue((pluginId, instanceId), out var receiver))
        {
            receiver.OnChromeChanged(change);
        }
    }

    public void PostError(string pluginId, string instanceId, string message)
    {
        if (_surfaces.TryGetValue((pluginId, instanceId), out var receiver))
        {
            receiver.OnError(message);
        }
    }

    public void PostSaveState(string pluginId, string instanceId, JsonNode? state)
    {
        if (_surfaces.TryGetValue((pluginId, instanceId), out var receiver))
        {
            receiver.OnSaveState(state);
        }
    }

    public IAwPluginUiEventSink CreateEventSink(PluginHost host, string instanceId)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);
        return new AwPluginLiveEventSink(this, host, instanceId);
    }

    public async Task<string?> InvokeQuietlyAsync(
        PluginHost host,
        string handler,
        JsonArray args,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await host.InvokeAsync(handler, args, timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is PluginInvokeException or TimeoutException or OperationCanceledException)
        {
            host.Write(PluginLogLevel.Warn, $"{handler}: {e.Message}");
            return null;
        }
    }

    internal async Task ExecuteCommandQuietlyAsync(
        PluginHost? caller,
        string commandId,
        JsonArray args,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await _managerAccessor().ExecuteCommandAsync(commandId, args, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is PluginApiException or PluginInvokeException or TimeoutException or OperationCanceledException)
        {
            caller?.Write(PluginLogLevel.Warn, $"Command {commandId}: {e.Message}");
        }
    }

    internal Task<string?> PickPathAsync(bool folder, string? title) => _pickPathAsync(folder, title);

    private sealed class AwPluginLiveEventSink(AwPluginSurfaceHub hub, PluginHost host, string instanceId) : IAwPluginUiEventSink
    {
        public void Fire(string handlerId, JsonArray args)
        {
            var payload = AwPluginLiveHelpers.CreateArgs(
                JsonValue.Create(instanceId),
                JsonValue.Create(handlerId),
                args?.DeepClone() ?? new JsonArray());
            _ = hub.InvokeQuietlyAsync(host, "view.event", payload);
        }

        public void ExecuteCommand(string commandId, JsonArray args) =>
            _ = hub.ExecuteCommandQuietlyAsync(host, commandId, args?.DeepClone() as JsonArray ?? new JsonArray());

        public Task<string?> PickPathAsync(bool folder, string? title) => hub.PickPathAsync(folder, title);
    }
}

/// <summary>
/// Live reactive handle for one plugin declarative UI view/panel/popover/slot instance.
/// Automatically tracks <c>view.update</c> / <c>view.chrome</c> / <c>view.error</c> / <c>view.saveState</c>,
/// builds <see cref="AwPluginPanelHost"/> and <see cref="AwPluginUiRenderer"/> nodes, and closes cleanly on disposal.
/// </summary>
public sealed class AwPluginLiveSurface : IAwPluginLiveSurfaceReceiver, IAsyncDisposable
{
    private readonly AwPluginSurfaceHub _hub;
    private readonly bool _sendViewCloseOnDispose;
    private readonly string? _customDisposeHandler;
    private readonly Lock _gate = new();
    private JsonNode? _tree;
    private JsonNode? _savedState;
    private string _title;
    private string? _icon;
    private string? _badge;
    private bool _isDirty;
    private bool _isLoading;
    private string? _errorMessage;
    private bool _disposed;

    internal AwPluginLiveSurface(
        AwPluginSurfaceHub hub,
        PluginHost host,
        string viewId,
        string instanceId,
        string title,
        JsonNode? initialTree,
        bool canSave = false,
        bool sendViewCloseOnDispose = true,
        string? customDisposeHandler = null)
    {
        _hub = hub;
        Host = host;
        ViewId = viewId;
        InstanceId = instanceId;
        _title = title;
        _tree = initialTree?.DeepClone();
        CanSave = canSave;
        _sendViewCloseOnDispose = sendViewCloseOnDispose;
        _customDisposeHandler = customDisposeHandler;
        EventSink = hub.CreateEventSink(host, instanceId);
        _hub.Attach(host.Id, instanceId, this);
    }

    public PluginHost Host { get; }

    public string PluginId => Host.Id;

    public string ViewId { get; }

    public string InstanceId { get; }

    public IAwPluginUiEventSink EventSink { get; }

    public bool CanSave { get; }

    public JsonNode? Tree
    {
        get { lock (_gate) return _tree?.DeepClone(); }
    }

    public string Title
    {
        get { lock (_gate) return _title; }
    }

    public string? Icon
    {
        get { lock (_gate) return _icon; }
    }

    public string? Badge
    {
        get { lock (_gate) return _badge; }
    }

    public bool IsDirty
    {
        get { lock (_gate) return _isDirty; }
    }

    public bool IsLoading
    {
        get { lock (_gate) return _isLoading; }
    }

    public string? ErrorMessage
    {
        get { lock (_gate) return _errorMessage; }
    }

    public JsonNode? SavedState
    {
        get { lock (_gate) return _savedState?.DeepClone(); }
    }

    public event EventHandler? Updated;

    public void OnTreeUpdated(JsonNode? tree)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _tree = tree?.DeepClone();
            _isLoading = false;
            _errorMessage = null;
        }

        Updated?.Invoke(this, EventArgs.Empty);
    }

    public void OnChromeChanged(JsonObject change)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            if (change.ContainsKey("title") && AwPluginLiveHelpers.Str(change, "title") is { } title)
            {
                _title = title;
            }

            if (change.ContainsKey("icon"))
            {
                _icon = AwPluginLiveHelpers.NormalizeIconName(AwPluginLiveHelpers.Str(change, "icon"));
            }

            if (change.ContainsKey("badge"))
            {
                _badge = AwPluginLiveHelpers.Str(change, "badge");
            }

            if (change.ContainsKey("dirty") && AwPluginLiveHelpers.Bool(change, "dirty") is { } dirty)
            {
                _isDirty = dirty;
            }
        }

        Updated?.Invoke(this, EventArgs.Empty);
    }

    public void OnError(string message)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _isLoading = false;
            _errorMessage = message;
        }

        Updated?.Invoke(this, EventArgs.Empty);
    }

    public void OnSaveState(JsonNode? state)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _savedState = state?.DeepClone();
        }

        Updated?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Creates an <see cref="AwPluginPanelHost"/> bound to this live surface snapshot.</summary>
    public AwPluginPanelHost CreatePanelHost()
    {
        var host = new AwPluginPanelHost
        {
            PanelId = ViewId,
            Title = Title,
            Tree = Tree,
            EventSink = EventSink,
            IsLoading = IsLoading,
            ErrorMessage = ErrorMessage,
            OnRefresh = () => _ = RefreshAsync(),
        };
        return host;
    }

    /// <summary>Synchronizes an existing <see cref="AwPluginPanelHost"/> with this surface's latest state.</summary>
    public void ApplyToPanelHost(AwPluginPanelHost panelHost)
    {
        ArgumentNullException.ThrowIfNull(panelHost);
        panelHost.PanelId = ViewId;
        panelHost.Title = Title;
        panelHost.Tree = Tree;
        panelHost.EventSink = EventSink;
        panelHost.IsLoading = IsLoading;
        panelHost.ErrorMessage = ErrorMessage;
    }

    /// <summary>Renders the current declarative JSON tree directly with <see cref="AwPluginUiRenderer"/>.</summary>
    public Node RenderNode()
    {
        var renderer = new AwPluginUiRenderer(EventSink);
        return renderer.Render(Tree);
    }

    /// <summary>Invokes a handler id directly and awaits its completion in the plugin JS runtime.</summary>
    public async Task<JsonNode?> FireEventAsync(string handlerId, JsonArray? args = null, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var payload = AwPluginLiveHelpers.CreateArgs(
            JsonValue.Create(InstanceId),
            JsonValue.Create(handlerId),
            args?.DeepClone() ?? new JsonArray());
        var result = await Host.InvokeAsync("view.event", payload, cancellationToken: cancellationToken).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(result) ? null : JsonNode.Parse(result);
    }

    /// <summary>Re-renders the tree by calling <c>view.render</c> on the plugin.</summary>
    public async Task<JsonNode?> RefreshAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || Host.State != PluginHostState.Running)
        {
            return Tree;
        }

        var json = await _hub.InvokeQuietlyAsync(
            Host,
            "view.render",
            AwPluginLiveHelpers.CreateArgs(JsonValue.Create(InstanceId)),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(json))
        {
            var next = JsonNode.Parse(json);
            OnTreeUpdated(next);
            return next;
        }

        return Tree;
    }

    /// <summary>Notifies the plugin of visibility changes (<c>view.visibility</c>).</summary>
    public Task SetVisibleAsync(bool visible, CancellationToken cancellationToken = default)
    {
        if (_disposed || Host.State != PluginHostState.Running)
        {
            return Task.CompletedTask;
        }

        return _hub.InvokeQuietlyAsync(
            Host,
            "view.visibility",
            AwPluginLiveHelpers.CreateArgs(JsonValue.Create(InstanceId), JsonValue.Create(visible)),
            cancellationToken: cancellationToken);
    }

    /// <summary>Asks the plugin to persist its view state (<c>view.save</c>).</summary>
    public async Task<bool> SaveAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || Host.State != PluginHostState.Running || !CanSave)
        {
            return false;
        }

        var res = await _hub.InvokeQuietlyAsync(
            Host,
            "view.save",
            AwPluginLiveHelpers.CreateArgs(JsonValue.Create(InstanceId)),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return res is not null;
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _hub.Detach(PluginId, InstanceId, this);
        if (Host.State != PluginHostState.Running)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(_customDisposeHandler))
        {
            await _hub.InvokeQuietlyAsync(
                Host,
                _customDisposeHandler,
                AwPluginLiveHelpers.CreateArgs(JsonValue.Create(InstanceId)),
                TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        else if (_sendViewCloseOnDispose)
        {
            await _hub.InvokeQuietlyAsync(
                Host,
                "view.close",
                AwPluginLiveHelpers.CreateArgs(JsonValue.Create(InstanceId)),
                TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
    }
}
