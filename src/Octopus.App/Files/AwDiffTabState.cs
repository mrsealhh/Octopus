using System.Collections.ObjectModel;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using Octopus.Git;

namespace Octopus.App.Files;

/// <summary>PR review comment displayed in <see cref="AwDiffTabView"/>'s annotation drawer.</summary>
public sealed record AwPrReviewComment(
    string Id,
    string Author,
    string Location,
    string Body,
    bool IsPending = false,
    int? LineNumber = null);

/// <summary>Verdict choices when submitting a pull request review from <see cref="AwDiffTabView"/>.</summary>
public enum AwPrReviewVerdict
{
    Approve,
    RequestChanges,
    Comment,
}

/// <summary>Resolution choice for a single 3-way Git merge conflict hunk.</summary>
public enum AwMergeConflictResolution
{
    Unresolved,
    Ours,
    Theirs,
    Both,
}

/// <summary>
/// Represents one Git conflict marker block (<c>&lt;&lt;&lt;&lt;&lt;&lt;&lt;</c> / <c>=======</c> / <c>&gt;&gt;&gt;&gt;&gt;&gt;&gt;</c>)
/// detected in <see cref="AwDiffTabState.ModifiedText"/>. Line numbers are 1-based.
/// </summary>
public sealed record AwMergeConflictHunk(
    int StartLine,
    int SeparatorLine,
    int EndLine,
    string OursLabel,
    string TheirsLabel,
    IReadOnlyList<string> OursLines,
    IReadOnlyList<string> TheirsLines,
    AwMergeConflictResolution Resolution = AwMergeConflictResolution.Unresolved,
    IReadOnlyList<string>? BaseLines = null);

/// <summary>
/// Stateful view-model backing <see cref="AwDiffTabView"/>: side-by-side/inline diff, word wrap,
/// real Myers/LCS line stats, 3-way merge conflict resolution, change navigation, block revert,
/// Inline AI diff review bar, and PR review annotation drawer.
/// </summary>
public sealed partial class AwDiffTabState : ObservableObject, IDisposable
{
    private const string ConflictStartMarker = "<<<<<<<";
    private const string ConflictBaseMarker = "|||||||";
    private const string ConflictSeparatorMarker = "=======";
    private const string ConflictEndMarker = ">>>>>>>";

    private bool _disposed;

    public AwDiffTabState(AwFileLocation location, string originalText, string modifiedText, string? languageId = null)
    {
        ArgumentNullException.ThrowIfNull(location);
        Location = location;
        OriginalText = originalText ?? string.Empty;
        ModifiedText = modifiedText ?? string.Empty;
        SavedModifiedText = ModifiedText;
        LanguageId = string.IsNullOrWhiteSpace(languageId) ? AwFileKinds.LanguageIdFor(location.DisplayPath) : languageId;
        RecomputeLineStats();
        RefreshMergeConflicts();
    }

    public AwFileLocation Location { get; }

    public string LanguageId { get; }

    [ObservableProperty]
    public partial string OriginalText { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnsavedChanges), nameof(CanSave))]
    public partial string ModifiedText { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnsavedChanges), nameof(CanSave))]
    public partial string SavedModifiedText { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial bool RenderSideBySide { get; set; } = true;

    [ObservableProperty]
    public partial bool HideUnchangedRegions { get; set; }

    [ObservableProperty]
    public partial bool WordWrap { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnsavedChanges), nameof(CanSave))]
    public partial bool IsReadOnly { get; set; } = true;

    [ObservableProperty]
    public partial double FontSize { get; set; } = 13.5;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AddedText))]
    public partial int AddedLines { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RemovedText))]
    public partial int RemovedLines { get; private set; }

    [ObservableProperty]
    public partial string? SaveError { get; set; }

    [ObservableProperty]
    public partial bool IsConflictMode { get; set; }

    [ObservableProperty]
    public partial bool HasActivePrReview { get; set; }

    [ObservableProperty]
    public partial bool IsPrReviewOpen { get; set; }

    [ObservableProperty]
    public partial string PrReviewTitle { get; set; } = "PR Review";

    [ObservableProperty]
    public partial string NewCommentLineText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string NewCommentBody { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ReviewSummaryBody { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string? PrReviewFeedback { get; set; }

    [ObservableProperty]
    public partial int ActiveCursorLine { get; set; } = 1;

    [ObservableProperty]
    public partial bool IsSubmittingPrReview { get; set; }

    [ObservableProperty]
    public partial bool ShowInlineAiReviewBar { get; set; }

    [ObservableProperty]
    public partial string InlineAiPromptSummary { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsInlineAiStreaming { get; set; }

    public ObservableCollection<AwPrReviewComment> ReviewComments { get; } = [];

    public ObservableCollection<AwMergeConflictHunk> MergeConflictHunks { get; } = [];

    public bool HasMergeConflicts => MergeConflictHunks.Count > 0;

    public bool HasUnsavedChanges => !IsReadOnly && !string.Equals(ModifiedText, SavedModifiedText, StringComparison.Ordinal);

    public bool CanSave => !IsReadOnly && HasUnsavedChanges;

    public string AddedText => $"+{AddedLines}";

    public string RemovedText => $"-{RemovedLines}";

    public Func<string, CancellationToken, Task>? SaveHandler { get; set; }

    public Func<string, CancellationToken, Task>? SaveAndMarkResolvedHandler { get; set; }

    public Action? OnSaveAndMarkResolved { get; set; }

    public Action<AwPrReviewVerdict, string, IReadOnlyList<AwPrReviewComment>>? OnSubmitPrReview { get; set; }

    /// <summary>Optional async handler awaited by <see cref="SubmitPrReviewAsync"/> to submit the PR review to a live host.</summary>
    public Func<AwPrReviewVerdict, string, IReadOnlyList<AwPrReviewComment>, CancellationToken, Task>? SubmitPrReviewHandler { get; set; }

    public Action? OnAcceptInlineAi { get; set; }

    public Action? OnRetryInlineAi { get; set; }

    public Action? OnDiscardInlineAi { get; set; }

    public void UpdateModifiedText(string updated)
    {
        if (string.Equals(ModifiedText, updated, StringComparison.Ordinal))
        {
            return;
        }

        ModifiedText = updated;
    }

    public async Task<bool> SaveAsync(CancellationToken ct = default)
    {
        if (_disposed || IsReadOnly)
        {
            return false;
        }

        try
        {
            if (SaveHandler is not null)
            {
                await SaveHandler(ModifiedText, ct).ConfigureAwait(false);
            }
            else if (!Location.IsRemote && !string.IsNullOrWhiteSpace(Location.FilePath) && Path.IsPathRooted(Location.FilePath))
            {
                await AwAtomicFileWriter.WriteAllBytesAsync(Location.FilePath, Encoding.UTF8.GetBytes(ModifiedText), ct).ConfigureAwait(false);
            }

            SavedModifiedText = ModifiedText;
            SaveError = null;
            OnPropertyChanged(nameof(HasUnsavedChanges));
            OnPropertyChanged(nameof(CanSave));
            return true;
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            SaveError = e.Message;
            return false;
        }
    }

    /// <summary>
    /// Parses all Git conflict marker hunks (<c>&lt;&lt;&lt;&lt;&lt;&lt;&lt;</c>, optional <c>|||||||</c>,
    /// <c>=======</c>, <c>&gt;&gt;&gt;&gt;&gt;&gt;&gt;</c>) in <paramref name="text"/>.
    /// </summary>
    public static IReadOnlyList<AwMergeConflictHunk> ParseMergeConflicts(string? text)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains(ConflictStartMarker, StringComparison.Ordinal))
        {
            return [];
        }

        var lines = SplitNormalizedLines(text);
        var hunks = new List<AwMergeConflictHunk>();
        var i = 0;
        while (i < lines.Length)
        {
            if (!lines[i].StartsWith(ConflictStartMarker, StringComparison.Ordinal))
            {
                i++;
                continue;
            }

            var startLineIndex = i;
            var oursLabel = lines[i].Length > ConflictStartMarker.Length
                ? lines[i][ConflictStartMarker.Length..].Trim()
                : string.Empty;
            if (oursLabel.Length == 0)
            {
                oursLabel = "HEAD";
            }

            var oursLines = new List<string>();
            List<string>? baseLines = null;
            var theirsLines = new List<string>();
            var separatorLineIndex = -1;
            var endLineIndex = -1;
            var theirsLabel = "incoming";
            var section = 0; // 0 = ours, 1 = base, 2 = theirs

            for (var j = i + 1; j < lines.Length; j++)
            {
                var line = lines[j];
                if (section == 0 && line.StartsWith(ConflictBaseMarker, StringComparison.Ordinal))
                {
                    section = 1;
                    baseLines = [];
                    continue;
                }

                if (section is 0 or 1 && line.StartsWith(ConflictSeparatorMarker, StringComparison.Ordinal))
                {
                    separatorLineIndex = j;
                    section = 2;
                    continue;
                }

                if (section == 2 && line.StartsWith(ConflictEndMarker, StringComparison.Ordinal))
                {
                    endLineIndex = j;
                    var parsedTheirs = line.Length > ConflictEndMarker.Length
                        ? line[ConflictEndMarker.Length..].Trim()
                        : string.Empty;
                    theirsLabel = parsedTheirs.Length > 0 ? parsedTheirs : "incoming";
                    break;
                }

                if (section == 0)
                {
                    oursLines.Add(line);
                }
                else if (section == 1)
                {
                    baseLines!.Add(line);
                }
                else
                {
                    theirsLines.Add(line);
                }
            }

            if (separatorLineIndex < 0 || endLineIndex < 0)
            {
                break;
            }

            hunks.Add(new AwMergeConflictHunk(
                StartLine: startLineIndex + 1,
                SeparatorLine: separatorLineIndex + 1,
                EndLine: endLineIndex + 1,
                OursLabel: oursLabel,
                TheirsLabel: theirsLabel,
                OursLines: oursLines,
                TheirsLines: theirsLines,
                Resolution: AwMergeConflictResolution.Unresolved,
                BaseLines: baseLines));
            i = endLineIndex + 1;
        }

        return hunks;
    }

    /// <summary>Re-scans <see cref="ModifiedText"/> for Git merge conflict markers and updates <see cref="MergeConflictHunks"/>.</summary>
    public void RefreshMergeConflicts()
    {
        var parsed = ParseMergeConflicts(ModifiedText);
        MergeConflictHunks.Clear();
        foreach (var hunk in parsed)
        {
            MergeConflictHunks.Add(hunk);
        }

        if (parsed.Count > 0 && !IsConflictMode)
        {
            IsConflictMode = true;
        }

        OnPropertyChanged(nameof(HasMergeConflicts));
        OnPropertyChanged(nameof(MergeConflictHunks));
    }

    /// <summary>Resolves a single conflict hunk by zero-based index and updates <see cref="ModifiedText"/> immediately.</summary>
    public bool ResolveConflictHunk(int hunkIndex, AwMergeConflictResolution resolution)
    {
        if (_disposed
            || resolution == AwMergeConflictResolution.Unresolved
            || hunkIndex < 0
            || hunkIndex >= MergeConflictHunks.Count)
        {
            return false;
        }

        var target = MergeConflictHunks[hunkIndex];
        var lines = SplitNormalizedLines(ModifiedText);
        var newline = ModifiedText.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

        var output = new List<string>(lines.Length);
        for (var i = 0; i < lines.Length; i++)
        {
            if (i == target.StartLine - 1)
            {
                AppendResolutionLines(output, target, resolution);
                i = target.EndLine - 1;
            }
            else
            {
                output.Add(lines[i]);
            }
        }

        SaveError = null;
        ModifiedText = string.Join(newline, output);
        return true;
    }

    /// <summary>Resolves every remaining merge conflict hunk by taking Ours.</summary>
    public bool AcceptAllOurs() => ResolveAllConflicts(AwMergeConflictResolution.Ours);

    /// <summary>Resolves every remaining merge conflict hunk by taking Theirs.</summary>
    public bool AcceptAllTheirs() => ResolveAllConflicts(AwMergeConflictResolution.Theirs);

    /// <summary>Resolves every remaining merge conflict hunk by keeping Both (Ours followed by Theirs).</summary>
    public bool AcceptAllBoth() => ResolveAllConflicts(AwMergeConflictResolution.Both);

    /// <summary>
    /// Validates that no conflict markers remain, writes the resolved text to disk (or <see cref="SaveHandler"/>),
    /// exits conflict mode, and invokes <see cref="OnSaveAndMarkResolved"/>.
    /// </summary>
    public async Task<bool> SaveAndMarkResolvedAsync(CancellationToken ct = default)
    {
        if (_disposed)
        {
            return false;
        }

        if (HasMergeConflicts)
        {
            SaveError = "Conflict markers still remain in the file. Resolve all conflicts before marking resolved.";
            return false;
        }

        try
        {
            if (SaveAndMarkResolvedHandler is not null)
            {
                await SaveAndMarkResolvedHandler(ModifiedText, ct).ConfigureAwait(false);
            }
            else if (SaveHandler is not null)
            {
                await SaveHandler(ModifiedText, ct).ConfigureAwait(false);
            }
            else if (!Location.IsRemote && !string.IsNullOrWhiteSpace(Location.FilePath) && Path.IsPathRooted(Location.FilePath))
            {
                await AwAtomicFileWriter.WriteAllBytesAsync(Location.FilePath, Encoding.UTF8.GetBytes(ModifiedText), ct).ConfigureAwait(false);
            }

            SavedModifiedText = ModifiedText;
            SaveError = null;
            IsConflictMode = false;
            OnPropertyChanged(nameof(HasUnsavedChanges));
            OnPropertyChanged(nameof(CanSave));
            OnPropertyChanged(nameof(HasMergeConflicts));
            OnSaveAndMarkResolved?.Invoke();
            return true;
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            SaveError = e.Message;
            return false;
        }
    }

    public bool AddPendingReviewComment(string author = "You")
    {
        var body = NewCommentBody.Trim();
        if (body.Length == 0)
        {
            return false;
        }

        int? line = int.TryParse(NewCommentLineText.Trim(), out var parsed) && parsed > 0 ? parsed : null;
        var location = line is { } n ? $"L{n}" : "File";
        var id = $"pending-{Guid.NewGuid():N}";
        ReviewComments.Add(new AwPrReviewComment(id, author, location, body, IsPending: true, LineNumber: line));
        NewCommentBody = string.Empty;
        NewCommentLineText = string.Empty;
        PrReviewFeedback = null;
        OnPropertyChanged(nameof(ReviewComments));
        return true;
    }

    public bool RemovePendingReviewComment(string commentId)
    {
        for (var i = 0; i < ReviewComments.Count; i++)
        {
            if (ReviewComments[i].IsPending && string.Equals(ReviewComments[i].Id, commentId, StringComparison.Ordinal))
            {
                ReviewComments.RemoveAt(i);
                OnPropertyChanged(nameof(ReviewComments));
                return true;
            }
        }

        return false;
    }

    public void SubmitPrReview(AwPrReviewVerdict verdict)
    {
        if (SubmitPrReviewHandler is not null)
        {
            _ = SubmitPrReviewAsync(verdict);
            return;
        }

        var snapshot = new List<AwPrReviewComment>(ReviewComments);
        OnSubmitPrReview?.Invoke(verdict, ReviewSummaryBody.Trim(), snapshot);
        PrReviewFeedback = $"Submitted {verdict} ({snapshot.Count} comments).";
    }

    /// <summary>
    /// Submits the pending pull request review, awaiting <see cref="SubmitPrReviewHandler"/> when wired.
    /// </summary>
    public async Task<bool> SubmitPrReviewAsync(AwPrReviewVerdict verdict, CancellationToken ct = default)
    {
        if (_disposed || IsSubmittingPrReview)
        {
            return false;
        }

        var summary = ReviewSummaryBody.Trim();
        var snapshot = new List<AwPrReviewComment>(ReviewComments);
        if (SubmitPrReviewHandler is { } handler)
        {
            IsSubmittingPrReview = true;
            PrReviewFeedback = "Submitting review…";
            try
            {
                await handler(verdict, summary, snapshot, ct).ConfigureAwait(false);
                if (_disposed)
                {
                    return false;
                }

                MarkPendingCommentsSubmitted();
                ReviewSummaryBody = string.Empty;
                OnSubmitPrReview?.Invoke(verdict, summary, snapshot);
                PrReviewFeedback = $"Submitted {verdict} ({snapshot.Count} comments).";
                return true;
            }
            catch (OperationCanceledException)
            {
                PrReviewFeedback = "Review submission canceled.";
                return false;
            }
            catch (Exception e)
            {
                // Pluggable PR host submission delegates may fail with network/API errors; surface them in the review drawer.
                PrReviewFeedback = $"Review submission failed: {e.Message}";
                return false;
            }
            finally
            {
                IsSubmittingPrReview = false;
            }
        }

        OnSubmitPrReview?.Invoke(verdict, summary, snapshot);
        PrReviewFeedback = $"Submitted {verdict} ({snapshot.Count} comments).";
        return true;
    }

    /// <summary>
    /// Recomputes exact added and removed line counts via Myers/LCS diff
    /// (<see cref="GitLineDiff.ComputeHunks(string?, string, bool, int)"/>).
    /// </summary>
    public void RecomputeLineStats()
    {
        var hunks = GitLineDiff.ComputeHunks(OriginalText ?? string.Empty, ModifiedText ?? string.Empty);
        var added = 0;
        var removed = 0;
        foreach (var hunk in hunks)
        {
            switch (hunk.Kind)
            {
                case GitLineHunkKind.Added:
                    added += hunk.EndLine - hunk.StartLine + 1;
                    break;
                case GitLineHunkKind.Deleted:
                    removed += hunk.OldEndLine - hunk.OldStartLine + 1;
                    break;
                case GitLineHunkKind.Modified:
                    added += hunk.EndLine - hunk.StartLine + 1;
                    removed += hunk.OldEndLine - hunk.OldStartLine + 1;
                    break;
            }
        }

        AddedLines = added;
        RemovedLines = removed;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        OriginalText = string.Empty;
        ModifiedText = string.Empty;
        SavedModifiedText = string.Empty;
        IsConflictMode = false;
        MergeConflictHunks.Clear();
        ReviewComments.Clear();
        SaveHandler = null;
        SaveAndMarkResolvedHandler = null;
        OnSaveAndMarkResolved = null;
        OnSubmitPrReview = null;
        SubmitPrReviewHandler = null;
        OnAcceptInlineAi = null;
        OnRetryInlineAi = null;
        OnDiscardInlineAi = null;
    }

    partial void OnOriginalTextChanged(string value)
    {
        if (!_disposed)
        {
            RecomputeLineStats();
        }
    }

    partial void OnModifiedTextChanged(string value)
    {
        if (!_disposed)
        {
            RecomputeLineStats();
            RefreshMergeConflicts();
        }
    }

    private bool ResolveAllConflicts(AwMergeConflictResolution resolution)
    {
        if (_disposed || resolution == AwMergeConflictResolution.Unresolved || MergeConflictHunks.Count == 0)
        {
            return false;
        }

        var lines = SplitNormalizedLines(ModifiedText);
        var hunks = MergeConflictHunks;
        var newline = ModifiedText.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

        var output = new List<string>(lines.Length);
        var hunkIdx = 0;
        for (var i = 0; i < lines.Length; i++)
        {
            if (hunkIdx < hunks.Count && i == hunks[hunkIdx].StartLine - 1)
            {
                AppendResolutionLines(output, hunks[hunkIdx], resolution);
                i = hunks[hunkIdx].EndLine - 1;
                hunkIdx++;
            }
            else
            {
                output.Add(lines[i]);
            }
        }

        SaveError = null;
        ModifiedText = string.Join(newline, output);
        return true;
    }

    private static void AppendResolutionLines(List<string> output, AwMergeConflictHunk hunk, AwMergeConflictResolution resolution)
    {
        switch (resolution)
        {
            case AwMergeConflictResolution.Ours:
                output.AddRange(hunk.OursLines);
                break;
            case AwMergeConflictResolution.Theirs:
                output.AddRange(hunk.TheirsLines);
                break;
            case AwMergeConflictResolution.Both:
                output.AddRange(hunk.OursLines);
                output.AddRange(hunk.TheirsLines);
                break;
        }
    }

    private static string[] SplitNormalizedLines(string text) =>
        string.IsNullOrEmpty(text)
            ? []
            : text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');

    private void MarkPendingCommentsSubmitted()
    {
        var changed = false;
        for (var i = 0; i < ReviewComments.Count; i++)
        {
            if (ReviewComments[i].IsPending)
            {
                ReviewComments[i] = ReviewComments[i] with { IsPending = false };
                changed = true;
            }
        }

        if (changed)
        {
            OnPropertyChanged(nameof(ReviewComments));
        }
    }
}
