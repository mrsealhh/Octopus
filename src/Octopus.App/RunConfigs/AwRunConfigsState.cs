using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Octopus.App.Localization;
using Octopus.App.Settings;
using Octopus.Core.Projects;

namespace Octopus.App.RunConfigs;

/// <summary>Selectable target workspace/worktree scope for <see cref="AwRunConfigsView"/>.</summary>
public sealed record AwRunConfigWorkspaceScope(string Id, string Label, string Path, bool IsWorktree = false);

/// <summary>Editable environment variable row in the <see cref="AwRunConfigsView"/> form.</summary>
public sealed partial class AwRunConfigEnvRow : ObservableObject
{
    public AwRunConfigEnvRow(string key = "", string value = "", bool isSecret = false, bool hasStoredSecret = false)
    {
        Key = key;
        Value = value;
        IsSecret = isSecret;
        HasStoredSecret = hasStoredSecret;
    }

    [ObservableProperty]
    public partial string Key { get; set; }

    [ObservableProperty]
    public partial string Value { get; set; }

    [ObservableProperty]
    public partial bool IsSecret { get; set; }

    [ObservableProperty]
    public partial bool HasStoredSecret { get; set; }
}

/// <summary>
/// Stateful view-model backing <see cref="AwRunConfigsView"/>: manages <see cref="ProjectRunConfiguration"/>
/// entries, active running state (start/stop), worktree targeting, relative working-directory validation
/// via <see cref="RunConfigurationPaths.TryResolveWorkingDirectory"/>, keychain secret indicators,
/// team-config trust hooks, and inline add/edit form validation.
/// </summary>
public sealed partial class AwRunConfigsState : ObservableObject
{
    private readonly HashSet<string> _runningIds = new(StringComparer.Ordinal);

    public AwRunConfigsState(string? targetWorkspacePath = null)
    {
        TargetWorkspacePath = targetWorkspacePath ?? string.Empty;
        UpdateEffectiveCwdPreview();
    }

    public ObservableCollection<ProjectRunConfiguration> Configurations { get; } = [];

    public ObservableCollection<AwRunConfigWorkspaceScope> Workspaces { get; } = [];

    public ObservableCollection<AwRunConfigEnvRow> EditEnvRows { get; } = [];

    [ObservableProperty]
    public partial string TargetWorkspacePath { get; set; }

    [ObservableProperty]
    public partial string? SelectedWorkspaceId { get; set; }

    [ObservableProperty]
    public partial bool CanManage { get; set; } = true;

    [ObservableProperty]
    public partial bool IsEditing { get; private set; }

    [ObservableProperty]
    public partial string? EditingConfigId { get; private set; }

    [ObservableProperty]
    public partial string EditName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string EditCommand { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string EditWorkingDirectory { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string EffectiveCwdPreview { get; private set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCwdError))]
    public partial string? CwdError { get; private set; }

    [ObservableProperty]
    public partial string? EditorError { get; private set; }

    [ObservableProperty]
    public partial bool ShowUntrustedTeamNotice { get; set; }

    [ObservableProperty]
    public partial int UntrustedTeamRunConfigCount { get; set; }

    [ObservableProperty]
    public partial string UntrustedTeamNoticeText { get; set; } = string.Empty;

    public bool HasCwdError => !string.IsNullOrWhiteSpace(CwdError);

    public bool CanExportTeamConfig => CanManage && OnExportTeamConfig is not null;

    public Action<ProjectRunConfiguration, string>? OnStartConfiguration { get; set; }

    public Action<ProjectRunConfiguration>? OnStopConfiguration { get; set; }

    public Action<ProjectRunConfiguration>? OnConfigurationSaved { get; set; }

    public Action<ProjectRunConfiguration>? OnConfigurationDeleted { get; set; }

    public Action? OnTrustTeamConfig { get; set; }

    public Action? OnExportTeamConfig { get; set; }

    public bool IsRunning(string configId) => _runningIds.Contains(configId);

    public int RunningCount => _runningIds.Count;

    public string EffectiveUntrustedTeamNoticeText =>
        !string.IsNullOrWhiteSpace(UntrustedTeamNoticeText)
            ? UntrustedTeamNoticeText
            : AppLangResources.Format(
                AppLangResourceKind.TeamConfigPendingTrustHint,
                Math.Max(1, UntrustedTeamRunConfigCount));

    partial void OnTargetWorkspacePathChanged(string value) => UpdateEffectiveCwdPreview();

    partial void OnEditWorkingDirectoryChanged(string value) => UpdateEffectiveCwdPreview();

    partial void OnCanManageChanged(bool value) => OnPropertyChanged(nameof(CanExportTeamConfig));

    public void SelectWorkspace(string workspaceId)
    {
        var found = Workspaces.FirstOrDefault(w => string.Equals(w.Id, workspaceId, StringComparison.Ordinal));
        if (found is null)
        {
            return;
        }

        SelectedWorkspaceId = found.Id;
        TargetWorkspacePath = found.Path;
    }

    public void TrustTeamConfig()
    {
        OnTrustTeamConfig?.Invoke();
        ShowUntrustedTeamNotice = false;
        UntrustedTeamRunConfigCount = 0;
        UntrustedTeamNoticeText = string.Empty;
    }

    public void ExportTeamConfig()
    {
        if (!CanManage)
        {
            return;
        }

        OnExportTeamConfig?.Invoke();
    }

    public bool Start(string configId)
    {
        if (!CanManage)
        {
            return false;
        }

        var config = Find(configId);
        if (config is null)
        {
            return false;
        }

        if (!TryResolveRowWorkingDirectory(config, out var effectiveCwd, out var cwdError))
        {
            EditorError = cwdError;
            return false;
        }

        _runningIds.Add(config.Id);
        OnStartConfiguration?.Invoke(config, effectiveCwd);
        OnPropertyChanged(nameof(RunningCount));
        return true;
    }

    public bool Stop(string configId)
    {
        var config = Find(configId);
        if (config is null || !_runningIds.Remove(config.Id))
        {
            return false;
        }

        OnStopConfiguration?.Invoke(config);
        OnPropertyChanged(nameof(RunningCount));
        return true;
    }

    public bool ToggleRun(string configId) => IsRunning(configId) ? Stop(configId) : Start(configId);

    public void StartAdd()
    {
        if (!CanManage)
        {
            return;
        }

        EditingConfigId = null;
        EditName = string.Empty;
        EditCommand = string.Empty;
        EditWorkingDirectory = string.Empty;
        EditorError = null;
        EditEnvRows.Clear();
        IsEditing = true;
        UpdateEffectiveCwdPreview();
    }

    public void StartEdit(string configId)
    {
        if (!CanManage)
        {
            return;
        }

        var config = Find(configId);
        if (config is null)
        {
            return;
        }

        EditingConfigId = config.Id;
        EditName = config.Name;
        EditCommand = config.Command;
        EditWorkingDirectory = config.WorkingDirectory ?? string.Empty;
        EditorError = null;
        EditEnvRows.Clear();

        var secretSet = new HashSet<string>(config.SecretEnvKeys ?? [], StringComparer.Ordinal);
        if (config.Env is not null)
        {
            foreach (var (key, value) in config.Env)
            {
                var isSecret = secretSet.Contains(key);
                EditEnvRows.Add(new AwRunConfigEnvRow(key, value, isSecret, hasStoredSecret: isSecret));
            }
        }

        foreach (var secretKey in secretSet)
        {
            if (config.Env is null || !config.Env.ContainsKey(secretKey))
            {
                EditEnvRows.Add(new AwRunConfigEnvRow(secretKey, string.Empty, isSecret: true, hasStoredSecret: true));
            }
        }

        IsEditing = true;
        UpdateEffectiveCwdPreview();
    }

    public void AddEnvRow(bool isSecret = false)
    {
        EditEnvRows.Add(new AwRunConfigEnvRow(isSecret: isSecret, hasStoredSecret: false));
        OnPropertyChanged(nameof(EditEnvRows));
    }

    public void RemoveEnvRow(AwRunConfigEnvRow row)
    {
        if (EditEnvRows.Remove(row))
        {
            OnPropertyChanged(nameof(EditEnvRows));
        }
    }

    public bool SaveEdit()
    {
        if (!CanManage)
        {
            return false;
        }

        var name = EditName.Trim();
        var command = EditCommand.Trim();
        if (name.Length == 0)
        {
            EditorError = AwSettingsText.Bi("请输入配置名称。", "Configuration name is required.");
            return false;
        }

        if (command.Length == 0)
        {
            EditorError = AwSettingsText.Bi("请输入要执行的命令。", "Command is required.");
            return false;
        }

        var workingDir = string.IsNullOrWhiteSpace(EditWorkingDirectory) ? null : EditWorkingDirectory.Trim();
        if (!string.IsNullOrWhiteSpace(TargetWorkspacePath)
            && !RunConfigurationPaths.TryResolveWorkingDirectory(TargetWorkspacePath, workingDir, out _, out var pathError))
        {
            CwdError = pathError;
            EditorError = pathError ?? AwSettingsText.Bi("工作目录无效。", "Invalid working directory.");
            return false;
        }

        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        var secrets = new List<string>();
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in EditEnvRows)
        {
            var key = row.Key.Trim();
            if (key.Length == 0)
            {
                continue;
            }

            if (!seenKeys.Add(key))
            {
                EditorError = AwSettingsText.Bi($"环境变量名称重复：{key}", $"Duplicate environment variable key: {key}");
                return false;
            }

            if (row.IsSecret)
            {
                secrets.Add(key);
            }
            else
            {
                env[key] = row.Value;
            }
        }

        ProjectRunConfiguration target;
        if (EditingConfigId is { } existingId && Find(existingId) is { } existing)
        {
            existing.Name = name;
            existing.Command = command;
            existing.WorkingDirectory = workingDir;
            existing.Env = env;
            existing.SecretEnvKeys = secrets;
            target = existing;
        }
        else
        {
            target = new ProjectRunConfiguration
            {
                Id = Guid.NewGuid().ToString("N")[..8],
                Name = name,
                Command = command,
                WorkingDirectory = workingDir,
                Env = env,
                SecretEnvKeys = secrets,
            };
            Configurations.Add(target);
        }

        IsEditing = false;
        EditingConfigId = null;
        CwdError = null;
        EditorError = null;
        OnConfigurationSaved?.Invoke(target);
        OnPropertyChanged(nameof(Configurations));
        return true;
    }

    public void CancelEdit()
    {
        IsEditing = false;
        EditingConfigId = null;
        CwdError = null;
        EditorError = null;
    }

    public bool Delete(string configId)
    {
        if (!CanManage)
        {
            return false;
        }

        var config = Find(configId);
        if (config is null || config.IsTeamSourced)
        {
            return false;
        }

        _runningIds.Remove(config.Id);
        Configurations.Remove(config);
        OnConfigurationDeleted?.Invoke(config);
        OnPropertyChanged(nameof(Configurations));
        return true;
    }

    public bool TryResolveRowWorkingDirectory(
        ProjectRunConfiguration config,
        out string resolvedDirectory,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (string.IsNullOrWhiteSpace(TargetWorkspacePath))
        {
            resolvedDirectory = config.WorkingDirectory?.Trim() ?? string.Empty;
            error = null;
            return true;
        }

        return RunConfigurationPaths.TryResolveWorkingDirectory(
            TargetWorkspacePath,
            config.WorkingDirectory,
            out resolvedDirectory,
            out error);
    }

    public string? GetRowCwdError(ProjectRunConfiguration config) =>
        TryResolveRowWorkingDirectory(config, out _, out var error) ? null : error;

    public string ResolveWorkingDirectory(string? relativeOrAbsolute)
    {
        if (string.IsNullOrWhiteSpace(TargetWorkspacePath))
        {
            return relativeOrAbsolute?.Trim() ?? string.Empty;
        }

        return RunConfigurationPaths.TryResolveWorkingDirectory(TargetWorkspacePath, relativeOrAbsolute, out var resolved, out _)
            ? resolved
            : TargetWorkspacePath;
    }

    private void UpdateEffectiveCwdPreview()
    {
        if (string.IsNullOrWhiteSpace(TargetWorkspacePath))
        {
            CwdError = null;
            EffectiveCwdPreview = string.IsNullOrWhiteSpace(EditWorkingDirectory)
                ? string.Empty
                : $"cwd: {EditWorkingDirectory.Trim()}";
            return;
        }

        if (RunConfigurationPaths.TryResolveWorkingDirectory(TargetWorkspacePath, EditWorkingDirectory, out var resolved, out var err))
        {
            CwdError = null;
            EffectiveCwdPreview = $"cwd: {resolved}";
        }
        else
        {
            CwdError = err;
            EffectiveCwdPreview = string.Empty;
        }
    }

    private ProjectRunConfiguration? Find(string configId) =>
        Configurations.FirstOrDefault(c => string.Equals(c.Id, configId, StringComparison.Ordinal));
}
