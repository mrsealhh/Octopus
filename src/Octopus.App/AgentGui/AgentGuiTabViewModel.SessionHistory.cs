using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Agents.Sessions;
using Octopus.App.Localization;
using Octopus.Core.Agents;
using Octopus.Core.Projects;

namespace Octopus.App.AgentGui;

public sealed partial class AgentGuiTabViewModel
{
    private const int MaxSessionMetadataCacheEntries = 512;
    private const int MaxProjectScopeAutoPages = 5;

    /// <summary>Saved ACP sessions fetched via <c>session/list</c> (or local fallback).</summary>
    public ObservableCollection<AcpSessionListEntryViewModel> RemoteSessions { get; } = [];

    /// <summary>Filtered, sorted, and workspace-grouped sessions rendered in the session history panel.</summary>
    public ObservableCollection<AcpSessionWorkspaceGroupViewModel> FilteredSessionGroups { get; } = [];

    /// <summary>Raised when a session history action requests copying plain text (session ID or workspace path) to the clipboard.</summary>
    public event EventHandler<string>? CopyTextRequested;

    [ObservableProperty] public partial bool IsSessionHistoryOpen { get; set; }
    [ObservableProperty] public partial bool IsLoadingSessionHistory { get; private set; }
    [ObservableProperty] public partial bool IsLoadingMoreSessionHistory { get; private set; }
    [ObservableProperty] public partial bool IsEnrichingSessionHistory { get; private set; }
    [ObservableProperty] public partial string? SessionHistoryNextCursor { get; private set; }
    [ObservableProperty] public partial string? SessionHistoryError { get; private set; }
    [ObservableProperty] public partial string? SessionHistoryScopeNotice { get; private set; }
    [ObservableProperty] public partial DateTimeOffset? SessionHistoryRefreshedAt { get; private set; }
    [ObservableProperty] public partial SessionHistoryScope SessionHistoryScope { get; set; } = SessionHistoryScope.Workspace;
    [ObservableProperty] public partial SessionHistorySortMode SessionHistorySort { get; set; } = SessionHistorySortMode.UpdatedDesc;
    [ObservableProperty] public partial string SessionHistorySearchQuery { get; set; } = "";

    private readonly ConcurrentDictionary<(string AgentId, string SessionId), AgentSessionInfo> _sessionMetadataCache = new();
    private readonly Dictionary<string, bool> _sessionGroupExpandedStates = new(
        OperatingSystem.IsMacOS() || OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private int _sessionHistoryEpoch;
    private int _sessionEnrichGeneration;
    private bool _sessionHistoryFailedOnLoadMore;
    private int _filteredSessionCount;
    private int _visibleScopeTotalCount;
    private CancellationTokenSource? _sessionFetchCts;
    private CancellationTokenSource? _sessionEnrichCts;

    /// <summary>Clock used for relative timestamps in the session history panel (overridable in unit tests).</summary>
    internal TimeProvider SessionHistoryClock { get; set; } = TimeProvider.System;

    /// <summary>Latest background metadata enrichment task, exposed for deterministic unit tests.</summary>
    internal Task? LastSessionHistoryEnrichmentTask { get; private set; }

    public bool CanListSessions => !IsConnecting
        && (_session?.Initialized?.AgentCapabilities.SessionCapabilities.SupportsList == true
            || (_agentSessions?.CanRead(AgentId) == true
                && _session?.Initialized?.AgentCapabilities.LoadSession == true));

    public bool HasRemoteSessions => RemoteSessions.Count > 0;
    public bool HasFilteredSessions => FilteredSessionGroups.Count > 0;
    public bool HasMoreSessionHistory => !string.IsNullOrWhiteSpace(SessionHistoryNextCursor);
    public bool CanLoadMoreSessionHistory => HasMoreSessionHistory && !IsLoadingSessionHistory && !IsLoadingMoreSessionHistory;
    public bool HasSessionHistoryError => !string.IsNullOrWhiteSpace(SessionHistoryError);
    public bool HasSessionHistoryScopeNotice => !string.IsNullOrWhiteSpace(SessionHistoryScopeNotice);
    public bool HasSessionHistorySearchQuery => !string.IsNullOrWhiteSpace(SessionHistorySearchQuery);
    public bool ShowEmptyRemoteSessions => !IsLoadingSessionHistory && !HasSessionHistoryError && _visibleScopeTotalCount == 0 && !HasMoreSessionHistory;
    public bool ShowEmptySessionHistorySearch => !IsLoadingSessionHistory && !HasSessionHistoryError && _visibleScopeTotalCount > 0 && FilteredSessionGroups.Count == 0;
    public bool ShowSwitchToAllScopeAction => ShowEmptyRemoteSessions && SessionHistoryScope != SessionHistoryScope.All;
    public bool ShowInitialSessionHistoryLoading => IsLoadingSessionHistory && !HasRemoteSessions;

    public bool IsSessionHistoryScopeWorkspace => SessionHistoryScope == SessionHistoryScope.Workspace;
    public bool IsSessionHistoryScopeProject => SessionHistoryScope == SessionHistoryScope.Project;
    public bool IsSessionHistoryScopeAll => SessionHistoryScope == SessionHistoryScope.All;

    public bool IsSessionHistorySortUpdated => SessionHistorySort == SessionHistorySortMode.UpdatedDesc;
    public bool IsSessionHistorySortTitle => SessionHistorySort == SessionHistorySortMode.TitleAsc;
    public bool IsSessionHistorySortMessages => SessionHistorySort == SessionHistorySortMode.MessagesDesc;

    public int TotalSessionCount => _visibleScopeTotalCount;
    public int FilteredSessionCount => _filteredSessionCount;

    public string SessionHistorySortLabel => SessionHistorySort switch
    {
        SessionHistorySortMode.TitleAsc => AppLangResources.Get(AppLangResourceKind.AgentGuiSessionHistorySortTitle),
        SessionHistorySortMode.MessagesDesc => AppLangResources.Get(AppLangResourceKind.AgentGuiSessionHistorySortMessages),
        _ => AppLangResources.Get(AppLangResourceKind.AgentGuiSessionHistorySortUpdated),
    };

    public string SessionHistoryStatusText
    {
        get
        {
            if (IsLoadingSessionHistory)
            {
                return HasRemoteSessions ? AppLangResources.Get(AppLangResourceKind.AgentGuiSessionHistoryRefreshing) : "";
            }
            if (IsEnrichingSessionHistory)
            {
                return AppLangResources.Get(AppLangResourceKind.AgentGuiSessionHistoryEnriching);
            }
            if (SessionHistoryRefreshedAt is { } refreshed)
            {
                var rel = SessionHistoryMetadataHelper.FormatRelativeTime(refreshed, SessionHistoryClock.GetUtcNow());
                return AppLangResources.Format(AppLangResourceKind.AgentGuiSessionHistoryRefreshedAt, rel);
            }
            return "";
        }
    }

    public bool HasSessionHistoryStatusText => !string.IsNullOrEmpty(SessionHistoryStatusText);

    public string SessionHistoryCountText => HasSessionHistorySearchQuery
        ? AppLangResources.Format(AppLangResourceKind.AgentGuiSessionHistoryFilteredCount, _filteredSessionCount, _visibleScopeTotalCount)
        : AppLangResources.Format(AppLangResourceKind.AgentGuiSessionHistoryCount, _visibleScopeTotalCount);

    public string SessionHistoryEmptyText => SessionHistoryScope switch
    {
        SessionHistoryScope.Project => AppLangResources.Get(AppLangResourceKind.AgentGuiSessionHistoryEmptyProject),
        SessionHistoryScope.All => AppLangResources.Get(AppLangResourceKind.AgentGuiSessionHistoryEmptyAll),
        _ => AppLangResources.Get(AppLangResourceKind.AgentGuiSessionHistoryEmpty),
    };

    partial void OnIsSessionHistoryOpenChanged(bool value)
    {
        if (value)
        {
            RefreshSessionHistoryRelativeTimes();
            _ = RefreshSessionHistoryAsync();
        }
        else
        {
            CancelPendingSessionFetch();
        }
    }

    partial void OnSessionHistoryNextCursorChanged(string? value)
    {
        OnPropertyChanged(nameof(HasMoreSessionHistory));
        OnPropertyChanged(nameof(CanLoadMoreSessionHistory));
        OnPropertyChanged(nameof(ShowEmptyRemoteSessions));
        OnPropertyChanged(nameof(ShowSwitchToAllScopeAction));
        LoadMoreSessionHistoryCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsLoadingSessionHistoryChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowEmptyRemoteSessions));
        OnPropertyChanged(nameof(ShowEmptySessionHistorySearch));
        OnPropertyChanged(nameof(ShowSwitchToAllScopeAction));
        OnPropertyChanged(nameof(ShowInitialSessionHistoryLoading));
        OnPropertyChanged(nameof(CanLoadMoreSessionHistory));
        OnPropertyChanged(nameof(SessionHistoryStatusText));
        OnPropertyChanged(nameof(HasSessionHistoryStatusText));
        LoadMoreSessionHistoryCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsLoadingMoreSessionHistoryChanged(bool value)
    {
        OnPropertyChanged(nameof(CanLoadMoreSessionHistory));
        LoadMoreSessionHistoryCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsEnrichingSessionHistoryChanged(bool value)
    {
        OnPropertyChanged(nameof(SessionHistoryStatusText));
        OnPropertyChanged(nameof(HasSessionHistoryStatusText));
    }

    partial void OnSessionHistoryRefreshedAtChanged(DateTimeOffset? value)
    {
        OnPropertyChanged(nameof(SessionHistoryStatusText));
        OnPropertyChanged(nameof(HasSessionHistoryStatusText));
    }

    partial void OnSessionHistoryErrorChanged(string? value)
    {
        OnPropertyChanged(nameof(HasSessionHistoryError));
        OnPropertyChanged(nameof(ShowEmptyRemoteSessions));
        OnPropertyChanged(nameof(ShowEmptySessionHistorySearch));
        OnPropertyChanged(nameof(ShowSwitchToAllScopeAction));
    }

    partial void OnSessionHistoryScopeNoticeChanged(string? value)
    {
        OnPropertyChanged(nameof(HasSessionHistoryScopeNotice));
    }

    partial void OnSessionHistoryScopeChanged(SessionHistoryScope value)
    {
        OnPropertyChanged(nameof(IsSessionHistoryScopeWorkspace));
        OnPropertyChanged(nameof(IsSessionHistoryScopeProject));
        OnPropertyChanged(nameof(IsSessionHistoryScopeAll));
        OnPropertyChanged(nameof(SessionHistoryEmptyText));
        OnPropertyChanged(nameof(ShowSwitchToAllScopeAction));
        if (CanListSessions && _session is not null)
        {
            _ = RefreshSessionHistoryAsync();
        }
    }

    partial void OnSessionHistorySortChanged(SessionHistorySortMode value)
    {
        OnPropertyChanged(nameof(SessionHistorySortLabel));
        OnPropertyChanged(nameof(IsSessionHistorySortUpdated));
        OnPropertyChanged(nameof(IsSessionHistorySortTitle));
        OnPropertyChanged(nameof(IsSessionHistorySortMessages));
        RebuildFilteredSessionGroups();
    }

    partial void OnSessionHistorySearchQueryChanged(string value)
    {
        OnPropertyChanged(nameof(HasSessionHistorySearchQuery));
        RebuildFilteredSessionGroups();
    }

    [RelayCommand]
    private void SetSessionHistoryScopeWorkspace() => SessionHistoryScope = SessionHistoryScope.Workspace;

    [RelayCommand]
    private void SetSessionHistoryScopeProject() => SessionHistoryScope = SessionHistoryScope.Project;

    [RelayCommand]
    private void SetSessionHistoryScopeAll() => SessionHistoryScope = SessionHistoryScope.All;

    [RelayCommand]
    private void SetSessionHistorySortUpdated() => SessionHistorySort = SessionHistorySortMode.UpdatedDesc;

    [RelayCommand]
    private void SetSessionHistorySortTitle() => SessionHistorySort = SessionHistorySortMode.TitleAsc;

    [RelayCommand]
    private void SetSessionHistorySortMessages() => SessionHistorySort = SessionHistorySortMode.MessagesDesc;

    [RelayCommand]
    private void CycleSessionHistorySort() => SessionHistorySort = SessionHistorySort switch
    {
        SessionHistorySortMode.UpdatedDesc => SessionHistorySortMode.TitleAsc,
        SessionHistorySortMode.TitleAsc => SessionHistorySortMode.MessagesDesc,
        _ => SessionHistorySortMode.UpdatedDesc,
    };

    [RelayCommand]
    private void ClearSessionHistorySearch() => SessionHistorySearchQuery = "";

    [RelayCommand]
    public async Task RefreshSessionHistoryAsync()
    {
        var session = _session;
        if (session is null || !CanListSessions) return;
        var epoch = Interlocked.Increment(ref _sessionHistoryEpoch);
        CancelPendingSessionEnrichment();
        var fetchCt = ResetSessionFetchCts();
        var scope = SessionHistoryScope;
        SetUi(() =>
        {
            if (epoch != Volatile.Read(ref _sessionHistoryEpoch)) return;
            IsLoadingSessionHistory = true;
            IsLoadingMoreSessionHistory = false;
            IsEnrichingSessionHistory = false;
            SessionHistoryNextCursor = null;
            SessionHistoryError = null;
            SessionHistoryScopeNotice = null;
            _sessionHistoryFailedOnLoadMore = false;
        });
        try
        {
            var fetch = await FetchSessionHistoryPageAsync(session, scope, cursor: null, fetchCt);
            fetchCt.ThrowIfCancellationRequested();
            var currentId = session.SessionId;
            var canDelete = session.Initialized?.AgentCapabilities.SessionCapabilities.SupportsDelete == true && !fetch.IsLocalOnly;
            var now = SessionHistoryClock.GetUtcNow();
            var localTitles = CollectOctopusLocalTitles();
            var sessionIds = fetch.Sessions.Select(static s => s.SessionId).ToList();
            var statsById = await FetchPersistedSessionStatsAsync(sessionIds, fetchCt);
            fetchCt.ThrowIfCancellationRequested();

            SetUi(() =>
            {
                if (epoch != Volatile.Read(ref _sessionHistoryEpoch) || !ReferenceEquals(_session, session)) return;
                RemoteSessions.Clear();
                HashSet<string> seen = [with(StringComparer.Ordinal)];
                foreach (var info in fetch.Sessions)
                {
                    if (!seen.Add(info.SessionId)) continue;
                    var entry = CreateSessionHistoryEntry(
                        info,
                        isCurrent: string.Equals(info.SessionId, currentId, StringComparison.Ordinal),
                        canDelete: canDelete,
                        scope: scope,
                        now: now,
                        localTitles: localTitles,
                        statsById: statsById);
                    RemoteSessions.Add(entry);
                }
                SessionHistoryNextCursor = string.IsNullOrWhiteSpace(fetch.NextCursor) ? null : fetch.NextCursor;
                SessionHistoryScopeNotice = fetch.ScopeNotice;
                SessionHistoryRefreshedAt = now;
                RebuildFilteredSessionGroups();

                if (RemoteSessions.Count > 0 && !fetch.IsLocalOnly)
                {
                    ScheduleBackgroundMetadataEnrichment(epoch, session, scope, forceRefreshMutable: true);
                }
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            SetUi(() =>
            {
                if (epoch != Volatile.Read(ref _sessionHistoryEpoch)) return;
                _sessionHistoryFailedOnLoadMore = false;
                SessionHistoryError = ex.Message;
            });
        }
        finally
        {
            SetUi(() =>
            {
                if (epoch != Volatile.Read(ref _sessionHistoryEpoch)) return;
                IsLoadingSessionHistory = false;
            });
        }
    }

    [RelayCommand(CanExecute = nameof(CanLoadMoreSessionHistory))]
    public async Task LoadMoreSessionHistoryAsync()
    {
        var session = _session;
        var cursor = SessionHistoryNextCursor;
        if (session is null || !CanListSessions || IsLoadingSessionHistory || IsLoadingMoreSessionHistory || string.IsNullOrWhiteSpace(cursor))
        {
            return;
        }
        var epoch = Volatile.Read(ref _sessionHistoryEpoch);
        var fetchCt = ResetSessionFetchCts();
        var scope = SessionHistoryScope;
        SetUi(() =>
        {
            if (epoch != Volatile.Read(ref _sessionHistoryEpoch)) return;
            IsLoadingMoreSessionHistory = true;
            SessionHistoryError = null;
            _sessionHistoryFailedOnLoadMore = false;
        });
        try
        {
            var fetch = await FetchSessionHistoryPageAsync(session, scope, cursor: cursor, fetchCt);
            fetchCt.ThrowIfCancellationRequested();
            var currentId = session.SessionId;
            var canDelete = session.Initialized?.AgentCapabilities.SessionCapabilities.SupportsDelete == true && !fetch.IsLocalOnly;
            var now = SessionHistoryClock.GetUtcNow();
            var localTitles = CollectOctopusLocalTitles();
            var sessionIds = fetch.Sessions.Select(static s => s.SessionId).ToList();
            var statsById = await FetchPersistedSessionStatsAsync(sessionIds, fetchCt);
            fetchCt.ThrowIfCancellationRequested();

            SetUi(() =>
            {
                if (epoch != Volatile.Read(ref _sessionHistoryEpoch) || !ReferenceEquals(_session, session)) return;
                var seen = new HashSet<string>(RemoteSessions.Select(static s => s.SessionId), StringComparer.Ordinal);
                var added = 0;
                foreach (var info in fetch.Sessions)
                {
                    if (!seen.Add(info.SessionId)) continue;
                    added++;
                    var entry = CreateSessionHistoryEntry(
                        info,
                        isCurrent: string.Equals(info.SessionId, currentId, StringComparison.Ordinal),
                        canDelete: canDelete,
                        scope: scope,
                        now: now,
                        localTitles: localTitles,
                        statsById: statsById);
                    RemoteSessions.Add(entry);
                }
                var nextCursor = string.IsNullOrWhiteSpace(fetch.NextCursor) ? null : fetch.NextCursor;
                if (string.Equals(nextCursor, cursor, StringComparison.Ordinal) && added == 0)
                {
                    nextCursor = null;
                }
                SessionHistoryNextCursor = nextCursor;
                RebuildFilteredSessionGroups();

                if (added > 0 && !fetch.IsLocalOnly)
                {
                    ScheduleBackgroundMetadataEnrichment(epoch, session, scope, forceRefreshMutable: false);
                }
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            SetUi(() =>
            {
                if (epoch != Volatile.Read(ref _sessionHistoryEpoch)) return;
                _sessionHistoryFailedOnLoadMore = true;
                SessionHistoryError = ex.Message;
            });
        }
        finally
        {
            SetUi(() =>
            {
                if (epoch != Volatile.Read(ref _sessionHistoryEpoch)) return;
                IsLoadingMoreSessionHistory = false;
            });
        }
    }

    [RelayCommand]
    public Task RetrySessionHistoryAsync() =>
        _sessionHistoryFailedOnLoadMore && HasMoreSessionHistory
            ? LoadMoreSessionHistoryAsync()
            : RefreshSessionHistoryAsync();

    public async Task LoadSessionByIdAsync(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;

        var entry = RemoteSessions.FirstOrDefault(s => string.Equals(s.SessionId, sessionId, StringComparison.Ordinal));
        var targetCwd = entry?.Cwd;

        if (!string.IsNullOrWhiteSpace(targetCwd)
            && !SessionHistoryMetadataHelper.PathsEqual(targetCwd, WorkingDirectory))
        {
            var normalizedTarget = SessionHistoryMetadataHelper.NormalizePath(targetCwd);
            if (!Directory.Exists(normalizedTarget))
            {
                SetUi(() =>
                {
                    SessionHistoryError = AppLangResources.Format(
                        AppLangResourceKind.AgentGuiSessionHistoryMissingWorkspace,
                        normalizedTarget);
                });
                return;
            }

            // If this session belongs to another registered local project, switch to that project and open a GUI tab there.
            var otherProject = FindOtherProjectContainingPath(normalizedTarget, out var otherWorkspace);
            if (otherProject is not null)
            {
                IsSessionHistoryOpen = false;
                var launchOpts = BuildInheritedLaunchOptions(AgentSurface.Gui, sessionId: sessionId);
                _projects.SetCurrent(otherProject.Id);
                _opener.OpenAgent(_definition.Id, launchOpts, otherWorkspace?.Id, normalizedTarget);
                return;
            }

            // Same project (e.g. another git worktree or project root) or an external migrated directory:
            // update this tab's working directory so session/load receives the session's real cwd.
            var matchingWorkspace = _project.Workspaces.FirstOrDefault(w =>
                SessionHistoryMetadataHelper.PathsEqual(w.Path, normalizedTarget));
            _item.WorkspaceId = matchingWorkspace?.Id;
            _item.WorkingDirectory = SessionHistoryMetadataHelper.PathsEqual(_project.Path, normalizedTarget)
                ? null
                : normalizedTarget;

            var nextName = SessionHistoryMetadataHelper.WorkspaceDisplayName(normalizedTarget);
            SetUi(() =>
            {
                WorkingDirectory = normalizedTarget;
                WorkingDirectoryName = nextName;
                OnPropertyChanged(nameof(WorkingDirectory));
                OnPropertyChanged(nameof(WorkingDirectoryName));
            });
            _ = _workspaceFileIndex.WarmAsync(normalizedTarget);
        }

        IsSessionHistoryOpen = false;
        if (IsTurnActive || _isTurnActive) await CancelTurnAsync();
        ClearEditingTurnState(restoreDraft: false);
        _latestSessionCursorId = null;
        ResetStatsForNewSession();
        PersistAcpSessionId(sessionId);
        _item.AcpSessionId = sessionId;
        DisposeAndClearTimeline();
        ResetOrchestrationState();
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(HasTimeline));
        await ConnectAsync();
    }

    private Project? FindOtherProjectContainingPath(string normalizedTarget, out ProjectWorkspace? matchedWorkspace)
    {
        matchedWorkspace = null;
        foreach (var candidate in _projects.Projects)
        {
            if (candidate.Id == _project.Id || !ProjectLocation.IsOnThisComputer(candidate)) continue;
            var ws = candidate.Workspaces.FirstOrDefault(w => SessionHistoryMetadataHelper.PathsEqual(w.Path, normalizedTarget));
            if (ws is not null)
            {
                matchedWorkspace = ws;
                return candidate;
            }
            if (SessionHistoryMetadataHelper.PathsEqual(candidate.Path, normalizedTarget))
            {
                return candidate;
            }
        }
        return null;
    }

    private async Task DeleteRemoteSessionAsync(string sessionId)
    {
        if (_session is null || string.IsNullOrWhiteSpace(sessionId)) return;
        try
        {
            await _session.DeleteSessionAsync(sessionId);
            SetUi(() =>
            {
                var found = RemoteSessions.FirstOrDefault(s => string.Equals(s.SessionId, sessionId, StringComparison.Ordinal));
                if (found is not null) RemoteSessions.Remove(found);
                RebuildFilteredSessionGroups();
            });
        }
        catch (Exception ex)
        {
            SetUi(() =>
            {
                SessionHistoryError = ex.Message;
            });
        }
    }

    private sealed record SessionHistoryFetchPage(
        IReadOnlyList<AcpSessionInfo> Sessions,
        string? NextCursor,
        string? ScopeNotice = null,
        bool IsLocalOnly = false);

    private async Task<SessionHistoryFetchPage> FetchSessionHistoryPageAsync(
        IAcpSession session,
        SessionHistoryScope scope,
        string? cursor,
        CancellationToken cancellationToken)
    {
        var supportsAcpList = session.Initialized?.AgentCapabilities.SessionCapabilities.SupportsList == true;
        if (!supportsAcpList)
        {
            var localOnly = await LoadLocalFallbackSessionsAsync(scope, cancellationToken).ConfigureAwait(false);
            return new SessionHistoryFetchPage(localOnly, NextCursor: null, IsLocalOnly: true);
        }

        if (scope == SessionHistoryScope.Workspace)
        {
            var result = await session.ListSessionsAsync(WorkingDirectory, cursor: cursor, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (cursor is null && result.Sessions.Count == 0 && string.IsNullOrWhiteSpace(result.NextCursor))
            {
                var localFallback = await LoadLocalFallbackSessionsAsync(scope, cancellationToken).ConfigureAwait(false);
                if (localFallback.Count > 0)
                {
                    return new SessionHistoryFetchPage(localFallback, NextCursor: null, IsLocalOnly: true);
                }
            }
            return new SessionHistoryFetchPage(result.Sessions, result.NextCursor);
        }

        if (scope == SessionHistoryScope.Project)
        {
            var projectPaths = CollectProjectScopePaths();
            try
            {
                var collected = new List<AcpSessionInfo>();
                HashSet<string> seenIds = [with(StringComparer.Ordinal)];
                var nextCursor = cursor;
                var maxPages = cursor is null ? MaxProjectScopeAutoPages : 1;

                for (var pageIndex = 0; pageIndex < maxPages; pageIndex++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var result = await session.ListSessionsAsync(workingDirectory: null, cursor: nextCursor, cancellationToken: cancellationToken).ConfigureAwait(false);
                    foreach (var s in result.Sessions)
                    {
                        if ((string.IsNullOrWhiteSpace(s.Cwd) || SessionHistoryMetadataHelper.IsPathInProject(s.Cwd, projectPaths))
                            && seenIds.Add(s.SessionId))
                        {
                            collected.Add(s);
                        }
                    }

                    var returnedCursor = string.IsNullOrWhiteSpace(result.NextCursor) ? null : result.NextCursor;
                    if (returnedCursor is null || string.Equals(returnedCursor, nextCursor, StringComparison.Ordinal))
                    {
                        nextCursor = null;
                        break;
                    }
                    nextCursor = returnedCursor;

                    // Stop auto-paging once we have at least one matching project session.
                    if (collected.Count > 0) break;
                }

                if (cursor is null && collected.Count == 0 && nextCursor is null)
                {
                    var localFallback = await LoadLocalFallbackSessionsAsync(scope, cancellationToken).ConfigureAwait(false);
                    if (localFallback.Count > 0)
                    {
                        return new SessionHistoryFetchPage(localFallback, NextCursor: null, IsLocalOnly: true);
                    }
                }
                return new SessionHistoryFetchPage(collected, nextCursor);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception) when (cursor is null)
            {
                // Graceful fallback when an ACP agent requires a non-null cwd.
                var merged = new List<AcpSessionInfo>();
                HashSet<string> seen = [with(StringComparer.Ordinal)];
                foreach (var path in projectPaths)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        var page = await session.ListSessionsAsync(path, cursor: null, cancellationToken: cancellationToken).ConfigureAwait(false);
                        foreach (var info in page.Sessions)
                        {
                            if (seen.Add(info.SessionId))
                            {
                                if (string.IsNullOrWhiteSpace(info.Cwd)) info.Cwd = path;
                                merged.Add(info);
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception)
                    {
                    }
                }
                if (merged.Count == 0)
                {
                    var localFallback = await LoadLocalFallbackSessionsAsync(scope, cancellationToken).ConfigureAwait(false);
                    if (localFallback.Count > 0)
                    {
                        return new SessionHistoryFetchPage(localFallback, NextCursor: null, IsLocalOnly: true);
                    }
                }
                return new SessionHistoryFetchPage(merged, NextCursor: null);
            }
        }

        // Scope == All
        try
        {
            var result = await session.ListSessionsAsync(workingDirectory: null, cursor: cursor, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (cursor is null && result.Sessions.Count == 0 && string.IsNullOrWhiteSpace(result.NextCursor))
            {
                var localFallback = await LoadLocalFallbackSessionsAsync(scope, cancellationToken).ConfigureAwait(false);
                if (localFallback.Count > 0)
                {
                    return new SessionHistoryFetchPage(localFallback, NextCursor: null, IsLocalOnly: true);
                }
            }
            return new SessionHistoryFetchPage(result.Sessions, result.NextCursor);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception) when (cursor is null)
        {
            // Agent rejected null cwd: degrade gracefully to current workspace + local index across all workspaces.
            var merged = new List<AcpSessionInfo>();
            HashSet<string> seen = [with(StringComparer.Ordinal)];
            var notice = AppLangResources.Get(AppLangResourceKind.AgentGuiSessionHistoryScopeFallbackNotice);
            try
            {
                var workspacePage = await session.ListSessionsAsync(WorkingDirectory, cursor: null, cancellationToken: cancellationToken).ConfigureAwait(false);
                foreach (var info in workspacePage.Sessions)
                {
                    if (seen.Add(info.SessionId))
                    {
                        if (string.IsNullOrWhiteSpace(info.Cwd)) info.Cwd = WorkingDirectory;
                        merged.Add(info);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
            }

            var localAll = await LoadLocalFallbackSessionsAsync(SessionHistoryScope.All, cancellationToken).ConfigureAwait(false);
            foreach (var info in localAll)
            {
                if (seen.Add(info.SessionId))
                {
                    merged.Add(info);
                }
            }

            return new SessionHistoryFetchPage(merged, NextCursor: null, ScopeNotice: notice);
        }
    }

    private async Task<List<AcpSessionInfo>> LoadLocalFallbackSessionsAsync(SessionHistoryScope scope, CancellationToken cancellationToken)
    {
        if (_agentSessions is null || !_agentSessions.CanRead(AgentId)) return [];
        try
        {
            IReadOnlyCollection<string>? filterPaths = scope switch
            {
                SessionHistoryScope.Workspace => string.IsNullOrWhiteSpace(WorkingDirectory) ? null : [WorkingDirectory],
                SessionHistoryScope.Project => CollectProjectScopePaths(),
                _ => null,
            };
            var local = await _agentSessions.ListLocalIndexAsync(
                _definition,
                projectPaths: filterPaths,
                extraAccountDirectories: CollectExtraSessionDirectories(),
                cancellationToken: cancellationToken).ConfigureAwait(false);
            foreach (var item in local)
            {
                CacheSessionMetadata(item);
            }
            return local.Select(ToAcpSessionInfo).ToList();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return [];
        }
    }

    private static AcpSessionInfo ToAcpSessionInfo(AgentSessionInfo local) => new()
    {
        SessionId = local.SessionId,
        Cwd = local.WorkingDirectory,
        Title = local.Title,
        Summary = local.Summary,
        SummaryRole = local.SummaryRole,
        Model = local.Model,
        MessageCount = local.MessageCount > 0 ? local.MessageCount : null,
        GitBranch = local.GitBranch,
        CreatedAt = local.StartedAt,
        UpdatedAt = local.UpdatedAt,
    };

    private AcpSessionListEntryViewModel CreateSessionHistoryEntry(
        AcpSessionInfo info,
        bool isCurrent,
        bool canDelete,
        SessionHistoryScope scope,
        DateTimeOffset now,
        Dictionary<string, string> localTitles,
        IReadOnlyDictionary<string, Octopus.Core.Usage.SessionStatsRecord> statsById)
    {
        var fallbackCwd = scope == SessionHistoryScope.Workspace ? WorkingDirectory : null;
        var entry = new AcpSessionListEntryViewModel(
            info,
            isCurrent: isCurrent,
            canDelete: canDelete,
            onLoad: LoadSessionByIdAsync,
            onDelete: DeleteRemoteSessionAsync,
            agentId: AgentId,
            agentName: AgentName,
            fallbackCwd: fallbackCwd,
            now: now,
            onCopyText: RequestCopyText);

        // 1. Apply cached local session metadata synchronously for instant first paint (without overwriting fresher ACP fields).
        if (_sessionMetadataCache.TryGetValue((AgentId, info.SessionId), out var cachedLocal))
        {
            entry.ApplyEnrichment(cachedLocal, now, allowOverwriteMutable: false);
        }

        // 2. Apply Octopus local item title fallback (e.g., user renamed tab or auto-titled prompt).
        if (entry.HasFallbackTitle && localTitles.TryGetValue(info.SessionId, out var itemTitle))
        {
            entry.ApplyEnrichment(title: itemTitle, now: now, allowOverwriteMutable: false);
        }

        // 3. Apply persisted session stats fallback (model, turns, updatedAt).
        if (statsById.TryGetValue(info.SessionId, out var stats))
        {
            entry.ApplyEnrichment(
                messageCount: stats.TurnCount > 0 ? stats.TurnCount * 2 : null,
                model: stats.Model,
                updatedAt: stats.UpdatedAt ?? stats.EndedAt,
                now: now,
                allowOverwriteMutable: false);
        }

        return entry;
    }

    /// <summary>
    /// Must be called on the UI thread (inside <c>SetUi</c>) so the snapshot of <see cref="RemoteSessions"/> is race-free.
    /// Uses an independent generation counter so <c>LoadMore</c> never leaves page-1 entries un-enriched or prematurely hides
    /// the enriching indicator.
    /// </summary>
    private void ScheduleBackgroundMetadataEnrichment(
        int epoch,
        IAcpSession session,
        SessionHistoryScope scope,
        bool forceRefreshMutable)
    {
        if (_agentSessions is null || !_agentSessions.CanRead(AgentId)) return;

        var targets = forceRefreshMutable
            ? RemoteSessions.ToList()
            : RemoteSessions.Where(static e => e.NeedsMetadataEnrichment).ToList();
        if (targets.Count == 0) return;

        CancelPendingSessionEnrichment();
        var enrichGen = Interlocked.Increment(ref _sessionEnrichGeneration);
        var cts = new CancellationTokenSource();
        _sessionEnrichCts = cts;
        var token = cts.Token;

        IsEnrichingSessionHistory = true;

        var projectPaths = scope switch
        {
            SessionHistoryScope.Workspace => CollectWorkspacePathsForEnrichment(targets),
            SessionHistoryScope.Project => CollectProjectScopePaths(),
            _ => null,
        };
        var extraDirs = CollectExtraSessionDirectories();

        LastSessionHistoryEnrichmentTask = Task.Run(async () =>
        {
            try
            {
                var indexed = await _agentSessions.ListLocalIndexAsync(
                    _definition,
                    projectPaths: projectPaths,
                    extraAccountDirectories: extraDirs,
                    cancellationToken: token).ConfigureAwait(false);

                Dictionary<string, AgentSessionInfo> lookup = [with(StringComparer.OrdinalIgnoreCase)];
                foreach (var item in indexed)
                {
                    lookup[item.SessionId] = item;
                }

                var hasUnmatched = targets.Any(e => !TryMatchLocalSession(e.SessionId, lookup, out _));
                if (hasUnmatched && projectPaths is not null && !token.IsCancellationRequested)
                {
                    var allLocal = await _agentSessions.ListLocalIndexAsync(
                        _definition,
                        projectPaths: null,
                        extraAccountDirectories: extraDirs,
                        cancellationToken: token).ConfigureAwait(false);
                    foreach (var item in allLocal)
                    {
                        lookup.TryAdd(item.SessionId, item);
                    }
                }

                if (token.IsCancellationRequested) return;
                var now = SessionHistoryClock.GetUtcNow();
                SetUi(() =>
                {
                    if (epoch != Volatile.Read(ref _sessionHistoryEpoch) || !ReferenceEquals(_session, session)) return;
                    var anyChanged = false;
                    foreach (var entry in targets)
                    {
                        if (TryMatchLocalSession(entry.SessionId, lookup, out var local))
                        {
                            CacheSessionMetadata(local);
                            if (entry.ApplyEnrichment(local, now, allowOverwriteMutable: true))
                            {
                                anyChanged = true;
                            }
                        }
                    }
                    if (anyChanged)
                    {
                        RebuildFilteredSessionGroups();
                    }
                });
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception)
            {
                // Enrichment is best-effort and must never break session listing.
            }
            finally
            {
                SetUi(() =>
                {
                    if (enrichGen == Volatile.Read(ref _sessionEnrichGeneration))
                    {
                        IsEnrichingSessionHistory = false;
                    }
                });
            }
        }, token);
    }

    private void CacheSessionMetadata(AgentSessionInfo info)
    {
        if (_sessionMetadataCache.Count >= MaxSessionMetadataCacheEntries
            && !_sessionMetadataCache.ContainsKey((info.AgentId, info.SessionId)))
        {
            // Keep cache bounded over long-lived tabs without tracking LRU locks.
            _sessionMetadataCache.Clear();
        }
        _sessionMetadataCache[(info.AgentId, info.SessionId)] = info;
    }

    internal static bool TryMatchLocalSession(
        string sessionId,
        IReadOnlyDictionary<string, AgentSessionInfo> lookup,
        out AgentSessionInfo info)
    {
        if (lookup.TryGetValue(sessionId, out info!)) return true;
        if (sessionId.Length < 8)
        {
            info = null!;
            return false;
        }
        foreach (var candidate in lookup.Values)
        {
            if (candidate.SessionId.Length < 8) continue;
            if (EndsWithOnBoundary(candidate.SessionId, sessionId)
                || EndsWithOnBoundary(sessionId, candidate.SessionId))
            {
                info = candidate;
                return true;
            }
        }
        info = null!;
        return false;
    }

    private static bool EndsWithOnBoundary(string longer, string shorter)
    {
        if (longer.Length <= shorter.Length) return false;
        if (!longer.EndsWith(shorter, StringComparison.OrdinalIgnoreCase)) return false;
        var boundaryChar = longer[longer.Length - shorter.Length - 1];
        return boundaryChar is '_' or '-' or '/';
    }

    private IReadOnlyCollection<string>? CollectWorkspacePathsForEnrichment(List<AcpSessionListEntryViewModel> entries)
    {
        var paths = new List<string>();
        if (!string.IsNullOrWhiteSpace(WorkingDirectory)) paths.Add(WorkingDirectory);
        foreach (var entry in entries)
        {
            if (!string.IsNullOrWhiteSpace(entry.Cwd)) paths.Add(entry.Cwd!);
        }
        return paths.Count == 0 ? null : paths;
    }

    private List<string> CollectProjectScopePaths()
    {
        var comparer = OperatingSystem.IsMacOS() || OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var seen = new HashSet<string>(comparer);
        var result = new List<string>();

        void Add(string? path)
        {
            var normalized = SessionHistoryMetadataHelper.NormalizePath(path);
            if (normalized.Length > 0 && seen.Add(normalized))
            {
                result.Add(normalized);
            }
        }

        Add(WorkingDirectory);
        Add(_project.Path);
        foreach (var prev in _project.PreviousPaths) Add(prev);
        foreach (var ws in _project.Workspaces) Add(ws.Path);
        if (ResolveAdditionalDirectories() is { } peers)
        {
            foreach (var peer in peers) Add(peer);
        }
        return result;
    }

    private IReadOnlyCollection<string>? CollectExtraSessionDirectories()
    {
        var dirs = new List<string>();
        void CollectEnv(IReadOnlyDictionary<string, string>? env)
        {
            if (env is not { Count: > 0 }) return;
            foreach (var key in (string[])["PI_CODING_AGENT_DIR", "PI_CODING_AGENT_SESSION_DIR", "CLAUDE_CONFIG_DIR", "CODEX_HOME", "GROK_HOME"])
            {
                if (env.TryGetValue(key, out var dir) && !string.IsNullOrWhiteSpace(dir))
                {
                    dirs.Add(dir);
                }
            }
        }
        CollectEnv(_item.Launch?.Env);
        CollectEnv(_settings.Current.Agents.ProfileOf(AgentId).Env);
        if (_appPaths is not null && AgentId is PiSessionSource.OmpId or PiSessionSource.PiId or GrokSessionSource.Id)
        {
            var providerHomes = Path.Combine(_appPaths.DataDirectory, "provider-homes", AgentId);
            if (Directory.Exists(providerHomes))
            {
                try
                {
                    dirs.AddRange(Directory.EnumerateDirectories(providerHomes));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        return dirs.Count == 0 ? null : dirs;
    }

    private Dictionary<string, string> CollectOctopusLocalTitles()
    {
        Dictionary<string, string> map = [with(StringComparer.Ordinal)];
        void CollectFrom(Project project)
        {
            foreach (var item in project.Items)
            {
                if (item.Kind != ProjectItemKind.Agent || string.IsNullOrWhiteSpace(item.AcpSessionId)) continue;
                var title = item.DisplayTitle;
                if (string.IsNullOrWhiteSpace(title)
                    || string.Equals(title, AgentName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(title, AgentId, StringComparison.OrdinalIgnoreCase)
                    || SessionHistoryMetadataHelper.LooksLikeOpaqueSessionId(title, item.AcpSessionId))
                {
                    continue;
                }
                map.TryAdd(item.AcpSessionId!, title.Trim());
            }
        }

        CollectFrom(_project);
        foreach (var proj in _projects.Projects)
        {
            if (proj.Id != _project.Id) CollectFrom(proj);
        }
        return map;
    }

    private Task<IReadOnlyDictionary<string, Octopus.Core.Usage.SessionStatsRecord>> FetchPersistedSessionStatsAsync(
        IReadOnlyList<string> sessionIds,
        CancellationToken cancellationToken)
    {
        if (_sessionStats is null || sessionIds.Count == 0)
        {
            Dictionary<string, Octopus.Core.Usage.SessionStatsRecord> empty = [with(StringComparer.Ordinal)];
            return Task.FromResult<IReadOnlyDictionary<string, Octopus.Core.Usage.SessionStatsRecord>>(empty);
        }
        var store = _sessionStats;
        return Task.Run<IReadOnlyDictionary<string, Octopus.Core.Usage.SessionStatsRecord>>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return store.GetBySessionIds(sessionIds);
            }
            catch (Exception)
            {
                Dictionary<string, Octopus.Core.Usage.SessionStatsRecord> fallback = [with(StringComparer.Ordinal)];
                return fallback;
            }
        }, cancellationToken);
    }

    private void RebuildFilteredSessionGroups()
    {
        IEnumerable<AcpSessionListEntryViewModel> scopeEntries = RemoteSessions;
        if (SessionHistoryScope == SessionHistoryScope.Project)
        {
            var projectPaths = CollectProjectScopePaths();
            scopeEntries = scopeEntries.Where(e =>
                string.IsNullOrWhiteSpace(e.Cwd) || SessionHistoryMetadataHelper.IsPathInProject(e.Cwd, projectPaths));
        }
        var scopeList = scopeEntries.ToList();
        var matched = scopeList
            .Where(e => SessionHistoryMetadataHelper.MatchesSearch(e, SessionHistorySearchQuery))
            .ToList();
        var sorted = SessionHistoryMetadataHelper.SortEntries(matched, SessionHistorySort);
        var groups = SessionHistoryMetadataHelper.GroupByWorkspace(
            sorted,
            WorkingDirectory,
            _sessionGroupExpandedStates,
            OnSessionGroupExpandedChanged);

        FilteredSessionGroups.Clear();
        foreach (var group in groups)
        {
            FilteredSessionGroups.Add(group);
        }

        _visibleScopeTotalCount = scopeList.Count;
        _filteredSessionCount = sorted.Count;
        OnPropertyChanged(nameof(HasRemoteSessions));
        OnPropertyChanged(nameof(HasFilteredSessions));
        OnPropertyChanged(nameof(ShowEmptyRemoteSessions));
        OnPropertyChanged(nameof(ShowEmptySessionHistorySearch));
        OnPropertyChanged(nameof(ShowSwitchToAllScopeAction));
        OnPropertyChanged(nameof(ShowInitialSessionHistoryLoading));
        OnPropertyChanged(nameof(TotalSessionCount));
        OnPropertyChanged(nameof(FilteredSessionCount));
        OnPropertyChanged(nameof(SessionHistoryCountText));
        OnPropertyChanged(nameof(SessionHistoryStatusText));
        OnPropertyChanged(nameof(HasSessionHistoryStatusText));
    }

    private void OnSessionGroupExpandedChanged(string workspaceKey, bool expanded)
    {
        _sessionGroupExpandedStates[workspaceKey] = expanded;
    }

    private void RefreshSessionHistoryRelativeTimes()
    {
        var now = SessionHistoryClock.GetUtcNow();
        foreach (var entry in RemoteSessions)
        {
            entry.RefreshRelativeTime(now);
        }
        OnPropertyChanged(nameof(SessionHistoryStatusText));
    }

    private void RequestCopyText(string text)
    {
        if (!string.IsNullOrWhiteSpace(text))
        {
            CopyTextRequested?.Invoke(this, text);
        }
    }

    private CancellationToken ResetSessionFetchCts()
    {
        var next = new CancellationTokenSource();
        var prev = Interlocked.Exchange(ref _sessionFetchCts, next);
        if (prev is not null)
        {
            try { prev.Cancel(); } catch (ObjectDisposedException) { }
            prev.Dispose();
        }
        return next.Token;
    }

    private void CancelPendingSessionFetch()
    {
        var prev = Interlocked.Exchange(ref _sessionFetchCts, null);
        if (prev is not null)
        {
            try { prev.Cancel(); } catch (ObjectDisposedException) { }
            prev.Dispose();
        }
    }

    private void CancelPendingSessionEnrichment()
    {
        Interlocked.Increment(ref _sessionEnrichGeneration);
        var prev = Interlocked.Exchange(ref _sessionEnrichCts, null);
        if (prev is not null)
        {
            try { prev.Cancel(); } catch (ObjectDisposedException) { }
            prev.Dispose();
        }
    }
}
