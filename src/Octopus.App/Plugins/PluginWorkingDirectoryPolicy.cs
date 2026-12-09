using Octopus.Core.Projects;
using Octopus.Plugins.Runtime;

namespace Octopus.App.Plugins;

/// <summary>
/// Validates plugin-supplied working directories against the current local project (and, for agent launches and
/// <c>process.run</c>/<c>process.spawn</c>, its sibling <c>&lt;project&gt;-worktrees</c> directory) by resolving
/// symlinks/junctions across every path segment.
/// </summary>
public static class PluginWorkingDirectoryPolicy
{
    private const int MaxSymlinkDepth = 40;

    private static StringComparison PathComparison =>
        OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    /// <summary>
    /// Resolves symlinks and directory junctions across every path segment from the root to the leaf.
    /// Non-existent trailing segments are preserved after resolving all existing ancestors.
    /// Returns <see langword="false"/> if the path is invalid, forms a symlink loop, or cannot be resolved safely.
    /// </summary>
    public static bool TryResolveRealPath(string? path, out string resolved)
    {
        resolved = "";
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0', StringComparison.Ordinal))
        {
            return false;
        }

        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception)
        {
            return false;
        }

        return TryResolveRealPathCore(full, depth: 0, out resolved);
    }

    private static bool TryResolveRealPathCore(string fullPath, int depth, out string resolved)
    {
        resolved = "";
        if (depth > MaxSymlinkDepth)
        {
            return false;
        }

        var root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(root))
        {
            return false;
        }

        var current = root;
        var remainder = fullPath[root.Length..];
        var segments = remainder.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

        foreach (var segment in segments)
        {
            current = Path.Combine(current, segment);
            try
            {
                FileSystemInfo info = Directory.Exists(current)
                    ? new DirectoryInfo(current)
                    : new FileInfo(current);

                if (info.LinkTarget is not null)
                {
                    var target = info.ResolveLinkTarget(returnFinalTarget: false);
                    if (target is null)
                    {
                        return false;
                    }
                    if (!TryResolveRealPathCore(Path.GetFullPath(target.FullName), depth + 1, out current))
                    {
                        return false;
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                return false;
            }
        }

        resolved = Path.TrimEndingDirectorySeparator(current);
        return true;
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="candidateRealPath"/> equals
    /// <paramref name="rootRealPath"/> or lies strictly underneath it.
    /// </summary>
    public static bool IsSameOrSubdirectory(string rootRealPath, string candidateRealPath)
    {
        if (string.IsNullOrEmpty(rootRealPath) || string.IsNullOrEmpty(candidateRealPath))
        {
            return false;
        }

        var root = Path.TrimEndingDirectorySeparator(rootRealPath);
        var candidate = Path.TrimEndingDirectorySeparator(candidateRealPath);
        if (string.Equals(candidate, root, PathComparison))
        {
            return true;
        }

        var prefix = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;
        return candidate.StartsWith(prefix, PathComparison);
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="project"/> is a local project on this computer and
    /// <paramref name="candidatePath"/> resolves (across all ancestor symlinks) inside the project root.
    /// </summary>
    public static bool IsWithinLocalProject(Project? project, string? candidatePath) =>
        project is not null
        && ProjectLocation.IsOnThisComputer(project)
        && IsWithinLocalProject(project.Path, candidatePath);

    /// <summary>
    /// Thread-safe overload for <see cref="IPluginProjectContext.Current"/> snapshots read from plugin threads.
    /// </summary>
    public static bool IsWithinLocalProject(PluginProjectInfo? project, string? candidatePath) =>
        project is not null
        && string.Equals(project.LocationKind, "local", StringComparison.Ordinal)
        && project.RemoteHost is null
        && project.SshHost is null
        && IsWithinLocalProject(project.Path, candidatePath);

    public static bool IsWithinLocalProject(string? projectPath, string? candidatePath) =>
        IsWithinLocalProjectCore(projectPath, candidatePath, allowSiblingWorktrees: false);

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="candidatePath"/> is inside the local project or its
    /// sibling <c>&lt;project&gt;-worktrees</c> root. This is the same boundary as
    /// <c>agents.launch*.workingDirectory</c> and lets <c>process.run</c> and <c>process.spawn</c> operate inside a git worktree.
    /// </summary>
    public static bool IsWithinLocalProjectOrWorktrees(Project? project, string? candidatePath) =>
        project is not null
        && ProjectLocation.IsOnThisComputer(project)
        && IsWithinLocalProjectCore(project.Path, candidatePath, allowSiblingWorktrees: true);

    /// <summary>
    /// Thread-safe overload for <see cref="IPluginProjectContext.Current"/> snapshots read from plugin threads.
    /// </summary>
    public static bool IsWithinLocalProjectOrWorktrees(PluginProjectInfo? project, string? candidatePath) =>
        project is not null
        && string.Equals(project.LocationKind, "local", StringComparison.Ordinal)
        && project.RemoteHost is null
        && project.SshHost is null
        && IsWithinLocalProjectCore(project.Path, candidatePath, allowSiblingWorktrees: true);

    public static bool IsWithinLocalProjectOrWorktrees(string? projectPath, string? candidatePath) =>
        IsWithinLocalProjectCore(projectPath, candidatePath, allowSiblingWorktrees: true);

    private static bool IsWithinLocalProjectCore(string? projectPath, string? candidatePath, bool allowSiblingWorktrees)
    {
        if (string.IsNullOrWhiteSpace(projectPath)
            || string.IsNullOrWhiteSpace(candidatePath)
            || !Path.IsPathFullyQualified(projectPath)
            || !Path.IsPathFullyQualified(candidatePath))
        {
            return false;
        }

        if (!TryResolveRealPath(projectPath, out var projectReal)
            || !TryResolveRealPath(candidatePath, out var candidateReal))
        {
            return false;
        }

        return IsSameOrSubdirectory(projectReal, candidateReal)
            || (allowSiblingWorktrees && IsWithinSiblingWorktrees(projectPath, projectReal, candidateReal));
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="candidatePath"/> is inside the local project or its
    /// sibling <c>&lt;project&gt;-worktrees</c> root. This is the same boundary as
    /// <c>agents.launch*.workingDirectory</c> and lets <c>process.run</c> publish from a git worktree.
    /// </summary>
    public static bool IsWithinLocalProjectOrWorktrees(Project? project, string? candidatePath) =>
        project is not null
        && ProjectLocation.IsOnThisComputer(project)
        && IsWithinLocalProjectOrWorktrees(project.Path, candidatePath);

    /// <summary>
    /// Thread-safe overload for <see cref="IPluginProjectContext.Current"/> snapshots read from plugin threads.
    /// </summary>
    public static bool IsWithinLocalProjectOrWorktrees(PluginProjectInfo? project, string? candidatePath) =>
        project is not null
        && string.Equals(project.LocationKind, "local", StringComparison.Ordinal)
        && project.RemoteHost is null
        && project.SshHost is null
        && IsWithinLocalProjectOrWorktrees(project.Path, candidatePath);

    public static bool IsWithinLocalProjectOrWorktrees(string? projectPath, string? candidatePath)
    {
        if (string.IsNullOrWhiteSpace(projectPath)
            || string.IsNullOrWhiteSpace(candidatePath)
            || !Path.IsPathFullyQualified(projectPath)
            || !Path.IsPathFullyQualified(candidatePath))
        {
            return false;
        }

        if (!TryResolveRealPath(projectPath, out var projectReal)
            || !TryResolveRealPath(candidatePath, out var candidateReal))
        {
            return false;
        }

        return IsSameOrSubdirectory(projectReal, candidateReal)
            || IsWithinSiblingWorktrees(projectPath, projectReal, candidateReal);
    }

    /// <summary>
    /// Validates and resolves an optional <c>workingDirectory</c> parameter for <c>agents.launch</c> and
    /// <c>agents.launchOnSurface</c>. Returns <see langword="null"/> when omitted/blank; otherwise returns the
    /// canonical real directory path.
    /// </summary>
    public static string? ResolveAgentLaunchWorkingDirectory(Project? project, string? requested)
    {
        if (string.IsNullOrWhiteSpace(requested))
        {
            return null;
        }

        if (project is null)
        {
            throw new PluginApiException("NotFound", "No project is open.");
        }

        if (!ProjectLocation.IsOnThisComputer(project))
        {
            throw PluginApiException.Invalid("Custom \"workingDirectory\" is only allowed for local projects.");
        }

        var trimmedRequest = requested.Trim();
        if (!Path.IsPathFullyQualified(trimmedRequest))
        {
            throw PluginApiException.Invalid("\"workingDirectory\" must be an absolute path.");
        }

        if (!TryResolveRealPath(project.Path, out var projectReal))
        {
            throw PluginApiException.Invalid("Current project directory could not be resolved.");
        }

        if (!TryResolveRealPath(trimmedRequest, out var candidateReal))
        {
            throw PluginApiException.Invalid($"Working directory \"{trimmedRequest}\" could not be resolved safely.");
        }

        var allowed = IsSameOrSubdirectory(projectReal, candidateReal)
            || IsWithinSiblingWorktrees(project.Path, projectReal, candidateReal);
        if (!allowed)
        {
            throw PluginApiException.Invalid(
                $"Working directory \"{trimmedRequest}\" must be inside the current local project or its sibling worktrees directory.");
        }

        if (!Directory.Exists(candidateReal))
        {
            throw new PluginApiException("NotFound", $"Working directory \"{trimmedRequest}\" does not exist.")
            {
                Path = trimmedRequest,
            };
        }

        return candidateReal;
    }

    private static bool IsWithinSiblingWorktrees(string projectPath, string projectReal, string candidateReal)
    {
        if (TryGetExpectedSiblingWorktreesRoot(projectReal, out var realSiblingWorktrees)
            && IsSameOrSubdirectory(realSiblingWorktrees, candidateReal))
        {
            return true;
        }

        string? projectFull = null;
        try
        {
            projectFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectPath));
        }
        catch (Exception)
        {
            // Ignore malformed logical path; projectReal check above already ran.
        }

        if (projectFull is not null
            && !string.Equals(projectFull, projectReal, PathComparison)
            && TryGetExpectedSiblingWorktreesRoot(projectFull, out var logicalSiblingWorktrees)
            && IsSameOrSubdirectory(logicalSiblingWorktrees, candidateReal))
        {
            return true;
        }

        return false;
    }

    private static bool TryGetExpectedSiblingWorktreesRoot(string projectDir, out string expectedWorktreesRoot)
    {
        expectedWorktreesRoot = "";
        var trimmed = Path.TrimEndingDirectorySeparator(projectDir);
        var parent = Path.GetDirectoryName(trimmed);
        var name = Path.GetFileName(trimmed);
        if (string.IsNullOrEmpty(parent) || string.IsNullOrEmpty(name))
        {
            // Filesystem roots (e.g. "/" or "C:\") have no parent directory and therefore no sibling worktrees root.
            return false;
        }

        if (!TryResolveRealPath(parent, out var parentReal))
        {
            return false;
        }

        var candidateWorktreesPath = Path.TrimEndingDirectorySeparator(Path.Combine(parentReal, $"{name}-worktrees"));
        if (!TryResolveRealPath(candidateWorktreesPath, out var resolvedWorktreesPath))
        {
            return false;
        }

        if (!string.Equals(resolvedWorktreesPath, candidateWorktreesPath, PathComparison))
        {
            // Reject when <project>-worktrees itself is a symlink/junction pointing outside the sibling path.
            return false;
        }

        expectedWorktreesRoot = resolvedWorktreesPath;
        return true;
    }
}
