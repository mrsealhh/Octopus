using CommunityToolkit.Mvvm.ComponentModel;
using Octopus.Agents.Providers;
using Octopus.App.Localization;
using Octopus.Core.Settings;
using TKCode.Arc.Editor;

namespace Octopus.App.Files.Code;

public sealed partial class CodeViewerModel
{
    private const int MaxInlineCompletionCandidates = 3;
    private const int InlineCompletionContextLines = 60;
    private static readonly TimeSpan MinInlineCompletionCooldown = TimeSpan.FromMilliseconds(200);

    private readonly InlineCompletionCache _completionCache = new();
    private CancellationTokenSource? _completionCts;
    private int _completionRequestId;
    private DateTimeOffset _lastCompletionFetchUtc = DateTimeOffset.MinValue;
    private List<string> _completionCandidates = [];
    private int _completionCandidateIndex;
    private string _completionAnchorPrefix = "";
    private string _completionAnchorSuffix = "";
    private bool _applyingInlineCompletion;

    /// <summary>Optional test hook overriding debounce delay (ms) so unit tests run deterministically.</summary>
    internal int? InlineCompletionDebounceOverrideMs { get; set; }

    [ObservableProperty] public partial string? ActiveInlineCompletionText { get; private set; }
    [ObservableProperty] public partial int InlineCompletionLine { get; private set; }
    [ObservableProperty] public partial int InlineCompletionColumn { get; private set; }
    [ObservableProperty] public partial bool IsFetchingInlineCompletion { get; private set; }

    /// <summary>Raised whenever ghost text changes (null = clear).</summary>
    public event Action<int, int, string?>? InlineCompletionGhostChanged;

    public bool HasInlineCompletion => !string.IsNullOrEmpty(ActiveInlineCompletionText);

    public bool IsInlineCompletionAllowed =>
        ShowCodeEditor
        && IsEditing
        && !IsInlineAiOpen
        && (Context.Settings?.Current.InlineAi.AutoCompleteEnabled ?? false)
        && (Context.Remote is null || (Context.Settings?.Current.InlineAi.AutoCompleteAllowRemote ?? false));

    public string InlineCompletionHintText
    {
        get
        {
            if (!HasInlineCompletion) return "";
            var countSuffix = _completionCandidates.Count > 1
                ? $" · {_completionCandidateIndex + 1}/{_completionCandidates.Count}"
                : "";
            return AppLangResources.Get(AppLangResourceKind.InlineCompletionHintBadge) + countSuffix;
        }
    }

    partial void OnActiveInlineCompletionTextChanged(string? value)
    {
        OnPropertyChanged(nameof(HasInlineCompletion));
        OnPropertyChanged(nameof(InlineCompletionHintText));
        InlineCompletionGhostChanged?.Invoke(InlineCompletionLine, InlineCompletionColumn, value);
    }

    /// <summary>Called by <see cref="CodeViewerView"/> on editor text edits to schedule or update ghost-text completions.</summary>
    public void NotifyEditorEditedForCompletion()
    {
        if (_applyingInlineCompletion || _applyingInlineAiEdit)
        {
            return;
        }

        if (!IsInlineCompletionAllowed)
        {
            ClearInlineCompletion();
            return;
        }

        var fullText = ReadEditor?.Invoke() ?? Text;
        if (ReadSelection?.Invoke() is not { } selection || !IsCollapsedSelection(selection))
        {
            ClearInlineCompletion();
            return;
        }

        var line = selection.PositionLineNumber;
        var column = selection.PositionColumn;
        var snapshot = InlineAiContextBuilder.Capture(fullText, selection, _documentRevision, InlineCompletionContextLines);

        // Skip completion when the document is completely empty or only whitespace before the cursor.
        if (string.IsNullOrWhiteSpace(snapshot.Prefix))
        {
            ClearInlineCompletion();
            return;
        }

        // Fast path: check prefix cache (exact match or forward type-ahead against cached suggestion).
        var fileKey = Path ?? Location.Label;
        if (_completionCache.TryGet(fileKey, snapshot.Prefix, snapshot.Suffix, out var cached) && cached.Count > 0)
        {
            CancelInlineCompletionRequest();
            ShowInlineCompletionCandidates(line, column, snapshot.Prefix, snapshot.Suffix, cached, activeIndex: 0);
            return;
        }

        ClearInlineCompletionVisualOnly();
        ScheduleInlineCompletionFetch(line, column, snapshot.Prefix, snapshot.Suffix, _documentRevision, candidateIndex: 0, existing: null);
    }

    /// <summary>Called by <see cref="CodeViewerView"/> when cursor moves without a text change or focus leaves the editor.</summary>
    public void NotifyCursorOrFocusChangedForCompletion(int line, int column, bool isCollapsed)
    {
        if (_applyingInlineCompletion) return;
        if (!isCollapsed || !HasInlineCompletion)
        {
            if (!isCollapsed) ClearInlineCompletion();
            return;
        }

        if (line != InlineCompletionLine || column != InlineCompletionColumn)
        {
            ClearInlineCompletion();
        }
    }

    public bool AcceptInlineCompletion()
    {
        if (!HasInlineCompletion || ApplyEditorEdit is null || !ShowCodeEditor || !IsEditing)
        {
            return false;
        }

        var text = ActiveInlineCompletionText!;
        var range = new TextRange(InlineCompletionLine, InlineCompletionColumn, InlineCompletionLine, InlineCompletionColumn);
        ClearInlineCompletion();

        _applyingInlineCompletion = true;
        try
        {
            return ApplyEditorEdit(range, text);
        }
        finally
        {
            _applyingInlineCompletion = false;
        }
    }

    public bool AcceptInlineCompletionWord()
    {
        if (!HasInlineCompletion || ApplyEditorEdit is null || !ShowCodeEditor || !IsEditing)
        {
            return false;
        }

        var full = ActiveInlineCompletionText!;
        var chunk = InlineCompletionCache.ExtractNextWordChunk(full);
        if (string.IsNullOrEmpty(chunk)) return false;

        var remainder = full[chunk.Length..];
        var startLine = InlineCompletionLine;
        var startCol = InlineCompletionColumn;
        var range = new TextRange(startLine, startCol, startLine, startCol);
        ClearInlineCompletionVisualOnly();

        _applyingInlineCompletion = true;
        bool applied;
        try
        {
            applied = ApplyEditorEdit(range, chunk);
        }
        finally
        {
            _applyingInlineCompletion = false;
        }

        if (!applied) return false;

        if (remainder.Length > 0)
        {
            var nextLine = chunk.Contains('\n', StringComparison.Ordinal) ? startLine + 1 : startLine;
            var nextCol = chunk.Contains('\n', StringComparison.Ordinal) ? 1 : startCol + chunk.Length;
            ShowInlineCompletionCandidates(
                nextLine,
                nextCol,
                _completionAnchorPrefix + chunk,
                _completionAnchorSuffix,
                [remainder],
                activeIndex: 0);
        }

        return true;
    }

    public bool DismissInlineCompletion()
    {
        var hadAny = HasInlineCompletion || _completionCts is not null;
        ClearInlineCompletion();
        return hadAny;
    }

    public bool CycleInlineCompletionCandidate(int delta)
    {
        if (!HasInlineCompletion || delta == 0) return false;

        if (delta > 0)
        {
            if (_completionCandidateIndex + 1 < _completionCandidates.Count)
            {
                _completionCandidateIndex++;
                ActiveInlineCompletionText = _completionCandidates[_completionCandidateIndex];
                OnPropertyChanged(nameof(InlineCompletionHintText));
                return true;
            }

            // Request an alternate candidate up to MaxInlineCompletionCandidates.
            if (_completionCandidates.Count < MaxInlineCompletionCandidates && !IsFetchingInlineCompletion)
            {
                ScheduleInlineCompletionFetch(
                    InlineCompletionLine,
                    InlineCompletionColumn,
                    _completionAnchorPrefix,
                    _completionAnchorSuffix,
                    _documentRevision,
                    candidateIndex: _completionCandidates.Count,
                    existing: [.. _completionCandidates],
                    immediate: true);
                return true;
            }

            if (_completionCandidates.Count > 1)
            {
                _completionCandidateIndex = 0;
                ActiveInlineCompletionText = _completionCandidates[0];
                OnPropertyChanged(nameof(InlineCompletionHintText));
                return true;
            }
            return false;
        }

        if (_completionCandidates.Count <= 1) return false;
        _completionCandidateIndex = (_completionCandidateIndex - 1 + _completionCandidates.Count) % _completionCandidates.Count;
        ActiveInlineCompletionText = _completionCandidates[_completionCandidateIndex];
        OnPropertyChanged(nameof(InlineCompletionHintText));
        return true;
    }

    internal void ClearInlineCompletion()
    {
        CancelInlineCompletionRequest();
        ClearInlineCompletionVisualOnly();
    }

    private void ClearInlineCompletionVisualOnly()
    {
        _completionCandidates.Clear();
        _completionCandidateIndex = 0;
        ActiveInlineCompletionText = null;
        OnPropertyChanged(nameof(InlineCompletionHintText));
    }

    private void CancelInlineCompletionRequest()
    {
        _completionRequestId++;
        if (_completionCts is { } cts)
        {
            _completionCts = null;
            cts.Cancel();
            cts.Dispose();
        }
        IsFetchingInlineCompletion = false;
    }

    private void ShowInlineCompletionCandidates(
        int line,
        int column,
        string prefix,
        string suffix,
        IReadOnlyList<string> candidates,
        int activeIndex)
    {
        _completionCandidates = [.. candidates];
        _completionCandidateIndex = Math.Clamp(activeIndex, 0, Math.Max(0, _completionCandidates.Count - 1));
        _completionAnchorPrefix = prefix;
        _completionAnchorSuffix = suffix;
        InlineCompletionLine = line;
        InlineCompletionColumn = column;
        ActiveInlineCompletionText = _completionCandidates.Count > 0 ? _completionCandidates[_completionCandidateIndex] : null;
        OnPropertyChanged(nameof(InlineCompletionHintText));
    }

    private void ScheduleInlineCompletionFetch(
        int line,
        int column,
        string prefix,
        string suffix,
        int revision,
        int candidateIndex,
        IReadOnlyList<string>? existing,
        bool immediate = false)
    {
        CancelInlineCompletionRequest();
        var requestId = _completionRequestId;
        var cts = new CancellationTokenSource();
        _completionCts = cts;
        var token = cts.Token;

        var debounceMs = immediate
            ? 0
            : (InlineCompletionDebounceOverrideMs
                ?? InlineAiSettings.NormalizeDebounceMs(Context.Settings?.Current.InlineAi.AutoCompleteDebounceMs ?? InlineAiSettings.DefaultAutoCompleteDebounceMs));

        _ = FetchInlineCompletionCoreAsync(requestId, line, column, prefix, suffix, revision, candidateIndex, existing, debounceMs, token);
    }

    private async Task FetchInlineCompletionCoreAsync(
        int requestId,
        int line,
        int column,
        string prefix,
        string suffix,
        int revision,
        int candidateIndex,
        IReadOnlyList<string>? existing,
        int debounceMs,
        CancellationToken cancellationToken)
    {
        try
        {
            if (debounceMs > 0)
            {
                await Task.Delay(debounceMs, cancellationToken);
            }

            if (candidateIndex == 0 && InlineCompletionDebounceOverrideMs is null)
            {
                var elapsed = DateTimeOffset.UtcNow - _lastCompletionFetchUtc;
                if (elapsed < MinInlineCompletionCooldown)
                {
                    await Task.Delay(MinInlineCompletionCooldown - elapsed, cancellationToken);
                }
            }

            if (cancellationToken.IsCancellationRequested || requestId != _completionRequestId || Disposed || !IsInlineCompletionAllowed || revision != _documentRevision)
            {
                return;
            }

            var client = GetInlineAiClient();
            if (client is null)
            {
                return;
            }

            IsFetchingInlineCompletion = true;
            _lastCompletionFetchUtc = DateTimeOffset.UtcNow;

            var inlineSettings = Context.Settings?.Current.InlineAi;
            var request = new InlineAiCompletionRequest(
                FilePath: Location.Label,
                LanguageId: EditorLanguageId,
                Prefix: prefix,
                Suffix: suffix,
                CursorLine: line,
                CursorColumn: column,
                ProjectPath: ProjectRoot,
                PreferredProviderId: inlineSettings?.ProviderId,
                PreferredModelId: inlineSettings?.ModelId,
                CandidateIndex: candidateIndex,
                PreviousCandidates: existing);

            var completion = await client.CompleteAsync(request, cancellationToken);
            if (cancellationToken.IsCancellationRequested || requestId != _completionRequestId || Disposed || !IsInlineCompletionAllowed || revision != _documentRevision)
            {
                return;
            }

            if (string.IsNullOrEmpty(completion))
            {
                return;
            }

            var list = existing is { Count: > 0 } ? new List<string>(existing) : [];
            if (!list.Any(c => string.Equals(c, completion, StringComparison.Ordinal)))
            {
                list.Add(completion);
            }
            var targetIndex = list.IndexOf(completion);

            var fileKey = Path ?? Location.Label;
            _completionCache.Put(fileKey, prefix, suffix, list);
            ShowInlineCompletionCandidates(line, column, prefix, suffix, list, targetIndex);
        }
        catch (OperationCanceledException)
        {
            // Expected on fast typing, cursor movement, dismiss, or dispose.
        }
        catch (InlineAiException)
        {
            // Background completion errors (unavailable provider, budget paused, transient HTTP) fail silently
            // without interrupting typing.
        }
        catch (Exception)
        {
            // Never crash typing flow due to background completion failures.
        }
        finally
        {
            if (requestId == _completionRequestId)
            {
                IsFetchingInlineCompletion = false;
            }
        }
    }

    private static bool IsCollapsedSelection(TextSelection s) =>
        s.SelectionStartLineNumber == s.PositionLineNumber && s.SelectionStartColumn == s.PositionColumn;

    private void OnSettingsChangedForInlineCompletion()
    {
        OnPropertyChanged(nameof(IsInlineCompletionAllowed));
        if (!IsInlineCompletionAllowed)
        {
            ClearInlineCompletion();
        }
    }

    private void DisposeInlineCompletion()
    {
        ClearInlineCompletion();
        _completionCache.Clear();
    }
}
