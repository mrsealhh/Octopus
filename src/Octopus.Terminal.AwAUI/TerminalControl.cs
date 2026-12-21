using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using AwA.Arc.Terminal;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Graphics.Text;
using AwAUI.Platform;
using AwAUI.Text;
using AwAUI.Threading;
using AwAUI.UI;
using Octopus.Core.Terminals;
using Octopus.Terminal.AwAUI.CommandBlocks;
using Octopus.Terminal.AwAUI.InlineImages;

namespace Octopus.Terminal.AwAUI;

/// <summary>
/// Native AwAUI terminal control backed by <see cref="TerminalSession"/>, <see cref="AwA.Arc.Terminal"/>
/// primitives, and a zero-rebuild <see cref="DrawingSurface"/>. High-frequency PTY output only triggers
/// <see cref="DrawingSurfaceElement.InvalidatePaint()"/> without rebuilding the component tree.
/// </summary>
public sealed class TerminalControl : Component
{
    private const string DefaultFontFamily = "Menlo, Cascadia Mono, Consolas, DejaVu Sans Mono, monospace";
    private const float ScrollbarWidth = 10f;
    private static readonly TerminalSize DefaultBackgroundGrid = new(80, 24, 0, 0);
    private static readonly Stroke ThinStroke = new(1f);
    private static readonly Stroke CursorHollowStroke = new(1.25f);
    private static readonly KeyMods ModifierMask = KeyMods.Shift | KeyMods.Ctrl | KeyMods.Alt | KeyMods.Super;

    private readonly Ref<Element> _surfaceRef = new();
    private readonly Ref<Element> _markCleanButtonRef = new();
    private readonly Ref<Element> _restartButtonRef = new();
    private readonly TerminalRowCache _rowCache = new(512);
    private readonly TerminalInlineImageLayer _inlineImagesBelow;
    private readonly TerminalInlineImageLayer _inlineImagesAbove;
    private readonly TerminalCommandBlockLayer _commandBlocksLayer;
    private readonly SelectionOverlay _overlay;
    private readonly TerminalImeClient _imeClient;
    private readonly Action<DrawingSurfacePaintContext> _drawSurface;
    private readonly Action<Rect, float> _contentBoxChanged;
    private readonly Action _invalidateSurfaceAction;

    // Imperative render state (mutated without touching State<T> or triggering Build())
    private FrameSnapshot? _frame;
    private Rect _lastContentBox;
    private float _lastScale = 1f;
    private CellMetrics _metrics = CellMetrics.FromFont(13f, 1.2);
    private string[] _fontFamilyList = ParseFontFamilies(DefaultFontFamily);
    private bool _surfaceFocused;
    private string _imeCompositionText = string.Empty;
    private bool _scrollbarDragging;
    private float _scrollbarDragOffsetY;
    private long _paintCount;
    private long _buildCount;

    // Configuration properties
    private string _fontFamily = DefaultFontFamily;
    private float _fontSize = 13f;
    private double _lineHeight = 1.2;
    private float _padding = 8f;
    private int _scrollbackLines = 10_000;
    private ITerminalKeymap _keymap = TerminalKeymaps.ForCurrentPlatform();
    private string _exitedMessageFormat = "Process exited ({0}). Press Enter to restart.";
    private string _recoveryMessage = "Collaboration paste was cancelled before submit. Clear the terminal prompt or restart, then confirm when input is clean.";
    private string _recoveryFocusHintFormat = "Press {0} to focus actions.";
    private string _recoveryConfirmLabel = "Input is clean";
    private string _recoveryRestartLabel = "Restart";
    private bool _confirmMultilinePaste = true;
    private bool _enableInlineImages = true;
    private int _inlineImageMaxMemoryMb = 32;
    private int _inlineImageMaxSingleMb = 8;
    private bool _enableShellIntegration = true;
    private Node? _searchBar;
    private string? _dropOverlayHint;

    // Low-frequency chrome state (rebuilds only when bar visibility / text changes)
    private bool _dropOverlayVisible;
    private bool _messageVisible;
    private string _messageText = string.Empty;
    private bool _recoveryVisible;
    private bool _restartingFromRecovery;
    private bool _searchOpen;
    private string _searchQuery = string.Empty;
    private long _searchTotal;
    private long? _searchPosition;

    // Session & link state
    private Func<string, TerminalLaunch?>? _launchFactory;
    private LaunchSpec? _spec;
    private ITerminalConnectionFactory? _factory;
    private TerminalSession? _session;
    private Action<long, string, TerminalExit>? _linkExitedHandler;
    private TerminalSessionRegistry? _registry;
    private string? _key;
    private TerminalInputRouter? _router;
    private TerminalSession? _displayedRecoverySession;
    private TerminalPendingInputRecovery? _displayedRecovery;
    private bool _hostVisible = true;
    private bool _dark = true;
    private bool _startFailed;
    private bool _startWhenHidden;
    private string? _title;
    private bool _isRunning;
    private int? _exitCode;

    // Hover link & path probe state
    private RowSnapshot? _hoverAnchorRow;
    private LinkHit? _hoverLink;
    private ViewportPoint _hoverCell = new(-1, -1);
    private bool _lastLinkHeld;
    private string? _pendingLink;
    private string? _lastHoverToolTip;
    private const long PathExistsCacheTtlMs = 3000;
    private readonly ConcurrentDictionary<string, (bool Exists, long Tick)> _pathExistsCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _pathProbesInFlight = new(StringComparer.Ordinal);

    public TerminalControl()
    {
        _invalidateSurfaceAction = InvalidateSurfaceIfOnScreen;
        _drawSurface = PaintSurface;
        _contentBoxChanged = OnContentBoxChanged;
        _overlay = new SelectionOverlay(InvalidateSurface);
        _imeClient = new TerminalImeClient(this);
        _inlineImagesBelow = new TerminalInlineImageLayer(
            TerminalLayerPlacement.BelowText,
            () => _session?.InlineImages,
            () => _enableInlineImages,
            InvalidateSurfaceIfOnScreen,
            GetDispatcher);
        _inlineImagesAbove = new TerminalInlineImageLayer(
            TerminalLayerPlacement.AboveText,
            () => _session?.InlineImages,
            () => _enableInlineImages,
            InvalidateSurfaceIfOnScreen,
            GetDispatcher);
        _commandBlocksLayer = new TerminalCommandBlockLayer(
            () => _session?.CommandBlocks,
            () => _enableShellIntegration);
    }

    public string FontFamily
    {
        get => _fontFamily;
        set
        {
            var next = string.IsNullOrWhiteSpace(value) ? DefaultFontFamily : value;
            if (string.Equals(_fontFamily, next, StringComparison.Ordinal)) return;
            _fontFamily = next;
            _fontFamilyList = ParseFontFamilies(next);
            RefitGrid();
        }
    }

    public float FontSize
    {
        get => _fontSize;
        set
        {
            var clamped = Math.Clamp(value, 6f, 72f);
            if (MathF.Abs(_fontSize - clamped) < 0.01f) return;
            _fontSize = clamped;
            RecomputeMetrics();
            RefitGrid();
        }
    }

    public double LineHeight
    {
        get => _lineHeight;
        set
        {
            var clamped = Math.Clamp(value, 0.8, 2.5);
            if (Math.Abs(_lineHeight - clamped) < 0.001) return;
            _lineHeight = clamped;
            RecomputeMetrics();
            RefitGrid();
        }
    }

    public float Padding
    {
        get => _padding;
        set
        {
            var clamped = Math.Clamp(value, 0f, 48f);
            if (MathF.Abs(_padding - clamped) < 0.01f) return;
            _padding = clamped;
            RefitGrid();
        }
    }

    public int ScrollbackLines
    {
        get => _scrollbackLines;
        set => _scrollbackLines = Math.Max(100, value);
    }

    public ITerminalKeymap Keymap
    {
        get => _keymap;
        set
        {
            _keymap = value ?? TerminalKeymaps.ForCurrentPlatform();
            if (_recoveryVisible) InvalidateChrome();
        }
    }

    public string ExitedMessageFormat
    {
        get => _exitedMessageFormat;
        set => _exitedMessageFormat = value ?? "Process exited ({0}). Press Enter to restart.";
    }

    public string RecoveryMessage
    {
        get => _recoveryMessage;
        set
        {
            _recoveryMessage = value ?? string.Empty;
            if (_recoveryVisible) InvalidateChrome();
        }
    }

    public string RecoveryFocusHintFormat
    {
        get => _recoveryFocusHintFormat;
        set
        {
            _recoveryFocusHintFormat = value ?? string.Empty;
            if (_recoveryVisible) InvalidateChrome();
        }
    }

    public string RecoveryConfirmLabel
    {
        get => _recoveryConfirmLabel;
        set
        {
            _recoveryConfirmLabel = value ?? "Input is clean";
            if (_recoveryVisible) InvalidateChrome();
        }
    }

    public string RecoveryRestartLabel
    {
        get => _recoveryRestartLabel;
        set
        {
            _recoveryRestartLabel = value ?? "Restart";
            if (_recoveryVisible) InvalidateChrome();
        }
    }

    public bool ConfirmMultilinePaste
    {
        get => _confirmMultilinePaste;
        set => _confirmMultilinePaste = value;
    }

    public bool EnableInlineImages
    {
        get => _enableInlineImages;
        set
        {
            if (_enableInlineImages == value) return;
            _enableInlineImages = value;
            ApplyInlineImageSettings();
        }
    }

    public int InlineImageMaxMemoryMb
    {
        get => _inlineImageMaxMemoryMb;
        set
        {
            if (_inlineImageMaxMemoryMb == value) return;
            _inlineImageMaxMemoryMb = value;
            ApplyInlineImageSettings();
        }
    }

    public int InlineImageMaxSingleMb
    {
        get => _inlineImageMaxSingleMb;
        set
        {
            if (_inlineImageMaxSingleMb == value) return;
            _inlineImageMaxSingleMb = value;
            ApplyInlineImageSettings();
        }
    }

    public bool EnableShellIntegration
    {
        get => _enableShellIntegration;
        set
        {
            if (_enableShellIntegration == value) return;
            _enableShellIntegration = value;
            if (_session is { } session) session.EnableShellIntegration = value;
            InvalidateSurface();
        }
    }

    public bool BoldIsBright { get; set; } = true;
    public double MinimumContrastRatio { get; set; } = 1.0;
    public TerminalUnfocusedCursorStyle UnfocusedCursorStyle { get; set; } = TerminalUnfocusedCursorStyle.Hollow;
    public float CursorBarWidth { get; set; } = 2f;

    public Func<string, PastePreview, Task<bool>>? PasteConfirmer { get; set; }

    public Node? SearchBar
    {
        get => _searchBar;
        set
        {
            if (ReferenceEquals(_searchBar, value)) return;
            _searchBar = value;
            if (_searchOpen) InvalidateChrome();
        }
    }

    public bool IsSearchOpen => _searchOpen;
    public string SearchQuery => _searchQuery;
    public long SearchTotal => _searchTotal;
    public long? SearchPosition => _searchPosition;

    public event EventHandler? SearchChanged;
    public event EventHandler? SearchFocusRequested;
    public event EventHandler<string>? LinkActivated;
    public event EventHandler<TerminalLinkActivatedEventArgs>? LinkActivatedDetails;
    public event EventHandler<TerminalPathActivatedEventArgs>? PathActivated;

    public bool PathLinksEnabled { get; set; } = true;
    public bool IsMirror { get; set; }

    public bool IsDarkTheme
    {
        get => _dark;
        set => ApplyTheme(value);
    }

    public string? Title
    {
        get => _title;
        private set => _title = value;
    }

    public bool IsRunning
    {
        get => _isRunning;
        private set => _isRunning = value;
    }

    public int? ExitCode
    {
        get => _exitCode;
        private set => _exitCode = value;
    }

    public string? HoverToolTip => _lastHoverToolTip;
    public CellMetrics Metrics => _metrics;
    public long PaintCount => Volatile.Read(ref _paintCount);
    public long BuildCount => Volatile.Read(ref _buildCount);

    public event EventHandler<string>? TitleChanged;
    public event EventHandler<int?>? Exited;
    public event EventHandler<TerminalLinkExitedEventArgs>? LinkExited;
    public event EventHandler<Exception>? StartFailed;
    public event EventHandler? Bell;
    public event EventHandler<TerminalCommandBlock>? CommandBlockContextRequested;
    public event EventHandler? FrameUpdated;
    public event EventHandler? PendingInputRecoveryChanged;

    public TerminalPendingInputRecovery? PendingInputRecovery => _session?.GetPendingInputRecovery();

    public Func<IReadOnlyList<string>, Task<bool>>? ExternalFileDropHandler { get; set; }

    public string? DropOverlayHint
    {
        get => _dropOverlayHint;
        set
        {
            if (string.Equals(_dropOverlayHint, value, StringComparison.Ordinal)) return;
            _dropOverlayHint = value;
            if (_dropOverlayVisible) InvalidateChrome();
        }
    }

    public (int Columns, int Rows)? ViewGridSize
    {
        get
        {
            if (_lastContentBox.Width <= 0f || _lastContentBox.Height <= 0f) return null;
            var grid = GridSizeFor(_lastContentBox.Size);
            return grid.Columns < 2 ? null : (grid.Columns, grid.Rows);
        }
    }

    public (int Columns, int Rows)? GridSize =>
        _session?.Read(c => ((int, int)?)(c.Size.Columns, c.Size.Rows));

    public void ApplyTheme(bool dark)
    {
        if (dark == _dark && _session is not null) return;
        _dark = dark;
        _overlay.SetSelectionColor(TerminalPalettes.SelectionColorFor(_dark));
        _session?.SetPalette(TerminalPalettes.For(_dark), TerminalPalettes.SchemeFor(_dark));
        InvalidateSurface();
        if (_messageVisible || _recoveryVisible || _dropOverlayVisible)
        {
            InvalidateChrome();
        }
    }

    public async Task<bool> CopyBlockOutputAsync(long blockId)
    {
        var text = _session?.ReadBlockOutput(blockId);
        if (string.IsNullOrEmpty(text)) return false;
        await SetClipboardTextAsync(text).ConfigureAwait(true);
        return true;
    }

    public bool RerunCommandBlock(long blockId) => _session?.RerunBlock(blockId) == true;
    public bool ToggleCommandBlockCollapse(long blockId) => _session?.CommandBlocks.ToggleCollapse(blockId) == true;
    public bool JumpToPreviousFailedCommand() => _session?.JumpToPreviousFailedCommand() == true;

    public void SearchInCommandBlock(long blockId)
    {
        OpenSearch();
        var block = _session?.CommandBlocks.FindById(blockId);
        if (block is not null && !string.IsNullOrWhiteSpace(block.CommandLine))
        {
            SetSearchQuery(block.CommandLine);
        }
    }

    public bool MarkInputClean()
    {
        if (_session is not { } session) return false;
        var cleared = session.MarkInputClean();
        UpdateRecoveryBar();
        return cleared;
    }

    public void Start(LaunchSpec spec, ITerminalConnectionFactory factory) => Start(spec, factory, null, null);

    public void Start(LaunchSpec spec, ITerminalConnectionFactory factory, TerminalSessionRegistry? registry, string? key, bool startWhenHidden = false) =>
        Start(_ => new TerminalLaunch(spec), factory, registry, key, initialSpec: spec, startWhenHidden: startWhenHidden);

    public void Start(Func<string, TerminalLaunch?> launchFactory, ITerminalConnectionFactory factory, TerminalSessionRegistry? registry = null, string? key = null, bool startWhenHidden = false) =>
        Start(launchFactory, factory, registry, key, initialSpec: null, startWhenHidden: startWhenHidden);

    private void Start(Func<string, TerminalLaunch?> launchFactory, ITerminalConnectionFactory factory, TerminalSessionRegistry? registry, string? key, LaunchSpec? initialSpec, bool startWhenHidden)
    {
        var old = _session;
        var (oldRegistry, oldKey) = (_registry, _key);
        DetachSession();
        if (old is not null)
        {
            _ = oldRegistry is not null && oldKey is not null ? oldRegistry.CloseAsync(oldKey, old) : old.DisposeAsync().AsTask();
        }
        (_registry, _key) = registry is not null && key is not null ? (registry, key) : (null, null);
        _launchFactory = launchFactory;
        _spec = initialSpec;
        _factory = factory;
        _startFailed = false;
        _startWhenHidden = startWhenHidden;
        Title = null;
        ExitCode = null;
        IsRunning = false;
        HideMessage();
        TryStartSession();
    }

    public void EnsureStartedWhenHidden()
    {
        _startWhenHidden = true;
        TryStartSession();
    }

    public async Task RestartAsync()
    {
        if (_launchFactory is null || _factory is null) return;
        if (_session is not { } session)
        {
            _startFailed = false;
            HideMessage();
            TryStartSession();
            return;
        }
        HideMessage();
        ExitCode = null;
        try
        {
            await session.RestartAsync().ConfigureAwait(true);
            if (ReferenceEquals(_session, session))
            {
                _spec = session.Spec;
                IsRunning = session.IsRunning;
                UpdateRecoveryBar();
            }
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_session, session))
            {
                ShowMessage(ex.Message);
                IsRunning = false;
                UpdateRecoveryBar();
            }
        }
    }

    public async Task CloseAsync()
    {
        var session = _session;
        var (registry, key) = (_registry, _key);
        DetachSession();
        _launchFactory = null;
        _spec = null;
        _factory = null;
        _startWhenHidden = false;
        (_registry, _key) = (null, null);
        IsRunning = false;
        if (session is null) return;
        if (registry is not null && key is not null) await registry.CloseAsync(key, session).ConfigureAwait(false);
        else await session.DisposeAsync().ConfigureAwait(false);
    }

    public void OpenSearch()
    {
        if (_searchBar is null || _session is null) return;
        _searchOpen = true;
        InvalidateChrome();
        SearchChanged?.Invoke(this, EventArgs.Empty);
        SearchFocusRequested?.Invoke(this, EventArgs.Empty);
    }

    public void CloseSearch()
    {
        if (!_searchOpen) return;
        _searchOpen = false;
        _searchQuery = string.Empty;
        (_searchTotal, _searchPosition) = (0, null);
        _session?.SetSearch(string.Empty);
        InvalidateChrome();
        SearchChanged?.Invoke(this, EventArgs.Empty);
        FocusTerminal();
    }

    public void SetSearchQuery(string query)
    {
        _searchQuery = query;
        _session?.SetSearch(query);
        if (query.Length == 0) (_searchTotal, _searchPosition) = (0, null);
        SearchChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SearchNext() => _session?.SearchForward();
    public void SearchPrevious() => _session?.SearchBackward();

    public void FocusTerminal() => _surfaceRef.Current?.Focus();

    public bool FocusRecovery()
    {
        if (!_recoveryVisible) return false;
        if (_markCleanButtonRef.Current?.Focus() == true) return true;
        if (!_restartingFromRecovery && _restartButtonRef.Current?.Focus() == true) return true;
        return false;
    }

    public Task<bool> HasRunningChildAsync() => _session?.HasRunningChildAsync() ?? Task.FromResult(false);

    public void SendText(string text) => _session?.Send(text);

    public void PasteText(string text)
    {
        if (!IsRunning || _router is null || string.IsNullOrEmpty(text)) return;
        ReclaimSize();
        _router.PasteText(text);
        FocusTerminal();
    }

    public bool DropPaths(IEnumerable<string> paths, bool? isWindows = null)
    {
        if (!IsRunning || _router is null) return false;
        var formatted = TerminalFileDrop.FormatPaths(paths, isWindows);
        if (string.IsNullOrEmpty(formatted)) return false;
        ReclaimSize();
        _router.PasteText(formatted);
        FocusTerminal();
        return true;
    }

    public void SendKey(TerminalKey key, KeyMods mods = KeyMods.None) => _router?.SendKey(key, mods);

    public string ReadScreenText() => _session?.ReadText() ?? string.Empty;

    public IReadOnlyList<string> ExtractVisibleWebUrls() =>
        _frame is { } frame ? TerminalLinks.ExtractWebUrls(frame) : [];

    public string ReadVisibleTailText(int maxLines = 16)
    {
        var frame = _frame ?? _session?.Read(static c => c.CaptureFrame(force: true));
        if (frame is null || frame.Rows.Length == 0 || maxLines <= 0) return string.Empty;
        var rows = frame.Rows;
        var lastRow = rows.Length - 1;
        while (lastRow >= 0 && IsRowBlank(rows[lastRow])) lastRow--;
        if (lastRow < 0) return string.Empty;
        var firstRow = Math.Max(0, lastRow - maxLines + 1);
        var sb = new StringBuilder((lastRow - firstRow + 1) * 64);
        for (var r = firstRow; r <= lastRow; r++)
        {
            if (r > firstRow) sb.Append('\n');
            AppendRowTrimmed(sb, rows[r]);
        }
        return sb.ToString();
    }

    public void SetHostVisible(bool visible)
    {
        _hostVisible = visible;
        _session?.SetVisible(IsOnScreen());
    }

    public void TrimVisualCaches()
    {
        _inlineImagesBelow.ClearBitmaps();
        _inlineImagesAbove.ClearBitmaps();
        _rowCache.Clear();
    }

    public TerminalSize GridSizeFor(Size size)
    {
        var usableW = MathF.Max(0f, size.Width - (_padding * 2f) - ScrollbarWidth);
        var usableH = MathF.Max(0f, size.Height - (_padding * 2f));
        var cellW = MathF.Max(1f, _metrics.CellWidth);
        var cellH = MathF.Max(1f, _metrics.CellHeight);
        var cols = Math.Max(1, (int)MathF.Floor(usableW / cellW));
        var rows = Math.Max(1, (int)MathF.Floor(usableH / cellH));
        var cellPxW = Math.Max(1, (int)MathF.Round(cellW * _lastScale));
        var cellPxH = Math.Max(1, (int)MathF.Round(cellH * _lastScale));
        return new TerminalSize(cols, rows, cols * cellPxW, rows * cellPxH);
    }

    protected override void OnMount()
    {
        base.OnMount();
        TerminalPalettes.Changed += OnPaletteChanged;
        _overlay.SetSelectionColor(TerminalPalettes.SelectionColorFor(_dark));
        RecomputeMetrics();
        if (_session is not null)
        {
            _session.SetDispatcher(GetDispatcher());
            _session.SetPalette(TerminalPalettes.For(_dark), TerminalPalettes.SchemeFor(_dark));
            RecomputeGrid();
            _session.SetVisible(IsOnScreen());
            if (_frame is null) _session.ForceFlush();
        }
        else
        {
            RecomputeGrid();
        }
    }

    protected override void OnUnmount()
    {
        TerminalPalettes.Changed -= OnPaletteChanged;
        if (_dropOverlayVisible) _dropOverlayVisible = false;
        _session?.SetVisible(false);
        TrimVisualCaches();
        base.OnUnmount();
    }

    protected override Node Build()
    {
        Interlocked.Increment(ref _buildCount);

        var palette = TerminalPalettes.For(_dark);
        var bg = ToColor(palette.Background);
        var fg = ToColor(palette.Foreground);
        var bgCss = FormatRgba(bg, (float)TerminalPalettes.BackgroundOpacityFor(_dark));
        var fgCss = FormatRgba(fg, 1f);

        var surface = new DrawingSurface
        {
            Ref = _surfaceRef,
            Style = "flex: 1; width: 100%; height: 100%; min-width: 0; min-height: 0; cursor: text;",
            ClipToBounds = true,
            AlwaysRepaint = false,
            TabIndex = 0,
            Draw = _drawSurface,
            TextInputClient = _imeClient,
            OnContentBoxChanged = _contentBoxChanged,
            OnKeyDown = OnSurfaceKeyDown,
            OnKeyUp = OnSurfaceKeyUp,
            OnPointerDown = OnSurfacePointerDown,
            OnPointerMove = OnSurfacePointerMove,
            OnPointerUp = OnSurfacePointerUp,
            OnPointerCancel = OnSurfacePointerCancel,
            OnWheel = OnSurfaceWheel,
            OnFocus = OnSurfaceFocus,
            OnBlur = OnSurfaceBlur,
            OnDragEnter = OnSurfaceDragOver,
            OnDragOver = OnSurfaceDragOver,
            OnDragLeave = OnSurfaceDragLeave,
            OnDrop = OnSurfaceDrop,
        };

        var surfaceChildren = new NodeList { surface };

        if (_dropOverlayVisible)
        {
            var dropChildren = new NodeList();
            if (!string.IsNullOrWhiteSpace(_dropOverlayHint))
            {
                dropChildren.Add(new Div
                {
                    Style = $"padding: 6px 12px; border-radius: 6px; border: 1px solid {FormatRgba(fg, 0.45f)}; background: {FormatRgba(bg, 0.92f)};",
                    Children = new NodeList
                    {
                        new Text(_dropOverlayHint)
                        {
                            Style = $"font-size: 12px; font-weight: 600; color: {fgCss};",
                        },
                    },
                });
            }
            surfaceChildren.Add(new Div
            {
                Style = $"position: absolute; inset: 6px; border-radius: 6px; border: 2px solid {FormatRgba(fg, 0.45f)}; background: {FormatRgba(fg, 0.06f)}; display: flex; align-items: center; justify-content: center; pointer-events: none;",
                Children = dropChildren,
            });
        }

        if (_messageVisible)
        {
            surfaceChildren.Add(new Div
            {
                Style = $"position: absolute; left: 0; right: 0; bottom: 0; padding: 6px 12px; background: {FormatRgba(fg, 0.14f)}; pointer-events: none;",
                Children = new NodeList
                {
                    new Text(_messageText)
                    {
                        Style = $"font-size: 12px; color: {fgCss};",
                    },
                },
            });
        }

        if (_searchOpen && _searchBar is not null)
        {
            surfaceChildren.Add(new Div
            {
                Style = "position: absolute; top: 10px; right: 14px;",
                Children = new NodeList { _searchBar },
            });
        }

        var rootChildren = new NodeList
        {
            new Div
            {
                Style = "position: relative; flex: 1; min-height: 0; min-width: 0; display: flex;",
                Children = surfaceChildren,
            },
        };

        if (_recoveryVisible)
        {
            var shortcut = _keymap.FormatShortcut(TerminalShortcut.FocusRecovery);
            var hint = FormatRecoveryFocusHint(_recoveryFocusHintFormat, shortcut);
            var combinedMessage = CombineRecoveryMessage(_recoveryMessage, hint);

            rootChildren.Add(new Div
            {
                Id = "PendingInputRecoveryBar",
                Style = $"display: flex; flex-direction: row; align-items: center; justify-content: space-between; gap: 12px; padding: 6px 12px; background: {FormatRgba(bg, 1f)}; border-top: 1px solid {FormatRgba(fg, 0.35f)};",
                OnKeyDownCapture = OnRecoveryBarKeyDown,
                Children = new NodeList
                {
                    new Text(combinedMessage)
                    {
                        Style = $"flex: 1; font-size: 12px; color: {fgCss};",
                    },
                    new Div
                    {
                        Style = "display: flex; flex-direction: row; align-items: center; gap: 6px;",
                        Children = new NodeList
                        {
                            new Div
                            {
                                Id = "MarkInputCleanButton",
                                Ref = _markCleanButtonRef,
                                TabIndex = 0,
                                AriaLabel = _recoveryConfirmLabel,
                                Style = $"padding: 4px 10px; border-radius: 4px; border: 1px solid {FormatRgba(fg, 0.35f)}; cursor: pointer;",
                                OnClick = _ => OnMarkCleanButtonClicked(),
                                Children = new NodeList
                                {
                                    new Text(_recoveryConfirmLabel) { Style = $"font-size: 12px; color: {fgCss};" },
                                },
                            },
                            new Div
                            {
                                Id = "RestartTerminalRecoveryButton",
                                Ref = _restartButtonRef,
                                TabIndex = 0,
                                AriaLabel = _recoveryRestartLabel,
                                Style = $"padding: 4px 10px; border-radius: 4px; border: 1px solid {FormatRgba(fg, 0.35f)}; cursor: pointer; opacity: {(_restartingFromRecovery ? "0.5" : "1")};",
                                OnClick = _ => OnRestartRecoveryButtonClicked(),
                                Children = new NodeList
                                {
                                    new Text(_recoveryRestartLabel) { Style = $"font-size: 12px; color: {fgCss};" },
                                },
                            },
                        },
                    },
                },
            });
        }

        return new Div
        {
            Style = $"display: flex; flex-direction: column; width: 100%; height: 100%; min-width: 0; min-height: 0; overflow: hidden; background: {bgCss};",
            Children = rootChildren,
        };
    }

    private void PaintSurface(DrawingSurfacePaintContext ctx)
    {
        Interlocked.Increment(ref _paintCount);
        var dc = ctx.DrawingContext;
        var box = ctx.ContentBox;
        var palette = _frame?.Palette ?? TerminalPalettes.For(_dark);
        var bgColor = ToColor(palette.Background).WithAlpha((float)TerminalPalettes.BackgroundOpacityFor(_dark));
        dc.FillRect(box, bgColor);

        if (_frame is not { Rows.Length: > 0 } frame) return;

        RecomputeMetrics(ctx.TextEngine);
        var renderCtx = new TerminalRenderContext(frame, _metrics, box, _padding, ctx.TextEngine, ctx.Scale);

        // 1. Below-text inline images (Kitty zIndex < 0)
        _inlineImagesBelow.Render(dc, renderCtx);

        // 2. Terminal rows (24-bit color, attributes, wide chars, RecordCircleGlyph U+23FA)
        PaintRows(dc, ctx.TextEngine, frame, palette, box);

        // 3. Above-text inline images (Kitty zIndex >= 0, iTerm2 OSC 1337)
        _inlineImagesAbove.Render(dc, renderCtx);

        // 4. Selection, search matches, and hovered link underline
        _overlay.Render(dc, in renderCtx);

        // 5. Cursor and CJK IME preedit composition
        PaintCursorAndIme(dc, ctx.TextEngine, frame, palette, box);

        // 6. Command block gutter bars, prompt separators, badges, and collapsed pills
        _commandBlocksLayer.Render(dc, renderCtx);

        // 7. Scrollbar thumb (when scrollback exists and not in alternate screen)
        PaintScrollbar(dc, frame, palette, box);
    }

    private void PaintRows(DrawingContext dc, TextEngine? textEngine, FrameSnapshot frame, TerminalPalette palette, Rect box)
    {
        var originX = box.X + _padding;
        var originY = box.Y + _padding;
        var cellW = _metrics.CellWidth;
        var cellH = _metrics.CellHeight;
        var rows = frame.Rows;

        for (var r = 0; r < rows.Length; r++)
        {
            var row = rows[r];
            var rowY = originY + (r * cellH);
            var cached = _rowCache.GetOrBuild(row, palette, BoldIsBright, MinimumContrastRatio);

            for (var i = 0; i < cached.Runs.Length; i++)
            {
                var run = cached.Runs[i];
                var runX = originX + (run.StartCol * cellW);
                var runW = run.SpanCols * cellW;

                if (run.HasCustomBackground)
                {
                    dc.FillRect(new Rect(runX, rowY, runW, cellH), ToColor(run.Background));
                }

                if (run.Flags.HasFlag(StyleFlags.Invisible))
                {
                    continue;
                }

                var fg = ToColor(run.Foreground);
                if (run.Flags.HasFlag(StyleFlags.Faint))
                {
                    fg = fg.WithAlpha(0.6f);
                }

                // Draw text cells within this run, intercepting U+23FA for RecordCircleGlyph.
                var endCol = Math.Min(row.Cells.Length, run.StartCol + run.SpanCols);
                var textRunStart = -1;
                var sb = new StringBuilder(run.SpanCols);

                for (var c = run.StartCol; c < endCol; c++)
                {
                    var cell = row.Cells[c];
                    var width = TCell.Width(cell);
                    if (width is CellWidth.SpacerTail or CellWidth.SpacerHead) continue;

                    var cp = TCell.HasGrapheme(cell) ? 0u : TCell.Codepoint(cell);
                    if (!TCell.HasGrapheme(cell) && RecordCircleGlyph.Instance.Handles((int)cp))
                    {
                        FlushTextRun(dc, textEngine, sb, textRunStart, originX, rowY, cellW, fg, run.Flags);
                        textRunStart = -1;
                        sb.Clear();
                        RecordCircleGlyph.Instance.Draw(dc, new Rect(originX + (c * cellW), rowY, cellW, cellH), fg);
                        continue;
                    }

                    if (textRunStart < 0) textRunStart = c;
                    if (TCell.HasGrapheme(cell))
                    {
                        sb.Append(row.TextAt(c) ?? " ");
                    }
                    else if (cp == 0)
                    {
                        sb.Append(' ');
                    }
                    else if (cp <= 0xFFFF)
                    {
                        sb.Append((char)cp);
                    }
                    else
                    {
                        sb.Append(char.ConvertFromUtf32((int)cp));
                    }
                }

                FlushTextRun(dc, textEngine, sb, textRunStart, originX, rowY, cellW, fg, run.Flags);

                // Underline / strikethrough / overline decorations
                if (run.Underline != UnderlineStyle.None)
                {
                    var ulColor = ToColor(run.UnderlineColor);
                    var ulY = rowY + _metrics.UnderlineY;
                    if (run.Underline == UnderlineStyle.Double)
                    {
                        dc.DrawLine(new Point(runX, ulY - 1f), new Point(runX + runW, ulY - 1f), ulColor, ThinStroke);
                        dc.DrawLine(new Point(runX, ulY + 1f), new Point(runX + runW, ulY + 1f), ulColor, ThinStroke);
                    }
                    else
                    {
                        dc.DrawLine(new Point(runX, ulY), new Point(runX + runW, ulY), ulColor, ThinStroke);
                    }
                }
                if (run.Flags.HasFlag(StyleFlags.Strikethrough))
                {
                    var stY = rowY + _metrics.StrikethroughY;
                    dc.DrawLine(new Point(runX, stY), new Point(runX + runW, stY), fg, ThinStroke);
                }
                if (run.Flags.HasFlag(StyleFlags.Overline))
                {
                    dc.DrawLine(new Point(runX, rowY + 0.5f), new Point(runX + runW, rowY + 0.5f), fg, ThinStroke);
                }
            }
        }
    }

    private void FlushTextRun(
        DrawingContext dc,
        TextEngine? textEngine,
        StringBuilder sb,
        int startCol,
        float originX,
        float rowY,
        float cellW,
        Color fg,
        StyleFlags flags)
    {
        if (textEngine is null || startCol < 0 || sb.Length == 0) return;
        var hasVisible = false;
        for (var i = 0; i < sb.Length; i++)
        {
            if (sb[i] != ' ') { hasVisible = true; break; }
        }
        if (!hasVisible) return;

        var style = new ParagraphStyle
        {
            TextStyle = new TextStyle
            {
                FontFamilies = _fontFamilyList,
                FontSize = _fontSize,
                FontWeight = flags.HasFlag(StyleFlags.Bold) ? FontWeight.Bold : FontWeight.Normal,
                FontStyle = flags.HasFlag(StyleFlags.Italic) ? FontStyle.Italic : FontStyle.Normal,
                Color = fg,
            },
            MaxLines = 1,
        };
        var layout = textEngine.CreateLayout(sb.ToString(), style);
        layout.Paint(dc, new Point(originX + (startCol * cellW), rowY));
    }

    private void PaintCursorAndIme(DrawingContext dc, TextEngine? textEngine, FrameSnapshot frame, TerminalPalette palette, Rect box)
    {
        var cursor = frame.Cursor;
        if (!cursor.Visible || cursor.Row < 0 || cursor.Row >= frame.Rows.Length || cursor.Column < 0) return;
        if (!frame.Scrollbar.IsAtBottom) return;

        var cellW = _metrics.CellWidth;
        var cellH = _metrics.CellHeight;
        var x = box.X + _padding + (cursor.Column * cellW);
        var y = box.Y + _padding + (cursor.Row * cellH);
        var cursorColor = ToColor(palette.Cursor);

        if (!_surfaceFocused)
        {
            if (UnfocusedCursorStyle == TerminalUnfocusedCursorStyle.Hollow)
            {
                dc.StrokeRect(new Rect(x + 0.5f, y + 0.5f, cellW - 1f, cellH - 1f), cursorColor.WithAlpha(0.75f), CursorHollowStroke);
            }
            else if (UnfocusedCursorStyle == TerminalUnfocusedCursorStyle.Solid)
            {
                dc.FillRect(new Rect(x, y, cellW, cellH), cursorColor.WithAlpha(0.45f));
            }
        }
        else
        {
            switch (cursor.Style)
            {
                case CursorStyle.Bar:
                    dc.FillRect(new Rect(x, y, MathF.Max(1.5f, CursorBarWidth), cellH), cursorColor);
                    break;
                case CursorStyle.Underline:
                    dc.FillRect(new Rect(x, y + cellH - 2f, cellW, 2f), cursorColor);
                    break;
                default:
                    dc.FillRect(new Rect(x, y, cellW, cellH), cursorColor.WithAlpha(0.75f));
                    break;
            }
        }

        // CJK IME preedit composition overlay anchored at the cursor cell.
        if (!string.IsNullOrEmpty(_imeCompositionText) && textEngine is not null)
        {
            var fg = ToColor(palette.Foreground);
            var bg = ToColor(palette.Background);
            var style = new ParagraphStyle
            {
                TextStyle = new TextStyle
                {
                    FontFamilies = _fontFamilyList,
                    FontSize = _fontSize,
                    Color = fg,
                },
                MaxLines = 1,
            };
            var layout = textEngine.CreateLayout(_imeCompositionText, style);
            var imeRect = new Rect(x, y, MathF.Max(cellW, layout.Width + 4f), cellH);
            dc.FillRect(imeRect, bg);
            layout.Paint(dc, new Point(x + 2f, y));
            dc.DrawLine(new Point(imeRect.X, imeRect.Bottom - 1f), new Point(imeRect.Right, imeRect.Bottom - 1f), fg, ThinStroke);
        }
    }

    private void PaintScrollbar(DrawingContext dc, FrameSnapshot frame, TerminalPalette palette, Rect box)
    {
        if (!TryGetScrollbarMetrics(frame, box, out var track, out var thumb)) return;
        var fg = ToColor(palette.Foreground);
        dc.FillRect(track, fg.WithAlpha(0.06f));
        var rr = new RoundRect(thumb, 3f);
        dc.FillRoundRect(in rr, fg.WithAlpha(_scrollbarDragging ? 0.45f : 0.25f));
    }

    private bool TryGetScrollbarMetrics(FrameSnapshot? frame, Rect box, out Rect track, out Rect thumb)
    {
        track = default;
        thumb = default;
        if (frame is null || _session?.CachedInputModes.AlternateScreen == true) return false;
        var scroll = frame.Scrollbar;
        var maxOffset = scroll.TotalRows - scroll.VisibleRows;
        if (maxOffset <= 0 || box.Height <= 4f || box.Width <= ScrollbarWidth) return false;

        track = new Rect(box.Right - ScrollbarWidth, box.Y, ScrollbarWidth, box.Height);
        var thumbRatio = Math.Clamp((float)scroll.VisibleRows / scroll.TotalRows, 0.05f, 1f);
        var thumbH = MathF.Max(20f, track.Height * thumbRatio);
        var travel = MathF.Max(1f, track.Height - thumbH);
        var posRatio = Math.Clamp((float)scroll.Offset / maxOffset, 0f, 1f);
        var thumbY = track.Y + (posRatio * travel);
        thumb = new Rect(track.X + 2f, thumbY, MathF.Max(4f, track.Width - 4f), thumbH);
        return true;
    }

    private void OnContentBoxChanged(Rect box, float scale)
    {
        var scaleChanged = MathF.Abs(_lastScale - scale) > 0.001f;
        var sizeChanged = _lastContentBox.Size != box.Size;
        _lastContentBox = box;
        _lastScale = scale > 0f ? scale : 1f;
        if (sizeChanged || scaleChanged)
        {
            RecomputeGrid();
            if (scaleChanged) _session?.ForceFlush();
        }
    }

    private void OnSurfaceKeyDown(KeyEvent e)
    {
        var mods = TerminalPlatformInput.ToKeyMods(e.Modifiers);
        var key = TerminalPlatformInput.FromPhysicalKey(e.PhysicalKey);
        if (key == TerminalKey.Unknown) key = TerminalPlatformInput.FromLogicalKey(e.Key);

        var input = new KeyInput(key, e.IsRepeat ? KeyAction.Repeat : KeyAction.Press, mods, Text: e.Text);
        var args = new TerminalKeyEventArgs(input, e.Modifiers);
        HandleKeyPressed(args);

        if (args.Handled)
        {
            e.PreventDefault();
            e.StopPropagation();
            return;
        }

        // Plain printable text that was not handled as a shortcut or control key goes straight to HandleText.
        if (IsRunning
            && !mods.HasFlag(KeyMods.Ctrl)
            && !mods.HasFlag(KeyMods.Super)
            && !mods.HasFlag(KeyMods.Alt)
            && !string.IsNullOrEmpty(e.Text)
            && !char.IsControl(e.Text[0]))
        {
            _router?.HandleText(e.Text);
            e.PreventDefault();
            e.StopPropagation();
        }
    }

    private void OnSurfaceKeyUp(KeyEvent e)
    {
        var mods = TerminalPlatformInput.ToKeyMods(e.Modifiers);
        var key = TerminalPlatformInput.FromPhysicalKey(e.PhysicalKey);
        if (key == TerminalKey.Unknown) key = TerminalPlatformInput.FromLogicalKey(e.Key);
        var args = new TerminalKeyEventArgs(new KeyInput(key, KeyAction.Release, mods), e.Modifiers);
        HandleKeyPressed(args);
        if (args.Handled)
        {
            e.PreventDefault();
            e.StopPropagation();
        }
    }

    private void HandleKeyPressed(TerminalKeyEventArgs e)
    {
        if (e.Input.Action == KeyAction.Press) ReclaimSize();
        if (!IsRunning)
        {
            if (e.Input is { Key: TerminalKey.Enter, Action: KeyAction.Press } && _spec is not null)
            {
                _ = RestartAsync();
                e.Handled = true;
            }
            return;
        }
        _router?.HandleKey(e);
    }

    private void OnSurfacePointerDown(PointerEvent e)
    {
        _surfaceRef.Current?.Focus();
        var local = ToLocalPoint(e.Position);
        if (e.Button == PointerButtons.Left && TryBeginScrollbarDrag(local, e))
        {
            return;
        }

        if (e.Button == PointerButtons.Left)
        {
            e.CurrentTarget?.SetPointerCapture(e.PointerId);
        }

        var args = BuildPointerArgs(TerminalPointerKind.Press, local, MouseAction.Press, TerminalPlatformInput.ToMouseButton(e.Button), e.Modifiers, 0);
        OnPointer(args);
        if (args.Handled)
        {
            e.PreventDefault();
            e.StopPropagation();
        }
    }

    private void OnSurfacePointerMove(PointerEvent e)
    {
        var local = ToLocalPoint(e.Position);
        if (_scrollbarDragging)
        {
            UpdateScrollbarDrag(local.Y);
            e.PreventDefault();
            e.StopPropagation();
            return;
        }

        var button = TerminalPlatformInput.ToMouseButton(e.Buttons);
        var args = BuildPointerArgs(TerminalPointerKind.Move, local, MouseAction.Motion, button, e.Modifiers, 0);
        OnPointer(args);
    }

    private void OnSurfacePointerUp(PointerEvent e)
    {
        var local = ToLocalPoint(e.Position);
        if (_scrollbarDragging)
        {
            _scrollbarDragging = false;
            e.CurrentTarget?.ReleasePointerCapture(e.PointerId);
            InvalidateSurface();
            e.PreventDefault();
            e.StopPropagation();
            return;
        }

        e.CurrentTarget?.ReleasePointerCapture(e.PointerId);
        var args = BuildPointerArgs(TerminalPointerKind.Release, local, MouseAction.Release, TerminalPlatformInput.ToMouseButton(e.Button), e.Modifiers, 0);
        OnPointer(args);
        if (args.Handled)
        {
            e.PreventDefault();
            e.StopPropagation();
        }
    }

    private void OnSurfacePointerCancel(PointerEvent e)
    {
        if (_scrollbarDragging)
        {
            _scrollbarDragging = false;
            InvalidateSurface();
        }
        e.CurrentTarget?.ReleasePointerCapture(e.PointerId);
    }

    private void OnSurfaceWheel(WheelEvent e)
    {
        if (e.DeltaY == 0f) return;
        var local = ToLocalPoint(e.Position);
        // Normalize AwAUI wheel delta (negative DeltaY = scroll up on standard wheel) to notches (+ = up, - = down).
        var deltaNotches = e.DeltaY < 0f ? Math.Max(1.0, Math.Abs(e.DeltaY) / 40.0) : -Math.Max(1.0, Math.Abs(e.DeltaY) / 40.0);
        var button = deltaNotches > 0 ? MouseButton.WheelUp : MouseButton.WheelDown;
        var args = BuildPointerArgs(TerminalPointerKind.Wheel, local, MouseAction.Motion, button, e.Modifiers, deltaNotches);
        OnPointer(args);
        if (args.Handled)
        {
            e.PreventDefault();
            e.StopPropagation();
        }
    }

    private void OnSurfaceFocus(FocusEvent e)
    {
        _surfaceFocused = true;
        _router?.HandleFocus(true);
        InvalidateSurface();
    }

    private void OnSurfaceBlur(FocusEvent e)
    {
        _surfaceFocused = false;
        _imeCompositionText = string.Empty;
        _router?.HandleFocus(false);
        InvalidateSurface();
    }

    private void OnSurfaceDragOver(DragEvent e)
    {
        var canDrop = IsRunning && _router is not null && TerminalFileDrop.HasFiles(e.Data);
        e.Effect = canDrop ? DragDropEffects.Copy : DragDropEffects.None;
        e.PreventDefault();
        e.StopPropagation();
        if (_dropOverlayVisible != canDrop)
        {
            _dropOverlayVisible = canDrop;
            InvalidateChrome();
        }
    }

    private void OnSurfaceDragLeave(DragEvent e)
    {
        if (_dropOverlayVisible)
        {
            _dropOverlayVisible = false;
            InvalidateChrome();
        }
    }

    private void OnSurfaceDrop(DragEvent e)
    {
        if (_dropOverlayVisible)
        {
            _dropOverlayVisible = false;
            InvalidateChrome();
        }
        if (!IsRunning || _router is null)
        {
            e.Effect = DragDropEffects.None;
            e.PreventDefault();
            return;
        }
        var paths = TerminalFileDrop.ExtractLocalPaths(e.Data);
        if (paths.Count == 0)
        {
            e.Effect = DragDropEffects.None;
            e.PreventDefault();
            return;
        }
        if (ExternalFileDropHandler is { } externalHandler)
        {
            e.Effect = DragDropEffects.Copy;
            e.PreventDefault();
            _ = HandleExternalDropAsync(externalHandler, paths);
            return;
        }
        e.Effect = DropPaths(paths) ? DragDropEffects.Copy : DragDropEffects.None;
        e.PreventDefault();
    }

    private bool TryBeginScrollbarDrag(Point local, PointerEvent e)
    {
        var box = new Rect(0f, 0f, _lastContentBox.Width, _lastContentBox.Height);
        if (!TryGetScrollbarMetrics(_frame, box, out var track, out var thumb)) return false;
        if (!track.Contains(local)) return false;

        _scrollbarDragging = true;
        _scrollbarDragOffsetY = thumb.Contains(local) ? (local.Y - thumb.Y) : (thumb.Height * 0.5f);
        e.CurrentTarget?.SetPointerCapture(e.PointerId);
        UpdateScrollbarDrag(local.Y);
        e.PreventDefault();
        e.StopPropagation();
        return true;
    }

    private void UpdateScrollbarDrag(float localY)
    {
        if (_frame is not { } frame || _session is not { } session) return;
        var box = new Rect(0f, 0f, _lastContentBox.Width, _lastContentBox.Height);
        if (!TryGetScrollbarMetrics(frame, box, out var track, out var thumb)) return;

        var maxOffset = frame.Scrollbar.TotalRows - frame.Scrollbar.VisibleRows;
        if (maxOffset <= 0) return;

        var travel = MathF.Max(1f, track.Height - thumb.Height);
        var ratio = Math.Clamp((localY - track.Y - _scrollbarDragOffsetY) / travel, 0f, 1f);
        var targetRow = (long)Math.Round(ratio * maxOffset);
        session.Use(c => c.ScrollViewport(ViewportScroll.ToRow(targetRow)));
    }

    private Point ToLocalPoint(Point viewportPoint)
    {
        if (_surfaceRef.Current is { } el)
        {
            var rect = el.GetBoundingClientRect();
            return new Point(viewportPoint.X - rect.X, viewportPoint.Y - rect.Y);
        }
        return viewportPoint;
    }

    private TerminalPointerEventArgs BuildPointerArgs(
        TerminalPointerKind kind,
        Point local,
        MouseAction action,
        MouseButton button,
        KeyModifiers modifiers,
        double wheelDelta)
    {
        var cellW = MathF.Max(1f, _metrics.CellWidth);
        var cellH = MathF.Max(1f, _metrics.CellHeight);
        var col = (int)MathF.Floor((local.X - _padding) / cellW);
        var row = (int)MathF.Floor((local.Y - _padding) / cellH);
        var mods = TerminalPlatformInput.ToKeyMods(modifiers);
        var mouse = new MouseInput(action, button, mods, local.X, local.Y);
        var geometry = new MouseGeometry(_lastContentBox.Width, _lastContentBox.Height, cellW, cellH, _padding, _padding, _padding + ScrollbarWidth, _padding);
        return new TerminalPointerEventArgs(kind, new ViewportPoint(col, row), mouse, geometry, wheelDelta);
    }

    private void OnPointer(TerminalPointerEventArgs e)
    {
        var linkMods = e.Mouse.Mods & ModifierMask;
        var forceExternal = (linkMods & KeyMods.Shift) != 0;
        var held = (linkMods & ~KeyMods.Shift) == _keymap.LinkModifier;
        switch (e.Kind)
        {
            case TerminalPointerKind.Move:
                if (e.Cell != _hoverCell || held != _lastLinkHeld)
                {
                    _hoverCell = e.Cell;
                    _lastLinkHeld = held;
                    SetHover(held ? FindLink(e.Cell) : null);
                    UpdateCommandBlockTooltip(e.Cell);
                }
                break;
            case TerminalPointerKind.Press when e.Mouse.Button == MouseButton.Left && !held:
                ReclaimSize();
                if (TryToggleCommandBlockAtGutter(e))
                {
                    e.Handled = true;
                    return;
                }
                break;
            case TerminalPointerKind.Press when e.Mouse.Button == MouseButton.Right:
                if (TryRaiseCommandBlockContext(e))
                {
                    e.Handled = true;
                    return;
                }
                break;
            case TerminalPointerKind.Press when e.Mouse.Button == MouseButton.Left && held:
                if (FindLink(e.Cell) is { } link)
                {
                    _pendingLink = link.Url;
                    e.Handled = true;
                    return;
                }
                break;
            case TerminalPointerKind.Release when e.Mouse.Button == MouseButton.Left && _pendingLink is { } url:
                _pendingLink = null;
                e.Handled = true;
                if (held && FindLink(e.Cell) is { } released && released.Url == url)
                {
                    if (released.IsPath)
                    {
                        if (TryGetCachedExistingPath(released.Url) is { } full)
                        {
                            PathActivated?.Invoke(this, new TerminalPathActivatedEventArgs(full, released.Line, released.Column));
                        }
                    }
                    else if (TerminalLinks.IsWebUrl(url))
                    {
                        LinkActivatedDetails?.Invoke(this, new TerminalLinkActivatedEventArgs(url, forceExternal));
                        LinkActivated?.Invoke(this, url);
                    }
                }
                return;
        }
        _router?.HandlePointer(e);
    }

    private void TryStartSession()
    {
        if (_session is not null || _startFailed || _launchFactory is null || _factory is null) return;
        TerminalSize grid;
        if (_lastContentBox.Width > 0f && _lastContentBox.Height > 0f && IsMounted)
        {
            grid = GridSizeFor(_lastContentBox.Size);
            if (grid.Columns < 2) return;
        }
        else if (_startWhenHidden)
        {
            grid = DefaultBackgroundGrid;
        }
        else
        {
            return;
        }

        TerminalSession? session;
        var created = true;
        try
        {
            if (_registry is not null && _key is not null)
            {
                session = _registry.TryGetOrStart(_key, _launchFactory, _factory, grid, TerminalPalettes.For(_dark),
                    TerminalPalettes.SchemeFor(_dark), Math.Max(100, _scrollbackLines), out created, advertiseOsc52: !IsMirror);
            }
            else
            {
                var ownedSession = new TerminalSession(_launchFactory, _factory, grid, TerminalPalettes.For(_dark),
                    TerminalPalettes.SchemeFor(_dark), Math.Max(100, _scrollbackLines), IsOnScreen, GetDispatcher())
                {
                    IsMirror = IsMirror,
                    AdvertiseOsc52 = !IsMirror,
                };
                try
                {
                    if (ownedSession.TryStart())
                    {
                        session = ownedSession;
                    }
                    else
                    {
                        _ = ownedSession.DisposeAsync().AsTask();
                        session = null;
                    }
                }
                catch
                {
                    _ = ownedSession.DisposeAsync().AsTask();
                    throw;
                }
            }
        }
        catch (Exception ex)
        {
            _startFailed = true;
            IsRunning = false;
            ShowMessage(ex.Message);
            StartFailed?.Invoke(this, ex);
            return;
        }
        if (session is null)
        {
            _startFailed = true;
            IsRunning = false;
            return;
        }

        _spec = session.Spec;
        session.SetDispatcher(GetDispatcher());
        session.FrameReady += OnFrame;
        session.TitleChanged += OnTitle;
        session.Bell += OnBell;
        session.ClipboardWriteRequested += OnClipboardWriteRequested;
        Action<long, string, TerminalExit> linkExitedHandler = (generation, linkId, exit) =>
        {
            if (!ReferenceEquals(_session, session)) return;
            OnLinkExited(session, generation, linkId, exit);
        };
        _linkExitedHandler = linkExitedHandler;
        session.LinkExited += linkExitedHandler;
        session.SizeOwnerChanged += OnSizeOwnerChanged;
        session.PendingInputRecoveryChanged += OnPendingInputRecoveryChanged;
        session.InlineImages.Changed += OnInlineImagesChanged;
        session.CommandBlocks.Changed += OnCommandBlocksChanged;
        _session = session;
        session.EnableShellIntegration = _enableShellIntegration;
        ApplyInlineImageSettings();
        _router = new TerminalInputRouter(
            session,
            () => _keymap,
            GetClipboardTextAsync,
            SaveClipboardImageAsync,
            SetClipboardTextAsync,
            AllowPasteAsync,
            OpenSearch,
            FocusRecovery);
        IsRunning = session.IsRunning;
        UpdateRecoveryBar();
        if (!created)
        {
            _spec = session.Spec;
            if (session.Title is { } title) Title = title;
            session.SetPalette(TerminalPalettes.For(_dark), TerminalPalettes.SchemeFor(_dark));
            session.Resize(grid);
            if (!session.IsRunning && session.LastExit is { } exit) ShowExit(exit);
        }
        session.SetViewer(IsOnScreen);
    }

    private void DetachSession()
    {
        if (_session is { } session)
        {
            session.FrameReady -= OnFrame;
            session.TitleChanged -= OnTitle;
            session.Bell -= OnBell;
            session.ClipboardWriteRequested -= OnClipboardWriteRequested;
            if (_linkExitedHandler is { } linkExitedHandler)
            {
                session.LinkExited -= linkExitedHandler;
                _linkExitedHandler = null;
            }
            session.SizeOwnerChanged -= OnSizeOwnerChanged;
            session.PendingInputRecoveryChanged -= OnPendingInputRecoveryChanged;
            session.InlineImages.Changed -= OnInlineImagesChanged;
            session.CommandBlocks.Changed -= OnCommandBlocksChanged;
            session.SetViewer(null);
        }
        _inlineImagesBelow.ClearBitmaps();
        _inlineImagesAbove.ClearBitmaps();
        _router?.Dispose();
        _router = null;
        _session = null;
        _displayedRecoverySession = null;
        _displayedRecovery = null;
        var chromeChanged = _recoveryVisible || _searchOpen;
        _recoveryVisible = false;
        _frame = null;
        _overlay.Update(null);
        _hoverCell = new(-1, -1);
        _lastLinkHeld = false;
        _pathExistsCache.Clear();
        _pathProbesInFlight.Clear();
        SetHover(null);
        if (_searchOpen)
        {
            _searchOpen = false;
            _searchQuery = string.Empty;
            (_searchTotal, _searchPosition) = (0, null);
            SearchChanged?.Invoke(this, EventArgs.Empty);
        }
        InvalidateSurface();
        if (chromeChanged) InvalidateChrome();
    }

    private void OnFrame(FrameSnapshot frame)
    {
        _frame = frame;
        _overlay.Update(frame);
        InvalidateSurface();

        if (_hoverLink is not null)
        {
            var canReuseHover = _hoverLink.Spans.Count == 1
                && _hoverAnchorRow is not null
                && _hoverCell.Row >= 0
                && _hoverCell.Row < frame.Rows.Length
                && ReferenceEquals(frame.Rows[_hoverCell.Row], _hoverAnchorRow);
            if (!canReuseHover) SetHover(FindLink(_hoverCell));
        }

        if (_searchOpen)
        {
            var total = _searchQuery.Length == 0 ? 0 : frame.Search?.TotalMatches ?? 0;
            long? position = frame.Search?.SelectedIndex is { } index && total > 0 ? index + 1 : null;
            if (total != _searchTotal || position != _searchPosition)
            {
                (_searchTotal, _searchPosition) = (total, position);
                SearchChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        if (_surfaceFocused)
        {
            _surfaceRef.Current?.NotifyTextInputStateChanged();
        }

        FrameUpdated?.Invoke(this, EventArgs.Empty);
    }

    private void OnTitle(string title)
    {
        Title = title;
        TitleChanged?.Invoke(this, title);
    }

    private void OnBell() => Bell?.Invoke(this, EventArgs.Empty);

    private void OnLinkExited(TerminalSession session, long generation, string linkId, TerminalExit exit)
    {
        var isCurrentLink = ReferenceEquals(_session, session)
            && session.Generation == generation
            && string.Equals(session.CurrentLinkId, linkId, StringComparison.Ordinal);
        var code = exit.ExitCode ?? (exit.Signal is { } s ? 128 + s : null);
        if (isCurrentLink)
        {
            ShowExit(exit);
            Exited?.Invoke(this, code);
        }
        LinkExited?.Invoke(this, new TerminalLinkExitedEventArgs(session, generation, linkId, code, isCurrentLink));
    }

    private int? ShowExit(TerminalExit exit)
    {
        var code = exit.ExitCode ?? (exit.Signal is { } s ? 128 + s : null);
        IsRunning = false;
        ExitCode = code;
        ShowMessage(string.Format(CultureInfo.CurrentCulture, _exitedMessageFormat, code?.ToString(CultureInfo.InvariantCulture) ?? "?"));
        return code;
    }

    private void OnSizeOwnerChanged() => PostToUi(() =>
    {
        if (_session is { SizeOwner: null }) RecomputeGrid();
    });

    private void OnPendingInputRecoveryChanged() => PostToUi(() =>
    {
        UpdateRecoveryBar();
        PendingInputRecoveryChanged?.Invoke(this, EventArgs.Empty);
    });

    private void OnPaletteChanged(object? sender, EventArgs e)
    {
        _overlay.SetSelectionColor(TerminalPalettes.SelectionColorFor(_dark));
        _session?.SetPalette(TerminalPalettes.For(_dark), TerminalPalettes.SchemeFor(_dark));
        InvalidateSurface();
        if (_messageVisible || _recoveryVisible || _dropOverlayVisible) InvalidateChrome();
    }

    private void OnInlineImagesChanged() => PostToUi(_invalidateSurfaceAction);
    private void OnCommandBlocksChanged(object? sender, EventArgs e) => PostToUi(_invalidateSurfaceAction);

    private void ApplyInlineImageSettings()
    {
        if (_session is { } session)
        {
            session.InlineImages.MaxMemoryBytes = Math.Clamp(_inlineImageMaxMemoryMb, 4, 256) * 1024L * 1024L;
            session.InlineImages.MaxSingleImageBytes = Math.Clamp(_inlineImageMaxSingleMb, 1, 64) * 1024L * 1024L;
            session.EnableInlineImages = _enableInlineImages;
        }
        if (!_enableInlineImages)
        {
            _inlineImagesBelow.ClearBitmaps();
            _inlineImagesAbove.ClearBitmaps();
        }
        InvalidateSurface();
    }

    private void RefitGrid()
    {
        RecomputeGrid();
        _session?.ForceFlush();
        InvalidateSurface();
    }

    private void RecomputeGrid()
    {
        if (_lastContentBox.Width <= 0f || _lastContentBox.Height <= 0f || !IsMounted) return;
        if (_session is null)
        {
            TryStartSession();
            return;
        }
        _session.Resize(GridSizeFor(_lastContentBox.Size));
    }

    private void ReclaimSize()
    {
        if (_session is not { SizeOwner: not null } session) return;
        if (_lastContentBox.Width <= 0f || _lastContentBox.Height <= 0f) return;
        session.ClaimSize(null, GridSizeFor(_lastContentBox.Size));
    }

    private void RecomputeMetrics(TextEngine? textEngine = null)
    {
        var baseMetrics = CellMetrics.FromFont(_fontSize, _lineHeight);
        var engine = textEngine ?? Root?.TextEngine;
        if (engine is not null)
        {
            var layout = engine.CreateLayout("M", new ParagraphStyle
            {
                TextStyle = new TextStyle
                {
                    FontFamilies = _fontFamilyList,
                    FontSize = _fontSize,
                },
                MaxLines = 1,
            });
            if (layout.Width > 0.5f && layout.Height > 0.5f)
            {
                var cellH = MathF.Max(layout.Height, (float)(_fontSize * _lineHeight));
                _metrics = baseMetrics with
                {
                    CellWidth = MathF.Max(4f, layout.Width),
                    CellHeight = MathF.Max(8f, cellH),
                };
                return;
            }
        }
        _metrics = baseMetrics;
    }

    private bool IsOnScreen() => _hostVisible && IsMounted;

    private void InvalidateSurface()
    {
        if (_surfaceRef.Current is DrawingSurfaceElement surface)
        {
            surface.InvalidatePaint();
        }
    }

    private void InvalidateSurfaceIfOnScreen()
    {
        if (IsOnScreen()) InvalidateSurface();
    }

    private void InvalidateChrome()
    {
        if (IsMounted) Invalidate();
    }

    private IDispatcher? GetDispatcher() =>
        Root?.Host?.Dispatcher ?? Reactive.CurrentThreadDispatcher ?? Reactive.DefaultDispatcher;

    private void PostToUi(Action action)
    {
        var dispatcher = GetDispatcher();
        if (dispatcher is not null)
        {
            if (dispatcher.CheckAccess()) action();
            else dispatcher.Post(action);
        }
        else
        {
            action();
        }
    }

    private void ShowMessage(string text)
    {
        _messageText = text;
        _messageVisible = true;
        InvalidateChrome();
    }

    private void HideMessage()
    {
        if (!_messageVisible) return;
        _messageVisible = false;
        _messageText = string.Empty;
        InvalidateChrome();
    }

    private void UpdateRecoveryBar()
    {
        var session = _session;
        var recovery = session?.GetPendingInputRecovery();
        if (session is null || recovery is null)
        {
            _displayedRecoverySession = null;
            _displayedRecovery = null;
            if (_recoveryVisible)
            {
                _recoveryVisible = false;
                InvalidateChrome();
            }
            return;
        }
        _displayedRecoverySession = session;
        _displayedRecovery = recovery;
        if (!_recoveryVisible)
        {
            _recoveryVisible = true;
            InvalidateChrome();
        }
    }

    private void OnRecoveryBarKeyDown(KeyEvent e)
    {
        if (e.PhysicalKey == PhysicalKey.Escape || string.Equals(e.Key, KeyValues.Escape, StringComparison.Ordinal))
        {
            e.PreventDefault();
            e.StopPropagation();
            FocusTerminal();
        }
    }

    private void OnMarkCleanButtonClicked()
    {
        var session = _session;
        if (session is null
            || !ReferenceEquals(_displayedRecoverySession, session)
            || _displayedRecovery is not { } displayed)
        {
            UpdateRecoveryBar();
            return;
        }
        if (session.MarkInputClean(displayed.RecoveryId))
        {
            UpdateRecoveryBar();
            FocusTerminal();
        }
        else
        {
            UpdateRecoveryBar();
        }
    }

    private void OnRestartRecoveryButtonClicked() => _ = OnRestartRecoveryButtonClickedAsync();

    private async Task OnRestartRecoveryButtonClickedAsync()
    {
        if (_restartingFromRecovery) return;
        var session = _session;
        if (session is null
            || !ReferenceEquals(_displayedRecoverySession, session)
            || _displayedRecovery is not { } displayed
            || session.GetPendingInputRecovery()?.RecoveryId != displayed.RecoveryId)
        {
            UpdateRecoveryBar();
            return;
        }
        _restartingFromRecovery = true;
        InvalidateChrome();
        try
        {
            await RestartAsync().ConfigureAwait(true);
            if (ReferenceEquals(_session, session) && IsRunning)
            {
                FocusTerminal();
            }
        }
        finally
        {
            _restartingFromRecovery = false;
            UpdateRecoveryBar();
            if (_recoveryVisible) InvalidateChrome();
        }
    }

    private TerminalCommandBlock? CommandBlockAtCell(ViewportPoint cell)
    {
        if (!_enableShellIntegration || _frame is not { } frame || _session is not { } session || !session.CommandBlocks.HasBlocks)
            return null;
        return session.CommandBlocks.BlockAtAbsoluteRow(frame.Scrollbar.Offset + cell.Row);
    }

    private bool TryToggleCommandBlockAtGutter(TerminalPointerEventArgs e)
    {
        if (e.Cell.Column > 0) return false;
        var block = CommandBlockAtCell(e.Cell);
        if (block is null || block.OutputStartRow is null) return false;
        var absRow = _frame!.Scrollbar.Offset + e.Cell.Row;
        if (absRow == block.PromptRow || block.IsCollapsed)
        {
            return _session?.CommandBlocks.ToggleCollapse(block.Id) == true;
        }
        return false;
    }

    private bool TryRaiseCommandBlockContext(TerminalPointerEventArgs e)
    {
        if (CommandBlockContextRequested is null) return false;
        var block = CommandBlockAtCell(e.Cell);
        if (block is null) return false;
        CommandBlockContextRequested.Invoke(this, block);
        return true;
    }

    private void UpdateCommandBlockTooltip(ViewportPoint cell)
    {
        if (_hoverLink is { IsHyperlink: true }) return;
        if (cell.Column > 1 || !_enableShellIntegration)
        {
            SetHoverToolTip(null);
            return;
        }
        var block = CommandBlockAtCell(cell);
        if (block is null)
        {
            SetHoverToolTip(null);
            return;
        }
        var status = block.IsRunning
            ? "Running"
            : (block.ExitCode is { } code ? $"Exit {code}" : block.State.ToString());
        var tip = string.IsNullOrWhiteSpace(block.CommandLine)
            ? status
            : $"{block.CommandLine} ({status})";
        SetHoverToolTip(tip);
    }

    private void SetHoverToolTip(string? tip)
    {
        if (string.Equals(_lastHoverToolTip, tip, StringComparison.Ordinal)) return;
        _lastHoverToolTip = tip;
        _surfaceRef.Current?.SetAttributeOverride("title", tip ?? string.Empty);
    }

    private LinkHit? FindLink(ViewportPoint cell) =>
        _frame is { } frame ? TerminalLinks.Find(frame, cell.Row, cell.Column, PathLinksEnabled ? PathExistsCachedOrProbe : null) : null;

    private bool PathExistsCachedOrProbe(string path)
    {
        var full = TryGetFullPath(path);
        if (full is null) return false;
        var now = Environment.TickCount64;
        if (_pathExistsCache.TryGetValue(full, out var cached) && now - cached.Tick < PathExistsCacheTtlMs)
        {
            return cached.Exists;
        }
        SchedulePathExistsProbe(full);
        return false;
    }

    private string? TryGetCachedExistingPath(string path)
    {
        var full = TryGetFullPath(path);
        if (full is null) return null;
        return _pathExistsCache.TryGetValue(full, out var cached) && cached.Exists ? full : null;
    }

    private string? TryGetFullPath(string path)
    {
        try
        {
            var candidate = path;
            if (candidate.StartsWith("~/", StringComparison.Ordinal) || candidate.StartsWith("~\\", StringComparison.Ordinal))
                candidate = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), candidate[2..]);
            return Path.IsPathRooted(candidate)
                ? Path.GetFullPath(candidate)
                : _spec?.WorkingDirectory is { Length: > 0 } directory ? Path.GetFullPath(Path.Combine(directory, candidate)) : null;
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private void SchedulePathExistsProbe(string full)
    {
        if (!_pathProbesInFlight.TryAdd(full, 0)) return;
        var expectedSession = _session;
        _ = Task.Run(() =>
        {
            var exists = false;
            try
            {
                exists = File.Exists(full) || Directory.Exists(full);
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException)
            {
                exists = false;
            }
            finally
            {
                if (_pathExistsCache.Count >= 256) _pathExistsCache.Clear();
                _pathExistsCache[full] = (exists, Environment.TickCount64);
                _pathProbesInFlight.TryRemove(full, out _);
            }
            if (exists)
            {
                PostToUi(() =>
                {
                    if (ReferenceEquals(_session, expectedSession) && _lastLinkHeld && _hoverCell.Row >= 0 && _hoverCell.Column >= 0)
                    {
                        SetHover(FindLink(_hoverCell));
                    }
                });
            }
        });
    }

    private void SetHover(LinkHit? link)
    {
        if (link?.Url == _hoverLink?.Url && link?.Spans.Count == _hoverLink?.Spans.Count
            && (link is null || link.Spans[0] == _hoverLink!.Spans[0]))
        {
            return;
        }

        _hoverLink = link;
        _hoverAnchorRow = link is { Spans.Count: 1 } && _frame is { } f && _hoverCell.Row >= 0 && _hoverCell.Row < f.Rows.Length
            ? f.Rows[_hoverCell.Row]
            : null;
        _overlay.SetLink(link);
        _surfaceRef.Current?.SetStyleOverride("cursor", link is null ? "text" : "pointer");
        SetHoverToolTip(link is { IsHyperlink: true } ? link.Url : null);
    }

    private async Task<bool> AllowPasteAsync(string text, bool bracketed)
    {
        if (!TerminalPasteGuard.NeedsConfirmation(text, bracketed, _confirmMultilinePaste) || PasteConfirmer is not { } confirm)
            return true;
        return await confirm(text, TerminalPasteGuard.Preview(text)).ConfigureAwait(true);
    }

    private static async Task HandleExternalDropAsync(Func<IReadOnlyList<string>, Task<bool>> handler, IReadOnlyList<string> paths)
    {
        try
        {
            await handler(paths).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private async Task<string?> GetClipboardTextAsync()
    {
        if (Root?.Input.Clipboard is not { } clipboard) return null;
        return await clipboard.GetTextAsync().ConfigureAwait(true);
    }

    private async Task<string?> SaveClipboardImageAsync()
    {
        if (Root?.Input.Clipboard is not { } clipboard) return null;
        try
        {
            using var bitmap = await clipboard.GetImageAsync().ConfigureAwait(true);
            if (bitmap is null) return null;
            return ClipboardImages.Save(bitmap);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return null;
        }
    }

    private void OnClipboardWriteRequested(string text)
    {
        if (!IsOnScreen()) return;
        if (_session is { IsMirror: false, SizeOwner: not null }) return;
        _ = WriteOsc52ClipboardAsync(text);
    }

    private async Task WriteOsc52ClipboardAsync(string text)
    {
        try
        {
            await SetClipboardTextAsync(text).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is InvalidOperationException
            or System.Runtime.InteropServices.ExternalException
            or TimeoutException
            or NotSupportedException
            or IOException
            or UnauthorizedAccessException
            or OperationCanceledException)
        {
        }
    }

    private Task SetClipboardTextAsync(string text) =>
        Root?.Input.Clipboard is { } clipboard ? clipboard.SetTextAsync(text) : Task.CompletedTask;

    private static string? FormatRecoveryFocusHint(string? format, string? shortcut)
    {
        if (string.IsNullOrWhiteSpace(format) || string.IsNullOrWhiteSpace(shortcut)) return null;
        return format.Contains("{0}", StringComparison.Ordinal)
            ? string.Format(CultureInfo.CurrentCulture, format, shortcut)
            : format;
    }

    private static string CombineRecoveryMessage(string? message, string? hint)
    {
        if (string.IsNullOrWhiteSpace(hint)) return message ?? string.Empty;
        if (string.IsNullOrWhiteSpace(message)) return hint;
        return message.EndsWith('。') ? message + hint : $"{message} {hint}";
    }

    private static Color ToColor(TerminalRgb rgb) => Color.FromRgb(rgb.R, rgb.G, rgb.B);

    private static string FormatRgba(Color color, float alphaMultiplier)
    {
        var r = Math.Clamp((int)MathF.Round(color.R * 255f), 0, 255);
        var g = Math.Clamp((int)MathF.Round(color.G * 255f), 0, 255);
        var b = Math.Clamp((int)MathF.Round(color.B * 255f), 0, 255);
        var a = Math.Clamp(color.A * alphaMultiplier, 0f, 1f);
        return string.Create(CultureInfo.InvariantCulture, $"rgba({r}, {g}, {b}, {a:0.###})");
    }

    private static string[] ParseFontFamilies(string familyList)
    {
        var parts = familyList.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length > 0 ? parts : ["monospace"];
    }

    private static bool IsRowBlank(RowSnapshot row)
    {
        var cells = row.Cells;
        for (var i = 0; i < cells.Length; i++)
        {
            var cp = TCell.Codepoint(cells[i]);
            if (cp > ' ') return false;
        }
        return true;
    }

    private static void AppendRowTrimmed(StringBuilder sb, RowSnapshot row)
    {
        var cells = row.Cells;
        var end = cells.Length - 1;
        while (end >= 0)
        {
            var w = TCell.Width(cells[end]);
            if (w is CellWidth.SpacerTail or CellWidth.SpacerHead) { end--; continue; }
            var cp = TCell.Codepoint(cells[end]);
            if (cp == 0 || cp == ' ') { end--; continue; }
            break;
        }
        for (var c = 0; c <= end; c++)
        {
            var cell = cells[c];
            if (TCell.Width(cell) is CellWidth.SpacerTail or CellWidth.SpacerHead) continue;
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

    private sealed class TerminalImeClient(TerminalControl owner) : ITextInputClient
    {
        public TextInputOptions Options { get; } = new(TextInputContentType.Text, multiline: false, autoCorrect: false)
        {
            AutoCapitalization = TextInputAutoCapitalization.None,
            ShowSuggestions = false,
        };

        public int Length => owner._imeCompositionText.Length;

        public TextInputRange Selection { get; set; }

        public TextInputRange? Composition => owner._imeCompositionText.Length > 0
            ? new TextInputRange(0, owner._imeCompositionText.Length)
            : null;

        public string GetText(TextInputRange range)
        {
            var text = owner._imeCompositionText;
            var clamped = range.Clamp(text.Length);
            return clamped.IsEmpty ? string.Empty : text.Substring(clamped.Start, clamped.Length);
        }

        public Rect GetCaretRect()
        {
            var bounds = owner._surfaceRef.Current?.GetBoundingClientRect() ?? owner._lastContentBox;
            var cur = owner._frame?.Cursor ?? default;
            var x = bounds.X + owner._padding + (Math.Max(0, cur.Column) * owner._metrics.CellWidth);
            var y = bounds.Y + owner._padding + (Math.Max(0, cur.Row) * owner._metrics.CellHeight);
            return new Rect(x, y, MathF.Max(2f, owner._metrics.CellWidth), MathF.Max(12f, owner._metrics.CellHeight));
        }

        public Rect GetTextBounds(TextInputRange range) => GetCaretRect();

        public void SetComposition(string text, TextInputRange selection)
        {
            owner._imeCompositionText = text ?? string.Empty;
            Selection = selection.Clamp(owner._imeCompositionText.Length);
            owner.InvalidateSurface();
        }

        public void Commit(string text)
        {
            owner._imeCompositionText = string.Empty;
            Selection = TextInputRange.Caret(0);
            owner.InvalidateSurface();
            if (!string.IsNullOrEmpty(text) && owner.IsRunning)
            {
                owner._router?.HandleText(text);
            }
        }

        public void ReplaceRange(TextInputRange range, string text) => Commit(text);
    }
}

/// <summary>A web URL followed in the terminal (see <see cref="TerminalControl.LinkActivatedDetails"/>).</summary>
public sealed class TerminalLinkActivatedEventArgs(string url, bool forceExternal) : EventArgs
{
    public string Url { get; } = url;
    /// <summary>True when the user held Shift alongside the link modifier to force opening in the system browser.</summary>
    public bool ForceExternal { get; } = forceExternal;
}

/// <summary>A file path followed in the terminal (see <see cref="TerminalControl.PathActivated"/>).</summary>
public sealed class TerminalPathActivatedEventArgs(string path, int? line, int? column) : EventArgs
{
    public string Path { get; } = path;
    public int? Line { get; } = line;
    public int? Column { get; } = column;
}

/// <summary>Exit event for a specific terminal link generation (see <see cref="TerminalControl.LinkExited"/>).</summary>
public sealed class TerminalLinkExitedEventArgs(TerminalSession session, long generation, string linkId, int? exitCode, bool isCurrentLink) : EventArgs
{
    public TerminalSession Session { get; } = session;
    public long Generation { get; } = generation;
    public string LinkId { get; } = linkId;
    public int? ExitCode { get; } = exitCode;
    public bool IsCurrentLink { get; } = isCurrentLink;
}
