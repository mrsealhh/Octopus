using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.Agents.Providers;
using Octopus.App.Remote;
using Octopus.App.Services;
using Octopus.Platform;
using Octopus.Plugins.Jaunt;
using Octopus.Plugins.Runtime;
using Octopus.Remote.Relay;
using Octopus.Runtime.Diagnostics;
using Octopus.Runtime.Headless;
using Octopus.Storage;

namespace Octopus.Host;

/// <summary>
/// Pure .NET headless Octopus host for cloud sandboxes (design/cloud/01 §4): runs on <c>Octopus.Runtime</c> with
/// zero Avalonia, Skia, Arc, or GUI dependencies, enrolls with <c>OCTOPUS_ENROLL_TOKEN</c> when needed, and keeps
/// the standing relay host connection alive until SIGTERM/SIGINT.
/// </summary>
internal static class Program
{
    public static int Main(string[] args)
    {
        _ = args;
        var options = CloudHostOptions.FromEnvironment();
        var resolvedPaths = CloudDataMigration.ResolvePaths(options);
        var logDirectory = CrashLogCore.ResolveLogDirectory(resolvedPaths.StateDirectory);
        CrashLogCore.Install(logDirectory, out _);

        using var cts = new CancellationTokenSource();
        using var sigTerm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
        {
            ctx.Cancel = true;
            cts.Cancel();
        });
        using var sigInt = PosixSignalRegistration.Create(PosixSignal.SIGINT, ctx =>
        {
            ctx.Cancel = true;
            cts.Cancel();
        });
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        ServiceProvider? services = null;
        try
        {
            Console.WriteLine("[octopus-host] booting pure headless runtime...");
            using var bootValidation = CloudHostBootValidation.Load(
                Environment.GetEnvironmentVariable("OCTOPUS_RUNTIME_DIR") ?? "/var/lib/octopus/runtime",
                Environment.GetEnvironmentVariable("OCTOPUS_BAKED_HOST_DIR") ?? "/opt/octopus-host",
                CloudHostUpdater.ResolveCurrentVersion(), resolvedPaths.RemoteDirectory, options.DataDirectory);
            // Exit 75 also works on already deployed supervisors, which cannot be replaced by a host-only update.
            bootValidation.Start(() => Environment.Exit(CloudHostUpdater.HotReloadExitCode));
            services = BuildHostServices(options, resolvedPaths with { RemoteDirectory = bootValidation.RemoteDirectory });

            using var deviceTrust = new AccountDeviceTrust(services.GetRequiredService<RelayAccess>());
            var hotReloadRequested = 0;

            var exitCode = 0;
            try
            {
                StartHostAsync(
                    services,
                    options,
                    deviceTrust,
                    bootValidation,
                    () =>
                    {
                        Interlocked.Exchange(ref hotReloadRequested, 1);
                        cts.Cancel();
                    },
                    cts.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                CrashLogCore.WriteCrash("Octopus.Host.StartHostAsync", ex, isTerminating: true, directory: logDirectory);
                exitCode = 1;
            }

            Console.WriteLine("[octopus-host] shutting down...");
            ShutdownHost(services);
            return Volatile.Read(ref hotReloadRequested) == 1 ? CloudHostUpdater.HotReloadExitCode : exitCode;
        }
        catch (Exception ex)
        {
            CrashLogCore.WriteCrash("Octopus.Host.Main", ex, isTerminating: true, directory: logDirectory);
            if (services is not null)
            {
                ShutdownHost(services);
            }
            return 1;
        }
    }

    private static ServiceProvider BuildHostServices(CloudHostOptions options, CloudDataMigration.ResolvedCloudPaths resolvedPaths)
    {
        var services = new ServiceCollection();
        AddCurrentPlatform(services);
        services.AddOctopusHeadlessRuntime(new HeadlessRuntimeOptions
        {
            BuiltinPluginRoots = [Path.Combine(AppContext.BaseDirectory, "BuiltinPlugins")],
            DevPluginDirectories = static () => (Environment.GetEnvironmentVariable("OCTOPUS_DEV_PLUGINS") ?? "")
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
        });
        services.Replace(ServiceDescriptor.Singleton<IPluginRuntimeFactory, JauntPluginRuntimeFactory>());
        ConfigureCloudOverrides(services, options, resolvedPaths);
        var provider = services.BuildServiceProvider();
        provider.GetRequiredService<ISettingsStore>().Load();
        provider.GetRequiredService<IPluginStateStore>().Load();
        return provider;
    }

    private static void AddCurrentPlatform(IServiceCollection services)
    {
#if OCTOPUS_HOST_LINUX_ONLY
        Octopus.Platform.Linux.LinuxPlatformServiceCollectionExtensions.AddLinuxPlatform(services);
#elif OCTOPUS_HOST_MACOS_ONLY
        Octopus.Platform.MacOS.MacOSPlatformServiceCollectionExtensions.AddMacOSPlatform(services);
#elif OCTOPUS_HOST_WINDOWS_ONLY
        Octopus.Platform.Windows.WindowsPlatformServiceCollectionExtensions.AddWindowsPlatform(services);
#else
        if (OperatingSystem.IsMacOS())
        {
            Octopus.Platform.MacOS.MacOSPlatformServiceCollectionExtensions.AddMacOSPlatform(services);
        }
        else if (OperatingSystem.IsWindows())
        {
            Octopus.Platform.Windows.WindowsPlatformServiceCollectionExtensions.AddWindowsPlatform(services);
        }
        else
        {
            Octopus.Platform.Linux.LinuxPlatformServiceCollectionExtensions.AddLinuxPlatform(services);
        }
#endif
    }

    internal static void ConfigureCloudOverrides(
        IServiceCollection services, CloudHostOptions options, CloudDataMigration.ResolvedCloudPaths? resolvedPaths = null)
    {
        if (!string.IsNullOrWhiteSpace(options.DataDirectory)
            || !string.IsNullOrWhiteSpace(options.StateDirectory)
            || !string.IsNullOrWhiteSpace(options.IdentityDirectory)
            || !string.IsNullOrWhiteSpace(options.MachineId))
        {
            var resolved = resolvedPaths ?? CloudDataMigration.ResolvePaths(options);
            var migrated = CloudDataMigration.MigrateLegacyDataIfNeeded(resolved);
            if (migrated > 0)
            {
                Console.WriteLine($"[octopus-host] migrated {migrated} persistent data item(s) to {resolved.DataDirectory}");
            }
            services.Replace(ServiceDescriptor.Singleton<IAppPaths>(_ =>
                new CloudAppPaths(resolved.DataDirectory, resolved.CacheDirectory, resolved.RemoteDirectory)));
        }

        // Containers have no OS keyring (D-Bus/libsecret); keep remote identity/session files under
        // <RemoteDirectory>/ and persist provider/MCP/other secrets in 0600 <DataDirectory>/secrets.json.
        services.Replace(ServiceDescriptor.Singleton<ISecretStore>(sp => new CloudSecretStore(sp.GetRequiredService<IAppPaths>())));
    }

    private static async Task StartHostAsync(
        IServiceProvider services,
        CloudHostOptions options,
        AccountDeviceTrust deviceTrust,
        CloudHostBootValidation bootValidation,
        Action requestHotReload,
        CancellationToken cancellationToken)
    {
        var paths = services.GetRequiredService<IAppPaths>();
        var settings = services.GetRequiredService<ISettingsStore>();
        var relay = services.GetRequiredService<RelayAccess>();
        var cowork = services.GetRequiredService<CoWorkIntegrationService>();
        var providers = services.GetRequiredService<IModelProviderService>();
        var workspace = services.GetRequiredService<HeadlessHostWorkspace>();
        var hostRuntime = services.GetRequiredService<RemoteHostRuntime>();
        var projects = services.GetRequiredService<IProjectService>();
        var bootstrapper = services.GetRequiredService<HeadlessRuntimeBootstrapper>();
        using var updater = new CloudHostUpdater(options, hostRuntime, requestHotReload);

        // Seed standard shell init files when a fresh persistent volume is mounted over /home/octo so bash login shells
        // source ~/.bashrc (where manual CLI installers typically append PATH exports).
        EnsureShellProfileFiles();

        // Cloud hosts default to GUI (ACP) conversations; personal cloud hosts default to full-access permissions on
        // initial provisioning, whereas team cloud hosts keep Default permission so Team Enforced Policy governs.
        ApplyFirstBootAgentDefaultsIfNeeded(settings, paths.DataDirectory, isTeamHost: options.TeamMode);

        // Fast-path init: load projects, bots, bot groups, and cached agent scan without blocking on CLI --version probes,
        // provision a default ~/workspace project on brand-new cloud machines, and start local signal/MCP listeners so
        // Relay connects immediately while full agent scanning & plugin activation run concurrently in the background.
        // Capture the bots registry existence before initialization: orphan recovery must only run when the registry
        // itself was lost, otherwise bots the user deliberately deleted would resurrect on every host restart.
        var botsRegistryExisted = File.Exists(Path.Combine(paths.DataDirectory, "bots.json"));
        await workspace.InitializeAsync(deferAgentScan: true, cancellationToken).ConfigureAwait(false);
        var recoveredBots = CloudDataMigration.RecoverOrphanedBotHomes(
            services.GetRequiredService<IBotStore>(),
            services.GetRequiredService<Octopus.App.Bots.BotHomeManager>(),
            botsRegistryExisted);
        if (recoveredBots > 0)
        {
            Console.WriteLine($"[octopus-host] recovered {recoveredBots} orphaned bot definition(s) from ~/.octopus/bots/");
        }
        await EnsureDefaultWorkspaceProjectAsync(projects, options.TeamId).ConfigureAwait(false);
        bootstrapper.StartCoreServices();

        // Wire trust policy and logging before touching relay/settings so background relay activation triggered by
        // RelayAccess.Changed never accepts peers without AutoTrustPeer configured.
        if (options.TrustAccountDevices && !options.TeamMode)
        {
            hostRuntime.AutoTrustPeer = deviceTrust.IsTrustedAsync;
        }

        hostRuntime.RelayTeamMemberRevoked += (teamId, accountId) =>
        {
            Console.WriteLine($"[octopus-host] team member revoked: team={teamId} account={accountId}");
        };

        hostRuntime.RelayDeviceRemoved += deviceId =>
        {
            deviceTrust.Invalidate();
            Console.WriteLine($"[octopus-host] account device removed: revoking {deviceId}");
            if (hostRuntime.Service is { } activeService)
            {
                _ = activeService.RevokeAsync(deviceId);
            }
        };

        hostRuntime.RelayIdleWarning += seconds =>
        {
            Console.WriteLine($"[octopus-host] idle hibernation warning: {seconds}s remaining");
        };

        void ConfirmRelayConnection()
        {
            if (hostRuntime.RelayState == RelayLinkState.Online && bootValidation.ConfirmOnline(hostRuntime.Service?.Identity.Id))
            {
                updater.MarkBootHealthy();
            }
        }

        hostRuntime.Changed += () =>
        {
            Console.WriteLine($"[octopus-host] relay state={hostRuntime.RelayState?.ToString() ?? "off"} error={hostRuntime.RelayError ?? "none"}");
            ConfirmRelayConnection();
        };
        ConfirmRelayConnection();

        hostRuntime.RelayHostUpdateRequested += request =>
        {
            _ = Task.Run(() => updater.ApplyUpdateAsync(request, cancellationToken), CancellationToken.None);
        };

        // Apply cloud host presets before connecting.
        if (!string.IsNullOrWhiteSpace(options.RelayUrl))
        {
            await relay.SetUrlAsync(options.RelayUrl).ConfigureAwait(false);
        }

        settings.Update(s =>
        {
            s.Remote.LanEnabled = options.LanEnabled;
            s.Remote.RelayHostEnabled = true;
            if (!string.IsNullOrWhiteSpace(options.DeviceName))
            {
                s.Remote.DeviceName = options.DeviceName;
            }
        });
        settings.Flush();

        await relay.LoadAsync().ConfigureAwait(false);
        var usable = await EnsureSessionUsableAsync(relay, options, cancellationToken).ConfigureAwait(false);
        if (!usable && !bootValidation.IsPending && !string.IsNullOrWhiteSpace(options.EnrollToken))
        {
            await EnrollWithRetryAsync(relay, options, cancellationToken).ConfigureAwait(false);
        }

        // Team shared cloud hosts MUST NOT sync the owner's personal CoWork wallet; they route through TeamGatewayLoopbackProxy.
        if (!options.TeamMode)
        {
            var coworkSyncTask = SyncCoWorkProvidersWithRetryAsync(cowork, providers, cancellationToken);
            if (relay.Account is not null && !HasSyncedCoWorkProviders(providers))
            {
                await Task.WhenAny(coworkSyncTask, Task.Delay(TimeSpan.FromSeconds(3), cancellationToken)).ConfigureAwait(false);
            }
        }

        if (!string.IsNullOrWhiteSpace(options.AccessPassword) && !options.TeamMode)
        {
            await hostRuntime.ChangeAccessPasswordAsync(options.AccessPassword, revokeOld: false).ConfigureAwait(false);
        }

        var service = await hostRuntime.GetAsync().ConfigureAwait(false);
        Octopus.Remote.Host.HostTeamAuthenticator? teamAuthenticator = null;
        Octopus.Remote.Host.TeamGatewayLoopbackProxy? teamProxy = null;
        Octopus.Remote.Host.HostAuditCollector? auditCollector = null;
        TeamConfigSyncService? teamConfigSync = null;
        Action<string, string?>? onPolicyHashObserved = null;
        try
        {
            if (options.TeamMode)
            {
                Uri? signingKeysUri = null;
                if (!string.IsNullOrWhiteSpace(options.SigningKeysUrl) && Uri.TryCreate(options.SigningKeysUrl, UriKind.Absolute, out var explicitUri))
                {
                    signingKeysUri = explicitUri;
                }
                else if (!string.IsNullOrWhiteSpace(options.ServerUrl) && Uri.TryCreate(options.ServerUrl.TrimEnd('/') + "/v1/teams/signing-keys", UriKind.Absolute, out var derivedUri))
                {
                    signingKeysUri = derivedUri;
                }

                teamAuthenticator = new Octopus.Remote.Host.HostTeamAuthenticator(service.Identity.Id, options.TeamId, signingKeysUri);
                await teamAuthenticator.RefreshSigningKeysAsync(force: true, cancellationToken).ConfigureAwait(false);
                hostRuntime.TeamAuthenticator = teamAuthenticator;

                Uri? serverUri = null;
                if (!string.IsNullOrWhiteSpace(options.ServerUrl)
                    && Uri.TryCreate(options.ServerUrl, UriKind.Absolute, out var parsedServerUri))
                {
                    serverUri = parsedServerUri;
                }

                if (!string.IsNullOrWhiteSpace(options.TeamId) && serverUri is not null)
                {
                    teamProxy = new Octopus.Remote.Host.TeamGatewayLoopbackProxy(serverUri, options.TeamId, options.MachineId);
                    teamProxy.EnsureStarted();
                    var spoolPath = Path.Combine(paths.DataDirectory, "audit-spool.jsonl");
                    auditCollector = new Octopus.Remote.Host.HostAuditCollector(
                        serverUri,
                        service.Identity.Id,
                        options.TeamHostCredential,
                        spoolPath);
                    service.AuditCollector = auditCollector;
                    hostRuntime.TeamGatewayProxy = teamProxy;
                }

                if (!string.IsNullOrWhiteSpace(options.TeamId))
                {
                    var teamConfig = services.GetRequiredService<Octopus.Core.Projects.ITeamConfigService>();
                    teamConfigSync = new TeamConfigSyncService(
                        options.TeamId,
                        teamConfig,
                        ct => relay.GetAsync(cancellationToken: ct),
                        serverBaseUrlOverride: serverUri);
                    onPolicyHashObserved = (observedTeamId, policyHash) =>
                        teamConfigSync.NotifyPolicyHashObserved(observedTeamId, policyHash);
                    hostRuntime.TeamPolicyHashObserved += onPolicyHashObserved;
                    await teamConfigSync.SyncOnceAsync(cancellationToken).ConfigureAwait(false);
                }

                Console.WriteLine($"[octopus-host] team mode active teamId={options.TeamId ?? "any"} signingKeys={signingKeysUri?.AbsoluteUri ?? "none"} loopbackPort={teamProxy?.Port ?? 0}");
            }

            await hostRuntime.ApplyAsync().ConfigureAwait(false);

            // Start full agent CLI scan (+ 5-min periodic rescan), Jaunt plugins, IM Bot channels, Bot & Project
            // schedulers, pending Bot Group deliveries, and post-startup GC compaction without delaying Relay online.
            _ = bootstrapper.StartBackgroundServicesAsync(enablePlugins: true, cancellationToken);

            Console.WriteLine($"[octopus-host] ready deviceId={service.Identity.Id} name=\"{hostRuntime.DeviceName}\" version={updater.CurrentVersion} arch={updater.HostArch} hotUpdate={updater.HotUpdateSupported} baseImage={updater.BaseImageVersion ?? "legacy"} relay={relay.Url} account={relay.Account?.Id ?? "unsigned"} trustAccount={options.TrustAccountDevices}");
            if (options.PrintAccessPassword)
            {
                var password = await hostRuntime.GetAccessPasswordAsync().ConfigureAwait(false);
                Console.WriteLine($"[octopus-host] accessPassword={password}");
            }

            // Install the octopus-preview agent skill (~/.agents/skills & friends) in the background; never blocks startup.
            _ = CloudPreviewSkillWriter.WriteWithRetryAsync(relay, options.MachineId, cancellationToken);

            // Keep the 30-day refresh token rotating, keep team policy synced, and report activity heartbeats while up.
            using var activityReporter = new CloudActivityReporter(hostRuntime, service, updater);
            List<Task> backgroundTasks =
            [
                relay.KeepFreshAsync(TimeSpan.FromHours(12), cancellationToken),
                activityReporter.RunAsync(cancellationToken),
            ];
            if (teamConfigSync is not null)
            {
                backgroundTasks.Add(teamConfigSync.RunPeriodicLoopAsync(cancellationToken));
            }

            await Task.WhenAll(backgroundTasks).ConfigureAwait(false);
        }
        finally
        {
            if (onPolicyHashObserved is not null)
            {
                hostRuntime.TeamPolicyHashObserved -= onPolicyHashObserved;
            }
            if (ReferenceEquals(hostRuntime.TeamAuthenticator, teamAuthenticator))
            {
                hostRuntime.TeamAuthenticator = null;
            }
            if (ReferenceEquals(hostRuntime.TeamGatewayProxy, teamProxy))
            {
                hostRuntime.TeamGatewayProxy = null;
            }
            teamConfigSync?.Dispose();
            if (auditCollector is not null)
            {
                await auditCollector.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                auditCollector.Dispose();
                if (ReferenceEquals(service.AuditCollector, auditCollector))
                {
                    service.AuditCollector = null;
                }
            }
            if (teamProxy is not null)
            {
                await teamProxy.DisposeAsync().ConfigureAwait(false);
            }
            teamAuthenticator?.Dispose();
        }
    }

    private static async Task<bool> EnsureSessionUsableAsync(RelayAccess relay, CloudHostOptions options, CancellationToken cancellationToken)
    {
        if (!await relay.IsUsableAsync().ConfigureAwait(false))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(options.EnrollToken))
        {
            try
            {
                var endpoint = await relay.GetAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
                return endpoint is not null;
            }
            catch (RelayException ex)
            {
                Console.WriteLine($"[octopus-host] relay check failed ({ex.Message}); keeping stored session.");
                return true;
            }
        }

        return true;
    }

    private static async Task EnrollWithRetryAsync(RelayAccess relay, CloudHostOptions options, CancellationToken cancellationToken)
    {
        var delay = TimeSpan.FromSeconds(1);
        for (var attempt = 1; attempt <= 5 && !cancellationToken.IsCancellationRequested; attempt++)
        {
            try
            {
                await relay.EnrollCloudAsync(options.EnrollToken!, options.DeviceName, cancellationToken).ConfigureAwait(false);
                Console.WriteLine($"[octopus-host] enrolled successfully as account={relay.Account?.Id}");
                return;
            }
            catch (RelayException ex) when (ex.Failure is RelayFailure.Unreachable or RelayFailure.Busy && attempt < 5)
            {
                Console.WriteLine($"[octopus-host] enroll attempt {attempt} failed ({ex.Message}); retrying in {delay.TotalSeconds:0}s...");
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 10));
            }
            catch (RelayException ex)
            {
                Console.Error.WriteLine($"[octopus-host] enrollment rejected: {ex.Message}");
                return;
            }
        }
    }

    internal const string FirstBootDefaultsMarkerFileName = ".cloud-defaults-applied";

    internal static bool ApplyFirstBootAgentDefaultsIfNeeded(ISettingsStore settings, string dataDirectory, bool isTeamHost = false)
    {
        var markerPath = Path.Combine(dataDirectory, FirstBootDefaultsMarkerFileName);
        if (File.Exists(markerPath))
        {
            return false;
        }

        var settingsPath = Path.Combine(dataDirectory, "settings.json");
        var hadExistingSettings = File.Exists(settingsPath);
        if (!hadExistingSettings)
        {
            var desiredPermission = isTeamHost
                ? Octopus.Core.Agents.PermissionModes.Default
                : Octopus.Core.Agents.PermissionModes.Full;
            if (settings.Current.Agents.DefaultSurface != Octopus.Core.Agents.AgentSurface.Gui
                || !string.Equals(settings.Current.Agents.DefaultPermission, desiredPermission, StringComparison.OrdinalIgnoreCase))
            {
                settings.Update(s =>
                {
                    s.Agents.DefaultSurface = Octopus.Core.Agents.AgentSurface.Gui;
                    s.Agents.DefaultPermission = desiredPermission;
                });
                settings.Flush();
            }
        }

        try
        {
            Directory.CreateDirectory(dataDirectory);
            File.WriteAllText(markerPath, "1\n");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"[octopus-host] failed to write first-boot defaults marker: {ex.Message}");
        }

        return !hadExistingSettings;
    }

    private static void EnsureShellProfileFiles()
    {
        if (!OperatingSystem.IsLinux()) return;
        try
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(home)) home = "/home/octo";
            if (!Directory.Exists(home)) return;

            var hasLoginProfile = File.Exists(Path.Combine(home, ".profile"))
                || File.Exists(Path.Combine(home, ".bash_profile"))
                || File.Exists(Path.Combine(home, ".bash_login"));
            if (!hasLoginProfile && File.Exists("/etc/skel/.profile"))
            {
                File.Copy("/etc/skel/.profile", Path.Combine(home, ".profile"), overwrite: false);
            }

            var bashrc = Path.Combine(home, ".bashrc");
            if (!File.Exists(bashrc) && File.Exists("/etc/skel/.bashrc"))
            {
                File.Copy("/etc/skel/.bashrc", bashrc, overwrite: false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"[octopus-host] failed to seed shell profile files: {ex.Message}");
        }
    }

    private static async Task EnsureDefaultWorkspaceProjectAsync(IProjectService projects, string? teamId = null)
    {
        try
        {
            await projects.LoadAsync().ConfigureAwait(false);
            if (projects.Projects.Count > 0)
            {
                if (!string.IsNullOrWhiteSpace(teamId))
                {
                    var normalizedTeamId = teamId.Trim();
                    var updated = false;
                    foreach (var existing in projects.Projects)
                    {
                        if (Octopus.Core.Projects.ProjectLocation.IsOnThisComputer(existing)
                            && string.IsNullOrWhiteSpace(existing.TeamId))
                        {
                            existing.TeamId = normalizedTeamId;
                            updated = true;
                        }
                    }
                    if (updated)
                    {
                        await projects.FlushAsync().ConfigureAwait(false);
                    }
                }
                return;
            }

            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(home)) home = "/home/octo";
            var workspaceDir = Path.Combine(home, "workspace");
            Directory.CreateDirectory(workspaceDir);

            if (projects.Projects.Count == 0)
            {
                var project = projects.AddProject(workspaceDir, "workspace", activate: true);
                if (!string.IsNullOrWhiteSpace(teamId))
                {
                    project.TeamId = teamId.Trim();
                }
            }
            await projects.FlushAsync().ConfigureAwait(false);
            Console.WriteLine($"[octopus-host] initialized default workspace project at {workspaceDir}");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[octopus-host] failed to initialize default workspace: {ex.Message}");
        }
    }

    private static bool HasSyncedCoWorkProviders(IModelProviderService providers) =>
        providers.ListProviders().Any(p => CoWorkProviderIds.IsCoWorkProvider(p.Id));

    private static async Task SyncCoWorkProvidersWithRetryAsync(
        CoWorkIntegrationService cowork,
        IModelProviderService providers,
        CancellationToken cancellationToken)
    {
        if (!cowork.IsSignedIn || HasSyncedCoWorkProviders(providers))
        {
            return;
        }

        var delay = TimeSpan.FromSeconds(2);
        for (var attempt = 1; attempt <= 6 && !cancellationToken.IsCancellationRequested; attempt++)
        {
            try
            {
                var status = await cowork.RefreshStatusAsync(autoSyncProviders: true, cancellationToken).ConfigureAwait(false);
                if (HasSyncedCoWorkProviders(providers))
                {
                    Console.WriteLine("[octopus-host] CoWork built-in providers synced.");
                    return;
                }

                if (status is { Bound: false } || status is { Enabled: false })
                {
                    return;
                }

                if (status is { Bound: true, Status: "active" })
                {
                    var result = await cowork.SyncProvidersAsync(cancellationToken).ConfigureAwait(false);
                    if (result is ProviderSyncOk(var count) && HasSyncedCoWorkProviders(providers))
                    {
                        Console.WriteLine($"[octopus-host] CoWork built-in providers synced ({count} models).");
                        return;
                    }

                    var err = result switch
                    {
                        ProviderSyncOk => "sync incomplete",
                        ProviderSyncFailed(var error) => error,
                    };
                    Console.WriteLine($"[octopus-host] CoWork provider sync attempt {attempt} incomplete: {err}");
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[octopus-host] CoWork provider sync attempt {attempt} failed: {ex.Message}");
            }

            if (attempt < 6)
            {
                try
                {
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 30));
            }
        }
    }

    private static void ShutdownHost(ServiceProvider services)
    {
        try
        {
            if (services.GetService<HeadlessRuntimeBootstrapper>() is { } bootstrapper)
            {
                bootstrapper.ShutdownAsync().AsTask().Wait(TimeSpan.FromSeconds(10));
            }
            else
            {
                services.GetService<ITunnelService>()?.StopAll();
                services.GetService<ISettingsStore>()?.Flush();
                services.GetService<RemoteHostRuntime>()?.Dispose();
            }
        }
        catch (Exception)
        {
        }
        finally
        {
            try
            {
                services.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(10));
            }
            catch (Exception)
            {
            }
        }
    }
}
