using Octopus.Core.Projects;

namespace Octopus.App.Services;

public sealed class ProjectChangedEventArgs(
    ProjectChangeKind kind,
    Project? project = null,
    ProjectItem? item = null,
    ProjectGroup? group = null,
    string? remoteHost = null,
    string? previousPath = null) : EventArgs
{
    public ProjectChangeKind Kind { get; } = kind;
    public Project? Project { get; } = project;
    public ProjectItem? Item { get; } = item;
    public ProjectGroup? Group { get; } = group;
    /// <summary>When set, this change only affects mirrored state for that paired remote host.</summary>
    public string? RemoteHost { get; } = remoteHost ?? project?.RemoteHost ?? group?.RemoteHost;
    /// <summary>Set when a project was relocated to a new root directory: the path it pointed to before.</summary>
    public string? PreviousPath { get; } = previousPath;
}
