using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using TKCode.Arc;
using TKCode.Arc.DesignTokens;

namespace Octopus.App.Common;

/// <summary>Event arguments raised when a user clicks one of the inline effort bars on a model row.</summary>
public sealed class InlineEffortPickedEventArgs(RoutedEvent routedEvent, string modelId, int effortIndex) : RoutedEventArgs(routedEvent)
{
    public string ModelId { get; } = modelId;
    public int EffortIndex { get; } = effortIndex;
}

/// <summary>
/// Compact inline reasoning-effort bar strip shown on model rows on hover: displays the active (or hovered) effort
/// label beside ascending signal bars; hovering the bars previews the target effort level, and clicking selects both
/// the model and that effort level in one step.
/// </summary>
public sealed class InlineEffortBars : Control
{
    public static readonly StyledProperty<IReadOnlyList<string>?> LabelsProperty =
        AvaloniaProperty.Register<InlineEffortBars, IReadOnlyList<string>?>(nameof(Labels));

    public static readonly StyledProperty<int> SelectedIndexProperty =
        AvaloniaProperty.Register<InlineEffortBars, int>(nameof(SelectedIndex));

    public static readonly StyledProperty<string?> ModelIdProperty =
        AvaloniaProperty.Register<InlineEffortBars, string?>(nameof(ModelId));

    public static readonly RoutedEvent<InlineEffortPickedEventArgs> EffortPickedEvent =
        RoutedEvent.Register<InlineEffortBars, InlineEffortPickedEventArgs>(nameof(EffortPicked), RoutingStrategies.Bubble);

    private const double BarWidth = 2.6;
    private const double BarGap = 2.8;
    private const double MinBarHeight = 4.5;
    private const double MaxBarHeight = 13.5;
    private const double LabelToBarGap = 7.0;
    private const double ControlHeight = 20.0;
    private const double BarHitPad = 4.0;

    private static readonly SolidColorBrush BarOffDark = new(Color.FromArgb(0x36, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush BarOffLight = new(Color.FromArgb(0x2A, 0x0F, 0x17, 0x2A));
    private static readonly SolidColorBrush BarOnMutedDark = new(Color.FromArgb(0xB8, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush BarOnMutedLight = new(Color.FromArgb(0xA6, 0x0F, 0x17, 0x2A));
    private static readonly SolidColorBrush BarOnBrightDark = new(Color.FromArgb(0xF5, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush BarOnBrightLight = new(Color.FromArgb(0xF0, 0x0F, 0x17, 0x2A));

    private int _hoveredIndex = -1;
    private double _barsLeft;
    private double _barsWidth;

    static InlineEffortBars()
    {
        AffectsMeasure<InlineEffortBars>(LabelsProperty, SelectedIndexProperty);
        AffectsRender<InlineEffortBars>(LabelsProperty, SelectedIndexProperty, ModelIdProperty, IsEnabledProperty);
    }

    public InlineEffortBars()
    {
        Cursor = new Cursor(StandardCursorType.Hand);
    }

    public event EventHandler<InlineEffortPickedEventArgs>? EffortPicked
    {
        add => AddHandler(EffortPickedEvent, value);
        remove => RemoveHandler(EffortPickedEvent, value);
    }

    public IReadOnlyList<string>? Labels
    {
        get => GetValue(LabelsProperty);
        set => SetValue(LabelsProperty, value);
    }

    public int SelectedIndex
    {
        get => GetValue(SelectedIndexProperty);
        set => SetValue(SelectedIndexProperty, value);
    }

    public string? ModelId
    {
        get => GetValue(ModelIdProperty);
        set => SetValue(ModelIdProperty, value);
    }

    internal int HoveredIndex => _hoveredIndex;

    private int StepCount => Labels?.Count ?? 0;

    private int ClampedIndex => StepCount <= 1 ? 0 : Math.Clamp(SelectedIndex, 0, StepCount - 1);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ArcTheme.Manager.StateChanged += OnThemeStateChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ArcTheme.Manager.StateChanged -= OnThemeStateChanged;
        _hoveredIndex = -1;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnThemeStateChanged(object? sender, ArcThemeChangedEventArgs e) => InvalidateVisual();

    protected override Size MeasureOverride(Size availableSize)
    {
        var count = StepCount;
        if (count <= 1) return new Size(0, 0);

        var fontFamily = TextElement.GetFontFamily(this);
        var maxLabelWidth = 0.0;
        for (var i = 0; i < count; i++)
        {
            var text = CreateLabel(Labels![i], fontFamily, FontWeight.Medium, Brushes.White);
            if (text.Width > maxLabelWidth) maxLabelWidth = text.Width;
        }

        var barsWidth = count * BarWidth + (count - 1) * BarGap;
        var totalWidth = Math.Ceiling(maxLabelWidth + LabelToBarGap + barsWidth + BarHitPad);
        return new Size(totalWidth, ControlHeight);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var next = HitTestBarIndex(e.GetPosition(this).X);
        if (next != _hoveredIndex)
        {
            _hoveredIndex = next;
            InvalidateVisual();
        }
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_hoveredIndex != -1)
        {
            _hoveredIndex = -1;
            InvalidateVisual();
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!IsEnabled || StepCount <= 1 || string.IsNullOrWhiteSpace(ModelId)) return;
        if (e.Pointer.Type != PointerType.Touch && !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        var clicked = HitTestBarIndex(e.GetPosition(this).X);
        var targetIndex = clicked >= 0 ? clicked : ClampedIndex;
        RaiseEvent(new InlineEffortPickedEventArgs(EffortPickedEvent, ModelId!, targetIndex));
        e.Handled = true;
    }

    private int HitTestBarIndex(double x)
    {
        var count = StepCount;
        if (count <= 1 || _barsWidth <= 0) return -1;
        var start = _barsLeft - BarHitPad;
        var end = _barsLeft + _barsWidth + BarHitPad;
        if (x < start || x > end) return -1;

        var step = BarWidth + BarGap;
        var idx = (int)Math.Floor((x - _barsLeft + BarGap * 0.5) / step);
        return Math.Clamp(idx, 0, count - 1);
    }

    public override void Render(DrawingContext context)
    {
        var count = StepCount;
        if (count <= 1 || Bounds.Width <= 0 || Bounds.Height <= 0) return;

        // Full-bounds transparent hit target so hovering the label or bars stays responsive.
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));

        var isDark = ArcTheme.Manager.IsDark;
        var isHoveringBars = _hoveredIndex >= 0;
        var activeIndex = isHoveringBars ? _hoveredIndex : ClampedIndex;

        var barsWidth = count * BarWidth + (count - 1) * BarGap;
        _barsWidth = barsWidth;
        _barsLeft = Math.Max(0, Bounds.Width - barsWidth - 1.0);

        var labelText = Labels![Math.Clamp(activeIndex, 0, count - 1)];
        var labelBrush = isHoveringBars
            ? ResolveBrush(ArcDesignTokenKind.Foreground, isDark ? Brushes.White : Brushes.Black)
            : ResolveBrush(ArcDesignTokenKind.TextMuted, Brushes.Gray);
        var formatted = CreateLabel(
            labelText,
            TextElement.GetFontFamily(this),
            isHoveringBars ? FontWeight.Medium : FontWeight.Normal,
            labelBrush);

        var labelX = Math.Max(0, _barsLeft - LabelToBarGap - formatted.Width);
        var labelY = (Bounds.Height - formatted.Height) * 0.5;
        context.DrawText(formatted, new Point(labelX, labelY));

        var onBrush = isHoveringBars
            ? (isDark ? BarOnBrightDark : BarOnBrightLight)
            : (isDark ? BarOnMutedDark : BarOnMutedLight);
        var offBrush = isDark ? BarOffDark : BarOffLight;

        var baseline = (Bounds.Height + MaxBarHeight) * 0.5;
        var radius = BarWidth * 0.5;
        for (var i = 0; i < count; i++)
        {
            var t = count == 1 ? 1.0 : i / (double)(count - 1);
            var h = MinBarHeight + (MaxBarHeight - MinBarHeight) * t;
            var x = _barsLeft + i * (BarWidth + BarGap);
            var y = baseline - h;
            var isLit = i <= activeIndex;
            context.DrawRectangle(isLit ? onBrush : offBrush, null, new Rect(x, y, BarWidth, h), radius, radius);
        }
    }

    private static FormattedText CreateLabel(string text, FontFamily fontFamily, FontWeight weight, IBrush brush) =>
        new(
            text,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            new Typeface(fontFamily, FontStyle.Normal, weight),
            11.5,
            brush);

    private IBrush ResolveBrush(ArcDesignTokenKind kind, IBrush fallback)
    {
        if (Application.Current is { } app
            && app.TryGetResource(ArcDesignTokens.Key(kind), app.ActualThemeVariant, out var value))
        {
            if (value is IBrush brush) return brush;
            if (value is Color color) return new SolidColorBrush(color);
        }
        return fallback;
    }
}
