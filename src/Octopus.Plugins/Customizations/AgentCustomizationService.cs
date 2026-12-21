using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Octopus.Core.Settings;
using Octopus.Plugins.Skills;

namespace Octopus.Plugins.Customizations;

public enum CustomizationKind
{
    /// <summary>A folder holding <c>SKILL.md</c>.</summary>
    Skill,
    /// <summary>A custom agent Markdown file (<c>*.agent.md</c>, or Claude's <c>*.md</c>).</summary>
    AgentFile,
}

public enum CustomizationSyncOutcome
{
    Copied,
    /// <summary>The agent already has its own item of that name; Octopus never overwrites it.</summary>
    AlreadyPresent,
    /// <summary>A copy Octopus made earlier whose source is gone, disabled or no longer targeted.</summary>
    Removed,
    Failed,
}

/// <summary>How a configured location resolves right now.</summary>
/// <param name="ResolvedPath">Null when the path is relative and no project is open, or when it is malformed.</param>
public sealed record CustomizationLocationInfo(string Path, string? ResolvedPath, SkillInstallScope Scope, bool Exists, int ItemCount);

/// <param name="Name">
/// The identity: the skill's folder name, or the agent file name without <c>.agent.md</c>/<c>.md</c>. It is already a
/// valid file name, so synced copies keep it; front matter names may be in any language and are only for display.
/// </param>
/// <param name="DisplayName">The front matter <c>name</c>, or <paramref name="Name"/> when there is none.</param>
/// <param name="SourcePath">The skill folder, or the agent file.</param>
/// <param name="LocationRoot">The resolved location the item was found in.</param>
public sealed record DiscoveredCustomization(
    CustomizationKind Kind,
    string Name,
    string DisplayName,
    string Description,
    string SourcePath,
    string LocationRoot,
    SkillInstallScope Scope);

/// <summary>An agent that skills (and, when it has a folder for them, agent files) can be synced into.</summary>
/// <param name="SkillsDirectory">Relative to the user's home, e.g. <c>.claude/skills</c>.</param>
/// <param name="AgentsDirectory">Relative to the user's home; null when the agent has no custom agent files.</param>
public sealed record CustomizationSyncTarget(
    string Id,
    string DisplayName,
    string DisplayNameZh,
    string SkillsDirectory,
    string? AgentsDirectory,
    string AgentFileSuffix);

public sealed record CustomizationSyncEntry(
    string TargetId,
    CustomizationKind Kind,
    string Name,
    string DestinationPath,
    CustomizationSyncOutcome Outcome,
    string? Error = null);

public sealed record CustomizationSyncResult(IReadOnlyList<CustomizationSyncEntry> Entries)
{
    public int CopiedCount => Entries.Count(e => e.Outcome == CustomizationSyncOutcome.Copied);
    public int AlreadyPresentCount => Entries.Count(e => e.Outcome == CustomizationSyncOutcome.AlreadyPresent);
    public int RemovedCount => Entries.Count(e => e.Outcome == CustomizationSyncOutcome.Removed);
    public int FailedCount => Entries.Count(e => e.Outcome == CustomizationSyncOutcome.Failed);
}

/// <summary>What Octopus copied into one agent folder: entry name (folder or file) → source path.</summary>
internal sealed record CustomizationSyncManifest(Dictionary<string, string> Entries);

[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true)]
[JsonSerializable(typeof(CustomizationSyncManifest))]
internal sealed partial class CustomizationJson : JsonSerializerContext;

/// <summary>
/// Discovers skills and agent files in configured locations, the way VS Code reads <c>chat.agentSkillsLocations</c> and
/// <c>chat.agentFilesLocations</c>, and forwards them to CLI agents by copying them into each agent's native folder.
/// Copies are recorded in a <see cref="ManifestFileName"/> next to them, so Octopus only ever updates or removes what it
/// wrote itself and never treats its own copies as sources.
/// </summary>
public sealed class AgentCustomizationService
{
    public const string ManifestFileName = ".octopus-synced.json";
    private const string SkillFileName = "SKILL.md";
    private const int MaxFileBytes = 256 * 1024;

    private readonly string _userHome;

    public AgentCustomizationService(string? userHomeDirectory = null)
    {
        _userHome = string.IsNullOrWhiteSpace(userHomeDirectory)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : userHomeDirectory;
    }

    public static IReadOnlyList<CustomizationSyncTarget> SyncTargets { get; } =
    [
        .. PluginSkillInstaller.BuiltInTargets.Select(spec =>
        {
            var (agentsDirectory, suffix) = AgentFileFolder(spec.Id);
            return new CustomizationSyncTarget(
                spec.Id,
                spec.DisplayName,
                spec.DisplayNameZh,
                Path.GetDirectoryName(spec.GlobalRelativePath) ?? spec.GlobalRelativePath,
                agentsDirectory,
                suffix);
        }),
    ];

    // Only agents with a documented user-level folder for custom agent files. Claude reads <name>.md, Copilot <name>.agent.md.
    private static (string? Directory, string Suffix) AgentFileFolder(string targetId) => targetId switch
    {
        "claude" => (Path.Combine(".claude", "agents"), ".md"),
        "copilot" => (Path.Combine(".copilot", "agents"), ".agent.md"),
        _ => (null, ".md"),
    };

    /// <summary>
    /// <c>~</c> and absolute paths are user-wide; relative paths follow the open project, as VS Code resolves them
    /// against the workspace.
    /// </summary>
    public (string? FullPath, SkillInstallScope Scope) ResolveLocation(string rawPath, string? projectRoot)
    {
        var trimmed = rawPath.Trim();
        try
        {
            if (trimmed.Length == 0) return (null, SkillInstallScope.UserGlobal);
            if (trimmed == "~") return (Path.GetFullPath(_userHome), SkillInstallScope.UserGlobal);
            if (trimmed.StartsWith("~/", StringComparison.Ordinal) || trimmed.StartsWith("~\\", StringComparison.Ordinal))
            {
                return (Path.GetFullPath(Path.Combine(_userHome, trimmed[2..])), SkillInstallScope.UserGlobal);
            }
            if (Path.IsPathRooted(trimmed)) return (Path.GetFullPath(trimmed), SkillInstallScope.UserGlobal);
            return string.IsNullOrWhiteSpace(projectRoot)
                ? (null, SkillInstallScope.ProjectLocal)
                : (Path.GetFullPath(Path.Combine(projectRoot, trimmed)), SkillInstallScope.ProjectLocal);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            // A malformed path in settings must not break discovery; its settings row reports it as not found.
            return (null, SkillInstallScope.UserGlobal);
        }
    }

    public CustomizationLocationInfo DescribeLocation(CustomizationKind kind, string path, string? projectRoot) =>
        InspectLocation(kind, path, projectRoot).Info;

    public (CustomizationLocationInfo Info, IReadOnlyList<DiscoveredCustomization> Items) InspectLocation(
        CustomizationKind kind, string path, string? projectRoot)
    {
        var (resolved, scope) = ResolveLocation(path, projectRoot);
        if (resolved is null || !Directory.Exists(resolved))
        {
            return (new CustomizationLocationInfo(path, resolved, scope, false, 0), []);
        }
        var items = ScanLocation(kind, resolved, scope, projectRoot).ToArray();
        return (new CustomizationLocationInfo(path, resolved, scope, true, items.Length), items);
    }

    /// <summary>
    /// Everything found in the enabled locations, in their order. A name found again in a later location is skipped,
    /// so project locations (listed first by default) shadow user ones.
    /// </summary>
    public IReadOnlyList<DiscoveredCustomization> Discover(CustomizationKind kind, IEnumerable<string> enabledLocations, string? projectRoot)
    {
        var found = new List<DiscoveredCustomization>();
        HashSet<string> names = [with(StringComparer.OrdinalIgnoreCase)];
        HashSet<string> roots = [with(StringComparer.OrdinalIgnoreCase)];
        foreach (var raw in enabledLocations)
        {
            var (resolved, scope) = ResolveLocation(raw, projectRoot);
            if (resolved is null || !Directory.Exists(resolved) || !roots.Add(TrimSeparators(resolved))) continue;
            foreach (var item in ScanLocation(kind, resolved, scope, projectRoot))
            {
                if (names.Add(item.Name)) found.Add(item);
            }
        }
        return found;
    }

    /// <summary>
    /// Writes a starter agent file into the first enabled location that resolves (so with the defaults, the project's
    /// <c>.github/agents</c> when a project is open) and returns its path. The name is kept clear of every discovered agent,
    /// since an earlier location would otherwise shadow the new file. Copilot folders get <c>.agent.md</c>, others <c>.md</c>.
    /// </summary>
    /// <exception cref="IOException">The folder or file cannot be written.</exception>
    /// <exception cref="UnauthorizedAccessException">The folder or file cannot be written.</exception>
    public string? CreateAgentFile(IReadOnlyList<string> enabledLocations, string? projectRoot)
    {
        string? folder = null;
        foreach (var raw in enabledLocations)
        {
            if (ResolveLocation(raw, projectRoot).FullPath is { } resolved)
            {
                folder = resolved;
                break;
            }
        }
        if (folder is null) return null;

        var taken = Discover(CustomizationKind.AgentFile, enabledLocations, projectRoot)
            .Select(a => a.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var suffix = IsCopilotFolder(folder) ? ".agent.md" : ".md";
        var baseName = "new-agent";
        for (var i = 2; taken.Contains(baseName) || File.Exists(Path.Combine(folder, baseName + suffix)); i++)
        {
            baseName = $"new-agent-{i}";
        }

        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, baseName + suffix);
        File.WriteAllText(path, $"""
            ---
            name: {baseName}
            description: When to pick this agent, in one line.
            ---

            You are ...

            """);
        return path;
    }

    private static bool IsCopilotFolder(string folder) =>
        folder.Replace('\\', '/').Split('/').Any(part => part is ".github" or ".copilot");

    private readonly Lock _syncLock = new();

    public sealed record SyncPlan(ImmutableArray<string> Skills,
        ImmutableArray<string> Agents, ImmutableArray<string> Targets);

    // Capture values on the settings owner thread, before dispatching any disk work.
    public static SyncPlan Snapshot(AgentCustomizationSettings settings) => new(
        [.. settings.SkillLocations.Where(l => l.Enabled).Select(l => l.Path)],
        [.. settings.AgentFileLocations.Where(l => l.Enabled).Select(l => l.Path)],
        [.. settings.SyncTargets]);

    public CustomizationSyncResult Sync(SyncPlan plan, CancellationToken cancellationToken = default) =>
        Sync(plan.Skills, plan.Agents, plan.Targets, cancellationToken);

    /// <summary>
    /// Copies the items of user-wide locations into the user folders of <paramref name="targetIds"/>, and removes copies
    /// it made earlier that are no longer wanted (including from agents that were unchecked). Project locations are not
    /// synced: that would write untracked files into the repository.
    /// </summary>
    public CustomizationSyncResult Sync(
        IReadOnlyList<string> enabledSkillLocations,
        IReadOnlyList<string> enabledAgentFileLocations,
        IReadOnlyCollection<string> targetIds,
        CancellationToken cancellationToken = default)
    {
        lock (_syncLock)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var skills = Discover(CustomizationKind.Skill, enabledSkillLocations, projectRoot: null);
            var agentFiles = Discover(CustomizationKind.AgentFile, enabledAgentFileLocations, projectRoot: null);
            var entries = new List<CustomizationSyncEntry>();
            var folders = new Dictionary<string, List<SyncDestination>>(StringComparer.OrdinalIgnoreCase);
            foreach (var target in SyncTargets)
            {
                var selected = targetIds.Contains(target.Id, StringComparer.OrdinalIgnoreCase);
                AddDestination(target, CustomizationKind.Skill, target.SkillsDirectory, selected);
                if (target.AgentsDirectory is { } agentsDirectory)
                {
                    AddDestination(target, CustomizationKind.AgentFile, agentsDirectory, selected);
                }
            }
            foreach (var (folder, destinations) in folders)
            {
                cancellationToken.ThrowIfCancellationRequested();
                SyncFolder(folder, destinations, skills, agentFiles, entries, cancellationToken);
            }
            return new CustomizationSyncResult(entries);

            void AddDestination(CustomizationSyncTarget target, CustomizationKind kind, string relativePath, bool selected)
            {
                var folder = ResolveDirectory(Path.Combine(_userHome, relativePath));
                if (!folders.TryGetValue(folder, out var destinations))
                {
                    destinations = [];
                    folders.Add(folder, destinations);
                }
                destinations.Add(new SyncDestination(target, kind, selected));
            }
        }
    }

    private sealed record SyncDestination(CustomizationSyncTarget Target, CustomizationKind Kind, bool Selected);

    private static void SyncFolder(
        string folder,
        List<SyncDestination> destinations,
        IReadOnlyList<DiscoveredCustomization> skills,
        IReadOnlyList<DiscoveredCustomization> agents,
        List<CustomizationSyncEntry> output,
        CancellationToken cancellationToken)
    {
        var manifest = ReadManifest(folder);
        var desired = new Dictionary<string, (SyncDestination Destination, string Source)>(StringComparer.OrdinalIgnoreCase);
        // A shared directory has one manifest, so reconcile the union of selected targets before deleting stale entries.
        foreach (var destination in destinations)
        {
            if (!destination.Selected) continue;
            var kind = destination.Kind;
            foreach (var item in kind == CustomizationKind.Skill ? skills : agents)
            {
                if (IsSamePath(item.LocationRoot, folder)) continue;
                if (kind == CustomizationKind.AgentFile && new FileInfo(item.SourcePath).LinkTarget is not null) continue;
                var name = kind == CustomizationKind.Skill ? item.Name : item.Name + destination.Target.AgentFileSuffix;
                desired.TryAdd(name, (destination, item.SourcePath));
            }
        }
        if (desired.Count == 0 && manifest.Count == 0) return;

        // Cancellation must retain both completed copies and old entries we have not visited yet.
        var next = new Dictionary<string, string>(manifest, StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var name in manifest.Keys)
            {
                if (desired.ContainsKey(name)) continue;
                cancellationToken.ThrowIfCancellationRequested();
                var dest = Path.Combine(folder, name);
                var kind = Directory.Exists(dest) ? CustomizationKind.Skill : CustomizationKind.AgentFile;
                var destination = destinations.Find(d => d.Kind == kind) ?? destinations[0];
                var target = destination.Target;
                kind = destination.Kind;
                try
                {
                    DeleteEntry(dest);
                    next.Remove(name);
                    output.Add(new CustomizationSyncEntry(target.Id, kind, name, dest, CustomizationSyncOutcome.Removed));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // Keep tracking it so the next sync retries the removal.
                    output.Add(new CustomizationSyncEntry(target.Id, kind, name, dest, CustomizationSyncOutcome.Failed, e.Message));
                }
            }

            foreach (var (name, (destination, source)) in desired)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var dest = Path.Combine(folder, name);
                var (target, kind, _) = destination;
                if (!manifest.ContainsKey(name) && (Directory.Exists(dest) || File.Exists(dest)))
                {
                    output.Add(new CustomizationSyncEntry(target.Id, kind, name, dest, CustomizationSyncOutcome.AlreadyPresent));
                    continue;
                }
                try
                {
                    Directory.CreateDirectory(folder);
                    if (kind == CustomizationKind.Skill)
                    {
                        CopyDirectoryReplacing(source, dest);
                    }
                    else
                    {
                        CopyFileReplacing(source, dest);
                    }
                    next[name] = source;
                    output.Add(new CustomizationSyncEntry(target.Id, kind, name, dest, CustomizationSyncOutcome.Copied));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    output.Add(new CustomizationSyncEntry(target.Id, kind, name, dest, CustomizationSyncOutcome.Failed, e.Message));
                }
            }
        }
        finally
        {
            WriteManifest(folder, next);
        }
    }

    private IEnumerable<DiscoveredCustomization> ScanLocation(
        CustomizationKind kind,
        string root,
        SkillInstallScope scope,
        string? projectRoot)
    {
        // Project-local agent files are injected into prompts; never follow a directory link that escapes the repo.
        if (kind == CustomizationKind.AgentFile && scope == SkillInstallScope.ProjectLocal && !IsWithinProjectRoot(root, projectRoot))
        {
            return [];
        }

        // Copies Octopus synced into this folder are outputs; reading them back as sources would keep them alive forever.
        var managed = ReadManifest(root);
        return kind == CustomizationKind.Skill
            ? ScanSkills(root, scope, managed)
            : ScanAgentFiles(root, scope, managed);
    }

    private static IEnumerable<DiscoveredCustomization> ScanSkills(string root, SkillInstallScope scope, Dictionary<string, string> managed)
    {
        foreach (var dir in SafeEnumerate(() => Directory.GetDirectories(root)))
        {
            var folderName = Path.GetFileName(dir);
            if (managed.ContainsKey(folderName)) continue;
            var content = ReadBounded(Path.Combine(dir, SkillFileName));
            if (content is null) continue;
            var parsed = SkillMarkdownCodec.Parse(content, folderName);
            yield return new DiscoveredCustomization(
                CustomizationKind.Skill, folderName, DisplayNameOf(parsed.Name, folderName), parsed.Description, dir, root, scope);
        }
    }

    private static IEnumerable<DiscoveredCustomization> ScanAgentFiles(string root, SkillInstallScope scope, Dictionary<string, string> managed)
    {
        var rejectLinks = scope == SkillInstallScope.ProjectLocal;
        foreach (var file in SafeEnumerate(() => Directory.GetFiles(root, "*.md")))
        {
            var fileName = Path.GetFileName(file);
            if (managed.ContainsKey(fileName) || fileName.Equals("README.md", StringComparison.OrdinalIgnoreCase)) continue;
            var content = ReadBounded(file, rejectLinks);
            if (content is null) continue;
            var baseName = fileName.EndsWith(".agent.md", StringComparison.OrdinalIgnoreCase)
                ? fileName[..^".agent.md".Length]
                : fileName[..^".md".Length];
            if (baseName.Length == 0) continue;
            var parsed = SkillMarkdownCodec.Parse(content, baseName);
            yield return new DiscoveredCustomization(
                CustomizationKind.AgentFile, baseName, DisplayNameOf(parsed.Name, baseName), parsed.Description, file, root, scope);
        }
    }

    private static string DisplayNameOf(string frontMatterName, string fallback) =>
        string.IsNullOrWhiteSpace(frontMatterName) ? fallback : frontMatterName.Trim();

    private static IEnumerable<string> SafeEnumerate(Func<string[]> list)
    {
        try
        {
            return list().Order(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // An unreadable location contributes nothing; its settings row shows zero items.
            return [];
        }
    }

    public static string? ReadBounded(string path) => ReadBounded(path, rejectLinks: false);

    public static string? ReadBounded(string path, bool rejectLinks)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return null;
            if (rejectLinks && (info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0))
            {
                return null;
            }
            if (info.Length > MaxFileBytes) return null;
            return File.ReadAllText(path, Encoding.UTF8);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static Dictionary<string, string> ReadManifest(string folder)
    {
        var path = Path.Combine(folder, ManifestFileName);
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!File.Exists(path)) return result;
            var manifest = JsonSerializer.Deserialize(File.ReadAllText(path), CustomizationJson.Default.CustomizationSyncManifest);
            foreach (var (name, source) in manifest?.Entries ?? [])
            {
                // The manifest drives deletes: only plain names inside this folder are honored.
                if (IsPlainEntryName(name)) result[name] = source;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            // An unreadable manifest only means Octopus treats its old copies as the user's own and leaves them alone.
        }
        return result;
    }

    private static void WriteManifest(string folder, Dictionary<string, string> entries)
    {
        var path = Path.Combine(folder, ManifestFileName);
        if (entries.Count == 0)
        {
            if (File.Exists(path)) File.Delete(path);
            return;
        }
        var json = JsonSerializer.Serialize(new CustomizationSyncManifest(entries), CustomizationJson.Default.CustomizationSyncManifest);
        var tmp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(tmp, json, Encoding.UTF8);
        File.Move(tmp, path, overwrite: true);
    }

    private static bool IsPlainEntryName(string name) =>
        name.Length > 0 && name != "." && name != ".." && name == Path.GetFileName(name) && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

    private static void CopyDirectoryReplacing(string source, string dest)
    {
        var staging = dest + ".octopus-tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            CopyDirectoryRecursive(source, staging);
            if (Directory.Exists(dest) || File.Exists(dest)) DeleteEntry(dest);
            Directory.Move(staging, dest);
        }
        finally
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        }
    }

    private static void CopyDirectoryRecursive(string source, string dest)
    {
        Directory.CreateDirectory(dest);
        foreach (var file in Directory.GetFiles(source))
        {
            if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue;
            File.Copy(file, Path.Combine(dest, Path.GetFileName(file)), overwrite: true);
        }
        foreach (var dir in new DirectoryInfo(source).GetDirectories())
        {
            // Links could point anywhere (or back up the tree); VCS metadata is never part of a skill.
            if ((dir.Attributes & FileAttributes.ReparsePoint) != 0 || dir.Name == ".git") continue;
            CopyDirectoryRecursive(dir.FullName, Path.Combine(dest, dir.Name));
        }
    }

    private static void CopyFileReplacing(string source, string dest)
    {
        var tmp = dest + ".octopus-tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.Copy(source, tmp, overwrite: true);
            File.Move(tmp, dest, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    private static void DeleteEntry(string path)
    {
        var dir = new DirectoryInfo(path);
        if (dir.Exists)
        {
            // A link is removed itself; its target is not ours to delete.
            if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) dir.Delete();
            else dir.Delete(recursive: true);
        }
        else if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private static string TrimSeparators(string path) => path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    // Case-insensitive on every OS: a false match only skips copying into a folder whose name differs just by case.
    private static bool IsSamePath(string a, string b) =>
        string.Equals(ResolveDirectory(a), ResolveDirectory(b), StringComparison.OrdinalIgnoreCase);

    private static bool IsWithinProjectRoot(string folder, string? projectRoot)
    {
        if (string.IsNullOrWhiteSpace(projectRoot))
        {
            return false;
        }

        try
        {
            var resolvedBase = TrimSeparators(ResolveDirectory(projectRoot));
            var resolvedFolder = TrimSeparators(ResolveDirectory(folder));
            if (string.Equals(resolvedFolder, resolvedBase, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var prefix = resolvedBase.EndsWith(Path.DirectorySeparatorChar)
                ? resolvedBase
                : resolvedBase + Path.DirectorySeparatorChar;
            return resolvedFolder.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // Same bound as the common SYMLOOP_MAX: deeper than this is a loop, not a real layout.
    private const int MaxLinkHops = 40;

    private static string ResolveDirectory(string path, int hops = 0)
    {
        var directory = new DirectoryInfo(path);
        if (directory.Parent is not { } parent) return directory.FullName;
        var resolved = new DirectoryInfo(Path.Combine(ResolveDirectory(parent.FullName, hops), directory.Name));
        if (resolved.LinkTarget is null) return resolved.FullName;
        var target = resolved.ResolveLinkTarget(returnFinalTarget: true)?.FullName;
        if (target is null || hops >= MaxLinkHops) return TrimSeparators(target ?? resolved.FullName);
        // The final target is the path the link stores, so its own parents may still be links: on macOS a link into
        // the temp folder names "/var/…", while the other side resolves to "/private/var/…".
        return ResolveDirectory(TrimSeparators(target), hops + 1);
    }
}
