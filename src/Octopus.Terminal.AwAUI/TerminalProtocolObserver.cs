using System.Buffers;
using System.Buffers.Text;
using System.Text;

namespace Octopus.Terminal.AwAUI;

/// <summary>
/// Streaming VT protocol observer that complements <see cref="AwA.Arc.Terminal.ManagedVtBackend"/> with
/// Octopus-required protocol state and side effects: DECSET/DECRST input modes (mouse tracking/format,
/// focus events, alternate scroll, mode 2026 render hold), Kitty keyboard protocol stack, OSC 52 clipboard
/// writes, OSC 133/633 semantic prompts, DA1/color-scheme queries, and RIS full resets.
/// </summary>
internal sealed class TerminalProtocolObserver
{
    private const int MaxOscBytes = 2 * 1024 * 1024;
    private const int MaxCsiBytes = 256;

    private enum ParserState
    {
        Ground,
        Escape,
        Csi,
        Osc,
        OscEscape,
        StringSkip,
        StringSkipEscape,
    }

    private readonly ITerminalEffects? _effects;
    private readonly bool _advertiseOsc52;
    private ColorScheme _scheme;
    private ParserState _state = ParserState.Ground;
    private readonly byte[] _csiBuffer = new byte[MaxCsiBytes];
    private int _csiLength;
    private readonly MemoryStream _oscBuffer = new();
    private bool _oscTruncated;

    private readonly Stack<byte> _kittyStack = new();
    private InputModes _modes = InputModes.Defaults;

    public event Action<bool>? AlternateScreenTransition;

    public TerminalProtocolObserver(ITerminalEffects? effects, TerminalReplyProfile replies)
    {
        _effects = effects;
        _advertiseOsc52 = replies.AdvertiseOsc52;
        _scheme = replies.Scheme;
    }

    public InputModes Modes => _modes;

    public bool IsGround => _state == ParserState.Ground;

    public void SetScheme(ColorScheme scheme) => _scheme = scheme;

    public void Reset()
    {
        _state = ParserState.Ground;
        _csiLength = 0;
        ResetOscBuffer();
        _kittyStack.Clear();
        _modes = InputModes.Defaults;
    }

    public void RestoreModes(InputModes modes)
    {
        _modes = modes;
        _kittyStack.Clear();
        if (modes.KittyFlags != 0)
        {
            _kittyStack.Push(modes.KittyFlags);
        }
    }

    public void Feed(ReadOnlySpan<byte> data)
    {
        var i = 0;
        while (i < data.Length)
        {
            if (_state == ParserState.Ground)
            {
                var esc = data[i..].IndexOf((byte)0x1B);
                if (esc < 0) return;
                i += esc + 1;
                _state = ParserState.Escape;
                continue;
            }

            if (_state == ParserState.Osc)
            {
                var rem = data[i..];
                var term = rem.IndexOfAny((byte)0x07, (byte)0x1B);
                var slice = term >= 0 ? rem[..term] : rem;
                AppendOsc(slice);
                if (term < 0) return;
                var termByte = rem[term];
                i += term + 1;
                if (termByte == 0x07)
                {
                    DispatchOsc();
                    _state = ParserState.Ground;
                }
                else
                {
                    _state = ParserState.OscEscape;
                }
                continue;
            }

            if (_state == ParserState.StringSkip)
            {
                var rem = data[i..];
                var esc = rem.IndexOf((byte)0x1B);
                if (esc < 0) return;
                i += esc + 1;
                _state = ParserState.StringSkipEscape;
                continue;
            }

            var b = data[i++];
            switch (_state)
            {
                case ParserState.Escape:
                    if (b == (byte)'[')
                    {
                        _csiLength = 0;
                        _state = ParserState.Csi;
                    }
                    else if (b == (byte)']')
                    {
                        ResetOscBuffer();
                        _state = ParserState.Osc;
                    }
                    else if (b is (byte)'_' or (byte)'P' or (byte)'^' or (byte)'X')
                    {
                        _state = ParserState.StringSkip;
                    }
                    else if (b == (byte)'c')
                    {
                        // RIS: Full reset.
                        Reset();
                        _effects?.FullReset();
                    }
                    else if (b == 0x1B)
                    {
                        _state = ParserState.Escape;
                    }
                    else
                    {
                        _state = ParserState.Ground;
                    }
                    break;

                case ParserState.Csi:
                    if (b == 0x1B)
                    {
                        _csiLength = 0;
                        _state = ParserState.Escape;
                    }
                    else if (b is >= 0x40 and <= 0x7E)
                    {
                        DispatchCsi(_csiBuffer.AsSpan(0, _csiLength), b);
                        _csiLength = 0;
                        _state = ParserState.Ground;
                    }
                    else if (_csiLength < _csiBuffer.Length)
                    {
                        _csiBuffer[_csiLength++] = b;
                    }
                    break;

                case ParserState.OscEscape:
                    if (b == (byte)'\\')
                    {
                        DispatchOsc();
                        _state = ParserState.Ground;
                    }
                    else
                    {
                        ResetOscBuffer();
                        _state = b == 0x1B ? ParserState.Escape : ParserState.Ground;
                    }
                    break;

                case ParserState.StringSkipEscape:
                    if (b == (byte)'\\')
                    {
                        _state = ParserState.Ground;
                    }
                    else if (b == 0x1B)
                    {
                        _state = ParserState.StringSkipEscape;
                    }
                    else
                    {
                        _state = ParserState.StringSkip;
                    }
                    break;
            }
        }
    }

    private void AppendOsc(ReadOnlySpan<byte> slice)
    {
        if (slice.IsEmpty || _oscTruncated) return;
        if (_oscBuffer.Length + slice.Length > MaxOscBytes)
        {
            _oscTruncated = true;
            return;
        }
        _oscBuffer.Write(slice);
    }

    private void ResetOscBuffer()
    {
        _oscTruncated = false;
        if (_oscBuffer.Capacity > 64 * 1024)
        {
            _oscBuffer.SetLength(0);
            _oscBuffer.Capacity = 4096;
        }
        else
        {
            _oscBuffer.SetLength(0);
        }
    }

    private void DispatchCsi(ReadOnlySpan<byte> paramsBytes, byte finalByte)
    {
        if (finalByte is (byte)'h' or (byte)'l' && paramsBytes.Length > 0 && paramsBytes[0] == (byte)'?')
        {
            var enable = finalByte == (byte)'h';
            var remaining = paramsBytes[1..];
            while (!remaining.IsEmpty)
            {
                var sep = remaining.IndexOf((byte)';');
                var token = sep >= 0 ? remaining[..sep] : remaining;
                remaining = sep >= 0 ? remaining[(sep + 1)..] : ReadOnlySpan<byte>.Empty;
                if (Utf8Parser.TryParse(token, out int mode, out var consumed) && consumed == token.Length)
                {
                    ApplyDecPrivateMode(mode, enable);
                }
            }
            return;
        }

        if (finalByte == (byte)'u' && paramsBytes.Length > 0)
        {
            HandleKittyKeyboardCsi(paramsBytes);
            return;
        }

        if (finalByte == (byte)'c' && (paramsBytes.IsEmpty || (paramsBytes.Length == 1 && paramsBytes[0] == (byte)'0')))
        {
            // DA1 primary device attributes.
            var reply = _advertiseOsc52 ? "\x1b[?62;22;52c"u8 : "\x1b[?62;22c"u8;
            _effects?.WriteToPty(reply);
            return;
        }

        if (finalByte == (byte)'n' && paramsBytes.SequenceEqual("?996"u8))
        {
            // Color scheme DSR query.
            var reply = _scheme == ColorScheme.Dark ? "\x1b[?997;1n"u8 : "\x1b[?997;2n"u8;
            _effects?.WriteToPty(reply);
        }
    }

    private void ApplyDecPrivateMode(int mode, bool enable)
    {
        switch (mode)
        {
            case 1:
                _modes = _modes with { ApplicationCursorKeys = enable };
                break;
            case 9:
                _modes = _modes with { MouseTracking = enable ? MouseTracking.X10 : (_modes.MouseTracking == MouseTracking.X10 ? MouseTracking.None : _modes.MouseTracking) };
                break;
            case 1000:
                _modes = _modes with { MouseTracking = enable ? MouseTracking.Normal : (_modes.MouseTracking == MouseTracking.Normal ? MouseTracking.None : _modes.MouseTracking) };
                break;
            case 1002:
                _modes = _modes with { MouseTracking = enable ? MouseTracking.Button : (_modes.MouseTracking == MouseTracking.Button ? MouseTracking.None : _modes.MouseTracking) };
                break;
            case 1003:
                _modes = _modes with { MouseTracking = enable ? MouseTracking.Any : (_modes.MouseTracking == MouseTracking.Any ? MouseTracking.None : _modes.MouseTracking) };
                break;
            case 1004:
                _modes = _modes with { FocusEvents = enable };
                break;
            case 1005:
                _modes = _modes with { MouseFormat = enable ? MouseFormat.Utf8 : (_modes.MouseFormat == MouseFormat.Utf8 ? MouseFormat.X10 : _modes.MouseFormat) };
                break;
            case 1006:
                _modes = _modes with { MouseFormat = enable ? MouseFormat.Sgr : (_modes.MouseFormat == MouseFormat.Sgr ? MouseFormat.X10 : _modes.MouseFormat) };
                break;
            case 1007:
                _modes = _modes with { AlternateScroll = enable };
                break;
            case 1015:
                _modes = _modes with { MouseFormat = enable ? MouseFormat.Urxvt : (_modes.MouseFormat == MouseFormat.Urxvt ? MouseFormat.X10 : _modes.MouseFormat) };
                break;
            case 47:
            case 1047:
            case 1049:
                if (_modes.AlternateScreen != enable)
                {
                    _modes = _modes with { AlternateScreen = enable };
                    AlternateScreenTransition?.Invoke(enable);
                }
                break;
            case 2004:
                _modes = _modes with { BracketedPaste = enable };
                break;
            case 2026:
                _effects?.RenderHold(enable);
                break;
        }
    }

    private void HandleKittyKeyboardCsi(ReadOnlySpan<byte> paramsBytes)
    {
        var prefix = paramsBytes[0];
        var body = paramsBytes[1..];
        switch (prefix)
        {
            case (byte)'>':
            {
                var flags = 0;
                if (!body.IsEmpty)
                {
                    _ = Utf8Parser.TryParse(body, out flags, out _);
                }
                var clamped = (byte)(flags & 0x1F);
                _kittyStack.Push(clamped);
                _modes = _modes with { KittyFlags = clamped };
                break;
            }
            case (byte)'<':
            {
                var count = 1;
                if (!body.IsEmpty && Utf8Parser.TryParse(body, out int parsed, out _) && parsed > 0)
                {
                    count = parsed;
                }
                for (var i = 0; i < count && _kittyStack.Count > 0; i++)
                {
                    _kittyStack.Pop();
                }
                _modes = _modes with { KittyFlags = _kittyStack.Count > 0 ? _kittyStack.Peek() : (byte)0 };
                break;
            }
            case (byte)'=':
            {
                var sep = body.IndexOf((byte)';');
                var flagsSpan = sep >= 0 ? body[..sep] : body;
                var modeSpan = sep >= 0 ? body[(sep + 1)..] : ReadOnlySpan<byte>.Empty;
                var flags = 0;
                var op = 1;
                if (!flagsSpan.IsEmpty) _ = Utf8Parser.TryParse(flagsSpan, out flags, out _);
                if (!modeSpan.IsEmpty) _ = Utf8Parser.TryParse(modeSpan, out op, out _);
                var current = _modes.KittyFlags;
                var next = op switch
                {
                    2 => (byte)(current | (flags & 0x1F)),
                    3 => (byte)(current & ~(flags & 0x1F)),
                    _ => (byte)(flags & 0x1F),
                };
                if (_kittyStack.Count > 0) _kittyStack.Pop();
                _kittyStack.Push(next);
                _modes = _modes with { KittyFlags = next };
                break;
            }
            case (byte)'?':
            {
                var reply = Encoding.ASCII.GetBytes($"\x1b[?{_modes.KittyFlags}u");
                _effects?.WriteToPty(reply);
                break;
            }
        }
    }

    private void DispatchOsc()
    {
        var payload = _oscBuffer.GetBuffer().AsSpan(0, (int)_oscBuffer.Length);
        if (payload.IsEmpty)
        {
            ResetOscBuffer();
            return;
        }

        if (!_oscTruncated && payload.StartsWith("52;"u8))
        {
            HandleOsc52(payload[3..]);
            ResetOscBuffer();
            return;
        }

        if (!_oscTruncated && payload.StartsWith("133;"u8))
        {
            if (payload.StartsWith("133;E;"u8))
            {
                _effects?.UnknownOsc(payload, truncated: false);
            }
            else
            {
                HandleOsc133(payload[4..]);
            }
            ResetOscBuffer();
            return;
        }

        _effects?.UnknownOsc(payload, _oscTruncated);
        ResetOscBuffer();
    }

    private void HandleOsc52(ReadOnlySpan<byte> body)
    {
        var semi = body.IndexOf((byte)';');
        if (semi < 0) return;
        var targetSpan = body[..semi];
        var dataSpan = body[(semi + 1)..];
        var target = ParseClipboardTarget(targetSpan);

        if (dataSpan.Length == 1 && dataSpan[0] == (byte)'?')
        {
            var req = new PendingClipboardRead(target);
            _ = _effects?.ClipboardRead(in req);
            return;
        }

        if (dataSpan.IsEmpty)
        {
            _ = _effects?.ClipboardWrite(target, "text/plain", ReadOnlySpan<byte>.Empty);
            return;
        }

        var maxLen = Base64.GetMaxDecodedFromUtf8Length(dataSpan.Length);
        if (maxLen <= 0 || maxLen > TerminalSession.MaxOsc52ClipboardBytes + 4)
        {
            return;
        }

        var rented = ArrayPool<byte>.Shared.Rent(maxLen);
        try
        {
            if (TryDecodeBase64(dataSpan, rented, out var written))
            {
                _ = _effects?.ClipboardWrite(target, "text/plain", rented.AsSpan(0, written));
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static ClipboardTarget ParseClipboardTarget(ReadOnlySpan<byte> targetSpan)
    {
        if (targetSpan.IsEmpty) return ClipboardTarget.Standard;
        foreach (var b in targetSpan)
        {
            switch (b)
            {
                case (byte)'c': return ClipboardTarget.Standard;
                case (byte)'p': return ClipboardTarget.Primary;
                case (byte)'s': return ClipboardTarget.Selection;
                case (byte)'q': return ClipboardTarget.Secondary;
            }
        }
        return ClipboardTarget.Unused;
    }

    private static bool TryDecodeBase64(ReadOnlySpan<byte> input, byte[] destination, out int written)
    {
        written = 0;
        var start = 0;
        var end = input.Length;
        while (start < end && input[start] <= (byte)' ') start++;
        while (end > start && input[end - 1] <= (byte)' ') end--;
        if (start >= end) return true;
        var trimmed = input[start..end];
        if ((trimmed.Length & 3) == 0 && Base64.DecodeFromUtf8(trimmed, destination, out _, out written) == OperationStatus.Done)
        {
            return true;
        }
        var clean = ArrayPool<byte>.Shared.Rent(trimmed.Length);
        try
        {
            var len = 0;
            for (var i = 0; i < trimmed.Length; i++)
            {
                var b = trimmed[i];
                if (b > (byte)' ') clean[len++] = b;
            }
            if ((len & 3) != 0) return false;
            return Base64.DecodeFromUtf8(clean.AsSpan(0, len), destination, out _, out written) == OperationStatus.Done;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(clean);
        }
    }

    private void HandleOsc133(ReadOnlySpan<byte> rest)
    {
        if (rest.IsEmpty) return;
        switch (rest[0])
        {
            case (byte)'A':
                _effects?.SemanticPrompt(new SemanticPromptEvent(SemanticPromptKind.PromptStart, true, null, null, null));
                break;
            case (byte)'B':
                _effects?.SemanticPrompt(new SemanticPromptEvent(SemanticPromptKind.InputStart, true, null, null, null));
                break;
            case (byte)'C':
                _effects?.SemanticPrompt(new SemanticPromptEvent(SemanticPromptKind.OutputStart, true, null, null, null));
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
                _effects?.SemanticPrompt(new SemanticPromptEvent(SemanticPromptKind.CommandEnd, true, exitCode, null, null));
                break;
            }
        }
    }
}
