using System.Text.Json;
using Octopus.Core.Projects;
using Octopus.Platform;

namespace Octopus.Storage;

/// <summary>Stores projects in <c>&lt;DataDirectory&gt;/projects.json</c>.</summary>
public sealed class JsonProjectStore(IAppPaths paths) : IProjectStore
{
    private readonly string _path = Path.Combine(paths.DataDirectory, "projects.json");
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<ProjectsDocument> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_path)) return new ProjectsDocument();
            string text;
            try { text = await File.ReadAllTextAsync(_path, cancellationToken).ConfigureAwait(false); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new ProjectsDocument(); }
            try
            {
                var document = JsonSerializer.Deserialize(text, OctopusJsonContext.FileTypeInfo<ProjectsDocument>()) ?? throw new JsonException("null document");
                return ProjectsDocumentNormalizer.Normalize(document);
            }
            catch (JsonException)
            {
                AtomicFile.Quarantine(_path);
                return new ProjectsDocument();
            }
        }
        finally { _gate.Release(); }
    }

    public async Task SaveAsync(ProjectsDocument document, CancellationToken cancellationToken = default)
    {
        var sanitized = SanitizeForSave(document);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await Task.Run(() => AtomicFile.WriteJson(_path, sanitized, OctopusJsonContext.FileTypeInfo<ProjectsDocument>()), cancellationToken).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private static ProjectsDocument SanitizeForSave(ProjectsDocument document)
    {
        if (document?.Projects is not { Count: > 0 })
        {
            return document ?? new ProjectsDocument();
        }
        var hasDirtyRunConfig = false;
    scanProjects:
        foreach (var project in document.Projects)
        {
            if (project?.RunConfigurations is not { Count: > 0 }) continue;
            foreach (var config in project.RunConfigurations)
            {
                if (config?.SecretEnvKeys is { Count: > 0 } && config.Env is { Count: > 0 })
                {
                    foreach (var secretKey in config.SecretEnvKeys)
                    {
                        if (!string.IsNullOrWhiteSpace(secretKey) && config.Env.ContainsKey(secretKey.Trim()))
                        {
                            hasDirtyRunConfig = true;
                            break scanProjects;
                        }
                    }
                }
            }
        }
        if (!hasDirtyRunConfig)
        {
            return document;
        }

        return new ProjectsDocument
        {
            Version = document.Version,
            ActiveProjectId = document.ActiveProjectId,
            ExpandedGroupId = document.ExpandedGroupId,
            ActiveDeviceKey = document.ActiveDeviceKey,
            LastProjectByDevice = document.LastProjectByDevice,
            DeviceAppearances = document.DeviceAppearances,
            Groups = document.Groups,
            Projects = document.Projects.Select(p => p is null ? null! : new Project
            {
                Id = p.Id,
                Name = p.Name,
                Path = p.Path,
                SshHost = p.SshHost,
                RemoteHost = p.RemoteHost,
                RemoteId = p.RemoteId,
                Color = p.Color,
                Icon = p.Icon,
                Image = p.Image,
                IsExpanded = p.IsExpanded,
                IsHidden = p.IsHidden,
                GroupId = p.GroupId,
                ActiveItemId = p.ActiveItemId,
                DockLayout = p.DockLayout,
                RightPanelTab = p.RightPanelTab,
                RememberedActiveItemId = p.RememberedActiveItemId,
                RememberedDockLayout = p.RememberedDockLayout,
                RememberedClosedItemIds = p.RememberedClosedItemIds is null ? [] : [.. p.RememberedClosedItemIds],
                Items = p.Items,
                Workspaces = p.Workspaces,
                Tunnels = p.Tunnels,
                AgentAccounts = p.AgentAccounts,
                AgentBackends = p.AgentBackends,
                RemoteItemBackends = p.RemoteItemBackends,
                Sandbox = p.Sandbox,
                RunConfigurations = p.RunConfigurations is null ? [] : p.RunConfigurations.Select(c => c.Clone()).ToList(),
                ItemSortMode = p.ItemSortMode,
                PinnedItemIds = p.PinnedItemIds is null ? [] : [.. p.PinnedItemIds],
                ManualItemOrder = p.ManualItemOrder is null ? [] : [.. p.ManualItemOrder],
                PreviousPaths = [.. p.PreviousPaths],
                CreatedAt = p.CreatedAt,
            }).ToList(),
        };
    }
}
