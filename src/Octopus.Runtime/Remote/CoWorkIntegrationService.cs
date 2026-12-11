using System.Net.Http.Headers;
using System.Text.Json;
using Octopus.Agents.Providers;
using Octopus.Core.Agents;
using Octopus.Remote.Relay;

namespace Octopus.App.Remote;

/// <summary>
/// Read/refresh facade for the signed-in account's CoWork binding state, used by UI surfaces and tests.
/// </summary>
public interface ICoWorkIntegrationState
{
    event EventHandler? Changed;
    CoWorkIntegrationStatus? Status { get; }
    bool IsSignedIn { get; }
    string? AccountId { get; }
    bool IsBound { get; }
    string? GetBindPageUrl();
    Task<CoWorkIntegrationStatus?> RefreshStatusAsync(bool autoSyncProviders = false, CancellationToken cancellationToken = default);
}

/// <summary>
/// Wallet and direct-recharge operations backed by the signed-in account's 1:1 CoWork binding.
/// </summary>
public interface ICoWorkWalletService : ICoWorkIntegrationState
{
    IReadOnlyList<CoWorkTeamInfo> Teams { get; }
    CoWorkRechargeOptionsInfo? CachedRechargeOptions { get; }
    Task<(bool Succeeded, string? Error)> SelectTeamAsync(string teamId, CancellationToken cancellationToken = default);
    Task<CoWorkRechargeOptionsResult> GetRechargeOptionsAsync(CancellationToken cancellationToken = default);
    Task<CoWorkRechargeCheckoutResult> CreateRechargeCheckoutAsync(decimal amount, string? currency = null, CancellationToken cancellationToken = default);
    Task<CoWorkRechargeOrderResult> GetRechargeOrderAsync(string orderNo, CancellationToken cancellationToken = default);
}

/// <summary>
/// App-level coordinator for the Octopus account's 1:1 CoWork binding: tracks live wallet/team status via
/// Octopus Server, runs the in-process <see cref="CoWorkGatewayProxy"/> with automatic RFC 8693 delegated token
/// refresh, and syncs CoWork managed providers into <see cref="IModelProviderService"/> so any of the 61 coding
/// agents can immediately spend CoWork model quota.
/// </summary>
public sealed class CoWorkIntegrationService : ICoWorkProviderBridge, ICoWorkWalletService, IDisposable
{
    private readonly RelayAccess _relay;
    private readonly IModelProviderService _providers;
    private readonly CoWorkGatewayProxy _proxy;
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private (string? TeamId, CoWorkRechargeOptionsInfo Options)? _rechargeOptionsCache;
    private bool _disposed;

    public CoWorkIntegrationService(RelayAccess relay, IModelProviderService providers)
    {
        _relay = relay;
        _providers = providers;
        var version = RelayClientInfo.AppVersion ?? "1.0";
        _proxy = new CoWorkGatewayProxy(FetchUpstreamTokenAsync, userAgent: $"Octopus/{version}");
        _relay.Changed += OnRelayChanged;
    }

    public event EventHandler? Changed;

    public CoWorkIntegrationStatus? Status { get; private set; }

    public IReadOnlyList<CoWorkTeamInfo> Teams { get; private set; } = [];

    public CoWorkRechargeOptionsInfo? CachedRechargeOptions =>
        _rechargeOptionsCache is { } cache
        && string.Equals(cache.TeamId, Status?.SelectedTeamId, StringComparison.Ordinal)
            ? cache.Options
            : null;

    public bool IsSignedIn => _relay.Account is not null;

    public string? AccountId => _relay.Account?.Id;

    public bool IsBound => Status is { Bound: true };

    public bool IsActive => Status is { Bound: true, Status: "active" };

    public string? GetBindPageUrl()
    {
        if (!string.IsNullOrWhiteSpace(Status?.BindUrl))
        {
            return Status.BindUrl;
        }

        var baseUri = RelayAccountClient.ParseUrl(_relay.Url) ?? RelayAccountClient.ParseUrl(_relay.OfficialUrl);
        return baseUri is null ? null : new Uri(baseUri, "/account?view=settings").AbsoluteUri;
    }

    public async Task<CoWorkIntegrationStatus?> RefreshStatusAsync(bool autoSyncProviders = false, CancellationToken cancellationToken = default)
    {
        var endpoint = await _relay.GetAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        if (endpoint is null)
        {
            Status = null;
            Teams = [];
            _rechargeOptionsCache = null;
            _proxy.InvalidateCachedToken();
            Changed?.Invoke(this, EventArgs.Empty);
            return null;
        }

        var previousSelectedTeamId = Status?.SelectedTeamId;
        var statusTask = RelayCoWorkClient.GetStatusAsync(endpoint.Url, endpoint.Token, cancellationToken);
        var teamsTask = RelayCoWorkClient.GetTeamsAsync(endpoint.Url, endpoint.Token, cancellationToken);
        await Task.WhenAll(statusTask, teamsTask).ConfigureAwait(false);
        var status = statusTask.Result;
        Status = status;

        if (status is { Bound: true, Status: "active" })
        {
            Teams = teamsTask.Result?.Teams ?? [];
            if (!string.Equals(previousSelectedTeamId, status.SelectedTeamId, StringComparison.Ordinal))
            {
                _rechargeOptionsCache = null;
            }
            if (autoSyncProviders && !_providers.ListProviders().Any(p => CoWorkProviderIds.IsCoWorkProvider(p.Id)))
            {
                await SyncProvidersAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        else
        {
            Teams = [];
            _rechargeOptionsCache = null;
            _proxy.InvalidateCachedToken();
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return status;
    }

    public async Task<(bool Succeeded, string? Error)> SelectTeamAsync(string teamId, CancellationToken cancellationToken = default)
    {
        var endpoint = await _relay.GetAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        if (endpoint is null)
        {
            return (false, "not_signed_in");
        }

        var res = await RelayCoWorkClient.SelectTeamAsync(endpoint.Url, endpoint.Token, teamId, cancellationToken).ConfigureAwait(false);
        if (res.Succeeded)
        {
            _rechargeOptionsCache = null;
            _proxy.InvalidateCachedToken();
            await RefreshStatusAsync(autoSyncProviders: false, cancellationToken).ConfigureAwait(false);
        }

        return (res.Succeeded, res.Error);
    }

    public async Task<CoWorkRechargeOptionsResult> GetRechargeOptionsAsync(CancellationToken cancellationToken = default)
    {
        var endpoint = await _relay.GetAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        if (endpoint is null)
        {
            return new CoWorkRechargeOptionsResult(false, null, "not_signed_in");
        }

        var result = await RelayCoWorkClient.GetRechargeOptionsAsync(endpoint.Url, endpoint.Token, cancellationToken).ConfigureAwait(false);
        if (result.Succeeded && result.Options is not null)
        {
            _rechargeOptionsCache = (Status?.SelectedTeamId, result.Options);
        }
        return result;
    }

    public async Task<CoWorkRechargeCheckoutResult> CreateRechargeCheckoutAsync(
        decimal amount,
        string? currency = null,
        CancellationToken cancellationToken = default)
    {
        var endpoint = await _relay.GetAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        if (endpoint is null)
        {
            return new CoWorkRechargeCheckoutResult(false, null, "not_signed_in");
        }

        return await RelayCoWorkClient.CreateRechargeCheckoutAsync(endpoint.Url, endpoint.Token, amount, currency, cancellationToken).ConfigureAwait(false);
    }

    public async Task<CoWorkRechargeOrderResult> GetRechargeOrderAsync(string orderNo, CancellationToken cancellationToken = default)
    {
        var endpoint = await _relay.GetAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        if (endpoint is null)
        {
            return new CoWorkRechargeOrderResult(false, null, "not_signed_in");
        }

        return await RelayCoWorkClient.GetRechargeOrderAsync(endpoint.Url, endpoint.Token, orderNo, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> UnbindAsync(CancellationToken cancellationToken = default)
    {
        var endpoint = await _relay.GetAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        if (endpoint is null)
        {
            return false;
        }

        var ok = await RelayCoWorkClient.UnbindAsync(endpoint.Url, endpoint.Token, cancellationToken).ConfigureAwait(false);
        _proxy.InvalidateCachedToken();
        await RemoveManagedProvidersAsync(cancellationToken).ConfigureAwait(false);
        await RefreshStatusAsync(autoSyncProviders: false, cancellationToken).ConfigureAwait(false);
        return ok;
    }

    /// <summary>
    /// Ensures the local proxy is running, fetches live CoWork models, and registers/updates the CoWork managed
    /// providers (<c>cowork-anthropic</c>, <c>cowork-openai-responses</c>, <c>cowork-openai-chat</c>).
    /// </summary>
    public async Task<ProviderSyncResult> SyncProvidersAsync(CancellationToken cancellationToken = default)
    {
        await _syncGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var upstream = await FetchUpstreamTokenAsync(forceRefresh: false, cancellationToken).ConfigureAwait(false);
            if (upstream is null)
            {
                return new ProviderSyncFailed(Status?.Error ?? "cowork_not_bound");
            }

            _proxy.EnsureStarted();

            var discovered = await FetchCoWorkModelsAsync(upstream, cancellationToken).ConfigureAwait(false);
            var anthropicModels = discovered.Count > 0 ? FilterModels(discovered, isAnthropic: true) : [];
            var openAiResponsesModels = discovered.Count > 0 ? FilterModels(discovered, isOpenAi: true) : [];
            var openAiChatModels = discovered;

            var now = DateTimeOffset.UtcNow;
            await _providers.SaveAsync(MergeSyncedProvider(
                _providers.Find(CoWorkProviderIds.Anthropic),
                CoWorkProviderIds.Anthropic,
                "CoWork (Anthropic)",
                ProviderProtocol.Anthropic,
                _proxy.AnthropicBaseUrl,
                "ANTHROPIC_AUTH_TOKEN",
                anthropicModels,
                DefaultAnthropicFallbackModels(),
                now), newApiKey: null, cancellationToken).ConfigureAwait(false);

            await _providers.SaveAsync(MergeSyncedProvider(
                _providers.Find(CoWorkProviderIds.OpenAIResponses),
                CoWorkProviderIds.OpenAIResponses,
                "CoWork (OpenAI Responses)",
                ProviderProtocol.OpenAIResponses,
                _proxy.OpenAiBaseUrl,
                defaultAuthEnv: null,
                openAiResponsesModels,
                DefaultOpenAiFallbackModels(),
                now), newApiKey: null, cancellationToken).ConfigureAwait(false);

            await _providers.SaveAsync(MergeSyncedProvider(
                _providers.Find(CoWorkProviderIds.OpenAIChat),
                CoWorkProviderIds.OpenAIChat,
                "CoWork (OpenAI Chat)",
                ProviderProtocol.OpenAIChat,
                _proxy.OpenAiBaseUrl,
                defaultAuthEnv: null,
                openAiChatModels,
                DefaultChatFallbackModels(),
                now), newApiKey: null, cancellationToken).ConfigureAwait(false);

            Changed?.Invoke(this, EventArgs.Empty);
            return new ProviderSyncOk(discovered.Count);
        }
        finally
        {
            _syncGate.Release();
        }
    }

    public async Task<CoWorkRuntimeEndpoint?> ResolveRuntimeEndpointAsync(ProviderProtocol protocol, CancellationToken cancellationToken = default)
    {
        var upstream = await FetchUpstreamTokenAsync(forceRefresh: false, cancellationToken).ConfigureAwait(false);
        if (upstream is null)
        {
            return null;
        }

        _proxy.EnsureStarted();
        var baseUrl = protocol == ProviderProtocol.Anthropic ? _proxy.AnthropicBaseUrl : _proxy.OpenAiBaseUrl;
        return new CoWorkRuntimeEndpoint(baseUrl, _proxy.LocalApiKey);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _relay.Changed -= OnRelayChanged;
        _proxy.Dispose();
        _syncGate.Dispose();
    }

    private void OnRelayChanged()
    {
        if (_disposed) return;
        if (_relay.Account is null)
        {
            Status = null;
            Teams = [];
            _proxy.InvalidateCachedToken();
            Changed?.Invoke(this, EventArgs.Empty);
        }
        else
        {
            _ = RefreshStatusAsync(autoSyncProviders: true);
        }
    }

    private async Task<CoWorkGatewayUpstream?> FetchUpstreamTokenAsync(bool forceRefresh, CancellationToken cancellationToken)
    {
        var endpoint = await _relay.GetAsync(fresh: forceRefresh, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (endpoint is null)
        {
            return null;
        }

        var result = await RelayCoWorkClient.MintDelegatedTokenAsync(endpoint.Url, endpoint.Token, scope: null, cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded || result.Token is null)
        {
            if (result.Error is "cowork_reauth_required" or "cowork_not_bound")
            {
                _ = RefreshStatusAsync(autoSyncProviders: false, CancellationToken.None);
            }

            return null;
        }

        if (!Uri.TryCreate(result.Token.GatewayBaseUrl, UriKind.Absolute, out var gatewayUri))
        {
            return null;
        }

        return new CoWorkGatewayUpstream(gatewayUri, result.Token.AccessToken, result.Token.ExpiresAt);
    }

    private static async Task<List<ManagedModelSpec>> FetchCoWorkModelsAsync(CoWorkGatewayUpstream upstream, CancellationToken cancellationToken)
    {
        List<ManagedModelSpec> list = [with(capacity: 32)];
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            using var req = new HttpRequestMessage(HttpMethod.Get, new Uri(upstream.BaseUrl, "/v1/models"));
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", upstream.DelegatedAccessToken);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var resp = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return list;
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            {
                return list;
            }

            foreach (var item in data.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var id = item.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(id)) continue;
                var displayName = item.TryGetProperty("display_name", out var dnEl) && dnEl.ValueKind == JsonValueKind.String ? dnEl.GetString() : null;
                if (!Octopus.Agents.ModelCapabilityFilter.IsChatCapable(id, displayName, item)) continue;
                var ctxWindow = ModelEffortInference.TryExtractContextWindow(item);

                list.Add(new ManagedModelSpec
                {
                    Id = id,
                    DisplayName = displayName,
                    Enabled = true,
                    Tier = InferTier(id),
                    SupportedEfforts = ModelEffortInference.InferEfforts(id, protocol: null, metadata: item),
                    ContextWindow = ctxWindow,
                });
            }
        }
        catch
        {
        }

        return list;
    }

    internal static List<ManagedModelSpec> FilterModels(List<ManagedModelSpec> all, bool isAnthropic = false, bool isOpenAi = false)
    {
        if (all.Count == 0)
        {
            return isAnthropic ? DefaultAnthropicFallbackModels() : DefaultOpenAiFallbackModels();
        }

        var filtered = all.Where(m =>
        {
            if (!Octopus.Agents.ModelCapabilityFilter.IsChatCapable(m.Id, m.DisplayName))
            {
                return false;
            }
            var id = m.Id;
            if (isAnthropic)
            {
                return IsNativeAnthropicModel(id) || IsDomesticMultiProtocolModel(id);
            }
            if (isOpenAi)
            {
                return IsNativeOpenAiModel(id) || IsDomesticMultiProtocolModel(id);
            }
            return true;
        }).ToList();

        if (filtered.Count == 0)
        {
            return all.Take(20).ToList();
        }

        // Put native protocol models ahead of domestic multi-protocol models so agents without an explicit model
        // override (e.g. Codex CLI using cowork-openai-responses) default to a native model rather than DeepSeek/Qwen.
        if (isAnthropic)
        {
            return [.. filtered.Where(m => IsNativeAnthropicModel(m.Id)), .. filtered.Where(m => !IsNativeAnthropicModel(m.Id))];
        }
        if (isOpenAi)
        {
            return [.. filtered.Where(m => IsNativeOpenAiModel(m.Id)), .. filtered.Where(m => !IsNativeOpenAiModel(m.Id))];
        }

        return filtered;
    }

    private static bool IsNativeAnthropicModel(string id) =>
        id.Contains("claude", StringComparison.OrdinalIgnoreCase);

    private static bool IsNativeOpenAiModel(string id) =>
        id.StartsWith("gpt", StringComparison.OrdinalIgnoreCase)
        || id.StartsWith("o1", StringComparison.OrdinalIgnoreCase)
        || id.StartsWith("o3", StringComparison.OrdinalIgnoreCase)
        || id.StartsWith("o4", StringComparison.OrdinalIgnoreCase)
        || id.Contains("codex", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// DeepSeek and domestic models on CoWork gateway support Anthropic, OpenAI Chat, and OpenAI Responses protocols.
    /// </summary>
    internal static bool IsDomesticMultiProtocolModel(string modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return false;
        }

        // Normalize vendor prefix such as "deepseek/deepseek-chat" or "zhipu/glm-4.7".
        var id = modelId.Trim();
        return id.Contains("deepseek", StringComparison.OrdinalIgnoreCase)
            || id.Contains("qwen", StringComparison.OrdinalIgnoreCase)
            || id.Contains("qwq", StringComparison.OrdinalIgnoreCase)
            || id.Contains("glm", StringComparison.OrdinalIgnoreCase)
            || id.Contains("zhipu", StringComparison.OrdinalIgnoreCase)
            || id.Contains("kimi", StringComparison.OrdinalIgnoreCase)
            || id.Contains("moonshot", StringComparison.OrdinalIgnoreCase)
            || id.Contains("minimax", StringComparison.OrdinalIgnoreCase)
            || id.Contains("abab", StringComparison.OrdinalIgnoreCase)
            || id.Contains("doubao", StringComparison.OrdinalIgnoreCase)
            || id.Contains("volcengine", StringComparison.OrdinalIgnoreCase)
            || id.Contains("seed-", StringComparison.OrdinalIgnoreCase)
            || id.StartsWith("seed", StringComparison.OrdinalIgnoreCase)
            || id.Contains("ernie", StringComparison.OrdinalIgnoreCase)
            || id.Contains("wenxin", StringComparison.OrdinalIgnoreCase)
            || id.Contains("hunyuan", StringComparison.OrdinalIgnoreCase)
            || id.Contains("baichuan", StringComparison.OrdinalIgnoreCase)
            || id.Contains("step-", StringComparison.OrdinalIgnoreCase)
            || id.Contains("stepfun", StringComparison.OrdinalIgnoreCase)
            || id.Contains("spark", StringComparison.OrdinalIgnoreCase)
            || id.Contains("internlm", StringComparison.OrdinalIgnoreCase)
            || id.Contains("sensechat", StringComparison.OrdinalIgnoreCase)
            || id.Contains("mimo", StringComparison.OrdinalIgnoreCase)
            || id.Contains("longcat", StringComparison.OrdinalIgnoreCase)
            || id.Contains("telechat", StringComparison.OrdinalIgnoreCase)
            || id.Contains("skywork", StringComparison.OrdinalIgnoreCase)
            || id.Contains("pangu", StringComparison.OrdinalIgnoreCase)
            || id.Contains("bailing", StringComparison.OrdinalIgnoreCase)
            || id.Contains("ling-", StringComparison.OrdinalIgnoreCase)
            || id.Contains("ring-", StringComparison.OrdinalIgnoreCase)
            || id.StartsWith("yi-", StringComparison.OrdinalIgnoreCase)
            || id.Contains("/yi-", StringComparison.OrdinalIgnoreCase);
    }

    private static ModelSlotTier InferTier(string modelId)
    {
        if (modelId.Contains("opus", StringComparison.OrdinalIgnoreCase) || modelId.Contains("pro", StringComparison.OrdinalIgnoreCase))
        {
            return ModelSlotTier.Flagship;
        }
        if (modelId.Contains("sonnet", StringComparison.OrdinalIgnoreCase))
        {
            return ModelSlotTier.Balanced;
        }
        if (modelId.Contains("haiku", StringComparison.OrdinalIgnoreCase) || modelId.Contains("mini", StringComparison.OrdinalIgnoreCase) || modelId.Contains("flash", StringComparison.OrdinalIgnoreCase))
        {
            return ModelSlotTier.Fast;
        }
        return ModelSlotTier.None;
    }

    private static List<ManagedModelSpec> DefaultAnthropicFallbackModels() =>
    [
        new() { Id = "claude-opus-4-6", DisplayName = "Claude Opus 4.6", Enabled = true, Tier = ModelSlotTier.Flagship, SupportedEfforts = ModelEffortInference.InferEfforts("claude-opus-4-6", ProviderProtocol.Anthropic) },
        new() { Id = "claude-sonnet-4-6", DisplayName = "Claude Sonnet 4.6", Enabled = true, Tier = ModelSlotTier.Balanced, SupportedEfforts = ModelEffortInference.InferEfforts("claude-sonnet-4-6", ProviderProtocol.Anthropic) },
        new() { Id = "claude-haiku-4-5", DisplayName = "Claude Haiku 4.5", Enabled = true, Tier = ModelSlotTier.Fast, SupportedEfforts = ModelEffortInference.InferEfforts("claude-haiku-4-5", ProviderProtocol.Anthropic) },
    ];

    private static List<ManagedModelSpec> DefaultOpenAiFallbackModels() =>
    [
        new() { Id = "gpt-5.4", DisplayName = "GPT-5.4", Enabled = true, Tier = ModelSlotTier.Flagship, SupportedEfforts = ModelEffortInference.InferEfforts("gpt-5.4", ProviderProtocol.OpenAIResponses) },
        new() { Id = "gpt-5.4-mini", DisplayName = "GPT-5.4 Mini", Enabled = true, Tier = ModelSlotTier.Fast, SupportedEfforts = ModelEffortInference.InferEfforts("gpt-5.4-mini", ProviderProtocol.OpenAIResponses) },
    ];

    private static List<ManagedModelSpec> DefaultChatFallbackModels() =>
        [.. DefaultAnthropicFallbackModels(), .. DefaultOpenAiFallbackModels()];

    /// <summary>
    /// Merges freshly discovered CoWork models into an existing managed provider record while preserving the user's
    /// provider enable state, per-model enable toggles, and custom display/tier/effort metadata across syncs.
    /// </summary>
    internal static ModelProviderRecord MergeSyncedProvider(
        ModelProviderRecord? existing,
        string id,
        string defaultName,
        ProviderProtocol protocol,
        string baseUrl,
        string? defaultAuthEnv,
        IReadOnlyList<ManagedModelSpec> discoveredModels,
        IReadOnlyList<ManagedModelSpec> fallbackModels,
        DateTimeOffset now)
    {
        List<ManagedModelSpec> mergedModels;
        if (discoveredModels.Count == 0 && existing is { Models.Count: > 0 })
        {
            mergedModels = [.. existing.Models.Select(CloneModelSpec)];
        }
        else
        {
            var source = discoveredModels.Count > 0 ? discoveredModels : fallbackModels;
            var existingById = new Dictionary<string, ManagedModelSpec>(StringComparer.OrdinalIgnoreCase);
            if (existing is not null)
            {
                foreach (var spec in existing.Models)
                {
                    if (!string.IsNullOrWhiteSpace(spec.Id))
                    {
                        existingById.TryAdd(spec.Id.Trim(), spec);
                    }
                }
            }

            mergedModels = new List<ManagedModelSpec>(source.Count);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var fresh in source)
            {
                var trimmedId = fresh.Id?.Trim();
                if (string.IsNullOrEmpty(trimmedId) || !seen.Add(trimmedId)) continue;
                if (existingById.TryGetValue(trimmedId, out var prev))
                {
                    mergedModels.Add(new ManagedModelSpec
                    {
                        Id = trimmedId,
                        DisplayName = !string.IsNullOrWhiteSpace(prev.DisplayName) ? prev.DisplayName : fresh.DisplayName,
                        Enabled = prev.Enabled,
                        Tier = prev.Tier != ModelSlotTier.None ? prev.Tier : fresh.Tier,
                        SupportedEfforts = prev.SupportedEfforts is { Count: > 0 }
                            ? [.. prev.SupportedEfforts]
                            : fresh.SupportedEfforts is { Count: > 0 } ? [.. fresh.SupportedEfforts] : null,
                        ContextWindow = fresh.ContextWindow ?? prev.ContextWindow,
                    });
                }
                else
                {
                    mergedModels.Add(CloneModelSpec(fresh));
                }
            }
        }

        return new ModelProviderRecord
        {
            Id = id,
            Name = !string.IsNullOrWhiteSpace(existing?.Name) ? existing.Name : defaultName,
            Protocol = protocol,
            BaseUrl = baseUrl,
            ModelVendor = existing?.ModelVendor,
            AuthEnvPreference = protocol == ProviderProtocol.Anthropic
                ? (!string.IsNullOrWhiteSpace(existing?.AuthEnvPreference) ? existing.AuthEnvPreference : defaultAuthEnv)
                : existing?.AuthEnvPreference,
            Headers = existing is { Headers.Count: > 0 }
                ? new Dictionary<string, string>(existing.Headers, StringComparer.Ordinal)
                : new Dictionary<string, string>(StringComparer.Ordinal),
            Enabled = existing?.Enabled ?? true,
            IsolateConfigDir = existing?.IsolateConfigDir ?? true,
            AllowRemoteTunnel = existing?.AllowRemoteTunnel ?? true,
            EnableAutoModeServer = protocol == ProviderProtocol.Anthropic && (existing?.EnableAutoModeServer ?? false),
            ExternalId = existing?.ExternalId,
            Source = existing?.Source,
            Models = mergedModels,
            CreatedAt = existing?.CreatedAt ?? now,
            ModelsSyncedAt = now,
        };
    }

    private static ManagedModelSpec CloneModelSpec(ManagedModelSpec spec) => new()
    {
        Id = spec.Id,
        DisplayName = spec.DisplayName,
        Enabled = spec.Enabled,
        Tier = spec.Tier,
        SupportedEfforts = spec.SupportedEfforts is { Count: > 0 } ? [.. spec.SupportedEfforts] : null,
        ContextWindow = spec.ContextWindow,
    };

    private async Task RemoveManagedProvidersAsync(CancellationToken cancellationToken)
    {
        string[] managedIds = [CoWorkProviderIds.Anthropic, CoWorkProviderIds.OpenAIResponses, CoWorkProviderIds.OpenAIChat];
        foreach (var id in managedIds)
        {
            await _providers.RemoveAsync(id, cancellationToken).ConfigureAwait(false);
        }
    }
}
