namespace Octopus.Platform;

/// <summary>
/// Resolves platform-specific default data directories for external coding-agent tools supported by one-click import.
/// All OS path conventions stay in the platform projects; callers inject this interface instead of branching on OS.
/// </summary>
public interface IExternalToolPaths
{
    /// <summary>Candidate Orca application data directories (e.g. <c>~/Library/Application Support/orca</c> on macOS).</summary>
    IReadOnlyList<string> GetOrcaDataDirectories();

    /// <summary>Default Orca bots home root (<c>~/.orca/bots</c>).</summary>
    string GetOrcaBotsDirectory();

    /// <summary>Candidate T3 Code user data directories (e.g. <c>$T3CODE_HOME/userdata</c>, <c>~/.t3/userdata</c>).</summary>
    IReadOnlyList<string> GetT3CodeDataDirectories();
}

/// <summary>Fixed, isolated external tool paths for headless tests and explicit directory overrides.</summary>
public sealed class FixedExternalToolPaths : IExternalToolPaths
{
    private readonly IReadOnlyList<string> _orcaDataDirectories;
    private readonly string _orcaBotsDirectory;
    private readonly IReadOnlyList<string> _t3CodeDataDirectories;

    public FixedExternalToolPaths(
        IReadOnlyList<string>? orcaDataDirectories = null,
        string? orcaBotsDirectory = null,
        IReadOnlyList<string>? t3CodeDataDirectories = null)
    {
        _orcaDataDirectories = orcaDataDirectories ?? [];
        _orcaBotsDirectory = orcaBotsDirectory ?? "";
        _t3CodeDataDirectories = t3CodeDataDirectories ?? [];
    }

    public static FixedExternalToolPaths UnderRoot(string rootDirectory) =>
        new(
            orcaDataDirectories: [Path.Combine(rootDirectory, "orca")],
            orcaBotsDirectory: Path.Combine(rootDirectory, ".orca", "bots"),
            t3CodeDataDirectories: [Path.Combine(rootDirectory, ".t3", "userdata")]);

    public IReadOnlyList<string> GetOrcaDataDirectories() => _orcaDataDirectories;

    public string GetOrcaBotsDirectory() => _orcaBotsDirectory;

    public IReadOnlyList<string> GetT3CodeDataDirectories() => _t3CodeDataDirectories;
}
