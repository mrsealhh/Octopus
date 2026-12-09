using Octopus.Platform;
using Octopus.Platform.Unix;

namespace Octopus.Host;

/// <summary>Configuration read from environment variables when running <c>octopus-host</c> inside a cloud sandbox.</summary>
internal sealed class CloudHostOptions
{
    public string? ServerUrl { get; init; }
    public string? RelayUrl { get; init; }
    public string? EnrollToken { get; init; }
    public string? DeviceName { get; init; }
    public string? MachineId { get; init; }
    public string? DataDirectory { get; init; }
    public string? AccessPassword { get; init; }
    public bool TrustAccountDevices { get; init; } = true;
    public bool LanEnabled { get; init; }
    public bool PrintAccessPassword { get; init; }
    /// <summary>When set, boots this cloud host in Team Mode (<c>design/team/04</c> §2): disables personal CoWork sync, personal auto-trust, and <c>DefaultPermission = Full</c>.</summary>
    public bool TeamMode { get; init; }
    public string? TeamId { get; init; }
    public string? SigningKeysUrl { get; init; }

    public static CloudHostOptions FromEnvironment()
    {
        var teamId = NonEmpty("OCTOPUS_TEAM_ID");
        var teamMode = Flag("OCTOPUS_TEAM_MODE", defaultValue: !string.IsNullOrWhiteSpace(teamId));
        return new()
        {
            ServerUrl = NonEmpty("OCTOPUS_SERVER_URL"),
            RelayUrl = NonEmpty("OCTOPUS_RELAY_URL"),
            EnrollToken = NonEmpty("OCTOPUS_ENROLL_TOKEN"),
            DeviceName = NonEmpty("OCTOPUS_DEVICE_NAME"),
            MachineId = NonEmpty("OCTOPUS_MACHINE_ID"),
            DataDirectory = NonEmpty("OCTOPUS_DATA_DIR"),
            AccessPassword = NonEmpty("OCTOPUS_ACCESS_PASSWORD"),
            TrustAccountDevices = !teamMode && Flag("OCTOPUS_CLOUD_TRUST_ACCOUNT", defaultValue: true),
            LanEnabled = Flag("OCTOPUS_LAN_ENABLED", defaultValue: false),
            PrintAccessPassword = Flag("OCTOPUS_CLOUD_PRINT_PASSWORD", defaultValue: false),
            TeamMode = teamMode,
            TeamId = teamId,
            SigningKeysUrl = NonEmpty("OCTOPUS_SERVER_SIGNING_KEYS_URL"),
        };
    }

    private static string? NonEmpty(string name)
    {
        var value = Environment.GetEnvironmentVariable(name)?.Trim();
        return string.IsNullOrEmpty(value) ? null : value;
    }

    private static bool Flag(string name, bool defaultValue)
    {
        var raw = Environment.GetEnvironmentVariable(name)?.Trim();
        if (string.IsNullOrEmpty(raw)) return defaultValue;
        return raw is "1" or "true" or "TRUE" or "True" or "yes" or "YES";
    }
}

/// <summary>Redirects Octopus data and cache folders into a mounted cloud volume (e.g. <c>/home/octo/.octopus</c>).</summary>
internal sealed class CloudAppPaths(string dataDirectory) : IAppPaths
{
    private readonly string _data = Path.GetFullPath(dataDirectory);
    public string DataDirectory => UnixFile.EnsurePrivateDirectory(_data);
    public string CacheDirectory => Directory.CreateDirectory(Path.Combine(_data, "cache")).FullName;
}
