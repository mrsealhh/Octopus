using Octopus.Agents.Providers;
using Octopus.Core.Agents;

namespace Octopus.Agents.Engine;

/// <summary>
/// The rules of which backends an agent offers, what a managed provider contributes and how efforts narrow. Shared by
/// <see cref="EngineCatalog"/> (the session picker) and the launcher, which is handed its accounts and providers.
/// </summary>
public static class EngineRules
{
    /// <summary>
    /// The accounts and providers to choose between. On a remote host the choices are the controller's tunnel providers
    /// plus "follow the host's global default"; elsewhere they are the agent's accounts (or its implicit default login)
    /// followed by the managed providers.
    /// </summary>
    public static IReadOnlyList<EngineBackend> BuildBackends(
        IReadOnlyList<AgentAccountRecord> accounts,
        IReadOnlyList<ModelProviderRecord> providers,
        bool isRemoteHost,
        IReadOnlyList<ModelProviderRecord>? remoteHostProviders = null)
    {
        var result = new List<EngineBackend>();
        if (isRemoteHost)
        {
            result.Add(new EngineBackend("", "", null, EngineBackendKind.Account, IsDefaultChoice: true));
            if (remoteHostProviders is { Count: > 0 })
            {
                foreach (var provider in remoteHostProviders)
                {
                    result.Add(new EngineBackend(
                        AgentBackendRefs.Provider(provider.Id),
                        provider.Name,
                        ProviderProtocolNames.DisplayLabel(provider.Protocol),
                        EngineBackendKind.Provider));
                }
            }
            foreach (var provider in providers)
            {
                result.Add(new EngineBackend(
                    AgentBackendRefs.Tunnel(provider.Id),
                    provider.Name,
                    ProviderProtocolNames.DisplayLabel(provider.Protocol),
                    EngineBackendKind.Tunnel));
            }
            return result;
        }

        if (accounts.Count > 0)
        {
            foreach (var account in accounts)
            {
                var isDefault = account.IsDefaultOrigin && string.Equals(account.Label, "Default", StringComparison.Ordinal);
                result.Add(new EngineBackend(
                    AgentBackendRefs.Account(account.Id),
                    account.Label,
                    string.IsNullOrWhiteSpace(account.Identity) ? null : account.Identity,
                    EngineBackendKind.Account,
                    isDefault));
            }
        }
        else
        {
            result.Add(new EngineBackend("", "", null, EngineBackendKind.Account, IsDefaultChoice: true));
        }

        foreach (var provider in providers)
        {
            result.Add(new EngineBackend(
                AgentBackendRefs.Provider(provider.Id),
                provider.Name,
                ProviderProtocolNames.DisplayLabel(provider.Protocol),
                EngineBackendKind.Provider));
        }
        return result;
    }

    /// <summary>The enabled models of a managed provider.</summary>
    public static IReadOnlyList<EngineModel> ProviderModels(ModelProviderRecord provider)
    {
        List<EngineModel> models = [];
        foreach (var spec in provider.Models)
        {
            if (!spec.Enabled || string.IsNullOrWhiteSpace(spec.Id))
            {
                continue;
            }
            models.Add(new EngineModel(
                spec.Id,
                spec.EffectiveLabel,
                spec.Tier != ModelSlotTier.None ? spec.Tier.ToString() : null,
                provider.Name));
        }
        return models;
    }

    /// <summary>
    /// A managed model narrows the offered levels to what it supports (or what its id suggests when the record is
    /// silent); a native model keeps the agent's own list.
    /// </summary>
    public static IReadOnlyList<AgentOption> NarrowEfforts(IReadOnlyList<AgentOption> options, ModelProviderRecord? provider, string? modelId)
    {
        if (provider is null || string.IsNullOrWhiteSpace(modelId))
        {
            return options;
        }
        var spec = provider.Models.FirstOrDefault(m => string.Equals(m.Id, modelId, StringComparison.OrdinalIgnoreCase));
        var supported = ModelEffortInference.ResolveEffectiveEfforts(spec?.Id ?? modelId, spec?.SupportedEfforts, provider.Protocol);
        if (supported.Count == 0)
        {
            return options;
        }
        var allowed = new HashSet<string>(supported, StringComparer.OrdinalIgnoreCase);
        var narrowed = options.Where(o => allowed.Contains(o.Id)).ToList();
        return narrowed.Count > 0 ? narrowed : options;
    }
}
