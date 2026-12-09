using System.Collections.ObjectModel;
using Avalonia.Threading;
using Octopus.Core.Projects;
using Octopus.Mobile.Common;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Client;
using Octopus.Remote.Relay;
using Octopus.Remote.Security;
using Octopus.Terminal;

namespace Octopus.Mobile.Demo;

/// <summary>
/// Hosts, projects and sessions made up for the preview and the tests: three paired computers; of the account, one
/// that takes its access password (<see cref="DemoAccessPassword"/>), one that only pairs and one that is offline; two
/// phones (this one and another); and seven sessions of which one waits for the user. Without an account (<c>localOnly</c>) only the two that need
/// no service are there. Nothing here talks to a network.
/// </summary>
public sealed partial class DemoWorkspace : IRemoteWorkspace, IMobileMarkdownServicesProvider
{
    private static readonly AgentOption Claude = new("claude", "Claude", "C", "#D97757", ["Fable 5.2", "Opus 5.5", "Sonnet 5.5"], ["低", "中", "高", "极高"], SupportsAcp: true);
    private static readonly AgentOption Codex = new("codex", "Codex", "X", "#1F9D74", ["GPT-6", "GPT-6 mini"], ["低", "中", "高"], SupportsAcp: true);

    private readonly Dictionary<string, Func<DemoTerminalConnection>> _screens = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DemoTerminalFactory> _factories = new(StringComparer.Ordinal);
    private readonly Lazy<MobileMarkdownImagePipeline> _markdownImages;
    private int _nextId = 100;

    MobileMarkdownImagePipeline IMobileMarkdownServicesProvider.MarkdownImages => _markdownImages.Value;

    /// <summary>How long the made-up host takes to allow a pairing request.</summary>
    public TimeSpan PairingDelay { get; init; } = TimeSpan.FromSeconds(3);

    /// <param name="localOnly">Only the computers a phone without an account has: paired, and reached directly or not at all.</param>
    public DemoWorkspace(bool localOnly = false)
    {
        _markdownImages = new Lazy<MobileMarkdownImagePipeline>(() => new MobileMarkdownImagePipeline(this, diskCacheDirectory: null));
        var mac = new RemoteHost("mac", "MacBook Pro", HostLink.Lan, isPaired: true) { Agents = [Claude, Codex] };
        var coreGroup = new RemoteProjectGroup(mac, "g-core", "核心产品") { Color = "#6366F1", MergeWorkspaces = true };
        mac.ProjectGroups.Add(coreGroup);
        var octopus = Add(mac, "Octopus", "~/code/Octopus", "#5B5BD6", coreGroup.Id);
        var server = Add(mac, "OctopusServer", "~/code/OctopusServer", "#1F9D74", coreGroup.Id);
        var arc = Add(mac, "TKCode.Arc", "~/code/TKCode.Arc", "#D97757");

        var now = DateTimeOffset.UtcNow;
        var handshake = Add(octopus, "远程协议握手实现", Claude, "Fable 5.2 · 极高", SessionActivity.Waiting, "要运行 dotnet test 吗？",
            createdAt: now.AddMinutes(-20), lastActivityAt: now.AddMinutes(-1));
        _screens[handshake.Id] = () => new DemoTerminalConnection(
            DemoScreens.Asking("Octopus", "握手和记录加密写完了，先跑一遍测试向量。", "dotnet test Octopus.Remote.Tests"),
            input => AnswerPermission(handshake, input));

        var resize = Add(octopus, "修复终端尺寸同步", Claude, "Fable 5.2 · 高", SessionActivity.Working, "正在改 TerminalSession.cs",
            createdAt: now.AddMinutes(-35), lastActivityAt: now.AddMinutes(-3));
        _screens[resize.Id] = () => new DemoTerminalConnection(
            DemoScreens.Working("Octopus", "正在把尺寸变化排进输出序列", "src/Octopus.Terminal.Avalonia/TerminalSession.cs"), Echo);

        var watch = Add(octopus, "dotnet watch", null, "zsh", SessionActivity.Idle, null,
            createdAt: now.AddHours(-2));
        _screens[watch.Id] = () => new DemoTerminalConnection(DemoScreens.Shell("Octopus"), input => Shell("Octopus", input));

        var relay = Add(server, "中转隧道对接", Codex, "GPT-6 · 高", SessionActivity.Working, "运行 dotnet build",
            createdAt: now.AddMinutes(-45), lastActivityAt: now.AddMinutes(-2));
        _screens[relay.Id] = () => new DemoTerminalConnection(
            DemoScreens.Working("OctopusServer", "控制连接和数据连接已经分开", "运行 dotnet build OctopusServer.slnx"), Echo);

        var ghostty = Add(arc, "ghostty 的 iOS 构建", Claude, "Fable 5.2 · 高", SessionActivity.Error, "zig build 失败：找不到 iOS SDK",
            createdAt: now.AddMinutes(-50), lastActivityAt: now.AddMinutes(-8), lastCompletedAt: now.AddMinutes(-8), lastOutcome: SessionOutcome.Error);
        _screens[ghostty.Id] = () => new DemoTerminalConnection(
            DemoScreens.Failed("TKCode.Arc", "运行 tools/terminal/build-ghostty.sh ios-arm64", "zig build 失败：找不到 iOS SDK"), Echo);

        var station = new RemoteHost("station", "工作站", HostLink.Relay, isPaired: true) { Agents = [Codex] };
        var console = Add(station, "web-console", "~/srv/web-console", "#3B82D6");
        var migrate = Add(console, "升级数据库迁移", Codex, "GPT-6 · 中", SessionActivity.Idle, null,
            createdAt: now.AddMinutes(-40), lastActivityAt: now.AddMinutes(-6), lastCompletedAt: now.AddMinutes(-6), lastOutcome: SessionOutcome.Completed);
        // Delegated here by an agent on another computer (multi-agent collaboration across devices).
        migrate.OriginDevice = "MacBook Pro";
        migrate.OriginSession = "Claude Code · 登录重构";
        // Runs as a GUI conversation on the computer: the phone shows its details, not a terminal.
        Add(console, "接口文档整理", Codex, "GPT-6 · 高", SessionActivity.Idle, "上一轮写好了 docs/api.md", gui: true,
            createdAt: now.AddHours(-1), lastActivityAt: now.AddMinutes(-24), lastCompletedAt: now.AddMinutes(-24), lastOutcome: SessionOutcome.Completed);
        _screens[migrate.Id] = () => new DemoTerminalConnection(
            DemoScreens.Lines("\u001b[35m●\u001b[0m 迁移已经生成并应用，测试全部通过。", "", "> "), Echo);

        var mini = new RemoteHost("mini", "Mac mini", HostLink.Offline, isPaired: true)
        {
            LastSeen = DateTimeOffset.Now.AddHours(-11),
        };
        var linux = new RemoteHost("linux", "Linux 服务器", HostLink.Relay, isPaired: false);
        // Online, not paired, and lets the account's devices in with its access password (DemoAccessPassword).
        var desk = new RemoteHost("desk", "Windows 台式机", HostLink.Relay, isPaired: false) { AcceptsPassword = true, Platform = "Windows" };
        // Of the account, not paired, and not running: only named.
        var laptop = new RemoteHost("laptop", "旧笔记本", HostLink.Offline, isPaired: false)
        {
            LastSeen = DateTimeOffset.Now.AddDays(-3),
            Platform = "macOS",
        };

        Hosts = localOnly ? [mac, mini] : [mac, station, mini, desk, linux, laptop];
        SeedDemoBots(mac, station);
        SeedDemoBotGroups(mac, station);
        OtherDevices = localOnly
            ? []
            : [new AccountDevice("phone", "Demo 的 iPhone", IsCurrent: true, IsOnline: true, DateTimeOffset.Now, "iOS"),
               new AccountDevice("pixel", "Pixel 9", IsCurrent: false, IsOnline: false, DateTimeOffset.Now.AddDays(-2), "Android")];
    }

    /// <summary>The access password of the made-up computer that takes one ("Windows 台式机").</summary>
    public const string DemoAccessPassword = "DEMO-2345";

    /// <summary>How long checking an access password takes: the real derivation takes a moment too.</summary>
    public TimeSpan AccessDelay { get; init; } = TimeSpan.FromMilliseconds(600);

    public ObservableCollection<RemoteHost> Hosts { get; }

    public ObservableCollection<AccountDevice> OtherDevices { get; }

    public async Task<AccessOutcome> AccessWithPasswordAsync(RemoteHost host, string password, CancellationToken cancellationToken = default)
    {
        if (AccessPassword.Normalize(password) is not { } normalized) return AccessOutcome.NotAPassword;
        try { await Task.Delay(AccessDelay, cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { return AccessOutcome.Cancelled; }
        if (!host.IsOnline) return AccessOutcome.Unreachable;
        if (!host.AcceptsPassword) return AccessOutcome.PasswordOff;
        if (normalized != AccessPassword.Normalize(DemoAccessPassword)) return AccessOutcome.WrongPassword;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            host.IsPaired = true;
            host.AcceptsPassword = false;
            if (host.Agents.Count == 0) host.Agents = [Claude];
            if (host.Projects.Count == 0) Add(host, "infra", "~/infra");
        });
        return AccessOutcome.Granted;
    }

    public Task<RemoteSession> CreateSessionAsync(RemoteProject project, NewSessionRequest request, CancellationToken cancellationToken = default)
    {
        var agent = request.AgentId is null ? null : project.Host.Agents.FirstOrDefault(a => a.Id == request.AgentId);
        var workspace = string.IsNullOrEmpty(request.WorkspaceId) ? null : project.Workspaces.FirstOrDefault(w => w.Id == request.WorkspaceId);
        var prompt = string.IsNullOrWhiteSpace(request.Prompt) ? null : request.Prompt.Trim();
        if (agent is not null && request.InjectTaskPrompt && workspace is { HasTask: true })
        {
            var taskHeader = $"{workspace.TaskKey}: {workspace.TaskTitle}".Trim();
            prompt = prompt is null ? taskHeader : $"{taskHeader}\n\n{prompt}";
        }
        var title = agent is null ? "zsh" : prompt is null ? agent.Name : FirstLine(prompt, 40);
        var detail = agent is null
            ? "zsh"
            : string.Join(" · ", new[] { request.Model ?? agent.Models.FirstOrDefault(), request.Effort }.Where(part => !string.IsNullOrEmpty(part)));
        var isGui = agent is not null && agent.SupportsAcp && ConversationsSupported && request.LaunchAsGui == true;
        var session = Add(project, title, agent, detail, agent is not null && prompt is not null ? SessionActivity.Working : SessionActivity.Idle, prompt is null ? null : "正在读代码", workspace, gui: isGui);
        var folder = workspace is not null ? $"{project.Name} ({workspace.DisplayName})" : project.Name;
        if (!isGui)
        {
            _screens[session.Id] = agent is null
                ? () => new DemoTerminalConnection(DemoScreens.Prompt(folder), input => Shell(folder, input))
                : () => new DemoTerminalConnection(
                    prompt is null ? "> " : DemoScreens.Working(folder, prompt, "正在读代码"), Echo);
        }
        return Task.FromResult(session);
    }

    public Task<RemoteWorkspaceOptions> GetWorkspaceOptionsAsync(RemoteProject project, CancellationToken cancellationToken = default)
    {
        if (!project.IsGitRepository) return Task.FromResult(RemoteWorkspaceOptions.Empty);
        var occupied = project.Workspaces.ToDictionary(w => w.Branch, w => w.DisplayName, StringComparer.Ordinal);
        var def = project.DefaultBranch ?? "main";
        occupied.TryAdd(def, project.Name);
        var branches = new List<RemoteBranchOption>
        {
            new(def, IsRemote: false, IsCurrent: true, OccupiedBy: occupied.GetValueOrDefault(def)),
            new("feat/mobile-workspaces", IsRemote: false, IsCurrent: false, OccupiedBy: occupied.GetValueOrDefault("feat/mobile-workspaces")),
            new("origin/release/v1.2", IsRemote: true, IsCurrent: false, OccupiedBy: occupied.GetValueOrDefault("release/v1.2")),
        };
        var issues = new List<RemoteTaskOption>
        {
            new("issue", "#142", "Support git worktree branch workspaces", "https://github.com/AIDotNet/Octopus/issues/142", "Create isolated worktrees under ~/.octopus/workspaces.", "feat/142-support-git-worktree-branch-workspaces", null),
            new("issue", "#156", "Fix terminal resize race on mobile reconnect", "https://github.com/AIDotNet/Octopus/issues/156", "Ensure ClaimSize applies cleanly after reconnect.", "fix/156-fix-terminal-resize-race", null),
        };
        var prs = new List<RemoteTaskOption>
        {
            new("pr", "PR #138", "feat: mobile remote workspace sync", "https://github.com/AIDotNet/Octopus/pull/138", "Sync host workspaces over remote protocol.", "feat/mobile-workspace-sync", "feat/mobile-workspace-sync"),
        };
        return Task.FromResult(new RemoteWorkspaceOptions(true, def, branches, true, issues, prs));
    }

    public Task<RemoteBranchWorkspace> CreateWorkspaceAsync(RemoteProject project, CreateBranchWorkspaceRequest request, CancellationToken cancellationToken = default)
    {
        var raw = request.BranchName.Trim();
        var localBranch = !request.CreateBranch && request.IsRemoteBranch && raw.IndexOf('/') is var slash and >= 0
            ? raw[(slash + 1)..]
            : raw;
        var path = $"~/.octopus/workspaces/{WorkspacePaths.SanitizeSegment(project.Name)}/{WorkspacePaths.SanitizeSegment(localBranch)}";
        var workspace = new RemoteBranchWorkspace(
            "w" + _nextId++,
            localBranch,
            localBranch,
            path,
            request.TaskKind,
            request.TaskKey,
            request.TaskTitle,
            request.TaskUrl);
        project.Workspaces.Add(workspace);
        return Task.FromResult(workspace);
    }

    public Task<RemoteWorkspaceStatus?> GetWorkspaceStatusAsync(RemoteProject project, RemoteBranchWorkspace workspace, CancellationToken cancellationToken = default)
    {
        var exists = project.Workspaces.Any(w => string.Equals(w.Id, workspace.Id, StringComparison.Ordinal));
        var running = project.Sessions.Count(s => string.Equals(s.WorkspaceId, workspace.Id, StringComparison.Ordinal));
        return Task.FromResult<RemoteWorkspaceStatus?>(new RemoteWorkspaceStatus(
            Exists: exists,
            Branch: workspace.Branch,
            ChangedFiles: 0,
            Ahead: 0,
            RunningItems: running,
            IsSupported: true));
    }

    public Task RemoveWorkspaceAsync(RemoteProject project, RemoteBranchWorkspace workspace, bool force = false, bool deleteBranch = false, CancellationToken cancellationToken = default)
    {
        var running = project.Sessions.Count(s => string.Equals(s.WorkspaceId, workspace.Id, StringComparison.Ordinal));
        if (!force && running > 0)
        {
            var status = new RemoteWorkspaceStatus(Exists: true, Branch: workspace.Branch, RunningItems: running, IsSupported: true);
            throw new WorkspaceRemovalBlockedException(Remote.RemoteWorkspace.DescribeBlockedRemoval(workspace, status), status);
        }
        for (var i = project.Workspaces.Count - 1; i >= 0; i--)
        {
            if (string.Equals(project.Workspaces[i].Id, workspace.Id, StringComparison.Ordinal))
            {
                project.Workspaces.RemoveAt(i);
            }
        }
        return Task.CompletedTask;
    }

    public Task RenameSessionAsync(RemoteSession session, string? title, CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(title)) session.Title = title.Trim();
        return Task.CompletedTask;
    }

    public Task CloseSessionAsync(RemoteSession session, CancellationToken cancellationToken = default)
    {
        session.Project.Sessions.Remove(session);
        _factories.Remove(session.Id);
        return Task.CompletedTask;
    }

    public Task RestartSessionAsync(RemoteSession session, CancellationToken cancellationToken = default)
    {
        Restarted.Add(session.Id);
        return Task.CompletedTask;
    }

    /// <summary>The sessions asked to restart, in order, for tests.</summary>
    internal List<string> Restarted { get; } = [];

    // The made-up computers' folders: the same small tree on each, under a home of /Users/demo.
    private const string DemoHome = "/Users/demo";
    private readonly Dictionary<string, List<string>> _folders = new(StringComparer.Ordinal)
    {
        ["/"] = ["Users", "opt", "tmp"],
        ["/Users"] = ["demo"],
        ["/Users/demo"] = ["code", "Documents", "Downloads"],
        ["/Users/demo/code"] = ["Octopus", "OctopusServer", "TKCode.Arc", "playground", "website"],
    };

    public Task<RemoteFolderListing> BrowseFolderAsync(RemoteHost host, string? path, CancellationToken cancellationToken = default)
    {
        var current = string.IsNullOrEmpty(path) ? DemoHome : path.TrimEnd('/') is { Length: > 0 } trimmed ? trimmed : "/";
        var parent = current == "/" ? null : current[..current.LastIndexOf('/')] is { Length: > 0 } up ? up : "/";
        var projects = host.Projects.Select(project => project.Path.Replace("~", DemoHome, StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal);
        var folders = _folders.GetValueOrDefault(current, []).Select(name =>
        {
            var full = current == "/" ? "/" + name : current + "/" + name;
            return new RemoteFolderEntry(name, full, "folder", projects.Contains(full));
        }).ToList();
        RemoteFolderEntry[] roots = [new("demo", DemoHome, "home", false), new("/", "/", "drive", false)];
        return Task.FromResult(new RemoteFolderListing(current, parent, "/", DemoHome, roots, folders));
    }

    public Task<string> CreateFolderAsync(RemoteHost host, string parentPath, string name, CancellationToken cancellationToken = default)
    {
        var trimmed = name.Trim();
        if (trimmed.Length == 0 || trimmed.Contains('/')) throw new IOException("文件夹名不能为空，也不能含有 /。");
        if (!_folders.TryGetValue(parentPath, out var children)) _folders[parentPath] = children = [];
        if (children.Contains(trimmed, StringComparer.Ordinal)) throw new IOException($"“{trimmed}”已经存在。");
        children.Add(trimmed);
        return Task.FromResult(parentPath == "/" ? "/" + trimmed : parentPath + "/" + trimmed);
    }

    public Task<RemoteProject> CreateProjectAsync(RemoteHost host, string path, CancellationToken cancellationToken = default)
    {
        var shown = path.StartsWith(DemoHome, StringComparison.Ordinal) ? "~" + path[DemoHome.Length..] : path;
        if (host.Projects.FirstOrDefault(project => project.Path == shown) is { } known) return Task.FromResult(known);
        var name = path.TrimEnd('/').Split('/').LastOrDefault(part => part.Length > 0) ?? path;
        return Task.FromResult(Add(host, name, shown));
    }

    public ITerminalConnectionFactory OpenTerminal(RemoteSession session)
    {
        if (!_factories.TryGetValue(session.Id, out var factory))
        {
            var create = _screens.GetValueOrDefault(session.Id) ?? (() => new DemoTerminalConnection("> ", Echo));
            _factories[session.Id] = factory = new DemoTerminalFactory(() =>
            {
                var connection = create();
                connection.Resized += () => Dispatcher.UIThread.Post(() =>
                {
                    // Opening or resizing the composer can change the grid after the phone takes ownership.
                    if (session.SizeOwner is null && ReferenceEquals(ConnectionOf(session), connection))
                    {
                        (session.Columns, session.Rows) = connection.Size;
                    }
                });
                return connection;
            });
        }
        return factory;
    }

    /// <summary>The connection the terminal page of a session last opened, for tests.</summary>
    internal DemoTerminalConnection? ConnectionOf(RemoteSession session) => _factories.GetValueOrDefault(session.Id)?.Last;

    public Task ClaimSizeAsync(RemoteSession session, int columns, int rows)
    {
        session.SizeOwner = null;
        session.Columns = columns;
        session.Rows = rows;
        return Task.CompletedTask;
    }

    public Task ReleaseSizeAsync(RemoteSession session)
    {
        session.SizeOwner = session.Project.Host.Name;
        session.Columns = 132;
        session.Rows = 40;
        return Task.CompletedTask;
    }

    public PairingAttempt BeginPairing(RemoteHost host)
    {
        var cancel = new CancellationTokenSource();
        return new PairingAttempt(Task.FromResult("482913"), AllowAsync(host, cancel.Token), cancel.Cancel);
    }

    // A made-up computer at whatever address was typed: a number first, as a real one shows, unless it is a pairing link.
    public PairingAttempt AddHost(string target)
    {
        var cancel = new CancellationTokenSource();
        var code = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var isLink = target.Trim().StartsWith(PairingLink.Scheme + "://pair?", StringComparison.OrdinalIgnoreCase);
        var address = isLink ? null : RemoteHostConnections.ParseAddress(target);
        if (!isLink && address is null)
        {
            code.SetCanceled();
            return new PairingAttempt(code.Task, Task.FromResult(PairingOutcome.NotAnAddress), cancel.Cancel);
        }
        if (!isLink) code.SetResult("482913");
        var host = new RemoteHost("added" + _nextId++, address?.Host ?? "Studio", HostLink.Lan, isPaired: false);
        return new PairingAttempt(code.Task, AddAsync(host, code, cancel.Token), cancel.Cancel);
    }

    public Task RefreshAsync() => Task.CompletedTask;

    // The made-up terminals are this app's own: nothing to mirror.
    public bool MirrorsTerminals => false;

    private async Task<PairingOutcome> AllowAsync(RemoteHost host, CancellationToken cancellationToken)
    {
        try { await Task.Delay(PairingDelay, cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { return PairingOutcome.Cancelled; }
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            host.IsPaired = true;
            if (host.Agents.Count == 0) host.Agents = [Claude];
            if (host.Projects.Count == 0) Add(host, "infra", "~/infra");
        });
        return PairingOutcome.Paired;
    }

    private async Task<PairingOutcome> AddAsync(RemoteHost host, TaskCompletionSource<string> code, CancellationToken cancellationToken)
    {
        var outcome = await AllowAsync(host, cancellationToken).ConfigureAwait(false);
        if (outcome == PairingOutcome.Paired) await Dispatcher.UIThread.InvokeAsync(() => Hosts.Add(host));
        // A link never shows a number.
        code.TrySetCanceled();
        return outcome;
    }

    public bool SupportsProjectGroups(RemoteHost host) => host.IsPaired;

    public Task<RemoteProjectGroup> CreateProjectGroupAsync(RemoteHost host, string name, string? color = null, bool mergeWorkspaces = false, IReadOnlyList<string>? projectIds = null, CancellationToken cancellationToken = default)
    {
        var trimmed = name.Trim();
        if (trimmed.Length == 0) throw new IOException("分组名称不能为空。");
        var group = new RemoteProjectGroup(host, "g" + _nextId++, trimmed)
        {
            Color = string.IsNullOrWhiteSpace(color) ? "#5B5BD6" : color.Trim(),
            MergeWorkspaces = mergeWorkspaces,
        };
        host.ProjectGroups.Add(group);
        if (projectIds is not null)
        {
            var ids = projectIds.ToHashSet(StringComparer.Ordinal);
            foreach (var project in host.Projects)
            {
                if (ids.Contains(project.Id)) project.GroupId = group.Id;
            }
        }
        return Task.FromResult(group);
    }

    public Task<RemoteProjectGroup> UpdateProjectGroupAsync(RemoteProjectGroup group, string? name = null, string? color = null, bool clearColor = false, bool? mergeWorkspaces = null, CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(name)) group.Name = name.Trim();
        if (clearColor) group.Color = null;
        else if (color is not null) group.Color = string.IsNullOrWhiteSpace(color) ? null : color.Trim();
        if (mergeWorkspaces is { } merge) group.MergeWorkspaces = merge;
        return Task.FromResult(group);
    }

    public Task DeleteProjectGroupAsync(RemoteProjectGroup group, CancellationToken cancellationToken = default)
    {
        foreach (var project in group.Host.Projects)
        {
            if (string.Equals(project.GroupId, group.Id, StringComparison.Ordinal)) project.GroupId = null;
        }
        group.Host.ProjectGroups.Remove(group);
        return Task.CompletedTask;
    }

    public Task SetProjectGroupAsync(RemoteProject project, string? groupId, CancellationToken cancellationToken = default)
    {
        project.GroupId = string.IsNullOrWhiteSpace(groupId) ? null : groupId;
        return Task.CompletedTask;
    }

    private static RemoteProject Add(RemoteHost host, string name, string path, string? color = null, string? groupId = null)
    {
        var project = new RemoteProject(host, host.Id + "/" + name, name, path)
        {
            Color = color,
            GroupId = groupId,
            IsGitRepository = true,
            DefaultBranch = "main",
        };
        host.Projects.Add(project);
        return project;
    }

    private RemoteSession Add(
        RemoteProject project,
        string title,
        AgentOption? agent,
        string detail,
        SessionActivity activity,
        string? preview,
        RemoteBranchWorkspace? workspace = null,
        bool gui = false,
        DateTimeOffset? createdAt = null,
        DateTimeOffset? lastActivityAt = null,
        DateTimeOffset? lastCompletedAt = null,
        SessionOutcome? lastOutcome = null,
        bool isPinned = false)
    {
        var parts = agent is null ? [] : detail.Split(" · ");
        var now = DateTimeOffset.UtcNow;
        var session = new RemoteSession(project, "s" + _nextId++, agent is null ? SessionKind.Terminal : SessionKind.Agent, title)
        {
            AgentId = agent?.Id,
            Model = parts.ElementAtOrDefault(0),
            Effort = parts.ElementAtOrDefault(1),
            IsGui = gui,
            WorkspaceId = workspace?.Id,
            WorkspaceBranch = workspace?.DisplayName,
            WorkspaceTaskKey = workspace?.TaskKey,
            Detail = detail,
            Activity = activity,
            Preview = preview,
            Columns = 132,
            Rows = 40,
            SizeOwner = project.Host.Name,
            CreatedAt = createdAt ?? now,
            LastActivityAt = lastActivityAt,
            LastCompletedAt = lastCompletedAt,
            LastOutcome = lastOutcome,
            IsPinned = isPinned,
            HostOrderIndex = project.Sessions.Count,
        };
        project.Sessions.Add(session);
        return session;
    }

    // The made-up agent's permission question: 1 and 2 let it run, 3 and Esc stop it.
    private static string? AnswerPermission(RemoteSession session, string input)
    {
        if (session.Activity != SessionActivity.Waiting) return Echo(input);
        switch (input)
        {
            case "1" or "2" or "\r":
                Dispatcher.UIThread.Post(() =>
                {
                    session.Activity = SessionActivity.Working;
                    session.Preview = "运行 dotnet test";
                });
                return "\r\n\r\n\u001b[35m●\u001b[0m 正在运行 dotnet test Octopus.Remote.Tests…\r\n";
            case "3" or "\u001b":
                Dispatcher.UIThread.Post(() =>
                {
                    session.Activity = SessionActivity.Idle;
                    session.Preview = null;
                });
                return "\r\n\r\n\u001b[90m没有运行。告诉我接下来怎么做。\u001b[0m\r\n\r\n> ";
            default:
                return null;
        }
    }

    // What a line editor would show: typed text as it is, Enter as a new line, Backspace erasing one cell.
    private static string? Echo(string input) => input switch
    {
        "\r" => "\r\n> ",
        "\u007f" => "\b \b",
        _ when input.Length > 0 && input[0] == '\u001b' => null,
        _ => input.Replace("\r", "\r\n> "),
    };

    private static string? Shell(string folder, string input) => input switch
    {
        "\r" => "\r\n" + DemoScreens.Prompt(folder),
        "\u0003" => "^C\r\n" + DemoScreens.Prompt(folder),
        "\u007f" => "\b \b",
        _ when input.Length > 0 && input[0] == '\u001b' => null,
        _ => input.Replace("\r", "\r\n" + DemoScreens.Prompt(folder)),
    };

    private static string FirstLine(string text, int max)
    {
        var line = text.Split('\n', 2)[0].Trim();
        return line.Length <= max ? line : line[..max];
    }

    // ---- Demo CoWork Wallet ----

    private decimal _demoCashBalance = 32.80m;
    private readonly decimal _demoGiftBalance = 10.00m;
    private string _demoSelectedTeamId = "team-personal";
    private readonly Dictionary<string, decimal> _demoOrders = new(StringComparer.Ordinal);

    public event Action? WalletChanged;

    public CoWorkIntegrationStatus? CachedCoWorkStatus => BuildDemoWalletStatus();

    public Task<CoWorkIntegrationStatus?> GetCoWorkStatusAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<CoWorkIntegrationStatus?>(BuildDemoWalletStatus());

    public Task<CoWorkTeamsInfo?> GetCoWorkTeamsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<CoWorkTeamsInfo?>(new CoWorkTeamsInfo(
            [
                new CoWorkTeamInfo("team-personal", "Personal", "Personal", "Owner", 1, _demoSelectedTeamId == "team-personal"),
                new CoWorkTeamInfo("team-studio", "Octopus Studio", "Team", "Admin", 6, _demoSelectedTeamId == "team-studio"),
            ],
            _demoSelectedTeamId));

    public Task<(bool Succeeded, string? SelectedTeamId, string? SelectedTeamName, string? Error)> SelectCoWorkTeamAsync(
        string teamId,
        CancellationToken cancellationToken = default)
    {
        _demoSelectedTeamId = teamId;
        var name = teamId == "team-studio" ? "Octopus Studio" : "Personal";
        WalletChanged?.Invoke();
        return Task.FromResult<(bool, string?, string?, string?)>((true, teamId, name, null));
    }

    public Task<CoWorkRechargeOptionsResult> GetCoWorkRechargeOptionsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new CoWorkRechargeOptionsResult(
            true,
            new CoWorkRechargeOptionsInfo(
                "USD",
                [5m, 10m, 20m, 50m, 100m, 200m, 500m],
                RechargeEnabled: true,
                CanRecharge: true,
                BlockedReason: null,
                PayCurrencies: [new CoWorkPayCurrencyInfo("HKD", 7.80m), new CoWorkPayCurrencyInfo("CNY", 7.25m)]),
            null));

    public Task<CoWorkRechargeCheckoutResult> CreateCoWorkRechargeCheckoutAsync(
        decimal amount,
        string? currency = null,
        CancellationToken cancellationToken = default)
    {
        var orderNo = $"RC-DEMO-{Interlocked.Increment(ref _nextId)}";
        _demoOrders[orderNo] = amount;
        return Task.FromResult(new CoWorkRechargeCheckoutResult(
            true,
            new CoWorkRechargeCheckoutInfo(
                orderNo,
                $"https://checkout.stripe.com/c/pay/{orderNo}",
                amount,
                "USD",
                string.IsNullOrWhiteSpace(currency) ? "USD" : currency,
                null,
                DateTimeOffset.UtcNow.AddMinutes(30)),
            null));
    }

    public Task<CoWorkRechargeOrderResult> GetCoWorkRechargeOrderAsync(string orderNo, CancellationToken cancellationToken = default)
    {
        if (!_demoOrders.TryGetValue(orderNo, out var amount))
        {
            return Task.FromResult(new CoWorkRechargeOrderResult(false, null, "not_found"));
        }

        _demoCashBalance += amount;
        _demoOrders.Remove(orderNo);
        WalletChanged?.Invoke();
        return Task.FromResult(new CoWorkRechargeOrderResult(
            true,
            new CoWorkRechargeOrderInfo(
                orderNo,
                "Completed",
                amount,
                amount,
                0m,
                "USD",
                "USD",
                null,
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow.AddMinutes(30)),
            null));
    }

    private CoWorkIntegrationStatus BuildDemoWalletStatus() => new(
        Enabled: true,
        Bound: true,
        Status: "active",
        CoWorkUserId: "cw-demo-user",
        CoWorkEmail: "demo@octoterm.si",
        CoWorkDisplayName: "Demo",
        SelectedTeamId: _demoSelectedTeamId,
        SelectedTeamName: _demoSelectedTeamId == "team-studio" ? "Octopus Studio" : "Personal",
        TeamRole: _demoSelectedTeamId == "team-studio" ? "Admin" : "Owner",
        Wallet: new CoWorkWalletInfo("USD", _demoCashBalance + _demoGiftBalance, _demoCashBalance, _demoGiftBalance, 0m, 18.40m),
        GatewayBaseUrl: "https://nextco.work",
        BindUrl: "https://octoterm.si/account?view=settings",
        BoundAt: DateTimeOffset.UtcNow.AddDays(-12),
        Error: null);
}

/// <summary>
/// An account that is signed in from the start; signing in again takes a moment and always works. It has an official
/// service unless told otherwise, and can be used without an account like the real one.
/// </summary>
public sealed class DemoAccount : IAccountSession
{
    /// <summary>How long the made-up browser confirmation takes.</summary>
    public TimeSpan SignInDelay { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>Sign-in methods advertised by the demo server.</summary>
    public RelayAuthProviders AuthProviders { get; set; } = new(Email: true, GitHub: true, Google: true, Apple: true);

    public bool IsSignedIn { get; private set; } = true;
    public bool IsLocalOnly => false;
    public string? Name => IsSignedIn ? "Demo" : null;
    public string? OfficialServer { get; init; } = "https://octoterm.si";
    public string Server { get; private set; } = "";
    public bool SignInEnded => false;
    public event EventHandler? Changed;

    public Task<RelayAuthProviders> GetAuthProvidersAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(AuthProviders);

    public Task<RelayEmailStartResult> StartEmailSignInAsync(string email, CancellationToken cancellationToken = default) =>
        Task.FromResult(new RelayEmailStartResult(ExpiresIn: 600, ResendIn: 60));

    public Task VerifyEmailSignInAsync(string email, string code, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(code) || code.Trim().Length != 6)
        {
            throw new RelayException(RelayFailure.Rejected, "invalid_code") { Code = "invalid_code", AttemptsLeft = 4 };
        }
        IsSignedIn = true;
        Changed?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }

    public Task<RelayOAuthLogin> BeginOAuthSignInAsync(string provider, CancellationToken cancellationToken = default)
    {
        var baseUrl = RelayAccountClient.ParseUrl(OfficialServer) ?? new Uri("https://octoterm.si");
        return Task.FromResult(new RelayOAuthLogin(
            "demo-oauth-code",
            new Uri(baseUrl, $"/api/auth/oauth/{provider}/start"),
            DateTimeOffset.UtcNow.AddMinutes(10),
            TimeSpan.FromSeconds(1)));
    }

    public async Task<SignInOutcome> CompleteOAuthSignInAsync(RelayOAuthLogin login, Task? callbackSignal = null, CancellationToken cancellationToken = default)
    {
        try
        {
            if (callbackSignal is not null)
            {
                await Task.WhenAny(Task.Delay(SignInDelay, cancellationToken), callbackSignal).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }
            else
            {
                await Task.Delay(SignInDelay, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            return SignInOutcome.Cancelled;
        }
        IsSignedIn = true;
        Changed?.Invoke(this, EventArgs.Empty);
        return SignInOutcome.SignedIn;
    }

    public Task SignInWithAppleAsync(string identityToken, string? authorizationCode, string? fullName, CancellationToken cancellationToken = default)
    {
        IsSignedIn = true;
        Changed?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }

    public Task<SignInChallenge> BeginSignInAsync(string server, CancellationToken cancellationToken = default)
    {
        if (RelayAccountClient.ParseUrl(server) is not { } url) throw new IOException("That is not an address.");
        // Anything but the official service is one of the person's own, remembered for next time.
        if (url != RelayAccountClient.ParseUrl(OfficialServer)) Server = server.Trim();
        var cancel = new CancellationTokenSource();
        return Task.FromResult(new SignInChallenge("WDJB-MJHT", new Uri(url, "device?code=WDJB-MJHT"), ConfirmAsync(cancel.Token), cancel.Cancel));
    }

    public Task SignInWithKeyAsync(string server, string accessKey, CancellationToken cancellationToken = default)
    {
        if (RelayAccountClient.ParseUrl(server) is not { } url) throw new IOException("That is not an address.");
        if (string.IsNullOrWhiteSpace(accessKey)) throw new IOException("Access key is required.");
        if (url != RelayAccountClient.ParseUrl(OfficialServer)) Server = server.Trim();
        IsSignedIn = true;
        Changed?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }

    public Task DeleteAccountAsync(CancellationToken cancellationToken = default)
    {
        SignOut();
        return Task.CompletedTask;
    }

    public void SignOut()
    {
        if (!IsSignedIn) return;
        IsSignedIn = false;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void UseLocalOnly() { }

    public void LeaveLocalOnly() { }

    private async Task<SignInOutcome> ConfirmAsync(CancellationToken cancellationToken)
    {
        try { await Task.Delay(SignInDelay, cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { return SignInOutcome.Cancelled; }
        IsSignedIn = true;
        Changed?.Invoke(this, EventArgs.Empty);
        return SignInOutcome.SignedIn;
    }
}
