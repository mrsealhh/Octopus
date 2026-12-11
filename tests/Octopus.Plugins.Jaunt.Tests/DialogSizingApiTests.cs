using System.Text.Json.Nodes;
using Octopus.Plugins.Runtime;
using Xunit;

namespace Octopus.Plugins.Jaunt.Tests;

public sealed class DialogSizingApiTests
{
    [Fact]
    public async Task ShowDialog_forwards_width_height_and_maxHeight_to_host()
    {
        JsonObject? captured = null;
        await using var harness = new Harness();
        harness.ExtraModules.Add(new DialogCaptureModule(args => captured = args?.DeepClone() as JsonObject));
        harness.Plugin("acme.dialog", """
            import { commands, ui } from 'octopus';
            export function activate() {
              commands.register('acme.dialog.open', async () => {
                return await ui.showDialog({
                  title: 'Configure',
                  size: 'lg',
                  width: 920,
                  height: 700,
                  maxHeight: 840,
                  render: ({ close }) => ui.button({ label: 'Done', onClick: () => close('ok') }),
                });
              });
            }
            """, """
            "contributes": { "commands": [ { "id": "acme.dialog.open", "title": "Open" } ] }
            """);
        var manager = await harness.StartAsync();

        var result = await manager.ExecuteCommandAsync("acme.dialog.open", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("done-from-host", result!.GetValue<string>());

        Assert.NotNull(captured);
        Assert.Equal("Configure", captured!["title"]!.GetValue<string>());
        Assert.Equal("lg", captured["size"]!.GetValue<string>());
        Assert.Equal(920, captured["width"]!.GetValue<double>());
        Assert.Equal(700, captured["height"]!.GetValue<double>());
        Assert.Equal(840, captured["maxHeight"]!.GetValue<double>());
    }

    private sealed class DialogCaptureModule(Action<JsonObject?> onOpen) : IPluginApiModule
    {
        public void Register(PluginApiRouter router) =>
            router.Request("ui.dialog.open", (call, _) =>
            {
                onOpen(call.Args as JsonObject);
                return Task.FromResult(PluginReply.Of(JsonValue.Create("done-from-host")));
            });
    }
}
