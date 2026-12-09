using Octopus.App.Services;
using Octopus.Core.Projects;

namespace Octopus.App.Collab;

/// <summary>
/// A thread-safe, read-only view of the projects for the collaboration bus. <see cref="IProjectService"/> belongs to the
/// UI thread (its lists are mutated there), while MCP tool calls, wake-ups and remote updates run on other threads. The
/// index copies the lists into an immutable snapshot whenever the projects change (on the thread that changed them), so
/// readers never enumerate a list that is being modified. Item and project objects are shared, not copied: their scalar
/// properties are read live.
/// </summary>
public sealed class CollabProjectIndex : IDisposable
{
    private readonly IProjectService _projects;
    private Snapshot _snapshot;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (Project Project, ProjectItem Item)> _botItems = new(StringComparer.Ordinal);

    internal void TrackBotItem(Project project, ProjectItem item) => _botItems[item.Id] = (project, item);
    internal void UntrackBotItem(string itemId) => _botItems.TryRemove(itemId, out _);

    private sealed record Snapshot(
        IReadOnlyList<Project> Projects,
        IReadOnlyList<ProjectGroup> Groups,
        Project? Current,
        IReadOnlyDictionary<string, (Project Project, ProjectItem Item)> Items,
        IReadOnlyDictionary<string, IReadOnlyList<ProjectItem>> ItemsByProject,
        IReadOnlyDictionary<string, IReadOnlyList<ProjectWorkspace>> WorkspacesByProject);

    public CollabProjectIndex(IProjectService projects)
    {
        _projects = projects;
        _snapshot = Build();
        _projects.Changed += OnProjectsChanged;
    }

    public IReadOnlyList<Project> Projects => Volatile.Read(ref _snapshot).Projects;
    public IReadOnlyList<ProjectGroup> Groups => Volatile.Read(ref _snapshot).Groups;
    public Project? Current => Volatile.Read(ref _snapshot).Current;

    public ProjectItem? FindItem(string? itemId) =>
        itemId is null ? null : Volatile.Read(ref _snapshot).Items.TryGetValue(itemId, out var found)
            ? found.Item : _botItems.TryGetValue(itemId, out var bot) ? bot.Item : null;

    public Project? FindProjectOf(string? itemId) =>
        itemId is null ? null : Volatile.Read(ref _snapshot).Items.TryGetValue(itemId, out var found)
            ? found.Project : _botItems.TryGetValue(itemId, out var bot) ? bot.Project : null;

    /// <summary>The items of <paramref name="project"/> as of the last change (a copy, safe to enumerate anywhere).</summary>
    public IReadOnlyList<ProjectItem> ItemsOf(Project project) =>
        Volatile.Read(ref _snapshot).ItemsByProject.GetValueOrDefault(project.Id) ?? [];

    /// <summary>The items of <paramref name="projectId"/> as of the last change (a copy, safe to enumerate anywhere).</summary>
    public IReadOnlyList<ProjectItem> ItemsOf(string projectId) =>
        Volatile.Read(ref _snapshot).ItemsByProject.GetValueOrDefault(projectId) ?? [];

    /// <summary>The workspaces of <paramref name="projectId"/> as of the last change (a copy, safe to enumerate anywhere).</summary>
    public IReadOnlyList<ProjectWorkspace> WorkspacesOf(string projectId) =>
        Volatile.Read(ref _snapshot).WorkspacesByProject.GetValueOrDefault(projectId) ?? [];

    public ProjectWorkspace? FindWorkspace(Project project, string? workspaceId) =>
        workspaceId is null
            ? null
            : Volatile.Read(ref _snapshot).WorkspacesByProject.GetValueOrDefault(project.Id)?.FirstOrDefault(w => w.Id == workspaceId);

    /// <summary>Takes a fresh snapshot now (for changes made without a <see cref="IProjectService.Changed"/> event).</summary>
    public void Refresh() => Volatile.Write(ref _snapshot, Build());

    private void OnProjectsChanged(object? sender, ProjectChangedEventArgs e)
    {
        switch (e.Kind)
        {
            case ProjectChangeKind.CurrentProject:
            case ProjectChangeKind.Device:
                Volatile.Write(ref _snapshot, Volatile.Read(ref _snapshot) with { Current = _projects.Current });
                return;
            case ProjectChangeKind.Layout:
            case ProjectChangeKind.GroupExpanded:
            case ProjectChangeKind.Tunnels:
            case ProjectChangeKind.ProjectAccounts:
            case ProjectChangeKind.ProjectSandbox:
            case ProjectChangeKind.RunConfigurations:
            case ProjectChangeKind.ItemTitle:
            case ProjectChangeKind.Active:
                // Project/Item references are shared (scalar properties read live), so structural snapshot is unchanged.
                return;
            default:
                Refresh();
                break;
        }
    }

    private Snapshot Build()
    {
        var projects = _projects.Projects.ToArray();
        var items = new Dictionary<string, (Project, ProjectItem)>(StringComparer.Ordinal);
        var byProject = new Dictionary<string, IReadOnlyList<ProjectItem>>(StringComparer.Ordinal);
        var workspaces = new Dictionary<string, IReadOnlyList<ProjectWorkspace>>(StringComparer.Ordinal);
        foreach (var project in projects)
        {
            var projectItems = project.Items.ToArray();
            byProject[project.Id] = projectItems;
            workspaces[project.Id] = project.Workspaces.ToArray();
            foreach (var item in projectItems)
            {
                items[item.Id] = (project, item);
            }
        }
        return new Snapshot(projects, _projects.Groups.ToArray(), _projects.Current, items, byProject, workspaces);
    }

    public void Dispose() => _projects.Changed -= OnProjectsChanged;
}
