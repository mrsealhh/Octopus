using AwAUI.Platform;
using Microsoft.Extensions.DependencyInjection;
using Octopus.App.Common.Abstractions;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.Runtime;
using Octopus.Storage;

namespace Octopus.App.Composition;

/// <summary>
/// Process-wide DI composition root for <c>Octopus.App</c> (1:1 AwAUI counterpart of <c>AppHost</c>).
/// Built before the first window renders so saved theme, language, and store states are loaded immediately.
/// Tests can set <see cref="ConfigureOverrides"/> and call <see cref="Reset"/> to substitute temporary
/// directories or in-memory stores without ever touching the real <c>~/.octopus</c>.
/// </summary>
public static class AwAppHost
{
    private static readonly Lock Gate = new();
    private static IServiceProvider? s_services;

    /// <summary>Optional active AwAUI platform backend wired into <c>AwPlatformServices</c> when building the host.</summary>
    public static PlatformBackend? PlatformBackend { get; set; }

    /// <summary>Lets tests replace services (temporary <c>IAppPaths</c>, in-memory stores, etc.) before first build.</summary>
    public static Action<IServiceCollection>? ConfigureOverrides { get; set; }

    /// <summary>Returns true once the DI container has been built and not yet reset.</summary>
    public static bool IsInitialized => Volatile.Read(ref s_services) is not null;

    /// <summary>Lazily builds and returns the active <see cref="IServiceProvider"/>.</summary>
    public static IServiceProvider Services
    {
        get
        {
            var existing = Volatile.Read(ref s_services);
            if (existing is not null)
            {
                return existing;
            }

            lock (Gate)
            {
                return s_services ??= Build();
            }
        }
    }

    public static T Get<T>() where T : notnull => Services.GetRequiredService<T>();

    /// <summary>Returns a service from the container (building it if needed), or <see langword="null"/> if not registered.</summary>
    public static T? TryGet<T>() where T : class => Services.GetService<T>();

    /// <summary>Returns a service from the already-built container without triggering a host build.</summary>
    public static T? TryGetExisting<T>() where T : class => Volatile.Read(ref s_services)?.GetService<T>();

    /// <summary>
    /// Flushes all debounced persistent stores (projects, settings, bots, plugins, accounts, providers, sandboxes)
    /// to disk before process exit or host reset.
    /// </summary>
    public static async Task FlushStoresAsync()
    {
        var provider = Volatile.Read(ref s_services);
        if (provider is null)
        {
            return;
        }

        if (provider.GetService<IProjectService>() is { } projects)
        {
            await projects.FlushAsync().ConfigureAwait(false);
        }

        FlushSyncStores(provider);
    }

    /// <summary>Synchronous best-effort flush for exit handlers where async awaiting is unavailable.</summary>
    public static void FlushStores()
    {
        var provider = Volatile.Read(ref s_services);
        if (provider is null)
        {
            return;
        }

        if (provider.GetService<IProjectService>() is { } projects)
        {
            projects.FlushAsync().GetAwaiter().GetResult();
        }

        FlushSyncStores(provider);
    }

    /// <summary>
    /// Flushes pending writes, disposes the container, and resets global dispatchers so the next access
    /// builds a fresh container. Safe to call repeatedly.
    /// </summary>
    public static void Reset()
    {
        IServiceProvider? previous;
        lock (Gate)
        {
            previous = s_services;
            s_services = null;
        }

        if (previous is not null)
        {
            try
            {
                if (previous.GetService<IProjectService>() is { } projects)
                {
                    projects.FlushAsync().GetAwaiter().GetResult();
                }

                FlushSyncStores(previous);
            }
            catch (ObjectDisposedException)
            {
            }

            if (previous is IAsyncDisposable asyncDisposable)
            {
                asyncDisposable.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            else if (previous is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }

        UiDispatcher.Reset();
        HostDispatcher.Configure(null);
    }

    private static IServiceProvider Build()
    {
        var services = new ServiceCollection();
        services.AddCurrentPlatform();
        services.AddOctopusAwAuiApp(PlatformBackend);
        ConfigureOverrides?.Invoke(services);

        var provider = services.BuildServiceProvider();

        var uiDispatcher = provider.GetRequiredService<IUiDispatcher>();
        UiDispatcher.Configure(uiDispatcher);
        HostDispatcher.Configure(provider.GetService<IHostDispatcherBackend>());

        var settings = provider.GetRequiredService<ISettingsStore>();
        settings.Load();

        // Restore plugin enablement, grants, and theme selections before any catalog read.
        provider.GetRequiredService<IPluginStateStore>().Load();

        // Synchronize saved UI language before the first frame mounts.
        if (!string.IsNullOrWhiteSpace(settings.Current.Appearance.Language))
        {
            AppLangResources.TrySetLanguage(settings.Current.Appearance.Language);
        }

        return provider;
    }

    private static void FlushSyncStores(IServiceProvider provider)
    {
        provider.GetService<ISettingsStore>()?.Flush();
        provider.GetService<IBotStore>()?.Flush();
        provider.GetService<IBotGroupStore>()?.Flush();
        provider.GetService<IBotChannelStore>()?.Flush();

        if (provider.GetService<IPluginStateStore>() is JsonPluginStateStore pluginStore)
        {
            pluginStore.Flush();
        }

        if (provider.GetService<IAccountStore>() is JsonAccountStore accountStore)
        {
            accountStore.Flush();
        }

        if (provider.GetService<IProviderStore>() is JsonProviderStore providerStore)
        {
            providerStore.Flush();
        }

        if (provider.GetService<ISandboxStore>() is JsonSandboxStore sandboxStore)
        {
            sandboxStore.Flush();
        }
    }
}
