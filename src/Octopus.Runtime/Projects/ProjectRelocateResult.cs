using Octopus.App.Services.Workspaces;
using Octopus.Core.Projects;

namespace Octopus.App.Services;

/// <summary>Reason why <see cref="IProjectService.RelocateProject"/> did not relocate a project.</summary>
public enum ProjectRelocateError
{
    None = 0,
    ProjectNotFound,
    UnsupportedLocation,
    PathRequired,
    InvalidPath,
    NotADirectory,
    DirectoryNotFound,
    PathAlreadyInUse,
}

/// <summary>Outcome of relocating a local project to a new directory path.</summary>
public sealed record ProjectRelocateResult(
    bool Succeeded,
    Project? Project = null,
    string? PreviousPath = null,
    string? NewPath = null,
    ProjectRelocateError Error = ProjectRelocateError.None,
    Project? ConflictingProject = null,
    WorktreeRepairReport? WorktreeRepair = null);
