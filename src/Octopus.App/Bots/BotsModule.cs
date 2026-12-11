using Microsoft.Extensions.DependencyInjection;

namespace Octopus.App.Bots;

/// <summary>Registers Bot services and view models (left Bot tree panel, right Bot panel, home manager).</summary>
internal static class BotsModule
{
    public static void Register(IServiceCollection services)
    {
        BotServiceStrings.DefaultBotName = static () => Localization.AppLangResources.Get(Localization.AppLangResourceKind.BotDefaultName);
        BotServiceStrings.HomeChatSubtitle = static name => Localization.AppLangResources.Format(Localization.AppLangResourceKind.BotHomeChatSubtitle, name);
        BotServiceStrings.ConnectorConnected = static () => Localization.AppLangResources.Get(Localization.AppLangResourceKind.BotConnectorConnected);
        BotServiceStrings.ConnectorAuthOAuthSignedIn = static () => Localization.AppLangResources.Get(Localization.AppLangResourceKind.BotConnectorAuthOAuthSignedIn);
        BotServiceStrings.FileLineNavigationHandler = static (itemId, line, col, len) => Files.FileLineNavigation.Request(itemId, line, col, len);

        services.AddSingleton<BotHomeManager>();
        services.AddSingleton<BotConnectorRuntime>();
        services.AddSingleton<IBotService>(sp => new BotService(
            sp.GetRequiredService<Octopus.Storage.IBotStore>(),
            sp.GetRequiredService<Octopus.Agents.IAgentCatalog>(),
            sp.GetRequiredService<Octopus.Agents.IAgentScanner>(),
            sp.GetRequiredService<Octopus.Storage.ISettingsStore>(),
            sp.GetRequiredService<Octopus.App.Common.PathComparer>(),
            sp.GetRequiredService<BotHomeManager>(),
            sp.GetService<Octopus.App.Activity.IItemActivityService>(),
            sp.GetService<BotConnectorRuntime>(),
            () => sp.GetService<Octopus.App.Workspace.ITabContentRegistry>()));
        services.AddSingleton<Remote.RemoteBotGroupRuntime>();
        services.AddSingleton<Groups.IBotGroupRemoteRuntime>(sp => sp.GetRequiredService<Remote.RemoteBotGroupRuntime>());
        services.AddSingleton<Groups.IBotGroupService>(sp => new Groups.BotGroupService(
            sp.GetRequiredService<Octopus.Storage.IBotGroupStore>(),
            sp.GetRequiredService<IBotService>(),
            () => sp.GetService<Octopus.App.Workspace.ITabContentRegistry>(),
            sp.GetRequiredService<Groups.IBotGroupRemoteRuntime>()));
        services.AddSingleton(sp => new BotScheduler(
            sp.GetRequiredService<IBotService>(),
            () => sp.GetService<Octopus.App.Workspace.ITabContentRegistry>(),
            channelRuntime: () => sp.GetService<Channels.BotChannelRuntime>()));
        services.AddSingleton(sp => new Channels.BotChannelRuntime(
            sp.GetRequiredService<IBotService>(),
            sp.GetRequiredService<Octopus.Storage.IBotChannelStore>(),
            sp.GetRequiredService<Octopus.Platform.ISecretStore>(),
            sp.GetRequiredService<Octopus.Plugins.Runtime.PluginManager>(),
            sp.GetRequiredService<Octopus.Plugins.Catalog.IPluginCatalog>(),
            sp.GetRequiredService<Octopus.Plugins.Runtime.Modules.ChannelsModule>(),
            sp.GetRequiredService<Octopus.Plugins.Runtime.Modules.MediaModule>(),
            () => sp.GetService<Octopus.App.Workspace.ITabContentRegistry>(),
            groups: () => sp.GetService<Groups.IBotGroupService>()));
        services.AddSingleton(sp => new BotScheduleMcpServer(
            sp.GetRequiredService<IBotService>(),
            sp.GetRequiredService<BotScheduler>(),
            channelRuntime: () => sp.GetService<Channels.BotChannelRuntime>()));
        services.AddSingleton<BotPanelViewModel>();
        services.AddSingleton<Remote.SharedBotsViewModel>();
        services.AddSingleton<BotRightPanelViewModel>();
        services.AddSingleton<Calendar.BotCalendarViewModel>();
        services.AddSingleton<Groups.BotGroupRoomViewModel>();
        services.AddSingleton<Groups.BotGroupRightPanelViewModel>();
    }
}
