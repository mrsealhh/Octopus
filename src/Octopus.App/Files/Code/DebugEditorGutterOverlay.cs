using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Octopus.App.Debug;
using TKCode.Arc;

namespace Octopus.App.Files.Code;

/// <summary>
/// Lightweight non-hit-testable overlay aligned with <see cref="CodeEditor"/> that renders debug breakpoint glyphs
/// inside the 18 px gutter column (solid red dots for verified/pending breakpoints, hollow red rings when explicitly
/// unverified by the adapter), a yellow paused-frame arrow on the active stopped line, and the full-line paused
/// execution highlight synchronized with the editor's <c>ModelDecoration</c>.
/// </summary>
public sealed class DebugEditorGutterOverlay : Control
{
    private static readonly IBrush BreakpointFill = new SolidColorBrush(Color.FromRgb(0xE5, 0x14, 0x00));
    private static readonly IPen BreakpointUnverifiedPen = new Pen(BreakpointFill, 1.5);
    private static readonly IBrush PausedArrowFill = new SolidColorBrush(Color.FromRgb(0xEA, 0xB3, 0x08));
    private static readonly IPen PausedArrowStroke = new Pen(new SolidColorBrush(Color.FromRgb(0xA1, 0x62, 0x07)), 0.8);
    private static readonly IBrush PausedLineBackground = new SolidColorBrush(Color.FromArgb(0x30, 0xEA, 0xB3, 0x08));
    private static readonly IPen PausedLineBorder = new Pen(new SolidColorBrush(Color.FromArgb(0x88, 0xEA, 0xB3, 0x08)), 1);

    private CodeEditor? _editor;
    private IReadOnlyList<BreakpointEntry> _breakpoints = [];
    private int? _pausedLine;
    private bool _isEnabled;

    public DebugEditorGutterOverlay()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;
    }

    public int? PausedLine => _pausedLine;
    public IReadOnlyList<BreakpointEntry> Breakpoints => _breakpoints;

    public void Attach(CodeEditor editor)
    {
        _editor = editor;
        InvalidateVisual();
    }

    public void UpdateState(bool isEnabled, IReadOnlyList<BreakpointEntry> breakpoints, int? pausedLine)
    {
        _isEnabled = isEnabled;
        _breakpoints = breakpoints;
        _pausedLine = pausedLine;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (!_isEnabled || _editor is null || (_breakpoints.Count == 0 && _pausedLine is null))
        {
            return;
        }
        var view = CodeEditorInterop.GetEditorView(_editor);
        if (view is null || view.Bounds.Width <= 0 || view.Bounds.Height <= 0)
        {
            return;
        }

        var origin = view.TranslatePoint(default, this) ?? default;
        var gutterX = origin.X + CodeEditorInterop.GetGutterLeadingPadding(_editor);
        var gutterWidth = CodeEditorInterop.BreakpointGutterColumnWidth;
        var centerX = gutterX + (gutterWidth / 2.0);
        var viewWidth = view.Bounds.Width;

        // 1. Full-line paused execution highlight.
        if (_pausedLine is { } paused && paused >= 1
            && CodeEditorInterop.GetScrolledLinePosition(_editor, paused) is { } pausedPos)
        {
            var top = origin.Y + pausedPos.Top;
            var height = pausedPos.Height;
            if (height > 0 && top + height >= 0 && top <= Bounds.Height)
            {
                var lineRect = new Rect(origin.X, top, viewWidth, height);
                context.FillRectangle(PausedLineBackground, lineRect);
                context.DrawLine(PausedLineBorder, new Point(origin.X, top + 0.5), new Point(origin.X + viewWidth, top + 0.5));
                context.DrawLine(PausedLineBorder, new Point(origin.X, top + height - 0.5), new Point(origin.X + viewWidth, top + height - 0.5));
            }
        }

        // 2. Breakpoint dots (solid red for verified/pending, hollow ring for explicitly unverified).
        foreach (var bp in _breakpoints)
        {
            if (CodeEditorInterop.GetScrolledLinePosition(_editor, bp.Line) is not { } pos) continue;
            var top = origin.Y + pos.Top;
            var height = pos.Height;
            if (height <= 0 || top + height < 0 || top > Bounds.Height) continue;

            var centerY = top + (height / 2.0);
            const double radius = 4.5;
            if (bp.State == BreakpointVerificationState.Unverified)
            {
                context.DrawEllipse(null, BreakpointUnverifiedPen, new Point(centerX, centerY), radius, radius);
            }
            else
            {
                context.DrawEllipse(BreakpointFill, null, new Point(centerX, centerY), radius, radius);
            }
        }

        // 3. Yellow paused-frame indicator arrow on the active stopped line.
        if (_pausedLine is { } stoppedLine && stoppedLine >= 1
            && CodeEditorInterop.GetScrolledLinePosition(_editor, stoppedLine) is { } stoppedPos)
        {
            var top = origin.Y + stoppedPos.Top;
            var height = stoppedPos.Height;
            if (height > 0 && top + height >= 0 && top <= Bounds.Height)
            {
                var cy = top + (height / 2.0);
                var arrow = BuildPausedArrowGeometry(centerX, cy);
                context.DrawGeometry(PausedArrowFill, PausedArrowStroke, arrow);
            }
        }
    }

    private static StreamGeometry BuildPausedArrowGeometry(double cx, double cy)
    {
        var geometry = new StreamGeometry();
        using var ctx = geometry.Open();
        ctx.BeginFigure(new Point(cx - 4.5, cy - 3.5), isFilled: true);
        ctx.LineTo(new Point(cx + 0.5, cy - 3.5));
        ctx.LineTo(new Point(cx + 5.0, cy));
        ctx.LineTo(new Point(cx + 0.5, cy + 3.5));
        ctx.LineTo(new Point(cx - 4.5, cy + 3.5));
        ctx.EndFigure(isClosed: true);
        return geometry;
    }
}
