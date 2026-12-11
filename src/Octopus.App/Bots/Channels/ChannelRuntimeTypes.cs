using Octopus.App.AgentGui;

namespace Octopus.App.Bots.Channels;

internal sealed class AgentGuiChannelTurnTarget(AgentGuiTabViewModel vm) : IChannelTurnTarget
{
    public string ItemId => ((Collab.ICollabSessionBridge)vm).ItemId;

    public event Action<string, string?>? TurnStarted
    {
        add => vm.TurnStarted += value;
        remove => vm.TurnStarted -= value;
    }

    public event Action<string, string?, string>? TurnStreaming
    {
        add => vm.TurnStreaming += value;
        remove => vm.TurnStreaming -= value;
    }

    public event Action<string, string?, string, string>? TurnActivity
    {
        add => vm.TurnActivity += value;
        remove => vm.TurnActivity -= value;
    }

    public event Action<string, string?, string?, bool, string?>? TurnFinished
    {
        add => vm.TurnFinished += value;
        remove => vm.TurnFinished -= value;
    }

    public event Action<AgentGuiPendingApproval>? PermissionApprovalAdded
    {
        add => vm.PermissionApprovalAdded += value;
        remove => vm.PermissionApprovalAdded -= value;
    }

    public event Action<string>? PermissionApprovalCleared
    {
        add => vm.PermissionApprovalCleared += value;
        remove => vm.PermissionApprovalCleared -= value;
    }

    public Task<bool> DeliverPromptAsync(
        string text,
        IEnumerable<string>? attachments,
        string? opId,
        string? permissionOverride,
        CancellationToken cancellationToken) =>
        vm.DeliverPromptAsync(text, attachments, opId, permissionOverride, cancellationToken);

    public void CancelActiveTurn()
    {
        if (vm.CancelTurnCommand.CanExecute(null))
        {
            vm.CancelTurnCommand.Execute(null);
        }
    }
}
