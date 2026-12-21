using AwA.Arc;
using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.Mobile.Common;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using MobileButton = AwA.Arc.Mobile.Button;
using MobileButtonVariant = AwA.Arc.Mobile.ButtonVariant;

namespace Octopus.Mobile.Projects;

/// <summary>
/// Unified project hub: Sessions, Files, Git Changes, and Branch Workspaces switched via <see cref="Segmented"/>.
/// </summary>
public sealed class ProjectHubPage : Component
{
    private string _activeTab = "sessions";
    private IReadOnlyList<RemoteChange> _changes = [];
    private bool _changesLoaded;
    private bool _changesLoading;
    private string? _changesError;
    private CancellationTokenSource? _changesCts;

    public required RemoteProject Project { get; set; }
    public int InitialTab { get; set; }
    public IRemoteWorkspace? Workspace { get; set; }
    public INavigator? Navigator { get; set; }
    public MobileSafeAreaState? SafeArea { get; set; }

    protected override void OnMount()
    {
        _activeTab = InitialTab switch
        {
            1 => "files",
            2 => "changes",
            3 => "workspaces",
            _ => "sessions",
        };
        Workspace?.Changed += OnChanged;
        SafeArea?.SafeAreaChanged += OnSafeAreaChanged;

        if (_activeTab == "changes")
        {
            _ = LoadChangesAsync();
        }
    }

    protected override void OnUnmount()
    {
        Workspace?.Changed -= OnChanged;
        SafeArea?.SafeAreaChanged -= OnSafeAreaChanged;
        CancelChangesLoad();
    }

    private void OnChanged() => MobileUiDispatcher.Post(() =>
    {
        if (!IsMounted) return;
        Invalidate();
    });

    private void OnSafeAreaChanged(AwAUI.Platform.Thickness _) { if (IsMounted) Invalidate(); }

    private void CancelChangesLoad()
    {
        var cts = Interlocked.Exchange(ref _changesCts, null);
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            cts.Dispose();
        }
    }

    private async Task LoadChangesAsync()
    {
        CancelChangesLoad();
        var cts = new CancellationTokenSource();
        _changesCts = cts;
        var ct = cts.Token;

        _changesLoading = true;
        _changesError = null;
        if (IsMounted) Invalidate();

        try
        {
            var workspace = Workspace ?? MobileHost.Workspace;
            var changes = await workspace.GetChangesAsync(Project, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return;

            MobileUiDispatcher.Post(() =>
            {
                if (!IsMounted || ct.IsCancellationRequested) return;
                _changes = changes;
                _changesLoaded = true;
                _changesLoading = false;
                _changesError = null;
                Invalidate();
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            MobileUiDispatcher.Post(() =>
            {
                if (!IsMounted || ct.IsCancellationRequested) return;
                _changesLoading = false;
                _changesError = ex.Message;
                Invalidate();
            });
        }
    }

    protected override Node Build()
    {
        var content = _activeTab switch
        {
            "files" => BuildFilesOverview(),
            "changes" => BuildChangesOverview(),
            "workspaces" => BuildWorkspacesOverview(),
            _ => BuildSessionsOverview(),
        };

        return new Page
        {
            Title = Project.Name,
            SafeAreaTop = SafeArea?.Top ?? 0,
            SafeAreaBottom = SafeArea?.Bottom ?? 0,
            Scrollable = true,
            Header = new Navbar
            {
                Title = Project.Name,
                Subtitle = Project.Path,
                ShowBackButton = true,
                BackLabel = MobileLangResources.Get(MobileLangResourceKind.Back),
                OnBack = () => Navigator?.Back(),
            },
            Children =
            [
                new Div
                {
                    Class = "mob-body",
                    Children =
                    [
                        new Segmented
                        {
                            Value = _activeTab,
                            ValueChanged = v =>
                            {
                                _activeTab = v;
                                if (_activeTab == "changes" && !_changesLoaded && !_changesLoading)
                                {
                                    _ = LoadChangesAsync();
                                }
                                if (IsMounted) Invalidate();
                            },
                            FullWidth = true,
                            Items =
                            [
                                new SegmentedItem("sessions", MobileLangResources.Get(MobileLangResourceKind.GlobalSearchSessionsHeader)),
                                new SegmentedItem("files", MobileLangResources.Get(MobileLangResourceKind.FilesBrowse)),
                                new SegmentedItem("changes", MobileLangResources.Get(MobileLangResourceKind.ChangesTitle)),
                                new SegmentedItem("workspaces", "Worktrees"),
                            ],
                        },
                        content,
                    ],
                },
            ],
        };
    }

    private Node BuildSessionsOverview()
    {
        var rows = new List<Node>();
        foreach (var session in Project.Sessions)
        {
            var captured = session;
            rows.Add(new ListItem
            {
                Title = captured.Title,
                Description = captured.Summary ?? captured.Subtitle,
                Leading = MobileAssets.BuildAgentBadge(captured.AgentId, captured.Title, Project.Color, 28),
                Trailing = ActivityTabView.BuildActivityPill(captured.Activity),
                ShowChevron = true,
                OnClick = _ => Navigator?.ShowSession(captured),
            });
        }
        return new ListGroup { Inset = true, Children = [.. rows] };
    }

    private Node BuildFilesOverview() =>
        new Div
        {
            Class = "mob-card",
            Children =
            [
                new Text(Project.Path) { Class = "mob-card-muted" },
                new MobileButton
                {
                    Label = MobileLangResources.Get(MobileLangResourceKind.FilesBrowse),
                    Icon = ArcIcons.FolderOpen,
                    Variant = MobileButtonVariant.Filled,
                    FullWidth = true,
                    Class = "mob-btn-stretch",
                    OnClick = _ => Navigator?.ShowFiles(Project),
                },
            ],
        };

    private Node BuildChangesOverview()
    {
        if (_changesLoading)
        {
            return new Div
            {
                Class = "mob-card",
                Children = [new Text(MobileLangResources.Get(MobileLangResourceKind.WorkspaceTaskLoading)) { Class = "mob-card-muted" }],
            };
        }

        if (_changesError is not null)
        {
            return new Div
            {
                Class = "mob-card",
                Children =
                [
                    new Text(_changesError) { Class = "mob-card-muted" },
                    new MobileButton
                    {
                        Label = MobileLangResources.Get(MobileLangResourceKind.SessionLoadingRetry),
                        Icon = ArcIcons.RefreshCw,
                        Variant = MobileButtonVariant.Tinted,
                        FullWidth = true,
                        Class = "mob-btn-stretch",
                        OnClick = ev => _ = LoadChangesAsync(),
                    },
                ],
            };
        }

        if (_changes.Count == 0)
        {
            return new Div
            {
                Class = "mob-card",
                Children = [new Text(MobileLangResources.Get(MobileLangResourceKind.ChangesEmpty)) { Class = "mob-card-muted" }],
            };
        }

        var rows = new List<Node>();
        foreach (var change in _changes)
        {
            var captured = change;
            rows.Add(new ListItem
            {
                Title = captured.Path,
                Description = $"{captured.Status} · +{captured.AddedLines} -{captured.RemovedLines}",
                Icon = ArcIcons.GitCompareArrows,
                ShowChevron = true,
                OnClick = _ => Navigator?.ShowDiff(Project, captured),
            });
        }
        return new ListGroup { Inset = true, Children = [.. rows] };
    }

    private Node BuildWorkspacesOverview()
    {
        if (Project.Workspaces.Count == 0)
        {
            return new Div
            {
                Class = "mob-card",
                Children = [new Text("main") { Class = "mob-card-title" }, new Text(Project.Path) { Class = "mob-card-muted" }],
            };
        }

        var rows = new List<Node>();
        foreach (var wt in Project.Workspaces)
        {
            rows.Add(new ListCell
            {
                Title = wt.Name,
                Subtitle = $"{wt.Branch} · {wt.Path}",
                Value = wt.IsDirty ? $"{wt.ChangedFiles} modified" : "clean",
                Icon = ArcIcons.GitBranch,
            });
        }
        return new ListGroup { Inset = true, Children = [.. rows] };
    }
}
