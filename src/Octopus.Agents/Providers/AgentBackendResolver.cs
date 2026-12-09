using Octopus.Agents.Accounts;
using Octopus.Core.Agents;
using Octopus.Core.Projects;

namespace Octopus.Agents.Providers;

/// <summary>
/// Unifies <see cref="IAgentAccountService"/> (official subscription accounts) and <see cref="IModelProviderService"/>
/// (managed API providers) into a single 4-tier backend resolver (design/20-模型提供商与模型托管.md §3.2).
/// </summary>
public sealed class AgentBackendResolver(
    IModelProviderService providers,
    ProviderMaterializer materializer,
    IAgentAccountService? accounts = null,
    ICoWorkProviderBridge? cowork = null,
    ITeamProviderBridge? teamBridge = null,
    ITeamConfigService? teamConfig = null) : IAgentBackendResolver
{
    public string? ResolvePreferredBackendRef(AgentDefinition definition, AgentProfile profile, Project? project = null)
    {
        if (ResolveEnforcedTeamProvider(project) is (true, { } enforcedTeamId))
        {
            if (project is not null
                && project.AgentBackends.TryGetValue(definition.Id, out var enforcedProjBackend)
                && IsUsableTeamProviderFor(definition, enforcedProjBackend, enforcedTeamId))
            {
                return enforcedProjBackend;
            }
            if (!string.IsNullOrWhiteSpace(profile.DefaultBackend)
                && IsUsableTeamProviderFor(definition, profile.DefaultBackend, enforcedTeamId))
            {
                return profile.DefaultBackend;
            }
            return ResolveDefaultTeamBackendRef(definition, enforcedTeamId);
        }
        // 1. Project-level backend (new AgentBackends takes precedence over legacy AgentAccounts)
        if (project is not null)
        {
            if (project.AgentBackends.TryGetValue(definition.Id, out var projBackend)
                && IsUsableBackend(definition, projBackend))
            {
                return projBackend;
            }
            if (project.AgentAccounts.TryGetValue(definition.Id, out var projAcc)
                && !string.IsNullOrWhiteSpace(projAcc))
            {
                var accRef = AgentBackendRefs.Account(projAcc);
                if (IsUsableBackend(definition, accRef)) return accRef;
            }
        }

        // 2. Profile-level default backend (new DefaultBackend takes precedence over legacy DefaultAccountId)
        if (!string.IsNullOrWhiteSpace(profile.DefaultBackend)
            && IsUsableBackend(definition, profile.DefaultBackend))
        {
            return profile.DefaultBackend;
        }
        if (!string.IsNullOrWhiteSpace(profile.DefaultAccountId))
        {
            var accRef = AgentBackendRefs.Account(profile.DefaultAccountId);
            if (IsUsableBackend(definition, accRef)) return accRef;
        }

        // 3. Signed-in CoWork users default to the synced CoWork provider when this agent supports managed,
        // session-scoped provider materialization. Explicit project/profile/launch choices above still win.
        if (ResolveDefaultCoWorkBackendRef(definition) is { } coworkRef)
        {
            return coworkRef;
        }

        // 4. Fallback to account service default
        if (accounts is not null && definition.Accounts is not null)
        {
            var preferredAcc = accounts.ResolvePreferredAccountId(definition, profile, project);
            if (!string.IsNullOrWhiteSpace(preferredAcc))
            {
                return AgentBackendRefs.Account(preferredAcc);
            }
        }

        return AgentBackendRefs.Account(AgentAccountRecord.DefaultId);
    }

    public string? DescribeBackend(AgentDefinition definition, string? backendRef)
    {
        if (string.IsNullOrWhiteSpace(backendRef)) return null;
        if (AgentBackendRefs.TryParseProvider(backendRef, out var providerId)
            || AgentBackendRefs.TryParseTunnel(backendRef, out providerId))
        {
            var provider = providers.Find(providerId);
            if (provider is null) return null;
            return AgentBackendRefs.TryParseTunnel(backendRef, out _)
                ? $"⚡ {provider.Name}"
                : provider.Name;
        }

        if (AgentBackendRefs.TryParseAccount(backendRef, out var accountId)
            && accounts is not null
            && definition.Accounts is not null)
        {
            var acc = accounts.GetAccounts(definition).FirstOrDefault(a => string.Equals(a.Id, accountId, StringComparison.Ordinal));
            if (acc is not null && !acc.IsDefaultOrigin)
            {
                return acc.Label;
            }
        }

        return null;
    }

    public string? ResolveEffectiveAccountId(
        AgentDefinition definition,
        AgentProfile profile,
        Project? project = null,
        AgentLaunchOptions? launch = null)
    {
        if (ResolveEnforcedTeamProvider(project).Enforced)
        {
            return null;
        }
        // Runtime tunnel materialization runs before saved backend refs in ResolveAsync.
        if (launch?.TunnelProvider is not null
            && !string.IsNullOrWhiteSpace(launch.TunnelLoopbackBaseUrl)
            && definition.SupportsManagedProviders)
        {
            return null;
        }
        var chosenRef = PickEffectiveBackendRef(definition, profile, project, launch);
        if (!IsUsableBackend(definition, chosenRef))
        {
            return null;
        }
        return AgentBackendRefs.TryParseAccount(chosenRef, out var accountId) ? accountId : null;
    }

    public async Task<ResolvedAgentBackend> ResolveAsync(
        AgentDefinition definition,
        AgentProfile profile,
        Project? project = null,
        AgentLaunchOptions? launch = null,
        CancellationToken cancellationToken = default,
        string? defaultModel = null)
    {
        var (enforceTeamProvider, enforcedTeamId) = ResolveEnforcedTeamProvider(project);
        if (enforceTeamProvider && enforcedTeamId is not null)
        {
            if (HasHostTeamLoopbackEnv(launch, enforcedTeamId))
            {
                return new ResolvedAgentBackend(
                    BackendRef: AgentBackendRefs.Account(AgentAccountRecord.DefaultId),
                    IsProvider: false,
                    DisplayName: "Team Gateway",
                    Account: null,
                    Provider: null,
                    Environment: null,
                    UnsetEnvironment: null);
            }

            if (!definition.SupportsManagedProviders)
            {
                throw new InvalidOperationException($"Team policy enforces the team AI provider, which is not supported by agent '{definition.Name}'.");
            }

            string? teamRef = null;
            if (!string.IsNullOrWhiteSpace(launch?.BackendRef)
                && IsUsableTeamProviderFor(definition, launch.BackendRef, enforcedTeamId))
            {
                teamRef = launch.BackendRef;
            }
            else
            {
                teamRef = ResolvePreferredBackendRef(definition, profile, project);
            }

            if (string.IsNullOrWhiteSpace(teamRef)
                || !AgentBackendRefs.TryParseProvider(teamRef, out var enforcedProviderId))
            {
                throw new InvalidOperationException("Team policy requires using the team AI provider, but no enabled team provider is available for this agent.");
            }

            var enforcedProvider = providers.Find(enforcedProviderId);
            if (enforcedProvider is not { Enabled: true }
                || !TeamProviderIds.TryParse(enforcedProvider.Id, out var parsedTeamId, out var parsedProtocol)
                || !string.Equals(parsedTeamId, enforcedTeamId, StringComparison.Ordinal)
                || !definition.ProviderSupport!.SupportsProtocol(enforcedProvider.Protocol))
            {
                throw new InvalidOperationException("Team policy requires using an enabled team AI provider, and personal/BYOK fallback is disabled.");
            }

            if (teamBridge is null)
            {
                throw new InvalidOperationException("Octopus Team provider bridge is unavailable.");
            }

            var teamRuntime = await teamBridge.ResolveRuntimeEndpointAsync(parsedTeamId, parsedProtocol, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Octopus Team session is signed out or unavailable. Check your team membership and try again.");

            var teamChosenModel = ChosenModel(launch, profile, defaultModel);
            var teamMat = materializer.Materialize(definition, enforcedProvider, teamRuntime.LocalApiKey, teamChosenModel, baseUrlOverride: teamRuntime.BaseUrl);
            return new ResolvedAgentBackend(
                BackendRef: AgentBackendRefs.Provider(enforcedProvider.Id),
                IsProvider: true,
                DisplayName: enforcedProvider.Name,
                Account: null,
                Provider: enforcedProvider,
                Environment: teamMat.Environment,
                UnsetEnvironment: teamMat.UnsetEnvironment,
                ModelPrefix: teamMat.ModelPrefix,
                ExtraArgs: teamMat.ExtraArgs);
        }

        if (launch?.TunnelProvider is { } tunnelSpec
            && !string.IsNullOrWhiteSpace(launch.TunnelLoopbackBaseUrl)
            && definition.SupportsManagedProviders)
        {
            var chosenModel = ChosenModel(launch, profile, defaultModel);
            var materialized = materializer.MaterializeTunnel(definition, tunnelSpec, launch.TunnelLoopbackBaseUrl!, chosenModel);
            var syntheticProvider = new ModelProviderRecord
            {
                Id = "tunnel_" + tunnelSpec.GrantToken,
                Name = tunnelSpec.DisplayName,
                Protocol = tunnelSpec.Protocol,
                BaseUrl = launch.TunnelLoopbackBaseUrl!,
                Models = tunnelSpec.Models,
            };
            return new ResolvedAgentBackend(
                BackendRef: AgentBackendRefs.Tunnel(tunnelSpec.GrantToken),
                IsProvider: true,
                DisplayName: $"⚡ {tunnelSpec.DisplayName}",
                Account: null,
                Provider: syntheticProvider,
                Environment: materialized.Environment,
                UnsetEnvironment: materialized.UnsetEnvironment,
                ModelPrefix: materialized.ModelPrefix,
                ExtraArgs: materialized.ExtraArgs);
        }

        var chosenRef = PickEffectiveBackendRef(definition, profile, project, launch);

        if (AgentBackendRefs.TryParseProvider(chosenRef, out var providerId)
            && definition.SupportsManagedProviders)
        {
            var provider = providers.Find(providerId);
            if (TeamProviderIds.IsTeamProvider(providerId) && provider is not { Enabled: true })
            {
                throw new InvalidOperationException("Selected Octopus Team AI provider is disabled or unavailable.");
            }
            if (provider is { Enabled: true } && definition.ProviderSupport!.SupportsProtocol(provider.Protocol))
            {
                string? secret;
                string? baseUrlOverride = null;
                if (TeamProviderIds.TryParse(provider.Id, out var teamId, out var teamProtocol))
                {
                    if (teamBridge is null)
                    {
                        throw new InvalidOperationException("Octopus Team provider bridge is unavailable.");
                    }

                    var runtime = await teamBridge.ResolveRuntimeEndpointAsync(teamId, teamProtocol, cancellationToken).ConfigureAwait(false)
                        ?? throw new InvalidOperationException("Octopus Team session is signed out or unavailable. Check your team membership and try again.");

                    baseUrlOverride = runtime.BaseUrl;
                    secret = runtime.LocalApiKey;
                }
                else if (CoWorkProviderIds.IsCoWorkProvider(provider.Id) && cowork is not null)
                {
                    var runtime = await cowork.ResolveRuntimeEndpointAsync(provider.Protocol, cancellationToken).ConfigureAwait(false)
                        ?? throw new InvalidOperationException("CoWork is not linked or authorization expired. Re-link CoWork in Octopus account settings.");

                    baseUrlOverride = runtime.BaseUrl;
                    secret = runtime.LocalApiKey;
                }
                else
                {
                    secret = await providers.ReadSecretAsync(provider.Id, cancellationToken).ConfigureAwait(false);
                }

                var chosenModel = ChosenModel(launch, profile, defaultModel);
                var mat = materializer.Materialize(definition, provider, secret, chosenModel, baseUrlOverride: baseUrlOverride);
                return new ResolvedAgentBackend(
                    BackendRef: AgentBackendRefs.Provider(provider.Id),
                    IsProvider: true,
                    DisplayName: provider.Name,
                    Account: null,
                    Provider: provider,
                    Environment: mat.Environment,
                    UnsetEnvironment: mat.UnsetEnvironment,
                    ModelPrefix: mat.ModelPrefix,
                    ExtraArgs: mat.ExtraArgs);
            }
        }

        // Subscription account path (falls back safely whenever a provider was deleted/disabled).
        var accountLaunch = launch;
        if (AgentBackendRefs.TryParseAccount(chosenRef, out var chosenAccId)
            && !string.Equals(launch?.AccountId, chosenAccId, StringComparison.Ordinal))
        {
            accountLaunch = new AgentLaunchOptions
            {
                Model = launch?.Model,
                Effort = launch?.Effort,
                ModelPinned = launch?.ModelPinned == true,
                EffortPinned = launch?.EffortPinned == true,
                BackendPinned = launch?.BackendPinned == true,
                Fast = launch?.Fast,
                Permission = launch?.Permission,
                AccountId = chosenAccId,
                BackendRef = launch?.BackendRef,
                Surface = launch?.Surface,
                Prompt = launch?.Prompt,
                Resume = launch?.Resume ?? false,
                SessionId = launch?.SessionId,
                Env = launch?.Env,
            };
        }

        if (accounts is not null && definition.Accounts is not null)
        {
            var resolvedAcc = accounts.Resolve(definition, profile, project, accountLaunch);
            var accId = resolvedAcc.Account?.Id ?? AgentAccountRecord.DefaultId;
            return new ResolvedAgentBackend(
                BackendRef: AgentBackendRefs.Account(accId),
                IsProvider: false,
                DisplayName: resolvedAcc.Account?.Label ?? "Default",
                Account: resolvedAcc.Account,
                Provider: null,
                Environment: resolvedAcc.Environment,
                UnsetEnvironment: resolvedAcc.UnsetEnvironment);
        }

        return new ResolvedAgentBackend(
            BackendRef: AgentBackendRefs.Account(AgentAccountRecord.DefaultId),
            IsProvider: false,
            DisplayName: "Default",
            Account: null,
            Provider: null,
            Environment: null,
            UnsetEnvironment: null);
    }

    private string? PickEffectiveBackendRef(
        AgentDefinition definition,
        AgentProfile profile,
        Project? project,
        AgentLaunchOptions? launch)
    {
        if (launch?.BackendPinned == true)
        {
            return !string.IsNullOrWhiteSpace(launch.BackendRef) && IsUsableBackend(definition, launch.BackendRef)
                ? launch.BackendRef
                : null;
        }
        if (launch?.BackendRef is { } explicitBackendRef)
        {
            // The launcher's empty "agent default" choice is an explicit opt-out of every managed/default backend,
            // including the automatic CoWork default.
            if (string.IsNullOrWhiteSpace(explicitBackendRef))
            {
                return AgentBackendRefs.Account(AgentAccountRecord.DefaultId);
            }
            if (IsUsableBackend(definition, explicitBackendRef))
            {
                return explicitBackendRef;
            }
            if (AgentBackendRefs.TryParseProvider(explicitBackendRef, out var explicitProviderId)
                && TeamProviderIds.IsTeamProvider(explicitProviderId))
            {
                return explicitBackendRef;
            }
        }
        if (!string.IsNullOrWhiteSpace(launch?.AccountId))
        {
            var accRef = AgentBackendRefs.Account(launch.AccountId);
            if (IsUsableBackend(definition, accRef)) return accRef;
        }
        return ResolvePreferredBackendRef(definition, profile, project);
    }

    /// <summary>The model a launch really uses: the launch's, else the profile's, else the global default.</summary>
    public static string? ChosenModel(AgentLaunchOptions? launch, AgentProfile profile, string? defaultModel) =>
        launch?.ModelPinned == true ? (string.IsNullOrWhiteSpace(launch.Model) ? null : launch.Model!)
        : !string.IsNullOrWhiteSpace(launch?.Model) ? launch!.Model!
        : !string.IsNullOrWhiteSpace(profile.Model) ? profile.Model!
        : !string.IsNullOrWhiteSpace(defaultModel) ? defaultModel!
        : null;

    /// <summary>
    /// The first synced CoWork provider compatible with the agent, in the protocol order declared by the agent.
    /// Managed provider materialization is session-scoped (environment or overlay config), so agents declaring
    /// <see cref="AgentDefinition.ProviderSupport"/> can use it without touching their machine-wide CLI login state.
    /// </summary>
    private string? ResolveDefaultCoWorkBackendRef(AgentDefinition definition)
    {
        if (cowork is not { IsSignedIn: true } || definition.ProviderSupport is not { Protocols.Count: > 0 } cap)
        {
            return null;
        }

        foreach (var protocolToken in cap.Protocols)
        {
            var providerId = CoWorkProviderIdForProtocol(protocolToken);
            if (providerId is null)
            {
                continue;
            }
            var backendRef = AgentBackendRefs.Provider(providerId);
            if (IsUsableBackend(definition, backendRef))
            {
                return backendRef;
            }
        }

        return null;
    }

    private static string? CoWorkProviderIdForProtocol(string? protocolToken) =>
        protocolToken switch
        {
            var token when string.Equals(token, ProviderProtocolNames.Anthropic, StringComparison.OrdinalIgnoreCase) =>
                CoWorkProviderIds.Anthropic,
            var token when string.Equals(token, ProviderProtocolNames.OpenAIResponses, StringComparison.OrdinalIgnoreCase) =>
                CoWorkProviderIds.OpenAIResponses,
            var token when string.Equals(token, ProviderProtocolNames.OpenAIChat, StringComparison.OrdinalIgnoreCase) =>
                CoWorkProviderIds.OpenAIChat,
            _ => null,
        };

    private (bool Enforced, string? TeamId) ResolveEnforcedTeamProvider(Project? project)
    {
        if (project is null || string.IsNullOrWhiteSpace(project.TeamId) || teamConfig is null)
        {
            return (false, null);
        }

        return teamConfig.ResolveEnforcedPolicy(project)?.EnforceTeamProvider == true
            ? (true, project.TeamId.Trim())
            : (false, null);
    }

    private static bool HasHostTeamLoopbackEnv(AgentLaunchOptions? launch, string teamId) =>
        launch?.Env is { } env
        && env.TryGetValue("OCTOPUS_TEAM_ID", out var envTeamId)
        && string.Equals(envTeamId?.Trim(), teamId, StringComparison.Ordinal)
        && (env.ContainsKey("ANTHROPIC_BASE_URL") || env.ContainsKey("OPENAI_BASE_URL"));

    private string? ResolveDefaultTeamBackendRef(AgentDefinition definition, string teamId)
    {
        if (definition.ProviderSupport is not { Protocols.Count: > 0 } cap)
        {
            return null;
        }

        foreach (var protocolToken in cap.Protocols)
        {
            var providerId = TeamProviderIdForProtocol(teamId, protocolToken);
            if (providerId is null) continue;
            var backendRef = AgentBackendRefs.Provider(providerId);
            if (IsUsableBackend(definition, backendRef))
            {
                return backendRef;
            }
        }

        return null;
    }

    private bool IsUsableTeamProviderFor(AgentDefinition definition, string? backendRef, string teamId)
    {
        if (!AgentBackendRefs.TryParseProvider(backendRef, out var providerId)
            || !TeamProviderIds.TryParse(providerId, out var parsedTeamId, out _)
            || !string.Equals(parsedTeamId, teamId, StringComparison.Ordinal))
        {
            return false;
        }

        return IsUsableBackend(definition, backendRef);
    }

    private static string? TeamProviderIdForProtocol(string teamId, string? protocolToken) =>
        protocolToken switch
        {
            var token when string.Equals(token, ProviderProtocolNames.Anthropic, StringComparison.OrdinalIgnoreCase) =>
                TeamProviderIds.Anthropic(teamId),
            var token when string.Equals(token, ProviderProtocolNames.OpenAIResponses, StringComparison.OrdinalIgnoreCase) =>
                TeamProviderIds.OpenAIResponses(teamId),
            var token when string.Equals(token, ProviderProtocolNames.OpenAIChat, StringComparison.OrdinalIgnoreCase) =>
                TeamProviderIds.OpenAIChat(teamId),
            _ => null,
        };

    private bool IsUsableBackend(AgentDefinition definition, string? backendRef)
    {
        if (string.IsNullOrWhiteSpace(backendRef)) return false;

        if (AgentBackendRefs.TryParseProvider(backendRef, out var providerId))
        {
            if (definition.ProviderSupport is not { } cap) return false;
            var provider = providers.Find(providerId);
            return provider is { Enabled: true } && cap.SupportsProtocol(provider.Protocol);
        }

        if (AgentBackendRefs.TryParseAccount(backendRef, out var accountId))
        {
            if (string.Equals(accountId, AgentAccountRecord.DefaultId, StringComparison.Ordinal)) return true;
            if (accounts is null || definition.Accounts is null) return false;
            return accounts.GetAccounts(definition).Any(a => string.Equals(a.Id, accountId, StringComparison.Ordinal));
        }

        return false;
    }
}
