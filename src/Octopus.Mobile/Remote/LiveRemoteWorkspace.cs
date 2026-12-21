using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using Octopus.Core.Terminals;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Client;
using Octopus.Remote.Protocol;
using Octopus.Remote.Relay;
using Octopus.Remote.Security;
using Octopus.Terminal;

namespace Octopus.Mobile.Remote;

/// <summary>
/// Production <see cref="IRemoteWorkspace"/> backed by <see cref="Octopus.Remote.Client"/>:
/// E2E encrypted <see cref="RemoteHostConnections"/>, <see cref="RelaySession"/>, real-time
/// <see cref="RelayPresenceStream"/>, live project/session/agent/bot/approval sync, ACP GUI
/// conversations, terminal mirroring, and remote file/git operations.
/// </summary>
public sealed partial class LiveRemoteWorkspace : IRemoteWorkspace, IDisposable
{
    private static readonly TimeSpan ReachLimit = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(15);

    private readonly RelaySession _session;
    private readonly RemoteHostConnections _connections;
    private readonly MobileRemoteSettings _settings;
    private readonly RelayPresenceStream _presenceStream;
    private readonly Action<Action>? _dispatchToUi;
    private readonly Lock _stateGate = new();
    private readonly Dictionary<string, HostState> _states = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _dirtyHostsWhileBackgrounded = new(StringComparer.Ordinal);
    private readonly Lock _refreshGate = new();
    private Task? _refreshTask;
    private int _refreshAgain;
    private long _lastNetworkNudgeTick;
    private volatile bool _isBackgrounded;
    private long _backgroundedAtTick;
    private volatile string? _activePairingCode;
    private bool _disposed;

    private sealed class HostState(RemoteHost host)
    {
        public RemoteHost Host { get; } = host;
        public bool AccountOnline;
        public Dictionary<string, AgentMessage> Agents { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, RemoteTerminalView> Views { get; } = new(StringComparer.Ordinal);
        public RemoteHostClient? LoadedClient;
        public int Loads;
        public Task? InFlightLoad;
        public int ReloadPending;
        public RemoteHostClient? PendingReloadClient;
    }

    public LiveRemoteWorkspace(
        RelaySession session,
        RemoteHostConnections connections,
        MobileRemoteSettings settings,
        Action<Action>? dispatchToUi = null)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _connections = connections ?? throw new ArgumentNullException(nameof(connections));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _dispatchToUi = dispatchToUi;

        _presenceStream = new RelayPresenceStream(session);
        _presenceStream.SnapshotReceived += OnPresenceSnapshot;
        _presenceStream.PresenceChanged += OnPresenceChanged;

        _connections.StateChanged += OnConnectionStateChanged;
        _connections.WorkspaceChanged += OnWorkspaceChanged;
        _connections.ItemChanged += OnItemChanged;
        _connections.AgentsChanged += OnAgentsChanged;
        _session.Changed += OnAccountChanged;
        _settings.LocalOnlyChanged += OnModeChanged;
    }

    public ObservableCollection<RemoteHost> Hosts { get; } = [];
    public ObservableCollection<AccountDevice> OtherDevices { get; } = [];
    public ObservableCollection<PendingApproval> PendingApprovals { get; } = [];
    public bool MirrorsTerminals => true;

    public bool SupportsLanRoaming { get; set; }

    public bool HasPairedHosts => _connections.Hosts.Peers.Count > 0;

    /// <summary>Most recent 6-digit verification code emitted during an active E2E pairing handshake.</summary>
    public string? ActivePairingCode => _activePairingCode;

    public event Action? Changed;

    /// <summary>Raised when an E2E pairing handshake emits its 6-digit verification code: (targetOrHostId, code).</summary>
    public event Action<string, string>? PairingCodeReceived;

    /// <summary>Raised when a host's transport connection state changes: (hostId, state).</summary>
    public event Action<string, RemoteHostState>? ConnectionStateChanged;

    public Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) return Task.CompletedTask;

        Task running;
        lock (_refreshGate)
        {
            if (_refreshTask is { IsCompleted: false } current)
            {
                Volatile.Write(ref _refreshAgain, 1);
                running = current;
            }
            else
            {
                Volatile.Write(ref _refreshAgain, 0);
                running = _refreshTask = RunRefreshLoopAsync();
            }
        }

        return running.WaitAsync(cancellationToken);
    }

    public void OnAppBackgrounded()
    {
        _isBackgrounded = true;
        Volatile.Write(ref _backgroundedAtTick, Environment.TickCount64);
        _connections.PauseRetries();
        _presenceStream.Pause();
    }

    public void OnAppForegrounded()
    {
        _isBackgrounded = false;
        if (_disposed) return;

        _connections.ResumeRetries();
        _presenceStream.Resume();
        _ = Task.Run(async () =>
        {
            try
            {
                await RecoverAfterConnectivityEventAsync().ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or RemoteException)
            {
            }
        });
    }

    public void OnNetworkChanged()
    {
        if (_disposed || _isBackgrounded) return;

        var now = Environment.TickCount64;
        var prev = Volatile.Read(ref _lastNetworkNudgeTick);
        if (now - prev < 500 || Interlocked.CompareExchange(ref _lastNetworkNudgeTick, now, prev) != prev)
        {
            return;
        }

        _presenceStream.Nudge();
        _ = Task.Run(async () =>
        {
            try
            {
                await RecoverAfterConnectivityEventAsync().ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or RemoteException)
            {
            }
        });
    }

    /// <summary>
    /// Forces an immediate reconnect to <paramref name="hostId"/> (cancelling any stalled dial or probing
    /// a dead client), then reloads projects, sessions, bots, and reattaches open conversations.
    /// </summary>
    public async Task ReconnectHostAsync(string hostId, CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(hostId)) return;

        var client = await _connections.ReconnectAsync(hostId).WaitAsync(cancellationToken).ConfigureAwait(false);
        await SyncConnectedHostAsync(hostId, client, cancellationToken).ConfigureAwait(false);
        await ReattachHostConversationsAsync(hostId, client, cancellationToken).ConfigureAwait(false);
    }

    public async Task<AccessOutcome> AccessWithPasswordAsync(RemoteHost host, string password, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (AccessPassword.Normalize(password) is not { } normalized)
        {
            return AccessOutcome.NotAPassword;
        }

        try
        {
            await _connections.AccessWithPasswordAsync(host.Id, normalized, cancellationToken).ConfigureAwait(false);
        }
        catch (HandshakeException e) when (e.Failure == HandshakeFailure.Rejected)
        {
            return e.Status switch
            {
                HandshakeStatus.WrongPassword => AccessOutcome.WrongPassword,
                HandshakeStatus.PasswordLocked => AccessOutcome.Failed,
                HandshakeStatus.PairingClosed => AccessOutcome.Failed,
                _ => AccessOutcome.HostOffline,
            };
        }
        catch (HandshakeException)
        {
            return AccessOutcome.Failed;
        }
        catch (ArgumentException)
        {
            return AccessOutcome.NotAPassword;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return AccessOutcome.Failed;
        }
        catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException
                                      or WebSocketException or SocketException)
        {
            return AccessOutcome.HostOffline;
        }

        await UiAsync(() =>
        {
            host.IsPaired = true;
            host.AcceptsPassword = false;
            if (_states.TryGetValue(host.Id, out var state))
            {
                SyncHostStateLocked(state);
            }
        }).ConfigureAwait(false);
        RaiseChanged();
        await RefreshAsync(cancellationToken).ConfigureAwait(false);
        return AccessOutcome.Succeeded;
    }

    public PairingAttempt BeginPairing(RemoteHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        var relayTarget = RemoteHostConnections.RelayAddress(host.Id).ToString();
        var pairingUri = $"octopus://pair?host={Uri.EscapeDataString(host.Id)}";
        var cts = new CancellationTokenSource();
        var codeTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? lastError = null;
        var completion = PairInternalAsync(
            relayTarget,
            expectedHostId: host.Id,
            hostToUpdate: host,
            onVerificationCode: code => codeTcs.TrySetResult(code),
            onError: err => Volatile.Write(ref lastError, err),
            cts);
        return new PairingAttempt(
            host.Name,
            _activePairingCode ?? "------",
            pairingUri,
            completion,
            CancelAction: () => CancelPairingCts(cts),
            TargetKey: relayTarget,
            HostId: host.Id,
            CodeTask: codeTcs.Task,
            ErrorProvider: () => Volatile.Read(ref lastError));
    }

    public PairingAttempt BeginPairingByTarget(string target)
    {
        var trimmed = (target ?? string.Empty).Trim();
        var link = PairingLink.TryParse(trimmed);
        var pairingUri = link is not null
            ? trimmed
            : $"octopus://pair?addr={Uri.EscapeDataString(trimmed)}";
        var displayName = link is not null
            ? (link.Addresses.FirstOrDefault() ?? trimmed)
            : trimmed;
        var initialCode = link is not null ? "QR" : (_activePairingCode ?? "------");
        var cts = new CancellationTokenSource();
        var codeTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? lastError = null;
        var completion = PairInternalAsync(
            trimmed,
            expectedHostId: null,
            hostToUpdate: null,
            onVerificationCode: code => codeTcs.TrySetResult(code),
            onError: err => Volatile.Write(ref lastError, err),
            cts);
        return new PairingAttempt(
            displayName,
            initialCode,
            pairingUri,
            completion,
            CancelAction: () => CancelPairingCts(cts),
            TargetKey: trimmed,
            HostId: link?.DeviceId,
            CodeTask: codeTcs.Task,
            ErrorProvider: () => Volatile.Read(ref lastError));
    }

    private static void CancelPairingCts(CancellationTokenSource cts)
    {
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>
    /// Pairs directly with a host address or <c>octopus://pair?...</c> QR link, invoking
    /// <paramref name="onVerificationCode"/> when the E2E handshake emits the 6-digit SAS code.
    /// </summary>
    public async Task<PairedPeer> PairWithCodeAsync(
        string target,
        Action<string>? onVerificationCode = null,
        CancellationToken cancellationToken = default)
    {
        var trimmed = (target ?? string.Empty).Trim();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(ReachLimit);

        var peer = await _connections.PairAsync(
            trimmed,
            shown =>
            {
                limit.CancelAfter(Timeout.InfiniteTimeSpan);
                _activePairingCode = shown;
                onVerificationCode?.Invoke(shown);
                PairingCodeReceived?.Invoke(trimmed, shown);
                RaiseChanged();
            },
            limit.Token).ConfigureAwait(false);

        await RefreshAsync(cancellationToken).ConfigureAwait(false);
        if (_connections.ClientOf(peer.Id) is { } client)
        {
            await SyncConnectedHostAsync(peer.Id, client, cancellationToken).ConfigureAwait(false);
        }

        return peer;
    }

    public async Task<RemoteSession> CreateSessionAsync(RemoteProject project, NewSessionRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(request);

        var hostId = project.Host.Id;
        var agent = await UiAsync(() =>
            request.AgentId is not null && _states.TryGetValue(hostId, out var state)
                ? state.Agents.GetValueOrDefault(request.AgentId)
                : null).ConfigureAwait(false);

        try
        {
            var client = await EnsureClientAsync(hostId, cancellationToken).ConfigureAwait(false);
            var isAgent = request.Kind == SessionKind.Agent;
            var modelId = ResolveModelId(agent, request.Model);
            var effortId = ResolveEffortId(agent, request.Effort);

            var created = await client.CreateItemAsync(new CreateItemMessage
            {
                ProjectId = project.Id,
                Kind = isAgent ? ItemKinds.Agent : ItemKinds.Terminal,
                AgentId = isAgent ? (agent?.Id ?? request.AgentId) : null,
                Model = isAgent ? modelId : null,
                Effort = isAgent ? effortId : null,
                Prompt = isAgent ? request.Prompt : null,
                Surface = isAgent
                    ? (request.UseGui ? ItemSurfaces.Gui : ItemSurfaces.Terminal)
                    : ItemSurfaces.Terminal,
            }, cancellationToken).ConfigureAwait(false);

            var session = await UiAsync(() =>
            {
                if (project.Sessions.FirstOrDefault(s => string.Equals(s.Id, created.Id, StringComparison.Ordinal)) is { } existing)
                {
                    UpdateSessionLocked(existing, created);
                    return existing;
                }

                var mapped = CreateSessionModel(project, created);
                project.Sessions.Insert(0, mapped);
                return mapped;
            }).ConfigureAwait(false);

            if (session.IsGuiConversation && client.SupportsAcpGui)
            {
                await AttachConversationCoreAsync(session, client, reconnect: false, cancellationToken).ConfigureAwait(false);
            }

            RaiseChanged();
            return session;
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }
    }

    public Task RenameSessionAsync(RemoteSession session, string? title, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        return WithClientAsync(session.Project.Host, async client =>
        {
            var trimmed = string.IsNullOrWhiteSpace(title) ? null : title.Trim();
            await client.RenameItemAsync(session.Id, trimmed, cancellationToken).ConfigureAwait(false);
            if (trimmed is not null)
            {
                await UiAsync(() => session.Title = trimmed).ConfigureAwait(false);
                RaiseChanged();
            }
        }, cancellationToken);
    }

    public Task RestartSessionAsync(RemoteSession session, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        return WithClientAsync(session.Project.Host, async client =>
        {
            await client.RestartItemAsync(session.Id, cancellationToken).ConfigureAwait(false);
            await UiAsync(() =>
            {
                session.Activity = SessionActivity.Idle;
                session.LastActivityAt = DateTimeOffset.UtcNow;
            }).ConfigureAwait(false);
            RaiseChanged();
        }, cancellationToken);
    }

    public Task CloseSessionAsync(RemoteSession session, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        return WithClientAsync(session.Project.Host, async client =>
        {
            await client.RemoveItemAsync(session.Id, cancellationToken).ConfigureAwait(false);
            await UiAsync(() =>
            {
                session.Project.Sessions.Remove(session);
                RemoveConversationStateLocked(session.Id);
            }).ConfigureAwait(false);
            RaiseChanged();
        }, cancellationToken);
    }

    public ITerminalConnectionFactory OpenTerminal(RemoteSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        var host = session.Project.Host;
        var client = _connections.ClientOf(host.Id);
        if (client is null)
        {
            return new DisconnectedTerminalFactory("The connection to the host is offline.");
        }

        var view = client.ViewTerminal(session.Id, supportsClipboardWrite: true);
        lock (_stateGate)
        {
            if (_states.TryGetValue(host.Id, out var state))
            {
                state.Views[session.Id] = view;
            }
        }

        return view.Factory;
    }

    public void CloseTerminal(RemoteSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        lock (_stateGate)
        {
            if (_states.TryGetValue(session.Project.Host.Id, out var state))
            {
                state.Views.Remove(session.Id);
            }
        }
    }

    public Task ClaimSizeAsync(RemoteSession session, int columns, int rows)
    {
        ArgumentNullException.ThrowIfNull(session);
        return ViewOf(session)?.ClaimSizeAsync(columns, rows) ?? Task.CompletedTask;
    }

    public Task ReleaseSizeAsync(RemoteSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return ViewOf(session)?.ReleaseSizeAsync() ?? Task.CompletedTask;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _presenceStream.SnapshotReceived -= OnPresenceSnapshot;
        _presenceStream.PresenceChanged -= OnPresenceChanged;
        _ = _presenceStream.DisposeAsync().AsTask();

        _connections.StateChanged -= OnConnectionStateChanged;
        _connections.WorkspaceChanged -= OnWorkspaceChanged;
        _connections.ItemChanged -= OnItemChanged;
        _connections.AgentsChanged -= OnAgentsChanged;
        _session.Changed -= OnAccountChanged;
        _settings.LocalOnlyChanged -= OnModeChanged;

        DisposeConversations();
    }

    // ---- Refresh & host synchronization ----

    private async Task RunRefreshLoopAsync()
    {
        do
        {
            Volatile.Write(ref _refreshAgain, 0);
            await RefreshOnceAsync().ConfigureAwait(false);
        }
        while (!_disposed && Volatile.Read(ref _refreshAgain) == 1);
    }

    private async Task RefreshOnceAsync()
    {
        if (_disposed) return;

        var paired = _connections.Hosts.Peers.ToList();
        IReadOnlyList<RelayDevice>? devices = null;

        if (_session.Account is not null)
        {
            _presenceStream.Start();
            try
            {
                var relay = await _session.GetAsync(fresh: false).ConfigureAwait(false);
                if (relay is not null)
                {
                    devices = await RelayAccountClient.ListDevicesAsync(relay).ConfigureAwait(false);
                    await TryRefreshCloudAsync(relay, CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch (Exception e) when (e is RelayException or IOException or OperationCanceledException or ObjectDisposedException)
            {
            }
        }

        await UiAsync(() => MergeHostsLocked(paired, devices)).ConfigureAwait(false);
        RaiseChanged();

        var targets = new List<string>();
        lock (_stateGate)
        {
            foreach (var (id, state) in _states)
            {
                if (state.Host.IsPaired)
                {
                    targets.Add(id);
                }
            }
        }

        var syncTasks = new List<Task>(targets.Count);
        foreach (var hostId in targets)
        {
            if (_connections.ClientOf(hostId) is { } client)
            {
                syncTasks.Add(SyncConnectedHostAsync(hostId, client, CancellationToken.None));
            }
            else if (!_isBackgrounded)
            {
                _ = ConnectQuietlyAsync(hostId);
            }
        }

        if (syncTasks.Count > 0)
        {
            await Task.WhenAll(syncTasks).ConfigureAwait(false);
        }
    }

    private void MergeHostsLocked(IReadOnlyList<PairedPeer> paired, IReadOnlyList<RelayDevice>? devices)
    {
        var wanted = new Dictionary<string, (string Name, bool Paired, bool Online, DateTimeOffset? LastSeen, bool AcceptsPassword, string? Platform, bool IsCloud, string? CloudState)>(StringComparer.Ordinal);
        var order = new List<string>();
        var others = new List<AccountDevice>();

        foreach (var peer in paired)
        {
            wanted[peer.Id] = (peer.Name, true, false, peer.LastSeenAt, false, null, false, null);
            order.Add(peer.Id);
        }

        foreach (var device in devices ?? [])
        {
            if (device.Current || device.Kind is not ("desktop" or "cloud"))
            {
                others.Add(new AccountDevice(device.Id, device.Name, device.Current, device.Online, device.LastSeenAt, device.Platform));
                continue;
            }

            var isCloud = string.Equals(device.Kind, "cloud", StringComparison.Ordinal);
            var cloudState = device.Cloud?.State;
            if (wanted.TryGetValue(device.Id, out var existing))
            {
                wanted[device.Id] = existing with
                {
                    Online = device.Online,
                    LastSeen = Later(existing.LastSeen, device.LastSeenAt),
                    Platform = device.Platform ?? existing.Platform,
                    IsCloud = existing.IsCloud || isCloud,
                    CloudState = cloudState ?? existing.CloudState,
                };
            }
            else
            {
                wanted[device.Id] = (device.Name, false, device.Online, device.LastSeenAt, device.PasswordAccess, device.Platform, isCloud, cloudState);
                order.Add(device.Id);
            }
        }

        if (devices is not null)
        {
            foreach (var gone in _states.Keys.Where(id => !wanted.ContainsKey(id)).ToList())
            {
                Hosts.Remove(_states[gone].Host);
                _states.Remove(gone);
                RemoveHostApprovalsLocked(gone);
            }

            ReplaceCollection(OtherDevices, [.. others.OrderByDescending(static d => d.IsCurrent)]);
        }

        foreach (var id in order)
        {
            var entry = wanted[id];
            if (!_states.TryGetValue(id, out var state))
            {
                state = new HostState(new RemoteHost(id, entry.Name, HostLink.Offline, entry.Paired));
                _states[id] = state;
                Hosts.Add(state.Host);
            }

            state.Host.Name = entry.Name;
            state.Host.IsPaired = entry.Paired;
            state.Host.LastSeen = entry.LastSeen;
            state.Host.Platform = entry.Platform ?? state.Host.Platform;
            state.Host.IsCloud = entry.IsCloud;
            state.Host.CloudState = entry.CloudState;
            if (devices is not null)
            {
                state.AccountOnline = entry.Online;
                state.Host.AcceptsPassword = !entry.Paired && entry.Online && entry.AcceptsPassword;
            }

            SyncHostStateLocked(state);
        }
    }

    private void SyncHostStateLocked(HostState state)
    {
        var hostId = state.Host.Id;
        var connState = _connections.StateOf(hostId);
        var client = _connections.ClientOf(hostId);

        state.Host.IsConnecting = connState == RemoteHostState.Connecting;
        if (client is not null)
        {
            state.Host.Link = _connections.IsThroughRelay(hostId) ? HostLink.Relay : HostLink.Lan;
            if (!string.IsNullOrWhiteSpace(client.Info.Os))
            {
                state.Host.Platform = FormatPlatform(client.Info.Os);
            }

            if (!string.IsNullOrWhiteSpace(client.Info.Name))
            {
                state.Host.Name = client.Info.Name;
            }

            EnsureAcpListenerLocked(hostId, client);
        }
        else if (state.AccountOnline)
        {
            state.Host.Link = HostLink.Relay;
        }
        else
        {
            state.Host.Link = HostLink.Offline;
        }
    }

    private Task SyncConnectedHostAsync(string hostId, RemoteHostClient client, CancellationToken cancellationToken)
    {
        if (_disposed) return Task.CompletedTask;

        Task running;
        lock (_stateGate)
        {
            if (!_states.TryGetValue(hostId, out var state))
            {
                var name = _connections.HostName(hostId);
                state = new HostState(new RemoteHost(hostId, name, HostLink.Lan, isPaired: true));
                _states[hostId] = state;
                Hosts.Add(state.Host);
            }

            SyncHostStateLocked(state);
            if (state.InFlightLoad is { IsCompleted: false } existing)
            {
                state.PendingReloadClient = client;
                Volatile.Write(ref state.ReloadPending, 1);
                running = existing;
            }
            else
            {
                Volatile.Write(ref state.ReloadPending, 0);
                state.PendingReloadClient = null;
                running = state.InFlightLoad = RunHostLoadLoopAsync(hostId, state, client);
            }
        }

        return running.WaitAsync(cancellationToken);
    }

    private async Task RunHostLoadLoopAsync(string hostId, HostState state, RemoteHostClient initialClient)
    {
        try
        {
            var currentClient = initialClient;
            while (!_disposed)
            {
                Volatile.Write(ref state.ReloadPending, 0);
                await LoadHostSnapshotOnceAsync(hostId, state, currentClient, CancellationToken.None).ConfigureAwait(false);
                lock (_stateGate)
                {
                    if (Volatile.Read(ref state.ReloadPending) == 0)
                    {
                        state.InFlightLoad = null;
                        break;
                    }
                    currentClient = state.PendingReloadClient ?? currentClient;
                    state.PendingReloadClient = null;
                }
            }
        }
        finally
        {
            lock (_stateGate)
            {
                if (state.InFlightLoad is { IsCompleted: true } || _disposed)
                {
                    state.InFlightLoad = null;
                }
            }
        }
    }

    private async Task LoadHostSnapshotOnceAsync(string hostId, HostState state, RemoteHostClient client, CancellationToken cancellationToken)
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(CallTimeout);
            var token = limit.Token;

            var projectsTask = client.ListProjectsWithGroupsAsync(token);
            var agentsTask = LoadAgentsSafeAsync(client, token);
            await Task.WhenAll(projectsTask, agentsTask).ConfigureAwait(false);

            var projectList = await projectsTask.ConfigureAwait(false);
            var agents = await agentsTask.ConfigureAwait(false);
            var projects = projectList.Projects ?? [];

            var itemsByProject = new Dictionary<string, IReadOnlyList<ItemMessage>>(StringComparer.Ordinal);
            foreach (var project in projects)
            {
                try
                {
                    itemsByProject[project.Id] = await client.ListItemsAsync(project.Id, token).ConfigureAwait(false);
                }
                catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException)
                {
                    itemsByProject[project.Id] = [];
                }
            }

            await UiAsync(() =>
            {
                if (_disposed) return;

                state.LoadedClient = client;
                state.Loads++;
                state.Agents = agents.ToDictionary(static a => a.Id, StringComparer.Ordinal);
                state.Host.Agents = [.. agents.Select(MapAgentOption)];
                ApplyProjectsAndSessionsLocked(state.Host, projects, itemsByProject);
                SyncHostStateLocked(state);
            }).ConfigureAwait(false);

            if (client.SupportsBots)
            {
                await RefreshBotsForClientAsync(state.Host, client, token).ConfigureAwait(false);
            }

            if (client.SupportsAcpInbox)
            {
                await RefreshPendingApprovalsForClientAsync(state.Host, client, token).ConfigureAwait(false);
            }

            RaiseChanged();
        }
        catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    private static async Task<IReadOnlyList<AgentMessage>> LoadAgentsSafeAsync(RemoteHostClient client, CancellationToken cancellationToken)
    {
        try
        {
            return await client.ListAgentsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException)
        {
            return [];
        }
    }

    private static void ApplyProjectsAndSessionsLocked(
        RemoteHost host,
        IReadOnlyList<ProjectMessage> projectMessages,
        Dictionary<string, IReadOnlyList<ItemMessage>> itemsByProject)
    {
        var existingProjects = host.Projects.ToDictionary(static p => p.Id, StringComparer.Ordinal);
        var seenProjects = new HashSet<string>(StringComparer.Ordinal);

        foreach (var msg in projectMessages)
        {
            seenProjects.Add(msg.Id);
            if (!existingProjects.TryGetValue(msg.Id, out var project))
            {
                project = new RemoteProject(host, msg.Id, msg.Name, msg.Path, msg.Color ?? "#5B5BD6")
                {
                    GroupId = msg.GroupId,
                };
                host.Projects.Add(project);
            }
            else
            {
                project.Name = msg.Name;
                project.Path = msg.Path;
                if (!string.IsNullOrWhiteSpace(msg.Color))
                {
                    project.Color = msg.Color;
                }
                project.GroupId = msg.GroupId;
            }

            var workspaces = (msg.Workspaces ?? [])
                .Select(static w => new RemoteBranchWorkspace(w.Id, w.Name, w.Branch, w.Path, IsDirty: false, ChangedFiles: 0))
                .ToList();
            ReplaceCollection(project.Workspaces, workspaces);

            var items = itemsByProject.GetValueOrDefault(msg.Id) ?? [];
            ApplySessionsLocked(project, items);
        }

        for (var i = host.Projects.Count - 1; i >= 0; i--)
        {
            if (!seenProjects.Contains(host.Projects[i].Id))
            {
                host.Projects.RemoveAt(i);
            }
        }
    }

    private static void ApplySessionsLocked(RemoteProject project, IReadOnlyList<ItemMessage> items)
    {
        var existingById = project.Sessions.ToDictionary(static s => s.Id, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var item in items)
        {
            seen.Add(item.Id);
            if (existingById.TryGetValue(item.Id, out var session))
            {
                UpdateSessionLocked(session, item);
            }
            else
            {
                project.Sessions.Add(CreateSessionModel(project, item));
            }
        }

        for (var i = project.Sessions.Count - 1; i >= 0; i--)
        {
            if (!seen.Contains(project.Sessions[i].Id))
            {
                project.Sessions.RemoveAt(i);
            }
        }
    }

    private static RemoteSession CreateSessionModel(RemoteProject project, ItemMessage item)
    {
        var kind = string.Equals(item.Kind, ItemKinds.Agent, StringComparison.OrdinalIgnoreCase)
            ? SessionKind.Agent
            : SessionKind.Terminal;
        var isGui = string.Equals(item.Surface, ItemSurfaces.Gui, StringComparison.OrdinalIgnoreCase);
        var subtitle = BuildSubtitle(item);
        var session = new RemoteSession(
            project,
            item.Id,
            string.IsNullOrWhiteSpace(item.Title) ? (item.AgentId ?? "Terminal") : item.Title,
            kind,
            item.AgentId,
            subtitle,
            MapActivity(item.Activity),
            isGuiConversation: isGui)
        {
            CreatedAt = item.CreatedAt ?? DateTimeOffset.UtcNow,
            LastActivityAt = item.LastActivityAt ?? item.CreatedAt ?? DateTimeOffset.UtcNow,
            LastOutcome = MapOutcome(item.LastOutcome),
            OriginDevice = item.OriginDevice,
            OriginSession = item.OriginSession,
        };
        return session;
    }

    private static void UpdateSessionLocked(RemoteSession session, ItemMessage item)
    {
        if (!string.IsNullOrWhiteSpace(item.Title))
        {
            session.Title = item.Title;
        }
        session.Subtitle = BuildSubtitle(item);
        session.Activity = MapActivity(item.Activity);
        session.LastOutcome = MapOutcome(item.LastOutcome);
        if (item.LastActivityAt is { } lastActivity)
        {
            session.LastActivityAt = lastActivity;
        }
        session.OriginDevice = item.OriginDevice;
        session.OriginSession = item.OriginSession;
    }

    private static string? BuildSubtitle(ItemMessage item)
    {
        if (!string.IsNullOrWhiteSpace(item.Model) && !string.IsNullOrWhiteSpace(item.Effort))
        {
            return $"{item.Model} · {item.Effort}";
        }
        if (!string.IsNullOrWhiteSpace(item.Model)) return item.Model;
        if (!string.IsNullOrWhiteSpace(item.WorkspaceBranch)) return item.WorkspaceBranch;
        return item.Kind == ItemKinds.Terminal ? "shell" : item.AgentId;
    }

    private static SessionActivity MapActivity(string? activity) => activity switch
    {
        ItemActivities.Working => SessionActivity.Working,
        ItemActivities.Waiting => SessionActivity.Waiting,
        ItemActivities.Error => SessionActivity.Error,
        _ => SessionActivity.Idle,
    };

    private static SessionOutcome MapOutcome(string? outcome) => outcome switch
    {
        ItemOutcomes.Completed => SessionOutcome.Completed,
        ItemOutcomes.Error => SessionOutcome.Error,
        _ => SessionOutcome.None,
    };

    private static AgentOption MapAgentOption(AgentMessage agent)
    {
        var initial = string.IsNullOrWhiteSpace(agent.Name)
            ? "?"
            : agent.Name[..1].ToUpperInvariant();
        var models = agent.Models.Select(static m => string.IsNullOrWhiteSpace(m.Label) ? m.Id : m.Label).ToList();
        var efforts = agent.Efforts.Select(static e => string.IsNullOrWhiteSpace(e.Label) ? e.Id : e.Label).ToList();
        return new AgentOption(
            agent.Id,
            agent.Name,
            initial,
            PickAgentColor(agent.Id),
            models,
            efforts,
            SupportsAcp: agent.SupportsAcp,
            DefaultGui: string.Equals(agent.DefaultSurface, ItemSurfaces.Gui, StringComparison.OrdinalIgnoreCase));
    }

    private static string PickAgentColor(string agentId) => agentId.ToLowerInvariant() switch
    {
        "claude" => "#D97757",
        "codex" => "#10A37F",
        "gemini" => "#4285F4",
        "copilot" => "#6E40C9",
        _ => "#5B5BD6",
    };

    private static string? ResolveModelId(AgentMessage? agent, string? requested)
    {
        if (string.IsNullOrWhiteSpace(requested)) return null;
        if (agent is null) return requested.Trim();
        var match = agent.Models.FirstOrDefault(m =>
            string.Equals(m.Id, requested, StringComparison.OrdinalIgnoreCase)
            || string.Equals(m.Label, requested, StringComparison.OrdinalIgnoreCase));
        return match?.Id ?? requested.Trim();
    }

    private static string? ResolveEffortId(AgentMessage? agent, string? requested)
    {
        if (string.IsNullOrWhiteSpace(requested)) return null;
        if (agent is null) return requested.Trim();
        var match = agent.Efforts.FirstOrDefault(e =>
            string.Equals(e.Id, requested, StringComparison.OrdinalIgnoreCase)
            || string.Equals(e.Label, requested, StringComparison.OrdinalIgnoreCase));
        return match?.Id ?? requested.Trim();
    }

    // ---- Connection & presence event handlers ----

    private void OnConnectionStateChanged(string hostId)
    {
        if (_disposed) return;

        var connState = _connections.StateOf(hostId);
        var client = _connections.ClientOf(hostId);

        Ui(() =>
        {
            if (_disposed) return;
            if (!_states.TryGetValue(hostId, out var state))
            {
                if (client is null) return;
                state = new HostState(new RemoteHost(hostId, _connections.HostName(hostId), HostLink.Lan, isPaired: true));
                _states[hostId] = state;
                Hosts.Add(state.Host);
            }

            SyncHostStateLocked(state);
        });

        ConnectionStateChanged?.Invoke(hostId, connState);
        RaiseChanged();

        if (client is not null)
        {
            _ = SyncConnectedHostAsync(hostId, client, CancellationToken.None);
            _ = ReattachHostConversationsAsync(hostId, client, CancellationToken.None);
        }
    }

    private void OnWorkspaceChanged(string hostId)
    {
        if (_disposed) return;
        if (_isBackgrounded)
        {
            _dirtyHostsWhileBackgrounded[hostId] = 1;
            return;
        }

        if (_connections.ClientOf(hostId) is { } client)
        {
            _ = SyncConnectedHostAsync(hostId, client, CancellationToken.None);
        }
    }

    private void OnItemChanged(string hostId, ItemMessage item)
    {
        if (_disposed) return;
        if (_isBackgrounded)
        {
            _dirtyHostsWhileBackgrounded[hostId] = 1;
            return;
        }

        var updated = false;
        Ui(() =>
        {
            if (!_states.TryGetValue(hostId, out var state)) return;
            var project = state.Host.Projects.FirstOrDefault(p => string.Equals(p.Id, item.ProjectId, StringComparison.Ordinal));
            if (project is null) return;

            var session = project.Sessions.FirstOrDefault(s => string.Equals(s.Id, item.Id, StringComparison.Ordinal));
            if (session is not null)
            {
                UpdateSessionLocked(session, item);
            }
            else
            {
                project.Sessions.Insert(0, CreateSessionModel(project, item));
            }
            updated = true;
        });

        if (updated)
        {
            RaiseChanged();
        }
    }

    private void OnAgentsChanged(string hostId)
    {
        if (_disposed) return;
        var agents = _connections.AgentsOf(hostId);
        if (agents.Count == 0) return;

        Ui(() =>
        {
            if (!_states.TryGetValue(hostId, out var state)) return;
            state.Agents = agents.ToDictionary(static a => a.Id, StringComparer.Ordinal);
            state.Host.Agents = [.. agents.Select(MapAgentOption)];
        });
        RaiseChanged();
    }

    private void OnPresenceSnapshot(IReadOnlyList<RelayPresenceHost> onlineHosts)
    {
        if (_disposed) return;
        var byId = onlineHosts.ToDictionary(static h => h.DeviceId, StringComparer.Ordinal);
        var hasUnknown = false;
        var toConnect = new List<string>();

        Ui(() =>
        {
            foreach (var (id, state) in _states)
            {
                if (byId.TryGetValue(id, out var present))
                {
                    state.AccountOnline = present.Online;
                    if (!state.Host.IsPaired) state.Host.AcceptsPassword = present.Online && present.PasswordAccess;
                    SyncHostStateLocked(state);
                    if (present.Online && state.Host.IsPaired && _connections.ClientOf(id) is null)
                    {
                        toConnect.Add(id);
                    }
                }
                else if (state.AccountOnline)
                {
                    state.AccountOnline = false;
                    if (!state.Host.IsPaired) state.Host.AcceptsPassword = false;
                    SyncHostStateLocked(state);
                }
            }

            foreach (var present in onlineHosts)
            {
                if (!_states.ContainsKey(present.DeviceId))
                {
                    hasUnknown = true;
                    break;
                }
            }
        });

        RaiseChanged();
        foreach (var id in toConnect)
        {
            _ = ConnectQuietlyAsync(id);
        }

        if (hasUnknown)
        {
            _ = RefreshAsync();
        }
    }

    private void OnPresenceChanged(RelayPresenceHost change)
    {
        if (_disposed) return;
        var unknown = false;
        var shouldConnect = false;

        Ui(() =>
        {
            if (!_states.TryGetValue(change.DeviceId, out var state))
            {
                unknown = true;
                return;
            }

            state.AccountOnline = change.Online;
            if (!state.Host.IsPaired) state.Host.AcceptsPassword = change.Online && change.PasswordAccess;
            if (change.Online) state.Host.LastSeen = DateTimeOffset.UtcNow;
            SyncHostStateLocked(state);
            shouldConnect = change.Online && state.Host.IsPaired && _connections.ClientOf(change.DeviceId) is null;
        });

        RaiseChanged();
        if (unknown)
        {
            _ = RefreshAsync();
        }
        else if (shouldConnect)
        {
            _ = ConnectQuietlyAsync(change.DeviceId);
        }
    }

    private void OnAccountChanged()
    {
        if (_disposed) return;
        _ = RefreshAsync();
    }

    private void OnModeChanged()
    {
        if (_disposed) return;
        _ = RefreshAsync();
    }

    private async Task RecoverAfterConnectivityEventAsync()
    {
        var backgroundedAt = Interlocked.Exchange(ref _backgroundedAtTick, 0);
        var longBackground = backgroundedAt > 0 && Environment.TickCount64 - backgroundedAt >= 15_000;

        await _connections.ProbeAndReconnectAsync(TimeSpan.FromSeconds(2.5), cancelStuckConnecting: true).ConfigureAwait(false);
        if (_disposed || _isBackgrounded) return;

        await RefreshAsync().ConfigureAwait(false);
        if (_disposed || _isBackgrounded) return;

        var dirty = new HashSet<string>(StringComparer.Ordinal);
        foreach (var hostId in _dirtyHostsWhileBackgrounded.Keys)
        {
            if (_dirtyHostsWhileBackgrounded.TryRemove(hostId, out _))
            {
                dirty.Add(hostId);
            }
        }

        List<(string HostId, RemoteHostClient Client)> reloadTargets = [];
        lock (_stateGate)
        {
            foreach (var hostId in _states.Keys)
            {
                if (!longBackground && !dirty.Contains(hostId)) continue;
                if (_connections.ClientOf(hostId) is { } client)
                {
                    reloadTargets.Add((hostId, client));
                }
            }
        }

        foreach (var (hostId, client) in reloadTargets)
        {
            await SyncConnectedHostAsync(hostId, client, CancellationToken.None).ConfigureAwait(false);
            await ReattachHostConversationsAsync(hostId, client, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task<bool> PairInternalAsync(
        string target,
        string? expectedHostId,
        RemoteHost? hostToUpdate,
        Action<string>? onVerificationCode,
        Action<string>? onError,
        CancellationTokenSource cts)
    {
        await Task.Yield();
        try
        {
            var peer = await PairWithCodeAsync(target, onVerificationCode, cts.Token).ConfigureAwait(false);
            if (expectedHostId is not null && !string.Equals(peer.Id, expectedHostId, StringComparison.Ordinal))
            {
                await _connections.RemoveHostAsync(peer.Id).ConfigureAwait(false);
                onError?.Invoke(MobileLangResources.Get(MobileLangResourceKind.PairingFailed));
                return false;
            }

            if (hostToUpdate is not null)
            {
                await UiAsync(() => hostToUpdate.IsPaired = true).ConfigureAwait(false);
                RaiseChanged();
            }

            return true;
        }
        catch (HandshakeException e)
        {
            var msg = e.Status == HandshakeStatus.PairingClosed
                ? MobileLangResources.Get(MobileLangResourceKind.PairingNotOpen)
                : MobileLangResources.Get(MobileLangResourceKind.PairingFailed);
            onError?.Invoke(msg);
            return false;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception e) when (e is IOException or WebSocketException or SocketException or OperationCanceledException)
        {
            onError?.Invoke(MobileLangResources.Get(MobileLangResourceKind.PairingUnreachable));
            return false;
        }
        catch (Exception e) when (e is FormatException or RemoteException or ObjectDisposedException)
        {
            onError?.Invoke(MobileLangResources.Get(MobileLangResourceKind.PairingFailed));
            return false;
        }
        finally
        {
            cts.Dispose();
        }
    }

    private async Task ConnectQuietlyAsync(string hostId)
    {
        try
        {
            await _connections.ConnectAsync(hostId).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or HandshakeException or RemoteException
                                      or OperationCanceledException or ObjectDisposedException
                                      or WebSocketException or SocketException)
        {
        }
    }

    private async Task<RemoteHostClient> EnsureClientAsync(string hostId, CancellationToken cancellationToken)
    {
        var existing = _connections.ClientOf(hostId);
        if (existing is not null) return existing;
        return await _connections.ConnectAsync(hostId).WaitAsync(CallTimeout, cancellationToken).ConfigureAwait(false);
    }

    private async Task WithClientAsync(RemoteHost host, Func<RemoteHostClient, Task> call, CancellationToken cancellationToken = default)
    {
        try
        {
            var client = await EnsureClientAsync(host.Id, cancellationToken).ConfigureAwait(false);
            await call(client).WaitAsync(CallTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException e)
        {
            throw new IOException("The host did not answer in time.", e);
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }
    }

    private RemoteTerminalView? ViewOf(RemoteSession session)
    {
        lock (_stateGate)
        {
            return _states.TryGetValue(session.Project.Host.Id, out var state)
                ? state.Views.GetValueOrDefault(session.Id)
                : null;
        }
    }

    private void Ui(Action action)
    {
        if (_dispatchToUi is { } dispatch)
        {
            dispatch(() =>
            {
                lock (_stateGate)
                {
                    action();
                }
            });
            return;
        }

        lock (_stateGate)
        {
            action();
        }
    }

    private Task UiAsync(Action action)
    {
        if (_dispatchToUi is { } dispatch)
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            dispatch(() =>
            {
                try
                {
                    lock (_stateGate)
                    {
                        action();
                    }
                    tcs.TrySetResult();
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });
            return tcs.Task;
        }

        lock (_stateGate)
        {
            action();
        }
        return Task.CompletedTask;
    }

    private Task<T> UiAsync<T>(Func<T> func)
    {
        if (_dispatchToUi is { } dispatch)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            dispatch(() =>
            {
                try
                {
                    T result;
                    lock (_stateGate)
                    {
                        result = func();
                    }
                    tcs.TrySetResult(result);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });
            return tcs.Task;
        }

        lock (_stateGate)
        {
            return Task.FromResult(func());
        }
    }

    private void RaiseChanged() => Changed?.Invoke();

    private static DateTimeOffset? Later(DateTimeOffset? a, DateTimeOffset? b) =>
        a is null ? b : b is null ? a : a > b ? a : b;

    private static string FormatPlatform(string os) => os.ToLowerInvariant() switch
    {
        "macos" or "darwin" or "osx" => "macOS",
        "windows" or "win" => "Windows",
        "linux" => "Linux",
        _ => os,
    };

    private static void ReplaceCollection<T>(ObservableCollection<T> target, IReadOnlyList<T> items)
    {
        target.Clear();
        for (var i = 0; i < items.Count; i++)
        {
            target.Add(items[i]);
        }
    }

    private sealed class DisconnectedTerminalFactory(string note) : ITerminalConnectionFactory
    {
        public ITerminalConnection Start(LaunchSpec spec, int columns, int rows) =>
            new DisconnectedTerminalConnection(note);
    }

    private sealed class DisconnectedTerminalConnection(string note) : ITerminalConnection
    {
        private readonly TaskCompletionSource<TerminalExit> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int ProcessId => 0;
        public Task<TerminalExit> Exited => _exit.Task;

        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadOutputAsync([EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            yield return Encoding.UTF8.GetBytes($"\u001b[33m{note}\u001b[0m\r\n");
            _exit.TrySetResult(new TerminalExit(null, null));
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> input, CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask ResizeAsync(int columns, int rows, int pixelWidth, int pixelHeight) => ValueTask.CompletedTask;
        public ValueTask SignalAsync(TerminalSignal signal) => ValueTask.CompletedTask;
        public ValueTask<string?> GetForegroundProcessNameAsync() => ValueTask.FromResult<string?>(null);

        public ValueTask DisposeAsync()
        {
            _exit.TrySetResult(new TerminalExit(null, null));
            return ValueTask.CompletedTask;
        }
    }
}
