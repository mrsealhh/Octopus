using Octopus.Core.Projects;

namespace Octopus.App.Services;

/// <summary>
/// Manages named Run/Test configurations on a <see cref="Project"/>, keeping secret environment variable values
/// exclusively in <c>ISecretStore</c> and launching commands relative to the active git worktree.
/// </summary>
public interface IRunConfigurationService
{
    /// <summary>
    /// Returns effective Run/Test configurations for <paramref name="project"/>, merging local
    /// <c>project.RunConfigurations</c> with trusted <c>.octopus/team.json</c> entries (local overrides team).
    /// </summary>
    IReadOnlyList<ProjectRunConfiguration> GetEffectiveConfigurations(Project project, string? workspaceId = null);

    /// <summary>
    /// Validates and persists a Run/Test configuration on <paramref name="project"/>. Secret values supplied in
    /// <paramref name="secretValues"/> (non-null entries for keys in <see cref="ProjectRunConfiguration.SecretEnvKeys"/>)
    /// are stored in <c>ISecretStore</c> and never written to <c>projects.json</c>. Passing a <c>null</c> value for an
    /// existing secret key keeps its currently stored secret intact.
    /// </summary>
    Task<ProjectRunConfiguration> SaveAsync(
        Project project,
        ProjectRunConfiguration configuration,
        IReadOnlyDictionary<string, string?>? secretValues = null,
        CancellationToken cancellationToken = default);

    /// <summary>Deletes a Run/Test configuration from <paramref name="project"/> and removes its secrets from <c>ISecretStore</c>.</summary>
    Task DeleteAsync(Project project, string configId, CancellationToken cancellationToken = default);

    /// <summary>Builds the full launch environment (non-secret <c>Env</c> + resolved secrets from <c>ISecretStore</c>).</summary>
    Task<IReadOnlyDictionary<string, string>> ResolveEnvironmentAsync(
        Project project,
        ProjectRunConfiguration configuration,
        CancellationToken cancellationToken = default);

    /// <summary>Reads a single secret environment variable value from <c>ISecretStore</c>; null when missing or unavailable.</summary>
    Task<string?> GetSecretAsync(
        Project project,
        string configId,
        string envKey,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Resolves the target working directory relative to the active worktree (or project root when in main workspace),
    /// resolves any secret environment values from <c>ISecretStore</c>, and opens a new terminal item executing the command.
    /// </summary>
    Task<ProjectItem?> LaunchAsync(
        Project project,
        ProjectRunConfiguration configuration,
        string? workspaceId = null,
        CancellationToken cancellationToken = default);
}
