using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.AgentGui;
using Octopus.Remote.Protocol;
using ArcMarkdown = TKCode.Arc.Markdown;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>The bar that offers quote reply / new session under a text selection in the timeline (#173).</summary>
public sealed class TimelineSelectionBarTests
{
    private sealed record Mounted(Window Window, AgentTimelineView Timeline, SelectableTextBlock Text, Border Bar, Point TextPoint)
    {
        public bool BarVisible => Bar.IsVisible;
    }

    private static Mounted Mount(AgentTimelineView timeline)
    {
        timeline.ItemsSource = new ObservableCollection<object> { new UserTurnItem("hello selected world") };
        var window = new Window { Width = 720, Height = 600, Content = timeline };
        window.Show();
        Pump(window);

        var text = timeline.GetVisualDescendants().OfType<SelectableTextBlock>().First(t => t.Text == "hello selected world");
        var bar = timeline.FindControl<Border>("SelectionBar")!;
        var point = text.TranslatePoint(new Point(4, text.Bounds.Height / 2), window)!.Value;
        return new Mounted(window, timeline, text, bar, point);
    }

    private static void Pump(Window window)
    {
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs(DispatcherPriority.Background);
    }

    /// <summary>A drag that ends with <c>[start, end)</c> selected.</summary>
    private static void Select(Mounted m, int start, int end)
    {
        m.Window.MouseDown(m.TextPoint, MouseButton.Left);
        m.Text.SelectionStart = start;
        m.Text.SelectionEnd = end;
        m.Window.MouseUp(m.TextPoint, MouseButton.Left);
        Pump(m.Window);
    }

    [AvaloniaFact]
    public void Selecting_text_shows_the_bar_and_each_button_runs_its_command_with_the_selected_text()
    {
        string? quoted = null;
        string? sideQuest = null;
        var m = Mount(new AgentTimelineView
        {
            QuoteSelectionCommand = new RelayCommand<string?>(t => quoted = t),
            SideQuestSelectionCommand = new RelayCommand<string?>(t => sideQuest = t),
        });
        try
        {
            Assert.False(m.BarVisible);

            Select(m, 6, 14);
            Assert.True(m.BarVisible);
            Assert.True(m.Timeline.FindControl<Control>("QuoteSelectionButton")!.IsVisible);
            Assert.True(m.Timeline.FindControl<Control>("SideQuestSelectionButton")!.IsVisible);
            // Inside the timeline, and clear of the text it was opened for.
            var bar = new Rect(m.Bar.Margin.Left, m.Bar.Margin.Top, m.Bar.Bounds.Width, m.Bar.Bounds.Height);
            Assert.True(bar.Width > 0 && bar.Height > 0, $"bar was not measured: {bar}");
            Assert.True(bar.Left >= 0 && bar.Top >= 0 && bar.Right <= m.Timeline.Bounds.Width, $"bar placed off the timeline: {bar}");
            Assert.False(bar.Contains(m.TextPoint), $"bar covers the selection point {m.TextPoint}: {bar}");

            m.Timeline.FindControl<Button>("QuoteSelectionButton")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("selected", quoted);
            Assert.Null(sideQuest);
            Assert.False(m.BarVisible);

            Select(m, 0, 5);
            Assert.True(m.BarVisible);
            // Showing the bar a second time must keep the same margin-free size and not drift/collapse due to previous Margin.
            var secondBar = new Rect(m.Bar.Margin.Left, m.Bar.Margin.Top, m.Bar.Bounds.Width, m.Bar.Bounds.Height);
            Assert.InRange(Math.Abs(secondBar.Left - bar.Left), 0, 1.0);
            Assert.InRange(Math.Abs(secondBar.Top - bar.Top), 0, 1.0);
            m.Timeline.FindControl<Button>("SideQuestSelectionButton")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("hello", sideQuest);
            Assert.False(m.BarVisible);
        }
        finally
        {
            m.Window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void A_click_without_a_selection_or_elsewhere_hides_the_bar_and_a_missing_command_hides_its_button()
    {
        var m = Mount(new AgentTimelineView { QuoteSelectionCommand = new RelayCommand<string?>(_ => { }) });
        try
        {
            // Without a selection nothing shows up.
            Select(m, 3, 3);
            Assert.False(m.BarVisible);

            // Only quote reply is bound here: the new-session button stays away.
            Select(m, 0, 5);
            Assert.True(m.BarVisible);
            Assert.True(m.Timeline.FindControl<Control>("QuoteSelectionButton")!.IsVisible);
            Assert.False(m.Timeline.FindControl<Control>("SideQuestSelectionButton")!.IsVisible);

            // A new click starts a new selection, so the old bar goes; with nothing selected afterwards it stays away.
            // (A click inside the old selection would keep that selection, and the bar would rightly come back.)
            m.Window.MouseDown(m.TextPoint, MouseButton.Left);
            Assert.False(m.BarVisible);
            m.Text.ClearSelection();
            m.Window.MouseUp(m.TextPoint, MouseButton.Left);
            Pump(m.Window);
            Assert.False(m.BarVisible);
        }
        finally
        {
            m.Window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task Selecting_in_a_rendered_reply_hands_over_its_markdown_so_code_blocks_survive()
    {
        string? quoted = null;
        using var turn = new AssistantTurnItem("opencode", "OpenCode", isReplay: false);
        turn.SyncFromRemote(new AcpEntryMessage
        {
            Id = "a1",
            Kind = AcpEntryKinds.Assistant,
            IsStreaming = false,
            Blocks = [new AcpBlockMessage { Id = "md-1", Kind = AcpBlockKinds.Markdown, Text = "先看这段:\n\n```cs\nvar x = 1;\n```", IsStreaming = false }],
        });

        var timeline = new AgentTimelineView { QuoteSelectionCommand = new RelayCommand<string?>(t => quoted = t) };
        timeline.ItemsSource = new ObservableCollection<object> { turn };
        var window = new Window { Width = 720, Height = 600, Content = timeline };
        window.Show();
        try
        {
            Pump(window);
            var markdown = timeline.GetVisualDescendants().OfType<ArcMarkdown>().Single();
            // The text is parsed off the UI thread; wait until there is something to select.
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (true)
            {
                Pump(window);
                markdown.SelectAll();
                if (markdown.HasSelection && markdown.GetSelectedMarkdown().Contains("var x")) break;
                Assert.True(DateTime.UtcNow < deadline, "the reply never rendered");
                await Task.Delay(20);
            }

            var point = markdown.TranslatePoint(new Point(6, 6), window)!.Value;
            window.MouseDown(point, MouseButton.Left);
            markdown.SelectAll();
            window.MouseUp(point, MouseButton.Left);
            Pump(window);

            var bar = timeline.FindControl<Border>("SelectionBar")!;
            Assert.True(bar.IsVisible);
            timeline.FindControl<Button>("QuoteSelectionButton")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.NotNull(quoted);
            Assert.Contains("```", quoted);
            Assert.Contains("var x = 1;", quoted);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void Without_any_command_selecting_text_shows_nothing()
    {
        var m = Mount(new AgentTimelineView());
        try
        {
            Select(m, 0, 5);
            Assert.False(m.BarVisible);
        }
        finally
        {
            m.Window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }
}
