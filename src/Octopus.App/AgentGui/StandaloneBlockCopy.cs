using System.Collections.Immutable;
using System.Text;
using Octopus.App.Common;
using StreamMark.Avalonia.Selection;
using StreamMark.Core.Model;

namespace Octopus.App.AgentGui;

/// <summary>Kind of standalone box inside a graphical conversation timeline (#218).</summary>
public enum StandaloneBlockKind : byte
{
    Code,
    Quote,
    Table,
    ToolOutput,
}

/// <summary>
/// Extracted clipboard payload for a standalone box (code block, blockquote, table, or tool output) (#218).
/// </summary>
public sealed record StandaloneBlockCopyResult(
    StandaloneBlockKind Kind,
    string PlainText,
    string? HtmlFragment = null,
    string? LanguageLabel = null,
    bool IsPartial = false)
{
    public bool HasContent => !string.IsNullOrEmpty(PlainText);

    public RichTextPayload ToRichTextPayload() =>
        new(PlainText, HtmlFragment ?? "", IsBlockHtml: !string.IsNullOrEmpty(HtmlFragment), ReadableText: PlainText);
}

/// <summary>
/// Pure, NativeAOT-safe extraction helpers for one-click copying of standalone boxes inside graphical conversations (#218):
/// <list type="bullet">
/// <item><description>Code blocks: raw source code without Markdown fences, language tags, or line numbers (preserving indentation and newlines).</description></item>
/// <item><description>Blockquotes / GitHub alerts: inner text without leading <c>&gt;</c> quote markers (plus clean inner semantic HTML).</description></item>
/// <item><description>Tables: spreadsheet-ready tab-separated values (TSV) alongside clean semantic <c>&lt;table&gt;</c> HTML consistent with #206.</description></item>
/// </list>
/// </summary>
public static class StandaloneBlockCopy
{
    /// <summary>Extracts a standalone copy payload for a supported StreamMark <see cref="MarkdownBlock"/>.</summary>
    public static StandaloneBlockCopyResult? ExtractMarkdownBlock(MarkdownBlock? block) => block switch
    {
        CodeBlock code => ExtractCodeBlock(code),
        QuoteBlock quote => ExtractQuoteBlock(quote),
        AlertBlock alert => ExtractAlertBlock(alert),
        TableBlock table => ExtractTableBlock(table),
        _ => null,
    };

    /// <summary>
    /// Extracts raw code from a fenced/indented <see cref="CodeBlock"/> without <c>```</c> fences,
    /// language tags, or line numbers, preserving original indentation and newlines.
    /// </summary>
    public static StandaloneBlockCopyResult ExtractCodeBlock(CodeBlock code)
    {
        ArgumentNullException.ThrowIfNull(code);
        var raw = code.Code ?? "";
        return new StandaloneBlockCopyResult(
            StandaloneBlockKind.Code,
            PlainText: raw,
            HtmlFragment: null,
            LanguageLabel: ExtractCodeLanguageLabel(code),
            IsPartial: false);
    }

    /// <summary>Returns the displayable language name for a <see cref="CodeBlock"/> (or null if unspecified).</summary>
    public static string? ExtractCodeLanguageLabel(CodeBlock code)
    {
        if (!string.IsNullOrWhiteSpace(code.Language))
        {
            return code.Language.Trim();
        }
        if (string.IsNullOrWhiteSpace(code.Info)) return null;
        var span = code.Info.AsSpan().Trim();
        var sep = span.IndexOfAny(' ', '\t');
        var token = sep >= 0 ? span[..sep] : span;
        return token.IsEmpty ? null : token.ToString();
    }

    /// <summary>
    /// Extracts the inner text of a <see cref="QuoteBlock"/> without any <c>&gt;</c> quote prefixes,
    /// alongside clean semantic inner HTML.
    /// </summary>
    public static StandaloneBlockCopyResult ExtractQuoteBlock(QuoteBlock quote)
    {
        ArgumentNullException.ThrowIfNull(quote);
        return ExtractQuoteChildren(quote.Children, alertTitle: null);
    }

    /// <summary>
    /// Extracts the inner text of a GitHub <see cref="AlertBlock"/> without <c>&gt;</c> prefixes,
    /// alongside clean semantic inner HTML.
    /// </summary>
    public static StandaloneBlockCopyResult ExtractAlertBlock(AlertBlock alert)
    {
        ArgumentNullException.ThrowIfNull(alert);
        return ExtractQuoteChildren(alert.Children, alertTitle: string.IsNullOrWhiteSpace(alert.Kind) ? null : alert.Kind);
    }

    private static StandaloneBlockCopyResult ExtractQuoteChildren(ImmutableArray<MarkdownBlock> children, string? alertTitle)
    {
        var plainParts = new List<string>(Math.Max(1, children.IsDefault ? 0 : children.Length));
        if (!string.IsNullOrWhiteSpace(alertTitle))
        {
            plainParts.Add(alertTitle.Trim());
        }
        if (!children.IsDefaultOrEmpty)
        {
            for (var i = 0; i < children.Length; i++)
            {
                var text = ExtractPlainBlockText(children[i], listDepth: 0);
                if (!string.IsNullOrEmpty(text))
                {
                    plainParts.Add(text);
                }
            }
        }

        var plain = string.Join("\n\n", plainParts);
        var innerHtml = children.IsDefaultOrEmpty ? "" : MarkdownRichHtml.BlocksToHtml(children);
        if (!string.IsNullOrWhiteSpace(alertTitle) && !string.IsNullOrEmpty(innerHtml))
        {
            innerHtml = $"<p><strong>{System.Net.WebUtility.HtmlEncode(alertTitle.Trim())}</strong></p>{innerHtml}";
        }
        return new StandaloneBlockCopyResult(
            StandaloneBlockKind.Quote,
            PlainText: plain,
            HtmlFragment: string.IsNullOrEmpty(innerHtml) ? null : innerHtml,
            LanguageLabel: null,
            IsPartial: false);
    }

    /// <summary>
    /// Extracts a <see cref="TableBlock"/> as spreadsheet-friendly tab-separated values (TSV) in
    /// <see cref="StandaloneBlockCopyResult.PlainText"/> alongside a clean semantic <c>&lt;table&gt;</c>
    /// HTML fragment consistent with <see cref="MarkdownRichHtml"/> (#206).
    /// </summary>
    public static StandaloneBlockCopyResult ExtractTableBlock(TableBlock table)
    {
        ArgumentNullException.ThrowIfNull(table);
        var tsv = FormatTableAsTsv(table);
        var html = MarkdownRichHtml.BlocksToHtml([table]);
        return new StandaloneBlockCopyResult(
            StandaloneBlockKind.Table,
            PlainText: tsv,
            HtmlFragment: string.IsNullOrEmpty(html) ? null : html,
            LanguageLabel: null,
            IsPartial: false);
    }

    /// <summary>Formats a <see cref="TableBlock"/> as tab-separated rows (TSV) for Excel, Sheets, and Numbers.</summary>
    public static string FormatTableAsTsv(TableBlock table)
    {
        if (table.Rows.IsDefaultOrEmpty) return "";

        var colCount = table.Columns.IsDefault ? 0 : table.Columns.Length;
        for (var r = 0; r < table.Rows.Length; r++)
        {
            var len = table.Rows[r].Cells.IsDefault ? 0 : table.Rows[r].Cells.Length;
            if (len > colCount) colCount = len;
        }
        if (colCount == 0) return "";

        var sb = new StringBuilder(table.Rows.Length * colCount * 12);
        for (var r = 0; r < table.Rows.Length; r++)
        {
            if (r > 0) sb.Append('\n');
            var row = table.Rows[r];
            var cellCount = row.Cells.IsDefault ? 0 : row.Cells.Length;
            for (var c = 0; c < colCount; c++)
            {
                if (c > 0) sb.Append('\t');
                if (c < cellCount)
                {
                    var cellText = BlockText.PlainText(row.Cells[c]);
                    AppendSanitizedTsvCell(sb, cellText);
                }
            }
        }
        return sb.ToString();
    }

    private static void AppendSanitizedTsvCell(StringBuilder sb, string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n') i++;
                sb.Append(' ');
            }
            else if (ch is '\n' or '\t')
            {
                sb.Append(' ');
            }
            else
            {
                sb.Append(ch);
            }
        }
    }

    private static string ExtractPlainBlockText(MarkdownBlock block, int listDepth)
    {
        switch (block)
        {
            case ParagraphBlock paragraph:
                return BlockText.PlainText(paragraph.Content);
            case HeadingBlock heading:
                return BlockText.PlainText(heading.Content);
            case CodeBlock code:
                return code.Code ?? "";
            case MathBlock math:
                return math.Latex ?? "";
            case QuoteBlock nestedQuote:
                return ExtractQuoteBlock(nestedQuote).PlainText;
            case AlertBlock nestedAlert:
                return ExtractAlertBlock(nestedAlert).PlainText;
            case TableBlock table:
                return FormatTableAsTsv(table);
            case ThematicBreakBlock:
                return "---";
            case ListBlock list:
                return ExtractPlainListText(list, listDepth);
            case DefinitionListBlock defList:
                return ExtractPlainDefinitionListText(defList, listDepth);
            case HtmlBlock htmlBlock:
                return htmlBlock.Html ?? "";
            case HtmlBoxBlock htmlBox:
                return ExtractPlainChildren(htmlBox.Children, listDepth);
            case CustomContainerBlock container:
                return ExtractPlainChildren(container.Children, listDepth);
            case ComponentBlock component:
                return !component.Children.IsDefaultOrEmpty
                    ? ExtractPlainChildren(component.Children, listDepth)
                    : component.Raw ?? "";
            case FootnotesBlock footnotes:
                if (footnotes.Footnotes.IsDefaultOrEmpty) return "";
                List<string> fnParts = [with(capacity: footnotes.Footnotes.Length)];
                for (var i = 0; i < footnotes.Footnotes.Length; i++)
                {
                    var fn = footnotes.Footnotes[i];
                    var body = ExtractPlainChildren(fn.Children, listDepth);
                    if (!string.IsNullOrEmpty(body))
                    {
                        fnParts.Add($"[{fn.Label}]: {body}");
                    }
                }
                return string.Join("\n", fnParts);
            default:
                return "";
        }
    }

    private static string ExtractPlainChildren(ImmutableArray<MarkdownBlock> children, int listDepth)
    {
        if (children.IsDefaultOrEmpty) return "";
        List<string> parts = [with(capacity: children.Length)];
        for (var i = 0; i < children.Length; i++)
        {
            var text = ExtractPlainBlockText(children[i], listDepth);
            if (!string.IsNullOrEmpty(text)) parts.Add(text);
        }
        return string.Join("\n\n", parts);
    }

    private static string ExtractPlainListText(ListBlock list, int listDepth)
    {
        if (list.Items.IsDefaultOrEmpty) return "";
        List<string> lines = [with(capacity: list.Items.Length)];
        var indent = new string(' ', listDepth * 2);
        for (var i = 0; i < list.Items.Length; i++)
        {
            var item = list.Items[i];
            var marker = list.IsOrdered ? $"{list.StartNumber + i}. " : "- ";
            var taskPrefix = item.Task switch
            {
                true => "[x] ",
                false => "[ ] ",
                null => "",
            };
            var sb = new StringBuilder();
            var wroteFirst = false;
            if (!item.Children.IsDefaultOrEmpty)
            {
                for (var c = 0; c < item.Children.Length; c++)
                {
                    var child = item.Children[c];
                    var childText = ExtractPlainBlockText(child, child is ListBlock ? listDepth + 1 : listDepth);
                    if (string.IsNullOrEmpty(childText)) continue;
                    if (!wroteFirst)
                    {
                        sb.Append(indent).Append(marker).Append(taskPrefix).Append(childText);
                        wroteFirst = true;
                    }
                    else
                    {
                        sb.Append('\n');
                        if (child is not ListBlock) sb.Append(indent).Append("  ");
                        sb.Append(childText);
                    }
                }
            }
            if (sb.Length > 0) lines.Add(sb.ToString());
        }
        return string.Join("\n", lines);
    }

    private static string ExtractPlainDefinitionListText(DefinitionListBlock defList, int listDepth)
    {
        if (defList.Items.IsDefaultOrEmpty) return "";
        var parts = new List<string>();
        for (var i = 0; i < defList.Items.Length; i++)
        {
            var item = defList.Items[i];
            if (!item.Terms.IsDefaultOrEmpty)
            {
                for (var t = 0; t < item.Terms.Length; t++)
                {
                    var term = BlockText.PlainText(item.Terms[t]);
                    if (!string.IsNullOrEmpty(term)) parts.Add(term);
                }
            }
            if (!item.Definitions.IsDefaultOrEmpty)
            {
                for (var d = 0; d < item.Definitions.Length; d++)
                {
                    var def = ExtractPlainBlockText(item.Definitions[d], listDepth);
                    if (!string.IsNullOrEmpty(def)) parts.Add(def);
                }
            }
        }
        return string.Join("\n", parts);
    }
}
