using System.Collections.ObjectModel;
using Octopus.Mobile.Teams;
using Octopus.Remote.Protocol;
using Octopus.Remote.Relay;
using Octopus.Terminal;

namespace Octopus.Mobile.Workspace;

/// <summary>Account session seam for sign-in, sign-out, OAuth, Apple Sign-In, custom relay server, and CoWork Wallet state.</summary>
public interface IAccountSession
{
    bool IsSignedIn { get; }
    bool IsLocalOnly { get; }
    string DisplayName { get; }
    string? Email { get; }
    string? Server { get; }
    string WalletBalanceText { get; }
    bool IsSigningIn => false;
    string? PendingSignInCode => null;
    Uri? PendingSignInUri => null;
    string? LastSignInError => null;
    CoWorkIntegrationStatus? CachedCoWorkStatus => null;

    event Action? Changed;

    Task SignInAsync(string? server = null, CancellationToken cancellationToken = default);
    Task SignInWithKeyAsync(string server, string accessKey, CancellationToken cancellationToken = default) =>
        SignInAsync(server, cancellationToken);
    void UseLocalOnly();
    Task SignOutAsync(CancellationToken cancellationToken = default);

    Task<CoWorkIntegrationStatus?> GetCoWorkStatusAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<CoWorkIntegrationStatus?>(null);
    Task<CoWorkTeamsInfo?> GetCoWorkTeamsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<CoWorkTeamsInfo?>(null);
    Task<(bool Succeeded, string? SelectedTeamId, string? SelectedTeamName, string? Error)> SelectCoWorkTeamAsync(
        string teamId,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<(bool, string?, string?, string?)>((false, null, null, "unsupported"));
    Task<CoWorkRechargeOptionsResult> GetCoWorkRechargeOptionsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new CoWorkRechargeOptionsResult(false, null, "unsupported"));
    Task<CoWorkRechargeCheckoutResult> CreateCoWorkRechargeCheckoutAsync(
        decimal amount,
        string? currency = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new CoWorkRechargeCheckoutResult(false, null, "unsupported"));
    Task<CoWorkRechargeOrderResult> GetCoWorkRechargeOrderAsync(
        string orderNo,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new CoWorkRechargeOrderResult(false, null, "unsupported"));
}

/// <summary>
/// Unified mobile remote workspace seam bridging pages/view models to real E2E remote hosts
/// or <see cref="Demo.DemoWorkspace"/> for preview and deterministic headless tests.
/// </summary>
public interface IRemoteWorkspace
{
    ObservableCollection<RemoteHost> Hosts { get; }
    ObservableCollection<AccountDevice> OtherDevices { get; }
    ObservableCollection<PendingApproval> PendingApprovals { get; }
    bool MirrorsTerminals { get; }
    bool IsCloudEnabled => false;
    MobileCloudMachine? CloudMachine => null;

    event Action? Changed;

    Task RefreshAsync(CancellationToken cancellationToken = default);
    void OnAppBackgrounded();
    void OnAppForegrounded();
    void OnNetworkChanged();

    Task<AccessOutcome> AccessWithPasswordAsync(RemoteHost host, string password, CancellationToken cancellationToken = default);
    PairingAttempt BeginPairing(RemoteHost host);
    PairingAttempt BeginPairingByTarget(string target);
    Task<RemoteSession> CreateSessionAsync(RemoteProject project, NewSessionRequest request, CancellationToken cancellationToken = default);
    Task RenameSessionAsync(RemoteSession session, string? title, CancellationToken cancellationToken = default);
    Task RestartSessionAsync(RemoteSession session, CancellationToken cancellationToken = default);
    Task CloseSessionAsync(RemoteSession session, CancellationToken cancellationToken = default);

    ITerminalConnectionFactory OpenTerminal(RemoteSession session);
    void CloseTerminal(RemoteSession session);
    Task ClaimSizeAsync(RemoteSession session, int columns, int rows);
    Task ReleaseSizeAsync(RemoteSession session);

    IReadOnlyList<ConversationEntry> GetConversationEntries(RemoteSession session);
    Task<IReadOnlyList<ConversationEntry>> AttachConversationAsync(RemoteSession session, CancellationToken cancellationToken = default);
    Task DetachConversationAsync(RemoteSession session, CancellationToken cancellationToken = default);
    Task<ConversationEntry> SendConversationMessageAsync(RemoteSession session, string text, CancellationToken cancellationToken = default);
    Task CancelConversationAsync(RemoteSession session, CancellationToken cancellationToken = default);
    Task AnswerQuestionAsync(
        RemoteSession session,
        string entryId,
        IReadOnlyDictionary<string, List<string>>? answers,
        IReadOnlyDictionary<string, string>? freeText = null,
        CancellationToken cancellationToken = default);
    Task ResolveApprovalAsync(PendingApproval approval, bool allow, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<RemoteFileEntry>> ListFilesAsync(RemoteProject project, string? folder = null, CancellationToken cancellationToken = default);
    Task<RemoteFileContent> ReadFileAsync(RemoteProject project, string path, CancellationToken cancellationToken = default);
    Task SaveFileAsync(RemoteProject project, string path, string text, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<RemoteChange>> GetChangesAsync(RemoteProject project, CancellationToken cancellationToken = default);

    Task<RemoteBot> CreateBotAsync(RemoteHost host, string name, string agentId, string soul, CancellationToken cancellationToken = default);
    Task ToggleScheduleAsync(BotCalendarEntry schedule, bool enabled, CancellationToken cancellationToken = default);

    // Interactive Bot management
    Task<RemoteSession> CreateBotChatAsync(RemoteBot bot, string? title = null, string? agentId = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Bot chat creation is not supported by this workspace.");
    Task<RemoteSession> OpenBotChatAsync(RemoteBot bot, RemoteSession chat, CancellationToken cancellationToken = default) =>
        Task.FromResult(chat);
    Task<BotDocumentContent> ReadBotDocumentAsync(RemoteBot bot, string fileName, CancellationToken cancellationToken = default) =>
        Task.FromResult(new BotDocumentContent(fileName, string.Equals(fileName, "MEMORY.md", StringComparison.OrdinalIgnoreCase) ? bot.MemoryMarkdown : bot.SoulMarkdown, [], CanSave: true));
    Task WriteBotDocumentAsync(RemoteBot bot, string fileName, byte[] expectedBytes, string content, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
    Task SetBotPausedAsync(RemoteBot bot, bool isPaused, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
    Task ToggleBotChannelAsync(RemoteBot bot, BotChannelBinding channel, bool enabled, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
    Task ResolveBotWorkItemAsync(RemoteBot bot, RemoteBotWorkItem item, string? status = null, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    // Octopus Cloud Machines lifecycle
    Task<MobileCloudMachine?> ProvisionCloudAsync(string? name = null, CancellationToken cancellationToken = default) =>
        Task.FromResult<MobileCloudMachine?>(null);
    Task<RemoteHost?> WakeCloudAsync(RemoteHost? host = null, CancellationToken cancellationToken = default) =>
        Task.FromResult<RemoteHost?>(null);
    Task StopCloudAsync(string machineId, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
    Task<RemoteHost?> ConnectCloudHostAsync(RemoteHost host, CancellationToken cancellationToken = default) =>
        Task.FromResult<RemoteHost?>(host);

    // Remote Platform Management (Usage, SSH Tunnels, Desktop Settings)
    Task<RemoteUsageSummary> GetUsageSummaryAsync(RemoteHost host, bool forceRefresh = false, CancellationToken cancellationToken = default) =>
        Task.FromResult(RemoteUsageSummary.Empty);
    Task<IReadOnlyList<RemoteSshHost>> ListSshHostsAsync(RemoteHost host, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<RemoteSshHost>>([]);
    Task<RemoteSshTestResult> TestSshHostAsync(RemoteHost host, string alias, CancellationToken cancellationToken = default) =>
        Task.FromResult(new RemoteSshTestResult("unavailable", "Not supported"));
    Task<IReadOnlyList<RemoteTunnel>> ListTunnelsAsync(RemoteHost host, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<RemoteTunnel>>([]);
    Task<RemoteTunnel> CreateTunnelAsync(RemoteHost host, CreateRemoteTunnelRequest request, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Tunnel creation is not supported by this workspace.");
    Task<RemoteTunnel> StartTunnelAsync(RemoteHost host, string projectId, string tunnelId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Starting tunnels is not supported by this workspace.");
    Task<RemoteTunnel> StopTunnelAsync(RemoteHost host, string projectId, string tunnelId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Stopping tunnels is not supported by this workspace.");
    Task DeleteTunnelAsync(RemoteHost host, string projectId, string tunnelId, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
    Task<RemoteHostSettings> GetHostSettingsAsync(RemoteHost host, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Host settings are not supported by this workspace.");
    Task<RemoteHostSettings> UpdateHostSettingsAsync(RemoteHost host, UpdateHostSettingsMessage update, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Updating host settings is not supported by this workspace.");
    Task<RemoteCleanupResult> RunWorkspaceCleanupAsync(RemoteHost host, CancellationToken cancellationToken = default) =>
        Task.FromResult(new RemoteCleanupResult(0, 0, "No candidates"));

    // Per-host LAN preference
    bool? GetLanPreference(string hostId) => null;
    Task SetLanPreferenceAsync(string hostId, bool enabled, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    // Octopus Team spaces & shared machines
    string? ActiveTeamId => null;
    IReadOnlyList<MobileTeamSpace> Teams => [];
    Task<IReadOnlyList<MobileTeamSpace>> ListTeamsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<MobileTeamSpace>>([]);
    Task<IReadOnlyList<MobileTeamMachine>> ListTeamMachinesAsync(string teamId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<MobileTeamMachine>>([]);
    Task<IReadOnlyList<MobileTeamSession>> ListTeamSessionsAsync(string teamId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<MobileTeamSession>>([]);
    Task SetActiveTeamAsync(string? teamId, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
    Task<RemoteHost?> OpenTeamMachineAsync(MobileTeamMachine machine, CancellationToken cancellationToken = default) =>
        Task.FromResult<RemoteHost?>(null);
}
