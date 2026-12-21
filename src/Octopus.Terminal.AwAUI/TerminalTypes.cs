using AwA.Arc.Terminal;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Platform;
using AwAUI.Text;

namespace Octopus.Terminal.AwAUI;

/// <summary>Light or dark colour scheme reported to programs that query terminal appearance.</summary>
public enum ColorScheme
{
    Dark,
    Light,
}

/// <summary>What <see cref="TerminalCore.Clear"/> wipes.</summary>
public enum ClearTarget
{
    Viewport,
    All,
}

/// <summary>Lifecycle state of an OSC 133 / 633 shell-integration command block.</summary>
public enum CommandState
{
    Prompt,
    Input,
    Running,
    Finished,
    Abandoned,
}

/// <summary>Semantic prompt marker kind defined by OSC 133 / FinalTerm shell integration.</summary>
public enum SemanticPromptKind
{
    PromptStart,
    InputStart,
    OutputStart,
    CommandEnd,
}

/// <summary>Parsed OSC 133 / 633 semantic prompt transition.</summary>
public readonly record struct SemanticPromptEvent(
    SemanticPromptKind Kind,
    bool FreshLine,
    int? ExitCode,
    string? CommandLine,
    string? WorkingDirectory);

/// <summary>OSC 52 clipboard selection target.</summary>
public enum ClipboardTarget
{
    Standard,
    Selection,
    Primary,
    Secondary,
    Unused,
}

/// <summary>Outcome of an OSC 52 clipboard write request.</summary>
public enum ClipboardWriteResult
{
    Success,
    Denied,
}

/// <summary>Decision for an OSC 52 clipboard read request (always denied for security).</summary>
public enum ClipboardReadDecision
{
    Denied,
}

/// <summary>Details of an OSC 52 clipboard read query.</summary>
public readonly record struct PendingClipboardRead(ClipboardTarget Target);

/// <summary>Outcome of encoding a paste payload.</summary>
public enum PasteOutcome
{
    Written,
    Rejected,
}

/// <summary>Option/Alt key handling mode for keyboard encoding.</summary>
public enum OptionAsAlt
{
    None,
    Left,
    Right,
    Both,
}

/// <summary>Active mouse reporting protocol requested by a terminal program.</summary>
public enum MouseTracking
{
    None,
    X10,
    Normal,
    Button,
    Any,
}

/// <summary>Wire format for mouse reporting.</summary>
public enum MouseFormat
{
    X10,
    Utf8,
    Sgr,
    Urxvt,
}

/// <summary>Pointer button reported to terminal input routing.</summary>
public enum MouseButton
{
    None,
    Left,
    Middle,
    Right,
    WheelUp,
    WheelDown,
}

/// <summary>Pointer transition kind.</summary>
public enum MouseAction
{
    Press,
    Release,
    Motion,
}

/// <summary>Key event transition kind.</summary>
public enum KeyAction
{
    Press,
    Repeat,
    Release,
}

/// <summary>Modifier flags for terminal key and pointer routing.</summary>
[Flags]
public enum KeyMods
{
    None = 0,
    Shift = 1 << 0,
    Ctrl = 1 << 1,
    Alt = 1 << 2,
    Super = 1 << 3,
}

/// <summary>Physical/logical keys handled by terminal keymaps and input encoding.</summary>
public enum TerminalKey
{
    Unknown = 0,
    A,
    B,
    C,
    D,
    E,
    F,
    G,
    H,
    I,
    J,
    K,
    L,
    M,
    N,
    O,
    P,
    Q,
    R,
    S,
    T,
    U,
    V,
    W,
    X,
    Y,
    Z,
    Digit0,
    Digit1,
    Digit2,
    Digit3,
    Digit4,
    Digit5,
    Digit6,
    Digit7,
    Digit8,
    Digit9,
    Backquote,
    Backslash,
    BracketLeft,
    BracketRight,
    Comma,
    Equal,
    Minus,
    Period,
    Quote,
    Semicolon,
    Slash,
    Space,
    Enter,
    Escape,
    Backspace,
    Tab,
    Insert,
    Delete,
    Home,
    End,
    PageUp,
    PageDown,
    ArrowLeft,
    ArrowRight,
    ArrowUp,
    ArrowDown,
    F1,
    F2,
    F3,
    F4,
    F5,
    F6,
    F7,
    F8,
    F9,
    F10,
    F11,
    F12,
    F13,
    F14,
    F15,
    F16,
    F17,
    F18,
    F19,
    F20,
    F21,
    F22,
    F23,
    F24,
    ShiftLeft,
    ShiftRight,
    ControlLeft,
    ControlRight,
    AltLeft,
    AltRight,
    MetaLeft,
    MetaRight,
    CapsLock,
}

/// <summary>Normalized key event passed to keymaps and input encoding.</summary>
public readonly record struct KeyInput(
    TerminalKey Key,
    KeyAction Action,
    KeyMods Mods,
    uint UnshiftedCodepoint = 0,
    string? Text = null);

/// <summary>Normalized pointer event passed to terminal input routing.</summary>
public readonly record struct MouseInput(
    MouseAction Action,
    MouseButton Button,
    KeyMods Mods,
    double X,
    double Y);

/// <summary>Viewport and cell pixel geometry used for mouse coordinate encoding.</summary>
public readonly record struct MouseGeometry(
    double Width,
    double Height,
    double CellWidth,
    double CellHeight,
    double PadLeft,
    double PadTop,
    double PadRight,
    double PadBottom);

/// <summary>Snapshot of terminal input modes requested by the running program.</summary>
public readonly record struct InputModes(
    bool ApplicationCursorKeys,
    bool BracketedPaste,
    bool FocusEvents,
    bool AlternateScreen,
    bool AlternateScroll,
    MouseTracking MouseTracking,
    MouseFormat MouseFormat,
    byte KittyFlags)
{
    public static InputModes Defaults { get; } = new(
        ApplicationCursorKeys: false,
        BracketedPaste: false,
        FocusEvents: false,
        AlternateScreen: false,
        AlternateScroll: true,
        MouseTracking: MouseTracking.None,
        MouseFormat: MouseFormat.X10,
        KittyFlags: 0);
}

/// <summary>Event arguments for keyboard input delivered to <see cref="TerminalInputRouter"/>.</summary>
public sealed class TerminalKeyEventArgs(KeyInput input, KeyModifiers platformModifiers) : EventArgs
{
    public KeyInput Input { get; } = input;
    public KeyModifiers PlatformModifiers { get; } = platformModifiers;
    public bool Handled { get; set; }
}

/// <summary>Pointer event category delivered to <see cref="TerminalInputRouter"/>.</summary>
public enum TerminalPointerKind
{
    Press,
    Move,
    Release,
    Wheel,
}

/// <summary>Event arguments for pointer and wheel input delivered to <see cref="TerminalInputRouter"/>.</summary>
public sealed class TerminalPointerEventArgs(
    TerminalPointerKind kind,
    ViewportPoint cell,
    MouseInput mouse,
    MouseGeometry geometry,
    double wheelDelta) : EventArgs
{
    public TerminalPointerKind Kind { get; } = kind;
    public ViewportPoint Cell { get; } = cell;
    public MouseInput Mouse { get; } = mouse;
    public MouseGeometry Geometry { get; } = geometry;
    public double WheelDelta { get; } = wheelDelta;
    public bool Handled { get; set; }
}

/// <summary>Draw order slot for custom terminal render layers.</summary>
public enum TerminalLayerPlacement
{
    BelowText,
    AboveText,
    Overlay,
}

/// <summary>Render context passed to <see cref="ITerminalRenderLayer.Render"/>.</summary>
public readonly record struct TerminalRenderContext(
    FrameSnapshot? Frame,
    CellMetrics Metrics,
    Rect ContentBox,
    float Padding,
    TextEngine? TextEngine,
    float Scale)
{
    public Rect CellBounds(int row, int column, int spanColumns) => new(
        ContentBox.X + Padding + (column * Metrics.CellWidth),
        ContentBox.Y + Padding + (row * Metrics.CellHeight),
        spanColumns * Metrics.CellWidth,
        Metrics.CellHeight);
}

/// <summary>Custom vector/bitmap overlay rendered onto the terminal <see cref="AwAUI.UI.DrawingSurface"/>.</summary>
public interface ITerminalRenderLayer
{
    TerminalLayerPlacement Placement { get; }

    void Render(DrawingContext drawingContext, TerminalRenderContext context);
}

/// <summary>Reply profile advertised to terminal programs (DA1 / color scheme queries).</summary>
public readonly record struct TerminalReplyProfile(string Name, bool AdvertiseOsc52, ColorScheme Scheme);

/// <summary>Configuration used when creating or restoring a <see cref="TerminalCore"/>.</summary>
public sealed class TerminalCoreOptions(TerminalSize size)
{
    public TerminalSize Size { get; } = size;
    public int ScrollbackMaxLines { get; init; } = 10_000;
    public long ScrollbackMaxBytes { get; init; } = 8L * 1024 * 1024;
    public int ContinuationMaxBytes { get; init; } = 256 * 1024;
    public TerminalReplyProfile Replies { get; init; } = new("Octopus", AdvertiseOsc52: false, ColorScheme.Dark);
}

/// <summary>Side-effect callbacks invoked by <see cref="TerminalCore"/> while processing PTY output.</summary>
public interface ITerminalEffects
{
    void RenderHold(bool hold);
    void WriteToPty(ReadOnlySpan<byte> reply);
    void TitleChanged(string title);
    void Bell();
    ClipboardWriteResult ClipboardWrite(ClipboardTarget target, string mimeType, ReadOnlySpan<byte> data);
    ClipboardReadDecision ClipboardRead(in PendingClipboardRead request);
    void SemanticPrompt(in SemanticPromptEvent e);
    void UnknownOsc(ReadOnlySpan<byte> payload, bool truncated);
    void FullReset();
}

/// <summary>Conversions between AwAUI platform input types and terminal key/modifier enums.</summary>
public static class TerminalPlatformInput
{
    public static KeyMods ToKeyMods(KeyModifiers modifiers)
    {
        var result = KeyMods.None;
        if (modifiers.HasFlag(KeyModifiers.Shift)) result |= KeyMods.Shift;
        if (modifiers.HasFlag(KeyModifiers.Control)) result |= KeyMods.Ctrl;
        if (modifiers.HasFlag(KeyModifiers.Alt)) result |= KeyMods.Alt;
        if (modifiers.HasFlag(KeyModifiers.Meta)) result |= KeyMods.Super;
        return result;
    }

    public static TerminalKeyModifiers ToArcModifiers(KeyMods mods)
    {
        var result = TerminalKeyModifiers.None;
        if (mods.HasFlag(KeyMods.Shift)) result |= TerminalKeyModifiers.Shift;
        if (mods.HasFlag(KeyMods.Alt)) result |= TerminalKeyModifiers.Alt;
        if (mods.HasFlag(KeyMods.Ctrl)) result |= TerminalKeyModifiers.Control;
        if (mods.HasFlag(KeyMods.Super)) result |= TerminalKeyModifiers.Meta;
        return result;
    }

    public static TerminalKey FromPhysicalKey(PhysicalKey key) => key switch
    {
        PhysicalKey.KeyA => TerminalKey.A,
        PhysicalKey.KeyB => TerminalKey.B,
        PhysicalKey.KeyC => TerminalKey.C,
        PhysicalKey.KeyD => TerminalKey.D,
        PhysicalKey.KeyE => TerminalKey.E,
        PhysicalKey.KeyF => TerminalKey.F,
        PhysicalKey.KeyG => TerminalKey.G,
        PhysicalKey.KeyH => TerminalKey.H,
        PhysicalKey.KeyI => TerminalKey.I,
        PhysicalKey.KeyJ => TerminalKey.J,
        PhysicalKey.KeyK => TerminalKey.K,
        PhysicalKey.KeyL => TerminalKey.L,
        PhysicalKey.KeyM => TerminalKey.M,
        PhysicalKey.KeyN => TerminalKey.N,
        PhysicalKey.KeyO => TerminalKey.O,
        PhysicalKey.KeyP => TerminalKey.P,
        PhysicalKey.KeyQ => TerminalKey.Q,
        PhysicalKey.KeyR => TerminalKey.R,
        PhysicalKey.KeyS => TerminalKey.S,
        PhysicalKey.KeyT => TerminalKey.T,
        PhysicalKey.KeyU => TerminalKey.U,
        PhysicalKey.KeyV => TerminalKey.V,
        PhysicalKey.KeyW => TerminalKey.W,
        PhysicalKey.KeyX => TerminalKey.X,
        PhysicalKey.KeyY => TerminalKey.Y,
        PhysicalKey.KeyZ => TerminalKey.Z,
        PhysicalKey.Digit0 => TerminalKey.Digit0,
        PhysicalKey.Digit1 => TerminalKey.Digit1,
        PhysicalKey.Digit2 => TerminalKey.Digit2,
        PhysicalKey.Digit3 => TerminalKey.Digit3,
        PhysicalKey.Digit4 => TerminalKey.Digit4,
        PhysicalKey.Digit5 => TerminalKey.Digit5,
        PhysicalKey.Digit6 => TerminalKey.Digit6,
        PhysicalKey.Digit7 => TerminalKey.Digit7,
        PhysicalKey.Digit8 => TerminalKey.Digit8,
        PhysicalKey.Digit9 => TerminalKey.Digit9,
        PhysicalKey.Backquote => TerminalKey.Backquote,
        PhysicalKey.Backslash => TerminalKey.Backslash,
        PhysicalKey.BracketLeft => TerminalKey.BracketLeft,
        PhysicalKey.BracketRight => TerminalKey.BracketRight,
        PhysicalKey.Comma => TerminalKey.Comma,
        PhysicalKey.Equal => TerminalKey.Equal,
        PhysicalKey.Minus => TerminalKey.Minus,
        PhysicalKey.Period => TerminalKey.Period,
        PhysicalKey.Quote => TerminalKey.Quote,
        PhysicalKey.Semicolon => TerminalKey.Semicolon,
        PhysicalKey.Slash => TerminalKey.Slash,
        PhysicalKey.Space => TerminalKey.Space,
        PhysicalKey.Enter or PhysicalKey.NumpadEnter => TerminalKey.Enter,
        PhysicalKey.Escape => TerminalKey.Escape,
        PhysicalKey.Backspace => TerminalKey.Backspace,
        PhysicalKey.Tab => TerminalKey.Tab,
        PhysicalKey.Insert => TerminalKey.Insert,
        PhysicalKey.Delete => TerminalKey.Delete,
        PhysicalKey.Home => TerminalKey.Home,
        PhysicalKey.End => TerminalKey.End,
        PhysicalKey.PageUp => TerminalKey.PageUp,
        PhysicalKey.PageDown => TerminalKey.PageDown,
        PhysicalKey.ArrowLeft => TerminalKey.ArrowLeft,
        PhysicalKey.ArrowRight => TerminalKey.ArrowRight,
        PhysicalKey.ArrowUp => TerminalKey.ArrowUp,
        PhysicalKey.ArrowDown => TerminalKey.ArrowDown,
        PhysicalKey.F1 => TerminalKey.F1,
        PhysicalKey.F2 => TerminalKey.F2,
        PhysicalKey.F3 => TerminalKey.F3,
        PhysicalKey.F4 => TerminalKey.F4,
        PhysicalKey.F5 => TerminalKey.F5,
        PhysicalKey.F6 => TerminalKey.F6,
        PhysicalKey.F7 => TerminalKey.F7,
        PhysicalKey.F8 => TerminalKey.F8,
        PhysicalKey.F9 => TerminalKey.F9,
        PhysicalKey.F10 => TerminalKey.F10,
        PhysicalKey.F11 => TerminalKey.F11,
        PhysicalKey.F12 => TerminalKey.F12,
        PhysicalKey.F13 => TerminalKey.F13,
        PhysicalKey.F14 => TerminalKey.F14,
        PhysicalKey.F15 => TerminalKey.F15,
        PhysicalKey.F16 => TerminalKey.F16,
        PhysicalKey.F17 => TerminalKey.F17,
        PhysicalKey.F18 => TerminalKey.F18,
        PhysicalKey.F19 => TerminalKey.F19,
        PhysicalKey.F20 => TerminalKey.F20,
        PhysicalKey.F21 => TerminalKey.F21,
        PhysicalKey.F22 => TerminalKey.F22,
        PhysicalKey.F23 => TerminalKey.F23,
        PhysicalKey.F24 => TerminalKey.F24,
        PhysicalKey.ShiftLeft => TerminalKey.ShiftLeft,
        PhysicalKey.ShiftRight => TerminalKey.ShiftRight,
        PhysicalKey.ControlLeft => TerminalKey.ControlLeft,
        PhysicalKey.ControlRight => TerminalKey.ControlRight,
        PhysicalKey.AltLeft => TerminalKey.AltLeft,
        PhysicalKey.AltRight => TerminalKey.AltRight,
        PhysicalKey.MetaLeft => TerminalKey.MetaLeft,
        PhysicalKey.MetaRight => TerminalKey.MetaRight,
        PhysicalKey.CapsLock => TerminalKey.CapsLock,
        _ => TerminalKey.Unknown,
    };

    public static TerminalKey FromLogicalKey(string? key) => key switch
    {
        "Enter" => TerminalKey.Enter,
        "Escape" => TerminalKey.Escape,
        "Backspace" => TerminalKey.Backspace,
        "Tab" => TerminalKey.Tab,
        " " => TerminalKey.Space,
        "Insert" => TerminalKey.Insert,
        "Delete" => TerminalKey.Delete,
        "Home" => TerminalKey.Home,
        "End" => TerminalKey.End,
        "PageUp" => TerminalKey.PageUp,
        "PageDown" => TerminalKey.PageDown,
        "ArrowLeft" => TerminalKey.ArrowLeft,
        "ArrowRight" => TerminalKey.ArrowRight,
        "ArrowUp" => TerminalKey.ArrowUp,
        "ArrowDown" => TerminalKey.ArrowDown,
        "F1" => TerminalKey.F1,
        "F2" => TerminalKey.F2,
        "F3" => TerminalKey.F3,
        "F4" => TerminalKey.F4,
        "F5" => TerminalKey.F5,
        "F6" => TerminalKey.F6,
        "F7" => TerminalKey.F7,
        "F8" => TerminalKey.F8,
        "F9" => TerminalKey.F9,
        "F10" => TerminalKey.F10,
        "F11" => TerminalKey.F11,
        "F12" => TerminalKey.F12,
        { Length: 1 } s => s[0] switch
        {
            >= 'a' and <= 'z' => TerminalKey.A + (s[0] - 'a'),
            >= 'A' and <= 'Z' => TerminalKey.A + (s[0] - 'A'),
            >= '0' and <= '9' => TerminalKey.Digit0 + (s[0] - '0'),
            '`' or '~' => TerminalKey.Backquote,
            '\\' or '|' => TerminalKey.Backslash,
            '[' or '{' => TerminalKey.BracketLeft,
            ']' or '}' => TerminalKey.BracketRight,
            ',' or '<' => TerminalKey.Comma,
            '=' or '+' => TerminalKey.Equal,
            '-' or '_' => TerminalKey.Minus,
            '.' or '>' => TerminalKey.Period,
            '\'' or '"' => TerminalKey.Quote,
            ';' or ':' => TerminalKey.Semicolon,
            '/' or '?' => TerminalKey.Slash,
            _ => TerminalKey.Unknown,
        },
        _ => TerminalKey.Unknown,
    };

    public static MouseButton ToMouseButton(PointerButtons button) => button switch
    {
        PointerButtons.Left => MouseButton.Left,
        PointerButtons.Middle => MouseButton.Middle,
        PointerButtons.Right => MouseButton.Right,
        _ => MouseButton.None,
    };

    /// <summary>Creates a <see cref="TerminalSize"/> from cell counts and optional cell pixel dimensions.</summary>
    public static TerminalSize CreateSize(int columns, int rows, int cellWidthPx = 0, int cellHeightPx = 0) =>
        new(columns, rows, columns * Math.Max(0, cellWidthPx), rows * Math.Max(0, cellHeightPx));
}
