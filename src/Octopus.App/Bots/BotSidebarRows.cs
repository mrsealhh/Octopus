using System.ComponentModel;
using System.Windows.Input;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Octopus.App.Bots.Groups;
using TKCode.Arc.Icons.Lucide;

namespace Octopus.App.Bots;

/// <summary>The native sidebar's presentation contract. Commands retain their local or remote owner.</summary>
public interface IBotSidebarNode : INotifyPropertyChanged
{
    string Name { get; }
    string Initial { get; }
    IBrush AvatarBrush { get; }
    Bitmap? AvatarImage { get; }
    LucideIconKind AvatarIcon { get; }
    bool HasAvatarImage { get; }
    bool HasAvatarIcon { get; }
    bool ShowInitial { get; }
    bool HostOnline { get; }
    string HostStatus { get; }
    bool IsCurrent { get; }
    bool IsExpanded { get; }
    bool IsPaused { get; }
    bool HasChannelError { get; }
    bool ShowHostOnlineDot => HostOnline && !HasChannelError;
    bool ShowHostOfflineDot => !HostOnline && !HasChannelError;
    bool ShowCollapsedNeeds { get; }
    bool ShowCollapsedWorking { get; }
    bool ShowUnreadDot { get; }
    string NeedsBadgeText { get; }
    IEnumerable<IBotSidebarChatRow> Chats { get; }
    ICommand ToggleCommand { get; }
    ICommand NewChatCommand { get; }
}

public interface IBotSidebarChatRow : INotifyPropertyChanged
{
    string Title { get; }
    string? Subtitle { get; }
    bool HasSubtitle { get; }
    LucideIconKind Icon { get; }
    bool HostOnline { get; }
    bool IsSelected { get; }
    bool IsRenaming { get; }
    bool NeedsYou { get; }
    bool IsWorking { get; }
    bool ShowTime { get; }
    string TimeText { get; }
    /// <summary>Left spacing that nests a chat delegated by another chat under it.</summary>
    Thickness IndentMargin => default;
    ICommand OpenCommand { get; }
    bool IsDetachedWindow => false;
    bool CanOpenInNewWindow => false;
    string OpenInNewWindowTooltip => "";
    ICommand? OpenInNewWindowCommand => null;
}

public interface IBotSidebarGroup : INotifyPropertyChanged
{
    string Name { get; }
    string SourceName { get; }
    DateTimeOffset SortAt { get; }
    bool HostOnline { get; }
    bool IsCurrent { get; }
    bool IsExpanded { get; }
    bool HasSingleAvatar { get; }
    bool HasMultiAvatar { get; }
    BotGroupAvatarTile? SingleAvatar { get; }
    IReadOnlyList<BotGroupAvatarTile> Avatars { get; }
    string PreviewText { get; }
    bool HasPreview { get; }
    bool ShowPendingBadge { get; }
    bool ShowWorkingSpinner { get; }
    bool ShowUnreadDot { get; }
    string PendingBadgeText { get; }
    IEnumerable<BotGroupRoomRowViewModel> Rooms { get; }
    ICommand ToggleCommand { get; }
    ICommand NewThreadCommand { get; }
}

public sealed partial class BotTreeNodeViewModel : IBotSidebarNode
{
    public bool HostOnline => true;
    public string HostStatus => "本机在线";
    IEnumerable<IBotSidebarChatRow> IBotSidebarNode.Chats => Chats;
    ICommand IBotSidebarNode.ToggleCommand => ToggleCommand;
    ICommand IBotSidebarNode.NewChatCommand => NewChatCommand;
}

public sealed partial class BotChatRowViewModel : IBotSidebarChatRow
{
    public bool HostOnline => true;
    ICommand IBotSidebarChatRow.OpenCommand => OpenCommand;
    ICommand? IBotSidebarChatRow.OpenInNewWindowCommand => OpenInNewWindowCommand;
}
