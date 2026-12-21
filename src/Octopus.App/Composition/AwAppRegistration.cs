using System.Reflection;
using AwAUI.Platform;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.Acp.Process;
using Octopus.Agents;
using Octopus.App.Activity;
using Octopus.App.AgentGui.Live;
using Octopus.App.Appearance;
using Octopus.App.Appearance.Overlays;
using Octopus.App.Bots.Live;
using Octopus.App.Dialogs;
using Octopus.App.Explorer;
using Octopus.App.Files.Live;
using Octopus.App.Platform;
using Octopus.App.Plugins.Live;
using Octopus.App.Remote;
using Octopus.App.Runtime;
using Octopus.App.Shell;
using Octopus.App.Sidebar;
using Octopus.App.Workspace;
using Octopus.App.Bots;
using Octopus.App.Bots.Channels;
using Octopus.App.Bots.Groups;
using Octopus.App.Common.Abstractions;
using Octopus.App.Services;
using Octopus.Core.Updates;
using Octopus.FileSystem;
using Octopus.Git;
using Octopus.Platform;
using Octopus.Plugins;
using Octopus.Terminal.AwAUI;
using Octopus.Plugins.Catalog;
using Octopus.Plugins.Customizations;
using Octopus.Plugins.Jaunt;
using Octopus.Plugins.Runtime;
using Octopus.Plugins.Runtime.Modules;
using Octopus.Plugins.Security;
using Octopus.Plugins.Usage;
using Octopus.Runtime;
using Octopus.Runtime.Headless;
using Octopus.Ssh;
using Octopus.Storage;
using Octopus.Terminal;
using Octopus.Updates;

namespace Octopus.App.Composition;

/// <summary>
/// Registers the full AwAUI desktop service graph on top of <c>Octopus.Runtime</c>, <c>Octopus.Storage</c>,
/// <c>Octopus.Agents</c>, <c>Octopus.Acp</c>, <c>Octopus.Terminal.MiniPty</c>, <c>Octopus.Git</c>,
/// <c>Octopus.FileSystem</c>, <c>Octopus.Plugins</c> (+ Jaunt), and <c>Octopus.Updates</c>.
/// </summary>
internal static class AwAppRegistration
{
    public const string DevPluginsVariable = "OCTOPUS_DEV_PLUGINS";

    public static IServiceCollection AddOctopusAwAuiApp(
        this IServiceCollection services,
        PlatformBackend? platformBackend = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        // Register the UI-free Octopus runtime, storage, agents, ACP, MiniPty terminal, sandbox,
        // filesystem, git, bots, collab, and plugin host modules.
        services.AddOctopusHeadlessRuntime(new HeadlessRuntimeOptions
        {
            BuiltinPluginRoots = ResolveBuiltinPluginRoots(),
            DevPluginDirectories = static () => (Environment.GetEnvironmentVariable(DevPluginsVariable) ?? string.Empty)
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
        });

        // Upgrade the plugin runtime factory to the real Jaunt JS engine.
        services.Replace(ServiceDescriptor.Singleton<IPluginRuntimeFactory, JauntPluginRuntimeFactory>());

        // Wire the live AwAUI workbench module and text-editor buffer provider into the single shared PluginManager.
        services.AddSingleton<AwDeferredPluginWorkbenchModule>();
        services.AddSingleton<IPluginApiModule>(static sp => sp.GetRequiredService<AwDeferredPluginWorkbenchModule>());
        services.TryAddSingleton<AwDeferredTextEditorBufferProvider>();
        services.TryAddSingleton<IPluginTextEditorBufferProvider>(static sp => sp.GetRequiredService<AwDeferredTextEditorBufferProvider>());

        // Debounce store writes in the desktop app (flushed on exit/dispose) to avoid redundant fsyncs.
        services.Replace(ServiceDescriptor.Singleton<IPluginStateStore>(static sp =>
            new JsonPluginStateStore(sp.GetRequiredService<IAppPaths>(), JsonPluginStateStore.DefaultWriteDelay)));
        services.Replace(ServiceDescriptor.Singleton<IAccountStore>(static sp =>
            new JsonAccountStore(sp.GetRequiredService<IAppPaths>(), JsonAccountStore.DefaultWriteDelay)));
        services.Replace(ServiceDescriptor.Singleton<IProviderStore>(static sp =>
            new JsonProviderStore(sp.GetRequiredService<IAppPaths>(), JsonProviderStore.DefaultWriteDelay)));
        services.Replace(ServiceDescriptor.Singleton<ISandboxStore>(static sp =>
            new JsonSandboxStore(sp.GetRequiredService<IAppPaths>(), JsonSandboxStore.DefaultWriteDelay)));

        // Custom agent & skill discovery service (uses registered UserHome so tests stay isolated from real ~/).
        services.TryAddSingleton(static sp => new AgentCustomizationService(sp.GetService<UserHome>()?.Path));

        // Ensure SSH host catalog honors UserHome so tests stay isolated from real ~/.ssh/config.
        services.Replace(ServiceDescriptor.Singleton<ISshHostCatalog>(static sp =>
            new SshHostCatalog(sp.GetService<UserHome>()?.Path ?? SshHostCatalog.UserHome)));

        // Automatic updater backed by Octopus.Updates.
        RegisterUpdates(services);

        // AwAUI platform services, dispatcher bridge, theme, and workbench state models.
        services.AddSingleton(_ => new AwPlatformServices(platformBackend));
        services.AddSingleton<AwHostDispatcherAdapter>(static sp =>
            new AwHostDispatcherAdapter(sp.GetRequiredService<AwPlatformServices>().Dispatcher));
        services.AddSingleton<IUiDispatcher>(static sp => sp.GetRequiredService<AwHostDispatcherAdapter>());
        services.AddSingleton<IHostDispatcherBackend>(static sp => sp.GetRequiredService<AwHostDispatcherAdapter>());

        services.AddSingleton(static sp => new AwThemeService(
            sp.GetRequiredService<ISettingsStore>(),
            sp.GetRequiredService<AwPlatformServices>().AppearancePreference,
            sp.GetService<ISystemAppearance>(),
            action => sp.GetRequiredService<AwPlatformServices>().Dispatcher.Post(action)));

        services.AddSingleton(static _ => AwThemeEffectsState.Current);
        services.AddSingleton<AwDialogCoordinator>();
        services.AddSingleton<IAwDialogService>(static sp => sp.GetRequiredService<AwDialogCoordinator>());
        services.AddSingleton<AwSidebarState>();
        services.AddSingleton(static sp => new LayoutCustomizerState(sp.GetRequiredService<ISettingsStore>()));
        services.AddSingleton<QuickJumpPaletteState>();
        services.AddSingleton<AwExplorerPanelState>();
        services.AddSingleton(static _ => new AwWarmAgentDocking());
        services.TryAddSingleton<TerminalSessionRegistry>();

        // Wave 4 live runtime bridges (100% NativeAOT-safe explicit factories, zero reflection).
        services.TryAddSingleton<IAwAgentTransportFactory>(static sp => new AwAcpAgentTransportFactory(
            sp.GetRequiredService<IAgentCatalog>(),
            sp.GetRequiredService<IAgentScanner>(),
            sp.GetRequiredService<ISettingsStore>(),
            sp.GetRequiredService<AcpLaunchResolver>(),
            sp.GetRequiredService<IAcpSessionFactory>()));

        // Reuse the DI-registered headless PluginManager, catalog, usage/price/config stores, and ChannelsModule
        // (shared directly with BotChannelRuntime) instead of constructing a second isolated 19-module stack.
        services.AddSingleton(static sp => new AwPluginRuntimeHost(
            sp.GetRequiredService<PluginPaths>(),
            sp.GetRequiredService<PluginHostInfo>(),
            sp.GetRequiredService<IPluginStateStore>(),
            sp.GetRequiredService<ISettingsStore>(),
            sp.GetRequiredService<IPluginCatalog>(),
            sp.GetRequiredService<IPluginRuntimeFactory>(),
            sp.GetRequiredService<PluginManager>(),
            sp.GetRequiredService<UsageRegistry>(),
            sp.GetRequiredService<ModelPriceCatalog>(),
            sp.GetRequiredService<PluginConfigStore>(),
            sp.GetRequiredService<ChannelsModule>(),
            sp.GetRequiredService<ISessionTelemetryService>(),
            sp.GetRequiredService<IPluginProjectContext>(),
            sp.GetRequiredService<AwThemeService>(),
            sp.GetRequiredService<AwThemeEffectsState>(),
            sp.GetRequiredService<AwExplorerPanelState>(),
            sp.GetRequiredService<AwPlatformServices>(),
            sp.GetRequiredService<AwDeferredPluginWorkbenchModule>(),
            sp.GetService<AwDeferredTextEditorBufferProvider>()));

        services.TryAddSingleton(static sp => new BotScheduleMcpServer(
            sp.GetRequiredService<IBotService>(),
            sp.GetRequiredService<BotScheduler>(),
            channelRuntime: () => sp.GetService<BotChannelRuntime>()));

        services.AddSingleton(static sp => new AwBotRuntimeBridge(
            sp.GetRequiredService<IBotService>(),
            sp.GetRequiredService<IBotStore>(),
            sp.GetService<IBotGroupService>(),
            sp.GetRequiredService<AwSidebarState>(),
            sp.GetRequiredService<AwPlatformServices>().Dispatcher,
            sp.GetService<TimeProvider>()));

        // Resolve RemoteHostRuntime (and its 38-dependency HeadlessHostWorkspace) lazily on demand so cold startup
        // skips it completely when both LAN and Relay hosting are disabled.
        services.AddSingleton(static sp => new Lazy<RemoteHostRuntime>(sp.GetRequiredService<RemoteHostRuntime>));
        services.AddSingleton(static sp => new AwRemoteHostBridge(
            sp.GetRequiredService<Lazy<RemoteHostRuntime>>(),
            sp.GetRequiredService<RemoteIdentityProvider>(),
            sp.GetRequiredService<ISettingsStore>(),
            sp.GetService<RemoteClientRuntime>(),
            sp.GetRequiredService<AwSidebarState>(),
            sp.GetRequiredService<AwPlatformServices>().Dispatcher));

        services.AddSingleton(static sp => new AwDevicePairingBridge(
            sp.GetRequiredService<AwRemoteHostBridge>(),
            sp.GetRequiredService<AwPlatformServices>().Dispatcher));

        services.AddSingleton(static sp => new AwLspHostBridge(
            settings: sp.GetRequiredService<ISettingsStore>(),
            locator: sp.GetService<IExecutableLocator>(),
            loginEnvironment: sp.GetService<ILoginEnvironment>(),
            dispatcher: sp.GetRequiredService<AwPlatformServices>().Dispatcher));

        services.AddSingleton(static sp => new AwRemoteFileWatchBridge(
            dispatcher: sp.GetRequiredService<AwPlatformServices>().Dispatcher));

        services.AddSingleton(static sp =>
        {
            var clientRuntime = sp.GetService<RemoteClientRuntime>();
            return new AwCollabBridge(
                sp.GetRequiredService<IProjectService>(),
                sp.GetRequiredService<IAgentCatalog>(),
                sp.GetRequiredService<ISettingsStore>(),
                resolveDeviceName: clientRuntime is null
                    ? null
                    : hostId => clientRuntime.Hosts.Peers
                        .FirstOrDefault(p => string.Equals(p.Id, hostId, StringComparison.Ordinal))?.Name);
        });

        // End-to-end live workbench runtime coordinator.
        services.AddSingleton(static sp => new AwWorkbenchRuntime(
            sp.GetRequiredService<IProjectService>(),
            sp.GetRequiredService<ISettingsStore>(),
            sp.GetRequiredService<IAgentCatalog>(),
            sp.GetRequiredService<AgentCustomizationService>(),
            sp.GetRequiredService<ITerminalLaunchPlanner>(),
            sp.GetRequiredService<ITerminalConnectionFactory>(),
            sp.GetRequiredService<IGitService>(),
            sp.GetRequiredService<IFileTreeService>(),
            sp.GetRequiredService<IFileAccessService>(),
            sp.GetRequiredService<IFileSearchService>(),
            sp.GetRequiredService<IAppPaths>(),
            sp.GetRequiredService<AwThemeService>(),
            sp.GetRequiredService<AwPlatformServices>(),
            sp.GetRequiredService<AwSidebarState>(),
            sp.GetRequiredService<LayoutCustomizerState>(),
            sp.GetRequiredService<QuickJumpPaletteState>(),
            sp.GetRequiredService<AwDialogCoordinator>(),
            sp.GetRequiredService<AwExplorerPanelState>(),
            sp.GetRequiredService<AwWarmAgentDocking>(),
            sp.GetService<IBotStore>(),
            sp.GetService<IUpdateService>(),
            sp.GetService<IAgentScanner>(),
            sp.GetService<AwBotRuntimeBridge>(),
            sp.GetService<AwPluginRuntimeHost>(),
            sp.GetService<AwRemoteHostBridge>(),
            sp.GetService<AwDevicePairingBridge>(),
            sp.GetService<AwLspHostBridge>(),
            sp.GetService<AwRemoteFileWatchBridge>(),
            sp.GetService<AwCollabBridge>(),
            sp.GetService<IAwAgentTransportFactory>(),
            sp.GetService<IAccountStore>(),
            sp.GetService<RelayAccess>(),
            sp.GetService<ITunnelService>(),
            sp.GetService<ISshHostCatalog>(),
            sp.GetService<ISecretStore>()));

        return services;
    }

    private static string[] ResolveBuiltinPluginRoots()
    {
        var beside = Path.Combine(AppContext.BaseDirectory, "BuiltinPlugins");
        var bundle = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Resources", "BuiltinPlugins"));
        return OperatingSystem.IsMacOS() && Directory.Exists(bundle) ? [bundle] : [beside];
    }

    private static void RegisterUpdates(IServiceCollection services)
    {
        var version = typeof(AwAppRegistration).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        string? feed = null;
        string[]? keys = null;
        var development = false;
#if DEBUG
        feed = Environment.GetEnvironmentVariable("OCTOPUS_UPDATE_FEED") is { Length: > 0 } f ? f : null;
        keys = Environment.GetEnvironmentVariable("OCTOPUS_UPDATE_PUBKEY") is { Length: > 0 } k ? [k] : null;
        version = Environment.GetEnvironmentVariable("OCTOPUS_UPDATE_VERSION") is { Length: > 0 } v ? v : version;
        development = feed is null;
#endif
        var options = new UpdateOptions
        {
            CurrentVersion = AppVersion.TryParse(version, out var current) ? current : null,
            IsDevelopment = development,
        };
        services.AddOctopusUpdates(options, feed, keys);
    }
}
