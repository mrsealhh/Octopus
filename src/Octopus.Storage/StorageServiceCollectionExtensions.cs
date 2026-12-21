using Microsoft.Extensions.DependencyInjection;
using Octopus.Core.Agents;
using Octopus.Core.Projects;

namespace Octopus.Storage;

/// <summary>Registration of the storage services.</summary>
public static class StorageServiceCollectionExtensions
{
    /// <summary>Registers the file-backed <see cref="IProjectStore"/> and <see cref="ISettingsStore"/> as singletons. Needs an <c>IAppPaths</c>.</summary>
    public static IServiceCollection AddOctopusStorage(this IServiceCollection services)
    {
        services.AddSingleton<IProjectStore, JsonProjectStore>();
        services.AddSingleton<IProjectScheduleStore, JsonProjectScheduleStore>();
        services.AddSingleton<ISettingsStore, JsonSettingsStore>();
        services.AddSingleton<IAccountStore, JsonAccountStore>();
        services.AddSingleton<IProviderStore, JsonProviderStore>();
        services.AddSingleton<ISandboxStore, JsonSandboxStore>();
        services.AddSingleton<IBotStore, JsonBotStore>();
        services.AddSingleton<IBotGroupStore, JsonBotGroupStore>();
        services.AddSingleton<IBotChannelStore, JsonBotChannelStore>();
        services.AddSingleton<ISessionStatsStore, SessionStatsStore>();
        services.AddSingleton<ILifecycleEventStore, LifecycleEventStore>();
        services.AddSingleton<IConfigBackupService, ConfigBackupService>();
        services.AddSingleton(p => (ConfigBackupService)p.GetRequiredService<IConfigBackupService>());
        services.AddSingleton<ITeamConfigService, TeamConfigService>();
        services.AddSingleton(p => (TeamConfigService)p.GetRequiredService<ITeamConfigService>());
        return services;
    }
}
