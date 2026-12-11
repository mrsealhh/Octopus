using System.ComponentModel;
using Avalonia.Headless.XUnit;
using Octopus.Acp.Dialects;
using Octopus.Agents.Engine;
using Octopus.App.AgentGui;
using Octopus.Core.Agents;
using Octopus.Remote.Protocol;
using Xunit;

namespace Octopus.App.Tests.AgentGui;

/// <summary>The engine picker of a remote conversation works from what the host mirrored, and applies on the host.</summary>
public sealed class RemoteEngineSnapshotTests
{
    private static List<AcpSwitchableAgentMessage> HostAgents() =>
    [
        new()
        {
            Id = "claude",
            Name = "Claude Code",
            IsCurrent = true,
            CurrentBackendRef = "",
            BackendSwitch = "available",
            Models = [new() { Id = "sonnet", Label = "Claude Sonnet" }, new() { Id = "opus", Label = "Claude Opus" }],
            Efforts = [new() { Id = "low", Label = "Low" }, new() { Id = "high", Label = "High" }],
            Backends =
            [
                new() { Ref = "account:default", Label = "Default", IsDefault = true },
                new()
                {
                    Ref = "provider:ds",
                    Label = "DeepSeek",
                    Kind = AcpSwitchableBackendKinds.Provider,
                    Models = [new() { Id = "ds-chat", Label = "DeepSeek Chat", ProviderName = "DeepSeek" }],
                    Efforts = [new() { Id = "high", Label = "High" }],
                },
            ],
        },
        new()
        {
            Id = "codex",
            Name = "Codex CLI",
            BackendSwitch = "locked",
            Models = [new() { Id = "gpt-x", Label = "GPT X" }],
        },
        new() { Id = "cursor", Name = "Cursor Agent", Models = [new() { Id = "auto", Label = "Auto" }] },
    ];

    private static (RemoteEngineSnapshot Snapshot, EngineContext Context) Create()
    {
        var snapshot = new RemoteEngineSnapshot();
        snapshot.Update(HostAgents());
        return (snapshot, new EngineContext(EngineMode.Session, CurrentAgentId: "claude"));
    }

    [Fact]
    public void Snapshot_exposes_agents_backends_models_and_efforts_exactly_as_the_host_sent_them()
    {
        var (snapshot, context) = Create();
        var claude = snapshot.Agents.Find("claude")!;

        Assert.Equal(["claude", "codex", "cursor"], snapshot.Engines.ListAgents(context).Select(a => a.Id));
        Assert.Equal(EngineBackendSwitch.Available, snapshot.Engines.GetBackendSwitch(claude, context));
        Assert.Equal(EngineBackendSwitch.LockedByTeam, snapshot.Engines.GetBackendSwitch(snapshot.Agents.Find("codex")!, context));
        Assert.Equal(EngineBackendSwitch.Unavailable, snapshot.Engines.GetBackendSwitch(snapshot.Agents.Find("cursor")!, context));

        var backends = snapshot.Engines.ListBackends(claude, context);
        Assert.Equal(["account:default", "provider:ds"], backends.Select(b => b.BackendRef));
        Assert.Equal(EngineBackendKind.Provider, backends[1].Kind);

        Assert.Equal(["sonnet", "opus"], snapshot.Engines.ListModels(claude, "account:default", context).Select(m => m.Id));
        Assert.Equal(["ds-chat"], snapshot.Engines.ListModels(claude, "provider:ds", context).Select(m => m.Id));
        Assert.Equal(["low", "high"], snapshot.Engines.ListEfforts(claude, "account:default", null, context).Select(e => e.Id));
        Assert.Equal(["high"], snapshot.Engines.ListEfforts(claude, "provider:ds", null, context).Select(e => e.Id));
    }

    [Fact]
    public void Snapshot_search_spans_agents_and_providers_and_reports_the_running_backend()
    {
        var (snapshot, context) = Create();

        var hits = snapshot.Engines.Search("deepseek", context);
        var hit = Assert.Single(hits);
        Assert.Equal("provider:ds", hit.BackendRef);
        Assert.Equal("DeepSeek", hit.BackendLabel);
        Assert.Contains(snapshot.Engines.Search("auto", context), h => h.AgentId == "cursor");
        Assert.Equal("", snapshot.CurrentBackendRef);
    }

    [Fact]
    public void Message_fields_round_trip_through_the_wire_format()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(HostAgents()[0], RemoteJsonContext.Default.AcpSwitchableAgentMessage);
        var back = System.Text.Json.JsonSerializer.Deserialize(json, RemoteJsonContext.Default.AcpSwitchableAgentMessage)!;
        Assert.Equal("provider:ds", back.Backends![1].Ref);
        Assert.Equal("DeepSeek", back.Backends[1].Models![0].ProviderName);
        Assert.Equal("available", back.BackendSwitch);

        // A host that does not know the picker simply omits the new fields.
        var plain = System.Text.Json.JsonSerializer.Serialize(new AcpSwitchableAgentMessage { Id = "x", Name = "X" }, RemoteJsonContext.Default.AcpSwitchableAgentMessage);
        Assert.DoesNotContain("backends", plain, StringComparison.OrdinalIgnoreCase);

        var request = System.Text.Json.JsonSerializer.Serialize(
            new AcpSwitchAgentMessage { ItemId = "i", TargetAgentId = "claude", ApplyBackend = true, TargetBackendRef = "provider:ds", TargetModelId = "ds-chat" },
            RemoteJsonContext.Default.AcpSwitchAgentMessage);
        var parsed = System.Text.Json.JsonSerializer.Deserialize(request, RemoteJsonContext.Default.AcpSwitchAgentMessage)!;
        Assert.True(parsed.ApplyBackend);
        Assert.Equal("provider:ds", parsed.TargetBackendRef);
        Assert.Equal("ds-chat", parsed.TargetModelId);
    }

    [AvaloniaFact]
    public async Task Picker_over_a_snapshot_applies_a_provider_model_through_the_host()
    {
        var (snapshot, _) = Create();
        var host = new FakeHost(snapshot);
        var picker = new EnginePickerViewModel(snapshot.Engines, snapshot.Agents, host);

        host.Composer.IsModelPickerOpen = true;
        Assert.Equal(EngineBackendSwitch.Available, picker.BackendSwitch);
        Assert.Equal(3, picker.Agents.Count);

        picker.PreviewBackend("provider:ds");
        Assert.False(picker.IsPreviewCurrentEngine);
        var model = Assert.Single(picker.VisibleModels);
        model.SelectCommand.Execute(null);
        await Task.Yield();

        var (agent, target) = Assert.Single(host.Commits);
        Assert.Equal("claude", agent);
        Assert.Equal("provider:ds", target.BackendRef);
        Assert.True(target.ApplyBackend);
        Assert.Equal("ds-chat", target.ModelId);
        Assert.False(picker.IsOpen);
    }

    [AvaloniaFact]
    public async Task Picker_keeps_other_engines_read_only_while_a_turn_is_running()
    {
        var (snapshot, _) = Create();
        var host = new FakeHost(snapshot) { TurnActive = true };
        var picker = new EnginePickerViewModel(snapshot.Engines, snapshot.Agents, host);

        host.Composer.IsModelPickerOpen = true;
        picker.PreviewAgent("cursor");
        Assert.True(picker.ShowActiveRunGuard);
        Assert.False(picker.CanCommit);

        picker.VisibleModels.Single().SelectCommand.Execute(null);
        await Task.Yield();

        Assert.Empty(host.Commits);
        Assert.True(picker.IsOpen);
    }

    private sealed class FakeHost(RemoteEngineSnapshot snapshot) : IEngineSessionHost
    {
        public event PropertyChangedEventHandler? PropertyChanged
        {
            add { }
            remove { }
        }

        public AgentComposerCapabilities Composer { get; } = new(
            new AgentDefinition { Id = "claude", Name = "Claude Code" },
            GenericAcpDialect.Instance,
            PermissionModes.Default,
            null,
            null,
            null);

        public List<(string Agent, SessionEngineTarget Target)> Commits { get; } = [];
        public bool TurnActive { get; set; }
        public string AgentId => "claude";
        public string AgentName => "Claude Code";
        public string CurrentBackendRef => snapshot.CurrentBackendRef;
        public string? CurrentBackendLabel => snapshot.CurrentBackendLabel;
        public bool IsTurnActive => TurnActive;
        public bool IsSwitchingAgent => false;
        public bool HasConversation => true;
        public bool HasPendingHandoff => false;
        public bool SwitchCarryContext { get; set; } = true;
        public bool IsAgentPickerOpen { get; set; }

        public EngineContext CreateEngineContext() => new(EngineMode.Session, CurrentAgentId: AgentId);

        public Task<bool> CommitEngineAsync(string agentId, SessionEngineTarget target)
        {
            Commits.Add((agentId, target));
            return Task.FromResult(true);
        }

        public void StopTurn()
        {
        }
    }
}
