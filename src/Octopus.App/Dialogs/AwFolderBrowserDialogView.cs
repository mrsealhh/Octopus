using AwA.Arc;
using AwAUI.Svg;
using AwAUI.UI;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Platform;
using Octopus.FileSystem;
using ArcButton = AwA.Arc.Button;
using UiInput = AwAUI.UI.Input;

namespace Octopus.App.Dialogs;

/// <summary>
/// Built-in cross-platform folder browser modal dialog (1:1 counterpart of Avalonia <c>FolderBrowserView</c>).
/// Supports breadcrumbs, Up, Home, Refresh, direct path edit, inline New Folder creation, hidden-folder toggle,
/// local/remote directory listing callbacks, and folder selection.
/// </summary>
public sealed class AwFolderBrowserDialogView : Component
{
    private readonly List<AwFolderBrowserEntry> _visibleEntries = [];
    private AwFolderBrowserPage? _page;
    private IFolderBrowser? _fallbackBrowser;
    private CancellationTokenSource? _loadCts;
    private string? _selectedPath;
    private string _filterText = string.Empty;
    private bool _showHidden;
    private bool _isLoading;
    private bool _isEditingPath;
    private string _pathEditText = string.Empty;
    private bool _isCreatingFolder;
    private bool _isSubmittingFolder;
    private string _newFolderName = string.Empty;
    private string? _error;
    private string? _lastRequestedPath;
    private bool _lastListRoots;
    private bool _initialized;

    public AwFolderBrowserRequest? Request { get; set; }

    public Action<string>? OnSelect { get; set; }

    public Action? OnCancel { get; set; }

    public AwFolderBrowserPage? CurrentPage => _page;

    public string? SelectedPath =>
        _isLoading || !string.IsNullOrWhiteSpace(_error)
            ? null
            : (!string.IsNullOrWhiteSpace(_selectedPath)
                ? _selectedPath
                : (_page is { CurrentPath.Length: > 0 } p ? p.CurrentPath : null));

    public bool ShowHidden => _showHidden;

    public bool IsLoading => _isLoading;

    public string? ErrorMessage => _error;

    public IReadOnlyList<AwFolderBrowserEntry> VisibleEntries => _visibleEntries;

    protected override void OnMount()
    {
        AwDialogStyles.EnsureRegistered();
        EnsureInitialLoad();
    }

    protected override void OnUnmount()
    {
        CancelPendingLoad();
    }

    public void ToggleShowHidden()
    {
        _showHidden = !_showHidden;
        ApplyFilter();
        Invalidate();
    }

    public void SetFilter(string filter)
    {
        _filterText = filter ?? string.Empty;
        ApplyFilter();
        Invalidate();
    }

    public void SelectEntry(string? path)
    {
        _selectedPath = string.IsNullOrWhiteSpace(path) ? null : path;
        Invalidate();
    }

    public bool TryConfirmSelection()
    {
        var chosen = SelectedPath;
        if (string.IsNullOrWhiteSpace(chosen))
        {
            return false;
        }

        OnSelect?.Invoke(chosen);
        return true;
    }

    public Task NavigateUpAsync(CancellationToken ct = default)
    {
        if (_page?.ParentPath is null)
        {
            return Task.CompletedTask;
        }

        return _page.ParentPath.Length == 0
            ? NavigateAsync(null, listRoots: true, ct: ct)
            : NavigateAsync(_page.ParentPath, listRoots: false, ct: ct);
    }

    public Task NavigateHomeAsync(CancellationToken ct = default)
    {
        var home = _page is { HomePath.Length: > 0 } ? _page.HomePath : null;
        return NavigateAsync(home, listRoots: false, ct: ct);
    }

    public Task RefreshAsync(CancellationToken ct = default)
    {
        if (_page is null)
        {
            return NavigateAsync(_lastRequestedPath, _lastListRoots, ct: ct);
        }

        return _page.CurrentPath.Length == 0
            ? NavigateAsync(null, listRoots: true, ct: ct)
            : NavigateAsync(_page.CurrentPath, listRoots: false, ct: ct);
    }

    public async Task NavigateAsync(
        string? path,
        bool listRoots = false,
        string? selectAfterPath = null,
        CancellationToken ct = default)
    {
        CancelPendingLoad();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _loadCts = cts;
        _lastRequestedPath = path;
        _lastListRoots = listRoots;
        _isLoading = true;
        _error = null;
        _isEditingPath = false;
        _isCreatingFolder = false;
        InvalidateOnUiThread();

        try
        {
            var page = await LoadPageAsync(path, listRoots, cts.Token).ConfigureAwait(false);
            if (cts.IsCancellationRequested || !ReferenceEquals(_loadCts, cts))
            {
                return;
            }

            _page = page;
            _isLoading = false;
            _error = null;
            _filterText = string.Empty;
            _selectedPath = !string.IsNullOrWhiteSpace(selectAfterPath) ? selectAfterPath : null;
            ApplyFilter();
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(_loadCts, cts))
            {
                _isLoading = false;
            }

            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            if (cts.IsCancellationRequested || !ReferenceEquals(_loadCts, cts))
            {
                return;
            }

            _isLoading = false;
            _error = string.IsNullOrWhiteSpace(ex.Message) ? ex.GetType().Name : ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_loadCts, cts))
            {
                _loadCts = null;
                cts.Dispose();
            }

            InvalidateOnUiThread();
        }
    }

    public async Task<bool> CreateFolderAsync(string folderName, CancellationToken ct = default)
    {
        var currentPath = _page?.CurrentPath;
        if (string.IsNullOrWhiteSpace(currentPath) || _isSubmittingFolder)
        {
            return false;
        }

        string cleanName;
        try
        {
            cleanName = FolderBrowserPaths.ValidateFolderName(folderName);
        }
        catch (ArgumentException ex)
        {
            _error = ex.Message;
            InvalidateOnUiThread();
            return false;
        }

        _isSubmittingFolder = true;
        _error = null;
        InvalidateOnUiThread();

        try
        {
            string createdPath;
            if (Request?.CreateFolderAsync is { } customCreate)
            {
                createdPath = await customCreate(currentPath, cleanName, ct).ConfigureAwait(false);
            }
            else if (Request?.Browser is { CanCreateFolder: true } browser)
            {
                createdPath = await browser.CreateFolderAsync(currentPath, cleanName, ct).ConfigureAwait(false);
            }
            else
            {
                var fallback = GetOrCreateFallbackBrowser();
                createdPath = await fallback.CreateFolderAsync(currentPath, cleanName, ct).ConfigureAwait(false);
            }

            _isCreatingFolder = false;
            _newFolderName = string.Empty;
            _isSubmittingFolder = false;
            await NavigateAsync(currentPath, listRoots: false, selectAfterPath: createdPath, ct: ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            _isSubmittingFolder = false;
            InvalidateOnUiThread();
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            _error = ex.Message;
            _isSubmittingFolder = false;
            InvalidateOnUiThread();
            return false;
        }
    }

    public void HandleKeyDown(KeyEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (AwDialogKeyHelper.IsEscape(e))
        {
            e.PreventDefault();
            e.StopPropagation();
            if (_isCreatingFolder)
            {
                _isCreatingFolder = false;
                _newFolderName = string.Empty;
                _error = null;
                Invalidate();
            }
            else if (_isEditingPath)
            {
                _isEditingPath = false;
                Invalidate();
            }
            else
            {
                OnCancel?.Invoke();
            }
        }
        else if (AwDialogKeyHelper.IsEnter(e) && !_isEditingPath && !_isCreatingFolder)
        {
            e.PreventDefault();
            e.StopPropagation();
            TryConfirmSelection();
        }
    }

    protected override Node Build()
    {
        EnsureInitialLoad();

        var req = Request;
        var hostName = req?.HostDisplayName ?? req?.Browser?.HostDisplayName;
        var title = !string.IsNullOrWhiteSpace(req?.Title)
            ? req.Title
            : (!string.IsNullOrWhiteSpace(hostName)
                ? AppLangResources.Format(AppLangResourceKind.FolderBrowserHostTitle, hostName)
                : AppLangResources.Get(AppLangResourceKind.FolderBrowserTitle));

        var canCreate = (req?.CanCreateFolder ?? true)
            && (req?.CreateFolderAsync is not null || req?.Browser is null or { CanCreateFolder: true })
            && _page is { CurrentPath.Length: > 0 }
            && !_isLoading;

        var toolbar = BuildToolbar(canCreate);
        var pathBar = _isEditingPath ? BuildPathEditBar() : BuildBreadcrumbBar();

        var contentChildren = new NodeList
        {
            toolbar,
            pathBar,
        };

        if (_page?.Roots is { Count: > 0 } roots)
        {
            contentChildren.Add(BuildRootsStrip(roots));
        }

        if (_isCreatingFolder)
        {
            contentChildren.Add(BuildNewFolderBar());
        }

        if (!string.IsNullOrWhiteSpace(_error))
        {
            contentChildren.Add(BuildErrorRow(_error));
        }

        contentChildren.Add(BuildEntriesList());

        var selectedDisplay = SelectedPath is { Length: > 0 } chosen
            ? $"{AppLangResources.Get(AppLangResourceKind.FolderBrowserSelectedPrefix)} {chosen}"
            : AppLangResources.Get(AppLangResourceKind.FolderBrowserNoneSelected);

        var footer = new Div
        {
            Class = "octo-dialog-footer octo-fb-footer",
            Children =
            [
                new Text(selectedDisplay) { Class = "octo-fb-selected-preview" },
                new Div
                {
                    Class = "octo-fb-footer-actions",
                    Children =
                    [
                        new Div
                        {
                            Class = "octo-dialog-btn-cancel",
                            OnClick = _ => OnCancel?.Invoke(),
                            Attributes = { ["data-dialog-action"] = "cancel" },
                            Children = [new Text(AppLangResources.Get(AppLangResourceKind.Cancel))],
                        },
                        new Div
                        {
                            Class = SelectedPath is null ? "octo-dialog-btn-primary disabled" : "octo-dialog-btn-primary",
                            OnClick = _ => TryConfirmSelection(),
                            Attributes = { ["data-dialog-action"] = "confirm" },
                            Children = [new Text(AppLangResources.Get(AppLangResourceKind.FolderBrowserSelect))],
                        },
                    ],
                },
            ],
        };

        var root = new Div
        {
            Class = "octo-dialog-body",
            TabIndex = 0,
            OnKeyDown = HandleKeyDown,
            Children =
            [
                AwDialogUiHelper.BuildHeader(title, hostName, OnCancel),
                new Div
                {
                    Class = "octo-dialog-content octo-fb-content",
                    Children = contentChildren,
                },
                footer,
            ],
        };
        root.Attributes["data-slot"] = "folder-browser-dialog-body";
        return root;
    }

    private Div BuildToolbar(bool canCreate)
    {
        var canUp = !_isLoading && _page?.ParentPath is not null;

        var upBtn = BuildToolIconButton(
            "up",
            ArcIcons.ArrowUp,
            AppLangResources.Get(AppLangResourceKind.FolderBrowserUp),
            disabled: !canUp,
            active: false,
            () => _ = NavigateUpAsync());

        var homeBtn = BuildToolIconButton(
            "home",
            ArcIcons.Monitor,
            AppLangResources.Get(AppLangResourceKind.FolderBrowserHome),
            disabled: _isLoading,
            active: false,
            () => _ = NavigateHomeAsync());

        var refreshBtn = BuildToolIconButton(
            "refresh",
            ArcIcons.RefreshCw,
            AppLangResources.Get(AppLangResourceKind.FolderBrowserRefresh),
            disabled: _isLoading,
            active: false,
            () => _ = RefreshAsync());

        var newFolderBtn = BuildToolIconButton(
            "new-folder",
            ArcIcons.Plus,
            AppLangResources.Get(AppLangResourceKind.FolderBrowserNewFolder),
            disabled: !canCreate,
            active: _isCreatingFolder,
            () =>
            {
                _isCreatingFolder = !_isCreatingFolder;
                _newFolderName = string.Empty;
                _error = null;
                Invalidate();
            });

        var hiddenBtn = BuildToolIconButton(
            "toggle-hidden",
            _showHidden ? ArcIcons.Eye : ArcIcons.EyeOff,
            AppLangResources.Get(AppLangResourceKind.FolderBrowserShowHidden),
            disabled: false,
            active: _showHidden,
            ToggleShowHidden);

        var filterInput = new UiInput
        {
            Value = _filterText,
            Placeholder = AppLangResources.Get(AppLangResourceKind.FolderBrowserFilterPlaceholder),
            Class = "octo-dialog-input octo-fb-filter-input",
            OnInput = e => SetFilter(e.Value),
            OnKeyDown = HandleKeyDown,
        };
        filterInput.Attributes["data-dialog-input"] = "folder-filter";

        return new Div
        {
            Class = "octo-fb-toolbar",
            Children = [upBtn, homeBtn, refreshBtn, newFolderBtn, hiddenBtn, filterInput],
        };
    }

    private Div BuildBreadcrumbBar()
    {
        var crumbs = new NodeList();
        var currentPath = _page?.CurrentPath ?? string.Empty;
        var sep = _page?.Separator ?? "/";
        var segments = FolderBrowserPaths.SplitBreadcrumb(currentPath, sep);

        if (segments.Count == 0)
        {
            crumbs.Add(new Text(AppLangResources.Get(AppLangResourceKind.FolderBrowserDrives)) { Class = "octo-fb-crumb active" });
        }
        else
        {
            for (var i = 0; i < segments.Count; i++)
            {
                var seg = segments[i];
                var isLast = i == segments.Count - 1;
                if (i > 0)
                {
                    crumbs.Add(new Svg(ArcIcons.ChevronRight) { Style = "width:11px;height:11px;color:var(--arc-text-muted);flex-shrink:0;" });
                }

                var capturedPath = seg.FullPath;
                var crumbBtn = new Div
                {
                    Class = isLast ? "octo-fb-crumb active" : "octo-fb-crumb",
                    OnClick = ev => { _ = NavigateAsync(capturedPath); },
                    Children = [new Text(seg.Label)],
                };
                crumbBtn.Attributes["data-fb-crumb"] = capturedPath;
                crumbs.Add(crumbBtn);
            }
        }

        var editBtn = BuildToolIconButton(
            "edit-path",
            ArcIcons.Pencil,
            AppLangResources.Get(AppLangResourceKind.FolderBrowserEditPath),
            disabled: _isLoading,
            active: false,
            () =>
            {
                _pathEditText = _page?.CurrentPath ?? _lastRequestedPath ?? string.Empty;
                _isEditingPath = true;
                Invalidate();
            });

        return new Div
        {
            Class = "octo-fb-breadcrumb-bar",
            Children =
            [
                new Div { Class = "octo-fb-breadcrumbs", Children = crumbs },
                editBtn,
            ],
        };
    }

    private Div BuildPathEditBar()
    {
        var input = new UiInput
        {
            Value = _pathEditText,
            Placeholder = AppLangResources.Get(AppLangResourceKind.FolderBrowserPathPlaceholder),
            Class = "octo-dialog-input",
            Style = "flex:1;min-width:0;",
            OnInput = e =>
            {
                _pathEditText = e.Value;
                Invalidate();
            },
            OnSubmit = _ => CommitPathEdit(),
            OnKeyDown = e =>
            {
                if (AwDialogKeyHelper.IsEscape(e))
                {
                    e.PreventDefault();
                    e.StopPropagation();
                    _isEditingPath = false;
                    Invalidate();
                }
                else if (AwDialogKeyHelper.IsEnter(e))
                {
                    e.PreventDefault();
                    e.StopPropagation();
                    CommitPathEdit();
                }
            },
        };
        input.Attributes["data-dialog-input"] = "folder-path-edit";

        var goBtn = new ArcButton
        {
            Variant = ButtonVariant.Primary,
            Size = ControlSize.Small,
            OnClick = _ => CommitPathEdit(),
            Children = [new Text("Go")],
        };

        var cancelBtn = new ArcButton
        {
            Variant = ButtonVariant.Ghost,
            Size = ControlSize.Small,
            OnClick = _ =>
            {
                _isEditingPath = false;
                Invalidate();
            },
            Children = [new Text(AppLangResources.Get(AppLangResourceKind.Cancel))],
        };

        return new Div
        {
            Class = "octo-dialog-input-row",
            Children = [input, goBtn, cancelBtn],
        };
    }

    private Div BuildNewFolderBar()
    {
        var input = new UiInput
        {
            Value = _newFolderName,
            Placeholder = AppLangResources.Get(AppLangResourceKind.FolderBrowserNewFolderPlaceholder),
            Class = "octo-dialog-input",
            Style = "flex:1;min-width:0;",
            OnInput = e =>
            {
                _newFolderName = e.Value;
                _error = null;
                Invalidate();
            },
            OnSubmit = ev => { _ = CreateFolderAsync(_newFolderName); },
            OnKeyDown = e =>
            {
                if (AwDialogKeyHelper.IsEscape(e))
                {
                    e.PreventDefault();
                    e.StopPropagation();
                    _isCreatingFolder = false;
                    _newFolderName = string.Empty;
                    Invalidate();
                }
                else if (AwDialogKeyHelper.IsEnter(e))
                {
                    e.PreventDefault();
                    e.StopPropagation();
                    _ = CreateFolderAsync(_newFolderName);
                }
            },
        };
        input.Attributes["data-dialog-input"] = "new-folder-name";

        var createBtn = new ArcButton
        {
            Variant = ButtonVariant.Primary,
            Size = ControlSize.Small,
            IsLoading = _isSubmittingFolder,
            Disabled = _isSubmittingFolder || string.IsNullOrWhiteSpace(_newFolderName),
            OnClick = ev => { _ = CreateFolderAsync(_newFolderName); },
            Rest = new AttributeDictionary { ["data-dialog-action"] = "create-folder-confirm" },
            Children = [new Text(AppLangResources.Get(AppLangResourceKind.FolderBrowserCreate))],
        };

        var cancelBtn = new ArcButton
        {
            Variant = ButtonVariant.Ghost,
            Size = ControlSize.Small,
            OnClick = _ =>
            {
                _isCreatingFolder = false;
                _newFolderName = string.Empty;
                Invalidate();
            },
            Children = [new Text(AppLangResources.Get(AppLangResourceKind.Cancel))],
        };

        return new Div
        {
            Class = "octo-dialog-input-row octo-fb-new-folder-bar",
            Children = [input, createBtn, cancelBtn],
        };
    }

    private Div BuildRootsStrip(IReadOnlyList<AwFolderBrowserEntry> roots)
    {
        var chips = new NodeList();
        foreach (var rootEntry in roots)
        {
            var captured = rootEntry.Path;
            var active = string.Equals(_page?.CurrentPath, captured, StringComparison.OrdinalIgnoreCase);
            var chip = new Div
            {
                Class = active ? "octo-fb-root-chip active" : "octo-fb-root-chip",
                OnClick = ev => { _ = NavigateAsync(captured); },
                Children =
                [
                    new Svg(ArcIcons.Monitor) { Style = "width:11px;height:11px;flex-shrink:0;" },
                    new Text(rootEntry.Name),
                ],
            };
            chip.Attributes["data-fb-root"] = captured;
            chips.Add(chip);
        }

        return new Div
        {
            Class = "octo-fb-roots-strip",
            Children = chips,
        };
    }

    private Div BuildErrorRow(string message)
    {
        var retryBtn = new ArcButton
        {
            Variant = ButtonVariant.Secondary,
            Size = ControlSize.Small,
            OnClick = ev => { _ = RefreshAsync(); },
            Rest = new AttributeDictionary { ["data-dialog-action"] = "retry" },
            Children = [new Text(AppLangResources.Get(AppLangResourceKind.FolderBrowserRetry))],
        };

        return new Div
        {
            Class = "octo-dialog-error",
            Children =
            [
                new Svg(ArcIcons.CircleAlert) { Style = "width:14px;height:14px;flex-shrink:0;" },
                new Text(message) { Style = "flex:1;min-width:0;" },
                retryBtn,
            ],
        };
    }

    private Div BuildEntriesList()
    {
        var rows = new NodeList();
        if (_isLoading)
        {
            rows.Add(new Div
            {
                Class = "octo-fb-empty",
                Children = [new Text(AppLangResources.Get(AppLangResourceKind.FolderBrowserLoading))],
            });
        }
        else if (_visibleEntries.Count == 0)
        {
            var emptyText = !string.IsNullOrWhiteSpace(_filterText)
                ? AppLangResources.Get(AppLangResourceKind.FolderBrowserNoMatches)
                : AppLangResources.Get(AppLangResourceKind.FolderBrowserEmpty);
            rows.Add(new Div
            {
                Class = "octo-fb-empty",
                Children = [new Text(emptyText)],
            });
        }
        else
        {
            foreach (var entry in _visibleEntries)
            {
                var captured = entry;
                var isSelected = string.Equals(_selectedPath, captured.Path, StringComparison.Ordinal);
                var rowChildren = new NodeList
                {
                    new Svg(captured.IsDrive ? ArcIcons.Monitor : ArcIcons.Folder)
                    {
                        Style = isSelected
                            ? "width:14px;height:14px;color:var(--arc-accent-strong);flex-shrink:0;"
                            : "width:14px;height:14px;color:var(--arc-text-secondary);flex-shrink:0;",
                    },
                    new Text(captured.Name)
                    {
                        Class = captured.IsHidden ? "octo-fb-row-name hidden" : "octo-fb-row-name",
                    },
                };

                if (captured.IsExistingProject)
                {
                    rowChildren.Add(new Badge
                    {
                        Variant = BadgeVariant.Secondary,
                        Children = [new Text(AppLangResources.Get(AppLangResourceKind.FolderBrowserExistingProjectBadge))],
                    });
                }

                var openSubBtn = new Div
                {
                    Class = "octo-fb-open-sub-btn",
                    OnClick = e =>
                    {
                        e.StopPropagation();
                        _ = NavigateAsync(captured.Path);
                    },
                    Children = [new Svg(ArcIcons.ChevronRight) { Style = "width:13px;height:13px;" }],
                };
                openSubBtn.Attributes["data-fb-enter"] = captured.Path;
                rowChildren.Add(openSubBtn);

                var row = new Div
                {
                    Class = isSelected ? "octo-fb-row selected" : "octo-fb-row",
                    OnClick = ev =>
                    {
                        if (string.Equals(_selectedPath, captured.Path, StringComparison.Ordinal))
                        {
                            _ = NavigateAsync(captured.Path);
                        }
                        else
                        {
                            SelectEntry(captured.Path);
                        }
                    },
                    Children = rowChildren,
                };
                row.Attributes["data-fb-entry"] = captured.Path;
                row.Attributes["data-selected"] = isSelected ? "true" : "false";
                rows.Add(row);
            }
        }

        var list = new Div
        {
            Class = "octo-fb-list",
            Children = rows,
        };
        list.Attributes["data-slot"] = "folder-browser-list";
        return list;
    }

    private static Div BuildToolIconButton(
        string actionId,
        SvgDocument icon,
        string tooltip,
        bool disabled,
        bool active,
        Action onClick)
    {
        var cls = active
            ? "octo-fb-tool-btn active"
            : (disabled ? "octo-fb-tool-btn disabled" : "octo-fb-tool-btn");
        var btn = new Div
        {
            Class = cls,
            OnClick = _ =>
            {
                if (!disabled)
                {
                    onClick();
                }
            },
            Children = [new Svg(icon) { Style = "width:14px;height:14px;" }],
        };
        btn.Attributes["data-fb-action"] = actionId;
        btn.Attributes["title"] = tooltip;
        btn.Attributes["aria-label"] = tooltip;
        return btn;
    }

    private void CommitPathEdit()
    {
        var typed = _pathEditText.Trim();
        _isEditingPath = false;
        _ = NavigateAsync(typed.Length == 0 ? null : typed);
    }

    private void EnsureInitialLoad()
    {
        if (_initialized)
        {
            return;
        }

        _initialized = true;
        var initial = string.IsNullOrWhiteSpace(Request?.InitialPath) ? null : Request.InitialPath.Trim();
        _ = NavigateAsync(initial);
    }

    private async Task<AwFolderBrowserPage> LoadPageAsync(string? path, bool listRoots, CancellationToken ct)
    {
        if (Request?.ListDirectoryAsync is { } customList)
        {
            return await customList(path, listRoots, ct).ConfigureAwait(false);
        }

        var browser = Request?.Browser ?? GetOrCreateFallbackBrowser();
        var rawPage = await browser.BrowseAsync(path, listRoots, fallbackToParent: path is not null, cancellationToken: ct).ConfigureAwait(false);
        var entries = new List<AwFolderBrowserEntry>(rawPage.Entries.Count);
        foreach (var e in rawPage.Entries)
        {
            entries.Add(new AwFolderBrowserEntry(e.Name, e.Path, e.IsHidden, e.IsExistingProject, e.Kind == FolderEntryKind.Drive));
        }

        var roots = new List<AwFolderBrowserEntry>(rawPage.Roots.Count);
        foreach (var r in rawPage.Roots)
        {
            roots.Add(new AwFolderBrowserEntry(r.Name, r.Path, r.IsHidden, r.IsExistingProject, r.Kind == FolderEntryKind.Drive));
        }

        return new AwFolderBrowserPage(
            rawPage.CurrentPath,
            rawPage.ParentPath,
            rawPage.Separator,
            rawPage.HomePath,
            entries,
            roots);
    }

    private IFolderBrowser GetOrCreateFallbackBrowser() =>
        _fallbackBrowser ??= new LocalFolderBrowser(Request?.HostDisplayName ?? Environment.MachineName);

    private void ApplyFilter()
    {
        _visibleEntries.Clear();
        if (_page is null)
        {
            return;
        }

        var filter = _filterText.Trim();
        foreach (var entry in _page.Entries)
        {
            if (!_showHidden && entry.IsHidden)
            {
                continue;
            }

            if (filter.Length > 0 && !entry.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            _visibleEntries.Add(entry);
        }
    }

    private void CancelPendingLoad()
    {
        var previous = Interlocked.Exchange(ref _loadCts, null);
        if (previous is null)
        {
            return;
        }

        try
        {
            previous.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        previous.Dispose();
    }

    private void InvalidateOnUiThread()
    {
        if (AwAppHost.IsInitialized
            && AwAppHost.TryGetExisting<AwPlatformServices>() is { Dispatcher: { } dispatcher }
            && !dispatcher.CheckAccess())
        {
            dispatcher.Post(Invalidate);
            return;
        }

        Invalidate();
    }

    protected override bool PropsEqual(Component other) =>
        other is AwFolderBrowserDialogView o && Equals(o.Request, Request);

    protected override void AdoptProps(Component other)
    {
        var o = (AwFolderBrowserDialogView)other;
        if (!Equals(Request, o.Request))
        {
            _initialized = false;
            _page = null;
            _selectedPath = null;
            _error = null;
            _fallbackBrowser = null;
        }

        Request = o.Request;
        OnSelect = o.OnSelect;
        OnCancel = o.OnCancel;
    }
}
