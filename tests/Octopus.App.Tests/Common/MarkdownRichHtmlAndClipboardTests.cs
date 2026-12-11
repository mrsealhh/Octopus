using System.Text;
using System.Text.RegularExpressions;
using Avalonia.Input;
using Octopus.App.Common;
using StreamMark.Avalonia.Selection;
using StreamMark.Core.Model;
using StreamMark.Core.Parsing;
using Xunit;

namespace Octopus.App.Tests.Common;

/// <summary>
/// Unit tests for Markdown/selection-to-semantic-HTML conversion and cross-platform dual-format clipboard encoding (#206).
/// </summary>
public sealed class MarkdownRichHtmlAndClipboardTests
{
    [Fact]
    public void Markdown_to_html_preserves_all_semantic_structures_without_theme_colors()
    {
        const string markdown = """
            # Title **Bold**

            ## Subtitle

            Paragraph with **bold**, *italic*, ***both***, ~~strike~~, `inline <code&>`, and [Octopus](https://example.com/docs).

            > Quoted line
            >
            > > Nested quote

            - Bullet one
              - Nested bullet
            - [x] Done task
            - [ ] Todo task

            3. Third item
            4. Fourth item

            ```csharp
            if (a < b && c > 0) { Console.WriteLine("hi"); }
            ```

            | Name | Score | Status |
            | :--- | :---: | ---: |
            | **Alpha** | `42` | OK |
            | Beta | 100 | Done |

            ---
            """;

        var html = MarkdownRichHtml.MarkdownToHtml(markdown);

        Assert.Contains("<h1>Title <strong>Bold</strong></h1>", html);
        Assert.Contains("<h2>Subtitle</h2>", html);
        Assert.Contains("<strong>bold</strong>", html);
        Assert.Contains("<em>italic</em>", html);
        Assert.Contains("<del>strike</del>", html);
        Assert.Contains(">inline &lt;code&amp;&gt;</code>", html);
        Assert.Contains("<a href=\"https://example.com/docs\">Octopus</a>", html);
        Assert.Contains("<blockquote>", html);
        Assert.Contains("Quoted line", html);
        Assert.Contains("Nested quote", html);
        Assert.Contains("<ul><li>Bullet one", html);
        Assert.Contains("<ul><li>Nested bullet</li></ul>", html);
        Assert.Contains("<li>☑ Done task</li>", html);
        Assert.Contains("<li>☐ Todo task</li>", html);
        Assert.Contains("<ol start=\"3\"><li>Third item</li><li>Fourth item</li></ol>", html);
        Assert.Contains("<pre ", html);
        Assert.Contains("<code>if (a &lt; b &amp;&amp; c &gt; 0) { Console.WriteLine(&quot;hi&quot;); }</code></pre>", html);
        Assert.Contains("<table ", html);
        Assert.Contains("<thead><tr><th style=\"text-align: left;\">Name</th><th style=\"text-align: center;\">Score</th><th style=\"text-align: right;\">Status</th></tr></thead>", html);
        Assert.Contains("<tbody><tr><td style=\"text-align: left;\"><strong>Alpha</strong></td>", html);
        Assert.Contains("<hr>", html);

        // Must never emit Octopus theme foreground or background colors so pasting into light docs never creates dark boxes.
        Assert.DoesNotMatch(new Regex(@"(^|[;\s""])(color|background|background-color)\s*:", RegexOptions.IgnoreCase), html);
    }

    [Fact]
    public void Unsafe_links_and_raw_html_blocks_are_sanitized()
    {
        const string markdown = """
            Click [bad](javascript:alert(1)) or [data](data:text/html,hi) or [good](https://ok.test/a).

            <script>alert('xss')</script>
            """;

        var html = MarkdownRichHtml.MarkdownToHtml(markdown);

        Assert.DoesNotContain("javascript:", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("data:text/html", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<script>", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Click bad or data or <a href=\"https://ok.test/a\">good</a>.", html);
    }

    [Fact]
    public void Plain_text_to_html_handles_paragraphs_line_breaks_and_inline_mode()
    {
        var full = MarkdownRichHtml.PlainTextToHtml("Line 1\nLine 2\n\nPara <2> & \"more\"");
        Assert.Equal("<p>Line 1<br>Line 2</p><p>Para &lt;2&gt; &amp; &quot;more&quot;</p>", full);

        var inline = MarkdownRichHtml.PlainTextToHtml("selected <word>", inlineIfSingleParagraph: true);
        Assert.Equal("selected &lt;word&gt;", inline);
        Assert.DoesNotContain("<p>", inline);

        var multiParaEvenIfInlineRequested = MarkdownRichHtml.PlainTextToHtml("First\n\nSecond", inlineIfSingleParagraph: true);
        Assert.Equal("<p>First</p><p>Second</p>", multiParaEvenIfInlineRequested);
    }

    [Fact]
    public void Partial_inline_selection_extracts_only_selected_slice_with_balanced_tags()
    {
        const string md = "Hello **bold world** and [a link](https://example.com) end.";
        var blocks = MarkdownParser.Parse(md, MarkdownProfile.Default);
        var para = Assert.IsType<ParagraphBlock>(blocks[0]);
        // Rendered text: "Hello bold world and a link end."
        var startOffset = para.Content.Text.IndexOf("ld wo", StringComparison.Ordinal);
        var endOffset = para.Content.Text.IndexOf("nk end", StringComparison.Ordinal);
        Assert.True(startOffset > 0 && endOffset > startOffset);

        var payload = MarkdownRichHtml.ExtractSelection(
            blocks,
            new TextPoint(0, para.Key, 0, startOffset),
            new TextPoint(0, para.Key, 0, endOffset));

        Assert.Equal("<strong>ld world</strong> and <a href=\"https://example.com\">a li</a>", payload.HtmlFragment);
        Assert.Equal("**ld world** and [a li](https://example.com)", payload.PlainText);
        Assert.False(payload.IsBlockHtml);
        Assert.DoesNotContain("Hello", payload.HtmlFragment);
        Assert.DoesNotContain("end.", payload.HtmlFragment);
    }

    [Fact]
    public void Partial_code_block_selection_keeps_inline_code_for_single_line_and_fenced_for_whole_block()
    {
        const string md = "```bash\ndotnet build\ndotnet test\n```";
        var blocks = MarkdownParser.Parse(md, MarkdownProfile.Default);
        var code = Assert.IsType<CodeBlock>(blocks[0]);

        // Selecting a single line inside the code block yields raw command text (ready for terminal paste) and inline <code>.
        var singleLine = MarkdownRichHtml.ExtractSelection(
            blocks,
            new TextPoint(0, code.Key, 0, 0),
            new TextPoint(0, code.Key, 0, "dotnet build".Length));
        Assert.Equal("dotnet build", singleLine.PlainText);
        Assert.Contains("<code ", singleLine.HtmlFragment);
        Assert.DoesNotContain("<pre", singleLine.HtmlFragment);

        // Selecting the whole code block preserves <pre><code> and fenced Markdown.
        var whole = MarkdownRichHtml.ExtractSelection(
            blocks,
            new TextPoint(0, code.Key, 0, 0),
            new TextPoint(0, code.Key, 0, code.Code.Length));
        Assert.Contains("<pre ", whole.HtmlFragment);
        Assert.Contains("dotnet build\ndotnet test", whole.HtmlFragment);
        Assert.StartsWith("```bash\n", whole.PlainText);
        Assert.EndsWith("\n```", whole.PlainText);
    }

    [Fact]
    public void Partial_list_selection_emits_only_selected_items_with_correct_start_number()
    {
        const string md = "1. First\n2. Second\n3. Third\n4. Fourth";
        var blocks = MarkdownParser.Parse(md, MarkdownProfile.Default);
        var list = Assert.IsType<ListBlock>(blocks[0]);
        var segs = BlockText.Segments(list);

        // Select items 2 and 3 (segment indices 1 and 2).
        var payload = MarkdownRichHtml.ExtractSelection(
            blocks,
            new TextPoint(0, list.Key, 1, 0),
            new TextPoint(0, list.Key, 2, segs[2].Length));

        Assert.Equal("<ol start=\"2\"><li>Second</li><li>Third</li></ol>", payload.HtmlFragment);
        Assert.Equal("2. Second\n3. Third", payload.PlainText);
        Assert.DoesNotContain("First", payload.HtmlFragment);
        Assert.DoesNotContain("Fourth", payload.HtmlFragment);
    }

    [Fact]
    public void Partial_table_selection_handles_single_cell_and_subtable_cleanly()
    {
        const string md = """
            | A | B | C |
            | --- | --- | --- |
            | r1a | **r1b** | r1c |
            | r2a | r2b | r2c |
            """;
        var blocks = MarkdownParser.Parse(md, MarkdownProfile.Default);
        var table = Assert.IsType<TableBlock>(blocks[0]);
        var segs = BlockText.Segments(table);

        // Single cell (r1b -> seg index 4): stays inline, no <table>.
        var oneCell = MarkdownRichHtml.ExtractSelection(
            blocks,
            new TextPoint(0, table.Key, 4, 0),
            new TextPoint(0, table.Key, 4, segs[4].Length));
        Assert.Equal("<strong>r1b</strong>", oneCell.HtmlFragment);
        Assert.Equal("**r1b**", oneCell.PlainText);
        Assert.DoesNotContain("<table", oneCell.HtmlFragment);

        // Multi-cell slice from r1b (seg 4) through r2b (seg 7): well-formed table containing only selected rows.
        var subTable = MarkdownRichHtml.ExtractSelection(
            blocks,
            new TextPoint(0, table.Key, 4, 0),
            new TextPoint(0, table.Key, 7, segs[7].Length));
        Assert.Contains("<table ", subTable.HtmlFragment);
        Assert.Contains("<strong>r1b</strong>", subTable.HtmlFragment);
        Assert.Contains("r2b", subTable.HtmlFragment);
        Assert.DoesNotContain("<th>", subTable.HtmlFragment);
    }

    [Fact]
    public void Cross_block_partial_selection_closes_all_blocks_and_normalizes_reversed_endpoints()
    {
        const string md = "First paragraph here.\n\n- Alpha\n- Beta\n\nLast paragraph end.";
        var blocks = MarkdownParser.Parse(md, MarkdownProfile.Default);
        var p1 = Assert.IsType<ParagraphBlock>(blocks[0]);
        var p2 = Assert.IsType<ParagraphBlock>(blocks[2]);

        var start = new TextPoint(0, p1.Key, 0, "First ".Length);
        var end = new TextPoint(0, p2.Key, 0, "Last".Length);

        var forward = MarkdownRichHtml.ExtractSelection(blocks, start, end);
        var reversed = MarkdownRichHtml.ExtractSelection(blocks, end, start);

        Assert.Equal(forward, reversed);
        Assert.Equal("<p>paragraph here.</p><ul><li>Alpha</li><li>Beta</li></ul><p>Last</p>", forward.HtmlFragment);
        Assert.Equal("paragraph here.\n\n- Alpha\n- Beta\n\nLast", forward.PlainText);
    }

    [Fact]
    public void Combine_wraps_inline_fragments_in_paragraphs_for_cross_message_copy()
    {
        var userTail = MarkdownRichHtml.FromPlainText("user tail", inlineIfSingleParagraph: true);
        var assistantHead = MarkdownRichHtml.FromMarkdown("## Reply\n\nAnswer **here**");

        var combined = MarkdownRichHtml.Combine([userTail, assistantHead]);

        Assert.Equal("user tail\n\n## Reply\n\nAnswer **here**", combined.PlainText);
        Assert.Equal("<p>user tail</p><h2>Reply</h2><p>Answer <strong>here</strong></p>", combined.HtmlFragment);
    }

    [Fact]
    public void Windows_cf_html_header_computes_exact_utf8_byte_offsets_for_cjk_and_emoji()
    {
        const string fragment = "<p>你好 <strong>世界</strong> 🐙 &amp; <a href=\"https://example.com\">链接</a></p>";
        var bytes = RichClipboardWriter.BuildWindowsCfHtmlBytes(fragment);

        // Trailing NUL byte for Win32 HGLOBAL consumers.
        Assert.Equal(0, bytes[^1]);

        var text = Encoding.UTF8.GetString(bytes, 0, bytes.Length - 1);
        Assert.StartsWith("Version:0.9\r\n", text);

        var startHtml = ReadOffset(text, "StartHTML:");
        var endHtml = ReadOffset(text, "EndHTML:");
        var startFragment = ReadOffset(text, "StartFragment:");
        var endFragment = ReadOffset(text, "EndFragment:");

        Assert.Equal(bytes.Length - 1, endHtml);
        Assert.True(startHtml < startFragment && startFragment < endFragment && endFragment < endHtml);

        var htmlSlice = Encoding.UTF8.GetString(bytes[startHtml..endHtml]);
        Assert.StartsWith("<html>\r\n<body>\r\n<!--StartFragment-->", htmlSlice);
        Assert.EndsWith("<!--EndFragment-->\r\n</body>\r\n</html>", htmlSlice);

        var fragmentSlice = Encoding.UTF8.GetString(bytes[startFragment..endFragment]);
        Assert.Equal(fragment, fragmentSlice);

        // Must also round-trip cleanly with Octopus's own CF_HTML parser!
        Assert.Equal(fragment, HtmlClipboardMarkdown.ExtractCfHtmlFragment(bytes, null));
    }

    [Theory]
    [InlineData(ClipboardHtmlPlatform.Windows, "HTML Format")]
    [InlineData(ClipboardHtmlPlatform.MacOS, "public.html")]
    [InlineData(ClipboardHtmlPlatform.Linux, "text/html")]
    public void Create_data_transfer_writes_both_plain_text_and_platform_html_on_single_item(
        ClipboardHtmlPlatform platform,
        string expectedHtmlIdentifier)
    {
        const string plain = "**加粗** 文本";
        var html = MarkdownRichHtml.MarkdownToHtml(plain);

        using var transfer = RichClipboardWriter.CreateDataTransfer(plain, html, platform);

        var item = Assert.Single(transfer.Items);
        Assert.Equal(plain, item.TryGetRaw(DataFormat.Text));

        var htmlFormat = RichClipboardWriter.GetHtmlFormat(platform);
        Assert.Equal(expectedHtmlIdentifier, htmlFormat.Identifier);
        Assert.Equal(DataFormatKind.Platform, htmlFormat.Kind);

        var rawBytes = Assert.IsType<byte[]>(item.TryGetRaw(htmlFormat));
        var decoded = Encoding.UTF8.GetString(rawBytes).TrimEnd('\0');
        Assert.Contains("<strong>加粗</strong> 文本", decoded);
        if (platform == ClipboardHtmlPlatform.Windows)
        {
            Assert.StartsWith("Version:0.9\r\n", decoded);
        }
        else
        {
            Assert.Contains("<meta charset=\"utf-8\">", decoded);
        }
    }

    private static int ReadOffset(string cfHtml, string label)
    {
        var idx = cfHtml.IndexOf(label, StringComparison.Ordinal);
        Assert.True(idx >= 0, $"Missing header {label}");
        var num = cfHtml.Substring(idx + label.Length, 10);
        return int.Parse(num, System.Globalization.CultureInfo.InvariantCulture);
    }

    [Fact]
    public void Rich_copy_plain_text_drops_markdown_markers_while_keeping_readable_structure()
    {
        const string markdown = """
            **Bold** answer with `inline code`, \*\*escaped\*\*, and a [link](https://example.com).

            - first
            - second

            | Name | Score |
            | --- | --- |
            | Alpha | 42 |

            ```csharp
            var total = 1 + 1;
            ```
            """;

        var payload = MarkdownRichHtml.FromMarkdown(markdown);
        var plain = RichClipboardWriter.PlainTextOf(payload);

        Assert.DoesNotContain("`", plain);
        Assert.DoesNotContain("](", plain);
        Assert.Contains("Bold answer with inline code, **escaped**, and a link.", plain);
        Assert.Contains("- first", plain);
        Assert.Contains("- second", plain);
        Assert.Contains("Name\tScore", plain);
        Assert.Contains("Alpha\t42", plain);
        Assert.Contains("var total = 1 + 1;", plain);
    }

    [Fact]
    public void Rich_copy_plain_text_preserves_leading_middle_and_trailing_code_block_blank_lines()
    {
        var middle = MarkdownRichHtml.FromMarkdown("```csharp\nvar a = 1;\n\n\nvar b = 2;\n```");
        Assert.Equal("var a = 1;\n\n\nvar b = 2;", RichClipboardWriter.PlainTextOf(middle));

        var leadingAndTrailing = MarkdownRichHtml.FromMarkdown("```\n\nfirst\n\n```");
        Assert.Equal("\nfirst\n", RichClipboardWriter.PlainTextOf(leadingAndTrailing));

        var multipleTrailing = MarkdownRichHtml.FromMarkdown("```csharp\nvar a = 1;\n\n\n```");
        Assert.Equal("var a = 1;\n\n", RichClipboardWriter.PlainTextOf(multipleTrailing));
    }

    [Fact]
    public void Rich_copy_plain_text_preserves_user_blank_lines_including_in_cross_message_combine()
    {
        var userPart = MarkdownRichHtml.FromPlainText("first\n\n\n\nsecond **literal**");
        Assert.Equal("first\n\n\n\nsecond **literal**", RichClipboardWriter.PlainTextOf(userPart));

        var assistantPart = MarkdownRichHtml.FromMarkdown("Hello **world**");
        var combined = MarkdownRichHtml.Combine([userPart, assistantPart]);

        // Plain text half preserves user blank lines & literal markers while stripping assistant Markdown syntax.
        Assert.Equal("first\n\n\n\nsecond **literal**\n\nHello world", RichClipboardWriter.PlainTextOf(combined));
        // Raw source stays intact for "Copy as Markdown".
        Assert.Equal("first\n\n\n\nsecond **literal**\n\nHello **world**", combined.PlainText);
    }

    [Fact]
    public void Clipboard_plain_text_falls_back_when_html_is_empty()
    {
        Assert.Equal("plain text", ClipboardPlainText.FromHtml(null, "plain text"));
        Assert.Equal("plain text", ClipboardPlainText.FromHtml("", "plain text"));
    }
}
