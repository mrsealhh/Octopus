using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.Common.Mentions;
using Octopus.Core.Agents;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Workspace;

namespace Octopus.Mobile.Conversations;

/// <summary>One selectable category filter tab inside the mobile <c>@</c> mention picker.</summary>
public sealed partial class MentionCategoryTabViewModel(MentionCategory category, string label) : ObservableObject
{
    public MentionCategory Category { get; } = category;
    public string Label { get; } = label;

    [ObservableProperty] public partial int Count { get; set; }
    [ObservableProperty] public partial bool IsSelected { get; set; }

    public bool HasCount => Count > 0;
    public string DisplayLabel => Count > 0 ? $"{Label} {Count}" : Label;

    partial void OnCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasCount));
        OnPropertyChanged(nameof(DisplayLabel));
    }
}

public sealed partial class ConversationViewModel
{
    private static readonly TimeSpan WorkspaceFilesLifetime = TimeSpan.FromSeconds(30);
    private const int MaxWorkspaceMentionFiles = 80;
    private const int MaxWorkspaceScanFolders = 6;
    private const int MaxAllCategorySuggestions = 24;
    private const int MaxSingleCategorySuggestions = 30;

    private static readonly HashSet<string> SkippedMentionFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".svn", ".hg", "node_modules", "bin", "obj", ".vs", ".idea", "dist", "build", "target", ".next", "out", "__pycache__",
    };

    private readonly Dictionary<(string Kind, string TargetId), ConversationMentionTarget> _draftMentionTargets = [];
    private IReadOnlyList<ConversationMentionTarget> _workspaceFileTargets = [];
    private DateTime _workspaceFilesAt;
    private Task? _workspaceFilesFetch;

    /// <summary>Category tabs shown at the top of the mobile <c>@</c> mention picker.</summary>
    public ObservableCollection<MentionCategoryTabViewModel> MentionCategories { get; } = [];

    /// <summary>Currently active category tab inside the mobile <c>@</c> mention picker.</summary>
    [ObservableProperty] public partial MentionCategory SelectedMentionCategory { get; set; } = MentionCategory.All;

    /// <summary>True when the mention panel is open but the currently selected category has no matches.</summary>
    [ObservableProperty] public partial bool IsMentionCategoryEmpty { get; private set; }

    /// <summary>True while workspace file candidates for the Files category are being fetched.</summary>
    [ObservableProperty] public partial bool IsMentionFilesLoading { get; private set; }

    /// <summary>True when the current draft contains one or more cross-device direct-dispatch mentions.</summary>
    [ObservableProperty] public partial bool HasDirectDispatchMentions { get; private set; }

    /// <summary>Short banner text explaining how cross-device mentions in the current draft will dispatch on send.</summary>
    [ObservableProperty] public partial string DirectDispatchBannerText { get; private set; } = "";

    /// <summary>Most recent cross-device direct dispatch result, shown as a 1-tap jump banner above the composer.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLastDispatchedTask))]
    public partial ConversationDispatchedTask? LastDispatchedTask { get; private set; }

    /// <summary>Summary line shown in the post-dispatch confirmation banner.</summary>
    [ObservableProperty] public partial string LastDispatchedSummary { get; private set; } = "";

    public bool HasLastDispatchedTask => LastDispatchedTask is not null;

    /// <summary>True when <c>@</c> mentions can offer host targets, other paired machines, workspace files, or skills.</summary>
    public bool SupportsMentions => _conversation is not null && (_conversation.SupportsMentions || HasLocalOrCrossHostMentionSources());

    private void InitializeMentionCategories()
    {
        if (MentionCategories.Count > 0) return;
        MentionCategories.Add(new MentionCategoryTabViewModel(MentionCategory.All, Text(MobileLangResourceKind.MentionCategoryAll)) { IsSelected = true });
        MentionCategories.Add(new MentionCategoryTabViewModel(MentionCategory.Devices, Text(MobileLangResourceKind.MentionCategoryDevices)));
        MentionCategories.Add(new MentionCategoryTabViewModel(MentionCategory.Agents, Text(MobileLangResourceKind.MentionCategoryAgents)));
        MentionCategories.Add(new MentionCategoryTabViewModel(MentionCategory.Sessions, Text(MobileLangResourceKind.MentionCategorySessions)));
        MentionCategories.Add(new MentionCategoryTabViewModel(MentionCategory.Files, Text(MobileLangResourceKind.MentionCategoryFiles)));
        MentionCategories.Add(new MentionCategoryTabViewModel(MentionCategory.Skills, Text(MobileLangResourceKind.MentionCategorySkills)));
    }

    private bool HasLocalOrCrossHostMentionSources()
    {
        if (_workspace.SupportsFiles(Session.Project.Host)) return true;
        if (Composer.Commands.Any(static c => c.IsSkill)) return true;
        foreach (var host in _workspace.Hosts)
        {
            if (!host.IsPaired || !host.IsOnline) continue;
            if (!string.Equals(host.Id, Session.Project.Host.Id, StringComparison.Ordinal))
            {
                if (host.Agents.Any(static a => a.SupportsAcp)) return true;
                if (host.Projects.Any(p => p.Sessions.Any(static s => s.IsGui && string.IsNullOrEmpty(s.ParentItemId)))) return true;
            }
            else if (host.Projects.Any(p => !ReferenceEquals(p, Session.Project) && p.Sessions.Any(s => s.IsGui && string.IsNullOrEmpty(s.ParentItemId) && s.Id != Session.Id)))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Switches the active category tab inside the mobile <c>@</c> mention picker.</summary>
    [RelayCommand]
    private void SelectMentionCategory(MentionCategoryTabViewModel? tab)
    {
        if (tab is null) return;
        SelectMentionCategoryCore(tab.Category);
    }

    /// <summary>Programmatic category switch (used by commands and tests).</summary>
    public void SelectMentionCategoryByKind(MentionCategory category) => SelectMentionCategoryCore(category);

    private void SelectMentionCategoryCore(MentionCategory category)
    {
        SelectedMentionCategory = category;
        foreach (var item in MentionCategories)
        {
            item.IsSelected = item.Category == category;
        }
        if (category == MentionCategory.Files && _workspaceFileTargets.Count == 0)
        {
            EnsureWorkspaceFilesFetch();
        }
        if (MentionText.FindQuery(PromptText, _mentionCaret, _mentionSpans) is { } query)
        {
            FilterMentionSuggestions(query.Query);
        }
    }

    /// <summary>Opens the remote session created or targeted by the last cross-device direct dispatch.</summary>
    [RelayCommand]
    private void OpenDispatchedSession()
    {
        if (LastDispatchedTask is not { Session: { } session }) return;
        LastDispatchedTask = null;
        LastDispatchedSummary = "";
        _navigator.ShowSession(session);
    }

    [RelayCommand]
    private void DismissDispatchedBanner()
    {
        LastDispatchedTask = null;
        LastDispatchedSummary = "";
    }

    /// <summary>Writes the chosen mention token, attaches the chosen workspace file, or inserts the chosen skill.</summary>
    [RelayCommand]
    private void InsertMention(ConversationMentionTarget? target)
    {
        if (target is null) return;
        var text = PromptText;
        var caret = Math.Clamp(_mentionCaret, 0, text.Length);
        var range = MentionText.FindQuery(text, caret, _mentionSpans) is { } query ? (query.Start, query.End) : (caret, caret);

        if (target.IsFile)
        {
            var remotePath = target.FileRemotePath ?? target.TargetId;
            if (!string.IsNullOrWhiteSpace(remotePath)
                && !PendingAttachments.Any(a => string.Equals(a.RemotePath, remotePath, StringComparison.Ordinal)))
            {
                var displayName = Path.GetFileName(target.Name);
                if (string.IsNullOrWhiteSpace(displayName)) displayName = target.Name;
                PendingAttachments.Add(new ConversationAttachmentItem(displayName, remotePath, IsImage: false));
            }
            CloseMentionStrip();
            PromptText = string.Concat(text.AsSpan(0, range.Item1), text.AsSpan(range.Item2));
            PromptCaretIndex = range.Item1;
            return;
        }

        if (target.IsSkill && target.SkillCommand is { } skillCmd)
        {
            var insertedSkill = MentionText.InsertToken(text, range.Item1, range.Item2, skillCmd.InsertToken);
            CloseMentionStrip();
            PromptText = insertedSkill.Text;
            PromptCaretIndex = insertedSkill.Caret;
            return;
        }

        var tokenName = target.IsRemoteSession && !string.IsNullOrWhiteSpace(target.HostName)
            ? $"{target.HostName}·{target.Name}"
            : target.Name;
        var tokenDetail = target.IsSession ? target.Detail : null;
        var label = MentionText.BuildLabel(tokenName, tokenDetail, target.Kind, target.TargetId, _draftMentions);
        if (!_draftMentions.Any(m => m.Kind == target.Kind && m.TargetId == target.TargetId))
        {
            _draftMentions.Add(new MentionToken(target.Kind, target.TargetId, label, target.AgentId));
            _draftMentionTargets[(target.Kind, target.TargetId)] = target;
            PublishMentions();
        }
        else
        {
            _draftMentionTargets[(target.Kind, target.TargetId)] = target;
        }
        var inserted = MentionText.InsertToken(text, range.Item1, range.Item2, label);
        CloseMentionStrip();
        PromptText = inserted.Text;
        PromptCaretIndex = inserted.Caret;
    }

    private void UpdateMentionStrip(MentionQuery? mentionQuery = null)
    {
        if (!SupportsMentions || (mentionQuery ?? MentionText.FindQuery(PromptText, _mentionCaret, _mentionSpans)) is not { } query)
        {
            CloseMentionStrip();
            return;
        }

        if (_conversation?.SupportsMentions == true
            && (_mentionTargets.Count == 0 || DateTime.UtcNow - _mentionTargetsAt > MentionTargetsLifetime))
        {
            _mentionFetch ??= FetchMentionTargetsAsync();
        }

        if (_workspace.SupportsFiles(Session.Project.Host)
            && (_workspaceFileTargets.Count == 0 || DateTime.UtcNow - _workspaceFilesAt > WorkspaceFilesLifetime))
        {
            EnsureWorkspaceFilesFetch();
        }

        FilterMentionSuggestions(query.Query);
    }

    private async Task FetchMentionTargetsAsync()
    {
        try
        {
            if (_conversation is not { SupportsMentions: true } conversation) return;
            _mentionTargets = await conversation.ListMentionTargetsAsync("", _lifetime.Token);
            _mentionTargetsAt = DateTime.UtcNow;
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            // Keep locally aggregated targets (other paired machines, files, skills) usable even if host RPC fails.
        }
        finally
        {
            _mentionFetch = null;
        }
        if (!_disposed && MentionText.FindQuery(PromptText, _mentionCaret, _mentionSpans) is { } query)
        {
            FilterMentionSuggestions(query.Query);
        }
    }

    private void EnsureWorkspaceFilesFetch()
    {
        if (!_workspace.SupportsFiles(Session.Project.Host)) return;
        _workspaceFilesFetch ??= FetchWorkspaceFilesAsync();
    }

    private async Task FetchWorkspaceFilesAsync()
    {
        IsMentionFilesLoading = true;
        try
        {
            var rootFolder = WorkingDirectory;
            if (string.IsNullOrWhiteSpace(rootFolder)) return;

            var collected = new List<ConversationMentionTarget>();
            var topEntries = await _workspace.ListFilesAsync(Session.Project, rootFolder, _lifetime.Token);
            var subDirs = new List<RemoteFileEntry>();

            foreach (var entry in topEntries)
            {
                if (entry.IsDirectory)
                {
                    if (!SkippedMentionFolders.Contains(entry.Name) && subDirs.Count < MaxWorkspaceScanFolders)
                    {
                        subDirs.Add(entry);
                    }
                    continue;
                }
                collected.Add(CreateFileMentionTarget(entry, relativePrefix: null));
                if (collected.Count >= MaxWorkspaceMentionFiles) break;
            }

            if (collected.Count < MaxWorkspaceMentionFiles)
            {
                foreach (var dir in subDirs)
                {
                    if (collected.Count >= MaxWorkspaceMentionFiles || _lifetime.IsCancellationRequested) break;
                    IReadOnlyList<RemoteFileEntry> children;
                    try
                    {
                        children = await _workspace.ListFilesAsync(Session.Project, dir.Path, _lifetime.Token);
                    }
                    catch (Exception e) when (e is IOException or OperationCanceledException)
                    {
                        continue;
                    }
                    foreach (var child in children)
                    {
                        if (child.IsDirectory) continue;
                        collected.Add(CreateFileMentionTarget(child, dir.Name));
                        if (collected.Count >= MaxWorkspaceMentionFiles) break;
                    }
                }
            }

            _workspaceFileTargets = collected;
            _workspaceFilesAt = DateTime.UtcNow;
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            // Non-fatal: other categories remain available.
        }
        finally
        {
            IsMentionFilesLoading = false;
            _workspaceFilesFetch = null;
        }

        if (!_disposed && MentionText.FindQuery(PromptText, _mentionCaret, _mentionSpans) is { } query)
        {
            FilterMentionSuggestions(query.Query);
        }
    }

    private static ConversationMentionTarget CreateFileMentionTarget(RemoteFileEntry entry, string? relativePrefix)
    {
        var relative = string.IsNullOrEmpty(relativePrefix) ? entry.Name : $"{relativePrefix}/{entry.Name}";
        var subtitle = string.IsNullOrEmpty(relativePrefix) ? null : $"{relativePrefix}/";
        return new ConversationMentionTarget(
            Kind: MobileMentionKinds.File,
            TargetId: entry.Path,
            Name: entry.Name,
            Detail: relative,
            AgentId: null,
            Subtitle: subtitle,
            FileRemotePath: entry.Path);
    }

    private List<ConversationMentionTarget> BuildAllMentionTargets()
    {
        var all = new List<ConversationMentionTarget>();
        var hostDeviceAgents = new HashSet<(string HostId, string AgentId)>();
        var hostSessionIds = new HashSet<string>(StringComparer.Ordinal);
        var hostLookup = _workspace.Hosts.ToDictionary(static h => h.Id, StringComparer.Ordinal);

        // 1. Host-provided targets from acp/mentionTargets (sessions, local agents, host-managed device-agents).
        foreach (var raw in _mentionTargets)
        {
            if (raw.Kind == CollabMentionKinds.DeviceAgent
                && CollabMentionKinds.TryParseDeviceAgent(raw.TargetId, out var devHostId, out var devAgentId))
            {
                hostDeviceAgents.Add((devHostId, devAgentId.ToLowerInvariant()));
                hostLookup.TryGetValue(devHostId, out var matchedHost);
                var hostName = matchedHost?.Name ?? raw.Name.Split('/')[0];
                all.Add(raw with
                {
                    HostId = devHostId,
                    HostName = hostName,
                    HostIsCloud = matchedHost?.IsCloud ?? false,
                    Subtitle = string.IsNullOrWhiteSpace(raw.Subtitle)
                        ? string.Format(Text(MobileLangResourceKind.MentionDeviceBranchHint), hostName)
                        : raw.Subtitle,
                });
            }
            else if (raw.Kind == CollabMentionKinds.Session)
            {
                hostSessionIds.Add(raw.TargetId);
                all.Add(raw);
            }
            else
            {
                all.Add(raw);
            }
        }

        // 2. Mobile-connected paired machines' Agents (for direct cross-device root session dispatch when not already offered by current host).
        foreach (var host in _workspace.Hosts)
        {
            if (!host.IsPaired || !host.IsOnline) continue;
            if (string.Equals(host.Id, Session.Project.Host.Id, StringComparison.Ordinal)) continue;

            var targetProject = ResolveDefaultDispatchProject(host);
            foreach (var agent in host.Agents)
            {
                if (!agent.SupportsAcp) continue;
                if (hostDeviceAgents.Contains((host.Id, agent.Id.ToLowerInvariant()))) continue;
                var subtitle = targetProject is not null
                    ? string.Format(Text(MobileLangResourceKind.MentionDeviceDirectHint), host.Name, targetProject.Name)
                    : string.Format(Text(MobileLangResourceKind.MentionDeviceRootHint), host.Name);
                all.Add(new ConversationMentionTarget(
                    Kind: MobileMentionKinds.RemoteDeviceAgent,
                    TargetId: CollabMentionKinds.DeviceAgentTarget(host.Id, agent.Id),
                    Name: $"{host.Name}/{agent.Name}",
                    Detail: null,
                    AgentId: agent.Id,
                    Subtitle: subtitle,
                    HostId: host.Id,
                    HostName: host.Name,
                    HostIsCloud: host.IsCloud,
                    TargetProject: targetProject));
            }
        }

        // 3. Mobile-connected Root GUI Agent Sessions across all online paired machines (excluding self & host-listed duplicates).
        var seenRemoteSessions = new HashSet<string>(StringComparer.Ordinal) { Session.Id };
        foreach (var sid in hostSessionIds) seenRemoteSessions.Add(sid);

        foreach (var host in _workspace.Hosts)
        {
            if (!host.IsPaired || !host.IsOnline || !_workspace.SupportsConversations(host)) continue;
            var isCurrentHost = string.Equals(host.Id, Session.Project.Host.Id, StringComparison.Ordinal);

            foreach (var project in host.Projects)
            {
                foreach (var session in project.Sessions)
                {
                    if (!session.IsGui || !string.IsNullOrEmpty(session.ParentItemId)) continue;
                    if (!seenRemoteSessions.Add(session.Id)) continue;

                    all.Add(CreateRemoteSessionTarget(host, project, session, isCurrentHost));
                }
            }

            foreach (var bot in host.Bots)
            {
                if (bot.BackingProject is not { } botProject) continue;
                foreach (var session in botProject.Sessions)
                {
                    if (!session.IsGui || !string.IsNullOrEmpty(session.ParentItemId)) continue;
                    if (!seenRemoteSessions.Add(session.Id)) continue;

                    all.Add(CreateRemoteSessionTarget(host, botProject, session, isCurrentHost, botName: bot.Name));
                }
            }
        }

        // 4. Workspace files of the current project.
        foreach (var file in _workspaceFileTargets)
        {
            all.Add(file);
        }

        // 5. Available skills from the active session's slash command list.
        foreach (var cmd in Composer.Commands)
        {
            if (!cmd.IsSkill) continue;
            all.Add(new ConversationMentionTarget(
                Kind: MentionText.SkillKind,
                TargetId: cmd.Name,
                Name: cmd.InsertToken,
                Detail: cmd.Name,
                AgentId: null,
                Subtitle: cmd.Description,
                SkillCommand: cmd));
        }

        return all;
    }

    private ConversationMentionTarget CreateRemoteSessionTarget(
        RemoteHost host,
        RemoteProject project,
        RemoteSession session,
        bool isCurrentHost,
        string? botName = null)
    {
        var isBotHome = !string.IsNullOrWhiteSpace(botName);
        var agentName = isBotHome
            ? botName!
            : host.Agents.FirstOrDefault(a => string.Equals(a.Id, session.AgentId, StringComparison.OrdinalIgnoreCase))?.Name
              ?? session.AgentId
              ?? session.Title;
        var detail = isBotHome
            ? (string.Equals(session.Title, "Home Chat", StringComparison.OrdinalIgnoreCase) ? botName : $"{botName} · {session.Title}")
            : session.Title;
        var contextLabel = !string.IsNullOrWhiteSpace(session.WorkspaceBranch)
            ? $"{project.Name} ({session.WorkspaceBranch})"
            : project.Name;
        var subtitle = isCurrentHost
            ? $"{contextLabel} · {FormatActivityText(session.Activity)}"
            : string.Format(Text(MobileLangResourceKind.MentionRemoteSessionHint), host.Name, contextLabel);

        return new ConversationMentionTarget(
            Kind: MobileMentionKinds.RemoteSession,
            TargetId: $"{host.Id}/{session.Id}",
            Name: agentName,
            Detail: detail,
            AgentId: session.AgentId,
            Subtitle: subtitle,
            HostId: host.Id,
            HostName: host.Name,
            HostIsCloud: host.IsCloud,
            TargetProject: project,
            TargetSession: session);
    }

    private RemoteProject? ResolveDefaultDispatchProject(RemoteHost host)
    {
        var sameName = host.Projects.FirstOrDefault(p =>
            string.Equals(p.Name, Session.Project.Name, StringComparison.OrdinalIgnoreCase));
        if (sameName is not null) return sameName;

        var nonBot = host.Projects.FirstOrDefault(p => !p.Id.StartsWith("bot:", StringComparison.Ordinal));
        if (nonBot is not null) return nonBot;

        if (host.Projects.Count > 0) return host.Projects[0];
        return host.Bots.FirstOrDefault(b => b.BackingProject is not null)?.BackingProject;
    }

    private void FilterMentionSuggestions(string query)
    {
        InitializeMentionCategories();
        var q = query.Trim();
        var allCandidates = BuildAllMentionTargets();

        var matched = new List<(int Priority, ConversationMentionTarget Target)>(allCandidates.Count);
        int deviceCount = 0, agentCount = 0, sessionCount = 0, fileCount = 0, skillCount = 0;

        foreach (var target in allCandidates)
        {
            var matchRank = ScoreMentionMatch(target, q);
            if (matchRank < 0) continue;

            var categoryOrder = target.Kind switch
            {
                CollabMentionKinds.DeviceAgent => 0,
                CollabMentionKinds.Session => 1,
                CollabMentionKinds.Agent => 2,
                MobileMentionKinds.RemoteDeviceAgent => 3,
                MobileMentionKinds.RemoteSession => 4,
                MobileMentionKinds.File => 5,
                MentionText.SkillKind => 6,
                _ => 7,
            };

            matched.Add((matchRank * 10 + categoryOrder, target));

            switch (target.Category)
            {
                case MentionCategory.Devices: deviceCount++; break;
                case MentionCategory.Agents: agentCount++; break;
                case MentionCategory.Sessions: sessionCount++; break;
                case MentionCategory.Files: fileCount++; break;
                case MentionCategory.Skills: skillCount++; break;
            }
        }

        foreach (var tab in MentionCategories)
        {
            tab.Count = tab.Category switch
            {
                MentionCategory.All => matched.Count,
                MentionCategory.Devices => deviceCount,
                MentionCategory.Agents => agentCount,
                MentionCategory.Sessions => sessionCount,
                MentionCategory.Files => fileCount,
                MentionCategory.Skills => skillCount,
                _ => 0,
            };
            tab.IsSelected = tab.Category == SelectedMentionCategory;
        }

        var category = SelectedMentionCategory;
        var limit = category == MentionCategory.All ? MaxAllCategorySuggestions : MaxSingleCategorySuggestions;
        var filtered = matched
            .Where(item => category == MentionCategory.All || item.Target.Category == category)
            .OrderBy(static item => item.Priority)
            .Take(limit)
            .Select(static item => item.Target)
            .ToList();

        _mentionSuggestions.ReplaceAll(filtered);
        var hasAnyOverall = matched.Count > 0 || _mentionFetch is not null || (category == MentionCategory.Files && IsMentionFilesLoading);
        IsMentionStripOpen = hasAnyOverall;
        IsMentionCategoryEmpty = IsMentionStripOpen && filtered.Count == 0 && !(category == MentionCategory.Files && IsMentionFilesLoading);
    }

    private static int ScoreMentionMatch(ConversationMentionTarget target, string query)
    {
        if (query.Length == 0) return 0;

        if (string.Equals(target.Name, query, StringComparison.OrdinalIgnoreCase)
            || string.Equals(target.TargetId, query, StringComparison.OrdinalIgnoreCase)
            || (target.Aliases?.Any(a => string.Equals(a, query, StringComparison.OrdinalIgnoreCase)) ?? false))
        {
            return 0;
        }

        if (target.Name.StartsWith(query, StringComparison.OrdinalIgnoreCase)
            || (target.HostName?.StartsWith(query, StringComparison.OrdinalIgnoreCase) ?? false)
            || (target.AgentId?.StartsWith(query, StringComparison.OrdinalIgnoreCase) ?? false)
            || (target.Aliases?.Any(a => a.StartsWith(query, StringComparison.OrdinalIgnoreCase)) ?? false))
        {
            return 1;
        }

        if (target.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
            || (target.Detail?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
            || (target.HostName?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
            || target.TargetId.Contains(query, StringComparison.OrdinalIgnoreCase)
            || (target.AgentId?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
            || (target.Subtitle?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
            || (target.Aliases?.Any(a => a.Contains(query, StringComparison.OrdinalIgnoreCase)) ?? false))
        {
            return 2;
        }

        return -1;
    }

    private void CloseMentionStrip()
    {
        IsMentionStripOpen = false;
        IsMentionCategoryEmpty = false;
        SelectedMentionCategory = MentionCategory.All;
        foreach (var tab in MentionCategories)
        {
            tab.IsSelected = tab.Category == MentionCategory.All;
        }
        if (MentionSuggestions.Count > 0) MentionSuggestions.Clear();
    }

    private void UpdateDirectDispatchIndicator()
    {
        var active = MentionText.DistinctInOrder(_mentionSpans);
        var hasDirect = active.Any(static t => MobileMentionKinds.IsDirectDispatch(t.Kind));
        var hasHostCollab = active.Any(static t => MobileMentionKinds.IsHostCollab(t.Kind));
        HasDirectDispatchMentions = hasDirect;
        DirectDispatchBannerText = !hasDirect
            ? ""
            : hasHostCollab
                ? Text(MobileLangResourceKind.MentionDirectDispatchMixedBanner)
                : Text(MobileLangResourceKind.MentionDirectDispatchBanner);
    }

    private async Task<List<ConversationDispatchedTask>> DispatchDirectMentionsAsync(
        IReadOnlyList<MentionToken> directMentions,
        string fullPrompt,
        CancellationToken cancellationToken)
    {
        var dispatched = new List<ConversationDispatchedTask>(directMentions.Count);
        var errors = new List<string>();
        var singleTargetBody = directMentions.Count == 1
            ? StripSingleMentionToken(fullPrompt, directMentions[0].Text)
            : fullPrompt;

        foreach (var token in directMentions)
        {
            var body = directMentions.Count == 1 ? singleTargetBody : fullPrompt;
            _draftMentionTargets.TryGetValue((token.Kind, token.TargetId), out var target);

            try
            {
                if (token.Kind == MobileMentionKinds.RemoteSession)
                {
                    var session = target?.TargetSession ?? ResolveRemoteSession(token.TargetId);
                    if (session is null)
                    {
                        errors.Add(string.Format(Text(MobileLangResourceKind.MentionDispatchFailed), token.Text, "Session unavailable"));
                        continue;
                    }
                    await _workspace.SendSessionPromptAsync(session, body, cancellationToken);
                    dispatched.Add(new ConversationDispatchedTask(session, session.Project.Host.Name, session.Title, CreatedNewSession: false));
                }
                else if (token.Kind == MobileMentionKinds.RemoteDeviceAgent)
                {
                    if (!CollabMentionKinds.TryParseDeviceAgent(token.TargetId, out var hostId, out var agentId))
                    {
                        continue;
                    }
                    var host = _workspace.Hosts.FirstOrDefault(h => string.Equals(h.Id, hostId, StringComparison.Ordinal));
                    var project = target?.TargetProject ?? (host is not null ? ResolveDefaultDispatchProject(host) : null);
                    var hostName = host?.Name ?? target?.HostName ?? hostId;
                    if (project is null)
                    {
                        errors.Add(string.Format(Text(MobileLangResourceKind.MentionDispatchNoProject), hostName));
                        continue;
                    }
                    var created = await _workspace.CreateSessionAsync(
                        project,
                        new NewSessionRequest(
                            AgentId: agentId,
                            Model: null,
                            Effort: null,
                            Prompt: body,
                            LaunchAsGui: true),
                        cancellationToken);
                    var agentLabel = host?.Agents.FirstOrDefault(a => string.Equals(a.Id, agentId, StringComparison.OrdinalIgnoreCase))?.Name ?? agentId;
                    dispatched.Add(new ConversationDispatchedTask(created, hostName, agentLabel, CreatedNewSession: true));
                }
            }
            catch (IOException e)
            {
                errors.Add(string.Format(Text(MobileLangResourceKind.MentionDispatchFailed), token.Text, e.Message));
            }
        }

        if (dispatched.Count > 0)
        {
            LastDispatchedTask = dispatched[^1];
            LastDispatchedSummary = dispatched.Count == 1
                ? string.Format(Text(MobileLangResourceKind.MentionDispatchedSingle), dispatched[0].HostName, dispatched[0].TargetLabel)
                : string.Format(Text(MobileLangResourceKind.MentionDispatchedMulti), dispatched.Count);
            Actions.ShowNotice(LastDispatchedSummary);
        }

        if (errors.Count > 0)
        {
            Actions.ShowNotice(string.Join("\n", errors));
            if (dispatched.Count == 0)
            {
                throw new IOException(errors[0]);
            }
        }

        return dispatched;
    }

    private RemoteSession? ResolveRemoteSession(string targetId)
    {
        var slash = targetId.IndexOf('/');
        if (slash <= 0 || slash >= targetId.Length - 1) return null;
        var hostId = targetId[..slash];
        var sessionId = targetId[(slash + 1)..];
        var host = _workspace.Hosts.FirstOrDefault(h => string.Equals(h.Id, hostId, StringComparison.Ordinal));
        if (host is null) return null;
        foreach (var project in host.Projects)
        {
            var found = project.Sessions.FirstOrDefault(s => string.Equals(s.Id, sessionId, StringComparison.Ordinal));
            if (found is not null) return found;
        }
        foreach (var bot in host.Bots)
        {
            if (bot.BackingProject is null) continue;
            var found = bot.BackingProject.Sessions.FirstOrDefault(s => string.Equals(s.Id, sessionId, StringComparison.Ordinal));
            if (found is not null) return found;
        }
        return null;
    }

    private static string StripSingleMentionToken(string prompt, string tokenText)
    {
        if (string.IsNullOrWhiteSpace(tokenText)) return prompt;
        var idx = prompt.IndexOf(tokenText, StringComparison.Ordinal);
        if (idx < 0) return prompt;
        var stripped = string.Concat(prompt.AsSpan(0, idx), prompt.AsSpan(idx + tokenText.Length)).Trim();
        return stripped.Length > 0 ? stripped : prompt;
    }

    private string FormatActivityText(SessionActivity activity) => activity switch
    {
        SessionActivity.Working => Text(MobileLangResourceKind.ConversationWorking),
        SessionActivity.Waiting => Text(MobileLangResourceKind.ConversationWaiting),
        SessionActivity.Error => Text(MobileLangResourceKind.ConversationFailed),
        _ => Text(MobileLangResourceKind.Idle),
    };
}
