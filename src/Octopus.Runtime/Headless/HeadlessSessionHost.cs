using Octopus.Agents;
using Octopus.Core.Projects;

namespace Octopus.Runtime.Headless;

/// <summary>
/// Pure-.NET <see cref="IRuntimeSessionHost"/> backed by <see cref="HeadlessAcpManager"/> and
/// <see cref="HeadlessTerminalRegistry"/> so Bot Channels, Bot Scheduler, Bot Groups, Project Scheduler,
/// and Collab operate with zero Avalonia or UI-thread overhead on <c>Octopus.Host</c> and CLI daemons.
/// </summary>
public sealed class HeadlessSessionHost(
    HeadlessAcpManager acp,
    IAgentScanner scanner,
    Func<string, bool> isAllowedAttachmentPath,
    Func<string, Func<Task>?>? terminalReleaseCapture = null,
    Func<string, bool>? isTerminalRunning = null) : IRuntimeSessionHost
{
    public Func<Task>? CaptureForRelease(string itemId)
    {
        var acpRelease = acp.CaptureForRelease(itemId);
        var termRelease = terminalReleaseCapture?.Invoke(itemId);
        if (acpRelease is null && termRelease is null)
        {
            return null;
        }
        return async () =>
        {
            if (acpRelease is not null) await acpRelease().ConfigureAwait(false);
            if (termRelease is not null) await termRelease().ConfigureAwait(false);
        };
    }

    public Task WaitForReleaseAsync(string itemId) => acp.WaitForReleaseAsync(itemId);

    public bool IsSessionRunning(string itemId) =>
        (acp.Find(itemId)?.IsRunning == true) || (isTerminalRunning?.Invoke(itemId) == true);

    public IAgentConversationTarget? GetOrCreateConversationTarget(Project project, ProjectItem item)
    {
        if (item.Kind != ProjectItemKind.Agent || string.IsNullOrWhiteSpace(item.AgentId))
        {
            return null;
        }
        var installation = scanner.Find(item.AgentId);
        return acp.GetOrCreate(project, item, installation, isAllowedAttachmentPath);
    }

    public IAgentConversationTarget? FindConversationTarget(string itemId) => acp.Find(itemId);
}
