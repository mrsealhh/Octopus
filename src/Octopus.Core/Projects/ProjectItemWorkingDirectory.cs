namespace Octopus.Core.Projects;

/// <summary>
/// Which directory a sidebar session row stands for, and whether that directory can be opened on this computer.
/// </summary>
public static class ProjectItemWorkingDirectory
{
    /// <summary>The item's own directory when it has one, then its workspace's worktree, then the project folder.</summary>
    public static string? Resolve(Project project, ProjectItem item, ProjectWorkspace? workspace)
    {
        if (!string.IsNullOrWhiteSpace(item.WorkingDirectory)) return item.WorkingDirectory;
        if (workspace is { Path.Length: > 0 }) return workspace.Path;
        return string.IsNullOrWhiteSpace(project.Path) ? null : project.Path;
    }

    /// <summary>
    /// False when the directory only exists somewhere else: a project on an SSH or remote Octopus host, a workspace
    /// delegated to another device, or a sandboxed run whose paths live inside the container.
    /// </summary>
    public static bool IsOnThisComputer(Project project, ProjectWorkspace? workspace, bool sandboxed) =>
        !sandboxed
        && ProjectLocation.IsOnThisComputer(project)
        && workspace?.IsOnOtherDevice() != true;
}
