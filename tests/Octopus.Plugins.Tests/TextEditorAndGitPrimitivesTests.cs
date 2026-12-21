using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Octopus.Core.Plugins;
using Octopus.Git;
using Octopus.Plugins.Catalog;
using Octopus.Plugins.Manifests;
using Octopus.Plugins.Runtime;
using Octopus.Plugins.Runtime.Modules;
using Xunit;

namespace Octopus.Plugins.Tests;

public sealed class TextEditorAndGitPrimitivesTests : IDisposable
{
    private readonly TempAppPaths _app = new();
    private readonly string _repoDir = Directory.CreateTempSubdirectory("octopus-gitmod-").FullName;

    public void Dispose()
    {
        _app.Dispose();
        try { Directory.Delete(_repoDir, true); } catch (IOException) { }
    }

    [Fact]
    public void EngineVersion_And_HostCapabilities_Expose_Wave1_Primitives()
    {
        Assert.True(PluginApi.CurrentEngineVersion >= new SemanticVersion(2, 5, 0));
        Assert.Contains("textEditor.v1", EnvModule.HostCapabilities);
        Assert.Contains("textEditor.decorations", EnvModule.HostCapabilities);
        Assert.Contains("textEditor.gutter", EnvModule.HostCapabilities);
        Assert.Contains("textEditor.viewZones", EnvModule.HostCapabilities);
        Assert.Contains("git.show", EnvModule.HostCapabilities);
        Assert.Contains("git.diffHunks", EnvModule.HostCapabilities);
        Assert.Contains("git.events", EnvModule.HostCapabilities);
        Assert.Contains("git.stageHunkCommand", EnvModule.HostCapabilities);
        Assert.Contains("decorations.v1", EnvModule.HostCapabilities);
    }

    [Fact]
    public void ManifestReader_Parses_TextEditor_Permissions_And_Editor_Activations()
    {
        var manifest = """
            {
              "schema": 1,
              "id": "acme.git-gutter",
              "name": "Git Gutter",
              "version": "1.0.0",
              "engines": { "api": 0, "engine": ">=2.5.0" },
              "main": "main.js",
              "activation": ["onEditor", "onLanguage:csharp"],
              "permissions": {
                "git": "read",
                "textEditor": ["decorate", "read", "write"]
              }
            }
            """;
        var dir = Package.Write(Path.Combine(_app.Root, "acme.git-gutter"), manifest, ("main.js", "export function activate() {}"));
        var parsed = PluginManifestReader.ReadPackage(dir, PluginSource.File, requireDirectoryName: true);

        Assert.True(parsed.IsValid, string.Join("\n", parsed.Issues));
        Assert.Empty(parsed.Issues);
        Assert.Contains("onEditor", parsed.Manifest!.Activation);
        Assert.Contains("onLanguage:csharp", parsed.Manifest.Activation);

        var perms = parsed.Manifest.Permissions.Requests.ToDictionary(r => r.Key);
        Assert.Equal(PermissionRisk.Low, perms["textEditor.decorate"].Risk);
        Assert.Equal(PermissionRisk.Medium, perms["textEditor.read"].Risk);
        Assert.Equal(PermissionRisk.High, perms["textEditor.write"].Risk);
    }

    [Fact]
    public async Task GitModule_Show_DiffHunks_Cache_And_Coalesced_GitChanged_Work_EndToEnd()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(Path.Combine(_repoDir, ".git", "refs", "heads"));
        File.WriteAllText(Path.Combine(_repoDir, ".git", "HEAD"), "ref: refs/heads/main\n");
        File.WriteAllText(Path.Combine(_repoDir, ".git", "refs", "heads", "main"), "1111111111111111111111111111111111111111\n");
        var filePath = Path.Combine(_repoDir, "Program.cs");
        File.WriteAllText(filePath, "a\nb\nc\n");

        var builtinRoot = Path.Combine(_app.Root, "builtins");
        var manifest = Package.Manifest(
            "acme.git-test",
            """
            "main": "main.js",
            "builtin": true,
            "activation": ["onEditor"],
            "permissions": { "git": "read" }
            """);
        Package.Write(Path.Combine(builtinRoot, "acme.git-test"), manifest, ("main.js", "export function activate() {}"));

        var fakeGit = new CountingFakeGitService(_repoDir, "a\nb\nc\n");
        var projectContext = new SingleProjectContext(new PluginProjectInfo("p1", "Demo", _repoDir, null));
        var bufferProvider = new SingleBufferProvider(new PluginTextEditorBufferSnapshot(filePath, Version: 7, Text: "a\nb-edited\nc\nd-added\n", IsDirty: true, IsRemote: false));
        var gitModule = new GitModule(fakeGit, projectContext, bufferProvider);

        var paths = new PluginPaths(_app);
        var state = new MemoryPluginState();
        var catalog = new PluginCatalog(paths, state, PluginHostInfo.Current(new SemanticVersion(1, 0, 0)), new PluginCatalogOptions { BuiltinRoots = [builtinRoot] });
        catalog.Refresh();

        var runtime = new HarnessRuntime();
        await using var manager = new PluginManager(catalog, state, new FixedRuntimeFactory(runtime), [gitModule], paths);
        await manager.StartAsync();

        // Lazy activation via onEditor!
        Assert.Equal(PluginHostState.Inactive, manager.Find("acme.git-test")!.State);
        await manager.FireAsync("onEditor");
        Assert.Equal(PluginHostState.Running, manager.Find("acme.git-test")!.State);

        // 1. git.show reads HEAD once and populates base cache.
        var showReply = await runtime.RequestAsync("git.show", """{"ref":"HEAD","path":"Program.cs"}""", ct);
        Assert.Equal("a\nb\nc\n", showReply.Text);
        Assert.Equal(1, fakeGit.ReadObjectCalls);

        // 2. git.diffHunks with editorId uses live unsaved buffer AND hits HEAD cache (still 1 git read!).
        var diffArgs = new JsonObject
        {
            ["path"] = filePath,
            ["base"] = "HEAD",
            ["editorId"] = "ed-1",
            ["includeRemovedLines"] = true,
        }.ToJsonString();
        var diffReply = await runtime.RequestAsync("git.diffHunks", diffArgs, ct);
        Assert.Equal(1, fakeGit.ReadObjectCalls);

        var payload = JsonNode.Parse(diffReply.Json)!.AsObject();
        Assert.True(payload["tracked"]!.GetValue<bool>());
        Assert.False(payload["isBinary"]!.GetValue<bool>());
        Assert.Equal(7, payload["version"]!.GetValue<int>());
        var hunks = payload["hunks"]!.AsArray();
        Assert.Equal(2, hunks.Count);
        Assert.Equal("modified", hunks[0]!["kind"]!.GetValue<string>());
        Assert.Equal(2, hunks[0]!["startLine"]!.GetValue<int>());
        Assert.Equal("b", hunks[0]!["removedLines"]![0]!.GetValue<string>());
        Assert.Equal("added", hunks[1]!["kind"]!.GetValue<string>());
        Assert.Equal(4, hunks[1]!["startLine"]!.GetValue<int>());

        // 3. Updating HEAD commit hash invalidates cache automatically without manual clear.
        File.WriteAllText(Path.Combine(_repoDir, ".git", "refs", "heads", "main"), "2222222222222222222222222222222222222222\n");
        await runtime.RequestAsync("git.diffHunks", diffArgs, ct);
        Assert.Equal(2, fakeGit.ReadObjectCalls);

        // 4. Subscribe to git.changed and verify coalesced event delivery + cache invalidation.
        runtime.Notify("events.subscribe", """{"event":"git.changed","key":"k-git"}""");
        gitModule.NotifyChanged(_repoDir, "p1", "main", "index", ["Program.cs"]);
        var evt = Assert.Single(runtime.Events, e => e.Name == "k-git");
        var evtJson = JsonNode.Parse(evt.Json)!.AsObject();
        Assert.Equal("index", evtJson["reason"]!.GetValue<string>());
        Assert.Equal("main", evtJson["branch"]!.GetValue<string>());

        await runtime.RequestAsync("git.diffHunks", diffArgs, ct);
        Assert.Equal(3, fakeGit.ReadObjectCalls);
    }

    [Fact]
    public async Task GitModule_DiffHunks_Supports_Remote_Buffers_Via_RemoteGitServiceResolver()
    {
        var ct = TestContext.Current.CancellationToken;
        var remoteRepoRoot = "/srv/remote/app";
        var remoteFilePath = "/srv/remote/app/src/Program.cs";

        var builtinRoot = Path.Combine(_app.Root, "builtins-remote");
        var manifest = Package.Manifest(
            "acme.git-remote-test",
            """
            "main": "main.js",
            "builtin": true,
            "activation": ["onStartup"],
            "permissions": { "git": "read" }
            """);
        Package.Write(Path.Combine(builtinRoot, "acme.git-remote-test"), manifest, ("main.js", "export function activate() {}"));

        var remoteGit = new CountingFakeGitService(remoteRepoRoot, "line1\nline2\nline3\n");
        var remoteResolver = new FixedRemoteGitResolver("host-1", remoteGit);
        var localGit = new CountingFakeGitService(_repoDir, "");
        var projectContext = new SingleProjectContext(new PluginProjectInfo("p1", "Demo", _repoDir, null));
        var bufferProvider = new SingleBufferProvider(new PluginTextEditorBufferSnapshot(
            "/local-cache/Program.cs",
            Version: 3,
            Text: "line1\nline2-remote-edit\nline3\nline4-added\n",
            IsDirty: true,
            IsRemote: true,
            RemoteHostId: "host-1",
            RemotePath: remoteFilePath));
        var gitModule = new GitModule(localGit, projectContext, bufferProvider, remoteResolver);

        var paths = new PluginPaths(_app);
        var state = new MemoryPluginState();
        var catalog = new PluginCatalog(paths, state, PluginHostInfo.Current(new SemanticVersion(1, 0, 0)), new PluginCatalogOptions { BuiltinRoots = [builtinRoot] });
        catalog.Refresh();

        var runtime = new HarnessRuntime();
        await using var manager = new PluginManager(catalog, state, new FixedRuntimeFactory(runtime), [gitModule], paths);
        await manager.StartAsync();

        var diffReply = await runtime.RequestAsync("git.diffHunks", new JsonObject
        {
            ["path"] = remoteFilePath,
            ["base"] = "HEAD",
            ["editorId"] = "ed-1",
            ["includeRemovedLines"] = true,
        }.ToJsonString(), ct);

        var payload = JsonNode.Parse(diffReply.Json)!.AsObject();
        Assert.True(payload["tracked"]!.GetValue<bool>());
        Assert.Equal(3, payload["version"]!.GetValue<int>());
        var hunks = payload["hunks"]!.AsArray();
        Assert.Equal(2, hunks.Count);
        Assert.Equal("modified", hunks[0]!["kind"]!.GetValue<string>());
        Assert.Equal(2, hunks[0]!["startLine"]!.GetValue<int>());
        Assert.Equal("added", hunks[1]!["kind"]!.GetValue<string>());
        Assert.Equal(4, hunks[1]!["startLine"]!.GetValue<int>());
        Assert.Equal(1, remoteGit.ReadObjectCalls);
        Assert.Equal(0, localGit.ReadObjectCalls);
    }

    private sealed class SingleProjectContext(PluginProjectInfo current) : IPluginProjectContext
    {
        public PluginProjectInfo? Current => current;
        public IReadOnlyList<PluginProjectInfo> All => [current];
        public event EventHandler? CurrentChanged { add { } remove { } }
        public event EventHandler? ProjectsChanged { add { } remove { } }
    }

    private sealed class SingleBufferProvider(PluginTextEditorBufferSnapshot snapshot) : IPluginTextEditorBufferProvider
    {
        public PluginTextEditorBufferSnapshot? TryReadBuffer(string editorId) =>
            editorId == "ed-1" ? snapshot : null;
    }

    private sealed class FixedRemoteGitResolver(string hostId, IGitService service) : IRemoteGitServiceResolver
    {
        public IGitService? Resolve(string remoteHostId) =>
            string.Equals(remoteHostId, hostId, StringComparison.Ordinal) ? service : null;
    }

    private sealed class FixedRuntimeFactory(HarnessRuntime runtime) : IPluginRuntimeFactory
    {
        public IPluginRuntime Create() => runtime;
    }

    private sealed class HarnessRuntime : IPluginCoalescingRuntime
    {
        private IPluginRuntimeSink? _sink;
        private long _nextId = 1;
        private readonly ConcurrentDictionary<long, TaskCompletionSource<PluginInbound>> _pending = new();

        public ConcurrentQueue<PluginInbound> Events { get; } = new();
        public PluginRuntimeStats Stats { get; } = new(0, 0, 0, 0);
        public bool IsFaulted => false;

        public Task StartAsync(PluginRuntimeOptions options, IPluginRuntimeSink sink, CancellationToken cancellationToken = default)
        {
            _sink = sink;
            return Task.CompletedTask;
        }

        public void Post(in PluginInbound message)
        {
            if (message.Kind == InboundKind.Lifecycle)
            {
                _sink?.OnOutbound(new PluginOutbound(OutboundKind.Result, message.Id, "", "null", ""));
                return;
            }
            if (message.Kind is InboundKind.Resolve or InboundKind.Reject && _pending.TryRemove(message.Id, out var tcs))
            {
                tcs.TrySetResult(message);
                return;
            }
            if (message.Kind == InboundKind.Event)
            {
                Events.Enqueue(message);
            }
        }

        public void PostCoalesced(string coalesceKey, in PluginInbound message) => Post(message);

        public async Task<PluginInbound> RequestAsync(string method, string json, CancellationToken ct)
        {
            var id = Interlocked.Increment(ref _nextId);
            var tcs = new TaskCompletionSource<PluginInbound>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[id] = tcs;
            _sink!.OnOutbound(new PluginOutbound(OutboundKind.Request, id, method, json, ""));
            var reply = await tcs.Task.WaitAsync(ct);
            Assert.Equal(InboundKind.Resolve, reply.Kind);
            return reply;
        }

        public void Notify(string method, string json) =>
            _sink!.OnOutbound(new PluginOutbound(OutboundKind.Notify, 0, method, json, ""));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class CountingFakeGitService(string root, string headText) : IGitService
    {
        public int ReadObjectCalls { get; private set; }

        public Task<string?> FindRepositoryRootAsync(string directory, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(root);

        public Task<GitObjectReadResult> ReadObjectTextAsync(string repositoryRoot, string gitRef, string relativePath, int maxBytes = 2 * 1024 * 1024, CancellationToken cancellationToken = default)
        {
            ReadObjectCalls++;
            return Task.FromResult(new GitObjectReadResult(GitObjectReadStatus.Found, headText));
        }

        public Task<GitStatus?> GetStatusAsync(string repositoryRoot, CancellationToken cancellationToken = default) => Task.FromResult<GitStatus?>(null);
        public Task<IReadOnlyList<GitCommit>> GetLogAsync(string repositoryRoot, int count = 50, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<GitCommit>>([]);
        public Task<GitFileDiff?> GetFileDiffAsync(string repositoryRoot, string path, bool staged, string? originalPath = null, CancellationToken cancellationToken = default) => Task.FromResult<GitFileDiff?>(null);
        public Task<GitDirectories?> GetGitDirectoriesAsync(string directory, CancellationToken cancellationToken = default) => Task.FromResult<GitDirectories?>(null);
        public Task<GitCommandResult> StageAsync(string repositoryRoot, IReadOnlyList<string> paths, CancellationToken cancellationToken = default) => Task.FromResult(GitCommandResult.Ok);
        public Task<GitCommandResult> UnstageAsync(string repositoryRoot, IReadOnlyList<string> paths, CancellationToken cancellationToken = default) => Task.FromResult(GitCommandResult.Ok);
        public Task<GitCommandResult> CommitAsync(string repositoryRoot, string message, CancellationToken cancellationToken = default) => Task.FromResult(GitCommandResult.Ok);
        public Task<GitCommandResult> AmendAsync(string repositoryRoot, string? message, CancellationToken cancellationToken = default) => Task.FromResult(GitCommandResult.Ok);
        public Task<string?> GetLastCommitMessageAsync(string repositoryRoot, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task<GitCommandResult> DiscardAsync(string repositoryRoot, IReadOnlyList<string> paths, CancellationToken cancellationToken = default) => Task.FromResult(GitCommandResult.Ok);
        public Task<GitCommandResult> DeleteUntrackedAsync(string repositoryRoot, IReadOnlyList<string> paths, CancellationToken cancellationToken = default) => Task.FromResult(GitCommandResult.Ok);
        public Task<IReadOnlyList<GitBranch>> GetBranchesAsync(string repositoryRoot, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<GitBranch>>([]);
        public Task<GitCommandResult> SwitchBranchAsync(string repositoryRoot, string name, bool isRemote, CancellationToken cancellationToken = default) => Task.FromResult(GitCommandResult.Ok);
        public Task<GitCommandResult> CreateBranchAsync(string repositoryRoot, string name, CancellationToken cancellationToken = default) => Task.FromResult(GitCommandResult.Ok);
        public Task<GitCommandResult> DeleteBranchAsync(string repositoryRoot, string name, bool force, CancellationToken cancellationToken = default) => Task.FromResult(GitCommandResult.Ok);
        public Task<bool> IsValidBranchNameAsync(string repositoryRoot, string name, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<GitCommandResult> FetchAsync(string repositoryRoot, CancellationToken cancellationToken = default) => Task.FromResult(GitCommandResult.Ok);
        public Task<GitCommandResult> PullAsync(string repositoryRoot, CancellationToken cancellationToken = default) => Task.FromResult(GitCommandResult.Ok);
        public Task<GitCommandResult> PushAsync(string repositoryRoot, CancellationToken cancellationToken = default) => Task.FromResult(GitCommandResult.Ok);
        public Task<GitCommandResult> StashAsync(string repositoryRoot, string? message, CancellationToken cancellationToken = default) => Task.FromResult(GitCommandResult.Ok);
        public Task<GitCommandResult> StashPopAsync(string repositoryRoot, CancellationToken cancellationToken = default) => Task.FromResult(GitCommandResult.Ok);
        public Task<int> GetStashCountAsync(string repositoryRoot, CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task<IReadOnlyList<GitCommitFile>> GetCommitFilesAsync(string repositoryRoot, string commit, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<GitCommitFile>>([]);
        public Task<GitFileDiff?> GetCommitFileDiffAsync(string repositoryRoot, string commit, string path, string? originalPath = null, CancellationToken cancellationToken = default) => Task.FromResult<GitFileDiff?>(null);
        public Task<IReadOnlyList<GitWorktree>> GetWorktreesAsync(string repositoryRoot, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<GitWorktree>>([]);
        public Task<GitCommandResult> AddWorktreeAsync(string repositoryRoot, string path, string branch, string? baseRef = null, bool createBranch = true, bool isRemote = false, CancellationToken cancellationToken = default) => Task.FromResult(GitCommandResult.Ok);
        public Task<GitCommandResult> RemoveWorktreeAsync(string repositoryRoot, string path, bool force = false, CancellationToken cancellationToken = default) => Task.FromResult(GitCommandResult.Ok);
        public Task<GitCommandResult> PruneWorktreesAsync(string repositoryRoot, CancellationToken cancellationToken = default) => Task.FromResult(GitCommandResult.Ok);
        public Task<string?> GetHeadHashAsync(string repositoryRoot, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task<GitWorkspaceCleanupProbe> ProbeWorkspaceCleanupAsync(string repositoryRoot, string worktreePath, string? baseRef = null, CancellationToken cancellationToken = default, bool allowObjectWrites = true) =>
            Task.FromResult(new GitWorkspaceCleanupProbe(null, null, null, 0, false, false, false, false, 0, null, false, 0, true));
    }
}
