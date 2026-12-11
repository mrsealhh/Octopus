using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.App.Activity;
using Octopus.App.AgentGui;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Files;
using Octopus.App.Files.Documents;
using Octopus.App.Remote;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Common;
using Octopus.Core.Projects;
using Octopus.Core.Settings;
using Octopus.FileSystem;
using Octopus.Platform;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;
using Octopus.Storage;
using Octopus.Terminal;
using Octopus.Terminal.Avalonia;
using StreamMark.Avalonia.Rendering;
using TKCode.Arc;
using Xunit;

namespace Octopus.App.Tests;

public sealed class RemoteMarkdownAndImageTests
{
    private static readonly byte[] OneByOnePng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    [Theory]
    [InlineData("file:///home/octo/.gemini/antigravity-cli/brain/c1/overview.png", "/home/octo/workspace/Jaunt", "/home/octo/.gemini/antigravity-cli/brain/c1/overview.png", null, null)]
    [InlineData("file:///home/octo/workspace/Jaunt/src/App.cs#L42C7", "/home/octo/workspace/Jaunt", "/home/octo/workspace/Jaunt/src/App.cs", 42, 7)]
    [InlineData("file:///C:/Users/Alice/report.png", @"C:\repo\app", @"C:\Users\Alice\report.png", null, null)]
    [InlineData("/C:/Users/Alice/chart.svg", @"C:\repo\app", @"C:\Users\Alice\chart.svg", null, null)]
    [InlineData("~/charts/overview.png", "/home/octo/workspace/Jaunt", "~/charts/overview.png", null, null)]
    [InlineData("bench/live-chart-overview.svg", "/home/octo/workspace/Jaunt", "/home/octo/workspace/Jaunt/bench/live-chart-overview.svg", null, null)]
    [InlineData("src/Program.cs:42:9", "/home/octo/workspace/Jaunt", "/home/octo/workspace/Jaunt/src/Program.cs", 42, 9)]
    [InlineData("Program.cs:18", "/home/octo/workspace/Jaunt", "/home/octo/workspace/Jaunt/Program.cs", 18, null)]
    [InlineData("../docs/README.md#L10-L20", "/home/octo/workspace/Jaunt/bench", "/home/octo/workspace/Jaunt/docs/README.md", 10, null)]
    [InlineData("file:///home/octo/docs/C%23%20Notes.md#L5", "/home/octo/workspace/Jaunt", "/home/octo/docs/C# Notes.md", 5, null)]
    [InlineData("charts/100%25%20speed.png", "/home/octo/workspace/Jaunt", "/home/octo/workspace/Jaunt/charts/100% speed.png", null, null)]
    public void ResolveRemoteTarget_preserves_remote_paths_and_line_coordinates(
        string url,
        string workingDirectory,
        string expectedPath,
        int? expectedLine,
        int? expectedColumn)
    {
        var resolved = AgentMarkdownLinks.ResolveRemoteTarget(url, workingDirectory);
        Assert.NotNull(resolved);
        Assert.Equal(expectedPath, resolved.Value.Path);
        Assert.Equal(expectedLine, resolved.Value.Line);
        Assert.Equal(expectedColumn, resolved.Value.Column);
    }

    [Fact]
    public void ResolveRemoteTarget_decodes_octopus_file_uris_and_leaves_web_links_null()
    {
        var uri = RemoteMarkdownImageUri.BuildHostUri("cloud-hk-01", "/home/octo/workspace/Jaunt/overview.png")! + "#L12";
        var resolved = AgentMarkdownLinks.ResolveRemoteTarget(uri, "/home/octo/workspace/Jaunt");
        Assert.NotNull(resolved);
        Assert.Equal("/home/octo/workspace/Jaunt/overview.png", resolved.Value.Path);
        Assert.Equal(12, resolved.Value.Line);

        Assert.Null(AgentMarkdownLinks.ResolveRemoteTarget("https://octoterm.si/docs", "/home/octo/workspace/Jaunt"));
        Assert.Null(AgentMarkdownLinks.ResolveRemoteTarget("mailto:test@example.com", "/home/octo/workspace/Jaunt"));
        Assert.Null(AgentMarkdownLinks.ResolveRemoteTarget("#section-1", "/home/octo/workspace/Jaunt"));
    }

    [Fact]
    public void RemoteMarkdownImageUri_normalizes_windows_file_urls_and_leading_slash_drive_paths()
    {
        Assert.Equal(
            @"C:\Users\Alice\chart.png",
            RemoteMarkdownImageUri.ResolveRemotePath("file:///C:/Users/Alice/chart.png", @"C:\work"));
        Assert.Equal(
            @"C:\Users\Alice\chart.png",
            RemoteMarkdownImageUri.ResolveRemotePath("/C:/Users/Alice/chart.png", @"C:\work"));

        var rewritten = RemoteMarkdownImageUri.RewriteHostImageTargets(
            "![chart](file:///C:/Users/Alice/chart.png)",
            "win-host",
            @"C:\work");
        Assert.Contains("octopus-file://", rewritten, StringComparison.Ordinal);
        Assert.Contains("/C:/Users/Alice/chart.png", rewritten, StringComparison.Ordinal);
    }

    [Fact]
    public void HostReadablePaths_allows_agent_artifacts_and_conversation_links_while_blocking_sensitive_and_unreferenced_paths()
    {
        var root = Path.TrimEndingDirectorySeparator(RealPath.Resolve(Directory.CreateTempSubdirectory("octopus-readable-").FullName));
        try
        {
            var fakeHome = Path.Combine(root, "home");
            var brainDir = Path.Combine(fakeHome, ".gemini", "antigravity-cli", "brain", "conv-1");
            var plansDir = Path.Combine(fakeHome, ".claude", "plans");
            var sshDir = Path.Combine(fakeHome, ".ssh");
            var octopusDir = Path.Combine(fakeHome, ".octopus");
            var tmpDir = Path.Combine(root, "tmp");
            Directory.CreateDirectory(brainDir);
            Directory.CreateDirectory(plansDir);
            Directory.CreateDirectory(sshDir);
            Directory.CreateDirectory(octopusDir);
            Directory.CreateDirectory(tmpDir);

            var artifactPng = Path.Combine(brainDir, "overview.png");
            var planMd = Path.Combine(plansDir, "plan.md");
            var linkedTmpPng = Path.Combine(tmpDir, "chart.png");
            var unreferencedTmp = Path.Combine(tmpDir, "secret.txt");
            var sshKey = Path.Combine(sshDir, "id_rsa");
            var devicesJson = Path.Combine(octopusDir, "devices.json");

            File.WriteAllBytes(artifactPng, OneByOnePng);
            File.WriteAllText(planMd, "# Plan");
            File.WriteAllBytes(linkedTmpPng, OneByOnePng);
            File.WriteAllText(unreferencedTmp, "nope");
            File.WriteAllText(sshKey, "private");
            File.WriteAllText(devicesJson, "{}");

            var paths = new HostReadablePaths(userProfile: fakeHome);

            // Agent artifact roots are readable by default.
            Assert.True(paths.IsReadOnlyAllowed(RealPath.Resolve(artifactPng), RealPath.Resolve));
            Assert.True(paths.IsReadOnlyAllowed(RealPath.Resolve(planMd), RealPath.Resolve));

            // Arbitrary temp files are denied until referenced by an ACP conversation entry.
            Assert.False(paths.IsReadOnlyAllowed(RealPath.Resolve(linkedTmpPng), RealPath.Resolve));
            Assert.False(paths.IsReadOnlyAllowed(RealPath.Resolve(unreferencedTmp), RealPath.Resolve));

            var linkedUrl = new Uri(linkedTmpPng).AbsoluteUri;
            var sshUrl = new Uri(sshKey).AbsoluteUri;
            var devicesUrl = new Uri(devicesJson).AbsoluteUri;

            paths.RecordFromEntry(new AcpEntryMessage
            {
                Id = "a-1",
                Kind = AcpEntryKinds.Assistant,
                Blocks =
                [
                    new AcpBlockMessage
                    {
                        Id = "b-1",
                        Kind = AcpBlockKinds.Markdown,
                        Text = $"![chart]({linkedUrl})\n[key]({sshUrl})\n[dev]({devicesUrl})",
                    },
                ],
            }, workingDirectory: root, resolveRealPath: RealPath.Resolve);

            Assert.True(paths.IsReadOnlyAllowed(RealPath.Resolve(linkedTmpPng), RealPath.Resolve));
            Assert.False(paths.IsReadOnlyAllowed(RealPath.Resolve(unreferencedTmp), RealPath.Resolve));
            Assert.False(paths.IsReadOnlyAllowed(RealPath.Resolve(sshKey), RealPath.Resolve));
            Assert.False(paths.IsReadOnlyAllowed(RealPath.Resolve(devicesJson), RealPath.Resolve));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void HostReadablePaths_skips_rescanning_fallback_upserts_until_delta_closes_link_and_caches_boundary_resolution()
    {
        var root = Path.TrimEndingDirectorySeparator(RealPath.Resolve(Directory.CreateTempSubdirectory("octopus-readable-perf-").FullName));
        try
        {
            var fakeHome = Path.Combine(root, "home");
            var tmpDir = Path.Combine(root, "tmp");
            Directory.CreateDirectory(fakeHome);
            Directory.CreateDirectory(tmpDir);
            var chart = Path.Combine(tmpDir, "perf.png");
            File.WriteAllBytes(chart, OneByOnePng);

            var resolveCalls = 0;
            string CountingResolve(string p)
            {
                Interlocked.Increment(ref resolveCalls);
                return RealPath.Resolve(p);
            }

            var paths = new HostReadablePaths(userProfile: fakeHome);
            var fallbackEntry = new AcpEntryMessage
            {
                Id = "a-1",
                Kind = AcpEntryKinds.Assistant,
                Blocks =
                [
                    new AcpBlockMessage
                    {
                        Id = "b-1",
                        Kind = AcpBlockKinds.Markdown,
                        Text = $"![perf]({new Uri(chart).AbsoluteUri}) plain trailing text",
                    },
                ],
            };

            // Plain token delta without ')' or '>' must not rescan LegacyFallbackUpserts at all.
            paths.RecordFromUpdate(new AcpUpdateMessage
            {
                BlockDeltas =
                [
                    new AcpBlockDeltaMessage { EntryId = "a-1", BlockId = "b-1", Kind = AcpBlockKinds.Markdown, AppendText = "hello world" },
                ],
                LegacyFallbackUpserts = [fallbackEntry],
            }, root, CountingResolve);

            Assert.Equal(0, resolveCalls);
            Assert.False(paths.IsReadOnlyAllowed(RealPath.Resolve(chart), CountingResolve));

            // A delta closing ')' scans LegacyFallbackUpserts and records the chart.
            paths.RecordFromUpdate(new AcpUpdateMessage
            {
                BlockDeltas =
                [
                    new AcpBlockDeltaMessage { EntryId = "a-1", BlockId = "b-1", Kind = AcpBlockKinds.Markdown, AppendText = "perf.png)" },
                ],
                LegacyFallbackUpserts = [fallbackEntry],
            }, root, CountingResolve);

            Assert.True(paths.IsReadOnlyAllowed(RealPath.Resolve(chart), CountingResolve));

            // Subsequent identical link scans hit the in-memory raw-path cache with zero extra ResolveRealPath syscalls.
            var afterFirst = resolveCalls;
            paths.RecordFromEntry(fallbackEntry, root, CountingResolve);
            Assert.Equal(afterFirst, resolveCalls);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void AssistantTurnItem_rewrites_remote_markdown_images_across_streaming_block_deltas()
    {
        using var turn = new AssistantTurnItem(
            "antigravity",
            "Antigravity CLI",
            workingDirectory: "/home/octo/workspace/Jaunt",
            remoteHostId: "cloud-hk-01");

        turn.ApplyRemoteBlockDelta(new AcpBlockDeltaMessage
        {
            EntryId = "a-1",
            BlockId = "blk-1",
            Kind = AcpBlockKinds.Markdown,
            AppendText = "![Overview](file:///home/octo/",
            IsStreaming = true,
        });
        turn.ApplyRemoteBlockDelta(new AcpBlockDeltaMessage
        {
            EntryId = "a-1",
            BlockId = "blk-1",
            Kind = AcpBlockKinds.Markdown,
            AppendText = "workspace/Jaunt/overview.png)",
            IsStreaming = false,
        });

        var expectedUri = RemoteMarkdownImageUri.BuildHostUri("cloud-hk-01", "/home/octo/workspace/Jaunt/overview.png")!;
        Assert.Contains(expectedUri, turn.MarkdownText, StringComparison.Ordinal);
        Assert.DoesNotContain("file:///home/octo/", turn.MarkdownText, StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public async Task Remote_generated_image_cards_load_and_open_via_remote_host_uri()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "octopus-remote-img-card-" + Guid.NewGuid().ToString("N"));
        try
        {
            var tree = new StubRemoteTree(new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["/home/octo/.gemini/antigravity-cli/brain/c1/chart.png"] = OneByOnePng,
            });
            using var cache = new MarkdownImageCacheService(new StubPaths(tempDir), new InMemorySettingsStore());
            cache.RegisterRemoteTree("cloud-hk-01", tree);

            var opened = new List<string>();
            using var card = new ImageGenerationItemViewModel(
                "img-1",
                openFile: opened.Add,
                workingDirectory: "/home/octo/workspace/Jaunt",
                isReplay: true,
                imageCache: cache,
                remoteHostId: "cloud-hk-01");

            card.ApplyDirectImage(new AcpImageContent
            {
                FilePath = "/home/octo/.gemini/antigravity-cli/brain/c1/chart.png",
                AltText = "Chart",
            });

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline && card.Source is null)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10, TestContext.Current.CancellationToken);
            }
            Dispatcher.UIThread.RunJobs();

            Assert.NotNull(card.Source);
            Assert.Null(card.ErrorMessage);
            Assert.Equal(1, tree.ReadCount);

            card.OpenImageCommand.Execute(null);
            Assert.Equal(["/home/octo/.gemini/antigravity-cli/brain/c1/chart.png"], opened);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [AvaloniaFact]
    public void AgentTimelineView_routes_remote_markdown_links_with_tilde_and_line_numbers()
    {
        var timeline = new AgentTimelineView
        {
            RemoteHostId = "cloud-hk-01",
            WorkingDirectory = "/home/octo/workspace/Jaunt",
        };
        var targets = new List<ResolvedFileTarget>();
        timeline.LinkTargetOpenRequested += (_, target) => targets.Add(target);

        var fileArgs = new LinkClickedEventArgs(
            Markdown.LinkClickedEvent,
            timeline,
            "file:///home/octo/.gemini/antigravity-cli/brain/c1/overview.png",
            "overview.png");
        timeline.RaiseEvent(fileArgs);
        Assert.True(fileArgs.Handled);

        var tildeArgs = new LinkClickedEventArgs(
            Markdown.LinkClickedEvent,
            timeline,
            "~/charts/diag.svg#L15",
            "diag.svg");
        timeline.RaiseEvent(tildeArgs);
        Assert.True(tildeArgs.Handled);

        var webArgs = new LinkClickedEventArgs(
            Markdown.LinkClickedEvent,
            timeline,
            "https://octoterm.si",
            "Octopus");
        timeline.RaiseEvent(webArgs);
        Assert.False(webArgs.Handled);

        Assert.Equal(
            [
                new ResolvedFileTarget("/home/octo/.gemini/antigravity-cli/brain/c1/overview.png", null, null),
                new ResolvedFileTarget("~/charts/diag.svg", 15, null),
            ],
            targets);
    }

    [AvaloniaFact]
    public void MarkdownViewerView_opens_remote_file_links_through_item_opener()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "octopus-remote-md-link-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var localCopy = Path.Combine(tempDir, "README.md");
            File.WriteAllText(localCopy, "# Remote\n[Chart](charts/overview.png)\n");

            var opener = new RecordingRemoteOpener();
            var previousOverrides = AppHost.ConfigureOverrides;
            AppHost.ConfigureOverrides = services =>
            {
                previousOverrides?.Invoke(services);
                services.Replace(ServiceDescriptor.Singleton<IItemOpener>(opener));
            };
            AppHost.Reset();
            try
            {
                var stubTree = new StubRemoteTree([]);
                var remoteCopy = new RemoteCopy(stubTree, "/home/octo/workspace/Jaunt/docs/README.md", File.ReadAllBytes(localCopy), AppHost.Get<IDialogService>(), "cloud-hk-01");
                var context = new FileViewerContext(
                    new FileLocation(localCopy, "/home/octo/workspace/Jaunt/docs", "/home/octo/workspace/Jaunt/docs/README.md"),
                    MonoFontFamily: null,
                    FontSize: 13,
                    Dialogs: AppHost.Get<IDialogService>(),
                    Remote: remoteCopy,
                    ProjectRoot: "/home/octo/workspace/Jaunt");

                using var model = new MarkdownViewerModel(context);
                var view = new MarkdownViewerView { DataContext = model };

                var relArgs = new LinkClickedEventArgs(
                    Markdown.LinkClickedEvent,
                    view.PreviewView,
                    "../bench/live-chart-overview.svg",
                    "live-chart-overview.svg");
                view.PreviewView.RaiseEvent(relArgs);
                Assert.True(relArgs.Handled);

                var lineArgs = new LinkClickedEventArgs(
                    Markdown.LinkClickedEvent,
                    view.PreviewView,
                    "src/Program.cs#L42C5",
                    "Program.cs");
                view.PreviewView.RaiseEvent(lineArgs);
                Assert.True(lineArgs.Handled);

                var webArgs = new LinkClickedEventArgs(
                    Markdown.LinkClickedEvent,
                    view.PreviewView,
                    "https://example.com",
                    "Example");
                view.PreviewView.RaiseEvent(webArgs);
                Assert.False(webArgs.Handled);

                Assert.Equal(2, opener.Calls.Count);
                Assert.Equal(("/home/octo/workspace/Jaunt/bench/live-chart-overview.svg", null, null, "cloud-hk-01", true), opener.Calls[0]);
                Assert.Equal(("/home/octo/workspace/Jaunt/docs/src/Program.cs", 42, 5, "cloud-hk-01", true), opener.Calls[1]);
            }
            finally
            {
                AppHost.ConfigureOverrides = previousOverrides;
                AppHost.Reset();
            }
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task HostFileTree_does_not_set_explorer_status_on_single_file_read_error()
    {
        var folder = Path.TrimEndingDirectorySeparator(RealPath.Resolve(Directory.CreateTempSubdirectory("octopus-host-status-").FullName));
        var outsideFile = Path.Combine(Path.GetDirectoryName(folder)!, "octopus-outside-" + Guid.NewGuid().ToString("N") + ".png");
        File.WriteAllBytes(outsideFile, OneByOnePng);

        var identity = DeviceIdentity.Create();
        var projects = new ProjectService(new InMemoryProjectStore(), AppHost.Get<PathComparer>());
        var sessions = new TerminalSessionRegistry();
        var workspace = new HostWorkspace(
            projects,
            AppHost.Get<IItemLaunchService>(),
            AppHost.Get<ITerminalConnectionFactory>(),
            sessions,
            AppHost.Get<ITabContentRegistry>(),
            AppHost.Get<IItemActivityService>(),
            AppHost.Get<IAgentCatalog>(),
            AppHost.Get<IAgentScanner>(),
            AppHost.Get<ISettingsStore>(),
            AppHost.Get<IShellResolver>(),
            AppHost.Get<IFileTreeService>(),
            AppHost.Get<Octopus.Git.IGitService>(),
            AppHost.Get<PathComparer>());
        var service = new RemoteHostService(identity, () => new DeviceDescription("Cloud", DeviceKind.Desktop), new PairedPeerStore(null), workspace, RemoteHostRuntime.Hello);
        projects.AddProject(folder, "jaunt");

        try
        {
            var runtime = AppHost.Get<RemoteClientRuntime>();
            runtime.Dial = (_, _) =>
            {
                var (device, host) = InMemoryTransport.CreatePair();
                _ = service.ServeAsync(host);
                return Task.FromResult<IMessageTransport>(device);
            };
            var mine = await WaitUi(AppHost.Get<RemoteIdentityProvider>().GetAsync());
            service.Devices.Add(mine.PublicKey, runtime.Description);
            runtime.Hosts.Add(identity.PublicKey, new DeviceDescription("Cloud", DeviceKind.Desktop), ["ws://cloud.test:47600"]);
            await WaitUi(runtime.ConnectAsync(identity.Id));

            var tree = new HostFileTree(runtime, identity.Id);
            await WaitUi(tree.ReadFolderAsync(folder));
            Assert.Null(tree.Status);

            // A single-file ReadAsync rejection (e.g. from a broken Markdown image) must fail the read
            // without hijacking HostFileTree.Status (which is displayed as the File Explorer error banner).
            await Assert.ThrowsAnyAsync<IOException>(() => WaitUi(tree.ReadAsync(outsideFile, 1024)));
            Assert.Null(tree.Status);
        }
        finally
        {
            await service.DisposeAsync();
            workspace.Dispose();
            identity.Dispose();
            try { File.Delete(outsideFile); } catch { }
            try { Directory.Delete(folder, recursive: true); } catch { }
        }
    }

    private static async Task<T> WaitUi<T>(Task<T> task, int milliseconds = 15_000)
    {
        var end = Environment.TickCount64 + milliseconds;
        while (!task.IsCompleted && Environment.TickCount64 < end)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
        Assert.True(task.IsCompleted, "The operation did not finish in time.");
        return await task;
    }

    private sealed class RecordingRemoteOpener : IItemOpener
    {
        public List<(string Path, int? Line, int? Column, string? HostId, bool PreferHtml)> Calls { get; } = [];

        public ProjectItem? OpenTerminal(string? workspaceId = null, string? workingDirectory = null) => null;
        public ProjectItem? OpenAgent(string agentId, AgentLaunchOptions? launch = null, string? workspaceId = null, string? workingDirectory = null, string? parentItemId = null) => null;
        public ProjectItem? OpenFile(string path) => null;
        public Task<ProjectItem?> OpenRemoteFileAsync(string remotePath) =>
            OpenRemoteFileAsync(remotePath, null, null, null, null, null, false);
        public Task<ProjectItem?> OpenRemoteFileAsync(
            string remotePath,
            int? line,
            int? column = null,
            int? length = null,
            string? hostId = null,
            Project? targetProject = null,
            bool preferWebPreviewForHtml = false)
        {
            Calls.Add((remotePath, line, column, hostId, preferWebPreviewForHtml));
            return Task.FromResult<ProjectItem?>(new ProjectItem { Kind = ProjectItemKind.File, RemotePath = remotePath, RemoteHostId = hostId, Title = Path.GetFileName(remotePath) });
        }
        public ProjectItem? OpenView(string viewId, string title, PluginViewState? state = null) => null;
        public Task<ProjectItem?> PickAndOpenFileAsync(string? workspaceId = null) => Task.FromResult<ProjectItem?>(null);
        public Task<Project?> PickAndAddProjectAsync() => Task.FromResult<Project?>(null);
        public ProjectItem? OpenDefaultAgent(string? workspaceId = null, AgentLaunchOptions? launch = null) => null;
        public ProjectItem? OpenRunConfiguration(ProjectRunConfiguration configuration, string? workspaceId = null, IReadOnlyDictionary<string, string>? resolvedEnvironment = null) => null;
    }

    private sealed class StubPaths(string root) : IAppPaths
    {
        public string ConfigDirectory => Path.Combine(root, "config");
        public string DataDirectory => Path.Combine(root, "data");
        public string CacheDirectory => Path.Combine(root, "cache");
        public string LogDirectory => Path.Combine(root, "logs");
        public string DefaultWorkspacesDirectory => Path.Combine(root, "workspaces");
        public string SettingsFile => Path.Combine(ConfigDirectory, "settings.json");
        public string ProjectsFile => Path.Combine(DataDirectory, "projects.json");
        public string SessionStateFile => Path.Combine(DataDirectory, "sessions.json");
    }

    private sealed class InMemorySettingsStore : ISettingsStore
    {
        public AppSettingsModel Current { get; } = new();
        public event EventHandler? Changed;
        public void Load() { }
        public void Flush() { }
        public void Update(Action<AppSettingsModel> mutate)
        {
            mutate(Current);
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private sealed class StubRemoteTree(Dictionary<string, byte[]> files) : IRemoteFileTree
    {
        private int _reads;
        public int ReadCount => Volatile.Read(ref _reads);
        public string? Status => null;
        public event EventHandler<string?>? StatusChanged { add { } remove { } }
        public bool IsBusy => false;
        public event EventHandler<bool>? BusyChanged { add { } remove { } }
        public IReadOnlyList<FileEntry> List(string directory) => [];
        public IDisposable Watch(string root, Action<string> onChanged) => EmptyDisposable.Instance;
        public IDisposable WatchChanges(string root, Action onAnyChange, TimeSpan debounce) => EmptyDisposable.Instance;
        public IDisposable WatchGitDirectory(string gitDirectory, string? commonDirectory, Action onChanged, TimeSpan debounce) => EmptyDisposable.Instance;
        public IDisposable WatchFile(string path, Action onChanged, TimeSpan debounce) => EmptyDisposable.Instance;
        public Task<string> ResolveAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult(path);
        public Task<bool> ExistsAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult(files.ContainsKey(path));
        public Task<byte[]> ReadAsync(string path, long maxBytes, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _reads);
            if (!files.TryGetValue(path, out var data)) throw new IOException("not found");
            return Task.FromResult(data);
        }
        public Task WriteAsync(string path, byte[] bytes, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CreateFileAsync(string path, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CreateDirectoryAsync(string path, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RenameAsync(string path, string newPath, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteAsync(string path, bool isDirectory, CancellationToken cancellationToken = default) => Task.CompletedTask;

        private sealed class EmptyDisposable : IDisposable
        {
            public static readonly EmptyDisposable Instance = new();
            public void Dispose() { }
        }
    }
}
