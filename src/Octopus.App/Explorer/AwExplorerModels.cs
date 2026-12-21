using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Octopus.App.RunConfigs;
using Octopus.Core.Projects;
using Octopus.Git;

namespace Octopus.App.Explorer;

public enum AwExplorerTabKind
{
    Files,
    Git,
    Search,
    Tunnels,
    RunConfigs,
    Plugin,
    Sessions,
    Collab,
    Schedules,
}

public enum AwExplorerSearchMode
{
    Name,
    Content,
}

/// <summary>Plugin-contributed panel tab displayed in the right explorer tab bar (#393).</summary>
public sealed record AwPluginPanelTabDescriptor(
    string Id,
    string Title,
    string? IconName = null,
    string? PluginId = null,
    double CollapsedWidth = 30.0,
    double ExpandedGain = 68.0);

/// <summary>Drag payload produced when dragging a file/folder from the explorer into an agent session (#407).</summary>
public sealed record AwFileDragPayload(string FullPath, string RelativePath, bool IsDirectory);

/// <summary>Plugin-contributed file decoration badge rendered alongside Git status on explorer tree rows.</summary>
public sealed record AwExplorerFileDecoration(
    string? Badge,
    string? Color = null,
    string? Tooltip = null);

/// <summary>Tree node model rendered by <see cref="AwFileTreeView"/>.</summary>
public sealed partial class AwFileTreeNode : ObservableObject
{
    public AwFileTreeNode(
        string fullPath,
        string name,
        string relativePath,
        bool isDirectory,
        int depth = 0,
        string? gitStatusLetter = null)
    {
        FullPath = fullPath;
        Name = name;
        RelativePath = relativePath;
        IsDirectory = isDirectory;
        Depth = depth;
        GitStatusLetter = gitStatusLetter;
    }

    public string FullPath { get; }

    public string Name { get; }

    public string RelativePath { get; }

    public bool IsDirectory { get; }

    public int Depth { get; }

    public ObservableCollection<AwFileTreeNode> Children { get; } = [];

    [ObservableProperty]
    public partial bool IsExpanded { get; set; }

    [ObservableProperty]
    public partial bool HasUnloadedChildren { get; set; }

    [ObservableProperty]
    public partial bool IsLoadingChildren { get; set; }

    [ObservableProperty]
    public partial string? GitStatusLetter { get; set; }
}

/// <summary>Compact active Pull Request summary displayed in <see cref="AwGitRepositoriesView"/>.</summary>
public sealed record AwGitPullRequestSummary(
    int Number,
    string Title,
    string Url,
    string State,
    string? ChecksSummary = null);

/// <summary>One changed file entry inside an expanded commit in <see cref="AwGitRepositoriesView"/>.</summary>
public sealed record AwGitChangeEntry(
    string Path,
    string FullPath,
    GitChangeKind Kind,
    bool IsStaged = false,
    string? OriginalPath = null)
{
    public GitChange ToGitChange() => new(Path, FullPath, Kind, IsStaged, OriginalPath);

    public static AwGitChangeEntry FromGitChange(GitChange change) =>
        new(change.Path, change.FullPath, change.Kind, change.IsStaged, change.OriginalPath);

    public static AwGitChangeEntry FromGitCommitFile(GitCommitFile file, string repoRoot)
    {
        var fullPath = string.IsNullOrWhiteSpace(repoRoot)
            ? file.Path
            : System.IO.Path.Combine(repoRoot, file.Path.Replace('/', System.IO.Path.DirectorySeparatorChar));
        return new AwGitChangeEntry(file.Path, fullPath, file.Kind, IsStaged: false, OriginalPath: file.OriginalPath);
    }
}

/// <summary>Expandable commit history row displayed inside <see cref="AwGitRepositoriesView"/>.</summary>
public sealed partial class AwGitCommitEntry : ObservableObject
{
    public AwGitCommitEntry(
        string hash,
        string shortHash,
        string subject,
        string author = "",
        string relativeTime = "",
        DateTimeOffset? date = null)
    {
        Hash = hash;
        ShortHash = shortHash;
        Subject = subject;
        Author = author;
        RelativeTime = relativeTime;
        Date = date ?? DateTimeOffset.UtcNow;
    }

    public AwGitCommitEntry(GitCommit commit, string? relativeTime = null)
        : this(
            commit.Hash,
            commit.ShortHash,
            commit.Subject,
            commit.Author,
            relativeTime ?? FormatRelativeTime(commit.Date),
            commit.Date)
    {
    }

    public string Hash { get; }

    public string ShortHash { get; }

    public string Subject { get; }

    public string Author { get; }

    public string RelativeTime { get; }

    public DateTimeOffset Date { get; }

    [ObservableProperty]
    public partial bool IsExpanded { get; set; }

    [ObservableProperty]
    public partial bool IsLoadingFiles { get; set; }

    public ObservableCollection<AwGitChangeEntry> ChangedFiles { get; } = [];

    internal static string FormatRelativeTime(DateTimeOffset date)
    {
        var elapsed = DateTimeOffset.UtcNow - date;
        if (elapsed.TotalSeconds < 60)
        {
            return "now";
        }

        if (elapsed.TotalMinutes < 60)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{(int)elapsed.TotalMinutes}m");
        }

        if (elapsed.TotalHours < 24)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{(int)elapsed.TotalHours}h");
        }

        if (elapsed.TotalDays < 30)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{(int)elapsed.TotalDays}d");
        }

        if (elapsed.TotalDays < 365)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{(int)(elapsed.TotalDays / 30)}mo");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{(int)(elapsed.TotalDays / 365)}y");
    }
}

/// <summary>One repository group displayed simultaneously in <see cref="AwGitRepositoriesView"/> (#362).</summary>
public sealed partial class AwGitRepositoryGroup : ObservableObject
{
    public AwGitRepositoryGroup(string repoId, string displayName, string rootPath, string branch = "main")
    {
        RepoId = repoId;
        DisplayName = displayName;
        RootPath = rootPath;
        Branch = branch;
        RecentCommits.CollectionChanged += HandleRecentCommitsChanged;
    }

    public string RepoId { get; }

    public string DisplayName { get; }

    public string RootPath { get; }

    [ObservableProperty]
    public partial string Branch { get; set; }

    [ObservableProperty]
    public partial int Ahead { get; set; }

    [ObservableProperty]
    public partial int Behind { get; set; }

    [ObservableProperty]
    public partial bool IsExpanded { get; set; } = true;

    [ObservableProperty]
    public partial string CommitMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial string? BusyAction { get; set; }

    [ObservableProperty]
    public partial string? StatusMessage { get; set; }

    [ObservableProperty]
    public partial bool StatusIsError { get; set; }

    [ObservableProperty]
    public partial string? OperationState { get; set; }

    [ObservableProperty]
    public partial string? OperationDetail { get; set; }

    [ObservableProperty]
    public partial int StashCount { get; set; }

    [ObservableProperty]
    public partial bool IsAmendCommit { get; set; }

    [ObservableProperty]
    public partial bool CanLoadMoreCommits { get; set; }

    [ObservableProperty]
    public partial bool IsLoadingMoreCommits { get; set; }

    [ObservableProperty]
    public partial bool IsBranchGraphVisible { get; set; }

    [ObservableProperty]
    public partial string? BranchGraphSummary { get; set; }

    [ObservableProperty]
    public partial AwGitPullRequestSummary? ActivePullRequest { get; set; }

    public string? LastStatusMessage
    {
        get => StatusMessage;
        set => StatusMessage = value;
    }

    partial void OnStatusMessageChanged(string? value) => OnPropertyChanged(nameof(LastStatusMessage));

    public ObservableCollection<GitChange> StagedChanges { get; } = [];

    public ObservableCollection<GitChange> UnstagedChanges { get; } = [];

    public ObservableCollection<GitCommit> RecentCommits { get; } = [];

    public ObservableCollection<AwGitCommitEntry> CommitEntries { get; } = [];

    public ObservableCollection<GitGraphCommit> BranchGraphCommits { get; } = [];

    public int TotalChangeCount => StagedChanges.Count + UnstagedChanges.Count;

    public bool StageChange(string relativePath)
    {
        var idx = FindIndex(UnstagedChanges, relativePath);
        if (idx < 0)
        {
            return false;
        }

        var item = UnstagedChanges[idx];
        UnstagedChanges.RemoveAt(idx);
        StagedChanges.Add(item with { IsStaged = true });
        OnPropertyChanged(nameof(TotalChangeCount));
        return true;
    }

    public bool UnstageChange(string relativePath)
    {
        var idx = FindIndex(StagedChanges, relativePath);
        if (idx < 0)
        {
            return false;
        }

        var item = StagedChanges[idx];
        StagedChanges.RemoveAt(idx);
        UnstagedChanges.Add(item with { IsStaged = false });
        OnPropertyChanged(nameof(TotalChangeCount));
        return true;
    }

    public bool DiscardChange(string relativePath)
    {
        var idx = FindIndex(UnstagedChanges, relativePath);
        if (idx < 0)
        {
            return false;
        }

        UnstagedChanges.RemoveAt(idx);
        OnPropertyChanged(nameof(TotalChangeCount));
        return true;
    }

    public void StageAll()
    {
        while (UnstagedChanges.Count > 0)
        {
            var item = UnstagedChanges[0];
            UnstagedChanges.RemoveAt(0);
            StagedChanges.Add(item with { IsStaged = true });
        }

        OnPropertyChanged(nameof(TotalChangeCount));
    }

    public void UnstageAll()
    {
        while (StagedChanges.Count > 0)
        {
            var item = StagedChanges[0];
            StagedChanges.RemoveAt(0);
            UnstagedChanges.Add(item with { IsStaged = false });
        }

        OnPropertyChanged(nameof(TotalChangeCount));
    }

    public GitCommit? CommitStaged(string author = "Developer")
    {
        var message = CommitMessage.Trim();
        if (message.Length == 0 || StagedChanges.Count == 0)
        {
            return null;
        }

        var hash = Guid.NewGuid().ToString("N");
        var commit = new GitCommit(hash, hash[..7], message, author, DateTimeOffset.UtcNow);
        RecentCommits.Insert(0, commit);
        StagedChanges.Clear();
        CommitMessage = string.Empty;
        Ahead++;
        StatusIsError = false;
        StatusMessage = $"Committed {commit.ShortHash}";
        OnPropertyChanged(nameof(TotalChangeCount));
        return commit;
    }

    private void HandleRecentCommitsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Reset:
                CommitEntries.Clear();
                foreach (var commit in RecentCommits)
                {
                    CommitEntries.Add(new AwGitCommitEntry(commit));
                }

                break;

            case NotifyCollectionChangedAction.Add when e.NewItems is not null:
                var insertAt = e.NewStartingIndex;
                foreach (var item in e.NewItems)
                {
                    if (item is not GitCommit commit)
                    {
                        continue;
                    }

                    var entry = new AwGitCommitEntry(commit);
                    if (insertAt >= 0 && insertAt <= CommitEntries.Count)
                    {
                        CommitEntries.Insert(insertAt, entry);
                        insertAt++;
                    }
                    else
                    {
                        CommitEntries.Add(entry);
                    }
                }

                break;

            case NotifyCollectionChangedAction.Remove when e.OldItems is not null:
                foreach (var item in e.OldItems)
                {
                    if (item is not GitCommit commit)
                    {
                        continue;
                    }

                    for (var i = 0; i < CommitEntries.Count; i++)
                    {
                        if (string.Equals(CommitEntries[i].Hash, commit.Hash, StringComparison.Ordinal))
                        {
                            CommitEntries.RemoveAt(i);
                            break;
                        }
                    }
                }

                break;

            case NotifyCollectionChangedAction.Replace when e.NewItems is not null && e.NewStartingIndex >= 0:
                for (var i = 0; i < e.NewItems.Count; i++)
                {
                    var idx = e.NewStartingIndex + i;
                    if (e.NewItems[i] is GitCommit commit && idx < CommitEntries.Count)
                    {
                        CommitEntries[idx] = new AwGitCommitEntry(commit);
                    }
                }

                break;
        }
    }

    private static int FindIndex(ObservableCollection<GitChange> list, string relativePath)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i].Path, relativePath, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }
}

public sealed record AwSearchResultMatch(
    string FilePath,
    string RelativePath,
    int LineNumber,
    int Column,
    string LineText,
    int MatchStart,
    int MatchLength);

public sealed record AwSearchResultGroup(
    string FilePath,
    string RelativePath,
    IReadOnlyList<AwSearchResultMatch> Matches);

public sealed partial class AwTunnelRow : ObservableObject
{
    public AwTunnelRow(TunnelSpec spec, bool isRunning = false, string? statusText = null)
    {
        Spec = spec;
        IsRunning = isRunning;
        StatusText = statusText ?? (isRunning ? "Connected" : "Stopped");
    }

    public TunnelSpec Spec { get; }

    [ObservableProperty]
    public partial bool IsRunning { get; set; }

    [ObservableProperty]
    public partial string StatusText { get; set; }

    public string MappingLabel => $"{Spec.BindAddress}:{Spec.ListenPort} -> {Spec.TargetHost}:{Spec.TargetPort}";

    public string? LocalPreviewUrl => Spec.Kind == TunnelKind.Local && Spec.ListenPort > 0
        ? $"http://127.0.0.1:{Spec.ListenPort}"
        : null;
}

/// <summary>One saved session row displayed inside <see cref="AwSessionsPanelView"/>.</summary>
public sealed record AwSessionItemRow(
    string SessionId,
    string AgentId,
    string Title,
    string WhenText,
    string MetaText,
    string AccountLabel = "default",
    string? WorkspaceLabel = null,
    bool IsWorktree = false,
    bool IsLive = false);

/// <summary>One agent summary row displayed inside <see cref="AwSessionsPanelView"/>.</summary>
public sealed record AwSessionAgentRow(
    string AgentId,
    string Name,
    string Summary,
    int AccountCount = 1,
    IReadOnlyList<AwSessionItemRow>? Sessions = null);

/// <summary>State backing the Explorer Sessions tab (<see cref="AwSessionsPanelView"/>).</summary>
public sealed partial class AwSessionsPanelState : ObservableObject
{
    [ObservableProperty]
    public partial int InstalledCount { get; set; }

    [ObservableProperty]
    public partial int NotInstalledCount { get; set; }

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial bool IsQuietExpanded { get; set; }

    [ObservableProperty]
    public partial bool IsNotInstalledExpanded { get; set; }

    [ObservableProperty]
    public partial string? SelectedAgentId { get; set; }

    [ObservableProperty]
    public partial string FilterText { get; set; } = string.Empty;

    public ObservableCollection<AwSessionAgentRow> Agents { get; } = [];

    public ObservableCollection<AwSessionAgentRow> QuietAgents { get; } = [];
}

/// <summary>One pending approval card in <see cref="AwCollabPanelView"/>.</summary>
public sealed record AwCollabApprovalRow(
    string Id,
    string ChildTitle,
    string ChildAgentId,
    string Detail,
    string? WarningMessage = null);

/// <summary>One task row inside a batch or standalone list in <see cref="AwCollabPanelView"/>.</summary>
public sealed record AwCollabTaskRow(
    string TaskId,
    string Title,
    string AgentId,
    string StatusLabel,
    string? SummaryPreview = null,
    string? MetricsText = null,
    bool CanFocus = true,
    bool CanCancel = false,
    string? DeliveryStatusLabel = null);

/// <summary>One batch card in <see cref="AwCollabPanelView"/>.</summary>
public sealed record AwCollabBatchRow(
    string BatchId,
    string Title,
    string StateLabel,
    string ProgressText,
    string JoinPolicyText,
    IReadOnlyList<AwCollabTaskRow> Members,
    string? MetricsText = null);

/// <summary>One diagnostic event ledger row rendered inside <see cref="AwCollabPanelView"/>.</summary>
public sealed record AwCollabLedgerRow(
    long Sequence,
    string TimestampText,
    string KindLabel,
    string Actor,
    string Summary,
    string? Target = null,
    string? StatusLabel = null,
    bool IsError = false);

/// <summary>State backing the Explorer Collab tab (<see cref="AwCollabPanelView"/>).</summary>
public sealed partial class AwCollabPanelState : ObservableObject
{
    [ObservableProperty]
    public partial int ActiveTaskCount { get; set; }

    [ObservableProperty]
    public partial int PendingExpectationCount { get; set; }

    [ObservableProperty]
    public partial int ActiveWakeupCount { get; set; }

    [ObservableProperty]
    public partial bool CanOpenFanOut { get; set; } = true;

    [ObservableProperty]
    public partial bool CanOpenConvergence { get; set; }

    [ObservableProperty]
    public partial string? PolicyBadgeText { get; set; }

    [ObservableProperty]
    public partial int PendingDeliveryCount { get; set; }

    [ObservableProperty]
    public partial int FailedDeliveryCount { get; set; }

    [ObservableProperty]
    public partial int BotDelegationCount { get; set; }

    [ObservableProperty]
    public partial bool IsDiagnosticsExpanded { get; set; }

    public ObservableCollection<AwCollabApprovalRow> PendingApprovals { get; } = [];

    public ObservableCollection<AwCollabBatchRow> Batches { get; } = [];

    public ObservableCollection<AwCollabTaskRow> StandaloneTasks { get; } = [];

    public ObservableCollection<AwCollabLedgerRow> LedgerEntries { get; } = [];

    public bool IsEmpty => PendingApprovals.Count == 0 && Batches.Count == 0 && StandaloneTasks.Count == 0;

    public bool HasDiagnosticsSummary =>
        !string.IsNullOrWhiteSpace(PolicyBadgeText)
        || PendingDeliveryCount > 0
        || FailedDeliveryCount > 0
        || BotDelegationCount > 0
        || LedgerEntries.Count > 0
        || IsDiagnosticsExpanded;
}

/// <summary>One recent execution row for a scheduled task.</summary>
public sealed record AwScheduleRunRow(
    string RunId,
    string StatusLabel,
    string TimeText,
    string? DetailText = null,
    bool CanOpenSession = false);

/// <summary>One scheduled task card displayed inside <see cref="AwSchedulesPanelView"/>.</summary>
public sealed partial class AwScheduleRow : ObservableObject
{
    public AwScheduleRow(
        string id,
        string title,
        string agentLabel,
        string triggerSummary,
        string nextRunSummary,
        string promptPreview,
        bool isEnabled = true,
        string? modelLabel = null,
        string? timeZoneLabel = null,
        string? lastStatusLabel = null)
    {
        Id = id;
        Title = title;
        AgentLabel = agentLabel;
        TriggerSummary = triggerSummary;
        NextRunSummary = nextRunSummary;
        PromptPreview = promptPreview;
        IsEnabled = isEnabled;
        ModelLabel = modelLabel;
        TimeZoneLabel = timeZoneLabel;
        LastStatusLabel = lastStatusLabel;
    }

    public string Id { get; }

    public string Title { get; }

    public string AgentLabel { get; }

    public string TriggerSummary { get; }

    public string NextRunSummary { get; }

    public string PromptPreview { get; }

    public string? ModelLabel { get; }

    public string? TimeZoneLabel { get; }

    public string? LastStatusLabel { get; }

    [ObservableProperty]
    public partial bool IsEnabled { get; set; }

    [ObservableProperty]
    public partial bool IsRunsExpanded { get; set; }

    public ObservableCollection<AwScheduleRunRow> RecentRuns { get; } = [];
}

/// <summary>State backing the Explorer Schedules tab (<see cref="AwSchedulesPanelView"/>).</summary>
public sealed partial class AwSchedulesPanelState : ObservableObject
{
    [ObservableProperty]
    public partial bool IsEditing { get; set; }

    [ObservableProperty]
    public partial string? EditingId { get; set; }

    [ObservableProperty]
    public partial string FormTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string FormAgentId { get; set; } = "claude";

    [ObservableProperty]
    public partial string FormKind { get; set; } = "daily";

    [ObservableProperty]
    public partial string FormScheduleExpr { get; set; } = "09:00";

    [ObservableProperty]
    public partial string FormPrompt { get; set; } = string.Empty;

    public ObservableCollection<AwScheduleRow> Schedules { get; } = [];

    public AwScheduleRow? LastSavedSchedule { get; private set; }

    public void BeginCreate()
    {
        EditingId = null;
        FormTitle = string.Empty;
        FormAgentId = "claude";
        FormKind = "daily";
        FormScheduleExpr = "09:00";
        FormPrompt = string.Empty;
        IsEditing = true;
    }

    public void BeginEdit(AwScheduleRow row)
    {
        EditingId = row.Id;
        FormTitle = row.Title;
        FormAgentId = row.AgentLabel;
        FormScheduleExpr = row.TriggerSummary;
        FormPrompt = row.PromptPreview;
        IsEditing = true;
    }

    public void CancelEdit()
    {
        IsEditing = false;
        EditingId = null;
    }

    public bool SaveForm()
    {
        var title = FormTitle.Trim();
        var prompt = FormPrompt.Trim();
        if (title.Length == 0)
        {
            return false;
        }

        var id = EditingId ?? Guid.NewGuid().ToString("N")[..8];
        var existingIndex = -1;
        for (var i = 0; i < Schedules.Count; i++)
        {
            if (string.Equals(Schedules[i].Id, id, StringComparison.Ordinal))
            {
                existingIndex = i;
                break;
            }
        }

        var trigger = string.IsNullOrWhiteSpace(FormScheduleExpr) ? FormKind : $"{FormKind} · {FormScheduleExpr.Trim()}";
        var row = new AwScheduleRow(
            id,
            title,
            string.IsNullOrWhiteSpace(FormAgentId) ? "claude" : FormAgentId.Trim(),
            trigger,
            string.Empty,
            prompt);

        if (existingIndex >= 0)
        {
            Schedules[existingIndex] = row;
        }
        else
        {
            Schedules.Insert(0, row);
        }

        LastSavedSchedule = row;
        IsEditing = false;
        EditingId = null;
        return true;
    }
}

/// <summary>
/// Unified state backing <see cref="AwExplorerPanelView"/>: file tree, integrated name/content search,
/// multi-Git repositories (#362), past sessions, collab diagnostics, scheduled tasks, SSH tunnels,
/// run configs, and right-side plugin tab ordering/overflow (#393).
/// </summary>
public sealed partial class AwExplorerPanelState : ObservableObject
{
    private const double OuterChromeWidth = 16.0;
    private const double OverflowButtonReserve = 32.0;

    public AwExplorerPanelState(string? projectPath = null)
    {
        ProjectPath = projectPath ?? string.Empty;
        RunConfigs = new AwRunConfigsState(projectPath);
    }

    [ObservableProperty]
    public partial string ProjectPath { get; set; }

    [ObservableProperty]
    public partial string? ProjectName { get; set; }

    [ObservableProperty]
    public partial string? WorkspaceBranchBanner { get; set; }

    [ObservableProperty]
    public partial bool IsWorktreeWorkspace { get; set; }

    [ObservableProperty]
    public partial bool IsRemoteWorkspace { get; set; }

    [ObservableProperty]
    public partial bool IsCloudWorkspace { get; set; }

    [ObservableProperty]
    public partial string? RemoteHostLabel { get; set; }

    [ObservableProperty]
    public partial AwExplorerTabKind ActiveTab { get; set; } = AwExplorerTabKind.Files;

    [ObservableProperty]
    public partial string? ActivePluginPanelId { get; set; }

    [ObservableProperty]
    public partial AwExplorerSearchMode SearchMode { get; set; } = AwExplorerSearchMode.Name;

    [ObservableProperty]
    public partial bool ShowGitStatus { get; set; } = true;

    [ObservableProperty]
    public partial bool ShowHiddenFiles { get; set; } = true;

    [ObservableProperty]
    public partial string FileFilterText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string? SelectedFilePath { get; set; }

    [ObservableProperty]
    public partial string SearchQuery { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SearchIncludeGlob { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SearchExcludeGlob { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SearchReplaceText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool ShowSearchFilters { get; set; }

    [ObservableProperty]
    public partial bool ShowSearchReplace { get; set; }

    [ObservableProperty]
    public partial bool SearchCaseSensitive { get; set; }

    [ObservableProperty]
    public partial bool SearchWholeWord { get; set; }

    [ObservableProperty]
    public partial bool SearchUseRegex { get; set; }

    [ObservableProperty]
    public partial bool IsSearching { get; set; }

    [ObservableProperty]
    public partial string? SearchError { get; set; }

    [ObservableProperty]
    public partial bool IsSearchTruncated { get; set; }

    [ObservableProperty]
    public partial bool CanUndoLastReplace { get; set; }

    [ObservableProperty]
    public partial string? LastReplaceSummary { get; set; }

    [ObservableProperty]
    public partial bool IsLoadingFiles { get; set; }

    [ObservableProperty]
    public partial bool IsLoadingGit { get; set; }

    [ObservableProperty]
    public partial bool ShowTunnelsTab { get; set; }

    [ObservableProperty]
    public partial double AvailableTabBarWidth { get; set; } = 360.0;

    [ObservableProperty]
    public partial string SessionWorkspaceFilter { get; set; } = "all";

    public ObservableCollection<string> AvailableSessionWorkspaces { get; } = [];

    public ObservableCollection<AwFileTreeNode> RootFiles { get; } = [];

    public ObservableCollection<AwFileTreeNode> NameSearchResults { get; } = [];

    public ObservableCollection<AwGitRepositoryGroup> GitRepositories { get; } = [];

    public ObservableCollection<AwSearchResultGroup> SearchResults { get; } = [];

    public ObservableCollection<AwTunnelRow> Tunnels { get; } = [];

    public ObservableCollection<AwPluginPanelTabDescriptor> PluginPanels { get; } = [];

    public List<string> SavedPluginOrder { get; private set; } = [];

    public AwRunConfigsState RunConfigs { get; }

    public AwSessionsPanelState Sessions { get; } = new();

    public AwCollabPanelState Collab { get; } = new();

    public AwSchedulesPanelState Schedules { get; } = new();

    public bool HasGitRepositories => GitRepositories.Count > 0;

    public bool HasMultipleGitRepositories => GitRepositories.Count > 1;

    /// <summary>Total dirty change count across all tracked repositories, shown on the Git tab icon.</summary>
    public int TotalGitChangeCount
    {
        get
        {
            var total = 0;
            foreach (var repo in GitRepositories)
            {
                total += repo.TotalChangeCount;
            }

            return total;
        }
    }

    /// <summary>
    /// True only when displaying a non-default git worktree or a remote/cloud workspace so the default local
    /// repository never shows a redundant branch banner above the project header.
    /// </summary>
    public bool ShouldShowWorkspaceBanner =>
        IsRemoteWorkspace || (IsWorktreeWorkspace && !string.IsNullOrWhiteSpace(WorkspaceBranchBanner));

    /// <summary>Human-readable project folder title displayed in the Files tab header row.</summary>
    public string ResolvedProjectName
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(ProjectName))
            {
                return ProjectName!;
            }

            var trimmed = ProjectPath.TrimEnd('/', '\\');
            if (trimmed.Length == 0)
            {
                return string.Empty;
            }

            var leaf = Path.GetFileName(trimmed);
            return string.IsNullOrWhiteSpace(leaf) ? trimmed : leaf;
        }
    }

    public void CollapseAllFolders()
    {
        CollapseRecursive(RootFiles);
        OnPropertyChanged(nameof(RootFiles));

        static void CollapseRecursive(IEnumerable<AwFileTreeNode> nodes)
        {
            foreach (var node in nodes)
            {
                if (node.IsDirectory)
                {
                    node.IsExpanded = false;
                    if (node.Children.Count > 0)
                    {
                        CollapseRecursive(node.Children);
                    }
                }
            }
        }
    }

    public void SelectBuiltInTab(AwExplorerTabKind tab)
    {
        ActiveTab = tab;
        if (tab != AwExplorerTabKind.Plugin)
        {
            ActivePluginPanelId = null;
        }
    }

    public void SelectPluginPanel(string panelId)
    {
        ActivePluginPanelId = panelId;
        ActiveTab = AwExplorerTabKind.Plugin;
    }

    public void SetSavedPluginOrder(IEnumerable<string> order)
    {
        SavedPluginOrder = order.Where(static s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.Ordinal).ToList();
        OnPropertyChanged(nameof(SavedPluginOrder));
    }

    /// <summary>Returns plugin tabs sorted according to <see cref="SavedPluginOrder"/> (#393).</summary>
    public IReadOnlyList<AwPluginPanelTabDescriptor> GetOrderedPluginPanels() =>
        AwPluginPanelOverflowPolicy.Sort(PluginPanels, static p => p.Id, SavedPluginOrder);

    /// <summary>Moves a visible plugin tab to <paramref name="targetIndex"/> and updates <see cref="SavedPluginOrder"/> (#393).</summary>
    public IReadOnlyList<string> MovePluginPanel(string panelId, int targetIndex)
    {
        var orderedIds = GetOrderedPluginPanels().Select(static p => p.Id).ToList();
        SavedPluginOrder = AwPluginPanelOverflowPolicy.MoveVisiblePanel(orderedIds, SavedPluginOrder, panelId, targetIndex);
        OnPropertyChanged(nameof(SavedPluginOrder));
        return SavedPluginOrder;
    }

    /// <summary>Splits ordered plugin tabs into inline-visible tabs and overflow-menu tabs based on width budget (#393).</summary>
    public (IReadOnlyList<AwPluginPanelTabDescriptor> Inline, IReadOnlyList<AwPluginPanelTabDescriptor> Overflow) SplitPluginPanels()
    {
        var ordered = GetOrderedPluginPanels();
        if (ordered.Count == 0)
        {
            return ([], []);
        }

        // Built-in visible tabs: Files, [Git], Sessions, Collab, Schedules, RunConfigs, [Tunnels]
        var builtInCount = 5 + (HasGitRepositories ? 1 : 0) + (ShowTunnelsTab || Tunnels.Count > 0 ? 1 : 0);
        var builtInCollapsedSum = builtInCount * 28.0;
        const double builtInMaxGain = 56.0;
        var collapsed = ordered.Select(static p => p.CollapsedWidth).ToArray();
        var gains = ordered.Select(static p => p.ExpandedGain).ToArray();

        var inlineCount = AwPluginPanelOverflowPolicy.ComputeInlinePluginCount(
            AvailableTabBarWidth,
            OuterChromeWidth,
            builtInCollapsedSum,
            builtInMaxGain,
            collapsed,
            gains,
            OverflowButtonReserve);

        if (inlineCount >= ordered.Count)
        {
            return (ordered, []);
        }

        return (ordered.Take(inlineCount).ToList(), ordered.Skip(inlineCount).ToList());
    }
}
