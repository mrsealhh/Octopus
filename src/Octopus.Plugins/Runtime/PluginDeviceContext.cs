using Octopus.Core.SystemMetrics;
using Octopus.Platform;

namespace Octopus.Plugins.Runtime;

/// <summary>One device (local computer, paired Octopus remote host, or SSH alias) as plugins see it.</summary>
public sealed record PluginDeviceInfo(
    string Key,
    string Kind,
    string Name,
    string? Target,
    string Status,
    IReadOnlyList<string> Capabilities,
    bool? SupportsPluginTools = null)
{
    /// <summary>Whether local plugin-hosted MCP tools can be injected into agent sessions started on this device.</summary>
    public bool EffectiveSupportsPluginTools => SupportsPluginTools ?? string.Equals(Kind, "local", StringComparison.Ordinal);
}

/// <summary>An agent entry reported by a paired remote Octopus host.</summary>
public sealed record PluginRemoteAgentInfo(
    string Id,
    string Name,
    bool Installed = true,
    string? Version = null,
    bool SupportsAcp = false,
    string? DefaultSurface = null,
    bool SupportsPluginTools = false);

/// <summary>Queries installed/available agents on a paired remote Octopus host.</summary>
public interface IPluginRemoteAgentCatalog
{
    /// <summary>
    /// Returns the agents available on <paramref name="hostId"/>. Throws <see cref="KeyNotFoundException"/> when the
    /// host is unknown and <see cref="InvalidOperationException"/> when it is offline with no cached agent list.
    /// </summary>
    Task<IReadOnlyList<PluginRemoteAgentInfo>> ListAgentsAsync(
        string hostId,
        bool refresh = false,
        CancellationToken cancellationToken = default);
}

/// <summary>Snapshot of the active device and all known devices; implemented by the app.</summary>
public interface IPluginDeviceContext
{
    PluginDeviceInfo Current { get; }
    IReadOnlyList<PluginDeviceInfo> All { get; }
    event EventHandler? CurrentChanged;
    event EventHandler? ListChanged;
}

/// <summary>Default local-only device context for headless tests.</summary>
public sealed class LocalOnlyDeviceContext : IPluginDeviceContext
{
    private static readonly PluginDeviceInfo Local = new(
        "local",
        "local",
        Environment.MachineName,
        null,
        "local",
        ["system.metrics", "system.signal", "process.run", "plugin.tools"],
        SupportsPluginTools: true);

    public PluginDeviceInfo Current => Local;
    public IReadOnlyList<PluginDeviceInfo> All => [Local];
    public event EventHandler? CurrentChanged { add { } remove { } }
    public event EventHandler? ListChanged { add { } remove { } }
}

/// <summary>Routes system telemetry, process signals and multi-device controlled execution to local, SSH or remote Octopus devices.</summary>
public interface IPluginSystemService
{
    Task<SystemMetricsSnapshot> GetSnapshotAsync(string deviceKey, SystemMetricsRequest request, CancellationToken cancellationToken = default);
    Task<bool> SignalProcessAsync(string deviceKey, int pid, ProcessSignalKind signal, CancellationToken cancellationToken = default);
    Task<ProcessResult> RunOnDeviceAsync(
        string deviceKey,
        string command,
        IReadOnlyList<string> arguments,
        string? workingDirectory,
        IReadOnlyDictionary<string, string>? environment,
        string? stdin,
        TimeSpan timeout,
        CancellationToken cancellationToken = default);
}
