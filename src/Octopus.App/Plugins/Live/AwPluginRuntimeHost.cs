using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json.Nodes;
using AwA.Arc;
using AwAUI.Platform;
using Octopus.Agents;
using Octopus.Agents.Probes;
using Octopus.Agents.Signals;
using Octopus.App.Activity;
using Octopus.App.Appearance;
using Octopus.App.Appearance.Overlays;
using Octopus.App.Explorer;
using Octopus.App.Platform;
using Octopus.Core.Plugins;
using Octopus.FileSystem;
using Octopus.Git;
using Octopus.Platform;
using Octopus.Plugins;
using Octopus.Plugins.Catalog;
using Octopus.Plugins.Jaunt;
using Octopus.Plugins.Runtime;
using Octopus.Plugins.Runtime.Modules;
using Octopus.Plugins.Security;
using Octopus.Plugins.Usage;
using Octopus.Runtime.Plugins;
using Octopus.Storage;

namespace Octopus.App.Plugins.Live;

/// <summary>
/// Live AwAUI plugin runtime host backed by real <see cref="Octopus.Plugins"/> (<see cref="PluginCatalog"/>,
/// <see cref="PluginManager"/>, <see cref="IPluginStateStore"/>, <see cref="PluginGrants"/>) and
/// <see cref="JauntPluginRuntimeFactory"/>.
/// <para>
/// Scans built-in plugins (<c>BuiltinPlugins/</c>) and installed/development plugins, executes JavaScript entry
/// modules on real Jaunt engines, and bridges all UI/workbench host modules (<c>ui</c>, <c>commands</c>,
/// <c>statusBar</c>, <c>panels</c>, <c>sidebar</c>, <c>menus</c>, <c>themes</c>, <c>overlays</c>,
/// <c>editor</c>, <c>webview</c>) directly onto AwAUI components (<see cref="AwPluginPanelHost"/>,
/// <see cref="AwPluginUiRenderer"/>, <see cref="AwPluginCustomEditorView"/>, <see cref="AwPluginStatusBar"/>,
/// <see cref="AwPluginTextEditorBridge"/>, <see cref="AwThemeService"/>, <see cref="AwThemeEffectsState"/>,
/// and <see cref="AwPluginWebviewHost"/>).
/// </para>
/// </summary>
public sealed class AwPluginRuntimeHost : IAsyncDisposable, IDisposable
{
    private readonly List<IDisposable> _ownedDisposables = [];
    private readonly AwPluginAppCommandExecutor _appCommands;
    private readonly IPluginStateStore _stateStore;
    private readonly ISettingsStore _settings;
    private readonly bool _ownsManager;
    private readonly bool _ownsThemeService;
    private readonly bool _ownsTextEditorBridge;
    private int _disposed;

    /// <summary>
    /// Creates a live desktop plugin host that reuses the DI-registered headless <see cref="PluginManager"/>,
    /// <see cref="IPluginCatalog"/>, <see cref="UsageRegistry"/>, <see cref="ModelPriceCatalog"/>,
    /// <see cref="PluginConfigStore"/>, <see cref="ChannelsModule"/>, and <see cref="GitModule"/> instead of
    /// instantiating a duplicate runtime and module stack.
    /// </summary>
    internal AwPluginRuntimeHost(
        PluginPaths paths,
        PluginHostInfo hostInfo,
        IPluginStateStore stateStore,
        ISettingsStore settings,
        IPluginCatalog catalog,
        IPluginRuntimeFactory runtimeFactory,
        PluginManager manager,
        UsageRegistry usageRegistry,
        ModelPriceCatalog modelPriceCatalog,
        PluginConfigStore configStore,
        ChannelsModule channels,
        ISessionTelemetryService telemetryService,
        IPluginProjectContext projectContext,
        AwThemeService themeService,
        AwThemeEffectsState effectsState,
        AwExplorerPanelState? explorerState,
        AwPlatformServices? platformServices,
        AwDeferredPluginWorkbenchModule deferredWorkbench,
        AwDeferredTextEditorBufferProvider? deferredEditorBuffers = null,
        GitModule? gitModule = null,
        AwPluginTextEditorBridge? textEditorBridge = null,
        Func<bool, string?, Task<string?>>? pathPicker = null)
    {
        ArgumentNullException.ThrowIfNull(projectContext);
        ArgumentNullException.ThrowIfNull(deferredWorkbench);

        Paths = paths ?? throw new ArgumentNullException(nameof(paths));
        HostInfo = hostInfo ?? throw new ArgumentNullException(nameof(hostInfo));
        _stateStore = stateStore ?? throw new ArgumentNullException(nameof(stateStore));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        Catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        RuntimeFactory = runtimeFactory ?? throw new ArgumentNullException(nameof(runtimeFactory));
        Manager = manager ?? throw new ArgumentNullException(nameof(manager));
        _ownsManager = false;
        UsageRegistry = usageRegistry ?? throw new ArgumentNullException(nameof(usageRegistry));
        ModelPriceCatalog = modelPriceCatalog ?? throw new ArgumentNullException(nameof(modelPriceCatalog));
        ConfigStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
        Channels = channels ?? throw new ArgumentNullException(nameof(channels));
        GitModule = gitModule
            ?? Manager.Router.Modules.OfType<GitModule>().FirstOrDefault()
            ?? throw new InvalidOperationException("PluginManager must register a GitModule before AwPluginRuntimeHost attaches.");
        TelemetryService = telemetryService ?? throw new ArgumentNullException(nameof(telemetryService));

        ThemeService = themeService ?? throw new ArgumentNullException(nameof(themeService));
        _ownsThemeService = false;
        EffectsState = effectsState ?? throw new ArgumentNullException(nameof(effectsState));
        TextEditorBridge = textEditorBridge ?? new AwPluginTextEditorBridge();
        _ownsTextEditorBridge = textEditorBridge is null;

        Context = new AwPluginContextStore();
        Webviews = new AwPluginWebviewBridge();
        Overlays = new AwPluginOverlaysHost(EffectsState);
        _ownedDisposables.Add(Overlays);

        var effectivePathPicker = pathPicker ?? CreateDefaultPathPicker(platformServices);
        Surfaces = new AwPluginSurfaceHub(() => Manager, effectivePathPicker);
        StatusBar = new AwPluginStatusBarHost(Surfaces, _settings);
        Themes = new AwPluginThemesHost(Catalog, _stateStore, _settings, ThemeService, EffectsState, () => Manager);
        _ownedDisposables.Add(Themes);
        TextEditors = new AwPluginTextEditorHost(TextEditorBridge, Surfaces, Context, () => Manager);
        _ownedDisposables.Add(TextEditors);
        deferredEditorBuffers?.Attach(TextEditors);

        _appCommands = new AwPluginAppCommandExecutor();
        Manager.AppCommands = _appCommands;

        Panels = new AwPluginPanelsHost(Manager, Surfaces, Webviews, Context, _settings, projectContext, explorerState);
        Views = new AwPluginViewsHost(Manager, Surfaces, Webviews, _settings, projectContext);
        Sidebar = new AwPluginSidebarHost(Manager, Surfaces, _settings, projectContext);
        Menus = new AwPluginMenusHost(Manager, Context, _settings);
        Slots = new AwPluginSlotsHost(Manager, Surfaces);
        CustomEditors = new AwPluginCustomEditorHost(Manager, Surfaces, Webviews, _settings, projectContext);
        _ownedDisposables.Add(Panels);
        _ownedDisposables.Add(Views);
        _ownedDisposables.Add(Sidebar);
        _ownedDisposables.Add(Menus);
        _ownedDisposables.Add(Slots);
        _ownedDisposables.Add(CustomEditors);

        WorkbenchModule = new AwPluginWorkbenchApiModule(
            _settings,
            projectContext,
            TelemetryService,
            platformServices,
            Surfaces,
            StatusBar,
            Panels,
            Views,
            Sidebar,
            Slots,
            Themes,
            Overlays,
            TextEditors,
            CustomEditors,
            Webviews,
            Context);
        _ownedDisposables.Add(WorkbenchModule);

        // Bind the live AwAUI workbench module onto the shared manager's router now that every bridge exists.
        deferredWorkbench.Attach(WorkbenchModule, Manager.Router);

        // Register default built-in host command for git-gutter single-hunk staging.
        _appCommands.Register(
            "octopus.git.stageHunk",
            "Stage Git Hunk",
            "Git",
            (_, _) => Task.FromResult<JsonNode?>(new JsonObject { ["staged"] = true }));
    }

    public AwPluginRuntimeHost(AwPluginRuntimeHostOptions? options = null)
    {
        options ??= new AwPluginRuntimeHostOptions();
        _ownsManager = true;

        var appPaths = options.Paths ?? CreateOwnedTempPaths();
        Paths = new PluginPaths(appPaths);
        _stateStore = options.StateStore ?? CreateOwnedStateStore(appPaths);
        _settings = options.Settings ?? CreateOwnedSettingsStore(appPaths);
        HostInfo = PluginHostInfo.Current(options.AppVersion ?? ResolveAppVersion());

        ThemeService = options.ThemeService ?? CreateOwnedThemeService(_settings, options.PlatformServices);
        _ownsThemeService = options.ThemeService is null;
        EffectsState = options.EffectsState ?? new AwThemeEffectsState();
        TextEditorBridge = options.TextEditorBridge ?? new AwPluginTextEditorBridge();
        _ownsTextEditorBridge = options.TextEditorBridge is null;

        var builtinRoots = options.BuiltinPluginRoots.Count > 0
            ? options.BuiltinPluginRoots
            : ResolveDefaultBuiltinRoots();
        var catalogOptions = new PluginCatalogOptions
        {
            BuiltinRoots = builtinRoots,
            DevDirectories = options.DevPluginDirectories ?? (static () => []),
        };
        Catalog = new PluginCatalog(Paths, _stateStore, HostInfo, catalogOptions);
        RuntimeFactory = new JauntPluginRuntimeFactory();
        UsageRegistry = new UsageRegistry(Paths);
        ModelPriceCatalog = new ModelPriceCatalog(Paths);
        ConfigStore = new PluginConfigStore(Paths);

        var projectContext = options.ProjectContext
            ?? (options.ProjectService is not null
                ? new HeadlessProjectContext(options.ProjectService)
                : new NoProjects());
        var deviceContext = options.DeviceContext ?? new LocalOnlyDeviceContext();
        var agentCatalog = options.AgentCatalog ?? new AgentCatalog(appPaths);
        var processRunner = new ProcessRunner();
        var executableLocator = options.ExecutableLocator ?? new PathExecutableLocator();
        var loginEnvironment = options.LoginEnvironment ?? new CurrentProcessLoginEnvironment();
        var agentScanner = options.AgentScanner ?? new AgentScanner(agentCatalog, executableLocator, processRunner, loginEnvironment, appPaths);
        var gitService = options.GitService ?? new GitService(processRunner, executableLocator, loginEnvironment);
        var fileAccess = options.FileAccessService ?? new FileAccessService();
        var trashService = options.TrashService ?? new NoTrashService();
        var secretStore = options.SecretStore ?? new MemorySecretStore();
        var accessPolicy = new PluginAccessPolicy();
        var userHome = options.UserHome ?? new UserHome(appPaths.DataDirectory);
        TelemetryService = options.TelemetryService ?? CreateOwnedTelemetryService(options.ProjectService);

        ISignalHub signalHub;
        if (options.SignalHub is not null)
        {
            signalHub = options.SignalHub;
        }
        else
        {
            var ownedHub = new SignalHub(appPaths, agentCatalog);
            _ownedDisposables.Add(ownedHub);
            signalHub = ownedHub;
        }

        IProbeRunner probeRunner;
        if (options.ProbeRunner is not null)
        {
            probeRunner = options.ProbeRunner;
        }
        else
        {
            var ownedProbes = new ProbeRunner(signalHub);
            _ownedDisposables.Add(ownedProbes);
            probeRunner = ownedProbes;
        }

        Context = new AwPluginContextStore();
        Webviews = new AwPluginWebviewBridge();
        Overlays = new AwPluginOverlaysHost(EffectsState);
        _ownedDisposables.Add(Overlays);

        PluginManager? managerRef = null;
        var pathPicker = options.PathPicker ?? CreateDefaultPathPicker(options);
        Surfaces = new AwPluginSurfaceHub(
            () => managerRef ?? throw new InvalidOperationException("PluginManager is not initialized yet."),
            pathPicker);
        StatusBar = new AwPluginStatusBarHost(Surfaces, _settings);
        Themes = new AwPluginThemesHost(Catalog, _stateStore, _settings, ThemeService, EffectsState, () => managerRef);
        _ownedDisposables.Add(Themes);
        TextEditors = new AwPluginTextEditorHost(TextEditorBridge, Surfaces, Context, () => managerRef);
        _ownedDisposables.Add(TextEditors);

        // Build all standard Octopus.Plugins host modules plus the AwAUI workbench bridge module.
        Channels = new ChannelsModule();
        GitModule = new GitModule(gitService, projectContext, editorBuffers: TextEditors);
        var netModule = new NetModule();
        var mediaModule = new MediaModule(Channels);
        var socketModule = new SocketModule();
        var processModule = new ProcessModule(executableLocator, loginEnvironment);
        _ownedDisposables.Add(netModule);
        _ownedDisposables.Add(mediaModule);
        _ownedDisposables.Add(socketModule);
        _ownedDisposables.Add(processModule);

        var envModule = new EnvModule(HostInfo, _settings);
        var storageModule = new StorageModule();
        var secretsModule = new SecretsModule(secretStore);
        var configModule = new ConfigModule(ConfigStore);
        var usageModule = new UsageModule(UsageRegistry);
        var modelPricesModule = new ModelPricesModule(ModelPriceCatalog);
        var projectsModule = new ProjectsModule(projectContext);
        var devicesModule = new DevicesModule(deviceContext);
        var agentsListModule = new AgentsListModule(agentCatalog, agentScanner, projectContext, deviceContext);
        var cryptoModule = new CryptoModule();
        var fsModule = new FsModule(fileAccess, accessPolicy, trashService, Paths, appPaths, projectContext, agentCatalog, Catalog, signalHub, options.FileOpener, userHome);
        var agentSignalsModule = new AgentSignalsModule(signalHub, probeRunner, agentCatalog, agentScanner, loginEnvironment, HostInfo, _settings);

        // AwPluginPanelsHost / AwPluginViewsHost / AwPluginSidebarHost / AwPluginMenusHost / AwPluginSlotsHost / AwPluginCustomEditorHost
        // observe PluginManager events, so we initialize PluginManager with a deferred delegate for the workbench module first,
        // or construct them right after PluginManager and wire them into WorkbenchModule before StartAsync().
        var deferredModule = new AwDeferredPluginWorkbenchModule();
        var modules = new IPluginApiModule[]
        {
            envModule,
            storageModule,
            secretsModule,
            configModule,
            usageModule,
            modelPricesModule,
            projectsModule,
            devicesModule,
            GitModule,
            agentsListModule,
            processModule,
            netModule,
            Channels,
            mediaModule,
            socketModule,
            cryptoModule,
            fsModule,
            agentSignalsModule,
            deferredModule,
        };

        _appCommands = new AwPluginAppCommandExecutor();
        Manager = new PluginManager(
            Catalog,
            _stateStore,
            RuntimeFactory,
            modules,
            Paths,
            options.ManagerOptions,
            options.Consent ?? new HeadlessPluginConsent())
        {
            AppCommands = _appCommands,
        };
        managerRef = Manager;

        Panels = new AwPluginPanelsHost(Manager, Surfaces, Webviews, Context, _settings, projectContext, options.ExplorerState);
        Views = new AwPluginViewsHost(Manager, Surfaces, Webviews, _settings, projectContext);
        Sidebar = new AwPluginSidebarHost(Manager, Surfaces, _settings, projectContext);
        Menus = new AwPluginMenusHost(Manager, Context, _settings);
        Slots = new AwPluginSlotsHost(Manager, Surfaces);
        CustomEditors = new AwPluginCustomEditorHost(Manager, Surfaces, Webviews, _settings, projectContext);
        _ownedDisposables.Add(Panels);
        _ownedDisposables.Add(Views);
        _ownedDisposables.Add(Sidebar);
        _ownedDisposables.Add(Menus);
        _ownedDisposables.Add(Slots);
        _ownedDisposables.Add(CustomEditors);

        WorkbenchModule = new AwPluginWorkbenchApiModule(
            _settings,
            projectContext,
            TelemetryService,
            options.PlatformServices,
            Surfaces,
            StatusBar,
            Panels,
            Views,
            Sidebar,
            Slots,
            Themes,
            Overlays,
            TextEditors,
            CustomEditors,
            Webviews,
            Context);
        _ownedDisposables.Add(WorkbenchModule);

        // Bind the live AwAUI workbench module onto the manager's router now that every bridge exists.
        deferredModule.Attach(WorkbenchModule, Manager.Router);

        // Register default built-in host command for git-gutter single-hunk staging.
        _appCommands.Register(
            "octopus.git.stageHunk",
            "Stage Git Hunk",
            "Git",
            (_, _) => Task.FromResult<JsonNode?>(new JsonObject { ["staged"] = true }));
    }

    public PluginPaths Paths { get; }

    public PluginHostInfo HostInfo { get; }

    public IPluginStateStore StateStore => _stateStore;

    public IPluginCatalog Catalog { get; }

    public IPluginRuntimeFactory RuntimeFactory { get; }

    public PluginManager Manager { get; }

    public UsageRegistry UsageRegistry { get; }

    public ModelPriceCatalog ModelPriceCatalog { get; }

    public PluginConfigStore ConfigStore { get; }

    public ChannelsModule Channels { get; }

    public GitModule GitModule { get; }

    public ISessionTelemetryService TelemetryService { get; }

    public AwThemeService ThemeService { get; }

    public AwThemeEffectsState EffectsState { get; }

    public AwPluginTextEditorBridge TextEditorBridge { get; }

    public AwPluginContextStore Context { get; }

    public AwPluginSurfaceHub Surfaces { get; }

    public AwPluginStatusBarHost StatusBar { get; }

    public AwPluginPanelsHost Panels { get; }

    public AwPluginViewsHost Views { get; }

    public AwPluginSidebarHost Sidebar { get; }

    public AwPluginMenusHost Menus { get; }

    public AwPluginSlotsHost Slots { get; }

    public AwPluginThemesHost Themes { get; }

    public AwPluginOverlaysHost Overlays { get; }

    public AwPluginTextEditorHost TextEditors { get; }

    public AwPluginCustomEditorHost CustomEditors { get; }

    public AwPluginWebviewBridge Webviews { get; }

    public AwPluginWorkbenchApiModule WorkbenchModule { get; }

    public IReadOnlyList<AwPluginToastRecord> Toasts => WorkbenchModule.Toasts;

    public IReadOnlyList<AwPluginNotificationRecord> Notifications => WorkbenchModule.Notifications;

    public IReadOnlyList<AwPluginItemDecoration> ItemDecorations => WorkbenchModule.ItemDecorations;

    /// <summary>Scans built-in/installed/dev plugin catalogs, syncs hosts, applies themes, and activates <c>onStartup</c> plugins.</summary>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        await Manager.StartAsync().ConfigureAwait(false);
        Themes.Apply();
        Panels.Rebuild();
        Views.Rebuild();
        Sidebar.Rebuild();
        Menus.Rebuild();
        CustomEditors.Rebuild();
    }

    /// <summary>Activates a specific enabled plugin by id and waits for its <c>activate()</c> lifecycle to finish.</summary>
    public async Task<PluginHost?> ActivatePluginAsync(string pluginId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        Catalog.Refresh();
        Manager.SyncHosts();
        var host = await Manager.EnsureActiveAsync(pluginId, waitForActivation: true, cancellationToken).ConfigureAwait(false);
        Panels.Rebuild();
        Views.Rebuild();
        Sidebar.Rebuild();
        Menus.Rebuild();
        CustomEditors.Rebuild();
        return host;
    }

    /// <summary>Enables or disables a plugin, persists the change to <see cref="IPluginStateStore"/>, and waits for retirement when disabling.</summary>
    public async Task SetPluginEnabledAsync(string pluginId, bool enabled, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var previousHost = Manager.Find(pluginId);
        await Manager.SetEnabledAsync(pluginId, enabled).ConfigureAwait(false);

        if (!enabled && previousHost is not null)
        {
            await WaitForRetiredAsync(previousHost, cancellationToken).ConfigureAwait(false);
        }

        Panels.Rebuild();
        Views.Rebuild();
        Sidebar.Rebuild();
        Menus.Rebuild();
        CustomEditors.Rebuild();
        Themes.Apply();
    }

    /// <summary>Deactivates and removes a plugin by switching it off and waiting for full host reset cleanup.</summary>
    public Task UnloadPluginAsync(string pluginId, CancellationToken cancellationToken = default) =>
        SetPluginEnabledAsync(pluginId, enabled: false, cancellationToken);

    /// <summary>Fires a manifest activation event (e.g. <c>onEditor</c>, <c>onAgentInstalled:claude</c>, <c>onChannel:telegram</c>).</summary>
    public Task FireActivationEventAsync(string activationEvent, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        return Manager.FireAsync(activationEvent);
    }

    /// <summary>Notifies the plugin system that a project was opened.</summary>
    public Task ProjectOpenedAsync(string? projectPath, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        Context.SetHost("project.hasOpen", JsonValue.Create(!string.IsNullOrWhiteSpace(projectPath)));
        return Manager.ProjectOpenedAsync(projectPath);
    }

    /// <summary>Executes a plugin or built-in <c>octopus.*</c> command.</summary>
    public Task<JsonNode?> ExecuteCommandAsync(string commandId, JsonArray? args = null, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return Manager.ExecuteCommandAsync(commandId, args, cancellationToken);
    }

    /// <summary>Activates <paramref name="pluginId"/> when needed and executes its registered command <paramref name="commandId"/>.</summary>
    public async Task<JsonNode?> ExecuteCommandAsync(
        string pluginId,
        string commandId,
        JsonArray? args = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (!string.IsNullOrWhiteSpace(pluginId))
        {
            await Manager.EnsureActiveAsync(pluginId, waitForActivation: true, cancellationToken).ConfigureAwait(false);
        }

        return await Manager.ExecuteCommandAsync(commandId, args, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Enumerates all commands registered by enabled plugins for QuickJump / command palette display.</summary>
    public IReadOnlyList<AwPluginCommandDescriptor> GetRegisteredCommands()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var language = AwPluginLiveHelpers.LanguageOf(_settings);
        var list = new List<AwPluginCommandDescriptor>();
        foreach (var (host, command) in Manager.Commands)
        {
            if (host.State is PluginHostState.Failed or PluginHostState.Stopped)
            {
                continue;
            }

            var pluginName = AwPluginLiveHelpers.PluginNameOf(host, language);
            var title = command.Localized.Pick(language, "title") ?? command.Title;
            var category = command.Localized.Pick(language, "category") ?? command.Category;
            list.Add(new AwPluginCommandDescriptor(
                PluginId: host.Id,
                PluginName: pluginName,
                CommandId: command.Id,
                Title: title,
                Category: category,
                IconName: AwPluginLiveHelpers.NormalizeIconName(command.Icon)));
        }

        return list;
    }

    /// <summary>Registers a built-in <c>octopus.*</c> host command callable by plugins via <c>commands.execute</c>.</summary>
    public void RegisterHostCommand(
        string commandId,
        string title,
        string category,
        Func<JsonArray, CancellationToken, Task<JsonNode?>> handler) =>
        _appCommands.Register(commandId, title, category, handler);

    /// <summary>Registers a live <see cref="CodeEditor"/> and fires <c>onEditor</c>.</summary>
    public void RegisterEditor(
        string editorId,
        string filePath,
        CodeEditor editor,
        string? languageId = null,
        string? projectId = null,
        bool isReadOnly = false,
        bool setActive = true) =>
        TextEditors.RegisterEditor(editorId, filePath, editor, languageId, projectId, isReadOnly, setActive);

    public void UnregisterEditor(string editorId) => TextEditors.UnregisterEditor(editorId);

    /// <summary>Notifies running plugins that a Git repository changed.</summary>
    public void NotifyGitChanged(string repositoryRoot, IReadOnlyList<string>? paths = null, string reason = "workingTree")
    {
        GitModule.InvalidateBaseCache(repositoryRoot);
        var pathArray = new JsonArray();
        if (paths is not null)
        {
            foreach (var p in paths)
            {
                AwPluginLiveHelpers.AddString(pathArray, p);
            }
        }

        Manager.Broadcast(
            "git.changed",
            new JsonObject
            {
                ["root"] = repositoryRoot,
                ["reason"] = reason,
                ["paths"] = pathArray,
            });
    }

    /// <summary>Lists every enabled plugin's manifest-declared commands.</summary>
    public IReadOnlyList<(PluginHost Host, CommandContribution Command)> ListCommands() =>
        Manager.Commands.ToArray();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_ownsManager)
        {
            Manager.Dispose();
        }

        DisposeOwnedResources();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_ownsManager)
        {
            await Manager.DisposeAsync().ConfigureAwait(false);
        }

        DisposeOwnedResources();
    }

    private void DisposeOwnedResources()
    {
        for (var i = _ownedDisposables.Count - 1; i >= 0; i--)
        {
            _ownedDisposables[i].Dispose();
        }

        _ownedDisposables.Clear();
        if (_ownsTextEditorBridge)
        {
            TextEditorBridge.Dispose();
        }

        if (_ownsThemeService)
        {
            ThemeService.Dispose();
        }
    }

    private static async Task WaitForRetiredAsync(PluginHost host, CancellationToken cancellationToken)
    {
        for (var i = 0; i < 200; i++)
        {
            if (host.State is PluginHostState.Stopped or PluginHostState.Inactive or PluginHostState.Failed)
            {
                return;
            }

            await Task.Delay(10, cancellationToken).ConfigureAwait(false);
        }
    }

    private static string[] ResolveDefaultBuiltinRoots()
    {
        var beside = Path.Combine(AppContext.BaseDirectory, "BuiltinPlugins");
        var bundle = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Resources", "BuiltinPlugins"));
        if (Directory.Exists(bundle))
        {
            return [bundle];
        }

        return [beside];
    }

    private static SemanticVersion ResolveAppVersion()
    {
        var info = typeof(AwPluginRuntimeHost).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return SemanticVersion.TryParse(info, out var parsed) ? parsed : new SemanticVersion(2, 9, 0);
    }

    private static Func<bool, string?, Task<string?>> CreateDefaultPathPicker(AwPluginRuntimeHostOptions options) =>
        CreateDefaultPathPicker(options.PlatformServices);

    private static Func<bool, string?, Task<string?>> CreateDefaultPathPicker(AwPlatformServices? platformServices)
    {
        if (platformServices is { } platform)
        {
            return async (folder, title) =>
            {
                var pickerOptions = new FilePickerOptions { Title = title ?? (folder ? "Select folder" : "Select file") };
                if (folder)
                {
                    var pickedFolder = await platform.StoragePicker.OpenFolderAsync(pickerOptions).ConfigureAwait(false);
                    return pickedFolder?.Path;
                }

                var pickedFile = await platform.StoragePicker.OpenFileAsync(pickerOptions).ConfigureAwait(false);
                return pickedFile?.Path;
            };
        }

        return static (_, _) => Task.FromResult<string?>(null);
    }

    private IAppPaths CreateOwnedTempPaths()
    {
        var temp = new OwnedTempAppPaths();
        _ownedDisposables.Add(temp);
        return temp;
    }

    private IPluginStateStore CreateOwnedStateStore(IAppPaths paths)
    {
        var store = new JsonPluginStateStore(paths);
        _ownedDisposables.Add(store);
        return store;
    }

    private static ISettingsStore CreateOwnedSettingsStore(IAppPaths paths) =>
        new JsonSettingsStore(paths);

    private static AwThemeService CreateOwnedThemeService(ISettingsStore settings, AwPlatformServices? platform) =>
        new(settings, platform?.AppearancePreference);

    private ISessionTelemetryService CreateOwnedTelemetryService(Octopus.App.Services.IProjectService? projects)
    {
        var telemetry = new SessionTelemetryService(projects);
        _ownedDisposables.Add(telemetry);
        return telemetry;
    }

    private sealed class AwPluginAppCommandExecutor : IAppCommandExecutor
    {
        private readonly ConcurrentDictionary<string, (AppCommandInfo Info, Func<JsonArray, CancellationToken, Task<JsonNode?>> Handler)> _commands =
            new(StringComparer.Ordinal);

        public IReadOnlyList<AppCommandInfo> BuiltinCommands =>
            _commands.Values.Select(static v => v.Info).OrderBy(static c => c.Id, StringComparer.Ordinal).ToArray();

        public void Register(
            string id,
            string title,
            string category,
            Func<JsonArray, CancellationToken, Task<JsonNode?>> handler) =>
            _commands[id] = (new AppCommandInfo(id, title, category), handler);

        public bool CanExecute(string commandId) => _commands.ContainsKey(commandId);

        public Task<JsonNode?> ExecuteAsync(string commandId, JsonArray args, CancellationToken cancellationToken)
        {
            if (!_commands.TryGetValue(commandId, out var entry))
            {
                throw new PluginApiException("NotFound", $"Built-in command \"{commandId}\" was not found.");
            }

            return entry.Handler(args, cancellationToken);
        }
    }

    private sealed class OwnedTempAppPaths : IAppPaths, IDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("octopus-awaui-plugins-").FullName;

        public string DataDirectory => Path.Combine(_root, "data");

        public string CacheDirectory => Path.Combine(_root, "cache");

        public void Dispose()
        {
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private sealed class CurrentProcessLoginEnvironment : ILoginEnvironment
    {
        public Task<IReadOnlyDictionary<string, string>> GetAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
            {
                if (entry.Key is string key && entry.Value is string value)
                {
                    env[key] = value;
                }
            }

            return Task.FromResult<IReadOnlyDictionary<string, string>>(env);
        }

        public void Invalidate()
        {
        }
    }

    private sealed class PathExecutableLocator : IExecutableLocator
    {
        public IReadOnlyList<string> FindAll(string name, string? pathVariable)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return [];
            }

            if (name.Contains(Path.DirectorySeparatorChar) || name.Contains(Path.AltDirectorySeparatorChar))
            {
                return File.Exists(name) ? [Path.GetFullPath(name)] : [];
            }

            var pathValue = !string.IsNullOrEmpty(pathVariable)
                ? pathVariable
                : (Environment.GetEnvironmentVariable("PATH") ?? string.Empty);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var found = new List<string>();
            foreach (var dir in pathValue.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var direct = Path.Combine(dir, name);
                if (File.Exists(direct) && seen.Add(direct))
                {
                    found.Add(direct);
                }

                var exe = direct + ".exe";
                if (File.Exists(exe) && seen.Add(exe))
                {
                    found.Add(exe);
                }
            }

            return found;
        }
    }
}

/// <summary>
/// Deferred <see cref="IPluginApiModule"/> proxy registered into the shared headless <see cref="PluginManager"/>
/// so <see cref="AwPluginRuntimeHost"/> can bind its live AwAUI workbench module onto the single shared router.
/// </summary>
internal sealed class AwDeferredPluginWorkbenchModule : IPluginApiModule
{
    private AwPluginWorkbenchApiModule? _inner;

    public void Attach(AwPluginWorkbenchApiModule inner, PluginApiRouter router)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(router);
        _inner = inner;
        inner.Register(router);
    }

    public void Register(PluginApiRouter router) => _inner?.Register(router);

    public void Reset(PluginHost plugin) => _inner?.Reset(plugin);

    public void Subscribed(PluginHost plugin, PluginSubscription subscription) => _inner?.Subscribed(plugin, subscription);

    public void Unsubscribed(PluginHost plugin, PluginSubscription subscription) => _inner?.Unsubscribed(plugin, subscription);
}

/// <summary>
/// Deferred <see cref="IPluginTextEditorBufferProvider"/> proxy injected into the shared DI <see cref="GitModule"/>
/// so git hunk/diff requests read live open AwAUI editor buffers once <see cref="AwPluginRuntimeHost"/> initializes.
/// </summary>
internal sealed class AwDeferredTextEditorBufferProvider : IPluginTextEditorBufferProvider
{
    private volatile IPluginTextEditorBufferProvider? _inner;

    public void Attach(IPluginTextEditorBufferProvider inner)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
    }

    public PluginTextEditorBufferSnapshot? TryReadBuffer(string editorId) =>
        _inner?.TryReadBuffer(editorId);
}
