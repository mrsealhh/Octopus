using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.App.Common;
using Octopus.Platform;
using Octopus.Platform.Linux;
using Octopus.Platform.MacOS;
using Octopus.Platform.Windows;

namespace Octopus.App.Composition;

/// <summary>
/// Picks the OS platform implementation for the AwAUI desktop host. This is the single place in
/// <c>Octopus.App</c> that branches on the operating system; everything else depends on
/// <c>Octopus.Platform</c> abstractions and the services registered here.
/// </summary>
internal static class AwPlatformRegistration
{
    public static IServiceCollection AddCurrentPlatform(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        // The file systems of macOS and Windows ignore case by default; Linux does not.
        services.AddSingleton(new PathComparer(ignoreCase: OperatingSystem.IsMacOS() || OperatingSystem.IsWindows()));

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

        WrapSecretStoreWithFallback(services);

        // OCTOPUS_DATA_DIR: isolate projects, settings, cache, and file secrets so a second instance
        // or test run never touches the primary install's data directory or OS login items.
        if (FixedAppPaths.FromEnvironment() is { } paths)
        {
            services.Replace(ServiceDescriptor.Singleton<IAppPaths>(paths));
            services.Replace(ServiceDescriptor.Singleton<IAutoStartService, NoAutoStartService>());
            services.Replace(ServiceDescriptor.Singleton<ISecretStore>(new FileSecretStore(paths)));
        }

#if DEBUG
        // Development runs (`dotnet run`) must not register bin/Debug apphosts into OS login items unless opted in.
        if (!string.Equals(Environment.GetEnvironmentVariable("OCTOPUS_ALLOW_DEBUG_AUTOSTART"), "1", StringComparison.Ordinal))
        {
            services.Replace(ServiceDescriptor.Singleton<IAutoStartService, NoAutoStartService>());
        }
#endif

        return services;
    }

    /// <summary>
    /// Keeps the OS keystore as the primary backend while falling back to a file in the data directory
    /// whenever the OS keystore is unavailable or rejects a write.
    /// </summary>
    private static void WrapSecretStoreWithFallback(IServiceCollection services)
    {
        var os = services.LastOrDefault(static d => d.ServiceType == typeof(ISecretStore));
        if (os?.ImplementationFactory is not { } create)
        {
            return;
        }

        services.Replace(ServiceDescriptor.Singleton<ISecretStore>(sp =>
            new FallbackSecretStore((ISecretStore)create(sp), new FileSecretStore(sp.GetRequiredService<IAppPaths>()))));
    }
}
