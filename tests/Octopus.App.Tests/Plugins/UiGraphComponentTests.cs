using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Octopus.App.Composition;
using Octopus.App.Plugins;
using Octopus.App.Plugins.Rendering;
using Octopus.App.Services;
using Octopus.Core.Plugins;
using Octopus.Core.Projects;
using Octopus.Plugins;
using Octopus.Plugins.Runtime;
using Octopus.Storage;
using TKCode.Arc;
using Xunit;

namespace Octopus.App.Tests.Plugins;

public sealed class UiGraphComponentTests
{
    private sealed class RecordingSink : IUiEventSink
    {
        public List<(string Handler, string Args)> Fired { get; } = [];
        public void Fire(string handlerId, JsonArray args) => Fired.Add((handlerId, args.ToJsonString()));
        public void ExecuteCommand(string commandId, JsonArray args) { }
        public Task<string?> PickPathAsync(bool folder, string? title) => Task.FromResult<string?>(null);
    }

    private static JsonObject Tree(string json) => JsonNode.Parse(json)!.AsObject();

    private static JsonObject Props(string json) => JsonNode.Parse(json)!.AsObject();

    [Fact]
    public void Graph_IsRegisteredInTheCatalog_AndExposedByThePluginSdk()
    {
        Assert.IsType<GraphComponent>(UiComponents.Find("Graph"));
        Assert.Contains("graph: leaf('Graph')", PluginSdk.Source);
    }

    [Fact]
    public void GraphModel_ParsesNodesAndEdges_Defensively()
    {
        var props = Props("""
            {
              "nodes": [
                { "id": "a", "title": "Alpha", "subtitle": "main", "x": 10, "y": 20, "width": 220, "height": 70, "kind": "project", "tooltip": "tip" },
                { "id": "b", "title": "Beta", "x": -50, "y": 1000000, "width": 10, "height": 999, "color": "danger", "selected": true },
                { "id": "a", "title": "Duplicate should be ignored", "x": 0, "y": 0 },
                { "title": "No id" },
                { "id": 42, "title": "Non-string id" },
                "not an object",
                { "id": "c", "title": "   ", "x": "not a number", "kind": "mystery", "color": "not-a-color" }
              ],
              "edges": [
                { "from": "a", "to": "b", "label": "next", "dashed": true, "color": "accent" },
                { "from": "a", "to": "a", "label": "self" },
                { "from": "a", "to": "unknown" },
                { "from": "b", "label": "missing to" },
                { "from": "b", "to": "c", "label": 123, "dashed": "yes", "color": "bogus" }
              ]
            }
            """);
        var model = GraphModel.Parse(props);

        Assert.Equal(["a", "b", "c"], model.Nodes.Select(n => n.Id));
        var a = model.Nodes[0];
        Assert.Equal("Alpha", a.Title);
        Assert.Equal("main", a.Subtitle);
        Assert.Equal((10d, 20d, 220d, 70d), (a.X, a.Y, a.Width, a.Height));
        Assert.Equal("project", a.Kind);
        Assert.Equal(GraphTone.Accent, a.Color);
        Assert.Equal("tip", a.Tooltip);

        var b = model.Nodes[1];
        // x/y clamp, width clamp up to the 80 minimum, height clamp down to 240.
        Assert.Equal(0d, b.X);
        Assert.Equal(100_000d, b.Y);
        Assert.Equal(80d, b.Width);
        Assert.Equal(240d, b.Height);
        Assert.Equal(GraphTone.Danger, b.Color);
        Assert.True(b.Selected);

        var c = model.Nodes[2];
        Assert.Equal("c", c.Title); // blank title falls back to id
        Assert.Equal(0d, c.X);
        Assert.Equal(200d, c.Width);
        Assert.Equal(56d, c.Height);
        Assert.Equal("generic", c.Kind);
        Assert.Equal(GraphTone.Neutral, c.Color);
        Assert.Null(c.Subtitle);

        Assert.Equal(2, model.Edges.Count);
        Assert.Equal(("a", "b", "next", true, GraphTone.Accent), (model.Edges[0].From, model.Edges[0].To, model.Edges[0].Label, model.Edges[0].Dashed, model.Edges[0].Color));
        Assert.Equal(("b", "c", null, false, GraphTone.Neutral), (model.Edges[1].From, model.Edges[1].To, model.Edges[1].Label, model.Edges[1].Dashed, model.Edges[1].Color));
        Assert.Equal(230d, model.ContentWidth);
        Assert.Equal(100_240d, model.ContentHeight);
    }

    [Fact]
    public void GraphModel_CapsNodesAndEdges_AndSurvivesMalformedEnvelopes()
    {
        Assert.Same(GraphModel.Empty, GraphModel.Parse(null));
        Assert.Empty(GraphModel.Parse(Props("""{ "nodes": "bad", "edges": { "from": "a" } }""")).Nodes);
        Assert.Empty(GraphModel.Parse(Props("""{ "nodes": [null, 1, "", []], "edges": [[], "x", null] }""")).Edges);

        var nodes = new JsonArray();
        for (var i = 0; i < 700; i++)
        {
            nodes.Add(new JsonObject
            {
                ["id"] = $"n{i}",
                ["title"] = $"Node {i}",
                ["x"] = i % 10 * 50,
                ["y"] = i / 10 * 40,
            });
        }
        var edges = new JsonArray();
        for (var i = 0; i < 2500; i++) edges.Add(new JsonObject { ["from"] = "n0", ["to"] = "n1" });
        var props = new JsonObject { ["nodes"] = nodes, ["edges"] = edges };
        var model = GraphModel.Parse(props);
        Assert.Equal(500, model.Nodes.Count);
        Assert.Equal(2000, model.Edges.Count);
    }

    [AvaloniaFact]
    public void Graph_RendersScrollableCanvas_WithHeightAndEmptyHint()
    {
        var sink = new RecordingSink();
        var renderer = new UiRenderer(sink);
        var scroll = Assert.IsType<ScrollArea>(renderer.Render(Tree("""
            {
              "t": "Graph",
              "p": {
                "height": 240,
                "nodes": [
                  { "id": "a", "title": "Alpha", "x": 20, "y": 30 },
                  { "id": "b", "title": "Beta", "subtitle": "second", "x": 320, "y": 40, "kind": "wave", "selected": true }
                ],
                "edges": [ { "from": "a", "to": "b", "label": "next", "dashed": true } ],
                "onNodeClick": { "$h": "r/1:onNodeClick" }
              }
            }
            """), null));
        Assert.Equal(240, scroll.Height);
        Assert.Equal(ScrollAreaOrientation.Both, scroll.Orientation);
        var surface = Assert.IsType<Border>(scroll.Content);
        var canvas = Assert.IsType<GraphCanvasControl>(surface.Child);
        Assert.Equal(["a", "b"], canvas.Model.Nodes.Select(n => n.Id));
        Assert.Single(canvas.Model.Edges);

        var window = new Window { Width = 500, Height = 400, Content = scroll };
        window.Show();
        try
        {
            Frames.Pump();
            Assert.True(canvas.Bounds.Width >= 320 + 200 + 40, $"Canvas width was {canvas.Bounds.Width}");
            Assert.NotNull(canvas.HitNode(new Point(GraphCanvasControl.CanvasPadding + 20 + 100, GraphCanvasControl.CanvasPadding + 30 + 28)));
            Assert.Null(canvas.HitNode(new Point(1, 1)));

            // Height clamps and defaults.
            var rerendered = (ScrollArea)renderer.Render(Tree("""{ "t": "Graph", "p": { "height": 10 } }"""), scroll);
            Assert.Same(scroll, rerendered);
            Assert.Equal(GraphComponent.MinHeight, scroll.Height);
            Assert.IsType<TextBlock>(scroll.Content);
            Assert.Equal("Graph is empty", Assert.IsType<TextBlock>(scroll.Content).Text);
            renderer.Render(Tree("""{ "t": "Graph", "p": {} }"""), scroll);
            Assert.Equal(GraphComponent.DefaultHeight, scroll.Height);
            renderer.Render(Tree("""{ "t": "Graph", "p": { "height": 999999 } }"""), scroll);
            Assert.Equal(GraphComponent.MaxHeight, scroll.Height);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Graph_NodeClick_FiresWithNodeId_AndEmptyCanvasDoesNothing()
    {
        var sink = new RecordingSink();
        var renderer = new UiRenderer(sink);
        static JsonObject Make(string handler, string secondX) => Tree($$"""
            {
              "t": "Graph",
              "p": {
                "height": 260,
                "nodes": [
                  { "id": "n1", "title": "First", "x": 20, "y": 30, "width": 200, "height": 64, "tooltip": "first tip" },
                  { "id": "n2", "title": "Second", "x": {{secondX}}, "y": 140, "width": 160, "height": 48, "selected": true }
                ],
                "edges": [ { "from": "n1", "to": "n2", "label": "link" } ],
                "onNodeClick": { "$h": "{{handler}}" }
              }
            }
            """);

        var scroll = renderer.Render(Make("r/1:onNodeClick", "260"), null);
        var surface = Assert.IsType<Border>(((ScrollArea)scroll).Content);
        var canvas = Assert.IsType<GraphCanvasControl>(surface.Child);
        var window = new Window { Width = 700, Height = 500, Content = scroll };
        window.Show();
        try
        {
            Frames.Pump();
            Point WindowPoint(double x, double y)
            {
                var local = new Point(GraphCanvasControl.CanvasPadding + x, GraphCanvasControl.CanvasPadding + y);
                return canvas.TranslatePoint(local, window) ?? throw new InvalidOperationException("The canvas is not in the window.");
            }
            void Click(Point point)
            {
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                Frames.Pump();
            }

            Click(WindowPoint(20 + 100, 30 + 32));
            Assert.Single(sink.Fired);
            Assert.Equal("r/1:onNodeClick", sink.Fired[0].Handler);
            Assert.Equal("""["n1"]""", sink.Fired[0].Args);

            // Clicking the padding / empty canvas does nothing.
            Click(WindowPoint(2, 2));
            Assert.Single(sink.Fired);

            // Updating moves the node and swaps the handler; the same control is reused and nothing duplicates.
            var updated = renderer.Render(Make("r/2:onNodeClick", "40"), scroll);
            Assert.Same(scroll, updated);
            Assert.Same(canvas, Assert.IsType<GraphCanvasControl>(Assert.IsType<Border>(((ScrollArea)scroll).Content).Child));
            Frames.Pump();
            var oldPoint = WindowPoint(260 + 80, 140 + 24);
            Click(oldPoint);
            Assert.Single(sink.Fired);
            var newPoint = WindowPoint(40 + 80, 140 + 24);
            Click(newPoint);
            Assert.Equal(2, sink.Fired.Count);
            Assert.Equal("r/2:onNodeClick", sink.Fired[1].Handler);
            Assert.Equal("""["n2"]""", sink.Fired[1].Args);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Graph_PluginView_RoundTripsSdkTree_AndClickCallsPluginHandler()
    {
        const string pluginId = "test.ui.graph";
        const string viewId = "test.ui.graph.main";
        const string main = """
            import { ui, views } from 'octopus';
            export function activate(ctx) {
              ctx.subscriptions.push(views.register('test.ui.graph.main', {
                open(view) {
                  let clicked = 'none';
                  let count = 0;
                  return {
                    render: () => ui.column({ gap: 2 }, [
                      ui.text(`clicked ${clicked}`),
                      ui.graph({
                        height: 220,
                        nodes: [
                          { id: 'a', title: 'Alpha', subtitle: 'main', x: 10, y: 10, kind: 'project' },
                          { id: 'b', title: 'Beta', x: 300, y: 10, width: 180, height: 60, kind: 'worktree', selected: true },
                        ],
                        edges: [ { from: 'a', to: 'b', label: 'merge', dashed: true } ],
                        onNodeClick: id => { clicked = `${id}:${++count}`; view.invalidate(); },
                      }),
                    ]),
                    getState: () => ({ clicked }),
                  };
                },
              }));
            }
            """;
        var directory = AppHost.Get<PluginPaths>().PackageDirectoryOf(pluginId);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "plugin.json"), $$"""
            { "schema": 1, "id": "{{pluginId}}", "name": "{{pluginId}}", "version": "1.0.0", "engines": { "api": 0 }, "main": "main.js",
              "activation": [], "contributes": { "views": [ { "id": "{{viewId}}", "title": "Graph", "launcher": true, "singleton": "app" } ] } }
            """);
        File.WriteAllText(Path.Combine(directory, "main.js"), main);
        AppHost.Get<IPluginStateStore>().Update(d => d.Plugins[pluginId] = new PluginRecord
        {
            Enabled = true,
            Source = PluginSource.File,
            Version = "1.0.0",
        });
        var manager = AppHost.Get<PluginManager>();
        await manager.StartAsync();
        var project = AppHost.Get<IProjectService>().AddProject(Directory.CreateTempSubdirectory("octopus-plugin-graph-").FullName);
        var workbench = AppHost.Get<PluginWorkbench>();
        var (host, pluginView) = workbench.FindView(viewId) ?? throw new InvalidOperationException("The graph view was not registered.");
        var item = workbench.OpenView(host, pluginView) ?? throw new InvalidOperationException("The graph view did not open.");

        var window = new Window { Width = 800, Height = 600 };
        PluginViewTab? tab = null;
        try
        {
            tab = new PluginViewTab(project, item, workbench, AppHost.Get<IProjectService>());
            window.Content = tab;
            window.Show();
            Assert.True(Frames.Until(() => tab.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text == "clicked none")), "The plugin graph view did not render.");

            var canvas = Assert.Single(tab.GetLogicalDescendants().OfType<GraphCanvasControl>());
            Assert.Equal(["a", "b"], canvas.Model.Nodes.Select(n => n.Id));
            Assert.Single(canvas.Model.Edges);
            var local = new Point(GraphCanvasControl.CanvasPadding + 300 + 90, GraphCanvasControl.CanvasPadding + 10 + 30);
            var point = canvas.TranslatePoint(local, window) ?? throw new InvalidOperationException("The canvas is not in the window.");
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            Assert.True(Frames.Until(() => tab.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text == "clicked b:1")), "The plugin onNodeClick handler did not receive the node id.");

            // Empty canvas click leaves the plugin state untouched.
            var empty = canvas.TranslatePoint(new Point(2, 2), window)!.Value;
            window.MouseDown(empty, MouseButton.Left);
            window.MouseUp(empty, MouseButton.Left);
            Frames.Pump();
            Assert.Contains(tab.GetLogicalDescendants().OfType<TextBlock>(), t => t.Text == "clicked b:1");
            await tab.CloseAsync();
            tab = null;
            Assert.Equal(new PluginViewState(host.Id, """{"clicked":"b:1"}"""), item.PluginViewState);
        }
        finally
        {
            if (tab is not null) await tab.CloseAsync();
            window.Close();
        }
    }
}
