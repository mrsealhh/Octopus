using Octopus.App.Platform;
using Octopus.App.Sidebar;
using Octopus.Remote.Relay;
using Octopus.Storage;
using RelayTeamCloudMachineInfo = Octopus.Remote.Relay.TeamCloudMachineInfo;

namespace Octopus.App.Remote;

/// <summary>
/// Synchronizes Octopus Team spaces and shared Team Cloud Machines via <see cref="RelayTeamClient"/>
/// into <see cref="AwSidebarState"/> and activates selected team cloud machines on click.
/// </summary>
public sealed class AwTeamSyncBridge : IDisposable
{
    private readonly RelayAccess _relay;
    private readonly ISettingsStore _settings;
    private readonly AwSidebarState _sidebarState;
    private readonly RemoteClientRuntime? _clientRuntime;
    private readonly AwRemoteProjectsBridge? _remoteProjects;
    private readonly AwUiDispatcher? _dispatcher;
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();

    private IReadOnlyList<TeamSummaryInfo> _teams = [];
    private IReadOnlyList<RelayTeamCloudMachineInfo> _machines = [];
    private string? _selectedTeamId;
    private bool _applyingSidebar;
    private bool _started;
    private bool _disposed;

    public AwTeamSyncBridge(
        RelayAccess relay,
        ISettingsStore settings,
        AwSidebarState sidebarState,
        RemoteClientRuntime? clientRuntime = null,
        AwRemoteProjectsBridge? remoteProjects = null,
        AwUiDispatcher? dispatcher = null)
    {
        _relay = relay ?? throw new ArgumentNullException(nameof(relay));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _sidebarState = sidebarState ?? throw new ArgumentNullException(nameof(sidebarState));
        _clientRuntime = clientRuntime;
        _remoteProjects = remoteProjects;
        _dispatcher = dispatcher;

        var savedTeamId = _settings.Current.Remote.SelectedTeamId;
        _selectedTeamId = string.IsNullOrWhiteSpace(savedTeamId) ? null : savedTeamId.Trim();
    }

    /// <summary>Currently cached teams the signed-in account belongs to.</summary>
    public IReadOnlyList<TeamSummaryInfo> Teams => _teams;

    /// <summary>Currently cached cloud machines for <see cref="SelectedTeamId"/>.</summary>
    public IReadOnlyList<RelayTeamCloudMachineInfo> CloudMachines => _machines;

    /// <summary>Currently selected team ID, or <see langword="null"/> for Personal space.</summary>
    public string? SelectedTeamId => _selectedTeamId;

    /// <summary>Raised whenever teams, active space, or team cloud machines change.</summary>
    public event EventHandler? Changed;

    /// <summary>Starts listening to <see cref="RelayAccess.Changed"/> and <see cref="AwSidebarState.Changed"/> and runs an initial sync.</summary>
    public void Start()
    {
        if (_disposed || _started)
        {
            return;
        }

        _started = true;
        _relay.Changed += OnRelayChanged;
        _sidebarState.Changed += OnSidebarChanged;
        _ = Task.Run(() => RefreshAsync(_disposeCts.Token), CancellationToken.None);
    }

    /// <summary>Refreshes team spaces and active team cloud machines from <see cref="RelayTeamClient"/> and updates <see cref="AwSidebarState"/>.</summary>
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token, cancellationToken);
        var ct = linked.Token;

        var acquired = false;
        try
        {
            await _syncGate.WaitAsync(ct).ConfigureAwait(false);
            acquired = true;
            if (_disposed)
            {
                return;
            }

            await _relay.LoadAsync().ConfigureAwait(false);
            if (_relay.Account is null)
            {
                _teams = [];
                _machines = [];
                await ApplyToSidebarAsync([], [], null, ct).ConfigureAwait(false);
                NotifyChanged();
                return;
            }

            IReadOnlyList<TeamSummaryInfo> teams;
            try
            {
                teams = await CallRelayAsync(ep => RelayTeamClient.ListTeamsAsync(ep, ct), ct).ConfigureAwait(false);
            }
            catch (RelayException ex) when (ex.Failure is RelayFailure.Rejected or RelayFailure.Unauthorized)
            {
                _teams = [];
                _machines = [];
                await ApplyToSidebarAsync([], [], null, ct).ConfigureAwait(false);
                NotifyChanged();
                return;
            }

            _teams = teams;
            if (!string.IsNullOrWhiteSpace(_selectedTeamId)
                && !teams.Any(t => string.Equals(t.Id, _selectedTeamId, StringComparison.Ordinal)))
            {
                _selectedTeamId = null;
                PersistSelectedTeamId(null);
            }

            IReadOnlyList<RelayTeamCloudMachineInfo> machines = [];
            if (!string.IsNullOrWhiteSpace(_selectedTeamId))
            {
                var teamId = _selectedTeamId!;
                try
                {
                    machines = await CallRelayAsync(
                        ep => RelayTeamClient.ListCloudMachinesAsync(ep, teamId, ct),
                        ct).ConfigureAwait(false);
                }
                catch (RelayException)
                {
                    machines = [];
                }
            }

            _machines = machines;
            var options = BuildTeamSpaceOptions(teams);
            var sidebarMachines = BuildSidebarMachines(machines);
            await ApplyToSidebarAsync(options, sidebarMachines, _selectedTeamId, ct).ConfigureAwait(false);
            NotifyChanged();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
        }
        finally
        {
            if (acquired)
            {
                try
                {
                    _syncGate.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }
    }

    /// <summary>Switches the active team space (<see langword="null"/> for Personal) and refreshes shared team machines.</summary>
    public async Task SelectTeamSpaceAsync(string? teamId, CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return;
        }

        var normalized = string.IsNullOrWhiteSpace(teamId) ? null : teamId.Trim();
        if (string.Equals(_selectedTeamId, normalized, StringComparison.Ordinal))
        {
            return;
        }

        _selectedTeamId = normalized;
        PersistSelectedTeamId(normalized);
        await RefreshAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Activates a selected team cloud machine by connecting and syncing its remote projects into the sidebar.</summary>
    public async Task<bool> ActivateMachineAsync(AwTeamCloudMachine machine, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(machine);
        if (_disposed)
        {
            return false;
        }

        var info = _machines.FirstOrDefault(m => string.Equals(m.Id, machine.Id, StringComparison.Ordinal));
        var targetDeviceId = !string.IsNullOrWhiteSpace(info?.DeviceId) ? info.DeviceId!.Trim() : machine.Id;
        if (string.IsNullOrWhiteSpace(targetDeviceId))
        {
            return false;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token, cancellationToken);
        var ct = linked.Token;

        try
        {
            var connected = false;
            if (_remoteProjects is not null)
            {
                connected = await _remoteProjects.ConnectAndSyncDeviceAsync(targetDeviceId, isCloud: true, ct).ConfigureAwait(false);
            }
            else if (_clientRuntime is not null)
            {
                _ = await _clientRuntime.ConnectCloudAsync(targetDeviceId, ct).ConfigureAwait(false);
                connected = true;
            }

            if (connected)
            {
                await RunOnUiAsync(() =>
                {
                    if (!_disposed)
                    {
                        _sidebarState.SelectDevice(targetDeviceId);
                    }
                }, ct).ConfigureAwait(false);
            }

            NotifyChanged();
            return connected;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception)
        {
            return false;
        }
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
            _sidebarState.Changed -= OnSidebarChanged;
        }

        try
        {
            _disposeCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            _disposeCts.Dispose();
            _syncGate.Dispose();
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
        catch (RelayException ex) when (ex.Failure == RelayFailure.Unauthorized)
        {
            endpoint = await _relay.GetAsync(fresh: true, cancellationToken).ConfigureAwait(false)
                ?? throw new RelayException(RelayFailure.Unauthorized, ex.Message, ex);
            return await call(endpoint).ConfigureAwait(false);
        }
    }

    private static IReadOnlyList<AwTeamSpaceOption> BuildTeamSpaceOptions(IReadOnlyList<TeamSummaryInfo> teams)
    {
        if (teams.Count == 0)
        {
            return [];
        }

        var options = new List<AwTeamSpaceOption>(teams.Count + 1)
        {
            new(TeamId: null, Name: "Personal"),
        };

        foreach (var team in teams)
        {
            if (string.IsNullOrWhiteSpace(team.Id))
            {
                continue;
            }

            options.Add(new AwTeamSpaceOption(
                TeamId: team.Id,
                Name: string.IsNullOrWhiteSpace(team.Name) ? team.Id : team.Name,
                RoleLabel: team.Role,
                SubscriptionLabel: team.Plan));
        }

        return options;
    }

    private static IReadOnlyList<AwTeamCloudMachine> BuildSidebarMachines(IReadOnlyList<RelayTeamCloudMachineInfo> machines)
    {
        if (machines.Count == 0)
        {
            return [];
        }

        var result = new List<AwTeamCloudMachine>(machines.Count);
        foreach (var m in machines)
        {
            var status = m.Online || string.Equals(m.State, "running", StringComparison.OrdinalIgnoreCase)
                ? AwDeviceConnectionStatus.Online
                : m.State is "starting" or "provisioning"
                    ? AwDeviceConnectionStatus.Connecting
                    : AwDeviceConnectionStatus.Offline;

            var accessBadge = string.Equals(m.AccessLevel, "viewer", StringComparison.OrdinalIgnoreCase)
                ? "RO"
                : string.Equals(m.AccessLevel, "maintainer", StringComparison.OrdinalIgnoreCase)
                    ? "Admin"
                    : "RW";

            var subtitle = !string.IsNullOrWhiteSpace(m.Region)
                ? $"{m.State} · {m.Region}"
                : m.State;

            result.Add(new AwTeamCloudMachine(
                Id: m.Id,
                Name: string.IsNullOrWhiteSpace(m.Name) ? m.Id : m.Name,
                StatusSubtitle: subtitle,
                Status: status,
                AccessLevelBadge: accessBadge));
        }

        return result;
    }

    private Task ApplyToSidebarAsync(
        IReadOnlyList<AwTeamSpaceOption> options,
        IReadOnlyList<AwTeamCloudMachine> machines,
        string? selectedTeamId,
        CancellationToken cancellationToken) =>
        RunOnUiAsync(() =>
        {
            if (_disposed)
            {
                return;
            }

            _applyingSidebar = true;
            try
            {
                _sidebarState.SetTeamSpaces(options, machines, selectedTeamId);
            }
            finally
            {
                _applyingSidebar = false;
            }
        }, cancellationToken);

    private void PersistSelectedTeamId(string? teamId)
    {
        if (!string.Equals(_settings.Current.Remote.SelectedTeamId, teamId, StringComparison.Ordinal))
        {
            _settings.Update(s => s.Remote.SelectedTeamId = teamId);
        }
    }

    private void OnRelayChanged()
    {
        if (_disposed)
        {
            return;
        }

        _ = Task.Run(() => RefreshAsync(_disposeCts.Token), CancellationToken.None);
    }

    private void OnSidebarChanged(object? sender, EventArgs e)
    {
        if (_disposed || _applyingSidebar)
        {
            return;
        }

        var sidebarSelected = string.IsNullOrWhiteSpace(_sidebarState.SelectedTeamId)
            ? null
            : _sidebarState.SelectedTeamId.Trim();
        if (!string.Equals(sidebarSelected, _selectedTeamId, StringComparison.Ordinal))
        {
            _ = Task.Run(() => SelectTeamSpaceAsync(sidebarSelected, _disposeCts.Token), CancellationToken.None);
        }
    }

    private Task RunOnUiAsync(Action action, CancellationToken cancellationToken)
    {
        if (_dispatcher is null || _dispatcher.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }

        return _dispatcher.InvokeAsync(action, cancellationToken);
    }

    private void NotifyChanged() => Changed?.Invoke(this, EventArgs.Empty);
}
