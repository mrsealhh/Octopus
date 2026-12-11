using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Agents;
using Octopus.Agents.Engine;
using Octopus.App.Localization;
using Octopus.Core.Agents;
using Octopus.Core.Projects;

namespace Octopus.App.AgentGui;

public sealed partial class AgentGuiTabViewModel
{
    private readonly IAgentCatalog? _agentCatalog;
    private readonly HashSet<string> _sessionAgentIds = new(StringComparer.OrdinalIgnoreCase);
    private PendingSessionHandoff? _pendingHandoff;
    private AgentSwitchDividerItem? _activeSwitchDivider;
    private AgentDefinition? _lastSwitchSourceDefinition;
    private string? _lastSwitchSourceSessionId;
    private string? _lastSwitchSourceBackendRaw;
    private string? _lastConnectedSessionKind;
    private bool _hydratedFromMultiAgentStore;
    private bool _hasSwitchedAgents;
    private int _switchInFlight;

    /// <summary>The unified agent / provider / model / effort picker of the composer; null when no catalog is wired.</summary>
    public EnginePickerViewModel? EnginePicker { get; }

    internal IEngineCatalog? EngineCatalog { get; }
    internal IAgentCatalog? AgentCatalog => _agentCatalog;

    public bool HasConversation => HasConversationTurns();

    public EngineContext CreateEngineContext() => new(
        EngineMode.Session,
        _project,
        IsRemoteHost: false,
        CurrentAgentId: AgentId,
        SessionAgentIds: _sessionAgentIds,
        Language: _settings.Current.Appearance.Language);

    /// <summary>
    /// Applies a choice made in the engine picker. The same agent on the same backend only changes model or effort, which
    /// the composer sends to the live session; anything else restarts the agent through <see cref="SwitchAgentAsync"/>.
    /// </summary>
    public Task<bool> CommitEngineAsync(string agentId, SessionEngineTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        var backendChange = target.ApplyBackend && !SessionBackend.Same(target.BackendRef, CurrentBackendRef);
        if (string.Equals(agentId, AgentId, StringComparison.OrdinalIgnoreCase) && !backendChange)
        {
            if (!string.IsNullOrWhiteSpace(target.ModelId))
            {
                Composer.SelectedModelId = target.ModelId;
            }
            if (!string.IsNullOrWhiteSpace(target.EffortId))
            {
                Composer.SelectedEffortId = target.EffortId;
            }
            return Task.FromResult(true);
        }
        return SwitchAgentByIdAsync(agentId, SwitchCarryContext, target);
    }

    public void StopTurn()
    {
        if (CancelTurnCommand.CanExecute(null))
        {
            CancelTurnCommand.Execute(null);
        }
    }

    /// <summary>Installed &amp; enabled ACP-capable agents shown in the composer's upward Agent Switcher popover.</summary>
    public ObservableCollection<AgentSwitchChoiceViewModel> FilteredSwitchableAgents { get; } = [];
    private List<AgentSwitchChoiceViewModel> _allSwitchableAgents = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowAgentSearch), nameof(ShowNoSwitchableAgents), nameof(IsEngineCapsuleOpen))]
    public partial bool IsAgentPickerOpen { get; set; }

    [ObservableProperty]
    public partial string AgentSearchQuery { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SwitchContextHint))]
    public partial bool SwitchCarryContext { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSelectSwitchTarget))]
    public partial bool IsSwitchingAgent { get; private set; }

    /// <summary>True when a portable handoff is staged and will be prepended automatically to the user's next prompt.</summary>
    public bool HasPendingHandoff => _pendingHandoff is { IncludeContext: true };

    /// <summary>Compact T3-style status line shown above the composer while a context handoff is staged.</summary>
    public string PendingHandoffBannerText => _pendingHandoff is { IncludeContext: true } h
        ? (h.IsDelta
            ? AppLangResources.Format(AppLangResourceKind.AgentGuiSwitchDeltaBanner, h.ToAgentName, h.FromAgentName)
            : AppLangResources.Format(AppLangResourceKind.AgentGuiSwitchPendingBanner, h.ToAgentName, h.FromAgentName))
        : "";

    public string PendingHandoffStatsText
    {
        get
        {
            if (_pendingHandoff is not { IncludeContext: true } h) return "";
            var isZh = _settings.Current.Appearance.Language?.StartsWith("zh", StringComparison.OrdinalIgnoreCase) == true;
            if (isZh)
            {
                return h.ChangedFileCount > 0
                    ? $"{h.TurnCount} 轮 · {h.ChangedFileCount} 个文件"
                    : $"{h.TurnCount} 轮";
            }
            return h.ChangedFileCount > 0
                ? $"{h.TurnCount} turns · {h.ChangedFileCount} files"
                : $"{h.TurnCount} turns";
        }
    }

    /// <summary>True when there is at least one other ACP-capable agent (or catalog is wired) so switching is meaningful.</summary>
    public bool CanSwitchAgent => _agentCatalog is not null;

    /// <summary>False while a turn is actively running or a switch is already in flight (Active-Run Guard).</summary>
    public bool CanSelectSwitchTarget => !IsTurnActive && !IsSwitchingAgent;

    /// <summary>True when either Agent switcher or Model selector should render inside the unified engine capsule.</summary>
    public bool ShowEngineCapsule => CanSwitchAgent || Composer.ShowModelSelector;

    /// <summary>Fallback standalone toolbar pickers shown only when the unified engine capsule is unavailable.</summary>
    public bool ShowStandaloneModeSelector => !ShowEngineCapsule && Composer.ShowModeSelector;
    public bool ShowStandalonePermissionSelector => !ShowEngineCapsule && Composer.ShowPermissionSelector;
    public bool ShowStandaloneFastToggle => !ShowEngineCapsule && Composer.ShowFastToggle;
    public bool ShowStandaloneThinkingToggle => !ShowEngineCapsule && Composer.ShowThinkingToggle;
    public bool ShowStandaloneCustomOptions => !ShowEngineCapsule && Composer.ShowCustomOptionsButton;

    /// <summary>True when both the Agent logo segment and Model segment are visible inside the unified engine capsule.</summary>
    public bool ShowAgentCapsuleDivider => CanSwitchAgent && Composer.ShowModelSelector;

    /// <summary>True when the Agent segment is the sole segment in the capsule, so it shows the agent name instead of logo-only.</summary>
    public bool ShowAgentNameInCapsule => CanSwitchAgent && !Composer.ShowModelSelector;

    /// <summary>True when either popover anchored inside the unified engine capsule is currently open.</summary>
    public bool IsEngineCapsuleOpen => IsAgentPickerOpen || Composer.IsModelPickerOpen;

    public bool ShowAgentSearch => _allSwitchableAgents.Count > 5;
    public bool ShowNoSwitchableAgents => FilteredSwitchableAgents.Count == 0;
    public string AgentSwitcherTooltip
    {
        get
        {
            var tip = AppLangResources.Format(
                AppLangResourceKind.AgentGuiSwitchAgentTip,
                OperatingSystem.IsMacOS() ? "⌘⇧A" : "Ctrl+Shift+A");
            return string.IsNullOrWhiteSpace(AgentName) ? tip : $"{AgentName} · {tip}";
        }
    }

    public string SwitchContextHint => SwitchCarryContext
        ? AppLangResources.Get(AppLangResourceKind.AgentGuiSwitchCarryContextHint)
        : AppLangResources.Get(AppLangResourceKind.AgentGuiSwitchCleanContextHint);

    /// <summary>True once this session has switched between agents at least once (used to show per-turn agent attribution).</summary>
    public bool HasSwitchedAgents => _hasSwitchedAgents;

    /// <summary>Current staged handoff (exposed internally for deterministic unit tests).</summary>
    internal PendingSessionHandoff? PendingHandoff => _pendingHandoff;

    partial void OnIsAgentPickerOpenChanged(bool value)
    {
        if (value)
        {
            // The unified engine picker opens in agent-browse mode: same popover as the model picker, rail focused.
            AgentSearchQuery = "";
            RefreshSwitchableAgents();
            if (!Composer.IsModelPickerOpen)
            {
                Composer.IsModelPickerOpen = true;
            }
        }
    }

    private void OnComposerCapabilitiesPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(AgentComposerCapabilities.ShowModelSelector):
                OnPropertyChanged(nameof(ShowEngineCapsule));
                OnPropertyChanged(nameof(ShowAgentCapsuleDivider));
                OnPropertyChanged(nameof(ShowAgentNameInCapsule));
                OnPropertyChanged(nameof(ShowStandaloneModeSelector));
                OnPropertyChanged(nameof(ShowStandalonePermissionSelector));
                OnPropertyChanged(nameof(ShowStandaloneFastToggle));
                OnPropertyChanged(nameof(ShowStandaloneThinkingToggle));
                OnPropertyChanged(nameof(ShowStandaloneCustomOptions));
                break;
            case nameof(AgentComposerCapabilities.ShowModeSelector):
                OnPropertyChanged(nameof(ShowStandaloneModeSelector));
                break;
            case nameof(AgentComposerCapabilities.ShowPermissionSelector):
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
            case nameof(AgentComposerCapabilities.IsModelPickerOpen):
                if (!Composer.IsModelPickerOpen && IsAgentPickerOpen)
                {
                    IsAgentPickerOpen = false;
                }
                OnPropertyChanged(nameof(IsEngineCapsuleOpen));
                break;
        }
    }

    partial void OnAgentSearchQueryChanged(string value) => ApplySwitchableAgentFilter();

    private void InitAgentSwitchState()
    {
        _sessionAgentIds.Add(_definition.Id);
        if (_item.AgentSegments is { Count: > 1 } segments)
        {
            _hasSwitchedAgents = true;
            foreach (var seg in segments)
            {
                if (!string.IsNullOrWhiteSpace(seg.AgentId))
                {
                    _sessionAgentIds.Add(seg.AgentId);
                }
            }
            HydrateMultiAgentTimelineFromStore();
        }
    }

    /// <summary>
    /// Restores the saved multi-agent mixed timeline on restart before <see cref="ConnectAsync"/> runs,
    /// so the full cross-agent history is immediately visible and the active segment reconnects without wiping it.
    /// </summary>
    private void HydrateMultiAgentTimelineFromStore()
    {
        if (_appPaths is null || Timeline.Count > 0) return;
        var doc = MultiAgentTimelineStore.TryLoad(_appPaths.DataDirectory, _item.Id);
        if (doc is null || doc.Entries.Count == 0) return;

        List<AgentTimelineItem> restored = [with(capacity: doc.Entries.Count)];
        AgentSwitchDividerItem? lastDivider = null;

        foreach (var entry in doc.Entries)
        {
            switch (entry.Kind)
            {
                case "user":
                {
                    var attachments = entry.Attachments is { Count: > 0 }
                        ? entry.Attachments.Select(a => new Octopus.Acp.Protocol.AcpPromptAttachment
                        {
                            Kind = a.Kind,
                            Path = a.Path,
                            DisplayName = a.Label,
                        }).ToList()
                        : (IReadOnlyList<Octopus.Acp.Protocol.AcpPromptAttachment>)[];
                    restored.Add(new UserTurnItem(entry.Text ?? "", attachments, onEdit: BeginEditUserTurn, trustLocalAttachmentFiles: true));
                    break;
                }
                case "assistant":
                {
                    var turn = new AssistantTurnItem(
                        entry.AgentId ?? AgentId,
                        entry.AgentName ?? entry.AgentId ?? AgentName,
                        OpenToolFile,
                        _workspaceCommands is null ? null : OpenToolDiff,
                        OpenToolScript,
                        isReplay: true,
                        workingDirectory: WorkingDirectory,
                        openPlanPreview: OpenPlanPreview,
                        spillStore: EnsureToolSpillStore(),
                        openFullOutput: OpenToolFullOutput,
                        openFullDiff: OpenToolFullDiff,
                        exportRaw: tool => _ = ExportToolRawAsync(tool))
                    {
                        ShowAgentBadge = true,
                        BackendRef = entry.BackendRef,
                    };
                    if (!string.IsNullOrWhiteSpace(entry.Thought))
                    {
                        turn.AppendThought(entry.Thought);
                    }
                    if (entry.Tools is { Count: > 0 })
                    {
                        foreach (var t in entry.Tools)
                        {
                            var update = new Octopus.Acp.Protocol.AcpToolCallUpdate
                            {
                                ToolCallId = string.IsNullOrWhiteSpace(t.ToolCallId) ? Guid.NewGuid().ToString("N") : t.ToolCallId,
                                Title = t.Title,
                                Kind = t.Kind,
                                Status = t.Status,
                                Locations = string.IsNullOrWhiteSpace(t.PrimaryPath)
                                    ? []
                                    : [new Octopus.Acp.Protocol.AcpToolLocation { Path = t.PrimaryPath }],
                                TextOutputs = string.IsNullOrWhiteSpace(t.OutputText) ? [] : [t.OutputText],
                                Diffs = string.IsNullOrWhiteSpace(t.DiffText)
                                    ? []
                                    : [new Octopus.Acp.Protocol.AcpToolDiff { Path = t.PrimaryPath ?? "", NewText = t.DiffText }],
                            };
                            turn.UpsertToolCall(update);
                        }
                    }
                    if (!string.IsNullOrWhiteSpace(entry.Text))
                    {
                        turn.AppendMessage(entry.Text);
                    }
                    turn.Complete(
                        error: entry.ErrorText,
                        showDuration: false,
                        stopReason: entry.StopReason,
                        stopKind: entry.StopKind);
                    restored.Add(turn);
                    break;
                }
                case "agent_switch":
                {
                    var parsedStatus = Enum.TryParse<AgentSwitchDividerStatus>(entry.SwitchStatus, ignoreCase: true, out var st)
                        ? st
                        : AgentSwitchDividerStatus.Delivered;
                    if (parsedStatus == AgentSwitchDividerStatus.Connecting)
                    {
                        parsedStatus = AgentSwitchDividerStatus.Clean;
                    }
                    var divider = new AgentSwitchDividerItem(
                        fromAgentId: entry.FromAgentId ?? "",
                        fromAgentName: entry.FromAgentName ?? entry.FromAgentId ?? "",
                        toAgentId: entry.ToAgentId ?? "",
                        toAgentName: entry.ToAgentName ?? entry.ToAgentId ?? "",
                        status: parsedStatus,
                        turnCount: entry.TurnCount,
                        changedFileCount: entry.ChangedFileCount,
                        handoffPreview: entry.HandoffPreview,
                        notePath: entry.NotePath,
                        viewHandoff: d => OpenHandoffPreview(d.FromAgentName, d.ToAgentName, d.HandoffPreview ?? "", d.NotePath),
                        dropHandoff: _ => DiscardPendingHandoff(),
                        rollback: d => { _ = RevertPendingSwitchAsync(); },
                        isDelta: entry.IsDelta)
                    {
                        ErrorMessage = entry.ErrorText,
                    };
                    lastDivider = divider;
                    restored.Add(divider);
                    break;
                }
            }
        }

        if (restored.Count == 0) return;

        Timeline.AddRange(restored);
        _activeSwitchDivider = lastDivider;
        _hydratedFromMultiAgentStore = true;

        if (doc.PendingHandoff is { } savedPending && !string.IsNullOrWhiteSpace(savedPending.PromptPrelude))
        {
            _pendingHandoff = new PendingSessionHandoff
            {
                FromAgentId = savedPending.FromAgentId,
                FromAgentName = savedPending.FromAgentName,
                ToAgentId = savedPending.ToAgentId,
                ToAgentName = savedPending.ToAgentName,
                PromptPrelude = savedPending.PromptPrelude,
                NotePath = savedPending.NotePath,
                TurnCount = savedPending.TurnCount,
                ChangedFileCount = savedPending.ChangedFileCount,
                IsDelta = savedPending.IsDelta,
                IncludeContext = true,
                DividerItem = lastDivider,
            };
        }

        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(HasTimeline));
        NotifyPendingHandoffChanged();
    }

    /// <summary>Snapshots and persists the multi-agent timeline asynchronously when the session spans multiple agents.</summary>
    internal void SchedulePersistMultiAgentTimeline()
    {
        if (!_hasSwitchedAgents || _appPaths is null || _disposed) return;
        var dataDir = _appPaths.DataDirectory;
        MultiAgentTimelineDocument doc;
        if (Dispatcher.UIThread.CheckAccess())
        {
            doc = MultiAgentTimelineStore.Capture(_item.Id, Timeline, _pendingHandoff);
        }
        else
        {
            SetUi(() => SchedulePersistMultiAgentTimeline());
            return;
        }
        _ = Task.Run(() => MultiAgentTimelineStore.SaveAsync(dataDir, doc));
    }

    /// <summary>Synchronous-awaitable persist helper used after switches and in tests.</summary>
    internal async Task PersistMultiAgentTimelineAsync()
    {
        if (!_hasSwitchedAgents || _appPaths is null) return;
        var doc = await Dispatcher.UIThread.InvokeAsync(() =>
            MultiAgentTimelineStore.Capture(_item.Id, Timeline, _pendingHandoff));
        await MultiAgentTimelineStore.SaveAsync(_appPaths.DataDirectory, doc).ConfigureAwait(false);
    }

    /// <summary>
    /// If a restored multi-agent session's active native ACP session expired (backend fell back to <c>session/new</c>),
    /// automatically stage a portable handoff from the hydrated timeline so the active agent doesn't wake up with amnesia.
    /// </summary>
    private void EnsureHandoffAfterExpiredHydratedSession(string? requestedResumeId, string startedKind)
    {
        if (!_hydratedFromMultiAgentStore
            || _pendingHandoff is not null
            || string.IsNullOrWhiteSpace(requestedResumeId)
            || !string.Equals(startedKind, "new", StringComparison.OrdinalIgnoreCase)
            || !HasConversationTurns())
        {
            return;
        }
        var snapshot = Timeline.ToList();
        var handoff = TimelineHandoffBuilder.BuildInMemory(
            snapshot,
            new TimelineHandoffRequest(
                FromAgentId: AgentId,
                FromAgentName: AgentName,
                ToAgentId: AgentId,
                ToAgentName: AgentName,
                SessionTitle: _item.DisplayTitle,
                OriginalSessionId: requestedResumeId,
                WorkingDirectory: WorkingDirectory,
                GitBranch: ResolveGitBranch(),
                Language: _settings.Current.Appearance.Language));
        if (handoff is not null)
        {
            _pendingHandoff = handoff;
            NotifyPendingHandoffChanged();
        }
    }

    /// <summary>Rebuilds the list of installed, enabled, ACP-capable agents for the switcher popover.</summary>
    public void RefreshSwitchableAgents()
    {
        _allSwitchableAgents = [];
        if (_agentCatalog is null)
        {
            ApplySwitchableAgentFilter();
            return;
        }

        var agentSettings = _settings.Current.Agents;
        var candidates = new List<(AgentDefinition Def, bool IsCurrent, bool WasInSession, string? Subtitle)>();

        foreach (var def in _agentCatalog.Definitions)
        {
            if (!def.SupportsAcp) continue;
            var profile = agentSettings.ProfileOf(def.Id);
            var isCurrent = string.Equals(def.Id, _definition.Id, StringComparison.OrdinalIgnoreCase);
            if (!isCurrent && !profile.Enabled) continue;

            var installation = _scanner.Find(def.Id);
            var hasExecutable = installation is not null
                || !string.IsNullOrWhiteSpace(profile.Command)
                || Octopus.Acp.Process.AcpLaunchResolver.IsRemoteTransport(def.Acp?.Transport);
            if (!isCurrent && (!hasExecutable || !_launchResolver.CanLaunchAcp(def, installation, agentSettings)))
            {
                continue;
            }

            var subtitle = NormalizeLaunchOption(profile.Model)
                ?? (installation?.Version is { Length: > 0 } ver ? $"v{ver}" : null);
            candidates.Add((def, isCurrent, _sessionAgentIds.Contains(def.Id), subtitle));
        }

        // Order: current first, then agents previously used in this session, then default agent, then alphabetical.
        var defaultAgentId = agentSettings.DefaultAgentId;
        candidates.Sort((a, b) =>
        {
            if (a.IsCurrent != b.IsCurrent) return a.IsCurrent ? -1 : 1;
            if (a.WasInSession != b.WasInSession) return a.WasInSession ? -1 : 1;
            var aDefault = string.Equals(a.Def.Id, defaultAgentId, StringComparison.OrdinalIgnoreCase);
            var bDefault = string.Equals(b.Def.Id, defaultAgentId, StringComparison.OrdinalIgnoreCase);
            if (aDefault != bDefault) return aDefault ? -1 : 1;
            return string.Compare(a.Def.Name, b.Def.Name, StringComparison.OrdinalIgnoreCase);
        });

        foreach (var (def, isCurrent, wasInSession, subtitle) in candidates)
        {
            _allSwitchableAgents.Add(new AgentSwitchChoiceViewModel(
                def.Id,
                def.Name,
                subtitle,
                isCurrent,
                wasInSession,
                id => SwitchAgentByIdAsync(id)));
        }

        OnPropertyChanged(nameof(ShowAgentSearch));
        ApplySwitchableAgentFilter();
    }

    private void ApplySwitchableAgentFilter()
    {
        var query = AgentSearchQuery?.Trim() ?? "";
        FilteredSwitchableAgents.Clear();
        foreach (var item in _allSwitchableAgents)
        {
            if (query.Length > 0
                && !item.AgentName.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !item.AgentId.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            FilteredSwitchableAgents.Add(item);
        }
        OnPropertyChanged(nameof(ShowNoSwitchableAgents));
    }

    [RelayCommand]
    private void OpenAgentSwitcher()
    {
        if (!CanSwitchAgent) return;
        IsAgentPickerOpen = true;
    }

    [RelayCommand]
    private void PreviewPendingHandoff()
    {
        if (_pendingHandoff is not { } handoff || string.IsNullOrWhiteSpace(handoff.PromptPrelude)) return;
        OpenHandoffPreview(handoff.FromAgentName, handoff.ToAgentName, handoff.PromptPrelude, handoff.NotePath);
    }

    [RelayCommand]
    private void DiscardPendingHandoff()
    {
        if (_pendingHandoff is null) return;
        var divider = _pendingHandoff.DividerItem ?? _activeSwitchDivider;
        _pendingHandoff.IncludeContext = false;
        _pendingHandoff = null;
        if (divider is not null && divider.Status == AgentSwitchDividerStatus.Pending)
        {
            divider.Status = AgentSwitchDividerStatus.Clean;
        }
        NotifyPendingHandoffChanged();
        SchedulePersistMultiAgentTimeline();
    }

    [RelayCommand]
    private async Task RevertPendingSwitchAsync()
    {
        if (_lastSwitchSourceDefinition is not { } sourceDef) return;
        if (_isTurnActive || IsTurnActive || Volatile.Read(ref _switchInFlight) != 0) return;
        await SwitchAgentAsync(
            sourceDef,
            carryContext: false,
            resumeSessionId: _lastSwitchSourceSessionId,
            isRollback: true,
            target: new SessionEngineTarget(_lastSwitchSourceBackendRaw, ApplyBackend: true));
    }

    private void OpenHandoffPreview(string fromName, string toName, string content, string? notePath)
    {
        if (!string.IsNullOrWhiteSpace(notePath) && File.Exists(notePath) && _projects.Current is not null && _opener.OpenFile(notePath) is not null)
        {
            return;
        }
        ScriptPreview.Open($"{fromName} → {toName}", "md", content);
    }

    private void NotifyPendingHandoffChanged()
    {
        OnPropertyChanged(nameof(HasPendingHandoff));
        OnPropertyChanged(nameof(PendingHandoffBannerText));
        OnPropertyChanged(nameof(PendingHandoffStatsText));
    }

    /// <summary>Switches the active agent in this session by catalog id (uses <see cref="SwitchCarryContext"/>).</summary>
    public Task<bool> SwitchAgentByIdAsync(string targetAgentId, bool? carryContext = null, SessionEngineTarget? target = null)
    {
        if (string.IsNullOrWhiteSpace(targetAgentId)) return Task.FromResult(false);
        var def = _agentCatalog?.Find(targetAgentId.Trim());
        if (def is null)
        {
            SetUi(() =>
            {
                ErrorBanner = AppLangResources.Format(AppLangResourceKind.AgentGuiSwitchNotFound, targetAgentId.Trim());
                OnPropertyChanged(nameof(HasErrorBanner));
            });
            return Task.FromResult(false);
        }
        return SwitchAgentAsync(def, carryContext ?? SwitchCarryContext, target: target);
    }

    /// <summary>
    /// Hot-swaps the underlying ACP agent and/or its backend (subscription account or managed provider) inside this live
    /// conversation tab while preserving the timeline, workspace/worktree, <see cref="ProjectItem.Id"/>, and collaboration
    /// identity. A backend change on the same agent restarts the process the same way an agent change does, because
    /// providers are materialized into the child's environment and config home when it starts.
    /// </summary>
    public async Task<bool> SwitchAgentAsync(
        AgentDefinition targetDefinition,
        bool carryContext = true,
        string? resumeSessionId = null,
        bool isRollback = false,
        SessionEngineTarget? target = null)
    {
        ArgumentNullException.ThrowIfNull(targetDefinition);
        if (_disposed) return false;

        SetUi(() => IsAgentPickerOpen = false);

        if (!targetDefinition.SupportsAcp)
        {
            return false;
        }

        var backendChange = target is { ApplyBackend: true } && !SessionBackend.Same(target.BackendRef, CurrentBackendRef);
        if (string.Equals(targetDefinition.Id, _definition.Id, StringComparison.OrdinalIgnoreCase) && !backendChange)
        {
            return true;
        }

        // Active-Run Guard: never tear down a live turn mid-stream (prevents T3 Code #22748 / #36450 races).
        if (_isTurnActive || IsTurnActive)
        {
            SetUi(() =>
            {
                ErrorBanner = AppLangResources.Get(AppLangResourceKind.AgentGuiSwitchActiveTurnBlocked);
                OnPropertyChanged(nameof(HasErrorBanner));
            });
            return false;
        }

        if (Interlocked.CompareExchange(ref _switchInFlight, 1, 0) != 0)
        {
            return false;
        }

        SetUi(() => IsSwitchingAgent = true);

        try
        {
            var previousDef = _definition;
            var previousSessionId = _session?.SessionId ?? _item.AcpSessionId;
            var previousModel = Composer.SelectedModelId ?? _confirmedModelId ?? _desiredModelId;
            var previousAccountId = _item.Launch?.AccountId;
            var previousBackendRef = CurrentBackendRef;
            var previousBackendRaw = _item.Launch?.BackendRef;
            var effectivePermission = Composer.SelectedPermissionId ?? PermissionModes.Default;

            // Detect chain switching (e.g. Claude → Gemini → Codex before sending any turn on Gemini):
            // collapse the superseded unused pending divider so the timeline stays crisp.
            var hasSupersededPendingSwitch = _activeSwitchDivider is not null
                && Timeline.Count > 0
                && ReferenceEquals(Timeline[^1], _activeSwitchDivider)
                && _activeSwitchDivider.Status is AgentSwitchDividerStatus.Pending or AgentSwitchDividerStatus.Failed or AgentSwitchDividerStatus.Clean;

            var effectiveFromDef = previousDef;
            var effectiveFromSessionId = previousSessionId;
            var effectiveFromBackend = previousBackendRef;
            var effectiveFromBackendRaw = previousBackendRaw;
            if (hasSupersededPendingSwitch && _lastSwitchSourceDefinition is not null && !isRollback)
            {
                effectiveFromDef = _lastSwitchSourceDefinition;
                effectiveFromSessionId = _lastSwitchSourceSessionId;
                effectiveFromBackend = SessionBackend.Normalize(_lastSwitchSourceBackendRaw);
                effectiveFromBackendRaw = _lastSwitchSourceBackendRaw;
            }

            // The backend the target will run on. Without an explicit choice it is whatever the agent's settings resolve to,
            // which for matching earlier segments is treated as the default login.
            var targetBackendRaw = target is { ApplyBackend: true } ? target.BackendRef : null;
            var targetBackend = SessionBackend.Normalize(targetBackendRaw);
            var fromDisplayName = EngineDisplayName(effectiveFromDef, effectiveFromBackend);
            var toDisplayName = EngineDisplayName(targetDefinition, targetBackend);

            // A → B → A Warm Delta Resume:
            // When returning to an agent that already participated in an earlier segment with a live AcpSessionId,
            // resume that agent's native ACP session (preserving prior context / Prompt Cache) and send ONLY the
            // interim delta turns that happened while other agents drove the session!
            var effectiveResumeId = resumeSessionId;
            var usingDeltaResume = false;
            var snapshotItems = await Dispatcher.UIThread.InvokeAsync(() => Timeline.ToList());
            var deltaStartIndex = -1;

            if (effectiveResumeId is null && carryContext && !isRollback && _item.AgentSegments is { Count: > 0 } existingSegments)
            {
                var priorSegment = existingSegments.LastOrDefault(seg =>
                    string.Equals(seg.AgentId, targetDefinition.Id, StringComparison.OrdinalIgnoreCase)
                    && SessionBackend.Same(seg.BackendRef, targetBackend)
                    && !string.IsNullOrWhiteSpace(seg.AcpSessionId));
                if (priorSegment is not null)
                {
                    var lastTargetTurnIdx = -1;
                    for (var i = snapshotItems.Count - 1; i >= 0; i--)
                    {
                        if (snapshotItems[i] is AssistantTurnItem turn
                            && string.Equals(turn.AgentId, targetDefinition.Id, StringComparison.OrdinalIgnoreCase)
                            && SessionBackend.Same(turn.BackendRef, targetBackend))
                        {
                            lastTargetTurnIdx = i;
                            break;
                        }
                    }
                    if (lastTargetTurnIdx >= 0 && lastTargetTurnIdx + 1 < snapshotItems.Count)
                    {
                        effectiveResumeId = priorSegment.AcpSessionId;
                        deltaStartIndex = lastTargetTurnIdx + 1;
                        usingDeltaResume = true;
                    }
                }
            }

            // Build portable handoff (delta when resuming prior A segment, full otherwise) BEFORE mutating timeline.
            PendingSessionHandoff? handoff = null;
            var handoffDir = _appPaths is not null
                ? Path.Combine(_appPaths.DataDirectory, "handoffs", _item.Id)
                : null;
            string? cachedGitStatus = null;
            string? cachedCollabSummary = null;
            var shouldCarry = carryContext && !isRollback && HasConversationTurns();
            if (shouldCarry)
            {
                cachedGitStatus = await TryReadShortGitStatusAsync(WorkingDirectory).ConfigureAwait(false);
                cachedCollabSummary = BuildActiveCollabHandoffSummary();
                var handoffSourceItems = usingDeltaResume && deltaStartIndex >= 0
                    ? snapshotItems.Skip(deltaStartIndex)
                    : snapshotItems;
                handoff = await TimelineHandoffBuilder.BuildAsync(
                    handoffSourceItems,
                    new TimelineHandoffRequest(
                        FromAgentId: effectiveFromDef.Id,
                        FromAgentName: fromDisplayName,
                        ToAgentId: targetDefinition.Id,
                        ToAgentName: toDisplayName,
                        SessionTitle: _item.DisplayTitle,
                        OriginalSessionId: effectiveFromSessionId,
                        WorkingDirectory: WorkingDirectory,
                        GitBranch: ResolveGitBranch(),
                        GitStatusSummary: cachedGitStatus,
                        CollabSummary: cachedCollabSummary,
                        HandoffDirectory: handoffDir,
                        Language: _settings.Current.Appearance.Language,
                        IsDelta: usingDeltaResume)).ConfigureAwait(false);
            }

            AgentSwitchDividerItem? newDivider = null;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (hasSupersededPendingSwitch && _activeSwitchDivider is not null)
                {
                    Timeline.Remove(_activeSwitchDivider);
                    _activeSwitchDivider = null;
                }

                // Clear stale pending handoff before installing the new one.
                _pendingHandoff = handoff;

                if (isRollback)
                {
                    _lastSwitchSourceDefinition = null;
                    _lastSwitchSourceSessionId = null;
                    _lastSwitchSourceBackendRaw = null;
                }
                else
                {
                    _lastSwitchSourceDefinition = effectiveFromDef;
                    _lastSwitchSourceSessionId = effectiveFromSessionId;
                    _lastSwitchSourceBackendRaw = effectiveFromBackendRaw;
                }

                // Once a session spans multiple agents, surface per-turn agent attribution on every assistant turn.
                if (!isRollback)
                {
                    _hasSwitchedAgents = true;
                    foreach (var item in Timeline)
                    {
                        if (item is AssistantTurnItem turn && !turn.ShowAgentBadge)
                        {
                            turn.ShowAgentBadge = true;
                        }
                    }
                    OnPropertyChanged(nameof(HasSwitchedAgents));
                }

                // Resolve fresh defaults for the target agent (never leak the previous agent's model ID).
                var agentSettings = _settings.Current.Agents;
                var targetProfile = agentSettings.ProfileOf(targetDefinition.Id);
                var targetDialect = _dialects.Resolve(targetDefinition.Acp?.Dialect);
                var targetPermission = effectivePermission;
                var targetModel = NormalizeLaunchOption(target?.ModelId)
                    ?? NormalizeLaunchOption(targetProfile.Model)
                    ?? NormalizeLaunchOption(agentSettings.DefaultModel);
                var targetEffort = NormalizeLaunchOption(target?.EffortId) ?? NormalizeLaunchOption(targetProfile.Effort);
                var targetFast = targetProfile.Fast;
                var applyBackend = target is { ApplyBackend: true };
                var targetAccountId = applyBackend && AgentBackendRefs.TryParseAccount(targetBackendRaw, out var parsedAccount)
                    ? parsedAccount
                    : null;

                var previousSegment = new AgentSessionSegment
                {
                    AgentId = previousDef.Id,
                    AgentName = previousDef.Name,
                    AcpSessionId = previousSessionId,
                    Model = previousModel,
                    AccountId = previousAccountId,
                    BackendRef = previousBackendRef,
                    EndedAt = DateTimeOffset.UtcNow,
                };
                var activeSegment = new AgentSessionSegment
                {
                    AgentId = targetDefinition.Id,
                    AgentName = targetDefinition.Name,
                    AcpSessionId = effectiveResumeId,
                    Model = targetModel,
                    AccountId = targetAccountId,
                    BackendRef = applyBackend ? targetBackend : null,
                    StartedAt = DateTimeOffset.UtcNow,
                    HandoffNotePath = handoff?.NotePath,
                    HandoffMode = handoff is not null
                        ? (handoff.IsDelta ? "delta" : "handoff")
                        : (isRollback ? "rollback" : "clean"),
                };
                var nextLaunch = new AgentLaunchOptions
                {
                    Surface = AgentSurface.Gui,
                    Permission = targetPermission,
                    Model = targetModel,
                    Effort = targetEffort,
                    Fast = targetFast,
                    SessionId = effectiveResumeId,
                    BackendRef = applyBackend ? targetBackendRaw : null,
                    AccountId = targetAccountId,
                    BackendPinned = applyBackend && !string.IsNullOrEmpty(targetBackendRaw),
                };

                _definition = targetDefinition;
                _promptSuggestionsEnabled = _settings.Current.Agents.IsPromptSuggestionsEnabled(targetDefinition.Id);
                _sessionStartedWithPromptSuggestions = false;
                _sessionAgentIds.Add(targetDefinition.Id);
                _desiredModelId = targetModel;
                _desiredEffortId = targetEffort;
                _desiredFast = targetFast;
                _confirmedModelId = null;
                ClearActiveEnvBackedModel();
                _hasSyncedInitialPreferences = false;

                // Reset context window metrics since the target agent starts a separate context window.
                ContextUsed = 0;
                ContextSize = 0;
                OnPropertyChanged(nameof(HasContextUsage));
                OnPropertyChanged(nameof(ContextUsageText));
                OnPropertyChanged(nameof(ContextUsagePercent));
                OnPropertyChanged(nameof(ContextUsageTooltip));
                NotifyUsagePresentationProperties();
                NotifyPromptSuggestionSettingsChanged();

                // Replace Composer capabilities so Model / Mode / Effort / Permission / SlashCommands match the new agent.
                Composer = new AgentComposerCapabilities(
                    targetDefinition,
                    targetDialect,
                    targetPermission,
                    _desiredModelId,
                    _desiredEffortId,
                    _desiredFast,
                    onModeChanged: ApplyModeAsync,
                    onPermissionChanged: ApplyPermissionAsync,
                    onModelChanged: ApplyModelAsync,
                    onConfigSelectChanged: ApplyConfigSelectAsync,
                    onConfigBoolChanged: ApplyConfigBoolAsync);
                QueueRefreshLocalSkills();

                // Persist segment & agent switch on ProjectItem (keeps Item.Id intact, refreshes sidebar & collab).
                _projects.SwitchItemAgent(
                    _item.Id,
                    targetDefinition.Id,
                    targetDefinition.Name,
                    nextLaunch,
                    effectiveResumeId,
                    previousSegment,
                    activeSegment);

                // Keep BotChat persistence in sync so subsequent model/effort/backend updates never restore the old agent's config.
                _bots?.UpdateChatLaunch(_item.Id, chat =>
                {
                    chat.AgentId = targetDefinition.Id;
                    chat.Model = targetModel;
                    chat.Effort = targetEffort;
                    chat.Fast = targetFast;
                    chat.Permission = targetPermission;
                    chat.AccountId = targetAccountId;
                    chat.BackendRef = applyBackend ? targetBackendRaw : null;
                    chat.AcpSessionId = effectiveResumeId;
                });

                // Also update in-memory _item directly in case a lightweight test mock ignores SwitchItemAgent.
                _item.AgentId = targetDefinition.Id;
                _item.Launch = nextLaunch;
                _item.AcpSessionId = effectiveResumeId;

                // Insert clean T3-inspired divider (skipped only if reverting back to the original agent cleanly).
                if (!isRollback)
                {
                    newDivider = new AgentSwitchDividerItem(
                        fromAgentId: effectiveFromDef.Id,
                        fromAgentName: fromDisplayName,
                        toAgentId: targetDefinition.Id,
                        toAgentName: toDisplayName,
                        status: AgentSwitchDividerStatus.Connecting,
                        turnCount: handoff?.TurnCount ?? 0,
                        changedFileCount: handoff?.ChangedFileCount ?? 0,
                        handoffPreview: handoff?.PromptPrelude,
                        notePath: handoff?.NotePath,
                        viewHandoff: d => OpenHandoffPreview(d.FromAgentName, d.ToAgentName, d.HandoffPreview ?? "", d.NotePath),
                        dropHandoff: _ => DiscardPendingHandoff(),
                        rollback: d => { _ = RevertPendingSwitchAsync(); },
                        isDelta: handoff?.IsDelta == true);
                    handoff?.DividerItem = newDivider;
                    _activeSwitchDivider = newDivider;
                    Timeline.Add(newDivider);
                    OnPropertyChanged(nameof(ShowEmptyState));
                    OnPropertyChanged(nameof(HasTimeline));
                    ScrollToBottomRequested?.Invoke(this, true);
                }

                NotifyAgentIdentityChanged();
                NotifyPendingHandoffChanged();
                _telemetry?.RegisterSession(_item.Id, AgentId, AgentName, _desiredModelId);
                RefreshComposerFooterTelemetry();
                RefreshCollabTopology();
            });

            // Reconnect the underlying ACP process to the new agent (preserves Timeline since Timeline.Count > 0).
            await ConnectAsync().ConfigureAwait(false);

            var connected = State == AgentGuiState.Ready;

            // Safety net for A → B → A Delta Resume: if the prior native session expired and the backend
            // fell back to session/new, transparently upgrade the Delta handoff to a Full Handoff!
            if (connected && usingDeltaResume && string.Equals(_lastConnectedSessionKind, "new", StringComparison.OrdinalIgnoreCase))
            {
                var fullHandoff = await TimelineHandoffBuilder.BuildAsync(
                    snapshotItems,
                    new TimelineHandoffRequest(
                        FromAgentId: effectiveFromDef.Id,
                        FromAgentName: fromDisplayName,
                        ToAgentId: targetDefinition.Id,
                        ToAgentName: toDisplayName,
                        SessionTitle: _item.DisplayTitle,
                        OriginalSessionId: effectiveFromSessionId,
                        WorkingDirectory: WorkingDirectory,
                        GitBranch: ResolveGitBranch(),
                        GitStatusSummary: cachedGitStatus,
                        CollabSummary: cachedCollabSummary,
                        HandoffDirectory: handoffDir,
                        Language: _settings.Current.Appearance.Language,
                        IsDelta: false)).ConfigureAwait(false);

                if (fullHandoff is not null)
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        fullHandoff.DividerItem = newDivider;
                        _pendingHandoff = fullHandoff;
                        newDivider?.UpdateHandoffMetadata(
                            fullHandoff.TurnCount,
                            fullHandoff.ChangedFileCount,
                            isDelta: false,
                            fullHandoff.PromptPrelude,
                            fullHandoff.NotePath);
                    });
                }
            }

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (newDivider is not null)
                {
                    if (connected)
                    {
                        newDivider.Status = _pendingHandoff is { IncludeContext: true }
                            ? AgentSwitchDividerStatus.Pending
                            : AgentSwitchDividerStatus.Clean;
                        newDivider.ErrorMessage = null;
                    }
                    else
                    {
                        newDivider.Status = AgentSwitchDividerStatus.Failed;
                        newDivider.ErrorMessage = ErrorBanner
                            ?? (IsAuthRequired ? AppLangResources.Get(AppLangResourceKind.AgentGuiAuthRequiredTitle) : null);
                    }
                }
                NotifyPendingHandoffChanged();
                FocusComposerRequested?.Invoke(this, EventArgs.Empty);
            });

            await PersistMultiAgentTimelineAsync().ConfigureAwait(false);
            return connected;
        }
        finally
        {
            Interlocked.Exchange(ref _switchInFlight, 0);
            if (Dispatcher.UIThread.CheckAccess())
            {
                IsSwitchingAgent = false;
            }
            else
            {
                SetUi(() => IsSwitchingAgent = false);
            }
        }
    }

    /// <summary>
    /// The backend the live session actually runs on (normalized, empty for the agent's own default login): the launch
    /// evidence when connected, else what the tab's launch options say.
    /// </summary>
    public string CurrentBackendRef => SessionBackend.Normalize(ReadLaunchedEvidence()?.BackendRef ?? _item.Launch?.BackendRef);

    /// <summary>Display name of the current backend (provider or non-default account); null for the agent's own default.</summary>
    public string? CurrentBackendLabel => _backends?.DescribeBackend(_definition, CurrentBackendRef);

    private string EngineDisplayName(AgentDefinition definition, string? backendRef)
    {
        var label = _backends?.DescribeBackend(definition, backendRef);
        return string.IsNullOrWhiteSpace(label) ? definition.Name : $"{definition.Name} · {label}";
    }

    private void NotifyAgentIdentityChanged()
    {
        OnPropertyChanged(nameof(CurrentBackendLabel));
        OnPropertyChanged(nameof(Definition));
        OnPropertyChanged(nameof(AgentId));
        OnPropertyChanged(nameof(AgentName));
        OnPropertyChanged(nameof(EmptyTitle));
        OnPropertyChanged(nameof(ComposerPlaceholder));
        OnPropertyChanged(nameof(AgentSwitcherTooltip));
    }

    private bool HasConversationTurns() =>
        Timeline.Any(static item => item is UserTurnItem or AssistantTurnItem);

    /// <summary>
    /// Atomically consumes any staged pending handoff prelude right before sending a prompt to the new agent.
    /// Returns the handoff object so callers can restore it if delivery fails before the agent responds.
    /// </summary>
    private PendingSessionHandoff? ConsumePendingHandoffForPrompt()
    {
        var handoff = _pendingHandoff;
        if (handoff is null || !handoff.IncludeContext || string.IsNullOrWhiteSpace(handoff.PromptPrelude))
        {
            return null;
        }
        _pendingHandoff = null;
        SetUi(() =>
        {
            if (handoff.DividerItem is { Status: AgentSwitchDividerStatus.Pending } divider)
            {
                divider.Status = AgentSwitchDividerStatus.Delivered;
            }
            NotifyPendingHandoffChanged();
        });
        return handoff;
    }

    /// <summary>Restores a consumed handoff if the prompt failed before producing any assistant output.</summary>
    private void RestorePendingHandoffOnFailure(PendingSessionHandoff? handoff, AssistantTurnItem assistantTurn)
    {
        if (handoff is null) return;
        // Only restore if the new agent did not already produce a reply or tool calls.
        if (!string.IsNullOrWhiteSpace(assistantTurn.MarkdownText) || assistantTurn.ToolCalls.Count > 0)
        {
            return;
        }
        _pendingHandoff = handoff;
        SetUi(() =>
        {
            if (handoff.DividerItem is { Status: AgentSwitchDividerStatus.Delivered } divider)
            {
                divider.Status = AgentSwitchDividerStatus.Pending;
            }
            NotifyPendingHandoffChanged();
        });
    }

    /// <summary>
    /// Intercepts <c>/switch &lt;agent&gt;</c> or <c>/agent &lt;agent&gt;</c> typed directly in the composer
    /// (supporting optional <c>--clean</c> / <c>--fresh</c> flags).
    /// </summary>
    private bool TryParseSlashSwitchCommand(string text, out string? targetQuery, out bool carryContext)
    {
        targetQuery = null;
        carryContext = SwitchCarryContext;
        if (string.IsNullOrWhiteSpace(text)) return false;

        var trimmed = text.Trim();
        string? rest = null;
        if (trimmed.Equals("/switch", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("/agent", StringComparison.OrdinalIgnoreCase))
        {
            rest = "";
        }
        else if (trimmed.StartsWith("/switch ", StringComparison.OrdinalIgnoreCase))
        {
            rest = trimmed[8..].Trim();
        }
        else if (trimmed.StartsWith("/agent ", StringComparison.OrdinalIgnoreCase))
        {
            rest = trimmed[7..].Trim();
        }
        else
        {
            return false;
        }

        if (string.IsNullOrEmpty(rest))
        {
            targetQuery = null;
            return true;
        }

        var parts = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        List<string> queryTokens = [with(capacity: parts.Length)];
        foreach (var part in parts)
        {
            if (part.Equals("--clean", StringComparison.OrdinalIgnoreCase)
                || part.Equals("--fresh", StringComparison.OrdinalIgnoreCase)
                || part.Equals("--no-context", StringComparison.OrdinalIgnoreCase))
            {
                carryContext = false;
            }
            else if (part.Equals("--context", StringComparison.OrdinalIgnoreCase)
                || part.Equals("--handoff", StringComparison.OrdinalIgnoreCase))
            {
                carryContext = true;
            }
            else
            {
                queryTokens.Add(part);
            }
        }
        targetQuery = queryTokens.Count > 0 ? string.Join(' ', queryTokens) : null;
        return true;
    }

    private async Task<bool> TryExecuteSlashSwitchAsync(string text)
    {
        if (!TryParseSlashSwitchCommand(text, out var query, out var carryContext))
        {
            return false;
        }
        if (string.IsNullOrWhiteSpace(query))
        {
            SetUi(() => IsAgentPickerOpen = true);
            return true;
        }

        RefreshSwitchableAgents();
        var match = _allSwitchableAgents.FirstOrDefault(a =>
                string.Equals(a.AgentId, query, StringComparison.OrdinalIgnoreCase))
            ?? _allSwitchableAgents.FirstOrDefault(a =>
                string.Equals(a.AgentName, query, StringComparison.OrdinalIgnoreCase))
            ?? _allSwitchableAgents.FirstOrDefault(a =>
                a.AgentId.Contains(query, StringComparison.OrdinalIgnoreCase)
                || a.AgentName.Contains(query, StringComparison.OrdinalIgnoreCase));

        if (match is null)
        {
            SetUi(() =>
            {
                ErrorBanner = AppLangResources.Format(AppLangResourceKind.AgentGuiSwitchNotFound, query);
                OnPropertyChanged(nameof(HasErrorBanner));
            });
            return true;
        }

        await SwitchAgentByIdAsync(match.AgentId, carryContext);
        return true;
    }

    private string? BuildActiveCollabHandoffSummary()
    {
        if (_collab is null) return null;
        var sb = new StringBuilder();
        if (CollabParentNode is { } parent)
        {
            sb.AppendLine($"- Delegated by parent session: {parent.Label}");
        }
        foreach (var node in CollabTrayItems)
        {
            sb.AppendLine($"- Active collaboration peer/child: {node.Label}");
        }
        return sb.Length > 0 ? sb.ToString().TrimEnd() : null;
    }

    private static async Task<string?> TryReadShortGitStatusAsync(string workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory) || !Directory.Exists(workingDirectory))
        {
            return null;
        }
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "git",
                    WorkingDirectory = workingDirectory,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                },
            };
            process.StartInfo.ArgumentList.Add("status");
            process.StartInfo.ArgumentList.Add("--short");
            if (!process.Start()) return null;

            var output = await process.StandardOutput.ReadToEndAsync(cts.Token).ConfigureAwait(false);
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            if (process.ExitCode != 0 || string.IsNullOrWhiteSpace(output)) return null;
            return output.Trim();
        }
        catch
        {
            return null;
        }
    }
}
