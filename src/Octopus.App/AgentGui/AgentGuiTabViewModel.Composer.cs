using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Octopus.App.Collab;
using Octopus.App.Composition;
using Octopus.Core.Projects;

namespace Octopus.App.AgentGui;

public sealed partial class AgentGuiTabViewModel : IAgentConversationContext, IAgentQueuedPromptsContext, IEngineSessionHost
{
    bool IAgentComposerContext.IsInputEnabled => true;
    ICommand IAgentComposerContext.ToggleCommandPopupCommand => new RelayCommand(() => IsCommandPopupOpen = !IsCommandPopupOpen);
    ICommand IAgentComposerContext.ToggleFilePopupCommand => new RelayCommand(() => IsFilePopupOpen = !IsFilePopupOpen);
    ICommand IAgentComposerContext.ToggleRouteModeCommand => ToggleRouteModeCommand;
    ICommand IAgentComposerContext.PickImageCommand => PickImageCommand;
    ICommand IAgentComposerContext.ComposerActionCommand => ComposerActionCommand;
    bool IAgentComposerContext.ShowFanOutDispatch =>
        _collab is not null
        && ProjectLocation.IsOnThisComputer(_project)
        && !string.IsNullOrWhiteSpace(_project.Path);
    ICommand? IAgentComposerContext.OpenFanOutDispatchCommand => OpenFanOutDispatchFromComposerCommand;
    ICommand IAgentConversationContext.UseQuickPromptCommand => UseQuickPromptCommand;
    ICommand IAgentQueuedPromptsContext.ToggleQueueExpandedCommand => ToggleQueueExpandedCommand;
    ICommand IAgentQueuedPromptsContext.ResumeQueueCommand => ResumeQueueCommand;
    ICommand IAgentQueuedPromptsContext.ClearQueuedPromptsCommand => ClearQueuedPromptsCommand;

    [RelayCommand]
    private async Task OpenFanOutDispatchFromComposerAsync()
    {
        if (_collab is null || !ProjectLocation.IsOnThisComputer(_project)) return;
        var launcher = AppHost.Services.GetService<ICollabFanOutLauncher>();
        if (launcher is null) return;
        var initialPrompt = string.IsNullOrWhiteSpace(InputText) ? null : InputText.Trim();
        var result = await launcher.PromptAndDispatchAsync(_project, initialPrompt);
        if (result is { Succeeded: true } && !string.IsNullOrWhiteSpace(initialPrompt))
        {
            InputText = "";
        }
    }
}
