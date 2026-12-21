using AwA.Arc.Terminal;
using AwAUI;
using AwAUI.Graphics;

namespace Octopus.Terminal.AwAUI;

/// <summary>
/// Draws selection highlights, search matches (with the current match highlighted stronger), and the underline of
/// the link currently under the pointer onto an AwAUI <see cref="DrawingContext"/>. Imperative and zero-rebuild:
/// invokes <c>invalidatePaint</c> only when spans actually change.
/// </summary>
public sealed class SelectionOverlay
{
    private static readonly Color MatchFillColor = Color.FromRgba(0xF2, 0xC0, 0x2E, 0x5A);
    private static readonly Color CurrentFillColor = Color.FromRgba(0xFF, 0x8A, 0x1F, 0xB0);
    private static readonly Color CurrentBorderColor = Color.FromRgb(0xFF, 0xB3, 0x47);
    private static readonly Stroke CurrentBorderStroke = new(1f);
    private static readonly Color LinkColor = Color.FromRgb(0x5B, 0x9D, 0xFF);

    private readonly Action? _invalidatePaint;
    private Color _selectionColor = TerminalPalettes.DefaultSelectionColor;
    private Color? _customSelectionColor;
    private CellSpan[] _spans = [];
    private CellSpan[] _matches = [];
    private CellSpan[] _current = [];
    private IReadOnlyList<CellSpan> _link = [];

    public SelectionOverlay(Action? invalidatePaint = null)
    {
        _invalidatePaint = invalidatePaint;
    }

    public Color SelectionColor => _selectionColor;

    public IReadOnlyList<CellSpan> SelectionSpans => _spans;

    public IReadOnlyList<CellSpan> SearchMatches => _matches;

    public IReadOnlyList<CellSpan> CurrentSearchMatches => _current;

    public IReadOnlyList<CellSpan> LinkSpans => _link;

    /// <summary>Updates the selection highlight color (from <see cref="TerminalPalettes.SelectionColorFor"/>).</summary>
    public void SetSelectionColor(Color? color)
    {
        if (_customSelectionColor == color) return;
        _customSelectionColor = color;
        _selectionColor = color ?? TerminalPalettes.DefaultSelectionColor;
        if (_spans.Length > 0) _invalidatePaint?.Invoke();
    }

    /// <summary>Updates the selection and search matches from <paramref name="frame"/>.</summary>
    public bool Update(FrameSnapshot? frame)
    {
        var spans = frame?.Selection ?? [];
        var matches = frame?.Search?.Matches ?? [];
        var current = frame?.Search?.Selected ?? [];
        if (spans.Length == 0 && _spans.Length == 0
            && matches.Length == 0 && _matches.Length == 0
            && current.Length == 0 && _current.Length == 0)
        {
            return false;
        }
        if (ReferenceEquals(spans, _spans) && ReferenceEquals(matches, _matches) && ReferenceEquals(current, _current))
        {
            return false;
        }
        (_spans, _matches, _current) = (spans, matches, current);
        _invalidatePaint?.Invoke();
        return true;
    }

    /// <summary>Underlines the cells of the link under the pointer; null removes the underline.</summary>
    public bool SetLink(LinkHit? link)
    {
        var spans = link?.Spans ?? [];
        if (spans.Count == 0 && _link.Count == 0) return false;
        _link = spans;
        _invalidatePaint?.Invoke();
        return true;
    }

    public void Render(DrawingContext context, in TerminalRenderContext renderContext)
    {
        if (_spans.Length + _matches.Length + _current.Length + _link.Count == 0) return;

        foreach (var span in _matches)
        {
            var rr = new RoundRect(RectOf(in renderContext, span), 2f);
            context.FillRoundRect(in rr, MatchFillColor);
        }
        foreach (var span in _current)
        {
            var rr = new RoundRect(RectOf(in renderContext, span), 2f);
            context.FillRoundRect(in rr, CurrentFillColor);
            context.StrokeRoundRect(in rr, CurrentBorderColor, CurrentBorderStroke);
        }
        foreach (var span in _spans)
        {
            context.FillRect(RectOf(in renderContext, span), _selectionColor);
        }
        for (var i = 0; i < _link.Count; i++)
        {
            var rect = RectOf(in renderContext, _link[i]);
            context.FillRect(new Rect(rect.X, rect.Bottom - 2f, rect.Width, 1f), LinkColor);
        }
    }

    private static Rect RectOf(in TerminalRenderContext renderContext, CellSpan span)
    {
        var spanCols = Math.Max(1, span.EndColumn - span.StartColumn + 1);
        return renderContext.CellBounds(span.Row, span.StartColumn, spanCols);
    }
}
