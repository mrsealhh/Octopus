namespace Octopus.App.AgentGui;

/// <summary>
/// The engine a mid-conversation switch should land on, beyond the target agent itself. Anything left null keeps the
/// agent's own defaults (its profile model and effort, the backend its settings resolve to).
/// </summary>
/// <param name="BackendRef">An <c>account:*</c> / <c>provider:*</c> reference; an empty string is the agent's own default login.</param>
/// <param name="ApplyBackend">
/// True to change the backend to <paramref name="BackendRef"/> (null clears an earlier choice); false leaves backend
/// selection to the usual resolution.
/// </param>
public sealed record SessionEngineTarget(
    string? BackendRef = null,
    bool ApplyBackend = false,
    string? ModelId = null,
    string? EffortId = null);

/// <summary>Comparison rules for backend references recorded on turns, segments and launches.</summary>
public static class SessionBackend
{
    /// <summary>The implicit default login is the same thing whether it is spelled null, empty or <c>account:default</c>.</summary>
    public static string Normalize(string? backendRef) =>
        string.IsNullOrWhiteSpace(backendRef) || string.Equals(backendRef, "account:default", StringComparison.Ordinal)
            ? ""
            : backendRef.Trim();

    public static bool Same(string? a, string? b) => string.Equals(Normalize(a), Normalize(b), StringComparison.Ordinal);
}
