using System.Collections.ObjectModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using Octopus.Core.Terminals;
using Octopus.Mobile.Teams;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Protocol;
using Octopus.Remote.Relay;
using Octopus.Terminal;

namespace Octopus.Mobile.Demo;

/// <summary>In-memory account session for desktop mobile preview and headless tests.</summary>
public sealed class DemoAccount : IAccountSession
{
    private const decimal GiftBalance = 5.00m;
    private const decimal FrozenAmount = 0.00m;
    private const decimal TotalConsumed = 42.15m;
    private string _selectedTeamId = "team-personal";
    private decimal _availableBalance = 24.80m;
    private decimal _cashBalance = 19.80m;
    private int _orderCounter = 1000;
    private readonly Dictionary<string, (decimal Amount, string Currency, string? PayCurrency, decimal? PayAmount, int PollCount)> _orders = new(StringComparer.Ordinal);
    private CoWorkIntegrationStatus? _cachedStatus;

    public DemoAccount(bool signedIn = true, bool localOnly = false)
    {
        IsSignedIn = signedIn;
        IsLocalOnly = localOnly;
        DisplayName = signedIn ? "Octopus Developer" : "Guest";
        Email = signedIn ? "dev@octoterm.si" : null;
        Server = "https://octoterm.si";
        _cachedStatus = signedIn ? BuildStatus() : null;
    }

    public bool IsSignedIn { get; private set; }
    public bool IsLocalOnly { get; private set; }
    public string DisplayName { get; private set; }
    public string? Email { get; private set; }
    public string? Server { get; private set; }
    public string WalletBalanceText { get; set; } = "$24.80";
    public string? LastAccessKey { get; private set; }
    public CoWorkIntegrationStatus? CachedCoWorkStatus => _cachedStatus;

    public event Action? Changed;

    public Task SignInAsync(string? server = null, CancellationToken cancellationToken = default)
    {
        IsSignedIn = true;
        IsLocalOnly = false;
        DisplayName = "Octopus Developer";
        Email = "dev@octoterm.si";
        if (!string.IsNullOrWhiteSpace(server))
        {
            Server = server.Trim();
        }
        _cachedStatus = BuildStatus();
        Changed?.Invoke();
        return Task.CompletedTask;
    }

    public Task SignInWithKeyAsync(string server, string accessKey, CancellationToken cancellationToken = default)
    {
        LastAccessKey = accessKey;
        return SignInAsync(server, cancellationToken);
    }

    public void UseLocalOnly()
    {
        IsSignedIn = false;
        IsLocalOnly = true;
        DisplayName = "Local Mode";
        Email = null;
        _cachedStatus = null;
        Changed?.Invoke();
    }

    public Task SignOutAsync(CancellationToken cancellationToken = default)
    {
        IsSignedIn = false;
        IsLocalOnly = false;
        DisplayName = "Guest";
        Email = null;
        _cachedStatus = null;
        Changed?.Invoke();
        return Task.CompletedTask;
    }

    public Task<CoWorkIntegrationStatus?> GetCoWorkStatusAsync(CancellationToken cancellationToken = default)
    {
        if (!IsSignedIn) return Task.FromResult<CoWorkIntegrationStatus?>(null);
        _cachedStatus = BuildStatus();
        WalletBalanceText = $"${_availableBalance.ToString("0.00", CultureInfo.InvariantCulture)}";
        return Task.FromResult<CoWorkIntegrationStatus?>(_cachedStatus);
    }

    public Task<CoWorkTeamsInfo?> GetCoWorkTeamsAsync(CancellationToken cancellationToken = default)
    {
        if (!IsSignedIn) return Task.FromResult<CoWorkTeamsInfo?>(null);
        var teams = new List<CoWorkTeamInfo>
        {
            new("team-personal", "Personal", "Personal", "Owner", 1, string.Equals(_selectedTeamId, "team-personal", StringComparison.Ordinal)),
            new("team-eng", "Octopus Core", "Team", "Admin", 6, string.Equals(_selectedTeamId, "team-eng", StringComparison.Ordinal)),
        };
        return Task.FromResult<CoWorkTeamsInfo?>(new CoWorkTeamsInfo(teams, _selectedTeamId));
    }

    public Task<(bool Succeeded, string? SelectedTeamId, string? SelectedTeamName, string? Error)> SelectCoWorkTeamAsync(
        string teamId,
        CancellationToken cancellationToken = default)
    {
        if (!IsSignedIn) return Task.FromResult<(bool, string?, string?, string?)>((false, null, null, "not_signed_in"));
        _selectedTeamId = string.Equals(teamId, "team-eng", StringComparison.Ordinal) ? "team-eng" : "team-personal";
        var teamName = _selectedTeamId == "team-eng" ? "Octopus Core" : "Personal";
        _cachedStatus = BuildStatus();
        Changed?.Invoke();
        return Task.FromResult<(bool, string?, string?, string?)>((true, _selectedTeamId, teamName, null));
    }

    public Task<CoWorkRechargeOptionsResult> GetCoWorkRechargeOptionsAsync(CancellationToken cancellationToken = default)
    {
        if (!IsSignedIn) return Task.FromResult(new CoWorkRechargeOptionsResult(false, null, "not_signed_in"));
        var options = new CoWorkRechargeOptionsInfo(
            Currency: "USD",
            Amounts: [10m, 20m, 50m, 100m],
            RechargeEnabled: true,
            CanRecharge: true,
            BlockedReason: null,
            PayCurrencies:
            [
                new CoWorkPayCurrencyInfo("HKD", 7.80m),
                new CoWorkPayCurrencyInfo("CNY", 7.20m),
            ]);
        return Task.FromResult(new CoWorkRechargeOptionsResult(true, options, null));
    }

    public Task<CoWorkRechargeCheckoutResult> CreateCoWorkRechargeCheckoutAsync(
        decimal amount,
        string? currency = null,
        CancellationToken cancellationToken = default)
    {
        if (!IsSignedIn) return Task.FromResult(new CoWorkRechargeCheckoutResult(false, null, "not_signed_in"));
        var orderNo = $"CW-{++_orderCounter}";
        var payCurrency = string.IsNullOrWhiteSpace(currency) ? "USD" : currency.Trim().ToUpperInvariant();
        var rate = payCurrency switch
        {
            "HKD" => 7.80m,
            "CNY" => 7.20m,
            _ => 1m,
        };
        var payAmount = Math.Round(amount * rate, 2, MidpointRounding.AwayFromZero);
        _orders[orderNo] = (amount, "USD", payCurrency, payAmount, 0);
        var checkout = new CoWorkRechargeCheckoutInfo(
            orderNo,
            $"https://checkout.stripe.com/c/pay/{orderNo}",
            amount,
            "USD",
            payCurrency,
            payAmount,
            DateTimeOffset.UtcNow.AddMinutes(30));
        return Task.FromResult(new CoWorkRechargeCheckoutResult(true, checkout, null));
    }

    public Task<CoWorkRechargeOrderResult> GetCoWorkRechargeOrderAsync(
        string orderNo,
        CancellationToken cancellationToken = default)
    {
        if (!_orders.TryGetValue(orderNo, out var state))
        {
            return Task.FromResult(new CoWorkRechargeOrderResult(false, null, "order_not_found"));
        }

        var polls = state.PollCount + 1;
        _orders[orderNo] = state with { PollCount = polls };
        var settled = polls >= 1;
        if (settled && polls == 1)
        {
            _availableBalance += state.Amount;
            _cashBalance += state.Amount;
            WalletBalanceText = $"${_availableBalance.ToString("0.00", CultureInfo.InvariantCulture)}";
            _cachedStatus = BuildStatus();
            Changed?.Invoke();
        }

        var info = new CoWorkRechargeOrderInfo(
            orderNo,
            settled ? "Paid" : "Pending",
            state.Amount,
            state.Amount,
            0m,
            state.Currency,
            state.PayCurrency,
            state.PayAmount,
            settled ? DateTimeOffset.UtcNow : null,
            settled ? DateTimeOffset.UtcNow : null,
            DateTimeOffset.UtcNow.AddMinutes(30));
        return Task.FromResult(new CoWorkRechargeOrderResult(true, info, null));
    }

    private CoWorkIntegrationStatus BuildStatus()
    {
        var isTeam = _selectedTeamId == "team-eng";
        var balanceOffset = isTeam ? 120.00m : 0m;
        var wallet = new CoWorkWalletInfo(
            "USD",
            _availableBalance + balanceOffset,
            _cashBalance + balanceOffset,
            GiftBalance,
            FrozenAmount,
            TotalConsumed + (isTeam ? 310.40m : 0m));
        return new CoWorkIntegrationStatus(
            Enabled: true,
            Bound: true,
            Status: "active",
            CoWorkUserId: "cw-demo-user",
            CoWorkEmail: Email ?? "dev@octoterm.si",
            CoWorkDisplayName: DisplayName,
            SelectedTeamId: _selectedTeamId,
            SelectedTeamName: isTeam ? "Octopus Core" : "Personal",
            TeamRole: isTeam ? "Admin" : "Owner",
            Wallet: wallet,
            GatewayBaseUrl: "https://nextco.work",
            BindUrl: "https://octoterm.si/integrations/cowork",
            BoundAt: DateTimeOffset.UtcNow.AddDays(-14),
            Error: null);
    }
}

/// <summary>
/// Rich deterministic demo workspace mirroring <c>Octopus.Mobile.Demo.DemoWorkspace</c>:
/// paired LAN/Relay/Offline hosts, unpaired password host, projects, worktrees, terminal &amp; GUI agent sessions,
/// Markdown + Mermaid conversation history, pending approvals, Bots, Schedules, Channels, and multi-format files.
/// </summary>
public sealed class DemoWorkspace : IRemoteWorkspace
{
    public const string DemoAccessPassword = "DEMO-2345";

    private static readonly AgentOption Claude = new(
        "claude", "Claude", "C", "#D97757",
        ["Claude Opus 4.6", "Claude Sonnet 4.6"],
        ["Low", "Medium", "High", "Max"],
        SupportsAcp: true, DefaultGui: true);

    private static readonly AgentOption Codex = new(
        "codex", "Codex", "X", "#10A37F",
        ["GPT-5.4", "GPT-5.4 mini"],
        ["Low", "Medium", "High"],
        SupportsAcp: true, DefaultGui: true);

    private readonly Dictionary<string, List<ConversationEntry>> _conversations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<RemoteFileEntry>> _projectFiles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RemoteFileContent> _fileContents = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<RemoteChange>> _projectChanges = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<RemoteSshHost>> _sshHosts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<RemoteTunnel>> _tunnels = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RemoteHostSettings> _hostSettings = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _lanPreferences = new(StringComparer.Ordinal);
    private readonly List<MobileTeamSpace> _teams = [];
    private readonly Dictionary<string, List<MobileTeamMachine>> _teamMachines = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<MobileTeamSession>> _teamSessions = new(StringComparer.Ordinal);
    private string? _activeTeamId;
    private MobileCloudMachine? _cloudMachine;
    private int _nextId = 100;

    public DemoWorkspace(bool localOnly = false)
    {
        var now = DateTimeOffset.UtcNow;

        var mac = new RemoteHost("mac", "MacBook Pro", HostLink.Lan, isPaired: true)
        {
            Platform = "macOS",
            Agents = [Claude, Codex],
        };
        var octopus = AddProject(mac, "Octopus", "~/code/Octopus", "#5B5BD6");
        var server = AddProject(mac, "OctopusServer", "~/code/OctopusServer", "#1F9D74");
        var arc = AddProject(mac, "AwAUI.Arc", "~/code/AwAUI.Arc", "#D97757");

        octopus.Workspaces.Add(new RemoteBranchWorkspace("wt-main", "main", "main", "~/code/Octopus", false, 0));
        octopus.Workspaces.Add(new RemoteBranchWorkspace("wt-mobile", "mobile-awaui", "feat/mobile-awaui", "~/code/Octopus-wt/mobile", true, 4));

        var handshake = AddSession(
            octopus, "远程协议握手实现", SessionKind.Agent, "claude", "Claude Opus 4.6 · High",
            SessionActivity.Waiting, "等待确认运行 dotnet test Octopus.Remote.Tests", isGui: true,
            now.AddMinutes(-20), now.AddMinutes(-1));

        var resize = AddSession(
            octopus, "修复终端尺寸同步", SessionKind.Agent, "claude", "Claude Sonnet 4.6 · High",
            SessionActivity.Working, "正在更新 TerminalControl.cs", isGui: true,
            now.AddMinutes(-35), now.AddMinutes(-3));

        var watch = AddSession(
            octopus, "dotnet watch", SessionKind.Terminal, null, "zsh",
            SessionActivity.Idle, "Listening on http://localhost:5237", isGui: false,
            now.AddHours(-2), now.AddMinutes(-10));

        _ = AddSession(
            server, "中转隧道对接", SessionKind.Agent, "codex", "GPT-5.4 · High",
            SessionActivity.Working, "运行 dotnet build OctopusServer.slnx", isGui: true,
            now.AddMinutes(-45), now.AddMinutes(-2));

        var ghostty = AddSession(
            arc, "移动端渲染构建", SessionKind.Agent, "claude", "Claude Sonnet 4.6 · High",
            SessionActivity.Error, "构建失败：缺少目标 SDK", isGui: true,
            now.AddMinutes(-50), now.AddMinutes(-8));
        ghostty.LastOutcome = SessionOutcome.Error;

        var station = new RemoteHost("station", "工作站", HostLink.Relay, isPaired: true)
        {
            Platform = "Linux",
            Agents = [Codex],
        };
        var console = AddProject(station, "web-console", "~/srv/web-console", "#3B82D6");
        var migrate = AddSession(
            console, "升级数据库迁移", SessionKind.Agent, "codex", "GPT-5.4 · Medium",
            SessionActivity.Idle, "迁移已完成并通过全部测试", isGui: true,
            now.AddMinutes(-40), now.AddMinutes(-6));
        migrate.LastOutcome = SessionOutcome.Completed;
        migrate.OriginDevice = "MacBook Pro";
        migrate.OriginSession = "Claude · 登录重构";

        var mini = new RemoteHost("mini", "Mac mini", HostLink.Offline, isPaired: true)
        {
            Platform = "macOS",
            LastSeen = now.AddHours(-11),
        };
        var desk = new RemoteHost("desk", "Windows 台式机", HostLink.Relay, isPaired: false)
        {
            AcceptsPassword = true,
            Platform = "Windows",
        };
        var linux = new RemoteHost("linux", "Linux 服务器", HostLink.Relay, isPaired: false)
        {
            Platform = "Linux",
        };

        Hosts = localOnly ? [mac, mini] : [mac, station, mini, desk, linux];
        OtherDevices = localOnly
            ? []
            : [
                new AccountDevice("phone", "Demo iPhone", IsCurrent: true, IsOnline: true, now, "iOS"),
                new AccountDevice("pixel", "Pixel 9", IsCurrent: false, IsOnline: false, now.AddDays(-2), "Android"),
            ];

        var approval = new PendingApproval(
            "appr-1",
            mac,
            octopus,
            handshake,
            "执行单元测试命令",
            "dotnet test tests/Octopus.Remote.Tests -c Release",
            "Medium");
        PendingApprovals.Add(approval);

        SeedConversations(handshake, resize, watch, approval);
        SeedBots(mac, station, now);
        SeedFiles(octopus);
        SeedPlatformAndCloud(mac, station, localOnly);
    }

    public ObservableCollection<RemoteHost> Hosts { get; }
    public ObservableCollection<AccountDevice> OtherDevices { get; }
    public ObservableCollection<PendingApproval> PendingApprovals { get; } = [];
    public bool MirrorsTerminals => false;
    public bool IsCloudEnabled => true;
    public MobileCloudMachine? CloudMachine => _cloudMachine;

    public event Action? Changed;

    public Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        Changed?.Invoke();
        return Task.CompletedTask;
    }

    public void OnAppBackgrounded()
    {
    }

    public void OnAppForegrounded()
    {
    }

    public void OnNetworkChanged()
    {
    }

    public Task<AccessOutcome> AccessWithPasswordAsync(RemoteHost host, string password, CancellationToken cancellationToken = default)
    {
        var normalized = (password ?? string.Empty).Replace("-", string.Empty, StringComparison.Ordinal).Replace(" ", string.Empty, StringComparison.Ordinal).ToUpperInvariant();
        if (normalized.Length < 4)
        {
            return Task.FromResult(AccessOutcome.NotAPassword);
        }
        if (!host.IsOnline)
        {
            return Task.FromResult(AccessOutcome.HostOffline);
        }
        if (string.Equals(normalized, "DEMO2345", StringComparison.Ordinal))
        {
            host.IsPaired = true;
            Changed?.Invoke();
            return Task.FromResult(AccessOutcome.Succeeded);
        }
        return Task.FromResult(AccessOutcome.WrongPassword);
    }

    public PairingAttempt BeginPairing(RemoteHost host)
    {
        var uri = $"octopus://pair?host={Uri.EscapeDataString(host.Id)}&code=482910";
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        return new PairingAttempt(
            host.Name,
            "482 910",
            uri,
            completion.Task,
            CancelAction: () => completion.TrySetResult(false),
            HostId: host.Id);
    }

    public PairingAttempt BeginPairingByTarget(string target)
    {
        var trimmed = string.IsNullOrWhiteSpace(target) ? "192.168.1.20:7420" : target.Trim();
        var uri = trimmed.StartsWith("octopus://", StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : $"octopus://pair?addr={Uri.EscapeDataString(trimmed)}";
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        return new PairingAttempt(
            trimmed,
            "619 304",
            uri,
            completion.Task,
            CancelAction: () => completion.TrySetResult(false),
            TargetKey: trimmed);
    }

    public Task<RemoteSession> CreateSessionAsync(RemoteProject project, NewSessionRequest request, CancellationToken cancellationToken = default)
    {
        var id = $"sess-{++_nextId}";
        var title = string.IsNullOrWhiteSpace(request.Prompt)
            ? (request.Kind == SessionKind.Terminal ? "Terminal" : $"{request.AgentId ?? "Claude"} Session")
            : request.Prompt.Trim();
        var session = new RemoteSession(
            project,
            id,
            title,
            request.Kind,
            request.AgentId,
            request.Model ?? (request.Kind == SessionKind.Terminal ? "zsh" : "Default"),
            SessionActivity.Idle,
            isGuiConversation: request.Kind == SessionKind.Agent && request.UseGui);
        project.Sessions.Insert(0, session);
        _conversations[session.Id] = [];
        if (!string.IsNullOrWhiteSpace(request.Prompt))
        {
            _conversations[session.Id].Add(new ConversationEntry(
                $"msg-{++_nextId}",
                IsUser: true,
                request.Prompt.Trim(),
                DateTimeOffset.UtcNow));
        }
        Changed?.Invoke();
        return Task.FromResult(session);
    }

    public Task RenameSessionAsync(RemoteSession session, string? title, CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(title))
        {
            session.Title = title.Trim();
            Changed?.Invoke();
        }
        return Task.CompletedTask;
    }

    public Task RestartSessionAsync(RemoteSession session, CancellationToken cancellationToken = default)
    {
        session.Activity = SessionActivity.Idle;
        session.LastActivityAt = DateTimeOffset.UtcNow;
        Changed?.Invoke();
        return Task.CompletedTask;
    }

    public Task CloseSessionAsync(RemoteSession session, CancellationToken cancellationToken = default)
    {
        session.Project.Sessions.Remove(session);
        Changed?.Invoke();
        return Task.CompletedTask;
    }

    public ITerminalConnectionFactory OpenTerminal(RemoteSession session) =>
        new DemoTerminalConnectionFactory(session);

    public void CloseTerminal(RemoteSession session)
    {
    }

    public Task ClaimSizeAsync(RemoteSession session, int columns, int rows) => Task.CompletedTask;

    public Task ReleaseSizeAsync(RemoteSession session) => Task.CompletedTask;

    public IReadOnlyList<ConversationEntry> GetConversationEntries(RemoteSession session) =>
        _conversations.TryGetValue(session.Id, out var list) ? list : [];

    public Task<IReadOnlyList<ConversationEntry>> AttachConversationAsync(RemoteSession session, CancellationToken cancellationToken = default) =>
        Task.FromResult(GetConversationEntries(session));

    public Task DetachConversationAsync(RemoteSession session, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public Task<ConversationEntry> SendConversationMessageAsync(RemoteSession session, string text, CancellationToken cancellationToken = default)
    {
        if (!_conversations.TryGetValue(session.Id, out var list))
        {
            list = [];
            _conversations[session.Id] = list;
        }
        var userEntry = new ConversationEntry($"msg-{++_nextId}", IsUser: true, text, DateTimeOffset.UtcNow);
        list.Add(userEntry);

        var reply = new ConversationEntry(
            $"msg-{++_nextId}",
            IsUser: false,
            $"已收到指令：`{text}`\n\n正在工作区 `{session.Project.Name}` 中同步上下文并执行检查。",
            DateTimeOffset.UtcNow,
            Steps: [new ConversationStep("Inspect", session.Project.Path)]);
        list.Add(reply);
        session.LastActivityAt = DateTimeOffset.UtcNow;
        session.Summary = text;
        Changed?.Invoke();
        return Task.FromResult(reply);
    }

    public Task CancelConversationAsync(RemoteSession session, CancellationToken cancellationToken = default)
    {
        session.Activity = SessionActivity.Idle;
        session.Summary = "Stopped";
        Changed?.Invoke();
        return Task.CompletedTask;
    }

    public Task AnswerQuestionAsync(
        RemoteSession session,
        string entryId,
        IReadOnlyDictionary<string, List<string>>? answers,
        IReadOnlyDictionary<string, string>? freeText = null,
        CancellationToken cancellationToken = default)
    {
        if (_conversations.TryGetValue(session.Id, out var list))
        {
            var summaryParts = new List<string>();
            if (answers is not null)
            {
                foreach (var pair in answers)
                {
                    if (pair.Value.Count > 0)
                    {
                        summaryParts.Add(string.Join(", ", pair.Value));
                    }
                }
            }
            if (freeText is not null)
            {
                foreach (var pair in freeText)
                {
                    if (!string.IsNullOrWhiteSpace(pair.Value))
                    {
                        summaryParts.Add(pair.Value.Trim());
                    }
                }
            }

            var resolvedText = summaryParts.Count > 0 ? string.Join(" · ", summaryParts) : "Submitted";
            for (var i = 0; i < list.Count; i++)
            {
                if (list[i].Question is { } q && string.Equals(q.EntryId, entryId, StringComparison.Ordinal))
                {
                    list[i] = list[i] with
                    {
                        Question = q with { IsResolved = true, ResolvedSummary = resolvedText },
                    };
                }
            }
        }

        session.Activity = SessionActivity.Working;
        Changed?.Invoke();
        return Task.CompletedTask;
    }

    public Task ResolveApprovalAsync(PendingApproval approval, bool allow, CancellationToken cancellationToken = default)
    {
        PendingApprovals.Remove(approval);
        approval.Session.Activity = allow ? SessionActivity.Working : SessionActivity.Idle;
        approval.Session.Summary = allow ? "已批准执行命令" : "已拒绝命令";
        if (_conversations.TryGetValue(approval.Session.Id, out var list))
        {
            for (var i = 0; i < list.Count; i++)
            {
                if (list[i].Approval?.Id == approval.Id)
                {
                    list[i] = list[i] with
                    {
                        Approval = approval with
                        {
                            IsResolved = true,
                            Resolution = allow ? "Approved" : "Rejected",
                        },
                    };
                }
            }
        }
        Changed?.Invoke();
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<RemoteFileEntry>> ListFilesAsync(RemoteProject project, string? folder = null, CancellationToken cancellationToken = default)
    {
        if (_projectFiles.TryGetValue(project.Id, out var files))
        {
            return Task.FromResult<IReadOnlyList<RemoteFileEntry>>(files);
        }

        IReadOnlyList<RemoteFileEntry> fallback =
        [
            new("README.md", "README.md", false, 2048, RemoteFileKind.Markdown),
            new("src", "src", true),
            new("Program.cs", "src/Program.cs", false, 1420, RemoteFileKind.Text),
        ];
        return Task.FromResult(fallback);
    }

    public Task<RemoteFileContent> ReadFileAsync(RemoteProject project, string path, CancellationToken cancellationToken = default)
    {
        if (_fileContents.TryGetValue(path, out var content))
        {
            return Task.FromResult(content);
        }

        var name = Path.GetFileName(path);
        var kind = DetectFileKind(path);
        return Task.FromResult(new RemoteFileContent(
            path,
            name,
            kind,
            Text: kind is RemoteFileKind.Text or RemoteFileKind.Markdown
                ? $"// {project.Name} / {path}\npublic static class Sample {{ }}\n"
                : null));
    }

    public Task SaveFileAsync(RemoteProject project, string path, string text, CancellationToken cancellationToken = default)
    {
        var name = Path.GetFileName(path);
        _fileContents[path] = new RemoteFileContent(path, name, DetectFileKind(path), Text: text);
        Changed?.Invoke();
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<RemoteChange>> GetChangesAsync(RemoteProject project, CancellationToken cancellationToken = default)
    {
        if (_projectChanges.TryGetValue(project.Id, out var changes))
        {
            return Task.FromResult<IReadOnlyList<RemoteChange>>(changes);
        }

        return Task.FromResult<IReadOnlyList<RemoteChange>>([]);
    }

    public Task<RemoteBot> CreateBotAsync(RemoteHost host, string name, string agentId, string soul, CancellationToken cancellationToken = default)
    {
        var bot = new RemoteBot(host, $"bot-{++_nextId}", name, agentId, "Custom Assistant", "#5B5BD6")
        {
            SoulMarkdown = soul,
        };
        host.Bots.Insert(0, bot);
        Changed?.Invoke();
        return Task.FromResult(bot);
    }

    public Task ToggleScheduleAsync(BotCalendarEntry schedule, bool enabled, CancellationToken cancellationToken = default)
    {
        foreach (var host in Hosts)
        {
            foreach (var bot in host.Bots)
            {
                for (var i = 0; i < bot.Schedules.Count; i++)
                {
                    if (bot.Schedules[i].Id == schedule.Id)
                    {
                        bot.Schedules[i] = bot.Schedules[i] with { IsEnabled = enabled };
                        Changed?.Invoke();
                        return Task.CompletedTask;
                    }
                }
            }
        }
        return Task.CompletedTask;
    }

    public Task<RemoteSession> CreateBotChatAsync(
        RemoteBot bot,
        string? title = null,
        string? agentId = null,
        CancellationToken cancellationToken = default)
    {
        var project = bot.Host.Projects.FirstOrDefault()
            ?? new RemoteProject(bot.Host, $"bot-home:{bot.Id}", bot.Name, bot.HomePath, bot.Color);
        var id = $"bchat-{++_nextId}";
        var chatTitle = string.IsNullOrWhiteSpace(title) ? $"{bot.Name} Chat" : title.Trim();
        var session = new RemoteSession(
            project,
            id,
            chatTitle,
            SessionKind.Agent,
            string.IsNullOrWhiteSpace(agentId) ? bot.AgentId : agentId.Trim(),
            "Bot Chat",
            SessionActivity.Idle,
            isGuiConversation: true);
        bot.Sessions.Insert(0, session);
        _conversations[session.Id] = [];
        Changed?.Invoke();
        return Task.FromResult(session);
    }

    public Task<RemoteSession> OpenBotChatAsync(RemoteBot bot, RemoteSession chat, CancellationToken cancellationToken = default)
    {
        if (!_conversations.ContainsKey(chat.Id))
        {
            _conversations[chat.Id] = [];
        }
        return Task.FromResult(chat);
    }

    public Task<BotDocumentContent> ReadBotDocumentAsync(RemoteBot bot, string fileName, CancellationToken cancellationToken = default)
    {
        var text = string.Equals(fileName, "MEMORY.md", StringComparison.OrdinalIgnoreCase)
            ? bot.MemoryMarkdown
            : bot.SoulMarkdown;
        return Task.FromResult(new BotDocumentContent(fileName, text, Encoding.UTF8.GetBytes(text), CanSave: true));
    }

    public Task WriteBotDocumentAsync(
        RemoteBot bot,
        string fileName,
        byte[] expectedBytes,
        string content,
        CancellationToken cancellationToken = default)
    {
        if (string.Equals(fileName, "MEMORY.md", StringComparison.OrdinalIgnoreCase))
        {
            bot.MemoryMarkdown = content;
        }
        else
        {
            bot.SoulMarkdown = content;
        }
        Changed?.Invoke();
        return Task.CompletedTask;
    }

    public Task SetBotPausedAsync(RemoteBot bot, bool isPaused, CancellationToken cancellationToken = default)
    {
        bot.IsPaused = isPaused;
        bot.IsOnline = !isPaused;
        Changed?.Invoke();
        return Task.CompletedTask;
    }

    public Task ToggleBotChannelAsync(RemoteBot bot, BotChannelBinding channel, bool enabled, CancellationToken cancellationToken = default)
    {
        for (var i = 0; i < bot.Channels.Count; i++)
        {
            if (string.Equals(bot.Channels[i].Id, channel.Id, StringComparison.Ordinal))
            {
                bot.Channels[i] = bot.Channels[i] with
                {
                    Connected = enabled,
                    Status = enabled ? "Connected" : "Disabled",
                };
                Changed?.Invoke();
                break;
            }
        }
        return Task.CompletedTask;
    }

    public Task ResolveBotWorkItemAsync(
        RemoteBot bot,
        RemoteBotWorkItem item,
        string? status = null,
        CancellationToken cancellationToken = default)
    {
        item.Status = string.IsNullOrWhiteSpace(status) ? "done" : status.Trim();
        Changed?.Invoke();
        return Task.CompletedTask;
    }

    public Task<MobileCloudMachine?> ProvisionCloudAsync(string? name = null, CancellationToken cancellationToken = default)
    {
        var machineName = string.IsNullOrWhiteSpace(name) ? "Octopus Cloud" : name.Trim();
        var deviceId = $"cloud-dev-{++_nextId}";
        _cloudMachine = new MobileCloudMachine(
            Id: $"cm-{++_nextId}",
            Name: machineName,
            DeviceId: deviceId,
            State: "running",
            Stage: "ready",
            Online: true,
            Throttled: false,
            CpuMilli: 2000,
            MemoryMb: 4096,
            DiskGb: 20,
            TrafficGb: 100,
            TotalTrafficBytes: 420_000_000,
            TrafficLimitBytes: 100_000_000_000,
            DiskPeakBytes: 2_400_000_000,
            DiskLimitBytes: 20_000_000_000,
            LastError: null);

        EnsureCloudHost(_cloudMachine);
        Changed?.Invoke();
        return Task.FromResult<MobileCloudMachine?>(_cloudMachine);
    }

    public Task<RemoteHost?> WakeCloudAsync(RemoteHost? host = null, CancellationToken cancellationToken = default)
    {
        if (_cloudMachine is null)
        {
            return Task.FromResult<RemoteHost?>(null);
        }

        _cloudMachine = _cloudMachine with { State = "running", Stage = "ready", Online = true };
        var cloudHost = EnsureCloudHost(_cloudMachine);
        cloudHost.Link = HostLink.Relay;
        cloudHost.CloudState = "running";
        cloudHost.CloudStage = "ready";
        cloudHost.IsPaired = true;
        Changed?.Invoke();
        return Task.FromResult<RemoteHost?>(cloudHost);
    }

    public Task StopCloudAsync(string machineId, CancellationToken cancellationToken = default)
    {
        if (_cloudMachine is not null && string.Equals(_cloudMachine.Id, machineId, StringComparison.Ordinal))
        {
            _cloudMachine = _cloudMachine with { State = "hibernated", Stage = "stopped", Online = false };
            var cloudHost = Hosts.FirstOrDefault(h => h.IsCloud && string.Equals(h.CloudMachineId, machineId, StringComparison.Ordinal));
            if (cloudHost is not null)
            {
                cloudHost.Link = HostLink.Offline;
                cloudHost.CloudState = "hibernated";
                cloudHost.CloudStage = "stopped";
            }
            Changed?.Invoke();
        }
        return Task.CompletedTask;
    }

    public Task<RemoteHost?> ConnectCloudHostAsync(RemoteHost host, CancellationToken cancellationToken = default)
    {
        if (host.IsCloudHibernated)
        {
            return WakeCloudAsync(host, cancellationToken);
        }
        host.IsPaired = true;
        host.Link = HostLink.Relay;
        Changed?.Invoke();
        return Task.FromResult<RemoteHost?>(host);
    }

    public Task<RemoteUsageSummary> GetUsageSummaryAsync(
        RemoteHost host,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        var summary = new RemoteUsageSummary(
            UpdatedAt: now,
            Agents:
            [
                new RemoteAgentUsageCard(
                    AgentId: "claude",
                    AgentName: "Claude Code",
                    Account: "dev@octoterm.si",
                    Plan: "Max 5x",
                    UpdatedAt: now,
                    IsStale: false,
                    UnavailableReason: null,
                    UnavailableHint: null,
                    SessionCostUsd: 1.42,
                    ContextPercent: 38.5,
                    SessionModel: "Claude Opus 4.6",
                    CreditsBalance: "$24.80",
                    CreditsUnlimited: false,
                    Windows:
                    [
                        new RemoteUsageWindow("5h", "5-Hour Window", 42.0, now.AddHours(2), false, "Sonnet/Opus"),
                        new RemoteUsageWindow("7d", "Weekly Quota", 27.5, now.AddDays(4), false, "All Models"),
                    ]),
                new RemoteAgentUsageCard(
                    AgentId: "codex",
                    AgentName: "OpenAI Codex",
                    Account: "team@octoterm.si",
                    Plan: "Pro",
                    UpdatedAt: now,
                    IsStale: false,
                    UnavailableReason: null,
                    UnavailableHint: null,
                    SessionCostUsd: 0.65,
                    ContextPercent: 21.0,
                    SessionModel: "GPT-5.4",
                    CreditsBalance: null,
                    CreditsUnlimited: true,
                    Windows:
                    [
                        new RemoteUsageWindow("5h", "5-Hour Window", 18.0, now.AddHours(3), false, "GPT-5.4"),
                    ]),
            ],
            Accounts:
            [
                new RemoteAgentAccountSummary("acc-1", "claude", "Personal Max", "dev@octoterm.si", "Max 5x", "OAuth", true),
                new RemoteAgentAccountSummary("acc-2", "codex", "Team Pro", "team@octoterm.si", "Pro", "API Key", true),
            ]);
        return Task.FromResult(summary);
    }

    public Task<IReadOnlyList<RemoteSshHost>> ListSshHostsAsync(RemoteHost host, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<RemoteSshHost>>(_sshHosts.TryGetValue(host.Id, out var list) ? [.. list] : []);

    public Task<RemoteSshTestResult> TestSshHostAsync(RemoteHost host, string alias, CancellationToken cancellationToken = default) =>
        Task.FromResult(new RemoteSshTestResult("connected", $"Connected to {alias} in 48ms"));

    public Task<IReadOnlyList<RemoteTunnel>> ListTunnelsAsync(RemoteHost host, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<RemoteTunnel>>(_tunnels.TryGetValue(host.Id, out var list) ? [.. list] : []);

    public Task<RemoteTunnel> CreateTunnelAsync(RemoteHost host, CreateRemoteTunnelRequest request, CancellationToken cancellationToken = default)
    {
        if (!_tunnels.TryGetValue(host.Id, out var list))
        {
            list = [];
            _tunnels[host.Id] = list;
        }
        var projectId = request.ProjectId ?? host.Projects.FirstOrDefault()?.Id ?? "global";
        var projectName = host.Projects.FirstOrDefault(p => p.Id == projectId)?.Name ?? host.Name;
        var tunnel = new RemoteTunnel(
            ProjectId: projectId,
            ProjectName: projectName,
            SshHost: request.SshHost,
            TunnelId: $"tun-{++_nextId}",
            Name: string.IsNullOrWhiteSpace(request.Name) ? $"{request.SshHost}:{request.TargetPort}" : request.Name.Trim(),
            Kind: request.IsRemote ? "remote" : "local",
            BindAddress: string.IsNullOrWhiteSpace(request.BindAddress) ? "127.0.0.1" : request.BindAddress.Trim(),
            ListenPort: request.ListenPort,
            TargetHost: string.IsNullOrWhiteSpace(request.TargetHost) ? "127.0.0.1" : request.TargetHost.Trim(),
            TargetPort: request.TargetPort,
            AutoStart: request.AutoStart,
            AutoReconnect: request.AutoReconnect,
            State: request.StartImmediately ? "running" : "stopped",
            Failure: null,
            Detail: request.StartImmediately ? "Forwarding active" : "Stopped",
            Warning: null,
            IsActive: request.StartImmediately,
            RecentLog: ["Tunnel created"]);
        list.Insert(0, tunnel);
        Changed?.Invoke();
        return Task.FromResult(tunnel);
    }

    public Task<RemoteTunnel> StartTunnelAsync(RemoteHost host, string projectId, string tunnelId, CancellationToken cancellationToken = default)
    {
        var updated = UpdateTunnelState(host.Id, tunnelId, "running", isActive: true, "Forwarding active");
        Changed?.Invoke();
        return Task.FromResult(updated);
    }

    public Task<RemoteTunnel> StopTunnelAsync(RemoteHost host, string projectId, string tunnelId, CancellationToken cancellationToken = default)
    {
        var updated = UpdateTunnelState(host.Id, tunnelId, "stopped", isActive: false, "Stopped by user");
        Changed?.Invoke();
        return Task.FromResult(updated);
    }

    public Task DeleteTunnelAsync(RemoteHost host, string projectId, string tunnelId, CancellationToken cancellationToken = default)
    {
        if (_tunnels.TryGetValue(host.Id, out var list))
        {
            list.RemoveAll(t => string.Equals(t.TunnelId, tunnelId, StringComparison.Ordinal));
            Changed?.Invoke();
        }
        return Task.CompletedTask;
    }

    public Task<RemoteHostSettings> GetHostSettingsAsync(RemoteHost host, CancellationToken cancellationToken = default)
    {
        if (!_hostSettings.TryGetValue(host.Id, out var settings))
        {
            settings = CreateDefaultHostSettings();
            _hostSettings[host.Id] = settings;
        }
        return Task.FromResult(settings);
    }

    public Task<RemoteHostSettings> UpdateHostSettingsAsync(
        RemoteHost host,
        UpdateHostSettingsMessage update,
        CancellationToken cancellationToken = default)
    {
        var current = _hostSettings.TryGetValue(host.Id, out var existing) ? existing : CreateDefaultHostSettings();
        var agents = current.Agents.ToList();
        if (!string.IsNullOrWhiteSpace(update.ToggleAgentId) && update.ToggleAgentEnabled.HasValue)
        {
            for (var i = 0; i < agents.Count; i++)
            {
                if (string.Equals(agents[i].Id, update.ToggleAgentId, StringComparison.Ordinal))
                {
                    agents[i] = agents[i] with { Enabled = update.ToggleAgentEnabled.Value };
                }
            }
        }

        var updated = current with
        {
            LaunchAtLogin = update.LaunchAtLogin ?? current.LaunchAtLogin,
            CloseToTray = update.CloseToTray ?? current.CloseToTray,
            TerminalFontSize = update.TerminalFontSize ?? current.TerminalFontSize,
            RestoreItemsOnStartup = update.RestoreItemsOnStartup ?? current.RestoreItemsOnStartup,
            ResumeAgentsOnRestart = update.ResumeAgentsOnRestart ?? current.ResumeAgentsOnRestart,
            ConfirmMultilinePaste = update.ConfirmMultilinePaste ?? current.ConfirmMultilinePaste,
            DefaultSurface = update.DefaultSurface ?? current.DefaultSurface,
            UseSystemProxy = update.UseSystemProxy ?? current.UseSystemProxy,
            CollabEnabled = update.CollabEnabled ?? current.CollabEnabled,
            AllowRemoteHosts = update.AllowRemoteHosts ?? current.AllowRemoteHosts,
            CleanupDeleteMerged = update.CleanupDeleteMerged ?? current.CleanupDeleteMerged,
            CleanupDeleteUnchanged = update.CleanupDeleteUnchanged ?? current.CleanupDeleteUnchanged,
            CleanupDeleteInactive = update.CleanupDeleteInactive ?? current.CleanupDeleteInactive,
            Agents = agents,
        };
        _hostSettings[host.Id] = updated;
        Changed?.Invoke();
        return Task.FromResult(updated);
    }

    public Task<RemoteCleanupResult> RunWorkspaceCleanupAsync(RemoteHost host, CancellationToken cancellationToken = default)
    {
        var current = _hostSettings.TryGetValue(host.Id, out var existing) ? existing : CreateDefaultHostSettings();
        var removed = current.CleanupCandidateCount;
        var summary = removed > 0 ? $"Removed {removed} stale worktrees" : "No stale worktrees found";
        _hostSettings[host.Id] = current with { CleanupCandidateCount = 0, CleanupLastSummary = summary };
        Changed?.Invoke();
        return Task.FromResult(new RemoteCleanupResult(removed, 0, summary));
    }

    public bool? GetLanPreference(string hostId) =>
        _lanPreferences.TryGetValue(hostId, out var pref) ? pref : null;

    public Task SetLanPreferenceAsync(string hostId, bool enabled, CancellationToken cancellationToken = default)
    {
        _lanPreferences[hostId] = enabled;
        Changed?.Invoke();
        return Task.CompletedTask;
    }

    public string? ActiveTeamId => _activeTeamId;

    public IReadOnlyList<MobileTeamSpace> Teams => _teams;

    public Task<IReadOnlyList<MobileTeamSpace>> ListTeamsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<MobileTeamSpace>>(_teams.ToArray());

    public Task<IReadOnlyList<MobileTeamMachine>> ListTeamMachinesAsync(string teamId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(teamId) || !_teamMachines.TryGetValue(teamId.Trim(), out var list))
        {
            return Task.FromResult<IReadOnlyList<MobileTeamMachine>>([]);
        }
        return Task.FromResult<IReadOnlyList<MobileTeamMachine>>(list.ToArray());
    }

    public Task<IReadOnlyList<MobileTeamSession>> ListTeamSessionsAsync(string teamId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(teamId) || !_teamSessions.TryGetValue(teamId.Trim(), out var list))
        {
            return Task.FromResult<IReadOnlyList<MobileTeamSession>>([]);
        }
        return Task.FromResult<IReadOnlyList<MobileTeamSession>>(list.ToArray());
    }

    public Task SetActiveTeamAsync(string? teamId, CancellationToken cancellationToken = default)
    {
        _activeTeamId = string.IsNullOrWhiteSpace(teamId) ? null : teamId.Trim();
        Changed?.Invoke();
        return Task.CompletedTask;
    }

    public Task<RemoteHost?> OpenTeamMachineAsync(MobileTeamMachine machine, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(machine);
        var key = !string.IsNullOrWhiteSpace(machine.DeviceId) ? machine.DeviceId : machine.Id;
        var existing = Hosts.FirstOrDefault(h =>
            string.Equals(h.Id, key, StringComparison.Ordinal)
            || string.Equals(h.CloudMachineId, machine.Id, StringComparison.Ordinal));
        if (existing is not null)
        {
            return Task.FromResult<RemoteHost?>(existing);
        }

        var host = new RemoteHost(key, machine.Name, machine.IsOnline ? HostLink.Relay : HostLink.Offline, isPaired: true)
        {
            Platform = machine.RegionOrOs ?? (machine.Kind == MobileTeamMachineKind.Cloud ? "Linux (Cloud)" : "Linux"),
            IsCloud = machine.Kind == MobileTeamMachineKind.Cloud,
            CloudMachineId = machine.Kind == MobileTeamMachineKind.Cloud ? machine.Id : null,
            CloudState = machine.State,
            Agents = [Claude, Codex],
        };
        var proj = AddProject(host, "team-workspace", "/workspace", "#5B5BD6");
        _ = AddSession(
            proj,
            $"{machine.Name} Session",
            SessionKind.Agent,
            "claude",
            "Claude Sonnet 4.6 · High",
            SessionActivity.Idle,
            "Team workspace ready",
            isGui: true,
            DateTimeOffset.UtcNow.AddMinutes(-10),
            DateTimeOffset.UtcNow.AddMinutes(-2));
        Hosts.Add(host);
        Changed?.Invoke();
        return Task.FromResult<RemoteHost?>(host);
    }

    private RemoteTunnel UpdateTunnelState(string hostId, string tunnelId, string state, bool isActive, string detail)
    {
        if (_tunnels.TryGetValue(hostId, out var list))
        {
            for (var i = 0; i < list.Count; i++)
            {
                if (string.Equals(list[i].TunnelId, tunnelId, StringComparison.Ordinal))
                {
                    list[i] = list[i] with
                    {
                        State = state,
                        IsActive = isActive,
                        Detail = detail,
                    };
                    return list[i];
                }
            }
        }
        throw new IOException($"Tunnel '{tunnelId}' not found.");
    }

    private RemoteHost EnsureCloudHost(MobileCloudMachine machine)
    {
        var existing = Hosts.FirstOrDefault(h => h.IsCloud && string.Equals(h.CloudMachineId, machine.Id, StringComparison.Ordinal));
        if (existing is not null)
        {
            existing.Name = machine.Name;
            existing.CloudState = machine.State;
            existing.CloudStage = machine.Stage;
            return existing;
        }

        var cloudHost = new RemoteHost(machine.DeviceId ?? $"cloud:{machine.Id}", machine.Name, machine.Online ? HostLink.Relay : HostLink.Offline, isPaired: true)
        {
            IsCloud = true,
            CloudMachineId = machine.Id,
            CloudState = machine.State,
            CloudStage = machine.Stage,
            Platform = "Linux (Cloud)",
            Agents = [Claude, Codex],
        };
        _ = AddProject(cloudHost, "workspace", "/workspace", "#0EA5E9");
        Hosts.Insert(0, cloudHost);
        return cloudHost;
    }

    private void SeedPlatformAndCloud(RemoteHost mac, RemoteHost station, bool localOnly)
    {
        _lanPreferences[mac.Id] = true;
        _lanPreferences[station.Id] = false;

        _sshHosts[mac.Id] =
        [
            new("prod-api", "10.0.12.8", "deploy", 22, "ssh", true),
            new("staging-db", "10.0.12.21", "postgres", 2222, "ssh", true),
        ];
        _tunnels[mac.Id] =
        [
            new(mac.Projects[0].Id, mac.Projects[0].Name, "prod-api", "tun-1", "Staging API", "local", "127.0.0.1", 8080, "127.0.0.1", 8080, true, true, "running", null, "Forwarding active", null, true, ["Connected to prod-api"]),
            new(mac.Projects[0].Id, mac.Projects[0].Name, "staging-db", "tun-2", "Postgres Tunnel", "local", "127.0.0.1", 5432, "127.0.0.1", 5432, false, true, "stopped", null, "Idle", null, false, ["Tunnel stopped"]),
        ];
        _hostSettings[mac.Id] = CreateDefaultHostSettings();
        _hostSettings[station.Id] = CreateDefaultHostSettings();

        if (!localOnly)
        {
            _cloudMachine = new MobileCloudMachine(
                Id: "cm-demo-1",
                Name: "Octopus Cloud",
                DeviceId: "cloud-demo-1",
                State: "hibernated",
                Stage: "stopped",
                Online: false,
                Throttled: false,
                CpuMilli: 2000,
                MemoryMb: 4096,
                DiskGb: 20,
                TrafficGb: 100,
                TotalTrafficBytes: 1_240_000_000,
                TrafficLimitBytes: 100_000_000_000,
                DiskPeakBytes: 3_100_000_000,
                DiskLimitBytes: 20_000_000_000,
                LastError: null);

            var now = DateTimeOffset.UtcNow;
            _teams.Add(new MobileTeamSpace("team-eng", "Octopus Core", "octopus-core", "Admin", "Team", MemberCount: 6, MachineCount: 2, now.AddDays(-90)));
            _teams.Add(new MobileTeamSpace("team-mobile", "Mobile Guild", "mobile-guild", "Member", "Pro", MemberCount: 4, MachineCount: 1, now.AddDays(-30)));

            _teamMachines["team-eng"] =
            [
                new MobileTeamMachine(
                    Id: "tcm-build-01",
                    TeamId: "team-eng",
                    Name: "Core Build Box",
                    Kind: MobileTeamMachineKind.Cloud,
                    DeviceId: station.Id,
                    State: "running",
                    IsOnline: true,
                    AccessLevel: "operator",
                    RegionOrOs: "hk-01",
                    Tags: ["cloud", "ci", "hk-01"],
                    LastSeenAt: now.AddMinutes(-1)),
                new MobileTeamMachine(
                    Id: "tsh-gpu-01",
                    TeamId: "team-eng",
                    Name: "GPU Training Node",
                    Kind: MobileTeamMachineKind.SelfHosted,
                    DeviceId: "team-gpu-01",
                    State: "offline",
                    IsOnline: false,
                    AccessLevel: "viewer",
                    RegionOrOs: "Linux x64",
                    Tags: ["gpu", "a100", "prod"],
                    LastSeenAt: now.AddHours(-4)),
            ];
            _teamMachines["team-mobile"] =
            [
                new MobileTeamMachine(
                    Id: "tsh-mac-01",
                    TeamId: "team-mobile",
                    Name: "iOS Build Mini",
                    Kind: MobileTeamMachineKind.SelfHosted,
                    DeviceId: mac.Id,
                    State: "online",
                    IsOnline: true,
                    AccessLevel: "operator",
                    RegionOrOs: "macOS arm64",
                    Tags: ["macos", "ios", "xcode"],
                    LastSeenAt: now.AddMinutes(-2)),
            ];

            _teamSessions["team-eng"] =
            [
                new MobileTeamSession(
                    Id: "tsess-1",
                    TeamId: "team-eng",
                    HostId: "tcm-build-01",
                    HostDeviceId: station.Id,
                    SessionId: "sess-team-release",
                    Title: "Release v2.0 Pipeline",
                    ProjectName: "Octopus",
                    AgentId: "claude",
                    Status: "active",
                    PendingApprovalCount: 1,
                    LastActivityAt: now.AddMinutes(-3)),
            ];
            _teamSessions["team-mobile"] =
            [
                new MobileTeamSession(
                    Id: "tsess-2",
                    TeamId: "team-mobile",
                    HostId: "tsh-mac-01",
                    HostDeviceId: mac.Id,
                    SessionId: "sess-team-parity",
                    Title: "AwAUI Parity Audit",
                    ProjectName: "Octopus",
                    AgentId: "codex",
                    Status: "active",
                    PendingApprovalCount: 0,
                    LastActivityAt: now.AddMinutes(-8)),
            ];
        }
    }

    private static RemoteHostSettings CreateDefaultHostSettings() => new(
        Theme: "system",
        Density: "compact",
        Language: "zh-CN",
        LaunchAtLogin: true,
        CloseToTray: true,
        UpdateMode: "auto",
        UpdateChannel: "stable",
        TerminalFontSize: 13,
        ScrollbackLines: 10000,
        Shell: "/bin/zsh",
        AvailableShells: ["/bin/zsh", "/bin/bash"],
        RestoreItemsOnStartup: true,
        ResumeAgentsOnRestart: true,
        ConfirmMultilinePaste: true,
        DefaultAgentId: "claude",
        DefaultSurface: "gui",
        DefaultPermission: "ask",
        UseSystemProxy: true,
        CollabEnabled: true,
        AllowRemoteHosts: true,
        Agents:
        [
            new("claude", "Claude Code", true, "2.1.4", true, "claude-opus-4-6", "high", "gui", true),
            new("codex", "OpenAI Codex", true, "0.24.0", true, "gpt-5.4", "medium", "gui", true),
            new("gemini", "Gemini CLI", false, null, false, null, null, "terminal", true),
        ],
        Providers:
        [
            new("cowork", "CoWork Gateway", "anthropic", "https://nextco.work", true, true, 12, true),
        ],
        CleanupDeleteMerged: true,
        CleanupDeleteUnchanged: false,
        CleanupDeleteInactive: true,
        CleanupInactiveDays: 14,
        CleanupCandidateCount: 3,
        CleanupLastSummary: null,
        Plugins:
        [
            new("agent-usage", "Agent Usage", "1.2.0", "builtin", true, "running", null),
        ]);

    public static RemoteFileKind DetectFileKind(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".md" or ".markdown" => RemoteFileKind.Markdown,
            ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".svg" or ".bmp" => RemoteFileKind.Image,
            ".mp4" or ".mov" or ".webm" or ".mkv" or ".m4v" => RemoteFileKind.Video,
            ".zip" or ".bin" or ".exe" or ".dll" => RemoteFileKind.Binary,
            _ => RemoteFileKind.Text,
        };
    }

    private RemoteProject AddProject(RemoteHost host, string name, string path, string color)
    {
        var project = new RemoteProject(host, $"proj-{++_nextId}", name, path, color);
        host.Projects.Add(project);
        return project;
    }

    private RemoteSession AddSession(
        RemoteProject project,
        string title,
        SessionKind kind,
        string? agentId,
        string? subtitle,
        SessionActivity activity,
        string? summary,
        bool isGui,
        DateTimeOffset createdAt,
        DateTimeOffset lastActivityAt)
    {
        var session = new RemoteSession(project, $"sess-{++_nextId}", title, kind, agentId, subtitle, activity, isGui)
        {
            Summary = summary,
            CreatedAt = createdAt,
            LastActivityAt = lastActivityAt,
        };
        project.Sessions.Add(session);
        return session;
    }

    private void SeedConversations(RemoteSession handshake, RemoteSession resize, RemoteSession watch, PendingApproval approval)
    {
        var now = DateTimeOffset.UtcNow;
        _conversations[handshake.Id] =
        [
            new ConversationEntry(
                "c-1",
                IsUser: true,
                "请检查 E2E 握手流程并画出状态流转图，然后运行测试向量。",
                now.AddMinutes(-12)),
            new ConversationEntry(
                "c-2",
                IsUser: false,
                """
                已完成 **ECDH P-256 + HKDF-SHA256** 握手校验，状态流转如下：

                ```mermaid
                graph LR
                  A[ClientHello] --> B[KeyVerify]
                  B --> C[AesGcmSession]
                ```

                下一步准备执行 `dotnet test tests/Octopus.Remote.Tests -c Release` 验证测试向量。
                """,
                now.AddMinutes(-10),
                Steps:
                [
                    new ConversationStep("Read", "src/Octopus.Remote/Security/Handshake.cs"),
                    new ConversationStep("Edit", "src/Octopus.Remote/Security/RecordCipher.cs"),
                ],
                Approval: approval),
        ];

        _conversations[resize.Id] =
        [
            new ConversationEntry("c-3", IsUser: true, "请确认移动端与桌面终端尺寸同步逻辑。", now.AddMinutes(-6)),
            new ConversationEntry(
                "c-4",
                IsUser: false,
                "正在核对 `TerminalControl` 的视口测量和 `ClaimSizeAsync` 时序。",
                now.AddMinutes(-4),
                Steps: [new ConversationStep("Search", "ClaimSizeAsync")]),
        ];

        _conversations[watch.Id] = [];
    }

    private void SeedBots(RemoteHost mac, RemoteHost station, DateTimeOffset now)
    {
        var opsBot = new RemoteBot(mac, "bot-ops", "Release Guardian", "claude", "自动化发布与 CI 巡检", "#D97757")
        {
            SoulMarkdown = "# Release Guardian\n\n负责每日巡检 CI 构建、监控线上错误并汇总发布说明。",
            MemoryMarkdown = "- v1.0.3040 released cleanly\n- Watch Linux glibc 2.28 check on CI",
            HomePath = "~/.octopus/bots/release-guardian",
        };
        opsBot.Channels.Add(new BotChannelBinding("ch-1", "github", "GitHub Actions", "Connected", true));
        opsBot.Channels.Add(new BotChannelBinding("ch-2", "slack", "#releases", "Connected", true));
        opsBot.Schedules.Add(new BotCalendarEntry("sch-1", opsBot.Id, opsBot.Name, "每日 CI 健康摘要", "每天 09:00", now.AddHours(6), true));
        opsBot.Schedules.Add(new BotCalendarEntry("sch-2", opsBot.Id, opsBot.Name, "依赖安全审计", "每周一 10:00", now.AddDays(2), false));
        opsBot.Items.Add(new RemoteBotWorkItem(opsBot, "wi-1", 101, "每日 CI 健康摘要", "working")
        {
            StartAt = now.AddHours(-2),
            DueAt = now.AddHours(4),
            Progress = 65,
            Meta = "All Linux/macOS jobs green",
        });
        opsBot.Items.Add(new RemoteBotWorkItem(opsBot, "wi-2", 102, "确认发布签名校验", "needsYou")
        {
            StartAt = now.AddDays(-1),
            DueAt = now.AddHours(-3),
            Question = "Approve signing verification for preview build?",
            Progress = 80,
        });
        opsBot.Items.Add(new RemoteBotWorkItem(opsBot, "wi-3", 103, "整理下月依赖升级清单", "planned")
        {
            Meta = "Unscheduled backlog",
        });
        var opsHomeChat = new RemoteSession(
            mac.Projects[0],
            "bchat-ops-home",
            "Release Guardian Home",
            SessionKind.Agent,
            "claude",
            "Bot Home",
            SessionActivity.Idle,
            isGuiConversation: true);
        opsBot.Sessions.Add(opsHomeChat);
        _conversations[opsHomeChat.Id] =
        [
            new ConversationEntry("bc-1", IsUser: false, "Release Guardian is online and watching CI pipelines.", now.AddMinutes(-15)),
        ];
        mac.Bots.Add(opsBot);

        var codeBot = new RemoteBot(station, "bot-review", "PR Reviewer", "codex", "代码审查与测试覆盖检查", "#10A37F")
        {
            SoulMarkdown = "# PR Reviewer\n\n关注边界条件、NativeAOT 兼容性与回归测试。",
            MemoryMarkdown = "- Prioritize NativeAOT reflection warnings",
            HomePath = "~/.octopus/bots/pr-reviewer",
        };
        codeBot.Channels.Add(new BotChannelBinding("ch-3", "discord", "#dev-reviews", "Connected", true));
        codeBot.Items.Add(new RemoteBotWorkItem(codeBot, "wi-4", 201, "Mobile Phase 6D PR Review", "planned")
        {
            StartAt = now.AddDays(1),
            DueAt = now.AddDays(1).AddHours(3),
            Progress = 20,
        });
        station.Bots.Add(codeBot);

        mac.BotGroups.Add(new RemoteBotGroup(mac, "grp-1", "发布协作群", ["Release Guardian", "PR Reviewer"])
        {
            LastMessagePreview = "所有 Wave 2 迁移模块均已通过自动化检查。",
        });
    }

    private void SeedFiles(RemoteProject octopus)
    {
        _projectFiles[octopus.Id] =
        [
            new("src", "src", true),
            new("tests", "tests", true),
            new("README.md", "README.md", false, 4096, RemoteFileKind.Markdown),
            new("MobileAwApplication.cs", "src/Octopus.Mobile/MobileAwApplication.cs", false, 3210, RemoteFileKind.Text),
            new("logo.png", "Assets/logo.png", false, 8192, RemoteFileKind.Image),
            new("demo-preview.mp4", "Assets/demo-preview.mp4", false, 1_450_000, RemoteFileKind.Video),
        ];

        _fileContents["README.md"] = new RemoteFileContent(
            "README.md",
            "README.md",
            RemoteFileKind.Markdown,
            Text: """
                # Octopus Mobile (AwAUI)

                - Four-tab Arc touch navigation (`Activity`, `Bots`, `Devices`, `Me`)
                - Real-time remote terminal via `Octopus.Terminal.AwAUI`
                - Native Markdown + Mermaid rendering

                ```mermaid
                graph TD
                  Phone[Octopus Mobile] --> Relay[E2E Encrypted Relay]
                  Relay --> Host[Desktop Host]
                ```
                """);

        _fileContents["src/Octopus.Mobile/MobileAwApplication.cs"] = new RemoteFileContent(
            "src/Octopus.Mobile/MobileAwApplication.cs",
            "MobileAwApplication.cs",
            RemoteFileKind.Text,
            Text: """
                public sealed class MobileAwApplication : Application
                {
                    public override void Initialize()
                    {
                        ArcMobileControls.Register();
                        ArcBundleControls.Register();
                    }
                }
                """);

        // Minimal valid 1x1 PNG header bytes so ImageProbe parses width/height cleanly.
        byte[] samplePng =
        [
            0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
            0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
            0x00, 0x00, 0x00, 0x80, 0x00, 0x00, 0x00, 0x80,
            0x08, 0x06, 0x00, 0x00, 0x00, 0xC3, 0x3E, 0x61,
            0xCB, 0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4E,
            0x44, 0xAE, 0x42, 0x60, 0x82,
        ];
        _fileContents["Assets/logo.png"] = new RemoteFileContent(
            "Assets/logo.png",
            "logo.png",
            RemoteFileKind.Image,
            Bytes: samplePng,
            MimeType: "image/png");

        _fileContents["Assets/demo-preview.mp4"] = new RemoteFileContent(
            "Assets/demo-preview.mp4",
            "demo-preview.mp4",
            RemoteFileKind.Video,
            MediaUri: new Uri("https://octoterm.si/media/demo-preview.mp4"),
            MimeType: "video/mp4");

        _projectChanges[octopus.Id] =
        [
            new RemoteChange(
                "src/Octopus.Mobile/MobileAwApplication.cs",
                "Modified",
                12,
                3,
                "@@ -430,8 +430,17 @@\n         var explicitStore = _remoteStore ?? MobileHost.RemoteStore;\n-        if (MobileHost.HasExplicitWorkspace)\n-            return;\n+        if (explicitStore is not null)\n+        {\n+            MobileHost.TryBindLiveRemote(explicitStore, out var bound, bindEvenWhenUnpaired: true);\n+        }"),
            new RemoteChange(
                "src/Octopus.Mobile/Shell/MainTabsPage.cs",
                "Added",
                24,
                0,
                "@@ -0,0 +1,4 @@\n+// Four-tab mobile shell\n+public sealed class MainTabsPage : Component\n+{\n+}"),
        ];
    }

    private sealed class DemoTerminalConnectionFactory(RemoteSession session) : ITerminalConnectionFactory
    {
        public ITerminalConnection Start(LaunchSpec spec, int columns, int rows) =>
            new DemoTerminalConnection(session);
    }

    private sealed class DemoTerminalConnection : ITerminalConnection
    {
        private readonly Channel<byte[]> _output = Channel.CreateUnbounded<byte[]>();
        private readonly TaskCompletionSource<TerminalExit> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public DemoTerminalConnection(RemoteSession session)
        {
            var banner = $"\u001b[36m[octopus:{session.Project.Host.Name}]\u001b[0m {session.Project.Name} — {session.Title}\r\n$ ";
            _output.Writer.TryWrite(Encoding.UTF8.GetBytes(banner));
        }

        public int ProcessId => 1001;
        public Task<TerminalExit> Exited => _exit.Task;

        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadOutputAsync([EnumeratorCancellation] CancellationToken ct = default)
        {
            await foreach (var chunk in _output.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                yield return chunk;
            }
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> input, CancellationToken ct = default)
        {
            var text = Encoding.UTF8.GetString(input.Span);
            var response = text.Contains('\r') || text.Contains('\n')
                ? $"{text}\r\n\u001b[32mok\u001b[0m\r\n$ "
                : text;
            _output.Writer.TryWrite(Encoding.UTF8.GetBytes(response));
            return ValueTask.CompletedTask;
        }

        public ValueTask ResizeAsync(int columns, int rows, int pixelWidth, int pixelHeight) => ValueTask.CompletedTask;
        public ValueTask SignalAsync(TerminalSignal signal) => ValueTask.CompletedTask;
        public ValueTask<string?> GetForegroundProcessNameAsync() => ValueTask.FromResult<string?>("zsh");

        public ValueTask DisposeAsync()
        {
            _output.Writer.TryComplete();
            _exit.TrySetResult(new TerminalExit(0, null));
            return ValueTask.CompletedTask;
        }
    }
}
