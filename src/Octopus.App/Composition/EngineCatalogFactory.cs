using Microsoft.Extensions.DependencyInjection;
using Octopus.Acp.Process;
using Octopus.Agents;
using Octopus.Agents.Accounts;
using Octopus.Agents.Engine;
using Octopus.Agents.Providers;
using Octopus.Core.Projects;
using Octopus.Storage;

namespace Octopus.App.Composition;

/// <summary>Builds the engine catalog from the services only the app composes (settings, ACP launch rules, team policy).</summary>
internal static class EngineCatalogFactory
{
    public static IEngineCatalog Create(IServiceProvider services)
    {
        var settings = services.GetRequiredService<ISettingsStore>();
        var launchResolver = services.GetService<AcpLaunchResolver>();
        var accounts = services.GetService<IAgentAccountService>();
        var teamConfig = services.GetService<ITeamConfigService>();

        return new EngineCatalog(
            services.GetRequiredService<IAgentCatalog>(),
            services.GetRequiredService<IAgentScanner>(),
            () => settings.Current.Agents,
            services.GetRequiredService<IModelProviderService>(),
            services.GetRequiredService<IAgentCommandCompiler>(),
            services.GetService<IModelDiscovery>(),
            accounts is null ? null : accounts.GetAccounts,
            canRunInSession: (definition, installation, agentSettings) =>
            {
                var hasExecutable = installation is not null
                    || !string.IsNullOrWhiteSpace(agentSettings.ProfileOf(definition.Id).Command)
                    || AcpLaunchResolver.IsRemoteTransport(definition.Acp?.Transport);
                return hasExecutable && (launchResolver?.CanLaunchAcp(definition, installation, agentSettings) ?? true);
            },
            isTeamProviderEnforced: project =>
                project is not null
                && !string.IsNullOrWhiteSpace(project.TeamId)
                && teamConfig?.ResolveEnforcedPolicy(project)?.EnforceTeamProvider == true);
    }
}
