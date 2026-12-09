using Octopus.App.Localization;
using Octopus.Core.Projects;
using Octopus.Platform;

namespace Octopus.App.Services;

public sealed class RunConfigurationService(
    IProjectService projects,
    IItemOpener opener,
    ISecretStore secrets,
    ITeamConfigService? teamConfig = null) : IRunConfigurationService
{
    public IReadOnlyList<ProjectRunConfiguration> GetEffectiveConfigurations(Project project, string? workspaceId = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (teamConfig is null || !ProjectLocation.IsOnThisComputer(project))
        {
            return project.RunConfigurations;
        }
        var workspace = RunConfigurationPaths.ResolveTargetWorkspace(project, workspaceId);
        return teamConfig.ResolveEffectiveRunConfigurations(project, workspace?.Path);
    }
    public async Task<ProjectRunConfiguration> SaveAsync(
        Project project,
        ProjectRunConfiguration configuration,
        IReadOnlyDictionary<string, string?>? secretValues = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(configuration);

        var name = configuration.Name?.Trim() ?? "";
        var command = configuration.Command?.Trim() ?? "";
        if (name.Length == 0)
        {
            throw new ArgumentException("Configuration name is required.", nameof(configuration));
        }
        if (command.Length == 0)
        {
            throw new ArgumentException("Command is required.", nameof(configuration));
        }

        var workingDir = string.IsNullOrWhiteSpace(configuration.WorkingDirectory)
            ? null
            : configuration.WorkingDirectory.Trim();
        if (!RunConfigurationPaths.TryResolveWorkingDirectory(project.Path, workingDir, out _, out var pathError))
        {
            throw new ArgumentException(pathError ?? "Invalid working directory.", nameof(configuration));
        }

        var normalized = configuration.Clone();
        normalized.Id = string.IsNullOrWhiteSpace(normalized.Id) ? Guid.NewGuid().ToString("N") : normalized.Id.Trim();
        normalized.Name = name;
        normalized.Command = command;
        normalized.WorkingDirectory = workingDir;

        var existing = project.RunConfigurations.FirstOrDefault(c => string.Equals(c.Id, normalized.Id, StringComparison.Ordinal));
        var secretKeys = new HashSet<string>(normalized.SecretEnvKeys, StringComparer.Ordinal);

        if (secretValues is not null)
        {
            foreach (var (rawKey, rawValue) in secretValues)
            {
                if (string.IsNullOrWhiteSpace(rawKey)) continue;
                var key = rawKey.Trim();
                if (!secretKeys.Contains(key)) continue;
                if (rawValue is null) continue;
                if (!secrets.IsAvailable)
                {
                    throw new NotSupportedException("Secret storage is not available on this machine.");
                }
                await secrets.SetAsync(
                    RunConfigSecrets.SecretServiceName,
                    RunConfigSecrets.SecretName(project.Id, normalized.Id, key),
                    rawValue,
                    cancellationToken).ConfigureAwait(false);
            }
        }

        if (existing is not null && secrets.IsAvailable)
        {
            foreach (var oldKey in existing.SecretEnvKeys)
            {
                if (!secretKeys.Contains(oldKey))
                {
                    await secrets.DeleteAsync(
                        RunConfigSecrets.SecretServiceName,
                        RunConfigSecrets.SecretName(project.Id, normalized.Id, oldKey),
                        cancellationToken).ConfigureAwait(false);
                }
            }
        }

        ProjectRunConfiguration saved;
        if (existing is not null)
        {
            projects.UpdateRunConfiguration(project, normalized);
            saved = project.RunConfigurations.First(c => string.Equals(c.Id, normalized.Id, StringComparison.Ordinal));
        }
        else
        {
            saved = projects.AddRunConfiguration(project, normalized);
        }

        await projects.FlushAsync().ConfigureAwait(false);
        return saved;
    }

    public async Task DeleteAsync(Project project, string configId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (string.IsNullOrWhiteSpace(configId)) return;

        var existing = project.RunConfigurations.FirstOrDefault(c => string.Equals(c.Id, configId, StringComparison.Ordinal));
        if (existing is not null && secrets.IsAvailable)
        {
            foreach (var key in existing.SecretEnvKeys)
            {
                try
                {
                    await secrets.DeleteAsync(
                        RunConfigSecrets.SecretServiceName,
                        RunConfigSecrets.SecretName(project.Id, existing.Id, key),
                        cancellationToken).ConfigureAwait(false);
                }
                catch (NotSupportedException)
                {
                }
            }
        }

        projects.RemoveRunConfiguration(project, configId);
        await projects.FlushAsync().ConfigureAwait(false);
    }

    public async Task<IReadOnlyDictionary<string, string>> ResolveEnvironmentAsync(
        Project project,
        ProjectRunConfiguration configuration,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(configuration);

        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        if (configuration.Env is not null)
        {
            foreach (var (key, value) in configuration.Env)
            {
                if (!string.IsNullOrWhiteSpace(key))
                {
                    env[key.Trim()] = value ?? "";
                }
            }
        }

        if (configuration.SecretEnvKeys is { Count: > 0 } && secrets.IsAvailable)
        {
            foreach (var rawKey in configuration.SecretEnvKeys)
            {
                if (string.IsNullOrWhiteSpace(rawKey)) continue;
                var key = rawKey.Trim();
                var secretValue = await secrets.GetAsync(
                    RunConfigSecrets.SecretServiceName,
                    RunConfigSecrets.SecretName(project.Id, configuration.Id, key),
                    cancellationToken).ConfigureAwait(false);
                if (secretValue is not null)
                {
                    env[key] = secretValue;
                }
            }
        }

        return env;
    }

    public Task<string?> GetSecretAsync(
        Project project,
        string configId,
        string envKey,
        CancellationToken cancellationToken = default)
    {
        if (!secrets.IsAvailable || string.IsNullOrWhiteSpace(configId) || string.IsNullOrWhiteSpace(envKey))
        {
            return Task.FromResult<string?>(null);
        }
        return secrets.GetAsync(
            RunConfigSecrets.SecretServiceName,
            RunConfigSecrets.SecretName(project.Id, configId.Trim(), envKey.Trim()),
            cancellationToken);
    }

    public async Task<ProjectItem?> LaunchAsync(
        Project project,
        ProjectRunConfiguration configuration,
        string? workspaceId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(configuration);

        if (!ProjectLocation.IsOnThisComputer(project))
        {
            return null;
        }
        if (!RunConfigurationPaths.TryResolveForProject(
            project,
            workspaceId,
            configuration.WorkingDirectory,
            out var targetWorkspace,
            out _,
            out var error))
        {
            throw new InvalidOperationException(error ?? "Invalid run configuration working directory.");
        }

        if (configuration.IsTeamSourced)
        {
            var loaded = teamConfig?.Load(project, targetWorkspace?.Path);
            if (loaded is null || !loaded.IsTrusted)
            {
                throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.TeamConfigUntrustedRunConfigError));
            }
        }

        var resolvedEnv = await ResolveEnvironmentAsync(project, configuration, cancellationToken).ConfigureAwait(false);
        if (!ReferenceEquals(projects.Current, project))
        {
            projects.SetCurrent(project.Id);
        }
        return opener.OpenRunConfiguration(configuration, workspaceId, resolvedEnv);
    }
}
