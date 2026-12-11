using Avalonia.Controls;
using Octopus.App.Collab;
using Octopus.App.Files;
using Octopus.Core.Projects;
using Octopus.Runtime;

namespace Octopus.App.Workspace;

/// <summary>
/// One content control per item, created once and kept until the item is closed: switching tabs, groups or projects only
/// changes what is shown, so a terminal's process is never touched.
/// </summary>
public interface ITabContentRegistry : IRuntimeSessionHost
{
    IAgentConversationTarget? IRuntimeSessionHost.GetOrCreateConversationTarget(Project project, ProjectItem item) =>
        GetOrCreate(project, item)?.DataContext as IAgentConversationTarget;

    IAgentConversationTarget? IRuntimeSessionHost.FindConversationTarget(string itemId)
    {
        if (Find(itemId) is Control ctrl && ctrl.DataContext is IAgentConversationTarget found)
        {
            return found;
        }
        return GetOpenAgentGuis()
            .FirstOrDefault(vm => string.Equals(vm.Item.Id, itemId, StringComparison.Ordinal));
    }

    ICollabSessionBridge? IRuntimeSessionHost.GetOrCreateCollabBridge(Project project, ProjectItem item) =>
        GetOrCreate(project, item)?.DataContext as ICollabSessionBridge;

    ICollabSessionBridge? IRuntimeSessionHost.FindCollabBridge(string itemId)
    {
        if (Find(itemId) is Control ctrl && ctrl.DataContext is ICollabSessionBridge bridge)
        {
            return bridge;
        }
        return GetOpenAgentGuis()
            .FirstOrDefault(vm => string.Equals(vm.Item.Id, itemId, StringComparison.Ordinal));
    }
    /// <summary>Raised after a heavy tab view is detached or fully released so hosts can compact now-dead visual trees.</summary>
    event Action? ViewReleased { add { } remove { } }

    Control GetOrCreate(Project project, ProjectItem item);
    /// <summary>
    /// The control of a diff tab, created once per <see cref="DiffTabRequest.Key"/>. A diff tab is not a project item:
    /// it is never saved, and <see cref="ReleaseAsync"/> with the key ends it like any other tab.
    /// </summary>
    Control GetOrCreateDiff(DiffTabRequest request);
    ITabContent? Find(string itemId);
    /// <summary>
    /// Returns every already-open (or detached-but-running) GUI agent view model without creating any new tabs.
    /// </summary>
    IReadOnlyList<AgentGui.AgentGuiTabViewModel> GetOpenAgentGuis() => [];
    /// <summary>
    /// Starts a local/sandbox GUI agent session without instantiating its XAML view tree when the tab is not yet visible.
    /// Returns true if the item is a GUI agent and its view model is now started (either attached or detached).
    /// </summary>
    bool TryEnsureAgentGuiStartedHeadless(Project project, ProjectItem item) => false;
    /// <summary>
    /// The item's tab was closed but the item keeps running: lets go of what only draws it and keeps what runs it.
    /// <see cref="GetOrCreate"/> gives it a control again; <see cref="ReleaseAsync"/> still ends it.
    /// </summary>
    void Detach(string itemId);
    /// <summary>
    /// Releases transient visual caches (such as decoded terminal inline-image bitmaps) held by open tab controls
    /// while preserving underlying session data.
    /// </summary>
    void TrimVisualCaches() { }
    /// <summary>
    /// Captures and unregisters the current owner of <paramref name="itemId"/> so any later
    /// <see cref="GetOrCreate"/> starts a replacement owner while disposal of the captured owner may be deferred
    /// across a dispatcher or async boundary. Returns null when no active owner exists to capture.
    /// </summary>
    new Func<Task>? CaptureForRelease(string itemId);
    /// <summary>
    /// Waits for any captured or in-flight release of <paramref name="itemId"/> to finish (starting any deferred
    /// captured releases for <paramref name="itemId"/>) without disturbing a currently active owner.
    /// </summary>
    new Task WaitForReleaseAsync(string itemId);
    /// <summary>
    /// Closes the content of the item (ends its process) and forgets it. A second call while the first one is still
    /// ending the process waits for the same end.
    /// </summary>
    Task ReleaseAsync(string itemId);
    /// <summary>Closes every content and waits until every process has ended, including those already being released.</summary>
    Task ReleaseAllAsync();
    /// <summary>True when a program runs in at least one tab (quitting needs a confirmation).</summary>
    Task<bool> AnyRunningChildAsync();
    /// <summary>True when a tab holds edits that are not saved (quitting needs a confirmation).</summary>
    Task<bool> AnyUnsavedChangesAsync();
    /// <summary>
    /// The absolute paths of files whose open tab (a file viewer or a diff editor) holds edits that are not on disk.
    /// Cross-file replace skips these so a write it makes can never discard what the person typed.
    /// </summary>
    IReadOnlySet<string> GetUnsavedFilePaths() => new HashSet<string>();
}
