using AwA.Arc;
using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using MobileButton = AwA.Arc.Mobile.Button;
using MobileButtonVariant = AwA.Arc.Mobile.ButtonVariant;

namespace Octopus.Mobile.Files;

/// <summary>Git working-tree changes list navigating into the colored <see cref="DiffPage"/>.</summary>
public sealed class ChangesPage : Component
{
    private IReadOnlyList<RemoteChange> _changes = [];
    private bool _loading = true;
    private string? _error;
    private CancellationTokenSource? _loadCts;

    public required RemoteProject Project { get; set; }
    public IRemoteWorkspace? Workspace { get; set; }
    public INavigator? Navigator { get; set; }
    public MobileSafeAreaState? SafeArea { get; set; }

    protected override void OnMount()
    {
        SafeArea?.SafeAreaChanged += OnSafeAreaChanged;
        _ = LoadChangesAsync();
    }

    protected override void OnUnmount()
    {
        SafeArea?.SafeAreaChanged -= OnSafeAreaChanged;
        CancelLoad();
    }

    private void OnSafeAreaChanged(AwAUI.Platform.Thickness _) { if (IsMounted) Invalidate(); }

    private void CancelLoad()
    {
        var cts = Interlocked.Exchange(ref _loadCts, null);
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
        CancelLoad();
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        var ct = cts.Token;

        _loading = true;
        _error = null;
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
                _loading = false;
                _error = null;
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
                _loading = false;
                _error = ex.Message;
                Invalidate();
            });
        }
    }

    protected override Node Build()
    {
        var children = new List<Node>();
        if (_loading)
        {
            children.Add(new Div
            {
                Class = "mob-card",
                Children = [new Text(MobileLangResources.Get(MobileLangResourceKind.WorkspaceTaskLoading)) { Class = "mob-card-muted" }],
            });
        }
        else if (_error is not null)
        {
            children.Add(new Div
            {
                Class = "mob-card",
                Children =
                [
                    new Text(_error) { Class = "mob-card-muted" },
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
            });
        }
        else if (_changes.Count == 0)
        {
            children.Add(new Div
            {
                Class = "mob-card",
                Children = [new Text(MobileLangResources.Get(MobileLangResourceKind.ChangesEmpty)) { Class = "mob-card-muted" }],
            });
        }
        else
        {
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
            children.Add(new ListGroup { Inset = true, Children = [.. rows] });
        }

        return new Page
        {
            Title = MobileLangResources.Get(MobileLangResourceKind.ChangesTitle),
            SafeAreaTop = SafeArea?.Top ?? 0,
            SafeAreaBottom = SafeArea?.Bottom ?? 0,
            Scrollable = true,
            Header = new Navbar
            {
                Title = MobileLangResources.Get(MobileLangResourceKind.ChangesTitle),
                Subtitle = Project.Name,
                ShowBackButton = true,
                BackLabel = MobileLangResources.Get(MobileLangResourceKind.Back),
                OnBack = () => Navigator?.Back(),
            },
            Children = [new Div { Class = "mob-body", Children = [.. children] }],
        };
    }
}
