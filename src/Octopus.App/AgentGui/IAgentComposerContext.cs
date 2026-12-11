using System.Collections.ObjectModel;
using System.Windows.Input;
using Octopus.App.Common.Mentions;

namespace Octopus.App.AgentGui;

/// <summary>Presentation and commands consumed by the shared composer; session ownership stays with its caller.</summary>
public interface IAgentComposerContext
{
    string InputText { get; set; }
    int ComposerCaretIndex { get; set; }
    string ComposerPlaceholder { get; }
    string ComposerHint => ComposerSendShortcut.FormatComposerHint();
    bool IsInputEnabled { get; }
    AgentComposerCapabilities Composer { get; }
    ObservableCollection<AttachmentChipViewModel> Attachments { get; }
    bool HasAttachments { get; }
    IReadOnlyList<MentionToken> MentionTokens { get; }
    bool HasSessionMention { get; }
    bool IsDirectRelayMode { get; }
    string RouteModeLabel { get; }
    bool IsTurnActive { get; }
    bool ShowComposerLoading { get; }
    bool CanStopFromComposerButton { get; }
    string SendButtonTooltip { get; }
    ICommand ToggleCommandPopupCommand { get; }
    ICommand ToggleFilePopupCommand { get; }
    ICommand ToggleRouteModeCommand { get; }
    ICommand PickImageCommand { get; }
    ICommand ComposerActionCommand { get; }
    bool ShowFanOutDispatch => false;
    ICommand? OpenFanOutDispatchCommand => null;
}

/// <summary>Shared header and empty conversation presentation, independent of where the agent runs.</summary>
public interface IAgentConversationContext : IAgentComposerContext
{
    string AgentId { get; }
    string AgentName { get; }
    string SourceLabel { get; }
    string AcpProtocolBadgeText => "ACP";
    string WorkingDirectoryName { get; }
    string WorkingDirectory { get; }
    string StatusText { get; }
    bool IsBusy { get; }
    string EmptyTitle { get; }
    IReadOnlyList<string> QuickPrompts { get; }
    ICommand UseQuickPromptCommand { get; }
    CollabRibbonNodeViewModel? CollabParentNode => null;
    bool HasCollabParent => false;
}

/// <summary>Shared docked queued-prompts tray contract consumed by <see cref="AgentQueuedPromptsTrayView"/>.</summary>
public interface IAgentQueuedPromptsContext
{
    bool HasQueuedPrompts { get; }
    bool IsQueuePaused { get; }
    bool IsQueueExpanded { get; }
    string QueuedBadgeText { get; }
    bool ShowCollapsedQueuePreview { get; }
    string FirstQueuedPreview { get; }
    bool ShowResumeQueueButton { get; }
    ObservableCollection<QueuedPrompt> QueuedPrompts { get; }
    ICommand ToggleQueueExpandedCommand { get; }
    ICommand ResumeQueueCommand { get; }
    ICommand ClearQueuedPromptsCommand { get; }
}
