using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using AwA.Arc;
using AwAUI.UI;
using Octopus.App.Common.Icons;
using Octopus.App.Localization;
using Octopus.Git;
using ArcButton = AwA.Arc.Button;
using Component = AwAUI.UI.Component;

namespace Octopus.App.Explorer;

/// <summary>
/// 1:1 Avalonia <c>GitTabView</c> multi-Git repository view rendering all discovered repositories
/// simultaneously (#362) with branch header + Pull/Push/Refresh/More actions, clean dark commit textarea
/// and full-width primary commit button, collapsible Staged / Changes / Untracked sections with hover-reveal
/// stage / unstage / discard / diff actions, and collapsible Recent Commits.
/// </summary>
public sealed class AwGitRepositoriesView : Component
{
    private readonly HashSet<string> _collapsedSections = new(StringComparer.Ordinal);
    private readonly List<AwGitRepositoryGroup> _subscribedRepos = [];
    private readonly List<AwGitCommitEntry> _subscribedCommits = [];

    public IReadOnlyList<AwGitRepositoryGroup> Repositories { get; set; } = [];

    public bool IsLoading { get; set; }

    public Action<AwGitRepositoryGroup, GitChange>? OnOpenDiff { get; set; }

    public Action<AwGitRepositoryGroup, GitChange>? OnOpenSourceFile { get; set; }

    public Action<AwGitRepositoryGroup, GitChange>? OnStageChange { get; set; }

    public Action<AwGitRepositoryGroup, GitChange>? OnUnstageChange { get; set; }

    public Action<AwGitRepositoryGroup>? OnStageAll { get; set; }

    public Action<AwGitRepositoryGroup>? OnUnstageAll { get; set; }

    public Action<AwGitRepositoryGroup, GitChange>? OnDiscardChange { get; set; }

    public Action<AwGitRepositoryGroup, bool>? OnDiscardGroup { get; set; }

    public Action<AwGitRepositoryGroup, string>? OnCommitRequested { get; set; }

    public Action<AwGitRepositoryGroup, bool>? OnToggleAmend { get; set; }

    public Action<AwGitRepositoryGroup>? OnRefreshRepository { get; set; }

    public Action<AwGitRepositoryGroup>? OnFetchRepository { get; set; }

    public Action<AwGitRepositoryGroup>? OnPullRepository { get; set; }

    public Action<AwGitRepositoryGroup>? OnPushRepository { get; set; }

    public Action<AwGitRepositoryGroup>? OnSwitchBranch { get; set; }

    public Action<AwGitRepositoryGroup>? OnCreateBranch { get; set; }

    public Action<AwGitRepositoryGroup>? OnDeleteBranch { get; set; }

    public Action<AwGitRepositoryGroup>? OnMergeBranch { get; set; }

    public Action<AwGitRepositoryGroup>? OnRebaseOnto { get; set; }

    public Action<AwGitRepositoryGroup>? OnStash { get; set; }

    public Action<AwGitRepositoryGroup>? OnStashPop { get; set; }

    public Action<AwGitRepositoryGroup>? OnCreatePullRequest { get; set; }

    public Action<AwGitRepositoryGroup, AwGitPullRequestSummary>? OnOpenPullRequest { get; set; }

    public Action<AwGitRepositoryGroup>? OnToggleBranchGraph { get; set; }

    public Action<AwGitRepositoryGroup>? OnContinueOperation { get; set; }

    public Action<AwGitRepositoryGroup>? OnAbortOperation { get; set; }

    public Action<AwGitRepositoryGroup>? OnSkipOperation { get; set; }

    public Action<AwGitRepositoryGroup, GitChange>? OnResolveConflictUseOurs { get; set; }

    public Action<AwGitRepositoryGroup, GitChange>? OnResolveConflictUseTheirs { get; set; }

    public Action<AwGitRepositoryGroup, GitChange>? OnOpenThreeWayMerge { get; set; }

    public Action<AwGitRepositoryGroup, AwGitCommitEntry>? OnToggleCommitFiles { get; set; }

    public Action<AwGitRepositoryGroup, AwGitCommitEntry, AwGitChangeEntry>? OnOpenCommitFileDiff { get; set; }

    public Action<AwGitRepositoryGroup>? OnLoadMoreCommits { get; set; }

    public Action<AwGitRepositoryGroup, GitCommit>? OnCommitted { get; set; }

    protected override void OnMount()
    {
        AwExplorerStyles.EnsureRegistered();
        SyncRepoSubscriptions();
    }

    protected override void OnUnmount()
    {
        UnsubscribeRepos();
    }

    protected override Node Build()
    {
        AwExplorerStyles.EnsureRegistered();
        SyncRepoSubscriptions();
        if (Repositories.Count == 0)
        {
            if (IsLoading)
            {
                return new Div
                {
                    Attributes =
                    {
                        ["data-slot"] = "git-repositories-view",
                        ["data-repo-count"] = "0",
                        ["data-loading"] = "true",
                    },
                    Style = "display: flex; align-items: flex-start; justify-content: center; flex: 1;",
                    Children =
                    {
                        new Div
                        {
                            Class = "octopus-ex-loading-wrap",
                            Attributes = { ["data-slot"] = "explorer-git-loading" },
                            Children =
                            {
                                new ProgressRing { Indeterminate = true, Size = 18f },
                                new Span
                                {
                                    Class = "octopus-explorer-hint",
                                    Children = { new Text(AppLangResources.Get(AppLangResourceKind.ExplorerBusy)) },
                                },
                            },
                        },
                    },
                };
            }

            return new Div
            {
                Attributes = { ["data-slot"] = "git-repositories-view", ["data-repo-count"] = "0" },
                Style = "display: flex; align-items: flex-start; justify-content: center; flex: 1;",
                Children =
                {
                    new Div
                    {
                        Class = "octopus-ex-empty-wrap",
                        Children =
                        {
                            new Div
                            {
                                Class = "octopus-ex-empty-icon",
                                Children = { new Icon { Document = ArcIcons.GitBranch, Size = "18px" } },
                            },
                            new Span
                            {
                                Class = "octopus-ex-empty-title",
                                Children = { new Text(AppLangResources.Get(AppLangResourceKind.ExplorerTabGit)) },
                            },
                            new Span
                            {
                                Class = "octopus-ex-empty-desc",
                                Children = { new Text(AppLangResources.Get(AppLangResourceKind.ExplorerClean)) },
                            },
                        },
                    },
                },
            };
        }

        var isMulti = Repositories.Count > 1;
        var groups = new NodeList();
        foreach (var repo in Repositories)
        {
            groups.Add(BuildRepositoryGroup(repo, isMulti));
        }

        return new Div
        {
            Attributes =
            {
                ["data-slot"] = "git-repositories-view",
                ["data-repo-count"] = Repositories.Count.ToString(CultureInfo.InvariantCulture),
            },
            Style = "display: flex; flex-direction: column; flex: 1; min-height: 0; width: 100%;",
            Children =
            {
                new ScrollArea
                {
                    Orientation = ScrollOrientation.Vertical,
                    ShowFadeMask = false,
                    Class = "flex-1 w-full min-h-0",
                    Children = new NodeList
                    {
                        new Div
                        {
                            Style = "display: flex; flex-direction: column; padding-bottom: 10px;",
                            Children = groups,
                        },
                    },
                },
            },
        };
    }

    protected override bool PropsEqual(Component other) => false;

    protected override void AdoptProps(Component other)
    {
        var o = (AwGitRepositoriesView)other;
        Repositories = o.Repositories;
        IsLoading = o.IsLoading;
        OnOpenDiff = o.OnOpenDiff;
        OnOpenSourceFile = o.OnOpenSourceFile;
        OnStageChange = o.OnStageChange;
        OnUnstageChange = o.OnUnstageChange;
        OnStageAll = o.OnStageAll;
        OnUnstageAll = o.OnUnstageAll;
        OnDiscardChange = o.OnDiscardChange;
        OnDiscardGroup = o.OnDiscardGroup;
        OnCommitRequested = o.OnCommitRequested;
        OnToggleAmend = o.OnToggleAmend;
        OnRefreshRepository = o.OnRefreshRepository;
        OnFetchRepository = o.OnFetchRepository;
        OnPullRepository = o.OnPullRepository;
        OnPushRepository = o.OnPushRepository;
        OnSwitchBranch = o.OnSwitchBranch;
        OnCreateBranch = o.OnCreateBranch;
        OnDeleteBranch = o.OnDeleteBranch;
        OnMergeBranch = o.OnMergeBranch;
        OnRebaseOnto = o.OnRebaseOnto;
        OnStash = o.OnStash;
        OnStashPop = o.OnStashPop;
        OnCreatePullRequest = o.OnCreatePullRequest;
        OnOpenPullRequest = o.OnOpenPullRequest;
        OnToggleBranchGraph = o.OnToggleBranchGraph;
        OnContinueOperation = o.OnContinueOperation;
        OnAbortOperation = o.OnAbortOperation;
        OnSkipOperation = o.OnSkipOperation;
        OnResolveConflictUseOurs = o.OnResolveConflictUseOurs;
        OnResolveConflictUseTheirs = o.OnResolveConflictUseTheirs;
        OnOpenThreeWayMerge = o.OnOpenThreeWayMerge;
        OnToggleCommitFiles = o.OnToggleCommitFiles;
        OnOpenCommitFileDiff = o.OnOpenCommitFileDiff;
        OnLoadMoreCommits = o.OnLoadMoreCommits;
        OnCommitted = o.OnCommitted;
        SyncRepoSubscriptions();
    }

    private void HandleRepoPropertyChanged(object? sender, PropertyChangedEventArgs e) => Invalidate();

    private void HandleRepoCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        SyncCommitSubscriptions();
        Invalidate();
    }

    private void HandleCommitChanged(object? sender, PropertyChangedEventArgs e) => Invalidate();

    private void HandleCommitFilesChanged(object? sender, NotifyCollectionChangedEventArgs e) => Invalidate();

    private void SyncRepoSubscriptions()
    {
        if (_subscribedRepos.Count == Repositories.Count)
        {
            var same = true;
            for (var i = 0; i < Repositories.Count; i++)
            {
                if (!ReferenceEquals(_subscribedRepos[i], Repositories[i]))
                {
                    same = false;
                    break;
                }
            }

            if (same)
            {
                SyncCommitSubscriptions();
                return;
            }
        }

        UnsubscribeRepos();
        foreach (var repo in Repositories)
        {
            repo.PropertyChanged += HandleRepoPropertyChanged;
            repo.CommitEntries.CollectionChanged += HandleRepoCollectionChanged;
            repo.BranchGraphCommits.CollectionChanged += HandleRepoCollectionChanged;
            _subscribedRepos.Add(repo);
        }

        SyncCommitSubscriptions();
    }

    private void SyncCommitSubscriptions()
    {
        UnsubscribeCommits();
        foreach (var repo in _subscribedRepos)
        {
            foreach (var commit in repo.CommitEntries)
            {
                commit.PropertyChanged += HandleCommitChanged;
                commit.ChangedFiles.CollectionChanged += HandleCommitFilesChanged;
                _subscribedCommits.Add(commit);
            }
        }
    }

    private void UnsubscribeRepos()
    {
        UnsubscribeCommits();
        foreach (var repo in _subscribedRepos)
        {
            repo.PropertyChanged -= HandleRepoPropertyChanged;
            repo.CommitEntries.CollectionChanged -= HandleRepoCollectionChanged;
            repo.BranchGraphCommits.CollectionChanged -= HandleRepoCollectionChanged;
        }

        _subscribedRepos.Clear();
    }

    private void UnsubscribeCommits()
    {
        foreach (var commit in _subscribedCommits)
        {
            commit.PropertyChanged -= HandleCommitChanged;
            commit.ChangedFiles.CollectionChanged -= HandleCommitFilesChanged;
        }

        _subscribedCommits.Clear();
    }

    private Node BuildRepositoryGroup(AwGitRepositoryGroup repo, bool isMulti)
    {
        var leftChildren = new NodeList();
        if (isMulti)
        {
            leftChildren.Add(new Div
            {
                Style = "display: inline-flex; flex-direction: row; align-items: center; gap: 4px; cursor: pointer; max-width: 110px; min-width: 0;",
                OnClick = _ =>
                {
                    repo.IsExpanded = !repo.IsExpanded;
                    Invalidate();
                },
                Children =
                {
                    new Div
                    {
                        Class = repo.IsExpanded ? "octopus-disclosure-chevron expanded" : "octopus-disclosure-chevron",
                        Children = { new Icon { Document = ArcIcons.ChevronDown, Size = "12px" } },
                    },
                    new Span
                    {
                        Style = "font-size: 12px; font-weight: 600; color: var(--arc-foreground); white-space: nowrap; overflow: hidden; text-overflow: ellipsis;",
                        Attributes = { ["title"] = repo.RootPath },
                        Children = { new Text(repo.DisplayName) },
                    },
                },
            });
        }

        var branchTip = AppLangResources.Get(AppLangResourceKind.ExplorerSwitchBranch);
        leftChildren.Add(new Div
        {
            Class = "octopus-git-branch-btn",
            Attributes =
            {
                ["data-slot"] = "git-repo-branch",
                ["title"] = branchTip,
            },
            OnClick = _ =>
            {
                if (OnSwitchBranch is not null)
                {
                    OnSwitchBranch(repo);
                }
                else if (isMulti)
                {
                    repo.IsExpanded = !repo.IsExpanded;
                    Invalidate();
                }
            },
            Children =
            {
                new Span { Style = "display: inline-flex; flex-shrink: 0;", Children = { new Icon { Document = ArcIcons.GitBranch, Size = "13px" } } },
                new Span
                {
                    Style = "flex: 1; min-width: 0; white-space: nowrap; overflow: hidden; text-overflow: ellipsis;",
                    Children = { new Text(repo.Branch) },
                },
                new Span { Style = "display: inline-flex; flex-shrink: 0;", Children = { new Icon { Document = ArcIcons.ChevronDown, Size = "11px" } } },
            },
        });

        var rightChildren = new NodeList();
        if (repo.Ahead > 0 || repo.Behind > 0)
        {
            rightChildren.Add(new Span
            {
                Class = "octopus-explorer-hint",
                Style = "margin: 0 3px; font-family: var(--arc-font-mono); font-size: 10.5px;",
                Attributes = { ["data-slot"] = "git-repo-ahead-behind" },
                Children = { new Text(string.Create(CultureInfo.InvariantCulture, $"↑{repo.Ahead} ↓{repo.Behind}")) },
            });
        }

        var pullTip = AppLangResources.Get(AppLangResourceKind.ExplorerPull);
        var pushTip = AppLangResources.Get(AppLangResourceKind.ExplorerPush);
        var refreshTip = AppLangResources.Get(AppLangResourceKind.ExplorerRefresh);
        var moreTip = AppLangResources.Get(AppLangResourceKind.ExplorerMoreGit);

        var isBusy = repo.IsBusy;
        var isPulling = isBusy && string.Equals(repo.BusyAction, "pull", StringComparison.Ordinal);
        var isPushing = isBusy && string.Equals(repo.BusyAction, "push", StringComparison.Ordinal);
        var isRefreshing = isBusy && string.Equals(repo.BusyAction, "refresh", StringComparison.Ordinal);

        var pullDiv = new Div
        {
            Class = isPulling
                ? "octopus-explorer-icon-btn busy"
                : isBusy ? "octopus-explorer-icon-btn disabled" : "octopus-explorer-icon-btn",
            Attributes =
            {
                ["data-slot"] = "git-pull-btn",
                ["title"] = isPulling ? AppLangResources.Get(AppLangResourceKind.ExplorerBusyPull) : pullTip,
                ["aria-label"] = isPulling ? AppLangResources.Get(AppLangResourceKind.ExplorerBusyPull) : pullTip,
            },
            OnClick = _ =>
            {
                if (!repo.IsBusy)
                {
                    OnPullRepository?.Invoke(repo);
                }
            },
            Children = isPulling
                ? [new ProgressRing { Indeterminate = true, Size = 12f }]
                : [new Icon { Document = AwExplorerIcons.ArrowDownToLine, Size = "13px" }],
        };
        if (isPulling)
        {
            pullDiv.Attributes["data-busy-action"] = "pull";
        }

        rightChildren.Add(pullDiv);

        var pushDiv = new Div
        {
            Class = isPushing
                ? "octopus-explorer-icon-btn busy"
                : isBusy ? "octopus-explorer-icon-btn disabled" : "octopus-explorer-icon-btn",
            Attributes =
            {
                ["data-slot"] = "git-push-btn",
                ["title"] = isPushing ? AppLangResources.Get(AppLangResourceKind.ExplorerBusyPush) : pushTip,
                ["aria-label"] = isPushing ? AppLangResources.Get(AppLangResourceKind.ExplorerBusyPush) : pushTip,
            },
            OnClick = _ =>
            {
                if (!repo.IsBusy)
                {
                    OnPushRepository?.Invoke(repo);
                }
            },
            Children = isPushing
                ? [new ProgressRing { Indeterminate = true, Size = 12f }]
                : [new Icon { Document = ArcIcons.ArrowUpFromLine, Size = "13px" }],
        };
        if (isPushing)
        {
            pushDiv.Attributes["data-busy-action"] = "push";
        }

        rightChildren.Add(pushDiv);

        var refreshDiv = new Div
        {
            Class = isRefreshing
                ? "octopus-explorer-icon-btn busy"
                : isBusy ? "octopus-explorer-icon-btn disabled" : "octopus-explorer-icon-btn",
            Attributes =
            {
                ["data-slot"] = "git-refresh-btn",
                ["title"] = refreshTip,
                ["aria-label"] = refreshTip,
            },
            OnClick = _ =>
            {
                if (!repo.IsBusy)
                {
                    OnRefreshRepository?.Invoke(repo);
                }
            },
            Children = isRefreshing
                ? [new ProgressRing { Indeterminate = true, Size = 12f }]
                : [new Icon { Document = ArcIcons.RefreshCw, Size = "13px" }],
        };
        if (isRefreshing)
        {
            refreshDiv.Attributes["data-busy-action"] = "refresh";
        }

        rightChildren.Add(refreshDiv);

        var isZh = AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        var stashPopLabel = AppLangResources.Get(AppLangResourceKind.ExplorerStashPop)
            + (repo.StashCount > 0 ? string.Create(CultureInfo.InvariantCulture, $" ({repo.StashCount})") : string.Empty);

        var moreItems = new List<ArcMenuItem>
        {
            new(
                Id: "fetch",
                Label: AppLangResources.Get(AppLangResourceKind.ExplorerFetch),
                Icon: ArcIcons.Download,
                OnClick: () =>
                {
                    if (!repo.IsBusy)
                    {
                        OnFetchRepository?.Invoke(repo);
                    }
                }),
            new(
                Id: "pull",
                Label: pullTip,
                Icon: AwExplorerIcons.ArrowDownToLine,
                OnClick: () =>
                {
                    if (!repo.IsBusy)
                    {
                        OnPullRepository?.Invoke(repo);
                    }
                }),
            new(
                Id: "push",
                Label: pushTip,
                Icon: ArcIcons.ArrowUpFromLine,
                OnClick: () =>
                {
                    if (!repo.IsBusy)
                    {
                        OnPushRepository?.Invoke(repo);
                    }
                }),
            ArcMenuItem.Separator("git-more-sep-branch"),
            new(
                Id: "create-branch",
                Label: AppLangResources.Get(AppLangResourceKind.ExplorerNewBranch),
                Icon: ArcIcons.Plus,
                OnClick: () =>
                {
                    if (!repo.IsBusy)
                    {
                        OnCreateBranch?.Invoke(repo);
                    }
                }),
            new(
                Id: "delete-branch",
                Label: AppLangResources.Get(AppLangResourceKind.ExplorerDeleteBranch),
                Icon: ArcIcons.Trash2,
                OnClick: () =>
                {
                    if (!repo.IsBusy)
                    {
                        OnDeleteBranch?.Invoke(repo);
                    }
                }),
            new(
                Id: "merge-branch",
                Label: isZh ? "合并分支…" : "Merge Branch…",
                Icon: AwExplorerIcons.GitMerge,
                OnClick: () =>
                {
                    if (!repo.IsBusy)
                    {
                        OnMergeBranch?.Invoke(repo);
                    }
                }),
            new(
                Id: "rebase-onto",
                Label: isZh ? "变基到…" : "Rebase Onto…",
                Icon: ArcIcons.GitBranch,
                OnClick: () =>
                {
                    if (!repo.IsBusy)
                    {
                        OnRebaseOnto?.Invoke(repo);
                    }
                }),
            ArcMenuItem.Separator("git-more-sep-stash"),
            new(
                Id: "stash",
                Label: AppLangResources.Get(AppLangResourceKind.ExplorerStash),
                Icon: ArcIcons.Archive,
                OnClick: () =>
                {
                    if (!repo.IsBusy)
                    {
                        OnStash?.Invoke(repo);
                    }
                }),
            new(
                Id: "stash-pop",
                Label: stashPopLabel,
                Icon: ArcIcons.ArrowUpFromLine,
                OnClick: () =>
                {
                    if (!repo.IsBusy)
                    {
                        OnStashPop?.Invoke(repo);
                    }
                }),
            ArcMenuItem.Separator("git-more-sep-pr"),
            new(
                Id: "create-pr",
                Label: isZh ? "创建 Pull Request…" : "Create Pull Request…",
                Icon: AwExplorerIcons.GitFork,
                OnClick: () =>
                {
                    if (!repo.IsBusy)
                    {
                        OnCreatePullRequest?.Invoke(repo);
                    }
                }),
            new(
                Id: "toggle-branch-graph",
                Label: AppLangResources.Get(AppLangResourceKind.ExplorerBranchGraph),
                Icon: ArcIcons.GitBranch,
                OnClick: () =>
                {
                    repo.IsBranchGraphVisible = !repo.IsBranchGraphVisible;
                    OnToggleBranchGraph?.Invoke(repo);
                    Invalidate();
                }),
            ArcMenuItem.Separator("git-more-sep-stage"),
            new(
                Id: "stage-all",
                Label: AppLangResources.Get(AppLangResourceKind.ExplorerStageAll),
                Icon: ArcIcons.Plus,
                OnClick: () =>
                {
                    if (repo.IsBusy)
                    {
                        return;
                    }

                    if (OnStageAll is not null)
                    {
                        OnStageAll(repo);
                    }
                    else
                    {
                        repo.StageAll();
                    }

                    Invalidate();
                }),
            new(
                Id: "unstage-all",
                Label: AppLangResources.Get(AppLangResourceKind.ExplorerUnstageAll),
                Icon: ArcIcons.Minus,
                OnClick: () =>
                {
                    if (repo.IsBusy)
                    {
                        return;
                    }

                    if (OnUnstageAll is not null)
                    {
                        OnUnstageAll(repo);
                    }
                    else
                    {
                        repo.UnstageAll();
                    }

                    Invalidate();
                }),
            new(
                Id: "refresh",
                Label: refreshTip,
                Icon: ArcIcons.RefreshCw,
                OnClick: () =>
                {
                    if (!repo.IsBusy)
                    {
                        OnRefreshRepository?.Invoke(repo);
                    }
                }),
        };

        rightChildren.Add(new DropdownMenu
        {
            Trigger = new Div
            {
                Class = "octopus-explorer-icon-btn",
                Attributes = { ["title"] = moreTip, ["aria-label"] = moreTip },
                Children = [new Icon { Document = ArcIcons.Ellipsis, Size = "13px" }],
            },
            Items = moreItems,
        });

        var header = new Div
        {
            Class = "octopus-explorer-header",
            Children =
            {
                new Div
                {
                    Style = "display: flex; flex-direction: row; align-items: center; gap: 4px; flex: 1; min-width: 0; overflow: hidden;",
                    Children = leftChildren,
                },
                new Div
                {
                    Style = "display: flex; flex-direction: row; align-items: center; gap: 0; flex-shrink: 0;",
                    Children = rightChildren,
                },
            },
        };

        var body = new Div
        {
            Class = isMulti ? "octopus-git-repo-block multi" : "octopus-git-repo-block",
            Children = { header },
        };

        if (repo.IsExpanded)
        {
            var conflicted = repo.UnstagedChanges.Where(static c => c.Kind == GitChangeKind.Conflicted)
                .Concat(repo.StagedChanges.Where(static c => c.Kind == GitChangeKind.Conflicted))
                .ToList();
            var stagedNonConflict = repo.StagedChanges.Where(static c => c.Kind != GitChangeKind.Conflicted).ToList();
            var unstagedTracked = repo.UnstagedChanges.Where(static c => c.Kind != GitChangeKind.Untracked && c.Kind != GitChangeKind.Conflicted).ToList();
            var untracked = repo.UnstagedChanges.Where(static c => c.Kind == GitChangeKind.Untracked).ToList();

            body.Children.Add(BuildCommitBox(repo, isZh));

            if (repo.ActivePullRequest is { } activePr)
            {
                body.Children.Add(BuildActivePrCard(repo, activePr, isZh));
            }

            var sectionsWrap = new Div
            {
                Style = "display: flex; flex-direction: column; padding: 0 4px; gap: 2px;",
            };

            if (conflicted.Count > 0)
            {
                sectionsWrap.Children.Add(BuildConflictedSection(repo, conflicted, isZh));
            }

            sectionsWrap.Children.Add(BuildChangesSection(
                repo,
                stagedNonConflict,
                AppLangResources.Get(AppLangResourceKind.ExplorerStagedChanges),
                slot: "git-staged-section",
                sectionKey: $"{repo.RepoId}:staged",
                isStaged: true,
                isUntracked: false));

            sectionsWrap.Children.Add(BuildChangesSection(
                repo,
                unstagedTracked,
                AppLangResources.Get(AppLangResourceKind.ExplorerChanges),
                slot: "git-unstaged-section",
                sectionKey: $"{repo.RepoId}:unstaged",
                isStaged: false,
                isUntracked: false));

            if (untracked.Count > 0)
            {
                sectionsWrap.Children.Add(BuildChangesSection(
                    repo,
                    untracked,
                    AppLangResources.Get(AppLangResourceKind.ExplorerUntracked),
                    slot: "git-untracked-section",
                    sectionKey: $"{repo.RepoId}:untracked",
                    isStaged: false,
                    isUntracked: true));
            }

            if (repo.TotalChangeCount == 0)
            {
                sectionsWrap.Children.Add(new Span
                {
                    Class = "octopus-explorer-hint",
                    Style = "padding: 4px 8px;",
                    Children = { new Text(AppLangResources.Get(AppLangResourceKind.ExplorerClean)) },
                });
            }

            if (repo.CommitEntries.Count > 0 || repo.CanLoadMoreCommits)
            {
                sectionsWrap.Children.Add(BuildCommitsSection(repo, isZh));
            }

            sectionsWrap.Children.Add(BuildBranchGraphSection(repo, isZh));

            body.Children.Add(sectionsWrap);
        }

        return new Div
        {
            Key = repo.RepoId,
            Attributes =
            {
                ["data-slot"] = "git-repo-group",
                ["data-repo-id"] = repo.RepoId,
                ["data-busy"] = repo.IsBusy ? "true" : "false",
            },
            Children = { body },
        };
    }

    private Node BuildCommitBox(AwGitRepositoryGroup repo, bool isZh)
    {
        var isCommitting = repo.IsBusy && string.Equals(repo.BusyAction, "commit", StringComparison.Ordinal);
        var hasChanges = repo.StagedChanges.Count > 0 || repo.UnstagedChanges.Count > 0;
        var canCommit = !repo.IsBusy
            && !string.IsNullOrWhiteSpace(repo.CommitMessage)
            && (hasChanges || repo.IsAmendCommit);

        var commitLabel = repo.IsAmendCommit
            ? AppLangResources.Get(AppLangResourceKind.ExplorerAmend)
            : repo.StagedChanges.Count == 0 && repo.UnstagedChanges.Count > 0
                ? AppLangResources.Get(AppLangResourceKind.ExplorerStageAllAndCommit)
                : AppLangResources.Get(AppLangResourceKind.ExplorerCommit);

        var commitBtnChildren = isCommitting
            ? new NodeList
            {
                new Div
                {
                    Style = "display: inline-flex; flex-direction: row; align-items: center; justify-content: center; gap: 6px;",
                    Children =
                    {
                        new ProgressRing { Indeterminate = true, Size = 12f },
                        new Text(AppLangResources.Get(AppLangResourceKind.ExplorerBusyCommit)),
                    },
                },
            }
            : new NodeList { new Text(commitLabel) };

        var commitBtn = new Div
        {
            Style = "display: flex; flex-direction: row; align-items: center; justify-content: center; width: 100%; box-sizing: border-box; cursor: pointer; user-select: none;",
            Attributes =
            {
                ["role"] = "button",
                ["data-slot"] = "git-commit-btn",
                ["data-repo-id"] = repo.RepoId,
                ["data-disabled"] = !canCommit ? "true" : "false",
            },
            OnClick = _ =>
            {
                if (!canCommit)
                {
                    return;
                }

                var message = repo.CommitMessage.Trim();
                if (message.Length == 0)
                {
                    return;
                }

                if (OnCommitRequested is not null)
                {
                    repo.CommitMessage = string.Empty;
                    OnCommitRequested(repo, message);
                    Invalidate();
                }
                else
                {
                    if (repo.StagedChanges.Count == 0 && repo.UnstagedChanges.Count > 0)
                    {
                        repo.StageAll();
                    }

                    if (repo.CommitStaged() is { } commit)
                    {
                        OnCommitted?.Invoke(repo, commit);
                        Invalidate();
                    }
                }
            },
            Children = commitBtnChildren,
        };
        if (isCommitting)
        {
            commitBtn.Attributes["data-busy-action"] = "commit";
        }

        var commitChildren = new NodeList
        {
            new Textarea
            {
                Value = repo.CommitMessage,
                Placeholder = AppLangResources.Get(AppLangResourceKind.ExplorerCommitMessage),
                Rows = 2,
                ValueChanged = v =>
                {
                    repo.CommitMessage = v;
                    Invalidate();
                },
                Rest = new AttributeDictionary { ["data-slot"] = "git-commit-input" },
            },
            new Div
            {
                Style = "display: flex; flex-direction: row; align-items: center; justify-content: space-between; gap: 6px; padding: 1px 0;",
                Children =
                {
                    new Checkbox
                    {
                        Checked = repo.IsAmendCommit,
                        Label = AppLangResources.Get(AppLangResourceKind.ExplorerAmend),
                        CheckedChanged = v =>
                        {
                            repo.IsAmendCommit = v;
                            OnToggleAmend?.Invoke(repo, v);
                            Invalidate();
                        },
                        Rest = new AttributeDictionary { ["data-slot"] = "git-amend-checkbox" },
                    },
                },
            },
            commitBtn,
        };

        if (!string.IsNullOrWhiteSpace(repo.StatusMessage))
        {
            var closeLabel = AppLangResources.Get(AppLangResourceKind.CloseItem);
            commitChildren.Add(new Div
            {
                Class = repo.StatusIsError ? "octopus-git-status-strip error" : "octopus-git-status-strip success",
                Attributes =
                {
                    ["data-slot"] = "git-repo-status",
                    ["data-status-tone"] = repo.StatusIsError ? "error" : "success",
                    ["data-repo-id"] = repo.RepoId,
                },
                Children =
                {
                    new Span
                    {
                        Class = "octopus-git-status-icon",
                        Children =
                        {
                            new Icon
                            {
                                Document = repo.StatusIsError ? ArcIcons.CircleAlert : ArcIcons.Check,
                                Size = "12px",
                            },
                        },
                    },
                    new Span
                    {
                        Class = "octopus-git-status-text",
                        Children = { new Text(repo.StatusMessage!) },
                    },
                    new Div
                    {
                        Class = "octopus-git-status-dismiss",
                        Attributes =
                        {
                            ["data-slot"] = "git-repo-status-dismiss",
                            ["title"] = closeLabel,
                            ["aria-label"] = closeLabel,
                        },
                        OnClick = e =>
                        {
                            e.StopPropagation();
                            repo.StatusMessage = null;
                            repo.StatusIsError = false;
                            Invalidate();
                        },
                        Children = [new Icon { Document = ArcIcons.X, Size = "11px" }],
                    },
                },
            });
        }

        if (!string.IsNullOrWhiteSpace(repo.OperationState))
        {
            commitChildren.Add(BuildOperationBanner(repo, isZh));
        }

        return new Div
        {
            Style = "display: flex; flex-direction: column; gap: var(--octopus-git-commit-spacing, 4px); margin: 2px 8px 4px 8px;",
            Children = commitChildren,
        };
    }

    private Node BuildOperationBanner(AwGitRepositoryGroup repo, bool isZh)
    {
        var opState = repo.OperationState!;
        var title = isZh ? $"{opState} 进行中" : $"{opState} in progress";
        var actions = new NodeList
        {
            new ArcButton
            {
                Variant = ButtonVariant.Primary,
                Size = ControlSize.Small,
                Disabled = repo.IsBusy,
                OnClick = _ => OnContinueOperation?.Invoke(repo),
                Rest = new AttributeDictionary { ["data-slot"] = "git-op-continue-btn" },
                Children = new NodeList { new Text(isZh ? "继续" : "Continue") },
            },
            new ArcButton
            {
                Variant = ButtonVariant.Secondary,
                Size = ControlSize.Small,
                Disabled = repo.IsBusy,
                OnClick = _ => OnSkipOperation?.Invoke(repo),
                Rest = new AttributeDictionary { ["data-slot"] = "git-op-skip-btn" },
                Children = new NodeList { new Text(isZh ? "跳过" : "Skip") },
            },
            new ArcButton
            {
                Variant = ButtonVariant.Ghost,
                Size = ControlSize.Small,
                Disabled = repo.IsBusy,
                OnClick = _ => OnAbortOperation?.Invoke(repo),
                Rest = new AttributeDictionary { ["data-slot"] = "git-op-abort-btn" },
                Children = new NodeList { new Text(isZh ? "中止" : "Abort") },
            },
        };

        var bannerChildren = new NodeList
        {
            new Div
            {
                Style = "display: flex; flex-direction: row; align-items: center; gap: 5px;",
                Children =
                {
                    new Icon { Document = ArcIcons.TriangleAlert, Size = "12px" },
                    new Span
                    {
                        Style = "font-size: 11.5px; font-weight: 600; color: var(--arc-warning);",
                        Children = { new Text(title) },
                    },
                },
            },
        };

        if (!string.IsNullOrWhiteSpace(repo.OperationDetail))
        {
            bannerChildren.Add(new Span
            {
                Class = "octopus-explorer-hint",
                Style = "white-space: normal; word-break: break-word;",
                Children = { new Text(repo.OperationDetail!) },
            });
        }

        bannerChildren.Add(new Div
        {
            Style = "display: flex; flex-direction: row; flex-wrap: wrap; gap: 4px;",
            Children = actions,
        });

        return new Div
        {
            Class = "octopus-git-operation-banner",
            Attributes =
            {
                ["data-slot"] = "git-operation-banner",
                ["data-operation"] = opState,
            },
            Children = bannerChildren,
        };
    }

    private Node BuildActivePrCard(AwGitRepositoryGroup repo, AwGitPullRequestSummary pr, bool isZh)
    {
        var stateTone = pr.State.ToLowerInvariant() switch
        {
            "merged" => BadgeVariant.Accent,
            "open" => BadgeVariant.Success,
            "closed" => BadgeVariant.Danger,
            _ => BadgeVariant.Secondary,
        };

        var headerTitle = string.Create(CultureInfo.InvariantCulture, $"#{pr.Number} {pr.Title}");
        var cardChildren = new NodeList
        {
            new Div
            {
                Style = "display: flex; flex-direction: row; align-items: center; justify-content: space-between; gap: 6px;",
                Children =
                {
                    new Span
                    {
                        Class = "octopus-tree-name",
                        Style = "font-weight: 600;",
                        Attributes = { ["title"] = headerTitle },
                        Children = { new Text(headerTitle) },
                    },
                    new Badge
                    {
                        Variant = stateTone,
                        Children = new NodeList { new Text(pr.State) },
                    },
                },
            },
        };

        if (!string.IsNullOrWhiteSpace(pr.ChecksSummary))
        {
            cardChildren.Add(new Span
            {
                Class = "octopus-explorer-hint",
                Attributes = { ["data-slot"] = "git-pr-checks-summary" },
                Children = { new Text(pr.ChecksSummary!) },
            });
        }

        cardChildren.Add(new Div
        {
            Style = "display: flex; flex-direction: row; align-items: center; gap: 4px;",
            Children =
            {
                new ArcButton
                {
                    Variant = ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    OnClick = _ => OnOpenPullRequest?.Invoke(repo, pr),
                    Rest = new AttributeDictionary { ["data-slot"] = "git-pr-open-browser-btn" },
                    Children = new NodeList
                    {
                        new Icon { Document = ArcIcons.ExternalLink, Size = "11px" },
                        new Span { Style = "margin-left: 4px;", Children = { new Text(isZh ? "在浏览器中打开" : "Open in Browser") } },
                    },
                },
            },
        });

        return new Div
        {
            Class = "octopus-git-pr-card",
            Attributes =
            {
                ["data-slot"] = "git-active-pr-card",
                ["data-pr-number"] = pr.Number.ToString(CultureInfo.InvariantCulture),
            },
            Children = cardChildren,
        };
    }

    private Node BuildConflictedSection(AwGitRepositoryGroup repo, IReadOnlyList<GitChange> conflicted, bool isZh)
    {
        var sectionKey = $"{repo.RepoId}:conflicted";
        var isExpanded = !_collapsedSections.Contains(sectionKey);
        var sectionTitle = isZh ? "合并冲突" : "Conflicts";

        var section = new Div
        {
            Attributes = { ["data-slot"] = "git-conflicted-section" },
            Class = "octopus-git-section-divider",
            Style = "display: flex; flex-direction: column; gap: 1px;",
            Children =
            {
                new Div
                {
                    Class = "octopus-git-section-header",
                    OnClick = _ =>
                    {
                        if (!_collapsedSections.Remove(sectionKey))
                        {
                            _collapsedSections.Add(sectionKey);
                        }

                        Invalidate();
                    },
                    Children =
                    {
                        new Span
                        {
                            Class = "octopus-explorer-caption",
                            Style = "flex: 1; color: var(--arc-danger);",
                            Children = { new Text(sectionTitle) },
                        },
                        new Span
                        {
                            Class = "octopus-git-count-pill",
                            Style = "color: var(--arc-danger);",
                            Children = { new Text(conflicted.Count.ToString(CultureInfo.InvariantCulture)) },
                        },
                        new Div
                        {
                            Class = isExpanded ? "octopus-disclosure-chevron expanded" : "octopus-disclosure-chevron",
                            Children = { new Icon { Document = ArcIcons.ChevronDown, Size = "12px" } },
                        },
                    },
                },
            },
        };

        if (!isExpanded)
        {
            return section;
        }

        var oursShort = AppLangResources.Get(AppLangResourceKind.GitConflictOursShort);
        var theirsShort = AppLangResources.Get(AppLangResourceKind.GitConflictTheirsShort);
        var oursTip = isZh ? "使用当前更改 (Ours)" : "Use Ours";
        var theirsTip = isZh ? "使用传入更改 (Theirs)" : "Use Theirs";
        var mergeTip = isZh ? "打开三方合并" : "Open 3-Way Merge";

        foreach (var change in conflicted)
        {
            var captured = change;
            var (fileName, dirPath) = SplitPath(change.Path);
            var rowChildren = new NodeList
            {
                new FileIconView { IconKey = FileIcons.KeyFor(fileName, isDirectory: false), Size = 14 },
                new Span
                {
                    Class = "octopus-tree-name git-del",
                    Attributes = { ["title"] = change.Path },
                    Children = { new Text(fileName) },
                },
            };

            if (!string.IsNullOrWhiteSpace(dirPath))
            {
                rowChildren.Add(new Span
                {
                    Class = "octopus-tree-subpath",
                    Attributes = { ["title"] = dirPath },
                    Children = { new Text(dirPath) },
                });
            }

            rowChildren.Add(new Div
            {
                Class = "octopus-git-conflict-actions",
                Children =
                {
                    new Div
                    {
                        Class = "octopus-git-inline-text-btn",
                        Attributes =
                        {
                            ["data-slot"] = "git-conflict-ours-btn",
                            ["title"] = oursTip,
                            ["aria-label"] = oursTip,
                        },
                        OnClick = e =>
                        {
                            e.StopPropagation();
                            if (!repo.IsBusy)
                            {
                                OnResolveConflictUseOurs?.Invoke(repo, captured);
                            }
                        },
                        Children = { new Text(oursShort) },
                    },
                    new Div
                    {
                        Class = "octopus-git-inline-text-btn",
                        Attributes =
                        {
                            ["data-slot"] = "git-conflict-theirs-btn",
                            ["title"] = theirsTip,
                            ["aria-label"] = theirsTip,
                        },
                        OnClick = e =>
                        {
                            e.StopPropagation();
                            if (!repo.IsBusy)
                            {
                                OnResolveConflictUseTheirs?.Invoke(repo, captured);
                            }
                        },
                        Children = { new Text(theirsShort) },
                    },
                    new Div
                    {
                        Class = "octopus-git-inline-btn",
                        Attributes =
                        {
                            ["data-slot"] = "git-conflict-merge-btn",
                            ["title"] = mergeTip,
                            ["aria-label"] = mergeTip,
                        },
                        OnClick = e =>
                        {
                            e.StopPropagation();
                            OnOpenThreeWayMerge?.Invoke(repo, captured);
                        },
                        Children = [new Icon { Document = AwExplorerIcons.GitMerge, Size = "12px" }],
                    },
                },
            });

            rowChildren.Add(new Div
            {
                Class = "octopus-git-status-pill del",
                Children = [new Text("!")],
            });

            section.Children.Add(new Div
            {
                Key = $"conflict-{change.Path}",
                Class = "octopus-git-change-row",
                Attributes = { ["data-slot"] = "git-conflict-row", ["data-path"] = change.Path },
                OnClick = _ => OnOpenThreeWayMerge?.Invoke(repo, captured),
                Children = rowChildren,
            });
        }

        return section;
    }

    private Node BuildChangesSection(
        AwGitRepositoryGroup repo,
        IReadOnlyList<GitChange> items,
        string sectionTitle,
        string slot,
        string sectionKey,
        bool isStaged,
        bool isUntracked)
    {
        var isExpanded = !_collapsedSections.Contains(sectionKey);
        var bulkActionLabel = AppLangResources.Get(isStaged ? AppLangResourceKind.ExplorerUnstageAll : AppLangResourceKind.ExplorerStageAll);

        var headerActions = new NodeList();
        if (items.Count > 0)
        {
            if (!isStaged)
            {
                var discardGroupTip = AppLangResources.Get(isUntracked
                    ? AppLangResourceKind.ExplorerDeleteAllUntracked
                    : AppLangResourceKind.ExplorerDiscardAll);
                headerActions.Add(new Div
                {
                    Class = "octopus-git-inline-btn danger",
                    Attributes =
                    {
                        ["data-slot"] = "git-group-discard",
                        ["title"] = discardGroupTip,
                        ["aria-label"] = discardGroupTip,
                    },
                    OnClick = e =>
                    {
                        e.StopPropagation();
                        if (repo.IsBusy)
                        {
                            return;
                        }

                        if (OnDiscardGroup is not null)
                        {
                            OnDiscardGroup(repo, isUntracked);
                        }
                        else if (OnDiscardChange is not null)
                        {
                            foreach (var item in items.ToList())
                            {
                                OnDiscardChange(repo, item);
                            }
                        }
                        else
                        {
                            foreach (var item in items.ToList())
                            {
                                repo.DiscardChange(item.Path);
                            }
                        }

                        Invalidate();
                    },
                    Children = [new Icon { Document = isUntracked ? ArcIcons.Trash2 : ArcIcons.Undo2, Size = "12px" }],
                });
            }

            headerActions.Add(new Div
            {
                Class = "octopus-git-inline-btn",
                Attributes = { ["title"] = bulkActionLabel, ["aria-label"] = bulkActionLabel },
                OnClick = e =>
                {
                    e.StopPropagation();
                    if (repo.IsBusy)
                    {
                        return;
                    }

                    if (isStaged)
                    {
                        if (OnUnstageAll is not null)
                        {
                            OnUnstageAll(repo);
                        }
                        else
                        {
                            repo.UnstageAll();
                        }
                    }
                    else if (OnStageAll is not null)
                    {
                        OnStageAll(repo);
                    }
                    else if (OnStageChange is not null)
                    {
                        foreach (var item in items.ToList())
                        {
                            OnStageChange(repo, item);
                        }
                    }
                    else
                    {
                        foreach (var item in items.ToList())
                        {
                            repo.StageChange(item.Path);
                        }
                    }

                    Invalidate();
                },
                Children = [new Icon { Document = isStaged ? ArcIcons.Minus : ArcIcons.Plus, Size = "12px" }],
            });
        }

        var section = new Div
        {
            Attributes = { ["data-slot"] = slot },
            Class = "octopus-git-section-divider",
            Style = "display: flex; flex-direction: column; gap: 1px;",
            Children =
            {
                new Div
                {
                    Class = "octopus-git-section-header",
                    OnClick = _ =>
                    {
                        if (!_collapsedSections.Remove(sectionKey))
                        {
                            _collapsedSections.Add(sectionKey);
                        }

                        Invalidate();
                    },
                    Children =
                    {
                        new Span
                        {
                            Class = "octopus-explorer-caption",
                            Style = "flex: 1;",
                            Children = { new Text(sectionTitle) },
                        },
                        new Div
                        {
                            Class = "octopus-git-row-actions",
                            Children = headerActions,
                        },
                        new Span
                        {
                            Class = "octopus-git-count-pill",
                            Children = { new Text(items.Count.ToString(CultureInfo.InvariantCulture)) },
                        },
                        new Div
                        {
                            Class = isExpanded ? "octopus-disclosure-chevron expanded" : "octopus-disclosure-chevron",
                            Children = { new Icon { Document = ArcIcons.ChevronDown, Size = "12px" } },
                        },
                    },
                },
            },
        };

        if (!isExpanded)
        {
            return section;
        }

        var diffTip = AppLangResources.Get(AppLangResourceKind.ExplorerShowDiff);
        var openFileTip = AppLangResources.Get(AppLangResourceKind.ExplorerOpenSourceFile);
        var discardTip = AppLangResources.Get(AppLangResourceKind.ExplorerDiscard);
        var stageTip = AppLangResources.Get(isStaged ? AppLangResourceKind.ExplorerUnstage : AppLangResourceKind.ExplorerStage);

        foreach (var change in items)
        {
            var changePath = change.Path;
            var captured = change;
            var (fileName, dirPath) = SplitPath(changePath);
            var tone = change.Kind switch
            {
                GitChangeKind.Added or GitChangeKind.Untracked => "add",
                GitChangeKind.Deleted or GitChangeKind.Conflicted => "del",
                GitChangeKind.Renamed => "ren",
                _ => "mod",
            };
            var letter = change.Kind switch
            {
                GitChangeKind.Added => "A",
                GitChangeKind.Untracked => "U",
                GitChangeKind.Deleted => "D",
                GitChangeKind.Renamed => "R",
                GitChangeKind.Conflicted => "!",
                _ => "M",
            };

            var rowActions = new NodeList();
            if (change.Kind != GitChangeKind.Deleted)
            {
                rowActions.Add(new Div
                {
                    Class = "octopus-git-inline-btn",
                    Attributes =
                    {
                        ["data-slot"] = "git-row-open-file",
                        ["title"] = openFileTip,
                        ["aria-label"] = openFileTip,
                    },
                    OnClick = e =>
                    {
                        e.StopPropagation();
                        OnOpenSourceFile?.Invoke(repo, captured);
                    },
                    Children = [new Icon { Document = ArcIcons.FileText, Size = "12px" }],
                });
            }

            rowActions.Add(new Div
            {
                Class = "octopus-git-inline-btn",
                Attributes = { ["data-slot"] = "git-row-diff", ["title"] = diffTip },
                OnClick = e =>
                {
                    e.StopPropagation();
                    OnOpenDiff?.Invoke(repo, captured);
                },
                Children = [new Icon { Document = ArcIcons.Eye, Size = "12px" }],
            });

            if (!isStaged)
            {
                rowActions.Add(new Div
                {
                    Class = "octopus-git-inline-btn danger",
                    Attributes = { ["data-slot"] = "git-row-discard", ["title"] = discardTip },
                    OnClick = e =>
                    {
                        e.StopPropagation();
                        if (repo.IsBusy)
                        {
                            return;
                        }

                        if (OnDiscardChange is not null)
                        {
                            OnDiscardChange(repo, captured);
                        }
                        else
                        {
                            repo.DiscardChange(changePath);
                        }

                        Invalidate();
                    },
                    Children = [new Icon { Document = ArcIcons.Undo2, Size = "12px" }],
                });
            }

            rowActions.Add(new Div
            {
                Class = "octopus-git-inline-btn",
                Attributes = { ["data-slot"] = isStaged ? "git-row-unstage" : "git-row-stage", ["title"] = stageTip },
                OnClick = e =>
                {
                    e.StopPropagation();
                    if (repo.IsBusy)
                    {
                        return;
                    }

                    if (isStaged)
                    {
                        if (OnUnstageChange is not null)
                        {
                            OnUnstageChange(repo, captured);
                        }
                        else
                        {
                            repo.UnstageChange(changePath);
                        }
                    }
                    else if (OnStageChange is not null)
                    {
                        OnStageChange(repo, captured);
                    }
                    else
                    {
                        repo.StageChange(changePath);
                    }

                    Invalidate();
                },
                Children = [new Icon { Document = isStaged ? ArcIcons.Minus : ArcIcons.Plus, Size = "12px" }],
            });

            var rowChildren = new NodeList
            {
                new FileIconView { IconKey = FileIcons.KeyFor(fileName, isDirectory: false), Size = 14 },
                new Span
                {
                    Class = "octopus-tree-name",
                    Attributes = { ["title"] = changePath },
                    Children = { new Text(fileName) },
                },
            };

            if (!string.IsNullOrWhiteSpace(dirPath))
            {
                rowChildren.Add(new Span
                {
                    Class = "octopus-tree-subpath",
                    Style = "max-width: 96px;",
                    Attributes = { ["title"] = dirPath },
                    Children = { new Text(dirPath) },
                });
            }

            rowChildren.Add(new Div
            {
                Class = "octopus-git-row-actions",
                Children = rowActions,
            });

            rowChildren.Add(new Div
            {
                Class = $"octopus-git-status-pill {tone}",
                Children = [new Text(letter)],
            });

            section.Children.Add(new Div
            {
                Key = $"{(isStaged ? "s" : "u")}-{changePath}",
                Class = "octopus-git-change-row",
                Attributes = { ["data-slot"] = "git-change-row", ["data-path"] = changePath },
                OnClick = _ => OnOpenDiff?.Invoke(repo, captured),
                Children = rowChildren,
            });
        }

        return section;
    }

    private Node BuildCommitsSection(AwGitRepositoryGroup repo, bool isZh)
    {
        var sectionKey = $"{repo.RepoId}:commits";
        var isExpanded = !_collapsedSections.Contains(sectionKey);

        var list = new Div
        {
            Attributes = { ["data-slot"] = "git-commits-section" },
            Class = "octopus-git-section-divider",
            Style = "display: flex; flex-direction: column; gap: 2px;",
            Children =
            {
                new Div
                {
                    Class = "octopus-git-section-header",
                    OnClick = _ =>
                    {
                        if (!_collapsedSections.Remove(sectionKey))
                        {
                            _collapsedSections.Add(sectionKey);
                        }

                        Invalidate();
                    },
                    Children =
                    {
                        new Span
                        {
                            Class = "octopus-explorer-caption",
                            Style = "flex: 1;",
                            Children = { new Text(AppLangResources.Get(AppLangResourceKind.ExplorerRecentCommits)) },
                        },
                        new Span
                        {
                            Class = "octopus-git-count-pill",
                            Children = { new Text(repo.CommitEntries.Count.ToString(CultureInfo.InvariantCulture)) },
                        },
                        new Div
                        {
                            Class = isExpanded ? "octopus-disclosure-chevron expanded" : "octopus-disclosure-chevron",
                            Children = { new Icon { Document = ArcIcons.ChevronDown, Size = "12px" } },
                        },
                    },
                },
            },
        };

        if (isExpanded)
        {
            foreach (var commit in repo.CommitEntries)
            {
                var capturedCommit = commit;
                var meta = BuildCommitMeta(commit);
                var middleChildren = new NodeList
                {
                    new Span
                    {
                        Class = "octopus-tree-name",
                        Style = "flex: 1; min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap;",
                        Attributes = { ["title"] = commit.Subject },
                        Children = { new Text(commit.Subject) },
                    },
                };

                if (!string.IsNullOrWhiteSpace(meta))
                {
                    middleChildren.Add(new Span
                    {
                        Class = "octopus-explorer-hint",
                        Style = "font-size: 10.5px; white-space: nowrap; overflow: hidden; text-overflow: ellipsis;",
                        Children = { new Text(meta) },
                    });
                }

                list.Children.Add(new Div
                {
                    Key = commit.Hash,
                    Class = "octopus-git-change-row",
                    Style = "height: auto; min-height: 24px; padding: 3px 6px; gap: 6px; align-items: flex-start;",
                    Attributes =
                    {
                        ["data-slot"] = "git-commit-row",
                        ["data-hash"] = commit.Hash,
                        ["data-expanded"] = commit.IsExpanded ? "true" : "false",
                    },
                    OnClick = _ =>
                    {
                        capturedCommit.IsExpanded = !capturedCommit.IsExpanded;
                        OnToggleCommitFiles?.Invoke(repo, capturedCommit);
                        Invalidate();
                    },
                    Children =
                    {
                        new Span
                        {
                            Class = "octopus-explorer-hint",
                            Style = "font-family: var(--arc-font-mono); font-size: 10.5px; margin-top: 1px; flex-shrink: 0;",
                            Children = { new Text(commit.ShortHash) },
                        },
                        new Div
                        {
                            Style = "display: flex; flex-direction: column; flex: 1; min-width: 0; gap: 1px;",
                            Children = middleChildren,
                        },
                        new Div
                        {
                            Class = commit.IsExpanded ? "octopus-disclosure-chevron expanded" : "octopus-disclosure-chevron",
                            Style = "margin-top: 2px;",
                            Children = { new Icon { Document = ArcIcons.ChevronDown, Size = "12px" } },
                        },
                    },
                });

                if (commit.IsExpanded)
                {
                    if (commit.IsLoadingFiles)
                    {
                        list.Children.Add(new Div
                        {
                            Style = "display: flex; flex-direction: row; align-items: center; gap: 6px; padding: 2px 6px 4px 20px;",
                            Children =
                            {
                                new ProgressRing { Indeterminate = true, Size = 10f },
                                new Span
                                {
                                    Class = "octopus-explorer-hint",
                                    Children = { new Text(AppLangResources.Get(AppLangResourceKind.ExplorerCommitFiles)) },
                                },
                            },
                        });
                    }
                    else if (commit.ChangedFiles.Count == 0)
                    {
                        list.Children.Add(new Span
                        {
                            Class = "octopus-explorer-hint",
                            Style = "padding: 2px 6px 4px 20px;",
                            Children = { new Text(isZh ? "无变更文件" : "No changed files") },
                        });
                    }
                    else
                    {
                        foreach (var file in commit.ChangedFiles)
                        {
                            var capturedFile = file;
                            var (fileName, dirPath) = SplitPath(file.Path);
                            var (tone, letter) = ResolveChangeToneAndLetter(file.Kind);
                            var fileRowChildren = new NodeList
                            {
                                new FileIconView { IconKey = FileIcons.KeyFor(fileName, isDirectory: false), Size = 13 },
                                new Span
                                {
                                    Class = "octopus-tree-name",
                                    Attributes = { ["title"] = file.Path },
                                    Children = { new Text(fileName) },
                                },
                            };

                            if (!string.IsNullOrWhiteSpace(dirPath))
                            {
                                fileRowChildren.Add(new Span
                                {
                                    Class = "octopus-tree-subpath",
                                    Attributes = { ["title"] = dirPath },
                                    Children = { new Text(dirPath) },
                                });
                            }

                            fileRowChildren.Add(new Div
                            {
                                Class = $"octopus-git-status-pill {tone}",
                                Children = [new Text(letter)],
                            });

                            list.Children.Add(new Div
                            {
                                Key = $"{commit.Hash}:{file.Path}",
                                Class = "octopus-git-commit-file-row",
                                Attributes =
                                {
                                    ["data-slot"] = "git-commit-file-row",
                                    ["data-path"] = file.Path,
                                },
                                OnClick = _ => OnOpenCommitFileDiff?.Invoke(repo, capturedCommit, capturedFile),
                                Children = fileRowChildren,
                            });
                        }
                    }
                }
            }

            if (repo.IsLoadingMoreCommits)
            {
                list.Children.Add(new Div
                {
                    Class = "octopus-git-load-more-btn",
                    Attributes = { ["data-slot"] = "git-loading-more-commits" },
                    Children =
                    {
                        new ProgressRing { Indeterminate = true, Size = 12f },
                        new Text(AppLangResources.Get(AppLangResourceKind.ExplorerLoadingMoreCommits)),
                    },
                });
            }
            else if (repo.CanLoadMoreCommits)
            {
                list.Children.Add(new Div
                {
                    Class = "octopus-git-load-more-btn",
                    Attributes = { ["data-slot"] = "git-load-more-commits-btn" },
                    OnClick = _ => OnLoadMoreCommits?.Invoke(repo),
                    Children = { new Text(AppLangResources.Get(AppLangResourceKind.ExplorerLoadMoreCommits)) },
                });
            }
        }

        return list;
    }

    private Node BuildBranchGraphSection(AwGitRepositoryGroup repo, bool isZh)
    {
        var graphSection = new Div
        {
            Attributes = { ["data-slot"] = "git-branch-graph-section" },
            Class = "octopus-git-section-divider",
            Style = "display: flex; flex-direction: column; gap: 2px;",
            Children =
            {
                new Div
                {
                    Class = "octopus-git-section-header",
                    Attributes = { ["data-slot"] = "git-branch-graph-toggle" },
                    OnClick = _ =>
                    {
                        repo.IsBranchGraphVisible = !repo.IsBranchGraphVisible;
                        OnToggleBranchGraph?.Invoke(repo);
                        Invalidate();
                    },
                    Children =
                    {
                        new Icon { Document = ArcIcons.GitBranch, Size = "12px" },
                        new Span
                        {
                            Class = "octopus-explorer-caption",
                            Style = "flex: 1;",
                            Children = { new Text(AppLangResources.Get(AppLangResourceKind.ExplorerBranchGraph)) },
                        },
                        new Div
                        {
                            Class = repo.IsBranchGraphVisible ? "octopus-disclosure-chevron expanded" : "octopus-disclosure-chevron",
                            Children = { new Icon { Document = ArcIcons.ChevronDown, Size = "12px" } },
                        },
                    },
                },
            },
        };

        if (repo.IsBranchGraphVisible)
        {
            var graphBodyChildren = new NodeList();
            if (!string.IsNullOrWhiteSpace(repo.BranchGraphSummary))
            {
                graphBodyChildren.Add(new Span
                {
                    Class = "octopus-explorer-hint",
                    Style = "padding: 2px 6px;",
                    Children = { new Text(repo.BranchGraphSummary!) },
                });
            }

            if (repo.BranchGraphCommits.Count == 0)
            {
                graphBodyChildren.Add(new Span
                {
                    Class = "octopus-explorer-hint",
                    Style = "padding: 4px 6px;",
                    Children =
                    {
                        new Text(repo.IsBusy
                            ? AppLangResources.Get(AppLangResourceKind.ExplorerLoadingBranchGraph)
                            : (isZh ? "暂无分支图数据" : "No branch graph commits loaded")),
                    },
                });
            }
            else
            {
                foreach (var graphCommit in repo.BranchGraphCommits)
                {
                    var rowChildren = new NodeList
                    {
                        new Div { Class = "octopus-git-graph-dot" },
                        new Span
                        {
                            Class = "octopus-explorer-hint",
                            Style = "font-family: var(--arc-font-mono); font-size: 10.5px; flex-shrink: 0;",
                            Children = { new Text(graphCommit.ShortHash) },
                        },
                    };

                    foreach (var branch in graphCommit.Branches)
                    {
                        rowChildren.Add(new Span
                        {
                            Class = "octopus-ex-chip",
                            Style = "flex-shrink: 0;",
                            Children = { new Text(branch) },
                        });
                    }

                    if (!string.IsNullOrWhiteSpace(graphCommit.Tag))
                    {
                        rowChildren.Add(new Span
                        {
                            Class = "octopus-ex-chip",
                            Style = "flex-shrink: 0;",
                            Children = { new Text(graphCommit.Tag!) },
                        });
                    }

                    rowChildren.Add(new Span
                    {
                        Class = "octopus-tree-name",
                        Attributes = { ["title"] = graphCommit.Subject },
                        Children = { new Text(graphCommit.Subject) },
                    });

                    graphBodyChildren.Add(new Div
                    {
                        Key = $"graph-{graphCommit.Hash}",
                        Class = "octopus-git-graph-row",
                        Children = rowChildren,
                    });
                }
            }

            graphSection.Children.Add(new Div
            {
                Class = "octopus-git-branch-graph-body",
                Attributes = { ["data-slot"] = "git-branch-graph-body" },
                Children = graphBodyChildren,
            });
        }

        return graphSection;
    }

    private static string BuildCommitMeta(AwGitCommitEntry commit)
    {
        var hasAuthor = !string.IsNullOrWhiteSpace(commit.Author);
        var hasTime = !string.IsNullOrWhiteSpace(commit.RelativeTime);
        if (hasAuthor && hasTime)
        {
            return $"{commit.Author} · {commit.RelativeTime}";
        }

        return hasAuthor ? commit.Author : commit.RelativeTime;
    }

    private static (string Tone, string Letter) ResolveChangeToneAndLetter(GitChangeKind kind) => kind switch
    {
        GitChangeKind.Added => ("add", "A"),
        GitChangeKind.Untracked => ("add", "U"),
        GitChangeKind.Deleted => ("del", "D"),
        GitChangeKind.Renamed => ("ren", "R"),
        GitChangeKind.Conflicted => ("del", "!"),
        _ => ("mod", "M"),
    };

    private static (string Name, string Directory) SplitPath(string relativePath)
    {
        var normalized = relativePath.Replace('\\', '/');
        var slash = normalized.LastIndexOf('/');
        if (slash < 0)
        {
            return (normalized, string.Empty);
        }

        return (normalized[(slash + 1)..], normalized[..slash]);
    }
}
