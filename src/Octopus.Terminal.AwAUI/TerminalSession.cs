using System.Text;
using System.Threading.Channels;
using AwA.Arc.Terminal;
using AwAUI.Threading;
using AwAUI.UI;
using Octopus.Core.Terminals;
using Octopus.Terminal.AwAUI.CommandBlocks;
using Octopus.Terminal.AwAUI.InlineImages;

namespace Octopus.Terminal.AwAUI;

/// <summary>
/// Tracks an exclusive collaboration submission on one live terminal link so disposal knows whether a bracketed
/// paste was accepted by the PTY without a matching submit write.
/// </summary>
public interface ICollabSubmissionScope : IDisposable
{
    /// <summary>Records that a bracketed paste payload was accepted by the PTY before the final submit.</summary>
    void MarkPasteLanded();

    /// <summary>Records that the final submit write was accepted by the PTY.</summary>
    void MarkCommitted();
}

/// <summary>
/// Active recovery state on a live terminal link after a bracketed collaboration paste was cancelled or aborted
/// before submit. Automated collaboration submissions stay paused on this link until the user explicitly confirms
/// the terminal input is clean or the process restarts/exits.
/// </summary>
public sealed record TerminalPendingInputRecovery(long RecoveryId, long Generation);

/// <summary>
/// One terminal: a <see cref="TerminalCore"/> fed by a connection's output. One lock serialises every access to the
/// core. Events are raised on the UI dispatcher when attached. Effect callbacks run inside <c>Write</c>/<c>Resize</c>
/// under that lock, so they only queue work and never touch the core again.
/// </summary>
public sealed class TerminalSession : ITerminalEffects, IAsyncDisposable
{
    private readonly record struct WriteItem(byte[] Bytes, CollabWriteAck? Collab)
    {
        public TaskCompletionSource<bool>? Ack => Collab?.Ack;
        public bool TryBeginWrite() => Collab is null || Collab.TryBeginWrite();
        public void CancelDropped() => Collab?.CancelDropped();
    }

    private sealed class CollabWriteAck
    {
        private const int StatePending = 0;
        private const int StateStarted = 1;
        private const int StateCancelled = 2;

        private int _state;
        private readonly CancellationTokenRegistration _cancelReg;

        public TaskCompletionSource<bool> Ack { get; }

        public CollabWriteAck(TaskCompletionSource<bool> ack, CancellationToken callerCancellation)
        {
            Ack = ack;
            if (callerCancellation.CanBeCanceled)
            {
                _cancelReg = callerCancellation.Register(static state => ((CollabWriteAck)state!).TryCancelBeforeStart(), this);
            }
        }

        public bool TryBeginWrite()
        {
            var won = Interlocked.CompareExchange(ref _state, StateStarted, StatePending) == StatePending;
            _cancelReg.Dispose();
            return won;
        }

        public void TryCancelBeforeStart()
        {
            if (Interlocked.CompareExchange(ref _state, StateCancelled, StatePending) == StatePending)
            {
                Ack.TrySetResult(false);
            }
        }

        public void CancelDropped()
        {
            _cancelReg.Dispose();
            Ack.TrySetResult(false);
        }
    }

    private sealed class Link
    {
        private TerminalLaunch? _launch;

        public const int MaxTrackedManualTurns = 64;

        public required long Generation { get; init; }
        public required string LinkId { get; init; }
        public required long StartedAtMs { get; init; }
        public required ITerminalConnection Connection { get; init; }
        public TerminalLaunch? Launch { init => _launch = value; }
        public Channel<WriteItem> Writes { get; } = Channel.CreateUnbounded<WriteItem>(new UnboundedChannelOptions { SingleReader = true });
        public CancellationTokenSource Cancel { get; } = new();
        public Task? WriteLoop { get; set; }
        public Lock WriteGate { get; } = new();
        public bool CollabSubmissionHeld;
        public long RecoveryId;
        public List<byte[]> DeferredManualWrites { get; } = [];
        public bool HasManualInputSinceSubmit;
        public long NextTurnOrder;
        public Queue<long> PendingManualTurns { get; } = new();
        public long EvictedManualTurns;
        public volatile bool StopRequested;
        public TerminalSize? AppliedSize;
        public TaskCompletionSource ReadFinished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ReleaseLaunch() => Interlocked.Exchange(ref _launch, null)?.Dispose();
    }

    private sealed class CollabSubmissionScope(TerminalSession session, Link link) : ICollabSubmissionScope
    {
        private TerminalSession? _session = session;
        private Link? _link = link;
        private int _pasteLanded;
        private int _committed;

        public void MarkPasteLanded() => Volatile.Write(ref _pasteLanded, 1);

        public void MarkCommitted() => Volatile.Write(ref _committed, 1);

        public void Dispose()
        {
            var session = Interlocked.Exchange(ref _session, null);
            var link = Interlocked.Exchange(ref _link, null);
            if (session is not null && link is not null)
            {
                session.EndCollabSubmission(link, Volatile.Read(ref _pasteLanded) != 0, Volatile.Read(ref _committed) != 0);
            }
        }
    }

    private static long s_nextRecoveryId;

    private readonly Lock _gate = new();
    private readonly Action _flushAction;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly Func<string, TerminalLaunch?> _launchFactory;
    private LaunchSpec _spec;
    private readonly ITerminalConnectionFactory _factory;
    private long _lifecycleEpoch;
    private Task? _disposeTask;
    private Func<bool> _isVisible;
    private volatile IDispatcher? _dispatcher;
    private readonly List<ITerminalTap> _taps = [];
    private readonly TerminalInlineImageStore _inlineImages = new();
    private readonly TerminalInlineImageParser _inlineImageParser;
    private readonly TerminalCommandBlockStore _commandBlocks = new();
    private volatile bool _enableInlineImages = true;
    private volatile bool _enableShellIntegration = true;
    private TerminalHistoryRing? _history;
    private ulong _head;

    public const long MaxScrollbackBytes = 8L * 1024 * 1024;
    public const int MaxOsc52ClipboardBytes = 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly TimeSpan MinFrameInterval = TimeSpan.FromMilliseconds(16);
    private static readonly TimeSpan MaxRenderHold = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan HistoryIdleRetention = TimeSpan.FromSeconds(60);
    private const long SearchRefreshIntervalMs = 250;
    private long _clipboardWriteSeq;

    private readonly Lock _timerGate = new();
    private readonly int _scrollbackLines;
    private ColorScheme _initialScheme;
    private TerminalPalette _initialPalette;
    private TerminalSize _requested;
    private volatile object? _sizeOwner;
    private readonly List<object> _claims = [];
    private TerminalCore? _core;
    private TerminalSize _size;
    private long _packedSize;
    private long _packedPixelSize;
    private int _cellWidthPx;
    private int _cellHeightPx;
    private volatile Link? _link;
    private volatile bool _isRunning;
    private long _generation;
    private volatile string? _lastLinkId;
    private readonly List<string> _startedLinkIds = [];
    private InputModes _cachedInputModes = InputModes.Defaults;
    private int _inputModesDirty;
    private int _uiGateWaiters;
    private long _lastScrollbarOffset;
    private long _lastSearchUpdateTick;
    private int _searchDirty;
    private int _titlePostPending;
    private int _bellPostPending;
    private volatile bool _visible;
    private int _flushPending;
    private long _lastFlushTick;
    private Timer? _coalesceTimer;
    private Timer? _searchRefreshTimer;
    private Timer? _renderHoldTimer;
    private Timer? _historyIdleTimer;
    private volatile bool _renderHeld;
    private volatile bool _dirtyDuringHold;
    private volatile bool _dirtyWhileHidden;
    private volatile bool _disposed;

    public TerminalSession(LaunchSpec spec, ITerminalConnectionFactory factory, TerminalSize size,
        TerminalPalette palette, ColorScheme scheme, int scrollbackLines, Func<bool> isVisible, IDispatcher? dispatcher = null)
        : this(_ => new TerminalLaunch(spec), spec, factory, size, palette, scheme, scrollbackLines, isVisible, dispatcher)
    {
    }

    public TerminalSession(Func<string, TerminalLaunch?> launchFactory, ITerminalConnectionFactory factory, TerminalSize size,
        TerminalPalette palette, ColorScheme scheme, int scrollbackLines, Func<bool> isVisible, IDispatcher? dispatcher = null)
        : this(launchFactory, new LaunchSpec("", [], null, new Dictionary<string, string>()), factory, size, palette, scheme, scrollbackLines, isVisible, dispatcher)
    {
    }

    private TerminalSession(Func<string, TerminalLaunch?> launchFactory, LaunchSpec initialSpec, ITerminalConnectionFactory factory, TerminalSize size,
        TerminalPalette palette, ColorScheme scheme, int scrollbackLines, Func<bool> isVisible, IDispatcher? dispatcher)
    {
        _flushAction = Flush;
        _launchFactory = launchFactory;
        _spec = initialSpec;
        _factory = factory;
        _dispatcher = dispatcher ?? Reactive.CurrentThreadDispatcher ?? Reactive.DefaultDispatcher;
        SetSizeLocked(size);
        _initialPalette = palette;
        _initialScheme = scheme;
        _scrollbackLines = scrollbackLines;
        _isVisible = isVisible;
        _visible = isVisible();
        _inlineImageParser = new TerminalInlineImageParser(
            _inlineImages,
            GetCurrentCursorAnchorLocked,
            reply =>
            {
                if (!IsMirror && reply.Length > 0) Send(reply);
            });
    }

    /// <summary>Sets the UI dispatcher used to deliver UI-facing events (<see cref="FrameReady"/>, <see cref="TitleChanged"/>, <see cref="Bell"/>, <see cref="Exited"/>).</summary>
    public void SetDispatcher(IDispatcher? dispatcher) => _dispatcher = dispatcher;

    /// <summary>Inline images (Kitty graphics and iTerm2 OSC 1337) attached to this terminal session.</summary>
    public TerminalInlineImageStore InlineImages => _inlineImages;

    /// <summary>OSC 133 / 633 command blocks tracked for this session (empty when shell integration is unused).</summary>
    public TerminalCommandBlockStore CommandBlocks => _commandBlocks;

    /// <summary>When false, command block decorations and navigation are disabled.</summary>
    public bool EnableShellIntegration
    {
        get => _enableShellIntegration;
        set
        {
            if (_enableShellIntegration == value) return;
            _enableShellIntegration = value;
            RequestFlush();
        }
    }

    public string? ReadBlockOutput(long blockId)
    {
        var block = _commandBlocks.FindById(blockId);
        if (block is null) return null;
        return Read(core =>
        {
            var records = core.Commands.Records;
            if (records.Count > 0)
            {
                for (var i = records.Count - 1; i >= 0; i--)
                {
                    var rec = records[i];
                    if ((!string.IsNullOrWhiteSpace(block.CommandLine) && string.Equals(rec.CommandLine, block.CommandLine, StringComparison.Ordinal))
                        || (rec.ExitCode == block.ExitCode && rec.State == block.State))
                    {
                        var text = core.Commands.ReadOutput(rec);
                        if (!string.IsNullOrEmpty(text)) return text;
                    }
                }
            }
            return null;
        });
    }

    public bool RerunBlock(long blockId)
    {
        var block = _commandBlocks.FindById(blockId);
        if (block is null || string.IsNullOrWhiteSpace(block.CommandLine) || IsMirror) return false;
        Send(Encoding.UTF8.GetBytes(block.CommandLine + "\r"));
        return true;
    }

    public bool JumpToPreviousFailedCommand()
    {
        if (!_enableShellIntegration || !_commandBlocks.HasBlocks) return false;
        var topRow = Volatile.Read(ref _lastScrollbarOffset);
        var failed = _commandBlocks.FindPreviousFailedBlock(topRow);
        if (failed is null) return false;
        Use(c => c.ScrollViewport(ViewportScroll.ToRow(failed.PromptRow)));
        return true;
    }

    public bool JumpToPreviousPrompt()
    {
        if (!_enableShellIntegration || !_commandBlocks.HasBlocks) return false;
        var topRow = Volatile.Read(ref _lastScrollbarOffset);
        var prev = _commandBlocks.FindPreviousBlock(topRow);
        if (prev is not null)
        {
            Use(c => c.ScrollViewport(ViewportScroll.ToRow(prev.PromptRow)));
            return true;
        }
        Use(c => c.ScrollViewport(ViewportScroll.Prompts(-1)));
        return true;
    }

    public bool JumpToNextPrompt()
    {
        if (!_enableShellIntegration || !_commandBlocks.HasBlocks) return false;
        var topRow = Volatile.Read(ref _lastScrollbarOffset);
        var next = _commandBlocks.FindNextBlock(topRow);
        if (next is not null)
        {
            Use(c => c.ScrollViewport(ViewportScroll.ToRow(next.PromptRow)));
            return true;
        }
        Use(c => c.ScrollViewport(ViewportScroll.Prompts(1)));
        return true;
    }

    /// <summary>When false, incoming terminal output skips inline image scanning (zero overhead).</summary>
    public bool EnableInlineImages
    {
        get => _enableInlineImages;
        set
        {
            if (_enableInlineImages == value) return;
            _enableInlineImages = value;
            if (!value)
            {
                lock (_gate)
                {
                    _inlineImageParser.Reset();
                }
                _inlineImages.Clear();
            }
        }
    }

    /// <summary>A new frame is ready to show.</summary>
    public event Action<FrameSnapshot>? FrameReady;

    /// <summary>The program set a new window title.</summary>
    public event Action<string>? TitleChanged;

    /// <summary>The program rang the bell.</summary>
    public event Action? Bell;

    /// <summary>The program wrote text to the clipboard via OSC 52. Raised on the UI dispatcher.</summary>
    public event Action<string>? ClipboardWriteRequested;

    /// <summary>True when a clipboard write channel is available. Controls whether DA1 advertises OSC 52 (<c>;52</c>).</summary>
    public bool AdvertiseOsc52 { get; init; }

    /// <summary>Test hook overriding UI-thread dispatch for OSC 52 clipboard writes.</summary>
    internal Action<Action>? ClipboardWriteDispatcher { get; set; }

    /// <summary>The process ended and its output has been read to the end.</summary>
    public event Action<TerminalExit>? Exited;

    /// <summary>The process for a specific link generation ended and its output has been read to the end.</summary>
    public event Action<long, string, TerminalExit>? LinkExited;

    /// <summary>A live link was explicitly stopped before exiting on its own.</summary>
    public event Action<long, string>? LinkStopped;

    /// <summary>Pending cancelled-paste recovery state changed (entered or cleared).</summary>
    public event Action? PendingInputRecoveryChanged;

    /// <summary>True from <see cref="Start"/> until the process exits.</summary>
    public bool IsRunning
    {
        get => _isRunning;
        private set => _isRunning = value;
    }

    public long Generation => Volatile.Read(ref _generation);
    public string? CurrentLinkId => _link?.LinkId;
    public string? LastLinkId => _lastLinkId;

    public IReadOnlyList<string> SnapshotLinkIds()
    {
        lock (_gate)
        {
            return _startedLinkIds.Count == 0 ? [] : [.. _startedLinkIds];
        }
    }

    public long CurrentLinkStartedAtMs => _link?.StartedAtMs ?? 0;
    public LaunchSpec Spec => _spec;
    public string? Title => _title;
    private volatile string? _title;

    public TerminalExit? LastExit
    {
        get { lock (_gate) return _lastExit; }
        private set { lock (_gate) _lastExit = value; }
    }
    private TerminalExit? _lastExit;

    public bool IsMirror { get; init; }

    public void SetViewer(Func<bool>? isVisible)
    {
        _isVisible = isVisible ?? (static () => false);
        _visible = _isVisible();
        if (isVisible is not null && _visible) ForceFlush();
    }

    public void SetVisible(bool visible)
    {
        var wasVisible = _visible;
        _visible = visible;
        if (visible && !wasVisible && _dirtyWhileHidden) RequestFlush();
    }

    public IDisposable Tap(ITerminalTap tap, TerminalSnapshotFormat format, out TerminalTapStart start) =>
        Tap(tap, format, resumeFrom: null, out start);

    public IDisposable Tap(ITerminalTap tap, TerminalSnapshotFormat format, ulong? resumeFrom, out TerminalTapStart start)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed || _core is null, this);
            CancelHistoryIdleReleaseLocked();
            if (_history is null)
            {
                _history = new TerminalHistoryRing();
                _history.ResetTo(_head);
            }
            if (resumeFrom is { } from && _history.TryReadFrom(from, _head, out var missed))
            {
                foreach (var item in missed)
                {
                    switch (item.Kind)
                    {
                        case TerminalHistoryKind.Output:
                            tap.OnOutput(item.Position, item.Bytes);
                            break;
                        case TerminalHistoryKind.Resize:
                            tap.OnResize(item.Position, item.Size);
                            break;
                        case TerminalHistoryKind.Reset:
                            tap.OnReset(item.Position);
                            break;
                    }
                }
                start = new TerminalTapStart(from, format, [], _size, Title, Resumed: true);
                _taps.Add(tap);
                return new TapRegistration(this, tap);
            }

            var snapshot = format == TerminalSnapshotFormat.Native
                ? _core.EncodeSnapshot()
                : Encoding.UTF8.GetBytes(FormatVtSnapshotLocked(_core));
            start = new TerminalTapStart(_head, format, snapshot, _size, Title, Resumed: false);
            _taps.Add(tap);
        }
        return new TapRegistration(this, tap);
    }

    private string FormatVtSnapshotLocked(TerminalCore core)
    {
        var vt = core.FormatVt();
        var frame = core.CaptureFrame(force: true);
        _dirtyWhileHidden = true;
        if (frame is null || frame.Scrollbar.TotalRows <= frame.Scrollbar.VisibleRows)
        {
            return vt;
        }

        var trailingBlankRows = 0;
        for (var r = frame.Rows.Length - 1; r >= 0; r--)
        {
            var row = frame.Rows[r];
            if (row.Flags != RowFlags.None || Array.Exists(row.Cells, static c => c != 0UL))
            {
                break;
            }
            trailingBlankRows++;
        }
        if (trailingBlankRows <= 0)
        {
            return vt;
        }

        var (col, cursorRow) = core.Cursor;
        var cursorMarker = $"\u001b[{cursorRow + 1};{col + 1}H";
        var markerIndex = vt.LastIndexOf(cursorMarker, StringComparison.Ordinal);
        if (markerIndex < 0)
        {
            return vt;
        }

        var sb = new StringBuilder(vt.Length + (trailingBlankRows * 2));
        sb.Append(vt, 0, markerIndex);
        for (var i = 0; i < trailingBlankRows; i++)
        {
            sb.Append("\r\n");
        }
        sb.Append(vt, markerIndex, vt.Length - markerIndex);
        return sb.ToString();
    }

    public IDisposable TapLiveOutput(ITerminalTap tap)
    {
        ArgumentNullException.ThrowIfNull(tap);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _taps.Add(tap);
        }
        return new TapRegistration(this, tap);
    }

    public async Task<bool> HasRunningChildAsync()
    {
        if (!IsRunning) return false;
        if (IsMirror) return true;
        var name = await GetForegroundProcessNameAsync().ConfigureAwait(false);
        return !string.IsNullOrEmpty(name) && !SameProgram(name, _spec.FileName);
    }

    private static bool SameProgram(string running, string started)
    {
        static string Normalize(string s) => Path.GetFileNameWithoutExtension(s.Trim()).TrimStart('-').ToLowerInvariant();
        return Normalize(running) == Normalize(started);
    }

    private sealed class TapRegistration(TerminalSession session, ITerminalTap tap) : IDisposable
    {
        public void Dispose()
        {
            lock (session._gate)
            {
                session._taps.Remove(tap);
                if (session._taps.Count == 0 && !session._disposed && session._history is not null)
                {
                    session.ScheduleHistoryIdleReleaseLocked();
                }
            }
        }
    }

    private void ScheduleHistoryIdleReleaseLocked()
    {
        _historyIdleTimer ??= new Timer(static s => ((TerminalSession)s!).ReleaseIdleHistory(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _historyIdleTimer.Change(HistoryIdleRetention, Timeout.InfiniteTimeSpan);
    }

    private void CancelHistoryIdleReleaseLocked() =>
        _historyIdleTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

    private void ReleaseIdleHistory()
    {
        lock (_gate)
        {
            if (!_disposed && _taps.Count == 0)
            {
                _history = null;
            }
        }
    }

    public void Start()
    {
        if (!TryStart())
        {
            throw new InvalidOperationException("Terminal launch could not be planned.");
        }
    }

    public bool TryStart()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _core = TerminalCore.Create(Options(_size), this);
            _core.SetDefaultColors(_initialPalette, _initialScheme);
            _cachedInputModes = _core.ReadInputModes();
            _requested = _size;
        }
        try
        {
            if (StartLink(expectedEpoch: null, allowNullLaunch: true, out var abortedConnection))
            {
                return true;
            }
            if (abortedConnection is not null)
            {
                _ = abortedConnection.DisposeAsync().AsTask();
            }
            lock (_gate) { _core?.Dispose(); _core = null; }
            return false;
        }
        catch
        {
            lock (_gate) { _core?.Dispose(); _core = null; }
            throw;
        }
    }

    public async Task RestartAsync()
    {
        var opEpoch = Interlocked.Increment(ref _lifecycleEpoch);
        await _lifecycleGate.WaitAsync().ConfigureAwait(true);
        try
        {
            await StopLinkAsync().ConfigureAwait(true);
            lock (_gate)
            {
                if (_disposed || _core is null || Volatile.Read(ref _lifecycleEpoch) != opEpoch) return;
                _core.Reset();
                _core.SetDefaultColors(_initialPalette, _initialScheme);
                _cachedInputModes = _core.ReadInputModes();
                ClearResetStateLocked();
                _history?.AppendReset(_head);
                foreach (var tap in _taps) tap.OnReset(_head);
                _head++;
            }
            LastExit = null;
            var started = StartLink(expectedEpoch: opEpoch, allowNullLaunch: false, out var abortedConnection);
            if (abortedConnection is not null)
            {
                try { await abortedConnection.DisposeAsync().ConfigureAwait(false); } catch { }
            }
            if (!started) return;
            ForceFlush();
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public void ClearScreen()
    {
        Use(core =>
        {
            if (!core.IsParserGround) return;
            core.Clear(ClearTarget.All);
            ClearResetStateLocked();
            Volatile.Write(ref _searchDirty, 1);
        });
    }

    public T Read<T>(Func<TerminalCore, T> action, T fallback = default!)
    {
        Interlocked.Increment(ref _uiGateWaiters);
        try
        {
            lock (_gate) return _core is null ? fallback : action(_core);
        }
        finally
        {
            Interlocked.Decrement(ref _uiGateWaiters);
        }
    }

    public void Use(Action<TerminalCore> action)
    {
        Interlocked.Increment(ref _uiGateWaiters);
        try
        {
            lock (_gate)
            {
                if (_core is null) return;
                action(_core);
            }
        }
        finally
        {
            Interlocked.Decrement(ref _uiGateWaiters);
        }
        RequestFlush();
    }

    public InputModes CachedInputModes
    {
        get
        {
            if (Volatile.Read(ref _inputModesDirty) == 0) return _cachedInputModes;
            Interlocked.Increment(ref _uiGateWaiters);
            try
            {
                lock (_gate)
                {
                    if (_core is not null && Interlocked.Exchange(ref _inputModesDirty, 0) != 0)
                    {
                        _cachedInputModes = _core.ReadInputModes();
                    }
                    return _cachedInputModes;
                }
            }
            finally
            {
                Interlocked.Decrement(ref _uiGateWaiters);
            }
        }
    }

    public InputModes ReadInputModes() => Read(c => c.ReadInputModes(), InputModes.Defaults);

    public string ReadText() => Read(c => c.FormatPlainText(), string.Empty)!;

    public void SetSearch(string needle)
    {
        Use(c =>
        {
            if (needle.Length == 0) { c.EndSearch(); return; }
            var search = c.ActiveSearch ?? c.CreateSearch();
            if (search.Needle == needle) return;
            search.Needle = needle;
            search.Update();
            _lastSearchUpdateTick = Environment.TickCount64;
            Volatile.Write(ref _searchDirty, 0);
            if (search.TotalMatches > 0 && search.SelectedIndex is null) search.Next();
        });
    }

    public void SearchForward() => Use(c => { if (c.ActiveSearch is { TotalMatches: > 0 } s) s.Next(); });

    public void SearchBackward() => Use(c => { if (c.ActiveSearch is { TotalMatches: > 0 } s) s.Previous(); });

    public void Send(ReadOnlySpan<byte> bytes) => TrySend(bytes);

    public void Send(string text) => TrySend(text);

    public bool TrySend(ReadOnlySpan<byte> bytes) => TrySendManual(bytes.ToArray());

    public bool TrySend(string text) => TrySendManual(Encoding.UTF8.GetBytes(text));

    private bool TrySendManual(byte[] data)
    {
        var link = _link;
        if (_disposed || !_isRunning || link is null || link.Connection.Exited.IsCompleted) return false;
        lock (link.WriteGate)
        {
            if (_disposed || !_isRunning || !ReferenceEquals(_link, link) || link.Connection.Exited.IsCompleted) return false;
            if (link.CollabSubmissionHeld)
            {
                link.DeferredManualWrites.Add(data);
                return true;
            }
            if (!link.Writes.Writer.TryWrite(new WriteItem(data, null)))
            {
                return false;
            }
            RecordManualInputLocked(link, data);
            return true;
        }
    }

    private bool TrySendProtocolReply(ReadOnlySpan<byte> bytes)
    {
        var link = _link;
        if (_disposed || !_isRunning || link is null || link.Connection.Exited.IsCompleted) return false;
        return link.Writes.Writer.TryWrite(new WriteItem(bytes.ToArray(), null));
    }

    public bool TrySendCollabControl(string text, long expectedGeneration)
    {
        var link = _link;
        if (_disposed || !_isRunning || link is null || link.Generation != expectedGeneration || link.Connection.Exited.IsCompleted) return false;
        return link.Writes.Writer.TryWrite(new WriteItem(Encoding.UTF8.GetBytes(text), null));
    }

    public bool TryBeginCollabSubmission(long expectedGeneration, out ICollabSubmissionScope? scope)
    {
        var link = _link;
        if (_disposed || !_isRunning || link is null || link.Generation != expectedGeneration || link.Connection.Exited.IsCompleted)
        {
            scope = null;
            return false;
        }
        lock (link.WriteGate)
        {
            if (_disposed || !_isRunning || !ReferenceEquals(_link, link) || link.Generation != expectedGeneration || link.Connection.Exited.IsCompleted)
            {
                scope = null;
                return false;
            }
            if (link.CollabSubmissionHeld || link.RecoveryId != 0)
            {
                scope = null;
                return false;
            }
            link.CollabSubmissionHeld = true;
            scope = new CollabSubmissionScope(this, link);
            return true;
        }
    }

    private void EndCollabSubmission(Link link, bool pasteLanded, bool committed)
    {
        var recoveryChanged = false;
        lock (link.WriteGate)
        {
            if (!link.CollabSubmissionHeld) return;
            link.CollabSubmissionHeld = false;
            var live = !_disposed && _isRunning && ReferenceEquals(_link, link) && !link.Connection.Exited.IsCompleted;
            if (live && pasteLanded && !committed)
            {
                link.RecoveryId = Interlocked.Increment(ref s_nextRecoveryId);
                recoveryChanged = true;
            }
            if (live && link.DeferredManualWrites.Count > 0)
            {
                foreach (var data in link.DeferredManualWrites)
                {
                    if (link.Writes.Writer.TryWrite(new WriteItem(data, null)))
                    {
                        RecordManualInputLocked(link, data);
                    }
                }
            }
            link.DeferredManualWrites.Clear();
        }
        if (recoveryChanged)
        {
            PendingInputRecoveryChanged?.Invoke();
        }
    }

    public bool TryEnqueueCollabWrite(
        string text,
        long expectedGeneration,
        CancellationToken callerCancellation,
        out Task<bool> completion) =>
        TryEnqueueCollabWrite(text, expectedGeneration, callerCancellation, assignTurnOrder: false, out _, out completion);

    public bool TryEnqueueCollabWrite(
        string text,
        long expectedGeneration,
        CancellationToken callerCancellation,
        bool assignTurnOrder,
        out long turnOrder,
        out Task<bool> completion)
    {
        var link = _link;
        if (_disposed || !_isRunning || link is null || link.Generation != expectedGeneration || link.Connection.Exited.IsCompleted || callerCancellation.IsCancellationRequested)
        {
            turnOrder = 0;
            completion = Task.FromResult(false);
            return false;
        }
        lock (link.WriteGate)
        {
            if (_disposed || !_isRunning || !ReferenceEquals(_link, link) || link.Generation != expectedGeneration || link.Connection.Exited.IsCompleted || callerCancellation.IsCancellationRequested)
            {
                turnOrder = 0;
                completion = Task.FromResult(false);
                return false;
            }
            if (link.RecoveryId != 0)
            {
                turnOrder = 0;
                completion = Task.FromResult(false);
                return false;
            }
            var ack = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var item = new WriteItem(Encoding.UTF8.GetBytes(text), new CollabWriteAck(ack, callerCancellation));
            if (!link.Writes.Writer.TryWrite(item))
            {
                item.CancelDropped();
                turnOrder = 0;
                completion = Task.FromResult(false);
                return false;
            }
            turnOrder = assignTurnOrder ? ++link.NextTurnOrder : 0;
            completion = ack.Task;
            return true;
        }
    }

    public TerminalPendingInputRecovery? GetPendingInputRecovery()
    {
        var link = _link;
        if (_disposed || !_isRunning || link is null || link.Connection.Exited.IsCompleted) return null;
        lock (link.WriteGate)
        {
            if (_disposed || !_isRunning || !ReferenceEquals(_link, link) || link.Connection.Exited.IsCompleted) return null;
            return link.RecoveryId == 0 ? null : new TerminalPendingInputRecovery(link.RecoveryId, link.Generation);
        }
    }

    public bool MarkInputClean() => MarkInputCleanCore(expectedRecoveryId: null);

    public bool MarkInputClean(long expectedRecoveryId) => MarkInputCleanCore(expectedRecoveryId);

    private bool MarkInputCleanCore(long? expectedRecoveryId)
    {
        var link = _link;
        if (_disposed || !_isRunning || link is null || link.Connection.Exited.IsCompleted) return false;
        var changed = false;
        lock (link.WriteGate)
        {
            if (_disposed || !_isRunning || !ReferenceEquals(_link, link) || link.Connection.Exited.IsCompleted) return false;
            if (link.RecoveryId == 0) return false;
            if (expectedRecoveryId is { } id && link.RecoveryId != id) return false;
            link.RecoveryId = 0;
            changed = true;
        }
        if (changed) PendingInputRecoveryChanged?.Invoke();
        return changed;
    }

    private static bool ClearRecoveryState(Link link)
    {
        lock (link.WriteGate)
        {
            link.DeferredManualWrites.Clear();
            if (link.RecoveryId == 0) return false;
            link.RecoveryId = 0;
            return true;
        }
    }

    public void DrainManualTurns(long expectedGeneration, ref List<long>? target, out long evictedCount)
    {
        var link = _link;
        if (link is null || link.Generation != expectedGeneration)
        {
            evictedCount = 0;
            return;
        }
        lock (link.WriteGate)
        {
            if (link.Generation != expectedGeneration)
            {
                evictedCount = 0;
                return;
            }
            evictedCount = link.EvictedManualTurns;
            link.EvictedManualTurns = 0;
            if (link.PendingManualTurns.Count == 0) return;
            target ??= [with(capacity: link.PendingManualTurns.Count)];
            while (link.PendingManualTurns.Count > 0)
            {
                target.Add(link.PendingManualTurns.Dequeue());
            }
        }
    }

    public bool TryConsumeLeadingManualTurn(long? expectedGeneration = null)
    {
        var link = _link;
        if (link is null || (expectedGeneration is { } gen && link.Generation != gen)) return false;
        lock (link.WriteGate)
        {
            if (!ReferenceEquals(_link, link) || (expectedGeneration is { } g && link.Generation != g)) return false;
            if (link.EvictedManualTurns > 0)
            {
                link.EvictedManualTurns--;
                return true;
            }
            if (link.PendingManualTurns.Count > 0)
            {
                link.PendingManualTurns.Dequeue();
                return true;
            }
            return false;
        }
    }

    private static void RecordManualInputLocked(Link link, ReadOnlySpan<byte> bytes)
    {
        var i = 0;
        while (i < bytes.Length)
        {
            var b = bytes[i];
            if (b == 0x1B)
            {
                if (i + 1 < bytes.Length && bytes[i + 1] == (byte)'[')
                {
                    var end = i + 2;
                    while (end < bytes.Length && (bytes[end] < 0x40 || bytes[end] > 0x7E)) end++;
                    i = end < bytes.Length ? end + 1 : bytes.Length;
                    continue;
                }
                i++;
                continue;
            }
            if (b == (byte)'\r')
            {
                if (link.HasManualInputSinceSubmit)
                {
                    link.HasManualInputSinceSubmit = false;
                    var order = ++link.NextTurnOrder;
                    while (link.PendingManualTurns.Count >= Link.MaxTrackedManualTurns)
                    {
                        link.PendingManualTurns.Dequeue();
                        link.EvictedManualTurns++;
                    }
                    link.PendingManualTurns.Enqueue(order);
                }
                i++;
                continue;
            }
            if (b is 0x03 or 0x15)
            {
                link.HasManualInputSinceSubmit = false;
                i++;
                continue;
            }
            if (b >= 0x20 && b != 0x7F)
            {
                link.HasManualInputSinceSubmit = true;
            }
            i++;
        }
    }

    public bool Resize(TerminalSize size) => Resize(size, null);

    public bool Resize(TerminalSize size, object? owner)
    {
        if (size.Columns < 1 || size.Rows < 1) return false;
        Link? link;
        Interlocked.Increment(ref _uiGateWaiters);
        try
        {
            lock (_gate)
            {
                if (_core is null) return false;
                if (IsMirror)
                {
                    if (size == _requested && !NeedsConnectionResize(_link, size)) return true;
                    _requested = size;
                }
                else
                {
                    if (!ReferenceEquals(owner, _sizeOwner)) return false;
                    if (size == _size)
                    {
                        if (!NeedsConnectionResize(_link, size)) return true;
                    }
                    else
                    {
                        SetSizeLocked(size);
                        _core.Resize(size);
                        Volatile.Write(ref _searchDirty, 1);
                        _history?.AppendResize(_head, size);
                        foreach (var tap in _taps) tap.OnResize(_head, size);
                        _head++;
                    }
                }
                link = _link;
            }
        }
        finally
        {
            Interlocked.Decrement(ref _uiGateWaiters);
        }
        if (link is not null) ResizeConnection(link, size);
        RequestFlush();
        return true;
    }

    private static bool NeedsConnectionResize(Link? link, TerminalSize size) =>
        link is not null && (link.AppliedSize is not { } applied || applied.Columns != size.Columns || applied.Rows != size.Rows);

    private void ResizeConnection(Link link, TerminalSize size)
    {
        void Applied(bool ok)
        {
            lock (_gate) link.AppliedSize = ok ? size : null;
        }
        try
        {
            var pending = link.Connection.ResizeAsync(size.Columns, size.Rows, size.WidthPx, size.HeightPx);
            if (pending.IsCompletedSuccessfully)
            {
                Applied(true);
                return;
            }
            pending.AsTask().ContinueWith(
                t =>
                {
                    _ = t.Exception;
                    Applied(!t.IsFaulted);
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
        catch (Exception)
        {
            Applied(false);
        }
    }

    public object? SizeOwner => _sizeOwner;

    public TerminalSize Size
    {
        get
        {
            var packed = Volatile.Read(ref _packedSize);
            var pixelPacked = Volatile.Read(ref _packedPixelSize);
            return new TerminalSize(
                (int)(packed >> 32),
                (int)(uint)packed,
                (int)(pixelPacked >> 32),
                (int)(uint)pixelPacked);
        }
    }

    private void SetSizeLocked(TerminalSize size)
    {
        _size = size;
        if (size.Columns > 0 && size.WidthPx > 0) _cellWidthPx = size.WidthPx / size.Columns;
        if (size.Rows > 0 && size.HeightPx > 0) _cellHeightPx = size.HeightPx / size.Rows;
        Volatile.Write(ref _packedPixelSize, ((long)size.WidthPx << 32) | (uint)size.HeightPx);
        Volatile.Write(ref _packedSize, ((long)size.Columns << 32) | (uint)size.Rows);
    }

    public event Action? SizeOwnerChanged;

    public void ClaimSize(object? owner, TerminalSize size)
    {
        bool changed;
        lock (_gate)
        {
            changed = !ReferenceEquals(owner, _sizeOwner);
            if (owner is not null)
            {
                _claims.Remove(owner);
                _claims.Add(owner);
            }
            _sizeOwner = owner;
        }
        Resize(size, owner);
        if (changed) SizeOwnerChanged?.Invoke();
    }

    public void ReleaseSize(object owner)
    {
        lock (_gate)
        {
            _claims.Remove(owner);
            if (!ReferenceEquals(owner, _sizeOwner)) return;
            _sizeOwner = _claims.Count > 0 ? _claims[^1] : null;
        }
        SizeOwnerChanged?.Invoke();
    }

    public void SetPalette(TerminalPalette palette, ColorScheme scheme)
    {
        lock (_gate)
        {
            (_initialPalette, _initialScheme) = (palette, scheme);
            _core?.SetDefaultColors(palette, scheme);
        }
        ForceFlush();
    }

    private TerminalCoreOptions Options(TerminalSize size) => new(size)
    {
        ScrollbackMaxLines = _scrollbackLines,
        ScrollbackMaxBytes = MaxScrollbackBytes,
        ContinuationMaxBytes = IsMirror ? 0 : 256 * 1024,
        Replies = new TerminalReplyProfile("Octopus", AdvertiseOsc52: !IsMirror && AdvertiseOsc52, _initialScheme),
    };

    private void ApplyMirrorEvent(ITerminalMirrorConnection mirror)
    {
        if (_core is not null && mirror.TakeEvent() is { } change)
        {
            switch (change.Kind)
            {
                case TerminalMirrorEventKind.Resize when change.Columns > 0 && change.Rows > 0:
                    SetSizeLocked(new TerminalSize(
                        change.Columns,
                        change.Rows,
                        change.Columns * _cellWidthPx,
                        change.Rows * _cellHeightPx));
                    _core.Resize(_size);
                    Volatile.Write(ref _searchDirty, 1);
                    break;
                case TerminalMirrorEventKind.Reset:
                    _core.Reset();
                    _core.SetDefaultColors(_initialPalette, _initialScheme);
                    _cachedInputModes = _core.ReadInputModes();
                    ClearResetStateLocked();
                    Volatile.Write(ref _searchDirty, 1);
                    break;
                case TerminalMirrorEventKind.Snapshot when change.Snapshot is { } snapshot:
                    var restored = TerminalCore.Restore(snapshot, Options(_size), this);
                    _core.Dispose();
                    _core = restored;
                    SetSizeLocked(restored.Size);
                    _core.SetDefaultColors(_initialPalette, _initialScheme);
                    _cachedInputModes = _core.ReadInputModes();
                    ClearResetStateLocked();
                    Volatile.Write(ref _searchDirty, 1);
                    if (_core.CaptureFrame(force: true) is { } restoredFrame)
                    {
                        Volatile.Write(ref _lastScrollbarOffset, restoredFrame.Scrollbar.Offset);
                    }
                    _dirtyWhileHidden = true;
                    break;
            }
        }
    }

    public void ForceFlush()
    {
        _dirtyWhileHidden = true;
        RequestFlush();
    }

    public async ValueTask<string?> GetForegroundProcessNameAsync()
    {
        var link = _link;
        return link is null || !IsRunning ? null : await link.Connection.GetForegroundProcessNameAsync().ConfigureAwait(false);
    }

    public ValueTask DisposeAsync()
    {
        Task disposeTask;
        lock (_gate)
        {
            if (_disposeTask is { } existing)
            {
                return new ValueTask(existing);
            }
            _disposed = true;
            Interlocked.Increment(ref _lifecycleEpoch);
            Timer? coalesce;
            Timer? searchRefresh;
            lock (_timerGate)
            {
                coalesce = _coalesceTimer;
                _coalesceTimer = null;
                searchRefresh = _searchRefreshTimer;
                _searchRefreshTimer = null;
            }
            var hold = _renderHoldTimer;
            _renderHoldTimer = null;
            var historyIdle = _historyIdleTimer;
            _historyIdleTimer = null;
            disposeTask = DisposeCoreAsync(coalesce, searchRefresh, hold, historyIdle);
            _disposeTask = disposeTask;
        }
        return new ValueTask(disposeTask);
    }

    private async Task DisposeCoreAsync(Timer? coalesce, Timer? searchRefresh, Timer? hold, Timer? historyIdle)
    {
        coalesce?.Dispose();
        searchRefresh?.Dispose();
        hold?.Dispose();
        historyIdle?.Dispose();
        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopLinkAsync().ConfigureAwait(false);
            lock (_gate)
            {
                _core?.Dispose();
                _core = null;
                _history = null;
                _taps.Clear();
                _claims.Clear();
                _sizeOwner = null;
                _inlineImageParser.Reset();
            }
            _inlineImages.Clear();
            _commandBlocks.Clear();
        }
        finally
        {
            _lifecycleGate.Release();
        }
        _isVisible = static () => false;
        FrameReady = null;
        TitleChanged = null;
        Bell = null;
        Exited = null;
        LinkExited = null;
        LinkStopped = null;
        SizeOwnerChanged = null;
        PendingInputRecoveryChanged = null;
        ClipboardWriteRequested = null;
    }

    private bool StartLink(long? expectedEpoch, bool allowNullLaunch, out ITerminalConnection? abortedConnection)
    {
        abortedConnection = null;
        TerminalSize size;
        lock (_gate)
        {
            if (_disposed || _core is null || (expectedEpoch is { } epoch && Volatile.Read(ref _lifecycleEpoch) != epoch))
            {
                return false;
            }
            size = _size;
        }

        var linkId = Guid.NewGuid().ToString("N");
        var launch = _launchFactory(linkId);
        if (launch is null)
        {
            if (allowNullLaunch) return false;
            throw new InvalidOperationException("Terminal launch could not be planned.");
        }

        lock (_gate)
        {
            if (_disposed
                || _core is null
                || _link is not null
                || (expectedEpoch is { } epoch && Volatile.Read(ref _lifecycleEpoch) != epoch))
            {
                launch.Dispose();
                return false;
            }
        }

        var spec = WithSignalLinkId(launch.Spec, linkId);
        ITerminalConnection connection;
        try
        {
            connection = _factory.Start(spec, size.Columns, size.Rows);
        }
        catch
        {
            launch.Dispose();
            throw;
        }

        var generation = Interlocked.Increment(ref _generation);
        var startedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var link = new Link
        {
            Generation = generation,
            LinkId = linkId,
            StartedAtMs = startedAtMs,
            Connection = connection,
            Launch = launch,
        };

        bool aborted;
        lock (_gate)
        {
            aborted = _disposed
                || _core is null
                || _link is not null
                || (expectedEpoch is { } epoch && Volatile.Read(ref _lifecycleEpoch) != epoch);
            if (!aborted)
            {
                size = IsMirror ? _requested : _size;
                _spec = spec;
                _link = link;
                _lastLinkId = linkId;
                _startedLinkIds.Add(linkId);
                IsRunning = true;
            }
        }
        if (aborted)
        {
            link.ReleaseLaunch();
            abortedConnection = connection;
            return false;
        }

        _ = connection.ProcessExited.ContinueWith(
            static (t, state) =>
            {
                _ = t.Exception;
                ((Link)state!).ReleaseLaunch();
            },
            link,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        link.WriteLoop = Task.Run(() => WriteLoopAsync(link));
        _ = Task.Run(() => PumpAsync(link));
        ResizeConnection(link, size);
        return true;
    }

    private static LaunchSpec WithSignalLinkId(LaunchSpec spec, string linkId)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var hasSignalEnv = false;
        foreach (var key in spec.Environment.Keys)
        {
            if (comparer.Equals(key, "OCTOPUS_SIGNAL_ENDPOINT") || comparer.Equals(key, "OCTOPUS_ITEM_ID"))
            {
                hasSignalEnv = true;
                break;
            }
        }
        if (!hasSignalEnv)
        {
            return spec;
        }
        var env = new Dictionary<string, string>(spec.Environment, comparer)
        {
            ["OCTOPUS_SIGNAL_LINK_ID"] = linkId,
        };
        return spec with { Environment = env };
    }

    private async Task StopLinkAsync()
    {
        Link? link;
        lock (_gate)
        {
            link = _link;
            _link = null;
            IsRunning = false;
        }
        if (link is null) return;
        var wasAlreadyExited = link.Connection.Exited.IsCompleted;
        link.StopRequested = !wasAlreadyExited;
        link.ReleaseLaunch();
        if (ClearRecoveryState(link)) PendingInputRecoveryChanged?.Invoke();
        link.Writes.Writer.TryComplete();
        try { link.Cancel.Cancel(); } catch (ObjectDisposedException) { }
        try { await link.Connection.DisposeAsync().ConfigureAwait(false); } catch { }
        if (link.WriteLoop is { } writeLoop)
        {
            try { await writeLoop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        }
        DisposeLinkCancelWhenIdle(link);
        if (!wasAlreadyExited)
        {
            LinkStopped?.Invoke(link.Generation, link.LinkId);
        }
    }

    private static void DisposeLinkCancelWhenIdle(Link link)
    {
        if (link.ReadFinished.Task.IsCompleted)
        {
            link.Cancel.Dispose();
            return;
        }
        _ = link.ReadFinished.Task.ContinueWith(
            static (_, state) => ((CancellationTokenSource)state!).Dispose(),
            link.Cancel,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task WriteLoopAsync(Link link)
    {
        try
        {
            await foreach (var item in link.Writes.Reader.ReadAllAsync(link.Cancel.Token).ConfigureAwait(false))
            {
                if (!item.TryBeginWrite())
                {
                    continue;
                }
                if (!ReferenceEquals(_link, link) || !_isRunning || link.Cancel.IsCancellationRequested || link.Connection.Exited.IsCompleted)
                {
                    item.Ack?.TrySetResult(false);
                    break;
                }
                try
                {
                    await link.Connection.WriteAsync(item.Bytes, link.Cancel.Token).ConfigureAwait(false);
                    var stillLive = ReferenceEquals(_link, link) && _isRunning && !link.Cancel.IsCancellationRequested;
                    item.Ack?.TrySetResult(stillLive);
                    if (!stillLive) break;
                }
                catch
                {
                    item.Ack?.TrySetResult(false);
                    throw;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch { }
        finally
        {
            link.Writes.Writer.TryComplete();
            while (link.Writes.Reader.TryRead(out var dropped))
            {
                dropped.CancelDropped();
            }
        }
    }

    private async Task PumpAsync(Link link)
    {
        try
        {
            await foreach (var chunk in link.Connection.ReadOutputAsync(link.Cancel.Token).ConfigureAwait(false))
            {
                lock (_gate)
                {
                    if (_core is null || _link != link) return;
                    if (chunk.IsEmpty && link.Connection is ITerminalMirrorConnection mirror) ApplyMirrorEvent(mirror);
                    if (!chunk.IsEmpty && _core is not null)
                    {
                        _core.Write(chunk.Span);
                        if (_enableInlineImages)
                        {
                            _inlineImageParser.Feed(chunk.Span);
                        }
                        if (Volatile.Read(ref _inputModesDirty) == 0 && chunk.Span.IndexOf((byte)0x1B) >= 0)
                        {
                            Volatile.Write(ref _inputModesDirty, 1);
                        }
                        Volatile.Write(ref _searchDirty, 1);
                        _history?.AppendOutput(_head, chunk.Span);
                        foreach (var tap in _taps) tap.OnOutput(_head, chunk.Span);
                        _head += (ulong)chunk.Length;
                    }
                }
                RequestFlush();
                if (Volatile.Read(ref _uiGateWaiters) > 0)
                {
                    await Task.Yield();
                    if (Volatile.Read(ref _uiGateWaiters) > 0)
                    {
                        await Task.Delay(1, link.Cancel.Token).ConfigureAwait(false);
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch { }
        finally
        {
            link.ReadFinished.TrySetResult();
        }

        TerminalExit exit;
        try { exit = await link.Connection.Exited.ConfigureAwait(false); }
        catch { exit = new TerminalExit(null, null); }
        link.ReleaseLaunch();
        link.Writes.Writer.TryComplete();
        lock (_gate)
        {
            if (_link == link)
            {
                _lastExit = exit;
                IsRunning = false;
            }
        }
        if (ClearRecoveryState(link)) PendingInputRecoveryChanged?.Invoke();
        PostToUi(() =>
        {
            if (_link != link)
            {
                if (!link.StopRequested)
                {
                    LinkExited?.Invoke(link.Generation, link.LinkId, exit);
                }
                return;
            }
            IsRunning = false;
            Exited?.Invoke(exit);
            LinkExited?.Invoke(link.Generation, link.LinkId, exit);
        });
    }

    private (long AbsoluteRow, int Col) GetCurrentCursorAnchorLocked()
    {
        if (_core is null) return (0, 0);
        try
        {
            var (col, row) = _core.Cursor;
            var absRow = Volatile.Read(ref _lastScrollbarOffset) + Math.Max(0, row);
            return (absRow, Math.Max(0, col));
        }
        catch
        {
            return (0, 0);
        }
    }

    private void PostToUi(Action action)
    {
        var dispatcher = _dispatcher ?? Reactive.CurrentThreadDispatcher ?? Reactive.DefaultDispatcher;
        if (dispatcher is not null)
        {
            dispatcher.Post(action);
        }
        else
        {
            _ = ThreadPool.QueueUserWorkItem(static a => ((Action)a!).Invoke(), action);
        }
    }

    private void RequestFlush()
    {
        if (_disposed) return;
        if (!_visible)
        {
            _dirtyWhileHidden = true;
            return;
        }
        if (_renderHeld)
        {
            _dirtyDuringHold = true;
            return;
        }
        if (Interlocked.Exchange(ref _flushPending, 1) != 0) return;
        var elapsedMs = Environment.TickCount64 - Interlocked.Read(ref _lastFlushTick);
        if (elapsedMs >= (long)MinFrameInterval.TotalMilliseconds)
        {
            PostToUi(_flushAction);
        }
        else
        {
            var delay = Math.Max(1, (long)MinFrameInterval.TotalMilliseconds - elapsedMs);
            lock (_timerGate)
            {
                if (_disposed) return;
                _coalesceTimer ??= new Timer(static s => ((TerminalSession)s!).OnCoalesceTimer(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                _coalesceTimer.Change(TimeSpan.FromMilliseconds(delay), Timeout.InfiniteTimeSpan);
            }
        }
    }

    private void OnCoalesceTimer()
    {
        if (_disposed) return;
        if (!_visible)
        {
            _dirtyWhileHidden = true;
            Volatile.Write(ref _flushPending, 0);
            return;
        }
        PostToUi(_flushAction);
    }

    private void Flush()
    {
        if (!_isVisible())
        {
            _visible = false;
            _dirtyWhileHidden = true;
            Volatile.Write(ref _flushPending, 0);
            return;
        }
        _visible = true;
        if (_renderHeld)
        {
            _dirtyDuringHold = true;
            Volatile.Write(ref _flushPending, 0);
            return;
        }
        FrameSnapshot? frame;
        var deferSearchRefreshMs = 0L;
        Interlocked.Increment(ref _uiGateWaiters);
        try
        {
            lock (_gate)
            {
                Volatile.Write(ref _flushPending, 0);
                var now = Environment.TickCount64;
                Interlocked.Exchange(ref _lastFlushTick, now);
                if (_core is null) return;
                if (Interlocked.Exchange(ref _inputModesDirty, 0) != 0)
                {
                    _cachedInputModes = _core.ReadInputModes();
                }
                var searchUpdated = false;
                if (_core.ActiveSearch is { } activeSearch && Volatile.Read(ref _searchDirty) != 0)
                {
                    var sinceSearch = now - _lastSearchUpdateTick;
                    if (sinceSearch >= SearchRefreshIntervalMs)
                    {
                        _lastSearchUpdateTick = now;
                        Volatile.Write(ref _searchDirty, 0);
                        activeSearch.Update();
                        searchUpdated = true;
                    }
                    else
                    {
                        deferSearchRefreshMs = Math.Max(1, SearchRefreshIntervalMs - sinceSearch);
                    }
                }
                frame = _core.CaptureFrame(force: _dirtyWhileHidden || searchUpdated);
                _dirtyWhileHidden = false;
                if (frame is not null)
                {
                    Volatile.Write(ref _lastScrollbarOffset, frame.Scrollbar.Offset);
                    if (_commandBlocks.HasRunningBlock)
                    {
                        _commandBlocks.UpdateActiveEndRow(frame.Scrollbar.Offset + Math.Max(0, frame.Cursor.Row));
                    }
                }
            }
        }
        finally
        {
            Interlocked.Decrement(ref _uiGateWaiters);
        }
        if (deferSearchRefreshMs > 0)
        {
            ScheduleDeferredSearchRefresh(deferSearchRefreshMs);
        }
        if (frame is not null) FrameReady?.Invoke(frame);
    }

    private void ScheduleDeferredSearchRefresh(long delayMs)
    {
        if (_disposed || !_visible) return;
        lock (_timerGate)
        {
            if (_disposed) return;
            _searchRefreshTimer ??= new Timer(static s => ((TerminalSession)s!).RequestFlush(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _searchRefreshTimer.Change(TimeSpan.FromMilliseconds(delayMs), Timeout.InfiniteTimeSpan);
        }
    }

    private void ReleaseRenderHold()
    {
        if (!_renderHeld) return;
        _renderHeld = false;
        if (_dirtyDuringHold)
        {
            _dirtyDuringHold = false;
            RequestFlush();
        }
    }

    // ---- ITerminalEffects ----

    void ITerminalEffects.RenderHold(bool hold)
    {
        if (_disposed) return;
        if (hold)
        {
            _renderHeld = true;
            _renderHoldTimer ??= new Timer(static s => ((TerminalSession)s!).ReleaseRenderHold(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _renderHoldTimer.Change(MaxRenderHold, Timeout.InfiniteTimeSpan);
        }
        else
        {
            _renderHoldTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _renderHeld = false;
            if (_dirtyDuringHold)
            {
                _dirtyDuringHold = false;
                RequestFlush();
            }
        }
    }

    void ITerminalEffects.WriteToPty(ReadOnlySpan<byte> reply)
    {
        if (!IsMirror) TrySendProtocolReply(reply);
    }

    void ITerminalEffects.TitleChanged(string title)
    {
        if (_title == title) return;
        _title = title;
        if (Interlocked.Exchange(ref _titlePostPending, 1) == 0)
        {
            PostToUi(() =>
            {
                Volatile.Write(ref _titlePostPending, 0);
                if (!_disposed && _title is { } current) TitleChanged?.Invoke(current);
            });
        }
    }

    void ITerminalEffects.Bell()
    {
        if (_disposed) return;
        if (Interlocked.Exchange(ref _bellPostPending, 1) == 0)
        {
            PostToUi(() =>
            {
                Volatile.Write(ref _bellPostPending, 0);
                if (!_disposed) Bell?.Invoke();
            });
        }
    }

    ClipboardWriteResult ITerminalEffects.ClipboardWrite(ClipboardTarget target, string mimeType, ReadOnlySpan<byte> data)
    {
        if (_disposed) return ClipboardWriteResult.Denied;
        if (ClipboardWriteRequested is null) return ClipboardWriteResult.Denied;
        if (target is not (ClipboardTarget.Standard or ClipboardTarget.Selection or ClipboardTarget.Primary))
        {
            return ClipboardWriteResult.Denied;
        }
        if (!string.IsNullOrEmpty(mimeType)
            && !mimeType.StartsWith("text/plain", StringComparison.OrdinalIgnoreCase))
        {
            return ClipboardWriteResult.Denied;
        }
        if (data.Length > MaxOsc52ClipboardBytes)
        {
            return ClipboardWriteResult.Denied;
        }

        string text;
        if (data.IsEmpty)
        {
            text = "";
        }
        else
        {
            try
            {
                text = StrictUtf8.GetString(data);
            }
            catch (DecoderFallbackException)
            {
                return ClipboardWriteResult.Denied;
            }
        }

        var seq = Interlocked.Increment(ref _clipboardWriteSeq);
        Action deliver = () =>
        {
            if (_disposed || Volatile.Read(ref _clipboardWriteSeq) != seq) return;
            ClipboardWriteRequested?.Invoke(text);
        };
        if (ClipboardWriteDispatcher is { } dispatch)
        {
            dispatch(deliver);
        }
        else
        {
            PostToUi(deliver);
        }
        return ClipboardWriteResult.Success;
    }

    ClipboardReadDecision ITerminalEffects.ClipboardRead(in PendingClipboardRead request) =>
        ClipboardReadDecision.Denied;

    void ITerminalEffects.SemanticPrompt(in SemanticPromptEvent e)
    {
        if (!_enableShellIntegration) return;
        var (absRow, _) = GetCurrentCursorAnchorLocked();
        var cmdLine = _core?.Commands.Current?.CommandLine;
        _commandBlocks.OnSemanticPrompt(in e, absRow, cmdLine);
    }

    void ITerminalEffects.UnknownOsc(ReadOnlySpan<byte> payload, bool truncated)
    {
        if (!_enableShellIntegration || truncated || payload.IsEmpty) return;
        if (!payload.StartsWith("133;E;"u8) && !payload.StartsWith("633;"u8))
        {
            return;
        }
        var (absRow, _) = GetCurrentCursorAnchorLocked();
        _commandBlocks.OnUnknownOsc(payload, absRow);
    }

    void ITerminalEffects.FullReset()
    {
        ClearResetStateLocked();
    }

    private void ClearResetStateLocked()
    {
        _commandBlocks.Clear();
        _inlineImages.Clear();
        _inlineImageParser.Reset();
        Volatile.Write(ref _lastScrollbarOffset, 0);
    }
}
