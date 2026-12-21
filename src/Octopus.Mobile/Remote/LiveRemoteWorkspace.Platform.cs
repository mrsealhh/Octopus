using Octopus.Mobile.Workspace;
using Octopus.Remote.Protocol;

namespace Octopus.Mobile.Remote;

// Remote Platform Management (Usage, SSH Tunnels, Desktop Settings, LAN preference) for LiveRemoteWorkspace.
public sealed partial class LiveRemoteWorkspace
{
    public bool? GetLanPreference(string hostId) =>
        string.IsNullOrWhiteSpace(hostId) ? null : _connections.GetLanPreference(hostId);

    public async Task SetLanPreferenceAsync(string hostId, bool enabled, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(hostId)) return;
        await _connections.SetLanPreferenceAsync(hostId, enabled).WaitAsync(cancellationToken).ConfigureAwait(false);
        RaiseChanged();
    }

    public async Task<RemoteUsageSummary> GetUsageSummaryAsync(
        RemoteHost host,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        try
        {
            var client = await EnsureClientAsync(host.Id, cancellationToken).ConfigureAwait(false);
            if (!client.SupportsUsageSummary) return RemoteUsageSummary.Empty;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(CallTimeout);
            var snapshot = await client.GetUsageSummaryAsync(forceRefresh, limit.Token).ConfigureAwait(false);
            return PlatformModelMapper.Map(snapshot);
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }
    }

    public async Task<IReadOnlyList<RemoteSshHost>> ListSshHostsAsync(
        RemoteHost host,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        try
        {
            var client = await EnsureClientAsync(host.Id, cancellationToken).ConfigureAwait(false);
            if (!client.SupportsSshTunnels) return [];
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(CallTimeout);
            var list = await client.ListSshHostsAsync(limit.Token).ConfigureAwait(false);
            return [.. list.Select(PlatformModelMapper.Map)];
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }
    }

    public async Task<RemoteSshTestResult> TestSshHostAsync(
        RemoteHost host,
        string alias,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        try
        {
            var client = await EnsureClientAsync(host.Id, cancellationToken).ConfigureAwait(false);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeSpan.FromSeconds(20));
            var result = await client.TestSshHostAsync(alias, limit.Token).ConfigureAwait(false);
            return new RemoteSshTestResult(result.Outcome, result.Detail);
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }
    }

    public async Task<IReadOnlyList<RemoteTunnel>> ListTunnelsAsync(
        RemoteHost host,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        try
        {
            var client = await EnsureClientAsync(host.Id, cancellationToken).ConfigureAwait(false);
            if (!client.SupportsSshTunnels) return [];
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(CallTimeout);
            var list = await client.ListTunnelsAsync(limit.Token).ConfigureAwait(false);
            return [.. list.Select(PlatformModelMapper.Map)];
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }
    }

    public async Task<RemoteTunnel> CreateTunnelAsync(
        RemoteHost host,
        CreateRemoteTunnelRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(request);
        try
        {
            var client = await EnsureClientAsync(host.Id, cancellationToken).ConfigureAwait(false);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(CallTimeout);
            var created = await client.CreateTunnelAsync(new CreateTunnelMessage
            {
                SshHost = request.SshHost,
                ProjectId = request.ProjectId,
                Name = request.Name,
                Kind = request.IsRemote ? "remote" : "local",
                BindAddress = request.BindAddress,
                ListenPort = request.ListenPort,
                TargetHost = request.TargetHost,
                TargetPort = request.TargetPort,
                AutoStart = request.AutoStart,
                AutoReconnect = request.AutoReconnect,
                StartImmediately = request.StartImmediately,
            }, limit.Token).ConfigureAwait(false);
            return PlatformModelMapper.Map(created);
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }
    }

    public async Task<RemoteTunnel> StartTunnelAsync(
        RemoteHost host,
        string projectId,
        string tunnelId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        try
        {
            var client = await EnsureClientAsync(host.Id, cancellationToken).ConfigureAwait(false);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(CallTimeout);
            var started = await client.StartTunnelAsync(projectId, tunnelId, limit.Token).ConfigureAwait(false);
            return PlatformModelMapper.Map(started);
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }
    }

    public async Task<RemoteTunnel> StopTunnelAsync(
        RemoteHost host,
        string projectId,
        string tunnelId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        try
        {
            var client = await EnsureClientAsync(host.Id, cancellationToken).ConfigureAwait(false);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(CallTimeout);
            var stopped = await client.StopTunnelAsync(projectId, tunnelId, limit.Token).ConfigureAwait(false);
            return PlatformModelMapper.Map(stopped);
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }
    }

    public async Task DeleteTunnelAsync(
        RemoteHost host,
        string projectId,
        string tunnelId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        try
        {
            var client = await EnsureClientAsync(host.Id, cancellationToken).ConfigureAwait(false);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(CallTimeout);
            await client.DeleteTunnelAsync(projectId, tunnelId, limit.Token).ConfigureAwait(false);
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }
    }

    public async Task<RemoteHostSettings> GetHostSettingsAsync(
        RemoteHost host,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        try
        {
            var client = await EnsureClientAsync(host.Id, cancellationToken).ConfigureAwait(false);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(CallTimeout);
            var snapshot = await client.GetHostSettingsAsync(limit.Token).ConfigureAwait(false);
            return PlatformModelMapper.Map(snapshot);
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }
    }

    public async Task<RemoteHostSettings> UpdateHostSettingsAsync(
        RemoteHost host,
        UpdateHostSettingsMessage update,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(update);
        try
        {
            var client = await EnsureClientAsync(host.Id, cancellationToken).ConfigureAwait(false);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(CallTimeout);
            var updated = await client.UpdateHostSettingsAsync(update, limit.Token).ConfigureAwait(false);
            return PlatformModelMapper.Map(updated);
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }
    }

    public async Task<RemoteCleanupResult> RunWorkspaceCleanupAsync(
        RemoteHost host,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        try
        {
            var client = await EnsureClientAsync(host.Id, cancellationToken).ConfigureAwait(false);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeSpan.FromSeconds(30));
            var result = await client.RunWorkspaceCleanupAsync(limit.Token).ConfigureAwait(false);
            return new RemoteCleanupResult(result.RemovedCount, result.SkippedCount, result.Summary);
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }
    }
}
