using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows.Input;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Acp.Dialects;
using Octopus.Acp.Protocol;
using Octopus.Agents.Engine;
using Octopus.App.Collab;
using Octopus.App.Common.Mentions;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Remote;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Remote.Client;
using Octopus.Remote.Protocol;
using Octopus.Storage;
using Octopus.Terminal.Avalonia;
using TKCode.Arc.Icons.Lucide;
using TKCode.Arc.Localization;

namespace Octopus.App.AgentGui;

/// <summary>
/// Desktop GUI conversation tab mirrored from an ACP agent session running on a paired remote host or Octopus Cloud.
/// The agent process, dialect, and permissions stay on the host; this view model attaches over <see cref="RemoteHostClient"/>
/// (<c>acp/*</c>), projects snapshots &amp; sequence-ordered deltas directly into <see cref="AgentTimelineItem"/> instances
/// rendered 1:1 by <see cref="AgentTimelineView"/>, and forwards prompts, approvals, option changes, and uploads back.
/// </summary>
public sealed partial class RemoteAgentGuiTabViewModel : ObservableObject, IDisposable, IAgentConversationContext, IAgentQueuedPromptsContext, IEngineSessionHost
{
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(25);
    private static readonly ICommand NoOpCommand = new RelayCommand(() => { }, () => false);

    private readonly Project _project;
    private readonly ProjectItem _item;
    private readonly RemoteClientRuntime _runtime;
    private readonly IItemOpener? _opener;
    private readonly IPickerService? _pickers;
    private readonly ICollabCoordinator? _collab;
    private readonly IProjectService? _projects;
    private readonly Services.Workspaces.IWorkspaceManager? _workspaces;
    private readonly Func<RemoteHostClient, LlmTunnelProviderMessage?>? _tunnelProviderFactory;
    private readonly string _hostId;
    private readonly bool _isCloudHost;

    private sealed record ActiveTurnBeforeDisconnect(
        long Sequence,
        string? LastAssistantId,
        int LastAssistantMarkdownLength);

    // Sequence-ordered state matching HostConversations' protocol (AcpMessages.cs).
    private readonly List<AcpUpdateMessage> _earlyUpdates = [];
    private readonly Dictionary<string, AgentTimelineItem> _entriesById = new(StringComparer.Ordinal);
    private readonly List<string> _entryOrder = [];
    private readonly ConcurrentQueue<(RemoteHostClient Client, AcpUpdateMessage Update)> _pendingUpdates = new();
    private int _drainScheduled;
    private long _sequence;
    private bool _hasSnapshot;
    private bool _hasExplicitTasks;
    private ActiveTurnBeforeDisconnect? _activeTurnBeforeDisconnect;
    private string? _dismissedCollabTaskId;
    private bool _hasLocalInterruptionNotice;

    private RemoteHostClient? _client;
    private Action<AcpUpdateMessage>? _acpListener;
    private bool _started;
    private bool _attaching;
    private bool _attachAgain;
    private bool _disposed;

    // Mention editing & prompt history (mirrors AgentGuiTabViewModel).
    private readonly List<MentionToken> _draftMentions = [];
    private IReadOnlyList<MentionSpan> _mentionSpans = [];
    private readonly List<string> _promptHistory = [];
    private int _historyCursor = -1;
    private string _historyDraft = "";
    private bool _applyingHistory;
    private CancellationTokenSource? _mentionCts;
    private readonly SemaphoreSlim _attachGate = new(1, 1);
    private CancellationTokenSource? _uploadCts;

    // Pending uploaded attachments (remote host paths + display labels).
    private readonly List<(string RemotePath, AttachmentChipViewModel Chip)> _pendingAttachments = [];
    // Maps each mirrored QueuedPrompt to its host-side queue item id for acp/queueAction commands.
    private readonly Dictionary<QueuedPrompt, string> _queuedRemoteIds = [];
    private readonly ISettingsStore? _settings;

    public RemoteAgentGuiTabViewModel(
        Project project,
        ProjectItem item,
        RemoteClientRuntime runtime,
        IItemOpener? opener = null,
        IPickerService? pickers = null,
        bool isCloudHost = false,
        string? hostId = null,
        ICollabCoordinator? collab = null,
        IProjectService? projects = null,
        Services.Workspaces.IWorkspaceManager? workspaces = null,
        Func<RemoteHostClient, LlmTunnelProviderMessage?>? tunnelProviderFactory = null,
        ISettingsStore? settings = null)
    {
        _project = project;
        _item = item;
        _runtime = runtime;
        _opener = opener;
        _pickers = pickers;
        _collab = collab;
        _projects = projects;
        _workspaces = workspaces;
        _tunnelProviderFactory = tunnelProviderFactory;
        _settings = settings ?? AppHost.TryGetExisting<ISettingsStore>();
        // The host the conversation runs on: the project's, or (a workspace of a local project on another computer,
        // design/27) the workspace's.
        _hostId = hostId ?? project.RemoteHost ?? "";
        _isCloudHost = isCloudHost || runtime.IsCloudHost(_hostId);
        if (_hostId.Length > 0)
        {
            MarkdownImageCacheService.TryCurrent?.RegisterRemoteHost(_hostId);
        }

        AgentId = item.AgentId ?? "";
        AgentName = string.IsNullOrWhiteSpace(item.Title) ? (item.AgentId ?? "Agent") : item.Title;
        HostName = runtime.HostName(_hostId);
        WorkingDirectory = item.WorkingDirectory ?? project.Path;
        WorkingDirectoryName = ExtractFolderName(WorkingDirectory);

        Composer = new AgentComposerCapabilities(
            new AgentDefinition { Id = string.IsNullOrWhiteSpace(AgentId) ? "remote" : AgentId, Name = AgentName },
            GenericAcpDialect.Instance,
            PermissionModes.Default,
            initialModelId: null,
            initialEffortId: null,
            initialFast: null,
            onModeChanged: value => SendSetOptionAsync(AcpOptionKinds.Mode, value),
            onPermissionChanged: value => SendSetOptionAsync(AcpOptionKinds.Permission, value),
            onModelChanged: value => SendSetOptionAsync(AcpOptionKinds.Model, value),
            onConfigSelectChanged: (configId, value) => string.Equals(configId, AcpOptionKinds.Effort, StringComparison.Ordinal)
                ? SendSetOptionAsync(AcpOptionKinds.Effort, value)
                : SendSetOptionAsync(AcpOptionKinds.Custom, value, configId),
            onConfigBoolChanged: (configId, value) => configId is AcpOptionKinds.Fast or AcpOptionKinds.Thinking
                ? SendSetOptionAsync(configId, value ? "true" : "false")
                : SendSetOptionAsync(AcpOptionKinds.Custom, value ? "true" : "false", configId));
        Composer.UpdateFromRemote(new AcpComposerMessage(), supportsUpload: false, promoteLegacyPermissions: true);
        Composer.PropertyChanged += OnComposerPropertyChanged;
        Composer.AllCommands.CollectionChanged += OnComposerCommandsChanged;

        ScriptPreview.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ScriptPreviewViewModel.IsOpen))
            {
                OnPropertyChanged(nameof(ActiveScriptPreview));
            }
        };
        PlanPreview.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(PlanPreviewViewModel.IsOpen))
            {
                OnPropertyChanged(nameof(ActivePlanPreview));
            }
        };

        _runtime.StateChanged += OnHostStateChanged;
        _projects?.Changed += OnProjectsChanged;
        _settings?.Changed += OnSettingsChanged;
        ArcLanguage.Changed += OnLanguageChanged;
        IsTeamReadOnlyViewer = _runtime.IsTeamReadOnlyViewer(_hostId);
    }

    [ObservableProperty] public partial bool IsTeamReadOnlyViewer { get; private set; }

    public string TeamReadOnlyBadgeText => ArcLanguage.Culture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase)
        ? "只读 · Viewer"
        : "Read-only · Viewer";

    public string TeamReadOnlyBadgeTip => ArcLanguage.Culture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase)
        ? "当前以团队只读观察者（Viewer）角色连接，发送消息与审批操作已由宿主机禁用。"
        : "Connected as a read-only team Viewer. Sending prompts and approving tool actions are disabled by the host.";

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e)
    {
        if (_disposed) return;
        Ui(() =>
        {
            if (_disposed) return;
            OnPropertyChanged(nameof(TeamReadOnlyBadgeText));
            OnPropertyChanged(nameof(TeamReadOnlyBadgeTip));
            OnPropertyChanged(nameof(ComposerPlaceholder));
            OnPropertyChanged(nameof(ComposerHint));
            OnPropertyChanged(nameof(SendButtonTooltip));
        });
    }

    private void OnSettingsChanged(object? sender, EventArgs e)
    {
        if (_disposed) return;
        Ui(() =>
        {
            if (_disposed) return;
            OnPropertyChanged(nameof(ComposerPlaceholder));
            OnPropertyChanged(nameof(ComposerHint));
            OnPropertyChanged(nameof(SendButtonTooltip));
        });
    }

    private void OnClientTeamAuthChanged(TeamAuthenticateResultMessage _)
    {
        if (_disposed) return;
        Ui(() =>
        {
            if (_disposed) return;
            var live = _runtime.ClientOf(_hostId) ?? _client;
            IsTeamReadOnlyViewer = live?.IsTeamReadOnlyViewer == true || _runtime.IsTeamReadOnlyViewer(_hostId);
        });
    }

    private void OnProjectsChanged(object? sender, ProjectChangedEventArgs e)
    {
        if (_disposed) return;
        Dispatcher.UIThread.Post(NotifyWorkspaceAndParentProperties);
    }

    private void NotifyWorkspaceAndParentProperties()
    {
        if (_disposed) return;
        OnPropertyChanged(nameof(HasParentSession));
        OnPropertyChanged(nameof(ParentSessionTitle));
        OnPropertyChanged(nameof(HasDeviceWorkspace));
        OnPropertyChanged(nameof(WorkspaceBranch));
        OnPropertyChanged(nameof(BaseRefLabel));
        OnPropertyChanged(nameof(HasBaseRef));
        OnPropertyChanged(nameof(SyncStatusText));
        OnPropertyChanged(nameof(HasSyncStatus));
        OnPropertyChanged(nameof(CanFetchBackWorkspace));
        OnPropertyChanged(nameof(CanRemoveWorkspace));
        OnPropertyChanged(nameof(TunnelBadgeText));
        OnPropertyChanged(nameof(HasTunnelBadge));
        OnPropertyChanged(nameof(ModelSourceDetail));
    }

    private ProjectWorkspace? ResolvedWorkspace =>
        string.IsNullOrEmpty(_item.WorkspaceId)
            ? null
            : _project.Workspaces.FirstOrDefault(w => w.Id == _item.WorkspaceId);

    private ProjectItem? ResolvedParentItem =>
        !string.IsNullOrEmpty(_item.ParentItemId) && _projects is not null
            ? _projects.FindItem(_item.ParentItemId)
            : null;

    public Project Project => _project;
    public ProjectItem Item => _item;
    [ObservableProperty] public partial string AgentId { get; private set; } = "";
    public string HostId => _hostId;
    public string HostName { get; }
    public bool IsCloudHost => _isCloudHost;
    public LucideIconKind HostIcon => _isCloudHost ? LucideIconKind.Cloud : LucideIconKind.Monitor;
    public string WorkingDirectory { get; }
    public string WorkingDirectoryName { get; }

    public bool HasParentSession => ResolvedParentItem is not null;
    public string ParentSessionTitle => ResolvedParentItem?.DisplayTitle ?? "";
    public string BackToParentTip => HasParentSession
        ? AppLangResources.Format(AppLangResourceKind.RemoteBackToParentTip, ParentSessionTitle)
        : "";

    public bool HasDeviceWorkspace => ResolvedWorkspace?.IsOnOtherDevice() == true;
    public string WorkspaceBranch => ResolvedWorkspace?.DisplayName is { Length: > 0 } b ? b : WorkingDirectoryName;
    public string? BaseRefLabel => ResolvedWorkspace?.BaseRef is { Length: > 0 } b
        ? AppLangResources.Format(AppLangResourceKind.RemoteBaseRefLabel, b)
        : null;
    public bool HasBaseRef => !string.IsNullOrEmpty(BaseRefLabel);

    public string? TunnelBadgeText
    {
        get
        {
            var effectiveRef = _item.Launch?.BackendRef;
            if (effectiveRef is null
                && !string.IsNullOrWhiteSpace(_item.AgentId)
                && _project.AgentBackends is not null
                && _project.AgentBackends.TryGetValue(_item.AgentId, out var projectRef))
            {
                effectiveRef = projectRef;
            }
            if (effectiveRef is { Length: > 0 } bref && Octopus.Core.Agents.AgentBackendRefs.TryParseTunnel(bref, out _))
            {
                return AppLangResources.Get(AppLangResourceKind.RemoteLocalTunnelBadge);
            }
            return null;
        }
    }
    public bool HasTunnelBadge => !string.IsNullOrEmpty(TunnelBadgeText);

    public string? SyncStatusText
    {
        get
        {
            var ws = ResolvedWorkspace;
            if (ws is null) return null;
            if (ws.Device?.Missing == true || ws.SyncState == WorkspaceSyncState.RemoteMissing)
                return AppLangResources.Get(AppLangResourceKind.WorkspaceSyncRemovedRemotely);
            return ws.SyncState switch
            {
                WorkspaceSyncState.Fetched => AppLangResources.Get(AppLangResourceKind.WorkspaceSyncFetched),
                WorkspaceSyncState.Merged => AppLangResources.Get(AppLangResourceKind.WorkspaceSyncMerged),
                WorkspaceSyncState.Conflict => AppLangResources.Get(AppLangResourceKind.WorkspaceSyncConflict),
                WorkspaceSyncState.Unfetched => AppLangResources.Get(AppLangResourceKind.WorkspaceSyncUnfetched),
                _ => null,
            };
        }
    }
    public bool HasSyncStatus => !string.IsNullOrEmpty(SyncStatusText);
    public bool CanFetchBackWorkspace => HasDeviceWorkspace && ResolvedWorkspace?.Device?.Missing != true && _workspaces is not null;
    public bool CanRemoveWorkspace => HasDeviceWorkspace && _workspaces is not null;
    public string FetchBackButtonLabel => AppLangResources.Get(AppLangResourceKind.RemoteFetchBackButton);
    public string RemoveWorkspaceButtonLabel => AppLangResources.Get(AppLangResourceKind.RemoteCleanButton);
    public string SwitchToDeviceLabel => AppLangResources.Format(AppLangResourceKind.RemoteSwitchToDeviceView, HostName);
    public string HostConnectionDetail => _runtime.StateOf(_hostId) == RemoteHostState.Connected
        ? AppLangResources.Get(AppLangResourceKind.RemoteConnectedE2ee)
        : AppLangResources.Get(AppLangResourceKind.RemoteDisconnected);
    public string ModelSourceDetail => HasTunnelBadge
        ? AppLangResources.Get(AppLangResourceKind.RemoteModelSourceTunnel)
        : AppLangResources.Format(AppLangResourceKind.RemoteModelSourceDevice, HostName);

    [RelayCommand]
    private void JumpToParent()
    {
        if (ResolvedParentItem is { } parent && _projects is not null)
        {
            if (Composition.AppHost.Services.GetService(typeof(Windows.IDetachedWindowService)) is Windows.IDetachedWindowService detached
                && detached.FocusIfOpen(Windows.DetachedWindowKeys.ForItem(parent.Id)))
            {
                return;
            }
            _projects.ActivateItem(parent.Id);
        }
    }

    [RelayCommand]
    private async Task FetchBackWorkspaceAsync()
    {
        if (_workspaces is null || ResolvedWorkspace is not { } ws || !ws.IsOnOtherDevice()) return;
        await _workspaces.FetchBackFromDeviceAsync(_project, ws);
        NotifyWorkspaceAndParentProperties();
    }

    [RelayCommand]
    private async Task RemoveWorkspaceAsync()
    {
        if (_workspaces is null || ResolvedWorkspace is not { } ws || !ws.IsOnOtherDevice()) return;
        await _workspaces.RemoveWithConfirmAsync(_project, ws);
        NotifyWorkspaceAndParentProperties();
    }

    [RelayCommand]
    private void SwitchToHostDevice()
    {
        if (_projects is null || string.IsNullOrWhiteSpace(_hostId)) return;
        _projects.SetActiveDevice(DeviceKeys.Remote(_hostId));
    }

    public AgentTimelineCollection Timeline { get; } = [];
    public ObservableCollection<WorkflowTaskViewModel> WorkflowTasks { get; } = [];
    public ObservableCollection<QueuedPrompt> QueuedPrompts { get; } = [];
    public ObservableCollection<AttachmentChipViewModel> Attachments { get; } = [];
    /// <summary>Quoted text staged above the composer; goes out as quote blocks ahead of the typed prompt.</summary>
    public ObservableCollection<ComposerQuoteViewModel> Quotes { get; } = [];
    public bool HasQuotes => Quotes.Count > 0;
    public ObservableCollection<FileMentionSuggestion> MentionSuggestions { get; } = [];
    public ObservableCollection<AgentSwitchChoiceViewModel> SwitchableAgents { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEngineCapsuleOpen))]
    public partial bool IsAgentPickerOpen { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SwitchContextHint))]
    public partial bool SwitchCarryContext { get; set; } = true;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSelectSwitchTarget))]
    public partial bool IsSwitchingAgent { get; private set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPendingHandoff))]
    public partial string PendingHandoffBannerText { get; private set; } = "";

    private bool _hasRemoteSwitchedAgents;
    private readonly RemoteEngineSnapshot _engineSnapshot = new();
    private EnginePickerViewModel? _enginePicker;

    /// <summary>The unified agent / provider / model / effort picker, fed by what the host mirrors.</summary>
    public EnginePickerViewModel EnginePicker => _enginePicker ??= new EnginePickerViewModel(_engineSnapshot.Engines, _engineSnapshot.Agents, this);

    public string CurrentBackendRef => SessionBackend.Normalize(_engineSnapshot.CurrentBackendRef);
    public string? CurrentBackendLabel => _engineSnapshot.CurrentBackendLabel;
    public bool HasConversation => Timeline.Any(static i => i is UserTurnItem or AssistantTurnItem);

    public EngineContext CreateEngineContext() => new(
        EngineMode.Session,
        _project,
        IsRemoteHost: false,
        CurrentAgentId: AgentId,
        SessionAgentIds: SwitchableAgents.Where(a => a.WasInSession).Select(a => a.AgentId).ToHashSet(StringComparer.OrdinalIgnoreCase),
        Language: _settings?.Current.Appearance.Language);

    /// <summary>Applies an engine picker choice: model and effort of the running engine directly, anything else on the host.</summary>
    public async Task<bool> CommitEngineAsync(string agentId, SessionEngineTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        var backendChange = target.ApplyBackend && !SessionBackend.Same(target.BackendRef, CurrentBackendRef);
        if (string.Equals(agentId, AgentId, StringComparison.OrdinalIgnoreCase) && !backendChange)
        {
            if (!string.IsNullOrWhiteSpace(target.ModelId)) Composer.SelectedModelId = target.ModelId;
            if (!string.IsNullOrWhiteSpace(target.EffortId)) Composer.SelectedEffortId = target.EffortId;
            return true;
        }
        if (_client is null || _disposed || IsTurnActive || IsSwitchingAgent) return false;
        await SendSwitchAgentActionAsync(AcpSwitchAgentActions.Switch, agentId, SwitchCarryContext, target);
        return true;
    }

    public void StopTurn() => _ = CancelTurnAsync();

    partial void OnIsAgentPickerOpenChanged(bool value)
    {
        // The agent switcher is part of the unified picker: opening it opens the picker with the agent rail in front.
        if (value && !Composer.IsModelPickerOpen)
        {
            Composer.IsModelPickerOpen = true;
        }
    }
    public bool HasPendingHandoff => !string.IsNullOrWhiteSpace(PendingHandoffBannerText);
    public bool CanSwitchAgent => SwitchableAgents.Count > 1;
    /// <summary>Unified engine capsule is visible whenever either the agent switcher or the model picker is available.</summary>
    public bool ShowEngineCapsule => CanSwitchAgent || Composer.ShowModelSelector;

    /// <summary>Fallback standalone toolbar pickers shown only when the unified engine capsule is unavailable.</summary>
    public bool ShowStandaloneModeSelector => !ShowEngineCapsule && Composer.ShowModeSelector;
    public bool ShowStandalonePermissionSelector => !ShowEngineCapsule && Composer.ShowPermissionSelector;
    public bool ShowStandaloneFastToggle => !ShowEngineCapsule && Composer.ShowFastToggle;
    public bool ShowStandaloneThinkingToggle => !ShowEngineCapsule && Composer.ShowThinkingToggle;
    public bool ShowStandaloneCustomOptions => !ShowEngineCapsule && Composer.ShowCustomOptionsButton;
    /// <summary>Vertical separator inside the engine capsule between the agent logo and model selector.</summary>
    public bool ShowAgentCapsuleDivider => CanSwitchAgent && Composer.ShowModelSelector;
    /// <summary>When the agent has no model picker, show the agent name + chevron inside the capsule.</summary>
    public bool ShowAgentNameInCapsule => CanSwitchAgent && !Composer.ShowModelSelector;
    /// <summary>Highlights the unified engine capsule while either its agent or model popover is open.</summary>
    public bool IsEngineCapsuleOpen => IsAgentPickerOpen || Composer.IsModelPickerOpen;
    public string AgentSwitcherTooltip => AppLangResources.Format(AppLangResourceKind.AgentGuiSwitchAgentTip, AgentName);
    public bool CanSelectSwitchTarget => !IsTurnActive && !IsSwitchingAgent;
    public string SwitchContextHint => SwitchCarryContext
        ? AppLangResources.Get(AppLangResourceKind.AgentGuiSwitchCarryContextHint)
        : AppLangResources.Get(AppLangResourceKind.AgentGuiSwitchCleanContextHint);

    /// <summary>Shared composer capability model mirrored from the remote host (identical pickers, pinned models, provider tags, permissions &amp; toggles).</summary>
    public AgentComposerCapabilities Composer { get; }

    // Compatibility accessors forwarding to Composer.
    public ObservableCollection<ComposerChoiceItem> ModelChoices => Composer.ModelChoices;
    public ObservableCollection<ComposerChoiceItem> FilteredModelChoices => Composer.FilteredModelChoices;
    public ObservableCollection<ComposerChoiceItem> ModeChoices => Composer.ModeChoices;
    public ObservableCollection<ComposerChoiceItem> PermissionChoices => Composer.PermissionChoices;
    public ObservableCollection<ComposerChoiceItem> EffortChoices => Composer.EffortChoices;

    public ScriptPreviewViewModel ScriptPreview { get; } = new();
    public ScriptPreviewViewModel? ActiveScriptPreview => ScriptPreview.IsOpen ? ScriptPreview : null;
    public PlanPreviewViewModel PlanPreview { get; } = new();
    public PlanPreviewViewModel? ActivePlanPreview => PlanPreview.IsOpen ? PlanPreview : null;

    [ObservableProperty] public partial string AgentName { get; private set; } = "";
    [ObservableProperty] public partial AgentGuiState State { get; private set; } = AgentGuiState.Connecting;
    [ObservableProperty] public partial string? StatusDetail { get; private set; }
    [ObservableProperty] public partial string? ErrorBanner { get; private set; }
    [ObservableProperty] public partial bool HasEarlier { get; private set; }
    [ObservableProperty] public partial int QueuedCount { get; private set; }
    [ObservableProperty] public partial bool IsUploading { get; private set; }

    [ObservableProperty] public partial string InputText { get; set; } = "";
    [ObservableProperty] public partial int ComposerCaretIndex { get; set; }
    [ObservableProperty] public partial IReadOnlyList<MentionToken> MentionTokens { get; private set; } = [];
    public IReadOnlyList<MentionSpan> MentionSpans => _mentionSpans;
    [ObservableProperty] public partial bool IsMentionPopupOpen { get; set; }
    public ObservableCollection<SlashCommandSuggestion> FilteredCommands { get; } = [];
    [ObservableProperty] public partial bool IsCommandPopupOpen { get; set; }
    private string? _lastCommandFilterQuery;
    private bool _lastCommandFilterIsLeading;
    private string? _dismissedSlashTriggerKey;
    private string? _dismissedSlashTriggerText;
    private int _lastInputLength;
    private int _caretForPickers;
    [ObservableProperty] public partial bool IsPinnedToBottom { get; set; } = true;
    [ObservableProperty] public partial bool IsTasksExpanded { get; set; }
    [ObservableProperty] public partial bool IsQueueExpanded { get; set; } = true;

    public bool IsBusy => State is AgentGuiState.Connecting or AgentGuiState.Working;
    public bool IsTurnActive => State is AgentGuiState.Working or AgentGuiState.Waiting;
    public bool IsEmptyTimeline => Timeline.Count == 0 && State != AgentGuiState.Error;
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorBanner);
    public bool HasAttachments => Attachments.Count > 0;
    public bool HasQueuedPrompts => QueuedPrompts.Count > 0;
    public bool IsQueuePaused => false;
    public bool ShowResumeQueueButton => false;
    public bool ShowCollapsedQueuePreview => !IsQueueExpanded && HasQueuedPrompts;
    public string FirstQueuedPreview => QueuedPrompts.Count > 0 ? QueuedPrompts[0].PreviewText : "";
    /// <summary>Fallback header badge only when an older host reports QueuedCount without detailed QueuedPrompts.</summary>
    public bool HasQueued => QueuedCount > 0 && !HasQueuedPrompts;
    public string QueuedBadgeText => AppLangResources.Format(AppLangResourceKind.AgentGuiQueuedBadge, QueuedPrompts.Count > 0 ? QueuedPrompts.Count : QueuedCount);
    public bool ShowJumpToBottom => !IsPinnedToBottom && Timeline.Count > 0;

    public bool HasWorkflowTasks => WorkflowTasks.Count > 0;
    public bool HasRunningWorkflowTasks => WorkflowTasks.Any(t => t.IsInProgress);
    public bool HasFailedWorkflowTasks => !HasRunningWorkflowTasks && WorkflowTasks.Any(t => t.IsFailed);
    public bool HasCompletedWorkflowTasks => HasWorkflowTasks && !HasRunningWorkflowTasks && !HasFailedWorkflowTasks;
    public string TasksTrayTitle => AppLangResources.Get(AppLangResourceKind.AgentGuiActivityTrayTitleTasks);
    public string WorkflowProgressRatioText
    {
        get
        {
            if (WorkflowTasks.Count == 0) return "";
            var done = WorkflowTasks.Count(t => t.IsCompleted);
            return $"{done}/{WorkflowTasks.Count}";
        }
    }
    public double WorkflowProgressPercent => WorkflowTasks.Count == 0
        ? 0
        : 100.0 * WorkflowTasks.Count(t => t.IsCompleted) / WorkflowTasks.Count;
    public bool IsAllWorkflowTasksCompleted => WorkflowTasks.Count > 0 && WorkflowTasks.All(t => t.IsCompleted);
    public string? ActiveWorkflowTaskTitle
    {
        get
        {
            var active = WorkflowTasks.FirstOrDefault(t => t.IsInProgress);
            if (active is null) return null;
            return !string.IsNullOrWhiteSpace(active.ActiveForm) ? active.ActiveForm : active.Title;
        }
    }
    public bool ShowCollapsedActiveTaskPreview => HasWorkflowTasks && !IsTasksExpanded && !string.IsNullOrWhiteSpace(ActiveWorkflowTaskTitle);

    public bool SupportsSlashCommands => Composer.SupportsSlashCommands;
    public bool SupportsUpload => _client?.SupportsUpload == true;
    public bool SupportsMentions => _client?.SupportsAcpGui == true && RemoteHello.Shared(_client.OwnHello, _client.HostHello).Contains(RemoteMethods.CapabilityAcpMentions);

    public string? SelectedModelId => Composer.SelectedModelId;
    public string? SelectedModeId => Composer.SelectedModeId;
    public string? SelectedPermissionId => Composer.SelectedPermissionId;
    public string? SelectedEffortId => Composer.SelectedEffortId;
    public bool ShowModelSelector => Composer.ShowModelSelector;
    public bool ShowModelSearch => Composer.ShowModelSearch;
    public bool ShowNoModelMatches => Composer.ShowNoModelMatches;
    public bool ShowModeSelector => Composer.ShowModeSelector;
    public bool ShowPermissionSelector => Composer.ShowPermissionSelector;
    public bool ShowEffortSelector => Composer.ShowEffortSelector;
    public bool ShowSplitEffortInCapsule => Composer.ShowSplitEffortInCapsule;
    public bool ShowStandaloneEffortSelector => Composer.ShowStandaloneEffortSelector;
    public IReadOnlyList<string> EffortStepLabels => Composer.EffortStepLabels;
    public string SelectedModelLabel => Composer.SelectedModelLabel;
    public string? SelectedModelIconKey => Composer.SelectedModelIconKey;
    public string SelectedModeLabel => Composer.SelectedModeLabel;
    public string SelectedEffortLabel => Composer.SelectedEffortLabel;

    public string SourceLabel => HostName;
    public string EmptyTitle => AppLangResources.Format(AppLangResourceKind.AgentGuiEmptyTitle, AgentName);
    public IReadOnlyList<string> QuickPrompts { get; } =
    [
        AppLangResources.Get(AppLangResourceKind.AgentGuiQuickPromptOverview),
        AppLangResources.Get(AppLangResourceKind.AgentGuiQuickPromptDiff),
        AppLangResources.Get(AppLangResourceKind.AgentGuiQuickPromptTests),
    ];

    public string ComposerFooterShortcutHint => OperatingSystem.IsMacOS()
        ? AppLangResources.Get(AppLangResourceKind.AgentGuiComposerFooterShortcutsMac)
        : AppLangResources.Get(AppLangResourceKind.AgentGuiComposerFooterShortcutsOther);

    bool IAgentComposerContext.IsInputEnabled => true;
    bool IAgentComposerContext.HasSessionMention => false;
    bool IAgentComposerContext.IsDirectRelayMode => false;
    string IAgentComposerContext.RouteModeLabel => "";
    ICommand IAgentComposerContext.ToggleCommandPopupCommand => ToggleCommandPopupCommand;
    ICommand IAgentComposerContext.ToggleFilePopupCommand => NoOpCommand;
    ICommand IAgentComposerContext.ToggleRouteModeCommand => NoOpCommand;
    ICommand IAgentComposerContext.PickImageCommand => PickImageCommand;
    ICommand IAgentComposerContext.ComposerActionCommand => ComposerActionCommand;
    ICommand IAgentConversationContext.UseQuickPromptCommand => UseQuickPromptCommand;
    ICommand IAgentQueuedPromptsContext.ToggleQueueExpandedCommand => ToggleQueueExpandedCommand;
    ICommand IAgentQueuedPromptsContext.ResumeQueueCommand => NoOpCommand;
    ICommand IAgentQueuedPromptsContext.ClearQueuedPromptsCommand => ClearQueuedPromptsCommand;

    private void OnComposerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName)) return;
        switch (e.PropertyName)
        {
            case nameof(AgentComposerCapabilities.SelectedModelId):
            case nameof(AgentComposerCapabilities.SelectedModeId):
            case nameof(AgentComposerCapabilities.SelectedPermissionId):
            case nameof(AgentComposerCapabilities.SelectedEffortId):
            case nameof(AgentComposerCapabilities.ShowModelSelector):
                OnPropertyChanged(e.PropertyName);
                OnPropertyChanged(nameof(ShowEngineCapsule));
                OnPropertyChanged(nameof(ShowAgentCapsuleDivider));
                OnPropertyChanged(nameof(ShowAgentNameInCapsule));
                OnPropertyChanged(nameof(ShowStandaloneModeSelector));
                OnPropertyChanged(nameof(ShowStandalonePermissionSelector));
                OnPropertyChanged(nameof(ShowStandaloneFastToggle));
                OnPropertyChanged(nameof(ShowStandaloneThinkingToggle));
                OnPropertyChanged(nameof(ShowStandaloneCustomOptions));
                break;
            case nameof(AgentComposerCapabilities.IsModelPickerOpen):
                OnPropertyChanged(nameof(IsEngineCapsuleOpen));
                break;
            case nameof(AgentComposerCapabilities.ShowModeSelector):
                OnPropertyChanged(e.PropertyName);
                OnPropertyChanged(nameof(ShowStandaloneModeSelector));
                break;
            case nameof(AgentComposerCapabilities.ShowPermissionSelector):
                OnPropertyChanged(e.PropertyName);
                OnPropertyChanged(nameof(ShowStandalonePermissionSelector));
                break;
            case nameof(AgentComposerCapabilities.ShowFastToggle):
                OnPropertyChanged(nameof(ShowStandaloneFastToggle));
                break;
            case nameof(AgentComposerCapabilities.ShowThinkingToggle):
                OnPropertyChanged(nameof(ShowStandaloneThinkingToggle));
                break;
            case nameof(AgentComposerCapabilities.ShowCustomOptionsButton):
                OnPropertyChanged(nameof(ShowStandaloneCustomOptions));
                break;
            case nameof(AgentComposerCapabilities.ShowModelSearch):
            case nameof(AgentComposerCapabilities.ShowNoModelMatches):
            case nameof(AgentComposerCapabilities.ShowEffortSelector):
            case nameof(AgentComposerCapabilities.ShowSplitEffortInCapsule):
            case nameof(AgentComposerCapabilities.ShowStandaloneEffortSelector):
            case nameof(AgentComposerCapabilities.EffortStepLabels):
            case nameof(AgentComposerCapabilities.SelectedModelLabel):
            case nameof(AgentComposerCapabilities.SelectedModelIconKey):
            case nameof(AgentComposerCapabilities.SelectedModeLabel):
            case nameof(AgentComposerCapabilities.SelectedEffortLabel):
                OnPropertyChanged(e.PropertyName);
                break;
        }
    }

    public string StatusText => !string.IsNullOrWhiteSpace(StatusDetail)
        ? StatusDetail!
        : State switch
        {
            AgentGuiState.Connecting => AppLangResources.Get(AppLangResourceKind.AgentGuiStatusConnecting),
            AgentGuiState.Ready => AppLangResources.Get(AppLangResourceKind.AgentGuiStatusReady),
            AgentGuiState.Working => AppLangResources.Get(AppLangResourceKind.AgentGuiStatusThinking),
            AgentGuiState.Waiting => AppLangResources.Get(AppLangResourceKind.AgentGuiStatusWaiting),
            AgentGuiState.Error => AppLangResources.Get(AppLangResourceKind.AgentGuiStatusError),
            _ => AppLangResources.Get(AppLangResourceKind.AgentGuiStatusDisconnected),
        };

    internal string ComposerSendShortcutMode => ComposerSendShortcut.ResolveMode(_settings);
    public string ComposerPlaceholder => ComposerSendShortcut.FormatComposerPlaceholder(AgentName, ComposerSendShortcutMode);
    public string ComposerHint => ComposerSendShortcut.FormatComposerHint(ComposerSendShortcutMode);

    public bool HasDraftContent => !string.IsNullOrWhiteSpace(InputText) || Attachments.Count > 0 || Quotes.Count > 0;
    public bool CanSend => !_disposed && !IsUploading && State is AgentGuiState.Ready or AgentGuiState.Working or AgentGuiState.Waiting && HasDraftContent;
    public bool ShowComposerLoading => IsTurnActive && !HasDraftContent;
    public bool CanStopFromComposerButton => ShowComposerLoading;
    public string SendButtonTooltip => ShowComposerLoading
        ? AppLangResources.Get(AppLangResourceKind.AgentGuiStop)
        : IsTurnActive
            ? ComposerSendShortcut.FormatQueuePromptTooltip(ComposerSendShortcutMode)
            : AppLangResources.Get(AppLangResourceKind.AgentGuiSend);

    public event EventHandler<bool>? ScrollToBottomRequested;
    public event EventHandler? FocusComposerRequested;

    partial void OnStateChanged(AgentGuiState value)
    {
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(IsTurnActive));
        OnPropertyChanged(nameof(IsEmptyTimeline));
        OnPropertyChanged(nameof(StatusText));
        NotifyComposerActionChanged();
    }

    partial void OnStatusDetailChanged(string? value) => OnPropertyChanged(nameof(StatusText));

    partial void OnErrorBannerChanged(string? value)
    {
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(IsEmptyTimeline));
    }

    partial void OnQueuedCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasQueued));
        OnPropertyChanged(nameof(QueuedBadgeText));
    }

    partial void OnIsTasksExpandedChanged(bool value) => OnPropertyChanged(nameof(ShowCollapsedActiveTaskPreview));

    partial void OnIsQueueExpandedChanged(bool value) => OnPropertyChanged(nameof(ShowCollapsedQueuePreview));

    partial void OnIsPinnedToBottomChanged(bool value) => OnPropertyChanged(nameof(ShowJumpToBottom));

    partial void OnIsUploadingChanged(bool value) => NotifyComposerActionChanged();

    partial void OnInputTextChanged(string oldValue, string newValue)
    {
        if (!_applyingHistory && _mentionSpans.Count > 0)
        {
            if (MentionText.RepairEdit(oldValue, _mentionSpans, newValue) is { } repaired)
            {
                _applyingHistory = true;
                InputText = repaired.Text;
                ComposerCaretIndex = repaired.Caret;
                _applyingHistory = false;
                RefreshMentions(repaired.Text);
                NotifyComposerActionChanged();
                return;
            }
        }
        var delta = newValue.Length - _lastInputLength;
        _lastInputLength = newValue.Length;
        _caretForPickers = Math.Clamp(_caretForPickers + delta, 0, newValue.Length);
        RefreshMentions(newValue);
        NotifyComposerActionChanged();
        UpdateInlinePickers();
    }

    partial void OnComposerCaretIndexChanged(int oldValue, int newValue)
    {
        if (_mentionSpans.Count > 0)
        {
            var snapped = MentionText.SnapCaret(newValue, oldValue, _mentionSpans);
            if (snapped != newValue)
            {
                ComposerCaretIndex = snapped;
                return;
            }
        }
        var caret = Math.Clamp(newValue, 0, InputText.Length);
        if (_caretForPickers != caret)
        {
            _caretForPickers = caret;
            RefreshMentions(InputText);
        }
        UpdateInlinePickers();
    }

    /// <summary>Begins connecting to the remote host and attaching to this GUI conversation (idempotent).</summary>
    public void EnsureStarted()
    {
        if (_disposed || _started) return;
        _started = true;
        _ = AttachOrConnectAsync();
    }

    [RelayCommand]
    public Task ReloadAsync()
    {
        _hasLocalInterruptionNotice = false;
        return AttachOrConnectAsync(forceReset: true, reconnect: true);
    }

    /// <summary>Quote reply: stages the selected text as a card above the composer and focuses it for the follow-up.</summary>
    [RelayCommand]
    public void QuoteSelection(string? selection)
    {
        var text = selection?.Replace("\r\n", "\n").Trim('\r', '\n');
        if (string.IsNullOrWhiteSpace(text)) return;
        if (!Quotes.Any(q => q.Text == text))
        {
            Quotes.Add(new ComposerQuoteViewModel(text, RemoveQuote));
            OnPropertyChanged(nameof(HasQuotes));
            NotifyComposerActionChanged();
        }
        FocusComposerRequested?.Invoke(this, EventArgs.Empty);
    }

    private void RemoveQuote(ComposerQuoteViewModel quote)
    {
        if (!Quotes.Remove(quote)) return;
        OnPropertyChanged(nameof(HasQuotes));
        NotifyComposerActionChanged();
    }

    [RelayCommand]
    private void ToggleTasksExpanded() => IsTasksExpanded = !IsTasksExpanded;

    [RelayCommand]
    private void ToggleQueueExpanded() => IsQueueExpanded = !IsQueueExpanded;

    [RelayCommand]
    private Task ClearQueuedPromptsAsync() => ManageRemoteQueueAsync(AcpQueueActions.Clear, null);

    [RelayCommand]
    private void UseQuickPrompt(string? prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt)) return;
        InputText = prompt;
        ComposerCaretIndex = prompt.Length;
        FocusComposerRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void JumpToBottom()
    {
        IsPinnedToBottom = true;
        ScrollToBottomRequested?.Invoke(this, true);
    }

    [RelayCommand]
    private Task ComposerActionAsync()
    {
        if (ShowComposerLoading) return CancelTurnAsync();
        if (CanSend) return SendPromptAsync();
        return Task.CompletedTask;
    }

    [RelayCommand]
    public Task SendPromptAsync() => SendPromptCoreAsync(immediate: false);

    public Task SendPromptNowAsync() => SendPromptCoreAsync(immediate: true);

    private async Task SendPromptCoreAsync(bool immediate)
    {
        if (!CanSend) return;
        var text = InputText.Trim();
        var mentions = MentionText.DistinctInOrder(_mentionSpans).Where(static m => !MentionText.IsNonCollabKind(m.Kind)).ToList();
        var remoteAttachments = _pendingAttachments.Select(a => a.RemotePath).ToList();
        if (text.Length == 0 && remoteAttachments.Count == 0 && Quotes.Count == 0) return;
        var prompt = QuoteText.Compose(Quotes.Select(static q => q.Text), text);

        var client = await EnsureClientAsync();
        if (client is null)
        {
            ErrorBanner = _runtime.ErrorOf(_hostId) ?? AppLangResources.Get(AppLangResourceKind.AgentGuiStatusDisconnected);
            return;
        }

        // Remember history before clearing draft.
        if (text.Length > 0 && (_promptHistory.Count == 0 || !string.Equals(_promptHistory[^1], text, StringComparison.Ordinal)))
        {
            _promptHistory.Add(text);
        }
        _historyCursor = -1;
        _historyDraft = "";

        var mentionMessages = SupportsMentions && mentions.Count > 0
            ? mentions.Select(m => new AcpMentionMessage
            {
                Kind = m.Kind,
                TargetId = m.TargetId,
                Text = m.Text,
                AgentId = m.AgentId,
            }).ToList()
            : null;

        // Clear draft optimistically.
        _applyingHistory = true;
        InputText = "";
        _draftMentions.Clear();
        RefreshMentions(InputText);
        IsMentionPopupOpen = false;
        IsCommandPopupOpen = false;
        _applyingHistory = false;
        _pendingAttachments.Clear();
        Attachments.Clear();
        Quotes.Clear();
        OnPropertyChanged(nameof(HasAttachments));
        OnPropertyChanged(nameof(HasQuotes));
        NotifyComposerActionChanged();

        string? resumeDeliveryId = null;
        if (_collab is not null)
        {
            try
            {
                resumeDeliveryId = await _collab.TryResumeDisconnectedRemoteTaskAsync(_item.Id).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
            }
        }

        try
        {
            await client.SendPromptAsync(_item.Id, prompt, remoteAttachments.Count > 0 ? remoteAttachments : null, mentionMessages, immediate, resumeDeliveryId).ConfigureAwait(false);
            Ui(() =>
            {
                _activeTurnBeforeDisconnect = null;
                _hasLocalInterruptionNotice = false;
                DismissCurrentFailedCollabNotice();
                ErrorBanner = null;
                IsPinnedToBottom = true;
                ScrollToBottomRequested?.Invoke(this, true);
            });
        }
        catch (Exception e) when (e is IOException or RemoteException or ObjectDisposedException)
        {
            if (!string.IsNullOrWhiteSpace(resumeDeliveryId))
            {
                _collab?.NotifyTurnAborted(
                    _item.Id,
                    $"Could not send continuation prompt: {e.Message}",
                    failed: true,
                    new CollabTurnRef(null, null, resumeDeliveryId),
                    CollabExitReasons.ConnectFailed,
                    kind: CollabAbortKind.Disconnect);
            }
            Ui(() => ErrorBanner = e.Message);
        }
    }

    [RelayCommand]
    public async Task CancelTurnAsync()
    {
        if (_client is not { } client) return;
        try
        {
            await client.CancelTurnAsync(_item.Id).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or RemoteException or ObjectDisposedException)
        {
            Ui(() => ErrorBanner = e.Message);
        }
    }

    [RelayCommand]
    private async Task PickImageAsync()
    {
        if (_pickers is null || !SupportsUpload) return;
        var path = await _pickers.PickImageAsync();
        if (!string.IsNullOrWhiteSpace(path))
        {
            await AttachFilePathsAsync([path]);
        }
    }

    public async Task AttachFilePathsAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0 || _disposed || !SupportsUpload) return;
        if (!_attachGate.Wait(0)) return;

        using var uploadCts = new CancellationTokenSource();
        _uploadCts = uploadCts;
        IsUploading = true;
        try
        {
            var client = await EnsureClientAsync();
            if (client is null || _disposed || uploadCts.IsCancellationRequested) return;

            var (smallFiles, workspaceItems) = await Task.Run(() =>
            {
                var small = new List<string>();
                var workspace = new List<string>();
                foreach (var localPath in paths)
                {
                    uploadCts.Token.ThrowIfCancellationRequested();
                    if (string.IsNullOrWhiteSpace(localPath)) continue;
                    if (Directory.Exists(localPath))
                    {
                        workspace.Add(localPath);
                    }
                    else if (File.Exists(localPath))
                    {
                        var info = new FileInfo(localPath);
                        if (info.Length > RemoteMethods.UploadMaxBytes)
                        {
                            workspace.Add(localPath);
                        }
                        else
                        {
                            small.Add(localPath);
                        }
                    }
                }
                return (small, workspace);
            }, uploadCts.Token).ConfigureAwait(false);

            foreach (var localPath in smallFiles)
            {
                uploadCts.Token.ThrowIfCancellationRequested();
                var fileName = Path.GetFileName(localPath);
                var ext = Path.GetExtension(fileName).ToLowerInvariant();
                var isImage = ext is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp";
                if (isImage)
                {
                    var bytes = await File.ReadAllBytesAsync(localPath, uploadCts.Token).ConfigureAwait(false);
                    var remotePath = await client.UploadAsync(_item.Id, fileName, bytes, cancellationToken: uploadCts.Token).ConfigureAwait(false);
                    Ui(() => AddPendingAttachment(remotePath, fileName, imageBytes: bytes));
                }
                else
                {
                    await using var stream = new FileStream(
                        localPath,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite,
                        128 * 1024,
                        FileOptions.Asynchronous | FileOptions.SequentialScan);
                    var remotePath = await client.UploadAsync(_item.Id, fileName, stream, stream.Length, cancellationToken: uploadCts.Token).ConfigureAwait(false);
                    Ui(() => AddPendingAttachment(remotePath, fileName, imageBytes: null));
                }
            }

            if (workspaceItems.Count > 0)
            {
                if (string.IsNullOrWhiteSpace(WorkingDirectory) || string.IsNullOrWhiteSpace(_hostId))
                {
                    Ui(() => ErrorBanner = AppLangResources.Get(AppLangResourceKind.TerminalRemoteDropUnavailable));
                }
                else
                {
                    var dialogs = Composition.AppHost.Get<IDialogService>();
                    var confirmed = await dialogs.ConfirmAsync(
                        AppLangResources.Get(AppLangResourceKind.RemoteAgentDropLargeConfirmTitle),
                        AppLangResources.Format(AppLangResourceKind.RemoteAgentDropLargeConfirmBody, workspaceItems.Count, WorkingDirectory),
                        AppLangResources.Get(AppLangResourceKind.TerminalRemoteDropConfirm)).ConfigureAwait(false);
                    if (confirmed && !_disposed && !uploadCts.IsCancellationRequested)
                    {
                        var tree = Composition.AppHost.Get<RemoteProjectAccess>().TreeOfHost(_hostId);
                        var uploader = Composition.AppHost.Get<Explorer.Files.FileUploadService>();
                        var result = await uploader.UploadAsync(
                            workspaceItems,
                            WorkingDirectory,
                            tree,
                            isRemote: true,
                            (fileName, folder, hasMore) => dialogs.AskFileConflictAsync(fileName, folder, hasMore),
                            progress: null,
                            uploadCts.Token).ConfigureAwait(false);
                        if (result.Failures.Count > 0)
                        {
                            Ui(() => ErrorBanner = result.Failures[0].Message);
                        }
                        if (result.TopLevelTargetPaths.Count > 0 && (result.UploadedCount > 0 || result.CreatedDirectoryCount > 0))
                        {
                            var isWindowsRemote = Explorer.Files.FileUploadService.IsWindowsPath(WorkingDirectory);
                            var insertedPaths = TerminalFileDrop.FormatPaths(result.TopLevelTargetPaths, isWindowsRemote);
                            if (!string.IsNullOrEmpty(insertedPaths))
                            {
                                Ui(() =>
                                {
                                    var text = InputText;
                                    var caret = Math.Clamp(ComposerCaretIndex, 0, text.Length);
                                    var prefix = caret > 0 && !char.IsWhiteSpace(text[caret - 1]) ? " " : "";
                                    var suffix = caret < text.Length && !char.IsWhiteSpace(text[caret]) ? " " : "";
                                    var piece = prefix + insertedPaths + suffix;
                                    InputText = text.Insert(caret, piece);
                                    ComposerCaretIndex = caret + piece.Length;
                                });
                            }
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e) when (e is IOException or RemoteException or InvalidDataException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            Ui(() => ErrorBanner = e.Message);
        }
        finally
        {
            Interlocked.CompareExchange(ref _uploadCts, null, uploadCts);
            Ui(() => IsUploading = false);
            _attachGate.Release();
        }
    }

    public async Task AttachImageBytesAsync(byte[] pngBytes, string fileName)
    {
        if (pngBytes.Length == 0 || !SupportsUpload) return;
        var client = await EnsureClientAsync();
        if (client is null) return;

        IsUploading = true;
        try
        {
            var remotePath = await client.UploadAsync(_item.Id, fileName, pngBytes).ConfigureAwait(false);
            Ui(() => AddPastedImage(remotePath, pngBytes));
        }
        catch (Exception e) when (e is IOException or RemoteException or InvalidDataException)
        {
            Ui(() => ErrorBanner = e.Message);
        }
        finally
        {
            Ui(() => IsUploading = false);
        }
    }

    /// <summary>
    /// A pasted image is named "图1", "图2"… and that name goes into the prompt at the caret as an inline <c>#图1</c> token,
    /// so the sentence can say which picture it means.
    /// </summary>
    private void AddPastedImage(string remotePath, byte[] imageBytes)
    {
        var label = AppLangResources.Format(AppLangResourceKind.AgentGuiPastedImageLabel, MentionText.NextImageNumber(_draftMentions));
        AddPendingAttachment(remotePath, label, "image", imageBytes);
        var token = MentionText.BuildImageToken(label);
        _draftMentions.Add(token);
        var text = InputText;
        var caret = Math.Clamp(ComposerCaretIndex, 0, text.Length);
        var inserted = MentionText.InsertToken(text, caret, caret, token.Text);
        // Make the token known before the text changes, so the edit is not mistaken for a half-deleted token.
        RefreshMentions(text);
        InputText = inserted.Text;
        ComposerCaretIndex = inserted.Caret;
    }

    private void RemoveImageToken(AcpPromptAttachment attachment)
    {
        if (attachment.Kind != "image") return;
        var token = _draftMentions.FirstOrDefault(t => t.Kind == MentionText.ImageKind && t.TargetId == attachment.DisplayName);
        if (token is null) return;

        MentionSpan? found = null;
        foreach (var candidate in _mentionSpans)
        {
            if (candidate.Token == token) { found = candidate; break; }
        }
        _draftMentions.Remove(token);
        RefreshMentions(InputText);
        if (found is not { } span) return;
        var text = InputText;
        var end = span.End < text.Length && text[span.End] == ' ' ? span.End + 1 : span.End;
        InputText = string.Concat(text.AsSpan(0, span.Start), text.AsSpan(end));
        ComposerCaretIndex = span.Start;
    }

    private void AddPendingAttachment(string remotePath, string displayName, string? kindOverride = null, byte[]? imageBytes = null)
    {
        var ext = Path.GetExtension(displayName).ToLowerInvariant();
        var kind = kindOverride ?? (ext is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp" ? "image" : "file");
        var attachment = new AcpPromptAttachment
        {
            Kind = kind,
            Path = remotePath,
            DisplayName = displayName,
        };
        void OnRemoved(AttachmentChipViewModel removed)
        {
            var idx = _pendingAttachments.FindIndex(p => ReferenceEquals(p.Chip, removed));
            if (idx >= 0) _pendingAttachments.RemoveAt(idx);
            Attachments.Remove(removed);
            RemoveImageToken(removed.Attachment);
            OnPropertyChanged(nameof(HasAttachments));
            NotifyComposerActionChanged();
        }
        // The remote path means nothing on this machine, so a picture's thumbnail comes from the bytes that were just uploaded.
        var chip = kind == "image" && imageBytes is { Length: > 0 }
            ? AttachmentChipViewModel.RemovableImage(attachment, imageBytes, OnRemoved)
            : AttachmentChipViewModel.Removable(attachment, OnRemoved);
        _pendingAttachments.Add((remotePath, chip));
        Attachments.Add(chip);
        OnPropertyChanged(nameof(HasAttachments));
        NotifyComposerActionChanged();
    }

    // ---- Slash command and mention popup navigation ----

    public bool MovePickerSelection(int delta)
    {
        if (IsCommandPopupOpen && FilteredCommands.Count > 0)
        {
            var commandCurrent = -1;
            for (var i = 0; i < FilteredCommands.Count; i++)
            {
                if (FilteredCommands[i].IsSelected) { commandCurrent = i; break; }
            }
            var commandNext = commandCurrent < 0 ? 0 : (commandCurrent + delta + FilteredCommands.Count) % FilteredCommands.Count;
            for (var i = 0; i < FilteredCommands.Count; i++) FilteredCommands[i].IsSelected = i == commandNext;
            return true;
        }
        if (!IsMentionPopupOpen || MentionSuggestions.Count == 0) return false;
        var current = -1;
        for (var i = 0; i < MentionSuggestions.Count; i++)
        {
            if (MentionSuggestions[i].IsSelected) { current = i; break; }
        }
        var next = current < 0 ? 0 : (current + delta + MentionSuggestions.Count) % MentionSuggestions.Count;
        for (var i = 0; i < MentionSuggestions.Count; i++) MentionSuggestions[i].IsSelected = i == next;
        return true;
    }

    public bool CommitSelectedPickerItem()
    {
        if (IsCommandPopupOpen && FilteredCommands.Count > 0)
        {
            InsertSlashCommand(FilteredCommands.FirstOrDefault(s => s.IsSelected) ?? FilteredCommands[0]);
            return true;
        }
        if (!IsMentionPopupOpen || MentionSuggestions.Count == 0) return false;
        var chosen = MentionSuggestions.FirstOrDefault(s => s.IsSelected) ?? MentionSuggestions[0];
        InsertMention(chosen);
        return true;
    }

    [RelayCommand]
    private void InsertMention(FileMentionSuggestion? suggestion)
    {
        if (suggestion is null) return;
        var caret = Math.Clamp(_caretForPickers, 0, InputText.Length);
        var query = MentionText.FindQuery(InputText, caret, _mentionSpans);
        var start = query?.Start ?? caret;
        var end = query?.End ?? caret;

        var label = MentionText.BuildLabel(suggestion.RelativePath, suggestion.Subtitle, suggestion.Kind, suggestion.TargetId, _draftMentions);
        var token = new MentionToken(suggestion.Kind, suggestion.TargetId, label, suggestion.AgentId);
        if (!_draftMentions.Any(t => t.Kind == token.Kind && string.Equals(t.TargetId, token.TargetId, StringComparison.Ordinal)))
        {
            _draftMentions.Add(token);
        }
        var repaired = MentionText.InsertToken(InputText, start, end, label);
        _applyingHistory = true;
        InputText = repaired.Text;
        ComposerCaretIndex = repaired.Caret;
        _applyingHistory = false;
        RefreshMentions(repaired.Text);
        IsMentionPopupOpen = false;
        FocusComposerRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void ToggleCommandPopup()
    {
        if (IsCommandPopupOpen)
        {
            DismissInlinePickers();
            return;
        }

        _dismissedSlashTriggerKey = null;
        var text = InputText;
        var caret = Math.Clamp(_caretForPickers, 0, text.Length);
        if (SlashCommandText.FindQuery(text, caret, _mentionSpans, Composer.SkillSigil) is null)
        {
            var lead = caret > 0 && !char.IsWhiteSpace(text[caret - 1]) ? " " : "";
            var trail = caret < text.Length && !char.IsWhiteSpace(text[caret]) ? " " : "";
            InputText = string.Concat(text.AsSpan(0, caret), lead + "/" + trail, text.AsSpan(caret));
            ComposerCaretIndex = caret + lead.Length + 1;
        }
        UpdateInlinePickers();
        FocusComposerRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    public void InsertSlashCommand(SlashCommandSuggestion? command)
    {
        if (command is null || !Composer.AllCommands.Any(c => ReferenceEquals(c, command))) return;
        var caret = Math.Clamp(_caretForPickers, 0, InputText.Length);
        if (SlashCommandText.FindQuery(InputText, caret, _mentionSpans, Composer.SkillSigil) is not { } query) return;
        var inserted = SlashCommandText.ApplyInsertion(InputText, caret, query, command.InsertToken, [command.Name]);
        _applyingHistory = true;
        InputText = inserted.Text;
        ComposerCaretIndex = inserted.Caret;
        _applyingHistory = false;
        RefreshMentions(inserted.Text);
        IsCommandPopupOpen = false;
        _dismissedSlashTriggerKey = null;
        _dismissedSlashTriggerText = null;
        FocusComposerRequested?.Invoke(this, EventArgs.Empty);
    }

    public void DismissInlinePickers()
    {
        if (IsCommandPopupOpen)
        {
            var caret = Math.Clamp(_caretForPickers, 0, InputText.Length);
            if (SlashCommandText.FindQuery(InputText, caret, _mentionSpans, Composer.SkillSigil) is { } query)
            {
                _dismissedSlashTriggerKey = query.TriggerKey;
                _dismissedSlashTriggerText = InputText;
            }
        }
        CloseInlinePickers();
    }

    internal void CloseInlinePickers()
    {
        if (!_disposed) _mentionCts?.Cancel();
        IsCommandPopupOpen = false;
        IsMentionPopupOpen = false;
    }

    private void UpdateInlinePickers()
    {
        var caret = Math.Clamp(_caretForPickers, 0, InputText.Length);
        var slash = Composer.AllCommands.Count > 0 ? SlashCommandText.FindQuery(InputText, caret, _mentionSpans, Composer.SkillSigil) : null;
        var mentionQuery = MentionText.FindQuery(InputText, caret, _mentionSpans);
        if (slash is { } slashQuery && (mentionQuery is not { } mention || slashQuery.Start >= mention.Start))
        {
            _mentionCts?.Cancel();
            IsMentionPopupOpen = false;
            if (_dismissedSlashTriggerKey != slashQuery.TriggerKey) FilterCommands(slashQuery.Query, slashQuery.IsLeading);
            else IsCommandPopupOpen = false;
            return;
        }
        if (slash is null && InputText != _dismissedSlashTriggerText) _dismissedSlashTriggerKey = null;
        IsCommandPopupOpen = false;
        UpdateMentionPopup();
    }

    private void FilterCommands(string query, bool isLeading)
    {
        if (IsCommandPopupOpen && _lastCommandFilterQuery == query && _lastCommandFilterIsLeading == isLeading) return;
        _lastCommandFilterQuery = query;
        _lastCommandFilterIsLeading = isLeading;
        var q = query.StartsWith("skill:", StringComparison.Ordinal) ? query[6..] : query;
        List<(int Rank, SlashCommandSuggestion Command)> scored = [with(capacity: 12)];
        foreach (var command in Composer.AllCommands)
        {
            if (!isLeading && !command.IsSkill) continue;
            var rank = q.Length == 0 ? 0
                : string.Equals(command.Name, q, StringComparison.OrdinalIgnoreCase) ? 0
                : command.Name.StartsWith(q, StringComparison.OrdinalIgnoreCase) ? 1
                : command.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ? 2
                : command.Description.Contains(q, StringComparison.OrdinalIgnoreCase) ? 3
                : -1;
            if (rank >= 0) scored.Add((rank, command));
        }
        FilteredCommands.Clear();
        foreach (var item in scored.OrderBy(static c => c.Rank).Take(12).Select(static c => c.Command))
        {
            item.IsSelected = FilteredCommands.Count == 0;
            FilteredCommands.Add(item);
        }
        IsCommandPopupOpen = FilteredCommands.Count > 0;
    }

    private void OnComposerCommandsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_disposed) return;
        OnPropertyChanged(nameof(SupportsSlashCommands));
        RefreshMentions(InputText);
        if (!IsCommandPopupOpen) return;
        _lastCommandFilterQuery = "\u0000";
        UpdateInlinePickers();
    }

    private void UpdateMentionPopup()
    {
        if (!SupportsMentions || _client is null)
        {
            IsMentionPopupOpen = false;
            return;
        }
        var caret = Math.Clamp(_caretForPickers, 0, InputText.Length);
        var query = MentionText.FindQuery(InputText, caret, _mentionSpans);
        if (query is null)
        {
            _mentionCts?.Cancel();
            IsMentionPopupOpen = false;
            return;
        }
        _mentionCts?.Cancel();
        var cts = _mentionCts = new CancellationTokenSource();
        var q = query.Value.Query;
        var client = _client;
        _ = FetchMentionsAsync(client, q, cts.Token);
    }

    private async Task FetchMentionsAsync(RemoteHostClient client, string query, CancellationToken ct)
    {
        try
        {
            var result = await client.ListMentionTargetsAsync(_item.Id, query, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return;
            Ui(() =>
            {
                if (ct.IsCancellationRequested || _disposed) return;
                MentionSuggestions.Clear();
                for (var i = 0; i < result.Targets.Count; i++)
                {
                    var t = result.Targets[i];
                    var display = string.IsNullOrWhiteSpace(t.Detail) ? t.Name : $"{t.Name} ({t.Detail})";
                    var item = new FileMentionSuggestion(t.Kind, t.TargetId, display, t.AgentId, t.Subtitle)
                    {
                        IsSelected = i == 0,
                    };
                    MentionSuggestions.Add(item);
                }
                IsMentionPopupOpen = MentionSuggestions.Count > 0;
            });
        }
        catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException)
        {
            Ui(() =>
            {
                if (!ct.IsCancellationRequested && !_disposed) IsMentionPopupOpen = false;
            });
        }
    }

    private void RefreshMentions(string text)
    {
        var knownSkills = Composer.AllCommands.Where(static c => c.IsSkill)
            .Select(static c => new MentionToken(MentionText.SkillKind, c.Name, c.InsertToken));
        var (synced, spans) = MentionText.SyncSkillTokens(text, _draftMentions, knownSkills, _caretForPickers, _mentionSpans);
        if (!_draftMentions.SequenceEqual(synced))
        {
            _draftMentions.Clear();
            foreach (var token in synced) _draftMentions.Add(token);
        }
        if (!_mentionSpans.SequenceEqual(spans)) SetProperty(ref _mentionSpans, spans, nameof(MentionSpans));
        var active = MentionText.DistinctInOrder(_mentionSpans);
        MentionTokens = active;
    }

    public bool NavigateHistoryUp()
    {
        if (_promptHistory.Count == 0 || InputText.Contains('\n')) return false;
        if (_historyCursor < 0)
        {
            _historyDraft = InputText;
            _historyCursor = _promptHistory.Count - 1;
        }
        else if (_historyCursor > 0)
        {
            _historyCursor--;
        }
        else
        {
            return false;
        }
        _applyingHistory = true;
        InputText = _promptHistory[_historyCursor];
        ComposerCaretIndex = InputText.Length;
        _applyingHistory = false;
        return true;
    }

    public bool NavigateHistoryDown()
    {
        if (_historyCursor < 0 || InputText.Contains('\n')) return false;
        _applyingHistory = true;
        if (_historyCursor < _promptHistory.Count - 1)
        {
            _historyCursor++;
            InputText = _promptHistory[_historyCursor];
        }
        else
        {
            _historyCursor = -1;
            InputText = _historyDraft;
        }
        ComposerCaretIndex = InputText.Length;
        _applyingHistory = false;
        return true;
    }

    // ---- File & modal previews ----

    public void OpenRemoteFile(string path) =>
        OpenRemoteFileCore(path, line: null, column: null, preferWebPreviewForHtml: false);

    public void OpenRemoteMarkdownLink(string path, int? line = null, int? column = null) =>
        OpenRemoteFileCore(path, line, column, preferWebPreviewForHtml: true);

    private void OpenRemoteFileCore(string path, int? line, int? column, bool preferWebPreviewForHtml)
    {
        if (_opener is null || string.IsNullOrWhiteSpace(path)) return;
        var resolved = AgentMarkdownLinks.ResolveRemoteTarget(path, WorkingDirectory);
        var remotePath = resolved?.Path ?? path.Trim();
        var targetLine = line ?? resolved?.Line;
        var targetCol = column ?? resolved?.Column;
        _ = _opener.OpenRemoteFileAsync(
            remotePath,
            targetLine,
            targetCol,
            hostId: _hostId.Length > 0 ? _hostId : null,
            targetProject: _project,
            preferWebPreviewForHtml: preferWebPreviewForHtml);
    }

    public void OpenPlanPreview(string title, string markdown)
    {
        var rewritten = _hostId.Length > 0
            ? Octopus.Core.Common.RemoteMarkdownImageUri.RewriteHostImageTargets(markdown, _hostId, WorkingDirectory)
            : markdown;
        PlanPreview.Open(title, rewritten);
    }

    private void OpenToolScript(ToolCallItemViewModel tool)
    {
        if (string.IsNullOrWhiteSpace(tool.CommandText)) return;
        ScriptPreview.Open(tool.DisplayTitle, tool.ScriptLanguage, tool.CommandText!);
    }

    private void ReusePrompt(string promptText)
    {
        if (string.IsNullOrWhiteSpace(promptText)) return;
        InputText = promptText;
        ComposerCaretIndex = InputText.Length;
        FocusComposerRequested?.Invoke(this, EventArgs.Empty);
    }

    // ---- Connection, attach, and live ACP delta streaming ----

    private async Task<RemoteHostClient?> EnsureClientAsync()
    {
        if (_runtime.ClientOf(_hostId) is { } live) return live;
        try
        {
            return _runtime.Hosts.Find(_hostId) is not null
                ? await _runtime.ConnectAsync(_hostId).ConfigureAwait(false)
                : await _runtime.ConnectCloudAsync(_hostId).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or RemoteException or Octopus.Remote.Security.HandshakeException or ObjectDisposedException)
        {
            return null;
        }
    }

    private async Task AttachOrConnectAsync(bool forceReset = false, bool reconnect = false)
    {
        if (_disposed) return;
        Ui(() =>
        {
            if (_disposed) return;
            if (_attaching)
            {
                _attachAgain = true;
                return;
            }
            _attaching = true;
            if (forceReset || !_hasSnapshot)
            {
                ResetTimelineSync();
                State = AgentGuiState.Connecting;
                StatusDetail = null;
                ErrorBanner = null;
            }
        });

        try
        {
            var client = await EnsureClientAsync().ConfigureAwait(false);
            if (_disposed) return;
            if (client is null)
            {
                Ui(() =>
                {
                    if (_disposed) return;
                    State = AgentGuiState.Error;
                    ErrorBanner = _runtime.ErrorOf(_hostId) ?? AppLangResources.Get(AppLangResourceKind.AgentGuiStatusDisconnected);
                });
                return;
            }
            if (!client.SupportsAcpGui)
            {
                Ui(() =>
                {
                    if (_disposed) return;
                    State = AgentGuiState.Error;
                    ErrorBanner = "The remote host does not support GUI conversations. Update Octopus on the remote host.";
                });
                return;
            }

            await UiAsync(() => AttachListener(client)).ConfigureAwait(false);

            using var cts = new CancellationTokenSource(CallTimeout);
            var tunnelProvider = _tunnelProviderFactory?.Invoke(client);
            var snapshot = await client.AttachConversationAsync(_item.Id, tunnelProvider, reconnect, cts.Token).ConfigureAwait(false);
            if (_disposed) return;

            var needReattach = false;
            await UiAsync(() =>
            {
                if (_disposed || !ReferenceEquals(_client, client)) return;
                needReattach = !ApplySnapshot(snapshot);
            }).ConfigureAwait(false);

            if (needReattach)
            {
                _attachAgain = true;
            }
        }
        catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException)
        {
            Ui(() =>
            {
                if (_disposed) return;
                State = AgentGuiState.Error;
                ErrorBanner = e is OperationCanceledException
                    ? "The remote conversation did not answer in time."
                    : e.Message;
            });
        }
        finally
        {
            Ui(() =>
            {
                _attaching = false;
                if (_attachAgain && !_disposed)
                {
                    _attachAgain = false;
                    _ = AttachOrConnectAsync(forceReset: true);
                }
            });
        }
    }

    private void AttachListener(RemoteHostClient client)
    {
        if (ReferenceEquals(_client, client)) return;
        DetachListener();
        _client = client;
        Action<AcpUpdateMessage> listener = update =>
        {
            if (_disposed || !string.Equals(update.ItemId, _item.Id, StringComparison.Ordinal)) return;
            _pendingUpdates.Enqueue((client, update));
            if (Interlocked.Exchange(ref _drainScheduled, 1) == 0)
            {
                Dispatcher.UIThread.Post(DrainPendingUpdates, DispatcherPriority.Background);
            }
        };
        _acpListener = listener;
        client.AcpUpdated += listener;
        client.TeamAuthChanged += OnClientTeamAuthChanged;
        IsTeamReadOnlyViewer = client.IsTeamReadOnlyViewer || _runtime.IsTeamReadOnlyViewer(_hostId);
        Composer.SetRemoteUploadSupported(SupportsUpload);
        OnPropertyChanged(nameof(SupportsUpload));
        OnPropertyChanged(nameof(SupportsMentions));
    }

    private void DetachListener()
    {
        if (_client is not null && _acpListener is not null)
        {
            _client.AcpUpdated -= _acpListener;
        }
        _client?.TeamAuthChanged -= OnClientTeamAuthChanged;
        _acpListener = null;
        _client = null;
        while (_pendingUpdates.TryDequeue(out _)) { }
        Volatile.Write(ref _drainScheduled, 0);
        Composer.SetRemoteUploadSupported(false);
        OnPropertyChanged(nameof(SupportsUpload));
        OnPropertyChanged(nameof(SupportsMentions));
    }

    private void DrainPendingUpdates()
    {
        if (_disposed)
        {
            while (_pendingUpdates.TryDequeue(out _)) { }
            Volatile.Write(ref _drainScheduled, 0);
            return;
        }
        const int maxPerTick = 16;
        var processed = 0;
        var gapDetected = false;
        while (processed < maxPerTick && _pendingUpdates.TryDequeue(out var pending))
        {
            if (!ReferenceEquals(pending.Client, _client)) continue;
            if (!ApplyUpdate(pending.Update))
            {
                gapDetected = true;
                break;
            }
            processed++;
        }
        Volatile.Write(ref _drainScheduled, 0);
        if (gapDetected)
        {
            _ = AttachOrConnectAsync(forceReset: true);
            return;
        }
        if (!_pendingUpdates.IsEmpty && Interlocked.Exchange(ref _drainScheduled, 1) == 0)
        {
            Dispatcher.UIThread.Post(DrainPendingUpdates, DispatcherPriority.Background);
        }
    }

    private void OnHostStateChanged(string hostId)
    {
        if (!string.Equals(hostId, _hostId, StringComparison.Ordinal) || _disposed) return;
        Ui(() =>
        {
            if (_disposed) return;
            var live = _runtime.ClientOf(_hostId);
            IsTeamReadOnlyViewer = live?.IsTeamReadOnlyViewer == true || _runtime.IsTeamReadOnlyViewer(_hostId);
            if (!_started) return;
            if (live is null)
            {
                HandleHostDisconnected();
            }
            else if (!ReferenceEquals(live, _client))
            {
                if (_client is not null)
                {
                    CaptureActiveTurnBeforeDisconnect();
                }
                _ = AttachOrConnectAsync(forceReset: true);
            }
        });
    }

    internal void HandleHostDisconnected()
    {
        CaptureActiveTurnBeforeDisconnect();
        DetachListener();
        ResetTimelineSync();
        State = AgentGuiState.Connecting;
        StatusDetail = null;
    }

    // ---- Snapshot & update projection into AgentTimelineView models (UI thread; internal for tests) ----

    internal bool ApplySnapshot(AcpSnapshotMessage snapshot)
    {
        _sequence = snapshot.Sequence;
        _hasSnapshot = true;

        State = MapState(snapshot.State);
        StatusDetail = NullIfEmpty(snapshot.StatusDetail);
        ErrorBanner = NullIfEmpty(snapshot.ErrorText);
        if (!string.IsNullOrWhiteSpace(snapshot.AgentId))
        {
            AgentId = snapshot.AgentId;
        }
        if (!string.IsNullOrWhiteSpace(snapshot.AgentName))
        {
            AgentName = snapshot.AgentName;
            OnPropertyChanged(nameof(ComposerPlaceholder));
            OnPropertyChanged(nameof(EmptyTitle));
            OnPropertyChanged(nameof(AgentSwitcherTooltip));
        }
        ApplySwitchableAgents(snapshot.SwitchableAgents);
        PendingHandoffBannerText = snapshot.PendingHandoffBanner ?? "";
        HasEarlier = snapshot.HasEarlier;
        QueuedCount = snapshot.QueuedCount;
        ApplyQueuedPrompts(snapshot.QueuedPrompts);
        ApplyComposer(snapshot.Composer);

        List<string> nextOrder = [with(capacity: snapshot.Entries.Count)];
        List<AgentTimelineItem> nextItems = [with(capacity: snapshot.Entries.Count)];
        var nextMap = new Dictionary<string, AgentTimelineItem>(snapshot.Entries.Count, StringComparer.Ordinal);
        foreach (var entry in snapshot.Entries)
        {
            if (string.IsNullOrEmpty(entry.Id) || nextMap.ContainsKey(entry.Id)) continue;
            var vm = UpsertEntry(_entriesById.GetValueOrDefault(entry.Id), entry);
            nextOrder.Add(entry.Id);
            nextItems.Add(vm);
            nextMap[entry.Id] = vm;
        }
        foreach (var (oldId, oldItem) in _entriesById)
        {
            if (!nextMap.ContainsKey(oldId) && oldItem is IDisposable d) d.Dispose();
        }
        _entriesById.Clear();
        foreach (var (id, vm) in nextMap) _entriesById[id] = vm;
        _entryOrder.Clear();
        _entryOrder.AddRange(nextOrder);
        ReconcileTimeline(nextItems);
        SyncMultiAgentAttribution();
        ApplyInterruptionNoticeIfNeeded(snapshot.Sequence, snapshot.ErrorText);

        if (snapshot.Tasks is { } tasks)
        {
            _hasExplicitTasks = true;
            ApplyTasks(tasks);
        }
        else
        {
            _hasExplicitTasks = false;
            SyncFallbackTasks();
        }

        OnPropertyChanged(nameof(IsEmptyTimeline));
        OnPropertyChanged(nameof(ShowJumpToBottom));
        if (IsPinnedToBottom) ScrollToBottomRequested?.Invoke(this, false);

        var early = _earlyUpdates.Where(u => u.Sequence > _sequence).OrderBy(u => u.Sequence).ToList();
        _earlyUpdates.Clear();
        foreach (var update in early)
        {
            if (!ApplyUpdate(update)) return false;
        }
        return true;
    }

    internal bool ApplyUpdate(AcpUpdateMessage update)
    {
        if (!_hasSnapshot)
        {
            _earlyUpdates.Add(update);
            return true;
        }
        if (update.Sequence <= _sequence) return true;
        if (update.Sequence > _sequence + 1)
        {
            ResetTimelineSync();
            return false;
        }
        _sequence = update.Sequence;

        foreach (var id in update.Removed)
        {
            var idx = _entryOrder.IndexOf(id);
            if (idx >= 0)
            {
                _entryOrder.RemoveAt(idx);
                if (idx < Timeline.Count)
                {
                    if (Timeline[idx] is IDisposable d) d.Dispose();
                    Timeline.RemoveAt(idx);
                }
            }
            _entriesById.Remove(id);
        }

        foreach (var message in update.Upserts)
        {
            if (string.IsNullOrEmpty(message.Id)) continue;
            var idx = _entryOrder.IndexOf(message.Id);
            if (idx >= 0)
            {
                var updated = UpsertEntry(_entriesById.GetValueOrDefault(message.Id), message);
                _entriesById[message.Id] = updated;
                if (idx < Timeline.Count && !ReferenceEquals(Timeline[idx], updated))
                {
                    if (Timeline[idx] is IDisposable d) d.Dispose();
                    Timeline[idx] = updated;
                }
            }
            else
            {
                var created = UpsertEntry(null, message);
                _entriesById[message.Id] = created;
                var after = message.AfterId is { } afterId ? _entryOrder.IndexOf(afterId) : -1;
                if (after >= 0 && after + 1 <= _entryOrder.Count)
                {
                    _entryOrder.Insert(after + 1, message.Id);
                    Timeline.Insert(after + 1, created);
                }
                else
                {
                    _entryOrder.Add(message.Id);
                    Timeline.Add(created);
                }
            }
        }

        if (update.BlockDeltas is { Count: > 0 } deltas)
        {
            for (var i = 0; i < deltas.Count; i++)
            {
                var delta = deltas[i];
                if (string.IsNullOrEmpty(delta.EntryId)) continue;
                if (!_entriesById.TryGetValue(delta.EntryId, out var existing) || existing is not AssistantTurnItem turn)
                {
                    // Delta references an entry this mirror does not have yet -> re-attach for a fresh snapshot.
                    ResetTimelineSync();
                    return false;
                }
                turn.ApplyRemoteBlockDelta(delta);
            }
        }

        if (update.State is { } stateStr)
        {
            var previousState = State;
            var next = MapState(stateStr);
            if (update.StatusDetail is null) StatusDetail = null;
            if (update.ErrorText is null
                && next != AgentGuiState.Error
                && !(_hasLocalInterruptionNotice && previousState == AgentGuiState.Ready && next == AgentGuiState.Ready))
            {
                ErrorBanner = null;
                _hasLocalInterruptionNotice = false;
            }
            State = next;
            if (next is AgentGuiState.Working or AgentGuiState.Waiting)
            {
                _activeTurnBeforeDisconnect = null;
                _hasLocalInterruptionNotice = false;
                DismissCurrentFailedCollabNotice();
            }
            else if (next == AgentGuiState.Ready)
            {
                ApplyInterruptionNoticeIfNeeded(update.Sequence, update.ErrorText);
            }
            else if (next == AgentGuiState.Error)
            {
                _activeTurnBeforeDisconnect = null;
                _hasLocalInterruptionNotice = false;
            }
        }
        if (update.StatusDetail is not null) StatusDetail = NullIfEmpty(update.StatusDetail);
        if (update.ErrorText is not null)
        {
            _hasLocalInterruptionNotice = false;
            ErrorBanner = NullIfEmpty(update.ErrorText);
        }
        if (!string.IsNullOrWhiteSpace(update.AgentId))
        {
            AgentId = update.AgentId;
        }
        if (!string.IsNullOrWhiteSpace(update.AgentName))
        {
            AgentName = update.AgentName;
            OnPropertyChanged(nameof(ComposerPlaceholder));
            OnPropertyChanged(nameof(EmptyTitle));
        }
        if (update.SwitchableAgents is { } swAgents)
        {
            ApplySwitchableAgents(swAgents);
        }
        if (update.PendingHandoffBanner is not null)
        {
            PendingHandoffBannerText = update.PendingHandoffBanner;
        }
        if (update.Upserts.Count > 0 || update.Removed.Count > 0)
        {
            SyncMultiAgentAttribution();
        }
        OnPropertyChanged(nameof(CanSelectSwitchTarget));
        if (update.QueuedCount is { } queued) QueuedCount = queued;
        if (update.QueuedPrompts is { } queuedPrompts) ApplyQueuedPrompts(queuedPrompts);
        if (update.Composer is { } composer) ApplyComposer(composer);

        if (update.Tasks is { } tasks)
        {
            _hasExplicitTasks = true;
            ApplyTasks(tasks);
        }
        else if (!_hasExplicitTasks && (update.Upserts.Count > 0 || update.Removed.Count > 0))
        {
            SyncFallbackTasks();
        }

        OnPropertyChanged(nameof(IsEmptyTimeline));
        OnPropertyChanged(nameof(ShowJumpToBottom));
        if (IsPinnedToBottom && (update.Upserts.Count > 0 || (update.BlockDeltas?.Count ?? 0) > 0 || update.Removed.Count > 0))
        {
            ScrollToBottomRequested?.Invoke(this, false);
        }
        return true;
    }

    private void ResetTimelineSync()
    {
        _hasSnapshot = false;
        _hasExplicitTasks = false;
        _earlyUpdates.Clear();
    }

    private void CaptureActiveTurnBeforeDisconnect()
    {
        if (_activeTurnBeforeDisconnect is not null) return;
        if (State is not (AgentGuiState.Working or AgentGuiState.Waiting)) return;
        var (assistantId, assistant) = FindLastAssistantAfterLastUser();
        _activeTurnBeforeDisconnect = new ActiveTurnBeforeDisconnect(
            _sequence,
            assistantId,
            assistant?.MarkdownText.Length ?? 0);
    }

    private void ApplyInterruptionNoticeIfNeeded(long sequence, string? hostErrorText)
    {
        if (!string.IsNullOrWhiteSpace(hostErrorText) || State == AgentGuiState.Error)
        {
            _activeTurnBeforeDisconnect = null;
            _hasLocalInterruptionNotice = false;
            return;
        }
        if (State == AgentGuiState.Connecting)
        {
            // Keep tracking until the reconnected host finishes reloading its session state.
            return;
        }
        if (State is AgentGuiState.Working or AgentGuiState.Waiting)
        {
            _activeTurnBeforeDisconnect = null;
            _hasLocalInterruptionNotice = false;
            DismissCurrentFailedCollabNotice();
            return;
        }
        if (State != AgentGuiState.Ready)
        {
            return;
        }

        if (_activeTurnBeforeDisconnect is { } interrupted)
        {
            _activeTurnBeforeDisconnect = null;
            if (WasTurnInterruptedAcrossDisconnect(interrupted, sequence))
            {
                _hasLocalInterruptionNotice = true;
                ErrorBanner = FormatHostInterruptedNotice();
                return;
            }
        }

        if (TryGetInterruptedCollabNotice() is { } collabNotice)
        {
            _hasLocalInterruptionNotice = true;
            ErrorBanner = collabNotice;
        }
    }

    private (string? Id, AssistantTurnItem? Turn) FindLastAssistantAfterLastUser()
    {
        for (var i = _entryOrder.Count - 1; i >= 0; i--)
        {
            var id = _entryOrder[i];
            if (!_entriesById.TryGetValue(id, out var item)) continue;
            if (item is AssistantTurnItem assistant) return (id, assistant);
            if (item is UserTurnItem) return (null, null);
        }
        return (null, null);
    }

    private static bool IsCleanOrIntentionalStopKind(string? stopKind) =>
        stopKind is AcpStopKinds.EndTurn
            or AcpStopKinds.MaxTokens
            or AcpStopKinds.MaxTurnRequests
            or AcpStopKinds.Refusal
            or AcpStopKinds.ManualStop
            or AcpStopKinds.Cancelled;

    private bool WasTurnInterruptedAcrossDisconnect(ActiveTurnBeforeDisconnect before, long currentSequence)
    {
        var (assistantId, assistant) = FindLastAssistantAfterLastUser();
        if (assistant is null)
        {
            return true;
        }
        if (IsCleanOrIntentionalStopKind(assistant.StopKind))
        {
            return false;
        }
        if (assistant.StopKind is AcpStopKinds.Error or AcpStopKinds.TransportLost)
        {
            return true;
        }
        // Unclassified StopKind (e.g. session reloaded after a host restart, or an older host without stopKind):
        // if no reply text exists, or the sequence counter reset (host restarted), or no new text arrived,
        // surface the interruption instead of silently showing Ready.
        if (string.IsNullOrWhiteSpace(assistant.MarkdownText))
        {
            return true;
        }
        if (currentSequence <= before.Sequence)
        {
            return true;
        }
        if (string.Equals(assistantId, before.LastAssistantId, StringComparison.Ordinal)
            && assistant.MarkdownText.Length <= before.LastAssistantMarkdownLength)
        {
            return true;
        }
        return false;
    }

    private CollabTaskRecord? FindLatestInboundFailedTask()
    {
        if (_collab is null) return null;
        foreach (var task in _collab.GetTasksForItem(_item.Id))
        {
            if (!string.Equals(task.TargetItemId, _item.Id, StringComparison.Ordinal)) continue;
            return task.Status == CollabTaskStatus.Failed
                && task.ExitReason is CollabExitReasons.ConnectFailed or CollabExitReasons.ProcessExited
                ? task
                : null;
        }
        return null;
    }

    private void DismissCurrentFailedCollabNotice()
    {
        if (FindLatestInboundFailedTask() is { } task)
        {
            _dismissedCollabTaskId = task.TaskId;
        }
    }

    private string? TryGetInterruptedCollabNotice()
    {
        var failed = FindLatestInboundFailedTask();
        if (failed is null || string.Equals(failed.TaskId, _dismissedCollabTaskId, StringComparison.Ordinal))
        {
            return null;
        }
        var (_, assistant) = FindLastAssistantAfterLastUser();
        if (assistant is not null && IsCleanOrIntentionalStopKind(assistant.StopKind))
        {
            return null;
        }
        if (string.Equals(failed.ExitReason, CollabExitReasons.ConnectFailed, StringComparison.Ordinal))
        {
            return FormatHostInterruptedNotice();
        }
        return NullIfEmpty(failed.ResultSummary) ?? FormatHostInterruptedNotice();
    }

    private string FormatHostInterruptedNotice() => AppLangResources.Format(
        AppLangResourceKind.RemoteHostInterruptedNotice,
        HostName);

    private AgentTimelineItem UpsertEntry(AgentTimelineItem? existing, AcpEntryMessage message)
    {
        switch (message.Kind)
        {
            case AcpEntryKinds.User:
            {
                var user = existing as UserTurnItem ?? new UserTurnItem(message.Text ?? "", null, ReusePrompt);
                user.SyncFromRemote(message.Text ?? "", message.Attachments);
                return user;
            }
            case AcpEntryKinds.Permission:
            {
                var card = message.Permission ?? new AcpPermissionMessage();
                if (existing is PermissionCardItem perm
                    && string.Equals(perm.Title, card.Title, StringComparison.Ordinal)
                    && perm.Actions.Count == card.Options.Count)
                {
                    perm.SyncFromRemote(card);
                    return perm;
                }
                var entryId = message.Id;
                var req = new AcpPermissionRequest
                {
                    ToolCall = new AcpToolCallUpdate { Title = card.Title },
                    ActionDetail = card.Detail,
                    WarningMessage = card.Warning,
                    Options =
                    [
                        .. card.Options.Select(o => new AcpPermissionOption
                        {
                            OptionId = o.Id,
                            Name = o.Label,
                            Kind = o.Detail ?? "",
                        }),
                    ],
                };
                var created = new PermissionCardItem(req, optionId =>
                {
                    if (optionId is not null) _ = RespondPermissionAsync(entryId, optionId);
                });
                created.SyncFromRemote(card);
                return created;
            }
            case AcpEntryKinds.Question:
            {
                var q = message.Question ?? new AcpQuestionMessage();
                if (existing is QuestionCardItem existingQuestion
                    && string.Equals(existingQuestion.Title, q.Title, StringComparison.Ordinal)
                    && existingQuestion.Fields.Count == q.Fields.Count)
                {
                    existingQuestion.SyncFromRemote(q);
                    return existingQuestion;
                }
                var entryId = message.Id;
                var req = new AcpQuestionRequest
                {
                    Title = q.Title,
                    Questions =
                    [
                        .. q.Fields.Select(f => new AcpQuestionItem
                        {
                            Id = f.Id,
                            Prompt = f.Prompt,
                            MultiSelect = f.MultiSelect,
                            AllowFreeText = f.AllowFreeText,
                            Options =
                            [
                                .. f.Choices.Select(c => new AcpQuestionOption
                                {
                                    Id = c.Id,
                                    Label = c.Label,
                                    Description = c.Detail,
                                }),
                            ],
                        }),
                    ],
                };
                QuestionCardItem? created = null;
                created = new QuestionCardItem(req, resp =>
                {
                    if (resp.Action == AcpElicitationAction.Accept && created is not null)
                    {
                        _ = RespondQuestionAsync(entryId, created);
                    }
                });
                created.SyncFromRemote(q);
                return created;
            }
            case AcpEntryKinds.AgentSwitch:
            {
                var sw = message.AgentSwitch ?? new AcpAgentSwitchMessage();
                var parsedStatus = Enum.TryParse<AgentSwitchDividerStatus>(sw.Status, ignoreCase: true, out var st)
                    ? st
                    : AgentSwitchDividerStatus.Pending;
                if (existing is AgentSwitchDividerItem existingDivider
                    && string.Equals(existingDivider.FromAgentId, sw.FromAgentId, StringComparison.Ordinal)
                    && string.Equals(existingDivider.ToAgentId, sw.ToAgentId, StringComparison.Ordinal))
                {
                    existingDivider.UpdateHandoffMetadata(sw.TurnCount, sw.ChangedFileCount, sw.IsDelta, existingDivider.HandoffPreview, existingDivider.NotePath);
                    existingDivider.Status = parsedStatus;
                    existingDivider.ErrorMessage = sw.ErrorMessage;
                    return existingDivider;
                }
                return new AgentSwitchDividerItem(
                    fromAgentId: sw.FromAgentId,
                    fromAgentName: sw.FromAgentName,
                    toAgentId: sw.ToAgentId,
                    toAgentName: sw.ToAgentName,
                    status: parsedStatus,
                    turnCount: sw.TurnCount,
                    changedFileCount: sw.ChangedFileCount,
                    dropHandoff: d => { _ = SendSwitchAgentActionAsync(AcpSwitchAgentActions.DiscardHandoff); },
                    rollback: d => { _ = SendSwitchAgentActionAsync(AcpSwitchAgentActions.Revert); },
                    isDelta: sw.IsDelta)
                {
                    ErrorMessage = sw.ErrorMessage,
                };
            }
            default:
            {
                var turnAgentId = !string.IsNullOrWhiteSpace(message.AgentId) ? message.AgentId! : AgentId;
                var turnAgentName = !string.IsNullOrWhiteSpace(message.AgentName) ? message.AgentName! : AgentName;
                var turn = existing as AssistantTurnItem ?? new AssistantTurnItem(
                    turnAgentId,
                    turnAgentName,
                    openFile: OpenRemoteFile,
                    openDiff: null,
                    openScript: OpenToolScript,
                    isReplay: !message.IsStreaming,
                    workingDirectory: WorkingDirectory,
                    openPlanPreview: OpenPlanPreview,
                    remoteHostId: _hostId)
                {
                    ShowAgentBadge = _hasRemoteSwitchedAgents,
                };
                RewriteRemoteMarkdownImages(message);
                turn.SyncFromRemote(message);
                return turn;
            }
        }
    }

    private void ApplySwitchableAgents(IReadOnlyList<AcpSwitchableAgentMessage>? agents)
    {
        _engineSnapshot.Update(agents);
        OnPropertyChanged(nameof(CurrentBackendRef));
        OnPropertyChanged(nameof(CurrentBackendLabel));
        SwitchableAgents.Clear();
        if (agents is { Count: > 0 })
        {
            foreach (var agent in agents)
            {
                SwitchableAgents.Add(new AgentSwitchChoiceViewModel(
                    agent.Id,
                    agent.Name,
                    agent.Subtitle,
                    agent.IsCurrent,
                    agent.WasInSession,
                    SwitchRemoteAgentAsync));
            }
        }
        OnPropertyChanged(nameof(CanSwitchAgent));
        OnPropertyChanged(nameof(ShowEngineCapsule));
        OnPropertyChanged(nameof(ShowStandaloneModeSelector));
        OnPropertyChanged(nameof(ShowStandalonePermissionSelector));
        OnPropertyChanged(nameof(ShowStandaloneFastToggle));
        OnPropertyChanged(nameof(ShowStandaloneThinkingToggle));
        OnPropertyChanged(nameof(ShowStandaloneCustomOptions));
        OnPropertyChanged(nameof(ShowAgentCapsuleDivider));
        OnPropertyChanged(nameof(ShowAgentNameInCapsule));
        OnPropertyChanged(nameof(IsEngineCapsuleOpen));
    }

    private void SyncMultiAgentAttribution()
    {
        var hasDivider = Timeline.Any(static i => i is AgentSwitchDividerItem);
        if (!hasDivider)
        {
            string? firstAgent = null;
            foreach (var item in Timeline)
            {
                if (item is not AssistantTurnItem turn || string.IsNullOrWhiteSpace(turn.AgentId)) continue;
                if (firstAgent is null)
                {
                    firstAgent = turn.AgentId;
                }
                else if (!string.Equals(firstAgent, turn.AgentId, StringComparison.OrdinalIgnoreCase))
                {
                    hasDivider = true;
                    break;
                }
            }
        }
        if (!hasDivider) return;
        _hasRemoteSwitchedAgents = true;
        foreach (var item in Timeline)
        {
            if (item is AssistantTurnItem turn && !turn.ShowAgentBadge)
            {
                turn.ShowAgentBadge = true;
            }
        }
    }

    private async Task SwitchRemoteAgentAsync(string targetAgentId)
    {
        IsAgentPickerOpen = false;
        if (string.IsNullOrWhiteSpace(targetAgentId)
            || string.Equals(targetAgentId, AgentId, StringComparison.OrdinalIgnoreCase)
            || IsTurnActive
            || IsSwitchingAgent)
        {
            return;
        }
        await SendSwitchAgentActionAsync(AcpSwitchAgentActions.Switch, targetAgentId, SwitchCarryContext);
    }

    [RelayCommand]
    private Task DiscardPendingHandoffAsync() => SendSwitchAgentActionAsync(AcpSwitchAgentActions.DiscardHandoff);

    [RelayCommand]
    private Task RevertPendingSwitchAsync() => SendSwitchAgentActionAsync(AcpSwitchAgentActions.Revert);

    private async Task SendSwitchAgentActionAsync(string action, string? targetAgentId = null, bool carryContext = true, SessionEngineTarget? target = null)
    {
        if (_client is null || _disposed) return;
        IsSwitchingAgent = true;
        try
        {
            using var cts = new CancellationTokenSource(CallTimeout);
            await _client.SwitchConversationAgentAsync(
                _item.Id,
                targetAgentId,
                carryContext,
                action,
                cts.Token,
                target?.ApplyBackend ?? false,
                target?.BackendRef,
                target?.ModelId,
                target?.EffortId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ErrorBanner = ex.Message;
        }
        finally
        {
            IsSwitchingAgent = false;
        }
    }

    private void RewriteRemoteMarkdownImages(AcpEntryMessage message)
    {
        if (_hostId.Length == 0) return;
        MarkdownImageCacheService.TryCurrent?.RegisterRemoteHost(_hostId);
        if (!string.IsNullOrEmpty(message.Text))
        {
            message.Text = Octopus.Core.Common.RemoteMarkdownImageUri.RewriteHostImageTargets(message.Text, _hostId, WorkingDirectory);
        }
        if (message.Blocks is { Count: > 0 } blocks)
        {
            foreach (var block in blocks)
            {
                if (block.Kind == AcpBlockKinds.Markdown && !string.IsNullOrEmpty(block.Text))
                {
                    block.Text = Octopus.Core.Common.RemoteMarkdownImageUri.RewriteHostImageTargets(block.Text, _hostId, WorkingDirectory);
                }
            }
        }
    }

    private async Task RespondPermissionAsync(string entryId, string optionId)
    {
        var client = await EnsureClientAsync().ConfigureAwait(false);
        if (client is null) return;
        try
        {
            await client.RespondAsync(new AcpRespondMessage
            {
                ItemId = _item.Id,
                EntryId = entryId,
                OptionId = optionId,
            }).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or RemoteException or ObjectDisposedException)
        {
            Ui(() => ErrorBanner = e.Message);
        }
    }

    private async Task RespondQuestionAsync(string entryId, QuestionCardItem card)
    {
        var client = await EnsureClientAsync().ConfigureAwait(false);
        if (client is null) return;
        var answers = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        Dictionary<string, string> freeText = [with(StringComparer.Ordinal)];
        foreach (var field in card.Fields)
        {
            var selected = field.Choices.Where(c => c.IsSelected).Select(c => c.Id).ToList();
            if (selected.Count > 0) answers[field.Id] = selected;
            if (field.AllowFreeText && !string.IsNullOrWhiteSpace(field.FreeText)) freeText[field.Id] = field.FreeText.Trim();
        }
        try
        {
            await client.RespondAsync(new AcpRespondMessage
            {
                ItemId = _item.Id,
                EntryId = entryId,
                Answers = answers,
                FreeText = freeText.Count > 0 ? freeText : null,
            }).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or RemoteException or ObjectDisposedException)
        {
            Ui(() => ErrorBanner = e.Message);
        }
    }

    private void ApplyComposer(AcpComposerMessage message)
    {
        Composer.UpdateFromRemote(message, supportsUpload: SupportsUpload, promoteLegacyPermissions: true);
        UpdateInlinePickers();
    }

    private async Task SendSetOptionAsync(string kind, string value, string? configId = null)
    {
        var client = await EnsureClientAsync().ConfigureAwait(false);
        if (client is null) return;
        try
        {
            await client.SetConversationOptionAsync(_item.Id, kind, value, configId).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or RemoteException or ObjectDisposedException)
        {
            Ui(() => ErrorBanner = e.Message);
        }
    }

    private void ApplyQueuedPrompts(IReadOnlyList<AcpQueuedPromptMessage>? incoming)
    {
        if (incoming is null || incoming.Count == 0)
        {
            if (QueuedPrompts.Count > 0)
            {
                QueuedPrompts.Clear();
                _queuedRemoteIds.Clear();
                NotifyQueuedPromptsChanged();
            }
            return;
        }

        _queuedRemoteIds.Clear();
        List<QueuedPrompt> next = [with(capacity: incoming.Count)];
        for (var i = 0; i < incoming.Count; i++)
        {
            var msg = incoming[i];
            var attachments = msg.Attachments is { Count: > 0 }
                ? msg.Attachments.Select(name => new AcpPromptAttachment
                {
                    Kind = Path.GetExtension(name).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp" ? "image" : "file",
                    Path = name,
                    DisplayName = name,
                }).ToList()
                : [];
            var qp = new QueuedPrompt(
                msg.Text,
                attachments,
                onSendNow: q => ManageRemoteQueueForItemAsync(AcpQueueActions.SendNow, q),
                onEdit: EditRemoteQueuedPrompt,
                onMoveUp: q => _ = ManageRemoteQueueForItemAsync(AcpQueueActions.MoveUp, q),
                onMoveDown: q => _ = ManageRemoteQueueForItemAsync(AcpQueueActions.MoveDown, q),
                onRemove: q => _ = ManageRemoteQueueForItemAsync(AcpQueueActions.Remove, q))
            {
                Position = i + 1,
                CanMoveUp = i > 0,
                CanMoveDown = i < incoming.Count - 1,
            };
            _queuedRemoteIds[qp] = msg.Id;
            next.Add(qp);
        }
        ReconcileObservable(QueuedPrompts, next);
        NotifyQueuedPromptsChanged();
    }

    private void EditRemoteQueuedPrompt(QueuedPrompt prompt)
    {
        if (!string.IsNullOrWhiteSpace(prompt.Text))
        {
            InputText = string.IsNullOrWhiteSpace(InputText) ? prompt.Text : $"{InputText}\n{prompt.Text}";
            ComposerCaretIndex = InputText.Length;
            FocusComposerRequested?.Invoke(this, EventArgs.Empty);
        }
        _ = ManageRemoteQueueForItemAsync(AcpQueueActions.Remove, prompt);
    }

    private Task ManageRemoteQueueForItemAsync(string action, QueuedPrompt prompt) =>
        _queuedRemoteIds.TryGetValue(prompt, out var id) && !string.IsNullOrEmpty(id)
            ? ManageRemoteQueueAsync(action, id)
            : Task.CompletedTask;

    private async Task ManageRemoteQueueAsync(string action, string? promptId)
    {
        var client = await EnsureClientAsync().ConfigureAwait(false);
        if (client is null) return;
        try
        {
            await client.ManageQueueAsync(_item.Id, action, promptId).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or RemoteException or ObjectDisposedException)
        {
            Ui(() => ErrorBanner = e.Message);
        }
    }

    private void NotifyQueuedPromptsChanged()
    {
        OnPropertyChanged(nameof(HasQueuedPrompts));
        OnPropertyChanged(nameof(HasQueued));
        OnPropertyChanged(nameof(QueuedBadgeText));
        OnPropertyChanged(nameof(ShowCollapsedQueuePreview));
        OnPropertyChanged(nameof(FirstQueuedPreview));
    }

    private void ApplyTasks(IReadOnlyList<AcpWorkflowTaskMessage> incoming)
    {
        if (incoming.Count == 0)
        {
            if (WorkflowTasks.Count > 0) WorkflowTasks.Clear();
            NotifyTasksChanged();
            return;
        }
        var known = WorkflowTasks.GroupBy(t => t.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        List<WorkflowTaskViewModel> next = [with(capacity: incoming.Count)];
        HashSet<string> seen = [with(StringComparer.Ordinal)];
        for (var i = 0; i < incoming.Count; i++)
        {
            var msg = incoming[i];
            if (string.IsNullOrWhiteSpace(msg.Title) && string.IsNullOrWhiteSpace(msg.ActiveForm)) continue;
            var id = string.IsNullOrWhiteSpace(msg.Id) ? (i + 1).ToString() : msg.Id;
            if (!seen.Add(id)) continue;
            var task = known.GetValueOrDefault(id) ?? new WorkflowTaskViewModel(id, msg.Title);
            task.Apply(new AcpPlanEntry
            {
                Content = msg.Title,
                Status = string.IsNullOrWhiteSpace(msg.Status) ? "pending" : msg.Status,
                ActiveForm = msg.ActiveForm,
                Owner = msg.Owner,
                BlockedBy = msg.BlockedBy ?? [],
            });
            next.Add(task);
        }
        ReconcileObservable(WorkflowTasks, next);
        NotifyTasksChanged();
    }

    private void SyncFallbackTasks()
    {
        AssistantTurnItem? latest = null;
        for (var i = Timeline.Count - 1; i >= 0; i--)
        {
            if (Timeline[i] is AssistantTurnItem { HasPlan: true } turn)
            {
                latest = turn;
                break;
            }
        }
        if (latest is null)
        {
            if (WorkflowTasks.Count > 0) WorkflowTasks.Clear();
            NotifyTasksChanged();
            return;
        }
        var list = latest.PlanEntries.Select((p, idx) => new AcpWorkflowTaskMessage
        {
            Id = (idx + 1).ToString(),
            Title = p.Content,
            Status = p.Status,
        }).ToList();
        ApplyTasks(list);
    }

    private void NotifyTasksChanged()
    {
        OnPropertyChanged(nameof(HasWorkflowTasks));
        OnPropertyChanged(nameof(HasRunningWorkflowTasks));
        OnPropertyChanged(nameof(HasFailedWorkflowTasks));
        OnPropertyChanged(nameof(HasCompletedWorkflowTasks));
        OnPropertyChanged(nameof(WorkflowProgressRatioText));
        OnPropertyChanged(nameof(WorkflowProgressPercent));
        OnPropertyChanged(nameof(IsAllWorkflowTasksCompleted));
        OnPropertyChanged(nameof(ActiveWorkflowTaskTitle));
        OnPropertyChanged(nameof(ShowCollapsedActiveTaskPreview));
    }

    private void ReconcileTimeline(List<AgentTimelineItem> next)
    {
        if (Timeline.Count == 0)
        {
            if (next.Count > 0) Timeline.AddRange(next);
            return;
        }
        var common = Math.Min(Timeline.Count, next.Count);
        for (var i = 0; i < common; i++)
        {
            if (!ReferenceEquals(Timeline[i], next[i])) Timeline[i] = next[i];
        }
        while (Timeline.Count > next.Count) Timeline.RemoveAt(Timeline.Count - 1);
        var added = next.Count - common;
        if (added == 1)
        {
            Timeline.Add(next[common]);
        }
        else if (added > 1)
        {
            Timeline.AddRange(next.GetRange(common, added));
        }
    }

    private static void ReconcileObservable<T>(ObservableCollection<T> target, List<T> next)
    {
        var common = Math.Min(target.Count, next.Count);
        for (var i = 0; i < common; i++)
        {
            if (!ReferenceEquals(target[i], next[i])) target[i] = next[i];
        }
        while (target.Count > next.Count) target.RemoveAt(target.Count - 1);
        for (var i = common; i < next.Count; i++) target.Add(next[i]);
    }

    private void NotifyComposerActionChanged()
    {
        OnPropertyChanged(nameof(HasDraftContent));
        OnPropertyChanged(nameof(CanSend));
        OnPropertyChanged(nameof(ShowComposerLoading));
        OnPropertyChanged(nameof(CanStopFromComposerButton));
        OnPropertyChanged(nameof(SendButtonTooltip));
    }

    // ---- ITabContent lifecycle ----

    public Task<bool> HasRunningChildAsync() => Task.FromResult(false);

    public async Task CloseAsync()
    {
        var client = _client;
        DetachListener();
        if (client is not null)
        {
            try { await client.DetachConversationAsync(_item.Id).ConfigureAwait(false); }
            catch (Exception e) when (e is IOException or RemoteException or ObjectDisposedException or OperationCanceledException) { }
        }
    }

    public Task RestartAsync() => AttachOrConnectAsync(forceReset: true);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _enginePicker?.Dispose();
        _runtime.StateChanged -= OnHostStateChanged;
        _projects?.Changed -= OnProjectsChanged;
        _settings?.Changed -= OnSettingsChanged;
        ArcLanguage.Changed -= OnLanguageChanged;
        Composer.PropertyChanged -= OnComposerPropertyChanged;
        Composer.AllCommands.CollectionChanged -= OnComposerCommandsChanged;
        _mentionCts?.Cancel();
        _mentionCts?.Dispose();
        try { _uploadCts?.Cancel(); }
        catch (ObjectDisposedException) { }
        var client = _client;
        DetachListener();
        if (client is not null)
        {
            _ = DetachQuietlyAsync(client, _item.Id);
        }
        foreach (var item in Timeline)
        {
            if (item is IDisposable d) d.Dispose();
        }
        Timeline.Clear();
        _entriesById.Clear();
        _entryOrder.Clear();
    }

    private static async Task DetachQuietlyAsync(RemoteHostClient client, string itemId)
    {
        try { await client.DetachConversationAsync(itemId).ConfigureAwait(false); }
        catch (Exception e) when (e is IOException or RemoteException or ObjectDisposedException or OperationCanceledException) { }
    }

    private static AgentGuiState MapState(string? state) => state switch
    {
        AcpStates.Ready => AgentGuiState.Ready,
        AcpStates.Working => AgentGuiState.Working,
        AcpStates.Waiting => AgentGuiState.Waiting,
        AcpStates.Error => AgentGuiState.Error,
        _ => AgentGuiState.Connecting,
    };

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static string ExtractFolderName(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        var trimmed = path.TrimEnd('/', '\\');
        var idx = trimmed.LastIndexOfAny(['/', '\\']);
        return idx >= 0 && idx + 1 < trimmed.Length ? trimmed[(idx + 1)..] : trimmed;
    }

    private static void Ui(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess()) action();
        else Dispatcher.UIThread.Post(action);
    }

    private static Task UiAsync(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }
        return Dispatcher.UIThread.InvokeAsync(action).GetTask();
    }
}
