using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Threading.Channels;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;

namespace Octopus.Remote.Host;

/// <summary>One connected device: answers its requests from the workspace and feeds it the terminals it attached.</summary>
internal sealed class HostConnection : IAsyncDisposable
{
    private readonly RemoteConnection _connection;
    private readonly IHostWorkspace _workspace;
    private readonly HelloMessage _hello;
    private readonly ConcurrentDictionary<uint, Subscriber> _subscribers = new();
    private readonly ConcurrentDictionary<uint, StreamSendWindow> _streamSenders = new();
    private readonly ConcurrentDictionary<uint, StreamWriteReceiver> _streamReceivers = new();
    // Per-connection scope prefix for client-supplied upload IDs so two connections can never collide.
    private readonly string _uploadScope = Guid.NewGuid().ToString("N");
    // In-flight v1 chunked writes (scopedUploadId -> path), aborted on disconnect so no .tmp files remain.
    private readonly ConcurrentDictionary<string, string> _activeV1Writes = new(StringComparer.Ordinal);
    // In-flight v1 session uploads (scopedUploadId), aborted on disconnect so no partial files remain.
    private readonly ConcurrentDictionary<string, byte> _activeV1Uploads = new(StringComparer.Ordinal);
    // Git bundles received on this connection, by upload id: files in the temporary folder, deleted once imported or when it closes.
    private readonly ConcurrentDictionary<string, string> _bundles = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<uint, (FileStream Stream, string Path)> _bundleWrites = new();
    // Selective config snapshot archives uploaded on this connection, cleaned up on apply, expiry, or disconnect.
    private static readonly TimeSpan ConfigUploadLifetime = TimeSpan.FromMinutes(10);
    private readonly ConcurrentDictionary<string, (string Path, DateTimeOffset ExpiresAt, long Size)> _configUploads = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<uint, (FileStream Stream, string Path)> _configUploadWrites = new();
    private readonly ConcurrentDictionary<string, IDisposable> _watches = new(StringComparer.Ordinal);
    // The GUI conversations the device looks at, by item id; guarded by itself.
    private readonly Dictionary<string, ConversationSubscriber> _conversations = new(StringComparer.Ordinal);
    // Highest sequence sent on this connection for each item, so re-attaching never rewinds past an in-flight update.
    private readonly Dictionary<string, long> _conversationSequences = new(StringComparer.Ordinal);
    private readonly Func<HostConnection, P2pHandshakeMessage, CancellationToken, Task<P2pHandshakeMessage>>? _onP2pHandshake;
    private readonly RemoteLlmLoopbackProxy? _llmProxy;
    private readonly HostTeamAuthenticator? _teamAuthenticator;
    private readonly TeamGatewayLoopbackProxy? _teamProxy;
    private readonly Action<string, string?>? _onPolicyHashObserved;
    private readonly TeamSessionCoordinator? _teamSessions;
    private readonly HostAuditCollector? _auditCollector;
    private readonly ConcurrentDictionary<string, IDisposable> _sessionPresenceSubs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, LspSession> _lspBySession = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<uint, LspSession> _lspByChannel = new();
    private readonly Action? _onUserInput;
    private readonly Lock _workspaceNotifyLock = new();
    private readonly Lock _ticketTimerLock = new();
    private Timer? _workspaceNotifyTimer;
    private Timer? _ticketExpiryTimer;
    private static readonly TimeSpan PreAuthDeadline = TimeSpan.FromSeconds(15);
    private bool _workspaceNotifyCooldown;
    private bool _workspaceNotifyPending;
    private volatile bool _released;
    private volatile HelloMessage? _theirs;
    private volatile bool _supportsAcpV2;
    private volatile TeamConnectionPrincipal? _principal;

    public HostConnection(
        RemoteConnection connection,
        IHostWorkspace workspace,
        HelloMessage hello,
        Func<HostConnection, P2pHandshakeMessage, CancellationToken, Task<P2pHandshakeMessage>>? onP2pHandshake = null,
        RemoteLlmLoopbackProxy? llmProxy = null,
        Action? onUserInput = null,
        HostTeamAuthenticator? teamAuthenticator = null,
        TeamGatewayLoopbackProxy? teamProxy = null,
        Action<string, string?>? onPolicyHashObserved = null,
        TeamSessionCoordinator? teamSessions = null,
        HostAuditCollector? auditCollector = null)
    {
        _connection = connection;
        _workspace = workspace;
        _hello = hello;
        _onP2pHandshake = onP2pHandshake;
        _llmProxy = llmProxy;
        _onUserInput = onUserInput;
        _teamAuthenticator = teamAuthenticator;
        _teamProxy = teamProxy;
        _onPolicyHashObserved = onPolicyHashObserved;
        _teamSessions = teamSessions;
        _auditCollector = auditCollector;
    }

    public RemoteConnection Connection => _connection;
    public DevicePublicKey Peer => _connection.Peer;
    public DeviceDescription PeerDescription => _connection.PeerDescription;
    public DateTimeOffset ConnectedAt { get; } = DateTimeOffset.UtcNow;
    public Task Completion => _connection.Completion;
    /// <summary>Verified team principal bound via <c>team/authenticate</c>, or null in personal mode / pre-auth.</summary>
    public TeamConnectionPrincipal? Principal => _principal;
    /// <summary>How many terminals the device has attached now.</summary>
    public int AttachedCount => _subscribers.Count;

    /// <summary>Best-effort cancels every ACP conversation attached by this connection (called on team member revocation).</summary>
    public async Task CancelAttachedConversationsAsync()
    {
        List<string> itemIds;
        lock (_conversations)
        {
            itemIds = [.. _conversations.Keys];
        }

        foreach (var itemId in itemIds)
        {
            try
            {
                await _workspace.CancelTurnAsync(new AcpCancelMessage { ItemId = itemId }).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort turn cancellation during revocation
            }
        }
    }

    public void Start()
    {
        var json = RemoteJsonContext.Default;
        if (_teamAuthenticator is not null)
        {
            _connection.RequestAuthorizer = AuthorizeTeamRequest;
            _connection.Handle(RemoteMethods.TeamAuthenticate, json.TeamAuthenticateMessage, json.TeamAuthenticateResultMessage,
                (request, ct) => AuthenticateTeamAsync(request, ct));
            _connection.Handle(RemoteMethods.TeamRefreshTicket, json.TeamAuthenticateMessage, json.TeamAuthenticateResultMessage,
                (request, ct) => AuthenticateTeamAsync(request, ct));
            _connection.Handle(RemoteMethods.TeamSessionMeta, json.TeamSessionRefMessage, json.TeamSessionMetaMessage,
                (request, _) => Task.FromResult(_teamSessions?.GetMeta(request.ItemId) ?? new TeamSessionMetaMessage { ItemId = request.ItemId }));
            _connection.Handle(RemoteMethods.TeamSessionShareUpdate, json.TeamSessionShareUpdateMessage, json.TeamSessionMetaMessage,
                (request, _) =>
                {
                    if (_teamSessions is null || _principal is not { } p)
                    {
                        throw new RemoteException(RemoteMethods.NotAllowed, "team_auth_required");
                    }
                    var (allowed, reason, snap) = _teamSessions.UpdateVisibility(request.ItemId, p, request.Visibility);
                    if (!allowed || snap is null)
                    {
                        throw new RemoteException(RemoteMethods.NotAllowed, reason ?? "session_share_denied");
                    }
                    _auditCollector?.Record(p, "session.share_updated", "medium", $"Visibility -> {snap.Visibility}", sessionId: request.ItemId);
                    return Task.FromResult(snap);
                });
            _connection.Handle(RemoteMethods.TeamSessionHandoffRequest, json.TeamSessionHandoffRequestMessage, json.TeamSessionMetaMessage,
                (request, _) =>
                {
                    if (_teamSessions is null || _principal is not { } p)
                    {
                        throw new RemoteException(RemoteMethods.NotAllowed, "team_auth_required");
                    }
                    var (allowed, reason, snap) = _teamSessions.RequestHandoff(request.ItemId, p, request.Reason, request.Force);
                    if (!allowed || snap is null)
                    {
                        throw new RemoteException(RemoteMethods.NotAllowed, reason ?? "handoff_denied");
                    }
                    _auditCollector?.Record(p, "session.handoff_requested", "medium", $"Handoff requested (force={request.Force})", sessionId: request.ItemId);
                    return Task.FromResult(snap);
                });
            _connection.Handle(RemoteMethods.TeamSessionHandoffRespond, json.TeamSessionHandoffRespondMessage, json.TeamSessionMetaMessage,
                (request, _) =>
                {
                    if (_teamSessions is null || _principal is not { } p)
                    {
                        throw new RemoteException(RemoteMethods.NotAllowed, "team_auth_required");
                    }
                    var (allowed, reason, snap) = _teamSessions.RespondHandoff(request.ItemId, p, request.RequesterAccountId, request.Approve);
                    if (!allowed || snap is null)
                    {
                        throw new RemoteException(RemoteMethods.NotAllowed, reason ?? "handoff_response_denied");
                    }
                    _auditCollector?.Record(p, "session.handoff", "medium", $"Handoff {(request.Approve ? "approved" : "denied")} for {request.RequesterAccountId}", sessionId: request.ItemId);
                    return Task.FromResult(snap);
                });
            lock (_ticketTimerLock)
            {
                if (!_released)
                {
                    _ticketExpiryTimer ??= new Timer(static state => ((HostConnection)state!).OnTicketTimerElapsed(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                    _ticketExpiryTimer.Change(PreAuthDeadline, Timeout.InfiniteTimeSpan);
                }
            }
        }

        RemoteHello.Answer(_connection, _hello, theirs =>
        {
            _theirs = theirs;
            _supportsAcpV2 = RemoteHello.Shared(_hello, theirs).Contains(RemoteMethods.CapabilityAcpV2);
        });
        _connection.Handle(RemoteMethods.HostInfo, json.Nothing, json.HostInfoMessage, (_, _) => Task.FromResult(_workspace.Info));
        _connection.Handle(RemoteMethods.ProjectList, json.Nothing, json.ProjectListMessage, async (_, _) =>
        {
            var projects = await _workspace.ListProjectsAsync().ConfigureAwait(false);
            var groups = await _workspace.ListProjectGroupsAsync().ConfigureAwait(false);
            var advertisesGroups = _hello.Capabilities.Contains(RemoteMethods.CapabilityProjectGroups);
            return new ProjectListMessage
            {
                Projects = [.. projects],
                Groups = advertisesGroups || groups.Count > 0 ? [.. groups] : null,
            };
        });
        _connection.Handle(RemoteMethods.ProjectCreate, json.CreateProjectMessage, json.ProjectMessage, (request, _) => _workspace.CreateProjectAsync(request));
        _connection.Handle(RemoteMethods.ProjectIcon, json.ProjectRefMessage, json.ProjectIconMessage,
            async (request, _) => await _workspace.GetProjectIconAsync(request.ProjectId).ConfigureAwait(false) ?? new ProjectIconMessage());
        _connection.Handle(RemoteMethods.ProjectSetGroup, json.SetProjectGroupMessage, json.Nothing, async (request, _) =>
        {
            await _workspace.SetProjectGroupAsync(request.ProjectId, request.GroupId).ConfigureAwait(false);
            return new Nothing();
        });
        _connection.Handle(RemoteMethods.ProjectGroupCreate, json.CreateProjectGroupMessage, json.ProjectGroupMessage,
            (request, _) => _workspace.CreateProjectGroupAsync(request));
        _connection.Handle(RemoteMethods.ProjectGroupUpdate, json.UpdateProjectGroupMessage, json.ProjectGroupMessage,
            (request, _) => _workspace.UpdateProjectGroupAsync(request));
        _connection.Handle(RemoteMethods.ProjectGroupDelete, json.ProjectGroupRefMessage, json.Nothing, async (request, _) =>
        {
            await _workspace.DeleteProjectGroupAsync(request.GroupId).ConfigureAwait(false);
            return new Nothing();
        });
        _connection.Handle(RemoteMethods.ItemList, json.ProjectRefMessage, json.ItemListMessage,
            async (request, _) => new ItemListMessage { Items = [.. await _workspace.ListItemsAsync(request.ProjectId).ConfigureAwait(false)] });
        _connection.Handle(RemoteMethods.ItemCreate, json.CreateItemMessage, json.ItemMessage, async (request, _) =>
        {
            TeamSessionProxyContext? teamProxyCtx = null;
            if (_teamProxy is not null && _principal is { } principal && request.Kind == ItemKinds.Agent)
            {
                // In team mode, isolate every agent session by (sessionId, accountId) via TeamGatewayLoopbackProxy
                // and never let client-supplied controller tunnels override the team inference attribution.
                request.TunnelProvider = null;
                var sessionId = "sess_" + Guid.NewGuid().ToString("N")[..12];
                var (grantToken, anthropicBaseUrl, openAiBaseUrl) = _teamProxy.RegisterSessionGrant(
                    sessionId,
                    principal.AccountId,
                    request.AgentId);
                teamProxyCtx = new TeamSessionProxyContext(
                    principal.TeamId,
                    principal.AccountId,
                    grantToken,
                    anthropicBaseUrl,
                    openAiBaseUrl);
            }
            else if (_teamAuthenticator is not null)
            {
                request.TunnelProvider = null;
            }
            else
            {
                PrepareTunnelProvider(request.TunnelProvider);
            }

            try
            {
                var created = await _workspace.CreateItemAsync(request, teamProxyCtx).ConfigureAwait(false);
                if (teamProxyCtx is not null && !string.IsNullOrWhiteSpace(created.Id))
                {
                    _teamProxy?.BindGrantToItem(created.Id, teamProxyCtx.GrantToken);
                }
                if (_teamAuthenticator is not null && _principal is { } ownerPrincipal && !string.IsNullOrWhiteSpace(created.Id))
                {
                    _teamSessions?.RegisterSession(created.Id, ownerPrincipal);
                    _auditCollector?.Record(ownerPrincipal, "session.started", "info", $"Started {request.Kind} session {created.Title}", sessionId: created.Id, agentId: request.AgentId, model: request.Model);
                }
                return created;
            }
            catch
            {
                if (teamProxyCtx is not null)
                {
                    _teamProxy?.RevokeGrant(teamProxyCtx.GrantToken);
                }
                throw;
            }
        });
        _connection.Handle(RemoteMethods.LlmProxyRebind, json.LlmProxyRebindMessage, json.Nothing, (request, _) =>
        {
            _llmProxy?.RebindGrants(_connection.Peer.DeviceId, _connection, request.GrantTokens);
            return Task.FromResult(new Nothing());
        });
        _connection.Handle(RemoteMethods.LlmProxyRevoke, json.LlmProxyRevokeMessage, json.Nothing, (request, _) =>
        {
            _llmProxy?.RevokeGrant(_connection.Peer.DeviceId, request.GrantToken);
            return Task.FromResult(new Nothing());
        });
        _connection.Handle(RemoteMethods.ItemRemove, json.ItemRefMessage, json.Nothing, async (request, _) =>
        {
            await _workspace.RemoveItemAsync(request.ItemId).ConfigureAwait(false);
            _teamProxy?.RevokeGrantForItem(request.ItemId);
            return new Nothing();
        });
        _connection.Handle(RemoteMethods.ItemRename, json.RenameItemMessage, json.Nothing, async (request, _) =>
        {
            await _workspace.RenameItemAsync(request.ItemId, request.Title).ConfigureAwait(false);
            return new Nothing();
        });
        _connection.Handle(RemoteMethods.WorkspaceOptions, json.WorkspaceOptionsRequestMessage, json.WorkspaceOptionsMessage,
            (request, _) => _workspace.GetWorkspaceOptionsAsync(request));
        _connection.Handle(RemoteMethods.WorkspaceRemove, json.RemoveWorkspaceMessage, json.RemoveWorkspaceResultMessage,
            (request, _) => _workspace.RemoveWorkspaceAsync(request));
        _connection.Handle(RemoteMethods.WorkspaceStatus, json.WorkspaceRefMessage, json.WorkspaceStatusMessage,
            (request, _) => _workspace.GetWorkspaceStatusAsync(request));
        _connection.Handle(RemoteMethods.RepoClone, json.RepoCloneMessage, json.ProjectMessage,
            (request, _) => _workspace.CloneRepositoryAsync(request));
        _connection.Handle(RemoteMethods.RepoHaveRefs, json.RepoRefsRequestMessage, json.RepoRefsMessage,
            (request, _) => _workspace.GetRepositoryRefsAsync(request));
        _connection.Handle(RemoteMethods.RepoBundleStream, json.RepoBundleStreamMessage, json.Nothing,
            (request, _) => StartBundleStreamAsync(request));
        _connection.Handle(RemoteMethods.RepoBundleFinish, json.ChannelMessage, json.RepoBundleUploadedMessage,
            (request, _) => FinishBundleStreamAsync(request.Channel));
        _connection.Handle(RemoteMethods.RepoImportBundle, json.RepoImportBundleMessage, json.RepoImportResultMessage,
            (request, _) => ImportBundleAsync(request));
        _connection.Handle(RemoteMethods.WorkspaceExport, json.WorkspaceExportRequestMessage, json.WorkspaceExportMessage,
            (request, _) => ExportWorkspaceAsync(request));
        _connection.Handle(RemoteMethods.WorkspaceMarkFetched, json.WorkspaceMarkFetchedMessage, json.Nothing,
            async (request, _) =>
            {
                await _workspace.MarkWorkspaceFetchedAsync(request).ConfigureAwait(false);
                return new Nothing();
            });
        _connection.Handle(RemoteMethods.WorkspaceFetchBack, json.WorkspaceFetchBackMessage, json.WorkspaceFetchBackResultMessage,
            (request, _) => _workspace.FetchBackWorkspaceAsync(request));
        _connection.Handle(RemoteMethods.RepoBundleRead, json.RepoBundleReadMessage, json.ReadStreamReadyMessage,
            (request, _) => StartBundleReadAsync(request));
        _connection.Handle(RemoteMethods.WorkspaceCreate, json.CreateWorkspaceMessage, json.WorkspaceMessage,
            (request, _) => _workspace.CreateWorkspaceAsync(request));
        _connection.Handle(RemoteMethods.AgentCatalog, json.AgentCatalogRequestMessage, json.AgentListMessage,
            async (request, ct) => new AgentListMessage { Agents = [.. await _workspace.ListAgentsAsync(request.Rescan, ct).ConfigureAwait(false)] });
        _connection.Handle(RemoteMethods.SessionAttach, json.AttachMessage, json.AttachedMessage, (request, _) => AttachAsync(request));
        _connection.Handle(RemoteMethods.SessionDetach, json.ChannelMessage, json.Nothing, (request, _) =>
        {
            if (_subscribers.TryRemove(request.Channel, out var subscriber)) subscriber.Dispose();
            return Task.FromResult(new Nothing());
        });
        _connection.Handle(RemoteMethods.SessionResize, json.ResizeMessage, json.ResizedMessage, (request, _) =>
        {
            if (!_subscribers.TryGetValue(request.Channel, out var subscriber)) throw new RemoteException(RemoteMethods.NotFound, "No terminal is attached on this channel.");
            var (applied, columns, rows) = subscriber.Attachment!.Resize(request.Columns, request.Rows, request.Claim);
            return Task.FromResult(new ResizedMessage { Applied = applied, Columns = columns, Rows = rows });
        });
        _connection.Handle(RemoteMethods.SessionRelease, json.ChannelMessage, json.ResizedMessage, (request, _) =>
        {
            if (!_subscribers.TryGetValue(request.Channel, out var subscriber)) throw new RemoteException(RemoteMethods.NotFound, "No terminal is attached on this channel.");
            var (columns, rows) = subscriber.Attachment!.ReleaseSize();
            return Task.FromResult(new ResizedMessage { Applied = false, Columns = columns, Rows = rows });
        });
        _connection.Handle(RemoteMethods.SessionRestart, json.RestartItemMessage, json.Nothing, async (request, _) =>
        {
            TeamSessionProxyContext? teamProxyCtx = null;
            var effectiveTunnel = _teamAuthenticator is not null ? null : request.TunnelProvider;
            if (_teamProxy is not null && _principal is { } principal)
            {
                effectiveTunnel = null;
                var (grantToken, anthropicBaseUrl, openAiBaseUrl) = _teamProxy.RegisterSessionGrant(
                    request.ItemId,
                    principal.AccountId);
                teamProxyCtx = new TeamSessionProxyContext(
                    principal.TeamId,
                    principal.AccountId,
                    grantToken,
                    anthropicBaseUrl,
                    openAiBaseUrl);
            }
            else
            {
                PrepareTunnelProvider(effectiveTunnel);
            }

            try
            {
                await _workspace.RestartAsync(request.ItemId, effectiveTunnel, teamProxyCtx).ConfigureAwait(false);
                if (teamProxyCtx is not null)
                {
                    _teamProxy?.BindGrantToItem(request.ItemId, teamProxyCtx.GrantToken);
                }
                return new Nothing();
            }
            catch
            {
                if (teamProxyCtx is not null)
                {
                    _teamProxy?.RevokeGrant(teamProxyCtx.GrantToken);
                }
                throw;
            }
        });
        RegisterFiles(json);
        RegisterConversations(json);
        RegisterBots(json);
        RegisterBotGroups(json);
        RegisterPlatform(json);
        _connection.Handle(RemoteMethods.SystemMetrics, json.SystemMetricsRequestMessage, json.SystemMetricsSnapshotMessage,
            (request, ct) => _workspace.GetSystemMetricsAsync(request, ct));
        _connection.Handle(RemoteMethods.SystemSignalProcess, json.SignalProcessMessage, json.SignalProcessResultMessage,
            async (request, ct) => new SignalProcessResultMessage { Ok = await _workspace.SignalProcessAsync(request, ct).ConfigureAwait(false) });
        _connection.Handle(RemoteMethods.ProcessRun, json.RemoteProcessRunMessage, json.RemoteProcessRunResultMessage,
            async (request, ct) =>
            {
                var result = await _workspace.RunProcessAsync(request, ct).ConfigureAwait(false);
                if (_teamAuthenticator is not null)
                {
                    _auditCollector?.Record(_principal, "shell.exec", "high", $"{request.Command} {string.Join(' ', request.Args)}".Trim(), outcome: result.ExitCode == 0 ? "ok" : "error");
                }
                return result;
            });
        _connection.Handle(RemoteMethods.LspStart, json.LspStartMessage, json.LspStartResultMessage, StartLspSessionAsync);
        _connection.Handle(RemoteMethods.LspStop, json.LspStopMessage, json.Nothing, StopLspSessionAsync);
        if (_onP2pHandshake is { } p2p)
        {
            _connection.Handle(RemoteMethods.TransportP2pHandshake, json.P2pHandshakeMessage, json.P2pHandshakeMessage,
                (request, ct) => p2p(this, request, ct));
        }
        _connection.DataReceived = OnData;
        _workspace.Changed += OnWorkspaceChanged;
        _workspace.AgentCatalogChanged += OnAgentCatalogChanged;
        _workspace.ItemChanged += OnItemChanged;
        _connection.Start();
        _ = _connection.Completion.ContinueWith(_ => Release(), TaskScheduler.Default);
    }

    public async ValueTask DisposeAsync()
    {
        Release();
        await _connection.DisposeAsync().ConfigureAwait(false);
    }

    private void Release()
    {
        lock (_ticketTimerLock)
        {
            _released = true;
            _ticketExpiryTimer?.Dispose();
            _ticketExpiryTimer = null;
        }
        _teamSessions?.LeaveAllSpectators(_uploadScope);
        foreach (var kv in _sessionPresenceSubs)
        {
            if (_sessionPresenceSubs.TryRemove(kv.Key, out var sub))
            {
                sub.Dispose();
            }
        }
        foreach (var kv in _lspBySession)
        {
            if (_lspBySession.TryRemove(kv.Key, out var lsp))
            {
                _lspByChannel.TryRemove(lsp.Channel, out _);
                _ = DisposeQuietlyAsync(lsp);
            }
        }
        lock (_workspaceNotifyLock)
        {
            _released = true;
            _workspaceNotifyCooldown = false;
            _workspaceNotifyPending = false;
            _workspaceNotifyTimer?.Dispose();
            _workspaceNotifyTimer = null;
        }
        _llmProxy?.OnConnectionClosed(_connection);
        _workspace.Changed -= OnWorkspaceChanged;
        _workspace.AgentCatalogChanged -= OnAgentCatalogChanged;
        _workspace.ItemChanged -= OnItemChanged;
        foreach (var channel in _subscribers.Keys)
        {
            if (_subscribers.TryRemove(channel, out var subscriber)) subscriber.Dispose();
        }
        foreach (var channel in _streamSenders.Keys)
        {
            if (_streamSenders.TryRemove(channel, out var sender)) sender.Abort();
        }
        foreach (var channel in _bundleWrites.Keys)
        {
            DropBundleWrite(channel);
        }
        foreach (var upload in _bundles.Keys)
        {
            if (_bundles.TryRemove(upload, out var file)) TryDelete(file);
        }
        foreach (var channel in _configUploadWrites.Keys)
        {
            DropConfigUploadWrite(channel);
        }
        foreach (var upload in _configUploads.Keys)
        {
            if (_configUploads.TryRemove(upload, out var entry)) TryDelete(entry.Path);
        }
        foreach (var channel in _streamReceivers.Keys)
        {
            if (_streamReceivers.TryRemove(channel, out var receiver)) receiver.Abort(notifyPeer: false);
        }
        foreach (var upload in _activeV1Writes.Keys)
        {
            if (_activeV1Writes.TryRemove(upload, out var path))
            {
                Forget(AbortV1WriteQuietlyAsync(path, upload));
            }
        }
        foreach (var upload in _activeV1Uploads.Keys)
        {
            if (_activeV1Uploads.TryRemove(upload, out _))
            {
                Forget(AbortUploadQuietlyAsync(upload));
            }
        }
        foreach (var project in _watches.Keys)
        {
            if (_watches.TryRemove(project, out var watch)) watch.Dispose();
        }
        List<ConversationSubscriber> conversations;
        lock (_conversations)
        {
            conversations = [.. _conversations.Values];
            _conversations.Clear();
        }
        foreach (var conversation in conversations) conversation.Dispose();
    }

    private static void Forget(Task task) => _ = task;

    private void RegisterFiles(RemoteJsonContext json)
    {
        _connection.Handle(RemoteMethods.FsResolve, json.PathMessage, json.ResolvedMessage,
            async (request, _) => new ResolvedMessage { Path = await _workspace.ResolveAsync(request.Path).ConfigureAwait(false) });
        _connection.Handle(RemoteMethods.FsList, json.PathMessage, json.FileListMessage,
            async (request, _) => new FileListMessage { Entries = [.. await _workspace.ListAsync(request.Path).ConfigureAwait(false)] });
        _connection.Handle(RemoteMethods.FsExists, json.PathMessage, json.ExistsMessage,
            async (request, _) => new ExistsMessage { Exists = await _workspace.ExistsAsync(request.Path).ConfigureAwait(false) });
        _connection.Handle(RemoteMethods.FsRead, json.ReadFileMessage, json.FilePieceMessage, async (request, _) =>
        {
            if (request.Offset < 0 || request.Length is < 0 or > RemoteMethods.FilePieceBytes) throw new RemoteException(RemoteProtocol.InvalidParams, "A piece is too large.");
            var (data, size) = await _workspace.ReadAsync(request.Path, request.Offset, request.Length).ConfigureAwait(false);
            return new FilePieceMessage { Size = size, Data = Convert.ToBase64String(data) };
        });
        _connection.Handle(RemoteMethods.FsWrite, json.WriteFileMessage, json.Nothing, async (request, ct) =>
        {
            _onUserInput?.Invoke();
            byte[] data;
            try { data = Convert.FromBase64String(request.Data); }
            catch (FormatException) { throw new RemoteException(RemoteProtocol.InvalidParams, "The data is not base64."); }
            if (data.Length > RemoteMethods.FilePieceBytes || request.Upload.Length is 0 or > 64) throw new RemoteException(RemoteProtocol.InvalidParams, "A piece is too large.");
            var scopedUpload = ScopeUploadId(request.Upload);
            var existingPath = _activeV1Writes.GetOrAdd(scopedUpload, request.Path);
            if (!string.Equals(existingPath, request.Path, StringComparison.Ordinal))
            {
                throw new RemoteException(RemoteProtocol.InvalidParams, "Upload path does not match active write.");
            }
            try
            {
                await _workspace.WriteAsync(request.Path, scopedUpload, data, request.Last).ConfigureAwait(false);
                if (request.Last)
                {
                    _activeV1Writes.TryRemove(scopedUpload, out _);
                    if (_teamAuthenticator is not null)
                    {
                        _auditCollector?.Record(_principal, "fs.write", "medium", $"Wrote file {request.Path}");
                    }
                }
            }
            catch
            {
                if (_activeV1Writes.TryRemove(scopedUpload, out var failedPath))
                {
                    await AbortV1WriteQuietlyAsync(failedPath, scopedUpload).ConfigureAwait(false);
                }
                throw;
            }
            return new Nothing();
        });
        _connection.Handle(RemoteMethods.FsUpload, json.UploadMessage, json.UploadedMessage, async (request, ct) =>
        {
            _ = ct;
            _onUserInput?.Invoke();
            byte[] data;
            try { data = Convert.FromBase64String(request.Data); }
            catch (FormatException) { throw new RemoteException(RemoteProtocol.InvalidParams, "The data is not base64."); }
            if (data.Length > RemoteMethods.FilePieceBytes || request.Upload.Length is 0 or > 64) throw new RemoteException(RemoteProtocol.InvalidParams, "A piece is too large.");
            var scopedUpload = ScopeUploadId(request.Upload);
            _activeV1Uploads.TryAdd(scopedUpload, 0);
            try
            {
                var path = await _workspace.UploadAsync(request.ItemId, scopedUpload, request.Name, data, request.Last).ConfigureAwait(false);
                if (request.Last) _activeV1Uploads.TryRemove(scopedUpload, out _);
                return new UploadedMessage { Path = path };
            }
            catch
            {
                if (_activeV1Uploads.TryRemove(scopedUpload, out _))
                {
                    await AbortUploadQuietlyAsync(scopedUpload).ConfigureAwait(false);
                }
                throw;
            }
        });
        _connection.Handle(RemoteMethods.FsCreateFile, json.PathMessage, json.Nothing, async (request, _) =>
        {
            _onUserInput?.Invoke();
            await _workspace.CreateFileAsync(request.Path).ConfigureAwait(false);
            return new Nothing();
        });
        _connection.Handle(RemoteMethods.FsCreateDirectory, json.PathMessage, json.Nothing, async (request, _) =>
        {
            _onUserInput?.Invoke();
            await _workspace.CreateDirectoryAsync(request.Path).ConfigureAwait(false);
            return new Nothing();
        });
        _connection.Handle(RemoteMethods.FsRename, json.MoveMessage, json.Nothing, async (request, _) =>
        {
            _onUserInput?.Invoke();
            await _workspace.RenameAsync(request.Path, request.NewPath).ConfigureAwait(false);
            return new Nothing();
        });
        _connection.Handle(RemoteMethods.FsDelete, json.DeleteMessage, json.Nothing, async (request, _) =>
        {
            _onUserInput?.Invoke();
            await _workspace.DeleteAsync(request.Path, request.IsDirectory).ConfigureAwait(false);
            return new Nothing();
        });
        _connection.Handle(RemoteMethods.FsWatch, json.PathMessage, json.Nothing, async (request, cancellation) =>
        {
            var folder = request.Path;
            if (!_watches.ContainsKey(folder))
            {
                var throttle = new FsWatchThrottle(paths => Forget(NotifyAsync(
                    RemoteMethods.FsChanged,
                    new PathMessage { Path = folder, ChangedPaths = paths },
                    RemoteJsonContext.Default.PathMessage)));
                try
                {
                    var watch = await _workspace.WatchAsync(folder, throttle.Report).ConfigureAwait(false);
                    var registration = new CompositeDisposable(watch, throttle);
                    if (!_watches.TryAdd(folder, registration)) registration.Dispose();
                }
                catch
                {
                    throttle.Dispose();
                    throw;
                }
            }
            return new Nothing();
        });
        _connection.Handle(RemoteMethods.FsUnwatch, json.PathMessage, json.Nothing, (request, _) =>
        {
            if (_watches.TryRemove(request.Path, out var watch)) watch.Dispose();
            return Task.FromResult(new Nothing());
        });
        _connection.Handle(RemoteMethods.FsBrowse, json.BrowseFolderMessage, json.BrowseFolderResultMessage,
            (request, _) => _workspace.BrowseFolderAsync(request));
        _connection.Handle(RemoteMethods.FsBrowseCreateDirectory, json.CreateBrowseFolderMessage, json.ResolvedMessage,
            async (request, _) => new ResolvedMessage { Path = await _workspace.BrowseCreateDirectoryAsync(request).ConfigureAwait(false) });
        _connection.Handle(RemoteMethods.GitCall, json.CallMessage, json.CallResultMessage, async (request, _) =>
        {
            if (_teamAuthenticator is not null)
            {
                var (allowed, reason) = HostRpcAccessPolicy.CheckGitCall(_principal, request.Method);
                if (!allowed)
                {
                    throw new RemoteException(RemoteMethods.NotAllowed, reason ?? "git_call_denied");
                }
            }
            return new CallResultMessage { Result = await _workspace.GitAsync(request.Method, request.Arguments).ConfigureAwait(false) };
        });
        _connection.Handle(RemoteMethods.FsReadStream, json.ReadStreamMessage, json.ReadStreamReadyMessage,
            (request, ct) => StartReadStreamAsync(request, ct));
        _connection.Handle(RemoteMethods.FsWriteStream, json.WriteStreamMessage, json.Nothing, (request, _) => StartWriteStreamAsync(request));
        _connection.Handle(RemoteMethods.FsWriteFinish, json.ChannelMessage, json.Nothing, (request, _) => FinishWriteStreamAsync(request.Channel));
        _connection.Handle(RemoteMethods.FsUploadStream, json.UploadStreamMessage, json.Nothing, (request, _) => StartUploadStreamAsync(request));
        _connection.Handle(RemoteMethods.FsUploadFinish, json.ChannelMessage, json.UploadedMessage, (request, _) => FinishUploadStreamAsync(request.Channel));
    }

    private void RegisterConversations(RemoteJsonContext json)
    {
        _connection.Handle(RemoteMethods.AcpAttach, json.AcpAttachMessage, json.AcpSnapshotMessage, (request, ct) =>
        {
            // In team mode, attaching viewers/co-operators must NEVER overwrite the session's LLM billing attribution.
            var effectiveTunnel = _teamAuthenticator is not null ? null : request.TunnelProvider;
            PrepareTunnelProvider(effectiveTunnel);
            if (_teamAuthenticator is not null && _teamSessions is not null && _principal is { } specPrincipal)
            {
                if (!_released && !_sessionPresenceSubs.ContainsKey(request.ItemId))
                {
                    var sub = _teamSessions.Subscribe(request.ItemId, meta =>
                    {
                        _ = NotifyAsync(RemoteMethods.TeamSessionPresence, meta, RemoteJsonContext.Default.TeamSessionMetaMessage);
                    });
                    if (_released || !_sessionPresenceSubs.TryAdd(request.ItemId, sub))
                    {
                        sub.Dispose();
                    }
                    else if (_released && _sessionPresenceSubs.TryRemove(request.ItemId, out var raced))
                    {
                        raced.Dispose();
                    }
                }
                _teamSessions.JoinSpectator(request.ItemId, _uploadScope, specPrincipal);
            }
            return AttachConversationAsync(request.ItemId, effectiveTunnel, request.Reconnect);
        });
        _connection.Handle(RemoteMethods.AcpHistory, json.AcpHistoryRequestMessage, json.AcpHistoryMessage,
            (request, _) => _workspace.ReadConversationHistoryAsync(request));
        _connection.Handle(RemoteMethods.AcpDetach, json.AcpRefMessage, json.Nothing, (request, _) =>
        {
            StopConversation(request.ItemId);
            if (_sessionPresenceSubs.TryRemove(request.ItemId, out var sub))
            {
                sub.Dispose();
            }
            _teamSessions?.LeaveSpectator(request.ItemId, _uploadScope);
            return Task.FromResult(new Nothing());
        });
        _connection.Handle(RemoteMethods.AcpPrompt, json.AcpPromptMessage, json.Nothing, async (request, _) =>
        {
            if (_teamAuthenticator is not null && _teamSessions is not null)
            {
                var (_, driverId, vis) = _teamSessions.GetOwnership(request.ItemId);
                var (allowed, reason) = HostRpcAccessPolicy.CheckSessionDriverWrite(_principal, driverId, vis);
                if (!allowed)
                {
                    _auditCollector?.Record(_principal, "security.rpc_denied", "critical", $"AcpPrompt blocked: {reason}", outcome: "denied", sessionId: request.ItemId);
                    throw new RemoteException(RemoteMethods.NotAllowed, reason ?? "session_driver_lease_required");
                }
            }
            _onUserInput?.Invoke();
            var peer = _connection.PeerDescription;
            var sender = new PromptSenderContext(_connection.Peer.DeviceId, peer.Name);
            await _workspace.PromptAsync(request, sender).ConfigureAwait(false);
            return new Nothing();
        });
        _connection.Handle(RemoteMethods.AcpCancel, json.AcpCancelMessage, json.Nothing, async (request, _) =>
        {
            if (_teamAuthenticator is not null && _teamSessions is not null)
            {
                var (_, driverId, vis) = _teamSessions.GetOwnership(request.ItemId);
                var (allowed, reason) = HostRpcAccessPolicy.CheckSessionDriverWrite(_principal, driverId, vis);
                if (!allowed)
                {
                    throw new RemoteException(RemoteMethods.NotAllowed, reason ?? "session_driver_lease_required");
                }
            }
            await _workspace.CancelTurnAsync(request).ConfigureAwait(false);
            return new Nothing();
        });
        _connection.Handle(RemoteMethods.AcpRespond, json.AcpRespondMessage, json.Nothing, async (request, _) =>
        {
            if (_teamAuthenticator is not null)
            {
                var (ownerId, driverId, _) = _teamSessions?.GetOwnership(request.ItemId) ?? (null, null, null);
                var (allowed, reason, isTeamApproval) = HostRpcAccessPolicy.CheckSessionApproval(_principal, ownerId, driverId);
                if (!allowed)
                {
                    _auditCollector?.Record(_principal, "security.rpc_denied", "critical", $"AcpRespond blocked: {reason}", outcome: "denied", sessionId: request.ItemId);
                    throw new RemoteException(RemoteMethods.NotAllowed, reason ?? "session_approve_denied");
                }
                _auditCollector?.Record(
                    _principal,
                    string.IsNullOrWhiteSpace(request.OptionId) ? "tool.denied" : "tool.approved",
                    isTeamApproval ? "high" : "medium",
                    $"Approval {(isTeamApproval ? "team" : "own")} decision option={request.OptionId ?? "cancel"}",
                    sessionId: request.ItemId,
                    approverAccountId: _principal?.AccountId);
            }
            await _workspace.RespondAsync(request).ConfigureAwait(false);
            return new Nothing();
        });
        _connection.Handle(RemoteMethods.AcpSetOption, json.AcpSetOptionMessage, json.Nothing, async (request, _) =>
        {
            await _workspace.SetConversationOptionAsync(request).ConfigureAwait(false);
            return new Nothing();
        });
        _connection.Handle(RemoteMethods.AcpSwitchAgent, json.AcpSwitchAgentMessage, json.Nothing, async (request, _) =>
        {
            await _workspace.SwitchConversationAgentAsync(request).ConfigureAwait(false);
            return new Nothing();
        });
        _connection.Handle(RemoteMethods.AcpQueueAction, json.AcpQueueActionMessage, json.Nothing, async (request, _) =>
        {
            await _workspace.ManageQueueAsync(request).ConfigureAwait(false);
            return new Nothing();
        });
        _connection.Handle(RemoteMethods.AcpMentionTargets, json.AcpMentionTargetsRequestMessage, json.AcpMentionTargetsMessage,
            (request, _) => _workspace.ListMentionTargetsAsync(request));
        _connection.Handle(RemoteMethods.AcpFork, json.AcpRefMessage, json.AcpForkResponseMessage,
            (request, ct) => _workspace.ForkConversationAsync(request.ItemId, ct));
        _connection.Handle(RemoteMethods.AcpSessionList, json.AcpRefMessage, json.AcpSessionListMessage,
            (request, ct) => _workspace.ListConversationSessionsAsync(request.ItemId, ct));
        _connection.Handle(RemoteMethods.AcpSessionLoad, json.AcpSessionLoadRequestMessage, json.Nothing, async (request, ct) =>
        {
            await _workspace.LoadConversationSessionAsync(request, ct).ConfigureAwait(false);
            return new Nothing();
        });
    }

    private void RegisterBots(RemoteJsonContext json)
    {
        _connection.Handle(RemoteMethods.BotList, json.Nothing, json.BotListMessage,
            async (_, _) => new BotListMessage { Bots = [.. await _workspace.ListBotsAsync().ConfigureAwait(false)] });
        _connection.Handle(RemoteMethods.BotAvatar, json.BotRefMessage, json.ProjectIconMessage,
            (request, _) => _workspace.GetBotAvatarAsync(request.BotId));
        _connection.Handle(RemoteMethods.BotCreate, json.CreateBotMessage, json.BotMessage,
            (request, _) => _workspace.CreateBotAsync(request));
        _connection.Handle(RemoteMethods.BotImport, json.ImportBotMessage, json.BotMessage,
            (request, _) => _workspace.ImportBotAsync(request));
        _connection.Handle(RemoteMethods.BotDefaultModels, json.BotDefaultModelsRequest, json.BotDefaultModelsMessage,
            (request, ct) => _workspace.ListBotDefaultModelsAsync(request, ct));
        _connection.Handle(RemoteMethods.BotUpdate, json.UpdateBotMessage, json.BotMessage,
            (request, _) => _workspace.UpdateBotAsync(request));
        _connection.Handle(RemoteMethods.BotFileWrite, json.WriteBotFileMessage, json.Nothing, async (request, _) =>
        {
            await _workspace.WriteBotFileAsync(request).ConfigureAwait(false);
            return new Nothing();
        });
        _connection.Handle(RemoteMethods.BotDelete, json.BotRefMessage, json.Nothing, async (request, _) =>
        {
            await _workspace.DeleteBotAsync(request.BotId).ConfigureAwait(false);
            return new Nothing();
        });
        _connection.Handle(RemoteMethods.BotChatCreate, json.CreateBotChatMessage, json.BotChatMessage,
            (request, _) => _workspace.CreateBotChatAsync(request));
        _connection.Handle(RemoteMethods.BotChatOpen, json.BotChatRefMessage, json.BotChatMessage,
            (request, _) => _workspace.OpenBotChatAsync(request.BotId, request.ChatId));
        _connection.Handle(RemoteMethods.BotChatClose, json.BotChatRefMessage, json.Nothing, async (request, _) =>
        {
            await _workspace.CloseBotChatAsync(request.BotId, request.ChatId).ConfigureAwait(false);
            return new Nothing();
        });
        _connection.Handle(RemoteMethods.BotChatRename, json.RenameBotChatMessage, json.Nothing, async (request, _) =>
        {
            await _workspace.RenameBotChatAsync(request.BotId, request.ChatId, request.Title).ConfigureAwait(false);
            return new Nothing();
        });
        _connection.Handle(RemoteMethods.BotChatDelete, json.BotChatRefMessage, json.Nothing, async (request, _) =>
        {
            await _workspace.DeleteBotChatAsync(request.BotId, request.ChatId).ConfigureAwait(false);
            return new Nothing();
        });
        _connection.Handle(RemoteMethods.BotChatContinueInTerminal, json.BotContinueInTerminalMessage, json.BotChatMessage,
            (request, _) => _workspace.ContinueBotChatInTerminalAsync(request.BotId, request.ChatId));
        _connection.Handle(RemoteMethods.BotItemCreate, json.CreateBotItemMessage, json.BotWorkItemMessage,
            (request, _) => _workspace.CreateBotItemAsync(request));
        _connection.Handle(RemoteMethods.BotItemUpdate, json.UpdateBotItemMessage, json.BotWorkItemMessage,
            (request, _) => _workspace.UpdateBotItemAsync(request));
        _connection.Handle(RemoteMethods.BotItemDelete, json.DeleteBotItemMessage, json.Nothing, async (request, _) =>
        {
            await _workspace.DeleteBotItemAsync(request).ConfigureAwait(false);
            return new Nothing();
        });
        _connection.Handle(RemoteMethods.BotItemResolve, json.ResolveBotItemMessage, json.Nothing, async (request, _) =>
        {
            await _workspace.ResolveBotItemAsync(request).ConfigureAwait(false);
            return new Nothing();
        });
        _connection.Handle(RemoteMethods.BotConnectorConfigure, json.ConfigureBotConnectorMessage, json.BotMessage,
            (request, _) => _workspace.ConfigureBotConnectorAsync(request));
        _connection.Handle(RemoteMethods.BotConnectorToggle, json.ToggleBotConnectorMessage, json.Nothing, async (request, _) =>
        {
            await _workspace.ToggleBotConnectorAsync(request).ConfigureAwait(false);
            return new Nothing();
        });
        _connection.Handle(RemoteMethods.BotConnectorRemove, json.RemoveBotConnectorMessage, json.BotMessage,
            (request, _) => _workspace.RemoveBotConnectorAsync(request));
        _connection.Handle(RemoteMethods.BotConnectorProbe, json.ProbeBotConnectorMessage, json.ProbeBotConnectorResultMessage,
            (request, ct) => _workspace.ProbeBotConnectorAsync(request, ct));
        _connection.Handle(RemoteMethods.BotChannelProviders, json.Nothing, json.BotChannelProviderListMessage,
            (_, ct) => _workspace.ListBotChannelProvidersAsync(ct));
        _connection.Handle(RemoteMethods.BotChannelVerify, json.VerifyBotChannelMessage, json.VerifyBotChannelResultMessage,
            (request, ct) => _workspace.VerifyBotChannelAsync(request, ct));
        _connection.Handle(RemoteMethods.BotChannelQrStart, json.StartBotChannelQrMessage, json.BotChannelQrStartResultMessage,
            (request, ct) => _workspace.StartBotChannelQrAsync(request, ct));
        _connection.Handle(RemoteMethods.BotChannelQrPoll, json.PollBotChannelQrMessage, json.BotChannelQrPollResultMessage,
            (request, ct) => _workspace.PollBotChannelQrAsync(request, ct));
        _connection.Handle(RemoteMethods.BotChannelCreate, json.CreateBotChannelMessage, json.CreateBotChannelResultMessage,
            (request, ct) => _workspace.CreateBotChannelAsync(request, ct));
        _connection.Handle(RemoteMethods.BotChannelUpdate, json.UpdateBotChannelMessage, json.BotMessage,
            (request, ct) => _workspace.UpdateBotChannelAsync(request, ct));
        _connection.Handle(RemoteMethods.BotChannelReconnect, json.BotChannelRefMessage, json.Nothing, async (request, ct) =>
        {
            await _workspace.ReconnectBotChannelAsync(request, ct).ConfigureAwait(false);
            return new Nothing();
        });
        _connection.Handle(RemoteMethods.BotChannelRemove, json.BotChannelRefMessage, json.BotMessage,
            (request, ct) => _workspace.RemoveBotChannelAsync(request, ct));
        _connection.Handle(RemoteMethods.BotChannelPairingDecide, json.DecideBotChannelPairingMessage, json.BotMessage,
            (request, ct) => _workspace.DecideBotChannelPairingAsync(request, ct));
        _connection.Handle(RemoteMethods.BotChannelDetailGet, json.BotChannelRefMessage, json.BotChannelDetailMessage,
            (request, ct) => _workspace.GetBotChannelDetailAsync(request, ct));
    }

    private void RegisterBotGroups(RemoteJsonContext json)
    {
        _connection.Handle(RemoteMethods.BotGroupCandidates, json.Nothing, json.BotGroupCandidateListMessage,
            async (_, ct) => new BotGroupCandidateListMessage { Members = [.. await _workspace.ListBotGroupCandidatesAsync(ct).ConfigureAwait(false)] });
        _connection.Handle(RemoteMethods.BotGroupList, json.Nothing, json.BotGroupListMessage,
            async (_, _) => new BotGroupListMessage { Groups = [.. await _workspace.ListBotGroupsAsync().ConfigureAwait(false)] });
        _connection.Handle(RemoteMethods.BotGroupCreate, json.CreateBotGroupMessage, json.BotGroupMessageDto,
            (request, _) => _workspace.CreateBotGroupAsync(request));
        _connection.Handle(RemoteMethods.BotGroupUpdate, json.UpdateBotGroupMessage, json.BotGroupMessageDto,
            (request, _) => _workspace.UpdateBotGroupAsync(request));
        _connection.Handle(RemoteMethods.BotGroupDelete, json.BotGroupRefMessage, json.Nothing, async (request, _) =>
        {
            await _workspace.DeleteBotGroupAsync(request.GroupId).ConfigureAwait(false);
            return new Nothing();
        });
        _connection.Handle(RemoteMethods.BotGroupRead, json.BotGroupRoomReadRequestMessage, json.BotGroupRoomSnapshotMessage,
            (request, _) => _workspace.ReadBotGroupRoomAsync(request));
        _connection.Handle(RemoteMethods.BotGroupSend, json.BotGroupSendMessage, json.BotGroupEntryDto,
            (request, _) => _workspace.SendBotGroupMessageAsync(request));
        _connection.Handle(RemoteMethods.BotGroupStop, json.BotGroupStopMessage, json.Nothing, async (request, _) =>
        {
            await _workspace.StopBotGroupAsync(request).ConfigureAwait(false);
            return new Nothing();
        });
        _connection.Handle(RemoteMethods.BotGroupContinueHandoff, json.BotGroupContinueHandoffMessage, json.Nothing, async (request, _) =>
        {
            await _workspace.ContinueBotGroupHandoffAsync(request).ConfigureAwait(false);
            return new Nothing();
        });
        _connection.Handle(RemoteMethods.BotGroupThreadCreate, json.BotGroupRefMessage, json.BotGroupThreadDto,
            (request, _) => _workspace.CreateBotGroupThreadAsync(request.GroupId));
        _connection.Handle(RemoteMethods.BotGroupApprovalRespond, json.BotGroupApprovalRespondMessage, json.Nothing, async (request, _) =>
        {
            await _workspace.RespondBotGroupApprovalAsync(request).ConfigureAwait(false);
            return new Nothing();
        });
    }

    private void RegisterPlatform(RemoteJsonContext json)
    {
        _connection.Handle(RemoteMethods.AcpPendingApprovals, json.Nothing, json.PendingApprovalListMessage,
            async (_, _) => new PendingApprovalListMessage { Approvals = [.. await _workspace.ListPendingApprovalsAsync().ConfigureAwait(false)] });
        _connection.Handle(RemoteMethods.UsageSummary, json.UsageSummaryRequestMessage, json.HostUsageSummaryMessage,
            (request, ct) => _workspace.GetUsageSummaryAsync(request, ct));
        _connection.Handle(RemoteMethods.SshHostList, json.Nothing, json.SshHostListMessage,
            async (_, _) => new SshHostListMessage { Hosts = [.. await _workspace.ListSshHostsAsync().ConfigureAwait(false)] });
        _connection.Handle(RemoteMethods.SshHostTest, json.SshHostTestRequestMessage, json.SshHostTestResultMessage,
            (request, ct) => _workspace.TestSshHostAsync(request.Alias, ct));
        _connection.Handle(RemoteMethods.TunnelList, json.Nothing, json.TunnelListMessage,
            async (_, _) => new TunnelListMessage { Tunnels = [.. await _workspace.ListTunnelsAsync().ConfigureAwait(false)] });
        _connection.Handle(RemoteMethods.TunnelCreate, json.CreateTunnelMessage, json.TunnelItemMessage,
            (request, _) => _workspace.CreateTunnelAsync(request));
        _connection.Handle(RemoteMethods.TunnelStart, json.TunnelRefMessage, json.TunnelItemMessage,
            (request, _) => _workspace.StartTunnelAsync(request));
        _connection.Handle(RemoteMethods.TunnelStop, json.TunnelRefMessage, json.TunnelItemMessage,
            (request, _) => _workspace.StopTunnelAsync(request));
        _connection.Handle(RemoteMethods.TunnelDelete, json.TunnelRefMessage, json.Nothing, async (request, _) =>
        {
            await _workspace.DeleteTunnelAsync(request).ConfigureAwait(false);
            return new Nothing();
        });
        _connection.Handle(RemoteMethods.HostSettingsGet, json.Nothing, json.HostSettingsSnapshotMessage,
            (_, ct) => _workspace.GetHostSettingsAsync(ct));
        _connection.Handle(RemoteMethods.HostSettingsUpdate, json.UpdateHostSettingsMessage, json.HostSettingsSnapshotMessage,
            (request, ct) => _workspace.UpdateHostSettingsAsync(request, ct));
        _connection.Handle(RemoteMethods.HostCleanupRun, json.Nothing, json.CleanupRunResultMessage,
            (_, ct) => _workspace.RunWorkspaceCleanupAsync(ct));
        _connection.Handle(RemoteMethods.HostConfigUploadStream, json.ConfigUploadStreamMessage, json.Nothing,
            (request, _) => StartConfigUploadStreamAsync(request));
        _connection.Handle(RemoteMethods.HostConfigUploadFinish, json.ChannelMessage, json.ConfigUploadFinishedMessage,
            (request, _) => FinishConfigUploadStreamAsync(request.Channel));
        _connection.Handle(RemoteMethods.HostConfigPreviewImport, json.ConfigPreviewRequestMessage, json.ConfigPreviewResponseMessage,
            (request, ct) => PreviewConfigImportAsync(request, ct));
        _connection.Handle(RemoteMethods.HostConfigApply, json.ConfigApplyRequestMessage, json.ConfigApplyResponseMessage,
            (request, ct) => ApplyConfigImportAsync(request, ct));
    }

    private void PrepareTunnelProvider(LlmTunnelProviderMessage? tunnel)
    {
        if (tunnel is not null && !string.IsNullOrWhiteSpace(tunnel.GrantToken) && _llmProxy is not null)
        {
            tunnel.LoopbackBaseUrl = _llmProxy.RegisterGrant(tunnel.GrantToken, _connection.Peer.DeviceId, _connection);
        }
    }

    private async Task<AcpSnapshotMessage> AttachConversationAsync(string itemId, LlmTunnelProviderMessage? tunnelProvider = null, bool reconnect = false)
    {
        if (string.IsNullOrEmpty(itemId)) throw new RemoteException(RemoteProtocol.InvalidParams, "An item is needed.");
        // Attaching again replaces the earlier view (a device that saw a gap wants a fresh snapshot): the old one stops
        // first so that no update numbered past the new snapshot follows it.
        StopConversation(itemId);
        var subscriber = new ConversationSubscriber(this, itemId);
        IAcpAttachment attachment;
        try
        {
            attachment = await _workspace.AttachConversationAsync(itemId, subscriber.Updated, tunnelProvider, reconnect).ConfigureAwait(false);
        }
        catch
        {
            subscriber.Dispose();
            throw;
        }
        long floor;
        lock (_conversations)
        {
            _conversations.Remove(itemId, out var replaced);
            if (replaced is not null)
            {
                var last = replaced.DisposeAndGetLastSequence();
                RecordSequenceLocked(itemId, last);
            }
            floor = _conversationSequences.GetValueOrDefault(itemId);
            _conversations[itemId] = subscriber;
        }
        var snapshot = subscriber.Begin(attachment, floor);
        // The connection ended while the workspace was busy: nothing will let go of the view later.
        if (_connection.Completion.IsCompleted) StopConversation(itemId);
        return snapshot;
    }

    private void StopConversation(string itemId)
    {
        ConversationSubscriber? subscriber;
        lock (_conversations)
        {
            if (!_conversations.Remove(itemId, out subscriber)) return;
        }
        var last = subscriber.DisposeAndGetLastSequence();
        lock (_conversations) RecordSequenceLocked(itemId, last);
    }

    private void RecordSequenceLocked(string itemId, long sequence)
    {
        if (sequence > _conversationSequences.GetValueOrDefault(itemId)) _conversationSequences[itemId] = sequence;
    }

    /// <summary>True when both this host and the connected peer negotiated <see cref="RemoteMethods.CapabilityAcpV2"/>.</summary>
    private bool SupportsAcpV2 => _supportsAcpV2;

    /// <summary>
    /// What one attached GUI conversation sends to the device: the snapshot as the answer to <c>acp/attach</c>, then
    /// each change as an <c>acp/update</c> numbered one after the other. The workspace only queues here, from whatever
    /// thread it is on, and never waits for the network.
    /// </summary>
    private sealed class ConversationSubscriber(HostConnection owner, string itemId) : IDisposable
    {
        private readonly Channel<AcpUpdateMessage> _queue = Channel.CreateUnbounded<AcpUpdateMessage>(new UnboundedChannelOptions { SingleReader = true });
        private readonly object _gate = new();
        private IAcpAttachment? _attachment;
        private long _sequence;
        private bool _disposed;

        public void Updated(AcpUpdateMessage update) => _queue.Writer.TryWrite(update);

        /// <summary>The attachment exists: what was queued since goes out after the snapshot, numbered from it on.</summary>
        public AcpSnapshotMessage Begin(IAcpAttachment attachment, long sequenceFloor)
        {
            var raw = attachment.Snapshot;
            var supportsV2 = owner.SupportsAcpV2;
            long seq;
            bool disposed;
            lock (_gate)
            {
                _attachment = attachment;
                seq = Math.Max(raw.Sequence, sequenceFloor);
                _sequence = seq;
                disposed = _disposed;
            }
            var snapshot = AdaptSnapshotForPeer(raw, itemId, seq, supportsV2);
            if (disposed) attachment.Dispose();
            else _ = Task.Run(SendLoopAsync);
            return snapshot;
        }

        public void Dispose() => DisposeAndGetLastSequence();

        public long DisposeAndGetLastSequence()
        {
            IAcpAttachment? attachment;
            long last;
            lock (_gate)
            {
                last = _sequence;
                if (_disposed) return last;
                _disposed = true;
                attachment = _attachment;
            }
            _queue.Writer.TryComplete();
            attachment?.Dispose();
            return last;
        }

        private async Task SendLoopAsync()
        {
            try
            {
                var supportsV2 = owner.SupportsAcpV2;
                await foreach (var update in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
                {
                    long sequence;
                    lock (_gate)
                    {
                        if (_disposed) break;
                        sequence = ++_sequence;
                    }
                    var numbered = AdaptUpdateForPeer(update, itemId, sequence, supportsV2);
                    try
                    {
                        await owner._connection.NotifyAsync(RemoteMethods.AcpUpdate, numbered, RemoteJsonContext.Default.AcpUpdateMessage).ConfigureAwait(false);
                    }
                    catch (RemoteException e) when (e.Code == RemoteProtocol.MessageTooLarge)
                    {
                        // One update too large for the link is dropped; the ones after it still go.
                    }
                }
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException)
            {
                // The connection ended; its completion releases everything.
            }
        }

        private static AcpSnapshotMessage AdaptSnapshotForPeer(AcpSnapshotMessage raw, string itemId, long sequence, bool supportsV2) => new()
        {
            ItemId = itemId,
            ProtocolVersion = supportsV2 ? AcpProtocolVersions.V2 : AcpProtocolVersions.V1,
            Sequence = sequence,
            State = raw.State,
            StatusDetail = raw.StatusDetail,
            ErrorText = raw.ErrorText,
            AgentId = raw.AgentId,
            AgentName = raw.AgentName,
            SwitchableAgents = raw.SwitchableAgents,
            PendingHandoffBanner = raw.PendingHandoffBanner,
            Entries = supportsV2 ? raw.Entries : StripBlocks(raw.Entries),
            HasEarlier = raw.HasEarlier,
            QueuedCount = raw.QueuedCount,
            QueuedPrompts = raw.QueuedPrompts,
            Composer = raw.Composer,
            Tasks = raw.Tasks,
            Subagents = raw.Subagents,
        };

        private static AcpUpdateMessage AdaptUpdateForPeer(AcpUpdateMessage update, string itemId, long sequence, bool supportsV2)
        {
            if (supportsV2)
            {
                return new AcpUpdateMessage
                {
                    ItemId = itemId,
                    Sequence = sequence,
                    Upserts = update.Upserts,
                    BlockDeltas = update.BlockDeltas,
                    Removed = update.Removed,
                    State = update.State,
                    StatusDetail = update.StatusDetail,
                    ErrorText = update.ErrorText,
                    AgentId = update.AgentId,
                    AgentName = update.AgentName,
                    SwitchableAgents = update.SwitchableAgents,
                    PendingHandoffBanner = update.PendingHandoffBanner,
                    QueuedCount = update.QueuedCount,
                    QueuedPrompts = update.QueuedPrompts,
                    Composer = update.Composer,
                    Tasks = update.Tasks,
                    Subagents = update.Subagents,
                };
            }

            // 1.x peer downgrade: never send BlockDeltas or Blocks; promote any LegacyFallbackUpserts into full v1 Upserts.
            List<AcpEntryMessage> v1Upserts;
            if (update.LegacyFallbackUpserts is { Count: > 0 } fallbacks)
            {
                v1Upserts = [with(capacity: update.Upserts.Count + fallbacks.Count)];
                HashSet<string> seen = [with(StringComparer.Ordinal)];
                foreach (var entry in update.Upserts)
                {
                    if (seen.Add(entry.Id)) v1Upserts.Add(StripBlocks(entry));
                }
                foreach (var fallback in fallbacks)
                {
                    if (seen.Add(fallback.Id)) v1Upserts.Add(StripBlocks(fallback));
                }
            }
            else
            {
                v1Upserts = StripBlocks(update.Upserts);
            }

            return new AcpUpdateMessage
            {
                ItemId = itemId,
                Sequence = sequence,
                Upserts = v1Upserts,
                Removed = update.Removed,
                State = update.State,
                StatusDetail = update.StatusDetail,
                ErrorText = update.ErrorText,
                AgentId = update.AgentId,
                AgentName = update.AgentName,
                SwitchableAgents = update.SwitchableAgents,
                PendingHandoffBanner = update.PendingHandoffBanner,
                QueuedCount = update.QueuedCount,
                QueuedPrompts = update.QueuedPrompts,
                Composer = update.Composer,
                Tasks = update.Tasks,
                Subagents = update.Subagents,
            };
        }

        private static List<AcpEntryMessage> StripBlocks(List<AcpEntryMessage> entries)
        {
            if (entries.Count == 0) return entries;
            var hasAnyBlocks = false;
            for (var i = 0; i < entries.Count; i++)
            {
                if (entries[i].Blocks is not null)
                {
                    hasAnyBlocks = true;
                    break;
                }
            }
            if (!hasAnyBlocks) return entries;
            List<AcpEntryMessage> copy = [with(capacity: entries.Count)];
            for (var i = 0; i < entries.Count; i++) copy.Add(StripBlocks(entries[i]));
            return copy;
        }

        internal static AcpEntryMessage StripBlocks(AcpEntryMessage entry) => entry.Blocks is null ? entry : new AcpEntryMessage
        {
            Id = entry.Id,
            Kind = entry.Kind,
            AfterId = entry.AfterId,
            Text = entry.Text,
            Thought = entry.Thought,
            IsStreaming = entry.IsStreaming,
            ErrorText = entry.ErrorText,
            StopReason = entry.StopReason,
            StopKind = entry.StopKind,
            Duration = entry.Duration,
            Attachments = entry.Attachments,
            Tools = entry.Tools,
            Notes = entry.Notes,
            Plan = entry.Plan,
            Permission = entry.Permission,
            Question = entry.Question,
            Collab = entry.Collab,
            StructuredResult = entry.StructuredResult,
        };
    }

    private async Task<AttachedMessage> AttachAsync(AttachMessage request)
    {
        if (request.Channel == 0 || request.Columns < 2 || request.Rows < 1) throw new RemoteException(RemoteProtocol.InvalidParams, "A channel and a size are needed.");
        var subscriber = new Subscriber(this, request.Channel);
        if (!_subscribers.TryAdd(request.Channel, subscriber)) throw new RemoteException(RemoteProtocol.InvalidParams, "The channel is in use.");
        try
        {
            // In team mode, attaching viewers/co-operators must NEVER overwrite the session's LLM billing attribution.
            var effectiveTunnel = _teamAuthenticator is not null ? null : request.TunnelProvider;
            PrepareTunnelProvider(effectiveTunnel);
            // The library's own snapshot only between two builds of the same terminal library (design/12 §4.3).
            var native = request.Snapshot == SnapshotFormats.Native && _theirs?.TerminalBuild is { Length: > 0 } theirs && theirs == _hello.TerminalBuild;
            var attachment = await _workspace.AttachAsync(request.ItemId, request.Columns, request.Rows, native, request.ClaimSize, subscriber, request.ResumeFrom, request.SupportsClipboardWrite, effectiveTunnel).ConfigureAwait(false);
            var snapshotLength = attachment.SnapshotLength;
            var resumed = attachment.Resumed;
            subscriber.Begin(attachment);
            return new AttachedMessage
            {
                Channel = request.Channel,
                Position = attachment.Position,
                Snapshot = attachment.IsNative ? SnapshotFormats.Native : SnapshotFormats.Vt,
                SnapshotLength = snapshotLength,
                Resumed = resumed,
                Columns = attachment.Columns,
                Rows = attachment.Rows,
                Title = attachment.Title,
                IsRunning = attachment.IsRunning,
                ExitCode = attachment.ExitCode,
                OwnsSize = attachment.OwnsSize,
            };
        }
        catch
        {
            _subscribers.TryRemove(request.Channel, out _);
            subscriber.Dispose();
            throw;
        }
    }

    private void OnData(FrameHeader header, ReadOnlyMemory<byte> payload)
    {
        if (_teamAuthenticator is not null && _principal is null) return;
        if ((header.Channel & RemoteLlmLoopbackProxy.HostChannelBit) != 0)
        {
            _llmProxy?.OnFrame(header, payload);
            return;
        }
        switch (header.Type)
        {
            case FrameType.Input when _subscribers.TryGetValue(header.Channel, out var subscriber):
                if (_teamAuthenticator is not null && !HostRpcAccessPolicy.CanSendTerminalInput(_principal))
                {
                    break;
                }
                _onUserInput?.Invoke();
                subscriber.Attachment?.Input(payload.Span);
                break;
            case FrameType.Ack when payload.Length >= 8 && _subscribers.TryGetValue(header.Channel, out var subscriber):
                subscriber.Acknowledge(BinaryPrimitives.ReadUInt64LittleEndian(payload.Span));
                break;
            case FrameType.StreamWindow when payload.Length >= 8 && _streamSenders.TryGetValue(header.Channel, out var sender):
                sender.Advance(BinaryPrimitives.ReadUInt64LittleEndian(payload.Span));
                break;
            case FrameType.StreamData when _lspByChannel.TryGetValue(header.Channel, out var lsp):
                if (!lsp.EnqueueStdin(payload.ToArray()))
                {
                    if (_lspByChannel.TryRemove(header.Channel, out var overflowed))
                    {
                        _lspBySession.TryRemove(overflowed.SessionId, out _);
                        _ = DisposeQuietlyAsync(overflowed);
                        if (!_released) _ = SendLspEndAsync(header.Channel);
                    }
                }
                break;
            case FrameType.StreamEnd when _lspByChannel.TryRemove(header.Channel, out var endedLsp):
                _lspBySession.TryRemove(endedLsp.SessionId, out _);
                _ = DisposeQuietlyAsync(endedLsp);
                break;
            case FrameType.StreamData when _streamReceivers.TryGetValue(header.Channel, out var receiver):
                receiver.OnData(payload);
                break;
            case FrameType.StreamEnd when _streamReceivers.TryGetValue(header.Channel, out var receiver):
                var endStatus = payload.Length > 0 ? payload.Span[0] : (byte)0;
                receiver.OnEnd(endStatus);
                if (endStatus != 0)
                {
                    _streamReceivers.TryRemove(header.Channel, out _);
                    receiver.ObserveAbort();
                }
                break;
        }
    }

    private async Task<ReadStreamReadyMessage> StartReadStreamAsync(ReadStreamMessage request, CancellationToken cancellationToken)
    {
        if (request.Channel == 0) throw new RemoteException(RemoteProtocol.InvalidParams, "A stream channel is needed.");
        var window = new StreamSendWindow();
        if (!_streamSenders.TryAdd(request.Channel, window)) throw new RemoteException(RemoteProtocol.InvalidParams, "The channel is in use.");
        Stream? openedStream = null;
        try
        {
            long size;
            var opened = await _workspace.OpenReadStreamAsync(request.Path, cancellationToken).ConfigureAwait(false);
            if (opened is { } streamInfo)
            {
                openedStream = streamInfo.Stream;
                size = streamInfo.Size;
            }
            else
            {
                var (firstChunk, fileSize) = await _workspace.ReadAsync(request.Path, 0, 0).ConfigureAwait(false);
                _ = firstChunk;
                size = fileSize;
            }
            if (request.MaxBytes > 0 && size > request.MaxBytes)
            {
                if (openedStream is not null)
                {
                    await openedStream.DisposeAsync().ConfigureAwait(false);
                    openedStream = null;
                }
                _streamSenders.TryRemove(request.Channel, out _);
                return new ReadStreamReadyMessage { Size = size };
            }
            var streamForPump = openedStream;
            openedStream = null;
            _ = Task.Run(() => PumpReadStreamAsync(request.Path, request.Channel, size, window, streamForPump));
            return new ReadStreamReadyMessage { Size = size };
        }
        catch
        {
            if (openedStream is not null)
            {
                await openedStream.DisposeAsync().ConfigureAwait(false);
            }
            _streamSenders.TryRemove(request.Channel, out _);
            throw;
        }
    }

    private async Task PumpReadStreamAsync(string path, uint channel, long size, StreamSendWindow window, Stream? openedStream)
    {
        try
        {
            var chunkSize = Math.Clamp(_connection.MaxChunkBytes, 16 * 1024, RemoteMethods.FilePieceBytes);
            var offset = 0L;
            if (openedStream is not null)
            {
                await using var stream = openedStream;
                var buffer = ArrayPool<byte>.Shared.Rent(chunkSize);
                try
                {
                    while (offset < size && !window.IsAborted)
                    {
                        var length = (int)Math.Min(chunkSize, size - offset);
                        if (!await window.WaitForCreditAsync((ulong)offset, length).ConfigureAwait(false)) return;
                        var read = await stream.ReadAsync(buffer.AsMemory(0, length)).ConfigureAwait(false);
                        if (read == 0) break;
                        await _connection.SendDataAsync(FrameType.StreamData, channel, buffer.AsMemory(0, read)).ConfigureAwait(false);
                        offset += read;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }
            else
            {
                while (offset < size && !window.IsAborted)
                {
                    var length = (int)Math.Min(chunkSize, size - offset);
                    if (!await window.WaitForCreditAsync((ulong)offset, length).ConfigureAwait(false)) return;
                    var (data, _) = await _workspace.ReadAsync(path, offset, length).ConfigureAwait(false);
                    if (data.Length == 0) break;
                    await _connection.SendDataAsync(FrameType.StreamData, channel, (ReadOnlyMemory<byte>)data).ConfigureAwait(false);
                    offset += data.Length;
                }
            }
            await _connection.SendDataAsync(FrameType.StreamEnd, channel, new byte[] { 0 }).ConfigureAwait(false);
        }
        catch (Exception e) when (e is RemoteException or IOException or OperationCanceledException or ObjectDisposedException)
        {
            try { await _connection.SendDataAsync(FrameType.StreamEnd, channel, new byte[] { 1 }).ConfigureAwait(false); }
            catch { }
        }
        finally
        {
            _streamSenders.TryRemove(channel, out _);
        }
    }

    private string ScopeUploadId(string upload) => _uploadScope + upload;

    private async Task<Nothing> StartWriteStreamAsync(WriteStreamMessage request)
    {
        if (request.Channel == 0) throw new RemoteException(RemoteProtocol.InvalidParams, "A stream channel is needed.");
        if (request.Size < 0) throw new RemoteException(RemoteProtocol.InvalidParams, "The file size cannot be negative.");
        if (_streamReceivers.ContainsKey(request.Channel)) throw new RemoteException(RemoteProtocol.InvalidParams, "The channel is in use.");
        var upload = ScopeUploadId(Guid.NewGuid().ToString("N"));
        // Verify path permissions upfront and initialize the temporary file before opening the stream channel.
        await _workspace.WriteAsync(request.Path, upload, [], last: false).ConfigureAwait(false);
        long written = 0;
        var receiver = new StreamWriteReceiver(this, request.Channel,
            async chunk =>
            {
                written += chunk.Length;
                if (written > request.Size)
                {
                    throw new RemoteException(RemoteProtocol.InvalidParams, "The file is larger than announced.");
                }
                await _workspace.WriteAsync(request.Path, upload, chunk, last: false).ConfigureAwait(false);
            },
            async () =>
            {
                if (written != request.Size)
                {
                    throw new RemoteException(RemoteProtocol.InvalidParams, "The file arrived incomplete.");
                }
                await _workspace.WriteAsync(request.Path, upload, ReadOnlyMemory<byte>.Empty, last: true).ConfigureAwait(false);
                return null;
            },
            onAbort: () => _workspace.AbortWriteAsync(request.Path, upload));
        if (!_streamReceivers.TryAdd(request.Channel, receiver))
        {
            await receiver.AbortAsync(notifyPeer: false).ConfigureAwait(false);
            throw new RemoteException(RemoteProtocol.InvalidParams, "The channel is in use.");
        }
        return new Nothing();
    }

    private async Task AbortV1WriteQuietlyAsync(string path, string upload)
    {
        try { await _workspace.AbortWriteAsync(path, upload).ConfigureAwait(false); }
        catch { }
    }

    private async Task AbortUploadQuietlyAsync(string uploadId)
    {
        try { await _workspace.AbortUploadAsync(uploadId).ConfigureAwait(false); }
        catch { }
    }

    private async Task<Nothing> FinishWriteStreamAsync(uint channel)
    {
        if (!_streamReceivers.TryRemove(channel, out var receiver))
        {
            throw new RemoteException(RemoteMethods.NotFound, "No write stream is active on this channel.");
        }
        await receiver.FinishAsync().ConfigureAwait(false);
        return new Nothing();
    }

    private Task<Nothing> StartBundleStreamAsync(RepoBundleStreamMessage request)
    {
        if (request.Channel == 0) throw new RemoteException(RemoteProtocol.InvalidParams, "A stream channel is needed.");
        if (request.Size is < 0 or > RemoteMethods.BundleMaxBytes) throw new RemoteException(RemoteProtocol.InvalidParams, "The bundle is too large.");
        var upload = Guid.NewGuid().ToString("N");
        var folder = Path.Combine(Path.GetTempPath(), "octopus-bundles");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, upload + ".bundle");
        var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        long written = 0;
        var receiver = new StreamWriteReceiver(this, request.Channel,
            async chunk =>
            {
                written += chunk.Length;
                if (written > request.Size) throw new RemoteException(RemoteProtocol.InvalidParams, "The bundle is larger than announced.");
                await stream.WriteAsync(chunk).ConfigureAwait(false);
            },
            async () =>
            {
                _bundleWrites.TryRemove(request.Channel, out _);
                await stream.DisposeAsync().ConfigureAwait(false);
                if (written != request.Size)
                {
                    TryDelete(path);
                    throw new RemoteException(RemoteProtocol.InvalidParams, "The bundle arrived incomplete.");
                }
                _bundles[upload] = path;
                return upload;
            });
        if (!_streamReceivers.TryAdd(request.Channel, receiver))
        {
            receiver.Abort(notifyPeer: false);
            stream.Dispose();
            TryDelete(path);
            throw new RemoteException(RemoteProtocol.InvalidParams, "The channel is in use.");
        }
        _bundleWrites[request.Channel] = (stream, path);
        return Task.FromResult(new Nothing());
    }

    /// <summary>A bundle that will not be completed: its file is closed and deleted.</summary>
    private void DropBundleWrite(uint channel)
    {
        if (!_bundleWrites.TryRemove(channel, out var write)) return;
        try { write.Stream.Dispose(); }
        catch (IOException) { }
        TryDelete(write.Path);
    }

    private async Task<RepoBundleUploadedMessage> FinishBundleStreamAsync(uint channel)
    {
        if (!_streamReceivers.TryRemove(channel, out var receiver))
        {
            throw new RemoteException(RemoteMethods.NotFound, "No bundle stream is active on this channel.");
        }
        try
        {
            var upload = await receiver.FinishAsync().ConfigureAwait(false);
            return new RepoBundleUploadedMessage { UploadId = upload ?? "" };
        }
        catch
        {
            DropBundleWrite(channel);
            throw;
        }
    }

    private async Task<RepoImportResultMessage> ImportBundleAsync(RepoImportBundleMessage request)
    {
        if (!_bundles.TryRemove(request.UploadId, out var path))
        {
            throw new RemoteException(RemoteMethods.NotFound, "No such bundle was uploaded on this connection.");
        }
        try
        {
            return await _workspace.ImportBundleAsync(request, path).ConfigureAwait(false);
        }
        finally
        {
            TryDelete(path);
        }
    }

    private Task<Nothing> StartConfigUploadStreamAsync(ConfigUploadStreamMessage request)
    {
        if (_workspace.IsHostConfigExportDisallowed())
        {
            throw new RemoteException(RemoteMethods.NotAllowed, "host_config_export_disallowed_by_policy");
        }
        PurgeExpiredConfigUploads();
        if (request.Channel == 0) throw new RemoteException(RemoteProtocol.InvalidParams, "A stream channel is needed.");
        if (request.Size is <= 0 or > RemoteMethods.ConfigSnapshotMaxBytes)
        {
            throw new RemoteException(RemoteProtocol.InvalidParams, $"Configuration snapshot size must be between 1 byte and {RemoteMethods.ConfigSnapshotMaxBytes} bytes.");
        }

        var upload = Guid.NewGuid().ToString("N");
        var folder = Path.Combine(Path.GetTempPath(), "octopus-config-sync");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, upload + ".zip");
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            BufferSize = 81920,
            Options = FileOptions.Asynchronous,
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        var stream = new FileStream(path, options);
        long written = 0;
        var receiver = new StreamWriteReceiver(this, request.Channel,
            async chunk =>
            {
                written += chunk.Length;
                if (written > request.Size || written > RemoteMethods.ConfigSnapshotMaxBytes)
                {
                    throw new RemoteException(RemoteProtocol.InvalidParams, "The configuration snapshot is larger than announced.");
                }
                await stream.WriteAsync(chunk).ConfigureAwait(false);
            },
            async () =>
            {
                _configUploadWrites.TryRemove(request.Channel, out _);
                await stream.DisposeAsync().ConfigureAwait(false);
                if (written != request.Size)
                {
                    TryDelete(path);
                    throw new RemoteException(RemoteProtocol.InvalidParams, "The configuration snapshot arrived incomplete.");
                }
                _configUploads[upload] = (path, DateTimeOffset.UtcNow + ConfigUploadLifetime, written);
                return upload;
            });
        if (!_streamReceivers.TryAdd(request.Channel, receiver))
        {
            receiver.Abort(notifyPeer: false);
            stream.Dispose();
            TryDelete(path);
            throw new RemoteException(RemoteProtocol.InvalidParams, "The channel is in use.");
        }
        _configUploadWrites[request.Channel] = (stream, path);
        return Task.FromResult(new Nothing());
    }

    private void DropConfigUploadWrite(uint channel)
    {
        if (!_configUploadWrites.TryRemove(channel, out var write)) return;
        try { write.Stream.Dispose(); }
        catch (IOException) { }
        TryDelete(write.Path);
    }

    private async Task<ConfigUploadFinishedMessage> FinishConfigUploadStreamAsync(uint channel)
    {
        if (!_streamReceivers.TryRemove(channel, out var receiver))
        {
            throw new RemoteException(RemoteMethods.NotFound, "No configuration upload stream is active on this channel.");
        }
        try
        {
            var upload = await receiver.FinishAsync().ConfigureAwait(false);
            if (string.IsNullOrEmpty(upload) || !_configUploads.TryGetValue(upload, out var entry))
            {
                throw new RemoteException(RemoteProtocol.InternalError, "The configuration snapshot upload did not complete.");
            }
            return new ConfigUploadFinishedMessage { UploadId = upload, Size = entry.Size };
        }
        catch
        {
            DropConfigUploadWrite(channel);
            throw;
        }
    }

    private Task<ConfigPreviewResponseMessage> PreviewConfigImportAsync(ConfigPreviewRequestMessage request, CancellationToken cancellationToken)
    {
        if (_workspace.IsHostConfigExportDisallowed())
        {
            throw new RemoteException(RemoteMethods.NotAllowed, "host_config_export_disallowed_by_policy");
        }
        PurgeExpiredConfigUploads();
        if (string.IsNullOrWhiteSpace(request.UploadId)
            || !_configUploads.TryGetValue(request.UploadId, out var entry)
            || entry.ExpiresAt <= DateTimeOffset.UtcNow
            || !File.Exists(entry.Path))
        {
            if (!string.IsNullOrWhiteSpace(request.UploadId) && _configUploads.TryRemove(request.UploadId, out var stale))
            {
                TryDelete(stale.Path);
            }
            throw new RemoteException(RemoteMethods.NotFound, "No such configuration snapshot was uploaded on this connection (or it has expired).");
        }

        return _workspace.PreviewConfigImportAsync(entry.Path, cancellationToken);
    }

    private async Task<ConfigApplyResponseMessage> ApplyConfigImportAsync(ConfigApplyRequestMessage request, CancellationToken cancellationToken)
    {
        if (_workspace.IsHostConfigExportDisallowed())
        {
            throw new RemoteException(RemoteMethods.NotAllowed, "host_config_export_disallowed_by_policy");
        }
        PurgeExpiredConfigUploads();
        if (string.IsNullOrWhiteSpace(request.UploadId)
            || !_configUploads.TryRemove(request.UploadId, out var entry))
        {
            throw new RemoteException(RemoteMethods.NotFound, "No such configuration snapshot was uploaded on this connection (or it has expired).");
        }

        try
        {
            if (entry.ExpiresAt <= DateTimeOffset.UtcNow || !File.Exists(entry.Path))
            {
                throw new RemoteException(RemoteMethods.NotFound, "The uploaded configuration snapshot has expired.");
            }

            return await _workspace.ApplyConfigImportAsync(entry.Path, request, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            TryDelete(entry.Path);
        }
    }

    private void PurgeExpiredConfigUploads()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var (uploadId, entry) in _configUploads)
        {
            if (entry.ExpiresAt <= now && _configUploads.TryRemove(uploadId, out var removed))
            {
                TryDelete(removed.Path);
            }
        }
    }

    private async Task<WorkspaceExportMessage> ExportWorkspaceAsync(WorkspaceExportRequestMessage request)
    {
        if (_workspace.IsWorkspaceExportDisallowed(request.ProjectId))
        {
            throw new RemoteException(RemoteMethods.NotAllowed, "workspace_export_disallowed_by_policy");
        }
        var (result, bundle) = await _workspace.ExportWorkspaceAsync(request).ConfigureAwait(false);
        if (bundle is not null)
        {
            var upload = Guid.NewGuid().ToString("N");
            _bundles[upload] = bundle;
            result.UploadId = upload;
            result.Size = new FileInfo(bundle).Length;
        }
        return result;
    }

    /// <summary>Streams an exported bundle on the client's channel; the file goes once sent (or when the connection closes).</summary>
    private Task<ReadStreamReadyMessage> StartBundleReadAsync(RepoBundleReadMessage request)
    {
        if (_workspace.IsWorkspaceExportDisallowed())
        {
            throw new RemoteException(RemoteMethods.NotAllowed, "workspace_export_disallowed_by_policy");
        }
        if (request.Channel == 0) throw new RemoteException(RemoteProtocol.InvalidParams, "A stream channel is needed.");
        if (!_bundles.TryRemove(request.UploadId, out var path) || !File.Exists(path))
        {
            throw new RemoteException(RemoteMethods.NotFound, "No such bundle was made on this connection.");
        }
        var window = new StreamSendWindow();
        if (!_streamSenders.TryAdd(request.Channel, window))
        {
            _bundles[request.UploadId] = path;
            throw new RemoteException(RemoteProtocol.InvalidParams, "The channel is in use.");
        }
        var size = new FileInfo(path).Length;
        _ = Task.Run(async () =>
        {
            try
            {
                await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
                var chunkSize = Math.Clamp(_connection.MaxChunkBytes, 16 * 1024, RemoteMethods.FilePieceBytes);
                var buffer = new byte[chunkSize];
                long offset = 0;
                while (offset < size && !window.IsAborted)
                {
                    var length = (int)Math.Min(chunkSize, size - offset);
                    if (!await window.WaitForCreditAsync((ulong)offset, length).ConfigureAwait(false)) return;
                    var read = await file.ReadAsync(buffer.AsMemory(0, length)).ConfigureAwait(false);
                    if (read == 0) break;
                    await _connection.SendDataAsync(FrameType.StreamData, request.Channel, buffer.AsMemory(0, read)).ConfigureAwait(false);
                    offset += read;
                }
                await _connection.SendDataAsync(FrameType.StreamEnd, request.Channel, new byte[] { 0 }).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException or RemoteException)
            {
                // The connection went away; the client's read fails on its own.
            }
            finally
            {
                _streamSenders.TryRemove(request.Channel, out _);
                TryDelete(path);
            }
        });
        return Task.FromResult(new ReadStreamReadyMessage { Size = size });
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private Task<Nothing> StartUploadStreamAsync(UploadStreamMessage request)
    {
        if (request.Channel == 0) throw new RemoteException(RemoteProtocol.InvalidParams, "A stream channel is needed.");
        if (request.Size < 0) throw new RemoteException(RemoteProtocol.InvalidParams, "The picture size cannot be negative.");
        if (request.Size > RemoteMethods.UploadMaxBytes) throw new RemoteException(RemoteProtocol.InvalidParams, "The picture is too large.");
        if (_streamReceivers.ContainsKey(request.Channel)) throw new RemoteException(RemoteProtocol.InvalidParams, "The channel is in use.");
        var upload = ScopeUploadId(Guid.NewGuid().ToString("N"));
        long written = 0;
        var receiver = new StreamWriteReceiver(this, request.Channel,
            async chunk =>
            {
                written += chunk.Length;
                if (written > request.Size || written > RemoteMethods.UploadMaxBytes)
                {
                    throw new RemoteException(RemoteProtocol.InvalidParams, "The picture is larger than announced.");
                }
                await _workspace.UploadAsync(request.ItemId, upload, request.Name, chunk.IsEmpty ? [] : chunk.ToArray(), last: false).ConfigureAwait(false);
            },
            async () =>
            {
                if (written != request.Size)
                {
                    throw new RemoteException(RemoteProtocol.InvalidParams, "The picture arrived incomplete.");
                }
                return await _workspace.UploadAsync(request.ItemId, upload, request.Name, [], last: true).ConfigureAwait(false);
            },
            onAbort: () => _workspace.AbortUploadAsync(upload));
        if (!_streamReceivers.TryAdd(request.Channel, receiver))
        {
            receiver.Abort(notifyPeer: false);
            throw new RemoteException(RemoteProtocol.InvalidParams, "The channel is in use.");
        }
        return Task.FromResult(new Nothing());
    }

    private async Task<UploadedMessage> FinishUploadStreamAsync(uint channel)
    {
        if (!_streamReceivers.TryRemove(channel, out var receiver))
        {
            throw new RemoteException(RemoteMethods.NotFound, "No upload stream is active on this channel.");
        }
        var path = await receiver.FinishAsync().ConfigureAwait(false);
        return new UploadedMessage { Path = path };
    }

    /// <summary>Tracks the receiver's sliding window for an outbound <see cref="RemoteMethods.FsReadStream"/>.</summary>
    private sealed class StreamSendWindow
    {
        private readonly object _gate = new();
        private ulong _acknowledged;
        private TaskCompletionSource? _waiter;
        private bool _aborted;

        public bool IsAborted => Volatile.Read(ref _aborted);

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

        public void Abort()
        {
            TaskCompletionSource? wake;
            lock (_gate)
            {
                _aborted = true;
                wake = _waiter;
                _waiter = null;
            }
            wake?.TrySetResult();
        }

        public async ValueTask<bool> WaitForCreditAsync(ulong sentSoFar, int nextBytes)
        {
            while (true)
            {
                Task wait;
                lock (_gate)
                {
                    if (_aborted) return false;
                    if (sentSoFar + (ulong)nextBytes - _acknowledged <= RemoteMethods.StreamWindowBytes) return true;
                    _waiter ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    wait = _waiter.Task;
                }
                await wait.ConfigureAwait(false);
            }
        }
    }

    /// <summary>Receives <see cref="FrameType.StreamData"/> chunks on a channel and writes them in order using pooled buffers.</summary>
    private sealed class StreamWriteReceiver
    {
        private const int MaxQueuedChunks = 64;
        private const long MaxBufferedBytes = RemoteMethods.StreamWindowBytes * 8L;

        private readonly record struct PooledChunk(byte[] Buffer, int Length);

        private readonly HostConnection _owner;
        private readonly uint _channel;
        private readonly Func<ReadOnlyMemory<byte>, Task> _writeChunk;
        private readonly Func<Task<string?>> _commit;
        private readonly Func<Task>? _onAbort;
        private readonly Channel<PooledChunk> _chunks = Channel.CreateBounded<PooledChunk>(
            new BoundedChannelOptions(MaxQueuedChunks) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
        private readonly Task<string?> _processing;
        private volatile byte _endStatus;
        private volatile bool _closed;
        private volatile bool _peerEnded;
        private volatile bool _suppressEndFrame;
        private long _bufferedBytes;

        public StreamWriteReceiver(HostConnection owner, uint channel, Func<ReadOnlyMemory<byte>, Task> writeChunk, Func<Task<string?>> commit, Func<Task>? onAbort = null)
        {
            _owner = owner;
            _channel = channel;
            _writeChunk = writeChunk;
            _commit = commit;
            _onAbort = onAbort;
            _processing = Task.Run(ProcessLoopAsync);
        }

        public void OnData(ReadOnlyMemory<byte> payload)
        {
            if (payload.IsEmpty || _closed) return;
            if (Interlocked.Add(ref _bufferedBytes, payload.Length) > MaxBufferedBytes)
            {
                Interlocked.Add(ref _bufferedBytes, -payload.Length);
                Abort();
                return;
            }
            var rented = ArrayPool<byte>.Shared.Rent(payload.Length);
            payload.Span.CopyTo(rented);
            if (!_chunks.Writer.TryWrite(new PooledChunk(rented, payload.Length)))
            {
                Interlocked.Add(ref _bufferedBytes, -payload.Length);
                ArrayPool<byte>.Shared.Return(rented);
                if (!_closed) Abort();
            }
        }

        public void OnEnd(byte status)
        {
            _peerEnded = true;
            _endStatus = status;
            _closed = true;
            _chunks.Writer.TryComplete();
        }

        public void Abort(bool notifyPeer = true)
        {
            if (!notifyPeer) _suppressEndFrame = true;
            _endStatus = 1;
            _closed = true;
            _chunks.Writer.TryComplete();
            ObserveAbort();
        }

        public async Task AbortAsync(bool notifyPeer = true)
        {
            Abort(notifyPeer);
            try { await _processing.ConfigureAwait(false); }
            catch { }
        }

        public void ObserveAbort() =>
            _ = _processing.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);

        public Task<string?> FinishAsync()
        {
            _closed = true;
            _chunks.Writer.TryComplete();
            return _processing;
        }

        private async Task<string?> ProcessLoopAsync()
        {
            ulong consumed = 0;
            ulong acknowledged = 0;
            var committed = false;
            var eofReached = false;
            var win = new byte[8];
            try
            {
                await foreach (var item in _chunks.Reader.ReadAllAsync().ConfigureAwait(false))
                {
                    try
                    {
                        if (_endStatus != 0)
                        {
                            throw new RemoteException(RemoteProtocol.InvalidParams, "The binary stream was aborted.");
                        }
                        if (item.Length > 0)
                        {
                            await _writeChunk(item.Buffer.AsMemory(0, item.Length)).ConfigureAwait(false);
                            consumed += (ulong)item.Length;
                            if (consumed - acknowledged >= RemoteMethods.StreamAckEveryBytes)
                            {
                                acknowledged = consumed;
                                BinaryPrimitives.WriteUInt64LittleEndian(win, acknowledged);
                                try { await _owner._connection.SendDataAsync(FrameType.StreamWindow, _channel, (ReadOnlyMemory<byte>)win).ConfigureAwait(false); }
                                catch { }
                            }
                        }
                    }
                    finally
                    {
                        Interlocked.Add(ref _bufferedBytes, -item.Length);
                        ArrayPool<byte>.Shared.Return(item.Buffer);
                    }
                }
                if (_endStatus != 0) throw new RemoteException(RemoteProtocol.InvalidParams, "The binary stream was aborted.");
                eofReached = true;
                var result = await _commit().ConfigureAwait(false);
                committed = true;
                return result;
            }
            finally
            {
                _closed = true;
                _chunks.Writer.TryComplete();
                while (_chunks.Reader.TryRead(out var leftover))
                {
                    Interlocked.Add(ref _bufferedBytes, -leftover.Length);
                    ArrayPool<byte>.Shared.Return(leftover.Buffer);
                }
                if (!committed && !eofReached && !_peerEnded && !_suppressEndFrame)
                {
                    try { await _owner._connection.SendDataAsync(FrameType.StreamEnd, _channel, new byte[] { 1 }).ConfigureAwait(false); }
                    catch { }
                }
                if (!committed && _onAbort is not null)
                {
                    try { await _onAbort().ConfigureAwait(false); }
                    catch { }
                }
            }
        }
    }

    private static readonly TimeSpan WorkspaceChangedCoalesceDelay = TimeSpan.FromMilliseconds(120);

    private RemoteException? AuthorizeTeamRequest(string method)
    {
        var principal = _principal;
        if (principal is not null
            && method is not (RemoteProtocol.Hello or RemoteMethods.TeamAuthenticate or RemoteMethods.TeamRefreshTicket)
            && principal.IsExpired(DateTimeOffset.UtcNow))
        {
            return new RemoteException(RemoteMethods.NotAllowed, "ticket_expired");
        }

        var (allowed, reason) = HostRpcAccessPolicy.CheckRpc(principal, method);
        if (!allowed)
        {
            _auditCollector?.Record(principal, "security.rpc_denied", "critical", $"RPC {method} denied: {reason}", outcome: "denied");
            return new RemoteException(RemoteMethods.NotAllowed, reason ?? "permission_denied");
        }
        return null;
    }

    private async Task<TeamAuthenticateResultMessage> AuthenticateTeamAsync(TeamAuthenticateMessage request, CancellationToken cancellationToken)
    {
        if (_teamAuthenticator is null)
        {
            throw new RemoteException(RemoteMethods.NotAllowed, "team_mode_disabled");
        }

        var result = await _teamAuthenticator.VerifyAsync(request.HostAccessTicket, _connection.Peer, cancellationToken).ConfigureAwait(false);
        if (!result.Ok || result.Principal is null)
        {
            throw new RemoteException(RemoteMethods.NotAllowed, result.Error ?? "invalid_host_ticket");
        }

        var principal = result.Principal;
        // Once bound to an account, a refreshTicket must keep the same (teamId, accountId) identity.
        if (_principal is { } prev
            && (!string.Equals(prev.TeamId, principal.TeamId, StringComparison.Ordinal)
                || !string.Equals(prev.AccountId, principal.AccountId, StringComparison.Ordinal)))
        {
            throw new RemoteException(RemoteMethods.NotAllowed, "principal_mismatch");
        }

        _principal = principal;
        if (!string.IsNullOrWhiteSpace(request.InferenceTicket))
        {
            _teamProxy?.UpdateAccountTicket(principal.AccountId, request.InferenceTicket);
        }
        _onPolicyHashObserved?.Invoke(principal.TeamId, principal.EnforcedPolicyHash);

        var untilExpiry = (principal.ExpiresAt + TimeSpan.FromSeconds(30)) - DateTimeOffset.UtcNow;
        if (untilExpiry < TimeSpan.FromSeconds(1)) untilExpiry = TimeSpan.FromSeconds(1);
        lock (_ticketTimerLock)
        {
            if (!_released)
            {
                _ticketExpiryTimer ??= new Timer(static state => ((HostConnection)state!).OnTicketTimerElapsed(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                _ticketExpiryTimer.Change(untilExpiry, Timeout.InfiniteTimeSpan);
            }
        }

        return new TeamAuthenticateResultMessage
        {
            TeamId = principal.TeamId,
            AccountId = principal.AccountId,
            DisplayName = principal.DisplayName,
            AccessLevel = principal.AccessLevel,
            AuthVersion = principal.AuthVersion,
            Permissions = [.. principal.Permissions.OrderBy(static p => p, StringComparer.Ordinal)],
            EnforcedPolicyHash = principal.EnforcedPolicyHash,
            ExpiresAtUnix = principal.ExpiresAt.ToUnixTimeSeconds(),
        };
    }

    private void OnTicketTimerElapsed()
    {
        if (_teamAuthenticator is not null && _principal is null)
        {
            _ = Task.Run(() => DisposeAsync().AsTask());
            return;
        }

        if (_principal is { } p && p.IsExpired(DateTimeOffset.UtcNow))
        {
            _ = Task.Run(() => DisposeAsync().AsTask());
        }
    }

    private void OnWorkspaceChanged()
    {
        if (_teamAuthenticator is not null && _principal is null) return;
        bool sendNow;
        lock (_workspaceNotifyLock)
        {
            if (_released) return;
            if (!_workspaceNotifyCooldown)
            {
                // Leading edge: deliver the first change immediately, then coalesce any burst within the cooldown window.
                _workspaceNotifyCooldown = true;
                _workspaceNotifyPending = false;
                _workspaceNotifyTimer ??= new Timer(static state => ((HostConnection)state!).OnWorkspaceNotifyCooldownElapsed(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                _workspaceNotifyTimer.Change(WorkspaceChangedCoalesceDelay, Timeout.InfiniteTimeSpan);
                sendNow = true;
            }
            else
            {
                _workspaceNotifyPending = true;
                sendNow = false;
            }
        }
        if (sendNow)
        {
            _ = NotifyAsync(RemoteMethods.WorkspaceChanged, new Nothing(), RemoteJsonContext.Default.Nothing);
        }
    }

    private void OnWorkspaceNotifyCooldownElapsed()
    {
        bool sendTrailing;
        lock (_workspaceNotifyLock)
        {
            if (_released) return;
            if (_workspaceNotifyPending)
            {
                _workspaceNotifyPending = false;
                _workspaceNotifyTimer?.Change(WorkspaceChangedCoalesceDelay, Timeout.InfiniteTimeSpan);
                sendTrailing = true;
            }
            else
            {
                _workspaceNotifyCooldown = false;
                sendTrailing = false;
            }
        }
        if (sendTrailing)
        {
            _ = NotifyAsync(RemoteMethods.WorkspaceChanged, new Nothing(), RemoteJsonContext.Default.Nothing);
        }
    }

    private void OnAgentCatalogChanged()
    {
        if (_teamAuthenticator is not null && _principal is null) return;
        if (_theirs is { } theirs && RemoteHello.Shared(_hello, theirs).Contains(RemoteMethods.CapabilityAgentModelDiscovery))
        {
            _ = NotifyAsync(RemoteMethods.AgentCatalogChanged, new Nothing(), RemoteJsonContext.Default.Nothing);
        }
    }

    private void OnItemChanged(ItemMessage item)
    {
        if (_teamAuthenticator is not null && _principal is null) return;
        _ = NotifyAsync(RemoteMethods.ItemChanged, item, RemoteJsonContext.Default.ItemMessage);
    }

    private async Task NotifyAsync<T>(string method, T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type)
    {
        try { await _connection.NotifyAsync(method, value, type).ConfigureAwait(false); }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
        catch (RemoteException e) when (e.Code == RemoteProtocol.MessageTooLarge) { }
    }

    /// <summary>
    /// What one attached terminal sends to the device, in order: its snapshot, then output and records as they come.
    /// The terminal's reader only queues here and never waits for the network. A device that does not keep up is cut
    /// off rather than slowing the program down: past <see cref="MaxBacklog"/> unacknowledged bytes it is told to
    /// attach again later for a fresh snapshot (design/12 §6.4).
    /// </summary>
    private sealed class Subscriber(HostConnection owner, uint channel) : ISessionSink, IDisposable
    {
        public const int MaxBacklog = 1 << 20;
        private const int MaxFrame = 60 * 1024;
        private const int SnapshotPiece = 256 * 1024;

        private readonly Channel<Item> _queue = Channel.CreateUnbounded<Item>(new UnboundedChannelOptions { SingleReader = true });
        private readonly object _gate = new();
        private ulong _acknowledged;
        private bool _begun;
        private bool _lagging;
        private int _disposed;

        private readonly record struct Item(byte Kind, ulong Position, byte[] Bytes, int Number = 0, int Other = 0);
        private const byte KindOutput = 0, KindResize = 1, KindReset = 2, KindExit = 3;

        public ISessionAttachment? Attachment { get; private set; }

        /// <summary>The attachment exists: the snapshot goes out first, then what was queued since.</summary>
        public void Begin(ISessionAttachment attachment)
        {
            Attachment = attachment;
            lock (_gate)
            {
                _acknowledged = attachment.Position;
                _begun = true;
            }
            var resumed = attachment.Resumed;
            var snapshot = resumed ? [] : attachment.TakeSnapshot();
            _ = Task.Run(() => SendLoopAsync(snapshot, resumed));
        }

        public void Acknowledge(ulong position)
        {
            lock (_gate)
            {
                if (position > _acknowledged) _acknowledged = position;
            }
        }

        public void Output(ulong position, ReadOnlySpan<byte> bytes)
        {
            lock (_gate)
            {
                if (_lagging) return;
                // Before Begin there is no starting point to measure from, and nothing has been sent: what queues
                // meanwhile is a resume's replay from the ring (at most its megabyte) or output racing the attach.
                if (_begun && position + (ulong)bytes.Length - _acknowledged > MaxBacklog)
                {
                    _lagging = true;
                    _queue.Writer.TryComplete();
                    _ = owner.FallBehindAsync(channel, this);
                    return;
                }
            }
            _queue.Writer.TryWrite(new Item(KindOutput, position, bytes.ToArray()));
        }

        public void Resized(ulong position, int columns, int rows) => _queue.Writer.TryWrite(new Item(KindResize, position, [], columns, rows));

        public void Reset(ulong position) => _queue.Writer.TryWrite(new Item(KindReset, position, []));

        public void Exited(int? exitCode) => _queue.Writer.TryWrite(new Item(KindExit, 0, [], exitCode ?? 0, exitCode is null ? 0 : 1));

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _queue.Writer.TryComplete();
            Attachment?.Dispose();
        }

        private async Task SendLoopAsync(byte[] snapshot, bool resumed)
        {
            try
            {
                var connection = owner._connection;
                if (!resumed)
                {
                    var pieceSize = Math.Clamp(connection.MaxChunkBytes, 16 * 1024, SnapshotPiece);
                    var piece = System.Buffers.ArrayPool<byte>.Shared.Rent(1 + pieceSize);
                    try
                    {
                        for (var offset = 0; ; offset += pieceSize)
                        {
                            var length = Math.Min(pieceSize, snapshot.Length - offset);
                            var last = offset + length >= snapshot.Length;
                            piece[0] = last ? (byte)1 : (byte)0;
                            snapshot.AsSpan(offset, length).CopyTo(piece.AsSpan(1));
                            await connection.SendDataAsync(FrameType.Snapshot, channel, piece.AsMemory(0, 1 + length)).ConfigureAwait(false);
                            if (last) break;
                        }
                    }
                    finally
                    {
                        System.Buffers.ArrayPool<byte>.Shared.Return(piece);
                    }
                }

                var frame = new byte[8 + MaxFrame];
                await foreach (var item in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
                {
                    switch (item.Kind)
                    {
                        case KindOutput:
                            // Pieces that queued up while the network was busy go out as one frame.
                            BinaryPrimitives.WriteUInt64LittleEndian(frame, item.Position);
                            var used = 0;
                            var next = item;
                            while (true)
                            {
                                for (var at = 0; at < next.Bytes.Length;)
                                {
                                    var take = Math.Min(MaxFrame - used, next.Bytes.Length - at);
                                    next.Bytes.AsSpan(at, take).CopyTo(frame.AsSpan(8 + used));
                                    used += take;
                                    at += take;
                                    if (used == MaxFrame)
                                    {
                                        await connection.SendDataAsync(FrameType.Output, channel, frame.AsMemory(0, 8 + used)).ConfigureAwait(false);
                                        BinaryPrimitives.WriteUInt64LittleEndian(frame, next.Position + (ulong)at);
                                        used = 0;
                                    }
                                }
                                if (used == 0 || !_queue.Reader.TryPeek(out var peeked) || peeked.Kind != KindOutput) break;
                                _queue.Reader.TryRead(out next);
                            }
                            if (used > 0) await connection.SendDataAsync(FrameType.Output, channel, frame.AsMemory(0, 8 + used)).ConfigureAwait(false);
                            break;
                        case KindResize:
                            var resize = new byte[13];
                            BinaryPrimitives.WriteUInt64LittleEndian(resize, item.Position);
                            resize[8] = RecordKinds.Resize;
                            BinaryPrimitives.WriteUInt16LittleEndian(resize.AsSpan(9), (ushort)Math.Clamp(item.Number, 0, ushort.MaxValue));
                            BinaryPrimitives.WriteUInt16LittleEndian(resize.AsSpan(11), (ushort)Math.Clamp(item.Other, 0, ushort.MaxValue));
                            await connection.SendDataAsync(FrameType.Record, channel, resize).ConfigureAwait(false);
                            break;
                        case KindReset:
                            var reset = new byte[9];
                            BinaryPrimitives.WriteUInt64LittleEndian(reset, item.Position);
                            reset[8] = RecordKinds.Reset;
                            await connection.SendDataAsync(FrameType.Record, channel, reset).ConfigureAwait(false);
                            break;
                        case KindExit:
                            await connection.NotifyAsync(RemoteMethods.SessionExited,
                                new ExitedMessage { Channel = channel, ExitCode = item.Other == 0 ? null : item.Number },
                                RemoteJsonContext.Default.ExitedMessage).ConfigureAwait(false);
                            break;
                    }
                }
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException)
            {
                // The connection ended; its completion releases everything.
            }
        }
    }

    // The device does not keep up with this terminal: stop feeding it and say so. It attaches again when it is ready.
    private async Task FallBehindAsync(uint channel, Subscriber subscriber)
    {
        // Not on the terminal's own thread: letting go of the attachment changes the list that thread is walking.
        await Task.Yield();
        if (_subscribers.TryRemove(channel, out _)) subscriber.Dispose();
        await NotifyAsync(RemoteMethods.SessionResync, new ChannelMessage { Channel = channel }, RemoteJsonContext.Default.ChannelMessage).ConfigureAwait(false);
    }

    /// <summary>The v1 downgrade for a peer without ACP 2.0 blocks; exposed for the compatibility test.</summary>
    internal static AcpEntryMessage StripBlocksForV1(AcpEntryMessage entry) => ConversationSubscriber.StripBlocks(entry);

    private async Task<LspStartResultMessage> StartLspSessionAsync(LspStartMessage request, CancellationToken cancellationToken)
    {
        if (request.Channel == 0) throw new RemoteException(RemoteProtocol.InvalidParams, "A stream channel is needed.");
        if (_lspByChannel.ContainsKey(request.Channel)) throw new RemoteException(RemoteProtocol.InvalidParams, "The channel is in use.");
        var channel = request.Channel;
        string? sessionId = null;
        var closedEarly = false;
        var attachment = await _workspace.StartLspAsync(
            request,
            onStdout: (data, ct) => _released
                ? ValueTask.CompletedTask
                : _connection.SendDataAsync(FrameType.StreamData, channel, data, ct),
            onClosed: () =>
            {
                Volatile.Write(ref closedEarly, true);
                var sid = Volatile.Read(ref sessionId);
                if (sid is not null && _lspBySession.TryRemove(sid, out var removed))
                {
                    _lspByChannel.TryRemove(channel, out _);
                    removed.CompleteStdin();
                }
                else if (_lspByChannel.TryRemove(channel, out var removedByChannel))
                {
                    removedByChannel.CompleteStdin();
                }
                if (!_released) _ = SendLspEndAsync(channel);
            },
            cancellationToken).ConfigureAwait(false);
        Volatile.Write(ref sessionId, attachment.SessionId);
        var session = new LspSession(this, attachment.SessionId, channel, attachment);
        if (!_lspByChannel.TryAdd(channel, session))
        {
            await DisposeQuietlyAsync(session).ConfigureAwait(false);
            throw new RemoteException(RemoteProtocol.InvalidParams, "The channel is in use.");
        }
        _lspBySession[attachment.SessionId] = session;
        if (_released || Volatile.Read(ref closedEarly))
        {
            if (_lspByChannel.TryRemove(channel, out _))
            {
                _lspBySession.TryRemove(attachment.SessionId, out _);
                await DisposeQuietlyAsync(session).ConfigureAwait(false);
            }
        }
        else
        {
            session.Start();
        }
        return new LspStartResultMessage
        {
            SessionId = attachment.SessionId,
            ExecutablePath = attachment.ExecutablePath,
        };
    }

    private async Task<Nothing> StopLspSessionAsync(LspStopMessage request, CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        if (!string.IsNullOrWhiteSpace(request.SessionId) && _lspBySession.TryRemove(request.SessionId, out var lsp))
        {
            _lspByChannel.TryRemove(lsp.Channel, out _);
            await DisposeQuietlyAsync(lsp).ConfigureAwait(false);
        }
        return new Nothing();
    }

    private async Task SendLspEndAsync(uint channel)
    {
        try
        {
            await _connection.SendDataAsync(FrameType.StreamEnd, channel, new byte[] { 0 }).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    private static async Task DisposeQuietlyAsync(IAsyncDisposable disposable)
    {
        try { await disposable.DisposeAsync().ConfigureAwait(false); }
        catch (Exception) { }
    }

    /// <summary>
    /// Per-LSP stdin pump preserving strict FIFO ordering into <see cref="ILspProcessAttachment.WriteStdinAsync"/>
    /// so concurrent remote frames can never interleave and corrupt JSON-RPC <c>Content-Length</c> framing.
    /// </summary>
    private sealed class LspSession(HostConnection owner, string sessionId, uint channel, ILspProcessAttachment process) : IAsyncDisposable
    {
        private const int StdinQueueCapacity = 64;
        private const int MaxOverflowWrites = 128;

        private readonly Channel<byte[]> _stdin = System.Threading.Channels.Channel.CreateBounded<byte[]>(
            new BoundedChannelOptions(StdinQueueCapacity)
            {
                SingleReader = true,
                FullMode = BoundedChannelFullMode.Wait,
            });
        private Task _pendingWrite = Task.CompletedTask;
        private int _overflowCount;
        private int _disposed;

        public string SessionId => sessionId;
        public uint Channel => channel;

        public void Start() => _ = Task.Run(DrainStdinAsync);

        public bool EnqueueStdin(byte[] data)
        {
            if (Volatile.Read(ref _disposed) != 0) return false;
            if (_pendingWrite.IsCompleted && _stdin.Writer.TryWrite(data))
            {
                return true;
            }
            if (Interlocked.Increment(ref _overflowCount) > MaxOverflowWrites)
            {
                Interlocked.Decrement(ref _overflowCount);
                return false;
            }
            var previous = _pendingWrite;
            _pendingWrite = EnqueueSlowAsync(previous, data);
            return true;
        }

        public void CompleteStdin() => _stdin.Writer.TryComplete();

        private async Task EnqueueSlowAsync(Task previous, byte[] data)
        {
            try
            {
                await previous.ConfigureAwait(false);
                await _stdin.Writer.WriteAsync(data).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
            finally
            {
                Interlocked.Decrement(ref _overflowCount);
            }
        }

        private async Task DrainStdinAsync()
        {
            try
            {
                await foreach (var chunk in _stdin.Reader.ReadAllAsync().ConfigureAwait(false))
                {
                    await process.WriteStdinAsync(chunk).ConfigureAwait(false);
                }
            }
            catch (Exception)
            {
                owner._lspBySession.TryRemove(sessionId, out _);
                owner._lspByChannel.TryRemove(channel, out _);
                await DisposeAsync().ConfigureAwait(false);
                if (!owner._released) await owner.SendLspEndAsync(channel).ConfigureAwait(false);
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _stdin.Writer.TryComplete();
            await DisposeQuietlyAsync(process).ConfigureAwait(false);
        }
    }

    private sealed class CompositeDisposable(IDisposable primary, IDisposable secondary) : IDisposable
    {
        public void Dispose()
        {
            primary.Dispose();
            secondary.Dispose();
        }
    }

    /// <summary>
    /// Coalesces and rate-limits <c>fs/changed</c> pushes per watched root so burst builds or package installs cannot
    /// flood the encrypted control channel. Merges changed paths up to <see cref="MaxMergedPaths"/> before degrading
    /// to <c>null</c> (broad change).
    /// </summary>
    private sealed class FsWatchThrottle : IDisposable
    {
        private const int MaxMergedPaths = 64;
        private static readonly TimeSpan MinInterval = TimeSpan.FromMilliseconds(500);

        private readonly Action<List<string>?> _emit;
        private readonly Lock _gate = new();
        private readonly Timer _timer;
        private long _lastEmitTick = Environment.TickCount64 - (long)MinInterval.TotalMilliseconds - 1;
        private bool _hasPending;
        private bool _overflowed;
        private HashSet<string>? _paths;
        private bool _disposed;

        public FsWatchThrottle(Action<List<string>?> emit)
        {
            _emit = emit;
            _timer = new Timer(static s => ((FsWatchThrottle)s!).Flush(), this, Timeout.Infinite, Timeout.Infinite);
        }

        public void Report(IReadOnlyList<string>? paths)
        {
            List<string>? immediatePaths = null;
            var emitImmediate = false;

            lock (_gate)
            {
                if (_disposed) return;

                if (paths is null || paths.Count == 0)
                {
                    _overflowed = true;
                    _paths?.Clear();
                }
                else if (!_overflowed)
                {
                    _paths ??= new HashSet<string>(StringComparer.Ordinal);
                    foreach (var p in paths)
                    {
                        if (string.IsNullOrWhiteSpace(p)) continue;
                        if (_paths.Count >= MaxMergedPaths)
                        {
                            _overflowed = true;
                            _paths.Clear();
                            break;
                        }
                        _paths.Add(p);
                    }
                }

                var elapsedMs = Environment.TickCount64 - _lastEmitTick;
                if (!_hasPending && elapsedMs >= MinInterval.TotalMilliseconds)
                {
                    emitImmediate = true;
                    immediatePaths = DrainLocked();
                    _lastEmitTick = Environment.TickCount64;
                }
                else if (!_hasPending)
                {
                    _hasPending = true;
                    var remainingMs = Math.Max(50, (int)Math.Ceiling(MinInterval.TotalMilliseconds - Math.Max(0, elapsedMs)));
                    _timer.Change(remainingMs, Timeout.Infinite);
                }
            }

            if (emitImmediate)
            {
                _emit(immediatePaths);
            }
        }

        private void Flush()
        {
            List<string>? batch;
            lock (_gate)
            {
                if (_disposed || !_hasPending) return;
                _hasPending = false;
                batch = DrainLocked();
                _lastEmitTick = Environment.TickCount64;
            }
            _emit(batch);
        }

        private List<string>? DrainLocked()
        {
            var result = !_overflowed && _paths is { Count: > 0 } ? new List<string>(_paths) : null;
            _overflowed = false;
            _paths?.Clear();
            return result;
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                _hasPending = false;
                _paths?.Clear();
            }
            _timer.Dispose();
        }
    }
}
