using Octopus.Remote.Protocol;

namespace Octopus.Remote.Host;

/// <summary>
/// The authenticated peer that sent a prompt. The host reads it from the transport handshake, never from the prompt
/// text, so a caller cannot rename the device its work is attributed to.
/// </summary>
public sealed record PromptSenderContext(string DeviceId, string DeviceName);

/// <summary>
/// Per-session loopback proxy endpoints allocated by <see cref="TeamGatewayLoopbackProxy"/> for a team member's
/// agent session (<c>(sessionId, accountId)</c> isolation). Passed from <see cref="HostConnection"/> to
/// <see cref="IHostWorkspace"/> on <c>item/create</c> and <c>session/restart</c> so the launched agent process
/// routes all Anthropic/OpenAI traffic through the loopback proxy attributed strictly to <see cref="AccountId"/>.
/// </summary>
public sealed record TeamSessionProxyContext(
    string TeamId,
    string AccountId,
    string GrantToken,
    string AnthropicBaseUrl,
    string OpenAiBaseUrl);

/// <summary>
/// This computer's projects, items and terminals as a connected device may use them. The app implements it; calls
/// arrive on any thread and the implementation goes to wherever its own state lives. An id that does not exist is
/// answered with a <see cref="RemoteException"/> of <see cref="RemoteMethods.NotFound"/>.
/// </summary>
public interface IHostWorkspace
{
    HostInfoMessage Info { get; }
    Task<IReadOnlyList<ProjectMessage>> ListProjectsAsync();
    /// <summary>Desktop project groups in rail order; empty when no groups exist or unsupported.</summary>
    Task<IReadOnlyList<ProjectGroupMessage>> ListProjectGroupsAsync() => Task.FromResult<IReadOnlyList<ProjectGroupMessage>>([]);
    Task<ProjectGroupMessage> CreateProjectGroupAsync(CreateProjectGroupMessage request) => throw NoProjectGroups();
    Task<ProjectGroupMessage> UpdateProjectGroupAsync(UpdateProjectGroupMessage request) => throw NoProjectGroups();
    Task DeleteProjectGroupAsync(string groupId) => throw NoProjectGroups();
    Task SetProjectGroupAsync(string projectId, string? groupId) => throw NoProjectGroups();
    /// <summary>Adds a folder of this computer as a project, or returns the project that folder already is.</summary>
    Task<ProjectMessage> CreateProjectAsync(CreateProjectMessage request);
    /// <summary>Reads the custom picture thumbnail of a project (<see cref="ProjectMessage.Image"/>); null when the project has none.</summary>
    Task<ProjectIconMessage?> GetProjectIconAsync(string projectId) => Task.FromResult<ProjectIconMessage?>(null);
    Task<IReadOnlyList<ItemMessage>> ListItemsAsync(string projectId);
    /// <summary>Adds a terminal or agent to a project without bringing it to the front of this computer's window.</summary>
    Task<ItemMessage> CreateItemAsync(CreateItemMessage request);
    /// <summary>Adds a terminal or agent with optional per-session Team Gateway loopback proxy endpoints.</summary>
    Task<ItemMessage> CreateItemAsync(CreateItemMessage request, TeamSessionProxyContext? teamProxy) => CreateItemAsync(request);
    Task RemoveItemAsync(string itemId);
    Task RenameItemAsync(string itemId, string? title);
    /// <summary>Returns git branches and optional GitHub issues/PRs available for creating a branch workspace in a project.</summary>
    Task<WorkspaceOptionsMessage> GetWorkspaceOptionsAsync(string projectId) => Task.FromResult(new WorkspaceOptionsMessage());
    /// <summary>As <see cref="GetWorkspaceOptionsAsync(string)"/>, optionally fetching first (workspaces.v2).</summary>
    Task<WorkspaceOptionsMessage> GetWorkspaceOptionsAsync(WorkspaceOptionsRequestMessage request) => GetWorkspaceOptionsAsync(request.ProjectId);
    /// <summary>Removes a branch workspace after this host's own checks; without force, kept when it holds work or runs sessions.</summary>
    Task<RemoveWorkspaceResultMessage> RemoveWorkspaceAsync(RemoveWorkspaceMessage request) =>
        throw new RemoteException(RemoteProtocol.MethodNotFound, "Removing branch workspaces is not supported by this host.");
    /// <summary>The git state of one branch workspace.</summary>
    Task<WorkspaceStatusMessage> GetWorkspaceStatusAsync(WorkspaceRefMessage request) =>
        throw new RemoteException(RemoteProtocol.MethodNotFound, "Workspace status is not supported by this host.");
    /// <summary>Clones a repository with this computer's credentials into its repository folder and adds it as a project.</summary>
    Task<ProjectMessage> CloneRepositoryAsync(RepoCloneMessage request) =>
        throw new RemoteException(RemoteProtocol.MethodNotFound, "Cloning repositories is not supported by this host.");
    /// <summary>The branch and tag tips of a project's repository.</summary>
    Task<RepoRefsMessage> GetRepositoryRefsAsync(RepoRefsRequestMessage request) =>
        throw new RemoteException(RemoteProtocol.MethodNotFound, "Repository refs are not supported by this host.");
    /// <summary>Fetches the bundle at <paramref name="bundlePath"/> into a project, or clones a new project from it.</summary>
    Task<RepoImportResultMessage> ImportBundleAsync(RepoImportBundleMessage request, string bundlePath) =>
        throw new RemoteException(RemoteProtocol.MethodNotFound, "Importing bundles is not supported by this host.");
    /// <summary>
    /// Bundles a branch workspace's commits the client lacks into <c>BundlePath</c> (null when it has them all),
    /// committing uncommitted work first when asked.
    /// </summary>
    Task<(WorkspaceExportMessage Result, string? BundlePath)> ExportWorkspaceAsync(WorkspaceExportRequestMessage request) =>
        throw new RemoteException(RemoteProtocol.MethodNotFound, "Exporting branch workspaces is not supported by this host.");
    /// <summary>Records on this execution host that the originating device fetched up to <see cref="WorkspaceMarkFetchedMessage.HeadSha"/>.</summary>
    Task MarkWorkspaceFetchedAsync(WorkspaceMarkFetchedMessage request) => Task.CompletedTask;
    /// <summary>Asks this controller host to fetch a remote device workspace back into its local repository.</summary>
    Task<WorkspaceFetchBackResultMessage> FetchBackWorkspaceAsync(WorkspaceFetchBackMessage request) =>
        throw new RemoteException(RemoteProtocol.MethodNotFound, "Fetching remote device workspaces back is not supported by this host.");
    /// <summary>Creates an isolated git worktree workspace under <c>~/.octopus/workspaces/&lt;project&gt;/&lt;branch&gt;</c> on this host.</summary>
    Task<WorkspaceMessage> CreateWorkspaceAsync(CreateWorkspaceMessage request) =>
        throw new RemoteException(RemoteProtocol.MethodNotFound, "Branch workspaces are not supported by this host.");
    Task<IReadOnlyList<AgentMessage>> ListAgentsAsync();
    /// <summary>Lists installed and enabled agents; when <paramref name="rescan"/> is true, re-scans installed agents on the host first.</summary>
    Task<IReadOnlyList<AgentMessage>> ListAgentsAsync(bool rescan, CancellationToken cancellationToken = default) => ListAgentsAsync();

    /// <summary>
    /// Shows an item's terminal to a device: starts its program when it does not run yet (in a terminal of the given
    /// size), takes the terminal's state and reports everything after it to <paramref name="sink"/>.
    /// </summary>
    Task<ISessionAttachment> AttachAsync(string itemId, int columns, int rows, bool nativeSnapshot, bool claimSize, ISessionSink sink);

    /// <summary>
    /// Attaches to an item's terminal, optionally resuming from <paramref name="resumeFrom"/> in the session's 1 MiB
    /// history ring buffer without encoding a snapshot when the missed range is still available (v2).
    /// </summary>
    Task<ISessionAttachment> AttachAsync(string itemId, int columns, int rows, bool nativeSnapshot, bool claimSize, ISessionSink sink, ulong? resumeFrom) =>
        AttachAsync(itemId, columns, rows, nativeSnapshot, claimSize, sink);

    /// <summary>
    /// Attaches to an item's terminal, additionally indicating whether the attaching device handles OSC 52 clipboard writes.
    /// </summary>
    Task<ISessionAttachment> AttachAsync(string itemId, int columns, int rows, bool nativeSnapshot, bool claimSize, ISessionSink sink, ulong? resumeFrom, bool supportsClipboardWrite) =>
        AttachAsync(itemId, columns, rows, nativeSnapshot, claimSize, sink, resumeFrom);

    /// <summary>
    /// Attaches to an item's terminal, optionally restoring/refreshing a tunneled local provider before starting a restored session.
    /// </summary>
    Task<ISessionAttachment> AttachAsync(string itemId, int columns, int rows, bool nativeSnapshot, bool claimSize, ISessionSink sink, ulong? resumeFrom, bool supportsClipboardWrite, LlmTunnelProviderMessage? tunnelProvider) =>
        AttachAsync(itemId, columns, rows, nativeSnapshot, claimSize, sink, resumeFrom, supportsClipboardWrite);

    Task RestartAsync(string itemId);

    /// <summary>Restarts an item's terminal, optionally restoring/refreshing a tunneled local provider before relaunching.</summary>
    Task RestartAsync(string itemId, LlmTunnelProviderMessage? tunnelProvider) => RestartAsync(itemId);

    /// <summary>Restarts an item's terminal with optional per-session Team Gateway loopback proxy endpoints.</summary>
    Task RestartAsync(string itemId, LlmTunnelProviderMessage? tunnelProvider, TeamSessionProxyContext? teamProxy) =>
        RestartAsync(itemId, tunnelProvider);

    /// <summary>True when active Team Enforced Policy disallows workspace git bundle export (<c>workspace/export</c>, <c>repo/bundleRead</c>).</summary>
    bool IsWorkspaceExportDisallowed(string? projectId = null) => false;

    /// <summary>True when active Team Enforced Policy disallows host configuration snapshot export/import.</summary>
    bool IsHostConfigExportDisallowed() => false;

    // Files. A path outside every project's folder is answered with RemoteMethods.NotAllowed.
    Task<string> ResolveAsync(string path);
    Task<IReadOnlyList<FileEntryMessage>> ListAsync(string directory);
    Task<bool> ExistsAsync(string path);
    /// <summary>A piece of a file and the file's whole size.</summary>
    Task<(byte[] Data, long Size)> ReadAsync(string path, long offset, int length);
    /// <summary>Opens a file once for sequential streaming reads; returns null when the host prefers chunked <see cref="ReadAsync"/>.</summary>
    Task<(Stream Stream, long Size)?> OpenReadStreamAsync(string path, CancellationToken cancellationToken = default) =>
        Task.FromResult<(Stream Stream, long Size)?>(null);
    /// <summary>One piece of a write; the file is replaced when <paramref name="last"/> arrives.</summary>
    Task WriteAsync(string path, string upload, byte[] data, bool last);
    /// <summary>Zero-copy overload for streaming writes backed by pooled buffers.</summary>
    Task WriteAsync(string path, string upload, ReadOnlyMemory<byte> data, bool last) =>
        WriteAsync(path, upload, data.IsEmpty ? [] : data.ToArray(), last);
    /// <summary>Aborts an unfinished write for <paramref name="upload"/>, closing any open handle and deleting its temporary file.</summary>
    Task AbortWriteAsync(string path, string upload) => Task.CompletedTask;
    Task CreateFileAsync(string path);
    Task CreateDirectoryAsync(string path);
    Task RenameAsync(string path, string newPath);
    Task DeleteAsync(string path, bool isDirectory);
    /// <summary>Calls <paramref name="changed"/> (on any thread) whenever something under the folder changes, until the result is disposed.</summary>
    Task<IDisposable> WatchAsync(string folder, Action changed);
    /// <summary>
    /// As <see cref="WatchAsync(string, Action)"/>, forwarding debounced changed paths when available (null on broad/overflowed bursts).
    /// </summary>
    Task<IDisposable> WatchAsync(string folder, Action<IReadOnlyList<string>?> changedWithPaths) =>
        WatchAsync(folder, () => changedWithPaths(null));
    /// <summary>Lists folders anywhere on the host (directories only, no files) for choosing a project folder.</summary>
    Task<BrowseFolderResultMessage> BrowseFolderAsync(BrowseFolderMessage request);
    /// <summary>Creates an empty folder inside <see cref="CreateBrowseFolderMessage.ParentPath"/> and returns its full path.</summary>
    Task<string> BrowseCreateDirectoryAsync(CreateBrowseFolderMessage request);
    /// <summary>A call of this computer's git service on a repository inside a project: arguments and result as JSON.</summary>
    Task<string> GitAsync(string method, string arguments);

    // GUI conversations (AcpMessages.cs). A host that shows none refuses every call; the app's workspace overrides them.

    /// <summary>
    /// Shows a GUI conversation to a device: returns how it is now and reports every later change to
    /// <paramref name="updated"/> (on any thread, in order, without <see cref="AcpUpdateMessage.Sequence"/>, which the
    /// connection numbers) until the result is disposed. An item that is not a GUI conversation is answered with
    /// <see cref="RemoteMethods.NotAllowed"/>.
    /// </summary>
    Task<IAcpAttachment> AttachConversationAsync(string itemId, Action<AcpUpdateMessage> updated) => throw NoConversations();

    /// <summary>
    /// Shows a GUI conversation to a device, optionally restoring/refreshing a tunneled local provider before starting or
    /// resuming the underlying ACP agent process.
    /// </summary>
    Task<IAcpAttachment> AttachConversationAsync(string itemId, Action<AcpUpdateMessage> updated, LlmTunnelProviderMessage? tunnelProvider) =>
        AttachConversationAsync(itemId, updated);

    /// <summary>
    /// Shows a GUI conversation to a device, optionally restoring/refreshing a tunneled local provider and requesting
    /// reconnection when the host's ACP session is disconnected, errored, or waiting for auth.
    /// </summary>
    Task<IAcpAttachment> AttachConversationAsync(string itemId, Action<AcpUpdateMessage> updated, LlmTunnelProviderMessage? tunnelProvider, bool reconnect) =>
        AttachConversationAsync(itemId, updated, tunnelProvider);
    /// <summary>Reads an older page of the conversation without changing its live subscription.</summary>
    Task<AcpHistoryMessage> ReadConversationHistoryAsync(AcpHistoryRequestMessage request) => throw NoConversations();
    /// <summary>Sends a prompt as if typed at this computer; queued by the conversation while a turn runs.</summary>
    Task PromptAsync(AcpPromptMessage prompt) => throw NoConversations();

    /// <summary>
    /// Sends a prompt with the authenticated transport peer that delivered it. Existing one-argument implementations
    /// keep working through this default; the desktop host overrides it.
    /// </summary>
    Task PromptAsync(AcpPromptMessage prompt, PromptSenderContext? sender) => PromptAsync(prompt);
    /// <summary>Stops the turn that runs, as the stop button does.</summary>
    Task CancelTurnAsync(string itemId) => throw NoConversations();
    /// <summary>Stops the turn that runs, optionally restricted to a matching collaboration turn when identity fields are set.</summary>
    Task CancelTurnAsync(AcpCancelMessage request) => CancelTurnAsync(request.ItemId);
    /// <summary>Answers a permission or question card; a card answered already (here or on another device) stays as it is.</summary>
    Task RespondAsync(AcpRespondMessage answer) => throw NoConversations();
    /// <summary>Chooses a model, mode or effort above the input.</summary>
    Task SetConversationOptionAsync(AcpSetOptionMessage option) => throw NoConversations();
    /// <summary>Switches the active ACP agent inside an existing GUI conversation (or manages its pending handoff).</summary>
    Task SwitchConversationAgentAsync(AcpSwitchAgentMessage request) => throw NoConversations();
    /// <summary>Manages queued follow-up prompts (send now, reorder, remove, clear).</summary>
    Task ManageQueueAsync(AcpQueueActionMessage action) => throw NoConversations();
    /// <summary>Sessions and agents a prompt of the conversation may @-mention (<see cref="RemoteMethods.AcpMentionTargets"/>).</summary>
    Task<AcpMentionTargetsMessage> ListMentionTargetsAsync(AcpMentionTargetsRequestMessage request) => throw NoConversations();
    /// <summary>Forks the active ACP conversation into a new conversation/chat.</summary>
    Task<AcpForkResponseMessage> ForkConversationAsync(string itemId, CancellationToken cancellationToken = default) =>
        throw new RemoteException(RemoteProtocol.MethodNotFound, "Session fork is not supported by this host.");
    /// <summary>Lists historical ACP sessions available to load in this conversation.</summary>
    Task<AcpSessionListMessage> ListConversationSessionsAsync(string itemId, CancellationToken cancellationToken = default) =>
        Task.FromResult(new AcpSessionListMessage { Supported = false });
    /// <summary>Loads a historical ACP session into this conversation.</summary>
    Task LoadConversationSessionAsync(AcpSessionLoadRequestMessage request, CancellationToken cancellationToken = default) =>
        throw new RemoteException(RemoteProtocol.MethodNotFound, "Session history loading is not supported by this host.");
    /// <summary>All unresolved permission / plan approval cards across open GUI conversations on this host.</summary>
    Task<IReadOnlyList<PendingApprovalMessage>> ListPendingApprovalsAsync() => Task.FromResult<IReadOnlyList<PendingApprovalMessage>>([]);

    // Usage & multi-account quota summary.
    Task<HostUsageSummaryMessage> GetUsageSummaryAsync(UsageSummaryRequestMessage request, CancellationToken cancellationToken = default) =>
        Task.FromResult(new HostUsageSummaryMessage());

    // SSH hosts & port-forwarding tunnels.
    Task<IReadOnlyList<SshHostMessage>> ListSshHostsAsync() => Task.FromResult<IReadOnlyList<SshHostMessage>>([]);
    Task<SshHostTestResultMessage> TestSshHostAsync(string alias, CancellationToken cancellationToken = default) =>
        throw new RemoteException(RemoteProtocol.MethodNotFound, "SSH host testing is not supported by this host.");
    Task<IReadOnlyList<TunnelItemMessage>> ListTunnelsAsync() => Task.FromResult<IReadOnlyList<TunnelItemMessage>>([]);
    Task<TunnelItemMessage> CreateTunnelAsync(CreateTunnelMessage request) => throw NoSshTunnels();
    Task<TunnelItemMessage> StartTunnelAsync(TunnelRefMessage request) => throw NoSshTunnels();
    Task<TunnelItemMessage> StopTunnelAsync(TunnelRefMessage request) => throw NoSshTunnels();
    Task DeleteTunnelAsync(TunnelRefMessage request) => throw NoSshTunnels();

    // Remote Desktop settings & workspace cleanup.
    Task<HostSettingsSnapshotMessage> GetHostSettingsAsync(CancellationToken cancellationToken = default) => throw NoHostSettings();
    Task<HostSettingsSnapshotMessage> UpdateHostSettingsAsync(UpdateHostSettingsMessage request, CancellationToken cancellationToken = default) => throw NoHostSettings();
    Task<CleanupRunResultMessage> RunWorkspaceCleanupAsync(CancellationToken cancellationToken = default) => throw NoHostSettings();

    // Selective secret-free configuration snapshot sync (host.configSync).
    Task<ConfigPreviewResponseMessage> PreviewConfigImportAsync(string archivePath, CancellationToken cancellationToken = default) => throw NoHostConfigSync();
    Task<ConfigApplyResponseMessage> ApplyConfigImportAsync(string archivePath, ConfigApplyRequestMessage request, CancellationToken cancellationToken = default) => throw NoHostConfigSync();

    /// <summary>
    /// Takes one piece of a picture for a session (<see cref="RemoteMethods.FsUpload"/>): the pieces collect in the
    /// host's temporary folder, and the last one is answered with the picture's full path there; earlier ones with null.
    /// </summary>
    Task<string?> UploadAsync(string itemId, string upload, string name, byte[] data, bool last) =>
        throw new RemoteException(RemoteMethods.NotAllowed, "This host takes no pictures.");

    /// <summary>Aborts an unfinished session upload for <paramref name="uploadId"/>, closing any open handle and deleting its partial file.</summary>
    Task AbortUploadAsync(string uploadId, CancellationToken ct = default) => Task.CompletedTask;

    Task<SystemMetricsSnapshotMessage> GetSystemMetricsAsync(SystemMetricsRequestMessage request, CancellationToken cancellationToken = default) =>
        throw new RemoteException(RemoteProtocol.MethodNotFound, "System metrics are not supported by this host.");

    Task<bool> SignalProcessAsync(SignalProcessMessage request, CancellationToken cancellationToken = default) =>
        throw new RemoteException(RemoteProtocol.MethodNotFound, "Process signaling is not supported by this host.");

    Task<RemoteProcessRunResultMessage> RunProcessAsync(RemoteProcessRunMessage request, CancellationToken cancellationToken = default) =>
        throw new RemoteException(RemoteProtocol.MethodNotFound, "Remote process execution is not supported by this host.");

    // Remote Language Server Protocol stdio bridge (LspMessages.cs).
    bool SupportsLsp => false;
    Task<ILspProcessAttachment> StartLspAsync(
        LspStartMessage request,
        Action<ReadOnlyMemory<byte>> onStdout,
        Action onClosed,
        CancellationToken cancellationToken = default) =>
        throw new RemoteException(RemoteProtocol.MethodNotFound, "Remote language servers are not supported by this host.");
    Task<ILspProcessAttachment> StartLspAsync(
        LspStartMessage request,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> onStdout,
        Action onClosed,
        CancellationToken cancellationToken = default) =>
        StartLspAsync(
            request,
            data =>
            {
                var copy = data.ToArray();
                _ = onStdout(copy, CancellationToken.None).AsTask();
            },
            onClosed,
            cancellationToken);

    // Bots management & session lifecycle (BotMessages.cs).
    Task<IReadOnlyList<BotMessage>> ListBotsAsync() => Task.FromResult<IReadOnlyList<BotMessage>>([]);
    Task<ProjectIconMessage> GetBotAvatarAsync(string botId) => throw NoBots();
    Task<BotMessage> CreateBotAsync(CreateBotMessage request) => throw NoBots();
    Task<BotMessage> ImportBotAsync(ImportBotMessage request) => throw NoBots();
    Task<BotMessage> UpdateBotAsync(UpdateBotMessage request) => throw NoBots();
    /// <summary>Checks and replaces a Bot's SOUL or MEMORY in one host-side operation; stale reads are conflicts.</summary>
    Task WriteBotFileAsync(WriteBotFileMessage request) => throw NoBots();
    Task<BotDefaultModelsMessage> ListBotDefaultModelsAsync(BotDefaultModelsRequest request, CancellationToken cancellationToken) => throw NoBots();
    Task DeleteBotAsync(string botId) => throw NoBots();
    Task<BotChatMessage> CreateBotChatAsync(CreateBotChatMessage request) => throw NoBots();
    Task<BotChatMessage> OpenBotChatAsync(string botId, string chatId) => throw NoBots();
    Task CloseBotChatAsync(string botId, string chatId) => throw NoBots();
    Task RenameBotChatAsync(string botId, string chatId, string? title) => throw NoBots();
    Task DeleteBotChatAsync(string botId, string chatId) => throw NoBots();
    Task<BotChatMessage> ContinueBotChatInTerminalAsync(string botId, string chatId) =>
        throw new RemoteException(RemoteProtocol.MethodNotFound, "Continue in terminal is not supported by this host.");
    Task<BotWorkItemMessage> CreateBotItemAsync(CreateBotItemMessage request) => throw NoBots();
    Task<BotWorkItemMessage> UpdateBotItemAsync(UpdateBotItemMessage request) => throw NoBots();
    Task DeleteBotItemAsync(DeleteBotItemMessage request) => throw NoBots();
    Task ResolveBotItemAsync(ResolveBotItemMessage request) => throw NoBots();
    Task ToggleBotConnectorAsync(ToggleBotConnectorMessage request) => throw NoBots();
    Task<BotMessage> ConfigureBotConnectorAsync(ConfigureBotConnectorMessage request) => throw NoBots();
    Task<BotMessage> RemoveBotConnectorAsync(RemoveBotConnectorMessage request) => throw NoBots();
    Task<ProbeBotConnectorResultMessage> ProbeBotConnectorAsync(ProbeBotConnectorMessage request, CancellationToken cancellationToken = default) =>
        throw new RemoteException(RemoteProtocol.MethodNotFound, "Connector probe is not supported by this host.");
    Task<BotChannelProviderListMessage> ListBotChannelProvidersAsync(CancellationToken cancellationToken = default) =>
        throw NoBotChannels();
    Task<VerifyBotChannelResultMessage> VerifyBotChannelAsync(VerifyBotChannelMessage request, CancellationToken cancellationToken = default) =>
        throw NoBotChannels();
    Task<BotChannelQrStartResultMessage> StartBotChannelQrAsync(StartBotChannelQrMessage request, CancellationToken cancellationToken = default) =>
        throw NoBotChannels();
    Task<BotChannelQrPollResultMessage> PollBotChannelQrAsync(PollBotChannelQrMessage request, CancellationToken cancellationToken = default) =>
        throw NoBotChannels();
    Task<CreateBotChannelResultMessage> CreateBotChannelAsync(CreateBotChannelMessage request, CancellationToken cancellationToken = default) =>
        throw NoBotChannels();
    Task<BotMessage> UpdateBotChannelAsync(UpdateBotChannelMessage request, CancellationToken cancellationToken = default) =>
        throw NoBotChannels();
    Task ReconnectBotChannelAsync(BotChannelRefMessage request, CancellationToken cancellationToken = default) =>
        throw NoBotChannels();
    Task<BotMessage> RemoveBotChannelAsync(BotChannelRefMessage request, CancellationToken cancellationToken = default) =>
        throw NoBotChannels();
    Task<BotMessage> DecideBotChannelPairingAsync(DecideBotChannelPairingMessage request, CancellationToken cancellationToken = default) =>
        throw NoBotChannels();
    Task<BotChannelDetailMessage> GetBotChannelDetailAsync(BotChannelRefMessage request, CancellationToken cancellationToken = default) =>
        throw NoBotChannels();

    private static RemoteException NoBotChannels() =>
        new(RemoteProtocol.MethodNotFound, "Bot channels are not supported by this host.");

    // Bot Groups (multi-bot collaborative rooms, BotGroupMessages.cs).
    bool SupportsBotGroups => false;
    bool SupportsCrossHostBotGroups => false;
    Task<IReadOnlyList<BotGroupMemberDto>> ListBotGroupCandidatesAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<BotGroupMemberDto>>([]);
    Task<IReadOnlyList<BotGroupMessageDto>> ListBotGroupsAsync() => Task.FromResult<IReadOnlyList<BotGroupMessageDto>>([]);
    Task<BotGroupMessageDto> CreateBotGroupAsync(CreateBotGroupMessage request) => throw NoBotGroups();
    Task<BotGroupMessageDto> UpdateBotGroupAsync(UpdateBotGroupMessage request) => throw NoBotGroups();
    Task DeleteBotGroupAsync(string groupId) => throw NoBotGroups();
    Task<BotGroupRoomSnapshotMessage> ReadBotGroupRoomAsync(BotGroupRoomReadRequestMessage request) => throw NoBotGroups();
    Task<BotGroupEntryDto> SendBotGroupMessageAsync(BotGroupSendMessage request) => throw NoBotGroups();
    Task StopBotGroupAsync(BotGroupStopMessage request) => throw NoBotGroups();
    Task ContinueBotGroupHandoffAsync(BotGroupContinueHandoffMessage request) => throw NoBotGroups();
    Task<BotGroupThreadDto> CreateBotGroupThreadAsync(string groupId) => throw NoBotGroups();
    Task RespondBotGroupApprovalAsync(BotGroupApprovalRespondMessage request) => throw NoBotGroups();

    private static RemoteException NoProjectGroups() => new(RemoteProtocol.MethodNotFound, "Project groups are not supported by this host.");

    private static RemoteException NoBots() => new(RemoteProtocol.MethodNotFound, "Bots are not supported by this host.");

    private static RemoteException NoBotGroups() => new(RemoteProtocol.MethodNotFound, "Bot Groups are not supported by this host.");

    private static RemoteException NoConversations() => new(RemoteMethods.NotAllowed, "This host shows no GUI conversations.");

    private static RemoteException NoSshTunnels() => new(RemoteProtocol.MethodNotFound, "SSH tunnels are not supported by this host.");

    private static RemoteException NoHostSettings() => new(RemoteProtocol.MethodNotFound, "Remote host settings are not supported by this host.");

    private static RemoteException NoHostConfigSync() => new(RemoteProtocol.MethodNotFound, "Remote configuration sync is not supported by this host.");

    /// <summary>Projects or their items were added, removed or reordered.</summary>
    event Action? Changed;
    /// <summary>The available agents or their model choices changed; independent of chat activity.</summary>
    event Action? AgentCatalogChanged { add { } remove { } }
    /// <summary>One item's title or activity changed.</summary>
    event Action<ItemMessage>? ItemChanged;
}

/// <summary>One device's view of one GUI conversation. Disposing it ends the reports.</summary>
public interface IAcpAttachment : IDisposable
{
    /// <summary>The conversation when the view began; the first report is the first change after it.</summary>
    AcpSnapshotMessage Snapshot { get; }
}

/// <summary>
/// Where an attached terminal reports to. Called on the thread that reads the program's output, with the terminal's
/// lock held: copy and return. Positions are those of the terminal's output (one per byte, one per resize or reset).
/// </summary>
public interface ISessionSink
{
    void Output(ulong position, ReadOnlySpan<byte> bytes);
    void Resized(ulong position, int columns, int rows);
    void Reset(ulong position);
    void Exited(int? exitCode);
}

/// <summary>One device's view of one terminal. Disposing it ends the reports and gives up the say over the size.</summary>
public interface ISessionAttachment : IDisposable
{
    /// <summary>The position of the first output after <see cref="Snapshot"/> (or the resumed position when <see cref="Resumed"/> is true).</summary>
    ulong Position { get; }
    bool IsNative { get; }
    int SnapshotLength { get; }
    /// <summary>True when the attachment resumed from the session's ring buffer without taking a full snapshot.</summary>
    bool Resumed => false;
    /// <summary>Takes the initial snapshot once; subsequent calls return an empty array so the buffer is not kept for the whole session.</summary>
    byte[] TakeSnapshot();
    int Columns { get; }
    int Rows { get; }
    string? Title { get; }
    bool IsRunning { get; }
    int? ExitCode { get; }
    /// <summary>True while this view decides the terminal's size.</summary>
    bool OwnsSize { get; }
    void Input(ReadOnlySpan<byte> bytes);
    /// <summary>Asks for another size; applied only when this view has the say, or takes it with <paramref name="claim"/>.</summary>
    (bool Applied, int Columns, int Rows) Resize(int columns, int rows, bool claim);
    /// <summary>Gives up the say over the size while still looking; returns the size the terminal has afterwards.</summary>
    (int Columns, int Rows) ReleaseSize();
}

/// <summary>One running remote LSP stdio process managed on the host and bridged to a remote client channel.</summary>
public interface ILspProcessAttachment : IAsyncDisposable
{
    string SessionId { get; }
    string ExecutablePath { get; }
    ValueTask WriteStdinAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default);
}
