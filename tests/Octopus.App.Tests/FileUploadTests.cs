#pragma warning disable xUnit1051
using System.Collections.Concurrent;
using System.Text;
using Avalonia.Headless.XUnit;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Explorer.Files;
using Octopus.App.Services;
using Octopus.FileSystem;
using Octopus.Platform;
using Octopus.Remote.Client;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;
using Octopus.Terminal.Avalonia;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// End-to-end tests for Issue #275: streaming remote &amp; local uploads, recursive folders, conflict resolution,
/// cancellation without leftover temporary files, and file-tree upload entry points.
/// </summary>
public class FileUploadTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task Local_recursive_upload_preserves_nested_and_empty_directories()
    {
        var sourceRoot = Directory.CreateTempSubdirectory("octopus-up-src-").FullName;
        var targetRoot = Directory.CreateTempSubdirectory("octopus-up-dst-").FullName;
        try
        {
            var folder = Path.Combine(sourceRoot, "assets");
            Directory.CreateDirectory(Path.Combine(folder, "images"));
            Directory.CreateDirectory(Path.Combine(folder, "empty-dir"));
            await File.WriteAllTextAsync(Path.Combine(folder, "readme.md"), "hello");
            await File.WriteAllBytesAsync(Path.Combine(folder, "images", "logo.bin"), [1, 2, 3, 4, 5]);

            var service = new FileUploadService();
            var tree = new FileTreeService();
            var result = await service.UploadAsync(
                [folder],
                targetRoot,
                tree,
                isRemote: false,
                (_, _, _) => Task.FromResult(new FileConflictDecision(FileConflictAction.Overwrite, false)));

            Assert.False(result.WasCancelled);
            Assert.Empty(result.Failures);
            Assert.Equal(2, result.UploadedCount);
            Assert.True(Directory.Exists(Path.Combine(targetRoot, "assets", "empty-dir")));
            Assert.Equal("hello", await File.ReadAllTextAsync(Path.Combine(targetRoot, "assets", "readme.md")));
            Assert.Equal([1, 2, 3, 4, 5], await File.ReadAllBytesAsync(Path.Combine(targetRoot, "assets", "images", "logo.bin")));
            Assert.Empty(Directory.GetFiles(targetRoot, "*.tmp", SearchOption.AllDirectories));
        }
        finally
        {
            Directory.Delete(sourceRoot, recursive: true);
            Directory.Delete(targetRoot, recursive: true);
        }
    }

    [Fact]
    public async Task Conflict_resolution_supports_overwrite_skip_rename_and_apply_to_all()
    {
        var sourceRoot = Directory.CreateTempSubdirectory("octopus-conf-src-").FullName;
        var targetRoot = Directory.CreateTempSubdirectory("octopus-conf-dst-").FullName;
        try
        {
            var srcA = Path.Combine(sourceRoot, "a.txt");
            var srcB = Path.Combine(sourceRoot, "b.txt");
            var srcC = Path.Combine(sourceRoot, "c.txt");
            await File.WriteAllTextAsync(srcA, "new-a");
            await File.WriteAllTextAsync(srcB, "new-b");
            await File.WriteAllTextAsync(srcC, "new-c");

            await File.WriteAllTextAsync(Path.Combine(targetRoot, "a.txt"), "old-a");
            await File.WriteAllTextAsync(Path.Combine(targetRoot, "b.txt"), "old-b");
            await File.WriteAllTextAsync(Path.Combine(targetRoot, "c.txt"), "old-c");

            var uploader = new FileUploadService();
            var tree = new FileTreeService();

            // 1. Skip a.txt, Rename b.txt, Overwrite c.txt
            var decisions = new Queue<FileConflictDecision>(
            [
                new(FileConflictAction.Skip, false),
                new(FileConflictAction.Rename, false),
                new(FileConflictAction.Overwrite, false),
            ]);
            var result = await uploader.UploadAsync(
                [srcA, srcB, srcC],
                targetRoot,
                tree,
                isRemote: false,
                (_, _, _) => Task.FromResult(decisions.Dequeue()));

            Assert.Equal(2, result.UploadedCount);
            Assert.Equal(1, result.SkippedCount);
            Assert.Equal("old-a", await File.ReadAllTextAsync(Path.Combine(targetRoot, "a.txt")));
            Assert.Equal("old-b", await File.ReadAllTextAsync(Path.Combine(targetRoot, "b.txt")));
            Assert.Equal("new-b", await File.ReadAllTextAsync(Path.Combine(targetRoot, "b (1).txt")));
            Assert.Equal("new-c", await File.ReadAllTextAsync(Path.Combine(targetRoot, "c.txt")));

            // 2. ApplyToAll asks only once for all remaining collisions
            var askCount = 0;
            var resultAll = await uploader.UploadAsync(
                [srcA, srcB, srcC],
                targetRoot,
                tree,
                isRemote: false,
                (_, _, hasMore) =>
                {
                    askCount++;
                    Assert.True(hasMore);
                    return Task.FromResult(new FileConflictDecision(FileConflictAction.Skip, ApplyToAll: true));
                });

            Assert.Equal(1, askCount);
            Assert.Equal(0, resultAll.UploadedCount);
            Assert.Equal(3, resultAll.SkippedCount);
        }
        finally
        {
            Directory.Delete(sourceRoot, recursive: true);
            Directory.Delete(targetRoot, recursive: true);
        }
    }

    [Fact]
    public async Task Local_self_copy_and_folder_into_descendant_are_refused()
    {
        var root = Directory.CreateTempSubdirectory("octopus-self-").FullName;
        try
        {
            var file = Path.Combine(root, "same.txt");
            var sub = Path.Combine(root, "sub");
            Directory.CreateDirectory(sub);
            await File.WriteAllTextAsync(file, "content");

            var uploader = new FileUploadService();
            var tree = new FileTreeService();

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                uploader.UploadAsync([file], root, tree, isRemote: false,
                    (_, _, _) => Task.FromResult(new FileConflictDecision(FileConflictAction.Overwrite, false))));

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                uploader.UploadAsync([root], sub, tree, isRemote: false,
                    (_, _, _) => Task.FromResult(new FileConflictDecision(FileConflictAction.Overwrite, false))));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Local_stream_write_cancellation_leaves_no_tmp_and_preserves_existing_file()
    {
        var root = Directory.CreateTempSubdirectory("octopus-cancel-local-").FullName;
        try
        {
            var target = Path.Combine(root, "data.bin");
            await File.WriteAllTextAsync(target, "original-intact");

            var tree = new FileTreeService();
            using var cts = new CancellationTokenSource();
            using var source = new CancellingStream(totalBytes: 2 * 1024 * 1024, cancelAfterBytes: 128 * 1024, cts);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                tree.WriteStreamAsync(target, source, source.Length, cancellationToken: cts.Token));

            Assert.Equal("original-intact", await File.ReadAllTextAsync(target));
            Assert.Single(Directory.GetFiles(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Remote_v2_stream_write_transfers_multi_megabyte_stream_and_cleans_up_on_cancel()
    {
        var hostDir = Directory.CreateTempSubdirectory("octopus-remote-stream-").FullName;
        try
        {
            var workspace = new DiskBackedFakeWorkspace(hostDir);
            using var hostIdentity = DeviceIdentity.Create();
            using var clientIdentity = DeviceIdentity.Create();
            var devices = new PairedPeerStore(null);
            devices.Add(clientIdentity.PublicKey, new DeviceDescription("Desktop", DeviceKind.Desktop));
            var service = new RemoteHostService(
                hostIdentity,
                () => new DeviceDescription("CloudHost", DeviceKind.Desktop),
                devices,
                workspace,
                new HelloMessage
                {
                    Protocol = RemoteProtocol.Version,
                    Capabilities = [RemoteMethods.CapabilityFileStream],
                });

            var (clientTransport, hostTransport) = InMemoryTransport.CreatePair();
            _ = service.ServeAsync(hostTransport);
            await using var client = await RemoteHostClient.ConnectAsync(
                clientTransport,
                clientIdentity,
                new DeviceDescription("Desktop", DeviceKind.Desktop),
                PeerExpectation.Paired(hostIdentity.PublicKey),
                new HelloMessage
                {
                    Protocol = RemoteProtocol.Version,
                    Capabilities = [RemoteMethods.CapabilityFileStream],
                }).WaitAsync(Limit);

            Assert.True(client.SupportsFileStream);

            // 1. Stream 2 MB with monotonic progress reporting
            const int size = 2 * 1024 * 1024;
            var payload = new byte[size];
            new Random(42).NextBytes(payload);
            var targetPath = Path.Combine(hostDir, "big.bin");
            var progressReports = new ConcurrentQueue<long>();
            var progress = new SyncProgress<long>(v => progressReports.Enqueue(v));

            using (var ms = new MemoryStream(payload, writable: false))
            {
                await client.WriteFileAsync(targetPath, ms, size, progress).WaitAsync(Limit);
            }

            Assert.True(File.Exists(targetPath));
            Assert.Equal(payload, await File.ReadAllBytesAsync(targetPath));
            Assert.Contains(size, progressReports);
            Assert.Empty(Directory.GetFiles(hostDir, "*.tmp"));

            // 2. Cancel mid-stream: host aborts and removes temp file without corrupting existing file
            var existing = Path.Combine(hostDir, "keep.bin");
            await File.WriteAllTextAsync(existing, "unchanged");
            using var cts = new CancellationTokenSource();
            using var cancelling = new CancellingStream(totalBytes: 2 * 1024 * 1024, cancelAfterBytes: 192 * 1024, cts);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                client.WriteFileAsync(existing, cancelling, cancelling.Length, cancellationToken: cts.Token));

            // Give the host a brief moment to process StreamEnd(1) and run AbortWriteAsync.
            var deadline = Environment.TickCount64 + 3000;
            while (workspace.AbortCalls == 0 && Environment.TickCount64 < deadline)
            {
                await Task.Delay(15);
            }

            Assert.True(workspace.AbortCalls >= 1, "Expected host to invoke AbortWriteAsync when client cancelled.");
            Assert.Equal("unchanged", await File.ReadAllTextAsync(existing));
            Assert.Empty(Directory.GetFiles(hostDir, "*.tmp"));

            // 3. Disallowed path is rejected upfront at FsWriteStream
            var outsidePath = Path.Combine(Path.GetTempPath(), "outside-" + Guid.NewGuid().ToString("N") + ".txt");
            using var small = new MemoryStream(Encoding.UTF8.GetBytes("nope"));
            await Assert.ThrowsAsync<RemoteException>(() =>
                client.WriteFileAsync(outsidePath, small, small.Length).WaitAsync(Limit));
            Assert.False(File.Exists(outsidePath));

            await service.DisposeAsync();
        }
        finally
        {
            Directory.Delete(hostDir, recursive: true);
        }
    }

    [Fact]
    public async Task Remote_v1_fallback_stream_write_supports_chunked_and_empty_files()
    {
        var hostDir = Directory.CreateTempSubdirectory("octopus-remote-v1-").FullName;
        try
        {
            var workspace = new DiskBackedFakeWorkspace(hostDir);
            using var hostIdentity = DeviceIdentity.Create();
            using var clientIdentity = DeviceIdentity.Create();
            var devices = new PairedPeerStore(null);
            devices.Add(clientIdentity.PublicKey, new DeviceDescription("Desktop", DeviceKind.Desktop));
            // Host without CapabilityFileStream forces v1 FsWrite chunked fallback.
            var service = new RemoteHostService(
                hostIdentity,
                () => new DeviceDescription("LegacyHost", DeviceKind.Desktop),
                devices,
                workspace,
                new HelloMessage { Protocol = RemoteProtocol.Version, Capabilities = [] });

            var (clientTransport, hostTransport) = InMemoryTransport.CreatePair();
            _ = service.ServeAsync(hostTransport);
            await using var client = await RemoteHostClient.ConnectAsync(
                clientTransport,
                clientIdentity,
                new DeviceDescription("Desktop", DeviceKind.Desktop),
                PeerExpectation.Paired(hostIdentity.PublicKey),
                new HelloMessage { Protocol = RemoteProtocol.Version, Capabilities = [RemoteMethods.CapabilityFileStream] }).WaitAsync(Limit);

            Assert.False(client.SupportsFileStream);

            var payload = new byte[RemoteMethods.FilePieceBytes + 12345];
            new Random(7).NextBytes(payload);
            var target = Path.Combine(hostDir, "chunked.bin");
            using (var ms = new MemoryStream(payload, writable: false))
            {
                await client.WriteFileAsync(target, ms, payload.Length).WaitAsync(Limit);
            }
            Assert.Equal(payload, await File.ReadAllBytesAsync(target));

            var empty = Path.Combine(hostDir, "empty.txt");
            using (var ms = new MemoryStream([], writable: false))
            {
                await client.WriteFileAsync(empty, ms, 0).WaitAsync(Limit);
            }
            Assert.True(File.Exists(empty));
            Assert.Empty(await File.ReadAllBytesAsync(empty));

            await service.DisposeAsync();
        }
        finally
        {
            Directory.Delete(hostDir, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task Context_menu_upload_commands_and_drop_target_resolution_work_for_folder_file_and_root()
    {
        var srcRoot = Directory.CreateTempSubdirectory("octopus-vm-src-").FullName;
        var projectRoot = Directory.CreateTempSubdirectory("octopus-vm-proj-").FullName;
        try
        {
            var sub = Path.Combine(projectRoot, "sub");
            Directory.CreateDirectory(sub);
            await File.WriteAllTextAsync(Path.Combine(projectRoot, "root.txt"), "r");
            await File.WriteAllTextAsync(Path.Combine(sub, "child.txt"), "c");

            var localFile1 = Path.Combine(srcRoot, "one.txt");
            var localFile2 = Path.Combine(srcRoot, "two.txt");
            await File.WriteAllTextAsync(localFile1, "1");
            await File.WriteAllTextAsync(localFile2, "2");

            var dialogs = (FakeDialogService)AppHost.Get<IDialogService>();
            var pickers = new FakePickerService { MultiFiles = [localFile1, localFile2] };
            var tree = new FileTreeViewModel(new FileTreeService(), AppHost.Get<IFileOpener>(), new PathComparer(ignoreCase: false), dialogs, pickers);
            tree.Load(projectRoot);

            var subNode = tree.Roots.Single(n => n.Name == "sub");
            var rootFile = tree.Roots.Single(n => n.Name == "root.txt");
            tree.EnsureLoaded(subNode);
            var childNode = subNode.Children.Single(n => n.Name == "child.txt");

            // Drop target resolution: folder -> folder, child file -> parent folder, root file/blank -> project root
            Assert.Equal(sub, tree.ResolveDropTarget(subNode)!.Value.TargetDirectory);
            Assert.Same(subNode, tree.ResolveDropTarget(subNode)!.Value.HighlightNode);
            Assert.Equal(sub, tree.ResolveDropTarget(childNode)!.Value.TargetDirectory);
            Assert.Same(subNode, tree.ResolveDropTarget(childNode)!.Value.HighlightNode);
            Assert.Equal(projectRoot, tree.ResolveDropTarget(rootFile)!.Value.TargetDirectory);
            Assert.Null(tree.ResolveDropTarget(rootFile)!.Value.HighlightNode);
            Assert.Equal(projectRoot, tree.ResolveDropTarget(null)!.Value.TargetDirectory);
            Assert.Null(tree.ResolveDropTarget(null)!.Value.HighlightNode);

            // Context menu multi-file upload into subfolder
            tree.ContextNode = subNode;
            await tree.UploadFilesHereCommand.ExecuteAsync(null);
            Assert.Equal("1", await File.ReadAllTextAsync(Path.Combine(sub, "one.txt")));
            Assert.Equal("2", await File.ReadAllTextAsync(Path.Combine(sub, "two.txt")));

            // Blank space upload (ContextNode == null) uploads into project root
            tree.ContextNode = null;
            await tree.UploadFilesHereCommand.ExecuteAsync(null);
            Assert.Equal("1", await File.ReadAllTextAsync(Path.Combine(projectRoot, "one.txt")));
            Assert.Equal("2", await File.ReadAllTextAsync(Path.Combine(projectRoot, "two.txt")));
        }
        finally
        {
            Directory.Delete(srcRoot, recursive: true);
            Directory.Delete(projectRoot, recursive: true);
        }
    }

    [Fact]
    public async Task Batch_upload_avoids_redundant_exists_roundtrips_for_new_and_existing_directories()
    {
        var sourceRoot = Directory.CreateTempSubdirectory("octopus-rtt-src-").FullName;
        var targetRoot = Directory.CreateTempSubdirectory("octopus-rtt-dst-").FullName;
        try
        {
            // 1. Fresh nested folder with 6 files and 2 subdirs: only 1 ExistsAsync for the top folder, 0 for children!
            var freshFolder = Path.Combine(sourceRoot, "fresh");
            Directory.CreateDirectory(Path.Combine(freshFolder, "nested", "deep"));
            for (var i = 0; i < 3; i++) await File.WriteAllTextAsync(Path.Combine(freshFolder, $"f{i}.txt"), $"v{i}");
            for (var i = 0; i < 3; i++) await File.WriteAllTextAsync(Path.Combine(freshFolder, "nested", "deep", $"d{i}.txt"), $"d{i}");

            var spyTree = new CountingFileTree(new FileTreeService());
            var uploader = new FileUploadService();

            var freshResult = await uploader.UploadAsync(
                [freshFolder],
                targetRoot,
                spyTree,
                isRemote: false,
                (_, _, _) => Task.FromResult(new FileConflictDecision(FileConflictAction.Overwrite, false)));

            Assert.Equal(6, freshResult.UploadedCount);
            Assert.Equal(1, spyTree.ExistsCalls); // only checked the top-level "fresh" directory
            Assert.Equal(3, spyTree.QuietCreateDirCalls);
            Assert.Equal(0, spyTree.ListCalls);

            // 2. Existing directory with 5 files (some colliding): 1 ListDirectoryAsync call, 0 ExistsAsync calls!
            var batchFiles = new List<string>();
            for (var i = 0; i < 5; i++)
            {
                var p = Path.Combine(sourceRoot, $"item{i}.txt");
                await File.WriteAllTextAsync(p, $"new-{i}");
                batchFiles.Add(p);
            }
            await File.WriteAllTextAsync(Path.Combine(targetRoot, "item0.txt"), "old-0");
            await File.WriteAllTextAsync(Path.Combine(targetRoot, "item1.txt"), "old-1");

            var spyTree2 = new CountingFileTree(new FileTreeService());
            var existingResult = await uploader.UploadAsync(
                batchFiles,
                targetRoot,
                spyTree2,
                isRemote: false,
                (_, _, _) => Task.FromResult(new FileConflictDecision(FileConflictAction.Rename, ApplyToAll: true)));

            Assert.Equal(5, existingResult.UploadedCount);
            Assert.Equal(1, spyTree2.ListCalls);
            Assert.Equal(0, spyTree2.ExistsCalls);
            Assert.Equal("new-0", await File.ReadAllTextAsync(Path.Combine(targetRoot, "item0 (1).txt")));
            Assert.Equal("new-1", await File.ReadAllTextAsync(Path.Combine(targetRoot, "item1 (1).txt")));
        }
        finally
        {
            Directory.Delete(sourceRoot, recursive: true);
            Directory.Delete(targetRoot, recursive: true);
        }
    }

    [Fact]
    public async Task Cancellation_during_plan_scan_returns_was_cancelled_without_throwing()
    {
        var sourceRoot = Directory.CreateTempSubdirectory("octopus-scan-cancel-src-").FullName;
        var targetRoot = Directory.CreateTempSubdirectory("octopus-scan-cancel-dst-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(sourceRoot, "a.txt"), "hello");
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            var uploader = new FileUploadService();
            var result = await uploader.UploadAsync(
                [sourceRoot],
                targetRoot,
                new FileTreeService(),
                isRemote: false,
                (_, _, _) => Task.FromResult(new FileConflictDecision(FileConflictAction.Overwrite, false)),
                cancellationToken: cts.Token);

            Assert.True(result.WasCancelled);
            Assert.Equal(0, result.UploadedCount);
            Assert.Empty(result.TopLevelTargetPaths);
            Assert.Empty(result.Failures);
        }
        finally
        {
            Directory.Delete(sourceRoot, recursive: true);
            Directory.Delete(targetRoot, recursive: true);
        }
    }

    [Fact]
    public async Task TopLevelTargetPaths_excludes_skipped_and_failed_items_and_remote_error_does_not_abort_batch()
    {
        var sourceRoot = Directory.CreateTempSubdirectory("octopus-top-src-").FullName;
        try
        {
            var skipFile = Path.Combine(sourceRoot, "skip.txt");
            var failFile = Path.Combine(sourceRoot, "fail.txt");
            var okFile = Path.Combine(sourceRoot, "ok.txt");
            var renameFile = Path.Combine(sourceRoot, "renamed.txt");
            await File.WriteAllTextAsync(skipFile, "s");
            await File.WriteAllTextAsync(failFile, "f");
            await File.WriteAllTextAsync(okFile, "o");
            await File.WriteAllTextAsync(renameFile, "r");

            var fakeRemote = new StubRemoteTree(
                existingEntries:
                [
                    new FileEntry("skip.txt", "/workspace/skip.txt", IsDirectory: false, IsHidden: false),
                    new FileEntry("renamed.txt", "/workspace/renamed.txt", IsDirectory: false, IsHidden: false),
                ],
                onWrite: path =>
                {
                    if (path.EndsWith("/fail.txt", StringComparison.Ordinal))
                    {
                        throw new IOException("Path is not allowed.", new RemoteException(RemoteMethods.NotAllowed, "Path is not allowed."));
                    }
                });

            var uploader = new FileUploadService();
            var result = await uploader.UploadAsync(
                [skipFile, failFile, okFile, renameFile],
                "/workspace",
                fakeRemote,
                isRemote: true,
                (name, _, _) => Task.FromResult(
                    name == "skip.txt"
                        ? new FileConflictDecision(FileConflictAction.Skip, false)
                        : new FileConflictDecision(FileConflictAction.Rename, false)));

            Assert.False(result.WasCancelled);
            Assert.Equal(2, result.UploadedCount);
            Assert.Equal(1, result.SkippedCount);
            Assert.Single(result.Failures);
            Assert.Equal(["/workspace/ok.txt", "/workspace/renamed (1).txt"], result.TopLevelTargetPaths);
        }
        finally
        {
            Directory.Delete(sourceRoot, recursive: true);
        }
    }

    [Fact]
    public async Task Windows_remote_target_paths_use_backslash_separator_and_parenting()
    {
        var sourceRoot = Directory.CreateTempSubdirectory("octopus-win-remote-").FullName;
        try
        {
            var folder = Path.Combine(sourceRoot, "proj");
            Directory.CreateDirectory(Path.Combine(folder, "sub"));
            var nestedFile = Path.Combine(folder, "sub", "app.cs");
            var topFile = Path.Combine(sourceRoot, "readme.md");
            await File.WriteAllTextAsync(nestedFile, "class C {}");
            await File.WriteAllTextAsync(topFile, "# hi");

            Assert.True(FileUploadService.IsWindowsPath(@"C:\Users\dev\workspace"));
            Assert.True(FileUploadService.IsWindowsPath(@"\\server\share\proj"));
            Assert.False(FileUploadService.IsWindowsPath("/home/dev/workspace"));

            var plan = FileUploadService.BuildPlan([folder, topFile], @"C:\Users\dev\workspace\", isRemote: true);
            Assert.Equal([@"C:\Users\dev\workspace\proj", @"C:\Users\dev\workspace\proj\sub"], plan.Directories.Select(d => d.Path).ToArray());
            Assert.Equal(
                [@"C:\Users\dev\workspace\proj\sub\app.cs", @"C:\Users\dev\workspace\readme.md"],
                plan.Files.Select(f => f.TargetPath).ToArray());
            Assert.Equal(@"C:\Users\dev\workspace", FileUploadService.ParentOf(@"C:\Users\dev\workspace\proj", isRemote: true, isRemoteWindows: true));
            Assert.Equal(@"C:\", FileUploadService.ParentOf(@"C:\proj", isRemote: true, isRemoteWindows: true));
            Assert.Equal(@"C:\a.txt", FileUploadService.Join(@"C:\", "a.txt", isRemote: true, isRemoteWindows: true));
        }
        finally
        {
            Directory.Delete(sourceRoot, recursive: true);
        }
    }

    [Fact]
    public async Task Recursive_upload_skips_file_symlinks()
    {
        var sourceRoot = Directory.CreateTempSubdirectory("octopus-sym-src-").FullName;
        var outsideRoot = Directory.CreateTempSubdirectory("octopus-sym-out-").FullName;
        var targetRoot = Directory.CreateTempSubdirectory("octopus-sym-dst-").FullName;
        try
        {
            var folder = Path.Combine(sourceRoot, "bundle");
            Directory.CreateDirectory(folder);
            await File.WriteAllTextAsync(Path.Combine(folder, "real.txt"), "safe");
            var secretPath = Path.Combine(outsideRoot, "secret.txt");
            await File.WriteAllTextAsync(secretPath, "do-not-upload");

            var linkPath = Path.Combine(folder, "link.txt");
            try
            {
                File.CreateSymbolicLink(linkPath, secretPath);
            }
            catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows())
            {
                return;
            }

            var uploader = new FileUploadService();
            var result = await uploader.UploadAsync(
                [folder],
                targetRoot,
                new FileTreeService(),
                isRemote: false,
                (_, _, _) => Task.FromResult(new FileConflictDecision(FileConflictAction.Overwrite, false)));

            Assert.Empty(result.Failures);
            Assert.Equal(1, result.UploadedCount);
            Assert.True(File.Exists(Path.Combine(targetRoot, "bundle", "real.txt")));
            Assert.False(File.Exists(Path.Combine(targetRoot, "bundle", "link.txt")));
        }
        finally
        {
            Directory.Delete(sourceRoot, recursive: true);
            Directory.Delete(outsideRoot, recursive: true);
            Directory.Delete(targetRoot, recursive: true);
        }
    }

    [Fact]
    public async Task File_vs_directory_collisions_report_clear_errors()
    {
        var sourceRoot = Directory.CreateTempSubdirectory("octopus-col-src-").FullName;
        var targetRoot = Directory.CreateTempSubdirectory("octopus-col-dst-").FullName;
        try
        {
            var srcFile = Path.Combine(sourceRoot, "same");
            var srcDir = Path.Combine(sourceRoot, "dirsame");
            await File.WriteAllTextAsync(srcFile, "file-data");
            Directory.CreateDirectory(srcDir);
            await File.WriteAllTextAsync(Path.Combine(srcDir, "inner.txt"), "inner");

            // Target has a directory named "same" and a file named "dirsame".
            Directory.CreateDirectory(Path.Combine(targetRoot, "same"));
            await File.WriteAllTextAsync(Path.Combine(targetRoot, "dirsame"), "existing-file");

            var uploader = new FileUploadService();
            var result = await uploader.UploadAsync(
                [srcFile, srcDir],
                targetRoot,
                new FileTreeService(),
                isRemote: false,
                (_, _, _) => Task.FromResult(new FileConflictDecision(FileConflictAction.Overwrite, false)));

            Assert.Equal(0, result.UploadedCount);
            Assert.Equal(0, result.CreatedDirectoryCount);
            Assert.Equal(2, result.Failures.Count);
            Assert.Empty(result.TopLevelTargetPaths);
            Assert.Equal("existing-file", await File.ReadAllTextAsync(Path.Combine(targetRoot, "dirsame")));
            Assert.True(Directory.Exists(Path.Combine(targetRoot, "same")));
        }
        finally
        {
            Directory.Delete(sourceRoot, recursive: true);
            Directory.Delete(targetRoot, recursive: true);
        }
    }

    [Fact]
    public void TerminalFileDrop_escapes_control_chars_and_powershell_subexpressions()
    {
        var unixEsc = TerminalFileDrop.FormatPath("/tmp/a\x1b[201~;rm -rf /", isWindows: false);
        Assert.StartsWith("$'", unixEsc, StringComparison.Ordinal);
        Assert.EndsWith("'", unixEsc, StringComparison.Ordinal);
        Assert.Contains("\\e", unixEsc, StringComparison.Ordinal);
        Assert.DoesNotContain("\x1b", unixEsc, StringComparison.Ordinal);

        var unixCtrl = TerminalFileDrop.FormatPath("/tmp/a\nb\rc\u0003d", isWindows: false);
        Assert.Equal(@"$'/tmp/a\nb\rc\x03d'", unixCtrl);
        Assert.All(unixCtrl, c => Assert.False(c < 0x20 || c == 0x7F));

        Assert.Equal("'/tmp/trailing\\'", TerminalFileDrop.FormatPath("/tmp/trailing\\", isWindows: false));
        Assert.Equal("'/tmp/a=b,c^d%e'", TerminalFileDrop.FormatPath("/tmp/a=b,c^d%e", isWindows: false));

        Assert.Equal(@"'C:\tmp\$(calc).txt'", TerminalFileDrop.FormatPath(@"C:\tmp\$(calc).txt", isWindows: true));
        Assert.Equal(@"'C:\tmp\it''s $(calc).txt'", TerminalFileDrop.FormatPath(@"C:\tmp\it's $(calc).txt", isWindows: true));

        var winCtrl = TerminalFileDrop.FormatPath("C:\\tmp\\a\u001b\r\n\u0003b.txt", isWindows: true);
        Assert.Equal(@"C:\tmp\ab.txt", winCtrl);
        Assert.All(winCtrl, c => Assert.False(c < 0x20 || c == 0x7F));
    }

    private sealed class StubRemoteTree(IReadOnlyList<FileEntry> existingEntries, Action<string>? onWrite = null) : IFileTreeService
    {
        private readonly HashSet<string> _written = new(StringComparer.Ordinal);

        public IReadOnlyList<FileEntry> List(string directory) => existingEntries;
        public IDisposable Watch(string root, Action<string> onChanged) => throw new NotSupportedException();
        public IDisposable WatchChanges(string root, Action onAnyChange, TimeSpan debounce) => throw new NotSupportedException();
        public IDisposable WatchGitDirectory(string gitDirectory, string? commonDirectory, Action onChanged, TimeSpan debounce) => throw new NotSupportedException();
        public IDisposable WatchFile(string path, Action onChanged, TimeSpan debounce) => throw new NotSupportedException();
        public Task CreateDirectoryQuietAsync(string path, CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> ExistsAsync(string path, CancellationToken ct = default) =>
            Task.FromResult(existingEntries.Any(e => string.Equals(e.FullPath, path, StringComparison.Ordinal)) || _written.Contains(path));
        public Task<IReadOnlyList<FileEntry>?> ListDirectoryAsync(string directory, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<FileEntry>?>(existingEntries);
        public Task WriteStreamAsync(string path, Stream content, long length, IProgress<long>? bytesWritten = null, CancellationToken ct = default)
        {
            onWrite?.Invoke(path);
            _written.Add(path);
            bytesWritten?.Report(length);
            return Task.CompletedTask;
        }
    }

    private sealed class CountingFileTree(IFileTreeService inner) : IFileTreeService
    {
        public int ExistsCalls;
        public int ListCalls;
        public int QuietCreateDirCalls;

        public IReadOnlyList<FileEntry> List(string directory) => inner.List(directory);
        public IDisposable Watch(string root, Action<string> onChanged) => inner.Watch(root, onChanged);
        public IDisposable WatchChanges(string root, Action onAnyChange, TimeSpan debounce) => inner.WatchChanges(root, onAnyChange, debounce);
        public IDisposable WatchGitDirectory(string gitDirectory, string? commonDirectory, Action onChanged, TimeSpan debounce) => inner.WatchGitDirectory(gitDirectory, commonDirectory, onChanged, debounce);
        public IDisposable WatchFile(string path, Action onChanged, TimeSpan debounce) => inner.WatchFile(path, onChanged, debounce);
        public Task CreateFileAsync(string path, CancellationToken ct = default) => inner.CreateFileAsync(path, ct);
        public Task CreateDirectoryAsync(string path, CancellationToken ct = default) => inner.CreateDirectoryAsync(path, ct);
        public Task CreateDirectoryQuietAsync(string path, CancellationToken ct = default) { Interlocked.Increment(ref QuietCreateDirCalls); return inner.CreateDirectoryQuietAsync(path, ct); }
        public Task RenameAsync(string path, string newPath, CancellationToken ct = default) => inner.RenameAsync(path, newPath, ct);
        public Task DeleteAsync(string path, bool isDirectory, CancellationToken ct = default) => inner.DeleteAsync(path, isDirectory, ct);
        public Task<bool> ExistsAsync(string path, CancellationToken ct = default) { Interlocked.Increment(ref ExistsCalls); return inner.ExistsAsync(path, ct); }
        public Task<IReadOnlyList<FileEntry>?> ListDirectoryAsync(string directory, CancellationToken ct = default) { Interlocked.Increment(ref ListCalls); return inner.ListDirectoryAsync(directory, ct); }
        public Task WriteStreamAsync(string path, Stream content, long length, IProgress<long>? bytesWritten = null, CancellationToken ct = default) => inner.WriteStreamAsync(path, content, length, bytesWritten, ct);
    }

    private sealed class SyncProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }

    private sealed class CancellingStream(long totalBytes, long cancelAfterBytes, CancellationTokenSource cts) : Stream
    {
        private long _position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => totalBytes;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_position >= cancelAfterBytes)
            {
                cts.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
                throw new OperationCanceledException();
            }
            var remaining = Math.Min(buffer.Length, (int)Math.Min(32 * 1024, totalBytes - _position));
            buffer.Span[..remaining].Fill(0xAB);
            _position += remaining;
            return ValueTask.FromResult(remaining);
        }
    }

    private sealed class DiskBackedFakeWorkspace(string allowedRoot) : IHostWorkspace
    {
        private readonly ConcurrentDictionary<string, FileStream> _writes = new(StringComparer.Ordinal);
        public int AbortCalls;

        public HostInfoMessage Info { get; } = new() { Name = "CloudHost" };
        public event Action? Changed { add { } remove { } }
        public event Action<ItemMessage>? ItemChanged { add { } remove { } }

        private string EnsureInside(string path)
        {
            var full = Path.GetFullPath(path);
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(allowedRoot));
            if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !string.Equals(full, root, StringComparison.Ordinal))
            {
                throw new RemoteException(RemoteMethods.NotAllowed, "Path is outside project root.");
            }
            return full;
        }

        public async Task WriteAsync(string path, string upload, byte[] data, bool last)
        {
            var full = EnsureInside(path);
            var tmp = full + ".octopus-" + upload + ".tmp";
            var stream = _writes.GetOrAdd(tmp, static p =>
            {
                var dir = Path.GetDirectoryName(p);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                return new FileStream(p, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            });
            if (data.Length > 0) await stream.WriteAsync(data);
            if (last && _writes.TryRemove(tmp, out var closing))
            {
                await closing.FlushAsync();
                await closing.DisposeAsync();
                File.Move(tmp, full, overwrite: true);
            }
        }

        public async Task AbortWriteAsync(string path, string upload)
        {
            Interlocked.Increment(ref AbortCalls);
            var full = EnsureInside(path);
            var tmp = full + ".octopus-" + upload + ".tmp";
            if (_writes.TryRemove(tmp, out var stream))
            {
                try { await stream.DisposeAsync(); } catch { }
            }
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }

        public Task<IReadOnlyList<ProjectMessage>> ListProjectsAsync() => Task.FromResult<IReadOnlyList<ProjectMessage>>([]);
        public Task<ProjectMessage> CreateProjectAsync(CreateProjectMessage request) => throw new NotSupportedException();
        public Task<ProjectIconMessage?> GetProjectIconAsync(string projectId) => Task.FromResult<ProjectIconMessage?>(null);
        public Task<IReadOnlyList<AgentMessage>> ListAgentsAsync() => Task.FromResult<IReadOnlyList<AgentMessage>>([]);
        public Task<IReadOnlyList<ItemMessage>> ListItemsAsync(string projectId) => Task.FromResult<IReadOnlyList<ItemMessage>>([]);
        public Task<ItemMessage> CreateItemAsync(CreateItemMessage request) => throw new NotSupportedException();
        public Task RemoveItemAsync(string itemId) => throw new NotSupportedException();
        public Task RenameItemAsync(string itemId, string? name) => throw new NotSupportedException();
        public Task<ISessionAttachment> AttachAsync(string itemId, int columns, int rows, bool nativeSnapshot, bool claimSize, ISessionSink sink) => throw new NotSupportedException();
        public Task RestartAsync(string itemId) => throw new NotSupportedException();
        public Task<string> ResolveAsync(string path) => Task.FromResult(EnsureInside(path));
        public Task<IReadOnlyList<FileEntryMessage>> ListAsync(string directory) => Task.FromResult<IReadOnlyList<FileEntryMessage>>([]);
        public Task<bool> ExistsAsync(string path) => Task.FromResult(File.Exists(EnsureInside(path)) || Directory.Exists(EnsureInside(path)));
        public Task<(byte[] Data, long Size)> ReadAsync(string path, long offset, int length) => throw new NotSupportedException();
        public Task CreateFileAsync(string path) => throw new NotSupportedException();
        public Task CreateDirectoryAsync(string path) { Directory.CreateDirectory(EnsureInside(path)); return Task.CompletedTask; }
        public Task RenameAsync(string path, string newPath) => throw new NotSupportedException();
        public Task DeleteAsync(string path, bool isDirectory) => throw new NotSupportedException();
        public Task<IDisposable> WatchAsync(string folder, Action changed) => Task.FromResult<IDisposable>(Noop.Instance);
        public Task<BrowseFolderResultMessage> BrowseFolderAsync(BrowseFolderMessage request) => throw new NotSupportedException();
        public Task<string> BrowseCreateDirectoryAsync(CreateBrowseFolderMessage request) => throw new NotSupportedException();
        public Task<string> GitAsync(string method, string arguments) => throw new NotSupportedException();

        private sealed class Noop : IDisposable
        {
            public static readonly Noop Instance = new();
            public void Dispose() { }
        }
    }
}
