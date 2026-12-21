namespace Octopus.Platform.Windows;

/// <summary>Windows default data locations for Orca and T3 Code.</summary>
public sealed class WindowsExternalToolPaths : IExternalToolPaths
{
    public IReadOnlyList<string> GetOrcaDataDirectories()
    {
        var results = new List<string>(3);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrWhiteSpace(appData))
        {
            results.Add(Path.Combine(appData, "orca"));
            results.Add(Path.Combine(appData, "Orca"));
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

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrWhiteSpace(appData))
        {
            results.Add(Path.Combine(appData, "t3code-v2", "userdata"));
            results.Add(Path.Combine(appData, "t3code-v2"));
        }

        return results;
    }
}
