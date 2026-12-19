using Octopus.App.Activity;
using Octopus.App.Services;
using Octopus.Core.Plugins;
using Octopus.Core.Projects;
using Octopus.Plugins.Runtime;

namespace Octopus.Runtime.Plugins;

/// <summary>
/// Lock-free, zero-UI <see cref="IPluginProjectContext"/> for headless hosts (<c>Octopus.Host</c> and CLI daemon).
/// Maintains an immutable volatile snapshot refreshed on project/activity changes so plugin threads read with zero locks.
/// </summary>
public sealed class HeadlessProjectContext : IPluginProjectContext
{
    private readonly IProjectService _projects;
    private readonly IItemActivityService? _activity;
    private volatile Snapshot _snapshot = new(null, [], []);

    private sealed record Snapshot(
        PluginProjectInfo? Current,
        IReadOnlyList<PluginProjectInfo> All,
        IReadOnlyList<PluginProjectGroupInfo> Groups);

    public HeadlessProjectContext(IProjectService projects, IItemActivityService? activity = null)
    {
        _projects = projects;
        _activity = activity;
        projects.Changed += (_, e) =>
        {
            if (e.Kind is ProjectChangeKind.Projects or ProjectChangeKind.Groups or ProjectChangeKind.CurrentProject or ProjectChangeKind.Items or ProjectChangeKind.Active or ProjectChangeKind.Workspaces)
            {
                Refresh(e.Kind);
            }
        };
        activity?.Changed += (_, _) => Refresh(ProjectChangeKind.Items);
        Refresh(ProjectChangeKind.Projects);
    }

    public PluginProjectInfo? Current => _snapshot.Current;
    public IReadOnlyList<PluginProjectInfo> All => _snapshot.All;
    public IReadOnlyList<PluginProjectGroupInfo> Groups => _snapshot.Groups;
    public event EventHandler? CurrentChanged;
    public event EventHandler? ProjectsChanged;

    public void SelectProject(string projectId)
    {
        if (string.IsNullOrWhiteSpace(projectId)) return;
        HostDispatcher.Run(() => _projects.SetCurrent(projectId));
    }

    public Task SelectProjectAsync(string projectId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(projectId)) return Task.CompletedTask;
        cancellationToken.ThrowIfCancellationRequested();
        return HostDispatcher.InvokeAsync(() => _projects.SetCurrent(projectId));
    }

    public void SetProjectHidden(string projectId, bool hidden)
    {
        if (string.IsNullOrWhiteSpace(projectId)) return;
        HostDispatcher.Post(() => _projects.SetProjectHidden(projectId, hidden));
    }

    public void ActivateItem(string itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId)) return;
        HostDispatcher.Post(() => _projects.ActivateItem(itemId));
    }

    private void Refresh(ProjectChangeKind kind)
    {
        if (kind == ProjectChangeKind.CurrentProject && _snapshot.All.Count > 0)
        {
            var nextProject = _projects.Current;
            PluginProjectInfo? nextCurrent = null;
            if (nextProject is not null)
            {
                foreach (var existing in _snapshot.All)
                {
                    if (string.Equals(existing.Id, nextProject.Id, StringComparison.Ordinal))
                    {
                        nextCurrent = existing;
                        break;
                    }
                }
                nextCurrent ??= Info(nextProject);
            }
            var changed = nextCurrent?.Id != _snapshot.Current?.Id;
            _snapshot = _snapshot with { Current = nextCurrent };
            if (changed)
            {
                CurrentChanged?.Invoke(this, EventArgs.Empty);
                ProjectsChanged?.Invoke(this, EventArgs.Empty);
            }
            return;
        }

        var projects = _projects.Projects;
        var all = new List<PluginProjectInfo>(projects.Count);
        for (var i = 0; i < projects.Count; i++)
        {
            all.Add(Info(projects[i]));
        }

        var groups = _snapshot.Groups;
        if (kind is ProjectChangeKind.Projects or ProjectChangeKind.Groups)
        {
            var members = projects.Where(p => p.GroupId is not null).ToLookup(p => p.GroupId!, p => p.Id, StringComparer.Ordinal);
            groups = _projects.Groups.Select(group => new PluginProjectGroupInfo(
                group.Id, group.Name, group.Color, group.MergeWorkspaces, [.. members[group.Id]])).ToList();
        }

        var current = _projects.Current is { } p ? Info(p) : null;
        var currentChanged = current?.Id != _snapshot.Current?.Id
            || !string.Equals(current?.Path, _snapshot.Current?.Path, StringComparison.Ordinal);
        _snapshot = new Snapshot(current, all, groups);
        if (currentChanged) CurrentChanged?.Invoke(this, EventArgs.Empty);
        if (kind is ProjectChangeKind.Projects or ProjectChangeKind.Groups or ProjectChangeKind.Items or ProjectChangeKind.Active or ProjectChangeKind.Workspaces || currentChanged)
        {
            ProjectsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private PluginProjectInfo Info(Project project)
    {
        var key = DeviceKeys.Of(project);
        var kind = project.RemoteHost is { Length: > 0 } ? "remote"
            : project.SshHost is { Length: > 0 } ? "ssh"
            : "local";
        var group = project.GroupId is { Length: > 0 } groupId
            ? _projects.Groups.FirstOrDefault(g => string.Equals(g.Id, groupId, StringComparison.Ordinal))
            : null;
        var workspaces = new Dictionary<string, ProjectWorkspace>(StringComparer.Ordinal);
        foreach (var workspace in project.Workspaces)
        {
            if (!string.IsNullOrEmpty(workspace.Id)) workspaces[workspace.Id] = workspace;
        }
        var items = new List<PluginProjectItemInfo>(project.Items.Count);
        for (var i = 0; i < project.Items.Count; i++)
        {
            var item = project.Items[i];
            items.Add(PluginProjectItemInfo.Create(
                project,
                item,
                workspaces,
                string.Equals(project.ActiveItemId, item.Id, StringComparison.Ordinal),
                (_activity?.Of(item.Id) ?? ItemActivity.Idle).ToString().ToLowerInvariant()));
        }
        return new PluginProjectInfo(
            project.Id,
            project.Name,
            project.Path,
            project.Color,
            key,
            kind,
            project.SshHost,
            project.RemoteHost,
            project.IsHidden,
            items,
            WorkspacePaths: [.. project.Workspaces.Select(w => w.Path)],
            GroupId: project.GroupId,
            GroupName: group?.Name,
            GroupColor: group?.Color);
    }
}

/// <summary>
/// Non-interactive <see cref="IPluginConsent"/> for headless hosts: automatically approves declared permissions for
/// built-in official plugins (e.g. IM channel bridges, agent usage, telemetry) and denies unexpected runtime prompts
/// from untrusted third-party plugins (which must rely on their persisted install-time grants).
/// </summary>
public sealed class HeadlessPluginConsent : IPluginConsent
{
    public Task<bool> RequestPermissionAsync(PluginHost plugin, PermissionRequest request, string? reason, CancellationToken cancellationToken)
    {
        _ = request;
        _ = reason;
        _ = cancellationToken;
        return Task.FromResult(plugin.Package.Source == PluginSource.Builtin);
    }
}
