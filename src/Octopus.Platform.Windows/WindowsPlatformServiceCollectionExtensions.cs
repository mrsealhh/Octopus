using Microsoft.Extensions.DependencyInjection;

namespace Octopus.Platform.Windows;

public static class WindowsPlatformServiceCollectionExtensions
{
    /// <summary>Registers every platform service for Windows as a singleton.</summary>
    public static IServiceCollection AddWindowsPlatform(this IServiceCollection services)
    {
        services.AddSingleton<IAppPaths>(_ => new WindowsAppPaths());
        services.AddSingleton<IProcessRunner, ProcessRunner>();
        services.AddSingleton<IShellCommandBuilder, ShellCommandBuilder>();
        services.AddSingleton<IExecutableLocator>(_ => new WindowsExecutableLocator());
        services.AddSingleton<IShellResolver, WindowsShellResolver>();
        services.AddSingleton<ILoginEnvironment, WindowsLoginEnvironment>();
        services.AddSingleton<ITerminalEnvironment>(_ => new WindowsTerminalEnvironment());
        services.AddSingleton<IFileOpener, WindowsFileOpener>();
        services.AddSingleton<IAppIcon, NoAppIcon>();
        services.AddSingleton<IWindowGlass, NoWindowGlass>();
        services.AddSingleton<IWebViewFactory>(_ => new UnsupportedWebViewFactory(
            "Built-in WebView preview is not yet available on Windows in this release. Use 'Open in External Browser' instead."));
        services.AddSingleton<IMemoryTrimmer, WindowsMemoryTrimmer>();
        services.AddSingleton<IAutoStartService>(_ => new WindowsAutoStartService());
        services.AddSingleton<ISecretStore>(_ => new WindowsSecretStore());
        services.AddSingleton<ITrashService, WindowsTrashService>();
        services.AddSingleton<Updates.IUpdateInstaller>(_ => new WindowsUpdateInstaller());
        return services;
    }
}
