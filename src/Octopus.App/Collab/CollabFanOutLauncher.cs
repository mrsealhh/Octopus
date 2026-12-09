using Octopus.Agents;
using Octopus.Agents.Accounts;
using Octopus.App.Dialogs;
using Octopus.App.Services;
using Octopus.Core.Projects;
using Octopus.Storage;

namespace Octopus.App.Collab;

/// <summary>Interactive UI launcher for the human-initiated Fan-out Dispatch modal.</summary>
public interface ICollabFanOutLauncher
{
    Task<HumanFanOutResult?> PromptAndDispatchAsync(
        Project project,
        string? initialPrompt = null,
        CancellationToken ct = default);
}

public sealed class CollabFanOutLauncher(
    ICollabCoordinator collab,
    IDialogService dialogs,
    IAgentCatalog catalog,
    IAgentScanner scanner,
    ISettingsStore settings,
    IAgentAccountService? accounts = null) : ICollabFanOutLauncher
{
    public async Task<HumanFanOutResult?> PromptAndDispatchAsync(
        Project project,
        string? initialPrompt = null,
        CancellationToken ct = default)
    {
        if (!ProjectLocation.IsOnThisComputer(project) || string.IsNullOrWhiteSpace(project.Path))
        {
            return null;
        }

        var availableAgents = BuildAvailableAgents();
        IReadOnlyList<FanOutAccountOption> AccountsFor(string agentId)
        {
            if (accounts is null || catalog.Find(agentId) is not { } def) return [];
            return accounts.GetAccounts(def)
                .Where(a => !string.Equals(a.Id, Core.Agents.AgentAccountRecord.DefaultId, StringComparison.Ordinal))
                .Select(a => new FanOutAccountOption(a.Id, string.IsNullOrWhiteSpace(a.Label) ? a.Id : a.Label))
                .ToArray();
        }

        HumanFanOutRequest? previous = null;
        string? error = null;
        while (true)
        {
            var request = await dialogs.AskFanOutDispatchAsync(
                availableAgents,
                AccountsFor,
                initialPrompt,
                previous,
                error).ConfigureAwait(false);
            if (request is null) return null;

            var result = await collab.DispatchHumanFanOutAsync(project, request, ct).ConfigureAwait(false);
            if (result.Succeeded) return result;

            previous = request;
            error = result.Error ?? "Failed to dispatch fan-out candidates.";
        }
    }

    private IReadOnlyList<FanOutAgentOption> BuildAvailableAgents()
    {
        var installedIds = new HashSet<string>(
            scanner.Current.Installations.Select(i => i.AgentId),
            StringComparer.OrdinalIgnoreCase);

        var options = new List<FanOutAgentOption>();
        foreach (var def in catalog.Definitions)
        {
            if (!def.SupportsAcp) continue;
            if (!settings.Current.Agents.ProfileOf(def.Id).Enabled) continue;
            if (installedIds.Count > 0 && !installedIds.Contains(def.Id)) continue;
            options.Add(new FanOutAgentOption(def.Id, def.Name));
        }

        // Fall back to all enabled GUI agents when the scanner has not detected any installations yet.
        if (options.Count == 0)
        {
            foreach (var def in catalog.Definitions)
            {
                if (!def.SupportsAcp) continue;
                if (!settings.Current.Agents.ProfileOf(def.Id).Enabled) continue;
                options.Add(new FanOutAgentOption(def.Id, def.Name));
            }
        }

        return options;
    }
}
