using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;
using Octopus.Terminal;

namespace Octopus.Remote.Client;

/// <summary>
/// A connection to a host: its projects, items and agents as calls, its changes as events, and its terminals as
/// connections a terminal control can show. Made with <see cref="ConnectAsync"/>; when the connection ends
/// (<see cref="Completion"/>) every call throws <see cref="IOException"/> and a new client has to be made.
/// </summary>
public sealed class RemoteHostClient : IAsyncDisposable
{
    private readonly RemoteConnection _connection;
    private readonly ConcurrentDictionary<uint, RemoteTerminalConnection> _terminals = new();
    private readonly ConcurrentDictionary<uint, ClientStreamReader> _streamReaders = new();
    private readonly ConcurrentDictionary<uint, ClientStreamWindow> _streamWindows = new();
    private readonly ConcurrentDictionary<uint, RemoteLspStream> _lspStreams = new();
    private FrozenSet<string> _sharedCapabilities = FrozenSet<string>.Empty;
    private int _nextChannel;

    private RemoteHostClient(RemoteConnection connection, HelloMessage own, bool wasPaired)
    {
        _connection = connection;
        OwnHello = own;
        WasPaired = wasPaired;
    }

    /// <summary>
    /// Connects over <paramref name="transport"/>: the secure channel's handshake, the exchange of <c>hello</c>, and the
    /// host's description of itself. Throws <see cref="HandshakeException"/> when the host is not the expected one or
    /// refuses this device, <see cref="RemoteException"/> when the two speak different protocol versions.
    /// </summary>
    public static async Task<RemoteHostClient> ConnectAsync(IMessageTransport transport, DeviceIdentity identity, DeviceDescription description,
        PeerExpectation expected, HelloMessage hello, ConnectOptions? options = null, CancellationToken cancellationToken = default,
        TeamAuthenticateMessage? initialTeamAuth = null)
    {
        var channel = await SecureChannel.ConnectAsync(transport, identity, description, expected, options, cancellationToken).ConfigureAwait(false);
        var client = new RemoteHostClient(new RemoteConnection(channel), hello, channel.WasPaired);
        try
        {
            var json = RemoteJsonContext.Default;
            client._connection.On(RemoteMethods.WorkspaceChanged, json.Nothing, _ => client.WorkspaceChanged?.Invoke());
            client._connection.On(RemoteMethods.AgentCatalogChanged, json.Nothing, _ =>
            {
                if (client.SupportsAgentModelDiscovery) client.AgentCatalogChanged?.Invoke();
            });
            client._connection.On(RemoteMethods.ItemChanged, json.ItemMessage, item => client.ItemChanged?.Invoke(item));
            client._connection.On(RemoteMethods.FsChanged, json.PathMessage, changed =>
            {
                client.FolderPathsChanged?.Invoke(changed.Path, changed.ChangedPaths);
                client.FolderChanged?.Invoke(changed.Path);
            });
            client._connection.On(RemoteMethods.AcpUpdate, json.AcpUpdateMessage, update => client.AcpUpdated?.Invoke(update));
            client._connection.On(RemoteMethods.TeamSessionPresence, json.TeamSessionMetaMessage, meta => client.TeamSessionPresenceChanged?.Invoke(meta));
            client._connection.On(RemoteMethods.SessionExited, json.ExitedMessage, exited =>
            {
                if (client._terminals.TryGetValue(exited.Channel, out var terminal)) terminal.OnExited(exited.ExitCode);
            });
            client._connection.On(RemoteMethods.SessionResync, json.ChannelMessage, resync =>
            {
                if (client._terminals.TryGetValue(resync.Channel, out var terminal)) terminal.OnResync();
            });
            client._connection.DataReceived = (header, payload) =>
            {
                if ((header.Channel & 0x8000_0000u) != 0)
                {
                    client.LlmTunnelFrameReceived?.Invoke(header, payload);
                    return;
                }
                if (client._terminals.TryGetValue(header.Channel, out var terminal))
                {
                    terminal.OnFrame(header.Type, payload);
                    return;
                }
                if (header.Type is FrameType.StreamData or FrameType.StreamEnd
                    && client._lspStreams.TryGetValue(header.Channel, out var lspStream))
                {
                    lspStream.OnFrame(header.Type, payload);
                    return;
                }
                if (header.Type is FrameType.StreamData or FrameType.StreamEnd
                    && client._streamReaders.TryGetValue(header.Channel, out var reader))
                {
                    reader.OnFrame(header.Type, payload);
                    return;
                }
                if (header.Type == FrameType.StreamWindow && payload.Length >= 8
                    && client._streamWindows.TryGetValue(header.Channel, out var window))
                {
                    window.Advance(BinaryPrimitives.ReadUInt64LittleEndian(payload.Span));
                    return;
                }
                if (header.Type == FrameType.StreamEnd
                    && client._streamWindows.TryGetValue(header.Channel, out var abortedWindow))
                {
                    abortedWindow.Abort("The host aborted the file stream.", byHost: true);
                }
            };
            client._connection.Start();
            _ = client._connection.Completion.ContinueWith(_ =>
            {
                foreach (var terminal in client._terminals.Values) terminal.OnConnectionLost();
                foreach (var reader in client._streamReaders.Values) reader.OnConnectionLost();
                foreach (var lsp in client._lspStreams.Values) lsp.OnConnectionLost();
                foreach (var window in client._streamWindows.Values) window.Abort();
            }, TaskScheduler.Default);
            client.HostHello = await RemoteHello.SendAsync(client._connection, hello, cancellationToken).ConfigureAwait(false);
            client._sharedCapabilities = RemoteHello.Shared(client.OwnHello, client.HostHello).ToFrozenSet(StringComparer.Ordinal);
            if (initialTeamAuth is not null)
            {
                await client.AuthenticateTeamAsync(initialTeamAuth.HostAccessTicket, initialTeamAuth.InferenceTicket, cancellationToken).ConfigureAwait(false);
            }
            client.Info = client.HostHello.HostInfo
                ?? await client.CallAsync(RemoteMethods.HostInfo, new Nothing(), json.Nothing, json.HostInfoMessage, cancellationToken).ConfigureAwait(false);
            return client;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>The underlying protocol connection.</summary>
    public RemoteConnection Connection => _connection;
    internal bool CanChangeRoute => _terminals.IsEmpty && _streamReaders.IsEmpty && _streamWindows.IsEmpty && !_connection.HasPendingRequests;
    /// <summary>The host's device key, proven by the handshake.</summary>
    public DevicePublicKey Host => _connection.Peer;
    public DeviceDescription HostDescription => _connection.PeerDescription;
    public HelloMessage OwnHello { get; }
    public HelloMessage HostHello { get; private set; } = new();
    public HostInfoMessage Info { get; private set; } = new();
    /// <summary>Verified team principal returned by <c>team/authenticate</c> or <c>team/refreshTicket</c>, or null for personal hosts.</summary>
    public TeamAuthenticateResultMessage? TeamAuth { get; private set; }
    /// <summary>True when connected to a team cloud host with read-only <c>viewer</c> access.</summary>
    public bool IsTeamReadOnlyViewer =>
        TeamAuth is not null && string.Equals(TeamAuth.AccessLevel, "viewer", StringComparison.OrdinalIgnoreCase);
    /// <summary>Raised whenever <see cref="TeamAuth"/> is established or refreshed.</summary>
    public event Action<TeamAuthenticateResultMessage>? TeamAuthChanged;
    /// <summary>Raised whenever team session driver/spectator presence updates on a team host.</summary>
    public event Action<TeamSessionMetaMessage>? TeamSessionPresenceChanged;
    /// <summary>True when this connection paired the two devices: the caller then remembers <see cref="Host"/>.</summary>
    public bool WasPaired { get; }

    /// <summary>Authenticates this encrypted channel as a team member using a short-lived <c>oht1.*</c> ticket.</summary>
    public async Task<TeamAuthenticateResultMessage> AuthenticateTeamAsync(
        string hostAccessTicket,
        string? inferenceTicket = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(hostAccessTicket))
        {
            throw new ArgumentException("Host access ticket is required.", nameof(hostAccessTicket));
        }

        var json = RemoteJsonContext.Default;
        var result = await CallAsync(
            RemoteMethods.TeamAuthenticate,
            new TeamAuthenticateMessage
            {
                HostAccessTicket = hostAccessTicket.Trim(),
                InferenceTicket = string.IsNullOrWhiteSpace(inferenceTicket) ? null : inferenceTicket.Trim(),
            },
            json.TeamAuthenticateMessage,
            json.TeamAuthenticateResultMessage,
            cancellationToken).ConfigureAwait(false);
        TeamAuth = result;
        TeamAuthChanged?.Invoke(result);
        return result;
    }

    public Task<TeamSessionMetaMessage> GetTeamSessionMetaAsync(string itemId, CancellationToken cancellationToken = default)
    {
        var json = RemoteJsonContext.Default;
        return CallAsync(RemoteMethods.TeamSessionMeta, new TeamSessionRefMessage { ItemId = itemId }, json.TeamSessionRefMessage, json.TeamSessionMetaMessage, cancellationToken);
    }

    public Task<TeamSessionMetaMessage> UpdateTeamSessionShareAsync(string itemId, string visibility, CancellationToken cancellationToken = default)
    {
        var json = RemoteJsonContext.Default;
        return CallAsync(RemoteMethods.TeamSessionShareUpdate, new TeamSessionShareUpdateMessage { ItemId = itemId, Visibility = visibility }, json.TeamSessionShareUpdateMessage, json.TeamSessionMetaMessage, cancellationToken);
    }

    public Task<TeamSessionMetaMessage> RequestTeamSessionHandoffAsync(string itemId, string? reason = null, bool force = false, CancellationToken cancellationToken = default)
    {
        var json = RemoteJsonContext.Default;
        return CallAsync(RemoteMethods.TeamSessionHandoffRequest, new TeamSessionHandoffRequestMessage { ItemId = itemId, Reason = reason, Force = force }, json.TeamSessionHandoffRequestMessage, json.TeamSessionMetaMessage, cancellationToken);
    }

    public Task<TeamSessionMetaMessage> RespondTeamSessionHandoffAsync(string itemId, string requesterAccountId, bool approve, CancellationToken cancellationToken = default)
    {
        var json = RemoteJsonContext.Default;
        return CallAsync(RemoteMethods.TeamSessionHandoffRespond, new TeamSessionHandoffRespondMessage { ItemId = itemId, RequesterAccountId = requesterAccountId, Approve = approve }, json.TeamSessionHandoffRespondMessage, json.TeamSessionMetaMessage, cancellationToken);
    }

    /// <summary>Refreshes the team access and inference tickets on this live encrypted channel before expiry.</summary>
    public async Task<TeamAuthenticateResultMessage> RefreshTeamTicketAsync(
        string hostAccessTicket,
        string? inferenceTicket = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(hostAccessTicket))
        {
            throw new ArgumentException("Host access ticket is required.", nameof(hostAccessTicket));
        }

        var json = RemoteJsonContext.Default;
        var result = await CallAsync(
            RemoteMethods.TeamRefreshTicket,
            new TeamAuthenticateMessage
            {
                HostAccessTicket = hostAccessTicket.Trim(),
                InferenceTicket = string.IsNullOrWhiteSpace(inferenceTicket) ? null : inferenceTicket.Trim(),
            },
            json.TeamAuthenticateMessage,
            json.TeamAuthenticateResultMessage,
            cancellationToken).ConfigureAwait(false);
        TeamAuth = result;
        TeamAuthChanged?.Invoke(result);
        return result;
    }

    /// <summary>Completes when the connection has ended.</summary>
    public Task Completion => _connection.Completion;
    /// <summary>The negotiated protocol version (1 or 2).</summary>
    public int NegotiatedVersion => _connection.NegotiatedVersion;
    /// <summary>The negotiated frame payload compression algorithm.</summary>
    public FrameCompressionKind Compression => _connection.Compression;
    /// <summary>The most recently measured round-trip time from <see cref="PingAsync"/>.</summary>
    public TimeSpan? LastRtt => _connection.LastRtt;

    public Task<TimeSpan> PingAsync(CancellationToken cancellationToken = default) => _connection.PingAsync(cancellationToken);

    public Task MigrateTransportAsync(SecureChannel newChannel, CancellationToken cancellationToken = default) =>
        _connection.MigrateTransportAsync(newChannel, cancellationToken);

    /// <summary>
    /// Negotiates and punches a direct WebRTC P2P UDP channel over this active connection (e.g. a relay tunnel),
    /// authenticates a new <see cref="SecureChannel"/> with the host, and seamlessly migrates this client to the P2P
    /// transport without dropping attached terminals or conversations (v2).
    /// </summary>
    public async Task UpgradeToP2pAsync(DeviceIdentity identity, DeviceDescription description, System.Net.IPEndPoint? stunServer = null, bool loopbackOnly = false, CancellationToken cancellationToken = default)
    {
        using var endpoint = new IceP2pEndpoint(loopbackOnly ? System.Net.IPAddress.Loopback : System.Net.IPAddress.Any, 0);
        var ownHandshake = await endpoint.GatherAsync(stunServer, includeLoopback: true, cancellationToken).ConfigureAwait(false);
        var hostHandshake = await CallAsync(RemoteMethods.TransportP2pHandshake, ownHandshake,
            RemoteJsonContext.Default.P2pHandshakeMessage, RemoteJsonContext.Default.P2pHandshakeMessage, cancellationToken).ConfigureAwait(false);
        var punchLimit = TimeSpan.FromSeconds(8);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(punchLimit + TimeSpan.FromSeconds(15));
        await _connection.MigrateAfterHandshakeAsync(async token =>
        {
            var p2pTransport = await endpoint.PunchAsync(hostHandshake, punchLimit, token).ConfigureAwait(false);
            return await SecureChannel.ConnectAsync(p2pTransport, identity, description, PeerExpectation.Paired(Host), cancellationToken: token).ConfigureAwait(false);
        }, deadline.Token).ConfigureAwait(false);
    }

    /// <summary>Both sides carry the same build of the terminal library: terminals are handed over as its own snapshot.</summary>
    public bool NativeSnapshots =>
        OwnHello.TerminalBuild is { Length: > 0 } own && own == HostHello.TerminalBuild
        && _sharedCapabilities.Contains(RemoteMethods.CapabilityNativeSnapshot);

    /// <summary>The host supports browsing folders for picking a new project (<see cref="RemoteMethods.FsBrowse"/>).</summary>
    public bool SupportsBrowse =>
        _sharedCapabilities.Contains(RemoteMethods.CapabilityBrowse);

    /// <summary>The host shows its GUI conversations (<see cref="RemoteMethods.CapabilityAcpGui"/>).</summary>
    public bool SupportsAcpGui =>
        _sharedCapabilities.Contains(RemoteMethods.CapabilityAcpGui);

    /// <summary>The host reports spawned subagents on items and ACP conversations (<see cref="RemoteMethods.CapabilitySubagents"/>).</summary>
    public bool SupportsSubagents =>
        _sharedCapabilities.Contains(RemoteMethods.CapabilitySubagents);

    /// <summary>Both sides support host-checked collaboration turn cancellation (<see cref="RemoteMethods.CapabilityAcpCollabCancel"/>).</summary>
    public bool SupportsAcpCollabCancel =>
        _sharedCapabilities.Contains(RemoteMethods.CapabilityAcpCollabCancel);

    /// <summary>The host attributes GUI turns to collaboration deliveries (<see cref="RemoteMethods.CapabilityCollabRemote"/>).</summary>
    public bool SupportsCollabRemote =>
        SupportsAcpGui && _sharedCapabilities.Contains(RemoteMethods.CapabilityCollabRemote);

    /// <summary>The host sends a typed stop kind on assistant turns (<see cref="RemoteMethods.CapabilityCollabStopReasons"/>).</summary>
    public bool SupportsCollabStopReasons =>
        SupportsCollabRemote && _sharedCapabilities.Contains(RemoteMethods.CapabilityCollabStopReasons);

    /// <summary>Both sides support ACP 2.0 chronological block streams and incremental block deltas (<see cref="RemoteMethods.CapabilityAcpV2"/>).</summary>
    public bool SupportsAcpV2 =>
        SupportsAcpGui && _sharedCapabilities.Contains(RemoteMethods.CapabilityAcpV2);

    /// <summary>Both sides support mid-session agent switching (<see cref="RemoteMethods.CapabilityAcpSwitchAgent"/>).</summary>
    public bool SupportsAcpSwitchAgent =>
        SupportsAcpGui && _sharedCapabilities.Contains(RemoteMethods.CapabilityAcpSwitchAgent);

    /// <summary>Both sides can also switch the account / provider of an agent, with the model and effort, in one request.</summary>
    public bool SupportsAcpSwitchBackend =>
        SupportsAcpSwitchAgent && _sharedCapabilities.Contains(RemoteMethods.CapabilityAcpSwitchBackend);

    /// <summary>The host supports branch workspaces (<see cref="RemoteMethods.WorkspaceOptions"/> and <see cref="RemoteMethods.WorkspaceCreate"/>).</summary>
    public bool SupportsWorkspaces =>
        _sharedCapabilities.Contains(RemoteMethods.CapabilityWorkspaces);

    /// <summary>
    /// The host makes branch workspaces for other computers' projects: repository identity, base commit, delegated
    /// flag, fetch before options, <see cref="RemoveWorkspaceAsync"/> and <see cref="GetWorkspaceStatusAsync"/>.
    /// </summary>
    public bool SupportsWorkspacesV2 =>
        _sharedCapabilities.Contains(RemoteMethods.CapabilityWorkspacesV2);

    /// <summary>The host takes pictures for its sessions (<see cref="RemoteMethods.FsUpload"/>).</summary>
    public bool SupportsUpload =>
        _sharedCapabilities.Contains(RemoteMethods.CapabilityUpload);

    /// <summary>The host answers <see cref="RemoteMethods.SystemMetrics"/>.</summary>
    public bool SupportsSystemMetrics =>
        _sharedCapabilities.Contains(RemoteMethods.CapabilitySystemMetrics);

    /// <summary>The host answers <see cref="RemoteMethods.SystemSignalProcess"/>.</summary>
    public bool SupportsSystemSignal =>
        _sharedCapabilities.Contains(RemoteMethods.CapabilitySystemSignal);

    /// <summary>The host answers <see cref="RemoteMethods.ProcessRun"/>.</summary>
    public bool SupportsProcessRun =>
        _sharedCapabilities.Contains(RemoteMethods.CapabilityProcessRun);

    /// <summary>The host bridges stdio LSP processes over binary stream channels (<see cref="RemoteMethods.CapabilityLsp"/>).</summary>
    public bool SupportsLsp =>
        _sharedCapabilities.Contains(RemoteMethods.CapabilityLsp);

    /// <summary>Both sides support raw binary file and image streaming (<see cref="RemoteMethods.CapabilityFileStream"/>).</summary>
    public bool SupportsFileStream =>
        _sharedCapabilities.Contains(RemoteMethods.CapabilityFileStream);

    /// <summary>Both sides support terminal ring-buffer delta reconnection (<see cref="RemoteMethods.CapabilitySessionResume"/>).</summary>
    public bool SupportsSessionResume =>
        _sharedCapabilities.Contains(RemoteMethods.CapabilitySessionResume);

    /// <summary>Both sides support WebRTC P2P direct transport negotiation (<see cref="RemoteMethods.CapabilityTransportP2p"/>).</summary>
    public bool SupportsTransportP2p =>
        _sharedCapabilities.Contains(RemoteMethods.CapabilityTransportP2p);

    /// <summary>Both sides support live transport migration (<see cref="RemoteMethods.CapabilityTransportMigrate"/>).</summary>
    public bool SupportsTransportMigrate =>
        _sharedCapabilities.Contains(RemoteMethods.CapabilityTransportMigrate);

    /// <summary>Both sides support syncing custom project thumbnail images (<see cref="RemoteMethods.ProjectIcon"/>).</summary>
    public bool SupportsProjectIcons =>
        _sharedCapabilities.Contains(RemoteMethods.CapabilityProjectIcons);

    /// <summary>Both sides support syncing and managing Desktop project groups (<see cref="RemoteMethods.CapabilityProjectGroups"/>).</summary>
    public bool SupportsProjectGroups =>
        _sharedCapabilities.Contains(RemoteMethods.CapabilityProjectGroups);

    /// <summary>Both sides support Bots and Bot multi-chat session management (<c>bot/*</c>).</summary>
    public bool SupportsBots =>
        _sharedCapabilities.Contains(RemoteMethods.CapabilityBots);

    public bool SupportsBotAvatars =>
        _sharedCapabilities.Contains(RemoteMethods.CapabilityBotAvatars);

    /// <summary>Both sides support multi-bot Group Rooms (<c>botGroup/*</c>).</summary>
    public bool SupportsBotGroups =>
        _sharedCapabilities.Contains(RemoteMethods.CapabilityBotGroups);

    public bool SupportsCrossHostBotGroups =>
        SupportsBotGroups && _sharedCapabilities.Contains(RemoteMethods.CapabilityCrossHostBotGroups);

    /// <summary>Both sides support encrypted reverse LLM API tunneling (<c>llm/proxy/*</c>).</summary>
    public bool SupportsLlmTunnel =>
        _sharedCapabilities.Contains(RemoteMethods.CapabilityLlmTunnel);

    /// <summary>The host exposes global ACP inbox pending approvals (<see cref="RemoteMethods.AcpPendingApprovals"/>).</summary>
    public bool SupportsAcpInbox =>
        _sharedCapabilities.Contains(RemoteMethods.CapabilityAcpInbox);

    /// <summary>The host exposes multi-agent usage &amp; quota snapshots (<see cref="RemoteMethods.UsageSummary"/>).</summary>
    public bool SupportsUsageSummary =>
        _sharedCapabilities.Contains(RemoteMethods.CapabilityUsageSummary);

    /// <summary>The host exposes SSH hosts &amp; port-forwarding tunnels (<c>ssh/*</c>, <c>tunnel/*</c>).</summary>
    public bool SupportsSshTunnels =>
        _sharedCapabilities.Contains(RemoteMethods.CapabilitySshTunnels);

    /// <summary>The host exposes remote Desktop settings &amp; cleanup controls (<c>host/settings/*</c>).</summary>
    public bool SupportsHostSettings =>
        _sharedCapabilities.Contains(RemoteMethods.CapabilityHostSettings);

    /// <summary>The host accepts selective secret-free configuration snapshot sync (<c>host/config/*</c>).</summary>
    public bool SupportsHostConfigSync =>
        _sharedCapabilities.Contains(RemoteMethods.CapabilityHostConfigSync);

    /// <summary>Internal hook for <see cref="RemoteLlmProxyHandler"/> to receive high-bit LLM tunnel stream frames.</summary>
    internal Action<FrameHeader, ReadOnlyMemory<byte>>? LlmTunnelFrameReceived { get; set; }

    /// <summary>Projects or their items changed on the host. Raised on the receiving thread.</summary>
    public event Action? WorkspaceChanged;
    /// <summary>The host's available agents or discovered models changed.</summary>
    public event Action? AgentCatalogChanged;
    public bool SupportsAgentModelDiscovery => _sharedCapabilities.Contains(RemoteMethods.CapabilityAgentModelDiscovery);
    /// <summary>One item's title or activity changed. Raised on the receiving thread.</summary>
    public event Action<ItemMessage>? ItemChanged;
    /// <summary>Something changed under a folder this device asked to watch; the argument is that folder. Raised on the receiving thread.</summary>
    public event Action<string>? FolderChanged;
    /// <summary>
    /// Something changed under a watched folder; second argument carries debounced changed paths when available
    /// (null on legacy hosts or when bursts overflowed). Raised on the receiving thread.
    /// </summary>
    public event Action<string, IReadOnlyList<string>?>? FolderPathsChanged;

    public async Task<IReadOnlyList<ProjectMessage>> ListProjectsAsync(CancellationToken cancellationToken = default) =>
        (await ListProjectsWithGroupsAsync(cancellationToken).ConfigureAwait(false)).Projects ?? [];

    public Task<ProjectListMessage> ListProjectsWithGroupsAsync(CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.ProjectList, new Nothing(), RemoteJsonContext.Default.Nothing, RemoteJsonContext.Default.ProjectListMessage, cancellationToken);

    public Task<ProjectGroupMessage> CreateProjectGroupAsync(CreateProjectGroupMessage request, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.ProjectGroupCreate, request, RemoteJsonContext.Default.CreateProjectGroupMessage, RemoteJsonContext.Default.ProjectGroupMessage, cancellationToken);

    public Task<ProjectGroupMessage> UpdateProjectGroupAsync(UpdateProjectGroupMessage request, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.ProjectGroupUpdate, request, RemoteJsonContext.Default.UpdateProjectGroupMessage, RemoteJsonContext.Default.ProjectGroupMessage, cancellationToken);

    public Task DeleteProjectGroupAsync(string groupId, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.ProjectGroupDelete, new ProjectGroupRefMessage { GroupId = groupId }, RemoteJsonContext.Default.ProjectGroupRefMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    public Task SetProjectGroupAsync(string projectId, string? groupId, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.ProjectSetGroup, new SetProjectGroupMessage { ProjectId = projectId, GroupId = groupId }, RemoteJsonContext.Default.SetProjectGroupMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    public Task<ProjectMessage> CreateProjectAsync(string path, string? name = null, bool createFolder = false, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.ProjectCreate, new CreateProjectMessage { Path = path, Name = name, CreateFolder = createFolder },
            RemoteJsonContext.Default.CreateProjectMessage, RemoteJsonContext.Default.ProjectMessage, cancellationToken);

    public Task<ProjectIconMessage> GetProjectIconAsync(string projectId, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.ProjectIcon, new ProjectRefMessage { ProjectId = projectId },
            RemoteJsonContext.Default.ProjectRefMessage, RemoteJsonContext.Default.ProjectIconMessage, cancellationToken);

    public async Task<IReadOnlyList<ItemMessage>> ListItemsAsync(string projectId, CancellationToken cancellationToken = default) =>
        (await CallAsync(RemoteMethods.ItemList, new ProjectRefMessage { ProjectId = projectId }, RemoteJsonContext.Default.ProjectRefMessage, RemoteJsonContext.Default.ItemListMessage, cancellationToken).ConfigureAwait(false)).Items;

    public Task<ItemMessage> CreateItemAsync(CreateItemMessage request, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.ItemCreate, request, RemoteJsonContext.Default.CreateItemMessage, RemoteJsonContext.Default.ItemMessage, cancellationToken);

    public Task RemoveItemAsync(string itemId, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.ItemRemove, new ItemRefMessage { ItemId = itemId }, RemoteJsonContext.Default.ItemRefMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    /// <summary>Starts an item's program again on the host; a view attached to it sees its terminal cleared.</summary>
    public Task RestartItemAsync(string itemId, CancellationToken cancellationToken = default) =>
        RestartItemAsync(itemId, tunnelProvider: null, cancellationToken);

    /// <summary>Starts an item's program again on the host, optionally restoring/refreshing a tunneled local provider.</summary>
    public Task RestartItemAsync(string itemId, LlmTunnelProviderMessage? tunnelProvider, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.SessionRestart, new RestartItemMessage { ItemId = itemId, TunnelProvider = tunnelProvider }, RemoteJsonContext.Default.RestartItemMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    public Task RenameItemAsync(string itemId, string? title, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.ItemRename, new RenameItemMessage { ItemId = itemId, Title = title }, RemoteJsonContext.Default.RenameItemMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    public Task<WorkspaceOptionsMessage> GetWorkspaceOptionsAsync(string projectId, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.WorkspaceOptions, new ProjectRefMessage { ProjectId = projectId }, RemoteJsonContext.Default.ProjectRefMessage, RemoteJsonContext.Default.WorkspaceOptionsMessage, cancellationToken);

    /// <summary>Workspace options, after a <c>git fetch</c> on the host when <paramref name="fetch"/> (workspaces.v2).</summary>
    public Task<WorkspaceOptionsMessage> GetWorkspaceOptionsAsync(string projectId, bool fetch, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.WorkspaceOptions, new WorkspaceOptionsRequestMessage { ProjectId = projectId, Fetch = fetch }, RemoteJsonContext.Default.WorkspaceOptionsRequestMessage, RemoteJsonContext.Default.WorkspaceOptionsMessage, cancellationToken);

    public Task<RemoveWorkspaceResultMessage> RemoveWorkspaceAsync(RemoveWorkspaceMessage request, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.WorkspaceRemove, request, RemoteJsonContext.Default.RemoveWorkspaceMessage, RemoteJsonContext.Default.RemoveWorkspaceResultMessage, cancellationToken);

    public Task<WorkspaceStatusMessage> GetWorkspaceStatusAsync(string projectId, string workspaceId, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.WorkspaceStatus, new WorkspaceRefMessage { ProjectId = projectId, WorkspaceId = workspaceId }, RemoteJsonContext.Default.WorkspaceRefMessage, RemoteJsonContext.Default.WorkspaceStatusMessage, cancellationToken);

    /// <summary>Has the host clone a repository with its own credentials and add it as a project (workspaces.v2).</summary>
    public Task<ProjectMessage> CloneRepositoryAsync(RepoCloneMessage request, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.RepoClone, request, RemoteJsonContext.Default.RepoCloneMessage, RemoteJsonContext.Default.ProjectMessage, cancellationToken);

    /// <summary>The branch and tag tips of a project's repository on the host (workspaces.v2).</summary>
    public async Task<IReadOnlyList<RepoRefMessage>> GetRepositoryRefsAsync(string projectId, CancellationToken cancellationToken = default) =>
        (await CallAsync(RemoteMethods.RepoHaveRefs, new RepoRefsRequestMessage { ProjectId = projectId },
            RemoteJsonContext.Default.RepoRefsRequestMessage, RemoteJsonContext.Default.RepoRefsMessage, cancellationToken).ConfigureAwait(false)).Refs;

    /// <summary>
    /// Streams the git bundle at <paramref name="bundlePath"/> to the host and returns its upload id, for
    /// <see cref="ImportBundleAsync"/> on this connection (workspaces.v2, which implies the binary stream).
    /// </summary>
    public async Task<string> UploadBundleAsync(string bundlePath, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        await using var file = new FileStream(bundlePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var size = file.Length;
        if (size > RemoteMethods.BundleMaxBytes) throw new InvalidDataException($"The bundle has {size} bytes, more than the {RemoteMethods.BundleMaxBytes} bytes allowed.");
        var channel = AllocateStreamChannel();
        var window = new ClientStreamWindow();
        _streamWindows[channel] = window;
        try
        {
            await CallAsync(RemoteMethods.RepoBundleStream, new RepoBundleStreamMessage { Channel = channel, Size = size },
                RemoteJsonContext.Default.RepoBundleStreamMessage, RemoteJsonContext.Default.Nothing, cancellationToken).ConfigureAwait(false);
            var chunkSize = Math.Clamp(_connection.MaxChunkBytes, 16 * 1024, RemoteMethods.FilePieceBytes);
            var buffer = new byte[chunkSize];
            long offset = 0;
            while (offset < size)
            {
                var read = await file.ReadAsync(buffer.AsMemory(0, (int)Math.Min(chunkSize, size - offset)), cancellationToken).ConfigureAwait(false);
                if (read == 0) throw new IOException("The bundle file ended early.");
                await window.WaitForCreditAsync((ulong)offset, read, cancellationToken).ConfigureAwait(false);
                await _connection.SendDataAsync(FrameType.StreamData, channel, buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                offset += read;
                progress?.Report((double)offset / size);
            }
            await _connection.SendDataAsync(FrameType.StreamEnd, channel, new byte[] { 0 }, cancellationToken).ConfigureAwait(false);
            if (size == 0) progress?.Report(1);
            var answer = await CallAsync(RemoteMethods.RepoBundleFinish, new ChannelMessage { Channel = channel },
                RemoteJsonContext.Default.ChannelMessage, RemoteJsonContext.Default.RepoBundleUploadedMessage, cancellationToken).ConfigureAwait(false);
            return answer.UploadId is { Length: > 0 } id ? id : throw new RemoteException(RemoteProtocol.InternalError, "The host did not name the bundle it received.");
        }
        finally
        {
            _streamWindows.TryRemove(channel, out _);
        }
    }

    /// <summary>Fetches an uploaded bundle into a project of the host, or clones a new project from it (workspaces.v2).</summary>
    public Task<RepoImportResultMessage> ImportBundleAsync(RepoImportBundleMessage request, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.RepoImportBundle, request, RemoteJsonContext.Default.RepoImportBundleMessage, RemoteJsonContext.Default.RepoImportResultMessage, cancellationToken);

    /// <summary>Has the host bundle a branch workspace's commits this computer lacks (workspaces.v2).</summary>
    public Task<WorkspaceExportMessage> ExportWorkspaceAsync(WorkspaceExportRequestMessage request, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.WorkspaceExport, request, RemoteJsonContext.Default.WorkspaceExportRequestMessage, RemoteJsonContext.Default.WorkspaceExportMessage, cancellationToken);

    /// <summary>Notifies an execution host that the originating computer fetched up to <paramref name="headSha"/> (design/29).</summary>
    public Task MarkWorkspaceFetchedAsync(string projectId, string workspaceId, string headSha, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.WorkspaceMarkFetched, new WorkspaceMarkFetchedMessage { ProjectId = projectId, WorkspaceId = workspaceId, HeadSha = headSha },
            RemoteJsonContext.Default.WorkspaceMarkFetchedMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    /// <summary>Asks a controller host (e.g. from Mobile) to fetch a remote device workspace back into its local git repo (design/29).</summary>
    public Task<WorkspaceFetchBackResultMessage> FetchBackWorkspaceAsync(WorkspaceFetchBackMessage request, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.WorkspaceFetchBack, request, RemoteJsonContext.Default.WorkspaceFetchBackMessage, RemoteJsonContext.Default.WorkspaceFetchBackResultMessage, cancellationToken);

    /// <summary>Streams a bundle made by <see cref="ExportWorkspaceAsync"/> into <paramref name="destination"/>; it can be read once.</summary>
    public async Task<long> DownloadBundleAsync(string uploadId, Stream destination, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        var reader = new ClientStreamReader(this);
        var channel = AllocateStreamChannel();
        _streamReaders[channel] = reader;
        try
        {
            var ready = await CallAsync(RemoteMethods.RepoBundleRead, new RepoBundleReadMessage { UploadId = uploadId, Channel = channel },
                RemoteJsonContext.Default.RepoBundleReadMessage, RemoteJsonContext.Default.ReadStreamReadyMessage, cancellationToken).ConfigureAwait(false);
            return await reader.CopyToAsync(channel, destination, ready.Size, RemoteMethods.BundleMaxBytes, progress, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _streamReaders.TryRemove(channel, out _);
        }
    }

    public Task<WorkspaceMessage> CreateWorkspaceAsync(CreateWorkspaceMessage request, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.WorkspaceCreate, request, RemoteJsonContext.Default.CreateWorkspaceMessage, RemoteJsonContext.Default.WorkspaceMessage, cancellationToken);

    public Task<IReadOnlyList<AgentMessage>> ListAgentsAsync(CancellationToken cancellationToken = default) =>
        ListAgentsAsync(rescan: false, cancellationToken);

    /// <summary>Lists the agents installed and enabled on the host; when <paramref name="rescan"/> is true, asks the host to re-scan before replying.</summary>
    public async Task<IReadOnlyList<AgentMessage>> ListAgentsAsync(bool rescan, CancellationToken cancellationToken = default) =>
        (await CallAsync(
            RemoteMethods.AgentCatalog,
            new AgentCatalogRequestMessage { Rescan = rescan },
            RemoteJsonContext.Default.AgentCatalogRequestMessage,
            RemoteJsonContext.Default.AgentListMessage,
            cancellationToken).ConfigureAwait(false)).Agents;

    // ---- Bots (BotMessages.cs) ----

    public async Task<IReadOnlyList<BotMessage>> ListBotsAsync(CancellationToken cancellationToken = default) =>
        (await CallAsync(RemoteMethods.BotList, new Nothing(), RemoteJsonContext.Default.Nothing, RemoteJsonContext.Default.BotListMessage, cancellationToken).ConfigureAwait(false)).Bots;

    public Task<ProjectIconMessage> GetBotAvatarAsync(string botId, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.BotAvatar, new BotRefMessage { BotId = botId }, RemoteJsonContext.Default.BotRefMessage,
            RemoteJsonContext.Default.ProjectIconMessage, cancellationToken);

    public Task<BotMessage> CreateBotAsync(CreateBotMessage request, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.BotCreate, request, RemoteJsonContext.Default.CreateBotMessage, RemoteJsonContext.Default.BotMessage, cancellationToken);

    public Task<BotMessage> ImportBotAsync(string shareLink, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.BotImport, new ImportBotMessage { ShareLink = shareLink }, RemoteJsonContext.Default.ImportBotMessage, RemoteJsonContext.Default.BotMessage, cancellationToken);

    public Task<BotDefaultModelsMessage> ListBotDefaultModelsAsync(BotDefaultModelsRequest request, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.BotDefaultModels, request, RemoteJsonContext.Default.BotDefaultModelsRequest, RemoteJsonContext.Default.BotDefaultModelsMessage, cancellationToken);

    public Task<BotMessage> UpdateBotAsync(UpdateBotMessage request, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.BotUpdate, request, RemoteJsonContext.Default.UpdateBotMessage, RemoteJsonContext.Default.BotMessage, cancellationToken);

    public Task DeleteBotAsync(string botId, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.BotDelete, new BotRefMessage { BotId = botId }, RemoteJsonContext.Default.BotRefMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    public Task<BotChatMessage> CreateBotChatAsync(CreateBotChatMessage request, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.BotChatCreate, request, RemoteJsonContext.Default.CreateBotChatMessage, RemoteJsonContext.Default.BotChatMessage, cancellationToken);

    public Task<BotChatMessage> OpenBotChatAsync(string botId, string chatId, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.BotChatOpen, new BotChatRefMessage { BotId = botId, ChatId = chatId }, RemoteJsonContext.Default.BotChatRefMessage, RemoteJsonContext.Default.BotChatMessage, cancellationToken);

    public Task CloseBotChatAsync(string botId, string chatId, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.BotChatClose, new BotChatRefMessage { BotId = botId, ChatId = chatId }, RemoteJsonContext.Default.BotChatRefMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    public Task RenameBotChatAsync(string botId, string chatId, string? title, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.BotChatRename, new RenameBotChatMessage { BotId = botId, ChatId = chatId, Title = title }, RemoteJsonContext.Default.RenameBotChatMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    public Task DeleteBotChatAsync(string botId, string chatId, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.BotChatDelete, new BotChatRefMessage { BotId = botId, ChatId = chatId }, RemoteJsonContext.Default.BotChatRefMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    public bool SupportsBotWorkItems => HostHello.Capabilities.Contains(RemoteMethods.CapabilityBotWorkItems);

    public Task<BotWorkItemMessage> CreateBotItemAsync(CreateBotItemMessage request, CancellationToken cancellationToken = default)
    {
        if (!SupportsBotWorkItems)
            throw new RemoteException(RemoteProtocol.MethodNotFound, "Update the host to manage shared Bot work items.");
        return CallAsync(RemoteMethods.BotItemCreate, request, RemoteJsonContext.Default.CreateBotItemMessage, RemoteJsonContext.Default.BotWorkItemMessage, cancellationToken);
    }

    public Task<BotWorkItemMessage> UpdateBotItemAsync(UpdateBotItemMessage request, CancellationToken cancellationToken = default)
    {
        if (!SupportsBotWorkItems)
            throw new RemoteException(RemoteProtocol.MethodNotFound, "Update the host to manage shared Bot work items.");
        return CallAsync(RemoteMethods.BotItemUpdate, request, RemoteJsonContext.Default.UpdateBotItemMessage, RemoteJsonContext.Default.BotWorkItemMessage, cancellationToken);
    }

    public Task DeleteBotItemAsync(string botId, string itemId, CancellationToken cancellationToken = default)
    {
        if (!SupportsBotWorkItems)
            throw new RemoteException(RemoteProtocol.MethodNotFound, "Update the host to manage shared Bot work items.");
        return CallAsync(RemoteMethods.BotItemDelete, new DeleteBotItemMessage { BotId = botId, ItemId = itemId }, RemoteJsonContext.Default.DeleteBotItemMessage, RemoteJsonContext.Default.Nothing, cancellationToken);
    }

    public Task ResolveBotItemAsync(string botId, string itemId, string? chosenOption, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.BotItemResolve, new ResolveBotItemMessage { BotId = botId, ItemId = itemId, ChosenOption = chosenOption }, RemoteJsonContext.Default.ResolveBotItemMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    public Task ToggleBotConnectorAsync(string botId, string connectorId, bool enabled, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.BotConnectorToggle, new ToggleBotConnectorMessage { BotId = botId, ConnectorId = connectorId, Enabled = enabled }, RemoteJsonContext.Default.ToggleBotConnectorMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    public Task<BotMessage> ConfigureBotConnectorAsync(ConfigureBotConnectorMessage request, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.BotConnectorConfigure, request, RemoteJsonContext.Default.ConfigureBotConnectorMessage, RemoteJsonContext.Default.BotMessage, cancellationToken);

    public Task<BotMessage> RemoveBotConnectorAsync(string botId, string connectorId, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.BotConnectorRemove, new RemoveBotConnectorMessage { BotId = botId, ConnectorId = connectorId }, RemoteJsonContext.Default.RemoveBotConnectorMessage, RemoteJsonContext.Default.BotMessage, cancellationToken);

    public Task<ProbeBotConnectorResultMessage> ProbeBotConnectorAsync(string botId, string connectorId, CancellationToken cancellationToken = default) =>
        ProbeBotConnectorAsync(new ProbeBotConnectorMessage { BotId = botId, ConnectorId = connectorId }, cancellationToken);

    public Task<ProbeBotConnectorResultMessage> ProbeBotConnectorAsync(ProbeBotConnectorMessage request, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.BotConnectorProbe, request, RemoteJsonContext.Default.ProbeBotConnectorMessage, RemoteJsonContext.Default.ProbeBotConnectorResultMessage, cancellationToken);

    public bool SupportsBotChannels => HostHello.Capabilities.Contains(RemoteMethods.CapabilityBotChannels);

    public async Task<IReadOnlyList<BotChannelProviderMessage>> ListBotChannelProvidersAsync(CancellationToken cancellationToken = default)
    {
        if (!SupportsBotChannels)
            throw new RemoteException(RemoteProtocol.MethodNotFound, "Update the host to manage Bot channels.");
        return (await CallAsync(RemoteMethods.BotChannelProviders, new Nothing(), RemoteJsonContext.Default.Nothing, RemoteJsonContext.Default.BotChannelProviderListMessage, cancellationToken).ConfigureAwait(false)).Providers;
    }

    public Task<VerifyBotChannelResultMessage> VerifyBotChannelAsync(VerifyBotChannelMessage request, CancellationToken cancellationToken = default)
    {
        if (!SupportsBotChannels)
            throw new RemoteException(RemoteProtocol.MethodNotFound, "Update the host to manage Bot channels.");
        return CallAsync(RemoteMethods.BotChannelVerify, request, RemoteJsonContext.Default.VerifyBotChannelMessage, RemoteJsonContext.Default.VerifyBotChannelResultMessage, cancellationToken);
    }

    public Task<BotChannelQrStartResultMessage> StartBotChannelQrAsync(string providerId, CancellationToken cancellationToken = default)
    {
        if (!SupportsBotChannels)
            throw new RemoteException(RemoteProtocol.MethodNotFound, "Update the host to manage Bot channels.");
        return CallAsync(RemoteMethods.BotChannelQrStart, new StartBotChannelQrMessage { ProviderId = providerId }, RemoteJsonContext.Default.StartBotChannelQrMessage, RemoteJsonContext.Default.BotChannelQrStartResultMessage, cancellationToken);
    }

    public Task<BotChannelQrPollResultMessage> PollBotChannelQrAsync(string providerId, string sessionId, CancellationToken cancellationToken = default)
    {
        if (!SupportsBotChannels)
            throw new RemoteException(RemoteProtocol.MethodNotFound, "Update the host to manage Bot channels.");
        return CallAsync(RemoteMethods.BotChannelQrPoll, new PollBotChannelQrMessage { ProviderId = providerId, SessionId = sessionId }, RemoteJsonContext.Default.PollBotChannelQrMessage, RemoteJsonContext.Default.BotChannelQrPollResultMessage, cancellationToken);
    }

    public Task<CreateBotChannelResultMessage> CreateBotChannelAsync(CreateBotChannelMessage request, CancellationToken cancellationToken = default)
    {
        if (!SupportsBotChannels)
            throw new RemoteException(RemoteProtocol.MethodNotFound, "Update the host to manage Bot channels.");
        return CallAsync(RemoteMethods.BotChannelCreate, request, RemoteJsonContext.Default.CreateBotChannelMessage, RemoteJsonContext.Default.CreateBotChannelResultMessage, cancellationToken);
    }

    public Task<BotMessage> UpdateBotChannelAsync(UpdateBotChannelMessage request, CancellationToken cancellationToken = default)
    {
        if (!SupportsBotChannels)
            throw new RemoteException(RemoteProtocol.MethodNotFound, "Update the host to manage Bot channels.");
        return CallAsync(RemoteMethods.BotChannelUpdate, request, RemoteJsonContext.Default.UpdateBotChannelMessage, RemoteJsonContext.Default.BotMessage, cancellationToken);
    }

    public Task ReconnectBotChannelAsync(string botId, string bindingId, CancellationToken cancellationToken = default)
    {
        if (!SupportsBotChannels)
            throw new RemoteException(RemoteProtocol.MethodNotFound, "Update the host to manage Bot channels.");
        return CallAsync(RemoteMethods.BotChannelReconnect, new BotChannelRefMessage { BotId = botId, BindingId = bindingId }, RemoteJsonContext.Default.BotChannelRefMessage, RemoteJsonContext.Default.Nothing, cancellationToken);
    }

    public Task<BotMessage> RemoveBotChannelAsync(string botId, string bindingId, CancellationToken cancellationToken = default)
    {
        if (!SupportsBotChannels)
            throw new RemoteException(RemoteProtocol.MethodNotFound, "Update the host to manage Bot channels.");
        return CallAsync(RemoteMethods.BotChannelRemove, new BotChannelRefMessage { BotId = botId, BindingId = bindingId }, RemoteJsonContext.Default.BotChannelRefMessage, RemoteJsonContext.Default.BotMessage, cancellationToken);
    }

    public Task<BotMessage> DecideBotChannelPairingAsync(DecideBotChannelPairingMessage request, CancellationToken cancellationToken = default)
    {
        if (!SupportsBotChannels)
            throw new RemoteException(RemoteProtocol.MethodNotFound, "Update the host to manage Bot channels.");
        return CallAsync(RemoteMethods.BotChannelPairingDecide, request, RemoteJsonContext.Default.DecideBotChannelPairingMessage, RemoteJsonContext.Default.BotMessage, cancellationToken);
    }

    public Task<BotChannelDetailMessage> GetBotChannelDetailAsync(string botId, string bindingId, CancellationToken cancellationToken = default)
    {
        if (!SupportsBotChannels)
            throw new RemoteException(RemoteProtocol.MethodNotFound, "Update the host to manage Bot channels.");
        return CallAsync(RemoteMethods.BotChannelDetailGet, new BotChannelRefMessage { BotId = botId, BindingId = bindingId }, RemoteJsonContext.Default.BotChannelRefMessage, RemoteJsonContext.Default.BotChannelDetailMessage, cancellationToken);
    }

    public Task<BotChatMessage> ContinueBotChatInTerminalAsync(string botId, string chatId, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.BotChatContinueInTerminal, new BotContinueInTerminalMessage { BotId = botId, ChatId = chatId }, RemoteJsonContext.Default.BotContinueInTerminalMessage, RemoteJsonContext.Default.BotChatMessage, cancellationToken);

    // ---- Bot Groups (BotGroupMessages.cs) ----

    public async Task<IReadOnlyList<BotGroupMemberDto>> ListBotGroupCandidatesAsync(CancellationToken cancellationToken = default) =>
        (await CallAsync(RemoteMethods.BotGroupCandidates, new Nothing(), RemoteJsonContext.Default.Nothing, RemoteJsonContext.Default.BotGroupCandidateListMessage, cancellationToken).ConfigureAwait(false)).Members;

    public async Task<IReadOnlyList<BotGroupMessageDto>> ListBotGroupsAsync(CancellationToken cancellationToken = default) =>
        (await CallAsync(RemoteMethods.BotGroupList, new Nothing(), RemoteJsonContext.Default.Nothing, RemoteJsonContext.Default.BotGroupListMessage, cancellationToken).ConfigureAwait(false)).Groups;

    public Task<BotGroupMessageDto> CreateBotGroupAsync(CreateBotGroupMessage request, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.BotGroupCreate, request, RemoteJsonContext.Default.CreateBotGroupMessage, RemoteJsonContext.Default.BotGroupMessageDto, cancellationToken);

    public Task<BotGroupMessageDto> UpdateBotGroupAsync(UpdateBotGroupMessage request, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.BotGroupUpdate, request, RemoteJsonContext.Default.UpdateBotGroupMessage, RemoteJsonContext.Default.BotGroupMessageDto, cancellationToken);

    public Task DeleteBotGroupAsync(string groupId, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.BotGroupDelete, new BotGroupRefMessage { GroupId = groupId }, RemoteJsonContext.Default.BotGroupRefMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    public Task<BotGroupRoomSnapshotMessage> ReadBotGroupRoomAsync(BotGroupRoomReadRequestMessage request, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.BotGroupRead, request, RemoteJsonContext.Default.BotGroupRoomReadRequestMessage, RemoteJsonContext.Default.BotGroupRoomSnapshotMessage, cancellationToken);

    public Task<BotGroupEntryDto> SendBotGroupMessageAsync(BotGroupSendMessage request, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.BotGroupSend, request, RemoteJsonContext.Default.BotGroupSendMessage, RemoteJsonContext.Default.BotGroupEntryDto, cancellationToken);

    public Task StopBotGroupAsync(BotGroupStopMessage request, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.BotGroupStop, request, RemoteJsonContext.Default.BotGroupStopMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    public Task ContinueBotGroupHandoffAsync(BotGroupContinueHandoffMessage request, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.BotGroupContinueHandoff, request, RemoteJsonContext.Default.BotGroupContinueHandoffMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    public Task<BotGroupThreadDto> CreateBotGroupThreadAsync(string groupId, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.BotGroupThreadCreate, new BotGroupRefMessage { GroupId = groupId }, RemoteJsonContext.Default.BotGroupRefMessage, RemoteJsonContext.Default.BotGroupThreadDto, cancellationToken);

    public Task RespondBotGroupApprovalAsync(BotGroupApprovalRespondMessage request, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.BotGroupApprovalRespond, request, RemoteJsonContext.Default.BotGroupApprovalRespondMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    /// <summary>True when SOUL/MEMORY saves can reject edits based on stale contents.</summary>
    public bool SupportsConditionalBotFileWrite => HostHello.Capabilities.Contains(RemoteMethods.CapabilityConditionalBotFileWrite);

    /// <summary>Saves one user-owned Bot file only if the host still has the text originally read.</summary>
    public Task WriteBotFileAsync(string botId, string fileName, string expectedText, string content, CancellationToken cancellationToken = default)
        => WriteBotFileAsync(botId, fileName, Encoding.UTF8.GetBytes(expectedText), content, cancellationToken);

    /// <summary>Saves against the exact bytes originally read, including any UTF-8 BOM and original line endings.</summary>
    public Task WriteBotFileAsync(string botId, string fileName, byte[] expectedBytes, string content, CancellationToken cancellationToken = default)
    {
        if (!SupportsConditionalBotFileWrite)
            throw new RemoteException(RemoteProtocol.MethodNotFound, "Update the host to save shared Bot files safely.");
        if (fileName is not ("SOUL.md" or "MEMORY.md") || Encoding.UTF8.GetByteCount(content) > BotFileLimits.MaxBytes)
            throw new RemoteException(RemoteProtocol.InvalidParams, "Only SOUL.md or MEMORY.md up to 128 KiB can be saved.");
        return CallAsync(RemoteMethods.BotFileWrite, new WriteBotFileMessage
        {
            BotId = botId,
            FileName = fileName,
            ExpectedSha256 = Convert.ToHexString(SHA256.HashData(expectedBytes)),
            Content = content,
        }, RemoteJsonContext.Default.WriteBotFileMessage, RemoteJsonContext.Default.Nothing, cancellationToken);
    }

    // ---- GUI conversations (AcpMessages.cs) ----

    /// <summary>An attached GUI conversation changed. Raised on the receiving thread.</summary>
    public event Action<AcpUpdateMessage>? AcpUpdated;

    /// <summary>Starts receiving <see cref="AcpUpdated"/> for a GUI conversation; returns how it is now.</summary>
    public Task<AcpSnapshotMessage> AttachConversationAsync(string itemId, CancellationToken cancellationToken = default) =>
        AttachConversationAsync(itemId, tunnelProvider: null, reconnect: false, cancellationToken);

    /// <summary>Starts receiving <see cref="AcpUpdated"/> for a GUI conversation, optionally restoring/refreshing a tunneled local provider.</summary>
    public Task<AcpSnapshotMessage> AttachConversationAsync(string itemId, LlmTunnelProviderMessage? tunnelProvider, CancellationToken cancellationToken = default) =>
        AttachConversationAsync(itemId, tunnelProvider, reconnect: false, cancellationToken);

    /// <summary>
    /// Starts receiving <see cref="AcpUpdated"/> for a GUI conversation, optionally restoring/refreshing a tunneled
    /// local provider and requesting the host to reconnect an errored/disconnected/auth-required ACP session.
    /// </summary>
    public Task<AcpSnapshotMessage> AttachConversationAsync(string itemId, LlmTunnelProviderMessage? tunnelProvider, bool reconnect, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.AcpAttach, new AcpAttachMessage { ItemId = itemId, TunnelProvider = tunnelProvider, Reconnect = reconnect }, RemoteJsonContext.Default.AcpAttachMessage, RemoteJsonContext.Default.AcpSnapshotMessage, cancellationToken);

    /// <summary>Reads entries before a cursor without replacing the live conversation subscription.</summary>
    public Task<AcpHistoryMessage> ReadConversationHistoryAsync(string itemId, string? beforeId, int limit = AcpLimits.SnapshotEntries,
        CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.AcpHistory, new AcpHistoryRequestMessage { ItemId = itemId, BeforeId = beforeId, Limit = limit },
            RemoteJsonContext.Default.AcpHistoryRequestMessage, RemoteJsonContext.Default.AcpHistoryMessage, cancellationToken);

    public Task DetachConversationAsync(string itemId, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.AcpDetach, new AcpRefMessage { ItemId = itemId }, RemoteJsonContext.Default.AcpRefMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    public Task SendPromptAsync(string itemId, string text, IReadOnlyList<string>? attachments = null, CancellationToken cancellationToken = default) =>
        SendPromptAsync(itemId, text, attachments, mentions: null, immediate: false, cancellationToken);

    /// <summary>Sends a prompt with inline @mentions (<see cref="RemoteMethods.CapabilityAcpMentions"/>).</summary>
    public Task SendPromptAsync(string itemId, string text, IReadOnlyList<string>? attachments, IReadOnlyList<AcpMentionMessage>? mentions,
        CancellationToken cancellationToken = default) =>
        SendPromptAsync(itemId, text, attachments, mentions, immediate: false, cancellationToken);

    /// <summary>Sends a prompt with optional inline @mentions and immediate-interrupt delivery.</summary>
    public Task SendPromptAsync(string itemId, string text, IReadOnlyList<string>? attachments, IReadOnlyList<AcpMentionMessage>? mentions,
        bool immediate, CancellationToken cancellationToken = default) =>
        SendPromptAsync(itemId, text, attachments, mentions, immediate, collabDeliveryId: null, cancellationToken);

    /// <summary>Sends a prompt with optional inline @mentions, immediate-interrupt delivery, and collaboration delivery identity.</summary>
    public Task SendPromptAsync(string itemId, string text, IReadOnlyList<string>? attachments, IReadOnlyList<AcpMentionMessage>? mentions,
        bool immediate, string? collabDeliveryId, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.AcpPrompt, new AcpPromptMessage
        {
            ItemId = itemId,
            Text = text,
            Attachments = attachments is { Count: > 0 } ? [.. attachments] : null,
            Mentions = mentions is { Count: > 0 } ? [.. mentions] : null,
            Immediate = immediate,
            CollabDeliveryId = string.IsNullOrWhiteSpace(collabDeliveryId) ? null : collabDeliveryId,
        }, RemoteJsonContext.Default.AcpPromptMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    /// <summary>Sessions and agents a prompt of the conversation may @-mention (<see cref="RemoteMethods.CapabilityAcpMentions"/>).</summary>
    public Task<AcpMentionTargetsMessage> ListMentionTargetsAsync(string itemId, string query, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.AcpMentionTargets, new AcpMentionTargetsRequestMessage { ItemId = itemId, Query = query },
            RemoteJsonContext.Default.AcpMentionTargetsRequestMessage, RemoteJsonContext.Default.AcpMentionTargetsMessage, cancellationToken);

    public Task<AcpForkResponseMessage> ForkConversationAsync(string itemId, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.AcpFork, new AcpRefMessage { ItemId = itemId },
            RemoteJsonContext.Default.AcpRefMessage, RemoteJsonContext.Default.AcpForkResponseMessage, cancellationToken);

    public Task<AcpSessionListMessage> ListConversationSessionsAsync(string itemId, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.AcpSessionList, new AcpRefMessage { ItemId = itemId },
            RemoteJsonContext.Default.AcpRefMessage, RemoteJsonContext.Default.AcpSessionListMessage, cancellationToken);

    public Task LoadConversationSessionAsync(string itemId, string sessionId, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.AcpSessionLoad, new AcpSessionLoadRequestMessage { ItemId = itemId, SessionId = sessionId },
            RemoteJsonContext.Default.AcpSessionLoadRequestMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    public Task CancelTurnAsync(string itemId, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.AcpCancel, new AcpCancelMessage { ItemId = itemId }, RemoteJsonContext.Default.AcpCancelMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    /// <summary>
    /// Cancels a matching queued prompt or active turn on <paramref name="itemId"/> on hosts supporting
    /// <see cref="RemoteMethods.CapabilityAcpCollabCancel"/>.
    /// </summary>
    public Task CancelTurnAsync(
        string itemId,
        string? collabThreadId,
        string? collabTaskId,
        string? collabDeliveryId,
        CancellationToken cancellationToken = default) =>
        CallAsync(
            RemoteMethods.AcpCancel,
            new AcpCancelMessage
            {
                ItemId = itemId,
                CollabThreadId = string.IsNullOrWhiteSpace(collabThreadId) ? null : collabThreadId,
                CollabTaskId = string.IsNullOrWhiteSpace(collabTaskId) ? null : collabTaskId,
                CollabDeliveryId = string.IsNullOrWhiteSpace(collabDeliveryId) ? null : collabDeliveryId,
            },
            RemoteJsonContext.Default.AcpCancelMessage,
            RemoteJsonContext.Default.Nothing,
            cancellationToken);

    public Task RespondAsync(AcpRespondMessage answer, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.AcpRespond, answer, RemoteJsonContext.Default.AcpRespondMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    public Task SetConversationOptionAsync(string itemId, string kind, string value, CancellationToken cancellationToken = default) =>
        SetConversationOptionAsync(itemId, kind, value, configId: null, cancellationToken);

    public Task SetConversationOptionAsync(string itemId, string kind, string value, string? configId, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.AcpSetOption, new AcpSetOptionMessage { ItemId = itemId, Kind = kind, Value = value, ConfigId = configId },
            RemoteJsonContext.Default.AcpSetOptionMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    /// <summary>Switches the active agent inside a host GUI conversation (or discards/reverts a pending handoff).</summary>
    public Task SwitchConversationAgentAsync(
        string itemId,
        string? targetAgentId,
        bool carryContext = true,
        string action = AcpSwitchAgentActions.Switch,
        CancellationToken cancellationToken = default,
        bool applyBackend = false,
        string? targetBackendRef = null,
        string? targetModelId = null,
        string? targetEffortId = null) =>
        CallAsync(
            RemoteMethods.AcpSwitchAgent,
            new AcpSwitchAgentMessage
            {
                ItemId = itemId,
                Action = action,
                TargetAgentId = targetAgentId,
                CarryContext = carryContext,
                ApplyBackend = applyBackend,
                TargetBackendRef = targetBackendRef,
                TargetModelId = targetModelId,
                TargetEffortId = targetEffortId,
            },
            RemoteJsonContext.Default.AcpSwitchAgentMessage,
            RemoteJsonContext.Default.Nothing,
            cancellationToken);

    /// <summary>Manages queued follow-up prompts on the host (send now, move up/down, remove, or clear).</summary>
    public Task ManageQueueAsync(string itemId, string action, string? promptId = null, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.AcpQueueAction, new AcpQueueActionMessage { ItemId = itemId, Action = action, PromptId = promptId },
            RemoteJsonContext.Default.AcpQueueActionMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    // ---- files of the host's projects ----

    public async Task<string> ResolveAsync(string path, CancellationToken cancellationToken = default) =>
        (await CallAsync(RemoteMethods.FsResolve, new PathMessage { Path = path }, RemoteJsonContext.Default.PathMessage, RemoteJsonContext.Default.ResolvedMessage, cancellationToken).ConfigureAwait(false)).Path;

    public async Task<IReadOnlyList<FileEntryMessage>> ListFolderAsync(string directory, CancellationToken cancellationToken = default) =>
        (await CallAsync(RemoteMethods.FsList, new PathMessage { Path = directory }, RemoteJsonContext.Default.PathMessage, RemoteJsonContext.Default.FileListMessage, cancellationToken).ConfigureAwait(false)).Entries;

    public async Task<bool> ExistsAsync(string path, CancellationToken cancellationToken = default) =>
        (await CallAsync(RemoteMethods.FsExists, new PathMessage { Path = path }, RemoteJsonContext.Default.PathMessage, RemoteJsonContext.Default.ExistsMessage, cancellationToken).ConfigureAwait(false)).Exists;

    /// <summary>The whole file, read piece by piece (or as a binary stream when <see cref="SupportsFileStream"/>). Throws <see cref="InvalidDataException"/> when it has more than <paramref name="maxBytes"/> (nothing more is read then).</summary>
    public async Task<byte[]> ReadFileAsync(string path, long maxBytes, CancellationToken cancellationToken = default)
    {
        using var content = new MemoryStream();
        await DownloadFileAsync(path, content, maxBytes, progress: null, cancellationToken).ConfigureAwait(false);
        return content.ToArray();
    }

    /// <summary>
    /// Streams a remote file directly into <paramref name="destination"/> piece by piece (or as a pipelined binary stream
    /// when <see cref="SupportsFileStream"/>), reporting transfer progress from 0 to 1. Throws <see cref="InvalidDataException"/>
    /// (with <c>Data["size"]</c> set) when the file is larger than <paramref name="maxBytes"/>.
    /// </summary>
    public async Task<long> DownloadFileAsync(string path, Stream destination, long maxBytes, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (SupportsFileStream)
        {
            return await DownloadFileStreamAsync(path, destination, maxBytes, progress, cancellationToken).ConfigureAwait(false);
        }
        long written = 0;
        while (true)
        {
            var piece = await CallAsync(RemoteMethods.FsRead, new ReadFileMessage { Path = path, Offset = written, Length = RemoteMethods.FilePieceBytes },
                RemoteJsonContext.Default.ReadFileMessage, RemoteJsonContext.Default.FilePieceMessage, cancellationToken).ConfigureAwait(false);
            if (piece.Size > maxBytes) throw new InvalidDataException($"{piece.Size} bytes is more than the {maxBytes} bytes that are copied.") { Data = { ["size"] = piece.Size } };
            var bytes = Convert.FromBase64String(piece.Data);
            if (bytes.Length > 0)
            {
                if (written + bytes.Length > maxBytes) throw new InvalidDataException($"{written + bytes.Length} bytes is more than the {maxBytes} bytes that are copied.") { Data = { ["size"] = written + bytes.Length } };
                await destination.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                written += bytes.Length;
            }
            progress?.Report(piece.Size <= 0 ? 1 : Math.Clamp((double)written / piece.Size, 0, 1));
            if (bytes.Length == 0 || written >= piece.Size) return written;
        }
    }

    private async Task<long> DownloadFileStreamAsync(string path, Stream destination, long maxBytes, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var reader = new ClientStreamReader(this);
        var channel = AllocateStreamChannel();
        _streamReaders[channel] = reader;
        try
        {
            var ready = await CallAsync(RemoteMethods.FsReadStream, new ReadStreamMessage { Path = path, Channel = channel, MaxBytes = maxBytes },
                RemoteJsonContext.Default.ReadStreamMessage, RemoteJsonContext.Default.ReadStreamReadyMessage, cancellationToken).ConfigureAwait(false);
            if (ready.Size > maxBytes)
            {
                throw new InvalidDataException($"{ready.Size} bytes is more than the {maxBytes} bytes that are copied.") { Data = { ["size"] = ready.Size } };
            }
            return await reader.CopyToAsync(channel, destination, ready.Size, maxBytes, progress, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _streamReaders.TryRemove(channel, out _);
        }
    }

    /// <summary>Replaces a file's content, piece by piece (or via a pipelined binary stream when <see cref="SupportsFileStream"/>); the host swaps the file in when the last piece arrived.</summary>
    public async Task WriteFileAsync(string path, byte[] bytes, CancellationToken cancellationToken = default)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        await WriteFileAsync(path, stream, bytes.Length, bytesWritten: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Streams <paramref name="length"/> bytes from <paramref name="source"/> into <paramref name="path"/> on the host
    /// without buffering the entire file in memory. Uses the pipelined v2 binary stream when <see cref="SupportsFileStream"/>
    /// is available, otherwise falls back to chunked v1 <see cref="RemoteMethods.FsWrite"/> calls.
    /// </summary>
    public async Task WriteFileAsync(
        string path,
        Stream source,
        long length,
        IProgress<long>? bytesWritten = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (length < 0) throw new ArgumentOutOfRangeException(nameof(length), "File length cannot be negative.");
        if (SupportsFileStream)
        {
            await WriteFileStreamAsync(path, source, length, bytesWritten, cancellationToken).ConfigureAwait(false);
            return;
        }
        var upload = Guid.NewGuid().ToString("N");
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(RemoteMethods.FilePieceBytes);
        long sent = 0;
        try
        {
            if (length == 0)
            {
                await CallAsync(RemoteMethods.FsWrite, new WriteFileMessage { Path = path, Upload = upload, Data = "", Last = true },
                    RemoteJsonContext.Default.WriteFileMessage, RemoteJsonContext.Default.Nothing, cancellationToken).ConfigureAwait(false);
                bytesWritten?.Report(0);
                return;
            }
            while (sent < length)
            {
                var toRead = (int)Math.Min(RemoteMethods.FilePieceBytes, length - sent);
                var read = await ReadChunkAsync(source, buffer, toRead, cancellationToken).ConfigureAwait(false);
                if (read == 0) throw new IOException($"Unexpected end of source stream at {sent} of {length} bytes.");
                sent += read;
                var last = sent >= length;
                await CallAsync(RemoteMethods.FsWrite, new WriteFileMessage { Path = path, Upload = upload, Data = Convert.ToBase64String(buffer, 0, read), Last = last },
                    RemoteJsonContext.Default.WriteFileMessage, RemoteJsonContext.Default.Nothing, cancellationToken).ConfigureAwait(false);
                bytesWritten?.Report(sent);
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task WriteFileStreamAsync(string path, Stream source, long length, IProgress<long>? bytesWritten, CancellationToken cancellationToken)
    {
        var channel = AllocateStreamChannel();
        var window = new ClientStreamWindow();
        _streamWindows[channel] = window;
        var openSent = false;
        var streamOpened = false;
        var streamEnded = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            openSent = true;
            await CallAsync(RemoteMethods.FsWriteStream, new WriteStreamMessage { Path = path, Channel = channel, Size = length },
                RemoteJsonContext.Default.WriteStreamMessage, RemoteJsonContext.Default.Nothing, cancellationToken).ConfigureAwait(false);
            streamOpened = true;
            await PumpStreamFromSourceAsync(channel, source, length, window, bytesWritten, cancellationToken).ConfigureAwait(false);
            streamEnded = true;
            await CallAsync(RemoteMethods.FsWriteFinish, new ChannelMessage { Channel = channel },
                RemoteJsonContext.Default.ChannelMessage, RemoteJsonContext.Default.Nothing, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            if (streamOpened && !streamEnded && window.AbortedByHost)
            {
                try
                {
                    await CallAsync(RemoteMethods.FsWriteFinish, new ChannelMessage { Channel = channel },
                        RemoteJsonContext.Default.ChannelMessage, RemoteJsonContext.Default.Nothing, cancellationToken).ConfigureAwait(false);
                }
                catch (RemoteException re) when (re.Code != RemoteMethods.NotFound)
                {
                    throw;
                }
                catch
                {
                }
            }
            else if ((streamOpened && !streamEnded) || (openSent && !streamOpened && e is OperationCanceledException))
            {
                try { await _connection.SendDataAsync(FrameType.StreamEnd, channel, new byte[] { 1 }, CancellationToken.None).ConfigureAwait(false); }
                catch { }
            }
            throw;
        }
        finally
        {
            _streamWindows.TryRemove(channel, out _);
        }
    }

    private async Task PumpStreamFromSourceAsync(uint channel, Stream source, long length, ClientStreamWindow window, IProgress<long>? bytesWritten, CancellationToken cancellationToken)
    {
        if (length == 0)
        {
            await _connection.SendDataAsync(FrameType.StreamEnd, channel, new byte[] { 0 }, cancellationToken).ConfigureAwait(false);
            bytesWritten?.Report(0);
            return;
        }
        var chunkSize = Math.Clamp(_connection.MaxChunkBytes, 16 * 1024, RemoteMethods.FilePieceBytes);
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(chunkSize);
        long sent = 0;
        try
        {
            while (sent < length)
            {
                var toRead = (int)Math.Min(chunkSize, length - sent);
                var read = await ReadChunkAsync(source, buffer, toRead, cancellationToken).ConfigureAwait(false);
                if (read == 0) throw new IOException($"Unexpected end of source stream at {sent} of {length} bytes.");
                await window.WaitForCreditAsync((ulong)sent, read, cancellationToken).ConfigureAwait(false);
                await _connection.SendDataAsync(FrameType.StreamData, channel, buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                sent += read;
                bytesWritten?.Report(sent);
            }
            await _connection.SendDataAsync(FrameType.StreamEnd, channel, new byte[] { 0 }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task<int> ReadChunkAsync(Stream source, byte[] buffer, int maxBytes, CancellationToken cancellationToken)
    {
        var total = 0;
        while (total < maxBytes)
        {
            var read = await source.ReadAsync(buffer.AsMemory(total, maxBytes - total), cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
        }
        return total;
    }

    /// <summary>
    /// Hands the host a picture for a session, piece by piece, and returns where the host keeps it (its own temporary
    /// folder). <paramref name="progress"/> hears the share sent so far, from 0 to 1, after every piece.
    /// </summary>
    public async Task<string> UploadAsync(string itemId, string name, byte[] bytes, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        return await UploadAsync(itemId, name, stream, bytes.Length, progress, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Streams a session attachment from <paramref name="source"/> to the host without buffering the entire file in memory.
    /// </summary>
    public async Task<string> UploadAsync(
        string itemId,
        string name,
        Stream source,
        long length,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (length < 0) throw new ArgumentOutOfRangeException(nameof(length), "Attachment length cannot be negative.");
        if (length > RemoteMethods.UploadMaxBytes) throw new InvalidDataException($"{length} bytes is more than the {RemoteMethods.UploadMaxBytes} bytes a picture may have.");
        if (SupportsFileStream)
        {
            return await UploadStreamFromSourceAsync(itemId, name, source, length, progress, cancellationToken).ConfigureAwait(false);
        }
        var upload = Guid.NewGuid().ToString("N");
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(RemoteMethods.FilePieceBytes);
        long sent = 0;
        try
        {
            if (length == 0)
            {
                var emptyAnswer = await CallAsync(RemoteMethods.FsUpload,
                    new UploadMessage { ItemId = itemId, Upload = upload, Name = name, Data = "", Last = true },
                    RemoteJsonContext.Default.UploadMessage, RemoteJsonContext.Default.UploadedMessage, cancellationToken).ConfigureAwait(false);
                progress?.Report(1);
                return emptyAnswer.Path is { Length: > 0 } emptyPath ? emptyPath : throw new RemoteException(RemoteProtocol.InternalError, "The host did not say where it kept the picture.");
            }
            while (sent < length)
            {
                var toRead = (int)Math.Min(RemoteMethods.FilePieceBytes, length - sent);
                var read = await ReadChunkAsync(source, buffer, toRead, cancellationToken).ConfigureAwait(false);
                if (read == 0) throw new IOException($"Unexpected end of attachment stream at {sent} of {length} bytes.");
                sent += read;
                var last = sent >= length;
                var answer = await CallAsync(RemoteMethods.FsUpload,
                    new UploadMessage { ItemId = itemId, Upload = upload, Name = name, Data = Convert.ToBase64String(buffer, 0, read), Last = last },
                    RemoteJsonContext.Default.UploadMessage, RemoteJsonContext.Default.UploadedMessage, cancellationToken).ConfigureAwait(false);
                progress?.Report((double)sent / length);
                if (last) return answer.Path is { Length: > 0 } path ? path : throw new RemoteException(RemoteProtocol.InternalError, "The host did not say where it kept the picture.");
            }
            throw new IOException("The attachment stream ended before completion.");
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task<string> UploadStreamFromSourceAsync(
        string itemId,
        string name,
        Stream source,
        long length,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        var channel = AllocateStreamChannel();
        var window = new ClientStreamWindow();
        _streamWindows[channel] = window;
        var openSent = false;
        var streamOpened = false;
        var streamEnded = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            openSent = true;
            await CallAsync(RemoteMethods.FsUploadStream, new UploadStreamMessage { ItemId = itemId, Name = name, Channel = channel, Size = length },
                RemoteJsonContext.Default.UploadStreamMessage, RemoteJsonContext.Default.Nothing, cancellationToken).ConfigureAwait(false);
            streamOpened = true;
            var byteProgress = progress is null
                ? null
                : new Progress<long>(sent => progress.Report(length == 0 ? 1 : Math.Clamp((double)sent / length, 0, 1)));
            await PumpStreamFromSourceAsync(channel, source, length, window, byteProgress, cancellationToken).ConfigureAwait(false);
            streamEnded = true;
            var answer = await CallAsync(RemoteMethods.FsUploadFinish, new ChannelMessage { Channel = channel },
                RemoteJsonContext.Default.ChannelMessage, RemoteJsonContext.Default.UploadedMessage, cancellationToken).ConfigureAwait(false);
            return answer.Path is { Length: > 0 } path ? path : throw new RemoteException(RemoteProtocol.InternalError, "The host did not say where it kept the picture.");
        }
        catch (Exception e)
        {
            if (streamOpened && !streamEnded && window.AbortedByHost)
            {
                try
                {
                    await CallAsync(RemoteMethods.FsUploadFinish, new ChannelMessage { Channel = channel },
                        RemoteJsonContext.Default.ChannelMessage, RemoteJsonContext.Default.UploadedMessage, cancellationToken).ConfigureAwait(false);
                }
                catch (RemoteException re) when (re.Code != RemoteMethods.NotFound)
                {
                    throw;
                }
                catch
                {
                }
            }
            else if ((streamOpened && !streamEnded) || (openSent && !streamOpened && e is OperationCanceledException))
            {
                try { await _connection.SendDataAsync(FrameType.StreamEnd, channel, new byte[] { 1 }, CancellationToken.None).ConfigureAwait(false); }
                catch { }
            }
            throw;
        }
        finally
        {
            _streamWindows.TryRemove(channel, out _);
        }
    }

    private uint AllocateStreamChannel()
    {
        while (true)
        {
            var channel = (uint)Interlocked.Increment(ref _nextChannel);
            if (channel != 0 && !_terminals.ContainsKey(channel) && !_streamReaders.ContainsKey(channel) && !_streamWindows.ContainsKey(channel))
            {
                return channel;
            }
        }
    }

    private sealed class ClientStreamReader(RemoteHostClient owner)
    {
        private readonly Channel<(FrameType Type, byte[] Payload)> _frames = Channel.CreateUnbounded<(FrameType, byte[])>(new UnboundedChannelOptions { SingleReader = true });

        public void OnFrame(FrameType type, ReadOnlyMemory<byte> payload) => _frames.Writer.TryWrite((type, payload.ToArray()));

        public void OnConnectionLost() => _frames.Writer.TryComplete(new IOException("The connection to the host was lost."));

        public async Task<long> CopyToAsync(uint channel, Stream destination, long expectedSize, long maxBytes, IProgress<double>? progress, CancellationToken cancellationToken)
        {
            ulong consumed = 0;
            ulong acknowledged = 0;
            var nextReportAt = Math.Min(RemoteMethods.FilePieceBytes, Math.Max(1, expectedSize));
            await foreach (var (type, payload) in _frames.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                if (type == FrameType.StreamData)
                {
                    if ((long)consumed + payload.Length > maxBytes)
                    {
                        throw new InvalidDataException($"{(long)consumed + payload.Length} bytes is more than the {maxBytes} bytes that are copied.")
                        {
                            Data = { ["size"] = (long)consumed + payload.Length },
                        };
                    }
                    await destination.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
                    consumed += (ulong)payload.Length;
                    if (progress is not null && expectedSize > 0 && ((long)consumed >= nextReportAt || (long)consumed >= expectedSize))
                    {
                        progress.Report(Math.Clamp((double)consumed / expectedSize, 0, 1));
                        nextReportAt = (long)consumed + RemoteMethods.FilePieceBytes;
                    }
                    if (consumed - acknowledged >= RemoteMethods.StreamAckEveryBytes)
                    {
                        acknowledged = consumed;
                        var win = new byte[8];
                        BinaryPrimitives.WriteUInt64LittleEndian(win, acknowledged);
                        await owner._connection.SendDataAsync(FrameType.StreamWindow, channel, (ReadOnlyMemory<byte>)win, cancellationToken).ConfigureAwait(false);
                    }
                }
                else if (type == FrameType.StreamEnd)
                {
                    if (payload.Length > 0 && payload[0] != 0) throw new IOException("The host aborted the file stream.");
                    progress?.Report(1);
                    return (long)consumed;
                }
            }
            throw new IOException("The connection ended before the file stream completed.");
        }
    }

    private sealed class ClientStreamWindow
    {
        private readonly object _gate = new();
        private ulong _acknowledged;
        private TaskCompletionSource? _waiter;
        private string? _abortReason;
        private bool _abortedByHost;

        public bool AbortedByHost
        {
            get
            {
                lock (_gate) return _abortedByHost;
            }
        }

        public void Advance(ulong acknowledged)
        {
            TaskCompletionSource? wake = null;
            lock (_gate)
            {
                if (acknowledged > _acknowledged)
                {
                    _acknowledged = acknowledged;
                    wake = _waiter;
                    _waiter = null;
                }
            }
            wake?.TrySetResult();
        }

        public void Abort(string reason = "The connection to the host was lost.", bool byHost = false)
        {
            TaskCompletionSource? wake;
            lock (_gate)
            {
                if (_abortReason is not null) return;
                _abortReason = reason;
                _abortedByHost = byHost;
                wake = _waiter;
                _waiter = null;
            }
            wake?.TrySetException(new IOException(reason));
        }

        public async ValueTask WaitForCreditAsync(ulong sentSoFar, int nextBytes, CancellationToken cancellationToken)
        {
            while (true)
            {
                Task wait;
                lock (_gate)
                {
                    if (_abortReason is not null) throw new IOException(_abortReason);
                    if (sentSoFar + (ulong)nextBytes - _acknowledged <= RemoteMethods.StreamWindowBytes) return;
                    _waiter ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    wait = _waiter.Task;
                }
                await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public Task CreateFileAsync(string path, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.FsCreateFile, new PathMessage { Path = path }, RemoteJsonContext.Default.PathMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    public Task CreateDirectoryAsync(string path, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.FsCreateDirectory, new PathMessage { Path = path }, RemoteJsonContext.Default.PathMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    public Task RenameAsync(string path, string newPath, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.FsRename, new MoveMessage { Path = path, NewPath = newPath }, RemoteJsonContext.Default.MoveMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    public Task DeleteAsync(string path, bool isDirectory, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.FsDelete, new DeleteMessage { Path = path, IsDirectory = isDirectory }, RemoteJsonContext.Default.DeleteMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    /// <summary>Asks the host to report changes under a folder (<see cref="FolderChanged"/>) from now on.</summary>
    public Task WatchFolderAsync(string folder, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.FsWatch, new PathMessage { Path = folder }, RemoteJsonContext.Default.PathMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    public Task UnwatchFolderAsync(string folder, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.FsUnwatch, new PathMessage { Path = folder }, RemoteJsonContext.Default.PathMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    /// <summary>Lists folders (directories only) anywhere on the host for choosing a project folder.</summary>
    public Task<BrowseFolderResultMessage> BrowseFolderAsync(string? path = null, bool listRoots = false, bool fallbackToParent = false, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.FsBrowse, new BrowseFolderMessage { Path = path, ListRoots = listRoots, FallbackToParent = fallbackToParent },
            RemoteJsonContext.Default.BrowseFolderMessage, RemoteJsonContext.Default.BrowseFolderResultMessage, cancellationToken);

    /// <summary>Creates a new empty folder under <paramref name="parentPath"/> on the host and returns its full path.</summary>
    public async Task<string> BrowseCreateDirectoryAsync(string parentPath, string name, CancellationToken cancellationToken = default) =>
        (await CallAsync(RemoteMethods.FsBrowseCreateDirectory, new CreateBrowseFolderMessage { ParentPath = parentPath, Name = name },
            RemoteJsonContext.Default.CreateBrowseFolderMessage, RemoteJsonContext.Default.ResolvedMessage, cancellationToken).ConfigureAwait(false)).Path;

    /// <summary>A call of the host's git service; arguments and result are JSON the two apps agree on.</summary>
    public async Task<string> GitAsync(string method, string arguments, CancellationToken cancellationToken = default) =>
        (await CallAsync(RemoteMethods.GitCall, new CallMessage { Method = method, Arguments = arguments }, RemoteJsonContext.Default.CallMessage, RemoteJsonContext.Default.CallResultMessage, cancellationToken).ConfigureAwait(false)).Result;

    /// <summary>Collects a CPU/memory/disk/network/process telemetry snapshot from this remote host.</summary>
    public Task<SystemMetricsSnapshotMessage> GetSystemMetricsAsync(SystemMetricsRequestMessage request, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.SystemMetrics, request, RemoteJsonContext.Default.SystemMetricsRequestMessage, RemoteJsonContext.Default.SystemMetricsSnapshotMessage, cancellationToken);

    /// <summary>Sends a POSIX/termination signal to a process on this remote host.</summary>
    public async Task<bool> SignalProcessAsync(int pid, string signal, CancellationToken cancellationToken = default) =>
        (await CallAsync(RemoteMethods.SystemSignalProcess, new SignalProcessMessage { Pid = pid, Signal = signal }, RemoteJsonContext.Default.SignalProcessMessage, RemoteJsonContext.Default.SignalProcessResultMessage, cancellationToken).ConfigureAwait(false)).Ok;

    /// <summary>Runs an allowlisted executable on this remote host without a shell.</summary>
    public Task<RemoteProcessRunResultMessage> RunProcessAsync(RemoteProcessRunMessage request, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.ProcessRun, request, RemoteJsonContext.Default.RemoteProcessRunMessage, RemoteJsonContext.Default.RemoteProcessRunResultMessage, cancellationToken);

    public async Task<RemoteLspStream> StartLspAsync(
        string serverId,
        string executable,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        CancellationToken cancellationToken = default)
    {
        var channel = AllocateStreamChannel();
        var stream = new RemoteLspStream(this, channel);
        if (!_lspStreams.TryAdd(channel, stream))
        {
            throw new IOException("Could not allocate a remote LSP stream channel.");
        }
        try
        {
            var result = await CallAsync(
                RemoteMethods.LspStart,
                new LspStartMessage
                {
                    Channel = channel,
                    ServerId = serverId,
                    Executable = executable,
                    Arguments = [.. arguments],
                    WorkingDirectory = workingDirectory,
                },
                RemoteJsonContext.Default.LspStartMessage,
                RemoteJsonContext.Default.LspStartResultMessage,
                cancellationToken).ConfigureAwait(false);
            stream.AttachSession(result.SessionId, result.ExecutablePath);
            return stream;
        }
        catch
        {
            _lspStreams.TryRemove(channel, out _);
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal async ValueTask SendLspInputAsync(uint channel, ReadOnlyMemory<byte> data, CancellationToken cancellationToken) =>
        await _connection.SendDataAsync(FrameType.StreamData, channel, data, cancellationToken).ConfigureAwait(false);

    internal async Task CloseLspStreamAsync(uint channel, string? sessionId)
    {
        _lspStreams.TryRemove(channel, out _);
        try { await _connection.SendDataAsync(FrameType.StreamEnd, channel, new byte[] { 0 }).ConfigureAwait(false); }
        catch (Exception) { }
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            try
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await CallAsync(RemoteMethods.LspStop, new LspStopMessage { SessionId = sessionId }, RemoteJsonContext.Default.LspStopMessage, RemoteJsonContext.Default.Nothing, limit.Token).ConfigureAwait(false);
            }
            catch (Exception) { }
        }
    }

    // ---- Global ACP Inbox Approvals, Usage, SSH Tunnels & Remote Host Settings ----

    public async Task<IReadOnlyList<PendingApprovalMessage>> ListPendingApprovalsAsync(CancellationToken cancellationToken = default) =>
        (await CallAsync(RemoteMethods.AcpPendingApprovals, new Nothing(), RemoteJsonContext.Default.Nothing, RemoteJsonContext.Default.PendingApprovalListMessage, cancellationToken).ConfigureAwait(false)).Approvals;

    public Task<HostUsageSummaryMessage> GetUsageSummaryAsync(bool forceRefresh = false, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.UsageSummary, new UsageSummaryRequestMessage { ForceRefresh = forceRefresh }, RemoteJsonContext.Default.UsageSummaryRequestMessage, RemoteJsonContext.Default.HostUsageSummaryMessage, cancellationToken);

    public async Task<IReadOnlyList<SshHostMessage>> ListSshHostsAsync(CancellationToken cancellationToken = default) =>
        (await CallAsync(RemoteMethods.SshHostList, new Nothing(), RemoteJsonContext.Default.Nothing, RemoteJsonContext.Default.SshHostListMessage, cancellationToken).ConfigureAwait(false)).Hosts;

    public Task<SshHostTestResultMessage> TestSshHostAsync(string alias, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.SshHostTest, new SshHostTestRequestMessage { Alias = alias }, RemoteJsonContext.Default.SshHostTestRequestMessage, RemoteJsonContext.Default.SshHostTestResultMessage, cancellationToken);

    public async Task<IReadOnlyList<TunnelItemMessage>> ListTunnelsAsync(CancellationToken cancellationToken = default) =>
        (await CallAsync(RemoteMethods.TunnelList, new Nothing(), RemoteJsonContext.Default.Nothing, RemoteJsonContext.Default.TunnelListMessage, cancellationToken).ConfigureAwait(false)).Tunnels;

    public Task<TunnelItemMessage> CreateTunnelAsync(CreateTunnelMessage request, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.TunnelCreate, request, RemoteJsonContext.Default.CreateTunnelMessage, RemoteJsonContext.Default.TunnelItemMessage, cancellationToken);

    public Task<TunnelItemMessage> StartTunnelAsync(string projectId, string tunnelId, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.TunnelStart, new TunnelRefMessage { ProjectId = projectId, TunnelId = tunnelId }, RemoteJsonContext.Default.TunnelRefMessage, RemoteJsonContext.Default.TunnelItemMessage, cancellationToken);

    public Task<TunnelItemMessage> StopTunnelAsync(string projectId, string tunnelId, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.TunnelStop, new TunnelRefMessage { ProjectId = projectId, TunnelId = tunnelId }, RemoteJsonContext.Default.TunnelRefMessage, RemoteJsonContext.Default.TunnelItemMessage, cancellationToken);

    public async Task DeleteTunnelAsync(string projectId, string tunnelId, CancellationToken cancellationToken = default) =>
        await CallAsync(RemoteMethods.TunnelDelete, new TunnelRefMessage { ProjectId = projectId, TunnelId = tunnelId }, RemoteJsonContext.Default.TunnelRefMessage, RemoteJsonContext.Default.Nothing, cancellationToken).ConfigureAwait(false);

    public Task<HostSettingsSnapshotMessage> GetHostSettingsAsync(CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.HostSettingsGet, new Nothing(), RemoteJsonContext.Default.Nothing, RemoteJsonContext.Default.HostSettingsSnapshotMessage, cancellationToken);

    public Task<HostSettingsSnapshotMessage> UpdateHostSettingsAsync(UpdateHostSettingsMessage request, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.HostSettingsUpdate, request, RemoteJsonContext.Default.UpdateHostSettingsMessage, RemoteJsonContext.Default.HostSettingsSnapshotMessage, cancellationToken);

    public Task<CleanupRunResultMessage> RunWorkspaceCleanupAsync(CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.HostCleanupRun, new Nothing(), RemoteJsonContext.Default.Nothing, RemoteJsonContext.Default.CleanupRunResultMessage, cancellationToken);

    /// <summary>
    /// Streams a secret-free configuration backup archive (<paramref name="archivePath"/>) to the host and returns its
    /// connection-scoped upload id for <see cref="PreviewConfigImportAsync"/> and <see cref="ApplyConfigImportAsync"/>.
    /// </summary>
    public async Task<ConfigUploadFinishedMessage> UploadConfigSnapshotAsync(
        string archivePath,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        await using var file = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var size = file.Length;
        if (size <= 0 || size > RemoteMethods.ConfigSnapshotMaxBytes)
        {
            throw new InvalidDataException($"The configuration snapshot has {size} bytes; allowed range is 1 to {RemoteMethods.ConfigSnapshotMaxBytes} bytes.");
        }

        var channel = AllocateStreamChannel();
        var window = new ClientStreamWindow();
        _streamWindows[channel] = window;
        try
        {
            await CallAsync(RemoteMethods.HostConfigUploadStream, new ConfigUploadStreamMessage { Channel = channel, Size = size },
                RemoteJsonContext.Default.ConfigUploadStreamMessage, RemoteJsonContext.Default.Nothing, cancellationToken).ConfigureAwait(false);
            var chunkSize = Math.Clamp(_connection.MaxChunkBytes, 16 * 1024, RemoteMethods.FilePieceBytes);
            var buffer = new byte[chunkSize];
            long offset = 0;
            while (offset < size)
            {
                var read = await file.ReadAsync(buffer.AsMemory(0, (int)Math.Min(chunkSize, size - offset)), cancellationToken).ConfigureAwait(false);
                if (read == 0) throw new IOException("The configuration snapshot file ended early.");
                await window.WaitForCreditAsync((ulong)offset, read, cancellationToken).ConfigureAwait(false);
                await _connection.SendDataAsync(FrameType.StreamData, channel, buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                offset += read;
                progress?.Report((double)offset / size);
            }
            await _connection.SendDataAsync(FrameType.StreamEnd, channel, new byte[] { 0 }, cancellationToken).ConfigureAwait(false);
            var finished = await CallAsync(RemoteMethods.HostConfigUploadFinish, new ChannelMessage { Channel = channel },
                RemoteJsonContext.Default.ChannelMessage, RemoteJsonContext.Default.ConfigUploadFinishedMessage, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(finished.UploadId))
            {
                throw new RemoteException(RemoteProtocol.InternalError, "The host did not return an upload id for the configuration snapshot.");
            }
            return finished;
        }
        finally
        {
            _streamWindows.TryRemove(channel, out _);
        }
    }

    public Task<ConfigPreviewResponseMessage> PreviewConfigImportAsync(string uploadId, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.HostConfigPreviewImport, new ConfigPreviewRequestMessage { UploadId = uploadId },
            RemoteJsonContext.Default.ConfigPreviewRequestMessage, RemoteJsonContext.Default.ConfigPreviewResponseMessage, cancellationToken);

    public Task<ConfigApplyResponseMessage> ApplyConfigImportAsync(ConfigApplyRequestMessage request, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.HostConfigApply, request,
            RemoteJsonContext.Default.ConfigApplyRequestMessage, RemoteJsonContext.Default.ConfigApplyResponseMessage, cancellationToken);

    /// <summary>
    /// The terminal of an item on the host, as what a terminal control starts with. Each start attaches to the session
    /// (the launch spec is ignored: the host runs the program); a start after the program ended restarts it there.
    /// </summary>
    public ITerminalConnectionFactory OpenTerminal(
        string itemId,
        bool supportsClipboardWrite = false,
        Func<LlmTunnelProviderMessage?>? tunnelProviderFactory = null) =>
        new TerminalFactory(this, itemId, claimSize: true, supportsClipboardWrite, null, tunnelProviderFactory);

    /// <summary>
    /// A terminal of the host to look at without taking its size (a phone, design/12 §6.5): it is shown at the size it
    /// has, until this view claims the size, or someone types into it here.
    /// </summary>
    public RemoteTerminalView ViewTerminal(string itemId, bool supportsClipboardWrite = false) => new(this, itemId, supportsClipboardWrite);

    public ValueTask DisposeAsync() => _connection.DisposeAsync();

    internal Task<TResult> CallAsync<TParams, TResult>(string method, TParams parameters,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TParams> parametersType, System.Text.Json.Serialization.Metadata.JsonTypeInfo<TResult> resultType,
        CancellationToken cancellationToken = default) =>
        _connection.RequestAsync(method, parameters, parametersType, resultType, cancellationToken);

    internal ValueTask SendDataAsync(FrameType type, uint channel, ReadOnlySpan<byte> payload) => _connection.SendDataAsync(type, channel, payload);

    internal ValueTask SendDataAsync(FrameType type, uint channel, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default) =>
        _connection.SendDataAsync(type, channel, payload, cancellationToken);

    internal uint Register(RemoteTerminalConnection terminal)
    {
        while (true)
        {
            var channel = (uint)Interlocked.Increment(ref _nextChannel);
            if (channel != 0 && _terminals.TryAdd(channel, terminal)) return channel;
        }
    }

    internal void Unregister(uint channel) => _terminals.TryRemove(channel, out _);

    internal sealed class TerminalFactory(
        RemoteHostClient client,
        string itemId,
        bool claimSize,
        bool supportsClipboardWrite,
        Action<RemoteTerminalConnection>? started,
        Func<LlmTunnelProviderMessage?>? tunnelProviderFactory = null) : ITerminalConnectionFactory
    {
        private RemoteTerminalConnection? _last;

        public RemoteTerminalConnection? Last => _last;

        public ITerminalConnection Start(Core.Terminals.LaunchSpec spec, int columns, int rows)
        {
            // The previous connection saw the program end: starting again means running it again on the host.
            var restart = _last is { ProgramExited: true };
            var connection = _last = new RemoteTerminalConnection(client, itemId, columns, rows, restart, claimSize, supportsClipboardWrite, tunnelProviderFactory);
            started?.Invoke(connection);
            return connection;
        }
    }
}

/// <summary>
/// One device's view of a terminal on a host, which starts out only looking: the terminal keeps the size another view
/// gave it. <see cref="Factory"/> is what the terminal control is started with.
/// </summary>
public sealed class RemoteTerminalView
{
    private readonly RemoteHostClient.TerminalFactory _factory;

    internal RemoteTerminalView(RemoteHostClient client, string itemId, bool supportsClipboardWrite = false) =>
        _factory = new RemoteHostClient.TerminalFactory(client, itemId, claimSize: false, supportsClipboardWrite, connection => connection.SizeChanged += (columns, rows, owns) => SizeChanged?.Invoke(columns, rows, owns));

    public ITerminalConnectionFactory Factory => _factory;
    /// <summary>True while this view decides the terminal's size.</summary>
    public bool OwnsSize => _factory.Last?.OwnsSize ?? false;
    /// <summary>The terminal's size on the host, and whether this view decides it. Raised on a background thread.</summary>
    public event Action<int, int, bool>? SizeChanged;

    /// <summary>Makes this view decide the size. Nothing happens before the terminal control started.</summary>
    public Task ClaimSizeAsync(int columns, int rows) => _factory.Last?.ClaimSizeAsync(columns, rows) ?? Task.CompletedTask;

    /// <summary>Gives the size back to the view that had it before.</summary>
    public Task ReleaseSizeAsync() => _factory.Last?.ReleaseSizeAsync() ?? Task.CompletedTask;
}

/// <summary>Bidirectional stdio bridge to a language server running on a remote host over an encrypted binary channel.</summary>
public sealed class RemoteLspStream : IAsyncDisposable
{
    private readonly RemoteHostClient _client;
    private readonly uint _channel;
    private readonly Channel<byte[]> _incoming = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
    private string? _sessionId;
    private int _disposed;

    internal RemoteLspStream(RemoteHostClient client, uint channel)
    {
        _client = client;
        _channel = channel;
        Input = new InboundStream(_incoming.Reader);
        Output = new OutboundStream(this);
    }

    public string SessionId => _sessionId ?? "";
    public string ExecutablePath { get; private set; } = "";
    public Stream Input { get; }
    public Stream Output { get; }

    internal void AttachSession(string sessionId, string executablePath)
    {
        _sessionId = sessionId;
        ExecutablePath = executablePath;
    }

    internal void OnFrame(FrameType type, ReadOnlyMemory<byte> payload)
    {
        if (type == FrameType.StreamData)
        {
            if (!payload.IsEmpty) _incoming.Writer.TryWrite(payload.ToArray());
        }
        else if (type == FrameType.StreamEnd)
        {
            _incoming.Writer.TryComplete();
        }
    }

    internal void OnConnectionLost() => _incoming.Writer.TryComplete();

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _incoming.Writer.TryComplete();
        await _client.CloseLspStreamAsync(_channel, _sessionId).ConfigureAwait(false);
    }

    private sealed class InboundStream(ChannelReader<byte[]> reader) : Stream
    {
        private byte[]? _current;
        private int _offset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (true)
            {
                if (_current is not null && _offset < _current.Length)
                {
                    var take = Math.Min(buffer.Length, _current.Length - _offset);
                    _current.AsMemory(_offset, take).CopyTo(buffer);
                    _offset += take;
                    if (_offset >= _current.Length) _current = null;
                    return take;
                }
                if (!await reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false)) return 0;
                if (reader.TryRead(out var next) && next.Length > 0)
                {
                    _current = next;
                    _offset = 0;
                }
            }
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class OutboundStream(RemoteLspStream owner) : Stream
    {
        private const int BufferCapacity = 8 * 1024;
        private readonly byte[] _buffer = new byte[BufferCapacity];
        private readonly SemaphoreSlim _writeGate = new(1, 1);
        private int _buffered;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush() => FlushAsync(CancellationToken.None).GetAwaiter().GetResult();

        public override async Task FlushAsync(CancellationToken cancellationToken)
        {
            if (Volatile.Read(ref owner._disposed) != 0) return;
            await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await FlushLockedAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _writeGate.Release();
            }
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.IsEmpty || Volatile.Read(ref owner._disposed) != 0) return;
            await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref owner._disposed) != 0) return;

                var remaining = buffer;
                // Coalesce small writes (e.g. JSON-RPC Content-Length header + body) into a single encrypted frame.
                if (_buffered + remaining.Length <= _buffer.Length)
                {
                    remaining.Span.CopyTo(_buffer.AsSpan(_buffered));
                    _buffered += remaining.Length;
                    if (_buffered == _buffer.Length)
                    {
                        await FlushLockedAsync(cancellationToken).ConfigureAwait(false);
                    }
                    return;
                }

                if (_buffered > 0)
                {
                    var space = _buffer.Length - _buffered;
                    remaining[..space].Span.CopyTo(_buffer.AsSpan(_buffered));
                    _buffered = _buffer.Length;
                    remaining = remaining[space..];
                    await FlushLockedAsync(cancellationToken).ConfigureAwait(false);
                }

                var maxDirect = Math.Clamp(owner._client.Connection.MaxChunkBytes, 16 * 1024, RemoteMethods.FilePieceBytes);
                while (remaining.Length >= _buffer.Length)
                {
                    var chunk = Math.Min(remaining.Length, maxDirect);
                    await owner._client.SendLspInputAsync(owner._channel, remaining[..chunk], cancellationToken).ConfigureAwait(false);
                    remaining = remaining[chunk..];
                }

                if (!remaining.IsEmpty)
                {
                    remaining.Span.CopyTo(_buffer);
                    _buffered = remaining.Length;
                }
            }
            finally
            {
                _writeGate.Release();
            }
        }

        private async ValueTask FlushLockedAsync(CancellationToken cancellationToken)
        {
            if (_buffered == 0) return;
            var count = _buffered;
            _buffered = 0;
            if (Volatile.Read(ref owner._disposed) != 0) return;
            await owner._client.SendLspInputAsync(owner._channel, _buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
        }
    }
}
