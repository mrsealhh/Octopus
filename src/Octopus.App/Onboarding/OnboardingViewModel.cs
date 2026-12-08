using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Agents;
using Octopus.Agents.Providers;
using Octopus.App.Account;
using Octopus.App.Common;
using Octopus.App.Localization;
using Octopus.App.Remote;
using Octopus.App.Services;
using Octopus.App.Settings;
using Octopus.App.Shell;
using Octopus.App.Shell.Chrome;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Core.Settings;
using Octopus.Platform;
using Octopus.Storage;
using Octopus.Terminal;
using TKCode.Arc;
using TKCode.Arc.Localization;
using OnboardingStep = Octopus.Core.Settings.OnboardingStep;

namespace Octopus.App.Onboarding;

/// <summary>
/// Fullscreen first-run onboarding experience: Welcome &amp; Quick Tour → Workbench Layout (Classic Default vs. Codex) →
/// Local Project → AI Agent (scan or install) → Model Connection (Built-in Sign-In, NextCoWork lower-cost provider, or
/// custom BYOK API provider) → Launch &amp; Quick Shortcuts.
/// Never downloads, installs, signs in or saves secrets without an explicit click; installs go through
/// <see cref="InstallFlow"/>.
/// </summary>
public sealed partial class OnboardingViewModel : ObservableObject, IOnboardingLauncher, IDisposable
{
    private readonly ISettingsStore _settings;
    private readonly IProjectService _projects;
    private readonly IItemOpener _opener;
    private readonly IAgentCatalog _catalog;
    private readonly IAgentScanner _scanner;
    private readonly IFileOpener _fileOpener;
    private readonly ISettingsNavigator _navigator;
    private readonly IAgentInstaller? _installer;
    private readonly IDialogService? _dialogs;
    private readonly ITerminalLaunchPlanner? _launchPlanner;
    private readonly IModelProviderService? _providers;
    private readonly WorkbenchLayoutService? _layout;
    private readonly ICoWorkIntegrationState? _cowork;
    private readonly AccountViewModel? _account;
    private readonly double _baseLeftInset;
    private readonly Dictionary<string, (string? Error, bool NeedsAdmin)> _installState = new(StringComparer.Ordinal);
    private readonly HashSet<string> _installing = new(StringComparer.Ordinal);
    /// <summary>Install plans already found, so rebuilt rows keep their button while the plans are looked up again.</summary>
    private readonly Dictionary<string, AgentInstallPlan?> _plans = new(StringComparer.Ordinal);
    private int _planGeneration;
    private bool _scannedWhileOpen;
    private bool _disposed;

    public OnboardingViewModel(
        ISettingsStore settings,
        IProjectService projects,
        IItemOpener opener,
        IAgentCatalog catalog,
        IAgentScanner scanner,
        IFileOpener fileOpener,
        ISettingsNavigator navigator,
        IAgentInstaller? installer = null,
        IDialogService? dialogs = null,
        ITerminalLaunchPlanner? launchPlanner = null,
        IModelProviderService? providers = null,
        WorkbenchLayoutService? layout = null,
        ICoWorkIntegrationState? cowork = null,
        AccountViewModel? account = null,
        IWindowChrome? chrome = null)
    {
        _settings = settings;
        _projects = projects;
        _opener = opener;
        _catalog = catalog;
        _scanner = scanner;
        _fileOpener = fileOpener;
        _navigator = navigator;
        _installer = installer;
        _dialogs = dialogs;
        _launchPlanner = launchPlanner;
        _providers = providers;
        _layout = layout;
        _cowork = cowork;
        _account = account;
        _baseLeftInset = chrome?.LeftInset ?? 0;
        LeftInset = _baseLeftInset;
        ShowsCaptionButtons = chrome?.ShowsCaptionButtons ?? false;
        IsScanning = scanner.IsScanning;
        SelectedLanguageCode = ResolveCurrentLanguageCode();

        _scanner.Changed += OnScannerChanged;
        _catalog.Changed += OnCatalogChanged;
        _projects.Changed += OnProjectsChanged;
        _providers?.Changed += OnProvidersChanged;
        _cowork?.Changed += OnCoWorkChanged;
        _account?.PropertyChanged += OnAccountPropertyChanged;
        ArcLanguage.Changed += OnLanguageChanged;
    }

    /// <summary>Raised on every step change with direction (+1 forward, -1 backward, 0 initial/direct) for slide motion.</summary>
    public event EventHandler<int>? StepTransitioned;

    // ───────────────────────────── Window Chrome & Preferences ─────────────────────────────

    [ObservableProperty]
    public partial double LeftInset { get; private set; }

    public bool ShowsCaptionButtons { get; }

    public void SetFullScreen(bool isFullScreen) => LeftInset = isFullScreen ? 0 : _baseLeftInset;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChineseSelected), nameof(IsEnglishSelected))]
    public partial string SelectedLanguageCode { get; set; }

    public bool IsChineseSelected => string.Equals(SelectedLanguageCode, LanguageTags.ZhCN.ToString(), StringComparison.OrdinalIgnoreCase);
    public bool IsEnglishSelected => string.Equals(SelectedLanguageCode, LanguageTags.EnUS.ToString(), StringComparison.OrdinalIgnoreCase);

    partial void OnSelectedLanguageCodeChanged(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || !LanguageTag.TryParse(value, out var tag)) return;
        if (ArcLanguage.Current != tag)
        {
            ArcLanguage.Set(tag);
        }
        if (!string.Equals(_settings.Current.Appearance.Language, tag.ToString(), StringComparison.OrdinalIgnoreCase))
        {
            _settings.Update(s => s.Appearance.Language = tag.ToString());
        }
    }

    [RelayCommand]
    private void SelectChinese() => SelectedLanguageCode = LanguageTags.ZhCN.ToString();

    [RelayCommand]
    private void SelectEnglish() => SelectedLanguageCode = LanguageTags.EnUS.ToString();

    // Platform-aware shortcut keycap hints
    public string ShortcutTerminalKeys => OperatingSystem.IsMacOS() ? "⌘ T" : "Ctrl+T";
    public string ShortcutDefaultAgentKeys => OperatingSystem.IsMacOS() ? "⌘ ⌥ T" : "Ctrl+Alt+T";
    public string ShortcutSplitRightKeys => OperatingSystem.IsMacOS() ? "⌘ \\" : "Ctrl+\\";
    public string ShortcutCommandPaletteKeys => OperatingSystem.IsMacOS() ? "⌘ P" : "Ctrl+P";

    // ───────────────────────────── State & Stepper ─────────────────────────────

    [ObservableProperty]
    public partial bool IsOpen { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(IsWelcomeStep),
        nameof(IsWizardStep),
        nameof(IsLayoutStep),
        nameof(IsProjectStep),
        nameof(IsAgentStep),
        nameof(IsBackendStep),
        nameof(IsLaunchStep),
        nameof(CanGoBack),
        nameof(CanGoNext),
        nameof(ShowNextButton),
        nameof(StepperIndex),
        nameof(TopDismissText))]
    public partial OnboardingStep Step { get; private set; } = OnboardingStep.Welcome;

    public bool IsWelcomeStep => Step == OnboardingStep.Welcome;
    public bool IsWizardStep => Step != OnboardingStep.Welcome;
    public bool IsLayoutStep => Step == OnboardingStep.Layout;
    public bool IsProjectStep => Step == OnboardingStep.Project;
    public bool IsAgentStep => Step == OnboardingStep.Agent;
    public bool IsBackendStep => Step == OnboardingStep.Backend;
    public bool IsLaunchStep => Step == OnboardingStep.Launch;

    public bool CanGoBack => Step != OnboardingStep.Welcome;
    public bool ShowNextButton => IsWizardStep && !IsLaunchStep;

    public string TopDismissText => AppLangResources.Get(
        IsWelcomeStep ? AppLangResourceKind.OnboardingSkip : AppLangResourceKind.OnboardingLater);

    /// <summary>Zero-based active index for <see cref="Stepper"/> across the visible wizard steps.</summary>
    public int StepperIndex => Step switch
    {
        OnboardingStep.Layout => 0,
        OnboardingStep.Project => 1,
        OnboardingStep.Agent => 2,
        OnboardingStep.Backend => 3,
        OnboardingStep.Launch => SupportsProviders ? 4 : 3,
        _ => 0,
    };

    public bool CanGoNext => Step switch
    {
        OnboardingStep.Welcome => true,
        OnboardingStep.Layout => true,
        OnboardingStep.Project => SelectedProject is not null,
        OnboardingStep.Agent => SelectedAgent is not null,
        OnboardingStep.Backend => !IsAddingProvider && (!IsNextCoWorkSelected || IsCoWorkReady),
        _ => false,
    };

    // ───────────────────────────── Layout step (Classic Default vs. Codex) ─────────────────────────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsClassicLayoutSelected), nameof(IsCodexLayoutSelected), nameof(SelectedLayoutLabel))]
    public partial string SelectedLayoutPreset { get; private set; } = WorkbenchLayoutPresets.Classic;

    public bool IsClassicLayoutSelected => !IsCodexLayoutSelected;

    public bool IsCodexLayoutSelected =>
        string.Equals(SelectedLayoutPreset, WorkbenchLayoutPresets.Codex, StringComparison.OrdinalIgnoreCase);

    public string SelectedLayoutLabel => AppLangResources.Get(
        IsCodexLayoutSelected
            ? AppLangResourceKind.OnboardingLayoutCodexName
            : AppLangResourceKind.OnboardingLayoutClassicName);

    [RelayCommand]
    private void SelectClassicLayout() => SelectLayout(WorkbenchLayoutPresets.Classic);

    [RelayCommand]
    private void SelectCodexLayout() => SelectLayout(WorkbenchLayoutPresets.Codex);

    private void SelectLayout(string preset)
    {
        var normalized = NormalizeLayoutPreset(preset);
        SelectedLayoutPreset = normalized;
        _layout?.ApplyPreset(normalized);
        Save();
    }

    // ───────────────────────────── Project step ─────────────────────────────

    public ObservableCollection<OnboardingProjectOption> Projects { get; } = [];

    public bool HasProjects => Projects.Count > 0;

    public string ProjectCountText => Projects.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoNext), nameof(ProjectName))]
    public partial string? SelectedProjectId { get; private set; }

    /// <summary>The user added a project on an SSH or remote host, which this guide does not cover.</summary>
    [ObservableProperty]
    public partial bool ShowRemoteProjectNote { get; private set; }

    private Project? SelectedProject => SelectedProjectId is { } id ? LocalProjects().FirstOrDefault(p => p.Id == id) : null;

    public string ProjectName => SelectedProject?.Name ?? "";

    [RelayCommand]
    private async Task AddProjectAsync()
    {
        var project = await _opener.PickAndAddProjectAsync();
        if (_disposed || project is null) return;
        ShowRemoteProjectNote = !IsLocal(project);
        RebuildProjects();
        if (IsLocal(project)) SelectProject(project.Id);
    }

    private void SelectProject(string id)
    {
        SelectedProjectId = id;
        foreach (var option in Projects) option.IsSelected = option.Id == id;
        Save();
    }

    // ───────────────────────────── Agent step ─────────────────────────────

    public ObservableCollection<OnboardingAgentOption> InstalledAgents { get; } = [];

    public ObservableCollection<OnboardingInstallOption> InstallableAgents { get; } = [];

    public bool HasInstalledAgents => InstalledAgents.Count > 0;

    public bool ShowNoAgentsFound => !IsScanning && InstalledAgents.Count == 0;

    public bool HasInstallableAgents => InstallableAgents.Count > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowNoAgentsFound), nameof(AgentScanLoaderStatus), nameof(AgentScanStatusText))]
    public partial bool IsScanning { get; private set; }

    public MorphLoaderStatus AgentScanLoaderStatus => IsScanning ? MorphLoaderStatus.Loading : MorphLoaderStatus.Success;

    public string AgentScanStatusText
    {
        get
        {
            if (IsScanning) return AppLangResources.Get(AppLangResourceKind.OnboardingAgentScanning);
            if (InstalledAgents.Count > 0) return AppLangResources.Format(AppLangResourceKind.OnboardingAgentFoundCount, InstalledAgents.Count);
            return AppLangResources.Get(AppLangResourceKind.OnboardingAgentNoneFound);
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(CanGoNext),
        nameof(AgentName),
        nameof(CanUseGui),
        nameof(MakeDefaultText),
        nameof(BackendTitle),
        nameof(SupportsProviders),
        nameof(SupportsCoWork),
        nameof(StepperIndex),
        nameof(CoWorkEndpointLabel),
        nameof(IsCoWorkReady),
        nameof(ShowCoWorkNeedsSignIn),
        nameof(ShowCoWorkNeedsBind),
        nameof(ShowCoWorkNeedsSync),
        nameof(ShowCoWorkReadyBox),
        nameof(CoWorkStatusBadgeText),
        nameof(CoWorkStatusBadgeTone),
        nameof(BackendLabel))]
    public partial string? SelectedAgentId { get; private set; }

    private AgentDefinition? SelectedAgent =>
        SelectedAgentId is { } id && _scanner.Find(id) is not null ? _catalog.Find(id) : null;

    public string AgentName => SelectedAgent?.Name ?? "";

    [RelayCommand]
    private async Task RescanAsync()
    {
        if (IsScanning) return;
        IsScanning = true;
        try
        {
            await _scanner.ScanAsync();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A failing probe leaves the last result; the lists below show it.
        }
        finally
        {
            _scannedWhileOpen = true;
            if (!_disposed)
            {
                IsScanning = _scanner.IsScanning;
                RebuildAgents();
            }
        }
    }

    private void SelectAgent(string id)
    {
        SelectedAgentId = id;
        foreach (var option in InstalledAgents) option.IsSelected = option.Id == id;
        if (IsNextCoWorkSelected)
        {
            if (!SupportsCoWork)
            {
                IsNextCoWorkSelected = false;
                SelectedBackendRef = null;
            }
            else
            {
                var matched = CompatibleCoWorkProvider();
                SelectedBackendRef = matched is not null ? AgentBackendRefs.Provider(matched.Id) : null;
            }
        }
        else if (SelectedBackendRef is not null && !IsProviderCompatible(SelectedBackendRef))
        {
            SelectedBackendRef = null;
        }
        Surface = DefaultSurfaceFor(SelectedAgent);
        Save();
    }

    internal async Task InstallAsync(OnboardingInstallOption option)
    {
        if (_installer is null || option.InstallPlan is not { } plan || !_installing.Add(option.Id)) return;
        option.Error = null;
        option.IsInstalling = true;
        var flow = new InstallFlow(_installer, _dialogs, _launchPlanner, _settings);
        AgentInstallAttempt attempt;
        try
        {
            attempt = await flow.InstallAgentAsync(option.Id, option.Name, plan, option.NeedsAdmin, _scanner, () => _disposed);
        }
        finally
        {
            _installing.Remove(option.Id);
        }
        if (_disposed) return;
        _installState[option.Id] = (attempt.Error, attempt.NeedsAdmin || option.NeedsAdmin);
        RebuildAgents();
        if (attempt.Installed)
        {
            _installState.Remove(option.Id);
            SelectAgent(option.Id);
        }
        foreach (var row in InstallableAgents.Where(r => r.Id == option.Id).Append(option))
        {
            row.IsInstalling = false;
            row.Error = attempt.Error;
            row.NeedsAdmin = attempt.NeedsAdmin || row.NeedsAdmin;
        }
    }

    private void OpenHomepage(OnboardingInstallOption option)
    {
        if (option.HasHomepage) _fileOpener.OpenUrl(option.Definition.Homepage!);
    }

    // ───────────────────────────── Backend step (Built-in + NextCoWork + Custom BYOK) ─────────────────────────────

    public ObservableCollection<OnboardingProviderOption> Providers { get; } = [];

    public bool HasProviders => Providers.Count > 0;

    public bool SupportsProviders => SelectedAgent?.SupportsManagedProviders == true && _providers is not null;

    /// <summary>True when the chosen agent supports any protocol served by NextCoWork (Anthropic / OpenAI).</summary>
    public bool SupportsCoWork =>
        SupportsProviders && ResolveCoWorkProtocolFor(SelectedAgent) is not null;

    public string BackendTitle => AppLangResources.Format(AppLangResourceKind.OnboardingBackendTitle, AgentName);

    /// <summary><c>provider:&lt;id&gt;</c>, or null for the agent's own sign-in.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(IsOwnSignInSelected),
        nameof(BackendLabel),
        nameof(ShowProjectBackendNote),
        nameof(ProjectBackendNote),
        nameof(CanGoNext))]
    public partial string? SelectedBackendRef { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(IsOwnSignInSelected),
        nameof(IsNextCoWorkExpanded),
        nameof(BackendLabel),
        nameof(ShowProjectBackendNote),
        nameof(ProjectBackendNote),
        nameof(CanGoNext),
        nameof(ShowCoWorkNeedsSignIn),
        nameof(ShowCoWorkNeedsBind),
        nameof(ShowCoWorkNeedsSync),
        nameof(ShowCoWorkReadyBox))]
    public partial bool IsNextCoWorkSelected { get; private set; }

    public bool IsNextCoWorkExpanded => IsNextCoWorkSelected && !IsAddingProvider;

    public bool IsOwnSignInSelected => !IsNextCoWorkSelected && SelectedBackendRef is null;

    public bool IsCoWorkSignedIn => _cowork?.IsSignedIn == true || _account?.IsSignedIn == true;

    public bool IsCoWorkBound =>
        _cowork?.IsBound == true
        && string.Equals(_cowork.Status?.Status, "active", StringComparison.OrdinalIgnoreCase);

    /// <summary>True when a compatible synced NextCoWork provider is ready to launch sessions right away.</summary>
    public bool IsCoWorkReady =>
        CompatibleCoWorkProvider() is not null && (_cowork is null || IsCoWorkBound);

    public bool ShowCoWorkNeedsSignIn => IsNextCoWorkSelected && !IsCoWorkReady && !IsCoWorkSignedIn;
    public bool ShowCoWorkNeedsBind => IsNextCoWorkSelected && !IsCoWorkReady && IsCoWorkSignedIn && !IsCoWorkBound;
    public bool ShowCoWorkNeedsSync => IsNextCoWorkSelected && !IsCoWorkReady && IsCoWorkSignedIn && IsCoWorkBound;
    public bool ShowCoWorkReadyBox => IsNextCoWorkSelected && IsCoWorkReady;

    [ObservableProperty]
    public partial bool IsCoWorkBusy { get; private set; }

    [ObservableProperty]
    public partial bool ShowCoWorkOpenedHint { get; private set; }

    public string CoWorkStatusBadgeText => AppLangResources.Get(
        IsCoWorkReady
            ? AppLangResourceKind.OnboardingBackendCoWorkBoundBadge
            : AppLangResourceKind.OnboardingBackendCoWorkUnboundBadge);

    public BadgeTone CoWorkStatusBadgeTone => IsCoWorkReady ? BadgeTone.Success : BadgeTone.Neutral;

    public string CoWorkEndpointLabel
    {
        get
        {
            if (CompatibleCoWorkProvider() is { } synced) return synced.Name;
            return ResolveCoWorkProtocolFor(SelectedAgent) switch
            {
                ProviderProtocol.OpenAIResponses => "NextCoWork (OpenAI Responses)",
                ProviderProtocol.OpenAIChat => "NextCoWork (OpenAI Chat)",
                _ => "NextCoWork (Anthropic)",
            };
        }
    }

    public string CoWorkBalanceSummary
    {
        get
        {
            if (_cowork?.Status?.Wallet is { } wallet)
            {
                return AppLangResources.Format(AppLangResourceKind.OnboardingBackendCoWorkBalance, wallet.AvailableBalance);
            }
            return AppLangResources.Get(AppLangResourceKind.OnboardingBackendCoWorkReadySub);
        }
    }

    public string BackendLabel
    {
        get
        {
            if (IsNextCoWorkSelected) return CoWorkEndpointLabel;
            return SelectedProviderRecord() is { } provider
                ? provider.Name
                : AppLangResources.Get(AppLangResourceKind.OnboardingBackendOwn);
        }
    }

    [RelayCommand]
    private void SelectOwnSignIn()
    {
        IsNextCoWorkSelected = false;
        SelectBackend(null);
    }

    [RelayCommand]
    private void SelectNextCoWork()
    {
        if (!SupportsCoWork) return;
        IsNextCoWorkSelected = true;
        var matched = CompatibleCoWorkProvider();
        SelectBackend(matched is not null ? AgentBackendRefs.Provider(matched.Id) : null);
        if (!IsCoWorkReady && IsCoWorkSignedIn && !IsCoWorkBusy)
        {
            _ = RefreshCoWorkAsync();
        }
    }

    [RelayCommand]
    private void SignInForCoWork()
    {
        if (_account is not null)
        {
            _account.IsSignInDialogOpen = true;
            return;
        }
        _navigator.OpenSettings("remote");
    }

    [RelayCommand]
    private void OpenCoWorkBindPage()
    {
        if (_cowork?.GetBindPageUrl() is { } url)
        {
            _fileOpener.OpenUrl(url);
            ShowCoWorkOpenedHint = true;
            return;
        }
        _navigator.OpenSettings("providers");
    }

    [RelayCommand]
    private async Task RefreshCoWorkAsync()
    {
        if (_cowork is null || IsCoWorkBusy) return;
        IsCoWorkBusy = true;
        try
        {
            await _cowork.RefreshStatusAsync(autoSyncProviders: true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Keep current status on transient network failure; the user can retry.
        }
        finally
        {
            if (!_disposed)
            {
                IsCoWorkBusy = false;
                RebuildProviders();
                SyncCoWorkSelection();
            }
        }
    }

    /// <summary>Called when the main window regains focus so returning from browser NextCoWork linking refreshes automatically.</summary>
    public void NotifyWindowActivated()
    {
        if (_disposed || !IsOpen || !IsBackendStep || !ShowCoWorkOpenedHint || IsCoWorkReady || IsCoWorkBusy || !IsCoWorkSignedIn)
        {
            return;
        }
        _ = RefreshCoWorkAsync();
    }

    private void SelectBackend(string? backendRef)
    {
        if (backendRef is not null && AgentBackendRefs.TryParseProvider(backendRef, out var providerId)
            && !CoWorkProviderIds.IsCoWorkProvider(providerId))
        {
            IsNextCoWorkSelected = false;
        }
        SelectedBackendRef = backendRef;
        foreach (var option in Providers) option.IsSelected = !IsNextCoWorkSelected && option.BackendRef == backendRef;
        Save();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoNext), nameof(IsNextCoWorkExpanded))]
    public partial bool IsAddingProvider { get; private set; }

    [ObservableProperty]
    public partial IReadOnlyList<SelectOption> ProtocolOptions { get; private set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBaseUrlEditable))]
    public partial string NewProviderProtocol { get; set; } = "";

    [ObservableProperty]
    public partial string NewProviderName { get; set; } = "";

    [ObservableProperty]
    public partial string NewProviderBaseUrl { get; set; } = "";

    [ObservableProperty]
    public partial string NewProviderApiKey { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProviderError))]
    public partial string? ProviderError { get; private set; }

    public bool HasProviderError => !string.IsNullOrEmpty(ProviderError);

    [ObservableProperty]
    public partial bool IsSavingProvider { get; private set; }

    public bool IsBaseUrlEditable => NewProviderProtocol != nameof(ProviderProtocol.GeminiOfficialKey);

    [RelayCommand]
    private void ShowAddProvider()
    {
        var protocols = SupportedProtocols(SelectedAgent);
        if (protocols.Count == 0) return;
        ProtocolOptions = [.. protocols.Select(p => new SelectOption(p.ToString(), ProviderProtocolNames.DisplayLabel(p)))];
        NewProviderProtocol = protocols[0].ToString();
        NewProviderName = "";
        NewProviderBaseUrl = "";
        NewProviderApiKey = "";
        ProviderError = null;
        IsAddingProvider = true;
    }

    [RelayCommand]
    private void CancelAddProvider()
    {
        IsAddingProvider = false;
        NewProviderApiKey = "";
        ProviderError = null;
    }

    /// <summary>Writes the provider (metadata to providers.json, the key to the secret store) only on this explicit click.</summary>
    [RelayCommand]
    private async Task SaveProviderAsync()
    {
        if (_providers is null || IsSavingProvider) return;
        if (!Enum.TryParse<ProviderProtocol>(NewProviderProtocol, out var protocol)) return;
        if (string.IsNullOrWhiteSpace(NewProviderApiKey))
        {
            ProviderError = AppLangResources.Get(AppLangResourceKind.OnboardingProviderMissingKey);
            return;
        }
        if (IsBaseUrlEditable && string.IsNullOrWhiteSpace(NewProviderBaseUrl))
        {
            ProviderError = AppLangResources.Get(AppLangResourceKind.OnboardingProviderMissingUrl);
            return;
        }

        IsSavingProvider = true;
        ProviderError = null;
        try
        {
            var record = new ModelProviderRecord
            {
                Name = string.IsNullOrWhiteSpace(NewProviderName) ? ProviderProtocolNames.DisplayLabel(protocol) : NewProviderName.Trim(),
                Protocol = protocol,
                BaseUrl = IsBaseUrlEditable ? NewProviderBaseUrl.Trim() : "",
            };
            var saved = await _providers.SaveAsync(record, NewProviderApiKey);
            if (_disposed) return;
            IsAddingProvider = false;
            NewProviderApiKey = "";
            RebuildProviders();
            IsNextCoWorkSelected = false;
            SelectBackend(AgentBackendRefs.Provider(saved.Id));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ProviderError = AppLangResources.Format(AppLangResourceKind.OnboardingProviderSaveFailed, ex.Message);
        }
        finally
        {
            IsSavingProvider = false;
        }
    }

    /// <summary>The full providers page (templates, models, headers); opens above onboarding so the guide stays where it was.</summary>
    [RelayCommand]
    private void ManageProviders() => _navigator.OpenSettings("providers");

    // ───────────────────────────── Launch step ─────────────────────────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsGuiSelected), nameof(IsTerminalSelected))]
    public partial AgentSurface Surface { get; private set; } = AgentSurface.Terminal;

    public bool IsGuiSelected => Surface == AgentSurface.Gui;
    public bool IsTerminalSelected => Surface == AgentSurface.Terminal;
    public bool CanUseGui => SelectedAgent?.SupportsAcp == true;

    [ObservableProperty]
    public partial bool MakeDefault { get; set; }

    public string MakeDefaultText => AppLangResources.Format(AppLangResourceKind.OnboardingMakeDefault, AgentName);

    public bool ShowProjectBackendNote => SelectedProviderRecord() is not null;

    public string ProjectBackendNote => SelectedProviderRecord() is { } provider
        ? AppLangResources.Format(AppLangResourceKind.OnboardingProjectBackendNote, AgentName, provider.Name)
        : "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLaunchError))]
    public partial string? LaunchError { get; private set; }

    public bool HasLaunchError => !string.IsNullOrEmpty(LaunchError);

    [RelayCommand]
    private void SelectGui()
    {
        if (!CanUseGui) return;
        Surface = AgentSurface.Gui;
        Save();
    }

    [RelayCommand]
    private void SelectTerminal()
    {
        Surface = AgentSurface.Terminal;
        Save();
    }

    [RelayCommand]
    private void EditLayout() => GoTo(OnboardingStep.Layout);

    [RelayCommand]
    private void EditProject() => GoTo(OnboardingStep.Project);

    [RelayCommand]
    private void EditAgent() => GoTo(OnboardingStep.Agent);

    [RelayCommand]
    private void EditBackend() => GoTo(SupportsProviders ? OnboardingStep.Backend : OnboardingStep.Agent);

    [RelayCommand]
    private void Launch() => _ = TryLaunchCore(closeImmediately: true);

    /// <summary>Starts the chosen session and persists choices without immediately closing so CelebrateButton can finish its burst.</summary>
    internal bool TryLaunchAndCommit(bool closeImmediately = false) => TryLaunchCore(closeImmediately);

    /// <summary>Closes onboarding after a launch celebration completes.</summary>
    internal void CompleteDismissAfterLaunch() => IsOpen = false;

    private bool TryLaunchCore(bool closeImmediately)
    {
        LaunchError = null;
        if (SelectedProject is not { } project || SelectedAgent is not { } agent)
        {
            GoTo(ResolveStep());
            return false;
        }
        if (IsNextCoWorkSelected && !IsCoWorkReady)
        {
            GoTo(OnboardingStep.Backend);
            return false;
        }

        _layout?.ApplyPreset(SelectedLayoutPreset);

        var backendRef = SelectedProviderRecord() is { } chosenProvider
            ? AgentBackendRefs.Provider(chosenProvider.Id)
            : null;
        var surface = Surface == AgentSurface.Gui && agent.SupportsAcp ? AgentSurface.Gui : AgentSurface.Terminal;

        if (_projects.Current?.Id != project.Id) _projects.SetCurrent(project.Id);
        var item = _opener.OpenAgent(agent.Id, new AgentLaunchOptions { Surface = surface, BackendRef = backendRef });
        if (item is null)
        {
            LaunchError = AppLangResources.Get(AppLangResourceKind.OnboardingLaunchFailed);
            return false;
        }

        // Only after the session started: the choices the user just confirmed become defaults.
        if (backendRef is not null) _projects.SetProjectAgentBackend(project.Id, agent.Id, backendRef);
        var makeDefault = MakeDefault;
        var layoutPreset = SelectedLayoutPreset;
        _settings.Update(s =>
        {
            if (makeDefault) s.Agents.DefaultAgentId = agent.Id;
            s.Onboarding ??= new();
            s.Onboarding.LayoutPreset = layoutPreset;
            s.Onboarding.Status = OnboardingStatus.Completed;
            s.Onboarding.UpdatedUtc = DateTimeOffset.UtcNow;
        });
        if (closeImmediately) IsOpen = false;
        return true;
    }

    // ───────────────────────────── Navigation ─────────────────────────────

    [RelayCommand]
    private void StartSetup() => GoTo(OnboardingStep.Layout);

    [RelayCommand]
    private void Next()
    {
        if (!CanGoNext) return;
        var next = Step switch
        {
            OnboardingStep.Welcome => OnboardingStep.Layout,
            OnboardingStep.Layout => OnboardingStep.Project,
            OnboardingStep.Project => OnboardingStep.Agent,
            OnboardingStep.Agent => SupportsProviders ? OnboardingStep.Backend : OnboardingStep.Launch,
            OnboardingStep.Backend => OnboardingStep.Launch,
            _ => Step,
        };
        if (Step == OnboardingStep.Agent && !SupportsProviders)
        {
            IsNextCoWorkSelected = false;
            SelectedBackendRef = null;
        }
        GoTo(next);
    }

    [RelayCommand]
    private void Back()
    {
        var previous = Step switch
        {
            OnboardingStep.Launch => SupportsProviders ? OnboardingStep.Backend : OnboardingStep.Agent,
            OnboardingStep.Backend => OnboardingStep.Agent,
            OnboardingStep.Agent => OnboardingStep.Project,
            OnboardingStep.Project => OnboardingStep.Layout,
            OnboardingStep.Layout => OnboardingStep.Welcome,
            _ => Step,
        };
        GoTo(previous);
    }

    /// <summary>Jumps back to a completed step chosen from the top <see cref="Stepper"/>.</summary>
    public void NavigateToCompletedStepIndex(int visibleIndex)
    {
        var target = visibleIndex switch
        {
            0 => OnboardingStep.Layout,
            1 => OnboardingStep.Project,
            2 => OnboardingStep.Agent,
            3 => SupportsProviders ? OnboardingStep.Backend : OnboardingStep.Launch,
            4 => OnboardingStep.Launch,
            _ => Step,
        };
        if (target < Step) GoTo(target);
    }

    /// <summary>Top-right dismiss action: skips from Welcome, or defers ("continue later") once inside the wizard.</summary>
    [RelayCommand]
    private void TopDismiss()
    {
        if (IsWelcomeStep) Skip();
        else Later();
    }

    /// <summary>Closes for now; the guide opens again at the next start, where it was.</summary>
    [RelayCommand]
    private void Later()
    {
        Save();
        IsOpen = false;
    }

    /// <summary>Closes for good: the guide never opens by itself again (stays available from welcome page, "+" menu, and command palette).</summary>
    [RelayCommand]
    private void Skip()
    {
        _settings.Update(s =>
        {
            s.Onboarding ??= new();
            s.Onboarding.Status = OnboardingStatus.Skipped;
            s.Onboarding.UpdatedUtc = DateTimeOffset.UtcNow;
        });
        IsOpen = false;
    }

    private void GoTo(OnboardingStep step, bool notifyTransition = true)
    {
        var previous = Step;
        var direction = step == previous ? 0 : (step > previous ? 1 : -1);
        Step = step;
        IsAddingProvider = false;
        LaunchError = null;
        switch (step)
        {
            case OnboardingStep.Project:
                RebuildProjects();
                break;
            case OnboardingStep.Agent:
                RebuildAgents();
                // Looking is read-only (PATH and --version), so it runs without asking, once per opening.
                if (!_scannedWhileOpen) _ = RescanAsync();
                break;
            case OnboardingStep.Backend:
                RebuildProviders();
                if (_cowork is { IsSignedIn: true } && !IsCoWorkReady && !IsCoWorkBusy)
                {
                    _ = RefreshCoWorkAsync();
                }
                break;
        }
        Save();
        if (notifyTransition) StepTransitioned?.Invoke(this, direction);
    }

    // ───────────────────────────── Opening and resuming ─────────────────────────────

    /// <summary>
    /// Called once the main window is up. Opens the fullscreen guide on a fresh install (no project yet) or when left half
    /// way; existing users who already have projects are silently marked completed and never interrupted.
    /// </summary>
    public void Start()
    {
        if (_disposed) return;
        var state = _settings.Current.Onboarding;
        switch (state.Status)
        {
            case OnboardingStatus.Skipped:
            case OnboardingStatus.Completed:
                return;
            case OnboardingStatus.NotStarted when _projects.Projects.Count > 0:
                _settings.Update(s =>
                {
                    s.Onboarding ??= new();
                    s.Onboarding.Status = OnboardingStatus.Completed;
                    s.Onboarding.UpdatedUtc = DateTimeOffset.UtcNow;
                });
                return;
            default:
                Open();
                return;
        }
    }

    /// <summary>Opens the fullscreen guide: resumes where left when in progress, else begins at the Welcome screen.</summary>
    public void Open()
    {
        if (_disposed) return;
        var state = _settings.Current.Onboarding;
        _scannedWhileOpen = false;
        ShowCoWorkOpenedHint = false;
        if (state.Status is OnboardingStatus.InProgress)
        {
            SelectedLayoutPreset = NormalizeLayoutPreset(state.LayoutPreset ?? CurrentLayoutPreset());
            SelectedProjectId = state.ProjectId;
            SelectedAgentId = state.AgentId;
            SelectedBackendRef = state.BackendRef;
            IsNextCoWorkSelected = SelectedBackendRef is not null
                && AgentBackendRefs.TryParseProvider(SelectedBackendRef, out var pid)
                && CoWorkProviderIds.IsCoWorkProvider(pid);
            Surface = state.Surface ?? DefaultSurfaceFor(SelectedAgent);
        }
        else
        {
            var current = _projects.Current;
            SelectedLayoutPreset = CurrentLayoutPreset();
            SelectedProjectId = current is not null && IsLocal(current) ? current.Id : null;
            SelectedAgentId = _settings.Current.Agents.DefaultAgentId;
            SelectedBackendRef = null;
            IsNextCoWorkSelected = false;
            Surface = DefaultSurfaceFor(SelectedAgent);
            Step = OnboardingStep.Welcome;
        }
        MakeDefault = false;
        ShowRemoteProjectNote = false;

        // Each saved choice is verified against what exists now: a removed project or an agent no longer found sends
        // the guide back to that step.
        if (SelectedProject is null) SelectedProjectId = null;
        if (SelectedAgent is null) SelectedAgentId = null;
        if (SelectedBackendRef is not null && SelectedProviderRecord() is null)
        {
            SelectedBackendRef = null;
            IsNextCoWorkSelected = false;
        }

        var target = state.Status is OnboardingStatus.InProgress ? ResolveStep(state.Step) : OnboardingStep.Welcome;
        _settings.Update(s =>
        {
            s.Onboarding ??= new();
            s.Onboarding.Status = OnboardingStatus.InProgress;
        });
        IsOpen = true;
        RebuildProjects();
        GoTo(target, notifyTransition: false);
        StepTransitioned?.Invoke(this, 0);
    }

    /// <summary>The furthest step the saved choices still allow, no further than <paramref name="wanted"/>.</summary>
    internal OnboardingStep ResolveStep(OnboardingStep wanted = OnboardingStep.Launch)
    {
        if (wanted == OnboardingStep.Welcome) return OnboardingStep.Welcome;
        if (wanted == OnboardingStep.Layout) return OnboardingStep.Layout;
        if (wanted == OnboardingStep.Project || SelectedProject is null) return OnboardingStep.Project;
        if (wanted == OnboardingStep.Agent || SelectedAgent is null) return OnboardingStep.Agent;
        if (wanted == OnboardingStep.Backend) return SupportsProviders ? OnboardingStep.Backend : OnboardingStep.Launch;
        if (IsNextCoWorkSelected && !IsCoWorkReady) return SupportsProviders ? OnboardingStep.Backend : OnboardingStep.Launch;
        return OnboardingStep.Launch;
    }

    private void Save()
    {
        if (!IsOpen) return;
        var step = Step;
        var layoutPreset = SelectedLayoutPreset;
        var projectId = SelectedProjectId;
        var agentId = SelectedAgentId;
        var backendRef = SelectedBackendRef;
        var surface = Surface;
        _settings.Update(s =>
        {
            s.Onboarding ??= new();
            s.Onboarding.Status = OnboardingStatus.InProgress;
            s.Onboarding.Step = step;
            s.Onboarding.LayoutPreset = layoutPreset;
            s.Onboarding.ProjectId = projectId;
            s.Onboarding.AgentId = agentId;
            s.Onboarding.BackendRef = backendRef;
            s.Onboarding.Surface = surface;
            s.Onboarding.UpdatedUtc = DateTimeOffset.UtcNow;
        });
    }

    // ───────────────────────────── Lists ─────────────────────────────

    private void RebuildProjects()
    {
        Projects.Clear();
        foreach (var project in LocalProjects())
        {
            Projects.Add(new OnboardingProjectOption(project.Id, project.Name, project.Path, o => SelectProject(o.Id))
            {
                IsSelected = project.Id == SelectedProjectId,
            });
        }
        OnPropertyChanged(nameof(HasProjects));
        OnPropertyChanged(nameof(ProjectCountText));
        OnPropertyChanged(nameof(CanGoNext));
        OnPropertyChanged(nameof(ProjectName));
    }

    private void RebuildAgents()
    {
        InstalledAgents.Clear();
        var notInstalled = new List<OnboardingInstallOption>();
        foreach (var definition in _catalog.Definitions)
        {
            if (_scanner.Find(definition.Id) is { } installation)
            {
                InstalledAgents.Add(new OnboardingAgentOption(definition, installation, o => SelectAgent(o.Id))
                {
                    IsSelected = definition.Id == SelectedAgentId,
                });
                continue;
            }
            var (error, needsAdmin) = _installState.GetValueOrDefault(definition.Id);
            notInstalled.Add(new OnboardingInstallOption(definition, InstallAsync, OpenHomepage)
            {
                InstallPlan = _plans.GetValueOrDefault(definition.Id),
                IsInstalling = _installing.Contains(definition.Id),
                Error = error,
                NeedsAdmin = needsAdmin,
            });
        }

        // A single agent found: choose it, so the shortest path is one click per step.
        if (SelectedAgent is null && InstalledAgents.Count == 1) SelectAgent(InstalledAgents[0].Id);
        if (SelectedAgent is null && SelectedAgentId is not null) SelectedAgentId = null;

        InstallableAgents.Clear();
        foreach (var option in notInstalled.OrderBy(o => o.CanInstall ? 0 : 1)) InstallableAgents.Add(option);
        _ = LoadInstallPlansAsync(notInstalled);

        OnPropertyChanged(nameof(HasInstalledAgents));
        OnPropertyChanged(nameof(ShowNoAgentsFound));
        OnPropertyChanged(nameof(HasInstallableAgents));
        OnPropertyChanged(nameof(AgentScanStatusText));
        OnPropertyChanged(nameof(CanGoNext));
        OnPropertyChanged(nameof(AgentName));
        OnPropertyChanged(nameof(SupportsProviders));
        OnPropertyChanged(nameof(SupportsCoWork));
        OnPropertyChanged(nameof(StepperIndex));
        OnPropertyChanged(nameof(CanUseGui));
    }

    /// <summary>Finds, off the UI thread, which agents Octopus can install here; installable ones move to the top.</summary>
    private async Task LoadInstallPlansAsync(IReadOnlyList<OnboardingInstallOption> rows)
    {
        if (_installer is null || rows.Count == 0) return;
        var generation = ++_planGeneration;
        foreach (var row in rows)
        {
            AgentInstallPlan? plan;
            try
            {
                plan = await Task.Run(() => _installer.PlanAsync(row.Definition));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                plan = null;
            }
            if (_disposed || generation != _planGeneration) return;
            UiContext.Run(() =>
            {
                _plans[row.Id] = plan;
                row.InstallPlan = plan;
            });
        }
        UiContext.Run(() =>
        {
            if (_disposed || generation != _planGeneration) return;
            var ordered = InstallableAgents.OrderBy(r => r.CanInstall ? 0 : 1).ToList();
            if (ordered.SequenceEqual(InstallableAgents)) return;
            InstallableAgents.Clear();
            foreach (var row in ordered) InstallableAgents.Add(row);
        });
    }

    private void RebuildProviders()
    {
        Providers.Clear();
        if (SelectedAgent is { } agent && _providers is not null)
        {
            foreach (var record in _providers.ListCompatibleProviders(agent))
            {
                if (CoWorkProviderIds.IsCoWorkProvider(record.Id)) continue;
                var option = new OnboardingProviderOption(record, o => SelectBackend(o.BackendRef));
                option.IsSelected = !IsNextCoWorkSelected && option.BackendRef == SelectedBackendRef;
                Providers.Add(option);
            }
        }
        if (IsNextCoWorkSelected)
        {
            var matched = CompatibleCoWorkProvider();
            SelectedBackendRef = matched is not null ? AgentBackendRefs.Provider(matched.Id) : null;
        }
        else if (SelectedBackendRef is not null && Providers.All(p => p.BackendRef != SelectedBackendRef))
        {
            SelectedBackendRef = null;
        }
        OnPropertyChanged(nameof(HasProviders));
        NotifyCoWorkPropertiesChanged();
    }

    private void SyncCoWorkSelection()
    {
        if (IsNextCoWorkSelected && CompatibleCoWorkProvider() is { } matched)
        {
            SelectedBackendRef = AgentBackendRefs.Provider(matched.Id);
            ShowCoWorkOpenedHint = false;
            Save();
        }
        NotifyCoWorkPropertiesChanged();
    }

    private void NotifyCoWorkPropertiesChanged()
    {
        OnPropertyChanged(nameof(IsCoWorkSignedIn));
        OnPropertyChanged(nameof(IsCoWorkBound));
        OnPropertyChanged(nameof(IsCoWorkReady));
        OnPropertyChanged(nameof(ShowCoWorkNeedsSignIn));
        OnPropertyChanged(nameof(ShowCoWorkNeedsBind));
        OnPropertyChanged(nameof(ShowCoWorkNeedsSync));
        OnPropertyChanged(nameof(ShowCoWorkReadyBox));
        OnPropertyChanged(nameof(CoWorkStatusBadgeText));
        OnPropertyChanged(nameof(CoWorkStatusBadgeTone));
        OnPropertyChanged(nameof(CoWorkEndpointLabel));
        OnPropertyChanged(nameof(CoWorkBalanceSummary));
        OnPropertyChanged(nameof(BackendLabel));
        OnPropertyChanged(nameof(ShowProjectBackendNote));
        OnPropertyChanged(nameof(ProjectBackendNote));
        OnPropertyChanged(nameof(CanGoNext));
    }

    // ───────────────────────────── Helpers ─────────────────────────────

    private string CurrentLayoutPreset()
    {
        if (_layout?.IsCodexSidebarMode == true
            || string.Equals(_settings.Current.Layout.Preset, WorkbenchLayoutPresets.Codex, StringComparison.OrdinalIgnoreCase))
        {
            return WorkbenchLayoutPresets.Codex;
        }
        return WorkbenchLayoutPresets.Classic;
    }

    private static string NormalizeLayoutPreset(string? preset) =>
        string.Equals(preset, WorkbenchLayoutPresets.Codex, StringComparison.OrdinalIgnoreCase)
            ? WorkbenchLayoutPresets.Codex
            : WorkbenchLayoutPresets.Classic;

    private string ResolveCurrentLanguageCode()
    {
        var saved = _settings.Current.Appearance.Language;
        return LanguageTag.TryParse(saved, out var tag) ? tag.ToString() : ArcLanguage.Current.ToString();
    }

    private IEnumerable<Project> LocalProjects() => _projects.Projects.Where(IsLocal);

    private static bool IsLocal(Project project) => project.SshHost is null && project.RemoteHost is null;

    private AgentSurface DefaultSurfaceFor(AgentDefinition? agent) =>
        agent?.SupportsAcp == true ? _settings.Current.Agents.DefaultSurface : AgentSurface.Terminal;

    private ModelProviderRecord? CompatibleCoWorkProvider()
    {
        if (_providers is null || SelectedAgent is not { } agent) return null;
        var compatible = _providers.ListCompatibleProviders(agent);
        if (compatible.Count == 0) return null;

        // Match in the agent's declared protocol order so Anthropic agents pick cowork-anthropic, Codex picks cowork-openai-responses, etc.
        if (agent.ProviderSupport?.Protocols is { Count: > 0 } protocols)
        {
            foreach (var token in protocols)
            {
                var id = CoWorkProviderIdForToken(token);
                if (id is null) continue;
                var hit = compatible.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.Ordinal));
                if (hit is not null) return hit;
            }
        }
        return compatible.FirstOrDefault(p => CoWorkProviderIds.IsCoWorkProvider(p.Id));
    }

    private static string? CoWorkProviderIdForToken(string? protocolToken) =>
        protocolToken?.Trim().ToLowerInvariant() switch
        {
            ProviderProtocolNames.Anthropic => CoWorkProviderIds.Anthropic,
            ProviderProtocolNames.OpenAIResponses => CoWorkProviderIds.OpenAIResponses,
            ProviderProtocolNames.OpenAIChat => CoWorkProviderIds.OpenAIChat,
            _ => null,
        };

    private static ProviderProtocol? ResolveCoWorkProtocolFor(AgentDefinition? agent)
    {
        if (agent?.ProviderSupport is not { } cap) return null;
        if (cap.Protocols is { Count: > 0 })
        {
            foreach (var token in cap.Protocols)
            {
                if (string.Equals(token, ProviderProtocolNames.Anthropic, StringComparison.OrdinalIgnoreCase))
                    return ProviderProtocol.Anthropic;
                if (string.Equals(token, ProviderProtocolNames.OpenAIResponses, StringComparison.OrdinalIgnoreCase))
                    return ProviderProtocol.OpenAIResponses;
                if (string.Equals(token, ProviderProtocolNames.OpenAIChat, StringComparison.OrdinalIgnoreCase))
                    return ProviderProtocol.OpenAIChat;
            }
        }
        if (cap.SupportsProtocol(ProviderProtocol.Anthropic)) return ProviderProtocol.Anthropic;
        if (cap.SupportsProtocol(ProviderProtocol.OpenAIResponses)) return ProviderProtocol.OpenAIResponses;
        if (cap.SupportsProtocol(ProviderProtocol.OpenAIChat)) return ProviderProtocol.OpenAIChat;
        return null;
    }

    private ModelProviderRecord? SelectedProviderRecord()
    {
        if (_providers is null || SelectedAgent is not { } agent) return null;
        if (IsNextCoWorkSelected)
        {
            return IsCoWorkReady ? CompatibleCoWorkProvider() : null;
        }
        if (!AgentBackendRefs.TryParseProvider(SelectedBackendRef, out var id)) return null;
        return _providers.ListCompatibleProviders(agent).FirstOrDefault(p => p.Id == id);
    }

    private bool IsProviderCompatible(string backendRef) =>
        SelectedAgent is { } agent
        && _providers is not null
        && AgentBackendRefs.TryParseProvider(backendRef, out var id)
        && _providers.ListCompatibleProviders(agent).Any(p => p.Id == id);

    private static IReadOnlyList<ProviderProtocol> SupportedProtocols(AgentDefinition? agent) =>
        agent?.ProviderSupport is { } cap
            ? [.. Enum.GetValues<ProviderProtocol>().Where(cap.SupportsProtocol)]
            : [];

    private void OnScannerChanged(object? sender, EventArgs e) => UiContext.Run(() =>
    {
        if (_disposed || !IsOpen) return;
        IsScanning = _scanner.IsScanning;
        if (!IsScanning && IsAgentStep) RebuildAgents();
    });

    private void OnCatalogChanged(object? sender, EventArgs e) => UiContext.Run(() =>
    {
        if (!_disposed && IsOpen && IsAgentStep) RebuildAgents();
    });

    private void OnProjectsChanged(object? sender, ProjectChangedEventArgs e) => UiContext.Run(() =>
    {
        if (_disposed || !IsOpen || e.Kind != ProjectChangeKind.Projects) return;
        if (SelectedProjectId is not null && SelectedProject is null) SelectedProjectId = null;
        if (IsProjectStep) RebuildProjects();
    });

    private void OnProvidersChanged(object? sender, EventArgs e) => UiContext.Run(() =>
    {
        if (_disposed || !IsOpen) return;
        if (IsBackendStep || IsLaunchStep)
        {
            RebuildProviders();
            SyncCoWorkSelection();
        }
    });

    private void OnCoWorkChanged(object? sender, EventArgs e) => UiContext.Run(() =>
    {
        if (_disposed || !IsOpen) return;
        RebuildProviders();
        SyncCoWorkSelection();
    });

    private void OnAccountPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(AccountViewModel.IsSignedIn)) return;
        UiContext.Run(() =>
        {
            if (_disposed || !IsOpen) return;
            NotifyCoWorkPropertiesChanged();
            if (IsCoWorkSignedIn && IsNextCoWorkSelected && !IsCoWorkReady && !IsCoWorkBusy)
            {
                _ = RefreshCoWorkAsync();
            }
        });
    }

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e) => UiContext.Run(() =>
    {
        if (_disposed) return;
        SelectedLanguageCode = e.NewLanguage.ToString();
        OnPropertyChanged(nameof(TopDismissText));
        OnPropertyChanged(nameof(SelectedLayoutLabel));
        OnPropertyChanged(nameof(AgentScanStatusText));
        OnPropertyChanged(nameof(BackendTitle));
        OnPropertyChanged(nameof(MakeDefaultText));
        NotifyCoWorkPropertiesChanged();
        foreach (var row in InstallableAgents) row.RefreshLocalizedText();
    });

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _scanner.Changed -= OnScannerChanged;
        _catalog.Changed -= OnCatalogChanged;
        _projects.Changed -= OnProjectsChanged;
        _providers?.Changed -= OnProvidersChanged;
        _cowork?.Changed -= OnCoWorkChanged;
        _account?.PropertyChanged -= OnAccountPropertyChanged;
        ArcLanguage.Changed -= OnLanguageChanged;
    }
}
