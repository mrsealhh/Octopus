using TKCode.Terminal.Core;

namespace Octopus.Terminal.Avalonia;

/// <summary>
/// A second reader of a session's output (see <see cref="TerminalSession.Tap(ITerminalTap, TerminalSnapshotFormat, ulong?, out TerminalTapStart)"/>). Every call is made with the
/// session's lock held, on the thread that reads the process: copy what is needed and return, and never call back into
/// the session. Positions grow by one per byte, and by one for a resize or a reset, so each event has its own place.
/// </summary>
public interface ITerminalTap
{
    /// <summary>The process wrote <paramref name="bytes"/>; the first one is at <paramref name="position"/>. The span is only valid during the call.</summary>
    void OnOutput(ulong position, ReadOnlySpan<byte> bytes);

    /// <summary>The terminal's grid changed, at <paramref name="position"/> in the output.</summary>
    void OnResize(ulong position, TerminalSize size);

    /// <summary>The terminal was cleared for a restart of the program, at <paramref name="position"/>.</summary>
    void OnReset(ulong position);
}

/// <summary>How a terminal's state is handed to another terminal.</summary>
public enum TerminalSnapshotFormat
{
    /// <summary>
    /// The terminal library's own snapshot, restored with <c>TerminalCore.Restore</c>: everything, including the screen a
    /// full-screen program covers and a sequence the program has half written. Only between two builds of the same
    /// library version: the format carries no compatibility promise.
    /// </summary>
    Native,
    /// <summary>
    /// Scrollback and the screen in use as VT text (UTF-8), with the cursor, styles, modes and colors: written to a new
    /// terminal as if it were output. Works across versions and for any terminal, but carries less: while a full-screen
    /// program runs, the shell's screen under it is not included (leaving the program then shows an empty screen), nor
    /// are images or a half-written sequence.
    /// </summary>
    Vt,
}

/// <summary>Where a tap starts.</summary>
/// <param name="Position">The position of the first event the tap will be told.</param>
/// <param name="Snapshot">The terminal as it was just before that position, in <paramref name="Format"/>, for a terminal of size <paramref name="Size"/>.</param>
public readonly record struct TerminalTapStart(ulong Position, TerminalSnapshotFormat Format, byte[] Snapshot, TerminalSize Size, string? Title, bool Resumed = false);

/// <summary>Kind of event stored in a session's 1 MiB history ring buffer for delta reconnection.</summary>
public enum TerminalHistoryKind : byte
{
    Output = 0,
    Resize = 1,
    Reset = 2,
}

/// <summary>One output chunk, resize, or reset recorded in <see cref="TerminalHistoryRing"/>.</summary>
public readonly record struct TerminalHistoryEvent(TerminalHistoryKind Kind, ulong Position, byte[] Bytes, TerminalSize Size = default)
{
    public ulong NextPosition => Kind == TerminalHistoryKind.Output ? Position + (ulong)Bytes.Length : Position + 1;
}

/// <summary>
/// A bounded 1 MiB ring buffer of recent terminal output and control records (design/12-远程操作.md §4.2, §6.3).
/// Allocated on demand when a session first gets a remote viewer so local-only sessions pay zero memory.
/// </summary>
public sealed class TerminalHistoryRing(int maxBytes = TerminalHistoryRing.DefaultMaxBytes)
{
    public const int DefaultMaxBytes = 1024 * 1024;
    private const int InitialRingCapacity = 16 * 1024;
    private const int RecordWeight = 16;

    private struct HistoryRecord
    {
        public TerminalHistoryKind Kind;
        public ulong Position;
        public int Length;
        public TerminalSize Size;
    }

    private readonly int _maxBytes = Math.Max(1024, maxBytes);
    private readonly List<HistoryRecord> _records = [];
    private int _recordHead;
    private byte[] _ring = [];
    private int _ringTail;
    private int _ringHead;
    private int _ringUsed;
    private int _usedBytes;
    private bool _initialized;

    /// <summary>The earliest position still present in the ring buffer.</summary>
    public ulong TailPosition { get; private set; }

    /// <summary>The next expected position at the head of the ring buffer.</summary>
    public ulong HeadPosition { get; private set; }

    public void ResetTo(ulong position)
    {
        _records.Clear();
        _recordHead = 0;
        _ringTail = 0;
        _ringHead = 0;
        _ringUsed = 0;
        _usedBytes = 0;
        TailPosition = position;
        HeadPosition = position;
        _initialized = true;
    }

    public void AppendOutput(ulong position, ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty) return;
        EnsureContiguous(position);
        if (bytes.Length >= _maxBytes)
        {
            _records.Clear();
            _recordHead = 0;
            var offset = bytes.Length - _maxBytes;
            EnsureRingCapacity(_maxBytes);
            bytes[offset..].CopyTo(_ring);
            _ringTail = 0;
            _ringHead = _maxBytes % _ring.Length;
            _ringUsed = _maxBytes;
            var startPos = position + (ulong)offset;
            _records.Add(new HistoryRecord
            {
                Kind = TerminalHistoryKind.Output,
                Position = startPos,
                Length = _maxBytes,
            });
            _usedBytes = _maxBytes;
            TailPosition = startPos;
            HeadPosition = position + (ulong)bytes.Length;
            return;
        }

        var requiredUsed = _usedBytes + bytes.Length;
        if (requiredUsed > _maxBytes)
        {
            TrimTo(_maxBytes - bytes.Length);
        }

        EnsureRingCapacity(Math.Min(_maxBytes, _ringUsed + bytes.Length));
        WriteRing(bytes);
        _usedBytes += bytes.Length;

        if (_records.Count > _recordHead && _records[^1].Kind == TerminalHistoryKind.Output)
        {
            var last = _records[^1];
            last.Length += bytes.Length;
            _records[^1] = last;
        }
        else
        {
            _records.Add(new HistoryRecord
            {
                Kind = TerminalHistoryKind.Output,
                Position = position,
                Length = bytes.Length,
            });
        }

        HeadPosition = position + (ulong)bytes.Length;
    }

    public void AppendResize(ulong position, TerminalSize size)
    {
        EnsureContiguous(position);
        _records.Add(new HistoryRecord
        {
            Kind = TerminalHistoryKind.Resize,
            Position = position,
            Size = size,
        });
        _usedBytes += RecordWeight;
        HeadPosition = position + 1;
        TrimTo(_maxBytes);
    }

    public void AppendReset(ulong position)
    {
        EnsureContiguous(position);
        _records.Add(new HistoryRecord
        {
            Kind = TerminalHistoryKind.Reset,
            Position = position,
        });
        _usedBytes += RecordWeight;
        HeadPosition = position + 1;
        TrimTo(_maxBytes);
    }

    /// <summary>
    /// Attempts to extract every event from <paramref name="resumeFrom"/> up to <paramref name="currentHead"/>.
    /// Returns false when <paramref name="resumeFrom"/> is older than <see cref="TailPosition"/> or ahead of <paramref name="currentHead"/>.
    /// </summary>
    public bool TryReadFrom(ulong resumeFrom, ulong currentHead, out IReadOnlyList<TerminalHistoryEvent> delta)
    {
        if (resumeFrom == currentHead)
        {
            delta = [];
            return true;
        }
        if (!_initialized || HeadPosition != currentHead || resumeFrom < TailPosition || resumeFrom > currentHead)
        {
            delta = [];
            return false;
        }

        var list = new List<TerminalHistoryEvent>();
        var ringOffset = _ringTail;
        var ringLength = _ring.Length;
        for (var i = _recordHead; i < _records.Count; i++)
        {
            var item = _records[i];
            if (item.Kind == TerminalHistoryKind.Output)
            {
                var nextPos = item.Position + (ulong)item.Length;
                if (nextPos > resumeFrom)
                {
                    var skip = item.Position < resumeFrom ? (int)(resumeFrom - item.Position) : 0;
                    var take = item.Length - skip;
                    var slice = ReadRingSlice((ringOffset + skip) % ringLength, take);
                    list.Add(new TerminalHistoryEvent(TerminalHistoryKind.Output, item.Position + (ulong)skip, slice));
                }
                ringOffset = (ringOffset + item.Length) % ringLength;
            }
            else if (item.Position + 1 > resumeFrom)
            {
                list.Add(new TerminalHistoryEvent(item.Kind, item.Position, [], item.Size));
            }
        }
        delta = list;
        return true;
    }

    private void EnsureContiguous(ulong position)
    {
        if (!_initialized || HeadPosition != position)
        {
            ResetTo(position);
        }
    }

    private void EnsureRingCapacity(int needed)
    {
        if (_ring.Length >= needed) return;
        var nextCap = _ring.Length == 0 ? Math.Min(_maxBytes, InitialRingCapacity) : _ring.Length;
        while (nextCap < needed)
        {
            nextCap = Math.Min(_maxBytes, nextCap * 2);
        }

        var grown = new byte[nextCap];
        if (_ringUsed > 0)
        {
            CopyRingTo(grown);
        }
        _ring = grown;
        _ringTail = 0;
        _ringHead = _ringUsed % nextCap;
    }

    private void WriteRing(ReadOnlySpan<byte> bytes)
    {
        var first = Math.Min(bytes.Length, _ring.Length - _ringHead);
        bytes[..first].CopyTo(_ring.AsSpan(_ringHead, first));
        var remaining = bytes.Length - first;
        if (remaining > 0)
        {
            bytes[first..].CopyTo(_ring.AsSpan(0, remaining));
        }
        _ringHead = (_ringHead + bytes.Length) % _ring.Length;
        _ringUsed += bytes.Length;
    }

    private void CopyRingTo(Span<byte> destination)
    {
        var first = Math.Min(_ringUsed, _ring.Length - _ringTail);
        _ring.AsSpan(_ringTail, first).CopyTo(destination);
        var remaining = _ringUsed - first;
        if (remaining > 0)
        {
            _ring.AsSpan(0, remaining).CopyTo(destination[first..]);
        }
    }

    private byte[] ReadRingSlice(int startOffset, int count)
    {
        var result = new byte[count];
        var first = Math.Min(count, _ring.Length - startOffset);
        _ring.AsSpan(startOffset, first).CopyTo(result);
        var remaining = count - first;
        if (remaining > 0)
        {
            _ring.AsSpan(0, remaining).CopyTo(result.AsSpan(first));
        }
        return result;
    }

    private void TrimTo(int targetMaxBytes)
    {
        while (_usedBytes > targetMaxBytes && _recordHead < _records.Count)
        {
            var front = _records[_recordHead];
            if (front.Kind == TerminalHistoryKind.Output)
            {
                var excess = _usedBytes - targetMaxBytes;
                if (front.Length > excess)
                {
                    front.Position += (ulong)excess;
                    front.Length -= excess;
                    _records[_recordHead] = front;
                    _ringTail = (_ringTail + excess) % _ring.Length;
                    _ringUsed -= excess;
                    _usedBytes -= excess;
                    TailPosition = front.Position;
                    return;
                }

                _recordHead++;
                _ringTail = (_ringTail + front.Length) % _ring.Length;
                _ringUsed -= front.Length;
                _usedBytes -= front.Length;
            }
            else
            {
                _recordHead++;
                _usedBytes -= RecordWeight;
            }

            TailPosition = _recordHead < _records.Count ? _records[_recordHead].Position : HeadPosition;
        }

        CompactRecordsIfNeeded();
    }

    private void CompactRecordsIfNeeded()
    {
        if (_recordHead == 0) return;
        if (_recordHead == _records.Count)
        {
            _records.Clear();
            _recordHead = 0;
            return;
        }
        if (_recordHead >= 64 && _recordHead * 2 >= _records.Count)
        {
            _records.RemoveRange(0, _recordHead);
            _recordHead = 0;
        }
    }
}
