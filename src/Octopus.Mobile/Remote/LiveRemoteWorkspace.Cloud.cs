using Octopus.Mobile.Workspace;
using Octopus.Remote.Relay;
using Octopus.Remote.Security;

namespace Octopus.Mobile.Remote;

// Octopus Cloud Machine provisioning, wake, stop, and direct E2E connection for LiveRemoteWorkspace.
public sealed partial class LiveRemoteWorkspace
{
    private bool _cloudEnabled;
    private MobileCloudMachine? _cloudMachine;

    public bool IsCloudEnabled => _cloudEnabled;

    public MobileCloudMachine? CloudMachine => _cloudMachine;

    public async Task<MobileCloudMachine?> ProvisionCloudAsync(string? name = null, CancellationToken cancellationToken = default)
    {
        var created = await CallCloudRelayAsync(
            ep => RelayCloudClient.CreateMachineAsync(ep, name: name, cancellationToken: cancellationToken),
            cancellationToken).ConfigureAwait(false);
        var mapped = MapCloudMachine(created);
        await ApplyCloudStateAsync(enabled: true, mapped).ConfigureAwait(false);
        _ = RefreshAsync(CancellationToken.None);
        return mapped;
    }

    public async Task<RemoteHost?> WakeCloudAsync(RemoteHost? host = null, CancellationToken cancellationToken = default)
    {
        var machineId = host?.CloudMachineId ?? _cloudMachine?.Id;
        if (string.IsNullOrWhiteSpace(machineId))
        {
            throw new IOException("No Octopus Cloud computer is provisioned for this account.");
        }

        var started = await CallCloudRelayAsync(
            ep => RelayCloudClient.StartMachineAsync(ep, machineId, cancellationToken),
            cancellationToken).ConfigureAwait(false);
        var mapped = MapCloudMachine(started);
        await ApplyCloudStateAsync(enabled: true, mapped).ConfigureAwait(false);

        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(65);
        var pollAttempt = 0;
        while (!cancellationToken.IsCancellationRequested
               && (!string.Equals(mapped.State, "running", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(mapped.DeviceId)))
        {
            if (mapped.State is "failed" or "suspended" or "deleted")
            {
                throw new IOException(mapped.LastError ?? $"Cloud computer entered state '{mapped.State}'.");
            }

            if (DateTimeOffset.UtcNow >= deadline)
            {
                throw new IOException("The cloud computer is still starting up. Please try again shortly.");
            }

            var pollMs = pollAttempt switch
            {
                0 => 400,
                1 => 700,
                _ => 1000,
            };
            pollAttempt++;
            await Task.Delay(TimeSpan.FromMilliseconds(pollMs), cancellationToken).ConfigureAwait(false);
            var latest = await CallCloudRelayAsync(
                ep => RelayCloudClient.GetMachineAsync(ep, machineId, cancellationToken),
                cancellationToken).ConfigureAwait(false);
            mapped = MapCloudMachine(latest);
            await ApplyCloudStateAsync(enabled: true, mapped).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var deviceId = mapped.DeviceId!;
        await ConnectCloudWithRetryAsync(deviceId, cancellationToken).ConfigureAwait(false);

        var connectedHost = await UiAsync(() =>
        {
            if (_states.TryGetValue(deviceId, out var existingState))
            {
                existingState.Host.IsPaired = true;
                existingState.Host.AcceptsPassword = false;
                existingState.Host.IsCloud = true;
                existingState.Host.CloudMachineId = mapped.Id;
                existingState.Host.CloudState = mapped.State;
                existingState.Host.CloudStage = mapped.Stage;
                SyncHostStateLocked(existingState);
                return existingState.Host;
            }
            return null;
        }).ConfigureAwait(false);

        if (connectedHost is not null)
        {
            RaiseChanged();
            _ = RefreshAsync(CancellationToken.None);
            return connectedHost;
        }

        await RefreshAsync(cancellationToken).ConfigureAwait(false);
        return await UiAsync(() => _states.GetValueOrDefault(deviceId)?.Host).ConfigureAwait(false);
    }

    public async Task StopCloudAsync(string machineId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(machineId);
        var stopped = await CallCloudRelayAsync(
            ep => RelayCloudClient.StopMachineAsync(ep, machineId, cancellationToken),
            cancellationToken).ConfigureAwait(false);
        var mapped = MapCloudMachine(stopped);
        await ApplyCloudStateAsync(enabled: true, mapped).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(mapped.DeviceId))
        {
            await _connections.DisconnectAsync(mapped.DeviceId).ConfigureAwait(false);
        }
        _ = RefreshAsync(CancellationToken.None);
    }

    public async Task<RemoteHost?> ConnectCloudHostAsync(RemoteHost host, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (host.IsCloudHibernated || host.Id.StartsWith("cloud:", StringComparison.Ordinal))
        {
            return await WakeCloudAsync(host, cancellationToken).ConfigureAwait(false);
        }

        await ConnectCloudWithRetryAsync(host.Id, cancellationToken).ConfigureAwait(false);
        var needsRefresh = await UiAsync(() =>
        {
            var wasPaired = host.IsPaired;
            host.IsPaired = true;
            host.AcceptsPassword = false;
            if (_states.TryGetValue(host.Id, out var state))
            {
                SyncHostStateLocked(state);
                return !wasPaired;
            }
            return true;
        }).ConfigureAwait(false);

        RaiseChanged();
        if (needsRefresh) _ = RefreshAsync(CancellationToken.None);
        return host;
    }

    private async Task TryRefreshCloudAsync(RelayEndpoint relay, CancellationToken cancellationToken)
    {
        try
        {
            var result = await RelayCloudClient.ListMachinesAsync(relay, cancellationToken).ConfigureAwait(false);
            if (result is null) return;
            var primary = result.Machines.FirstOrDefault();
            var mapped = primary is null ? null : MapCloudMachine(primary);
            await ApplyCloudStateAsync(result.Enabled, mapped).ConfigureAwait(false);
        }
        catch (Exception e) when (e is RelayException or IOException or OperationCanceledException)
        {
        }
    }

    private async Task<T> CallCloudRelayAsync<T>(Func<RelayEndpoint, Task<T>> call, CancellationToken cancellationToken)
    {
        var relay = await _session.GetAsync(fresh: false, cancellationToken).ConfigureAwait(false)
            ?? throw new IOException("Sign in to an Octopus account to manage Cloud computers.");
        try
        {
            return await call(relay).ConfigureAwait(false);
        }
        catch (RelayException e) when (e.Failure == RelayFailure.Unauthorized)
        {
            relay = await _session.GetAsync(fresh: true, cancellationToken).ConfigureAwait(false)
                ?? throw new IOException("Your session ended. Please sign in again.", e);
            return await call(relay).ConfigureAwait(false);
        }
        catch (RelayException e)
        {
            throw new IOException(e.Message, e);
        }
    }

    private async Task ConnectCloudWithRetryAsync(string hostId, CancellationToken cancellationToken)
    {
        Exception? last = null;
        for (var attempt = 0; attempt < 3 && !cancellationToken.IsCancellationRequested; attempt++)
        {
            try
            {
                await _connections.ConnectCloudAsync(hostId, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (HandshakeException)
            {
                throw;
            }
            catch (Exception e) when (e is IOException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                last = e;
                if (attempt < 2)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(attempt == 0 ? 350 : 700), cancellationToken).ConfigureAwait(false);
                }
            }
        }

        if (last is not null) throw new IOException(last.Message, last);
    }

    private async Task ApplyCloudStateAsync(bool enabled, MobileCloudMachine? machine)
    {
        await UiAsync(() =>
        {
            _cloudEnabled = enabled;
            _cloudMachine = machine;
            if (machine is not null)
            {
                var hostKey = !string.IsNullOrWhiteSpace(machine.DeviceId) ? machine.DeviceId : "cloud:" + machine.Id;
                if (_states.TryGetValue(hostKey, out var state))
                {
                    state.Host.IsCloud = true;
                    state.Host.CloudMachineId = machine.Id;
                    state.Host.CloudState = machine.State;
                    state.Host.CloudStage = machine.Stage;
                }
            }
        }).ConfigureAwait(false);
        RaiseChanged();
    }

    private static MobileCloudMachine MapCloudMachine(CloudMachineInfo m) => new(
        Id: m.Id,
        Name: m.Name,
        DeviceId: m.DeviceId,
        State: m.State,
        Stage: m.Stage,
        Online: m.Online,
        Throttled: m.Throttled,
        CpuMilli: m.Plan.CpuMilli,
        MemoryMb: m.Plan.MemoryMb,
        DiskGb: m.Plan.DiskGb,
        TrafficGb: m.Plan.TrafficGb,
        TotalTrafficBytes: m.Usage.TotalTrafficBytes,
        TrafficLimitBytes: m.Usage.TrafficLimitBytes,
        DiskPeakBytes: m.Usage.DiskPeakBytes,
        DiskLimitBytes: m.Usage.DiskLimitBytes,
        LastError: m.LastError);
}
