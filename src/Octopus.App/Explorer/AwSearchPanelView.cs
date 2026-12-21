using System.Globalization;
using AwA.Arc;
using AwAUI.UI;
using Octopus.App.Common.Icons;
using Octopus.App.Localization;
using ArcButton = AwA.Arc.Button;
using ArcInput = AwA.Arc.Input;
using Component = AwAUI.UI.Component;

namespace Octopus.App.Explorer;

/// <summary>
/// Global workspace text search panel matching Avalonia's <c>SearchControlsView</c> + <c>SearchResultsView</c>:
/// <c>Aa</c> / <c>ab</c> / <c>.*</c> toggles, glob filter &amp; replace rows, match summary line, and
/// collapsible file-grouped match results with right-aligned mono line numbers and match highlights.
/// </summary>
public sealed class AwSearchPanelView : Component
{
    private readonly HashSet<string> _collapsedFiles = new(StringComparer.Ordinal);
    private bool _localShowFilters;
    private bool _localShowReplace;

    public string Query { get; set; } = string.Empty;

    public string IncludeGlob { get; set; } = string.Empty;

    public string ExcludeGlob { get; set; } = string.Empty;

    public string ReplaceText { get; set; } = string.Empty;

    public bool ShowFilters { get; set; }

    public bool ShowReplace { get; set; }

    public bool CaseSensitive { get; set; }

    public bool WholeWord { get; set; }

    public bool UseRegex { get; set; }

    /// <summary>
    /// When true, omits the top search input and toggle controls (used when embedded inline inside
    /// <see cref="AwFileTreeView"/> under the Files tab's Content search mode).
    /// </summary>
    public bool ResultsOnly { get; set; }

    public bool IsSearching { get; set; }

    public string? SearchError { get; set; }

    public bool IsSearchTruncated { get; set; }

    public bool CanUndoLastReplace { get; set; }

    public string? LastReplaceSummary { get; set; }

    public IReadOnlyList<AwSearchResultGroup> Results { get; set; } = [];

    public Action<string>? OnQueryChanged { get; set; }

    public Action<string>? OnIncludeGlobChanged { get; set; }

    public Action<string>? OnExcludeGlobChanged { get; set; }

    public Action<string>? OnReplaceTextChanged { get; set; }

    public Action<bool>? OnShowFiltersChanged { get; set; }

    public Action<bool>? OnShowReplaceChanged { get; set; }

    public Action<bool>? OnCaseSensitiveChanged { get; set; }

    public Action<bool>? OnWholeWordChanged { get; set; }

    public Action<bool>? OnUseRegexChanged { get; set; }

    public Action<string>? OnSearchSubmitted { get; set; }

    public Action<string>? OnReplaceAllRequested { get; set; }

    public Action<string>? OnReplaceInFileRequested { get; set; }

    public Action? OnUndoReplaceRequested { get; set; }

    public Action<AwSearchResultMatch>? OnMatchClicked { get; set; }

    protected override void OnMount()
    {
        AwExplorerStyles.EnsureRegistered();
    }

    protected override Node Build()
    {
        AwExplorerStyles.EnsureRegistered();
        var isZh = AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        var resultNodes = new NodeList();
        var totalMatches = 0;

        foreach (var group in Results)
        {
            totalMatches += group.Matches.Count;
            var filePath = group.FilePath;
            var isExpanded = !_collapsedFiles.Contains(filePath);
            var (fileName, dirPath) = SplitPath(group.RelativePath);

            var headerChildren = new NodeList
            {
                new FileIconView { IconKey = FileIcons.KeyFor(fileName, isDirectory: false), Size = 14 },
                new Span
                {
                    Style = "font-size: var(--arc-type-sm, 12px); font-weight: 500; color: var(--arc-foreground); white-space: nowrap; overflow: hidden; text-overflow: ellipsis; flex-shrink: 0; max-width: 145px;",
                    Attributes = { ["title"] = group.RelativePath },
                    Children = { new Text(fileName) },
                },
            };

            if (!string.IsNullOrWhiteSpace(dirPath))
            {
                headerChildren.Add(new Span
                {
                    Class = "octopus-tree-subpath",
                    Style = "flex: 1;",
                    Attributes = { ["title"] = dirPath },
                    Children = { new Text(dirPath) },
                });
            }
            else
            {
                headerChildren.Add(new Div { Style = "flex: 1;" });
            }

            headerChildren.Add(new Span
            {
                Class = "octopus-git-count-pill",
                Children = { new Text(group.Matches.Count.ToString(CultureInfo.InvariantCulture)) },
            });

            var replaceVisibleForRows = ResultsOnly
                ? ShowReplace
                : (OnShowReplaceChanged is not null ? ShowReplace : (ShowReplace || _localShowReplace));
            if (replaceVisibleForRows)
            {
                var replaceFileTip = isZh ? "替换此文件中的匹配项" : "Replace in this file";
                headerChildren.Add(new Div
                {
                    Class = "octopus-git-inline-btn",
                    Attributes =
                    {
                        ["data-slot"] = "search-replace-file-btn",
                        ["data-path"] = group.RelativePath,
                        ["title"] = replaceFileTip,
                        ["aria-label"] = replaceFileTip,
                    },
                    OnClick = e =>
                    {
                        e.StopPropagation();
                        OnReplaceInFileRequested?.Invoke(filePath);
                    },
                    Children = [new Icon { Document = ArcIcons.ReplaceAll, Size = "12px" }],
                });
            }

            headerChildren.Add(new Div
            {
                Class = isExpanded ? "octopus-disclosure-chevron expanded" : "octopus-disclosure-chevron",
                Children = { new Icon { Document = ArcIcons.ChevronDown, Size = "12px" } },
            });

            var groupDiv = new Div
            {
                Key = group.FilePath,
                Attributes = { ["data-slot"] = "search-file-group" },
                Style = "display: flex; flex-direction: column; gap: 1px; margin-bottom: 4px;",
                Children =
                {
                    new Div
                    {
                        Class = "octopus-file-tree-row",
                        Style = "height: var(--octopus-search-row-height, 22px); min-height: var(--octopus-search-row-height, 22px); padding: 0 6px; gap: 5px;",
                        OnClick = _ =>
                        {
                            if (!_collapsedFiles.Remove(filePath))
                            {
                                _collapsedFiles.Add(filePath);
                            }

                            Invalidate();
                        },
                        Children = headerChildren,
                    },
                },
            };

            if (isExpanded)
            {
                foreach (var match in group.Matches)
                {
                    var captured = match;
                    groupDiv.Children.Add(new Div
                    {
                        Key = $"{match.FilePath}:{match.LineNumber}:{match.Column}",
                        Class = "octopus-search-match-row",
                        Attributes = { ["data-slot"] = "search-match-row" },
                        OnClick = _ => OnMatchClicked?.Invoke(captured),
                        Children =
                        {
                            new Span
                            {
                                Class = "octopus-search-line-badge",
                                Attributes = { ["data-slot"] = "search-line-badge" },
                                Children = { new Text(match.LineNumber.ToString(CultureInfo.InvariantCulture)) },
                            },
                            BuildHighlightedLine(match, Query),
                        },
                    });
                }
            }

            resultNodes.Add(groupDiv);
        }

        var rootChildren = new NodeList();
        if (!ResultsOnly)
        {
            var filtersVisible = OnShowFiltersChanged is not null ? ShowFilters : (ShowFilters || _localShowFilters);
            var replaceVisible = OnShowReplaceChanged is not null ? ShowReplace : (ShowReplace || _localShowReplace);

            rootChildren.Add(new SearchField
            {
                Size = ControlSize.Small,
                Value = Query,
                Placeholder = AppLangResources.Get(AppLangResourceKind.ExplorerSearchContentPlaceholder),
                ValueChanged = v => OnQueryChanged?.Invoke(v),
                OnSubmit = v => OnSearchSubmitted?.Invoke(v),
                Rest = new AttributeDictionary { ["data-slot"] = "search-query-input" },
            });

            rootChildren.Add(BuildOptionsRow(isZh, filtersVisible, replaceVisible));

            if (filtersVisible)
            {
                rootChildren.Add(new Div
                {
                    Style = "display: flex; flex-direction: column; gap: 4px; flex-shrink: 0;",
                    Children =
                    {
                        new ArcInput
                        {
                            Size = ControlSize.Small,
                            Value = IncludeGlob,
                            Placeholder = isZh ? "包含文件 (如 *.cs)" : "Files to include (e.g. *.cs)",
                            ValueChanged = v => OnIncludeGlobChanged?.Invoke(v),
                        },
                        new ArcInput
                        {
                            Size = ControlSize.Small,
                            Value = ExcludeGlob,
                            Placeholder = isZh ? "排除文件 (如 bin/**)" : "Files to exclude (e.g. bin/**)",
                            ValueChanged = v => OnExcludeGlobChanged?.Invoke(v),
                        },
                    },
                });
            }

            if (replaceVisible)
            {
                rootChildren.Add(new Div
                {
                    Style = "display: flex; flex-direction: row; align-items: center; gap: 4px; flex-shrink: 0;",
                    Children =
                    {
                        new ArcInput
                        {
                            Size = ControlSize.Small,
                            Value = ReplaceText,
                            Placeholder = isZh ? "替换为…" : "Replace with…",
                            ValueChanged = v => OnReplaceTextChanged?.Invoke(v),
                            Class = "flex-1",
                        },
                        new ArcButton
                        {
                            Variant = ButtonVariant.Primary,
                            Size = ControlSize.Small,
                            Disabled = string.IsNullOrWhiteSpace(Query) || totalMatches == 0,
                            OnClick = _ => OnReplaceAllRequested?.Invoke(ReplaceText),
                            Children = new NodeList { new Text(isZh ? "全部替换" : "Replace all") },
                        },
                    },
                });
            }
        }

        if (CanUndoLastReplace || !string.IsNullOrWhiteSpace(LastReplaceSummary))
        {
            var summaryText = !string.IsNullOrWhiteSpace(LastReplaceSummary)
                ? LastReplaceSummary!
                : (isZh ? "已完成替换" : "Replaced matches");
            var undoChildren = new NodeList
            {
                new Span
                {
                    Class = "octopus-explorer-hint",
                    Style = "flex: 1; min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap;",
                    Attributes = { ["title"] = summaryText },
                    Children = { new Text(summaryText) },
                },
            };

            if (CanUndoLastReplace)
            {
                var undoLabel = isZh ? "撤销" : "Undo";
                undoChildren.Add(new ArcButton
                {
                    Variant = ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    OnClick = _ => OnUndoReplaceRequested?.Invoke(),
                    Rest = new AttributeDictionary
                    {
                        ["data-slot"] = "search-undo-replace-btn",
                        ["title"] = isZh ? "撤销上次替换" : "Undo last replace",
                    },
                    Children = new NodeList
                    {
                        new Icon { Document = ArcIcons.Undo2, Size = "12px" },
                        new Span { Style = "margin-left: 3px;", Children = { new Text(undoLabel) } },
                    },
                });
            }

            rootChildren.Add(new Div
            {
                Class = "octopus-search-undo-bar",
                Style = ResultsOnly ? "margin: 0 8px 4px 8px;" : string.Empty,
                Attributes = { ["data-slot"] = "search-undo-replace-bar" },
                Children = undoChildren,
            });
        }

        if (!string.IsNullOrWhiteSpace(SearchError))
        {
            rootChildren.Add(new Div
            {
                Class = "octopus-search-error-banner",
                Style = ResultsOnly ? "margin: 0 8px 4px 8px;" : string.Empty,
                Attributes = { ["data-slot"] = "search-error-banner" },
                Children =
                {
                    new Span
                    {
                        Style = "display: inline-flex; flex-shrink: 0; margin-top: 1px;",
                        Children = { new Icon { Document = ArcIcons.CircleAlert, Size = "12px" } },
                    },
                    new Span
                    {
                        Style = "flex: 1; min-width: 0; white-space: normal; word-break: break-word;",
                        Children = { new Text(SearchError!) },
                    },
                },
            });
        }

        if (IsSearching)
        {
            rootChildren.Add(new Div
            {
                Class = "octopus-ex-inline-loading",
                Style = ResultsOnly ? "padding: 4px 10px;" : "padding: 4px 2px;",
                Attributes = { ["data-slot"] = "explorer-search-loading" },
                Children =
                {
                    new ProgressRing { Indeterminate = true, Size = 12f },
                    new Span
                    {
                        Class = "octopus-explorer-hint",
                        Children = { new Text(AppLangResources.Get(AppLangResourceKind.ExplorerSearching)) },
                    },
                },
            });
        }
        else if (Results.Count > 0 || IsSearchTruncated)
        {
            var statusRowChildren = new NodeList();
            if (Results.Count > 0)
            {
                var summary = isZh
                    ? string.Create(CultureInfo.InvariantCulture, $"{Results.Count} 个文件中共 {totalMatches} 处匹配")
                    : string.Create(CultureInfo.InvariantCulture, $"{totalMatches} matches in {Results.Count} files");
                statusRowChildren.Add(new Span
                {
                    Class = "octopus-explorer-hint",
                    Style = "flex: 1; min-width: 0;",
                    Attributes = { ["data-slot"] = "search-summary" },
                    Children = { new Text(summary) },
                });
            }

            if (IsSearchTruncated)
            {
                statusRowChildren.Add(new Badge
                {
                    Variant = BadgeVariant.Warning,
                    Rest = new AttributeDictionary { ["data-slot"] = "search-truncated-badge" },
                    Children = new NodeList { new Text(isZh ? "结果已截断" : "Truncated") },
                });
            }

            rootChildren.Add(new Div
            {
                Style = ResultsOnly
                    ? "display: flex; flex-direction: row; align-items: center; gap: 6px; padding: 2px 10px 4px 10px; flex-shrink: 0;"
                    : "display: flex; flex-direction: row; align-items: center; gap: 6px; padding: 0 2px; flex-shrink: 0;",
                Children = statusRowChildren,
            });
        }

        rootChildren.Add(new ScrollArea
        {
            Orientation = ScrollOrientation.Vertical,
            ShowFadeMask = false,
            Class = "flex-1 min-h-0",
            Children = new NodeList
            {
                resultNodes.Count == 0
                    ? IsSearching
                        ? new Div()
                        : new Div
                        {
                            Style = "padding: 12px 10px;",
                            Children =
                            {
                                new Span
                                {
                                    Class = "octopus-explorer-hint",
                                    Children =
                                    {
                                        new Text(string.IsNullOrWhiteSpace(Query)
                                            ? AppLangResources.Get(AppLangResourceKind.ExplorerSearchContentPlaceholder)
                                            : AppLangResources.Get(AppLangResourceKind.ExplorerNoMatches)),
                                    },
                                },
                            },
                        }
                    : new Div
                    {
                        Style = ResultsOnly
                            ? "display: flex; flex-direction: column; padding: 0 4px 8px 4px;"
                            : "display: flex; flex-direction: column; padding-bottom: 8px;",
                        Children = resultNodes,
                    },
            },
        });

        return new Div
        {
            Attributes =
            {
                ["data-slot"] = "search-panel-view",
                ["data-match-count"] = totalMatches.ToString(CultureInfo.InvariantCulture),
                ["data-searching"] = IsSearching ? "true" : "false",
            },
            Style = ResultsOnly
                ? "display: flex; flex-direction: column; width: 100%; height: 100%; min-height: 0;"
                : "display: flex; flex-direction: column; width: 100%; height: 100%; padding: 6px 8px; gap: 4px; min-height: 0;",
            Children = rootChildren,
        };
    }

    private Node BuildOptionsRow(bool isZh, bool filtersVisible, bool replaceVisible)
    {
        return new Div
        {
            Class = "octopus-search-options-row",
            Children =
            {
                new Div
                {
                    Style = "display: flex; flex-direction: row; align-items: center; gap: 2px;",
                    Children =
                    {
                        new Div
                        {
                            Class = CaseSensitive ? "octopus-search-toggle active" : "octopus-search-toggle",
                            Attributes =
                            {
                                ["data-slot"] = "search-case-toggle",
                                ["title"] = isZh ? "区分大小写" : "Match Case",
                            },
                            OnClick = _ => OnCaseSensitiveChanged?.Invoke(!CaseSensitive),
                            Children = [new Text("Aa")],
                        },
                        new Div
                        {
                            Class = WholeWord ? "octopus-search-toggle active" : "octopus-search-toggle",
                            Attributes =
                            {
                                ["data-slot"] = "search-word-toggle",
                                ["title"] = isZh ? "全词匹配" : "Match Whole Word",
                            },
                            OnClick = _ => OnWholeWordChanged?.Invoke(!WholeWord),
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
                            Class = UseRegex ? "octopus-search-toggle active" : "octopus-search-toggle",
                            Attributes =
                            {
                                ["data-slot"] = "search-regex-toggle",
                                ["title"] = isZh ? "使用正则表达式" : "Use Regular Expression",
                            },
                            OnClick = _ => OnUseRegexChanged?.Invoke(!UseRegex),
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
                            Class = filtersVisible ? "octopus-explorer-icon-btn active" : "octopus-explorer-icon-btn",
                            Attributes =
                            {
                                ["data-slot"] = "search-filters-toggle",
                                ["title"] = isZh ? "文件筛选" : "Filter files",
                            },
                            OnClick = _ =>
                            {
                                if (OnShowFiltersChanged is not null)
                                {
                                    OnShowFiltersChanged(!filtersVisible);
                                }
                                else
                                {
                                    _localShowFilters = !filtersVisible;
                                    Invalidate();
                                }
                            },
                            Children = [new Icon { Document = ArcIcons.Filter, Size = "13px" }],
                        },
                        new Div
                        {
                            Class = replaceVisible ? "octopus-explorer-icon-btn active" : "octopus-explorer-icon-btn",
                            Attributes =
                            {
                                ["data-slot"] = "search-replace-toggle",
                                ["title"] = isZh ? "跨文件替换" : "Toggle replace",
                            },
                            OnClick = _ =>
                            {
                                if (OnShowReplaceChanged is not null)
                                {
                                    OnShowReplaceChanged(!replaceVisible);
                                }
                                else
                                {
                                    _localShowReplace = !replaceVisible;
                                    Invalidate();
                                }
                            },
                            Children = [new Icon { Document = ArcIcons.ReplaceAll, Size = "13px" }],
                        },
                    },
                },
            },
        };
    }

    internal static Node BuildHighlightedLine(AwSearchResultMatch match, string query)
    {
        var raw = match.LineText ?? string.Empty;
        var leadingTrim = 0;
        while (leadingTrim < raw.Length && char.IsWhiteSpace(raw[leadingTrim]))
        {
            leadingTrim++;
        }

        var trimmed = raw[leadingTrim..].TrimEnd();
        var start = match.MatchLength > 0 ? match.MatchStart - leadingTrim : -1;
        var length = match.MatchLength;

        if ((start < 0 || start + length > trimmed.Length) && !string.IsNullOrEmpty(query))
        {
            start = trimmed.IndexOf(query, StringComparison.OrdinalIgnoreCase);
            length = start >= 0 ? query.Length : 0;
        }

        if (start >= 0 && length > 0 && start + length <= trimmed.Length)
        {
            var before = trimmed[..start];
            var hit = trimmed[start..(start + length)];
            var after = trimmed[(start + length)..];
            return new Div
            {
                Style = "display: flex; flex-direction: row; align-items: center; flex: 1; min-width: 0; overflow: hidden; font-family: var(--arc-font-mono); font-size: 11px; white-space: nowrap;",
                Children =
                [
                    new Text(before),
                    new Span
                    {
                        Class = "octopus-search-highlight",
                        Attributes = { ["data-slot"] = "search-match-highlight" },
                        Children = { new Text(hit) },
                    },
                    new Text(after),
                ],
            };
        }

        return new Span
        {
            Class = "octopus-tree-name",
            Style = "font-family: var(--arc-font-mono); font-size: 11px;",
            Children = { new Text(trimmed) },
        };
    }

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

    protected override bool PropsEqual(Component other) => false;

    protected override void AdoptProps(Component other)
    {
        var o = (AwSearchPanelView)other;
        Query = o.Query;
        IncludeGlob = o.IncludeGlob;
        ExcludeGlob = o.ExcludeGlob;
        ReplaceText = o.ReplaceText;
        ShowFilters = o.ShowFilters;
        ShowReplace = o.ShowReplace;
        CaseSensitive = o.CaseSensitive;
        WholeWord = o.WholeWord;
        UseRegex = o.UseRegex;
        ResultsOnly = o.ResultsOnly;
        IsSearching = o.IsSearching;
        SearchError = o.SearchError;
        IsSearchTruncated = o.IsSearchTruncated;
        CanUndoLastReplace = o.CanUndoLastReplace;
        LastReplaceSummary = o.LastReplaceSummary;
        Results = o.Results;
        OnQueryChanged = o.OnQueryChanged;
        OnIncludeGlobChanged = o.OnIncludeGlobChanged;
        OnExcludeGlobChanged = o.OnExcludeGlobChanged;
        OnReplaceTextChanged = o.OnReplaceTextChanged;
        OnShowFiltersChanged = o.OnShowFiltersChanged;
        OnShowReplaceChanged = o.OnShowReplaceChanged;
        OnCaseSensitiveChanged = o.OnCaseSensitiveChanged;
        OnWholeWordChanged = o.OnWholeWordChanged;
        OnUseRegexChanged = o.OnUseRegexChanged;
        OnSearchSubmitted = o.OnSearchSubmitted;
        OnReplaceAllRequested = o.OnReplaceAllRequested;
        OnReplaceInFileRequested = o.OnReplaceInFileRequested;
        OnUndoReplaceRequested = o.OnUndoReplaceRequested;
        OnMatchClicked = o.OnMatchClicked;
    }
}
