using Octopus.App.Common;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Storage;

namespace Octopus.App.Services;

public sealed class ProjectService(IProjectStore store, PathComparer paths, ISettingsStore? settings = null, ISecretStore? secrets = null) : IProjectService
{
    /// <summary>Project colors are data: new projects take them in turn.</summary>
    public static readonly string[] Palette =
        ["#6366F1", "#0EA5E9", "#10B981", "#F59E0B", "#EF4444", "#EC4899", "#8B5CF6", "#14B8A6"];

    private static readonly TimeSpan SaveDelay = TimeSpan.FromMilliseconds(500);

    private readonly object _saveGate = new();
    private ProjectsDocument _document = new();
    private readonly HashSet<string> _restored = [];
    private readonly HashSet<string> _pendingRememberedActiveProjects = new(StringComparer.Ordinal);
    private readonly HashSet<string> _pendingRememberedLayoutProjects = new(StringComparer.Ordinal);
    private CancellationTokenSource? _pending;
    private Task _lastSave = Task.CompletedTask;

    public event EventHandler<ProjectChangedEventArgs>? Changed;

    public IReadOnlyList<Project> Projects => _document.Projects;

    public string ActiveDeviceKey => DeviceKeys.Normalize(_document.ActiveDeviceKey);

    public Project? Current =>
        _document.ActiveProjectId is { } activeId
            ? _document.Projects.FirstOrDefault(p => p.Id == activeId)
            : null;

    public async Task LoadAsync()
    {
        _document = await store.LoadAsync();
        _restored.Clear();
        _pendingRememberedActiveProjects.Clear();
        _pendingRememberedLayoutProjects.Clear();
        var dropped = DropRunnableItems();
        foreach (var project in _document.Projects)
        {
            foreach (var item in project.Items)
            {
                _restored.Add(item.Id);
            }
            Normalize(project);
            if (!string.IsNullOrEmpty(project.RememberedActiveItemId)
                && !string.Equals(project.ActiveItemId, project.RememberedActiveItemId, StringComparison.Ordinal))
            {
                _pendingRememberedActiveProjects.Add(project.Id);
            }
            if (ProjectLocation.IsOnRemoteHost(project)
                && !string.IsNullOrEmpty(project.RememberedDockLayout)
                && string.IsNullOrEmpty(project.DockLayout))
            {
                _pendingRememberedLayoutProjects.Add(project.Id);
            }
        }
        var current = _document.ActiveProjectId is { } savedActive
            ? _document.Projects.FirstOrDefault(p => p.Id == savedActive)
            : null;
        if (string.IsNullOrWhiteSpace(_document.ActiveDeviceKey))
        {
            _document.ActiveDeviceKey = current is not null ? DeviceKeys.Of(current) : DeviceKeys.Local;
        }
        else
        {
            _document.ActiveDeviceKey = DeviceKeys.Normalize(_document.ActiveDeviceKey);
        }
        var deviceKey = ActiveDeviceKey;
        if (current is null || !DeviceKeys.Matches(current, deviceKey))
        {
            var preferred = PickProjectForDevice(deviceKey);
            _document.ActiveProjectId = preferred?.Id;
        }
        if (Current is { } resolved)
        {
            _document.LastProjectByDevice[DeviceKeys.Of(resolved)] = resolved.Id;
        }
        Raise(ProjectChangeKind.Projects, save: dropped);
    }

    /// <summary>
    /// Open terminals are not remembered across restarts (their shell processes end with the app). Local agents stay
    /// when "Restore agents on startup" is enabled; remote host copies and disabled agents are dropped. A saved layout
    /// that named any dropped tab is cleared with them.
    /// </summary>
    private bool DropRunnableItems()
    {
        var any = false;
        foreach (var project in _document.Projects)
        {
            if (ProjectLocation.IsOnRemoteHost(project))
            {
                project.RememberedActiveItemId ??= project.ActiveItemId;
                project.RememberedDockLayout ??= project.DockLayout;
            }
            if (project.Items.RemoveAll(item => IsTransientItem(project, item)) > 0)
            {
                project.DockLayout = null;
                any = true;
            }
        }
        return any;
    }

    private bool RestoreAgentsEnabled => settings?.Current.Terminal.RestoreItemsOnStartup ?? true;

    private bool IsTransientItem(Project project, ProjectItem item) => item.Kind switch
    {
        ProjectItemKind.Terminal => true,
        ProjectItemKind.Agent => !RestoreAgentsEnabled || ProjectLocation.IsOnRemoteHost(project),
        ProjectItemKind.WebPreview => false,
        _ => false,
    };

    public Task FlushAsync()
    {
        Task previous;
        lock (_saveGate)
        {
            _pending?.Cancel();
            _pending = null;
            previous = _lastSave;
        }
        return FlushCoreAsync(previous);
    }

    private async Task FlushCoreAsync(Task previous)
    {
        try { await previous; } catch { /* a failed earlier save is retried below */ }
        await store.SaveAsync(SnapshotForSave());
    }

    // ---- projects ----

    public Project AddProject(string path, string? name = null, string? sshHost = null, bool activate = true)
    {
        var host = string.IsNullOrWhiteSpace(sshHost) ? null : sshHost.Trim();
        // A folder on another machine is that machine's path: it is kept as typed, never made absolute here.
        var full = host is null ? Path.GetFullPath(path) : RemotePath(path);
        var existing = _document.Projects.FirstOrDefault(p => p.RemoteHost is null && p.SshHost == host && (host is null ? paths.Equals(p.Path, full) : p.Path == full));
        if (existing is not null)
        {
            if (activate) SetCurrent(existing.Id);
            return existing;
        }
        var project = new Project
        {
            Path = full,
            SshHost = host,
            Name = string.IsNullOrWhiteSpace(name) ? PathText.NameOf(full) : name.Trim(),
            Color = Palette[_document.Projects.Count % Palette.Length],
        };
        if (host is null)
        {
            ClearPreviousPathClaim(full);
        }
        _document.Projects.Add(project);
        // Without a current project there is nothing on screen to keep: the new one becomes it either way.
        if (!activate && _document.ActiveProjectId is not null)
        {
            Raise(ProjectChangeKind.Projects, project);
            return project;
        }
        var deviceKey = DeviceKeys.Of(project);
        var deviceChanged = !string.Equals(ActiveDeviceKey, deviceKey, StringComparison.Ordinal);
        _document.ActiveDeviceKey = deviceKey;
        _document.ActiveProjectId = project.Id;
        _document.LastProjectByDevice[deviceKey] = project.Id;
        Raise(ProjectChangeKind.Projects, project);
        if (deviceChanged)
        {
            Raise(ProjectChangeKind.Device, project, save: false);
        }
        Raise(ProjectChangeKind.CurrentProject, project, save: false);
        return project;
    }

    public Project AddRemoteProject(string hostId, string remoteId, string path, string name)
    {
        var existing = _document.Projects.FirstOrDefault(p => p.RemoteHost == hostId && p.RemoteId == remoteId);
        if (existing is not null)
        {
            SetCurrent(existing.Id);
            return existing;
        }
        var project = new Project
        {
            Path = path,
            RemoteHost = hostId,
            RemoteId = remoteId,
            Name = string.IsNullOrWhiteSpace(name) ? PathText.NameOf(path) : name.Trim(),
            Color = Palette[_document.Projects.Count % Palette.Length],
        };
        _document.Projects.Add(project);
        var deviceKey = DeviceKeys.Of(project);
        var deviceChanged = !string.Equals(ActiveDeviceKey, deviceKey, StringComparison.Ordinal);
        _document.ActiveDeviceKey = deviceKey;
        _document.ActiveProjectId = project.Id;
        _document.LastProjectByDevice[deviceKey] = project.Id;
        Raise(ProjectChangeKind.Projects, project);
        if (deviceChanged)
        {
            Raise(ProjectChangeKind.Device, project, save: false);
        }
        Raise(ProjectChangeKind.CurrentProject, project, save: false);
        return project;
    }

    public RemoteHostSyncResult SyncRemoteHost(
        string hostId,
        IReadOnlyList<RemoteProjectSnapshot> projects,
        IReadOnlyList<RemoteProjectGroupSnapshot>? groups = null)
    {
        if (string.IsNullOrWhiteSpace(hostId))
        {
            return new RemoteHostSyncResult(0, 0, 0, new Dictionary<string, Project>(StringComparer.Ordinal));
        }

        var projectsChanged = false;
        var groupsChanged = false;
        var workspacesChanged = false;
        var currentChanged = false;

        Dictionary<string, string>? remoteToLocalGroupId = null;
        HashSet<string>? pendingLocalGroupIds = null;
        if (groups is not null)
        {
            var existingGroups = _document.Groups
                .Where(g => string.Equals(g.RemoteHost, hostId, StringComparison.Ordinal))
                .ToList();
            var existingByRemoteGroupId = new Dictionary<string, ProjectGroup>(StringComparer.Ordinal);
            foreach (var g in existingGroups)
            {
                if (!string.IsNullOrWhiteSpace(g.RemoteId))
                {
                    existingByRemoteGroupId[g.RemoteId] = g;
                }
            }

            remoteToLocalGroupId = new Dictionary<string, string>(StringComparer.Ordinal);
            List<ProjectGroup> reconciledGroups = [with(capacity: groups.Count)];
            foreach (var rg in groups)
            {
                if (string.IsNullOrWhiteSpace(rg.RemoteId) || remoteToLocalGroupId.ContainsKey(rg.RemoteId))
                {
                    continue;
                }
                var name = rg.Name.Trim();
                var color = string.IsNullOrWhiteSpace(rg.Color) ? null : rg.Color.Trim();
                if (existingByRemoteGroupId.TryGetValue(rg.RemoteId, out var existing))
                {
                    if (!string.Equals(existing.Name, name, StringComparison.Ordinal)
                        || !string.Equals(existing.Color, color, StringComparison.Ordinal)
                        || existing.MergeWorkspaces != rg.MergeWorkspaces)
                    {
                        existing.Name = name;
                        existing.Color = color;
                        existing.MergeWorkspaces = rg.MergeWorkspaces;
                        groupsChanged = true;
                    }
                    reconciledGroups.Add(existing);
                    remoteToLocalGroupId[rg.RemoteId] = existing.Id;
                }
                else
                {
                    var created = new ProjectGroup
                    {
                        Name = name,
                        Color = color,
                        MergeWorkspaces = rg.MergeWorkspaces,
                        RemoteHost = hostId,
                        RemoteId = rg.RemoteId,
                    };
                    reconciledGroups.Add(created);
                    remoteToLocalGroupId[rg.RemoteId] = created.Id;
                    groupsChanged = true;
                }
            }

            // Preserve client-created remote groups that have not yet been assigned a host RemoteId (e.g. created while
            // offline or during a transient failure) rather than silently discarding them on sync.
            foreach (var pendingGroup in existingGroups)
            {
                if (string.IsNullOrWhiteSpace(pendingGroup.RemoteId))
                {
                    reconciledGroups.Add(pendingGroup);
                    (pendingLocalGroupIds ??= new HashSet<string>(StringComparer.Ordinal)).Add(pendingGroup.Id);
                }
            }

            var keptGroupSet = new HashSet<ProjectGroup>(reconciledGroups, ReferenceEqualityComparer.Instance);
            foreach (var oldGroup in existingGroups)
            {
                if (!keptGroupSet.Contains(oldGroup))
                {
                    groupsChanged = true;
                    if (_document.ExpandedGroupId == oldGroup.Id)
                    {
                        _document.ExpandedGroupId = null;
                    }
                }
            }

            if (!existingGroups.SequenceEqual(reconciledGroups))
            {
                groupsChanged = true;
            }

            if (groupsChanged)
            {
                ReplaceScopedEntries(_document.Groups, g => string.Equals(g.RemoteHost, hostId, StringComparison.Ordinal), reconciledGroups);
            }
        }

        var existingProjects = _document.Projects
            .Where(p => string.Equals(p.RemoteHost, hostId, StringComparison.Ordinal))
            .ToList();
        var existingByRemoteId = new Dictionary<string, Project>(StringComparer.Ordinal);
        foreach (var p in existingProjects)
        {
            if (!string.IsNullOrWhiteSpace(p.RemoteId))
            {
                existingByRemoteId[p.RemoteId] = p;
            }
        }

        List<Project> reconciledProjects = [with(capacity: projects.Count)];
        var byRemoteId = new Dictionary<string, Project>(StringComparer.Ordinal);
        var relocatedProjects = new List<(Project Project, string PreviousPath)>();
        var added = 0;
        var updated = 0;
        var removed = 0;

        foreach (var rp in projects)
        {
            if (string.IsNullOrWhiteSpace(rp.RemoteId) || byRemoteId.ContainsKey(rp.RemoteId))
            {
                continue;
            }
            var name = string.IsNullOrWhiteSpace(rp.Name) ? PathText.NameOf(rp.Path) : rp.Name.Trim();
            var color = string.IsNullOrWhiteSpace(rp.Color) ? null : rp.Color.Trim();
            var icon = string.IsNullOrWhiteSpace(rp.Icon) ? null : rp.Icon.Trim();
            string? targetGroupId = null;
            if (remoteToLocalGroupId is not null
                && !string.IsNullOrWhiteSpace(rp.RemoteGroupId)
                && remoteToLocalGroupId.TryGetValue(rp.RemoteGroupId, out var mappedGroupId))
            {
                targetGroupId = mappedGroupId;
            }

            if (existingByRemoteId.TryGetValue(rp.RemoteId, out var existing))
            {
                var changed = false;
                if (!string.Equals(existing.Name, name, StringComparison.Ordinal))
                {
                    existing.Name = name;
                    changed = true;
                }
                if (!string.IsNullOrWhiteSpace(rp.Path) && !string.Equals(existing.Path, rp.Path, StringComparison.Ordinal))
                {
                    var previousPath = existing.Path;
                    existing.Path = rp.Path;
                    relocatedProjects.Add((existing, previousPath));
                    changed = true;
                }
                if (color is not null && !string.Equals(existing.Color, color, StringComparison.Ordinal))
                {
                    existing.Color = color;
                    changed = true;
                }
                if (!string.Equals(existing.Icon, icon, StringComparison.Ordinal))
                {
                    existing.Icon = icon;
                    changed = true;
                }
                if (string.IsNullOrWhiteSpace(rp.RemoteImage))
                {
                    if (existing.Image is not null)
                    {
                        existing.Image = null;
                        changed = true;
                    }
                }
                else if (!string.IsNullOrWhiteSpace(rp.CachedImage) && !string.Equals(existing.Image, rp.CachedImage, StringComparison.Ordinal))
                {
                    existing.Image = rp.CachedImage;
                    changed = true;
                }
                if (remoteToLocalGroupId is not null)
                {
                    var keepPendingGroup = targetGroupId is null
                        && existing.GroupId is not null
                        && pendingLocalGroupIds is not null
                        && pendingLocalGroupIds.Contains(existing.GroupId);
                    if (!keepPendingGroup && !string.Equals(existing.GroupId, targetGroupId, StringComparison.Ordinal))
                    {
                        existing.GroupId = targetGroupId;
                        groupsChanged = true;
                        changed = true;
                    }
                }
                if (SyncProjectWorkspaces(existing, rp.Workspaces))
                {
                    workspacesChanged = true;
                    changed = true;
                }
                if (SyncProjectOrderMetadata(existing, rp))
                {
                    changed = true;
                }
                if (changed)
                {
                    updated++;
                    projectsChanged = true;
                }
                reconciledProjects.Add(existing);
                byRemoteId[rp.RemoteId] = existing;
            }
            else
            {
                var created = new Project
                {
                    Path = rp.Path,
                    RemoteHost = hostId,
                    RemoteId = rp.RemoteId,
                    Name = name,
                    Color = color ?? Palette[(_document.Projects.Count + added) % Palette.Length],
                    Icon = icon,
                    Image = !string.IsNullOrWhiteSpace(rp.RemoteImage) && !string.IsNullOrWhiteSpace(rp.CachedImage)
                        ? rp.CachedImage
                        : null,
                    GroupId = remoteToLocalGroupId is not null ? targetGroupId : null,
                    Workspaces = rp.Workspaces is { Count: > 0 } ? [.. rp.Workspaces] : [],
                    ItemSortMode = rp.ItemSortMode ?? ProjectItemSortMode.Auto,
                    PinnedItemIds = rp.PinnedItemIds is { Count: > 0 } ? [.. rp.PinnedItemIds] : [],
                    ManualItemOrder = rp.ManualItemOrder is { Count: > 0 } ? [.. rp.ManualItemOrder] : [],
                };
                reconciledProjects.Add(created);
                byRemoteId[rp.RemoteId] = created;
                added++;
                projectsChanged = true;
                if (created.GroupId is not null)
                {
                    groupsChanged = true;
                }
            }
        }

        var keptProjectSet = new HashSet<Project>(reconciledProjects, ReferenceEqualityComparer.Instance);
        var removedProjects = new List<Project>();
        var activeRemoved = false;
        foreach (var oldProject in existingProjects)
        {
            if (keptProjectSet.Contains(oldProject))
            {
                continue;
            }
            removed++;
            removedProjects.Add(oldProject);
            projectsChanged = true;
            if (oldProject.GroupId is not null)
            {
                groupsChanged = true;
            }
            foreach (var k in _document.LastProjectByDevice.Where(kv => kv.Value == oldProject.Id).Select(kv => kv.Key).ToList())
            {
                _document.LastProjectByDevice.Remove(k);
            }
            foreach (var item in oldProject.Items)
            {
                _restored.Remove(item.Id);
            }
            if (_document.ActiveProjectId == oldProject.Id)
            {
                activeRemoved = true;
            }
        }

        if (!existingProjects.SequenceEqual(reconciledProjects))
        {
            projectsChanged = true;
            ReplaceScopedEntries(_document.Projects, p => string.Equals(p.RemoteHost, hostId, StringComparison.Ordinal), reconciledProjects);
        }

        var hostDeviceKey = DeviceKeys.Remote(hostId);
        if (activeRemoved)
        {
            var next = PickProjectForDevice(ActiveDeviceKey);
            _document.ActiveProjectId = next?.Id;
            if (next is not null)
            {
                _document.LastProjectByDevice[ActiveDeviceKey] = next.Id;
            }
            currentChanged = true;
        }
        else if (string.Equals(ActiveDeviceKey, hostDeviceKey, StringComparison.Ordinal)
            && _document.ActiveProjectId is null
            && reconciledProjects.Count > 0)
        {
            var next = PickProjectForDevice(hostDeviceKey);
            if (next is not null)
            {
                _document.ActiveProjectId = next.Id;
                _document.LastProjectByDevice[hostDeviceKey] = next.Id;
                currentChanged = true;
            }
        }

        if (removedProjects.Count > 0 || relocatedProjects.Count > 0)
        {
            // Emit each removed project individually so session/collab cleanup consumers see every gone project even
            // when no dock controller was ever opened for it, and emit each relocated project with its PreviousPath so
            // explorer/shell/dock listeners invalidate stale path caches and open tabs.
            for (var i = 0; i < removedProjects.Count; i++)
            {
                var save = i == removedProjects.Count - 1 && relocatedProjects.Count == 0;
                Raise(ProjectChangeKind.Projects, removedProjects[i], save: save, remoteHost: hostId);
            }
            for (var i = 0; i < relocatedProjects.Count; i++)
            {
                var (relocatedProject, previousPath) = relocatedProjects[i];
                var save = i == relocatedProjects.Count - 1;
                Raise(ProjectChangeKind.Projects, relocatedProject, save: save, remoteHost: hostId, previousPath: previousPath);
            }
        }
        else if (projectsChanged)
        {
            Raise(ProjectChangeKind.Projects, remoteHost: hostId);
        }
        if (groupsChanged)
        {
            Raise(ProjectChangeKind.Groups, save: !projectsChanged, remoteHost: hostId);
        }
        if (workspacesChanged)
        {
            Raise(ProjectChangeKind.Workspaces, save: !projectsChanged && !groupsChanged, remoteHost: hostId);
        }
        if (currentChanged)
        {
            Raise(ProjectChangeKind.CurrentProject, Current, save: false, remoteHost: hostId);
        }

        return new RemoteHostSyncResult(added, updated, removed, byRemoteId);
    }

    public void SetRemoteProjectImage(string projectId, string? image)
    {
        var project = Find(projectId);
        if (project is null || project.RemoteHost is null)
        {
            return;
        }
        var normalized = string.IsNullOrWhiteSpace(image) ? null : image.Trim();
        if (string.Equals(project.Image, normalized, StringComparison.Ordinal))
        {
            return;
        }
        project.Image = normalized;
        Raise(ProjectChangeKind.Projects, project, remoteHost: project.RemoteHost);
    }

    private static void ReplaceScopedEntries<T>(List<T> list, Predicate<T> belongsToScope, List<T> replacement)
    {
        var firstIndex = list.FindIndex(belongsToScope);
        if (firstIndex < 0)
        {
            list.AddRange(replacement);
            return;
        }
        list.RemoveAll(belongsToScope);
        list.InsertRange(Math.Min(firstIndex, list.Count), replacement);
    }

    private static bool SyncProjectWorkspaces(Project project, IReadOnlyList<ProjectWorkspace>? incoming)
    {
        var next = incoming ?? [];
        if (project.Workspaces.Count == 0 && next.Count == 0)
        {
            return false;
        }
        var existingById = project.Workspaces.ToDictionary(w => w.Id, StringComparer.Ordinal);
        var changed = project.Workspaces.Count != next.Count;
        List<ProjectWorkspace> merged = [with(capacity: next.Count)];
        for (var i = 0; i < next.Count; i++)
        {
            var src = next[i];
            if (existingById.TryGetValue(src.Id, out var prev))
            {
                if (!changed
                    && (i >= project.Workspaces.Count
                        || !ReferenceEquals(project.Workspaces[i], prev)
                        || !string.Equals(prev.Name, src.Name, StringComparison.Ordinal)
                        || !string.Equals(prev.Branch, src.Branch, StringComparison.Ordinal)
                        || !string.Equals(prev.Path, src.Path, StringComparison.Ordinal)
                        || prev.IsDelegated != src.IsDelegated
                        || !string.Equals(prev.BaseRef, src.BaseRef, StringComparison.Ordinal)
                        || !string.Equals(prev.OriginDeviceId, src.OriginDeviceId, StringComparison.Ordinal)
                        || !string.Equals(prev.OriginDeviceName, src.OriginDeviceName, StringComparison.Ordinal)
                        || !string.Equals(prev.OriginSessionTitle, src.OriginSessionTitle, StringComparison.Ordinal)
                        || prev.SyncState != src.SyncState
                        || !string.Equals(prev.FetchedLocalBranch, src.FetchedLocalBranch, StringComparison.Ordinal)
                        || !string.Equals(prev.OriginFetchedHeadSha, src.OriginFetchedHeadSha, StringComparison.Ordinal)
                        || !TaskLinkEquals(prev.Task, src.Task)))
                {
                    changed = true;
                }
                prev.Name = src.Name;
                prev.Branch = src.Branch;
                prev.Path = src.Path;
                prev.IsDelegated = src.IsDelegated;
                prev.BaseRef = src.BaseRef;
                prev.OriginDeviceId = src.OriginDeviceId;
                prev.OriginDeviceName = src.OriginDeviceName;
                prev.OriginSessionTitle = src.OriginSessionTitle;
                prev.SyncState = src.SyncState;
                prev.FetchedLocalBranch = src.FetchedLocalBranch;
                prev.OriginFetchedHeadSha = src.OriginFetchedHeadSha;
                prev.Task = src.Task;
                merged.Add(prev);
            }
            else
            {
                changed = true;
                merged.Add(src);
            }
        }
        if (!changed)
        {
            return false;
        }
        project.Workspaces.Clear();
        project.Workspaces.AddRange(merged);
        return true;
    }

    private static bool TaskLinkEquals(WorkspaceTaskLink? a, WorkspaceTaskLink? b) =>
        ReferenceEquals(a, b)
        || (a is not null && b is not null
            && a.Kind == b.Kind
            && string.Equals(a.Key, b.Key, StringComparison.Ordinal)
            && string.Equals(a.Title, b.Title, StringComparison.Ordinal)
            && string.Equals(a.Url, b.Url, StringComparison.Ordinal));

    /// <summary>The folder as typed, without a trailing slash (the root stays "/").</summary>
    private static string RemotePath(string path)
    {
        var trimmed = path.Trim();
        var result = trimmed.TrimEnd('/');
        return result.Length == 0 && trimmed.Length > 0 ? "/" : result;
    }

    public void RemoveProject(string projectId)
    {
        var project = Find(projectId);
        // Mirrored remote projects are host-authoritative: only host sync removes them (use Hide locally instead).
        if (project is null || ProjectLocation.IsOnRemoteHost(project))
        {
            return;
        }
        var deviceKey = DeviceKeys.Of(project);
        var sameDevice = _document.Projects.Where(p => DeviceKeys.Matches(p, deviceKey)).ToList();
        var sameDeviceIndex = sameDevice.IndexOf(project);
        _document.Projects.Remove(project);
        foreach (var k in _document.LastProjectByDevice.Where(kv => kv.Value == projectId).Select(kv => kv.Key).ToList())
        {
            _document.LastProjectByDevice.Remove(k);
        }
        var wasCurrent = _document.ActiveProjectId == projectId;
        if (wasCurrent)
        {
            var remainingOnDevice = _document.Projects.Where(p => DeviceKeys.Matches(p, ActiveDeviceKey)).ToList();
            if (remainingOnDevice.Count > 0)
            {
                var next = remainingOnDevice[Math.Min(Math.Max(0, sameDeviceIndex), remainingOnDevice.Count - 1)];
                _document.ActiveProjectId = next.Id;
                _document.LastProjectByDevice[ActiveDeviceKey] = next.Id;
            }
            else
            {
                _document.ActiveProjectId = null;
            }
        }
        foreach (var item in project.Items)
        {
            _restored.Remove(item.Id);
        }
        if (secrets?.IsAvailable == true && project.RunConfigurations.Count > 0)
        {
            foreach (var config in project.RunConfigurations)
            {
                foreach (var key in config.SecretEnvKeys)
                {
                    _ = secrets.DeleteAsync(RunConfigSecrets.SecretServiceName, RunConfigSecrets.SecretName(project.Id, config.Id, key));
                }
            }
        }
        Raise(ProjectChangeKind.Projects, project);
        if (wasCurrent)
        {
            Raise(ProjectChangeKind.CurrentProject, Current, save: false);
        }
    }

    public int RemoveRemoteHostProjects(string hostId, string? fallbackDeviceKey = null)
    {
        if (string.IsNullOrWhiteSpace(hostId))
        {
            return 0;
        }

        var normalizedHostId = hostId.Trim();
        var deviceKey = DeviceKeys.Remote(normalizedHostId);
        var toRemove = _document.Projects
            .Where(p => string.Equals(p.RemoteHost, normalizedHostId, StringComparison.Ordinal))
            .ToList();
        var removedIds = toRemove.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        var removedLast = _document.LastProjectByDevice.Remove(deviceKey);
        foreach (var k in _document.LastProjectByDevice.Where(kv => removedIds.Contains(kv.Value)).Select(kv => kv.Key).ToList())
        {
            _document.LastProjectByDevice.Remove(k);
            removedLast = true;
        }
        var removedAppearance = _document.DeviceAppearances.Remove(deviceKey);
        var wasActiveDevice = string.Equals(ActiveDeviceKey, deviceKey, StringComparison.Ordinal);

        if (toRemove.Count == 0 && !removedLast && !removedAppearance && !wasActiveDevice)
        {
            return 0;
        }

        var wasCurrent = _document.ActiveProjectId is { } activeId && removedIds.Contains(activeId);
        foreach (var project in toRemove)
        {
            _document.Projects.Remove(project);
            foreach (var item in project.Items)
            {
                _restored.Remove(item.Id);
            }
            if (secrets?.IsAvailable == true && project.RunConfigurations.Count > 0)
            {
                foreach (var config in project.RunConfigurations)
                {
                    foreach (var key in config.SecretEnvKeys)
                    {
                        _ = secrets.DeleteAsync(RunConfigSecrets.SecretServiceName, RunConfigSecrets.SecretName(project.Id, config.Id, key));
                    }
                }
            }
        }

        var previousActiveId = _document.ActiveProjectId;
        if (wasActiveDevice)
        {
            var nextDevice = string.IsNullOrWhiteSpace(fallbackDeviceKey)
                ? DeviceKeys.Local
                : DeviceKeys.Normalize(fallbackDeviceKey);
            if (string.Equals(nextDevice, deviceKey, StringComparison.Ordinal))
            {
                nextDevice = DeviceKeys.Local;
            }
            _document.ActiveDeviceKey = nextDevice;
            var next = PickProjectForDevice(nextDevice);
            _document.ActiveProjectId = next?.Id;
            if (next is not null)
            {
                _document.LastProjectByDevice[nextDevice] = next.Id;
            }
        }
        else if (wasCurrent)
        {
            var next = PickProjectForDevice(ActiveDeviceKey);
            _document.ActiveProjectId = next?.Id;
            if (next is not null)
            {
                _document.LastProjectByDevice[ActiveDeviceKey] = next.Id;
            }
        }

        if (toRemove.Count > 0)
        {
            Raise(ProjectChangeKind.Projects, toRemove[0]);
        }
        if (wasActiveDevice || removedAppearance || toRemove.Count == 0)
        {
            Raise(ProjectChangeKind.Device, Current, save: toRemove.Count == 0);
        }
        if (wasCurrent || !string.Equals(previousActiveId, _document.ActiveProjectId, StringComparison.Ordinal))
        {
            Raise(ProjectChangeKind.CurrentProject, Current, save: false);
        }

        return toRemove.Count;
    }

    public void RenameProject(string projectId, string name)
    {
        var project = Find(projectId);
        if (project is null || ProjectLocation.IsOnRemoteHost(project) || string.IsNullOrWhiteSpace(name) || project.Name == name.Trim())
        {
            return;
        }
        project.Name = name.Trim();
        Raise(ProjectChangeKind.Projects, project);
    }

    public ProjectRelocateResult RelocateProject(string projectId, string newPath)
    {
        var project = Find(projectId);
        if (project is null)
        {
            return new ProjectRelocateResult(false, Error: ProjectRelocateError.ProjectNotFound);
        }
        if (!ProjectLocation.IsOnThisComputer(project))
        {
            return new ProjectRelocateResult(false, Project: project, Error: ProjectRelocateError.UnsupportedLocation);
        }
        if (!TryNormalizeLocalDirectoryPath(newPath, out var normalized, out var pathError))
        {
            return new ProjectRelocateResult(false, Project: project, PreviousPath: project.Path, Error: pathError);
        }
        if (File.Exists(normalized))
        {
            return new ProjectRelocateResult(false, Project: project, PreviousPath: project.Path, NewPath: normalized, Error: ProjectRelocateError.NotADirectory);
        }
        if (!Directory.Exists(normalized))
        {
            return new ProjectRelocateResult(false, Project: project, PreviousPath: project.Path, NewPath: normalized, Error: ProjectRelocateError.DirectoryNotFound);
        }

        var normalizedReal = SafeResolveRealPath(normalized);
        var conflict = _document.Projects.FirstOrDefault(p =>
            p.Id != project.Id
            && ProjectLocation.IsOnThisComputer(p)
            && IsSameLocalDirectory(p.Path, normalized, normalizedReal));
        if (conflict is not null)
        {
            return new ProjectRelocateResult(
                false,
                Project: project,
                PreviousPath: project.Path,
                NewPath: normalized,
                Error: ProjectRelocateError.PathAlreadyInUse,
                ConflictingProject: conflict);
        }

        var previousPath = project.Path;
        var pathChanged = !string.Equals(previousPath, normalized, StringComparison.Ordinal);
        project.Path = normalized;

        if (!string.IsNullOrWhiteSpace(previousPath) && pathChanged)
        {
            RecordRelocatedPreviousPath(project, previousPath, normalized);
            var remappedWorkspaces = RemapProjectWorkspaces(project, previousPath, normalized);
            RemapProjectItems(project, previousPath, normalized, remappedWorkspaces);
            MigrateProjectBudgetLimit(previousPath, normalized);
        }

        Raise(ProjectChangeKind.Projects, project, save: pathChanged, previousPath: previousPath);
        return new ProjectRelocateResult(true, Project: project, PreviousPath: previousPath, NewPath: normalized);
    }

    public void UpdateRemoteProjectPath(string projectId, string path)
    {
        var project = Find(projectId);
        if (project is null || !ProjectLocation.IsOnRemoteHost(project) || string.IsNullOrWhiteSpace(path))
        {
            return;
        }
        var normalized = RemotePath(path);
        if (string.Equals(project.Path, normalized, StringComparison.Ordinal))
        {
            return;
        }
        var previousPath = project.Path;
        project.Path = normalized;
        Raise(ProjectChangeKind.Projects, project, remoteHost: project.RemoteHost, previousPath: previousPath);
    }

    /// <summary>Validates and normalizes a local filesystem path for project relocation.</summary>
    public static bool TryNormalizeLocalDirectoryPath(string? rawPath, out string normalizedPath, out ProjectRelocateError error)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            normalizedPath = "";
            error = ProjectRelocateError.PathRequired;
            return false;
        }
        var expanded = WorkspacePaths.ExpandHome(rawPath);
        if (expanded.Length == 0
            || expanded.Contains('\0')
            || expanded.IndexOfAny(Path.GetInvalidPathChars()) >= 0
            || !Path.IsPathFullyQualified(expanded))
        {
            normalizedPath = "";
            error = ProjectRelocateError.InvalidPath;
            return false;
        }
        if (Path.DirectorySeparatorChar == '\\' && HasInvalidWindowsColon(expanded))
        {
            normalizedPath = "";
            error = ProjectRelocateError.InvalidPath;
            return false;
        }
        try
        {
            var full = Path.GetFullPath(expanded);
            normalizedPath = Path.TrimEndingDirectorySeparator(full);
            if (normalizedPath.Length == 0)
            {
                error = ProjectRelocateError.InvalidPath;
                return false;
            }
            error = ProjectRelocateError.None;
            return true;
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
        {
            normalizedPath = "";
            error = ProjectRelocateError.InvalidPath;
            return false;
        }
    }

    private static bool HasInvalidWindowsColon(string path)
    {
        // Only a drive-letter colon at index 1 (e.g. C:\...) is valid in a standard Windows filesystem path.
        var start = path.Length >= 2 && char.IsLetter(path[0]) && path[1] == ':' ? 2 : 0;
        return path.IndexOf(':', start) >= 0;
    }

    private bool IsSameLocalDirectory(string existingPath, string candidatePath, string? candidateRealPath)
    {
        if (string.IsNullOrWhiteSpace(existingPath))
        {
            return false;
        }
        var normalizedExisting = TryFullPathOrRaw(existingPath);
        if (paths.Equals(normalizedExisting, candidatePath))
        {
            return true;
        }
        if (candidateRealPath is not null && Directory.Exists(normalizedExisting))
        {
            var existingReal = SafeResolveRealPath(normalizedExisting);
            if (existingReal is not null && paths.Equals(existingReal, candidateRealPath))
            {
                return true;
            }
        }
        return false;
    }

    private static string TryFullPathOrRaw(string path)
    {
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch
        {
            return path;
        }
    }

    private static string? SafeResolveRealPath(string path)
    {
        try
        {
            return Path.TrimEndingDirectorySeparator(RealPath.Resolve(path));
        }
        catch
        {
            return null;
        }
    }

    private void ClearPreviousPathClaim(string path)
    {
        var normalized = TryFullPathOrRaw(path);
        foreach (var existing in _document.Projects)
        {
            if (ProjectLocation.IsOnThisComputer(existing) && existing.PreviousPaths.Count > 0)
            {
                existing.PreviousPaths.RemoveAll(p => paths.Equals(TryFullPathOrRaw(p), normalized));
            }
        }
    }

    private void RecordRelocatedPreviousPath(Project project, string previousPath, string newPath)
    {
        var normalizedPrevious = TryFullPathOrRaw(previousPath);
        ClearPreviousPathClaim(newPath);
        if (!paths.Equals(normalizedPrevious, newPath)
            && !project.PreviousPaths.Any(p => paths.Equals(TryFullPathOrRaw(p), normalizedPrevious)))
        {
            project.PreviousPaths.Add(normalizedPrevious);
        }
    }

    private Dictionary<string, (string OldPath, string NewPath)> RemapProjectWorkspaces(Project project, string previousPath, string newPath)
    {
        var remapped = new Dictionary<string, (string OldPath, string NewPath)>(StringComparer.Ordinal);
        if (project.Workspaces.Count == 0)
        {
            return remapped;
        }
        var normalizedPrevious = TryFullPathOrRaw(previousPath);
        var newIsInsideOld = !paths.Equals(normalizedPrevious, newPath)
            && paths.IsUnderOrEqual(normalizedPrevious, newPath);

        foreach (var ws in project.Workspaces)
        {
            if (string.IsNullOrWhiteSpace(ws.Path))
            {
                continue;
            }
            var normalizedWs = TryFullPathOrRaw(ws.Path);
            if (!paths.IsUnderOrEqual(normalizedPrevious, normalizedWs))
            {
                continue;
            }
            // When relocating into a subfolder of the old root, leave worktrees that already live under the new root untouched.
            if (newIsInsideOld && paths.IsUnderOrEqual(newPath, normalizedWs))
            {
                continue;
            }
            var candidate = RemapSubpath(normalizedPrevious, newPath, normalizedWs);
            if (candidate is null || paths.Equals(normalizedWs, candidate))
            {
                continue;
            }
            // Remap when the moved worktree exists at the new location (or when old path vanished and new target exists).
            if (Directory.Exists(candidate))
            {
                var oldWsPath = ws.Path;
                ws.Path = candidate;
                remapped[ws.Id] = (TryFullPathOrRaw(oldWsPath), candidate);
            }
        }
        return remapped;
    }

    private void RemapProjectItems(
        Project project,
        string previousPath,
        string newPath,
        IReadOnlyDictionary<string, (string OldPath, string NewPath)> remappedWorkspaces)
    {
        var normalizedPrevious = TryFullPathOrRaw(previousPath);
        var newIsInsideOld = !paths.Equals(normalizedPrevious, newPath)
            && paths.IsUnderOrEqual(normalizedPrevious, newPath);

        foreach (var item in project.Items)
        {
            if (!string.IsNullOrEmpty(item.WorkspaceId))
            {
                // Worktree-bound items stay linked to their ProjectWorkspace record and only remap when that workspace moved.
                if (remappedWorkspaces.TryGetValue(item.WorkspaceId, out var wsMove))
                {
                    RemapItemPaths(item, wsMove.OldPath, wsMove.NewPath, allowRootFallbackWhenMissing: true);
                }
                continue;
            }
            RemapItemPaths(item, normalizedPrevious, newPath, allowRootFallbackWhenMissing: true, newIsInsideOld: newIsInsideOld);
        }
    }

    private void RemapItemPaths(
        ProjectItem item,
        string oldRoot,
        string newRoot,
        bool allowRootFallbackWhenMissing,
        bool newIsInsideOld = false)
    {
        if (item.Kind is ProjectItemKind.Terminal or ProjectItemKind.Agent
            && !string.IsNullOrWhiteSpace(item.WorkingDirectory))
        {
            var normalizedDir = TryFullPathOrRaw(item.WorkingDirectory);
            if (!paths.IsUnderOrEqual(oldRoot, normalizedDir))
            {
                return;
            }
            if (newIsInsideOld && paths.IsUnderOrEqual(newRoot, normalizedDir))
            {
                return;
            }
            if (paths.Equals(oldRoot, normalizedDir))
            {
                item.WorkingDirectory = newRoot;
            }
            else
            {
                var remapped = RemapSubpath(oldRoot, newRoot, normalizedDir);
                if (remapped is not null && Directory.Exists(remapped))
                {
                    item.WorkingDirectory = remapped;
                }
                else if (allowRootFallbackWhenMissing && !Directory.Exists(normalizedDir))
                {
                    item.WorkingDirectory = newRoot;
                }
            }
        }
        else if (item.Kind == ProjectItemKind.File
            && item.RemotePath is null
            && !string.IsNullOrWhiteSpace(item.FilePath))
        {
            var normalizedFile = TryFullPathOrRaw(item.FilePath);
            if (!paths.IsUnderOrEqual(oldRoot, normalizedFile))
            {
                return;
            }
            if (newIsInsideOld && paths.IsUnderOrEqual(newRoot, normalizedFile))
            {
                return;
            }
            var remapped = RemapSubpath(oldRoot, newRoot, normalizedFile);
            if (remapped is not null && File.Exists(remapped))
            {
                item.FilePath = remapped;
            }
        }
        else if (item.Kind == ProjectItemKind.WebPreview
            && !string.IsNullOrWhiteSpace(item.PreviewFilePath))
        {
            var normalizedFile = TryFullPathOrRaw(item.PreviewFilePath);
            if (!paths.IsUnderOrEqual(oldRoot, normalizedFile))
            {
                return;
            }
            if (newIsInsideOld && paths.IsUnderOrEqual(newRoot, normalizedFile))
            {
                return;
            }
            var remapped = RemapSubpath(oldRoot, newRoot, normalizedFile);
            if (remapped is not null && File.Exists(remapped))
            {
                item.PreviewFilePath = remapped;
            }
        }
    }

    private void MigrateProjectBudgetLimit(string previousPath, string newPath)
    {
        if (settings is null)
        {
            return;
        }
        var normalizedPrevious = TryFullPathOrRaw(previousPath);
        if (paths.Equals(normalizedPrevious, newPath))
        {
            return;
        }
        var currentLimits = settings.Current.UsageBudget.PerProjectDailyLimits;
        var hasMatchingKey = false;
        foreach (var key in currentLimits.Keys)
        {
            if (IsMatchingLocalBudgetKey(key, normalizedPrevious))
            {
                hasMatchingKey = true;
                break;
            }
        }
        if (!hasMatchingKey)
        {
            return;
        }

        settings.Update(s =>
        {
            var limits = s.UsageBudget.PerProjectDailyLimits;
            var matchedKeys = new List<string>();
            double? migratedLimit = null;
            foreach (var (key, value) in limits)
            {
                if (IsMatchingLocalBudgetKey(key, normalizedPrevious))
                {
                    matchedKeys.Add(key);
                    if (value > 0)
                    {
                        migratedLimit = migratedLimit is { } current ? Math.Min(current, value) : value;
                    }
                }
            }
            if (matchedKeys.Count == 0)
            {
                return;
            }
            foreach (var key in matchedKeys)
            {
                limits.Remove(key);
            }
            if (migratedLimit is > 0)
            {
                double? existingTarget = null;
                var existingTargetKeys = new List<string>();
                foreach (var (key, value) in limits)
                {
                    if (IsMatchingLocalBudgetKey(key, newPath))
                    {
                        existingTargetKeys.Add(key);
                        if (value > 0)
                        {
                            existingTarget = existingTarget is { } current ? Math.Min(current, value) : value;
                        }
                    }
                }
                foreach (var key in existingTargetKeys)
                {
                    limits.Remove(key);
                }
                limits[newPath] = existingTarget is > 0
                    ? Math.Min(existingTarget.Value, migratedLimit.Value)
                    : migratedLimit.Value;
            }
        });
    }

    private bool IsMatchingLocalBudgetKey(string key, string normalizedPath) =>
        !string.IsNullOrWhiteSpace(key)
        && key != "?"
        && Path.IsPathFullyQualified(key)
        && paths.Equals(TryFullPathOrRaw(key), normalizedPath);

    private static string? RemapSubpath(string oldRoot, string newRoot, string fullPath)
    {
        try
        {
            var relative = Path.GetRelativePath(oldRoot, TryFullPathOrRaw(fullPath));
            if (string.IsNullOrEmpty(relative) || relative == ".")
            {
                return newRoot;
            }
            if (Path.IsPathRooted(relative)
                || relative == ".."
                || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                || relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
            {
                return null;
            }
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(newRoot, relative)));
        }
        catch
        {
            return null;
        }
    }

    public void SetProjectColor(string projectId, string? color)
    {
        var project = Find(projectId);
        if (project is null || ProjectLocation.IsOnRemoteHost(project))
        {
            return;
        }
        project.Color = color;
        Raise(ProjectChangeKind.Projects, project);
    }

    public void SetProjectAppearance(string projectId, string? color, string? icon, string? image)
    {
        var project = Find(projectId);
        if (project is null || ProjectLocation.IsOnRemoteHost(project))
        {
            return;
        }
        project.Color = string.IsNullOrWhiteSpace(color) ? project.Color : color;
        project.Icon = string.IsNullOrWhiteSpace(icon) ? null : icon;
        project.Image = string.IsNullOrWhiteSpace(image) ? null : image;
        Raise(ProjectChangeKind.Projects, project);
    }

    public void SetProjectAgentAccount(string projectId, string agentId, string? accountId)
    {
        var project = Find(projectId);
        if (project is null || string.IsNullOrWhiteSpace(agentId))
        {
            return;
        }
        var key = agentId.Trim();
        var value = string.IsNullOrWhiteSpace(accountId) ? null : accountId.Trim();
        project.AgentAccounts ??= [];
        if (value is null)
        {
            if (!project.AgentAccounts.Remove(key)) return;
        }
        else
        {
            if (project.AgentAccounts.TryGetValue(key, out var existing) && existing == value) return;
            project.AgentAccounts[key] = value;
        }
        Raise(ProjectChangeKind.ProjectAccounts, project);
    }

    public void SetProjectAgentBackend(string projectId, string agentId, string? backendRef)
    {
        var project = Find(projectId);
        if (project is null || string.IsNullOrWhiteSpace(agentId))
        {
            return;
        }
        var key = agentId.Trim();
        var value = string.IsNullOrWhiteSpace(backendRef) ? null : backendRef.Trim();
        project.AgentBackends ??= [];
        project.AgentAccounts ??= [];

        var changed = false;
        if (value is null)
        {
            changed |= project.AgentBackends.Remove(key);
            changed |= project.AgentAccounts.Remove(key);
        }
        else
        {
            if (!project.AgentBackends.TryGetValue(key, out var existing) || existing != value)
            {
                project.AgentBackends[key] = value;
                changed = true;
            }
            if (Octopus.Core.Agents.AgentBackendRefs.TryParseAccount(value, out var accId))
            {
                if (!project.AgentAccounts.TryGetValue(key, out var existingAcc) || existingAcc != accId)
                {
                    project.AgentAccounts[key] = accId;
                    changed = true;
                }
            }
            else
            {
                changed |= project.AgentAccounts.Remove(key);
            }
        }
        if (changed)
        {
            Raise(ProjectChangeKind.ProjectAccounts, project);
        }
    }

    public void SetItemBackendRef(string itemId, string? backendRef)
    {
        var project = FindProjectOf(itemId);
        var item = project?.Items.FirstOrDefault(i => i.Id == itemId);
        if (project is null || item is null)
        {
            return;
        }
        var value = string.IsNullOrWhiteSpace(backendRef) ? null : backendRef.Trim();
        var isRemote = ProjectLocation.IsOnRemoteHost(project)
            || (!string.IsNullOrWhiteSpace(item.WorkspaceId)
                && project.Workspaces.Any(w => w.Id == item.WorkspaceId && w.IsOnOtherDevice()));
        var remoteMapChanged = false;
        if (isRemote)
        {
            project.RemoteItemBackends ??= [];
            if (value is null)
            {
                remoteMapChanged = project.RemoteItemBackends.Remove(item.Id);
            }
            else if (!project.RemoteItemBackends.TryGetValue(item.Id, out var existing) || existing != value)
            {
                project.RemoteItemBackends[item.Id] = value;
                remoteMapChanged = true;
            }
        }
        var launchChanged = !string.Equals(item.Launch?.BackendRef, value, StringComparison.Ordinal);
        if (!launchChanged && !remoteMapChanged)
        {
            return;
        }
        item.Launch ??= new Octopus.Core.Agents.AgentLaunchOptions();
        item.Launch.BackendRef = value;
        Raise(ProjectChangeKind.Items, project, item);
    }

    public void SetItemMcpServers(string itemId, IReadOnlyList<string>? mcpServers)
    {
        var project = FindProjectOf(itemId);
        var item = project?.Items.FirstOrDefault(i => i.Id == itemId);
        if (project is null || item is null)
        {
            return;
        }
        var normalized = mcpServers?.ToList();
        item.Launch ??= new Octopus.Core.Agents.AgentLaunchOptions();
        item.Launch.McpServers = normalized;
        Raise(ProjectChangeKind.Items, project, item);
    }

    public void SetProjectSandbox(string projectId, Octopus.Core.Sandboxes.ProjectSandboxConfig? sandbox)
    {
        var project = Find(projectId);
        if (project is null)
        {
            return;
        }
        project.Sandbox = sandbox;
        Raise(ProjectChangeKind.ProjectSandbox, project);
    }

    public void SetProjectHidden(string projectId, bool hidden)
    {
        var project = Find(projectId);
        if (project is null || project.IsHidden == hidden)
        {
            return;
        }
        project.IsHidden = hidden;
        Raise(ProjectChangeKind.Projects, project);
    }

    public void SetCurrent(string projectId)
    {
        var project = Find(projectId);
        if (project is null)
        {
            return;
        }
        var deviceKey = DeviceKeys.Of(project);
        var deviceChanged = !string.Equals(ActiveDeviceKey, deviceKey, StringComparison.Ordinal);
        if (!deviceChanged && _document.ActiveProjectId == projectId)
        {
            return;
        }
        _document.ActiveDeviceKey = deviceKey;
        _document.ActiveProjectId = projectId;
        _document.LastProjectByDevice[deviceKey] = projectId;
        if (deviceChanged)
        {
            Raise(ProjectChangeKind.Device, project, save: false);
        }
        Raise(ProjectChangeKind.CurrentProject, project);
    }

    public void SetActiveDevice(string deviceKey)
    {
        var normalized = DeviceKeys.Normalize(deviceKey);
        if (string.Equals(ActiveDeviceKey, normalized, StringComparison.Ordinal))
        {
            return;
        }
        if (Current is { } current)
        {
            _document.LastProjectByDevice[DeviceKeys.Of(current)] = current.Id;
        }
        _document.ActiveDeviceKey = normalized;
        var next = PickProjectForDevice(normalized);
        var previousId = _document.ActiveProjectId;
        _document.ActiveProjectId = next?.Id;
        if (next is not null)
        {
            _document.LastProjectByDevice[normalized] = next.Id;
        }
        Raise(ProjectChangeKind.Device, next);
        if (!string.Equals(previousId, _document.ActiveProjectId, StringComparison.Ordinal))
        {
            Raise(ProjectChangeKind.CurrentProject, next, save: false);
        }
    }

    public DeviceAppearance? GetDeviceAppearance(string deviceKey) =>
        _document.DeviceAppearances.TryGetValue(DeviceKeys.Normalize(deviceKey), out var appearance)
            ? appearance
            : null;

    public void SetDeviceAppearance(string deviceKey, string? color, string? icon, string? image)
    {
        var normalized = DeviceKeys.Normalize(deviceKey);
        var normalizedColor = string.IsNullOrWhiteSpace(color) ? null : color.Trim();
        var normalizedIcon = string.IsNullOrWhiteSpace(icon) ? null : icon.Trim();
        var normalizedImage = string.IsNullOrWhiteSpace(image) ? null : image.Trim();
        if (normalizedColor is null && normalizedIcon is null && normalizedImage is null)
        {
            if (!_document.DeviceAppearances.Remove(normalized)) return;
        }
        else
        {
            _document.DeviceAppearances[normalized] = new DeviceAppearance
            {
                Color = normalizedColor,
                Icon = normalizedIcon,
                Image = normalizedImage,
            };
        }
        Raise(ProjectChangeKind.Device);
    }

    private Project? PickProjectForDevice(string deviceKey)
    {
        if (_document.LastProjectByDevice.TryGetValue(deviceKey, out var lastId)
            && Find(lastId) is { } remembered
            && DeviceKeys.Matches(remembered, deviceKey))
        {
            return remembered;
        }
        return _document.Projects.FirstOrDefault(p => DeviceKeys.Matches(p, deviceKey) && !p.IsHidden)
            ?? _document.Projects.FirstOrDefault(p => DeviceKeys.Matches(p, deviceKey));
    }

    // ---- groups ----

    public IReadOnlyList<ProjectGroup> Groups => _document.Groups;

    public string? ExpandedGroupId => _document.ExpandedGroupId;

    public void AddTunnel(Project project, TunnelSpec tunnel)
    {
        if (project.SshHost is null || project.Tunnels.Any(t => t.Id == tunnel.Id)) return;
        project.Tunnels.Add(tunnel);
        Raise(ProjectChangeKind.Tunnels, project);
    }

    public void UpdateTunnel(Project project, TunnelSpec tunnel)
    {
        var index = project.Tunnels.FindIndex(t => t.Id == tunnel.Id);
        if (index < 0) return;
        project.Tunnels[index] = tunnel;
        Raise(ProjectChangeKind.Tunnels, project);
    }

    public void RemoveTunnel(Project project, string tunnelId)
    {
        if (project.Tunnels.RemoveAll(t => t.Id == tunnelId) > 0)
        {
            Raise(ProjectChangeKind.Tunnels, project);
        }
    }

    public ProjectRunConfiguration AddRunConfiguration(Project project, ProjectRunConfiguration configuration)
    {
        var copy = configuration.Clone();
        if (string.IsNullOrWhiteSpace(copy.Id))
        {
            copy.Id = Guid.NewGuid().ToString("N");
        }
        var existingIndex = project.RunConfigurations.FindIndex(c => string.Equals(c.Id, copy.Id, StringComparison.Ordinal));
        if (existingIndex >= 0)
        {
            project.RunConfigurations[existingIndex] = copy;
        }
        else
        {
            project.RunConfigurations.Add(copy);
        }
        Raise(ProjectChangeKind.RunConfigurations, project);
        return copy;
    }

    public void UpdateRunConfiguration(Project project, ProjectRunConfiguration configuration)
    {
        var index = project.RunConfigurations.FindIndex(c => string.Equals(c.Id, configuration.Id, StringComparison.Ordinal));
        if (index < 0) return;
        project.RunConfigurations[index] = configuration.Clone();
        Raise(ProjectChangeKind.RunConfigurations, project);
    }

    public void RemoveRunConfiguration(Project project, string configId)
    {
        if (project.RunConfigurations.RemoveAll(c => string.Equals(c.Id, configId, StringComparison.Ordinal)) > 0)
        {
            Raise(ProjectChangeKind.RunConfigurations, project);
        }
    }

    public ProjectWorkspace? FindWorkspace(Project project, string? workspaceId) =>
        string.IsNullOrEmpty(workspaceId) ? null : project.Workspaces.FirstOrDefault(w => w.Id == workspaceId);

    public ProjectWorkspace AddWorkspace(Project project, ProjectWorkspace workspace)
    {
        if (workspace.Device is { } device)
        {
            // A worktree of another computer: its path is that computer's (kept as it reported it) and it is the
            // same workspace when it is the same workspace there.
            var known = ExecutionTargets.FindDeviceWorkspace(project, device.HostId, device.RemoteWorkspaceId);
            if (known is not null)
            {
                var changedDevice = false;
                if (!string.IsNullOrWhiteSpace(workspace.Branch) && known.Branch != workspace.Branch) { known.Branch = workspace.Branch; changedDevice = true; }
                if (!string.IsNullOrWhiteSpace(workspace.Path) && known.Path != workspace.Path) { known.Path = workspace.Path; changedDevice = true; }
                if (workspace.Task is not null) { known.Task = workspace.Task; changedDevice = true; }
                if (known.Device!.Missing) { known.Device.Missing = false; changedDevice = true; }
                if (changedDevice) Raise(ProjectChangeKind.Workspaces, project);
                return known;
            }
            if (string.IsNullOrWhiteSpace(workspace.Name)) workspace.Name = workspace.Branch;
            project.Workspaces.Add(workspace);
            Raise(ProjectChangeKind.Workspaces, project);
            return workspace;
        }
        var full = Path.GetFullPath(workspace.Path);
        var existing = project.Workspaces.FirstOrDefault(w => !w.IsOnOtherDevice() && paths.Equals(w.Path, full));
        if (existing is not null)
        {
            var changed = false;
            if (!string.IsNullOrWhiteSpace(workspace.Branch) && existing.Branch != workspace.Branch)
            {
                existing.Branch = workspace.Branch;
                changed = true;
            }
            if (workspace.Task is not null)
            {
                existing.Task = workspace.Task;
                changed = true;
            }
            if (changed) Raise(ProjectChangeKind.Workspaces, project);
            return existing;
        }
        workspace.Path = full;
        if (string.IsNullOrWhiteSpace(workspace.Name)) workspace.Name = workspace.Branch;
        project.Workspaces.Add(workspace);
        Raise(ProjectChangeKind.Workspaces, project);
        return workspace;
    }

    public void UpdateWorkspace(Project project, ProjectWorkspace workspace)
    {
        var index = project.Workspaces.FindIndex(w => w.Id == workspace.Id);
        if (index < 0) return;
        project.Workspaces[index] = workspace;
        Raise(ProjectChangeKind.Workspaces, project);
    }

    public void RemoveWorkspace(Project project, string workspaceId)
    {
        if (project.Workspaces.RemoveAll(w => w.Id == workspaceId) == 0) return;
        foreach (var item in project.Items.Where(i => i.WorkspaceId == workspaceId))
        {
            item.WorkspaceId = null;
        }
        Raise(ProjectChangeKind.Workspaces, project);
    }

    public void SetWorkspaceDeviceMissing(Project project, string workspaceId, bool missing)
    {
        if (FindWorkspace(project, workspaceId)?.Device is not { } device || device.Missing == missing) return;
        device.Missing = missing;
        Raise(ProjectChangeKind.Workspaces, project);
    }

    public DeviceRepoBinding? FindDeviceRepo(Project project, string hostId) =>
        project.DeviceRepos.FirstOrDefault(b => string.Equals(b.HostId, hostId, StringComparison.Ordinal));

    public void SetDeviceRepo(Project project, DeviceRepoBinding binding)
    {
        project.DeviceRepos.RemoveAll(b => string.Equals(b.HostId, binding.HostId, StringComparison.Ordinal));
        project.DeviceRepos.Add(binding);
        Raise(ProjectChangeKind.Workspaces, project);
    }

    public void RemoveDeviceRepo(Project project, string hostId)
    {
        if (project.DeviceRepos.RemoveAll(b => string.Equals(b.HostId, hostId, StringComparison.Ordinal)) == 0) return;
        Raise(ProjectChangeKind.Workspaces, project);
    }

    public void SetWorkspaceCollapsed(Project project, string workspaceId, bool collapsed)
    {
        var workspace = FindWorkspace(project, workspaceId);
        if (workspace is null || workspace.IsCollapsed == collapsed) return;
        workspace.IsCollapsed = collapsed;
        Raise(ProjectChangeKind.Workspaces, project);
    }

    public void SetWorkspacePinned(Project project, string workspaceId, bool pinned)
    {
        var workspace = FindWorkspace(project, workspaceId);
        if (workspace is null || workspace.IsPinned == pinned) return;
        workspace.IsPinned = pinned;
        Raise(ProjectChangeKind.Workspaces, project);
    }

    public void TouchWorkspaceActivity(Project project, string workspaceId, DateTimeOffset timestamp)
    {
        var workspace = FindWorkspace(project, workspaceId);
        if (workspace is null) return;
        if (workspace.LastActivityAt is { } previous && timestamp - previous < TimeSpan.FromMinutes(5)) return;
        workspace.LastActivityAt = timestamp;
        ScheduleSave();
    }

    public ProjectGroup AddGroup(string name, IEnumerable<string>? projectIds = null)
    {
        var memberProjects = (projectIds ?? [])
            .Select(Find)
            .OfType<Project>()
            .ToList();
        string? groupRemoteHost = null;
        if (memberProjects.Count > 0)
        {
            var distinctRemoteHosts = memberProjects.Select(p => p.RemoteHost).Distinct(StringComparer.Ordinal).ToList();
            if (distinctRemoteHosts.Count == 1)
            {
                groupRemoteHost = distinctRemoteHosts[0];
            }
        }

        var group = new ProjectGroup
        {
            Name = name.Trim(),
            Color = Palette[_document.Groups.Count % Palette.Length],
            RemoteHost = groupRemoteHost,
        };
        _document.Groups.Add(group);
        foreach (var project in memberProjects)
        {
            if (string.Equals(project.RemoteHost, group.RemoteHost, StringComparison.Ordinal))
            {
                PlaceLast(project, group.Id);
            }
        }
        // Open, so the projects that went into it are still in sight.
        _document.ExpandedGroupId = group.Id;
        Raise(ProjectChangeKind.Groups, group: group);
        return group;
    }

    public void RenameGroup(string groupId, string name)
    {
        var group = FindGroup(groupId);
        if (group is null || string.IsNullOrWhiteSpace(name) || group.Name == name.Trim())
        {
            return;
        }
        group.Name = name.Trim();
        Raise(ProjectChangeKind.Groups, group: group);
    }

    public void SetGroupColor(string groupId, string? color)
    {
        var group = FindGroup(groupId);
        var value = string.IsNullOrWhiteSpace(color) ? null : color;
        if (group is null || group.Color == value)
        {
            return;
        }
        group.Color = value;
        Raise(ProjectChangeKind.Groups, group: group);
    }

    public void SetGroupMergeWorkspaces(string groupId, bool merge)
    {
        var group = FindGroup(groupId);
        if (group is null || group.MergeWorkspaces == merge)
        {
            return;
        }
        group.MergeWorkspaces = merge;
        Raise(ProjectChangeKind.Groups, group: group);
    }

    public void RemoveGroup(string groupId)
    {
        var group = FindGroup(groupId);
        if (group is null)
        {
            return;
        }
        foreach (var project in _document.Projects.Where(p => p.GroupId == groupId))
        {
            project.GroupId = null;
        }
        _document.Groups.Remove(group);
        if (_document.ExpandedGroupId == groupId)
        {
            _document.ExpandedGroupId = null;
        }
        Raise(ProjectChangeKind.Groups, group: group);
    }

    public void SetExpandedGroup(string? groupId)
    {
        if ((groupId is not null && FindGroup(groupId) is null) || _document.ExpandedGroupId == groupId)
        {
            return;
        }
        _document.ExpandedGroupId = groupId;
        Raise(ProjectChangeKind.GroupExpanded);
    }

    public void MoveProjectToGroup(string projectId, string? groupId)
    {
        var project = Find(projectId);
        if (project is null || project.GroupId == groupId)
        {
            return;
        }
        ProjectGroup? targetGroup = null;
        if (groupId is not null)
        {
            targetGroup = FindGroup(groupId);
            if (targetGroup is null || !string.Equals(targetGroup.RemoteHost, project.RemoteHost, StringComparison.Ordinal))
            {
                return;
            }
        }
        PlaceLast(project, groupId);
        Raise(ProjectChangeKind.Groups, project, group: targetGroup);
    }

    public void MoveProject(string projectId, string anchorProjectId, bool after)
    {
        var project = Find(projectId);
        var anchor = Find(anchorProjectId);
        if (project is null || anchor is null || ReferenceEquals(project, anchor))
        {
            return;
        }
        // Order of mirrored remote projects is authoritative on the host; group changes go through MoveProjectToGroup.
        if (ProjectLocation.IsOnRemoteHost(project) || ProjectLocation.IsOnRemoteHost(anchor))
        {
            return;
        }
        if (!string.Equals(project.RemoteHost, anchor.RemoteHost, StringComparison.Ordinal))
        {
            return;
        }
        var before = _document.Projects.IndexOf(project);
        var group = project.GroupId;
        _document.Projects.Remove(project);
        var index = _document.Projects.IndexOf(anchor) + (after ? 1 : 0);
        _document.Projects.Insert(index, project);
        project.GroupId = anchor.GroupId;
        if (index != before || group != project.GroupId)
        {
            Raise(ProjectChangeKind.Groups, project);
        }
    }

    public void MoveGroup(string groupId, string anchorGroupId, bool after)
    {
        var group = FindGroup(groupId);
        var anchor = FindGroup(anchorGroupId);
        if (group is null || anchor is null || ReferenceEquals(group, anchor))
        {
            return;
        }
        // Order of mirrored remote groups is authoritative on the host.
        if (group.RemoteHost is not null || anchor.RemoteHost is not null)
        {
            return;
        }
        if (!string.Equals(group.RemoteHost, anchor.RemoteHost, StringComparison.Ordinal))
        {
            return;
        }
        var before = _document.Groups.IndexOf(group);
        _document.Groups.Remove(group);
        var index = _document.Groups.IndexOf(anchor) + (after ? 1 : 0);
        _document.Groups.Insert(index, group);
        if (index != before)
        {
            Raise(ProjectChangeKind.Groups, group: group);
        }
    }

    /// <summary>Moves the project into the group (null: none), after the projects already there.</summary>
    private void PlaceLast(Project project, string? groupId)
    {
        project.GroupId = groupId;
        _document.Projects.Remove(project);
        _document.Projects.Add(project);
    }

    private ProjectGroup? FindGroup(string id) => _document.Groups.FirstOrDefault(g => g.Id == id);

    // ---- lookups ----

    public Project? FindProjectOf(string itemId) => _document.Projects.FirstOrDefault(p => p.Items.Any(i => i.Id == itemId));

    public ProjectItem? FindItem(string itemId) =>
        _document.Projects.SelectMany(p => p.Items).FirstOrDefault(i => i.Id == itemId);

    public string? ProjectKeyOf(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var dir = path.Trim();
        // Usage records normalize to forward slashes whatever the platform; match them against local roots anyway.
        if (Path.DirectorySeparatorChar == '\\') dir = dir.Replace('/', '\\');
        if (dir.Length > 1) dir = dir.TrimEnd('/', '\\');
        if (dir == "?") return dir;
        // The longest matching root wins, so a branch workspace of one project inside another project's directory is
        // still counted under the project it was created for. Active project roots always take precedence over
        // historical pre-relocation paths.
        string? best = null;
        var bestLength = -1;
        foreach (var project in _document.Projects)
        {
            // Only a local project can own a directory an agent ran in here; a remote or SSH path is on that machine.
            if (!DeviceKeys.Matches(project, DeviceKeys.Local)) continue;
            foreach (var root in RootsOf(project))
            {
                if (root.Length > bestLength && paths.IsUnderOrEqual(root, dir))
                {
                    best = project.Path;
                    bestLength = root.Length;
                }
            }
        }
        if (best is not null) return best;

        foreach (var project in _document.Projects)
        {
            if (!DeviceKeys.Matches(project, DeviceKeys.Local) || project.PreviousPaths.Count == 0) continue;
            foreach (var previous in project.PreviousPaths)
            {
                if (string.IsNullOrWhiteSpace(previous)) continue;
                if (previous.Length > bestLength && paths.IsUnderOrEqual(previous, dir))
                {
                    best = project.Path;
                    bestLength = previous.Length;
                }
            }
        }
        return best ?? dir;
    }

    private static IEnumerable<string> RootsOf(Project project)
    {
        if (!string.IsNullOrWhiteSpace(project.Path)) yield return project.Path;
        foreach (var workspace in project.Workspaces)
        {
            if (!workspace.IsOnOtherDevice() && !string.IsNullOrWhiteSpace(workspace.Path)) yield return workspace.Path;
        }
    }

    public bool WasRestored(string itemId) => _restored.Contains(itemId);

    // ---- items ----

    public void AddItem(Project project, ProjectItem item, bool activate = true)
    {
        project.Items.Add(item);
        if (!ProjectLocation.IsOnRemoteHost(project))
        {
            ProjectItemOrder.TrackAddedItem(project, item);
        }
        if (!activate)
        {
            Raise(ProjectChangeKind.Items, project, item);
            return;
        }
        project.ActiveItemId = item.Id;
        project.RememberedActiveItemId = item.Id;
        _pendingRememberedActiveProjects.Remove(project.Id);
        Raise(ProjectChangeKind.Items, project, item);
        Raise(ProjectChangeKind.Active, project, item, save: false);
    }

    public void RemoveItem(string itemId)
    {
        var project = FindProjectOf(itemId);
        var item = project?.Items.FirstOrDefault(i => i.Id == itemId);
        if (project is null || item is null)
        {
            return;
        }
        var position = project.Items.IndexOf(item);
        project.Items.Remove(item);
        project.RemoteItemBackends?.Remove(itemId);
        project.RememberedClosedItemIds?.Remove(itemId);
        if (!ProjectLocation.IsOnRemoteHost(project))
        {
            ProjectItemOrder.TrackRemovedItem(project, itemId);
        }
        _restored.Remove(itemId);
        if (project.ActiveItemId == itemId)
        {
            project.ActiveItemId = NeighbourWithTab(project, position);
            if (!string.Equals(project.RememberedActiveItemId, itemId, StringComparison.Ordinal))
            {
                // Keep pending remembered item if removing a different or already superseded item.
            }
            else if (!_pendingRememberedActiveProjects.Contains(project.Id))
            {
                project.RememberedActiveItemId = project.ActiveItemId;
            }
        }
        Raise(ProjectChangeKind.Items, project, item);
    }

    public void CloseItemTab(string itemId)
    {
        var project = FindProjectOf(itemId);
        var item = project?.Items.FirstOrDefault(i => i.Id == itemId);
        if (project is null || item is null || item.TabClosed || item.Kind is not (ProjectItemKind.Agent or ProjectItemKind.Terminal))
        {
            return;
        }
        item.TabClosed = true;
        if (ProjectLocation.IsOnRemoteHost(project))
        {
            project.RememberedClosedItemIds ??= [];
            if (!project.RememberedClosedItemIds.Contains(itemId, StringComparer.Ordinal))
            {
                project.RememberedClosedItemIds.Add(itemId);
            }
        }
        if (project.ActiveItemId == itemId)
        {
            project.ActiveItemId = NeighbourWithTab(project, project.Items.IndexOf(item));
            project.RememberedActiveItemId = project.ActiveItemId;
            _pendingRememberedActiveProjects.Remove(project.Id);
        }
        Raise(ProjectChangeKind.Items, project, item);
    }

    /// <summary>The item with an open tab nearest to <paramref name="position"/> (the next one first); null: none.</summary>
    private static string? NeighbourWithTab(Project project, int position)
    {
        for (var i = position; i < project.Items.Count; i++)
        {
            if (!project.Items[i].TabClosed) return project.Items[i].Id;
        }
        for (var i = Math.Min(position, project.Items.Count) - 1; i >= 0; i--)
        {
            if (!project.Items[i].TabClosed) return project.Items[i].Id;
        }
        return null;
    }

    public void MoveItem(string itemId, string anchorItemId, bool after)
    {
        var project = FindProjectOf(itemId);
        var item = project?.Items.FirstOrDefault(i => i.Id == itemId);
        if (project is null || item is null || ProjectLocation.IsOnRemoteHost(project) || itemId == anchorItemId || project.Items.All(i => i.Id != anchorItemId))
        {
            return;
        }
        if (ProjectItemOrder.IsSession(item))
        {
            if (ProjectItemOrder.MoveTopLevelItem(project, itemId, anchorItemId, after))
            {
                Raise(ProjectChangeKind.Order, project, item);
            }
            return;
        }
        var before = project.Items.IndexOf(item);
        project.Items.Remove(item);
        var index = project.Items.FindIndex(i => i.Id == anchorItemId) + (after ? 1 : 0);
        project.Items.Insert(index, item);
        if (index != before)
        {
            Raise(ProjectChangeKind.Order, project, item);
        }
    }

    public void MoveItemToEdge(string itemId, bool toTop)
    {
        var project = FindProjectOf(itemId);
        var item = project?.Items.FirstOrDefault(i => i.Id == itemId);
        if (project is null || item is null || ProjectLocation.IsOnRemoteHost(project)) return;
        if (ProjectItemOrder.MoveTopLevelItemToEdge(project, itemId, toTop))
        {
            Raise(ProjectChangeKind.Order, project, item);
        }
    }

    public void SetItemPinned(string itemId, bool pinned)
    {
        var project = FindProjectOf(itemId);
        var item = project?.Items.FirstOrDefault(i => i.Id == itemId);
        if (project is null || item is null || ProjectLocation.IsOnRemoteHost(project)) return;
        if (ProjectItemOrder.SetItemPinned(project, itemId, pinned))
        {
            Raise(ProjectChangeKind.Order, project, item);
        }
    }

    public void ResetItemOrder(string projectId)
    {
        var project = Find(projectId);
        if (project is null || ProjectLocation.IsOnRemoteHost(project)) return;
        if (ProjectItemOrder.ResetToAutoOrder(project))
        {
            Raise(ProjectChangeKind.Order, project);
        }
    }

    public void TouchItemActivity(string itemId, DateTimeOffset timestamp)
    {
        var project = FindProjectOf(itemId);
        var item = project?.Items.FirstOrDefault(i => i.Id == itemId);
        if (project is null || item is null || ProjectLocation.IsOnRemoteHost(project) || !ProjectItemOrder.IsSession(item)) return;
        if (item.LastActivityAt is { } previous && timestamp <= previous) return;

        var shouldSave = item.LastActivityAt is null || timestamp - item.LastActivityAt.Value >= TimeSpan.FromSeconds(30);
        item.LastActivityAt = timestamp;

        if (project.ItemSortMode == ProjectItemSortMode.Auto
            && ProjectItemOrder.ReapplyAutoOrder(project))
        {
            Raise(ProjectChangeKind.Order, project, item, save: shouldSave);
            return;
        }
        if (shouldSave)
        {
            ScheduleSave();
        }
    }

    public void RecordItemCompletion(string itemId, DateTimeOffset timestamp, SessionOutcome outcome)
    {
        var project = FindProjectOf(itemId);
        var item = project?.Items.FirstOrDefault(i => i.Id == itemId);
        if (project is null || item is null || ProjectLocation.IsOnRemoteHost(project) || !ProjectItemOrder.IsSession(item))
        {
            return;
        }

        var changed = item.LastOutcome != outcome;
        item.LastOutcome = outcome;

        if (outcome is SessionOutcome.Completed or SessionOutcome.Error)
        {
            if (item.LastCompletedAt is null || timestamp > item.LastCompletedAt.Value)
            {
                item.LastCompletedAt = timestamp;
                changed = true;
            }
            if (item.LastActivityAt is null || timestamp > item.LastActivityAt.Value)
            {
                item.LastActivityAt = timestamp;
                changed = true;
            }
        }

        if (project.ItemSortMode == ProjectItemSortMode.Auto
            && ProjectItemOrder.ReapplyAutoOrder(project))
        {
            Raise(ProjectChangeKind.Order, project, item, save: true);
            return;
        }

        if (changed)
        {
            ScheduleSave();
        }
    }

    public void ReconcileRemoteItemOrder(Project project, IReadOnlyList<string> orderedItemIds)
    {
        if (orderedItemIds.Count == 0 || project.Items.Count < 2) return;
        var rank = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < orderedItemIds.Count; i++)
        {
            rank.TryAdd(orderedItemIds[i], i);
        }
        var sessions = project.Items.Where(ProjectItemOrder.IsSession).ToList();
        var nonSessions = project.Items.Where(i => !ProjectItemOrder.IsSession(i)).ToList();
        var reordered = sessions
            .Select((item, idx) => (Item: item, Rank: rank.TryGetValue(item.Id, out var r) ? r : int.MaxValue, Index: idx))
            .OrderBy(x => x.Rank)
            .ThenBy(x => x.Index)
            .Select(x => x.Item)
            .ToList();
        reordered.AddRange(nonSessions);
        if (reordered.Count == project.Items.Count && reordered.SequenceEqual(project.Items))
        {
            return;
        }
        project.Items.Clear();
        project.Items.AddRange(reordered);
        Raise(ProjectChangeKind.Order, project, save: false);
    }

    public void NotifyRemoteItemMetadataChanged(Project project, ProjectItem item) =>
        Raise(ProjectChangeKind.Items, project, item, save: false);

    public void RenameItem(string itemId, string? customTitle)
    {
        var item = FindItem(itemId);
        if (item is null)
        {
            return;
        }
        var collapsed = string.IsNullOrWhiteSpace(customTitle)
            ? null
            : string.Join(' ', customTitle.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var value = string.IsNullOrWhiteSpace(collapsed) || collapsed == item.Title ? null : collapsed;
        if (item.CustomTitle == value)
        {
            return;
        }
        item.CustomTitle = value;
        Raise(ProjectChangeKind.ItemTitle, FindProjectOf(itemId), item);
    }

    public void SetItemTitle(string itemId, string title)
    {
        var item = FindItem(itemId);
        if (item is null || string.IsNullOrWhiteSpace(title) || item.Title == title.Trim())
        {
            return;
        }
        item.Title = title.Trim();
        Raise(ProjectChangeKind.ItemTitle, FindProjectOf(itemId), item);
    }

    public void UpdateItemCollaboration(
        string itemId,
        string? parentItemId,
        string? isolation,
        string? workspaceId = null,
        string? workingDirectory = null,
        Octopus.Core.Agents.AgentSurface? surface = null)
    {
        var item = FindItem(itemId);
        if (item is null) return;
        var changed = false;
        if (parentItemId is not null && !string.Equals(item.ParentItemId, parentItemId, StringComparison.Ordinal))
        {
            item.ParentItemId = parentItemId;
            changed = true;
        }
        if (isolation is not null && !string.Equals(item.CollabIsolation, isolation, StringComparison.Ordinal))
        {
            item.CollabIsolation = isolation;
            changed = true;
        }
        if (workspaceId is not null && !string.Equals(item.WorkspaceId, workspaceId, StringComparison.Ordinal))
        {
            item.WorkspaceId = workspaceId;
            changed = true;
        }
        if (workingDirectory is not null && !string.Equals(item.WorkingDirectory, workingDirectory, StringComparison.Ordinal))
        {
            item.WorkingDirectory = workingDirectory;
            changed = true;
        }
        if (surface is { } s && item.Surface is null)
        {
            item.Surface = s;
            changed = true;
        }
        if (changed)
        {
            Raise(ProjectChangeKind.Items, FindProjectOf(itemId), item);
        }
    }

    public void SetItemViewState(string itemId, string pluginId, string? state)
    {
        var item = FindItem(itemId);
        if (item?.Kind != ProjectItemKind.Plugin) return;
        var previous = item.PluginViewState;
        if (state is null && previous?.PluginId != pluginId) return;
        var saved = state is null ? null : new PluginViewState(pluginId, state);
        if (previous == saved && item.ViewState is null)
        {
            return;
        }
        item.PluginViewState = saved;
        item.ViewState = null;
        Raise(ProjectChangeKind.Layout, FindProjectOf(itemId));
    }

    public void SetItemSessionId(string itemId, string? sessionId, bool isAcp = false)
    {
        var item = FindItem(itemId);
        if (item is null || item.Kind != ProjectItemKind.Agent)
        {
            return;
        }
        var normalized = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId.Trim();
        if (isAcp)
        {
            var clearLaunch = normalized is null && item.Launch?.SessionId is not null;
            if (string.Equals(item.AcpSessionId, normalized, StringComparison.Ordinal) && !clearLaunch)
            {
                return;
            }
            item.AcpSessionId = normalized;
            if (item.AgentSegments is { Count: > 0 } segments)
            {
                segments[^1].AcpSessionId = normalized;
            }
            if (normalized is null && item.Launch is not null)
            {
                item.Launch.SessionId = null;
            }
        }
        else
        {
            if (string.Equals(item.Launch?.SessionId, normalized, StringComparison.Ordinal))
            {
                return;
            }
            if (normalized is not null)
            {
                item.Launch ??= new AgentLaunchOptions();
                item.Launch.SessionId = normalized;
            }
            else
            {
                item.Launch?.SessionId = null;
            }
        }
        ScheduleSave();
    }

    public void SetItemPendingTurn(string itemId, bool pending)
    {
        var item = FindItem(itemId);
        if (item is null || item.Kind != ProjectItemKind.Agent || item.PendingTurn == pending)
        {
            return;
        }
        item.PendingTurn = pending;
        Raise(ProjectChangeKind.Layout, FindProjectOf(itemId), item);
    }

    public void SwitchItemAgent(
        string itemId,
        string agentId,
        string? agentName,
        AgentLaunchOptions? launch,
        string? acpSessionId,
        AgentSessionSegment? previousSegment = null,
        AgentSessionSegment? activeSegment = null)
    {
        var item = FindItem(itemId);
        if (item is null || item.Kind != ProjectItemKind.Agent || string.IsNullOrWhiteSpace(agentId))
        {
            return;
        }

        var previousAgentId = item.AgentId;
        var previousAgentName = previousSegment?.AgentName;
        if (previousSegment is not null || activeSegment is not null)
        {
            item.AgentSegments ??= [];
            if (previousSegment is not null)
            {
                if (item.AgentSegments.Count == 0)
                {
                    item.AgentSegments.Add(previousSegment);
                }
                else
                {
                    var last = item.AgentSegments[^1];
                    last.EndedAt = previousSegment.EndedAt ?? DateTimeOffset.UtcNow;
                    if (!string.IsNullOrWhiteSpace(previousSegment.AcpSessionId)) last.AcpSessionId = previousSegment.AcpSessionId;
                    if (!string.IsNullOrWhiteSpace(previousSegment.Model)) last.Model = previousSegment.Model;
                    if (!string.IsNullOrWhiteSpace(previousSegment.AccountId)) last.AccountId = previousSegment.AccountId;
                    if (!string.IsNullOrWhiteSpace(previousSegment.BackendRef)) last.BackendRef = previousSegment.BackendRef;
                }
            }
            if (activeSegment is not null)
            {
                item.AgentSegments.Add(activeSegment);
            }
        }

        item.AgentId = agentId;
        item.Launch = launch;
        item.AcpSessionId = string.IsNullOrWhiteSpace(acpSessionId) ? null : acpSessionId.Trim();

        // Keep user-renamed or prompt-derived titles intact; only refresh when the title was still the old agent name.
        if (string.IsNullOrWhiteSpace(item.CustomTitle)
            && !string.IsNullOrWhiteSpace(agentName)
            && (string.IsNullOrWhiteSpace(item.Title)
                || string.Equals(item.Title, previousAgentName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(item.Title, previousAgentId, StringComparison.OrdinalIgnoreCase)))
        {
            item.Title = agentName;
        }

        Raise(ProjectChangeKind.Items, FindProjectOf(itemId), item);
    }

    public void ActivateItem(string itemId)
    {
        var project = FindProjectOf(itemId);
        var item = project?.Items.FirstOrDefault(i => i.Id == itemId);
        if (project is null || item is null)
        {
            return;
        }
        var deviceKey = DeviceKeys.Of(project);
        var deviceChanged = !string.Equals(ActiveDeviceKey, deviceKey, StringComparison.Ordinal);
        if (deviceChanged || _document.ActiveProjectId != project.Id)
        {
            _document.ActiveDeviceKey = deviceKey;
            _document.ActiveProjectId = project.Id;
            _document.LastProjectByDevice[deviceKey] = project.Id;
            if (deviceChanged)
            {
                Raise(ProjectChangeKind.Device, project, save: false);
            }
            Raise(ProjectChangeKind.CurrentProject, project, save: false);
        }
        if (item.TabClosed)
        {
            // Its tab comes back in front: made active first, so the dock opens it as the front tab, not behind.
            item.TabClosed = false;
            project.RememberedClosedItemIds?.Remove(itemId);
            project.ActiveItemId = itemId;
            project.RememberedActiveItemId = itemId;
            _pendingRememberedActiveProjects.Remove(project.Id);
            Raise(ProjectChangeKind.Items, project, item);
            Raise(ProjectChangeKind.Active, project, item, save: false);
            return;
        }
        project.RememberedClosedItemIds?.Remove(itemId);
        _pendingRememberedActiveProjects.Remove(project.Id);
        if (project.ActiveItemId == itemId && string.Equals(project.RememberedActiveItemId, itemId, StringComparison.Ordinal))
        {
            return;
        }
        project.ActiveItemId = itemId;
        project.RememberedActiveItemId = itemId;
        Raise(ProjectChangeKind.Active, project, item);
    }

    public void SetDockLayout(Project project, string? layout)
    {
        _pendingRememberedLayoutProjects.Remove(project.Id);
        var remoteRemember = ProjectLocation.IsOnRemoteHost(project);
        if (project.DockLayout == layout && (!remoteRemember || project.RememberedDockLayout == layout))
        {
            return;
        }
        project.DockLayout = layout;
        if (remoteRemember)
        {
            project.RememberedDockLayout = layout;
        }
        Raise(ProjectChangeKind.Layout, project);
    }

    public void SetRightPanelTab(Project project, string? tabKey)
    {
        var normalized = string.IsNullOrWhiteSpace(tabKey) ? null : tabKey.Trim();
        if (string.Equals(project.RightPanelTab, normalized, StringComparison.Ordinal))
        {
            return;
        }
        project.RightPanelTab = normalized;
        Raise(ProjectChangeKind.Layout, project);
    }

    public bool HasPendingRememberedActive(Project project, string? incomingItemId = null)
    {
        if (!_pendingRememberedActiveProjects.Contains(project.Id))
        {
            return false;
        }
        return incomingItemId is null
            || !string.Equals(project.RememberedActiveItemId, incomingItemId, StringComparison.Ordinal);
    }

    public void ReconcileRememberedRemoteState(Project project, IReadOnlySet<string> knownItemIds)
    {
        if (!ProjectLocation.IsOnRemoteHost(project))
        {
            return;
        }

        var metadataChanged = false;
        if (project.RememberedClosedItemIds is { Count: > 0 })
        {
            var closedById = project.Items
                .Where(i => i.TabClosed)
                .Select(i => i.Id)
                .ToHashSet(StringComparer.Ordinal);
            if (project.RememberedClosedItemIds.RemoveAll(id => !knownItemIds.Contains(id) || !closedById.Contains(id)) > 0)
            {
                metadataChanged = true;
            }
        }

        if (_pendingRememberedLayoutProjects.Remove(project.Id)
            && !string.IsNullOrEmpty(project.RememberedDockLayout))
        {
            project.DockLayout = project.RememberedDockLayout;
            Raise(ProjectChangeKind.LayoutRestored, project, save: false);
        }

        if (_pendingRememberedActiveProjects.Remove(project.Id))
        {
            if (project.RememberedActiveItemId is { Length: > 0 } targetId
                && project.Items.FirstOrDefault(i => i.Id == targetId && !i.TabClosed) is { } targetItem)
            {
                if (!string.Equals(project.ActiveItemId, targetItem.Id, StringComparison.Ordinal))
                {
                    project.ActiveItemId = targetItem.Id;
                    Raise(ProjectChangeKind.Active, project, targetItem);
                }
            }
            else
            {
                if (project.RememberedActiveItemId is { } missingId
                    && !knownItemIds.Contains(missingId)
                    && project.Items.All(i => i.Id != missingId))
                {
                    project.RememberedActiveItemId = project.ActiveItemId;
                    metadataChanged = true;
                }
                if (project.ActiveItemId is null
                    && project.Items.FirstOrDefault(i => !i.TabClosed) is { } fallback)
                {
                    project.ActiveItemId = fallback.Id;
                    project.RememberedActiveItemId = fallback.Id;
                    Raise(ProjectChangeKind.Active, project, fallback);
                }
            }
        }

        if (metadataChanged)
        {
            ScheduleSave();
        }
    }

    public void SetLifecycleEventsEnabled(string projectId, bool enabled)
    {
        var project = Find(projectId);
        if (project is null || project.LifecycleEventsEnabled == enabled)
        {
            return;
        }
        project.LifecycleEventsEnabled = enabled;
        Raise(ProjectChangeKind.Projects, project);
    }

    // ---- internals ----

    private Project? Find(string id) => _document.Projects.FirstOrDefault(p => p.Id == id);

    private static void Normalize(Project project)
    {
        ProjectItemOrder.NormalizeMetadata(project);
        if (project.ActiveItemId is null || project.Items.All(i => i.Id != project.ActiveItemId))
        {
            project.ActiveItemId = project.Items.FirstOrDefault(i => !i.TabClosed)?.Id
                ?? project.Items.FirstOrDefault()?.Id;
        }
    }

    private static bool SyncProjectOrderMetadata(Project existing, RemoteProjectSnapshot snapshot)
    {
        var changed = false;
        if (snapshot.ItemSortMode is { } mode)
        {
            if (existing.ItemSortMode != mode)
            {
                existing.ItemSortMode = mode;
                changed = true;
            }
            // When the host publishes ItemSortMode, null pin/manual lists mean empty (e.g. last pin removed or reset to Auto).
            var pins = snapshot.PinnedItemIds ?? [];
            if (!existing.PinnedItemIds.SequenceEqual(pins, StringComparer.Ordinal))
            {
                existing.PinnedItemIds = [.. pins];
                changed = true;
            }
            var manual = mode == ProjectItemSortMode.Manual ? snapshot.ManualItemOrder ?? [] : [];
            if (!existing.ManualItemOrder.SequenceEqual(manual, StringComparer.Ordinal))
            {
                existing.ManualItemOrder = [.. manual];
                changed = true;
            }
            return changed;
        }
        if (snapshot.PinnedItemIds is { } legacyPins && !existing.PinnedItemIds.SequenceEqual(legacyPins, StringComparer.Ordinal))
        {
            existing.PinnedItemIds = [.. legacyPins];
            changed = true;
        }
        if (snapshot.ManualItemOrder is { } legacyManual && !existing.ManualItemOrder.SequenceEqual(legacyManual, StringComparer.Ordinal))
        {
            existing.ManualItemOrder = [.. legacyManual];
            changed = true;
        }
        return changed;
    }

    private static readonly bool TraceProjectSwitch =
        string.Equals(Environment.GetEnvironmentVariable("OCTOPUS_TRACE_SWITCH"), "1", StringComparison.Ordinal);

    private void Raise(
        ProjectChangeKind kind,
        Project? project = null,
        ProjectItem? item = null,
        bool save = true,
        ProjectGroup? group = null,
        string? remoteHost = null,
        string? previousPath = null)
    {
        var startTs = TraceProjectSwitch && kind == ProjectChangeKind.CurrentProject
            ? System.Diagnostics.Stopwatch.GetTimestamp()
            : 0L;
        Changed?.Invoke(this, new ProjectChangedEventArgs(kind, project, item, group, remoteHost, previousPath));
        if (startTs != 0L)
        {
            var elapsedMs = System.Diagnostics.Stopwatch.GetElapsedTime(startTs).TotalMilliseconds;
            Console.Error.WriteLine($"[Octopus.Switch] SetCurrent({project?.Name ?? "null"}) dispatch={elapsedMs:0.2}ms");
        }
        if (save)
        {
            ScheduleSave();
        }
    }

    private void ScheduleSave()
    {
        CancellationTokenSource? previous;
        CancellationTokenSource source;
        lock (_saveGate)
        {
            previous = _pending;
            source = _pending = new CancellationTokenSource();
            _lastSave = SaveLaterAsync(source.Token);
        }
        if (previous is not null)
        {
            try { previous.Cancel(); } catch (ObjectDisposedException) { }
            previous.Dispose();
        }
    }

    private async Task SaveLaterAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(SaveDelay, token);
            await store.SaveAsync(SnapshotForSave(), CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            // A failed background save is retried by the next change and by FlushAsync.
        }
    }

    /// <summary>
    /// Builds the document written to disk: open terminals (and agents when restore is disabled or the project is on a
    /// remote host) are omitted, while projects, groups, workspaces, tunnels, open files/plugin tabs and restorable
    /// agents are preserved.
    /// </summary>
    private ProjectsDocument SnapshotForSave()
    {
        var snapshot = new ProjectsDocument
        {
            Version = _document.Version,
            ActiveProjectId = _document.ActiveProjectId,
            ExpandedGroupId = _document.ExpandedGroupId,
            ActiveDeviceKey = ActiveDeviceKey,
        };

        if (_document.LastProjectByDevice.Count > 0)
        {
            snapshot.LastProjectByDevice = new Dictionary<string, string>(_document.LastProjectByDevice, StringComparer.Ordinal);
        }

        if (_document.DeviceAppearances.Count > 0)
        {
            var appearances = new Dictionary<string, DeviceAppearance>(_document.DeviceAppearances.Count, StringComparer.Ordinal);
            foreach (var (key, value) in _document.DeviceAppearances)
            {
                appearances[key] = new DeviceAppearance
                {
                    Color = value.Color,
                    Icon = value.Icon,
                    Image = value.Image,
                };
            }
            snapshot.DeviceAppearances = appearances;
        }

        if (_document.Groups.Count > 0)
        {
            var groups = new List<ProjectGroup>(_document.Groups.Count);
            foreach (var g in _document.Groups)
            {
                groups.Add(new ProjectGroup
                {
                    Id = g.Id,
                    Name = g.Name,
                    Color = g.Color,
                    MergeWorkspaces = g.MergeWorkspaces,
                    RemoteHost = g.RemoteHost,
                    RemoteId = g.RemoteId,
                });
            }
            snapshot.Groups = groups;
        }

        if (_document.Projects.Count > 0)
        {
            var projects = new List<Project>(_document.Projects.Count);
            foreach (var project in _document.Projects)
            {
                projects.Add(SnapshotProject(project));
            }
            snapshot.Projects = projects;
        }

        return snapshot;
    }

    private Project SnapshotProject(Project project)
    {
        var sourceItems = project.Items;
        var hasTransient = false;
        List<ProjectItem>? items = null;
        string? activeItemId = null;
        var activeCandidate = project.ActiveItemId;

        if (sourceItems.Count > 0)
        {
            foreach (var item in sourceItems)
            {
                if (IsTransientItem(project, item))
                {
                    hasTransient = true;
                    continue;
                }
                items ??= new List<ProjectItem>(sourceItems.Count);
                items.Add(item);
                if (activeCandidate is not null && item.Id == activeCandidate)
                {
                    activeItemId = activeCandidate;
                }
            }
            if (activeItemId is null && items is { Count: > 0 })
            {
                activeItemId = items[0].Id;
            }
        }

        var snapshot = new Project
        {
            Id = project.Id,
            Name = project.Name,
            Path = project.Path,
            SshHost = project.SshHost,
            RemoteHost = project.RemoteHost,
            RemoteId = project.RemoteId,
            Color = project.Color,
            Icon = project.Icon,
            Image = project.Image,
            IsExpanded = project.IsExpanded,
            IsHidden = project.IsHidden,
            GroupId = project.GroupId,
            ActiveItemId = activeItemId,
            DockLayout = hasTransient ? null : project.DockLayout,
            RightPanelTab = project.RightPanelTab,
            RememberedActiveItemId = ProjectLocation.IsOnRemoteHost(project)
                ? (project.RememberedActiveItemId ?? activeCandidate ?? activeItemId)
                : activeItemId,
            RememberedDockLayout = ProjectLocation.IsOnRemoteHost(project)
                ? (project.RememberedDockLayout ?? project.DockLayout)
                : null,
            RememberedClosedItemIds = ProjectLocation.IsOnRemoteHost(project) && project.RememberedClosedItemIds is { Count: > 0 }
                ? [.. project.RememberedClosedItemIds]
                : [],
            ItemSortMode = project.ItemSortMode,
            LifecycleEventsEnabled = project.LifecycleEventsEnabled,
            Sandbox = project.Sandbox,
            CreatedAt = project.CreatedAt,
        };

        if (project.PreviousPaths.Count > 0)
        {
            snapshot.PreviousPaths = [.. project.PreviousPaths];
        }
        if (items is { Count: > 0 })
        {
            snapshot.Items = items;
        }
        if (project.Workspaces.Count > 0)
        {
            snapshot.Workspaces = [.. project.Workspaces];
        }
        if (project.Tunnels.Count > 0)
        {
            snapshot.Tunnels = [.. project.Tunnels];
        }
        if (project.RunConfigurations.Count > 0)
        {
            var runConfigs = new List<ProjectRunConfiguration>(project.RunConfigurations.Count);
            foreach (var config in project.RunConfigurations)
            {
                runConfigs.Add(config.Clone());
            }
            snapshot.RunConfigurations = runConfigs;
        }

        if (items is { Count: > 0 } && (project.PinnedItemIds.Count > 0 || project.ManualItemOrder.Count > 0))
        {
            var savedIds = new HashSet<string>(items.Count, StringComparer.Ordinal);
            foreach (var item in items)
            {
                savedIds.Add(item.Id);
            }
            if (project.PinnedItemIds.Count > 0)
            {
                List<string>? pinned = null;
                foreach (var id in project.PinnedItemIds)
                {
                    if (savedIds.Contains(id))
                    {
                        (pinned ??= new List<string>(project.PinnedItemIds.Count)).Add(id);
                    }
                }
                if (pinned is not null)
                {
                    snapshot.PinnedItemIds = pinned;
                }
            }
            if (project.ManualItemOrder.Count > 0)
            {
                List<string>? manual = null;
                foreach (var id in project.ManualItemOrder)
                {
                    if (savedIds.Contains(id))
                    {
                        (manual ??= new List<string>(project.ManualItemOrder.Count)).Add(id);
                    }
                }
                if (manual is not null)
                {
                    snapshot.ManualItemOrder = manual;
                }
            }
        }

        if (project.AgentAccounts.Count > 0)
        {
            snapshot.AgentAccounts = new Dictionary<string, string>(project.AgentAccounts, StringComparer.Ordinal);
        }
        if (project.AgentBackends.Count > 0)
        {
            snapshot.AgentBackends = new Dictionary<string, string>(project.AgentBackends, StringComparer.Ordinal);
        }
        if (project.RemoteItemBackends.Count > 0)
        {
            snapshot.RemoteItemBackends = new Dictionary<string, string>(project.RemoteItemBackends, StringComparer.Ordinal);
        }

        return snapshot;
    }
}
