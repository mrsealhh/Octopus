using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.Acp;
using Octopus.Agents;
using Octopus.App.Bots;
using Octopus.App.Common;
using Octopus.App.Services;
using Octopus.Cli.Runtime;
using Octopus.Runtime.Headless;
using Octopus.Runtime.Import;
using Octopus.FileSystem;
using Octopus.Git;
using Octopus.Platform;
using Octopus.Storage;
using Octopus.Terminal;
using Octopus.Terminal.MiniPty;
using Octopus.Updates;
#if !OCTOPUS_CLI_WINDOWS_ONLY && !OCTOPUS_CLI_LINUX_ONLY
using Octopus.Platform.MacOS;
#endif
#if !OCTOPUS_CLI_MACOS_ONLY && !OCTOPUS_CLI_WINDOWS_ONLY
using Octopus.Platform.Linux;
#endif
#if !OCTOPUS_CLI_MACOS_ONLY && !OCTOPUS_CLI_LINUX_ONLY
using Octopus.Platform.Windows;
#endif

namespace Octopus.Cli;

/// <summary>
/// Pure .NET composition root for <c>octopus</c> CLI. Registers ONLY non-UI services (never Avalonia, Skia, Arc,
/// Jaunt, or SQLite-backed SessionStatsStore) so NativeAOT trims the binary to minimal size.
/// </summary>
internal sealed class CliContext : IAsyncDisposable
{
    private readonly ServiceProvider _services;

    private CliContext(ServiceProvider services, CliGlobalOptions global, TextWriter? stdout = null, TextWriter? stderr = null)
    {
        _services = services;
        Global = global;
        Output = new CliOutput(global, stdout, stderr);
    }

    public CliGlobalOptions Global { get; }
    public CliOutput Output { get; }
    public IAppPaths Paths => _services.GetRequiredService<IAppPaths>();
    public ISettingsStore Settings => _services.GetRequiredService<ISettingsStore>();
    public IProjectStore Projects => _services.GetRequiredService<IProjectStore>();
    public IProjectService ProjectService => _services.GetRequiredService<IProjectService>();
    public IExternalImportService ExternalImport => _services.GetRequiredService<IExternalImportService>();
    public IProjectScheduleStore Schedules => _services.GetRequiredService<IProjectScheduleStore>();
    public ISecretStore Secrets => _services.GetRequiredService<ISecretStore>();
    public IShellResolver Shells => _services.GetRequiredService<IShellResolver>();
    public ILoginEnvironment LoginEnvironment => _services.GetRequiredService<ILoginEnvironment>();
    public IAgentCatalog AgentCatalog => _services.GetRequiredService<IAgentCatalog>();
    public IAgentScanner AgentScanner => _services.GetRequiredService<IAgentScanner>();
    public CliIdentityProvider Identity => _services.GetRequiredService<CliIdentityProvider>();
    public CliRelayAccess Relay => _services.GetRequiredService<CliRelayAccess>();
    public CliClientConnections ClientConnections => _services.GetRequiredService<CliClientConnections>();
    public HeadlessHostWorkspace HostWorkspace => _services.GetRequiredService<HeadlessHostWorkspace>();
    public HeadlessHostRuntime HostRuntime => _services.GetRequiredService<HeadlessHostRuntime>();
    public IUpdateFeed UpdateFeed => _services.GetRequiredService<IUpdateFeed>();
    public UpdateDownloader UpdateDownloader => _services.GetRequiredService<UpdateDownloader>();

    public static CliContext Build(CliGlobalOptions global, TextWriter? stdout = null, TextWriter? stderr = null)
    {
        var services = new ServiceCollection();
        RegisterPlatform(services, global.DataDirectory);

        // Register only JSON-backed stores (deliberately omitting SQLite SessionStatsStore to keep NativeAOT lean).
        services.AddSingleton(new PathComparer(ignoreCase: OperatingSystem.IsMacOS() || OperatingSystem.IsWindows()));
        services.AddSingleton<IProjectStore, JsonProjectStore>();
        services.AddSingleton<IProjectService, ProjectService>();
        services.AddSingleton<IBotStore, JsonBotStore>();
        services.AddSingleton<BotHomeManager>();
        services.AddSingleton<IBotService, BotService>();
        services.AddSingleton<IProjectScheduleStore>(sp => new JsonProjectScheduleStore(sp.GetRequiredService<IAppPaths>(), enableWatcher: false));
        services.AddSingleton<ISettingsStore, JsonSettingsStore>();
        services.AddSingleton<IAccountStore, JsonAccountStore>();
        services.AddSingleton<IProviderStore, JsonProviderStore>();
        services.AddSingleton<IConfigBackupService, ConfigBackupService>();
        services.AddSingleton<IFileTreeService, FileTreeService>();
        services.AddSingleton<IGitService, GitService>();
        services.AddSingleton<IExternalImportService>(sp => new ExternalImportService(
            sp.GetRequiredService<IProjectService>(),
            sp.GetRequiredService<ISettingsStore>(),
            sp.GetRequiredService<IExternalToolPaths>(),
            sp.GetRequiredService<PathComparer>(),
            sp.GetRequiredService<IGitService>(),
            sp.GetRequiredService<IBotService>(),
            sp.GetService<TimeProvider>()));
        services.AddOctopusAgents();
        services.AddOctopusAcp();
        services.AddOctopusTerminal();
        services.AddMiniPtyTerminal();

        services.AddSingleton<CliIdentityProvider>();
        services.AddSingleton(sp => new CliRelayAccess(
            sp.GetRequiredService<ISettingsStore>(),
            sp.GetRequiredService<ISecretStore>(),
            sp.GetRequiredService<IAppPaths>(),
            sp.GetRequiredService<CliIdentityProvider>(),
            global.ServerUrl));
        services.AddSingleton<CliClientConnections>();
        services.AddSingleton<HeadlessAcpManager>();
        services.AddSingleton<HeadlessHostWorkspace>();
        services.AddSingleton<HeadlessHostRuntime>();

        var updateUrl = string.IsNullOrWhiteSpace(global.ServerUrl)
            ? UpdateEndpoints.UpdateCheckUrl
            : $"{global.ServerUrl.TrimEnd('/')}/v1/updates/check";
        services.AddOctopusUpdates(
            new UpdateOptions { CurrentVersion = CliBuildInfo.CurrentVersion, IsDevelopment = false },
            releasesUrl: updateUrl);

        var provider = services.BuildServiceProvider();
        provider.GetRequiredService<ISettingsStore>().Load();
        return new CliContext(provider, global, stdout, stderr);
    }

    private static void RegisterPlatform(IServiceCollection services, string? dataDirOverride)
    {
#if OCTOPUS_CLI_MACOS_ONLY
        services.AddMacOSPlatform();
#elif OCTOPUS_CLI_WINDOWS_ONLY
        services.AddWindowsPlatform();
#elif OCTOPUS_CLI_LINUX_ONLY
        services.AddLinuxPlatform();
#else
        if (OperatingSystem.IsMacOS())
        {
            services.AddMacOSPlatform();
        }
        else if (OperatingSystem.IsWindows())
        {
            services.AddWindowsPlatform();
        }
        else
        {
            services.AddLinuxPlatform();
        }
#endif

        WrapSecretStoreWithFallback(services);

        var isolated = !string.IsNullOrWhiteSpace(dataDirOverride)
            ? new FixedAppPaths(Path.GetFullPath(dataDirOverride))
            : FixedAppPaths.FromEnvironment();
        if (isolated is not null)
        {
            services.Replace(ServiceDescriptor.Singleton<IAppPaths>(isolated));
            services.Replace(ServiceDescriptor.Singleton<ISecretStore>(new FileSecretStore(isolated)));
        }
    }

    private static void WrapSecretStoreWithFallback(IServiceCollection services)
    {
        var os = services.LastOrDefault(d => d.ServiceType == typeof(ISecretStore));
        if (os?.ImplementationFactory is not { } create) return;
        services.Replace(ServiceDescriptor.Singleton<ISecretStore>(sp =>
            new FallbackSecretStore((ISecretStore)create(sp), new FileSecretStore(sp.GetRequiredService<IAppPaths>()))));
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync().ConfigureAwait(false);
    }
}
