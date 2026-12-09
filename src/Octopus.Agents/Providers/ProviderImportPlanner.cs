using Octopus.Core.Agents;

namespace Octopus.Agents.Providers;

/// <summary>One planned provider import entry paired with any detected conflict against existing providers.</summary>
public sealed class ProviderImportPlanItem
{
    public required ProviderImportItem Source { get; init; }
    public ModelProviderRecord? MatchedExisting { get; init; }
    public string? ConflictReason { get; init; }
    public bool Selected { get; set; } = true;
    public ProviderImportConflictAction ConflictAction { get; set; } = ProviderImportConflictAction.CreateNew;
    public string Name { get; set; } = "";
    public string BaseUrl { get; set; } = "";
    public string? ApiKey { get; set; }
    public List<ManagedModelSpec> Models { get; init; } = [];
    public List<string> PinAgents { get; init; } = [];
}

/// <summary>Result of importing a single planned provider entry.</summary>
public sealed record ProviderImportCommitItemResult(
    ModelProviderRecord SavedRecord,
    bool WasUpdated,
    int DiscoveredModelCount,
    string? ModelFetchWarning = null);

/// <summary>Aggregate result of committing a <see cref="ProviderImportPlanItem"/> batch.</summary>
public sealed record ProviderImportCommitResult(
    IReadOnlyList<ProviderImportCommitItemResult> Imported,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Plans and executes OPIP v1 provider imports: matches conflicts against existing managed providers (skipping
/// built-in CoWork providers), applies built-in preset defaults when requested, persists secrets solely through
/// <see cref="IModelProviderService"/>, optionally fetches <c>/models</c> and infers Claude tier slots, and pins
/// quick-launch presets (design/25-提供商深链导入协议.md §6.2).
/// </summary>
public static class ProviderImportPlanner
{
    public static IReadOnlyList<ProviderImportPlanItem> BuildPlan(
        ProviderImportPayload payload,
        IReadOnlyList<ModelProviderRecord> existingProviders)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(existingProviders);

        var eligibleExisting = existingProviders
            .Where(p => !CoWorkProviderIds.IsCoWorkProvider(p.Id))
            .ToList();

        List<ProviderImportPlanItem> plan = [with(capacity: payload.Items.Count)];
        foreach (var item in payload.Items)
        {
            var mergedModels = MergePresetModels(item);
            var (matched, reason) = FindConflict(item, eligibleExisting);

            plan.Add(new ProviderImportPlanItem
            {
                Source = item,
                MatchedExisting = matched,
                ConflictReason = reason,
                Selected = item.SelectedByDefault,
                // Security invariant: never silently overwrite an existing provider by default.
                ConflictAction = ProviderImportConflictAction.CreateNew,
                Name = item.Name,
                BaseUrl = item.BaseUrl,
                ApiKey = item.ApiKey,
                Models = mergedModels,
                PinAgents = [.. item.PinAgents],
            });
        }
        return plan;
    }

    public static async Task<ProviderImportCommitResult> CommitAsync(
        IReadOnlyList<ProviderImportPlanItem> planItems,
        IModelProviderService providers,
        IAgentCatalog catalog,
        IReadOnlyCollection<string>? installedAgentIds = null,
        string? sourceTag = null,
        bool fetchRemoteModels = true,
        bool pinToLauncher = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(planItems);
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(catalog);

        var selected = planItems.Where(p => p.Selected).ToList();
        List<ProviderImportCommitItemResult> results = [with(capacity: selected.Count)];
        var warnings = new List<string>();
        var existingSnapshot = providers.ListProviders();
        var usedNames = new HashSet<string>(existingSnapshot.Select(p => p.Name), StringComparer.OrdinalIgnoreCase);

        foreach (var item in selected)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var baseUrl = item.Source.Protocol == ProviderProtocol.GeminiOfficialKey
                ? "https://generativelanguage.googleapis.com"
                : (item.BaseUrl ?? "").Trim().TrimEnd('/');

            if (item.Source.Protocol != ProviderProtocol.GeminiOfficialKey
                && !ProviderImportLink.TryValidateEndpointUrl(baseUrl, out _, out _, out var urlError))
            {
                throw new InvalidOperationException($"Invalid Base URL for '{item.Name}': {urlError}");
            }

            var existingToUpdate = item.ConflictAction == ProviderImportConflictAction.UpdateExisting
                && item.MatchedExisting is { } matched
                && !CoWorkProviderIds.IsCoWorkProvider(matched.Id)
                ? providers.Find(matched.Id)
                : null;

            var isUpdate = existingToUpdate is not null;
            var name = string.IsNullOrWhiteSpace(item.Name)
                ? (item.Source.TargetHost ?? "Imported Provider")
                : item.Name.Trim();
            if (!isUpdate)
            {
                name = EnsureUniqueName(name, usedNames);
            }
            usedNames.Add(name);

            var models = CloneModels(item.Models);
            if (isUpdate && existingToUpdate is not null && models.Count == 0)
            {
                models = CloneModels(existingToUpdate.Models);
            }

            var record = new ModelProviderRecord
            {
                Id = isUpdate ? existingToUpdate!.Id : "",
                Name = name,
                Protocol = item.Source.Protocol,
                BaseUrl = baseUrl,
                AuthEnvPreference = item.Source.Protocol == ProviderProtocol.Anthropic
                    ? (item.Source.AuthEnvPreference ?? existingToUpdate?.AuthEnvPreference ?? "ANTHROPIC_AUTH_TOKEN")
                    : null,
                Headers = new Dictionary<string, string>(item.Source.Headers, StringComparer.Ordinal),
                Enabled = true,
                IsolateConfigDir = item.Source.IsolateConfigDir,
                AllowRemoteTunnel = item.Source.AllowRemoteTunnel,
                EnableAutoModeServer = item.Source.Protocol == ProviderProtocol.Anthropic && item.Source.EnableAutoModeServer,
                ExternalId = item.Source.ExternalId ?? existingToUpdate?.ExternalId,
                Source = sourceTag ?? existingToUpdate?.Source ?? "deep-link",
                Models = models,
                ModelsSyncedAt = existingToUpdate?.ModelsSyncedAt,
            };

            var apiKeyToSave = string.IsNullOrWhiteSpace(item.ApiKey) ? null : item.ApiKey.Trim();
            ModelEffortInference.FillMissingEfforts(record.Models, record.Protocol);
            if (record.Protocol == ProviderProtocol.Anthropic)
            {
                InferAnthropicTiers(record.Models);
            }

            var saved = await providers.SaveAsync(record, apiKeyToSave, cancellationToken).ConfigureAwait(false);

            var discoveredCount = 0;
            string? fetchWarning = null;
            if (fetchRemoteModels && !string.IsNullOrWhiteSpace(saved.BaseUrl))
            {
                try
                {
                    var remote = await providers.FetchRemoteModelsAsync(saved, apiKeyToSave, cancellationToken).ConfigureAwait(false);
                    discoveredCount = remote.Count;
                    if (remote.Count > 0)
                    {
                        var merged = MergeDiscoveredModels(saved.Models, remote, saved.Protocol);
                        ModelEffortInference.FillMissingEfforts(merged, saved.Protocol);
                        if (saved.Protocol == ProviderProtocol.Anthropic)
                        {
                            InferAnthropicTiers(merged);
                        }
                        saved.Models = merged;
                        saved.ModelsSyncedAt = DateTimeOffset.UtcNow;
                        saved = await providers.SaveAsync(saved, newApiKey: null, cancellationToken).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    fetchWarning = ex.Message;
                    warnings.Add($"{saved.Name}: {ex.Message}");
                }
            }

            if (pinToLauncher)
            {
                PinCompatibleAgents(saved, item.PinAgents, providers, catalog, installedAgentIds);
            }

            results.Add(new ProviderImportCommitItemResult(saved, isUpdate, discoveredCount, fetchWarning));
        }

        return new ProviderImportCommitResult(results, warnings);
    }

    /// <summary>
    /// Heuristically fills unassigned Anthropic Flagship / Balanced / Fast model tier slots so Claude Code sub-tasks
    /// never fall back to missing upstream model IDs.
    /// </summary>
    public static void InferAnthropicTiers(List<ManagedModelSpec> models)
    {
        if (models.Count == 0) return;

        var enabled = models.Where(m => m.Enabled).ToList();
        if (enabled.Count == 0) return;

        var hasFlagship = enabled.Any(m => m.Tier == ModelSlotTier.Flagship);
        var hasBalanced = enabled.Any(m => m.Tier == ModelSlotTier.Balanced);
        var hasFast = enabled.Any(m => m.Tier == ModelSlotTier.Fast);

        if (!hasFlagship)
        {
            var pick = enabled.FirstOrDefault(m => m.Tier == ModelSlotTier.None && MatchesAny(m.Id, "opus", "reasoner", "pro", "max"));
            pick?.Tier = ModelSlotTier.Flagship;
        }
        if (!hasBalanced)
        {
            var pick = enabled.FirstOrDefault(m => m.Tier == ModelSlotTier.None && MatchesAny(m.Id, "sonnet", "coder", "chat"));
            pick?.Tier = ModelSlotTier.Balanced;
        }
        if (!hasFast)
        {
            var pick = enabled.FirstOrDefault(m => m.Tier == ModelSlotTier.None && MatchesAny(m.Id, "haiku", "mini", "flash", "air", "turbo", "lightning"));
            pick?.Tier = ModelSlotTier.Fast;
        }
    }

    /// <summary>Builds a draft <see cref="ModelProviderRecord"/> for opening inside the Settings provider editor.</summary>
    public static ModelProviderRecord BuildEditorDraft(ProviderImportPlanItem item, string? sourceTag = null)
    {
        var models = CloneModels(item.Models);
        ModelEffortInference.FillMissingEfforts(models, item.Source.Protocol);
        return new ModelProviderRecord
        {
            Id = item.ConflictAction == ProviderImportConflictAction.UpdateExisting && item.MatchedExisting is { } m ? m.Id : "",
            Name = string.IsNullOrWhiteSpace(item.Name) ? (item.Source.TargetHost ?? "Imported Provider") : item.Name.Trim(),
            Protocol = item.Source.Protocol,
            BaseUrl = (item.BaseUrl ?? "").Trim().TrimEnd('/'),
            AuthEnvPreference = item.Source.Protocol == ProviderProtocol.Anthropic
                ? (item.Source.AuthEnvPreference ?? "ANTHROPIC_AUTH_TOKEN")
                : null,
            Headers = new Dictionary<string, string>(item.Source.Headers, StringComparer.Ordinal),
            Enabled = true,
            IsolateConfigDir = item.Source.IsolateConfigDir,
            AllowRemoteTunnel = item.Source.AllowRemoteTunnel,
            EnableAutoModeServer = item.Source.Protocol == ProviderProtocol.Anthropic && item.Source.EnableAutoModeServer,
            ExternalId = item.Source.ExternalId,
            Source = sourceTag ?? "deep-link",
            Models = models,
        };
    }

    private static List<ManagedModelSpec> MergePresetModels(ProviderImportItem item)
    {
        var result = CloneModels(item.Models);
        if (string.IsNullOrWhiteSpace(item.PresetId))
        {
            return result;
        }

        var preset = ProviderPresets.All.FirstOrDefault(p => string.Equals(p.Id, item.PresetId, StringComparison.OrdinalIgnoreCase));
        if (preset is null)
        {
            return result;
        }

        var seen = new HashSet<string>(result.Select(m => m.Id), StringComparer.Ordinal);
        foreach (var presetModel in preset.DefaultModels)
        {
            if (seen.Add(presetModel.Id))
            {
                result.Add(new ManagedModelSpec
                {
                    Id = presetModel.Id,
                    DisplayName = presetModel.DisplayName,
                    Enabled = presetModel.Enabled,
                    Tier = presetModel.Tier,
                    SupportedEfforts = presetModel.SupportedEfforts is { Count: > 0 } ? [.. presetModel.SupportedEfforts] : null,
                    ContextWindow = presetModel.ContextWindow,
                });
            }
        }
        return result;
    }

    private static (ModelProviderRecord? Match, string? Reason) FindConflict(
        ProviderImportItem item,
        IReadOnlyList<ModelProviderRecord> existing)
    {
        if (!string.IsNullOrWhiteSpace(item.ExternalId))
        {
            var byExt = existing.FirstOrDefault(p =>
                p.Protocol == item.Protocol
                && string.Equals(p.ExternalId, item.ExternalId, StringComparison.OrdinalIgnoreCase));
            if (byExt is not null)
            {
                return (byExt, "externalId");
            }
        }

        var normBase = (item.BaseUrl ?? "").Trim().TrimEnd('/');
        if (normBase.Length > 0)
        {
            var byUrl = existing.FirstOrDefault(p =>
                p.Protocol == item.Protocol
                && string.Equals((p.BaseUrl ?? "").Trim().TrimEnd('/'), normBase, StringComparison.OrdinalIgnoreCase));
            if (byUrl is not null)
            {
                return (byUrl, "baseUrl");
            }
        }

        var byName = existing.FirstOrDefault(p =>
            p.Protocol == item.Protocol
            && string.Equals(p.Name.Trim(), item.Name.Trim(), StringComparison.OrdinalIgnoreCase));
        if (byName is not null)
        {
            return (byName, "name");
        }

        return (null, null);
    }

    private static List<ManagedModelSpec> MergeDiscoveredModels(
        IReadOnlyList<ManagedModelSpec> existing,
        IReadOnlyList<ManagedModelSpec> remote,
        ProviderProtocol protocol)
    {
        var merged = CloneModels(existing);
        var byId = new Dictionary<string, ManagedModelSpec>(StringComparer.Ordinal);
        foreach (var model in merged)
        {
            byId.TryAdd(model.Id, model);
        }
        foreach (var spec in remote)
        {
            if (byId.TryGetValue(spec.Id, out var existingModel))
            {
                if (existingModel.SupportedEfforts is not { Count: > 0 })
                {
                    existingModel.SupportedEfforts = spec.SupportedEfforts is { Count: > 0 }
                        ? [.. spec.SupportedEfforts]
                        : ModelEffortInference.InferEfforts(spec.Id, protocol);
                }
                if (existingModel.ContextWindow is null && spec.ContextWindow is > 0)
                {
                    existingModel.ContextWindow = spec.ContextWindow;
                }
                continue;
            }
            if (merged.Count >= ProviderImportLink.MaxModelsPerProvider) break;
            var added = new ManagedModelSpec
            {
                Id = spec.Id,
                DisplayName = spec.DisplayName,
                Enabled = spec.Enabled,
                Tier = spec.Tier,
                SupportedEfforts = spec.SupportedEfforts is { Count: > 0 }
                    ? [.. spec.SupportedEfforts]
                    : ModelEffortInference.InferEfforts(spec.Id, protocol),
                ContextWindow = spec.ContextWindow,
            };
            merged.Add(added);
            byId[added.Id] = added;
        }
        return merged;
    }

    private static void PinCompatibleAgents(
        ModelProviderRecord saved,
        IReadOnlyList<string> requestedAgents,
        IModelProviderService providers,
        IAgentCatalog catalog,
        IReadOnlyCollection<string>? installedAgentIds)
    {
        var compatibleDefs = catalog.Definitions
            .Where(d => d.ProviderSupport?.SupportsProtocol(saved.Protocol) == true)
            .ToList();
        if (compatibleDefs.Count == 0) return;

        var defaultModel = saved.Models.FirstOrDefault(m => m.Enabled)?.Id;
        var targets = new List<string>();

        if (requestedAgents.Count > 0)
        {
            foreach (var req in requestedAgents)
            {
                var match = compatibleDefs.FirstOrDefault(d => string.Equals(d.Id, req, StringComparison.OrdinalIgnoreCase));
                if (match is not null && !targets.Contains(match.Id, StringComparer.OrdinalIgnoreCase))
                {
                    targets.Add(match.Id);
                }
            }
        }

        if (targets.Count == 0)
        {
            var preferred = installedAgentIds is { Count: > 0 }
                ? compatibleDefs.FirstOrDefault(d => installedAgentIds.Contains(d.Id)) ?? compatibleDefs[0]
                : compatibleDefs[0];
            targets.Add(preferred.Id);
        }

        foreach (var agentId in targets)
        {
            providers.PinPreset(new PinnedLaunchPreset
            {
                AgentId = agentId,
                BackendRef = AgentBackendRefs.Provider(saved.Id),
                ModelId = defaultModel,
            });
        }
    }

    private static string EnsureUniqueName(string desired, HashSet<string> usedNames)
    {
        if (!usedNames.Contains(desired)) return desired;
        for (var i = 2; i < 1000; i++)
        {
            var candidate = $"{desired} ({i})";
            if (!usedNames.Contains(candidate)) return candidate;
        }
        return $"{desired} ({Guid.NewGuid().ToString("N")[..4]})";
    }

    private static bool MatchesAny(string value, params string[] keywords)
    {
        foreach (var kw in keywords)
        {
            if (value.Contains(kw, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static List<ManagedModelSpec> CloneModels(IReadOnlyList<ManagedModelSpec> models) =>
        models.Select(m => new ManagedModelSpec
        {
            Id = m.Id,
            DisplayName = m.DisplayName,
            Enabled = m.Enabled,
            Tier = m.Tier,
            SupportedEfforts = m.SupportedEfforts is { Count: > 0 } ? [.. m.SupportedEfforts] : null,
            ContextWindow = m.ContextWindow,
        }).ToList();
}
