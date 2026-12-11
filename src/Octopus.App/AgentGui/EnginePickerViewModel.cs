using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Agents;
using Octopus.Agents.Engine;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Shell;
using Octopus.Core.Agents;
using TKCode.Arc.Icons.Lucide;

namespace Octopus.App.AgentGui;

/// <summary>What the unified engine picker needs from the conversation it sits in.</summary>
public interface IEngineSessionHost : INotifyPropertyChanged
{
    AgentComposerCapabilities Composer { get; }
    string AgentId { get; }
    string AgentName { get; }

    /// <summary>The backend the live session runs on, normalized (empty for the agent's own default login).</summary>
    string CurrentBackendRef { get; }
    string? CurrentBackendLabel { get; }
    bool IsTurnActive { get; }
    bool IsSwitchingAgent { get; }
    bool HasConversation { get; }
    bool HasPendingHandoff { get; }
    bool SwitchCarryContext { get; set; }

    /// <summary>True while the picker was opened to browse agents (keyboard shortcut or <c>/switch</c>); the rail takes focus.</summary>
    bool IsAgentPickerOpen { get; set; }

    EngineContext CreateEngineContext();
    Task<bool> CommitEngineAsync(string agentId, SessionEngineTarget target);
    void StopTurn();
}

/// <summary>One agent on the picker's left rail.</summary>
public sealed partial class EnginePickerAgentItem(string id, string name, string? subtitle, bool isRunning, bool wasInSession, Action<string> select)
    : ObservableObject
{
    public string Id { get; } = id;
    public string Name { get; } = name;
    public string? Subtitle { get; } = subtitle;
    public bool IsRunning { get; } = isRunning;
    public bool WasInSession { get; } = wasInSession;
    public string Tooltip => string.IsNullOrWhiteSpace(Subtitle) ? Name : $"{Name} · {Subtitle}";

    [ObservableProperty] public partial bool IsPreview { get; set; }

    [RelayCommand]
    private void Select() => select(Id);
}

/// <summary>One account / provider in the picker's floating backend list.</summary>
public sealed partial class EnginePickerBackendItem(
    string backendRef,
    string label,
    string? meta,
    Action<string> select,
    EngineBackendKind kind = EngineBackendKind.Provider) : ObservableObject
{
    public string BackendRef { get; } = backendRef;
    public string Label { get; } = label;
    public string? Meta { get; } = meta;
    public EngineBackendKind Kind { get; } = kind;
    public bool HasMeta => !string.IsNullOrWhiteSpace(Meta);
    public LucideIconKind Icon => Kind switch
    {
        EngineBackendKind.Account => LucideIconKind.UserRound,
        EngineBackendKind.Tunnel => LucideIconKind.Zap,
        _ => LucideIconKind.Plug,
    };

    [ObservableProperty] public partial bool IsSelected { get; set; }

    [RelayCommand]
    private void Select() => select(BackendRef);
}

/// <summary>A model of another agent or provider found by the picker's search.</summary>
public sealed partial class EnginePickerHitItem(
    string agentId,
    string agentName,
    string? backendRef,
    string? backendLabel,
    string modelId,
    string modelLabel,
    string? iconKey,
    Func<EnginePickerHitItem, Task> select) : ObservableObject
{
    public string AgentId { get; } = agentId;
    public string AgentName { get; } = agentName;
    public string? BackendRef { get; } = backendRef;
    public string? BackendLabel { get; } = backendLabel;
    public string ModelId { get; } = modelId;
    public string ModelLabel { get; } = modelLabel;
    public string? IconKey { get; } = iconKey;
    public bool HasBackendLabel => !string.IsNullOrWhiteSpace(BackendLabel);

    [RelayCommand]
    private Task SelectAsync() => select(this);
}

/// <summary>
/// The unified engine picker: one popover that browses agents (left rail), the provider of the previewed agent and its
/// models, plus a reasoning-effort slider. Browsing only changes the preview; nothing restarts until a model (or the
/// apply button) is chosen, and then the whole (agent, backend, model, effort) tuple is applied in one step.
/// </summary>
public sealed partial class EnginePickerViewModel : ObservableObject, IDisposable
{
    private const int MaxHits = 40;

    private readonly IEngineCatalog _catalog;
    private readonly IAgentCatalog _agents;
    private readonly IEngineSessionHost _host;
    private readonly ObservableCollection<ComposerChoiceItem> _previewVisible = [];
    private readonly ObservableCollection<ComposerChoiceItem> _favoritesVisible = [];
    private readonly List<EngineModel> _previewModels = [];
    private AgentComposerCapabilities _composer;
    private CancellationTokenSource? _discoverCts;
    private IReadOnlyList<EngineEffort> _previewEfforts = [];
    private string? _previewEffortId;
    private string _previewQuery = "";
    private int _previewHighlight = -1;
    private bool _disposed;

    public EnginePickerViewModel(IEngineCatalog catalog, IAgentCatalog agents, IEngineSessionHost host)
    {
        _catalog = catalog;
        _agents = agents;
        _host = host;
        _composer = host.Composer;
        PreviewAgentId = host.AgentId;
        PreviewBackendRef = host.CurrentBackendRef;
        VisibleModels = _composer.FilteredModelChoices;
        host.PropertyChanged += OnHostPropertyChanged;
        _composer.PropertyChanged += OnComposerPropertyChanged;
        _composer.PinnedModelChoices.CollectionChanged += OnPinnedModelsChanged;
    }

    public ObservableCollection<EnginePickerAgentItem> Agents { get; } = [];
    public ObservableCollection<EnginePickerBackendItem> Backends { get; } = [];
    public ObservableCollection<EnginePickerHitItem> Hits { get; } = [];

    public AgentComposerCapabilities Composer => _composer;
    public string PreviewAgentId { get; private set; }
    public string PreviewBackendRef { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOpenSubOverlay))]
    public partial bool IsProviderListOpen { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOpenSubOverlay))]
    public partial bool IsPermissionsPopupOpen { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOpenSubOverlay))]
    public partial bool IsModeListOpen { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOpenSubOverlay))]
    public partial bool IsCustomOptionsOpen { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowNoModels), nameof(NoModelsText), nameof(ShowPreviewHeader), nameof(ShowApplyBar))]
    public partial bool IsFavoritesMode { get; set; }

    [ObservableProperty] public partial bool IsRefreshing { get; private set; }
    [ObservableProperty] public partial EngineBackendSwitch BackendSwitch { get; private set; }
    [ObservableProperty] public partial string PreviewAgentName { get; private set; } = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewBackendDisplay), nameof(HasCustomBackend))]
    public partial string PreviewBackendLabel { get; private set; } = "";

    [ObservableProperty]
    public partial LucideIconKind PreviewBackendIcon { get; private set; } = LucideIconKind.Plug;

    [ObservableProperty]
    public partial string BackendSectionLabel { get; private set; } = AppLangResources.Get(AppLangResourceKind.EnginePickerProvider);

    // Either the live composer list (previewing the running engine) or the catalog list of another one.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowNoModels))]
    public partial IEnumerable<ComposerChoiceItem> VisibleModels { get; private set; } = [];

    public bool IsOpen
    {
        get => _composer.IsModelPickerOpen;
        set => _composer.IsModelPickerOpen = value;
    }

    /// <summary>The provider button's text: the chosen provider or account, else the default login.</summary>
    public string PreviewBackendDisplay => string.IsNullOrWhiteSpace(PreviewBackendLabel)
        ? AppLangResources.Get(Context.IsRemoteHost ? AppLangResourceKind.EnginePickerFollowGlobal : AppLangResourceKind.EnginePickerProviderDefault)
        : PreviewBackendLabel;

    public bool HasCustomBackend => !string.IsNullOrWhiteSpace(PreviewBackendLabel);

    public bool ShowAgentRail => Agents.Count > 1;
    public bool ShowProviderBar => BackendSwitch == EngineBackendSwitch.Available;
    public bool ShowProviderLock => BackendSwitch == EngineBackendSwitch.LockedByTeam;
    public bool HasHits => Hits.Count > 0;
    public bool HasQuery => SearchQuery.Trim().Length > 0;
    public bool FocusRail => _host.IsAgentPickerOpen;
    public bool HasOpenSubOverlay => IsPermissionsPopupOpen || IsModeListOpen || IsProviderListOpen || IsCustomOptionsOpen;
    public bool ShowPreviewHeader => !IsPreviewCurrentAgent && !IsFavoritesMode;
    public bool ShowFooterBar =>
        _composer.ShowFastToggle
        || _composer.ShowModeSelector
        || _composer.ShowThinkingToggle
        || _composer.ShowCustomOptionsButton
        || _composer.ShowPermissionSelector
        || ShowProviderBar
        || ShowProviderLock;

    public bool IsPreviewCurrentAgent => string.Equals(PreviewAgentId, _host.AgentId, StringComparison.OrdinalIgnoreCase);

    public bool IsPreviewCurrentEngine => IsPreviewCurrentAgent && SessionBackend.Same(PreviewBackendRef, _host.CurrentBackendRef);

    public bool ShowNoModels => IsFavoritesMode
        ? _favoritesVisible.Count == 0 && !HasHits
        : !IsPreviewCurrentEngine
            ? _previewVisible.Count == 0 && !HasHits
            : !_composer.ShowModelSelector || (_composer.ModelChoices.Count == 0 && !_composer.CanUseCustomModelQuery);

    public string NoModelsText => AppLangResources.Get(
        IsFavoritesMode ? AppLangResourceKind.EnginePickerNoFavorites : AppLangResourceKind.EnginePickerNoModels);

    public bool ShowApplyBar => !IsFavoritesMode && !IsPreviewCurrentEngine && !HasQuery;
    public string ApplyLabel => AppLangResources.Format(AppLangResourceKind.EnginePickerSwitchTo, PreviewDisplayName);
    public string PreviewDisplayName => string.IsNullOrWhiteSpace(PreviewBackendLabelOrNull) ? PreviewAgentName : $"{PreviewAgentName} · {PreviewBackendLabelOrNull}";

    /// <summary>Engines other than the running one cannot be applied while a turn streams or another switch is in flight.</summary>
    public bool CanCommit => !_host.IsTurnActive && !_host.IsSwitchingAgent;

    public bool ShowActiveRunGuard => _host.IsTurnActive && !IsPreviewCurrentEngine;
    public bool ShowCarryContext => _host.HasConversation && !IsPreviewCurrentEngine;
    public bool HasPendingHandoff => _host.HasPendingHandoff;
    public bool IsSwitching => _host.IsSwitchingAgent;

    public bool CarryContext
    {
        get => _host.SwitchCarryContext;
        set
        {
            if (_host.SwitchCarryContext == value) return;
            _host.SwitchCarryContext = value;
            OnPropertyChanged();
        }
    }

    public string AgentId => _host.AgentId;
    public string AgentName => _host.AgentName;

    public string TriggerTooltip
    {
        get
        {
            List<string> parts = [_host.AgentName];
            if (!string.IsNullOrWhiteSpace(_host.CurrentBackendLabel)) parts.Add(_host.CurrentBackendLabel);
            if (_composer.ShowModelSelector) parts.Add(_composer.SelectedModelLabel);
            if (_composer.ShowEffortSelector) parts.Add(_composer.SelectedEffortLabel);
            return string.Join(" · ", parts);
        }
    }

    public string? RunningBackendLabel => _host.CurrentBackendLabel;
    public bool HasRunningBackend => !string.IsNullOrWhiteSpace(_host.CurrentBackendLabel);

    // The effort section follows the running engine through the composer, and a local preview for any other.
    public bool ShowEffort => IsPreviewCurrentEngine ? _composer.ShowEffortSelector : _previewEfforts.Count > 1;
    public bool ShowInlineRowEffort => ShowEffort && EffortLabels.Count > 1;

    public string EffortHeaderModelLabel => IsPreviewCurrentEngine
        ? _composer.SelectedModelLabel
        : _previewModels.FirstOrDefault(m => string.Equals(m.Id, _composer.SelectedModelId, StringComparison.OrdinalIgnoreCase))?.Label
            ?? _previewModels.FirstOrDefault()?.Label
            ?? PreviewAgentName;

    public string? EffortHeaderIconKey
    {
        get
        {
            if (IsPreviewCurrentEngine) return _composer.SelectedModelIconKey;
            var model = _previewModels.FirstOrDefault(m => string.Equals(m.Id, _composer.SelectedModelId, StringComparison.OrdinalIgnoreCase))
                ?? _previewModels.FirstOrDefault();
            return model is not null
                ? ModelIcons.KeyFor(model.Id, model.Label, model.Note, PreviewAgentId)
                : ModelIcons.KeyFor(null, null, null, PreviewAgentId);
        }
    }

    public IReadOnlyList<string> EffortLabels => IsPreviewCurrentEngine
        ? _composer.EffortStepLabels
        : [.. _previewEfforts.Select(e => e.Label)];

    public int EffortIndex
    {
        get
        {
            if (IsPreviewCurrentEngine) return _composer.SelectedEffortIndex;
            var index = _previewEfforts.ToList().FindIndex(e => string.Equals(e.Id, _previewEffortId, StringComparison.OrdinalIgnoreCase));
            return index >= 0 ? index : DefaultPreviewEffortIndex();
        }
        set
        {
            if (IsPreviewCurrentEngine)
            {
                _composer.SelectedEffortIndex = value;
                return;
            }
            if (_previewEfforts.Count == 0) return;
            _previewEffortId = _previewEfforts[Math.Clamp(value, 0, _previewEfforts.Count - 1)].Id;
            OnPropertyChanged();
            OnPropertyChanged(nameof(EffortLabel));
        }
    }

    public string EffortLabel => IsPreviewCurrentEngine
        ? _composer.SelectedEffortLabel
        : _previewEfforts.Count == 0 ? "" : _previewEfforts[Math.Clamp(EffortIndex, 0, _previewEfforts.Count - 1)].Label;

    public string SearchQuery
    {
        get => IsPreviewCurrentEngine ? _composer.ModelSearchQuery : _previewQuery;
        set
        {
            value ??= "";
            if (IsPreviewCurrentEngine)
            {
                _composer.ModelSearchQuery = value;
            }
            else if (!string.Equals(_previewQuery, value, StringComparison.Ordinal))
            {
                _previewQuery = value;
                ApplyPreviewFilter();
            }
            OnSearchChanged();
        }
    }

    private string? PreviewBackendLabelOrNull => IsPreviewCurrentEngine
        ? _host.CurrentBackendLabel
        : string.IsNullOrWhiteSpace(PreviewBackendLabel) ? null : PreviewBackendLabel;

    private EngineContext Context => _host.CreateEngineContext();

    /// <summary>Starts a fresh preview of the running engine; called every time the popover opens.</summary>
    public void ResetPreview()
    {
        CancelDiscovery();
        PreviewAgentId = _host.AgentId;
        PreviewBackendRef = _host.CurrentBackendRef;
        IsFavoritesMode = false;
        IsProviderListOpen = false;
        IsPermissionsPopupOpen = false;
        IsModeListOpen = false;
        IsCustomOptionsOpen = false;
        _composer.HoveredPermissionId = null;
        _previewQuery = "";
        _previewEffortId = null;
        RebuildAgents();
        RebuildPreview();
        OnSearchChanged();
    }

    /// <summary>Moves the previewed agent, as the top icon bar does.</summary>
    public void PreviewAgent(string agentId)
    {
        var wasFavorites = IsFavoritesMode;
        IsFavoritesMode = false;
        CloseSubOverlays();
        if (!wasFavorites && string.Equals(agentId, PreviewAgentId, StringComparison.OrdinalIgnoreCase)) return;
        PreviewAgentId = agentId;
        PreviewBackendRef = IsPreviewCurrentAgent ? _host.CurrentBackendRef : "";
        _previewQuery = "";
        _previewEffortId = null;
        RebuildPreview();
        OnSearchChanged();
    }

    public void PreviewBackend(string backendRef)
    {
        CloseSubOverlays();
        if (SessionBackend.Same(backendRef, PreviewBackendRef)) return;
        PreviewBackendRef = backendRef;
        _previewQuery = "";
        _previewEffortId = null;
        RebuildPreview();
        OnSearchChanged();
    }

    [RelayCommand]
    private void ToggleFavorites()
    {
        CloseSubOverlays();
        IsFavoritesMode = !IsFavoritesMode;
        SyncAgentTileSelection();
        if (IsFavoritesMode)
        {
            RebuildFavoritesVisible();
            VisibleModels = _favoritesVisible;
        }
        else
        {
            VisibleModels = IsPreviewCurrentEngine ? _composer.FilteredModelChoices : _previewVisible;
        }
        OnPropertyChanged(nameof(ShowNoModels));
    }

    [RelayCommand]
    private void ToggleProviderList()
    {
        if (!ShowProviderBar) return;
        var next = !IsProviderListOpen;
        CloseSubOverlays();
        IsProviderListOpen = next;
    }

    [RelayCommand]
    private void TogglePermissionsPopup()
    {
        if (!_composer.ShowPermissionSelector) return;
        var next = !IsPermissionsPopupOpen;
        CloseSubOverlays();
        IsPermissionsPopupOpen = next;
    }

    [RelayCommand]
    private void ToggleModeList()
    {
        if (!_composer.ShowModeSelector) return;
        var next = !IsModeListOpen;
        CloseSubOverlays();
        IsModeListOpen = next;
    }

    [RelayCommand]
    private void ToggleCustomOptions()
    {
        if (!_composer.ShowCustomOptionsButton) return;
        var next = !IsCustomOptionsOpen;
        CloseSubOverlays();
        IsCustomOptionsOpen = next;
    }

    [RelayCommand]
    private void CloseSubOverlaysCommandAction() => CloseSubOverlays();

    /// <summary>Closes any open sub-overlay (permissions, mode, provider, or custom options) and returns true if one was open.</summary>
    public bool CloseSubOverlays()
    {
        var hadAny = HasOpenSubOverlay;
        IsPermissionsPopupOpen = false;
        IsModeListOpen = false;
        IsProviderListOpen = false;
        IsCustomOptionsOpen = false;
        _composer.HoveredPermissionId = null;
        return hadAny;
    }

    /// <summary>Selects a permission mode from the floating Permissions overlay and folds the overlay while keeping the picker open.</summary>
    public void SelectPermissionFromOverlay(string id)
    {
        _composer.SelectedPermissionId = id;
        IsPermissionsPopupOpen = false;
        _composer.HoveredPermissionId = null;
    }

    /// <summary>Selects a mode from the footer Mode overlay and folds the overlay while keeping the picker open.</summary>
    public void SelectModeFromOverlay(string id)
    {
        _composer.SelectedModeId = id;
        IsModeListOpen = false;
    }

    [RelayCommand]
    private void OpenProviderSettings()
    {
        CloseSubOverlays();
        IsOpen = false;
        AppHost.TryGetExisting<ISettingsNavigator>()?.OpenSettings("providers");
    }

    /// <summary>Selects a model and its reasoning effort in one click from the row hover effort bars.</summary>
    public Task CommitModelWithEffortAsync(string modelId, int effortIndex)
    {
        if (string.IsNullOrWhiteSpace(modelId)) return Task.CompletedTask;
        if (IsPreviewCurrentEngine || IsFavoritesMode)
        {
            _composer.SelectModelWithEffort(modelId, effortIndex);
            return Task.CompletedTask;
        }
        if (_previewEfforts.Count > 0)
        {
            _previewEffortId = _previewEfforts[Math.Clamp(effortIndex, 0, _previewEfforts.Count - 1)].Id;
            NotifyEffort();
        }
        return CommitAsync(PreviewAgentId, PreviewBackendRef, modelId);
    }

    [RelayCommand]
    private void StopTurn() => _host.StopTurn();

    /// <summary>Applies the previewed engine as it stands: its matching model, or the agent's own default.</summary>
    [RelayCommand]
    private Task ApplyPreviewAsync() => CommitAsync(PreviewAgentId, PreviewBackendRef, PickApplyModel());

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (IsRefreshing || _agents.Find(PreviewAgentId) is not { } definition) return;
        IsRefreshing = true;
        try
        {
            var models = await _catalog.DiscoverModelsAsync(definition, PreviewBackendRef, Context, refresh: true, CancellationToken.None);
            if (_disposed) return;
            if (IsPreviewCurrentEngine)
            {
                _composer.MergeSupplementalModels([.. models.Select(m => new AgentOption { Id = m.Id, Label = m.Label, Note = m.Note })]);
            }
            else
            {
                ReplacePreviewModels(models);
            }
        }
        finally
        {
            IsRefreshing = false;
        }
    }

    /// <summary>Moves the keyboard highlight through the visible models.</summary>
    public bool MoveHighlight(int delta)
    {
        if (IsPreviewCurrentEngine && !IsFavoritesMode) return _composer.MoveModelHighlight(delta);
        var list = IsFavoritesMode ? _favoritesVisible : _previewVisible;
        if (list.Count == 0 || delta == 0) return false;
        _previewHighlight = (_previewHighlight + Math.Sign(delta) + list.Count) % list.Count;
        for (var i = 0; i < list.Count; i++)
        {
            list[i].IsKeyboardFocused = i == _previewHighlight;
        }
        return true;
    }

    /// <summary>Enter in the search box: commits the highlighted model, or the only/best match.</summary>
    public bool CommitHighlighted()
    {
        if (IsPreviewCurrentEngine && !IsFavoritesMode) return _composer.CommitHighlightedOrSearchModel();
        var list = IsFavoritesMode ? _favoritesVisible : _previewVisible;
        var target = _previewHighlight >= 0 && _previewHighlight < list.Count
            ? list[_previewHighlight]
            : list.FirstOrDefault();
        if (target is null) return false;
        target.SelectCommand.Execute(null);
        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelDiscovery();
        _host.PropertyChanged -= OnHostPropertyChanged;
        _composer.PropertyChanged -= OnComposerPropertyChanged;
        _composer.PinnedModelChoices.CollectionChanged -= OnPinnedModelsChanged;
    }

    private void OnPinnedModelsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (IsFavoritesMode)
        {
            RebuildFavoritesVisible();
        }
    }

    private void OnHostPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(IEngineSessionHost.Composer):
                _composer.PropertyChanged -= OnComposerPropertyChanged;
                _composer.PinnedModelChoices.CollectionChanged -= OnPinnedModelsChanged;
                _composer = _host.Composer;
                _composer.PropertyChanged += OnComposerPropertyChanged;
                _composer.PinnedModelChoices.CollectionChanged += OnPinnedModelsChanged;
                VisibleModels = IsFavoritesMode
                    ? _favoritesVisible
                    : IsPreviewCurrentEngine ? _composer.FilteredModelChoices : _previewVisible;
                OnPropertyChanged(nameof(Composer));
                OnPropertyChanged(nameof(IsOpen));
                OnPropertyChanged(nameof(ShowFooterBar));
                NotifyEffort();
                break;
            case nameof(IEngineSessionHost.AgentId):
            case nameof(IEngineSessionHost.AgentName):
            case nameof(IEngineSessionHost.CurrentBackendLabel):
                if (!IsOpen) ResetPreview();
                OnPropertyChanged(nameof(AgentId));
                OnPropertyChanged(nameof(AgentName));
                OnPropertyChanged(nameof(RunningBackendLabel));
                OnPropertyChanged(nameof(HasRunningBackend));
                OnPropertyChanged(nameof(TriggerTooltip));
                break;
            case nameof(IEngineSessionHost.SwitchCarryContext):
                OnPropertyChanged(nameof(CarryContext));
                break;
            case nameof(IEngineSessionHost.IsAgentPickerOpen):
                OnPropertyChanged(nameof(FocusRail));
                break;
            case nameof(IEngineSessionHost.IsTurnActive):
            case nameof(IEngineSessionHost.IsSwitchingAgent):
                OnPropertyChanged(nameof(CanCommit));
                OnPropertyChanged(nameof(ShowActiveRunGuard));
                OnPropertyChanged(nameof(IsSwitching));
                break;
            case nameof(IEngineSessionHost.HasPendingHandoff):
                OnPropertyChanged(nameof(HasPendingHandoff));
                break;
        }
    }

    private void OnComposerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        OnPropertyChanged(nameof(TriggerTooltip));
        switch (e.PropertyName)
        {
            case nameof(AgentComposerCapabilities.IsModelPickerOpen):
                OnPropertyChanged(nameof(IsOpen));
                if (_composer.IsModelPickerOpen)
                {
                    ResetPreview();
                }
                else
                {
                    CancelDiscovery();
                    IsFavoritesMode = false;
                    CloseSubOverlays();
                    _previewQuery = "";
                    if (_host.IsAgentPickerOpen) _host.IsAgentPickerOpen = false;
                    OnSearchChanged();
                }
                break;
            case nameof(AgentComposerCapabilities.ModelSearchQuery):
                if (IsFavoritesMode) RebuildFavoritesVisible();
                if (IsPreviewCurrentEngine) OnSearchChanged();
                break;
            case nameof(AgentComposerCapabilities.ShowModelSelector):
            case nameof(AgentComposerCapabilities.HasFilteredModels):
            case nameof(AgentComposerCapabilities.ShowNoModelMatches):
                OnPropertyChanged(nameof(ShowNoModels));
                break;
            case nameof(AgentComposerCapabilities.SelectedModelId):
            case nameof(AgentComposerCapabilities.SelectedModelLabel):
            case nameof(AgentComposerCapabilities.SelectedModelIconKey):
                OnPropertyChanged(nameof(EffortHeaderModelLabel));
                OnPropertyChanged(nameof(EffortHeaderIconKey));
                break;
            case nameof(AgentComposerCapabilities.ShowFastToggle):
            case nameof(AgentComposerCapabilities.ShowModeSelector):
            case nameof(AgentComposerCapabilities.ShowThinkingToggle):
            case nameof(AgentComposerCapabilities.ShowCustomOptionsButton):
            case nameof(AgentComposerCapabilities.ShowPermissionSelector):
                OnPropertyChanged(nameof(ShowFooterBar));
                break;
            case nameof(AgentComposerCapabilities.ShowEffortSelector):
            case nameof(AgentComposerCapabilities.SelectedEffortId):
            case nameof(AgentComposerCapabilities.SelectedEffortLabel):
                NotifyEffort();
                break;
        }
    }

    private void RebuildAgents()
    {
        Agents.Clear();
        foreach (var agent in _catalog.ListAgents(Context))
        {
            Agents.Add(new EnginePickerAgentItem(agent.Id, agent.Name, agent.Subtitle, agent.IsCurrent, agent.WasInSession, PreviewAgent)
            {
                IsPreview = string.Equals(agent.Id, PreviewAgentId, StringComparison.OrdinalIgnoreCase),
            });
        }
        OnPropertyChanged(nameof(ShowAgentRail));
    }

    private void SyncAgentTileSelection()
    {
        foreach (var item in Agents)
        {
            item.IsPreview = !IsFavoritesMode && string.Equals(item.Id, PreviewAgentId, StringComparison.OrdinalIgnoreCase);
        }
    }

    private void RebuildFavoritesVisible()
    {
        _favoritesVisible.Clear();
        var query = SearchQuery.Trim();
        foreach (var item in _composer.PinnedModelChoices)
        {
            if (query.Length == 0
                || item.Label.Contains(query, StringComparison.OrdinalIgnoreCase)
                || item.Id.Contains(query, StringComparison.OrdinalIgnoreCase)
                || (item.ProviderTag?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false))
            {
                _favoritesVisible.Add(item);
            }
        }
        OnPropertyChanged(nameof(ShowNoModels));
    }

    private void RebuildPreview()
    {
        SyncAgentTileSelection();

        var definition = _agents.Find(PreviewAgentId);
        PreviewAgentName = definition?.Name ?? PreviewAgentId;
        RebuildBackends(definition);
        RebuildModels(definition);
        RebuildEfforts(definition);
        NotifyPreviewChanged();
    }

    private void RebuildBackends(AgentDefinition? definition)
    {
        Backends.Clear();
        BackendSwitch = definition is null ? EngineBackendSwitch.Unavailable : _catalog.GetBackendSwitch(definition, Context);
        PreviewBackendLabel = "";
        if (definition is null || BackendSwitch != EngineBackendSwitch.Available)
        {
            if (BackendSwitch == EngineBackendSwitch.LockedByTeam)
            {
                PreviewBackendLabel = AppLangResources.Get(AppLangResourceKind.EnginePickerProviderLocked);
            }
            OnProviderStateChanged();
            return;
        }

        var remote = Context.IsRemoteHost;
        var accountCount = 0;
        var providerCount = 0;
        var selectedIcon = LucideIconKind.Plug;
        foreach (var backend in _catalog.ListBackends(definition, Context))
        {
            if (backend.Kind == EngineBackendKind.Account) accountCount++;
            else providerCount++;

            var label = backend.IsDefaultChoice
                ? AppLangResources.Get(remote ? AppLangResourceKind.EnginePickerFollowGlobal : AppLangResourceKind.EnginePickerProviderDefault)
                : backend.Label;
            var item = new EnginePickerBackendItem(backend.BackendRef, label, backend.Meta, PreviewBackend, backend.Kind)
            {
                IsSelected = SessionBackend.Same(backend.BackendRef, PreviewBackendRef),
            };
            Backends.Add(item);
            if (item.IsSelected)
            {
                selectedIcon = item.Icon;
                if (!backend.IsDefaultChoice)
                {
                    PreviewBackendLabel = label;
                }
            }
        }
        PreviewBackendIcon = selectedIcon;
        BackendSectionLabel = (accountCount >= 2, providerCount > 0) switch
        {
            (true, true) => AppLangResources.Get(AppLangResourceKind.EnginePickerAccountsAndProviders),
            (true, false) => AppLangResources.Get(AppLangResourceKind.EnginePickerAccount),
            _ => AppLangResources.Get(AppLangResourceKind.EnginePickerProvider),
        };
        OnProviderStateChanged();
    }

    private void RebuildModels(AgentDefinition? definition)
    {
        CancelDiscovery();
        _previewModels.Clear();
        _previewVisible.Clear();
        _previewHighlight = -1;
        if (IsPreviewCurrentEngine)
        {
            VisibleModels = _composer.FilteredModelChoices;
            return;
        }

        VisibleModels = _previewVisible;
        if (definition is null) return;
        _previewModels.AddRange(_catalog.ListModels(definition, PreviewBackendRef, Context));
        ApplyPreviewFilter();

        // Native agents can report more models than the catalog knows; fetch them without blocking the popover.
        if (definition.Capabilities.Model?.Discover is not null
            && !AgentBackendRefs.TryParseProvider(PreviewBackendRef, out _)
            && !AgentBackendRefs.TryParseTunnel(PreviewBackendRef, out _))
        {
            _ = DiscoverPreviewAsync(definition, PreviewBackendRef);
        }
    }

    private async Task DiscoverPreviewAsync(AgentDefinition definition, string backendRef)
    {
        var cts = new CancellationTokenSource();
        _discoverCts = cts;
        try
        {
            var models = await _catalog.DiscoverModelsAsync(definition, backendRef, Context, refresh: false, cts.Token);
            Dispatcher.UIThread.Post(() =>
            {
                if (_disposed || cts.IsCancellationRequested || !ReferenceEquals(_discoverCts, cts)) return;
                ReplacePreviewModels(models);
            });
        }
        catch (OperationCanceledException)
        {
            // The preview moved on; nothing to apply.
        }
    }

    private void ReplacePreviewModels(IReadOnlyList<EngineModel> models)
    {
        if (IsPreviewCurrentEngine || models.Count == 0) return;
        _previewModels.Clear();
        _previewModels.AddRange(models);
        ApplyPreviewFilter();
    }

    private void CancelDiscovery()
    {
        var cts = Interlocked.Exchange(ref _discoverCts, null);
        if (cts is null) return;
        cts.Cancel();
        cts.Dispose();
    }

    private void ApplyPreviewFilter()
    {
        _previewVisible.Clear();
        _previewHighlight = -1;
        var definition = _agents.Find(PreviewAgentId);
        var words = _previewQuery.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var model in _previewModels)
        {
            var haystack = $"{model.Label} {model.Id} {model.Note} {model.ProviderName}";
            if (!words.All(w => haystack.Contains(w, StringComparison.OrdinalIgnoreCase))) continue;
            _previewVisible.Add(new ComposerChoiceItem(
                model.Id,
                model.Label,
                id => _ = CommitAsync(PreviewAgentId, PreviewBackendRef, id),
                description: model.Note,
                modelIconKey: ModelIcons.KeyFor(model.Id, model.Label, model.Note, definition?.Id),
                providerTag: model.ProviderName));
        }
        OnPropertyChanged(nameof(ShowNoModels));
    }

    private void RebuildEfforts(AgentDefinition? definition)
    {
        _previewEfforts = definition is null || IsPreviewCurrentEngine
            ? []
            : _catalog.ListEfforts(definition, PreviewBackendRef, null, Context);
    }

    private int DefaultPreviewEffortIndex()
    {
        var medium = _previewEfforts.ToList().FindIndex(e => string.Equals(e.Id, "medium", StringComparison.OrdinalIgnoreCase));
        return medium >= 0 ? medium : 0;
    }

    private void UpdateHits()
    {
        Hits.Clear();
        var query = SearchQuery.Trim();
        if (query.Length > 0)
        {
            foreach (var hit in _catalog.Search(query, Context, MaxHits))
            {
                // The previewed engine's own matches are already in the main list.
                if (string.Equals(hit.AgentId, PreviewAgentId, StringComparison.OrdinalIgnoreCase)
                    && SessionBackend.Same(hit.BackendRef, PreviewBackendRef))
                {
                    continue;
                }
                Hits.Add(new EnginePickerHitItem(
                    hit.AgentId,
                    hit.AgentName,
                    hit.BackendRef,
                    hit.BackendLabel,
                    hit.Model.Id,
                    hit.Model.Label,
                    ModelIcons.KeyFor(hit.Model.Id, hit.Model.Label, hit.Model.Note, hit.AgentId),
                    item => CommitAsync(item.AgentId, item.BackendRef, item.ModelId)));
            }
        }
        OnPropertyChanged(nameof(HasHits));
        OnPropertyChanged(nameof(ShowNoModels));
    }

    private string? PickApplyModel()
    {
        if (IsPreviewCurrentEngine || _previewModels.Count == 0) return null;
        var current = _host.Composer.SelectedModelId;
        if (!string.IsNullOrWhiteSpace(current)
            && _previewModels.FirstOrDefault(m => string.Equals(m.Id, current, StringComparison.OrdinalIgnoreCase)) is { } same)
        {
            return same.Id;
        }

        // A managed provider's model ids never match the native catalog, so its first model is the sensible default.
        var managed = AgentBackendRefs.TryParseProvider(PreviewBackendRef, out _) || AgentBackendRefs.TryParseTunnel(PreviewBackendRef, out _);
        return managed ? _previewModels[0].Id : null;
    }

    private async Task CommitAsync(string agentId, string? backendRef, string? modelId)
    {
        if (_host.IsTurnActive && !IsSameEngine(agentId, backendRef)) return;

        if (IsSameEngine(agentId, backendRef))
        {
            if (!string.IsNullOrWhiteSpace(modelId))
            {
                _host.Composer.SelectedModelId = modelId;
            }
            IsOpen = false;
            return;
        }
        if (!CanCommit) return;

        // A non-default backend is always an explicit choice; the default one only matters when leaving a provider
        // behind on the same agent. Switching to another agent without a choice keeps its usual resolution.
        var applyBackend = SessionBackend.Normalize(backendRef).Length > 0
            || string.Equals(agentId, _host.AgentId, StringComparison.OrdinalIgnoreCase);
        var effort = ReadCommitEffort(agentId, backendRef);
        IsOpen = false;
        await _host.CommitEngineAsync(agentId, new SessionEngineTarget(backendRef, applyBackend, modelId, effort));
    }

    private string? ReadCommitEffort(string agentId, string? backendRef)
    {
        var onPreview = string.Equals(agentId, PreviewAgentId, StringComparison.OrdinalIgnoreCase)
            && SessionBackend.Same(backendRef, PreviewBackendRef);
        return onPreview && !IsPreviewCurrentEngine && _previewEffortId is not null ? _previewEffortId : null;
    }

    private bool IsSameEngine(string agentId, string? backendRef) =>
        string.Equals(agentId, _host.AgentId, StringComparison.OrdinalIgnoreCase)
        && SessionBackend.Same(backendRef, _host.CurrentBackendRef);

    private void OnSearchChanged()
    {
        if (IsFavoritesMode) RebuildFavoritesVisible();
        OnPropertyChanged(nameof(SearchQuery));
        OnPropertyChanged(nameof(HasQuery));
        OnPropertyChanged(nameof(ShowApplyBar));
        UpdateHits();
    }

    private void OnProviderStateChanged()
    {
        OnPropertyChanged(nameof(ShowProviderBar));
        OnPropertyChanged(nameof(ShowProviderLock));
        OnPropertyChanged(nameof(ShowFooterBar));
    }

    private void NotifyEffort()
    {
        OnPropertyChanged(nameof(ShowEffort));
        OnPropertyChanged(nameof(ShowInlineRowEffort));
        OnPropertyChanged(nameof(EffortLabels));
        OnPropertyChanged(nameof(EffortIndex));
        OnPropertyChanged(nameof(EffortLabel));
        OnPropertyChanged(nameof(EffortHeaderModelLabel));
        OnPropertyChanged(nameof(EffortHeaderIconKey));
    }

    private void NotifyPreviewChanged()
    {
        OnPropertyChanged(nameof(IsPreviewCurrentAgent));
        OnPropertyChanged(nameof(IsPreviewCurrentEngine));
        OnPropertyChanged(nameof(ShowPreviewHeader));
        OnPropertyChanged(nameof(SearchQuery));
        OnPropertyChanged(nameof(ShowNoModels));
        OnPropertyChanged(nameof(ShowApplyBar));
        OnPropertyChanged(nameof(ApplyLabel));
        OnPropertyChanged(nameof(PreviewDisplayName));
        OnPropertyChanged(nameof(ShowActiveRunGuard));
        OnPropertyChanged(nameof(ShowCarryContext));
        OnPropertyChanged(nameof(CanCommit));
        OnPropertyChanged(nameof(RunningBackendLabel));
        OnPropertyChanged(nameof(HasRunningBackend));
        OnPropertyChanged(nameof(ShowFooterBar));
        NotifyEffort();
    }
}
