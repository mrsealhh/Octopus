using Octopus.Remote.Host;

namespace Octopus.App.Remote;

/// <summary>
/// Runtime lifecycle &amp; status seam implemented by both the desktop <c>HostWorkspace</c> and the headless
/// <c>HeadlessHostWorkspace</c> so <see cref="RemoteHostRuntime"/> stays free of UI dependencies.
/// </summary>
public interface IHostWorkspaceRuntime : IHostWorkspace, IDisposable
{
    /// <summary>Whether any hosted agent conversation is currently running an active turn.</summary>
    bool HasActiveAgentTurns { get; }

    /// <summary>Team ID enforced when running as a Team Mode shared cloud host, or null in personal mode.</summary>
    string? HostTeamId { get; set; }

    /// <summary>Theme hint passed to newly attached terminals.</summary>
    Func<bool> IsDark { get; set; }
}
