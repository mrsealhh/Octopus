using AwA.Arc;
using AwAUI.Svg;
using AwAUI.UI;
using CommunityToolkit.Mvvm.ComponentModel;
using Octopus.App.Localization;
using ArcButton = AwA.Arc.Button;
using UiInput = AwAUI.UI.Input;

namespace Octopus.App.Shell;

public enum QuickJumpItemKind
{
    Session,
    Project,
    File,
    Bot,
    Device,
    Command,
}

public sealed record QuickJumpItem(
    string Id,
    string Title,
    string Subtitle,
    string Category,
    QuickJumpItemKind Kind,
    string? Badge = null,
    bool IsAttention = false,
    string? Keywords = null,
    Action? Execute = null,
    string? ColorHex = null);

/// <summary>
/// Observable state model for <see cref="QuickJumpPalette"/>: instant fuzzy matching over sessions, projects,
/// files, bots, devices, and <c>&gt;</c>-prefixed commands, plus keyboard selection (Up/Down/Enter/Esc).
/// </summary>
public sealed partial class QuickJumpPaletteState : ObservableObject
{
    public const int MaxTotalResults = 32;

    private readonly List<QuickJumpItem> _sources = [];
    private List<QuickJumpItem> _results = [];

    [ObservableProperty]
    private bool _isOpen;

    [ObservableProperty]
    private string _query = string.Empty;

    [ObservableProperty]
    private int _selectedIndex = -1;

    public IReadOnlyList<QuickJumpItem> Results => _results;

    public bool IsCommandMode => Query.TrimStart().StartsWith('>');

    public string EffectiveQuery => IsCommandMode ? Query.TrimStart()[1..].Trim() : Query.Trim();

    public QuickJumpItem? SelectedItem =>
        SelectedIndex >= 0 && SelectedIndex < _results.Count ? _results[SelectedIndex] : null;

    private readonly Lock _gate = new();

    public event EventHandler<QuickJumpItem>? ItemExecuted;

    public event EventHandler? Changed;

    public void SetItems(IEnumerable<QuickJumpItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var snapshot = items.Where(static i => i is not null).ToList();
        lock (_gate)
        {
            _sources.Clear();
            _sources.AddRange(snapshot);
        }

        RefreshResults();
    }

    public void Open(bool commandMode = false)
    {
        Query = commandMode ? ">" : string.Empty;
        IsOpen = true;
        RefreshResults();
    }

    public void Close()
    {
        if (!IsOpen)
        {
            return;
        }

        IsOpen = false;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SetQuery(string? query)
    {
        Query = query ?? string.Empty;
        RefreshResults();
    }

    public void ToggleMode()
    {
        var trimmed = Query.TrimStart();
        Query = trimmed.StartsWith('>')
            ? trimmed[1..].TrimStart()
            : "> " + trimmed;
        RefreshResults();
    }

    public void MoveSelection(int delta)
    {
        if (_results.Count == 0)
        {
            SelectedIndex = -1;
            return;
        }

        var next = SelectedIndex < 0
            ? (delta >= 0 ? 0 : _results.Count - 1)
            : (SelectedIndex + delta + _results.Count) % _results.Count;
        SelectedIndex = next;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public bool ExecuteSelected()
    {
        if (SelectedItem is not { } item)
        {
            return false;
        }

        return ExecuteItem(item);
    }

    public bool ExecuteItem(QuickJumpItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        IsOpen = false;
        Changed?.Invoke(this, EventArgs.Empty);
        item.Execute?.Invoke();
        ItemExecuted?.Invoke(this, item);
        return true;
    }

    public void RefreshResults()
    {
        List<QuickJumpItem> snapshot;
        lock (_gate)
        {
            snapshot = [.. _sources];
        }

        var commandMode = IsCommandMode;
        var q = EffectiveQuery;
        var ranked = new List<(int Score, QuickJumpItem Item)>(snapshot.Count);

        foreach (var item in snapshot)
        {
            if (item is null)
            {
                continue;
            }

            if (commandMode && item.Kind != QuickJumpItemKind.Command)
            {
                continue;
            }

            if (!commandMode && item.Kind == QuickJumpItemKind.Command && string.IsNullOrEmpty(q))
            {
                continue;
            }

            var score = ScoreItem(item, q);
            if (score > 0)
            {
                ranked.Add((score, item));
            }
        }

        ranked.Sort(static (a, b) =>
        {
            var cmp = b.Score.CompareTo(a.Score);
            return cmp != 0 ? cmp : string.Compare(a.Item.Title, b.Item.Title, StringComparison.OrdinalIgnoreCase);
        });

        var nextResults = ranked.Take(MaxTotalResults).Select(static r => r.Item).ToList();
        lock (_gate)
        {
            _results = nextResults;
            SelectedIndex = _results.Count > 0 ? 0 : -1;
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public static int ScoreItem(QuickJumpItem item, string query)
    {
        var baseBoost = item.IsAttention ? 30 : 0;
        if (string.IsNullOrWhiteSpace(query))
        {
            var kindWeight = item.Kind switch
            {
                QuickJumpItemKind.Session => 60,
                QuickJumpItemKind.Project => 50,
                QuickJumpItemKind.Command => 45,
                QuickJumpItemKind.Bot => 40,
                QuickJumpItemKind.Device => 35,
                _ => 30,
            };
            return kindWeight + baseBoost;
        }

        var best = Math.Max(
            FuzzyScore(item.Title, query, 100),
            Math.Max(
                FuzzyScore(item.Subtitle, query, 60),
                FuzzyScore(item.Keywords ?? string.Empty, query, 50)));
        return best > 0 ? best + baseBoost : 0;
    }

    private static int FuzzyScore(string candidate, string query, int weight)
    {
        if (string.IsNullOrEmpty(candidate))
        {
            return 0;
        }

        if (string.Equals(candidate, query, StringComparison.OrdinalIgnoreCase))
        {
            return weight + 80;
        }

        if (candidate.StartsWith(query, StringComparison.OrdinalIgnoreCase))
        {
            return weight + 55;
        }

        var idx = candidate.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
        {
            return weight + Math.Max(15, 45 - idx);
        }

        // Subsequence fuzzy match.
        var qi = 0;
        var streak = 0;
        var bonus = 0;
        for (var ci = 0; ci < candidate.Length && qi < query.Length; ci++)
        {
            if (char.ToUpperInvariant(candidate[ci]) == char.ToUpperInvariant(query[qi]))
            {
                qi++;
                streak++;
                bonus += streak * 3;
            }
            else
            {
                streak = 0;
            }
        }

        return qi == query.Length ? Math.Max(10, weight / 2 + bonus) : 0;
    }
}

/// <summary>
/// Global Quick Jump / Command Palette modal component (1:1 AwAUI counterpart of <c>QuickJumpOverlay</c>).
/// </summary>
public sealed class QuickJumpPalette : Component
{
    public QuickJumpPaletteState? State { get; set; }

    protected override void OnMount()
    {
        AwShellStyles.EnsureRegistered();
        State?.Changed += OnStateChanged;
    }

    protected override void OnUnmount()
    {
        State?.Changed -= OnStateChanged;
    }

    private void OnStateChanged(object? sender, EventArgs e) => Invalidate();

    protected override Node Build()
    {
        var state = State;
        if (state is null || !state.IsOpen)
        {
            return new Fragment([]);
        }

        var isZh = AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        var placeholder = state.IsCommandMode
            ? (isZh ? "输入命令名称…" : "Type a command…")
            : (isZh ? "搜索文件、会话、项目、Bot、主机，或输入 > 运行命令…" : "Search files, sessions, projects, bots, hosts, or type > for commands…");
        var modeBadge = state.IsCommandMode
            ? (isZh ? "命令" : "Commands")
            : (isZh ? "快速跳转" : "Quick Jump");
        var emptyText = state.IsCommandMode
            ? (isZh ? "没有匹配的命令" : "No matching commands")
            : (isZh ? "没有匹配的结果" : "No matching results");
        var footerHint = isZh
            ? "↑↓ 选择  ·  ↵ 执行  ·  > 命令模式  ·  Esc 关闭"
            : "↑↓ Navigate  ·  ↵ Open  ·  > Commands  ·  Esc Close";

        var searchInput = new UiInput
        {
            Value = state.Query,
            Placeholder = placeholder,
            Style = "flex:1;min-width:0;background-color:transparent;border:none;outline:none;font-size:13.5px;color:var(--arc-foreground);padding:4px 2px;",
            OnInput = e => state.SetQuery(e.Value),
            OnSubmit = _ => state.ExecuteSelected(),
            OnKeyDown = e =>
            {
                if (e.Key is "ArrowDown")
                {
                    state.MoveSelection(1);
                }
                else if (e.Key is "ArrowUp")
                {
                    state.MoveSelection(-1);
                }
                else if (e.Key is "Escape")
                {
                    state.Close();
                    e.PreventDefault();
                    e.StopPropagation();
                }
                else if (e.Key is "Enter")
                {
                    state.ExecuteSelected();
                }
            },
        };
        searchInput.Attributes["data-slot"] = "quick-jump-input";

        var header = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:8px;padding:10px 14px;border-bottom:1px solid var(--arc-border-subtle);",
            Children =
            [
                new Svg(state.IsCommandMode ? ArcIcons.Terminal : ArcIcons.Search)
                {
                    Style = state.IsCommandMode
                        ? "width:16px;height:16px;color:var(--arc-accent-strong);flex-shrink:0;"
                        : "width:16px;height:16px;color:var(--arc-text-muted);flex-shrink:0;",
                },
                searchInput,
                new ArcButton
                {
                    Variant = ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    OnClick = _ => state.ToggleMode(),
                    Children = [new Text(modeBadge) { Style = "font-size:11.5px;font-weight:500;color:var(--arc-text-secondary);" }],
                },
                new ArcButton
                {
                    Variant = ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    OnClick = _ => state.Close(),
                    Children = [new Svg(ArcIcons.X) { Style = "width:14px;height:14px;color:var(--arc-text-secondary);" }],
                },
            ],
        };

        var listNodes = new NodeList();
        if (state.Results.Count == 0)
        {
            listNodes.Add(new Div
            {
                Style = "display:flex;align-items:center;justify-content:center;padding:28px 12px;",
                Children = [new Text(emptyText) { Style = "font-size:12.5px;color:var(--arc-text-muted);" }],
            });
        }
        else
        {
            for (var i = 0; i < state.Results.Count; i++)
            {
                var item = state.Results[i];
                var isSelected = i == state.SelectedIndex;
                var row = BuildResultRow(state, item, isSelected);
                listNodes.Add(row);
            }
        }

        var resultsHost = new ScrollArea
        {
            MaxHeight = "360px",
            Children =
            [
                new Div
                {
                    Style = "display:flex;flex-direction:column;padding:6px;gap:2px;",
                    Children = listNodes,
                },
            ],
        };

        var footer = new Div
        {
            Style = "padding:8px 14px;border-top:1px solid var(--arc-border-subtle);",
            Children = [new Text(footerHint) { Style = "font-size:11px;color:var(--arc-text-muted);" }],
        };

        var card = new Div
        {
            Class = "octopus-modal-card octopus-qj-card",
            OnPointerDown = e => e.StopPropagation(),
            Children = [header, resultsHost, footer],
        };
        card.Attributes["data-slot"] = "quick-jump-card";

        var scrim = new Div
        {
            Class = "octopus-modal-scrim",
            OnPointerDown = _ => state.Close(),
            Children = [card],
        };
        scrim.Attributes["data-slot"] = "quick-jump-palette";
        return scrim;
    }

    private static Div BuildResultRow(QuickJumpPaletteState state, QuickJumpItem item, bool isSelected)
    {
        var textCol = new NodeList
        {
            new Text(item.Title)
            {
                Style = "font-size:13px;font-weight:600;color:var(--arc-foreground);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;",
            },
        };
        if (!string.IsNullOrWhiteSpace(item.Subtitle))
        {
            textCol.Add(new Text(item.Subtitle)
            {
                Style = "font-size:11px;color:var(--arc-text-muted);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;",
            });
        }

        var rightCol = new NodeList
        {
            new Text(item.Category) { Style = "font-size:11px;color:var(--arc-text-muted);white-space:nowrap;" },
        };
        if (!string.IsNullOrWhiteSpace(item.Badge))
        {
            rightCol.Add(new Div
            {
                Class = item.IsAttention ? "octopus-qj-badge attention" : "octopus-qj-badge",
                Children = [new Text(item.Badge)],
            });
        }

        Node leadingNode = !string.IsNullOrWhiteSpace(item.ColorHex)
            ? new Div
            {
                Style = "width:20px;height:20px;display:flex;align-items:center;justify-content:center;flex-shrink:0;",
                Children =
                [
                    new Div
                    {
                        Style = $"width:9px;height:9px;border-radius:999px;background-color:{item.ColorHex};",
                    },
                ],
            }
            : new Div
            {
                Style = "width:20px;height:20px;display:flex;align-items:center;justify-content:center;flex-shrink:0;",
                Children = [new Svg(IconFor(item.Kind)) { Style = "width:15px;height:15px;color:var(--arc-text-secondary);" }],
            };

        var row = new Div
        {
            Class = isSelected ? "octopus-qj-row selected" : "octopus-qj-row",
            OnClick = _ => state.ExecuteItem(item),
            Children =
            [
                new Div
                {
                    Style = "display:flex;flex-direction:row;align-items:center;gap:10px;min-width:0;flex:1;",
                    Children =
                    [
                        leadingNode,
                        new Div
                        {
                            Style = "display:flex;flex-direction:column;gap:1px;min-width:0;flex:1;",
                            Children = textCol,
                        },
                    ],
                },
                new Div
                {
                    Style = "display:flex;flex-direction:row;align-items:center;gap:8px;flex-shrink:0;",
                    Children = rightCol,
                },
            ],
        };
        row.Attributes["data-qj-item"] = item.Id;
        return row;
    }

    private static SvgDocument IconFor(QuickJumpItemKind kind) => kind switch
    {
        QuickJumpItemKind.Session => ArcIcons.MessageSquare,
        QuickJumpItemKind.Project => ArcIcons.Folder,
        QuickJumpItemKind.File => ArcIcons.FileText,
        QuickJumpItemKind.Bot => ArcIcons.Sparkles,
        QuickJumpItemKind.Device => ArcIcons.Monitor,
        _ => ArcIcons.Terminal,
    };

    protected override bool PropsEqual(Component other) =>
        other is QuickJumpPalette o && ReferenceEquals(o.State, State);

    protected override void AdoptProps(Component other)
    {
        var o = (QuickJumpPalette)other;
        if (!ReferenceEquals(State, o.State))
        {
            if (IsMounted && State is not null)
            {
                State.Changed -= OnStateChanged;
            }

            State = o.State;
            if (IsMounted && State is not null)
            {
                State.Changed += OnStateChanged;
            }
        }
    }
}
