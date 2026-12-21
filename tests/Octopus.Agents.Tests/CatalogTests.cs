using System.Text.Json;
using Octopus.Core.Agents;

namespace Octopus.Agents.Tests;

public class CatalogTests
{
    private static readonly string[] ExpectedIds =
        ["claude", "codex", "agy", "grok", "opencode", "cursor", "muse", "gemini", "copilot",
         "amp", "droid", "aider", "qwen", "kiro", "goose", "crush", "kimi",
         "cline", "kilo", "auggie", "codebuddy", "qoder", "qoder-cn", "vibe", "pi", "openhands",
         "continue", "junie", "letta", "codebuff", "nanocoder", "jules", "omp",
         "devin", "hermes", "autohand", "mimo", "vtcode", "bob", "stakpak", "minimax",
         "glm", "comate", "trae", "doubao", "dimcode", "cortex", "poolside", "deepagents", "fast-agent",
         "dirac", "sigit", "nova", "kimchi", "harn", "crow", "corust", "minion",
         "agoragentic", "oz", "forge", "openclaw"];

    [Fact]
    public void Builtins_load_in_fixed_order_without_errors()
    {
        Assert.Empty(Builtins.All.LoadErrors);
        Assert.Equal(ExpectedIds, Builtins.All.Definitions.Select(d => d.Id));
        Assert.Equal(ExpectedIds.Length, Builtins.All.Definitions.Select(d => d.Id).Distinct().Count());
    }

    [Fact]
    public void Every_definition_has_executables_hints_and_homepage()
    {
        foreach (var d in Builtins.All.Definitions)
        {
            Assert.NotEmpty(d.Detect.Executables);
            Assert.False(string.IsNullOrEmpty(d.Homepage), d.Id);
            Assert.False(d.IsCustom);
        }
        // Hints are optional only for agents whose installer is unknown or withdrawn upstream (#375).
        Assert.All(Builtins.All.Definitions.Where(d => d.Id is not ("grok" or "muse" or "agoragentic")), d => Assert.NotEmpty(d.Detect.InstallHints));
    }

    [Fact]
    public void Agoragentic_does_not_recommend_legacy_npm_installer_or_acp_adapter()
    {
        var agoragentic = Builtins.Get("agoragentic");
        Assert.Empty(agoragentic.Detect.InstallHints);
        Assert.Null(agoragentic.Acp);
    }

    [Fact]
    public void Permission_modes_are_known_and_default_exists()
    {
        foreach (var d in Builtins.All.Definitions)
        {
            var p = d.Capabilities.Permission;
            if (p is null) continue;
            Assert.All(p.Modes.Keys, k => Assert.Contains(k, PermissionModes.All));
            Assert.Contains(p.Default, p.Modes.Keys);
        }
    }

    [Fact]
    public void Templates_are_empty_or_contain_value()
    {
        foreach (var d in Builtins.All.Definitions)
        {
            var c = d.Capabilities;
            if (c.Model is not null) AssertTemplate(d.Id, c.Model.Args, c.Model.Options);
            if (c.Effort is not null) AssertTemplate(d.Id, c.Effort.Args, c.Effort.Options, c.Effort.ModelParam);
            if (c.Fast is { } f && f.Args.Count > 0) { /* fast args are value-less */ }
            foreach (var feat in c.Features)
            {
                if (feat.Args.Count > 0 && feat.Type != "bool")
                    Assert.Contains(feat.Args, a => a.Contains("{value}"));
                if (feat.Args.Count == 0)
                    Assert.False(string.IsNullOrEmpty(feat.Env), $"{d.Id}/{feat.Id}");
            }
            if (c.Prompt is { Mode: "flag" } p)
                Assert.Contains(p.Args!, a => a.Contains("{value}"));
            if (c.AdditionalDirs is { } dirs)
                Assert.Contains(dirs.Args, a => a.Contains("{value}"));
        }
    }

    private static void AssertTemplate(string id, List<string> args, List<AgentOption> options, string? modelParam = null)
    {
        if (args.Count == 0 && modelParam is null) { return; }
        if (args.Count > 0 && options.All(o => o.Args is not null)) { return; }
        if (args.Count > 0) Assert.Contains(args, a => a.Contains("{value}"));
        if (modelParam is not null) Assert.Contains("{value}", modelParam);
    }

    [Fact]
    public void Cli_mcp_routes_are_declared_only_where_a_private_mechanism_exists()
    {
        Assert.Equal(AgentCliMcpModes.ClaudeConfig, Builtins.Get("claude").CliMcp?.Mode);
        Assert.Equal(AgentCliMcpModes.CodexConfig, Builtins.Get("codex").CliMcp?.Mode);
        Assert.Equal(AgentCliMcpModes.CursorPlugin, Builtins.Get("cursor").CliMcp?.Mode);
        Assert.Equal("2026.11.30", Builtins.Get("cursor").CliMcp?.MinVersion);
        Assert.Null(Builtins.Get("cursor").CliMcp?.ApproveArgs);

        var gemini = Builtins.Get("gemini").CliMcp;
        var agy = Builtins.Get("agy").CliMcp;
        Assert.NotNull(gemini);
        Assert.NotNull(agy);
        Assert.False(AgentCliMcpModes.IsSupported(gemini!.Mode));
        Assert.False(AgentCliMcpModes.IsSupported(agy!.Mode));
        Assert.False(string.IsNullOrWhiteSpace(gemini.Note));
        Assert.False(string.IsNullOrWhiteSpace(agy.Note));

        var json = JsonSerializer.Serialize(Builtins.Get("claude"), AgentJsonContext.Default.AgentDefinition);
        var back = JsonSerializer.Deserialize(json, AgentJsonContext.Default.AgentDefinition)!;
        Assert.Equal(AgentCliMcpModes.ClaudeConfig, back.CliMcp?.Mode);
        Assert.False(string.IsNullOrWhiteSpace(back.CliMcp?.Note));
    }

    [Fact]
    public void Every_declared_cli_mcp_route_is_known_or_explained()
    {
        foreach (var definition in Builtins.All.Definitions.Where(d => d.CliMcp is not null))
        {
            if (AgentCliMcpModes.IsSupported(definition.CliMcp!.Mode))
            {
                continue;
            }
            Assert.False(string.IsNullOrWhiteSpace(definition.CliMcp.Note), definition.Id);
        }
    }

    [Fact]
    public void Round_trip_through_the_json_context()
    {
        var claude = Builtins.Get("claude");
        var json = JsonSerializer.Serialize(claude, AgentJsonContext.Default.AgentDefinition);
        var back = JsonSerializer.Deserialize(json, AgentJsonContext.Default.AgentDefinition)!;
        Assert.Equal(claude.Capabilities.Permission!.Modes.Count, back.Capabilities.Permission!.Modes.Count);
        Assert.True(back.Capabilities.Permission.Modes["full"].Danger);
    }

    [Fact]
    public void User_definitions_replace_builtins_and_bad_files_are_reported()
    {
        using var dir = new TempDir();
        var agents = Path.Combine(dir.Path, "data", "agents");
        Directory.CreateDirectory(agents);
        File.WriteAllText(Path.Combine(agents, "claude.json"),
            "// comment\n{ \"id\": \"claude\", \"name\": \"My Claude\", \"detect\": { \"executables\": [\"rec\",], }, }");
        File.WriteAllText(Path.Combine(agents, "mine.json"), "{ \"id\": \"mine\", \"name\": \"Mine\" }");
        File.WriteAllText(Path.Combine(agents, "broken.json"), "{ not json");
        File.WriteAllText(Path.Combine(agents, "noid.json"), "{ \"name\": \"x\" }");

        var catalog = new AgentCatalog(new TestPaths(dir.Path));

        Assert.Equal(2, catalog.LoadErrors.Count);
        Assert.Equal("claude", catalog.Definitions[0].Id);
        Assert.Equal("My Claude", catalog.Definitions[0].Name);
        Assert.True(catalog.Definitions[0].IsCustom);
        Assert.Equal("mine", catalog.Definitions[^1].Id);
        Assert.Equal(ExpectedIds.Length + 1, catalog.Definitions.Count);
        Assert.NotNull(catalog.Find("codex"));
    }

    [Fact]
    public void Malformed_detection_loads_as_an_empty_detect_block()
    {
        using var dir = new TempDir();
        var agents = Path.Combine(dir.Path, "data", "agents");
        Directory.CreateDirectory(agents);
        File.WriteAllText(Path.Combine(agents, "null-detect.json"),
            """{ "id": "null-detect", "name": "Null detect", "detect": null }""");
        File.WriteAllText(Path.Combine(agents, "null-executables.json"),
            """{ "id": "null-executables", "name": "Null executables", "detect": { "executables": null } }""");
        File.WriteAllText(Path.Combine(agents, "valid.json"),
            """{ "id": "valid", "name": "Valid", "detect": { "executables": ["valid"] } }""");

        var catalog = new AgentCatalog(new TestPaths(dir.Path));

        Assert.Empty(catalog.LoadErrors);
        foreach (var id in new[] { "null-detect", "null-executables" })
        {
            var definition = catalog.Find(id)!;
            Assert.True(definition.IsCustom);
            Assert.True(definition.HasMalformedDetection);
            Assert.NotNull(definition.Detect);
            Assert.Empty(definition.Detect.Executables);
            Assert.Equal(["--version"], definition.Detect.VersionArgs);
        }
        Assert.False(catalog.Find("valid")!.HasMalformedDetection);
        Assert.Equal(["valid"], catalog.Find("valid")!.Detect.Executables);
    }

    [Fact]
    public void Built_in_definition_stays_available_after_a_user_override()
    {
        using var dir = new TempDir();
        var agents = Path.Combine(dir.Path, "data", "agents");
        Directory.CreateDirectory(agents);
        File.WriteAllText(Path.Combine(agents, "claude.json"),
            """{ "id": "claude", "name": "Personal Claude", "detect": { "executables": ["claude"] } }""");

        var catalog = new AgentCatalog(new TestPaths(dir.Path));

        Assert.True(catalog.Find("claude")!.IsCustom);
        Assert.Null(catalog.Find("claude")!.CliMcp);
        Assert.Equal(AgentCliMcpModes.ClaudeConfig, catalog.FindBuiltIn("claude")?.CliMcp?.Mode);
        Assert.Null(catalog.FindBuiltIn("my-custom"));
    }

    [Fact]
    public void User_replacement_inherits_unmentioned_host_integration_blocks()
    {
        using var dir = new TempDir();
        var agents = Path.Combine(dir.Path, "data", "agents");
        Directory.CreateDirectory(agents);
        File.WriteAllText(Path.Combine(agents, "devin.json"),
            "{ \"id\": \"devin\", \"name\": \"My Devin\", \"capabilities\": { \"prompt\": { \"mode\": \"positional\" } } }");

        var catalog = new AgentCatalog(new TestPaths(dir.Path));
        var devin = catalog.Find("devin")!;
        var builtIn = Builtins.Get("devin");

        Assert.Equal("My Devin", devin.Name);
        Assert.Null(devin.Capabilities.Model);
        Assert.Equal(builtIn.Probes?.Keys, devin.Probes?.Keys);
        Assert.Equal(builtIn.Signals is not null, devin.Signals is not null);
        Assert.Equal(builtIn.Accounts is not null, devin.Accounts is not null);
        Assert.NotNull(builtIn.ModelVendor);
        Assert.Equal(builtIn.ModelVendor, devin.ModelVendor);
        Assert.NotNull(devin.Probes);
        Assert.Contains("account", devin.Probes);
    }

    [Fact]
    public void User_replacement_can_override_or_opt_out_of_the_built_in_vendor()
    {
        using var dir = new TempDir();
        var agents = Path.Combine(dir.Path, "data", "agents");
        Directory.CreateDirectory(agents);
        File.WriteAllText(Path.Combine(agents, "devin.json"),
            """{ "id": "devin", "name": "My Devin", "modelVendor": "" }""");
        File.WriteAllText(Path.Combine(agents, "claude.json"),
            """{ "id": "claude", "name": "My Claude", "modelVendor": "openai" }""");

        var catalog = new AgentCatalog(new TestPaths(dir.Path));

        Assert.Equal("", catalog.Find("devin")!.ModelVendor);
        Assert.Equal("openai", catalog.Find("claude")!.ModelVendor);
    }

    [Fact]
    public void User_replacement_can_opt_out_of_inherited_probes_with_an_empty_block()
    {
        using var dir = new TempDir();
        var agents = Path.Combine(dir.Path, "data", "agents");
        Directory.CreateDirectory(agents);
        File.WriteAllText(Path.Combine(agents, "devin.json"),
            "{ \"id\": \"devin\", \"name\": \"My Devin\", \"probes\": {} }");

        var catalog = new AgentCatalog(new TestPaths(dir.Path));

        Assert.Empty(catalog.Find("devin")!.Probes!);
    }

    private sealed class FakeSource : IAgentDefinitionSource
    {
        public List<AgentDefinitionFile> List { get; } = [];
        public IReadOnlyList<AgentDefinitionFile> Files => List;
        public event EventHandler? Changed;
        public void Raise() => Changed?.Invoke(this, EventArgs.Empty);
    }

    [Fact]
    public void Plugins_add_agents_but_never_replace_one_and_the_user_folder_wins_over_them()
    {
        using var dir = new TempDir();
        var plugin = Path.Combine(dir.Path, "plugin");
        Directory.CreateDirectory(plugin);
        File.WriteAllText(Path.Combine(plugin, "bot.json"), "{ \"id\": \"bot\", \"name\": \"Plugin Bot\", \"detect\": { \"executables\": [\"bot\"] } }");
        File.WriteAllText(Path.Combine(plugin, "claude.json"), "{ \"id\": \"claude\", \"name\": \"Hijacked\" }");
        var source = new FakeSource();
        var catalog = new AgentCatalog(new TestPaths(dir.Path), [source]);
        Assert.Null(catalog.Find("bot"));

        source.List.Add(new AgentDefinitionFile(Path.Combine(plugin, "bot.json"), "acme.bots", "Acme Bots"));
        source.List.Add(new AgentDefinitionFile(Path.Combine(plugin, "claude.json"), "acme.bots", "Acme Bots"));
        source.Raise();

        var bot = catalog.Find("bot")!;
        Assert.Equal("Plugin Bot", bot.Name);
        Assert.Equal("acme.bots", bot.Origin);
        Assert.Equal("Acme Bots", bot.OriginName);
        Assert.False(bot.IsCustom);
        Assert.Equal("Claude Code", catalog.Find("claude")!.Name);
        Assert.Contains(catalog.LoadErrors, e => e.Contains("\"claude\" already exists", StringComparison.Ordinal));

        // The user's own file of the same id wins over the plugin's.
        var agents = Path.Combine(dir.Path, "data", "agents");
        Directory.CreateDirectory(agents);
        File.WriteAllText(Path.Combine(agents, "bot.json"), "{ \"id\": \"bot\", \"name\": \"My Bot\" }");
        catalog.Reload();
        Assert.Equal("My Bot", catalog.Find("bot")!.Name);
        Assert.Null(catalog.Find("bot")!.Origin);

        // The plugin goes away: so does its agent.
        File.Delete(Path.Combine(agents, "bot.json"));
        source.List.Clear();
        source.Raise();
        Assert.Null(catalog.Find("bot"));
    }

    [Fact]
    public void Claude_narrows_haiku_efforts()
    {
        var effort = Builtins.Get("claude").Capabilities.Effort!;
        Assert.Equal(["low", "medium", "high"], effort.PerModel!["haiku"]);
        Assert.True(Builtins.Get("claude").Verified);
    }

    [Fact]
    public void Devin_discovers_models_through_native_acp()
    {
        var model = Builtins.Get("devin").Capabilities.Model!;
        Assert.Equal(["--model", "{value}"], model.Args);
        Assert.False(model.AllowCustom);
        Assert.Equal("acp", model.Discover?.Kind);
    }

    [Fact]
    public void Gemini_and_grok_discover_current_cli_models()
    {
        var gemini = Builtins.Get("gemini").Capabilities.Model!;
        Assert.Equal(["models", "-o", "json"], gemini.Discover!.Args);
        Assert.Equal("json", gemini.Discover.Parser);

        var grok = Builtins.Get("grok").Capabilities.Model!;
        Assert.Equal(["models"], grok.Discover!.Args);
        Assert.Equal("bulletId", grok.Discover.Parser);
    }

    [Fact]
    public void Grok_effort_levels_are_marked_unconfirmed()
    {
        var options = Builtins.Get("grok").Capabilities.Effort!.Options;
        Assert.All(options, o => Assert.Equal("Unconfirmed", o.Note));
        Assert.All(options, o => Assert.Equal("未确认", o.NoteFor("zh-CN")));
    }

    [Fact]
    public void Every_feature_and_known_variable_has_chinese_text()
    {
        foreach (var d in Builtins.All.Definitions)
        {
            foreach (var f in d.Capabilities.Features)
            {
                Assert.False(string.IsNullOrEmpty(f.LabelFor("zh-CN")) || f.LabelFor("zh-CN") == f.Label, $"{d.Id}/{f.Id}");
                Assert.Equal(f.Label, f.LabelFor("en-US"));
            }
            foreach (var v in d.Capabilities.Env?.Known ?? [])
            {
                Assert.NotEqual(v.Label, v.TitleFor("zh-CN"));
                Assert.Equal(v.Label, v.TitleFor("en-US"));
            }
        }
        var claude = Builtins.Get("claude").Capabilities.Features.Single(f => f.Id == "appendSystemPrompt");
        Assert.Equal("追加系统提示词", claude.LabelFor("zh-CN"));
    }

    [Fact]
    public void Localized_text_resolves_exact_then_prefix_then_default()
    {
        var feature = new AgentFeature
        {
            Id = "x",
            Label = "Default",
            Description = "Desc",
            Localized = new()
            {
                ["zh-CN"] = new LocalizedText { Label = "简体" },
                ["fr"] = new LocalizedText { Label = "Français" },
            }
        };
        Assert.Equal("简体", feature.LabelFor("zh-CN"));
        Assert.Equal("简体", feature.LabelFor("zh-cn"));
        Assert.Equal("简体", feature.LabelFor("zh-TW"));      // same language, closest entry
        Assert.Equal("Français", feature.LabelFor("fr-CA"));  // prefix entry
        Assert.Equal("Default", feature.LabelFor("en-US"));
        Assert.Equal("Default", feature.LabelFor(null));
        Assert.Equal("Desc", feature.DescriptionFor("zh-CN")); // member not localized: default
    }

    [Fact]
    public void Localized_json_round_trips_through_the_source_generated_context()
    {
        var json = """
            { "id": "t", "capabilities": { "features": [
              { "id": "f", "label": "L", "localized": { "zh-CN": { "label": "标签", "placeholder": "占位" } } } ],
              "permission": { "modes": { "full": { "label": "Full", "localized": { "zh-CN": { "label": "全部" } } } } } } }
            """;
        var def = JsonSerializer.Deserialize(json, AgentJsonContext.Default.AgentDefinition)!;
        Assert.Equal("标签", def.Capabilities.Features[0].LabelFor("zh-CN"));
        Assert.Equal("占位", def.Capabilities.Features[0].PlaceholderFor("zh-CN"));
        Assert.Equal("全部", def.Capabilities.Permission!.Modes["full"].LabelFor("zh-CN"));
        var again = JsonSerializer.Deserialize(JsonSerializer.Serialize(def, AgentJsonContext.Default.AgentDefinition), AgentJsonContext.Default.AgentDefinition)!;
        Assert.Equal("标签", again.Capabilities.Features[0].LabelFor("zh-CN"));
    }

    [Fact]
    public void Acp_catalog_coverage_and_surface_resolver_enforce_terminal_only_for_non_acp()
    {
        var acpAgents = Builtins.All.Definitions.Where(d => d.SupportsAcp).ToList();
        var terminalOnly = Builtins.All.Definitions.Where(d => !d.SupportsAcp).Select(d => d.Id).Order().ToList();

        Assert.Equal(49, acpAgents.Count);
        Assert.Equal(
            ["agoragentic", "aider", "codebuff", "comate", "continue", "crush", "forge", "jules", "letta", "nanocoder", "openclaw", "oz", "trae"],
            terminalOnly);

        // Native and adapter specs are well-formed.
        foreach (var def in acpAgents)
        {
            var acp = def.Acp!;
            Assert.Contains(acp.Mode, new[] { "native", "adapter" });
            if (acp.Mode == "native") Assert.NotEmpty(acp.Args);
            if (acp.Mode == "adapter") Assert.NotNull(acp.Adapter);
        }

        // Round-trip ACP metadata through source-generated JSON context.
        var agy = Builtins.Get("agy");
        var back = JsonSerializer.Deserialize(
            JsonSerializer.Serialize(agy, AgentJsonContext.Default.AgentDefinition),
            AgentJsonContext.Default.AgentDefinition)!;
        Assert.True(back.SupportsAcp);
        Assert.Equal("antigravity", back.Acp!.Dialect);
        Assert.Equal(AcpPermissionStrategy.AgentMode, back.Acp.PermissionStrategy);
        Assert.Contains("--dangerously-skip-permissions", back.Acp.FullAccessArgs);
        Assert.Equal("default", back.Acp.PermissionModes![PermissionModes.Default]);
        Assert.Equal("accept-edits", back.Acp.PermissionModes[PermissionModes.AcceptEdits]);
        Assert.Equal("auto", back.Acp.PermissionModes[PermissionModes.Auto]);
        Assert.Equal("plan", back.Acp.PermissionModes[PermissionModes.Plan]);
        Assert.False(back.Acp.PermissionModes.ContainsKey(PermissionModes.Full));

        // Surface resolver enforces hard constraint: non-ACP agents ALWAYS resolve to Terminal.
        var settings = new Octopus.Core.Settings.AgentSettings { DefaultSurface = AgentSurface.Gui };
        var aider = Builtins.Get("aider");
        var opencode = Builtins.Get("opencode");
        Assert.Equal(AgentSurface.Terminal, AgentSurfaceResolver.Resolve(aider, settings));
        Assert.Equal(AgentSurface.Terminal, AgentSurfaceResolver.Resolve(aider, settings, explicitOverride: AgentSurface.Gui));
        Assert.Equal(AgentSurface.Gui, AgentSurfaceResolver.Resolve(opencode, settings));
        Assert.Equal(AgentSurface.Terminal, AgentSurfaceResolver.Resolve(opencode, settings, explicitOverride: AgentSurface.Terminal));
        Assert.Equal(AgentSurface.Terminal, AgentSurfaceResolver.Resolve(opencode, settings, acpAvailable: false));

        settings.Profiles["opencode"] = new AgentProfile { Surface = AgentSurface.Terminal };
        Assert.Equal(AgentSurface.Terminal, AgentSurfaceResolver.Resolve(opencode, settings));
    }

    [Fact]
    public void Qoder_cn_is_built_in_with_native_acp_and_expected_executables()
    {
        using var dir = new TempDir();
        var catalog = new AgentCatalog(new TestPaths(dir.Path));
        var store = new AgentDefinitionStore(new TestPaths(dir.Path), catalog);

        Assert.True(store.IsBuiltIn("qoder-cn"));
        var def = catalog.Find("qoder-cn");
        Assert.NotNull(def);
        Assert.Equal("Qoder CLI CN", def.Name);
        Assert.Equal(["qoderclicn", "qodercn"], def.Detect.Executables);
        Assert.Equal("https://qoder.com.cn/cli", def.Homepage);
        Assert.True(def.SupportsAcp);
        Assert.Equal("native", def.Acp!.Mode);
        Assert.Equal(["--acp"], def.Acp.Args);
        Assert.Contains(def.Capabilities.Env!.Known, v => v.Name == "QODERCN_CONFIG_DIR");
    }

    [Fact]
    public void User_override_with_a_stale_permission_mode_map_inherits_missing_modes()
    {
        // The devin case: an editor snapshot written before "plan" was added to the catalog froze with four of the
        // five mappings, which brought the duplicate Mode picker back. Missing entries heal from the built-in.
        using var dir = new TempDir();
        var agents = Path.Combine(dir.Path, "data", "agents");
        Directory.CreateDirectory(agents);
        File.WriteAllText(Path.Combine(agents, "devin.json"),
            """
            {
              "id": "devin",
              "name": "Devin CLI",
              "detect": { "executables": ["devin"] },
              "acp": {
                "mode": "native",
                "args": ["acp"],
                "permissionModes": {
                  "default": "ask",
                  "acceptEdits": "accept-edits",
                  "auto": "smart",
                  "full": "bypass"
                }
              }
            }
            """);

        var catalog = new AgentCatalog(new TestPaths(dir.Path));
        var modes = catalog.Find("devin")!.Acp!.PermissionModes!;

        Assert.Equal("plan", modes["plan"]);
        Assert.Equal("ask", modes["default"]);
        Assert.Equal(5, modes.Count);
    }

    [Fact]
    public void User_override_permission_mode_values_win_over_the_built_in()
    {
        using var dir = new TempDir();
        var agents = Path.Combine(dir.Path, "data", "agents");
        Directory.CreateDirectory(agents);
        File.WriteAllText(Path.Combine(agents, "devin.json"),
            """
            {
              "id": "devin",
              "name": "Devin CLI",
              "detect": { "executables": ["devin"] },
              "acp": {
                "mode": "native",
                "args": ["acp"],
                "permissionModes": { "full": "my-own-bypass" }
              }
            }
            """);

        var catalog = new AgentCatalog(new TestPaths(dir.Path));
        var modes = catalog.Find("devin")!.Acp!.PermissionModes!;

        Assert.Equal("my-own-bypass", modes["full"]);
        Assert.Equal("plan", modes["plan"]);
    }

    [Fact]
    public void Saving_an_unchanged_copy_of_a_built_in_writes_no_freezing_file()
    {
        using var dir = new TempDir();
        var paths = new TestPaths(dir.Path);
        var catalog = new AgentCatalog(paths);
        var store = new AgentDefinitionStore(paths, catalog);

        store.Save(store.Clone(catalog.FindBuiltIn("devin")!));

        Assert.False(store.HasUserFile("devin"));
        Assert.False(File.Exists(Path.Combine(dir.Path, "data", "agents", "devin.json")));
    }

    [Fact]
    public void Saving_an_unchanged_copy_of_a_built_in_drops_the_stale_file()
    {
        using var dir = new TempDir();
        var paths = new TestPaths(dir.Path);
        var agents = Path.Combine(dir.Path, "data", "agents");
        Directory.CreateDirectory(agents);
        var stale = Path.Combine(agents, "devin.json");
        File.WriteAllText(stale, "{ \"id\": \"devin\", \"name\": \"Devin CLI\" }");
        var catalog = new AgentCatalog(paths);
        var store = new AgentDefinitionStore(paths, catalog);
        Assert.True(store.HasUserFile("devin"));

        store.Save(store.Clone(catalog.FindBuiltIn("devin")!));

        Assert.False(store.HasUserFile("devin"));
        Assert.False(File.Exists(stale));
    }

    [Fact]
    public void Saving_a_real_customization_still_writes_the_file()
    {
        using var dir = new TempDir();
        var paths = new TestPaths(dir.Path);
        var catalog = new AgentCatalog(paths);
        var store = new AgentDefinitionStore(paths, catalog);
        var customized = store.Clone(catalog.FindBuiltIn("devin")!);
        customized.Name = "My Devin";

        store.Save(customized);

        Assert.True(store.HasUserFile("devin"));
        Assert.Equal("My Devin", catalog.Find("devin")!.Name);
    }

    [Fact]
    public void Minimax_catalog_targets_official_mcode_cli_native_acp_accounts_and_provider_overlay()
    {
        var def = Builtins.Get("minimax");

        Assert.Equal(["mcode"], def.Detect.Executables);
        Assert.Contains("~/.minimax-code/bin", def.Detect.ExtraDirs);
        Assert.Contains("%USERPROFILE%/.minimax-code", def.Detect.ExtraDirs);
        Assert.Equal(["-m", "{value}"], def.Capabilities.Model?.Args);
        Assert.Equal(["-c"], def.Capabilities.Resume?.ContinueLatest);
        Assert.Equal(["--session", "{id}"], def.Capabilities.Resume?.ById);

        Assert.NotNull(def.Accounts);
        Assert.Equal(AccountModes.EnvDir, def.Accounts!.Mode);
        Assert.Equal("MINIMAX_DATA_DIR", def.Accounts.Env);
        Assert.Equal("~/.minimax", def.Accounts.DefaultDir);
        Assert.Equal(["login"], def.Accounts.LoginArgs);

        Assert.NotNull(def.Acp);
        Assert.Equal("native", def.Acp!.Mode);
        Assert.Equal(["acp"], def.Acp.Args);
        Assert.Equal("minimax", def.Acp.Dialect);
        Assert.Equal(AcpPermissionStrategy.AgentMode, def.Acp.PermissionStrategy);
        Assert.Equal("permissionMode", def.Acp.PermissionConfigId);
        Assert.Equal("default", def.Acp.PermissionModes!["default"]);
        Assert.Equal("auto", def.Acp.PermissionModes["auto"]);
        Assert.Equal("bypassPermissions", def.Acp.PermissionModes["full"]);

        Assert.NotNull(def.ProviderSupport);
        Assert.Equal(ProviderMaterializeStrategies.MinimaxDataDirOverlay, def.ProviderSupport!.Strategy);
        Assert.Equal("octopus/", def.ProviderSupport.ModelPrefix);
        Assert.True(def.ProviderSupport.SupportsProtocol(ProviderProtocol.Anthropic));
        Assert.True(def.ProviderSupport.SupportsProtocol(ProviderProtocol.OpenAIChat));
        Assert.True(def.ProviderSupport.SupportsProtocol(ProviderProtocol.OpenAIResponses));
        Assert.True(def.ProviderSupport.SupportsProtocol(ProviderProtocol.Gemini));
    }

    [Fact]
    public void User_override_inherits_built_in_permission_config_id_when_omitted()
    {
        using var dir = new TempDir();
        var agents = Path.Combine(dir.Path, "data", "agents");
        Directory.CreateDirectory(agents);
        File.WriteAllText(Path.Combine(agents, "minimax.json"),
            """
            {
              "id": "minimax",
              "name": "MiniMax Code",
              "detect": { "executables": ["mcode"] },
              "acp": {
                "mode": "native",
                "args": ["acp"],
                "dialect": "minimax"
              }
            }
            """);

        var catalog = new AgentCatalog(new TestPaths(dir.Path));
        var acp = catalog.Find("minimax")!.Acp!;

        Assert.Equal("permissionMode", acp.PermissionConfigId);
        Assert.Equal("bypassPermissions", acp.PermissionModes!["full"]);
    }

    [Fact]
    public void Doubao_definition_declares_cli_and_native_acp_capabilities()
    {
        var def = Builtins.Get("doubao");

        Assert.Equal("Doubao CLI", def.Name);
        Assert.Equal("bytedance", def.ModelVendor);
        Assert.Equal(["doubao"], def.Detect.Executables);
        Assert.Contains(def.Detect.InstallHints, h => h.Kind == "npm" && h.Command.Contains("@bytedance/doubao-cli", StringComparison.Ordinal));

        Assert.Equal(["--model", "{value}"], def.Capabilities.Model!.Args);
        Assert.Equal(["--effort", "{value}"], def.Capabilities.Effort!.Args);
        Assert.Equal(["-p", "{value}"], def.Capabilities.Prompt!.Args);
        Assert.Equal(["-c"], def.Capabilities.Resume!.ContinueLatest);
        Assert.Equal(["--resume", "{id}"], def.Capabilities.Resume.ById);
        Assert.Equal(["--dangerously-bypass-approvals-and-sandbox"], def.Capabilities.Permission!.Modes[PermissionModes.Full].Args);

        Assert.True(def.SupportsAcp);
        Assert.NotNull(def.Acp);
        Assert.Equal("native", def.Acp!.Mode);
        Assert.Equal(["acp", "serve"], def.Acp.Args);
        Assert.Equal(["--yolo"], def.Acp.FullAccessArgs);
        Assert.Equal("doubao", def.Acp.Dialect);
        Assert.Equal(AcpPermissionStrategy.AgentMode, def.Acp.PermissionStrategy);
        Assert.Equal("default", def.Acp.PermissionModes![PermissionModes.Default]);
        Assert.Equal("auto", def.Acp.PermissionModes[PermissionModes.Auto]);
        Assert.Equal("plan", def.Acp.PermissionModes[PermissionModes.Plan]);
        Assert.Equal("bypass_permissions", def.Acp.PermissionModes[PermissionModes.Full]);
    }
}
