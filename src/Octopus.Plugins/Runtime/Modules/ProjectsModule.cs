using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Octopus.Agents;
using Octopus.Git;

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

/// <summary><c>octopus.git</c>: read-only state of the current project's repository (the <c>git</c> permission).</summary>
public sealed class GitModule(IGitService git, IPluginProjectContext projects) : IPluginApiModule
{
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
    }

    private readonly ConcurrentDictionary<string, JsonObject> _last = new(StringComparer.Ordinal);

    /// <summary>Reads <c>.git/HEAD</c> (including a worktree's gitdir file) without spawning git.</summary>
    internal static string? ReadHeadBranch(string projectPath)
    {
        try
        {
            for (var directory = new DirectoryInfo(projectPath); directory is not null; directory = directory.Parent)
            {
                var dotGit = Path.Combine(directory.FullName, ".git");
                string? gitDirectory = null;
                if (Directory.Exists(dotGit))
                {
                    gitDirectory = dotGit;
                }
                else if (File.Exists(dotGit))
                {
                    const string prefix = "gitdir:";
                    foreach (var line in File.ReadLines(dotGit))
                    {
                        if (!line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                        var target = line[prefix.Length..].Trim();
                        if (target.Length > 0) gitDirectory = Path.GetFullPath(Path.Combine(directory.FullName, target));
                        break;
                    }
                }

                if (gitDirectory is null) continue;
                var head = Path.Combine(gitDirectory, "HEAD");
                if (!File.Exists(head)) continue;
                var text = File.ReadAllText(head).Trim();
                const string refPrefix = "ref: refs/heads/";
                if (text.StartsWith(refPrefix, StringComparison.Ordinal)) return text[refPrefix.Length..];
                // Detached HEAD: show the short commit hash instead of a branch name.
                return text.Length >= 7 ? text[..7] : null;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
        }
        return null;
    }

    private async Task<string> RootAsync(PluginCall call, CancellationToken ct)
    {
        call.Plugin.Grants.Require("git");
        var project = projects.Current ?? throw new PluginApiException("NotFound", "There is no current project.");
        return await git.FindRepositoryRootAsync(project.Path, ct).ConfigureAwait(false)
            ?? throw new PluginApiException("NotFound", "The current project is not in a git repository.");
    }
}

/// <summary><c>agents.list</c>: which agents Octopus knows and which are installed (no profiles, no environment variables).</summary>
public sealed class AgentsListModule(IAgentCatalog catalog, IAgentScanner scanner) : IPluginApiModule
{
    public void Register(PluginApiRouter router)
    {
        router.Request("agents.list", (call, _) =>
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
                });
            }
            return Task.FromResult(PluginReply.Of(list));
        });
    }
}
