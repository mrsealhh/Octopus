using System.Collections.ObjectModel;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Agents;
using Octopus.Agents.Providers;
using Octopus.App.Activity;
using Octopus.App.Common;
using Octopus.App.Bots.Remote;
using Octopus.App.Remote;
using System.ComponentModel;
using Octopus.App.Explorer.Files;
using Octopus.App.Explorer.Search;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Platform;
using Octopus.Remote.Protocol;
using Octopus.Storage;
using TKCode.Arc;
using TKCode.Arc.Icons.Lucide;
using TKCode.Arc.Localization;

namespace Octopus.App.Bots;

public enum BotRightTab
{
    Home,
    Channels,
    Connectors,
    Chats,
    Files
}

public enum ConnectorStatusTone
{
    Neutral,
    Success,
    Warning,
    Danger
}

public sealed partial class BotConnectorItemViewModel : ObservableObject, IDisposable
{
    private readonly string _botId;
    private readonly IBotService? _bots;
    private readonly Action<string, bool>? _setEnabled;
    private readonly Action<string> _remove;
    private readonly Action<string>? _openUrl;
    private CancellationTokenSource? _oauthCts;

    public BotConnectorItemViewModel(
        string botId,
        BotConnectorBinding binding,
        IBotService? bots,
        Action<string, bool> setEnabled,
        Action<string> remove,
        Action<string>? openUrl = null)
    {
        _botId = botId;
        _openUrl = openUrl;
        _bots = bots;
        Id = binding.Id;
        AppId = binding.AppId;
        var app = BotCatalog.FindConnectorApp(binding.AppId);
        var isZh = ArcLanguage.Current.ToString().StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        Name = app is not null ? app.DisplayName(isZh) : binding.DisplayName;
        Subtitle = !string.IsNullOrWhiteSpace(binding.Url)
            ? binding.Url!
            : (app is not null ? (isZh ? app.DescriptionZh : app.DescriptionEn) : binding.Description ?? "");
        BadgeBrush = SolidColorBrush.Parse(app?.AccentColor ?? "#5b5bd6");
        BadgeText = app?.BadgeText ?? (Name.Length > 0 ? Name[..Math.Min(2, Name.Length)].ToUpperInvariant() : "URL");
        TransportBadge = string.Equals(binding.Transport, "sse", StringComparison.OrdinalIgnoreCase) ? "SSE" : "HTTP";
        HasEndpoint = !string.IsNullOrWhiteSpace(binding.Url);
        HasSecret = binding.HasSecret;
        IsApiKeyMode = string.Equals(binding.AuthMode, "apikey", StringComparison.OrdinalIgnoreCase)
            || string.Equals(app?.AuthMode, "apikey", StringComparison.OrdinalIgnoreCase);
        IsOAuthPreferred = !IsApiKeyMode && (string.Equals(binding.AuthMode, "oauth", StringComparison.OrdinalIgnoreCase)
            || string.Equals(app?.AuthMode, "oauth", StringComparison.OrdinalIgnoreCase));
        IsOAuthSignedIn = binding.HasSecret && string.Equals(binding.AuthMode, "oauth", StringComparison.OrdinalIgnoreCase);
        IsBearerSaved = binding.HasSecret && !IsOAuthSignedIn;
        IsNoAuth = !IsApiKeyMode && !binding.HasSecret && string.Equals(binding.AuthMode, "none", StringComparison.OrdinalIgnoreCase);
        IsAuthenticated = binding.HasSecret || (IsApiKeyMode && HasEndpoint);
        NeedsAttention = (IsApiKeyMode && !HasEndpoint) || (HasEndpoint && !binding.HasSecret && !IsNoAuth && !IsApiKeyMode);

        AuthBadge = IsApiKeyMode
            ? AppLangResources.Get(HasEndpoint ? AppLangResourceKind.BotConnectorAuthApiKeySet : AppLangResourceKind.BotConnectorAuthApiKeyNeeded)
            : IsOAuthSignedIn
                ? AppLangResources.Get(AppLangResourceKind.BotConnectorAuthOAuthSignedIn)
                : binding.HasSecret
                    ? AppLangResources.Get(AppLangResourceKind.BotConnectorAuthTokenSet)
                    : binding.AuthMode switch
                    {
                        "none" => AppLangResources.Get(AppLangResourceKind.BotConnectorAuthNone),
                        "bearer" => AppLangResources.Get(AppLangResourceKind.BotConnectorAuthTokenNeeded),
                        _ => AppLangResources.Get(AppLangResourceKind.BotConnectorAuthOAuthNeeded),
                    };

        TokenUrl = app?.TokenUrl;
        HasTokenUrl = !string.IsNullOrWhiteSpace(TokenUrl) && _openUrl is not null;

        HasUrlVariable = app?.UrlVariable is not null;
        UrlVariableLabel = app?.UrlVariable is { } v ? (isZh ? v.LabelZh : v.LabelEn) : "";
        UrlVariablePlaceholder = app?.UrlVariable?.Placeholder ?? "";
        EditVariableValue = binding.VariableValue ?? app?.UrlVariable?.DefaultValue ?? "";
        EditUrl = binding.Url ?? "";
        EditTransport = string.Equals(binding.Transport, "sse", StringComparison.OrdinalIgnoreCase) ? "sse" : "http";

        IsEnabled = binding.Enabled;
        _setEnabled = setEnabled;
        _remove = remove;
    }

    public string Id { get; }
    public bool CanConfigure => _bots is not null;
    public string AppId { get; }
    public string Name { get; }
    public string Subtitle { get; }
    public IBrush BadgeBrush { get; }
    public string BadgeText { get; }
    public string TransportBadge { get; }
    public bool HasEndpoint { get; }
    public bool HasSecret { get; }
    public bool IsApiKeyMode { get; }
    public bool IsOAuthPreferred { get; }
    public bool IsOAuthSignedIn { get; }
    public bool IsBearerSaved { get; }
    public bool IsNoAuth { get; }
    public bool IsAuthenticated { get; }
    public bool NeedsAttention { get; }
    public bool ShowBearerTokenInput => !IsApiKeyMode;
    public string AuthBadge { get; }
    /// <summary>Where the user creates the token / API key for this connector; null when the catalog has no known page.</summary>
    public string? TokenUrl { get; }
    public bool HasTokenUrl { get; }
    public bool HasUrlVariable { get; }
    public string UrlVariableLabel { get; }
    public string UrlVariablePlaceholder { get; }

    public IReadOnlyList<SelectOption> TransportOptions { get; } =
    [
        new("http", "HTTP"),
        new("sse", "SSE"),
    ];

    [ObservableProperty] public partial bool IsEnabled { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowQuickOAuthBar), nameof(ShowQuickTokenBar), nameof(ShowCollapsedFeedback))]
    public partial bool IsEditing { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanUseOAuth), nameof(TokenFieldLabel))]
    public partial string EditUrl { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ResolvedUrlPreview), nameof(CanUseOAuth), nameof(TokenFieldLabel))]
    public partial string EditVariableValue { get; set; } = "";

    [ObservableProperty] public partial string EditTransport { get; set; } = "http";
    [ObservableProperty] public partial string EditBearerToken { get; set; } = "";
    [ObservableProperty] public partial bool IsProbing { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowOAuthSignOut))]
    public partial bool IsSigningInOAuth { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanUseOAuth), nameof(TokenFieldLabel), nameof(ShowClearBearerButton))]
    public partial bool DetectedOAuth { get; private set; }

    [ObservableProperty] public partial string ProbeStatusText { get; private set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCollapsedFeedback))]
    public partial bool HasProbeStatus { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsProbeSuccess), nameof(IsProbeWarning), nameof(IsProbeError), nameof(IsProbeNeutral))]
    public partial ConnectorStatusTone ProbeStatusTone { get; private set; } = ConnectorStatusTone.Neutral;

    public string ResolvedUrlPreview
    {
        get
        {
            if (!HasUrlVariable) return EditUrl;
            var app = BotCatalog.FindConnectorApp(AppId);
            return app is not null ? BotCatalog.ResolveMcpUrl(app, EditVariableValue) ?? (app.McpUrl ?? EditUrl) : EditUrl;
        }
    }

    public string EffectiveTargetUrl => HasUrlVariable
        ? (BotCatalog.FindConnectorApp(AppId) is { } app ? BotCatalog.ResolveMcpUrl(app, EditVariableValue) ?? "" : EditUrl)
        : (!string.IsNullOrWhiteSpace(EditUrl) ? EditUrl.Trim() : Subtitle);

    public bool HasEffectiveUrl => BotConnectorRuntime.TryValidateHttpUrl(EffectiveTargetUrl, out _);

    public bool CanUseOAuth =>
        !IsApiKeyMode && HasEffectiveUrl && (IsOAuthPreferred || DetectedOAuth || string.Equals(AppId, "custom-url", StringComparison.OrdinalIgnoreCase));

    /// <summary>One-click "get token" shortcut for connectors that still need a token or API key.</summary>
    public bool ShowQuickTokenBar => !IsEditing && HasTokenUrl && !IsAuthenticated && !IsNoAuth && !IsOAuthPreferred;
    public bool ShowQuickOAuthBar => !IsEditing && HasEndpoint && IsOAuthPreferred && !HasSecret;
    public bool ShowCollapsedFeedback => !IsEditing && HasProbeStatus;
    public bool ShowOAuthSignOut => IsOAuthSignedIn && !IsSigningInOAuth;
    public bool ShowClearBearerButton => HasSecret && !(CanUseOAuth && IsOAuthSignedIn);

    public string OAuthActionLabel => AppLangResources.Get(IsOAuthSignedIn
        ? AppLangResourceKind.BotConnectorOAuthReconnect
        : AppLangResourceKind.BotConnectorOAuthSignIn);

    public string TokenFieldLabel => AppLangResources.Get(CanUseOAuth
        ? AppLangResourceKind.BotConnectorManualTokenLabel
        : AppLangResourceKind.BotConnectorTokenLabel);

    public bool IsProbeSuccess => ProbeStatusTone == ConnectorStatusTone.Success;
    public bool IsProbeWarning => ProbeStatusTone == ConnectorStatusTone.Warning;
    public bool IsProbeError => ProbeStatusTone == ConnectorStatusTone.Danger;
    public bool IsProbeNeutral => ProbeStatusTone == ConnectorStatusTone.Neutral;

    partial void OnIsEnabledChanged(bool value) => _setEnabled?.Invoke(Id, value);

    [RelayCommand]
    private void ToggleEdit()
    {
        if (CanConfigure) IsEditing = !IsEditing;
    }

    [RelayCommand]
    private async Task SignInOAuthAsync()
    {
        if (_bots is null) return;
        if (IsSigningInOAuth) return;
        var targetUrl = EffectiveTargetUrl;
        if (!BotConnectorRuntime.TryValidateHttpUrl(targetUrl, out _))
        {
            SetStatus(AppLangResources.Format(AppLangResourceKind.BotConnectorOAuthFailed, "Invalid MCP URL"), ConnectorStatusTone.Danger);
            return;
        }

        _oauthCts?.Cancel();
        _oauthCts?.Dispose();
        _oauthCts = new CancellationTokenSource();
        var ct = _oauthCts.Token;

        IsSigningInOAuth = true;
        SetStatus(AppLangResources.Get(AppLangResourceKind.BotConnectorOAuthSigningIn), ConnectorStatusTone.Neutral);
        try
        {
            var result = await _bots.SignInConnectorOAuthAsync(_botId, Id, targetUrl, ct);
            if (result.Succeeded)
            {
                SetStatus(AppLangResources.Get(AppLangResourceKind.BotConnectorOAuthSuccess), ConnectorStatusTone.Success);
            }
            else if (result.Cancelled)
            {
                SetStatus(AppLangResources.Get(AppLangResourceKind.BotConnectorOAuthCancelled), ConnectorStatusTone.Neutral);
            }
            else
            {
                SetStatus(AppLangResources.Format(AppLangResourceKind.BotConnectorOAuthFailed, result.Error ?? "Unknown error"), ConnectorStatusTone.Danger);
            }
        }
        finally
        {
            IsSigningInOAuth = false;
            _oauthCts?.Dispose();
            _oauthCts = null;
        }
    }

    [RelayCommand]
    private void CancelOAuth() => _oauthCts?.Cancel();

    [RelayCommand]
    private void OpenTokenPage()
    {
        if (HasTokenUrl) _openUrl?.Invoke(TokenUrl!);
    }

    [RelayCommand]
    private async Task TestAsync()
    {
        if (_bots is null) return;
        if (IsProbing) return;
        var targetUrl = EffectiveTargetUrl;
        IsProbing = true;
        SetStatus(AppLangResources.Get(AppLangResourceKind.BotConnectorTesting), ConnectorStatusTone.Neutral);
        try
        {
            var token = !string.IsNullOrWhiteSpace(EditBearerToken)
                ? EditBearerToken
                : await _bots.ConnectorRuntime.GetTokenAsync(_botId, Id);
            var result = await _bots.ConnectorRuntime.ProbeAsync(targetUrl, EditTransport, token);
            if (result.SupportsOAuth)
            {
                DetectedOAuth = true;
            }
            var (text, tone) = result.Status switch
            {
                ConnectorProbeStatus.Reachable => (AppLangResources.Format(AppLangResourceKind.BotConnectorTestOk, result.Message), ConnectorStatusTone.Success),
                ConnectorProbeStatus.AuthRequired => (AppLangResources.Format(AppLangResourceKind.BotConnectorTestAuthRequired, result.Message), ConnectorStatusTone.Warning),
                _ => (AppLangResources.Format(AppLangResourceKind.BotConnectorTestFailed, result.Message), ConnectorStatusTone.Danger),
            };
            SetStatus(text, tone);
        }
        finally
        {
            IsProbing = false;
        }
    }

    [RelayCommand]
    private async Task SaveConfigAsync()
    {
        if (_bots is null) return;
        var app = BotCatalog.FindConnectorApp(AppId);
        var urlToSave = HasUrlVariable && app is not null
            ? BotCatalog.ResolveMcpUrl(app, EditVariableValue)
            : EditUrl;
        IsEditing = false;
        await _bots.ConfigureConnectorAsync(
            _botId,
            Id,
            urlToSave,
            EditTransport,
            HasUrlVariable ? EditVariableValue : null,
            EditBearerToken,
            clearToken: false);
        EditBearerToken = "";
    }

    [RelayCommand]
    private async Task ClearTokenAsync()
    {
        if (_bots is null) return;
        await _bots.ConfigureConnectorAsync(
            _botId,
            Id,
            EffectiveTargetUrl,
            EditTransport,
            HasUrlVariable ? EditVariableValue : null,
            bearerToken: null,
            clearToken: true);
        EditBearerToken = "";
    }

    [RelayCommand]
    private void Remove()
    {
        _oauthCts?.Cancel();
        _remove(Id);
    }

    public void Dispose()
    {
        _oauthCts?.Cancel();
        _oauthCts?.Dispose();
        _oauthCts = null;
    }

    private void SetStatus(string text, ConnectorStatusTone tone)
    {
        ProbeStatusText = text;
        ProbeStatusTone = tone;
        HasProbeStatus = !string.IsNullOrWhiteSpace(text);
    }
}

public sealed partial class BotWorkItemOptionViewModel(string label, Action<string> choose)
{
    public string Label { get; } = label;

    [RelayCommand]
    private void Choose() => choose(Label);
}

public sealed partial class BotWorkItemCardViewModel
{
    public BotWorkItemCardViewModel(
        BotWorkItem item,
        Action<string, string?> resolve,
        Action<string>? openChat,
        bool canManage = true,
        Func<string, Task>? edit = null,
        Action<string, BotWorkItemStatus>? setStatus = null,
        Func<string, Task>? delete = null,
        string? linkedScheduleText = null,
        Action? openInCalendar = null)
    {
        Id = item.Id;
        Number = item.Number;
        NumberText = $"#{item.Number}";
        Title = item.Title;
        Status = item.Status;
        IsPlanned = item.Status == BotWorkItemStatus.Planned;
        IsWorking = item.Status == BotWorkItemStatus.Working;
        IsNeedsYou = item.Status == BotWorkItemStatus.NeedsYou;
        IsDone = item.Status == BotWorkItemStatus.Done;
        IsCanceled = item.Status == BotWorkItemStatus.Canceled;
        IsClosed = IsDone || IsCanceled;
        Question = item.Question;
        HasQuestion = !string.IsNullOrWhiteSpace(item.Question);
        Meta = item.Meta;
        HasMeta = !string.IsNullOrWhiteSpace(item.Meta);
        ChatId = item.ChatId;
        HasChat = !string.IsNullOrWhiteSpace(item.ChatId);
        StatusLabel = BotWorkItemStatusFormatter.Label(item.Status);
        Options = [.. item.Options.Select(o => new BotWorkItemOptionViewModel(o, opt => resolve(item.Id, opt)))];
        ShowOptions = IsNeedsYou && Options.Count > 0;
        CanManage = canManage;
        ShowMoreMenu = canManage || HasChat;

        var now = DateTimeOffset.UtcNow;
        IsOverdue = BotCalendarProjector.IsOverdue(item, now);
        ScheduleBadgeText = BuildScheduleBadge(item, now, IsOverdue);
        HasScheduleBadge = !string.IsNullOrWhiteSpace(ScheduleBadgeText);
        FollowUpBadgeText = linkedScheduleText;
        HasFollowUpBadge = !string.IsNullOrWhiteSpace(linkedScheduleText);
        ShowScheduleRow = HasScheduleBadge || HasFollowUpBadge;
        _openInCalendar = openInCalendar;

        _openChat = openChat;
        _edit = edit;
        _setStatus = setStatus;
        _delete = delete;
    }

    private static string? BuildScheduleBadge(BotWorkItem item, DateTimeOffset now, bool isOverdue)
    {
        if (!item.HasScheduleDates) return null;
        var s = item.StartAt is { } start ? start.ToLocalTime().ToString("MM/dd", System.Globalization.CultureInfo.InvariantCulture) : null;
        var d = item.DueAt is { } due ? due.ToLocalTime().ToString("MM/dd", System.Globalization.CultureInfo.InvariantCulture) : null;
        var range = s is not null && d is not null ? $"{s} → {d}" : (d is not null ? $"→ {d}" : $"{s} →");
        if (isOverdue)
        {
            return $"{range} · {AppLangResources.Get(AppLangResourceKind.BotCalendarOverdueBadge)}";
        }
        if (item.DueAt is { } dueAt && !item.IsClosed)
        {
            var days = (int)Math.Ceiling((dueAt.ToLocalTime().Date - now.ToLocalTime().Date).TotalDays);
            if (days > 0)
            {
                return $"{range} · {AppLangResources.Format(AppLangResourceKind.BotCalendarRemainingDays, days)}";
            }
        }
        return range;
    }

    private readonly Action<string>? _openChat;
    private readonly Func<string, Task>? _edit;
    private readonly Action<string, BotWorkItemStatus>? _setStatus;
    private readonly Func<string, Task>? _delete;
    private readonly Action? _openInCalendar;

    public string Id { get; }
    public int Number { get; }
    public string NumberText { get; }
    public string Title { get; }
    public BotWorkItemStatus Status { get; }
    public bool IsPlanned { get; }
    public bool IsWorking { get; }
    public bool IsNeedsYou { get; }
    public bool IsDone { get; }
    public bool IsCanceled { get; }
    public bool IsClosed { get; }
    public bool IsOverdue { get; }
    public string? ScheduleBadgeText { get; }
    public bool HasScheduleBadge { get; }
    public string? FollowUpBadgeText { get; }
    public bool HasFollowUpBadge { get; }
    public bool ShowScheduleRow { get; }
    public bool CanOpenInCalendar => _openInCalendar is not null;
    public string? Question { get; }
    public bool HasQuestion { get; }
    public string? Meta { get; }
    public bool HasMeta { get; }
    public string? ChatId { get; }
    public bool HasChat { get; }
    public string StatusLabel { get; }
    public IReadOnlyList<BotWorkItemOptionViewModel> Options { get; }
    public bool ShowOptions { get; }
    public bool CanManage { get; }
    public bool ShowMoreMenu { get; }

    [RelayCommand]
    private void OpenChat()
    {
        if (ChatId is not null) _openChat?.Invoke(ChatId);
    }

    [RelayCommand]
    private void OpenInCalendar() => _openInCalendar?.Invoke();

    [RelayCommand]
    private Task EditAsync() => CanManage && _edit is not null ? _edit(Id) : Task.CompletedTask;

    [RelayCommand]
    private Task DeleteAsync() => CanManage && _delete is not null ? _delete(Id) : Task.CompletedTask;

    [RelayCommand]
    private void MarkPlanned()
    {
        if (CanManage) _setStatus?.Invoke(Id, BotWorkItemStatus.Planned);
    }

    [RelayCommand]
    private void MarkWorking()
    {
        if (CanManage) _setStatus?.Invoke(Id, BotWorkItemStatus.Working);
    }

    [RelayCommand]
    private void MarkNeedsYou()
    {
        if (CanManage) _setStatus?.Invoke(Id, BotWorkItemStatus.NeedsYou);
    }

    [RelayCommand]
    private void MarkDone()
    {
        if (CanManage) _setStatus?.Invoke(Id, BotWorkItemStatus.Done);
    }

    [RelayCommand]
    private void MarkCanceled()
    {
        if (CanManage) _setStatus?.Invoke(Id, BotWorkItemStatus.Canceled);
    }
}

/// <summary>
/// Right panel in Bot mode with 4 tabs matching the reference design:
/// <c>主页</c> (Overview + in-panel Settings sub-page) | <c>连接器</c> | <c>聊天</c> | <c>文件</c>.
/// </summary>
public sealed partial class BotRightPanelViewModel : ObservableObject, IDisposable
{
    private static readonly string[] PermissionModes = ["same_as_chat", "ask", "read_only", "auto"];
    private static readonly string[] WhoCanAskModes = ["only_you", "members", "anyone"];

    private readonly IBotService _bots;
    private readonly IDialogService _dialogs;
    private readonly IAgentCatalog _catalog;
    private readonly IFileOpener _fileOpener;
    private readonly IProjectIconStore? _icons;
    private readonly IPickerService? _pickers;
    private readonly IItemActivityService? _activity;
    private readonly IAgentScanner? _scanner;
    private readonly ISettingsStore? _settings;
    private readonly IModelDiscovery? _modelDiscovery;
    private readonly IModelProviderService? _providers;
    private readonly Dictionary<string, IReadOnlyList<AgentOption>> _discoveredModels = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _modelDiscoveryCts;
    private string? _modelDiscoveryKey;
    private bool _disposed;
    private string? _loadedFilesRoot;
    private bool _hydrating;
    private readonly BotScheduler? _scheduler;
    private readonly Channels.BotChannelRuntime? _channelRuntime;
    private readonly IBotChannelStore? _channelStore;

    private SharedBotsViewModel? _shared;
    private SharedBotRowViewModel? _remoteRow;
    private BotDefinition? _remoteSnapshot;
    private IDisposable? _remoteFilesWatch;
    private string? _loadedFilesHost;
    private RemoteProjectAccess? _hostFiles;
    private BotDefinition? CurrentBot => _remoteRow is null ? _bots.CurrentBot : _remoteSnapshot;
    private IItemActivityService? Activity => _remoteRow is null ? _activity : null;
    public bool IsLocal => _remoteRow is null;
    public bool HostOnline => _remoteRow?.HostOnline ?? true;
    public bool CanChangeSettings => IsLocal || _shared?.CanOperate == true;
    public bool CanChangeExtendedSettings => CanChangeSettings && (_remoteRow is null || _remoteRow.Message.SettingsVersion >= 1);
    public bool ShowWorkItemActions => IsLocal || _shared?.SupportsWorkItemManage == true;
    public bool CanManageWorkItems => IsLocal || (_shared?.CanOperate == true && _shared.SupportsWorkItemManage);

    internal void UseSharedBots(SharedBotsViewModel shared, RemoteProjectAccess? files)
    {
        _shared = shared;
        _hostFiles = files;
        shared.PropertyChanged += OnSharedChanged;
        SelectPanelSource();
    }

    private void OnSharedChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SharedBotsViewModel.SelectedBot))
        {
            SelectPanelSource();
        }
        else if (_remoteRow is not null)
        {
            switch (e.PropertyName)
            {
                case nameof(SharedBotsViewModel.IsBusy):
                case nameof(SharedBotsViewModel.IsConnected):
                case nameof(SharedBotsViewModel.SupportsWorkItemManage):
                    NotifyHostCapabilities();
                    RefreshWorkItems();
                    break;
                case nameof(SharedBotsViewModel.SelectedChat):
                    RebuildChats();
                    break;
                case nameof(SharedBotsViewModel.IsSettingsOpen):
                    if (_shared!.IsSettingsOpen) OpenSettings();
                    else IsSettingsOpen = false;
                    break;
                case nameof(SharedBotsViewModel.AgentOptions):
                    Refresh();
                    break;
            }
        }
    }

    private void SelectPanelSource()
    {
        var next = _shared?.SelectedBot;
        var changed = next?.Key != _remoteRow?.Key;
        _remoteRow?.PropertyChanged -= OnRemoteRowChanged;
        _remoteRow = next;
        _remoteSnapshot = next is null ? null : SharedBotSnapshot.ToDefinition(next.HostId, next.Message);
        next?.PropertyChanged += OnRemoteRowChanged;
        if (changed)
        {
            CancelModelDiscovery();
            IsSettingsOpen = false;
            ChatSearchQuery = "";
            Tab = BotRightTab.Home;
        }
        NotifyHostCapabilities();
        Refresh();
    }

    private void OnRemoteRowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SharedBotRowViewModel.HostOnline)) NotifyHostCapabilities();
        if (e.PropertyName == nameof(SharedBotRowViewModel.AvatarImage)) Refresh();
    }

    private void NotifyHostCapabilities()
    {
        OnPropertyChanged(nameof(IsLocal));
        OnPropertyChanged(nameof(HostOnline));
        OnPropertyChanged(nameof(CanChangeSettings));
        OnPropertyChanged(nameof(CanChangeExtendedSettings));
        OnPropertyChanged(nameof(ShowWorkItemActions));
        OnPropertyChanged(nameof(CanManageWorkItems));
    }

    private void UpdateSettings(BotDefinition bot, Action<BotDefinition> edit)
    {
        if (_remoteRow is { } row) _ = _shared!.ApplyPanelSettingsAsync(row, edit);
        else _bots.UpdateBotSettings(bot.Id, edit);
    }

    private void SetPaused(BotDefinition bot, bool paused)
    {
        if (_remoteRow is { } row) _ = _shared!.ApplyPanelSettingsAsync(row, b => b.IsPaused = paused);
        else _bots.SetBotPaused(bot.Id, paused);
    }

    public BotRightPanelViewModel(
        IBotService bots,
        IDialogService dialogs,
        IAgentCatalog catalog,
        IFileOpener fileOpener,
        FileTreeViewModel files,
        FileSearchViewModel search,
        IProjectIconStore? icons = null,
        IPickerService? pickers = null,
        IItemActivityService? activity = null,
        IAgentScanner? scanner = null,
        ISettingsStore? settings = null,
        BotScheduler? scheduler = null,
        IModelDiscovery? modelDiscovery = null,
        IModelProviderService? providers = null,
        Channels.BotChannelRuntime? channelRuntime = null,
        IBotChannelStore? channelStore = null)
    {
        _bots = bots;
        _scheduler = scheduler;
        _channelRuntime = channelRuntime;
        _channelStore = channelStore;
        _dialogs = dialogs;
        _catalog = catalog;
        _fileOpener = fileOpener;
        _icons = icons;
        _pickers = pickers;
        Files = files;
        Search = search;
        _activity = activity;
        _scanner = scanner;
        _settings = settings;
        _modelDiscovery = modelDiscovery;
        _providers = providers;

        Files.OpenRequested += (_, path) => OpenBotFile(path);
        Search.OpenRequested += (_, path) => OpenBotFile(path);
        Search.OpenMatchRequested += (_, request) => OpenBotFile(request.Path, request.Line, request.Column, request.Length);

        _bots.Changed += OnBotsChanged;
        _activity?.Changed += OnActivityChanged;
        _providers?.Changed += OnProvidersChanged;
        _channelRuntime?.StatusChanged += OnChannelStatusChanged;
        ArcLanguage.Changed += OnLanguageChanged;

        BuildStaleDayOptions();
        Refresh();
    }

    private void OnActivityChanged(object? sender, string itemId) => UiContext.Run(() =>
    {
        if (_disposed) return;
        var bot = _bots.CurrentBot;
        if (bot is null || !bot.Chats.Any(c => string.Equals(c.Id, itemId, StringComparison.Ordinal)))
        {
            return;
        }
        RefreshStatusAndChats();
    });

    private void OnBotsChanged(object? sender, BotChangedEventArgs e) => UiContext.Run(() =>
    {
        if (_disposed || !IsLocal) return;
        var current = CurrentBot;
        var sameBot = HasBot && current is not null && string.Equals(BotId, current.Id, StringComparison.Ordinal);
        if (sameBot && e.Bot is not null && !string.Equals(e.Bot.Id, current!.Id, StringComparison.Ordinal)
            && e.Kind is BotChangeKind.Chats or BotChangeKind.ActiveChat or BotChangeKind.Files or BotChangeKind.Schedules or BotChangeKind.Items)
        {
            return;
        }
        if (sameBot)
        {
            switch (e.Kind)
            {
                case BotChangeKind.Files:
                    // Opening or closing a Bot home file tab does not change right-panel overview or chat lists.
                    return;
                case BotChangeKind.Chats:
                case BotChangeKind.ActiveChat:
                    // Avoid synchronous disk reads (SOUL.md, MEMORY.md, directory counts) on every tab switch/close.
                    RefreshStatusAndChats();
                    return;
                case BotChangeKind.Items:
                    RefreshWorkItems();
                    RefreshStatusAndChats();
                    return;
                case BotChangeKind.Schedules:
                    RefreshScheduledTasks();
                    RefreshWorkItems();
                    RefreshStatusAndChats();
                    return;
                case BotChangeKind.Channels:
                    if (current is not null) RefreshChannels(current);
                    return;
            }
        }
        Refresh();
    });

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e) => UiContext.Run(() =>
    {
        BuildStaleDayOptions();
        Refresh();
    });

    private void OnProvidersChanged(object? sender, EventArgs e) => UiContext.Run(() =>
    {
        if (_disposed || _bots.CurrentBot is not { } bot)
        {
            return;
        }
        var wasHydrating = _hydrating;
        _hydrating = true;
        try
        {
            BuildProviderOptions(bot.AgentId, bot.BackendRef);
            SelectedBackendRef = HasProviderOptions ? (bot.BackendRef ?? "") : "";
            BuildModelOptions(bot.AgentId, bot.Model, bot.BackendRef);
            SelectedModelId = HasModelOptions ? (bot.Model ?? "") : "";
        }
        finally
        {
            _hydrating = wasHydrating;
        }
    });

    public void Dispose()
    {
        _disposed = true;
        _shared?.PropertyChanged -= OnSharedChanged;
        _remoteRow?.PropertyChanged -= OnRemoteRowChanged;
        _remoteFilesWatch?.Dispose();
        _bots.Changed -= OnBotsChanged;
        _activity?.Changed -= OnActivityChanged;
        _providers?.Changed -= OnProvidersChanged;
        _channelRuntime?.StatusChanged -= OnChannelStatusChanged;
        ArcLanguage.Changed -= OnLanguageChanged;
        DisposeConnectors();
        CancelModelDiscovery();
    }

    private void DisposeConnectors()
    {
        foreach (var conn in Connectors)
        {
            conn.Dispose();
        }
        Connectors.Clear();
    }

    public FileTreeViewModel Files { get; }
    public FileSearchViewModel Search { get; }

    public ObservableCollection<BotWorkItemCardViewModel> WorkItems { get; } = [];
    public ObservableCollection<string> MemoryLines { get; } = [];
    public ObservableCollection<BotConnectorItemViewModel> Connectors { get; } = [];
    public ObservableCollection<Channels.BotChannelCardViewModel> Channels { get; } = [];
    public ObservableCollection<Channels.ChannelProviderDescriptor> OfficialChannelProviders { get; } = [];
    public ObservableCollection<BotScheduleRowViewModel> ScheduledTasks { get; } = [];
    public ObservableCollection<BotChatRowViewModel> FilteredChats { get; } = [];
    public ObservableCollection<SelectOption> StaleDayOptions { get; } = [];
    public ObservableCollection<SelectOption> AgentOptions { get; } = [];
    public ObservableCollection<SelectOption> ProviderOptions { get; } = [];
    public ObservableCollection<SelectOption> ModelOptions { get; } = [];
    public ObservableCollection<SelectOption> BotGroupOptions { get; } = [];
    public ObservableCollection<SelectOption> PermissionOptions { get; } = [];
    public ObservableCollection<SelectOption> WhoCanAskOptions { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TabKey), nameof(IsHomeTab), nameof(IsHomeOverview), nameof(IsHomeSettings), nameof(IsChannelsTab), nameof(IsChannelListView), nameof(IsChannelDetailView), nameof(IsConnectorsTab), nameof(IsChatsTab), nameof(IsFilesTab))]
    public partial BotRightTab Tab { get; set; } = BotRightTab.Home;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsHomeOverview), nameof(IsHomeSettings))]
    public partial bool IsSettingsOpen { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoBot), nameof(IsHomeTab), nameof(IsHomeOverview), nameof(IsHomeSettings), nameof(IsChannelsTab), nameof(IsChannelListView), nameof(IsChannelDetailView), nameof(IsConnectorsTab), nameof(IsChatsTab), nameof(IsFilesTab))]
    public partial bool HasBot { get; private set; }

    [ObservableProperty] public partial string BotId { get; private set; } = "";
    [ObservableProperty] public partial string BotName { get; private set; } = "";
    [ObservableProperty] public partial string BotSlug { get; private set; } = "bot";
    [ObservableProperty] public partial string BotHomePath { get; private set; } = "";
    [ObservableProperty] public partial string BotWorkingDirectory { get; set; } = "";
    /// <summary>Selected group label; empty string means no group. Options come from existing bots' groups.</summary>
    [ObservableProperty] public partial string SelectedBotGroup { get; set; } = "";
    [ObservableProperty] public partial string BotInitial { get; private set; } = "B";
    [ObservableProperty] public partial IBrush BotAvatarBrush { get; private set; } = SolidColorBrush.Parse("#5b5bd6");
    [ObservableProperty] public partial Bitmap? BotAvatarImage { get; private set; }
    [ObservableProperty] public partial bool HasBotAvatarImage { get; private set; }
    [ObservableProperty] public partial bool HasBotAvatarIcon { get; private set; }
    [ObservableProperty] public partial bool ShowBotInitial { get; private set; } = true;
    [ObservableProperty] public partial LucideIconKind BotAvatarIcon { get; private set; } = LucideIconKind.Bot;
    [ObservableProperty] public partial IBrush BotAgentAccent { get; private set; } = SolidColorBrush.Parse("#d97757");
    [ObservableProperty] public partial string BotAgentName { get; private set; } = "";
    [ObservableProperty] public partial string SelectedAgentId { get; set; } = "";
    [ObservableProperty] public partial string SelectedBackendRef { get; set; } = "";
    [ObservableProperty] public partial bool HasProviderOptions { get; private set; }
    [ObservableProperty] public partial string SelectedModelId { get; set; } = "";
    [ObservableProperty] public partial bool HasModelOptions { get; private set; }
    [ObservableProperty] public partial string BotHostDisplayName { get; private set; } = "";
    [ObservableProperty] public partial string PermissionModeLabel { get; private set; } = "";
    [ObservableProperty] public partial string SelectedPermissionMode { get; set; } = "same_as_chat";
    [ObservableProperty] public partial string WhoCanAskLabel { get; private set; } = "";
    [ObservableProperty] public partial string SelectedWhoCanAsk { get; set; } = "only_you";
    [ObservableProperty] public partial bool IsBotPaused { get; private set; }
    [ObservableProperty] public partial bool IsBotEnabled { get; set; } = true;
    [ObservableProperty] public partial bool IsBotWorking { get; private set; }
    [ObservableProperty] public partial string BotStatusText { get; private set; } = "";
    [ObservableProperty] public partial string BotStatusLine { get; private set; } = "";
    [ObservableProperty] public partial string HomeEmptyItemsDescription { get; private set; } = "";
    [ObservableProperty] public partial string HomeAutomationsHint { get; private set; } = "";
    [ObservableProperty] public partial bool LookAroundEnabled { get; set; } = true;
    [ObservableProperty] public partial string LookAroundIntervalText { get; private set; } = "";
    [ObservableProperty] public partial bool TidyUpMemoryEnabled { get; set; } = true;
    [ObservableProperty] public partial string StaleAfterDaysKey { get; set; } = "5";
    [ObservableProperty] public partial string MemoryFilesSummary { get; private set; } = "";
    [ObservableProperty] public partial string ConnectorsCountSummary { get; private set; } = "";
    [ObservableProperty] public partial string ToolsCountSummary { get; private set; } = "4";
    [ObservableProperty] public partial string SkillsCountSummary { get; private set; } = "";
    [ObservableProperty] public partial bool NotifyNeedsPermission { get; set; } = true;
    [ObservableProperty] public partial bool NotifyTaskCompleted { get; set; } = true;
    [ObservableProperty] public partial bool AllowLocalBotDelegation { get; set; }
    [ObservableProperty] public partial bool NotifyUnableToComplete { get; set; } = true;
    [ObservableProperty] public partial string SoulSummary { get; private set; } = "";
    [ObservableProperty] public partial bool HasSoul { get; private set; }
    [ObservableProperty] public partial bool HasWorkItems { get; private set; }
    [ObservableProperty] public partial bool HasScheduledTasks { get; private set; }
    [ObservableProperty] public partial string ScheduledTasksHint { get; private set; } = "";
    [ObservableProperty] public partial bool HasMemory { get; private set; }
    [ObservableProperty] public partial bool HasConnectors { get; private set; }
    [ObservableProperty] public partial bool HasChannels { get; private set; }
    [ObservableProperty] public partial Channels.BotChannelDetailViewModel? SelectedChannelDetail { get; private set; }
    public bool HasNoChannels => !HasChannels;
    public bool IsChannelListView => IsChannelsTab && SelectedChannelDetail is null;
    public bool IsChannelDetailView => IsChannelsTab && SelectedChannelDetail is not null;
    public bool IsWhoCanAskAnyone => string.Equals(SelectedWhoCanAsk, "anyone", StringComparison.OrdinalIgnoreCase);
    [ObservableProperty] public partial string ConnectorsEmptyDescription { get; private set; } = "";
    [ObservableProperty] public partial string ChatSearchQuery { get; set; } = "";
    [ObservableProperty] public partial bool HasNoFilteredChats { get; private set; }
    [ObservableProperty] public partial int NeedsCount { get; private set; }

    public bool HasNoBot => !HasBot;
    public bool HasNeedsCount => NeedsCount > 0;
    public string NeedsCountText => NeedsCount > 99 ? "99+" : NeedsCount.ToString();
    public bool HasNoWorkItems => !HasWorkItems;
    public bool HasNoMemory => !HasMemory;
    public bool HasNoConnectors => !HasConnectors;
    public string PauseButtonTooltip => AppLangResources.Get(IsBotPaused ? AppLangResourceKind.BotMenuResume : AppLangResourceKind.BotMenuPause);

    public string TabKey
    {
        get => Tab switch
        {
            BotRightTab.Channels => "channels",
            BotRightTab.Connectors => "connectors",
            BotRightTab.Chats => "chats",
            BotRightTab.Files => "files",
            _ => "home",
        };
        set => Tab = value switch
        {
            "channels" => BotRightTab.Channels,
            "connectors" => BotRightTab.Connectors,
            "chats" => BotRightTab.Chats,
            "files" => BotRightTab.Files,
            _ => BotRightTab.Home,
        };
    }

    public bool IsHomeTab => HasBot && Tab == BotRightTab.Home;
    public bool IsHomeOverview => IsHomeTab && !IsSettingsOpen;
    public bool IsHomeSettings => IsHomeTab && IsSettingsOpen;
    public bool IsChannelsTab => HasBot && Tab == BotRightTab.Channels;
    public bool IsConnectorsTab => HasBot && Tab == BotRightTab.Connectors;
    public bool IsChatsTab => HasBot && Tab == BotRightTab.Chats;
    public bool IsFilesTab => HasBot && Tab == BotRightTab.Files;

    partial void OnIsSettingsOpenChanged(bool value)
    {
        if (_remoteRow is not null && _shared!.IsSettingsOpen != value) _shared.IsSettingsOpen = value;
    }

    partial void OnTabChanged(BotRightTab value)
    {
        if (value != BotRightTab.Home && IsSettingsOpen)
        {
            IsSettingsOpen = false;
        }
        if (value != BotRightTab.Channels && SelectedChannelDetail is not null)
        {
            SelectedChannelDetail = null;
        }
    }

    partial void OnHasChannelsChanged(bool value) => OnPropertyChanged(nameof(HasNoChannels));
    partial void OnSelectedChannelDetailChanged(Channels.BotChannelDetailViewModel? value)
    {
        OnPropertyChanged(nameof(IsChannelListView));
        OnPropertyChanged(nameof(IsChannelDetailView));
    }

    partial void OnChatSearchQueryChanged(string value) => RebuildChats();
    partial void OnNeedsCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasNeedsCount));
        OnPropertyChanged(nameof(NeedsCountText));
    }
    partial void OnIsBotPausedChanged(bool value) => OnPropertyChanged(nameof(PauseButtonTooltip));
    partial void OnHasWorkItemsChanged(bool value) => OnPropertyChanged(nameof(HasNoWorkItems));
    partial void OnHasMemoryChanged(bool value) => OnPropertyChanged(nameof(HasNoMemory));
    partial void OnHasConnectorsChanged(bool value) => OnPropertyChanged(nameof(HasNoConnectors));

    partial void OnIsBotEnabledChanged(bool value)
    {
        if (_hydrating || CurrentBot is not { } bot) return;
        SetPaused(bot, !value);
    }

    partial void OnBotWorkingDirectoryChanged(string value)
    {
        if (!IsLocal) return;
        if (_hydrating || _bots.CurrentBot is not { } bot) return;
        var normalized = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        if (string.Equals(bot.WorkingDirectory, normalized, StringComparison.Ordinal)) return;
        _bots.UpdateBotSettings(bot.Id, b => b.WorkingDirectory = normalized);
    }

    partial void OnSelectedBotGroupChanged(string value)
    {
        if (!IsLocal) return;
        if (_hydrating || _bots.CurrentBot is not { } bot) return;
        var normalized = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        if (string.Equals(bot.Group, normalized, StringComparison.Ordinal)) return;
        _bots.UpdateBotSettings(bot.Id, b => b.Group = normalized);
    }

    partial void OnLookAroundEnabledChanged(bool value)
    {
        if (_hydrating || CurrentBot is not { } bot) return;
        UpdateSettings(bot, b => b.LookAroundEnabled = value);
    }

    partial void OnTidyUpMemoryEnabledChanged(bool value)
    {
        if (_hydrating || CurrentBot is not { } bot) return;
        UpdateSettings(bot, b => b.TidyUpMemoryEnabled = value);
    }

    partial void OnStaleAfterDaysKeyChanged(string value)
    {
        if (_hydrating || CurrentBot is not { } bot) return;
        if (int.TryParse(value, out var days) && days > 0)
        {
            UpdateSettings(bot, b => b.StaleAfterDays = days);
        }
    }

    partial void OnNotifyNeedsPermissionChanged(bool value)
    {
        if (_hydrating || CurrentBot is not { } bot) return;
        UpdateSettings(bot, b => b.NotifyNeedsPermission = value);
    }

    partial void OnAllowLocalBotDelegationChanged(bool value)
    {
        if (_hydrating || !IsLocal || CurrentBot is not { } bot) return;
        UpdateSettings(bot, b => b.AllowLocalBotDelegation = value);
    }

    partial void OnNotifyTaskCompletedChanged(bool value)
    {
        if (_hydrating || CurrentBot is not { } bot) return;
        UpdateSettings(bot, b => b.NotifyTaskCompleted = value);
    }

    partial void OnSelectedAgentIdChanged(string value)
    {
        if (_hydrating || string.IsNullOrWhiteSpace(value) || CurrentBot is not { } bot) return;
        if (string.Equals(bot.AgentId, value, StringComparison.OrdinalIgnoreCase)) return;
        UpdateSettings(bot, b =>
        {
            b.AgentId = value;
            b.Model = null;
            b.BackendRef = null;
        });
    }

    partial void OnSelectedBackendRefChanged(string value)
    {
        if (_hydrating || value is null || CurrentBot is not { } bot) return;
        if (!IsLocal && !CanChangeExtendedSettings) return;
        var normalized = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        if (string.Equals(bot.BackendRef, normalized, StringComparison.Ordinal)) return;
        UpdateSettings(bot, b => b.BackendRef = normalized);
    }

    partial void OnSelectedModelIdChanged(string value)
    {
        // A Select clears its binding to null while replacing options. The "follow agent" option has an empty string value.
        if (_hydrating || value is null || CurrentBot is not { } bot) return;
        if (!IsLocal && (!CanChangeExtendedSettings || value == NewBotDialogViewModel.CustomModelOption)) return;
        var normalized = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        if (string.Equals(bot.Model, normalized, StringComparison.Ordinal)) return;
        UpdateSettings(bot, b => b.Model = normalized);
    }

    partial void OnSelectedPermissionModeChanged(string value)
    {
        if (_hydrating || string.IsNullOrWhiteSpace(value) || CurrentBot is not { } bot) return;
        if (string.Equals(bot.PermissionMode, value, StringComparison.OrdinalIgnoreCase)) return;
        UpdateSettings(bot, b => b.PermissionMode = value);
    }

    partial void OnSelectedWhoCanAskChanged(string value)
    {
        OnPropertyChanged(nameof(IsWhoCanAskAnyone));
        if (_hydrating || string.IsNullOrWhiteSpace(value) || CurrentBot is not { } bot) return;
        if (string.Equals(bot.WhoCanAsk, value, StringComparison.OrdinalIgnoreCase)) return;
        UpdateSettings(bot, b => b.WhoCanAsk = value);
    }

    partial void OnNotifyUnableToCompleteChanged(bool value)
    {
        if (_hydrating || CurrentBot is not { } bot) return;
        UpdateSettings(bot, b => b.NotifyUnableToComplete = value);
    }

    private void BuildStaleDayOptions()
    {
        StaleDayOptions.Clear();
        foreach (var d in new[] { 3, 5, 7, 14 })
        {
            StaleDayOptions.Add(new SelectOption(d.ToString(), AppLangResources.Format(AppLangResourceKind.BotSettingsDays, d)));
        }

        PermissionOptions.Clear();
        foreach (var mode in PermissionModes)
        {
            PermissionOptions.Add(new SelectOption(mode, FormatPermissionMode(mode)));
        }

        WhoCanAskOptions.Clear();
        foreach (var scope in WhoCanAskModes)
        {
            WhoCanAskOptions.Add(new SelectOption(scope, FormatWhoCanAsk(scope)));
        }
    }

    /// <summary>Group options derive from the labels bots already use; groups are created via the "New bot group" dialog, never typed here.</summary>
    private void BuildBotGroupOptions(string? currentGroup)
    {
        BotGroupOptions.Clear();
        BotGroupOptions.Add(new SelectOption("", AppLangResources.Get(AppLangResourceKind.BotSettingsGroupNoGroup)));
        foreach (var group in _bots.Bots
            .Select(b => b.Group)
            .OfType<string>()
            .Select(g => g.Trim())
            .Where(g => g.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g, StringComparer.OrdinalIgnoreCase))
        {
            BotGroupOptions.Add(new SelectOption(group, group));
        }
        if (!string.IsNullOrWhiteSpace(currentGroup)
            && BotGroupOptions.All(o => !string.Equals(o.Value?.ToString(), currentGroup.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            BotGroupOptions.Add(new SelectOption(currentGroup.Trim(), currentGroup.Trim()));
        }
    }

    private void BuildAgentOptions(string? currentAgentId)
    {
        if (_remoteRow is not null)
        {
            var available = _shared!.AgentOptions;
            if (!AgentOptions.SequenceEqual(available))
            {
                AgentOptions.Clear();
                foreach (var opt in available) AgentOptions.Add(opt);
            }
            return;
        }
        var agents = AvailableAgentsForCycle().ToList();
        if (!string.IsNullOrWhiteSpace(currentAgentId)
            && !agents.Any(a => string.Equals(a.Id, currentAgentId, StringComparison.OrdinalIgnoreCase)))
        {
            var currentDef = _catalog.Find(currentAgentId);
            if (currentDef is not null)
            {
                agents.Insert(0, currentDef);
            }
        }

        var next = agents.Select(a => new SelectOption(a.Id, a.Name)).ToList();
        if (next.Count == 0 && !string.IsNullOrWhiteSpace(currentAgentId))
        {
            next.Add(new SelectOption(currentAgentId, currentAgentId));
        }

        if (AgentOptions.Count == next.Count
            && !AgentOptions.Where((opt, i) => opt.Value != next[i].Value || opt.Label != next[i].Label).Any())
        {
            return;
        }

        AgentOptions.Clear();
        foreach (var opt in next)
        {
            AgentOptions.Add(opt);
        }
    }

    private void BuildProviderOptions(string? agentId, string? currentBackendRef)
    {
        IReadOnlyList<SelectOption> next;
        if (_remoteRow is { } remote)
        {
            next = _shared?.ProviderOptionsFor(remote.HostId, agentId, currentBackendRef) ?? [];
        }
        else
        {
            var hostKey = _bots.CurrentBot?.HostDeviceKey;
            if (!string.IsNullOrWhiteSpace(hostKey) && hostKey.StartsWith("remote:", StringComparison.Ordinal))
            {
                next = _shared?.ProviderOptionsFor(hostKey["remote:".Length..], agentId, currentBackendRef) ?? [];
            }
            else
            {
                var definition = string.IsNullOrWhiteSpace(agentId) ? null : _catalog.Find(agentId);
                var compatibleProviders = definition is not null && _providers is not null && definition.SupportsManagedProviders
                    ? _providers.ListCompatibleProviders(definition)
                    : null;
                next = NewBotDialogViewModel.BuildLocalProviderSelectOptions(compatibleProviders, currentBackendRef);
            }
        }

        HasProviderOptions = next.Count > 1;
        if (ProviderOptions.Count == next.Count
            && !ProviderOptions.Where((opt, i) =>
                !Equals(opt.Value, next[i].Value)
                || opt.Label != next[i].Label
                || opt.Meta != next[i].Meta).Any())
        {
            return;
        }

        ProviderOptions.Clear();
        foreach (var opt in next)
        {
            ProviderOptions.Add(opt);
        }
    }

    private void BuildModelOptions(string? agentId, string? currentModel, string? backendRef = null)
    {
        IReadOnlyList<SelectOption> next;
        if (_remoteRow is { } remote)
        {
            next = _shared?.ModelOptionsFor(remote.HostId, agentId, currentModel, backendRef) ?? [];
        }
        else
        {
            var hostKey = _bots.CurrentBot?.HostDeviceKey;
            if (!string.IsNullOrWhiteSpace(hostKey) && hostKey.StartsWith("remote:", StringComparison.Ordinal))
            {
                next = _shared?.ModelOptionsFor(hostKey["remote:".Length..], agentId, currentModel, backendRef) ?? [];
            }
            else
            {
                var definition = string.IsNullOrWhiteSpace(agentId) ? null : _catalog.Find(agentId);
                var profile = definition is null ? null : _settings?.Current.Agents.ProfileOf(definition.Id);
                var discovered = definition is not null
                    && (NewBotDialogViewModel.IsLocalHostKey(hostKey)
                        || !string.Equals(definition.Capabilities.Model?.Discover?.Kind, "acp", StringComparison.OrdinalIgnoreCase))
                    && _discoveredModels.TryGetValue(definition.Id, out var cached) ? cached : null;
                var compatibleProviders = definition is not null && _providers is not null && NewBotDialogViewModel.IsLocalHostKey(hostKey)
                    ? _providers.ListCompatibleProviders(definition)
                    : null;
                next = NewBotDialogViewModel.BuildModelSelectOptions(definition, profile, discovered, currentModel, compatibleProviders, backendRef);
            }
        }

        HasModelOptions = next.Count > 0;
        if (ModelOptions.Count == next.Count
            && !ModelOptions.Where((opt, i) =>
                !Equals(opt.Value, next[i].Value)
                || opt.Label != next[i].Label
                || opt.Group != next[i].Group
                || opt.Meta != next[i].Meta).Any())
        {
            return;
        }

        ModelOptions.Clear();
        foreach (var opt in next)
        {
            ModelOptions.Add(opt);
        }
    }

    private void TriggerModelDiscovery(BotDefinition bot, bool force = false)
    {
        if (_disposed || _modelDiscovery is null || !IsLocal)
        {
            return;
        }
        var definition = _catalog.Find(bot.AgentId);
        var profile = definition is null ? null : _settings?.Current.Agents.ProfileOf(definition.Id);
        if (!NewBotDialogViewModel.CanDiscoverModels(definition, _scanner, bot.HostDeviceKey, out var executable, profile))
        {
            CancelModelDiscovery();
            return;
        }

        var key = $"{bot.Id}|{definition!.Id}|{bot.HostDeviceKey}";
        if (!force && string.Equals(_modelDiscoveryKey, key, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        CancelModelDiscovery();
        _modelDiscoveryKey = key;
        var cts = new CancellationTokenSource();
        _modelDiscoveryCts = cts;
        var ct = cts.Token;
        var envOverrides = NewBotDialogViewModel.BuildDiscoveryEnvironmentOverrides(definition, profile);

        _ = DiscoverModelsCoreAsync(bot.Id, definition, executable, envOverrides, ct);
    }

    private async Task DiscoverModelsCoreAsync(
        string botId,
        AgentDefinition definition,
        string executable,
        IReadOnlyDictionary<string, string> envOverrides,
        CancellationToken ct)
    {
        try
        {
            var found = await Task.Run(
                () => _modelDiscovery!.DiscoverAsync(definition, executable, false, ct, envOverrides),
                ct);
            if (found.Count == 0 || ct.IsCancellationRequested || _disposed)
            {
                return;
            }
            UiContext.Run(() =>
            {
                if (ct.IsCancellationRequested || _disposed) return;
                _discoveredModels[definition.Id] = found;
                var current = CurrentBot;
                if (current is null
                    || !string.Equals(current.Id, botId, StringComparison.Ordinal)
                    || !string.Equals(current.AgentId, definition.Id, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
                var wasHydrating = _hydrating;
                _hydrating = true;
                try
                {
                    BuildProviderOptions(current.AgentId, current.BackendRef);
                    SelectedBackendRef = HasProviderOptions ? (current.BackendRef ?? "") : "";
                    BuildModelOptions(current.AgentId, current.Model, current.BackendRef);
                    SelectedModelId = HasModelOptions ? (current.Model ?? "") : "";
                }
                finally
                {
                    _hydrating = wasHydrating;
                }
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch
        {
            // Model discovery is best-effort; built-in catalog options remain available.
        }
    }

    private void CancelModelDiscovery()
    {
        _modelDiscoveryKey = null;
        _modelDiscoveryCts?.Cancel();
        _modelDiscoveryCts?.Dispose();
        _modelDiscoveryCts = null;
    }

    public void Refresh()
    {
        var bot = CurrentBot;
        if (bot is null)
        {
            CancelModelDiscovery();
            HasBot = false;
            IsSettingsOpen = false;
            BotId = "";
            BotName = "";
            BotSlug = "bot";
            BotHomePath = "";
            BotWorkingDirectory = "";
            SelectedBotGroup = "";
            HasProviderOptions = false;
            ProviderOptions.Clear();
            SelectedBackendRef = "";
            HasModelOptions = false;
            ModelOptions.Clear();
            SelectedModelId = "";
            WorkItems.Clear();
            MemoryLines.Clear();
            Connectors.Clear();
            FilteredChats.Clear();
            RefreshScheduledTasks();
            Channels.Clear();
            SelectedChannelDetail = null;
            HasChannels = false;
            NeedsCount = 0;
            if (_loadedFilesRoot is not null)
            {
                _remoteFilesWatch?.Dispose();
                _remoteFilesWatch = null;
                _loadedFilesHost = null;
                _loadedFilesRoot = null;
                Files.Load(null);
                Search.SetRoot(null);
            }
            return;
        }

        if (!string.Equals(BotId, bot.Id, StringComparison.Ordinal))
        {
            IsSettingsOpen = false;
        }

        _hydrating = true;
        try
        {
            HasBot = true;
            BotId = bot.Id;
            BotName = bot.Name;
            BotSlug = bot.Slug;
            BotHomePath = _remoteRow is null ? _bots.Home.EnsureHome(bot) : _remoteRow.Message.HomePath;
            BotWorkingDirectory = bot.WorkingDirectory ?? "";
            BuildBotGroupOptions(bot.Group);
            SelectedBotGroup = bot.Group ?? "";
            BotInitial = bot.Name.Length > 0 ? bot.Name[..1].ToUpperInvariant() : "B";
            BotAvatarBrush = _remoteRow?.AvatarBrush ?? SolidColorBrush.Parse(bot.Color);
            BotAvatarImage = _remoteRow is null ? _icons?.Load(bot.Image) : _remoteRow.AvatarImage;
            HasBotAvatarImage = BotAvatarImage is not null;
            HasBotAvatarIcon = _remoteRow?.HasAvatarIcon ?? (!HasBotAvatarImage && !string.IsNullOrWhiteSpace(bot.Icon));
            ShowBotInitial = !HasBotAvatarImage && !HasBotAvatarIcon;
            BotAvatarIcon = NewBotDialogViewModel.ParseIcon(bot.Icon, LucideIconKind.Bot);
            BotAgentAccent = NewBotDialogViewModel.AgentAccent(bot.AgentId);
            BotAgentName = _catalog.Find(bot.AgentId)?.Name ?? bot.AgentId;
            BuildAgentOptions(bot.AgentId);
            SelectedAgentId = bot.AgentId;
            BuildProviderOptions(bot.AgentId, bot.BackendRef);
            SelectedBackendRef = HasProviderOptions ? (bot.BackendRef ?? "") : "";
            BuildModelOptions(bot.AgentId, bot.Model, bot.BackendRef);
            SelectedModelId = HasModelOptions ? (bot.Model ?? "") : "";
            BotHostDisplayName = _remoteRow is null ? FormatHostName(bot.HostDeviceKey) : _shared!.Hosts.FirstOrDefault(h => h.HostId == _remoteRow.HostId)?.Name ?? _remoteRow.HostId;
            PermissionModeLabel = FormatPermissionMode(bot.PermissionMode);
            SelectedPermissionMode = Array.IndexOf(PermissionModes, bot.PermissionMode) >= 0 ? bot.PermissionMode : "same_as_chat";
            WhoCanAskLabel = FormatWhoCanAsk(bot.WhoCanAsk);
            SelectedWhoCanAsk = Array.IndexOf(WhoCanAskModes, bot.WhoCanAsk) >= 0 ? bot.WhoCanAsk : "only_you";
            IsBotPaused = bot.IsPaused;
            IsBotEnabled = !bot.IsPaused;
            LookAroundEnabled = bot.LookAroundEnabled;
            LookAroundIntervalText = AppLangResources.Format(AppLangResourceKind.BotSettingsEveryHours, Math.Max(1, bot.LookAroundIntervalHours));
            TidyUpMemoryEnabled = bot.TidyUpMemoryEnabled;
            StaleAfterDaysKey = (bot.StaleAfterDays is 3 or 5 or 7 or 14 ? bot.StaleAfterDays : 5).ToString();
            NotifyNeedsPermission = bot.NotifyNeedsPermission;
            NotifyTaskCompleted = bot.NotifyTaskCompleted;
            AllowLocalBotDelegation = bot.AllowLocalBotDelegation;
            NotifyUnableToComplete = bot.NotifyUnableToComplete;

            HomeEmptyItemsDescription = AppLangResources.Format(AppLangResourceKind.BotHomeEmptyItemsDescription, bot.Name);
            HomeAutomationsHint = AppLangResources.Format(AppLangResourceKind.BotHomeAutomationsHint, bot.Name);
            ConnectorsEmptyDescription = AppLangResources.Format(AppLangResourceKind.BotConnectorsEmptyDescription, bot.Name);

            var memCount = IsLocal ? _bots.Home.CountMemoryFiles(bot) : _remoteRow!.Message.MemoryFileCount.GetValueOrDefault();
            MemoryFilesSummary = !IsLocal && _remoteRow?.Message.MemoryFileCount is null ? "—" : memCount > 0
                ? AppLangResources.Format(AppLangResourceKind.BotSettingsFileCount, memCount)
                : AppLangResources.Get(AppLangResourceKind.BotSettingsNone);

            var enabledConns = bot.Connectors.Count(c => c.Enabled);
            ConnectorsCountSummary = enabledConns > 0
                ? enabledConns.ToString()
                : AppLangResources.Get(AppLangResourceKind.BotSettingsNone);

            ToolsCountSummary = (4 + enabledConns).ToString();

            var skillCount = IsLocal ? _bots.Home.CountSkillEntries(bot) : _remoteRow!.Message.SkillCount.GetValueOrDefault();
            SkillsCountSummary = !IsLocal && _remoteRow?.Message.SkillCount is null ? "—" : skillCount > 0
                ? skillCount.ToString()
                : AppLangResources.Get(AppLangResourceKind.BotSettingsNone);
        }
        finally
        {
            _hydrating = false;
        }

        TriggerModelDiscovery(bot);

        var remote = _remoteRow;
        var soul = remote is null ? _bots.Home.ReadSoulSummary(bot) : remote.Message.SoulSummary ?? "";
        SoulSummary = soul;
        HasSoul = !string.IsNullOrWhiteSpace(soul);

        // Work items
        RefreshWorkItems();

        // Memory preview
        MemoryLines.Clear();
        foreach (var line in IsLocal ? _bots.Home.ReadMemoryLines(bot) : Array.Empty<string>())
        {
            MemoryLines.Add(line);
        }
        HasMemory = MemoryLines.Count > 0;

        // Connectors (preserve expanded edit state across non-save refreshes)
        var editingIds = Connectors.Where(c => c.IsEditing).Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        DisposeConnectors();
        foreach (var conn in bot.Connectors)
        {
            var item = new BotConnectorItemViewModel(
                bot.Id,
                conn,
                remote is null ? _bots : null,
                setEnabled: (id, enabled) =>
                {
                    if (remote is null) _bots.SetConnectorEnabled(bot.Id, id, enabled);
                    else _ = _shared!.RunPanelActionAsync(remote, (client, ct) => client.ToggleBotConnectorAsync(bot.Id, id, enabled, ct));
                },
                remove: id => { if (remote is null) _bots.RemoveConnector(bot.Id, id); },
                openUrl: url => _fileOpener.OpenUrl(url));
            if (editingIds.Contains(conn.Id))
            {
                item.IsEditing = true;
            }
            Connectors.Add(item);
        }
        HasConnectors = Connectors.Count > 0;

        RefreshScheduledTasks();
        RefreshChannels(bot);

        // Home files tree
        if (_loadedFilesHost != remote?.HostId || !string.Equals(_loadedFilesRoot, BotHomePath, StringComparison.Ordinal))
        {
            LoadHomeTree();
        }

        RefreshStatusAndChats();
    }

    private void RefreshWorkItems()
    {
        WorkItems.Clear();
        var bot = CurrentBot;
        if (bot is null)
        {
            HasWorkItems = false;
            return;
        }

        var remote = _remoteRow;
        var canManage = CanManageWorkItems;
        var ordered = bot.Items
            .OrderBy(item => item.Status switch
            {
                BotWorkItemStatus.NeedsYou => 0,
                BotWorkItemStatus.Working => 1,
                BotWorkItemStatus.Planned => 2,
                BotWorkItemStatus.Done => 3,
                BotWorkItemStatus.Canceled => 4,
                _ => 5,
            })
            .ThenByDescending(item => item.Number);

        var now = DateTimeOffset.Now;
        foreach (var item in ordered)
        {
            var linked = bot.Schedules.FirstOrDefault(s => !s.IsBuiltIn && !s.IsCompleted && s.Enabled && string.Equals(s.WorkItemId, item.Id, StringComparison.Ordinal));
            var linkedText = linked is not null ? BotScheduleFormatter.Describe(linked, now) : null;
            WorkItems.Add(new BotWorkItemCardViewModel(
                item,
                resolve: (id, opt) =>
                {
                    if (remote is null) _bots.ResolveWorkItem(bot.Id, id, opt);
                    else _ = _shared!.RunPanelActionAsync(remote, (client, ct) => client.ResolveBotItemAsync(bot.Id, id, opt, ct));
                },
                openChat: chatId => OpenRowChat(bot.Id, chatId, remote),
                canManage: canManage,
                edit: EditWorkItemAsync,
                setStatus: SetWorkItemStatus,
                delete: DeleteWorkItemAsync,
                linkedScheduleText: linkedText,
                openInCalendar: remote is null ? () => _bots.OpenCalendar(bot.Id) : null));
        }
        HasWorkItems = WorkItems.Count > 0;
    }

    [RelayCommand]
    private void OpenBotCalendar()
    {
        if (IsLocal && CurrentBot is { } bot)
        {
            _bots.OpenCalendar(bot.Id);
        }
    }

    [RelayCommand]
    private async Task CreateWorkItemAsync()
    {
        if (!CanManageWorkItems || CurrentBot is not { } bot) return;
        var remote = _remoteRow;
        var draft = await _dialogs.AskWorkItemAsync();
        if (draft is null || _disposed) return;

        if (remote is null)
        {
            var chatId = string.Equals(_bots.CurrentBot?.Id, bot.Id, StringComparison.Ordinal) ? _bots.CurrentChat?.Id : bot.ActiveChatId;
            var created = _bots.AddWorkItem(
                bot.Id,
                draft.Title,
                draft.Status,
                draft.Question,
                draft.Options,
                chatId,
                meta: null,
                startAt: draft.StartAt,
                dueAt: draft.DueAt,
                isAllDay: draft.IsAllDay);
            if (created is not null && draft.FollowUp is { } fu && _scheduler is not null)
            {
                var prompt = string.IsNullOrWhiteSpace(fu.Prompt)
                    ? $"Follow up on work item #{created.Number} \"{created.Title}\": check latest progress, update status/progress, and report blockers."
                    : fu.Prompt;
                try
                {
                    _scheduler.Create(
                        bot.Id,
                        prompt,
                        fu.Cron,
                        runAt: null,
                        title: $"Follow up: {created.Title}",
                        chatId: chatId ?? bot.HomeChatId,
                        createdBy: "user",
                        workItemId: created.Id,
                        startsAt: draft.StartAt,
                        endsAt: draft.DueAt is { } d && d > DateTimeOffset.UtcNow ? d : null,
                        stopWhenWorkItemClosed: true);
                }
                catch (ArgumentException)
                {
                }
            }
        }
        else
        {
            var chatId = _shared!.SelectedBot?.Key == remote.Key ? _shared.SelectedChat?.Id : bot.HomeChatId;
            await _shared.RunPanelActionAsync(remote, (client, ct) => client.CreateBotItemAsync(new CreateBotItemMessage
            {
                BotId = bot.Id,
                Title = draft.Title,
                Status = BotWorkItemStatusFormatter.WireValue(draft.Status),
                Question = draft.Question,
                Options = [.. draft.Options],
                ChatId = chatId,
            }, ct));
        }
    }

    private async Task EditWorkItemAsync(string itemId)
    {
        if (!CanManageWorkItems || CurrentBot is not { } bot) return;
        var existing = bot.Items.FirstOrDefault(i => string.Equals(i.Id, itemId, StringComparison.Ordinal));
        if (existing is null) return;
        var remote = _remoteRow;

        var draft = await _dialogs.AskWorkItemAsync(existing);
        if (draft is null || _disposed) return;

        if (remote is null)
        {
            _bots.UpdateWorkItem(
                bot.Id,
                itemId,
                title: draft.Title,
                status: draft.Status,
                question: draft.Question,
                updateQuestion: true,
                options: draft.Options,
                updateOptions: true,
                startAt: draft.StartAt,
                updateStartAt: true,
                dueAt: draft.DueAt,
                updateDueAt: true,
                isAllDay: draft.IsAllDay);
        }
        else
        {
            await _shared!.RunPanelActionAsync(remote, (client, ct) => client.UpdateBotItemAsync(new UpdateBotItemMessage
            {
                BotId = bot.Id,
                ItemId = itemId,
                Title = draft.Title,
                Status = BotWorkItemStatusFormatter.WireValue(draft.Status),
                Question = draft.Question,
                UpdateQuestion = true,
                Options = [.. draft.Options],
                UpdateOptions = true,
            }, ct));
        }
    }

    private void SetWorkItemStatus(string itemId, BotWorkItemStatus status)
    {
        if (!CanManageWorkItems || CurrentBot is not { } bot) return;
        if (_remoteRow is { } remote)
        {
            _ = _shared!.RunPanelActionAsync(remote, (client, ct) => client.UpdateBotItemAsync(new UpdateBotItemMessage
            {
                BotId = bot.Id,
                ItemId = itemId,
                Status = BotWorkItemStatusFormatter.WireValue(status),
            }, ct));
        }
        else
        {
            _bots.SetWorkItemStatus(bot.Id, itemId, status);
        }
    }

    private async Task DeleteWorkItemAsync(string itemId)
    {
        if (!CanManageWorkItems || CurrentBot is not { } bot) return;
        var existing = bot.Items.FirstOrDefault(i => string.Equals(i.Id, itemId, StringComparison.Ordinal));
        if (existing is null) return;
        var remote = _remoteRow;

        var ok = await _dialogs.ConfirmAsync(
            AppLangResources.Format(AppLangResourceKind.BotWorkItemDeleteConfirmTitle, existing.Number),
            AppLangResources.Format(AppLangResourceKind.BotWorkItemDeleteConfirmBody, existing.Title),
            AppLangResources.Get(AppLangResourceKind.BotWorkItemDelete),
            isDanger: true);
        if (!ok || _disposed) return;

        if (remote is null)
        {
            _bots.DeleteWorkItem(bot.Id, itemId);
        }
        else
        {
            await _shared!.RunPanelActionAsync(remote, (client, ct) => client.DeleteBotItemAsync(bot.Id, itemId, ct));
        }
    }

    private void RefreshStatusAndChats()
    {
        var bot = CurrentBot;
        if (bot is null) return;

        var working = bot.Items.Any(i => i.Status == BotWorkItemStatus.Working)
            || bot.Chats.Where(c => c.Kind != BotChatKind.GroupMember)
                .Any(c => c.Status == BotChatStatus.Working || (Activity is not null && Activity.Of(c.Id) == ItemActivity.Working));
        IsBotWorking = working;
        BotStatusText = bot.IsPaused
            ? AppLangResources.Get(AppLangResourceKind.BotStatusPaused)
            : working
                ? AppLangResources.Get(AppLangResourceKind.BotStatusWorking)
                : AppLangResources.Get(AppLangResourceKind.BotStatusIdle);

        if (!bot.IsPaused && bot.LookAroundEnabled)
        {
            var scheduled = bot.Schedules.FirstOrDefault(s => s.Kind == BotScheduleKinds.LookAround && s.Enabled)?.NextRunAt;
            var nextRun = scheduled is { } at ? BotScheduleFormatter.FormatWhen(at, DateTimeOffset.Now) : ComputeNextLookAroundTime(bot.LookAroundIntervalHours);
            var nextPart = AppLangResources.Format(AppLangResourceKind.BotHomeNextLookAround, nextRun);
            BotStatusLine = $"{BotStatusText} · {nextPart}";
        }
        else
        {
            BotStatusLine = $"{BotStatusText} · {BotAgentName}";
        }

        var now = DateTimeOffset.UtcNow;
        NeedsCount = bot.Items.Count(i => i.Status == BotWorkItemStatus.NeedsYou)
            + bot.Channels.Where(c => c.Enabled).Sum(c => c.Access.PendingRequests.Count(r => r.ExpiresAt > now))
            + bot.Chats.Where(c => c.Kind != BotChatKind.GroupMember)
                .Count(c => c.Status == BotChatStatus.NeedsYou || (Activity is not null && Activity.Of(c.Id) == ItemActivity.Waiting));

        RebuildChats();
    }

    private void RebuildChats()
    {
        FilteredChats.Clear();
        var bot = CurrentBot;
        if (bot is null)
        {
            HasNoFilteredChats = true;
            return;
        }

        var query = ChatSearchQuery.Trim();
        var remote = _remoteRow;
        var activeChatId = remote is null ? _bots.CurrentChat?.Id : _shared!.SelectedChat?.Id;
        var ordered = bot.Chats
            .Where(c => c.Kind != BotChatKind.GroupMember)
            .OrderByDescending(c => c.IsOpen)
            .ThenByDescending(c => c.LastActivityAt)
            .Where(c => query.Length == 0
                || c.DisplayTitle.Contains(query, StringComparison.OrdinalIgnoreCase)
                || (c.Subtitle?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false))
            .ToList();

        foreach (var chat in ordered)
        {
            var chatWorking = chat.Status == BotChatStatus.Working
                || (Activity is not null && Activity.Of(chat.Id) == ItemActivity.Working);
            var chatNeeds = chat.Status == BotChatStatus.NeedsYou
                || (Activity is not null && Activity.Of(chat.Id) == ItemActivity.Waiting);

            FilteredChats.Add(new BotChatRowViewModel(
                bot,
                chat,
                isSelected: chat.Id == activeChatId,
                isWorking: chatWorking,
                needsInput: chatNeeds,
                open: row => OpenRowChat(row.BotId, row.ChatId, remote),
                rename: row => remote is null ? RenameChatAsync(row)
                    : RemoteChat(remote, row.ChatId)?.RenameCommand.ExecuteAsync(null) ?? Task.CompletedTask,
                close: row =>
                {
                    if (remote is null) _bots.CloseChat(row.BotId, row.ChatId);
                    else RemoteChat(remote, row.ChatId)?.CloseChatCommand.Execute(null);
                },
                delete: row =>
                {
                    if (remote is null) _bots.DeleteChat(row.BotId, row.ChatId);
                    else RemoteChat(remote, row.ChatId)?.DeleteChatCommand.Execute(null);
                },
                commitRename: remote is null
                    ? (row, title) => _bots.RenameChat(row.BotId, row.ChatId, title)
                    : null));
        }

        HasNoFilteredChats = FilteredChats.Count == 0;
    }

    /// <summary>Lists the schedules the bot (or its owner) made; built-in automations have their own rows.</summary>
    private void RefreshScheduledTasks()
    {
        ScheduledTasks.Clear();
        var bot = CurrentBot;
        if (IsLocal && bot is not null && _scheduler is not null)
        {
            var now = DateTimeOffset.Now;
            var custom = bot.Schedules
                .Where(s => !s.IsBuiltIn && !s.IsCompleted)
                .OrderByDescending(s => s.Enabled)
                .ThenBy(s => s.NextRunAt ?? DateTimeOffset.MaxValue);
            foreach (var schedule in custom)
            {
                ScheduledTasks.Add(new BotScheduleRowViewModel(
                    bot,
                    schedule,
                    now,
                    _scheduler,
                    openChat: chatId => OpenLocalBotChat(bot.Id, chatId)));
            }
            ScheduledTasksHint = AppLangResources.Format(AppLangResourceKind.BotScheduledTasksHint, bot.Name);
        }
        HasScheduledTasks = ScheduledTasks.Count > 0;
    }

    private SharedBotChatRowViewModel? RemoteChat(SharedBotRowViewModel owner, string chatId) =>
        _remoteRow?.Key == owner.Key ? _remoteRow.Chats.FirstOrDefault(c => c.Id == chatId) : null;

    private void OpenRowChat(string botId, string chatId, SharedBotRowViewModel? owner)
    {
        if (owner is null) OpenLocalBotChat(botId, chatId);
        else RemoteChat(owner, chatId)?.OpenCommand.Execute(null);
    }

    private void OpenLocalBotChat(string botId, string chatId)
    {
        if (Composition.AppHost.Services.GetService(typeof(Windows.IDetachedWindowService)) is Windows.IDetachedWindowService detached
            && detached.FocusIfOpen(Windows.DetachedWindowKeys.ForItem(chatId)))
        {
            return;
        }
        _bots.OpenChat(botId, chatId);
    }

    private void LoadHomeTree()
    {
        _remoteFilesWatch?.Dispose();
        _remoteFilesWatch = null;
        _loadedFilesRoot = BotHomePath;
        _loadedFilesHost = _remoteRow?.HostId;
        if (_remoteRow is null)
        {
            Files.Load(BotHomePath);
            Search.SetRoot(BotHomePath);
            return;
        }
        Search.SetRoot(null);
        if (_hostFiles is null || string.IsNullOrEmpty(BotHomePath))
        {
            Files.Load(null);
            return;
        }
        var tree = _hostFiles.TreeOfHost(_remoteRow.HostId);
        var owner = _remoteRow.Key;
        _remoteFilesWatch = tree.Watch(BotHomePath, path => UiContext.Run(() =>
        {
            if (_remoteRow?.Key == owner) Files.RefreshDirectory(path);
        }));
        Files.Load(BotHomePath, tree);
    }

    private void OpenBotFile(string path, int? line = null, int? column = null, int? length = null)
    {
        if (CurrentBot is not { } bot) return;
        if (_remoteRow is { } row) _ = _shared!.OpenPanelFileAsync(row, path);
        else _bots.OpenFile(bot.Id, path, line, column, length);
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

    [RelayCommand]
    private void OpenSettings()
    {
        if (CurrentBot is { } bot)
        {
            _hydrating = true;
            try
            {
                BuildAgentOptions(bot.AgentId);
                SelectedAgentId = bot.AgentId;
                BuildProviderOptions(bot.AgentId, bot.BackendRef);
                SelectedBackendRef = HasProviderOptions ? (bot.BackendRef ?? "") : "";
                BuildModelOptions(bot.AgentId, bot.Model, bot.BackendRef);
                SelectedModelId = HasModelOptions ? (bot.Model ?? "") : "";
            }
            finally
            {
                _hydrating = false;
            }
            TriggerModelDiscovery(bot, force: true);
        }
        Tab = BotRightTab.Home;
        IsSettingsOpen = true;
    }

    public void OpenSettingsFor(string botId)
    {
        if (CurrentBot?.Id != botId)
        {
            _bots.SelectBot(botId);
        }
        if (BotId != botId)
        {
            Refresh();
        }
        OpenSettings();
    }

    [RelayCommand]
    private void CloseSettings() => IsSettingsOpen = false;

    [RelayCommand]
    private async Task EditAvatarAsync()
    {
        if (!IsLocal) return;
        if (CurrentBot is not { } bot) return;
        var choice = await _dialogs.AskBotAvatarAsync(bot);
        if (choice is null) return;
        var previousImage = bot.Image;
        _bots.SetBotAppearance(bot.Id, choice.Color, choice.Icon, choice.Image);
        if (previousImage is not null && !string.Equals(previousImage, choice.Image, StringComparison.Ordinal))
        {
            _icons?.Delete(previousImage);
        }
    }

    [RelayCommand]
    private async Task OpenShareAsync()
    {
        if (!IsLocal) return;
        if (CurrentBot is not { } bot) return;
        await _dialogs.ShowBotShareAsync(bot, _bots);
    }

    [RelayCommand]
    private void CycleAgent()
    {
        if (!IsLocal) return;
        if (CurrentBot is not { } bot || _catalog.Definitions.Count == 0) return;
        var list = AvailableAgentsForCycle();
        if (list.Count == 0) return;
        var idx = -1;
        for (var i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i].Id, bot.AgentId, StringComparison.OrdinalIgnoreCase))
            {
                idx = i;
                break;
            }
        }
        var next = list[(idx + 1) % list.Count];
        if (string.Equals(bot.AgentId, next.Id, StringComparison.OrdinalIgnoreCase)) return;
        UpdateSettings(bot, b =>
        {
            b.AgentId = next.Id;
            b.Model = null;
        });
    }

    private IReadOnlyList<Octopus.Core.Agents.AgentDefinition> AvailableAgentsForCycle()
    {
        if (_scanner is not null)
        {
            var agentSettings = _settings?.Current.Agents;
            var installed = _scanner.Current.Installations
                .Select(i => _catalog.Find(i.AgentId))
                .OfType<Octopus.Core.Agents.AgentDefinition>()
                .Where(d => agentSettings is null || agentSettings.ProfileOf(d.Id).Enabled)
                .DistinctBy(d => d.Id, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (installed.Count > 0)
            {
                return installed;
            }
        }
        return _catalog.Definitions;
    }

    [RelayCommand]
    private void CyclePermissionMode()
    {
        if (CurrentBot is not { } bot) return;
        var idx = Array.IndexOf(PermissionModes, bot.PermissionMode);
        var next = PermissionModes[(idx + 1 + PermissionModes.Length) % PermissionModes.Length];
        UpdateSettings(bot, b => b.PermissionMode = next);
    }

    [RelayCommand]
    private void CycleWhoCanAsk()
    {
        if (CurrentBot is not { } bot) return;
        var idx = Array.IndexOf(WhoCanAskModes, bot.WhoCanAsk);
        var next = WhoCanAskModes[(idx + 1 + WhoCanAskModes.Length) % WhoCanAskModes.Length];
        UpdateSettings(bot, b => b.WhoCanAsk = next);
    }

    [RelayCommand]
    private void OpenConnectorsTab()
    {
        IsSettingsOpen = false;
        Tab = BotRightTab.Connectors;
    }

    [RelayCommand]
    private void RevealSkillsFolder()
    {
        if (!IsLocal) return;
        if (CurrentBot is not { } bot) return;
        _bots.Home.EnsureHome(bot);
        _fileOpener.Reveal(_bots.Home.GetSkillsDirectory(bot));
    }

    [RelayCommand]
    private async Task RenameBotAsync()
    {
        if (CurrentBot is not { } bot) return;
        var remote = _remoteRow;
        var name = await _dialogs.AskNameAsync(
            AppLangResources.Get(AppLangResourceKind.BotRenameTitle),
            AppLangResources.Get(AppLangResourceKind.BotDialogNameLabel),
            bot.Name,
            AppLangResources.Get(AppLangResourceKind.Save));
        if (!string.IsNullOrWhiteSpace(name))
        {
            if (remote is null) _bots.RenameBot(bot.Id, name);
            else await _shared!.ApplyPanelSettingsAsync(remote, b => b.Name = name);
        }
    }

    [RelayCommand]
    private async Task DeleteBotAsync()
    {
        if (CurrentBot is not { } bot) return;
        var remote = _remoteRow;
        var ok = await _dialogs.ConfirmAsync(
            AppLangResources.Format(AppLangResourceKind.BotDeleteConfirmTitle, bot.Name),
            AppLangResources.Get(AppLangResourceKind.BotDeleteConfirmBody),
            AppLangResources.Get(AppLangResourceKind.BotMenuDelete),
            isDanger: true);
        if (ok)
        {
            IsSettingsOpen = false;
            if (remote is null)
            {
                var channels = bot.Channels.ToArray();
                _bots.DeleteBot(bot.Id);
                foreach (var ch in channels)
                {
                    if (_channelRuntime is not null)
                    {
                        await _channelRuntime.CleanupBindingAsync(ch.Id, ch.ProviderId);
                    }
                    else
                    {
                        _channelStore?.Delete(ch.Id);
                    }
                }
            }
            else
            {
                await _shared!.RunPanelActionAsync(remote, (client, ct) => client.DeleteBotAsync(bot.Id, ct));
            }
        }
    }

    [RelayCommand]
    private void EditSoul()
    {
        if (CurrentBot is not { } bot) return;
        if (_remoteRow is { } row)
        {
            _ = _shared!.OpenPanelFileAsync(row, SharedBotsViewModel.HomeFile(row.Message.HomePath, "SOUL.md"));
            return;
        }
        _bots.Home.EnsureHome(bot);
        _bots.OpenFile(bot.Id, _bots.Home.GetSoulPath(bot));
    }

    [RelayCommand]
    private void EditMemory()
    {
        if (CurrentBot is not { } bot) return;
        if (_remoteRow is { } row)
        {
            _ = _shared!.OpenPanelFileAsync(row, SharedBotsViewModel.HomeFile(row.Message.HomePath, "MEMORY.md"));
            return;
        }
        _bots.Home.EnsureHome(bot);
        _bots.OpenFile(bot.Id, _bots.Home.GetMemoryPath(bot));
    }

    [RelayCommand]
    private void TogglePause()
    {
        if (CurrentBot is not { } bot) return;
        SetPaused(bot, !bot.IsPaused);
    }

    [RelayCommand]
    private void RevealHomeFolder()
    {
        if (!IsLocal) return;
        if (CurrentBot is not { } bot) return;
        var path = _bots.Home.EnsureHome(bot);
        _fileOpener.Reveal(path);
    }

    [RelayCommand]
    private async Task ChooseBotWorkingDirectoryAsync()
    {
        if (_pickers is null || _bots.CurrentBot is not { } bot) return;
        var picked = await _pickers.PickFolderAsync();
        if (!string.IsNullOrWhiteSpace(picked))
        {
            BotWorkingDirectory = picked;
        }
    }

    [RelayCommand]
    private void ClearBotWorkingDirectory() => BotWorkingDirectory = "";

    [RelayCommand]
    private void NewChat()
    {
        if (CurrentBot is not { } bot) return;
        if (IsLocal) _bots.CreateChat(bot.Id);
        else _shared!.NewChatCommand.Execute(null);
    }

    [RelayCommand]
    private async Task OpenConnectorCatalogAsync()
    {
        if (!IsLocal) return;
        if (CurrentBot is not { } bot) return;
        await _dialogs.ShowConnectorCatalogAsync(bot, _bots);
    }

    private void OnChannelStatusChanged(Channels.ChannelRuntimeStatus status) => UiContext.Run(() =>
    {
        if (_disposed || CurrentBot is not { } bot) return;
        if (!string.Equals(bot.Id, status.BotId, StringComparison.Ordinal)) return;
        RefreshChannels(bot);
    });

    private void RefreshChannels(BotDefinition bot)
    {
        Channels.Clear();
        OfficialChannelProviders.Clear();
        if (_channelRuntime is not null)
        {
            foreach (var p in _channelRuntime.DiscoverProviders().Where(p => p.IsBuiltin))
            {
                OfficialChannelProviders.Add(p);
            }
            foreach (var binding in bot.Channels)
            {
                var provider = _channelRuntime.FindProvider(binding.ProviderId);
                var status = _channelRuntime.GetStatus(binding.Id);
                var caps = _channelRuntime.ResolveCapabilities(binding.Id);
                Channels.Add(new Channels.BotChannelCardViewModel(
                    bot,
                    binding,
                    status,
                    provider,
                    caps,
                    setEnabled: (id, enabled) =>
                    {
                        _bots.MutateChannels(bot.Id, list =>
                        {
                            var b = list.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.Ordinal));
                            if (b is null || b.Enabled == enabled) return false;
                            b.Enabled = enabled;
                            return true;
                        });
                    },
                    openDetail: id => OpenChannelDetail(bot.Id, id),
                    reconnect: id => _ = _channelRuntime.RestartChannelAsync(id)));
            }
        }
        HasChannels = Channels.Count > 0;
        if (SelectedChannelDetail is { } detail)
        {
            if (bot.Channels.Any(c => string.Equals(c.Id, detail.BindingId, StringComparison.Ordinal)))
            {
                detail.Refresh();
            }
            else
            {
                SelectedChannelDetail = null;
            }
        }
    }

    private void OpenChannelDetail(string botId, string bindingId)
    {
        if (_channelRuntime is null || _channelStore is null) return;
        SelectedChannelDetail = new Channels.BotChannelDetailViewModel(
            botId,
            bindingId,
            _bots,
            _channelStore,
            _channelRuntime,
            goBack: () => SelectedChannelDetail = null,
            copyToClipboard: text =>
            {
                try
                {
                    if (Composition.AppHost.Get<IWindowAccessor>().Window?.Clipboard is { } cb)
                    {
                        _ = cb.SetTextAsync(text);
                    }
                }
                catch { }
            },
            removeChannel: id => RemoveChannelAsync(botId, id));
    }

    private async Task RemoveChannelAsync(string botId, string bindingId)
    {
        var bot = _bots.Bots.FirstOrDefault(b => string.Equals(b.Id, botId, StringComparison.Ordinal));
        var binding = bot?.Channels.FirstOrDefault(c => string.Equals(c.Id, bindingId, StringComparison.Ordinal));
        var label = binding?.DisplayName ?? bindingId;
        var confirmed = await _dialogs.ConfirmAsync(
            $"{AppLangResources.Get(AppLangResourceKind.BotChannelRemove)}: {label}",
            label,
            AppLangResources.Get(AppLangResourceKind.BotChannelRemove),
            isDanger: true);
        if (!confirmed) return;

        _bots.MutateChannels(botId, list => list.RemoveAll(c => string.Equals(c.Id, bindingId, StringComparison.Ordinal)) > 0);
        if (_channelRuntime is not null)
        {
            await _channelRuntime.CleanupBindingAsync(bindingId, binding?.ProviderId);
        }
        else
        {
            _channelStore?.Delete(bindingId);
        }
        SelectedChannelDetail = null;
    }

    [RelayCommand]
    private async Task OpenChannelWizardAsync(string? providerId = null)
    {
        if (!IsLocal || CurrentBot is not { } bot || _channelRuntime is null) return;
        await _dialogs.ShowChannelSetupAsync(
            bot,
            _bots,
            _channelRuntime,
            providerId,
            openUrl: url => _fileOpener.OpenUrl(url),
            openMarketplace: () => OpenChannelsMarketplace());
    }

    [RelayCommand]
    private void OpenChannelsMarketplace()
    {
        try
        {
            if (Composition.AppHost.Services.GetService(typeof(Plugins.Marketplace.PluginMarketplaceViewModel))
                is Plugins.Marketplace.PluginMarketplaceViewModel market)
            {
                market.OpenCategory("channels");
                return;
            }
            Composition.AppHost.Get<Shell.ISettingsNavigator>().OpenSettings("plugins");
        }
        catch { }
    }

    [RelayCommand]
    private void RefreshFiles()
    {
        if (string.IsNullOrWhiteSpace(BotHomePath)) return;
        LoadHomeTree();
    }

    private static string ComputeNextLookAroundTime(int intervalHours)
    {
        var step = Math.Clamp(intervalHours, 1, 24);
        var now = DateTimeOffset.Now;
        var nextHour = ((now.Hour / step) + 1) * step;
        var target = now.Date.AddHours(nextHour);
        return target.ToString("HH:mm");
    }

    private static string FormatHostName(string? key)
    {
        if (string.IsNullOrWhiteSpace(key) || string.Equals(key, "local", StringComparison.OrdinalIgnoreCase))
        {
            return AppLangResources.Get(AppLangResourceKind.NewProjectLocalMachine);
        }
        if (key.StartsWith("ssh:", StringComparison.OrdinalIgnoreCase)) return key[4..];
        if (key.StartsWith("remote:", StringComparison.OrdinalIgnoreCase)) return key[7..];
        return key;
    }

    private static string FormatPermissionMode(string? mode) => mode switch
    {
        "ask" => AppLangResources.Get(AppLangResourceKind.BotSettingsPermissionAsk),
        "read_only" => AppLangResources.Get(AppLangResourceKind.BotSettingsPermissionReadOnly),
        "auto" => AppLangResources.Get(AppLangResourceKind.BotSettingsPermissionAuto),
        _ => AppLangResources.Get(AppLangResourceKind.BotSettingsPermissionSameAsChat),
    };

    private static string FormatWhoCanAsk(string? scope) => scope switch
    {
        "members" => AppLangResources.Get(AppLangResourceKind.BotSettingsWhoMembers),
        "anyone" => AppLangResources.Get(AppLangResourceKind.BotSettingsWhoAnyone),
        _ => AppLangResources.Get(AppLangResourceKind.BotSettingsWhoOnlyYou),
    };
}
