using System.Globalization;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;

namespace Octopus.Mobile.Files;

/// <summary>One line of a diff as the page shows it: added and removed lines are colored, hunk headers set apart.</summary>
public sealed record DiffLineRow(RemoteDiffLineKind Kind, string Number, string Marker, string Text)
{
    public bool IsAdded => Kind == RemoteDiffLineKind.Added;
    public bool IsRemoved => Kind == RemoteDiffLineKind.Removed;
    public bool IsHunk => Kind == RemoteDiffLineKind.Hunk;
    public bool IsNote => Kind == RemoteDiffLineKind.Note;
}

/// <summary>The diff of one uncommitted change (design/ui/移动端功能扩展方案.html, ⑤ "改动审阅", the diff card).</summary>
public sealed partial class DiffViewModel : ObservableObject, IDisposable
{
    private readonly IRemoteWorkspace _workspace;
    private readonly INavigator _navigator;
    private readonly CancellationTokenSource _lifetime = new();
    private bool _loadFailed;

    public DiffViewModel(RemoteProject project, string? workspacePath, RemoteChange change, IRemoteWorkspace workspace, INavigator navigator)
    {
        Project = project;
        WorkspacePath = workspacePath;
        Change = change;
        _workspace = workspace;
        _navigator = navigator;
        Lines = [];
        // A diff is read on a narrow screen: wrapped, unlike a file, unless the person turns it off.
        IsWrapped = true;
    }

    public RemoteProject Project { get; }
    public string? WorkspacePath { get; }
    public RemoteChange Change { get; }
    public string Title => Change.Name;

    [ObservableProperty] public partial IReadOnlyList<DiffLineRow> Lines { get; private set; }
    [ObservableProperty] public partial bool IsLoading { get; private set; }
    [ObservableProperty] public partial string? Message { get; private set; }
    [ObservableProperty] public partial string? CappedText { get; private set; }
    [ObservableProperty] public partial string? AddedText { get; private set; }
    [ObservableProperty] public partial string? RemovedText { get; private set; }
    [ObservableProperty] public partial double NumberWidth { get; private set; }
    [ObservableProperty] public partial bool IsWrapped { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedCommentableLine), nameof(CommentOnLineLabel), nameof(SelectedLineContext))]
    public partial DiffLineRow? SelectedLine { get; set; }
    [ObservableProperty] public partial bool IsLineFeedbackOpen { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSendLineFeedback))]
    public partial string LineFeedbackText { get; set; } = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSendLineFeedback))]
    public partial bool IsSendingLineFeedback { get; private set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFeedbackError))]
    public partial string? FeedbackErrorText { get; private set; }

    public bool HasSelectedCommentableLine => SelectedLine is { IsHunk: false, IsNote: false };
    public bool CanSendLineFeedback => !IsSendingLineFeedback && HasSelectedCommentableLine && !string.IsNullOrWhiteSpace(LineFeedbackText);
    public bool HasFeedbackError => !string.IsNullOrWhiteSpace(FeedbackErrorText);
    public string CommentOnLineLabel => SelectedLine is { Number.Length: > 0 } row
        ? MobileLangResources.Format(MobileLangResourceKind.DiffCommentOnLineAction, row.Number)
        : MobileLangResources.Get(MobileLangResourceKind.DiffCommentOnSelectedLineAction);
    public string SelectedLineContext => SelectedLine is { } row
        ? (row.Number.Length > 0 ? $"{Change.Path}:{row.Number}" : Change.Path)
        : Change.Path;

    /// <summary>True when this diff represents a renamed file (rendered with an arrow icon beside the old path).</summary>
    public bool IsRename => Change.OriginalPath is { Length: > 0 };
    /// <summary>Under the title: the folder (the old path for a rename) and the counts once read.</summary>
    public string Subtitle => Change.OriginalPath is { Length: > 0 } original ? original : Change.Folder.Length > 0 ? Change.Folder : Project.Name;
    public bool HasMessage => Message is not null;
    public bool ShowRetryButton => HasMessage && _loadFailed && !IsLoading;
    public bool IsCapped => CappedText is not null;
    public bool HasAdded => AddedText is not null;
    public bool HasRemoved => RemovedText is not null;
    public TextWrapping Wrapping => IsWrapped ? TextWrapping.Wrap : TextWrapping.NoWrap;
    public ScrollBarVisibility HorizontalScroll => IsWrapped ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;

    [RelayCommand]
    private async Task RetryAsync()
    {
        if (IsLoading || _lifetime.IsCancellationRequested) return;
        _loadFailed = false;
        Message = null;
        await LoadAsync();
    }

    public async Task LoadAsync()
    {
        _loadFailed = false;
        IsLoading = true;
        OnPropertyChanged(nameof(ShowRetryButton));
        try
        {
            var diff = await _workspace.GetDiffAsync(Project, WorkspacePath, Change, _lifetime.Token);
            if (_lifetime.IsCancellationRequested) return;
            Message = diff.Kind switch
            {
                RemoteDiffKind.Binary => MobileLangResources.Get(MobileLangResourceKind.DiffBinary),
                RemoteDiffKind.TooLarge => MobileLangResources.Get(MobileLangResourceKind.DiffTooLarge),
                RemoteDiffKind.Empty => MobileLangResources.Get(MobileLangResourceKind.DiffEmpty),
                _ => null,
            };
            if (diff.Kind != RemoteDiffKind.Text) return;
            AddedText = diff.Added > 0 ? "+" + diff.Added.ToString(CultureInfo.InvariantCulture) : null;
            RemovedText = diff.Removed > 0 ? "−" + diff.Removed.ToString(CultureInfo.InvariantCulture) : null;
            // The host keeps at most 5000 lines; the page shows as many as the file viewer does.
            var shown = diff.Lines.Take(FileViewerViewModel.MaxLines).ToList();
            NumberWidth = CodeLines.NumberWidth(shown.Select(line => line.NewNumber ?? line.OldNumber ?? 0).DefaultIfEmpty(0).Max());
            Lines = [.. shown.Select(RowOf)];
            var total = Math.Max(diff.TotalLines, diff.Lines.Count);
            CappedText = total > shown.Count
                ? string.Format(MobileLangResources.Get(MobileLangResourceKind.LinesCapped), shown.Count, total)
                : null;
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException e)
        {
            if (!_lifetime.IsCancellationRequested)
            {
                _loadFailed = true;
                Message = e.Message;
            }
        }
        finally
        {
            if (!_lifetime.IsCancellationRequested)
            {
                IsLoading = false;
                OnPropertyChanged(nameof(ShowRetryButton));
            }
        }
    }

    private bool _disposed;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    [RelayCommand]
    private void Back() => _navigator.Back();

    [RelayCommand]
    private void ToggleWrap() => IsWrapped = !IsWrapped;

    [RelayCommand]
    private void OpenLineFeedback()
    {
        if (!HasSelectedCommentableLine) return;
        FeedbackErrorText = null;
        IsLineFeedbackOpen = true;
    }

    [RelayCommand]
    private async Task SendLineFeedbackAsync()
    {
        if (!CanSendLineFeedback || SelectedLine is not { } line) return;
        IsSendingLineFeedback = true;
        FeedbackErrorText = null;
        try
        {
            var snippet = line.Text.Trim();
            if (snippet.Length > 120) snippet = snippet[..120] + "…";
            var prompt = $"[{SelectedLineContext}] `{snippet}`\n{LineFeedbackText.Trim()}";

            var session = Project.Sessions
                .Where(s => s.IsGui && (string.IsNullOrWhiteSpace(WorkspacePath) || string.Equals(RemoteFolders.WorkspacePathOf(s), WorkspacePath, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(s => s.Activity != SessionActivity.Idle)
                .FirstOrDefault()
                ?? Project.Sessions.FirstOrDefault(s => s.IsGui);

            if (session is not null && session.IsGui && _workspace.SupportsConversations(Project.Host))
            {
                using var conv = await _workspace.OpenConversationAsync(session, _lifetime.Token);
                await conv.SendAsync(prompt, cancellationToken: _lifetime.Token);
                LineFeedbackText = "";
                IsLineFeedbackOpen = false;
                _navigator.ShowSession(session);
                return;
            }

            var agentId = Project.Host.Agents.FirstOrDefault()?.Id ?? "claude";
            var created = await _workspace.CreateSessionAsync(
                Project,
                new NewSessionRequest(agentId, Model: null, Effort: null, Prompt: prompt, LaunchAsGui: true),
                _lifetime.Token);
            LineFeedbackText = "";
            IsLineFeedbackOpen = false;
            _navigator.ShowSession(created);
        }
        catch (IOException ex)
        {
            FeedbackErrorText = string.IsNullOrWhiteSpace(ex.Message)
                ? MobileLangResources.Get(MobileLangResourceKind.StatusError)
                : ex.Message;
        }
        finally
        {
            IsSendingLineFeedback = false;
        }
    }

    // One number per line: the new file's, or the old one's for a removed line. Two columns do not fit a phone.
    private static DiffLineRow RowOf(RemoteDiffLine line) => line.Kind switch
    {
        RemoteDiffLineKind.Hunk or RemoteDiffLineKind.Note => new(line.Kind, "", "", CodeLines.Shown(line.Text)),
        RemoteDiffLineKind.Added => new(line.Kind, Number(line.NewNumber), "+", CodeLines.Shown(line.Text)),
        RemoteDiffLineKind.Removed => new(line.Kind, Number(line.OldNumber), "-", CodeLines.Shown(line.Text)),
        _ => new(line.Kind, Number(line.NewNumber), " ", CodeLines.Shown(line.Text)),
    };

    private static string Number(int? number) => number?.ToString(CultureInfo.InvariantCulture) ?? "";

    partial void OnMessageChanged(string? value)
    {
        OnPropertyChanged(nameof(HasMessage));
        OnPropertyChanged(nameof(ShowRetryButton));
    }
    partial void OnCappedTextChanged(string? value) => OnPropertyChanged(nameof(IsCapped));
    partial void OnAddedTextChanged(string? value) => OnPropertyChanged(nameof(HasAdded));
    partial void OnRemovedTextChanged(string? value) => OnPropertyChanged(nameof(HasRemoved));

    partial void OnIsWrappedChanged(bool value)
    {
        OnPropertyChanged(nameof(Wrapping));
        OnPropertyChanged(nameof(HorizontalScroll));
    }
}
