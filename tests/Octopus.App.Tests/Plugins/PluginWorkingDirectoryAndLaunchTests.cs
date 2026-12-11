using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.App.Composition;
using Octopus.App.Plugins;
using Octopus.App.Services;
using Octopus.App.Shell;
using Octopus.Core.Agents;
using Octopus.Core.Plugins;
using Octopus.Core.Projects;
using Octopus.Plugins;
using Octopus.Plugins.Runtime;
using Octopus.Plugins.Runtime.Modules;
using Octopus.Storage;
using TKCode.Arc;
using Xunit;

namespace Octopus.App.Tests.Plugins;

/// <summary>
/// Security and behavior tests for <see cref="PluginWorkingDirectoryPolicy"/>,
/// <c>agents.launch</c> / <c>agents.launchOnSurface</c> <c>workingDirectory</c>, and
/// <see cref="ProcessModule.WorkingDirectoryCheck"/> wiring.
/// </summary>
public sealed class PluginWorkingDirectoryAndLaunchTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("octopus-plugin-wd-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private (string ProjectDir, string OutsideDir) CreateFixtureDirs()
    {
        var projectDir = Path.Combine(_root, "repo");
        var outsideDir = Path.Combine(_root, "outside");
        Directory.CreateDirectory(projectDir);
        Directory.CreateDirectory(outsideDir);
        return (projectDir, outsideDir);
    }

    private static string Canonical(string path)
    {
        Assert.True(PluginWorkingDirectoryPolicy.TryResolveRealPath(path, out var resolved));
        return resolved;
    }

    private static async Task<(PluginManager Manager, PluginHost Host)> InstallLaunchPluginAsync(
        string id,
        string jsBody)
    {
        var paths = AppHost.Get<PluginPaths>();
        var directory = paths.PackageDirectoryOf(id);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "plugin.json"), $$"""
            { "schema": 1, "id": "{{id}}", "name": "{{id}}", "version": "1.0.0", "engines": { "api": 0 }, "main": "main.js", "activation": ["onStartup"],
              "permissions": { "agents": { "launch": true } } }
            """);
        File.WriteAllText(Path.Combine(directory, "main.js"), $$"""
            import { agents } from 'octopus';
            export async function activate() {
            {{jsBody}}
            }
            """);
        AppHost.Get<IPluginStateStore>().Update(d => d.Plugins[id] = new PluginRecord
        {
            Enabled = true,
            Source = PluginSource.File,
            Version = "1.0.0",
            Grants = new Dictionary<string, string> { ["agents.launch"] = "granted" },
        });
        var manager = AppHost.Get<PluginManager>();
        await manager.StartAsync();
        var host = manager.Find(id) ?? throw new InvalidOperationException($"The plugin {id} did not start.");
        return (manager, host);
    }

    private static string LogText(PluginHost host) => string.Join('\n', host.Log.Select(e => e.Text));

    [Fact]
    public void ResolveAgentLaunchWorkingDirectory_AllowsProjectRootSubdirAndSiblingWorktrees()
    {
        var (projectDir, _) = CreateFixtureDirs();
        var subdir = Path.Combine(projectDir, "packages", "web");
        var worktreesRoot = Path.Combine(_root, "repo-worktrees");
        var worktreeBranch = Path.Combine(worktreesRoot, "feat-239");
        Directory.CreateDirectory(subdir);
        Directory.CreateDirectory(worktreeBranch);

        var project = new Project { Id = "p1", Name = "repo", Path = projectDir };

        Assert.Null(PluginWorkingDirectoryPolicy.ResolveAgentLaunchWorkingDirectory(project, null));
        Assert.Null(PluginWorkingDirectoryPolicy.ResolveAgentLaunchWorkingDirectory(project, "   "));
        Assert.Equal(Canonical(projectDir), PluginWorkingDirectoryPolicy.ResolveAgentLaunchWorkingDirectory(project, projectDir));
        Assert.Equal(Canonical(subdir), PluginWorkingDirectoryPolicy.ResolveAgentLaunchWorkingDirectory(project, subdir));
        Assert.Equal(Canonical(worktreesRoot), PluginWorkingDirectoryPolicy.ResolveAgentLaunchWorkingDirectory(project, worktreesRoot));
        Assert.Equal(Canonical(worktreeBranch), PluginWorkingDirectoryPolicy.ResolveAgentLaunchWorkingDirectory(project, worktreeBranch));
    }

    [Fact]
    public void ResolveAgentLaunchWorkingDirectory_RejectsAncestorSymlinkEscapeInsideProject()
    {
        var (projectDir, outsideDir) = CreateFixtureDirs();
        var outsideSub = Path.Combine(outsideDir, "secret-sub");
        Directory.CreateDirectory(outsideSub);

        // <project>/escape-link -> <outside>, then request <project>/escape-link/secret-sub.
        // Leaf-only ResolveLinkTarget misses the symlinked intermediate parent folder; full ancestor resolution must reject it.
        var linkPath = Path.Combine(projectDir, "escape-link");
        Directory.CreateSymbolicLink(linkPath, outsideDir);

        var project = new Project { Id = "p1", Name = "repo", Path = projectDir };
        var escapedCandidate = Path.Combine(linkPath, "secret-sub");

        var ex = Assert.Throws<PluginApiException>(() =>
            PluginWorkingDirectoryPolicy.ResolveAgentLaunchWorkingDirectory(project, escapedCandidate));
        Assert.Equal("InvalidArgument", ex.Code);
    }

    [Fact]
    public void ResolveAgentLaunchWorkingDirectory_RejectsSymlinkedSiblingWorktreesAndNestedEscape()
    {
        var (projectDir, outsideDir) = CreateFixtureDirs();
        var outsideSub = Path.Combine(outsideDir, "nested");
        Directory.CreateDirectory(outsideSub);

        // Case 1: <project>-worktrees itself is a symlink pointing outside.
        var symlinkedWorktrees = Path.Combine(_root, "repo-worktrees");
        Directory.CreateSymbolicLink(symlinkedWorktrees, outsideDir);

        var project = new Project { Id = "p1", Name = "repo", Path = projectDir };
        var exRoot = Assert.Throws<PluginApiException>(() =>
            PluginWorkingDirectoryPolicy.ResolveAgentLaunchWorkingDirectory(project, symlinkedWorktrees));
        Assert.Equal("InvalidArgument", exRoot.Code);

        var exChild = Assert.Throws<PluginApiException>(() =>
            PluginWorkingDirectoryPolicy.ResolveAgentLaunchWorkingDirectory(project, Path.Combine(symlinkedWorktrees, "nested")));
        Assert.Equal("InvalidArgument", exChild.Code);

        // Case 2: real <project>-worktrees with a symlinked ancestor inside a worktree.
        Directory.Delete(symlinkedWorktrees);
        var realWt = Path.Combine(symlinkedWorktrees, "wt1");
        Directory.CreateDirectory(realWt);
        var innerLink = Path.Combine(realWt, "link");
        Directory.CreateSymbolicLink(innerLink, outsideDir);

        var exNested = Assert.Throws<PluginApiException>(() =>
            PluginWorkingDirectoryPolicy.ResolveAgentLaunchWorkingDirectory(project, Path.Combine(innerLink, "nested")));
        Assert.Equal("InvalidArgument", exNested.Code);
    }

    [Fact]
    public void ResolveAgentLaunchWorkingDirectory_RejectsRelativeSymlinkEscapeAndSymlinkLoop()
    {
        var (projectDir, outsideDir) = CreateFixtureDirs();
        var outsideSub = Path.Combine(outsideDir, "sub");
        Directory.CreateDirectory(outsideSub);

        var nestedDir = Path.Combine(projectDir, "a", "b");
        Directory.CreateDirectory(nestedDir);
        var relLink = Path.Combine(nestedDir, "rel-escape");
        Directory.CreateSymbolicLink(relLink, Path.Combine("..", "..", "..", "outside"));

        var loopA = Path.Combine(projectDir, "loop-a");
        var loopB = Path.Combine(projectDir, "loop-b");
        Directory.CreateSymbolicLink(loopA, loopB);
        Directory.CreateSymbolicLink(loopB, loopA);

        var project = new Project { Id = "p1", Name = "repo", Path = projectDir };

        var exRel = Assert.Throws<PluginApiException>(() =>
            PluginWorkingDirectoryPolicy.ResolveAgentLaunchWorkingDirectory(project, Path.Combine(relLink, "sub")));
        Assert.Equal("InvalidArgument", exRel.Code);

        var exLoop = Assert.Throws<PluginApiException>(() =>
            PluginWorkingDirectoryPolicy.ResolveAgentLaunchWorkingDirectory(project, Path.Combine(loopA, "sub")));
        Assert.Equal("InvalidArgument", exLoop.Code);
    }

    [Fact]
    public void ResolveAgentLaunchWorkingDirectory_RejectsPrefixCollisionAndRelativeInput()
    {
        var (projectDir, _) = CreateFixtureDirs();
        var prefixEvil = Path.Combine(_root, "repo-evil");
        var worktreesPrefixEvil = Path.Combine(_root, "repo-worktrees-evil");
        Directory.CreateDirectory(prefixEvil);
        Directory.CreateDirectory(worktreesPrefixEvil);

        var project = new Project { Id = "p1", Name = "repo", Path = projectDir };

        Assert.Equal("InvalidArgument", Assert.Throws<PluginApiException>(() =>
            PluginWorkingDirectoryPolicy.ResolveAgentLaunchWorkingDirectory(project, prefixEvil)).Code);
        Assert.Equal("InvalidArgument", Assert.Throws<PluginApiException>(() =>
            PluginWorkingDirectoryPolicy.ResolveAgentLaunchWorkingDirectory(project, worktreesPrefixEvil)).Code);
        Assert.Equal("InvalidArgument", Assert.Throws<PluginApiException>(() =>
            PluginWorkingDirectoryPolicy.ResolveAgentLaunchWorkingDirectory(project, "relative/sub")).Code);
    }

    [Fact]
    public void ResolveAgentLaunchWorkingDirectory_RejectsRemoteAndSshProjects()
    {
        var (projectDir, _) = CreateFixtureDirs();
        var remoteProject = new Project { Id = "r1", Name = "remote", Path = projectDir, RemoteHost = "peer-1" };
        var sshProject = new Project { Id = "s1", Name = "ssh", Path = projectDir, SshHost = "prod" };

        Assert.Equal("InvalidArgument", Assert.Throws<PluginApiException>(() =>
            PluginWorkingDirectoryPolicy.ResolveAgentLaunchWorkingDirectory(remoteProject, projectDir)).Code);
        Assert.Equal("InvalidArgument", Assert.Throws<PluginApiException>(() =>
            PluginWorkingDirectoryPolicy.ResolveAgentLaunchWorkingDirectory(sshProject, projectDir)).Code);
    }

    [Fact]
    public void ResolveAgentLaunchWorkingDirectory_ThrowsNotFoundWhenMissingInsideAllowedRoots()
    {
        var (projectDir, _) = CreateFixtureDirs();
        var project = new Project { Id = "p1", Name = "repo", Path = projectDir };

        var missingInProject = Path.Combine(projectDir, "does-not-exist");
        var missingInWorktrees = Path.Combine(_root, "repo-worktrees", "missing-wt");

        Assert.Equal("NotFound", Assert.Throws<PluginApiException>(() =>
            PluginWorkingDirectoryPolicy.ResolveAgentLaunchWorkingDirectory(project, missingInProject)).Code);
        Assert.Equal("NotFound", Assert.Throws<PluginApiException>(() =>
            PluginWorkingDirectoryPolicy.ResolveAgentLaunchWorkingDirectory(project, missingInWorktrees)).Code);
    }

    [Fact]
    public void ResolveAgentLaunchWorkingDirectory_HandlesFilesystemRootProjectSafely()
    {
        var fsRoot = Path.GetPathRoot(_root)!;
        Assert.Null(Path.GetDirectoryName(fsRoot));

        var rootProject = new Project { Id = "root", Name = "root", Path = fsRoot };
        var existingUnderRoot = PluginWorkingDirectoryPolicy.ResolveAgentLaunchWorkingDirectory(rootProject, _root);
        Assert.Equal(Canonical(_root), existingUnderRoot);

        var missingUnderRoot = Path.Combine(_root, "nonexistent-root-child");
        var ex = Assert.Throws<PluginApiException>(() =>
            PluginWorkingDirectoryPolicy.ResolveAgentLaunchWorkingDirectory(rootProject, missingUnderRoot));
        Assert.Equal("NotFound", ex.Code);
    }

    [Fact]
    public void IsWithinLocalProject_AllowsSubdirectory_RejectsAncestorSymlinkWorktreesAndRemoteProjects()
    {
        var (projectDir, outsideDir) = CreateFixtureDirs();
        var subDir = Path.Combine(projectDir, "src");
        var outsideSub = Path.Combine(outsideDir, "sub");
        var worktreeDir = Path.Combine(_root, "repo-worktrees", "wt1");
        Directory.CreateDirectory(subDir);
        Directory.CreateDirectory(outsideSub);
        Directory.CreateDirectory(worktreeDir);

        var escapeLink = Path.Combine(projectDir, "link");
        Directory.CreateSymbolicLink(escapeLink, outsideDir);

        var localInfo = new PluginProjectInfo("p1", "repo", projectDir, null, "local", "local");
        var remoteInfo = new PluginProjectInfo("r1", "repo", projectDir, null, "remote:peer-1", "remote", RemoteHost: "peer-1");
        var sshInfo = new PluginProjectInfo("s1", "repo", projectDir, null, "ssh:prod", "ssh", SshHost: "prod");

        Assert.True(PluginWorkingDirectoryPolicy.IsWithinLocalProject(localInfo, projectDir));
        Assert.True(PluginWorkingDirectoryPolicy.IsWithinLocalProject(localInfo, subDir));
        Assert.False(PluginWorkingDirectoryPolicy.IsWithinLocalProject(localInfo, Path.Combine(escapeLink, "sub")));
        Assert.False(PluginWorkingDirectoryPolicy.IsWithinLocalProject(localInfo, worktreeDir));
        Assert.False(PluginWorkingDirectoryPolicy.IsWithinLocalProject(localInfo, outsideDir));
        Assert.False(PluginWorkingDirectoryPolicy.IsWithinLocalProject(remoteInfo, subDir));
        Assert.False(PluginWorkingDirectoryPolicy.IsWithinLocalProject(sshInfo, subDir));
        Assert.False(PluginWorkingDirectoryPolicy.IsWithinLocalProject((PluginProjectInfo?)null, subDir));
    }

    [Fact]
    public void IsWithinLocalProjectOrWorktrees_AllowsProjectAndSiblingWorktrees_RejectsOutsideAndRemote()
    {
        var (projectDir, outsideDir) = CreateFixtureDirs();
        var subDir = Path.Combine(projectDir, "src");
        var worktreesRoot = Path.Combine(_root, "repo-worktrees");
        var worktreeDir = Path.Combine(worktreesRoot, "_integration");
        var prefixEvil = Path.Combine(_root, "repo-worktrees-evil");
        Directory.CreateDirectory(subDir);
        Directory.CreateDirectory(worktreeDir);
        Directory.CreateDirectory(prefixEvil);

        var localInfo = new PluginProjectInfo("p1", "repo", projectDir, null, "local", "local");
        var remoteInfo = new PluginProjectInfo("r1", "repo", projectDir, null, "remote:peer-1", "remote", RemoteHost: "peer-1");
        var sshInfo = new PluginProjectInfo("s1", "repo", projectDir, null, "ssh:prod", "ssh", SshHost: "prod");

        var escapeInWorktree = Path.Combine(worktreeDir, "escape");
        Directory.CreateSymbolicLink(escapeInWorktree, outsideDir);

        var symlinkedProjectDir = Path.Combine(_root, "repo-symlinked");
        Directory.CreateDirectory(symlinkedProjectDir);
        var symlinkedWorktreesRoot = Path.Combine(_root, "repo-symlinked-worktrees");
        Directory.CreateSymbolicLink(symlinkedWorktreesRoot, outsideDir);
        var symlinkedProjectInfo = new PluginProjectInfo("p2", "repo-symlinked", symlinkedProjectDir, null, "local", "local");

        Assert.True(PluginWorkingDirectoryPolicy.IsWithinLocalProjectOrWorktrees(localInfo, projectDir));
        Assert.True(PluginWorkingDirectoryPolicy.IsWithinLocalProjectOrWorktrees(localInfo, subDir));
        Assert.True(PluginWorkingDirectoryPolicy.IsWithinLocalProjectOrWorktrees(localInfo, worktreesRoot));
        Assert.True(PluginWorkingDirectoryPolicy.IsWithinLocalProjectOrWorktrees(localInfo, worktreeDir));
        Assert.False(PluginWorkingDirectoryPolicy.IsWithinLocalProjectOrWorktrees(localInfo, escapeInWorktree));
        Assert.False(PluginWorkingDirectoryPolicy.IsWithinLocalProjectOrWorktrees(symlinkedProjectInfo, symlinkedWorktreesRoot));
        Assert.False(PluginWorkingDirectoryPolicy.IsWithinLocalProjectOrWorktrees(localInfo, outsideDir));
        Assert.False(PluginWorkingDirectoryPolicy.IsWithinLocalProjectOrWorktrees(localInfo, prefixEvil));
        Assert.False(PluginWorkingDirectoryPolicy.IsWithinLocalProjectOrWorktrees(remoteInfo, worktreeDir));
        Assert.False(PluginWorkingDirectoryPolicy.IsWithinLocalProjectOrWorktrees(sshInfo, worktreeDir));
        Assert.False(PluginWorkingDirectoryPolicy.IsWithinLocalProjectOrWorktrees((PluginProjectInfo?)null, worktreeDir));
        Assert.False(PluginWorkingDirectoryPolicy.IsWithinLocalProjectOrWorktrees(localInfo, "relative/worktree"));
    }

    [AvaloniaFact]
    public async Task AgentsLaunchAndLaunchOnSurface_AcceptValidWorkingDirectories_AndRejectEscapesAndMissing()
    {
        var (projectDir, outsideDir) = CreateFixtureDirs();
        var subDir = Path.Combine(projectDir, "sub");
        var worktreeDir = Path.Combine(_root, "repo-worktrees", "feat-1");
        var outsideSub = Path.Combine(outsideDir, "sub");
        Directory.CreateDirectory(subDir);
        Directory.CreateDirectory(worktreeDir);
        Directory.CreateDirectory(outsideSub);
        var link = Path.Combine(projectDir, "link");
        Directory.CreateSymbolicLink(link, outsideDir);

        var project = AppHost.Get<IProjectService>().AddProject(projectDir, "repo");
        var subJson = JsonSerializer.Serialize(subDir);
        var wtJson = JsonSerializer.Serialize(worktreeDir);
        var escapeJson = JsonSerializer.Serialize(Path.Combine(link, "sub"));
        var missingJson = JsonSerializer.Serialize(Path.Combine(projectDir, "missing-dir"));

        var body = $$"""
            const id1 = await agents.launch('claude', { workingDirectory: {{subJson}}, prompt: 'sub' });
            console.log('launch1:' + id1);
            const id2 = await agents.launchOnSurface('claude', { surface: 'gui', workingDirectory: {{wtJson}}, prompt: 'wt' });
            console.log('launch2:' + id2);
            try {
              await agents.launch('claude', { workingDirectory: {{escapeJson}} });
              console.log('escape-unexpected');
            } catch (e) {
              console.log('escape:' + e.code);
            }
            try {
              await agents.launchOnSurface('claude', { surface: 'gui', workingDirectory: {{missingJson}} });
              console.log('missing-unexpected');
            } catch (e) {
              console.log('missing:' + e.code);
            }
            """;

        var (_, host) = await InstallLaunchPluginAsync("test.launch.wd", body);

        Assert.Equal(2, project.Items.Count);
        Assert.Equal(Canonical(subDir), project.Items[0].WorkingDirectory);
        Assert.Equal(Canonical(worktreeDir), project.Items[1].WorkingDirectory);
        Assert.Equal(AgentSurface.Gui, project.Items[1].Surface);
        Assert.Contains("escape:InvalidArgument", LogText(host));
        Assert.Contains("missing:NotFound", LogText(host));
        Assert.DoesNotContain("escape-unexpected", LogText(host));
        Assert.DoesNotContain("missing-unexpected", LogText(host));
    }

    [AvaloniaFact]
    public async Task AgentsLaunch_WithWorkingDirectory_RejectsRemoteProject()
    {
        var (projectDir, _) = CreateFixtureDirs();
        var remoteProject = AppHost.Get<IProjectService>().AddRemoteProject("peer-1", "remote-p1", projectDir, "Remote");
        var dirJson = JsonSerializer.Serialize(projectDir);

        var body = $$"""
            try {
              await agents.launch('claude', { workingDirectory: {{dirJson}} });
              console.log('unexpected-remote-launch');
            } catch (e) {
              console.log('remote:' + e.code);
            }
            """;

        var (_, host) = await InstallLaunchPluginAsync("test.launch.wd.remote", body);

        Assert.Empty(remoteProject.Items);
        Assert.Contains("remote:InvalidArgument", LogText(host));
        Assert.DoesNotContain("unexpected-remote-launch", LogText(host));
    }

    [AvaloniaFact]
    public void ProcessModule_WorkingDirectoryCheck_WiredInDi_AllowsLocalProjectSubdirAndRejectsEscapeAndRemote()
    {
        var (projectDir, outsideDir) = CreateFixtureDirs();
        var subDir = Path.Combine(projectDir, "nested");
        var outsideSub = Path.Combine(outsideDir, "secret");
        var worktreeDir = Path.Combine(_root, "repo-worktrees", "_integration");
        var worktreesPrefixEvil = Path.Combine(_root, "repo-worktrees-evil");
        Directory.CreateDirectory(subDir);
        Directory.CreateDirectory(outsideSub);
        Directory.CreateDirectory(worktreeDir);
        Directory.CreateDirectory(worktreesPrefixEvil);
        var link = Path.Combine(projectDir, "escape");
        Directory.CreateSymbolicLink(link, outsideDir);

        var projects = AppHost.Get<IProjectService>();
        var processModule = AppHost.Get<ProcessModule>();
        Assert.NotNull(processModule.WorkingDirectoryCheck);

        // Local project active: root, subdir and the sibling worktrees root are allowed; escapes are rejected.
        var local = projects.AddProject(projectDir, "repo");
        Assert.True(processModule.WorkingDirectoryCheck!(null!, projectDir));
        Assert.True(processModule.WorkingDirectoryCheck!(null!, subDir));
        Assert.True(processModule.WorkingDirectoryCheck!(null!, worktreeDir));
        Assert.False(processModule.WorkingDirectoryCheck!(null!, Path.Combine(link, "secret")));
        Assert.False(processModule.WorkingDirectoryCheck!(null!, outsideDir));
        Assert.False(processModule.WorkingDirectoryCheck!(null!, worktreesPrefixEvil));

        // Switch to remote project: even a matching local path is rejected.
        var remote = projects.AddRemoteProject("peer-1", "remote-1", projectDir, "Remote");
        projects.SetCurrent(remote.Id);
        Assert.False(processModule.WorkingDirectoryCheck!(null!, projectDir));
        Assert.False(processModule.WorkingDirectoryCheck!(null!, subDir));
        Assert.False(processModule.WorkingDirectoryCheck!(null!, worktreeDir));

        // Switch back to local project: allowed again.
        projects.SetCurrent(local.Id);
        Assert.True(processModule.WorkingDirectoryCheck!(null!, subDir));
        Assert.True(processModule.WorkingDirectoryCheck!(null!, worktreeDir));
    }

    [AvaloniaFact]
    public async Task AppProjectContext_SelectProject_ReturnsAfterTheSwitch()
    {
        var firstDir = Path.Combine(_root, "first");
        var secondDir = Path.Combine(_root, "second");
        Directory.CreateDirectory(firstDir);
        Directory.CreateDirectory(secondDir);

        var projects = AppHost.Get<IProjectService>();
        var context = AppHost.Get<IPluginProjectContext>();
        var first = projects.AddProject(firstDir, "first");
        var second = projects.AddProject(secondDir, "second");
        projects.SetCurrent(first.Id);

        // Capture Current inside Task.Run right after returning so a fire-and-forget Post cannot accidentally pass
        // by running ahead of the Avalonia UI-thread await continuation.
        var afterAsync = await Task.Run(async () =>
        {
            await context.SelectProjectAsync(second.Id);
            return context.Current?.Id;
        });
        Assert.Equal(second.Id, afterAsync);

        var afterSync = await Task.Run(() =>
        {
            context.SelectProject(first.Id);
            return context.Current?.Id;
        });
        Assert.Equal(first.Id, afterSync);
    }

    [AvaloniaFact]
    public async Task PluginToast_NamespacesIdsClampsDurationTracksPersistentAndCleansUpOnReset()
    {
        // Unit assertions for duration clamping/sentinel and per-plugin ID namespacing.
        Assert.Equal(Timeout.InfiniteTimeSpan, WorkbenchModule.ResolveToastDuration(persistent: true, rawDurationMs: 1000));
        Assert.Null(WorkbenchModule.ResolveToastDuration(persistent: false, rawDurationMs: null));
        Assert.Null(WorkbenchModule.ResolveToastDuration(persistent: false, rawDurationMs: 0));
        Assert.Null(WorkbenchModule.ResolveToastDuration(persistent: false, rawDurationMs: -100));
        Assert.Null(WorkbenchModule.ResolveToastDuration(persistent: false, rawDurationMs: double.NaN));
        Assert.Null(WorkbenchModule.ResolveToastDuration(persistent: false, rawDurationMs: double.PositiveInfinity));
        Assert.Equal(TimeSpan.FromMilliseconds(500), WorkbenchModule.ResolveToastDuration(persistent: false, rawDurationMs: 50));
        Assert.Equal(TimeSpan.FromHours(24), WorkbenchModule.ResolveToastDuration(persistent: false, rawDurationMs: 1e15));
        Assert.Equal(TimeSpan.FromHours(24), WorkbenchModule.ResolveToastDuration(persistent: false, rawDurationMs: 1e30));
        Assert.Null(WorkbenchModule.ResolveToastId("acme.demo", null));
        Assert.Null(WorkbenchModule.ResolveToastId("acme.demo", "   "));
        Assert.Equal("plugin-toast:acme.demo:host-critical", WorkbenchModule.ResolveToastId("acme.demo", " host-critical "));

        var window = new MainWindow();
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            // Seed a host toast with a well-known ID; a zero-permission plugin using the same raw id must not overwrite it.
            Toast.Show(window, "Host Alert", ToastKind.Warning, "Host source", null!, Timeout.InfiniteTimeSpan, "host-critical");
            Frames.Pump();
            var stack = ToastHost.GetStack(window)!;
            Assert.Equal(1, stack.Count);

            var body = """
                ui.toast('Hijack Attempt', { id: 'host-critical', persistent: true });
                ui.toast('Overflow Safe', { durationMs: 1e15 });
                ui.toast('Zero Safe', { durationMs: 0 });
                ui.toast('Persistent 1', { id: 'p1', persistent: true });
                ui.toast('Persistent 2', { id: 'p2', persistent: true });
                ui.toast('Persistent 3', { id: 'p3', persistent: true });
                ui.toast('Persistent 4', { id: 'p4', persistent: true });
                """;
            var paths = AppHost.Get<PluginPaths>();
            var id = "test.toast.safety";
            var directory = paths.PackageDirectoryOf(id);
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "plugin.json"), $$"""
                { "schema": 1, "id": "{{id}}", "name": "Toast Safety", "version": "1.0.0", "engines": { "api": 0 }, "main": "main.js", "activation": ["onStartup"], "permissions": {} }
                """);
            File.WriteAllText(Path.Combine(directory, "main.js"), $$"""
                import { ui } from 'octopus';
                export async function activate() {
                {{body}}
                }
                """);
            AppHost.Get<IPluginStateStore>().Update(d => d.Plugins[id] = new PluginRecord
            {
                Enabled = true,
                Source = PluginSource.File,
                Version = "1.0.0",
            });
            var manager = AppHost.Get<PluginManager>();
            await manager.StartAsync();
            var host = manager.Find(id) ?? throw new InvalidOperationException("Toast plugin failed to start.");
            Frames.Pump();

            // 1 host toast (not overwritten) + 2 non-persistent plugin toasts + 3 capped persistent plugin toasts = 6 live toasts.
            Assert.Equal(6, stack.Count);
            Assert.Contains(stack.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "Host Alert");

            // Resetting the plugin dismisses its 3 tracked persistent toasts while leaving the host toast and non-persistent toasts intact.
            AppHost.Get<WorkbenchModule>().Reset(host);
            Frames.Pump();
            Assert.Equal(3, stack.Count);
            Assert.Contains(stack.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "Host Alert");
            // Updating the host toast in place keeps the count unchanged, proving "host-critical" was never dismissed.
            Toast.Show(window, "Host Alert Updated", ToastKind.Warning, "Host source", null!, Timeout.InfiniteTimeSpan, "host-critical");
            Frames.Pump();
            Assert.Equal(3, stack.Count);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task PluginNotification_MapsOptionsAndDismissesOnlyThePluginNamespacedToast()
    {
        Assert.Equal(Timeout.InfiniteTimeSpan, WorkbenchModule.ResolveNotificationDuration(0));
        Assert.Null(WorkbenchModule.ResolveNotificationDuration(null));
        Assert.Null(WorkbenchModule.ResolveNotificationDuration(-1));
        Assert.Null(WorkbenchModule.ResolveNotificationDuration(double.NaN));
        Assert.Equal(TimeSpan.FromMilliseconds(500), WorkbenchModule.ResolveNotificationDuration(50));
        Assert.Equal(TimeSpan.FromHours(24), WorkbenchModule.ResolveNotificationDuration(1e15));

        var window = new MainWindow();
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            Toast.Show(window, "Host Alert", ToastKind.Warning, "Host source", null!, Timeout.InfiniteTimeSpan, "host-critical");
            Frames.Pump();
            var stack = ToastHost.GetStack(window)!;
            Assert.Equal(1, stack.Count);

            var paths = AppHost.Get<PluginPaths>();
            var id = "test.notification.api";
            var directory = paths.PackageDirectoryOf(id);
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "plugin.json"), $$"""
                { "schema": 1, "id": "{{id}}", "name": "Notification API", "version": "1.0.0", "engines": { "api": 0 }, "main": "main.js",
                  "activation": ["onStartup"], "permissions": { "notifications": true },
                  "contributes": { "commands": [
                    { "id": "test.notification.api.dismiss", "title": "Dismiss" },
                    { "id": "test.notification.api.show", "title": "Show" }
                  ] } }
                """);
            File.WriteAllText(Path.Combine(directory, "main.js"), """
                import { commands, notifications } from 'octopus';
                export async function activate() {
                  const show = async () => notifications.show('Review Ready', '2 items need review', {
                    kind: 'warning',
                    id: 'host-critical',
                    duration: 0,
                    actions: [{ label: 'Open', onClick: () => true }],
                  });
                  commands.register('test.notification.api.dismiss', async () => {
                    await notifications.dismiss('host-critical');
                    return true;
                  });
                  commands.register('test.notification.api.show', async () => {
                    await show();
                    return true;
                  });
                  await show();
                }
                """);
            AppHost.Get<IPluginStateStore>().Update(d => d.Plugins[id] = new PluginRecord
            {
                Enabled = true,
                Source = PluginSource.File,
                Version = "1.0.0",
                Grants = new Dictionary<string, string> { ["notifications"] = "granted" },
            });
            var manager = AppHost.Get<PluginManager>();
            await manager.StartAsync();
            var host = manager.Find(id) ?? throw new InvalidOperationException("Notification plugin failed to start.");
            Frames.Pump();

            Assert.Equal(2, stack.Count);
            Assert.Contains(stack.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "Host Alert");
            Assert.Contains(stack.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "Review Ready");
            Assert.Contains(stack.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "Open");

            var dismissed = await manager.ExecuteCommandAsync(
                "test.notification.api.dismiss",
                cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(dismissed!.GetValue<bool>());
            Frames.Pump();

            Assert.Equal(1, stack.Count);
            Assert.Contains(stack.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "Host Alert");

            var shown = await manager.ExecuteCommandAsync(
                "test.notification.api.show",
                cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(shown!.GetValue<bool>());
            Frames.Pump();
            Assert.Equal(2, stack.Count);

            AppHost.Get<WorkbenchModule>().Reset(host);
            Frames.Pump();
            Assert.Equal(1, stack.Count);
            Assert.Contains(stack.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "Host Alert");
        }
        finally
        {
            window.Close();
        }
    }
}
