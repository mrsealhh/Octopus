using System.Collections.Concurrent;
using System.Text;
using Octopus.Agents;
using Octopus.App.Activity;
using Octopus.App.AgentGui;
using Octopus.App.Explorer;
using Octopus.App.Files.Live;
using Octopus.App.Platform;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Remote.Client;
using Octopus.Remote.Protocol;

namespace Octopus.App.Remote;

/// <summary>
/// Live bridge for remote client mode over <see cref="RemoteClientRuntime"/>:
/// connects to paired remote desktops and Octopus Cloud hosts, mirrors their project lists and items into
/// <see cref="IProjectService"/>, populates the remote Explorer file tree, attaches
/// <see cref="AwRemoteFileWatchBridge"/> for debounced remote FS change pushes, and hosts live
/// <see cref="AwRemoteAgentGuiTabView"/> sessions streaming <see cref="RemoteHostClient.AcpUpdated"/> deltas.
/// </summary>
public sealed class AwRemoteProjectsBridge : IDisposable
{
    private readonly RemoteClientRuntime _clientRuntime;
    private readonly IProjectService _projects;
    private readonly AwExplorerPanelState _explorerState;
    private readonly AwRemoteFileWatchBridge? _fileWatchBridge;
    private readonly AwUiDispatcher? _dispatcher;
    private readonly IAgentCatalog? _agentCatalog;
    private readonly IItemActivityService? _activityService;

    private readonly ConcurrentDictionary<string, AttachedHostClient> _attachedHosts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string HostId, string ItemId), RemoteAgentSessionEntry> _remoteSessions = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private bool _disposed;

    public AwRemoteProjectsBridge(
        RemoteClientRuntime clientRuntime,
        IProjectService projects,
        AwExplorerPanelState explorerState,
        AwRemoteFileWatchBridge? fileWatchBridge = null,
        AwUiDispatcher? dispatcher = null,
        IAgentCatalog? agentCatalog = null,
        IItemActivityService? activityService = null)
    {
        _clientRuntime = clientRuntime ?? throw new ArgumentNullException(nameof(clientRuntime));
        _projects = projects ?? throw new ArgumentNullException(nameof(projects));
        _explorerState = explorerState ?? throw new ArgumentNullException(nameof(explorerState));
        _fileWatchBridge = fileWatchBridge;
        _dispatcher = dispatcher;
        _agentCatalog = agentCatalog;
        _activityService = activityService;
    }

    /// <summary>Raised whenever remote host projects, files, or session connection states change.</summary>
    public event EventHandler? Changed;

    /// <summary>
    /// Connects to <paramref name="hostId"/> (using cloud auto-trust when <paramref name="isCloud"/> is true),
    /// attaches <see cref="AwRemoteFileWatchBridge"/>, syncs the host's projects and items, and refreshes the
    /// remote Explorer tree if an active project lives on <paramref name="hostId"/>.
    /// </summary>
    public async Task<bool> ConnectAndSyncDeviceAsync(
        string hostId,
        bool isCloud = false,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(hostId))
        {
            return false;
        }

        var normalizedHostId = hostId.Trim();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token, cancellationToken);
        var ct = linked.Token;

        try
        {
            var client = await EnsureConnectedClientAsync(normalizedHostId, isCloud, ct).ConfigureAwait(false);
            if (client is null)
            {
                return false;
            }

            EnsureClientAttached(normalizedHostId, client);
            await ImportHostProjectsCoreAsync(normalizedHostId, client, ct).ConfigureAwait(false);

            var current = _projects.Current;
            if (current is not null
                && string.Equals(current.RemoteHost, normalizedHostId, StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(current.Path))
            {
                await RefreshRemoteExplorerAsync(normalizedHostId, current.Path, ct).ConfigureAwait(false);
            }

            NotifyChanged();
            return true;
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

    /// <summary>Fetches the remote host's projects and groups and reconciles them into <see cref="IProjectService"/>.</summary>
    public async Task<RemoteHostSyncResult?> ImportHostProjectsAsync(
        string hostId,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(hostId))
        {
            return null;
        }

        var normalizedHostId = hostId.Trim();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token, cancellationToken);
        var ct = linked.Token;

        var client = await EnsureConnectedClientAsync(
            normalizedHostId,
            isCloud: _clientRuntime.IsCloudHost(normalizedHostId),
            ct).ConfigureAwait(false);
        if (client is null)
        {
            return null;
        }

        EnsureClientAttached(normalizedHostId, client);
        var result = await ImportHostProjectsCoreAsync(normalizedHostId, client, ct).ConfigureAwait(false);
        NotifyChanged();
        return result;
    }

    /// <summary>Lists directory entries on a connected remote host.</summary>
    public async Task<IReadOnlyList<FileEntryMessage>> ListFilesAsync(
        string hostId,
        string remotePath,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(hostId) || string.IsNullOrWhiteSpace(remotePath))
        {
            return [];
        }

        var normalizedHostId = hostId.Trim();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token, cancellationToken);
        var ct = linked.Token;

        var client = await EnsureConnectedClientAsync(
            normalizedHostId,
            isCloud: _clientRuntime.IsCloudHost(normalizedHostId),
            ct).ConfigureAwait(false);
        if (client is null)
        {
            return [];
        }

        EnsureClientAttached(normalizedHostId, client);
        return await client.ListFolderAsync(remotePath, ct).ConfigureAwait(false);
    }

    /// <summary>Refreshes the Explorer panel's root file tree from a remote host directory and starts FS watch pushes.</summary>
    public async Task RefreshRemoteExplorerAsync(
        string hostId,
        string remotePath,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(hostId) || string.IsNullOrWhiteSpace(remotePath))
        {
            return;
        }

        var normalizedHostId = hostId.Trim();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token, cancellationToken);
        var ct = linked.Token;

        await RunOnUiAsync(() =>
        {
            if (_disposed)
            {
                return;
            }

            _explorerState.ProjectPath = remotePath;
            _explorerState.ProjectName = _projects.Current?.Name ?? ExtractRemoteName(remotePath);
            _explorerState.IsLoadingFiles = true;
            _explorerState.IsLoadingGit = false;
        }, ct).ConfigureAwait(false);

        try
        {
            var client = await EnsureConnectedClientAsync(
                normalizedHostId,
                isCloud: _clientRuntime.IsCloudHost(normalizedHostId),
                ct).ConfigureAwait(false);
            if (client is null)
            {
                return;
            }

            EnsureClientAttached(normalizedHostId, client);
            var entries = await client.ListFolderAsync(remotePath, ct).ConfigureAwait(false);
            var nodes = BuildRemoteTreeNodes(entries, remotePath, depth: 0);

            await RunOnUiAsync(() =>
            {
                if (_disposed)
                {
                    return;
                }

                _explorerState.RootFiles.Clear();
                foreach (var node in nodes)
                {
                    _explorerState.RootFiles.Add(node);
                }
            }, ct).ConfigureAwait(false);

            try
            {
                await client.WatchFolderAsync(remotePath, ct).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Older hosts or restricted paths may decline watch requests; manual refresh still works.
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
        }
        finally
        {
            await RunOnUiAsync(() =>
            {
                if (!_disposed)
                {
                    _explorerState.IsLoadingFiles = false;
                }
            }, CancellationToken.None).ConfigureAwait(false);
            NotifyChanged();
        }
    }

    /// <summary>Lazily expands a remote directory node in <see cref="AwExplorerPanelState"/>.</summary>
    public async Task ExpandRemoteDirectoryAsync(
        string hostId,
        AwFileTreeNode node,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (_disposed || !node.IsDirectory || string.IsNullOrWhiteSpace(hostId))
        {
            return;
        }

        await RunOnUiAsync(() => node.IsLoadingChildren = true, cancellationToken).ConfigureAwait(false);
        try
        {
            var entries = await ListFilesAsync(hostId, node.FullPath, cancellationToken).ConfigureAwait(false);
            var rootPath = _explorerState.ProjectPath ?? string.Empty;
            var children = BuildRemoteTreeNodes(entries, rootPath, node.Depth + 1);

            await RunOnUiAsync(() =>
            {
                node.Children.Clear();
                foreach (var child in children)
                {
                    node.Children.Add(child);
                }

                node.HasUnloadedChildren = false;
                node.IsExpanded = true;
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
        }
        finally
        {
            await RunOnUiAsync(() => node.IsLoadingChildren = false, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Creates a live <see cref="AwRemoteAgentGuiTabView"/> tab content handle for an agent session hosted on
    /// <see cref="Project.RemoteHost"/> and attaches to the host's ACP conversation stream.
    /// </summary>
    public IAwTabContent CreateRemoteAgentTabContent(
        Project project,
        ProjectItem item,
        Action? onSwitchToHostDevice = null,
        Action<string>? onCopyMessageText = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(item);

        var hostId = project.RemoteHost?.Trim() ?? string.Empty;
        var peer = string.IsNullOrWhiteSpace(hostId) ? null : _clientRuntime.Hosts.Find(hostId);
        var isCloud = _clientRuntime.IsCloudHost(hostId);
        var requestedAgentId = string.IsNullOrWhiteSpace(item.AgentId) ? "claude" : item.AgentId.Trim();
        var definition = _agentCatalog?.Find(requestedAgentId);

        var remoteState = new AwRemoteAgentGuiTabState
        {
            IsCloudHost = isCloud,
            HostName = !string.IsNullOrWhiteSpace(peer?.Name) ? peer.Name : hostId,
            HostConnectionDetail = isCloud ? "Octopus Cloud" : "Paired Remote Host",
            LifecycleState = AwRemoteLifecycleState.Connecting,
        };

        remoteState.Session.AgentId = definition?.Id ?? requestedAgentId;
        remoteState.Session.AgentName = definition?.Name ?? item.DisplayTitle;
        remoteState.Session.AcpProtocolBadgeText = "ACP";
        remoteState.Session.WorkingDirectory = !string.IsNullOrWhiteSpace(item.WorkingDirectory)
            ? item.WorkingDirectory
            : project.Path;
        remoteState.Session.LocalPathActionsEnabled = false;

        var sessionKey = (hostId, item.Id);
        var sessionEntry = new RemoteAgentSessionEntry(hostId, item.Id, remoteState);
        _remoteSessions[sessionKey] = sessionEntry;

        _ = AttachRemoteConversationAsync(hostId, item.Id, remoteState, reconnect: false);

        AwRemoteAgentGuiTabView CreateRemoteView() => new()
        {
            State = remoteState,
            MarkdownServices = AwMarkdownServicesFactory.Shared,
            OnSwitchToHostDevice = onSwitchToHostDevice,
            OnCopyMessageText = onCopyMessageText,
            OnReconnect = () => { _ = AttachRemoteConversationAsync(hostId, item.Id, remoteState, reconnect: true); },
            OnSend = payload => { _ = SendRemotePromptAsync(hostId, item.Id, payload, remoteState); },
            OnStop = () => { _ = CancelRemoteTurnAsync(hostId, item.Id); },
        };

        var view = CreateRemoteView();
        return new AwTabContentHandle(
            item.Id,
            ProjectItemKind.Agent,
            view,
            hasRunningChild: () => Task.FromResult(remoteState.Session.IsBusy),
            onRelease: async () =>
            {
                _remoteSessions.TryRemove(sessionKey, out _);
                if (!string.IsNullOrWhiteSpace(hostId) && _clientRuntime.ClientOf(hostId) is { } activeClient)
                {
                    try
                    {
                        await activeClient.DetachConversationAsync(item.Id, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                    }
                }
            },
            viewFactory: CreateRemoteView);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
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
        }

        foreach (var attached in _attachedHosts.Values)
        {
            attached.Dispose();
        }

        _attachedHosts.Clear();
        _remoteSessions.Clear();
    }

    private async Task<RemoteHostClient?> EnsureConnectedClientAsync(
        string hostId,
        bool isCloud,
        CancellationToken cancellationToken)
    {
        if (_clientRuntime.ClientOf(hostId) is { } existing)
        {
            return existing;
        }

        return isCloud
            ? await _clientRuntime.ConnectCloudAsync(hostId, cancellationToken).ConfigureAwait(false)
            : await _clientRuntime.ConnectAsync(hostId).ConfigureAwait(false);
    }

    private void EnsureClientAttached(string hostId, RemoteHostClient client)
    {
        if (_attachedHosts.TryGetValue(hostId, out var existing))
        {
            if (ReferenceEquals(existing.Client, client))
            {
                return;
            }

            if (_attachedHosts.TryRemove(hostId, out var stale))
            {
                stale.Dispose();
            }
        }

        IDisposable? watchAttachment = null;
        if (_fileWatchBridge is not null)
        {
            try
            {
                watchAttachment = _fileWatchBridge.AttachClient(client);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        Action workspaceChangedHandler = () =>
        {
            if (!_disposed)
            {
                _ = Task.Run(() => ImportHostProjectsAsync(hostId, _disposeCts.Token), CancellationToken.None);
            }
        };

        Action<AcpUpdateMessage> acpUpdatedHandler = update =>
        {
            if (_disposed || update is null || string.IsNullOrWhiteSpace(update.ItemId))
            {
                return;
            }

            if (_remoteSessions.TryGetValue((hostId, update.ItemId), out var entry))
            {
                RunOnUi(() => ApplyAcpUpdate(entry, update));
            }
        };

        client.WorkspaceChanged += workspaceChangedHandler;
        client.AcpUpdated += acpUpdatedHandler;

        var attached = new AttachedHostClient(client, watchAttachment, workspaceChangedHandler, acpUpdatedHandler);
        if (!_attachedHosts.TryAdd(hostId, attached))
        {
            attached.Dispose();
        }
    }

    private async Task<RemoteHostSyncResult> ImportHostProjectsCoreAsync(
        string hostId,
        RemoteHostClient client,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<ProjectMessage> remoteProjects;
        IReadOnlyList<ProjectGroupMessage>? remoteGroups = null;

        try
        {
            var payload = await client.ListProjectsWithGroupsAsync(cancellationToken).ConfigureAwait(false);
            remoteProjects = payload.Projects ?? [];
            remoteGroups = payload.Groups;
        }
        catch (Exception)
        {
            remoteProjects = await client.ListProjectsAsync(cancellationToken).ConfigureAwait(false);
        }

        var projectSnapshots = new List<RemoteProjectSnapshot>(remoteProjects.Count);
        foreach (var rp in remoteProjects)
        {
            if (string.IsNullOrWhiteSpace(rp.Id))
            {
                continue;
            }

            var workspaces = rp.Workspaces?
                .Select(static ws => new ProjectWorkspace
                {
                    Id = ws.Id,
                    Name = ws.Name,
                    Branch = ws.Branch,
                    Path = ws.Path,
                    BaseRef = ws.BaseRef,
                    IsDelegated = ws.IsDelegated,
                })
                .ToList();

            var sortMode = string.Equals(rp.ItemSortMode, "manual", StringComparison.OrdinalIgnoreCase)
                ? ProjectItemSortMode.Manual
                : ProjectItemSortMode.Auto;

            projectSnapshots.Add(new RemoteProjectSnapshot(
                RemoteId: rp.Id,
                Path: rp.Path,
                Name: string.IsNullOrWhiteSpace(rp.Name) ? ExtractRemoteName(rp.Path) : rp.Name,
                Color: rp.Color,
                Icon: rp.Icon,
                RemoteImage: rp.Image,
                CachedImage: null,
                RemoteGroupId: rp.GroupId,
                Workspaces: workspaces,
                ItemSortMode: sortMode,
                PinnedItemIds: rp.PinnedItemIds,
                ManualItemOrder: rp.ManualItemOrder));
        }

        IReadOnlyList<RemoteProjectGroupSnapshot>? groupSnapshots = remoteGroups?
            .Where(static g => !string.IsNullOrWhiteSpace(g.Id))
            .Select(static g => new RemoteProjectGroupSnapshot(g.Id, g.Name, g.Color, g.MergeWorkspaces))
            .ToList();

        var syncResult = new RemoteHostSyncResult(0, 0, 0, new Dictionary<string, Project>(StringComparer.Ordinal));
        await RunOnUiAsync(() =>
        {
            if (!_disposed)
            {
                syncResult = _projects.SyncRemoteHost(hostId, projectSnapshots, groupSnapshots);
            }
        }, cancellationToken).ConfigureAwait(false);

        foreach (var (remoteProjectId, localMirror) in syncResult.ProjectsByRemoteId)
        {
            if (_disposed)
            {
                break;
            }

            try
            {
                var remoteItems = await client.ListItemsAsync(remoteProjectId, cancellationToken).ConfigureAwait(false);
                await RunOnUiAsync(() =>
                {
                    if (_disposed)
                    {
                        return;
                    }

                    SyncMirroredItems(hostId, localMirror, remoteItems);
                }, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }

        return syncResult;
    }

    private void SyncMirroredItems(string hostId, Project mirrorProject, IReadOnlyList<ItemMessage> remoteItems)
    {
        var existingIds = mirrorProject.Items
            .Select(static i => i.Id)
            .ToHashSet(StringComparer.Ordinal);
        var remoteOrder = new List<string>(remoteItems.Count);
        var knownIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var rm in remoteItems)
        {
            if (string.IsNullOrWhiteSpace(rm.Id))
            {
                continue;
            }

            remoteOrder.Add(rm.Id);
            knownIds.Add(rm.Id);

            if (!existingIds.Contains(rm.Id))
            {
                var kind = string.Equals(rm.Kind, ItemKinds.Agent, StringComparison.OrdinalIgnoreCase)
                    ? ProjectItemKind.Agent
                    : ProjectItemKind.Terminal;
                var surface = string.Equals(rm.Surface, ItemSurfaces.Gui, StringComparison.OrdinalIgnoreCase)
                    ? AgentSurface.Gui
                    : AgentSurface.Terminal;

                var item = new ProjectItem
                {
                    Id = rm.Id,
                    Kind = kind,
                    Title = string.IsNullOrWhiteSpace(rm.Title) ? (rm.AgentId ?? rm.Id) : rm.Title,
                    AgentId = rm.AgentId,
                    Surface = kind == ProjectItemKind.Agent ? surface : null,
                    WorkspaceId = rm.WorkspaceId,
                    ParentItemId = rm.ParentItemId,
                    RemoteHostId = hostId,
                };
                _projects.AddItem(mirrorProject, item, activate: false);
            }

            _activityService?.ReportRemote(rm.Id, MapRemoteActivity(rm.Activity));
        }

        _projects.ReconcileRemoteItemOrder(mirrorProject, remoteOrder);
        _projects.ReconcileRememberedRemoteState(mirrorProject, knownIds);
    }

    private async Task AttachRemoteConversationAsync(
        string hostId,
        string itemId,
        AwRemoteAgentGuiTabState remoteState,
        bool reconnect)
    {
        if (_disposed || string.IsNullOrWhiteSpace(hostId) || string.IsNullOrWhiteSpace(itemId))
        {
            return;
        }

        RunOnUi(() =>
        {
            remoteState.LifecycleState = AwRemoteLifecycleState.Connecting;
            remoteState.Session.ErrorBanner = null;
        });

        try
        {
            var ct = _disposeCts.Token;
            var client = await EnsureConnectedClientAsync(
                hostId,
                isCloud: _clientRuntime.IsCloudHost(hostId),
                ct).ConfigureAwait(false);
            if (client is null)
            {
                RunOnUi(() => remoteState.LifecycleState = AwRemoteLifecycleState.Offline);
                return;
            }

            EnsureClientAttached(hostId, client);
            var snapshot = await client.AttachConversationAsync(itemId, tunnelProvider: null, reconnect, ct).ConfigureAwait(false);

            RunOnUi(() =>
            {
                if (_disposed)
                {
                    return;
                }

                ApplyAcpSnapshot(remoteState, snapshot);
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            RunOnUi(() =>
            {
                if (_disposed)
                {
                    return;
                }

                remoteState.LifecycleState = AwRemoteLifecycleState.Offline;
                remoteState.Session.ErrorBanner = ex.Message;
            });
        }
    }

    private async Task SendRemotePromptAsync(
        string hostId,
        string itemId,
        AwComposerSendPayload payload,
        AwRemoteAgentGuiTabState remoteState)
    {
        if (_disposed || payload is null || string.IsNullOrWhiteSpace(payload.Text))
        {
            return;
        }

        try
        {
            var ct = _disposeCts.Token;
            var client = await EnsureConnectedClientAsync(
                hostId,
                isCloud: _clientRuntime.IsCloudHost(hostId),
                ct).ConfigureAwait(false);
            if (client is null)
            {
                RunOnUi(() => remoteState.LifecycleState = AwRemoteLifecycleState.Offline);
                return;
            }

            EnsureClientAttached(hostId, client);
            var attachmentPaths = payload.Attachments
                .Select(static a => a.FullPath)
                .OfType<string>()
                .Where(static p => !string.IsNullOrWhiteSpace(p))
                .ToList();
            await client.SendPromptAsync(
                itemId,
                payload.Text,
                attachmentPaths.Count > 0 ? attachmentPaths : null,
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            RunOnUi(() =>
            {
                if (!_disposed)
                {
                    remoteState.Session.ErrorBanner = ex.Message;
                }
            });
        }
    }

    private async Task CancelRemoteTurnAsync(string hostId, string itemId)
    {
        if (_disposed || string.IsNullOrWhiteSpace(hostId) || string.IsNullOrWhiteSpace(itemId))
        {
            return;
        }

        if (_clientRuntime.ClientOf(hostId) is not { } client)
        {
            return;
        }

        try
        {
            await client.CancelTurnAsync(itemId, _disposeCts.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    private void ApplyAcpSnapshot(AwRemoteAgentGuiTabState remoteState, AcpSnapshotMessage snapshot)
    {
        remoteState.LifecycleState = AwRemoteLifecycleState.Connected;
        if (!string.IsNullOrWhiteSpace(snapshot.AgentId))
        {
            remoteState.Session.AgentId = snapshot.AgentId;
        }

        if (!string.IsNullOrWhiteSpace(snapshot.AgentName))
        {
            remoteState.Session.AgentName = snapshot.AgentName;
        }

        ApplyAcpStateString(remoteState.Session, snapshot.ItemId, snapshot.State, snapshot.StatusDetail, snapshot.ErrorText);

        remoteState.Session.Messages.Clear();
        foreach (var entry in snapshot.Entries)
        {
            remoteState.Session.Messages.Add(CreateTimelineMessage(entry, remoteState.Session));
        }
    }

    private void ApplyAcpUpdate(RemoteAgentSessionEntry sessionEntry, AcpUpdateMessage update)
    {
        var session = sessionEntry.State.Session;
        sessionEntry.State.LifecycleState = AwRemoteLifecycleState.Connected;

        if (!string.IsNullOrWhiteSpace(update.AgentId))
        {
            session.AgentId = update.AgentId;
        }

        if (!string.IsNullOrWhiteSpace(update.AgentName))
        {
            session.AgentName = update.AgentName;
        }

        if (update.State is not null || update.StatusDetail is not null || update.ErrorText is not null)
        {
            ApplyAcpStateString(session, update.ItemId, update.State, update.StatusDetail, update.ErrorText);
        }

        if (update.Removed is { Count: > 0 })
        {
            var removedSet = new HashSet<string>(update.Removed, StringComparer.Ordinal);
            for (var i = session.Messages.Count - 1; i >= 0; i--)
            {
                if (removedSet.Contains(session.Messages[i].Id))
                {
                    session.Messages.RemoveAt(i);
                }
            }
        }

        if (update.Upserts is { Count: > 0 })
        {
            foreach (var upsert in update.Upserts)
            {
                UpsertTimelineMessage(session, upsert);
            }
        }

        if (update.BlockDeltas is { Count: > 0 })
        {
            foreach (var delta in update.BlockDeltas)
            {
                ApplyBlockDelta(session, delta);
            }
        }
    }

    private void ApplyAcpStateString(
        AwAgentGuiTabState session,
        string itemId,
        string? acpState,
        string? statusDetail,
        string? errorText)
    {
        if (acpState is not null)
        {
            var isBusy = string.Equals(acpState, AcpStates.Working, StringComparison.OrdinalIgnoreCase)
                || string.Equals(acpState, AcpStates.Connecting, StringComparison.OrdinalIgnoreCase);
            session.IsBusy = isBusy;

            if (_activityService is not null)
            {
                var mapped = string.Equals(acpState, AcpStates.Working, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(acpState, AcpStates.Connecting, StringComparison.OrdinalIgnoreCase)
                    ? ItemActivity.Working
                    : string.Equals(acpState, AcpStates.Waiting, StringComparison.OrdinalIgnoreCase)
                        ? ItemActivity.Waiting
                        : string.Equals(acpState, AcpStates.Error, StringComparison.OrdinalIgnoreCase)
                            ? ItemActivity.Error
                            : ItemActivity.Idle;
                _activityService.ReportRemote(itemId, mapped);
            }
        }

        if (statusDetail is not null)
        {
            session.StatusText = statusDetail;
        }

        if (errorText is not null)
        {
            session.ErrorBanner = string.IsNullOrWhiteSpace(errorText) ? null : errorText;
        }
    }

    private static void UpsertTimelineMessage(AwAgentGuiTabState session, AcpEntryMessage entry)
    {
        var existingIndex = -1;
        for (var i = 0; i < session.Messages.Count; i++)
        {
            if (string.Equals(session.Messages[i].Id, entry.Id, StringComparison.Ordinal))
            {
                existingIndex = i;
                break;
            }
        }

        var mapped = CreateTimelineMessage(entry, session);
        if (existingIndex >= 0)
        {
            session.Messages[existingIndex] = mapped;
            return;
        }

        if (!string.IsNullOrWhiteSpace(entry.AfterId))
        {
            for (var i = 0; i < session.Messages.Count; i++)
            {
                if (string.Equals(session.Messages[i].Id, entry.AfterId, StringComparison.Ordinal))
                {
                    session.Messages.Insert(i + 1, mapped);
                    return;
                }
            }
        }

        session.Messages.Add(mapped);
    }

    private static void ApplyBlockDelta(AwAgentGuiTabState session, AcpBlockDeltaMessage delta)
    {
        if (string.IsNullOrWhiteSpace(delta.EntryId) || string.IsNullOrEmpty(delta.AppendText))
        {
            return;
        }

        var target = session.Messages.FirstOrDefault(m => string.Equals(m.Id, delta.EntryId, StringComparison.Ordinal));
        if (target is null)
        {
            target = new AwTimelineMessageItem
            {
                Id = delta.EntryId,
                Kind = AwTimelineItemKind.Assistant,
                AgentId = session.AgentId,
                AuthorName = session.AgentName,
                IsStreaming = delta.IsStreaming ?? true,
            };
            session.Messages.Add(target);
        }

        if (string.Equals(delta.Kind, AcpBlockKinds.Thought, StringComparison.OrdinalIgnoreCase))
        {
            target.ThinkingText += delta.AppendText;
        }
        else
        {
            target.MarkdownText += delta.AppendText;
            target.Text += delta.AppendText;
        }

        if (delta.IsStreaming is { } streaming)
        {
            target.IsStreaming = streaming;
        }
    }

    private static AwTimelineMessageItem CreateTimelineMessage(AcpEntryMessage entry, AwAgentGuiTabState session)
    {
        var kind = entry.Kind switch
        {
            AcpEntryKinds.User => AwTimelineItemKind.User,
            AcpEntryKinds.Permission or AcpEntryKinds.Question => AwTimelineItemKind.Approval,
            AcpEntryKinds.AgentSwitch => AwTimelineItemKind.System,
            _ => !string.IsNullOrWhiteSpace(entry.ErrorText) ? AwTimelineItemKind.Error : AwTimelineItemKind.Assistant,
        };

        var markdown = BuildEntryMarkdown(entry);
        var thinking = BuildEntryThinking(entry);
        return new AwTimelineMessageItem
        {
            Id = string.IsNullOrWhiteSpace(entry.Id) ? Guid.NewGuid().ToString("N")[..8] : entry.Id,
            Kind = kind,
            AgentId = entry.AgentId ?? session.AgentId,
            AuthorName = kind == AwTimelineItemKind.User ? "You" : (entry.AgentName ?? session.AgentName),
            Text = entry.Text ?? markdown,
            MarkdownText = markdown,
            ThinkingText = thinking,
            IsStreaming = entry.IsStreaming,
            LiveStatusText = entry.Duration ?? string.Empty,
        };
    }

    private static string BuildEntryMarkdown(AcpEntryMessage entry)
    {
        if (entry.Blocks is { Count: > 0 })
        {
            var sb = new StringBuilder();
            foreach (var block in entry.Blocks)
            {
                if (string.Equals(block.Kind, AcpBlockKinds.Markdown, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrEmpty(block.Text))
                {
                    if (sb.Length > 0)
                    {
                        sb.Append("\n\n");
                    }

                    sb.Append(block.Text);
                }
            }

            if (sb.Length > 0)
            {
                return sb.ToString();
            }
        }

        if (!string.IsNullOrWhiteSpace(entry.Text))
        {
            return entry.Text;
        }

        return entry.ErrorText ?? string.Empty;
    }

    private static string BuildEntryThinking(AcpEntryMessage entry)
    {
        if (entry.Blocks is { Count: > 0 })
        {
            var sb = new StringBuilder();
            foreach (var block in entry.Blocks)
            {
                if (string.Equals(block.Kind, AcpBlockKinds.Thought, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrEmpty(block.Text))
                {
                    if (sb.Length > 0)
                    {
                        sb.Append('\n');
                    }

                    sb.Append(block.Text);
                }
            }

            if (sb.Length > 0)
            {
                return sb.ToString();
            }
        }

        return entry.Thought ?? string.Empty;
    }

    private static List<AwFileTreeNode> BuildRemoteTreeNodes(
        IReadOnlyList<FileEntryMessage> entries,
        string rootPath,
        int depth)
    {
        var normalizedRoot = rootPath.TrimEnd('/', '\\');
        var sorted = entries
            .OrderByDescending(static e => e.IsDirectory)
            .ThenBy(static e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var nodes = new List<AwFileTreeNode>(sorted.Count);
        foreach (var entry in sorted)
        {
            var fullPath = string.IsNullOrWhiteSpace(entry.Path)
                ? (string.IsNullOrWhiteSpace(normalizedRoot) ? entry.Name : $"{normalizedRoot}/{entry.Name}")
                : entry.Path;
            var relativePath = fullPath.StartsWith(normalizedRoot + "/", StringComparison.Ordinal)
                ? fullPath[(normalizedRoot.Length + 1)..]
                : entry.Name;

            var node = new AwFileTreeNode(
                fullPath: fullPath,
                name: entry.Name,
                relativePath: relativePath,
                isDirectory: entry.IsDirectory,
                depth: depth)
            {
                HasUnloadedChildren = entry.IsDirectory,
            };
            nodes.Add(node);
        }

        return nodes;
    }

    private static ItemActivity MapRemoteActivity(string? activity)
    {
        if (string.Equals(activity, ItemActivities.Working, StringComparison.OrdinalIgnoreCase))
        {
            return ItemActivity.Working;
        }

        if (string.Equals(activity, ItemActivities.Waiting, StringComparison.OrdinalIgnoreCase))
        {
            return ItemActivity.Waiting;
        }

        if (string.Equals(activity, ItemActivities.Error, StringComparison.OrdinalIgnoreCase))
        {
            return ItemActivity.Error;
        }

        return ItemActivity.Idle;
    }

    private static string ExtractRemoteName(string remotePath)
    {
        var trimmed = remotePath.TrimEnd('/', '\\');
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return remotePath;
        }

        var idx = trimmed.LastIndexOfAny(['/', '\\']);
        return idx >= 0 && idx + 1 < trimmed.Length ? trimmed[(idx + 1)..] : trimmed;
    }

    private void RunOnUi(Action action)
    {
        if (_dispatcher is null || _dispatcher.CheckAccess())
        {
            action();
            return;
        }

        _dispatcher.Post(action);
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

    private sealed record RemoteAgentSessionEntry(string HostId, string ItemId, AwRemoteAgentGuiTabState State);

    private sealed class AttachedHostClient(
        RemoteHostClient client,
        IDisposable? watchAttachment,
        Action workspaceChangedHandler,
        Action<AcpUpdateMessage> acpUpdatedHandler) : IDisposable
    {
        public RemoteHostClient Client { get; } = client;

        public void Dispose()
        {
            Client.WorkspaceChanged -= workspaceChangedHandler;
            Client.AcpUpdated -= acpUpdatedHandler;
            watchAttachment?.Dispose();
        }
    }
}
