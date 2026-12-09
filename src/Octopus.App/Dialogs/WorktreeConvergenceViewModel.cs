using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.Activity;
using Octopus.App.Collab;
using Octopus.App.Files;
using Octopus.App.Localization;
using Octopus.App.Plugins;
using Octopus.App.Services;
using Octopus.App.Services.Workspaces;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Core.Usage;
using Octopus.Git;
using Octopus.Storage;
using TKCode.Arc;

namespace Octopus.App.Dialogs;

/// <summary>Batch, task, and telemetry metadata joined onto a local worktree candidate for fan-in acceptance.</summary>
public sealed record WorktreeCandidateMetadata(
    string? BatchId,
    string? BatchTitle,
    string? TaskId,
    string? SessionId,
    string? ModelId,
    CollabTaskStatus? TaskStatus,
    string? TaskOutcome,
    string? TaskSummary,
    long TotalTokens,
    double? CostUsd,
    string? CostCurrency,
    TimeSpan? ElapsedDuration,
    int ToolCalls,
    bool IsLiveTelemetry);

public sealed partial class ConvergenceFileRowViewModel : ObservableObject
{
    private readonly Action _onChanged;

    public ConvergenceFileRowViewModel(GitBranchDiffFile file, bool selected, Action onChanged)
    {
        File = file;
        _onChanged = onChanged;
        IsSelected = selected;
    }

    public GitBranchDiffFile File { get; }
    public string Path => File.Path;
    public string? OriginalPath => File.OriginalPath;
    public string StatsText => $"+{File.AddedLines} -{File.DeletedLines}";
    public string KindBadge => File.Kind switch
    {
        GitChangeKind.Added => "A",
        GitChangeKind.Deleted => "D",
        GitChangeKind.Renamed => "R",
        _ => "M",
    };

    [ObservableProperty] public partial bool IsSelected { get; set; }

    partial void OnIsSelectedChanged(bool value) => _onChanged();
}

public sealed partial class WorktreeConvergenceRowViewModel : ObservableObject
{
    private readonly Action _onDecisionChanged;

    public WorktreeConvergenceRowViewModel(
        WorktreeReviewSnapshot snapshot,
        Action onDecisionChanged,
        WorktreeCandidateMetadata? candidateMetadata = null)
    {
        Snapshot = snapshot;
        CandidateMetadata = candidateMetadata;
        _onDecisionChanged = onDecisionChanged;
        Decision = WorkspaceTriageDecision.Undecided;
    }

    public WorktreeReviewSnapshot Snapshot { get; }
    public WorktreeCandidateMetadata? CandidateMetadata { get; }
    public string WorkspaceId => Snapshot.Workspace.Id;
    public string Branch => Snapshot.Branch;
    public string BaseRef => Snapshot.BaseRef;
    public string AgentName => Snapshot.AgentName;
    public string TaskKey => Snapshot.Workspace.Task?.Key ?? "";
    public bool HasTask => !string.IsNullOrWhiteSpace(TaskKey);
    public bool HasUncommitted => Snapshot.UncommittedCount > 0;
    public string UncommittedText => PluginText.Get($"{Snapshot.UncommittedCount} 未提交", $"{Snapshot.UncommittedCount} uncommitted");

    public bool HasCollabTask => CandidateMetadata?.TaskStatus is not null;
    public bool HasBatch => !string.IsNullOrWhiteSpace(CandidateMetadata?.BatchId);
    public string? BatchId => CandidateMetadata?.BatchId;
    public string BatchBadgeText => string.IsNullOrWhiteSpace(CandidateMetadata?.BatchTitle)
        ? (CandidateMetadata?.BatchId ?? "")
        : CandidateMetadata!.BatchTitle!;
    public bool HasModelId => !string.IsNullOrWhiteSpace(CandidateMetadata?.ModelId);
    public string ModelIdText => CandidateMetadata?.ModelId ?? "";
    public string TaskStatusLabel => CandidateMetadata?.TaskStatus is { } st
        ? CollabMetricFormat.TaskStatusLabel(st)
        : "";
    public BadgeTone TaskStatusTone => CandidateMetadata?.TaskStatus is { } st
        ? CollabMetricFormat.TaskStatusTone(st)
        : BadgeTone.Neutral;
    public bool HasTaskOutcome => !string.IsNullOrWhiteSpace(CandidateMetadata?.TaskOutcome);
    public string TaskOutcomeText => CandidateMetadata?.TaskOutcome ?? "";
    public bool HasTaskSummary => !string.IsNullOrWhiteSpace(CandidateMetadata?.TaskSummary);
    public string FullTaskSummary => HasTaskSummary
        ? CandidateMetadata!.TaskSummary!
        : AppLangResources.Get(AppLangResourceKind.WorktreeConvergenceNoSummary);
    public string TaskSummaryPreview
    {
        get
        {
            var raw = CandidateMetadata?.TaskSummary?.Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (string.IsNullOrWhiteSpace(raw)) return "";
            const int max = 110;
            return raw.Length <= max ? raw : raw[..(max - 1)].TrimEnd() + "…";
        }
    }

    public string TokensText => CollabMetricFormat.FormatTokens(CandidateMetadata?.TotalTokens ?? 0);
    public string CostText => CollabMetricFormat.FormatCost(CandidateMetadata?.CostUsd, CandidateMetadata?.CostCurrency);
    public string DurationText => CollabMetricFormat.FormatDuration(CandidateMetadata?.ElapsedDuration);
    public string ToolCallsText => CandidateMetadata is { ToolCalls: > 0 }
        ? AppLangResources.Format(AppLangResourceKind.WorktreeConvergenceToolsFormat, CandidateMetadata.ToolCalls)
        : "";
    public string MetricsSummaryText => CandidateMetadata is null
        ? ""
        : CollabMetricFormat.FormatSummaryLine(
            CandidateMetadata.TotalTokens,
            CandidateMetadata.CostUsd,
            CandidateMetadata.CostCurrency,
            CandidateMetadata.ElapsedDuration,
            CandidateMetadata.ToolCalls);
    public bool HasTelemetryMetrics => !string.IsNullOrWhiteSpace(MetricsSummaryText);
    public bool HasCandidateDetails => HasCollabTask || HasTelemetryMetrics || HasTaskSummary;

    public string DiffStatsText => Snapshot.ChangedFileCount == 0
        ? PluginText.Get("无分支差异", "No branch diff")
        : PluginText.Get(
            $"{Snapshot.ChangedFileCount} 文件 +{Snapshot.AddedLines} -{Snapshot.DeletedLines}",
            $"{Snapshot.ChangedFileCount} file(s) +{Snapshot.AddedLines} -{Snapshot.DeletedLines}");

    public string ActivityLabel => Snapshot.Activity switch
    {
        ItemActivity.Working => PluginText.Get("● 运行中", "● Running"),
        ItemActivity.Waiting => PluginText.Get("⚠ 等待确认", "⚠ Waiting"),
        ItemActivity.Done => PluginText.Get("✓ 已完成", "✓ Done"),
        ItemActivity.Error => PluginText.Get("✕ 出错", "✕ Error"),
        _ => PluginText.Get("空闲", "Idle"),
    };

    public string LastActivityText => FormatRelative(Snapshot.LastActivityAt);

    [ObservableProperty] public partial WorkspaceTriageDecision Decision { get; set; }
    [ObservableProperty] public partial bool IsActiveSelection { get; set; }

    public bool IsKeep => Decision == WorkspaceTriageDecision.Keep;
    public bool IsDiscard => Decision == WorkspaceTriageDecision.Discard;
    public bool IsLater => Decision == WorkspaceTriageDecision.Later;

    [RelayCommand] private void MarkKeep() => Decision = Decision == WorkspaceTriageDecision.Keep ? WorkspaceTriageDecision.Undecided : WorkspaceTriageDecision.Keep;
    [RelayCommand] private void MarkDiscard() => Decision = Decision == WorkspaceTriageDecision.Discard ? WorkspaceTriageDecision.Undecided : WorkspaceTriageDecision.Discard;
    [RelayCommand] private void MarkLater() => Decision = Decision == WorkspaceTriageDecision.Later ? WorkspaceTriageDecision.Undecided : WorkspaceTriageDecision.Later;

    partial void OnDecisionChanged(WorkspaceTriageDecision value)
    {
        OnPropertyChanged(nameof(IsKeep));
        OnPropertyChanged(nameof(IsDiscard));
        OnPropertyChanged(nameof(IsLater));
        _onDecisionChanged();
    }

    private static string FormatRelative(DateTimeOffset? timestamp)
    {
        if (timestamp is null) return "—";
        var delta = DateTimeOffset.UtcNow - timestamp.Value.ToUniversalTime();
        if (delta.TotalMinutes < 1) return PluginText.Get("刚刚", "just now");
        if (delta.TotalMinutes < 60) return PluginText.Get($"{(int)delta.TotalMinutes} 分钟前", $"{(int)delta.TotalMinutes}m ago");
        if (delta.TotalHours < 24) return PluginText.Get($"{(int)delta.TotalHours} 小时前", $"{(int)delta.TotalHours}h ago");
        return PluginText.Get($"{(int)delta.TotalDays} 天前", $"{(int)delta.TotalDays}d ago");
    }
}

public sealed partial class WorktreeConvergenceViewModel : ObservableObject
{
    private readonly Project _project;
    private readonly IWorkspaceConvergenceService _convergence;
    private readonly IGitService _git;
    private readonly IDialogService? _dialogs;
    private readonly IItemOpener? _opener;
    private readonly Action<DiffTabRequest>? _openDiff;
    private readonly Action<string>? _switchToWorkspace;
    private readonly ICollabCoordinator? _collab;
    private readonly ISessionTelemetryService? _telemetry;
    private readonly ISessionStatsStore? _sessionStats;
    private readonly List<WorktreeConvergenceRowViewModel> _allRows = [];
    private readonly Dictionary<string, HashSet<string>> _selectedFilesByWorkspace = new(StringComparer.Ordinal);
    private readonly bool _ready;
    private bool _suppressTriageCallbacks;
    private int _preflightGeneration;
    private Task? _activeRefresh;

    public WorktreeConvergenceViewModel(
        Project project,
        IWorkspaceConvergenceService convergence,
        IGitService git,
        IDialogService? dialogs = null,
        IItemOpener? opener = null,
        Action<DiffTabRequest>? openDiff = null,
        Action<string>? switchToWorkspace = null,
        ICollabCoordinator? collab = null,
        ISessionTelemetryService? telemetry = null,
        ISessionStatsStore? sessionStats = null)
    {
        _project = project;
        _convergence = convergence;
        _git = git;
        _dialogs = dialogs;
        _opener = opener;
        _openDiff = openDiff;
        _switchToWorkspace = switchToWorkspace;
        _collab = collab;
        _telemetry = telemetry;
        _sessionStats = sessionStats;

        StrategyIndex = 0;
        IntegrationBranchName = $"converge/{DateTime.Now:MMdd-HHmm}";
        SelectedBatchFilter = "";
        _ready = true;
        _ = RefreshAsync();
    }

    public event EventHandler? StateChanged;

    public ObservableCollection<WorktreeConvergenceRowViewModel> Rows { get; } = [];
    public ObservableCollection<ConvergenceFileRowViewModel> ComparedFiles { get; } = [];
    public ObservableCollection<string> CompareAgainstChoices { get; } = [];
    public ObservableCollection<SelectOption> BatchFilterOptions { get; } = [];

    [ObservableProperty] public partial object? SelectedBatchFilter { get; set; }
    public bool HasBatches => BatchFilterOptions.Count > 1;
    public bool HasSelectedCandidateDetails => SelectedRow?.HasCandidateDetails == true;
    public bool CanPickWinner => Rows.Count > 1;

    [ObservableProperty] public partial bool IsLoading { get; set; }
    [ObservableProperty] public partial bool IsExecuting { get; set; }
    [ObservableProperty] public partial string TargetBranch { get; set; } = "main";
    [ObservableProperty] public partial int StrategyIndex { get; set; }
    [ObservableProperty] public partial string IntegrationBranchName { get; set; } = "";
    [ObservableProperty] public partial bool RebaseBeforeMerge { get; set; }
    [ObservableProperty] public partial bool RemoveMergedWorkspaces { get; set; } = true;
    [ObservableProperty] public partial bool ForceDeleteUnmergedBranches { get; set; }
    [ObservableProperty] public partial WorktreeConvergenceRowViewModel? SelectedRow { get; set; }
    [ObservableProperty] public partial string? CompareAgainstSelection { get; set; }
    [ObservableProperty] public partial ConvergencePreflightReport? Preflight { get; set; }
    [ObservableProperty] public partial string? StatusMessage { get; set; }
    [ObservableProperty] public partial string? ErrorMessage { get; set; }
    [ObservableProperty] public partial ConvergenceResult? LastResult { get; set; }
    [ObservableProperty] public partial string DiffPreviewText { get; set; } = "";

    public ConvergenceStrategy Strategy => StrategyIndex switch
    {
        1 => ConvergenceStrategy.CombineIntoBranch,
        2 => ConvergenceStrategy.CherryPickFiles,
        _ => ConvergenceStrategy.SequentialMerge,
    };

    public bool IsCombineStrategy => Strategy == ConvergenceStrategy.CombineIntoBranch;
    public bool IsCherryPickStrategy => Strategy == ConvergenceStrategy.CherryPickFiles;
    public bool ShowEmpty => !IsLoading && Rows.Count == 0;
    public bool HasSelectedRow => SelectedRow is not null;
    public bool HasStatusMessage => !string.IsNullOrWhiteSpace(StatusMessage);
    public bool HasErrorMessage => !string.IsNullOrWhiteSpace(ErrorMessage);
    public bool HasConflictResult => LastResult is { HasConflicts: true };
    public bool CanCompareWithAgent => SelectedRow is not null && FindCompareTargetRow() is not null && _opener is not null;
    public bool CanExecute => !IsLoading && !IsExecuting && Preflight is { CanProceed: true };

    public string KeepCountSummary
    {
        get
        {
            var keep = Rows.Count(r => r.IsKeep);
            var discard = Rows.Count(r => r.IsDiscard);
            var later = Rows.Count(r => r.IsLater);
            return PluginText.Get(
                $"保留 {keep} · 丢弃 {discard} · 稍后 {later}",
                $"Keep {keep} · Discard {discard} · Later {later}");
        }
    }

    public string PreflightCleanText => Preflight is null
        ? ""
        : Preflight.TargetBranchClean
            ? PluginText.Get($"✓ 目标分支 {Preflight.TargetBranch} 工作区干净", $"✓ Target branch '{Preflight.TargetBranch}' is clean")
            : PluginText.Get($"⚠ 目标分支 {Preflight.TargetBranch} 有 {Preflight.TargetUncommittedCount} 处未提交改动", $"⚠ Target '{Preflight.TargetBranch}' has {Preflight.TargetUncommittedCount} uncommitted change(s)");

    public string PreflightCleanupSummary
    {
        get
        {
            if (Preflight is null || (Preflight.WorktreesToRemove.Count == 0 && Preflight.BranchesToDelete.Count == 0 && Preflight.BranchesToPreserve.Count == 0))
            {
                return PluginText.Get("不会移除 worktree，也不会删除分支", "No worktrees will be removed and no branches deleted");
            }
            var parts = new List<string>();
            if (Preflight.WorktreesToRemove.Count > 0)
            {
                parts.Add(PluginText.Get(
                    $"移除 {Preflight.WorktreesToRemove.Count} 个 worktree",
                    $"remove {Preflight.WorktreesToRemove.Count} worktree(s)"));
            }
            if (Preflight.BranchesToDelete.Count > 0)
            {
                parts.Add(PluginText.Get(
                    $"删除 {Preflight.BranchesToDelete.Count} 个分支：{string.Join(", ", Preflight.BranchesToDelete)}",
                    $"delete {Preflight.BranchesToDelete.Count} branch(es): {string.Join(", ", Preflight.BranchesToDelete)}"));
            }
            if (Preflight.BranchesToPreserve.Count > 0)
            {
                parts.Add(PluginText.Get(
                    $"保留 {Preflight.BranchesToPreserve.Count} 个含未合并提交的分支：{string.Join(", ", Preflight.BranchesToPreserve)}",
                    $"keep {Preflight.BranchesToPreserve.Count} unmerged branch(es): {string.Join(", ", Preflight.BranchesToPreserve)}"));
            }
            return PluginText.Get($"将{string.Join("；", parts)}", $"Will {string.Join("; ", parts)}");
        }
    }

    public string PreflightWarningsText => Preflight is { Warnings.Count: > 0 }
        ? string.Join("\n", Preflight.Warnings.Select(w => $"⚠ {w}"))
        : "";
    public bool HasPreflightWarnings => !string.IsNullOrWhiteSpace(PreflightWarningsText);

    /// <summary>Force-delete only matters while the preflight found branches carrying commits the target does not have.</summary>
    public bool ShowForceDeleteOption => Preflight is { UnmergedBranches.Count: > 0 };

    public string PreflightBlockingText => Preflight?.BlockingReason ?? "";
    public bool HasPreflightBlocking => !string.IsNullOrWhiteSpace(PreflightBlockingText);

    public string ExecuteButtonText => Strategy switch
    {
        ConvergenceStrategy.CombineIntoBranch => PluginText.Get("合并到整合分支", "Combine into Branch"),
        ConvergenceStrategy.CherryPickFiles => PluginText.Get("应用勾选文件", "Apply Selected Files"),
        _ => PluginText.Get("执行收敛合并", "Converge & Merge"),
    };

    // Localized labels for AXAML
    public string LabelTargetBranch => PluginText.Get("目标分支", "Target branch");
    public string LabelStrategy => PluginText.Get("收敛策略", "Strategy");
    public string LabelStrategyMerge => PluginText.Get("逐个合并", "Sequential merge");
    public string LabelStrategyCombine => PluginText.Get("合并为一", "Combine into one");
    public string LabelStrategyCherryPick => PluginText.Get("只取部分文件", "Pick selected files");
    public string LabelIntegrationBranch => PluginText.Get("整合分支名", "Integration branch");
    public string LabelRebase => PluginText.Get("合并前先 Rebase 到最新目标分支", "Rebase onto latest target before merge");
    public string LabelRemoveMerged => PluginText.Get("合并完成后清理已合并 worktree 和分支", "Clean up merged worktrees & branches");
    public string LabelForceDeleteUnmerged => PluginText.Get("强制删除含未合并提交的分支（仅能通过记录的 tip 恢复）", "Force-delete branches with unmerged commits (recoverable only via the recorded tip)");
    public string LabelCompareAgainst => PluginText.Get("对比基准", "Compare vs");
    public string LabelAskAgentCompare => PluginText.Get("让智能体对比 A/B", "Ask Agent to Compare A/B");
    public string LabelAskAgentConflict => PluginText.Get("让智能体解决冲突", "Ask Agent to Resolve Conflict");
    public string LabelSwitchWorkspace => PluginText.Get("切到工作区", "Switch");
    public string LabelKeep => PluginText.Get("保留", "Keep");
    public string LabelDiscard => PluginText.Get("丢弃", "Discard");
    public string LabelLater => PluginText.Get("稍后", "Later");
    public string LabelEmpty => PluginText.Get("当前项目暂无并行分支 worktree。", "No parallel branch worktrees in this project.");

    [RelayCommand]
    public Task RefreshAsync()
    {
        if (_activeRefresh is { IsCompleted: false } existing)
        {
            return existing;
        }
        var task = RefreshCoreAsync();
        _activeRefresh = task;
        return task;
    }

    private async Task RefreshCoreAsync()
    {
        if (IsLoading) return;
        IsLoading = true;
        ErrorMessage = null;
        try
        {
            var previousDecisions = _allRows.ToDictionary(r => r.WorkspaceId, r => r.Decision, StringComparer.Ordinal);
            var previousSelectedId = SelectedRow?.WorkspaceId;
            var previousBatchFilter = SelectedBatchFilter as string ?? "";

            TargetBranch = await _convergence.ResolveDefaultTargetBranchAsync(_project);
            var snapshots = await _convergence.InspectProjectAsync(_project, TargetBranch);
            var metadataByWorkspace = BuildCandidateMetadata(snapshots);

            _allRows.Clear();
            foreach (var snap in snapshots)
            {
                var meta = metadataByWorkspace.GetValueOrDefault(snap.Workspace.Id);
                var row = new WorktreeConvergenceRowViewModel(snap, OnTriageChanged, meta);
                if (previousDecisions.TryGetValue(row.WorkspaceId, out var prev))
                {
                    row.Decision = prev;
                }
                if (!_selectedFilesByWorkspace.ContainsKey(row.WorkspaceId))
                {
                    _selectedFilesByWorkspace[row.WorkspaceId] = new HashSet<string>(
                        snap.DiffSummary.Files.Select(f => f.Path),
                        StringComparer.Ordinal);
                }
                _allRows.Add(row);
            }

            RebuildBatchFilterOptions(previousBatchFilter);
            ApplyBatchFilter(previousSelectedId);

            RebuildCompareChoices();
            await LoadComparedFilesAsync();
            await RefreshPreflightAsync();
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
        finally
        {
            IsLoading = false;
            NotifyDerived();
        }
    }

    [RelayCommand]
    private void SelectRow(WorktreeConvergenceRowViewModel? row)
    {
        if (row is null) return;
        SelectedRow = row;
    }

    [RelayCommand]
    private void SwitchToRowWorkspace(WorktreeConvergenceRowViewModel? row)
    {
        if (row is null) return;
        _switchToWorkspace?.Invoke(row.WorkspaceId);
    }

    [RelayCommand]
    public void PickWinner(WorktreeConvergenceRowViewModel? winner)
    {
        if (winner is null) return;
        _suppressTriageCallbacks = true;
        try
        {
            var batchId = winner.BatchId;
            foreach (var row in Rows)
            {
                if (ReferenceEquals(row, winner))
                {
                    row.Decision = WorkspaceTriageDecision.Keep;
                }
                else if (string.IsNullOrWhiteSpace(batchId)
                    || string.Equals(row.BatchId, batchId, StringComparison.Ordinal))
                {
                    row.Decision = WorkspaceTriageDecision.Discard;
                }
            }
        }
        finally
        {
            _suppressTriageCallbacks = false;
        }
        OnTriageChanged();
    }

    [RelayCommand]
    private async Task PreviewFileAsync(ConvergenceFileRowViewModel? fileRow)
    {
        if (fileRow is null || SelectedRow is null) return;
        var (baseRef, headRef, useThreeDot) = ResolveCompareRefs();
        var diff = await _git.GetRefFileDiffAsync(_project.Path, baseRef, headRef, fileRow.Path, fileRow.OriginalPath, useThreeDot);
        if (diff is null || diff.Lines.Count == 0)
        {
            DiffPreviewText = PluginText.Get("(无文本差异或为二进制文件)", "(No text diff or binary file)");
            return;
        }

        DiffPreviewText = string.Join('\n', diff.Lines.Take(120).Select(l => l.Kind switch
        {
            GitDiffLineKind.Added => "+ " + l.Text,
            GitDiffLineKind.Removed => "- " + l.Text,
            GitDiffLineKind.Hunk => l.Text,
            _ => "  " + l.Text,
        }));
    }

    [RelayCommand]
    private void OpenFileDiff(ConvergenceFileRowViewModel? fileRow)
    {
        if (fileRow is null || SelectedRow is null || _openDiff is null) return;
        var (baseRef, headRef, useThreeDot) = ResolveCompareRefs();
        var request = DiffTabRequest.ForBranchCompare(_project.Path, baseRef, headRef, fileRow.Path, fileRow.OriginalPath, useThreeDot);
        _openDiff(request);
    }

    [RelayCommand]
    private async Task AskAgentCompareAsync()
    {
        if (_opener is null || SelectedRow is null) return;
        var other = FindCompareTargetRow();
        if (other is null) return;
        var direct = await _convergence.CompareBranchesAsync(_project.Path, SelectedRow.Branch, other.Branch);
        var prompt = _convergence.BuildAgentComparisonPrompt(SelectedRow.Snapshot, other.Snapshot, direct);
        _opener.OpenDefaultAgent(workspaceId: null, new AgentLaunchOptions { Prompt = prompt });
        StatusMessage = PluginText.Get(
            $"已将 {SelectedRow.Branch} 与 {other.Branch} 的对比评审交给智能体。",
            $"Sent comparison of '{SelectedRow.Branch}' vs '{other.Branch}' to an agent tab.");
    }

    [RelayCommand]
    private void AskAgentResolveConflict()
    {
        if (_opener is null || LastResult is not { HasConflicts: true }) return;
        var prompt = _convergence.BuildConflictResolutionPrompt(
            TargetBranch,
            LastResult.ConflictingBranch ?? "",
            LastResult.ConflictedPaths);
        _opener.OpenDefaultAgent(workspaceId: null, new AgentLaunchOptions { Prompt = prompt });
        StatusMessage = PluginText.Get("已打开智能体协助解决合并冲突。", "Opened an agent tab to help resolve the merge conflicts.");
    }

    public async Task<ConvergenceResult?> ExecuteConvergenceAsync()
    {
        if (IsExecuting) return null;
        await RefreshPreflightAsync();
        if (Preflight is not { CanProceed: true })
        {
            ErrorMessage = Preflight?.BlockingReason;
            return null;
        }

        // Secondary confirmation listing every worktree/branch that will be merged or deleted.
        if (_dialogs is not null)
        {
            var keepBranches = Rows.Where(r => r.IsKeep).Select(r => r.Branch).ToList();
            var worktreeLabels = Preflight.WorktreesToRemove
                .Select(p => Rows.FirstOrDefault(r => string.Equals(r.Snapshot.Workspace.Path, p, StringComparison.Ordinal))?.Branch ?? p)
                .ToList();
            var worktreeLines = worktreeLabels.Count > 0
                ? PluginText.Get(
                    $"将移除的 worktree ({worktreeLabels.Count})：\n• {string.Join("\n• ", worktreeLabels)}",
                    $"Worktrees to remove ({worktreeLabels.Count}):\n• {string.Join("\n• ", worktreeLabels)}")
                : "";
            var deleteLines = Preflight.BranchesToDelete.Count > 0
                ? PluginText.Get(
                    $"\n\n将删除的分支 ({Preflight.BranchesToDelete.Count})：\n• {string.Join("\n• ", Preflight.BranchesToDelete)}",
                    $"\n\nBranches to delete ({Preflight.BranchesToDelete.Count}):\n• {string.Join("\n• ", Preflight.BranchesToDelete)}")
                : "";
            var keepLines = keepBranches.Count > 0
                ? PluginText.Get(
                    $"将按「{ExecuteButtonText}」收敛到 {Preflight.TargetBranch}：\n• {string.Join("\n• ", keepBranches)}",
                    $"Will converge into '{Preflight.TargetBranch}' ({ExecuteButtonText}):\n• {string.Join("\n• ", keepBranches)}")
                : PluginText.Get("仅清理选定丢弃的工作区。", "Only cleaning up discarded worktrees.");

            var unmergedLines = Preflight.UnmergedBranches is { Count: > 0 } unmerged
                ? ForceDeleteUnmergedBranches
                    ? PluginText.Get(
                        $"\n\n⚠ 以下分支含未合并提交，将被强制删除且不可恢复 ({unmerged.Count})：\n• {string.Join("\n• ", unmerged)}",
                        $"\n\n⚠ These branches hold unmerged commits and will be FORCE-deleted unrecoverably ({unmerged.Count}):\n• {string.Join("\n• ", unmerged)}")
                    : PluginText.Get(
                        $"\n\n以下分支含未合并提交，worktree 会被移除但分支保留 ({unmerged.Count})：\n• {string.Join("\n• ", unmerged)}",
                        $"\n\nThese branches hold unmerged commits; worktrees are removed but the branches kept ({unmerged.Count}):\n• {string.Join("\n• ", unmerged)}")
                : "";

            var confirmed = await _dialogs.ConfirmAsync(
                PluginText.Get("确认收敛与清理", "Confirm Worktree Convergence"),
                keepLines + worktreeLines + deleteLines + unmergedLines,
                ExecuteButtonText,
                isDanger: Preflight.WorktreesToRemove.Count > 0);
            if (!confirmed) return null;
        }

        IsExecuting = true;
        ErrorMessage = null;
        StatusMessage = null;
        try
        {
            var result = await _convergence.ExecuteAsync(BuildRequest());
            LastResult = result;
            if (result.Succeeded)
            {
                StatusMessage = result.Summary;
                await RefreshAsync();
            }
            else
            {
                ErrorMessage = result.Error ?? result.Summary;
            }
            return result;
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
            return null;
        }
        finally
        {
            IsExecuting = false;
            NotifyDerived();
        }
    }

    public ConvergenceRequest BuildRequest()
    {
        var keepIds = Rows.Where(r => r.IsKeep).Select(r => r.WorkspaceId).ToList();
        var discardIds = Rows.Where(r => r.IsDiscard).Select(r => r.WorkspaceId).ToList();
        var selectedFiles = _selectedFilesByWorkspace.ToDictionary(
            kv => kv.Key,
            kv => (IReadOnlyList<string>)kv.Value.ToList(),
            StringComparer.Ordinal);

        return new ConvergenceRequest(
            _project,
            TargetBranch,
            Strategy,
            RebaseBeforeMerge,
            keepIds,
            discardIds,
            RemoveMergedWorkspaces,
            IntegrationBranchName,
            selectedFiles,
            ForceDeleteUnmergedBranches);
    }

    partial void OnSelectedRowChanged(WorktreeConvergenceRowViewModel? value)
    {
        foreach (var row in Rows)
        {
            row.IsActiveSelection = ReferenceEquals(row, value);
        }
        RebuildCompareChoices();
        _ = LoadComparedFilesAsync();
        NotifyDerived();
    }

    partial void OnCompareAgainstSelectionChanged(string? value)
    {
        if (!_ready) return;
        _ = LoadComparedFilesAsync();
        NotifyDerived();
    }

    partial void OnStrategyIndexChanged(int value)
    {
        if (!_ready) return;
        NotifyDerived();
        _ = RefreshPreflightAsync();
    }

    partial void OnTargetBranchChanged(string value)
    {
        if (!_ready) return;
        _ = RefreshPreflightAsync();
    }

    partial void OnIntegrationBranchNameChanged(string value)
    {
        if (!_ready) return;
        _ = RefreshPreflightAsync();
    }

    partial void OnRemoveMergedWorkspacesChanged(bool value)
    {
        if (!_ready) return;
        _ = RefreshPreflightAsync();
    }

    partial void OnForceDeleteUnmergedBranchesChanged(bool value)
    {
        if (!_ready) return;
        _ = RefreshPreflightAsync();
    }

    partial void OnSelectedBatchFilterChanged(object? value)
    {
        if (!_ready) return;
        ApplyBatchFilter(SelectedRow?.WorkspaceId);
        RebuildCompareChoices();
        _ = LoadComparedFilesAsync();
        _ = RefreshPreflightAsync();
        NotifyDerived();
    }

    private void OnTriageChanged()
    {
        if (_suppressTriageCallbacks) return;
        NotifyDerived();
        _ = RefreshPreflightAsync();
    }

    private Dictionary<string, WorktreeCandidateMetadata> BuildCandidateMetadata(IReadOnlyList<WorktreeReviewSnapshot> snapshots)
    {
        var result = new Dictionary<string, WorktreeCandidateMetadata>(StringComparer.Ordinal);
        if (snapshots.Count == 0) return result;

        var diag = _collab?.GetProjectDiagnosticsSnapshot(_project.Id);
        var batchTitleById = new Dictionary<string, string>(StringComparer.Ordinal);
        if (diag is not null)
        {
            foreach (var batch in diag.Batches)
            {
                batchTitleById[batch.BatchId] = batch.Title;
            }
        }

        // First match each local worktree to its most recent CollabTaskDiagnostic and session id.
        var matchedPairs = new List<(WorktreeReviewSnapshot Snap, CollabTaskDiagnostic? Task, string? SessionId, string? LaunchModel)>(snapshots.Count);
        var sessionIdsToQuery = new HashSet<string>(StringComparer.Ordinal);
        foreach (var snap in snapshots)
        {
            var wsItems = _project.Items
                .Where(i => string.Equals(i.WorkspaceId, snap.Workspace.Id, StringComparison.Ordinal))
                .ToList();
            var wsItemIds = new HashSet<string>(wsItems.Select(i => i.Id), StringComparer.Ordinal);

            CollabTaskDiagnostic? task = null;
            if (diag is not null)
            {
                task = diag.Tasks
                    .Where(t =>
                        string.Equals(t.WorkspaceId, snap.Workspace.Id, StringComparison.Ordinal)
                        || (!string.IsNullOrWhiteSpace(t.WorktreeBranch) && string.Equals(t.WorktreeBranch, snap.Branch, StringComparison.Ordinal))
                        || wsItemIds.Contains(t.TargetItemId))
                    .OrderByDescending(t => t.CreatedAt)
                    .FirstOrDefault();
            }

            var sessionId = task?.TargetItemId ?? wsItems.FirstOrDefault()?.Id;
            var launchModel = wsItems
                .FirstOrDefault(i => string.Equals(i.Id, sessionId, StringComparison.Ordinal))?.Launch?.Model
                ?? wsItems.FirstOrDefault()?.Launch?.Model;
            if (!string.IsNullOrWhiteSpace(sessionId))
            {
                sessionIdsToQuery.Add(sessionId);
            }
            matchedPairs.Add((snap, task, sessionId, launchModel));
        }

        var statsBySession = _sessionStats is not null && sessionIdsToQuery.Count > 0
            ? _sessionStats.GetBySessionIds(sessionIdsToQuery)
            : new Dictionary<string, SessionStatsRecord>(StringComparer.Ordinal);

        foreach (var (snap, task, sessionId, launchModel) in matchedPairs)
        {
            var live = task?.Telemetry ?? (sessionId is not null ? _telemetry?.Get(sessionId) : null);
            var stats = sessionId is not null ? statsBySession.GetValueOrDefault(sessionId) : null;

            if (task is null && live is null && stats is null) continue;

            var totalTokens = Math.Max(live?.TotalTokens ?? 0, stats?.TotalTokens ?? 0);
            var costUsd = live?.CostAmount ?? stats?.EstimatedCostUsd;
            var costCurrency = live?.CostCurrency ?? (stats?.EstimatedCostUsd.HasValue == true ? "USD" : null);
            var toolCalls = stats?.TotalToolCalls ?? 0;

            TimeSpan? elapsed = null;
            if (stats is { DurationMs: > 0 })
            {
                elapsed = TimeSpan.FromMilliseconds(stats.DurationMs);
            }
            else if (task is not null)
            {
                elapsed = task.ElapsedDuration;
            }
            else if (live is { LastTurnDurationSeconds: > 0 })
            {
                elapsed = TimeSpan.FromSeconds(live.LastTurnDurationSeconds);
            }

            var modelId = !string.IsNullOrWhiteSpace(live?.ModelId)
                ? live.ModelId
                : !string.IsNullOrWhiteSpace(stats?.Model)
                    ? stats.Model
                    : launchModel;

            var batchId = task?.BatchId;
            var batchTitle = batchId is not null ? batchTitleById.GetValueOrDefault(batchId) : null;

            result[snap.Workspace.Id] = new WorktreeCandidateMetadata(
                BatchId: batchId,
                BatchTitle: batchTitle,
                TaskId: task?.TaskId,
                SessionId: sessionId,
                ModelId: modelId,
                TaskStatus: task?.Status,
                TaskOutcome: task?.Outcome,
                TaskSummary: task?.Summary,
                TotalTokens: totalTokens,
                CostUsd: costUsd,
                CostCurrency: costCurrency,
                ElapsedDuration: elapsed,
                ToolCalls: toolCalls,
                IsLiveTelemetry: live is not null);
        }

        return result;
    }

    private void RebuildBatchFilterOptions(string previousBatchFilter)
    {
        BatchFilterOptions.Clear();
        BatchFilterOptions.Add(new SelectOption("", AppLangResources.Get(AppLangResourceKind.WorktreeConvergenceAllWorktrees)));

        var seenBatches = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in _allRows)
        {
            if (row.BatchId is not { Length: > 0 } bid || !seenBatches.Add(bid)) continue;
            var count = _allRows.Count(r => string.Equals(r.BatchId, bid, StringComparison.Ordinal));
            var label = $"{row.BatchBadgeText} ({count})";
            BatchFilterOptions.Add(new SelectOption(bid, label));
        }

        SelectedBatchFilter = seenBatches.Contains(previousBatchFilter) ? previousBatchFilter : "";
    }

    private void ApplyBatchFilter(string? preferredWorkspaceId)
    {
        var filterBatchId = SelectedBatchFilter as string ?? "";
        Rows.Clear();
        foreach (var row in _allRows)
        {
            if (!string.IsNullOrWhiteSpace(filterBatchId)
                && !string.Equals(row.BatchId, filterBatchId, StringComparison.Ordinal))
            {
                continue;
            }
            Rows.Add(row);
        }

        SelectedRow = (preferredWorkspaceId is not null ? Rows.FirstOrDefault(r => r.WorkspaceId == preferredWorkspaceId) : null)
            ?? Rows.FirstOrDefault();
    }

    private void RebuildCompareChoices()
    {
        CompareAgainstChoices.Clear();
        var baseChoice = PluginText.Get($"基准 ({TargetBranch})", $"Base ({TargetBranch})");
        CompareAgainstChoices.Add(baseChoice);
        foreach (var row in Rows)
        {
            if (SelectedRow is not null && row.WorkspaceId == SelectedRow.WorkspaceId) continue;
            CompareAgainstChoices.Add(row.Branch);
        }
        CompareAgainstSelection = baseChoice;
    }

    private WorktreeConvergenceRowViewModel? FindCompareTargetRow()
    {
        if (string.IsNullOrWhiteSpace(CompareAgainstSelection)) return null;
        return Rows.FirstOrDefault(r => string.Equals(r.Branch, CompareAgainstSelection, StringComparison.Ordinal));
    }

    private (string BaseRef, string HeadRef, bool UseThreeDot) ResolveCompareRefs()
    {
        if (SelectedRow is null) return (TargetBranch, TargetBranch, true);
        var other = FindCompareTargetRow();
        return other is not null
            ? (other.Branch, SelectedRow.Branch, false)
            : (SelectedRow.BaseRef, SelectedRow.Branch, true);
    }

    private async Task LoadComparedFilesAsync()
    {
        ComparedFiles.Clear();
        DiffPreviewText = "";
        if (SelectedRow is null) return;

        var (baseRef, headRef, useThreeDot) = ResolveCompareRefs();
        var summary = useThreeDot && string.Equals(baseRef, SelectedRow.BaseRef, StringComparison.Ordinal)
            ? SelectedRow.Snapshot.DiffSummary
            : await _git.GetBranchDiffSummaryAsync(_project.Path, baseRef, headRef, useThreeDot);

        if (summary is null) return;

        var selectedSet = _selectedFilesByWorkspace.TryGetValue(SelectedRow.WorkspaceId, out var set)
            ? set
            : (_selectedFilesByWorkspace[SelectedRow.WorkspaceId] = new HashSet<string>(StringComparer.Ordinal));

        foreach (var file in summary.Files)
        {
            var isChecked = selectedSet.Contains(file.Path);
            ConvergenceFileRowViewModel? fileVm = null;
            fileVm = new ConvergenceFileRowViewModel(file, isChecked, () =>
            {
                if (fileVm is null) return;
                if (fileVm.IsSelected) selectedSet.Add(fileVm.Path);
                else selectedSet.Remove(fileVm.Path);
                _ = RefreshPreflightAsync();
            });
            ComparedFiles.Add(fileVm);
        }

        if (ComparedFiles.Count > 0)
        {
            await PreviewFileAsync(ComparedFiles[0]);
        }
    }

    private async Task RefreshPreflightAsync()
    {
        // Generation guard: overlapping refreshes (target/strategy edits) resolve out of order — only the
        // newest report may land, or a stale preflight could green-light a run with newer parameters.
        var generation = ++_preflightGeneration;
        try
        {
            var report = await _convergence.EvaluatePreflightAsync(BuildRequest());
            if (generation != _preflightGeneration) return;
            Preflight = report;
        }
        catch (Exception ex)
        {
            if (generation == _preflightGeneration) ErrorMessage = ex.Message;
        }
        NotifyDerived();
    }

    private void NotifyDerived()
    {
        OnPropertyChanged(nameof(Strategy));
        OnPropertyChanged(nameof(IsCombineStrategy));
        OnPropertyChanged(nameof(IsCherryPickStrategy));
        OnPropertyChanged(nameof(ShowEmpty));
        OnPropertyChanged(nameof(HasSelectedRow));
        OnPropertyChanged(nameof(HasSelectedCandidateDetails));
        OnPropertyChanged(nameof(HasBatches));
        OnPropertyChanged(nameof(CanPickWinner));
        OnPropertyChanged(nameof(HasStatusMessage));
        OnPropertyChanged(nameof(HasErrorMessage));
        OnPropertyChanged(nameof(HasConflictResult));
        OnPropertyChanged(nameof(CanCompareWithAgent));
        OnPropertyChanged(nameof(CanExecute));
        OnPropertyChanged(nameof(KeepCountSummary));
        OnPropertyChanged(nameof(PreflightCleanText));
        OnPropertyChanged(nameof(PreflightCleanupSummary));
        OnPropertyChanged(nameof(PreflightWarningsText));
        OnPropertyChanged(nameof(HasPreflightWarnings));
        OnPropertyChanged(nameof(ShowForceDeleteOption));
        OnPropertyChanged(nameof(PreflightBlockingText));
        OnPropertyChanged(nameof(HasPreflightBlocking));
        OnPropertyChanged(nameof(ExecuteButtonText));
        StateChanged?.Invoke(this, EventArgs.Empty);
    }
}
