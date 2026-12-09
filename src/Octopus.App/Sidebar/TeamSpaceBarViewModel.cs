using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.Common;
using Octopus.App.Remote;
using Octopus.App.Services;
using Octopus.Core.Projects;
using Octopus.Remote.Client;
using TKCode.Arc;
using TKCode.Arc.Localization;

namespace Octopus.App.Sidebar;

/// <summary>One selectable team entry inside the Personal / Team Space switcher flyout.</summary>
public sealed partial class TeamSpaceOptionViewModel(
    TeamSummary team,
    bool isSelected,
    Func<string, Task> select) : ObservableObject
{
    public TeamSummary Team { get; } = team;
    public string Id => Team.Id;
    public string Name => Team.Name;
    public string RoleLabel => string.IsNullOrWhiteSpace(Team.RoleName) ? Team.RoleKey : Team.RoleName;
    public bool HasRole => !string.IsNullOrWhiteSpace(RoleLabel);
    public string SubscriptionLabel => TeamSpaceBarViewModel.FormatSubscriptionStatus(Team.SubscriptionStatus);
    public bool HasSubscription => !string.IsNullOrWhiteSpace(SubscriptionLabel);
    public BadgeTone SubscriptionTone => TeamSpaceBarViewModel.ResolveSubscriptionTone(Team.SubscriptionStatus, usableOverride: null);
    public bool IsSelected { get; } = isSelected;

    [RelayCommand]
    private Task SelectAsync() => select(Id);
}

/// <summary>One shared team cloud machine row displayed in the sidebar when a Team space is active.</summary>
public sealed partial class TeamCloudMachineRowViewModel(
    TeamCloudMachineInfo machine,
    bool isConnected,
    bool isConnecting,
    string? revokedReason,
    string? liveAccessLevel,
    Func<TeamCloudMachineInfo, Task> connect,
    Func<TeamCloudMachineInfo, Task> disconnect,
    Action<TeamCloudMachineInfo> focusHost) : ObservableObject
{
    public TeamCloudMachineInfo Machine { get; } = machine;
    public string Id => Machine.Id;
    public string Name => Machine.Name;
    public bool IsOnline => Machine.Online || IsConnected;
    public bool IsConnected { get; } = isConnected;
    public bool IsConnecting { get; } = isConnecting;
    public bool IsOnlineDot => IsOnline && !IsConnecting;
    public bool IsOffline => !IsOnline && !IsConnecting;
    public bool IsRevoked => !string.IsNullOrWhiteSpace(RevokedReason);
    public string? RevokedReason { get; } = revokedReason;
    public string EffectiveAccessLevel => string.IsNullOrWhiteSpace(liveAccessLevel) ? Machine.EffectiveAccessLevel : liveAccessLevel!;
    public bool CanConnect => !IsConnected && !IsConnecting && !IsRevoked;
    public bool CanDisconnect => IsConnected;

    public string AccessLevelBadge => EffectiveAccessLevel.ToLowerInvariant() switch
    {
        "maintainer" => "Maintainer",
        "operator" => "Operator",
        "viewer" => "Viewer",
        _ => EffectiveAccessLevel,
    };

    public BadgeTone AccessLevelTone => EffectiveAccessLevel.ToLowerInvariant() switch
    {
        "maintainer" => BadgeTone.Success,
        "operator" => BadgeTone.Info,
        _ => BadgeTone.Neutral,
    };

    public string StatusSubtitle
    {
        get
        {
            var isZh = TeamSpaceBarViewModel.IsZh();
            if (IsRevoked) return isZh ? "访问权限已撤销" : "Access revoked";
            if (IsConnecting) return isZh ? "连接中…" : "Connecting…";
            if (IsConnected) return isZh ? "已连接 · 点击查看项目" : "Connected · Click to open";
            if (Machine.Online) return isZh ? "在线" : "Online";
            return string.IsNullOrWhiteSpace(Machine.State)
                ? (isZh ? "离线" : "Offline")
                : Machine.State;
        }
    }

    public string ConnectLabel => TeamSpaceBarViewModel.IsZh() ? "连接" : "Connect";
    public string DisconnectLabel => TeamSpaceBarViewModel.IsZh() ? "断开" : "Disconnect";

    [RelayCommand]
    private Task ActivateAsync()
    {
        if (IsConnected)
        {
            focusHost(Machine);
            return Task.CompletedTask;
        }
        return CanConnect ? connect(Machine) : Task.CompletedTask;
    }

    [RelayCommand]
    private Task ConnectAsync() => CanConnect ? connect(Machine) : Task.CompletedTask;

    [RelayCommand]
    private Task DisconnectAsync() => CanDisconnect ? disconnect(Machine) : Task.CompletedTask;
}

/// <summary>
/// Sidebar Personal / Team space context switcher + Team Shared Cloud Machines section.
/// Displays the active space (Personal or Team name), member role badge, subscription status badge,
/// and clickable shared cloud machines with live online state and Viewer/Operator/Maintainer badges.
/// </summary>
public sealed partial class TeamSpaceBarViewModel : ObservableObject, IDisposable
{
    private readonly TeamSyncService _teamSync;
    private readonly IProjectService? _projects;
    private readonly RemoteProjects? _remoteProjects;
    private readonly RemoteClientRuntime? _remoteRuntime;
    private bool _disposed;

    public TeamSpaceBarViewModel(
        TeamSyncService teamSync,
        IProjectService? projects = null,
        RemoteProjects? remoteProjects = null,
        RemoteClientRuntime? remoteRuntime = null)
    {
        _teamSync = teamSync ?? throw new ArgumentNullException(nameof(teamSync));
        _projects = projects;
        _remoteProjects = remoteProjects;
        _remoteRuntime = remoteRuntime;

        _teamSync.Changed += OnTeamSyncChanged;
        _remoteRuntime?.StateChanged += OnRemoteStateChanged;
        ArcLanguage.Changed += OnLanguageChanged;

        Rebuild();
    }

    public ObservableCollection<TeamSpaceOptionViewModel> TeamOptions { get; } = [];
    public ObservableCollection<TeamCloudMachineRowViewModel> CloudMachines { get; } = [];

    [ObservableProperty] public partial bool IsVisible { get; private set; }
    [ObservableProperty] public partial bool IsTeamSpace { get; private set; }
    [ObservableProperty] public partial bool IsPersonalSpace { get; private set; } = true;
    [ObservableProperty] public partial bool IsSyncing { get; private set; }
    [ObservableProperty] public partial bool IsMachinesExpanded { get; set; } = true;
    [ObservableProperty] public partial bool HasCloudMachines { get; private set; }
    [ObservableProperty] public partial bool HasError { get; private set; }
    [ObservableProperty] public partial string? ErrorMessage { get; private set; }
    [ObservableProperty] public partial string CurrentSpaceLabel { get; private set; } = "";
    [ObservableProperty] public partial string? RoleBadgeText { get; private set; }
    [ObservableProperty] public partial bool HasRoleBadge { get; private set; }
    [ObservableProperty] public partial string? SubscriptionBadgeText { get; private set; }
    [ObservableProperty] public partial bool HasSubscriptionBadge { get; private set; }
    [ObservableProperty] public partial BadgeTone SubscriptionBadgeTone { get; private set; } = BadgeTone.Neutral;
    [ObservableProperty] public partial string MachinesHeaderText { get; private set; } = "";

    public string PersonalSpaceLabel => IsZh() ? "个人空间" : "Personal";
    public string TeamsSectionLabel => IsZh() ? "团队空间" : "Team Spaces";
    public string RefreshLabel => IsZh() ? "刷新" : "Refresh";
    public string NoMachinesHint => IsZh() ? "当前团队暂无共享云主机" : "No shared team cloud machines";
    public string SwitchSpaceTooltip => IsZh() ? "切换个人 / 团队空间" : "Switch Personal / Team Space";

    [RelayCommand]
    private Task SelectPersonalAsync() => _teamSync.SelectSpaceAsync(null);

    [RelayCommand]
    private Task RefreshAsync() => _teamSync.RefreshAsync();

    [RelayCommand]
    private Task RefreshMachinesAsync() => _teamSync.RefreshCloudMachinesAsync();

    [RelayCommand]
    private void ToggleMachinesExpanded() => IsMachinesExpanded = !IsMachinesExpanded;

    private async Task SelectTeamAsync(string teamId)
    {
        await _teamSync.SelectSpaceAsync(teamId);
    }

    private async Task ConnectMachineAsync(TeamCloudMachineInfo machine)
    {
        var session = await _teamSync.ConnectCloudMachineAsync(machine);
        if (session is not null)
        {
            FocusMachineHost(session.HostDeviceId);
        }
    }

    private Task DisconnectMachineAsync(TeamCloudMachineInfo machine) =>
        _teamSync.DisconnectCloudMachineAsync(machine.Id);

    private void FocusMachine(TeamCloudMachineInfo machine)
    {
        var hostId = _teamSync.GetSessionForMachine(machine.Id)?.HostDeviceId ?? machine.DeviceId;
        if (!string.IsNullOrWhiteSpace(hostId))
        {
            FocusMachineHost(hostId!);
        }
    }

    private void FocusMachineHost(string hostDeviceId)
    {
        UiContext.Run(() =>
        {
            _projects?.SetActiveDevice(DeviceKeys.Remote(hostDeviceId));
        });
        if (_remoteProjects is not null)
        {
            _ = _remoteProjects.SyncHostAsync(hostDeviceId).ContinueWith(
                static t => _ = t.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private void OnTeamSyncChanged(object? sender, EventArgs e)
    {
        if (!_disposed) UiContext.Run(Rebuild);
    }

    private void OnRemoteStateChanged(string hostId)
    {
        if (_disposed || string.IsNullOrWhiteSpace(hostId)) return;
        if (_teamSync.GetSessionForHost(hostId) is null
            && !_teamSync.CloudMachines.Any(m => string.Equals(m.DeviceId, hostId, StringComparison.Ordinal))
            && _remoteRuntime?.IsTeamHost(hostId) != true)
        {
            return;
        }
        UiContext.Run(Rebuild);
    }

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e)
    {
        if (!_disposed) UiContext.Run(Rebuild);
    }

    public void Rebuild()
    {
        if (_disposed) return;

        var isZh = IsZh();
        var teams = _teamSync.Teams;
        var activeTeam = _teamSync.ActiveTeam;
        var bootstrap = _teamSync.ActiveBootstrap;

        IsTeamSpace = _teamSync.IsTeamSpace && activeTeam is not null;
        IsPersonalSpace = !IsTeamSpace;
        IsSyncing = _teamSync.IsSyncing;
        IsVisible = _teamSync.IsSignedIn && (teams.Count > 0 || IsTeamSpace || !string.IsNullOrWhiteSpace(_teamSync.LastError));

        CurrentSpaceLabel = IsTeamSpace
            ? (bootstrap?.Name ?? activeTeam!.Name)
            : PersonalSpaceLabel;

        var roleText = IsTeamSpace
            ? (!string.IsNullOrWhiteSpace(bootstrap?.RoleName) ? bootstrap.RoleName
                : !string.IsNullOrWhiteSpace(activeTeam?.RoleName) ? activeTeam.RoleName
                : activeTeam?.RoleKey)
            : null;
        RoleBadgeText = string.IsNullOrWhiteSpace(roleText) ? null : roleText;
        HasRoleBadge = !string.IsNullOrWhiteSpace(RoleBadgeText);

        var subStatus = IsTeamSpace ? (bootstrap?.SubscriptionStatus ?? activeTeam?.SubscriptionStatus) : null;
        SubscriptionBadgeText = FormatSubscriptionStatus(subStatus);
        HasSubscriptionBadge = !string.IsNullOrWhiteSpace(SubscriptionBadgeText);
        SubscriptionBadgeTone = ResolveSubscriptionTone(subStatus, bootstrap?.SubscriptionUsable);

        ErrorMessage = _teamSync.LastError;
        HasError = !string.IsNullOrWhiteSpace(ErrorMessage);

        TeamOptions.Clear();
        foreach (var t in teams)
        {
            TeamOptions.Add(new TeamSpaceOptionViewModel(
                t,
                isSelected: string.Equals(t.Id, _teamSync.ActiveTeamId, StringComparison.Ordinal),
                select: SelectTeamAsync));
        }

        CloudMachines.Clear();
        if (IsTeamSpace)
        {
            foreach (var machine in _teamSync.CloudMachines)
            {
                var session = _teamSync.GetSessionForMachine(machine.Id);
                var isConnected = _teamSync.IsMachineConnected(machine.Id);
                var isConnecting = _teamSync.IsMachineConnecting(machine.Id);
                var revoked = _teamSync.GetMachineRevocationError(machine.Id);
                CloudMachines.Add(new TeamCloudMachineRowViewModel(
                    machine,
                    isConnected,
                    isConnecting,
                    revoked,
                    session?.CurrentAuth.AccessLevel,
                    ConnectMachineAsync,
                    DisconnectMachineAsync,
                    FocusMachine));
            }
        }

        HasCloudMachines = CloudMachines.Count > 0;
        MachinesHeaderText = isZh
            ? $"团队云主机 ({CloudMachines.Count})"
            : $"Team Cloud ({CloudMachines.Count})";

        OnPropertyChanged(nameof(PersonalSpaceLabel));
        OnPropertyChanged(nameof(TeamsSectionLabel));
        OnPropertyChanged(nameof(RefreshLabel));
        OnPropertyChanged(nameof(NoMachinesHint));
        OnPropertyChanged(nameof(SwitchSpaceTooltip));
    }

    internal static bool IsZh() =>
        ArcLanguage.Culture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase);

    internal static string FormatSubscriptionStatus(string? status)
    {
        if (string.IsNullOrWhiteSpace(status)) return "";
        var isZh = IsZh();
        return status.Trim().ToLowerInvariant() switch
        {
            "active" => isZh ? "订阅有效" : "Active",
            "trialing" or "trial" => isZh ? "试用中" : "Trial",
            "past_due" => isZh ? "待续费" : "Past Due",
            "canceled" or "cancelled" => isZh ? "已取消" : "Canceled",
            "expired" => isZh ? "已过期" : "Expired",
            "suspended" => isZh ? "已暂停" : "Suspended",
            _ => status.Trim(),
        };
    }

    internal static BadgeTone ResolveSubscriptionTone(string? status, bool? usableOverride)
    {
        if (usableOverride is false) return BadgeTone.Warning;
        return status?.Trim().ToLowerInvariant() switch
        {
            "active" => BadgeTone.Success,
            "trialing" or "trial" => BadgeTone.Info,
            "past_due" or "suspended" => BadgeTone.Warning,
            "canceled" or "cancelled" or "expired" => BadgeTone.Danger,
            _ => usableOverride == true ? BadgeTone.Success : BadgeTone.Neutral,
        };
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _teamSync.Changed -= OnTeamSyncChanged;
        _remoteRuntime?.StateChanged -= OnRemoteStateChanged;
        ArcLanguage.Changed -= OnLanguageChanged;
    }
}
