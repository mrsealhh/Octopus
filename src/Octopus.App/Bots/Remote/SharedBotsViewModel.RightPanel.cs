using CommunityToolkit.Mvvm.Input;
using Octopus.Core.Bots;
using Octopus.Remote.Client;
using Octopus.Remote.Protocol;
using TKCode.Arc;

namespace Octopus.App.Bots.Remote;

public sealed partial class SharedBotsViewModel
{
    private readonly SemaphoreSlim _panelWrites = new(1, 1);

    internal IReadOnlyList<SelectOption> ModelOptionsFor(string hostId, string? agentId, string? currentModel, string? backendRef = null) =>
        NewBotDialogViewModel.BuildRemoteModelSelectOptions(
            _runtime.AgentsOf(hostId).FirstOrDefault(agent => agent.Id == agentId),
            currentModel,
            includeCustom: false,
            backendRef: backendRef);

    internal IReadOnlyList<SelectOption> ProviderOptionsFor(string hostId, string? agentId, string? currentBackendRef) =>
        NewBotDialogViewModel.BuildRemoteProviderSelectOptions(
            _runtime.AgentsOf(hostId).FirstOrDefault(agent => agent.Id == agentId),
            currentBackendRef);

    [RelayCommand]
    private void ShowSettings() => IsSettingsOpen = true;

    internal Task ApplyPanelSettingsAsync(SharedBotRowViewModel owner, Action<BotDefinition> edit)
    {
        var draft = SharedBotSnapshot.ToDefinition(owner.HostId, owner.Message);
        edit(draft);
        var patch = BotSettingsPatch.Create(owner.Message, new BotMessage
        {
            Name = draft.Name,
            AgentId = draft.AgentId,
            Model = draft.Model,
            BackendRef = draft.BackendRef,
            IsPaused = draft.IsPaused,
            PermissionMode = draft.PermissionMode,
            WhoCanAsk = draft.WhoCanAsk,
            StaleAfterDays = draft.StaleAfterDays,
            LookAroundEnabled = draft.LookAroundEnabled,
            LookAroundIntervalHours = draft.LookAroundIntervalHours,
            TidyUpMemoryEnabled = draft.TidyUpMemoryEnabled,
            NotifyNeedsPermission = draft.NotifyNeedsPermission,
            NotifyTaskCompleted = draft.NotifyTaskCompleted,
            NotifyUnableToComplete = draft.NotifyUnableToComplete,
        });
        if (owner.Message.SettingsVersion < 1) patch = BotSettingsPatch.ForLegacyHost(patch);
        return BotSettingsPatch.HasChanges(patch)
            ? RunPanelActionAsync(owner, (client, ct) => client.UpdateBotAsync(patch, ct))
            : Task.CompletedTask;
    }

    internal Task RunPanelActionAsync(SharedBotRowViewModel owner, Func<RemoteHostClient, CancellationToken, Task> action)
    {
        if (SelectedBot?.Key != owner.Key || !IsConnected) return Task.CompletedTask;
        return RunAsync(async (client, hostId, ct, valid) =>
        {
            await _panelWrites.WaitAsync(ct);
            try
            {
                if (!valid() || SelectedBot?.Key != owner.Key) return;
                await action(client, ct);
            }
            finally
            {
                _panelWrites.Release();
                if (valid()) await RefreshHostAsync(hostId);
            }
        });
    }
}
