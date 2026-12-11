using Octopus.Agents.Providers;
using Octopus.Core.Agents;
using Octopus.Remote.Protocol;

namespace Octopus.Runtime.Remote;

internal static class HostProviderSettingsHelper
{
    public static HostProviderSummaryMessage ToSummary(ModelProviderRecord provider, bool hasSecret) => new()
    {
        Id = provider.Id,
        Name = provider.Name,
        Protocol = ProviderProtocolNames.ToConfigName(provider.Protocol),
        BaseUrl = provider.BaseUrl,
        Enabled = provider.Enabled,
        HasSecret = hasSecret,
        ModelCount = provider.Models.Count(static m => m.Enabled),
        AllowRemoteTunnel = provider.AllowRemoteTunnel,
        ModelVendor = provider.ModelVendor,
        AuthEnvPreference = provider.AuthEnvPreference,
        IsolateConfigDir = provider.IsolateConfigDir,
        EnableAutoModeServer = provider.EnableAutoModeServer,
        Source = provider.Source,
        ModelIds = [.. provider.Models.Where(static m => m.Enabled).Select(static m => m.Id)],
        Models =
        [
            .. provider.Models.Select(static m => new HostProviderModelMessage
            {
                Id = m.Id,
                DisplayName = m.DisplayName,
                Enabled = m.Enabled,
                Tier = m.Tier == ModelSlotTier.None ? null : m.Tier.ToString(),
            }),
        ],
    };

    public static async Task<bool> ApplyProviderUpdatesAsync(
        IModelProviderService? providers,
        UpdateHostSettingsMessage request,
        CancellationToken cancellationToken = default)
    {
        if (providers is null) return false;
        var changed = false;

        if (!string.IsNullOrWhiteSpace(request.ToggleProviderId) && request.ToggleProviderEnabled is { } providerEnabled)
        {
            var existing = providers.Find(request.ToggleProviderId);
            if (existing is not null && !IsTeamProvider(existing))
            {
                providers.SetEnabled(existing.Id, providerEnabled);
                changed = true;
            }
        }

        if (!string.IsNullOrWhiteSpace(request.ToggleProviderTunnelId) && request.ToggleProviderTunnelEnabled is { } tunnelEnabled)
        {
            var existing = providers.Find(request.ToggleProviderTunnelId);
            if (existing is not null && !IsTeamProvider(existing))
            {
                existing.AllowRemoteTunnel = tunnelEnabled;
                await providers.SaveAsync(existing, newApiKey: null, cancellationToken).ConfigureAwait(false);
                changed = true;
            }
        }

        if (!string.IsNullOrWhiteSpace(request.RemoveProviderId))
        {
            var existing = providers.Find(request.RemoveProviderId);
            if (existing is not null && !IsTeamProvider(existing))
            {
                await providers.RemoveAsync(existing.Id, cancellationToken).ConfigureAwait(false);
                changed = true;
            }
        }

        if (request.UpsertProviders is { Count: > 0 } upsertProviders)
        {
            foreach (var incoming in upsertProviders)
            {
                if (string.IsNullOrWhiteSpace(incoming.Name)) continue;

                var existing = !string.IsNullOrWhiteSpace(incoming.Id)
                    ? providers.Find(incoming.Id)
                    : providers.ListProviders().FirstOrDefault(p =>
                        string.Equals(p.Name, incoming.Name.Trim(), StringComparison.OrdinalIgnoreCase));

                if (existing is not null && IsTeamProvider(existing))
                {
                    continue;
                }

                var record = existing ?? new ModelProviderRecord
                {
                    Id = string.IsNullOrWhiteSpace(incoming.Id)
                        ? Guid.NewGuid().ToString("N")[..12]
                        : incoming.Id.Trim(),
                };

                record.Name = incoming.Name.Trim();
                record.Protocol = ParseProviderProtocol(incoming.Protocol);
                record.BaseUrl = record.Protocol == ProviderProtocol.GeminiOfficialKey
                    ? ""
                    : incoming.BaseUrl?.Trim() ?? "";
                record.Enabled = incoming.Enabled;
                record.AllowRemoteTunnel = incoming.AllowRemoteTunnel;

                if (incoming.ModelVendor is not null)
                {
                    var vendor = incoming.ModelVendor.Trim();
                    record.ModelVendor = vendor.Length == 0 ? null : vendor;
                }

                if (incoming.AuthEnvPreference is not null)
                {
                    var authEnv = incoming.AuthEnvPreference.Trim();
                    record.AuthEnvPreference = authEnv.Length == 0 ? null : authEnv;
                }

                if (incoming.IsolateConfigDir is { } isolateConfigDir)
                {
                    record.IsolateConfigDir = isolateConfigDir;
                }

                if (incoming.EnableAutoModeServer is { } enableAutoModeServer)
                {
                    record.EnableAutoModeServer = enableAutoModeServer;
                }

                if (incoming.Models is not null && (incoming.ReplaceModels || incoming.Models.Count > 0))
                {
                    var existingById = new Dictionary<string, ManagedModelSpec>(StringComparer.OrdinalIgnoreCase);
                    foreach (var spec in record.Models)
                    {
                        existingById.TryAdd(spec.Id, spec);
                    }

                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var nextModels = new List<ManagedModelSpec>();
                    foreach (var rawModel in incoming.Models)
                    {
                        var trimmedId = rawModel?.Id?.Trim();
                        if (string.IsNullOrEmpty(trimmedId) || !seen.Add(trimmedId)) continue;
                        if (existingById.TryGetValue(trimmedId, out var preserved))
                        {
                            nextModels.Add(new ManagedModelSpec
                            {
                                Id = preserved.Id,
                                DisplayName = !string.IsNullOrWhiteSpace(rawModel!.DisplayName)
                                    ? rawModel.DisplayName.Trim()
                                    : preserved.DisplayName,
                                Enabled = rawModel!.Enabled,
                                Tier = TryParseModelTier(rawModel.Tier) ?? preserved.Tier,
                                SupportedEfforts = preserved.SupportedEfforts is { Count: > 0 } ? [.. preserved.SupportedEfforts] : null,
                                ContextWindow = preserved.ContextWindow,
                            });
                        }
                        else
                        {
                            nextModels.Add(new ManagedModelSpec
                            {
                                Id = trimmedId,
                                DisplayName = string.IsNullOrWhiteSpace(rawModel!.DisplayName) ? trimmedId : rawModel.DisplayName.Trim(),
                                Enabled = rawModel.Enabled,
                                Tier = TryParseModelTier(rawModel.Tier) ?? ModelSlotTier.None,
                            });
                        }
                    }

                    record.Models = nextModels;
                }
                else if (incoming.ReplaceModels || incoming.ModelIds is { Count: > 0 })
                {
                    var existingById = new Dictionary<string, ManagedModelSpec>(StringComparer.OrdinalIgnoreCase);
                    foreach (var spec in record.Models)
                    {
                        existingById.TryAdd(spec.Id, spec);
                    }

                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var nextModels = new List<ManagedModelSpec>();
                    if (incoming.ModelIds is not null)
                    {
                        foreach (var rawId in incoming.ModelIds)
                        {
                            var trimmedId = rawId?.Trim();
                            if (string.IsNullOrEmpty(trimmedId) || !seen.Add(trimmedId)) continue;
                            nextModels.Add(existingById.TryGetValue(trimmedId, out var preserved)
                                ? new ManagedModelSpec
                                {
                                    Id = preserved.Id,
                                    DisplayName = preserved.DisplayName,
                                    Enabled = true,
                                    Tier = preserved.Tier,
                                    SupportedEfforts = preserved.SupportedEfforts is { Count: > 0 } ? [.. preserved.SupportedEfforts] : null,
                                    ContextWindow = preserved.ContextWindow,
                                }
                                : new ManagedModelSpec { Id = trimmedId, DisplayName = trimmedId, Enabled = true });
                        }
                    }

                    record.Models = nextModels;
                }

                string? secretToWrite = null;
                if (incoming.ClearApiKey == true)
                {
                    secretToWrite = "";
                }
                else if (!string.IsNullOrWhiteSpace(incoming.ApiKey))
                {
                    secretToWrite = incoming.ApiKey.Trim();
                }

                await providers.SaveAsync(record, secretToWrite, cancellationToken).ConfigureAwait(false);
                changed = true;
            }
        }

        return changed;
    }

    public static bool IsTeamProvider(ModelProviderRecord record) =>
        string.Equals(record.Source, TeamProviderIds.SourceTag, StringComparison.OrdinalIgnoreCase)
        || TeamProviderIds.IsTeamProvider(record.Id);

    public static ProviderProtocol ParseProviderProtocol(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "openairesponses" or "openai_responses" => ProviderProtocol.OpenAIResponses,
        "openaichat" or "openai_chat" => ProviderProtocol.OpenAIChat,
        "gemini" => ProviderProtocol.Gemini,
        "geminiofficialkey" or "gemini_official_key" => ProviderProtocol.GeminiOfficialKey,
        _ => ProviderProtocol.Anthropic,
    };

    public static string NormalizeProtocolConfigName(string? value) =>
        ProviderProtocolNames.ToConfigName(ParseProviderProtocol(value));

    /// <summary>Normalizes a host-local backend reference (<c>provider:&lt;id&gt;</c> or <c>account:&lt;id&gt;</c>); rejects tunnel refs and blanks.</summary>
    public static string? NormalizeHostBackendRef(string? value)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return null;
        if (AgentBackendRefs.TryParseProvider(trimmed, out _) || AgentBackendRefs.TryParseAccount(trimmed, out _))
        {
            return trimmed;
        }
        return null;
    }

    public static List<AgentProviderChoiceMessage> BuildAgentProviders(
        IModelProviderService? providers,
        AgentDefinition definition)
    {
        if (providers is null || !definition.SupportsManagedProviders)
        {
            return [];
        }

        var compatible = providers.ListCompatibleProviders(definition);
        var result = new List<AgentProviderChoiceMessage>(compatible.Count);
        foreach (var provider in compatible)
        {
            if (!provider.Enabled) continue;
            var models = new List<AgentProviderModelChoiceMessage>();
            foreach (var model in provider.Models)
            {
                if (!model.Enabled || string.IsNullOrWhiteSpace(model.Id)) continue;
                models.Add(new AgentProviderModelChoiceMessage
                {
                    Id = model.Id,
                    Label = model.EffectiveLabel,
                    Tier = model.Tier == ModelSlotTier.None ? null : model.Tier.ToString(),
                });
            }
            result.Add(new AgentProviderChoiceMessage
            {
                Id = provider.Id,
                Name = provider.Name,
                Protocol = ProviderProtocolNames.ToConfigName(provider.Protocol),
                Models = models,
            });
        }
        return result;
    }

    public static ModelProviderRecord ToSyntheticRecord(AgentProviderChoiceMessage provider) => new()
    {
        Id = provider.Id,
        Name = provider.Name,
        Protocol = ParseProviderProtocol(provider.Protocol),
        Enabled = true,
        Models =
        [
            .. provider.Models
                .Where(static m => !string.IsNullOrWhiteSpace(m.Id))
                .Select(static m => new ManagedModelSpec
                {
                    Id = m.Id,
                    DisplayName = string.IsNullOrWhiteSpace(m.Label) ? m.Id : m.Label,
                    Enabled = true,
                    Tier = TryParseModelTier(m.Tier) ?? ModelSlotTier.None,
                }),
        ],
    };

    private static ModelSlotTier? TryParseModelTier(string? value) =>
        !string.IsNullOrWhiteSpace(value) && Enum.TryParse<ModelSlotTier>(value.Trim(), ignoreCase: true, out var tier)
            ? tier
            : null;
}
