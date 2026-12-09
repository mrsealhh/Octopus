using System.Text.Json.Nodes;
using Octopus.App.Plugins;
using Octopus.Platform;
using Octopus.Plugins;
using Octopus.Plugins.Catalog;
using Octopus.Plugins.Jaunt;
using Octopus.Plugins.Runtime;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests.Plugins;

public sealed class AgentDashboardBridgeTests
{
    private sealed class EmptyPaths : IAppPaths
    {
        public string DataDirectory { get; } = Path.Combine(Path.GetTempPath(), "octopus-dashboard-bridge-" + Guid.NewGuid().ToString("N"));
        public string CacheDirectory => Path.Combine(DataDirectory, "cache");
    }

    [Fact]
    public void SessionStateChanged_ExposesDashboardFields()
    {
        var paths = new EmptyPaths();
        var stateStore = new JsonPluginStateStore(paths);
        var catalog = new PluginCatalog(
            new PluginPaths(paths),
            stateStore,
            PluginHostInfo.Current(new SemanticVersion(1, 0, 0)),
            new PluginCatalogOptions());
        using var manager = new PluginManager(catalog, stateStore, new JauntPluginRuntimeFactory(), [], new PluginPaths(paths));

        var bridge = new PluginAgentBridge(manager);
        JsonObject? received = null;
        bridge.SessionStateChanged += (_, payload) => received = payload;

        bridge.NotifySessionStateChanged(
            itemId: "item-1",
            agentId: "claude",
            state: "waiting",
            phase: "plangate",
            statusDetail: "Waiting for plan approval",
            activeTool: "Run bash",
            isWaitingApproval: true);

        Assert.NotNull(received);
        Assert.Equal("item-1", received!["itemId"]?.GetValue<string>());
        Assert.Equal("claude", received["agentId"]?.GetValue<string>());
        Assert.Equal("waiting", received["state"]?.GetValue<string>());
        Assert.Equal("plangate", received["phase"]?.GetValue<string>());
        Assert.Equal("Run bash", received["activeTool"]?.GetValue<string>());
        Assert.True(received["isWaitingApproval"]?.GetValue<bool>());
    }

    [Fact]
    public void TurnFinished_ExposesErrorForFailedTurns()
    {
        var paths = new EmptyPaths();
        var stateStore = new JsonPluginStateStore(paths);
        var catalog = new PluginCatalog(
            new PluginPaths(paths),
            stateStore,
            PluginHostInfo.Current(new SemanticVersion(1, 0, 0)),
            new PluginCatalogOptions());
        using var manager = new PluginManager(catalog, stateStore, new JauntPluginRuntimeFactory(), [], new PluginPaths(paths));

        var bridge = new PluginAgentBridge(manager);
        JsonObject? received = null;
        bridge.TurnFinished += (_, payload) => received = payload;

        bridge.NotifyTurnFinished(
            itemId: "item-1",
            agentId: "opencode",
            stopReason: "error",
            cancelled: false,
            durationSeconds: 12.5,
            totalTokens: 0,
            error: "Internal error: ECONNREFUSED: Unable to connect.");

        Assert.NotNull(received);
        Assert.Equal("item-1", received!["itemId"]?.GetValue<string>());
        Assert.Equal("opencode", received["agentId"]?.GetValue<string>());
        Assert.Equal("error", received["stopReason"]?.GetValue<string>());
        Assert.False(received["cancelled"]?.GetValue<bool>());
        Assert.Equal("Internal error: ECONNREFUSED: Unable to connect.", received["error"]?.GetValue<string>());

        received = null;
        bridge.NotifyTurnFinished("item-1", "opencode", "end_turn", false, 3.2, 120);
        Assert.NotNull(received);
        Assert.Equal("end_turn", received!["stopReason"]?.GetValue<string>());
        Assert.False(received["cancelled"]?.GetValue<bool>());
        Assert.Null(received["error"]);

        received = null;
        bridge.NotifyTurnFinished("item-1", "opencode", "cancelled", true, 1.1, 0);
        Assert.NotNull(received);
        Assert.Equal("cancelled", received!["stopReason"]?.GetValue<string>());
        Assert.True(received["cancelled"]?.GetValue<bool>());
        Assert.Null(received["error"]);
    }
}
