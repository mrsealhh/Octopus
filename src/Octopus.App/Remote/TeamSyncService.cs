using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Octopus.Agents.Providers;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Remote.Client;
using Octopus.Remote.Relay;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;
using Octopus.Storage;
using TeamCloudMachineInfo = Octopus.Remote.Client.TeamCloudMachineInfo;

namespace Octopus.App.Remote;

/// <summary>
/// App-level coordinator for Octopus Team sessions (<c>design/team/*</c>):
/// <list type="bullet">
/// <item>Fetches <c>GET /v1/teams</c>, <c>GET /v1/teams/{teamId}/bootstrap</c>, and <c>GET /v1/teams/{teamId}/cloud/machines</c> on startup, sign-in changes, and space switches.</item>
/// <item>Synchronizes the 3 read-only per-protocol <see cref="ModelProviderRecord"/> entries (<c>Source = "team"</c>) via <see cref="TeamProviderRecordBuilder.BuildForTeam"/> and removes stale team providers on switch/sign-out.</item>
/// <item>Parses <c>teamConfigJson</c> &amp; <c>enforcedPolicyJson</c> into <see cref="ITeamConfigService.SetTeamCloudConfig"/> and clears them on sign-out/offboarding.</item>
/// <item>Implements <see cref="ITeamProviderBridge"/> with lazily-started per-team <c>127.0.0.1</c> loopback proxies injecting fresh <c>oa1.*</c> Bearer tokens.</item>
/// <item>Connects to shared team cloud machines via <see cref="TeamConnectClient"/> with ephemeral <see cref="PeerExpectation.Paired(DevicePublicKey)"/> handshakes, automatic ticket renewal, and non-retrying revocation handling.</item>
/// </list>
/// </summary>
public sealed class TeamSyncService : ITeamProviderBridge, IDisposable
{
    private readonly RelayAccess? _relay;
    private readonly IModelProviderService _providers;
    private readonly ITeamConfigService _teamConfig;
    private readonly ISettingsStore? _settings;
    private readonly RemoteClientRuntime? _remoteClient;
    private readonly RemoteIdentityProvider? _identity;
    private readonly ITeamApiClient _api;
    private readonly TeamConnectClient _connectClient;
    private readonly bool _ownsConnectClient;
    private readonly Func<bool, CancellationToken, Task<TeamAuthEndpoint?>> _authSupplier;
    private readonly Func<bool> _isSignedIn;
    private readonly Func<string, CancellationToken, Task<IMessageTransport>>? _customDialer;
    private readonly TeamProviderBridge _bridge;
    private readonly Lock _disposeLock = new();
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly ConcurrentDictionary<string, TeamMachineSession> _sessionsByMachineId = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _machineIdByHostId = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _connectingMachines = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _revokedMachines = new(StringComparer.Ordinal);
    private readonly HashSet<string> _syncedConfigTeamIds = new(StringComparer.Ordinal);
    private int _activeOps;
    private bool _started;
    private volatile bool _disposed;
    private bool _resourcesDisposed;

    public TeamSyncService(
        RelayAccess relay,
        IModelProviderService providers,
        ITeamConfigService teamConfig,
        ISettingsStore? settings = null,
        RemoteClientRuntime? remoteClient = null,
        RemoteIdentityProvider? identity = null)
        : this(
            relay: relay ?? throw new ArgumentNullException(nameof(relay)),
            providers: providers,
            teamConfig: teamConfig,
            settings: settings,
            remoteClient: remoteClient,
            identity: identity,
            apiClient: null,
            connectClient: null,
            authSupplier: null,
            isSignedIn: null,
            customDialer: null,
            gatewayHttpClient: null)
    {
    }

    internal TeamSyncService(
        RelayAccess? relay,
        IModelProviderService providers,
        ITeamConfigService teamConfig,
        ISettingsStore? settings = null,
        RemoteClientRuntime? remoteClient = null,
        RemoteIdentityProvider? identity = null,
        ITeamApiClient? apiClient = null,
        TeamConnectClient? connectClient = null,
        Func<bool, CancellationToken, Task<TeamAuthEndpoint?>>? authSupplier = null,
        Func<bool>? isSignedIn = null,
        Func<string, CancellationToken, Task<IMessageTransport>>? customDialer = null,
        HttpClient? gatewayHttpClient = null)
    {
        _relay = relay;
        _providers = providers ?? throw new ArgumentNullException(nameof(providers));
        _teamConfig = teamConfig ?? throw new ArgumentNullException(nameof(teamConfig));
        _settings = settings;
        _remoteClient = remoteClient;
        _identity = identity;
        _customDialer = customDialer;

        if (connectClient is not null)
        {
            _connectClient = connectClient;
            _ownsConnectClient = false;
        }
        else
        {
            _connectClient = new TeamConnectClient();
            _ownsConnectClient = true;
        }

        _api = apiClient ?? _connectClient;
        _authSupplier = authSupplier ?? SupplyRelayAuthAsync;
        _isSignedIn = isSignedIn ?? (() => _relay?.Account is not null);

        var version = RelayClientInfo.AppVersion ?? "1.0";
        _bridge = new TeamProviderBridge(
            ResolveGatewayUpstreamAsync,
            userAgent: $"Octopus/{version}",
            upstreamHttp: gatewayHttpClient);

        var savedTeamId = _settings?.Current.Remote.SelectedTeamId;
        ActiveTeamId = string.IsNullOrWhiteSpace(savedTeamId) ? null : savedTeamId.Trim();
    }

    public event EventHandler? Changed;

    public bool IsSignedIn => _isSignedIn();
    public IReadOnlyList<TeamSummary> Teams { get; private set; } = [];
    public string? ActiveTeamId { get; private set; }
    public bool IsTeamSpace => !string.IsNullOrWhiteSpace(ActiveTeamId);
    public TeamSummary? ActiveTeam => string.IsNullOrWhiteSpace(ActiveTeamId)
        ? null
        : Teams.FirstOrDefault(t => string.Equals(t.Id, ActiveTeamId, StringComparison.Ordinal));
    public TeamBootstrapInfo? ActiveBootstrap { get; private set; }
    public TeamEnforcedPolicy? ActiveEnforcedPolicy { get; private set; }
    public IReadOnlyList<TeamCloudMachineInfo> CloudMachines { get; private set; } = [];
    public bool IsSyncing { get; private set; }
    public string? LastError { get; private set; }
    public bool IsAccessRevoked { get; private set; }

    /// <summary>Subscribes to relay sign-in changes and runs an initial background sync.</summary>
    public void Start()
    {
        if (_disposed || _started) return;
        _started = true;
        _relay?.Changed += OnRelayChanged;
        _ = Task.Run(() => RefreshAsync(CancellationToken.None));
    }

    /// <summary>
    /// Refreshes the user's team list and, if a team space is active, syncs bootstrap config, enforced policy,
    /// read-only Team Providers, and shared team cloud machines. Clears all cached team state when signed out.
    /// </summary>
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        if (!TryEnterOperation(out var disposeToken)) return;

        var gateAcquired = false;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, disposeToken);
            var ct = linked.Token;

            await _syncGate.WaitAsync(ct).ConfigureAwait(false);
            gateAcquired = true;
            if (_disposed) return;

            if (_relay is not null)
            {
                await _relay.LoadAsync().ConfigureAwait(false);
            }

            if (!IsSignedIn)
            {
                await ClearAllStateLockedAsync(resetPersistedSelection: false, ct).ConfigureAwait(false);
                Changed?.Invoke(this, EventArgs.Empty);
                return;
            }

            IsSyncing = true;
            LastError = null;
            Changed?.Invoke(this, EventArgs.Empty);

            var auth = await _authSupplier(false, ct).ConfigureAwait(false);
            if (auth is null)
            {
                await ClearAllStateLockedAsync(resetPersistedSelection: false, ct).ConfigureAwait(false);
                return;
            }

            IReadOnlyList<TeamSummary> teams;
            try
            {
                teams = await CallWithRefreshAsync(
                    (ep, token) => _api.ListTeamsAsync(ep.ServerBaseUrl, ep.BearerToken, token),
                    auth,
                    ct).ConfigureAwait(false);
            }
            catch (TeamApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                // Server does not expose /v1/teams yet: stay quiet in Personal mode.
                await ClearAllStateLockedAsync(resetPersistedSelection: false, ct).ConfigureAwait(false);
                return;
            }

            Teams = teams;
            IsAccessRevoked = false;

            if (!string.IsNullOrWhiteSpace(ActiveTeamId))
            {
                var matchingTeam = teams.FirstOrDefault(t => string.Equals(t.Id, ActiveTeamId, StringComparison.Ordinal));
                if (matchingTeam is null || !matchingTeam.IsActiveMember)
                {
                    // Member was removed or suspended from the previously active team: clear cache & return to Personal without retrying.
                    var removedTeamId = ActiveTeamId!;
                    await ClearTeamArtifactsLockedAsync(removedTeamId, ct).ConfigureAwait(false);
                    ActiveTeamId = null;
                    ActiveBootstrap = null;
                    ActiveEnforcedPolicy = null;
                    CloudMachines = [];
                    IsAccessRevoked = true;
                    LastError = "You no longer have active access to the selected team.";
                    PersistSelectedTeamId(null);
                    return;
                }

                await SyncActiveTeamLockedAsync(matchingTeam, auth, ct).ConfigureAwait(false);
            }
            else
            {
                await RemoveAllTeamProvidersLockedAsync(keepTeamId: null, ct).ConfigureAwait(false);
                ActiveBootstrap = null;
                ActiveEnforcedPolicy = null;
                CloudMachines = [];
            }
        }
        catch (TeamAccessRevokedException ex)
        {
            IsAccessRevoked = true;
            LastError = ex.Message;
            var revokedTeamId = ActiveTeamId;
            ActiveTeamId = null;
            PersistSelectedTeamId(null);
            if (!string.IsNullOrWhiteSpace(revokedTeamId))
            {
                await ClearTeamArtifactsLockedAsync(revokedTeamId!, CancellationToken.None).ConfigureAwait(false);
            }
            ActiveBootstrap = null;
            ActiveEnforcedPolicy = null;
            CloudMachines = [];
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || disposeToken.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (_disposed)
        {
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
        }
        finally
        {
            IsSyncing = false;
            if (gateAcquired)
            {
                try { _syncGate.Release(); } catch (ObjectDisposedException) { }
            }
            ExitOperation();
            if (!_disposed)
            {
                Changed?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    /// <summary>
    /// Switches between Personal space (<paramref name="teamId"/> = <c>null</c>) and a Team space.
    /// Cleans up the previous team's cached providers, cloud config, and active sessions, then syncs the new team.
    /// </summary>
    public async Task SelectSpaceAsync(string? teamId, CancellationToken cancellationToken = default)
    {
        if (!TryEnterOperation(out var disposeToken)) return;

        var normalized = string.IsNullOrWhiteSpace(teamId) ? null : teamId.Trim();
        var gateAcquired = false;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, disposeToken);
            var ct = linked.Token;

            await _syncGate.WaitAsync(ct).ConfigureAwait(false);
            gateAcquired = true;
            if (_disposed) return;

            var previousTeamId = ActiveTeamId;
            if (!string.Equals(previousTeamId, normalized, StringComparison.Ordinal))
            {
                ActiveTeamId = normalized;
                ActiveBootstrap = null;
                ActiveEnforcedPolicy = null;
                CloudMachines = [];
                IsAccessRevoked = false;
                LastError = null;
                PersistSelectedTeamId(normalized);

                if (!string.IsNullOrWhiteSpace(previousTeamId))
                {
                    await ClearTeamArtifactsLockedAsync(previousTeamId!, ct).ConfigureAwait(false);
                }
            }

            if (normalized is null)
            {
                await RemoveAllTeamProvidersLockedAsync(keepTeamId: null, ct).ConfigureAwait(false);
                return;
            }

            if (!IsSignedIn)
            {
                return;
            }

            IsSyncing = true;
            Changed?.Invoke(this, EventArgs.Empty);

            var auth = await _authSupplier(false, ct).ConfigureAwait(false);
            if (auth is null)
            {
                return;
            }

            if (Teams.Count == 0)
            {
                Teams = await CallWithRefreshAsync(
                    (ep, token) => _api.ListTeamsAsync(ep.ServerBaseUrl, ep.BearerToken, token),
                    auth,
                    ct).ConfigureAwait(false);
            }

            var team = Teams.FirstOrDefault(t => string.Equals(t.Id, normalized, StringComparison.Ordinal));
            if (team is null)
            {
                await ClearTeamArtifactsLockedAsync(normalized, ct).ConfigureAwait(false);
                ActiveTeamId = null;
                PersistSelectedTeamId(null);
                IsAccessRevoked = true;
                LastError = "Selected team is no longer available.";
                return;
            }

            await SyncActiveTeamLockedAsync(team, auth, ct).ConfigureAwait(false);
        }
        catch (TeamAccessRevokedException ex)
        {
            IsAccessRevoked = true;
            LastError = ex.Message;
            ActiveTeamId = null;
            PersistSelectedTeamId(null);
            if (!string.IsNullOrWhiteSpace(normalized))
            {
                await ClearTeamArtifactsLockedAsync(normalized!, CancellationToken.None).ConfigureAwait(false);
            }
            ActiveBootstrap = null;
            ActiveEnforcedPolicy = null;
            CloudMachines = [];
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || disposeToken.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (_disposed)
        {
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
        }
        finally
        {
            IsSyncing = false;
            if (gateAcquired)
            {
                try { _syncGate.Release(); } catch (ObjectDisposedException) { }
            }
            ExitOperation();
            if (!_disposed)
            {
                Changed?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    /// <summary>Refreshes only the shared cloud machine list for the active team.</summary>
    public async Task RefreshCloudMachinesAsync(CancellationToken cancellationToken = default)
    {
        var teamId = ActiveTeamId;
        if (string.IsNullOrWhiteSpace(teamId) || !IsSignedIn || !TryEnterOperation(out var disposeToken)) return;

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, disposeToken);
            var ct = linked.Token;

            var auth = await _authSupplier(false, ct).ConfigureAwait(false);
            if (auth is null || _disposed || !string.Equals(ActiveTeamId, teamId, StringComparison.Ordinal)) return;
            var machines = await CallWithRefreshAsync(
                (ep, token) => _api.ListCloudMachinesAsync(ep.ServerBaseUrl, ep.BearerToken, teamId, token),
                auth,
                ct).ConfigureAwait(false);
            if (_disposed || !string.Equals(ActiveTeamId, teamId, StringComparison.Ordinal)) return;
            CloudMachines = machines;
            LastError = null;
        }
        catch (TeamAccessRevokedException ex)
        {
            if (_disposed || !string.Equals(ActiveTeamId, teamId, StringComparison.Ordinal)) return;
            IsAccessRevoked = true;
            LastError = ex.Message;
            CloudMachines = [];
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || disposeToken.IsCancellationRequested)
        {
            return;
        }
        catch (ObjectDisposedException) when (_disposed)
        {
            return;
        }
        catch (Exception ex)
        {
            if (!_disposed && string.Equals(ActiveTeamId, teamId, StringComparison.Ordinal))
            {
                LastError = ex.Message;
            }
        }
        finally
        {
            ExitOperation();
        }

        if (!_disposed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// Connects to a shared team cloud machine via <see cref="TeamConnectClient"/> and adopts it ephemerally into
    /// <see cref="RemoteClientRuntime"/> (never written to <see cref="PairedPeerStore"/>).
    /// Handles 403 / <c>NotAllowed</c> revocation gracefully without auto-retrying.
    /// </summary>
    public async Task<TeamMachineSession?> ConnectCloudMachineAsync(
        TeamCloudMachineInfo machine,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(machine);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_sessionsByMachineId.TryGetValue(machine.Id, out var existing)
            && existing.State is TeamSessionState.Connected or TeamSessionState.Refreshing)
        {
            return existing;
        }

        if (!TryEnterOperation(out var disposeToken))
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return null;
        }

        if (!_connectingMachines.TryAdd(machine.Id, true))
        {
            ExitOperation();
            return null;
        }

        _revokedMachines.TryRemove(machine.Id, out _);
        Changed?.Invoke(this, EventArgs.Empty);

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, disposeToken);
            var ct = linked.Token;

            var identity = _identity is not null
                ? await _identity.GetAsync().ConfigureAwait(false)
                : throw new InvalidOperationException("Device identity provider is unavailable.");

            var description = _remoteClient?.Description
                ?? new DeviceDescription(Environment.MachineName, DeviceKind.Desktop);

            var session = await _connectClient.ConnectMachineAsync(
                teamId: machine.TeamId,
                machineId: machine.Id,
                clientIdentity: identity,
                clientDescription: description,
                hello: RemoteHostRuntime.Hello,
                authSupplier: _authSupplier,
                dialTransport: DialTeamMachineAsync,
                cancellationToken: ct).ConfigureAwait(false);

            // Guard against concurrent disposal or space switch while connecting.
            if (_disposed
                || (!string.IsNullOrWhiteSpace(ActiveTeamId)
                    && !string.Equals(ActiveTeamId, machine.TeamId, StringComparison.Ordinal)))
            {
                try { await session.DisposeAsync().ConfigureAwait(false); } catch { }
                return null;
            }

            TeamMachineSession? replaced = null;
            _sessionsByMachineId.AddOrUpdate(
                machine.Id,
                session,
                (_, prev) =>
                {
                    if (!ReferenceEquals(prev, session))
                    {
                        replaced = prev;
                    }
                    return session;
                });
            if (replaced is not null)
            {
                replaced.StateChanged -= OnTeamSessionStateChanged;
                if (!string.Equals(replaced.HostDeviceId, session.HostDeviceId, StringComparison.Ordinal))
                {
                    _machineIdByHostId.TryRemove(replaced.HostDeviceId, out _);
                }
                try { await replaced.DisposeAsync().ConfigureAwait(false); } catch { }
            }

            _machineIdByHostId[session.HostDeviceId] = machine.Id;
            session.StateChanged += OnTeamSessionStateChanged;

            _remoteClient?.AdoptEphemeralTeamClient(
                session.HostDeviceId,
                session.Client,
                displayName: machine.Name,
                throughRelay: true);

            LastError = null;
            IsAccessRevoked = false;
            return session;
        }
        catch (TeamAccessRevokedException ex)
        {
            if (!_disposed)
            {
                _revokedMachines[machine.Id] = ex.Message;
                LastError = ex.Message;
                IsAccessRevoked = true;
                if (!string.IsNullOrWhiteSpace(machine.DeviceId))
                {
                    _remoteClient?.MarkTeamAccessRevoked(machine.DeviceId!, ex.Message);
                }
            }
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (disposeToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                LastError = ex.Message;
            }
            return null;
        }
        finally
        {
            _connectingMachines.TryRemove(machine.Id, out _);
            ExitOperation();
            if (!_disposed)
            {
                Changed?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    public async Task DisconnectCloudMachineAsync(string machineId)
    {
        if (string.IsNullOrWhiteSpace(machineId)) return;
        if (_sessionsByMachineId.TryRemove(machineId, out var session))
        {
            session.StateChanged -= OnTeamSessionStateChanged;
            _machineIdByHostId.TryRemove(session.HostDeviceId, out _);
            if (_remoteClient is not null)
            {
                await _remoteClient.DisconnectAsync(session.HostDeviceId).ConfigureAwait(false);
            }
            await session.DisposeAsync().ConfigureAwait(false);
            if (!_disposed)
            {
                Changed?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    public TeamMachineSession? GetSessionForMachine(string? machineId) =>
        !string.IsNullOrWhiteSpace(machineId) && _sessionsByMachineId.TryGetValue(machineId.Trim(), out var session)
            ? session
            : null;

    public TeamMachineSession? GetSessionForHost(string? hostDeviceId)
    {
        if (string.IsNullOrWhiteSpace(hostDeviceId)) return null;
        if (_machineIdByHostId.TryGetValue(hostDeviceId.Trim(), out var machineId)
            && _sessionsByMachineId.TryGetValue(machineId, out var session))
        {
            return session;
        }
        return null;
    }

    public bool IsMachineConnecting(string? machineId) =>
        !string.IsNullOrWhiteSpace(machineId) && _connectingMachines.ContainsKey(machineId.Trim());

    public bool IsMachineConnected(string? machineId) =>
        GetSessionForMachine(machineId) is { State: TeamSessionState.Connected or TeamSessionState.Refreshing };

    public string? GetMachineRevocationError(string? machineId) =>
        !string.IsNullOrWhiteSpace(machineId) && _revokedMachines.TryGetValue(machineId.Trim(), out var reason)
            ? reason
            : null;

    /// <summary>True when <paramref name="hostDeviceId"/> is a connected team cloud host with read-only <c>viewer</c> access.</summary>
    public bool IsHostReadOnlyViewer(string? hostDeviceId)
    {
        if (string.IsNullOrWhiteSpace(hostDeviceId)) return false;
        if (GetSessionForHost(hostDeviceId) is { } session)
        {
            return session.IsReadOnlyViewer;
        }
        return _remoteClient?.IsTeamReadOnlyViewer(hostDeviceId) == true;
    }

    /// <summary>Returns the live access level (<c>viewer</c>/<c>operator</c>/<c>maintainer</c>) for a connected team host, or null.</summary>
    public string? GetHostAccessLevel(string? hostDeviceId)
    {
        if (string.IsNullOrWhiteSpace(hostDeviceId)) return null;
        if (GetSessionForHost(hostDeviceId) is { } session)
        {
            return session.CurrentAuth.AccessLevel;
        }
        return _remoteClient?.TeamAccessLevelOf(hostDeviceId);
    }

    /// <inheritdoc />
    public Task<CoWorkRuntimeEndpoint?> ResolveRuntimeEndpointAsync(
        string teamId,
        ProviderProtocol protocol,
        CancellationToken cancellationToken = default) =>
        _bridge.ResolveRuntimeEndpointAsync(teamId, protocol, cancellationToken);

    private async Task SyncActiveTeamLockedAsync(TeamSummary team, TeamAuthEndpoint auth, CancellationToken cancellationToken)
    {
        var bootstrap = await CallWithRefreshAsync(
            (ep, ct) => _api.GetBootstrapAsync(ep.ServerBaseUrl, ep.BearerToken, team.Id, ct),
            auth,
            cancellationToken).ConfigureAwait(false);

        ActiveBootstrap = bootstrap;

        // Parse Layer 3 TeamCloudConfig & Layer 6 TeamEnforcedPolicy and push into 6-layer ITeamConfigService
        TeamConfigDocument? cloudConfig = null;
        if (!string.IsNullOrWhiteSpace(bootstrap.TeamConfigJson))
        {
            try
            {
                cloudConfig = JsonSerializer.Deserialize(bootstrap.TeamConfigJson, TeamConfigJsonContext.Default.TeamConfigDocument);
            }
            catch (JsonException)
            {
                cloudConfig = null;
            }
        }

        TeamEnforcedPolicy? enforcedPolicy = null;
        if (!string.IsNullOrWhiteSpace(bootstrap.EnforcedPolicyJson))
        {
            try
            {
                enforcedPolicy = JsonSerializer.Deserialize(bootstrap.EnforcedPolicyJson, TeamConfigJsonContext.Default.TeamEnforcedPolicy);
            }
            catch (JsonException)
            {
                enforcedPolicy = null;
            }
        }

        ActiveEnforcedPolicy = enforcedPolicy;
        _teamConfig.SetTeamCloudConfig(new TeamCloudConfigSnapshot(
            TeamId: bootstrap.TeamId,
            Version: bootstrap.ConfigVersion,
            CloudConfig: cloudConfig,
            EnforcedPolicy: enforcedPolicy,
            UpdatedAt: DateTimeOffset.UtcNow));
        _syncedConfigTeamIds.Add(bootstrap.TeamId);

        // Sync 3 read-only Team Providers into IModelProviderService (cleaning up any other team's stale providers)
        await RemoveAllTeamProvidersLockedAsync(keepTeamId: bootstrap.TeamId, cancellationToken).ConfigureAwait(false);
        var models = BuildModelsFromBootstrap(bootstrap, enforcedPolicy);
        var hasEnabledTeamProvider = bootstrap.Providers.Count == 0 || bootstrap.Providers.Any(p => p.Enabled);
        var teamRecords = TeamProviderRecordBuilder.BuildForTeam(
            teamId: bootstrap.TeamId,
            teamDisplayName: bootstrap.Name,
            serverBaseUrl: auth.ServerBaseUrl,
            models: models,
            enabled: bootstrap.SubscriptionUsable && hasEnabledTeamProvider);

        foreach (var record in teamRecords)
        {
            await _providers.SaveAsync(record, newApiKey: null, cancellationToken).ConfigureAwait(false);
        }

        // Fetch shared team cloud machines (best-effort if endpoint returns 404 on older servers)
        try
        {
            CloudMachines = await CallWithRefreshAsync(
                (ep, ct) => _api.ListCloudMachinesAsync(ep.ServerBaseUrl, ep.BearerToken, team.Id, ct),
                auth,
                cancellationToken).ConfigureAwait(false);
        }
        catch (TeamApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            CloudMachines = [];
        }
    }

    private static IReadOnlyList<ManagedModelSpec> BuildModelsFromBootstrap(TeamBootstrapInfo bootstrap, TeamEnforcedPolicy? enforcedPolicy)
    {
        var blocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (enforcedPolicy?.BlockedModels is { Count: > 0 } policyBlocked)
        {
            foreach (var m in policyBlocked)
            {
                if (!string.IsNullOrWhiteSpace(m)) blocked.Add(m.Trim());
            }
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var specs = new List<ManagedModelSpec>();

        void TryAddModel(string? modelId)
        {
            if (string.IsNullOrWhiteSpace(modelId)) return;
            var id = modelId.Trim();
            if (blocked.Contains(id) || !seen.Add(id)) return;
            specs.Add(new ManagedModelSpec { Id = id, Enabled = true });
        }

        if (!string.IsNullOrWhiteSpace(enforcedPolicy?.ForcedModel))
        {
            TryAddModel(enforcedPolicy.ForcedModel);
        }

        if (enforcedPolicy?.AllowedModels is { Count: > 0 } policyAllowed)
        {
            foreach (var m in policyAllowed) TryAddModel(m);
        }

        foreach (var p in bootstrap.Providers.Where(p => p.Enabled))
        {
            foreach (var bm in p.BlockedModels)
            {
                if (!string.IsNullOrWhiteSpace(bm)) blocked.Add(bm.Trim());
            }

            foreach (var am in p.AllowedModels)
            {
                TryAddModel(am);
            }

            TryAddModel(p.FallbackModel);
        }

        return specs;
    }

    private async Task ClearAllStateLockedAsync(bool resetPersistedSelection, CancellationToken cancellationToken)
    {
        Teams = [];
        ActiveBootstrap = null;
        ActiveEnforcedPolicy = null;
        CloudMachines = [];
        IsAccessRevoked = false;
        LastError = null;
        _revokedMachines.Clear();

        if (resetPersistedSelection)
        {
            ActiveTeamId = null;
            PersistSelectedTeamId(null);
        }

        foreach (var syncedTeamId in _syncedConfigTeamIds.ToList())
        {
            _teamConfig.ClearTeamCloudConfig(syncedTeamId);
        }
        _syncedConfigTeamIds.Clear();

        await RemoveAllTeamProvidersLockedAsync(keepTeamId: null, cancellationToken).ConfigureAwait(false);
        _bridge.InvalidateAll(disposeProxies: true);
        await DisconnectAllTeamSessionsAsync(teamIdFilter: null).ConfigureAwait(false);
    }

    private async Task ClearTeamArtifactsLockedAsync(string teamId, CancellationToken cancellationToken)
    {
        _teamConfig.ClearTeamCloudConfig(teamId);
        _syncedConfigTeamIds.Remove(teamId);
        _bridge.InvalidateTeam(teamId);
        await DisconnectAllTeamSessionsAsync(teamIdFilter: teamId).ConfigureAwait(false);

        foreach (var provider in _providers.ListProviders())
        {
            if (IsTeamProviderFor(provider, teamId))
            {
                await _providers.RemoveAsync(provider.Id, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task RemoveAllTeamProvidersLockedAsync(string? keepTeamId, CancellationToken cancellationToken)
    {
        foreach (var provider in _providers.ListProviders())
        {
            if (!IsAnyTeamProvider(provider)) continue;
            if (!string.IsNullOrWhiteSpace(keepTeamId) && IsTeamProviderFor(provider, keepTeamId!)) continue;
            await _providers.RemoveAsync(provider.Id, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task DisconnectAllTeamSessionsAsync(string? teamIdFilter)
    {
        foreach (var (machineId, session) in _sessionsByMachineId.ToArray())
        {
            if (teamIdFilter is not null && !string.Equals(session.TeamId, teamIdFilter, StringComparison.Ordinal))
            {
                continue;
            }
            if (_sessionsByMachineId.TryRemove(machineId, out var removed))
            {
                removed.StateChanged -= OnTeamSessionStateChanged;
                _machineIdByHostId.TryRemove(removed.HostDeviceId, out _);
                if (_remoteClient is not null)
                {
                    await _remoteClient.DisconnectAsync(removed.HostDeviceId).ConfigureAwait(false);
                }
                try { await removed.DisposeAsync().ConfigureAwait(false); }
                catch { }
            }
        }
    }

    private void OnTeamSessionStateChanged(TeamMachineSession session)
    {
        if (session.IsRevoked)
        {
            _sessionsByMachineId.TryRemove(session.MachineId, out _);
            _machineIdByHostId.TryRemove(session.HostDeviceId, out _);
            _revokedMachines[session.MachineId] = session.LastError ?? "Team access was revoked.";
            IsAccessRevoked = true;
            LastError = session.LastError ?? "Team access was revoked.";
            _remoteClient?.MarkTeamAccessRevoked(session.HostDeviceId, session.LastError);
        }
        else if (session.State == TeamSessionState.Disconnected)
        {
            _sessionsByMachineId.TryRemove(session.MachineId, out _);
            _machineIdByHostId.TryRemove(session.HostDeviceId, out _);
        }

        if (!_disposed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private async Task<T> CallWithRefreshAsync<T>(
        Func<TeamAuthEndpoint, CancellationToken, Task<T>> action,
        TeamAuthEndpoint currentAuth,
        CancellationToken cancellationToken)
    {
        try
        {
            return await action(currentAuth, cancellationToken).ConfigureAwait(false);
        }
        catch (TeamApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            var fresh = await _authSupplier(true, cancellationToken).ConfigureAwait(false)
                ?? throw new TeamAccessRevokedException(ex.ErrorCode ?? "unauthorized", ex.Message, ex.StatusCode, ex);
            return await action(fresh, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<TeamGatewayUpstream?> ResolveGatewayUpstreamAsync(string teamId, bool forceRefresh, CancellationToken cancellationToken)
    {
        var auth = await _authSupplier(forceRefresh, cancellationToken).ConfigureAwait(false);
        if (auth is null || string.IsNullOrWhiteSpace(auth.BearerToken))
        {
            return null;
        }

        var baseStr = auth.ServerBaseUrl.AbsoluteUri.TrimEnd('/');
        var gatewayUri = new Uri($"{baseStr}/v1/teams/{Uri.EscapeDataString(teamId.Trim())}/ai");
        return new TeamGatewayUpstream(gatewayUri, auth.BearerToken);
    }

    private async Task<TeamAuthEndpoint?> SupplyRelayAuthAsync(bool forceRefresh, CancellationToken cancellationToken)
    {
        if (_relay is null) return null;
        var ep = await _relay.GetAsync(fresh: forceRefresh, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (ep is null || string.IsNullOrWhiteSpace(ep.Token))
        {
            return null;
        }
        return new TeamAuthEndpoint(ep.Url, ep.Token);
    }

    private async Task<IMessageTransport> DialTeamMachineAsync(string hostDeviceId, CancellationToken cancellationToken)
    {
        if (_customDialer is not null)
        {
            return await _customDialer(hostDeviceId, cancellationToken).ConfigureAwait(false);
        }

        if (_relay is null)
        {
            throw new IOException("No relay is configured to connect to team cloud machines.");
        }

        var relay = await _relay.GetAsync(fresh: false, cancellationToken: cancellationToken).ConfigureAwait(false)
            ?? throw new IOException("Sign in to your Octopus account to connect to a team cloud machine.");

        try
        {
            return await RelayDialer.ConnectAsync(relay, hostDeviceId, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (RelayException ex) when (ex.Failure == RelayFailure.Unauthorized)
        {
            relay = await _relay.GetAsync(fresh: true, cancellationToken: cancellationToken).ConfigureAwait(false)
                ?? throw new IOException("Your Octopus sign-in session expired.", ex);
            return await RelayDialer.ConnectAsync(relay, hostDeviceId, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    private void PersistSelectedTeamId(string? teamId)
    {
        if (_settings is null) return;
        if (string.Equals(_settings.Current.Remote.SelectedTeamId, teamId, StringComparison.Ordinal)) return;
        _settings.Update(s => s.Remote.SelectedTeamId = teamId);
    }

    private void OnRelayChanged()
    {
        if (_disposed) return;
        _bridge.InvalidateAll(disposeProxies: !IsSignedIn);
        _ = Task.Run(() => RefreshAsync(CancellationToken.None));
    }

    private bool TryEnterOperation(out CancellationToken disposeToken)
    {
        lock (_disposeLock)
        {
            if (_disposed)
            {
                disposeToken = default;
                return false;
            }
            _activeOps++;
            disposeToken = _disposeCts.Token;
            return true;
        }
    }

    private void ExitOperation()
    {
        var disposeNow = false;
        lock (_disposeLock)
        {
            _activeOps--;
            if (_disposed && !_resourcesDisposed && _activeOps == 0)
            {
                _resourcesDisposed = true;
                disposeNow = true;
            }
        }

        if (disposeNow)
        {
            _disposeCts.Dispose();
            _syncGate.Dispose();
        }
    }

    public static bool IsAnyTeamProvider(ModelProviderRecord record) =>
        string.Equals(record.Source, TeamProviderIds.SourceTag, StringComparison.OrdinalIgnoreCase)
        || TeamProviderIds.IsTeamProvider(record.Id);

    private static bool IsTeamProviderFor(ModelProviderRecord record, string teamId)
    {
        if (TeamProviderIds.TryParse(record.Id, out var parsedTeamId, out _))
        {
            return string.Equals(parsedTeamId, teamId, StringComparison.Ordinal);
        }
        return string.Equals(record.Source, TeamProviderIds.SourceTag, StringComparison.OrdinalIgnoreCase)
            && string.Equals(record.ExternalId, teamId, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        var disposeNow = false;
        lock (_disposeLock)
        {
            if (_disposed) return;
            _disposed = true;
            if (!_resourcesDisposed && _activeOps == 0)
            {
                _resourcesDisposed = true;
                disposeNow = true;
            }
        }

        _relay?.Changed -= OnRelayChanged;
        try { _disposeCts.Cancel(); } catch { }

        foreach (var (_, session) in _sessionsByMachineId.ToArray())
        {
            session.StateChanged -= OnTeamSessionStateChanged;
            _ = session.DisposeAsync().AsTask();
        }
        _sessionsByMachineId.Clear();
        _machineIdByHostId.Clear();

        _bridge.Dispose();
        if (_ownsConnectClient)
        {
            _connectClient.Dispose();
        }
        if (disposeNow)
        {
            _disposeCts.Dispose();
            _syncGate.Dispose();
        }
    }
}
