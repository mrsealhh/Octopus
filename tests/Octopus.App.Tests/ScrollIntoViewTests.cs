using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.ComponentModel;
using Octopus.App.AgentGui;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using TKCode.Arc;
using Xunit;
using Button = Avalonia.Controls.Button;

namespace Octopus.App.Tests;

public sealed partial class ScrollIntoViewTests
{
    private sealed partial class PickerRow : ObservableObject
    {
        public PickerRow(string label) => Label = label;

        public string Label { get; }

        [ObservableProperty] public partial bool IsSelected { get; set; }
    }

    private static void Flush(Window window)
    {
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static void AssertVisibleInViewport(Control item, ScrollViewer scroller)
    {
        var presenter = item.GetVisualAncestors()
            .TakeWhile(v => !ReferenceEquals(v, scroller))
            .OfType<ScrollContentPresenter>()
            .FirstOrDefault();
        var viewport = (Visual?)presenter ?? scroller;
        var top = item.TranslatePoint(default, viewport);
        var bottom = item.TranslatePoint(new Point(0, item.Bounds.Height), viewport);
        Assert.NotNull(top);
        Assert.NotNull(bottom);
        Assert.True(top!.Value.Y >= -0.5, $"Expected item top >= 0 in viewport, got {top.Value.Y:F1} (offset={scroller.Offset.Y:F1}).");
        Assert.True(bottom!.Value.Y <= viewport.Bounds.Height + 0.5,
            $"Expected item bottom <= viewport height {viewport.Bounds.Height:F1}, got {bottom.Value.Y:F1} (offset={scroller.Offset.Y:F1}).");
    }

    [AvaloniaFact]
    public void ScrollArea_inside_SmoothCollapse_follows_keyboard_selection_down_up_and_wrap()
    {
        var rows = new ObservableCollection<PickerRow>(
            Enumerable.Range(0, 20).Select(i => new PickerRow($"Item {i}") { IsSelected = i == 0 }));

        var itemsControl = new ItemsControl
        {
            ItemsSource = rows,
            ItemTemplate = new FuncDataTemplate<PickerRow>((_, _) =>
            {
                var button = new Button { Height = 28 };
                button.Bind(ScrollIntoView.WhenProperty, new Binding(nameof(PickerRow.IsSelected)));
                return button;
            }),
        };

        var scrollArea = new ScrollArea
        {
            Orientation = ScrollAreaOrientation.Vertical,
            FadeLength = 0,
            Content = itemsControl,
        };

        var border = new Border
        {
            MaxHeight = 140,
            Child = scrollArea,
        };

        var collapse = new SmoothCollapse
        {
            IsExpanded = true,
            Content = border,
        };

        var window = new Window
        {
            Width = 320,
            Height = 400,
            Content = collapse,
        };

        window.Show();
        try
        {
            Flush(window);

            Assert.True(scrollArea.Extent.Height > scrollArea.Viewport.Height,
                $"Expected scrollable list (extent={scrollArea.Extent.Height}, viewport={scrollArea.Viewport.Height}).");
            Assert.Equal(0, scrollArea.Offset.Y, 1);

            var buttons = itemsControl.GetVisualDescendants().OfType<Button>().ToList();
            Assert.Equal(20, buttons.Count);

            // Step down past the bottom of the visible viewport.
            var selected = 0;
            void Select(int next)
            {
                rows[selected].IsSelected = false;
                selected = next;
                rows[selected].IsSelected = true;
                Flush(window);
            }

            // Moving within the initial visible viewport keeps offset at 0.
            Select(1);
            Select(2);
            Select(3);
            Assert.Equal(0, scrollArea.Offset.Y, 1);

            // Moving past the bottom edge scrolls down and keeps every selected row visible.
            for (var i = 4; i < rows.Count; i++)
            {
                Select(i);
                AssertVisibleInViewport(buttons[i], scrollArea);
            }

            Assert.True(scrollArea.Offset.Y > 0, "Expected ScrollArea to scroll down when stepping past the bottom.");
            Assert.Equal(scrollArea.Extent.Height - scrollArea.Viewport.Height, scrollArea.Offset.Y, 1);

            // Wrapping from bottom back to top returns scroll offset to 0.
            Select(0);
            Assert.Equal(0, scrollArea.Offset.Y, 1);
            AssertVisibleInViewport(buttons[0], scrollArea);

            // Wrapping from top up to the last item scrolls to the bottom.
            Select(rows.Count - 1);
            Assert.Equal(scrollArea.Extent.Height - scrollArea.Viewport.Height, scrollArea.Offset.Y, 1);
            AssertVisibleInViewport(buttons[^1], scrollArea);

            // Stepping back up past the top edge scrolls back toward the top.
            for (var i = rows.Count - 2; i >= 0; i--)
            {
                Select(i);
                AssertVisibleInViewport(buttons[i], scrollArea);
            }

            Assert.Equal(0, scrollArea.Offset.Y, 1);

            // Scroll to the bottom, then replace the list with new items where index 0 is pre-selected
            // (mirrors filtering an open @ / / popup after scrolling down).
            Select(rows.Count - 1);
            Assert.True(scrollArea.Offset.Y > 0);

            rows.Clear();
            for (var i = 0; i < 16; i++)
            {
                rows.Add(new PickerRow($"Filtered {i}") { IsSelected = i == 0 });
            }
            Flush(window);

            Assert.Equal(0, scrollArea.Offset.Y, 1);
            var filteredButtons = itemsControl.GetVisualDescendants().OfType<Button>().ToList();
            Assert.Equal(16, filteredButtons.Count);
            AssertVisibleInViewport(filteredButtons[0], scrollArea);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void ScrollIntoView_scrolls_only_nearest_ScrollViewer_without_moving_outer_scroller()
    {
        var rows = new ObservableCollection<PickerRow>(
            Enumerable.Range(0, 15).Select(i => new PickerRow($"Row {i}") { IsSelected = i == 0 }));

        var itemsControl = new ItemsControl
        {
            ItemsSource = rows,
            ItemTemplate = new FuncDataTemplate<PickerRow>((_, _) =>
            {
                var button = new Button { Height = 30 };
                button.Bind(ScrollIntoView.WhenProperty, new Binding(nameof(PickerRow.IsSelected)));
                return button;
            }),
        };

        var innerScroller = new ScrollArea
        {
            MaxHeight = 120,
            Orientation = ScrollAreaOrientation.Vertical,
            FadeLength = 0,
            Content = itemsControl,
        };

        var outerScroller = new ScrollViewer
        {
            Height = 260,
            Content = new StackPanel
            {
                Children =
                {
                    new Border { Height = 200 },
                    innerScroller,
                    new Border { Height = 300 },
                },
            },
        };

        var window = new Window
        {
            Width = 320,
            Height = 300,
            Content = outerScroller,
        };

        window.Show();
        try
        {
            Flush(window);
            outerScroller.Offset = new Vector(0, 120);
            Flush(window);
            var outerOffsetBefore = outerScroller.Offset.Y;

            rows[0].IsSelected = false;
            rows[12].IsSelected = true;
            Flush(window);

            Assert.True(innerScroller.Offset.Y > 0, "Expected inner ScrollArea to scroll to the selected row.");
            Assert.Equal(outerOffsetBefore, outerScroller.Offset.Y, 1);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact, FreshApp]
    public void AgentGuiTabView_mention_popup_scrolls_as_keyboard_selection_moves_down_and_wraps()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-mention-scroll-");
        try
        {
            for (var i = 0; i < 20; i++)
            {
                File.WriteAllText(Path.Combine(tempDir.FullName, $"file-{i:D2}.txt"), "x");
            }

            var projects = AppHost.Get<IProjectService>();
            var project = projects.AddProject(tempDir.FullName, "MentionScrollTest");
            var item = new ProjectItem
            {
                Kind = ProjectItemKind.Agent,
                AgentId = "agy",
                Title = "Main",
                Surface = AgentSurface.Gui,
                Launch = new AgentLaunchOptions { Permission = PermissionModes.Full },
            };
            projects.AddItem(project, item);

            var tabRegistry = AppHost.Get<ITabContentRegistry>();
            var view = Assert.IsType<AgentGuiTabView>(tabRegistry.GetOrCreate(project, item));
            var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);

            var window = new Window
            {
                Width = 900,
                Height = 700,
                Content = view,
            };

            window.Show();
            try
            {
                Flush(window);

                // Populate enough mention suggestions to overflow the 210px mention picker viewport.
                vm.FilteredFiles.Clear();
                for (var i = 0; i < 18; i++)
                {
                    vm.FilteredFiles.Add(new FileMentionSuggestion($"file-{i:D2}.txt", Path.Combine(tempDir.FullName, $"file-{i:D2}.txt"))
                    {
                        IsSelected = i == 0,
                    });
                }
                vm.SelectedPickerIndex = 0;
                vm.IsFilePopupOpen = true;
                Flush(window);

                var mentionList = view.GetVisualDescendants()
                    .OfType<ItemsControl>()
                    .FirstOrDefault(ic => ReferenceEquals(ic.ItemsSource, vm.FilteredFiles));
                Assert.NotNull(mentionList);

                var scrollArea = mentionList!.FindAncestorOfType<ScrollArea>();
                Assert.NotNull(scrollArea);
                Assert.True(scrollArea!.Extent.Height > scrollArea.Viewport.Height,
                    $"Expected mention popup to overflow viewport (extent={scrollArea.Extent.Height}, viewport={scrollArea.Viewport.Height}).");
                Assert.Equal(0, scrollArea.Offset.Y, 1);

                var buttons = mentionList.GetVisualDescendants().OfType<Button>().ToList();
                Assert.Equal(18, buttons.Count);

                // Move down to the last item.
                for (var step = 1; step < 18; step++)
                {
                    Assert.True(vm.MovePickerSelection(1));
                    Flush(window);
                    AssertVisibleInViewport(buttons[step], scrollArea);
                }

                Assert.True(scrollArea.Offset.Y > 0, "Expected mention popup ScrollArea to scroll down.");
                Assert.Equal(scrollArea.Extent.Height - scrollArea.Viewport.Height, scrollArea.Offset.Y, 1);

                // Wrap back to index 0.
                Assert.True(vm.MovePickerSelection(1));
                Flush(window);
                Assert.Equal(0, scrollArea.Offset.Y, 1);
                AssertVisibleInViewport(buttons[0], scrollArea);
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            try { tempDir.Delete(recursive: true); } catch { /* best-effort cleanup */ }
        }
    }
}
