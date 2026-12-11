using System.Collections.Immutable;
using System.Net;
using System.Text;
using StreamMark.Avalonia.Selection;
using StreamMark.Core.Model;
using StreamMark.Core.Parsing;
using StreamMark.Core.Streaming;

namespace Octopus.App.Common;

/// <summary>
/// Dual-format clipboard payload for rich copy (#206, #303): <see cref="PlainText"/> preserves the raw Markdown or
/// plain source (used by "Copy as Markdown"), <see cref="HtmlFragment"/> carries clean semantic HTML, and
/// <see cref="ReadableText"/> overrides the plain-text slot for rich copy when already known (such as plain user
/// messages or standalone code blocks whose blank lines and literal punctuation must stay verbatim).
/// </summary>
public sealed record RichTextPayload(string PlainText, string HtmlFragment, bool IsBlockHtml = true, string? ReadableText = null);

/// <summary>
/// Converts Markdown documents, partial StreamMark selections, and plain user messages into clean semantic HTML
/// (preserving headings, lists, bold/italic/strikethrough, blockquotes, links, inline code, code blocks, and tables
/// without any theme foreground or background colors) plus matching sliced plain/Markdown text.
/// </summary>
public static class MarkdownRichHtml
{
    private const string MonoFontStyle = "font-family: ui-monospace, SFMono-Regular, Menlo, Consolas, monospace;";
    private const string PreStyle = "font-family: ui-monospace, SFMono-Regular, Menlo, Consolas, monospace; white-space: pre-wrap;";
    private const string TableStyle = "border-collapse: collapse;";

    /// <summary>Converts a full Markdown document into a clean semantic HTML fragment.</summary>
    public static string MarkdownToHtml(string? markdown)
    {
        if (string.IsNullOrEmpty(markdown)) return "";
        var blocks = MarkdownParser.Parse(markdown, MarkdownProfile.Default);
        return BlocksToHtml(blocks);
    }

    /// <summary>Builds a full dual-format payload for a Markdown message (preserving raw Markdown as plain text).</summary>
    public static RichTextPayload FromMarkdown(string? markdown)
    {
        if (string.IsNullOrEmpty(markdown)) return new RichTextPayload("", "");
        return new RichTextPayload(markdown, MarkdownToHtml(markdown), IsBlockHtml: true);
    }

    /// <summary>
    /// Converts plain text (such as a user message bubble or partial plain selection) into clean semantic HTML.
    /// Blank-line-separated paragraphs become <c>&lt;p&gt;</c> elements and single newlines become <c>&lt;br&gt;</c>.
    /// </summary>
    public static string PlainTextToHtml(string? text, bool inlineIfSingleParagraph = false)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var normalized = NormalizeNewlines(text);
        var paragraphs = normalized.Split("\n\n", StringSplitOptions.None);
        if (inlineIfSingleParagraph && paragraphs.Length == 1)
        {
            return EncodePlainWithBreaks(paragraphs[0]);
        }

        var sb = new StringBuilder(normalized.Length + paragraphs.Length * 8);
        for (var i = 0; i < paragraphs.Length; i++)
        {
            sb.Append("<p>");
            sb.Append(EncodePlainWithBreaks(paragraphs[i]));
            sb.Append("</p>");
        }
        return sb.ToString();
    }

    /// <summary>Builds a dual-format payload for plain text (e.g. a user message or partial plain selection).</summary>
    public static RichTextPayload FromPlainText(string? text, bool inlineIfSingleParagraph = false)
    {
        if (string.IsNullOrEmpty(text)) return new RichTextPayload("", "", IsBlockHtml: !inlineIfSingleParagraph);
        var normalized = NormalizeNewlines(text);
        var isInline = inlineIfSingleParagraph && !normalized.Contains("\n\n", StringComparison.Ordinal);
        return new RichTextPayload(text, PlainTextToHtml(text, inlineIfSingleParagraph), IsBlockHtml: !isInline, ReadableText: text);
    }

    /// <summary>
    /// Extracts ONLY the selected range <c>[start, end)</c> from a parsed StreamMark <see cref="DocumentSnapshot"/>,
    /// generating properly closed semantic HTML and matching sliced Markdown/plain text.
    /// </summary>
    public static RichTextPayload ExtractSelection(DocumentSnapshot snapshot, TextPoint start, TextPoint end)
    {
        if (snapshot is null || snapshot.Count == 0) return new RichTextPayload("", "");
        List<MarkdownBlock> blocks = [with(capacity: snapshot.Count)];
        foreach (var block in snapshot.Blocks)
        {
            blocks.Add(block);
        }
        return ExtractSelection(blocks, start, end);
    }

    /// <summary>
    /// Extracts ONLY the selected range <c>[start, end)</c> from a sequence of top-level <see cref="MarkdownBlock"/>s.
    /// Segment indices follow <see cref="BlockText.Segments(MarkdownBlock)"/> exactly.
    /// </summary>
    public static RichTextPayload ExtractSelection(IReadOnlyList<MarkdownBlock> blocks, TextPoint start, TextPoint end)
    {
        if (blocks.Count == 0) return new RichTextPayload("", "");
        if (start.CompareTo(end) > 0) (start, end) = (end, start);
        if (start.CompareTo(end) == 0) return new RichTextPayload("", "");

        var isSingleTopBlock = start.BlockKey == end.BlockKey;
        List<(string Html, bool IsBlock)> htmlParts = [with(capacity: 4)];
        List<string> mdParts = [with(capacity: 4)];

        for (var i = 0; i < blocks.Count; i++)
        {
            var block = blocks[i];
            if (block.Key < start.BlockKey) continue;
            if (block.Key > end.BlockKey) break;

            var ctx = new SelectionSliceContext(block.Key, start, end, isSingleTopBlock);
            var rendered = RenderBlock(block, ref ctx, listDepth: 0);
            if (!rendered.HasContent) continue;
            htmlParts.Add((rendered.Html, rendered.IsBlock));
            if (!string.IsNullOrEmpty(rendered.Markdown))
            {
                mdParts.Add(rendered.Markdown);
            }
        }

        if (htmlParts.Count == 0) return new RichTextPayload("", "");
        if (htmlParts.Count == 1)
        {
            return new RichTextPayload(
                mdParts.Count > 0 ? mdParts[0] : "",
                htmlParts[0].Html,
                IsBlockHtml: htmlParts[0].IsBlock);
        }

        var html = new StringBuilder();
        foreach (var (partHtml, isBlock) in htmlParts)
        {
            if (isBlock)
            {
                html.Append(partHtml);
            }
            else
            {
                html.Append("<p>").Append(partHtml).Append("</p>");
            }
        }
        return new RichTextPayload(string.Join("\n\n", mdParts), html.ToString(), IsBlockHtml: true);
    }

    /// <summary>
    /// Combines multiple message/segment payloads (from a cross-message selection) in reading order into a single
    /// dual-format payload.
    /// </summary>
    public static RichTextPayload Combine(IReadOnlyList<RichTextPayload> parts)
    {
        if (parts.Count == 0) return new RichTextPayload("", "");
        List<RichTextPayload> nonEmpty = [with(capacity: parts.Count)];
        for (var i = 0; i < parts.Count; i++)
        {
            if (!string.IsNullOrEmpty(parts[i].PlainText) || !string.IsNullOrEmpty(parts[i].HtmlFragment))
            {
                nonEmpty.Add(parts[i]);
            }
        }

        if (nonEmpty.Count == 0) return new RichTextPayload("", "");
        if (nonEmpty.Count == 1) return nonEmpty[0];

        var plain = new StringBuilder();
        var readable = new StringBuilder();
        var html = new StringBuilder();
        for (var i = 0; i < nonEmpty.Count; i++)
        {
            var part = nonEmpty[i];
            if (!string.IsNullOrEmpty(part.PlainText))
            {
                if (plain.Length > 0) plain.Append("\n\n");
                plain.Append(part.PlainText);
            }
            var partReadable = RichClipboardWriter.PlainTextOf(part);
            if (!string.IsNullOrEmpty(partReadable))
            {
                if (readable.Length > 0) readable.Append("\n\n");
                readable.Append(partReadable);
            }
            if (!string.IsNullOrEmpty(part.HtmlFragment))
            {
                if (part.IsBlockHtml)
                {
                    html.Append(part.HtmlFragment);
                }
                else
                {
                    html.Append("<p>").Append(part.HtmlFragment).Append("</p>");
                }
            }
        }
        return new RichTextPayload(plain.ToString(), html.ToString(), IsBlockHtml: true, ReadableText: readable.ToString());
    }

    internal static string BlocksToHtml(ImmutableArray<MarkdownBlock> blocks)
    {
        if (blocks.IsDefaultOrEmpty) return "";
        var sb = new StringBuilder(256);
        for (var i = 0; i < blocks.Length; i++)
        {
            var ctx = SelectionSliceContext.WholeDocument(blocks[i].Key);
            var rendered = RenderBlock(blocks[i], ref ctx, listDepth: 0);
            if (rendered.HasContent)
            {
                sb.Append(rendered.Html);
            }
        }
        return sb.ToString();
    }

    private readonly record struct RenderedBlock(string Html, string Markdown, bool IsBlock, bool HasContent)
    {
        public static RenderedBlock Empty => new("", "", IsBlock: true, HasContent: false);
    }

    private struct SelectionSliceContext(int blockKey, TextPoint start, TextPoint end, bool isSingleTopBlock, bool isWholeDocument = false)
    {
        public int BlockKey { get; } = blockKey;
        public TextPoint Start { get; } = start;
        public TextPoint End { get; } = end;
        public bool IsSingleTopBlock { get; } = isSingleTopBlock;
        public bool IsWholeDocument { get; } = isWholeDocument;
        public int SegmentIndex;

        public static SelectionSliceContext WholeDocument(int blockKey) =>
            new(blockKey, default, default, isSingleTopBlock: false, isWholeDocument: true);

        /// <summary>
        /// Advances <see cref="SegmentIndex"/> by 1 and returns the selected character slice <c>[start, end)</c>
        /// within a segment of length <paramref name="length"/>, or null if this segment is outside the selection.
        /// </summary>
        public (int Start, int End, bool IsFull)? NextSegmentSlice(int length)
        {
            var seg = SegmentIndex++;
            if (IsWholeDocument) return (0, length, true);

            var startOffset = 0;
            if (BlockKey == Start.BlockKey)
            {
                if (seg < Start.Segment) return null;
                if (seg == Start.Segment) startOffset = Math.Clamp(Start.Offset, 0, length);
            }

            var endOffset = length;
            if (BlockKey == End.BlockKey)
            {
                if (seg > End.Segment) return null;
                if (seg == End.Segment) endOffset = Math.Clamp(End.Offset, 0, length);
            }

            if (startOffset >= endOffset) return null;
            return (startOffset, endOffset, startOffset == 0 && endOffset == length);
        }

        public bool IsBetweenEndpoints() =>
            IsWholeDocument || (Start.BlockKey < BlockKey && BlockKey < End.BlockKey);
    }

    private static RenderedBlock RenderBlock(MarkdownBlock block, ref SelectionSliceContext ctx, int listDepth)
    {
        switch (block)
        {
            case HeadingBlock heading:
            {
                var slice = ctx.NextSegmentSlice(heading.Content.Text.Length);
                if (slice is not var (s, e, isFull)) return RenderedBlock.Empty;
                var level = Math.Clamp(heading.Level, 1, 6);
                var innerHtml = RenderInlineHtml(heading.Content, s, e);
                var innerMd = RenderInlineMarkdown(heading.Content, s, e);
                var keepBlock = ctx.IsWholeDocument || !ctx.IsSingleTopBlock || s == 0;
                var html = keepBlock ? $"<h{level}>{innerHtml}</h{level}>" : innerHtml;
                var md = keepBlock ? $"{new string('#', level)} {innerMd}" : innerMd;
                return new RenderedBlock(html, md, IsBlock: keepBlock, HasContent: true);
            }

            case ParagraphBlock paragraph:
            {
                var slice = ctx.NextSegmentSlice(paragraph.Content.Text.Length);
                if (slice is not var (s, e, isFull)) return RenderedBlock.Empty;
                var innerHtml = RenderInlineHtml(paragraph.Content, s, e);
                var innerMd = RenderInlineMarkdown(paragraph.Content, s, e);
                var wrapParagraph = ctx.IsWholeDocument || !ctx.IsSingleTopBlock || isFull;
                var html = wrapParagraph ? $"<p>{innerHtml}</p>" : innerHtml;
                return new RenderedBlock(html, innerMd, IsBlock: wrapParagraph, HasContent: true);
            }

            case CodeBlock code:
            {
                var raw = code.Code ?? "";
                var slice = ctx.NextSegmentSlice(raw.Length);
                if (slice is not var (s, e, isFull)) return RenderedBlock.Empty;
                var text = raw[s..e];
                var isSingleLinePartial = !ctx.IsWholeDocument && ctx.IsSingleTopBlock && !isFull && !text.Contains('\n');
                if (isSingleLinePartial)
                {
                    var inlineHtml = $"<code style=\"{MonoFontStyle}\">{EncodeHtml(text)}</code>";
                    return new RenderedBlock(inlineHtml, text, IsBlock: false, HasContent: true);
                }

                var encoded = EncodeHtml(text);
                var html = $"<pre style=\"{PreStyle}\"><code>{encoded}</code></pre>";
                var md = isFull || !ctx.IsSingleTopBlock
                    ? WrapCodeFence(text, code.Language)
                    : text;
                return new RenderedBlock(html, md, IsBlock: true, HasContent: true);
            }

            case MathBlock math:
            {
                var raw = math.Latex ?? "";
                var slice = ctx.NextSegmentSlice(raw.Length);
                if (slice is not var (s, e, isFull)) return RenderedBlock.Empty;
                var text = raw[s..e];
                var html = $"<pre style=\"{PreStyle}\"><code>{EncodeHtml(text)}</code></pre>";
                var md = isFull || !ctx.IsSingleTopBlock ? $"$$\n{text}\n$$" : text;
                return new RenderedBlock(html, md, IsBlock: true, HasContent: true);
            }

            case QuoteBlock quote:
                return RenderQuote(quote.Children, alertTitle: null, ref ctx, listDepth);

            case AlertBlock alert:
                return RenderQuote(alert.Children, alertTitle: string.IsNullOrWhiteSpace(alert.Kind) ? null : alert.Kind, ref ctx, listDepth);

            case ListBlock list:
                return RenderList(list, ref ctx, listDepth);

            case TableBlock table:
                return RenderTable(table, ref ctx);

            case ThematicBreakBlock:
                return ctx.IsBetweenEndpoints()
                    ? new RenderedBlock("<hr>", "---", IsBlock: true, HasContent: true)
                    : RenderedBlock.Empty;

            case DefinitionListBlock defList:
                return RenderDefinitionList(defList, ref ctx, listDepth);

            case FootnotesBlock footnotes:
                return RenderFootnotes(footnotes, ref ctx, listDepth);

            case HtmlBlock htmlBlock:
            {
                var raw = htmlBlock.Html ?? "";
                var slice = ctx.NextSegmentSlice(raw.Length);
                if (slice is not var (s, e, _)) return RenderedBlock.Empty;
                var text = raw[s..e];
                return new RenderedBlock($"<p>{EncodePlainWithBreaks(NormalizeNewlines(text))}</p>", text, IsBlock: true, HasContent: true);
            }

            case HtmlBoxBlock htmlBox:
                return RenderChildrenContainer(htmlBox.Children, ref ctx, listDepth);

            case CustomContainerBlock container:
                return RenderChildrenContainer(container.Children, ref ctx, listDepth);

            case ComponentBlock component:
                if (!component.Children.IsDefaultOrEmpty)
                {
                    return RenderChildrenContainer(component.Children, ref ctx, listDepth);
                }
                if (!string.IsNullOrEmpty(component.Raw))
                {
                    var slice = ctx.NextSegmentSlice(component.Raw.Length);
                    if (slice is not var (s, e, _)) return RenderedBlock.Empty;
                    var text = component.Raw[s..e];
                    return new RenderedBlock($"<p>{EncodePlainWithBreaks(NormalizeNewlines(text))}</p>", text, IsBlock: true, HasContent: true);
                }
                return RenderedBlock.Empty;

            default:
                return RenderedBlock.Empty;
        }
    }

    private static RenderedBlock RenderChildrenContainer(ImmutableArray<MarkdownBlock> children, ref SelectionSliceContext ctx, int listDepth)
    {
        if (children.IsDefaultOrEmpty) return RenderedBlock.Empty;
        var html = new StringBuilder();
        List<string> mdParts = [with(capacity: children.Length)];
        var anyBlock = false;
        var count = 0;

        for (var i = 0; i < children.Length; i++)
        {
            var r = RenderBlock(children[i], ref ctx, listDepth);
            if (!r.HasContent) continue;
            count++;
            anyBlock |= r.IsBlock;
            html.Append(r.Html);
            if (!string.IsNullOrEmpty(r.Markdown)) mdParts.Add(r.Markdown);
        }

        if (count == 0) return RenderedBlock.Empty;
        return new RenderedBlock(html.ToString(), string.Join("\n\n", mdParts), IsBlock: anyBlock || count > 1, HasContent: true);
    }

    private static RenderedBlock RenderQuote(ImmutableArray<MarkdownBlock> children, string? alertTitle, ref SelectionSliceContext ctx, int listDepth)
    {
        if (children.IsDefaultOrEmpty) return RenderedBlock.Empty;
        List<(string Html, bool IsBlock)> htmlParts = [with(capacity: children.Length)];
        List<string> mdParts = [with(capacity: children.Length)];

        for (var i = 0; i < children.Length; i++)
        {
            var r = RenderBlock(children[i], ref ctx, listDepth);
            if (!r.HasContent) continue;
            htmlParts.Add((r.Html, r.IsBlock));
            if (!string.IsNullOrEmpty(r.Markdown)) mdParts.Add(r.Markdown);
        }

        if (htmlParts.Count == 0) return RenderedBlock.Empty;

        // Mid-sentence partial slice inside a single quote paragraph stays inline without wrapping in <blockquote>.
        if (!ctx.IsWholeDocument && ctx.IsSingleTopBlock && htmlParts.Count == 1 && !htmlParts[0].IsBlock)
        {
            return new RenderedBlock(htmlParts[0].Html, mdParts.Count > 0 ? mdParts[0] : "", IsBlock: false, HasContent: true);
        }

        var html = new StringBuilder("<blockquote>");
        if (!string.IsNullOrEmpty(alertTitle) && ctx.IsWholeDocument)
        {
            html.Append("<p><strong>").Append(EncodeHtml(alertTitle)).Append("</strong></p>");
        }
        foreach (var (partHtml, isBlock) in htmlParts)
        {
            if (isBlock) html.Append(partHtml);
            else html.Append("<p>").Append(partHtml).Append("</p>");
        }
        html.Append("</blockquote>");

        var joinedMd = string.Join("\n\n", mdParts);
        var quotedMd = PrefixQuoteLines(joinedMd);
        return new RenderedBlock(html.ToString(), quotedMd, IsBlock: true, HasContent: true);
    }

    private static RenderedBlock RenderList(ListBlock list, ref SelectionSliceContext ctx, int listDepth)
    {
        if (list.Items.IsDefaultOrEmpty) return RenderedBlock.Empty;

        var selectedItems = new List<(int Index, ListItemBlock Item, List<(RenderedBlock Block, bool WasParagraph, bool WasFullParagraph, int SliceStart)> Parts)>(list.Items.Length);

        for (var i = 0; i < list.Items.Length; i++)
        {
            var item = list.Items[i];
            List<(RenderedBlock, bool, bool, int)> parts = [with(capacity: item.Children.Length)];
            for (var c = 0; c < item.Children.Length; c++)
            {
                var child = item.Children[c];
                if (child is ParagraphBlock p)
                {
                    var slice = ctx.NextSegmentSlice(p.Content.Text.Length);
                    if (slice is not var (s, e, isFull)) continue;
                    var innerHtml = RenderInlineHtml(p.Content, s, e);
                    var innerMd = RenderInlineMarkdown(p.Content, s, e);
                    parts.Add((new RenderedBlock(innerHtml, innerMd, IsBlock: false, HasContent: true), true, isFull, s));
                }
                else
                {
                    var rendered = RenderBlock(child, ref ctx, listDepth + 1);
                    if (rendered.HasContent)
                    {
                        parts.Add((rendered, false, true, 0));
                    }
                }
            }

            if (parts.Count > 0)
            {
                selectedItems.Add((i, item, parts));
            }
        }

        if (selectedItems.Count == 0) return RenderedBlock.Empty;

        // If the user selected only a partial substring inside ONE list item (not from offset 0), keep it inline.
        if (!ctx.IsWholeDocument && ctx.IsSingleTopBlock && listDepth == 0
            && selectedItems.Count == 1 && selectedItems[0].Parts.Count == 1)
        {
            var single = selectedItems[0].Parts[0];
            if (single.WasParagraph && !single.WasFullParagraph && single.SliceStart > 0)
            {
                return new RenderedBlock(single.Block.Html, single.Block.Markdown, IsBlock: false, HasContent: true);
            }
        }

        var html = new StringBuilder();
        List<string> mdLines = [with(capacity: selectedItems.Count)];
        var startNum = list.StartNumber + selectedItems[0].Index;
        if (list.IsOrdered)
        {
            html.Append(startNum == 1 ? "<ol>" : $"<ol start=\"{startNum}\">");
        }
        else
        {
            html.Append("<ul>");
        }

        var indent = new string(' ', listDepth * 2);
        for (var idx = 0; idx < selectedItems.Count; idx++)
        {
            var (origIdx, item, parts) = selectedItems[idx];
            var itemNum = list.StartNumber + origIdx;
            var taskHtmlPrefix = item.Task switch
            {
                true => "☑ ",
                false => "☐ ",
                null => "",
            };
            var taskMdPrefix = item.Task switch
            {
                true => "[x] ",
                false => "[ ] ",
                null => "",
            };
            var mdMarker = list.IsOrdered ? $"{itemNum}. " : "- ";

            html.Append("<li>");
            var itemMd = new StringBuilder();
            var isTightSingleParagraph = !list.IsLoose && parts.Count == 1 && parts[0].WasParagraph;
            for (var p = 0; p < parts.Count; p++)
            {
                var (blockResult, wasParagraph, _, _) = parts[p];
                if (p == 0 && taskHtmlPrefix.Length > 0)
                {
                    if (isTightSingleParagraph || !list.IsLoose && wasParagraph)
                    {
                        html.Append(taskHtmlPrefix).Append(blockResult.Html);
                    }
                    else if (wasParagraph)
                    {
                        html.Append("<p>").Append(taskHtmlPrefix).Append(blockResult.Html).Append("</p>");
                    }
                    else
                    {
                        html.Append(taskHtmlPrefix).Append(blockResult.Html);
                    }
                }
                else if (wasParagraph)
                {
                    if (isTightSingleParagraph || (!list.IsLoose && p == 0))
                    {
                        html.Append(blockResult.Html);
                    }
                    else
                    {
                        html.Append("<p>").Append(blockResult.Html).Append("</p>");
                    }
                }
                else
                {
                    html.Append(blockResult.Html);
                }

                if (p == 0)
                {
                    itemMd.Append(indent).Append(mdMarker).Append(taskMdPrefix).Append(blockResult.Markdown);
                }
                else if (!string.IsNullOrEmpty(blockResult.Markdown))
                {
                    itemMd.Append('\n');
                    if (wasParagraph)
                    {
                        itemMd.Append(indent).Append("  ").Append(blockResult.Markdown);
                    }
                    else
                    {
                        itemMd.Append(blockResult.Markdown);
                    }
                }
            }
            html.Append("</li>");
            mdLines.Add(itemMd.ToString());
        }

        html.Append(list.IsOrdered ? "</ol>" : "</ul>");
        return new RenderedBlock(html.ToString(), string.Join("\n", mdLines), IsBlock: true, HasContent: true);
    }

    private static RenderedBlock RenderTable(TableBlock table, ref SelectionSliceContext ctx)
    {
        if (table.Rows.IsDefaultOrEmpty) return RenderedBlock.Empty;

        var selectedRows = new List<(bool IsHeader, List<(int Col, string Html, string Md)> Cells)>(table.Rows.Length);
        var minCol = int.MaxValue;
        var maxCol = -1;
        var totalSelectedCells = 0;
        (string Html, string Md)? singleCell = null;

        for (var r = 0; r < table.Rows.Length; r++)
        {
            var row = table.Rows[r];
            List<(int Col, string Html, string Md)> rowCells = [with(capacity: row.Cells.Length)];
            for (var c = 0; c < row.Cells.Length; c++)
            {
                var cell = row.Cells[c];
                var slice = ctx.NextSegmentSlice(cell.Text.Length);
                if (slice is not var (s, e, _)) continue;
                var cellHtml = RenderInlineHtml(cell, s, e);
                var cellMd = RenderInlineMarkdown(cell, s, e);
                rowCells.Add((c, cellHtml, cellMd));
                minCol = Math.Min(minCol, c);
                maxCol = Math.Max(maxCol, c);
                totalSelectedCells++;
                singleCell = (cellHtml, cellMd);
            }

            if (rowCells.Count > 0)
            {
                selectedRows.Add((row.IsHeader, rowCells));
            }
        }

        if (totalSelectedCells == 0) return RenderedBlock.Empty;

        // Selecting within a single table cell keeps inline text instead of a 1x1 table.
        if (!ctx.IsWholeDocument && ctx.IsSingleTopBlock && totalSelectedCells == 1 && singleCell is { } only)
        {
            return new RenderedBlock(only.Html, only.Md, IsBlock: false, HasContent: true);
        }

        var colCount = maxCol - minCol + 1;
        var html = new StringBuilder($"<table style=\"{TableStyle}\">");
        var md = new StringBuilder();

        var hasHeader = selectedRows.Count > 0 && selectedRows[0].IsHeader;
        var bodyStarted = false;

        for (var r = 0; r < selectedRows.Count; r++)
        {
            var (isHeader, cells) = selectedRows[r];
            var byCol = new Dictionary<int, (string Html, string Md)>(cells.Count);
            foreach (var cell in cells) byCol[cell.Col] = (cell.Html, cell.Md);

            if (isHeader && r == 0)
            {
                html.Append("<thead>");
            }
            else if (!bodyStarted)
            {
                html.Append("<tbody>");
                bodyStarted = true;
            }

            var tag = isHeader ? "th" : "td";
            html.Append("<tr>");
            md.Append('|');
            for (var col = minCol; col <= maxCol; col++)
            {
                var alignAttr = col < table.Columns.Length ? AlignmentStyleAttr(table.Columns[col]) : "";
                var (cellHtml, cellMd) = byCol.TryGetValue(col, out var found) ? found : ("", "");
                html.Append('<').Append(tag).Append(alignAttr).Append('>').Append(cellHtml).Append("</").Append(tag).Append('>');
                md.Append(' ').Append(cellMd.Replace("|", "\\|", StringComparison.Ordinal)).Append(" |");
            }
            html.Append("</tr>");
            md.Append('\n');

            if (isHeader && r == 0)
            {
                html.Append("</thead>");
                md.Append('|');
                for (var col = minCol; col <= maxCol; col++)
                {
                    var align = col < table.Columns.Length ? table.Columns[col] : TableAlignment.None;
                    md.Append(' ').Append(align switch
                    {
                        TableAlignment.Left => ":---",
                        TableAlignment.Center => ":---:",
                        TableAlignment.Right => "---:",
                        _ => "---",
                    }).Append(" |");
                }
                md.Append('\n');
            }
            else if (!hasHeader && r == 0 && colCount > 0)
            {
                // Keep GFM table valid even if selection started in tbody without thead.
                md.Append('|');
                for (var col = minCol; col <= maxCol; col++) md.Append(" --- |");
                md.Append('\n');
            }
        }

        if (bodyStarted) html.Append("</tbody>");
        html.Append("</table>");
        return new RenderedBlock(html.ToString(), md.ToString().TrimEnd('\n'), IsBlock: true, HasContent: true);
    }

    private static RenderedBlock RenderDefinitionList(DefinitionListBlock defList, ref SelectionSliceContext ctx, int listDepth)
    {
        if (defList.Items.IsDefaultOrEmpty) return RenderedBlock.Empty;
        var html = new StringBuilder("<dl>");
        var mdParts = new List<string>();
        var any = false;

        for (var i = 0; i < defList.Items.Length; i++)
        {
            var item = defList.Items[i];
            for (var t = 0; t < item.Terms.Length; t++)
            {
                var term = item.Terms[t];
                var slice = ctx.NextSegmentSlice(term.Text.Length);
                if (slice is not var (s, e, _)) continue;
                any = true;
                html.Append("<dt>").Append(RenderInlineHtml(term, s, e)).Append("</dt>");
                mdParts.Add(RenderInlineMarkdown(term, s, e));
            }
            for (var d = 0; d < item.Definitions.Length; d++)
            {
                var def = RenderBlock(item.Definitions[d], ref ctx, listDepth);
                if (!def.HasContent) continue;
                any = true;
                html.Append("<dd>").Append(def.Html).Append("</dd>");
                if (!string.IsNullOrEmpty(def.Markdown)) mdParts.Add(": " + def.Markdown);
            }
        }

        if (!any) return RenderedBlock.Empty;
        html.Append("</dl>");
        return new RenderedBlock(html.ToString(), string.Join("\n", mdParts), IsBlock: true, HasContent: true);
    }

    private static RenderedBlock RenderFootnotes(FootnotesBlock footnotes, ref SelectionSliceContext ctx, int listDepth)
    {
        if (footnotes.Footnotes.IsDefaultOrEmpty) return RenderedBlock.Empty;
        var html = new StringBuilder("<section><ol>");
        var mdParts = new List<string>();
        var any = false;

        for (var i = 0; i < footnotes.Footnotes.Length; i++)
        {
            var fn = footnotes.Footnotes[i];
            var inner = RenderChildrenContainer(fn.Children, ref ctx, listDepth);
            if (!inner.HasContent) continue;
            any = true;
            html.Append("<li>").Append(inner.Html).Append("</li>");
            mdParts.Add($"[^{fn.Label}]: {inner.Markdown}");
        }

        if (!any) return RenderedBlock.Empty;
        html.Append("</ol></section>");
        return new RenderedBlock(html.ToString(), string.Join("\n", mdParts), IsBlock: true, HasContent: true);
    }

    internal static string RenderInlineHtml(InlineContent content, int sliceStart, int sliceEnd)
    {
        var text = content.Text;
        sliceStart = Math.Clamp(sliceStart, 0, text.Length);
        sliceEnd = Math.Clamp(sliceEnd, sliceStart, text.Length);
        if (sliceStart >= sliceEnd) return "";

        var objects = BuildObjectLookup(content.Objects, sliceStart, sliceEnd);
        var sb = new StringBuilder(sliceEnd - sliceStart + 32);
        var cursor = sliceStart;

        if (!content.Spans.IsDefaultOrEmpty)
        {
            for (var i = 0; i < content.Spans.Length; i++)
            {
                var span = content.Spans[i];
                if (span.End <= sliceStart) continue;
                if (span.Start >= sliceEnd) break;

                var segStart = Math.Max(span.Start, sliceStart);
                var segEnd = Math.Min(span.End, sliceEnd);
                if (segStart > cursor)
                {
                    AppendPlainInlineHtml(sb, text, cursor, segStart, objects);
                }

                AppendStyledInlineHtml(sb, content, span, segStart, segEnd, objects);
                cursor = segEnd;
            }
        }

        if (cursor < sliceEnd)
        {
            AppendPlainInlineHtml(sb, text, cursor, sliceEnd, objects);
        }

        return sb.ToString();
    }

    internal static string RenderInlineMarkdown(InlineContent content, int sliceStart, int sliceEnd)
    {
        var text = content.Text;
        sliceStart = Math.Clamp(sliceStart, 0, text.Length);
        sliceEnd = Math.Clamp(sliceEnd, sliceStart, text.Length);
        if (sliceStart >= sliceEnd) return "";

        var objects = BuildObjectLookup(content.Objects, sliceStart, sliceEnd);
        var sb = new StringBuilder(sliceEnd - sliceStart + 16);
        var cursor = sliceStart;

        if (!content.Spans.IsDefaultOrEmpty)
        {
            for (var i = 0; i < content.Spans.Length; i++)
            {
                var span = content.Spans[i];
                if (span.End <= sliceStart) continue;
                if (span.Start >= sliceEnd) break;

                var segStart = Math.Max(span.Start, sliceStart);
                var segEnd = Math.Min(span.End, sliceEnd);
                if (segStart > cursor)
                {
                    AppendPlainInlineMarkdown(sb, text, cursor, segStart, objects);
                }

                AppendStyledInlineMarkdown(sb, content, span, segStart, segEnd, objects);
                cursor = segEnd;
            }
        }

        if (cursor < sliceEnd)
        {
            AppendPlainInlineMarkdown(sb, text, cursor, sliceEnd, objects);
        }

        return sb.ToString();
    }

    private static Dictionary<int, InlineObject>? BuildObjectLookup(ImmutableArray<InlineObject> objects, int sliceStart, int sliceEnd)
    {
        if (objects.IsDefaultOrEmpty) return null;
        Dictionary<int, InlineObject>? map = null;
        for (var i = 0; i < objects.Length; i++)
        {
            var obj = objects[i];
            if (obj.Offset >= sliceStart && obj.Offset < sliceEnd)
            {
                map ??= new Dictionary<int, InlineObject>(4);
                map[obj.Offset] = obj;
            }
        }
        return map;
    }

    private static void AppendStyledInlineHtml(
        StringBuilder sb,
        InlineContent content,
        InlineSpan span,
        int start,
        int end,
        Dictionary<int, InlineObject>? objects)
    {
        var style = span.Style;
        string? safeHref = null;
        if (style.HasFlag(InlineStyle.Link)
            && !content.Links.IsDefaultOrEmpty
            && span.LinkIndex >= 0
            && span.LinkIndex < content.Links.Length)
        {
            safeHref = SanitizeHref(content.Links[span.LinkIndex].Url);
        }

        var hasBold = style.HasFlag(InlineStyle.Bold);
        var hasItalic = style.HasFlag(InlineStyle.Italic);
        var hasStrike = style.HasFlag(InlineStyle.Strikethrough);
        var hasUnderline = style.HasFlag(InlineStyle.Underline);
        var hasMark = style.HasFlag(InlineStyle.Mark);
        var hasSup = style.HasFlag(InlineStyle.Superscript) || style.HasFlag(InlineStyle.FootnoteReference);
        var hasSub = style.HasFlag(InlineStyle.Subscript);
        var hasKbd = style.HasFlag(InlineStyle.Keyboard);
        var hasCode = style.HasFlag(InlineStyle.Code);

        if (safeHref is not null) sb.Append("<a href=\"").Append(EncodeHtml(safeHref)).Append("\">");
        if (hasBold) sb.Append("<strong>");
        if (hasItalic) sb.Append("<em>");
        if (hasStrike) sb.Append("<del>");
        if (hasUnderline) sb.Append("<u>");
        if (hasMark) sb.Append("<mark>");
        if (hasSup) sb.Append("<sup>");
        if (hasSub) sb.Append("<sub>");
        if (hasKbd) sb.Append("<kbd>");
        if (hasCode) sb.Append($"<code style=\"{MonoFontStyle}\">");

        AppendPlainInlineHtml(sb, content.Text, start, end, objects);

        if (hasCode) sb.Append("</code>");
        if (hasKbd) sb.Append("</kbd>");
        if (hasSub) sb.Append("</sub>");
        if (hasSup) sb.Append("</sup>");
        if (hasMark) sb.Append("</mark>");
        if (hasUnderline) sb.Append("</u>");
        if (hasStrike) sb.Append("</del>");
        if (hasItalic) sb.Append("</em>");
        if (hasBold) sb.Append("</strong>");
        if (safeHref is not null) sb.Append("</a>");
    }

    private static void AppendStyledInlineMarkdown(
        StringBuilder sb,
        InlineContent content,
        InlineSpan span,
        int start,
        int end,
        Dictionary<int, InlineObject>? objects)
    {
        var inner = new StringBuilder(end - start);
        AppendPlainInlineMarkdown(inner, content.Text, start, end, objects);
        var body = inner.ToString();
        if (body.Length == 0) return;

        var style = span.Style;
        if (style.HasFlag(InlineStyle.Code))
        {
            body = WrapInlineCode(body);
        }
        if (style.HasFlag(InlineStyle.Strikethrough))
        {
            body = $"~~{body}~~";
        }
        if (style.HasFlag(InlineStyle.Italic))
        {
            body = $"*{body}*";
        }
        if (style.HasFlag(InlineStyle.Bold))
        {
            body = $"**{body}**";
        }

        if (style.HasFlag(InlineStyle.Link)
            && !content.Links.IsDefaultOrEmpty
            && span.LinkIndex >= 0
            && span.LinkIndex < content.Links.Length)
        {
            var link = content.Links[span.LinkIndex];
            if (!string.IsNullOrWhiteSpace(link.Url))
            {
                body = link.IsAutoLink && string.Equals(body, link.Url, StringComparison.OrdinalIgnoreCase)
                    ? link.Url
                    : $"[{body}]({link.Url})";
            }
        }

        sb.Append(body);
    }

    private static void AppendPlainInlineHtml(
        StringBuilder sb,
        string text,
        int start,
        int end,
        Dictionary<int, InlineObject>? objects)
    {
        for (var i = start; i < end; i++)
        {
            var ch = text[i];
            if (ch == InlineObject.Placeholder && objects is not null && objects.TryGetValue(i, out var obj))
            {
                AppendInlineObjectHtml(sb, obj);
                continue;
            }
            if (ch == '\r') continue;
            if (ch == '\n')
            {
                sb.Append("<br>");
                continue;
            }
            AppendEncodedChar(sb, ch);
        }
    }

    private static void AppendPlainInlineMarkdown(
        StringBuilder sb,
        string text,
        int start,
        int end,
        Dictionary<int, InlineObject>? objects)
    {
        for (var i = start; i < end; i++)
        {
            var ch = text[i];
            if (ch == InlineObject.Placeholder && objects is not null && objects.TryGetValue(i, out var obj))
            {
                AppendInlineObjectMarkdown(sb, obj);
                continue;
            }
            if (ch == '\r') continue;
            sb.Append(ch);
        }
    }

    private static void AppendInlineObjectHtml(StringBuilder sb, InlineObject obj)
    {
        switch (obj.Kind)
        {
            case InlineObjectKind.Math:
                sb.Append($"<code style=\"{MonoFontStyle}\">").Append(EncodeHtml(obj.Value ?? "")).Append("</code>");
                break;
            case InlineObjectKind.TaskCheckbox:
                sb.Append(obj.Flag ? "☑ " : "☐ ");
                break;
            case InlineObjectKind.Image:
            {
                var label = !string.IsNullOrWhiteSpace(obj.Alt) ? obj.Alt : (obj.Title ?? obj.Value ?? "");
                if (SanitizeHref(obj.Value) is { } href && !string.IsNullOrWhiteSpace(label))
                {
                    sb.Append("<a href=\"").Append(EncodeHtml(href)).Append("\">").Append(EncodeHtml(label)).Append("</a>");
                }
                else
                {
                    sb.Append(EncodeHtml(label));
                }
                break;
            }
            case InlineObjectKind.Component:
                sb.Append(EncodeHtml(!string.IsNullOrEmpty(obj.Alt) ? obj.Alt : (obj.Value ?? "")));
                break;
        }
    }

    private static void AppendInlineObjectMarkdown(StringBuilder sb, InlineObject obj)
    {
        switch (obj.Kind)
        {
            case InlineObjectKind.Math:
                sb.Append('$').Append(obj.Value ?? "").Append('$');
                break;
            case InlineObjectKind.TaskCheckbox:
                sb.Append(obj.Flag ? "[x] " : "[ ] ");
                break;
            case InlineObjectKind.Image:
                sb.Append("![").Append(obj.Alt ?? "").Append("](").Append(obj.Value ?? "").Append(')');
                break;
            case InlineObjectKind.Component:
                sb.Append(!string.IsNullOrEmpty(obj.Alt) ? obj.Alt : (obj.Value ?? ""));
                break;
        }
    }

    /// <summary>Allows safe clickable web/email links in clipboard HTML; rejects script/data/local schemes.</summary>
    internal static string? SanitizeHref(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        var trimmed = url.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme is not ("http" or "https" or "mailto")) return null;
        if (uri.Scheme != "mailto" && string.IsNullOrEmpty(uri.Host)) return null;
        return trimmed;
    }

    private static string AlignmentStyleAttr(TableAlignment alignment) => alignment switch
    {
        TableAlignment.Left => " style=\"text-align: left;\"",
        TableAlignment.Center => " style=\"text-align: center;\"",
        TableAlignment.Right => " style=\"text-align: right;\"",
        _ => "",
    };

    private static string WrapCodeFence(string code, string? language)
    {
        var longestRun = 0;
        var run = 0;
        for (var i = 0; i < code.Length; i++)
        {
            run = code[i] == '`' ? run + 1 : 0;
            if (run > longestRun) longestRun = run;
        }
        var fence = new string('`', Math.Max(3, longestRun + 1));
        var trimmed = code.TrimEnd('\n');
        var lang = string.IsNullOrWhiteSpace(language) ? "" : language.Trim();
        return $"{fence}{lang}\n{trimmed}\n{fence}";
    }

    private static string WrapInlineCode(string body)
    {
        var longestRun = 0;
        var run = 0;
        for (var i = 0; i < body.Length; i++)
        {
            run = body[i] == '`' ? run + 1 : 0;
            if (run > longestRun) longestRun = run;
        }
        var ticks = new string('`', longestRun + 1);
        var needsPad = body.Length > 0 && (body[0] == '`' || body[^1] == '`');
        return needsPad ? $"{ticks} {body} {ticks}" : $"{ticks}{body}{ticks}";
    }

    private static string PrefixQuoteLines(string markdown)
    {
        var normalized = NormalizeNewlines(markdown);
        var lines = normalized.Split('\n');
        var sb = new StringBuilder(normalized.Length + lines.Length * 2);
        for (var i = 0; i < lines.Length; i++)
        {
            if (i > 0) sb.Append('\n');
            sb.Append(lines[i].Length == 0 ? ">" : "> " + lines[i]);
        }
        return sb.ToString();
    }

    private static string NormalizeNewlines(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    private static string EncodePlainWithBreaks(string text)
    {
        var sb = new StringBuilder(text.Length + 16);
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch == '\n') sb.Append("<br>");
            else AppendEncodedChar(sb, ch);
        }
        return sb.ToString();
    }

    private static string EncodeHtml(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        return WebUtility.HtmlEncode(text);
    }

    private static void AppendEncodedChar(StringBuilder sb, char ch)
    {
        switch (ch)
        {
            case '&': sb.Append("&amp;"); break;
            case '<': sb.Append("&lt;"); break;
            case '>': sb.Append("&gt;"); break;
            case '"': sb.Append("&quot;"); break;
            default: sb.Append(ch); break;
        }
    }
}
