using System.Text.Json.Nodes;
using Xunit;

namespace Octopus.Plugins.Jaunt.Tests;

public sealed class NotificationsApiTests
{
    [Fact]
    public async Task Show_forwards_kind_duration_id_actions_and_click_handlers()
    {
        await using var harness = new Harness(captureNotifications: true);
        harness.Plugin("acme.notify", """
            import { commands, notifications } from 'octopus';
            export function activate() {
              commands.register('acme.notify.show', async () => {
                await notifications.show('今日待办 3 项', '2 项逾期 · 1 项待复核', {
                  kind: 'warning',
                  id: 'todo.daily',
                  duration: 0,
                  onClick: () => 'legacy',
                  actions: [
                    { label: '打开待办', onClick: () => 'opened' },
                    { label: '稍后', onClick: () => 'later' },
                  ],
                });
                return true;
              });
            }
            """, """
            "permissions": { "notifications": true },
            "contributes": { "commands": [ { "id": "acme.notify.show", "title": "Show" } ] }
            """);
        var manager = await harness.StartAsync();

        var result = await manager.ExecuteCommandAsync("acme.notify.show", cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result!.GetValue<bool>());

        var notification = Assert.Single(harness.Captured.Notifications, n => n.Method == "notifications.show");
        var args = notification.Args!;
        Assert.Equal("今日待办 3 项", args["title"]!.GetValue<string>());
        Assert.Equal("2 项逾期 · 1 项待复核", args["body"]!.GetValue<string>());
        Assert.Equal("warning", args["kind"]!.GetValue<string>());
        Assert.Equal("todo.daily", args["id"]!.GetValue<string>());
        Assert.Equal(0, args["duration"]!.GetValue<double>());
        Assert.StartsWith("once:", args["handler"]!.GetValue<string>());

        var actions = (JsonArray)args["actions"]!;
        Assert.Equal(2, actions.Count);
        Assert.Equal("打开待办", actions[0]!["label"]!.GetValue<string>());
        Assert.Equal("稍后", actions[1]!["label"]!.GetValue<string>());

        var host = manager.Find("acme.notify")!;
        var opened = await host.InvokeAsync(actions[0]!["handler"]!.GetValue<string>(), [], cancellationToken: TestContext.Current.CancellationToken);
        var later = await host.InvokeAsync(actions[1]!["handler"]!.GetValue<string>(), [], cancellationToken: TestContext.Current.CancellationToken);
        var legacy = await host.InvokeAsync(args["handler"]!.GetValue<string>(), [], cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("\"opened\"", opened);
        Assert.Equal("\"later\"", later);
        Assert.Equal("\"legacy\"", legacy);
    }

    [Fact]
    public async Task Dismiss_forwards_the_notification_id()
    {
        await using var harness = new Harness(captureNotifications: true);
        harness.Plugin("acme.notify", """
            import { commands, notifications } from 'octopus';
            export function activate() {
              commands.register('acme.notify.dismiss', async () => {
                await notifications.show('今日待办 3 项', '2 项逾期', { id: 'todo.daily', duration: 0 });
                await notifications.dismiss('todo.daily');
                return true;
              });
            }
            """, """
            "permissions": { "notifications": true },
            "contributes": { "commands": [ { "id": "acme.notify.dismiss", "title": "Dismiss" } ] }
            """);
        var manager = await harness.StartAsync();

        await manager.ExecuteCommandAsync("acme.notify.dismiss", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Single(harness.Captured.Notifications, n => n.Method == "notifications.show");
        var dismiss = Assert.Single(harness.Captured.Notifications, n => n.Method == "notifications.dismiss");
        Assert.Equal("todo.daily", dismiss.Args!["id"]!.GetValue<string>());
    }

    [Fact]
    public async Task Dismiss_requires_the_notifications_permission()
    {
        await using var harness = new Harness(captureNotifications: true);
        harness.InstalledPlugin("acme.denied", """
            import { commands, notifications } from 'octopus';
            export function activate() {
              commands.register('acme.denied.dismiss', async () => {
                try {
                  await notifications.dismiss('todo.daily');
                  return 'allowed';
                } catch (e) {
                  return e.code;
                }
              });
            }
            """,
            """ "contributes": { "commands": [ { "id": "acme.denied.dismiss", "title": "Dismiss" } ] } """,
            new Dictionary<string, string>());
        var manager = await harness.StartAsync();

        var result = await manager.ExecuteCommandAsync("acme.denied.dismiss", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("PermissionDenied", result!.GetValue<string>());
        Assert.DoesNotContain(harness.Captured.Notifications, n => n.Method == "notifications.dismiss");
    }
}
