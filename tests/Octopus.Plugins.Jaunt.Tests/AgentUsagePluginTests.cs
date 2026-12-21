using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Octopus.Agents;
using Octopus.Core.Plugins;
using Octopus.Core.Usage;
using Octopus.FileSystem;
using Octopus.Platform;
using Octopus.Plugins.Catalog;
using Octopus.Plugins.Manifests;
using Octopus.Plugins.Runtime;
using Octopus.Plugins.Runtime.Modules;
using Octopus.Plugins.Security;
using Xunit;

namespace Octopus.Plugins.Jaunt.Tests;

/// <summary>
/// The built-in agent usage plugin (src/Octopus.App/BuiltinPlugins/octopus.agent-usage), run as shipped on a real
/// engine against fake agent data: its manifest is valid, it turns the official payloads into usage snapshots, and
/// its indicator, popover and history tab render.
/// </summary>
public sealed class AgentUsagePluginTests
{
    private const string Id = "octopus.agent-usage";

    private static string PackageSource([System.Runtime.CompilerServices.CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "src", "Octopus.App", "BuiltinPlugins", Id));

    [Fact]
    public void Manifest_IsValid_WithoutWarnings()
    {
        var result = PluginManifestReader.ReadPackage(PackageSource(), PluginSource.Builtin, requireDirectoryName: true);
        Assert.True(result.IsValid, string.Join("\n", result.Issues));
        Assert.Empty(result.Issues);
        var manifest = result.Manifest!;
        Assert.Equal(8, manifest.Contributes.UsageProviders.Count);
        Assert.Contains(manifest.Contributes.UsageProviders, p => p.Agent == "agy");
        Assert.Contains(manifest.Contributes.UsageProviders, p => p.Agent == "copilot");
        Assert.Contains(manifest.Permissions.Requests, r => r.Key == "agents.probes.agy.usage");
        Assert.Contains(manifest.Permissions.Requests, r => r.Key == "agents.probes.copilot.quota");
        Assert.Contains(manifest.Permissions.Requests, r => r.Key == "agents.probes.cursor.account");
        Assert.Contains(manifest.Permissions.Requests, r => r.Key == "agents.probes.cursor.usage");
        Assert.Contains(manifest.Permissions.Requests, r => r.Key == "agents.probes.devin.account");
        Assert.Contains(manifest.Permissions.FsAgentData, d => d.Agent == "agy" && d.Include.Contains("brain/*/.system_generated/logs/transcript.jsonl"));
        Assert.Contains(manifest.Permissions.FsAgentData, d => d.Agent == "copilot" && d.Include.Contains("session-state/**/events.jsonl"));
        Assert.Contains(manifest.Permissions.FsAgentData, d => d.Agent == "grok" && d.Include.Contains("sessions/**/usage.json"));
        Assert.Contains(manifest.Permissions.FsAgentData, d => d.Agent == "devin" && d.Include.Contains("sessions.db"));
        Assert.Contains(manifest.Permissions.FsAgentData, d => d.Agent == "opencode" && d.Include.Contains("opencode.db"));
        // No process and no credential files of other tools (design 12 §9 is undecided). The network is optional and
        // only reaches the API hosts of the providers the user gives a key for (design 12 §9.3, the "paste a key" path).
        Assert.DoesNotContain(manifest.Permissions.Requests, r => r.Key is "process.run" or "fs.external");
        var net = Assert.Single(manifest.Permissions.Requests, r => r.Key == "net");
        Assert.True(net.Optional);
        Assert.Equal(
            ["api.deepseek.com", "api.moonshot.cn", "api.moonshot.ai", "openrouter.ai", "api.siliconflow.cn", "api.siliconflow.com", "open.bigmodel.cn", "api.z.ai"],
            net.Details);
        Assert.Contains(manifest.Permissions.Requests, r => r.Key == "secrets" && r.Optional);
    }

    private static async Task<(Harness Harness, PluginManager Manager, FakeAgents Agents)> StartAsync(Action<Harness, FakeAgents>? arrange = null)
    {
        var harness = new Harness();
        // Run the full built-in agent-usage plugin with production turn budgets so loaded CI runners don't trip the 500ms test budget.
        harness.Options = new PluginManagerOptions
        {
            RestartDelays = harness.Options.RestartDelays,
            MaxCrashes = harness.Options.MaxCrashes,
            Budgets = TurnBudgets.Default,
        };
        CopyDirectory(PackageSource(), Path.Combine(harness.BuiltinRoot, Id));
        var agents = new FakeAgents();
        harness.ExtraModules.Add(agents);
        arrange?.Invoke(harness, agents);
        var manager = await harness.StartAsync();
        await manager.FireAsync("onAgentInstalled:codex");
        await Harness.WaitUntil(() => manager.Find(Id)?.State is PluginHostState.Running or PluginHostState.Failed);
        Assert.True(manager.Find(Id)!.State == PluginHostState.Running, manager.Find(Id)!.LastError + "\n" + string.Join("\n", manager.Find(Id)!.Log.Select(l => l.Text)));
        return (harness, manager, agents);
    }

    [Fact]
    public async Task Codex_ProbeResult_BecomesSnapshotAndIndicator()
    {
        var (harness, _, agents) = await StartAsync();
        await using var __ = harness;
        // The probe runs about 3 s after activation.
        await Harness.WaitUntil(() => harness.Usage.Get("codex") is not null, 10_000);
        var snapshot = harness.Usage.Get("codex")!.Snapshot;
        var windows = snapshot["windows"]!.AsArray();
        Assert.Equal(2, windows.Count);
        Assert.Equal(43, windows[0]!["usedPercent"]!.GetValue<int>());
        // The 30-day window of this machine keeps its real length (design 12 §4.2).
        Assert.Contains(windows, w => w!["id"]!.GetValue<string>() == "m43200");
        Assert.Equal("plus", snapshot["plan"]!.GetValue<string>());
        await Harness.WaitUntil(() => agents.Indicator?["text"]?.GetValue<string>() == "61%");
        Assert.Equal("default", agents.Indicator!["level"]!.GetValue<string>());
    }

    [Fact]
    public async Task Claude_StatusLine_BecomesSnapshot_AndPopoverHasATabPerAgent()
    {
        var (harness, manager, agents) = await StartAsync();
        await using var _ = harness;
        var resets = DateTimeOffset.UtcNow.AddHours(2).ToUnixTimeSeconds();
        agents.Signal("claude", "statusline", new JsonObject
        {
            ["rate_limits"] = new JsonObject
            {
                ["five_hour"] = new JsonObject { ["used_percentage"] = 92, ["resets_at"] = resets },
                ["seven_day"] = new JsonObject { ["used_percentage"] = 23, ["resets_at"] = resets + 86400 },
            },
            ["cost"] = new JsonObject { ["total_cost_usd"] = 1.84 },
        }, account: "a1b2c3d4e5f6");
        await Harness.WaitUntil(() => harness.Usage.Get("claude", "a1b2c3d4e5f6") is not null);
        var claude = harness.Usage.Get("claude", "a1b2c3d4e5f6")!.Snapshot;
        Assert.Equal(92, claude["windows"]![0]!["usedPercent"]!.GetValue<int>());
        Assert.Equal(1.84, claude["session"]!["costUsd"]!.GetValue<double>());
        // The plan comes from `claude auth status`.
        await Harness.WaitUntil(() => harness.Usage.Get("claude", "a1b2c3d4e5f6")?.Snapshot["plan"]?.GetValue<string>() == "Max 20x", 10_000);
        // 92% is the tightest window anywhere: the indicator shows it in the danger color.
        await Harness.WaitUntil(() => agents.Indicator?["text"]?.GetValue<string>() == "92%");
        Assert.Equal("danger", agents.Indicator!["level"]!.GetValue<string>());

        var json = await manager.Find(Id)!.InvokeAsync("indicator.click:octopus.agent-usage.indicator", [], TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken);
        var tree = JsonNode.Parse(json)!["tree"]!;
        var tabs = Find(tree, "Tabs")!;
        var titles = tabs["p"]!["tabs"]!.AsArray().Select(tab => tab!["title"]!.GetValue<string>()).ToList();
        // One tab per installed agent, the tightest window in its title; Claude (92%) is open.
        Assert.Contains("Claude 92%", titles);
        Assert.Contains("Codex", titles[1]);
        Assert.Contains(titles, title => title.StartsWith("Antigravity"));
        Assert.Contains(titles, title => title.StartsWith("Copilot"));
        Assert.Contains(titles, title => title.StartsWith("Cursor"));
        Assert.Contains(titles, title => title.StartsWith("Grok"));
        Assert.Equal("claude", tabs["p"]!["selected"]!.GetValue<string>());
        var text = tree.ToJsonString();
        Assert.Contains("\"Progress\"", text);
        // Only usage: the session cost is not shown.
        Assert.DoesNotContain("1.84", text);
    }

    [Fact]
    public async Task SwitchingTabs_ShowsThatAgent_AndTheApiTabOffersToAddAKey()
    {
        var (harness, manager, _) = await StartAsync();
        await using var _ = harness;
        var plugin = manager.Find(Id)!;
        var clicked = JsonNode.Parse(await plugin.InvokeAsync("indicator.click:octopus.agent-usage.indicator", [], TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken))!;
        var instance = clicked["instanceId"]!.GetValue<string>();
        var onSelect = Find(clicked["tree"], "Tabs")!["p"]!["onSelect"]!["$h"]!.GetValue<string>();

        async Task<string> Select(string tab)
        {
            await plugin.InvokeAsync("view.event", [instance, onSelect, new JsonArray(tab)], TimeSpan.FromSeconds(5));
            var tree = JsonNode.Parse(await plugin.InvokeAsync("view.render", [instance], TimeSpan.FromSeconds(5)))!;
            Assert.Equal(tab, Find(tree, "Tabs")!["p"]!["selected"]!.GetValue<string>());
            return tree.ToJsonString(new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        }

        // Grok says why there is no quota instead of showing 0%.
        Assert.Contains("/usage", await Select("grok"));
        var api = await Select("api");
        Assert.True(api.Contains("Add an API key") || api.Contains("添加 API 密钥"), api);
    }

    [Fact]
    public async Task ThePopover_IsCompactByDefault_AndComfortableWhenChosen()
    {
        var (harness, manager, agents) = await StartAsync();
        await using var _ = harness;
        var resets = DateTimeOffset.UtcNow.AddHours(2).ToUnixTimeSeconds();
        agents.Signal("claude", "statusline", StatusLine(40, resets), account: "a1b2c3d4e5f6");
        await Harness.WaitUntil(() => harness.Usage.Get("claude", "a1b2c3d4e5f6") is not null);
        await Harness.WaitUntil(() => harness.Usage.Get("claude", "a1b2c3d4e5f6")?.Snapshot["plan"] is not null, 10_000);

        async Task<JsonNode> Popover() =>
            JsonNode.Parse(await manager.Find(Id)!.InvokeAsync("indicator.click:octopus.agent-usage.indicator", [], TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken))!["tree"]!;

        // Compact: short window labels ("5h"), the plan as plain text, no footnote line.
        var compact = await Popover();
        var compactText = compact.ToJsonString();
        Assert.Contains("\"value\":\"5h\"", compactText);
        Assert.Null(Find(compact, "Badge"));
        Assert.Equal(400, compact["p"]!["width"]!.GetValue<int>());
        // The reset time is short text that fits its column, not the large countdown clock (#396).
        Assert.Null(Find(compact, "Countdown"));
        Assert.Matches("\"value\":\"(1h59|2h00)\"", compactText);

        var manifest = PluginManifestReader.ReadPackage(Path.Combine(harness.BuiltinRoot, Id), PluginSource.Builtin, requireDirectoryName: true).Manifest!;
        harness.Config.Set(manifest, "octopus.agent-usage.style", JsonValue.Create("comfortable"), byUser: true);
        await Task.Delay(200, cancellationToken: TestContext.Current.CancellationToken);
        var comfortable = await Popover();
        Assert.NotNull(Find(comfortable, "Badge"));
        Assert.DoesNotContain("\"value\":\"5h\"", comfortable.ToJsonString());
        Assert.Equal(440, comfortable["p"]!["width"]!.GetValue<int>());
        Assert.Null(Find(comfortable, "Countdown"));
    }

    /// <summary>The first node of a rendered tree with the type <paramref name="type"/>, depth first.</summary>
    private static JsonNode? Find(JsonNode? node, string type)
    {
        if (node is not JsonObject obj) return null;
        if (obj["t"]?.GetValue<string>() == type) return obj;
        foreach (var child in obj["c"]?.AsArray() ?? [])
        {
            if (Find(child, type) is { } found) return found;
        }
        return null;
    }

    [Fact]
    public async Task Claude_CustomCommand_ReplacesTheStatusLine_AsTheSource()
    {
        if (OperatingSystem.IsWindows()) return; // the command runs through PosixShell and uses printf
        await using var harness = new Harness { Commands = UserCommandTests.Runner() };
        CopyDirectory(PackageSource(), Path.Combine(harness.BuiltinRoot, Id));
        var manifest = PluginManifestReader.ReadPackage(Path.Combine(harness.BuiltinRoot, Id), PluginSource.Builtin, requireDirectoryName: true).Manifest!;
        harness.Config.Set(manifest, "octopus.agent-usage.claude.source", JsonValue.Create("command"), byUser: true);
        // What a user's script might print: Octopus's own shape, with the reset time in Unix seconds.
        var resets = DateTimeOffset.UtcNow.AddHours(3).ToUnixTimeSeconds();
        harness.Config.Set(manifest, "octopus.agent-usage.claude.command",
            JsonValue.Create($$"""printf '%s' '{"plan":"Max","windows":[{"label":"5h","usedPercent":71.5,"resetsAt":{{resets}}},{"label":"week","usedPercent":12}]}'"""), byUser: true);
        var agents = new FakeAgents();
        harness.ExtraModules.Add(agents);
        var manager = await harness.StartAsync();
        await manager.FireAsync("onAgentInstalled:claude");

        await Harness.WaitUntil(() => harness.Usage.Get("claude") is not null, 10_000);
        var snapshot = harness.Usage.Get("claude")!.Snapshot;
        Assert.Equal("custom", snapshot["source"]!.GetValue<string>());
        Assert.Equal("Max", snapshot["plan"]!.GetValue<string>());
        Assert.Equal(71.5, snapshot["windows"]![0]!["usedPercent"]!.GetValue<double>());
        Assert.Equal(resets * 1000, snapshot["windows"]![0]!["resetsAt"]!.GetValue<long>());
        // In command mode a status line no longer decides the windows.
        agents.Signal("claude", "statusline", new JsonObject { ["rate_limits"] = new JsonObject { ["five_hour"] = new JsonObject { ["used_percentage"] = 5 } } });
        await Task.Delay(200, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(71.5, harness.Usage.Get("claude")!.Snapshot["windows"]![0]!["usedPercent"]!.GetValue<double>());
    }

    private static JsonObject StatusLine(int fiveHour, long resets) => new()
    {
        ["rate_limits"] = new JsonObject { ["five_hour"] = new JsonObject { ["used_percentage"] = fiveHour, ["resets_at"] = resets } },
    };

    [Fact]
    public async Task ThresholdNotes_AreOncePerCycle_AndKeepAPauseBetweenThem()
    {
        var (harness, _, agents) = await StartAsync();
        await using var _ = harness;
        int Toasts() => harness.Captured.Notifications.Count(n => n.Method == "ui.toast");
        var resets = DateTimeOffset.UtcNow.AddHours(3).ToUnixTimeSeconds();

        agents.Signal("claude", "statusline", StatusLine(50, resets), account: "a1b2c3d4e5f6");   // baseline
        await Harness.WaitUntil(() => harness.Usage.Get("claude", "a1b2c3d4e5f6") is not null);
        agents.Signal("claude", "statusline", StatusLine(82, resets), account: "a1b2c3d4e5f6");   // crosses 80
        await Harness.WaitUntil(() => Toasts() == 1);

        // Dipping under the threshold and climbing back says nothing new, and neither does the same reading again.
        agents.Signal("claude", "statusline", StatusLine(70, resets), account: "a1b2c3d4e5f6");
        agents.Signal("claude", "statusline", StatusLine(83, resets), account: "a1b2c3d4e5f6");
        agents.Signal("claude", "statusline", StatusLine(83, resets), account: "a1b2c3d4e5f6");
        // 95 is a new level, but the last note on this window was moments ago.
        agents.Signal("claude", "statusline", StatusLine(96, resets), account: "a1b2c3d4e5f6");
        await Task.Delay(500, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(1, Toasts());

        // Without the pause the new level is announced, once.
        var manifest = PluginManifestReader.ReadPackage(Path.Combine(harness.BuiltinRoot, Id), PluginSource.Builtin, requireDirectoryName: true).Manifest!;
        harness.Config.Set(manifest, "octopus.agent-usage.notifyInterval", JsonValue.Create(0.0), byUser: true);
        await Task.Delay(300, cancellationToken: TestContext.Current.CancellationToken);
        agents.Signal("claude", "statusline", StatusLine(96, resets), account: "a1b2c3d4e5f6");
        await Harness.WaitUntil(() => Toasts() == 2);
        agents.Signal("claude", "statusline", StatusLine(97, resets), account: "a1b2c3d4e5f6");
        await Task.Delay(500, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(2, Toasts());
    }

    [Fact]
    public async Task AnIdleSessionsOlderReading_DoesNotLowerTheWindow_UntilANewCycle()
    {
        var (harness, _, agents) = await StartAsync();
        await using var _ = harness;
        double FiveHour() => harness.Usage.Get("claude", "a1b2c3d4e5f6")!.Snapshot["windows"]![0]!["usedPercent"]!.GetValue<double>();
        var resets = DateTimeOffset.UtcNow.AddHours(3).ToUnixTimeSeconds();

        // Two sessions of one account: the busy one says 80, the idle one repeats the 79 of its last reply.
        agents.Signal("claude", "statusline", StatusLine(80, resets), account: "a1b2c3d4e5f6");
        await Harness.WaitUntil(() => harness.Usage.Get("claude", "a1b2c3d4e5f6") is not null);
        agents.Signal("claude", "statusline", StatusLine(79, resets + 30), account: "a1b2c3d4e5f6");
        await Task.Delay(300, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(80, FiveHour());
        await Harness.WaitUntil(() => agents.Indicator?["text"]?.GetValue<string>() == "80%");

        // A later reset time is the next cycle: its low reading is the truth.
        agents.Signal("claude", "statusline", StatusLine(3, resets + 5 * 3600), account: "a1b2c3d4e5f6");
        await Harness.WaitUntil(() => FiveHour() == 3);
    }

    /// <summary>A snapshot as the plugin reported it last run: one weekly window.</summary>
    private static JsonObject Cached(string? account, double percent, string? plan = null, bool withWindow = true) => new()
    {
        ["account"] = account,
        ["plan"] = plan,
        ["source"] = "official",
        ["windows"] = withWindow
            ? new JsonArray((JsonNode)new JsonObject { ["id"] = "m10080", ["label"] = "Weekly", ["usedPercent"] = percent, ["resetsAt"] = DateTimeOffset.UtcNow.AddHours(5).ToUnixTimeMilliseconds() })
            : new JsonArray(),
    };

    [Fact]
    public async Task CachedReadings_ShowAtOnce_AndFreshOnesAreNotAskedAgain()
    {
        var (harness, manager, agents) = await StartAsync((h, a) =>
        {
            a.Accounts["codex"] = [("c0dex0000001", "work/codex")];
            a.Accounts["claude"] = [("a1b2c3d4e5f6", "55232/config")];
            a.Accounts["copilot"] = [("c0p110700001", "work/copilot")];
            // Minutes old at most: the host's cache from the last run (usage-cache.json).
            h.Usage.Update("codex", Id, Cached("c0dex0000001", 77, "plus"));
            h.Usage.Update("claude", Id, Cached("a1b2c3d4e5f6", 0, "Max 20x", withWindow: false));
            h.Usage.Update("agy", Id, Cached(null, 24));
            h.Usage.Update("copilot", Id, Cached("c0p110700001", 20));
            h.Usage.Update("cursor", Id, new JsonObject { ["plan"] = "pro", ["windows"] = new JsonArray(), ["source"] = "official" });
            h.Usage.Update("devin", Id, new JsonObject { ["plan"] = "Devin Pro", ["windows"] = new JsonArray(), ["source"] = "official" });
        });
        await using var _ = harness;

        // Shown before any probe could have run.
        await Harness.WaitUntil(() => agents.Indicator?["text"]?.GetValue<string>() == "77%");
        Assert.Empty(agents.Probes);

        // The start-up queries (Codex at 3 s, Claude's plan at 4 s, Copilot at 4.5 s, Cursor at 5 s) find fresh readings and stay quiet; Agy is on demand.
        await Task.Delay(6_000, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Empty(agents.Probes);

        // The refresh button asks anyway.
        await manager.ExecuteCommandAsync("octopus.agent-usage.refresh", cancellationToken: TestContext.Current.CancellationToken);
        await Harness.WaitUntil(() =>
            agents.Probes.Contains("codex:c0dex0000001")
            && agents.Probes.Contains("agy:")
            && agents.Probes.Contains("copilot:c0p110700001")
            && agents.Probes.Contains("cursor:")
            && agents.Probes.Contains("devin:")
            && agents.Probes.Contains("claude:a1b2c3d4e5f6"));
    }

    [Fact]
    public async Task AStaleCachedReading_ShowsFirst_ThenIsAskedAgain()
    {
        var (harness, _, agents) = await StartAsync((h, _) =>
        {
            // Written the way the host does, an hour old, before the registry is first read.
            Directory.CreateDirectory(h.DataDirectory);
            var old = DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeMilliseconds();
            File.WriteAllText(Path.Combine(h.DataDirectory, "usage-cache.json"),
                new JsonArray(new JsonObject { ["agent"] = "codex", ["account"] = "", ["provider"] = Id, ["updatedAt"] = old, ["snapshot"] = Cached(null, 10) }).ToJsonString());
        });
        await using var _ = harness;

        await Harness.WaitUntil(() => agents.Indicator?["text"]?.GetValue<string>() == "10%");
        await Harness.WaitUntil(() => agents.Indicator?["text"]?.GetValue<string>() == "61%", 10_000);
        Assert.Contains("codex:", agents.Probes);
    }

    [Fact]
    public async Task EveryAccountTheHostFinds_IsQueried()
    {
        var (harness, _, agents) = await StartAsync((_, a) =>
        {
            a.Accounts["codex"] = [("c0dex0000001", "work/codex"), ("c0dex0000002", "home/codex")];
        });
        await using var _ = harness;

        await Harness.WaitUntil(() => harness.Usage.Get("codex", "c0dex0000001") is not null && harness.Usage.Get("codex", "c0dex0000002") is not null, 10_000);
        Assert.Contains("codex:c0dex0000001", agents.Probes);
        Assert.Contains("codex:c0dex0000002", agents.Probes);
    }

    [Fact]
    public async Task ClaudeAccounts_ThatHaveNotReportedYet_AreNamedOnOneLine()
    {
        var (harness, manager, _) = await StartAsync((h, a) =>
        {
            a.Accounts["claude"] = [("a1b2c3d4e5f6", "55232/config"), ("b1b2c3d4e5f6", "47196/config")];
            h.Usage.Update("claude", Id, Cached("a1b2c3d4e5f6", 41, "Max 20x"));
        });
        await using var _ = harness;

        var json = await manager.Find(Id)!.InvokeAsync("indicator.click:octopus.agent-usage.indicator", [], TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken);
        // Not escaped: the hint is Chinese or English, whichever the test machine's language is.
        var tree = JsonNode.Parse(json)!["tree"]!.ToJsonString(new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        Assert.Contains("55232/config", tree);
        Assert.Contains("47196/config", tree);
        Assert.True(tree.Contains("No data yet: 47196/config") || tree.Contains("还没有数据：47196/config"), tree);
    }

    [Fact]
    public async Task Devin_AccountProbe_BecomesAPlanSnapshot_WithTheOfficialUsageHint()
    {
        var (harness, manager, agents) = await StartAsync();
        await using var _ = harness;

        await manager.ExecuteCommandAsync("octopus.agent-usage.refresh", cancellationToken: TestContext.Current.CancellationToken);

        await Harness.WaitUntil(() => harness.Usage.Get("devin") is not null, 10_000);
        var snapshot = harness.Usage.Get("devin")!.Snapshot;
        Assert.Equal("Pro", snapshot["plan"]!.GetValue<string>());
        Assert.Empty(snapshot["windows"]!.AsArray());
        Assert.Equal("noOfficialSource", snapshot["unavailable"]!["reason"]!.GetValue<string>());
        Assert.Contains("devin:", agents.Probes);
    }

    [Fact]
    public async Task Devin_ProbeRecovery_ClearsThePreviousQueryError()
    {
        var (harness, manager, agents) = await StartAsync((_, a) => a.FailNextProbes["devin"] = true);
        await using var _ = harness;
        var plugin = manager.Find(Id)!;

        await Harness.WaitUntil(() => harness.Usage.Get("devin")?.Snapshot["retry"]?.GetValue<bool>() == true, 10_000);

        async Task<string> DevinTabText()
        {
            var clicked = JsonNode.Parse(await plugin.InvokeAsync("indicator.click:octopus.agent-usage.indicator", [], TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken))!;
            var instance = clicked["instanceId"]!.GetValue<string>();
            var onSelect = Find(clicked["tree"], "Tabs")!["p"]!["onSelect"]!["$h"]!.GetValue<string>();
            await plugin.InvokeAsync("view.event", [instance, onSelect, new JsonArray("devin")], TimeSpan.FromSeconds(5));
            var tree = JsonNode.Parse(await plugin.InvokeAsync("view.render", [instance], TimeSpan.FromSeconds(5)))!;
            return tree.ToJsonString(new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        }

        var failedText = await DevinTabText();
        Assert.True(failedText.Contains("查询失败") || failedText.Contains("Query failed"), failedText);

        await manager.ExecuteCommandAsync("octopus.agent-usage.refresh", cancellationToken: TestContext.Current.CancellationToken);
        await Harness.WaitUntil(() => harness.Usage.Get("devin")?.Snapshot["plan"]?.GetValue<string>() == "Pro", 10_000);

        var recoveredText = await DevinTabText();
        Assert.DoesNotContain("查询失败", recoveredText);
        Assert.DoesNotContain("Query failed", recoveredText);
    }

    [Fact]
    public async Task Cursor_UsageProbe_BecomesSnapshotAndPopover()
    {
        var (harness, manager, agents) = await StartAsync();
        await using var _ = harness;

        await Harness.WaitUntil(() => harness.Usage.Get("cursor")?.Snapshot["windows"]?.AsArray().Count > 0, 10_000);
        var snapshot = harness.Usage.Get("cursor")!.Snapshot;
        Assert.Equal("Ultra", snapshot["plan"]!.GetValue<string>());
        Assert.Equal("cli", snapshot["credentialSource"]!.GetValue<string>());
        Assert.Contains("cursor:usage:", agents.ProbeRequests);
        Assert.DoesNotContain("cursor:account:", agents.ProbeRequests);
        var windows = snapshot["windows"]!.AsArray();
        Assert.Equal(["cursor_models", "other_models", "on_demand", "plan"], windows.Select(w => w!["id"]!.GetValue<string>()).ToArray());
        Assert.Equal("Cursor", windows[0]!["tag"]!.GetValue<string>());
        Assert.Equal("Other", windows[1]!["tag"]!.GetValue<string>());
        Assert.Equal("On-demand", windows[2]!["tag"]!.GetValue<string>());
        Assert.Equal("Plan", windows[3]!["tag"]!.GetValue<string>());
        Assert.Equal(10080 * 60_000, windows[0]!["durationMs"]!.GetValue<int>());

        var plugin = manager.Find(Id)!;
        var clicked = JsonNode.Parse(await plugin.InvokeAsync("indicator.click:octopus.agent-usage.indicator", [], TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken))!;
        var instance = clicked["instanceId"]!.GetValue<string>();
        var onSelect = Find(clicked["tree"], "Tabs")!["p"]!["onSelect"]!["$h"]!.GetValue<string>();
        await plugin.InvokeAsync("view.event", [instance, onSelect, new JsonArray("cursor")], TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken);
        var tree = JsonNode.Parse(await plugin.InvokeAsync("view.render", [instance], TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken))!;
        var text = tree.ToJsonString();
        Assert.Contains("Ultra", text);
        Assert.Contains("7d Cursor", text);
        Assert.Contains("7d Other", text);
        Assert.Contains("7d On-demand", text);
        Assert.Contains("7d Plan", text);
        Assert.Contains("Cursor CLI", text);
    }

    [Theory]
    [InlineData("staleToken")]
    [InlineData("encryptedDesktopUnsupported")]
    public async Task Cursor_UnavailableProbe_BecomesALocalizedDashboardHintAndPopover(string failureKind)
    {
        var (harness, manager, agents) = await StartAsync((_, a) =>
            a.CursorUsageData = JsonNode.Parse($$"""{"status":"unavailable","failureKind":"{{failureKind}}","isUnlimited":false,"windows":[]}"""));
        await using var _ = harness;

        await Harness.WaitUntil(() => harness.Usage.Get("cursor")?.Snapshot["unavailable"] is not null, 10_000);
        var snapshot = harness.Usage.Get("cursor")!.Snapshot;
        Assert.Equal(failureKind, snapshot["unavailable"]!["reason"]!.GetValue<string>());
        Assert.True(snapshot["retry"]!.GetValue<bool>());
        Assert.Equal("https://cursor.com/dashboard?tab=usage", snapshot["unavailable"]!["action"]!["url"]!.GetValue<string>());
        Assert.Empty(snapshot["windows"]!.AsArray());
        Assert.Contains("cursor:usage:", agents.ProbeRequests);

        var plugin = manager.Find(Id)!;
        var clicked = JsonNode.Parse(await plugin.InvokeAsync("indicator.click:octopus.agent-usage.indicator", [], TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken))!;
        var instance = clicked["instanceId"]!.GetValue<string>();
        var onSelect = Find(clicked["tree"], "Tabs")!["p"]!["onSelect"]!["$h"]!.GetValue<string>();
        await plugin.InvokeAsync("view.event", [instance, onSelect, new JsonArray("cursor")], TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken);
        var tree = JsonNode.Parse(await plugin.InvokeAsync("view.render", [instance], TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken))!;
        var text = tree.ToJsonString(new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        Assert.True(text.Contains("Open dashboard") || text.Contains("打开控制台"), text);
        if (failureKind == "encryptedDesktopUnsupported")
        {
            Assert.Contains("Windows", text);
            Assert.Contains("Cursor CLI", text);
        }
    }

    [Fact]
    public async Task Cursor_new_account_with_a_timeout_discards_the_previous_accounts_quota()
    {
        var (harness, manager, agents) = await StartAsync();
        await using var _ = harness;

        await Harness.WaitUntil(() => harness.Usage.Get("cursor")?.Snapshot["windows"]?.AsArray().Count > 0, 10_000);
        agents.CursorUsageError = "Timeout";
        agents.CursorUsageData = JsonNode.Parse("""{"credentialSource":"cli","credentialSubjectHash":"0123456789abcdef"}""");
        await manager.ExecuteCommandAsync("octopus.agent-usage.refresh", cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotEmpty(harness.Usage.Get("cursor")!.Snapshot["windows"]!.AsArray());

        agents.CursorUsageData = JsonNode.Parse("""{"credentialSource":"desktop","credentialSubjectHash":"fedcba9876543210"}""");
        await manager.ExecuteCommandAsync("octopus.agent-usage.refresh", cancellationToken: TestContext.Current.CancellationToken);
        await Harness.WaitUntil(() => harness.Usage.Get("cursor")?.Snapshot["credentialSource"]?.GetValue<string>() == "desktop", 10_000);

        var snapshot = harness.Usage.Get("cursor")!.Snapshot;
        Assert.Empty(snapshot["windows"]!.AsArray());
        Assert.Null(snapshot["plan"]);
        Assert.Equal("usageUnavailable", snapshot["unavailable"]!["reason"]!.GetValue<string>());
        Assert.True(snapshot["retry"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Agy_And_Copilot_ProbeResults_BecomeQuotaSnapshots()
    {
        var (harness, manager, agents) = await StartAsync((_, a) =>
        {
            a.Accounts["copilot"] = [("c0p110700001", "work/copilot"), ("c0p110700002", "unlimited/copilot")];
        });
        await using var __ = harness;

        await Harness.WaitUntil(() =>
            harness.Usage.Get("copilot", "c0p110700001") is not null
            && harness.Usage.Get("copilot", "c0p110700002") is not null, 10_000);

        // Antigravity CLI is queried on demand rather than polled on startup.
        Assert.Null(harness.Usage.Get("agy"));
        Assert.DoesNotContain("agy:", agents.Probes);

        // Selecting the Antigravity tab in the popover triggers the probe on demand.
        var plugin = manager.Find(Id)!;
        var clicked = JsonNode.Parse(await plugin.InvokeAsync("indicator.click:octopus.agent-usage.indicator", [], TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken))!;
        var instance = clicked["instanceId"]!.GetValue<string>();
        var onSelect = Find(clicked["tree"], "Tabs")!["p"]!["onSelect"]!["$h"]!.GetValue<string>();
        await plugin.InvokeAsync("view.event", [instance, onSelect, new JsonArray("agy")], TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken);

        await Harness.WaitUntil(() => harness.Usage.Get("agy") is not null, 10_000);
        Assert.Contains("agy:", agents.Probes);

        // Antigravity CLI: four buckets across two groups, 5h sorted before weekly within each group.
        var agy = harness.Usage.Get("agy")!.Snapshot;
        var agyWindows = agy["windows"]!.AsArray();
        Assert.Equal(4, agyWindows.Count);
        Assert.Equal("gemini-5h", agyWindows[0]!["id"]!.GetValue<string>());
        Assert.Equal(24, Math.Round(agyWindows[0]!["usedPercent"]!.GetValue<double>()));
        Assert.Equal("Gemini", agyWindows[0]!["tag"]!.GetValue<string>());
        Assert.Equal("gemini-weekly", agyWindows[1]!["id"]!.GetValue<string>());
        Assert.Equal(8, Math.Round(agyWindows[1]!["usedPercent"]!.GetValue<double>()));
        Assert.Equal("3p-5h", agyWindows[2]!["id"]!.GetValue<string>());
        Assert.Equal("Claude/GPT", agyWindows[2]!["tag"]!.GetValue<string>());
        Assert.Equal(0, Math.Round(agyWindows[2]!["usedPercent"]!.GetValue<double>()));

        // Copilot CLI: premium_interactions remainingPercentage=80 -> 20% used; unlimited entitlement -> credits.unlimited.
        var copilot = harness.Usage.Get("copilot", "c0p110700001")!.Snapshot;
        var copilotWindows = copilot["windows"]!.AsArray();
        Assert.Single(copilotWindows);
        Assert.Equal("premium_interactions", copilotWindows[0]!["id"]!.GetValue<string>());
        Assert.Equal(20, Math.Round(copilotWindows[0]!["usedPercent"]!.GetValue<double>()));

        var unlimited = harness.Usage.Get("copilot", "c0p110700002")!.Snapshot;
        Assert.Empty(unlimited["windows"]!.AsArray());
        Assert.True(unlimited["credits"]!["unlimited"]!.GetValue<bool>());
    }

    [Fact]
    public async Task HistoryView_Scans_Agy_Copilot_And_Grok_SessionRecords_EndToEnd()
    {
        var home = Directory.CreateTempSubdirectory("octopus-usage-home-").FullName;
        try
        {
            var today = DateTimeOffset.UtcNow;
            var iso = today.ToString("O");

            // 1. Antigravity CLI: PLANNER_RESPONSE + CHECKPOINT (inherits model, non-cached input separate from cache_read).
            var agyLog = Path.Combine(home, ".gemini", "antigravity-cli", "brain", "conv-1", ".system_generated", "logs", "transcript.jsonl");
            Directory.CreateDirectory(Path.GetDirectoryName(agyLog)!);
            File.WriteAllLines(agyLog, [
                $$"""{"step_index":1,"type":"USER_INPUT","created_at":"{{iso}}","content":"secret prompt"}""",
                $$"""{"step_index":2,"type":"PLANNER_RESPONSE","created_at":"{{iso}}","model":"gemini-4-neon-xhigh","status":"DONE","input_tokens":10000,"output_tokens":500,"cache_read_tokens":20000}""",
                $$"""{"step_index":3,"type":"CHECKPOINT","created_at":"{{iso}}","status":"DONE","input_tokens":2000,"output_tokens":100,"cache_read_tokens":40000}""",
            ]);

            // 2. Copilot CLI:
            //    sess-1: per-call session.usage_record + cumulative session.shutdown (must NOT double-count shutdown; inputTokens includes cacheRead+cacheWrite).
            //    sess-2: session.shutdown ONLY (must fall back to modelMetrics).
            //    sess-3: legacy assistant.usage per-call event.
            var copilot1 = Path.Combine(home, ".copilot", "session-state", "sess-1", "events.jsonl");
            Directory.CreateDirectory(Path.GetDirectoryName(copilot1)!);
            File.WriteAllLines(copilot1, [
                $$"""{"type":"session.usage_record","timestamp":"{{iso}}","id":"e1","data":{"usage":{"model":"gpt-6-luna","inputTokens":15000,"outputTokens":400,"cacheReadTokens":10000,"cacheWriteTokens":2000,"serviceRequestId":"req-1"} } }""",
                $$"""{"type":"session.shutdown","timestamp":"{{iso}}","id":"e2","data":{"modelMetrics":{"gpt-6-luna":{"requests":{"count":1},"usage":{"inputTokens":15000,"outputTokens":400,"cacheReadTokens":10000,"cacheWriteTokens":2000} } } } }""",
            ]);
            var copilot2 = Path.Combine(home, ".copilot", "session-state", "sess-2", "events.jsonl");
            Directory.CreateDirectory(Path.GetDirectoryName(copilot2)!);
            File.WriteAllLines(copilot2, [
                $$"""{"type":"session.shutdown","timestamp":"{{iso}}","id":"e3","data":{"modelMetrics":{"Astra/deepseek-flash":{"requests":{"count":2},"usage":{"inputTokens":5000,"outputTokens":200,"cacheReadTokens":1000,"cacheWriteTokens":0} } } } }""",
            ]);
            var copilot3 = Path.Combine(home, ".copilot", "session-state", "sess-3", "events.jsonl");
            Directory.CreateDirectory(Path.GetDirectoryName(copilot3)!);
            File.WriteAllLines(copilot3, [
                $$"""{"type":"assistant.usage","timestamp":"{{iso}}","id":"e4","data":{"model":"gpt-6-luna","inputTokens":6000,"outputTokens":100,"cacheReadTokens":4000,"cacheWriteTokens":0} }""",
            ]);

            // 3. Grok CLI: sessions/<encoded-cwd>/<id>/usage.json (with exact costUsdTicks = 10^10 ticks/USD).
            var grokUsage = Path.Combine(home, ".grok", "sessions", "%2Ftmp%2Fdemo", "sess-g1", "usage.json");
            Directory.CreateDirectory(Path.GetDirectoryName(grokUsage)!);
            File.WriteAllText(grokUsage, $$"""
                {
                  "sessionId": "sess-g1",
                  "updatedAt": "{{iso}}",
                  "session": { "inputTokens": 20000, "outputTokens": 1000, "cachedReadTokens": 5000, "cacheCreationTokens": 0, "totalTokens": 21000, "modelCalls": 2, "costUsdTicks": 5000000000, "primaryModelId": "grok-4.7-build" },
                  "turns": [
                    {
                      "turnNumber": 1,
                      "endedAt": "{{iso}}",
                      "primaryModelId": "grok-4.7-build",
                      "modelUsage": {
                        "grok-4.7-build": { "inputTokens": 20000, "outputTokens": 1000, "cachedReadTokens": 5000, "cacheCreationTokens": 0, "totalTokens": 21000, "modelCalls": 2, "costUsdTicks": 5000000000 }
                      }
                    }
                  ]
                }
                """);

            const string priceJson = """
                {
                  "google": { "models": { "gemini-4-neon": { "cost": { "input": 3, "output": 15, "cache_read": 0.15 } } } },
                  "openai": { "models": { "gpt-6-luna": { "cost": { "input": 2, "output": 10, "cache_read": 0.2, "cache_write": 2.5 } } } },
                  "deepseek": { "models": { "deepseek-flash": { "cost": { "input": 1, "output": 2, "cache_read": 0.1 } } } },
                  "xai": { "models": { "grok-4-7": { "cost": { "input": 2, "output": 6, "cache_read": 0.5 } } } }
                }
                """;

            await using var harness = new Harness
            {
                PriceCatalog = _ => Task.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes(priceJson))),
            };
            CopyDirectory(PackageSource(), Path.Combine(harness.BuiltinRoot, Id));
            var pluginCatalog = new PluginCatalog(harness.Paths, harness.State, PluginHostInfo.Current(new SemanticVersion(1, 0, 0)),
                new PluginCatalogOptions { BuiltinRoots = [harness.BuiltinRoot] });
            var agentCatalog = new AgentCatalog(harness);
            harness.ExtraModules.Add(new FakeAgents(includeFsScopes: false));
            harness.ExtraModules.Add(new FsModule(
                new FileAccessService(), new PluginAccessPolicy(), new NoTrashService(), harness.Paths, harness,
                new EmptyProjectContext(), agentCatalog, pluginCatalog, home: new UserHome(home)));

            var manager = await harness.StartAsync();
            await manager.FireAsync("onAgentInstalled:agy");
            await Harness.WaitUntil(() => manager.Find(Id)?.State is PluginHostState.Running or PluginHostState.Failed);
            var plugin = manager.Find(Id)!;
            Assert.True(plugin.State == PluginHostState.Running, plugin.LastError);

            const string instanceId = "tab:history";
            const string rescanIcon = "lucide:refresh-cw";
            var context = new JsonObject { ["instanceId"] = instanceId, ["visible"] = true };
            var opened = JsonNode.Parse(await plugin.InvokeAsync("view.open", ["view", "octopus.agent-usage.history", context], TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken))!;
            JsonNode? LatestTree()
            {
                var update = harness.Captured.Notifications.LastOrDefault(n =>
                    n.Plugin == Id && n.Method == "view.update" && n.Args?["instanceId"]?.GetValue<string>() == instanceId);
                return update.Args?["tree"] ?? opened["tree"];
            }

            // The table can contain rows while the scan is still saving its snapshot.
            JsonNode? table = null;
            JsonNode? rescanButton = null;
            await Harness.WaitUntil(() =>
            {
                var tree = LatestTree();
                rescanButton = FindButtonByIcon(tree, rescanIcon);
                table = Find(tree, "Table");
                return rescanButton?["p"]?["loading"]?.GetValue<bool>() == false
                    && table is not null && table["p"]!["rows"]!.AsArray().Count >= 4;
            }, 10_000);

            var rows = table!["p"]!["rows"]!.AsArray().ToDictionary(
                r => r!["id"]!.GetValue<string>(),
                r => r!["cells"]!.AsArray());

            // agy|gemini-4-neon-xhigh: input=12000, output=600, cache=60000, total=72600.
            // Cost: (12000*3 + 600*15 + 60000*0.15) / 1e6 = (36000 + 9000 + 9000) / 1e6 = $0.054 -> 0.05.
            Assert.True(rows.ContainsKey("agy|gemini-4-neon-xhigh"), string.Join(", ", rows.Keys));
            var agyCells = rows["agy|gemini-4-neon-xhigh"];
            Assert.Equal("agy", agyCells[1]!.GetValue<string>());
            Assert.Equal(0.05, agyCells[2]!.GetValue<double>());
            Assert.Equal(12000, agyCells[4]!.GetValue<long>());
            Assert.Equal(600, agyCells[5]!.GetValue<long>());
            Assert.Equal(60000, agyCells[6]!.GetValue<long>());
            Assert.Equal(72600, agyCells[7]!.GetValue<long>());

            // copilot|gpt-6-luna: sess-1 (3000 in, 400 out, 12000 cache; shutdown skipped!) + sess-3 (2000 in, 100 out, 4000 cache)
            // => input=5000, output=500, cache=16000, total=21500.
            Assert.True(rows.ContainsKey("copilot|gpt-6-luna"), string.Join(", ", rows.Keys));
            var copilotCells = rows["copilot|gpt-6-luna"];
            Assert.Equal("copilot", copilotCells[1]!.GetValue<string>());
            Assert.Equal(5000, copilotCells[4]!.GetValue<long>());
            Assert.Equal(500, copilotCells[5]!.GetValue<long>());
            Assert.Equal(16000, copilotCells[6]!.GetValue<long>());
            Assert.Equal(21500, copilotCells[7]!.GetValue<long>());

            // copilot|Astra/deepseek-flash (shutdown-only fallback): input=4000, output=200, cache=1000, total=5200.
            Assert.True(rows.ContainsKey("copilot|Astra/deepseek-flash"), string.Join(", ", rows.Keys));
            var deepseekCells = rows["copilot|Astra/deepseek-flash"];
            Assert.Equal(4000, deepseekCells[4]!.GetValue<long>());
            Assert.Equal(200, deepseekCells[5]!.GetValue<long>());
            Assert.Equal(1000, deepseekCells[6]!.GetValue<long>());
            Assert.Equal(5200, deepseekCells[7]!.GetValue<long>());

            // grok|grok-4.7-build: input=15000, output=1000, cache=5000, total=21000, directCost=$0.50 (5e9 / 1e10).
            Assert.True(rows.ContainsKey("grok|grok-4.7-build"), string.Join(", ", rows.Keys));
            var grokCells = rows["grok|grok-4.7-build"];
            Assert.Equal("grok", grokCells[1]!.GetValue<string>());
            Assert.Equal(0.5, grokCells[2]!.GetValue<double>());
            Assert.Equal(15000, grokCells[4]!.GetValue<long>());
            Assert.Equal(1000, grokCells[5]!.GetValue<long>());
            Assert.Equal(5000, grokCells[6]!.GetValue<long>());
            Assert.Equal(21000, grokCells[7]!.GetValue<long>());

            // Append turn 2 to Grok usage.json and trigger Rescan: turn 1 must NOT be double-counted.
            File.WriteAllText(grokUsage, $$"""
                {
                  "sessionId": "sess-g1",
                  "updatedAt": "{{iso}}",
                  "turns": [
                    {
                      "turnNumber": 1,
                      "endedAt": "{{iso}}",
                      "primaryModelId": "grok-4.7-build",
                      "modelUsage": {
                        "grok-4.7-build": { "inputTokens": 20000, "outputTokens": 1000, "cachedReadTokens": 5000, "cacheCreationTokens": 0, "totalTokens": 21000, "modelCalls": 2, "costUsdTicks": 5000000000 }
                      }
                    },
                    {
                      "turnNumber": 2,
                      "endedAt": "{{iso}}",
                      "primaryModelId": "grok-4.7-build",
                      "modelUsage": {
                        "grok-4.7-build": { "inputTokens": 10000, "outputTokens": 500, "cachedReadTokens": 2000, "cacheCreationTokens": 0, "totalTokens": 10500, "modelCalls": 1, "costUsdTicks": 2500000000 }
                      }
                    }
                  ]
                }
                """);
            var onClick = rescanButton!["p"]!["onClick"]!["$h"]!.GetValue<string>();
            // The Rescan handler returns the scan promise, which publishes the final view update on completion.
            await plugin.InvokeAsync("view.event", [instanceId, onClick, new JsonArray()], TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken);

            var finalTree = LatestTree();
            var finalGrok = Find(finalTree, "Table")!["p"]!["rows"]!.AsArray().First(x => x!["id"]!.GetValue<string>() == "grok|grok-4.7-build")!["cells"]!.AsArray();
            Assert.Equal(0.75, finalGrok[2]!.GetValue<double>());
            Assert.Equal(23000, finalGrok[4]!.GetValue<long>());
            Assert.Equal(1500, finalGrok[5]!.GetValue<long>());
            Assert.Equal(7000, finalGrok[6]!.GetValue<long>());
            Assert.Equal(31500, finalGrok[7]!.GetValue<long>());

            await plugin.InvokeAsync("view.close", [instanceId], TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken);
        }
        finally
        {
            try { Directory.Delete(home, true); } catch (IOException) { }
        }
    }

    [Theory]
    [InlineData("/demo")]
    [InlineData("/other")]
    public async Task History_BillPreservesMixedPriceVersionsUntilReestimated(string secondDirectory)
    {
        await using var harness = new Harness();
        var rate = 10;
        harness.PriceCatalog = _ => Task.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes(
            $$$$"""{"anthropic":{"models":{"fixture-model":{"cost":{"input":{{{{rate}}}},"output":0} } } } }""")));
        var home = Path.Combine(Path.GetDirectoryName(harness.DataDirectory)!, "home");
        var log = Path.Combine(home, ".claude", "projects", "demo", "session.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(log)!);
        var iso = DateTimeOffset.UtcNow.ToString("O");
        void Append(string id, string cwd) => File.AppendAllLines(log, [
            $$$$"""{"type":"assistant","timestamp":"{{{{iso}}}}","requestId":"{{{{id}}}}","cwd":"{{{{cwd}}}}","message":{"model":"fixture-model","usage":{"input_tokens":100000}}}""",
        ]);

        // Drive the shipped scanner and bill renderers directly, without background scans from the usage indicator.
        var package = Path.Combine(harness.BuiltinRoot, Id);
        CopyDirectory(PackageSource(), package);
        File.WriteAllText(Path.Combine(package, "main.js"), """
            import { commands } from "octopus";
            import { scan, usageSnapshot, reestimateAtCurrentPrices } from "./history.js";
            import { buildBill, renderCsv, renderHtml } from "./bill.js";
            export function activate() {
              commands.register("octopus.agent-usage.refresh", async (reestimate) => {
                if (reestimate) await reestimateAtCurrentPrices(); else await scan();
                const { rows, meta } = usageSnapshot();
                const bill = buildBill(rows, { pricing: meta });
                return { meta, total: bill.total, csv: renderCsv(rows, { pricing: bill.pricing }), html: renderHtml(bill) };
              });
            }
            """);
        var catalog = new PluginCatalog(harness.Paths, harness.State, PluginHostInfo.Current(new SemanticVersion(1, 0, 0)),
            new PluginCatalogOptions { BuiltinRoots = [harness.BuiltinRoot] });
        harness.ExtraModules.Add(new FsModule(new FileAccessService(), new PluginAccessPolicy(), new NoTrashService(),
            harness.Paths, harness, new EmptyProjectContext(), new AgentCatalog(harness), catalog, home: new UserHome(home)));
        var manager = await harness.StartAsync();
        async Task<JsonNode> Bill(bool reestimate = false) => (await manager.ExecuteCommandAsync(Id + ".refresh", [reestimate], TestContext.Current.CancellationToken))!;
        static string Stamp(JsonNode bill) => DateTimeOffset.FromUnixTimeMilliseconds(bill["meta"]!["syncedAt"]!.GetValue<long>()).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        static void AssertMixed(JsonNode bill)
        {
            Assert.Equal(2, bill["total"]!["requests"]!.GetValue<int>());
            Assert.Equal(200000, bill["total"]!["input"]!.GetValue<int>());
            Assert.Equal(4, bill["total"]!["cost"]!.GetValue<double>());
            Assert.True(bill["meta"]!["mixed"]!.GetValue<bool>());
            Assert.Contains(",4.000000,0,mixed,,", bill["csv"]!.GetValue<string>());
            Assert.Contains("Multi-version snapshot", bill["html"]!.GetValue<string>());
        }

        Append("one", "/demo");
        var first = await Bill();
        Assert.Equal(1, first["total"]!["cost"]!.GetValue<double>());
        Assert.Contains($",1.000000,0,models.dev,{Stamp(first)},", first["csv"]!.GetValue<string>());
        rate = 30;
        await harness.Prices.EnsureFreshAsync(force: true);
        var unchanged = await Bill();
        Assert.False(unchanged["meta"]!["mixed"]!.GetValue<bool>());
        Assert.Equal(first["csv"]!.GetValue<string>(), unchanged["csv"]!.GetValue<string>());

        Append("two", secondDirectory);
        AssertMixed(await Bill());
        await manager.ReloadAsync(Id);
        AssertMixed(await Bill());
        var updated = await Bill(reestimate: true);
        Assert.False(updated["meta"]!["mixed"]!.GetValue<bool>());
        Assert.NotEqual(Stamp(first), Stamp(updated));
        Assert.Contains($",6.000000,0,models.dev,{Stamp(updated)},", updated["csv"]!.GetValue<string>());
    }

    [Fact]
    public async Task History_SpendReport_CarriesPerProjectTotals_AndFeedsTheBudgetGuard()
    {
        var home = Directory.CreateTempSubdirectory("octopus-usage-home-").FullName;
        try
        {
            var today = DateTimeOffset.UtcNow;
            var iso = today.ToString("O");

            // Claude writes the working directory on every assistant row.
            var claudeLog = Path.Combine(home, ".claude", "projects", "repo-app", "sess-1.jsonl");
            Directory.CreateDirectory(Path.GetDirectoryName(claudeLog)!);
            File.WriteAllLines(claudeLog, [
                $$$$"""{"type":"assistant","timestamp":"{{{{iso}}}}","requestId":"r1","cwd":"/repo/app-ws","message":{"model":"claude-sonnet-9","usage":{"input_tokens":10000,"output_tokens":500,"cache_creation_input_tokens":0,"cache_read_input_tokens":5000}}}""",
            ]);

            // Antigravity CLI transcripts carry no working directory: that spend lands in the "?" bucket.
            var agyLog = Path.Combine(home, ".gemini", "antigravity-cli", "brain", "conv-1", ".system_generated", "logs", "transcript.jsonl");
            Directory.CreateDirectory(Path.GetDirectoryName(agyLog)!);
            File.WriteAllLines(agyLog, [
                $$"""{"step_index":2,"type":"PLANNER_RESPONSE","created_at":"{{iso}}","model":"gemini-4-neon-xhigh","status":"DONE","input_tokens":10000,"output_tokens":500,"cache_read_tokens":20000}""",
            ]);

            // Grok keeps no cwd inside usage.json either, but encodes it in sessions/<encoded cwd>/<id>/usage.json.
            var grokUsage = Path.Combine(home, ".grok", "sessions", "%2Frepo%2Fother", "sess-g1", "usage.json");
            Directory.CreateDirectory(Path.GetDirectoryName(grokUsage)!);
            File.WriteAllText(grokUsage, $$"""
                {
                  "sessionId": "sess-g1",
                  "updatedAt": "{{iso}}",
                  "session": { "inputTokens": 20000, "outputTokens": 1000, "cachedReadTokens": 5000, "cacheCreationTokens": 0, "totalTokens": 21000, "modelCalls": 2, "costUsdTicks": 5000000000, "primaryModelId": "grok-4.7-build" },
                  "turns": []
                }
                """);

            const string priceJson = """
                {
                  "anthropic": { "models": { "claude-sonnet-9": { "cost": { "input": 3, "output": 15, "cache_read": 0.3, "cache_write": 3.75 } } } },
                  "google": { "models": { "gemini-4-neon": { "cost": { "input": 3, "output": 15, "cache_read": 0.15 } } } },
                  "xai": { "models": { "grok-4-7": { "cost": { "input": 2, "output": 6, "cache_read": 0.5 } } } }
                }
                """;

            // No project-key resolver here: the plugin itself must attribute the workspace cwd to the project root.
            var guard = new UsageBudgetGuard(new UsageBudgetSettings
            {
                Enabled = true,
                Action = UsageBudgetActions.PauseAllAgents,
                PerProjectDailyLimits = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { ["/repo/app"] = 0.01 },
            });
            await using var harness = new Harness
            {
                BudgetGuard = guard,
                PriceCatalog = _ => Task.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes(priceJson))),
            };
            CopyDirectory(PackageSource(), Path.Combine(harness.BuiltinRoot, Id));
            var pluginCatalog = new PluginCatalog(harness.Paths, harness.State, PluginHostInfo.Current(new SemanticVersion(1, 0, 0)),
                new PluginCatalogOptions { BuiltinRoots = [harness.BuiltinRoot] });
            var agentCatalog = new AgentCatalog(harness);
            harness.ExtraModules.Add(new FakeAgents(includeFsScopes: false));
            harness.ExtraModules.Add(new ProjectsModule(new EmptyProjectContext(
                [new PluginProjectInfo("project-app", "App", "/repo/app", null, WorkspacePaths: ["/repo/app-ws"])])));
            harness.ExtraModules.Add(new FsModule(
                new FileAccessService(), new PluginAccessPolicy(), new NoTrashService(), harness.Paths, harness,
                new EmptyProjectContext(), agentCatalog, pluginCatalog, home: new UserHome(home)));

            var manager = await harness.StartAsync();
            await manager.FireAsync("onAgentInstalled:claude");
            await Harness.WaitUntil(() => manager.Find(Id)?.State is PluginHostState.Running or PluginHostState.Failed);
            var plugin = manager.Find(Id)!;
            Assert.True(plugin.State == PluginHostState.Running, plugin.LastError);

            // The plugin scans ~2 s after activation and reports the spend again when the scan lands.
            await Harness.WaitUntil(() => guard.CurrentSpend.PerProjectTodayUsd is { Count: >= 3 }, 15_000,
                () => $"perProjectToday = {System.Text.Json.JsonSerializer.Serialize(guard.CurrentSpend.PerProjectTodayUsd)}");
            var perProject = guard.CurrentSpend.PerProjectTodayUsd!;

            // claude|claude-sonnet-9 in /repo/app: (10000*3 + 500*15 + 5000*0.3)/1e6 = $0.039 -> over the $0.01 limit.
            Assert.Equal(0.039, perProject["/repo/app"], 3);
            // grok in /repo/other: costUsdTicks is exact ($0.50).
            Assert.Equal(0.5, perProject["/repo/other"], 3);
            // agy with no recorded directory: (10000*3 + 500*15 + 20000*0.15)/1e6 = $0.0405 under "?".
            Assert.Equal(0.0405, perProject["?"], 3);

            // And the project limit actually trips through the whole chain.
            var status = guard.CurrentStatus;
            Assert.True(status.IsTripped);
            Assert.Equal("project", status.Scope);
            Assert.Equal("/repo/app", status.ScopeKey);
        }
        finally
        {
            try { Directory.Delete(home, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task History_ProjectKeys_KeepProjectsAgentsAndModelsDistinctInTheBillAfterReload()
    {
        await using var harness = new Harness();
        var (manager, home, claudeLog) = await StartProjectHistoryAsync(harness);
        var now = DateTimeOffset.Now;
        File.WriteAllLines(claudeLog, [
            ClaudeLine(now, "/projects/core-mobile", "fixture-model", 100_000),
            ClaudeLine(now, "/projects/core|mobile", "fixture-model", 100_000),
            ClaudeLine(now, "/other/core|mobile", "branch|codex|fixture-model", 200_000),
        ]);
        // This fourth tuple has exactly the same pipe-joined key as the third, but a different project, agent and model.
        var codexLog = Path.Combine(home, ".codex", "sessions", "rollout-test.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(codexLog)!);
        File.WriteAllLines(codexLog, [
            """{"type":"turn_context","payload":{"cwd":"/other/core|mobile|claude|branch","model":"fixture-model"}}""",
            $$"""{"timestamp":"{{now:O}}","payload":{"type":"token_count","info":{"total_token_usage":{"input_tokens":400000,"total_tokens":400000} } } }""",
        ]);

        var first = await ScanProjectHistoryAsync(manager);
        Assert.Equal([
            "claude,branch|codex|fixture-model,1,200000,0,0,200000,2.000000",
            "claude,fixture-model,2,200000,0,0,200000,2.000000",
            "codex,fixture-model,1,400000,0,0,400000,4.000000",
        ], BillColumns(first));
        var projects = first["projects"]!.AsObject();
        Assert.Equal(4, projects.Count);
        Assert.Equal(1, projects["/projects/core-mobile"]!.GetValue<double>());
        Assert.Equal(1, projects["/projects/core|mobile"]!.GetValue<double>());
        Assert.Equal(2, projects["/other/core|mobile"]!.GetValue<double>());
        Assert.Equal(4, projects["/other/core|mobile|claude|branch"]!.GetValue<double>());

        // No transcripts left to rebuild from: the new plugin instance must read the saved snapshot.
        File.Delete(claudeLog);
        File.Delete(codexLog);
        await manager.ReloadAsync(Id);
        Assert.True(JsonNode.DeepEquals(first, await ScanProjectHistoryAsync(manager)));

        // The store keeps each tuple's directory, agent and model apart: no joined key can merge two of them.
        var (rows, _) = StoredDay(harness, now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
        var stored = rows.ToDictionary(r => string.Join(" / ", r!.AsArray().Take(3).Select(v => v!.GetValue<string>())), r => r![9]!.GetValue<double>());
        Assert.Equal(4, stored.Count);
        Assert.Equal(8, stored.Values.Sum());
        Assert.Equal(1, stored["/projects/core-mobile / claude / fixture-model"]);
        Assert.Equal(2, stored["/other/core|mobile / claude / branch|codex|fixture-model"]);
        Assert.Equal(4, stored["/other/core|mobile|claude|branch / codex / fixture-model"]);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task History_ProjectKeys_ResumeLegacySnapshotsWithoutRecountingOrRepricing(int version)
    {
        await using var harness = new Harness();
        var (manager, _, log) = await StartProjectHistoryAsync(harness);
        var now = DateTimeOffset.Now;
        const string cwd = "/projects/core|mobile";
        const string model = "fixture-model";
        File.WriteAllLines(log, [ClaudeLine(now, cwd, model, 100_000), ClaudeLine(now, cwd, model, 100_000, "seen")]);
        await ScanProjectHistoryAsync(manager);

        // Keep the host's canonical filename and byte cursor, but supply historical v1/v2 keys and a locked $7 estimate,
        // as a version 1/2 single-file snapshot that the per-day store migrates from.
        var day = now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var file = Assert.Single(StoredDay(harness, day).Files)!.AsArray();
        var path = Path.Combine(harness.Paths.FilesDirectoryOf(Id), "usage-snapshot.json");
        var snapshot = new JsonObject { ["skipped"] = 0, ["files"] = new JsonArray(file.DeepClone()) };
        var key = $"{now:yyyy-MM-dd}|{cwd}|claude|{model}";
        var otherKey = $"{now:yyyy-MM-dd}|/projects/core-mobile|claude|archived|model";
        var row = JsonNode.Parse("""
            {"requests":2,"input":200000,"output":0,"cache":0,"total":200000,"cost":7,"unpriced":0,
             "nonDirect":{"input":200000,"output":0,"cacheRead":0,"cacheWrite5m":0,"cacheWrite1h":0},
             "snapshotPrice":{"input":35,"output":0,"cacheRead":0,"cacheWrite":0}}
            """)!;
        var tokens = row["nonDirect"]!.DeepClone();
        row["buckets"] = version == 1 ? new JsonObject { ["100000"] = tokens } : new JsonArray(new JsonArray(100000, tokens));
        snapshot["version"] = version;
        snapshot["totals"] = version == 1
            ? new JsonObject { [key] = row, [otherKey] = row.DeepClone() }
            : new JsonArray(new JsonArray(key, row), new JsonArray(otherKey, row.DeepClone()));
        if (version == 1) snapshot["files"] = new JsonObject { [file[0]!.GetValue<string>()] = file[1]!.DeepClone() };
        File.WriteAllText(path, snapshot.ToJsonString());
        Directory.Delete(Path.Combine(harness.Paths.FilesDirectoryOf(Id), "usage"), recursive: true);

        // A late duplicate across the cursor boundary and one new $0.50 request; the original unkeyed request must not be scanned again.
        File.AppendAllLines(log, [ClaudeLine(now, cwd, model, 100_000, "seen"), ClaudeLine(now, cwd, model, 50_000, "new")]);
        await manager.ReloadAsync(Id);
        var restored = await ScanProjectHistoryAsync(manager);
        Assert.Equal([
            "claude,archived|model,2,200000,0,0,200000,7.000000",
            "claude,fixture-model,3,250000,0,0,250000,7.500000",
        ], BillColumns(restored));
        Assert.Equal(7.5, restored["projects"]![cwd]!.GetValue<double>());
        Assert.Equal(2, StoredDay(harness, day).Rows.Count);
        await manager.ReloadAsync(Id);
        Assert.True(JsonNode.DeepEquals(restored, await ScanProjectHistoryAsync(manager)));
    }

    [Theory]
    [InlineData("corrupt")]
    [InlineData("missing")]
    public async Task History_Store_RecoversFromItsSegmentsWhenTheManifestIsLostOrBroken(string damage)
    {
        await using var harness = new Harness();
        var (manager, _, log) = await StartProjectHistoryAsync(harness);
        var now = DateTimeOffset.Now;
        File.WriteAllLines(log, [
            ClaudeLine(now, "/projects/core-mobile", "fixture-model", 100_000, "r1"),
            ClaudeLine(now.AddDays(-1), "/projects/core-mobile", "fixture-model", 200_000, "r2"),
        ]);
        var first = await ScanProjectHistoryAsync(manager);
        var usageDir = Path.Combine(harness.Paths.FilesDirectoryOf(Id), "usage");
        var manifestPath = Path.Combine(usageDir, "manifest.json");
        Assert.Equal(2, Directory.GetFiles(usageDir, "????-??-??.*.json").Length);

        if (damage == "corrupt") File.WriteAllText(manifestPath, "{\"segs\":[[\"20");
        else File.Delete(manifestPath);
        // No transcript left to read again: only the segments can bring the history back.
        File.Delete(log);
        await manager.ReloadAsync(Id);
        var recovered = await ScanProjectHistoryAsync(manager);
        Assert.Equal(BillColumns(first), BillColumns(recovered));
        Assert.True(JsonNode.DeepEquals(first["projects"], recovered["projects"]));
        // The manifest is written again, and the next start reads it as usual.
        Assert.NotNull(JsonNode.Parse(File.ReadAllText(manifestPath))!["segs"]);
        await manager.ReloadAsync(Id);
        Assert.Equal(BillColumns(first), BillColumns(await ScanProjectHistoryAsync(manager)));
    }

    // Only the fixture's columns from agent through cost; the later CSV disclaimer is a quoted field containing a comma.
    private static string[] BillColumns(JsonNode result) => result["csv"]!.GetValue<string>().Split("\r\n", StringSplitOptions.RemoveEmptyEntries)
        .Skip(1).Select(line => string.Join(',', line.Split(',')[1..9])).ToArray();

    private static string ClaudeLine(DateTimeOffset at, string cwd, string model, int input, string? requestId = null) => new JsonObject
    {
        ["type"] = "assistant",
        ["timestamp"] = at.ToString("O"),
        ["cwd"] = cwd,
        ["requestId"] = requestId,
        ["message"] = new JsonObject { ["model"] = model, ["usage"] = new JsonObject { ["input_tokens"] = input } },
    }.ToJsonString();

    private static async Task<(PluginManager Manager, string Home, string Log)> StartProjectHistoryAsync(Harness harness)
    {
        var home = Path.Combine(Path.GetDirectoryName(harness.DataDirectory)!, "home");
        var log = Path.Combine(home, ".claude", "projects", "test", "session.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(log)!);
        var package = Path.Combine(harness.BuiltinRoot, Id);
        CopyDirectory(PackageSource(), package);
        // Drive the shipped scanner and exporter without the UI or its background timers.
        File.WriteAllText(Path.Combine(package, "main.js"), """
            import { commands } from 'octopus';
            import { scan, usageSnapshot, budgetSpendSummary } from './history.js';
            import { renderCsv } from './bill.js';
            export function activate(ctx) {
              ctx.subscriptions.push(commands.register('octopus.agent-usage.refresh', async () => {
                await scan();
                const { rows, meta } = usageSnapshot();
                return { csv: renderCsv(rows, { pricing: meta }), projects: budgetSpendSummary().perProjectToday };
              }));
            }
            """);
        harness.PriceCatalog = _ => Task.FromResult<Stream>(new MemoryStream("""
            {"anthropic":{"models":{"fixture-model":{"cost":{"input":10,"output":0}},"branch|codex|fixture-model":{"cost":{"input":10,"output":0}}}}}
            """u8.ToArray()));
        var catalog = new PluginCatalog(harness.Paths, harness.State, PluginHostInfo.Current(new SemanticVersion(1, 0, 0)),
            new PluginCatalogOptions { BuiltinRoots = [harness.BuiltinRoot] });
        var projects = new EmptyProjectContext([
            new PluginProjectInfo("one", "Core", "/projects/core|mobile", null),
            new PluginProjectInfo("two", "Core", "/other/core|mobile", null),
        ]);
        harness.ExtraModules.Add(new ProjectsModule(projects));
        harness.ExtraModules.Add(new FsModule(new FileAccessService(), new PluginAccessPolicy(), new NoTrashService(), harness.Paths, harness,
            projects, new AgentCatalog(harness), catalog, home: new UserHome(home)));
        return (await harness.StartAsync(), home, log);
    }

    private static async Task<JsonNode> ScanProjectHistoryAsync(PluginManager manager) =>
        (await manager.ExecuteCommandAsync("octopus.agent-usage.refresh", cancellationToken: TestContext.Current.CancellationToken))!;

    [Fact]
    public async Task History_Store_MigratesTheLegacySnapshot_KeepsDailySegments_AndRewritesOnlyWhatChanged()
    {
        var home = Directory.CreateTempSubdirectory("octopus-usage-home-").FullName;
        try
        {
            var now = DateTimeOffset.Now;
            var today = now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            var yesterday = now.AddDays(-1).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

            // Today: one reply whose prompt (10000 input + 250000 cache read) passes the 200K context tier, written as Claude
            // Code 2.1.3x does: one line per content block, each with the whole usage and no requestId.
            var claudeLog = Path.Combine(home, ".claude", "projects", "repo-app", "sess-1.jsonl");
            Directory.CreateDirectory(Path.GetDirectoryName(claudeLog)!);
            string Reply(string id, int input, int output, int cacheRead) =>
                $$$$"""{"type":"assistant","timestamp":"{{{{now.ToUniversalTime():O}}}}","cwd":"/repo/app","message":{"id":"{{{{id}}}}","model":"claude-sonnet-9","usage":{"input_tokens":{{{{input}}}},"output_tokens":{{{{output}}}},"cache_creation_input_tokens":0,"cache_read_input_tokens":{{{{cacheRead}}}}}}}""";
            File.WriteAllLines(claudeLog, [Reply("msg_1", 10000, 1000, 250000), Reply("msg_1", 10000, 1000, 250000)]);

            const string priceJson = """
                {
                  "anthropic": { "models": { "claude-sonnet-9": { "cost": { "input": 3, "output": 15, "cache_read": 0.3, "cache_write": 3.75,
                    "tiers": [{ "input": 6, "output": 22.5, "cache_read": 0.6, "cache_write": 7.5, "tier": { "type": "context", "size": 200000 } }] } } } }
                }
                """;

            await using var harness = new Harness
            {
                PriceCatalog = _ => Task.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes(priceJson))),
            };

            // Yesterday, as a version 2 snapshot stored it: per-prompt-size buckets, one of them (250K) past the tier,
            // estimated at an older price ($1.00).
            var store = harness.Paths.FilesDirectoryOf(Id);
            Directory.CreateDirectory(store);
            var legacy = Path.Combine(store, "usage-snapshot.json");
            File.WriteAllText(legacy, $$"""
                {
                  "version": 2, "skipped": 0,
                  "snapshotMeta": { "source": "builtin", "count": 1, "estimatedAt": 1, "mixed": false },
                  "files": [],
                  "totals": [["{{yesterday}}|/repo/old|codex|claude-sonnet-9", {
                    "requests": 2, "input": 300000, "output": 1000, "cache": 0, "cacheRead": 0, "cacheWrite5m": 0, "cacheWrite1h": 0,
                    "total": 301000, "cost": 1.0, "unpriced": 0, "directCost": 0,
                    "nonDirect": { "input": 300000, "output": 1000, "cacheRead": 0, "cacheWrite5m": 0, "cacheWrite1h": 0 },
                    "buckets": [[0, { "input": 50000, "output": 500, "cacheRead": 0, "cacheWrite5m": 0, "cacheWrite1h": 0 }],
                                [250000, { "input": 250000, "output": 500, "cacheRead": 0, "cacheWrite5m": 0, "cacheWrite1h": 0 }]],
                    "snapshotPrice": { "input": 1, "output": 5, "cacheRead": 0.1, "cacheWrite": 1.25 },
                    "priceSource": "builtin", "estimatedAt": 1 }]]
                }
                """);
            var legacyText = File.ReadAllText(legacy);

            CopyDirectory(PackageSource(), Path.Combine(harness.BuiltinRoot, Id));
            var pluginCatalog = new PluginCatalog(harness.Paths, harness.State, PluginHostInfo.Current(new SemanticVersion(1, 0, 0)),
                new PluginCatalogOptions { BuiltinRoots = [harness.BuiltinRoot] });
            var agentCatalog = new AgentCatalog(harness);
            harness.ExtraModules.Add(new FakeAgents(includeFsScopes: false));
            harness.ExtraModules.Add(new FsModule(
                new FileAccessService(), new PluginAccessPolicy(), new NoTrashService(), harness.Paths, harness,
                new EmptyProjectContext(), agentCatalog, pluginCatalog, home: new UserHome(home)));

            var manager = await harness.StartAsync();
            await manager.FireAsync("onAgentInstalled:claude");
            await Harness.WaitUntil(() => manager.Find(Id)?.State is PluginHostState.Running or PluginHostState.Failed);
            var plugin = manager.Find(Id)!;
            Assert.True(plugin.State == PluginHostState.Running, plugin.LastError);

            const string instanceId = "tab:history";
            var context = new JsonObject { ["instanceId"] = instanceId, ["visible"] = true };
            var opened = JsonNode.Parse(await plugin.InvokeAsync("view.open", ["view", "octopus.agent-usage.history", context], TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken))!;
            JsonNode? LatestTree()
            {
                var update = harness.Captured.Notifications.LastOrDefault(n =>
                    n.Plugin == Id && n.Method == "view.update" && n.Args?["instanceId"]?.GetValue<string>() == instanceId);
                return update.Args?["tree"] ?? opened["tree"];
            }

            var usageDir = Path.Combine(store, "usage");
            string[] Segments() => Directory.Exists(usageDir)
                ? [.. Directory.GetFiles(usageDir, "????-??-??.*.json").Select(Path.GetFileName).Order(StringComparer.Ordinal)!]
                : [];
            JsonArray? claudeCells = null;
            JsonArray? codexCells = null;
            JsonNode? rescan = null;
            JsonArray? Cells(JsonNode? tree, string id) => Find(tree, "Table")?["p"]?["rows"]?.AsArray()
                .FirstOrDefault(r => r?["id"]?.GetValue<string>() == id)?["cells"]?.AsArray();
            await Harness.WaitUntil(() =>
            {
                var tree = LatestTree();
                rescan = FindButtonByIcon(tree, "lucide:refresh-cw");
                claudeCells = Cells(tree, "claude|claude-sonnet-9");
                codexCells = Cells(tree, "codex|claude-sonnet-9");
                return rescan?["p"]?["loading"]?.GetValue<bool>() == false && claudeCells is { Count: >= 10 } && codexCells is { Count: >= 10 }
                    && Segments().Length == 2;
            }, 15_000, () => $"segments: {string.Join(", ", Segments())}; claude: {claudeCells?.ToJsonString()}; codex: {codexCells?.ToJsonString()}");

            // Claude: today's reply, once although written twice, at the tier rate
            // (10000*6 + 1000*22.5 + 250000*0.6)/1e6 = $0.2325.
            Assert.Equal(0.23, claudeCells![2]!.GetValue<double>());
            Assert.Equal(10000, claudeCells[4]!.GetValue<long>());
            Assert.Equal(0.23, claudeCells[8]!.GetValue<double>());
            // The migrated row keeps its $1.00 estimate; at current prices its buckets keep their split:
            // (50000*3 + 500*15)/1e6 = $0.1575 below the tier and (250000*6 + 500*22.5)/1e6 = $1.51125 past it.
            Assert.Equal(1.0, codexCells![2]!.GetValue<double>());
            Assert.Equal(1.67, codexCells[8]!.GetValue<double>());

            // One segment per day and a manifest replace the single file, which stays as it was for a rollback.
            Assert.Equal(legacyText, File.ReadAllText(legacy));
            Assert.True(File.Exists(Path.Combine(usageDir, "manifest.json")));
            var first = Segments();
            Assert.Contains(first, n => n.StartsWith(yesterday + ".", StringComparison.Ordinal));
            Assert.Contains(first, n => n.StartsWith(today + ".", StringComparison.Ordinal));
            var yesterdaySegment = first.Single(n => n.StartsWith(yesterday + ".", StringComparison.Ordinal));
            var yesterdayText = File.ReadAllText(Path.Combine(usageDir, yesterdaySegment));
            Assert.DoesNotContain("buckets", yesterdayText, StringComparison.Ordinal);

            async Task Rescan()
            {
                var onClick = rescan!["p"]!["onClick"]!["$h"]!.GetValue<string>();
                await plugin.InvokeAsync("view.event", [instanceId, onClick, new JsonArray()], TimeSpan.FromSeconds(10), cancellationToken: TestContext.Current.CancellationToken);
            }

            // Nothing changed: no segment is written again.
            await Rescan();
            Assert.Equal(first, Segments());

            // A new reply today rewrites today's segment only.
            File.AppendAllLines(claudeLog, [Reply("msg_2", 1000, 100, 0)]);
            await Rescan();
            var second = Segments();
            Assert.Contains(yesterdaySegment, second);
            Assert.Equal(yesterdayText, File.ReadAllText(Path.Combine(usageDir, yesterdaySegment)));
            Assert.DoesNotContain(first.Single(n => n.StartsWith(today + ".", StringComparison.Ordinal)), second);
            Assert.Equal(2, second.Length);

            await plugin.InvokeAsync("view.close", [instanceId], TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken);
        }
        finally
        {
            try { Directory.Delete(home, true); } catch (IOException) { }
        }
    }

    /// <summary>The rows and file states the per-day store keeps for <paramref name="day"/> (via its manifest).</summary>
    private static (JsonArray Rows, JsonArray Files) StoredDay(Harness harness, string day)
    {
        var dir = Path.Combine(harness.Paths.FilesDirectoryOf(Id), "usage");
        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "manifest.json")))!;
        var gen = manifest["segs"]!.AsArray().Single(e => e![0]!.GetValue<string>() == day)![1]!.GetValue<int>();
        var segment = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, $"{day}.{gen}.json")))!;
        return (segment["rows"]!.AsArray(), segment["files"]!.AsArray());
    }

    private static JsonNode? FindButtonByIcon(JsonNode? node, string icon)
    {
        if (node is not JsonObject obj) return null;
        if (obj["t"]?.GetValue<string>() == "Button" && obj["p"]?["icon"]?.GetValue<string>() == icon) return obj;
        foreach (var child in obj["c"]?.AsArray() ?? [])
        {
            if (FindButtonByIcon(child, icon) is { } found) return found;
        }
        return null;
    }

    private sealed class EmptyProjectContext(IReadOnlyList<PluginProjectInfo>? all = null) : IPluginProjectContext
    {
        public PluginProjectInfo? Current => null;
        public IReadOnlyList<PluginProjectInfo> All { get; } = all ?? [];
        public event EventHandler? CurrentChanged { add { } remove { } }
    }

    [Fact]
    public async Task HistoryView_Scans_Devin_And_OpenCode_SqliteDatabases_EndToEnd()
    {
        var home = Directory.CreateTempSubdirectory("octopus-usage-sqlite-home-").FullName;
        try
        {
            var now = DateTimeOffset.UtcNow;
            var nowSec = now.ToUnixTimeSeconds();
            var nowMs = now.ToUnixTimeMilliseconds();
            var iso = now.ToString("O");

            // 1. Devin CLI sessions.db:
            //    - req-1 duplicated across staging (metadata='null') + committed node + compacted copy -> counted ONCE.
            //    - req-2 uses generation_model overriding session model and includes cache_read + cache_creation.
            var devinDb = Path.Combine(home, ".local", "share", "devin", "cli", "sessions.db");
            Directory.CreateDirectory(Path.GetDirectoryName(devinDb)!);
            using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = devinDb, Pooling = false }.ToString()))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE sessions (
                      id TEXT PRIMARY KEY,
                      working_directory TEXT NOT NULL,
                      backend_type TEXT NOT NULL,
                      model TEXT NOT NULL,
                      agent_mode TEXT NOT NULL,
                      created_at INTEGER NOT NULL,
                      last_activity_at INTEGER NOT NULL,
                      title TEXT,
                      main_chain_id INTEGER,
                      hidden INTEGER NOT NULL DEFAULT 0,
                      metadata TEXT
                    );
                    CREATE TABLE message_nodes (
                      row_id INTEGER PRIMARY KEY AUTOINCREMENT,
                      session_id TEXT NOT NULL,
                      node_id INTEGER NOT NULL,
                      parent_node_id INTEGER,
                      chat_message TEXT NOT NULL,
                      created_at INTEGER NOT NULL,
                      metadata TEXT,
                      UNIQUE(session_id, node_id)
                    );
                    CREATE INDEX idx_message_nodes_session ON message_nodes(session_id);
                    """;
                cmd.ExecuteNonQuery();

                void InsertDevin(string sid, int nodeId, string chatJson, long sec, string? metaJson)
                {
                    using var ins = conn.CreateCommand();
                    ins.CommandText = "INSERT INTO message_nodes (session_id, node_id, parent_node_id, chat_message, created_at, metadata) VALUES ($s, $n, NULL, $c, $t, $m)";
                    ins.Parameters.AddWithValue("$s", sid);
                    ins.Parameters.AddWithValue("$n", nodeId);
                    ins.Parameters.AddWithValue("$c", chatJson);
                    ins.Parameters.AddWithValue("$t", sec);
                    ins.Parameters.AddWithValue("$m", (object?)metaJson ?? DBNull.Value);
                    ins.ExecuteNonQuery();
                }

                using (var sCmd = conn.CreateCommand())
                {
                    sCmd.CommandText = "INSERT INTO sessions (id, working_directory, backend_type, model, agent_mode, created_at, last_activity_at) VALUES ('s1', '/repo/devin-app', 'windsurf', 'swe-2-1-medium', 'normal', $t, $t)";
                    sCmd.Parameters.AddWithValue("$t", nowSec);
                    sCmd.ExecuteNonQuery();
                }

                var req1Json = $$$$"""{"role":"assistant","content":"secret reply","metadata":{"request_id":"req-1","created_at":"{{{{iso}}}}","generation_model":"swe-2-1-medium","metrics":{"input_tokens":4000,"output_tokens":500,"cache_read_tokens":20000,"cache_creation_tokens":null,"context_input_tokens":24000}}}""";
                var req2Json = $$$$"""{"role":"assistant","content":"another secret","metadata":{"request_id":"req-2","created_at":"{{{{iso}}}}","generation_model":"swe-2-1-high","metrics":{"input_tokens":10000,"output_tokens":1000,"cache_read_tokens":5000,"cache_creation_tokens":2000,"context_input_tokens":17000}}}""";
                InsertDevin("s1", 1, req1Json, nowSec, "null");
                InsertDevin("s1", 2, req1Json, nowSec, """{"num_tokens_preceding":24000}""");
                InsertDevin("s1", 3, req1Json, nowSec, """{"extensions":{"compact/prior_node_ids":[2]}}""");
                InsertDevin("s1", 4, req2Json, nowSec, """{"num_tokens_preceding":17000}""");
            }

            // 2. OpenCode opencode.db:
            //    - msg-1: deepseek-v4-flash with reasoning tokens (output=300+200=500) and direct cost $0.25.
            //    - msg-2: claude-sonnet-9 with cost=0 -> priced via models.dev ($0.055).
            //    - msg-3: in-flight streaming row with 0 tokens (skipped until completed on rescan).
            var openCodeDb = Path.Combine(home, ".local", "share", "opencode", "opencode.db");
            Directory.CreateDirectory(Path.GetDirectoryName(openCodeDb)!);
            using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = openCodeDb, Pooling = false }.ToString()))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE session (
                      id TEXT PRIMARY KEY,
                      project_id TEXT NOT NULL,
                      directory TEXT NOT NULL,
                      title TEXT NOT NULL,
                      time_created INTEGER NOT NULL,
                      time_updated INTEGER NOT NULL
                    );
                    CREATE TABLE message (
                      id TEXT PRIMARY KEY,
                      session_id TEXT NOT NULL,
                      time_created INTEGER NOT NULL,
                      time_updated INTEGER NOT NULL,
                      data TEXT NOT NULL
                    );
                    """;
                cmd.ExecuteNonQuery();

                using (var sCmd = conn.CreateCommand())
                {
                    sCmd.CommandText = "INSERT INTO session (id, project_id, directory, title, time_created, time_updated) VALUES ('oc-1', 'p1', '/repo/oc-app', 'test', $t, $t)";
                    sCmd.Parameters.AddWithValue("$t", nowMs);
                    sCmd.ExecuteNonQuery();
                }

                void InsertOpenCode(string id, long ts, string dataJson)
                {
                    using var ins = conn.CreateCommand();
                    ins.CommandText = "INSERT INTO message (id, session_id, time_created, time_updated, data) VALUES ($id, 'oc-1', $t, $t, $d)";
                    ins.Parameters.AddWithValue("$id", id);
                    ins.Parameters.AddWithValue("$t", ts);
                    ins.Parameters.AddWithValue("$d", dataJson);
                    ins.ExecuteNonQuery();
                }

                InsertOpenCode("msg-1", nowMs - 2000, $$$$"""{"role":"assistant","modelID":"deepseek-v4-flash","providerID":"opencode-go","tokens":{"input":8000,"output":300,"reasoning":200,"cache":{"read":12000,"write":1000}},"cost":0.25,"time":{"created":{{{{nowMs - 2000}}}},"completed":{{{{nowMs - 1500}}}}}}""");
                InsertOpenCode("msg-2", nowMs - 1000, $$$$"""{"role":"assistant","modelID":"claude-sonnet-9","providerID":"custom","tokens":{"input":10000,"output":1000,"reasoning":0,"cache":{"read":10000,"write":0}},"cost":0,"time":{"created":{{{{nowMs - 1000}}}},"completed":{{{{nowMs - 500}}}}}}""");
                InsertOpenCode("msg-3", nowMs - 100, $$$$"""{"role":"assistant","modelID":"claude-sonnet-9","providerID":"custom","tokens":{"input":0,"output":0,"reasoning":0,"cache":{"read":0,"write":0}},"cost":0,"time":{"created":{{{{nowMs - 100}}}}}}""");
            }

            const string priceJson = """
                {
                  "cognition": { "models": { "swe-2-1-medium": { "cost": { "input": 2, "output": 8, "cache_read": 0.2, "cache_write": 2.5 } }, "swe-2-1-high": { "cost": { "input": 3, "output": 12, "cache_read": 0.3, "cache_write": 3.5 } } } },
                  "anthropic": { "models": { "claude-sonnet-9": { "cost": { "input": 3, "output": 15, "cache_read": 0.5 } } } },
                  "deepseek": { "models": { "deepseek-v4-flash": { "cost": { "input": 1, "output": 2, "cache_read": 0.1 } } } }
                }
                """;

            await using var harness = new Harness
            {
                PriceCatalog = _ => Task.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes(priceJson))),
            };
            CopyDirectory(PackageSource(), Path.Combine(harness.BuiltinRoot, Id));
            var pluginCatalog = new PluginCatalog(harness.Paths, harness.State, PluginHostInfo.Current(new SemanticVersion(1, 0, 0)),
                new PluginCatalogOptions { BuiltinRoots = [harness.BuiltinRoot] });
            var agentCatalog = new AgentCatalog(harness);
            harness.ExtraModules.Add(new FakeAgents(includeFsScopes: false));
            harness.ExtraModules.Add(new FsModule(
                new FileAccessService(), new PluginAccessPolicy(), new NoTrashService(), harness.Paths, harness,
                new EmptyProjectContext(), agentCatalog, pluginCatalog, home: new UserHome(home)));

            var manager = await harness.StartAsync();
            await manager.FireAsync("onAgentInstalled:devin");
            await Harness.WaitUntil(() => manager.Find(Id)?.State is PluginHostState.Running or PluginHostState.Failed);
            var plugin = manager.Find(Id)!;
            Assert.True(plugin.State == PluginHostState.Running, plugin.LastError);

            const string instanceId = "tab:history-sqlite";
            const string rescanIcon = "lucide:refresh-cw";
            var context = new JsonObject { ["instanceId"] = instanceId, ["visible"] = true };
            var opened = JsonNode.Parse(await plugin.InvokeAsync("view.open", ["view", "octopus.agent-usage.history", context], TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken))!;
            JsonNode? LatestTree()
            {
                var update = harness.Captured.Notifications.LastOrDefault(n =>
                    n.Plugin == Id && n.Method == "view.update" && n.Args?["instanceId"]?.GetValue<string>() == instanceId);
                return update.Args?["tree"] ?? opened["tree"];
            }

            JsonNode? table = null;
            JsonNode? rescanButton = null;
            await Harness.WaitUntil(() =>
            {
                var tree = LatestTree();
                rescanButton = FindButtonByIcon(tree, rescanIcon);
                table = Find(tree, "Table");
                return rescanButton?["p"]?["loading"]?.GetValue<bool>() == false
                    && table is not null && table["p"]!["rows"]!.AsArray().Count >= 4;
            }, 10_000);

            var rows = table!["p"]!["rows"]!.AsArray().ToDictionary(
                r => r!["id"]!.GetValue<string>(),
                r => r!["cells"]!.AsArray());

            // devin|swe-2-1-medium: counted ONCE (in=4000, out=500, cache=20000, total=24500), cost=(4000*2 + 500*8 + 20000*0.2)/1e6 = $0.016 -> 0.02
            Assert.True(rows.ContainsKey("devin|swe-2-1-medium"), string.Join(", ", rows.Keys));
            var devinMed = rows["devin|swe-2-1-medium"];
            Assert.Equal("devin", devinMed[1]!.GetValue<string>());
            Assert.Equal(0.02, devinMed[2]!.GetValue<double>());
            Assert.Equal(4000, devinMed[4]!.GetValue<long>());
            Assert.Equal(500, devinMed[5]!.GetValue<long>());
            Assert.Equal(20000, devinMed[6]!.GetValue<long>());
            Assert.Equal(24500, devinMed[7]!.GetValue<long>());

            // devin|swe-2-1-high: in=10000, out=1000, cache=7000 (5000 read + 2000 write), total=18000
            Assert.True(rows.ContainsKey("devin|swe-2-1-high"), string.Join(", ", rows.Keys));
            var devinHigh = rows["devin|swe-2-1-high"];
            Assert.Equal(10000, devinHigh[4]!.GetValue<long>());
            Assert.Equal(1000, devinHigh[5]!.GetValue<long>());
            Assert.Equal(7000, devinHigh[6]!.GetValue<long>());
            Assert.Equal(18000, devinHigh[7]!.GetValue<long>());

            // opencode|deepseek-v4-flash: in=8000, out=500 (300+200 reasoning), cache=13000, total=21500, directCost=$0.25
            Assert.True(rows.ContainsKey("opencode|deepseek-v4-flash"), string.Join(", ", rows.Keys));
            var ocDs = rows["opencode|deepseek-v4-flash"];
            Assert.Equal("opencode", ocDs[1]!.GetValue<string>());
            Assert.Equal(0.25, ocDs[2]!.GetValue<double>());
            Assert.Equal(8000, ocDs[4]!.GetValue<long>());
            Assert.Equal(500, ocDs[5]!.GetValue<long>());
            Assert.Equal(13000, ocDs[6]!.GetValue<long>());
            Assert.Equal(21500, ocDs[7]!.GetValue<long>());

            // opencode|claude-sonnet-9: in=10000, out=1000, cache=10000, total=21000, fallback cost=(30000+15000+5000)/1e6 = $0.05
            Assert.True(rows.ContainsKey("opencode|claude-sonnet-9"), string.Join(", ", rows.Keys));
            var ocClaude = rows["opencode|claude-sonnet-9"];
            Assert.Equal(0.05, ocClaude[2]!.GetValue<double>());
            Assert.Equal(10000, ocClaude[4]!.GetValue<long>());
            Assert.Equal(1000, ocClaude[5]!.GetValue<long>());
            Assert.Equal(10000, ocClaude[6]!.GetValue<long>());
            Assert.Equal(21000, ocClaude[7]!.GetValue<long>());

            // Verify chart shows friendly agent display names ("Devin", "OpenCode") and average line enabled.
            var chart = Find(LatestTree(), "BarChart")!;
            Assert.True(chart["p"]!["showAverage"]!.GetValue<bool>());
            var seriesNames = chart["p"]!["series"]!.AsArray().Select(s => s!["name"]!.GetValue<string>()).ToList();
            Assert.Contains("Devin", seriesNames);
            Assert.Contains("OpenCode", seriesNames);

            // Incremental update: append a late duplicate of req-1 AND a brand-new req-3 to Devin, and complete msg-3 in OpenCode.
            using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = devinDb, Pooling = false }.ToString()))
            {
                conn.Open();
                using var dup = conn.CreateCommand();
                dup.CommandText = "INSERT INTO message_nodes (session_id, node_id, parent_node_id, chat_message, created_at, metadata) VALUES ('s1', 5, NULL, $c, $t, 'null')";
                dup.Parameters.AddWithValue("$c", $$$$"""{"role":"assistant","metadata":{"request_id":"req-1","created_at":"{{{{iso}}}}","generation_model":"swe-2-1-medium","metrics":{"input_tokens":4000,"output_tokens":500,"cache_read_tokens":20000}}}""");
                dup.Parameters.AddWithValue("$t", nowSec + 1);
                dup.ExecuteNonQuery();

                using var fresh = conn.CreateCommand();
                fresh.CommandText = "INSERT INTO message_nodes (session_id, node_id, parent_node_id, chat_message, created_at, metadata) VALUES ('s1', 6, NULL, $c, $t, '{}')";
                fresh.Parameters.AddWithValue("$c", $$$$"""{"role":"assistant","metadata":{"request_id":"req-3","created_at":"{{{{iso}}}}","generation_model":"swe-2-1-medium","metrics":{"input_tokens":1000,"output_tokens":200,"cache_read_tokens":0}}}""");
                fresh.Parameters.AddWithValue("$t", nowSec + 2);
                fresh.ExecuteNonQuery();
            }
            using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = openCodeDb, Pooling = false }.ToString()))
            {
                conn.Open();
                using var upd = conn.CreateCommand();
                upd.CommandText = "UPDATE message SET time_updated = $t, data = $d WHERE id = 'msg-3'";
                upd.Parameters.AddWithValue("$t", nowMs + 500);
                upd.Parameters.AddWithValue("$d", $$$$"""{"role":"assistant","modelID":"claude-sonnet-9","providerID":"custom","tokens":{"input":2000,"output":300,"reasoning":100,"cache":{"read":0,"write":0}},"cost":0,"time":{"created":{{{{nowMs - 100}}}},"completed":{{{{nowMs + 500}}}}}}""");
                upd.ExecuteNonQuery();
            }

            var onClick = rescanButton!["p"]!["onClick"]!["$h"]!.GetValue<string>();
            await plugin.InvokeAsync("view.event", [instanceId, onClick, new JsonArray()], TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken);

            var updatedRows = Find(LatestTree(), "Table")!["p"]!["rows"]!.AsArray().ToDictionary(
                r => r!["id"]!.GetValue<string>(),
                r => r!["cells"]!.AsArray());

            // Devin req-1 was NOT double-counted; only req-3 (+1000 in, +200 out) was added.
            Assert.Equal(5000, updatedRows["devin|swe-2-1-medium"][4]!.GetValue<long>());
            Assert.Equal(700, updatedRows["devin|swe-2-1-medium"][5]!.GetValue<long>());
            Assert.Equal(20000, updatedRows["devin|swe-2-1-medium"][6]!.GetValue<long>());

            // OpenCode msg-3 (+2000 in, +400 out including reasoning) was added without double-counting msg-2.
            Assert.Equal(12000, updatedRows["opencode|claude-sonnet-9"][4]!.GetValue<long>());
            Assert.Equal(1400, updatedRows["opencode|claude-sonnet-9"][5]!.GetValue<long>());
            Assert.Equal(10000, updatedRows["opencode|claude-sonnet-9"][6]!.GetValue<long>());

            await plugin.InvokeAsync("view.close", [instanceId], TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken);
        }
        finally
        {
            try { Directory.Delete(home, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task HistoryView_OpensAndRenders_WithoutSessionRecords()
    {
        var (harness, manager, _) = await StartAsync();
        await using var __ = harness;
        var context = new JsonObject { ["instanceId"] = "tab:1", ["visible"] = true };
        var json = await manager.Find(Id)!.InvokeAsync("view.open", ["view", "octopus.agent-usage.history", context], TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken);
        var tree = JsonNode.Parse(json)!["tree"]!.ToJsonString();
        Assert.Contains("\"Segmented\"", tree);
        // The bill export (issue #5) starts from the history tab.
        Assert.Contains("lucide:receipt-text", tree);
        await manager.Find(Id)!.InvokeAsync("view.close", ["tab:1"], TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken);
    }

    private static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }

    /// <summary>The app's agent, workspace and indicator modules, answering with fixed data.</summary>
    private sealed class FakeAgents(bool includeFsScopes = true) : IPluginApiModule
    {
        private readonly ConcurrentDictionary<string, (PluginHost Plugin, PluginSubscription Subscription)> _signals = new();

        public JsonObject? Indicator { get; private set; }

        /// <summary>Every probe the plugin asked for: "agent:account" (the account empty for the default).</summary>
        public ConcurrentQueue<string> Probes { get; } = new();

        public ConcurrentQueue<string> ProbeRequests { get; } = new();

        public JsonNode? CursorUsageData { get; set; }
        public string? CursorUsageError { get; set; }

        /// <summary>Agent ids whose next probe should fail once, then succeed normally.</summary>
        public ConcurrentDictionary<string, bool> FailNextProbes { get; } = new();

        /// <summary>The accounts the host "finds" for an agent: (key, label).</summary>
        public ConcurrentDictionary<string, (string Key, string Label)[]> Accounts { get; } = new();

        private JsonArray AccountsOf(string agent)
        {
            var list = new JsonArray();
            foreach (var (key, label) in Accounts.GetValueOrDefault(agent) ?? [])
            {
                list.Add((JsonNode)new JsonObject { ["key"] = key, ["label"] = label });
            }
            return list;
        }

        public void Register(PluginApiRouter router)
        {
            router.Request("agents.list", (_, _) =>
            {
                var list = new JsonArray();
                foreach (var (id, name) in new[]
                {
                    ("claude", "Claude Code"), ("codex", "Codex CLI"), ("agy", "Antigravity CLI"),
                    ("copilot", "GitHub Copilot CLI"), ("grok", "Grok CLI"), ("cursor", "Cursor"), ("opencode", "OpenCode"),
                    ("devin", "Devin CLI"),
                })
                {
                    list.Add((JsonNode)new JsonObject { ["id"] = id, ["name"] = name, ["installed"] = true });
                }
                return Task.FromResult(PluginReply.Of(list));
            });
            router.Request("agents.runProbe", (call, _) =>
            {
                var agentId = call.String("agentId");
                var probe = call.String("probe");
                Probes.Enqueue($"{agentId}:{call.String("account")}");
                ProbeRequests.Enqueue($"{agentId}:{probe}:{call.String("account")}");
                if (agentId is not null && FailNextProbes.TryRemove(agentId, out var _))
                {
                    return Task.FromResult(PluginReply.Of(new JsonObject { ["ok"] = false, ["error"] = "NotDeclared" }));
                }
                var futureIso = DateTimeOffset.UtcNow.AddHours(3).ToString("O");
                var futureWeekIso = DateTimeOffset.UtcNow.AddDays(5).ToString("O");
                var futureMs = DateTimeOffset.UtcNow.AddDays(5).ToUnixTimeMilliseconds();
                var cursorUsageData = CursorUsageData?.DeepClone() ?? JsonNode.Parse($$"""
                    { "status": "ok", "plan": "unified_ultra", "isUnlimited": false, "credentialSource": "cli", "credentialSubjectHash": "0123456789abcdef", "windows": [
                      { "id": "cursor_models", "name": "Cursor Models", "usedPercent": 42, "windowMinutes": 10080, "resetsAt": {{futureMs}} },
                      { "id": "other_models", "name": "Other Models", "usedPercent": 12, "windowMinutes": 10080, "resetsAt": {{futureMs}} },
                      { "id": "on_demand", "name": "On-demand", "usedPercent": 8, "windowMinutes": 10080, "resetsAt": {{futureMs}} },
                      { "id": "plan", "name": "Plan", "usedPercent": 35, "windowMinutes": 10080, "resetsAt": {{futureMs}} }
                    ] }
                    """);
                return Task.FromResult(PluginReply.Of(agentId switch
                {
                    // As this machine's codex app-server answered in P0 (design 13 §3), with a weekly window added.
                    "codex" => new JsonObject
                    {
                        ["ok"] = true,
                        ["account"] = call.String("account") ?? "",
                        ["completedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        ["data"] = JsonNode.Parse("""
                            { "rateLimits": { "planType": "plus",
                              "primary": { "usedPercent": 43, "windowDurationMins": 43200, "resetsAt": 4102444800 },
                              "secondary": { "usedPercent": 61, "windowDurationMins": 10080, "resetsAt": 4102444800 } } }
                            """),
                    },
                    // As agy 1.5.15 answered for `agy --print /usage --output-format json`.
                    "agy" => new JsonObject
                    {
                        ["ok"] = true,
                        ["account"] = "",
                        ["completedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        ["data"] = JsonNode.Parse($$"""
                            { "status": "SUCCESS", "command": { "data": { "groups": [
                              { "name": "Gemini Models", "buckets": [
                                { "id": "gemini-weekly", "name": "Weekly Limit Remaining", "window": "weekly", "remaining_fraction": 0.92, "reset_time": "{{futureWeekIso}}" },
                                { "id": "gemini-5h", "name": "Five Hour Limit Remaining", "window": "5h", "remaining_fraction": 0.76, "reset_time": "{{futureIso}}" }
                              ] },
                              { "name": "Claude and GPT models", "buckets": [
                                { "id": "3p-weekly", "name": "Weekly Limit Remaining", "window": "weekly", "remaining_fraction": 1, "reset_time": "{{futureWeekIso}}" },
                                { "id": "3p-5h", "name": "Five Hour Limit Remaining", "window": "5h", "remaining_fraction": 1, "reset_time": "{{futureIso}}" }
                              ] }
                            ] } } }
                            """),
                    },
                    // As Copilot CLI's headless JSON-RPC server answers for `account.getQuota`.
                    "copilot" => new JsonObject
                    {
                        ["ok"] = true,
                        ["account"] = call.String("account") ?? "",
                        ["completedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        ["data"] = call.String("account") == "c0p110700002"
                            ? JsonNode.Parse("""{ "quotaSnapshots": { "premium_interactions": { "isUnlimitedEntitlement": true } } }""")
                            : JsonNode.Parse($$"""{ "quotaSnapshots": { "premium_interactions": { "entitlementRequests": 300, "usedRequests": 60, "remainingPercentage": 80, "resetDate": "{{futureWeekIso}}" } } }"""),
                    },
                    "cursor" when probe == "usage" => new JsonObject
                    {
                        ["ok"] = CursorUsageError is null,
                        ["error"] = CursorUsageError,
                        ["account"] = "",
                        ["completedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        ["data"] = cursorUsageData,
                    },
                    "cursor" => new JsonObject { ["ok"] = true, ["account"] = "", ["completedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ["data"] = new JsonObject { ["subscriptionTier"] = "pro" } },
                    // `devin auth status` after key-value parsing and selection; the email and team id never leave the host.
                    "devin" => new JsonObject { ["ok"] = true, ["account"] = "", ["completedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ["data"] = JsonNode.Parse("""{ "account": { "tier": "Devin Pro", "plan": "Pro" } }""") },
                    // claude auth status --json, as this machine answered (the e-mail is not selected by the probe).
                    "claude" => new JsonObject { ["ok"] = true, ["account"] = call.String("account") ?? "", ["data"] = JsonNode.Parse("""{ "loggedIn": true, "authMethod": "claude.ai", "apiProvider": "firstParty", "subscriptionType": "max", "planTier": "max_20x" }""") },
                    _ => new JsonObject { ["ok"] = false, ["error"] = "NotDeclared" },
                }));
            });
            router.Sync("agents.accounts", call => AccountsOf(call.RequiredString("agentId")).ToJsonString());
            router.Request("agents.discoverAccounts", (call, _) => Task.FromResult(PluginReply.Of(AccountsOf(call.RequiredString("agentId")))));
            router.Sync("agents.lastSignal", _ => "null");
            router.Sync("workspace.activeItem", _ => "null");
            router.Sync("app.state", _ => """{ "focused": true, "visible": true, "idleSeconds": 0 }""");
            if (includeFsScopes) router.Sync("fs.scopes", _ => "[]");

            router.Notify("indicators.create", _ => { });
            router.Notify("indicators.update", call => Indicator = call["state"]?.DeepClone() as JsonObject);
            router.Notify("indicators.remove", _ => { });
        }

        public void Subscribed(PluginHost plugin, PluginSubscription subscription)
        {
            if (subscription.Event != "agents.signal") return;
            var key = $"{subscription.Args?["agentId"]}:{subscription.Args?["channel"]}";
            _signals[key] = (plugin, subscription);
        }

        public void Signal(string agent, string channel, JsonObject payload, string account = "")
        {
            if (!_signals.TryGetValue($"{agent}:{channel}", out var target)) throw new InvalidOperationException($"The plugin does not listen to {agent}/{channel}.");
            target.Plugin.EmitTo(target.Subscription.Key, new JsonObject
            {
                ["agentId"] = agent,
                ["channel"] = channel,
                ["account"] = account,
                ["receivedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ["payload"] = payload,
            });
        }
    }
}
