namespace Octopus.Platform.MacOS;

/// <summary>macOS default data locations for Orca and T3 Code.</summary>
public sealed class MacExternalToolPaths : IExternalToolPaths
{
    public IReadOnlyList<string> GetOrcaDataDirectories()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home))
        {
            return [];
        }
        return
        [
            Path.Combine(home, "Library", "Application Support", "orca"),
            Path.Combine(home, "Library", "Application Support", "Orca"),
        ];
    }

    public string GetOrcaBotsDirectory()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrWhiteSpace(home) ? "" : Path.Combine(home, ".orca", "bots");
    }

    public IReadOnlyList<string> GetT3CodeDataDirectories()
    {
        var results = new List<string>(4);
        var envHome = Environment.GetEnvironmentVariable("T3CODE_HOME");
        if (!string.IsNullOrWhiteSpace(envHome))
        {
            var trimmed = envHome.Trim();
            results.Add(Path.Combine(trimmed, "userdata"));
            results.Add(trimmed);
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home))
        {
            results.Add(Path.Combine(home, ".t3", "userdata"));
            results.Add(Path.Combine(home, ".t3"));
            results.Add(Path.Combine(home, "Library", "Application Support", "t3code-v2", "userdata"));
            results.Add(Path.Combine(home, "Library", "Application Support", "t3code-v2"));
        }

        return results;
    }
}
