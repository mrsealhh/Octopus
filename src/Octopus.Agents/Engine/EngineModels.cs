using Octopus.Core.Agents;
using Octopus.Core.Projects;

namespace Octopus.Agents.Engine;

/// <summary>Where the engine picker is used: inside a running conversation, or in the "+" launcher.</summary>
public enum EngineMode
{
    Session,
    Launch,
}

public enum EngineBackendKind
{
    /// <summary>A subscription account (<c>account:*</c>) or the agent's own default login.</summary>
    Account,
    /// <summary>A managed model provider (<c>provider:*</c>).</summary>
    Provider,
    /// <summary>A provider of this computer forwarded to a remote host over the encrypted tunnel (<c>tunnel:*</c>).</summary>
    Tunnel,
}

/// <summary>Whether the backend (account / provider) of an agent can be changed.</summary>
public enum EngineBackendSwitch
{
    /// <summary>Nothing to choose from (for example a single account and no compatible provider): hide the control.</summary>
    Unavailable,
    Available,
    /// <summary>A team policy forces the team provider: show the choice read-only.</summary>
    LockedByTeam,
}

/// <summary>Inputs that decide what the picker offers.</summary>
/// <param name="Mode">Session or launcher.</param>
/// <param name="Project">The project the choice is for; its team policy can lock the provider.</param>
/// <param name="IsRemoteHost">The project lives on another computer: backends are tunnels, not local accounts.</param>
/// <param name="CurrentAgentId">The agent running right now (session mode).</param>
/// <param name="SessionAgentIds">Agents that already took part in this conversation (sorted first).</param>
/// <param name="Language">BCP 47 tag used for catalog labels; null for the neutral text.</param>
public sealed record EngineContext(
    EngineMode Mode,
    Project? Project = null,
    bool IsRemoteHost = false,
    string? CurrentAgentId = null,
    IReadOnlySet<string>? SessionAgentIds = null,
    string? Language = null);

public sealed record EngineAgent(
    string Id,
    string Name,
    bool SupportsAcp,
    bool IsCurrent,
    bool WasInSession,
    bool IsDefault,
    string? Subtitle,
    EngineBackendSwitch BackendSwitch);

/// <summary>One account / provider / tunnel an agent can run on.</summary>
/// <param name="BackendRef">The unified reference (<see cref="AgentBackendRefs"/>); an empty string is "the agent's own default".</param>
/// <param name="Label">Account label or provider name; the UI localizes the entry when <paramref name="IsDefaultChoice"/>.</param>
/// <param name="Meta">Identity of the account, or the protocol of the provider.</param>
/// <param name="IsDefaultChoice">The implicit "default" login (or "follow global" on a remote host).</param>
public sealed record EngineBackend(
    string BackendRef,
    string Label,
    string? Meta,
    EngineBackendKind Kind,
    bool IsDefaultChoice = false);

/// <summary>One selectable model; <paramref name="ProviderName"/> is set for models of a managed provider.</summary>
public sealed record EngineModel(string Id, string Label, string? Note, string? ProviderName);

public sealed record EngineEffort(string Id, string Label);

/// <summary>A cross-agent search result: a model of an agent on a backend.</summary>
public sealed record EngineSearchHit(
    string AgentId,
    string AgentName,
    bool IsCurrentAgent,
    string? BackendRef,
    string? BackendLabel,
    EngineModel Model);
