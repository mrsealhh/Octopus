using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Agents;
using Octopus.Agents.Providers;
using Octopus.App.Common;
using Octopus.App.Remote;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Platform;
using TKCode.Arc;
using TKCode.Arc.Localization;

namespace Octopus.App.Settings.Providers;

internal static class ProviderBrandPalette
{
    public static (IBrush Background, IBrush Border, IBrush Foreground) CreateBrushes(string? accentHex)
    {
        var color = !string.IsNullOrWhiteSpace(accentHex) && Color.TryParse(accentHex, out var parsed)
            ? parsed
            : Color.Parse("#5b5bd6");
        return (
            new SolidColorBrush(Color.FromArgb(36, color.R, color.G, color.B)),
            new SolidColorBrush(Color.FromArgb(84, color.R, color.G, color.B)),
            new SolidColorBrush(color));
    }
}

/// <summary>One preset chip retained for compatibility and quick access.</summary>
public sealed partial class ProviderPresetChipViewModel(
    ProviderPreset preset,
    Action<ProviderPreset> create) : ObservableObject
{
    public ProviderPreset Preset { get; } = preset;

    public string Label => ArcLanguage.Culture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase)
        ? Preset.NameZh
        : Preset.Name;

    [RelayCommand]
    private void Pick() => create(Preset);
}

/// <summary>Filter chip for category or compatible-agent selection in the Step 1 template gallery.</summary>
public sealed partial class ProviderTemplateFilterChipViewModel(
    string id,
    string label,
    int count,
    bool isSelected,
    Action<string> select) : ObservableObject
{
    public string Id { get; } = id;
    public string Label { get; } = label;
    public int Count { get; } = count;
    public bool HasCount => Count > 0;
    public string CountText => Count.ToString();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ButtonVariant))]
    public partial bool IsSelected { get; set; } = isSelected;

    public ButtonVariant ButtonVariant => IsSelected ? ButtonVariant.Primary : ButtonVariant.Secondary;

    [RelayCommand]
    private void Select() => select(Id);
}

/// <summary>One visual template card in Step 1 of the Add Provider gallery wizard.</summary>
public sealed partial class ProviderTemplateCardViewModel : ObservableObject
{
    private readonly Action<ProviderPreset> _select;

    public ProviderTemplateCardViewModel(
        ProviderPreset preset,
        IReadOnlyList<string> compatibleAgents,
        bool isZh,
        Action<ProviderPreset> select)
    {
        Preset = preset;
        _select = select;
        Name = isZh ? preset.NameZh : preset.Name;
        Description = isZh
            ? (string.IsNullOrWhiteSpace(preset.DescriptionZh) ? preset.Description : preset.DescriptionZh)
            : preset.Description;
        ProtocolLabel = ProviderProtocolNames.DisplayLabel(preset.Protocol);
        Badge = string.IsNullOrWhiteSpace(preset.Badge) ? "AI" : preset.Badge;
        LogoId = ResolveLogoId(preset.Id);
        (BrandBackground, BrandBorder, BrandForeground) = ProviderBrandPalette.CreateBrushes(preset.AccentHex);

        ModelChips = preset.DefaultModels.Take(2).Select(m => m.Id).ToList();
        ExtraModelCountText = preset.DefaultModels.Count > 2 ? $"+{preset.DefaultModels.Count - 2}" : null;
        CompatibleAgents = compatibleAgents.Take(3).ToList();
        CompatibleAgentsSummary = compatibleAgents.Count > 0 ? string.Join(" · ", compatibleAgents.Take(3)) : "—";
    }

    public ProviderPreset Preset { get; }
    public string Id => Preset.Id;
    public string Name { get; }
    public string Description { get; }
    public string ProtocolLabel { get; }
    public string Badge { get; }
    public string LogoId { get; }
    public IBrush BrandBackground { get; }
    public IBrush BrandBorder { get; }
    public IBrush BrandForeground { get; }
    public bool IsFeatured => Preset.IsFeatured;
    public bool NoKeyRequired => !Preset.RequiresApiKey;
    public IReadOnlyList<string> ModelChips { get; }
    public string? ExtraModelCountText { get; }
    public bool HasExtraModels => !string.IsNullOrEmpty(ExtraModelCountText);
    public IReadOnlyList<string> CompatibleAgents { get; }
    public string CompatibleAgentsSummary { get; }

    [RelayCommand]
    private void Select() => _select(Preset);

    public static string ResolveLogoId(string? presetId) => presetId switch
    {
        "deepseek-anthropic" or "deepseek-openai" => "deepseek",
        "anthropic-official" or "custom-anthropic" => "claude",
        "openai-official" or "custom-openai-responses" => "codex",
        "zhipu-anthropic" => "zhipu",
        "openrouter" => "openrouter",
        "nextco-work" => "nextco-work",
        "routin-ai" => "routin-ai",
        "kimi-anthropic" => "kimi",
        "google-ai-studio" => "gemini",
        "ollama-local" => "ollama",
        "minimax-anthropic" => "minimax",
        "dashscope-qwen" => "qwen",
        "volcengine-ark" => "volcengine",
        "siliconflow" => "siliconflow",
        "lmstudio-local" => "lmstudio",
        _ => "ai",
    };
}

/// <summary>One clickable effort toggle chip inside a managed model row.</summary>
public sealed partial class ModelEffortChipViewModel(string id, bool isSelected, Action onChanged) : ObservableObject
{
    public string Id { get; } = id;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ButtonVariant))]
    public partial bool IsSelected { get; set; } = isSelected;

    public ButtonVariant ButtonVariant => IsSelected ? ButtonVariant.Primary : ButtonVariant.Ghost;

    [RelayCommand]
    private void Toggle()
    {
        IsSelected = !IsSelected;
        onChanged();
    }
}

/// <summary>One editable model row inside <see cref="ProviderEditorViewModel"/>.</summary>
public sealed partial class ManagedModelRowViewModel : ObservableObject
{
    private static readonly IReadOnlyList<string> AllEfforts = ModelEffortInference.StandardLevels;
    private readonly Action<ManagedModelRowViewModel> _remove;
    private readonly Action _changed;
    private readonly ProviderProtocol _protocol;
    private readonly List<string> _extraEfforts = [];
    private int? _contextWindow;

    public ManagedModelRowViewModel(
        ManagedModelSpec spec,
        bool showTier,
        Action<ManagedModelRowViewModel> remove,
        Action changed,
        ProviderProtocol protocol = ProviderProtocol.Anthropic)
    {
        _remove = remove;
        _changed = changed;
        _protocol = protocol;
        _contextWindow = spec.ContextWindow;
        Id = spec.Id;
        DisplayName = spec.DisplayName ?? "";
        IsEnabled = spec.Enabled;
        ShowTier = showTier;
        SelectedTier = spec.Tier.ToString();

        var normalizedExisting = ModelEffortInference.NormalizeEfforts(spec.SupportedEfforts);
        var existing = normalizedExisting.Count > 0
            ? new HashSet<string>(normalizedExisting, StringComparer.OrdinalIgnoreCase)
            : null;
        var standardSet = new HashSet<string>(AllEfforts, StringComparer.OrdinalIgnoreCase);
        if (normalizedExisting.Count > 0)
        {
            foreach (var ef in normalizedExisting)
            {
                if (!standardSet.Contains(ef))
                {
                    _extraEfforts.Add(ef);
                }
            }
        }
        foreach (var ef in AllEfforts)
        {
            Efforts.Add(new ModelEffortChipViewModel(ef, existing?.Contains(ef) ?? false, OnEffortChipChanged));
        }

        TierOptions =
        [
            new SelectOption(nameof(ModelSlotTier.None), "—"),
            new SelectOption(nameof(ModelSlotTier.Flagship), "Flagship (Opus)"),
            new SelectOption(nameof(ModelSlotTier.Balanced), "Balanced (Sonnet)"),
            new SelectOption(nameof(ModelSlotTier.Fast), "Fast (Haiku)"),
        ];
    }

    public string Id { get; }
    public bool ShowTier { get; }
    public int? ContextWindow => _contextWindow;
    public ObservableCollection<ModelEffortChipViewModel> Efforts { get; } = [];
    public IReadOnlyList<SelectOption> TierOptions { get; }
    public bool IsAutoEfforts => _extraEfforts.Count == 0 && Efforts.All(e => !e.IsSelected);
    public string AutoEffortsLabel => ArcLanguage.Culture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase)
        ? "自动"
        : "Auto";
    public string AutoEffortsTooltip
    {
        get
        {
            var recommended = string.Join(" / ", ModelEffortInference.InferEfforts(Id, _protocol));
            return ArcLanguage.Culture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase)
                ? $"未手动限定，运行时按模型自动推导：{recommended}（点击立即填入）"
                : $"Unset — auto-inferred at runtime: {recommended} (click to apply)";
        }
    }

    [ObservableProperty] public partial string DisplayName { get; set; }
    [ObservableProperty] public partial bool IsEnabled { get; set; }
    [ObservableProperty] public partial string SelectedTier { get; set; }

    partial void OnIsEnabledChanged(bool value) => _changed();
    partial void OnDisplayNameChanged(string value) => _changed();
    partial void OnSelectedTierChanged(string value) => _changed();

    private void OnEffortChipChanged()
    {
        OnPropertyChanged(nameof(IsAutoEfforts));
        _changed();
    }

    public void ApplyEfforts(IReadOnlyList<string> efforts, bool notify = true)
    {
        var normalized = ModelEffortInference.NormalizeEfforts(efforts);
        var selected = new HashSet<string>(normalized, StringComparer.OrdinalIgnoreCase);
        var standardSet = new HashSet<string>(AllEfforts, StringComparer.OrdinalIgnoreCase);
        _extraEfforts.Clear();
        foreach (var ef in normalized)
        {
            if (!standardSet.Contains(ef))
            {
                _extraEfforts.Add(ef);
            }
        }
        foreach (var chip in Efforts)
        {
            chip.IsSelected = selected.Contains(chip.Id);
        }
        OnPropertyChanged(nameof(IsAutoEfforts));
        if (notify)
        {
            _changed();
        }
    }

    public void BackfillContextWindow(int? contextWindow)
    {
        if (_contextWindow is null && contextWindow is > 0)
        {
            _contextWindow = contextWindow;
        }
    }

    [RelayCommand]
    private void ApplyRecommendedEfforts() =>
        ApplyEfforts(ModelEffortInference.InferEfforts(Id, _protocol));

    [RelayCommand]
    private void Remove() => _remove(this);

    public ManagedModelSpec ToSpec()
    {
        var chosenEfforts = Efforts.Where(e => e.IsSelected).Select(e => e.Id).ToList();
        if (_extraEfforts.Count > 0)
        {
            chosenEfforts.AddRange(_extraEfforts);
            chosenEfforts = ModelEffortInference.NormalizeEfforts(chosenEfforts);
        }
        return new ManagedModelSpec
        {
            Id = Id,
            DisplayName = string.IsNullOrWhiteSpace(DisplayName) ? null : DisplayName.Trim(),
            Enabled = IsEnabled,
            Tier = Enum.TryParse<ModelSlotTier>(SelectedTier, out var tier) ? tier : ModelSlotTier.None,
            SupportedEfforts = chosenEfforts.Count > 0 ? chosenEfforts : null,
            ContextWindow = _contextWindow,
        };
    }
}

/// <summary>One protocol group of provider cards in Settings → Model Providers.</summary>
public sealed class ProviderCardGroupViewModel(
    ProviderProtocol protocol,
    string title,
    IReadOnlyList<ProviderCardViewModel> cards)
{
    public ProviderProtocol Protocol { get; } = protocol;
    public string Title { get; } = title;
    public string GroupHeaderText => $"{Title}  ·  {Count}";
    public int Count => Cards.Count;
    public string CountText => Count.ToString();
    public IReadOnlyList<ProviderCardViewModel> Cards { get; } = cards;
}

/// <summary>One visual card in the 2-column provider grid.</summary>
public sealed partial class ProviderCardViewModel : ObservableObject
{
    private readonly Func<ProviderCardViewModel, Task> _configure;
    private readonly Func<ProviderCardViewModel, Task> _test;
    private readonly Action<ProviderCardViewModel, bool> _setEnabled;

    public ProviderCardViewModel(
        ModelProviderRecord record,
        IReadOnlyList<string> compatibleAgentNames,
        bool hasSecret,
        Func<ProviderCardViewModel, Task> configure,
        Func<ProviderCardViewModel, Task> test,
        Action<ProviderCardViewModel, bool> setEnabled)
    {
        Record = record;
        _configure = configure;
        _test = test;
        _setEnabled = setEnabled;
        HasSecret = hasSecret;
        CompatibleAgentsSummary = compatibleAgentNames.Count > 0
            ? string.Join(" · ", compatibleAgentNames)
            : "—";

        var enabledModels = record.Models.Where(m => m.Enabled).ToList();
        EnabledModelChips = enabledModels.Take(4).Select(m => m.Id).ToList();
        ExtraModelCountText = enabledModels.Count > 4 ? $"+{enabledModels.Count - 4}" : null;

        var isZh = ArcLanguage.Culture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase);
        EnabledModelsCount = enabledModels.Count;
        if (enabledModels.Count == 0)
        {
            ModelsSummaryText = isZh ? "未启用模型" : "No enabled models";
            ModelsTooltipText = ModelsSummaryText;
        }
        else
        {
            var preview = string.Join(", ", enabledModels.Take(2).Select(m => m.Id));
            var suffix = enabledModels.Count > 2 ? "…" : "";
            ModelsSummaryText = isZh
                ? $"{enabledModels.Count} 个模型（{preview}{suffix}）"
                : $"{enabledModels.Count} models ({preview}{suffix})";
            var tooltipItems = enabledModels.Take(20).Select(m => m.Id).ToList();
            if (enabledModels.Count > 20)
            {
                tooltipItems.Add(isZh ? $"…另有 {enabledModels.Count - 20} 个" : $"…+{enabledModels.Count - 20} more");
            }
            ModelsTooltipText = string.Join("\n", tooltipItems);
        }

        _isEnabled = record.Enabled;
    }

    public ModelProviderRecord Record { get; }
    public string Id => Record.Id;
    public string Name => Record.Name;
    public string ProtocolLabel => ProviderProtocolNames.DisplayLabel(Record.Protocol);
    public string BaseUrlDisplay => string.IsNullOrWhiteSpace(Record.BaseUrl) ? "Official Endpoint" : Record.BaseUrl;
    public IReadOnlyList<string> EnabledModelChips { get; }
    public string? ExtraModelCountText { get; }
    public bool HasExtraModels => !string.IsNullOrEmpty(ExtraModelCountText);
    public int EnabledModelsCount { get; }
    public string ModelsSummaryText { get; }
    public string ModelsTooltipText { get; }
    public string CompatibleAgentsSummary { get; }
    public bool HasSecret { get; }
    public bool AllowRemoteTunnel => Record.AllowRemoteTunnel;
    public bool IsTeamProvider =>
        string.Equals(Record.Source, TeamProviderIds.SourceTag, StringComparison.OrdinalIgnoreCase)
        || TeamProviderIds.IsTeamProvider(Record.Id);
    public bool CanEdit => !IsTeamProvider;
    public bool CanToggleEnabled => !IsTeamProvider;
    public string TeamBadgeText => ArcLanguage.Culture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase)
        ? "团队托管"
        : "Team Managed";
    public string TeamBadgeTip => ArcLanguage.Culture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase)
        ? "由所属团队统一托管的只读模型提供商，不可编辑或删除。"
        : "Read-only provider managed by your team. Editing and deletion are disabled.";
    public double RowOpacity => IsEnabled ? 1.0 : 0.6;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RowOpacity))]
    private bool _isEnabled;
    [ObservableProperty] public partial string? TestBadgeText { get; set; }
    [ObservableProperty] public partial bool HasTestBadge { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TestBadgeTone))]
    public partial bool TestSucceeded { get; set; }

    [ObservableProperty] public partial bool IsTesting { get; set; }

    public BadgeTone TestBadgeTone => TestSucceeded ? BadgeTone.Success : BadgeTone.Danger;

    partial void OnIsEnabledChanged(bool value)
    {
        if (IsTeamProvider) return;
        _setEnabled(this, value);
    }

    [RelayCommand]
    private Task ConfigureAsync() => IsTeamProvider ? Task.CompletedTask : _configure(this);

    [RelayCommand]
    private Task TestAsync() => _test(this);
}

/// <summary>Step 2 wizard / inline editor for one managed model provider.</summary>
public sealed partial class ProviderEditorViewModel : ObservableObject
{
    private readonly IModelProviderService _providers;
    private readonly IAgentCatalog _catalog;
    private readonly Action _onClosed;
    private readonly Action? _onChangeTemplate;
    private readonly IFileOpener? _opener;
    private readonly Func<string, Task>? _copyToClipboard;
    private readonly Dictionary<string, string> _headers;
    private readonly DateTimeOffset? _modelsSyncedAt;
    private readonly string? _externalId;
    private readonly string? _source;
    private readonly bool _initialized;
    private string? _firstCompatibleAgentId;

    public ProviderEditorViewModel(
        ModelProviderRecord record,
        bool isNew,
        bool hasSavedSecret,
        IModelProviderService providers,
        IAgentCatalog catalog,
        Action onClosed,
        ProviderPreset? preset = null,
        Action? onChangeTemplate = null,
        IFileOpener? opener = null,
        string? initialApiKey = null,
        Func<string, Task>? copyToClipboard = null)
    {
        _providers = providers;
        _catalog = catalog;
        _onClosed = onClosed;
        _onChangeTemplate = onChangeTemplate;
        _opener = opener;
        _copyToClipboard = copyToClipboard;
        _headers = new Dictionary<string, string>(record.Headers, StringComparer.Ordinal);
        _modelsSyncedAt = record.ModelsSyncedAt;
        _externalId = record.ExternalId;
        _source = record.Source;
        Id = record.Id;
        IsNew = isNew;
        HasSavedSecret = hasSavedSecret;
        Preset = preset;

        if (!string.IsNullOrWhiteSpace(initialApiKey))
        {
            ApiKeyInput = initialApiKey.Trim();
        }

        var isZh = ArcLanguage.Culture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase);
        TemplateBadge = string.IsNullOrWhiteSpace(preset?.Badge) ? "AI" : preset.Badge;
        TemplateLogoId = ProviderTemplateCardViewModel.ResolveLogoId(preset?.Id);
        (TemplateBrandBackground, TemplateBrandBorder, TemplateBrandForeground) = ProviderBrandPalette.CreateBrushes(preset?.AccentHex);
        TemplateTitle = preset is not null
            ? (isZh ? preset.NameZh : preset.Name)
            : (isZh ? "自定义提供商" : "Custom Provider");
        TemplateDescription = preset is not null
            ? (isZh ? (string.IsNullOrWhiteSpace(preset.DescriptionZh) ? preset.Description : preset.DescriptionZh) : preset.Description)
            : (isZh ? "自由配置协议格式、Base URL、密钥与托管模型目录。" : "Configure wire protocol, base URL, API key, and managed model catalog.");
        RequiresApiKey = preset?.RequiresApiKey ?? true;
        KeyPlaceholder = preset?.KeyPlaceholder ?? "sk-...";
        DocsUrl = preset?.DocsUrl;

        Name = record.Name ?? "";
        SelectedProtocol = record.Protocol.ToString();
        BaseUrl = record.BaseUrl ?? "";
        ModelVendor = record.ModelVendor ?? "";
        AuthEnvPreference = string.IsNullOrWhiteSpace(record.AuthEnvPreference) ? "ANTHROPIC_AUTH_TOKEN" : record.AuthEnvPreference;
        IsEnabled = record.Enabled;
        IsolateConfigDir = record.IsolateConfigDir;
        AllowRemoteTunnel = record.AllowRemoteTunnel;
        EnableAutoModeServer = record.EnableAutoModeServer;
        PinToLauncher = isNew;

        ProtocolOptions =
        [
            new SelectOption(nameof(ProviderProtocol.Anthropic), "Anthropic (/v1/messages)"),
            new SelectOption(nameof(ProviderProtocol.OpenAIResponses), "OpenAI Responses (/v1/responses)"),
            new SelectOption(nameof(ProviderProtocol.OpenAIChat), "OpenAI Chat (/v1/chat/completions)"),
            new SelectOption(nameof(ProviderProtocol.Gemini), "Gemini (Custom Base URL)"),
            new SelectOption(nameof(ProviderProtocol.GeminiOfficialKey), "Gemini Official Key (GEMINI_API_KEY)"),
        ];

        AuthEnvOptions =
        [
            new SelectOption("ANTHROPIC_AUTH_TOKEN", "ANTHROPIC_AUTH_TOKEN (Default)"),
            new SelectOption("ANTHROPIC_API_KEY", "ANTHROPIC_API_KEY"),
        ];

        var isAnthropic = record.Protocol == ProviderProtocol.Anthropic;
        foreach (var model in record.Models)
        {
            Models.Add(new ManagedModelRowViewModel(model, isAnthropic, RemoveModelRow, RefreshDerived, record.Protocol));
        }

        _initialized = true;
        RefreshDerived();
    }

    public string Id { get; }
    public bool IsNew { get; }
    public ProviderPreset? Preset { get; }
    public bool IsWizardMode => IsNew && _onChangeTemplate is not null;
    public bool CanChangeTemplate => IsNew && _onChangeTemplate is not null;
    public bool IsReadOnlyTeamProvider =>
        string.Equals(_source, TeamProviderIds.SourceTag, StringComparison.OrdinalIgnoreCase)
        || TeamProviderIds.IsTeamProvider(Id);
    public bool CanDelete => !IsNew && !string.IsNullOrWhiteSpace(Id) && !IsReadOnlyTeamProvider;
    public bool CanCopyShareLink => _copyToClipboard is not null;
    public string CopyShareLinkLabel => ArcLanguage.Culture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase)
        ? "复制配置链接"
        : "Copy Share Link";
    public string TemplateBadge { get; }
    public string TemplateLogoId { get; }
    public IBrush TemplateBrandBackground { get; }
    public IBrush TemplateBrandBorder { get; }
    public IBrush TemplateBrandForeground { get; }
    public string TemplateTitle { get; }
    public string TemplateDescription { get; }
    public bool RequiresApiKey { get; }
    public bool NoKeyRequired => !RequiresApiKey;
    public string KeyPlaceholder { get; }
    public string? DocsUrl { get; }
    public bool HasDocsUrl => !string.IsNullOrWhiteSpace(DocsUrl);

    public IReadOnlyList<SelectOption> ProtocolOptions { get; }
    public IReadOnlyList<SelectOption> AuthEnvOptions { get; }
    public ObservableCollection<ManagedModelRowViewModel> Models { get; } = [];
    public ObservableCollection<string> CompatibleAgents { get; } = [];

    [ObservableProperty] public partial string Name { get; set; }
    [ObservableProperty] public partial string SelectedProtocol { get; set; }
    [ObservableProperty] public partial string BaseUrl { get; set; }
    [ObservableProperty] public partial string ModelVendor { get; set; }
    [ObservableProperty] public partial string AuthEnvPreference { get; set; }
    [ObservableProperty] public partial string ApiKeyInput { get; set; } = "";
    [ObservableProperty] public partial bool HasSavedSecret { get; set; }
    [ObservableProperty] public partial bool IsEnabled { get; set; }
    [ObservableProperty] public partial bool IsolateConfigDir { get; set; }
    [ObservableProperty] public partial bool AllowRemoteTunnel { get; set; }
    [ObservableProperty] public partial bool EnableAutoModeServer { get; set; }
    [ObservableProperty] public partial bool PinToLauncher { get; set; }
    [ObservableProperty] public partial bool IsAdvancedExpanded { get; set; }
    [ObservableProperty] public partial string NewModelId { get; set; } = "";
    [ObservableProperty] public partial bool ShowPreview { get; set; } = true;
    [ObservableProperty] public partial string PreviewText { get; set; } = "";
    [ObservableProperty] public partial string CompatibleSummary { get; set; } = "";
    [ObservableProperty] public partial string AdvancedSummaryText { get; set; } = "";
    [ObservableProperty] public partial string EnabledModelsCountText { get; set; } = "";
    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial string? StatusMessage { get; set; }
    [ObservableProperty] public partial bool StatusIsError { get; set; }
    [ObservableProperty] public partial bool StatusIsSuccess { get; set; }

    public bool HasStatus => !string.IsNullOrWhiteSpace(StatusMessage);
    public AlertTone StatusTone => StatusIsError ? AlertTone.Danger : StatusIsSuccess ? AlertTone.Success : AlertTone.Info;
    public bool IsAnthropicProtocol => SelectedProtocol == nameof(ProviderProtocol.Anthropic);
    public bool IsBaseUrlEditable => SelectedProtocol != nameof(ProviderProtocol.GeminiOfficialKey);

    partial void OnNameChanged(string value) => RefreshDerived();
    partial void OnBaseUrlChanged(string value) => RefreshDerived();
    partial void OnAuthEnvPreferenceChanged(string value) => RefreshDerived();
    partial void OnIsolateConfigDirChanged(bool value) => RefreshDerived();
    partial void OnAllowRemoteTunnelChanged(bool value) => RefreshDerived();
    partial void OnEnableAutoModeServerChanged(bool value) => RefreshDerived();
    partial void OnStatusMessageChanged(string? value) => OnPropertyChanged(nameof(HasStatus));
    partial void OnStatusIsErrorChanged(bool value) => OnPropertyChanged(nameof(StatusTone));
    partial void OnStatusIsSuccessChanged(bool value) => OnPropertyChanged(nameof(StatusTone));

    private ProviderProtocol CurrentProtocol() =>
        Enum.TryParse<ProviderProtocol>(SelectedProtocol, out var p) ? p : ProviderProtocol.Anthropic;

    partial void OnSelectedProtocolChanged(string value)
    {
        if (!_initialized) return;
        OnPropertyChanged(nameof(IsAnthropicProtocol));
        OnPropertyChanged(nameof(IsBaseUrlEditable));
        var proto = CurrentProtocol();
        var specs = Models.Select(m => m.ToSpec()).ToList();
        Models.Clear();
        foreach (var spec in specs)
        {
            Models.Add(new ManagedModelRowViewModel(spec, IsAnthropicProtocol, RemoveModelRow, RefreshDerived, proto));
        }
        RefreshDerived();
    }

    private void RemoveModelRow(ManagedModelRowViewModel row)
    {
        Models.Remove(row);
        RefreshDerived();
    }

    [RelayCommand]
    private void ToggleAdvanced() => IsAdvancedExpanded = !IsAdvancedExpanded;

    [RelayCommand]
    private void TogglePreview()
    {
        ShowPreview = !ShowPreview;
        if (ShowPreview) RefreshDerived();
    }

    [RelayCommand]
    private void OpenDocs()
    {
        if (!string.IsNullOrWhiteSpace(DocsUrl))
        {
            _opener?.OpenUrl(DocsUrl);
        }
    }

    [RelayCommand]
    private void ChangeTemplate() => _onChangeTemplate?.Invoke();

    [RelayCommand]
    private void AddModel()
    {
        var id = NewModelId.Trim();
        if (id.Length == 0) return;
        if (Models.Any(m => string.Equals(m.Id, id, StringComparison.Ordinal)))
        {
            StatusIsSuccess = false;
            StatusIsError = true;
            StatusMessage = $"Model '{id}' is already in the list.";
            return;
        }
        var proto = CurrentProtocol();
        Models.Add(new ManagedModelRowViewModel(
            new ManagedModelSpec
            {
                Id = id,
                Enabled = true,
                SupportedEfforts = ModelEffortInference.InferEfforts(id, proto),
            },
            IsAnthropicProtocol,
            RemoveModelRow,
            RefreshDerived,
            proto));
        NewModelId = "";
        StatusIsError = false;
        StatusIsSuccess = false;
        StatusMessage = null;
        RefreshDerived();
    }

    [RelayCommand]
    private void AutoFillEfforts()
    {
        if (Models.Count == 0) return;
        var proto = CurrentProtocol();
        foreach (var row in Models)
        {
            row.ApplyEfforts(ModelEffortInference.InferEfforts(row.Id, proto), notify: false);
        }
        var isZh = ArcLanguage.Culture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase);
        StatusIsError = false;
        StatusIsSuccess = true;
        StatusMessage = isZh
            ? $"已为 {Models.Count} 个模型智能填充推荐思考强度（点击保存生效）。"
            : $"Auto-filled recommended thinking efforts for {Models.Count} models (click Save to apply).";
        RefreshDerived();
    }

    [RelayCommand]
    private async Task TestConnectionAsync()
    {
        IsBusy = true;
        StatusIsError = false;
        StatusIsSuccess = false;
        StatusMessage = "Testing connection...";
        try
        {
            var draft = BuildRecord();
            var overrideKey = string.IsNullOrWhiteSpace(ApiKeyInput) ? null : ApiKeyInput.Trim();
            var result = await _providers.TestConnectionAsync(draft, overrideKey);
            StatusIsError = !result.Succeeded;
            StatusIsSuccess = result.Succeeded;
            StatusMessage = result.Succeeded
                ? $"Connected ({result.LatencyMs} ms{(result.DiscoveredModelCount is > 0 ? $" · {result.DiscoveredModelCount} models" : "")})"
                : $"Failed: {result.ErrorMessage}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task FetchModelsAsync()
    {
        IsBusy = true;
        StatusIsError = false;
        StatusIsSuccess = false;
        StatusMessage = "Fetching remote models...";
        try
        {
            var draft = BuildRecord();
            var overrideKey = string.IsNullOrWhiteSpace(ApiKeyInput) ? null : ApiKeyInput.Trim();
            var remote = await _providers.FetchRemoteModelsAsync(draft, overrideKey);
            var added = 0;
            var backfilled = 0;
            foreach (var spec in remote)
            {
                var existing = Models.FirstOrDefault(m => string.Equals(m.Id, spec.Id, StringComparison.Ordinal));
                if (existing is not null)
                {
                    existing.BackfillContextWindow(spec.ContextWindow);
                    if (existing.IsAutoEfforts)
                    {
                        var efforts = spec.SupportedEfforts is { Count: > 0 }
                            ? spec.SupportedEfforts
                            : ModelEffortInference.InferEfforts(spec.Id, draft.Protocol);
                        existing.ApplyEfforts(efforts, notify: false);
                        backfilled++;
                    }
                    continue;
                }
                if (spec.SupportedEfforts is not { Count: > 0 })
                {
                    spec.SupportedEfforts = ModelEffortInference.InferEfforts(spec.Id, draft.Protocol);
                }
                Models.Add(new ManagedModelRowViewModel(spec, IsAnthropicProtocol, RemoveModelRow, RefreshDerived, draft.Protocol));
                added++;
            }
            StatusIsError = remote.Count == 0;
            StatusIsSuccess = remote.Count > 0;
            StatusMessage = remote.Count == 0
                ? "No models returned by endpoint."
                : backfilled > 0
                    ? $"Fetched {remote.Count} models ({added} added, {backfilled} efforts updated)."
                    : $"Fetched {remote.Count} models ({added} added).";
            RefreshDerived();
        }
        catch (Exception ex)
        {
            StatusIsSuccess = false;
            StatusIsError = true;
            StatusMessage = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (IsReadOnlyTeamProvider) return;
        if (string.IsNullOrWhiteSpace(Name))
        {
            StatusIsSuccess = false;
            StatusIsError = true;
            StatusMessage = "Provider name is required.";
            return;
        }
        IsBusy = true;
        try
        {
            var record = BuildRecord();
            var keyToWrite = string.IsNullOrWhiteSpace(ApiKeyInput) ? null : ApiKeyInput.Trim();
            var saved = await _providers.SaveAsync(record, keyToWrite);
            if (IsNew && PinToLauncher && !string.IsNullOrWhiteSpace(_firstCompatibleAgentId))
            {
                var defaultModel = saved.Models.FirstOrDefault(m => m.Enabled)?.Id;
                _providers.PinPreset(new PinnedLaunchPreset
                {
                    AgentId = _firstCompatibleAgentId,
                    BackendRef = AgentBackendRefs.Provider(saved.Id),
                    ModelId = defaultModel,
                });
            }
            _onClosed();
        }
        catch (Exception ex)
        {
            StatusIsSuccess = false;
            StatusIsError = true;
            StatusMessage = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task DeleteAsync()
    {
        if (!CanDelete) return;
        IsBusy = true;
        try
        {
            await _providers.RemoveAsync(Id);
            _onClosed();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task CopyShareLinkAsync()
    {
        if (_copyToClipboard is null) return;
        try
        {
            var shareUri = ProviderImportLink.BuildShareUri(BuildRecord());
            await _copyToClipboard(shareUri);
            var isZh = ArcLanguage.Culture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase);
            StatusIsError = false;
            StatusIsSuccess = true;
            StatusMessage = isZh
                ? "已复制不含密钥的配置链接（octopus://provider/import），可直接分享给团队。"
                : "Copied secret-free provider link (octopus://provider/import) to clipboard.";
        }
        catch (Exception ex)
        {
            StatusIsSuccess = false;
            StatusIsError = true;
            StatusMessage = ex.Message;
        }
    }

    [RelayCommand]
    private void Cancel() => _onClosed();

    private ModelProviderRecord BuildRecord()
    {
        var protocol = Enum.TryParse<ProviderProtocol>(SelectedProtocol, out var p) ? p : ProviderProtocol.Anthropic;
        return new ModelProviderRecord
        {
            Id = Id,
            Name = (Name ?? "").Trim(),
            Protocol = protocol,
            BaseUrl = (BaseUrl ?? "").Trim().TrimEnd('/'),
            ModelVendor = string.IsNullOrWhiteSpace(ModelVendor) ? null : ModelVendor.Trim(),
            AuthEnvPreference = protocol == ProviderProtocol.Anthropic ? AuthEnvPreference : null,
            Headers = new Dictionary<string, string>(_headers, StringComparer.Ordinal),
            Enabled = IsEnabled,
            IsolateConfigDir = IsolateConfigDir,
            AllowRemoteTunnel = AllowRemoteTunnel,
            EnableAutoModeServer = protocol == ProviderProtocol.Anthropic && EnableAutoModeServer,
            ExternalId = _externalId,
            Source = _source,
            Models = Models.Select(m => m.ToSpec()).ToList(),
            ModelsSyncedAt = _modelsSyncedAt,
        };
    }

    private void RefreshDerived()
    {
        if (!_initialized) return;
        var draft = BuildRecord();
        var compatDefs = _catalog.Definitions
            .Where(d => d.ProviderSupport?.SupportsProtocol(draft.Protocol) == true)
            .ToList();
        _firstCompatibleAgentId = compatDefs.FirstOrDefault()?.Id;

        CompatibleAgents.Clear();
        foreach (var def in compatDefs)
        {
            CompatibleAgents.Add(def.Name);
        }

        CompatibleSummary = compatDefs.Count > 0
            ? string.Join(" · ", compatDefs.Select(d => d.Name))
            : "—";

        var enabledCount = Models.Count(m => m.IsEnabled);
        EnabledModelsCountText = $"{enabledCount} / {Models.Count}";

        var isZh = ArcLanguage.Culture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase);
        var isoPart = IsolateConfigDir ? (isZh ? "目录隔离" : "Isolated dir") : (isZh ? "共享目录" : "Shared dir");
        var tunnelPart = AllowRemoteTunnel ? (isZh ? "⚡ 隧道已开" : "⚡ Tunnel on") : (isZh ? "仅本机" : "Local only");
        AdvancedSummaryText = $"{isoPart} · {tunnelPart}";

        PreviewText = ProviderMaterializer.BuildPreviewText(draft);
    }
}

/// <summary>Settings → AI Capabilities → Model Providers page (Scheme B: clean card grid + 2-step template gallery wizard).</summary>
public sealed partial class ProvidersSettingsViewModel : ObservableObject, IDisposable
{
    private const string CategoryAll = "all";
    private const string CategoryFeatured = "featured";
    private const string AgentAll = "all";

    private static readonly string[] FeaturedAgentFilterIds = ["claude", "codex", "opencode", "gemini"];

    private readonly IModelProviderService _providers;
    private readonly IAgentCatalog _catalog;
    private readonly IAgentScanner _scanner;
    private readonly CoWorkIntegrationService? _cowork;
    private readonly IFileOpener? _opener;
    private readonly ProviderDeepLinkImporter? _importer;
    private readonly ProviderImportDraftBridge? _draftBridge;
    private readonly IWindowAccessor? _windows;
    private readonly Shell.ISettingsNavigator? _navigator;
    private readonly TeamSyncService? _teamSync;
    private readonly ITeamConfigService? _teamConfig;
    private bool _suppressTeamSelect;
    private int _reloadVersion;
    private volatile bool _disposed;
    private string _selectedCategory = CategoryAll;
    private string _selectedAgentFilter = AgentAll;

    public ProvidersSettingsViewModel(
        IModelProviderService providers,
        IAgentCatalog catalog,
        IAgentScanner scanner,
        CoWorkIntegrationService? cowork = null,
        IFileOpener? opener = null,
        ProviderDeepLinkImporter? importer = null,
        ProviderImportDraftBridge? draftBridge = null,
        IWindowAccessor? windows = null,
        Shell.ISettingsNavigator? navigator = null,
        TeamSyncService? teamSync = null,
        ITeamConfigService? teamConfig = null)
    {
        _providers = providers;
        _catalog = catalog;
        _scanner = scanner;
        _cowork = cowork;
        _opener = opener;
        _importer = importer;
        _draftBridge = draftBridge;
        _windows = windows;
        _navigator = navigator;
        _teamSync = teamSync;
        _teamConfig = teamConfig;

        RebuildPresetCollections();

        _providers.Changed += OnProvidersChanged;
        _scanner.Changed += OnScannerChanged;
        _cowork?.Changed += OnCoWorkChanged;
        _teamSync?.Changed += OnTeamPolicyChanged;
        _teamConfig?.Changed += OnTeamPolicyChanged;
        _draftBridge?.DraftRequested += OnDraftRequested;

        ArcLanguage.Changed += OnLanguageChanged;
        UpdateCoWorkUi();
        UpdateTeamPolicyUi();
        _ = ReloadCardsAsync();
        if (_cowork is not null)
        {
            _ = RefreshCoWorkAsync();
        }
        if (_draftBridge?.TakePending() is { } pendingDraft)
        {
            OpenEditorWithDraft(pendingDraft);
        }
    }

    public ObservableCollection<ProviderPresetChipViewModel> Presets { get; } = [];
    public ObservableCollection<ProviderTemplateFilterChipViewModel> CategoryChips { get; } = [];
    public ObservableCollection<ProviderTemplateFilterChipViewModel> AgentFilterChips { get; } = [];
    public ObservableCollection<ProviderTemplateCardViewModel> FilteredTemplates { get; } = [];
    public ObservableCollection<ProviderCardViewModel> Cards { get; } = [];
    public ObservableCollection<ProviderCardGroupViewModel> CardGroups { get; } = [];
    public ObservableCollection<SelectOption> CoWorkTeamOptions { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEditing))]
    [NotifyPropertyChangedFor(nameof(ShowMainList))]
    [NotifyPropertyChangedFor(nameof(ShowTemplateGallery))]
    [NotifyPropertyChangedFor(nameof(ShowEditor))]
    public partial ProviderEditorViewModel? Editor { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowMainList))]
    [NotifyPropertyChangedFor(nameof(ShowTemplateGallery))]
    [NotifyPropertyChangedFor(nameof(ShowEditor))]
    public partial bool IsPickingTemplate { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveTemplateFilters))]
    public partial string TemplateSearchQuery { get; set; } = "";

    [ObservableProperty] public partial bool ShowCoWorkCard { get; private set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CoWorkBadgeTone))]
    public partial bool IsCoWorkBound { get; private set; }
    public BadgeTone CoWorkBadgeTone => IsCoWorkBound ? BadgeTone.Success : BadgeTone.Neutral;
    [ObservableProperty] public partial bool IsCoWorkBusy { get; private set; }
    [ObservableProperty] public partial bool HasCoWorkTeams { get; private set; }
    [ObservableProperty] public partial string CoWorkBadgeText { get; private set; } = "";
    [ObservableProperty] public partial string CoWorkTitleText { get; private set; } = "";
    [ObservableProperty] public partial string CoWorkSummaryText { get; private set; } = "";
    [ObservableProperty] public partial string? CoWorkMessage { get; private set; }
    [ObservableProperty] public partial bool HasCoWorkMessage { get; private set; }
    [ObservableProperty] public partial string? SelectedCoWorkTeamId { get; set; }

    [ObservableProperty] public partial bool HasTeamPolicyNotice { get; private set; }
    [ObservableProperty] public partial string TeamPolicyTitleText { get; private set; } = "";
    [ObservableProperty] public partial string TeamPolicySummaryText { get; private set; } = "";
    [ObservableProperty] public partial AlertTone TeamPolicyTone { get; private set; } = AlertTone.Warning;

    public bool IsEditing => Editor is not null;
    public bool ShowMainList => !IsPickingTemplate && !IsEditing;
    public bool ShowTemplateGallery => IsPickingTemplate && !IsEditing;
    public bool ShowEditor => IsEditing;
    public bool IsEmpty => Cards.Count == 0;
    public bool HasFilteredTemplates => FilteredTemplates.Count > 0;
    public bool HasActiveTemplateFilters =>
        !string.IsNullOrWhiteSpace(TemplateSearchQuery)
        || _selectedCategory != CategoryAll
        || _selectedAgentFilter != AgentAll;
    public bool CanImportFromLink => _importer is not null;
    public string ImportFromLinkLabel => IsZh() ? "从链接导入" : "Import Link";

    partial void OnTemplateSearchQueryChanged(string value) => RefreshFilteredTemplates();

    partial void OnSelectedCoWorkTeamIdChanged(string? value)
    {
        if (_suppressTeamSelect || string.IsNullOrWhiteSpace(value) || _cowork is null) return;
        _ = SwitchCoWorkTeamAsync(value);
    }

    [RelayCommand]
    private void StartAddWizard()
    {
        Editor = null;
        IsPickingTemplate = true;
        RefreshFilteredTemplates();
    }

    [RelayCommand]
    private Task ImportFromLinkAsync() =>
        _importer is null ? Task.CompletedTask : _importer.PromptPasteAndImportAsync();

    [RelayCommand]
    private void CancelWizard()
    {
        IsPickingTemplate = false;
        Editor = null;
    }

    [RelayCommand]
    private void ResetTemplateFilters()
    {
        _selectedCategory = CategoryAll;
        _selectedAgentFilter = AgentAll;
        TemplateSearchQuery = "";
        UpdateFilterChipSelection();
        RefreshFilteredTemplates();
    }

    [RelayCommand]
    private void OpenCoWorkBindPage()
    {
        if (_cowork?.GetBindPageUrl() is { } url)
        {
            _opener?.OpenUrl(url);
        }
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
        finally
        {
            UiContext.PostToUi(() =>
            {
                IsCoWorkBusy = false;
                UpdateCoWorkUi();
            });
        }
    }

    [RelayCommand]
    private async Task SyncCoWorkModelsAsync()
    {
        if (_cowork is null || IsCoWorkBusy) return;
        IsCoWorkBusy = true;
        CoWorkMessage = null;
        HasCoWorkMessage = false;
        try
        {
            var isZh = IsZh();
            var result = await _cowork.SyncProvidersAsync();
            UiContext.PostToUi(() =>
            {
                CoWorkMessage = result switch
                {
                    ProviderSyncOk(var count) => isZh
                        ? $"已同步 CoWork 模型提供商（共发现 {count} 个模型）"
                        : $"Synced CoWork model providers ({count} models discovered).",
                    ProviderSyncFailed(var err) => isZh
                        ? $"同步失败：{err ?? "请检查 CoWork 绑定状态"}"
                        : $"Sync failed: {err ?? "check CoWork binding"}",
                };
                HasCoWorkMessage = true;
            });
        }
        finally
        {
            UiContext.PostToUi(() =>
            {
                IsCoWorkBusy = false;
                UpdateCoWorkUi();
            });
        }
    }

    private async Task SwitchCoWorkTeamAsync(string teamId)
    {
        if (_cowork is null) return;
        IsCoWorkBusy = true;
        try
        {
            var isZh = IsZh();
            var (ok, err) = await _cowork.SelectTeamAsync(teamId);
            UiContext.PostToUi(() =>
            {
                if (!ok)
                {
                    CoWorkMessage = isZh ? $"切换 Team 失败：{err}" : $"Failed to switch Team: {err}";
                    HasCoWorkMessage = true;
                }
            });
        }
        finally
        {
            UiContext.PostToUi(() =>
            {
                IsCoWorkBusy = false;
                UpdateCoWorkUi();
            });
        }
    }

    public string CoWorkTopUpLabel => IsZh() ? "充值" : "Top Up";

    public bool CanOpenWallet => _navigator is not null && IsCoWorkBound;

    partial void OnIsCoWorkBoundChanged(bool value) => OnPropertyChanged(nameof(CanOpenWallet));

    [RelayCommand]
    private void OpenWallet()
    {
        _navigator?.OpenSettings("wallet");
    }

    private void OnCoWorkChanged(object? sender, EventArgs e) => UiContext.PostToUi(() =>
    {
        if (!_disposed) UpdateCoWorkUi();
    });

    private void UpdateCoWorkUi()
    {
        if (_disposed) return;
        if (_cowork is null)
        {
            ShowCoWorkCard = false;
            return;
        }

        var isZh = IsZh();
        var status = _cowork.Status;
        if (!_cowork.IsSignedIn)
        {
            ShowCoWorkCard = true;
            IsCoWorkBound = false;
            HasCoWorkTeams = false;
            CoWorkTitleText = isZh ? "CoWork 模型额度" : "CoWork Model Quota";
            CoWorkBadgeText = isZh ? "未登录 Octopus" : "Sign in required";
            CoWorkSummaryText = isZh
                ? "请先点击右上角登录 Octopus 账号，再在账号设置中一对一绑定 CoWork 使用模型余额。"
                : "Sign in to your Octopus account first, then link CoWork 1:1 to spend your CoWork model balance.";
            return;
        }

        if (status is { Enabled: false })
        {
            ShowCoWorkCard = false;
            return;
        }

        ShowCoWorkCard = true;
        CoWorkTitleText = isZh ? "CoWork 模型额度" : "CoWork Model Quota";
        OnPropertyChanged(nameof(CoWorkTopUpLabel));
        OnPropertyChanged(nameof(CanOpenWallet));
        if (status is not { Bound: true })
        {
            IsCoWorkBound = false;
            HasCoWorkTeams = false;
            CoWorkBadgeText = isZh ? "未绑定" : "Not linked";
            CoWorkSummaryText = isZh
                ? "绑定 CoWork 后，桌面端自动启用本机代理与短命委托令牌，所有编码智能体可直接消耗所选 Team 的 CoWork 余额。"
                : "Link your CoWork account to use its balance across all coding agents via a local auto-refreshing proxy.";
            return;
        }

        IsCoWorkBound = true;
        var reauth = status.Status == "revoked" || status.Error == "cowork_reauth_required";
        CoWorkBadgeText = reauth
            ? (isZh ? "需重新授权" : "Re-link required")
            : status.Wallet is { } w
                ? $"${w.AvailableBalance:F2}"
                : (isZh ? "已绑定" : "Linked");

        var identity = status.CoWorkDisplayName ?? status.CoWorkEmail ?? status.CoWorkUserId ?? "CoWork";
        var teamPart = string.IsNullOrWhiteSpace(status.SelectedTeamName)
            ? ""
            : $" · Team: {status.SelectedTeamName}";
        var walletPart = status.Wallet is { } wallet
            ? (isZh
                ? $" · 可用 ${wallet.AvailableBalance:F2}（现金 ${wallet.CashBalance:F2} / 赠送 ${wallet.GiftBalance:F2}）"
                : $" · Balance ${wallet.AvailableBalance:F2} (Cash ${wallet.CashBalance:F2} / Gift ${wallet.GiftBalance:F2})")
            : "";
        CoWorkSummaryText = reauth
            ? (isZh ? $"{identity} 的 CoWork 授权已失效，请前往网页重新绑定。" : $"CoWork authorization for {identity} expired. Please re-link.")
            : $"{identity}{teamPart}{walletPart}";

        _suppressTeamSelect = true;
        try
        {
            CoWorkTeamOptions.Clear();
            foreach (var t in _cowork.Teams)
            {
                CoWorkTeamOptions.Add(new SelectOption(t.Id, $"{t.Name} ({t.Role})"));
            }

            HasCoWorkTeams = CoWorkTeamOptions.Count > 0;
            SelectedCoWorkTeamId = status.SelectedTeamId;
        }
        finally
        {
            _suppressTeamSelect = false;
        }
    }

    private static bool IsZh() => ArcLanguage.Culture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase);

    [RelayCommand]
    private void AddCustom()
    {
        var blank = new ModelProviderRecord
        {
            Name = "Custom Provider",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "https://api.anthropic.com",
            AuthEnvPreference = "ANTHROPIC_AUTH_TOKEN",
            Enabled = true,
            IsolateConfigDir = true,
            AllowRemoteTunnel = true,
        };
        IsPickingTemplate = false;
        Editor = new ProviderEditorViewModel(
            blank,
            isNew: true,
            hasSavedSecret: false,
            _providers,
            _catalog,
            CloseEditor,
            preset: null,
            onChangeTemplate: ReturnToTemplateGallery,
            opener: _opener,
            copyToClipboard: CopyTextAsync);
    }

    private void CreateFromPreset(ProviderPreset preset)
    {
        var record = ProviderPresets.CreateRecord(preset, preferChinese: IsZh());
        IsPickingTemplate = false;
        Editor = new ProviderEditorViewModel(
            record,
            isNew: true,
            hasSavedSecret: false,
            _providers,
            _catalog,
            CloseEditor,
            preset: preset,
            onChangeTemplate: ReturnToTemplateGallery,
            opener: _opener,
            copyToClipboard: CopyTextAsync);
    }

    private void OnDraftRequested(object? sender, ProviderEditorDraftRequest request) =>
        UiContext.PostToUi(() =>
        {
            if (!_disposed) OpenEditorWithDraft(request);
        });

    public void OpenEditorWithDraft(ProviderEditorDraftRequest request)
    {
        IsPickingTemplate = false;
        Editor = new ProviderEditorViewModel(
            request.Record,
            isNew: request.IsNew,
            hasSavedSecret: !request.IsNew && !string.IsNullOrWhiteSpace(request.Record.Id),
            _providers,
            _catalog,
            CloseEditor,
            preset: null,
            onChangeTemplate: null,
            opener: _opener,
            initialApiKey: request.InitialApiKey,
            copyToClipboard: CopyTextAsync);
    }

    private void ReturnToTemplateGallery()
    {
        Editor = null;
        IsPickingTemplate = true;
    }

    private async Task OpenEditorAsync(ProviderCardViewModel card)
    {
        if (card.IsTeamProvider) return;
        var fresh = _providers.Find(card.Id) ?? card.Record;
        if (TeamSyncService.IsAnyTeamProvider(fresh)) return;
        var hasSecret = await _providers.HasSecretAsync(fresh.Id);
        if (_disposed) return;
        UiContext.Run(() =>
        {
            if (_disposed) return;
            IsPickingTemplate = false;
            Editor = new ProviderEditorViewModel(
                fresh,
                isNew: false,
                hasSavedSecret: hasSecret,
                _providers,
                _catalog,
                CloseEditor,
                preset: null,
                onChangeTemplate: null,
                opener: _opener,
                copyToClipboard: CopyTextAsync);
        });
    }

    private async Task CopyTextAsync(string text)
    {
        if (_windows?.Window is { } window && TopLevel.GetTopLevel(window)?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(text);
        }
    }

    private void CloseEditor()
    {
        IsPickingTemplate = false;
        Editor = null;
    }

    private void SelectCategory(string categoryId)
    {
        _selectedCategory = categoryId;
        UpdateFilterChipSelection();
        RefreshFilteredTemplates();
    }

    private void SelectAgentFilter(string agentId)
    {
        _selectedAgentFilter = agentId;
        UpdateFilterChipSelection();
        RefreshFilteredTemplates();
    }

    private void UpdateFilterChipSelection()
    {
        foreach (var chip in CategoryChips)
        {
            chip.IsSelected = chip.Id == _selectedCategory;
        }
        foreach (var chip in AgentFilterChips)
        {
            chip.IsSelected = chip.Id == _selectedAgentFilter;
        }
        OnPropertyChanged(nameof(HasActiveTemplateFilters));
    }

    private void RebuildPresetCollections()
    {
        var isZh = IsZh();

        Presets.Clear();
        foreach (var preset in ProviderPresets.All)
        {
            Presets.Add(new ProviderPresetChipViewModel(preset, CreateFromPreset));
        }

        CategoryChips.Clear();
        CategoryChips.Add(new ProviderTemplateFilterChipViewModel(CategoryAll, isZh ? "全部模版" : "All", ProviderPresets.All.Count, _selectedCategory == CategoryAll, SelectCategory));
        CategoryChips.Add(new ProviderTemplateFilterChipViewModel(CategoryFeatured, isZh ? "常用推荐" : "Popular", ProviderPresets.All.Count(p => p.IsFeatured), _selectedCategory == CategoryFeatured, SelectCategory));
        CategoryChips.Add(new ProviderTemplateFilterChipViewModel(nameof(ProviderPresetCategory.Domestic), isZh ? "国产主力" : "China", ProviderPresets.All.Count(p => p.Category == ProviderPresetCategory.Domestic), _selectedCategory == nameof(ProviderPresetCategory.Domestic), SelectCategory));
        CategoryChips.Add(new ProviderTemplateFilterChipViewModel(nameof(ProviderPresetCategory.Official), isZh ? "国际官方" : "Official", ProviderPresets.All.Count(p => p.Category == ProviderPresetCategory.Official), _selectedCategory == nameof(ProviderPresetCategory.Official), SelectCategory));
        CategoryChips.Add(new ProviderTemplateFilterChipViewModel(nameof(ProviderPresetCategory.Gateway), isZh ? "聚合 / 中转" : "Gateways", ProviderPresets.All.Count(p => p.Category == ProviderPresetCategory.Gateway), _selectedCategory == nameof(ProviderPresetCategory.Gateway), SelectCategory));
        CategoryChips.Add(new ProviderTemplateFilterChipViewModel(nameof(ProviderPresetCategory.Local), isZh ? "本地运行" : "Local", ProviderPresets.All.Count(p => p.Category == ProviderPresetCategory.Local), _selectedCategory == nameof(ProviderPresetCategory.Local), SelectCategory));
        CategoryChips.Add(new ProviderTemplateFilterChipViewModel(nameof(ProviderPresetCategory.Custom), isZh ? "自定义协议" : "Custom", ProviderPresets.All.Count(p => p.Category == ProviderPresetCategory.Custom), _selectedCategory == nameof(ProviderPresetCategory.Custom), SelectCategory));

        AgentFilterChips.Clear();
        AgentFilterChips.Add(new ProviderTemplateFilterChipViewModel(AgentAll, isZh ? "全部" : "All", 0, _selectedAgentFilter == AgentAll, SelectAgentFilter));
        foreach (var agentId in FeaturedAgentFilterIds)
        {
            var def = _catalog.Definitions.FirstOrDefault(d => string.Equals(d.Id, agentId, StringComparison.OrdinalIgnoreCase));
            if (def?.ProviderSupport is null) continue;
            AgentFilterChips.Add(new ProviderTemplateFilterChipViewModel(
                def.Id,
                def.Name,
                0,
                string.Equals(_selectedAgentFilter, def.Id, StringComparison.OrdinalIgnoreCase),
                SelectAgentFilter));
        }

        RefreshFilteredTemplates();
    }

    private void RefreshFilteredTemplates()
    {
        var isZh = IsZh();
        var query = (TemplateSearchQuery ?? "").Trim();
        var selectedAgentDef = _selectedAgentFilter == AgentAll
            ? null
            : _catalog.Definitions.FirstOrDefault(d => string.Equals(d.Id, _selectedAgentFilter, StringComparison.OrdinalIgnoreCase));

        FilteredTemplates.Clear();
        foreach (var preset in ProviderPresets.All)
        {
            if (_selectedCategory == CategoryFeatured && !preset.IsFeatured) continue;
            if (_selectedCategory != CategoryAll && _selectedCategory != CategoryFeatured
                && !string.Equals(preset.Category.ToString(), _selectedCategory, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (selectedAgentDef?.ProviderSupport is { } cap && !cap.SupportsProtocol(preset.Protocol))
            {
                continue;
            }

            if (query.Length > 0 && !MatchesTemplateQuery(preset, query))
            {
                continue;
            }

            var compatNames = _catalog.Definitions
                .Where(d => d.ProviderSupport?.SupportsProtocol(preset.Protocol) == true)
                .Select(d => d.Name)
                .ToList();

            FilteredTemplates.Add(new ProviderTemplateCardViewModel(preset, compatNames, isZh, CreateFromPreset));
        }

        OnPropertyChanged(nameof(HasFilteredTemplates));
        OnPropertyChanged(nameof(HasActiveTemplateFilters));
    }

    private static bool MatchesTemplateQuery(ProviderPreset preset, string query)
    {
        return preset.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
            || preset.NameZh.Contains(query, StringComparison.OrdinalIgnoreCase)
            || preset.Description.Contains(query, StringComparison.OrdinalIgnoreCase)
            || preset.DescriptionZh.Contains(query, StringComparison.OrdinalIgnoreCase)
            || preset.BaseUrl.Contains(query, StringComparison.OrdinalIgnoreCase)
            || ProviderProtocolNames.DisplayLabel(preset.Protocol).Contains(query, StringComparison.OrdinalIgnoreCase)
            || preset.DefaultModels.Any(m => m.Id.Contains(query, StringComparison.OrdinalIgnoreCase)
                || (m.DisplayName?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false));
    }

    private async Task TestCardAsync(ProviderCardViewModel card)
    {
        card.IsTesting = true;
        card.HasTestBadge = false;
        try
        {
            var result = await _providers.TestConnectionAsync(card.Record);
            UiContext.PostToUi(() =>
            {
                card.TestSucceeded = result.Succeeded;
                card.TestBadgeText = result.Succeeded ? $"{result.LatencyMs} ms" : (result.ErrorMessage ?? "Failed");
                card.HasTestBadge = true;
            });
        }
        finally
        {
            UiContext.PostToUi(() => card.IsTesting = false);
        }
    }

    private void SetCardEnabled(ProviderCardViewModel card, bool enabled)
    {
        if (card.IsTeamProvider) return;
        if (card.Record.Enabled != enabled)
        {
            _providers.SetEnabled(card.Id, enabled);
        }
    }

    private async Task ReloadCardsAsync()
    {
        if (_disposed) return;
        var version = Interlocked.Increment(ref _reloadVersion);
        var list = _providers.ListProviders();
        Dictionary<string, bool> secretFlags = [with(StringComparer.Ordinal)];
        foreach (var p in list)
        {
            if (_disposed || version != Volatile.Read(ref _reloadVersion)) return;
            secretFlags[p.Id] = await _providers.HasSecretAsync(p.Id);
        }

        if (_disposed || version != Volatile.Read(ref _reloadVersion)) return;
        var installedIds = _scanner.Current.Installations.Select(i => i.AgentId).ToHashSet(StringComparer.Ordinal);
        UiContext.PostToUi(() =>
        {
            if (_disposed || version != Volatile.Read(ref _reloadVersion)) return;
            Cards.Clear();
            CardGroups.Clear();
            var grouped = new Dictionary<ProviderProtocol, List<ProviderCardViewModel>>();
            foreach (var p in list)
            {
                var compat = _catalog.Definitions
                    .Where(d => d.ProviderSupport?.SupportsProtocol(p.Protocol) == true
                        && (installedIds.Count == 0 || installedIds.Contains(d.Id)))
                    .Select(d => d.Name)
                    .ToList();
                var card = new ProviderCardViewModel(
                    p,
                    compat,
                    secretFlags.GetValueOrDefault(p.Id),
                    OpenEditorAsync,
                    TestCardAsync,
                    SetCardEnabled);
                Cards.Add(card);
                if (!grouped.TryGetValue(p.Protocol, out var bucket))
                {
                    bucket = [];
                    grouped[p.Protocol] = bucket;
                }
                bucket.Add(card);
            }

            ProviderProtocol[] order =
            [
                ProviderProtocol.Anthropic,
                ProviderProtocol.OpenAIResponses,
                ProviderProtocol.OpenAIChat,
                ProviderProtocol.Gemini,
                ProviderProtocol.GeminiOfficialKey,
            ];
            foreach (var proto in order)
            {
                if (grouped.TryGetValue(proto, out var bucket) && bucket.Count > 0)
                {
                    CardGroups.Add(new ProviderCardGroupViewModel(
                        proto,
                        ProviderProtocolNames.DisplayLabel(proto),
                        bucket));
                }
            }
            OnPropertyChanged(nameof(IsEmpty));
        });
    }

    private void OnProvidersChanged(object? sender, EventArgs e)
    {
        if (!_disposed) _ = ReloadCardsAsync();
    }

    private void OnScannerChanged(object? sender, EventArgs e)
    {
        if (!_disposed) _ = ReloadCardsAsync();
    }

    private void OnTeamPolicyChanged(object? sender, EventArgs e) => UiContext.PostToUi(() =>
    {
        if (!_disposed) UpdateTeamPolicyUi();
    });

    public void UpdateTeamPolicyUi()
    {
        if (_disposed) return;
        var activeTeamId = _teamSync?.ActiveTeamId;
        var policy = _teamSync?.ActiveEnforcedPolicy
            ?? (!string.IsNullOrWhiteSpace(activeTeamId) ? _teamConfig?.GetTeamCloudConfig(activeTeamId)?.EnforcedPolicy : null);

        if (policy is null)
        {
            HasTeamPolicyNotice = false;
            TeamPolicyTitleText = "";
            TeamPolicySummaryText = "";
            return;
        }

        var isZh = IsZh();
        var rules = new List<string>();
        if (policy.EnforceTeamProvider == true)
        {
            rules.Add(isZh ? "强制使用团队模型提供商（个人 / BYOK 已禁用）" : "Team provider enforced (personal/BYOK disabled)");
        }
        if (!string.IsNullOrWhiteSpace(policy.MaxPermissionMode))
        {
            rules.Add(isZh ? $"权限上限：{policy.MaxPermissionMode}" : $"Max permission mode: {policy.MaxPermissionMode}");
        }
        if (!string.IsNullOrWhiteSpace(policy.ForcedModel))
        {
            rules.Add(isZh ? $"强制模型：{policy.ForcedModel}" : $"Forced model: {policy.ForcedModel}");
        }
        if (policy.AllowedModels is { Count: > 0 } allowed)
        {
            rules.Add(isZh ? $"允许模型：{string.Join(", ", allowed)}" : $"Allowed models: {string.Join(", ", allowed)}");
        }
        if (policy.BlockedModels is { Count: > 0 } blocked)
        {
            rules.Add(isZh ? $"禁用模型：{string.Join(", ", blocked)}" : $"Blocked models: {string.Join(", ", blocked)}");
        }
        if (policy.BlockedMcpNames is { Count: > 0 } blockedMcps)
        {
            rules.Add(isZh ? $"禁用 MCP：{string.Join(", ", blockedMcps)}" : $"Blocked MCPs: {string.Join(", ", blockedMcps)}");
        }
        if (policy.DisallowWorkspaceExport == true)
        {
            rules.Add(isZh ? "禁止工作区导出（DLP）" : "Workspace export disabled (DLP)");
        }

        if (rules.Count == 0)
        {
            HasTeamPolicyNotice = false;
            TeamPolicyTitleText = "";
            TeamPolicySummaryText = "";
            return;
        }

        var teamName = _teamSync?.ActiveTeam?.Name ?? _teamSync?.ActiveBootstrap?.Name ?? activeTeamId ?? "Team";
        HasTeamPolicyNotice = true;
        TeamPolicyTone = AlertTone.Warning;
        TeamPolicyTitleText = isZh
            ? $"团队强制策略已生效 — {teamName}"
            : $"Team Enforced Policy Active — {teamName}";
        TeamPolicySummaryText = string.Join(" · ", rules);
    }

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e) => UiContext.PostToUi(() =>
    {
        if (_disposed) return;
        RebuildPresetCollections();
        UpdateCoWorkUi();
        UpdateTeamPolicyUi();
        OnPropertyChanged(nameof(ImportFromLinkLabel));
    });

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Interlocked.Increment(ref _reloadVersion);
        _providers.Changed -= OnProvidersChanged;
        _scanner.Changed -= OnScannerChanged;
        _cowork?.Changed -= OnCoWorkChanged;
        _teamSync?.Changed -= OnTeamPolicyChanged;
        _teamConfig?.Changed -= OnTeamPolicyChanged;
        _draftBridge?.DraftRequested -= OnDraftRequested;
        ArcLanguage.Changed -= OnLanguageChanged;
    }
}
