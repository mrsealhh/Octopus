using System.Collections.ObjectModel;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.App.AgentGui;
using Octopus.App.Common;
using Octopus.App.Localization;
using Octopus.Remote.Protocol;
using StreamMark.Avalonia;
using StreamMark.Avalonia.Selection;
using TKCode.Arc;
using Xunit;

namespace Octopus.App.Tests.AgentGui;

/// <summary>
/// Headless UI tests covering Issue #207 (user message selection, double/triple-click, cross-message selection,
/// hover copy button, context menu) and Issue #206 (dual-format HTML + plain text copy, partial selection copy,
/// and Copy as Markdown).
/// </summary>
public sealed class TimelineSelectionAndRichCopyTests
{
    private static void Pump(Window window)
    {
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs(DispatcherPriority.Background);
    }

    private static async Task<MarkdownView> WaitForMarkdownReadyAsync(Window window, AgentTimelineView timeline)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (true)
        {
            Pump(window);
            var view = timeline.GetVisualDescendants().OfType<MarkdownView>().FirstOrDefault();
            if (view is { Snapshot.Count: > 0, Bounds.Height: > 0 })
            {
                return view;
            }
            Assert.True(DateTime.UtcNow < deadline, "MarkdownView never finished rendering");
            await Task.Delay(20);
        }
    }

    private static AssistantTurnItem CreateAssistantTurn(string id, string markdown)
    {
        var turn = new AssistantTurnItem("opencode", "OpenCode", isReplay: false);
        turn.SyncFromRemote(new AcpEntryMessage
        {
            Id = id,
            Kind = AcpEntryKinds.Assistant,
            IsStreaming = false,
            Blocks = [new AcpBlockMessage { Id = $"{id}-md", Kind = AcpBlockKinds.Markdown, Text = markdown, IsStreaming = false }],
        });
        return turn;
    }

    private static async Task<(string? PlainText, string? Html)> ReadClipboardDualFormatAsync(Window window)
    {
        var clipboard = window.Clipboard!;
        using var data = await clipboard.TryGetDataAsync();
        if (data is null) return (null, null);

        string? plain = null;
        string? html = null;
        var htmlFormat = RichClipboardWriter.GetHtmlFormat(RichClipboardWriter.CurrentPlatform);

        foreach (var item in data.Items)
        {
            if (plain is null && item.Formats.Contains(DataFormat.Text))
            {
                plain = await item.TryGetRawAsync(DataFormat.Text) as string;
            }
            if (html is null && item.Formats.Contains(htmlFormat))
            {
                if (await item.TryGetRawAsync(htmlFormat) is byte[] bytes)
                {
                    html = Encoding.UTF8.GetString(bytes).TrimEnd('\0');
                }
            }
        }
        return (plain, html);
    }

    [Theory]
    [InlineData("hello selected world", 8, "selected")]
    [InlineData("foo_bar baz", 2, "foo_bar")]
    [InlineData("测试中文 分词效果", 1, "测试中文")]
    public void Word_bounds_helper_selects_expected_word_on_double_click(string text, int offset, string expected)
    {
        var (start, end) = AgentTimelineView.FindWordBounds(text, offset);
        Assert.Equal(expected, text[start..end]);
    }

    [Theory]
    [InlineData("First paragraph\nSecond paragraph\nThird", 2, "First paragraph")]
    [InlineData("First paragraph\nSecond paragraph\nThird", 20, "Second paragraph")]
    [InlineData("Single line", 4, "Single line")]
    public void Paragraph_bounds_helper_selects_enclosing_paragraph_on_triple_click(string text, int offset, string expected)
    {
        var (start, end) = AgentTimelineView.FindParagraphBounds(text, offset);
        Assert.Equal(expected, text[start..end]);
    }

    [AvaloniaFact]
    public async Task User_message_partial_selection_copies_both_html_and_plain_text_via_shortcut()
    {
        var timeline = new AgentTimelineView
        {
            ItemsSource = new ObservableCollection<object> { new UserTurnItem("hello selected world") },
        };
        var window = new Window { Width = 720, Height = 600, Content = timeline };
        window.Show();
        try
        {
            Pump(window);
            var block = timeline.GetVisualDescendants().OfType<SelectableTextBlock>().First(t => t.Text == "hello selected world");
            block.SelectionStart = 6;
            block.SelectionEnd = 14;
            block.Focus();

            var modifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
            window.KeyPressQwerty(PhysicalKey.C, modifier.ToRawInputModifiers());
            Pump(window);

            var (plain, html) = await ReadClipboardDualFormatAsync(window);
            Assert.Equal("selected", plain);
            Assert.NotNull(html);
            Assert.Contains("selected", html);
            Assert.DoesNotContain("hello", html);
            Assert.DoesNotContain("world", html);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task User_message_hover_copy_button_copies_prompt_without_mentions_in_dual_format()
    {
        var userTurn = new UserTurnItem("请帮我排查问题\n\n第二段内容\n<octopus-mentions><session id=\"s1\" label=\"S1\" /></octopus-mentions>");
        var timeline = new AgentTimelineView
        {
            ItemsSource = new ObservableCollection<object> { userTurn },
        };
        var window = new Window { Width = 720, Height = 600, Content = timeline };
        window.Show();
        try
        {
            Pump(window);
            var copyButton = timeline.GetVisualDescendants()
                .OfType<RichCopyButton>()
                .First(b => b.Format == RichCopyFormat.PlainText);

            Assert.Equal("请帮我排查问题\n\n第二段内容", copyButton.Value);
            Assert.True(await copyButton.CopyAsync());

            var (plain, html) = await ReadClipboardDualFormatAsync(window);
            Assert.Equal("请帮我排查问题\n\n第二段内容", plain);
            Assert.NotNull(html);
            Assert.Contains("<p>请帮我排查问题</p><p>第二段内容</p>", html);
            Assert.DoesNotContain("octopus-mentions", plain);
            Assert.DoesNotContain("octopus-mentions", html);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task Assistant_reply_copy_buttons_write_rich_html_and_raw_markdown_respectively()
    {
        const string replyMd = "## Summary\n\n- **Bold** item with [docs](https://example.com)\n- `code` item";
        using var assistant = CreateAssistantTurn("a1", replyMd);
        var timeline = new AgentTimelineView
        {
            ItemsSource = new ObservableCollection<object> { assistant },
        };
        var window = new Window { Width = 720, Height = 600, Content = timeline };
        window.Show();
        try
        {
            await WaitForMarkdownReadyAsync(window, timeline);
            var richBtn = timeline.GetVisualDescendants().OfType<RichCopyButton>().First(b => b.Format == RichCopyFormat.Markdown);
            var rawBtn = timeline.GetVisualDescendants().OfType<RichCopyButton>().First(b => b.Format == RichCopyFormat.RawMarkdown);

            // Primary Copy button writes BOTH semantic HTML + readable plain text (no Markdown markers, #303).
            Assert.True(await richBtn.CopyAsync());
            var (plain, html) = await ReadClipboardDualFormatAsync(window);
            Assert.Equal("Summary\n\n- Bold item with docs\n- code item", plain);
            Assert.NotNull(html);
            Assert.Contains("<h2>Summary</h2>", html);
            Assert.Contains("<strong>Bold</strong>", html);
            Assert.Contains("<a href=\"https://example.com\">docs</a>", html);
            Assert.DoesNotContain("background-color:", html);

            // "Copy as Markdown" button writes ONLY plain text (no HTML format).
            Assert.True(await rawBtn.CopyAsync());
            var (rawPlain, rawHtml) = await ReadClipboardDualFormatAsync(window);
            Assert.Equal(replyMd, rawPlain);
            Assert.Null(rawHtml);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task Cross_message_selection_spanning_user_and_assistant_messages_copies_combined_rich_text()
    {
        var userTurn = new UserTurnItem("My question about **architecture**");
        using var assistant = CreateAssistantTurn("a1", "## Answer\n\nSee **details** and [link](https://example.com).");
        var timeline = new AgentTimelineView
        {
            ItemsSource = new ObservableCollection<object> { userTurn, assistant },
        };
        var window = new Window { Width = 720, Height = 600, Content = timeline };
        window.Show();
        try
        {
            var mdView = await WaitForMarkdownReadyAsync(window, timeline);
            var userBlock = timeline.GetVisualDescendants().OfType<SelectableTextBlock>().First(t => t.Text == userTurn.VisibleText);

            // Select from offset 3 ("question about **architecture**") of UserTurnItem through the end of AssistantTurnItem.
            Assert.True(timeline.SelectRange(0, 3, 1, 1));
            Pump(window);

            // Both controls highlight their respective portions simultaneously.
            Assert.Equal(3, userBlock.SelectionStart);
            Assert.Equal(userTurn.VisibleText.Length, userBlock.SelectionEnd);
            Assert.False(mdView.Selection.IsEmpty);

            Assert.True(await timeline.CopySelectionAsync());
            var (plain, html) = await ReadClipboardDualFormatAsync(window);
            Assert.Equal("question about **architecture**\n\nAnswer\n\nSee details and link.", plain);
            Assert.NotNull(html);
            Assert.Contains("<p>question about **architecture**</p>", html);
            Assert.Contains("<h2>Answer</h2>", html);
            Assert.Contains("<strong>details</strong>", html);
            Assert.Contains("<a href=\"https://example.com\">link</a>", html);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task Partial_selection_in_assistant_markdown_copies_only_selected_fragment_not_whole_paragraph()
    {
        using var assistant = CreateAssistantTurn("a1", "Prefix **bold middle** and [click here](https://example.com) suffix.");
        var timeline = new AgentTimelineView
        {
            ItemsSource = new ObservableCollection<object> { assistant },
        };
        var window = new Window { Width = 720, Height = 600, Content = timeline };
        window.Show();
        try
        {
            var mdView = await WaitForMarkdownReadyAsync(window, timeline);
            var block = mdView.Snapshot!.Blocks.First();
            var seg = BlockText.Segments(block)[0];
            var start = seg.Content!.Text.IndexOf("bold middle", StringComparison.Ordinal);
            var end = seg.Content.Text.IndexOf(" suffix", StringComparison.Ordinal);

            mdView.Selection.Set(new TextPoint(0, block.Key, 0, start), new TextPoint(0, block.Key, 0, end));
            Pump(window);

            Assert.True(await timeline.CopySelectionAsync());
            var (plain, html) = await ReadClipboardDualFormatAsync(window);
            Assert.Equal("bold middle and click here", plain);
            Assert.NotNull(html);
            Assert.Contains("<strong>bold middle</strong> and <a href=\"https://example.com\">click here</a>", html);
            Assert.DoesNotContain("Prefix", html);
            Assert.DoesNotContain("suffix", html);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task Context_menu_on_user_message_supports_copy_copy_as_markdown_and_select_all()
    {
        var userTurn = new UserTurnItem("Hello user message");
        var timeline = new AgentTimelineView
        {
            ItemsSource = new ObservableCollection<object> { userTurn },
        };
        var window = new Window { Width = 720, Height = 600, Content = timeline };
        window.Show();
        try
        {
            Pump(window);
            var block = timeline.GetVisualDescendants().OfType<SelectableTextBlock>().First(t => t.Text == "Hello user message");
            block.SelectionStart = 6;
            block.SelectionEnd = 10;

            var menu = timeline.BuildContextMenu(block);
            Assert.NotNull(menu);

            var entries = menu.Items.OfType<MenuEntry>().ToList();
            var copyEntry = Assert.Single(entries, e => Equals(e.Header, AppLangResources.Get(AppLangResourceKind.AgentGuiCopy)));
            var copyMdEntry = Assert.Single(entries, e => Equals(e.Header, AppLangResources.Get(AppLangResourceKind.AgentGuiCopyAsMarkdown)));
            var selectAllEntry = Assert.Single(entries, e => Equals(e.Header, AppLangResources.Get(AppLangResourceKind.AgentGuiSelectAll)));

            // Copy writes dual-format (HTML + plain text) for only "user".
            copyEntry.Command!.Execute(null);
            Pump(window);
            var (plain, html) = await ReadClipboardDualFormatAsync(window);
            Assert.Equal("user", plain);
            Assert.NotNull(html);
            Assert.Contains("user", html);

            // Copy as Markdown writes plain text only (no HTML).
            copyMdEntry.Command!.Execute(null);
            Pump(window);
            var (mdPlain, mdHtml) = await ReadClipboardDualFormatAsync(window);
            Assert.Equal("user", mdPlain);
            Assert.Null(mdHtml);

            // Select All selects the entire user message.
            selectAllEntry.Command!.Execute(null);
            Pump(window);
            Assert.Equal(0, block.SelectionStart);
            Assert.Equal("Hello user message".Length, block.SelectionEnd);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task Mouse_drag_from_user_message_into_assistant_reply_creates_cross_message_selection()
    {
        var userTurn = new UserTurnItem("First user bubble line");
        using var assistant = CreateAssistantTurn("a1", "Assistant **formatted** reply");
        var timeline = new AgentTimelineView
        {
            ItemsSource = new ObservableCollection<object> { userTurn, assistant },
        };
        var window = new Window { Width = 720, Height = 600, Content = timeline };
        window.Show();
        try
        {
            var mdView = await WaitForMarkdownReadyAsync(window, timeline);
            var userBlock = timeline.GetVisualDescendants().OfType<SelectableTextBlock>().First(t => t.Text == userTurn.VisibleText);

            var startPt = userBlock.TranslatePoint(new Point(4, userBlock.Bounds.Height / 2), window)!.Value;
            var endPt = mdView.TranslatePoint(new Point(mdView.Bounds.Width - 4, mdView.Bounds.Height - 2), window)!.Value;

            window.MouseDown(startPt, MouseButton.Left);
            window.MouseMove(new Point(startPt.X + 10, startPt.Y + 2), RawInputModifiers.LeftMouseButton);
            window.MouseMove(endPt, RawInputModifiers.LeftMouseButton);
            window.MouseUp(endPt, MouseButton.Left);
            Pump(window);

            Assert.NotEqual(userBlock.SelectionStart, userBlock.SelectionEnd);
            Assert.False(mdView.Selection.IsEmpty);

            var payload = timeline.ReadSelectionPayload();
            Assert.NotNull(payload);
            Assert.Contains("user bubble line", payload.PlainText);
            Assert.Contains("formatted", payload.PlainText);
            Assert.Contains("<strong>formatted</strong>", payload.HtmlFragment);

            // Right-clicking preserves the active cross-message selection.
            window.MouseDown(endPt, MouseButton.Right);
            window.MouseUp(endPt, MouseButton.Right);
            Pump(window);
            Assert.NotNull(timeline.ReadSelectionPayload());

            // Left-clicking only the user bubble clears the assistant selection.
            window.MouseDown(startPt, MouseButton.Left);
            window.MouseUp(startPt, MouseButton.Left);
            Pump(window);
            Assert.True(mdView.Selection.IsEmpty);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task Mouse_drag_upward_from_assistant_reply_into_user_message_creates_cross_message_selection()
    {
        var userTurn = new UserTurnItem("Upper user message");
        using var assistant = CreateAssistantTurn("a1", "Lower **assistant** text");
        var timeline = new AgentTimelineView
        {
            ItemsSource = new ObservableCollection<object> { userTurn, assistant },
        };
        var window = new Window { Width = 720, Height = 600, Content = timeline };
        window.Show();
        try
        {
            var mdView = await WaitForMarkdownReadyAsync(window, timeline);
            var userBlock = timeline.GetVisualDescendants().OfType<SelectableTextBlock>().First(t => t.Text == userTurn.VisibleText);

            var startPt = mdView.TranslatePoint(new Point(mdView.Bounds.Width - 4, mdView.Bounds.Height / 2), window)!.Value;
            var endPt = userBlock.TranslatePoint(new Point(4, userBlock.Bounds.Height / 2), window)!.Value;

            window.MouseDown(startPt, MouseButton.Left);
            window.MouseMove(new Point(startPt.X - 10, startPt.Y - 2), RawInputModifiers.LeftMouseButton);
            window.MouseMove(endPt, RawInputModifiers.LeftMouseButton);
            window.MouseUp(endPt, MouseButton.Left);
            Pump(window);

            Assert.NotEqual(userBlock.SelectionStart, userBlock.SelectionEnd);
            Assert.False(mdView.Selection.IsEmpty);

            var payload = timeline.ReadSelectionPayload();
            Assert.NotNull(payload);
            Assert.Contains("user message", payload.PlainText);
            Assert.Contains("assistant", payload.PlainText);
            Assert.Contains("<strong>assistant</strong>", payload.HtmlFragment);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void Double_and_triple_click_on_user_message_select_word_and_paragraph()
    {
        var userTurn = new UserTurnItem("First hello world\nSecond paragraph line");
        var timeline = new AgentTimelineView
        {
            ItemsSource = new ObservableCollection<object> { userTurn },
        };
        var window = new Window { Width = 720, Height = 600, Content = timeline };
        window.Show();
        try
        {
            Pump(window);
            var userBlock = timeline.GetVisualDescendants().OfType<SelectableTextBlock>().First(t => t.Text == userTurn.VisibleText);
            var pt = userBlock.TranslatePoint(new Point(4, 6), window)!.Value;

            // Double-click selects the word "First".
            window.MouseDown(pt, MouseButton.Left);
            window.MouseUp(pt, MouseButton.Left);
            window.MouseDown(pt, MouseButton.Left);
            window.MouseUp(pt, MouseButton.Left);
            Pump(window);
            Assert.Equal("First", userBlock.SelectedText);

            // Triple-click selects only the first paragraph (not the second line).
            window.MouseDown(pt, MouseButton.Left);
            window.MouseUp(pt, MouseButton.Left);
            Pump(window);
            Assert.Equal("First hello world", userBlock.SelectedText);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }
}

internal static class TestModifierExtensions
{
    public static RawInputModifiers ToRawInputModifiers(this KeyModifiers modifiers)
    {
        var result = RawInputModifiers.None;
        if (modifiers.HasFlag(KeyModifiers.Control)) result |= RawInputModifiers.Control;
        if (modifiers.HasFlag(KeyModifiers.Meta)) result |= RawInputModifiers.Meta;
        if (modifiers.HasFlag(KeyModifiers.Shift)) result |= RawInputModifiers.Shift;
        if (modifiers.HasFlag(KeyModifiers.Alt)) result |= RawInputModifiers.Alt;
        return result;
    }
}
