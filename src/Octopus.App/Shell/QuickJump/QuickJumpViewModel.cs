using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Agents;
using Octopus.Agents.Sessions;
using Octopus.App.Activity;
using Octopus.App.Bots;
using Octopus.App.Bots.Groups;
using Octopus.App.Common;
using Octopus.App.Plugins.Marketplace;
using Octopus.App.Remote;
using Octopus.App.Services;
using Octopus.App.Shell.Keymap;
using Octopus.App.Sidebar;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Core.Common;
using Octopus.Core.Projects;
using Octopus.FileSystem;
using Octopus.Ssh;
using TKCode.Arc.Icons.Lucide;

namespace Octopus.App.Shell.QuickJump;

/// <summary>
/// Desktop global Quick Jump (<c>⌘P</c> / <c>Ctrl+P</c>) and Command Palette (<c>⌘⇧P</c> / <c>Ctrl+Shift+P</c>).
/// Searches current project files, open/recent sessions (prioritizing waiting/working), projects, project groups,
/// bots, hosts, and executable app commands.
/// </summary>
public sealed partial class QuickJumpViewModel : ObservableObject, IDisposable
{
    public const int MaxTotalResults = 32;
    private const int MaxFileResults = 12;

    private readonly IProjectService _projects;
    private readonly IAppKeymap _keymap;
    private readonly IItemOpener _opener;
    private readonly IWorkspaceCommands _workspaceCommands;
    private readonly Onboarding.IOnboardingLauncher? _onboarding;
    private readonly ISettingsNavigator _settingsNavigator;
    private readonly IItemActivityService? _activity;
    private readonly IWorkspaceFileIndex? _fileIndex;
    private readonly DeviceSwitcherViewModel? _devices;
    private readonly IBotService? _bots;
    private readonly IBotGroupService? _botGroups;
    private readonly PluginMarketplaceViewModel? _marketplace;
    private readonly IAgentSessionService? _agentSessions;
    private readonly IAgentCatalog? _agentCatalog;
    private readonly IAgentScanner? _agentScanner;
    private readonly RemoteClientRuntime? _remoteRuntime;
    private readonly ISshHostCatalog? _sshCatalog;
    private readonly Windows.IDetachedWindowService? _detachedWindows;

    private Action<AppCommand>? _executeAppCommand;
    private Func<bool>? _isBotMode;
    private Action? _createBotChat;
    private CancellationTokenSource? _sessionLoadCts;
    private string? _recentSessionsProjectPath;
    private List<CachedRecentSession> _recentSessions = [];
    private int _openGeneration;

    private sealed record CachedRecentSession(
        string AgentId,
        string AgentName,
        AgentSessionInfo Info,
        string ProjectPath);

    private sealed record RankedHit(int Score, QuickJumpHitViewModel Hit);

    private sealed record CommandEntry(
        string Title,
        string Subtitle,
        string Keywords,
        string Shortcut,
        LucideIconKind Icon,
        Action Execute);

    public QuickJumpViewModel(
        IProjectService projects,
        IAppKeymap keymap,
        IItemOpener opener,
        IWorkspaceCommands workspaceCommands,
        ISettingsNavigator settingsNavigator,
        IItemActivityService? activity = null,
        IWorkspaceFileIndex? fileIndex = null,
        DeviceSwitcherViewModel? devices = null,
        IBotService? bots = null,
        IBotGroupService? botGroups = null,
        PluginMarketplaceViewModel? marketplace = null,
        IAgentSessionService? agentSessions = null,
        IAgentCatalog? agentCatalog = null,
        IAgentScanner? agentScanner = null,
        RemoteClientRuntime? remoteRuntime = null,
        ISshHostCatalog? sshCatalog = null,
        Onboarding.IOnboardingLauncher? onboarding = null,
        Windows.IDetachedWindowService? detachedWindows = null)
    {
        _onboarding = onboarding;
        _detachedWindows = detachedWindows;
        _projects = projects;
        _keymap = keymap;
        _opener = opener;
        _workspaceCommands = workspaceCommands;
        _settingsNavigator = settingsNavigator;
        _activity = activity;
        _fileIndex = fileIndex ?? WorkspaceFileIndex.Shared;
        _devices = devices;
        _bots = bots;
        _botGroups = botGroups;
        _marketplace = marketplace;
        _agentSessions = agentSessions;
        _agentCatalog = agentCatalog;
        _agentScanner = agentScanner;
        _remoteRuntime = remoteRuntime;
        _sshCatalog = sshCatalog;
    }

    public void ConfigureShell(Action<AppCommand> executeAppCommand, Func<bool> isBotMode, Action createBotChat)
    {
        _executeAppCommand = executeAppCommand;
        _isBotMode = isBotMode;
        _createBotChat = createBotChat;
    }

    [ObservableProperty]
    public partial bool IsOpen { get; set; }

    [ObservableProperty]
    public partial string Query { get; set; } = "";

    [ObservableProperty]
    public partial int SelectedIndex { get; set; } = -1;

    private readonly BatchObservableCollection<QuickJumpHitViewModel> _results = [];

    public ObservableCollection<QuickJumpHitViewModel> Results => _results;

    public bool HasResults => Results.Count > 0;
    public bool IsEmpty => Results.Count == 0;
    public bool IsCommandMode => Query.TrimStart().StartsWith('>');
    public string EffectiveQuery => IsCommandMode ? Query.TrimStart()[1..].Trim() : Query.Trim();

    public string SearchPlaceholder => IsCommandMode
        ? QuickJumpText.Get("输入命令名称…", "Type a command…")
        : QuickJumpText.Get("搜索文件、会话、项目、Bot、主机，或输入 > 运行命令…", "Search files, sessions, projects, bots, hosts, or type > for commands…");

    public string ModeBadgeText => IsCommandMode
        ? QuickJumpText.Get("命令", "Commands")
        : QuickJumpText.Get("快速跳转", "Quick Jump");

    public string EmptyText => IsCommandMode
        ? QuickJumpText.Get("没有匹配的命令", "No matching commands")
        : QuickJumpText.Get("没有匹配的结果", "No matching results");

    public string FooterHintText => QuickJumpText.Get(
        "↑↓ 选择  ·  ↵ 执行  ·  > 命令模式  ·  Esc 关闭",
        "↑↓ Navigate  ·  ↵ Open  ·  > Commands  ·  Esc Close");

    public QuickJumpHitViewModel? SelectedItem =>
        SelectedIndex >= 0 && SelectedIndex < Results.Count ? Results[SelectedIndex] : null;

    partial void OnQueryChanged(string value)
    {
        OnPropertyChanged(nameof(IsCommandMode));
        OnPropertyChanged(nameof(EffectiveQuery));
        OnPropertyChanged(nameof(SearchPlaceholder));
        OnPropertyChanged(nameof(ModeBadgeText));
        OnPropertyChanged(nameof(EmptyText));
        Rebuild();
    }

    partial void OnSelectedIndexChanged(int value)
    {
        for (var i = 0; i < Results.Count; i++)
        {
            Results[i].IsSelected = i == value;
        }
        OnPropertyChanged(nameof(SelectedItem));
    }

    public void Open(bool commandMode = false)
    {
        var generation = ++_openGeneration;
        var nextQuery = commandMode ? ">" : "";
        var querySame = string.Equals(Query, nextQuery, StringComparison.Ordinal);
        Query = nextQuery;
        IsOpen = true;
        OnPropertyChanged(nameof(SearchPlaceholder));
        OnPropertyChanged(nameof(ModeBadgeText));
        OnPropertyChanged(nameof(EmptyText));
        OnPropertyChanged(nameof(FooterHintText));
        if (querySame)
        {
            Rebuild();
        }
        if (!commandMode)
        {
            WarmCurrentProjectContext(generation);
        }
    }

    [RelayCommand]
    public void Close()
    {
        CancelSessionLoad();
        if (!IsOpen) return;
        IsOpen = false;
    }

    [RelayCommand]
    private void ToggleMode()
    {
        if (IsCommandMode)
        {
            var trimmed = Query.TrimStart();
            Query = trimmed.Length > 1 ? trimmed[1..].TrimStart() : "";
        }
        else
        {
            Query = ">" + Query.TrimStart();
        }
    }

    [RelayCommand]
    private void ClearQuery() => Query = IsCommandMode ? ">" : "";

    public void MoveSelection(int delta)
    {
        if (Results.Count == 0)
        {
            SelectedIndex = -1;
            return;
        }
        if (SelectedIndex < 0 || SelectedIndex >= Results.Count)
        {
            SelectedIndex = delta >= 0 ? 0 : Results.Count - 1;
            return;
        }
        SelectedIndex = (SelectedIndex + delta % Results.Count + Results.Count) % Results.Count;
    }

    public bool ExecuteSelected()
    {
        if (SelectedItem is not { } item)
        {
            return false;
        }
        item.ExecuteCommand.Execute(null);
        return true;
    }

    public void Rebuild()
    {
        var hits = IsCommandMode
            ? BuildCommandHits(EffectiveQuery)
            : BuildEntityAndFileHits(EffectiveQuery);

        _results.ReplaceAll(hits);
        SelectedIndex = _results.Count > 0 ? 0 : -1;
        if (SelectedIndex >= 0)
        {
            _results[0].IsSelected = true;
        }
        OnPropertyChanged(nameof(HasResults));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(SelectedItem));
    }

    private void WarmCurrentProjectContext(int generation)
    {
        var localPath = ResolveCurrentLocalProjectPath();
        if (localPath is null) return;
        if (_fileIndex is not null)
        {
            _ = _fileIndex.WarmAsync(localPath);
        }
        StartRecentSessionsLoad(localPath, generation);
    }

    private void StartRecentSessionsLoad(string projectPath, int generation)
    {
        if (_agentSessions is null || _agentCatalog is null) return;
        if (string.Equals(_recentSessionsProjectPath, projectPath, StringComparison.Ordinal) && _recentSessions.Count > 0)
        {
            return;
        }

        CancelSessionLoad();
        var cts = _sessionLoadCts = new CancellationTokenSource();
        var token = cts.Token;
        _ = Task.Run(async () =>
        {
            var collected = new List<CachedRecentSession>();
            var candidates = _agentScanner is not null
                ? _agentScanner.Current.Installations
                    .Select(i => _agentCatalog.Find(i.AgentId))
                    .OfType<AgentDefinition>()
                : _agentCatalog.Definitions;

            foreach (var agent in candidates)
            {
                if (token.IsCancellationRequested || !_agentSessions.CanRead(agent.Id)) continue;
                try
                {
                    var group = await _agentSessions.ListAsync(agent, projectPath, token).ConfigureAwait(false);
                    foreach (var account in group.Accounts)
                    {
                        foreach (var session in account.Sessions)
                        {
                            collected.Add(new CachedRecentSession(agent.Id, agent.Name, session, projectPath));
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch
                {
                    // Best-effort recent session lookup.
                }
            }

            if (token.IsCancellationRequested) return;
            var ordered = collected
                .OrderByDescending(s => s.Info.UpdatedAt)
                .Take(20)
                .ToList();

            UiContext.PostToUi(() =>
            {
                if (token.IsCancellationRequested || generation != _openGeneration) return;
                _recentSessionsProjectPath = projectPath;
                _recentSessions = ordered;
                if (IsOpen && !IsCommandMode)
                {
                    Rebuild();
                }
            });
        }, token);
    }

    private void CancelSessionLoad()
    {
        if (_sessionLoadCts is not { } cts) return;
        _sessionLoadCts = null;
        cts.Cancel();
        cts.Dispose();
    }

    private List<QuickJumpHitViewModel> BuildEntityAndFileHits(string query)
    {
        List<RankedHit> ranked = [with(capacity: 48)];
        var hasQuery = query.Length > 0;
        var currentProjectId = _projects.Current?.Id;

        // 1. Live / open sessions across projects (Waiting / Error / Working / Done prioritized)
        HashSet<string> liveSessionIds = [with(StringComparer.Ordinal)];
        foreach (var project in _projects.Projects)
        {
            foreach (var item in project.Items)
            {
                if (item.Kind is not (ProjectItemKind.Agent or ProjectItemKind.Terminal or ProjectItemKind.Plugin or ProjectItemKind.WebPreview))
                {
                    continue;
                }
                if (!string.IsNullOrWhiteSpace(item.Launch?.SessionId)) liveSessionIds.Add(item.Launch.SessionId);
                if (!string.IsNullOrWhiteSpace(item.AcpSessionId)) liveSessionIds.Add(item.AcpSessionId);

                var activity = _activity?.Of(item.Id) ?? ItemActivity.Idle;
                var title = item.DisplayTitle;
                var score = hasQuery
                    ? MatchScore(query, title, project.Name, item.AgentId)
                    : 100;
                if (hasQuery && score <= 0) continue;

                var activityPriorityBoost = activity switch
                {
                    ItemActivity.Waiting => 1200,
                    ItemActivity.Error => 1100,
                    ItemActivity.Working => 1000,
                    ItemActivity.Done => 850,
                    _ => project.Id == currentProjectId ? 520 : 420,
                };
                if (!item.TabClosed) activityPriorityBoost += 40;
                if (project.Id == currentProjectId) activityPriorityBoost += 30;

                var badge = ActivityBadge(activity, item.TabClosed, project.Id == currentProjectId && project.ActiveItemId == item.Id);
                var icon = item.Kind switch
                {
                    ProjectItemKind.Terminal => LucideIconKind.SquareTerminal,
                    ProjectItemKind.Plugin => LucideIconKind.Puzzle,
                    ProjectItemKind.WebPreview => LucideIconKind.Globe,
                    _ => LucideIconKind.Bot,
                };
                var itemId = item.Id;
                var subtitle = $"{project.Name} · {ItemKindLabel(item.Kind)}";
                ranked.Add(new RankedHit(
                    score + activityPriorityBoost,
                    new QuickJumpHitViewModel(
                        QuickJumpHitKind.Session,
                        QuickJumpText.Get("会话", "Session"),
                        title,
                        subtitle,
                        badge,
                        icon,
                        project.Color,
                        () => ActivateProjectItem(itemId),
                        isAttention: activity is ItemActivity.Waiting or ItemActivity.Error,
                        isWorking: activity == ItemActivity.Working)));
            }
        }

        // 1b. Open bot chats
        if (_bots is not null)
        {
            foreach (var bot in _bots.Bots)
            {
                foreach (var chat in bot.Chats)
                {
                    if (!chat.IsOpen) continue;
                    var activity = _activity?.Of(chat.Id) ?? MapBotChatActivity(chat.Status);
                    if (!hasQuery && activity == ItemActivity.Idle) continue;
                    var score = hasQuery ? MatchScore(query, chat.DisplayTitle, bot.Name, bot.Slug) : 100;
                    if (hasQuery && score <= 0) continue;

                    var boost = activity switch
                    {
                        ItemActivity.Waiting => 1180,
                        ItemActivity.Error => 1080,
                        ItemActivity.Working => 980,
                        ItemActivity.Done => 830,
                        _ => 410,
                    };
                    var botId = bot.Id;
                    var chatId = chat.Id;
                    ranked.Add(new RankedHit(
                        score + boost,
                        new QuickJumpHitViewModel(
                            QuickJumpHitKind.Session,
                            QuickJumpText.Get("Bot 会话", "Bot Chat"),
                            chat.DisplayTitle,
                            bot.Name,
                            ActivityBadge(activity, isClosed: false, isActive: _bots.IsBotMode && _bots.CurrentChat?.Id == chat.Id),
                            LucideIconKind.MessageSquare,
                            bot.Color,
                            () => OpenBotChat(botId, chatId),
                            isAttention: activity is ItemActivity.Waiting or ItemActivity.Error,
                            isWorking: activity == ItemActivity.Working)));
                }
            }
        }

        // 1c. Recent saved agent sessions in the current project
        var localRoot = ResolveCurrentLocalProjectPath();
        if (localRoot is not null && string.Equals(_recentSessionsProjectPath, localRoot, StringComparison.Ordinal))
        {
            var recentAdded = 0;
            foreach (var recent in _recentSessions)
            {
                if (recentAdded >= 6) break;
                if (liveSessionIds.Contains(recent.Info.SessionId)) continue;
                var title = string.IsNullOrWhiteSpace(recent.Info.Title) ? recent.Info.SessionId : recent.Info.Title;
                var score = hasQuery ? MatchScore(query, title, recent.AgentName, recent.Info.SessionId) : 60;
                if (hasQuery && score <= 0) continue;
                recentAdded++;
                var captured = recent;
                ranked.Add(new RankedHit(
                    score + 340,
                    new QuickJumpHitViewModel(
                        QuickJumpHitKind.Session,
                        QuickJumpText.Get("最近会话", "Recent"),
                        title,
                        $"{captured.AgentName} · {QuickJumpText.Get("历史会话", "Saved session")}",
                        "",
                        LucideIconKind.History,
                        null,
                        () => ResumeSavedSession(captured))));
            }
        }

        // 2. Current project files
        if (localRoot is not null && _fileIndex is not null)
        {
            var maxFiles = hasQuery ? MaxFileResults : 6;
            var fileMatches = _fileIndex.Search(
                localRoot,
                query,
                maxResults: maxFiles,
                onRefreshed: () => UiContext.PostToUi(() =>
                {
                    if (IsOpen && !IsCommandMode)
                    {
                        Rebuild();
                    }
                }));
            var fileBaseBoost = hasQuery ? 500 : 120;
            for (var i = 0; i < fileMatches.Count; i++)
            {
                var match = fileMatches[i];
                var fileName = Path.GetFileName(match.RelativePath);
                var directory = Path.GetDirectoryName(match.RelativePath)?.Replace('\\', '/') ?? "";
                var fullPath = match.FullPath;
                var fileScore = hasQuery
                    ? fileBaseBoost + Math.Max(1, match.Score) + (maxFiles - i)
                    : fileBaseBoost + (maxFiles - i);
                ranked.Add(new RankedHit(
                    fileScore,
                    new QuickJumpHitViewModel(
                        QuickJumpHitKind.File,
                        QuickJumpText.Get("文件", "File"),
                        string.IsNullOrEmpty(fileName) ? match.RelativePath : fileName,
                        directory,
                        "",
                        LucideIconKind.FileCode2,
                        null,
                        () => OpenProjectFile(fullPath))));
            }
        }

        // 3. Projects
        foreach (var project in _projects.Projects)
        {
            var location = ProjectLocation.Describe(project,
                project.RemoteHost is { } remoteHost ? _remoteRuntime?.HostName(remoteHost) : null);
            var score = hasQuery
                ? MatchScore(query, project.Name, project.Path, project.SshHost, location)
                : (project.Id == currentProjectId ? 380 : (project.IsHidden ? 260 : 320));
            if (hasQuery && score <= 0) continue;

            var p = project;
            var badge = p.Id == currentProjectId
                ? QuickJumpText.Get("当前", "Current")
                : (p.IsHidden ? QuickJumpText.Get("已隐藏", "Hidden") : "");
            ranked.Add(new RankedHit(
                hasQuery ? score + 480 : score,
                new QuickJumpHitViewModel(
                    QuickJumpHitKind.Project,
                    QuickJumpText.Get("项目", "Project"),
                    p.Name,
                    location,
                    badge,
                    LucideIconKind.FolderGit2,
                    p.Color,
                    () => SelectProject(p.Id))));
        }

        // 4. Project Groups
        foreach (var group in _projects.Groups)
        {
            var score = hasQuery ? MatchScore(query, group.Name) : 280;
            if (hasQuery && score <= 0) continue;

            var count = _projects.Projects.Count(p => p.GroupId == group.Id);
            var g = group;
            ranked.Add(new RankedHit(
                hasQuery ? score + 440 : score,
                new QuickJumpHitViewModel(
                    QuickJumpHitKind.Group,
                    QuickJumpText.Get("项目组", "Group"),
                    g.Name,
                    QuickJumpText.Get($"{count} 个项目", $"{count} project(s)"),
                    "",
                    LucideIconKind.Folder,
                    g.Color,
                    () => SelectProjectGroup(g.Id))));
        }

        // 5. Bots & Bot Groups
        if (_bots is not null)
        {
            foreach (var bot in _bots.Bots)
            {
                var score = hasQuery ? MatchScore(query, bot.Name, bot.Slug, bot.Soul, bot.AgentId) : 250;
                if (hasQuery && score <= 0) continue;
                var b = bot;
                var badge = b.IsPaused ? QuickJumpText.Get("已暂停", "Paused") : "";
                ranked.Add(new RankedHit(
                    hasQuery ? score + 430 : score,
                    new QuickJumpHitViewModel(
                        QuickJumpHitKind.Bot,
                        "Bot",
                        b.Name,
                        $"@{b.Slug}",
                        badge,
                        LucideIconKind.Bot,
                        b.Color,
                        () => SelectBot(b.Id))));
            }
        }
        if (_botGroups is not null)
        {
            foreach (var bg in _botGroups.Groups)
            {
                var score = hasQuery ? MatchScore(query, bg.Name) : 240;
                if (hasQuery && score <= 0) continue;
                var groupId = bg.Id;
                ranked.Add(new RankedHit(
                    hasQuery ? score + 420 : score,
                    new QuickJumpHitViewModel(
                        QuickJumpHitKind.Bot,
                        QuickJumpText.Get("Bot 群组", "Bot Group"),
                        bg.Name,
                        QuickJumpText.Get($"{bg.Members.Count} 位成员", $"{bg.Members.Count} member(s)"),
                        "",
                        LucideIconKind.Users,
                        null,
                        () => SelectBotGroup(groupId))));
            }
        }

        // 6. Hosts / Devices
        AddHostHits(ranked, query, hasQuery);

        return ranked
            .OrderByDescending(r => r.Score)
            .ThenBy(r => r.Hit.Kind)
            .ThenBy(r => r.Hit.Title, StringComparer.CurrentCultureIgnoreCase)
            .Take(MaxTotalResults)
            .Select(r => r.Hit)
            .ToList();
    }

    private void AddHostHits(List<RankedHit> ranked, string query, bool hasQuery)
    {
        if (_devices is not null)
        {
            foreach (var device in _devices.AllDevices)
            {
                var score = hasQuery ? MatchScore(query, device.Name, device.Subtitle, device.StatusText, device.TargetId) : (device.IsCurrent ? 220 : 200);
                if (hasQuery && score <= 0) continue;
                var d = device;
                ranked.Add(new RankedHit(
                    hasQuery ? score + 400 : score,
                    new QuickJumpHitViewModel(
                        QuickJumpHitKind.Host,
                        QuickJumpText.Get("主机", "Host"),
                        d.Name,
                        $"{d.Subtitle} · {d.StatusText}",
                        d.IsCurrent ? QuickJumpText.Get("当前", "Current") : "",
                        d.IsSsh ? LucideIconKind.Server : (d.IsRemote ? LucideIconKind.Monitor : LucideIconKind.Laptop),
                        null,
                        () => SelectDevice(d))));
            }
            return;
        }

        var localName = Environment.MachineName;
        var localScore = hasQuery ? MatchScore(query, localName, "local", "localhost") : 200;
        if (!hasQuery || localScore > 0)
        {
            ranked.Add(new RankedHit(
                hasQuery ? localScore + 400 : localScore,
                new QuickJumpHitViewModel(
                    QuickJumpHitKind.Host,
                    QuickJumpText.Get("主机", "Host"),
                    localName,
                    QuickJumpText.Get("本机", "Local"),
                    _projects.ActiveDeviceKey == DeviceKeys.Local ? QuickJumpText.Get("当前", "Current") : "",
                    LucideIconKind.Laptop,
                    null,
                    () => SelectDeviceKey(DeviceKeys.Local))));
        }

        if (_remoteRuntime is not null)
        {
            foreach (var peer in _remoteRuntime.Hosts.Peers)
            {
                var score = hasQuery ? MatchScore(query, peer.Name, peer.Id) : 190;
                if (hasQuery && score <= 0) continue;
                var key = DeviceKeys.Remote(peer.Id);
                ranked.Add(new RankedHit(
                    hasQuery ? score + 400 : score,
                    new QuickJumpHitViewModel(
                        QuickJumpHitKind.Host,
                        QuickJumpText.Get("主机", "Host"),
                        peer.Name,
                        QuickJumpText.Get("远程 Octopus 主机", "Remote Octopus host"),
                        _projects.ActiveDeviceKey == key ? QuickJumpText.Get("当前", "Current") : "",
                        LucideIconKind.Monitor,
                        null,
                        () => SelectDeviceKey(key))));
            }
        }

        if (_sshCatalog is not null)
        {
            foreach (var host in _sshCatalog.Current.Hosts)
            {
                var score = hasQuery ? MatchScore(query, host.Alias, host.HostName) : 185;
                if (hasQuery && score <= 0) continue;
                var key = DeviceKeys.Ssh(host.Alias);
                ranked.Add(new RankedHit(
                    hasQuery ? score + 400 : score,
                    new QuickJumpHitViewModel(
                        QuickJumpHitKind.Host,
                        QuickJumpText.Get("主机", "Host"),
                        host.Alias,
                        host.HostName,
                        _projects.ActiveDeviceKey == key ? QuickJumpText.Get("当前", "Current") : "",
                        LucideIconKind.Server,
                        null,
                        () => SelectDeviceKey(key))));
            }
        }
    }

    private List<QuickJumpHitViewModel> BuildCommandHits(string query)
    {
        var commands = BuildCommandCatalog();
        var hasQuery = query.Length > 0;
        List<RankedHit> ranked = [with(capacity: commands.Count)];

        foreach (var cmd in commands)
        {
            var score = hasQuery ? MatchScore(query, cmd.Title, cmd.Subtitle, cmd.Keywords, cmd.Shortcut) : 100;
            if (hasQuery && score <= 0) continue;
            var captured = cmd;
            ranked.Add(new RankedHit(
                score,
                new QuickJumpHitViewModel(
                    QuickJumpHitKind.Command,
                    QuickJumpText.Get("命令", "Command"),
                    captured.Title,
                    captured.Subtitle,
                    captured.Shortcut,
                    captured.Icon,
                    null,
                    () =>
                    {
                        Close();
                        captured.Execute();
                    })));
        }

        return ranked
            .OrderByDescending(r => r.Score)
            .Take(MaxTotalResults)
            .Select(r => r.Hit)
            .ToList();
    }

    private List<CommandEntry> BuildCommandCatalog()
    {
        var list = new List<CommandEntry>
        {
            new(
                QuickJumpText.Get("切换侧边栏", "Toggle Sidebar"),
                QuickJumpText.Get("显示或隐藏左侧项目栏", "Show or hide the left sidebar"),
                "sidebar toggle collapse expand 侧边栏",
                _keymap.Hint(AppCommand.ToggleSidebar),
                LucideIconKind.PanelLeft,
                () => RunShellCommand(AppCommand.ToggleSidebar)),
            new(
                QuickJumpText.Get("切换右侧面板", "Toggle Right Panel"),
                QuickJumpText.Get("显示或隐藏文件、Git 与会话面板", "Show or hide files, git, and sessions panel"),
                "right panel inspector explorer toggle 右侧面板",
                _keymap.Hint(AppCommand.ToggleRightPanel),
                LucideIconKind.PanelRight,
                () => RunShellCommand(AppCommand.ToggleRightPanel)),
            new(
                QuickJumpText.Get("新建终端", "New Terminal"),
                QuickJumpText.Get("在当前项目打开新的终端标签页", "Open a new terminal tab in the current project"),
                "terminal shell new tab 终端",
                _keymap.Hint(AppCommand.NewTerminal),
                LucideIconKind.SquareTerminal,
                () => RunShellCommand(AppCommand.NewTerminal)),
            new(
                QuickJumpText.Get("新建默认 Agent", "New Default Agent"),
                QuickJumpText.Get("启动默认配置的 AI Agent 会话", "Launch the configured default AI agent session"),
                "agent ai chat new default 智能体",
                _keymap.Hint(AppCommand.NewDefaultAgent),
                LucideIconKind.Bot,
                () => RunShellCommand(AppCommand.NewDefaultAgent)),
            new(
                QuickJumpText.Get("向右分屏", "Split Right"),
                QuickJumpText.Get("将当前标签页向右拆分视图", "Split the active workspace pane to the right"),
                "split pane right 分屏",
                _keymap.Hint(AppCommand.SplitRight),
                LucideIconKind.Columns2,
                () => RunShellCommand(AppCommand.SplitRight)),
            new(
                QuickJumpText.Get("关闭当前标签页", "Close Active Tab"),
                QuickJumpText.Get("关闭工作区当前激活的标签页", "Close the active workspace tab"),
                "close tab 关闭标签",
                _keymap.Hint(AppCommand.CloseTab),
                LucideIconKind.X,
                () => RunShellCommand(AppCommand.CloseTab)),
            new(
                QuickJumpText.Get("上一个标签页", "Previous Tab"),
                QuickJumpText.Get("切换到前一个标签页", "Cycle to the previous tab"),
                "previous tab 上一个",
                _keymap.Hint(AppCommand.PreviousTab),
                LucideIconKind.ArrowLeft,
                () => RunShellCommand(AppCommand.PreviousTab)),
            new(
                QuickJumpText.Get("下一个标签页", "Next Tab"),
                QuickJumpText.Get("切换到下一个标签页", "Cycle to the next tab"),
                "next tab 下一个",
                _keymap.Hint(AppCommand.NextTab),
                LucideIconKind.ArrowRight,
                () => RunShellCommand(AppCommand.NextTab)),
            new(
                QuickJumpText.Get("切换插件市场", "Toggle Plugin Marketplace"),
                QuickJumpText.Get("打开或关闭插件市场视图", "Open or close the plugin marketplace"),
                "plugins marketplace extensions 插件市场",
                _keymap.Hint(AppCommand.TogglePluginMarketplace),
                LucideIconKind.Blocks,
                () => RunShellCommand(AppCommand.TogglePluginMarketplace)),
            new(
                QuickJumpText.Get("打开设置", "Open Settings"),
                QuickJumpText.Get("打开应用设置页面", "Open application settings"),
                "settings preferences config 设置",
                _keymap.Hint(AppCommand.OpenSettings),
                LucideIconKind.Settings,
                () => _settingsNavigator.OpenSettings()),
            new(
                QuickJumpText.Get("打开或添加项目…", "Open or Add Project…"),
                QuickJumpText.Get("选择本地文件夹添加到工作区", "Pick a local folder to add as a project"),
                "open project add folder 添加项目",
                "",
                LucideIconKind.FolderPlus,
                () => _ = _opener.PickAndAddProjectAsync()),
            new(
                QuickJumpText.Get("打开文件…", "Open File…"),
                QuickJumpText.Get("浏览并打开文件", "Browse and open a file"),
                "open file 打开文件",
                "",
                LucideIconKind.FilePlus,
                () => _ = _opener.PickAndOpenFileAsync()),
            new(
                QuickJumpText.Get("新建网页预览", "New Web Preview"),
                QuickJumpText.Get("打开内置本地开发服务器或 HTML 网页预览标签页", "Open a built-in Web Preview tab for localhost or HTML files"),
                "web preview browser localhost html 网页预览 预览",
                "",
                LucideIconKind.Globe,
                () =>
                {
                    _marketplace?.SetActive(false);
                    _bots?.SetBotMode(false);
                    _opener.OpenWebPreview("");
                }),
        };

        if (_onboarding is not null)
        {
            list.Add(new(
                QuickJumpText.Get("打开设置向导", "Open Setup Guide"),
                QuickJumpText.Get("按步骤添加项目、安装 Agent 并启动第一个会话", "Add a project, install an agent and start a first session step by step"),
                "setup guide onboarding wizard welcome getting started install agent 向导 引导 入门",
                "",
                LucideIconKind.Sparkles,
                () => _onboarding.Open()));
        }

        if (_bots is not null)
        {
            list.Add(new(
                QuickJumpText.Get("新建 Bot", "New Bot"),
                QuickJumpText.Get("创建一个新的自主或对话 Bot", "Create a new autonomous or conversational bot"),
                "new bot create 新建",
                _keymap.Hint(AppCommand.NewBot),
                LucideIconKind.Bot,
                () => RunShellCommand(AppCommand.NewBot)));
            list.Add(new(
                _bots.IsBotMode ? QuickJumpText.Get("退出 Bot 模式", "Exit Bot Mode") : QuickJumpText.Get("进入 Bot 模式", "Enter Bot Mode"),
                QuickJumpText.Get("在项目工作区与 Bot 视图之间切换", "Switch between project workspace and Bot mode"),
                "bot mode toggle 切换",
                "",
                LucideIconKind.Bot,
                () => _bots.ToggleBotMode()));
        }

        // Switch project commands
        foreach (var project in _projects.Projects)
        {
            var p = project;
            list.Add(new(
                QuickJumpText.Get($"切换项目：{p.Name}", $"Switch Project: {p.Name}"),
                p.Path,
                $"switch project {p.Name} {p.Path} 切换项目",
                p.Id == _projects.Current?.Id ? QuickJumpText.Get("当前", "Current") : "",
                LucideIconKind.FolderGit2,
                () => SelectProject(p.Id)));
        }

        // Switch host commands
        if (_devices is not null)
        {
            foreach (var device in _devices.AllDevices)
            {
                var d = device;
                list.Add(new(
                    QuickJumpText.Get($"切换主机：{d.Name}", $"Switch Host: {d.Name}"),
                    $"{d.Subtitle} · {d.StatusText}",
                    $"switch host device {d.Name} {d.Subtitle} 切换主机",
                    d.IsCurrent ? QuickJumpText.Get("当前", "Current") : "",
                    d.IsSsh ? LucideIconKind.Server : (d.IsRemote ? LucideIconKind.Monitor : LucideIconKind.Laptop),
                    () => SelectDevice(d)));
            }
        }

        // Settings section commands
        AddSettingsCommand(list, "agents", QuickJumpText.Get("设置：Agents", "Settings: Agents"), "settings agents ai 设置");
        AddSettingsCommand(list, "providers", QuickJumpText.Get("设置：模型提供方", "Settings: Providers"), "settings providers models api 设置");
        AddSettingsCommand(list, "mcp", QuickJumpText.Get("设置：MCP 服务", "Settings: MCP Servers"), "settings mcp servers 设置");
        AddSettingsCommand(list, "skills", QuickJumpText.Get("设置：技能与记忆", "Settings: Skills & Memory"), "settings skills memory 设置");
        AddSettingsCommand(list, "budget", QuickJumpText.Get("设置：用量预算", "Settings: Usage Budget"), "settings budget cost usage 设置");
        AddSettingsCommand(list, "general", QuickJumpText.Get("设置：通用", "Settings: General"), "settings general language startup 设置");
        AddSettingsCommand(list, "workspace-cleanup", QuickJumpText.Get("设置：工作区", "Settings: Workspaces"), "settings workspaces worktree cleanup 设置");
        AddSettingsCommand(list, "sandboxes", QuickJumpText.Get("设置：沙盒", "Settings: Sandboxes"), "settings sandboxes docker container 设置");
        AddSettingsCommand(list, "terminal", QuickJumpText.Get("设置：终端", "Settings: Terminal"), "settings terminal font shell 设置");
        AddSettingsCommand(list, "ssh", QuickJumpText.Get("设置：SSH 主机", "Settings: SSH Hosts"), "settings ssh hosts 设置");
        AddSettingsCommand(list, "account-devices", QuickJumpText.Get("设置：账号与设备", "Settings: Account & Devices"), "settings account devices relay 设置");
        AddSettingsCommand(list, "remote", QuickJumpText.Get("设置：宿主与共享", "Settings: Host & Sharing"), "settings remote access 设置");
        AddSettingsCommand(list, "remote-hosts", QuickJumpText.Get("设置：远程主机", "Settings: Remote Hosts"), "settings remote hosts 设置");
        AddSettingsCommand(list, "appearance", QuickJumpText.Get("设置：外观", "Settings: Appearance"), "settings appearance theme accent 设置");
        AddSettingsCommand(list, "appearance", QuickJumpText.Get("设置：工作台布局", "Settings: Workbench Layout"), "settings layout workbench sidebar 布局 设置");
        AddSettingsCommand(list, "shortcuts", QuickJumpText.Get("设置：快捷键", "Settings: Keyboard Shortcuts"), "settings shortcuts keymap 快捷键 设置");
        AddSettingsCommand(list, "plugins", QuickJumpText.Get("设置：插件", "Settings: Plugins"), "settings plugins extensions 插件 设置");
        AddSettingsCommand(list, "experiments", QuickJumpText.Get("设置：实验性功能", "Settings: Experiments"), "settings experiments labs 设置");
        AddSettingsCommand(list, "about", QuickJumpText.Get("设置：关于", "Settings: About"), "settings about version updates 关于 设置");

        return list;
    }

    private void AddSettingsCommand(List<CommandEntry> list, string sectionKey, string title, string keywords)
    {
        list.Add(new(
            title,
            QuickJumpText.Get("打开对应设置页面", "Open settings section"),
            $"{keywords} {sectionKey}",
            "",
            LucideIconKind.SlidersHorizontal,
            () => _settingsNavigator.OpenSettings(sectionKey)));
    }

    private void RunShellCommand(AppCommand command)
    {
        if (_executeAppCommand is not null)
        {
            _executeAppCommand(command);
            return;
        }
        switch (command)
        {
            case AppCommand.NewTerminal:
                if (_isBotMode?.Invoke() == true) _createBotChat?.Invoke();
                else _opener.OpenTerminal();
                break;
            case AppCommand.NewDefaultAgent:
                if (_isBotMode?.Invoke() == true) _createBotChat?.Invoke();
                else _opener.OpenDefaultAgent();
                break;
            case AppCommand.CloseTab: _workspaceCommands.CloseActiveTab(); break;
            case AppCommand.PreviousTab: _workspaceCommands.CycleTab(-1); break;
            case AppCommand.NextTab: _workspaceCommands.CycleTab(1); break;
            case AppCommand.SplitRight: _workspaceCommands.SplitRight(); break;
            case AppCommand.OpenSettings: _settingsNavigator.OpenSettings(); break;
            case AppCommand.TogglePluginMarketplace: _marketplace?.Toggle(); break;
            case AppCommand.NewBot: _bots?.SetBotMode(true); break;
        }
    }

    private void ActivateProjectItem(string itemId)
    {
        Close();
        if (_detachedWindows?.FocusIfOpen(Windows.DetachedWindowKeys.ForItem(itemId)) == true)
        {
            return;
        }
        _marketplace?.SetActive(false);
        _bots?.SetBotMode(false);
        _projects.ActivateItem(itemId);
    }

    private void OpenBotChat(string botId, string chatId)
    {
        Close();
        if (_detachedWindows?.FocusIfOpen(Windows.DetachedWindowKeys.ForItem(chatId)) == true)
        {
            return;
        }
        _marketplace?.SetActive(false);
        _bots?.SetBotMode(true);
        _bots?.OpenChat(botId, chatId);
    }

    private void ResumeSavedSession(CachedRecentSession recent)
    {
        Close();
        _marketplace?.SetActive(false);
        _bots?.SetBotMode(false);
        Dictionary<string, string>? env = null;
        if (_agentSessions is not null && _agentCatalog?.Find(recent.AgentId) is { } agent)
        {
            try
            {
                env = _agentSessions.AccountEnvironment(agent, recent.Info.AccountDirectory, null);
            }
            catch
            {
                env = null;
            }
        }
        var item = _opener.OpenAgent(
            recent.AgentId,
            new AgentLaunchOptions
            {
                SessionId = recent.Info.SessionId,
                Env = env,
            },
            workingDirectory: recent.ProjectPath);
        if (item is not null && !string.IsNullOrWhiteSpace(recent.Info.Title))
        {
            _projects.SetItemTitle(item.Id, recent.Info.Title);
        }
    }

    private void OpenProjectFile(string fullPath)
    {
        Close();
        _marketplace?.SetActive(false);
        _bots?.SetBotMode(false);
        _opener.OpenFile(fullPath);
    }

    private void SelectProject(string projectId)
    {
        Close();
        _marketplace?.SetActive(false);
        _bots?.SetBotMode(false);
        if (_projects.Projects.FirstOrDefault(p => p.Id == projectId)?.IsHidden == true)
        {
            _projects.SetProjectHidden(projectId, false);
        }
        _projects.SetCurrent(projectId);
    }

    private void SelectProjectGroup(string groupId)
    {
        Close();
        _marketplace?.SetActive(false);
        _bots?.SetBotMode(false);
        var group = _projects.Groups.FirstOrDefault(g => g.Id == groupId);
        if (group?.RemoteHost is { Length: > 0 } remoteHost)
        {
            _projects.SetActiveDevice(DeviceKeys.Remote(remoteHost));
        }
        _projects.SetExpandedGroup(groupId);
        if (_projects.Current?.GroupId != groupId)
        {
            var first = _projects.Projects.FirstOrDefault(p => p.GroupId == groupId && !p.IsHidden)
                ?? _projects.Projects.FirstOrDefault(p => p.GroupId == groupId);
            if (first is not null)
            {
                if (first.IsHidden) _projects.SetProjectHidden(first.Id, false);
                _projects.SetCurrent(first.Id);
            }
        }
    }

    private void SelectBot(string botId)
    {
        Close();
        _marketplace?.SetActive(false);
        _bots?.SetBotMode(true);
        _bots?.SelectBot(botId);
    }

    private void SelectBotGroup(string groupId)
    {
        Close();
        if (_detachedWindows?.FocusIfOpen(Windows.DetachedWindowKeys.ForBotGroup(groupId, null)) == true)
        {
            return;
        }
        _marketplace?.SetActive(false);
        _bots?.SetBotMode(true);
        _botGroups?.SelectGroup(groupId);
    }

    private void SelectDevice(DeviceEntryViewModel device)
    {
        Close();
        _marketplace?.SetActive(false);
        _bots?.SetBotMode(false);
        _devices?.SelectDevice(device);
    }

    private void SelectDeviceKey(string deviceKey)
    {
        Close();
        _marketplace?.SetActive(false);
        _bots?.SetBotMode(false);
        _projects.SetActiveDevice(deviceKey);
    }

    private string? ResolveCurrentLocalProjectPath()
    {
        var project = _projects.Current;
        if (project is null || !ProjectLocation.IsOnThisComputer(project)) return null;
        if (project.ActiveItemId is { } activeId
            && project.Items.FirstOrDefault(i => i.Id == activeId) is { WorkspaceId: { Length: > 0 } wsId }
            && _projects.FindWorkspace(project, wsId) is { } ws
            && Directory.Exists(ws.Path))
        {
            return ws.Path;
        }
        return Directory.Exists(project.Path) ? project.Path : null;
    }

    private static ItemActivity MapBotChatActivity(BotChatStatus status) => status switch
    {
        BotChatStatus.Working => ItemActivity.Working,
        BotChatStatus.NeedsYou => ItemActivity.Waiting,
        _ => ItemActivity.Idle,
    };

    private static string ItemKindLabel(ProjectItemKind kind) => kind switch
    {
        ProjectItemKind.Terminal => QuickJumpText.Get("终端", "Terminal"),
        ProjectItemKind.Plugin => QuickJumpText.Get("插件视图", "Plugin"),
        ProjectItemKind.WebPreview => QuickJumpText.Get("网页预览", "Web Preview"),
        _ => QuickJumpText.Get("Agent", "Agent"),
    };

    private static string ActivityBadge(ItemActivity activity, bool isClosed, bool isActive) => activity switch
    {
        ItemActivity.Waiting => QuickJumpText.Get("等待输入", "Waiting"),
        ItemActivity.Error => QuickJumpText.Get("错误", "Error"),
        ItemActivity.Working => QuickJumpText.Get("运行中", "Working"),
        ItemActivity.Done => QuickJumpText.Get("已完成", "Done"),
        _ when isClosed => QuickJumpText.Get("已关闭", "Closed"),
        _ when isActive => QuickJumpText.Get("当前", "Active"),
        _ => "",
    };

    private static int MatchScore(string query, string primary, params string?[] secondary)
    {
        if (string.IsNullOrWhiteSpace(query)) return 100;
        var terms = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (terms.Length == 0) return 100;

        var total = 0;
        foreach (var term in terms)
        {
            var termBest = ScoreSingleTerm(term, primary, isPrimary: true);
            foreach (var field in secondary)
            {
                if (string.IsNullOrWhiteSpace(field)) continue;
                termBest = Math.Max(termBest, ScoreSingleTerm(term, field!, isPrimary: false));
            }
            if (termBest <= 0) return 0;
            total += termBest;
        }
        return total;
    }

    private static int ScoreSingleTerm(string term, string candidate, bool isPrimary)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return 0;
        var weight = isPrimary ? 2 : 1;
        if (string.Equals(candidate, term, StringComparison.OrdinalIgnoreCase)) return 400 * weight;
        if (candidate.StartsWith(term, StringComparison.OrdinalIgnoreCase)) return 300 * weight;
        var idx = candidate.IndexOf(term, StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
        {
            var wordBoundary = idx == 0 || !char.IsLetterOrDigit(candidate[idx - 1]);
            return (wordBoundary ? 220 : 150) * weight;
        }
        return IsSubsequence(term, candidate) ? 60 * weight : 0;
    }

    private static bool IsSubsequence(string needle, string haystack)
    {
        if (needle.Length > haystack.Length) return false;
        var ni = 0;
        for (var hi = 0; hi < haystack.Length && ni < needle.Length; hi++)
        {
            if (char.ToUpperInvariant(haystack[hi]) == char.ToUpperInvariant(needle[ni]))
            {
                ni++;
            }
        }
        return ni == needle.Length;
    }

    public void Dispose() => CancelSessionLoad();
}
