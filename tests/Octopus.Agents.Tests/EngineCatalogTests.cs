using Octopus.Agents.Engine;
using Octopus.Agents.Providers;
using Octopus.Core.Agents;
using Octopus.Core.Settings;
using Octopus.Platform;
using Octopus.Storage;

namespace Octopus.Agents.Tests;

public sealed class EngineCatalogTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "octopus-engine-test-" + Guid.NewGuid().ToString("N"));
    private readonly ModelProviderService _providers;
    private readonly AgentSettings _settings = new();
    private readonly HashSet<string> _installed = new(StringComparer.OrdinalIgnoreCase) { "claude", "codex", "cursor", "aider" };
    private readonly Dictionary<string, List<AgentAccountRecord>> _accounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly FakeDiscovery _discovery = new();
    private bool _teamEnforced;

    public EngineCatalogTests()
    {
        Directory.CreateDirectory(_dir);
        _providers = new ModelProviderService(new JsonProviderStore(new DirPaths(_dir)), new NullSecrets());
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private EngineCatalog Create() => new(
        Builtins.All,
        new FakeScanner(_installed),
        () => _settings,
        _providers,
        new AgentCommandCompiler(new TestShellBuilder()),
        _discovery,
        def => _accounts.TryGetValue(def.Id, out var list) ? list : [],
        isTeamProviderEnforced: _ => _teamEnforced);

    private static EngineContext Session(string current = "claude", params string[] used) =>
        new(EngineMode.Session, CurrentAgentId: current, SessionAgentIds: new HashSet<string>(used, StringComparer.OrdinalIgnoreCase));

    private async Task<ModelProviderRecord> AddProviderAsync(
        string name,
        ProviderProtocol protocol,
        bool allowTunnel = true,
        params ManagedModelSpec[] models) =>
        await _providers.SaveAsync(new ModelProviderRecord
        {
            Name = name,
            Protocol = protocol,
            BaseUrl = "https://gw.example/v1",
            AllowRemoteTunnel = allowTunnel,
            Models = [.. models],
        }, "sk-test");

    private static AgentAccountRecord Account(string agentId, string id, string label, bool isDefault = false) => new()
    {
        Id = id,
        AgentId = agentId,
        Label = label,
        Origin = isDefault ? AccountOrigin.Default : AccountOrigin.Managed,
    };

    [Fact]
    public void Session_lists_only_installed_enabled_acp_agents_current_first()
    {
        _settings.Profiles["codex"] = new AgentProfile { Enabled = false };

        var agents = Create().ListAgents(Session("cursor", "claude"));

        Assert.Equal("cursor", agents[0].Id);
        Assert.True(agents[0].IsCurrent);
        Assert.Equal("claude", agents[1].Id);
        Assert.True(agents[1].WasInSession);
        Assert.DoesNotContain(agents, a => a.Id == "codex");
        Assert.DoesNotContain(agents, a => a.Id == "gemini");
        Assert.All(agents, a => Assert.True(a.SupportsAcp));
    }

    [Fact]
    public void Session_keeps_current_agent_even_when_not_installed_or_disabled()
    {
        _settings.Profiles["amp"] = new AgentProfile { Enabled = false };
        var agents = Create().ListAgents(Session("amp"));
        Assert.Equal("amp", agents[0].Id);
    }

    [Fact]
    public void Launch_mode_lists_terminal_only_agents_too()
    {
        var launch = Create().ListAgents(new EngineContext(EngineMode.Launch));
        Assert.Contains(launch, a => a.Id == "aider" && !a.SupportsAcp);
        var session = Create().ListAgents(Session());
        Assert.DoesNotContain(session, a => a.Id == "aider");
    }

    [Fact]
    public void Default_agent_sorts_ahead_of_alphabetical_order()
    {
        _settings.DefaultAgentId = "cursor";
        var agents = Create().ListAgents(new EngineContext(EngineMode.Launch));
        Assert.Equal("cursor", agents[0].Id);
    }

    [Fact]
    public async Task Single_default_account_and_no_provider_hides_backend_choice()
    {
        var claude = Builtins.Get("claude");
        var catalog = Create();
        var ctx = Session();

        Assert.Equal(EngineBackendSwitch.Unavailable, catalog.GetBackendSwitch(claude, ctx));
        Assert.Single(catalog.ListBackends(claude, ctx));

        await AddProviderAsync("Gateway", ProviderProtocol.Anthropic);
        Assert.Equal(EngineBackendSwitch.Available, catalog.GetBackendSwitch(claude, ctx));
    }

    [Fact]
    public void Two_accounts_make_backend_switchable_without_any_provider()
    {
        _accounts["claude"] =
        [
            Account("claude", "default", "Default", isDefault: true),
            Account("claude", "work", "Work"),
        ];
        var backends = Create().ListBackends(Builtins.Get("claude"), Session());

        Assert.Equal(["account:default", "account:work"], backends.Select(b => b.BackendRef));
        Assert.True(backends[0].IsDefaultChoice);
        Assert.Equal(EngineBackendSwitch.Available, Create().GetBackendSwitch(Builtins.Get("claude"), Session()));
    }

    [Fact]
    public async Task Provider_is_offered_only_to_agents_speaking_its_protocol()
    {
        var anthropic = await AddProviderAsync("Anthropic GW", ProviderProtocol.Anthropic);
        var catalog = Create();

        Assert.Contains(catalog.ListBackends(Builtins.Get("claude"), Session()), b => b.BackendRef == AgentBackendRefs.Provider(anthropic.Id));
        Assert.DoesNotContain(catalog.ListBackends(Builtins.Get("codex"), Session("codex")), b => b.Kind == EngineBackendKind.Provider);
    }

    [Fact]
    public async Task Agent_without_provider_support_never_offers_a_provider()
    {
        await AddProviderAsync("Anthropic GW", ProviderProtocol.Anthropic);
        await AddProviderAsync("OpenAI GW", ProviderProtocol.OpenAIChat);
        var cursor = Builtins.Get("cursor");
        Assert.Equal(EngineBackendSwitch.Unavailable, Create().GetBackendSwitch(cursor, Session("cursor")));
    }

    [Fact]
    public async Task Disabled_provider_is_not_offered()
    {
        var provider = await AddProviderAsync("Anthropic GW", ProviderProtocol.Anthropic);
        _providers.SetEnabled(provider.Id, false);
        Assert.Equal(EngineBackendSwitch.Unavailable, Create().GetBackendSwitch(Builtins.Get("claude"), Session()));
    }

    [Fact]
    public async Task Team_policy_locks_the_backend_and_hides_the_list()
    {
        await AddProviderAsync("Anthropic GW", ProviderProtocol.Anthropic);
        _teamEnforced = true;
        var catalog = Create();

        Assert.Equal(EngineBackendSwitch.LockedByTeam, catalog.GetBackendSwitch(Builtins.Get("claude"), Session()));
        Assert.Empty(catalog.ListBackends(Builtins.Get("claude"), Session()));
        Assert.Equal(EngineBackendSwitch.Unavailable, catalog.GetBackendSwitch(Builtins.Get("cursor"), Session("cursor")));
    }

    [Fact]
    public async Task Remote_host_offers_follow_global_plus_tunnel_providers_only()
    {
        _accounts["claude"] = [Account("claude", "default", "Default", true), Account("claude", "work", "Work")];
        var shared = await AddProviderAsync("Shared", ProviderProtocol.Anthropic);
        await AddProviderAsync("Private", ProviderProtocol.Anthropic, allowTunnel: false);
        var ctx = new EngineContext(EngineMode.Launch, IsRemoteHost: true);

        var backends = Create().ListBackends(Builtins.Get("claude"), ctx);

        Assert.Equal(["", AgentBackendRefs.Tunnel(shared.Id)], backends.Select(b => b.BackendRef));
        Assert.Equal(EngineBackendKind.Tunnel, backends[1].Kind);
    }

    [Fact]
    public async Task Provider_models_list_enabled_specs_only_with_provider_name()
    {
        var provider = await AddProviderAsync("DeepSeek", ProviderProtocol.Anthropic, true,
            new ManagedModelSpec { Id = "ds-chat", DisplayName = "DeepSeek Chat", Tier = ModelSlotTier.Balanced },
            new ManagedModelSpec { Id = "ds-off", Enabled = false });

        var models = Create().ListModels(Builtins.Get("claude"), AgentBackendRefs.Provider(provider.Id), Session());

        var model = Assert.Single(models);
        Assert.Equal("ds-chat", model.Id);
        Assert.Equal("DeepSeek Chat", model.Label);
        Assert.Equal("Balanced", model.Note);
        Assert.Equal("DeepSeek", model.ProviderName);
    }

    [Fact]
    public void Native_models_come_from_catalog_and_keep_the_users_own_model()
    {
        _settings.Profiles["claude"] = new AgentProfile { Model = "my-custom-model" };
        var models = Create().ListModels(Builtins.Get("claude"), "account:default", Session());

        Assert.Contains(models, m => m.Id == "sonnet");
        Assert.Contains(models, m => m.Id == "my-custom-model");
        Assert.All(models, m => Assert.Null(m.ProviderName));
    }

    [Fact]
    public void Agent_without_model_capability_gets_no_models()
    {
        var def = new AgentDefinition { Id = "bare", Name = "Bare" };
        _settings.DefaultModel = "gpt-x";
        Assert.Empty(Create().ListModels(def, null, new EngineContext(EngineMode.Launch)));
    }

    [Fact]
    public async Task Efforts_narrow_to_the_models_supported_levels_on_a_provider()
    {
        var provider = await AddProviderAsync("GW", ProviderProtocol.Anthropic, true,
            new ManagedModelSpec { Id = "m1", SupportedEfforts = ["low", "high"] });
        var catalog = Create();
        var claude = Builtins.Get("claude");

        var narrowed = catalog.ListEfforts(claude, AgentBackendRefs.Provider(provider.Id), "m1", Session());
        var native = catalog.ListEfforts(claude, "account:default", "sonnet", Session());

        Assert.Equal(["low", "high"], narrowed.Select(e => e.Id));
        Assert.Equal(["low", "medium", "high", "xhigh", "max"], native.Select(e => e.Id));
        Assert.Empty(catalog.ListEfforts(Builtins.Get("cursor"), null, "auto", Session("cursor")));
    }

    [Fact]
    public void Efforts_apply_per_model_narrowing_of_the_catalog()
    {
        var haiku = Create().ListEfforts(Builtins.Get("claude"), "account:default", "haiku", Session());
        Assert.Equal(["low", "medium", "high"], haiku.Select(e => e.Id));
    }

    [Fact]
    public async Task Search_matches_every_word_across_agents_and_providers()
    {
        var provider = await AddProviderAsync("DeepSeek", ProviderProtocol.Anthropic, true,
            new ManagedModelSpec { Id = "ds-chat", DisplayName = "DeepSeek Chat" });
        var catalog = Create();

        var byProvider = catalog.Search("deepseek chat", Session());
        var hit = Assert.Single(byProvider);
        Assert.Equal("claude", hit.AgentId);
        Assert.Equal(AgentBackendRefs.Provider(provider.Id), hit.BackendRef);
        Assert.Equal("DeepSeek", hit.BackendLabel);

        var cross = catalog.Search("opus", Session("claude"));
        Assert.Contains(cross, h => h.AgentId == "claude");
        Assert.Contains(cross, h => h.AgentId == "cursor");
        Assert.True(cross[0].IsCurrentAgent);

        Assert.Empty(catalog.Search("   ", Session()));
        Assert.Empty(catalog.Search("zzz-no-such-model", Session()));
    }

    [Fact]
    public void Search_respects_the_limit() =>
        Assert.Single(Create().Search("claude", Session(), limit: 1));

    [Fact]
    public async Task Discovery_merges_reported_models_ahead_of_the_catalog()
    {
        _discovery.Result = [new AgentOption { Id = "opus", Label = "Opus (live)" }, new AgentOption { Id = "brand-new" }];
        var models = await Create().DiscoverModelsAsync(Builtins.Get("claude"), "account:default", Session(), refresh: true, CancellationToken.None);

        Assert.Equal("opus", models[0].Id);
        Assert.Equal("Opus (live)", models[0].Label);
        Assert.Equal("brand-new", models[1].Id);
        Assert.Contains(models, m => m.Id == "sonnet");
        Assert.Equal(1, models.Count(m => m.Id == "opus"));
        Assert.True(_discovery.LastRefresh);
    }

    [Fact]
    public async Task Discovery_is_skipped_for_providers_and_remote_hosts()
    {
        var provider = await AddProviderAsync("GW", ProviderProtocol.Anthropic, true, new ManagedModelSpec { Id = "m1" });
        _discovery.Result = [new AgentOption { Id = "should-not-appear" }];
        var catalog = Create();

        var viaProvider = await catalog.DiscoverModelsAsync(
            Builtins.Get("claude"), AgentBackendRefs.Provider(provider.Id), Session(), false, CancellationToken.None);
        var remote = await catalog.DiscoverModelsAsync(
            Builtins.Get("claude"), null, new EngineContext(EngineMode.Launch, IsRemoteHost: true), false, CancellationToken.None);

        Assert.Equal(["m1"], viaProvider.Select(m => m.Id));
        Assert.DoesNotContain(remote, m => m.Id == "should-not-appear");
        Assert.Equal(0, _discovery.Calls);
    }

    [Fact]
    public async Task Discovery_passes_the_selected_accounts_config_directory()
    {
        _accounts["claude"] = [Account("claude", "default", "Default", true), new AgentAccountRecord
        {
            Id = "work",
            AgentId = "claude",
            Label = "Work",
            Directory = "/tmp/claude-work",
        }];
        _discovery.Result = [new AgentOption { Id = "x" }];

        await Create().DiscoverModelsAsync(Builtins.Get("claude"), "account:work", Session(), false, CancellationToken.None);

        Assert.Equal("/tmp/claude-work", _discovery.LastEnvironment?["CLAUDE_CONFIG_DIR"]);
    }

    [Fact]
    public void Remote_host_backends_include_host_providers_before_local_tunnel_providers()
    {
        var hostProvider = new ModelProviderRecord
        {
            Id = "cloud-anthropic",
            Name = "Cloud Anthropic",
            Protocol = ProviderProtocol.Anthropic,
            Enabled = true,
            Models = [new ManagedModelSpec { Id = "claude-sonnet-4-6", DisplayName = "Claude Sonnet 4.6", Enabled = true }],
        };
        var tunnelProvider = new ModelProviderRecord
        {
            Id = "local-tunnel",
            Name = "Local Tunnel",
            Protocol = ProviderProtocol.Anthropic,
            Enabled = true,
            AllowRemoteTunnel = true,
            Models = [new ManagedModelSpec { Id = "claude-opus-4-6", DisplayName = "Claude Opus 4.6", Enabled = true }],
        };

        var backends = EngineRules.BuildBackends([], [tunnelProvider], isRemoteHost: true, remoteHostProviders: [hostProvider]);

        Assert.Equal(3, backends.Count);
        Assert.Equal("", backends[0].BackendRef);
        Assert.Equal(AgentBackendRefs.Provider("cloud-anthropic"), backends[1].BackendRef);
        Assert.Equal(EngineBackendKind.Provider, backends[1].Kind);
        Assert.Equal(AgentBackendRefs.Tunnel("local-tunnel"), backends[2].BackendRef);
        Assert.Equal(EngineBackendKind.Tunnel, backends[2].Kind);
    }

    private sealed class FakeDiscovery : IModelDiscovery
    {
        public IReadOnlyList<AgentOption> Result { get; set; } = [];
        public int Calls { get; private set; }
        public bool LastRefresh { get; private set; }
        public IReadOnlyDictionary<string, string>? LastEnvironment { get; private set; }

        public Task<IReadOnlyList<AgentOption>> DiscoverAsync(
            AgentDefinition definition,
            string executable,
            bool refresh = false,
            CancellationToken cancellationToken = default,
            IReadOnlyDictionary<string, string>? environmentOverrides = null)
        {
            Calls++;
            LastRefresh = refresh;
            LastEnvironment = environmentOverrides;
            return Task.FromResult(Result);
        }
    }

    private sealed class FakeScanner(HashSet<string> installed) : IAgentScanner
    {
        public AgentScanResult Current { get; } = new();
        public bool IsScanning => false;
        public event EventHandler? Changed { add { } remove { } }
        public Task LoadCacheAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<AgentScanResult> ScanAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);

        public AgentInstallation? Find(string agentId) =>
            installed.Contains(agentId) ? new AgentInstallation { AgentId = agentId, Path = "/usr/bin/" + agentId, Version = "1.0.0" } : null;
    }

    private sealed class DirPaths(string dir) : IAppPaths
    {
        public string DataDirectory => dir;
        public string CacheDirectory => dir;
        public string LogDirectory => dir;
    }

    private sealed class NullSecrets : ISecretStore
    {
        private readonly Dictionary<(string, string), string> _map = [];
        public bool IsAvailable => true;
        public Task<string?> GetAsync(string service, string key, CancellationToken cancellationToken = default) =>
            Task.FromResult(_map.GetValueOrDefault((service, key)));

        public Task SetAsync(string service, string key, string secret, CancellationToken cancellationToken = default)
        {
            _map[(service, key)] = secret;
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string service, string key, CancellationToken cancellationToken = default)
        {
            _map.Remove((service, key));
            return Task.CompletedTask;
        }
    }
}
