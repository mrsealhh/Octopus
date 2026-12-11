using Octopus.App.Services.Workspaces;
using Octopus.Core.Projects;

namespace Octopus.App.Services;

/// <summary>
/// The working directory a process for an item starts in. Shared by the GUI and terminal launch paths and by
/// account-selection preflight so they cannot disagree about a missing saved directory.
/// </summary>
public static class AgentLaunchPaths
{
    public static string EffectiveWorkingDirectory(Project project, ProjectItem item)
    {
        if (!string.IsNullOrEmpty(item.WorkspaceId))
        {
            // Never silently fall back to the project root for a worktree-bound item: launching on the main branch
            // instead of the bound branch workspace would silently mutate the wrong checkout.
            var workspace = project.Workspaces.FirstOrDefault(w => w.Id == item.WorkspaceId);
            if (!string.IsNullOrWhiteSpace(item.WorkingDirectory))
            {
                return item.WorkingDirectory;
            }
            if (!string.IsNullOrWhiteSpace(workspace?.Path))
            {
                return workspace.Path;
            }
            return project.Path;
        }
        return EffectiveWorkingDirectory(project, item.WorkingDirectory);
    }

    public static string EffectiveWorkingDirectory(Project project, string? workingDirectory)
    {
        var cwd = string.IsNullOrWhiteSpace(workingDirectory) ? project.Path : workingDirectory;
        // A deleted non-worktree subdirectory falls back to the project root so restored tabs still open cleanly.
        if (ProjectLocation.IsOnThisComputer(project) && !Directory.Exists(cwd) && Directory.Exists(project.Path))
        {
            return project.Path;
        }
        return cwd;
    }

    /// <summary>
    /// Validates the working directory before starting a local terminal or agent process. Refuses to silently fall back
    /// to the main project root when a worktree-bound item's folder is missing or its git worktree link is broken.
    /// </summary>
    public static bool TryValidateWorkingDirectory(Project project, ProjectItem item, out string cwd, out string? error)
    {
        cwd = EffectiveWorkingDirectory(project, item);
        error = null;
        if (!ProjectLocation.IsOnThisComputer(project) || string.IsNullOrEmpty(item.WorkspaceId))
        {
            return true;
        }

        var workspace = project.Workspaces.FirstOrDefault(w => w.Id == item.WorkspaceId);
        var label = workspace?.DisplayName ?? item.WorkspaceId;
        var workspacePath = !string.IsNullOrWhiteSpace(workspace?.Path) ? workspace.Path : cwd;

        if (string.IsNullOrWhiteSpace(cwd) || !Directory.Exists(cwd))
        {
            error = $"Branch workspace '{label}' folder no longer exists at '{cwd}'. Relocate or remove the workspace before launching so work does not run on the main branch.";
            return false;
        }

        var health = WorktreeHealth.Check(workspacePath, project.Path);
        if (health == WorkspacePathIssue.Missing)
        {
            error = $"Branch workspace '{label}' folder no longer exists at '{workspacePath}'. Relocate or remove the workspace before launching so work does not run on the main branch.";
            return false;
        }
        if (health == WorkspacePathIssue.BrokenGitLink)
        {
            error = $"Branch workspace '{label}' has a broken git worktree link at '{workspacePath}' (for example after moving the repository). Run 'git worktree repair' or relocate the project before launching.";
            return false;
        }
        return true;
    }
}
