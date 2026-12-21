using Octopus.App.AgentGui;
using Octopus.App.Bots.Channels;
using Octopus.App.Bots.Groups;
using Octopus.App.Collab;
using Octopus.Core.Bots;
using Octopus.Core.Projects;

namespace Octopus.Runtime;

/// <summary>Snapshot of a conversation's current context-window utilization and compaction support.</summary>
public readonly record struct ConversationContextUsage(long Used, long Size, bool SupportsCompaction)
{
    public double? UsagePercent => Size > 0 ? Math.Clamp((double)Used / Size * 100.0, 0.0, 100.0) : null;
}

/// <summary>
/// UI-free conversation session surface shared by desktop <c>AgentGuiTabViewModel</c> and headless
/// <c>HeadlessAcpConversation</c>, enabling Bot Channels, Bot Scheduler, Bot Groups, Project Scheduler,
/// and Collab to drive ACP sessions identically without Avalonia.
/// </summary>
public interface IAgentConversationTarget : IChannelTurnTarget, ICollabSessionBridge
{
    IReadOnlyList<AgentGuiPendingApproval> PendingApprovals { get; }

    void SetPermissionMode(string permissionMode);

    Task PrepareFreshSessionRetryAsync();

    ConversationContextUsage GetContextUsage() => default;

    List<BotGroupFileChange> ExtractLiveFileChanges(bool latestTurnOnly);

    (bool IsStreaming, string? CurrentToolTitle, int ToolCallCount) GetLiveTurnSummary(bool includeToolTitle);

    IReadOnlyList<BotGroupTraceStep> GetGroupTraceSteps();
}

/// <summary>
/// UI-free session lifecycle seam implemented by both the desktop <c>ITabContentRegistry</c> and the
/// headless <c>HeadlessSessionHost</c> (<c>HeadlessAcpManager</c> + <c>HeadlessTerminalRegistry</c>).
/// </summary>
public interface IRuntimeSessionHost
{
    /// <summary>
    /// Captures and detaches the active owner of <paramref name="itemId"/> so the caller can mutate state and
    /// subsequently invoke the returned async release delegate without touching any reopened successor.
    /// </summary>
    Func<Task>? CaptureForRelease(string itemId);

    /// <summary>Waits for any captured or in-flight release of <paramref name="itemId"/> to complete.</summary>
    Task WaitForReleaseAsync(string itemId) => Task.CompletedTask;

    /// <summary>Returns true when <paramref name="itemId"/> currently has a live running session or turn.</summary>
    bool IsSessionRunning(string itemId) => false;

    /// <summary>
    /// Ensures a live conversation session exists for (<paramref name="project"/>, <paramref name="item"/>) and
    /// returns it as an <see cref="IAgentConversationTarget"/>, or null when the item is not an ACP conversation.
    /// </summary>
    IAgentConversationTarget? GetOrCreateConversationTarget(Project project, ProjectItem item) => null;

    /// <summary>Returns an already-open conversation target for <paramref name="itemId"/> without creating one.</summary>
    IAgentConversationTarget? FindConversationTarget(string itemId) => null;

    /// <summary>
    /// Ensures a live session exists for (<paramref name="project"/>, <paramref name="item"/>) and returns its
    /// <see cref="ICollabSessionBridge"/> (conversation or terminal), or null when unsupported.
    /// </summary>
    ICollabSessionBridge? GetOrCreateCollabBridge(Project project, ProjectItem item) => GetOrCreateConversationTarget(project, item);

    /// <summary>Returns an already-open <see cref="ICollabSessionBridge"/> for <paramref name="itemId"/>.</summary>
    ICollabSessionBridge? FindCollabBridge(string itemId) => FindConversationTarget(itemId);
}
