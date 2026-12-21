using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using AwA.Arc;
using AwAUI.UI;
using CommunityToolkit.Mvvm.ComponentModel;
using Octopus.Acp.Protocol;
using Octopus.App.Collab;
using Octopus.App.Common;
using Octopus.App.Localization;
using Octopus.Core.Common;
using Octopus.Core.Settings;
using StreamMark.AwAUI;

namespace Octopus.App.AgentGui;

/// <summary>
/// Markup-friendly wrapper around <see cref="AwSmoothCollapse"/> accepting <see cref="NodeList"/> <see cref="Children"/>
/// so <c>.awaui</c> components can wrap collapsible subtrees naturally while delegating height/opacity animation to
/// <see cref="AwSmoothCollapse"/>.
/// </summary>
public sealed class AwCollapsibleSection : Component
{
    public bool IsExpanded { get; set; }

    public bool LazyMount { get; set; } = true;

    public TimeSpan Duration { get; set; } = AwSmoothCollapse.DefaultDuration;

    public string? Class { get; set; }

    public string? Style { get; set; }

    public string? DataSlot { get; set; }

    public NodeList Children { get; set; } = new();

    protected override bool PropsEqual(Component other) => false;

    protected override void AdoptProps(Component other)
    {
        var next = (AwCollapsibleSection)other;
        IsExpanded = next.IsExpanded;
        LazyMount = next.LazyMount;
        Duration = next.Duration;
        Class = next.Class;
        Style = next.Style;
        DataSlot = next.DataSlot;
        Children = next.Children;
    }

    protected override Node Build()
    {
        var content = Children.Count switch
        {
            0 => null,
            1 => Children[0],
            _ => BuildColumnWrapper(),
        };

        return new AwSmoothCollapse
        {
            IsExpanded = IsExpanded,
            LazyMount = LazyMount,
            Duration = Duration,
            Class = Class,
            Style = Style,
            DataSlot = DataSlot,
            Child = content,
        };
    }

    private Div BuildColumnWrapper()
    {
        var div = new Div { Style = "display:flex;flex-direction:column;width:100%;" };
        foreach (var child in Children)
        {
            div.Children.Add(child);
        }

        return div;
    }
}

/// <summary>One file modified, created, or deleted by tool calls during an AgentGui session (#51).</summary>
public sealed record AwImpactedFileItem(
    string Path,
    string FileName,
    string DirectoryPath,
    string Status,
    int Added,
    int Removed,
    string? DiffOriginal = null,
    string? DiffModified = null)
{
    public bool IsCreated => string.Equals(Status, "A", StringComparison.OrdinalIgnoreCase);

    public bool IsDeleted => string.Equals(Status, "D", StringComparison.OrdinalIgnoreCase);

    public bool IsModified => !IsCreated && !IsDeleted;

    public bool HasDirectoryPath => !string.IsNullOrWhiteSpace(DirectoryPath);

    public bool HasDiffContent => DiffOriginal is not null || DiffModified is not null;

    public string AddedText => Added > 0 ? $"+{Added}" : string.Empty;

    public string RemovedText => Removed > 0 ? $"-{Removed}" : string.Empty;
}

/// <summary>One MCP server attachment reported for the active AgentGui session (#333).</summary>
public sealed record AwSessionMcpItem(
    string Name,
    string Transport,
    string State,
    string? Reason = null)
{
    public bool IsLoaded => string.Equals(State, "loaded", StringComparison.OrdinalIgnoreCase);

    public bool IsFailed => string.Equals(State, "failed", StringComparison.OrdinalIgnoreCase);

    public bool IsSkipped => !IsLoaded && !IsFailed;
}

/// <summary>One past session row displayed in the AgentGui header session history popover (#213).</summary>
public sealed record AwSessionHistoryEntry(
    string SessionId,
    string Title,
    string? Model = null,
    int? MessageCount = null,
    string? UpdatedAtText = null,
    string? Cwd = null,
    bool IsCurrent = false,
    string? WorkspaceLabel = null,
    DateTimeOffset? UpdatedAt = null,
    string? ProjectPath = null)
{
    public string EffectiveWorkspaceLabel =>
        !string.IsNullOrWhiteSpace(WorkspaceLabel)
            ? WorkspaceLabel
            : (!string.IsNullOrWhiteSpace(Cwd)
                ? Path.GetFileName(Cwd.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
                : string.Empty);
}

/// <summary>1:1 AwAUI model mirroring <c>Octopus.App.AgentGui.BackgroundActivity</c> (commit 314d7392).</summary>
public sealed record AwBackgroundActivityItem(
    string Id,
    string? Name,
    string? Description,
    string? State,
    string? Summary)
{
    public bool IsCompleted => State is "completed";

    public bool IsFailed => State is "failed";

    public bool IsStopped => State is "stopped";

    public bool IsSettled => IsCompleted || IsFailed || IsStopped;

    public bool IsRunning => !IsSettled;

    public bool IsMuted => IsCompleted || IsStopped;

    public bool HasTitleAndDetail =>
        !string.IsNullOrWhiteSpace(Name)
        && !string.Equals(Name, Detail, StringComparison.Ordinal);

    public string Label => AppLangResources.Get(State switch
    {
        "completed" => AppLangResourceKind.AgentGuiToolDone,
        "failed" => AppLangResourceKind.AgentGuiToolFailed,
        "stopped" => AppLangResourceKind.AgentGuiClaudeAsyncStopped,
        _ => AppLangResourceKind.AgentGuiToolRunning,
    });

    public string Detail =>
        Summary ?? Description ?? Name ?? AppLangResources.Get(AppLangResourceKind.AgentGuiClaudeAsyncTask);

    public static void Apply(ObservableCollection<AwBackgroundActivityItem> items, AcpAsyncTaskEvent update)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(update);

        var old = items.FirstOrDefault(item => string.Equals(item.Id, update.Id, StringComparison.Ordinal));
        if (old is null && update.Name is null && update.Description is null)
        {
            return;
        }

        var next = new AwBackgroundActivityItem(
            update.Id,
            update.Name ?? old?.Name,
            update.Description ?? old?.Description,
            update.State ?? old?.State,
            update.Summary ?? old?.Summary);

        if (old is not null)
        {
            items.Remove(old);
        }

        items.Insert(0, next);
        // Keep the latest settled task record until the next task arrives without accumulating unbounded history.
        for (var i = items.Count - 1; i > 0; i--)
        {
            if (items[i].State is "completed" or "failed" or "stopped")
            {
                items.RemoveAt(i);
            }
        }
    }
}

public sealed record AwSubagentActivityItem(
    string Id,
    string Name,
    string AgentId,
    string StatusText,
    bool IsRunning,
    string? DurationText = null,
    ObservableCollection<string>? TraceLines = null,
    DateTimeOffset? StartedAt = null,
    DateTimeOffset? CompletedAt = null)
{
    private static readonly ObservableCollection<string> EmptyTraceLines = [];

    public ObservableCollection<string> EffectiveTraceLines => TraceLines ?? EmptyTraceLines;

    public bool HasTraceLines => TraceLines is { Count: > 0 };

    public string EffectiveDurationText
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(DurationText))
            {
                return DurationText;
            }

            if (StartedAt is { } start)
            {
                var end = CompletedAt ?? DateTimeOffset.UtcNow;
                var elapsed = end - start;
                if (elapsed < TimeSpan.Zero)
                {
                    elapsed = TimeSpan.Zero;
                }

                if (elapsed.TotalMinutes >= 1.0)
                {
                    return string.Create(CultureInfo.InvariantCulture, $"{(int)elapsed.TotalMinutes}m {elapsed.Seconds}s");
                }

                return string.Create(CultureInfo.InvariantCulture, $"{elapsed.TotalSeconds:0.0}s");
            }

            return string.Empty;
        }
    }
}

/// <summary>
/// Permission or approval request bubbled up from a child collab session into the parent AgentGui tab.
/// </summary>
public sealed record AwBubbledApprovalItem(
    string Id,
    string ChildSessionId,
    string ChildAgentName,
    string Title,
    string? Detail = null,
    Action? OnApprove = null,
    Action? OnDeny = null,
    string? ChildAgentId = null)
{
    public bool HasDetail => !string.IsNullOrWhiteSpace(Detail);
}

public sealed record AwBackgroundShellItem(
    string Id,
    string Command,
    string StatusText,
    bool IsRunning,
    bool IsFailed = false);

public sealed record AwCollabActivityItem(
    string Id,
    string Label,
    string AgentId,
    string StatusText,
    bool IsRunning,
    bool IsWaiting = false);

public sealed record AwWorkflowTaskItem(
    string Id,
    string DisplayId,
    string DisplayTitle,
    string Status,
    string? ActiveForm = null,
    string? Owner = null,
    string? BlockedByText = null)
{
    public bool IsInProgress => string.Equals(Status, "in_progress", StringComparison.OrdinalIgnoreCase);

    public bool IsCompleted => string.Equals(Status, "completed", StringComparison.OrdinalIgnoreCase);

    public bool IsFailed => string.Equals(Status, "failed", StringComparison.OrdinalIgnoreCase);

    public bool IsPending => !IsInProgress && !IsCompleted && !IsFailed;

    public bool HasDisplayTitle => !string.IsNullOrWhiteSpace(DisplayTitle);

    public bool HasDisplayId => !string.IsNullOrWhiteSpace(DisplayId);

    public bool HasActiveForm => !string.IsNullOrWhiteSpace(ActiveForm);

    public bool HasOwner => !string.IsNullOrWhiteSpace(Owner);

    public bool HasBlockedBy => !string.IsNullOrWhiteSpace(BlockedByText);
}

/// <summary>
/// Unified docked ActivityTray state (commit 314d7392): combines subagents, background shells,
/// background async tasks (with muted settled state, failed highlight, per-item dismiss, and clear-all),
/// collab sessions, and workflow tasks above the composer.
/// </summary>
public sealed partial class AwActivityTrayState : ObservableObject
{
    [ObservableProperty]
    private bool _isExpanded;

    [ObservableProperty]
    private string? _selectedSubagentId;

    public AwSubagentActivityItem? SelectedSubagent =>
        string.IsNullOrWhiteSpace(SelectedSubagentId)
            ? null
            : Subagents.FirstOrDefault(s => string.Equals(s.Id, SelectedSubagentId, StringComparison.Ordinal));

    partial void OnSelectedSubagentIdChanged(string? value)
    {
        OnPropertyChanged(nameof(SelectedSubagent));
    }

    public ObservableCollection<AwSubagentActivityItem> Subagents { get; } = [];

    public ObservableCollection<AwBackgroundShellItem> BackgroundShells { get; } = [];

    public ObservableCollection<AwBackgroundActivityItem> BackgroundActivities { get; } = [];

    public ObservableCollection<AwCollabActivityItem> CollabSessions { get; } = [];

    public ObservableCollection<AwWorkflowTaskItem> WorkflowTasks { get; } = [];

    public bool HasSubagents => Subagents.Count > 0;

    public bool HasBackgroundShells => BackgroundShells.Count > 0;

    public bool HasBackgroundActivities => BackgroundActivities.Count > 0;

    public bool HasCollabSessions => CollabSessions.Count > 0;

    public bool HasWorkflowTasks => WorkflowTasks.Count > 0;

    public bool IsOnlyWorkflowTasks =>
        HasWorkflowTasks
        && !HasSubagents
        && !HasBackgroundShells
        && !HasBackgroundActivities
        && !HasCollabSessions;

    public bool IsAllWorkflowTasksCompleted =>
        HasWorkflowTasks
        && WorkflowCompletedCount == WorkflowTasks.Count
        && !HasFailed;

    public string ActiveWorkflowTaskTitle =>
        WorkflowTasks.FirstOrDefault(static t => t.IsInProgress)?.DisplayTitle ?? string.Empty;

    public bool ShowCollapsedActiveTaskPreview =>
        IsOnlyWorkflowTasks
        && !IsExpanded
        && !string.IsNullOrWhiteSpace(ActiveWorkflowTaskTitle);

    public bool ShowHeaderSummary =>
        !IsOnlyWorkflowTasks && !string.IsNullOrEmpty(SummaryText);

    public bool HasAny =>
        HasSubagents
        || HasBackgroundShells
        || HasBackgroundActivities
        || HasCollabSessions
        || HasWorkflowTasks;

    public int RunningBackgroundCount => BackgroundActivities.Count(static a => a.IsRunning);

    public int FailedBackgroundCount => BackgroundActivities.Count(static a => a.IsFailed);

    public int WorkflowCompletedCount => WorkflowTasks.Count(static t => t.IsCompleted);

    public int WorkflowTotalCount => WorkflowTasks.Count;

    public double WorkflowProgressFraction =>
        WorkflowTasks.Count > 0 ? Math.Clamp((double)WorkflowCompletedCount / WorkflowTasks.Count, 0.0, 1.0) : 0.0;

    public string WorkflowProgressBadgeText =>
        WorkflowTasks.Count > 0
            ? $"{WorkflowCompletedCount.ToString(CultureInfo.InvariantCulture)}/{WorkflowTasks.Count.ToString(CultureInfo.InvariantCulture)}"
            : string.Empty;

    public bool HasRunning =>
        Subagents.Any(static s => s.IsRunning)
        || BackgroundShells.Any(static s => s.IsRunning)
        || BackgroundActivities.Any(static a => a.IsRunning)
        || CollabSessions.Any(static c => c.IsRunning)
        || WorkflowTasks.Any(static t => t.IsInProgress);

    public bool HasFailed =>
        BackgroundShells.Any(static s => s.IsFailed)
        || BackgroundActivities.Any(static a => a.IsFailed)
        || WorkflowTasks.Any(static t => t.IsFailed);

    /// <summary>True when items remain visible in settled/completed state without any running or failed tasks.</summary>
    public bool IsMuted => HasAny && !HasRunning && !HasFailed;

    public string Title
    {
        get
        {
            var categories = 0;
            if (HasSubagents) categories++;
            if (HasBackgroundShells) categories++;
            if (HasBackgroundActivities) categories++;
            if (HasCollabSessions) categories++;
            if (HasWorkflowTasks) categories++;

            if (categories > 1)
            {
                return AppLangResources.Get(AppLangResourceKind.AgentGuiActivityTrayTitleMixed);
            }

            if (HasBackgroundActivities)
            {
                return AppLangResources.Get(AppLangResourceKind.AgentGuiActivityTrayTitleBackgroundTasks);
            }

            if (HasSubagents)
            {
                return AppLangResources.Get(AppLangResourceKind.AgentGuiActivityTrayTitleSubagents);
            }

            if (HasBackgroundShells)
            {
                return AppLangResources.Get(AppLangResourceKind.AgentGuiActivityTrayTitleShells);
            }

            if (HasCollabSessions)
            {
                return AppLangResources.Get(AppLangResourceKind.AgentGuiActivityTrayTitleCollab);
            }

            return AppLangResources.Get(AppLangResourceKind.AgentGuiActivityTrayTitleTasks);
        }
    }

    public string SummaryText
    {
        get
        {
            var parts = new List<string>(5);
            if (HasBackgroundActivities)
            {
                if (RunningBackgroundCount > 0)
                {
                    parts.Add(AppLangResources.Format(AppLangResourceKind.AgentGuiActivityTrayBgTasksRunningSummary, RunningBackgroundCount));
                }
                else if (FailedBackgroundCount > 0)
                {
                    parts.Add(AppLangResources.Format(AppLangResourceKind.AgentGuiActivityTrayBgTasksFailedSummary, FailedBackgroundCount));
                }
                else
                {
                    parts.Add(AppLangResources.Format(AppLangResourceKind.AgentGuiActivityTrayBgTasksCountSummary, BackgroundActivities.Count));
                }
            }

            if (HasSubagents)
            {
                parts.Add(AppLangResources.Format(AppLangResourceKind.AgentGuiActivityTraySubagentsSummary, Subagents.Count));
            }

            if (HasBackgroundShells)
            {
                var runningShells = BackgroundShells.Count(static s => s.IsRunning);
                parts.Add(runningShells > 0
                    ? AppLangResources.Format(AppLangResourceKind.AgentGuiActivityTrayShellsRunningSummary, runningShells)
                    : AppLangResources.Format(AppLangResourceKind.AgentGuiActivityTrayShellsCountSummary, BackgroundShells.Count));
            }

            if (HasWorkflowTasks)
            {
                var done = WorkflowTasks.Count(static t => t.IsCompleted);
                parts.Add(AppLangResources.Format(AppLangResourceKind.AgentGuiActivityTrayTasksSummary, done, WorkflowTasks.Count));
            }

            if (HasCollabSessions)
            {
                var runningCollab = CollabSessions.Count(static c => c.IsRunning);
                parts.Add(runningCollab > 0
                    ? AppLangResources.Format(AppLangResourceKind.AgentGuiActivityTrayCollabRunningSummary, runningCollab)
                    : AppLangResources.Format(AppLangResourceKind.AgentGuiActivityTrayCollabCountSummary, CollabSessions.Count));
            }

            return string.Join(" · ", parts);
        }
    }

    public void UpsertBackgroundActivity(AwBackgroundActivityItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        var existing = BackgroundActivities.FirstOrDefault(x => string.Equals(x.Id, item.Id, StringComparison.Ordinal));
        if (existing is not null)
        {
            var index = BackgroundActivities.IndexOf(existing);
            BackgroundActivities[index] = item;
        }
        else
        {
            BackgroundActivities.Insert(0, item);
        }

        NotifyDerivedChanged();
    }

    public void ApplyAsyncTask(AcpAsyncTaskEvent update)
    {
        AwBackgroundActivityItem.Apply(BackgroundActivities, update);
        NotifyDerivedChanged();
    }

    public bool DismissBackgroundActivity(string id)
    {
        var existing = BackgroundActivities.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.Ordinal));
        if (existing is null)
        {
            return false;
        }

        BackgroundActivities.Remove(existing);
        NotifyDerivedChanged();
        return true;
    }

    public void ClearBackgroundActivities()
    {
        if (BackgroundActivities.Count == 0)
        {
            return;
        }

        BackgroundActivities.Clear();
        NotifyDerivedChanged();
    }

    public void NotifyDerivedChanged()
    {
        OnPropertyChanged(nameof(HasAny));
        OnPropertyChanged(nameof(HasRunning));
        OnPropertyChanged(nameof(HasFailed));
        OnPropertyChanged(nameof(IsMuted));
        OnPropertyChanged(nameof(HasBackgroundActivities));
        OnPropertyChanged(nameof(HasSubagents));
        OnPropertyChanged(nameof(SelectedSubagent));
        OnPropertyChanged(nameof(HasWorkflowTasks));
        OnPropertyChanged(nameof(IsOnlyWorkflowTasks));
        OnPropertyChanged(nameof(IsAllWorkflowTasksCompleted));
        OnPropertyChanged(nameof(ActiveWorkflowTaskTitle));
        OnPropertyChanged(nameof(ShowCollapsedActiveTaskPreview));
        OnPropertyChanged(nameof(ShowHeaderSummary));
        OnPropertyChanged(nameof(WorkflowCompletedCount));
        OnPropertyChanged(nameof(WorkflowTotalCount));
        OnPropertyChanged(nameof(WorkflowProgressFraction));
        OnPropertyChanged(nameof(WorkflowProgressBadgeText));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(SummaryText));
    }
}

public enum AwTimelineItemKind
{
    User,
    Assistant,
    Approval,
    System,
    Error,
    Interrupted,
}

public enum AwApprovalKind
{
    None,
    Plan,
    ToolPermission,
    UserInput,
    UrlAuth,
}

public enum AwDiffLineKind
{
    Context,
    Add,
    Remove,
}

public sealed record AwDiffLine(AwDiffLineKind Kind, string Text);

public sealed partial class AwToolCallStep : ObservableObject
{
    public required string Id { get; init; }

    [ObservableProperty]
    private string _title = string.Empty;

    [ObservableProperty]
    private string _target = string.Empty;

    [ObservableProperty]
    private string _status = "running";

    [ObservableProperty]
    private bool _isExpanded;

    [ObservableProperty]
    private string _commandPreview = string.Empty;

    [ObservableProperty]
    private string _terminalOutput = string.Empty;

    [ObservableProperty]
    private string _stderrOutput = string.Empty;

    [ObservableProperty]
    private bool _showStderr;

    [ObservableProperty]
    private string? _diffFilePath;

    [ObservableProperty]
    private string? _diffOriginal;

    [ObservableProperty]
    private string? _diffModified;

    [ObservableProperty]
    private string _durationText = string.Empty;

    [ObservableProperty]
    private int? _exitCode;

    [ObservableProperty]
    private string? _fullOutputFilePath;

    public ObservableCollection<AwDiffLine> DiffLines { get; } = [];

    public bool IsRunning => string.Equals(Status, "running", StringComparison.OrdinalIgnoreCase);

    public bool IsFailed => string.Equals(Status, "failed", StringComparison.OrdinalIgnoreCase);

    public bool IsDone => string.Equals(Status, "done", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Status, "completed", StringComparison.OrdinalIgnoreCase);

    public bool HasTerminalOutput => !string.IsNullOrEmpty(TerminalOutput);

    public bool HasStderrOutput => !string.IsNullOrEmpty(StderrOutput);

    public bool HasExitCode => ExitCode.HasValue;

    public string ExitCodeText => ExitCode.HasValue ? $"exit {ExitCode.Value}" : string.Empty;

    public int OutputLineCount
    {
        get
        {
            if (string.IsNullOrEmpty(TerminalOutput))
            {
                return 0;
            }

            var lines = 1;
            foreach (var ch in TerminalOutput)
            {
                if (ch == '\n')
                {
                    lines++;
                }
            }

            return lines;
        }
    }

    public bool HasOutputLineCount => OutputLineCount > 0;

    public string OutputLineCountText => OutputLineCount == 1 ? "1 line" : $"{OutputLineCount} lines";

    public bool CanOpenScriptPreview =>
        !string.IsNullOrWhiteSpace(CommandPreview)
        && (CommandPreview.Length > 100 || CommandPreview.Contains('\n'));

    public bool HasFullOutputFile => !string.IsNullOrWhiteSpace(FullOutputFilePath);

    partial void OnFullOutputFilePathChanged(string? value)
    {
        OnPropertyChanged(nameof(HasFullOutputFile));
        OnPropertyChanged(nameof(HasDetails));
    }

    public bool HasDetails =>
        !string.IsNullOrWhiteSpace(CommandPreview)
        || HasTerminalOutput
        || HasStderrOutput
        || HasDiff
        || HasFullOutputFile;

    public string CopyableOutput =>
        HasTerminalOutput
            ? TerminalOutput
            : (HasStderrOutput ? StderrOutput : CommandPreview);

    public bool HasDiff =>
        DiffLines.Count > 0
        || (DiffOriginal is not null && DiffModified is not null);

    public int AddedLineCount => DiffLines.Count(static l => l.Kind == AwDiffLineKind.Add);

    public int RemovedLineCount => DiffLines.Count(static l => l.Kind == AwDiffLineKind.Remove);

    public bool HasDiffStats => AddedLineCount > 0 || RemovedLineCount > 0;

    public string AddedStatsText => AddedLineCount > 0 ? $"+{AddedLineCount}" : string.Empty;

    public string RemovedStatsText => RemovedLineCount > 0 ? $"-{RemovedLineCount}" : string.Empty;

    public string StatusLabel => AppLangResources.Get(Status.ToLowerInvariant() switch
    {
        "done" or "completed" => AppLangResourceKind.AgentGuiToolDone,
        "failed" => AppLangResourceKind.AgentGuiToolFailed,
        _ => AppLangResourceKind.AgentGuiToolRunning,
    });
}

public sealed partial class AwApprovalQuestionState : ObservableObject
{
    public required string Id { get; init; }

    public required string Prompt { get; init; }

    public bool MultiSelect { get; init; }

    public bool AllowFreeText { get; init; } = true;

    public ObservableCollection<AwChoiceItem> Options { get; } = [];

    public ObservableCollection<string> SelectedOptionIds { get; } = [];

    [ObservableProperty]
    private string _freeTextAnswer = string.Empty;

    public bool HasOptions => Options.Count > 0;

    public bool IsOptionSelected(string optionId) =>
        SelectedOptionIds.Any(id => string.Equals(id, optionId, StringComparison.Ordinal));

    public void ToggleOption(string optionId)
    {
        if (string.IsNullOrWhiteSpace(optionId))
        {
            return;
        }

        if (MultiSelect)
        {
            var existingIdx = -1;
            for (var i = 0; i < SelectedOptionIds.Count; i++)
            {
                if (string.Equals(SelectedOptionIds[i], optionId, StringComparison.Ordinal))
                {
                    existingIdx = i;
                    break;
                }
            }

            if (existingIdx >= 0)
            {
                SelectedOptionIds.RemoveAt(existingIdx);
            }
            else
            {
                SelectedOptionIds.Add(optionId);
            }
        }
        else
        {
            SelectedOptionIds.Clear();
            SelectedOptionIds.Add(optionId);
        }

        OnPropertyChanged(nameof(SelectedOptionIds));
    }

    public IReadOnlyList<string> BuildAnswers()
    {
        var answers = new List<string>(SelectedOptionIds.Count + 1);
        foreach (var id in SelectedOptionIds)
        {
            if (!string.IsNullOrWhiteSpace(id))
            {
                answers.Add(id);
            }
        }

        var trimmedFreeText = FreeTextAnswer?.Trim() ?? string.Empty;
        if (trimmedFreeText.Length > 0 && !answers.Contains(trimmedFreeText, StringComparer.Ordinal))
        {
            answers.Add(trimmedFreeText);
        }

        return answers;
    }

    public string BuildDisplaySummary()
    {
        var labels = new List<string>(SelectedOptionIds.Count + 1);
        foreach (var id in SelectedOptionIds)
        {
            var opt = Options.FirstOrDefault(o => string.Equals(o.Id, id, StringComparison.Ordinal));
            labels.Add(opt is not null && !string.IsNullOrWhiteSpace(opt.Label) ? opt.Label : id);
        }

        var trimmedFreeText = FreeTextAnswer?.Trim() ?? string.Empty;
        if (trimmedFreeText.Length > 0 && !labels.Any(l => string.Equals(l, trimmedFreeText, StringComparison.Ordinal)))
        {
            labels.Add(trimmedFreeText);
        }

        return string.Join(", ", labels);
    }
}

public sealed partial class AwApprovalCardState : ObservableObject
{
    public required string Id { get; init; }

    public AwApprovalKind Kind { get; init; }

    [ObservableProperty]
    private string _title = string.Empty;

    [ObservableProperty]
    private string _description = string.Empty;

    [ObservableProperty]
    private string _toolName = string.Empty;

    [ObservableProperty]
    private string _toolArguments = string.Empty;

    [ObservableProperty]
    private string _url = string.Empty;

    [ObservableProperty]
    private string _questionPrompt = string.Empty;

    [ObservableProperty]
    private string _selectedOption = string.Empty;

    [ObservableProperty]
    private string _freeTextAnswer = string.Empty;

    [ObservableProperty]
    private bool _supportsApproveAlways = true;

    [ObservableProperty]
    private bool _isRevisionFeedbackOpen;

    [ObservableProperty]
    private string _revisionFeedbackText = string.Empty;

    [ObservableProperty]
    private bool _isResolved;

    [ObservableProperty]
    private string _resolutionText = string.Empty;

    public ObservableCollection<string> PlanSteps { get; } = [];

    public ObservableCollection<string> QuestionOptions { get; } = [];

    public ObservableCollection<AwApprovalQuestionState> Questions { get; } = [];

    public Action<AwApprovalCardState>? OnApprove { get; set; }

    public Action<AwApprovalCardState>? OnApproveAlways { get; set; }

    public Action<AwApprovalCardState>? OnReject { get; set; }

    public Action<AwApprovalCardState, string>? OnSubmitAnswer { get; set; }

    public Action<AwApprovalCardState, IReadOnlyDictionary<string, IReadOnlyList<string>>>? OnSubmitAnswers { get; set; }

    public Action<AwApprovalCardState, string>? OnRequestRevisions { get; set; }
}

public sealed record AwMentionSegment(string Text, bool IsMention);

/// <summary>
/// Splits plain message text into normal text and highlighted <c>@mention</c> runs (NativeAOT-safe, zero regex).
/// </summary>
public static class AwMentionHighlighter
{
    public static IReadOnlyList<AwMentionSegment> Parse(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        var segments = new List<AwMentionSegment>();
        var cursor = 0;
        var length = text.Length;

        while (cursor < length)
        {
            var at = text.IndexOf('@', cursor);
            if (at < 0)
            {
                segments.Add(new AwMentionSegment(text[cursor..], false));
                break;
            }

            var validStart = at == 0 || char.IsWhiteSpace(text[at - 1]) || text[at - 1] is '(' or '[' or '{' or ',' or ':';
            if (!validStart || at + 1 >= length || !IsMentionChar(text[at + 1]))
            {
                segments.Add(new AwMentionSegment(text[cursor..(at + 1)], false));
                cursor = at + 1;
                continue;
            }

            if (at > cursor)
            {
                segments.Add(new AwMentionSegment(text[cursor..at], false));
            }

            var end = at + 1;
            while (end < length && IsMentionChar(text[end]))
            {
                end++;
            }

            segments.Add(new AwMentionSegment(text[at..end], true));
            cursor = end;
        }

        return segments;
    }

    private static bool IsMentionChar(char ch) =>
        char.IsLetterOrDigit(ch) || ch is '_' or '-' or '.' or '/' or ':';
}

/// <summary>
/// Resolves local file paths in timeline messages using <see cref="FilePathDetector"/> (PR #379)
/// and produces localized <see cref="ArcMenuItem"/> actions when <paramref name="localPathActionsEnabled"/> is true.
/// </summary>
public static class AwTimelinePathContextHelper
{
    public static IReadOnlyList<ArcMenuItem> BuildContextMenuItems(
        string? messageText,
        string? workingDirectory,
        bool localPathActionsEnabled,
        Action<string>? onCopyText = null,
        Action<FilePathReference>? onCopyPath = null,
        Action<FilePathReference>? onRevealPath = null,
        Action<FilePathReference>? onOpenPath = null,
        Func<string, bool>? pathExists = null)
    {
        var items = new List<ArcMenuItem>(5);

        if (!string.IsNullOrEmpty(messageText))
        {
            items.Add(new ArcMenuItem(
                Id: "copy-message",
                Label: AppLangResources.Get(AppLangResourceKind.TextMenuCopy),
                Icon: ArcIcons.Copy,
                OnClick: () => onCopyText?.Invoke(messageText)));
        }

        if (!localPathActionsEnabled)
        {
            return items;
        }

        var detected = FilePathDetector.FindFirst(
            messageText,
            workingDirectory,
            pathExists ?? (static p => File.Exists(p) || Directory.Exists(p)));

        if (detected is null)
        {
            return items;
        }

        if (items.Count > 0)
        {
            items.Add(new ArcMenuItem(Id: "sep-path", Label: string.Empty, IsSeparator: true));
        }

        var pathLabel = detected.Line is { } line
            ? $"{detected.Token}"
            : detected.Token;

        items.Add(new ArcMenuItem(
            Id: "copy-path",
            Label: $"{AppLangResources.Get(AppLangResourceKind.ExplorerCopyPath)} ({pathLabel})",
            Icon: ArcIcons.Copy,
            OnClick: () => onCopyPath?.Invoke(detected)));

        items.Add(new ArcMenuItem(
            Id: "reveal-path",
            Label: AppLangResources.Get(AppLangResourceKind.ExplorerReveal),
            Icon: ArcIcons.FolderOpen,
            OnClick: () => onRevealPath?.Invoke(detected)));

        items.Add(new ArcMenuItem(
            Id: "open-path",
            Label: AppLangResources.Get(AppLangResourceKind.ExplorerOpenSourceFile),
            Icon: ArcIcons.FileCode,
            OnClick: () => onOpenPath?.Invoke(detected)));

        return items;
    }
}

public sealed partial class AwTimelineMessageItem : ObservableObject
{
    public required string Id { get; init; }

    public AwTimelineItemKind Kind { get; init; }

    [ObservableProperty]
    private string _authorName = string.Empty;

    [ObservableProperty]
    private string _agentId = string.Empty;

    [ObservableProperty]
    private string _timestampText = string.Empty;

    [ObservableProperty]
    private string _text = string.Empty;

    [ObservableProperty]
    private string _markdownText = string.Empty;

    [ObservableProperty]
    private MarkdownStream? _markdownStream;

    [ObservableProperty]
    private bool _isStreaming;

    [ObservableProperty]
    private string _thinkingText = string.Empty;

    [ObservableProperty]
    private bool _isThinkingExpanded;

    [ObservableProperty]
    private bool _isWorkGroupExpanded;

    [ObservableProperty]
    private string _liveStatusText = string.Empty;

    [ObservableProperty]
    private string _liveElapsedText = string.Empty;

    [ObservableProperty]
    private bool _isCollapsedUserTurn = true;

    [ObservableProperty]
    private AwApprovalCardState? _approval;

    [ObservableProperty]
    private string? _compactionNotice;

    [ObservableProperty]
    private string? _sessionNotice;

    [ObservableProperty]
    private string? _beforeTurnCursorId;

    [ObservableProperty]
    private bool _isBeingEdited;

    public ObservableCollection<AwAttachmentChip> Attachments { get; } = [];

    public ObservableCollection<AwToolCallStep> ToolCalls { get; } = [];

    public bool HasCompactionNotice => !string.IsNullOrWhiteSpace(CompactionNotice);

    public bool HasSessionNotice => !string.IsNullOrWhiteSpace(SessionNotice);

    partial void OnCompactionNoticeChanged(string? value)
    {
        OnPropertyChanged(nameof(HasCompactionNotice));
    }

    partial void OnSessionNoticeChanged(string? value)
    {
        OnPropertyChanged(nameof(HasSessionNotice));
    }

    public bool HasThinking => !string.IsNullOrWhiteSpace(ThinkingText);

    public bool HasToolCalls => ToolCalls.Count > 0;

    public bool HasWorkCluster => HasThinking || HasToolCalls;

    public int TotalWorkSteps => ToolCalls.Count + (HasThinking ? 1 : 0);

    public int FailedWorkSteps => ToolCalls.Count(static t => t.IsFailed);

    public bool HasFailedWorkSteps => FailedWorkSteps > 0;

    public bool IsEffectiveWorkGroupExpanded =>
        IsWorkGroupExpanded
        || IsThinkingExpanded
        || ToolCalls.Any(static t => t.IsExpanded);

    public string WorkGroupHeaderTitle
    {
        get
        {
            var isZh = AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
            if (IsStreaming && ToolCalls.Any(static t => t.IsRunning))
            {
                return isZh ? "工作区" : "Workspace";
            }

            return isZh ? $"已完成 {TotalWorkSteps} 步" : $"Completed {TotalWorkSteps} steps";
        }
    }

    public string WorkGroupHeaderCounts
    {
        get
        {
            var isZh = AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
            var parts = new List<string>(6);
            foreach (var grp in ToolCalls.GroupBy(static t => NormalizeWorkGroupLabel(t), StringComparer.OrdinalIgnoreCase))
            {
                parts.Add($"{grp.Key} {grp.Count()}");
            }

            if (HasThinking)
            {
                parts.Add(isZh ? "思考 1" : "Thought 1");
            }

            return parts.Count > 0 ? "· " + string.Join(" · ", parts) : string.Empty;
        }
    }

    private static string NormalizeWorkGroupLabel(AwToolCallStep step)
    {
        var raw = step.Title?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(raw))
        {
            if (step.HasDiff)
            {
                return "Edit";
            }

            return !string.IsNullOrWhiteSpace(step.CommandPreview) ? "Bash" : "Tool";
        }

        // Collapse raw shell command strings or file-path titles into concise category verbs
        // so the work-group summary stays compact (matching Avalonia's WorkGroupViewModel).
        if (raw.StartsWith("File ", StringComparison.OrdinalIgnoreCase))
        {
            return step.HasDiff ? "Edit" : "File";
        }

        if (raw.Contains('\n') || raw.Contains("&&", StringComparison.Ordinal) || raw.Contains('|') || raw.Contains('/'))
        {
            if (step.HasDiff)
            {
                return "Edit";
            }

            return !string.IsNullOrWhiteSpace(step.CommandPreview) || raw.Contains(' ') ? "Bash" : "File";
        }

        if (raw.Length > 26 && raw.Contains(' '))
        {
            return step.HasDiff ? "Edit" : "Bash";
        }

        return raw;
    }

    public string WorkGroupFailedText
    {
        get
        {
            if (FailedWorkSteps <= 0)
            {
                return string.Empty;
            }

            var isZh = AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
            return isZh ? $"· {FailedWorkSteps} 项失败" : $"· {FailedWorkSteps} failed";
        }
    }

    public string EffectiveLiveStatusText
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(LiveStatusText))
            {
                return LiveStatusText;
            }

            return AppLangResources.Get(AppLangResourceKind.AgentGuiStatusThinking);
        }
    }

    public bool HasAttachments => Attachments.Count > 0;

    public bool CanCollapseUserTurn
    {
        get
        {
            if (Kind != AwTimelineItemKind.User)
            {
                return false;
            }

            var visible = VisibleUserText;
            if (visible.Length > 420)
            {
                return true;
            }

            var newlines = 0;
            foreach (var ch in visible)
            {
                if (ch == '\n' && ++newlines >= 8)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// User-visible prompt text with injected internal context wrappers (e.g. <c>&lt;octopus-edited-context&gt;</c>
    /// and <c>&lt;octopus-mentions&gt;</c>) stripped, matching Avalonia <c>UserMessageItem.VisibleText</c>.
    /// </summary>
    public string VisibleUserText => StripInternalPromptWrappers(Text);

    public string EffectiveSearchableText =>
        !string.IsNullOrEmpty(Text) ? VisibleUserText : MarkdownText;

    public static string StripInternalPromptWrappers(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return string.Empty;
        }

        var text = raw;
        text = StripTagBlock(text, "<octopus-edited-context>", "</octopus-edited-context>");
        text = StripTagBlock(text, "<session_handoff>", "</session_handoff>");
        text = StripTagBlock(text, "<octopus-mentions>", "</octopus-mentions>");
        text = text.Trim();
        return string.IsNullOrEmpty(text) ? raw.Trim() : text;
    }

    public static string BuildCollapsedUserPreview(string visible)
    {
        if (string.IsNullOrEmpty(visible))
        {
            return string.Empty;
        }

        const int maxLines = 8;
        const int maxChars = 420;
        var limit = Math.Min(visible.Length, maxChars);
        var lineCount = 0;
        var cut = limit;
        for (var i = 0; i < limit; i++)
        {
            if (visible[i] == '\n')
            {
                lineCount++;
                if (lineCount >= maxLines)
                {
                    cut = i;
                    break;
                }
            }
        }

        return cut < visible.Length ? visible[..cut].TrimEnd() + "…" : visible;
    }

    private static string StripTagBlock(string input, string openTag, string closeTag)
    {
        var current = input;
        while (true)
        {
            var start = current.IndexOf(openTag, StringComparison.OrdinalIgnoreCase);
            if (start < 0)
            {
                break;
            }

            var end = current.IndexOf(closeTag, start + openTag.Length, StringComparison.OrdinalIgnoreCase);
            if (end < 0)
            {
                break;
            }

            current = current[..start] + current[(end + closeTag.Length)..];
        }

        return current;
    }
}

public sealed record AwAttachmentChip(
    string Id,
    string Label,
    string? FullPath = null,
    bool IsImage = false,
    string? ThumbnailTooltip = null,
    bool CanRemove = true)
{
    public bool HasThumbnail =>
        IsImage
        && !string.IsNullOrWhiteSpace(FullPath)
        && AwAgentGuiStyles.TryLoadAttachmentImage(FullPath) is not null;

    public bool ShowPlainChip => !HasThumbnail;

    public string Tooltip => ThumbnailTooltip ?? FullPath ?? Label;
}

public sealed record AwChoiceItem(
    string Id,
    string Label,
    string? Description = null,
    string? Meta = null,
    string? ModelIconKey = null,
    bool IsSelected = false,
    bool IsDanger = false,
    bool IsCustomAgent = false)
{
    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);

    public bool HasMeta => !string.IsNullOrWhiteSpace(Meta);
}

public sealed partial class AwCustomConfigOption : ObservableObject
{
    public required string Id { get; init; }

    public required string Name { get; init; }

    public string? Description { get; init; }

    public bool IsBoolean { get; init; }

    public bool IsSelect => !IsBoolean;

    [ObservableProperty]
    private bool _boolValue;

    [ObservableProperty]
    private string _selectedChoiceId = string.Empty;

    public ObservableCollection<AwChoiceItem> Choices { get; } = [];

    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);
}

public enum AwMentionPickerMode
{
    None,
    Mention,
    SlashCommand,
}

public enum AwMentionCategory
{
    None,
    Sessions,
    Agents,
    Files,
    Devices,
    Plugins,
    Commands,
}

public sealed record AwMentionRow(
    string Id,
    string Title,
    string InsertText,
    AwMentionCategory Category,
    string? Subtitle = null,
    string? BadgeText = null,
    string? AgentId = null,
    string? FileIconKey = null,
    bool IsCategoryEntry = false,
    bool IsRunning = false);

public sealed partial class AwMentionPickerState : ObservableObject
{
    [ObservableProperty]
    private AwMentionPickerMode _mode = AwMentionPickerMode.None;

    [ObservableProperty]
    private AwMentionCategory _activeCategory = AwMentionCategory.None;

    [ObservableProperty]
    private string _query = string.Empty;

    [ObservableProperty]
    private int _selectedIndex;

    public ObservableCollection<AwMentionRow> AllItems { get; } = [];

    public bool IsOpen => Mode != AwMentionPickerMode.None;

    public bool IsInCategory => ActiveCategory != AwMentionCategory.None;

    public int SelectedMentionIndex
    {
        get => Mode == AwMentionPickerMode.Mention ? SelectedIndex : 0;
        set
        {
            if (Mode == AwMentionPickerMode.Mention)
            {
                SelectedIndex = value;
            }
        }
    }

    public int SelectedSlashIndex
    {
        get => Mode == AwMentionPickerMode.SlashCommand ? SelectedIndex : 0;
        set
        {
            if (Mode == AwMentionPickerMode.SlashCommand)
            {
                SelectedIndex = value;
            }
        }
    }

    partial void OnSelectedIndexChanged(int value)
    {
        OnPropertyChanged(nameof(SelectedMentionIndex));
        OnPropertyChanged(nameof(SelectedSlashIndex));
    }

    public bool MoveSelection(int delta)
    {
        var rows = FilteredRows;
        if (rows.Count == 0)
        {
            SelectedIndex = 0;
            return false;
        }

        var next = SelectedIndex + delta;
        if (next < 0)
        {
            next = rows.Count - 1;
        }
        else if (next >= rows.Count)
        {
            next = 0;
        }

        SelectedIndex = next;
        return true;
    }

    public AwMentionRow? GetSelectedRow()
    {
        var rows = FilteredRows;
        if (rows.Count == 0)
        {
            return null;
        }

        var idx = Math.Clamp(SelectedIndex, 0, rows.Count - 1);
        return rows[idx];
    }

    public IReadOnlyList<AwMentionRow> FilteredRows
    {
        get
        {
            var q = Query.Trim();
            IEnumerable<AwMentionRow> source = AllItems;

            if (Mode == AwMentionPickerMode.SlashCommand)
            {
                source = source.Where(static r => r.Category == AwMentionCategory.Commands);
            }
            else if (ActiveCategory != AwMentionCategory.None)
            {
                source = source.Where(r => r.Category == ActiveCategory && !r.IsCategoryEntry);
            }
            else if (string.IsNullOrEmpty(q))
            {
                source = source.Where(static r => r.Category != AwMentionCategory.Commands);
            }
            else
            {
                source = source.Where(static r => r.Category != AwMentionCategory.Commands && !r.IsCategoryEntry);
            }

            if (!string.IsNullOrEmpty(q))
            {
                source = source.Where(r =>
                    r.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || (r.Subtitle?.Contains(q, StringComparison.OrdinalIgnoreCase) == true)
                    || r.InsertText.Contains(q, StringComparison.OrdinalIgnoreCase));
            }

            return source.ToList();
        }
    }

    public void OpenMention(string query = "")
    {
        Mode = AwMentionPickerMode.Mention;
        ActiveCategory = AwMentionCategory.None;
        Query = query;
        SelectedIndex = 0;
        OnPropertyChanged(nameof(IsOpen));
        OnPropertyChanged(nameof(FilteredRows));
    }

    public void OpenSlashCommands(string query = "")
    {
        Mode = AwMentionPickerMode.SlashCommand;
        ActiveCategory = AwMentionCategory.Commands;
        Query = query;
        SelectedIndex = 0;
        OnPropertyChanged(nameof(IsOpen));
        OnPropertyChanged(nameof(FilteredRows));
    }

    public void EnterCategory(AwMentionCategory category)
    {
        ActiveCategory = category;
        SelectedIndex = 0;
        OnPropertyChanged(nameof(IsInCategory));
        OnPropertyChanged(nameof(FilteredRows));
    }

    public void GoBack()
    {
        ActiveCategory = AwMentionCategory.None;
        SelectedIndex = 0;
        OnPropertyChanged(nameof(IsInCategory));
        OnPropertyChanged(nameof(FilteredRows));
    }

    public void Close()
    {
        Mode = AwMentionPickerMode.None;
        ActiveCategory = AwMentionCategory.None;
        Query = string.Empty;
        SelectedIndex = 0;
        OnPropertyChanged(nameof(IsOpen));
        OnPropertyChanged(nameof(FilteredRows));
    }
}

public sealed record AwPermissionStop(
    string Id,
    string Label,
    string Description,
    bool IsDanger = false);

public sealed record AwEngineTabItem(
    string Id,
    string Name,
    string AgentId,
    bool IsRunning = false);

public sealed record AwEngineBackendOption(
    string BackendRef,
    string Label,
    string? Meta = null,
    bool IsAccount = false,
    bool IsTunnel = false);

public sealed record AwEngineModelItem(
    string Id,
    string EngineId,
    string Label,
    string? Description = null,
    string? Meta = null,
    string? ModelIconKey = null,
    bool IsPinned = false,
    bool IsSelected = false);

public sealed partial class AwEnginePickerState : ObservableObject
{
    [ObservableProperty]
    private string _searchQuery = string.Empty;

    [ObservableProperty]
    private string _selectedEngineId = "claude";

    [ObservableProperty]
    private string _selectedBackendRef = string.Empty;

    [ObservableProperty]
    private string _selectedModelId = string.Empty;

    [ObservableProperty]
    private bool _isFavoritesMode;

    [ObservableProperty]
    private bool _isLoadingModels;

    [ObservableProperty]
    private string _previewEffortModelLabel = string.Empty;

    [ObservableProperty]
    private string _previewEffortModelIconKey = string.Empty;

    [ObservableProperty]
    private int _effortIndex = 1;

    [ObservableProperty]
    private bool _fastMode;

    [ObservableProperty]
    private bool _thinkingEnabled;

    [ObservableProperty]
    private bool _supportsFastMode;

    [ObservableProperty]
    private bool _supportsThinkingToggle;

    [ObservableProperty]
    private int _highlightedIndex = -1;

    public ObservableCollection<AwEngineTabItem> Engines { get; } = [];

    public ObservableCollection<AwEngineBackendOption> Backends { get; } = [];

    public ObservableCollection<AwEngineModelItem> Models { get; } = [];

    public ObservableCollection<string> EffortLabels { get; } = ["Low", "Medium", "High", "Max"];

    public IReadOnlyList<AwEngineModelItem> FilteredModels
    {
        get
        {
            var q = SearchQuery.Trim();
            IEnumerable<AwEngineModelItem> items = Models;

            if (IsFavoritesMode && string.IsNullOrEmpty(q))
            {
                items = items.Where(static m => m.IsPinned);
            }
            else if (!string.IsNullOrEmpty(SelectedEngineId) && string.IsNullOrEmpty(q))
            {
                items = items.Where(m => string.Equals(m.EngineId, SelectedEngineId, StringComparison.OrdinalIgnoreCase));
            }

            if (!string.IsNullOrEmpty(q))
            {
                items = items.Where(m =>
                    m.Label.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || m.Id.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || (m.Description?.Contains(q, StringComparison.OrdinalIgnoreCase) == true));
            }

            return items.OrderByDescending(static m => m.IsPinned).ToList();
        }
    }

    public void ToggleFavorites()
    {
        IsFavoritesMode = !IsFavoritesMode;
        OnPropertyChanged(nameof(FilteredModels));
    }

    public bool TogglePin(string modelId)
    {
        for (var i = 0; i < Models.Count; i++)
        {
            if (string.Equals(Models[i].Id, modelId, StringComparison.Ordinal))
            {
                Models[i] = Models[i] with { IsPinned = !Models[i].IsPinned };
                OnPropertyChanged(nameof(FilteredModels));
                return Models[i].IsPinned;
            }
        }

        return false;
    }

    public void SelectModel(string modelId)
    {
        SelectedModelId = modelId;
        for (var i = 0; i < Models.Count; i++)
        {
            var isSel = string.Equals(Models[i].Id, modelId, StringComparison.Ordinal);
            if (Models[i].IsSelected != isSel)
            {
                Models[i] = Models[i] with { IsSelected = isSel };
            }
        }

        OnPropertyChanged(nameof(FilteredModels));
    }
}

public sealed record AwQueuedPromptItem(
    string Id,
    string PreviewText,
    string FullTooltip,
    int QuoteCount = 0,
    int AttachmentCount = 0,
    AwComposerSendPayload? Payload = null)
{
    public bool HasQuotes => QuoteCount > 0;

    public bool HasAttachments => AttachmentCount > 0;
}

public sealed partial class AwQueuedPromptsState : ObservableObject
{
    [ObservableProperty]
    private bool _isQueuePaused;

    [ObservableProperty]
    private bool _isQueueExpanded = true;

    public ObservableCollection<AwQueuedPromptItem> QueuedPrompts { get; } = [];

    public bool HasQueuedPrompts => QueuedPrompts.Count > 0;

    public string QueuedBadgeText =>
        AppLangResources.Format(AppLangResourceKind.AgentGuiQueuedBadge, QueuedPrompts.Count);

    public string FirstQueuedPreview =>
        QueuedPrompts.Count > 0 ? QueuedPrompts[0].PreviewText : string.Empty;

    public AwQueuedPromptItem Enqueue(AwComposerSendPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        var raw = payload.Text ?? string.Empty;
        var preview = AwAgentGuiTabState.BuildSingleLinePreview(raw, 120);
        if (string.IsNullOrWhiteSpace(preview) && payload.Attachments.Count > 0)
        {
            preview = string.Join(", ", payload.Attachments.Select(static a => a.Label));
        }

        var item = new AwQueuedPromptItem(
            Id: "queued-" + Guid.NewGuid().ToString("N")[..8],
            PreviewText: preview,
            FullTooltip: raw,
            QuoteCount: payload.Quotes?.Count ?? 0,
            AttachmentCount: payload.Attachments.Count,
            Payload: payload);

        QueuedPrompts.Add(item);
        NotifyChanged();
        return item;
    }

    public AwQueuedPromptItem? DequeueFirst()
    {
        if (QueuedPrompts.Count == 0)
        {
            return null;
        }

        var first = QueuedPrompts[0];
        QueuedPrompts.RemoveAt(0);
        NotifyChanged();
        return first;
    }

    public AwQueuedPromptItem? TakeById(string id)
    {
        var idx = FindIndex(id);
        if (idx < 0)
        {
            return null;
        }

        var item = QueuedPrompts[idx];
        QueuedPrompts.RemoveAt(idx);
        NotifyChanged();
        return item;
    }

    public void Pause()
    {
        if (!IsQueuePaused)
        {
            IsQueuePaused = true;
            NotifyChanged();
        }
    }

    public void Resume()
    {
        if (IsQueuePaused)
        {
            IsQueuePaused = false;
            NotifyChanged();
        }
    }

    public void MoveUp(string id)
    {
        var idx = FindIndex(id);
        if (idx > 0)
        {
            QueuedPrompts.Move(idx, idx - 1);
            NotifyChanged();
        }
    }

    public void MoveDown(string id)
    {
        var idx = FindIndex(id);
        if (idx >= 0 && idx < QueuedPrompts.Count - 1)
        {
            QueuedPrompts.Move(idx, idx + 1);
            NotifyChanged();
        }
    }

    public bool Remove(string id)
    {
        var idx = FindIndex(id);
        if (idx < 0)
        {
            return false;
        }

        QueuedPrompts.RemoveAt(idx);
        NotifyChanged();
        return true;
    }

    public void Clear()
    {
        QueuedPrompts.Clear();
        NotifyChanged();
    }

    public void NotifyChanged()
    {
        OnPropertyChanged(nameof(HasQueuedPrompts));
        OnPropertyChanged(nameof(QueuedBadgeText));
        OnPropertyChanged(nameof(FirstQueuedPreview));
    }

    private int FindIndex(string id)
    {
        for (var i = 0; i < QueuedPrompts.Count; i++)
        {
            if (string.Equals(QueuedPrompts[i].Id, id, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }
}

public sealed record AwScriptLine(int LineNumber, string Text);

public sealed partial class AwScriptPreviewState : ObservableObject
{
    [ObservableProperty]
    private bool _isOpen;

    [ObservableProperty]
    private string _title = string.Empty;

    [ObservableProperty]
    private string _language = string.Empty;

    [ObservableProperty]
    private string _fullScript = string.Empty;

    public ObservableCollection<AwScriptLine> Lines { get; } = [];

    public bool HasLanguage => !string.IsNullOrWhiteSpace(Language);

    public string LineCountText => $"{Lines.Count} lines";

    public void Open(string title, string script, string? language = null)
    {
        Title = title;
        Language = language ?? string.Empty;
        FullScript = script;
        Lines.Clear();
        var rawLines = script.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        for (var i = 0; i < rawLines.Length; i++)
        {
            Lines.Add(new AwScriptLine(i + 1, rawLines[i]));
        }

        IsOpen = true;
        OnPropertyChanged(nameof(LineCountText));
    }

    public void Close()
    {
        IsOpen = false;
    }
}

public sealed partial class AwComposerState : ObservableObject
{
    public AwComposerState()
    {
        ModeChoices.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(ShowAgentPicker));
            OnPropertyChanged(nameof(HasMultipleModes));
        };
        CustomAgentChoices.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasCustomAgents));
            OnPropertyChanged(nameof(ShowAgentPicker));
        };
    }

    [ObservableProperty]
    private string _agentId = "claude";

    [ObservableProperty]
    private string _agentName = "Claude";

    [ObservableProperty]
    private string _runningBackendLabel = string.Empty;

    [ObservableProperty]
    private string _accountBadgeLabel = string.Empty;

    [ObservableProperty]
    private string _inputText = string.Empty;

    [ObservableProperty]
    private bool _isInputEnabled = true;

    [ObservableProperty]
    private bool _isTurnActive;

    [ObservableProperty]
    private bool _supportsSlashCommands = true;

    [ObservableProperty]
    private bool _supportsFileMentions = true;

    [ObservableProperty]
    private bool _supportsImageAttachments = true;

    [ObservableProperty]
    private bool _showFanOutDispatch;

    [ObservableProperty]
    private bool _hasSessionMention;

    [ObservableProperty]
    private bool _isDirectRelayMode;

    [ObservableProperty]
    private bool _showModeSelector = true;

    [ObservableProperty]
    private bool _showPermissionSelector = true;

    [ObservableProperty]
    private bool _showModelSelector = true;

    [ObservableProperty]
    private bool _showEffortSelector = true;

    [ObservableProperty]
    private bool _showFastToggle = true;

    [ObservableProperty]
    private bool _showThinkingToggle = true;

    [ObservableProperty]
    private bool _supportsVoiceInput;

    [ObservableProperty]
    private bool _isVoiceRecording;

    [ObservableProperty]
    private string _voiceTranscriptPreview = string.Empty;

    [ObservableProperty]
    private string _selectedModeId = "default";

    [ObservableProperty]
    private string _selectedModeLabel = "模式";

    [ObservableProperty]
    private string? _selectedCustomAgentId;

    [ObservableProperty]
    private string _selectedPermissionId = "default";

    [ObservableProperty]
    private string _selectedModelId = "claude-sonnet-4-5";

    [ObservableProperty]
    private string _selectedModelLabel = "Claude Sonnet 4.5";

    [ObservableProperty]
    private string _selectedModelIconKey = "claude";

    [ObservableProperty]
    private int _selectedEffortIndex = 1;

    [ObservableProperty]
    private bool _fastMode;

    [ObservableProperty]
    private bool _thinkingEnabled;

    [ObservableProperty]
    private string _contextUsageText = string.Empty;

    [ObservableProperty]
    private double _contextUsagePercent;

    [ObservableProperty]
    private string _cacheUsageText = string.Empty;

    [ObservableProperty]
    private string _telemetrySpeedText = string.Empty;

    [ObservableProperty]
    private bool _isEditingTurn;

    [ObservableProperty]
    private string? _editingTurnId;

    [ObservableProperty]
    private string _editingTurnPreview = string.Empty;

    public const int MinComposerRows = 2;
    public const int MaxComposerRows = 12;
    public const int DefaultComposerRows = 2;

    private int _composerRows = DefaultComposerRows;

    [ObservableProperty]
    private string _sendShortcut = ComposerSendShortcuts.Enter;

    [ObservableProperty]
    private string? _promptSuggestion;

    [ObservableProperty]
    private bool _enablePromptSuggestions = true;

    public int ComposerRows
    {
        get => _composerRows;
        set => SetProperty(ref _composerRows, Math.Clamp(value, MinComposerRows, MaxComposerRows));
    }

    public bool HasPromptSuggestion =>
        EnablePromptSuggestions
        && !string.IsNullOrWhiteSpace(PromptSuggestion)
        && string.IsNullOrEmpty(InputText);

    public bool AcceptPromptSuggestion()
    {
        if (!HasPromptSuggestion)
        {
            return false;
        }

        var accepted = PromptSuggestion!.Trim();
        PromptSuggestion = null;
        InputText = accepted;
        return true;
    }

    public void DismissPromptSuggestion()
    {
        if (PromptSuggestion is not null)
        {
            PromptSuggestion = null;
        }
    }

    public ObservableCollection<AwAttachmentChip> Attachments { get; } = [];

    public ObservableCollection<AwQuoteChip> Quotes { get; } = [];

    public ObservableCollection<AwChoiceItem> ModeChoices { get; } = [];

    /// <summary>Alias for <see cref="ModeChoices"/>.</summary>
    public ObservableCollection<AwChoiceItem> Modes => ModeChoices;

    public ObservableCollection<AwChoiceItem> CustomAgentChoices { get; } = [];

    public ObservableCollection<AwPermissionStop> PermissionStops { get; } =
    [
        new("default", AppLangResources.Get(AppLangResourceKind.RemoteHostSettingsPermDefault), AppLangResources.Get(AppLangResourceKind.AgentGuiPermissionLabel)),
        new("acceptEdits", AppLangResources.Get(AppLangResourceKind.RemoteHostSettingsPermAcceptEdits), AppLangResources.Get(AppLangResourceKind.RemoteHostSettingsPermAcceptEdits)),
        new("plan", AppLangResources.Get(AppLangResourceKind.RemoteHostSettingsPermPlan), AppLangResources.Get(AppLangResourceKind.RemoteHostSettingsPermPlan)),
        new("auto", AppLangResources.Get(AppLangResourceKind.RemoteHostSettingsPermAuto), AppLangResources.Get(AppLangResourceKind.RemoteHostSettingsPermAuto)),
        new("bypassPermissions", AppLangResources.Get(AppLangResourceKind.RemoteHostSettingsPermFull), AppLangResources.Get(AppLangResourceKind.RemoteHostSettingsPermFull), IsDanger: true),
    ];

    public ObservableCollection<string> EffortLabels { get; } = ["Low", "Medium", "High", "Max"];

    public ObservableCollection<AwCustomConfigOption> CustomConfigOptions { get; } = [];

    public ObservableCollection<string> CapabilityBadges { get; } = [];

    public AwMentionPickerState MentionPicker { get; } = new();

    public AwEnginePickerState EnginePicker { get; } = new();

    public bool HasAttachments => Attachments.Count > 0;

    public bool HasQuotes => Quotes.Count > 0;

    public bool HasMultipleQuotes => Quotes.Count > 1;

    public string QuotesHeaderText =>
        AppLangResources.Format(AppLangResourceKind.AgentGuiQuoteCountHeader, Quotes.Count);

    public bool HasCustomAgents => CustomAgentChoices.Count > 0;

    public bool HasMultipleModes => ModeChoices.Count > 1;

    public bool ShowAgentPicker => (ShowModeSelector && ModeChoices.Count > 1) || HasCustomAgents;

    public bool ShowCustomOptionsButton => CustomConfigOptions.Count > 0;

    public bool HasAccountBadge => !string.IsNullOrWhiteSpace(AccountBadgeLabel);

    public string EffectiveCapsuleBadgeLabel =>
        !string.IsNullOrWhiteSpace(AccountBadgeLabel) ? AccountBadgeLabel : RunningBackendLabel;

    public bool HasEffectiveCapsuleBadge => !string.IsNullOrWhiteSpace(EffectiveCapsuleBadgeLabel);

    public bool HasContextUsagePercent => ContextUsagePercent > 0.0;

    public AwPermissionStop SelectedPermissionStop =>
        PermissionStops.FirstOrDefault(p => string.Equals(p.Id, SelectedPermissionId, StringComparison.Ordinal))
        ?? PermissionStops[0];

    public bool IsPermissionDanger => SelectedPermissionStop.IsDanger;

    public string SelectedEffortLabel =>
        EffortLabels.Count > 0
            ? EffortLabels[Math.Clamp(SelectedEffortIndex, 0, EffortLabels.Count - 1)]
            : string.Empty;

    public bool ShowSplitEffortInCapsule => ShowEffortSelector && EffortLabels.Count > 1;

    public bool HasRunningBackend => !string.IsNullOrWhiteSpace(RunningBackendLabel);

    public bool IsEffortBar1On => EffortLevelNormalized >= 1;

    public bool IsEffortBar2On => EffortLevelNormalized >= 2;

    public bool IsEffortBar3On => EffortLevelNormalized >= 3;

    public bool IsEffortBar4On => EffortLevelNormalized >= 4;

    private int EffortLevelNormalized
    {
        get
        {
            if (EffortLabels.Count <= 1)
            {
                return 0;
            }

            var idx = Math.Clamp(SelectedEffortIndex, 0, EffortLabels.Count - 1);
            return (int)Math.Ceiling((idx + 1) * 4.0 / EffortLabels.Count);
        }
    }

    public string ComposerPlaceholder
    {
        get
        {
            if (HasQuotes)
            {
                return AppLangResources.Get(AppLangResourceKind.AgentGuiQuoteComposerPlaceholder);
            }

            var template = AppLangResources.Get(AppLangResourceKind.AgentGuiComposerPlaceholder);
            var name = string.IsNullOrWhiteSpace(AgentName) ? "Agent" : AgentName;
            return template.Contains("{0}", StringComparison.Ordinal)
                ? string.Format(CultureInfo.CurrentCulture, template, name)
                : template;
        }
    }

    public string ComposerHint => AppLangResources.Get(AppLangResourceKind.AgentGuiComposerHint);

    public string FooterShortcutHint => AppLangResources.Get(
        OperatingSystem.IsMacOS()
            ? AppLangResourceKind.AgentGuiComposerFooterShortcutsMac
            : AppLangResourceKind.AgentGuiComposerFooterShortcutsOther);

    public string FooterTelemetryText
    {
        get
        {
            var parts = new List<string>(2);
            if (!string.IsNullOrWhiteSpace(TelemetrySpeedText))
            {
                parts.Add(TelemetrySpeedText);
            }

            if (!string.IsNullOrWhiteSpace(CacheUsageText))
            {
                parts.Add(CacheUsageText);
            }

            return string.Join(" · ", parts);
        }
    }

    public bool HasFooterTelemetry => !string.IsNullOrWhiteSpace(FooterTelemetryText);

    public void CycleEffort()
    {
        if (EffortLabels.Count <= 1)
        {
            return;
        }

        SelectedEffortIndex = (SelectedEffortIndex + 1) % EffortLabels.Count;
        EnginePicker.EffortIndex = SelectedEffortIndex;
        OnPropertyChanged(nameof(SelectedEffortLabel));
        OnPropertyChanged(nameof(IsEffortBar1On));
        OnPropertyChanged(nameof(IsEffortBar2On));
        OnPropertyChanged(nameof(IsEffortBar3On));
        OnPropertyChanged(nameof(IsEffortBar4On));
    }

    partial void OnAgentNameChanged(string value)
    {
        OnPropertyChanged(nameof(ComposerPlaceholder));
    }

    partial void OnInputTextChanged(string value)
    {
        OnPropertyChanged(nameof(CanSend));
        OnPropertyChanged(nameof(HasPromptSuggestion));
    }

    partial void OnPromptSuggestionChanged(string? value)
    {
        OnPropertyChanged(nameof(HasPromptSuggestion));
    }

    partial void OnEnablePromptSuggestionsChanged(bool value)
    {
        OnPropertyChanged(nameof(HasPromptSuggestion));
    }

    partial void OnShowModeSelectorChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowAgentPicker));
    }

    partial void OnAccountBadgeLabelChanged(string value)
    {
        OnPropertyChanged(nameof(HasAccountBadge));
        OnPropertyChanged(nameof(EffectiveCapsuleBadgeLabel));
        OnPropertyChanged(nameof(HasEffectiveCapsuleBadge));
    }

    partial void OnRunningBackendLabelChanged(string value)
    {
        OnPropertyChanged(nameof(HasRunningBackend));
        OnPropertyChanged(nameof(EffectiveCapsuleBadgeLabel));
        OnPropertyChanged(nameof(HasEffectiveCapsuleBadge));
    }

    partial void OnSelectedPermissionIdChanged(string value)
    {
        OnPropertyChanged(nameof(SelectedPermissionStop));
        OnPropertyChanged(nameof(IsPermissionDanger));
    }

    partial void OnContextUsagePercentChanged(double value)
    {
        OnPropertyChanged(nameof(HasContextUsagePercent));
    }

    partial void OnSelectedEffortIndexChanged(int value)
    {
        OnPropertyChanged(nameof(SelectedEffortLabel));
        OnPropertyChanged(nameof(IsEffortBar1On));
        OnPropertyChanged(nameof(IsEffortBar2On));
        OnPropertyChanged(nameof(IsEffortBar3On));
        OnPropertyChanged(nameof(IsEffortBar4On));
    }

    public bool CanSend =>
        IsInputEnabled
        && (!string.IsNullOrWhiteSpace(InputText) || Attachments.Count > 0 || Quotes.Count > 0);

    public void SelectMode(string id)
    {
        SelectedCustomAgentId = null;
        SelectedModeId = id;
        for (var i = 0; i < ModeChoices.Count; i++)
        {
            var match = string.Equals(ModeChoices[i].Id, id, StringComparison.Ordinal);
            if (match)
            {
                SelectedModeLabel = ModeChoices[i].Label;
            }

            if (ModeChoices[i].IsSelected != match)
            {
                ModeChoices[i] = ModeChoices[i] with { IsSelected = match };
            }
        }

        for (var i = 0; i < CustomAgentChoices.Count; i++)
        {
            if (CustomAgentChoices[i].IsSelected)
            {
                CustomAgentChoices[i] = CustomAgentChoices[i] with { IsSelected = false };
            }
        }
    }

    public void SelectCustomAgent(string id)
    {
        SelectedCustomAgentId = id;
        for (var i = 0; i < CustomAgentChoices.Count; i++)
        {
            var match = string.Equals(CustomAgentChoices[i].Id, id, StringComparison.Ordinal);
            if (match)
            {
                SelectedModeLabel = CustomAgentChoices[i].Label;
            }

            if (CustomAgentChoices[i].IsSelected != match)
            {
                CustomAgentChoices[i] = CustomAgentChoices[i] with { IsSelected = match };
            }
        }

        for (var i = 0; i < ModeChoices.Count; i++)
        {
            if (ModeChoices[i].IsSelected)
            {
                ModeChoices[i] = ModeChoices[i] with { IsSelected = false };
            }
        }
    }

    public void SelectPermission(string id)
    {
        SelectedPermissionId = id;
        OnPropertyChanged(nameof(SelectedPermissionStop));
        OnPropertyChanged(nameof(IsPermissionDanger));
    }

    public void AddAttachment(AwAttachmentChip chip)
    {
        ArgumentNullException.ThrowIfNull(chip);
        Attachments.Add(chip);
        OnPropertyChanged(nameof(HasAttachments));
        OnPropertyChanged(nameof(CanSend));
    }

    public bool RemoveAttachment(string id)
    {
        for (var i = 0; i < Attachments.Count; i++)
        {
            if (string.Equals(Attachments[i].Id, id, StringComparison.Ordinal))
            {
                Attachments.RemoveAt(i);
                OnPropertyChanged(nameof(HasAttachments));
                OnPropertyChanged(nameof(CanSend));
                return true;
            }
        }

        return false;
    }

    public AwQuoteChip? AddQuote(string sourceRole, string text, string? messageId = null)
    {
        var normalized = AwQuoteChip.NormalizeText(text);
        if (normalized.Length == 0)
        {
            return null;
        }

        var normalizedRole = string.IsNullOrWhiteSpace(sourceRole) ? "message" : sourceRole.Trim();
        for (var i = 0; i < Quotes.Count; i++)
        {
            var existing = Quotes[i];
            if (string.Equals(existing.Text, normalized, StringComparison.Ordinal)
                && string.Equals(existing.MessageId, messageId, StringComparison.Ordinal))
            {
                return existing;
            }
        }

        var chip = new AwQuoteChip(
            Id: "quote-" + Guid.NewGuid().ToString("N")[..8],
            SourceRole: normalizedRole,
            Text: normalized,
            MessageId: messageId);
        Quotes.Add(chip);
        NotifyQuotesChanged();
        return chip;
    }

    public bool RemoveQuote(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return false;
        }

        for (var i = 0; i < Quotes.Count; i++)
        {
            if (string.Equals(Quotes[i].Id, id, StringComparison.Ordinal))
            {
                Quotes.RemoveAt(i);
                NotifyQuotesChanged();
                return true;
            }
        }

        return false;
    }

    public void ClearQuotes()
    {
        if (Quotes.Count == 0)
        {
            return;
        }

        Quotes.Clear();
        NotifyQuotesChanged();
    }

    public string FormatQuotedPrompt(string prompt) =>
        FormatQuotedPrompt(Quotes, prompt);

    public static string FormatQuotedPrompt(IReadOnlyList<AwQuoteChip>? quotes, string prompt)
    {
        var body = prompt ?? string.Empty;
        if (quotes is null || quotes.Count == 0)
        {
            return body;
        }

        var blocks = new List<string>(quotes.Count);
        for (var i = 0; i < quotes.Count; i++)
        {
            var quote = quotes[i];
            if (quote is null)
            {
                continue;
            }

            var normalized = AwQuoteChip.NormalizeText(quote.Text);
            if (normalized.Length == 0)
            {
                continue;
            }

            var role = string.IsNullOrWhiteSpace(quote.SourceRole) ? "message" : quote.SourceRole.Trim();
            var sb = new StringBuilder(normalized.Length + 32);
            sb.Append("> [Quoted ").Append(role).Append(']');
            var lines = normalized.Split('\n');
            for (var li = 0; li < lines.Length; li++)
            {
                sb.Append('\n');
                var line = lines[li].TrimEnd();
                if (line.Length == 0)
                {
                    sb.Append('>');
                }
                else
                {
                    sb.Append("> ").Append(line);
                }
            }

            blocks.Add(sb.ToString());
        }

        if (blocks.Count == 0)
        {
            return body;
        }

        var head = string.Join("\n\n", blocks);
        return string.IsNullOrWhiteSpace(body) ? head : head + "\n\n" + body;
    }

    internal static bool HasFormattedQuotePrefix(string? text) =>
        !string.IsNullOrEmpty(text)
        && text.AsSpan().TrimStart().StartsWith("> [Quoted ", StringComparison.Ordinal);

    private void NotifyQuotesChanged()
    {
        OnPropertyChanged(nameof(HasQuotes));
        OnPropertyChanged(nameof(HasMultipleQuotes));
        OnPropertyChanged(nameof(QuotesHeaderText));
        OnPropertyChanged(nameof(ComposerPlaceholder));
        OnPropertyChanged(nameof(CanSend));
    }

    public void ToggleVoiceRecording()
    {
        IsVoiceRecording = !IsVoiceRecording;
        if (!IsVoiceRecording)
        {
            VoiceTranscriptPreview = string.Empty;
        }
    }
}

/// <summary>One quoted message excerpt staged above the composer to include as structured context on submit.</summary>
public sealed record AwQuoteChip(
    string Id,
    string SourceRole,
    string Text,
    string? MessageId = null)
{
    public const int MaxExcerptChars = 600;
    public const int MaxQuoteChars = 4000;

    public bool IsUserSource =>
        string.Equals(SourceRole, "user", StringComparison.OrdinalIgnoreCase);

    public bool IsAssistantSource =>
        string.Equals(SourceRole, "assistant", StringComparison.OrdinalIgnoreCase);

    public string PreviewText => AwAgentGuiTabState.BuildSingleLinePreview(Text, 120);

    public string RoleDisplayLabel => SourceRole?.Trim().ToLowerInvariant() switch
    {
        "user" => AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? "用户" : "User",
        "assistant" => AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? "助手" : "Assistant",
        "selection" => AppLangResources.Get(AppLangResourceKind.AgentGuiQuoteLabel),
        { Length: > 0 } other => other,
        _ => AppLangResources.Get(AppLangResourceKind.AgentGuiQuoteLabel),
    };

    public static string NormalizeText(string? text, int maxChars = MaxQuoteChars)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var rawLines = normalized.Split('\n');
        var start = 0;
        while (start < rawLines.Length && string.IsNullOrWhiteSpace(rawLines[start]))
        {
            start++;
        }

        var end = rawLines.Length - 1;
        while (end >= start && string.IsNullOrWhiteSpace(rawLines[end]))
        {
            end--;
        }

        if (start > end)
        {
            return string.Empty;
        }

        var sb = new StringBuilder(Math.Min(normalized.Length, maxChars + 8));
        for (var i = start; i <= end; i++)
        {
            if (i > start)
            {
                sb.Append('\n');
            }

            var trimmed = rawLines[i].TrimEnd();
            if (trimmed.Length > 0)
            {
                sb.Append(trimmed);
            }
        }

        var result = sb.ToString();
        if (result.Length <= maxChars)
        {
            return result;
        }

        var cut = maxChars;
        if (cut > 0 && char.IsHighSurrogate(result[cut - 1]))
        {
            cut--;
        }

        var head = result[..cut].TrimEnd();
        return head.Length == 0 ? "…" : head + "…";
    }

    public static string TruncateExcerpt(string? text, int maxChars = MaxExcerptChars) =>
        NormalizeText(text, maxChars);
}

public sealed record AwComposerSendPayload(
    string Text,
    IReadOnlyList<AwAttachmentChip> Attachments,
    string ModeId,
    string? CustomAgentId,
    string ModelId,
    string PermissionId,
    int EffortIndex,
    bool FastMode,
    bool ThinkingEnabled,
    IReadOnlyList<CollabMentionReference>? Mentions = null,
    IReadOnlyList<AwQuoteChip>? Quotes = null);

/// <summary>
/// Root state model for <see cref="AwAgentGuiTabView"/>.
/// </summary>
public sealed partial class AwAgentGuiTabState : ObservableObject
{
    public const int MaxDiagnosticsChars = 16 * 1024;
    public const int MaxSentPromptHistory = 50;

    private readonly List<string> _sentPromptHistory = [];
    private int _promptHistoryIndex = -1;
    private string _promptHistoryDraft = string.Empty;
    private string? _draftBeforeEdit;
    private List<AwAttachmentChip>? _attachmentsBeforeEdit;
    private int _messageBatchDepth;
    private bool _isHostVisible = true;

    public AwAgentGuiTabState()
    {
        Messages.CollectionChanged += (_, _) =>
        {
            if (_messageBatchDepth > 0)
            {
                return;
            }

            OnPropertyChanged(nameof(IsEmpty));
            OnPropertyChanged(nameof(ShowLoadingPlaceholder));
        };
        ActivityTray.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(AwActivityTrayState.SelectedSubagentId)
                or nameof(AwActivityTrayState.SelectedSubagent))
            {
                OnPropertyChanged(nameof(SelectedSubagentId));
                OnPropertyChanged(nameof(SelectedSubagent));
            }
        };
        ActivityTray.Subagents.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(SelectedSubagent));
        };
        BubbledApprovals.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasBubbledApprovals));
        };
    }

    public bool IsBatchUpdatingMessages => _messageBatchDepth > 0;

    public bool IsHostVisible => _isHostVisible;

    public event EventHandler? MessagesBatchCommitted;

    public event EventHandler? HostBecameVisible;

    public event EventHandler<bool>? HostVisibilityChanged;

    public event EventHandler? StreamingChunkReceived;

    public void BeginMessageBatch() => _messageBatchDepth++;

    public void EndMessageBatch()
    {
        if (_messageBatchDepth <= 0)
        {
            return;
        }

        _messageBatchDepth--;
        if (_messageBatchDepth == 0)
        {
            OnPropertyChanged(nameof(IsEmpty));
            OnPropertyChanged(nameof(ShowLoadingPlaceholder));
            MessagesBatchCommitted?.Invoke(this, EventArgs.Empty);
        }
    }

    public void SetHostVisible(bool visible)
    {
        var changed = _isHostVisible != visible;
        _isHostVisible = visible;
        if (changed)
        {
            OnPropertyChanged(nameof(IsHostVisible));
            HostVisibilityChanged?.Invoke(this, visible);
        }

        if (visible)
        {
            HostBecameVisible?.Invoke(this, EventArgs.Empty);
        }
    }

    public void NotifyHostVisible() => SetHostVisible(true);

    internal void NotifyStreamingChunkReceived()
    {
        if (!_isHostVisible)
        {
            return;
        }

        StreamingChunkReceived?.Invoke(this, EventArgs.Empty);
    }

    [ObservableProperty]
    private string _agentId = "claude";

    [ObservableProperty]
    private string _agentName = "Claude";

    [ObservableProperty]
    private string _acpProtocolBadgeText = "ACP";

    [ObservableProperty]
    private string _sourceLabel = string.Empty;

    [ObservableProperty]
    private string _workingDirectory = string.Empty;

    [ObservableProperty]
    private string _statusText = string.Empty;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private bool _isLoadingHistory;

    [ObservableProperty]
    private string _loadingStatusText = string.Empty;

    [ObservableProperty]
    private string? _errorBanner;

    [ObservableProperty]
    private bool _isAuthRequired;

    [ObservableProperty]
    private bool _showDiagnostics;

    [ObservableProperty]
    private string _diagnosticsText = string.Empty;

    [ObservableProperty]
    private bool _hasCollabParent;

    [ObservableProperty]
    private string _collabParentLabel = string.Empty;

    [ObservableProperty]
    private bool _localPathActionsEnabled = true;

    [ObservableProperty]
    private string _streamRevealEffect = "fade";

    [ObservableProperty]
    private string _streamRevealUnit = "character";

    [ObservableProperty]
    private string? _pendingSelectionQuote;

    [ObservableProperty]
    private string? _pendingSelectionSourceRole;

    [ObservableProperty]
    private string? _pendingSelectionMessageId;

    public bool HasPendingSelectionQuote => !string.IsNullOrWhiteSpace(PendingSelectionQuote);

    partial void OnPendingSelectionQuoteChanged(string? value) =>
        OnPropertyChanged(nameof(HasPendingSelectionQuote));

    public void SetPendingSelectionQuote(string? text, string? sourceRole = null, string? messageId = null)
    {
        var normalized = AwQuoteChip.NormalizeText(text);
        if (normalized.Length == 0)
        {
            ClearPendingSelectionQuote();
            return;
        }

        PendingSelectionSourceRole = string.IsNullOrWhiteSpace(sourceRole) ? "selection" : sourceRole.Trim();
        PendingSelectionMessageId = messageId;
        PendingSelectionQuote = normalized;
    }

    public void ClearPendingSelectionQuote()
    {
        PendingSelectionQuote = null;
        PendingSelectionSourceRole = null;
        PendingSelectionMessageId = null;
    }

    public ObservableCollection<AwTimelineMessageItem> Messages { get; } = [];

    public ObservableCollection<string> QuickPrompts { get; } =
    [
        AppLangResources.Get(AppLangResourceKind.AgentGuiQuickPromptOverview),
        AppLangResources.Get(AppLangResourceKind.AgentGuiQuickPromptDiff),
        AppLangResources.Get(AppLangResourceKind.AgentGuiQuickPromptTests),
    ];

    public AwActivityTrayState ActivityTray { get; } = new();

    public AwQueuedPromptsState QueuedPrompts { get; } = new();

    public AwComposerState Composer { get; } = new();

    public AwScriptPreviewState ScriptPreview { get; } = new();

    public bool IsEmpty => Messages.Count == 0;

    public bool HasErrorBanner => !string.IsNullOrWhiteSpace(ErrorBanner);

    public bool HasDiagnostics => !string.IsNullOrWhiteSpace(DiagnosticsText);

    public bool ShowLoadingPlaceholder => IsEmpty && (IsLoadingHistory || IsBusy);

    public void AppendDiagnosticLine(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        var trimmed = line.TrimEnd('\r', '\n');
        var next = string.IsNullOrEmpty(DiagnosticsText)
            ? trimmed
            : DiagnosticsText + "\n" + trimmed;

        if (next.Length > MaxDiagnosticsChars)
        {
            next = next[^MaxDiagnosticsChars..];
            var nl = next.IndexOf('\n');
            if (nl >= 0 && nl + 1 < next.Length)
            {
                next = next[(nl + 1)..];
            }
        }

        DiagnosticsText = next;
    }

    public string WorkingDirectoryName =>
        string.IsNullOrWhiteSpace(WorkingDirectory)
            ? string.Empty
            : Path.GetFileName(WorkingDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

    [ObservableProperty]
    private int _impactedFilesCount;

    [ObservableProperty]
    private int _impactedAdded;

    [ObservableProperty]
    private int _impactedRemoved;

    [ObservableProperty]
    private int _mcpServerCount;

    [ObservableProperty]
    private bool _hasMcpIssues;

    [ObservableProperty]
    private long _contextUsedTokens;

    [ObservableProperty]
    private long _contextWindowTokens;

    [ObservableProperty]
    private long _sessionInputTokens;

    [ObservableProperty]
    private long _sessionOutputTokens;

    [ObservableProperty]
    private long _sessionCacheReadTokens;

    [ObservableProperty]
    private long _sessionCacheWriteTokens;

    [ObservableProperty]
    private long _sessionTotalTokens;

    [ObservableProperty]
    private double _sessionCostAmount;

    [ObservableProperty]
    private string _sessionCostCurrency = "USD";

    [ObservableProperty]
    private int _sessionTurnCount;

    [ObservableProperty]
    private int _sessionToolCallCount;

    [ObservableProperty]
    private bool _isSessionHistoryLoading;

    [ObservableProperty]
    private string? _sessionHistoryError;

    [ObservableProperty]
    private string _historyScope = "all";

    [ObservableProperty]
    private string _historySort = "updated";

    [ObservableProperty]
    private bool _hasMoreHistory;

    [ObservableProperty]
    private bool _isLoadingMoreHistory;

    [ObservableProperty]
    private string _projectDirectory = string.Empty;

    public string? SelectedSubagentId
    {
        get => ActivityTray.SelectedSubagentId;
        set
        {
            if (string.Equals(ActivityTray.SelectedSubagentId, value, StringComparison.Ordinal))
            {
                return;
            }

            ActivityTray.SelectedSubagentId = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SelectedSubagent));
        }
    }

    public AwSubagentActivityItem? SelectedSubagent => ActivityTray.SelectedSubagent;

    public ObservableCollection<AwBubbledApprovalItem> BubbledApprovals { get; } = [];

    public bool HasBubbledApprovals => BubbledApprovals.Count > 0;

    public bool ResolveBubbledApproval(string id, bool approve)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return false;
        }

        for (var i = 0; i < BubbledApprovals.Count; i++)
        {
            if (string.Equals(BubbledApprovals[i].Id, id, StringComparison.Ordinal))
            {
                var item = BubbledApprovals[i];
                BubbledApprovals.RemoveAt(i);
                if (approve)
                {
                    item.OnApprove?.Invoke();
                }
                else
                {
                    item.OnDeny?.Invoke();
                }

                return true;
            }
        }

        return false;
    }

    [ObservableProperty]
    private string? _forkBannerText;

    [ObservableProperty]
    private bool _isEditingTurn;

    [ObservableProperty]
    private string? _editingTurnId;

    [ObservableProperty]
    private string _editingTurnPreview = string.Empty;

    public IReadOnlyList<string> SentPromptHistory => _sentPromptHistory;

    public bool IsQueuePaused
    {
        get => QueuedPrompts.IsQueuePaused;
        set
        {
            if (QueuedPrompts.IsQueuePaused == value)
            {
                return;
            }

            QueuedPrompts.IsQueuePaused = value;
            OnPropertyChanged();
        }
    }

    public AwQueuedPromptItem EnqueuePrompt(AwComposerSendPayload payload) =>
        QueuedPrompts.Enqueue(payload);

    /// <summary>
    /// Enters edit-and-resend mode for a sent user message (#215): saves any unsent composer draft,
    /// highlights the target user bubble, and loads its original text into the composer.
    /// </summary>
    public void BeginEditUserTurn(string messageId, string originalText)
    {
        if (string.IsNullOrWhiteSpace(messageId) || string.IsNullOrWhiteSpace(originalText))
        {
            return;
        }

        if (!IsEditingTurn)
        {
            _draftBeforeEdit = Composer.InputText;
            _attachmentsBeforeEdit = Composer.Attachments.Count > 0
                ? Composer.Attachments.ToList()
                : null;
        }
        else if (!string.Equals(EditingTurnId, messageId, StringComparison.Ordinal))
        {
            SetMessageEditingFlag(EditingTurnId, false);
        }

        EditingTurnId = messageId;
        EditingTurnPreview = BuildSingleLinePreview(originalText, 80);
        IsEditingTurn = true;
        SetMessageEditingFlag(messageId, true);

        Composer.EditingTurnId = EditingTurnId;
        Composer.EditingTurnPreview = EditingTurnPreview;
        Composer.IsEditingTurn = true;
        Composer.InputText = originalText;
        ResetPromptHistoryNavigation();
    }

    /// <summary>Exits edit-and-resend mode and restores the prior composer draft.</summary>
    public void CancelEditTurn() => ClearEditingTurnState(restoreDraft: true);

    /// <summary>Clears edit-and-resend state, optionally restoring the saved composer draft.</summary>
    public void ClearEditingTurnState(bool restoreDraft = false)
    {
        var wasEditing = IsEditingTurn;
        var previousId = EditingTurnId;
        var savedDraft = _draftBeforeEdit;
        var savedAttachments = _attachmentsBeforeEdit;

        _draftBeforeEdit = null;
        _attachmentsBeforeEdit = null;

        if (!string.IsNullOrWhiteSpace(previousId))
        {
            SetMessageEditingFlag(previousId, false);
        }

        EditingTurnId = null;
        EditingTurnPreview = string.Empty;
        IsEditingTurn = false;

        Composer.EditingTurnId = null;
        Composer.EditingTurnPreview = string.Empty;
        Composer.IsEditingTurn = false;

        if (restoreDraft && wasEditing)
        {
            Composer.InputText = savedDraft ?? string.Empty;
            Composer.Attachments.Clear();
            if (savedAttachments is { Count: > 0 })
            {
                foreach (var chip in savedAttachments)
                {
                    Composer.AddAttachment(chip);
                }
            }
        }
    }

    /// <summary>Records a sent user prompt into the capped history ring (max 50 entries).</summary>
    public void RecordSentPrompt(string? text)
    {
        var trimmed = text?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            ResetPromptHistoryNavigation();
            return;
        }

        if (_sentPromptHistory.Count == 0
            || !string.Equals(_sentPromptHistory[^1], trimmed, StringComparison.Ordinal))
        {
            _sentPromptHistory.Add(trimmed);
            if (_sentPromptHistory.Count > MaxSentPromptHistory)
            {
                _sentPromptHistory.RemoveAt(0);
            }
        }

        ResetPromptHistoryNavigation();
    }

    public void ResetPromptHistoryNavigation()
    {
        _promptHistoryIndex = -1;
        _promptHistoryDraft = string.Empty;
    }

    /// <summary>
    /// Cycles through sent prompt history (<paramref name="direction"/> &lt; 0 for older / ArrowUp,
    /// &gt; 0 for newer / ArrowDown). Returns false when no history navigation occurred.
    /// </summary>
    public bool TryNavigatePromptHistory(int direction, string currentText, out string nextText)
    {
        nextText = currentText;
        if (_sentPromptHistory.Count == 0 || direction == 0)
        {
            return false;
        }

        if (direction < 0)
        {
            if (_promptHistoryIndex < 0)
            {
                _promptHistoryDraft = currentText ?? string.Empty;
                _promptHistoryIndex = _sentPromptHistory.Count - 1;
            }
            else if (_promptHistoryIndex > 0)
            {
                _promptHistoryIndex--;
            }
            else
            {
                return false;
            }

            nextText = _sentPromptHistory[_promptHistoryIndex];
            return true;
        }

        if (_promptHistoryIndex < 0)
        {
            return false;
        }

        if (_promptHistoryIndex < _sentPromptHistory.Count - 1)
        {
            _promptHistoryIndex++;
            nextText = _sentPromptHistory[_promptHistoryIndex];
            return true;
        }

        _promptHistoryIndex = -1;
        nextText = _promptHistoryDraft;
        _promptHistoryDraft = string.Empty;
        return true;
    }

    private void SetMessageEditingFlag(string? messageId, bool editing)
    {
        if (string.IsNullOrWhiteSpace(messageId))
        {
            return;
        }

        for (var i = 0; i < Messages.Count; i++)
        {
            if (string.Equals(Messages[i].Id, messageId, StringComparison.Ordinal))
            {
                Messages[i].IsBeingEdited = editing;
                return;
            }
        }
    }

    internal static string BuildSingleLinePreview(string? text, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var trimmed = text.Trim();
        var sb = new System.Text.StringBuilder(Math.Min(trimmed.Length, maxChars + 1));
        var prevSpace = false;
        foreach (var ch in trimmed)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else
            {
                sb.Append(ch);
                prevSpace = false;
            }

            if (sb.Length > maxChars)
            {
                break;
            }
        }

        var singleLine = sb.ToString().Trim();
        if (singleLine.Length <= maxChars)
        {
            return singleLine;
        }

        return maxChars > 1 ? singleLine[..(maxChars - 1)].TrimEnd() + "…" : "…";
    }

    public ObservableCollection<AwImpactedFileItem> ImpactedFiles { get; } = [];

    public ObservableCollection<AwSessionMcpItem> SessionMcpServers { get; } = [];

    public ObservableCollection<AwSessionHistoryEntry> SessionHistoryEntries { get; } = [];

    public bool HasForkBanner => !string.IsNullOrWhiteSpace(ForkBannerText);

    public bool HasContextWindowLimit => ContextWindowTokens > 0;

    public string ContextUsageDetailText => ContextWindowTokens > 0
        ? $"{FormatCompactTokens(ContextUsedTokens)} / {FormatCompactTokens(ContextWindowTokens)}"
        : (ContextUsedTokens > 0 ? FormatCompactTokens(ContextUsedTokens) : ContextUsageLabel);

    public bool HasSessionTokenUsage => SessionTotalTokens > 0 || SessionInputTokens > 0 || SessionOutputTokens > 0;

    public bool HasSessionStats =>
        HasSessionTokenUsage || SessionCostAmount > 0.0 || SessionTurnCount > 0 || SessionToolCallCount > 0;

    public string SessionTotalTokensText =>
        FormatCompactTokens(SessionTotalTokens > 0 ? SessionTotalTokens : SessionInputTokens + SessionOutputTokens);

    public string SessionTokenBreakdownText
    {
        get
        {
            var parts = new List<string>(4);
            if (SessionInputTokens > 0)
            {
                parts.Add($"In {FormatCompactTokens(SessionInputTokens)}");
            }

            if (SessionOutputTokens > 0)
            {
                parts.Add($"Out {FormatCompactTokens(SessionOutputTokens)}");
            }

            if (SessionCacheReadTokens > 0)
            {
                parts.Add($"Cache {FormatCompactTokens(SessionCacheReadTokens)}");
            }

            if (SessionCacheWriteTokens > 0)
            {
                parts.Add($"Write {FormatCompactTokens(SessionCacheWriteTokens)}");
            }

            return string.Join(" · ", parts);
        }
    }

    public string SessionCostText => SessionCostAmount > 0.0
        ? string.Create(
            CultureInfo.InvariantCulture,
            $"{(string.Equals(SessionCostCurrency, "USD", StringComparison.OrdinalIgnoreCase) ? "$" : SessionCostCurrency + " ")}{SessionCostAmount:0.####}")
        : string.Empty;

    public string ImpactedFilesSummaryText
    {
        get
        {
            var parts = new List<string>(3) { ImpactedFilesCountText };
            if (ImpactedAdded > 0)
            {
                parts.Add(ImpactedAddedText);
            }

            if (ImpactedRemoved > 0)
            {
                parts.Add(ImpactedRemovedText);
            }

            return string.Join(" ", parts);
        }
    }

    internal static string FormatCompactTokens(long tokens)
    {
        if (tokens >= 1_000_000)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{tokens / 1_000_000.0:0.##}M");
        }

        if (tokens >= 1_000)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{tokens / 1_000.0:0.#}k");
        }

        return tokens.ToString(CultureInfo.InvariantCulture);
    }

    public int EditedFileCount
    {
        get => ImpactedFilesCount;
        set => ImpactedFilesCount = value;
    }

    public int AddedLines
    {
        get => ImpactedAdded;
        set => ImpactedAdded = value;
    }

    public int RemovedLines
    {
        get => ImpactedRemoved;
        set => ImpactedRemoved = value;
    }

    public string ContextUsageLabel
    {
        get => Composer.ContextUsageText;
        set
        {
            var next = value ?? string.Empty;
            if (string.Equals(Composer.ContextUsageText, next, StringComparison.Ordinal))
            {
                return;
            }

            Composer.ContextUsageText = next;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasHeaderTelemetry));
        }
    }

    public double ContextUsagePercent
    {
        get => Composer.ContextUsagePercent;
        set
        {
            var clamped = Math.Clamp(value, 0.0, 100.0);
            if (Composer.ContextUsagePercent.Equals(clamped))
            {
                return;
            }

            Composer.ContextUsagePercent = clamped;
            OnPropertyChanged();
        }
    }

    public bool ShowMcpCountBadge => McpServerCount > 0;

    public bool HasImpactedFiles => ImpactedFilesCount > 0;

    public bool HasHeaderTelemetry => HasImpactedFiles || !string.IsNullOrWhiteSpace(Composer.ContextUsageText);

    public string ImpactedFilesCountText => AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
        ? $"{ImpactedFilesCount} 个文件"
        : (ImpactedFilesCount == 1 ? "1 file" : $"{ImpactedFilesCount} files");

    public string ImpactedAddedText => ImpactedAdded > 0 ? $"+{ImpactedAdded}" : string.Empty;

    public string ImpactedRemovedText => ImpactedRemoved > 0 ? $"-{ImpactedRemoved}" : string.Empty;

    public string EmptyTitle =>
        AppLangResources.Format(AppLangResourceKind.AgentGuiEmptyTitle, (object?)AgentName);

    partial void OnImpactedFilesCountChanged(int value)
    {
        OnPropertyChanged(nameof(EditedFileCount));
        OnPropertyChanged(nameof(HasImpactedFiles));
        OnPropertyChanged(nameof(HasHeaderTelemetry));
        OnPropertyChanged(nameof(ImpactedFilesCountText));
    }

    partial void OnImpactedAddedChanged(int value)
    {
        OnPropertyChanged(nameof(AddedLines));
        OnPropertyChanged(nameof(ImpactedAddedText));
    }

    partial void OnImpactedRemovedChanged(int value)
    {
        OnPropertyChanged(nameof(RemovedLines));
        OnPropertyChanged(nameof(ImpactedRemovedText));
    }

    partial void OnMcpServerCountChanged(int value)
    {
        OnPropertyChanged(nameof(ShowMcpCountBadge));
    }

    partial void OnAgentIdChanged(string value)
    {
        Composer.AgentId = value;
    }

    partial void OnAgentNameChanged(string value)
    {
        Composer.AgentName = value;
        OnPropertyChanged(nameof(EmptyTitle));
    }

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowLoadingPlaceholder));
    }

    partial void OnIsLoadingHistoryChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowLoadingPlaceholder));
    }

    partial void OnErrorBannerChanged(string? value)
    {
        OnPropertyChanged(nameof(HasErrorBanner));
    }

    partial void OnDiagnosticsTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasDiagnostics));
    }
}

public enum AwRemoteLifecycleState
{
    Connected,
    Connecting,
    Hibernated,
    Offline,
}

/// <summary>
/// Root state model for <see cref="AwRemoteAgentGuiTabView"/> (remote device or cloud host conversation shell).
/// Automatically disables <see cref="AwAgentGuiTabState.LocalPathActionsEnabled"/> per PR #379 so remote paths
/// are never probed or opened on the local machine.
/// </summary>
public sealed partial class AwRemoteAgentGuiTabState : ObservableObject
{
    public AwRemoteAgentGuiTabState()
    {
        Session.LocalPathActionsEnabled = false;
    }

    public AwAgentGuiTabState Session { get; } = new();

    [ObservableProperty]
    private bool _isCloudHost;

    [ObservableProperty]
    private string _hostName = string.Empty;

    [ObservableProperty]
    private string _hostConnectionDetail = string.Empty;

    [ObservableProperty]
    private string _modelSourceDetail = string.Empty;

    [ObservableProperty]
    private bool _hasTunnelBadge;

    [ObservableProperty]
    private AwRemoteLifecycleState _lifecycleState = AwRemoteLifecycleState.Connected;

    [ObservableProperty]
    private bool _hasParentSession;

    [ObservableProperty]
    private string _parentSessionTitle = string.Empty;

    public bool ShowLifecycleBanner => LifecycleState != AwRemoteLifecycleState.Connected;

    public string LifecycleBannerText => LifecycleState switch
    {
        AwRemoteLifecycleState.Connecting => AppLangResources.Get(AppLangResourceKind.RemoteHostSettingsConnectingTitle),
        AwRemoteLifecycleState.Hibernated => AppLangResources.Get(AppLangResourceKind.RemoteHostSettingsCloudHibernatedBody),
        AwRemoteLifecycleState.Offline => AppLangResources.Get(AppLangResourceKind.RemoteHostSettingsOfflineTitle),
        _ => AppLangResources.Get(AppLangResourceKind.SettingsRemoteHostsStateConnected),
    };
}
