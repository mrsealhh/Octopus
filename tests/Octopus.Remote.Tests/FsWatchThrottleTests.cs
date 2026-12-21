using Octopus.Remote.Client;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;
using Xunit;

namespace Octopus.Remote.Tests;

public sealed class FsWatchThrottleTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    private static async Task<(RemoteHostService Service, RemoteHostClient Client, Action<IReadOnlyList<string>?> Emit)> ConnectAsync(
        string folder,
        CancellationToken cancellationToken)
    {
        var workspace = new WatchableStubWorkspace();
        using var hostIdentity = DeviceIdentity.Create();
        using var clientIdentity = DeviceIdentity.Create();
        var peerStore = new PairedPeerStore(null);
        peerStore.Add(clientIdentity.PublicKey, new DeviceDescription("Laptop", DeviceKind.Desktop));

        var hello = new HelloMessage
        {
            Protocol = RemoteProtocol.Version,
            MinProtocol = RemoteProtocol.Version,
            MaxProtocol = RemoteProtocol.LatestVersion,
            AppVersion = "1.0.0-test",
            Capabilities = [RemoteMethods.CapabilityWorkspace],
        };

        var service = new RemoteHostService(
            hostIdentity,
            () => new DeviceDescription("Host", DeviceKind.Desktop),
            peerStore,
            workspace,
            hello);

        var (clientEnd, hostEnd) = InMemoryTransport.CreatePair();
        _ = service.ServeAsync(hostEnd);

        var client = await RemoteHostClient.ConnectAsync(
            clientEnd,
            clientIdentity,
            new DeviceDescription("Laptop", DeviceKind.Desktop),
            PeerExpectation.Paired(hostIdentity.PublicKey),
            hello,
            cancellationToken: cancellationToken).WaitAsync(Limit, cancellationToken);

        return (service, client, paths => workspace.Emit(folder, paths));
    }

    [Fact]
    public async Task FsWatch_throttles_bursts_and_coalesces_changed_paths()
    {
        const string folder = "/srv/project";
        var ct = TestContext.Current.CancellationToken;
        var (service, client, emit) = await ConnectAsync(folder, ct);
        await using var _ = service;
        await using var __ = client;

        var batches = new List<IReadOnlyList<string>?>();
        client.FolderPathsChanged += (watched, paths) =>
        {
            if (watched == folder)
            {
                lock (batches) batches.Add(paths);
            }
        };

        await client.WatchFolderAsync(folder, ct);

        // Emit a burst of 20 rapid changes across two files within a single throttle window.
        emit(["/srv/project/a.cs"]);
        for (var i = 0; i < 19; i++)
        {
            emit([i % 2 == 0 ? "/srv/project/a.cs" : "/srv/project/b.cs"]);
        }

        // Trailing flush runs after ~500ms; wait until both a.cs and b.cs have arrived across batches.
        var deadline = DateTime.UtcNow + Limit;
        while (DateTime.UtcNow < deadline)
        {
            lock (batches)
            {
                var seen = batches.Where(b => b is not null).SelectMany(b => b!).ToHashSet(StringComparer.Ordinal);
                if (seen.Contains("/srv/project/a.cs") && seen.Contains("/srv/project/b.cs"))
                    break;
            }
            await Task.Delay(30, ct);
        }

        await Task.Delay(150, ct);
        lock (batches)
        {
            Assert.InRange(batches.Count, 1, 3);
            var seen = batches.Where(b => b is not null).SelectMany(b => b!).ToHashSet(StringComparer.Ordinal);
            Assert.Contains("/srv/project/a.cs", seen);
            Assert.Contains("/srv/project/b.cs", seen);
        }

        await client.UnwatchFolderAsync(folder, ct);
    }

    [Fact]
    public async Task FsWatch_degrades_changed_paths_to_null_on_overflow()
    {
        const string folder = "/srv/overflow";
        var ct = TestContext.Current.CancellationToken;
        var (service, client, emit) = await ConnectAsync(folder, ct);
        await using var _ = service;
        await using var __ = client;

        var batches = new List<IReadOnlyList<string>?>();
        client.FolderPathsChanged += (watched, paths) =>
        {
            if (watched == folder)
            {
                lock (batches) batches.Add(paths);
            }
        };

        await client.WatchFolderAsync(folder, ct);

        // First trigger consumes leading edge; next 70 unique files overflow the 64-path cap on the trailing batch.
        emit(["/srv/overflow/init.cs"]);
        var manyPaths = Enumerable.Range(0, 70).Select(i => $"/srv/overflow/file-{i}.cs").ToArray();
        emit(manyPaths);

        var deadline = DateTime.UtcNow + Limit;
        while (DateTime.UtcNow < deadline)
        {
            lock (batches)
            {
                if (batches.Count >= 2 && batches.Any(b => b is null))
                    break;
            }
            await Task.Delay(30, ct);
        }

        lock (batches)
        {
            Assert.Contains(batches, b => b is null);
        }

        await client.UnwatchFolderAsync(folder, ct);
    }

    private sealed class WatchableStubWorkspace : IHostWorkspace
    {
        private readonly Dictionary<string, List<Action<IReadOnlyList<string>?>>> _watchers = new(StringComparer.Ordinal);

        public HostInfoMessage Info { get; } = new() { Name = "Host", Os = "linux", AppVersion = "1.0.0-test", Home = "/srv" };
        public event Action? Changed { add { } remove { } }
        public event Action<ItemMessage>? ItemChanged { add { } remove { } }

        public void Emit(string folder, IReadOnlyList<string>? paths)
        {
            List<Action<IReadOnlyList<string>?>> snapshot;
            lock (_watchers)
            {
                if (!_watchers.TryGetValue(folder, out var list) || list.Count == 0) return;
                snapshot = [.. list];
            }
            foreach (var callback in snapshot) callback(paths);
        }

        public Task<IReadOnlyList<ProjectMessage>> ListProjectsAsync() => Task.FromResult<IReadOnlyList<ProjectMessage>>([]);
        public Task<ProjectMessage> CreateProjectAsync(CreateProjectMessage request) => throw new NotSupportedException();
        public Task<IReadOnlyList<ItemMessage>> ListItemsAsync(string projectId) => Task.FromResult<IReadOnlyList<ItemMessage>>([]);
        public Task<ItemMessage> CreateItemAsync(CreateItemMessage request) => throw new NotSupportedException();
        public Task RemoveItemAsync(string itemId) => Task.CompletedTask;
        public Task RenameItemAsync(string itemId, string? title) => Task.CompletedTask;
        public Task<IReadOnlyList<AgentMessage>> ListAgentsAsync() => Task.FromResult<IReadOnlyList<AgentMessage>>([]);
        public Task<ISessionAttachment> AttachAsync(string itemId, int columns, int rows, bool nativeSnapshot, bool claimSize, ISessionSink sink) => throw new NotSupportedException();
        public Task RestartAsync(string itemId) => Task.CompletedTask;
        public Task<string> ResolveAsync(string path) => Task.FromResult(path);
        public Task<IReadOnlyList<FileEntryMessage>> ListAsync(string directory) => Task.FromResult<IReadOnlyList<FileEntryMessage>>([]);
        public Task<bool> ExistsAsync(string path) => Task.FromResult(true);
        public Task<(byte[] Data, long Size)> ReadAsync(string path, long offset, int length) => Task.FromResult((Array.Empty<byte>(), 0L));
        public Task WriteAsync(string path, string upload, byte[] data, bool last) => Task.CompletedTask;
        public Task CreateFileAsync(string path) => Task.CompletedTask;
        public Task CreateDirectoryAsync(string path) => Task.CompletedTask;
        public Task RenameAsync(string path, string newPath) => Task.CompletedTask;
        public Task DeleteAsync(string path, bool isDirectory) => Task.CompletedTask;
        public Task<IDisposable> WatchAsync(string folder, Action changed) => WatchAsync(folder, _ => changed());

        public Task<IDisposable> WatchAsync(string folder, Action<IReadOnlyList<string>?> changedWithPaths)
        {
            lock (_watchers)
            {
                if (!_watchers.TryGetValue(folder, out var list))
                {
                    list = [];
                    _watchers[folder] = list;
                }
                list.Add(changedWithPaths);
            }
            return Task.FromResult<IDisposable>(new Subscription(_watchers, folder, changedWithPaths));
        }

        public Task<BrowseFolderResultMessage> BrowseFolderAsync(BrowseFolderMessage request) => Task.FromResult(new BrowseFolderResultMessage());
        public Task<string> BrowseCreateDirectoryAsync(CreateBrowseFolderMessage request) => Task.FromResult("/srv");
        public Task<string> GitAsync(string method, string arguments) => Task.FromResult("{}");

        private sealed class Subscription(
            Dictionary<string, List<Action<IReadOnlyList<string>?>>> watchers,
            string folder,
            Action<IReadOnlyList<string>?> callback) : IDisposable
        {
            public void Dispose()
            {
                lock (watchers)
                {
                    if (watchers.TryGetValue(folder, out var list))
                        list.Remove(callback);
                }
            }
        }
    }
}
