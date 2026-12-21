using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.App.Activity;
using Octopus.App.Composition;
using Octopus.App.Dialogs;
using Octopus.App.Platform;
using Octopus.Plugins.Runtime;
using Octopus.Storage;

namespace Octopus.App.Plugins.Live;

/// <summary>
/// Implements <see cref="IPluginApiModule"/> for all AwAUI workbench host modules:
/// <c>ui</c>, <c>views</c>, <c>statusBar</c>, <c>indicators</c>, <c>panels</c>, <c>sidebar</c>,
/// <c>themes</c>, <c>overlays</c>, <c>textEditor</c>, <c>document</c>, <c>webview</c>,
/// <c>decorations</c>, <c>slots</c>, <c>context</c>, <c>sessions</c>, <c>clipboard</c>,
/// <c>notifications</c>, <c>workspace</c>, <c>settings</c>, <c>layout</c>, <c>shell</c>, and <c>app</c>.
/// </summary>
public sealed class AwPluginWorkbenchApiModule : IPluginApiModule, IDisposable
{
    public const int MaxTrackedToastsPerPlugin = 12;
    public const int MaxFileDecorationProvidersPerPlugin = 8;

    private readonly ISettingsStore _settings;
    private readonly IPluginProjectContext _projects;
    private readonly ISessionTelemetryService? _telemetry;
    private readonly AwPlatformServices? _platformServices;
    private readonly AwPluginSurfaceHub _surfaces;
    private readonly AwPluginStatusBarHost _statusBar;
    private readonly AwPluginPanelsHost _panels;
    private readonly AwPluginViewsHost _views;
    private readonly AwPluginSidebarHost _sidebar;
    private readonly AwPluginSlotsHost _slots;
    private readonly AwPluginThemesHost _themes;
    private readonly AwPluginOverlaysHost _overlays;
    private readonly AwPluginTextEditorHost _textEditors;
    private readonly AwPluginCustomEditorHost _customEditors;
    private readonly AwPluginWebviewBridge _webviews;
    private readonly AwPluginContextStore _context;

    private readonly Lock _toastGate = new();
    private readonly List<AwPluginToastRecord> _toasts = [];
    private readonly List<AwPluginNotificationRecord> _notifications = [];
    private readonly ConcurrentDictionary<(string PluginId, string InstanceId), AwPluginDialogRecord> _dialogs = new();
    private readonly ConcurrentDictionary<(string PluginId, string InstanceId), TaskCompletionSource<JsonNode?>> _dialogWaiters = new();
    private readonly ConcurrentDictionary<(string PluginId, string ProgressId), AwPluginProgressRecord> _progress = new();
    private readonly ConcurrentDictionary<(string PluginId, string ItemId), AwPluginItemDecoration> _itemDecorations = new();
    private readonly ConcurrentDictionary<(string PluginId, string Key), PluginHost> _fileDecorationProviders = new();
    private readonly ConcurrentDictionary<string, AwPluginFileDecoration> _fileDecorations = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<(string PluginId, string ProjectId), int> _projectBadges = new();
    private readonly ConcurrentDictionary<PluginHost, byte> _telemetryListeners = new();
    private readonly ConcurrentDictionary<PluginHost, byte> _layoutListeners = new();
    private readonly Lock _clipboardGate = new();
    private string _fallbackClipboard = string.Empty;
    private volatile JsonObject _appState = new();
    private volatile JsonObject? _activeWorkspaceItem;
    private bool _telemetryWired;
    private bool _disposed;

    public AwPluginWorkbenchApiModule(
        ISettingsStore settings,
        IPluginProjectContext projects,
        ISessionTelemetryService? telemetry,
        AwPlatformServices? platformServices,
        AwPluginSurfaceHub surfaces,
        AwPluginStatusBarHost statusBar,
        AwPluginPanelsHost panels,
        AwPluginViewsHost views,
        AwPluginSidebarHost sidebar,
        AwPluginSlotsHost slots,
        AwPluginThemesHost themes,
        AwPluginOverlaysHost overlays,
        AwPluginTextEditorHost textEditors,
        AwPluginCustomEditorHost customEditors,
        AwPluginWebviewBridge webviews,
        AwPluginContextStore context)
    {
        _settings = settings;
        _projects = projects;
        _telemetry = telemetry;
        _platformServices = platformServices;
        _surfaces = surfaces;
        _statusBar = statusBar;
        _panels = panels;
        _views = views;
        _sidebar = sidebar;
        _slots = slots;
        _themes = themes;
        _overlays = overlays;
        _textEditors = textEditors;
        _customEditors = customEditors;
        _webviews = webviews;
        _context = context;

        _appState = new JsonObject
        {
            ["focused"] = true,
            ["visible"] = true,
            ["idleSeconds"] = 0,
            ["appearance"] = _themes.CurrentThemeJson()["appearance"]?.DeepClone() ?? "light",
            ["language"] = AwPluginLiveHelpers.LanguageOf(_settings),
        };
    }

    public event EventHandler<AwPluginToastRecord>? ToastShown;

    public event EventHandler<AwPluginNotificationRecord>? NotificationShown;

    public event EventHandler<AwPluginDialogRecord>? DialogOpened;

    public event EventHandler? DecorationsChanged;

    public event Action? FileDecorationsChanged;

    public Func<string, bool>? ConfirmHandler { get; set; }

    public Func<string, string?>? PromptHandler { get; set; }

    public Func<IReadOnlyList<string>, string?>? PickHandler { get; set; }

    public Func<string, Task>? OpenUrlHandler { get; set; }

    public Func<string, int?, int?, Task<bool>>? OpenFileHandler { get; set; }

    public Func<string, Task<bool>>? CloseTabHandler { get; set; }

    public Func<JsonObject?>? ActiveSessionProvider { get; set; }

    public Func<JsonArray>? ListSessionsProvider { get; set; }

    public Func<string, string, Task<bool>>? AppendDraftHandler { get; set; }

    public Func<string, string, Task<bool>>? SendPromptHandler { get; set; }

    public Func<string, Task<bool>>? CancelSessionHandler { get; set; }

    public Func<JsonObject>? LayoutCurrentProvider { get; set; }

    public Func<string, Task<bool>>? ApplyLayoutPresetHandler { get; set; }

    public Func<bool, Task>? SetPrimarySidebarHandler { get; set; }

    public Func<JsonArray>? ListTerminalsProvider { get; set; }

    public Func<string, string, Task<bool>>? SendTerminalTextHandler { get; set; }

    public Func<string?, string?, Task<string?>>? CreateTerminalHandler { get; set; }

    public Func<JsonArray>? ListProjectsProvider { get; set; }

    public Func<JsonArray>? ListBotsProvider { get; set; }

    public Func<JsonArray>? ListMcpServersProvider { get; set; }

    public TimeSpan DialogTimeout { get; set; } = TimeSpan.FromMinutes(30);

    public IReadOnlyList<AwPluginToastRecord> Toasts
    {
        get { lock (_toastGate) return _toasts.ToArray(); }
    }

    public IReadOnlyList<AwPluginNotificationRecord> Notifications
    {
        get { lock (_toastGate) return _notifications.ToArray(); }
    }

    public IReadOnlyList<AwPluginDialogRecord> OpenDialogs => _dialogs.Values.ToArray();

    public IReadOnlyList<AwPluginProgressRecord> ActiveProgress => _progress.Values.ToArray();

    public IReadOnlyList<AwPluginItemDecoration> ItemDecorations => _itemDecorations.Values.ToArray();

    public bool HasFileDecorationProviders => !_fileDecorationProviders.IsEmpty;

    public IReadOnlyList<AwPluginFileDecoration> FileDecorations => _fileDecorations.Values.ToArray();

    public AwPluginFileDecoration? GetFileDecoration(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || _fileDecorations.IsEmpty)
        {
            return null;
        }

        return _fileDecorations.TryGetValue(NormalizeDecorationPath(path), out var decoration)
            ? decoration
            : null;
    }

    public void SetFileDecoration(
        string pluginId,
        string path,
        string? badge,
        string? color,
        string? tooltip,
        bool propagate = false)
    {
        if (string.IsNullOrWhiteSpace(pluginId) || string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var normalized = NormalizeDecorationPath(path);
        if (string.IsNullOrWhiteSpace(badge) && string.IsNullOrWhiteSpace(color) && string.IsNullOrWhiteSpace(tooltip))
        {
            if (_fileDecorations.TryRemove(normalized, out _))
            {
                RaiseFileDecorationsChanged();
            }

            return;
        }

        _fileDecorations[normalized] = new AwPluginFileDecoration(pluginId, normalized, badge, color, tooltip, propagate);
        RaiseFileDecorationsChanged();
    }

    /// <summary>Queries all registered plugin file decoration providers for <paramref name="directory"/> and updates the in-memory store.</summary>
    public async Task<IReadOnlyDictionary<string, AwPluginFileDecoration>> RefreshFileDecorationsAsync(
        string directory,
        CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<string, AwPluginFileDecoration>(StringComparer.OrdinalIgnoreCase);
        if (_fileDecorationProviders.IsEmpty || string.IsNullOrWhiteSpace(directory))
        {
            return result;
        }

        var changed = false;
        foreach (var (providerKey, plugin) in _fileDecorationProviders.ToArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var json = await _surfaces.InvokeQuietlyAsync(
                plugin,
                providerKey.Key,
                AwPluginLiveHelpers.CreateArgs(JsonValue.Create(directory)),
                TimeSpan.FromMilliseconds(1500),
                cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json))
            {
                continue;
            }

            try
            {
                if (JsonNode.Parse(json) is not JsonObject map)
                {
                    continue;
                }

                changed |= IngestFileDecorationMap(plugin.Id, directory, map, result);
            }
            catch (JsonException)
            {
            }
        }

        if (changed)
        {
            RaiseFileDecorationsChanged();
        }

        return result;
    }

    /// <summary>Closes an active plugin modal dialog and resolves its awaiting <c>ui.dialog.open</c> request.</summary>
    public bool CloseDialog(string pluginId, string instanceId, JsonNode? result = null)
    {
        var key = (pluginId, instanceId);
        var removed = _dialogs.TryRemove(key, out _);
        if (_dialogWaiters.TryRemove(key, out var waiter))
        {
            waiter.TrySetResult(result?.DeepClone());
            return true;
        }

        return removed;
    }

    public IReadOnlyDictionary<(string PluginId, string ProjectId), int> ProjectBadges =>
        new Dictionary<(string PluginId, string ProjectId), int>(_projectBadges);

    public string FallbackClipboardText
    {
        get { lock (_clipboardGate) return _fallbackClipboard; }
    }

    public void SetAppState(JsonObject state) => _appState = (JsonObject)state.DeepClone();

    public void SetActiveWorkspaceItem(JsonObject? item) => _activeWorkspaceItem = item?.DeepClone() as JsonObject;

    /// <summary>Creates an <see cref="AwPluginToastBody"/> component for a recorded plugin toast.</summary>
    public AwPluginToastBody CreateToastBody(AwPluginToastRecord toast, PluginHost? host = null, Action? onDismiss = null)
    {
        ArgumentNullException.ThrowIfNull(toast);
        var primaryAction = toast.Actions.FirstOrDefault();
        return new AwPluginToastBody
        {
            PluginId = toast.PluginId,
            Title = toast.Message,
            Tone = toast.Tone,
            ActionLabel = primaryAction?.Label,
            OnAction = primaryAction is not null
                ? () => InvokeToastAction(toast.PluginId, primaryAction, host)
                : null,
            OnDismiss = onDismiss ?? (() => DismissToast(toast.PluginId, toast.Id)),
        };
    }

    public void DismissToast(string pluginId, string toastId)
    {
        lock (_toastGate)
        {
            _toasts.RemoveAll(t =>
                string.Equals(t.PluginId, pluginId, StringComparison.Ordinal)
                && string.Equals(t.Id, toastId, StringComparison.Ordinal));
        }
    }

    public void Register(PluginApiRouter router)
    {
        // Declarative view & webview updates
        router.Notify("view.update", call => _surfaces.PostTree(call.Plugin.Id, call.RequiredString("instanceId"), AwPluginLiveHelpers.CloneProperty(call, "tree")));
        router.Notify("view.chrome", call =>
        {
            if (call.Args is JsonObject change)
            {
                _surfaces.PostChrome(call.Plugin.Id, call.RequiredString("instanceId"), (JsonObject)change.DeepClone());
            }
        });
        router.Notify("view.error", call => _surfaces.PostError(call.Plugin.Id, call.RequiredString("instanceId"), call.String("message") ?? string.Empty));
        router.Notify("view.saveState", call => _surfaces.PostSaveState(call.Plugin.Id, call.RequiredString("instanceId"), AwPluginLiveHelpers.CloneProperty(call, "state")));
        router.Notify("webview.postMessage", call => _webviews.PostMessageFromPlugin(call.Plugin.Id, call.RequiredString("instanceId"), AwPluginLiveHelpers.CloneProperty(call, "message")));

        // UI primitives (toasts, dialogs, pickers, progress)
        router.Notify("ui.toast", HandleToast);
        router.Request("ui.confirm", HandleConfirmAsync);
        router.Request("ui.prompt", HandlePromptAsync);
        router.Request("ui.pick", HandlePickAsync);
        router.Request("ui.pickFile", async (call, ct) =>
        {
            var picked = await _surfaces.PickPathAsync(folder: false, call.String("title")).ConfigureAwait(false);
            return picked is null ? PluginReply.Of((JsonNode?)null) : PluginReply.Of(picked);
        });
        router.Request("ui.pickFolder", async (call, ct) =>
        {
            var picked = await _surfaces.PickPathAsync(folder: true, call.String("title")).ConfigureAwait(false);
            return picked is null ? PluginReply.Of((JsonNode?)null) : PluginReply.Of(picked);
        });
        router.Request("ui.pickSaveLocation", async (call, ct) =>
        {
            var picked = await _surfaces.PickPathAsync(folder: false, call.String("title")).ConfigureAwait(false);
            return picked is null ? PluginReply.Of((JsonNode?)null) : PluginReply.Of(picked);
        });
        router.Request("ui.dialog.open", HandleDialogOpenAsync);
        router.Notify("ui.dialog.close", call =>
            CloseDialog(call.Plugin.Id, call.RequiredString("instanceId"), AwPluginLiveHelpers.CloneProperty(call, "result")));
        router.Notify("ui.progress.start", call =>
        {
            var id = call.RequiredString("id");
            _progress[(call.Plugin.Id, id)] = new AwPluginProgressRecord(
                call.Plugin.Id,
                id,
                call.String("title") ?? string.Empty,
                call.Bool("cancellable"),
                null,
                null);
        });
        router.Notify("ui.progress.report", call =>
        {
            var id = call.RequiredString("id");
            if (_progress.TryGetValue((call.Plugin.Id, id), out var existing))
            {
                _progress[(call.Plugin.Id, id)] = existing with
                {
                    Value = AwPluginLiveHelpers.Num(call.Args as JsonObject, "value"),
                    Message = call.String("message") ?? existing.Message,
                };
            }
        });
        router.Notify("ui.progress.end", call => _progress.TryRemove((call.Plugin.Id, call.RequiredString("id")), out _));

        // Clipboard, notifications, shell
        router.Request("clipboard.readText", ReadClipboardAsync);
        router.Request("clipboard.writeText", WriteClipboardAsync);
        router.Request("notifications.show", (call, _) =>
        {
            call.Plugin.Grants.Require("notifications");
            HandleNotification(call);
            return Task.FromResult(PluginReply.Empty);
        });
        router.Request("notifications.dismiss", (call, _) =>
        {
            call.Plugin.Grants.Require("notifications");
            var id = call.RequiredString("id");
            lock (_toastGate)
            {
                _notifications.RemoveAll(n =>
                    string.Equals(n.PluginId, call.Plugin.Id, StringComparison.Ordinal)
                    && string.Equals(n.Id, id, StringComparison.Ordinal));
            }

            return Task.FromResult(PluginReply.Empty);
        });
        router.Request("shell.open", async (call, ct) =>
        {
            var target = call.RequiredString("target");
            if (!Uri.TryCreate(target, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                throw PluginApiException.Invalid("shell.open accepts only http/https URLs.");
            }

            var allowedHosts = call.Plugin.Grants.Details("shell.open");
            if (!allowedHosts.Any(h => string.Equals(h, uri.Host, StringComparison.OrdinalIgnoreCase)))
            {
                throw PluginApiException.Denied("shell.open", canRequest: false, uri.Host);
            }

            if (OpenUrlHandler is { } openUrl)
            {
                await openUrl(uri.AbsoluteUri).ConfigureAwait(false);
                return PluginReply.Empty;
            }

            var platform = _platformServices ?? (AwAppHost.IsInitialized ? AwAppHost.TryGetExisting<AwPlatformServices>() : null);
            if (platform?.Launcher is { IsSupported: true } launcher)
            {
                await launcher.LaunchUriAsync(uri, ct).ConfigureAwait(false);
            }

            return PluginReply.Empty;
        });

        // Workspace & app snapshots
        router.Sync("app.state", _ => _appState.ToJsonString());
        router.Sync("workspace.activeItem", _ => _activeWorkspaceItem?.ToJsonString() ?? "null");
        router.Request("workspace.items", (call, _) =>
        {
            call.Plugin.Grants.Require("workspace");
            var arr = new JsonArray();
            var targetId = call.String("projectId") ?? _projects.Current?.Id;
            var project = targetId is null
                ? _projects.Current
                : _projects.All.FirstOrDefault(p => string.Equals(p.Id, targetId, StringComparison.Ordinal));
            if (project?.Items is not null)
            {
                foreach (var item in project.Items)
                {
                    arr.Add((JsonNode)new JsonObject
                    {
                        ["id"] = item.Id,
                        ["kind"] = item.Kind,
                        ["title"] = item.Title,
                        ["active"] = item.IsActive,
                        ["agentId"] = item.AgentId,
                    });
                }
            }

            return Task.FromResult(PluginReply.Of(arr));
        });
        router.Request("workspace.openView", async (call, ct) =>
        {
            call.Plugin.Grants.Require("workspace");
            var viewId = call.RequiredString("viewId");
            var surface = await _views.OpenViewAsync(viewId, AwPluginLiveHelpers.CloneProperty(call, "state"), call.String("title"), ct).ConfigureAwait(false);
            return PluginReply.Of(surface.InstanceId);
        });
        router.Request("workspace.openFile", async (call, _) =>
        {
            call.Plugin.Grants.Require("workspace");
            var path = call.RequiredString("path");
            var line = call.Long("line") is { } l ? (int?)l : null;
            var column = call.Long("column") is { } c ? (int?)c : null;
            if (OpenFileHandler is { } openFile)
            {
                var opened = await openFile(path, line, column).ConfigureAwait(false);
                return opened ? PluginReply.Of(path) : PluginReply.Of((JsonNode?)null);
            }

            return PluginReply.Of(path);
        });
        router.Request("workspace.activate", (call, _) =>
        {
            call.Plugin.Grants.Require("workspace");
            _projects.ActivateItem(call.RequiredString("itemId"));
            return Task.FromResult(PluginReply.Empty);
        });
        router.Request("workspace.close", async (call, _) =>
        {
            call.Plugin.Grants.Require("workspace");
            var itemId = call.RequiredString("itemId");
            if (CloseTabHandler is { } closeTab)
            {
                var closed = await closeTab(itemId).ConfigureAwait(false);
                return PluginReply.Of(closed);
            }

            return PluginReply.Empty;
        });
        router.Sync("settings.get", call =>
        {
            call.Plugin.Grants.Require("settings");
            var key = call.RequiredString("key");
            var value = key switch
            {
                "appearance.theme" => JsonValue.Create(_settings.Current.Appearance.Theme),
                "appearance.language" => JsonValue.Create(AwPluginLiveHelpers.LanguageOf(_settings)),
                "appearance.density" => JsonValue.Create(_settings.Current.Appearance.Density),
                _ => null,
            };
            return value?.ToJsonString() ?? "null";
        });
        router.Sync("layout.current", _ => GetCurrentLayoutJson().ToJsonString());
        router.Request("layout.applyPreset", async (call, _) =>
        {
            var presetId = call.RequiredString("presetId");
            if (ApplyLayoutPresetHandler is { } applyPreset)
            {
                var applied = await applyPreset(presetId).ConfigureAwait(false);
                if (!applied)
                {
                    throw new PluginApiException("NotFound", $"Layout preset \"{presetId}\" was not found.");
                }

                return LayoutCurrentProvider is { } provider
                    ? PluginReply.Of(provider())
                    : PluginReply.Of(new JsonObject { ["presetId"] = presetId, ["applied"] = true });
            }

            return PluginReply.Of(new JsonObject { ["presetId"] = presetId });
        });
        router.Request("layout.setPrimarySidebarExpanded", async (call, _) =>
        {
            var expanded = call.Bool("expanded", true);
            if (SetPrimarySidebarHandler is { } setSidebar)
            {
                await setSidebar(expanded).ConfigureAwait(false);
                if (LayoutCurrentProvider is { } provider)
                {
                    return PluginReply.Of(provider());
                }
            }

            return PluginReply.Of(new JsonObject { ["expanded"] = expanded });
        });

        // Terminals, projects, bots, and MCP servers
        router.Request("terminals.list", (call, _) =>
        {
            call.Plugin.Grants.Require("terminal.read");
            return Task.FromResult(PluginReply.Of(ListTerminalsProvider?.Invoke() ?? new JsonArray()));
        });
        router.Request("terminals.sendText", async (call, _) =>
        {
            call.Plugin.Grants.Require("terminal.write");
            var itemId = call.RequiredString("itemId");
            var rawText = call.Text.Length > 0 ? call.Text : call.String("text") ?? string.Empty;
            var text = call.Bool("enter") ? rawText + "\r" : rawText;
            var sent = SendTerminalTextHandler is not null && await SendTerminalTextHandler(itemId, text).ConfigureAwait(false);
            return PluginReply.Of(sent);
        });
        router.Request("terminals.create", async (call, _) =>
        {
            call.Plugin.Grants.Require("terminal.create");
            var cwd = call.String("cwd");
            var title = call.String("title") ?? call.String("name");
            var createdId = CreateTerminalHandler is not null
                ? await CreateTerminalHandler(cwd, title).ConfigureAwait(false)
                : null;
            if (string.IsNullOrWhiteSpace(createdId))
            {
                return PluginReply.Of((JsonNode?)null);
            }

            return PluginReply.Of(new JsonObject
            {
                ["id"] = createdId,
                ["itemId"] = createdId,
                ["title"] = title ?? createdId,
                ["cwd"] = cwd,
            });
        });
        router.Request("projects.list", (call, _) =>
        {
            call.Plugin.Grants.Require("projects");
            if (ListProjectsProvider is { } provider)
            {
                return Task.FromResult(PluginReply.Of(provider()));
            }

            var currentId = _projects.Current?.Id;
            var arr = new JsonArray();
            foreach (var project in _projects.All)
            {
                arr.Add((JsonNode)new JsonObject
                {
                    ["id"] = project.Id,
                    ["name"] = project.Name,
                    ["path"] = project.Path,
                    ["current"] = string.Equals(project.Id, currentId, StringComparison.Ordinal),
                });
            }

            return Task.FromResult(PluginReply.Of(arr));
        });
        router.Request("bots.list", (call, _) =>
        {
            call.Plugin.Grants.Require("bots");
            return Task.FromResult(PluginReply.Of(ListBotsProvider?.Invoke() ?? new JsonArray()));
        });
        router.Request("mcp.servers.list", (call, _) =>
        {
            if (!call.Plugin.Grants.Has("mcp.servers") && !call.Plugin.Grants.Has("mcp.tools"))
            {
                call.Plugin.Grants.Require("mcp.tools");
            }

            return Task.FromResult(PluginReply.Of(ListMcpServersProvider?.Invoke() ?? new JsonArray()));
        });

        // Status bar & indicators
        router.Notify("statusBar.create", call => _statusBar.CreateStatusBarItem(call.Plugin, call.RequiredString("id")));
        router.Notify("statusBar.update", call =>
        {
            if (AwPluginLiveHelpers.CloneProperty(call, "state") is JsonObject state)
            {
                _statusBar.UpdateStatusBarItem(call.Plugin, call.RequiredString("id"), state);
            }
        });
        router.Notify("statusBar.remove", call => _statusBar.RemoveStatusBarItem(call.Plugin, call.RequiredString("id")));

        router.Notify("indicators.create", call => _statusBar.CreateIndicator(call.Plugin, call.RequiredString("id")));
        router.Notify("indicators.update", call =>
        {
            if (AwPluginLiveHelpers.CloneProperty(call, "state") is JsonObject state)
            {
                _statusBar.UpdateIndicator(call.Plugin, call.RequiredString("id"), state);
            }
        });
        router.Notify("indicators.remove", call => _statusBar.RemoveIndicator(call.Plugin, call.RequiredString("id")));

        // Panels & sidebar
        router.Notify("panels.badge", call =>
            _panels.SetBadge(call.Plugin, call.RequiredString("panelId"), call.String("text"), call.String("color"), call.String("tooltip")));
        router.Request("panels.open", (call, _) =>
        {
            var panelId = call.RequiredString("panelId");
            if (!_panels.RequestOpen(panelId))
            {
                throw new PluginApiException("NotFound", $"Panel \"{panelId}\" is not registered by an enabled plugin.");
            }

            return Task.FromResult(PluginReply.Empty);
        });
        router.Notify("sidebar.refresh", call => _sidebar.NotifySectionRefresh(call.RequiredString("sectionId")));

        // Themes & visual overlays
        router.Sync("theme.current", _ => _themes.CurrentThemeJson().ToJsonString());
        router.Notify("theme.register", call =>
        {
            if (!call.Plugin.Grants.Has("theme"))
            {
                call.Plugin.Write(PluginLogLevel.Warn, "theme.register needs the \"theme\" permission.");
                return;
            }

            _themes.Register(call.Plugin.Id, call.RequiredString("id"), AwPluginLiveHelpers.CloneProperty(call, "definition"), call.String("label"));
        });
        router.Notify("theme.unregister", call => _themes.Unregister(call.Plugin.Id, call.RequiredString("id")));
        router.Notify("theme.override", call =>
        {
            if (!call.Plugin.Grants.Has("theme"))
            {
                call.Plugin.Write(PluginLogLevel.Warn, "theme.setOverrides needs the \"theme\" permission.");
                return;
            }

            _themes.SetOverride(call.Plugin.Id, call.RequiredString("key"), AwPluginLiveHelpers.CloneProperty(call, "definition"));
        });
        router.Notify("theme.override.remove", call => _themes.RemoveOverride(call.Plugin.Id, call.RequiredString("key")));

        router.Notify("overlays.set", call =>
        {
            if (!call.Plugin.Grants.Has("theme"))
            {
                call.Plugin.Write(PluginLogLevel.Warn, "overlays.register needs the \"theme\" permission.");
                return;
            }

            var id = call.RequiredString("id");
            if (!_overlays.Set(call.Plugin.Id, id, AwPluginLiveHelpers.CloneProperty(call, "spec")))
            {
                call.Plugin.Write(PluginLogLevel.Warn, $"overlays.register(\"{id}\"): invalid spec or per-plugin overlay limit exceeded.");
            }
        });
        router.Notify("overlays.remove", call => _overlays.Remove(call.Plugin.Id, call.RequiredString("id")));

        // Built-in code editor & custom editor documents
        router.Sync("textEditor.active", call => _textEditors.ReadActiveSync(call.Plugin));
        router.Request("textEditor.list", (call, _) => Task.FromResult(PluginReply.Of(_textEditors.ListEditors(call.Plugin))));
        router.Request("textEditor.getText", (call, _) => Task.FromResult(PluginReply.Of(_textEditors.GetText(call.Plugin, call.RequiredString("editorId")))));
        router.Request("textEditor.getLines", (call, _) => Task.FromResult(PluginReply.Of(
            _textEditors.GetLines(
                call.Plugin,
                call.RequiredString("editorId"),
                (int)(call.Long("startLine") ?? 0),
                (int)(call.Long("endLine") ?? 0)))));
        router.Request("textEditor.revealLine", (call, _) =>
        {
            var col = call.Long("column") is { } c ? (int?)c : null;
            _textEditors.RevealLine(call.Plugin, call.RequiredString("editorId"), (int)(call.Long("line") ?? 1), col);
            return Task.FromResult(PluginReply.Empty);
        });
        router.Request("textEditor.setSelections", (call, _) =>
        {
            _textEditors.SetSelections(call.Plugin, call.RequiredString("editorId"), call["selections"] as JsonArray);
            return Task.FromResult(PluginReply.Empty);
        });
        router.Request("textEditor.applyEdits", (call, _) =>
        {
            var expectedVersion = call.Long("expectedVersion") is { } v ? (int?)v : null;
            var result = _textEditors.ApplyEdits(call.Plugin, call.RequiredString("editorId"), call["edits"] as JsonArray, expectedVersion);
            return Task.FromResult(PluginReply.Of(result));
        });
        router.Request("textEditor.runAction", (call, _) => Task.FromResult(PluginReply.Of(false)));
        router.Notify("textEditor.decorationType.create", call =>
            _textEditors.CreateDecorationType(call.Plugin, call.RequiredString("id"), call["options"] as JsonObject));
        router.Notify("textEditor.decorationType.dispose", call =>
            _textEditors.DisposeDecorationType(call.Plugin, call.RequiredString("id")));
        router.Notify("textEditor.decorations.set", call =>
            _textEditors.SetDecorations(call.Plugin, call.RequiredString("editorId"), call.RequiredString("typeId"), call["entries"] as JsonArray));
        router.Notify("textEditor.decorations.clear", call =>
            _textEditors.ClearDecorations(call.Plugin, call.String("editorId")));
        router.Notify("textEditor.viewZone.set", call =>
        {
            var height = AwPluginLiveHelpers.Num(call.Args as JsonObject, "heightInLines");
            _textEditors.SetViewZone(
                call.Plugin,
                call.RequiredString("editorId"),
                call.RequiredString("zoneId"),
                call.RequiredString("instanceId"),
                (int)(call.Long("afterLine") ?? 0),
                height,
                AwPluginLiveHelpers.CloneProperty(call, "tree"));
        });
        router.Notify("textEditor.viewZone.remove", call =>
            _textEditors.RemoveViewZone(call.Plugin, call.RequiredString("editorId"), call.RequiredString("zoneId")));
        router.Notify("textEditor.willSave.register", call =>
            _textEditors.RegisterWillSave(call.Plugin, call.RequiredString("id"), call.RequiredString("key")));
        router.Notify("textEditor.willSave.unregister", call =>
            _textEditors.UnregisterWillSave(call.Plugin, call.RequiredString("id")));

        router.Request("document.readText", async (call, ct) =>
        {
            var text = await _customEditors.ReadTextAsync(call.Plugin, call.RequiredString("instanceId"), ct).ConfigureAwait(false);
            return text.Length > 0 ? PluginReply.OfText(text) : PluginReply.Of(string.Empty);
        });
        router.Request("document.readBytes", async (call, ct) =>
        {
            var offset = call.Long("offset");
            var length = call.Long("length") is { } l ? (int?)Math.Min(l, int.MaxValue) : null;
            var b64 = await _customEditors.ReadBytesBase64Async(call.Plugin, call.RequiredString("instanceId"), offset, length, ct).ConfigureAwait(false);
            return b64.Length > 0 ? PluginReply.OfText(b64) : PluginReply.Of(string.Empty);
        });
        router.Request("document.writeText", async (call, ct) =>
        {
            await _customEditors.WriteTextAsync(call.Plugin, call.RequiredString("instanceId"), call.Text, ct).ConfigureAwait(false);
            return PluginReply.Empty;
        });
        router.Request("document.writeBytes", async (call, ct) =>
        {
            await _customEditors.WriteBytesBase64Async(call.Plugin, call.RequiredString("instanceId"), call.Text, ct).ConfigureAwait(false);
            return PluginReply.Empty;
        });

        // Slots, decorations, context keys, and live session telemetry
        router.Notify("slots.register", call => _slots.Register(call.Plugin, call.RequiredString("id")));
        router.Notify("slots.unregister", call => _slots.Unregister(call.Plugin, call.RequiredString("id")));
        router.Notify("slots.refresh", call => _slots.Refresh(call.Plugin, call.String("id")));

        router.Notify("decorations.files.register", HandleRegisterFileDecorationProvider);
        router.Notify("decorations.files.unregister", HandleUnregisterFileDecorationProvider);
        router.Notify("decorations.files.refresh", HandleRefreshFileDecorations);
        router.Notify("decorations.item", call =>
        {
            var itemId = call.RequiredString("itemId");
            if (call["decoration"] is JsonObject dec)
            {
                _itemDecorations[(call.Plugin.Id, itemId)] = new AwPluginItemDecoration(
                    call.Plugin.Id,
                    itemId,
                    AwPluginLiveHelpers.Str(dec, "badge"),
                    AwPluginLiveHelpers.Str(dec, "color"),
                    AwPluginLiveHelpers.Str(dec, "tooltip"));
            }
            else
            {
                _itemDecorations.TryRemove((call.Plugin.Id, itemId), out _);
            }

            DecorationsChanged?.Invoke(this, EventArgs.Empty);
        });
        router.Notify("decorations.project", call =>
        {
            var projectId = call.RequiredString("projectId");
            if (call.Long("count") is { } count && count > 0)
            {
                _projectBadges[(call.Plugin.Id, projectId)] = (int)Math.Min(count, 999);
            }
            else
            {
                _projectBadges.TryRemove((call.Plugin.Id, projectId), out _);
            }

            DecorationsChanged?.Invoke(this, EventArgs.Empty);
        });

        router.Sync("context.get", call => _context.Get(call.RequiredString("key"))?.ToJsonString() ?? "null");
        router.Notify("context.set", call => _context.SetPluginKey(call.Plugin, call.RequiredString("key"), AwPluginLiveHelpers.CloneProperty(call, "value")));

        router.Sync("sessions.activeTelemetry", _ => _telemetry?.Active?.ToJson().ToJsonString() ?? "null");
        router.Sync("sessions.active", call =>
        {
            call.Plugin.Grants.Require("agents.sessions.read");
            return ActiveSessionProvider?.Invoke()?.ToJsonString() ?? "null";
        });
        router.Request("sessions.list", (call, _) =>
        {
            call.Plugin.Grants.Require("agents.sessions.read");
            return Task.FromResult(PluginReply.Of(ListSessionsProvider?.Invoke() ?? new JsonArray()));
        });
        router.Request("sessions.appendDraft", async (call, _) =>
        {
            call.Plugin.Grants.Require("agents.sessions.draft");
            var itemId = call.String("itemId") ?? string.Empty;
            var text = call.String("text") ?? string.Empty;
            var appended = AppendDraftHandler is { } handler
                ? await handler(itemId, text).ConfigureAwait(false)
                : true;
            return PluginReply.Of(new JsonObject { ["appended"] = appended });
        });
        router.Request("sessions.sendPrompt", async (call, _) =>
        {
            call.Plugin.Grants.Require("agents.sessions.control");
            var itemId = call.RequiredString("itemId");
            var prompt = call.RequiredString("prompt");
            if (SendPromptHandler is { } sendPrompt)
            {
                var delivered = await sendPrompt(itemId, prompt).ConfigureAwait(false);
                if (!delivered)
                {
                    throw new PluginApiException("NotFound", $"Agent session \"{itemId}\" is not active or could not accept the prompt.");
                }

                return PluginReply.Of(true);
            }

            return PluginReply.Of(false);
        });
        router.Request("sessions.cancel", async (call, _) =>
        {
            call.Plugin.Grants.Require("agents.sessions.control");
            var itemId = call.RequiredString("itemId");
            var cancelled = CancelSessionHandler is not null && await CancelSessionHandler(itemId).ConfigureAwait(false);
            return PluginReply.Of(cancelled);
        });
    }

    public void Subscribed(PluginHost plugin, PluginSubscription subscription)
    {
        if (subscription.Event == "sessions.telemetry")
        {
            _telemetryListeners[plugin] = 0;
            WireTelemetry();
        }
        else if (subscription.Event == "layout.changed")
        {
            _layoutListeners[plugin] = 0;
        }

        _context.Subscribed(plugin, subscription);
        _textEditors.Subscribed(plugin, subscription);
    }

    public void Unsubscribed(PluginHost plugin, PluginSubscription subscription)
    {
        if (subscription.Event == "sessions.telemetry")
        {
            _telemetryListeners.TryRemove(plugin, out _);
        }
        else if (subscription.Event == "layout.changed")
        {
            _layoutListeners.TryRemove(plugin, out _);
        }

        _context.Unsubscribed(plugin, subscription);
        _textEditors.Unsubscribed(plugin, subscription);
    }

    public void Reset(PluginHost plugin)
    {
        _telemetryListeners.TryRemove(plugin, out _);
        _layoutListeners.TryRemove(plugin, out _);
        _surfaces.DetachPlugin(plugin.Id);
        _statusBar.RemoveAll(plugin);
        _panels.RemoveBadgesFor(plugin);
        _views.RemovePluginViews(plugin.Id);
        _slots.RemoveAll(plugin);
        _themes.Forget(plugin.Id);
        _overlays.RemoveAll(plugin.Id);
        _textEditors.Reset(plugin);
        _customEditors.RemoveAll(plugin);
        _webviews.RemoveAll(plugin.Id);
        _context.RemoveAll(plugin);

        foreach (var key in _dialogs.Keys.Where(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal)).ToList())
        {
            CloseDialog(key.PluginId, key.InstanceId, result: null);
        }

        foreach (var key in _dialogWaiters.Keys.Where(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal)).ToList())
        {
            if (_dialogWaiters.TryRemove(key, out var waiter))
            {
                waiter.TrySetResult(null);
            }
        }

        foreach (var key in _progress.Keys.Where(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal)).ToList())
        {
            _progress.TryRemove(key, out _);
        }

        var fileDecChanged = false;
        foreach (var key in _fileDecorationProviders.Keys.Where(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal)).ToList())
        {
            fileDecChanged |= _fileDecorationProviders.TryRemove(key, out _);
        }

        foreach (var pair in _fileDecorations.Where(kv => string.Equals(kv.Value.PluginId, plugin.Id, StringComparison.Ordinal)).ToList())
        {
            fileDecChanged |= _fileDecorations.TryRemove(pair.Key, out _);
        }

        var decChanged = fileDecChanged;
        foreach (var key in _itemDecorations.Keys.Where(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal)).ToList())
        {
            decChanged |= _itemDecorations.TryRemove(key, out _);
        }

        foreach (var key in _projectBadges.Keys.Where(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal)).ToList())
        {
            decChanged |= _projectBadges.TryRemove(key, out _);
        }

        if (fileDecChanged)
        {
            FileDecorationsChanged?.Invoke();
        }

        if (decChanged)
        {
            DecorationsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_telemetryWired && _telemetry is not null)
        {
            _telemetry.Changed -= OnTelemetryChanged;
            _telemetryWired = false;
        }

        _telemetryListeners.Clear();
        _layoutListeners.Clear();
        foreach (var key in _dialogWaiters.Keys.ToList())
        {
            if (_dialogWaiters.TryRemove(key, out var waiter))
            {
                waiter.TrySetResult(null);
            }
        }
    }

    private JsonObject GetCurrentLayoutJson() =>
        LayoutCurrentProvider?.Invoke() ?? new JsonObject
        {
            ["showActivityBar"] = true,
            ["showRightPanel"] = true,
            ["showStatusBar"] = true,
        };

    private async Task<PluginReply> HandleConfirmAsync(PluginCall call, CancellationToken cancellationToken)
    {
        var title = call.String("title") ?? call.String("message") ?? string.Empty;
        var message = call.String("description")
            ?? call.String("detail")
            ?? call.String("message")
            ?? title;
        if (ConfirmHandler is { } handler)
        {
            return PluginReply.Of(handler(message));
        }

        if (ResolveDialogCoordinator() is { } dialogs)
        {
            var confirmLabel = call.String("confirmLabel") ?? call.String("confirmText") ?? "OK";
            var isDanger = call.Bool("danger") || call.Bool("isDanger");
            var accepted = await dialogs.ConfirmAsync(title, message, confirmLabel, isDanger, cancellationToken).ConfigureAwait(false);
            return PluginReply.Of(accepted);
        }

        return PluginReply.Of(false);
    }

    private async Task<PluginReply> HandlePromptAsync(PluginCall call, CancellationToken cancellationToken)
    {
        var title = call.String("title") ?? call.String("prompt") ?? string.Empty;
        if (PromptHandler is { } handler)
        {
            var value = handler(title);
            return value is null ? PluginReply.Of((JsonNode?)null) : PluginReply.Of(value);
        }

        if (ResolveDialogCoordinator() is { } dialogs)
        {
            var request = new AwNameInputDialogRequest(
                Title: title,
                Placeholder: call.String("placeholder") ?? string.Empty,
                InitialValue: call.String("value") ?? string.Empty,
                ConfirmLabel: call.String("confirmLabel"));
            var result = await dialogs.PromptNameAsync(request, cancellationToken).ConfigureAwait(false);
            return result is null ? PluginReply.Of((JsonNode?)null) : PluginReply.Of(result);
        }

        return PluginReply.Of((JsonNode?)null);
    }

    private async Task<PluginReply> HandlePickAsync(PluginCall call, CancellationToken cancellationToken)
    {
        var ids = new List<string>();
        var choices = new List<AwChoiceOption>();
        if (call["items"] is JsonArray arr)
        {
            foreach (var entry in arr)
            {
                if (entry is JsonObject obj && AwPluginLiveHelpers.Str(obj, "id") is { Length: > 0 } id)
                {
                    ids.Add(id);
                    choices.Add(new AwChoiceOption(
                        Id: id,
                        Label: AwPluginLiveHelpers.Str(obj, "label") ?? id,
                        Description: AwPluginLiveHelpers.Str(obj, "description")));
                }
            }
        }

        if (PickHandler is { } handler)
        {
            var chosen = handler(ids);
            return chosen is null ? PluginReply.Of((JsonNode?)null) : PluginReply.Of(chosen);
        }

        if (choices.Count > 0 && ResolveDialogCoordinator() is { } dialogs)
        {
            var title = call.String("title") ?? call.Plugin.Manifest.Name;
            var message = call.String("placeholder") ?? call.String("description") ?? string.Empty;
            var chosen = await dialogs.AskChoiceAsync(title, message, choices, cancellationToken).ConfigureAwait(false);
            return chosen is null ? PluginReply.Of((JsonNode?)null) : PluginReply.Of(chosen);
        }

        return PluginReply.Of((JsonNode?)null);
    }

    private async Task<PluginReply> HandleDialogOpenAsync(PluginCall call, CancellationToken cancellationToken)
    {
        var pluginId = call.Plugin.Id;
        var instanceId = call.RequiredString("instanceId");
        var key = (pluginId, instanceId);
        var record = new AwPluginDialogRecord(
            pluginId,
            instanceId,
            call.String("title") ?? call.Plugin.Manifest.Name,
            call.String("size") ?? "md",
            AwPluginLiveHelpers.CloneProperty(call, "tree"),
            _surfaces.CreateEventSink(call.Plugin, instanceId));
        _dialogs[key] = record;

        var dialogOpened = DialogOpened;
        if (dialogOpened is null)
        {
            return PluginReply.Of((JsonNode?)null);
        }

        var waiter = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_dialogWaiters.TryRemove(key, out var previousWaiter))
        {
            previousWaiter.TrySetResult(null);
        }

        _dialogWaiters[key] = waiter;
        dialogOpened.Invoke(this, record);

        using var reg = cancellationToken.Register(() => CloseDialog(pluginId, instanceId, result: null));
        if (DialogTimeout > TimeSpan.Zero && DialogTimeout != Timeout.InfiniteTimeSpan)
        {
            using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var delayTask = Task.Delay(DialogTimeout, delayCts.Token);
            var completed = await Task.WhenAny(waiter.Task, delayTask).ConfigureAwait(false);
            if (!ReferenceEquals(completed, waiter.Task))
            {
                CloseDialog(pluginId, instanceId, result: null);
                return PluginReply.Of((JsonNode?)null);
            }

            await delayCts.CancelAsync().ConfigureAwait(false);
        }

        var result = await waiter.Task.ConfigureAwait(false);
        return PluginReply.Of(result);
    }

    private void HandleRegisterFileDecorationProvider(PluginCall call)
    {
        var key = call.String("key") ?? call.String("id");
        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        var existingCount = _fileDecorationProviders.Keys.Count(k => string.Equals(k.PluginId, call.Plugin.Id, StringComparison.Ordinal));
        if (existingCount >= MaxFileDecorationProvidersPerPlugin && !_fileDecorationProviders.ContainsKey((call.Plugin.Id, key)))
        {
            call.Plugin.Write(PluginLogLevel.Warn, $"File decoration provider limit ({MaxFileDecorationProvidersPerPlugin}) reached.");
            return;
        }

        _fileDecorationProviders[(call.Plugin.Id, key)] = call.Plugin;
        if (call["entries"] is JsonObject entries)
        {
            IngestFileDecorationMap(call.Plugin.Id, call.String("directory") ?? _projects.Current?.Path ?? string.Empty, entries, target: null);
        }

        RaiseFileDecorationsChanged();
    }

    private void HandleUnregisterFileDecorationProvider(PluginCall call)
    {
        var key = call.String("key") ?? call.String("id");
        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        if (_fileDecorationProviders.TryRemove((call.Plugin.Id, key), out _))
        {
            var hasMore = _fileDecorationProviders.Keys.Any(k => string.Equals(k.PluginId, call.Plugin.Id, StringComparison.Ordinal));
            if (!hasMore)
            {
                foreach (var pair in _fileDecorations.Where(kv => string.Equals(kv.Value.PluginId, call.Plugin.Id, StringComparison.Ordinal)).ToList())
                {
                    _fileDecorations.TryRemove(pair.Key, out _);
                }
            }

            RaiseFileDecorationsChanged();
        }
    }

    private void HandleRefreshFileDecorations(PluginCall call)
    {
        var directory = call.String("directory");
        if (call["entries"] is JsonObject entries)
        {
            IngestFileDecorationMap(call.Plugin.Id, directory ?? _projects.Current?.Path ?? string.Empty, entries, target: null);
        }
        else if (call.String("path") is { Length: > 0 } singlePath)
        {
            if (call["decoration"] is JsonObject dec)
            {
                SetFileDecoration(
                    call.Plugin.Id,
                    singlePath,
                    AwPluginLiveHelpers.Str(dec, "badge"),
                    AwPluginLiveHelpers.Str(dec, "color"),
                    AwPluginLiveHelpers.Str(dec, "tooltip"),
                    AwPluginLiveHelpers.Bool(dec, "propagate") ?? false);
                return;
            }

            _fileDecorations.TryRemove(NormalizeDecorationPath(singlePath), out _);
        }

        var refreshDir = !string.IsNullOrWhiteSpace(directory) ? directory : _projects.Current?.Path;
        if (!string.IsNullOrWhiteSpace(refreshDir) && !_fileDecorationProviders.IsEmpty)
        {
            _ = RefreshFileDecorationsAsync(refreshDir);
        }

        RaiseFileDecorationsChanged();
    }

    private bool IngestFileDecorationMap(
        string pluginId,
        string baseDirectory,
        JsonObject map,
        Dictionary<string, AwPluginFileDecoration>? target)
    {
        var changed = false;
        foreach (var (rawKey, rawValue) in map)
        {
            if (string.IsNullOrWhiteSpace(rawKey))
            {
                continue;
            }

            var resolved = ResolveDecorationPath(baseDirectory, rawKey);
            if (rawValue is not JsonObject obj)
            {
                changed |= _fileDecorations.TryRemove(resolved, out _);
                continue;
            }

            var badge = TrimTo(AwPluginLiveHelpers.Str(obj, "badge"), 4);
            var color = TrimTo(AwPluginLiveHelpers.Str(obj, "color"), 32);
            var tooltip = TrimTo(AwPluginLiveHelpers.Str(obj, "tooltip"), 256);
            var propagate = AwPluginLiveHelpers.Bool(obj, "propagate") ?? false;
            if (badge is null && color is null && tooltip is null)
            {
                changed |= _fileDecorations.TryRemove(resolved, out _);
                continue;
            }

            var record = new AwPluginFileDecoration(pluginId, resolved, badge, color, tooltip, propagate);
            _fileDecorations[resolved] = record;
            target?[resolved] = record;

            changed = true;
        }

        return changed;
    }

    private void RaiseFileDecorationsChanged()
    {
        FileDecorationsChanged?.Invoke();
        DecorationsChanged?.Invoke(this, EventArgs.Empty);
    }

    private static AwDialogCoordinator? ResolveDialogCoordinator() =>
        AwAppHost.IsInitialized ? AwAppHost.TryGetExisting<AwDialogCoordinator>() : null;

    private static string ResolveDecorationPath(string baseDirectory, string key)
    {
        var trimmed = key.Trim();
        if (Path.IsPathRooted(trimmed) || string.IsNullOrWhiteSpace(baseDirectory))
        {
            return NormalizeDecorationPath(trimmed);
        }

        return NormalizeDecorationPath(Path.Combine(baseDirectory, trimmed.Replace('/', Path.DirectorySeparatorChar)));
    }

    private static string NormalizeDecorationPath(string path) =>
        Path.TrimEndingDirectorySeparator(path.Trim()).Replace('\\', '/');

    private static string? TrimTo(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
    }

    private void WireTelemetry()
    {
        if (_telemetryWired || _telemetry is null)
        {
            return;
        }

        _telemetryWired = true;
        _telemetry.Changed += OnTelemetryChanged;
    }

    private void OnTelemetryChanged(object? sender, SessionTelemetrySnapshot? snapshot)
    {
        var payload = snapshot?.ToJson();
        foreach (var target in _telemetryListeners.Keys)
        {
            if (target.State == PluginHostState.Running)
            {
                target.Emit("sessions.telemetry", payload?.DeepClone());
            }
        }
    }

    private async Task<PluginReply> ReadClipboardAsync(PluginCall call, CancellationToken cancellationToken)
    {
        call.Plugin.Grants.Require("clipboard.read");
        if (_platformServices?.Clipboard.IsSupported == true)
        {
            var text = await _platformServices.Clipboard.GetTextAsync(cancellationToken).ConfigureAwait(false);
            return text is null ? PluginReply.Of((JsonNode?)null) : PluginReply.Of(text);
        }

        lock (_clipboardGate)
        {
            return PluginReply.Of(_fallbackClipboard);
        }
    }

    private async Task<PluginReply> WriteClipboardAsync(PluginCall call, CancellationToken cancellationToken)
    {
        call.Plugin.Grants.Require("clipboard.write");
        var text = call.Text.Length > 0 ? call.Text : call.String("text") ?? string.Empty;
        lock (_clipboardGate)
        {
            _fallbackClipboard = text;
        }

        if (_platformServices?.Clipboard.IsSupported == true)
        {
            await _platformServices.Clipboard.SetTextAsync(text, cancellationToken).ConfigureAwait(false);
        }

        return PluginReply.Empty;
    }

    private void HandleToast(PluginCall call)
    {
        var message = call.String("message") ?? string.Empty;
        var tone = AwPluginLiveHelpers.ParseToastTone(call.String("kind"));
        var persistent = call.Bool("persistent");
        var duration = AwPluginLiveHelpers.Num(call.Args as JsonObject, "durationMs");
        var id = call.String("id") ?? $"toast:{Guid.NewGuid():N}";
        var actions = new List<AwPluginToastAction>();
        if (call["actions"] is JsonArray rawActions)
        {
            foreach (var entry in rawActions)
            {
                if (entry is JsonObject obj && AwPluginLiveHelpers.Str(obj, "label") is { Length: > 0 } label)
                {
                    actions.Add(new AwPluginToastAction(
                        label,
                        AwPluginLiveHelpers.Str(obj, "command"),
                        AwPluginLiveHelpers.Str(obj, "handler")));
                }
            }
        }

        var record = new AwPluginToastRecord(
            id,
            call.Plugin.Id,
            message,
            tone,
            persistent,
            duration,
            actions,
            DateTimeOffset.UtcNow);

        lock (_toastGate)
        {
            _toasts.RemoveAll(t =>
                string.Equals(t.PluginId, record.PluginId, StringComparison.Ordinal)
                && string.Equals(t.Id, record.Id, StringComparison.Ordinal));
            _toasts.Add(record);
            while (_toasts.Count(t => string.Equals(t.PluginId, record.PluginId, StringComparison.Ordinal)) > MaxTrackedToastsPerPlugin)
            {
                var idx = _toasts.FindIndex(t => string.Equals(t.PluginId, record.PluginId, StringComparison.Ordinal));
                if (idx < 0)
                {
                    break;
                }

                _toasts.RemoveAt(idx);
            }
        }

        ToastShown?.Invoke(this, record);
    }

    private void HandleNotification(PluginCall call)
    {
        var id = call.String("id") ?? $"notif:{Guid.NewGuid():N}";
        var record = new AwPluginNotificationRecord(
            id,
            call.Plugin.Id,
            call.String("title") ?? call.Plugin.Manifest.Name,
            call.String("body") ?? string.Empty,
            AwPluginLiveHelpers.ParseToastTone(call.String("kind")),
            AwPluginLiveHelpers.Num(call.Args as JsonObject, "duration"),
            call.String("handler"),
            DateTimeOffset.UtcNow);

        lock (_toastGate)
        {
            _notifications.RemoveAll(n =>
                string.Equals(n.PluginId, record.PluginId, StringComparison.Ordinal)
                && string.Equals(n.Id, record.Id, StringComparison.Ordinal));
            _notifications.Add(record);
        }

        NotificationShown?.Invoke(this, record);
    }

    private void InvokeToastAction(string pluginId, AwPluginToastAction action, PluginHost? host)
    {
        if (!string.IsNullOrWhiteSpace(action.CommandId))
        {
            _ = _surfaces.ExecuteCommandQuietlyAsync(host, action.CommandId, new JsonArray());
        }
        else if (!string.IsNullOrWhiteSpace(action.HandlerId) && host is not null)
        {
            _ = _surfaces.InvokeQuietlyAsync(host, action.HandlerId, new JsonArray());
        }
        else
        {
            _ = pluginId;
        }
    }
}
