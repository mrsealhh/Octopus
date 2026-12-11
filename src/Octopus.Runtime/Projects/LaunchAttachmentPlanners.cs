using Octopus.Agents.Mcp;
using Octopus.Agents.Signals;
using Octopus.Core.Agents;
using Octopus.Core.Projects;

namespace Octopus.App.Services;

/// <summary>CLI collaboration MCP launch attachment produced by an optional desktop collaboration injector.</summary>
public sealed record CollabCliPlan(
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string> Environment,
    IDisposable? Lease = null);

/// <summary>Optional collaboration MCP injector seam so <see cref="ItemLaunchService"/> has no desktop UI/Collab dependency.</summary>
public interface ICollabCliAttachmentPlanner
{
    string TokenEnvVariable { get; }
    string UrlEnvVariable { get; }
    bool RequiresVersionEvidence(AgentDefinition definition);
    CollabCliPlan? Plan(AgentDefinition definition, ProjectItem item, string? forwarderExecutable, string? effectiveExecutable, string? installedVersion = null);
    CollabCliPlan? PlanLease(AgentDefinition definition, ProjectItem item, string? forwarderExecutable, string? effectiveExecutable, string? installedVersion = null, string? leaseId = null);
}

/// <summary>Plugin MCP CLI launch attachment produced by an optional plugin MCP server.</summary>
public sealed record PluginMcpPlan(SignalAttachment Attachment, IDisposable? Lease = null);

/// <summary>Optional plugin MCP attachment seam so <see cref="ItemLaunchService"/> has no plugin/Jaunt dependency.</summary>
public interface IPluginMcpAttachmentPlanner
{
    PluginMcpPlan? PlanCliAttachment(
        string agentId,
        string itemId,
        string workingDirectory,
        string cacheDirectory,
        McpConfigInjector? mcpInjector = null,
        string? leaseId = null);
}
