using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Agents;
using Octopus.App.Localization;
using Octopus.Core.Agents;
using Octopus.Core.Settings;

namespace Octopus.App.Onboarding;

/// <summary>Opens the first-run setup guide from anywhere (welcome page, "+" menu, command palette).</summary>
public interface IOnboardingLauncher
{
    void Open();
}

/// <summary>One chip of the step bar at the top of the guide.</summary>
public sealed class OnboardingStepChip(OnboardingStep step, int number, string title, bool isCurrent, bool isDone)
{
    public OnboardingStep Step { get; } = step;
    public string Number { get; } = number.ToString(System.Globalization.CultureInfo.InvariantCulture);
    public string Title { get; } = title;
    public bool IsCurrent { get; } = isCurrent;
    public bool IsDone { get; } = isDone;
    public bool IsPending => !IsCurrent && !IsDone;
}

/// <summary>A local project the guide can start the first session in.</summary>
public sealed partial class OnboardingProjectOption(string id, string name, string path, Action<OnboardingProjectOption> select) : ObservableObject
{
    public string Id { get; } = id;
    public string Name { get; } = name;
    public string Path { get; } = path;

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    [RelayCommand]
    private void Select() => select(this);
}

/// <summary>An agent found on this machine.</summary>
public sealed partial class OnboardingAgentOption(AgentDefinition definition, AgentInstallation installation, Action<OnboardingAgentOption> select)
    : ObservableObject
{
    public AgentDefinition Definition { get; } = definition;
    public string Id => Definition.Id;
    public string Name => Definition.Name;
    public bool SupportsAcp => Definition.SupportsAcp;
    public string Detail => string.IsNullOrWhiteSpace(installation.Version)
        ? installation.Path
        : $"{installation.Version} · {installation.Path}";

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    [RelayCommand]
    private void Select() => select(this);
}

/// <summary>A catalog agent that is not installed here: its install command, or where to read how to install it.</summary>
public sealed partial class OnboardingInstallOption(
    AgentDefinition definition,
    Func<OnboardingInstallOption, Task> install,
    Action<OnboardingInstallOption> openHomepage) : ObservableObject
{
    public AgentDefinition Definition { get; } = definition;
    public string Id => Definition.Id;
    public string Name => Definition.Name;
    public bool SupportsAcp => Definition.SupportsAcp;

    /// <summary>The command Octopus would run; else the catalog's first hint, for the user to run themselves.</summary>
    public string CommandText => InstallPlan?.CommandLine ?? Definition.Detect.InstallHints.FirstOrDefault()?.Command ?? "";

    public bool HasCommandText => CommandText.Length > 0;

    public bool HasHomepage => !string.IsNullOrWhiteSpace(Definition.Homepage);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CommandText), nameof(HasCommandText), nameof(CanInstall), nameof(ShowInstallButton), nameof(InstallButtonText))]
    public partial AgentInstallPlan? InstallPlan { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowInstallButton))]
    public partial bool IsInstalling { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? Error { get; set; }

    public bool HasError => !string.IsNullOrEmpty(Error);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(InstallButtonText))]
    public partial bool NeedsAdmin { get; set; }

    public bool CanInstall => InstallPlan is not null;

    public bool ShowInstallButton => CanInstall && !IsInstalling;

    public string InstallButtonText => AppLangResources.Get(
        NeedsAdmin || InstallPlan?.Elevation == InstallElevation.Required
            ? AppLangResourceKind.SettingsInstallAsAdmin
            : AppLangResourceKind.SettingsInstallAgent);

    public void RefreshLocalizedText() => OnPropertyChanged(nameof(InstallButtonText));

    [RelayCommand]
    private Task Install() => ShowInstallButton ? install(this) : Task.CompletedTask;

    [RelayCommand]
    private void OpenHomepage() => openHomepage(this);
}

/// <summary>A managed API provider the chosen agent can use.</summary>
public sealed partial class OnboardingProviderOption(ModelProviderRecord record, Action<OnboardingProviderOption> select) : ObservableObject
{
    public string Id { get; } = record.Id;
    public string Name { get; } = record.Name;
    public string Detail { get; } = string.IsNullOrWhiteSpace(record.BaseUrl)
        ? ProviderProtocolNames.DisplayLabel(record.Protocol)
        : $"{ProviderProtocolNames.DisplayLabel(record.Protocol)} · {record.BaseUrl}";
    public string BackendRef => AgentBackendRefs.Provider(Id);

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    [RelayCommand]
    private void Select() => select(this);
}
