using System.Buffers;
using AwA.Arc.Terminal;

namespace Octopus.Terminal.AwAUI;

/// <summary>
/// Encodes terminal keyboard (xterm + Kitty keyboard protocol + Option-as-Alt), mouse (X10/UTF8/SGR/URXVT),
/// focus (mode 1004), and bracketed paste sequences into UTF-8/VT bytes.
/// </summary>
public sealed class InputEncoder : IDisposable
{
    private const KeyMods Relevant = KeyMods.Shift | KeyMods.Ctrl | KeyMods.Alt | KeyMods.Super;

    private InputModes _modes = InputModes.Defaults;

    public OptionAsAlt OptionAsAlt { get; set; } = OptionAsAlt.Both;

    public void Apply(in InputModes modes) => _modes = modes;

    public int EncodeKey(in KeyInput input, Span<byte> destination)
    {
        if (input.Action == KeyAction.Release && (_modes.KittyFlags & 0x02) == 0)
        {
            return 0;
        }

        if (_modes.KittyFlags != 0)
        {
            var kittyLen = EncodeKittyKey(input, destination);
            if (kittyLen >= 0) return kittyLen;
        }

        if (input.Action == KeyAction.Release) return 0;

        var mods = input.Mods & Relevant;
        var hasCtrl = mods.HasFlag(KeyMods.Ctrl);
        var hasAlt = mods.HasFlag(KeyMods.Alt) && OptionAsAlt != OptionAsAlt.None;
        var hasShift = mods.HasFlag(KeyMods.Shift);

        // Special cases matching Octopus terminal expectations (Option-as-Alt, etc.)
        if (input.Key == TerminalKey.Enter)
        {
            if (hasAlt && !hasCtrl && !hasShift) return WriteAscii("\x1b\r", destination);
            return WriteAscii("\r", destination);
        }

        if (input.Key == TerminalKey.Backspace)
        {
            if (hasAlt && !hasCtrl) return WriteAscii("\x1b\x7f", destination);
            if (hasCtrl) return WriteByte(0x08, destination);
            return WriteByte(0x7F, destination);
        }

        if (input.Key == TerminalKey.Tab)
        {
            if (hasShift) return WriteAscii("\x1b[Z", destination);
            if (hasAlt) return WriteAscii("\x1b\t", destination);
            return WriteByte((byte)'\t', destination);
        }

        if (input.Key == TerminalKey.Escape)
        {
            return WriteByte(0x1B, destination);
        }

        if (input.Key == TerminalKey.Space)
        {
            if (hasCtrl) return WriteByte(0x00, destination);
            if (hasAlt) return WriteAscii("\x1b ", destination);
            return WriteByte((byte)' ', destination);
        }

        // Ctrl + letter/symbol -> C0 control byte
        if (hasCtrl && !mods.HasFlag(KeyMods.Super))
        {
            var ctrlByte = ResolveCtrlByte(input.Key);
            if (ctrlByte >= 0)
            {
                if (hasAlt)
                {
                    if (destination.Length < 2) return 0;
                    destination[0] = 0x1B;
                    destination[1] = (byte)ctrlByte;
                    return 2;
                }
                return WriteByte((byte)ctrlByte, destination);
            }
        }

        // Alt + printable ASCII (Option-as-Alt)
        if (hasAlt && !hasCtrl && !mods.HasFlag(KeyMods.Super))
        {
            var ch = ResolveAsciiChar(input.Key, hasShift);
            if (ch != '\0')
            {
                if (destination.Length < 2) return 0;
                destination[0] = 0x1B;
                destination[1] = (byte)ch;
                return 2;
            }
        }

        // Delegate cursor/navigation/function keys to AwA.Arc.Terminal.TerminalInputEncoder
        var arcKey = ToArcKeyName(input.Key);
        if (arcKey is not null)
        {
            var encoded = TerminalInputEncoder.EncodeKey(
                new TerminalKeyEvent(arcKey, TerminalPlatformInput.ToArcModifiers(mods), input.Text),
                _modes.ApplicationCursorKeys);
            if (encoded.Length > 0 && encoded.Length <= destination.Length)
            {
                encoded.CopyTo(destination);
                return encoded.Length;
            }
        }

        return 0;
    }

    private int EncodeKittyKey(in KeyInput input, Span<byte> destination)
    {
        if (TerminalInputRouter.IsModifier(input.Key))
        {
            // Report all keys as escape codes (flag 8)
            if ((_modes.KittyFlags & 0x08) == 0) return 0;
            var modCode = input.Key switch
            {
                TerminalKey.ShiftLeft => 57441,
                TerminalKey.ControlLeft => 57442,
                TerminalKey.AltLeft => 57443,
                TerminalKey.MetaLeft => 57444,
                TerminalKey.ShiftRight => 57447,
                TerminalKey.ControlRight => 57448,
                TerminalKey.AltRight => 57449,
                TerminalKey.MetaRight => 57450,
                TerminalKey.CapsLock => 57358,
                _ => 0,
            };
            if (modCode == 0) return 0;
            return FormatKittyCsiU(modCode, input.Mods, input.Action, destination);
        }

        var mods = input.Mods & Relevant;
        var hasMods = mods != KeyMods.None;
        var codepoint = input.UnshiftedCodepoint != 0 ? (int)input.UnshiftedCodepoint : ResolveKittyCodepoint(input.Key);
        if (codepoint <= 0) return -1;

        var needsKitty = hasMods
            || input.Key is TerminalKey.Escape or TerminalKey.Enter or TerminalKey.Tab or TerminalKey.Backspace
            || input.Action != KeyAction.Press
            || (_modes.KittyFlags & 0x08) != 0;

        if (!needsKitty) return -1;

        return FormatKittyCsiU(codepoint, mods, input.Action, destination);
    }

    private int FormatKittyCsiU(int codepoint, KeyMods mods, KeyAction action, Span<byte> destination)
    {
        var modParam = 1;
        if (mods.HasFlag(KeyMods.Shift)) modParam += 1;
        if (mods.HasFlag(KeyMods.Alt)) modParam += 2;
        if (mods.HasFlag(KeyMods.Ctrl)) modParam += 4;
        if (mods.HasFlag(KeyMods.Super)) modParam += 8;

        var reportEventTypes = (_modes.KittyFlags & 0x02) != 0 && action != KeyAction.Press;
        var eventType = action switch
        {
            KeyAction.Repeat => 2,
            KeyAction.Release => 3,
            _ => 1,
        };

        string seq;
        if (reportEventTypes)
        {
            seq = $"\x1b[{codepoint};{modParam}:{eventType}u";
        }
        else if (modParam > 1)
        {
            seq = $"\x1b[{codepoint};{modParam}u";
        }
        else
        {
            seq = $"\x1b[{codepoint}u";
        }
        return WriteAscii(seq, destination);
    }

    public int EncodeMouse(in MouseInput mouse, in MouseGeometry geometry, bool anyButtonPressed, Span<byte> destination)
    {
        if (_modes.MouseTracking == MouseTracking.None) return 0;

        var isWheel = mouse.Button is MouseButton.WheelUp or MouseButton.WheelDown;
        if (mouse.Action == MouseAction.Motion)
        {
            if (_modes.MouseTracking is MouseTracking.X10 or MouseTracking.Normal) return 0;
            if (_modes.MouseTracking == MouseTracking.Button && !anyButtonPressed) return 0;
        }
        if (mouse.Action == MouseAction.Release && _modes.MouseTracking == MouseTracking.X10)
        {
            return 0;
        }

        var cellW = geometry.CellWidth > 0 ? geometry.CellWidth : 8.0;
        var cellH = geometry.CellHeight > 0 ? geometry.CellHeight : 16.0;
        var col = Math.Max(1, (int)Math.Floor((mouse.X - geometry.PadLeft) / cellW) + 1);
        var row = Math.Max(1, (int)Math.Floor((mouse.Y - geometry.PadTop) / cellH) + 1);

        var cb = mouse.Button switch
        {
            MouseButton.Left => 0,
            MouseButton.Middle => 1,
            MouseButton.Right => 2,
            MouseButton.WheelUp => 64,
            MouseButton.WheelDown => 65,
            _ => 3,
        };

        if (mouse.Action == MouseAction.Release && _modes.MouseFormat != MouseFormat.Sgr && !isWheel)
        {
            cb = 3;
        }
        if (mouse.Action == MouseAction.Motion)
        {
            cb |= 32;
        }
        if (mouse.Mods.HasFlag(KeyMods.Shift)) cb |= 4;
        if (mouse.Mods.HasFlag(KeyMods.Alt)) cb |= 8;
        if (mouse.Mods.HasFlag(KeyMods.Ctrl)) cb |= 16;

        if (_modes.MouseFormat == MouseFormat.Sgr)
        {
            var suffix = mouse.Action == MouseAction.Release && !isWheel ? 'm' : 'M';
            return WriteAscii($"\x1b[<{cb};{col};{row}{suffix}", destination);
        }

        if (_modes.MouseFormat == MouseFormat.Urxvt)
        {
            return WriteAscii($"\x1b[{cb + 32};{col};{row}M", destination);
        }

        // X10 / UTF-8 encoding
        var x = Math.Clamp(col, 1, 223);
        var y = Math.Clamp(row, 1, 223);
        if (destination.Length < 6) return 0;
        destination[0] = 0x1B;
        destination[1] = (byte)'[';
        destination[2] = (byte)'M';
        destination[3] = (byte)(32 + cb);
        destination[4] = (byte)(32 + x);
        destination[5] = (byte)(32 + y);
        return 6;
    }

    public static int EncodeFocus(bool focused, Span<byte> destination) =>
        WriteAscii(focused ? "\x1b[I" : "\x1b[O", destination);

    public static PasteOutcome EncodePaste(string text, bool bracketedPaste, bool allowUnsafe, IBufferWriter<byte> writer)
    {
        if (string.IsNullOrEmpty(text)) return PasteOutcome.Rejected;
        var sanitized = text;
        if (bracketedPaste && !allowUnsafe && text.Contains("\x1b[201~", StringComparison.Ordinal))
        {
            return PasteOutcome.Rejected;
        }
        if (bracketedPaste)
        {
            sanitized = text.Replace("\x1b[201~", string.Empty, StringComparison.Ordinal);
        }

        var encoded = TerminalInputEncoder.EncodePaste(sanitized, bracketedPaste);
        if (encoded.Length == 0) return PasteOutcome.Rejected;
        var span = writer.GetSpan(encoded.Length);
        encoded.CopyTo(span);
        writer.Advance(encoded.Length);
        return PasteOutcome.Written;
    }

    public void Dispose()
    {
    }

    private static int ResolveCtrlByte(TerminalKey key) => key switch
    {
        >= TerminalKey.A and <= TerminalKey.Z => (key - TerminalKey.A) + 1,
        TerminalKey.BracketLeft => 0x1B,
        TerminalKey.Backslash => 0x1C,
        TerminalKey.BracketRight => 0x1D,
        TerminalKey.Digit6 => 0x1E,
        TerminalKey.Minus => 0x1F,
        TerminalKey.Slash => 0x1F,
        TerminalKey.Digit2 => 0x00,
        _ => -1,
    };

    private static char ResolveAsciiChar(TerminalKey key, bool shift) => key switch
    {
        >= TerminalKey.A and <= TerminalKey.Z => (char)((shift ? 'A' : 'a') + (key - TerminalKey.A)),
        >= TerminalKey.Digit0 and <= TerminalKey.Digit9 when !shift => (char)('0' + (key - TerminalKey.Digit0)),
        TerminalKey.Minus => shift ? '_' : '-',
        TerminalKey.Equal => shift ? '+' : '=',
        TerminalKey.BracketLeft => shift ? '{' : '[',
        TerminalKey.BracketRight => shift ? '}' : ']',
        TerminalKey.Backslash => shift ? '|' : '\\',
        TerminalKey.Semicolon => shift ? ':' : ';',
        TerminalKey.Quote => shift ? '"' : '\'',
        TerminalKey.Comma => shift ? '<' : ',',
        TerminalKey.Period => shift ? '>' : '.',
        TerminalKey.Slash => shift ? '?' : '/',
        TerminalKey.Backquote => shift ? '~' : '`',
        _ => '\0',
    };

    private static int ResolveKittyCodepoint(TerminalKey key) => key switch
    {
        >= TerminalKey.A and <= TerminalKey.Z => 'a' + (key - TerminalKey.A),
        >= TerminalKey.Digit0 and <= TerminalKey.Digit9 => '0' + (key - TerminalKey.Digit0),
        TerminalKey.Enter => 13,
        TerminalKey.Escape => 27,
        TerminalKey.Tab => 9,
        TerminalKey.Backspace => 127,
        TerminalKey.Space => 32,
        TerminalKey.Minus => '-',
        TerminalKey.Equal => '=',
        TerminalKey.BracketLeft => '[',
        TerminalKey.BracketRight => ']',
        TerminalKey.Backslash => '\\',
        TerminalKey.Semicolon => ';',
        TerminalKey.Quote => '\'',
        TerminalKey.Comma => ',',
        TerminalKey.Period => '.',
        TerminalKey.Slash => '/',
        TerminalKey.Backquote => '`',
        _ => 0,
    };

    private static string? ToArcKeyName(TerminalKey key) => key switch
    {
        TerminalKey.Enter => "Enter",
        TerminalKey.Escape => "Escape",
        TerminalKey.Backspace => "Backspace",
        TerminalKey.Tab => "Tab",
        TerminalKey.Insert => "Insert",
        TerminalKey.Delete => "Delete",
        TerminalKey.Home => "Home",
        TerminalKey.End => "End",
        TerminalKey.PageUp => "PageUp",
        TerminalKey.PageDown => "PageDown",
        TerminalKey.ArrowUp => "ArrowUp",
        TerminalKey.ArrowDown => "ArrowDown",
        TerminalKey.ArrowLeft => "ArrowLeft",
        TerminalKey.ArrowRight => "ArrowRight",
        TerminalKey.F1 => "F1",
        TerminalKey.F2 => "F2",
        TerminalKey.F3 => "F3",
        TerminalKey.F4 => "F4",
        TerminalKey.F5 => "F5",
        TerminalKey.F6 => "F6",
        TerminalKey.F7 => "F7",
        TerminalKey.F8 => "F8",
        TerminalKey.F9 => "F9",
        TerminalKey.F10 => "F10",
        TerminalKey.F11 => "F11",
        TerminalKey.F12 => "F12",
        _ => null,
    };

    private static int WriteAscii(string text, Span<byte> destination)
    {
        if (text.Length > destination.Length) return 0;
        for (var i = 0; i < text.Length; i++) destination[i] = (byte)text[i];
        return text.Length;
    }

    private static int WriteByte(byte value, Span<byte> destination)
    {
        if (destination.IsEmpty) return 0;
        destination[0] = value;
        return 1;
    }
}
