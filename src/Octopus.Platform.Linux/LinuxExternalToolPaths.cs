namespace Octopus.Platform.Linux;

/// <summary>Linux default data locations for Orca and T3 Code.</summary>
public sealed class LinuxExternalToolPaths : IExternalToolPaths
{
    public IReadOnlyList<string> GetOrcaDataDirectories()
    {
        var results = new List<string>(3);
        var xdgConfig = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (!string.IsNullOrWhiteSpace(xdgConfig))
        {
            results.Add(Path.Combine(xdgConfig.Trim(), "orca"));
            results.Add(Path.Combine(xdgConfig.Trim(), "Orca"));
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home))
        {
            results.Add(Path.Combine(home, ".config", "orca"));
            results.Add(Path.Combine(home, ".config", "Orca"));
        }

        return results;
    }

    public string GetOrcaBotsDirectory()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrWhiteSpace(home) ? "" : Path.Combine(home, ".orca", "bots");
    }

    public IReadOnlyList<string> GetT3CodeDataDirectories()
    {
        var results = new List<string>(5);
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
        }

        var xdgConfig = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (!string.IsNullOrWhiteSpace(xdgConfig))
        {
            results.Add(Path.Combine(xdgConfig.Trim(), "t3code-v2", "userdata"));
            results.Add(Path.Combine(xdgConfig.Trim(), "t3code-v2"));
        }
        else if (!string.IsNullOrWhiteSpace(home))
        {
            results.Add(Path.Combine(home, ".config", "t3code-v2", "userdata"));
            results.Add(Path.Combine(home, ".config", "t3code-v2"));
        }

        return results;
    }
}
