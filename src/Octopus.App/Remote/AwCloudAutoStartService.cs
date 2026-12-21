using Octopus.App.Platform;
using Octopus.App.Services;
using Octopus.Core.Projects;
using Octopus.Remote.Client;
using Octopus.Remote.Relay;
using Octopus.Remote.Security;
using Octopus.Storage;

namespace Octopus.App.Remote;

/// <summary>
/// Coordinates Octopus Cloud machine auto-start on live non-headless desktop sessions:
/// when <c>Settings.Current.Remote.AutoStartCloud</c> is true and the user is signed into Relay,
/// checks cloud machine status via <see cref="RelayCloudClient"/>, provisions or wakes hibernated machines,
/// polls until running, and connects via <see cref="RemoteClientRuntime.ConnectCloudAsync"/>.
/// </summary>
public sealed class AwCloudAutoStartService : IDisposable
{
    private readonly ISettingsStore _settings;
    private readonly RelayAccess _relay;
    private readonly RemoteClientRuntime? _clientRuntime;
    private readonly AwRemoteProjectsBridge? _remoteProjects;
    private readonly IProjectService? _projects;
    private readonly AwUiDispatcher? _dispatcher;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _stop = new();

    private CancellationTokenSource? _pollCts;
    private (string Url, string AccountId)? _startedFor;
    private CloudMachineInfo? _machine;
    private CloudWakeProgress? _wakeProgress;
    private DateTimeOffset _lastRefreshedAt;
    private bool _cloudEnabled;
    private bool _started;
    private bool _disposed;

    public AwCloudAutoStartService(
        ISettingsStore settings,
        RelayAccess relay,
        RemoteClientRuntime? clientRuntime = null,
        AwRemoteProjectsBridge? remoteProjects = null,
        IProjectService? projects = null,
        AwUiDispatcher? dispatcher = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _relay = relay ?? throw new ArgumentNullException(nameof(relay));
        _clientRuntime = clientRuntime;
        _remoteProjects = remoteProjects;
        _projects = projects;
        _dispatcher = dispatcher;

        if (_clientRuntime is not null)
        {
            _clientRuntime.IsCloudHostCheck = IsCloudHost;
            _clientRuntime.CloudHostWaking += OnCloudHostWaking;
            _clientRuntime.StateChanged += OnRemoteHostStateChanged;
        }
    }

    /// <summary>True when the signed-in relay server has Octopus Cloud enabled.</summary>
    public bool CloudEnabled => _cloudEnabled;

    /// <summary>Latest known snapshot of the account's primary Octopus Cloud machine, if any.</summary>
    public CloudMachineInfo? Machine => _machine;

    /// <summary>Live wake progress reported during tunnel negotiation for the cloud machine.</summary>
    public CloudWakeProgress? ActiveWakeProgress => _wakeProgress;

    /// <summary>Timestamp of the most recent cloud machine refresh.</summary>
    public DateTimeOffset LastRefreshedAt => _lastRefreshedAt;

    /// <summary>Raised whenever <see cref="CloudEnabled"/>, <see cref="Machine"/>, or <see cref="ActiveWakeProgress"/> changes.</summary>
    public event EventHandler? Changed;

    /// <summary>True when <paramref name="hostId"/> matches the account's known cloud machine device ID.</summary>
    public bool IsCloudHost(string? hostId) =>
        !string.IsNullOrWhiteSpace(hostId)
        && _machine is { DeviceId: { Length: > 0 } cloudDeviceId }
        && string.Equals(cloudDeviceId, hostId, StringComparison.Ordinal);

    /// <summary>Begins listening to <see cref="RelayAccess.Changed"/> and triggers an initial background check.</summary>
    public void Start()
    {
        if (_disposed || _started)
        {
            return;
        }

        _started = true;
        _relay.Changed += OnRelayChanged;
        _ = Task.Run(() => EnsureStartedAsync(_stop.Token), CancellationToken.None);
    }

    /// <summary>Refreshes cloud availability and machine status from the relay without provisioning or waking.</summary>
    public async Task<CloudMachineInfo?> RefreshAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return null;
        }

        try
        {
            await _relay.LoadAsync().ConfigureAwait(false);
            if (_relay.Account is null)
            {
                UpdateSnapshot(enabled: false, machine: null);
                return null;
            }

            var list = await CallRelayAsync(ep => RelayCloudClient.ListMachinesAsync(ep, cancellationToken), cancellationToken).ConfigureAwait(false);
            if (list is null || !list.Enabled)
            {
                UpdateSnapshot(enabled: false, machine: null);
                return null;
            }

            var machine = list.Machines.FirstOrDefault();
            _lastRefreshedAt = DateTimeOffset.UtcNow;
            UpdateSnapshot(enabled: true, machine: machine);
            ReconcileStaleCloudPeers(list.Machines);
            EnsureBackgroundPollingIfTransitioning(machine);

            if (machine is { State: "running", DeviceId.Length: > 0 })
            {
                _ = ConnectAndImportBestEffortAsync(machine.DeviceId);
            }

            return machine;
        }
        catch (Exception e) when (e is RelayException or IOException or OperationCanceledException)
        {
            return _machine;
        }
    }

    /// <summary>Refreshes cloud machine state in the background when the cached snapshot is older than <paramref name="minInterval"/>.</summary>
    public void RefreshIfStale(TimeSpan minInterval)
    {
        if (_disposed || _relay.Account is null)
        {
            return;
        }

        if (_lastRefreshedAt != default && DateTimeOffset.UtcNow - _lastRefreshedAt < minInterval)
        {
            return;
        }

        _lastRefreshedAt = DateTimeOffset.UtcNow;
        _ = Task.Run(() => RefreshAsync(_stop.Token), CancellationToken.None);
    }

    /// <summary>
    /// Runs one auto-start check for the currently signed-in account: inspects cloud machine status via
    /// <see cref="RelayCloudClient"/>, provisions or wakes hibernated machines when
    /// <c>Settings.Current.Remote.AutoStartCloud</c> is enabled, and connects via
    /// <see cref="RemoteClientRuntime.ConnectCloudAsync"/>.
    /// </summary>
    public async Task<bool> EnsureStartedAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return false;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return false;
            }

            await _relay.LoadAsync().ConfigureAwait(false);
            if (_relay.Account is not { Id.Length: > 0 } account || RelayAccountClient.ParseUrl(_relay.Url) is not { } parsedUrl)
            {
                _startedFor = null;
                UpdateSnapshot(enabled: false, machine: null);
                return false;
            }

            var autoStartEnabled = _settings.Current.Remote.AutoStartCloud;
            var key = (parsedUrl.GetLeftPart(UriPartial.Authority), account.Id);
            if (_startedFor == key && autoStartEnabled)
            {
                return false;
            }

            var list = await CallRelayAsync(ep => RelayCloudClient.ListMachinesAsync(ep, cancellationToken), cancellationToken).ConfigureAwait(false);
            if (list is null || !list.Enabled)
            {
                UpdateSnapshot(enabled: false, machine: null);
                if (autoStartEnabled)
                {
                    _startedFor = key;
                }

                return false;
            }

            if (!autoStartEnabled)
            {
                var current = list.Machines.FirstOrDefault();
                _lastRefreshedAt = DateTimeOffset.UtcNow;
                UpdateSnapshot(enabled: true, machine: current);
                ReconcileStaleCloudPeers(list.Machines);
                EnsureBackgroundPollingIfTransitioning(current);
                if (current is { State: "running", DeviceId.Length: > 0 })
                {
                    _ = ConnectAndImportBestEffortAsync(current.DeviceId);
                }

                return false;
            }

            if (list.Machines.Count == 0)
            {
                ReconcileStaleCloudPeers(list.Machines);
                var created = await CallRelayAsync(
                    ep => RelayCloudClient.CreateMachineAsync(ep, cancellationToken: cancellationToken),
                    cancellationToken).ConfigureAwait(false);
                _lastRefreshedAt = DateTimeOffset.UtcNow;
                UpdateSnapshot(enabled: true, machine: created);
                EnsureBackgroundPollingIfTransitioning(created);
                _startedFor = key;
                return true;
            }

            var machine = list.Machines[0];
            _lastRefreshedAt = DateTimeOffset.UtcNow;
            UpdateSnapshot(enabled: true, machine: machine);
            ReconcileStaleCloudPeers(list.Machines);

            if (string.Equals(machine.State, "hibernated", StringComparison.OrdinalIgnoreCase))
            {
                var waking = await CallRelayAsync(
                    ep => RelayCloudClient.StartMachineAsync(ep, machine.Id, cancellationToken),
                    cancellationToken).ConfigureAwait(false);
                UpdateSnapshot(enabled: true, machine: waking);
                EnsureBackgroundPollingIfTransitioning(waking);
                _startedFor = key;
                return true;
            }

            EnsureBackgroundPollingIfTransitioning(machine);
            if (string.Equals(machine.State, "running", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(machine.DeviceId))
            {
                _ = ConnectAndImportBestEffortAsync(machine.DeviceId);
            }

            _startedFor = key;
            return false;
        }
        catch (Exception e) when (e is RelayException or IOException or OperationCanceledException)
        {
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Wakes a hibernated cloud machine, polls until running, and connects via account trust.</summary>
    public async Task<CloudMachineInfo?> WakeAndConnectAsync(string machineId, CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(machineId))
        {
            return null;
        }

        try
        {
            var started = await CallRelayAsync(
                ep => RelayCloudClient.StartMachineAsync(ep, machineId, cancellationToken),
                cancellationToken).ConfigureAwait(false);
            UpdateSnapshot(enabled: true, machine: started);
            if (started is { State: "running", DeviceId.Length: > 0 })
            {
                await ConnectAndImportBestEffortAsync(started.DeviceId, cancellationToken).ConfigureAwait(false);
                return started;
            }

            EnsureBackgroundPollingIfTransitioning(started);
            return started;
        }
        catch (Exception e) when (e is RelayException or IOException or OperationCanceledException)
        {
            return _machine;
        }
    }

    /// <summary>Ensures a cloud host is awake, connected via <see cref="RemoteClientRuntime.ConnectCloudAsync"/>, and its projects imported.</summary>
    public async Task ConnectCloudHostAsync(string hostId, CancellationToken cancellationToken = default)
    {
        if (_disposed || _clientRuntime is null || string.IsNullOrWhiteSpace(hostId))
        {
            return;
        }

        if (_machine is { Id.Length: > 0, State: "hibernated" } m
            && string.Equals(m.DeviceId, hostId, StringComparison.Ordinal))
        {
            _ = await WakeAndConnectAsync(m.Id, cancellationToken).ConfigureAwait(false);
            return;
        }

        await ConnectAndImportBestEffortAsync(hostId, cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_started)
        {
            _relay.Changed -= OnRelayChanged;
        }

        if (_clientRuntime is not null)
        {
            _clientRuntime.CloudHostWaking -= OnCloudHostWaking;
            _clientRuntime.StateChanged -= OnRemoteHostStateChanged;
        }

        StopPolling();
        try
        {
            _stop.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            _stop.Dispose();
            _gate.Dispose();
        }
    }

    private async Task ConnectAndImportBestEffortAsync(string deviceId, CancellationToken cancellationToken = default)
    {
        if (_disposed || _clientRuntime is null || string.IsNullOrWhiteSpace(deviceId))
        {
            return;
        }

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, cancellationToken);
            await _clientRuntime.ConnectCloudAsync(deviceId, linked.Token).ConfigureAwait(false);
            if (_remoteProjects is not null)
            {
                await _remoteProjects.ImportHostProjectsAsync(deviceId, linked.Token).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
        }
    }

    private void EnsureBackgroundPollingIfTransitioning(CloudMachineInfo? machine)
    {
        if (machine is null || machine.State is not ("provisioning" or "starting" or "stopping"))
        {
            StopPolling();
            return;
        }

        if (_pollCts is not null)
        {
            return;
        }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        if (Interlocked.CompareExchange(ref _pollCts, cts, null) is not null)
        {
            cts.Dispose();
            return;
        }

        var machineId = machine.Id;
        _ = Task.Run(() => PollUntilSettledAsync(machineId, cts.Token), CancellationToken.None);
    }

    private void StopPolling()
    {
        var cts = Interlocked.Exchange(ref _pollCts, null);
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            cts.Dispose();
        }
    }

    private async Task PollUntilSettledAsync(string machineId, CancellationToken cancellationToken)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(1500));
            for (var i = 0; i < 60 && await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false); i++)
            {
                var updated = await CallRelayAsync(
                    ep => RelayCloudClient.GetMachineAsync(ep, machineId, cancellationToken),
                    cancellationToken).ConfigureAwait(false);
                UpdateSnapshot(enabled: true, machine: updated);
                if (updated.State is not ("provisioning" or "starting" or "stopping"))
                {
                    if (string.Equals(updated.State, "running", StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrWhiteSpace(updated.DeviceId))
                    {
                        _ = ConnectAndImportBestEffortAsync(updated.DeviceId);
                    }

                    break;
                }
            }
        }
        catch (Exception e) when (e is OperationCanceledException or RelayException or IOException)
        {
        }
        finally
        {
            StopPolling();
        }
    }

    private async Task<T> CallRelayAsync<T>(Func<RelayEndpoint, Task<T>> call, CancellationToken cancellationToken)
    {
        var endpoint = await _relay.GetAsync(fresh: false, cancellationToken).ConfigureAwait(false)
            ?? throw new RelayException(RelayFailure.Unauthorized, "signed out");
        try
        {
            return await call(endpoint).ConfigureAwait(false);
        }
        catch (RelayException e) when (e.Failure == RelayFailure.Unauthorized)
        {
            endpoint = await _relay.GetAsync(fresh: true, cancellationToken).ConfigureAwait(false)
                ?? throw new RelayException(RelayFailure.Unauthorized, e.Message, e);
            return await call(endpoint).ConfigureAwait(false);
        }
    }

    private void ReconcileStaleCloudPeers(IReadOnlyList<CloudMachineInfo> activeMachines)
    {
        if (_disposed || _clientRuntime is null)
        {
            return;
        }

        var activeDeviceIds = activeMachines
            .Where(static m => !string.IsNullOrWhiteSpace(m.DeviceId))
            .Select(static m => m.DeviceId!)
            .ToHashSet(StringComparer.Ordinal);
        var fallbackDeviceKey = activeDeviceIds.FirstOrDefault() is { Length: > 0 } currentId
            ? DeviceKeys.Remote(currentId)
            : DeviceKeys.Local;

        var staleIds = _clientRuntime.Hosts.Peers
            .Where(peer => string.Equals(peer.Via, PairedVia.Account, StringComparison.Ordinal) && !activeDeviceIds.Contains(peer.Id))
            .Select(static peer => peer.Id)
            .ToList();
        foreach (var staleId in staleIds)
        {
            _ = CleanupRetiredCloudHostAsync(staleId, fallbackDeviceKey);
        }
    }

    private async Task CleanupRetiredCloudHostAsync(string hostId, string fallbackDeviceKey)
    {
        if (_disposed || string.IsNullOrWhiteSpace(hostId))
        {
            return;
        }

        if (_clientRuntime is not null)
        {
            try
            {
                await _clientRuntime.RemoveHostAsync(hostId).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        if (_projects is not null)
        {
            void Remove() => _projects.RemoveRemoteHostProjects(hostId, fallbackDeviceKey);
            if (_dispatcher is null || _dispatcher.CheckAccess())
            {
                Remove();
            }
            else
            {
                _dispatcher.Post(Remove);
            }
        }
    }

    private void UpdateSnapshot(bool enabled, CloudMachineInfo? machine)
    {
        _cloudEnabled = enabled;
        _machine = machine;
        if (machine is null || string.Equals(machine.State, "running", StringComparison.OrdinalIgnoreCase))
        {
            _wakeProgress = null;
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void OnRelayChanged()
    {
        if (_disposed)
        {
            return;
        }

        _ = Task.Run(() => EnsureStartedAsync(_stop.Token), CancellationToken.None);
    }

    private void OnCloudHostWaking(string hostId, CloudWakeProgress progress)
    {
        if (_disposed || !IsCloudHost(hostId))
        {
            return;
        }

        _wakeProgress = progress;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void OnRemoteHostStateChanged(string hostId)
    {
        if (_disposed || !IsCloudHost(hostId))
        {
            return;
        }

        if (_clientRuntime?.StateOf(hostId) == RemoteHostState.Connected && _wakeProgress is not null)
        {
            _wakeProgress = null;
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }
}
