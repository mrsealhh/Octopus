using Octopus.Agents.Engine;
using Octopus.App.AgentGui;
using Octopus.Remote.Protocol;

namespace Octopus.App.Remote;

/// <summary>
/// Fills the switchable-agent list a host mirrors to a controlling device with what the engine picker there needs:
/// the accounts and providers of each agent on this host, their models and effort levels, and the running backend.
/// The controlling device cannot know any of this, because accounts and provider keys live on the host.
/// </summary>
internal static class HostEngineOptions
{
    public static void Describe(List<AcpSwitchableAgentMessage> agents, AgentGuiTabViewModel model)
    {
        if (model.EngineCatalog is not { } engines || model.AgentCatalog is not { } catalog) return;
        var context = model.CreateEngineContext();
        foreach (var agent in agents)
        {
            if (catalog.Find(agent.Id) is not { } definition) continue;

            agent.Models = [.. engines.ListModels(definition, null, context).Select(ToMessage)];
            agent.Efforts = [.. engines.ListEfforts(definition, null, null, context).Select(ToMessage)];
            if (agent.IsCurrent)
            {
                agent.CurrentBackendRef = model.CurrentBackendRef;
                agent.CurrentBackendLabel = model.CurrentBackendLabel;
            }

            switch (engines.GetBackendSwitch(definition, context))
            {
                case EngineBackendSwitch.LockedByTeam:
                    agent.BackendSwitch = "locked";
                    break;
                case EngineBackendSwitch.Available:
                    agent.BackendSwitch = "available";
                    agent.Backends = [.. engines.ListBackends(definition, context).Select(b => ToMessage(b, definition, engines, context))];
                    break;
            }
        }
    }

    private static AcpSwitchableBackendMessage ToMessage(EngineBackend backend, Octopus.Core.Agents.AgentDefinition definition, IEngineCatalog engines, EngineContext context)
    {
        var message = new AcpSwitchableBackendMessage
        {
            Ref = backend.BackendRef,
            Label = backend.Label,
            Meta = backend.Meta,
            Kind = backend.Kind == EngineBackendKind.Account ? AcpSwitchableBackendKinds.Account : AcpSwitchableBackendKinds.Provider,
            IsDefault = backend.IsDefaultChoice,
        };
        if (backend.Kind != EngineBackendKind.Account)
        {
            message.Models = [.. engines.ListModels(definition, backend.BackendRef, context).Select(ToMessage)];
            message.Efforts = [.. engines.ListEfforts(definition, backend.BackendRef, null, context).Select(ToMessage)];
        }
        return message;
    }

    private static AcpSwitchableModelMessage ToMessage(EngineModel model) =>
        new() { Id = model.Id, Label = model.Label, Note = model.Note, ProviderName = model.ProviderName };

    private static AcpSwitchableEffortMessage ToMessage(EngineEffort effort) => new() { Id = effort.Id, Label = effort.Label };
}
