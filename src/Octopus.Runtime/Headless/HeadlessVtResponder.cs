using System.Globalization;
using System.Text;

namespace Octopus.Runtime.Headless;

/// <summary>
/// Minimal stateful VT output scanner and query responder for <see cref="HeadlessTerminalSession"/>.
/// Headless hosts do not mount <c>libghostty-vt</c>, while remote viewers attach as mirrors that suppress protocol
/// replies to prevent duplicate answers across viewers or snapshot replays. Tracking the cursor and answering standard
/// terminal queries (DSR/CPR, DA1/DA2, OSC 10/11, Kitty keyboard, DECRQM) once on the live PTY stream keeps
/// interactive CLIs such as <c>gh auth login</c> responsive (#346).
/// </summary>
internal sealed class HeadlessVtResponder
{
    private const int MaxParamLength = 128;
    private const int MaxOscLength = 256;

    private enum State
    {
        Ground,
        Escape,
        EscapeIntermediate,
        Csi,
        Osc,
        OscEscape,
        StringIgnore,
        StringIgnoreEscape,
    }

    private State _state = State.Ground;
    private readonly StringBuilder _buffer = new(64);
    private int _columns;
    private int _rows;
    private int _row = 1;
    private int _column = 1;
    private int _savedRow = 1;
    private int _savedColumn = 1;

    public HeadlessVtResponder(int columns, int rows)
    {
        _columns = Math.Clamp(columns, 1, 500);
        _rows = Math.Clamp(rows, 1, 200);
    }

    public int Row => _row;
    public int Column => _column;

    public void Resize(int columns, int rows)
    {
        _columns = Math.Clamp(columns, 1, 500);
        _rows = Math.Clamp(rows, 1, 200);
        _row = Math.Clamp(_row, 1, _rows);
        _column = Math.Clamp(_column, 1, _columns);
        _savedRow = Math.Clamp(_savedRow, 1, _rows);
        _savedColumn = Math.Clamp(_savedColumn, 1, _columns);
    }

    public void Reset()
    {
        _state = State.Ground;
        _buffer.Clear();
        _row = 1;
        _column = 1;
        _savedRow = 1;
        _savedColumn = 1;
    }

    public void Process(ReadOnlySpan<byte> output, Action<byte[]> sendReply)
    {
        for (var i = 0; i < output.Length; i++)
        {
            var b = output[i];
            switch (_state)
            {
                case State.Ground:
                    HandleGround(b);
                    break;
                case State.Escape:
                    HandleEscape(b);
                    break;
                case State.EscapeIntermediate:
                    if (b == 0x1B)
                    {
                        _state = State.Escape;
                    }
                    else if (b is >= 0x30 and <= 0x7E)
                    {
                        _state = State.Ground;
                    }
                    else if (b is < 0x20 or > 0x2F)
                    {
                        _state = State.Ground;
                    }
                    break;
                case State.Csi:
                    HandleCsi(b, sendReply);
                    break;
                case State.Osc:
                    HandleOsc(b, sendReply);
                    break;
                case State.OscEscape:
                    if (b == (byte)'\\')
                    {
                        DispatchOsc(useBelTerminator: false, sendReply);
                        _buffer.Clear();
                        _state = State.Ground;
                    }
                    else
                    {
                        _buffer.Clear();
                        _state = State.Ground;
                        HandleEscape(b);
                    }
                    break;
                case State.StringIgnore:
                    if (b == 0x1B) _state = State.StringIgnoreEscape;
                    else if (b is 0x18 or 0x1A) _state = State.Ground;
                    break;
                case State.StringIgnoreEscape:
                    if (b == (byte)'\\') _state = State.Ground;
                    else if (b != 0x1B) _state = State.StringIgnore;
                    break;
            }
        }
    }

    private void HandleGround(byte b)
    {
        switch (b)
        {
            case 0x1B:
                _state = State.Escape;
                return;
            case (byte)'\r':
                _column = 1;
                return;
            case (byte)'\n':
            case (byte)'\v':
            case (byte)'\f':
                _row = Math.Min(_rows, _row + 1);
                return;
            case 0x08: // BS
                _column = Math.Max(1, _column - 1);
                return;
            case (byte)'\t':
                _column = Math.Min(_columns, (((_column - 1) / 8) + 1) * 8 + 1);
                return;
            case < 0x20:
            case 0x7F:
                return;
        }

        // Skip UTF-8 continuation bytes so multi-byte characters only advance the cursor once.
        if ((b & 0xC0) == 0x80) return;

        if (_column >= _columns)
        {
            _column = 1;
            _row = Math.Min(_rows, _row + 1);
        }
        else
        {
            _column++;
        }
    }

    private void HandleEscape(byte b)
    {
        switch (b)
        {
            case (byte)'[':
                _buffer.Clear();
                _state = State.Csi;
                return;
            case (byte)']':
                _buffer.Clear();
                _state = State.Osc;
                return;
            case (byte)'P': // DCS
            case (byte)'X': // SOS
            case (byte)'^': // PM
            case (byte)'_': // APC
                _state = State.StringIgnore;
                return;
            case (byte)'7': // DECSC
                _savedRow = _row;
                _savedColumn = _column;
                _state = State.Ground;
                return;
            case (byte)'8': // DECRC
                _row = Math.Clamp(_savedRow, 1, _rows);
                _column = Math.Clamp(_savedColumn, 1, _columns);
                _state = State.Ground;
                return;
            case (byte)'D': // IND
                _row = Math.Min(_rows, _row + 1);
                _state = State.Ground;
                return;
            case (byte)'E': // NEL
                _row = Math.Min(_rows, _row + 1);
                _column = 1;
                _state = State.Ground;
                return;
            case (byte)'M': // RI
                _row = Math.Max(1, _row - 1);
                _state = State.Ground;
                return;
            case (byte)'c': // RIS
                Reset();
                return;
            case >= 0x20 and <= 0x2F:
                _state = State.EscapeIntermediate;
                return;
            default:
                _state = State.Ground;
                return;
        }
    }

    private void HandleCsi(byte b, Action<byte[]> sendReply)
    {
        if (b == 0x1B)
        {
            _buffer.Clear();
            _state = State.Escape;
            return;
        }
        if (b is 0x18 or 0x1A) // CAN / SUB
        {
            _buffer.Clear();
            _state = State.Ground;
            return;
        }
        if (b < 0x20)
        {
            // C0 controls can be interleaved inside CSI sequences.
            HandleGround(b);
            return;
        }
        if (b is >= 0x40 and <= 0x7E)
        {
            var rawParams = _buffer.ToString();
            _buffer.Clear();
            _state = State.Ground;
            DispatchCsi(rawParams, (char)b, sendReply);
            return;
        }
        if (_buffer.Length < MaxParamLength)
        {
            _buffer.Append((char)b);
        }
    }

    private void HandleOsc(byte b, Action<byte[]> sendReply)
    {
        if (b == 0x07) // BEL
        {
            DispatchOsc(useBelTerminator: true, sendReply);
            _buffer.Clear();
            _state = State.Ground;
            return;
        }
        if (b == 0x1B)
        {
            _state = State.OscEscape;
            return;
        }
        if (b is 0x18 or 0x1A)
        {
            _buffer.Clear();
            _state = State.Ground;
            return;
        }
        if (_buffer.Length < MaxOscLength)
        {
            _buffer.Append((char)b);
        }
    }

    private void DispatchCsi(string rawParams, char final, Action<byte[]> sendReply)
    {
        switch (final)
        {
            case 'n':
                if (rawParams == "6")
                {
                    sendReply(Encoding.ASCII.GetBytes($"\x1b[{_row};{_column}R"));
                }
                else if (rawParams == "?6")
                {
                    sendReply(Encoding.ASCII.GetBytes($"\x1b[?{_row};{_column}R"));
                }
                else if (rawParams == "5")
                {
                    sendReply("\x1b[0n"u8.ToArray());
                }
                return;

            case 'c':
                if (rawParams is "" or "0")
                {
                    sendReply("\x1b[?62;22c"u8.ToArray());
                }
                else if (rawParams is ">" or ">0")
                {
                    sendReply("\x1b[>1;10;0c"u8.ToArray());
                }
                return;

            case 'u':
                if (rawParams == "?")
                {
                    sendReply("\x1b[?0u"u8.ToArray());
                }
                else if (rawParams.Length == 0)
                {
                    _row = Math.Clamp(_savedRow, 1, _rows);
                    _column = Math.Clamp(_savedColumn, 1, _columns);
                }
                return;

            case 'p':
                if (rawParams.StartsWith('?') && rawParams.EndsWith('$') && rawParams.Length > 2)
                {
                    var modeText = rawParams.AsSpan(1, rawParams.Length - 2);
                    if (int.TryParse(modeText, NumberStyles.None, CultureInfo.InvariantCulture, out var mode))
                    {
                        sendReply(Encoding.ASCII.GetBytes($"\x1b[?{mode};0$y"));
                    }
                }
                return;

            case 'q':
                if (rawParams is ">" or ">0")
                {
                    sendReply("\x1bP>|octopus-headless\x1b\\"u8.ToArray());
                }
                return;

            case 'H':
            case 'f':
                if (!HasPrivatePrefix(rawParams))
                {
                    var (row, col) = ParseTwoParams(rawParams, 1, 1);
                    _row = Math.Clamp(row, 1, _rows);
                    _column = Math.Clamp(col, 1, _columns);
                }
                return;

            case 'A':
                if (!HasPrivatePrefix(rawParams)) _row = Math.Clamp(_row - ParseFirstParam(rawParams, 1), 1, _rows);
                return;
            case 'B':
                if (!HasPrivatePrefix(rawParams)) _row = Math.Clamp(_row + ParseFirstParam(rawParams, 1), 1, _rows);
                return;
            case 'C':
                if (!HasPrivatePrefix(rawParams)) _column = Math.Clamp(_column + ParseFirstParam(rawParams, 1), 1, _columns);
                return;
            case 'D':
                if (!HasPrivatePrefix(rawParams)) _column = Math.Clamp(_column - ParseFirstParam(rawParams, 1), 1, _columns);
                return;
            case 'E':
                if (!HasPrivatePrefix(rawParams))
                {
                    _row = Math.Clamp(_row + ParseFirstParam(rawParams, 1), 1, _rows);
                    _column = 1;
                }
                return;
            case 'F':
                if (!HasPrivatePrefix(rawParams))
                {
                    _row = Math.Clamp(_row - ParseFirstParam(rawParams, 1), 1, _rows);
                    _column = 1;
                }
                return;
            case 'G':
            case '`':
                if (!HasPrivatePrefix(rawParams)) _column = Math.Clamp(ParseFirstParam(rawParams, 1), 1, _columns);
                return;
            case 'd':
                if (!HasPrivatePrefix(rawParams)) _row = Math.Clamp(ParseFirstParam(rawParams, 1), 1, _rows);
                return;
            case 's':
                if (rawParams.Length == 0)
                {
                    _savedRow = _row;
                    _savedColumn = _column;
                }
                return;
        }
    }

    private void DispatchOsc(bool useBelTerminator, Action<byte[]> sendReply)
    {
        var content = _buffer.ToString();
        var terminator = useBelTerminator ? "\x07" : "\x1b\\";
        if (string.Equals(content, "10;?", StringComparison.Ordinal))
        {
            sendReply(Encoding.ASCII.GetBytes($"\x1b]10;rgb:e6e6/e6e6/e6e6{terminator}"));
        }
        else if (string.Equals(content, "11;?", StringComparison.Ordinal))
        {
            sendReply(Encoding.ASCII.GetBytes($"\x1b]11;rgb:1414/1414/1414{terminator}"));
        }
    }

    private static bool HasPrivatePrefix(string rawParams) =>
        rawParams.Length > 0 && rawParams[0] is '?' or '>' or '<' or '=';

    private static int ParseFirstParam(string rawParams, int defaultValue)
    {
        if (string.IsNullOrEmpty(rawParams)) return defaultValue;
        var sep = rawParams.IndexOf(';');
        var part = sep >= 0 ? rawParams.AsSpan(0, sep) : rawParams.AsSpan();
        return int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed
            : defaultValue;
    }

    private static (int First, int Second) ParseTwoParams(string rawParams, int defaultFirst, int defaultSecond)
    {
        if (string.IsNullOrEmpty(rawParams)) return (defaultFirst, defaultSecond);
        var sep = rawParams.IndexOf(';');
        if (sep < 0)
        {
            return (ParseFirstParam(rawParams, defaultFirst), defaultSecond);
        }
        var firstPart = rawParams.AsSpan(0, sep);
        var rest = rawParams.AsSpan(sep + 1);
        var secondSep = rest.IndexOf(';');
        var secondPart = secondSep >= 0 ? rest[..secondSep] : rest;
        var first = int.TryParse(firstPart, NumberStyles.None, CultureInfo.InvariantCulture, out var f) && f > 0 ? f : defaultFirst;
        var second = int.TryParse(secondPart, NumberStyles.None, CultureInfo.InvariantCulture, out var s) && s > 0 ? s : defaultSecond;
        return (first, second);
    }
}
