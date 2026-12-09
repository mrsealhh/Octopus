using Avalonia.Media;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Acp.Protocol;
using Octopus.App.Activity;
using Octopus.App.AgentGui;
using Octopus.App.Bots.Groups;
using Octopus.App.Common;
using Octopus.App.Localization;
using TKCode.Arc.Icons.Lucide;

namespace Octopus.App.Windows;

public enum DetachedSessionKind
{
    ProjectAgent,
    ProjectTerminal,
    ProjectFile,
    ProjectPlugin,
    ProjectWebPreview,
    BotChat,
    BotFile,
    BotGroup,
}

/// <summary>
/// View model for a standalone <see cref="DetachedSessionWindow"/> and its collapsed Floating Mini Capsule mode.
/// Tracks title, icon/avatar, live working/approval status, pin/topmost state, right drawer state, and inline quick approval.
/// </summary>
public sealed partial class DetachedSessionWindowViewModel : ObservableObject, IDisposable
{
    private readonly IItemActivityService? _activity;
    private readonly string? _activityItemId;
    private readonly AgentGuiTabViewModel? _agentModel;
    private readonly IBotGroupService? _botGroups;
    private readonly string? _groupId;
    private readonly Func<string?>? _getGroupThreadId;
    private bool _disposed;

    public DetachedSessionWindowViewModel(
        string key,
        DetachedSessionKind kind,
        string title,
        string? subtitle,
        double leftInset,
        bool showsCaptionButtons,
        bool hasRightPanel,
        string? agentId = null,
        IBrush? avatarBrush = null,
        string? avatarInitial = null,
        Bitmap? avatarImage = null,
        LucideIconKind? avatarIcon = null,
        IItemActivityService? activity = null,
        string? activityItemId = null,
        AgentGuiTabViewModel? agentModel = null,
        IBotGroupService? botGroups = null,
        string? groupId = null,
        Func<string?>? getGroupThreadId = null)
    {
        Key = key;
        Kind = kind;
        Title = title;
        Subtitle = subtitle ?? "";
        LeftInset = leftInset;
        ShowsCaptionButtons = showsCaptionButtons;
        HasRightPanel = hasRightPanel;
        AgentId = agentId;
        AvatarBrush = avatarBrush ?? Brushes.SlateBlue;
        AvatarInitial = avatarInitial ?? (title.Length > 0 ? title[..1].ToUpperInvariant() : "O");
        AvatarImage = avatarImage;
        AvatarIcon = avatarIcon ?? ResolveDefaultIcon(kind);

        _activity = activity;
        _activityItemId = activityItemId;
        _agentModel = agentModel;
        _botGroups = botGroups;
        _groupId = groupId;
        _getGroupThreadId = getGroupThreadId;

        if (_activity is not null && !string.IsNullOrEmpty(_activityItemId))
        {
            _activity.Changed += OnActivityChanged;
        }
        if (_agentModel is not null)
        {
            _agentModel.PermissionApprovalAdded += OnAgentApprovalAdded;
            _agentModel.PropertyChanged += OnAgentModelPropertyChanged;
        }
        if (_botGroups is not null && !string.IsNullOrEmpty(_groupId))
        {
            _botGroups.Changed += OnBotGroupsChanged;
        }

        RefreshLiveState();
    }

    public string Key { get; }
    public DetachedSessionKind Kind { get; }
    public double LeftInset { get; }
    public bool ShowsCaptionButtons { get; }
    public bool HasRightPanel { get; }

    public string? AgentId { get; }
    public IBrush AvatarBrush { get; }
    public string AvatarInitial { get; }
    public Bitmap? AvatarImage { get; }
    public LucideIconKind AvatarIcon { get; }

    public bool ShowAgentIcon => Kind == DetachedSessionKind.ProjectAgent && !string.IsNullOrWhiteSpace(AgentId);
    public bool ShowBotAvatar => Kind is DetachedSessionKind.BotChat or DetachedSessionKind.BotFile or DetachedSessionKind.BotGroup;
    public bool ShowBotAvatarImage => ShowBotAvatar && AvatarImage is not null;
    public bool ShowBotAvatarIcon => ShowBotAvatar && AvatarImage is null && Kind == DetachedSessionKind.BotGroup;
    public bool ShowBotAvatarInitial => ShowBotAvatar && AvatarImage is null && Kind != DetachedSessionKind.BotGroup;
    public bool ShowKindIcon => !ShowAgentIcon && !ShowBotAvatar;

    [ObservableProperty] public partial string Title { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSubtitle), nameof(CapsuleStatusLine))]
    public partial string Subtitle { get; set; }

    public bool HasSubtitle => !string.IsNullOrWhiteSpace(Subtitle);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PinTooltip), nameof(PinIconKind))]
    public partial bool IsPinned { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNormalMode))]
    public partial bool IsMiniCapsule { get; set; }

    public bool IsNormalMode => !IsMiniCapsule;

    [ObservableProperty] public partial bool IsRightPanelOpen { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CapsuleStatusLine), nameof(ShowCapsulePulse))]
    public partial bool IsWorking { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CapsuleStatusLine), nameof(ShowCapsulePulse))]
    public partial bool IsWaitingApproval { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CapsuleStatusLine))]
    public partial bool HasError { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CapsuleStatusLine))]
    public partial bool IsDone { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CapsuleStatusLine))]
    public partial bool HasPendingApproval { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CapsuleStatusLine))]
    public partial string? PendingApprovalSummary { get; private set; }

    public bool ShowCapsulePulse => IsWorking && !IsWaitingApproval;

    public string PinTooltip => AppLangResources.Get(IsPinned ? AppLangResourceKind.DetachedUnpinWindowTip : AppLangResourceKind.DetachedPinWindowTip);
    public LucideIconKind PinIconKind => IsPinned ? LucideIconKind.PinOff : LucideIconKind.Pin;

    public string CapsuleStatusLine
    {
        get
        {
            if (HasPendingApproval && !string.IsNullOrWhiteSpace(PendingApprovalSummary))
            {
                return PendingApprovalSummary;
            }
            if (IsWaitingApproval)
            {
                return AppLangResources.Get(AppLangResourceKind.DetachedWaitingApproval);
            }
            if (IsWorking)
            {
                return AppLangResources.Get(AppLangResourceKind.DetachedWorking);
            }
            return Subtitle;
        }
    }

    public event EventHandler? CloseRequested;
    public event EventHandler<bool>? PinChanged;
    public event EventHandler<bool>? MiniCapsuleChanged;
    public event EventHandler<bool>? RightPanelChanged;

    [RelayCommand]
    private void TogglePin()
    {
        IsPinned = !IsPinned;
        PinChanged?.Invoke(this, IsPinned);
    }

    [RelayCommand]
    private void ToggleMiniCapsule()
    {
        IsMiniCapsule = !IsMiniCapsule;
        MiniCapsuleChanged?.Invoke(this, IsMiniCapsule);
    }

    [RelayCommand]
    private void ExpandFromCapsule()
    {
        if (!IsMiniCapsule) return;
        IsMiniCapsule = false;
        MiniCapsuleChanged?.Invoke(this, false);
    }

    [RelayCommand]
    private void ToggleRightPanel()
    {
        if (!HasRightPanel) return;
        IsRightPanelOpen = !IsRightPanelOpen;
        RightPanelChanged?.Invoke(this, IsRightPanelOpen);
    }

    [RelayCommand]
    private void CloseWindow() => CloseRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private void QuickApprove()
    {
        if (_agentModel is not null)
        {
            var pending = _agentModel.PendingApprovals.FirstOrDefault(a => !a.IsResolved);
            if (pending is not null && FindAllowOptionId(pending.Options) is { } optionId)
            {
                pending.TryRespond(optionId);
                RefreshLiveState();
                return;
            }
        }
        if (_botGroups is not null && !string.IsNullOrEmpty(_groupId))
        {
            var threadId = _getGroupThreadId?.Invoke();
            var pending = _botGroups.GetPendingApprovals(_groupId, threadId).FirstOrDefault()
                ?? _botGroups.GetPendingApprovals(_groupId).FirstOrDefault();
            if (pending is not null && FindAllowOptionId(pending.Options) is { } optionId)
            {
                _botGroups.RespondApproval(pending.ApprovalId, optionId);
                RefreshLiveState();
            }
        }
    }

    internal static string? FindAllowOptionId(IReadOnlyList<AcpPermissionOption> options)
    {
        if (options.Count == 0) return null;
        var allowOnce = options.FirstOrDefault(o => string.Equals(o.Kind, "allow_once", StringComparison.OrdinalIgnoreCase));
        if (allowOnce is not null) return allowOnce.OptionId;
        var anyAllow = options.FirstOrDefault(o => o.Kind.StartsWith("allow", StringComparison.OrdinalIgnoreCase));
        return anyAllow?.OptionId;
    }

    public void RefreshLiveState()
    {
        if (_disposed) return;

        var working = false;
        var waiting = false;
        var error = false;
        var done = false;
        var hasApproval = false;
        string? approvalSummary = null;

        if (_activity is not null && !string.IsNullOrEmpty(_activityItemId))
        {
            var status = _activity.Of(_activityItemId);
            working = status == ItemActivity.Working;
            waiting = status == ItemActivity.Waiting;
            error = status == ItemActivity.Error;
            done = status == ItemActivity.Done;
        }

        if (_agentModel is not null)
        {
            var pending = _agentModel.PendingApprovals.FirstOrDefault(a => !a.IsResolved);
            if (pending is not null && FindAllowOptionId(pending.Options) is not null)
            {
                hasApproval = true;
                waiting = true;
                approvalSummary = string.IsNullOrWhiteSpace(pending.Title)
                    ? AppLangResources.Get(AppLangResourceKind.DetachedWaitingApproval)
                    : pending.Title;
            }
            if (_agentModel.IsBusy)
            {
                working = true;
            }
        }

        if (_botGroups is not null && !string.IsNullOrEmpty(_groupId))
        {
            var threadId = _getGroupThreadId?.Invoke();
            working = _botGroups.IsGroupWorking(_groupId);
            var pending = _botGroups.GetPendingApprovals(_groupId, threadId).FirstOrDefault()
                ?? _botGroups.GetPendingApprovals(_groupId).FirstOrDefault();
            if (pending is not null && FindAllowOptionId(pending.Options) is not null)
            {
                hasApproval = true;
                waiting = true;
                approvalSummary = string.IsNullOrWhiteSpace(pending.Title)
                    ? $"{pending.BotName}: {AppLangResources.Get(AppLangResourceKind.DetachedWaitingApproval)}"
                    : $"{pending.BotName}: {pending.Title}";
            }
        }

        IsWorking = working;
        IsWaitingApproval = waiting;
        HasError = error;
        IsDone = done && !working && !waiting && !error;
        HasPendingApproval = hasApproval;
        PendingApprovalSummary = approvalSummary;
    }

    private void OnActivityChanged(object? sender, string itemId)
    {
        if (!string.Equals(itemId, _activityItemId, StringComparison.Ordinal)) return;
        UiContext.Run(RefreshLiveState);
    }

    private void OnAgentApprovalAdded(AgentGuiPendingApproval approval) => UiContext.Run(RefreshLiveState);

    private void OnAgentModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AgentGuiTabViewModel.IsBusy) or nameof(AgentGuiTabViewModel.StatusText))
        {
            UiContext.Run(RefreshLiveState);
        }
    }

    private void OnBotGroupsChanged(object? sender, BotGroupChangedEventArgs e)
    {
        if (e.GroupId is not null && !string.Equals(e.GroupId, _groupId, StringComparison.Ordinal)) return;
        UiContext.Run(() =>
        {
            if (_disposed) return;
            if (_botGroups?.FindGroup(_groupId!) is { } group)
            {
                var threadId = _getGroupThreadId?.Invoke();
                var thread = string.IsNullOrWhiteSpace(threadId)
                    ? null
                    : group.Threads.FirstOrDefault(t => string.Equals(t.Id, threadId, StringComparison.Ordinal));
                Title = thread is null ? group.Name : $"{group.Name} · #{thread.Title}";
            }
            RefreshLiveState();
        });
    }

    private static LucideIconKind ResolveDefaultIcon(DetachedSessionKind kind) => kind switch
    {
        DetachedSessionKind.ProjectTerminal => LucideIconKind.SquareTerminal,
        DetachedSessionKind.ProjectFile => LucideIconKind.FileText,
        DetachedSessionKind.ProjectPlugin => LucideIconKind.LayoutGrid,
        DetachedSessionKind.ProjectWebPreview => LucideIconKind.Globe,
        DetachedSessionKind.BotFile => LucideIconKind.FileText,
        DetachedSessionKind.BotGroup => LucideIconKind.MessagesSquare,
        DetachedSessionKind.BotChat => LucideIconKind.Bot,
        _ => LucideIconKind.Sparkles,
    };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_activity is not null && !string.IsNullOrEmpty(_activityItemId))
        {
            _activity.Changed -= OnActivityChanged;
        }
        if (_agentModel is not null)
        {
            _agentModel.PermissionApprovalAdded -= OnAgentApprovalAdded;
            _agentModel.PropertyChanged -= OnAgentModelPropertyChanged;
        }
        if (_botGroups is not null && !string.IsNullOrEmpty(_groupId))
        {
            _botGroups.Changed -= OnBotGroupsChanged;
        }
    }
}
