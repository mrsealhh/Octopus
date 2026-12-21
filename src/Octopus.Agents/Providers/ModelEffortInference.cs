using System.Text.Json;
using System.Text.RegularExpressions;
using Octopus.Core.Agents;

namespace Octopus.Agents.Providers;

/// <summary>
/// Extracts and infers reasoning/thinking effort levels (<see cref="ManagedModelSpec.SupportedEfforts"/>) and
/// context-window metadata for managed provider models across all import paths (<c>/models</c> fetch, deep-link
/// import, CoWork sync, manual add) and runtime materializers/launchers when legacy records leave
/// <c>SupportedEfforts</c> unset. Pure <see cref="JsonElement"/> + source-generated <see cref="Regex"/> — NativeAOT safe.
/// </summary>
public static partial class ModelEffortInference
{
    /// <summary>Canonical effort levels editable per model in Settings → Model Providers.</summary>
    public static IReadOnlyList<string> StandardLevels { get; } = ["low", "medium", "high", "xhigh", "max", "ultra", "persistent"];

    private static readonly string[] LegacyMaxCeiling = ["low", "medium", "high", "xhigh", "max"];
    private static readonly string[] LegacyUltraCeiling = ["low", "medium", "high", "xhigh", "max", "ultra"];

    private static readonly Dictionary<string, int> EffortRank = new(StringComparer.OrdinalIgnoreCase)
    {
        ["off"] = 0,
        ["none"] = 1,
        ["minimal"] = 2,
        ["low"] = 3,
        ["medium"] = 4,
        ["high"] = 5,
        ["xhigh"] = 6,
        ["max"] = 7,
        ["ultra"] = 8,
        ["persistent"] = 9,
        ["auto"] = 10,
    };

    private static readonly Lazy<Dictionary<string, IReadOnlyList<string>>> PresetEffortsById = new(() =>
    {
        Dictionary<string, IReadOnlyList<string>> map = [with(StringComparer.OrdinalIgnoreCase)];
        foreach (var preset in ProviderPresets.All)
        {
            foreach (var model in preset.DefaultModels)
            {
                if (string.IsNullOrWhiteSpace(model.Id) || model.SupportedEfforts is not { Count: > 0 })
                {
                    continue;
                }
                var normalized = NormalizeEfforts(model.SupportedEfforts);
                if (normalized.Count == 0) continue;

                map.TryAdd(model.Id.Trim(), normalized);
                var stripped = StripVendorPrefix(model.Id);
                if (stripped.Length > 0)
                {
                    map.TryAdd(stripped, normalized);
                }
            }
        }
        return map;
    });

    /// <summary>
    /// Resolves effective supported effort levels for a managed model: preserves explicit user/gateway
    /// <paramref name="configuredEfforts"/> when non-empty, otherwise falls back to model-aware inference.
    /// </summary>
    public static List<string> ResolveEffectiveEfforts(
        string? modelId,
        IReadOnlyList<string>? configuredEfforts,
        ProviderProtocol? protocol = null)
    {
        var explicitNormalized = NormalizeEfforts(configuredEfforts);
        if (explicitNormalized.Count > 0)
        {
            return explicitNormalized;
        }
        return InferEfforts(modelId, protocol);
    }

    /// <summary>
    /// Extracts explicit effort levels from a gateway <c>/models</c> JSON item when declared, otherwise infers
    /// reasonable effort levels from metadata capability hints and the model ID.
    /// </summary>
    public static List<string> InferEfforts(
        string? modelId,
        ProviderProtocol? protocol = null,
        JsonElement? metadata = null)
    {
        if (metadata is { ValueKind: JsonValueKind.Object } obj)
        {
            var extracted = TryExtractEfforts(obj);
            if (extracted.Count > 0)
            {
                return extracted;
            }
        }

        var inferred = InferEffortsFromId(modelId, protocol);

        if (metadata is { ValueKind: JsonValueKind.Object } metaObj)
        {
            var reasoningCap = DetectMetadataReasoningCapability(metaObj);
            if (reasoningCap == false)
            {
                // Upstream metadata explicitly declares non-reasoning / thinking=false: cap to lightweight tiers.
                var capped = inferred.Where(e => e is "low" or "medium").ToList();
                return capped.Count > 0 ? capped : ["low", "medium"];
            }
            if (reasoningCap == true && !inferred.Contains("high", StringComparer.OrdinalIgnoreCase))
            {
                return ["low", "medium", "high"];
            }
        }

        return inferred;
    }

    /// <summary>
    /// Picks a sensible default reasoning effort from <paramref name="efforts"/> (used by Codex
    /// <c>default_reasoning_level</c>): prefers <c>medium</c> (matching Codex CLI defaults), then <c>high</c>,
    /// then the first available level.
    /// </summary>
    public static string InferDefaultEffort(string? modelId, IReadOnlyList<string> efforts)
    {
        if (efforts.Count == 0)
        {
            return "medium";
        }
        if (efforts.Contains("medium", StringComparer.OrdinalIgnoreCase))
        {
            return "medium";
        }
        if (efforts.Contains("high", StringComparer.OrdinalIgnoreCase))
        {
            return "high";
        }
        return efforts[0];
    }

    /// <summary>
    /// Extracts explicit reasoning/thinking effort lists from Codex/Magpie (<c>supported_reasoning_levels</c>,
    /// <c>supportedReasoningEfforts</c>), MiniMax (<c>thinking.effortOptions</c>), or custom gateway fields
    /// (<c>efforts</c>, <c>supported_efforts</c>, <c>supportedEfforts</c>, <c>reasoning_efforts</c>).
    /// </summary>
    public static List<string> TryExtractEfforts(JsonElement obj)
    {
        if (obj.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        // 1. Codex / Magpie / app-server structured arrays: [{ "effort": "high" }] or [{ "reasoningEffort": "high" }]
        foreach (var prop in new[] { "supported_reasoning_levels", "supportedReasoningLevels", "supported_reasoning_efforts", "supportedReasoningEfforts" })
        {
            if (TryGetPropertyIgnoreCase(obj, prop, out var el))
            {
                var parsed = ParseEffortCollection(el);
                if (parsed.Count > 0) return parsed;
            }
        }

        // 2. Direct string array / CSV fields
        foreach (var prop in new[] { "supported_efforts", "supportedEfforts", "efforts", "reasoning_efforts", "reasoningEfforts", "thinking_efforts", "thinkingEfforts", "effortOptions", "effort_options" })
        {
            if (TryGetPropertyIgnoreCase(obj, prop, out var el))
            {
                var parsed = ParseEffortCollection(el);
                if (parsed.Count > 0) return parsed;
            }
        }

        // 3. Nested thinking / reasoning objects
        foreach (var nestedKey in new[] { "thinking", "reasoning" })
        {
            if (TryGetPropertyIgnoreCase(obj, nestedKey, out var nested) && nested.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in new[] { "effortOptions", "effort_options", "efforts", "supported_efforts", "supportedEfforts", "levels" })
                {
                    if (TryGetPropertyIgnoreCase(nested, prop, out var el))
                    {
                        var parsed = ParseEffortCollection(el);
                        if (parsed.Count > 0) return parsed;
                    }
                }
            }
        }

        return [];
    }

    /// <summary>Extracts context window size from standard OpenAI, OpenRouter, Anthropic, Gemini, or custom gateway metadata.</summary>
    public static int? TryExtractContextWindow(JsonElement obj)
    {
        if (obj.ValueKind != JsonValueKind.Object) return null;

        foreach (var prop in new[] { "context_window", "contextWindow", "context_length", "contextLength", "inputTokenLimit", "max_input_tokens", "maxInputTokens" })
        {
            if (TryGetPropertyIgnoreCase(obj, prop, out var el) && TryReadPositiveInt(el, out var val))
            {
                return val;
            }
        }

        if (TryGetPropertyIgnoreCase(obj, "limit", out var limitEl) && limitEl.ValueKind == JsonValueKind.Object
            && TryGetPropertyIgnoreCase(limitEl, "context", out var ctxEl) && TryReadPositiveInt(ctxEl, out var limitCtx))
        {
            return limitCtx;
        }

        return null;
    }

    /// <summary>
    /// Resolves an effective context window size for a managed model, preferring an explicitly configured value
    /// and falling back to known model-family defaults (matching Codex CLI's built-in catalog so <c>model_context_window</c>
    /// and live <c>usage_update</c> notifications stay active).
    /// </summary>
    public static int ResolveEffectiveContextWindow(
        string? modelId,
        int? configuredContextWindow,
        ProviderProtocol? protocol = null,
        int fallback = 200_000) =>
        configuredContextWindow is > 0
            ? configuredContextWindow.Value
            : InferContextWindow(modelId, protocol) ?? fallback;

    /// <summary>Infers a known model family's default context window when upstream metadata omits it.</summary>
    public static int? InferContextWindow(string? modelId, ProviderProtocol? protocol = null)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return null;
        }

        var clean = StripTagAndDateSuffix(StripVendorPrefix(modelId).ToLowerInvariant());

        // OpenAI GPT-5/6 & Codex family (aligned with Codex CLI built-in models.json)
        if (clean is "gpt-6.2-sol" or "gpt-6.1-sol" or "gpt-6.1-terra")
        {
            return 500_000;
        }
        if (clean == "gpt-reserve" || clean.StartsWith("codex-auto-review", StringComparison.Ordinal))
        {
            return 272_000;
        }
        var gptMatch = GptVersionRegex().Match(clean);
        if (gptMatch.Success && int.TryParse(gptMatch.Groups[1].Value, out var gptMajor))
        {
            if (gptMajor >= 5) return 272_000;
            if (clean.StartsWith("gpt-4.1", StringComparison.Ordinal)) return 1_047_576;
            if (clean.StartsWith("gpt-4o", StringComparison.Ordinal) || clean.StartsWith("gpt-4-", StringComparison.Ordinal)) return 128_000;
        }
        if (OpenAiOSeriesRegex().IsMatch(clean))
        {
            return 200_000;
        }

        // Anthropic Claude family
        if (clean.Contains("claude", StringComparison.Ordinal) || clean is "fable" or "opus" or "sonnet" or "haiku")
        {
            return 200_000;
        }

        // Google Gemini family
        if (clean.Contains("gemini", StringComparison.Ordinal))
        {
            return 1_048_576;
        }

        // Other major families
        if (clean.Contains("grok-4", StringComparison.Ordinal) || clean.Contains("kimi", StringComparison.Ordinal))
        {
            return 256_000;
        }
        if (clean.Contains("qwen", StringComparison.Ordinal))
        {
            return 262_144;
        }
        if (clean.Contains("deepseek", StringComparison.Ordinal)
            || clean.Contains("glm", StringComparison.Ordinal)
            || clean.Contains("minimax", StringComparison.Ordinal))
        {
            return 128_000;
        }

        return null;
    }

    /// <summary>Normalizes effort tokens (lowercasing, mapping common aliases, deduplicating, canonical ordering).</summary>
    public static List<string> NormalizeEfforts(IEnumerable<string>? raw)
    {
        if (raw is null) return [];
        var list = new List<string>();
        HashSet<string> seen = [with(StringComparer.OrdinalIgnoreCase)];
        foreach (var entry in raw)
        {
            var token = NormalizeEffortToken(entry);
            if (token is not null && seen.Add(token))
            {
                list.Add(token);
            }
        }
        if (list.Count <= 1) return list;

        return list
            .Select((value, index) => (Value: value, Rank: EffortRank.TryGetValue(value, out var r) ? r : 100 + index))
            .OrderBy(x => x.Rank)
            .Select(x => x.Value)
            .ToList();
    }

    /// <summary>Normalizes a single effort token; maps gateway aliases like <c>extra-high</c> to <c>xhigh</c>.</summary>
    public static string? NormalizeEffortToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim().ToLowerInvariant();
        return trimmed switch
        {
            "extra-high" or "extra_high" or "extrahigh" or "x-high" or "x_high" or "very_high" or "very-high" => "xhigh",
            "med" or "moderate" or "normal" => "medium",
            "min" => "minimal",
            "maximum" => "max",
            "persist" => "persistent",
            _ => trimmed,
        };
    }

    /// <summary>Backfills <see cref="ManagedModelSpec.SupportedEfforts"/> for any model in <paramref name="models"/> that has none.</summary>
    public static int FillMissingEfforts(IList<ManagedModelSpec> models, ProviderProtocol? protocol = null)
    {
        var updated = 0;
        foreach (var model in models)
        {
            if (string.IsNullOrWhiteSpace(model.Id)) continue;
            if (model.SupportedEfforts is { Count: > 0 }) continue;
            model.SupportedEfforts = InferEfforts(model.Id, protocol);
            updated++;
        }
        return updated;
    }

    /// <summary>
    /// Upgrades a persisted <see cref="ManagedModelSpec.SupportedEfforts"/> list when it matches a legacy
    /// inference ceiling (up to <c>max</c> or <c>ultra</c>) and the model now infers strictly higher effort tiers
    /// (such as <c>ultra</c> on GPT-5.6/6.x or <c>persistent</c> on GPT-6.3+). Deliberate user restrictions
    /// (e.g. <c>low/medium</c>) and unset (<c>null</c>) lists are left untouched.
    /// </summary>
    public static bool TryUpgradeLegacyEfforts(
        string? modelId,
        IReadOnlyList<string>? configuredEfforts,
        ProviderProtocol? protocol,
        out List<string> upgraded)
    {
        upgraded = [];
        if (string.IsNullOrWhiteSpace(modelId) || configuredEfforts is not { Count: > 0 })
        {
            return false;
        }

        var normalized = NormalizeEfforts(configuredEfforts);
        var isLegacyCeiling = normalized.SequenceEqual(LegacyMaxCeiling, StringComparer.OrdinalIgnoreCase)
            || normalized.SequenceEqual(LegacyUltraCeiling, StringComparer.OrdinalIgnoreCase);
        if (!isLegacyCeiling)
        {
            return false;
        }

        var inferred = InferEfforts(modelId, protocol);
        if (inferred.Count <= normalized.Count)
        {
            return false;
        }

        var inferredSet = new HashSet<string>(inferred, StringComparer.OrdinalIgnoreCase);
        if (!normalized.All(inferredSet.Contains))
        {
            return false;
        }

        upgraded = inferred;
        return true;
    }

    /// <summary>
    /// Migrates persisted provider model effort lists in <paramref name="document"/> from legacy ceilings to the
    /// newly inferred effort tiers (e.g. adding <c>ultra</c> and <c>persistent</c> for existing GPT-5.6+/6.x configs).
    /// </summary>
    public static int MigrateLegacyModelEfforts(ProvidersDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var migrated = 0;
        foreach (var provider in document.Providers)
        {
            if (provider?.Models is not { Count: > 0 }) continue;
            foreach (var model in provider.Models)
            {
                if (model is null || string.IsNullOrWhiteSpace(model.Id)) continue;
                if (TryUpgradeLegacyEfforts(model.Id, model.SupportedEfforts, provider.Protocol, out var upgraded))
                {
                    model.SupportedEfforts = upgraded;
                    migrated++;
                }
            }
        }
        return migrated;
    }

    private static List<string> InferEffortsFromId(string? modelId, ProviderProtocol? protocol)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return ["low", "medium", "high"];
        }

        var trimmed = modelId.Trim();
        var stripped = StripVendorPrefix(trimmed);
        var presets = PresetEffortsById.Value;

        // Normalize for pattern matching (strip trailing :free/:beta/@date and date stamps like -20250929).
        var lower = stripped.ToLowerInvariant();
        var hasThinkingTag = lower.Contains(":thinking", StringComparison.Ordinal)
            || lower.Contains("-thinking", StringComparison.Ordinal)
            || lower.Contains("_thinking", StringComparison.Ordinal);
        var clean = StripTagAndDateSuffix(lower);

        // 1. Anthropic Claude family
        if (clean == "fable" || clean.Contains("claude-fable", StringComparison.Ordinal))
        {
            return ["low", "medium", "high", "xhigh", "max"];
        }
        if (clean == "opus" || clean.Contains("claude-opus", StringComparison.Ordinal) || clean.Contains("claude-4-opus", StringComparison.Ordinal))
        {
            if (clean == "opus" || IsClaudeVersionAtLeast46(clean))
            {
                return ["low", "medium", "high", "xhigh", "max"];
            }
            return ["low", "medium", "high"];
        }
        if (clean == "sonnet" || clean.Contains("claude-sonnet", StringComparison.Ordinal) || clean.Contains("claude-4-sonnet", StringComparison.Ordinal))
        {
            if (clean == "sonnet" || IsClaudeVersionAtLeast46(clean))
            {
                return ["low", "medium", "high", "xhigh"];
            }
            return ["low", "medium", "high"];
        }
        if (clean == "haiku" || clean.Contains("claude-haiku", StringComparison.Ordinal))
        {
            return ["low", "medium", "high"];
        }
        if (clean.Contains("claude", StringComparison.Ordinal))
        {
            return ["low", "medium", "high"];
        }

        // 2. OpenAI GPT / o-series / Codex family
        if (IsOpenAiMiniOrNano(clean))
        {
            return ["low", "medium", "high"];
        }
        if (IsLegacyNonReasoningGpt(clean))
        {
            return ["low", "medium"];
        }
        if (IsGptPersistentTier(clean))
        {
            return ["low", "medium", "high", "xhigh", "max", "ultra", "persistent"];
        }
        if (IsGptUltraTier(clean))
        {
            return ["low", "medium", "high", "xhigh", "max", "ultra"];
        }
        if (IsGptMaxTier(clean))
        {
            return ["low", "medium", "high", "xhigh", "max"];
        }
        if (IsGptXHighTier(clean))
        {
            return ["low", "medium", "high", "xhigh"];
        }
        if (OpenAiOSeriesRegex().IsMatch(clean))
        {
            return ["low", "medium", "high"];
        }

        // 3. Google Gemini family
        if (clean.Contains("gemini", StringComparison.Ordinal))
        {
            if (clean.Contains("gemini-4", StringComparison.Ordinal))
            {
                return ["low", "medium", "high", "xhigh"];
            }
            if (clean.Contains("gemini-3", StringComparison.Ordinal) || clean.Contains("gemini-2.5", StringComparison.Ordinal) || clean.Contains("gemini-2-5", StringComparison.Ordinal))
            {
                return ["low", "medium", "high"];
            }
            if (clean.Contains("gemini-2.0", StringComparison.Ordinal) || clean.Contains("gemini-1.5", StringComparison.Ordinal) || clean.Contains("lite", StringComparison.Ordinal))
            {
                return ["low", "medium"];
            }
            return ["low", "medium", "high"];
        }

        // 4. DeepSeek family
        if (clean.Contains("deepseek", StringComparison.Ordinal))
        {
            if (hasThinkingTag
                || clean.Contains("reasoner", StringComparison.Ordinal)
                || DeepSeekRSeriesRegex().IsMatch(clean)
                || clean.Contains("v3.2", StringComparison.Ordinal)
                || clean.Contains("v3-2", StringComparison.Ordinal)
                || clean.Contains("v4", StringComparison.Ordinal))
            {
                return ["low", "medium", "high"];
            }
            return ["low", "medium"];
        }

        // 5. MiniMax family
        if (clean.Contains("minimax", StringComparison.Ordinal))
        {
            if (clean.Contains("lightning", StringComparison.Ordinal) || clean.Contains("fast", StringComparison.Ordinal))
            {
                return ["low"];
            }
            return ["low", "medium", "high"];
        }

        // 6. Zhipu GLM family
        if (clean.Contains("glm", StringComparison.Ordinal))
        {
            if (clean.Contains("air", StringComparison.Ordinal))
            {
                return ["low"];
            }
            if (clean.Contains("flash", StringComparison.Ordinal))
            {
                return ["low", "medium"];
            }
            return ["low", "medium", "high"];
        }

        // 7. Moonshot Kimi family
        if (clean.Contains("kimi", StringComparison.Ordinal) || clean.Contains("moonshot", StringComparison.Ordinal))
        {
            if (!hasThinkingTag && (clean.Contains("turbo", StringComparison.Ordinal) || clean.Contains("instruct", StringComparison.Ordinal)))
            {
                return ["low", "medium"];
            }
            return ["low", "medium", "high"];
        }

        // 8. Qwen / QwQ family
        if (clean.Contains("qwq", StringComparison.Ordinal) || clean.Contains("qwen", StringComparison.Ordinal))
        {
            if (!hasThinkingTag && (clean.Contains("turbo", StringComparison.Ordinal) || clean.Contains("flash", StringComparison.Ordinal)))
            {
                return ["low", "medium"];
            }
            return ["low", "medium", "high"];
        }

        // 9. Preset fallback for other known catalog models (e.g. doubao, local-model)
        if (presets.TryGetValue(trimmed, out var exactPreset))
        {
            return [.. exactPreset];
        }
        if (stripped.Length > 0 && presets.TryGetValue(stripped, out var strippedPreset))
        {
            return [.. strippedPreset];
        }

        // 10. Explicit thinking/reasoning tag overrides generic fast/chat suffix checks
        if (hasThinkingTag
            || clean.Contains("reasoner", StringComparison.Ordinal)
            || clean.Contains("codex", StringComparison.Ordinal))
        {
            return ["low", "medium", "high"];
        }

        // 11. Generic lightweight / fast model suffixes
        if (LightweightModelRegex().IsMatch(clean))
        {
            return ["low", "medium"];
        }

        return ["low", "medium", "high"];
    }

    private static bool? DetectMetadataReasoningCapability(JsonElement obj)
    {
        // Gemini API: { "thinking": true | false }
        if (TryGetPropertyIgnoreCase(obj, "thinking", out var thinkEl))
        {
            if (thinkEl.ValueKind == JsonValueKind.True) return true;
            if (thinkEl.ValueKind == JsonValueKind.False) return false;
        }

        // Generic boolean: { "reasoning": true | false }
        if (TryGetPropertyIgnoreCase(obj, "reasoning", out var reasonEl))
        {
            if (reasonEl.ValueKind == JsonValueKind.True) return true;
            if (reasonEl.ValueKind == JsonValueKind.False) return false;
        }

        // Capabilities object: { "capabilities": { "reasoning": true|false, "thinking": true|false } }
        if (TryGetPropertyIgnoreCase(obj, "capabilities", out var caps) && caps.ValueKind == JsonValueKind.Object)
        {
            if (TryGetPropertyIgnoreCase(caps, "reasoning", out var capReason))
            {
                if (capReason.ValueKind == JsonValueKind.True) return true;
                if (capReason.ValueKind == JsonValueKind.False) return false;
            }
            if (TryGetPropertyIgnoreCase(caps, "thinking", out var capThink))
            {
                if (capThink.ValueKind == JsonValueKind.True) return true;
                if (capThink.ValueKind == JsonValueKind.False) return false;
            }
        }

        // OpenRouter: { "supported_parameters": ["temperature", "reasoning", ...] }
        if (TryGetPropertyIgnoreCase(obj, "supported_parameters", out var paramsEl)
            && paramsEl.ValueKind == JsonValueKind.Array
            && paramsEl.GetArrayLength() > 0)
        {
            foreach (var p in paramsEl.EnumerateArray())
            {
                if (p.ValueKind == JsonValueKind.String
                    && p.GetString() is { } s
                    && (s.Equals("reasoning", StringComparison.OrdinalIgnoreCase)
                        || s.Equals("include_reasoning", StringComparison.OrdinalIgnoreCase)
                        || s.Equals("reasoning_effort", StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }
            return false;
        }

        return null;
    }

    private static List<string> ParseEffortCollection(JsonElement el)
    {
        var raw = new List<string>();
        if (el.ValueKind == JsonValueKind.String)
        {
            var text = el.GetString();
            if (!string.IsNullOrWhiteSpace(text))
            {
                foreach (var part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    raw.Add(part);
                }
            }
        }
        else if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in el.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } s)
                {
                    raw.Add(s);
                }
                else if (item.ValueKind == JsonValueKind.Object)
                {
                    foreach (var key in new[] { "effort", "reasoningEffort", "reasoning_effort", "id", "value", "level" })
                    {
                        if (TryGetPropertyIgnoreCase(item, key, out var valEl)
                            && valEl.ValueKind == JsonValueKind.String
                            && valEl.GetString() is { Length: > 0 } val)
                        {
                            raw.Add(val);
                            break;
                        }
                    }
                }
            }
        }
        return NormalizeEfforts(raw);
    }

    private static string StripVendorPrefix(string id)
    {
        var trimmed = id.Trim();
        var slash = trimmed.LastIndexOf('/');
        return slash >= 0 && slash + 1 < trimmed.Length ? trimmed[(slash + 1)..] : trimmed;
    }

    private static string StripTagAndDateSuffix(string lowerId)
    {
        var colon = lowerId.IndexOf(':');
        var core = colon > 0 ? lowerId[..colon] : lowerId;
        var at = core.IndexOf('@');
        if (at > 0) core = core[..at];
        return DateSuffixRegex().Replace(core, "");
    }

    private static bool IsClaudeVersionAtLeast46(string clean)
    {
        var m = ClaudeVersionRegex().Match(clean);
        if (!m.Success) return false;
        if (!int.TryParse(m.Groups[1].Value, out var major)) return false;
        var minor = m.Groups[2].Success && int.TryParse(m.Groups[2].Value, out var parsedMinor) ? parsedMinor : 0;
        return major > 4 || (major == 4 && minor >= 6);
    }

    private static bool IsOpenAiMiniOrNano(string clean) =>
        (clean.StartsWith("gpt-", StringComparison.Ordinal)
            || clean.StartsWith("o1", StringComparison.Ordinal)
            || clean.StartsWith("o3", StringComparison.Ordinal)
            || clean.StartsWith("o4", StringComparison.Ordinal)
            || clean.Contains("codex", StringComparison.Ordinal))
        && (clean.Contains("-mini", StringComparison.Ordinal)
            || clean.Contains("-nano", StringComparison.Ordinal)
            || clean.Contains("-spark", StringComparison.Ordinal));

    private static bool IsLegacyNonReasoningGpt(string clean) =>
        clean.StartsWith("gpt-4o", StringComparison.Ordinal)
        || clean.StartsWith("chatgpt-4o", StringComparison.Ordinal)
        || clean.StartsWith("gpt-4.1", StringComparison.Ordinal)
        || clean.StartsWith("gpt-4-", StringComparison.Ordinal)
        || clean == "gpt-4"
        || clean.StartsWith("gpt-3.5", StringComparison.Ordinal);

    private static bool IsOpenAiLuna(string clean) =>
        clean.Contains("-luna", StringComparison.Ordinal);

    private static bool IsGptPersistentTier(string clean)
    {
        if (IsOpenAiLuna(clean))
        {
            return false;
        }
        var m = GptVersionRegex().Match(clean);
        if (!m.Success) return false;
        if (!int.TryParse(m.Groups[1].Value, out var major)) return false;
        var minor = m.Groups[2].Success && int.TryParse(m.Groups[2].Value, out var parsedMinor) ? parsedMinor : 0;
        return major > 6 || (major == 6 && minor >= 3);
    }

    private static bool IsGptUltraTier(string clean)
    {
        if (IsOpenAiLuna(clean))
        {
            return false;
        }
        var m = GptVersionRegex().Match(clean);
        if (!m.Success) return false;
        if (!int.TryParse(m.Groups[1].Value, out var major)) return false;
        var minor = m.Groups[2].Success && int.TryParse(m.Groups[2].Value, out var parsedMinor) ? parsedMinor : 0;
        return major >= 6 || (major == 5 && minor >= 6);
    }

    private static bool IsGptMaxTier(string clean)
    {
        if (clean == "gpt-reserve" || clean.StartsWith("codex-auto-review", StringComparison.Ordinal))
        {
            return true;
        }
        var m = GptVersionRegex().Match(clean);
        if (!m.Success) return false;
        if (!int.TryParse(m.Groups[1].Value, out var major)) return false;
        var minor = m.Groups[2].Success && int.TryParse(m.Groups[2].Value, out var parsedMinor) ? parsedMinor : 0;
        return major >= 6 || (major == 5 && minor >= 6);
    }

    private static bool IsGptXHighTier(string clean)
    {
        if (clean.Contains("codex", StringComparison.Ordinal))
        {
            return true;
        }
        var m = GptVersionRegex().Match(clean);
        if (!m.Success) return false;
        return int.TryParse(m.Groups[1].Value, out var major) && major >= 5;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value)) return true;
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static bool TryReadPositiveInt(JsonElement el, out int value)
    {
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out value) && value > 0)
        {
            return true;
        }
        if (el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), out value) && value > 0)
        {
            return true;
        }
        value = 0;
        return false;
    }

    [GeneratedRegex(@"[-_]\d{8}$")]
    private static partial Regex DateSuffixRegex();

    [GeneratedRegex(@"(?:^|[-_])(\d+)(?:[.\-_](\d+))?(?:$|[-_])")]
    private static partial Regex ClaudeVersionRegex();

    [GeneratedRegex(@"^gpt-(\d+)(?:[.\-](\d+))?")]
    private static partial Regex GptVersionRegex();

    [GeneratedRegex(@"^o[1-9](?:$|[-_.])")]
    private static partial Regex OpenAiOSeriesRegex();

    [GeneratedRegex(@"(?:^|[-_.])r[1-9](?:$|[-_.])")]
    private static partial Regex DeepSeekRSeriesRegex();

    [GeneratedRegex(@"(?:^|[-_.])(?:lightning|air|lite|turbo|fast|instant|chat)(?:$|[-_.])")]
    private static partial Regex LightweightModelRegex();
}
