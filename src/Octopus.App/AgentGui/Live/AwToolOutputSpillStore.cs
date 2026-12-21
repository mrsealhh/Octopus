using System.Collections.Concurrent;
using System.Text;
using System.Threading.Channels;
using Octopus.App.Common.Abstractions;

namespace Octopus.App.AgentGui.Live;

/// <summary>
/// Session/turn-scoped temporary disk spill store for tool outputs that exceed the inline timeline cap.
/// Keeps UI memory bounded while preserving full un-truncated payloads until the owning bridge/tab is disposed.
/// Writes are offloaded onto a background sequential worker (coalescing rapid snapshot overwrites and consecutive
/// chunk appends) so streaming large tool outputs never blocks the UI thread, while <see cref="ReadAll"/> and
/// <see cref="FlushPendingForPath"/> synchronize any pending writes.
/// </summary>
public sealed class AwToolOutputSpillStore : IDisposable
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);
    private static readonly ConcurrentDictionary<string, AwToolOutputSpillStore> PathOwners = new(StringComparer.Ordinal);

    private readonly Lock _gate = new();
    private readonly string _rootDirectory;
    private readonly Channel<SpillOp> _ops = Channel.CreateUnbounded<SpillOp>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = false,
    });
    private readonly ConcurrentDictionary<string, string> _latestSnapshots = new(StringComparer.Ordinal);
    private readonly HashSet<string> _ownedPaths = new(StringComparer.Ordinal);
    private Task? _writerTask;
    private long _enqueuedSeq;
    private long _completedSeq;
    private bool _directoryCreated;
    private bool _disposed;

    /// <summary>Default maximum characters read from a spilled payload during bounded reads to guard against OOM.</summary>
    public const int DefaultMaxBoundedReadChars = 4 * 1024 * 1024;

    public AwToolOutputSpillStore(string? rootDirectory = null)
    {
        _rootDirectory = string.IsNullOrWhiteSpace(rootDirectory)
            ? Path.Combine(Path.GetTempPath(), "octopus-timeline-spill", Guid.NewGuid().ToString("N"))
            : rootDirectory;
    }

    public string RootDirectory => _rootDirectory;

    /// <summary>Queues a snapshot write for a named spill payload and returns its full path without blocking the UI thread.</summary>
    public string? WriteSnapshot(string key, string content)
    {
        if (string.IsNullOrEmpty(content))
        {
            return null;
        }

        string path;
        lock (_gate)
        {
            if (_disposed)
            {
                return null;
            }

            path = ComputeFilePath(key);
            _ownedPaths.Add(path);
            PathOwners[path] = this;
            _latestSnapshots[path] = content;
            _enqueuedSeq++;
            EnsureWriterStartedLocked();
            _ops.Writer.TryWrite(new SpillOp(SpillOpKind.Snapshot, path, null, null, _enqueuedSeq));
        }

        return path;
    }

    /// <summary>
    /// Queues incremental chunk appends to a spill payload on disk. When spilling for the first time,
    /// writes <paramref name="initialPrefix"/> before appending <paramref name="chunks"/>.
    /// </summary>
    public string? AppendChunks(string key, string? initialPrefix, IReadOnlyList<string> chunks, bool separateWithNewline = true)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        if (chunks.Count == 0 && string.IsNullOrEmpty(initialPrefix))
        {
            return null;
        }

        var copiedChunks = chunks.Count > 0 ? chunks.ToArray() : null;
        string path;
        lock (_gate)
        {
            if (_disposed)
            {
                return null;
            }

            path = ComputeFilePath(key);
            _ownedPaths.Add(path);
            PathOwners[path] = this;
            _enqueuedSeq++;
            EnsureWriterStartedLocked();
            _ops.Writer.TryWrite(new SpillOp(
                SpillOpKind.Append,
                path,
                initialPrefix,
                copiedChunks,
                _enqueuedSeq,
                SeparateWithNewline: separateWithNewline));
        }

        return path;
    }

    /// <summary>Flushes any queued background writes for <paramref name="path"/> if owned by an active spill store.</summary>
    public static void FlushPendingForPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        if (PathOwners.TryGetValue(path, out var owner))
        {
            owner.FlushPending();
        }
    }

    /// <summary>Reads a previously spilled payload from disk, flushing any queued background writes first.</summary>
    public static string? ReadAll(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        if (PathOwners.TryGetValue(path, out var owner))
        {
            owner.FlushPending();
        }

        try
        {
            return File.Exists(path) ? File.ReadAllText(path, Utf8NoBom) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Asynchronously flushes any queued writes and reads a previously spilled payload off the caller thread.</summary>
    public static async Task<string?> ReadAllAsync(string? path, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        if (PathOwners.TryGetValue(path, out var owner))
        {
            await owner.FlushPendingAsync().ConfigureAwait(false);
        }

        try
        {
            return File.Exists(path)
                ? await File.ReadAllTextAsync(path, Utf8NoBom, cancellationToken).ConfigureAwait(false)
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Asynchronously flushes any queued writes and reads at most <paramref name="maxChars"/> characters from a
    /// spilled payload without loading multi-hundred-MB files entirely into memory.
    /// </summary>
    public static async Task<(string? Content, bool Truncated)> ReadBoundedAsync(
        string? path,
        int maxChars = DefaultMaxBoundedReadChars,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path) || maxChars <= 0)
        {
            return (null, false);
        }

        if (PathOwners.TryGetValue(path, out var owner))
        {
            await owner.FlushPendingAsync().ConfigureAwait(false);
        }

        try
        {
            if (!File.Exists(path))
            {
                return (null, false);
            }

            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                bufferSize: 16 * 1024,
                useAsync: true);
            using var reader = new StreamReader(stream, Utf8NoBom, detectEncodingFromByteOrderMarks: true);
            var sb = new StringBuilder(Math.Min(maxChars, 64 * 1024));
            var buffer = new char[Math.Min(16 * 1024, maxChars + 1)];
            var totalRead = 0;
            while (totalRead <= maxChars)
            {
                var toRead = Math.Min(buffer.Length, maxChars + 1 - totalRead);
                var read = await reader.ReadAsync(buffer.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                var keep = Math.Min(read, maxChars - totalRead);
                if (keep > 0)
                {
                    sb.Append(buffer, 0, keep);
                }

                totalRead += read;
            }

            var truncated = totalRead > maxChars;
            if (truncated && sb.Length > 0 && char.IsHighSurrogate(sb[^1]))
            {
                sb.Length -= 1;
            }

            return (sb.ToString(), truncated);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, false);
        }
    }

    /// <summary>Waits until all writes queued before this call have finished hitting disk.</summary>
    public void FlushPending() => FlushPendingAsync().GetAwaiter().GetResult();

    /// <summary>Asynchronously completes once all writes queued before this call have hit disk.</summary>
    public Task FlushPendingAsync()
    {
        long target;
        lock (_gate)
        {
            if (_disposed)
            {
                return Task.CompletedTask;
            }

            target = _enqueuedSeq;
            if (Volatile.Read(ref _completedSeq) >= target || _writerTask is null)
            {
                return Task.CompletedTask;
            }
        }

        var wait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (_disposed || Volatile.Read(ref _completedSeq) >= target)
            {
                return Task.CompletedTask;
            }

            if (!_ops.Writer.TryWrite(new SpillOp(SpillOpKind.Fence, string.Empty, null, null, target, wait)))
            {
                return Task.CompletedTask;
            }
        }

        return wait.Task;
    }

    private void EnsureWriterStartedLocked()
    {
        _writerTask ??= Task.Run(DrainWritesAsync);
    }

    private async Task DrainWritesAsync()
    {
        SpillOp? lookahead = null;
        try
        {
            while (true)
            {
                SpillOp op;
                if (lookahead.HasValue)
                {
                    op = lookahead.Value;
                    lookahead = null;
                }
                else if (!_ops.Reader.TryRead(out op))
                {
                    if (!await _ops.Reader.WaitToReadAsync().ConfigureAwait(false))
                    {
                        break;
                    }

                    continue;
                }

                if (op.Kind == SpillOpKind.Fence)
                {
                    op.Fence?.TrySetResult();
                    continue;
                }

                if (Volatile.Read(ref _disposed))
                {
                    Volatile.Write(ref _completedSeq, op.Seq);
                    continue;
                }

                var lastSeq = op.Seq;
                try
                {
                    EnsureDirectoryCreated();
                    if (op.Kind == SpillOpKind.Snapshot)
                    {
                        if (_latestSnapshots.TryRemove(op.Path, out var latest))
                        {
                            File.WriteAllText(op.Path, latest, Utf8NoBom);
                        }
                    }
                    else if (op.Kind == SpillOpKind.Append)
                    {
                        var exists = File.Exists(op.Path);
                        using var stream = new FileStream(
                            op.Path,
                            exists ? FileMode.Append : FileMode.Create,
                            FileAccess.Write,
                            FileShare.ReadWrite);
                        using var writer = new StreamWriter(stream, Utf8NoBom);
                        var hasPrior = exists && stream.Length > 0;
                        WriteAppendOp(writer, op, fileAlreadyExisted: exists, ref hasPrior);

                        // Coalesce consecutive Append ops for the same path into a single open/write/close.
                        while (!Volatile.Read(ref _disposed) && _ops.Reader.TryRead(out var next))
                        {
                            if (next.Kind == SpillOpKind.Append && string.Equals(next.Path, op.Path, StringComparison.Ordinal))
                            {
                                WriteAppendOp(writer, next, fileAlreadyExisted: true, ref hasPrior);
                                lastSeq = next.Seq;
                                continue;
                            }

                            lookahead = next;
                            break;
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
                finally
                {
                    Volatile.Write(ref _completedSeq, lastSeq);
                }
            }
        }
        finally
        {
            if (lookahead is { Kind: SpillOpKind.Fence } pendingFence)
            {
                pendingFence.Fence?.TrySetResult();
            }

            while (_ops.Reader.TryRead(out var leftover))
            {
                leftover.Fence?.TrySetResult();
            }
        }
    }

    private static void WriteAppendOp(StreamWriter writer, SpillOp op, bool fileAlreadyExisted, ref bool hasPrior)
    {
        if (!fileAlreadyExisted && !string.IsNullOrEmpty(op.InitialPrefix))
        {
            writer.Write(op.InitialPrefix);
            hasPrior = true;
        }

        if (op.Chunks is { Length: > 0 } chunks)
        {
            for (var i = 0; i < chunks.Length; i++)
            {
                if (hasPrior && op.SeparateWithNewline)
                {
                    writer.Write('\n');
                }

                writer.Write(chunks[i]);
                hasPrior = true;
            }
        }
    }

    private void EnsureDirectoryCreated()
    {
        if (Volatile.Read(ref _directoryCreated))
        {
            return;
        }

        Directory.CreateDirectory(_rootDirectory);
        Volatile.Write(ref _directoryCreated, true);
    }

    private string ComputeFilePath(string key) => Path.Combine(_rootDirectory, SanitizeFileName(key));

    private static string SanitizeFileName(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return "payload.log";
        }

        Span<char> buffer = stackalloc char[Math.Min(key.Length, 96)];
        var len = 0;
        foreach (var c in key)
        {
            if (len >= buffer.Length)
            {
                break;
            }

            buffer[len++] = char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_';
        }

        var trimmed = buffer[..len].Trim('.');
        return trimmed.IsEmpty ? "payload.log" : new string(trimmed);
    }

    public void Dispose()
    {
        Task? writer;
        List<string> paths;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _ops.Writer.TryComplete();
            writer = _writerTask;
            paths = [.. _ownedPaths];
            _ownedPaths.Clear();
        }

        foreach (var p in paths)
        {
            PathOwners.TryRemove(new KeyValuePair<string, AwToolOutputSpillStore>(p, this));
        }

        _latestSnapshots.Clear();

        var created = Volatile.Read(ref _directoryCreated);
        if (!created && writer is null)
        {
            return;
        }

        if (UiDispatcher.Current.CheckAccess())
        {
            var cleanupPath = _rootDirectory;
            if (created && Directory.Exists(_rootDirectory))
            {
                // O(1) same-volume rename hides spilled files immediately without blocking the UI thread on recursive unlink.
                var tombstoned = $"{_rootDirectory}.deleting-{Guid.NewGuid():N}";
                try
                {
                    Directory.Move(_rootDirectory, tombstoned);
                    cleanupPath = tombstoned;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }

            var rootDir = _rootDirectory;
            _ = Task.Run(async () =>
            {
                if (writer is not null)
                {
                    try
                    {
                        await writer.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
                    {
                    }
                }

                DeleteDirectorySafe(cleanupPath);
                if (!string.Equals(cleanupPath, rootDir, StringComparison.Ordinal))
                {
                    DeleteDirectorySafe(rootDir);
                }
            });
            return;
        }

        if (writer is not null)
        {
            try
            {
                writer.Wait(TimeSpan.FromSeconds(2));
            }
            catch (AggregateException)
            {
            }
        }

        if (created || Directory.Exists(_rootDirectory))
        {
            DeleteDirectorySafe(_rootDirectory);
        }
    }

    private static void DeleteDirectorySafe(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private enum SpillOpKind : byte
    {
        Snapshot,
        Append,
        Fence,
    }

    private readonly record struct SpillOp(
        SpillOpKind Kind,
        string Path,
        string? InitialPrefix,
        string[]? Chunks,
        long Seq,
        TaskCompletionSource? Fence = null,
        bool SeparateWithNewline = true);
}
