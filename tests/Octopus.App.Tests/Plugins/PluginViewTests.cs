using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using Octopus.App.Composition;
using Octopus.App.Plugins;
using Octopus.App.Plugins.Rendering;
using Octopus.App.Services;
using Octopus.Core.Plugins;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Plugins;
using Octopus.Plugins.Runtime;
using Octopus.Storage;
using TKCode.Arc;
using TKCode.Arc.DesignTokens;
using Xunit;

namespace Octopus.App.Tests.Plugins;

/// <summary>The app side of plugins: the renderer, a plugin view tab end to end, indicators and color themes.</summary>
public sealed class PluginViewTests
{
    private sealed class RecordingSink : IUiEventSink
    {
        public List<(string Handler, string Args)> Fired { get; } = [];
        public List<string> Commands { get; } = [];
        public void Fire(string handlerId, JsonArray args) => Fired.Add((handlerId, args.ToJsonString()));
        public void ExecuteCommand(string commandId, JsonArray args) => Commands.Add(commandId);
        public Task<string?> PickPathAsync(bool folder, string? title) => Task.FromResult<string?>(null);
    }

    private static JsonObject Tree(string text, string? key = null) => JsonNode.Parse($$"""
        { "t": "Column", "p": { "gap": 2 }, "c": [
          { "t": "Text", "p": { "value": "{{text}}" } },
          { "t": "Input", "k": "{{key ?? "name"}}", "p": { "value": "start", "onChange": { "$h": "r/1:onChange" } } },
          { "t": "Button", "p": { "label": "Go", "onClick": { "$h": "r/2:onClick" } } },
          { "t": "Mystery", "p": {} }
        ] }
        """)!.AsObject();

    [AvaloniaFact]
    public void Renderer_KeepsControlsAcrossRenders_AndRoutesEvents()
    {
        var sink = new RecordingSink();
        var renderer = new UiRenderer(sink);
        var first = renderer.Render(Tree("one"), null);
        var window = new Window { Content = first };
        window.Show();
        var input = first.GetLogicalDescendants().OfType<Input>().Single();
        input.Text = "typed";

        var second = renderer.Render(Tree("two"), first);
        Frames.Pump();
        // Same control: the typing survives a re-render whose value did not change rev (design 05 §2).
        Assert.Same(first, second);
        Assert.Same(input, second.GetLogicalDescendants().OfType<Input>().Single());
        Assert.Equal("typed", input.Text);
        Assert.Contains(second.GetLogicalDescendants().OfType<TextBlock>(), t => t.Text == "two");

        second.GetLogicalDescendants().OfType<TKCode.Arc.Button>().Single(b => Equals(b.Content, "Go"))
            .RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        Assert.Contains(sink.Fired, f => f.Handler == "r/2:onClick");
        // An unknown component shows a placeholder instead of failing the whole view.
        Assert.Contains(second.GetLogicalDescendants().OfType<TextBlock>(), t => t.Text?.Contains("Mystery") == true);
        window.Close();
    }

    [AvaloniaFact]
    public void Renderer_ANewKey_GivesANewControl()
    {
        var renderer = new UiRenderer(new RecordingSink());
        var first = renderer.Render(Tree("one", key: "a"), null);
        var input = first.GetLogicalDescendants().OfType<Input>().Single();
        var second = renderer.Render(Tree("one", key: "b"), first);
        Assert.NotSame(input, second.GetLogicalDescendants().OfType<Input>().Single());
    }

    private static JsonObject Node(string json) => JsonNode.Parse(json)!.AsObject();

    [AvaloniaFact]
    public void Renderer_DoesNotApplyUnchangedProperties_Again()
    {
        var renderer = new UiRenderer(new RecordingSink());
        var first = renderer.Render(Node("""{ "t": "Link", "p": { "label": "Docs" } }"""), null);
        var window = new Window { Content = first };
        window.Show();
        // The link builds its label on each update: the same label object means the update was skipped.
        var label = ((TKCode.Arc.Button)first).Content;
        renderer.Render(Node("""{ "t": "Link", "p": { "label": "Docs" } }"""), first);
        Assert.Same(label, ((TKCode.Arc.Button)first).Content);
        renderer.Render(Node("""{ "t": "Link", "p": { "label": "Help" } }"""), first);
        Assert.Equal("Help", Assert.IsType<TextBlock>(((TKCode.Arc.Button)first).Content).Text);
        window.Close();
    }

    [AvaloniaFact]
    public void Renderer_KeepsTokenBindingsThatStay_AndReleasesTheOthers()
    {
        ArcTheme.Apply(b => b.Appearance(ArcAppearance.Light));
        var renderer = new UiRenderer(new RecordingSink());
        var column = (Border)renderer.Render(Node("""{ "t": "Column", "p": { "background": "surface" }, "c": [ { "t": "Text", "p": { "value": "a", "variant": "mono", "color": "accent" } } ] }"""), null);
        var window = new Window { Content = column };
        window.Show();
        Frames.Pump();
        var text = column.GetLogicalDescendants().OfType<SelectableTextBlock>().Single();
        Assert.NotNull(column.Background);
        Assert.True(text.IsSet(TextBlock.FontFamilyProperty));
        var accent = text.Foreground;

        // Another value, same tokens: the bindings stay and still give the token's value.
        renderer.Render(Node("""{ "t": "Column", "p": { "background": "surface", "gap": 1 }, "c": [ { "t": "Text", "p": { "value": "b", "variant": "mono", "color": "accent" } } ] }"""), column);
        Frames.Pump();
        Assert.Equal("b", text.Text);
        Assert.Equal(accent, text.Foreground);

        // Tokens no longer asked for are released: no background, the default font, another color.
        renderer.Render(Node("""{ "t": "Column", "p": {}, "c": [ { "t": "Text", "p": { "value": "b", "color": "danger" } } ] }"""), column);
        Frames.Pump();
        Assert.Null(column.Background);
        Assert.False(text.IsSet(TextBlock.FontFamilyProperty));
        Assert.Equal(Token(ArcDesignTokenKind.Danger), (text.Foreground as Avalonia.Media.ISolidColorBrush)?.Color);
        window.Close();
    }

    [AvaloniaFact]
    public void Renderer_LeavesGridDefinitionsAlone_WhenTheyDoNotChange()
    {
        var renderer = new UiRenderer(new RecordingSink());
        var column = (Border)renderer.Render(Node("""{ "t": "Column", "c": [ { "t": "Text", "p": { "value": "a" } }, { "t": "Text", "p": { "value": "b" } } ] }"""), null);
        var grid = (Grid)column.Child!;
        var row = grid.RowDefinitions[0];
        renderer.Render(Node("""{ "t": "Column", "c": [ { "t": "Text", "p": { "value": "c" } }, { "t": "Text", "p": { "value": "d" } } ] }"""), column);
        Assert.Same(row, grid.RowDefinitions[0]);
        renderer.Render(Node("""{ "t": "Column", "c": [ { "t": "Text", "p": { "value": "c", "grow": 1 } }, { "t": "Text", "p": { "value": "d" } } ] }"""), column);
        Assert.Equal(new GridLength(1, GridUnitType.Star), grid.RowDefinitions[0].Height);
    }

    [AvaloniaFact]
    public void Split_KeepsDraggedSizesAndPanes_UntilItsShapeChanges()
    {
        var renderer = new UiRenderer(new RecordingSink());
        const string two = """{ "t": "Split", "c": [ { "t": "Text", "p": { "value": "%1" } }, { "t": "Text", "p": { "value": "%2" } } ] }""";
        var split = (Grid)renderer.Render(Node(two.Replace("%1", "a").Replace("%2", "b")), null);
        var splitter = split.Children.OfType<GridSplitter>().Single();
        var pane = split.Children.OfType<SelectableTextBlock>().First();
        // As if the user dragged the splitter.
        split.ColumnDefinitions[0].Width = new GridLength(3, GridUnitType.Star);

        renderer.Render(Node(two.Replace("%1", "c").Replace("%2", "d")), split);
        Assert.Equal(new GridLength(3, GridUnitType.Star), split.ColumnDefinitions[0].Width);
        Assert.Same(splitter, split.Children.OfType<GridSplitter>().Single());
        Assert.Same(pane, split.Children.OfType<SelectableTextBlock>().First());
        Assert.Equal("c", pane.Text);

        // A pane of another type takes the old one's place.
        renderer.Render(Node("""{ "t": "Split", "c": [ { "t": "Text", "p": { "value": "c" } }, { "t": "Badge", "p": { "text": "x" } } ] }"""), split);
        Assert.Equal(3, split.Children.Count);
        Assert.Equal(2, Grid.GetColumn(split.Children.OfType<Badge>().Single()));

        // A third pane lays the split out again.
        renderer.Render(Node("""{ "t": "Split", "c": [ { "t": "Text" }, { "t": "Text" }, { "t": "Text" } ] }"""), split);
        Assert.Equal(5, split.ColumnDefinitions.Count);
        Assert.Equal(2, split.Children.OfType<GridSplitter>().Count());
    }

    [AvaloniaFact]
    public void Progress_Height_SizesTheTrackWithoutClipping()
    {
        var renderer = new UiRenderer(new RecordingSink());
        var progress = (Progress)renderer.Render(Node("""{ "t": "Progress", "p": { "value": 0.25, "height": 4 } }"""), null);
        var window = new Window { Width = 300, Height = 100, Content = new StackPanel { Children = { progress } } };
        window.Show();
        Frames.Pump();

        var track = progress.GetVisualDescendants().OfType<Control>().Single(c => c.Name == Progress.TrackPart);
        Assert.True(double.IsNaN(progress.Height));
        Assert.Equal(4, track.Bounds.Height);
        Assert.Equal(4, progress.Bounds.Height);

        // Removing height restores Arc's default track height (7px) instead of staying clipped at 4px.
        renderer.Render(Node("""{ "t": "Progress", "p": { "value": 0.25 } }"""), progress);
        Frames.Pump();
        Assert.Equal(7, track.Bounds.Height);
        Assert.Equal(7, progress.Bounds.Height);

        // With a label, numeric height thins only the track so the label above it is not clipped.
        renderer.Render(Node("""{ "t": "Progress", "p": { "value": 0.25, "label": "5h", "height": 4 } }"""), progress);
        Frames.Pump();
        Assert.Equal(4, track.Bounds.Height);
        Assert.True(progress.Bounds.Height > track.Bounds.Height);
        window.Close();
    }

    private sealed class RecordingSurface : IPluginSurface
    {
        public List<JsonNode?> Trees { get; } = [];
        public void Update(JsonNode? tree) => Trees.Add(tree);
    }

    [AvaloniaFact]
    public void Workbench_RendersOnlyTheLatestTree_WhenSeveralWait()
    {
        var workbench = AppHost.Get<PluginWorkbench>();
        var surface = new RecordingSurface();
        workbench.Attach("test.coalesce", "v1", surface);
        try
        {
            workbench.PostTree("test.coalesce", "v1", Node("""{ "n": 1 }"""));
            workbench.PostTree("test.coalesce", "v1", Node("""{ "n": 2 }"""));
            workbench.PostTree("test.coalesce", "v1", Node("""{ "n": 3 }"""));
            Frames.Pump();
            Assert.Equal(["""{"n":3}"""], surface.Trees.Select(t => t!.ToJsonString()));

            // Once that render ran, a new tree gets a render of its own.
            workbench.PostTree("test.coalesce", "v1", Node("""{ "n": 4 }"""));
            Frames.Pump();
            Assert.Equal(2, surface.Trees.Count);
        }
        finally
        {
            workbench.Detach("test.coalesce", "v1", surface);
        }
    }

    private const string CounterPlugin = """
        import { commands, indicators, ui, views } from 'octopus';
        export function activate(ctx) {
          let count = 0;
          ctx.subscriptions.push(views.register('test.counter.main', {
            open: view => ({
              render: () => ui.column({ gap: 2 }, [
                ui.text(`count ${count}`),
                ui.button({ label: 'Add', onClick: () => { count++; view.invalidate(); view.setTitle(`Counter ${count}`); } }),
              ]),
              getState: () => ({ count }),
            }),
          }));
          const indicator = indicators.create('test.counter.status');
          indicator.update({ text: 'ready', level: 'warning' });
          ctx.subscriptions.push(indicator);
        }
        """;

    private static void WritePackage(string id, string main, string contributes, string version = "1.0.0", string activation = "[]")
    {
        var directory = AppHost.Get<PluginPaths>().PackageDirectoryOf(id);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "plugin.json"), $$"""
            { "schema": 1, "id": "{{id}}", "name": "{{id}}", "version": "{{version}}", "engines": { "api": 0 }, "main": "main.js",
              "activation": {{activation}}, "contributes": {{contributes}} }
            """);
        File.WriteAllText(Path.Combine(directory, "main.js"), main);
    }

    private static void EnablePackage(string id, bool enabled = true, string version = "1.0.0") =>
        AppHost.Get<IPluginStateStore>().Update(d => d.Plugins[id] = new PluginRecord { Enabled = enabled, Source = PluginSource.File, Version = version });

    private static async Task<(PluginManager Manager, Project Project)> InstallAsync(string id, string main, string contributes)
    {
        WritePackage(id, main, contributes);
        EnablePackage(id);
        var manager = AppHost.Get<PluginManager>();
        await manager.StartAsync();
        var project = AppHost.Get<IProjectService>().AddProject(Directory.CreateTempSubdirectory("octopus-plugin-project-").FullName);
        return (manager, project);
    }

    [AvaloniaFact]
    public async Task ViewTab_Opens_Renders_HandlesClicks_AndKeepsItsState()
    {
        var (_, project) = await InstallAsync("test.counter", CounterPlugin, """
            { "views": [ { "id": "test.counter.main", "title": "Counter", "launcher": true, "singleton": "project" } ],
              "indicators": [ { "id": "test.counter.status", "title": "Status" } ] }
            """);
        var workbench = AppHost.Get<PluginWorkbench>();
        var (host, view) = workbench.FindView("test.counter.main")!.Value;
        var item = workbench.OpenView(host, view)!;
        // A project singleton: opening it again shows the same tab.
        Assert.Same(item, workbench.OpenView(host, view));
        Assert.Contains(workbench.LauncherViews, v => v.View.Id == "test.counter.main");

        await using var window = new ViewTabWindow(project, item);
        var tab = window.Tab;
        window.Show();
        Assert.True(Frames.Until(() => tab.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text == "count 0")), "The view did not render.");

        tab.GetLogicalDescendants().OfType<TKCode.Arc.Button>().Single(b => Equals(b.Content, "Add"))
            .RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        Assert.True(Frames.Until(() => tab.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text == "count 1")), "The click did not re-render.");
        Assert.True(Frames.Until(() => item.Title == "Counter 1"), "setTitle did not reach the tab.");

        // The indicator the plugin created is in the strip with its text.
        var indicators = AppHost.Get<PluginIndicators>();
        Assert.True(Frames.Until(() => indicators.Items.Any(i => i.Id == "test.counter.status" && i.Text == "ready")));

        await tab.CloseAsync();
        Assert.Equal(new PluginViewState(host.Id, """{"count":1}"""), item.PluginViewState);
    }

    [AvaloniaFact]
    public async Task ViewTab_WithoutItsPlugin_SaysSo()
    {
        var project = AppHost.Get<IProjectService>().AddProject(Directory.CreateTempSubdirectory("octopus-plugin-project-").FullName);
        await AppHost.Get<PluginManager>().StartAsync();
        var item = new ProjectItem { Kind = ProjectItemKind.Plugin, ViewId = "gone.view", Title = "Gone" };
        AppHost.Get<IProjectService>().AddItem(project, item);
        await using var window = new ViewTabWindow(project, item);
        var tab = window.Tab;
        window.Show();
        Assert.True(Frames.Until(() => tab.GetLogicalDescendants().OfType<EmptyState>().Any()));
    }

    private static string CountingViewPlugin(string viewId, string marker) => $$"""
        import { ui, views } from 'octopus';
        export function activate(ctx) {
          let opens = 0;
          ctx.subscriptions.push(views.register('{{viewId}}', {
            open: () => {
              opens++;
              return { render: () => ui.text(`{{marker}} ${opens}`) };
            },
          }));
        }
        """;

    private static string StatefulViewPlugin(string viewId, string label, bool savesState = true) => $$"""
        import { ui, views } from 'octopus';
        export function activate(ctx) {
          let opens = 0;
          ctx.subscriptions.push(views.register('{{viewId}}', {
            open(view) {
              const text = `{{label}} ${++opens}: ${view.state?.marker ?? 'empty'}`;
              return {
                render: () => ui.column({}, [ui.text(text), ui.button({ label: 'Save state', onClick: () => {
                  view.saveState();
                  console.log('{{label}} sent state');
                } })]),
                getState: () => {{(savesState ? $"({{ marker: '{label} saved' }})" : "null")}},
              };
            },
          }));
        }
        """;

    private const string PluginGate = """
        function waitForRelease(marker) {
          return new Promise(resolve => {
            const listener = env.onDidChangeLanguage(value => {
              if (value === marker) { listener.dispose(); resolve(); }
            });
            console.log(marker);
          });
        }
        """;

    private static async Task WaitForLogAsync(PluginHost host, string marker)
    {
        var logged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnLogged(object? sender, PluginLogEntry entry)
        {
            if (entry.Text == marker) logged.TrySetResult();
        }

        host.Logged += OnLogged;
        try
        {
            if (!host.Log.Any(entry => entry.Text == marker))
                await logged.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            host.Logged -= OnLogged;
        }
    }

    private sealed class ViewTabWindow(Project project, ProjectItem item) : IAsyncDisposable
    {
        private readonly Window _window = new() { Width = 800, Height = 600 };

        public PluginViewTab Tab { get; } = new(project, item, AppHost.Get<PluginWorkbench>(), AppHost.Get<IProjectService>());

        public void Show()
        {
            _window.Content = Tab;
            _window.Show();
        }

        public async ValueTask DisposeAsync()
        {
            await Tab.CloseAsync();
            _window.Close();
        }
    }

    private static string ViewContribution(string viewId) => $$"""
        { "views": [ { "id": "{{viewId}}", "title": "{{viewId}}", "launcher": true, "singleton": "app", "restore": true } ] }
        """;

    private static ProjectItem AddRestoredViewItem(Project project, string viewId)
    {
        var item = new ProjectItem { Kind = ProjectItemKind.Plugin, ViewId = viewId, Title = viewId };
        AppHost.Get<IProjectService>().AddItem(project, item);
        return item;
    }

    [AvaloniaFact]
    public async Task ViewTab_AttachedBeforeStartup_OpensDiscoveredLazyProviderExactlyOnce()
    {
        const string unrelatedId = "test.restore.unrelated";
        const string unrelatedView = "test.restore.unrelated.main";
        const string pluginId = "test.restore.lazy";
        const string viewId = "test.restore.lazy.main";
        WritePackage(unrelatedId, CountingViewPlugin(unrelatedView, "unrelated opened"), ViewContribution(unrelatedView));
        EnablePackage(unrelatedId);
        var manager = AppHost.Get<PluginManager>();
        var project = AppHost.Get<IProjectService>().AddProject(Directory.CreateTempSubdirectory("octopus-plugin-project-").FullName);
        var item = AddRestoredViewItem(project, viewId);
        await using var window = new ViewTabWindow(project, item);
        var tab = window.Tab;
        window.Show();
        Assert.True(Frames.Until(() => tab.GetLogicalDescendants().OfType<EmptyState>().Any()), "The restored tab did not reach its initial unavailable state.");

        await manager.StartAsync();
        Frames.Pump();
        Assert.Null(manager.Find(pluginId));
        Assert.Equal(PluginHostState.Inactive, manager.Find(unrelatedId)?.State);
        Assert.DoesNotContain(tab.GetLogicalDescendants().OfType<TextBlock>(), t => t.Text?.StartsWith("unrelated opened") == true);

        WritePackage(pluginId, CountingViewPlugin(viewId, "restored opened"), ViewContribution(viewId));
        EnablePackage(pluginId);
        await manager.StartAsync();

        Assert.True(Frames.Until(() => tab.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text == "restored opened 1")), "The restored view did not open when its lazy provider was discovered.");
        Assert.Equal(PluginHostState.Running, manager.Find(pluginId)?.State);
        Assert.Equal(PluginHostState.Inactive, manager.Find(unrelatedId)?.State);
        Assert.Single(tab.GetLogicalDescendants().OfType<TextBlock>(), t => t.Text?.StartsWith("restored opened") == true);
        Assert.DoesNotContain(tab.GetLogicalDescendants().OfType<TextBlock>(), t => t.Text == "restored opened 2");
    }

    [AvaloniaFact]
    public async Task ViewTab_StartupProvider_WaitsForActivationAfterRegistration()
    {
        const string pluginId = "test.restore.startup";
        const string viewId = "test.restore.startup.main";
        WritePackage(pluginId, $$"""
            import { commands, env, ui, views } from 'octopus';
            {{PluginGate}}
            export async function activate(ctx) {
              let ready = false;
              let opens = 0;
              ctx.subscriptions.push(commands.register('{{pluginId}}.ready', () => true));
              ctx.subscriptions.push(views.register('{{viewId}}', {
                open() {
                  console.log('startup opened ' + (++opens));
                  if (!ready) throw new Error('opened before activation completed');
                  return { render: () => ui.text('startup ready') };
                },
              }));
              await waitForRelease('startup-release');
              ready = await commands.execute('{{pluginId}}.ready');
            }
            """, $$"""
            { "views": [{ "id": "{{viewId}}", "title": "Startup" }],
              "commands": [{ "id": "{{pluginId}}.ready", "title": "Ready" }] }
            """, activation: "[\"onStartup\"]");
        EnablePackage(pluginId);
        var manager = AppHost.Get<PluginManager>();
        var project = AppHost.Get<IProjectService>().AddProject(Directory.CreateTempSubdirectory("octopus-plugin-project-").FullName);
        var item = AddRestoredViewItem(project, viewId);
        await using var window = new ViewTabWindow(project, item);
        var tab = window.Tab;
        var startup = manager.StartAsync();
        var host = manager.Find(pluginId)!;
        try
        {
            await WaitForLogAsync(host, "startup-release");
            window.Show();
            Assert.Equal("true", await host.InvokeAsync($"command:{pluginId}.ready"));
            Frames.Pump();
            Assert.IsType<Skeleton>(Assert.IsType<Border>(tab.Content).Child);
            Assert.DoesNotContain(host.Log, entry => entry.Text.StartsWith("startup opened "));
        }
        finally
        {
            host.Emit("env.language", JsonValue.Create("startup-release"));
            await startup.WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.True(Frames.Until(() => tab.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text == "startup ready")));
        Assert.Equal("startup opened 1", Assert.Single(host.Log, entry => entry.Text.StartsWith("startup opened ")).Text);
    }

    [AvaloniaFact]
    public async Task ViewTab_OpensWhenItsProviderRegistersAfterActivation()
    {
        const string pluginId = "test.restore.late";
        const string viewId = "test.restore.late.main";
        WritePackage(pluginId, $$"""
            import { env, ui, views } from 'octopus';
            {{PluginGate}}
            export function activate(ctx) {
              waitForRelease('publish-view').then(() => {
                ctx.subscriptions.push(views.register('{{viewId}}', {
                  open: () => ({ render: () => ui.text('late provider opened') }),
                }));
              });
            }
            """, ViewContribution(viewId), activation: "[\"onStartup\"]");
        EnablePackage(pluginId);
        var manager = AppHost.Get<PluginManager>();
        var project = AppHost.Get<IProjectService>().AddProject(Directory.CreateTempSubdirectory("octopus-plugin-project-").FullName);
        await using var window = new ViewTabWindow(project, AddRestoredViewItem(project, viewId));
        window.Show();
        await manager.StartAsync();

        var host = manager.Find(pluginId)!;
        Assert.True(Frames.Until(() => window.Tab.GetLogicalDescendants().OfType<Alert>().Any()), "The tab did not reach the missing-provider state.");
        Assert.DoesNotContain(("view", viewId), host.Providers);
        host.Emit("env.language", JsonValue.Create("publish-view"));

        Assert.True(Frames.Until(() => window.Tab.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text == "late provider opened")));
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ViewTab_RecoversWhenOpeningProviderDisappearsAndRegistersAgain(bool registerBeforeError)
    {
        const string pluginId = "test.restore.provider-race";
        const string viewId = "test.restore.provider-race.main";
        WritePackage(pluginId, $$"""
            import { OctopusError, env, ui, views } from 'octopus';
            {{PluginGate}}
            export function activate(ctx) {
              const publishReplacement = () => ctx.subscriptions.push(views.register('{{viewId}}', {
                open: () => ({ render: () => ui.text('replacement provider opened') }),
              }));
              const first = views.register('{{viewId}}', {
                open: () => {
                  first.dispose();
                  if ({{(registerBeforeError ? "true" : "false")}}) publishReplacement();
                  throw new OctopusError('NotFound', 'View provider disappeared');
                },
              });
              if (!{{(registerBeforeError ? "true" : "false")}}) waitForRelease('publish-replacement').then(publishReplacement);
            }
            """, ViewContribution(viewId), activation: "[\"onStartup\"]");
        EnablePackage(pluginId);
        var manager = AppHost.Get<PluginManager>();
        var project = AppHost.Get<IProjectService>().AddProject(Directory.CreateTempSubdirectory("octopus-plugin-project-").FullName);
        await using var window = new ViewTabWindow(project, AddRestoredViewItem(project, viewId));
        window.Show();
        await manager.StartAsync();

        if (!registerBeforeError)
        {
            var host = manager.Find(pluginId)!;
            Assert.True(Frames.Until(() => window.Tab.GetLogicalDescendants().OfType<Alert>().Any()));
            Assert.DoesNotContain(("view", viewId), host.Providers);
            host.Emit("env.language", JsonValue.Create("publish-replacement"));
        }

        Assert.True(Frames.Until(() => window.Tab.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text == "replacement provider opened")));
    }

    [AvaloniaFact]
    public async Task ViewTab_ContributionMovesToAnotherPlugin_KeepsSavedStateWithItsOrigin()
    {
        const string firstId = "test.restore.move";
        const string secondId = "test.restore.move.inner";
        const string viewId = "test.restore.move.inner.main";
        WritePackage(firstId, StatefulViewPlugin(viewId, "first"), ViewContribution(viewId));
        WritePackage(secondId, StatefulViewPlugin(viewId, "second", savesState: false), ViewContribution(viewId));
        EnablePackage(firstId);
        EnablePackage(secondId, enabled: false);
        var manager = AppHost.Get<PluginManager>();
        var project = AppHost.Get<IProjectService>().AddProject(Directory.CreateTempSubdirectory("octopus-plugin-project-").FullName);
        var item = AddRestoredViewItem(project, viewId);
        await using var window = new ViewTabWindow(project, item);
        var tab = window.Tab;
        window.Show();
        await manager.StartAsync();
        Assert.True(Frames.Until(() => tab.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text == "first 1: empty")), "The first owner did not open.");
        tab.GetLogicalDescendants().OfType<TKCode.Arc.Button>().Single(b => Equals(b.Content, "Save state"))
            .RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        var saved = new PluginViewState(firstId, """{"marker":"first saved"}""");
        Assert.True(Frames.Until(() => item.PluginViewState == saved), "The first owner did not save its state.");

        await manager.SetEnabledAsync(firstId, false);
        await manager.SetEnabledAsync(secondId, true);

        Assert.True(Frames.Until(() => tab.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text?.StartsWith("second ") == true)), "The moved contribution did not open its new owner.");
        Assert.Equal("second 1: empty", Assert.Single(tab.GetLogicalDescendants().OfType<TextBlock>()).Text);
        Assert.Null(manager.Find(firstId));
        var second = Assert.IsType<PluginHost>(manager.Find(secondId));
        Assert.Equal(PluginHostState.Running, second.State);
        tab.GetLogicalDescendants().OfType<TKCode.Arc.Button>().Single(b => Equals(b.Content, "Save state"))
            .RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        await WaitForLogAsync(second, "second sent state");
        Frames.Pump();
        Assert.Equal(saved, item.PluginViewState);

        await tab.RestartAsync();
        Assert.Contains(tab.GetLogicalDescendants().OfType<TextBlock>(), t => t.Text == "second 2: empty");

        await manager.SetEnabledAsync(secondId, false);
        await manager.SetEnabledAsync(firstId, true);
        Assert.True(Frames.Until(() => tab.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text == "first 1: first saved")), "The original owner did not recover its saved state.");
    }

    [AvaloniaFact]
    public async Task ViewTab_SamePackage_RestoresStateAfterReloadAndDiskRoundTrip()
    {
        const string pluginId = "test.restore.replace";
        const string viewId = "test.restore.replace.main";
        var (manager, project) = await InstallAsync(pluginId, StatefulViewPlugin(viewId, "original"), ViewContribution(viewId));
        var workbench = AppHost.Get<PluginWorkbench>();
        var (owner, view) = workbench.FindView(viewId)!.Value;
        var item = workbench.OpenView(owner, view, Node("""{"marker":"launch option"}"""))!;
        await using var window = new ViewTabWindow(project, item);
        var tab = window.Tab;
        window.Show();
        Assert.True(Frames.Until(() => tab.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text == "original 1: launch option")));

        WritePackage(pluginId, StatefulViewPlugin(viewId, "replacement"), ViewContribution(viewId), version: "1.0.1");
        EnablePackage(pluginId, version: "1.0.1");
        await manager.ReloadAsync(pluginId);

        Assert.True(Frames.Until(() => tab.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text == "replacement 1: launch option")));
        Assert.NotSame(owner, manager.Find(pluginId));
        await tab.CloseAsync();
        var store = new JsonProjectStore(AppHost.Get<IAppPaths>());
        await store.SaveAsync(new ProjectsDocument { Projects = [project] });
        var restored = Assert.Single((await store.LoadAsync()).Projects);
        await using var restoredWindow = new ViewTabWindow(restored, Assert.Single(restored.Items));
        restoredWindow.Show();
        Assert.True(Frames.Until(() => restoredWindow.Tab.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text == "replacement 2: replacement saved")));
    }

    [AvaloniaFact]
    public async Task ViewTab_LegacyStateWithoutPackageOwner_OpensWithoutIt()
    {
        const string pluginId = "test.restore.legacy";
        const string viewId = "test.restore.legacy.main";
        var (_, project) = await InstallAsync(pluginId, StatefulViewPlugin(viewId, "legacy"), ViewContribution(viewId));
        var item = AddRestoredViewItem(project, viewId);
        item.ViewState = """{"marker":"legacy fixture"}""";
        await using var window = new ViewTabWindow(project, item);
        window.Show();

        Assert.True(Frames.Until(() => window.Tab.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text?.StartsWith("legacy ") == true)));
        Assert.Equal("legacy 1: empty", Assert.Single(window.Tab.GetLogicalDescendants().OfType<TextBlock>()).Text);
    }

    [AvaloniaFact]
    public async Task ViewTab_CrashedOwner_ReopensAfterTheSameHostRestarts()
    {
        const string pluginId = "test.restore.crash";
        const string viewId = "test.restore.crash.main";
        WritePackage(pluginId, CountingViewPlugin(viewId, "before crash"), ViewContribution(viewId));
        EnablePackage(pluginId);
        var manager = AppHost.Get<PluginManager>();
        await manager.StartAsync();
        var host = manager.Find(pluginId)!;
        var project = AppHost.Get<IProjectService>().AddProject(Directory.CreateTempSubdirectory("octopus-plugin-project-").FullName);
        await using var window = new ViewTabWindow(project, AddRestoredViewItem(project, viewId));
        window.Show();
        Assert.True(Frames.Until(() => window.Tab.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text == "before crash 1")));

        WritePackage(pluginId, CountingViewPlugin(viewId, "after crash"), ViewContribution(viewId));
        ((IPluginRuntimeSink)host).OnFault(new PluginFault(PluginFaultKind.Internal, "test crash"));

        Assert.True(Frames.Until(() => window.Tab.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text == "after crash 1")));
        Assert.Same(host, manager.Find(pluginId));
    }

    [AvaloniaFact]
    public async Task ViewTab_ChangesOwnerOnlyAfterTheOpenViewCloses()
    {
        const string firstId = "test.restore.closing";
        const string secondId = "test.restore.closing.next";
        const string viewId = "test.restore.closing.next.main";
        WritePackage(firstId, $$"""
            import { env, ui, views } from 'octopus';
            {{PluginGate}}
            export function activate(ctx) {
              ctx.subscriptions.push(views.register('{{viewId}}', {
                open: () => ({
                  render: () => ui.text('first view open'),
                  dispose: () => waitForRelease('view-close-release'),
                }),
              }));
            }
            export async function deactivate() { await waitForRelease('retire-release'); }
            """, ViewContribution(viewId));
        WritePackage(secondId, CountingViewPlugin(viewId, "next view open"), ViewContribution(viewId), activation: "[\"onStartup\"]");
        EnablePackage(firstId);
        EnablePackage(secondId, enabled: false);
        var manager = AppHost.Get<PluginManager>();
        await manager.StartAsync();
        var oldHost = manager.Find(firstId)!;
        var project = AppHost.Get<IProjectService>().AddProject(Directory.CreateTempSubdirectory("octopus-plugin-project-").FullName);
        await using var window = new ViewTabWindow(project, AddRestoredViewItem(project, viewId));
        window.Show();
        Assert.True(Frames.Until(() => window.Tab.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text == "first view open")));

        try
        {
            await manager.SetEnabledAsync(firstId, false);
            await WaitForLogAsync(oldHost, "retire-release");
            await manager.SetEnabledAsync(secondId, true);
            await WaitForLogAsync(oldHost, "view-close-release");
            Frames.Pump();
            Assert.IsType<Skeleton>(Assert.IsType<Border>(window.Tab.Content).Child);

            oldHost.Emit("env.language", JsonValue.Create("view-close-release"));
            Assert.True(Frames.Until(() => window.Tab.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text == "next view open 1")));
        }
        finally
        {
            oldHost.Emit("env.language", JsonValue.Create("view-close-release"));
            oldHost.Emit("env.language", JsonValue.Create("retire-release"));
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ViewTab_OwnerChangesDuringOpen_OpensReplacement(bool fail)
    {
        const string firstId = "test.restore.pending";
        const string secondId = "test.restore.pending.next";
        const string viewId = "test.restore.pending.next.main";
        WritePackage(firstId, $$"""
            import { env, ui, views } from 'octopus';
            {{PluginGate}}
            export function activate(ctx) {
              ctx.subscriptions.push(views.register('{{viewId}}', {
                async open() {
                  await waitForRelease('open-release');
                  {{(fail ? "throw new Error('old owner failed');" : "")}}
                  return { render: () => ui.text('old owner opened'), dispose: () => console.log('old view closed') };
                },
              }));
            }
            export async function deactivate() { await waitForRelease('retire-release'); }
            """, ViewContribution(viewId));
        WritePackage(secondId, CountingViewPlugin(viewId, "new owner opened"), ViewContribution(viewId), activation: "[\"onStartup\"]");
        EnablePackage(firstId);
        EnablePackage(secondId, enabled: false);
        var manager = AppHost.Get<PluginManager>();
        await manager.StartAsync();
        var oldHost = manager.Find(firstId)!;
        var project = AppHost.Get<IProjectService>().AddProject(Directory.CreateTempSubdirectory("octopus-plugin-project-").FullName);
        await using var window = new ViewTabWindow(project, AddRestoredViewItem(project, viewId));
        var firstOpen = window.Tab.RestartAsync();
        window.Show();
        try
        {
            await WaitForLogAsync(oldHost, "open-release");
            await manager.SetEnabledAsync(firstId, false);
            await WaitForLogAsync(oldHost, "retire-release");
            await manager.SetEnabledAsync(secondId, true);
            Frames.Pump();
            Assert.False(firstOpen.IsCompleted);

            oldHost.Emit("env.language", JsonValue.Create("open-release"));
            await firstOpen;
            Assert.DoesNotContain(window.Tab.GetLogicalDescendants().OfType<TextBlock>(), t => t.Text == "old owner opened");
            if (!fail) await WaitForLogAsync(oldHost, "old view closed");
            Assert.True(Frames.Until(() => window.Tab.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text == "new owner opened 1")));
        }
        finally
        {
            oldHost.Emit("env.language", JsonValue.Create("open-release"));
            oldHost.Emit("env.language", JsonValue.Create("retire-release"));
            await firstOpen;
        }
    }

    [AvaloniaFact]
    public async Task ViewTab_OpenFailure_DetachesSurfaceAndIgnoresUnrelatedRegistration()
    {
        const string pluginId = "test.restore.openfail";
        const string viewId = "test.restore.openfail.main";
        WritePackage(pluginId, $$"""
            import { commands, views } from 'octopus';
            export function activate(ctx) {
              let failedView;
              ctx.subscriptions.push(views.register('{{viewId}}', {
                open(view) {
                  failedView = view;
                  console.log('attempted open');
                  throw new Error('open failed');
                },
              }));
              ctx.subscriptions.push(commands.register('{{pluginId}}.chrome', () => failedView.setTitle('stale title')));
              ctx.subscriptions.push(commands.register('{{pluginId}}.register', () => {
                ctx.subscriptions.push(commands.register('{{pluginId}}.unrelated', () => {}));
              }));
            }
            """, $$"""
            { "views": [{ "id": "{{viewId}}", "title": "Open failure" }], "commands": [
              { "id": "{{pluginId}}.chrome", "title": "Chrome" }, { "id": "{{pluginId}}.register", "title": "Register" },
              { "id": "{{pluginId}}.unrelated", "title": "Unrelated" }] }
            """);
        EnablePackage(pluginId);
        var manager = AppHost.Get<PluginManager>();
        await manager.StartAsync();
        var project = AppHost.Get<IProjectService>().AddProject(Directory.CreateTempSubdirectory("octopus-plugin-project-").FullName);
        var item = AddRestoredViewItem(project, viewId);
        await using var window = new ViewTabWindow(project, item);
        window.Show();
        Assert.True(Frames.Until(() => window.Tab.GetLogicalDescendants().OfType<Alert>().Any()));
        var border = Assert.IsType<Border>(window.Tab.Content);
        var error = border.Child;

        await manager.ExecuteCommandAsync($"{pluginId}.chrome");
        await manager.ExecuteCommandAsync($"{pluginId}.register");
        Frames.Pump();

        Assert.Multiple(
            () => Assert.Equal(viewId, item.Title),
            () => Assert.Same(error, border.Child),
            () => Assert.Single(manager.Find(pluginId)!.Log, entry => entry.Text == "attempted open"));
    }

    [AvaloniaFact]
    public async Task ViewTab_ClosedDuringOpenFailure_StaysEmpty()
    {
        const string pluginId = "test.restore.closing";
        const string viewId = "test.restore.closing.main";
        WritePackage(pluginId, $$"""
            import { env, views } from 'octopus';
            {{PluginGate}}
            export function activate(ctx) {
              ctx.subscriptions.push(views.register('{{viewId}}', {
                async open(view) {
                  await waitForRelease('fail-open');
                  view.setTitle('stale title');
                  throw new Error('open failed after close');
                },
              }));
            }
            """, ViewContribution(viewId));
        EnablePackage(pluginId);
        var manager = AppHost.Get<PluginManager>();
        await manager.StartAsync();
        var host = manager.Find(pluginId)!;
        var project = AppHost.Get<IProjectService>().AddProject(Directory.CreateTempSubdirectory("octopus-plugin-project-").FullName);
        var item = AddRestoredViewItem(project, viewId);
        await using var window = new ViewTabWindow(project, item);
        var open = window.Tab.RestartAsync();
        window.Show();
        try
        {
            await WaitForLogAsync(host, "fail-open");
            await window.Tab.CloseAsync();
        }
        finally
        {
            host.Emit("env.language", JsonValue.Create("fail-open"));
            await open;
        }
        Frames.Pump();

        Assert.Null(Assert.IsType<Border>(window.Tab.Content).Child);
        Assert.Equal(viewId, item.Title);
    }

    [AvaloniaFact]
    public async Task ViewTab_RetryAfterFailedHost_OpensReloadedInstanceOnlyOnce()
    {
        const string pluginId = "test.restore.retry";
        const string viewId = "test.restore.retry.main";
        WritePackage(pluginId, "export function activate() { throw new Error('initial failure'); }", ViewContribution(viewId));
        EnablePackage(pluginId);
        var manager = AppHost.Get<PluginManager>();
        await manager.StartAsync();
        var project = AppHost.Get<IProjectService>().AddProject(Directory.CreateTempSubdirectory("octopus-plugin-project-").FullName);
        var item = AddRestoredViewItem(project, viewId);
        await using var window = new ViewTabWindow(project, item);
        var tab = window.Tab;
        window.Show();
        var oldHost = manager.Find(pluginId)!;
        Assert.True(Frames.Until(() => oldHost.State == PluginHostState.Failed && tab.GetLogicalDescendants().OfType<TKCode.Arc.Button>().Any()), "The failed host did not show Retry.");

        WritePackage(pluginId, $$"""
            import { env, ui, views } from 'octopus';
            {{PluginGate}}
            export async function activate(ctx) {
              let count = 0;
              ctx.subscriptions.push(views.register('{{viewId}}', {
                open() {
                  const marker = 'retry-open:' + (++count);
                  console.log(marker);
                  return { render: () => ui.text(marker) };
                },
              }));
              await waitForRelease('retry-release');
            }
            """, ViewContribution(viewId));
        var retry = Assert.Single(tab.GetLogicalDescendants().OfType<TKCode.Arc.Button>());
        var foundReplacement = new TaskCompletionSource<PluginHost>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnHostChanged(object? sender, PluginHost host)
        {
            if (host.Id == pluginId && !ReferenceEquals(host, oldHost)) foundReplacement.TrySetResult(host);
        }

        manager.HostChanged += OnHostChanged;
        PluginHost replacement;
        try
        {
            retry.RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            replacement = await foundReplacement.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            manager.HostChanged -= OnHostChanged;
        }
        try
        {
            await WaitForLogAsync(replacement, "retry-release");
        }
        finally
        {
            replacement.Emit("env.language", JsonValue.Create("retry-release"));
        }

        Assert.True(Frames.Until(() => tab.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text == "retry-open:1")));
        Assert.Equal("retry-open:1", Assert.Single(replacement.Log, entry => entry.Text.StartsWith("retry-open:")).Text);
    }

    [AvaloniaFact]
    public async Task ViewTab_AttachedBeforeStartup_KeepsDisabledProviderUnavailable()
    {
        const string pluginId = "test.restore.disabled";
        const string viewId = "test.restore.disabled.main";
        WritePackage(pluginId, CountingViewPlugin(viewId, "disabled opened"), ViewContribution(viewId));
        EnablePackage(pluginId, enabled: false);
        var manager = AppHost.Get<PluginManager>();
        var project = AppHost.Get<IProjectService>().AddProject(Directory.CreateTempSubdirectory("octopus-plugin-project-").FullName);
        var item = AddRestoredViewItem(project, viewId);
        await using var window = new ViewTabWindow(project, item);
        var tab = window.Tab;
        window.Show();
        Assert.True(Frames.Until(() => tab.GetLogicalDescendants().OfType<EmptyState>().Any()));

        await manager.StartAsync();
        Frames.Pump();

        Assert.Null(manager.Find(pluginId));
        Assert.Contains(tab.GetLogicalDescendants().OfType<EmptyState>(), e => e.Description?.Contains(viewId) == true);
        Assert.DoesNotContain(tab.GetLogicalDescendants().OfType<TextBlock>(), t => t.Text?.StartsWith("disabled opened") == true);
    }

    [AvaloniaFact]
    public async Task ViewTab_ClosedBeforeProviderAppears_DoesNotOpenIt()
    {
        const string pluginId = "test.restore.closed";
        const string viewId = "test.restore.closed.main";
        WritePackage(pluginId, CountingViewPlugin(viewId, "closed opened"), ViewContribution(viewId));
        EnablePackage(pluginId);
        var manager = AppHost.Get<PluginManager>();
        var project = AppHost.Get<IProjectService>().AddProject(Directory.CreateTempSubdirectory("octopus-plugin-project-").FullName);
        var item = AddRestoredViewItem(project, viewId);
        await using var window = new ViewTabWindow(project, item);
        var tab = window.Tab;
        window.Show();
        Assert.True(Frames.Until(() => tab.GetLogicalDescendants().OfType<EmptyState>().Any()));

        await tab.CloseAsync();
        await manager.StartAsync();
        Frames.Pump();

        Assert.Equal(PluginHostState.Inactive, manager.Find(pluginId)?.State);
        Assert.DoesNotContain(tab.GetLogicalDescendants().OfType<TextBlock>(), t => t.Text?.StartsWith("closed opened") == true);
    }

    [AvaloniaFact]
    public async Task Themes_ApplyTheChosenColors_AndRefuseUnreadableOnes()
    {
        var (_, _) = await InstallAsync("test.theme", "export function activate() {}", """
            { "themes": [
                { "id": "test.theme.red", "label": "Red", "appearance": "light", "path": "red.json" },
                { "id": "test.theme.bad", "label": "Bad", "appearance": "light", "path": "bad.json" } ] }
            """);
        var directory = AppHost.Get<PluginPaths>().PackageDirectoryOf("test.theme");
        File.WriteAllText(Path.Combine(directory, "red.json"), """{ "schema": 1, "colors": { "Background": "#fff0f0", "Surface": "#ffe0e0" } }""");
        File.WriteAllText(Path.Combine(directory, "bad.json"), """{ "schema": 1, "colors": { "Foreground": "#fefefe", "Background": "#ffffff" } }""");
        AppHost.Get<Octopus.Plugins.Catalog.IPluginCatalog>().Refresh();
        var themes = AppHost.Get<PluginThemes>();
        ArcTheme.Apply(b => b.Appearance(ArcAppearance.Light));

        themes.Choose(ThemeAppearance.Light, "test.theme/test.theme.red");
        themes.Apply();
        Assert.Null(themes.Problem);
        Assert.Equal(Avalonia.Media.Color.Parse("#fff0f0"), Token(ArcDesignTokenKind.Background));

        themes.Choose(ThemeAppearance.Light, "test.theme/test.theme.bad");
        themes.Apply();
        Assert.NotNull(themes.Problem);
        // Refused: the previous colors stay.
        Assert.Equal(Avalonia.Media.Color.Parse("#fff0f0"), Token(ArcDesignTokenKind.Background));

        themes.Choose(ThemeAppearance.Light, null);
        themes.Apply();
        Assert.NotEqual(Avalonia.Media.Color.Parse("#fff0f0"), Token(ArcDesignTokenKind.Background));
    }

    [AvaloniaFact]
    public async Task Themes_ApplyLiquidGlass_ConvertsAlphaHex_AndSyncsTerminalOpacity()
    {
        var (_, _) = await InstallAsync("test.glass", "export function activate() {}", """
            { "themes": [
                { "id": "test.glass.light", "label": "Glass Light", "appearance": "light", "path": "glass-light.json" } ] }
            """);
        var directory = AppHost.Get<PluginPaths>().PackageDirectoryOf("test.glass");
        File.WriteAllText(Path.Combine(directory, "glass-light.json"), """
            {
              "schema": 1,
              "appearance": "light",
              "corners": 0.95,
              "colors": { "Background": "#F8FAFED9", "Surface": "#FFFFFFCC", "Foreground": "#1D1D1F" },
              "workbench": {
                "window.background": "#00000000",
                "sideBar.background": "#FFFFFF54",
                "workspace.background": "#FFFFFF66",
                "capsule.background": "#FFFFFF24",
                "input.background": "#FFFFFF20",
                "settings.background": "#FFFFFF70"
              },
              "chrome": {
                "layout": "floating-islands",
                "islandMargin": 8,
                "islandRadius": 16,
                "composerRadius": 20
              },
              "effects": {
                "glass": {
                  "backdrop": "vibrancy",
                  "material": "liquid",
                  "tintOpacity": 0.58,
                  "workspaceOpacity": 0.80,
                  "terminalOpacity": 0.90,
                  "specularRim": { "enabled": true, "intensity": 0.78, "pointerFollow": true }
                }
              }
            }
            """);
        AppHost.Get<Octopus.Plugins.Catalog.IPluginCatalog>().Refresh();
        var themes = AppHost.Get<PluginThemes>();
        ArcTheme.Apply(b => b.Appearance(ArcAppearance.Light));

        PluginThemes.UpdateWindowGlassRuntime(nativeBackdropActive: true, windowActive: true, reduceTransparency: false, reduceMotion: false);
        themes.Choose(ThemeAppearance.Light, "test.glass/test.glass.light");
        themes.Apply();
        PluginThemes.UpdateWindowGlassRuntime(nativeBackdropActive: false, windowActive: true, reduceTransparency: false, reduceMotion: false);
        PluginThemes.UpdateWindowGlassRuntime(nativeBackdropActive: true, windowActive: true, reduceTransparency: false, reduceMotion: false);
        Assert.Null(themes.Problem);
        Assert.Equal(Avalonia.Media.Color.FromArgb(0xD9, 0xF8, 0xFA, 0xFE), Token(ArcDesignTokenKind.Background));
        Assert.NotNull(PluginThemes.CurrentGlass);
        Assert.Equal(0.90, Octopus.Terminal.Avalonia.TerminalPalettes.BackgroundOpacityFor(dark: false), 3);
        Assert.Equal(Avalonia.Media.Color.FromArgb(0, 0, 0, 0), ThemeResource("OctopusThemeWindowBackground"));
        Assert.Equal(Avalonia.Media.Color.FromArgb(0x54, 0xFF, 0xFF, 0xFF), ThemeResource("OctopusThemeSideBarBackground"));
        Assert.Equal(Avalonia.Media.Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF), ThemeResource("OctopusThemeWorkspaceBackground"));
        Assert.Equal(Avalonia.Media.Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF), ThemeResource("OctopusThemeCapsuleBackground"));
        Assert.Equal(new Avalonia.CornerRadius(16), Avalonia.Application.Current!.Resources["OctopusThemeIslandCornerRadius"]);
        Assert.Equal(new Avalonia.CornerRadius(20), Avalonia.Application.Current!.Resources["OctopusThemeComposerCornerRadius"]);
        var expectedTopInset = OperatingSystem.IsMacOS() ? 0 : 8;
        Assert.Equal(new Avalonia.Thickness(0, expectedTopInset, 14, 0), Avalonia.Application.Current!.Resources["OctopusThemeTopRightMargin"]);
        Assert.Equal(new Avalonia.Thickness(8, expectedTopInset, 0, 0), Avalonia.Application.Current!.Resources["OctopusThemeCollapsedLeadMargin"]);

        PluginThemes.UpdateWindowGlassRuntime(nativeBackdropActive: false, windowActive: true, reduceTransparency: false, reduceMotion: false);
        Assert.Equal(Avalonia.Media.Color.FromArgb(0x94, 0xFF, 0xFF, 0xFF), ThemeResource("OctopusThemeSideBarBackground"));
        Assert.Equal(Avalonia.Media.Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF), ThemeResource("OctopusThemeWorkspaceBackground"));
        Assert.Equal(Avalonia.Media.Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF), ThemeResource("OctopusThemeCapsuleBackground"));

        PluginThemes.UpdateWindowGlassRuntime(nativeBackdropActive: false, windowActive: true, reduceTransparency: true, reduceMotion: false);
        Assert.Equal(Avalonia.Media.Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF), ThemeResource("OctopusThemeInputBackground"));
        Assert.Equal(Avalonia.Media.Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF), ThemeResource("OctopusThemeSettingsBackground"));

        PluginThemes.UpdateWindowGlassRuntime(nativeBackdropActive: false, windowActive: true, reduceTransparency: false, reduceMotion: false);
        themes.Choose(ThemeAppearance.Light, null);
        themes.Apply();
        Assert.Null(PluginThemes.CurrentGlass);
        Assert.Equal(1.0, Octopus.Terminal.Avalonia.TerminalPalettes.BackgroundOpacityFor(dark: false), 3);
        Assert.Equal(new Avalonia.CornerRadius(0), Avalonia.Application.Current!.Resources["OctopusThemeIslandCornerRadius"]);
        Assert.Equal(new Avalonia.CornerRadius(10), Avalonia.Application.Current!.Resources["OctopusThemeComposerCornerRadius"]);
    }

    [AvaloniaFact]
    public async Task PluginsPage_RendersProposalBCards_AndSkillDialogView()
    {
        var json = """
        {
          "total": 2,
          "page": 1,
          "pageSize": 24,
          "items": [
            {
              "plugin": {
                "id": "cowork.device-login",
                "publisherSlug": "cowork",
                "publisherName": "CoWork",
                "publisherVerified": false,
                "name": "CoWork Device Login",
                "localizedNameZh": "CoWork 设备登录",
                "description": "Device login",
                "localizedDescriptionZh": "通过设备码登录一键配置客户端。",
                "category": "agent",
                "tags": ["auth", "cli"],
                "downloads": 1248,
                "featured": true,
                "latestVersion": "1.0.2",
                "updatedAt": "2026-11-25T00:00:00Z"
              },
              "latest": {
                "pluginId": "cowork.device-login",
                "version": "1.0.2",
                "apiVersion": 0,
                "permissions": ["net.hosts", "secrets"],
                "riskLevel": "high",
                "packageSize": 47104,
                "sha256": "abc",
                "downloadUrl": "https://example.test/cowork.octoplugin",
                "reviewStatus": "approved",
                "submittedAt": "2026-11-25T00:00:00Z",
                "publishedAt": "2026-11-25T00:00:00Z"
              }
            },
            {
              "plugin": {
                "id": "octopus.server-monitor",
                "publisherSlug": "octopus",
                "publisherName": "Octopus",
                "publisherVerified": true,
                "name": "Server Monitor",
                "localizedNameZh": "服务器监控",
                "description": "Live monitor",
                "localizedDescriptionZh": "实时监控服务器指标。",
                "category": "utility",
                "tags": ["monitor"],
                "icon": "lucide:activity",
                "downloads": 3890,
                "featured": true,
                "latestVersion": "1.0.0",
                "updatedAt": "2026-11-25T00:00:00Z"
              },
              "latest": {
                "pluginId": "octopus.server-monitor",
                "version": "1.0.0",
                "apiVersion": 0,
                "permissions": [],
                "riskLevel": "low",
                "packageSize": 38912,
                "sha256": "def",
                "downloadUrl": "https://example.test/monitor.octoplugin",
                "reviewStatus": "approved",
                "submittedAt": "2026-11-25T00:00:00Z",
                "publishedAt": "2026-11-25T00:00:00Z"
              }
            }
          ]
        }
        """;

        using var http = new System.Net.Http.HttpClient(new StubMarketHandler(json));
        var vm = new Octopus.App.Plugins.Settings.PluginsSettingsViewModel(
            AppHost.Get<Octopus.Plugins.Catalog.IPluginCatalog>(),
            AppHost.Get<IPluginStateStore>(),
            AppHost.Get<PluginManager>(),
            AppHost.Get<Octopus.Plugins.Packages.PluginInstaller>(),
            AppHost.Get<PluginPaths>(),
            AppHost.Get<IWindowAccessor>(),
            AppHost.Get<PluginThemes>(),
            AppHost.Get<Octopus.Plugins.Runtime.Modules.PluginConfigStore>(),
            new Octopus.Plugins.Marketplace.PluginMarketplaceClient(http),
            AppHost.Get<Octopus.Plugins.Skills.PluginSkillInstaller>(),
            AppHost.Get<ISettingsStore>(),
            AppHost.Get<IProjectService>());

        var page = new Octopus.App.Plugins.Settings.PluginsPageView { DataContext = vm };
        var window = new Window { Width = 960, Height = 720, Content = page };
        window.Show();
        Frames.Pump();

        // Top segmented control has Installed, Marketplace & Performance (Authoring Skill remains a standalone modal button).
        var tabControl = page.GetLogicalDescendants().OfType<SegmentedControl>().First();
        Assert.Equal(3, tabControl.Items.Count);

        vm.ActiveTab = "marketplace";
        await vm.RefreshMarketplaceCommand.ExecuteAsync(null);
        Frames.Pump();

        Assert.Equal(2, vm.MarketItems.Count);
        Assert.Equal(2, vm.FeaturedMarketItems.Count);
        Assert.True(vm.ShowFeaturedSection);

        // Filtering narrows items and hides Featured banner while filtering.
        vm.MarketCategory = "agent";
        Frames.Pump();
        Assert.Single(vm.MarketItems);
        Assert.False(vm.ShowFeaturedSection);
        vm.ResetMarketFiltersCommand.Execute(null);
        Assert.Equal(2, vm.MarketItems.Count);
        Assert.True(vm.ShowFeaturedSection);

        // Verify Skill modal view and Detail modal view instantiate & bind cleanly.
        var skillView = new Octopus.App.Plugins.Settings.PluginSkillDialogView { DataContext = vm };
        window.Content = skillView;
        Frames.Pump();
        Assert.Equal(4, vm.SelectedSkillTargetCount);
        vm.SkillTargets[0].IsSelected = false;
        Assert.Equal(3, vm.SelectedSkillTargetCount);

        var detailView = new Octopus.App.Plugins.Settings.MarketplacePluginDetailView { DataContext = vm.MarketItems[0] };
        window.Content = detailView;
        Frames.Pump();

        window.Close();
        vm.Dispose();
    }

    [AvaloniaFact]
    public async Task PluginRowView_ConstrainsLongDescriptionWithinSummaryColumn()
    {
        var paths = AppHost.Get<PluginPaths>();
        var dir = paths.PackageDirectoryOf("test.longdesc");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "plugin.json"), """
            {
              "schema": 1,
              "id": "test.longdesc",
              "name": "主题集",
              "description": "经典开发者主题（Catppuccin Mocha/Latte、Tokyo Night/Day、Dracula、Nord、Gruvbox Dark、Rosé Pine Dawn），完整覆盖界面、终端 ANSI 16 色、代码高亮与语义配色。",
              "version": "1.0.0",
              "engines": { "api": 0 },
              "main": "main.js"
            }
            """);
        File.WriteAllText(Path.Combine(dir, "main.js"), "export function activate() {}");
        AppHost.Get<IPluginStateStore>().Update(d => d.Plugins["test.longdesc"] = new PluginRecord { Enabled = false, Source = PluginSource.File, Version = "1.0.0" });
        AppHost.Get<Octopus.Plugins.Catalog.IPluginCatalog>().Refresh();

        using var http = new System.Net.Http.HttpClient(new StubMarketHandler("""{"total":0,"page":1,"pageSize":24,"items":[]}"""));
        var vm = new Octopus.App.Plugins.Settings.PluginsSettingsViewModel(
            AppHost.Get<Octopus.Plugins.Catalog.IPluginCatalog>(),
            AppHost.Get<IPluginStateStore>(),
            AppHost.Get<PluginManager>(),
            AppHost.Get<Octopus.Plugins.Packages.PluginInstaller>(),
            paths,
            AppHost.Get<IWindowAccessor>(),
            AppHost.Get<PluginThemes>(),
            AppHost.Get<Octopus.Plugins.Runtime.Modules.PluginConfigStore>(),
            new Octopus.Plugins.Marketplace.PluginMarketplaceClient(http),
            AppHost.Get<Octopus.Plugins.Skills.PluginSkillInstaller>(),
            AppHost.Get<ISettingsStore>(),
            AppHost.Get<IProjectService>());

        var rowVm = Assert.Single(vm.Installed, r => r.Id == "test.longdesc");
        var rowView = new Octopus.App.Plugins.Settings.PluginRowView { DataContext = rowVm };
        var window = new Window { Width = 760, Height = 200, Content = rowView };
        window.Show();
        Frames.Pump();

        var summaryButton = rowView.GetVisualDescendants().OfType<Avalonia.Controls.Button>().First(b => b.Classes.Contains("row"));
        var toggle = rowView.GetVisualDescendants().OfType<SegmentedControl>().First();
        var innerGrid = Assert.IsType<Grid>(summaryButton.Content);

        Assert.True(summaryButton.Bounds.Width > 0);
        Assert.True(innerGrid.Bounds.X >= 0, $"Inner summary grid shifted left off-bounds: X={innerGrid.Bounds.X}");
        Assert.True(innerGrid.Bounds.Width <= summaryButton.Bounds.Width + 0.5, $"Inner summary grid overflowed summary button: {innerGrid.Bounds.Width} > {summaryButton.Bounds.Width}");
        Assert.True(summaryButton.Bounds.Right <= toggle.Bounds.X + 0.5, $"Summary button overlapped enable toggle: {summaryButton.Bounds.Right} > {toggle.Bounds.X}");

        window.Close();
        vm.Dispose();
        await Task.CompletedTask;
    }

    [AvaloniaTheory]
    [InlineData(ArcAppearance.Light)]
    [InlineData(ArcAppearance.Dark)]
    public void MarketplaceSidebar_IconContainer_UsesSurfaceInsteadOfControlFill(ArcAppearance appearance)
    {
        ArcTheme.Apply(b => b.Appearance(appearance).Accent(ArcAccentPreset.Neutral));
        Octopus.App.Appearance.WorkbenchThemeResources.Apply(Application.Current, null);
        Frames.Pump();

        Assert.Equal(Token(ArcDesignTokenKind.Surface), ThemeResource("OctopusThemeInputBackground"));
        Assert.NotEqual(Token(ArcDesignTokenKind.ControlFill), ThemeResource("OctopusThemeInputBackground"));

        var marketplace = AppHost.Get<Octopus.App.Plugins.Marketplace.PluginMarketplaceViewModel>();
        var dummyEntry = new Octopus.Plugins.Marketplace.MarketplaceCatalogEntry(
            new Octopus.Plugins.Marketplace.MarketplacePluginSummary(
                Id: "test.sidebar.icon",
                PublisherSlug: "octopus",
                PublisherName: "Octopus",
                PublisherVerified: true,
                Name: "Sidebar Icon Test",
                LocalizedNameZh: null,
                Description: "Verifies icon container contrast",
                LocalizedDescriptionZh: null,
                Category: "utility",
                Tags: [],
                Icon: "zap",
                Homepage: null,
                License: "MIT",
                Downloads: 10,
                Featured: false,
                LatestVersion: "1.0.0",
                UpdatedAt: DateTime.UtcNow),
            new Octopus.Plugins.Marketplace.MarketplacePluginVersion(
                PluginId: "test.sidebar.icon",
                Version: "1.0.0",
                ApiVersion: 0,
                OctopusRange: null,
                Permissions: [],
                RiskLevel: "low",
                PackageSize: 1024,
                Sha256: new string('a', 64),
                DownloadUrl: "https://octoterm.si/plugins/test.sidebar.icon.zip",
                ReviewStatus: "approved",
                Changelog: null,
                SubmissionNotes: null,
                SubmittedAt: DateTime.UtcNow,
                PublishedAt: DateTime.UtcNow));
        var marketRow = new Octopus.App.Plugins.Settings.MarketplacePluginRowViewModel(dummyEntry, installedVersion: null, localIconBitmap: null);
        marketplace.Plugins.MarketItems.Add(marketRow);
        var sidebar = new Octopus.App.Plugins.Marketplace.PluginMarketplaceSidebarView { DataContext = marketplace };
        var window = new Window { Width = 320, Height = 640, Content = sidebar };
        window.Show();
        Frames.Pump();
        try
        {
            var iconContainers = sidebar.GetVisualDescendants()
                .OfType<Avalonia.Controls.Button>()
                .Where(b => b.Classes.Contains("ext-sidebar-row"))
                .Select(row => row.GetVisualDescendants().OfType<Border>()
                    .First(b => Math.Abs(b.Width - 28) < 0.1 && Math.Abs(b.Height - 28) < 0.1))
                .ToList();

            Assert.NotEmpty(iconContainers);
            var expectedBg = Token(ArcDesignTokenKind.Surface);
            var expectedBorder = Token(ArcDesignTokenKind.BorderSubtle);
            var expectedIconFg = Token(ArcDesignTokenKind.AccentStrong);
            Assert.NotEqual(expectedBg, expectedIconFg);

            foreach (var box in iconContainers)
            {
                var bg = Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(box.Background).Color;
                var border = Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(box.BorderBrush).Color;
                var icon = box.GetVisualDescendants().OfType<TKCode.Arc.Icons.Lucide.LucideIcon>().Single();
                var fg = Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(icon.Foreground).Color;
                Assert.Equal(expectedBg, bg);
                Assert.Equal(expectedBorder, border);
                Assert.Equal(expectedIconFg, fg);
                Assert.NotEqual(bg, fg);
            }
        }
        finally
        {
            window.Close();
            marketplace.Plugins.MarketItems.Remove(marketRow);
            Octopus.App.Appearance.WorkbenchThemeResources.Apply(Application.Current, null);
        }
    }

    [AvaloniaFact]
    public void Search_KeepsFocusAndTypedText_WhenOnlyItsValueChanges()
    {
        var renderer = new UiRenderer(new RecordingSink());
        JsonObject Search(string value) => Node($$"""
            { "t": "Search", "k": "search", "p": {
              "value": "{{value}}", "placeholder": "Search", "onChange": { "$h": "r/1:onChange" } } }
            """);
        var first = renderer.Render(Search(""), null);
        var window = new Window { Width = 320, Height = 80, Content = first };
        window.Show();
        Frames.Pump();

        var field = Assert.IsType<TKCode.Arc.SearchField>(first);
        field.Focus();
        Frames.Pump();
        field.Text = "ma";
        Assert.True(field.IsFocused);

        // The plugin sends the query back on every render. Without a new rev the host must leave the text alone:
        // re-applying it selected the whole word and dropped focus after each keystroke.
        var second = renderer.Render(Search("ma"), first);
        Frames.Pump();
        Assert.Same(field, second);
        Assert.True(field.IsFocused);
        Assert.Equal("ma", field.Text);
        window.Close();
    }

    private sealed class StubMarketHandler(string json) : System.Net.Http.HttpMessageHandler
    {
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new System.Net.Http.StringContent(json, System.Text.Encoding.UTF8, "application/json"),
            });
    }

    private static Avalonia.Media.Color? Token(ArcDesignTokenKind kind)
    {
        Application.Current!.TryGetResource(ArcDesignTokens.Key(kind), Application.Current.ActualThemeVariant, out var value);
        return value switch
        {
            Avalonia.Media.ISolidColorBrush brush => brush.Color,
            Avalonia.Media.Color color => color,
            _ => null,
        };
    }

    private static Avalonia.Media.Color? ThemeResource(string key) =>
        ((Avalonia.Media.ISolidColorBrush)Application.Current!.Resources[key]!).Color;
}
