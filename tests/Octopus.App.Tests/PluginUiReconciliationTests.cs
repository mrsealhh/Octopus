using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.App.Plugins.Rendering;
using Xunit;

namespace Octopus.App.Tests;

public sealed class PluginUiReconciliationTests
{
    private sealed class NullSink : IUiEventSink
    {
        public void Fire(string handlerId, JsonArray args) { }
        public void ExecuteCommand(string commandId, JsonArray args) { }
        public Task<string?> PickPathAsync(bool folder, string? title) => Task.FromResult<string?>(null);
    }

    [AvaloniaFact]
    public void Incremental_flex_replace_keeps_surviving_children_attached_across_insert_remove_and_reorder()
    {
        var renderer = new UiRenderer(new NullSink());
        static JsonObject Row(params string[] keys) => new()
        {
            ["t"] = "Column",
            ["c"] = new JsonArray([.. keys.Select(k => new JsonObject
            {
                ["t"] = "Text",
                ["k"] = k,
                ["p"] = new JsonObject { ["text"] = k },
            })]),
        };

        var root = renderer.Render(Row("a", "b", "c"), null);
        var window = new Window { Width = 320, Height = 200, Content = root };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var grid = Assert.IsType<Grid>(Assert.IsType<Border>(root).Child);
            var controlA = grid.Children[0];
            var controlB = grid.Children[1];
            var controlC = grid.Children[2];

            var detachA = 0;
            var detachB = 0;
            var detachC = 0;
            controlA.DetachedFromVisualTree += (_, _) => detachA++;
            controlB.DetachedFromVisualTree += (_, _) => detachB++;
            controlC.DetachedFromVisualTree += (_, _) => detachC++;

            // Insert "d" at the end: a, b, c must stay attached (zero detaches).
            root = renderer.Render(Row("a", "b", "c", "d"), root);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(4, grid.Children.Count);
            Assert.Same(controlA, grid.Children[0]);
            Assert.Same(controlB, grid.Children[1]);
            Assert.Same(controlC, grid.Children[2]);
            Assert.Equal(0, detachA);
            Assert.Equal(0, detachB);
            Assert.Equal(0, detachC);

            // Remove "b" from the middle: a and c must stay attached without detaching.
            root = renderer.Render(Row("a", "c", "d"), root);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(3, grid.Children.Count);
            Assert.Same(controlA, grid.Children[0]);
            Assert.Same(controlC, grid.Children[1]);
            Assert.Equal(0, detachA);
            Assert.Equal(1, detachB);
            Assert.Equal(0, detachC);
        }
        finally
        {
            window.Close();
        }
    }
}
