namespace Octopus.Plugins.Runtime;

public sealed record PluginProjectItemInfo(
    string Id,
    string Kind,
    string Title,
    bool IsActive,
    bool TabClosed,
    string? AgentId = null,
    /// <summary><c>idle</c>, <c>working</c>, <c>waiting</c>, <c>done</c> or <c>error</c>.</summary>
    string Activity = "idle",
    /// <summary>The parent agent item that spawned this subagent session; null for a root item.</summary>
    string? ParentItemId = null,
    /// <summary><c>shared</c>, <c>worktree</c> or <c>read_only</c> when the session was delegated with isolation.</summary>
    string? CollabIsolation = null,
    string? WorkspaceId = null,
    /// <summary>Agent: the model chosen when it was launched, when the agent reports one.</summary>
    string? Model = null);

public sealed record PluginProjectInfo(
    string Id,
    string Name,
    string Path,
    string? Color,
    string DeviceKey = "local",
    string LocationKind = "local",
    string? SshHost = null,
    string? RemoteHost = null,
    bool IsHidden = false,
    IReadOnlyList<PluginProjectItemInfo>? Items = null,
    /// <summary>Directories of the project's branch workspaces; a session running in one belongs to the project.</summary>
    IReadOnlyList<string>? WorkspacePaths = null,
    /// <summary>The <see cref="Octopus.Core.Projects.ProjectGroup"/> the project sits in; null when it has none.</summary>
    string? GroupId = null,
    string? GroupName = null,
    /// <summary>The group's color as stored (for example <c>#4f8cff</c>), when it has one.</summary>
    string? GroupColor = null)
{
    /// <summary>A built-in icon reference, if configured, for the permission-gated project list.</summary>
    public string? Icon { get; init; }
}

public sealed record PluginProjectGroupInfo(
    string Id,
    string Name,
    string? Color,
    bool MergeWorkspaces,
    IReadOnlyList<string> ProjectIds);

/// <summary>The projects as plugins see them; implemented by the app (the plugin layer does not know its project service).</summary>
public interface IPluginProjectContext
{
    PluginProjectInfo? Current { get; }
    IReadOnlyList<PluginProjectInfo> All { get; }
    IReadOnlyList<PluginProjectGroupInfo> Groups => [];
    event EventHandler? CurrentChanged;
    /// <summary>Project list or group snapshot changed. Consumers can refresh both lists.</summary>
    event EventHandler? ProjectsChanged { add { } remove { } }
    void SelectProject(string projectId) { }
    Task SelectProjectAsync(string projectId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        SelectProject(projectId);
        return Task.CompletedTask;
    }
    void SetProjectHidden(string projectId, bool hidden) { }
    void ActivateItem(string itemId) { }
}

/// <summary>No projects: for tests and for running plugins without the app.</summary>
public sealed class NoProjects : IPluginProjectContext
{
    public PluginProjectInfo? Current => null;
    public IReadOnlyList<PluginProjectInfo> All => [];
    public event EventHandler? CurrentChanged { add { } remove { } }
    public event EventHandler? ProjectsChanged { add { } remove { } }
}
