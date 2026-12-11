using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.Common;
using Octopus.App.Localization;
using Octopus.App.Remote;
using Octopus.App.Services;
using Octopus.Core.Projects;
using Octopus.Remote.Client;
using Octopus.Remote.Protocol;
using TKCode.Arc;
using TKCode.Arc.Icons.Lucide;

namespace Octopus.App.Bots.Remote;

public sealed partial class SharedBotRowViewModel : ObservableObject
{
    private bool _isSelected;
    private bool _hostOnline;
    private bool _isExpanded;
    private Bitmap? _avatarImage;
    public SharedBotRowViewModel(string hostId, BotMessage message, Action<SharedBotRowViewModel>? select = null,
        Func<SharedBotRowViewModel, Task>? newChat = null, Action<SharedBotRowViewModel>? settings = null)
    {
        HostId = hostId;
        Message = message;
        SelectCommand = new RelayCommand(() => select?.Invoke(this));
        NewChatCommand = new AsyncRelayCommand(() => newChat?.Invoke(this) ?? Task.CompletedTask);
        OpenSettingsCommand = new RelayCommand(() => settings?.Invoke(this));
        AvatarBrush = Color.TryParse(message.Color, out var color) ? new SolidColorBrush(color) : Brushes.SlateGray;
        AvatarIcon = NewBotDialogViewModel.ParseIcon(message.Icon, LucideIconKind.Bot);
    }
    public string HostId { get; }
    public BotMessage Message { get; }
    public string Key => HostId + ":" + Id;
    public string Id => Message.Id;
    public string Name => Message.Name;
    public string Initial => string.IsNullOrWhiteSpace(Name) ? "B" : Name[..1].ToUpperInvariant();
    public IBrush AvatarBrush { get; }
    public LucideIconKind AvatarIcon { get; }
    public Bitmap? AvatarImage
    {
        get => _avatarImage;
        set
        {
            if (!SetProperty(ref _avatarImage, value)) return;
            OnPropertyChanged(nameof(HasAvatarImage));
            OnPropertyChanged(nameof(HasAvatarIcon));
            OnPropertyChanged(nameof(ShowInitial));
            OnPropertyChanged(nameof(AvatarHint));
        }
    }
    public bool HasAvatarImage => AvatarImage is not null;
    public bool HasAvatarIcon => !HasAvatarImage && !string.IsNullOrWhiteSpace(Message.Icon);
    public bool ShowInitial => !HasAvatarImage && !HasAvatarIcon;
    public string AvatarHint => !HasAvatarImage && !string.IsNullOrWhiteSpace(Message.Image) ? "主机上的自定义头像暂不可用" : Name;
    public bool IsPaused => Message.IsPaused;
    public ObservableCollection<SharedBotChatRowViewModel> Chats { get; } = [];
    public string Detail => $"{Message.AgentId} · {Message.Chats.Count} 个会话";
    public IRelayCommand SelectCommand { get; }
    public IAsyncRelayCommand NewChatCommand { get; }
    public IRelayCommand OpenSettingsCommand { get; }
    public bool IsSelected
    {
        get => _isSelected;
        set { if (SetProperty(ref _isSelected, value)) OnPropertyChanged(nameof(IsCurrent)); }
    }
    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (!SetProperty(ref _isExpanded, value)) return;
            OnPropertyChanged(nameof(ShowCollapsedNeeds));
            OnPropertyChanged(nameof(ShowCollapsedWorking));
        }
    }
    public bool HostOnline
    {
        get => _hostOnline;
        set
        {
            if (!SetProperty(ref _hostOnline, value)) return;
            OnPropertyChanged(nameof(HostStatus));
            foreach (var chat in Chats) chat.HostOnline = value;
        }
    }
}

public sealed partial class SharedBotHostViewModel : ObservableObject
{
    public SharedBotHostViewModel(string hostId, string name)
    {
        HostId = hostId;
        Name = name;
    }
    public string HostId { get; }
    public ObservableCollection<SharedBotRowViewModel> Bots { get; } = [];
    public ObservableCollection<SharedBotRowViewModel> VisibleBots { get; } = [];
    [ObservableProperty] public partial string Name { get; set; }
    [ObservableProperty] public partial string Status { get; set; } = "未连接";
    [ObservableProperty] public partial bool IsConnected { get; set; }
    [ObservableProperty] public partial string SearchQuery { get; set; } = "";
    partial void OnSearchQueryChanged(string value)
    {
        ApplyBotFilter();
        ApplyGroupFilter();
    }
    public void ApplyBotFilter()
    {
        var query = SearchQuery.Trim();
        VisibleBots.Clear();
        foreach (var bot in Bots.Where(b => query.Length == 0 || b.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
            || b.Chats.Any(c => c.Title.Contains(query, StringComparison.OrdinalIgnoreCase))))
        {
            if (query.Length > 0) bot.IsExpanded = true;
            VisibleBots.Add(bot);
        }
    }
    partial void OnIsConnectedChanged(bool value)
    {
        foreach (var bot in Bots) bot.HostOnline = value;
    }
}

public sealed partial class SharedBotChatRowViewModel : ObservableObject
{
    private bool _isSelected;
    private bool _hostOnline;
    public SharedBotChatRowViewModel(BotChatMessage message, Action<SharedBotChatRowViewModel>? open = null,
        Func<SharedBotChatRowViewModel, Task>? rename = null, Func<SharedBotChatRowViewModel, Task>? close = null,
        Func<SharedBotChatRowViewModel, Task>? delete = null)
    {
        Message = message;
        OpenCommand = new RelayCommand(() => open?.Invoke(this));
        RenameCommand = new AsyncRelayCommand(() => rename?.Invoke(this) ?? Task.CompletedTask);
        CloseChatCommand = new AsyncRelayCommand(() => close?.Invoke(this) ?? Task.CompletedTask);
        DeleteChatCommand = new AsyncRelayCommand(() => delete?.Invoke(this) ?? Task.CompletedTask);
    }
    public BotChatMessage Message { get; }
    public string Id => Message.Id;
    public string Title => Message.Title;
    public string? Subtitle => !Message.IsOpen ? "已关闭" : Message.Subtitle;
    public bool HasSubtitle => !string.IsNullOrWhiteSpace(Subtitle);
    public string TimeText => BotChatRowViewModel.FormatRelativeTime(Message.LastActivityAt);
    public bool IsWorking => Message.Activity == ItemActivities.Working;
    public bool NeedsYou => Message.Activity == ItemActivities.Waiting;
    public bool ShowTime => !IsWorking && !NeedsYou;
    public bool CanDelete => Message.Kind != "home";
    public LucideIconKind Icon => Message.Kind switch
    {
        "home" => LucideIconKind.House,
        "automation" => LucideIconKind.Clock,
        "connector" => LucideIconKind.Plug,
        _ => LucideIconKind.MessageSquare,
    };
    public string Detail => $"{(Message.IsOpen ? Message.Activity : "已关闭")} · {Message.LastActivityAt.ToLocalTime():MM-dd HH:mm}";
    public bool IsSelected { get => _isSelected; set => SetProperty(ref _isSelected, value); }
    public bool HostOnline { get => _hostOnline; set => SetProperty(ref _hostOnline, value); }
    public IRelayCommand OpenCommand { get; }
    public IAsyncRelayCommand RenameCommand { get; }
    public IAsyncRelayCommand CloseChatCommand { get; }
    public IAsyncRelayCommand DeleteChatCommand { get; }
}

/// <summary>A controller-side projection only. Bot state, files, credentials and execution stay on the selected host.</summary>
public sealed partial class SharedBotsViewModel : ObservableObject, IDisposable
{
    private readonly RemoteClientRuntime _runtime;
    private readonly IProjectService _projects;
    private readonly IBotService _bots;
    private readonly IDialogService _dialogs;
    private CancellationTokenSource _lifetime = new();
    private readonly CancellationTokenSource _refreshLifetime = new();
    private readonly Dictionary<string, int> _hostRefreshVersions = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Host, string Bot, string Image), Bitmap?> _avatars = [];
    private readonly HashSet<(string Host, string Bot, string Image)> _loadingAvatars = [];
    private string? _hostId;
    private int _hostVersion;
    private int _selectionVersion;
    private int _busyCount;
    private bool _applying;
    private bool _disposed;

    private readonly RemoteBotGroupRuntime? _groupExecution;
    public SharedBotsViewModel(RemoteClientRuntime runtime, IProjectService projects, IBotService bots, IDialogService dialogs,
        RemoteBotGroupRuntime? groupExecution = null)
    {
        (_runtime, _projects, _bots, _dialogs) = (runtime, projects, bots, dialogs);
        _groupExecution = groupExecution;
        groupExecution?.InspectorRequested += OnGroupInspectorRequested;
        Conversation = new RemoteBotConversationViewModel(runtime);
        projects.Changed += OnProjectsChanged;
        bots.Changed += OnBotModeChanged;
        runtime.StateChanged += OnHostStateChanged;
        runtime.WorkspaceChanged += OnHostWorkspaceChanged;
        runtime.AgentsChanged += OnHostAgentsChanged;
        runtime.Hosts.Changed += OnHostsChanged;
        IsRemoteDevice = HostIdFromDeviceKey(projects.ActiveDeviceKey) is not null;
        SyncHosts();
        _ = RefreshAsync();
        InitializeGroups();
        _runtime.FollowPairedHosts();
    }

    public RemoteBotConversationViewModel Conversation { get; }
    public ObservableCollection<SharedBotHostViewModel> Hosts { get; } = [];
    public ObservableCollection<SharedBotRowViewModel> Bots { get; } = [];
    public ObservableCollection<SharedBotChatRowViewModel> Chats { get; } = [];
    [ObservableProperty] public partial bool IsRemoteDevice { get; private set; }
    [ObservableProperty] public partial string HostName { get; private set; } = "共享 Bot";
    [ObservableProperty] public partial string ConnectionStatus { get; private set; } = "已连接主机的 Bot 会显示在这里";
    [ObservableProperty] public partial string ErrorText { get; private set; } = "";
    [ObservableProperty] public partial bool IsBusy { get; private set; }
    [ObservableProperty] public partial bool IsConnected { get; private set; }
    [ObservableProperty] public partial SharedBotRowViewModel? SelectedBot { get; set; }
    [ObservableProperty] public partial SharedBotChatRowViewModel? SelectedChat { get; set; }
    [ObservableProperty] public partial IReadOnlyList<SelectOption> AgentOptions { get; private set; } = [];
    [ObservableProperty] public partial bool IsSettingsOpen { get; set; }
    [ObservableProperty] public partial string SearchQuery { get; set; } = "";
    partial void OnSearchQueryChanged(string value)
    {
        foreach (var host in Hosts) host.SearchQuery = value;
    }

    public bool HasSelectedBot => SelectedBot is not null;
    public bool HasSelectedChat => SelectedChat is not null;
    public bool CanOperate => IsConnected && !IsBusy && HasSelectedBot;
    public bool CanCreateBot => !IsBusy && (_hostId is not null ? IsConnected : Hosts.Any(h => h.IsConnected));
    public bool SupportsFileSave => _hostId is not null && _runtime.ClientOf(_hostId)?.SupportsConditionalBotFileWrite == true;
    public bool SupportsWorkItemManage => _hostId is not null && _runtime.ClientOf(_hostId)?.SupportsBotWorkItems == true;
    public bool CanManageChat => CanOperate && HasSelectedChat;
    public bool CanDeleteChat => CanManageChat && SelectedChat?.Message.Kind != "home";
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorText);
    public bool HasHosts => Hosts.Count > 0;
    public bool IsEmpty => Bots.Count == 0;

    partial void OnIsBusyChanged(bool value) => NotifyCapabilities();
    partial void OnIsConnectedChanged(bool value) => NotifyCapabilities();
    partial void OnErrorTextChanged(string value) => OnPropertyChanged(nameof(HasError));

    private void NotifyCapabilities()
    {
        OnPropertyChanged(nameof(CanOperate));
        OnPropertyChanged(nameof(CanCreateBot));
        OnPropertyChanged(nameof(SupportsFileSave));
        OnPropertyChanged(nameof(SupportsWorkItemManage));
        OnPropertyChanged(nameof(CanManageChat));
        OnPropertyChanged(nameof(CanDeleteChat));
        OnPropertyChanged(nameof(HasSelectedBot));
        OnPropertyChanged(nameof(HasRemoteSelection));
        OnPropertyChanged(nameof(HasSelectedChat));
    }

    private void OnProjectsChanged(object? sender, ProjectChangedEventArgs e) => UiContext.Run(() =>
    {
        IsRemoteDevice = HostIdFromDeviceKey(_projects.ActiveDeviceKey) is not null;
    });
    private void OnBotModeChanged(object? sender, BotChangedEventArgs e)
    {
        if (e.Kind is BotChangeKind.CurrentBot or BotChangeKind.ActiveChat) UiContext.Run(ClearRemoteSelection);
        else if (e.Kind == BotChangeKind.Mode && _bots.IsBotMode) UiContext.Run(() => _ = RefreshAsync());
    }
    private void OnGroupInspectorRequested(string hostId, string botId, string chatId) =>
        UiContext.Run(() => { if (!_disposed) OpenGroupMember(hostId, botId, chatId); });

    private void OnHostsChanged() => UiContext.Run(() => { SyncHosts(); _ = RefreshAsync(); });
    private void OnHostWorkspaceChanged(string id) => UiContext.Run(() => _ = RefreshHostAsync(id));
    private void OnHostAgentsChanged(string id) => UiContext.Run(() =>
    {
        if (!_disposed && id == _hostId) RefreshSelectedHostDetails();
    });
    private void OnHostStateChanged(string id) => UiContext.Run(() =>
    {
        if (_disposed) return;
        SyncHosts();
        if (_runtime.StateOf(id) == RemoteHostState.Connected) _ = RefreshHostAsync(id);
        else _hostRefreshVersions[id] = _hostRefreshVersions.GetValueOrDefault(id) + 1;
        if (id == _hostId)
        {
            UpdateConnection();
            RefreshSelectedHostDetails();
        }
    });

    private void UpdateConnection()
    {
        IsConnected = _hostId is not null && _runtime.StateOf(_hostId) == RemoteHostState.Connected;
        ConnectionStatus = IsConnected ? "已连接 · 数据和运行均在主机" : _hostId is null
            ? "选择任一主机下的 Bot" : _runtime.StateOf(_hostId) == RemoteHostState.Connecting ? "正在连接主机…" : "主机未连接";
    }

    private void RefreshSelectedHostDetails()
    {
        if (_hostId is not { } hostId) return;
        HostName = Hosts.FirstOrDefault(h => h.HostId == hostId)?.Name ?? hostId;
        var options = _runtime.AgentsOf(hostId).Where(IsGuiAgent).Select(a => new SelectOption(a.Id, a.Name)).ToList();
        var agentId = SelectedBot?.Message.AgentId;
        if (!string.IsNullOrWhiteSpace(agentId) && options.All(o => !string.Equals(o.Value?.ToString(), agentId, StringComparison.Ordinal)))
        {
            options.Add(new SelectOption(agentId, agentId));
        }
        AgentOptions = options;
    }

    private void SyncHosts()
    {
        if (_disposed) return;
        var peers = _runtime.Hosts.Peers;
        foreach (var removed in Hosts.Where(h => peers.All(p => p.Id != h.HostId)).ToList())
        {
            Hosts.Remove(removed);
            _hostRefreshVersions.Remove(removed.HostId);
            if (_hostId == removed.HostId) ClearRemoteSelection();
        }
        foreach (var peer in peers)
        {
            var host = Hosts.FirstOrDefault(h => h.HostId == peer.Id);
            if (host is null)
            {
                var id = peer.Id;
                host = new SharedBotHostViewModel(id, peer.Name);
                Hosts.Add(host);
            }
            host.Name = peer.Name;
            host.SearchQuery = SearchQuery;
            host.IsConnected = _runtime.StateOf(peer.Id) == RemoteHostState.Connected;
            host.Status = host.IsConnected ? "已连接" : _runtime.StateOf(peer.Id) == RemoteHostState.Connecting ? "正在连接…" : "未连接";
        }
        RebuildFlatBots();
        if (_hostId is not null) HostName = Hosts.FirstOrDefault(h => h.HostId == _hostId)?.Name ?? _hostId;
        OnPropertyChanged(nameof(HasHosts));
        NotifyCapabilities();
    }

    private void SetTargetHost(string? hostId)
    {
        if (_hostId == hostId) return;
        _hostId = hostId;
        ++_hostVersion;
        ++_selectionVersion;
        _lifetime.Cancel();
        _lifetime.Dispose();
        _lifetime = new();
        _busyCount = 0;
        IsBusy = false;
        ErrorText = "";
        HostName = hostId is null ? "共享 Bot" : Hosts.FirstOrDefault(h => h.HostId == hostId)?.Name ?? hostId;
        AgentOptions = hostId is null ? [] : _runtime.AgentsOf(hostId).Where(IsGuiAgent).Select(a => new SelectOption(a.Id, a.Name)).ToList();
        UpdateConnection();
        NotifyCapabilities();
    }

    public void ClearRemoteSelection()
    {
        if (_disposed) return;
        ClearGroupSelection();
        _applying = true;
        SelectedBot = null;
        _applying = false;
        ClearSelection();
        SetTargetHost(null);
        foreach (var row in Bots) row.IsSelected = false;
        NotifyCapabilities();
    }

    internal static string? HostIdFromDeviceKey(string? key)
    {
        var (kind, target) = DeviceKeys.Parse(key);
        return kind == ProjectLocationKind.Remote ? target : null;
    }

    [RelayCommand]
    private Task RefreshAsync() => Task.WhenAll(Hosts.Where(h => _runtime.StateOf(h.HostId) == RemoteHostState.Connected)
        .Select(h => Task.WhenAll(RefreshHostAsync(h.HostId), _runtime.RefreshAgentsAsync(h.HostId, rescan: true, minInterval: null, cancellationToken: _refreshLifetime.Token))).ToArray());

    private async Task RefreshHostAsync(string hostId)
    {
        if (_disposed || Hosts.FirstOrDefault(h => h.HostId == hostId) is not { } host) return;
        var refreshVersion = _hostRefreshVersions.GetValueOrDefault(hostId) + 1;
        _hostRefreshVersions[hostId] = refreshVersion;
        var ct = _refreshLifetime.Token;
        try
        {
            var client = _runtime.ClientOf(hostId);
            if (client is null || !ValidHostRefresh(hostId, refreshVersion)) return;
            host.IsConnected = true;
            if (!client.SupportsBots) throw new IOException("该主机版本不支持共享 Bot，请更新主机上的 Octopus。");
            var messages = await client.ListBotsAsync(ct);
            if (!ValidHostRefresh(hostId, refreshVersion)) return;
            ApplyHostSnapshot(hostId, messages);
            host.Status = $"已连接 · {messages.Count} 个 Bot";
            if (_hostId == hostId) ErrorText = "";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e) when (e is IOException or RemoteException or ObjectDisposedException or OperationCanceledException)
        {
            if (!ValidHostRefresh(hostId, refreshVersion)) return;
            host.IsConnected = _runtime.StateOf(hostId) == RemoteHostState.Connected;
            host.Status = e.Message;
            if (_hostId == hostId) { UpdateConnection(); ErrorText = e.Message; }
        }
    }

    private bool ValidHostRefresh(string hostId, int version) => !_disposed && Hosts.Any(h => h.HostId == hostId)
        && _hostRefreshVersions.GetValueOrDefault(hostId) == version;

    internal event EventHandler<string>? HostSnapshotChanged;

    internal void ApplyHostSnapshot(string hostId, IReadOnlyList<BotMessage> messages)
    {
        if (Hosts.FirstOrDefault(h => h.HostId == hostId) is not { } host) return;
        var selectedId = SelectedBot?.HostId == hostId ? SelectedBot.Id : null;
        var previousChat = selectedId is not null ? SelectedChat : null;
        var followedHome = previousChat is not null && previousChat.Id == SelectedBot?.Message.HomeChatId;
        var previousAgent = previousChat?.Message.AgentId ?? SelectedBot?.Message.AgentId;
        var previous = host.Bots.ToDictionary(b => b.Id, StringComparer.Ordinal);
        host.Bots.Clear();
        foreach (var message in messages)
        {
            var row = CreateBotRow(hostId, message);
            row.IsExpanded = previous.GetValueOrDefault(message.Id)?.IsExpanded == true;
            row.HostOnline = host.IsConnected;
            host.Bots.Add(row);
        }
        host.ApplyBotFilter();
        RebuildFlatBots();
        HostSnapshotChanged?.Invoke(this, hostId);
        foreach (var row in host.Bots) LoadAvatar(row);
        if (selectedId is null) return;
        _applying = true;
        try
        {
            SelectedBot = host.Bots.FirstOrDefault(b => b.Id == selectedId);
            if (SelectedBot is { } selected)
            {
                selected.IsSelected = true;
                PopulateChats(followedHome ? selected.Message.HomeChatId ?? previousChat?.Id : previousChat?.Id);
                RefreshSelectedHostDetails();
            }
        }
        finally { _applying = false; }
        if (SelectedBot is null)
        {
            ClearRemoteSelection();
        }
        else if (previousChat is not null &&
            (previousChat.Id != SelectedChat?.Id
            || previousChat.Message.Surface != SelectedChat?.Message.Surface
            || !string.Equals(previousAgent, SelectedChat?.Message.AgentId ?? SelectedBot.Message.AgentId, StringComparison.OrdinalIgnoreCase)))
        {
            AttachSelectedChat(SelectedChat);
        }
        NotifyCapabilities();
    }

    private void RebuildFlatBots()
    {
        Bots.Clear();
        foreach (var host in Hosts)
        {
            foreach (var bot in host.Bots) Bots.Add(bot);
        }
        OnPropertyChanged(nameof(IsEmpty));
    }

    private SharedBotRowViewModel CreateBotRow(string hostId, BotMessage message)
    {
        var row = new SharedBotRowViewModel(hostId, message, ToggleBot, async clicked =>
        {
            if (CurrentBotRow(clicked) is not { HostOnline: true } node) return;
            SelectedBot = node;
            node.IsExpanded = true;
            await NewChatAsync();
        }, clicked =>
        {
            if (CurrentBotRow(clicked) is not { HostOnline: true } node) return;
            SelectedBot = node;
            node.IsExpanded = true;
            IsSettingsOpen = true;
        });
        foreach (var chat in message.Chats.OrderByDescending(c => c.Kind == "home").ThenByDescending(c => c.LastActivityAt))
        {
            row.Chats.Add(CreateChatRow(row, chat));
        }
        return row;
    }

    private SharedBotRowViewModel? CurrentBotRow(SharedBotRowViewModel clicked) =>
        Bots.FirstOrDefault(bot => bot.HostId == clicked.HostId && bot.Id == clicked.Id);

    private void ToggleBot(SharedBotRowViewModel clicked)
    {
        if (CurrentBotRow(clicked) is not { HostOnline: true } row) return;
        if (ReferenceEquals(SelectedBot, row))
        {
            row.IsExpanded = !row.IsExpanded;
        }
        else
        {
            SelectedBot = row;
            row.IsExpanded = true;
        }
        if (row.IsExpanded && SelectedChat is null)
        {
            SelectedChat = row.Chats.Where(c => c.Message.IsOpen).OrderByDescending(c => c.Message.LastActivityAt).FirstOrDefault()
                ?? row.Chats.FirstOrDefault(c => c.Id == row.Message.HomeChatId)
                ?? row.Chats.FirstOrDefault();
        }
        else if (row.IsExpanded && Conversation.ShowReconnect)
        {
            Conversation.ReconnectCommand.Execute(null);
        }
    }

    private SharedBotChatRowViewModel CreateChatRow(SharedBotRowViewModel bot, BotChatMessage message) => new(message,
        chat =>
        {
            if (CurrentBotRow(bot) is not { HostOnline: true } current
                || current.Chats.FirstOrDefault(c => c.Id == chat.Id) is not { } currentChat)
            {
                return;
            }
            HidePanelFile();
            current.IsExpanded = true;
            if (ReferenceEquals(SelectedBot, current) && SelectedChat?.Id == currentChat.Id)
            {
                if (Conversation.ShowReconnect) Conversation.ReconnectCommand.Execute(null);
                return;
            }
            SelectedBot = current;
            SelectedChat = currentChat;
        },
        chat => ManageChatAsync(bot, chat, RenameChatAsync),
        chat => ManageChatAsync(bot, chat, CloseChatAsync),
        chat => ManageChatAsync(bot, chat, DeleteChatAsync))
    {
        HostOnline = bot.HostOnline,
    };

    private async Task ManageChatAsync(SharedBotRowViewModel bot, SharedBotChatRowViewModel chat, Func<Task> action)
    {
        if (!bot.HostOnline || IsBusy) return;
        SelectedBot = bot;
        bot.IsExpanded = true;
        if (!ReferenceEquals(SelectedChat, chat))
        {
            ++_selectionVersion;
            Conversation.Clear();
            _applying = true;
            SelectedChat = chat;
            _applying = false;
        }
        await action();
    }

    private void LoadAvatar(SharedBotRowViewModel row)
    {
        if (string.IsNullOrWhiteSpace(row.Message.Image)) return;
        var key = (row.HostId, row.Id, row.Message.Image);
        if (_avatars.TryGetValue(key, out var bitmap))
        {
            row.AvatarImage = bitmap;
        }
        else if (_runtime.ClientOf(row.HostId) is { SupportsBotAvatars: true } client && _loadingAvatars.Add(key))
        {
            _ = LoadAvatarAsync(key, client);
        }
    }

    private async Task LoadAvatarAsync((string Host, string Bot, string Image) key, RemoteHostClient client)
    {
        Bitmap? bitmap = null;
        try
        {
            var result = await client.GetBotAvatarAsync(key.Bot, _refreshLifetime.Token);
            if (_disposed || result.Image != key.Image || string.IsNullOrWhiteSpace(result.Data)) return;
            if (result.Data.Length > (RemoteMethods.ProjectIconMaxBytes + 2) / 3 * 4) return;
            var bytes = Convert.FromBase64String(result.Data);
            if (bytes.Length > RemoteMethods.ProjectIconMaxBytes) return;
            using var stream = new MemoryStream(bytes);
            bitmap = Bitmap.DecodeToWidth(stream, ProjectIconStore.ThumbnailSize, BitmapInterpolationMode.HighQuality);
            if (_disposed) { bitmap.Dispose(); return; }
            _avatars[key] = bitmap;
            foreach (var row in Bots.Where(b => b.HostId == key.Host && b.Id == key.Bot && b.Message.Image == key.Image)) row.AvatarImage = bitmap;
        }
        catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException
            or FormatException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            bitmap?.Dispose();
        }
        finally
        {
            _loadingAvatars.Remove(key);
        }
    }

    partial void OnSelectedBotChanged(SharedBotRowViewModel? value)
    {
        if (_applying) return;
        ClearSelection();
        if (value is null)
        {
            SetTargetHost(null);
            return;
        }
        ClearGroupSelection();
        SetTargetHost(value.HostId);
        value.IsExpanded = true;
        foreach (var row in Bots) row.IsSelected = ReferenceEquals(row, value);
        _bots.SetBotMode(true);
        RefreshSelectedHostDetails();
        PopulateChats(null);
        NotifyCapabilities();
    }

    private void ClearSelection()
    {
        HidePanelFile();
        ++_selectionVersion;
        IsSettingsOpen = false;
        SelectedChat = null;
        Conversation.Clear();
        Chats.Clear();
        NotifyCapabilities();
    }

    private void PopulateChats(string? selectedId)
    {
        Chats.Clear();
        if (SelectedBot is { } bot)
        {
            foreach (var chat in bot.Chats) Chats.Add(chat);
        }
        SelectedChat = Chats.FirstOrDefault(c => c.Id == selectedId);
    }

    partial void OnSelectedChatChanged(SharedBotChatRowViewModel? value)
    {
        foreach (var bot in Bots)
        {
            foreach (var chat in bot.Chats) chat.IsSelected = ReferenceEquals(bot, SelectedBot) && ReferenceEquals(chat, value);
        }
        NotifyCapabilities();
        if (_applying) return;
        AttachSelectedChat(value);
    }

    private void AttachSelectedChat(SharedBotChatRowViewModel? value)
    {
        ++_selectionVersion;
        HidePanelFile();
        Conversation.Clear();
        if (value is not null) _ = OpenChatAsync(value);
    }

    [RelayCommand]
    private async Task OpenChatAsync(SharedBotChatRowViewModel? chat)
    {
        if (chat is null || SelectedBot is not { } bot) return;
        if (chat.Message.Surface != ItemSurfaces.Gui)
        {
            ErrorText = "该会话使用终端模式；共享聊天视图仅支持 ACP 图形会话。";
            return;
        }
        ErrorText = "";
        await Conversation.OpenAsync(bot.HostId, bot.Id, chat.Id, chat.Title, _lifetime.Token);
    }

    [RelayCommand]
    public Task NewBotAsync() => ShowNewBotDialogAsync(null, _hostId);

    internal async Task ShowNewBotDialogAsync(string? templateId, string? initialHost)
    {
        var initialKey = initialHost is null ? null : DeviceKeys.Remote(initialHost);
        var request = await _dialogs.AskNewBotAsync(templateId, initialKey);
        if (request is null) return;
        if (HostIdFromDeviceKey(request.HostDeviceKey) is not { } host)
        {
            ClearRemoteSelection();
            _bots.CreateBot(request);
            return;
        }
        if (_runtime.ClientOf(host)?.SupportsBots != true)
        {
            await _dialogs.ConfirmAsync("无法在所选主机创建 Bot", "主机需要在线，并提供选中的 ACP 图形 Agent。", "关闭");
            return;
        }
        ClearRemoteSelection();
        SetTargetHost(host);
        await RunAsync(async (client, _, ct, valid) =>
        {
            BotMessage created;
            try
            {
                created = await RemoteBotCreation.CreateAsync(client, request, ct);
            }
            catch (RemoteBotCreationException e)
            {
                if (!valid()) return;
                if (Hosts.FirstOrDefault(h => h.HostId == host) is { } target)
                {
                    ApplyHostSnapshot(host, [.. target.Bots.Where(b => b.Id != e.Created.Id).Select(b => b.Message), e.Created]);
                    SelectedBot = target.Bots.First(b => b.Id == e.Created.Id);
                }
                ErrorText = e.Message;
                await _dialogs.ConfirmAsync("Bot 创建结果需要检查", e.Message, "关闭");
                return;
            }
            if (!valid()) return;
            SelectCreatedBot(host, created);
            await RefreshHostAsync(host);
        }, showErrorDialog: true);
    }

    internal void SelectCreatedBot(string hostId, BotMessage message)
    {
        if (Hosts.FirstOrDefault(h => h.HostId == hostId) is not { } host) return;
        // The create/import reply is authoritative. A previously issued list may still be in flight.
        _hostRefreshVersions[hostId] = _hostRefreshVersions.GetValueOrDefault(hostId) + 1;
        ApplyHostSnapshot(hostId, [.. host.Bots.Where(b => b.Id != message.Id).Select(b => b.Message), message]);
        ToggleBot(host.Bots.First(b => b.Id == message.Id));
    }


    [RelayCommand]
    private async Task NewChatAsync()
    {
        if (!CanOperate || SelectedBot is not { } bot) return;
        if (_hostId is { } hostId && !_runtime.AgentsOf(hostId).Any(a => a.Id == bot.Message.AgentId && IsGuiAgent(a)))
        {
            ErrorText = "该 Bot 的 Agent 使用终端模式，请在 Bot 设置中选择主机上的 ACP 图形 Agent。";
            return;
        }
        await RunAsync(async (client, host, ct, valid) =>
        {
            var created = await client.CreateBotChatAsync(new CreateBotChatMessage { BotId = bot.Id }, ct);
            if (!valid()) return;
            var current = SelectedBot!.Message;
            if (current.Chats.All(c => c.Id != created.Id)) current.Chats.Add(created);
            var row = Chats.FirstOrDefault(c => c.Id == created.Id);
            if (row is null)
            {
                row = CreateChatRow(SelectedBot!, created);
                SelectedBot!.Chats.Insert(0, row);
                Chats.Insert(0, row);
            }
            SelectedChat = row;
        });
    }

    [RelayCommand]
    private async Task RenameChatAsync()
    {
        if (!CanManageChat || SelectedBot is not { } bot || SelectedChat is not { } chat) return;
        var generation = _hostVersion;
        var selection = _selectionVersion;
        var name = await _dialogs.AskNameAsync(
            AppLangResources.Get(AppLangResourceKind.BotChatRenameTitle),
            AppLangResources.Get(AppLangResourceKind.BotDialogNameLabel),
            chat.Title,
            AppLangResources.Get(AppLangResourceKind.Save));
        if (name is null || !Current(generation, selection)) return;
        await RunAsync(async (client, _, ct, valid) =>
        {
            await client.RenameBotChatAsync(bot.Id, chat.Id, name, ct);
            if (valid()) await RefreshAsync();
        });
    }

    [RelayCommand]
    private async Task CloseChatAsync()
    {
        if (!CanManageChat || SelectedBot is not { } bot || SelectedChat is not { } chat) return;
        await RunAsync(async (client, _, ct, valid) =>
        {
            await client.CloseBotChatAsync(bot.Id, chat.Id, ct);
            if (!valid()) return;
            SelectedChat = null;
            Conversation.Clear();
            await RefreshAsync();
        });
    }

    [RelayCommand]
    private async Task DeleteChatAsync()
    {
        if (!CanDeleteChat || SelectedBot is not { } bot || SelectedChat is not { } chat) return;
        var generation = _hostVersion;
        var selection = _selectionVersion;
        if (!await _dialogs.ConfirmAsync("删除共享会话", "此操作会从主机删除该会话，所有设备都会失去它。", "删除", true)
            || !Current(generation, selection))
        {
            return;
        }
        await RunAsync(async (client, _, ct, valid) =>
        {
            await client.DeleteBotChatAsync(bot.Id, chat.Id, ct);
            if (!valid()) return;
            SelectedChat = null;
            Conversation.Clear();
            await RefreshAsync();
        });
    }

    internal static string HomeFile(string home, string name) => home.TrimEnd('/', '\\') + (home.Contains('\\') ? "\\" : "/") + name;
    internal static AgentMessage? SelectCreationAgent(IReadOnlyList<AgentMessage> agents) =>
        agents.FirstOrDefault(a => a.IsDefault && IsGuiAgent(a)) ?? agents.FirstOrDefault(IsGuiAgent);
    internal static bool IsGuiAgent(AgentMessage agent) => agent.SupportsAcp && agent.DefaultSurface == ItemSurfaces.Gui;
    private bool Current(int hostVersion, int? selection = null) => !_disposed && hostVersion == _hostVersion
        && (selection is null || selection == _selectionVersion);

    private async Task RunAsync(Func<RemoteHostClient, string, CancellationToken, Func<bool>, Task> action, bool showErrorDialog = false)
    {
        if (_disposed || _hostId is not { } host) return;
        var version = _hostVersion;
        var selection = _selectionVersion;
        var ct = _lifetime.Token;
        Func<bool> valid = () => Current(version, selection) && !ct.IsCancellationRequested;
        ++_busyCount;
        IsBusy = true;
        ErrorText = "";
        try
        {
            var client = _runtime.ClientOf(host) ?? throw new IOException("主机未连接。请等待重连或点击刷新。");
            await action(client, host, ct, valid);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e) when (e is IOException or RemoteException or InvalidOperationException or ObjectDisposedException or OperationCanceledException)
        {
            if (valid())
            {
                ErrorText = e.Message;
                if (showErrorDialog) await _dialogs.ConfirmAsync("无法在所选主机创建 Bot", e.Message, "关闭");
            }
        }
        finally
        {
            if (Current(version))
            {
                _busyCount = Math.Max(0, _busyCount - 1);
                IsBusy = _busyCount > 0;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        _lifetime.Dispose();
        _refreshLifetime.Cancel();
        _refreshLifetime.Dispose();
        _projects.Changed -= OnProjectsChanged;
        _bots.Changed -= OnBotModeChanged;
        _runtime.StateChanged -= OnHostStateChanged;
        _runtime.WorkspaceChanged -= OnHostWorkspaceChanged;
        _runtime.AgentsChanged -= OnHostAgentsChanged;
        _runtime.Hosts.Changed -= OnHostsChanged;
        DisposeGroups();
        DisposePanelFiles();
        _groupExecution?.InspectorRequested -= OnGroupInspectorRequested;
        Conversation.Dispose();
        foreach (var bitmap in _avatars.Values) bitmap?.Dispose();
        _avatars.Clear();
    }
}

/// <summary>Only send fields the user changed, preserving concurrent edits to other settings.</summary>
internal static class BotSettingsPatch
{
    public static UpdateBotMessage ForLegacyHost(UpdateBotMessage patch) => new()
    {
        BotId = patch.BotId,
        Name = patch.Name,
        AgentId = patch.AgentId,
        IsPaused = patch.IsPaused,
        LookAroundEnabled = patch.LookAroundEnabled,
        TidyUpMemoryEnabled = patch.TidyUpMemoryEnabled,
    };
    public static UpdateBotMessage Create(BotMessage old, BotMessage draft) => new()
    {
        BotId = old.Id,
        Name = old.Name == draft.Name ? null : draft.Name,
        AgentId = old.AgentId == draft.AgentId ? null : draft.AgentId,
        Model = (old.Model ?? "") == (draft.Model ?? "") ? null : draft.Model ?? "",
        BackendRef = (old.BackendRef ?? "") == (draft.BackendRef ?? "") ? null : draft.BackendRef ?? "",
        IsPaused = old.IsPaused == draft.IsPaused ? null : draft.IsPaused,
        LookAroundEnabled = old.LookAroundEnabled == draft.LookAroundEnabled ? null : draft.LookAroundEnabled,
        LookAroundIntervalHours = old.LookAroundIntervalHours == draft.LookAroundIntervalHours ? null : draft.LookAroundIntervalHours,
        TidyUpMemoryEnabled = old.TidyUpMemoryEnabled == draft.TidyUpMemoryEnabled ? null : draft.TidyUpMemoryEnabled,
        StaleAfterDays = old.StaleAfterDays == draft.StaleAfterDays ? null : draft.StaleAfterDays,
        PermissionMode = old.PermissionMode == draft.PermissionMode ? null : draft.PermissionMode,
        WhoCanAsk = old.WhoCanAsk == draft.WhoCanAsk ? null : draft.WhoCanAsk,
        NotifyNeedsPermission = old.NotifyNeedsPermission == draft.NotifyNeedsPermission ? null : draft.NotifyNeedsPermission,
        NotifyTaskCompleted = old.NotifyTaskCompleted == draft.NotifyTaskCompleted ? null : draft.NotifyTaskCompleted,
        NotifyUnableToComplete = old.NotifyUnableToComplete == draft.NotifyUnableToComplete ? null : draft.NotifyUnableToComplete,
    };
    public static bool HasChanges(UpdateBotMessage patch) => patch.Name is not null || patch.AgentId is not null || patch.Model is not null || patch.BackendRef is not null
        || patch.IsPaused.HasValue || patch.LookAroundEnabled.HasValue || patch.LookAroundIntervalHours.HasValue
        || patch.TidyUpMemoryEnabled.HasValue || patch.StaleAfterDays.HasValue || patch.PermissionMode is not null
        || patch.WhoCanAsk is not null || patch.NotifyNeedsPermission.HasValue || patch.NotifyTaskCompleted.HasValue || patch.NotifyUnableToComplete.HasValue;
}
