using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.Agents.Signals;
using Octopus.Core.Agents;
using Octopus.Platform;

namespace Octopus.Agents.Providers;

/// <summary>
/// Compiles a <see cref="ModelProviderRecord"/> (or a remote tunnel loopback endpoint) into isolated per-agent
/// environment variables and overlay configuration files without mutating the user's native CLI directories
/// (design/20-模型提供商与模型托管.md §4.2).
/// </summary>
public sealed class ProviderMaterializer
{
    public const string ProviderKeyEnvName = "OCTOPUS_PROVIDER_KEY";
    public const string OpenCodeConfigContentEnv = "OPENCODE_CONFIG_CONTENT";
    public const string OpenCodeProviderId = "octopus";
    public const string ClaudeAutoModeServerEnvName = "CLAUDE_CODE_AUTO_MODE_SERVER";
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private readonly IAppPaths _paths;
    private readonly string _home;

    public ProviderMaterializer(IAppPaths paths, string? home = null)
    {
        _paths = paths;
        _home = home ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    public ProviderMaterialization Materialize(
        AgentDefinition definition,
        ModelProviderRecord provider,
        string? apiKey,
        string? selectedModelId = null,
        string? baseUrlOverride = null,
        string? dirKeyOverride = null)
    {
        var cap = definition.ProviderSupport
            ?? throw new InvalidOperationException($"Agent '{definition.Id}' does not declare providerSupport.");

        var effectiveBaseUrl = string.IsNullOrWhiteSpace(baseUrlOverride)
            ? provider.BaseUrl.Trim().TrimEnd('/')
            : baseUrlOverride.Trim().TrimEnd('/');
        var dirKey = SanitizeKey(dirKeyOverride ?? provider.Id);

        return cap.Strategy switch
        {
            ProviderMaterializeStrategies.CodexHomeOverlay =>
                MaterializeCodexHome(definition, cap, provider, apiKey, selectedModelId, effectiveBaseUrl, dirKey),
            ProviderMaterializeStrategies.OpenCodeConfigOverlay =>
                MaterializeOpenCodeOverlay(cap, provider, apiKey, effectiveBaseUrl),
            ProviderMaterializeStrategies.KimiHomeOverlay =>
                MaterializeKimiHome(definition, cap, provider, apiKey, selectedModelId, effectiveBaseUrl, dirKey),
            ProviderMaterializeStrategies.PiAgentDirOverlay =>
                MaterializePiAgentDir(definition, cap, provider, apiKey, effectiveBaseUrl, dirKey),
            ProviderMaterializeStrategies.VibeHomeOverlay =>
                MaterializeVibeHome(definition, cap, provider, apiKey, selectedModelId, effectiveBaseUrl, dirKey),
            ProviderMaterializeStrategies.CrushConfigOverlay =>
                MaterializeCrushConfig(definition, cap, provider, apiKey, effectiveBaseUrl, dirKey),
            ProviderMaterializeStrategies.GrokHomeOverlay =>
                MaterializeGrokHome(definition, cap, provider, apiKey, selectedModelId, effectiveBaseUrl, dirKey),
            ProviderMaterializeStrategies.NanocoderEnvOverlay =>
                MaterializeNanocoderEnv(cap, provider, apiKey, effectiveBaseUrl),
            ProviderMaterializeStrategies.ContinueConfigOverlay =>
                MaterializeContinueConfig(definition, cap, provider, apiKey, selectedModelId, effectiveBaseUrl, dirKey),
            ProviderMaterializeStrategies.VtCodeConfigOverlay =>
                MaterializeVtCodeConfig(definition, cap, provider, apiKey, selectedModelId, effectiveBaseUrl, dirKey),
            ProviderMaterializeStrategies.MinimaxDataDirOverlay =>
                MaterializeMinimaxDataDir(definition, cap, provider, apiKey, selectedModelId, effectiveBaseUrl, dirKey),
            _ =>
                MaterializeEnv(definition, cap, provider, apiKey, selectedModelId, effectiveBaseUrl, dirKey),
        };
    }

    /// <summary>Materializes a remote controller API tunnel descriptor pointing at the remote host's loopback proxy.</summary>
    public ProviderMaterialization MaterializeTunnel(
        AgentDefinition definition,
        RemoteTunnelProviderSpec spec,
        string loopbackBaseUrl,
        string? selectedModelId = null)
    {
        var synthetic = new ModelProviderRecord
        {
            Id = "tunnel_" + SanitizeKey(spec.GrantToken),
            Name = spec.DisplayName,
            Protocol = spec.Protocol,
            BaseUrl = loopbackBaseUrl,
            AuthEnvPreference = spec.AuthEnvPreference,
            IsolateConfigDir = spec.IsolateConfigDir,
            EnableAutoModeServer = spec.EnableAutoModeServer,
            Models = spec.Models,
        };
        var fakeKey = "oct-tunnel-" + spec.GrantToken;
        return Materialize(definition, synthetic, fakeKey, selectedModelId, loopbackBaseUrl, synthetic.Id);
    }

    private ProviderMaterialization MaterializeEnv(
        AgentDefinition definition,
        AgentProviderCapability cap,
        ModelProviderRecord provider,
        string? apiKey,
        string? selectedModelId,
        string effectiveBaseUrl,
        string dirKey)
    {
        Dictionary<string, string> env = [with(StringComparer.Ordinal)];
        var unsets = new List<string>(cap.UnsetEnv);
        var protoKey = ProviderProtocolNames.ToConfigName(provider.Protocol);

        if (cap.ProtocolExtraEnv is not null)
        {
            foreach (var (k, v) in cap.ProtocolExtraEnv)
            {
                if (string.Equals(k, protoKey, StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var (ek, ev) in v) env[ek] = ev;
                }
            }
        }

        // Base URL (never set custom URL for GeminiOfficialKey unless explicitly overridden by a tunnel).
        var baseUrlEnv = LookupProtocolMap(cap.ProtocolBaseUrlEnvs, protoKey) ?? cap.BaseUrlEnv;
        if (!string.IsNullOrWhiteSpace(baseUrlEnv)
            && !string.IsNullOrWhiteSpace(effectiveBaseUrl)
            && (provider.Protocol != ProviderProtocol.GeminiOfficialKey || effectiveBaseUrl.StartsWith("http://127.0.0.1", StringComparison.OrdinalIgnoreCase)))
        {
            env[baseUrlEnv] = effectiveBaseUrl;
        }

        // API key env var selection (respect provider.AuthEnvPreference when the agent supports AltApiKeyEnv, e.g. Claude).
        var apiKeyEnv = LookupProtocolMap(cap.ProtocolApiKeyEnvs, protoKey) ?? cap.ApiKeyEnv;
        if (!string.IsNullOrWhiteSpace(provider.AuthEnvPreference)
            && (string.Equals(provider.AuthEnvPreference, cap.ApiKeyEnv, StringComparison.Ordinal)
                || string.Equals(provider.AuthEnvPreference, cap.AltApiKeyEnv, StringComparison.Ordinal)))
        {
            apiKeyEnv = provider.AuthEnvPreference;
        }

        if (!string.IsNullOrWhiteSpace(apiKeyEnv) && !string.IsNullOrEmpty(apiKey))
        {
            env[apiKeyEnv] = apiKey;
        }

        // Model env & tier slot mappings (e.g. Claude ANTHROPIC_DEFAULT_{OPUS,SONNET,HAIKU}_MODEL).
        var modelPrefix = LookupProtocolMap(cap.ProtocolModelPrefixes, protoKey) ?? cap.ModelPrefix;
        var enabledModels = provider.Models.Where(m => m.Enabled && !string.IsNullOrWhiteSpace(m.Id)).ToList();
        var trimmedSelected = string.IsNullOrWhiteSpace(selectedModelId) ? null : selectedModelId.Trim();
        var selectedMatchesConfigured = trimmedSelected is not null
            && enabledModels.Any(m => string.Equals(m.Id, trimmedSelected, StringComparison.OrdinalIgnoreCase));
        var selectedSlotAlias = !selectedMatchesConfigured && cap.TierModelEnvs is { Count: > 0 }
            ? NormalizeBuiltInSlotAlias(trimmedSelected)
            : null;

        string? flagship = null;
        string? balanced = null;
        string? fast = null;
        if (cap.TierModelEnvs is { Count: > 0 } && enabledModels.Count > 0)
        {
            // Never leak a built-in Claude slot alias (e.g. "opus"/"sonnet"/"haiku"/"default") into tier env vars
            // when the managed provider declares concrete model ids.
            var tierFallback = trimmedSelected is not null && selectedSlotAlias is null
                ? trimmedSelected
                : enabledModels[0].Id;

            flagship = enabledModels.FirstOrDefault(m => m.Tier == ModelSlotTier.Flagship)?.Id ?? tierFallback;
            balanced = enabledModels.FirstOrDefault(m => m.Tier == ModelSlotTier.Balanced)?.Id ?? flagship;
            fast = enabledModels.FirstOrDefault(m => m.Tier == ModelSlotTier.Fast)?.Id ?? balanced;

            foreach (var (tierKey, envName) in cap.TierModelEnvs)
            {
                if (string.IsNullOrWhiteSpace(envName)) continue;
                var modelForTier = tierKey.ToLowerInvariant() switch
                {
                    "flagship" => flagship,
                    "balanced" => balanced,
                    "fast" => fast,
                    _ => null,
                };
                if (!string.IsNullOrWhiteSpace(modelForTier))
                {
                    env[envName] = modelForTier;
                }
            }
        }

        string? fallbackModel;
        if (selectedSlotAlias is not null && enabledModels.Count > 0)
        {
            fallbackModel = selectedSlotAlias switch
            {
                "opus" => flagship,
                "sonnet" => balanced,
                "haiku" => fast,
                "fable" => enabledModels.FirstOrDefault(m => m.Id.Contains("fable", StringComparison.OrdinalIgnoreCase))?.Id ?? flagship,
                _ => flagship ?? enabledModels[0].Id,
            };
        }
        else if (trimmedSelected is not null && !string.Equals(trimmedSelected, "default", StringComparison.OrdinalIgnoreCase))
        {
            fallbackModel = trimmedSelected;
        }
        else
        {
            fallbackModel = flagship ?? enabledModels.FirstOrDefault()?.Id;
        }

        if (!string.IsNullOrWhiteSpace(cap.ModelEnv) && !string.IsNullOrWhiteSpace(fallbackModel))
        {
            var envModel = cap.ApplyModelPrefixToModelEnv
                && !string.IsNullOrWhiteSpace(modelPrefix)
                && !fallbackModel.StartsWith(modelPrefix, StringComparison.OrdinalIgnoreCase)
                    ? modelPrefix + fallbackModel
                    : fallbackModel;
            env[cap.ModelEnv] = envModel;
            if (string.Equals(definition.Id, "claude", StringComparison.OrdinalIgnoreCase)
                && string.Equals(cap.ModelEnv, "ANTHROPIC_MODEL", StringComparison.OrdinalIgnoreCase))
            {
                // Newer Claude Code builds consult ANTHROPIC_DEFAULT_MODEL when resolving "/model default"
                // rather than ANTHROPIC_MODEL; keep both aligned so default never falls back to Opus (#403).
                env["ANTHROPIC_DEFAULT_MODEL"] = envModel;
            }
        }

        // Isolate config dir (e.g. CLAUDE_CONFIG_DIR) so official OAuth sessions never conflict with API provider launches.
        string? isolatedDir = null;
        if (provider.IsolateConfigDir && !string.IsNullOrWhiteSpace(cap.IsolateConfigDirEnv))
        {
            isolatedDir = Path.Combine(_paths.DataDirectory, "provider-homes", definition.Id, dirKey);
            EnsurePrivateDirectory(isolatedDir);
            if (string.Equals(definition.Id, "claude", StringComparison.OrdinalIgnoreCase))
            {
                SyncClaudeNonSecretFiles(isolatedDir);
            }
            env[cap.IsolateConfigDirEnv] = isolatedDir;
        }

        // Disable Claude Code server-side Auto Mode classifier by default for managed providers unless explicitly opted in.
        if (string.Equals(definition.Id, "claude", StringComparison.OrdinalIgnoreCase) && !provider.EnableAutoModeServer)
        {
            env[ClaudeAutoModeServerEnvName] = "0";
        }

        // Never unset keys we explicitly injected.
        unsets.RemoveAll(k => env.ContainsKey(k));
        var extraArgs = cap.ExtraArgs is { Count: > 0 } ? cap.ExtraArgs.ToList() : null;
        return new ProviderMaterialization(env, unsets, modelPrefix, isolatedDir, extraArgs);
    }

    private ProviderMaterialization MaterializeCodexHome(
        AgentDefinition definition,
        AgentProviderCapability cap,
        ModelProviderRecord provider,
        string? apiKey,
        string? selectedModelId,
        string effectiveBaseUrl,
        string dirKey)
    {
        var isolatedDir = Path.Combine(_paths.DataDirectory, "provider-homes", definition.Id, dirKey);
        EnsurePrivateDirectory(isolatedDir);

        var catalogPath = Path.Combine(isolatedDir, "catalog.json");
        var configPath = Path.Combine(isolatedDir, "config.toml");

        var effectiveModels = ResolveEffectiveModels(provider, selectedModelId);
        string? effectiveCatalogPath = null;
        if (effectiveModels.Count > 0)
        {
            WriteCodexCatalog(catalogPath, effectiveModels);
            effectiveCatalogPath = catalogPath;
        }
        else if (File.Exists(catalogPath))
        {
            try { File.Delete(catalogPath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        WriteCodexConfig(configPath, provider, selectedModelId, effectiveBaseUrl, effectiveCatalogPath);

        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["CODEX_HOME"] = isolatedDir,
        };
        if (!string.IsNullOrEmpty(apiKey))
        {
            env[ProviderKeyEnvName] = apiKey;
        }

        var unsets = cap.UnsetEnv.Where(k => !env.ContainsKey(k)).ToList();
        return new ProviderMaterialization(env, unsets, cap.ModelPrefix, isolatedDir);
    }

    private static ProviderMaterialization MaterializeOpenCodeOverlay(
        AgentProviderCapability cap,
        ModelProviderRecord provider,
        string? apiKey,
        string effectiveBaseUrl)
    {
        var npmPackage = provider.Protocol switch
        {
            ProviderProtocol.Anthropic => "@ai-sdk/anthropic",
            ProviderProtocol.Gemini or ProviderProtocol.GeminiOfficialKey => "@ai-sdk/google",
            _ => "@ai-sdk/openai-compatible",
        };

        var optionsObj = new JsonObject
        {
            ["apiKey"] = $"{{env:{ProviderKeyEnvName}}}",
        };
        if (!string.IsNullOrWhiteSpace(effectiveBaseUrl))
        {
            optionsObj["baseURL"] = effectiveBaseUrl;
        }
        if (provider.Headers.Count > 0)
        {
            var headersObj = new JsonObject();
            foreach (var (k, v) in provider.Headers) headersObj[k] = v;
            optionsObj["headers"] = headersObj;
        }

        var modelsObj = new JsonObject();
        foreach (var model in provider.Models.Where(m => m.Enabled && !string.IsNullOrWhiteSpace(m.Id)))
        {
            var mObj = new JsonObject
            {
                ["name"] = model.EffectiveLabel,
            };
            if (model.ContextWindow is > 0)
            {
                mObj["limit"] = new JsonObject { ["context"] = model.ContextWindow.Value };
            }
            modelsObj[model.Id] = mObj;
        }

        var root = new JsonObject
        {
            ["provider"] = new JsonObject
            {
                [OpenCodeProviderId] = new JsonObject
                {
                    ["name"] = provider.Name,
                    ["npm"] = npmPackage,
                    ["options"] = optionsObj,
                    ["models"] = modelsObj,
                },
            },
        };

        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [OpenCodeConfigContentEnv] = root.ToJsonString(),
        };
        if (!string.IsNullOrEmpty(apiKey))
        {
            env[ProviderKeyEnvName] = apiKey;
        }

        var unsets = cap.UnsetEnv.Where(k => !env.ContainsKey(k)).ToList();
        var prefix = string.IsNullOrWhiteSpace(cap.ModelPrefix) ? $"{OpenCodeProviderId}/" : cap.ModelPrefix;
        return new ProviderMaterialization(env, unsets, prefix, null);
    }

    private ProviderMaterialization MaterializeKimiHome(
        AgentDefinition definition,
        AgentProviderCapability cap,
        ModelProviderRecord provider,
        string? apiKey,
        string? selectedModelId,
        string effectiveBaseUrl,
        string dirKey)
    {
        var isolatedDir = Path.Combine(_paths.DataDirectory, "provider-homes", definition.Id, dirKey);
        EnsurePrivateDirectory(isolatedDir);

        var providerType = provider.Protocol switch
        {
            ProviderProtocol.Anthropic => "anthropic",
            ProviderProtocol.OpenAIResponses => "openai_responses",
            _ => "openai",
        };
        var models = ResolveEffectiveModels(provider, selectedModelId);
        var defaultModel = !string.IsNullOrWhiteSpace(selectedModelId)
            ? selectedModelId.Trim()
            : models.FirstOrDefault()?.Id;

        var sb = new StringBuilder();
        sb.AppendLine("# Managed by Octopus (provider overlay — native ~/.kimi-code/config.toml is untouched)");
        if (!string.IsNullOrWhiteSpace(defaultModel))
        {
            sb.AppendLine($"default_model = \"{EscapeToml(defaultModel)}\"");
        }
        sb.AppendLine();
        sb.AppendLine($"[providers.{OpenCodeProviderId}]");
        sb.AppendLine($"type = \"{providerType}\"");
        if (!string.IsNullOrWhiteSpace(effectiveBaseUrl))
        {
            sb.AppendLine($"base_url = \"{EscapeToml(effectiveBaseUrl)}\"");
        }
        sb.AppendLine($"api_key_env = \"{ProviderKeyEnvName}\"");

        foreach (var model in models)
        {
            sb.AppendLine();
            sb.AppendLine($"[models.\"{EscapeToml(model.Id)}\"]");
            sb.AppendLine($"provider = \"{OpenCodeProviderId}\"");
            sb.AppendLine($"model = \"{EscapeToml(model.Id)}\"");
            if (model.ContextWindow is > 0)
            {
                sb.AppendLine($"max_context_size = {model.ContextWindow.Value}");
            }
        }

        File.WriteAllText(Path.Combine(isolatedDir, "config.toml"), sb.ToString(), Utf8NoBom);

        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["KIMI_CODE_HOME"] = isolatedDir,
        };
        if (!string.IsNullOrEmpty(apiKey))
        {
            env[ProviderKeyEnvName] = apiKey;
        }
        var unsets = cap.UnsetEnv.Where(k => !env.ContainsKey(k)).ToList();
        return new ProviderMaterialization(env, unsets, cap.ModelPrefix, isolatedDir);
    }

    private ProviderMaterialization MaterializePiAgentDir(
        AgentDefinition definition,
        AgentProviderCapability cap,
        ModelProviderRecord provider,
        string? apiKey,
        string effectiveBaseUrl,
        string dirKey)
    {
        // PI_CODING_AGENT_DIR points directly to the leaf agent directory (contains models.json directly).
        var isolatedDir = Path.Combine(_paths.DataDirectory, "provider-homes", definition.Id, dirKey);
        EnsurePrivateDirectory(isolatedDir);

        var api = provider.Protocol switch
        {
            ProviderProtocol.Anthropic => "anthropic-messages",
            ProviderProtocol.OpenAIResponses => "openai-responses",
            ProviderProtocol.Gemini or ProviderProtocol.GeminiOfficialKey => "google-generative-ai",
            _ => "openai-completions",
        };

        var modelsArr = new JsonArray();
        foreach (var model in provider.Models.Where(m => m.Enabled && !string.IsNullOrWhiteSpace(m.Id)))
        {
            var mObj = new JsonObject
            {
                ["id"] = model.Id,
                ["name"] = model.EffectiveLabel,
            };
            if (model.ContextWindow is > 0)
            {
                mObj["contextWindow"] = model.ContextWindow.Value;
            }
            modelsArr.Add((JsonNode)mObj);
        }

        var providerObj = new JsonObject
        {
            ["api"] = api,
            ["apiKey"] = $"${ProviderKeyEnvName}",
            ["models"] = modelsArr,
        };
        if (!string.IsNullOrWhiteSpace(effectiveBaseUrl))
        {
            providerObj["baseUrl"] = effectiveBaseUrl;
        }
        if (provider.Headers.Count > 0)
        {
            var headersObj = new JsonObject();
            foreach (var (k, v) in provider.Headers) headersObj[k] = v;
            providerObj["headers"] = headersObj;
        }

        var root = new JsonObject
        {
            ["providers"] = new JsonObject
            {
                [OpenCodeProviderId] = providerObj,
            },
        };
        File.WriteAllText(
            Path.Combine(isolatedDir, "models.json"),
            root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
            Utf8NoBom);

        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["PI_CODING_AGENT_DIR"] = isolatedDir,
        };
        if (!string.IsNullOrEmpty(apiKey))
        {
            env[ProviderKeyEnvName] = apiKey;
        }

        var unsets = cap.UnsetEnv.Where(k => !env.ContainsKey(k)).ToList();
        var prefix = string.IsNullOrWhiteSpace(cap.ModelPrefix) ? $"{OpenCodeProviderId}/" : cap.ModelPrefix;
        return new ProviderMaterialization(env, unsets, prefix, isolatedDir);
    }

    private ProviderMaterialization MaterializeVibeHome(
        AgentDefinition definition,
        AgentProviderCapability cap,
        ModelProviderRecord provider,
        string? apiKey,
        string? selectedModelId,
        string effectiveBaseUrl,
        string dirKey)
    {
        var isolatedDir = Path.Combine(_paths.DataDirectory, "provider-homes", definition.Id, dirKey);
        EnsurePrivateDirectory(isolatedDir);

        var models = ResolveEffectiveModels(provider, selectedModelId);
        var activeModel = !string.IsNullOrWhiteSpace(selectedModelId)
            ? selectedModelId.Trim()
            : models.FirstOrDefault()?.Id;

        var sb = new StringBuilder();
        sb.AppendLine("# Managed by Octopus (provider overlay — native ~/.vibe/config.toml is untouched)");
        if (!string.IsNullOrWhiteSpace(activeModel))
        {
            sb.AppendLine($"active_model = \"{EscapeToml(activeModel)}\"");
        }
        sb.AppendLine();
        sb.AppendLine("[[providers]]");
        sb.AppendLine($"name = \"{OpenCodeProviderId}\"");
        if (!string.IsNullOrWhiteSpace(effectiveBaseUrl))
        {
            sb.AppendLine($"api_base = \"{EscapeToml(effectiveBaseUrl)}\"");
        }
        sb.AppendLine($"api_key_env_var = \"{ProviderKeyEnvName}\"");
        sb.AppendLine("backend = \"GENERIC\"");

        foreach (var model in models)
        {
            sb.AppendLine();
            sb.AppendLine("[[models]]");
            sb.AppendLine($"name = \"{EscapeToml(model.Id)}\"");
            sb.AppendLine($"provider = \"{OpenCodeProviderId}\"");
            sb.AppendLine($"alias = \"{EscapeToml(model.Id)}\"");
        }

        File.WriteAllText(Path.Combine(isolatedDir, "config.toml"), sb.ToString(), Utf8NoBom);

        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["VIBE_HOME"] = isolatedDir,
        };
        if (!string.IsNullOrEmpty(apiKey))
        {
            env[ProviderKeyEnvName] = apiKey;
        }
        var unsets = cap.UnsetEnv.Where(k => !env.ContainsKey(k)).ToList();
        return new ProviderMaterialization(env, unsets, cap.ModelPrefix, isolatedDir);
    }

    private ProviderMaterialization MaterializeCrushConfig(
        AgentDefinition definition,
        AgentProviderCapability cap,
        ModelProviderRecord provider,
        string? apiKey,
        string effectiveBaseUrl,
        string dirKey)
    {
        var isolatedXdg = Path.Combine(_paths.DataDirectory, "provider-homes", definition.Id, dirKey);
        var crushDir = Path.Combine(isolatedXdg, "crush");
        EnsurePrivateDirectory(isolatedXdg);
        EnsurePrivateDirectory(crushDir);

        var providerType = provider.Protocol switch
        {
            ProviderProtocol.Anthropic => "anthropic",
            ProviderProtocol.Gemini or ProviderProtocol.GeminiOfficialKey => "gemini",
            _ => "openai-compat",
        };

        var modelsArr = new JsonArray();
        foreach (var model in provider.Models.Where(m => m.Enabled && !string.IsNullOrWhiteSpace(m.Id)))
        {
            var mObj = new JsonObject
            {
                ["id"] = model.Id,
                ["name"] = model.EffectiveLabel,
            };
            if (model.ContextWindow is > 0)
            {
                mObj["context_window"] = model.ContextWindow.Value;
            }
            modelsArr.Add((JsonNode)mObj);
        }

        var providerObj = new JsonObject
        {
            ["name"] = provider.Name,
            ["type"] = providerType,
            ["api_key"] = $"${ProviderKeyEnvName}",
            ["models"] = modelsArr,
        };
        if (!string.IsNullOrWhiteSpace(effectiveBaseUrl))
        {
            providerObj["base_url"] = effectiveBaseUrl;
        }
        if (provider.Headers.Count > 0)
        {
            var headersObj = new JsonObject();
            foreach (var (k, v) in provider.Headers) headersObj[k] = v;
            providerObj["extra_headers"] = headersObj;
        }

        var root = new JsonObject
        {
            ["$schema"] = "https://charm.land/crush.json",
            ["providers"] = new JsonObject
            {
                [OpenCodeProviderId] = providerObj,
            },
        };
        File.WriteAllText(
            Path.Combine(crushDir, "crush.json"),
            root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
            Utf8NoBom);

        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["XDG_CONFIG_HOME"] = isolatedXdg,
        };
        if (!string.IsNullOrEmpty(apiKey))
        {
            env[ProviderKeyEnvName] = apiKey;
        }
        var unsets = cap.UnsetEnv.Where(k => !env.ContainsKey(k)).ToList();
        return new ProviderMaterialization(env, unsets, cap.ModelPrefix, isolatedXdg);
    }

    private ProviderMaterialization MaterializeGrokHome(
        AgentDefinition definition,
        AgentProviderCapability cap,
        ModelProviderRecord provider,
        string? apiKey,
        string? selectedModelId,
        string effectiveBaseUrl,
        string dirKey)
    {
        var isolatedDir = Path.Combine(_paths.DataDirectory, "provider-homes", definition.Id, dirKey);
        EnsurePrivateDirectory(isolatedDir);

        var apiBackend = provider.Protocol switch
        {
            ProviderProtocol.Anthropic => "messages",
            ProviderProtocol.OpenAIResponses => "responses",
            _ => "chat_completions",
        };
        var models = ResolveEffectiveModels(provider, selectedModelId);
        var defaultModel = !string.IsNullOrWhiteSpace(selectedModelId)
            ? selectedModelId.Trim()
            : models.FirstOrDefault()?.Id;

        var sb = new StringBuilder();
        sb.AppendLine("# Managed by Octopus (provider overlay — native ~/.grok/config.toml is untouched)");
        if (!string.IsNullOrWhiteSpace(defaultModel))
        {
            sb.AppendLine("[models]");
            sb.AppendLine($"default = \"{EscapeToml(defaultModel)}\"");
        }

        foreach (var model in models)
        {
            sb.AppendLine();
            sb.AppendLine($"[model.\"{EscapeToml(model.Id)}\"]");
            sb.AppendLine($"model = \"{EscapeToml(model.Id)}\"");
            sb.AppendLine($"name = \"{EscapeToml(model.EffectiveLabel)}\"");
            if (!string.IsNullOrWhiteSpace(effectiveBaseUrl))
            {
                sb.AppendLine($"base_url = \"{EscapeToml(effectiveBaseUrl)}\"");
            }
            sb.AppendLine($"env_key = \"{ProviderKeyEnvName}\"");
            sb.AppendLine($"api_backend = \"{apiBackend}\"");
        }

        File.WriteAllText(Path.Combine(isolatedDir, "config.toml"), sb.ToString(), Utf8NoBom);

        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GROK_HOME"] = isolatedDir,
        };
        if (!string.IsNullOrEmpty(apiKey))
        {
            env[ProviderKeyEnvName] = apiKey;
        }
        var unsets = cap.UnsetEnv.Where(k => !env.ContainsKey(k)).ToList();
        return new ProviderMaterialization(env, unsets, cap.ModelPrefix, isolatedDir);
    }

    private static ProviderMaterialization MaterializeNanocoderEnv(
        AgentProviderCapability cap,
        ModelProviderRecord provider,
        string? apiKey,
        string effectiveBaseUrl)
    {
        var providerObj = new JsonObject();
        if (!string.IsNullOrWhiteSpace(effectiveBaseUrl))
        {
            providerObj["apiBase"] = effectiveBaseUrl;
        }
        if (!string.IsNullOrEmpty(apiKey))
        {
            providerObj["apiKey"] = apiKey;
        }
        var modelsArr = new JsonArray();
        foreach (var model in provider.Models.Where(m => m.Enabled && !string.IsNullOrWhiteSpace(m.Id)))
        {
            modelsArr.Add((JsonNode)JsonValue.Create(model.Id)!);
        }
        if (modelsArr.Count > 0)
        {
            providerObj["models"] = modelsArr;
        }

        var root = new JsonObject
        {
            [OpenCodeProviderId] = providerObj,
        };

        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["NANOCODER_PROVIDERS"] = root.ToJsonString(),
        };
        var unsets = cap.UnsetEnv.Where(k => !env.ContainsKey(k)).ToList();
        return new ProviderMaterialization(env, unsets, cap.ModelPrefix, null);
    }

    private ProviderMaterialization MaterializeContinueConfig(
        AgentDefinition definition,
        AgentProviderCapability cap,
        ModelProviderRecord provider,
        string? apiKey,
        string? selectedModelId,
        string effectiveBaseUrl,
        string dirKey)
    {
        var isolatedDir = Path.Combine(_paths.DataDirectory, "provider-homes", definition.Id, dirKey);
        EnsurePrivateDirectory(isolatedDir);

        var providerName = provider.Protocol switch
        {
            ProviderProtocol.Anthropic => "anthropic",
            ProviderProtocol.Gemini or ProviderProtocol.GeminiOfficialKey => "gemini",
            _ => "openai",
        };
        var models = ResolveEffectiveModels(provider, selectedModelId);

        var sb = new StringBuilder();
        sb.AppendLine("# Managed by Octopus (provider overlay — native ~/.continue/config.yaml is untouched)");
        sb.AppendLine($"name: \"{EscapeToml(provider.Name)}\"");
        sb.AppendLine("version: 1.0.0");
        sb.AppendLine("schema: v1");
        sb.AppendLine("models:");
        foreach (var model in models)
        {
            sb.AppendLine($"  - name: \"{EscapeToml(model.EffectiveLabel)}\"");
            sb.AppendLine($"    provider: \"{providerName}\"");
            sb.AppendLine($"    model: \"{EscapeToml(model.Id)}\"");
            if (!string.IsNullOrWhiteSpace(effectiveBaseUrl))
            {
                sb.AppendLine($"    apiBase: \"{EscapeToml(effectiveBaseUrl)}\"");
            }
            sb.AppendLine($"    apiKey: ${{{{ secrets.{ProviderKeyEnvName} }}}}");
        }

        var configPath = Path.Combine(isolatedDir, "config.yaml");
        File.WriteAllText(configPath, sb.ToString(), Utf8NoBom);

        Dictionary<string, string> env = [with(StringComparer.Ordinal)];
        if (!string.IsNullOrEmpty(apiKey))
        {
            env[ProviderKeyEnvName] = apiKey;
        }
        var unsets = cap.UnsetEnv.Where(k => !env.ContainsKey(k)).ToList();
        return new ProviderMaterialization(env, unsets, cap.ModelPrefix, isolatedDir, ["--config", configPath]);
    }

    private ProviderMaterialization MaterializeVtCodeConfig(
        AgentDefinition definition,
        AgentProviderCapability cap,
        ModelProviderRecord provider,
        string? apiKey,
        string? selectedModelId,
        string effectiveBaseUrl,
        string dirKey)
    {
        var isolatedDir = Path.Combine(_paths.DataDirectory, "provider-homes", definition.Id, dirKey);
        EnsurePrivateDirectory(isolatedDir);

        var apiFormat = provider.Protocol switch
        {
            ProviderProtocol.Anthropic => "anthropic-messages",
            ProviderProtocol.OpenAIResponses => "openai-responses",
            _ => "openai-chat",
        };
        var models = ResolveEffectiveModels(provider, selectedModelId);
        var defaultModel = !string.IsNullOrWhiteSpace(selectedModelId)
            ? selectedModelId.Trim()
            : models.FirstOrDefault()?.Id ?? "";

        var sb = new StringBuilder();
        sb.AppendLine("# Managed by Octopus (provider overlay — native ~/.config/vtcode/vtcode.toml is untouched)");
        sb.AppendLine("[agent]");
        sb.AppendLine($"provider = \"{OpenCodeProviderId}\"");
        if (!string.IsNullOrWhiteSpace(defaultModel))
        {
            sb.AppendLine($"default_model = \"{EscapeToml(defaultModel)}\"");
        }
        sb.AppendLine($"api_key_env = \"{ProviderKeyEnvName}\"");
        sb.AppendLine();
        sb.AppendLine("[[custom_providers]]");
        sb.AppendLine($"name = \"{OpenCodeProviderId}\"");
        sb.AppendLine($"display_name = \"{EscapeToml(provider.Name)}\"");
        if (!string.IsNullOrWhiteSpace(effectiveBaseUrl))
        {
            sb.AppendLine($"base_url = \"{EscapeToml(effectiveBaseUrl)}\"");
        }
        sb.AppendLine($"api_key_env = \"{ProviderKeyEnvName}\"");
        if (!string.IsNullOrWhiteSpace(defaultModel))
        {
            sb.AppendLine($"model = \"{EscapeToml(defaultModel)}\"");
        }
        var ctx = models.FirstOrDefault(m => string.Equals(m.Id, defaultModel, StringComparison.Ordinal))?.ContextWindow
            ?? models.FirstOrDefault()?.ContextWindow;
        if (ctx is > 0)
        {
            sb.AppendLine($"context_window = {ctx.Value}");
        }
        sb.AppendLine($"api_format = \"{apiFormat}\"");

        var configPath = Path.Combine(isolatedDir, "vtcode.toml");
        File.WriteAllText(configPath, sb.ToString(), Utf8NoBom);

        Dictionary<string, string> env = [with(StringComparer.Ordinal)];
        if (!string.IsNullOrEmpty(apiKey))
        {
            env[ProviderKeyEnvName] = apiKey;
        }
        var unsets = cap.UnsetEnv.Where(k => !env.ContainsKey(k)).ToList();
        return new ProviderMaterialization(env, unsets, cap.ModelPrefix, isolatedDir, ["--config", configPath]);
    }

    private ProviderMaterialization MaterializeMinimaxDataDir(
        AgentDefinition definition,
        AgentProviderCapability cap,
        ModelProviderRecord provider,
        string? apiKey,
        string? selectedModelId,
        string effectiveBaseUrl,
        string dirKey)
    {
        var isolatedDir = Path.Combine(_paths.DataDirectory, "provider-homes", definition.Id, dirKey);
        EnsurePrivateDirectory(isolatedDir);
        SyncMinimaxNonSecretDirs(isolatedDir);

        var apiFormat = provider.Protocol switch
        {
            ProviderProtocol.Anthropic => "anthropic-messages",
            ProviderProtocol.OpenAIResponses => "openai-responses",
            ProviderProtocol.Gemini or ProviderProtocol.GeminiOfficialKey => "google-generative-ai",
            _ => "openai-completions",
        };

        var normalizedSelected = NormalizeMinimaxSelectedModelId(selectedModelId, OpenCodeProviderId);
        var models = ResolveEffectiveModels(provider, normalizedSelected);
        var activeModel = !string.IsNullOrWhiteSpace(normalizedSelected)
            ? normalizedSelected
            : models.FirstOrDefault()?.Id;

        var sb = new StringBuilder();
        sb.AppendLine("# Managed by Octopus (provider overlay — native ~/.minimax/config.yaml is untouched)");
        if (!string.IsNullOrWhiteSpace(activeModel))
        {
            sb.AppendLine($"defaultModel: \"{EscapeYamlDoubleQuoted($"{OpenCodeProviderId}/{activeModel}")}\"");
        }
        sb.AppendLine("custom_provider:");
        sb.AppendLine($"  {OpenCodeProviderId}:");
        sb.AppendLine("    kind: \"custom\"");
        sb.AppendLine("    enabled: true");
        sb.AppendLine($"    name: \"{EscapeYamlDoubleQuoted(string.IsNullOrWhiteSpace(provider.Name) ? OpenCodeProviderId : provider.Name)}\"");
        sb.AppendLine($"    api: \"{apiFormat}\"");
        sb.AppendLine("    options:");
        if (!string.IsNullOrEmpty(apiKey))
        {
            sb.AppendLine($"      apiKey: \"${{{ProviderKeyEnvName}}}\"");
        }
        if (!string.IsNullOrWhiteSpace(effectiveBaseUrl))
        {
            sb.AppendLine($"      baseURL: \"{EscapeYamlDoubleQuoted(effectiveBaseUrl)}\"");
        }
        if (provider.Headers.Count > 0)
        {
            sb.AppendLine("      headers:");
            foreach (var (k, v) in provider.Headers)
            {
                if (string.IsNullOrWhiteSpace(k)) continue;
                sb.AppendLine($"        \"{EscapeYamlDoubleQuoted(k)}\": \"{EscapeYamlDoubleQuoted(v)}\"");
            }
        }
        sb.AppendLine("    models:");
        foreach (var model in models)
        {
            sb.AppendLine($"      \"{EscapeYamlDoubleQuoted(model.Id)}\":");
            sb.AppendLine($"        name: \"{EscapeYamlDoubleQuoted(model.EffectiveLabel)}\"");
            sb.AppendLine("        enabled: true");
            if (model.ContextWindow is > 0)
            {
                sb.AppendLine("        limit:");
                sb.AppendLine($"          context: {model.ContextWindow.Value}");
            }
            var efforts = ModelEffortInference.ResolveEffectiveEfforts(model.Id, model.SupportedEfforts, provider.Protocol);
            if (efforts.Count > 0)
            {
                sb.AppendLine("        thinking:");
                sb.AppendLine("          effortOptions:");
                foreach (var effort in efforts)
                {
                    sb.AppendLine($"            - \"{EscapeYamlDoubleQuoted(effort)}\"");
                }
            }
        }

        var configPath = Path.Combine(isolatedDir, "config.yaml");
        File.WriteAllText(configPath, sb.ToString(), Utf8NoBom);
        EnsurePrivateFile(configPath);

        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["MINIMAX_DATA_DIR"] = isolatedDir,
            ["MAVIS_DATA_DIR"] = isolatedDir,
        };
        if (!string.IsNullOrEmpty(apiKey))
        {
            env[ProviderKeyEnvName] = apiKey;
        }
        var unsets = cap.UnsetEnv.Where(k => !env.ContainsKey(k)).ToList();
        var prefix = string.IsNullOrWhiteSpace(cap.ModelPrefix) ? $"{OpenCodeProviderId}/" : cap.ModelPrefix;
        return new ProviderMaterialization(env, unsets, prefix, isolatedDir);
    }

    private static string? NormalizeMinimaxSelectedModelId(string? raw, string providerKey)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();

        // Decode MiniMax ACP encoded model values ("m:<provider>:<model>:u" or "m:<provider>:<model>:v:<variant>").
        var parts = trimmed.Split(':');
        if ((parts.Length == 4 && parts[0] == "m" && parts[3] == "u")
            || (parts.Length == 5 && parts[0] == "m" && parts[3] == "v"))
        {
            try
            {
                var decodedModel = Uri.UnescapeDataString(parts[2]);
                if (!string.IsNullOrWhiteSpace(decodedModel))
                {
                    return decodedModel;
                }
            }
            catch (UriFormatException)
            {
            }
        }

        var prefix = providerKey + "/";
        if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[prefix.Length..].Trim();
        }
        return string.IsNullOrWhiteSpace(trimmed) ? null : trimmed;
    }

    private void SyncMinimaxNonSecretDirs(string targetDir)
    {
        var nativeDir = Path.Combine(_home, ".minimax");
        if (!Directory.Exists(nativeDir)) return;

        try
        {
            var srcSkills = Path.Combine(nativeDir, "skills");
            var dstSkills = Path.Combine(targetDir, "skills");
            if (Directory.Exists(srcSkills) && !Directory.Exists(dstSkills) && !File.Exists(dstSkills))
            {
                try
                {
                    Directory.CreateSymbolicLink(dstSkills, srcSkills);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
                {
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static List<ManagedModelSpec> ResolveEffectiveModels(ModelProviderRecord provider, string? selectedModelId)
    {
        var enabled = provider.Models.Where(m => m.Enabled && !string.IsNullOrWhiteSpace(m.Id)).ToList();
        if (!string.IsNullOrWhiteSpace(selectedModelId))
        {
            var trimmed = selectedModelId.Trim();
            if (!enabled.Any(m => string.Equals(m.Id, trimmed, StringComparison.Ordinal)))
            {
                enabled.Insert(0, new ManagedModelSpec { Id = trimmed, DisplayName = trimmed, Enabled = true });
            }
        }
        return enabled;
    }

    /// <summary>
    /// Recursively merges two JSON objects (used to combine OpenCode's <c>OPENCODE_CONFIG_CONTENT</c> from
    /// managed providers and Octopus signal plugins without either overwriting the other).
    /// </summary>
    public static string MergeOpenCodeConfigJson(string? baseJson, string? overlayJson)
    {
        if (string.IsNullOrWhiteSpace(baseJson)) return overlayJson ?? "{}";
        if (string.IsNullOrWhiteSpace(overlayJson)) return baseJson;

        try
        {
            var baseNode = JsonNode.Parse(baseJson);
            var overlayNode = JsonNode.Parse(overlayJson);
            if (baseNode is JsonObject bObj && overlayNode is JsonObject oObj)
            {
                DeepMerge(bObj, oObj);
                return bObj.ToJsonString();
            }
        }
        catch (JsonException)
        {
        }
        return overlayJson;
    }

    private static void DeepMerge(JsonObject target, JsonObject source)
    {
        foreach (var (key, val) in source)
        {
            if (val is null)
            {
                target[key] = null;
                continue;
            }
            if (val is JsonObject srcObj && target[key] is JsonObject dstObj)
            {
                DeepMerge(dstObj, srcObj);
            }
            else if (val is JsonArray srcArr && target[key] is JsonArray dstArr)
            {
                var existing = new HashSet<string>(dstArr.Select(x => x?.ToJsonString() ?? ""), StringComparer.Ordinal);
                foreach (var item in srcArr)
                {
                    var serialized = item?.ToJsonString() ?? "";
                    if (existing.Add(serialized))
                    {
                        dstArr.Add(item?.DeepClone());
                    }
                }
            }
            else
            {
                target[key] = val.DeepClone();
            }
        }
    }

    /// <summary>Builds a human-readable, secret-free preview of both direct and remote-tunnel materialization for Settings UI.</summary>
    public static string BuildPreviewText(ModelProviderRecord provider)
    {
        var sb = new StringBuilder();
        var baseUrl = string.IsNullOrWhiteSpace(provider.BaseUrl) ? "<default>" : provider.BaseUrl.Trim().TrimEnd('/');
        var enabledModels = provider.Models.Where(m => m.Enabled).ToList();
        var flagship = enabledModels.FirstOrDefault(m => m.Tier == ModelSlotTier.Flagship)?.Id ?? enabledModels.FirstOrDefault()?.Id ?? "";
        var balanced = enabledModels.FirstOrDefault(m => m.Tier == ModelSlotTier.Balanced)?.Id ?? flagship;
        var fast = enabledModels.FirstOrDefault(m => m.Tier == ModelSlotTier.Fast)?.Id ?? balanced;

        if (provider.Protocol == ProviderProtocol.Anthropic)
        {
            var keyVar = string.IsNullOrWhiteSpace(provider.AuthEnvPreference) ? "ANTHROPIC_AUTH_TOKEN" : provider.AuthEnvPreference;
            sb.AppendLine("# Claude Code (Direct · Isolated Config Dir)");
            if (provider.IsolateConfigDir) sb.AppendLine($"CLAUDE_CONFIG_DIR=\"<DataDirectory>/provider-homes/claude/{provider.Id}\"");
            sb.AppendLine($"ANTHROPIC_BASE_URL=\"{baseUrl}\"");
            sb.AppendLine($"{keyVar}=\"<injected from ISecretStore at launch>\"");
            if (!provider.EnableAutoModeServer) sb.AppendLine($"{ClaudeAutoModeServerEnvName}=\"0\"");
            if (!string.IsNullOrEmpty(flagship)) sb.AppendLine($"ANTHROPIC_DEFAULT_OPUS_MODEL=\"{flagship}\"");
            if (!string.IsNullOrEmpty(balanced)) sb.AppendLine($"ANTHROPIC_DEFAULT_SONNET_MODEL=\"{balanced}\"");
            if (!string.IsNullOrEmpty(fast)) sb.AppendLine($"ANTHROPIC_DEFAULT_HAIKU_MODEL=\"{fast}\"");
        }
        else if (provider.Protocol is ProviderProtocol.OpenAIResponses or ProviderProtocol.OpenAIChat)
        {
            sb.AppendLine("# 1) Codex CLI (Isolated CODEX_HOME, does not modify ~/.codex)");
            sb.AppendLine($"CODEX_HOME=\"<DataDirectory>/provider-homes/codex/{provider.Id}\"");
            sb.AppendLine($"{ProviderKeyEnvName}=\"<injected from ISecretStore at launch>\"");
            sb.AppendLine($"# config.toml -> model_provider = \"octopus\", wire_api = \"responses\", base_url = \"{baseUrl}\"");
            sb.AppendLine();
            sb.AppendLine("# 2) OpenCode (Deep-merged into OPENCODE_CONFIG_CONTENT)");
            sb.AppendLine($"# provider.octopus.options.baseURL = \"{baseUrl}\", model = \"octopus/<modelId>\"");
        }
        else
        {
            sb.AppendLine("# Gemini CLI / Antigravity CLI");
            sb.AppendLine("GEMINI_API_KEY=\"<injected from ISecretStore at launch>\"");
            if (provider.Protocol == ProviderProtocol.Gemini)
            {
                sb.AppendLine($"GOOGLE_GEMINI_BASE_URL=\"{baseUrl}\"");
            }
        }

        if (provider.AllowRemoteTunnel)
        {
            sb.AppendLine();
            sb.AppendLine("# Remote Host Encrypted API Tunnel (Remote CLI -> 127.0.0.1 -> SecureChannel -> Local -> Upstream)");
            sb.AppendLine("# Remote process receives ONLY a short-lived grant token; real API key never leaves this computer.");
            sb.AppendLine("BASE_URL=\"http://127.0.0.1:<ephemeral>/t/<grantToken>\"");
            sb.AppendLine("TOKEN=\"oct-tunnel-<grantToken>\"");
        }

        return sb.ToString().TrimEnd();
    }

    private const string CodexCatalogBaseInstructions =
        "You are Codex, a coding agent running in the Codex CLI. Work in the user's workspace, use the available tools to read, edit and run code, and report results concisely.";

    private void WriteCodexCatalog(string catalogPath, IReadOnlyList<ManagedModelSpec> effectiveModels)
    {
        var modelsArr = new JsonArray();
        var priority = 1;
        foreach (var m in effectiveModels)
        {
            var levels = new JsonArray();
            var efforts = ModelEffortInference.ResolveEffectiveEfforts(m.Id, m.SupportedEfforts, ProviderProtocol.OpenAIResponses);
            var contextWindow = ModelEffortInference.ResolveEffectiveContextWindow(m.Id, m.ContextWindow, ProviderProtocol.OpenAIResponses);
            foreach (var ef in efforts)
            {
                levels.Add((JsonNode)new JsonObject { ["effort"] = ef, ["description"] = ef });
            }

            modelsArr.Add((JsonNode)new JsonObject
            {
                ["slug"] = m.Id,
                ["display_name"] = m.EffectiveLabel,
                ["visibility"] = "list",
                ["priority"] = priority++,
                ["default_reasoning_level"] = ModelEffortInference.InferDefaultEffort(m.Id, efforts),
                ["supported_reasoning_levels"] = levels,
                // Always emit context_window so Codex populates model_context_window and codex-acp emits live usage_update events.
                ["context_window"] = contextWindow,
                ["effective_context_window_percent"] = 95,
                // Codex >= 0.1xx deserializes ModelInfo strictly: these fields have no serde default, and a missing
                // one fails startup with "failed to parse model_catalog_json ... missing field `shell_type`".
                // Older Codex builds ignore unknown fields, so writing them is safe for every version.
                ["shell_type"] = "shell_command",
                ["supported_in_api"] = true,
                ["support_verbosity"] = false,
                ["truncation_policy"] = new JsonObject { ["mode"] = "bytes", ["limit"] = 10000 },
                ["experimental_supported_tools"] = new JsonArray(),
                // Must be non-empty: Codex rejects a model with neither base_instructions nor model_messages.
                ["base_instructions"] = CodexCatalogBaseInstructions,
            });
        }

        var root = new JsonObject { ["models"] = modelsArr };
        File.WriteAllText(catalogPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), Utf8NoBom);
    }

    private void WriteCodexConfig(string configPath, ModelProviderRecord provider, string? selectedModelId, string baseUrl, string? catalogPath)
    {
        // Current Codex CLI removed `wire_api = "chat"` and rejects the entire config.toml with
        // "Invalid configuration; using defaults.", silently falling back to the built-in OpenAI provider
        // (which forces interactive OpenAI/ChatGPT login in codex-acp). Always emit `wire_api = "responses"`.
        const string wireApi = "responses";
        var sb = new StringBuilder();
        sb.AppendLine("# Managed by Octopus (provider overlay — native ~/.codex/config.toml is untouched)");
        sb.AppendLine("cli_auth_credentials_store = \"file\"");
        sb.AppendLine("model_provider = \"octopus\"");
        if (!string.IsNullOrWhiteSpace(catalogPath))
        {
            sb.AppendLine($"model_catalog_json = \"{EscapeToml(catalogPath)}\"");
        }
        var defaultModel = ResolveCodexDefaultModel(provider, selectedModelId);
        if (!string.IsNullOrWhiteSpace(defaultModel))
        {
            sb.AppendLine($"model = \"{EscapeToml(defaultModel)}\"");
        }
        var nativeConfig = Path.Combine(_home, ".codex", "config.toml");
        var webSearchMode = ResolveCodexWebSearchMode(nativeConfig, baseUrl);
        if (!string.IsNullOrWhiteSpace(webSearchMode))
        {
            sb.AppendLine($"web_search = \"{EscapeToml(webSearchMode)}\"");
        }
        sb.AppendLine();
        sb.AppendLine("[model_providers.octopus]");
        sb.AppendLine($"name = \"{EscapeToml(provider.Name)}\"");
        sb.AppendLine($"base_url = \"{EscapeToml(baseUrl)}\"");
        sb.AppendLine($"env_key = \"{ProviderKeyEnvName}\"");
        sb.AppendLine($"wire_api = \"{wireApi}\"");
        sb.AppendLine("requires_openai_auth = false");
        if (provider.Headers.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("[model_providers.octopus.http_headers]");
            foreach (var (k, v) in provider.Headers)
            {
                if (!string.IsNullOrWhiteSpace(k))
                {
                    sb.AppendLine($"\"{EscapeToml(k)}\" = \"{EscapeToml(v)}\"");
                }
            }
        }

        // Preserve non-credential sections ([mcp_servers.*], [projects.*]) from the user's native ~/.codex/config.toml.
        var preserved = ExtractCodexSafeSections(nativeConfig);
        if (!string.IsNullOrWhiteSpace(preserved))
        {
            sb.AppendLine();
            sb.Append(preserved);
        }

        File.WriteAllText(configPath, sb.ToString(), Utf8NoBom);
    }

    private static string? ResolveCodexWebSearchMode(string nativeConfigPath, string baseUrl)
    {
        // Honor an explicit web_search setting in the user's native ~/.codex/config.toml first.
        var explicitMode = TryReadNativeCodexWebSearchMode(nativeConfigPath);
        if (explicitMode is not null)
        {
            return explicitMode;
        }

        // Most third-party OpenAI-compatible relays reject Codex's built-in Responses `web_search` tool
        // (or fail with missing search pricing), so default it to "disabled" unless talking directly to
        // official OpenAI endpoints (#336).
        return IsOfficialOpenAiEndpoint(baseUrl) ? null : "disabled";
    }

    private static string? TryReadNativeCodexWebSearchMode(string nativeConfigPath)
    {
        if (!File.Exists(nativeConfigPath)) return null;
        try
        {
            var values = MiniToml.Parse(File.ReadAllText(nativeConfigPath));
            if (values.TryGetValue("web_search", out var topLevel)
                && TryNormalizeCodexWebSearchValue(topLevel, out var mode))
            {
                return mode;
            }
            if (values.TryGetValue("features.web_search", out var featureMode)
                && TryNormalizeCodexWebSearchValue(featureMode, out mode))
            {
                return mode;
            }
            if (values.TryGetValue("features.web_search_request", out var legacyFlag)
                && TryNormalizeCodexWebSearchValue(legacyFlag, out mode))
            {
                return mode;
            }
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool TryNormalizeCodexWebSearchValue(object? raw, out string mode)
    {
        if (raw is string str)
        {
            var normalized = str.Trim().ToLowerInvariant();
            if (normalized is "disabled" or "cached" or "live")
            {
                mode = normalized;
                return true;
            }
        }
        else if (raw is MiniToml.Raw scalar)
        {
            if (string.Equals(scalar.Text, "false", StringComparison.OrdinalIgnoreCase))
            {
                mode = "disabled";
                return true;
            }
            if (string.Equals(scalar.Text, "true", StringComparison.OrdinalIgnoreCase))
            {
                mode = "live";
                return true;
            }
        }

        mode = "";
        return false;
    }

    private static bool IsOfficialOpenAiEndpoint(string baseUrl)
    {
        if (!Uri.TryCreate(baseUrl?.Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }
        return string.Equals(uri.Host, "api.openai.com", StringComparison.OrdinalIgnoreCase)
            || string.Equals(uri.Host, "chatgpt.com", StringComparison.OrdinalIgnoreCase);
    }

    private static string? ResolveCodexDefaultModel(ModelProviderRecord provider, string? selectedModelId)
    {
        if (!string.IsNullOrWhiteSpace(selectedModelId))
        {
            return selectedModelId.Trim();
        }

        var enabled = provider.Models.Where(m => m.Enabled && !string.IsNullOrWhiteSpace(m.Id)).ToList();
        if (enabled.Count == 0)
        {
            return null;
        }

        if (CoWorkProviderIds.IsCoWorkProvider(provider.Id))
        {
            var nativeOpenAi = enabled.FirstOrDefault(m => IsNativeOpenAiModel(m.Id));
            if (nativeOpenAi is not null)
            {
                return nativeOpenAi.Id;
            }
        }

        return enabled[0].Id;
    }

    private static bool IsNativeOpenAiModel(string id) =>
        id.StartsWith("gpt", StringComparison.OrdinalIgnoreCase)
        || id.StartsWith("o1", StringComparison.OrdinalIgnoreCase)
        || id.StartsWith("o3", StringComparison.OrdinalIgnoreCase)
        || id.StartsWith("o4", StringComparison.OrdinalIgnoreCase)
        || id.Contains("codex", StringComparison.OrdinalIgnoreCase);

    private static string ExtractCodexSafeSections(string nativeConfigPath)
    {
        if (!File.Exists(nativeConfigPath)) return "";
        try
        {
            var sb = new StringBuilder();
            var keep = false;
            foreach (var rawLine in File.ReadLines(nativeConfigPath))
            {
                var header = StripTomlComment(rawLine).Trim();
                if (header.StartsWith('[') && header.EndsWith(']'))
                {
                    keep = header.StartsWith("[mcp_servers", StringComparison.Ordinal)
                        || header.StartsWith("[projects", StringComparison.Ordinal);
                }
                if (keep)
                {
                    sb.AppendLine(rawLine);
                }
            }
            return sb.ToString();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    private void SyncClaudeNonSecretFiles(string targetDir)
    {
        var nativeDir = Path.Combine(_home, ".claude");
        if (!Directory.Exists(nativeDir)) return;

        // Copy lightweight non-secret user guidance / skills / commands if absent; never touch credentials or oauthAccount.
        try
        {
            var claudeMd = Path.Combine(nativeDir, "CLAUDE.md");
            var destClaudeMd = Path.Combine(targetDir, "CLAUDE.md");
            if (File.Exists(claudeMd) && !File.Exists(destClaudeMd))
            {
                File.Copy(claudeMd, destClaudeMd, overwrite: false);
            }

            foreach (var subDirName in new[] { "skills", "commands" })
            {
                var src = Path.Combine(nativeDir, subDirName);
                var dst = Path.Combine(targetDir, subDirName);
                if (Directory.Exists(src) && !Directory.Exists(dst) && !File.Exists(dst))
                {
                    try
                    {
                        Directory.CreateSymbolicLink(dst, src);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
                    {
                        // Symbolic links may require elevated permissions on Windows; safe to skip.
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void EnsurePrivateDirectory(string path)
    {
        Directory.CreateDirectory(path);
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
            }
        }
    }

    private static void EnsurePrivateFile(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
            }
        }
    }

    private static string EscapeYamlDoubleQuoted(string value) =>
        value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("\r", "\\r", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal);

    private static string? NormalizeBuiltInSlotAlias(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId)) return null;
        var trimmed = modelId.Trim();
        var baseAlias = trimmed.IndexOf('[') is var idx and > 0 ? trimmed[..idx] : trimmed;
        if (baseAlias.Equals("default", StringComparison.OrdinalIgnoreCase)) return "default";
        if (baseAlias.Equals("opus", StringComparison.OrdinalIgnoreCase)) return "opus";
        if (baseAlias.Equals("sonnet", StringComparison.OrdinalIgnoreCase)) return "sonnet";
        if (baseAlias.Equals("haiku", StringComparison.OrdinalIgnoreCase)) return "haiku";
        if (baseAlias.Equals("fable", StringComparison.OrdinalIgnoreCase)) return "fable";
        return null;
    }

    private static string? LookupProtocolMap(Dictionary<string, string>? map, string protocolKey)
    {
        if (map is null || map.Count == 0) return null;
        foreach (var (k, v) in map)
        {
            if (string.Equals(k, protocolKey, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(v))
            {
                return v;
            }
        }
        return null;
    }

    private static string StripTomlComment(string line)
    {
        var inDouble = false;
        var inSingle = false;
        var escaped = false;
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (inDouble)
            {
                if (escaped) { escaped = false; continue; }
                if (ch == '\\') { escaped = true; continue; }
                if (ch == '"') inDouble = false;
            }
            else if (inSingle)
            {
                if (ch == '\'') inSingle = false;
            }
            else
            {
                if (ch == '"') inDouble = true;
                else if (ch == '\'') inSingle = true;
                else if (ch == '#') return line[..i];
            }
        }
        return line;
    }

    private static string EscapeToml(string value) =>
        value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("\r", "\\r", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal);

    private static string SanitizeKey(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            sb.Append(char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_');
        }
        return sb.Length == 0 ? "default" : sb.ToString();
    }
}
