using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.Core.Plugins;
using Octopus.Core.Projects;
using Octopus.Plugins;
using Octopus.Plugins.Runtime;
using Octopus.Plugins.Runtime.Modules;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests.Plugins;

public sealed class PluginProjectsApiTests
{
    [AvaloniaFact, FreshApp]
    public async Task GroupsAndAppearanceFollowTheDesktopStoreAndNotifyPlugins()
    {
        var projects = AppHost.Get<IProjectService>();
        var local = projects.AddProject("/tmp/local", "API");
        var ungrouped = projects.AddProject("/tmp/ungrouped", "API tools", activate: false);
        var ssh = projects.AddProject("/srv/ssh-worker", "SSH Worker", sshHost: "prod", activate: false);
        var synced = projects.SyncRemoteHost(
            "host",
            [new RemoteProjectSnapshot("remote-id", "/srv/worker", "Worker", "#654321", "pixel:t-rex", null, null, "rg-1")],
            [new RemoteProjectGroupSnapshot("rg-1", "Host group", "#0EA5E9", false)]);
        var remote = synced.ProjectsByRemoteId["remote-id"];
        var remoteGroup = Assert.Single(projects.Groups, g => g.RemoteHost == "host" && g.RemoteId == "rg-1");
        var group = projects.AddGroup("Cross-device", [local.Id, ssh.Id]);
        var empty = projects.AddGroup("Empty");
        projects.SetGroupColor(empty.Id, null);
        projects.SetProjectAppearance(local.Id, "#123456", "BookOpen", "private-thumbnail.png");
        projects.SetProjectAppearance(ungrouped.Id, null, "data:image/png;base64,AAAA", null);
        projects.SetCurrent(local.Id);
        var localWorkspace = projects.AddWorkspace(local, new ProjectWorkspace { Branch = "feat/api", Path = "/tmp/local-api-wt" });
        var localWorkspaceItem = new ProjectItem { Kind = ProjectItemKind.Agent, Title = "API session", WorkspaceId = localWorkspace.Id };
        projects.AddItem(local, localWorkspaceItem, activate: false);

        const string allowed = "test.projects-allowed";
        const string denied = "test.projects-denied";
        Install(allowed, true);
        Install(denied, false);
        var manager = AppHost.Get<PluginManager>();
        var ct = TestContext.Current.CancellationToken;
        await manager.StartAsync();

        async Task<JsonObject> Read(string plugin = allowed) =>
            (await manager.ExecuteCommandAsync($"{plugin}.read", cancellationToken: ct))!.AsObject();

        var initial = await Read();
        Assert.Equal(PluginApi.CurrentEngineVersion.ToString(), initial["engine"]!.GetValue<string>());
        Assert.Equal(local.Id, initial["current"]!["id"]!.GetValue<string>());
        Assert.False(initial["current"]!.AsObject().ContainsKey("icon"));
        var all = initial["projects"]!.AsArray();
        var localInfo = Find(all, local.Id);
        Assert.Equal("#123456", localInfo["color"]!.GetValue<string>());
        Assert.Equal("lucide:BookOpen", localInfo["icon"]!.GetValue<string>());
        Assert.False(localInfo.ContainsKey("image"));
        Assert.DoesNotContain("private-thumbnail.png", localInfo.ToJsonString(), StringComparison.Ordinal);
        var localItemJson = Assert.Single(localInfo["items"]!.AsArray(), item => item!["id"]!.GetValue<string>() == localWorkspaceItem.Id)!.AsObject();
        Assert.Equal(localWorkspace.Path, localItemJson["workingDirectory"]!.GetValue<string>());
        Assert.Equal("feat/api", localItemJson["workspaceBranch"]!.GetValue<string>());
        Assert.Equal(localWorkspace.Path, localItemJson["workspacePath"]!.GetValue<string>());
        var remoteInfo = Find(all, remote.Id);
        Assert.Equal("remote", remoteInfo["locationKind"]!.GetValue<string>());
        Assert.Equal("#654321", remoteInfo["color"]!.GetValue<string>());
        Assert.Equal("pixel:t-rex", remoteInfo["icon"]!.GetValue<string>());
        Assert.False(Find(all, ungrouped.Id).ContainsKey("icon"));

        var groups = initial["groups"]!.AsArray();
        Assert.Equal([remoteGroup.Id, group.Id, empty.Id], groups.Select(g => g!["id"]!.GetValue<string>()));
        Assert.Equal("Host group", groups[0]!["name"]!.GetValue<string>());
        Assert.Equal([remote.Id], Members(groups[0]!));
        Assert.Equal("Cross-device", groups[1]!["name"]!.GetValue<string>());
        Assert.Equal(group.Color, groups[1]!["color"]!.GetValue<string>());
        Assert.False(groups[1]!["mergeWorkspaces"]!.GetValue<bool>());
        Assert.Equal([local.Id, ssh.Id], Members(groups[1]!));
        Assert.Null(groups[2]!["color"]);
        Assert.Empty(Members(groups[2]!));
        Assert.Empty(initial["events"]!.AsArray());

        projects.SetExpandedGroup(group.Id);
        Assert.Empty((await Read())["events"]!.AsArray());
        projects.RenameGroup(group.Id, "Renamed");
        projects.SetGroupColor(group.Id, "#112233");
        projects.SetGroupMergeWorkspaces(group.Id, true);
        projects.MoveGroup(empty.Id, group.Id, after: false);
        projects.MoveProject(ssh.Id, local.Id, after: false);
        projects.MoveProjectToGroup(ungrouped.Id, group.Id);
        projects.SetProjectAppearance(local.Id, "#223344", null, "replacement.png");

        var updated = await Read();
        var updatedGroups = updated["groups"]!.AsArray();
        Assert.Equal([remoteGroup.Id, empty.Id, group.Id], updatedGroups.Select(g => g!["id"]!.GetValue<string>()));
        var changed = updatedGroups[2]!;
        Assert.Equal("Renamed", changed["name"]!.GetValue<string>());
        Assert.Equal("#112233", changed["color"]!.GetValue<string>());
        Assert.True(changed["mergeWorkspaces"]!.GetValue<bool>());
        Assert.Equal([ssh.Id, local.Id, ungrouped.Id], Members(changed));
        var events = updated["events"]!.AsArray();
        Assert.Equal(7, events.Count);
        var changedProject = Find(events[^1]!.AsArray(), local.Id);
        Assert.Equal("#223344", changedProject["color"]!.GetValue<string>());
        Assert.False(changedProject.ContainsKey("icon"));

        projects.RemoveProject(ungrouped.Id);
        var afterProjectRemoval = await Read();
        Assert.Equal([ssh.Id, local.Id], Members(afterProjectRemoval["groups"]![2]!));
        Assert.Single(afterProjectRemoval["events"]!.AsArray());

        projects.RemoveGroup(group.Id);
        var added = projects.AddGroup("Added after startup", [local.Id]);
        var afterRemoval = await Read();
        var finalGroups = afterRemoval["groups"]!.AsArray();
        Assert.Equal([remoteGroup.Id, empty.Id, added.Id], finalGroups.Select(g => g!["id"]!.GetValue<string>()));
        Assert.Equal([local.Id], Members(finalGroups[2]!));
        Assert.Equal(2, afterRemoval["events"]!.AsArray().Count);
        Assert.Equal(3, afterRemoval["projects"]!.AsArray().Count);

        var blocked = await Read(denied);
        Assert.Equal("PermissionDenied", blocked["groups"]!.GetValue<string>());
        Assert.Equal("PermissionDenied", blocked["projects"]!.GetValue<string>());
        Assert.Equal(local.Id, blocked["current"]!["id"]!.GetValue<string>());
        Assert.False(blocked["current"]!.AsObject().ContainsKey("icon"));
        Assert.Empty(blocked["events"]!.AsArray());
    }

    [AvaloniaFact, FreshApp]
    public void ProjectItemsExposeEffectiveWorkingDirectoryAndBoundWorkspace()
    {
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject("/tmp/workdir-project", "Workdir");
        var workspacePath = Path.Combine(Path.GetDirectoryName(project.Path)!, "workdir-project-wt");
        var workspace = projects.AddWorkspace(project, new ProjectWorkspace { Branch = "feat/session-flow", Path = workspacePath });
        var customDirectory = Path.Combine(project.Path, "sub");
        var defaultItem = new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "project root" };
        var customItem = new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "sub dir", WorkingDirectory = customDirectory };
        var relativeItem = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "relative", WorkingDirectory = "nested" };
        var workspaceItem = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "workspace", WorkspaceId = workspace.Id };
        var closedItem = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "codex",
            Title = "closed workspace",
            WorkspaceId = workspace.Id,
            TabClosed = true,
        };
        foreach (var item in new[] { defaultItem, customItem, relativeItem, workspaceItem, closedItem })
        {
            projects.AddItem(project, item, activate: false);
        }

        var info = Assert.Single(AppHost.Get<IPluginProjectContext>().All, p => p.Id == project.Id);
        var items = info.Items!.ToDictionary(i => i.Id);
        Assert.Equal(project.Path, items[defaultItem.Id].WorkingDirectory);
        Assert.Null(items[defaultItem.Id].WorkspaceBranch);
        Assert.Null(items[defaultItem.Id].WorkspacePath);
        Assert.Equal(customDirectory, items[customItem.Id].WorkingDirectory);
        Assert.Equal(Path.GetFullPath(Path.Combine(project.Path, "nested")), items[relativeItem.Id].WorkingDirectory);
        Assert.Equal(workspace.Path, items[workspaceItem.Id].WorkingDirectory);
        Assert.Equal("feat/session-flow", items[workspaceItem.Id].WorkspaceBranch);
        Assert.Equal(workspace.Path, items[workspaceItem.Id].WorkspacePath);
        Assert.True(items[closedItem.Id].TabClosed);
        Assert.Equal(workspace.Path, items[closedItem.Id].WorkingDirectory);
        Assert.Equal("feat/session-flow", items[closedItem.Id].WorkspaceBranch);
        Assert.Equal(workspace.Path, items[closedItem.Id].WorkspacePath);

        var json = ProjectsModule.Json(info)!;
        var jsonItems = json["items"]!.AsArray().ToDictionary(i => i!["id"]!.GetValue<string>(), i => i!.AsObject());
        var defaultJson = jsonItems[defaultItem.Id];
        Assert.Equal(project.Path, defaultJson["workingDirectory"]!.GetValue<string>());
        Assert.Null(defaultJson["workspaceBranch"]);
        Assert.Null(defaultJson["workspacePath"]);
        var workspaceJson = jsonItems[workspaceItem.Id];
        Assert.Equal(workspace.Path, workspaceJson["workingDirectory"]!.GetValue<string>());
        Assert.Equal("feat/session-flow", workspaceJson["workspaceBranch"]!.GetValue<string>());
        Assert.Equal(workspace.Path, workspaceJson["workspacePath"]!.GetValue<string>());
        Assert.True(jsonItems[closedItem.Id]["tabClosed"]!.GetValue<bool>());
        Assert.Equal(workspace.Path, jsonItems[closedItem.Id]["workingDirectory"]!.GetValue<string>());
    }

    private static JsonObject Find(JsonArray projects, string id) =>
        projects.Single(p => p!["id"]!.GetValue<string>() == id)!.AsObject();

    private static IEnumerable<string> Members(JsonNode group) =>
        group["projectIds"]!.AsArray().Select(id => id!.GetValue<string>());

    private static void Install(string id, bool grantProjects)
    {
        var directory = AppHost.Get<PluginPaths>().PackageDirectoryOf(id);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "plugin.json"), $$"""
            {
              "schema": 1,
              "id": "{{id}}",
              "name": "{{id}}",
              "version": "1.0.0",
              "engines": { "api": 0, "engine": ">=2.1.0" },
              "main": "main.js",
              "activation": ["onStartup"],
              "permissions": { "projects": { "access": "read", "optional": true } },
              "contributes": { "commands": [{ "id": "{{id}}.read", "title": "Read projects" }] }
            }
            """);
        File.WriteAllText(Path.Combine(directory, "main.js"), $$"""
            import { commands, env, projects } from 'octopus';

            export function activate(ctx) {
              const events = [];
              const read = async fn => {
                try { return await fn(); } catch (e) { return e.code; }
              };
              ctx.subscriptions.push(projects.onDidChangeProjects(value => events.push(value)));
              ctx.subscriptions.push(commands.register('{{id}}.read', async () => ({
                engine: env.engineVersion,
                current: projects.current,
                projects: await read(projects.all),
                groups: await read(projects.groups),
                events: events.splice(0),
              })));
            }
            """);
        AppHost.Get<IPluginStateStore>().Update(d => d.Plugins[id] = new PluginRecord
        {
            Enabled = true,
            Source = PluginSource.File,
            Version = "1.0.0",
            Grants = grantProjects ? new Dictionary<string, string> { ["projects"] = "read" } : [],
        });
    }
}
