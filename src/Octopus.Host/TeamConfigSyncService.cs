using System.Text.Json;
using Octopus.Core.Projects;
using Octopus.Remote.Relay;

namespace Octopus.Host;

/// <summary>
/// Synchronizes Layer 3 (Team Cloud Config) and Layer 6 (<see cref="TeamEnforcedPolicy"/>) from
/// <c>Octopus-Server</c> (<c>GET /v1/teams/{teamId}/config</c>) into <see cref="ITeamConfigService"/>
/// on startup, periodically, and immediately whenever a verified team ticket reports a new
/// <c>enforcedPolicyHash</c>.
/// </summary>
internal sealed class TeamConfigSyncService : IDisposable
{
    public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMinutes(5);

    private readonly string _teamId;
    private readonly ITeamConfigService _teamConfig;
    private readonly Func<CancellationToken, Task<RelayEndpoint?>> _getEndpoint;
    private readonly Uri? _serverBaseUrlOverride;
    private readonly TimeSpan _pollInterval;
    private readonly HttpClient? _httpClient;
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly object _stateLock = new();

    private string? _inFlightPolicyHash;
    private string? _lastSyncedPolicyHash;
    private long? _lastSyncedVersion;
    private int _activeOps;
    private bool _disposed;
    private bool _resourcesDisposed;

    public TeamConfigSyncService(
        string teamId,
        ITeamConfigService teamConfig,
        Func<CancellationToken, Task<RelayEndpoint?>> getEndpoint,
        Uri? serverBaseUrlOverride = null,
        TimeSpan? pollInterval = null,
        HttpClient? httpClient = null)
    {
        if (string.IsNullOrWhiteSpace(teamId))
        {
            throw new ArgumentException("Team ID is required.", nameof(teamId));
        }

        _teamId = teamId.Trim();
        _teamConfig = teamConfig ?? throw new ArgumentNullException(nameof(teamConfig));
        _getEndpoint = getEndpoint ?? throw new ArgumentNullException(nameof(getEndpoint));
        _serverBaseUrlOverride = serverBaseUrlOverride;
        _pollInterval = pollInterval is { } interval && interval > TimeSpan.Zero ? interval : DefaultPollInterval;
        _httpClient = httpClient;
    }

    public string TeamId => _teamId;

    public long? LastSyncedVersion
    {
        get { lock (_stateLock) return _lastSyncedVersion; }
    }

    public string? LastSyncedPolicyHash
    {
        get { lock (_stateLock) return _lastSyncedPolicyHash; }
    }

    /// <summary>
    /// Parses a wire <see cref="TeamConfigInfo"/> into a <see cref="TeamCloudConfigSnapshot"/>,
    /// tolerating empty or malformed JSON sections without crashing host startup.
    /// </summary>
    public static TeamCloudConfigSnapshot ParseSnapshot(TeamConfigInfo wire)
    {
        ArgumentNullException.ThrowIfNull(wire);

        TeamConfigDocument? cloudConfig = null;
        if (!string.IsNullOrWhiteSpace(wire.TeamConfigJson))
        {
            try
            {
                cloudConfig = JsonSerializer.Deserialize(wire.TeamConfigJson, TeamConfigJsonContext.Default.TeamConfigDocument);
            }
            catch (JsonException ex)
            {
                Console.Error.WriteLine($"[octopus-host] ignoring malformed teamConfigJson for team={wire.TeamId}: {ex.Message}");
            }
        }

        TeamEnforcedPolicy? enforcedPolicy = null;
        if (!string.IsNullOrWhiteSpace(wire.EnforcedPolicyJson))
        {
            try
            {
                enforcedPolicy = JsonSerializer.Deserialize(wire.EnforcedPolicyJson, TeamConfigJsonContext.Default.TeamEnforcedPolicy);
            }
            catch (JsonException ex)
            {
                Console.Error.WriteLine($"[octopus-host] ignoring malformed enforcedPolicyJson for team={wire.TeamId}: {ex.Message}");
            }
        }

        return new TeamCloudConfigSnapshot(
            TeamId: wire.TeamId,
            Version: wire.Version,
            CloudConfig: cloudConfig,
            EnforcedPolicy: enforcedPolicy,
            UpdatedAt: wire.UpdatedAt);
    }

    /// <summary>Fetches <c>GET /v1/teams/{teamId}/config</c> once and applies it to <see cref="ITeamConfigService"/>.</summary>
    public Task<bool> SyncOnceAsync(CancellationToken cancellationToken = default) =>
        SyncOnceCoreAsync(cancellationToken, observedPolicyHash: null);

    private async Task<bool> SyncOnceCoreAsync(CancellationToken cancellationToken, string? observedPolicyHash)
    {
        if (!TryEnterOperation(out var disposeToken)) return false;

        var gateAcquired = false;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, disposeToken);
            var ct = linked.Token;

            await _syncGate.WaitAsync(ct).ConfigureAwait(false);
            gateAcquired = true;
            if (Volatile.Read(ref _disposed)) return false;

            var endpoint = await _getEndpoint(ct).ConfigureAwait(false);
            if (endpoint is null)
            {
                return false;
            }

            var effectiveEndpoint = ResolveEffectiveEndpoint(endpoint);
            var wire = await RelayTeamClient.GetTeamConfigAsync(effectiveEndpoint, _teamId, ct, _httpClient).ConfigureAwait(false);
            var snapshot = ParseSnapshot(wire);
            _teamConfig.SetTeamCloudConfig(snapshot);

            lock (_stateLock)
            {
                _lastSyncedVersion = snapshot.Version;
                if (!string.IsNullOrWhiteSpace(wire.EnforcedPolicyHash))
                {
                    _lastSyncedPolicyHash = wire.EnforcedPolicyHash.Trim();
                }
                else if (!string.IsNullOrWhiteSpace(observedPolicyHash))
                {
                    _lastSyncedPolicyHash = observedPolicyHash.Trim();
                }
            }

            Console.WriteLine($"[octopus-host] synced team config team={_teamId} version={snapshot.Version} maxPermission={snapshot.EnforcedPolicy?.MaxPermissionMode ?? "unrestricted"}");
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || disposeToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _disposed))
        {
            return false;
        }
        catch (RelayException ex)
        {
            Console.Error.WriteLine($"[octopus-host] team config sync failed for team={_teamId}: {ex.Message}");
            return false;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[octopus-host] unexpected team config sync error for team={_teamId}: {ex.Message}");
            return false;
        }
        finally
        {
            if (gateAcquired)
            {
                try { _syncGate.Release(); } catch (ObjectDisposedException) { }
            }
            if (!string.IsNullOrWhiteSpace(observedPolicyHash))
            {
                lock (_stateLock)
                {
                    if (string.Equals(_inFlightPolicyHash, observedPolicyHash, StringComparison.Ordinal))
                    {
                        _inFlightPolicyHash = null;
                    }
                }
            }
            ExitOperation();
        }
    }

    /// <summary>
    /// Called when a verified team ticket reports <c>enforcedPolicyHash</c>. If the hash changed, triggers an
    /// asynchronous config refresh in the background.
    /// </summary>
    public bool NotifyPolicyHashObserved(string teamId, string? policyHash)
    {
        if (!TryClaimPolicyHash(teamId, policyHash, out var normalizedHash))
        {
            return false;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await SyncOnceCoreAsync(CancellationToken.None, normalizedHash).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        });
        return true;
    }

    /// <summary>Awaitable variant of <see cref="NotifyPolicyHashObserved"/> for deterministic testing.</summary>
    internal async Task<bool> HandlePolicyHashObservedAsync(string teamId, string? policyHash, CancellationToken cancellationToken = default)
    {
        if (!TryClaimPolicyHash(teamId, policyHash, out var normalizedHash))
        {
            return false;
        }

        return await SyncOnceCoreAsync(cancellationToken, normalizedHash).ConfigureAwait(false);
    }

    /// <summary>Runs the periodic background sync loop until cancelled.</summary>
    public async Task RunPeriodicLoopAsync(CancellationToken cancellationToken)
    {
        if (!TryEnterOperation(out var disposeToken)) return;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, disposeToken);
            var ct = linked.Token;
            using var timer = new PeriodicTimer(_pollInterval);

            try
            {
                while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                {
                    await SyncOnceAsync(ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
        }
        finally
        {
            ExitOperation();
        }
    }

    private bool TryClaimPolicyHash(string teamId, string? policyHash, out string normalizedHash)
    {
        normalizedHash = "";
        if (Volatile.Read(ref _disposed)) return false;
        if (!string.Equals(teamId?.Trim(), _teamId, StringComparison.Ordinal)) return false;
        if (string.IsNullOrWhiteSpace(policyHash)) return false;

        var trimmed = policyHash.Trim();
        lock (_stateLock)
        {
            if (_disposed
                || string.Equals(_lastSyncedPolicyHash, trimmed, StringComparison.Ordinal)
                || string.Equals(_inFlightPolicyHash, trimmed, StringComparison.Ordinal))
            {
                return false;
            }

            _inFlightPolicyHash = trimmed;
            normalizedHash = trimmed;
            return true;
        }
    }

    private bool TryEnterOperation(out CancellationToken disposeToken)
    {
        lock (_stateLock)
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
        lock (_stateLock)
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

    private RelayEndpoint ResolveEffectiveEndpoint(RelayEndpoint endpoint)
    {
        if (_serverBaseUrlOverride is null) return endpoint;
        return RelayEndpoint.TryCreate(_serverBaseUrlOverride.AbsoluteUri, endpoint.Token) ?? endpoint;
    }

    public void Dispose()
    {
        var disposeNow = false;
        lock (_stateLock)
        {
            if (_disposed) return;
            _disposed = true;
            if (!_resourcesDisposed && _activeOps == 0)
            {
                _resourcesDisposed = true;
                disposeNow = true;
            }
        }

        try { _disposeCts.Cancel(); } catch { }
        if (disposeNow)
        {
            _disposeCts.Dispose();
            _syncGate.Dispose();
        }
    }
}
