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

/// <summary>Remote project file browser supporting async directory traversal, search filtering, and multi-format preview.</summary>
public sealed class FilesPage : Component
{
    private string _query = string.Empty;
    private IReadOnlyList<RemoteFileEntry> _entries = [];
    private bool _loading = true;
    private string? _error;
    private CancellationTokenSource? _loadCts;

    public required RemoteProject Project { get; set; }
    public string? Folder { get; set; }
    public IRemoteWorkspace? Workspace { get; set; }
    public INavigator? Navigator { get; set; }
    public MobileSafeAreaState? SafeArea { get; set; }

    protected override void OnMount()
    {
        SafeArea?.SafeAreaChanged += OnSafeAreaChanged;
        _ = LoadEntriesAsync();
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

    private async Task LoadEntriesAsync()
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
            var entries = await workspace.ListFilesAsync(Project, Folder, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return;

            MobileUiDispatcher.Post(() =>
            {
                if (!IsMounted || ct.IsCancellationRequested) return;
                _entries = entries;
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
        var entries = _entries
            .Where(e => string.IsNullOrWhiteSpace(_query) || e.Name.Contains(_query, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(static e => e.IsDirectory)
            .ThenBy(static e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var children = new List<Node>
        {
            new Searchbar
            {
                Value = _query,
                ValueChanged = v =>
                {
                    _query = v;
                    if (IsMounted) Invalidate();
                },
                Placeholder = MobileLangResources.Get(MobileLangResourceKind.GlobalSearchPlaceholder),
                Clearable = true,
            },
        };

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
                        OnClick = ev => _ = LoadEntriesAsync(),
                    },
                ],
            });
        }
        else if (entries.Count == 0)
        {
            children.Add(new Div
            {
                Class = "mob-card",
                Children = [new Text(MobileLangResources.Get(MobileLangResourceKind.FilesEmpty)) { Class = "mob-card-muted" }],
            });
        }
        else
        {
            var rows = new List<Node>();
            foreach (var entry in entries)
            {
                var captured = entry;
                var icon = captured.IsDirectory
                    ? ArcIcons.Folder
                    : captured.Kind switch
                    {
                        RemoteFileKind.Markdown => ArcIcons.BookOpen,
                        RemoteFileKind.Image => ArcIcons.FileImage,
                        RemoteFileKind.Video => ArcIcons.FilePlay,
                        _ => ArcIcons.FileCode,
                    };
                rows.Add(new ListItem
                {
                    Title = captured.Name,
                    Description = captured.IsDirectory ? captured.Path : $"{captured.Kind} · {captured.SizeBytes} B",
                    Icon = icon,
                    ShowChevron = true,
                    OnClick = ev =>
                    {
                        if (captured.IsDirectory)
                        {
                            Navigator?.ShowFiles(Project, captured.Path);
                        }
                        else
                        {
                            Navigator?.ShowFile(Project, captured.Path);
                        }
                    },
                });
            }
            children.Add(new ListGroup { Inset = true, Children = [.. rows] });
        }

        return new Page
        {
            Title = Folder ?? Project.Name,
            SafeAreaTop = SafeArea?.Top ?? 0,
            SafeAreaBottom = SafeArea?.Bottom ?? 0,
            Scrollable = true,
            Header = new Navbar
            {
                Title = Folder ?? MobileLangResources.Get(MobileLangResourceKind.FilesBrowse),
                Subtitle = Project.Name,
                ShowBackButton = true,
                BackLabel = MobileLangResources.Get(MobileLangResourceKind.Back),
                OnBack = () => Navigator?.Back(),
            },
            Children = [new Div { Class = "mob-body", Children = [.. children] }],
        };
    }
}
