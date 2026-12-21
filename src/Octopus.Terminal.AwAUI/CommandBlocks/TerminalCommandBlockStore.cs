using System.Buffers.Text;
using System.Text;

namespace Octopus.Terminal.AwAUI.CommandBlocks;

/// <summary>Tracked command block backed by OSC 133 / OSC 633 semantic prompt events.</summary>
public sealed class TerminalCommandBlock
{
    public required long Id { get; init; }
    public CommandState State { get; internal set; } = CommandState.Prompt;
    public int? ExitCode { get; internal set; }
    public string? CommandLine { get; internal set; }
    public long PromptRow { get; internal set; }
    public long? OutputStartRow { get; internal set; }
    public long EndRow { get; internal set; }
    public bool IsCollapsed { get; internal set; }
    public DateTimeOffset PromptAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? StartedAt { get; internal set; }
    public DateTimeOffset? EndedAt { get; internal set; }

    public bool IsFailed => State == CommandState.Finished && ExitCode is { } code and not 0;
    public bool IsSucceeded => State == CommandState.Finished && ExitCode is 0 or null;
    public bool IsRunning => State == CommandState.Running;

    public long OutputLineCount => OutputStartRow is { } start && EndRow >= start
        ? Math.Max(0, EndRow - start + 1)
        : 0;

    public TerminalCommandBlock Snapshot() => new()
    {
        Id = Id,
        State = State,
        ExitCode = ExitCode,
        CommandLine = CommandLine,
        PromptRow = PromptRow,
        OutputStartRow = OutputStartRow,
        EndRow = EndRow,
        IsCollapsed = IsCollapsed,
        PromptAt = PromptAt,
        StartedAt = StartedAt,
        EndedAt = EndedAt,
    };
}

/// <summary>
/// Thread-safe store of OSC 133 / 633 command blocks for one <see cref="TerminalSession"/>.
/// Stays completely empty until a shell actually emits semantic prompt sequences, so non-integrated terminals are untouched.
/// </summary>
public sealed class TerminalCommandBlockStore
{
    public const int MaxBlocks = 1000;

    private readonly Lock _gate = new();
    private readonly List<TerminalCommandBlock> _blocks = [];
    private readonly List<TerminalCommandBlock?> _blockSnapshots = [];
    private IReadOnlyList<TerminalCommandBlock>? _cachedSnapshot;
    private long _nextId = 1;
    private string? _pendingCommandLine;
    private volatile bool _hasBlocks;
    private volatile bool _hasRunningBlock;

    public event EventHandler? Changed;

    public bool HasBlocks => _hasBlocks;

    public bool HasRunningBlock => _hasRunningBlock;

    public IReadOnlyList<TerminalCommandBlock> SnapshotAll()
    {
        lock (_gate)
        {
            if (_cachedSnapshot is { } cached)
            {
                return cached;
            }
            if (_blocks.Count == 0)
            {
                _cachedSnapshot = [];
                return _cachedSnapshot;
            }
            var arr = new TerminalCommandBlock[_blocks.Count];
            for (var i = 0; i < _blocks.Count; i++)
            {
                arr[i] = GetSnapshotLocked(i);
            }
            _cachedSnapshot = arr;
            return arr;
        }
    }

    /// <summary>
    /// Copies snapshots of only the command blocks intersecting <c>[topRow, bottomRow]</c> into <paramref name="destination"/>,
    /// avoiding O(N) array allocation and cloning of unchanged off-screen blocks on every terminal render frame.
    /// </summary>
    public void CopyVisibleSnapshots(long topRow, long bottomRow, List<TerminalCommandBlock> destination)
    {
        destination.Clear();
        lock (_gate)
        {
            var count = _blocks.Count;
            if (count == 0) return;

            var lo = 0;
            var hi = count;
            while (lo < hi)
            {
                var mid = lo + ((hi - lo) >> 1);
                if (_blocks[mid].PromptRow <= bottomRow) lo = mid + 1;
                else hi = mid;
            }
            var endExclusive = lo;
            if (endExclusive == 0) return;

            var start = endExclusive;
            for (var i = endExclusive - 1; i >= 0; i--)
            {
                var b = _blocks[i];
                var blockEnd = Math.Max(b.PromptRow, b.EndRow);
                if (blockEnd < topRow)
                {
                    break;
                }
                start = i;
            }

            for (var i = start; i < endExclusive; i++)
            {
                var b = _blocks[i];
                var blockEnd = Math.Max(b.PromptRow, b.EndRow);
                if (blockEnd >= topRow && b.PromptRow <= bottomRow)
                {
                    destination.Add(GetSnapshotLocked(i));
                }
            }
        }
    }

    private TerminalCommandBlock GetSnapshotLocked(int index)
    {
        var snap = _blockSnapshots[index];
        if (snap is null)
        {
            snap = _blocks[index].Snapshot();
            _blockSnapshots[index] = snap;
        }
        return snap;
    }

    public TerminalCommandBlock? BlockAtAbsoluteRow(long absoluteRow)
    {
        lock (_gate)
        {
            var count = _blocks.Count;
            if (count == 0) return null;
            var lo = 0;
            var hi = count;
            while (lo < hi)
            {
                var mid = lo + ((hi - lo) >> 1);
                if (_blocks[mid].PromptRow <= absoluteRow) lo = mid + 1;
                else hi = mid;
            }
            for (var i = lo - 1; i >= 0; i--)
            {
                var b = _blocks[i];
                var bottom = Math.Max(b.PromptRow, b.EndRow);
                if (absoluteRow <= bottom)
                {
                    return GetSnapshotLocked(i);
                }
                if (bottom < absoluteRow) break;
            }
            return null;
        }
    }

    private int FindIndexByIdLocked(long id)
    {
        var lo = 0;
        var hi = _blocks.Count - 1;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            var midId = _blocks[mid].Id;
            if (midId == id) return mid;
            if (midId < id) lo = mid + 1;
            else hi = mid - 1;
        }
        return -1;
    }

    public TerminalCommandBlock? FindById(long id)
    {
        lock (_gate)
        {
            var idx = FindIndexByIdLocked(id);
            return idx >= 0 ? GetSnapshotLocked(idx) : null;
        }
    }

    public bool ToggleCollapse(long id)
    {
        var changed = false;
        lock (_gate)
        {
            var idx = FindIndexByIdLocked(id);
            if (idx >= 0)
            {
                var block = _blocks[idx];
                if (block.OutputStartRow is not null)
                {
                    block.IsCollapsed = !block.IsCollapsed;
                    _blockSnapshots[idx] = null;
                    _cachedSnapshot = null;
                    changed = true;
                }
            }
        }
        if (changed) Changed?.Invoke(this, EventArgs.Empty);
        return changed;
    }

    public TerminalCommandBlock? FindPreviousFailedBlock(long beforeAbsoluteRow)
    {
        lock (_gate)
        {
            for (var i = _blocks.Count - 1; i >= 0; i--)
            {
                var b = _blocks[i];
                if (b.IsFailed && b.PromptRow < beforeAbsoluteRow)
                {
                    return GetSnapshotLocked(i);
                }
            }
            for (var i = _blocks.Count - 1; i >= 0; i--)
            {
                if (_blocks[i].IsFailed) return GetSnapshotLocked(i);
            }
            return null;
        }
    }

    public TerminalCommandBlock? FindPreviousBlock(long beforeAbsoluteRow)
    {
        lock (_gate)
        {
            var lo = 0;
            var hi = _blocks.Count;
            while (lo < hi)
            {
                var mid = lo + ((hi - lo) >> 1);
                if (_blocks[mid].PromptRow < beforeAbsoluteRow) lo = mid + 1;
                else hi = mid;
            }
            return lo > 0 ? GetSnapshotLocked(lo - 1) : null;
        }
    }

    public TerminalCommandBlock? FindNextBlock(long afterAbsoluteRow)
    {
        lock (_gate)
        {
            var lo = 0;
            var hi = _blocks.Count;
            while (lo < hi)
            {
                var mid = lo + ((hi - lo) >> 1);
                if (_blocks[mid].PromptRow <= afterAbsoluteRow) lo = mid + 1;
                else hi = mid;
            }
            return lo < _blocks.Count ? GetSnapshotLocked(lo) : null;
        }
    }

    public void OnSemanticPrompt(in SemanticPromptEvent e, long currentAbsoluteRow, string? trackerCommandLine = null)
    {
        lock (_gate)
        {
            switch (e.Kind)
            {
                case SemanticPromptKind.PromptStart:
                {
                    if (_blocks.Count > 0)
                    {
                        var prev = _blocks[^1];
                        if (prev.State is CommandState.Prompt or CommandState.Input)
                        {
                            prev.State = CommandState.Abandoned;
                            prev.EndRow = Math.Max(prev.PromptRow, currentAbsoluteRow - 1);
                            _blockSnapshots[^1] = null;
                        }
                        else if (prev.State == CommandState.Running)
                        {
                            prev.EndRow = Math.Max(prev.EndRow, currentAbsoluteRow - 1);
                            _blockSnapshots[^1] = null;
                        }
                    }

                    var block = new TerminalCommandBlock
                    {
                        Id = _nextId++,
                        State = CommandState.Prompt,
                        PromptRow = currentAbsoluteRow,
                        EndRow = currentAbsoluteRow,
                        PromptAt = DateTimeOffset.UtcNow,
                    };
                    _blocks.Add(block);
                    _blockSnapshots.Add(null);
                    if (_blocks.Count > MaxBlocks)
                    {
                        _blocks.RemoveAt(0);
                        _blockSnapshots.RemoveAt(0);
                    }
                    break;
                }

                case SemanticPromptKind.InputStart:
                {
                    var current = EnsureCurrentLocked(currentAbsoluteRow);
                    current.State = CommandState.Input;
                    current.EndRow = Math.Max(current.EndRow, currentAbsoluteRow);
                    _blockSnapshots[^1] = null;
                    break;
                }

                case SemanticPromptKind.OutputStart:
                {
                    var current = EnsureCurrentLocked(currentAbsoluteRow);
                    current.State = CommandState.Running;
                    current.StartedAt ??= DateTimeOffset.UtcNow;
                    current.OutputStartRow ??= currentAbsoluteRow;
                    current.EndRow = Math.Max(current.EndRow, currentAbsoluteRow);
                    var cmd = !string.IsNullOrWhiteSpace(e.CommandLine)
                        ? e.CommandLine
                        : (!string.IsNullOrWhiteSpace(_pendingCommandLine) ? _pendingCommandLine : trackerCommandLine);
                    if (!string.IsNullOrWhiteSpace(cmd))
                    {
                        current.CommandLine = cmd.Trim();
                    }
                    _pendingCommandLine = null;
                    _blockSnapshots[^1] = null;
                    break;
                }

                case SemanticPromptKind.CommandEnd:
                {
                    var current = _blocks.Count > 0 ? _blocks[^1] : null;
                    if (current is not null)
                    {
                        current.State = CommandState.Finished;
                        current.ExitCode = e.ExitCode;
                        current.EndedAt = DateTimeOffset.UtcNow;
                        current.EndRow = Math.Max(current.EndRow, Math.Max(current.PromptRow, currentAbsoluteRow - 1));
                        if (string.IsNullOrWhiteSpace(current.CommandLine) && !string.IsNullOrWhiteSpace(trackerCommandLine))
                        {
                            current.CommandLine = trackerCommandLine.Trim();
                        }
                        _blockSnapshots[^1] = null;
                    }
                    break;
                }
            }
            _cachedSnapshot = null;
            RefreshFlagsLocked();
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Handles custom OSC 133;E (cmdline) and OSC 633;A/B/C/D/E payloads arriving via <c>UnknownOsc</c>.</summary>
    public void OnUnknownOsc(ReadOnlySpan<byte> payload, long currentAbsoluteRow)
    {
        if (payload.IsEmpty) return;
        if (payload.StartsWith("133;E;"u8))
        {
            var cmd = Encoding.UTF8.GetString(payload[6..]).Trim();
            if (cmd.Length > 0)
            {
                lock (_gate)
                {
                    _pendingCommandLine = cmd;
                    if (_blocks.Count > 0 && _blocks[^1].State is CommandState.Prompt or CommandState.Input or CommandState.Running)
                    {
                        _blocks[^1].CommandLine = cmd;
                        _blockSnapshots[^1] = null;
                        _cachedSnapshot = null;
                    }
                }
            }
            return;
        }

        if (!payload.StartsWith("633;"u8)) return;
        var rest = payload[4..];
        if (rest.IsEmpty) return;

        switch (rest[0])
        {
            case (byte)'A':
                OnSemanticPrompt(new SemanticPromptEvent(SemanticPromptKind.PromptStart, true, null, null, null), currentAbsoluteRow);
                break;
            case (byte)'B':
                OnSemanticPrompt(new SemanticPromptEvent(SemanticPromptKind.InputStart, true, null, null, null), currentAbsoluteRow);
                break;
            case (byte)'C':
                OnSemanticPrompt(new SemanticPromptEvent(SemanticPromptKind.OutputStart, true, null, null, null), currentAbsoluteRow);
                break;
            case (byte)'D':
            {
                int? exitCode = null;
                var semi = rest.IndexOf((byte)';');
                if (semi >= 0)
                {
                    var codeSpan = rest[(semi + 1)..];
                    var nextSemi = codeSpan.IndexOf((byte)';');
                    if (nextSemi >= 0) codeSpan = codeSpan[..nextSemi];
                    if (Utf8Parser.TryParse(codeSpan, out int parsed, out var consumed) && consumed == codeSpan.Length)
                    {
                        exitCode = parsed;
                    }
                }
                OnSemanticPrompt(new SemanticPromptEvent(SemanticPromptKind.CommandEnd, true, exitCode, null, null), currentAbsoluteRow);
                break;
            }
            case (byte)'E':
            {
                var semi = rest.IndexOf((byte)';');
                if (semi >= 0)
                {
                    var body = rest[(semi + 1)..];
                    var nonceSep = body.LastIndexOf((byte)';');
                    var cmdSpan = nonceSep > 0 ? body[..nonceSep] : body;
                    var cmd = Encoding.UTF8.GetString(cmdSpan).Trim();
                    if (cmd.Length > 0)
                    {
                        lock (_gate)
                        {
                            _pendingCommandLine = cmd;
                            if (_blocks.Count > 0)
                            {
                                _blocks[^1].CommandLine = cmd;
                                _blockSnapshots[^1] = null;
                                _cachedSnapshot = null;
                            }
                        }
                    }
                }
                break;
            }
        }
    }

    public void UpdateActiveEndRow(long currentAbsoluteRow)
    {
        lock (_gate)
        {
            if (_blocks.Count > 0 && _blocks[^1].State == CommandState.Running && currentAbsoluteRow > _blocks[^1].EndRow)
            {
                _blocks[^1].EndRow = currentAbsoluteRow;
                _blockSnapshots[^1] = null;
                _cachedSnapshot = null;
            }
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _blocks.Clear();
            _blockSnapshots.Clear();
            _cachedSnapshot = null;
            _pendingCommandLine = null;
            RefreshFlagsLocked();
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void RefreshFlagsLocked()
    {
        var count = _blocks.Count;
        _hasBlocks = count > 0;
        _hasRunningBlock = count > 0 && _blocks[count - 1].State == CommandState.Running;
    }

    private TerminalCommandBlock EnsureCurrentLocked(long currentAbsoluteRow)
    {
        if (_blocks.Count > 0) return _blocks[^1];
        var created = new TerminalCommandBlock
        {
            Id = _nextId++,
            State = CommandState.Prompt,
            PromptRow = currentAbsoluteRow,
            EndRow = currentAbsoluteRow,
        };
        _blocks.Add(created);
        _blockSnapshots.Add(null);
        return created;
    }
}
