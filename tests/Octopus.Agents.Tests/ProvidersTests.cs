using System.Text.Json;
using Octopus.Agents.Providers;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Storage;

namespace Octopus.Agents.Tests;

public sealed class ProvidersTests : IDisposable
{
    private readonly string _tempDir;
    private readonly TestAppPaths _paths;
    private readonly InMemorySecretStore _secrets;
    private readonly JsonProviderStore _store;
    private readonly ModelProviderService _service;
    private readonly ProviderMaterializer _materializer;
    private readonly IAgentCatalog _catalog;

    public ProvidersTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "octopus-providers-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _paths = new TestAppPaths(_tempDir);
        _secrets = new InMemorySecretStore();
        _store = new JsonProviderStore(_paths);
        _service = new ModelProviderService(_store, _secrets);
        _materializer = new ProviderMaterializer(_paths);
        _catalog = new AgentCatalog(_paths);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task Save_stores_secret_only_in_secret_store_never_in_providers_json()
    {
        const string realSecret = "sk-ant-super-secret-value-998877";
        var saved = await _service.SaveAsync(new ModelProviderRecord
        {
            Name = "Corp Gateway",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "https://gw.corp.internal/anthropic",
            Models =
            [
                new ManagedModelSpec { Id = "claude-sonnet-4-5", DisplayName = "Sonnet 4.5", Tier = ModelSlotTier.Balanced },
            ],
        }, realSecret);

        Assert.True(await _service.HasSecretAsync(saved.Id));
        Assert.Equal(realSecret, await _service.ReadSecretAsync(saved.Id));

        var jsonOnDisk = await File.ReadAllTextAsync(Path.Combine(_tempDir, "providers.json"));
        Assert.Contains("Corp Gateway", jsonOnDisk);
        Assert.DoesNotContain(realSecret, jsonOnDisk);

        await _service.RemoveAsync(saved.Id);
        Assert.False(await _service.HasSecretAsync(saved.Id));
        Assert.Null(_service.Find(saved.Id));
    }

    [Fact]
    public async Task Compatible_providers_filter_by_agent_protocol_and_remote_tunnel_flag()
    {
        var anthropic = await _service.SaveAsync(new ModelProviderRecord
        {
            Name = "Anthropic GW",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "https://gw.example/anthropic",
            AllowRemoteTunnel = true,
        }, "k1");

        var openai = await _service.SaveAsync(new ModelProviderRecord
        {
            Name = "OpenAI GW",
            Protocol = ProviderProtocol.OpenAIResponses,
            BaseUrl = "https://gw.example/v1",
            AllowRemoteTunnel = false,
        }, "k2");

        var geminiOfficial = await _service.SaveAsync(new ModelProviderRecord
        {
            Name = "Gemini Official",
            Protocol = ProviderProtocol.GeminiOfficialKey,
            BaseUrl = "",
            AllowRemoteTunnel = true,
        }, "k3");

        var claude = _catalog.Find("claude")!;
        var codex = _catalog.Find("codex")!;
        var agy = _catalog.Find("agy")!;
        var opencode = _catalog.Find("opencode")!;

        Assert.Single(_service.ListCompatibleProviders(claude), p => p.Id == anthropic.Id);
        Assert.Single(_service.ListCompatibleProviders(codex), p => p.Id == openai.Id);
        Assert.Empty(_service.ListCompatibleProviders(codex, requireRemoteTunnel: true));
        Assert.Single(_service.ListCompatibleProviders(agy), p => p.Id == geminiOfficial.Id);
        Assert.Equal(3, _service.ListCompatibleProviders(opencode).Count);
        Assert.Equal(2, _service.ListCompatibleProviders(opencode, requireRemoteTunnel: true).Count);
    }

    [Fact]
    public void Materialize_claude_sets_env_tier_slots_isolated_config_dir_and_unsets_conflicting_key()
    {
        var claude = _catalog.Find("claude")!;
        var provider = new ModelProviderRecord
        {
            Id = "corp-gw",
            Name = "Corp GW",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "https://gw.corp.example/anthropic",
            AuthEnvPreference = "ANTHROPIC_AUTH_TOKEN",
            IsolateConfigDir = true,
            Models =
            [
                new ManagedModelSpec { Id = "corp-opus", Tier = ModelSlotTier.Flagship, Enabled = true },
                new ManagedModelSpec { Id = "corp-sonnet", Tier = ModelSlotTier.Balanced, Enabled = true },
                new ManagedModelSpec { Id = "corp-haiku", Tier = ModelSlotTier.Fast, Enabled = true },
            ],
        };

        var result = _materializer.Materialize(claude, provider, "secret-token-123");

        Assert.Equal("https://gw.corp.example/anthropic", result.Environment["ANTHROPIC_BASE_URL"]);
        Assert.Equal("secret-token-123", result.Environment["ANTHROPIC_AUTH_TOKEN"]);
        Assert.False(result.Environment.ContainsKey("ANTHROPIC_API_KEY"));
        Assert.Contains("ANTHROPIC_API_KEY", result.UnsetEnvironment);
        Assert.Equal("corp-opus", result.Environment["ANTHROPIC_DEFAULT_OPUS_MODEL"]);
        Assert.Equal("corp-sonnet", result.Environment["ANTHROPIC_DEFAULT_SONNET_MODEL"]);
        Assert.Equal("corp-haiku", result.Environment["ANTHROPIC_DEFAULT_HAIKU_MODEL"]);
        Assert.True(result.Environment.TryGetValue("CLAUDE_CONFIG_DIR", out var isolatedDir));
        Assert.True(Directory.Exists(isolatedDir));
        Assert.StartsWith(_tempDir, isolatedDir);
        Assert.Equal("0", result.Environment[ProviderMaterializer.ClaudeAutoModeServerEnvName]);
    }

    [Fact]
    public void Materialize_claude_auto_mode_server_defaults_disabled_and_can_be_enabled_per_provider()
    {
        var claude = _catalog.Find("claude")!;
        var provider = new ModelProviderRecord
        {
            Id = "custom-anthropic",
            Name = "Custom Anthropic",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "https://gateway.example",
            EnableAutoModeServer = true,
        };

        var enabledResult = _materializer.Materialize(claude, provider, "sk-test");
        Assert.False(enabledResult.Environment.ContainsKey(ProviderMaterializer.ClaudeAutoModeServerEnvName));
        Assert.DoesNotContain(ProviderMaterializer.ClaudeAutoModeServerEnvName, ProviderMaterializer.BuildPreviewText(provider));

        provider.EnableAutoModeServer = false;
        var disabledResult = _materializer.Materialize(claude, provider, "sk-test");
        Assert.Equal("0", disabledResult.Environment[ProviderMaterializer.ClaudeAutoModeServerEnvName]);
        Assert.Contains($"{ProviderMaterializer.ClaudeAutoModeServerEnvName}=\"0\"", ProviderMaterializer.BuildPreviewText(provider));

        var tunnelDefault = _materializer.MaterializeTunnel(claude, new RemoteTunnelProviderSpec
        {
            GrantToken = "grant_12345678",
            DisplayName = "Remote GW",
            Protocol = ProviderProtocol.Anthropic,
        }, "http://127.0.0.1:49602/t/grant_12345678");
        Assert.Equal("0", tunnelDefault.Environment[ProviderMaterializer.ClaudeAutoModeServerEnvName]);

        var tunnelEnabled = _materializer.MaterializeTunnel(claude, new RemoteTunnelProviderSpec
        {
            GrantToken = "grant_87654321",
            DisplayName = "Remote GW",
            Protocol = ProviderProtocol.Anthropic,
            EnableAutoModeServer = true,
        }, "http://127.0.0.1:49602/t/grant_87654321");
        Assert.False(tunnelEnabled.Environment.ContainsKey(ProviderMaterializer.ClaudeAutoModeServerEnvName));
    }

    [Fact]
    public void Materialize_codex_generates_isolated_codex_home_config_toml_and_catalog()
    {
        var codex = _catalog.Find("codex")!;
        var provider = new ModelProviderRecord
        {
            Id = "codex-gw",
            Name = "Codex Proxy",
            Protocol = ProviderProtocol.OpenAIResponses,
            BaseUrl = "https://proxy.example/v1",
            Models =
            [
                new ManagedModelSpec
                {
                    Id = "gpt-5.4",
                    DisplayName = "GPT 5.4",
                    Enabled = true,
                    SupportedEfforts = ["low", "high"],
                },
            ],
        };

        var result = _materializer.Materialize(codex, provider, "sk-codex-key", selectedModelId: "gpt-5.4");

        Assert.True(result.Environment.TryGetValue("CODEX_HOME", out var codexHome));
        Assert.StartsWith(_tempDir, codexHome);
        Assert.Equal("sk-codex-key", result.Environment[ProviderMaterializer.ProviderKeyEnvName]);

        var configPath = Path.Combine(codexHome, "config.toml");
        var tomlBytes = File.ReadAllBytes(configPath);
        Assert.False(tomlBytes is [0xEF, 0xBB, 0xBF, ..], "config.toml must be written without a UTF-8 BOM.");
        var toml = File.ReadAllText(configPath);
        Assert.Contains("model_provider = \"octopus\"", toml);
        Assert.Contains("base_url = \"https://proxy.example/v1\"", toml);
        Assert.Contains($"env_key = \"{ProviderMaterializer.ProviderKeyEnvName}\"", toml);
        Assert.Contains("wire_api = \"responses\"", toml);
        Assert.Contains("requires_openai_auth = false", toml);

        var catalogPath = Path.Combine(codexHome, "catalog.json");
        var catalogBytes = File.ReadAllBytes(catalogPath);
        Assert.False(catalogBytes is [0xEF, 0xBB, 0xBF, ..], "catalog.json must be written without a UTF-8 BOM for Codex CLI serde_json.");
        var catalogJson = File.ReadAllText(catalogPath);
        using var doc = JsonDocument.Parse(catalogJson);
        var model = doc.RootElement.GetProperty("models")[0];
        Assert.Equal("gpt-5.4", model.GetProperty("slug").GetString());

        // Current Codex CLI rejects the whole catalog ("missing field `shell_type`") if any of these are absent.
        foreach (var required in new[] { "shell_type", "supported_in_api", "support_verbosity", "truncation_policy", "experimental_supported_tools", "base_instructions" })
        {
            Assert.True(model.TryGetProperty(required, out _), $"catalog.json model entry must contain '{required}'.");
        }
        Assert.False(string.IsNullOrWhiteSpace(model.GetProperty("base_instructions").GetString()));
    }

    [Fact]
    public void Materialize_codex_openaichat_and_empty_models_avoids_codex_config_rejection()
    {
        var codex = _catalog.Find("codex")!;
        var provider = new ModelProviderRecord
        {
            Id = "codex-chat-gw",
            Name = "Custom Chat Relay",
            Protocol = ProviderProtocol.OpenAIChat,
            BaseUrl = "https://relay.example/v1",
            Models = [],
        };

        // Seed a stale catalog.json first to ensure it gets cleaned up when no models are configured.
        var seededDir = Path.Combine(_paths.DataDirectory, "provider-homes", "codex", "codex-chat-gw");
        Directory.CreateDirectory(seededDir);
        var staleCatalog = Path.Combine(seededDir, "catalog.json");
        File.WriteAllText(staleCatalog, """{"models":[]}""");

        var result = _materializer.Materialize(codex, provider, "sk-chat-key", selectedModelId: null);

        var codexHome = result.Environment["CODEX_HOME"];
        var toml = File.ReadAllText(Path.Combine(codexHome, "config.toml"));
        Assert.Contains("model_provider = \"octopus\"", toml);
        Assert.Contains("wire_api = \"responses\"", toml);
        Assert.DoesNotContain("wire_api = \"chat\"", toml);
        Assert.Contains("requires_openai_auth = false", toml);
        Assert.DoesNotContain("model_catalog_json", toml);
        Assert.False(File.Exists(staleCatalog), "Empty catalog.json causes Codex to reject config.toml and fall back to OpenAI auth.");
    }

    [Fact]
    public void Materialize_codex_does_not_leak_commented_native_sections()
    {
        var fakeHome = Path.Combine(_tempDir, "fake-home");
        var nativeCodexDir = Path.Combine(fakeHome, ".codex");
        Directory.CreateDirectory(nativeCodexDir);
        File.WriteAllText(Path.Combine(nativeCodexDir, "config.toml"),
            """
            [projects."/work/demo"]
            trust_level = "trusted"

            [model_providers.legacy] # old provider comment
            wire_api = "chat"
            base_url = "https://legacy.example/v1"
            """);

        var materializer = new ProviderMaterializer(_paths, fakeHome);
        var codex = _catalog.Find("codex")!;
        var provider = new ModelProviderRecord
        {
            Id = "codex-clean",
            Name = "Clean Proxy",
            Protocol = ProviderProtocol.OpenAIResponses,
            BaseUrl = "https://clean.example/v1",
            Models = [new ManagedModelSpec { Id = "gpt-5.4", Enabled = true }],
        };

        var result = materializer.Materialize(codex, provider, "sk-clean");
        var toml = File.ReadAllText(Path.Combine(result.Environment["CODEX_HOME"], "config.toml"));

        Assert.Contains("[projects.\"/work/demo\"]", toml);
        Assert.DoesNotContain("[model_providers.legacy]", toml);
        Assert.DoesNotContain("wire_api = \"chat\"", toml);
        Assert.Contains("web_search = \"disabled\"", toml);
    }

    [Fact]
    public void Materialize_codex_honors_native_web_search_and_defaults_disabled_for_third_party()
    {
        var codex = _catalog.Find("codex")!;
        var thirdParty = new ModelProviderRecord
        {
            Id = "codex-third-party",
            Name = "Third Party Relay",
            Protocol = ProviderProtocol.OpenAIResponses,
            BaseUrl = "https://relay.example/v1",
            Models = [new ManagedModelSpec { Id = "gpt-5.4", Enabled = true }],
        };
        var official = new ModelProviderRecord
        {
            Id = "codex-official",
            Name = "OpenAI Official",
            Protocol = ProviderProtocol.OpenAIResponses,
            BaseUrl = "https://api.openai.com/v1",
            Models = [new ManagedModelSpec { Id = "gpt-5.4", Enabled = true }],
        };

        // 1. No native ~/.codex/config.toml: third-party defaults web_search = "disabled"; official leaves it unset.
        var emptyHome = Path.Combine(_tempDir, "home-empty");
        var emptyMat = new ProviderMaterializer(_paths, emptyHome);

        var thirdPartyToml = File.ReadAllText(Path.Combine(emptyMat.Materialize(codex, thirdParty, "sk-1").Environment["CODEX_HOME"], "config.toml"));
        Assert.Contains("web_search = \"disabled\"", thirdPartyToml);

        var officialToml = File.ReadAllText(Path.Combine(emptyMat.Materialize(codex, official, "sk-2").Environment["CODEX_HOME"], "config.toml"));
        Assert.DoesNotContain("web_search", officialToml);

        // 2. Native config explicitly disables web_search -> preserved even for official endpoint.
        var disabledHome = Path.Combine(_tempDir, "home-disabled");
        Directory.CreateDirectory(Path.Combine(disabledHome, ".codex"));
        File.WriteAllText(Path.Combine(disabledHome, ".codex", "config.toml"), "web_search = \"disabled\"\n");
        var disabledMat = new ProviderMaterializer(_paths, disabledHome);

        var officialDisabledToml = File.ReadAllText(Path.Combine(disabledMat.Materialize(codex, official, "sk-3").Environment["CODEX_HOME"], "config.toml"));
        Assert.Contains("web_search = \"disabled\"", officialDisabledToml);

        // 3. Native config explicitly opts into live web_search -> honored for third-party provider too.
        var liveHome = Path.Combine(_tempDir, "home-live");
        Directory.CreateDirectory(Path.Combine(liveHome, ".codex"));
        File.WriteAllText(Path.Combine(liveHome, ".codex", "config.toml"), "web_search = \"live\"\n");
        var liveMat = new ProviderMaterializer(_paths, liveHome);

        var thirdPartyLiveToml = File.ReadAllText(Path.Combine(liveMat.Materialize(codex, thirdParty, "sk-4").Environment["CODEX_HOME"], "config.toml"));
        Assert.Contains("web_search = \"live\"", thirdPartyLiveToml);
        Assert.DoesNotContain("web_search = \"disabled\"", thirdPartyLiveToml);

        // 4. Remote tunnel (cloud host loopback) without native config -> defaults web_search = "disabled".
        var tunnelSpec = new RemoteTunnelProviderSpec
        {
            GrantToken = "grant-web-search",
            DisplayName = "Tunnel Relay",
            Protocol = ProviderProtocol.OpenAIResponses,
            Models = [new ManagedModelSpec { Id = "gpt-5.4", Enabled = true }],
        };
        var tunnelToml = File.ReadAllText(Path.Combine(emptyMat.MaterializeTunnel(codex, tunnelSpec, "http://127.0.0.1:43210/t/grant-web-search").Environment["CODEX_HOME"], "config.toml"));
        Assert.Contains("web_search = \"disabled\"", tunnelToml);
    }

    [Fact]
    public void Materialize_opencode_and_merge_preserves_signal_plugins()
    {
        var opencode = _catalog.Find("opencode")!;
        var provider = new ModelProviderRecord
        {
            Id = "oc-gw",
            Name = "OpenCode GW",
            Protocol = ProviderProtocol.OpenAIChat,
            BaseUrl = "https://oc.example/v1",
            Models =
            [
                new ManagedModelSpec { Id = "deepseek-r1", DisplayName = "DeepSeek R1", Enabled = true },
            ],
        };

        var result = _materializer.Materialize(opencode, provider, "sk-oc-secret");
        Assert.Equal("octopus/", result.ModelPrefix);
        Assert.True(result.Environment.TryGetValue("OPENCODE_CONFIG_CONTENT", out var providerJson));

        var signalJson = """{"plugin":["/tmp/octopus-signal-plugin.js"]}""";
        var merged = ProviderMaterializer.MergeOpenCodeConfigJson(providerJson!, signalJson);

        using var doc = JsonDocument.Parse(merged);
        Assert.Equal("/tmp/octopus-signal-plugin.js", doc.RootElement.GetProperty("plugin")[0].GetString());
        Assert.Equal("https://oc.example/v1", doc.RootElement.GetProperty("provider").GetProperty("octopus").GetProperty("options").GetProperty("baseURL").GetString());
    }

    [Fact]
    public void Materialize_tunnel_points_to_loopback_with_placeholder_token_and_zero_real_keys()
    {
        var claude = _catalog.Find("claude")!;
        var spec = new RemoteTunnelProviderSpec
        {
            GrantToken = "grant-abcdef1234567890",
            DisplayName = "My Mac Corp GW",
            Protocol = ProviderProtocol.Anthropic,
            Models = [new ManagedModelSpec { Id = "claude-sonnet-4-5", Tier = ModelSlotTier.Balanced, Enabled = true }],
        };

        var result = _materializer.MaterializeTunnel(claude, spec, "http://127.0.0.1:54321/t/grant-abcdef1234567890");
        Assert.Equal("http://127.0.0.1:54321/t/grant-abcdef1234567890", result.Environment["ANTHROPIC_BASE_URL"]);
        Assert.StartsWith("oct-tunnel-", result.Environment["ANTHROPIC_AUTH_TOKEN"]);
    }

    [Fact]
    public async Task Backend_resolver_enforces_4_tier_precedence_and_falls_back_when_disabled()
    {
        var pProfile = await _service.SaveAsync(new ModelProviderRecord
        {
            Name = "Profile GW",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "https://profile.example",
        }, "k-profile");
        var pProject = await _service.SaveAsync(new ModelProviderRecord
        {
            Name = "Project GW",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "https://project.example",
        }, "k-project");
        var pLaunch = await _service.SaveAsync(new ModelProviderRecord
        {
            Name = "Launch GW",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "https://launch.example",
        }, "k-launch");

        var resolver = new AgentBackendResolver(_service, _materializer);
        var claude = _catalog.Find("claude")!;
        var profile = new AgentProfile { DefaultBackend = AgentBackendRefs.Provider(pProfile.Id) };
        var project = new Project { AgentBackends = { ["claude"] = AgentBackendRefs.Provider(pProject.Id) } };
        var launch = new AgentLaunchOptions { BackendRef = AgentBackendRefs.Provider(pLaunch.Id) };

        // Tier 1: Launch wins over Project & Profile
        var r1 = await resolver.ResolveAsync(claude, profile, project, launch);
        Assert.Equal(pLaunch.Id, r1.Provider!.Id);

        // Tier 2: Project wins over Profile
        var r2 = await resolver.ResolveAsync(claude, profile, project, launch: null);
        Assert.Equal(pProject.Id, r2.Provider!.Id);

        // Tier 3: Profile wins when Project has no override
        var r3 = await resolver.ResolveAsync(claude, profile, project: null, launch: null);
        Assert.Equal(pProfile.Id, r3.Provider!.Id);

        // Fallback when provider is disabled
        _service.SetEnabled(pProfile.Id, false);
        var r4 = await resolver.ResolveAsync(claude, profile, project: null, launch: null);
        Assert.False(r4.IsProvider);
    }

    [Fact]
    public async Task Backend_resolver_defaults_to_cowork_when_signed_in_and_a_compatible_provider_is_synced()
    {
        await _service.SaveAsync(new ModelProviderRecord
        {
            Id = CoWorkProviderIds.Anthropic,
            Name = "CoWork (Anthropic)",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "http://127.0.0.1:50001",
            Enabled = true,
        });

        var cowork = new FakeCoWorkBridge(signedIn: true);
        var resolver = new AgentBackendResolver(_service, _materializer, cowork: cowork);
        var claude = _catalog.Find("claude")!;
        var profile = new AgentProfile();

        Assert.Equal(
            AgentBackendRefs.Provider(CoWorkProviderIds.Anthropic),
            resolver.ResolvePreferredBackendRef(claude, profile));

        var resolved = await resolver.ResolveAsync(claude, profile);
        Assert.True(resolved.IsProvider);
        Assert.Equal(CoWorkProviderIds.Anthropic, resolved.Provider!.Id);
        Assert.Equal("http://127.0.0.1:50101", resolved.Environment!["ANTHROPIC_BASE_URL"]);
        Assert.Equal("octopus-local-cowork-key", resolved.Environment["ANTHROPIC_AUTH_TOKEN"]);
    }

    [Fact]
    public async Task Backend_resolver_cowork_default_follows_the_agents_protocol_order()
    {
        foreach (var (id, protocol) in new[]
        {
            (CoWorkProviderIds.OpenAIResponses, ProviderProtocol.OpenAIResponses),
            (CoWorkProviderIds.OpenAIChat, ProviderProtocol.OpenAIChat),
        })
        {
            await _service.SaveAsync(new ModelProviderRecord
            {
                Id = id,
                Name = id,
                Protocol = protocol,
                BaseUrl = "http://127.0.0.1:50001/v1",
                Enabled = true,
            });
        }

        var resolver = new AgentBackendResolver(_service, _materializer, cowork: new FakeCoWorkBridge(signedIn: true));
        var codex = _catalog.Find("codex")!;

        Assert.Equal(
            AgentBackendRefs.Provider(CoWorkProviderIds.OpenAIResponses),
            resolver.ResolvePreferredBackendRef(codex, new AgentProfile()));
    }

    [Fact]
    public async Task Backend_resolver_explicit_backend_choices_win_over_cowork_default()
    {
        await _service.SaveAsync(new ModelProviderRecord
        {
            Id = CoWorkProviderIds.Anthropic,
            Name = "CoWork (Anthropic)",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "http://127.0.0.1:50001",
            Enabled = true,
        });
        var custom = await _service.SaveAsync(new ModelProviderRecord
        {
            Name = "Custom Gateway",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "https://gateway.example",
            Enabled = true,
        }, "sk-custom");

        var resolver = new AgentBackendResolver(_service, _materializer, cowork: new FakeCoWorkBridge(signedIn: true));
        var claude = _catalog.Find("claude")!;
        var profile = new AgentProfile { DefaultBackend = AgentBackendRefs.Provider(custom.Id) };

        Assert.Equal(AgentBackendRefs.Provider(custom.Id), resolver.ResolvePreferredBackendRef(claude, profile));

        var resolved = await resolver.ResolveAsync(
            claude,
            new AgentProfile(),
            launch: new AgentLaunchOptions { BackendRef = AgentBackendRefs.Provider(custom.Id) });
        Assert.Equal(custom.Id, resolved.Provider!.Id);
        Assert.Equal("https://gateway.example", resolved.Environment!["ANTHROPIC_BASE_URL"]);
        Assert.Equal("sk-custom", resolved.Environment["ANTHROPIC_AUTH_TOKEN"]);
    }

    [Fact]
    public async Task Backend_resolver_empty_launch_backend_choice_opts_out_of_cowork_default()
    {
        await _service.SaveAsync(new ModelProviderRecord
        {
            Id = CoWorkProviderIds.Anthropic,
            Name = "CoWork (Anthropic)",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "http://127.0.0.1:50001",
            Enabled = true,
        });

        var resolver = new AgentBackendResolver(_service, _materializer, cowork: new FakeCoWorkBridge(signedIn: true));
        var claude = _catalog.Find("claude")!;
        var resolved = await resolver.ResolveAsync(
            claude,
            new AgentProfile(),
            launch: new AgentLaunchOptions { BackendRef = "" });

        Assert.False(resolved.IsProvider);
        Assert.Equal(AgentBackendRefs.Account(AgentAccountRecord.DefaultId), resolved.BackendRef);
    }

    [Fact]
    public async Task Backend_resolver_does_not_default_to_cowork_when_signed_out_or_unsupported()
    {
        await _service.SaveAsync(new ModelProviderRecord
        {
            Id = CoWorkProviderIds.Anthropic,
            Name = "CoWork (Anthropic)",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "http://127.0.0.1:50001",
            Enabled = true,
        });

        var claude = _catalog.Find("claude")!;
        var signedOut = new AgentBackendResolver(_service, _materializer, cowork: new FakeCoWorkBridge(signedIn: false));
        Assert.Equal(
            AgentBackendRefs.Account(AgentAccountRecord.DefaultId),
            signedOut.ResolvePreferredBackendRef(claude, new AgentProfile()));

        var signedIn = new AgentBackendResolver(_service, _materializer, cowork: new FakeCoWorkBridge(signedIn: true));
        var gemini = _catalog.Find("gemini")!;
        Assert.Equal(
            AgentBackendRefs.Account(AgentAccountRecord.DefaultId),
            signedIn.ResolvePreferredBackendRef(gemini, new AgentProfile()));
    }

    [Fact]
    public void ParseModels_filters_non_chat_models_for_openai_and_gemini_protocols()
    {
        const string geminiJson = """
            {
              "models": [
                {
                  "name": "models/gemini-2.5-pro",
                  "displayName": "Gemini 2.5 Pro",
                  "supportedGenerationMethods": ["generateContent", "countTokens"]
                },
                {
                  "name": "models/text-embedding-004",
                  "displayName": "Text Embedding 004",
                  "supportedGenerationMethods": ["embedContent"]
                },
                {
                  "name": "models/imagen-3.0-generate-002",
                  "displayName": "Imagen 3",
                  "supportedGenerationMethods": ["predict"]
                },
                {
                  "name": "models/gemini-2.5-flash-image",
                  "displayName": "Gemini 2.5 Flash Image",
                  "supportedGenerationMethods": ["generateContent"]
                }
              ]
            }
            """;

        var gemini = ModelProviderService.ParseModels(ProviderProtocol.Gemini, geminiJson);
        Assert.Equal(["gemini-2.5-pro"], gemini.Select(m => m.Id));

        const string openAiJson = """
            {
              "data": [
                { "id": "gpt-5.5", "display_name": "GPT-5.5" },
                { "id": "gpt-image-2.5-flare", "display_name": "GPT Image 2.5 Flare" },
                { "id": "doubao-seedance-2-0-260128", "display_name": "Seedance 2.0" },
                { "id": "seed-tts-2.0", "display_name": "Doubao 语音合成 2.0" }
              ]
            }
            """;

        var openAi = ModelProviderService.ParseModels(ProviderProtocol.OpenAIChat, openAiJson);
        Assert.Equal(["gpt-5.5"], openAi.Select(m => m.Id));
    }

    [Fact]
    public void Materialize_copilot_sets_byok_provider_type_url_key_and_model()
    {
        var copilot = _catalog.Find("copilot")!;
        var openAiProvider = new ModelProviderRecord
        {
            Id = "corp-oai",
            Name = "Corp OpenAI",
            Protocol = ProviderProtocol.OpenAIChat,
            BaseUrl = "https://gw.corp.example/v1",
            Models = [new ManagedModelSpec { Id = "gpt-5.4", Enabled = true }],
        };

        var oaiRes = _materializer.Materialize(copilot, openAiProvider, "sk-copilot-1", selectedModelId: "gpt-5.4");
        Assert.Equal("openai", oaiRes.Environment["COPILOT_PROVIDER_TYPE"]);
        Assert.Equal("https://gw.corp.example/v1", oaiRes.Environment["COPILOT_PROVIDER_BASE_URL"]);
        Assert.Equal("sk-copilot-1", oaiRes.Environment["COPILOT_PROVIDER_API_KEY"]);
        Assert.Equal("gpt-5.4", oaiRes.Environment["COPILOT_MODEL"]);
        Assert.Contains("COPILOT_GITHUB_TOKEN", oaiRes.UnsetEnvironment);

        var antProvider = new ModelProviderRecord
        {
            Id = "corp-ant",
            Name = "Corp Anthropic",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "https://gw.corp.example/anthropic",
            Models = [new ManagedModelSpec { Id = "claude-sonnet-4-5", Enabled = true }],
        };
        var antRes = _materializer.Materialize(copilot, antProvider, "sk-copilot-2");
        Assert.Equal("anthropic", antRes.Environment["COPILOT_PROVIDER_TYPE"]);
        Assert.Equal("https://gw.corp.example/anthropic", antRes.Environment["COPILOT_PROVIDER_BASE_URL"]);
        Assert.Equal("sk-copilot-2", antRes.Environment["COPILOT_PROVIDER_API_KEY"]);
    }

    [Fact]
    public void Materialize_openhands_prefixes_llm_model_and_passes_override_with_envs_flag()
    {
        var openhands = _catalog.Find("openhands")!;
        var provider = new ModelProviderRecord
        {
            Id = "oh-gw",
            Name = "OpenHands GW",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "https://ant.example",
            Models = [new ManagedModelSpec { Id = "claude-sonnet-4-5", Enabled = true }],
        };

        var mat = _materializer.Materialize(openhands, provider, "sk-oh", selectedModelId: "claude-sonnet-4-5");
        Assert.Equal("https://ant.example", mat.Environment["LLM_BASE_URL"]);
        Assert.Equal("sk-oh", mat.Environment["LLM_API_KEY"]);
        Assert.Equal("anthropic/claude-sonnet-4-5", mat.Environment["LLM_MODEL"]);
        Assert.Equal(["--override-with-envs"], mat.ExtraArgs);

        var compiler = new AgentCommandCompiler(new TestShellBuilder());
        var cmd = compiler.Compile(new AgentCompileRequest(
            openhands,
            new AgentProfile(),
            null,
            PermissionModes.Default,
            "/usr/local/bin/openhands",
            AccountEnvironment: mat.Environment,
            UnsetEnvironment: mat.UnsetEnvironment,
            ModelPrefix: mat.ModelPrefix,
            BackendArgs: mat.ExtraArgs));
        Assert.Contains("--override-with-envs", cmd.Arguments);
    }

    [Fact]
    public void Materialize_env_agents_cover_forge_deepagents_autohand_glm_dirac_trae()
    {
        var oai = new ModelProviderRecord
        {
            Id = "env-oai",
            Name = "Env OpenAI",
            Protocol = ProviderProtocol.OpenAIChat,
            BaseUrl = "https://oai.example/v1",
            Models = [new ManagedModelSpec { Id = "model-x", Enabled = true }],
        };

        var forge = _materializer.Materialize(_catalog.Find("forge")!, oai, "sk-f");
        Assert.Equal("https://oai.example/v1", forge.Environment["OPENAI_URL"]);
        Assert.Equal("sk-f", forge.Environment["OPENAI_API_KEY"]);

        var deep = _materializer.Materialize(_catalog.Find("deepagents")!, oai, "sk-d");
        Assert.Equal("https://oai.example/v1", deep.Environment["OPENAI_BASE_URL"]);
        Assert.Equal("sk-d", deep.Environment["OPENAI_API_KEY"]);

        var autohand = _materializer.Materialize(_catalog.Find("autohand")!, oai, "sk-a");
        Assert.Equal("custom", autohand.Environment["AUTOHAND_PROVIDER"]);
        Assert.Equal("https://oai.example/v1", autohand.Environment["AUTOHAND_API_URL"]);
        Assert.Equal("sk-a", autohand.Environment["AUTOHAND_API_KEY"]);

        var glm = _materializer.Materialize(_catalog.Find("glm")!, oai, "sk-g");
        Assert.Equal("https://oai.example/v1", glm.Environment["ACP_GLM_BASE_URL"]);
        Assert.Equal("sk-g", glm.Environment["Z_AI_API_KEY"]);
        Assert.Equal("model-x", glm.Environment["ACP_GLM_MODEL"]);
        Assert.True(Directory.Exists(glm.Environment["ACP_GLM_SESSION_DIR"]));

        var dirac = _materializer.Materialize(_catalog.Find("dirac")!, oai, "sk-dr");
        Assert.Equal("openai", dirac.Environment["DIRAC_PROVIDER"]);
        Assert.Equal("https://oai.example/v1", dirac.Environment["DIRAC_BASE_URL"]);
        Assert.Equal("sk-dr", dirac.Environment["DIRAC_API_KEY"]);
        Assert.Equal("model-x", dirac.Environment["DIRAC_MODEL"]);
        Assert.True(Directory.Exists(dirac.Environment["DIRAC_DIR"]));

        var trae = _materializer.Materialize(_catalog.Find("trae")!, oai, "sk-t");
        Assert.Equal("https://oai.example/v1", trae.Environment["OPENAI_BASE_URL"]);
        Assert.Equal("sk-t", trae.Environment["OPENAI_API_KEY"]);
    }

    [Fact]
    public void Materialize_overlays_generate_isolated_configs_without_writing_secrets_to_disk()
    {
        const string secret = "sk-never-write-to-disk-9999";
        var provider = new ModelProviderRecord
        {
            Id = "multi-gw",
            Name = "Multi GW",
            Protocol = ProviderProtocol.OpenAIChat,
            BaseUrl = "https://gw.example/v1",
            Models =
            [
                new ManagedModelSpec { Id = "custom-coder", DisplayName = "Custom Coder", Enabled = true, ContextWindow = 128000 },
            ],
        };

        // 1. Kimi Code CLI
        var kimi = _materializer.Materialize(_catalog.Find("kimi")!, provider, secret, selectedModelId: "custom-coder");
        var kimiConfig = Path.Combine(kimi.Environment["KIMI_CODE_HOME"], "config.toml");
        var kimiText = File.ReadAllText(kimiConfig);
        Assert.Contains("[providers.octopus]", kimiText);
        Assert.Contains("api_key_env = \"OCTOPUS_PROVIDER_KEY\"", kimiText);
        Assert.DoesNotContain(secret, kimiText);
        Assert.Equal(secret, kimi.Environment[ProviderMaterializer.ProviderKeyEnvName]);

        // 2. Pi & omp (PI_CODING_AGENT_DIR/models.json + octopus/ model prefix)
        foreach (var id in new[] { "pi", "omp" })
        {
            var res = _materializer.Materialize(_catalog.Find(id)!, provider, secret);
            Assert.Equal("octopus/", res.ModelPrefix);
            var modelsFile = Path.Combine(res.Environment["PI_CODING_AGENT_DIR"], "models.json");
            var text = File.ReadAllText(modelsFile);
            Assert.DoesNotContain(secret, text);
            using var doc = JsonDocument.Parse(text);
            var oct = doc.RootElement.GetProperty("providers").GetProperty("octopus");
            Assert.Equal("openai-completions", oct.GetProperty("api").GetString());
            Assert.Equal("$OCTOPUS_PROVIDER_KEY", oct.GetProperty("apiKey").GetString());
            Assert.Equal("https://gw.example/v1", oct.GetProperty("baseUrl").GetString());
        }

        // 3. Mistral Vibe
        var vibe = _materializer.Materialize(_catalog.Find("vibe")!, provider, secret);
        var vibeText = File.ReadAllText(Path.Combine(vibe.Environment["VIBE_HOME"], "config.toml"));
        Assert.Contains("backend = \"GENERIC\"", vibeText);
        Assert.Contains("api_key_env_var = \"OCTOPUS_PROVIDER_KEY\"", vibeText);
        Assert.DoesNotContain(secret, vibeText);

        // 4. Crush
        var crush = _materializer.Materialize(_catalog.Find("crush")!, provider, secret);
        var crushFile = Path.Combine(crush.Environment["XDG_CONFIG_HOME"], "crush", "crush.json");
        var crushText = File.ReadAllText(crushFile);
        Assert.DoesNotContain(secret, crushText);
        using (var doc = JsonDocument.Parse(crushText))
        {
            var oct = doc.RootElement.GetProperty("providers").GetProperty("octopus");
            Assert.Equal("openai-compat", oct.GetProperty("type").GetString());
            Assert.Equal("$OCTOPUS_PROVIDER_KEY", oct.GetProperty("api_key").GetString());
        }

        // 5. Grok CLI
        var grok = _materializer.Materialize(_catalog.Find("grok")!, provider, secret);
        var grokText = File.ReadAllText(Path.Combine(grok.Environment["GROK_HOME"], "config.toml"));
        Assert.Contains("api_backend = \"chat_completions\"", grokText);
        Assert.Contains("env_key = \"OCTOPUS_PROVIDER_KEY\"", grokText);
        Assert.DoesNotContain(secret, grokText);

        // 6. Nanocoder (in-memory JSON env only, zero disk files)
        var nano = _materializer.Materialize(_catalog.Find("nanocoder")!, provider, secret);
        Assert.Null(nano.IsolatedConfigDir);
        using (var doc = JsonDocument.Parse(nano.Environment["NANOCODER_PROVIDERS"]))
        {
            var oct = doc.RootElement.GetProperty("octopus");
            Assert.Equal("https://gw.example/v1", oct.GetProperty("apiBase").GetString());
            Assert.Equal(secret, oct.GetProperty("apiKey").GetString());
        }

        // 7. Continue CLI (--config <yaml>)
        var cont = _materializer.Materialize(_catalog.Find("continue")!, provider, secret);
        Assert.NotNull(cont.ExtraArgs);
        Assert.Equal("--config", cont.ExtraArgs![0]);
        var contText = File.ReadAllText(cont.ExtraArgs[1]);
        Assert.Contains("${{ secrets.OCTOPUS_PROVIDER_KEY }}", contText);
        Assert.DoesNotContain(secret, contText);

        // 8. VT Code (--config <toml>)
        var vt = _materializer.Materialize(_catalog.Find("vtcode")!, provider, secret);
        Assert.NotNull(vt.ExtraArgs);
        Assert.Equal("--config", vt.ExtraArgs![0]);
        var vtText = File.ReadAllText(vt.ExtraArgs[1]);
        Assert.Contains("[[custom_providers]]", vtText);
        Assert.Contains("api_format = \"openai-chat\"", vtText);
        Assert.Contains("api_key_env = \"OCTOPUS_PROVIDER_KEY\"", vtText);
        Assert.DoesNotContain(secret, vtText);
    }

    [Fact]
    public void Materialize_codex_honors_selected_model_and_prefers_openai_model_for_cowork_default()
    {
        var codex = _catalog.Find("codex")!;
        var coworkProvider = new ModelProviderRecord
        {
            Id = CoWorkProviderIds.OpenAIResponses,
            Name = "CoWork (OpenAI Responses)",
            Protocol = ProviderProtocol.OpenAIResponses,
            BaseUrl = "http://127.0.0.1:50101/v1",
            Models =
            [
                new ManagedModelSpec { Id = "deepseek-v4.1-flash", DisplayName = "DeepSeek V4.1 Flash", Enabled = true },
                new ManagedModelSpec { Id = "gpt-5.4", DisplayName = "GPT-5.4", Enabled = true },
            ],
        };

        // Without an explicit selection, CoWork Codex defaults to the first native OpenAI model instead of DeepSeek.
        var defaultResult = _materializer.Materialize(codex, coworkProvider, "oct-cw-secret", selectedModelId: null);
        var defaultToml = File.ReadAllText(Path.Combine(defaultResult.Environment["CODEX_HOME"], "config.toml"));
        Assert.Contains("model = \"gpt-5.4\"", defaultToml);

        // With an explicit custom selection, both config.toml and catalog.json include that selected model.
        var customResult = _materializer.Materialize(codex, coworkProvider, "oct-cw-secret", selectedModelId: "gpt-6.2-sol");
        var customHome = customResult.Environment["CODEX_HOME"];
        var customToml = File.ReadAllText(Path.Combine(customHome, "config.toml"));
        Assert.Contains("model = \"gpt-6.2-sol\"", customToml);
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(customHome, "catalog.json")));
        var slugs = doc.RootElement.GetProperty("models").EnumerateArray().Select(e => e.GetProperty("slug").GetString()).ToList();
        Assert.Contains("gpt-6.2-sol", slugs);
    }

    [Fact]
    public async Task Backend_resolver_defaults_codex_to_cowork_openai_responses_with_isolated_codex_home()
    {
        await _service.SaveAsync(new ModelProviderRecord
        {
            Id = CoWorkProviderIds.OpenAIResponses,
            Name = "CoWork (OpenAI Responses)",
            Protocol = ProviderProtocol.OpenAIResponses,
            BaseUrl = "http://127.0.0.1:43117/v1",
            Enabled = true,
            Models =
            [
                new ManagedModelSpec { Id = "deepseek-v4.1-flash", Enabled = true },
                new ManagedModelSpec { Id = "gpt-5.4", Enabled = true },
            ],
        });

        var resolver = new AgentBackendResolver(_service, _materializer, cowork: new FakeCoWorkBridge(signedIn: true));
        var codex = _catalog.Find("codex")!;

        var resolved = await resolver.ResolveAsync(codex, new AgentProfile(), new Project(), new AgentLaunchOptions { Surface = AgentSurface.Gui });

        Assert.True(resolved.IsProvider);
        Assert.Equal(AgentBackendRefs.Provider(CoWorkProviderIds.OpenAIResponses), resolved.BackendRef);
        Assert.NotNull(resolved.Environment);
        Assert.True(resolved.Environment!.TryGetValue("CODEX_HOME", out var codexHome));
        Assert.Equal("octopus-local-cowork-key", resolved.Environment[ProviderMaterializer.ProviderKeyEnvName]);
        var toml = File.ReadAllText(Path.Combine(codexHome!, "config.toml"));
        Assert.Contains("base_url = \"http://127.0.0.1:50101\"", toml);
        Assert.Contains("model = \"gpt-5.4\"", toml);
    }

    [Theory]
    [InlineData(ProviderProtocol.Anthropic, "anthropic-messages")]
    [InlineData(ProviderProtocol.OpenAIChat, "openai-completions")]
    [InlineData(ProviderProtocol.OpenAIResponses, "openai-responses")]
    [InlineData(ProviderProtocol.Gemini, "google-generative-ai")]
    public void Minimax_overlay_materializes_custom_provider_yaml_without_plaintext_secrets(
        ProviderProtocol protocol,
        string expectedApiFormat)
    {
        var minimax = _catalog.Find("minimax")!;
        var provider = new ModelProviderRecord
        {
            Id = $"mm-{protocol}",
            Name = "Relay Gateway",
            Protocol = protocol,
            BaseUrl = "https://relay.example.com/v1/",
            Headers = new Dictionary<string, string> { ["X-Tenant"] = "team-a" },
            Models =
            [
                new ManagedModelSpec
                {
                    Id = "claude-sonnet-4-6",
                    DisplayName = "Claude Sonnet 4.6",
                    Enabled = true,
                    ContextWindow = 200000,
                    SupportedEfforts = ["low", "medium", "high"],
                },
            ],
        };

        var result = _materializer.Materialize(minimax, provider, "sk-super-secret-token", selectedModelId: "m:octopus:claude-sonnet-4-6:u");

        Assert.Equal("octopus/", result.ModelPrefix);
        Assert.True(result.Environment.TryGetValue("MINIMAX_DATA_DIR", out var dataDir));
        Assert.Equal(dataDir, result.Environment["MAVIS_DATA_DIR"]);
        Assert.Equal("sk-super-secret-token", result.Environment[ProviderMaterializer.ProviderKeyEnvName]);
        Assert.Contains("MCODE_PROVIDER_API_KEY", result.UnsetEnvironment);
        Assert.Contains("MINIMAX_API_KEY", result.UnsetEnvironment);
        Assert.DoesNotContain("MAVIS_DATA_DIR", result.UnsetEnvironment);

        var configPath = Path.Combine(dataDir!, "config.yaml");
        Assert.True(File.Exists(configPath));
        var yaml = File.ReadAllText(configPath);
        Assert.DoesNotContain("sk-super-secret-token", yaml);
        Assert.Contains("defaultModel: \"octopus/claude-sonnet-4-6\"", yaml);
        Assert.Contains($"api: \"{expectedApiFormat}\"", yaml);
        Assert.Contains("apiKey: \"${OCTOPUS_PROVIDER_KEY}\"", yaml);
        Assert.Contains("baseURL: \"https://relay.example.com/v1\"", yaml);
        Assert.Contains("\"X-Tenant\": \"team-a\"", yaml);
        Assert.Contains("context: 200000", yaml);
        Assert.Contains("effortOptions:", yaml);
        Assert.Contains("- \"high\"", yaml);
    }

    [Fact]
    public void Minimax_overlay_strips_provider_prefix_from_selected_model_and_supports_tunnel()
    {
        var minimax = _catalog.Find("minimax")!;
        var tunnel = _materializer.MaterializeTunnel(
            minimax,
            new RemoteTunnelProviderSpec
            {
                GrantToken = "grant-abc",
                DisplayName = "Remote Tunnel",
                Protocol = ProviderProtocol.OpenAIChat,
                Models = [new ManagedModelSpec { Id = "gpt-5.4", Enabled = true }],
            },
            "http://127.0.0.1:41999/v1",
            selectedModelId: "octopus/gpt-5.4");

        var yaml = File.ReadAllText(Path.Combine(tunnel.Environment["MINIMAX_DATA_DIR"], "config.yaml"));
        Assert.Contains("defaultModel: \"octopus/gpt-5.4\"", yaml);
        Assert.DoesNotContain("octopus/octopus/", yaml);
        Assert.Contains("baseURL: \"http://127.0.0.1:41999/v1\"", yaml);
        Assert.Equal("oct-tunnel-grant-abc", tunnel.Environment[ProviderMaterializer.ProviderKeyEnvName]);
    }

    [Fact]
    public void ParseModels_extracts_explicit_efforts_context_and_infers_when_omitted()
    {
        const string gatewayJson = """
            {
              "data": [
                {
                  "id": "claude-opus-4-6",
                  "display_name": "Claude Opus 4.6",
                  "context_window": 200000
                },
                {
                  "id": "anthropic/claude-sonnet-4.6",
                  "context_length": 200000
                },
                {
                  "id": "claude-haiku-4-5-20251001"
                },
                {
                  "id": "gpt-5.4"
                },
                {
                  "id": "gpt-5.4-mini"
                },
                {
                  "id": "deepseek-chat"
                },
                {
                  "id": "deepseek-reasoner"
                },
                {
                  "id": "custom-model-explicit",
                  "supported_efforts": ["high", "extra-high", "low"],
                  "contextWindow": 131072
                },
                {
                  "id": "openrouter/non-reasoning-model",
                  "supported_parameters": ["temperature", "top_p"]
                }
              ]
            }
            """;

        var parsed = ModelProviderService.ParseModels(ProviderProtocol.OpenAIChat, gatewayJson)
            .ToDictionary(m => m.Id, StringComparer.Ordinal);

        Assert.Equal(["low", "medium", "high", "xhigh", "max"], parsed["claude-opus-4-6"].SupportedEfforts);
        Assert.Equal(200000, parsed["claude-opus-4-6"].ContextWindow);
        Assert.Equal(["low", "medium", "high", "xhigh"], parsed["anthropic/claude-sonnet-4.6"].SupportedEfforts);
        Assert.Equal(200000, parsed["anthropic/claude-sonnet-4.6"].ContextWindow);
        Assert.Equal(["low", "medium", "high"], parsed["claude-haiku-4-5-20251001"].SupportedEfforts);
        Assert.Equal(["low", "medium", "high", "xhigh"], parsed["gpt-5.4"].SupportedEfforts);
        Assert.Equal(["low", "medium", "high"], parsed["gpt-5.4-mini"].SupportedEfforts);
        Assert.Equal(["low", "medium"], parsed["deepseek-chat"].SupportedEfforts);
        Assert.Equal(["low", "medium", "high"], parsed["deepseek-reasoner"].SupportedEfforts);
        Assert.Equal(["low", "high", "xhigh"], parsed["custom-model-explicit"].SupportedEfforts);
        Assert.Equal(131072, parsed["custom-model-explicit"].ContextWindow);
        Assert.Equal(["low", "medium"], parsed["openrouter/non-reasoning-model"].SupportedEfforts);

        const string codexModelsJson = """
            {
              "models": [
                {
                  "slug": "gpt-5.6-custom",
                  "display_name": "GPT-5.6 Custom",
                  "visibility": "list",
                  "priority": 1,
                  "supported_reasoning_levels": [
                    { "effort": "low", "description": "low" },
                    { "effort": "medium", "description": "medium" },
                    { "effort": "high", "description": "high" },
                    { "effort": "xhigh", "description": "xhigh" }
                  ]
                }
              ]
            }
            """;
        var codexParsed = Assert.Single(ModelProviderService.ParseModels(ProviderProtocol.OpenAIResponses, codexModelsJson));
        Assert.Equal(["low", "medium", "high", "xhigh"], codexParsed.SupportedEfforts);

        const string geminiJson = """
            {
              "models": [
                {
                  "name": "models/gemini-2.5-pro",
                  "displayName": "Gemini 2.5 Pro",
                  "inputTokenLimit": 1048576,
                  "thinking": true,
                  "supportedGenerationMethods": ["generateContent"]
                },
                {
                  "name": "models/gemini-2.0-flash",
                  "displayName": "Gemini 2.0 Flash",
                  "thinking": false,
                  "supportedGenerationMethods": ["generateContent"]
                }
              ]
            }
            """;
        var geminiParsed = ModelProviderService.ParseModels(ProviderProtocol.Gemini, geminiJson)
            .ToDictionary(m => m.Id, StringComparer.Ordinal);
        Assert.Equal(["low", "medium", "high"], geminiParsed["gemini-2.5-pro"].SupportedEfforts);
        Assert.Equal(1048576, geminiParsed["gemini-2.5-pro"].ContextWindow);
        Assert.Equal(["low", "medium"], geminiParsed["gemini-2.0-flash"].SupportedEfforts);
    }

    [Fact]
    public void Materialize_infers_efforts_for_legacy_unset_models_in_codex_and_minimax()
    {
        var provider = new ModelProviderRecord
        {
            Id = "legacy-custom",
            Name = "Legacy Custom Gateway",
            Protocol = ProviderProtocol.OpenAIResponses,
            BaseUrl = "https://legacy-gw.example/v1",
            Models =
            [
                new ManagedModelSpec { Id = "gpt-5.4", Enabled = true, SupportedEfforts = null },
                new ManagedModelSpec { Id = "gpt-6.2-astra", Enabled = true, SupportedEfforts = null },
                new ManagedModelSpec { Id = "gpt-6.2-sol", Enabled = true, SupportedEfforts = null },
                new ManagedModelSpec { Id = "gpt-6.3-astra", Enabled = true, SupportedEfforts = null },
                new ManagedModelSpec { Id = "custom-large-ctx", Enabled = true, SupportedEfforts = null, ContextWindow = 1_050_000 },
                new ManagedModelSpec { Id = "deepseek-chat", Enabled = true, SupportedEfforts = null },
            ],
        };

        var codex = _catalog.Find("codex")!;
        var codexResult = _materializer.Materialize(codex, provider, "sk-test", selectedModelId: "gpt-5.4");
        var catalogJson = File.ReadAllText(Path.Combine(codexResult.Environment["CODEX_HOME"], "catalog.json"));
        using var doc = JsonDocument.Parse(catalogJson);
        var modelsBySlug = doc.RootElement.GetProperty("models").EnumerateArray()
            .ToDictionary(m => m.GetProperty("slug").GetString()!, StringComparer.Ordinal);

        Assert.Equal(
            ["low", "medium", "high", "xhigh"],
            modelsBySlug["gpt-5.4"].GetProperty("supported_reasoning_levels").EnumerateArray()
                .Select(x => x.GetProperty("effort").GetString()).ToList());
        Assert.Equal("medium", modelsBySlug["gpt-5.4"].GetProperty("default_reasoning_level").GetString());
        Assert.Equal(
            ["low", "medium", "high", "xhigh", "max", "ultra"],
            modelsBySlug["gpt-6.2-astra"].GetProperty("supported_reasoning_levels").EnumerateArray()
                .Select(x => x.GetProperty("effort").GetString()).ToList());
        Assert.Equal(
            ["low", "medium", "high", "xhigh", "max", "ultra", "persistent"],
            modelsBySlug["gpt-6.3-astra"].GetProperty("supported_reasoning_levels").EnumerateArray()
                .Select(x => x.GetProperty("effort").GetString()).ToList());
        Assert.Equal(272_000, modelsBySlug["gpt-6.3-astra"].GetProperty("context_window").GetInt32());
        Assert.Equal(95, modelsBySlug["gpt-6.3-astra"].GetProperty("effective_context_window_percent").GetInt32());
        Assert.Equal(500_000, modelsBySlug["gpt-6.2-sol"].GetProperty("context_window").GetInt32());
        Assert.Equal(1_050_000, modelsBySlug["custom-large-ctx"].GetProperty("context_window").GetInt32());
        Assert.Equal(128_000, modelsBySlug["deepseek-chat"].GetProperty("context_window").GetInt32());
        Assert.Equal(
            ["low", "medium"],
            modelsBySlug["deepseek-chat"].GetProperty("supported_reasoning_levels").EnumerateArray()
                .Select(x => x.GetProperty("effort").GetString()).ToList());

        var minimax = _catalog.Find("minimax")!;
        var minimaxResult = _materializer.Materialize(minimax, provider, "sk-test", selectedModelId: "gpt-5.4");
        var yaml = File.ReadAllText(Path.Combine(minimaxResult.Environment["MINIMAX_DATA_DIR"], "config.yaml"));
        Assert.Contains("effortOptions:", yaml);
        Assert.Contains("- \"xhigh\"", yaml);
    }

    [Fact]
    public async Task Import_planner_fills_missing_efforts_and_backfills_unset_models_on_fetch()
    {
        Assert.True(ProviderImportLink.TryParseString(
            "octopus://provider/import?v=1&protocol=anthropic&baseUrl=https://gw.example.com&name=Relay&models=claude-opus-4-6,claude-haiku-4-5,deepseek-chat",
            out var payload,
            out var err), err);

        var plan = ProviderImportPlanner.BuildPlan(payload!, _service.ListProviders());
        var draft = ProviderImportPlanner.BuildEditorDraft(plan[0]);
        Assert.Equal(["low", "medium", "high", "xhigh", "max"], draft.Models.Single(m => m.Id == "claude-opus-4-6").SupportedEfforts);
        Assert.Equal(["low", "medium", "high"], draft.Models.Single(m => m.Id == "claude-haiku-4-5").SupportedEfforts);
        Assert.Equal(["low", "medium"], draft.Models.Single(m => m.Id == "deepseek-chat").SupportedEfforts);

        var commit = await ProviderImportPlanner.CommitAsync(
            plan,
            _service,
            _catalog,
            fetchRemoteModels: false,
            pinToLauncher: false);
        var saved = Assert.Single(commit.Imported).SavedRecord;
        Assert.Equal(["low", "medium", "high", "xhigh", "max"], saved.Models.Single(m => m.Id == "claude-opus-4-6").SupportedEfforts);
        Assert.Equal(["low", "medium", "high"], saved.Models.Single(m => m.Id == "claude-haiku-4-5").SupportedEfforts);
        Assert.Equal(["low", "medium"], saved.Models.Single(m => m.Id == "deepseek-chat").SupportedEfforts);
    }

    [Fact]
    public void Materialize_claude_maps_builtin_slot_aliases_to_configured_provider_models_without_leaking_alias()
    {
        var claude = _catalog.Find("claude")!;
        var untieredProvider = new ModelProviderRecord
        {
            Id = "routin-gw",
            Name = "Routin.ai",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "https://gw.routin.example/anthropic",
            Models =
            [
                new ManagedModelSpec { Id = "claude-opus-5-5", Tier = ModelSlotTier.None, Enabled = true },
                new ManagedModelSpec { Id = "claude-fable-5-2", Tier = ModelSlotTier.None, Enabled = true },
            ],
        };

        // Built-in Claude alias ("opus") must not leak into ANTHROPIC_MODEL or tier slot env vars.
        var fromAlias = _materializer.Materialize(claude, untieredProvider, "sk-test", selectedModelId: "opus");
        Assert.Equal("claude-opus-5-5", fromAlias.Environment["ANTHROPIC_MODEL"]);
        Assert.Equal("claude-opus-5-5", fromAlias.Environment["ANTHROPIC_DEFAULT_MODEL"]);
        Assert.Equal("claude-opus-5-5", fromAlias.Environment["ANTHROPIC_DEFAULT_OPUS_MODEL"]);
        Assert.Equal("claude-opus-5-5", fromAlias.Environment["ANTHROPIC_DEFAULT_SONNET_MODEL"]);
        Assert.Equal("claude-opus-5-5", fromAlias.Environment["ANTHROPIC_DEFAULT_HAIKU_MODEL"]);

        // Explicit third-party model selection overrides ANTHROPIC_MODEL and untiered slot fallbacks.
        var fromExplicit = _materializer.Materialize(claude, untieredProvider, "sk-test", selectedModelId: "claude-fable-5-2");
        Assert.Equal("claude-fable-5-2", fromExplicit.Environment["ANTHROPIC_MODEL"]);
        Assert.Equal("claude-fable-5-2", fromExplicit.Environment["ANTHROPIC_DEFAULT_MODEL"]);
        Assert.Equal("claude-fable-5-2", fromExplicit.Environment["ANTHROPIC_DEFAULT_OPUS_MODEL"]);

        // Tiered provider maps sonnet/opus aliases to their configured tier models.
        var tieredProvider = new ModelProviderRecord
        {
            Id = "routin-tiered",
            Name = "Routin Tiered",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "https://gw.routin.example/anthropic",
            Models =
            [
                new ManagedModelSpec { Id = "claude-opus-5-5", Tier = ModelSlotTier.Flagship, Enabled = true },
                new ManagedModelSpec { Id = "claude-fable-5-2", Tier = ModelSlotTier.Balanced, Enabled = true },
            ],
        };
        var fromSonnetAlias = _materializer.Materialize(claude, tieredProvider, "sk-test", selectedModelId: "sonnet");
        Assert.Equal("claude-fable-5-2", fromSonnetAlias.Environment["ANTHROPIC_MODEL"]);
        Assert.Equal("claude-fable-5-2", fromSonnetAlias.Environment["ANTHROPIC_DEFAULT_MODEL"]);
        Assert.Equal("claude-opus-5-5", fromSonnetAlias.Environment["ANTHROPIC_DEFAULT_OPUS_MODEL"]);
        Assert.Equal("claude-fable-5-2", fromSonnetAlias.Environment["ANTHROPIC_DEFAULT_SONNET_MODEL"]);
    }

    [Fact]
    public void InferEfforts_covers_gpt63_persistent_and_gpt56_to_62_ultra_tiers()
    {
        Assert.Equal(
            ["low", "medium", "high", "xhigh", "max", "ultra", "persistent"],
            ModelEffortInference.InferEfforts("gpt-6.3-astra", ProviderProtocol.OpenAIResponses));
        Assert.Equal(
            ["low", "medium", "high", "xhigh", "max", "ultra"],
            ModelEffortInference.InferEfforts("gpt-6.2-astra", ProviderProtocol.OpenAIResponses));
        Assert.Equal(
            ["low", "medium", "high", "xhigh", "max", "ultra"],
            ModelEffortInference.InferEfforts("gpt-6.2-sol", ProviderProtocol.OpenAIResponses));
        Assert.Equal(
            ["low", "medium", "high", "xhigh", "max", "ultra"],
            ModelEffortInference.InferEfforts("gpt-6.1-terra", ProviderProtocol.OpenAIResponses));
        Assert.Equal(
            ["low", "medium", "high", "xhigh", "max", "ultra"],
            ModelEffortInference.InferEfforts("gpt-6-astra", ProviderProtocol.OpenAIResponses));
        Assert.Equal(
            ["low", "medium", "high", "xhigh", "max", "ultra"],
            ModelEffortInference.InferEfforts("gpt-5.6-terra", ProviderProtocol.OpenAIResponses));
        Assert.Equal(
            ["low", "medium", "high", "xhigh", "max"],
            ModelEffortInference.InferEfforts("gpt-6-luna", ProviderProtocol.OpenAIResponses));
        Assert.Equal(
            ["low", "medium", "high", "xhigh", "max"],
            ModelEffortInference.InferEfforts("gpt-5.6-luna", ProviderProtocol.OpenAIResponses));
        Assert.Equal(
            ["low", "medium", "high", "xhigh"],
            ModelEffortInference.InferEfforts("gpt-5.5", ProviderProtocol.OpenAIResponses));
        Assert.Equal(
            ["low", "medium", "high"],
            ModelEffortInference.InferEfforts("gpt-6.3-mini", ProviderProtocol.OpenAIResponses));
    }

    [Fact]
    public async Task Legacy_v1_providers_json_migrates_existing_gpt_model_efforts_once_without_clobbering_custom_edits()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Path.Combine(Path.GetTempPath(), "octopus-provider-migrate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            const string legacyJson = """
                {
                  "version": 1,
                  "providers": [
                    {
                      "id": "cowork-openai-responses",
                      "name": "CoWork (OpenAI Responses)",
                      "protocol": "openAIResponses",
                      "baseUrl": "https://api.example.com/v1",
                      "enabled": true,
                      "models": [
                        { "id": "gpt-6.3-astra", "enabled": true, "supportedEfforts": ["low", "medium", "high", "xhigh", "max"] },
                        { "id": "gpt-6.2-sol", "enabled": true, "supportedEfforts": ["low", "medium", "high", "xhigh", "max"] },
                        { "id": "gpt-6-luna", "enabled": true, "supportedEfforts": ["low", "medium", "high", "xhigh", "max"] },
                        { "id": "gpt-5.6-terra", "enabled": true, "supportedEfforts": ["low", "medium", "high", "xhigh", "max"] },
                        { "id": "gpt-6.3-astra-custom-cap", "enabled": true, "supportedEfforts": ["low", "medium"] }
                      ]
                    }
                  ],
                  "pinnedPresets": []
                }
                """;
            await File.WriteAllTextAsync(Path.Combine(dir, "providers.json"), legacyJson, ct);

            var paths = new TestAppPaths(dir);
            var store = new JsonProviderStore(paths);
            var service = new ModelProviderService(store, new InMemorySecretStore());

            Assert.Equal(ProvidersDocument.CurrentVersion, store.Current.Version);
            var migrated = service.Find("cowork-openai-responses")!;
            var byId = migrated.Models.ToDictionary(m => m.Id, StringComparer.Ordinal);

            Assert.Equal(["low", "medium", "high", "xhigh", "max", "ultra", "persistent"], byId["gpt-6.3-astra"].SupportedEfforts);
            Assert.Equal(["low", "medium", "high", "xhigh", "max", "ultra"], byId["gpt-6.2-sol"].SupportedEfforts);
            Assert.Equal(["low", "medium", "high", "xhigh", "max"], byId["gpt-6-luna"].SupportedEfforts);
            Assert.Equal(["low", "medium", "high", "xhigh", "max", "ultra"], byId["gpt-5.6-terra"].SupportedEfforts);
            // Deliberate user restriction must never be overwritten by migration.
            Assert.Equal(["low", "medium"], byId["gpt-6.3-astra-custom-cap"].SupportedEfforts);

            // Simulate user deliberately unchecking persistent after migration; reload must respect it.
            byId["gpt-6.3-astra"].SupportedEfforts = ["low", "medium", "high", "xhigh", "max", "ultra"];
            await service.SaveAsync(migrated, cancellationToken: ct);

            var reloadedStore = new JsonProviderStore(paths);
            var reloadedService = new ModelProviderService(reloadedStore, new InMemorySecretStore());
            var afterReload = reloadedService.Find("cowork-openai-responses")!;
            Assert.Equal(
                ["low", "medium", "high", "xhigh", "max", "ultra"],
                afterReload.Models.Single(m => m.Id == "gpt-6.3-astra").SupportedEfforts);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    private sealed class FakeCoWorkBridge(bool signedIn) : ICoWorkProviderBridge
    {
        public bool IsSignedIn => signedIn;

        public Task<CoWorkRuntimeEndpoint?> ResolveRuntimeEndpointAsync(ProviderProtocol protocol, CancellationToken cancellationToken = default) =>
            Task.FromResult<CoWorkRuntimeEndpoint?>(signedIn
                ? new CoWorkRuntimeEndpoint("http://127.0.0.1:50101", "octopus-local-cowork-key")
                : null);
    }

    private sealed class TestAppPaths(string dir) : IAppPaths
    {
        public string DataDirectory => dir;
        public string CacheDirectory => dir;
        public string LogDirectory => dir;
    }

    private sealed class InMemorySecretStore : ISecretStore
    {
        private readonly Dictionary<(string Service, string Key), string> _map = [];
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
