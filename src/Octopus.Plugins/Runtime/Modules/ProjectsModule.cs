using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Octopus.Agents;
using Octopus.Core.Projects;
using Octopus.Git;
using Octopus.Plugins.Manifests;

namespace Octopus.Plugins.Runtime.Modules;

/// <summary><c>octopus.projects</c>: the current project for everyone, all projects with the <c>projects</c> permission.</summary>
public sealed class ProjectsModule : IPluginApiModule
{
    private readonly IPluginProjectContext _projects;
    private readonly ConcurrentDictionary<PluginHost, byte> _currentListeners = new();
    private readonly ConcurrentDictionary<PluginHost, byte> _listListeners = new();

    public ProjectsModule(IPluginProjectContext projects)
    {
        _projects = projects;
        projects.CurrentChanged += (_, _) =>
        {
            var current = Json(projects.Current);
            foreach (var plugin in _currentListeners.Keys) plugin.Emit("projects.current", current?.DeepClone());
        };
        projects.ProjectsChanged += (_, _) =>
        {
            foreach (var plugin in _listListeners.Keys)
            {
                if (!plugin.Grants.Has("projects")) continue;
                plugin.Emit("projects.changed", AllJson());
            }
        };
    }

    private JsonArray AllJson()
    {
        var all = new JsonArray();
        foreach (var project in _projects.All)
        {
            var json = Json(project)!;
            if (project.Icon is { } icon) json["icon"] = icon;
            all.Add((JsonNode)json);
        }
        return all;
    }

    public static JsonObject? Json(PluginProjectInfo? project)
    {
        if (project is null) return null;
        var items = new JsonArray();
        if (project.Items is { } list)
        {
            foreach (var item in list)
            {
                items.Add((JsonNode)new JsonObject
                {
                    ["id"] = item.Id,
                    ["kind"] = item.Kind,
                    ["title"] = item.Title,
                    ["isActive"] = item.IsActive,
                    ["tabClosed"] = item.TabClosed,
                    ["agentId"] = item.AgentId,
                    ["activity"] = item.Activity,
                    ["parentItemId"] = item.ParentItemId,
                    ["collabIsolation"] = item.CollabIsolation,
                    ["workspaceId"] = item.WorkspaceId,
                    ["model"] = item.Model,
                    ["workingDirectory"] = item.WorkingDirectory,
                    ["workspaceBranch"] = item.WorkspaceBranch,
                    ["workspacePath"] = item.WorkspacePath,
                });
            }
        }
        var runConfigs = new JsonArray();
        if (project.RunConfigurations is { Count: > 0 } configs)
        {
            foreach (var cfg in configs)
            {
                runConfigs.Add((JsonNode)new JsonObject
                {
                    ["id"] = cfg.Id,
                    ["name"] = cfg.Name,
                    ["command"] = cfg.Command,
                    ["workingDirectory"] = cfg.WorkingDirectory,
                });
            }
        }
        return new JsonObject
        {
            ["id"] = project.Id,
            ["name"] = project.Name,
            ["path"] = project.Path,
            ["color"] = project.Color,
            ["deviceKey"] = project.DeviceKey,
            ["locationKind"] = project.LocationKind,
            ["sshHost"] = project.SshHost,
            ["remoteHost"] = project.RemoteHost,
            ["isHidden"] = project.IsHidden,
            ["groupId"] = project.GroupId,
            ["groupName"] = project.GroupName,
            ["groupColor"] = project.GroupColor,
            ["itemCount"] = items.Count,
            ["items"] = items,
            ["workspaces"] = new JsonArray((project.WorkspacePaths ?? []).Select(p => (JsonNode)JsonValue.Create(p)).ToArray()),
            ["runConfigurations"] = runConfigs,
        };
    }

    public void Register(PluginApiRouter router)
    {
        router.Sync("projects.current", _ => Json(_projects.Current)?.ToJsonString() ?? "");
        router.Request("projects.all", (call, _) =>
        {
            call.Plugin.Grants.Require("projects");
            return Task.FromResult(PluginReply.Of(AllJson()));
        });
        router.Request("projects.groups", (call, _) =>
        {
            call.Plugin.Grants.Require("projects");
            var groups = new JsonArray();
            foreach (var group in _projects.Groups)
            {
                groups.Add((JsonNode)new JsonObject
                {
                    ["id"] = group.Id,
                    ["name"] = group.Name,
                    ["color"] = group.Color,
                    ["mergeWorkspaces"] = group.MergeWorkspaces,
                    ["projectIds"] = new JsonArray(group.ProjectIds.Select(id => (JsonNode)JsonValue.Create(id)).ToArray()),
                });
            }
            return Task.FromResult(PluginReply.Of(groups));
        });
        router.Request("projects.items", (call, _) =>
        {
            call.Plugin.Grants.Require("projects");
            var projectId = call.String("projectId") ?? _projects.Current?.Id;
            var project = projectId is null ? null : _projects.All.FirstOrDefault(p => p.Id == projectId);
            var json = Json(project);
            return Task.FromResult(PluginReply.Of(json?["items"]?.DeepClone() ?? new JsonArray()));
        });
        router.Request("projects.select", async (call, ct) =>
        {
            call.Plugin.Grants.Require("projects");
            await _projects.SelectProjectAsync(call.RequiredString("projectId"), ct).ConfigureAwait(false);
            return PluginReply.Empty;
        });
        router.Request("projects.setHidden", (call, _) =>
        {
            call.Plugin.Grants.Require("projects");
            var hidden = call["hidden"] is JsonValue hv && hv.TryGetValue<bool>(out var h) ? h : true;
            _projects.SetProjectHidden(call.RequiredString("projectId"), hidden);
            return Task.FromResult(PluginReply.Empty);
        });
        router.Request("projects.activateItem", (call, _) =>
        {
            call.Plugin.Grants.Require("projects");
            _projects.ActivateItem(call.RequiredString("itemId"));
            return Task.FromResult(PluginReply.Empty);
        });
    }

    public void Subscribed(PluginHost plugin, PluginSubscription subscription)
    {
        if (subscription.Event == "projects.current") _currentListeners[plugin] = 0;
        else if (subscription.Event == "projects.changed") _listListeners[plugin] = 0;
    }

    public void Reset(PluginHost plugin)
    {
        _currentListeners.TryRemove(plugin, out _);
        _listListeners.TryRemove(plugin, out _);
    }
}

/// <summary>Live buffer snapshot of an open code editor, supplied by the desktop host for zero-round-trip diffing.</summary>
public sealed record PluginTextEditorBufferSnapshot(
    string Path,
    int Version,
    string Text,
    bool IsDirty,
    bool IsRemote,
    string? RemoteHostId = null,
    string? RemotePath = null);

/// <summary>Optional resolver providing remote host <see cref="IGitService"/> instances for remote editor diffing/staging.</summary>
public interface IRemoteGitServiceResolver
{
    IGitService? Resolve(string remoteHostId);
}

/// <summary>Read-only bridge allowing host modules (e.g. <see cref="GitModule"/>) to inspect an open editor buffer in C#.</summary>
public interface IPluginTextEditorBufferProvider
{
    PluginTextEditorBufferSnapshot? TryReadBuffer(string editorId);
}

/// <summary><c>octopus.git</c>: read-only state, object access, structured hunks, and change events of the repository (the <c>git</c> permission).</summary>
public sealed class GitModule(
    IGitService git,
    IPluginProjectContext projects,
    IPluginTextEditorBufferProvider? editorBuffers = null,
    IRemoteGitServiceResolver? remoteGitResolver = null) : IPluginApiModule
{
    private const int MaxCachedBaseEntries = 64;
    private const long MaxCachedBaseChars = 8 * 1024 * 1024;
    private const int MaxDiskBytes = 2 * 1024 * 1024;
    private const int MaxCachedRepoRoots = 256;
    private const long LocalNegativeRepoRootTtlMs = 10_000;
    private const long RemotePositiveRepoRootTtlMs = 300_000;
    private const long RemoteNegativeRepoRootTtlMs = 60_000;
    private const long RemoteBaseCacheBucketSeconds = 60;

    private readonly ConcurrentDictionary<string, JsonObject> _last = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<PluginHost, byte> _changeListeners = new();
    private readonly ConcurrentDictionary<string, CachedRepoRoot> _localRepoRootCache = new(PathComparer);
    private readonly ConcurrentDictionary<(string HostId, string RemoteDir), CachedRepoRoot> _remoteRepoRootCache = new();
    private readonly Lock _cacheLock = new();
    private readonly Dictionary<BaseCacheKey, BaseCacheEntry> _baseCache = [];
    private long _cacheTotalChars;
    private long _cacheTouchSeq;

    public void Register(PluginApiRouter router)
    {
        router.Sync("git.state", call =>
        {
            // A synchronous read must not run git: it answers from what the last status call learned.
            return call.Plugin.Grants.Has("git") && _last.TryGetValue(projects.Current?.Path ?? "", out var state) ? state.ToJsonString() : "";
        });
        router.Request("git.status", async (call, ct) =>
        {
            var root = await RootAsync(call, ct).ConfigureAwait(false);
            var status = await git.GetStatusAsync(root, ct).ConfigureAwait(false) ?? throw new PluginApiException("Io", "git status failed.");
            _last[projects.Current!.Path] = new JsonObject { ["root"] = root, ["branch"] = status.Branch };
            var changes = new JsonArray();
            foreach (var change in status.Changes)
            {
                changes.Add((JsonNode)new JsonObject { ["path"] = change.FullPath, ["status"] = change.Kind.ToString().ToLowerInvariant(), ["staged"] = change.IsStaged });
            }
            return PluginReply.Of(changes);
        });
        router.Request("git.branches", (call, _) =>
        {
            call.Plugin.Grants.Require("git");
            var ids = (call["projectIds"] as JsonArray ?? new JsonArray())
                .Select(value => value is JsonValue text && text.TryGetValue<string>(out var id) ? id : null)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.Ordinal)
                .Take(500);
            var branches = new JsonObject();
            foreach (var id in ids)
            {
                if (projects.All.FirstOrDefault(project => string.Equals(project.Id, id, StringComparison.Ordinal)) is not { } project)
                {
                    continue;
                }
                if (ReadHeadBranch(project.Path) is { } branch)
                {
                    branches[id!] = branch;
                }
            }
            return Task.FromResult(PluginReply.Of(branches));
        });
        router.Request("git.log", async (call, ct) =>
        {
            var root = await RootAsync(call, ct).ConfigureAwait(false);
            var limit = (int)Math.Clamp(call.Long("limit") ?? 50, 1, 500);
            var log = new JsonArray();
            foreach (var commit in await git.GetLogAsync(root, limit, ct).ConfigureAwait(false))
            {
                log.Add((JsonNode)new JsonObject { ["hash"] = commit.Hash, ["subject"] = commit.Subject, ["author"] = commit.Author, ["time"] = commit.Date.ToUnixTimeMilliseconds() });
            }
            return PluginReply.Of(log);
        });
        router.Request("git.diff", async (call, ct) =>
        {
            var root = await RootAsync(call, ct).ConfigureAwait(false);
            var diff = await git.GetFileDiffAsync(root, call.RequiredString("path"), call.Bool("staged"), null, ct).ConfigureAwait(false)
                ?? throw new PluginApiException("Io", "git diff failed.");
            if (diff.Kind != GitFileDiffKind.Text)
            {
                return PluginReply.OfText("");
            }
            // Unified diff text, the form plugins and agents understand.
            var text = new System.Text.StringBuilder();
            foreach (var line in diff.Lines)
            {
                text.Append(line.Kind switch
                {
                    GitDiffLineKind.Added => "+",
                    GitDiffLineKind.Removed => "-",
                    GitDiffLineKind.Context => " ",
                    GitDiffLineKind.Note => "\\ ",
                    _ => "",
                }).Append(line.Text).Append('\n');
            }
            return PluginReply.OfText(text.ToString());
        });
        router.Request("git.show", ShowObjectAsync);
        router.Request("git.diffHunks", DiffHunksAsync);
    }

    public void Subscribed(PluginHost plugin, PluginSubscription subscription)
    {
        if (subscription.Event == "git.changed")
        {
            _changeListeners[plugin] = 0;
        }
    }

    public void Reset(PluginHost plugin) => _changeListeners.TryRemove(plugin, out _);

    /// <summary>Clears cached base blobs for <paramref name="repositoryRoot"/> (or all repositories when null).</summary>
    public void InvalidateBaseCache(string? repositoryRoot = null)
    {
        if (repositoryRoot is null)
        {
            _localRepoRootCache.Clear();
            _remoteRepoRootCache.Clear();
            lock (_cacheLock)
            {
                _baseCache.Clear();
                _cacheTotalChars = 0;
            }
            return;
        }

        var normalized = PackagePath.RealPath(repositoryRoot);
        foreach (var pair in _localRepoRootCache)
        {
            if (pair.Value.RepoRoot is null || string.Equals(pair.Value.RepoRoot, normalized, PathComparison))
            {
                _localRepoRootCache.TryRemove(pair.Key, out _);
            }
        }
        foreach (var pair in _remoteRepoRootCache)
        {
            if (pair.Value.RepoRoot is null
                || string.Equals(pair.Value.RepoRoot, repositoryRoot, StringComparison.Ordinal)
                || string.Equals(pair.Value.RepoRoot, normalized, PathComparison))
            {
                _remoteRepoRootCache.TryRemove(pair.Key, out _);
            }
        }

        lock (_cacheLock)
        {
            var toRemove = _baseCache.Keys
                .Where(k => string.Equals(k.RepoRoot, normalized, PathComparison)
                    || string.Equals(k.RepoRoot, repositoryRoot, StringComparison.Ordinal))
                .ToList();
            foreach (var key in toRemove)
            {
                if (_baseCache.Remove(key, out var removed))
                {
                    _cacheTotalChars = Math.Max(0, _cacheTotalChars - (removed.Result.Text?.Length ?? 0));
                }
            }
        }
    }

    /// <summary>Notifies subscribed plugins (coalesced per repository root) that repository state changed.</summary>
    public void NotifyChanged(string repositoryRoot, string? projectId, string? branch, string reason, IReadOnlyList<string>? paths = null)
    {
        if (string.IsNullOrWhiteSpace(repositoryRoot)) return;
        InvalidateBaseCache(repositoryRoot);
        var root = PackagePath.RealPath(repositoryRoot);
        if (branch is not null)
        {
            _last[root] = new JsonObject { ["root"] = root, ["branch"] = branch };
        }
        if (_changeListeners.IsEmpty) return;

        var pathArray = new JsonArray();
        if (paths is not null)
        {
            foreach (var path in paths.Take(64))
            {
                pathArray.Add((JsonNode?)JsonValue.Create(path));
            }
        }
        var payload = new JsonObject
        {
            ["root"] = root,
            ["projectId"] = projectId,
            ["branch"] = branch ?? ReadHeadBranch(root),
            ["reason"] = reason,
            ["paths"] = pathArray,
        };
        foreach (var plugin in _changeListeners.Keys)
        {
            if (!plugin.Grants.Has("git")) continue;
            plugin.EmitCoalesced("git.changed", payload.DeepClone(), coalesceScope: root);
        }
    }

    private async Task<PluginReply> ShowObjectAsync(PluginCall call, CancellationToken ct)
    {
        call.Plugin.Grants.Require("git");
        var gitRef = call.RequiredString("ref");
        var rawPath = call.RequiredString("path");
        var maxBytes = (int)Math.Clamp(call.Long("maxBytes") ?? MaxDiskBytes, 1024, MaxDiskBytes);

        var (repoRoot, relativePath, _) = await ResolveRepoPathAsync(rawPath, ct).ConfigureAwait(false);
        var result = await ReadBaseObjectCachedAsync(repoRoot, gitRef, relativePath, maxBytes, ct).ConfigureAwait(false);
        return result.Status switch
        {
            GitObjectReadStatus.Found => PluginReply.OfText(result.Text ?? ""),
            GitObjectReadStatus.NotFound => PluginReply.Of((JsonNode?)null),
            GitObjectReadStatus.Binary => throw new PluginApiException("Binary", "Git object is binary."),
            GitObjectReadStatus.TooLarge => throw new PluginApiException("TooLarge", "Git object exceeds maxBytes."),
            _ => throw PluginApiException.Invalid("Invalid git ref or path."),
        };
    }

    private async Task<PluginReply> DiffHunksAsync(PluginCall call, CancellationToken ct)
    {
        call.Plugin.Grants.Require("git");
        var rawPath = call.RequiredString("path");
        var rawBase = call.String("base")?.Trim();
        var baseRef = string.Equals(rawBase, "INDEX", StringComparison.OrdinalIgnoreCase) ? "INDEX" : "HEAD";
        var editorId = call.String("editorId")?.Trim();
        var includeRemoved = call.Bool("includeRemovedLines");

        if (!string.IsNullOrEmpty(editorId)
            && editorBuffers?.TryReadBuffer(editorId) is { IsRemote: true, RemoteHostId: { Length: > 0 } hostId, RemotePath: { Length: > 0 } remotePath } remoteBuffer
            && remoteGitResolver?.Resolve(hostId) is { } remoteGit)
        {
            var remoteDir = ParentDirectoryOfRemotePath(remotePath);
            if (string.IsNullOrWhiteSpace(remoteDir))
            {
                return PluginReply.Of(BuildHunksJson(tracked: false, isBinary: false, version: remoteBuffer.Version, hunks: []));
            }
            var remoteRepoRoot = await ResolveRemoteRepositoryRootAsync(hostId, remoteGit, remoteDir, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(remoteRepoRoot))
            {
                return PluginReply.Of(BuildHunksJson(tracked: false, isBinary: false, version: remoteBuffer.Version, hunks: []));
            }
            var remoteRel = ComputeRelativeRemotePath(remoteRepoRoot, remotePath);
            if (remoteRel is null)
            {
                return PluginReply.Of(BuildHunksJson(tracked: false, isBinary: false, version: remoteBuffer.Version, hunks: []));
            }
            var remoteBaseObj = await ReadRemoteBaseObjectCachedAsync(hostId, remoteGit, remoteRepoRoot, baseRef, remoteRel, MaxDiskBytes, ct).ConfigureAwait(false);
            if (remoteBaseObj.Status == GitObjectReadStatus.Binary)
            {
                return PluginReply.Of(BuildHunksJson(tracked: true, isBinary: true, version: remoteBuffer.Version, hunks: []));
            }
            if (remoteBaseObj.Status == GitObjectReadStatus.TooLarge)
            {
                return PluginReply.Of(BuildHunksJson(tracked: true, isBinary: false, version: remoteBuffer.Version, hunks: [], truncated: true));
            }
            var remoteTracked = remoteBaseObj.Status == GitObjectReadStatus.Found;
            var remoteBaseText = remoteTracked ? remoteBaseObj.Text ?? "" : null;
            var remoteHunks = GitLineDiff.ComputeHunks(remoteBaseText, remoteBuffer.Text, includeRemovedLines: includeRemoved);
            return PluginReply.Of(BuildHunksJson(remoteTracked, isBinary: false, remoteBuffer.Version, remoteHunks));
        }

        var (repoRoot, relativePath, fullPath) = await ResolveRepoPathAsync(rawPath, ct).ConfigureAwait(false);
        var baseObj = await ReadBaseObjectCachedAsync(repoRoot, baseRef, relativePath, MaxDiskBytes, ct).ConfigureAwait(false);
        if (baseObj.Status == GitObjectReadStatus.Binary)
        {
            return PluginReply.Of(BuildHunksJson(tracked: true, isBinary: true, version: null, hunks: []));
        }
        if (baseObj.Status == GitObjectReadStatus.TooLarge)
        {
            return PluginReply.Of(BuildHunksJson(tracked: true, isBinary: false, version: null, hunks: [], truncated: true));
        }
        if (baseObj.Status == GitObjectReadStatus.InvalidSpec)
        {
            throw PluginApiException.Invalid("Invalid git base or path.");
        }

        var tracked = baseObj.Status == GitObjectReadStatus.Found;
        var baseText = tracked ? baseObj.Text ?? "" : null;

        string currentText;
        int? version = null;
        if (!string.IsNullOrEmpty(editorId) && editorBuffers?.TryReadBuffer(editorId) is { } buffer && !buffer.IsRemote)
        {
            var normalizedBufferPath = NormalizeComparePath(buffer.Path);
            var normalizedTargetPath = NormalizeComparePath(fullPath);
            if (string.Equals(normalizedBufferPath, normalizedTargetPath, PathComparison))
            {
                currentText = buffer.Text;
                version = buffer.Version;
            }
            else
            {
                var disk = await ReadCurrentDiskTextAsync(fullPath, ct).ConfigureAwait(false);
                if (disk.IsBinary) return PluginReply.Of(BuildHunksJson(tracked, isBinary: true, version: null, hunks: []));
                if (disk.TooLarge) return PluginReply.Of(BuildHunksJson(tracked, isBinary: false, version: null, hunks: [], truncated: true));
                currentText = disk.Text;
            }
        }
        else
        {
            var disk = await ReadCurrentDiskTextAsync(fullPath, ct).ConfigureAwait(false);
            if (disk.IsBinary) return PluginReply.Of(BuildHunksJson(tracked, isBinary: true, version: null, hunks: []));
            if (disk.TooLarge) return PluginReply.Of(BuildHunksJson(tracked, isBinary: false, version: null, hunks: [], truncated: true));
            currentText = disk.Text;
        }

        var hunks = GitLineDiff.ComputeHunks(baseText, currentText, includeRemovedLines: includeRemoved);
        return PluginReply.Of(BuildHunksJson(tracked, isBinary: false, version, hunks));
    }

    private static JsonObject BuildHunksJson(
        bool tracked,
        bool isBinary,
        int? version,
        IReadOnlyList<GitLineHunk> hunks,
        bool truncated = false)
    {
        var array = new JsonArray();
        foreach (var hunk in hunks)
        {
            var item = new JsonObject
            {
                ["kind"] = hunk.Kind switch
                {
                    GitLineHunkKind.Added => "added",
                    GitLineHunkKind.Modified => "modified",
                    _ => "deleted",
                },
                ["startLine"] = hunk.StartLine,
                ["endLine"] = hunk.EndLine,
                ["oldStartLine"] = hunk.OldStartLine,
                ["oldEndLine"] = hunk.OldEndLine,
            };
            if (hunk.RemovedLines is { Count: > 0 } removed)
            {
                var lines = new JsonArray();
                foreach (var line in removed)
                {
                    lines.Add((JsonNode?)JsonValue.Create(line));
                }
                item["removedLines"] = lines;
            }
            array.Add((JsonNode)item);
        }

        var result = new JsonObject
        {
            ["tracked"] = tracked,
            ["isBinary"] = isBinary,
            ["hunks"] = array,
        };
        if (version is { } v) result["version"] = v;
        if (truncated) result["truncated"] = true;
        return result;
    }

    private async Task<GitObjectReadResult> ReadBaseObjectCachedAsync(
        string repoRoot,
        string gitRef,
        string relativePath,
        int maxBytes,
        CancellationToken ct)
    {
        var normalizedRoot = PackagePath.RealPath(repoRoot);
        var isCacheableRef = string.Equals(gitRef, "HEAD", StringComparison.OrdinalIgnoreCase)
            || string.Equals(gitRef, "INDEX", StringComparison.OrdinalIgnoreCase);
        var cacheKey = new BaseCacheKey("local", normalizedRoot, relativePath, gitRef.ToUpperInvariant());
        var stamp = isCacheableRef ? ReadGitBaseStamp(normalizedRoot, cacheKey.GitRef) : null;

        if (stamp is not null)
        {
            lock (_cacheLock)
            {
                if (_baseCache.TryGetValue(cacheKey, out var cached)
                    && string.Equals(cached.Stamp, stamp, StringComparison.Ordinal)
                    && cached.MaxBytes >= maxBytes)
                {
                    cached.LastTouch = Interlocked.Increment(ref _cacheTouchSeq);
                    return cached.Result;
                }
            }
        }

        var fresh = await git.ReadObjectTextAsync(normalizedRoot, gitRef, relativePath, maxBytes, ct).ConfigureAwait(false);
        if (stamp is not null && fresh.Status is GitObjectReadStatus.Found or GitObjectReadStatus.NotFound or GitObjectReadStatus.Binary)
        {
            StoreBaseCache(cacheKey, new BaseCacheEntry(stamp, maxBytes, fresh, Interlocked.Increment(ref _cacheTouchSeq)));
        }
        return fresh;
    }

    private void StoreBaseCache(BaseCacheKey key, BaseCacheEntry entry)
    {
        var entryChars = entry.Result.Text?.Length ?? 0;
        if (entryChars > MaxCachedBaseChars / 2) return;

        lock (_cacheLock)
        {
            if (_baseCache.TryGetValue(key, out var existing))
            {
                _cacheTotalChars = Math.Max(0, _cacheTotalChars - (existing.Result.Text?.Length ?? 0));
            }
            _baseCache[key] = entry;
            _cacheTotalChars += entryChars;

            while (_baseCache.Count > MaxCachedBaseEntries || _cacheTotalChars > MaxCachedBaseChars)
            {
                BaseCacheKey? oldestKey = null;
                var oldestTouch = long.MaxValue;
                foreach (var pair in _baseCache)
                {
                    if (pair.Value.LastTouch < oldestTouch)
                    {
                        oldestTouch = pair.Value.LastTouch;
                        oldestKey = pair.Key;
                    }
                }
                if (oldestKey is null) break;
                if (_baseCache.Remove(oldestKey, out var evicted))
                {
                    _cacheTotalChars = Math.Max(0, _cacheTotalChars - (evicted.Result.Text?.Length ?? 0));
                }
            }
        }
    }

    private async Task<(string RepoRoot, string RelativePath, string FullPath)> ResolveRepoPathAsync(string rawPath, CancellationToken ct)
    {
        var trimmed = rawPath.Trim();
        if (trimmed.Length == 0) throw PluginApiException.Invalid("Path is required.");

        if (Path.IsPathRooted(trimmed))
        {
            var fullPath = PackagePath.RealPath(trimmed);
            // Match against current project and its worktrees first, then any known local project (supports merged workspaces).
            var candidateRoots = new List<string>();
            void AddProjectCandidates(PluginProjectInfo project)
            {
                if (!string.Equals(project.LocationKind, "local", StringComparison.OrdinalIgnoreCase)) return;
                if (!candidateRoots.Contains(project.Path, PathComparer)) candidateRoots.Add(project.Path);
                if (project.WorkspacePaths is null) return;
                foreach (var wsPath in project.WorkspacePaths)
                {
                    if (!string.IsNullOrWhiteSpace(wsPath) && !candidateRoots.Contains(wsPath, PathComparer))
                    {
                        candidateRoots.Add(wsPath);
                    }
                }
            }
            if (projects.Current is { } current) AddProjectCandidates(current);
            foreach (var proj in projects.All) AddProjectCandidates(proj);

            foreach (var projectPath in candidateRoots)
            {
                var fullRoot = ResolveLocalRepositoryRoot(projectPath);
                if (fullRoot is null) continue;
                if (PackagePath.IsInside(fullRoot, fullPath))
                {
                    var rel = Path.GetRelativePath(fullRoot, fullPath).Replace('\\', '/');
                    return (fullRoot, rel, fullPath);
                }
            }
            throw new PluginApiException("NotFound", "Path is outside any tracked git repository.");
        }

        var root = await RootAsync(ct).ConfigureAwait(false);
        var fullRepoRoot = PackagePath.RealPath(root);
        var combined = PackagePath.RealPath(Path.Combine(fullRepoRoot, trimmed.Replace('/', Path.DirectorySeparatorChar)));
        if (!PackagePath.IsInside(fullRepoRoot, combined))
        {
            throw PluginApiException.Invalid("Path escapes the repository root.");
        }
        var relative = Path.GetRelativePath(fullRepoRoot, combined).Replace('\\', '/');
        return (fullRepoRoot, relative, combined);
    }

    private static async Task<(string Text, bool IsBinary, bool TooLarge)> ReadCurrentDiskTextAsync(string fullPath, CancellationToken ct)
    {
        try
        {
            var info = new FileInfo(fullPath);
            if (!info.Exists) return ("", false, false);
            if (info.Length > MaxDiskBytes) return ("", false, true);
            var bytes = await File.ReadAllBytesAsync(fullPath, ct).ConfigureAwait(false);
            if (Array.IndexOf(bytes, (byte)0, 0, Math.Min(bytes.Length, 8192)) >= 0) return ("", true, false);
            var offset = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
            return (System.Text.Encoding.UTF8.GetString(bytes, offset, bytes.Length - offset), false, false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return ("", false, false);
        }
    }

    private static StringComparison PathComparison =>
        OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    private static StringComparer PathComparer =>
        OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    private static string NormalizeComparePath(string path) =>
        Path.TrimEndingDirectorySeparator(PackagePath.RealPath(path));

    /// <summary>Computes a zero-subprocess filesystem stamp for HEAD or INDEX to validate cached base blobs.</summary>
    internal static string? ReadGitBaseStamp(string repoRoot, string baseRef)
    {
        try
        {
            var gitDir = ResolveGitDirectory(repoRoot);
            if (gitDir is null) return null;

            if (string.Equals(baseRef, "INDEX", StringComparison.OrdinalIgnoreCase))
            {
                var indexPath = Path.Combine(gitDir, "index");
                if (!File.Exists(indexPath)) return "index:missing";
                var info = new FileInfo(indexPath);
                return $"index:{info.LastWriteTimeUtc.Ticks}:{info.Length}";
            }

            var headPath = Path.Combine(gitDir, "HEAD");
            if (!File.Exists(headPath)) return null;
            var headText = File.ReadAllText(headPath).Trim();
            if (!headText.StartsWith("ref:", StringComparison.Ordinal))
            {
                return $"detached:{headText}";
            }

            var refRel = headText[4..].Trim().Replace('/', Path.DirectorySeparatorChar);
            var commonDir = ResolveCommonGitDirectory(gitDir);
            var refPath = Path.Combine(commonDir, refRel);
            var packedRefsPath = Path.Combine(commonDir, "packed-refs");
            var refStamp = File.Exists(refPath) ? File.ReadAllText(refPath).Trim() : "missing";
            var packedStamp = File.Exists(packedRefsPath) ? new FileInfo(packedRefsPath).LastWriteTimeUtc.Ticks.ToString() : "0";
            return $"head:{headText}:{refStamp}:{packedStamp}";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Finds the enclosing git worktree root by walking up for <c>.git</c> without spawning git.</summary>
    internal static string? FindLocalRepositoryRoot(string startPath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(startPath)) return null;
            var probePath = File.Exists(startPath) ? Path.GetDirectoryName(startPath) : startPath;
            if (string.IsNullOrWhiteSpace(probePath)) return null;
            for (var directory = new DirectoryInfo(probePath); directory is not null; directory = directory.Parent)
            {
                var dotGit = Path.Combine(directory.FullName, ".git");
                if (Directory.Exists(dotGit) || File.Exists(dotGit))
                {
                    return PackagePath.RealPath(directory.FullName);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
        }
        return null;
    }

    private string? ResolveLocalRepositoryRoot(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var key = NormalizeComparePath(path);
        var now = Environment.TickCount64;
        if (_localRepoRootCache.TryGetValue(key, out var cached))
        {
            if (cached.RepoRoot is not null || (now - cached.CachedAtTickMs) < LocalNegativeRepoRootTtlMs)
            {
                return cached.RepoRoot;
            }
        }

        var found = FindLocalRepositoryRoot(path);
        if (_localRepoRootCache.Count >= MaxCachedRepoRoots)
        {
            _localRepoRootCache.Clear();
        }
        _localRepoRootCache[key] = new CachedRepoRoot(found, now);
        return found;
    }

    private async Task<string?> ResolveRemoteRepositoryRootAsync(string hostId, IGitService remoteGit, string remoteDir, CancellationToken ct)
    {
        var key = (hostId, remoteDir);
        var now = Environment.TickCount64;
        if (_remoteRepoRootCache.TryGetValue(key, out var cached))
        {
            var ttl = cached.RepoRoot is not null ? RemotePositiveRepoRootTtlMs : RemoteNegativeRepoRootTtlMs;
            if ((now - cached.CachedAtTickMs) < ttl)
            {
                return cached.RepoRoot;
            }
        }

        var found = await remoteGit.FindRepositoryRootAsync(remoteDir, ct).ConfigureAwait(false);
        if (_remoteRepoRootCache.Count >= MaxCachedRepoRoots)
        {
            _remoteRepoRootCache.Clear();
        }
        _remoteRepoRootCache[key] = new CachedRepoRoot(found, Environment.TickCount64);
        return found;
    }

    internal static string? ResolveGitDirectory(string startPath)
    {
        for (var directory = new DirectoryInfo(startPath); directory is not null; directory = directory.Parent)
        {
            var dotGit = Path.Combine(directory.FullName, ".git");
            if (Directory.Exists(dotGit))
            {
                return dotGit;
            }
            if (File.Exists(dotGit))
            {
                const string prefix = "gitdir:";
                foreach (var line in File.ReadLines(dotGit))
                {
                    if (!line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                    var target = line[prefix.Length..].Trim();
                    if (target.Length > 0) return Path.GetFullPath(Path.Combine(directory.FullName, target));
                    break;
                }
            }
        }
        return null;
    }

    private static string ResolveCommonGitDirectory(string gitDir)
    {
        var commondirFile = Path.Combine(gitDir, "commondir");
        if (File.Exists(commondirFile))
        {
            var rel = File.ReadAllText(commondirFile).Trim();
            if (rel.Length > 0) return Path.GetFullPath(Path.Combine(gitDir, rel));
        }
        return gitDir;
    }

    /// <summary>Reads <c>.git/HEAD</c> (including a worktree's gitdir file) without spawning git.</summary>
    internal static string? ReadHeadBranch(string projectPath)
    {
        try
        {
            var gitDirectory = ResolveGitDirectory(projectPath);
            if (gitDirectory is null) return null;
            var head = Path.Combine(gitDirectory, "HEAD");
            if (!File.Exists(head)) return null;
            var text = File.ReadAllText(head).Trim();
            const string refPrefix = "ref: refs/heads/";
            if (text.StartsWith(refPrefix, StringComparison.Ordinal)) return text[refPrefix.Length..];
            // Detached HEAD: show the short commit hash instead of a branch name.
            return text.Length >= 7 ? text[..7] : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
        }
        return null;
    }

    private async Task<string> RootAsync(PluginCall call, CancellationToken ct)
    {
        call.Plugin.Grants.Require("git");
        return await RootAsync(ct).ConfigureAwait(false);
    }

    private async Task<string> RootAsync(CancellationToken ct)
    {
        var project = projects.Current ?? throw new PluginApiException("NotFound", "There is no current project.");
        if (string.Equals(project.LocationKind, "local", StringComparison.OrdinalIgnoreCase)
            && ResolveLocalRepositoryRoot(project.Path) is { } localRoot)
        {
            return localRoot;
        }
        return await git.FindRepositoryRootAsync(project.Path, ct).ConfigureAwait(false)
            ?? throw new PluginApiException("NotFound", "The current project is not in a git repository.");
    }

    private async Task<GitObjectReadResult> ReadRemoteBaseObjectCachedAsync(
        string hostId,
        IGitService remoteGit,
        string repoRoot,
        string gitRef,
        string relativePath,
        int maxBytes,
        CancellationToken ct)
    {
        var cacheKey = new BaseCacheKey(hostId, repoRoot, relativePath, gitRef.ToUpperInvariant());
        var bucketStamp = (DateTimeOffset.UtcNow.ToUnixTimeSeconds() / RemoteBaseCacheBucketSeconds)
            .ToString(System.Globalization.CultureInfo.InvariantCulture);
        lock (_cacheLock)
        {
            if (_baseCache.TryGetValue(cacheKey, out var cached)
                && string.Equals(cached.Stamp, bucketStamp, StringComparison.Ordinal)
                && cached.MaxBytes >= maxBytes)
            {
                cached.LastTouch = Interlocked.Increment(ref _cacheTouchSeq);
                return cached.Result;
            }
        }
        var fresh = await remoteGit.ReadObjectTextAsync(repoRoot, gitRef, relativePath, maxBytes, ct).ConfigureAwait(false);
        if (fresh.Status is GitObjectReadStatus.Found or GitObjectReadStatus.NotFound or GitObjectReadStatus.Binary)
        {
            StoreBaseCache(cacheKey, new BaseCacheEntry(bucketStamp, maxBytes, fresh, Interlocked.Increment(ref _cacheTouchSeq)));
        }
        return fresh;
    }

    private static string? ParentDirectoryOfRemotePath(string path)
    {
        var norm = path.Replace('\\', '/').TrimEnd('/');
        var slash = norm.LastIndexOf('/');
        return slash > 0 ? norm[..slash] : slash == 0 ? "/" : null;
    }

    private static string? ComputeRelativeRemotePath(string repoRoot, string filePath)
    {
        var normRoot = repoRoot.Replace('\\', '/').TrimEnd('/');
        var normPath = filePath.Replace('\\', '/');
        var comparison = normRoot.Length > 1 && normRoot[1] == ':'
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (!normPath.StartsWith(normRoot + "/", comparison) || normPath.Length <= normRoot.Length + 1)
        {
            return null;
        }
        return normPath[(normRoot.Length + 1)..];
    }

    private readonly record struct CachedRepoRoot(string? RepoRoot, long CachedAtTickMs);

    private sealed record BaseCacheKey(string HostKey, string RepoRoot, string RelativePath, string GitRef);

    private sealed class BaseCacheEntry(string stamp, int maxBytes, GitObjectReadResult result, long lastTouch)
    {
        public string Stamp { get; } = stamp;
        public int MaxBytes { get; } = maxBytes;
        public GitObjectReadResult Result { get; } = result;
        public long LastTouch { get; set; } = lastTouch;
    }
}

/// <summary>
/// <c>agents.list</c>: which agents Octopus knows and which are installed on the local computer or a target remote
/// device/project (no profiles, no environment variables).
/// </summary>
public sealed class AgentsListModule(
    IAgentCatalog catalog,
    IAgentScanner scanner,
    IPluginProjectContext? projects = null,
    IPluginDeviceContext? devices = null,
    IPluginRemoteAgentCatalog? remoteAgents = null) : IPluginApiModule
{
    public void Register(PluginApiRouter router)
    {
        router.Request("agents.list", ListAgentsAsync);
    }

    private async Task<PluginReply> ListAgentsAsync(PluginCall call, CancellationToken ct)
    {
        var (kind, target) = ResolveTarget(call);
        return kind switch
        {
            ProjectLocationKind.Local => PluginReply.Of(BuildLocalList()),
            ProjectLocationKind.Remote when !string.IsNullOrWhiteSpace(target) =>
                PluginReply.Of(await BuildRemoteListAsync(target, call.Bool("refresh"), ct).ConfigureAwait(false)),
            ProjectLocationKind.Ssh =>
                throw PluginApiException.Unsupported("Listing installed agents on SSH devices"),
            _ => throw PluginApiException.Invalid("Unsupported target device."),
        };
    }

    private (ProjectLocationKind Kind, string? Target) ResolveTarget(PluginCall call)
    {
        var rawDevice = call.String("device")?.Trim();
        var rawProjectId = call.String("projectId")?.Trim();

        if (!string.IsNullOrEmpty(rawProjectId))
        {
            var project = FindAccessibleProject(call, rawProjectId)
                ?? throw new PluginApiException("NotFound", $"Project \"{rawProjectId}\" was not found.");
            var projectKey = ResolveProjectDeviceKey(project);
            if (!string.IsNullOrEmpty(rawDevice))
            {
                var explicitTarget = ParseDeviceSelector(rawDevice);
                var explicitKey = ToCanonicalKey(explicitTarget.Kind, explicitTarget.Target);
                if (!string.Equals(explicitKey, projectKey, StringComparison.Ordinal))
                {
                    throw PluginApiException.Invalid($"\"device\" (\"{rawDevice}\") does not match project \"{rawProjectId}\" (\"{projectKey}\").");
                }
            }
            return DeviceKeys.Parse(projectKey);
        }

        if (!string.IsNullOrEmpty(rawDevice))
        {
            return ParseDeviceSelector(rawDevice);
        }

        return (ProjectLocationKind.Local, null);
    }

    private PluginProjectInfo? FindAccessibleProject(PluginCall call, string projectId)
    {
        if (projects is null) return null;
        if (projects.Current is { } current && string.Equals(current.Id, projectId, StringComparison.Ordinal))
        {
            return current;
        }
        call.Plugin.Grants.Require("projects");
        return projects.All.FirstOrDefault(p => string.Equals(p.Id, projectId, StringComparison.Ordinal));
    }

    private static string ResolveProjectDeviceKey(PluginProjectInfo project)
    {
        if (!string.IsNullOrWhiteSpace(project.RemoteHost))
        {
            return DeviceKeys.Remote(project.RemoteHost);
        }
        if (!string.IsNullOrWhiteSpace(project.SshHost))
        {
            return DeviceKeys.Ssh(project.SshHost);
        }
        return DeviceKeys.Normalize(project.DeviceKey);
    }

    private (ProjectLocationKind Kind, string? Target) ParseDeviceSelector(string rawDevice)
    {
        if (rawDevice.Equals(DeviceKeys.Local, StringComparison.OrdinalIgnoreCase))
        {
            return (ProjectLocationKind.Local, null);
        }
        if (rawDevice.StartsWith(DeviceKeys.RemotePrefix, StringComparison.Ordinal))
        {
            var hostId = rawDevice[DeviceKeys.RemotePrefix.Length..].Trim();
            if (hostId.Length == 0) throw PluginApiException.Invalid("\"device\" must include a remote host id after \"remote:\".");
            return (ProjectLocationKind.Remote, hostId);
        }
        if (rawDevice.StartsWith(DeviceKeys.SshPrefix, StringComparison.Ordinal))
        {
            var alias = rawDevice[DeviceKeys.SshPrefix.Length..].Trim();
            if (alias.Length == 0) throw PluginApiException.Invalid("\"device\" must include an SSH host alias after \"ssh:\".");
            return (ProjectLocationKind.Ssh, alias);
        }
        if (devices is not null)
        {
            var matched = devices.All.FirstOrDefault(d =>
                string.Equals(d.Target, rawDevice, StringComparison.Ordinal)
                || string.Equals(d.Key, rawDevice, StringComparison.Ordinal));
            if (matched is not null)
            {
                return DeviceKeys.Parse(matched.Key);
            }
        }
        // Bare paired host id (for example projects.current.remoteHost or devices.current.target).
        return (ProjectLocationKind.Remote, rawDevice);
    }

    private static string ToCanonicalKey(ProjectLocationKind kind, string? target) => kind switch
    {
        ProjectLocationKind.Remote when !string.IsNullOrWhiteSpace(target) => DeviceKeys.Remote(target),
        ProjectLocationKind.Ssh when !string.IsNullOrWhiteSpace(target) => DeviceKeys.Ssh(target),
        _ => DeviceKeys.Local,
    };

    private JsonArray BuildLocalList()
    {
        var list = new JsonArray();
        foreach (var definition in catalog.Definitions)
        {
            var installed = scanner.Find(definition.Id);
            list.Add((JsonNode)new JsonObject
            {
                ["id"] = definition.Id,
                ["name"] = definition.Name,
                ["installed"] = installed is not null,
                ["version"] = installed?.Version,
                ["device"] = DeviceKeys.Local,
                ["supportsAcp"] = definition.SupportsAcp,
                ["supportsPluginTools"] = true,
            });
        }
        return list;
    }

    private async Task<JsonArray> BuildRemoteListAsync(string hostId, bool refresh, CancellationToken ct)
    {
        if (remoteAgents is null)
        {
            throw new PluginApiException("Unavailable", "Remote agent discovery is not available.");
        }

        IReadOnlyList<PluginRemoteAgentInfo> agents;
        try
        {
            agents = await remoteAgents.ListAgentsAsync(hostId, refresh, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw new PluginApiException("Cancelled", "The agent list request was cancelled.");
        }
        catch (KeyNotFoundException e)
        {
            throw new PluginApiException("NotFound", e.Message);
        }
        catch (NotSupportedException e)
        {
            throw PluginApiException.Unsupported(e.Message);
        }
        catch (Exception e) when (e is InvalidOperationException or IOException)
        {
            throw new PluginApiException("Unavailable", e.Message);
        }

        var deviceKey = DeviceKeys.Remote(hostId);
        var list = new JsonArray();
        foreach (var agent in agents)
        {
            list.Add((JsonNode)new JsonObject
            {
                ["id"] = agent.Id,
                ["name"] = agent.Name,
                ["installed"] = agent.Installed,
                ["version"] = agent.Version,
                ["device"] = deviceKey,
                ["supportsAcp"] = agent.SupportsAcp,
                ["defaultSurface"] = agent.DefaultSurface,
                ["supportsPluginTools"] = agent.SupportsPluginTools,
            });
        }
        return list;
    }
}
