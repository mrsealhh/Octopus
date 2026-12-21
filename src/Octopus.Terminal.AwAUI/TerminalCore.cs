using System.Buffers;
using System.Text;
using AwA.Arc.Terminal;

namespace Octopus.Terminal.AwAUI;

/// <summary>Live search handle owned by <see cref="TerminalCore"/>.</summary>
public sealed class TerminalSearchHandle
{
    private readonly TerminalCore _core;
    private string _needle = string.Empty;

    internal TerminalSearchHandle(TerminalCore core)
    {
        _core = core;
    }

    public string Needle
    {
        get => _needle;
        set
        {
            _needle = value ?? string.Empty;
            _core.ApplySearchNeedle(_needle);
        }
    }

    public long TotalMatches => _core.LastSearchHighlights?.TotalMatches ?? 0;

    public long? SelectedIndex => _core.LastSearchHighlights?.SelectedIndex;

    public void Update() => _core.ApplySearchNeedle(_needle);

    public void Next() => _core.SearchNextMatch();

    public void Previous() => _core.SearchPreviousMatch();
}

/// <summary>Lightweight command output record retained by <see cref="TerminalCore"/> for OSC 133/633 block copy.</summary>
public sealed class TerminalCommandRecord
{
    public string? CommandLine { get; internal set; }
    public CommandState State { get; internal set; } = CommandState.Prompt;
    public int? ExitCode { get; internal set; }
    internal StringBuilder Output { get; } = new();
}

/// <summary>Tracks recent shell command output strings aligned with OSC 133/633 markers.</summary>
public sealed class TerminalCommandTracker
{
    private const int MaxRecords = 128;
    private const int MaxOutputCharsPerCommand = 256 * 1024;
    private readonly List<TerminalCommandRecord> _records = [];

    public IReadOnlyList<TerminalCommandRecord> Records => _records;

    public TerminalCommandRecord? Current => _records.Count > 0 ? _records[^1] : null;

    public string ReadOutput(TerminalCommandRecord record) => record.Output.ToString();

    internal void OnSemanticPrompt(in SemanticPromptEvent e)
    {
        switch (e.Kind)
        {
            case SemanticPromptKind.PromptStart:
                if (_records.Count > 0 && _records[^1].State is CommandState.Prompt or CommandState.Input)
                {
                    _records[^1].State = CommandState.Abandoned;
                }
                _records.Add(new TerminalCommandRecord { State = CommandState.Prompt });
                if (_records.Count > MaxRecords) _records.RemoveAt(0);
                break;
            case SemanticPromptKind.InputStart:
                EnsureCurrent().State = CommandState.Input;
                break;
            case SemanticPromptKind.OutputStart:
                var running = EnsureCurrent();
                running.State = CommandState.Running;
                if (!string.IsNullOrWhiteSpace(e.CommandLine))
                {
                    running.CommandLine = e.CommandLine.Trim();
                }
                break;
            case SemanticPromptKind.CommandEnd:
                if (_records.Count > 0)
                {
                    var finished = _records[^1];
                    finished.State = CommandState.Finished;
                    finished.ExitCode = e.ExitCode;
                }
                break;
        }
    }

    internal void SetCommandLine(string commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine)) return;
        EnsureCurrent().CommandLine = commandLine.Trim();
    }

    internal void AppendOutputText(ReadOnlySpan<byte> utf8)
    {
        if (_records.Count == 0 || _records[^1].State != CommandState.Running) return;
        var current = _records[^1];
        if (current.Output.Length >= MaxOutputCharsPerCommand) return;
        // Strip ANSI CSI/OSC escapes so copied block output is clean plain text.
        var text = StripAnsi(Encoding.UTF8.GetString(utf8));
        if (text.Length == 0) return;
        var remaining = MaxOutputCharsPerCommand - current.Output.Length;
        current.Output.Append(text.Length <= remaining ? text : text[..remaining]);
    }

    internal void Clear() => _records.Clear();

    private TerminalCommandRecord EnsureCurrent()
    {
        if (_records.Count == 0) _records.Add(new TerminalCommandRecord());
        return _records[^1];
    }

    private static string StripAnsi(string raw)
    {
        if (!raw.Contains('\x1b')) return raw;
        var sb = new StringBuilder(raw.Length);
        var i = 0;
        while (i < raw.Length)
        {
            var ch = raw[i];
            if (ch == '\x1b')
            {
                i++;
                if (i >= raw.Length) break;
                var next = raw[i++];
                if (next == '[')
                {
                    while (i < raw.Length && (raw[i] < 0x40 || raw[i] > 0x7E)) i++;
                    if (i < raw.Length) i++;
                }
                else if (next is ']' or '_' or 'P' or '^' or 'X')
                {
                    while (i < raw.Length)
                    {
                        if (raw[i] == '\x07') { i++; break; }
                        if (raw[i] == '\x1b' && i + 1 < raw.Length && raw[i + 1] == '\\') { i += 2; break; }
                        i++;
                    }
                }
                continue;
            }
            sb.Append(ch);
            i++;
        }
        return sb.ToString();
    }
}

/// <summary>
/// Managed terminal emulation core built on <see cref="ManagedVtBackend"/> from <c>AwAUI.Arc.Terminal</c>,
/// augmented with <see cref="TerminalProtocolObserver"/>, command output tracking, search handles,
/// and VT / native state snapshots.
/// </summary>
public sealed class TerminalCore : IDisposable
{
    private static readonly byte[] SnapshotMagic = "OSBTAW01"u8.ToArray();

    private readonly ManagedVtBackend _backend;
    private readonly TerminalProtocolObserver _observer;
    private readonly ITerminalEffects? _effects;
    private readonly TerminalCommandTracker _commands = new();
    private readonly int _maxScrollback;
    private TerminalSize _size;
    private FrameSnapshot? _lastFrame;
    private bool _dirty = true;
    private bool _hasSelection;
    private SelectionRequest? _activeSelection;
    private TerminalSearchHandle? _activeSearch;
    private string? _savedPrimaryVt;
    private bool _disposed;

    private TerminalCore(TerminalCoreOptions options, ITerminalEffects? effects)
    {
        _effects = effects;
        _size = options.Size;
        _maxScrollback = Math.Max(100, options.ScrollbackMaxLines);
        _backend = new ManagedVtBackend(
            Math.Max(1, options.Size.Columns),
            Math.Max(1, options.Size.Rows),
            _maxScrollback);
        _observer = new TerminalProtocolObserver(new EffectsProxy(this, effects), options.Replies);
        _observer.AlternateScreenTransition += OnAlternateScreenTransition;

        _backend.TitleChanged += (_, title) => _effects?.TitleChanged(title);
        _backend.Bell += (_, _) => _effects?.Bell();
        _backend.OutputReady += (_, bytes) => _effects?.WriteToPty(bytes);
        _backend.FrameChanged += (_, _) => _dirty = true;
    }

    public static TerminalCore Create(TerminalCoreOptions options, ITerminalEffects? effects = null) =>
        new(options, effects);

    public static TerminalCore Restore(byte[] snapshot, TerminalCoreOptions options, ITerminalEffects? effects = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.Length < SnapshotMagic.Length + 12 || !snapshot.AsSpan(0, SnapshotMagic.Length).SequenceEqual(SnapshotMagic))
        {
            // Fallback: treat raw bytes as VT stream.
            var fallback = new TerminalCore(options, effects);
            fallback.Write(snapshot);
            return fallback;
        }

        using var ms = new MemoryStream(snapshot, writable: false);
        using var reader = new BinaryReader(ms, Encoding.UTF8, leaveOpen: false);
        _ = reader.ReadBytes(SnapshotMagic.Length);
        var cols = Math.Max(1, reader.ReadInt32());
        var rows = Math.Max(1, reader.ReadInt32());
        var widthPx = reader.ReadInt32();
        var heightPx = reader.ReadInt32();
        var modes = new InputModes(
            ApplicationCursorKeys: reader.ReadBoolean(),
            BracketedPaste: reader.ReadBoolean(),
            FocusEvents: reader.ReadBoolean(),
            AlternateScreen: reader.ReadBoolean(),
            AlternateScroll: reader.ReadBoolean(),
            MouseTracking: (MouseTracking)reader.ReadByte(),
            MouseFormat: (MouseFormat)reader.ReadByte(),
            KittyFlags: reader.ReadByte());
        var hasPrimary = reader.ReadBoolean();
        var primaryVt = hasPrimary ? reader.ReadString() : null;
        var activeVt = reader.ReadString();
        var title = reader.ReadBoolean() ? reader.ReadString() : null;

        var restoredSize = new TerminalSize(cols, rows, widthPx, heightPx);
        var restoredOptions = new TerminalCoreOptions(restoredSize)
        {
            ScrollbackMaxLines = options.ScrollbackMaxLines,
            ScrollbackMaxBytes = options.ScrollbackMaxBytes,
            ContinuationMaxBytes = options.ContinuationMaxBytes,
            Replies = options.Replies,
        };

        var core = new TerminalCore(restoredOptions, effects);
        if (modes.AlternateScreen && primaryVt is not null)
        {
            core._backend.Feed(primaryVt);
            core._savedPrimaryVt = primaryVt;
            core._backend.Feed("\x1b[?1049h");
        }
        if (activeVt.Length > 0)
        {
            core._backend.Feed(activeVt);
        }
        core._observer.RestoreModes(modes);
        if (!string.IsNullOrEmpty(title))
        {
            core._backend.Feed($"\x1b]2;{title}\x07");
        }
        core._dirty = true;
        return core;
    }

    public ITerminalBackend Backend => _backend;

    public TerminalSize Size => _size;

    public (int Column, int Row) Cursor
    {
        get
        {
            var frame = CaptureFrameInternal(force: _dirty || _lastFrame is null);
            return frame is null ? (0, 0) : (frame.Cursor.Column, frame.Cursor.Row);
        }
    }

    public bool IsParserGround => _observer.IsGround;

    public bool HasSelection => _hasSelection;

    public TerminalSearchHandle? ActiveSearch => _activeSearch;

    public TerminalCommandTracker Commands => _commands;

    internal SearchHighlights? LastSearchHighlights => _lastFrame?.Search;

    public void SetDefaultColors(TerminalPalette palette, ColorScheme scheme)
    {
        _backend.Palette = palette;
        _observer.SetScheme(scheme);
        _dirty = true;
    }

    public void Write(ReadOnlySpan<byte> bytes)
    {
        if (_disposed || bytes.IsEmpty) return;

        // If entering alternate screen in this chunk, feed any prefix bytes first so the primary
        // screen buffer contains everything written up to the switch before capturing _savedPrimaryVt.
        if (!_observer.Modes.AlternateScreen && TryFindAltScreenEnter(bytes, out var enterIndex))
        {
            if (enterIndex > 0)
            {
                var prefix = bytes[..enterIndex];
                _backend.Feed(prefix);
                _observer.Feed(prefix);
                _commands.AppendOutputText(prefix);
            }
            _savedPrimaryVt = BuildCurrentBufferVt(includeModes: false);
            var suffix = bytes[enterIndex..];
            _backend.Feed(suffix);
            _observer.Feed(suffix);
            _commands.AppendOutputText(suffix);
            _dirty = true;
            return;
        }

        _backend.Feed(bytes);
        _observer.Feed(bytes);
        _commands.AppendOutputText(bytes);
        _dirty = true;
    }

    public void Resize(TerminalSize size)
    {
        if (_disposed || size.Columns < 1 || size.Rows < 1) return;
        _size = size;
        _backend.Resize(size.Columns, size.Rows);
        _dirty = true;
    }

    public void Reset()
    {
        if (_disposed) return;
        _backend.Reset();
        _observer.Reset();
        _commands.Clear();
        _savedPrimaryVt = null;
        _hasSelection = false;
        _activeSelection = null;
        _activeSearch = null;
        _lastFrame = null;
        _dirty = true;
    }

    public void Clear(ClearTarget target)
    {
        if (_disposed) return;
        if (target == ClearTarget.All)
        {
            _backend.Feed("\x1b[3J\x1b[2J\x1b[H");
            _commands.Clear();
            _hasSelection = false;
            _activeSelection = null;
        }
        else
        {
            _backend.Feed("\x1b[2J\x1b[H");
        }
        _dirty = true;
    }

    public void ScrollViewport(ViewportScroll scroll)
    {
        if (_disposed) return;
        _backend.Scroll(scroll);
        _dirty = true;
    }

    public void Select(SelectionRequest request)
    {
        if (_disposed) return;
        _backend.Select(request);
        _activeSelection = request;
        _hasSelection = !string.IsNullOrEmpty(_backend.GetSelectedText(TextFormat.Plain));
        _dirty = true;
    }

    public void ClearSelection()
    {
        if (_disposed) return;
        _backend.ClearSelection();
        _hasSelection = false;
        _activeSelection = null;
        _dirty = true;
    }

    public string GetSelectionText(TextFormat format = TextFormat.Plain)
    {
        if (_disposed || !_hasSelection) return string.Empty;
        return _backend.GetSelectedText(format) ?? string.Empty;
    }

    public TerminalSearchHandle CreateSearch()
    {
        _activeSearch ??= new TerminalSearchHandle(this);
        return _activeSearch;
    }

    public void EndSearch()
    {
        if (_activeSearch is null) return;
        _activeSearch = null;
        _backend.Search(string.Empty);
        _dirty = true;
    }

    internal void ApplySearchNeedle(string needle)
    {
        if (_disposed) return;
        _backend.Search(needle);
        _lastFrame = _backend.CaptureFrame();
        _dirty = true;
    }

    internal void SearchNextMatch()
    {
        if (_disposed) return;
        _backend.NextMatch();
        _lastFrame = _backend.CaptureFrame();
        _dirty = true;
    }

    internal void SearchPreviousMatch()
    {
        if (_disposed) return;
        _backend.PreviousMatch();
        _lastFrame = _backend.CaptureFrame();
        _dirty = true;
    }

    public InputModes ReadInputModes()
    {
        var obs = _observer.Modes;
        return obs with
        {
            ApplicationCursorKeys = obs.ApplicationCursorKeys || _backend.ApplicationCursorKeys,
            BracketedPaste = obs.BracketedPaste || _backend.BracketedPasteMode,
            AlternateScreen = _backend.IsAlternateScreen,
        };
    }

    public PasteOutcome EncodePaste(string text, bool allowUnsafe, IBufferWriter<byte> writer) =>
        InputEncoder.EncodePaste(text, ReadInputModes().BracketedPaste, allowUnsafe, writer);

    public FrameSnapshot? CaptureFrame(bool force = false) => CaptureFrameInternal(force);

    private FrameSnapshot? CaptureFrameInternal(bool force)
    {
        if (_disposed) return null;
        if (!force && !_dirty && _lastFrame is not null)
        {
            return _lastFrame;
        }
        _lastFrame = _backend.CaptureFrame();
        _dirty = false;
        return _lastFrame;
    }

    public string FormatPlainText()
    {
        if (_disposed) return string.Empty;
        var hadSelection = _hasSelection;
        var savedSelection = _activeSelection;
        try
        {
            _backend.Select(SelectionRequest.All());
            var text = _backend.GetSelectedText(TextFormat.Plain) ?? string.Empty;
            if (hadSelection && savedSelection is { } sel)
            {
                _backend.Select(sel);
            }
            else
            {
                _backend.ClearSelection();
            }
            return text;
        }
        catch
        {
            return string.Empty;
        }
    }

    public string FormatVt() => BuildCurrentBufferVt(includeModes: true);

    public byte[] EncodeSnapshot()
    {
        var modes = ReadInputModes();
        var activeVt = BuildCurrentBufferVt(includeModes: false);
        var title = _backend.Title;
        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        writer.Write(SnapshotMagic);
        writer.Write(_size.Columns);
        writer.Write(_size.Rows);
        writer.Write(_size.WidthPx);
        writer.Write(_size.HeightPx);
        writer.Write(modes.ApplicationCursorKeys);
        writer.Write(modes.BracketedPaste);
        writer.Write(modes.FocusEvents);
        writer.Write(modes.AlternateScreen);
        writer.Write(modes.AlternateScroll);
        writer.Write((byte)modes.MouseTracking);
        writer.Write((byte)modes.MouseFormat);
        writer.Write(modes.KittyFlags);
        writer.Write(_savedPrimaryVt is not null);
        if (_savedPrimaryVt is not null) writer.Write(_savedPrimaryVt);
        writer.Write(activeVt);
        writer.Write(!string.IsNullOrEmpty(title));
        if (!string.IsNullOrEmpty(title)) writer.Write(title);
        writer.Flush();
        return ms.ToArray();
    }

    private string BuildCurrentBufferVt(bool includeModes)
    {
        if (_disposed) return string.Empty;
        var currentFrame = _backend.CaptureFrame();
        var savedOffset = currentFrame.Scrollbar.Offset;
        var totalRows = (int)Math.Min(currentFrame.Scrollbar.TotalRows, _maxScrollback + currentFrame.Scrollbar.VisibleRows);
        var visibleRows = Math.Max(1, currentFrame.Scrollbar.VisibleRows);
        var modes = ReadInputModes();

        var sb = new StringBuilder(totalRows * Math.Max(16, _size.Columns));
        if (includeModes && modes.AlternateScreen)
        {
            sb.Append("\x1b[?1049h");
        }
        sb.Append("\x1b[0m\x1b[2J\x1b[H");

        // Collect all rows from top (scrollback) to bottom by paging through ManagedVtBackend.
        var allRows = new List<(RowSnapshot Row, IReadOnlyList<string> Links)>(totalRows);
        if (totalRows <= visibleRows)
        {
            for (var r = 0; r < currentFrame.Rows.Length; r++)
            {
                allRows.Add((currentFrame.Rows[r], currentFrame.Links));
            }
        }
        else
        {
            var collected = 0;
            while (collected < totalRows)
            {
                var targetOffset = Math.Min(collected, totalRows - visibleRows);
                _backend.Scroll(ViewportScroll.ToRow(targetOffset));
                var page = _backend.CaptureFrame();
                var startInPage = collected - (int)page.Scrollbar.Offset;
                for (var r = Math.Max(0, startInPage); r < page.Rows.Length && collected < totalRows; r++)
                {
                    allRows.Add((page.Rows[r], page.Links));
                    collected++;
                }
                if (startInPage >= page.Rows.Length) break;
            }
            _backend.Scroll(ViewportScroll.ToRow(savedOffset));
        }

        // Trim trailing completely empty rows so replay ends cleanly before cursor positioning.
        var lastNonEmpty = allRows.Count - 1;
        while (lastNonEmpty >= 0 && IsRowEmpty(allRows[lastNonEmpty].Row))
        {
            lastNonEmpty--;
        }

        var prevStyle = ResolvedStyle.Default;
        var activeLink = string.Empty;
        for (var i = 0; i <= lastNonEmpty; i++)
        {
            var (row, links) = allRows[i];
            AppendRowVt(sb, row, links, ref prevStyle, ref activeLink);
            if (i < lastNonEmpty && !row.Flags.HasFlag(RowFlags.SoftWrapped))
            {
                if (activeLink.Length > 0)
                {
                    sb.Append("\x1b]8;;\x07");
                    activeLink = string.Empty;
                }
                sb.Append("\x1b[0m\r\n");
                prevStyle = ResolvedStyle.Default;
            }
        }
        if (activeLink.Length > 0)
        {
            sb.Append("\x1b]8;;\x07");
        }
        sb.Append("\x1b[0m");

        // Restore input modes before placing the cursor.
        if (includeModes)
        {
            AppendModesVt(sb, modes);
        }

        var cur = currentFrame.Cursor;
        sb.Append($"\x1b[{cur.Row + 1};{cur.Column + 1}H");
        if (!cur.Visible) sb.Append("\x1b[?25l");
        return sb.ToString();
    }

    private static bool IsRowEmpty(RowSnapshot row)
    {
        if (row.Flags != RowFlags.None) return false;
        var cells = row.Cells;
        for (var i = 0; i < cells.Length; i++)
        {
            if (cells[i] != 0UL) return false;
        }
        return true;
    }

    private static void AppendRowVt(
        StringBuilder sb,
        RowSnapshot row,
        IReadOnlyList<string> links,
        ref ResolvedStyle prevStyle,
        ref string activeLink)
    {
        var cells = row.Cells;
        var end = cells.Length - 1;
        if (!row.Flags.HasFlag(RowFlags.SoftWrapped))
        {
            while (end >= 0)
            {
                var cell = cells[end];
                if (TCell.Width(cell) is CellWidth.SpacerTail or CellWidth.SpacerHead) { end--; continue; }
                var cp = TCell.Codepoint(cell);
                var st = row.Styles[TCell.StyleIndex(cell)];
                if ((cp == 0 || cp == ' ') && st == ResolvedStyle.Default) { end--; continue; }
                break;
            }
        }

        for (var c = 0; c <= end; c++)
        {
            var cell = cells[c];
            if (TCell.Width(cell) is CellWidth.SpacerTail or CellWidth.SpacerHead) continue;

            var style = row.Styles[TCell.StyleIndex(cell)];
            var link = TCell.Hyperlink(cell) && style.HyperlinkId > 0 && style.HyperlinkId <= links.Count
                ? links[style.HyperlinkId - 1]
                : string.Empty;
            if (!string.Equals(link, activeLink, StringComparison.Ordinal))
            {
                sb.Append("\x1b]8;;");
                sb.Append(link);
                sb.Append('\x07');
                activeLink = link;
            }
            if (style != prevStyle)
            {
                AppendSgr(sb, style);
                prevStyle = style;
            }
            if (TCell.HasGrapheme(cell))
            {
                sb.Append(row.TextAt(c) ?? " ");
                continue;
            }
            var cp = TCell.Codepoint(cell);
            if (cp == 0) sb.Append(' ');
            else if (cp <= 0xFFFF) sb.Append((char)cp);
            else sb.Append(char.ConvertFromUtf32((int)cp));
        }
    }

    private static void AppendSgr(StringBuilder sb, in ResolvedStyle style)
    {
        sb.Append("\x1b[0");
        if (style.Flags.HasFlag(StyleFlags.Bold)) sb.Append(";1");
        if (style.Flags.HasFlag(StyleFlags.Faint)) sb.Append(";2");
        if (style.Flags.HasFlag(StyleFlags.Italic)) sb.Append(";3");
        if (style.Underline != UnderlineStyle.None) sb.Append(";4");
        if (style.Flags.HasFlag(StyleFlags.Blink)) sb.Append(";5");
        if (style.Flags.HasFlag(StyleFlags.Inverse)) sb.Append(";7");
        if (style.Flags.HasFlag(StyleFlags.Invisible)) sb.Append(";8");
        if (style.Flags.HasFlag(StyleFlags.Strikethrough)) sb.Append(";9");
        if (style.Foreground.IsPalette)
        {
            sb.Append(";38;5;");
            sb.Append(style.Foreground.PaletteIndex);
        }
        else if (style.Foreground.IsRgb)
        {
            var rgb = style.Foreground.ToRgb();
            sb.Append($";38;2;{rgb.R};{rgb.G};{rgb.B}");
        }
        if (style.Background.IsPalette)
        {
            sb.Append(";48;5;");
            sb.Append(style.Background.PaletteIndex);
        }
        else if (style.Background.IsRgb)
        {
            var rgb = style.Background.ToRgb();
            sb.Append($";48;2;{rgb.R};{rgb.G};{rgb.B}");
        }
        sb.Append('m');
    }

    private static void AppendModesVt(StringBuilder sb, in InputModes modes)
    {
        if (modes.ApplicationCursorKeys) sb.Append("\x1b[?1h");
        if (modes.BracketedPaste) sb.Append("\x1b[?2004h");
        if (modes.FocusEvents) sb.Append("\x1b[?1004h");
        if (!modes.AlternateScroll) sb.Append("\x1b[?1007l");
        switch (modes.MouseTracking)
        {
            case MouseTracking.X10: sb.Append("\x1b[?9h"); break;
            case MouseTracking.Normal: sb.Append("\x1b[?1000h"); break;
            case MouseTracking.Button: sb.Append("\x1b[?1002h"); break;
            case MouseTracking.Any: sb.Append("\x1b[?1003h"); break;
        }
        switch (modes.MouseFormat)
        {
            case MouseFormat.Utf8: sb.Append("\x1b[?1005h"); break;
            case MouseFormat.Sgr: sb.Append("\x1b[?1006h"); break;
            case MouseFormat.Urxvt: sb.Append("\x1b[?1015h"); break;
        }
        if (modes.KittyFlags != 0)
        {
            sb.Append($"\x1b[>{modes.KittyFlags}u");
        }
    }

    private static bool TryFindAltScreenEnter(ReadOnlySpan<byte> bytes, out int index)
    {
        index = -1;
        var i1 = bytes.IndexOf("\x1b[?1049h"u8);
        if (i1 >= 0) index = i1;
        var i2 = bytes.IndexOf("\x1b[?1047h"u8);
        if (i2 >= 0 && (index < 0 || i2 < index)) index = i2;
        var i3 = bytes.IndexOf("\x1b[?47h"u8);
        if (i3 >= 0 && (index < 0 || i3 < index)) index = i3;
        return index >= 0;
    }

    private void OnAlternateScreenTransition(bool entered)
    {
        if (!entered)
        {
            _savedPrimaryVt = null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _backend.Dispose();
    }

    private sealed class EffectsProxy(TerminalCore owner, ITerminalEffects? inner) : ITerminalEffects
    {
        public void RenderHold(bool hold) => inner?.RenderHold(hold);
        public void WriteToPty(ReadOnlySpan<byte> reply) => inner?.WriteToPty(reply);
        public void TitleChanged(string title) => inner?.TitleChanged(title);
        public void Bell() => inner?.Bell();
        public ClipboardWriteResult ClipboardWrite(ClipboardTarget target, string mimeType, ReadOnlySpan<byte> data) =>
            inner?.ClipboardWrite(target, mimeType, data) ?? ClipboardWriteResult.Denied;
        public ClipboardReadDecision ClipboardRead(in PendingClipboardRead request) =>
            inner?.ClipboardRead(in request) ?? ClipboardReadDecision.Denied;
        public void SemanticPrompt(in SemanticPromptEvent e)
        {
            owner._commands.OnSemanticPrompt(in e);
            inner?.SemanticPrompt(in e);
        }
        public void UnknownOsc(ReadOnlySpan<byte> payload, bool truncated)
        {
            if (!truncated && payload.StartsWith("133;E;"u8))
            {
                owner._commands.SetCommandLine(Encoding.UTF8.GetString(payload[6..]));
            }
            else if (!truncated && payload.StartsWith("633;"u8) && payload.Length > 4)
            {
                switch (payload[4])
                {
                    case (byte)'A':
                        owner._commands.OnSemanticPrompt(new SemanticPromptEvent(SemanticPromptKind.PromptStart, true, null, null, null));
                        break;
                    case (byte)'B':
                        owner._commands.OnSemanticPrompt(new SemanticPromptEvent(SemanticPromptKind.InputStart, true, null, null, null));
                        break;
                    case (byte)'C':
                        owner._commands.OnSemanticPrompt(new SemanticPromptEvent(SemanticPromptKind.OutputStart, true, null, null, null));
                        break;
                    case (byte)'D':
                        owner._commands.OnSemanticPrompt(new SemanticPromptEvent(SemanticPromptKind.CommandEnd, true, null, null, null));
                        break;
                    case (byte)'E':
                        var semi = payload[4..].IndexOf((byte)';');
                        if (semi >= 0)
                        {
                            var body = payload[(4 + semi + 1)..];
                            var nonce = body.LastIndexOf((byte)';');
                            var cmdSpan = nonce > 0 ? body[..nonce] : body;
                            owner._commands.SetCommandLine(Encoding.UTF8.GetString(cmdSpan));
                        }
                        break;
                }
            }
            inner?.UnknownOsc(payload, truncated);
        }
        public void FullReset()
        {
            owner._commands.Clear();
            inner?.FullReset();
        }
    }
}
