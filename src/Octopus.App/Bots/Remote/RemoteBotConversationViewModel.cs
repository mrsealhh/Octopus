using System.Collections.ObjectModel;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Acp.Dialects;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.Common;
using Octopus.App.Common.Mentions;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Remote;
using Octopus.Remote.Client;
using Octopus.Remote.Protocol;
using Octopus.Core.Agents;
using Octopus.Storage;
using TKCode.Arc.Localization;

namespace Octopus.App.Bots.Remote;

/// <summary>A view of one host-owned conversation. No agent or conversation store is created on this device.</summary>
public sealed partial class RemoteBotConversationViewModel : ObservableObject, IDisposable, IAgentConversationContext
{
    private readonly RemoteClientRuntime _runtime;
    private readonly Func<string, RemoteHostClient, LlmTunnelProviderMessage?>? _tunnelProviderFactory;
    private readonly ISettingsStore? _settings;
    private readonly RemoteBotTimeline _timeline = new();
    private readonly RemoteBotPromptHistory _promptHistory = new();
    private readonly Dictionary<(string Host, string Chat), string> _drafts = [];
    private bool _applyingHistory;
    private AcpComposerMessage? _lastComposer;
    private static readonly ICommand UnsupportedComposerAction = new RelayCommand(() => { }, () => false);
    private CancellationTokenSource _lifetime = new();
    private RemoteHostClient? _client;
    private Action<AcpUpdateMessage>? _listener;
    private string? _hostId;
    private string? _botId;
    private string? _itemId;
    private bool _needsHostOpen;
    private int _generation;
    private int _attachmentGeneration;
    private bool _attaching;
    private bool _disposed;
    private Task _detaching = Task.CompletedTask;

    public RemoteBotConversationViewModel(
        RemoteClientRuntime runtime,
        Func<string, RemoteHostClient, LlmTunnelProviderMessage?>? tunnelProviderFactory = null,
        ISettingsStore? settings = null)
    {
        _runtime = runtime;
        _tunnelProviderFactory = tunnelProviderFactory;
        _settings = settings ?? AppHost.TryGetExisting<ISettingsStore>();
        runtime.StateChanged += OnHostStateChanged;
        _settings?.Changed += OnSettingsChanged;
        ArcLanguage.Changed += OnLanguageChanged;
        Composer = new AgentComposerCapabilities(new AgentDefinition { Id = "remote", Name = "Bot" }, GenericAcpDialect.Instance,
            PermissionModes.Default, null, null, null,
            onModeChanged: value => SetOptionAsync("mode", value),
            onModelChanged: value => SetOptionAsync("model", value),
            onConfigSelectChanged: SetOptionAsync);
        Composer.UpdateFromRemote(new AcpComposerMessage());
    }

    public ObservableCollection<RemoteBotEntryViewModel> Entries { get; } = [];
    [ObservableProperty] public partial string Title { get; private set; } = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanSend))] public partial string InputText { get; set; } = "";
    [ObservableProperty] public partial string StatusText { get; private set; } = "";
    [ObservableProperty] public partial string? ErrorText { get; private set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanSend))] public partial bool IsConnected { get; private set; }
    [ObservableProperty] public partial bool HasConversation { get; private set; }
    [ObservableProperty] public partial bool IsLoadingHistory { get; private set; }
    [ObservableProperty] public partial bool HasEarlier { get; private set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanSend))] public partial bool IsSending { get; private set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SendLabel))] public partial bool IsWorking { get; private set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(QueueLabel))] public partial int QueuedCount { get; private set; }
    [ObservableProperty] public partial bool HasMessages { get; private set; }
    public bool CanSend => IsConnected && !IsSending && !string.IsNullOrWhiteSpace(InputText);
    public ScriptPreviewViewModel ScriptPreview { get; } = new();
    public AgentComposerCapabilities Composer { get; }
    [ObservableProperty] public partial int ComposerCaretIndex { get; set; }
    internal string ComposerSendShortcutMode => ComposerSendShortcut.ResolveMode(_settings);
    public string ComposerPlaceholder => InputPlaceholder;
    public string ComposerHint => ComposerSendShortcut.FormatComposerHint(ComposerSendShortcutMode);
    public bool IsInputEnabled => IsConnected;
    public ObservableCollection<AttachmentChipViewModel> Attachments { get; } = [];
    public bool HasAttachments => false;
    public IReadOnlyList<MentionToken> MentionTokens => [];
    public bool HasSessionMention => false;
    public bool IsDirectRelayMode => false;
    public string RouteModeLabel => "";
    public bool IsTurnActive => IsWorking;
    public bool ShowComposerLoading => IsWorking && string.IsNullOrWhiteSpace(InputText);
    public bool CanStopFromComposerButton => IsConnected && ShowComposerLoading;
    public string SendButtonTooltip => ShowComposerLoading ? StopLabel : SendLabel;
    private bool CanExecuteComposerAction => IsConnected && !IsSending && (CanSend || IsWorking);
    ICommand IAgentComposerContext.ToggleCommandPopupCommand => UnsupportedComposerAction;
    ICommand IAgentComposerContext.ToggleFilePopupCommand => UnsupportedComposerAction;
    ICommand IAgentComposerContext.ToggleRouteModeCommand => UnsupportedComposerAction;
    ICommand IAgentComposerContext.PickImageCommand => UnsupportedComposerAction;
    ICommand IAgentComposerContext.ComposerActionCommand => ComposerActionCommand;
    ICommand IAgentConversationContext.UseQuickPromptCommand => UseQuickPromptCommand;
    [ObservableProperty] public partial string AgentId { get; private set; } = "remote";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(EmptyTitle))] public partial string AgentName { get; private set; } = "Bot";
    public string SourceLabel => Text("主机上的现有会话", "Existing conversation on the host");
    public string WorkingDirectoryName => _hostId is { } host ? _runtime.HostName(host) : "";
    public string WorkingDirectory => WorkingDirectoryName;
    public bool IsBusy => HasConversation && (!IsConnected || _timeline.State == AcpStates.Working);
    public string EmptyTitle => AppLangResources.Format(AppLangResourceKind.AgentGuiEmptyTitle, AgentName);
    public bool ShowEmptyState => HasConversation && !HasMessages && string.IsNullOrEmpty(ErrorText);
    public bool ShowReconnect => HasConversation && !_attaching
        && (!IsConnected || _timeline.State == AcpStates.Error || !string.IsNullOrEmpty(ErrorText));
    public IReadOnlyList<string> QuickPrompts { get; } =
    [
        AppLangResources.Get(AppLangResourceKind.AgentGuiQuickPromptOverview),
        AppLangResources.Get(AppLangResourceKind.AgentGuiQuickPromptDiff),
        AppLangResources.Get(AppLangResourceKind.AgentGuiQuickPromptTests),
    ];
    public event Action? FocusComposerRequested;
    public string EarlierLabel => Text("加载更早的消息", "Load earlier messages");
    public string SendLabel => IsWorking ? Text("加入队列", "Queue message") : Text("发送", "Send");
    public string StopLabel => Text("停止", "Stop");
    public string ReconnectLabel => Text("重新连接", "Reconnect");
    public string InputPlaceholder => Text("发送到主机上的 Bot…", "Message the Bot on its host…");
    public string EmptyLabel => Text("选择一个聊天，查看主机上的会话记录", "Select a chat to view its conversation on the host");
    public string NewChatLabel => Text("开始与 Bot 对话", "Start a conversation with your Bot");
    public string HostExecutionLabel => Text("对话在主机上运行", "Conversation runs on the host");
    public string QueueLabel => QueuedCount > 0 ? Text($"{QueuedCount} 条消息等待发送", $"{QueuedCount} messages queued") : "";
    internal static string Text(string zh, string en) => ArcLanguage.Current.ToString().StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? zh : en;

    partial void OnIsConnectedChanged(bool value)
    {
        foreach (var entry in Entries) entry.IsConnected = value;
        NotifyComposerState();
    }

    partial void OnInputTextChanged(string value)
    {
        if (!_applyingHistory) _promptHistory.ResetNavigation();
        NotifyComposerState();
    }

    partial void OnIsWorkingChanged(bool value) => NotifyComposerState();
    partial void OnIsSendingChanged(bool value) => NotifyComposerState();
    partial void OnHasMessagesChanged(bool value) => OnPropertyChanged(nameof(ShowEmptyState));
    partial void OnHasConversationChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(ShowReconnect));
    }
    partial void OnErrorTextChanged(string? value)
    {
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(ShowReconnect));
    }

    private void NotifyComposerState()
    {
        OnPropertyChanged(nameof(IsInputEnabled));
        OnPropertyChanged(nameof(IsTurnActive));
        OnPropertyChanged(nameof(ShowComposerLoading));
        OnPropertyChanged(nameof(CanStopFromComposerButton));
        OnPropertyChanged(nameof(SendButtonTooltip));
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(ShowReconnect));
        ComposerActionCommand.NotifyCanExecuteChanged();
    }

    // Match the local composer: arrows browse only single-line input, preserving the unsent draft.
    public bool NavigateHistoryUp() => ApplyHistory(older: true);
    public bool NavigateHistoryDown() => ApplyHistory(older: false);

    private bool ApplyHistory(bool older)
    {
        if (!_promptHistory.Navigate(InputText, older, out var text)) return false;
        _applyingHistory = true;
        try { InputText = text; }
        finally { _applyingHistory = false; }
        FocusComposerRequested?.Invoke();
        return true;
    }

    public async Task OpenAsync(string hostId, string botId, string itemId, string title, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_hostId == hostId && _botId == botId && _itemId == itemId && HasConversation)
        {
            Title = title;
            if (!IsConnected || _timeline.State == AcpStates.Error || !string.IsNullOrEmpty(ErrorText))
            {
                await AttachAsync(_generation, ct, reconnect: true);
            }
            return;
        }
        Clear();
        _hostId = hostId;
        _botId = botId;
        _itemId = itemId;
        _needsHostOpen = true;
        InputText = _drafts.GetValueOrDefault((hostId, itemId)) ?? "";
        OnPropertyChanged(nameof(WorkingDirectoryName));
        OnPropertyChanged(nameof(WorkingDirectory));
        Title = title;
        HasConversation = true;
        await AttachAsync(_generation, ct, reconnect: true);
    }

    public void Clear()
    {
        if (_hostId is { } host && _itemId is { } chat)
        {
            if (InputText.Length == 0) _drafts.Remove((host, chat));
            else _drafts[(host, chat)] = InputText;
        }
        _generation++;
        _lifetime.Cancel();
        _lifetime.Dispose();
        _lifetime = new CancellationTokenSource();
        Unlisten(detach: true);
        _hostId = null;
        _botId = null;
        _itemId = null;
        _attaching = false;
        _timeline.Reset();
        _timeline.Entries.Clear();
        _promptHistory.Clear();
        foreach (var entry in Entries) entry.Dispose();
        Entries.Clear();
        _lastComposer = null;
        Composer.UpdateFromRemote(new AcpComposerMessage());
        Composer.IsModePickerOpen = Composer.IsModelPickerOpen = Composer.IsEffortPickerOpen = false;
        ScriptPreview.Close();
        Title = InputText = StatusText = "";
        ErrorText = null;
        IsConnected = HasConversation = HasEarlier = IsLoadingHistory = IsSending = false;
        IsWorking = HasMessages = false;
        QueuedCount = 0;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _runtime.StateChanged -= OnHostStateChanged;
        _settings?.Changed -= OnSettingsChanged;
        ArcLanguage.Changed -= OnLanguageChanged;
        Clear();
        _drafts.Clear();
        _lifetime.Dispose();
    }

    private void OnSettingsChanged(object? sender, EventArgs e)
    {
        if (_disposed) return;
        UiContext.Run(() =>
        {
            if (_disposed) return;
            OnPropertyChanged(nameof(ComposerHint));
        });
    }

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e)
    {
        if (_disposed) return;
        UiContext.Run(() =>
        {
            if (_disposed) return;
            OnPropertyChanged(nameof(ComposerHint));
            OnPropertyChanged(nameof(ComposerPlaceholder));
            OnPropertyChanged(nameof(InputPlaceholder));
        });
    }

    private async Task AttachAsync(int generation, CancellationToken ct = default, bool reconnect = false)
    {
        if (generation != _generation || _attaching || _hostId is not { } hostId || _botId is not { } botId || _itemId is not { } itemId) return;
        _attaching = true;
        var attachment = ++_attachmentGeneration;
        IsConnected = false;
        ErrorText = null;
        StatusText = Text("正在连接主机会话…", "Connecting to the host conversation…");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, ct);
        limit.CancelAfter(TimeSpan.FromSeconds(25));
        RemoteHostClient? attemptedClient = null;
        try
        {
            await _detaching.WaitAsync(limit.Token);
            var client = await _runtime.ConnectAsync(hostId).WaitAsync(limit.Token);
            if (generation != _generation) return;
            attemptedClient = client;
            if (!client.SupportsAcpGui) throw new IOException(Text("主机版本不支持远程聊天，请升级主机。", "Update the host to support remote conversations."));
            if (_needsHostOpen)
            {
                var opened = await client.OpenBotChatAsync(botId, itemId, limit.Token);
                if (generation != _generation || !ReferenceEquals(client, _runtime.ClientOf(hostId))) return;
                Title = opened.Title;
                _needsHostOpen = false;
            }
            Unlisten(detach: false);
            _client = client;
            _timeline.Reset();
            _listener = update => UiContext.Run(() =>
            {
                if (generation != _generation || !ReferenceEquals(_client, client) || update.ItemId != itemId) return;
                if (!_timeline.Apply(update))
                {
                    IsConnected = false;
                    if (!_attaching) _ = AttachAsync(generation);
                    return;
                }
                if (_timeline.HasSnapshot) RefreshEntries();
            });
            client.AcpUpdated += _listener;
            var tunnelProvider = _tunnelProviderFactory?.Invoke(hostId, client);
            var snapshot = await client.AttachConversationAsync(itemId, tunnelProvider, reconnect, limit.Token);
            if (generation != _generation || !ReferenceEquals(client, _runtime.ClientOf(hostId))) return;
            AgentName = string.IsNullOrEmpty(snapshot.AgentName) ? "Bot" : snapshot.AgentName;
            AgentId = _runtime.AgentsOf(hostId).FirstOrDefault(a => a.Name == AgentName)?.Id ?? "remote";
            if (!_timeline.ApplySnapshot(snapshot))
            {
                _attaching = false;
                await AttachAsync(generation, ct);
                return;
            }
            IsConnected = true;
            RefreshEntries();
        }
        catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException)
        {
            if (generation != _generation) return;
            IsConnected = false;
            ErrorText = e is OperationCanceledException ? Text("连接超时，请重试。", "Connection timed out. Please retry.") : e.Message;
            StatusText = Text("主机会话未连接", "Host conversation disconnected");
        }
        finally
        {
            if (generation == _generation && attachment == _attachmentGeneration)
            {
                _attaching = false;
                OnPropertyChanged(nameof(ShowReconnect));
                // The replacement connection may have arrived while the old request was still unwinding.
                if (attemptedClient is not null && _runtime.ClientOf(hostId) is { } current && !ReferenceEquals(current, attemptedClient))
                {
                    _ = AttachAsync(generation);
                }
            }
        }
    }

    private void OnHostStateChanged(string hostId) => UiContext.Run(() =>
    {
        if (_disposed || hostId != _hostId) return;
        if (_runtime.StateOf(hostId) != RemoteHostState.Connected)
        {
            IsConnected = false;
            _timeline.Reset();
            StatusText = Text("主机离线，等待重新连接…", "Host offline; waiting to reconnect…");
        }
        else if (!_attaching && (!IsConnected || !ReferenceEquals(_client, _runtime.ClientOf(hostId))))
        {
            _ = AttachAsync(_generation, reconnect: true);
        }
    });

    private void Unlisten(bool detach)
    {
        if (_client is { } client)
        {
            if (_listener is not null) client.AcpUpdated -= _listener;
            if (detach && _itemId is { } itemId) _detaching = Task.WhenAll(_detaching, DetachQuietlyAsync(client, itemId));
        }
        _client = null;
        _listener = null;
    }

    private static async Task DetachQuietlyAsync(RemoteHostClient client, string itemId)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await client.DetachConversationAsync(itemId, limit.Token); }
        catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException) { }
    }

    private void RefreshEntries()
    {
        var generation = _generation;
        var known = Entries.ToDictionary(e => e.Id, StringComparer.Ordinal);
        var desired = _timeline.Entries.Select(message =>
        {
            var entry = known.GetValueOrDefault(message.Id) ?? new RemoteBotEntryViewModel(message,
                response => generation == _generation ? RespondAsync(response) : Task.FromResult(false),
                text =>
                {
                    if (generation != _generation) return;
                    InputText = text;
                    FocusComposerRequested?.Invoke();
                },
                tool =>
                {
                    if (generation == _generation && !string.IsNullOrWhiteSpace(tool.CommandText))
                        ScriptPreview.Open(tool.DisplayTitle, tool.ScriptLanguage, tool.CommandText);
                });
            entry.Update(message);
            entry.IsConnected = IsConnected;
            return entry;
        }).ToList();
        for (var i = 0; i < desired.Count; i++)
        {
            if (i < Entries.Count && ReferenceEquals(Entries[i], desired[i])) continue;
            var old = Entries.IndexOf(desired[i]);
            if (old >= 0) Entries.Move(old, i);
            else Entries.Insert(i, desired[i]);
        }
        while (Entries.Count > desired.Count) Entries.RemoveAt(Entries.Count - 1);
        foreach (var entry in known.Values.Except(desired)) entry.Dispose();
        _promptHistory.Sync(Entries.Where(e => e.DisplayItem is UserTurnItem { IsCollabMessage: false })
            .Select(e => (e.Id, ((UserTurnItem)e.DisplayItem!).PromptText.Trim())));
        HasEarlier = _timeline.HasEarlier;
        HasMessages = Entries.Count > 0;
        IsWorking = _timeline.State is AcpStates.Working or AcpStates.Waiting;
        QueuedCount = _timeline.QueuedCount;
        if (!ReferenceEquals(_lastComposer, _timeline.Composer))
        {
            _lastComposer = _timeline.Composer;
            Composer.UpdateFromRemote(_timeline.Composer);
        }
        ErrorText = _timeline.Error;
        StatusText = _timeline.Detail ?? (_timeline.State switch
        {
            AcpStates.Ready => Text("已连接 · 在主机运行", "Connected · running on host"),
            AcpStates.Working => Text("主机正在运行…", "Working on host…"),
            AcpStates.Waiting => Text("等待你的回复", "Waiting for your response"),
            AcpStates.Error => Text("主机会话出错", "Host conversation error"),
            _ => Text("主机正在准备会话…", "Host is preparing the conversation…"),
        });
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(ShowReconnect));
    }

    [RelayCommand]
    private Task ReconnectAsync() => AttachAsync(_generation, reconnect: true);

    [RelayCommand]
    private async Task LoadEarlierAsync()
    {
        if (!IsConnected || IsLoadingHistory || !HasEarlier || _client is not { } client || _itemId is not { } itemId) return;
        if (!client.HostHello.Capabilities.Contains(RemoteMethods.CapabilityAcpHistory))
        {
            ErrorText = Text("请升级主机，才能加载更早的聊天记录。", "Update the host to load older conversation history.");
            return;
        }
        var generation = _generation;
        var attachment = _attachmentGeneration;
        var cursor = _timeline.Entries.FirstOrDefault()?.Id;
        IsLoadingHistory = true;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            var page = await client.ReadConversationHistoryAsync(itemId, cursor, cancellationToken: limit.Token);
            if (generation != _generation || attachment != _attachmentGeneration || !ReferenceEquals(client, _client) || !_timeline.HasSnapshot) return;
            _timeline.Prepend(page);
            RefreshEntries();
        }
        catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException)
        {
            if (generation == _generation) ErrorText = e.Message;
        }
        finally { if (generation == _generation) IsLoadingHistory = false; }
    }

    [RelayCommand]
    private async Task SendAsync()
    {
        if (!IsConnected || IsSending || string.IsNullOrWhiteSpace(InputText)) return;
        var prompt = InputText;
        var knownPrompts = _timeline.Entries.Where(e => e.Kind == AcpEntryKinds.User).Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        var generation = _generation;
        IsSending = true;
        try
        {
            if (await ExecuteAsync((client, itemId, ct) => client.SendPromptAsync(itemId, prompt, cancellationToken: ct))
                && generation == _generation)
            {
                _promptHistory.RememberAccepted(prompt, knownPrompts);
                if (InputText == prompt) InputText = "";
            }
        }
        finally { if (generation == _generation) IsSending = false; }
    }

    [RelayCommand]
    private Task StopAsync() => ExecuteAsync((client, itemId, ct) => client.CancelTurnAsync(itemId, ct));

    [RelayCommand(CanExecute = nameof(CanExecuteComposerAction))]
    private Task ComposerActionAsync() => ShowComposerLoading ? StopAsync() : SendAsync();

    [RelayCommand]
    private async Task UseQuickPromptAsync(string? prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt)) return;
        InputText = prompt;
        if (IsConnected && _timeline.State == AcpStates.Ready) await SendAsync();
    }

    private async Task SetOptionAsync(string kind, string value)
    {
        var generation = _generation;
        if (!await ExecuteAsync((client, itemId, ct) => client.SetConversationOptionAsync(itemId, kind, value, ct)) && generation == _generation)
        {
            Composer.UpdateFromRemote(_timeline.Composer);
        }
    }

    private Task<bool> RespondAsync(AcpRespondMessage response) => ExecuteAsync((client, itemId, ct) =>
    {
        response.ItemId = itemId;
        return client.RespondAsync(response, ct);
    });

    private async Task<bool> ExecuteAsync(Func<RemoteHostClient, string, CancellationToken, Task> action)
    {
        if (!IsConnected || _client is not { } client || _itemId is not { } itemId) return false;
        var generation = _generation;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        limit.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            await action(client, itemId, limit.Token);
            return generation == _generation;
        }
        catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException)
        {
            if (generation == _generation) ErrorText = e.Message;
            return false;
        }
    }
}

/// <summary>One selected host/chat's input history. Clear on selection changes; never use local agent history.</summary>
internal sealed class RemoteBotPromptHistory
{
    private List<(string Id, string Text)> _visible = [];
    private readonly List<(string Text, HashSet<string> Before)> _accepted = [];
    private readonly List<string> _navigation = [];
    private int _cursor = -1;
    private string _draft = "";

    public void Sync(IEnumerable<(string Id, string Text)> prompts)
    {
        _visible = prompts.Where(p => !string.IsNullOrWhiteSpace(p.Text)).ToList();
        _accepted.RemoveAll(p => _visible.Any(v => !p.Before.Contains(v.Id) && v.Text == p.Text));
    }

    public void RememberAccepted(string prompt, HashSet<string> before)
    {
        var text = prompt.Trim();
        if (text.Length == 0 || _visible.Any(v => !before.Contains(v.Id) && v.Text == text)) return;
        _accepted.Add((text, before));
    }

    public void Clear()
    {
        _visible.Clear();
        _accepted.Clear();
        ResetNavigation();
    }

    public void ResetNavigation()
    {
        _cursor = -1;
        _draft = "";
        _navigation.Clear();
    }

    public bool Navigate(string input, bool older, out string text)
    {
        text = input;
        if (input.Contains('\n')) return false;
        if (older)
        {
            if (_cursor < 0)
            {
                _navigation.Clear();
                foreach (var prompt in _visible.Select(p => p.Text).Concat(_accepted.Select(p => p.Text)))
                {
                    if (_navigation.Count == 0 || _navigation[^1] != prompt) _navigation.Add(prompt);
                }
                if (_navigation.Count == 0) return false;
                _draft = input;
                _cursor = _navigation.Count - 1;
            }
            else if (_cursor > 0)
            {
                _cursor--;
            }
            text = _navigation[_cursor];
        }
        else
        {
            if (_cursor < 0) return false;
            if (_cursor < _navigation.Count - 1)
            {
                text = _navigation[++_cursor];
            }
            else
            {
                _cursor = -1;
                text = _draft;
            }
        }
        return true;
    }
}

public sealed partial class RemoteBotEntryViewModel : ObservableObject, IDisposable
{
    private AcpEntryMessage _message;
    private readonly Func<AcpRespondMessage, Task<bool>> _respond;
    private readonly RemoteBotTurnPresentation _presentation;
    private AgentTimelineItem? _card;
    private string? _acknowledgedSummary;
    private int _responseVersion;
    private bool _disposed;

    public RemoteBotEntryViewModel(AcpEntryMessage message, Func<AcpRespondMessage, Task<bool>> respond,
        Action<string> reuse, Action<ToolCallItemViewModel> openScript)
    {
        _message = message;
        _respond = respond;
        _presentation = new RemoteBotTurnPresentation(reuse, openScript);
        Update(message);
    }

    public string Id => _message.Id;
    public AgentTimelineItem? DisplayItem => _card ?? _presentation.Item;
    public bool IsCard => _message.Kind is AcpEntryKinds.Permission or AcpEntryKinds.Question;
    public string Body => _message.Text ?? _message.Permission?.Detail ?? "";
    public bool CanInteract => !IsCard || IsConnected && !IsResponding;
    public string? Error => ValidationText ?? _message.ErrorText;
    public bool HasError => !string.IsNullOrWhiteSpace(Error);
    [ObservableProperty] public partial bool IsConnected { get; set; }
    [ObservableProperty] public partial bool IsResponding { get; private set; }
    [ObservableProperty] public partial string? ValidationText { get; private set; }
    internal Task PendingResponse { get; private set; } = Task.CompletedTask;

    partial void OnValidationTextChanged(string? value)
    {
        OnPropertyChanged(nameof(Error));
        OnPropertyChanged(nameof(HasError));
    }

    partial void OnIsRespondingChanged(bool value) => OnPropertyChanged(nameof(CanInteract));
    partial void OnIsConnectedChanged(bool value)
    {
        if (!value)
        {
            ++_responseVersion;
            IsResponding = false;
            RestoreResolution();
        }
        OnPropertyChanged(nameof(CanInteract));
    }

    public void Update(AcpEntryMessage message)
    {
        var rebuild = _card is null || !SameCard(_message, message);
        _message = message;
        if (!IsCard)
        {
            _card = null;
            _presentation.Update(message);
        }
        else if (rebuild)
        {
            ++_responseVersion;
            _acknowledgedSummary = null;
            IsResponding = false;
            ValidationText = null;
            _card = message.Permission is { } permission
                ? new PermissionCardItem(new AcpPermissionRequest
                {
                    RequestId = message.Id,
                    ToolCall = new AcpToolCallUpdate { Title = permission.Title },
                    ActionDetail = permission.Detail,
                    WarningMessage = permission.Warning,
                    Options = permission.Options.Select(o => new AcpPermissionOption { OptionId = o.Id, Name = o.Label, Kind = o.Detail ?? "" }).ToList(),
                }, OnPermissionChosen)
                : message.Question is { } question ? new QuestionCardItem(new AcpQuestionRequest
                {
                    RequestId = message.Id,
                    Title = question.Title,
                    Questions = question.Fields.Select(f => new AcpQuestionItem
                    {
                        Id = f.Id,
                        Prompt = f.Prompt,
                        MultiSelect = f.MultiSelect,
                        AllowFreeText = f.AllowFreeText,
                        Required = true,
                        Options = f.Choices.Select(c => new AcpQuestionOption { Id = c.Id, Label = c.Label, Description = c.Detail }).ToList(),
                    }).ToList(),
                }, (AcpFormElicitationResponse response) => OnQuestionAnswered(response)) : null;
        }
        RestoreResolution();
        OnPropertyChanged(string.Empty);
    }

    private static bool SameCard(AcpEntryMessage old, AcpEntryMessage current)
    {
        if (old.Kind != current.Kind) return false;
        if (old.Permission is { } a && current.Permission is { } b)
        {
            return a.Title == b.Title && a.Detail == b.Detail && a.Warning == b.Warning
                && a.Options.Select(o => (o.Id, o.Label, o.Detail)).SequenceEqual(b.Options.Select(o => (o.Id, o.Label, o.Detail)));
        }
        if (old.Question is { } x && current.Question is { } y)
        {
            return x.Title == y.Title && x.Fields.Count == y.Fields.Count && x.Fields.Zip(y.Fields).All(pair =>
                pair.First.Id == pair.Second.Id && pair.First.Prompt == pair.Second.Prompt
                && pair.First.MultiSelect == pair.Second.MultiSelect && pair.First.AllowFreeText == pair.Second.AllowFreeText
                && pair.First.Choices.Select(c => (c.Id, c.Label, c.Detail)).SequenceEqual(pair.Second.Choices.Select(c => (c.Id, c.Label, c.Detail))));
        }
        return false;
    }

    private void RestoreResolution()
    {
        if (_card is PermissionCardItem permission)
        {
            permission.IsResolved = _message.Permission?.IsResolved == true || _acknowledgedSummary is not null;
            permission.ResolvedSummary = _message.Permission?.ResolvedSummary ?? _acknowledgedSummary ?? "";
        }
        else if (_card is QuestionCardItem question)
        {
            question.IsResolved = _message.Question?.IsResolved == true || _acknowledgedSummary is not null;
            question.ResolvedSummary = _message.Question?.ResolvedSummary ?? _acknowledgedSummary ?? "";
        }
    }

    private void OnPermissionChosen(string? optionId)
    {
        var summary = (_card as PermissionCardItem)?.ResolvedSummary ?? "";
        RestoreResolution();
        if (_disposed || IsResponding) return;
        if (optionId is null)
        {
            ValidationText = RemoteBotConversationViewModel.Text("当前主机协议不支持取消此权限请求，请选择卡片上的明确选项。", "The host protocol cannot cancel this permission request. Choose one of its explicit options.");
            return;
        }
        if (_message.Permission?.Options.All(o => o.Id != optionId) != false) return;
        PendingResponse = RespondCardAsync(new AcpRespondMessage { EntryId = Id, OptionId = optionId }, summary);
    }

    private void OnQuestionAnswered(AcpFormElicitationResponse response)
    {
        var question = _card as QuestionCardItem;
        var summary = question?.ResolvedSummary ?? "";
        RestoreResolution();
        if (_disposed || IsResponding || question is null) return;
        if (response.Action != AcpElicitationAction.Accept)
        {
            ValidationText = RemoteBotConversationViewModel.Text("当前主机协议不支持拒绝或取消此提问；回答仍未提交。", "The host protocol cannot decline or cancel this question; no answer was sent.");
            return;
        }
        if (question.Fields.Any(f => f.CollectAnswers().Count == 0))
        {
            ValidationText = RemoteBotConversationViewModel.Text("请回答所有问题。", "Please answer every question.");
            return;
        }
        PendingResponse = RespondCardAsync(new AcpRespondMessage
        {
            EntryId = Id,
            Answers = question.Fields.ToDictionary(f => f.Id, f => f.Choices.Where(c => c.IsSelected).Select(c => c.Id).ToList(), StringComparer.Ordinal),
            FreeText = question.Fields.Where(f => f.AllowFreeText).ToDictionary(f => f.Id, f => f.FreeText, StringComparer.Ordinal),
        }, summary);
    }

    private async Task RespondCardAsync(AcpRespondMessage response, string summary)
    {
        if (_disposed || !IsConnected)
        {
            ValidationText = RemoteBotConversationViewModel.Text("主机未连接，回答尚未发送。", "Host disconnected; no answer was sent.");
            return;
        }
        var version = ++_responseVersion;
        var card = _card;
        ValidationText = null;
        IsResponding = true;
        try
        {
            var accepted = await _respond(response);
            if (_disposed || version != _responseVersion || !ReferenceEquals(card, _card)) return;
            if (!accepted)
            {
                RestoreResolution();
                ValidationText = RemoteBotConversationViewModel.Text("回答未发送成功，请重试。", "The response was not sent. Please retry.");
                return;
            }
            _acknowledgedSummary = summary;
            RestoreResolution();
        }
        catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException)
        {
            if (!_disposed && version == _responseVersion)
            {
                RestoreResolution();
                ValidationText = e.Message;
            }
        }
        finally
        {
            if (!_disposed && version == _responseVersion) IsResponding = false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ++_responseVersion;
        _presentation.Dispose();
    }
}
