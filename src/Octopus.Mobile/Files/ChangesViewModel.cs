using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;

namespace Octopus.Mobile.Files;

/// <summary>
/// The uncommitted changes of a project's folder or branch workspace (design/ui/移动端功能扩展方案.html, ⑤ "改动审阅"):
/// each file with what happened to it and how many lines came and went; a file opens its diff. Read-only: nothing is
/// staged or committed from the phone.
/// </summary>
public sealed partial class ChangesViewModel : ObservableObject, IDisposable
{
    /// <summary>The counts of at most this many files are read one diff at a time; the rest show without them.</summary>
    public const int MaxCounted = 60;
    private const int SearchThreshold = 12;

    private readonly IRemoteWorkspace _workspace;
    private readonly INavigator _navigator;
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _countCts;
    private IReadOnlyList<ChangeRowViewModel> _allRows = [];
    private int _loads;

    /// <param name="workspacePath">The branch workspace's folder; null for the project's own.</param>
    public ChangesViewModel(RemoteProject project, string? workspacePath, IRemoteWorkspace workspace, INavigator navigator)
    {
        Project = project;
        WorkspacePath = workspacePath;
        _workspace = workspace;
        _navigator = navigator;
        IsRepository = true;
    }

    public RemoteProject Project { get; }
    public string? WorkspacePath { get; }

    [ObservableProperty] public partial bool IsLoading { get; private set; }
    /// <summary>Pulled down to refresh: the list stays while it is read again.</summary>
    [ObservableProperty] public partial bool IsRefreshing { get; set; }
    [ObservableProperty] public partial string? ErrorText { get; private set; }
    [ObservableProperty] public partial bool IsRepository { get; private set; }
    [ObservableProperty] public partial string? Branch { get; private set; }
    [ObservableProperty] public partial string SearchQuery { get; set; } = "";
    /// <summary>Intent category filter: 0 = All, 1 = CoreSource, 2 = Test, 3 = ConfigSensitive, 4 = DocsStyle.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFilterAll), nameof(IsFilterCore), nameof(IsFilterTests), nameof(IsFilterSensitive), nameof(IsFilterDocs))]
    public partial int SelectedCategoryFilter { get; set; }
    /// <summary>Atomically swapped row list bound to the virtualized <c>ListBox</c> (avoids N per-item collection events).</summary>
    [ObservableProperty] public partial IReadOnlyList<ChangeRowViewModel> Rows { get; private set; } = [];

    // Phase 2 Review feedback sheet & cross-device fetch-back state (§4.4)
    [ObservableProperty] public partial bool IsFeedbackOpen { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSendFeedback))]
    public partial string FeedbackText { get; set; } = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSendFeedback))]
    public partial bool IsSendingFeedback { get; private set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActionNotice))]
    public partial string? ActionNoticeText { get; private set; }
    [ObservableProperty] public partial bool IsFetchingBack { get; private set; }

    /// <summary>Under the title: the project and the branch.</summary>
    public string Subtitle => Branch is { Length: > 0 } branch ? $"{Project.Name} · {branch}" : Project.Name;
    public string CountText => string.Format(MobileLangResources.Get(MobileLangResourceKind.ChangesCount), Rows.Count);
    public bool HasError => !string.IsNullOrEmpty(ErrorText);
    public bool CanRefresh => !IsLoading && !IsRefreshing;
    public bool HasAnyRows => _allRows.Count > 0;
    public bool HasRows => Rows.Count > 0;
    public bool IsEmpty => !IsLoading && !HasError && IsRepository && _allRows.Count == 0;
    public bool IsSearchEmpty => !IsLoading && !HasError && IsRepository && _allRows.Count > 0 && Rows.Count == 0;
    public bool IsNotRepository => !IsLoading && !HasError && !IsRepository;
    public bool ShowSearch => !IsLoading && !HasError && (_allRows.Count > SearchThreshold || !string.IsNullOrEmpty(SearchQuery));
    public bool HasActionNotice => !string.IsNullOrWhiteSpace(ActionNoticeText);
    public bool CanSendFeedback => !IsSendingFeedback && !string.IsNullOrWhiteSpace(FeedbackText);

    // L1 Intent overview & category breakdown (§4.4)
    public int CoreCount => _allRows.Count(r => r.ImpactCategory == ChangeImpactCategory.CoreSource);
    public int TestCount => _allRows.Count(r => r.ImpactCategory == ChangeImpactCategory.Test);
    public int SensitiveCount => _allRows.Count(r => r.ImpactCategory == ChangeImpactCategory.ConfigSensitive);
    public int DocsCount => _allRows.Count(r => r.ImpactCategory == ChangeImpactCategory.DocsStyle);
    public bool ShowIntentSummary => !IsLoading && !HasError && IsRepository && _allRows.Count > 0;
    public bool HasSensitiveChanges => SensitiveCount > 0;
    public string SensitiveWarningText
    {
        get
        {
            if (SensitiveCount == 0) return "";
            var names = string.Join(", ", _allRows.Where(r => r.IsSensitive).Take(3).Select(r => r.Name));
            return MobileLangResources.Format(MobileLangResourceKind.ChangesSensitiveWarning, SensitiveCount, names);
        }
    }
    public string FilterAllLabel => MobileLangResources.Format(MobileLangResourceKind.ChangesCategoryAll, _allRows.Count);
    public string FilterCoreLabel => MobileLangResources.Format(MobileLangResourceKind.ChangesCategoryCore, CoreCount);
    public string FilterTestsLabel => MobileLangResources.Format(MobileLangResourceKind.ChangesCategoryTests, TestCount);
    public string FilterSensitiveLabel => MobileLangResources.Format(MobileLangResourceKind.ChangesCategorySensitive, SensitiveCount);
    public string FilterDocsLabel => MobileLangResources.Format(MobileLangResourceKind.ChangesCategoryDocs, DocsCount);
    public bool HasCoreRows => CoreCount > 0;
    public bool HasTestRows => TestCount > 0;
    public bool HasSensitiveRows => SensitiveCount > 0;
    public bool HasDocsRows => DocsCount > 0;
    public bool IsFilterAll => SelectedCategoryFilter == 0;
    public bool IsFilterCore => SelectedCategoryFilter == (int)ChangeImpactCategory.CoreSource;
    public bool IsFilterTests => SelectedCategoryFilter == (int)ChangeImpactCategory.Test;
    public bool IsFilterSensitive => SelectedCategoryFilter == (int)ChangeImpactCategory.ConfigSensitive;
    public bool IsFilterDocs => SelectedCategoryFilter == (int)ChangeImpactCategory.DocsStyle;

    // L3 Bottom review closure actions
    public RemoteBranchWorkspace? TargetBranchWorkspace => string.IsNullOrWhiteSpace(WorkspacePath)
        ? null
        : Project.Workspaces.FirstOrDefault(w => string.Equals(w.Path, WorkspacePath, StringComparison.OrdinalIgnoreCase));
    public bool CanFetchBack => TargetBranchWorkspace is { IsOnOtherDevice: true };
    public bool ShowReviewActionBar => ShowIntentSummary;

    /// <summary>Reads the changes; the line counts the host did not give come after, file by file.</summary>
    public async Task LoadAsync()
    {
        var load = ++_loads;
        CancelPendingCounts();
        // A first load shows the spinner; a refresh keeps the list until the new one is there.
        IsLoading = _allRows.Count == 0;
        ErrorText = null;
        Refresh();
        try
        {
            var changes = await _workspace.GetChangesAsync(Project, WorkspacePath, _lifetime.Token);
            if (load != _loads || _lifetime.IsCancellationRequested) return;
            IsRepository = changes.IsRepository;
            Branch = changes.Branch;
            var built = new ChangeRowViewModel[changes.Changes.Count];
            for (var i = 0; i < changes.Changes.Count; i++) built[i] = new ChangeRowViewModel(changes.Changes[i], Open);
            _allRows = built;
            ApplyFilter();
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (IOException e)
        {
            if (load != _loads) return;
            _allRows = [];
            Rows = [];
            ErrorText = e.Message;
        }
        finally
        {
            if (load == _loads && !_lifetime.IsCancellationRequested)
            {
                IsLoading = false;
                IsRefreshing = false;
                Refresh();
            }
        }
        if (load == _loads && !_lifetime.IsCancellationRequested) await CountAsync(load);
    }

    public void Dispose()
    {
        CancelPendingCounts();
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    [RelayCommand]
    private void Back() => _navigator.Back();

    [RelayCommand]
    private Task RefreshAsync() => LoadAsync();

    [RelayCommand]
    private void SelectCategory(string? category)
    {
        if (int.TryParse(category, out var idx))
        {
            SelectedCategoryFilter = idx;
        }
    }

    [RelayCommand]
    private void OpenFeedback()
    {
        ActionNoticeText = null;
        IsFeedbackOpen = true;
    }

    [RelayCommand]
    private async Task SendFeedbackAsync()
    {
        if (!CanSendFeedback) return;
        IsSendingFeedback = true;
        ActionNoticeText = null;
        try
        {
            var note = FeedbackText.Trim();
            var changedNames = string.Join(", ", Rows.Take(6).Select(r => r.Change.Path));
            var prompt = string.IsNullOrEmpty(changedNames)
                ? note
                : $"[{Subtitle}] ({changedNames})\n{note}";

            var session = FindPreferredProjectSession();
            if (session is not null && session.IsGui && _workspace.SupportsConversations(Project.Host))
            {
                using var conv = await _workspace.OpenConversationAsync(session, _lifetime.Token);
                await conv.SendAsync(prompt, cancellationToken: _lifetime.Token);
                FeedbackText = "";
                IsFeedbackOpen = false;
                _navigator.ShowSession(session);
                return;
            }

            var agentId = Project.Host.Agents.FirstOrDefault()?.Id ?? "claude";
            var created = await _workspace.CreateSessionAsync(
                Project,
                new NewSessionRequest(agentId, Model: null, Effort: null, Prompt: prompt, WorkspaceId: TargetBranchWorkspace?.Id, LaunchAsGui: true),
                _lifetime.Token);
            FeedbackText = "";
            IsFeedbackOpen = false;
            _navigator.ShowSession(created);
        }
        catch (IOException ex)
        {
            ActionNoticeText = string.IsNullOrWhiteSpace(ex.Message)
                ? MobileLangResources.Get(MobileLangResourceKind.StatusError)
                : ex.Message;
        }
        finally
        {
            IsSendingFeedback = false;
        }
    }

    [RelayCommand]
    private async Task FetchBackAsync()
    {
        if (IsFetchingBack || TargetBranchWorkspace is not { IsOnOtherDevice: true } ws) return;
        IsFetchingBack = true;
        ActionNoticeText = null;
        try
        {
            var result = await _workspace.FetchBackWorkspaceAsync(Project, ws, commitDirty: true, _lifetime.Token);
            ActionNoticeText = result.Succeeded
                ? MobileLangResources.Get(MobileLangResourceKind.ChangesFetchBackSuccess)
                : (!string.IsNullOrWhiteSpace(result.Error) ? result.Error : MobileLangResources.Get(MobileLangResourceKind.StatusError));
        }
        catch (IOException ex)
        {
            ActionNoticeText = string.IsNullOrWhiteSpace(ex.Message)
                ? MobileLangResources.Get(MobileLangResourceKind.StatusError)
                : ex.Message;
        }
        finally
        {
            IsFetchingBack = false;
        }
    }

    private RemoteSession? FindPreferredProjectSession() =>
        Project.Sessions
            .Where(s => s.IsGui && (string.IsNullOrWhiteSpace(WorkspacePath) || string.Equals(RemoteFolders.WorkspacePathOf(s), WorkspacePath, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(s => s.Activity != SessionActivity.Idle)
            .FirstOrDefault()
        ?? Project.Sessions.FirstOrDefault(s => s.IsGui);

    private void Open(ChangeRowViewModel row)
    {
        // A new folder has no diff: its files are what there is to see.
        if (row.Change.IsDirectory) _navigator.ShowFiles(Project, row.Change.FullPath);
        else _navigator.ShowDiff(Project, WorkspacePath, row.Change);
    }

    // The host's status has no line counts: each file's diff tells them, a few at a time, while the list is already there.
    private async Task CountAsync(int load)
    {
        var pending = _allRows.Where(row => !row.HasCounts && !row.Change.IsDirectory).Take(MaxCounted).ToList();
        if (pending.Count == 0) return;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _countCts = cts;
        var token = cts.Token;
        using var gate = new SemaphoreSlim(3);
        try
        {
            await Task.WhenAll(pending.Select(async row =>
            {
                await gate.WaitAsync(token);
                try
                {
                    if (load != _loads || token.IsCancellationRequested) return;
                    var diff = await _workspace.GetDiffAsync(Project, WorkspacePath, row.Change, token);
                    if (load == _loads && !token.IsCancellationRequested && diff.Kind == RemoteDiffKind.Text)
                        row.SetCounts(diff.Added, diff.Removed);
                }
                catch (Exception e) when (e is IOException or OperationCanceledException)
                {
                    // Without counts the row is still right; its diff page says what is wrong.
                }
                finally
                {
                    gate.Release();
                }
            }));
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(_countCts, cts)) _countCts = null;
            cts.Dispose();
        }
    }

    private void CancelPendingCounts()
    {
        var previous = Interlocked.Exchange(ref _countCts, null);
        try { previous?.Cancel(); } catch (ObjectDisposedException) { }
    }

    partial void OnSearchQueryChanged(string value)
    {
        ApplyFilter();
        Refresh();
    }

    partial void OnSelectedCategoryFilterChanged(int value)
    {
        ApplyFilter();
        Refresh();
    }

    private void ApplyFilter()
    {
        var query = SearchQuery.Trim();
        var filterCategory = SelectedCategoryFilter;
        if (query.Length == 0 && filterCategory == 0)
        {
            Rows = _allRows;
            return;
        }
        var filtered = new List<ChangeRowViewModel>();
        foreach (var row in _allRows)
        {
            if (filterCategory != 0 && (int)row.ImpactCategory != filterCategory) continue;
            if (query.Length > 0
                && !row.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !row.Change.Path.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            filtered.Add(row);
        }
        Rows = filtered;
    }

    private void Refresh()
    {
        OnPropertyChanged(nameof(CountText));
        OnPropertyChanged(nameof(CanRefresh));
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(HasAnyRows));
        OnPropertyChanged(nameof(HasRows));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(IsSearchEmpty));
        OnPropertyChanged(nameof(IsNotRepository));
        OnPropertyChanged(nameof(ShowSearch));
        OnPropertyChanged(nameof(CoreCount));
        OnPropertyChanged(nameof(TestCount));
        OnPropertyChanged(nameof(SensitiveCount));
        OnPropertyChanged(nameof(DocsCount));
        OnPropertyChanged(nameof(ShowIntentSummary));
        OnPropertyChanged(nameof(HasSensitiveChanges));
        OnPropertyChanged(nameof(SensitiveWarningText));
        OnPropertyChanged(nameof(FilterAllLabel));
        OnPropertyChanged(nameof(FilterCoreLabel));
        OnPropertyChanged(nameof(FilterTestsLabel));
        OnPropertyChanged(nameof(FilterSensitiveLabel));
        OnPropertyChanged(nameof(FilterDocsLabel));
        OnPropertyChanged(nameof(HasCoreRows));
        OnPropertyChanged(nameof(HasTestRows));
        OnPropertyChanged(nameof(HasSensitiveRows));
        OnPropertyChanged(nameof(HasDocsRows));
        OnPropertyChanged(nameof(CanFetchBack));
        OnPropertyChanged(nameof(ShowReviewActionBar));
    }

    partial void OnBranchChanged(string? value) => OnPropertyChanged(nameof(Subtitle));
}

/// <summary>One changed file: a letter for what happened (M, A, D, R, !), its name and folder, and the line counts.</summary>
public sealed partial class ChangeRowViewModel : ObservableObject
{
    private readonly Action<ChangeRowViewModel> _open;

    public ChangeRowViewModel(RemoteChange change, Action<ChangeRowViewModel> open)
    {
        Change = change;
        _open = open;
        ImpactCategory = ChangeImpactClassifier.Classify(change.Path);
        IsSensitive = ImpactCategory == ChangeImpactCategory.ConfigSensitive;
        if (change is { Added: { } added, Removed: { } removed }) SetCounts(added, removed);
    }

    public RemoteChange Change { get; }
    public ChangeImpactCategory ImpactCategory { get; }
    public bool IsSensitive { get; }
    public string Name => Change.Name;

    /// <summary>The folder, and whether the change is staged or a whole new folder.</summary>
    public string? Subtitle => string.Join(" · ", new[]
    {
        Change.Folder,
        Change.IsDirectory ? MobileLangResources.Get(MobileLangResourceKind.ChangesNewFolder) : null,
        Change.IsStaged ? MobileLangResources.Get(MobileLangResourceKind.ChangesStaged) : null,
    }.Where(part => !string.IsNullOrEmpty(part))) is { Length: > 0 } text ? text : null;

    /// <summary>A new file reads as added, tracked by git or not (design: M and A).</summary>
    public string Badge => Change.Kind switch
    {
        RemoteChangeKind.Added or RemoteChangeKind.Untracked => "A",
        RemoteChangeKind.Deleted => "D",
        RemoteChangeKind.Renamed => "R",
        RemoteChangeKind.Conflicted => "!",
        _ => "M",
    };

    public bool IsAdded => Change.Kind is RemoteChangeKind.Added or RemoteChangeKind.Untracked;
    public bool IsModified => Change.Kind is RemoteChangeKind.Modified or RemoteChangeKind.Renamed;
    public bool IsRemoved => Change.Kind is RemoteChangeKind.Deleted or RemoteChangeKind.Conflicted;

    [ObservableProperty] public partial bool HasCounts { get; private set; }
    [ObservableProperty] public partial string? AddedText { get; private set; }
    [ObservableProperty] public partial string? RemovedText { get; private set; }
    public bool HasAdded => AddedText is not null;
    public bool HasRemoved => RemovedText is not null;

    /// <summary>"+42" and "−118"; a zero is left out.</summary>
    public void SetCounts(int added, int removed)
    {
        AddedText = added > 0 ? "+" + added.ToString(CultureInfo.InvariantCulture) : null;
        RemovedText = removed > 0 ? "−" + removed.ToString(CultureInfo.InvariantCulture) : null;
        HasCounts = true;
        OnPropertyChanged(nameof(HasAdded));
        OnPropertyChanged(nameof(HasRemoved));
    }

    [RelayCommand]
    private void Open() => _open(this);
}
