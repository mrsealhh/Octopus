using System.Threading.Channels;
using Octopus.Core.Terminals;
using Octopus.Remote.Host;
using Octopus.Terminal;

namespace Octopus.Runtime.Headless;

/// <summary>
/// Pure .NET headless PTY session backed by <see cref="ITerminalConnection"/> (MiniPty) and a 1 MiB circular output
/// byte ring buffer. Serves remote viewers using raw VT snapshots (<see cref="ISessionAttachment.IsNative"/> = false)
/// and incremental <c>resumeFrom</c> replay without requiring Avalonia, Skia, or <c>libghostty-vt</c>.
/// </summary>
public sealed class HeadlessTerminalSession : IAsyncDisposable
{
    public const int RingCapacity = 1024 * 1024; // 1 MiB history ring buffer

    private readonly Func<LaunchSpec> _planLaunch;
    private readonly ITerminalConnectionFactory _factory;
    private readonly Lock _gate = new();
    private readonly byte[] _ring = new byte[RingCapacity];
    private readonly List<Viewer> _viewers = [];
    private readonly HeadlessVtResponder _vtResponder;
    private ulong _position;
    private int _ringCount;
    private int _columns;
    private int _rows;
    private Viewer? _sizeOwner;
    private ITerminalConnection? _connection;
    private Channel<byte[]>? _writeQueue;
    private CancellationTokenSource? _readCts;
    private Task? _readTask;
    private Task? _writeTask;
    private bool _running;
    private int? _exitCode;
    private bool _disposed;

    public HeadlessTerminalSession(Func<LaunchSpec> planLaunch, ITerminalConnectionFactory factory, int columns, int rows)
    {
        _planLaunch = planLaunch;
        _factory = factory;
        _columns = Math.Clamp(columns, 10, 500);
        _rows = Math.Clamp(rows, 4, 200);
        _vtResponder = new HeadlessVtResponder(_columns, _rows);
    }

    public bool IsRunning
    {
        get { lock (_gate) return _running; }
    }

    public int? ExitCode
    {
        get { lock (_gate) return _exitCode; }
    }

    public event Action? StateChanged;

    public void EnsureStarted()
    {
        lock (_gate)
        {
            if (_disposed || _running) return;
            StartLocked();
        }
    }

    public async Task RestartAsync()
    {
        ITerminalConnection? oldConnection;
        Channel<byte[]>? oldWriteQueue;
        CancellationTokenSource? oldCts;
        Task? oldTask;
        Task? oldWriteTask;
        Viewer[] snapshotViewers;
        ulong resetPos;

        lock (_gate)
        {
            if (_disposed) return;
            oldConnection = _connection;
            oldWriteQueue = _writeQueue;
            oldCts = _readCts;
            oldTask = _readTask;
            oldWriteTask = _writeTask;
            _connection = null;
            _writeQueue = null;
            _readCts = null;
            _readTask = null;
            _writeTask = null;
            _running = false;
            _exitCode = null;
            _ringCount = 0;
            resetPos = _position;
            _position++;
            _vtResponder.Reset();
            snapshotViewers = [.. _viewers];
        }

        oldWriteQueue?.Writer.TryComplete();
        if (oldCts is not null)
        {
            await oldCts.CancelAsync().ConfigureAwait(false);
            oldCts.Dispose();
        }

        if (oldConnection is not null)
        {
            try { await oldConnection.DisposeAsync().ConfigureAwait(false); } catch { }
        }

        if (oldTask is not null)
        {
            try { await oldTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        }

        if (oldWriteTask is not null)
        {
            try { await oldWriteTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        }

        foreach (var viewer in snapshotViewers)
        {
            try { viewer.Sink.Reset(resetPos); } catch { }
        }

        lock (_gate)
        {
            if (!_disposed)
            {
                StartLocked();
            }
        }
        StateChanged?.Invoke();
    }

    public ISessionAttachment Attach(int columns, int rows, bool claimSize, ISessionSink sink, ulong? resumeFrom)
    {
        Viewer viewer;
        byte[] snapshot;
        bool resumed;
        ulong startPos;
        int actualCols;
        int actualRows;
        bool running;
        int? exitCode;
        bool ownsSize;

        lock (_gate)
        {
            if (!_running && _connection is null && !_disposed)
            {
                _columns = Math.Clamp(columns, 10, 500);
                _rows = Math.Clamp(rows, 4, 200);
                StartLocked();
            }

            viewer = new Viewer(this, sink);
            _viewers.Add(viewer);

            if (claimSize || _sizeOwner is null)
            {
                _sizeOwner = viewer;
                ApplyResizeLocked(columns, rows, notifyViewers: true);
            }

            ownsSize = ReferenceEquals(_sizeOwner, viewer);
            actualCols = _columns;
            actualRows = _rows;
            startPos = _position;
            running = _running;
            exitCode = _exitCode;

            var oldestPos = _position >= (ulong)_ringCount ? _position - (ulong)_ringCount : 0UL;
            if (resumeFrom is { } from && from >= oldestPos && from <= _position)
            {
                var missed = (int)(_position - from);
                snapshot = ReadRingTailLocked(missed);
                resumed = true;
            }
            else
            {
                snapshot = ReadRingTailLocked(_ringCount);
                resumed = false;
            }
        }

        return new Attachment(this, viewer, startPos, snapshot, resumed, actualCols, actualRows, running, exitCode, ownsSize);
    }

    public async ValueTask DisposeAsync()
    {
        ITerminalConnection? connection;
        Channel<byte[]>? writeQueue;
        CancellationTokenSource? cts;
        Task? readTask;
        Task? writeTask;

        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _running = false;
            connection = _connection;
            writeQueue = _writeQueue;
            cts = _readCts;
            readTask = _readTask;
            writeTask = _writeTask;
            _connection = null;
            _writeQueue = null;
            _readCts = null;
            _readTask = null;
            _writeTask = null;
            _viewers.Clear();
            _sizeOwner = null;
        }

        writeQueue?.Writer.TryComplete();
        if (cts is not null)
        {
            await cts.CancelAsync().ConfigureAwait(false);
            cts.Dispose();
        }

        if (connection is not null)
        {
            try { await connection.DisposeAsync().ConfigureAwait(false); } catch { }
        }

        if (readTask is not null)
        {
            try { await readTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        }

        if (writeTask is not null)
        {
            try { await writeTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        }
    }

    private void StartLocked()
    {
        var spec = _planLaunch();
        var connection = _factory.Start(spec, _columns, _rows);
        var writeQueue = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        });
        var cts = new CancellationTokenSource();
        _connection = connection;
        _writeQueue = writeQueue;
        _readCts = cts;
        _running = true;
        _exitCode = null;
        _vtResponder.Resize(_columns, _rows);
        _vtResponder.Reset();
        _writeTask = Task.Run(() => PumpInputAsync(connection, writeQueue, cts.Token));
        _readTask = Task.Run(() => PumpOutputAsync(connection, writeQueue, cts.Token));
    }

    private static async Task PumpInputAsync(
        ITerminalConnection connection,
        Channel<byte[]> writeQueue,
        CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var payload in writeQueue.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                if (payload.Length == 0) continue;
                await connection.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
    }

    private async Task PumpOutputAsync(
        ITerminalConnection connection,
        Channel<byte[]> writeQueue,
        CancellationToken cancellationToken)
    {
        int? exitCode = null;
        try
        {
            await foreach (var chunk in connection.ReadOutputAsync(cancellationToken).ConfigureAwait(false))
            {
                if (chunk.IsEmpty) continue;
                var span = chunk.Span;
                List<byte[]>? replies = null;
                lock (_gate)
                {
                    if (!ReferenceEquals(_connection, connection)) return;
                    var pos = _position;
                    WriteRingLocked(span);
                    _vtResponder.Process(span, reply =>
                    {
                        replies ??= [];
                        replies.Add(reply);
                    });
                    foreach (var viewer in _viewers)
                    {
                        try { viewer.Sink.Output(pos, span); } catch { }
                    }
                }
                if (replies is not null)
                {
                    foreach (var reply in replies)
                    {
                        writeQueue.Writer.TryWrite(reply);
                    }
                }
            }

            try
            {
                var exit = await connection.Exited.WaitAsync(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
                exitCode = exit.ExitCode;
            }
            catch
            {
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch
        {
        }

        Viewer[] viewers;
        lock (_gate)
        {
            if (!ReferenceEquals(_connection, connection)) return;
            _running = false;
            _exitCode = exitCode;
            viewers = [.. _viewers];
        }

        foreach (var viewer in viewers)
        {
            try { viewer.Sink.Exited(exitCode); } catch { }
        }
        StateChanged?.Invoke();
    }

    private void WriteRingLocked(ReadOnlySpan<byte> data)
    {
        if (data.Length >= RingCapacity)
        {
            var tail = data[^RingCapacity..];
            tail.CopyTo(_ring);
            _position += (ulong)data.Length;
            _ringCount = RingCapacity;
            return;
        }

        var writeOffset = (int)(_position % RingCapacity);
        var firstPart = Math.Min(data.Length, RingCapacity - writeOffset);
        data[..firstPart].CopyTo(_ring.AsSpan(writeOffset, firstPart));
        var remaining = data.Length - firstPart;
        if (remaining > 0)
        {
            data[firstPart..].CopyTo(_ring.AsSpan(0, remaining));
        }

        _position += (ulong)data.Length;
        _ringCount = Math.Min(RingCapacity, _ringCount + data.Length);
    }

    private byte[] ReadRingTailLocked(int count)
    {
        if (count <= 0) return [];
        count = Math.Min(count, _ringCount);
        var result = new byte[count];
        var startPos = _position - (ulong)count;
        var readOffset = (int)(startPos % RingCapacity);
        var firstPart = Math.Min(count, RingCapacity - readOffset);
        _ring.AsSpan(readOffset, firstPart).CopyTo(result.AsSpan(0, firstPart));
        var remaining = count - firstPart;
        if (remaining > 0)
        {
            _ring.AsSpan(0, remaining).CopyTo(result.AsSpan(firstPart, remaining));
        }
        return result;
    }

    private bool ApplyResizeLocked(int columns, int rows, bool notifyViewers)
    {
        var clampedCols = Math.Clamp(columns, 10, 500);
        var clampedRows = Math.Clamp(rows, 4, 200);
        if (clampedCols == _columns && clampedRows == _rows) return false;
        _columns = clampedCols;
        _rows = clampedRows;
        _vtResponder.Resize(clampedCols, clampedRows);
        var conn = _connection;
        if (conn is not null)
        {
            _ = conn.ResizeAsync(clampedCols, clampedRows, 0, 0).AsTask();
        }
        if (notifyViewers)
        {
            var pos = _position;
            _position++;
            foreach (var v in _viewers)
            {
                try { v.Sink.Resized(pos, clampedCols, clampedRows); } catch { }
            }
        }
        return true;
    }

    private void SendInput(ReadOnlySpan<byte> bytes)
    {
        Channel<byte[]>? writeQueue;
        lock (_gate) writeQueue = _writeQueue;
        if (writeQueue is null || bytes.IsEmpty) return;
        writeQueue.Writer.TryWrite(bytes.ToArray());
    }

    private (bool Applied, int Columns, int Rows) ResizeFromViewer(Viewer viewer, int columns, int rows, bool claim)
    {
        lock (_gate)
        {
            if (claim || _sizeOwner is null) _sizeOwner = viewer;
            if (!ReferenceEquals(_sizeOwner, viewer))
            {
                return (false, _columns, _rows);
            }
            ApplyResizeLocked(columns, rows, notifyViewers: true);
            return (true, _columns, _rows);
        }
    }

    private (int Columns, int Rows) ReleaseSizeFromViewer(Viewer viewer)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_sizeOwner, viewer))
            {
                _sizeOwner = _viewers.FirstOrDefault(v => !ReferenceEquals(v, viewer));
            }
            return (_columns, _rows);
        }
    }

    private void DetachViewer(Viewer viewer)
    {
        lock (_gate)
        {
            _viewers.Remove(viewer);
            if (ReferenceEquals(_sizeOwner, viewer))
            {
                _sizeOwner = _viewers.FirstOrDefault();
            }
        }
    }

    private sealed class Viewer(HeadlessTerminalSession session, ISessionSink sink)
    {
        public HeadlessTerminalSession Session { get; } = session;
        public ISessionSink Sink { get; } = sink;
    }

    private sealed class Attachment(
        HeadlessTerminalSession session,
        Viewer viewer,
        ulong position,
        byte[] snapshot,
        bool resumed,
        int columns,
        int rows,
        bool isRunning,
        int? exitCode,
        bool ownsSize) : ISessionAttachment
    {
        private byte[]? _snapshot = snapshot;
        private bool _disposed;

        public ulong Position { get; } = position;
        public bool IsNative => false;
        public int SnapshotLength { get; } = snapshot.Length;
        public bool Resumed { get; } = resumed;
        public int Columns { get; private set; } = columns;
        public int Rows { get; private set; } = rows;
        public string? Title => null;
        public bool IsRunning => session.IsRunning || isRunning;
        public int? ExitCode => session.ExitCode ?? exitCode;
        public bool OwnsSize { get; private set; } = ownsSize;

        public byte[] TakeSnapshot() => Interlocked.Exchange(ref _snapshot, null) ?? [];

        public void Input(ReadOnlySpan<byte> bytes) => session.SendInput(bytes);

        public (bool Applied, int Columns, int Rows) Resize(int cols, int r, bool claim)
        {
            var result = session.ResizeFromViewer(viewer, cols, r, claim);
            Columns = result.Columns;
            Rows = result.Rows;
            if (result.Applied) OwnsSize = true;
            return result;
        }

        public (int Columns, int Rows) ReleaseSize()
        {
            OwnsSize = false;
            var result = session.ReleaseSizeFromViewer(viewer);
            Columns = result.Columns;
            Rows = result.Rows;
            return result;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            session.DetachViewer(viewer);
        }
    }
}

/// <summary>Thread-safe registry of running <see cref="HeadlessTerminalSession"/> instances keyed by item id.</summary>
public sealed class HeadlessTerminalRegistry : IAsyncDisposable
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, HeadlessTerminalSession> _sessions = new(StringComparer.Ordinal);

    public int Count
    {
        get { lock (_gate) return _sessions.Count; }
    }

    public int ActiveCount
    {
        get { lock (_gate) return _sessions.Values.Count(static s => s.IsRunning); }
    }

    public HeadlessTerminalSession? Find(string itemId)
    {
        lock (_gate) return _sessions.GetValueOrDefault(itemId);
    }

    public HeadlessTerminalSession GetOrCreate(
        string itemId,
        Func<LaunchSpec> planLaunch,
        ITerminalConnectionFactory factory,
        int columns,
        int rows)
    {
        lock (_gate)
        {
            if (_sessions.TryGetValue(itemId, out var existing))
            {
                return existing;
            }
            var session = new HeadlessTerminalSession(planLaunch, factory, columns, rows);
            _sessions[itemId] = session;
            return session;
        }
    }

    public async Task CloseAsync(string itemId)
    {
        HeadlessTerminalSession? session;
        lock (_gate)
        {
            if (!_sessions.Remove(itemId, out session)) return;
        }
        await session.DisposeAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        HeadlessTerminalSession[] all;
        lock (_gate)
        {
            all = [.. _sessions.Values];
            _sessions.Clear();
        }
        foreach (var session in all)
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }
    }
}
