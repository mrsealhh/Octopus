using AwAUI;
using AwAUI.Graphics;
using AwAUI.Graphics.Text;
using AwAUI.Text;

namespace Octopus.Terminal.AwAUI.CommandBlocks;

/// <summary>
/// Renders OSC 133 / 633 command-block gutter bars (green = ok, red = failed, amber = running),
/// subtle prompt separators, exit-code pills, and collapsed-output masks onto an AwAUI <see cref="DrawingContext"/>.
/// Renders nothing when shell integration is disabled or no command blocks exist.
/// </summary>
public sealed class TerminalCommandBlockLayer : ITerminalRenderLayer
{
    private static readonly Color SuccessColor = Color.FromRgba(46, 184, 92, 220);
    private static readonly Color FailedColor = Color.FromRgba(232, 72, 85, 230);
    private static readonly Color RunningColor = Color.FromRgba(240, 173, 46, 225);
    private static readonly Color NeutralColor = Color.FromRgba(148, 163, 184, 120);
    private static readonly Color SeparatorColor = Color.FromRgba(148, 163, 184, 36);
    private static readonly Stroke SeparatorStroke = new(1f);
    private static readonly Color FoldMaskColor = Color.FromRgba(26, 29, 36, 235);
    private static readonly Color FoldPillColor = Color.FromRgba(42, 47, 58, 255);
    private static readonly Color FoldPillBorderColor = Color.FromRgba(148, 163, 184, 110);
    private static readonly Stroke FoldPillBorderStroke = new(1f);
    private static readonly Color PillTextColor = Color.FromRgba(226, 232, 240, 245);

    private const long RunningFoldPillThrottleMs = 250;

    private readonly record struct CachedFoldPill(long OutputLines, string CommandLine, TextLayout Layout, long LastUsed, long UpdatedAtTick);

    private readonly Func<TerminalCommandBlockStore?> _storeProvider;
    private readonly Func<bool> _enabledProvider;
    private readonly List<TerminalCommandBlock> _visibleBlocks = [];
    private readonly Dictionary<(string Text, Color Color), TextLayout> _badgeCache = [];
    private readonly Dictionary<int, string> _failedBadgeLabels = [];
    private readonly Dictionary<long, CachedFoldPill> _foldPillCache = [];
    private TextEngine? _cachedTextEngine;
    private long _foldPillClock;
    private float _badgeCacheFontSize = -1f;
    private float _foldCacheFontSize = -1f;

    public TerminalCommandBlockLayer(Func<TerminalCommandBlockStore?> storeProvider, Func<bool> enabledProvider)
    {
        _storeProvider = storeProvider;
        _enabledProvider = enabledProvider;
    }

    public TerminalLayerPlacement Placement => TerminalLayerPlacement.Overlay;

    public void Render(DrawingContext drawingContext, TerminalRenderContext context)
    {
        if (!_enabledProvider()) return;
        var store = _storeProvider();
        if (store is null || !store.HasBlocks) return;

        var frame = context.Frame;
        if (frame is null || frame.Rows.Length == 0) return;

        var cell0 = context.CellBounds(0, 0, 1);
        var cellW = cell0.Width;
        var cellH = cell0.Height;
        if (cellW <= 0f || cellH <= 0f) return;

        var originX = cell0.X;
        var originY = cell0.Y;
        var viewportRows = frame.Rows.Length;
        var viewportCols = frame.Rows[0].Cells.Length;
        var viewportWidth = viewportCols * cellW;
        var viewportHeight = viewportRows * cellH;
        var viewportRect = new Rect(context.ContentBox.X, originY, (originX - context.ContentBox.X) + viewportWidth, viewportHeight);
        var topRow = frame.Scrollbar.Offset;
        var bottomRow = topRow + viewportRows - 1;

        store.CopyVisibleSnapshots(topRow, bottomRow, _visibleBlocks);
        if (_visibleBlocks.Count == 0) return;

        var textEngine = context.TextEngine;
        if (!ReferenceEquals(textEngine, _cachedTextEngine))
        {
            _badgeCache.Clear();
            _foldPillCache.Clear();
            _cachedTextEngine = textEngine;
        }

        var badgeFontSize = MathF.Max(10f, cellH * 0.62f);
        if (MathF.Abs(badgeFontSize - _badgeCacheFontSize) > 0.01f)
        {
            _badgeCache.Clear();
            _badgeCacheFontSize = badgeFontSize;
        }
        var foldFontSize = MathF.Max(11f, cellH * 0.68f);
        if (MathF.Abs(foldFontSize - _foldCacheFontSize) > 0.01f)
        {
            _foldPillCache.Clear();
            _foldCacheFontSize = foldFontSize;
        }

        drawingContext.Save();
        drawingContext.ClipRect(viewportRect);
        try
        {
            for (var i = 0; i < _visibleBlocks.Count; i++)
            {
                var block = _visibleBlocks[i];
                var blockStart = block.PromptRow;
                var blockEnd = Math.Max(block.PromptRow, block.EndRow);
                if (blockEnd < topRow || blockStart > bottomRow) continue;

                var visStart = Math.Max(blockStart, topRow) - topRow;
                var visEnd = Math.Min(blockEnd, bottomRow) - topRow;
                var yTop = originY + (visStart * cellH);
                var barHeight = MathF.Max(cellH, (visEnd - visStart + 1) * cellH);

                var color = block.State switch
                {
                    CommandState.Running => RunningColor,
                    CommandState.Finished when block.IsFailed => FailedColor,
                    CommandState.Finished => SuccessColor,
                    _ => NeutralColor,
                };

                // 3px colored status bar in the left gutter.
                var gutterX = MathF.Max(context.ContentBox.X + 1f, originX - 5f);
                drawingContext.FillRect(new Rect(gutterX, yTop + 1f, 3f, MathF.Max(4f, barHeight - 2f)), color);

                // Subtle separator line at prompt start when visible.
                if (blockStart >= topRow && blockStart <= bottomRow)
                {
                    var promptY = originY + ((blockStart - topRow) * cellH);
                    drawingContext.DrawLine(
                        new Point(originX, promptY),
                        new Point(originX + viewportWidth, promptY),
                        SeparatorColor,
                        SeparatorStroke);

                    // Compact status badge on right edge of prompt row.
                    if (textEngine is not null && block.State is CommandState.Finished or CommandState.Running)
                    {
                        var badgeText = block.State == CommandState.Running
                            ? "●"
                            : (block.IsFailed ? GetFailedBadgeLabel(block.ExitCode ?? 1) : "✓");
                        var layout = GetCachedBadgeLayout(textEngine, badgeText, color, badgeFontSize);
                        var bx = MathF.Max(originX, originX + viewportWidth - layout.Width - 8f);
                        var by = promptY + MathF.Max(0f, (cellH - layout.Height) * 0.5f);
                        layout.Paint(drawingContext, new Point(bx, by));
                    }
                }

                // Collapsed block overlay: masks output rows with an expandable summary pill.
                if (block.IsCollapsed && block.OutputStartRow is { } outStart && blockEnd >= outStart)
                {
                    var foldVisStart = Math.Max(outStart, topRow) - topRow;
                    var foldVisEnd = Math.Min(blockEnd, bottomRow) - topRow;
                    if (foldVisEnd >= foldVisStart)
                    {
                        var fy = originY + (foldVisStart * cellH);
                        var fh = (foldVisEnd - foldVisStart + 1) * cellH;
                        drawingContext.FillRect(new Rect(originX, fy, viewportWidth, fh), FoldMaskColor);

                        if (textEngine is not null)
                        {
                            var layout = GetCachedFoldPillLayout(
                                textEngine,
                                block.Id,
                                block.OutputLineCount,
                                block.CommandLine ?? "",
                                block.IsRunning,
                                foldFontSize);
                            var pillW = MathF.Min(viewportWidth - 16f, layout.Width + 18f);
                            var pillH = MathF.Min(fh, MathF.Max(cellH, layout.Height + 6f));
                            var pillRect = new Rect(originX + 6f, fy + 1f, MathF.Max(80f, pillW), pillH);
                            var rr = new RoundRect(pillRect, 4f);
                            drawingContext.FillRoundRect(in rr, FoldPillColor);
                            drawingContext.StrokeRoundRect(in rr, FoldPillBorderColor, FoldPillBorderStroke);
                            layout.Paint(drawingContext, new Point(pillRect.X + 9f, pillRect.Y + MathF.Max(0f, (pillRect.Height - layout.Height) * 0.5f)));
                        }
                    }
                }
            }
        }
        finally
        {
            drawingContext.Restore();
        }
    }

    private string GetFailedBadgeLabel(int exitCode)
    {
        if (!_failedBadgeLabels.TryGetValue(exitCode, out var label))
        {
            if (_failedBadgeLabels.Count >= 64) _failedBadgeLabels.Clear();
            label = $"✗ {exitCode}";
            _failedBadgeLabels[exitCode] = label;
        }
        return label;
    }

    private TextLayout GetCachedFoldPillLayout(
        TextEngine engine,
        long blockId,
        long outputLineCount,
        string commandLine,
        bool isRunning,
        float fontSize)
    {
        var hasExisting = _foldPillCache.TryGetValue(blockId, out var cached);
        if (hasExisting && string.Equals(cached.CommandLine, commandLine, StringComparison.Ordinal))
        {
            if (cached.OutputLines == outputLineCount
                || (isRunning && Environment.TickCount64 - cached.UpdatedAtTick < RunningFoldPillThrottleMs))
            {
                _foldPillCache[blockId] = cached with { LastUsed = ++_foldPillClock };
                return cached.Layout;
            }
        }
        if (!hasExisting && _foldPillCache.Count >= 64)
        {
            var oldestId = 0L;
            var oldestUsed = long.MaxValue;
            var found = false;
            foreach (var (id, entry) in _foldPillCache)
            {
                if (!found || entry.LastUsed < oldestUsed)
                {
                    oldestUsed = entry.LastUsed;
                    oldestId = id;
                    found = true;
                }
            }
            if (found)
            {
                _foldPillCache.Remove(oldestId);
            }
        }
        var cmdPreview = string.IsNullOrWhiteSpace(commandLine)
            ? ""
            : (commandLine.Length > 48 ? string.Concat(commandLine.AsSpan(0, 48), "…") : commandLine);
        var label = cmdPreview.Length == 0
            ? $"▶ 已折叠 {outputLineCount} 行输出（点击左侧标记展开）"
            : $"▶ {cmdPreview} · 已折叠 {outputLineCount} 行输出（点击展开）";
        var style = new ParagraphStyle
        {
            TextStyle = new TextStyle
            {
                FontSize = fontSize,
                FontWeight = FontWeight.SemiBold,
                Color = PillTextColor,
            },
            MaxLines = 1,
        };
        var layout = engine.CreateLayout(label, style);
        _foldPillCache[blockId] = new CachedFoldPill(outputLineCount, commandLine, layout, ++_foldPillClock, Environment.TickCount64);
        return layout;
    }

    private TextLayout GetCachedBadgeLayout(TextEngine engine, string text, Color color, float fontSize)
    {
        var key = (text, color);
        if (_badgeCache.TryGetValue(key, out var cached))
        {
            return cached;
        }
        if (_badgeCache.Count >= 64)
        {
            _badgeCache.Clear();
        }
        var style = new ParagraphStyle
        {
            TextStyle = new TextStyle
            {
                FontSize = fontSize,
                FontWeight = FontWeight.SemiBold,
                Color = color,
            },
            MaxLines = 1,
        };
        var layout = engine.CreateLayout(text, style);
        _badgeCache[key] = layout;
        return layout;
    }
}
