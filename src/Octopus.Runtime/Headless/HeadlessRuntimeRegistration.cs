using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.Acp;
using Octopus.Agents;
using Octopus.Agents.Providers;
using Octopus.Agents.Signals;
using Octopus.App.Activity;
using Octopus.App.Bots;
using Octopus.App.Bots.Channels;
using Octopus.App.Bots.Groups;
using Octopus.App.Bots.Remote;
using Octopus.App.Collab;
using Octopus.App.Common;
using Octopus.App.Plugins;
using Octopus.App.Remote;
using Octopus.App.Services;
using Octopus.App.Services.Workspaces;
using Octopus.Core.Agents;
using Octopus.Core.Usage;
using Octopus.FileSystem;
using Octopus.Git;
using Octopus.Platform;
using Octopus.Platform.SystemMetrics;
using Octopus.Plugins;
using Octopus.Plugins.Catalog;
using Octopus.Plugins.Runtime;
using Octopus.Plugins.Runtime.Modules;
using Octopus.Plugins.Usage;
using Octopus.Remote.Protocol;
using Octopus.Runtime.Activity;
using Octopus.Runtime.Plugins;
using Octopus.Runtime.Services;
using Octopus.Sandbox;
using Octopus.Ssh;
using Octopus.Storage;
using Octopus.Terminal;
using Octopus.Terminal.MiniPty;

namespace Octopus.Runtime.Headless;

/// <summary>
/// Options for <see cref="HeadlessRuntimeRegistration.AddOctopusHeadlessRuntime"/>.
/// </summary>
public sealed class HeadlessRuntimeOptions
{
    /// <summary>Directories scanned for built-in official plugins (e.g. IM channel bridges, agent-usage, telemetry).</summary>
    public IReadOnlyList<string> BuiltinPluginRoots { get; init; } = [];

    /// <summary>Optional delegate returning development plugin directories (e.g. from <c>OCTOPUS_DEV_PLUGINS</c>).</summary>
    public Func<IReadOnlyList<string>>? DevPluginDirectories { get; init; }
}

/// <summary>
/// Builds the <see cref="HelloMessage"/> advertised by pure headless hosts (<c>Octopus.Host</c> cloud sandboxes):
/// sets <c>TerminalBuild = null</c> so clients negotiate raw VT snapshots (<see cref="SnapshotFormats.Vt"/>) with
/// zero Avalonia, Skia, or <c>libghostty-vt</c> dependencies, while advertising full feature parity for every
/// non-UI capability (Projects, Workspaces v1/v2, ACP GUI/Mentions/SwitchAgent/Collab, Bots, Bot Groups,
/// Cross-Host Bot Groups, Plugins, IM Channels, Usage, Project Icons, SSH Tunnels, and Host Config Sync).
/// </summary>
public static class HeadlessHostHello
{
    private static string ResolveAppVersion() =>
        (Assembly.GetEntryAssembly() ?? typeof(HeadlessHostHello).Assembly).GetName().Version is { } v
            ? $"{v.Major}.{v.Minor}.{v.Build}"
            : "0.0.0";

    public static HelloMessage Build() => new()
    {
        Protocol = RemoteProtocol.Version,
        MinProtocol = RemoteProtocol.Version,
        MaxProtocol = RemoteProtocol.LatestVersion,
        AppVersion = ResolveAppVersion(),
        Capabilities =
        [
            "password-access",
            RemoteMethods.CapabilityWorkspace,
            RemoteMethods.CapabilityFiles,
            RemoteMethods.CapabilityGit,
            RemoteMethods.CapabilitySizeRelease,
            RemoteMethods.CapabilityBrowse,
            RemoteMethods.CapabilityWorkspaces,
            RemoteMethods.CapabilityWorkspacesV2,
            RemoteMethods.CapabilityAcpGui,
            RemoteMethods.CapabilityAcpV2,
            RemoteMethods.CapabilityAcpMentions,
            RemoteMethods.CapabilityAcpSwitchAgent,
            RemoteMethods.CapabilityAcpCollabCancel,
            RemoteMethods.CapabilityCollabRemote,
            RemoteMethods.CapabilityCollabStopReasons,
            RemoteMethods.CapabilityUpload,
            RemoteMethods.CapabilityAcpHistory,
            RemoteMethods.CapabilitySystemMetrics,
            RemoteMethods.CapabilitySystemSignal,
            RemoteMethods.CapabilityProcessRun,
            RemoteMethods.CapabilityProtocolV2,
            RemoteMethods.CapabilityCompression,
            RemoteMethods.CapabilityFileStream,
            RemoteMethods.CapabilityLsp,
            RemoteMethods.CapabilitySessionResume,
            RemoteMethods.CapabilityTransportQuic,
            RemoteMethods.CapabilityTransportP2p,
            RemoteMethods.CapabilityTransportMigrate,
            RemoteMethods.CapabilityProjectIcons,
            RemoteMethods.CapabilityProjectGroups,
            RemoteMethods.CapabilityBots,
            RemoteMethods.CapabilityBotGroups,
            RemoteMethods.CapabilityLlmTunnel,
            RemoteMethods.CapabilityAcpInbox,
            RemoteMethods.CapabilitySubagents,
            RemoteMethods.CapabilityUsageSummary,
            RemoteMethods.CapabilitySshTunnels,
            RemoteMethods.CapabilityHostSettings,
            RemoteMethods.CapabilityHostConfigSync,
            RemoteMethods.CapabilityBotCreateModel,
            RemoteMethods.CapabilityAgentModelDiscovery,
            RemoteMethods.CapabilityBotAvatars,
            RemoteMethods.CapabilityConditionalBotFileWrite,
            RemoteMethods.CapabilityBotWorkItems,
            RemoteMethods.CapabilityBotChannels,
            RemoteMethods.CapabilityCrossHostBotGroups,
        ],
        TerminalBuild = null,
        Transport = TransportNegotiation.CreateDefault(),
    };
}

/// <summary>
/// Registers the complete pure-.NET headless runtime container (zero Avalonia/Skia/Arc/Ghostty).
/// Hosts that execute JS plugins (such as <c>Octopus.Host</c>) replace <see cref="IPluginRuntimeFactory"/> with
/// <c>JauntPluginRuntimeFactory</c>; lighter callers (such as <c>Octopus.Cli</c>) keep the built-in no-op fallback
/// with zero Jaunt dependency.
/// </summary>
public static class HeadlessRuntimeRegistration
{
    public static IServiceCollection AddOctopusHeadlessRuntime(
        this IServiceCollection services,
        HeadlessRuntimeOptions? options = null)
    {
        options ??= new HeadlessRuntimeOptions();

        services.AddSingleton(new PathComparer(ignoreCase: OperatingSystem.IsMacOS() || OperatingSystem.IsWindows()));
        services.AddOctopusStorage();
        services.AddOctopusAgents();
        services.AddOctopusAcp();
        services.AddOctopusTerminal();
        services.AddMiniPtyTerminal();
        services.AddOctopusSandbox();
        services.AddOctopusFileSystem();
        services.AddOctopusGit();

        services.AddSingleton<ISshHostCatalog>(_ => new SshHostCatalog(SshHostCatalog.UserHome));
        services.AddSingleton<ISshHostTester, SshHostTester>();
        services.AddSingleton<RemoteFiles>();
        services.AddSingleton<ISharedConnection>(sp => sp.GetRequiredService<RemoteFiles>());
        services.AddSingleton<IProcessHost, ProcessHost>();
        services.AddSingleton<ILocalPorts, LocalPorts>();
        services.AddSingleton<IProjectService, ProjectService>();
        services.AddSingleton<IHeadlessIconReader, HeadlessProjectIconReader>();
        services.AddSingleton<IGitHubTaskProvider, GhCliTaskProvider>();
        services.AddSingleton<IItemLaunchService, ItemLaunchService>();
        services.AddSingleton<ITunnelService>(sp => new TunnelService(
            sp.GetRequiredService<IProcessHost>(),
            sp.GetRequiredService<ILocalPorts>(),
            sp.GetRequiredService<IProjectService>(),
            Path.Combine(sp.GetRequiredService<IAppPaths>().CacheDirectory, "tunnel-processes"),
            runner: sp.GetRequiredService<IProcessRunner>(),
            shared: sp.GetRequiredService<ISharedConnection>()));

        services.AddSingleton<RemoteIdentityProvider>();
        services.AddSingleton<RelayAccess>();
        services.AddSingleton<CoWorkIntegrationService>();
        services.AddSingleton<ICoWorkIntegrationState>(sp => sp.GetRequiredService<CoWorkIntegrationService>());
        services.AddSingleton<ICoWorkWalletService>(sp => sp.GetRequiredService<CoWorkIntegrationService>());
        services.AddSingleton<ICoWorkProviderBridge>(sp => sp.GetRequiredService<CoWorkIntegrationService>());
        services.AddSingleton<RemoteClientRuntime>();

        // Activity, telemetry & subagents
        services.AddSingleton<IItemActivityService>(sp => new ItemActivityService(
            sp.GetRequiredService<IProjectService>(),
            sp.GetRequiredService<IAgentCatalog>(),
            sp.GetService<ISignalHub>(),
            () => sp.GetService<IBotService>()));
        services.AddSingleton<IAgentLifecycleEventService>(sp => new AgentLifecycleEventService(
            sp.GetRequiredService<ILifecycleEventStore>(),
            sp.GetRequiredService<IProjectService>(),
            sp.GetService<IItemActivityService>(),
            sp.GetService<ISignalHub>(),
            sp.GetService<TimeProvider>()));
        services.AddSingleton<ISessionTelemetryService, SessionTelemetryService>();
        services.AddSingleton<ISubagentService, SubagentService>();
        services.AddSingleton(sp => new SleepPreventionService(
            sp.GetService<ISleepInhibitor>() ?? new NoSleepInhibitor(),
            sp.GetRequiredService<ISettingsStore>(),
            sp.GetRequiredService<IItemActivityService>(),
            sp.GetRequiredService<IProjectService>(),
            sp.GetService<ISubagentService>(),
            () => sp.GetService<IBotService>()));

        // System metrics & multi-device services
        services.AddSingleton<ILocalSystemMetricsCollector, LocalSystemMetricsCollector>();
        services.AddSingleton(sp => new SshSystemMetricsCollector(
            sp.GetRequiredService<IProcessRunner>(),
            () => sp.GetRequiredService<RemoteFiles>().SharedOptions));

        // Plugin catalog, usage registry, non-UI host modules, and MCP gateway
        services.AddOctopusPlugins(ResolveAppSemanticVersion(), new PluginCatalogOptions
        {
            BuiltinRoots = options.BuiltinPluginRoots,
            DevDirectories = options.DevPluginDirectories ?? (static () => []),
        });
        services.TryAddSingleton<IPluginRuntimeFactory, DisabledPluginRuntimeFactory>();
        services.AddSingleton<UsageRegistry>();
        services.AddSingleton<IUsageBudgetGuard>(sp =>
        {
            var settings = sp.GetRequiredService<ISettingsStore>();
            var projects = sp.GetService<IProjectService>();
            var guard = new UsageBudgetGuard(
                settings.Current.UsageBudget,
                projectKeyResolver: projects is null ? null : projects.ProjectKeyOf);
            settings.Changed += (_, _) => guard.UpdateSettings(settings.Current.UsageBudget);
            projects?.Changed += (_, e) =>
            {
                if (e.Kind == ProjectChangeKind.Projects && e.PreviousPath is not null)
                {
                    guard.ReevaluateProjectKeys();
                }
            };
            return guard;
        });
        services.AddSingleton<ModelPriceCatalog>(sp => new ModelPriceCatalog(sp.GetRequiredService<PluginPaths>()));
        services.AddSingleton<PluginConfigStore>();
        services.AddSingleton<IAgentDefinitionSource, PluginAgentSource>();
        services.AddSingleton<HeadlessProjectContext>();
        services.AddSingleton<IPluginProjectContext>(sp => sp.GetRequiredService<HeadlessProjectContext>());
        services.AddSingleton<AppDeviceContext>();
        services.AddSingleton<IPluginDeviceContext>(sp => sp.GetRequiredService<AppDeviceContext>());
        services.AddSingleton<IPluginRemoteAgentCatalog, AppRemoteAgentCatalog>();
        services.AddSingleton<IPluginSystemService, AppPluginSystemService>();
        services.AddSingleton<IPluginConsent, HeadlessPluginConsent>();

        services.AddSingleton<IPluginApiModule, EnvModule>();
        services.AddSingleton<IPluginApiModule, StorageModule>();
        services.AddSingleton<IPluginApiModule, SecretsModule>();
        services.AddSingleton<IPluginApiModule, ConfigModule>();
        services.AddSingleton<IPluginApiModule, UsageModule>();
        services.AddSingleton<IPluginApiModule, ModelPricesModule>();
        services.AddSingleton<IPluginApiModule, ProjectsModule>();
        services.AddSingleton<IPluginApiModule, DevicesModule>();
        services.AddSingleton<IPluginApiModule, SystemMetricsModule>();
        services.AddSingleton<IPluginApiModule, GitModule>();
        services.AddSingleton<IPluginApiModule, AgentsListModule>();
        services.AddSingleton(sp => new ProcessModule(
            sp.GetRequiredService<IExecutableLocator>(),
            sp.GetRequiredService<ILoginEnvironment>(),
            sp.GetService<IPluginSystemService>(),
            sp.GetService<ManagedBinaryManager>())
        {
            WorkingDirectoryCheck = (_, cwd) =>
                PluginWorkingDirectoryPolicy.IsWithinLocalProjectOrWorktrees(sp.GetRequiredService<IPluginProjectContext>().Current, cwd),
        });
        services.AddSingleton<IPluginApiModule>(sp => sp.GetRequiredService<ProcessModule>());
        services.AddSingleton<IPluginApiModule, NetModule>();
        services.AddSingleton<ChannelsModule>();
        services.AddSingleton<IPluginApiModule>(sp => sp.GetRequiredService<ChannelsModule>());
        services.AddSingleton<MediaModule>();
        services.AddSingleton<IPluginApiModule>(sp => sp.GetRequiredService<MediaModule>());
        services.AddSingleton<IPluginApiModule, SocketModule>();
        services.AddSingleton<IPluginApiModule, CryptoModule>();
        services.AddSingleton<FsModule>();
        services.AddSingleton<IPluginApiModule>(sp => sp.GetRequiredService<FsModule>());
        services.AddSingleton<IPluginApiModule, AgentSignalsModule>();

        services.AddSingleton(sp => new PluginManager(
            sp.GetRequiredService<IPluginCatalog>(),
            sp.GetRequiredService<IPluginStateStore>(),
            sp.GetRequiredService<IPluginRuntimeFactory>(),
            sp.GetServices<IPluginApiModule>(),
            sp.GetRequiredService<PluginPaths>(),
            consent: sp.GetRequiredService<IPluginConsent>()));
        services.AddSingleton<PluginMcpServer>();
        services.AddSingleton<IPluginMcpAttachmentPlanner>(sp => sp.GetRequiredService<PluginMcpServer>());

        // Multi-agent collaboration MCP gateway & CLI injector
        services.AddSingleton<CollabMcpServer>();
        services.AddSingleton<CollabCliMcpInjector>();
        services.AddSingleton<ICollabCliAttachmentPlanner>(sp => sp.GetRequiredService<CollabCliMcpInjector>());
        services.AddSingleton(sp => new HeadlessCollabHandler(
            sp.GetRequiredService<IProjectService>(),
            sp.GetRequiredService<IAgentCatalog>(),
            sp.GetRequiredService<IAgentScanner>(),
            sp.GetRequiredService<ISettingsStore>(),
            () => sp.GetService<IRuntimeSessionHost>()));

        // Bots, Bot Groups (local + cross-host), Bot Scheduler, IM Channels, and Bot Schedule MCP server
        services.AddSingleton<BotHomeManager>();
        services.AddSingleton<BotConnectorRuntime>();
        services.AddSingleton<IBotService>(sp => new BotService(
            sp.GetRequiredService<IBotStore>(),
            sp.GetRequiredService<IAgentCatalog>(),
            sp.GetRequiredService<IAgentScanner>(),
            sp.GetRequiredService<ISettingsStore>(),
            sp.GetRequiredService<PathComparer>(),
            sp.GetRequiredService<BotHomeManager>(),
            sp.GetService<IItemActivityService>(),
            sp.GetService<BotConnectorRuntime>(),
            () => sp.GetService<IRuntimeSessionHost>()));
        services.AddSingleton<RemoteBotGroupRuntime>();
        services.AddSingleton<IBotGroupRemoteRuntime>(sp => sp.GetRequiredService<RemoteBotGroupRuntime>());
        services.AddSingleton<IBotGroupService>(sp => new BotGroupService(
            sp.GetRequiredService<IBotGroupStore>(),
            sp.GetRequiredService<IBotService>(),
            () => sp.GetService<IRuntimeSessionHost>(),
            sp.GetService<IBotGroupRemoteRuntime>()));
        services.AddSingleton(sp => new BotScheduler(
            sp.GetRequiredService<IBotService>(),
            () => sp.GetService<IRuntimeSessionHost>(),
            channelRuntime: () => sp.GetService<BotChannelRuntime>()));
        services.AddSingleton(sp => new BotChannelRuntime(
            sp.GetRequiredService<IBotService>(),
            sp.GetRequiredService<IBotChannelStore>(),
            sp.GetRequiredService<ISecretStore>(),
            sp.GetRequiredService<PluginManager>(),
            sp.GetRequiredService<IPluginCatalog>(),
            sp.GetRequiredService<ChannelsModule>(),
            sp.GetRequiredService<MediaModule>(),
            () => sp.GetService<IRuntimeSessionHost>(),
            groups: () => sp.GetService<IBotGroupService>()));
        services.AddSingleton(sp => new BotScheduleMcpServer(
            sp.GetRequiredService<IBotService>(),
            sp.GetRequiredService<BotScheduler>(),
            channelRuntime: () => sp.GetService<BotChannelRuntime>()));

        // Project-level scheduled tasks
        services.AddSingleton(sp => new HeadlessProjectScheduler(
            sp.GetRequiredService<IProjectScheduleStore>(),
            sp.GetRequiredService<IProjectService>(),
            sp.GetRequiredService<IAgentCatalog>(),
            () => sp.GetService<IRuntimeSessionHost>()));

        // Headless ACP manager, session host, workspace, and Relay host runtime
        services.AddSingleton(sp => new HeadlessAcpManager(
            sp.GetRequiredService<ISettingsStore>(),
            sp.GetRequiredService<IAgentCatalog>(),
            sp.GetRequiredService<IAgentBackendResolver>(),
            sp.GetRequiredService<Octopus.Agents.Mcp.McpConfigInjector>(),
            sp.GetRequiredService<Octopus.Acp.Process.AcpLaunchResolver>(),
            sp.GetRequiredService<Octopus.Acp.Process.IAcpSessionFactory>(),
            sp.GetService<Octopus.Core.Projects.ITeamConfigService>(),
            bots: () => sp.GetService<IBotService>(),
            botScheduleMcp: () => sp.GetService<BotScheduleMcpServer>(),
            pluginMcp: () => sp.GetService<PluginMcpServer>(),
            collabMcp: () => sp.GetService<CollabMcpServer>(),
            telemetry: sp.GetService<ISessionTelemetryService>()));

        services.AddSingleton<IRuntimeSessionHost>(sp =>
        {
            var workspace = sp.GetRequiredService<HeadlessHostWorkspace>();
            return new HeadlessSessionHost(
                sp.GetRequiredService<HeadlessAcpManager>(),
                sp.GetRequiredService<IAgentScanner>(),
                workspace.IsAttachmentPathAllowed,
                workspace.CaptureTerminalForRelease,
                workspace.IsTerminalRunning);
        });

        services.AddSingleton<HeadlessHostWorkspace>();
        services.AddSingleton<IHostWorkspaceRuntime>(sp => sp.GetRequiredService<HeadlessHostWorkspace>());
        services.AddSingleton<RemoteHostRuntime>(sp => new RemoteHostRuntime(
            sp.GetRequiredService<ISettingsStore>(),
            sp.GetRequiredService<RemoteIdentityProvider>(),
            sp.GetRequiredService<IHostWorkspaceRuntime>(),
            sp.GetService<RelayAccess>(),
            hello: HeadlessHostHello.Build(),
            isDark: static () => true,
            appNapInhibitor: sp.GetService<IAppNapInhibitor>()));
        services.AddSingleton<HeadlessRuntimeBootstrapper>();

        return services;
    }

    private static SemanticVersion ResolveAppSemanticVersion()
    {
        var assembly = Assembly.GetEntryAssembly() ?? typeof(HeadlessRuntimeRegistration).Assembly;
        var info = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (SemanticVersion.TryParse(info, out var parsed))
        {
            return parsed;
        }
        return assembly.GetName().Version is { } v
            ? new SemanticVersion(v.Major, v.Minor, Math.Max(0, v.Build))
            : new SemanticVersion(0, 0, 0);
    }

    /// <summary>
    /// Fallback <see cref="IPluginRuntimeFactory"/> used when a headless host (such as <c>Octopus.Cli</c>) does not
    /// bundle the Jaunt JS engine. <c>Octopus.Host</c> replaces this with <c>JauntPluginRuntimeFactory</c>.
    /// </summary>
    private sealed class DisabledPluginRuntimeFactory : IPluginRuntimeFactory
    {
        public IPluginRuntime Create() => new DisabledPluginRuntime();

        private sealed class DisabledPluginRuntime : IPluginRuntime
        {
            public PluginRuntimeStats Stats { get; } = new(0, 0, 0, 0);
            public bool IsFaulted => true;

            public Task StartAsync(PluginRuntimeOptions options, IPluginRuntimeSink sink, CancellationToken cancellationToken = default) =>
                throw new PluginLoadException("JavaScript plugin runtime is not enabled on this host.");

            public void Post(in PluginInbound message) { }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
