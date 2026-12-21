using System.Text.Json;
using Octopus.Acp.Protocol;

namespace Octopus.Acp.Process;

/// <summary>
/// Reads Gemini CLI's on-disk task tracker (<c>TrackerService</c>) and local plan files when
/// <c>gemini --acp</c> omits structured <c>returnDisplay</c> payloads from <c>tool_call_update</c>.
/// </summary>
public static class GeminiTrackerReader
{
    private const int MaxTaskFiles = 256;
    private const int DefaultMaxPlanBytes = 256 * 1024;

    private sealed record RawTrackerTask(
        string Id,
        string Title,
        string Status,
        string? ParentId,
        List<string> Dependencies,
        string? SubagentSessionId);

    /// <summary>
    /// Reads the current session's Gemini tracker tasks from disk and returns them ordered hierarchically
    /// (roots first, children nested under their parent). Returns an empty list if no tracker files exist.
    /// </summary>
    public static IReadOnlyList<AcpPlanEntry> ReadTrackerTasks(
        string? workingDirectory,
        string? sessionId,
        string? geminiHomeOverride = null)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory)) return [];

        var geminiDir = ResolveGeminiDir(geminiHomeOverride);
        if (string.IsNullOrEmpty(geminiDir) || !Directory.Exists(geminiDir)) return [];

        var projectTempDir = ResolveProjectTempDir(geminiDir, workingDirectory);
        if (string.IsNullOrEmpty(projectTempDir)) return [];

        var trackerDir = ResolveTrackerDir(projectTempDir, sessionId);
        if (string.IsNullOrEmpty(trackerDir)) return [];

        string[] files;
        try
        {
            files = Directory.GetFiles(trackerDir, "*.json", SearchOption.TopDirectoryOnly);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        if (files.Length == 0) return [];
        Array.Sort(files, StringComparer.Ordinal);

        var tasks = new List<RawTrackerTask>(Math.Min(files.Length, MaxTaskFiles));
        var limit = Math.Min(files.Length, MaxTaskFiles);
        for (var i = 0; i < limit; i++)
        {
            if (TryParseTaskFile(files[i]) is { } parsed)
            {
                tasks.Add(parsed);
            }
        }

        if (tasks.Count == 0) return [];
        return BuildOrderedEntries(tasks);
    }

    /// <summary>Safely reads a local Gemini plan Markdown file referenced by <c>exit_plan_mode</c>.</summary>
    public static string? TryReadPlanMarkdown(string? planPath, int maxBytes = DefaultMaxPlanBytes)
    {
        if (string.IsNullOrWhiteSpace(planPath)) return null;
        var trimmed = planPath.Trim();
        try
        {
            var info = new FileInfo(trimmed);
            if (!info.Exists || info.Length == 0 || info.Length > maxBytes)
            {
                return null;
            }
            var text = File.ReadAllText(info.FullName).Trim();
            return string.IsNullOrEmpty(text) ? null : text;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }

    private static string? ResolveGeminiDir(string? geminiHomeOverride)
    {
        if (!string.IsNullOrWhiteSpace(geminiHomeOverride))
        {
            var trimmed = geminiHomeOverride.Trim();
            var nested = Path.Combine(trimmed, ".gemini");
            return Directory.Exists(nested) ? nested : trimmed;
        }

        var envHome = Environment.GetEnvironmentVariable("GEMINI_CLI_HOME");
        if (!string.IsNullOrWhiteSpace(envHome))
        {
            var nested = Path.Combine(envHome.Trim(), ".gemini");
            return Directory.Exists(nested) ? nested : envHome.Trim();
        }

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrWhiteSpace(userProfile) ? null : Path.Combine(userProfile, ".gemini");
    }

    private static string? ResolveProjectTempDir(string geminiDir, string workingDirectory)
    {
        var tmpDir = Path.Combine(geminiDir, "tmp");
        if (!Directory.Exists(tmpDir)) return null;

        var normalizedTarget = NormalizePathForCompare(workingDirectory);
        var projectsPath = Path.Combine(geminiDir, "projects.json");
        if (File.Exists(projectsPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(projectsPath));
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("projects", out var projectsEl)
                    && projectsEl.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in projectsEl.EnumerateObject())
                    {
                        if (prop.Value.ValueKind != JsonValueKind.String) continue;
                        var shortId = prop.Value.GetString();
                        if (string.IsNullOrWhiteSpace(shortId)) continue;
                        if (PathsMatch(NormalizePathForCompare(prop.Name), normalizedTarget))
                        {
                            var candidate = Path.Combine(tmpDir, shortId);
                            if (Directory.Exists(candidate)) return candidate;
                        }
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
                // Fall back to scanning .project_root markers below.
            }
        }

        try
        {
            foreach (var subDir in Directory.EnumerateDirectories(tmpDir))
            {
                var markerPath = Path.Combine(subDir, ".project_root");
                if (!File.Exists(markerPath)) continue;
                var marker = File.ReadAllText(markerPath).Trim();
                if (PathsMatch(NormalizePathForCompare(marker), normalizedTarget))
                {
                    return subDir;
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        return null;
    }

    private static string? ResolveTrackerDir(string projectTempDir, string? sessionId)
    {
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            var safeSession = sessionId.Trim();
            if (!safeSession.Contains('/', StringComparison.Ordinal)
                && !safeSession.Contains('\\', StringComparison.Ordinal)
                && !safeSession.Contains("..", StringComparison.Ordinal))
            {
                var sessionTracker = Path.Combine(projectTempDir, safeSession, "tracker");
                if (Directory.Exists(sessionTracker))
                {
                    return sessionTracker;
                }
            }
        }

        var sharedTracker = Path.Combine(projectTempDir, "tracker");
        return Directory.Exists(sharedTracker) ? sharedTracker : null;
    }

    private static RawTrackerTask? TryParseTaskFile(string path)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            var id = AcpProtocolParser.TryStr(root, "id")?.Trim();
            var title = AcpProtocolParser.TryStr(root, "title")?.Trim();
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(title)) return null;

            var status = AcpProtocolParser.NormalizeTaskStatus(AcpProtocolParser.TryStr(root, "status")) ?? "pending";
            var parentId = AcpProtocolParser.TryStr(root, "parentId")?.Trim();
            var subagentSessionId = AcpProtocolParser.TryStr(root, "subagentSessionId")?.Trim();

            var deps = new List<string>();
            if (AcpProtocolParser.TryArr(root, "dependencies") is { } depsEl)
            {
                foreach (var dep in depsEl.EnumerateArray())
                {
                    if (dep.ValueKind == JsonValueKind.String && dep.GetString() is { Length: > 0 } depId)
                    {
                        deps.Add(depId.Trim());
                    }
                }
            }

            return new RawTrackerTask(id, title, status, string.IsNullOrEmpty(parentId) ? null : parentId, deps, subagentSessionId);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static List<AcpPlanEntry> BuildOrderedEntries(List<RawTrackerTask> tasks)
    {
        var byId = new Dictionary<string, RawTrackerTask>(tasks.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var t in tasks)
        {
            byId.TryAdd(t.Id, t);
        }

        var childrenByParent = new Dictionary<string, List<RawTrackerTask>>(StringComparer.OrdinalIgnoreCase);
        var roots = new List<RawTrackerTask>();
        foreach (var t in tasks)
        {
            if (t.ParentId is not null && byId.ContainsKey(t.ParentId))
            {
                if (!childrenByParent.TryGetValue(t.ParentId, out var children))
                {
                    children = [];
                    childrenByParent[t.ParentId] = children;
                }
                children.Add(t);
            }
            else
            {
                roots.Add(t);
            }
        }

        var ordered = new List<AcpPlanEntry>(tasks.Count);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AppendTree(RawTrackerTask task, int depth)
        {
            if (!visited.Add(task.Id)) return;
            var content = depth > 0 ? $"{new string(' ', depth * 2)}{task.Title}" : task.Title;
            ordered.Add(new AcpPlanEntry
            {
                Id = task.Id,
                Content = content,
                Status = task.Status,
                Owner = task.SubagentSessionId,
                BlockedBy = [.. task.Dependencies],
            });
            if (childrenByParent.TryGetValue(task.Id, out var children))
            {
                foreach (var child in children)
                {
                    AppendTree(child, depth + 1);
                }
            }
        }

        foreach (var root in roots)
        {
            AppendTree(root, depth: 0);
        }
        foreach (var remaining in tasks)
        {
            AppendTree(remaining, depth: 0);
        }

        return ordered;
    }

    private static string NormalizePathForCompare(string path)
    {
        try
        {
            return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path.Trim().TrimEnd('/', '\\');
        }
    }

    private static bool PathsMatch(string left, string right) =>
        string.Equals(left, right, StringComparison.Ordinal)
        || (Path.DirectorySeparatorChar == '\\' && string.Equals(left, right, StringComparison.OrdinalIgnoreCase));
}
