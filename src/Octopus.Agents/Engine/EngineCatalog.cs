using Octopus.Agents.Providers;
using Octopus.Core.Agents;
using Octopus.Core.Settings;

namespace Octopus.Agents.Engine;

/// <summary>
/// The read-only tree behind the engine picker: agents, the backends each can run on (subscription accounts, managed
/// providers, tunnels), their models and the effort levels of a model. UI-free so the session composer, the remote tab
/// and the launcher share one set of rules.
/// </summary>
public interface IEngineCatalog
{
    IReadOnlyList<EngineAgent> ListAgents(EngineContext context);

    /// <summary>
    /// Every backend of <paramref name="definition"/>; empty when a team policy forces the team provider. A list with a
    /// single entry means there is no real choice (<see cref="EngineBackendSwitch.Unavailable"/>).
    /// </summary>
    IReadOnlyList<EngineBackend> ListBackends(AgentDefinition definition, EngineContext context);

    EngineBackendSwitch GetBackendSwitch(AgentDefinition definition, EngineContext context);

    /// <summary>Models known without running anything: the catalog (or the provider's enabled models) plus the user's own choices.</summary>
    IReadOnlyList<EngineModel> ListModels(AgentDefinition definition, string? backendRef, EngineContext context);

    /// <summary>
    /// <see cref="ListModels"/> merged with what the agent itself reports (cached unless <paramref name="refresh"/>).
    /// A managed provider has nothing to discover here, so it returns its configured models.
    /// </summary>
    Task<IReadOnlyList<EngineModel>> DiscoverModelsAsync(
        AgentDefinition definition,
        string? backendRef,
        EngineContext context,
        bool refresh,
        CancellationToken cancellationToken);

    /// <summary>Effort levels offered for a model on a backend (empty when the agent has no effort control).</summary>
    IReadOnlyList<EngineEffort> ListEfforts(AgentDefinition definition, string? backendRef, string? modelId, EngineContext context);

    /// <summary>Models of every agent and backend matching all words of <paramref name="query"/>; the current agent comes first.</summary>
    IReadOnlyList<EngineSearchHit> Search(string query, EngineContext context, int limit = 60);
}

public sealed class EngineCatalog : IEngineCatalog
{
    private readonly IAgentCatalog _catalog;
    private readonly IAgentScanner _scanner;
    private readonly Func<AgentSettings> _settings;
    private readonly IModelProviderService _providers;
    private readonly IAgentCommandCompiler _compiler;
    private readonly IModelDiscovery? _discovery;
    private readonly Func<AgentDefinition, IReadOnlyList<AgentAccountRecord>>? _accounts;
    private readonly Func<AgentDefinition, AgentInstallation?, AgentSettings, bool> _canRunInSession;
    private readonly Func<Octopus.Core.Projects.Project?, bool>? _isTeamProviderEnforced;

    /// <param name="settings">The current agent settings (profiles, default agent and model).</param>
    /// <param name="accounts">Subscription accounts of an agent; null when accounts are not available.</param>
    /// <param name="canRunInSession">
    /// Whether an agent can start as an ACP session (the app knows adapters and remote transports); by default an
    /// installed executable or a configured command is enough.
    /// </param>
    /// <param name="isTeamProviderEnforced">Whether the project's team forces the team provider.</param>
    public EngineCatalog(
        IAgentCatalog catalog,
        IAgentScanner scanner,
        Func<AgentSettings> settings,
        IModelProviderService providers,
        IAgentCommandCompiler compiler,
        IModelDiscovery? discovery = null,
        Func<AgentDefinition, IReadOnlyList<AgentAccountRecord>>? accounts = null,
        Func<AgentDefinition, AgentInstallation?, AgentSettings, bool>? canRunInSession = null,
        Func<Octopus.Core.Projects.Project?, bool>? isTeamProviderEnforced = null)
    {
        _catalog = catalog;
        _scanner = scanner;
        _settings = settings;
        _providers = providers;
        _compiler = compiler;
        _discovery = discovery;
        _accounts = accounts;
        _canRunInSession = canRunInSession ?? IsInstalledOrConfigured;
        _isTeamProviderEnforced = isTeamProviderEnforced;
    }

    public IReadOnlyList<EngineAgent> ListAgents(EngineContext context)
    {
        var agentSettings = _settings();
        var candidates = new List<EngineAgent>();
        foreach (var definition in _catalog.Definitions)
        {
            if (context.Mode == EngineMode.Session && !definition.SupportsAcp)
            {
                continue;
            }
            var profile = agentSettings.ProfileOf(definition.Id);
            var isCurrent = SameId(definition.Id, context.CurrentAgentId);
            if (!isCurrent && !profile.Enabled)
            {
                continue;
            }
            var installation = _scanner.Find(definition.Id);
            if (!isCurrent)
            {
                var launchable = context.Mode == EngineMode.Session
                    ? _canRunInSession(definition, installation, agentSettings)
                    : IsInstalledOrConfigured(definition, installation, agentSettings);
                if (!launchable)
                {
                    continue;
                }
            }

            var subtitle = NormalizeOption(profile.Model)
                ?? (installation?.Version is { Length: > 0 } version ? $"v{version}" : null);
            candidates.Add(new EngineAgent(
                definition.Id,
                definition.Name,
                definition.SupportsAcp,
                isCurrent,
                context.SessionAgentIds?.Contains(definition.Id) == true,
                SameId(definition.Id, agentSettings.DefaultAgentId),
                subtitle,
                GetBackendSwitch(definition, context)));
        }

        // Current agent, then agents already used in this conversation, then the default agent, then by name.
        candidates.Sort(static (a, b) =>
        {
            if (a.IsCurrent != b.IsCurrent) return a.IsCurrent ? -1 : 1;
            if (a.WasInSession != b.WasInSession) return a.WasInSession ? -1 : 1;
            if (a.IsDefault != b.IsDefault) return a.IsDefault ? -1 : 1;
            return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });
        return candidates;
    }

    public EngineBackendSwitch GetBackendSwitch(AgentDefinition definition, EngineContext context)
    {
        if (_isTeamProviderEnforced?.Invoke(context.Project) == true)
        {
            return definition.SupportsManagedProviders ? EngineBackendSwitch.LockedByTeam : EngineBackendSwitch.Unavailable;
        }
        return ListBackends(definition, context).Count >= 2 ? EngineBackendSwitch.Available : EngineBackendSwitch.Unavailable;
    }

    public IReadOnlyList<EngineBackend> ListBackends(AgentDefinition definition, EngineContext context)
    {
        if (_isTeamProviderEnforced?.Invoke(context.Project) == true)
        {
            return [];
        }

        var providers = definition.SupportsManagedProviders
            ? _providers.ListCompatibleProviders(definition, requireRemoteTunnel: context.IsRemoteHost)
            : [];
        var accounts = !context.IsRemoteHost && definition.Accounts is not null && _accounts is not null ? _accounts(definition) : [];
        return EngineRules.BuildBackends(accounts, providers, context.IsRemoteHost);
    }

    public IReadOnlyList<EngineModel> ListModels(AgentDefinition definition, string? backendRef, EngineContext context)
    {
        if (FindProvider(backendRef) is { } provider)
        {
            return EngineRules.ProviderModels(provider);
        }
        return NativeModels(definition, context);
    }

    public async Task<IReadOnlyList<EngineModel>> DiscoverModelsAsync(
        AgentDefinition definition,
        string? backendRef,
        EngineContext context,
        bool refresh,
        CancellationToken cancellationToken)
    {
        var known = ListModels(definition, backendRef, context);
        if (_discovery is null
            || context.IsRemoteHost
            || FindProvider(backendRef) is not null
            || definition.Capabilities.Model?.Discover is not { } discover)
        {
            return known;
        }

        var installation = _scanner.Find(definition.Id);
        if (installation is null && string.Equals(discover.Kind, "command", StringComparison.OrdinalIgnoreCase))
        {
            return known;
        }

        var discovered = await _discovery.DiscoverAsync(
            definition,
            installation?.Path ?? "",
            refresh,
            cancellationToken,
            DiscoveryEnvironment(definition, backendRef)).ConfigureAwait(false);
        if (discovered.Count == 0)
        {
            return known;
        }

        List<EngineModel> merged = [];
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (var option in discovered)
        {
            if (!string.IsNullOrWhiteSpace(option.Id) && seen.Add(option.Id))
            {
                merged.Add(ToModel(option, context.Language));
            }
        }
        foreach (var model in known)
        {
            if (seen.Add(model.Id))
            {
                merged.Add(model);
            }
        }
        return merged;
    }

    public IReadOnlyList<EngineEffort> ListEfforts(AgentDefinition definition, string? backendRef, string? modelId, EngineContext context)
    {
        if (definition.Capabilities.Effort is null)
        {
            return [];
        }

        var options = EngineRules.NarrowEfforts(_compiler.EffortOptionsFor(definition, modelId), FindProvider(backendRef), modelId);
        return [.. options.Select(o => new EngineEffort(o.Id, o.LabelFor(context.Language)))];
    }

    public IReadOnlyList<EngineSearchHit> Search(string query, EngineContext context, int limit = 60)
    {
        var words = (query ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length == 0 || limit <= 0)
        {
            return [];
        }

        var hits = new List<EngineSearchHit>();
        foreach (var agent in ListAgents(context))
        {
            var definition = _catalog.Find(agent.Id);
            if (definition is null)
            {
                continue;
            }
            var backends = ListBackends(definition, context);
            List<(string? Ref, string? Label)> targets = [];
            if (backends.Count == 0)
            {
                targets.Add((null, null));
            }
            foreach (var backend in backends)
            {
                targets.Add((backend.BackendRef, backend.IsDefaultChoice ? null : backend.Label));
            }
            foreach (var (backendRef, backendLabel) in targets)
            {
                foreach (var model in ListModels(definition, backendRef, context))
                {
                    var haystack = $"{agent.Name} {agent.Id} {backendLabel} {model.ProviderName} {model.Label} {model.Id}";
                    if (words.All(w => haystack.Contains(w, StringComparison.OrdinalIgnoreCase)))
                    {
                        hits.Add(new EngineSearchHit(agent.Id, agent.Name, agent.IsCurrent, backendRef, backendLabel, model));
                        if (hits.Count >= limit)
                        {
                            return hits;
                        }
                    }
                }
            }
        }
        return hits;
    }

    private IReadOnlyList<EngineModel> NativeModels(AgentDefinition definition, EngineContext context)
    {
        List<EngineModel> models = [];
        HashSet<string> seen = new(StringComparer.Ordinal);
        if (definition.Capabilities.Model is { } capability)
        {
            foreach (var option in capability.Options)
            {
                if (!string.IsNullOrWhiteSpace(option.Id) && seen.Add(option.Id))
                {
                    models.Add(ToModel(option, context.Language));
                }
            }
        }

        // The user's own choices stay selectable even when the catalog does not list them.
        var agentSettings = _settings();
        foreach (var own in new[] { NormalizeOption(agentSettings.ProfileOf(definition.Id).Model), NormalizeOption(agentSettings.DefaultModel) })
        {
            if (own is not null && definition.Capabilities.Model is not null && seen.Add(own))
            {
                models.Add(new EngineModel(own, own, null, null));
            }
        }
        return models;
    }

    private static EngineModel ToModel(AgentOption option, string? language) =>
        new(option.Id, option.LabelFor(language), option.NoteFor(language), null);

    private ModelProviderRecord? FindProvider(string? backendRef)
    {
        if (!AgentBackendRefs.TryParseProvider(backendRef, out var id) && !AgentBackendRefs.TryParseTunnel(backendRef, out id))
        {
            return null;
        }
        var provider = _providers.Find(id);
        return provider is { Enabled: true } ? provider : null;
    }

    private Dictionary<string, string> DiscoveryEnvironment(AgentDefinition definition, string? backendRef)
    {
        var env = new Dictionary<string, string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        if (definition.Accounts is { Env.Length: > 0 } capability
            && _accounts is not null
            && AgentBackendRefs.TryParseAccount(backendRef, out var accountId)
            && _accounts(definition).FirstOrDefault(a => string.Equals(a.Id, accountId, StringComparison.Ordinal))
                is { IsDefaultOrigin: false, Directory.Length: > 0 } account)
        {
            env[capability.Env] = account.Directory;
        }
        return env;
    }

    private static bool IsInstalledOrConfigured(AgentDefinition definition, AgentInstallation? installation, AgentSettings settings) =>
        installation is not null || !string.IsNullOrWhiteSpace(settings.ProfileOf(definition.Id).Command);

    private static string? NormalizeOption(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool SameId(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
