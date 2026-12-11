using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Octopus.App.Activity;
using Octopus.App.Bots.Groups;
using Octopus.App.Common;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.App.Shell.Keymap;
using Octopus.Core.Bots;
using Octopus.Platform;
using TKCode.Arc.Icons.Lucide;
using TKCode.Arc.Localization;

namespace Octopus.App.Bots;

/// <summary>Raised when the user clicks "Bot Settings..." from a Bot's context menu.</summary>
public sealed record OpenBotSettingsRequested(string BotId);

public sealed partial class BotQuickTemplateViewModel(
    BotTemplateDefinition template,
    string label,
    string description,
    LucideIconKind icon,
    IBrush accent,
    Func<string, Task> openNew)
{
    public string Id => template.Id;
    public string Label { get; } = label;
    public string Description { get; } = description;
    public LucideIconKind Icon { get; } = icon;
    public IBrush Accent { get; } = accent;

    [RelayCommand]
    private Task Create() => openNew(Id);
}

public sealed partial class BotChatRowViewModel : ObservableObject
{
    private readonly Action<BotChatRowViewModel> _open;
    private readonly Func<BotChatRowViewModel, Task> _rename;
    private readonly Action<BotChatRowViewModel, string?>? _commitRename;
    private readonly Action<BotChatRowViewModel> _close;
    private readonly Action<BotChatRowViewModel> _delete;
    private readonly Action<BotChatRowViewModel>? _openInNewWindow;

    public BotChatRowViewModel(
        BotDefinition bot,
        BotChat chat,
        bool isSelected,
        bool isWorking,
        bool needsInput,
        Action<BotChatRowViewModel> open,
        Func<BotChatRowViewModel, Task> rename,
        Action<BotChatRowViewModel> close,
        Action<BotChatRowViewModel> delete,
        Action<BotChatRowViewModel, string?>? commitRename = null,
        Action<BotChatRowViewModel>? openInNewWindow = null,
        bool isDetachedWindow = false,
        int depth = 0,
        string? runsInBotName = null)
    {
        BotId = bot.Id;
        ChatId = chat.Id;
        Kind = chat.Kind;
        Title = chat.DisplayTitle;
        Subtitle = ComposeSubtitle(chat, runsInBotName);
        TimeText = FormatRelativeTime(chat.LastActivityAt);
        Depth = depth;
        IndentMargin = new Thickness(Depth * 16, 0, 0, 0);
        RunsInBotName = runsInBotName;
        IsHome = chat.Kind == BotChatKind.Home;
        IsClosed = !chat.IsOpen || chat.Status == BotChatStatus.Closed;
        IsSelected = isSelected;
        IsWorking = isWorking || chat.Status == BotChatStatus.Working;
        NeedsYou = needsInput || chat.Status == BotChatStatus.NeedsYou;
        Icon = chat.Kind switch
        {
            BotChatKind.Home => LucideIconKind.House,
            BotChatKind.Channel => Channels.BotChannelCardViewModel.ResolveIcon(
                null,
                bot.Channels.FirstOrDefault(c => string.Equals(c.Id, chat.ChannelBindingId, StringComparison.Ordinal))?.ProviderId),
            BotChatKind.Automation => LucideIconKind.Clock,
            BotChatKind.Connector => LucideIconKind.Plug,
            _ => LucideIconKind.MessageSquare,
        };
        _open = open;
        _rename = rename;
        _commitRename = commitRename;
        _close = close;
        _delete = delete;
        _openInNewWindow = openInNewWindow;
        IsDetachedWindow = isDetachedWindow;
    }

    public string BotId { get; }
    public string ChatId { get; }
    public BotChatKind Kind { get; }
    public string Title { get; }
    public string? Subtitle { get; }
    /// <summary>How many delegated chats above this one; drives the left indent that shows the tree.</summary>
    public int Depth { get; }
    public bool IsDelegated => Depth > 0;
    public Thickness IndentMargin { get; }
    /// <summary>The Bot that executes a chat delegated by another Bot's chat; null when the owning Bot shows it.</summary>
    public string? RunsInBotName { get; }
    public bool HasSubtitle => !string.IsNullOrWhiteSpace(Subtitle);
    public string TimeText { get; }
    public bool IsHome { get; }
    public bool CanDelete => !IsHome;
    public bool IsClosed { get; }
    public LucideIconKind Icon { get; }

    [ObservableProperty] public partial bool IsSelected { get; set; }
    [ObservableProperty] public partial bool IsRenaming { get; set; }
    [ObservableProperty] public partial bool IsWorking { get; set; }
    [ObservableProperty] public partial bool NeedsYou { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OpenInNewWindowTooltip))]
    public partial bool IsDetachedWindow { get; set; }

    public bool CanOpenInNewWindow => _openInNewWindow is not null;

    public string OpenInNewWindowTooltip => AppLangResources.Get(
        IsDetachedWindow ? AppLangResourceKind.FocusDetachedWindow : AppLangResourceKind.OpenInNewWindow);

    public bool ShowTime => !IsWorking && !NeedsYou;

    partial void OnIsWorkingChanged(bool value) => OnPropertyChanged(nameof(ShowTime));
    partial void OnNeedsYouChanged(bool value) => OnPropertyChanged(nameof(ShowTime));

    [RelayCommand]
    private void Open() => _open(this);

    [RelayCommand]
    private void OpenInNewWindow() => _openInNewWindow?.Invoke(this);

    [RelayCommand]
    private void BeginRename()
    {
        if (_commitRename is not null)
        {
            IsRenaming = true;
        }
        else
        {
            _ = RenameAsync();
        }
    }

    [RelayCommand]
    private Task RenameAsync() => _rename(this);

    public void CommitRename(string? newTitle)
    {
        if (!IsRenaming) return;
        IsRenaming = false;
        _commitRename?.Invoke(this, newTitle);
    }

    public void CancelRename() => IsRenaming = false;

    [RelayCommand]
    private void CloseChat() => _close(this);

    [RelayCommand]
    private void DeleteChat() => _delete(this);

    public static string? BuildSubtitle(BotChat chat)
    {
        if (chat.ClosedAt is { } closedAt && (!chat.IsOpen || chat.Status == BotChatStatus.Closed))
        {
            var isZh = ArcLanguage.Current.ToString().StartsWith("zh", StringComparison.OrdinalIgnoreCase);
            var dateStr = isZh
                ? closedAt.ToLocalTime().ToString("M月d日")
                : closedAt.ToLocalTime().ToString("MMM d");
            var prefix = AppLangResources.Format(AppLangResourceKind.BotClosedAtPrefix, dateStr);
            return string.IsNullOrWhiteSpace(chat.Subtitle) ? prefix : $"{prefix} · {chat.Subtitle}";
        }
        return chat.Subtitle;
    }

    // A chat delegated to another Bot is listed under the chat that delegated it, so the row has to say where it runs.
    private static string? ComposeSubtitle(BotChat chat, string? runsInBotName)
    {
        var subtitle = BuildSubtitle(chat);
        if (string.IsNullOrWhiteSpace(runsInBotName)) return subtitle;
        var prefix = AppLangResources.Format(AppLangResourceKind.BotChatRunsIn, runsInBotName);
        return string.IsNullOrWhiteSpace(subtitle) ? prefix : $"{prefix} · {subtitle}";
    }

    public static string FormatRelativeTime(DateTimeOffset timestamp)
    {
        var diff = DateTimeOffset.UtcNow - timestamp;
        if (diff.TotalMinutes < 1) return "1m";
        if (diff.TotalHours < 1) return $"{Math.Max(1, (int)diff.TotalMinutes)}m";
        if (diff.TotalDays < 1) return $"{Math.Max(1, (int)diff.TotalHours)}h";
        return $"{Math.Max(1, (int)diff.TotalDays)}d";
    }
}

public sealed partial class BotTreeNodeViewModel : ObservableObject
{
    private readonly Action<BotTreeNodeViewModel> _toggle;
    private readonly Action<BotTreeNodeViewModel> _newChat;
    private readonly Action<BotTreeNodeViewModel> _openSettings;
    private readonly Action<BotTreeNodeViewModel> _copyPath;
    private readonly Action<BotTreeNodeViewModel> _toggleUnread;
    private readonly Action<BotTreeNodeViewModel> _editSoul;
    private readonly Action<BotTreeNodeViewModel> _revealFolder;
    private readonly Action<BotTreeNodeViewModel> _togglePause;
    private readonly Func<BotTreeNodeViewModel, Task> _rename;
    private readonly Func<BotTreeNodeViewModel, Task> _delete;

    public BotTreeNodeViewModel(
        BotDefinition bot,
        bool isCurrent,
        bool isExpanded,
        int needsCount,
        bool isWorking,
        IReadOnlyList<BotChatRowViewModel> chats,
        Action<BotTreeNodeViewModel> toggle,
        Action<BotTreeNodeViewModel> newChat,
        Action<BotTreeNodeViewModel> openSettings,
        Action<BotTreeNodeViewModel> copyPath,
        Action<BotTreeNodeViewModel> toggleUnread,
        Action<BotTreeNodeViewModel> editSoul,
        Action<BotTreeNodeViewModel> revealFolder,
        Action<BotTreeNodeViewModel> togglePause,
        Func<BotTreeNodeViewModel, Task> rename,
        Func<BotTreeNodeViewModel, Task> delete,
        Bitmap? avatarImage = null,
        bool hasChannelError = false)
    {
        BotId = bot.Id;
        Name = bot.Name;
        Group = bot.Group;
        Initial = bot.Name.Length > 0 ? bot.Name[..1].ToUpperInvariant() : "B";
        AvatarBrush = BotGroupUiHelpers.ParseBrush(bot.Color);
        AvatarImage = avatarImage;
        HasAvatarImage = avatarImage is not null;
        HasAvatarIcon = !HasAvatarImage && !string.IsNullOrWhiteSpace(bot.Icon);
        ShowInitial = !HasAvatarImage && !HasAvatarIcon;
        AvatarIcon = NewBotDialogViewModel.ParseIcon(bot.Icon, LucideIconKind.Bot);
        AgentAccent = NewBotDialogViewModel.AgentAccent(bot.AgentId);
        IsPaused = bot.IsPaused;
        HasChannelError = hasChannelError;
        IsUnread = bot.IsUnread;
        IsCurrent = isCurrent;
        IsExpanded = isExpanded;
        NeedsCount = needsCount;
        IsWorking = isWorking;
        foreach (var c in chats) Chats.Add(c);
        _toggle = toggle;
        _newChat = newChat;
        _openSettings = openSettings;
        _copyPath = copyPath;
        _toggleUnread = toggleUnread;
        _editSoul = editSoul;
        _revealFolder = revealFolder;
        _togglePause = togglePause;
        _rename = rename;
        _delete = delete;
    }

    public string BotId { get; }
    public string Name { get; }
    public string? Group { get; }
    public string Initial { get; }
    public IBrush AvatarBrush { get; }
    public Bitmap? AvatarImage { get; }
    public bool HasAvatarImage { get; }
    public bool HasAvatarIcon { get; }
    public bool ShowInitial { get; }
    public LucideIconKind AvatarIcon { get; }
    public IBrush AgentAccent { get; }
    public bool IsPaused { get; }
    public bool HasChannelError { get; }
    public bool IsUnread { get; }
    public ObservableCollection<BotChatRowViewModel> Chats { get; } = [];

    [ObservableProperty] public partial bool IsCurrent { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCollapsedNeeds), nameof(ShowCollapsedWorking), nameof(ShowUnreadDot))]
    public partial bool IsExpanded { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCollapsedNeeds), nameof(ShowCollapsedWorking), nameof(ShowUnreadDot))]
    public partial int NeedsCount { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCollapsedWorking), nameof(ShowUnreadDot))]
    public partial bool IsWorking { get; set; }

    public bool ShowCollapsedNeeds => !IsExpanded && NeedsCount > 0;
    public bool ShowCollapsedWorking => !IsExpanded && NeedsCount == 0 && IsWorking;
    public bool ShowUnreadDot => IsUnread && !ShowCollapsedNeeds && !ShowCollapsedWorking;
    public string NeedsBadgeText => NeedsCount > 99 ? "99+" : NeedsCount.ToString();
    public string PauseMenuLabel => AppLangResources.Get(IsPaused ? AppLangResourceKind.BotMenuResume : AppLangResourceKind.BotMenuPause);

    [RelayCommand]
    private void Toggle() => _toggle(this);

    [RelayCommand]
    private void NewChat() => _newChat(this);

    [RelayCommand]
    private void OpenSettings() => _openSettings(this);

    [RelayCommand]
    private void CopyPath() => _copyPath(this);

    [RelayCommand]
    private void ToggleUnread() => _toggleUnread(this);

    [RelayCommand]
    private void EditSoul() => _editSoul(this);

    [RelayCommand]
    private void RevealFolder() => _revealFolder(this);

    [RelayCommand]
    private void TogglePause() => _togglePause(this);

    [RelayCommand]
    private Task RenameAsync() => _rename(this);

    [RelayCommand]
    private Task DeleteAsync() => _delete(this);
}

/// <summary>A section of the Bot list: ungrouped bots, or all bots sharing one group label. Sectionless layout is preserved when no bot has a group.</summary>
public sealed partial class BotListSectionViewModel : ObservableObject
{
    private readonly Action<BotListSectionViewModel>? _toggle;

    public BotListSectionViewModel(string? group, IReadOnlyList<BotTreeNodeViewModel> bots, bool isExpanded, Action<BotListSectionViewModel>? toggle = null)
    {
        Group = group;
        Bots = new ObservableCollection<BotTreeNodeViewModel>(bots);
        IsExpanded = isExpanded;
        _toggle = toggle;
    }

    public string? Group { get; }
    public string Header => Group ?? "";
    public bool ShowHeader => Group is not null;
    public string CountText => Bots.Count.ToString();
    public ObservableCollection<BotTreeNodeViewModel> Bots { get; }

    [ObservableProperty] public partial bool IsExpanded { get; set; }

    [RelayCommand]
    private void Toggle() => _toggle?.Invoke(this);
}

/// <summary>
/// Scheme A · Bot Tree left sidebar panel:
/// top "+ New Bot" CTA button, search box, and an expandable tree of Bots with their chats (Home Chat pinned first).
/// </summary>
public sealed partial class BotPanelViewModel : ObservableObject, IDisposable
{
    private readonly IBotService _bots;
    private readonly IDialogService _dialogs;
    private readonly IFileOpener _files;
    private readonly IAppKeymap _keymap;
    private readonly IProjectIconStore? _icons;
    private readonly IItemActivityService? _activity;
    private readonly IBotGroupService? _botGroups;
    private readonly Remote.SharedBotsViewModel? _sharedBots;
    private readonly Channels.BotChannelRuntime? _channelRuntime;
    private readonly Windows.IDetachedWindowService? _detachedWindows;
    private readonly EventHandler<string>? _onDetachedChanged;
    private readonly HashSet<Remote.SharedBotHostViewModel> _groupHosts = [];
    private readonly EventHandler<BotChangedEventArgs> _onBotsChanged;
    private readonly EventHandler<BotGroupChangedEventArgs>? _onBotGroupsChanged;
    private readonly EventHandler<string>? _onActivityChanged;
    private readonly Action<Channels.ChannelRuntimeStatus>? _onChannelStatusChanged;
    private readonly EventHandler _onKeymapChanged;
    private bool _disposed;

    public BotPanelViewModel(
        IBotService bots,
        IDialogService dialogs,
        IFileOpener files,
        IAppKeymap keymap,
        IProjectIconStore? icons = null,
        IItemActivityService? activity = null,
        IBotGroupService? botGroups = null,
        Remote.SharedBotsViewModel? sharedBots = null,
        Channels.BotChannelRuntime? channelRuntime = null,
        Windows.IDetachedWindowService? detachedWindows = null)
    {
        _bots = bots;
        _dialogs = dialogs;
        _files = files;
        _keymap = keymap;
        _icons = icons;
        _activity = activity;
        _botGroups = botGroups;
        _sharedBots = sharedBots;
        _channelRuntime = channelRuntime;
        _detachedWindows = detachedWindows;
        if (_detachedWindows is not null)
        {
            _onDetachedChanged = (_, _) => UiContext.Run(() =>
            {
                if (!_disposed) SyncDetachedStates();
            });
            _detachedWindows.Changed += _onDetachedChanged;
        }
        _sharedBots?.PropertyChanged += OnSharedBotsChanged;
        _sharedBots?.Hosts.CollectionChanged += OnGroupHostsChanged;
        SyncGroupHosts();

        _onBotsChanged = (_, e) =>
        {
            if (e.Kind != BotChangeKind.Files)
            {
                UiContext.Run(() =>
                {
                    if (!_disposed) Rebuild();
                });
            }
        };
        _bots.Changed += _onBotsChanged;

        if (_botGroups is not null)
        {
            _onBotGroupsChanged = (_, e) =>
            {
                // Messages-only updates do not change the sidebar group tree; Groups/Selection/Approvals handle previews, unread, and badges.
                if (e.Kind == BotGroupChangeKind.Messages)
                {
                    return;
                }
                UiContext.Run(() =>
                {
                    if (_disposed) return;
                    if (e.Kind is BotGroupChangeKind.Groups or BotGroupChangeKind.Approvals)
                    {
                        RebuildGroups(inPlaceIfUnchanged: true);
                    }
                    else
                    {
                        RebuildGroups(inPlaceIfUnchanged: true);
                        UpdateBotSelectionInPlace();
                    }
                });
            };
            _botGroups.Changed += _onBotGroupsChanged;
        }

        if (_activity is not null)
        {
            _onActivityChanged = (_, itemId) => UiContext.Run(() =>
            {
                if (_disposed || !IsBotChatItem(itemId)) return;
                RebuildBots();
            });
            _activity.Changed += _onActivityChanged;
        }

        if (_channelRuntime is not null)
        {
            _onChannelStatusChanged = _ => UiContext.Run(() =>
            {
                if (!_disposed) RebuildBots();
            });
            _channelRuntime.StatusChanged += _onChannelStatusChanged;
        }

        ArcLanguage.Changed += OnLanguageChanged;
        _onKeymapChanged = (_, _) => UiContext.Run(() =>
        {
            if (!_disposed) OnPropertyChanged(nameof(NewBotShortcutHint));
        });
        _keymap.Changed += _onKeymapChanged;

        RebuildTemplates();
        Rebuild();
    }

    private bool IsBotChatItem(string itemId)
    {
        if (string.IsNullOrEmpty(itemId)) return false;
        foreach (var bot in _bots.Bots)
        {
            foreach (var chat in bot.Chats)
            {
                if (string.Equals(chat.Id, itemId, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e) => UiContext.Run(() =>
    {
        if (_disposed) return;
        RebuildTemplates();
        Rebuild();
    });

    private void OnSharedBotsChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(Remote.SharedBotsViewModel.HasRemoteSelection)
            or nameof(Remote.SharedBotsViewModel.HasHosts) or nameof(Remote.SharedBotsViewModel.IsEmpty))
        {
            UiContext.Run(Rebuild);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _bots.Changed -= _onBotsChanged;
        if (_botGroups is not null && _onBotGroupsChanged is not null)
        {
            _botGroups.Changed -= _onBotGroupsChanged;
        }
        if (_activity is not null && _onActivityChanged is not null)
        {
            _activity.Changed -= _onActivityChanged;
        }
        if (_channelRuntime is not null && _onChannelStatusChanged is not null)
        {
            _channelRuntime.StatusChanged -= _onChannelStatusChanged;
        }
        if (_detachedWindows is not null && _onDetachedChanged is not null)
        {
            _detachedWindows.Changed -= _onDetachedChanged;
        }
        ArcLanguage.Changed -= OnLanguageChanged;
        _sharedBots?.PropertyChanged -= OnSharedBotsChanged;
        _sharedBots?.Hosts.CollectionChanged -= OnGroupHostsChanged;
        foreach (var host in _groupHosts) host.VisibleGroups.CollectionChanged -= OnVisibleGroupsChanged;
        _groupHosts.Clear();
        _keymap.Changed -= _onKeymapChanged;
    }

    public ObservableCollection<BotGroupTreeNodeViewModel> GroupNodes { get; } = [];
    public ObservableCollection<BotListSectionViewModel> BotSections { get; } = [];
    /// <summary>Collapse state per group label, kept across rebuilds (chat/status updates rebuild the tree constantly).</summary>
    private readonly Dictionary<string, bool> _sectionExpanded = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>All bot nodes flattened across sections, in display order.</summary>
    public IReadOnlyList<BotTreeNodeViewModel> BotNodes => [.. BotSections.SelectMany(s => s.Bots)];
    public ObservableCollection<IBotSidebarGroup> SidebarGroups { get; } = [];
    public bool HasSidebarGroups => SidebarGroups.Count > 0;
    public Remote.SharedBotsViewModel? SharedBots => _sharedBots;
    public bool ShowLocalHeading => HasBots && SharedBots?.HasHosts == true;
    public ObservableCollection<BotQuickTemplateViewModel> StarterTemplates { get; } = [];

    /// <summary>Raised when a Bot's home path should be copied to the clipboard.</summary>
    public event EventHandler<string>? CopyRequested;

    [ObservableProperty] public partial string SearchQuery { get; set; } = "";
    [ObservableProperty] public partial int BotCount { get; private set; }
    [ObservableProperty] public partial bool HasBots { get; private set; }
    [ObservableProperty] public partial bool HasGroups { get; private set; }
    [ObservableProperty] public partial bool HasAnyContent { get; private set; }
    [ObservableProperty] public partial bool IsEmpty { get; private set; }
    [ObservableProperty] public partial bool HasAnyChannelError { get; private set; }
    [ObservableProperty] public partial bool IsCalendarSelected { get; private set; }
    [ObservableProperty] public partial string CalendarTodayBadgeText { get; private set; } = "";
    [ObservableProperty] public partial bool HasCalendarTodayBadge { get; private set; }
    [ObservableProperty] public partial string CalendarAlertCountText { get; private set; } = "";
    [ObservableProperty] public partial bool HasCalendarAlert { get; private set; }

    [RelayCommand]
    private void OpenCalendar()
    {
        _sharedBots?.ClearRemoteSelection();
        _bots.OpenCalendar(null);
    }

    public bool ShowNewGroupButton => _botGroups is not null;
    public string NewBotShortcutHint => _keymap.Hint(AppCommand.NewBot);

    private void OnGroupHostsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) => UiContext.Run(() =>
    {
        SyncGroupHosts();
        RebuildSidebarGroups();
    });

    private void SyncGroupHosts()
    {
        var hosts = _sharedBots?.Hosts.ToArray() ?? [];
        foreach (var removed in _groupHosts.Where(h => !hosts.Contains(h)).ToArray())
        {
            removed.VisibleGroups.CollectionChanged -= OnVisibleGroupsChanged;
            _groupHosts.Remove(removed);
        }
        foreach (var host in hosts)
        {
            if (_groupHosts.Add(host)) host.VisibleGroups.CollectionChanged += OnVisibleGroupsChanged;
        }
    }

    private void OnVisibleGroupsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) => UiContext.Run(RebuildSidebarGroups);

    private void RebuildSidebarGroups()
    {
        var ordered = GroupNodes.Cast<IBotSidebarGroup>()
            .Concat(_sharedBots?.Hosts.SelectMany(h => h.VisibleGroups) ?? [])
            .OrderByDescending(g => g.SortAt)
            .ThenBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(g => g.SourceName, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
        for (var index = 0; index < ordered.Length; index++)
        {
            if (index < SidebarGroups.Count && ReferenceEquals(SidebarGroups[index], ordered[index])) continue;
            var previous = SidebarGroups.IndexOf(ordered[index]);
            if (previous >= 0) SidebarGroups.Move(previous, index);
            else SidebarGroups.Insert(index, ordered[index]);
        }
        while (SidebarGroups.Count > ordered.Length) SidebarGroups.RemoveAt(SidebarGroups.Count - 1);
        OnPropertyChanged(nameof(HasSidebarGroups));
    }

    partial void OnSearchQueryChanged(string value)
    {
        if (_sharedBots is not null) _sharedBots.SearchQuery = value;
        Rebuild();
    }

    [RelayCommand]
    private void BackToProjects() => _bots.SetBotMode(false);

    [RelayCommand]
    public Task NewBotAsync() => OpenNewBotDialogAsync(null);

    [RelayCommand]
    public async Task NewGroupAsync()
    {
        if (_sharedBots?.HasRemoteSelection == true)
        {
            await _sharedBots.NewGroupOnSelectedHostAsync();
            return;
        }
        await NewLocalGroupAsync();
    }

    [RelayCommand]
    public async Task NewLocalGroupAsync()
    {
        if (_botGroups is null)
        {
            return;
        }
        var options = new BotGroupSelectionOptions(_sharedBots?.GetLocalGroupMemberOptions()
            ?? _bots.Bots.Select(b => new BotGroupBotOption(b, "本机")).ToArray());
        if (!options.Members.Any(m => m.CanSelect))
        {
            await _dialogs.ConfirmAsync(
                AppLangResources.Get(AppLangResourceKind.BotGroupNoBotsTitle),
                AppLangResources.Get(AppLangResourceKind.BotGroupNoBotsBody),
                AppLangResources.Get(AppLangResourceKind.UpdateClose));
            return;
        }
        var result = await _dialogs.AskNewBotGroupAsync(options.Bots, options);
        if (result is null)
        {
            return;
        }
        try
        {
            options = new BotGroupSelectionOptions(_sharedBots?.GetLocalGroupMemberOptions()
                ?? _bots.Bots.Select(b => new BotGroupBotOption(b, "本机")).ToArray());
            _botGroups.CreateGroup(new CreateBotGroupRequest(
                result.Name,
                result.BotIds,
                result.ReplyMode,
                result.MaxHops,
                WorkingDirectory: result.WorkingDirectory,
                Members: options.BuildReferences(result.BotIds)));
            _sharedBots?.ClearRemoteSelection();
        }
        catch (InvalidOperationException e)
        {
            await _dialogs.ConfirmAsync("创建群聊", e.Message, AppLangResources.Get(AppLangResourceKind.UpdateClose));
        }
    }

    [RelayCommand]
    public async Task ImportBotFromLinkAsync()
    {
        var remoteHostId = _sharedBots?.SelectedRemoteHostId;
        var link = await _dialogs.AskNameAsync(
            AppLangResources.Get(AppLangResourceKind.BotImportFromLinkButton),
            AppLangResources.Get(AppLangResourceKind.BotImportLinkPlaceholder),
            null,
            AppLangResources.Get(AppLangResourceKind.BotImportConfirm));
        if (string.IsNullOrWhiteSpace(link)) return;
        if (!BotShareCodec.TryDecodeString(link, out var payload, out _) || payload is null)
        {
            await _dialogs.ConfirmAsync(
                AppLangResources.Get(AppLangResourceKind.BotImportTitle),
                AppLangResources.Get(AppLangResourceKind.BotImportInvalidBody),
                AppLangResources.Get(AppLangResourceKind.UpdateClose));
            return;
        }
        if (await _dialogs.ConfirmBotImportAsync(payload))
        {
            if (remoteHostId is not null) await _sharedBots!.ImportBotOnHostAsync(remoteHostId, link);
            else _bots.ImportBot(payload);
        }
    }

    public async Task OpenNewBotDialogAsync(string? templateId)
    {
        if (_sharedBots is not null)
        {
            await _sharedBots.ShowNewBotDialogAsync(templateId, _sharedBots.SelectedBot?.HostId ?? _sharedBots.SelectedGroup?.HostId);
            return;
        }
        var request = await _dialogs.AskNewBotAsync(templateId);
        if (request is not null) _bots.CreateBot(request);
    }

    private void RebuildTemplates()
    {
        StarterTemplates.Clear();
        var isZh = ArcLanguage.Current.ToString().StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        foreach (var tpl in BotCatalog.Templates.Where(t => t.Id != "blank"))
        {
            var label = NewBotDialogViewModel.TemplateLabel(tpl.Id);
            var desc = isZh ? tpl.DefaultSoulZh : tpl.DefaultSoulEn;
            StarterTemplates.Add(new BotQuickTemplateViewModel(
                tpl,
                label,
                desc,
                NewBotDialogViewModel.ParseIcon(tpl.IconName, LucideIconKind.Bot),
                SolidColorBrush.Parse(tpl.Color),
                OpenNewBotDialogAsync));
        }
    }

    public void Rebuild()
    {
        RebuildGroups(inPlaceIfUnchanged: false);
        RebuildBots();
    }

    private void RebuildGroups(bool inPlaceIfUnchanged)
    {
        var allGroups = _botGroups?.Groups ?? [];
        var all = _bots.Bots;
        HasGroups = allGroups.Count > 0;
        UpdateContentState();

        var query = SearchQuery.Trim();
        var activeGroupId = _sharedBots?.HasRemoteSelection == true ? null : _botGroups?.CurrentGroup?.Id;
        var activeThreadId = _botGroups?.CurrentThreadId;

        if (inPlaceIfUnchanged && _botGroups is not null && query.Length == 0 && GroupNodes.Count == allGroups.Count)
        {
            var canUpdateInPlace = true;
            for (var i = 0; i < allGroups.Count; i++)
            {
                var g = allGroups[i];
                var node = GroupNodes[i];
                if (!string.Equals(node.GroupId, g.Id, StringComparison.Ordinal)
                    || node.SortAt != (g.Latest?.At ?? g.CreatedAt)
                    || node.GroupRevision != g.Revision
                    || node.Rooms.Count != 1 + g.Threads.Count)
                {
                    canUpdateInPlace = false;
                    break;
                }
                for (var t = 0; t < g.Threads.Count; t++)
                {
                    if (!string.Equals(node.Rooms[t + 1].ThreadId, g.Threads[t].Id, StringComparison.Ordinal))
                    {
                        canUpdateInPlace = false;
                        break;
                    }
                }
                if (!canUpdateInPlace) break;
            }

            if (canUpdateInPlace)
            {
                for (var i = 0; i < allGroups.Count; i++)
                {
                    var group = allGroups[i];
                    var node = GroupNodes[i];
                    var isCurrentGroup = string.Equals(group.Id, activeGroupId, StringComparison.Ordinal);
                    var approvals = _botGroups.GetPendingApprovals(group.Id);
                    var mainPending = 0;
                    for (var a = 0; a < approvals.Count; a++)
                    {
                        if (string.IsNullOrWhiteSpace(approvals[a].ThreadId)) mainPending++;
                    }
                    node.Rooms[0].IsSelected = isCurrentGroup && string.IsNullOrWhiteSpace(activeThreadId);
                    node.Rooms[0].PendingApprovalCount = mainPending;
                    for (var t = 0; t < group.Threads.Count; t++)
                    {
                        var tid = group.Threads[t].Id;
                        var tp = 0;
                        for (var a = 0; a < approvals.Count; a++)
                        {
                            if (string.Equals(approvals[a].ThreadId, tid, StringComparison.Ordinal)) tp++;
                        }
                        node.Rooms[t + 1].IsSelected = isCurrentGroup && string.Equals(activeThreadId, tid, StringComparison.Ordinal);
                        node.Rooms[t + 1].PendingApprovalCount = tp;
                    }
                    node.PreviewText = FormatGroupPreview(group);
                    node.IsUnread = group.IsUnread;
                    node.IsCurrent = isCurrentGroup;
                    node.IsExpanded = group.IsExpanded;
                    node.PendingApprovalCount = approvals.Count;
                    node.IsWorking = _botGroups.IsGroupWorking(group.Id);
                }
                return;
            }
        }

        GroupNodes.Clear();
        if (_botGroups is not null)
        {
            var memberSource = new LocalBotGroupBotSource(_bots, _botGroups, _sharedBots, _icons);
            foreach (var group in allGroups)
            {
                var groupMatches = query.Length == 0
                    || group.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || group.Members.Any(m => (m.Source?.BotName ?? all.FirstOrDefault(b => b.Id == m.BotId)?.Name)?.Contains(query, StringComparison.OrdinalIgnoreCase) == true)
                    || (group.Latest?.Text.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false);

                var matchingThreads = group.Threads
                    .Where(t => groupMatches || (t.Title?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false))
                    .ToList();

                if (!groupMatches && matchingThreads.Count == 0)
                {
                    continue;
                }

                var isCurrentGroup = string.Equals(group.Id, activeGroupId, StringComparison.Ordinal);
                var allApprovals = _botGroups.GetPendingApprovals(group.Id);
                var rooms = new List<BotGroupRoomRowViewModel>(1 + matchingThreads.Count)
                {
                    new(
                        group.Id,
                        threadId: null,
                        title: AppLangResources.Get(AppLangResourceKind.BotGroupMainRoom),
                        isMainRoom: true,
                        isSelected: isCurrentGroup && string.IsNullOrWhiteSpace(activeThreadId),
                        pendingApprovalCount: allApprovals.Count(a => string.IsNullOrWhiteSpace(a.ThreadId)),
                        open: OpenGroupRoom,
                        openInNewWindow: _detachedWindows is not null ? r => _detachedWindows.OpenBotGroup(r.GroupId, r.ThreadId) : null,
                        isDetachedWindow: _detachedWindows?.IsDetached(Windows.DetachedWindowKeys.ForBotGroup(group.Id, null)) == true),
                };

                foreach (var thread in matchingThreads)
                {
                    var threadTitle = string.IsNullOrWhiteSpace(thread.Title)
                        ? AppLangResources.Get(AppLangResourceKind.BotGroupUntitledThread)
                        : thread.Title!;
                    rooms.Add(new BotGroupRoomRowViewModel(
                        group.Id,
                        thread.Id,
                        threadTitle,
                        isMainRoom: false,
                        isSelected: isCurrentGroup && string.Equals(activeThreadId, thread.Id, StringComparison.Ordinal),
                        pendingApprovalCount: allApprovals.Count(a => string.Equals(a.ThreadId, thread.Id, StringComparison.Ordinal)),
                        open: OpenGroupRoom,
                        delete: DeleteGroupThreadAsync,
                        openInNewWindow: _detachedWindows is not null ? r => _detachedWindows.OpenBotGroup(r.GroupId, r.ThreadId) : null,
                        isDetachedWindow: _detachedWindows?.IsDetached(Windows.DetachedWindowKeys.ForBotGroup(group.Id, thread.Id)) == true));
                }

                var preview = FormatGroupPreview(group);
                var totalPending = allApprovals.Count;
                var working = _botGroups.IsGroupWorking(group.Id);
                var avatars = BotGroupUiHelpers.BuildAvatarCluster(group, memberSource.Bots, memberSource, 4);

                GroupNodes.Add(new BotGroupTreeNodeViewModel(
                    group,
                    avatars,
                    preview,
                    isCurrent: isCurrentGroup,
                    isExpanded: query.Length > 0 || group.IsExpanded,
                    pendingApprovalCount: totalPending,
                    isWorking: working,
                    rooms: rooms,
                    toggle: OnToggleGroup,
                    newThread: OnCreateGroupThreadAsync,
                    manageMembers: OnManageGroupMembersAsync,
                    rename: RenameGroupAsync,
                    delete: DeleteGroupAsync,
                    openInNewWindow: _detachedWindows is not null ? n => _detachedWindows.OpenBotGroup(n.GroupId) : null));
            }
        }
        RebuildSidebarGroups();
    }

    private void UpdateCalendarBadges(IReadOnlyList<BotDefinition> all)
    {
        var now = DateTimeOffset.UtcNow;
        var tz = TimeZoneInfo.Local;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, tz).DateTime);
        var todayCount = 0;
        var alertCount = 0;
        foreach (var bot in all)
        {
            foreach (var item in bot.Items)
            {
                if (item.IsClosed) continue;
                var overdue = BotCalendarProjector.IsOverdue(item, now);
                if (overdue || item.Status == BotWorkItemStatus.NeedsYou)
                {
                    alertCount++;
                }
                if (item.HasScheduleDates)
                {
                    var (s, e) = BotCalendarProjector.ResolveEffectiveRange(item, now);
                    var sDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(s, tz).DateTime);
                    var eDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(e, tz).DateTime);
                    if ((today >= sDay && today <= eDay) || overdue)
                    {
                        todayCount++;
                    }
                }
            }
        }
        HasCalendarTodayBadge = todayCount > 0;
        CalendarTodayBadgeText = todayCount > 0
            ? AppLangResources.Format(AppLangResourceKind.BotCalendarTodayCount, todayCount)
            : "";
        HasCalendarAlert = alertCount > 0;
        CalendarAlertCountText = alertCount > 99 ? "99+" : alertCount.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private void UpdateBotSelectionInPlace()
    {
        var hasActiveGroup = _sharedBots?.HasRemoteSelection == true || !string.IsNullOrWhiteSpace(_botGroups?.CurrentGroup?.Id);
        var activeBotId = hasActiveGroup ? null : _bots.CurrentBot?.Id;
        var activeChatId = hasActiveGroup ? null : _bots.CurrentChat?.Id;
        foreach (var node in BotNodes)
        {
            node.IsCurrent = node.BotId == activeBotId;
            foreach (var chat in node.Chats)
            {
                // A chat delegated to another Bot is listed under the chat that delegated it, so selection follows the row's own Bot.
                chat.IsSelected = chat.BotId == activeBotId && chat.ChatId == activeChatId;
            }
        }
    }

    private void RebuildBots()
    {
        var all = _bots.Bots;
        BotCount = all.Count + (_sharedBots?.Bots.Count ?? 0);
        HasBots = all.Count > 0;
        OnPropertyChanged(nameof(ShowLocalHeading));
        UpdateContentState();

        var isCalendarActive = _bots.IsCalendarActive && _sharedBots?.HasRemoteSelection != true;
        IsCalendarSelected = isCalendarActive;
        UpdateCalendarBadges(all);

        var query = SearchQuery.Trim();
        var hasActiveGroup = _sharedBots?.HasRemoteSelection == true || !string.IsNullOrWhiteSpace(_botGroups?.CurrentGroup?.Id) || isCalendarActive;
        var activeBotId = hasActiveGroup ? null : _bots.CurrentBot?.Id;
        var activeChatId = hasActiveGroup ? null : _bots.CurrentChat?.Id;

        BotSections.Clear();
        HasAnyChannelError = _channelRuntime?.HasAnyBotChannelError() == true;
        List<BotTreeNodeViewModel> nodes = [with(capacity: all.Count)];

        // A chat delegated by another chat is listed under the chat that delegated it, even when a different Bot runs it:
        // that is where the user watched the delegation happen. Search stays flat so a match is never buried in a tree.
        var nesting = query.Length == 0;
        Dictionary<string, (BotDefinition Bot, BotChat Chat)> chatOwners = new(StringComparer.Ordinal);
        if (nesting)
        {
            foreach (var owner in all)
            {
                foreach (var chat in owner.Chats)
                {
                    if (chat.Kind != BotChatKind.GroupMember) chatOwners[chat.Id] = (owner, chat);
                }
            }
        }
        Dictionary<string, List<(BotDefinition Bot, BotChat Chat)>> delegatedChildren = new(StringComparer.Ordinal);
        if (nesting)
        {
            foreach (var (owner, chat) in chatOwners.Values)
            {
                if (chat.ParentChatId is not { } parentId || !chatOwners.ContainsKey(parentId)) continue;
                if (!delegatedChildren.TryGetValue(parentId, out var siblings))
                {
                    delegatedChildren[parentId] = siblings = [];
                }
                siblings.Add((owner, chat));
            }
        }

        foreach (var bot in all)
        {
            var botMatches = query.Length == 0 || bot.Name.Contains(query, StringComparison.OrdinalIgnoreCase);
            var orderedChats = bot.Chats
                .Where(c => c.Kind != BotChatKind.GroupMember)
                // Delegated chats are rendered under their parent below instead of at their owner's root.
                .Where(c => !nesting || c.ParentChatId is not { } parentId || !chatOwners.ContainsKey(parentId))
                .OrderBy(c => c.Kind switch
                {
                    BotChatKind.Home => 0,
                    BotChatKind.Channel => 1,
                    _ => 2,
                })
                .ThenByDescending(c => c.IsOpen)
                .ThenByDescending(c => c.LastActivityAt)
                .Where(c => botMatches
                    || c.DisplayTitle.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || (c.Subtitle?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false))
                .ToList();

            if (!botMatches && orderedChats.Count == 0)
            {
                continue;
            }

            var now = DateTimeOffset.UtcNow;
            var needs = bot.Items.Count(i => i.Status == BotWorkItemStatus.NeedsYou)
                + bot.Channels.Where(c => c.Enabled).Sum(c => c.Access.PendingRequests.Count(r => r.ExpiresAt > now));
            var working = bot.Items.Any(i => i.Status == BotWorkItemStatus.Working);
            // Count every chat of this Bot, including delegated ones listed under their caller, so badges stay truthful.
            foreach (var chat in bot.Chats.Where(c => c.Kind != BotChatKind.GroupMember))
            {
                if (chat.Status == BotChatStatus.NeedsYou || _activity?.Of(chat.Id) == ItemActivity.Waiting) needs++;
                if (chat.Status == BotChatStatus.Working || _activity?.Of(chat.Id) == ItemActivity.Working) working = true;
            }

            List<BotChatRowViewModel> chatVms = [with(capacity: orderedChats.Count)];
            var added = new HashSet<string>(StringComparer.Ordinal);

            void AddChat(BotDefinition owner, BotChat chat, int depth)
            {
                if (!added.Add(chat.Id)) return;
                var chatWorking = chat.Status == BotChatStatus.Working
                    || (_activity is not null && _activity.Of(chat.Id) == ItemActivity.Working);
                var chatNeeds = chat.Status == BotChatStatus.NeedsYou
                    || (_activity is not null && _activity.Of(chat.Id) == ItemActivity.Waiting);
                chatVms.Add(new BotChatRowViewModel(
                    owner,
                    chat,
                    isSelected: owner.Id == activeBotId && chat.Id == activeChatId,
                    isWorking: chatWorking,
                    needsInput: chatNeeds,
                    open: row =>
                    {
                        if (_detachedWindows?.FocusIfOpen(Windows.DetachedWindowKeys.ForItem(row.ChatId)) == true)
                        {
                            return;
                        }
                        _sharedBots?.ClearRemoteSelection();
                        _bots.OpenChat(row.BotId, row.ChatId);
                    },
                    rename: RenameChatAsync,
                    close: row => _bots.CloseChat(row.BotId, row.ChatId),
                    delete: row => _bots.DeleteChat(row.BotId, row.ChatId),
                    commitRename: (row, title) => _bots.RenameChat(row.BotId, row.ChatId, title),
                    openInNewWindow: _detachedWindows is not null ? row => _detachedWindows.OpenBotItem(row.BotId, row.ChatId) : null,
                    isDetachedWindow: _detachedWindows?.IsDetached(Windows.DetachedWindowKeys.ForItem(chat.Id)) == true,
                    depth: depth,
                    runsInBotName: depth > 0 && !string.Equals(owner.Id, bot.Id, StringComparison.Ordinal) ? owner.Name : null));
                if (delegatedChildren.TryGetValue(chat.Id, out var children))
                {
                    foreach (var (childBot, child) in children.OrderByDescending(k => k.Chat.LastActivityAt))
                    {
                        AddChat(childBot, child, depth + 1);
                    }
                }
            }

            foreach (var chat in orderedChats)
            {
                AddChat(bot, chat, 0);
            }

            var expanded = query.Length > 0 || bot.IsExpanded;
            nodes.Add(new BotTreeNodeViewModel(
                bot,
                isCurrent: bot.Id == activeBotId,
                isExpanded: expanded,
                needsCount: needs,
                isWorking: working,
                chats: chatVms,
                toggle: OnToggleBot,
                newChat: node => _bots.CreateChat(node.BotId),
                openSettings: OnOpenSettings,
                copyPath: OnCopyPath,
                toggleUnread: node => _bots.SetBotUnread(node.BotId, !node.IsUnread),
                editSoul: OnEditSoul,
                revealFolder: OnRevealFolder,
                togglePause: node => _bots.SetBotPaused(node.BotId, !node.IsPaused),
                rename: RenameBotAsync,
                delete: DeleteBotAsync,
                avatarImage: _icons?.Load(bot.Image),
                hasChannelError: _channelRuntime?.HasAnyChannelError(bot.Id) == true));
        }

        // Ungrouped bots stay on top (matching the flat list when no bot has a group);
        // grouped bots follow under one collapsible header per group label, in first-encounter order.
        // Search forces sections open so matches stay visible; otherwise the remembered state applies.
        var searching = query.Length > 0;
        var ungrouped = nodes.Where(n => n.Group is null).ToList();
        var grouped = nodes.Where(n => n.Group is not null).ToList();
        if (grouped.Count == 0)
        {
            BotSections.Add(new BotListSectionViewModel(null, nodes, isExpanded: true));
            return;
        }
        if (ungrouped.Count > 0)
        {
            BotSections.Add(new BotListSectionViewModel(null, ungrouped, isExpanded: true));
        }
        foreach (var section in grouped.GroupBy(n => n.Group!, StringComparer.OrdinalIgnoreCase))
        {
            var isExpanded = searching
                || !_sectionExpanded.TryGetValue(section.Key, out var remembered)
                || remembered;
            BotSections.Add(new BotListSectionViewModel(section.Key, section.ToList(), isExpanded, OnToggleSection));
        }
    }

    private void OnToggleSection(BotListSectionViewModel section)
    {
        if (section.Group is null) return;
        var next = !section.IsExpanded;
        section.IsExpanded = next;
        _sectionExpanded[section.Group] = next;
    }

    [RelayCommand]
    public async Task NewCategoryAsync()
    {
        if (_bots.Bots.Count == 0)
        {
            await _dialogs.ConfirmAsync(
                AppLangResources.Get(AppLangResourceKind.BotGroupNoBotsTitle),
                AppLangResources.Get(AppLangResourceKind.BotGroupNoBotsBody),
                AppLangResources.Get(AppLangResourceKind.UpdateClose));
            return;
        }
        var result = await _dialogs.AskNewBotCategoryAsync(_bots.Bots);
        if (result is null)
        {
            return;
        }
        foreach (var botId in result.BotIds)
        {
            _bots.UpdateBotSettings(botId, b => b.Group = result.Name);
        }
    }

    private void UpdateContentState()
    {
        HasAnyContent = HasBots || HasGroups || _sharedBots?.HasHosts == true;
        IsEmpty = !HasAnyContent;
    }

    private static string FormatGroupPreview(BotGroupDefinition group)
    {
        if (group.Latest is { } latest && !string.IsNullOrWhiteSpace(latest.Text))
        {
            return string.IsNullOrWhiteSpace(latest.AuthorName)
                ? latest.Text
                : $"{latest.AuthorName}: {latest.Text}";
        }
        return AppLangResources.Format(AppLangResourceKind.BotGroupMemberCount, group.Members.Count);
    }

    private void OnToggleGroup(BotGroupTreeNodeViewModel node)
    {
        _sharedBots?.ClearRemoteSelection();
        if (_botGroups is null)
        {
            return;
        }
        if (!string.Equals(_botGroups.CurrentGroup?.Id, node.GroupId, StringComparison.Ordinal))
        {
            if (_detachedWindows?.FocusIfOpen(Windows.DetachedWindowKeys.ForBotGroup(node.GroupId, null)) == true)
            {
                if (!node.IsExpanded)
                {
                    _botGroups.SetGroupExpanded(node.GroupId, true);
                }
                return;
            }
            _botGroups.SelectGroup(node.GroupId);
            if (!node.IsExpanded)
            {
                _botGroups.SetGroupExpanded(node.GroupId, true);
            }
            return;
        }
        _botGroups.SetGroupExpanded(node.GroupId, !node.IsExpanded);
    }

    private void OpenGroupRoom(BotGroupRoomRowViewModel row)
    {
        if (_detachedWindows?.FocusIfOpen(Windows.DetachedWindowKeys.ForBotGroup(row.GroupId, row.ThreadId)) == true)
        {
            return;
        }
        _sharedBots?.ClearRemoteSelection();
        _botGroups?.SelectGroup(row.GroupId, row.ThreadId);
    }

    private void SyncDetachedStates()
    {
        if (_detachedWindows is null) return;
        foreach (var node in BotNodes)
        {
            foreach (var chat in node.Chats)
            {
                chat.IsDetachedWindow = _detachedWindows.IsDetached(Windows.DetachedWindowKeys.ForItem(chat.ChatId));
            }
        }
        foreach (var group in GroupNodes)
        {
            foreach (var room in group.Rooms)
            {
                room.IsDetachedWindow = _detachedWindows.IsDetached(Windows.DetachedWindowKeys.ForBotGroup(room.GroupId, room.ThreadId));
            }
        }
    }

    private async Task OnCreateGroupThreadAsync(BotGroupTreeNodeViewModel node)
    {
        if (_botGroups is null)
        {
            return;
        }
        await _botGroups.CreateThreadAsync(node.GroupId);
    }

    private async Task OnManageGroupMembersAsync(BotGroupTreeNodeViewModel node)
    {
        if (_botGroups is null || _botGroups.FindGroup(node.GroupId) is not { } group)
        {
            return;
        }
        var options = new BotGroupSelectionOptions(_sharedBots?.GetLocalGroupMemberOptions(group)
            ?? _bots.Bots.Select(b => new BotGroupBotOption(b, "本机")).ToArray(), group);
        var result = await _dialogs.AskEditBotGroupAsync(group, options.Bots, options);
        if (result is null)
        {
            return;
        }
        try
        {
            options = new BotGroupSelectionOptions(_sharedBots?.GetLocalGroupMemberOptions(group)
                ?? _bots.Bots.Select(b => new BotGroupBotOption(b, "本机")).ToArray(), group);
            await _botGroups.UpdateGroupAsync(new UpdateBotGroupRequest(
                group.Id,
                group.Revision,
                result.Name,
                result.BotIds,
                result.ReplyMode,
                result.MaxHops,
                WorkingDirectory: result.WorkingDirectory, UpdateWorkingDirectory: true,
                Members: options.BuildReferences(result.BotIds)));
        }
        catch (InvalidOperationException e)
        {
            await _dialogs.ConfirmAsync("管理群成员", e.Message, AppLangResources.Get(AppLangResourceKind.UpdateClose));
        }
    }

    private async Task RenameGroupAsync(BotGroupTreeNodeViewModel node)
    {
        if (_botGroups is null || _botGroups.FindGroup(node.GroupId) is not { } group)
        {
            return;
        }
        var name = await _dialogs.AskNameAsync(
            AppLangResources.Get(AppLangResourceKind.BotGroupRenameTitle),
            AppLangResources.Get(AppLangResourceKind.BotGroupDialogNameLabel),
            group.Name,
            AppLangResources.Get(AppLangResourceKind.Save));
        if (!string.IsNullOrWhiteSpace(name))
        {
            await _botGroups.UpdateGroupAsync(new UpdateBotGroupRequest(group.Id, group.Revision, Name: name));
        }
    }

    private async Task DeleteGroupAsync(BotGroupTreeNodeViewModel node)
    {
        if (_botGroups is null)
        {
            return;
        }
        var ok = await _dialogs.ConfirmAsync(
            AppLangResources.Format(AppLangResourceKind.BotGroupDeleteConfirmTitle, node.Name),
            AppLangResources.Get(AppLangResourceKind.BotGroupDeleteConfirmBody),
            AppLangResources.Get(AppLangResourceKind.BotGroupMenuDelete),
            isDanger: true);
        if (ok)
        {
            await _botGroups.DeleteGroupAsync(node.GroupId);
        }
    }

    private async Task DeleteGroupThreadAsync(BotGroupRoomRowViewModel row)
    {
        if (_botGroups is null || string.IsNullOrWhiteSpace(row.ThreadId))
        {
            return;
        }
        var hasMessages = false;
        try
        {
            hasMessages = _botGroups.ReadRoom(row.GroupId, row.ThreadId, limit: 1).Messages.Count > 0;
        }
        catch (InvalidOperationException)
        {
            return;
        }
        if (hasMessages)
        {
            var ok = await _dialogs.ConfirmAsync(
                AppLangResources.Format(AppLangResourceKind.BotGroupThreadDeleteConfirmTitle, row.Title),
                AppLangResources.Get(AppLangResourceKind.BotGroupThreadDeleteConfirmBody),
                AppLangResources.Get(AppLangResourceKind.BotGroupMenuDeleteThread),
                isDanger: true);
            if (!ok)
            {
                return;
            }
        }
        await _botGroups.DeleteThreadAsync(row.GroupId, row.ThreadId);
    }

    private void OnToggleBot(BotTreeNodeViewModel node)
    {
        _sharedBots?.ClearRemoteSelection();
        if (_bots.CurrentBot?.Id != node.BotId)
        {
            _bots.SelectBot(node.BotId);
            if (!node.IsExpanded)
            {
                _bots.SetBotExpanded(node.BotId, true);
            }
            return;
        }
        _bots.SetBotExpanded(node.BotId, !node.IsExpanded);
    }

    private void OnOpenSettings(BotTreeNodeViewModel node)
    {
        _sharedBots?.ClearRemoteSelection();
        _bots.SelectBot(node.BotId);
        WeakReferenceMessenger.Default.Send(new OpenBotSettingsRequested(node.BotId));
    }

    private void OnCopyPath(BotTreeNodeViewModel node)
    {
        var bot = _bots.Bots.FirstOrDefault(b => b.Id == node.BotId);
        if (bot is null) return;
        var path = _bots.Home.EnsureHome(bot);
        CopyRequested?.Invoke(this, path);
    }

    private void OnEditSoul(BotTreeNodeViewModel node)
    {
        var bot = _bots.Bots.FirstOrDefault(b => b.Id == node.BotId);
        if (bot is null) return;
        _bots.Home.EnsureHome(bot);
        _bots.OpenFile(bot.Id, _bots.Home.GetSoulPath(bot));
    }

    private void OnRevealFolder(BotTreeNodeViewModel node)
    {
        var bot = _bots.Bots.FirstOrDefault(b => b.Id == node.BotId);
        if (bot is null) return;
        var path = _bots.Home.EnsureHome(bot);
        _files.Reveal(path);
    }

    private async Task RenameBotAsync(BotTreeNodeViewModel node)
    {
        var name = await _dialogs.AskNameAsync(
            AppLangResources.Get(AppLangResourceKind.BotRenameTitle),
            AppLangResources.Get(AppLangResourceKind.BotDialogNameLabel),
            node.Name,
            AppLangResources.Get(AppLangResourceKind.Save));
        if (!string.IsNullOrWhiteSpace(name))
        {
            _bots.RenameBot(node.BotId, name);
        }
    }

    private async Task DeleteBotAsync(BotTreeNodeViewModel node)
    {
        var ok = await _dialogs.ConfirmAsync(
            AppLangResources.Format(AppLangResourceKind.BotDeleteConfirmTitle, node.Name),
            AppLangResources.Get(AppLangResourceKind.BotDeleteConfirmBody),
            AppLangResources.Get(AppLangResourceKind.BotMenuDelete),
            isDanger: true);
        if (ok)
        {
            var bot = _bots.Bots.FirstOrDefault(b => b.Id == node.BotId);
            var channels = bot?.Channels.ToArray() ?? [];
            _bots.DeleteBot(node.BotId);
            if (_channelRuntime is not null)
            {
                foreach (var ch in channels)
                {
                    await _channelRuntime.CleanupBindingAsync(ch.Id, ch.ProviderId);
                }
            }
        }
    }

    private async Task RenameChatAsync(BotChatRowViewModel row)
    {
        var name = await _dialogs.AskNameAsync(
            AppLangResources.Get(AppLangResourceKind.BotChatRenameTitle),
            AppLangResources.Get(AppLangResourceKind.BotDialogNameLabel),
            row.Title,
            AppLangResources.Get(AppLangResourceKind.Save));
        if (name is not null)
        {
            _bots.RenameChat(row.BotId, row.ChatId, name);
        }
    }
}
