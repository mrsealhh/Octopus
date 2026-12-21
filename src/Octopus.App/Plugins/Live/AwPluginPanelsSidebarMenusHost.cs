using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Octopus.App.Explorer;
using Octopus.Core.Plugins;
using Octopus.Plugins.Runtime;
using Octopus.Storage;

namespace Octopus.App.Plugins.Live;

/// <summary>
/// Tracks plugin-contributed right panels (<c>contributes.panels</c>), synchronizes <see cref="AwExplorerPanelState"/>,
/// handles <c>panels.badge</c> / <c>panels.open</c>, and opens live <see cref="AwPluginLiveSurface"/> instances
/// wired to <see cref="AwPluginPanelHost"/> and <see cref="AwPluginWebviewBridge"/>.
/// </summary>
public sealed class AwPluginPanelsHost : IDisposable
{
    private readonly PluginManager _manager;
    private readonly AwPluginSurfaceHub _surfaces;
    private readonly AwPluginWebviewBridge _webviews;
    private readonly AwPluginContextStore _context;
    private readonly ISettingsStore _settings;
    private readonly IPluginProjectContext _projects;
    private readonly AwExplorerPanelState? _explorerState;
    private readonly ConcurrentDictionary<string, (string? Text, string? Color, string? Tooltip)> _badges = new(StringComparer.Ordinal);
    private volatile IReadOnlyList<AwPluginPanelDescriptor> _items = [];
    private bool _disposed;

    public AwPluginPanelsHost(
        PluginManager manager,
        AwPluginSurfaceHub surfaces,
        AwPluginWebviewBridge webviews,
        AwPluginContextStore context,
        ISettingsStore settings,
        IPluginProjectContext projects,
        AwExplorerPanelState? explorerState = null)
    {
        _manager = manager;
        _surfaces = surfaces;
        _webviews = webviews;
        _context = context;
        _settings = settings;
        _projects = projects;
        _explorerState = explorerState;

        _manager.HostChanged += OnHostsChanged;
        _manager.RegistrationsChanged += OnHostsChanged;
        Rebuild();
    }

    public IReadOnlyList<AwPluginPanelDescriptor> Items => _items;

    public event EventHandler? Changed;

    public event EventHandler<string>? OpenRequested;

    public AwPluginPanelDescriptor? Find(string panelId) =>
        _items.FirstOrDefault(i => string.Equals(i.Id, panelId, StringComparison.Ordinal));

    public IReadOnlyList<AwPluginPanelDescriptor> GetVisiblePanels(bool hasProject) =>
        _items.Where(p =>
                (p.Contribution.Scope != PanelScope.Project || hasProject)
                && _context.EvaluateWhen(p.Contribution.When))
            .ToArray();

    public void SetBadge(PluginHost plugin, string panelId, string? text, string? color, string? tooltip)
    {
        if (!plugin.Manifest.Contributes.Panels.Any(p => string.Equals(p.Id, panelId, StringComparison.Ordinal)))
        {
            return;
        }

        var trimmed = string.IsNullOrWhiteSpace(text) ? null : (text.Length > 16 ? text[..15] + "…" : text);
        if (_badges.TryGetValue(panelId, out var current) && current == (trimmed, color, tooltip))
        {
            return;
        }

        _badges[panelId] = (trimmed, color, tooltip);
        Rebuild();
    }

    public void RemoveBadgesFor(PluginHost plugin)
    {
        var removed = false;
        foreach (var panel in plugin.Manifest.Contributes.Panels)
        {
            removed |= _badges.TryRemove(panel.Id, out _);
        }

        if (removed)
        {
            Rebuild();
        }
    }

    public bool RequestOpen(string panelId)
    {
        if (Find(panelId) is null)
        {
            return false;
        }

        _explorerState?.SelectPluginPanel(panelId);
        OpenRequested?.Invoke(this, panelId);
        return true;
    }

    /// <summary>Activates the owning plugin and opens a live declarative panel surface (<c>view.open</c>).</summary>
    public async Task<AwPluginLiveSurface> OpenPanelAsync(
        string panelId,
        JsonNode? initialState = null,
        CancellationToken cancellationToken = default)
    {
        var descriptor = Find(panelId)
            ?? throw new PluginApiException("NotFound", $"Panel \"{panelId}\" is not contributed by an enabled plugin.");
        var plugin = await _manager.EnsureActiveAsync(descriptor.PluginId, waitForActivation: true, cancellationToken).ConfigureAwait(false)
            ?? throw new PluginApiException("Unavailable", $"Plugin \"{descriptor.PluginId}\" is not running: {descriptor.Host.LastError}");

        await WaitForProviderAsync(plugin, "panel", panelId, cancellationToken).ConfigureAwait(false);

        var instanceId = $"panel:{panelId}";
        var contextObj = BuildViewOpenContext(instanceId, initialState, descriptor.Contribution.Renderer == ViewRendererKind.Webview);
        var json = await plugin.InvokeAsync(
            "view.open",
            AwPluginLiveHelpers.CreateArgs(
                JsonValue.Create("panel"),
                JsonValue.Create(panelId),
                contextObj),
            TimeSpan.FromSeconds(10),
            cancellationToken).ConfigureAwait(false);

        var parsed = string.IsNullOrWhiteSpace(json) ? null : JsonNode.Parse(json) as JsonObject;
        var tree = parsed?["tree"];
        var canSave = AwPluginLiveHelpers.Bool(parsed, "canSave") ?? false;
        return new AwPluginLiveSurface(_surfaces, plugin, panelId, instanceId, descriptor.DisplayTitle, tree, canSave);
    }

    /// <summary>Opens a webview-backed plugin panel and attaches an <see cref="AwPluginWebviewSession"/>.</summary>
    public async Task<AwPluginWebviewSession> OpenWebviewPanelAsync(
        string panelId,
        JsonNode? initialState = null,
        CancellationToken cancellationToken = default)
    {
        var descriptor = Find(panelId)
            ?? throw new PluginApiException("NotFound", $"Panel \"{panelId}\" is not contributed by an enabled plugin.");
        var plugin = await _manager.EnsureActiveAsync(descriptor.PluginId, waitForActivation: true, cancellationToken).ConfigureAwait(false)
            ?? throw new PluginApiException("Unavailable", $"Plugin \"{descriptor.PluginId}\" is not running: {descriptor.Host.LastError}");

        await WaitForProviderAsync(plugin, "panel", panelId, cancellationToken).ConfigureAwait(false);

        var instanceId = $"panel:{panelId}";
        var session = _webviews.CreateSession(plugin, panelId, instanceId, descriptor.Contribution.Entry);
        var contextObj = BuildViewOpenContext(instanceId, initialState, includeWebview: true, session.BaseUrl);
        await plugin.InvokeAsync(
            "view.open",
            AwPluginLiveHelpers.CreateArgs(
                JsonValue.Create("panel"),
                JsonValue.Create(panelId),
                contextObj),
            TimeSpan.FromSeconds(10),
            cancellationToken).ConfigureAwait(false);
        return session;
    }

    public void Rebuild()
    {
        var lang = AwPluginLiveHelpers.LanguageOf(_settings);
        var list = _manager.Hosts
            .Where(static h => h.State is not (PluginHostState.Failed or PluginHostState.Stopped))
            .SelectMany(h => h.Manifest.Contributes.Panels.Select(p =>
            {
                _badges.TryGetValue(p.Id, out var badge);
                return new AwPluginPanelDescriptor(
                    h,
                    p,
                    AwPluginLiveHelpers.PanelTitleOf(p, lang),
                    AwPluginLiveHelpers.NormalizeIconName(p.Icon),
                    badge.Text,
                    badge.Color,
                    badge.Tooltip);
            }))
            .OrderBy(static i => i.Contribution.Order)
            .ThenBy(static i => i.PluginId, StringComparer.Ordinal)
            .ThenBy(static i => i.Id, StringComparer.Ordinal)
            .ToArray();

        _items = list;
        SyncExplorerState(list);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _manager.HostChanged -= OnHostsChanged;
        _manager.RegistrationsChanged -= OnHostsChanged;
    }

    private void OnHostsChanged(object? sender, PluginHost host) => Rebuild();

    private void SyncExplorerState(IReadOnlyList<AwPluginPanelDescriptor> panels)
    {
        if (_explorerState is null)
        {
            return;
        }

        _explorerState.PluginPanels.Clear();
        foreach (var panel in panels)
        {
            _explorerState.PluginPanels.Add(new AwPluginPanelTabDescriptor(
                Id: panel.Id,
                Title: panel.DisplayTitle,
                IconName: panel.NormalizedIcon,
                PluginId: panel.PluginId));
        }
    }

    private JsonObject BuildViewOpenContext(
        string instanceId,
        JsonNode? state,
        bool includeWebview,
        string? webviewBaseUrl = null)
    {
        var currentProject = _projects.Current;
        var ctx = new JsonObject
        {
            ["instanceId"] = instanceId,
            ["visible"] = true,
            ["state"] = state?.DeepClone(),
            ["project"] = currentProject is null
                ? null
                : new JsonObject
                {
                    ["id"] = currentProject.Id,
                    ["name"] = currentProject.Name,
                    ["path"] = currentProject.Path,
                },
            ["size"] = new JsonObject
            {
                ["class"] = "regular",
                ["width"] = 480,
                ["height"] = 640,
            },
        };

        if (includeWebview)
        {
            ctx["webview"] = new JsonObject
            {
                ["supported"] = true,
                ["baseUrl"] = webviewBaseUrl ?? "https://plugin.local",
            };
        }

        return ctx;
    }

    internal static async Task WaitForProviderAsync(
        PluginHost plugin,
        string kind,
        string id,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 25 && !plugin.Providers.Contains((kind, id)); attempt++)
        {
            await Task.Delay(10, cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>
/// Tracks plugin-contributed views (<c>contributes.views</c>, such as <c>octopus.agent-usage.history</c>)
/// and handles <see cref="PluginManager.ViewOpener"/> (<c>&lt;viewId&gt;.open</c> commands).
/// </summary>
public sealed class AwPluginViewsHost : IDisposable
{
    private readonly PluginManager _manager;
    private readonly AwPluginSurfaceHub _surfaces;
    private readonly AwPluginWebviewBridge _webviews;
    private readonly ISettingsStore _settings;
    private readonly IPluginProjectContext _projects;
    private readonly ConcurrentDictionary<string, AwPluginLiveSurface> _openViews = new(StringComparer.Ordinal);
    private volatile IReadOnlyList<AwPluginViewDescriptor> _views = [];
    private int _nextInstance;
    private bool _disposed;

    public AwPluginViewsHost(
        PluginManager manager,
        AwPluginSurfaceHub surfaces,
        AwPluginWebviewBridge webviews,
        ISettingsStore settings,
        IPluginProjectContext projects)
    {
        _manager = manager;
        _surfaces = surfaces;
        _webviews = webviews;
        _settings = settings;
        _projects = projects;

        _manager.HostChanged += OnHostsChanged;
        _manager.RegistrationsChanged += OnHostsChanged;
        _manager.ViewOpener = HandleViewOpenCommandAsync;
        Rebuild();
    }

    public IReadOnlyList<AwPluginViewDescriptor> Views => _views;

    public IReadOnlyCollection<AwPluginLiveSurface> OpenViews => _openViews.Values.ToArray();

    public event EventHandler? Changed;

    public event EventHandler<AwPluginLiveSurface>? ViewOpened;

    public AwPluginViewDescriptor? Find(string viewId) =>
        _views.FirstOrDefault(v => string.Equals(v.Id, viewId, StringComparison.Ordinal));

    public async Task<AwPluginLiveSurface> OpenViewAsync(
        string viewId,
        JsonNode? initialState = null,
        string? titleOverride = null,
        CancellationToken cancellationToken = default)
    {
        var descriptor = Find(viewId)
            ?? throw new PluginApiException("NotFound", $"View \"{viewId}\" is not contributed by an enabled plugin.");
        var plugin = await _manager.EnsureActiveAsync(descriptor.PluginId, waitForActivation: true, cancellationToken).ConfigureAwait(false)
            ?? throw new PluginApiException("Unavailable", $"Plugin \"{descriptor.PluginId}\" is not running: {descriptor.Host.LastError}");

        await AwPluginPanelsHost.WaitForProviderAsync(plugin, "view", viewId, cancellationToken).ConfigureAwait(false);

        if (descriptor.Contribution.Singleton != ViewSingleton.None
            && _openViews.TryGetValue(viewId, out var existing))
        {
            return existing;
        }

        var seq = Interlocked.Increment(ref _nextInstance);
        var instanceId = $"view:{viewId}:{seq}";
        var currentProject = _projects.Current;
        var ctx = new JsonObject
        {
            ["instanceId"] = instanceId,
            ["visible"] = true,
            ["state"] = initialState?.DeepClone(),
            ["project"] = currentProject is null
                ? null
                : new JsonObject
                {
                    ["id"] = currentProject.Id,
                    ["name"] = currentProject.Name,
                    ["path"] = currentProject.Path,
                },
            ["size"] = new JsonObject
            {
                ["class"] = "regular",
                ["width"] = 800,
                ["height"] = 600,
            },
        };

        if (descriptor.Contribution.Renderer == ViewRendererKind.Webview)
        {
            var webSession = _webviews.CreateSession(plugin, viewId, instanceId, descriptor.Contribution.Entry);
            ctx["webview"] = new JsonObject
            {
                ["supported"] = true,
                ["baseUrl"] = webSession.BaseUrl,
            };
        }

        var json = await plugin.InvokeAsync(
            "view.open",
            AwPluginLiveHelpers.CreateArgs(
                JsonValue.Create("view"),
                JsonValue.Create(viewId),
                ctx),
            TimeSpan.FromSeconds(10),
            cancellationToken).ConfigureAwait(false);

        var parsed = string.IsNullOrWhiteSpace(json) ? null : JsonNode.Parse(json) as JsonObject;
        var tree = parsed?["tree"];
        var canSave = AwPluginLiveHelpers.Bool(parsed, "canSave") ?? false;
        var surface = new AwPluginLiveSurface(
            _surfaces,
            plugin,
            viewId,
            instanceId,
            titleOverride ?? descriptor.DisplayTitle,
            tree,
            canSave);
        _openViews[viewId] = surface;
        ViewOpened?.Invoke(this, surface);
        return surface;
    }

    public void RemovePluginViews(string pluginId)
    {
        foreach (var (viewId, surface) in _openViews)
        {
            if (string.Equals(surface.PluginId, pluginId, StringComparison.Ordinal))
            {
                _openViews.TryRemove(viewId, out _);
            }
        }
    }

    public void Rebuild()
    {
        var lang = AwPluginLiveHelpers.LanguageOf(_settings);
        _views = _manager.Hosts
            .Where(static h => h.State is not (PluginHostState.Failed or PluginHostState.Stopped))
            .SelectMany(h => h.Manifest.Contributes.Views.Select(v => new AwPluginViewDescriptor(
                h,
                v,
                AwPluginLiveHelpers.ViewTitleOf(v, lang),
                AwPluginLiveHelpers.NormalizeIconName(v.Icon))))
            .OrderBy(static v => v.PluginId, StringComparer.Ordinal)
            .ThenBy(static v => v.Id, StringComparer.Ordinal)
            .ToArray();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _manager.HostChanged -= OnHostsChanged;
        _manager.RegistrationsChanged -= OnHostsChanged;
    }

    private void OnHostsChanged(object? sender, PluginHost host) => Rebuild();

    private async Task HandleViewOpenCommandAsync(PluginHost host, ViewContribution view, JsonArray args)
    {
        var options = args.Count > 0 ? args[0] as JsonObject : null;
        var state = options?["state"];
        var title = AwPluginLiveHelpers.Str(options, "title");
        _ = await OpenViewAsync(view.Id, state, title).ConfigureAwait(false);
    }
}

/// <summary>
/// Tracks plugin-contributed sidebar sections, sidebar layouts, and layout presets (<c>octopus.sidebar</c>).
/// </summary>
public sealed class AwPluginSidebarHost : IDisposable
{
    public const int MaxSectionsPerPlugin = 3;

    private readonly PluginManager _manager;
    private readonly AwPluginSurfaceHub _surfaces;
    private readonly ISettingsStore _settings;
    private readonly IPluginProjectContext _projects;
    private volatile IReadOnlyList<AwPluginSidebarSectionDescriptor> _sections = [];
    private volatile IReadOnlyList<AwPluginSidebarLayoutDescriptor> _layouts = [];
    private volatile IReadOnlyList<AwPluginLayoutPresetDescriptor> _presets = [];
    private bool _disposed;

    public AwPluginSidebarHost(
        PluginManager manager,
        AwPluginSurfaceHub surfaces,
        ISettingsStore settings,
        IPluginProjectContext projects)
    {
        _manager = manager;
        _surfaces = surfaces;
        _settings = settings;
        _projects = projects;
        _manager.HostChanged += OnHostsChanged;
        _manager.RegistrationsChanged += OnHostsChanged;
        Rebuild();
    }

    public IReadOnlyList<AwPluginSidebarSectionDescriptor> Sections => _sections;

    public IReadOnlyList<AwPluginSidebarLayoutDescriptor> Layouts => _layouts;

    public IReadOnlyList<AwPluginLayoutPresetDescriptor> LayoutPresets => _presets;

    public event EventHandler? Changed;

    public event EventHandler<string>? SectionRefreshRequested;

    public AwPluginSidebarSectionDescriptor? FindSection(string sectionId) =>
        _sections.FirstOrDefault(s => string.Equals(s.Id, sectionId, StringComparison.Ordinal));

    public AwPluginSidebarLayoutDescriptor? FindLayout(string layoutId) =>
        _layouts.FirstOrDefault(l => string.Equals(l.Id, layoutId, StringComparison.Ordinal));

    public void NotifySectionRefresh(string sectionId) =>
        SectionRefreshRequested?.Invoke(this, sectionId);

    /// <summary>Opens a declarative sidebar layout or sidebar section surface via <c>view.open</c>.</summary>
    public async Task<AwPluginLiveSurface> OpenSurfaceAsync(
        string providerKind,
        string providerId,
        CancellationToken cancellationToken = default)
    {
        PluginHost? ownerHost;
        string title;
        if (string.Equals(providerKind, "sidebarLayout", StringComparison.Ordinal))
        {
            var layout = FindLayout(providerId)
                ?? throw new PluginApiException("NotFound", $"Sidebar layout \"{providerId}\" was not found.");
            ownerHost = layout.Host;
            title = layout.DisplayTitle;
        }
        else if (string.Equals(providerKind, "sidebarSection", StringComparison.Ordinal))
        {
            var section = FindSection(providerId)
                ?? throw new PluginApiException("NotFound", $"Sidebar section \"{providerId}\" was not found.");
            ownerHost = section.Host;
            title = section.DisplayTitle;
        }
        else
        {
            throw PluginApiException.Invalid($"Unsupported sidebar provider kind \"{providerKind}\".");
        }

        var plugin = await _manager.EnsureActiveAsync(ownerHost.Id, waitForActivation: true, cancellationToken).ConfigureAwait(false)
            ?? throw new PluginApiException("Unavailable", $"Plugin \"{ownerHost.Id}\" is not running.");
        await AwPluginPanelsHost.WaitForProviderAsync(plugin, providerKind, providerId, cancellationToken).ConfigureAwait(false);

        var instanceId = $"{providerKind}:{providerId}";
        var currentProject = _projects.Current;
        var ctx = new JsonObject
        {
            ["instanceId"] = instanceId,
            ["visible"] = true,
            ["project"] = currentProject is null
                ? null
                : new JsonObject
                {
                    ["id"] = currentProject.Id,
                    ["name"] = currentProject.Name,
                    ["path"] = currentProject.Path,
                },
        };
        var json = await plugin.InvokeAsync(
            "view.open",
            AwPluginLiveHelpers.CreateArgs(
                JsonValue.Create(providerKind),
                JsonValue.Create(providerId),
                ctx),
            TimeSpan.FromSeconds(10),
            cancellationToken).ConfigureAwait(false);
        var parsed = string.IsNullOrWhiteSpace(json) ? null : JsonNode.Parse(json) as JsonObject;
        return new AwPluginLiveSurface(_surfaces, plugin, providerId, instanceId, title, parsed?["tree"]);
    }

    /// <summary>Queries tree/list items from a <c>sidebar.registerSection</c> provider (<c>sidebar.items:&lt;id&gt;</c>).</summary>
    public async Task<JsonArray> GetSectionItemsAsync(string sectionId, CancellationToken cancellationToken = default)
    {
        var section = FindSection(sectionId)
            ?? throw new PluginApiException("NotFound", $"Sidebar section \"{sectionId}\" was not found.");
        var plugin = await _manager.EnsureActiveAsync(section.PluginId, waitForActivation: true, cancellationToken).ConfigureAwait(false)
            ?? throw new PluginApiException("Unavailable", $"Plugin \"{section.PluginId}\" is not running.");
        var currentProject = _projects.Current;
        JsonNode? projectArg = currentProject is null
            ? null
            : new JsonObject
            {
                ["id"] = currentProject.Id,
                ["name"] = currentProject.Name,
                ["path"] = currentProject.Path,
            };
        var json = await plugin.InvokeAsync(
            $"sidebar.items:{sectionId}",
            AwPluginLiveHelpers.CreateArgs(projectArg),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return !string.IsNullOrWhiteSpace(json) && JsonNode.Parse(json) is JsonArray arr ? arr : new JsonArray();
    }

    /// <summary>Activates an item in a sidebar section (<c>sidebar.activate:&lt;id&gt;</c>).</summary>
    public async Task ActivateSectionItemAsync(string sectionId, string itemId, CancellationToken cancellationToken = default)
    {
        var section = FindSection(sectionId)
            ?? throw new PluginApiException("NotFound", $"Sidebar section \"{sectionId}\" was not found.");
        var plugin = await _manager.EnsureActiveAsync(section.PluginId, waitForActivation: true, cancellationToken).ConfigureAwait(false)
            ?? throw new PluginApiException("Unavailable", $"Plugin \"{section.PluginId}\" is not running.");
        await plugin.InvokeAsync(
            $"sidebar.activate:{sectionId}",
            AwPluginLiveHelpers.CreateArgs(JsonValue.Create(itemId)),
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public void Rebuild()
    {
        var lang = AwPluginLiveHelpers.LanguageOf(_settings);
        var activeHosts = _manager.Hosts
            .Where(static h => h.State is not (PluginHostState.Failed or PluginHostState.Stopped))
            .ToArray();

        _sections = activeHosts
            .SelectMany(h => h.Manifest.Contributes.SidebarSections
                .Take(MaxSectionsPerPlugin)
                .Select(s => new AwPluginSidebarSectionDescriptor(
                    h,
                    s,
                    s.Localized.Pick(lang, "title") ?? s.Title ?? s.Id,
                    AwPluginLiveHelpers.NormalizeIconName(s.Icon))))
            .OrderBy(static i => i.PluginId, StringComparer.Ordinal)
            .ThenBy(static i => i.Id, StringComparer.Ordinal)
            .ToArray();

        _layouts = activeHosts
            .SelectMany(h => h.Manifest.Contributes.SidebarLayouts
                .Select(l => new AwPluginSidebarLayoutDescriptor(
                    h,
                    l,
                    l.Localized.Pick(lang, "title") ?? l.Title,
                    l.Localized.Pick(lang, "description") ?? l.Description,
                    AwPluginLiveHelpers.NormalizeIconName(l.Icon))))
            .OrderBy(static i => i.PluginId, StringComparer.Ordinal)
            .ThenBy(static i => i.Id, StringComparer.Ordinal)
            .ToArray();

        _presets = activeHosts
            .SelectMany(h => h.Manifest.Contributes.LayoutPresets
                .Select(p => new AwPluginLayoutPresetDescriptor(
                    h,
                    p,
                    p.Localized.Pick(lang, "title") ?? p.Title,
                    p.Localized.Pick(lang, "description") ?? p.Description)))
            .OrderBy(static i => i.PluginId, StringComparer.Ordinal)
            .ThenBy(static i => i.Id, StringComparer.Ordinal)
            .ToArray();

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _manager.HostChanged -= OnHostsChanged;
        _manager.RegistrationsChanged -= OnHostsChanged;
    }

    private void OnHostsChanged(object? sender, PluginHost host) => Rebuild();
}

/// <summary>
/// Tracks plugin-contributed menu entries (<c>contributes.menus</c>), evaluates <c>when</c> clauses,
/// and dispatches menu executions to <see cref="PluginManager.ExecuteCommandAsync"/>.
/// </summary>
public sealed class AwPluginMenusHost : IDisposable
{
    public const string SidebarProjectContext = "sidebar/project/context";
    public const string SidebarItemContext = "sidebar/item/context";
    public const string EditorContext = "editor/context";

    private readonly PluginManager _manager;
    private readonly AwPluginContextStore _context;
    private readonly ISettingsStore _settings;
    private volatile IReadOnlyList<AwPluginMenuEntry> _entries = [];
    private bool _disposed;

    public AwPluginMenusHost(
        PluginManager manager,
        AwPluginContextStore context,
        ISettingsStore settings)
    {
        _manager = manager;
        _context = context;
        _settings = settings;
        _manager.HostChanged += OnHostsChanged;
        _manager.RegistrationsChanged += OnHostsChanged;
        Rebuild();
    }

    public IReadOnlyList<AwPluginMenuEntry> All => _entries;

    public event EventHandler? Changed;

    public IReadOnlyList<AwPluginMenuEntry> GetEntries(string location, bool evaluateWhen = true) =>
        _entries.Where(e =>
                string.Equals(e.Location, location, StringComparison.Ordinal)
                && (!evaluateWhen || _context.EvaluateWhen(e.Contribution.When)))
            .ToArray();

    public Task<JsonNode?> ExecuteAsync(
        AwPluginMenuEntry entry,
        JsonObject? contextPayload = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var args = new JsonArray();
        if (contextPayload is not null)
        {
            args.Add(contextPayload.DeepClone());
        }

        return _manager.ExecuteCommandAsync(entry.CommandId, args, cancellationToken);
    }

    public void Rebuild()
    {
        var lang = AwPluginLiveHelpers.LanguageOf(_settings);
        var list = new List<AwPluginMenuEntry>();
        foreach (var host in _manager.Hosts)
        {
            if (host.State is PluginHostState.Failed or PluginHostState.Stopped)
            {
                continue;
            }

            var commands = host.Manifest.Contributes.Commands.ToDictionary(static c => c.Id, StringComparer.Ordinal);
            var views = host.Manifest.Contributes.Views.ToDictionary(static v => v.Id, StringComparer.Ordinal);
            var pluginName = AwPluginLiveHelpers.PluginNameOf(host, lang);

            foreach (var (location, menuList) in host.Manifest.Contributes.Menus)
            {
                foreach (var menu in menuList)
                {
                    string title;
                    string? icon = null;
                    if (commands.TryGetValue(menu.Command, out var cmd))
                    {
                        title = cmd.Localized.Pick(lang, "title") ?? cmd.Title;
                        icon = cmd.Icon;
                    }
                    else if (views.TryGetValue(menu.Command, out var view))
                    {
                        title = AwPluginLiveHelpers.ViewTitleOf(view, lang);
                        icon = view.Icon;
                    }
                    else
                    {
                        title = menu.Command;
                    }

                    list.Add(new AwPluginMenuEntry(
                        host,
                        location,
                        menu,
                        menu.Command,
                        title,
                        AwPluginLiveHelpers.NormalizeIconName(icon),
                        menu.Group,
                        menu.Order,
                        pluginName));
                }
            }
        }

        list.Sort(static (a, b) =>
        {
            var loc = string.CompareOrdinal(a.Location, b.Location);
            if (loc != 0)
            {
                return loc;
            }

            var grp = string.CompareOrdinal(a.Group ?? string.Empty, b.Group ?? string.Empty);
            if (grp != 0)
            {
                return grp;
            }

            var ord = a.Order.CompareTo(b.Order);
            return ord != 0 ? ord : string.CompareOrdinal(a.CommandId, b.CommandId);
        });

        _entries = list;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _manager.HostChanged -= OnHostsChanged;
        _manager.RegistrationsChanged -= OnHostsChanged;
    }

    private void OnHostsChanged(object? sender, PluginHost host) => Rebuild();
}

/// <summary>
/// Tracks unified workbench UI slots (<c>contributes.slots</c> + <c>slots.register</c>, e.g. <c>file.header.actions</c>
/// used by <c>octopus.git-gutter</c>) and renders live slot surfaces.
/// </summary>
public sealed class AwPluginSlotsHost : IDisposable
{
    public const int MaxSlotsPerPlugin = 16;

    private readonly PluginManager _manager;
    private readonly AwPluginSurfaceHub _surfaces;
    private readonly ConcurrentDictionary<(string PluginId, string SlotContributionId), byte> _registered = new();
    private volatile IReadOnlyDictionary<string, IReadOnlyList<AwPluginSlotEntry>> _bySlot =
        new Dictionary<string, IReadOnlyList<AwPluginSlotEntry>>(StringComparer.Ordinal);
    private int _nextSlotInstance;
    private bool _disposed;

    public AwPluginSlotsHost(PluginManager manager, AwPluginSurfaceHub surfaces)
    {
        _manager = manager;
        _surfaces = surfaces;
        _manager.HostChanged += OnHostsChanged;
        Rebuild(slotFilter: null);
    }

    public event EventHandler<string?>? Changed;

    public bool HasAny(string slotName) =>
        !string.IsNullOrEmpty(slotName) && _bySlot.TryGetValue(slotName, out var list) && list.Count > 0;

    public IReadOnlyList<AwPluginSlotEntry> EntriesFor(string slotName) =>
        !string.IsNullOrEmpty(slotName) && _bySlot.TryGetValue(slotName, out var list) ? list : [];

    public void Register(PluginHost plugin, string contributionId)
    {
        var spec = plugin.Manifest.Contributes.Slots.FirstOrDefault(s => string.Equals(s.Id, contributionId, StringComparison.Ordinal));
        if (spec is null)
        {
            plugin.Write(PluginLogLevel.Warn, $"slots.register(\"{contributionId}\"): not declared in contributes.slots.");
            return;
        }

        var count = _registered.Keys.Count(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal));
        if (count >= MaxSlotsPerPlugin && !_registered.ContainsKey((plugin.Id, contributionId)))
        {
            plugin.Write(PluginLogLevel.Warn, $"slots.register(\"{contributionId}\"): limit of {MaxSlotsPerPlugin} slots exceeded.");
            return;
        }

        _registered[(plugin.Id, contributionId)] = 0;
        Rebuild(spec.Slot);
    }

    public void Unregister(PluginHost plugin, string contributionId)
    {
        if (!_registered.TryRemove((plugin.Id, contributionId), out _))
        {
            return;
        }

        var spec = plugin.Manifest.Contributes.Slots.FirstOrDefault(s => string.Equals(s.Id, contributionId, StringComparison.Ordinal));
        Rebuild(spec?.Slot);
    }

    public void Refresh(PluginHost plugin, string? contributionId)
    {
        if (string.IsNullOrWhiteSpace(contributionId))
        {
            Changed?.Invoke(this, null);
            return;
        }

        var spec = plugin.Manifest.Contributes.Slots.FirstOrDefault(s => string.Equals(s.Id, contributionId, StringComparison.Ordinal));
        Changed?.Invoke(this, spec?.Slot);
    }

    public void RemoveAll(PluginHost plugin)
    {
        var removed = false;
        foreach (var key in _registered.Keys.Where(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal)).ToList())
        {
            removed |= _registered.TryRemove(key, out _);
        }

        if (removed)
        {
            Rebuild(slotFilter: null);
        }
    }

    /// <summary>Renders all registered slot contributions for <paramref name="slotName"/> into live surfaces.</summary>
    public async Task<IReadOnlyList<AwPluginLiveSurface>> RenderSlotAsync(
        string slotName,
        JsonObject? slotContext = null,
        CancellationToken cancellationToken = default)
    {
        var entries = EntriesFor(slotName);
        if (entries.Count == 0)
        {
            return [];
        }

        var surfaces = new List<AwPluginLiveSurface>(entries.Count);
        foreach (var entry in entries)
        {
            if (!entry.IsRegistered || entry.Host.State != PluginHostState.Running)
            {
                continue;
            }

            var seq = Interlocked.Increment(ref _nextSlotInstance);
            var instanceId = $"slot:{entry.Contribution.Id}:{seq}";
            var json = await _surfaces.InvokeQuietlyAsync(
                entry.Host,
                $"slot.render:{entry.Contribution.Id}",
                AwPluginLiveHelpers.CreateArgs(
                    JsonValue.Create(instanceId),
                    slotContext?.DeepClone() ?? new JsonObject()),
                TimeSpan.FromSeconds(5),
                cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json)
                || JsonNode.Parse(json) is not JsonObject result
                || result["tree"] is not { } tree)
            {
                continue;
            }

            var resolvedInstanceId = AwPluginLiveHelpers.Str(result, "instanceId") ?? instanceId;
            surfaces.Add(new AwPluginLiveSurface(
                _surfaces,
                entry.Host,
                entry.Contribution.Id,
                resolvedInstanceId,
                entry.Contribution.Slot,
                tree,
                canSave: false,
                sendViewCloseOnDispose: false,
                customDisposeHandler: $"slot.dispose:{entry.Contribution.Id}"));
        }

        return surfaces;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _manager.HostChanged -= OnHostsChanged;
    }

    private void OnHostsChanged(object? sender, PluginHost host) => Rebuild(slotFilter: null);

    private void Rebuild(string? slotFilter)
    {
        var grouped = new Dictionary<string, List<AwPluginSlotEntry>>(StringComparer.Ordinal);
        foreach (var host in _manager.Hosts)
        {
            if (host.State is PluginHostState.Failed or PluginHostState.Stopped)
            {
                continue;
            }

            var addedForPlugin = 0;
            foreach (var slot in host.Manifest.Contributes.Slots)
            {
                if (addedForPlugin >= MaxSlotsPerPlugin)
                {
                    break;
                }

                if (string.IsNullOrWhiteSpace(slot.Slot))
                {
                    continue;
                }

                addedForPlugin++;
                var isReg = _registered.ContainsKey((host.Id, slot.Id));
                if (!grouped.TryGetValue(slot.Slot, out var list))
                {
                    list = [];
                    grouped[slot.Slot] = list;
                }

                list.Add(new AwPluginSlotEntry(host, slot, isReg));
            }
        }

        var snapshot = new Dictionary<string, IReadOnlyList<AwPluginSlotEntry>>(grouped.Count, StringComparer.Ordinal);
        foreach (var (slotName, list) in grouped)
        {
            list.Sort(static (a, b) =>
            {
                var ord = a.Contribution.Order.CompareTo(b.Contribution.Order);
                if (ord != 0)
                {
                    return ord;
                }

                var pid = string.CompareOrdinal(a.Host.Id, b.Host.Id);
                return pid != 0 ? pid : string.CompareOrdinal(a.Contribution.Id, b.Contribution.Id);
            });
            snapshot[slotName] = list;
        }

        _bySlot = snapshot;
        Changed?.Invoke(this, slotFilter);
    }
}
