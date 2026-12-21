using Octopus.Mobile.Teams;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Relay;

namespace Octopus.Mobile.Remote;

// Octopus Teams space listing, active team switching, team cloud & self-hosted machines, and shared sessions.
public sealed partial class LiveRemoteWorkspace
{
    private readonly Dictionary<string, IReadOnlyList<MobileTeamMachine>> _teamMachines = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<MobileTeamSession>> _teamSessions = new(StringComparer.Ordinal);
    private IReadOnlyList<MobileTeamSpace> _teams = [];
    private string? _activeTeamId;

    public string? ActiveTeamId => Volatile.Read(ref _activeTeamId);

    public IReadOnlyList<MobileTeamSpace> Teams
    {
        get
        {
            lock (_stateGate)
            {
                return _teams;
            }
        }
    }

    public async Task<IReadOnlyList<MobileTeamSpace>> ListTeamsAsync(CancellationToken cancellationToken = default)
    {
        var summaries = await CallCloudRelayAsync(
            ep => RelayTeamClient.ListTeamsAsync(ep, cancellationToken),
            cancellationToken).ConfigureAwait(false);

        var mapped = new List<MobileTeamSpace>(summaries.Count);
        lock (_stateGate)
        {
            foreach (var summary in summaries)
            {
                var knownMachines = _teamMachines.TryGetValue(summary.Id, out var cached) ? cached.Count : 0;
                mapped.Add(new MobileTeamSpace(
                    Id: summary.Id,
                    Name: summary.Name,
                    Slug: summary.Slug,
                    Role: summary.Role,
                    Plan: summary.Plan,
                    MemberCount: summary.MemberCount ?? 0,
                    MachineCount: knownMachines,
                    CreatedAt: summary.CreatedAt));
            }
            _teams = mapped;
            if (!string.IsNullOrWhiteSpace(_activeTeamId)
                && mapped.All(t => !string.Equals(t.Id, _activeTeamId, StringComparison.Ordinal)))
            {
                _activeTeamId = null;
            }
        }

        RaiseChanged();
        return mapped;
    }

    public async Task<IReadOnlyList<MobileTeamMachine>> ListTeamMachinesAsync(
        string teamId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(teamId);
        var normalizedId = teamId.Trim();

        var cloudTask = CallTeamListSafeAsync(
            ep => RelayTeamClient.ListCloudMachinesAsync(ep, normalizedId, cancellationToken),
            cancellationToken);
        var selfHostedTask = CallTeamListSafeAsync(
            ep => RelayTeamClient.ListSelfHostedHostsAsync(ep, normalizedId, cancellationToken),
            cancellationToken);

        await Task.WhenAll(cloudTask, selfHostedTask).ConfigureAwait(false);

        var merged = new List<MobileTeamMachine>();
        foreach (var cloud in cloudTask.Result)
        {
            var tags = new List<string> { "cloud" };
            if (!string.IsNullOrWhiteSpace(cloud.Region)) tags.Add(cloud.Region);
            if (!string.IsNullOrWhiteSpace(cloud.PlanId)) tags.Add(cloud.PlanId);
            merged.Add(new MobileTeamMachine(
                Id: cloud.Id,
                TeamId: normalizedId,
                Name: cloud.Name,
                Kind: MobileTeamMachineKind.Cloud,
                DeviceId: cloud.DeviceId,
                State: cloud.State,
                IsOnline: cloud.Online || string.Equals(cloud.State, "running", StringComparison.OrdinalIgnoreCase),
                AccessLevel: cloud.AccessLevel,
                RegionOrOs: cloud.Region,
                Tags: tags,
                LastSeenAt: cloud.UpdatedAt ?? cloud.CreatedAt));
        }

        foreach (var host in selfHostedTask.Result)
        {
            var regionOrOs = string.Join(
                ' ',
                new[] { host.Os, host.Arch }.Where(static s => !string.IsNullOrWhiteSpace(s)));
            merged.Add(new MobileTeamMachine(
                Id: host.Id,
                TeamId: normalizedId,
                Name: host.Name,
                Kind: MobileTeamMachineKind.SelfHosted,
                DeviceId: host.DeviceId,
                State: host.Status,
                IsOnline: host.Online,
                AccessLevel: host.EffectiveAccessLevel,
                RegionOrOs: string.IsNullOrWhiteSpace(regionOrOs) ? null : regionOrOs,
                Tags: host.Tags ?? [],
                LastSeenAt: host.LastSeenAt ?? host.CreatedAt));
        }

        lock (_stateGate)
        {
            _teamMachines[normalizedId] = merged;
            _teams = [.. _teams.Select(t =>
                string.Equals(t.Id, normalizedId, StringComparison.Ordinal)
                    ? t with { MachineCount = merged.Count }
                    : t)];
        }

        RaiseChanged();
        return merged;
    }

    public async Task<IReadOnlyList<MobileTeamSession>> ListTeamSessionsAsync(
        string teamId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(teamId);
        var normalizedId = teamId.Trim();

        var sessions = await CallTeamListSafeAsync(
            ep => RelayTeamClient.ListSharedSessionsAsync(ep, normalizedId, statusFilter: null, cancellationToken),
            cancellationToken).ConfigureAwait(false);

        var mapped = sessions.Select(s => new MobileTeamSession(
            Id: s.Id,
            TeamId: normalizedId,
            HostId: s.HostId,
            HostDeviceId: s.HostDeviceId,
            SessionId: s.SessionId,
            Title: s.Title,
            ProjectName: s.ProjectName,
            AgentId: s.AgentId,
            Status: s.Status,
            PendingApprovalCount: s.PendingApprovalCount,
            LastActivityAt: s.LastActivityAt)).ToList();

        lock (_stateGate)
        {
            _teamSessions[normalizedId] = mapped;
        }

        RaiseChanged();
        return mapped;
    }

    public async Task SetActiveTeamAsync(string? teamId, CancellationToken cancellationToken = default)
    {
        var normalized = string.IsNullOrWhiteSpace(teamId) ? null : teamId.Trim();
        Volatile.Write(ref _activeTeamId, normalized);
        if (normalized is not null)
        {
            await Task.WhenAll(
                ListTeamMachinesAsync(normalized, cancellationToken),
                ListTeamSessionsAsync(normalized, cancellationToken)).ConfigureAwait(false);
        }
        else
        {
            RaiseChanged();
        }
    }

    public async Task<RemoteHost?> OpenTeamMachineAsync(
        MobileTeamMachine machine,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(machine);

        var deviceId = !string.IsNullOrWhiteSpace(machine.DeviceId) ? machine.DeviceId : machine.Id;
        var existing = await UiAsync(() =>
            Hosts.FirstOrDefault(h =>
                string.Equals(h.Id, deviceId, StringComparison.Ordinal)
                || string.Equals(h.CloudMachineId, machine.Id, StringComparison.Ordinal))).ConfigureAwait(false);

        if (existing is not null)
        {
            if (existing.IsCloud)
            {
                return await ConnectCloudHostAsync(existing, cancellationToken).ConfigureAwait(false);
            }
            return existing;
        }

        if (machine.Kind == MobileTeamMachineKind.Cloud && !string.IsNullOrWhiteSpace(machine.DeviceId))
        {
            await ConnectCloudWithRetryAsync(machine.DeviceId, cancellationToken).ConfigureAwait(false);
        }

        var host = await UiAsync(() =>
        {
            if (_states.TryGetValue(deviceId, out var existingState))
            {
                return existingState.Host;
            }
            var created = new RemoteHost(
                deviceId,
                machine.Name,
                machine.IsOnline ? HostLink.Relay : HostLink.Offline,
                isPaired: true)
            {
                Platform = machine.RegionOrOs,
                IsCloud = machine.Kind == MobileTeamMachineKind.Cloud,
                CloudMachineId = machine.Kind == MobileTeamMachineKind.Cloud ? machine.Id : null,
                CloudState = machine.State,
                LastSeen = machine.LastSeenAt,
            };
            var state = new HostState(created) { AccountOnline = machine.IsOnline };
            _states[deviceId] = state;
            Hosts.Add(created);
            return created;
        }).ConfigureAwait(false);

        RaiseChanged();
        return host;
    }

    private async Task<IReadOnlyList<T>> CallTeamListSafeAsync<T>(
        Func<RelayEndpoint, Task<IReadOnlyList<T>>> call,
        CancellationToken cancellationToken)
    {
        try
        {
            return await CallCloudRelayAsync(call, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or RelayException)
        {
            return [];
        }
    }
}
