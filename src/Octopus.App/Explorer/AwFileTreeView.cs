using AwA.Arc;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.App.Common.Icons;
using Octopus.App.Files;
using Octopus.App.Localization;
using ArcButton = AwA.Arc.Button;
using ArcInput = AwA.Arc.Input;
using Component = AwAUI.UI.Component;

namespace Octopus.App.Explorer;

/// <summary>
/// 1:1 Avalonia <c>FilesTabView</c> + <c>SearchControlsView</c> + <c>FileTreeView</c>:
/// project title row with 6 compact 24x24 action icons, Name/Content segmented control with inline search &amp;
/// content options, and crisp 23px tree rows with 150ms chevron rotation, colorful <see cref="FileIconView"/>,
/// Git status dots/letters, context menu actions, and drag-file-to-session support (#407).
/// </summary>
public sealed class AwFileTreeView : Component
{
    private const string RootDropKey = "__root__";

    private string? _activeDropTargetKey;

    public IReadOnlyList<AwFileTreeNode> RootNodes { get; set; } = [];

    public IReadOnlyList<AwFileTreeNode>? NameSearchResults { get; set; }

    public string ProjectName { get; set; } = string.Empty;

    public string ProjectPath { get; set; } = string.Empty;

    public bool IsGitRepository { get; set; }

    public bool IsLoading { get; set; }

    public bool IsSearching { get; set; }

    public bool ShowGitStatus { get; set; } = true;

    public bool ShowHiddenFiles { get; set; } = true;

    public bool CanLocateActiveFile { get; set; }

    public AwExplorerSearchMode SearchMode { get; set; } = AwExplorerSearchMode.Name;

    public string FilterText { get; set; } = string.Empty;

    public string ContentQuery { get; set; } = string.Empty;

    public string ContentIncludeGlob { get; set; } = string.Empty;

    public string ContentExcludeGlob { get; set; } = string.Empty;

    public string ContentReplaceText { get; set; } = string.Empty;

    public bool ContentCaseSensitive { get; set; }

    public bool ContentWholeWord { get; set; }

    public bool ContentUseRegex { get; set; }

    public bool ShowContentFilters { get; set; }

    public bool ShowContentReplace { get; set; }

    public IReadOnlyList<AwSearchResultGroup> ContentResults { get; set; } = [];

    public string? ContentSearchError { get; set; }

    public bool IsContentSearchTruncated { get; set; }

    public bool CanUndoLastReplace { get; set; }

    public string? LastReplaceSummary { get; set; }

    public string? SelectedPath { get; set; }

    public Action<AwExplorerSearchMode>? OnSearchModeChanged { get; set; }

    public Action<bool>? OnToggleGitStatus { get; set; }

    public Action<bool>? OnToggleHiddenFiles { get; set; }

    public Action? OnUploadFiles { get; set; }

    public Action? OnLocateActiveFile { get; set; }

    public Action? OnRevealProject { get; set; }

    public Action<string>? OnFilterChanged { get; set; }

    public Action<string>? OnContentQueryChanged { get; set; }

    public Action<string>? OnContentIncludeGlobChanged { get; set; }

    public Action<string>? OnContentExcludeGlobChanged { get; set; }

    public Action<string>? OnContentReplaceTextChanged { get; set; }

    public Action<bool>? OnContentShowFiltersChanged { get; set; }

    public Action<bool>? OnContentShowReplaceChanged { get; set; }

    public Action<bool>? OnContentCaseSensitiveChanged { get; set; }

    public Action<bool>? OnContentWholeWordChanged { get; set; }

    public Action<bool>? OnContentUseRegexChanged { get; set; }

    public Action<string>? OnContentSearchSubmitted { get; set; }

    public Action<string>? OnContentReplaceAllRequested { get; set; }

    public Action<string>? OnContentReplaceInFileRequested { get; set; }

    public Action? OnContentUndoReplaceRequested { get; set; }

    public Action<AwSearchResultMatch>? OnContentMatchClicked { get; set; }

    public Func<AwFileTreeNode, Task>? OnExpandDirectory { get; set; }

    public Action<string>? OnCreateFileRequested { get; set; }

    public Action<string>? OnCreateFolderRequested { get; set; }

    public Action<AwFileTreeNode>? OnRenameNodeRequested { get; set; }

    public Action<AwFileTreeNode>? OnDeleteNodeRequested { get; set; }

    public Action<AwFileTreeNode>? OnOpenExternalRequested { get; set; }

    public Action<AwFileTreeNode>? OnShowGitDiffRequested { get; set; }

    public Action<AwFileTreeNode>? OnNodeSelected { get; set; }

    public Action<AwFileTreeNode>? OnOpenFile { get; set; }

    public Action<AwFileTreeNode>? OnPreviewHtml { get; set; }

    public Action<AwFileTreeNode>? OnCopyPath { get; set; }

    public Action<AwFileTreeNode>? OnCopyRelativePath { get; set; }

    public Action<AwFileTreeNode>? OnRevealInFileManager { get; set; }

    /// <summary>Invoked when a file row initiates drag-to-session (#407).</summary>
    public Action<AwFileDragPayload>? OnDragToSession { get; set; }

    /// <summary>Optional plugin file decoration resolver returning badge, color, and tooltip for a node path.</summary>
    public Func<string, AwExplorerFileDecoration?>? ResolveFileDecoration { get; set; }

    /// <summary>Optional async handler invoked when OS files are dropped onto the tree root or a directory row.</summary>
    public Func<IReadOnlyList<string>, string, Task>? OnUploadDroppedFiles { get; set; }

    public Action? OnRefresh { get; set; }

    public Action? OnCollapseAll { get; set; }

    protected override void OnMount()
    {
        AwExplorerStyles.EnsureRegistered();
    }

    protected override void OnUnmount()
    {
        _activeDropTargetKey = null;
    }

    protected override Node Build()
    {
        AwExplorerStyles.EnsureRegistered();
        var isContentMode = SearchMode == AwExplorerSearchMode.Content;
        var isContentResultsActive = isContentMode && !string.IsNullOrWhiteSpace(ContentQuery);
        var isNameResultsActive = !isContentMode && !string.IsNullOrWhiteSpace(FilterText);

        var bodyNode = isContentResultsActive
            ? BuildInlineContentResults()
            : BuildTreeOrNameSearchResults(isNameResultsActive);

        return new Div
        {
            Attributes =
            {
                ["data-slot"] = "file-tree-view",
                ["data-search-mode"] = isContentMode ? "content" : "name",
                ["data-loading"] = IsLoading ? "true" : "false",
            },
            Style = "display: flex; flex-direction: column; width: 100%; height: 100%; min-height: 0;",
            Children =
            {
                BuildHeaderRow(),
                BuildSearchControls(isContentMode),
                bodyNode,
            },
        };
    }

    protected override bool PropsEqual(Component other) => false;

    protected override void AdoptProps(Component other)
    {
        var o = (AwFileTreeView)other;
        RootNodes = o.RootNodes;
        NameSearchResults = o.NameSearchResults;
        ProjectName = o.ProjectName;
        ProjectPath = o.ProjectPath;
        IsGitRepository = o.IsGitRepository;
        IsLoading = o.IsLoading;
        IsSearching = o.IsSearching;
        ShowGitStatus = o.ShowGitStatus;
        ShowHiddenFiles = o.ShowHiddenFiles;
        CanLocateActiveFile = o.CanLocateActiveFile;
        SearchMode = o.SearchMode;
        FilterText = o.FilterText;
        ContentQuery = o.ContentQuery;
        ContentIncludeGlob = o.ContentIncludeGlob;
        ContentExcludeGlob = o.ContentExcludeGlob;
        ContentReplaceText = o.ContentReplaceText;
        ContentCaseSensitive = o.ContentCaseSensitive;
        ContentWholeWord = o.ContentWholeWord;
        ContentUseRegex = o.ContentUseRegex;
        ShowContentFilters = o.ShowContentFilters;
        ShowContentReplace = o.ShowContentReplace;
        ContentResults = o.ContentResults;
        ContentSearchError = o.ContentSearchError;
        IsContentSearchTruncated = o.IsContentSearchTruncated;
        CanUndoLastReplace = o.CanUndoLastReplace;
        LastReplaceSummary = o.LastReplaceSummary;
        SelectedPath = o.SelectedPath;
        OnSearchModeChanged = o.OnSearchModeChanged;
        OnToggleGitStatus = o.OnToggleGitStatus;
        OnToggleHiddenFiles = o.OnToggleHiddenFiles;
        OnUploadFiles = o.OnUploadFiles;
        OnLocateActiveFile = o.OnLocateActiveFile;
        OnRevealProject = o.OnRevealProject;
        OnFilterChanged = o.OnFilterChanged;
        OnContentQueryChanged = o.OnContentQueryChanged;
        OnContentIncludeGlobChanged = o.OnContentIncludeGlobChanged;
        OnContentExcludeGlobChanged = o.OnContentExcludeGlobChanged;
        OnContentReplaceTextChanged = o.OnContentReplaceTextChanged;
        OnContentShowFiltersChanged = o.OnContentShowFiltersChanged;
        OnContentShowReplaceChanged = o.OnContentShowReplaceChanged;
        OnContentCaseSensitiveChanged = o.OnContentCaseSensitiveChanged;
        OnContentWholeWordChanged = o.OnContentWholeWordChanged;
        OnContentUseRegexChanged = o.OnContentUseRegexChanged;
        OnContentSearchSubmitted = o.OnContentSearchSubmitted;
        OnContentReplaceAllRequested = o.OnContentReplaceAllRequested;
        OnContentReplaceInFileRequested = o.OnContentReplaceInFileRequested;
        OnContentUndoReplaceRequested = o.OnContentUndoReplaceRequested;
        OnContentMatchClicked = o.OnContentMatchClicked;
        OnExpandDirectory = o.OnExpandDirectory;
        OnCreateFileRequested = o.OnCreateFileRequested;
        OnCreateFolderRequested = o.OnCreateFolderRequested;
        OnRenameNodeRequested = o.OnRenameNodeRequested;
        OnDeleteNodeRequested = o.OnDeleteNodeRequested;
        OnOpenExternalRequested = o.OnOpenExternalRequested;
        OnShowGitDiffRequested = o.OnShowGitDiffRequested;
        OnNodeSelected = o.OnNodeSelected;
        OnOpenFile = o.OnOpenFile;
        OnPreviewHtml = o.OnPreviewHtml;
        OnCopyPath = o.OnCopyPath;
        OnCopyRelativePath = o.OnCopyRelativePath;
        OnRevealInFileManager = o.OnRevealInFileManager;
        OnDragToSession = o.OnDragToSession;
        ResolveFileDecoration = o.ResolveFileDecoration;
        OnUploadDroppedFiles = o.OnUploadDroppedFiles;
        OnRefresh = o.OnRefresh;
        OnCollapseAll = o.OnCollapseAll;
    }

    private Node BuildHeaderRow()
    {
        var title = !string.IsNullOrWhiteSpace(ProjectName)
            ? ProjectName
            : ResolveTitleFromPath(ProjectPath);

        var gitStatusTip = AppLangResources.Get(AppLangResourceKind.ExplorerShowGitStatus);
        var uploadTip = AppLangResources.Get(AppLangResourceKind.ExplorerUploadFilesMenu);
        var locateTip = AppLangResources.Get(AppLangResourceKind.ExplorerLocateActiveFile);
        var collapseTip = AppLangResources.Get(AppLangResourceKind.ExplorerCollapseAll);
        var refreshTip = AppLangResources.Get(AppLangResourceKind.ExplorerRefresh);
        var moreTip = AppLangResources.Get(AppLangResourceKind.ExplorerMore);

        var actions = new NodeList();

        if (IsGitRepository)
        {
            actions.Add(new Div
            {
                Class = ShowGitStatus ? "octopus-explorer-icon-btn active" : "octopus-explorer-icon-btn",
                OnClick = _ =>
                {
                    if (OnToggleGitStatus is not null)
                    {
                        OnToggleGitStatus(!ShowGitStatus);
                    }
                    else
                    {
                        ShowGitStatus = !ShowGitStatus;
                        Invalidate();
                    }
                },
                Attributes =
                {
                    ["data-slot"] = "file-tree-git-status-toggle",
                    ["title"] = gitStatusTip,
                    ["aria-label"] = gitStatusTip,
                },
                Children = [new Icon { Document = ArcIcons.GitBranch, Size = "14px" }],
            });
        }

        actions.Add(new Div
        {
            Class = "octopus-explorer-icon-btn",
            OnClick = _ => OnUploadFiles?.Invoke(),
            Attributes =
            {
                ["data-slot"] = "file-tree-upload",
                ["title"] = uploadTip,
                ["aria-label"] = uploadTip,
            },
            Children = [new Icon { Document = ArcIcons.Upload, Size = "14px" }],
        });

        actions.Add(new Div
        {
            Class = CanLocateActiveFile ? "octopus-explorer-icon-btn" : "octopus-explorer-icon-btn disabled",
            OnClick = _ =>
            {
                if (CanLocateActiveFile)
                {
                    OnLocateActiveFile?.Invoke();
                }
            },
            Attributes =
            {
                ["data-slot"] = "file-tree-locate",
                ["title"] = locateTip,
                ["aria-label"] = locateTip,
            },
            Children = [new Icon { Document = AwExplorerIcons.LocateFixed, Size = "14px" }],
        });

        actions.Add(new Div
        {
            Class = "octopus-explorer-icon-btn",
            OnClick = _ => HandleCollapseAll(),
            Attributes =
            {
                ["data-slot"] = "file-tree-collapse-all",
                ["title"] = collapseTip,
                ["aria-label"] = collapseTip,
            },
            Children = [new Icon { Document = AwExplorerIcons.ListCollapse, Size = "14px" }],
        });

        var isRefreshingTree = IsLoading && RootNodes.Count > 0;
        actions.Add(new Div
        {
            Class = isRefreshingTree ? "octopus-explorer-icon-btn busy" : "octopus-explorer-icon-btn",
            OnClick = _ =>
            {
                if (!IsLoading)
                {
                    OnRefresh?.Invoke();
                }
            },
            Attributes =
            {
                ["data-slot"] = "file-tree-refresh",
                ["data-loading"] = isRefreshingTree ? "true" : "false",
                ["title"] = refreshTip,
                ["aria-label"] = refreshTip,
            },
            Children = isRefreshingTree
                ? [new ProgressRing { Indeterminate = true, Size = 12f }]
                : [new Icon { Document = ArcIcons.RefreshCw, Size = "14px" }],
        });

        var moreItems = new List<ArcMenuItem>();
        if (!string.IsNullOrWhiteSpace(ProjectPath))
        {
            var rootPath = ProjectPath;
            moreItems.Add(new ArcMenuItem(
                Id: "new-file-root",
                Label: AppLangResources.Get(AppLangResourceKind.ExplorerNewFileMenu),
                Icon: ArcIcons.FileText,
                OnClick: () => OnCreateFileRequested?.Invoke(rootPath)));
            moreItems.Add(new ArcMenuItem(
                Id: "new-folder-root",
                Label: AppLangResources.Get(AppLangResourceKind.ExplorerNewFolderMenu),
                Icon: ArcIcons.Folder,
                OnClick: () => OnCreateFolderRequested?.Invoke(rootPath)));
            moreItems.Add(ArcMenuItem.Separator("more-sep-create"));
        }

        moreItems.Add(new ArcMenuItem(
            Id: "toggle-hidden",
            Label: AppLangResources.Get(AppLangResourceKind.ExplorerShowHidden),
            Icon: ShowHiddenFiles ? ArcIcons.Eye : ArcIcons.EyeOff,
            OnClick: () =>
            {
                if (OnToggleHiddenFiles is not null)
                {
                    OnToggleHiddenFiles(!ShowHiddenFiles);
                }
                else
                {
                    ShowHiddenFiles = !ShowHiddenFiles;
                    Invalidate();
                }
            }));
        moreItems.Add(new ArcMenuItem(
            Id: "collapse-all",
            Label: collapseTip,
            Icon: AwExplorerIcons.ListCollapse,
            OnClick: HandleCollapseAll));
        moreItems.Add(new ArcMenuItem(
            Id: "reveal-project",
            Label: AppLangResources.Get(AppLangResourceKind.ExplorerRevealProject),
            Icon: ArcIcons.FolderOpen,
            OnClick: () => OnRevealProject?.Invoke()));

        actions.Add(new DropdownMenu
        {
            Trigger = new Div
            {
                Class = "octopus-explorer-icon-btn",
                Attributes =
                {
                    ["data-slot"] = "file-tree-more",
                    ["title"] = moreTip,
                    ["aria-label"] = moreTip,
                },
                Children = [new Icon { Document = ArcIcons.Ellipsis, Size = "14px" }],
            },
            Items = moreItems,
        });

        return new Div
        {
            Class = "octopus-explorer-header",
            Attributes = { ["data-slot"] = "file-tree-header" },
            Children =
            {
                new Span
                {
                    Class = "octopus-explorer-project-title",
                    Attributes = { ["title"] = string.IsNullOrWhiteSpace(ProjectPath) ? title : ProjectPath },
                    Children = { new Text(title) },
                },
                new Div
                {
                    Style = "display: flex; flex-direction: row; align-items: center; gap: 0; flex-shrink: 0;",
                    Children = actions,
                },
            },
        };
    }

    private Node BuildSearchControls(bool isContentMode)
    {
        var isZh = AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        var nameLabel = AppLangResources.Get(AppLangResourceKind.ExplorerSearchByName);
        var contentLabel = AppLangResources.Get(AppLangResourceKind.ExplorerSearchByContent);

        var segmented = new Div
        {
            Class = "octopus-explorer-segmented",
            Attributes = { ["data-slot"] = "explorer-search-mode" },
            Children =
            {
                new Div
                {
                    Class = !isContentMode ? "octopus-explorer-segmented-item active" : "octopus-explorer-segmented-item",
                    Attributes = { ["data-slot"] = "explorer-search-mode-name" },
                    OnClick = _ => SwitchSearchMode(AwExplorerSearchMode.Name),
                    Children = { new Text(nameLabel) },
                },
                new Div
                {
                    Class = isContentMode ? "octopus-explorer-segmented-item active" : "octopus-explorer-segmented-item",
                    Attributes = { ["data-slot"] = "explorer-search-mode-content" },
                    OnClick = _ => SwitchSearchMode(AwExplorerSearchMode.Content),
                    Children = { new Text(contentLabel) },
                },
            },
        };

        var searchField = new SearchField
        {
            Size = ControlSize.Small,
            Value = isContentMode ? ContentQuery : FilterText,
            Placeholder = AppLangResources.Get(isContentMode
                ? AppLangResourceKind.ExplorerSearchContentPlaceholder
                : AppLangResourceKind.ExplorerSearchNamePlaceholder),
            ValueChanged = v =>
            {
                if (isContentMode)
                {
                    ContentQuery = v;
                    OnContentQueryChanged?.Invoke(v);
                    OnContentSearchSubmitted?.Invoke(v);
                }
                else
                {
                    FilterText = v;
                    OnFilterChanged?.Invoke(v);
                }

                Invalidate();
            },
            OnSubmit = v =>
            {
                if (isContentMode)
                {
                    OnContentSearchSubmitted?.Invoke(v);
                }
            },
            Rest = new AttributeDictionary { ["data-slot"] = isContentMode ? "search-query-input" : "file-tree-filter" },
        };

        var stackChildren = new NodeList { segmented, searchField };

        if (isContentMode)
        {
            stackChildren.Add(BuildContentOptionsRow(isZh));

            if (ShowContentFilters)
            {
                stackChildren.Add(new Div
                {
                    Style = "display: flex; flex-direction: column; gap: 4px;",
                    Children =
                    {
                        new ArcInput
                        {
                            Size = ControlSize.Small,
                            Value = ContentIncludeGlob,
                            Placeholder = isZh ? "包含文件 (如 *.cs)" : "Files to include (e.g. *.cs)",
                            ValueChanged = v =>
                            {
                                ContentIncludeGlob = v;
                                OnContentIncludeGlobChanged?.Invoke(v);
                            },
                        },
                        new ArcInput
                        {
                            Size = ControlSize.Small,
                            Value = ContentExcludeGlob,
                            Placeholder = isZh ? "排除文件 (如 bin/**)" : "Files to exclude (e.g. bin/**)",
                            ValueChanged = v =>
                            {
                                ContentExcludeGlob = v;
                                OnContentExcludeGlobChanged?.Invoke(v);
                            },
                        },
                    },
                });
            }

            if (ShowContentReplace)
            {
                stackChildren.Add(new Div
                {
                    Style = "display: flex; flex-direction: row; align-items: center; gap: 4px;",
                    Children =
                    {
                        new ArcInput
                        {
                            Size = ControlSize.Small,
                            Value = ContentReplaceText,
                            Placeholder = isZh ? "替换为…" : "Replace with…",
                            ValueChanged = v =>
                            {
                                ContentReplaceText = v;
                                OnContentReplaceTextChanged?.Invoke(v);
                            },
                            Class = "flex-1",
                        },
                        new ArcButton
                        {
                            Variant = ButtonVariant.Primary,
                            Size = ControlSize.Small,
                            Disabled = string.IsNullOrWhiteSpace(ContentQuery) || ContentResults.Count == 0,
                            OnClick = _ => OnContentReplaceAllRequested?.Invoke(ContentReplaceText),
                            Children = new NodeList { new Text(isZh ? "全部替换" : "Replace all") },
                        },
                    },
                });
            }
        }

        return new Div
        {
            Class = "octopus-explorer-search-stack",
            Children = stackChildren,
        };
    }

    private Node BuildContentOptionsRow(bool isZh)
    {
        return new Div
        {
            Class = "octopus-search-options-row",
            Attributes = { ["data-slot"] = "file-tree-content-options" },
            Children =
            {
                new Div
                {
                    Style = "display: flex; flex-direction: row; align-items: center; gap: 2px;",
                    Children =
                    {
                        new Div
                        {
                            Class = ContentCaseSensitive ? "octopus-search-toggle active" : "octopus-search-toggle",
                            Attributes =
                            {
                                ["data-slot"] = "search-case-toggle",
                                ["title"] = isZh ? "区分大小写" : "Match Case",
                            },
                            OnClick = _ =>
                            {
                                var next = !ContentCaseSensitive;
                                ContentCaseSensitive = next;
                                OnContentCaseSensitiveChanged?.Invoke(next);
                                Invalidate();
                            },
                            Children = [new Text("Aa")],
                        },
                        new Div
                        {
                            Class = ContentWholeWord ? "octopus-search-toggle active" : "octopus-search-toggle",
                            Attributes =
                            {
                                ["data-slot"] = "search-word-toggle",
                                ["title"] = isZh ? "全词匹配" : "Match Whole Word",
                            },
                            OnClick = _ =>
                            {
                                var next = !ContentWholeWord;
                                ContentWholeWord = next;
                                OnContentWholeWordChanged?.Invoke(next);
                                Invalidate();
                            },
                            Children =
                            [
                                new Span
                                {
                                    Style = "text-decoration: underline;",
                                    Children = { new Text("ab") },
                                },
                            ],
                        },
                        new Div
                        {
                            Class = ContentUseRegex ? "octopus-search-toggle active" : "octopus-search-toggle",
                            Attributes =
                            {
                                ["data-slot"] = "search-regex-toggle",
                                ["title"] = isZh ? "使用正则表达式" : "Use Regular Expression",
                            },
                            OnClick = _ =>
                            {
                                var next = !ContentUseRegex;
                                ContentUseRegex = next;
                                OnContentUseRegexChanged?.Invoke(next);
                                Invalidate();
                            },
                            Children = [new Text(".*")],
                        },
                    },
                },
                new Div
                {
                    Style = "display: flex; flex-direction: row; align-items: center; gap: 2px;",
                    Children =
                    {
                        new Div
                        {
                            Class = ShowContentFilters ? "octopus-explorer-icon-btn active" : "octopus-explorer-icon-btn",
                            Attributes =
                            {
                                ["data-slot"] = "search-filters-toggle",
                                ["title"] = isZh ? "文件筛选" : "Filter files",
                            },
                            OnClick = _ =>
                            {
                                var next = !ShowContentFilters;
                                ShowContentFilters = next;
                                OnContentShowFiltersChanged?.Invoke(next);
                                Invalidate();
                            },
                            Children = [new Icon { Document = ArcIcons.Filter, Size = "13px" }],
                        },
                        new Div
                        {
                            Class = ShowContentReplace ? "octopus-explorer-icon-btn active" : "octopus-explorer-icon-btn",
                            Attributes =
                            {
                                ["data-slot"] = "search-replace-toggle",
                                ["title"] = isZh ? "跨文件替换" : "Toggle replace",
                            },
                            OnClick = _ =>
                            {
                                var next = !ShowContentReplace;
                                ShowContentReplace = next;
                                OnContentShowReplaceChanged?.Invoke(next);
                                Invalidate();
                            },
                            Children = [new Icon { Document = ArcIcons.ReplaceAll, Size = "13px" }],
                        },
                    },
                },
            },
        };
    }

    private Node BuildInlineContentResults() => new AwSearchPanelView
    {
        ResultsOnly = true,
        IsSearching = IsSearching,
        SearchError = ContentSearchError,
        IsSearchTruncated = IsContentSearchTruncated,
        CanUndoLastReplace = CanUndoLastReplace,
        LastReplaceSummary = LastReplaceSummary,
        Query = ContentQuery,
        IncludeGlob = ContentIncludeGlob,
        ExcludeGlob = ContentExcludeGlob,
        ReplaceText = ContentReplaceText,
        ShowFilters = ShowContentFilters,
        ShowReplace = ShowContentReplace,
        CaseSensitive = ContentCaseSensitive,
        WholeWord = ContentWholeWord,
        UseRegex = ContentUseRegex,
        Results = ContentResults,
        OnReplaceAllRequested = OnContentReplaceAllRequested,
        OnReplaceInFileRequested = OnContentReplaceInFileRequested,
        OnUndoReplaceRequested = OnContentUndoReplaceRequested,
        OnMatchClicked = OnContentMatchClicked,
    };

    private Node BuildTreeOrNameSearchResults(bool isNameSearchActive)
    {
        if (IsLoading && RootNodes.Count == 0)
        {
            return new Div
            {
                Style = "display: flex; align-items: flex-start; justify-content: center; flex: 1;",
                Children =
                {
                    new Div
                    {
                        Class = "octopus-ex-loading-wrap",
                        Attributes = { ["data-slot"] = "explorer-files-loading" },
                        Children =
                        {
                            new ProgressRing { Indeterminate = true, Size = 16f },
                            new Span
                            {
                                Class = "octopus-explorer-hint",
                                Children = { new Text(AppLangResources.Get(AppLangResourceKind.FolderBrowserLoading)) },
                            },
                        },
                    },
                },
            };
        }

        var flatRows = new List<AwFileTreeNode>();
        if (isNameSearchActive && NameSearchResults is { Count: > 0 })
        {
            flatRows.AddRange(NameSearchResults);
        }
        else
        {
            CollectVisibleNodes(RootNodes, isNameSearchActive ? FilterText.Trim() : string.Empty, ShowHiddenFiles, flatRows);
        }

        var rows = new NodeList();
        foreach (var node in flatRows)
        {
            rows.Add(isNameSearchActive ? BuildNameSearchRow(node) : BuildNodeRow(node));
        }

        var isRootDropTarget = string.Equals(_activeDropTargetKey, RootDropKey, StringComparison.Ordinal);

        return new Div
        {
            Class = isRootDropTarget ? "octo-tree-drop-zone octo-tree-drop-target" : "octo-tree-drop-zone",
            Attributes =
            {
                ["data-slot"] = "file-tree-drop-root",
                ["data-drop-active"] = isRootDropTarget ? "true" : "false",
            },
            OnDragEnter = e => HandleDragEnter(e, RootDropKey, isRoot: true),
            OnDragOver = e => HandleDragOver(e, RootDropKey, isRoot: true),
            OnDragLeave = e => HandleDragLeave(e, RootDropKey),
            OnDrop = e => HandleDrop(e, ProjectPath, isRoot: true),
            Children =
            {
                new ScrollArea
                {
                    Orientation = ScrollOrientation.Vertical,
                    ShowFadeMask = false,
                    Class = "flex-1 min-h-0",
                    Children = new NodeList
                    {
                        rows.Count == 0
                            ? new Div
                            {
                                Class = "octopus-ex-empty-wrap",
                                Children =
                                {
                                    new Div
                                    {
                                        Class = "octopus-ex-empty-icon",
                                        Children = { new Icon { Document = ArcIcons.Folder, Size = "18px" } },
                                    },
                                    new Span
                                    {
                                        Class = "octopus-ex-empty-desc",
                                        Children =
                                        {
                                            new Text(isNameSearchActive
                                                ? AppLangResources.Get(AppLangResourceKind.ExplorerNoMatches)
                                                : AppLangResources.Get(AppLangResourceKind.ExplorerNoProjectHint)),
                                        },
                                    },
                                },
                            }
                            : new Div
                            {
                                TabIndex = -1,
                                Attributes = { ["data-slot"] = "file-tree-list" },
                                Style = "display: flex; flex-direction: column; padding: 0 4px 8px 4px; gap: 1px; outline: none;",
                                OnKeyDown = HandleTreeKeyDown,
                                Children = rows,
                            },
                    },
                },
            },
        };
    }

    private void SwitchSearchMode(AwExplorerSearchMode mode)
    {
        if (SearchMode == mode)
        {
            return;
        }

        SearchMode = mode;
        OnSearchModeChanged?.Invoke(mode);
        Invalidate();
    }

    private void HandleCollapseAll()
    {
        if (OnCollapseAll is not null)
        {
            OnCollapseAll();
            return;
        }

        CollapseNodes(RootNodes);
        Invalidate();

        static void CollapseNodes(IReadOnlyList<AwFileTreeNode> nodes)
        {
            foreach (var node in nodes)
            {
                if (node.IsDirectory)
                {
                    node.IsExpanded = false;
                    if (node.Children.Count > 0)
                    {
                        CollapseNodes(node.Children);
                    }
                }
            }
        }
    }

    private Node BuildNameSearchRow(AwFileTreeNode node)
    {
        var isSelected = string.Equals(SelectedPath, node.FullPath, StringComparison.Ordinal);
        var normalized = node.RelativePath.Replace('\\', '/');
        var slash = normalized.LastIndexOf('/');
        var dirPath = slash > 0 ? normalized[..slash] : string.Empty;

        var children = new NodeList
        {
            new FileIconView
            {
                IconKey = FileIcons.KeyFor(node.Name, node.IsDirectory, isExpanded: false),
                Size = 14,
            },
            new Span
            {
                Style = "font-size: var(--arc-type-sm, 12px); color: var(--arc-foreground); white-space: nowrap; overflow: hidden; text-overflow: ellipsis; flex-shrink: 0; max-width: 155px;",
                Attributes = { ["title"] = node.RelativePath },
                Children = { new Text(node.Name) },
            },
        };

        if (!string.IsNullOrWhiteSpace(dirPath))
        {
            children.Add(new Span
            {
                Class = "octopus-tree-subpath",
                Style = "flex: 1;",
                Attributes = { ["title"] = dirPath },
                Children = { new Text(dirPath) },
            });
        }

        if (TryBuildPluginDecorationBadge(node) is { } searchPluginBadge)
        {
            children.Add(searchPluginBadge);
        }

        var row = new Div
        {
            Key = $"name-{node.FullPath}",
            Class = isSelected ? "octopus-file-tree-row selected" : "octopus-file-tree-row",
            Attributes =
            {
                ["data-slot"] = "file-tree-row",
                ["data-path"] = node.RelativePath,
                ["data-draggable"] = "true",
                ["data-kind"] = node.IsDirectory ? "dir" : "file",
            },
            OnClick = _ =>
            {
                SelectedPath = node.FullPath;
                OnNodeSelected?.Invoke(node);
                if (!node.IsDirectory)
                {
                    OnOpenFile?.Invoke(node);
                }

                Invalidate();
            },
            Children = children,
        };

        return WrapWithContextMenu(node, row);
    }

    private Node BuildNodeRow(AwFileTreeNode node)
    {
        var isSelected = string.Equals(SelectedPath, node.FullPath, StringComparison.Ordinal);
        var rowChildren = new NodeList();

        var depth = Math.Max(0, node.Depth);
        for (var i = 0; i < depth; i++)
        {
            rowChildren.Add(new Div { Class = "octopus-tree-indent-guide" });
        }

        if (node.IsDirectory)
        {
            if (node.IsLoadingChildren)
            {
                rowChildren.Add(new Div
                {
                    Attributes = { ["data-slot"] = "file-tree-loading-children" },
                    Style = "display: inline-flex; align-items: center; justify-content: center; width: 14px; height: 14px; flex-shrink: 0;",
                    Children = { new ProgressRing { Indeterminate = true, Size = 10f } },
                });
            }
            else
            {
                rowChildren.Add(new Div
                {
                    Class = node.IsExpanded ? "octopus-tree-chevron expanded" : "octopus-tree-chevron",
                    Children = { new Icon { Document = ArcIcons.ChevronRight, Size = "12px" } },
                });
            }
        }
        else
        {
            rowChildren.Add(new Span { Style = "width: 14px; flex-shrink: 0;" });
        }

        rowChildren.Add(new FileIconView
        {
            IconKey = FileIcons.KeyFor(node.Name, node.IsDirectory, node.IsExpanded),
            Size = 14,
        });

        var nameClass = "octopus-tree-name";
        if (node.Name.StartsWith('.'))
        {
            nameClass += " hidden-entry";
        }
        else if (ShowGitStatus && !node.IsDirectory && !string.IsNullOrWhiteSpace(node.GitStatusLetter))
        {
            nameClass += node.GitStatusLetter switch
            {
                "A" or "U" => " git-add",
                "D" => " git-del",
                "R" => " git-ren",
                _ => " git-mod",
            };
        }

        rowChildren.Add(new Span
        {
            Class = nameClass,
            Attributes = { ["title"] = node.RelativePath },
            Children = { new Text(node.Name) },
        });

        if (TryBuildPluginDecorationBadge(node) is { } pluginBadge)
        {
            rowChildren.Add(pluginBadge);
        }

        if (ShowGitStatus)
        {
            if (node.IsDirectory)
            {
                var dirTone = ResolveDirectoryGitDotTone(node);
                if (dirTone is not null)
                {
                    rowChildren.Add(new Div
                    {
                        Class = $"octopus-git-dot {dirTone}",
                        Attributes = { ["data-git-dot"] = dirTone },
                    });
                }
            }
            else if (!string.IsNullOrWhiteSpace(node.GitStatusLetter))
            {
                var tone = node.GitStatusLetter switch
                {
                    "A" or "U" => "add",
                    "D" => "del",
                    "R" => "ren",
                    _ => "mod",
                };
                rowChildren.Add(new Div
                {
                    Class = $"octopus-git-status-pill {tone}",
                    Attributes = { ["data-git-status"] = node.GitStatusLetter! },
                    Children = [new Text(node.GitStatusLetter!)],
                });
            }
        }

        var isDirDropTarget = node.IsDirectory
            && string.Equals(_activeDropTargetKey, node.FullPath, StringComparison.Ordinal);
        var rowClass = isSelected ? "octopus-file-tree-row selected" : "octopus-file-tree-row";
        if (isDirDropTarget)
        {
            rowClass += " octo-tree-drop-target";
        }

        var row = new Div
        {
            Key = node.FullPath,
            Class = rowClass,
            Attributes =
            {
                ["data-slot"] = "file-tree-row",
                ["data-path"] = node.RelativePath,
                ["data-draggable"] = "true",
                ["data-kind"] = node.IsDirectory ? "dir" : "file",
            },
            OnClick = _ =>
            {
                SelectedPath = node.FullPath;
                OnNodeSelected?.Invoke(node);
                if (node.IsDirectory)
                {
                    var nextExpanded = !node.IsExpanded;
                    node.IsExpanded = nextExpanded;
                    if (nextExpanded
                        && OnExpandDirectory is not null
                        && (node.HasUnloadedChildren || node.Children.Count == 0))
                    {
                        TriggerExpandDirectory(node);
                    }

                    Invalidate();
                }
                else
                {
                    OnOpenFile?.Invoke(node);
                    Invalidate();
                }
            },
            OnPointerDown = e =>
            {
                _ = e;
                if (OnDragToSession is not null)
                {
                    var payload = new AwFileDragPayload(node.FullPath, node.RelativePath, node.IsDirectory);
                    OnNodeSelected?.Invoke(node);
                    _ = payload;
                }
            },
            Children = rowChildren,
        };

        if (node.IsDirectory)
        {
            var dirPath = node.FullPath;
            row.Attributes["data-drop-target"] = isDirDropTarget ? "true" : "false";
            row.OnDragEnter = e => HandleDragEnter(e, dirPath, isRoot: false);
            row.OnDragOver = e => HandleDragOver(e, dirPath, isRoot: false);
            row.OnDragLeave = e => HandleDragLeave(e, dirPath);
            row.OnDrop = e => HandleDrop(e, dirPath, isRoot: false);
        }

        return WrapWithContextMenu(node, row);
    }

    private Node WrapWithContextMenu(AwFileTreeNode node, Node row)
    {
        var targetDir = ResolveTargetDirectory(node);
        var menuItems = new List<ArcMenuItem>();

        if (!node.IsDirectory && AwFileKinds.IsHtmlFile(node.Name))
        {
            menuItems.Add(new ArcMenuItem(
                Id: "preview-html",
                Label: AppLangResources.Get(AppLangResourceKind.ExplorerOpenWebPreview),
                Icon: ArcIcons.Globe,
                OnClick: () => OnPreviewHtml?.Invoke(node)));
        }

        menuItems.Add(new ArcMenuItem(
            Id: "open-external",
            Label: AppLangResources.Get(AppLangResourceKind.ExplorerOpenExternal),
            Icon: ArcIcons.ExternalLink,
            OnClick: () => OnOpenExternalRequested?.Invoke(node)));

        if (!string.IsNullOrWhiteSpace(node.GitStatusLetter))
        {
            menuItems.Add(new ArcMenuItem(
                Id: "show-git-diff",
                Label: AppLangResources.Get(AppLangResourceKind.ExplorerShowDiff),
                Icon: ArcIcons.Eye,
                OnClick: () => OnShowGitDiffRequested?.Invoke(node)));
        }

        menuItems.Add(ArcMenuItem.Separator("ctx-sep-create"));
        menuItems.Add(new ArcMenuItem(
            Id: "new-file",
            Label: AppLangResources.Get(AppLangResourceKind.ExplorerNewFileMenu),
            Icon: ArcIcons.FileText,
            OnClick: () => OnCreateFileRequested?.Invoke(targetDir)));
        menuItems.Add(new ArcMenuItem(
            Id: "new-folder",
            Label: AppLangResources.Get(AppLangResourceKind.ExplorerNewFolderMenu),
            Icon: ArcIcons.Folder,
            OnClick: () => OnCreateFolderRequested?.Invoke(targetDir)));

        menuItems.Add(ArcMenuItem.Separator("ctx-sep-paths"));
        menuItems.Add(new ArcMenuItem(
            Id: "copy-path",
            Label: AppLangResources.Get(AppLangResourceKind.ExplorerCopyPath),
            Icon: ArcIcons.Copy,
            OnClick: () => OnCopyPath?.Invoke(node)));
        menuItems.Add(new ArcMenuItem(
            Id: "copy-relative-path",
            Label: AppLangResources.Get(AppLangResourceKind.ExplorerCopyRelativePath),
            Icon: ArcIcons.FileCode,
            OnClick: () => OnCopyRelativePath?.Invoke(node)));
        menuItems.Add(new ArcMenuItem(
            Id: "reveal",
            Label: AppLangResources.Get(AppLangResourceKind.RevealInFileManager),
            Icon: ArcIcons.FolderOpen,
            OnClick: () => OnRevealInFileManager?.Invoke(node)));
        menuItems.Add(new ArcMenuItem(
            Id: "send-to-session",
            Label: AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
                ? "附加到对话"
                : "Attach to Session",
            Icon: ArcIcons.Paperclip,
            OnClick: () => OnDragToSession?.Invoke(new AwFileDragPayload(node.FullPath, node.RelativePath, node.IsDirectory))));

        menuItems.Add(ArcMenuItem.Separator("ctx-sep-edit"));
        menuItems.Add(new ArcMenuItem(
            Id: "rename",
            Label: AppLangResources.Get(AppLangResourceKind.ExplorerRenameMenu),
            Icon: ArcIcons.Pencil,
            OnClick: () => OnRenameNodeRequested?.Invoke(node)));
        menuItems.Add(new ArcMenuItem(
            Id: "delete",
            Label: AppLangResources.Get(AppLangResourceKind.ExplorerDeleteMenu),
            Icon: ArcIcons.Trash2,
            Danger: true,
            OnClick: () => OnDeleteNodeRequested?.Invoke(node)));

        return new ContextMenu
        {
            Key = $"ctx-{node.FullPath}",
            Items = menuItems,
            Children = new NodeList { row },
        };
    }

    private void TriggerExpandDirectory(AwFileTreeNode node)
    {
        if (node.IsLoadingChildren || OnExpandDirectory is not { } handler)
        {
            return;
        }

        _ = ExpandDirectoryCoreAsync(node, handler);
    }

    private Node? TryBuildPluginDecorationBadge(AwFileTreeNode node)
    {
        if (ResolveFileDecoration is null)
        {
            return null;
        }

        var lookupPath = string.IsNullOrEmpty(node.FullPath) ? node.RelativePath : node.FullPath;
        var decoration = ResolveFileDecoration(lookupPath);
        if (decoration is null || string.IsNullOrWhiteSpace(decoration.Badge))
        {
            return null;
        }

        var color = ResolveDecorationColor(decoration.Color);
        var badge = new Span
        {
            Class = "octo-tree-plugin-badge",
            Attributes = { ["data-slot"] = "file-tree-plugin-badge" },
            Children = { new Text(decoration.Badge!) },
        };
        if (!string.IsNullOrWhiteSpace(decoration.Tooltip))
        {
            badge.Attributes["title"] = decoration.Tooltip!;
        }

        if (color is not null)
        {
            badge.Style = $"color: {color};";
        }

        return badge;
    }

    private void HandleDragEnter(DragEvent e, string dropKey, bool isRoot)
    {
        if (!HasDroppableFiles(e.Data))
        {
            return;
        }

        e.PreventDefault();
        if (!isRoot)
        {
            e.StopPropagation();
        }

        e.Effect = DragDropEffects.Copy;
        if (!string.Equals(_activeDropTargetKey, dropKey, StringComparison.Ordinal))
        {
            _activeDropTargetKey = dropKey;
            Invalidate();
        }
    }

    private void HandleDragOver(DragEvent e, string dropKey, bool isRoot)
    {
        if (!HasDroppableFiles(e.Data))
        {
            return;
        }

        e.PreventDefault();
        if (!isRoot)
        {
            e.StopPropagation();
        }

        e.Effect = DragDropEffects.Copy;
        if (!string.Equals(_activeDropTargetKey, dropKey, StringComparison.Ordinal))
        {
            _activeDropTargetKey = dropKey;
            Invalidate();
        }
    }

    private void HandleDragLeave(DragEvent e, string dropKey)
    {
        _ = e;
        if (string.Equals(_activeDropTargetKey, dropKey, StringComparison.Ordinal))
        {
            _activeDropTargetKey = null;
            Invalidate();
        }
    }

    private void HandleDrop(DragEvent e, string targetDirectory, bool isRoot)
    {
        var wasHighlighted = _activeDropTargetKey is not null;
        _activeDropTargetKey = null;

        var droppedPaths = ExtractDroppedFilePaths(e.Data);
        if (droppedPaths.Count == 0)
        {
            if (wasHighlighted)
            {
                Invalidate();
            }

            return;
        }

        e.PreventDefault();
        if (!isRoot)
        {
            e.StopPropagation();
        }

        e.Effect = DragDropEffects.Copy;
        if (wasHighlighted)
        {
            Invalidate();
        }

        var resolvedTarget = string.IsNullOrWhiteSpace(targetDirectory) ? ProjectPath : targetDirectory;
        if (OnUploadDroppedFiles is { } handler)
        {
            _ = UploadDroppedFilesCoreAsync(droppedPaths, resolvedTarget, handler);
        }
    }

    private static async Task UploadDroppedFilesCoreAsync(
        IReadOnlyList<string> filePaths,
        string targetDirectory,
        Func<IReadOnlyList<string>, string, Task> handler)
    {
        try
        {
            await handler(filePaths, targetDirectory);
        }
        catch (Exception ex) when (ex is OperationCanceledException
            or ObjectDisposedException
            or InvalidOperationException
            or IOException
            or UnauthorizedAccessException)
        {
        }
    }

    private static bool HasDroppableFiles(DataTransfer? data)
    {
        if (data is null)
        {
            return false;
        }

        if (data.Files is { Count: > 0 })
        {
            return true;
        }

        if (data.Uris is { Count: > 0 })
        {
            foreach (var uri in data.Uris)
            {
                if (uri is { IsFile: true } && !string.IsNullOrWhiteSpace(uri.LocalPath))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static List<string> ExtractDroppedFilePaths(DataTransfer? data)
    {
        var paths = new List<string>();
        if (data is null)
        {
            return paths;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (data.Files is { Count: > 0 } files)
        {
            foreach (var file in files)
            {
                if (file is not null && !string.IsNullOrWhiteSpace(file.Path) && seen.Add(file.Path))
                {
                    paths.Add(file.Path);
                }
            }
        }

        if (data.Uris is { Count: > 0 } uris)
        {
            foreach (var uri in uris)
            {
                if (uri is { IsFile: true } && !string.IsNullOrWhiteSpace(uri.LocalPath) && seen.Add(uri.LocalPath))
                {
                    paths.Add(uri.LocalPath);
                }
            }
        }

        return paths;
    }

    private static string? ResolveDecorationColor(string? rawColor)
    {
        if (string.IsNullOrWhiteSpace(rawColor))
        {
            return null;
        }

        var trimmed = rawColor.Trim();
        return trimmed.ToLowerInvariant() switch
        {
            "accent" => "var(--arc-accent)",
            "success" or "green" => "var(--arc-success)",
            "warning" or "yellow" or "amber" => "var(--arc-warning)",
            "danger" or "error" or "red" => "var(--arc-danger)",
            "muted" => "var(--arc-text-muted)",
            _ when !trimmed.Contains(';', StringComparison.Ordinal)
                && !trimmed.Contains('{', StringComparison.Ordinal)
                && !trimmed.Contains('}', StringComparison.Ordinal)
                && !trimmed.Contains('\r', StringComparison.Ordinal)
                && !trimmed.Contains('\n', StringComparison.Ordinal) => trimmed,
            _ => null,
        };
    }

    private async Task ExpandDirectoryCoreAsync(AwFileTreeNode node, Func<AwFileTreeNode, Task> handler)
    {
        node.IsLoadingChildren = true;
        if (IsMounted)
        {
            Invalidate();
        }

        try
        {
            await handler(node);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
        }
        finally
        {
            node.IsLoadingChildren = false;
            if (IsMounted)
            {
                Invalidate();
            }
        }
    }

    private void HandleTreeKeyDown(KeyEvent e)
    {
        var selected = FindSelectedNode();
        if (selected is null)
        {
            return;
        }

        var isF2 = e.PhysicalKey == PhysicalKey.F2 || string.Equals(e.Key, "F2", StringComparison.OrdinalIgnoreCase);
        if (isF2 && e.Modifiers == KeyModifiers.None)
        {
            OnRenameNodeRequested?.Invoke(selected);
            e.StopPropagation();
            return;
        }

        var isDelete = e.PhysicalKey == PhysicalKey.Delete || string.Equals(e.Key, "Delete", StringComparison.OrdinalIgnoreCase);
        var isBackspace = e.PhysicalKey == PhysicalKey.Backspace || string.Equals(e.Key, "Backspace", StringComparison.OrdinalIgnoreCase);
        var hasCmdOrCtrl = (e.Modifiers & (KeyModifiers.Meta | KeyModifiers.Control)) != KeyModifiers.None;

        if ((isDelete && e.Modifiers == KeyModifiers.None) || (isBackspace && hasCmdOrCtrl))
        {
            OnDeleteNodeRequested?.Invoke(selected);
            e.StopPropagation();
        }
    }

    private AwFileTreeNode? FindSelectedNode()
    {
        if (string.IsNullOrWhiteSpace(SelectedPath))
        {
            return null;
        }

        if (FindNodeByPath(RootNodes, SelectedPath!) is { } found)
        {
            return found;
        }

        if (NameSearchResults is not null)
        {
            foreach (var node in NameSearchResults)
            {
                if (string.Equals(node.FullPath, SelectedPath, StringComparison.Ordinal))
                {
                    return node;
                }
            }
        }

        return null;

        static AwFileTreeNode? FindNodeByPath(IReadOnlyList<AwFileTreeNode> nodes, string fullPath)
        {
            foreach (var node in nodes)
            {
                if (string.Equals(node.FullPath, fullPath, StringComparison.Ordinal))
                {
                    return node;
                }

                if (node.Children.Count > 0 && FindNodeByPath(node.Children, fullPath) is { } childFound)
                {
                    return childFound;
                }
            }

            return null;
        }
    }

    private string ResolveTargetDirectory(AwFileTreeNode node)
    {
        if (node.IsDirectory)
        {
            return node.FullPath;
        }

        var parent = Path.GetDirectoryName(node.FullPath);
        return string.IsNullOrWhiteSpace(parent) ? ProjectPath : parent;
    }

    private static string? ResolveDirectoryGitDotTone(AwFileTreeNode directory)
    {
        if (!string.IsNullOrWhiteSpace(directory.GitStatusLetter))
        {
            return MapTone(directory.GitStatusLetter);
        }

        string? best = null;
        foreach (var child in directory.Children)
        {
            var tone = child.IsDirectory
                ? ResolveDirectoryGitDotTone(child)
                : (!string.IsNullOrWhiteSpace(child.GitStatusLetter) ? MapTone(child.GitStatusLetter) : null);
            if (tone is null)
            {
                continue;
            }

            if (string.Equals(tone, "mod", StringComparison.Ordinal))
            {
                return "mod";
            }

            best ??= tone;
        }

        return best;

        static string MapTone(string letter) => letter switch
        {
            "A" or "U" => "add",
            "D" => "del",
            _ => "mod",
        };
    }

    private static string ResolveTitleFromPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return AppLangResources.Get(AppLangResourceKind.ExplorerTabFiles);
        }

        var trimmed = path.TrimEnd('/', '\\');
        var leaf = Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(leaf) ? trimmed : leaf;
    }

    private static void CollectVisibleNodes(
        IReadOnlyList<AwFileTreeNode> nodes,
        string filter,
        bool showHidden,
        List<AwFileTreeNode> output)
    {
        foreach (var node in nodes)
        {
            if (!showHidden && node.Name.StartsWith('.'))
            {
                continue;
            }

            if (filter.Length == 0)
            {
                output.Add(node);
                if (node.IsDirectory && node.IsExpanded && node.Children.Count > 0)
                {
                    CollectVisibleNodes(node.Children, filter, showHidden, output);
                }
            }
            else
            {
                var matches = node.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
                    || node.RelativePath.Contains(filter, StringComparison.OrdinalIgnoreCase);
                if (matches)
                {
                    output.Add(node);
                }

                if (node.Children.Count > 0)
                {
                    CollectVisibleNodes(node.Children, filter, showHidden, output);
                }
            }
        }
    }
}
