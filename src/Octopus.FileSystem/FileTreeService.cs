using System.IO.Enumeration;
using Octopus.Platform;

namespace Octopus.FileSystem;

/// <summary>Lists directories with <see cref="Directory"/> and watches a tree with <see cref="FileSystemWatcher"/>.</summary>
public sealed class FileTreeService(ITrashService? trash = null) : IFileTreeService
{
    public async Task CreateFileAsync(string path, CancellationToken cancellationToken = default) =>
        await Task.Run(() =>
        {
            EnsureFree(path);
            using (File.Create(path))
            {
            }
        }, cancellationToken);

    public async Task CreateDirectoryAsync(string path, CancellationToken cancellationToken = default) =>
        await Task.Run(() =>
        {
            EnsureFree(path);
            Directory.CreateDirectory(path);
        }, cancellationToken);

    public async Task RenameAsync(string path, string newPath, CancellationToken cancellationToken = default) =>
        await Task.Run(() =>
        {
            var isDirectory = Directory.Exists(path);
            // A name that differs only in case is the same entry on a case-insensitive disk: it is moved through a temporary name.
            if (string.Equals(path, newPath, StringComparison.OrdinalIgnoreCase) && !string.Equals(path, newPath, StringComparison.Ordinal))
            {
                var temporary = path + ".octopus-rename";
                EnsureFree(temporary);
                Move(path, temporary, isDirectory);
                path = temporary;
            }
            else
            {
                EnsureFree(newPath);
            }
            Move(path, newPath, isDirectory);
        }, cancellationToken);

    public async Task DeleteAsync(string path, bool isDirectory, CancellationToken cancellationToken = default) =>
        await Task.Run(() =>
        {
            if (trash is not null && trash.MoveToTrash(path)) return;
            if (isDirectory) Directory.Delete(path, recursive: true);
            else File.Delete(path);
        }, cancellationToken);

    public Task<bool> ExistsAsync(string path, CancellationToken cancellationToken = default) =>
        Task.Run(() => File.Exists(path) || Directory.Exists(path), cancellationToken);

    public Task<IReadOnlyList<FileEntry>?> ListDirectoryAsync(string directory, CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<FileEntry>?>(() => Directory.Exists(directory) ? List(directory) : null, cancellationToken);

    public async Task WriteStreamAsync(
        string path,
        Stream content,
        long length,
        IProgress<long>? bytesWritten = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        var tempPath = path + ".octopus-" + Guid.NewGuid().ToString("N") + ".tmp";
        const int bufferSize = 128 * 1024;
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(bufferSize);
        long written = 0;
        var committed = false;
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                BufferSize = bufferSize,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
                PreallocationSize = length > 0 ? length : 0,
            };
            await using (var destination = new FileStream(tempPath, options))
            {
                while (true)
                {
                    var read = await content.ReadAsync(buffer.AsMemory(0, bufferSize), cancellationToken).ConfigureAwait(false);
                    if (read == 0) break;
                    await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    written += read;
                    bytesWritten?.Report(written);
                }
                if (written == 0) bytesWritten?.Report(0);
                await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            if (!OperatingSystem.IsWindows() && File.Exists(path))
            {
                try { File.SetUnixFileMode(tempPath, File.GetUnixFileMode(path)); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            if (OperatingSystem.IsWindows() && File.Exists(path))
            {
                try
                {
                    var attributes = File.GetAttributes(path);
                    if (attributes.HasFlag(FileAttributes.ReadOnly))
                    {
                        File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            File.Move(tempPath, path, overwrite: true);
            committed = true;
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
            if (!committed)
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private static void EnsureFree(string path)
    {
        if (File.Exists(path) || Directory.Exists(path))
        {
            throw new IOException($"The name is taken: {Path.GetFileName(path)}");
        }
    }

    private static void Move(string from, string to, bool isDirectory)
    {
        if (isDirectory) Directory.Move(from, to);
        else File.Move(from, to);
    }

    private static readonly EnumerationOptions ListOptions = new() { AttributesToSkip = 0, IgnoreInaccessible = true };

    public IReadOnlyList<FileEntry> List(string directory)
    {
        try
        {
            // The enumerator's own entry data: whether an entry is a folder comes with the directory read itself, without
            // a FileInfo (and its lookup) per entry. A link to a folder is listed as a folder: expanding it reads the
            // target once; the tree is lazy, so a cycle only costs the depth the person opens.
            var entries = new FileSystemEnumerable<FileEntry?>(directory, static (ref FileSystemEntry e) =>
            {
                var isDirectory = e.IsDirectory;
                if (isDirectory && e.FileName is ".git") return null;
                var name = e.FileName.ToString();
                return new FileEntry(name, e.ToFullPath(), isDirectory, name.StartsWith('.') || e.IsHidden);
            }, ListOptions)
                .OfType<FileEntry>()
                .ToList();
            entries.Sort(static (a, b) =>
                a.IsDirectory != b.IsDirectory ? (a.IsDirectory ? -1 : 1) : NaturalStringComparer.Instance.Compare(a.Name, b.Name));
            return entries;
        }
        catch (Exception)
        {
            return [];
        }
    }

    public IDisposable Watch(string root, Action<string> onChanged) => new TreeWatcher(root, onChanged);

    public IDisposable WatchChanges(string root, Action onAnyChange, TimeSpan debounce) => new ChangeWatcher(root, onAnyChange, debounce);

    public IDisposable WatchChanges(string root, Action<bool> onChanged, TimeSpan debounce) =>
        new ChangeWatcher(root, static () => { }, debounce, onTypedChange: onChanged);

    public IDisposable WatchChanges(string root, Action<IReadOnlyList<string>, bool> onChanged, TimeSpan debounce) =>
        new ChangeWatcher(root, static () => { }, debounce, onPathChanges: onChanged);

    public IDisposable WatchFile(string path, Action onChanged, TimeSpan debounce)
    {
        var full = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(full);
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        if (directory is null) return new CompositeWatcher([]);
        return new ChangeWatcher(directory, onChanged, debounce, recursive: false,
            filter: changed => string.Equals(Path.GetFullPath(changed), full, comparison));
    }

    public IDisposable WatchGitDirectory(string gitDirectory, string? commonDirectory, Action onChanged, TimeSpan debounce)
    {
        var watchers = new List<IDisposable>();
        var directories = new List<string> { gitDirectory };
        if (commonDirectory is not null && !string.Equals(Path.GetFullPath(commonDirectory), Path.GetFullPath(gitDirectory), StringComparison.Ordinal))
        {
            directories.Add(commonDirectory);
        }
        foreach (var directory in directories)
        {
            var root = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            // HEAD, index (git writes index.lock and renames it) and packed-refs sit right in the directory; the refs below it.
            watchers.Add(new ChangeWatcher(root, onChanged, debounce, recursive: false, filter: path =>
                Path.GetFileName(path) is "HEAD" or "index" or "packed-refs"));
            var refs = Path.Combine(root, "refs");
            if (Directory.Exists(refs))
            {
                watchers.Add(new ChangeWatcher(refs, onChanged, debounce, recursive: true, filter: path => !path.EndsWith(".lock", StringComparison.Ordinal)));
            }
        }
        return new CompositeWatcher(watchers);
    }

    private sealed class CompositeWatcher(IReadOnlyList<IDisposable> parts) : IDisposable
    {
        public void Dispose()
        {
            foreach (var part in parts) part.Dispose();
        }
    }
}
