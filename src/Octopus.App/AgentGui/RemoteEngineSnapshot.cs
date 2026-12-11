using Octopus.Agents;
using Octopus.Agents.Engine;
using Octopus.Core.Agents;
using Octopus.Remote.Protocol;

namespace Octopus.App.AgentGui;

/// <summary>
/// What the engine picker of a remote conversation can offer: exactly the agents, accounts, providers, models and effort
/// levels the host mirrored in the switchable-agent list. Accounts and provider keys live on the host, so nothing here is
/// looked up locally; the host applies the choice.
/// </summary>
public sealed class RemoteEngineSnapshot
{
    private volatile IReadOnlyList<AcpSwitchableAgentMessage> _agents = [];

    public RemoteEngineSnapshot()
    {
        Engines = new SnapshotEngineCatalog(this);
        Agents = new SnapshotAgentCatalog(this);
    }

    public IEngineCatalog Engines { get; }
    public IAgentCatalog Agents { get; }

    /// <summary>The backend the running agent is on, as the host reported it (empty for the default login).</summary>
    public string CurrentBackendRef => _agents.FirstOrDefault(a => a.IsCurrent)?.CurrentBackendRef ?? "";

    public string? CurrentBackendLabel => _agents.FirstOrDefault(a => a.IsCurrent)?.CurrentBackendLabel;

    public void Update(IReadOnlyList<AcpSwitchableAgentMessage>? agents) => _agents = agents ?? [];

    private AcpSwitchableAgentMessage? Find(string id) =>
        _agents.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase));

    private sealed class SnapshotAgentCatalog(RemoteEngineSnapshot owner) : IAgentCatalog
    {
        public IReadOnlyList<AgentDefinition> Definitions => [.. owner._agents.Select(Stub)];

        public AgentDefinition? Find(string agentId) => owner.Find(agentId) is { } agent ? Stub(agent) : null;

        public void Reload()
        {
        }

        public event EventHandler? Changed
        {
            add { }
            remove { }
        }

        private static AgentDefinition Stub(AcpSwitchableAgentMessage agent) => new() { Id = agent.Id, Name = agent.Name };
    }

    private sealed class SnapshotEngineCatalog(RemoteEngineSnapshot owner) : IEngineCatalog
    {
        public IReadOnlyList<EngineAgent> ListAgents(EngineContext context) =>
        [
            .. owner._agents.Select(a => new EngineAgent(
                a.Id,
                a.Name,
                SupportsAcp: true,
                IsCurrent: string.Equals(a.Id, context.CurrentAgentId, StringComparison.OrdinalIgnoreCase),
                a.WasInSession,
                IsDefault: false,
                a.Subtitle,
                SwitchOf(a))),
        ];

        public EngineBackendSwitch GetBackendSwitch(AgentDefinition definition, EngineContext context) =>
            owner.Find(definition.Id) is { } agent ? SwitchOf(agent) : EngineBackendSwitch.Unavailable;

        public IReadOnlyList<EngineBackend> ListBackends(AgentDefinition definition, EngineContext context) =>
            owner.Find(definition.Id)?.Backends is { } backends
                ? [.. backends.Select(b => new EngineBackend(
                    b.Ref,
                    b.Label,
                    b.Meta,
                    b.Kind == AcpSwitchableBackendKinds.Provider ? EngineBackendKind.Provider : EngineBackendKind.Account,
                    b.IsDefault))]
                : [];

        public IReadOnlyList<EngineModel> ListModels(AgentDefinition definition, string? backendRef, EngineContext context)
        {
            if (owner.Find(definition.Id) is not { } agent) return [];
            var backend = BackendOf(agent, backendRef);
            var models = backend?.Models ?? agent.Models ?? [];
            return [.. models.Select(m => new EngineModel(m.Id, m.Label, m.Note, m.ProviderName))];
        }

        // The host already sent everything it knows; the controlling device cannot ask the agent for more.
        public Task<IReadOnlyList<EngineModel>> DiscoverModelsAsync(
            AgentDefinition definition,
            string? backendRef,
            EngineContext context,
            bool refresh,
            CancellationToken cancellationToken) =>
            Task.FromResult(ListModels(definition, backendRef, context));

        public IReadOnlyList<EngineEffort> ListEfforts(AgentDefinition definition, string? backendRef, string? modelId, EngineContext context)
        {
            if (owner.Find(definition.Id) is not { } agent) return [];
            var efforts = BackendOf(agent, backendRef)?.Efforts ?? agent.Efforts ?? [];
            return [.. efforts.Select(e => new EngineEffort(e.Id, e.Label))];
        }

        public IReadOnlyList<EngineSearchHit> Search(string query, EngineContext context, int limit = 60)
        {
            var words = (query ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (words.Length == 0 || limit <= 0) return [];

            var hits = new List<EngineSearchHit>();
            foreach (var agent in owner._agents)
            {
                var isCurrent = string.Equals(agent.Id, context.CurrentAgentId, StringComparison.OrdinalIgnoreCase);
                List<(string? Ref, string? Label, List<AcpSwitchableModelMessage> Models)> targets = [];
                targets.Add((null, null, agent.Models ?? []));
                foreach (var backend in agent.Backends ?? [])
                {
                    if (backend.Models is { Count: > 0 } models)
                    {
                        targets.Add((backend.Ref, backend.Label, models));
                    }
                }
                foreach (var (backendRef, backendLabel, models) in targets)
                {
                    foreach (var model in models)
                    {
                        var haystack = $"{agent.Name} {agent.Id} {backendLabel} {model.ProviderName} {model.Label} {model.Id}";
                        if (!words.All(w => haystack.Contains(w, StringComparison.OrdinalIgnoreCase))) continue;
                        hits.Add(new EngineSearchHit(
                            agent.Id,
                            agent.Name,
                            isCurrent,
                            backendRef,
                            backendLabel,
                            new EngineModel(model.Id, model.Label, model.Note, model.ProviderName)));
                        if (hits.Count >= limit) return hits;
                    }
                }
            }
            return hits;
        }

        private static AcpSwitchableBackendMessage? BackendOf(AcpSwitchableAgentMessage agent, string? backendRef) =>
            string.IsNullOrWhiteSpace(backendRef)
                ? null
                : agent.Backends?.FirstOrDefault(b => string.Equals(b.Ref, backendRef, StringComparison.Ordinal)
                    && b.Kind == AcpSwitchableBackendKinds.Provider);

        private static EngineBackendSwitch SwitchOf(AcpSwitchableAgentMessage agent) => agent.BackendSwitch switch
        {
            "available" => EngineBackendSwitch.Available,
            "locked" => EngineBackendSwitch.LockedByTeam,
            _ => EngineBackendSwitch.Unavailable,
        };
    }
}
