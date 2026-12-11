using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.App.Appearance;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Plugins;
using Octopus.App.Workspace;
using Octopus.Core.Plugins;
using Octopus.Platform;
using TKCode.Arc;

namespace Octopus.App.Windows;

/// <summary>
/// Lightweight standalone <see cref="ArcWindow"/> hosting a single detached project session, Bot chat/file,
/// or Bot Group room. Supports Always-on-Top pinning, a lazy collapsible right panel, and collapsing into a
/// draggable Always-on-Top Floating Mini Capsule without interrupting the live session underneath.
/// </summary>
public partial class DetachedSessionWindow : ArcWindow
{
    private const double CapsuleDefaultWidth = 376;
    private const double CapsuleApprovalWidth = 448;
    private const double CapsuleHeight = 52;
    private const double NormalMinWidth = 460;
    private const double NormalMinHeight = 340;
    internal const double RightDrawerDefaultWidth = 320;
    internal const double RightDrawerMinWidth = 240;
    internal const double RightDrawerMaxWidth = 520;

    private static readonly WindowTransparencyLevel[] OpaqueHint = [WindowTransparencyLevel.None];
    private static readonly WindowTransparencyLevel[] VibrancyHint = [WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.Blur, WindowTransparencyLevel.None];
    private static readonly WindowTransparencyLevel[] MicaHint = [WindowTransparencyLevel.Mica, WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.Blur, WindowTransparencyLevel.None];
    private static readonly SolidColorBrush FallbackDarkBackground = new(Color.FromRgb(0x0E, 0x14, 0x24));
    private static readonly SolidColorBrush FallbackLightBackground = new(Color.FromRgb(0xDD, 0xE6, 0xF2));

    private readonly ThemeService _theme;
    private readonly IWindowGlass _windowGlass;
    private readonly Func<Control?>? _rightDrawerFactory;
    private readonly Action<DetachedSessionWindow, bool>? _onClosed;
    private Control? _hostedContent;
    private Control? _realizedRightDrawer;
    // Width the drawer reopens at; updated from the column whenever the drawer closes so a drag survives a toggle.
    private double _rightDrawerWidth = RightDrawerDefaultWidth;
    private bool _reattachOnClose = true;
    private bool _closingHandled;
    private bool _updatingGlass;
    private bool _pendingFocusContentOnActivate;
    private bool _pendingRestoreFocus;
    private int _focusGeneration;

    // Saved geometry for smooth round-trip between Normal Window <-> Floating Mini Capsule.
    private PixelPoint _savedNormalPosition;
    private double _savedNormalWidth = 960;
    private double _savedNormalHeight = 680;
    private WindowState _savedNormalState = WindowState.Normal;
    private bool _hasSavedNormalGeometry;
    private PixelPoint? _savedCapsulePosition;

    public DetachedSessionWindow()
        : this(
            new DetachedSessionWindowViewModel("design", DetachedSessionKind.ProjectAgent, "Session", null, 0, false, false),
            null,
            null,
            null)
    {
    }

    public DetachedSessionWindow(
        DetachedSessionWindowViewModel viewModel,
        Control? content,
        Func<Control?>? rightDrawerFactory,
        Action<DetachedSessionWindow, bool>? onClosed)
    {
        Model = viewModel;
        _rightDrawerFactory = rightDrawerFactory;
        _onClosed = onClosed;

        InitializeComponent();
        DataContext = viewModel;

        Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://Octopus/Assets/Icon/octopus.png")));
        _theme = AppHost.Get<ThemeService>();
        _windowGlass = AppHost.Get<IWindowGlass>();
        ExtendClientAreaTitleBarHeightHint = _theme.Metrics.TopRowHeight;

        _hostedContent = content;
        SessionContentHost.Content = content;
        if (content is ITabContent tabContent)
        {
            tabContent.SetHostVisible(true);
        }

        Model.CloseRequested += OnCloseRequested;
        Model.PinChanged += OnPinChanged;
        Model.MiniCapsuleChanged += OnMiniCapsuleChanged;
        Model.RightPanelChanged += OnRightPanelChanged;
        ApplyRightDrawerColumn(Model.IsRightPanelOpen);
        Model.PropertyChanged += OnModelPropertyChanged;

        _theme.DensityChanged += OnDensityChanged;
        PluginThemes.ActiveEffectsChanged += OnThemeEffectsChanged;

        AddHandler(KeyDownEvent, OnWindowKeyDown, Avalonia.Interactivity.RoutingStrategies.Tunnel);

        Opened += (_, _) =>
        {
            ApplyWindowGlass();
            FocusHostedContent();
        };
        Activated += (_, _) =>
        {
            ApplyWindowGlass();
            if (_pendingFocusContentOnActivate)
            {
                _pendingFocusContentOnActivate = false;
                FocusHostedContent();
            }
        };
        Deactivated += (_, _) => ApplyWindowGlass();
        PropertyChanged += OnWindowPropertyChanged;
        Shell.WindowsMinimizeRestoreGuard.Attach(this);
    }

    public DetachedSessionWindowViewModel Model { get; }

    /// <summary>Detaches and returns the hosted content control so it can be re-attached to the main dock without interruption.</summary>
    internal Control? TakeHostedContent()
    {
        var content = _hostedContent;
        _hostedContent = null;
        SessionContentHost.Content = null;
        return content;
    }

    /// <summary>Brings this window to the front, restoring from minimized or expanding from Floating Mini Capsule mode.</summary>
    public void ActivateAndExpand()
    {
        if (_closingHandled)
        {
            return;
        }
        if (Model.IsMiniCapsule)
        {
            Model.ExpandFromCapsuleCommand.Execute(null);
        }
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        if (!IsVisible)
        {
            Show();
        }
        RaiseAndActivate();
        FocusHostedContent();
        _pendingFocusContentOnActivate = !IsActive;
        _pendingRestoreFocus = WindowState == WindowState.Minimized;

        // Re-activate after the originating window's pointer release / click unwinds and any minimize-restore
        // or mini-capsule decoration change settles on macOS, Windows, and Linux.
        var generation = ++_focusGeneration;
        UiContext.PostToUi(() =>
        {
            if (_closingHandled || generation != _focusGeneration || !IsVisible)
            {
                return;
            }
            if (WindowState == WindowState.Minimized)
            {
                WindowState = WindowState.Normal;
            }
            RaiseAndActivate();
            FocusHostedContent();
            if (IsActive)
            {
                _pendingFocusContentOnActivate = false;
            }
            if (WindowState != WindowState.Minimized)
            {
                _pendingRestoreFocus = false;
            }
        }, DispatcherPriority.Input);
    }

    private void RaiseAndActivate()
    {
        Shell.WindowsMinimizeRestoreGuard.EnsureRestoredAndForeground(this);
        Activate();
        if (!OperatingSystem.IsMacOS() && !Topmost)
        {
            Topmost = true;
            Topmost = false;
        }
    }

    /// <summary>Closes this window programmatically, optionally skipping re-attachment to the main dock (e.g. shutdown or item deleted).</summary>
    internal void CloseProgrammatically(bool reattachToMain)
    {
        _reattachOnClose = reattachToMain;
        Close();
    }

    private void OnCloseRequested(object? sender, EventArgs e) => Close();

    private void OnPinChanged(object? sender, bool pinned)
    {
        if (!Model.IsMiniCapsule)
        {
            Topmost = pinned;
        }
    }

    private void OnMiniCapsuleChanged(object? sender, bool isCapsule)
    {
        if (isCapsule)
        {
            EnterMiniCapsule();
        }
        else
        {
            ExitMiniCapsule();
        }
    }

    private void OnRightPanelChanged(object? sender, bool open)
    {
        if (open && _realizedRightDrawer is null && _rightDrawerFactory is not null)
        {
            _realizedRightDrawer = _rightDrawerFactory();
            RightDrawerHost.Content = _realizedRightDrawer;
        }
        ApplyRightDrawerColumn(open);
    }

    // The splitter resizes the grid column and honours the column's Min/MaxWidth, so the limits live there. A closed
    // drawer collapses its column to 0; a fixed width would otherwise keep reserving space for a hidden panel.
    private void ApplyRightDrawerColumn(bool open)
    {
        var column = BodyGrid.ColumnDefinitions[2];
        if (open)
        {
            column.MinWidth = RightDrawerMinWidth;
            column.MaxWidth = RightDrawerMaxWidth;
            column.Width = new GridLength(Math.Clamp(_rightDrawerWidth, RightDrawerMinWidth, RightDrawerMaxWidth));
            return;
        }
        if (column.Width.IsAbsolute && column.Width.Value > 0) _rightDrawerWidth = column.Width.Value;
        column.MinWidth = 0;
        column.MaxWidth = double.PositiveInfinity;
        column.Width = new GridLength(0);
    }

    private void OnModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DetachedSessionWindowViewModel.HasPendingApproval) && Model.IsMiniCapsule)
        {
            var targetWidth = Model.HasPendingApproval ? CapsuleApprovalWidth : CapsuleDefaultWidth;
            Width = targetWidth;
            MaxWidth = targetWidth;
        }
    }

    private void EnterMiniCapsule()
    {
        if (WindowState == WindowState.FullScreen)
        {
            WindowState = WindowState.Normal;
        }
        _savedNormalState = WindowState;
        if (WindowState == WindowState.Maximized)
        {
            WindowState = WindowState.Normal;
        }
        _savedNormalPosition = Position;
        _savedNormalWidth = Math.Max(NormalMinWidth, Bounds.Width > 0 ? Bounds.Width : Width);
        _savedNormalHeight = Math.Max(NormalMinHeight, Bounds.Height > 0 ? Bounds.Height : Height);
        _hasSavedNormalGeometry = true;

        var capsuleWidth = Model.HasPendingApproval ? CapsuleApprovalWidth : CapsuleDefaultWidth;

        WindowDecorations = Avalonia.Controls.WindowDecorations.None;
        ExtendClientAreaToDecorationsHint = false;
        CanResize = false;
        MinWidth = 280;
        MinHeight = CapsuleHeight;
        MaxWidth = capsuleWidth;
        MaxHeight = CapsuleHeight;
        Width = capsuleWidth;
        Height = CapsuleHeight;
        Topmost = true;

        if (_savedCapsulePosition is { } savedPos)
        {
            Position = savedPos;
        }
        else if (Screens.ScreenFromWindow(this) is { } screen)
        {
            var workArea = screen.WorkingArea;
            var scale = RenderScaling > 0 ? RenderScaling : 1.0;
            var pxWidth = (int)Math.Round(capsuleWidth * scale);
            var margin = (int)Math.Round(24 * scale);
            Position = new PixelPoint(
                Math.Max(workArea.X + margin, workArea.Right - pxWidth - margin),
                workArea.Y + margin);
        }

        ApplyWindowGlass();
    }

    private void ExitMiniCapsule()
    {
        _savedCapsulePosition = Position;

        MaxWidth = double.PositiveInfinity;
        MaxHeight = double.PositiveInfinity;
        MinWidth = NormalMinWidth;
        MinHeight = NormalMinHeight;
        CanResize = true;
        WindowDecorations = Avalonia.Controls.WindowDecorations.Full;
        ExtendClientAreaToDecorationsHint = true;
        ExtendClientAreaTitleBarHeightHint = _theme.Metrics.TopRowHeight;
        Topmost = Model.IsPinned;

        if (_hasSavedNormalGeometry)
        {
            Width = _savedNormalWidth;
            Height = _savedNormalHeight;
            Position = _savedNormalPosition;
            if (_savedNormalState == WindowState.Maximized)
            {
                WindowState = WindowState.Maximized;
            }
        }
        else
        {
            Width = 960;
            Height = 680;
        }

        ApplyWindowGlass();
        FocusHostedContent();
    }

    private void OnTopChromePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Handled || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }
        if (IsInteractiveSource(e.Source as Visual, TopChrome))
        {
            return;
        }
        if (e.ClickCount == 2)
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        }
        else if (WindowState != WindowState.FullScreen)
        {
            BeginMoveDrag(e);
        }
        e.Handled = true;
    }

    private void OnCapsulePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Handled || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }
        if (IsInteractiveSource(e.Source as Visual, CapsuleRoot))
        {
            return;
        }
        if (e.ClickCount == 2)
        {
            Model.ExpandFromCapsuleCommand.Execute(null);
            e.Handled = true;
            return;
        }
        BeginMoveDrag(e);
        e.Handled = true;
    }

    private static bool IsInteractiveSource(Visual? source, Visual stopAt)
    {
        for (var v = source; v is not null && !ReferenceEquals(v, stopAt); v = v.GetVisualParent())
        {
            if (v is Avalonia.Controls.Button or TextBox)
            {
                return true;
            }
        }
        return false;
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        var modifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if (e.Key == Key.W && e.KeyModifiers == modifier)
        {
            e.Handled = true;
            Close();
        }
        else if (e.Key == Key.Escape && Model.IsMiniCapsule)
        {
            e.Handled = true;
            Model.ExpandFromCapsuleCommand.Execute(null);
        }
    }

    private void FocusHostedContent()
    {
        if (!Model.IsMiniCapsule && _hostedContent is ITabContent tabContent)
        {
            tabContent.FocusContent();
        }
    }

    private void OnDensityChanged(object? sender, UiDensityMetrics metrics)
    {
        if (!Model.IsMiniCapsule)
        {
            ExtendClientAreaTitleBarHeightHint = metrics.TopRowHeight;
        }
    }

    private void OnThemeEffectsChanged(object? sender, EventArgs e) => ApplyWindowGlass();

    private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == ActualTransparencyLevelProperty)
        {
            ApplyWindowGlass();
        }
        else if (e.Property == WindowStateProperty)
        {
            var visible = WindowState != WindowState.Minimized;
            if (_hostedContent is ITabContent tabContent)
            {
                tabContent.SetHostVisible(visible);
            }
            if (visible && _pendingRestoreFocus && !_closingHandled)
            {
                _pendingRestoreFocus = false;
                RaiseAndActivate();
                FocusHostedContent();
            }
        }
    }

    private void ApplyWindowGlass()
    {
        if (_updatingGlass) return;
        _updatingGlass = true;
        try
        {
            var glass = PluginThemes.CurrentGlass;
            var chrome = PluginThemes.CurrentChrome;
            var isDark = ArcTheme.Manager.IsDark;
            var a11y = _windowGlass.GetAccessibilityState();
            var wantsNativeBackdrop = glass is not null
                && !a11y.ReduceTransparency
                && glass.Backdrop is not (GlassBackdropKind.None or GlassBackdropKind.Simulated);

            TransparencyLevelHint = wantsNativeBackdrop
                ? (glass!.Backdrop == GlassBackdropKind.Mica ? MicaHint : VibrancyHint)
                : OpaqueHint;

            var actualNative = wantsNativeBackdrop && ActualTransparencyLevel != WindowTransparencyLevel.None;
            if (glass is not null)
            {
                Background = actualNative
                    ? Brushes.Transparent
                    : (isDark ? FallbackDarkBackground : FallbackLightBackground);
            }
            else if (Model.IsMiniCapsule)
            {
                Background = Brushes.Transparent;
            }
            else
            {
                ClearValue(BackgroundProperty);
            }

            var hasSpecularRim = glass?.SpecularRim is { Enabled: true, Intensity: > 0.001 };
            Classes.Set("glass-theme", glass is not null);
            Classes.Set("glass-dark", glass is not null && isDark);
            Classes.Set("glass-light", glass is not null && !isDark);
            Classes.Set("glass-inactive", glass is not null && !IsActive);
            Classes.Set("glass-specular-rim", hasSpecularRim);
            Classes.Set("chrome-floating-islands", chrome?.Layout == ThemeChromeLayout.FloatingIslands);

            var handle = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            var nativeMaterial = actualNative
                ? glass!.Material switch
                {
                    GlassMaterialKind.Sidebar => WindowGlassMaterial.Sidebar,
                    GlassMaterialKind.UnderWindow => WindowGlassMaterial.UnderWindow,
                    GlassMaterialKind.Hud => WindowGlassMaterial.Hud,
                    _ => WindowGlassMaterial.Liquid,
                }
                : WindowGlassMaterial.None;
            _windowGlass.Apply(handle, nativeMaterial, isDark);
        }
        finally
        {
            _updatingGlass = false;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        if (_closingHandled) return;
        _closingHandled = true;
        _focusGeneration++;
        _pendingFocusContentOnActivate = false;
        _pendingRestoreFocus = false;

        _theme.DensityChanged -= OnDensityChanged;
        PluginThemes.ActiveEffectsChanged -= OnThemeEffectsChanged;
        PropertyChanged -= OnWindowPropertyChanged;
        Model.CloseRequested -= OnCloseRequested;
        Model.PinChanged -= OnPinChanged;
        Model.MiniCapsuleChanged -= OnMiniCapsuleChanged;
        Model.RightPanelChanged -= OnRightPanelChanged;
        Model.PropertyChanged -= OnModelPropertyChanged;

        if (_realizedRightDrawer?.DataContext is IDisposable disposableDrawer)
        {
            disposableDrawer.Dispose();
        }
        RightDrawerHost.Content = null;
        _realizedRightDrawer = null;

        _onClosed?.Invoke(this, _reattachOnClose);
        Model.Dispose();
    }
}
