using System.Globalization;
using System.Text.Json.Nodes;
using AwA.Arc;
using AwA.Arc.QrCode;
using AwAUI.Charts;
using AwAUI.UI;
using static Octopus.App.Plugins.AwPluginUiProps;
using ArcButton = AwA.Arc.Button;
using ArcInput = AwA.Arc.Input;
using ChartsBarChart = AwAUI.Charts.BarChart;
using ChartsLineChart = AwAUI.Charts.LineChart;

namespace Octopus.App.Plugins;

/// <summary>
/// Zero-reflection declarative plugin UI renderer turning Octopus plugin JSON trees
/// (<c>{ "t", "k", "p", "c" }</c>) into native <c>AwA.Arc</c> and <c>AwAUI.Charts</c> controls.
/// </summary>
public sealed class AwPluginUiRenderer
{
    public const int MaxNodes = 20_000;

    private readonly IAwPluginUiEventSink _sink;
    private int _renderedNodeCount;

    public AwPluginUiRenderer(IAwPluginUiEventSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        _sink = sink;
    }

    public int LastRenderedNodeCount => _renderedNodeCount;

    /// <summary>Renders a declarative plugin JSON node tree into an AwAUI <see cref="Node"/>.</summary>
    public Node Render(JsonNode? tree)
    {
        _renderedNodeCount = 0;
        if (tree is not JsonObject obj)
        {
            return Placeholder("The plugin view rendered nothing.");
        }

        return RenderObject(obj);
    }

    private Node RenderObject(JsonObject node)
    {
        if (++_renderedNodeCount > MaxNodes)
        {
            return Placeholder($"More than {MaxNodes} nodes: the rest is not shown.");
        }

        var type = Str(node, "t") ?? string.Empty;
        var key = Str(node, "k");
        var props = node["p"] as JsonObject ?? new JsonObject();
        var childrenArray = node["c"] as JsonArray;

        if (Bool(props, "visible") == false)
        {
            return new Div
            {
                Key = key,
                Style = "display: none;",
            };
        }

        try
        {
            var rendered = RenderByType(type, props, childrenArray);
            if (!string.IsNullOrEmpty(key))
            {
                rendered.Key = key;
            }

            if (Str(props, "tooltip") is { Length: > 0 } tip && type != "Tooltip")
            {
                return new Tooltip
                {
                    Key = key,
                    Content = tip,
                    Children = new NodeList { rendered },
                };
            }

            return rendered;
        }
        catch (Exception e) when (e is ArgumentException or FormatException or InvalidOperationException or OverflowException)
        {
            return Placeholder($"{type}: {e.Message}");
        }
    }

    private Node RenderByType(string type, JsonObject p, JsonArray? childrenArray) => type switch
    {
        "Column" or "Form" or "Field" => RenderFlex(p, childrenArray, vertical: true, defaultGap: type == "Form" ? 2 : 1),
        "Row" or "Toolbar" => RenderFlex(p, childrenArray, vertical: false, defaultGap: 1),
        "Grid" => RenderGrid(p, childrenArray),
        "Stack" => RenderStack(p, childrenArray),
        "Scroll" => RenderScroll(p, childrenArray),
        "Card" => RenderCard(p, childrenArray),
        "Section" => RenderSection(p, childrenArray),
        "Tabs" => RenderTabs(p, childrenArray),
        "Split" => RenderSplit(p, childrenArray),
        "Divider" => RenderDivider(p),
        "Spacer" => RenderSpacer(p),
        "Text" => RenderText(p),
        "Markdown" => RenderMarkdown(p),
        "Code" => RenderCode(p),
        "Icon" => RenderIcon(p),
        "Avatar" => RenderAvatar(p),
        "Image" => RenderImage(p),
        "QrCode" => RenderQrCode(p),
        "Badge" => RenderBadge(p),
        "Kbd" => RenderKbd(p),
        "Progress" => RenderProgress(p),
        "Spinner" => RenderSpinner(p),
        "Skeleton" => RenderSkeleton(p),
        "Alert" => RenderAlert(p, childrenArray),
        "EmptyState" => RenderEmptyState(p),
        "Link" => RenderLink(p),
        "Tooltip" => RenderTooltip(p, childrenArray),
        "Meter" => RenderMeter(p),
        "Ring" => RenderRing(p),
        "Countdown" or "RelativeTime" => RenderTimeText(p),
        "Stat" => RenderStat(p),
        "BarChart" => RenderBarChart(p),
        "LineChart" => RenderLineChart(p, sparkline: false),
        "Sparkline" => RenderLineChart(p, sparkline: true),
        "JsonView" => RenderJsonView(p),
        "Canvas" => RenderCanvas(p),
        "Button" => RenderButton(p, isIcon: false),
        "IconButton" => RenderButton(p, isIcon: true),
        "Input" => RenderInput(p),
        "Textarea" => RenderTextarea(p),
        "Password" => RenderPassword(p),
        "Search" => RenderSearch(p),
        "NumberField" => RenderNumberField(p),
        "Select" or "Combobox" => RenderSelect(p),
        "Checkbox" => RenderCheckbox(p),
        "Switch" => RenderSwitch(p),
        "RadioGroup" => RenderRadioGroup(p),
        "Segmented" => RenderSegmented(p),
        "Slider" => RenderSlider(p),
        "DatePicker" => RenderDatePicker(p),
        "TagInput" => RenderTagInput(p),
        "PathPicker" => RenderPathPicker(p),
        "List" => RenderList(p, childrenArray),
        "Tree" => RenderTree(p),
        "Table" => RenderTable(p),
        "Menu" => RenderMenu(p),
        "Popover" => RenderPopover(p, childrenArray),
        _ => Placeholder($"This version of Octopus has no \"{type}\" component."),
    };

    private NodeList RenderChildren(JsonArray? childrenArray)
    {
        var list = new NodeList();
        if (childrenArray is null)
        {
            return list;
        }

        foreach (var item in childrenArray)
        {
            if (item is JsonObject child)
            {
                list.Add(RenderObject(child));
            }
        }

        return list;
    }

    private Node RenderFlex(JsonObject p, JsonArray? childrenArray, bool vertical, double defaultGap)
    {
        var gapPx = SpacePx(Num(p, "gap") ?? defaultGap);
        var padPx = SpacePx(Num(p, "padding") ?? 0);
        var align = MapAlign(Str(p, "align"));
        var justify = MapJustify(Str(p, "justify"));
        var wrap = Bool(p, "wrap") == true ? "wrap" : "nowrap";
        var dir = vertical ? "column" : "row";
        var style = string.Create(
            CultureInfo.InvariantCulture,
            $"display: flex; flex-direction: {dir}; gap: {gapPx}px; padding: {padPx}px; align-items: {align}; justify-content: {justify}; flex-wrap: {wrap};")
            + BuildCommonStyle(p);

        return new Div
        {
            Attributes = { ["data-plugin-type"] = vertical ? "Column" : "Row" },
            Style = style,
            Children = RenderChildren(childrenArray),
        };
    }

    private Node RenderGrid(JsonObject p, JsonArray? childrenArray)
    {
        var cols = Math.Clamp((int)(Num(p, "columns") ?? 2), 1, 12);
        var gapPx = SpacePx(Num(p, "gap") ?? 2);
        var style = string.Create(
            CultureInfo.InvariantCulture,
            $"display: grid; grid-template-columns: repeat({cols}, minmax(0, 1fr)); gap: {gapPx}px;")
            + BuildCommonStyle(p);

        return new Div
        {
            Attributes = { ["data-plugin-type"] = "Grid" },
            Style = style,
            Children = RenderChildren(childrenArray),
        };
    }

    private Node RenderStack(JsonObject p, JsonArray? childrenArray)
    {
        return new Div
        {
            Attributes = { ["data-plugin-type"] = "Stack" },
            Style = "position: relative; display: flex; flex-direction: column;" + BuildCommonStyle(p),
            Children = RenderChildren(childrenArray),
        };
    }

    private Node RenderScroll(JsonObject p, JsonArray? childrenArray)
    {
        var maxH = Num(p, "height") is { } h ? string.Create(CultureInfo.InvariantCulture, $"{Math.Clamp(h, 40, 4000):0}px") : null;
        return new ScrollArea
        {
            Orientation = ScrollOrientation.Vertical,
            MaxHeight = maxH,
            ShowFadeMask = false,
            Rest = new AttributeDictionary { ["data-plugin-type"] = "Scroll" },
            Children = RenderChildren(childrenArray),
        };
    }

    private Node RenderCard(JsonObject p, JsonArray? childrenArray)
    {
        var padPx = SpacePx(Num(p, "padding") ?? 3);
        var hasClick = Handler(p, "onClick") is not null || Str(p, "command") is not null;
        return new Div
        {
            Attributes = { ["data-plugin-type"] = "Card" },
            Children =
            {
                new Card
                {
                    Elevated = Bool(p, "elevated") ?? false,
                    Interactive = hasClick,
                    OnClick = hasClick ? _ => FireEvent(p, "onClick") : null,
                    Children = new NodeList
                    {
                        new Div
                        {
                            Style = string.Create(CultureInfo.InvariantCulture, $"display: flex; flex-direction: column; gap: 6px; padding: {padPx}px;"),
                            Children = RenderChildren(childrenArray),
                        },
                    },
                },
            },
        };
    }

    private Node RenderSection(JsonObject p, JsonArray? childrenArray)
    {
        var title = Str(p, "title") ?? string.Empty;
        var content = new Div
        {
            Attributes = { ["data-plugin-type"] = "Section" },
            Style = "display: flex; flex-direction: column; gap: 6px;" + BuildCommonStyle(p),
        };

        if (title.Length > 0)
        {
            content.Children.Add(new Span
            {
                Style = "font-size: var(--arc-type-sm); font-weight: 600; color: var(--arc-foreground);",
                Children = { new Text(title) },
            });
        }

        foreach (var child in RenderChildren(childrenArray))
        {
            content.Children.Add(child);
        }

        return content;
    }

    private Node RenderTabs(JsonObject p, JsonArray? childrenArray)
    {
        var items = Arr(p, "items");
        var active = Str(p, "value") ?? Str(p, "defaultValue");
        var list = new TabsList { Children = new NodeList() };
        var contents = new NodeList();

        if (items is not null)
        {
            for (var i = 0; i < items.Count; i++)
            {
                if (items[i] is not JsonObject item)
                {
                    continue;
                }

                var id = Str(item, "id") ?? Str(item, "value") ?? i.ToString(CultureInfo.InvariantCulture);
                active ??= id;
                var label = Str(item, "label") ?? id;
                list.Children.Add(new TabsTrigger { Value = id, Children = new NodeList { new Text(label) } });
                var tabContent = new TabsContent { Value = id, Children = new NodeList() };
                if (childrenArray is not null && i < childrenArray.Count && childrenArray[i] is JsonObject childObj)
                {
                    tabContent.Children.Add(RenderObject(childObj));
                }

                contents.Add(tabContent);
            }
        }

        var tabChildren = new NodeList { list };
        foreach (var content in contents)
        {
            tabChildren.Add(content);
        }

        var tabs = new Tabs
        {
            Value = active,
            ValueChanged = v => FireEvent(p, "onChange", JsonValue.Create(v)),
            Rest = new AttributeDictionary { ["data-plugin-type"] = "Tabs" },
            Children = tabChildren,
        };

        return tabs;
    }

    private Node RenderSplit(JsonObject p, JsonArray? childrenArray)
    {
        var vertical = string.Equals(Str(p, "direction"), "vertical", StringComparison.OrdinalIgnoreCase);
        return new Div
        {
            Attributes = { ["data-plugin-type"] = "Split" },
            Style = $"display: flex; flex-direction: {(vertical ? "column" : "row")}; gap: 8px; width: 100%;" + BuildCommonStyle(p),
            Children = RenderChildren(childrenArray),
        };
    }

    private static Node RenderDivider(JsonObject p)
    {
        var vertical = string.Equals(Str(p, "orientation"), "vertical", StringComparison.OrdinalIgnoreCase);
        return new Div
        {
            Attributes = { ["data-plugin-type"] = "Divider" },
            Style = vertical
                ? "width: 1px; align-self: stretch; background-color: var(--arc-border-subtle);"
                : "height: 1px; width: 100%; background-color: var(--arc-border-subtle);",
        };
    }

    private static Node RenderSpacer(JsonObject p)
    {
        var size = Num(p, "size");
        return new Div
        {
            Attributes = { ["data-plugin-type"] = "Spacer" },
            Style = size is { } s
                ? string.Create(CultureInfo.InvariantCulture, $"width: {SpacePx(s)}px; height: {SpacePx(s)}px; flex-shrink: 0;")
                : "flex: 1;",
        };
    }

    private static Node RenderText(JsonObject p)
    {
        var text = Str(p, "text") ?? Str(p, "value") ?? string.Empty;
        var size = Str(p, "size") switch
        {
            "xs" => "var(--arc-type-xs)",
            "sm" => "var(--arc-type-sm)",
            "lg" => "var(--arc-type-lg)",
            "xl" => "20px",
            _ => "var(--arc-type-base)",
        };
        var weight = Str(p, "weight") switch
        {
            "bold" => "700",
            "semibold" => "600",
            "medium" => "500",
            _ => "400",
        };
        var color = MapColorCss(Str(p, "color") ?? Str(p, "tone"));
        var font = Bool(p, "mono") == true ? "font-family: var(--arc-font-mono);" : string.Empty;
        return new Span
        {
            Attributes = { ["data-plugin-type"] = "Text" },
            Style = $"font-size: {size}; font-weight: {weight}; color: {color}; {font}" + BuildCommonStyle(p),
            Children = { new Text(text) },
        };
    }

    private static Node RenderMarkdown(JsonObject p) => new Markdown
    {
        Text = Str(p, "text") ?? Str(p, "markdown") ?? string.Empty,
        Class = "w-full",
    };

    private static Node RenderCode(JsonObject p) => new CodeBlock
    {
        Code = Str(p, "code") ?? Str(p, "text") ?? string.Empty,
        Language = Str(p, "language") ?? "plaintext",
        ShowLineNumbers = Bool(p, "lineNumbers") ?? false,
        ShowCopyButton = Bool(p, "copyable") ?? true,
        Rest = new AttributeDictionary { ["data-plugin-type"] = "Code" },
    };

    private static Node RenderIcon(JsonObject p)
    {
        var size = Math.Clamp((int)(Num(p, "size") ?? 16), 8, 96);
        return new Icon
        {
            Document = AwPluginIconCatalog.Resolve(Str(p, "name")),
            Size = string.Create(CultureInfo.InvariantCulture, $"{size}px"),
        };
    }

    private static Node RenderAvatar(JsonObject p) => new Avatar
    {
        Name = Str(p, "name"),
        Initials = Str(p, "initials"),
        Src = Str(p, "src"),
        Size = MapSize(Str(p, "size")),
        Rest = new AttributeDictionary { ["data-plugin-type"] = "Avatar" },
    };

    private static Node RenderImage(JsonObject p)
    {
        var src = Str(p, "src");
        if (string.IsNullOrWhiteSpace(src))
        {
            return Placeholder("Image missing src.");
        }

        var source = File.Exists(src) ? ImageSource.FromFile(src) : ImageSource.FromUri(src);
        return new Image
        {
            Source = source,
            Alt = Str(p, "alt") ?? string.Empty,
            Width = Num(p, "width") is { } w ? (float)Math.Clamp(w, 1, 4000) : null,
            Height = Num(p, "height") is { } h ? (float)Math.Clamp(h, 1, 4000) : null,
        };
    }

    private static Node RenderQrCode(JsonObject p) => new QrCode
    {
        Value = Str(p, "value") ?? string.Empty,
        Size = (float)Math.Clamp(Num(p, "size") ?? 140, 48, 512),
        Rest = new AttributeDictionary { ["data-plugin-type"] = "QrCode" },
    };

    private static Node RenderBadge(JsonObject p) => new Badge
    {
        Variant = Str(p, "tone") switch
        {
            "accent" or "info" => BadgeVariant.Accent,
            "success" => BadgeVariant.Success,
            "warning" => BadgeVariant.Warning,
            "danger" => BadgeVariant.Danger,
            "outline" => BadgeVariant.Outline,
            "secondary" => BadgeVariant.Secondary,
            _ => BadgeVariant.Default,
        },
        ShowDot = Bool(p, "dot") ?? false,
        Rest = new AttributeDictionary { ["data-plugin-type"] = "Badge" },
        Children = new NodeList { new Text(Str(p, "text") ?? Str(p, "label") ?? string.Empty) },
    };

    private static Node RenderKbd(JsonObject p) => new Kbd
    {
        Text = Str(p, "text") ?? Str(p, "keys") ?? string.Empty,
        Size = MapSize(Str(p, "size")),
        Rest = new AttributeDictionary { ["data-plugin-type"] = "Kbd" },
    };

    private static Node RenderProgress(JsonObject p) => new Progress
    {
        Value = Num(p, "value") ?? 0,
        Max = Num(p, "max") ?? 100,
        Indeterminate = Bool(p, "indeterminate") ?? false,
        Label = Str(p, "label"),
        ShowLabel = !string.IsNullOrWhiteSpace(Str(p, "label")),
        Tone = Str(p, "tone") switch
        {
            "success" => ProgressTone.Success,
            "warning" => ProgressTone.Warning,
            "danger" => ProgressTone.Danger,
            _ => ProgressTone.Accent,
        },
        Rest = new AttributeDictionary { ["data-plugin-type"] = "Progress" },
    };

    private static Node RenderSpinner(JsonObject p) => new ProgressRing
    {
        Indeterminate = true,
        Size = (float)Math.Clamp(Num(p, "size") ?? 20, 12, 96),
        Rest = new AttributeDictionary { ["data-plugin-type"] = "Spinner" },
    };

    private static Node RenderSkeleton(JsonObject p) => new Skeleton
    {
        Lines = Math.Clamp((int)(Num(p, "lines") ?? 1), 1, 12),
        Rest = new AttributeDictionary { ["data-plugin-type"] = "Skeleton" },
    };

    private Node RenderAlert(JsonObject p, JsonArray? childrenArray) => new Alert
    {
        Tone = Str(p, "tone") switch
        {
            "info" => AlertTone.Info,
            "success" => AlertTone.Success,
            "warning" => AlertTone.Warning,
            "danger" or "error" => AlertTone.Danger,
            _ => AlertTone.Neutral,
        },
        Title = Str(p, "title"),
        Description = Str(p, "description") ?? Str(p, "text"),
        Rest = new AttributeDictionary { ["data-plugin-type"] = "Alert" },
        Children = RenderChildren(childrenArray),
    };

    private Node RenderEmptyState(JsonObject p)
    {
        var actionLabel = Str(p, "actionLabel");
        return new EmptyState
        {
            Icon = AwPluginIconCatalog.Resolve(Str(p, "icon")),
            Title = Str(p, "title"),
            Description = Str(p, "description"),
            ActionLabel = actionLabel,
            OnAction = actionLabel is not null ? () => FireEvent(p, "onAction") : null,
        };
    }

    private Node RenderLink(JsonObject p) => new ArcButton
    {
        Variant = ButtonVariant.Text,
        Size = ControlSize.Small,
        OnClick = _ => FireEvent(p, "onClick", JsonValue.Create(Str(p, "href") ?? string.Empty)),
        Rest = new AttributeDictionary { ["data-plugin-type"] = "Link" },
        Children = new NodeList { new Text(Str(p, "label") ?? Str(p, "text") ?? Str(p, "href") ?? string.Empty) },
    };

    private Node RenderTooltip(JsonObject p, JsonArray? childrenArray) => new Tooltip
    {
        Content = Str(p, "content") ?? Str(p, "text") ?? string.Empty,
        Children = RenderChildren(childrenArray),
    };

    private static Node RenderMeter(JsonObject p) => new UsageMeter
    {
        Label = Str(p, "label") ?? string.Empty,
        Used = Num(p, "value") ?? Num(p, "used") ?? 0,
        Total = Math.Max(0.0001, Num(p, "max") ?? Num(p, "total") ?? 100),
        Unit = Str(p, "unit"),
    };

    private static Node RenderRing(JsonObject p) => new ProgressRing
    {
        Value = Num(p, "value") ?? 0,
        Max = Num(p, "max") ?? 100,
        Size = (float)Math.Clamp(Num(p, "size") ?? 48, 16, 240),
        Label = Str(p, "label"),
        ShowValue = Bool(p, "showValue") ?? true,
        Tone = Str(p, "tone") switch
        {
            "success" => ProgressRingTone.Success,
            "warning" => ProgressRingTone.Warning,
            "danger" => ProgressRingTone.Danger,
            "neutral" => ProgressRingTone.Neutral,
            _ => ProgressRingTone.Accent,
        },
        Rest = new AttributeDictionary { ["data-plugin-type"] = "Ring" },
    };

    private static Node RenderTimeText(JsonObject p) => new Span
    {
        Attributes = { ["data-plugin-type"] = "Time" },
        Style = "font-family: var(--arc-font-mono); font-size: var(--arc-type-xs); color: var(--arc-text-secondary);",
        Children = { new Text(Str(p, "label") ?? Str(p, "timestamp") ?? Str(p, "target") ?? string.Empty) },
    };

    private static Node RenderStat(JsonObject p) => new MetricCard
    {
        Label = Str(p, "label") ?? string.Empty,
        Value = Str(p, "value") ?? (Num(p, "value")?.ToString("0.##", CultureInfo.InvariantCulture) ?? "0"),
        Delta = Str(p, "delta"),
        DeltaPositive = Bool(p, "deltaPositive"),
        Subtext = Str(p, "subtext") ?? Str(p, "hint"),
        Icon = Str(p, "icon") is { Length: > 0 } icon ? AwPluginIconCatalog.Resolve(icon) : null,
    };

    private static Node RenderBarChart(JsonObject p)
    {
        var categories = new List<string>();
        var points = new List<ChartPoint>();
        var data = Arr(p, "data") ?? Arr(p, "bars");
        if (data is not null)
        {
            for (var i = 0; i < data.Count; i++)
            {
                if (data[i] is JsonObject entry)
                {
                    var label = Str(entry, "label") ?? Str(entry, "x") ?? i.ToString(CultureInfo.InvariantCulture);
                    var value = Num(entry, "value") ?? Num(entry, "y") ?? 0;
                    categories.Add(label);
                    points.Add(new ChartPoint(i, value, label));
                }
            }
        }

        return new Div
        {
            Attributes = { ["data-plugin-type"] = "BarChart" },
            Children =
            {
                new ChartsBarChart
                {
                    Title = Str(p, "title"),
                    Categories = categories,
                    Series =
                    [
                        new ChartSeries
                        {
                            Name = Str(p, "seriesName") ?? Str(p, "title") ?? "Value",
                            Points = points,
                        },
                    ],
                    Width = (float)Math.Clamp(Num(p, "width") ?? 320, 120, 1600),
                    Height = (float)Math.Clamp(Num(p, "height") ?? 180, 60, 800),
                    ShowGridLines = Bool(p, "showGrid") ?? true,
                    ShowAxes = Bool(p, "showAxes") ?? true,
                },
            },
        };
    }

    private static Node RenderLineChart(JsonObject p, bool sparkline)
    {
        var seriesList = new List<ChartSeries>();
        var xLabels = new List<string>();

        if (Arr(p, "series") is { Count: > 0 } rawSeries)
        {
            for (var s = 0; s < rawSeries.Count; s++)
            {
                if (rawSeries[s] is not JsonObject sObj)
                {
                    continue;
                }

                var pts = ReadChartPoints(Arr(sObj, "points") ?? Arr(sObj, "data"), s == 0 ? xLabels : null);
                seriesList.Add(new ChartSeries
                {
                    Name = Str(sObj, "name") ?? $"Series {s + 1}",
                    Points = pts,
                    ShowArea = Bool(sObj, "area") ?? sparkline,
                });
            }
        }
        else
        {
            var pts = ReadChartPoints(Arr(p, "points") ?? Arr(p, "data") ?? Arr(p, "values"), xLabels);
            seriesList.Add(new ChartSeries
            {
                Name = Str(p, "title") ?? "Series",
                Points = pts,
                ShowArea = sparkline,
            });
        }

        return new Div
        {
            Attributes = { ["data-plugin-type"] = sparkline ? "Sparkline" : "LineChart" },
            Children =
            {
                new ChartsLineChart
                {
                    Title = sparkline ? null : Str(p, "title"),
                    Series = seriesList,
                    XLabels = xLabels.Count > 0 ? xLabels : null,
                    Smooth = Bool(p, "smooth") ?? true,
                    ShowAxes = !sparkline && (Bool(p, "showAxes") ?? true),
                    ShowGridLines = !sparkline && (Bool(p, "showGrid") ?? true),
                    ShowLegend = !sparkline && seriesList.Count > 1,
                    Width = (float)Math.Clamp(Num(p, "width") ?? (sparkline ? 160 : 320), 60, 1600),
                    Height = (float)Math.Clamp(Num(p, "height") ?? (sparkline ? 44 : 180), 24, 800),
                },
            },
        };
    }

    private static Node RenderJsonView(JsonObject p)
    {
        var json = p["value"]?.ToJsonString() ?? Str(p, "text") ?? "{}";
        return new CodeBlock
        {
            Code = json,
            Language = "json",
            ShowCopyButton = true,
            Rest = new AttributeDictionary { ["data-plugin-type"] = "JsonView" },
        };
    }

    private Node RenderCanvas(JsonObject p) =>
        AwPluginCanvasRenderer.CreateSurface(p, (evt, payload) => FireEvent(p, evt, payload));

    private Node RenderButton(JsonObject p, bool isIcon)
    {
        var variant = Str(p, "variant") switch
        {
            "primary" => ButtonVariant.Primary,
            "secondary" => ButtonVariant.Secondary,
            "danger" => ButtonVariant.Danger,
            "text" => ButtonVariant.Text,
            _ => isIcon ? ButtonVariant.Ghost : ButtonVariant.Secondary,
        };

        var children = new NodeList();
        if (Str(p, "icon") is { Length: > 0 } iconName)
        {
            children.Add(new Icon { Document = AwPluginIconCatalog.Resolve(iconName), Size = "14px" });
        }

        if (!isIcon && (Str(p, "label") ?? Str(p, "text")) is { Length: > 0 } label)
        {
            children.Add(new Span
            {
                Style = children.Count > 0 ? "margin-left: 4px;" : string.Empty,
                Children = { new Text(label) },
            });
        }

        return new ArcButton
        {
            Variant = variant,
            Size = MapSize(Str(p, "size")),
            Disabled = Bool(p, "disabled") ?? false,
            IsLoading = Bool(p, "loading") ?? false,
            OnClick = _ => FireEvent(p, "onClick"),
            Rest = new AttributeDictionary { ["data-plugin-type"] = isIcon ? "IconButton" : "Button" },
            Children = children,
        };
    }

    private Node RenderInput(JsonObject p)
    {
        var currentValue = Str(p, "value") ?? string.Empty;
        return new ArcInput
        {
            Value = currentValue,
            Placeholder = Str(p, "placeholder"),
            Size = MapSize(Str(p, "size")),
            Disabled = Bool(p, "disabled") ?? false,
            ReadOnly = Bool(p, "readOnly") ?? false,
            ValueChanged = v =>
            {
                currentValue = v;
                FireEvent(p, "onChange", JsonValue.Create(v));
            },
            OnSubmit = _ => FireEvent(p, "onSubmit", JsonValue.Create(currentValue)),
            Rest = new AttributeDictionary { ["data-plugin-type"] = "Input" },
        };
    }

    private Node RenderTextarea(JsonObject p) => new Textarea
    {
        Value = Str(p, "value") ?? string.Empty,
        Placeholder = Str(p, "placeholder"),
        Rows = Math.Clamp((int)(Num(p, "rows") ?? 3), 1, 24),
        Disabled = Bool(p, "disabled") ?? false,
        ReadOnly = Bool(p, "readOnly") ?? false,
        ValueChanged = v => FireEvent(p, "onChange", JsonValue.Create(v)),
        Rest = new AttributeDictionary { ["data-plugin-type"] = "Textarea" },
    };

    private Node RenderPassword(JsonObject p) => new PasswordField
    {
        Value = Str(p, "value") ?? string.Empty,
        Placeholder = Str(p, "placeholder"),
        Size = MapSize(Str(p, "size")),
        Disabled = Bool(p, "disabled") ?? false,
        ValueChanged = v => FireEvent(p, "onChange", JsonValue.Create(v)),
        Rest = new AttributeDictionary { ["data-plugin-type"] = "Password" },
    };

    private Node RenderSearch(JsonObject p) => new SearchField
    {
        Value = Str(p, "value") ?? string.Empty,
        Placeholder = Str(p, "placeholder"),
        Size = MapSize(Str(p, "size")),
        Disabled = Bool(p, "disabled") ?? false,
        ValueChanged = v => FireEvent(p, "onChange", JsonValue.Create(v)),
        OnSubmit = v => FireEvent(p, "onSubmit", JsonValue.Create(v)),
        Rest = new AttributeDictionary { ["data-plugin-type"] = "Search" },
    };

    private Node RenderNumberField(JsonObject p) => new NumberField
    {
        Value = Num(p, "value"),
        Min = Num(p, "min"),
        Max = Num(p, "max"),
        Step = Num(p, "step") ?? 1,
        Size = MapSize(Str(p, "size")),
        Disabled = Bool(p, "disabled") ?? false,
        ValueChanged = v => FireEvent(p, "onChange", JsonValue.Create(v)),
        Rest = new AttributeDictionary { ["data-plugin-type"] = "NumberField" },
    };

    private Node RenderSelect(JsonObject p)
    {
        var options = new List<SelectOption>();
        if (Arr(p, "options") is { } rawOptions)
        {
            foreach (var item in rawOptions)
            {
                if (item is JsonObject opt)
                {
                    var val = Str(opt, "value") ?? string.Empty;
                    var lbl = Str(opt, "label") ?? val;
                    options.Add(new SelectOption(val, lbl, Str(opt, "description")));
                }
            }
        }

        return new Select
        {
            Options = options,
            Value = Str(p, "value"),
            Placeholder = Str(p, "placeholder"),
            Size = MapSize(Str(p, "size")),
            Disabled = Bool(p, "disabled") ?? false,
            ValueChanged = v => FireEvent(p, "onChange", JsonValue.Create(v)),
            Rest = new AttributeDictionary { ["data-plugin-type"] = "Select" },
        };
    }

    private Node RenderCheckbox(JsonObject p) => new Checkbox
    {
        Checked = Bool(p, "checked") ?? Bool(p, "value") ?? false,
        Label = Str(p, "label"),
        Disabled = Bool(p, "disabled") ?? false,
        CheckedChanged = v => FireEvent(p, "onChange", JsonValue.Create(v)),
        Rest = new AttributeDictionary { ["data-plugin-type"] = "Checkbox" },
    };

    private Node RenderSwitch(JsonObject p) => new Switch
    {
        Checked = Bool(p, "checked") ?? Bool(p, "value") ?? false,
        Label = Str(p, "label"),
        Disabled = Bool(p, "disabled") ?? false,
        CheckedChanged = v => FireEvent(p, "onChange", JsonValue.Create(v)),
        Rest = new AttributeDictionary { ["data-plugin-type"] = "Switch" },
    };

    private Node RenderRadioGroup(JsonObject p)
    {
        var groupChildren = new NodeList();
        if (Arr(p, "options") is { } rawOptions)
        {
            foreach (var item in rawOptions)
            {
                if (item is JsonObject opt)
                {
                    var val = Str(opt, "value") ?? string.Empty;
                    groupChildren.Add(new RadioGroupItem
                    {
                        Value = val,
                        Label = Str(opt, "label") ?? val,
                        Description = Str(opt, "description"),
                    });
                }
            }
        }

        return new RadioGroup
        {
            Value = Str(p, "value"),
            Disabled = Bool(p, "disabled") ?? false,
            ValueChanged = v => FireEvent(p, "onChange", JsonValue.Create(v)),
            Rest = new AttributeDictionary { ["data-plugin-type"] = "RadioGroup" },
            Children = groupChildren,
        };
    }

    private Node RenderSegmented(JsonObject p)
    {
        var options = new List<SegmentedOption>();
        if (Arr(p, "options") is { } rawOptions)
        {
            foreach (var item in rawOptions)
            {
                if (item is JsonObject opt)
                {
                    var val = Str(opt, "value") ?? string.Empty;
                    options.Add(new SegmentedOption(val, Str(opt, "label") ?? val));
                }
            }
        }

        return new SegmentedControl
        {
            Options = options,
            Value = Str(p, "value"),
            Size = MapSize(Str(p, "size")),
            Disabled = Bool(p, "disabled") ?? false,
            ValueChanged = v => FireEvent(p, "onChange", JsonValue.Create(v)),
            Rest = new AttributeDictionary { ["data-plugin-type"] = "Segmented" },
        };
    }

    private Node RenderSlider(JsonObject p) => new Slider
    {
        Value = Num(p, "value") ?? 0,
        Min = Num(p, "min") ?? 0,
        Max = Num(p, "max") ?? 100,
        Step = Num(p, "step") ?? 1,
        ShowValue = Bool(p, "showValue") ?? false,
        Disabled = Bool(p, "disabled") ?? false,
        ValueChanged = v => FireEvent(p, "onChange", JsonValue.Create(v)),
        Rest = new AttributeDictionary { ["data-plugin-type"] = "Slider" },
    };

    private Node RenderDatePicker(JsonObject p)
    {
        DateOnly? selected = DateOnly.TryParse(Str(p, "value"), CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
        return new DatePicker
        {
            SelectedDate = selected,
            Placeholder = Str(p, "placeholder") ?? string.Empty,
            Size = MapSize(Str(p, "size")),
            Disabled = Bool(p, "disabled") ?? false,
            SelectedDateChanged = d => FireEvent(p, "onChange", JsonValue.Create(d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))),
        };
    }

    private Node RenderTagInput(JsonObject p)
    {
        var tags = new List<string>();
        if (Arr(p, "tags") is { } raw)
        {
            foreach (var item in raw)
            {
                if (item is JsonValue v && v.TryGetValue<string>(out var s))
                {
                    tags.Add(s);
                }
            }
        }

        return new TagInput
        {
            Tags = tags,
            Placeholder = Str(p, "placeholder"),
            Disabled = Bool(p, "disabled") ?? false,
            TagsChanged = next =>
            {
                var nextArray = new JsonArray();
                foreach (var t in next)
                {
                    nextArray.Add((JsonNode?)JsonValue.Create(t));
                }

                FireEvent(p, "onChange", nextArray);
            },
        };
    }

    private Node RenderPathPicker(JsonObject p)
    {
        var isFolder = Bool(p, "folder") ?? false;
        var title = Str(p, "title") ?? "Select path";
        return new Div
        {
            Attributes = { ["data-plugin-type"] = "PathPicker" },
            Style = "display: flex; flex-direction: row; align-items: center; gap: 6px;",
            Children =
            {
                new ArcInput
                {
                    Size = ControlSize.Small,
                    Value = Str(p, "value") ?? string.Empty,
                    Placeholder = Str(p, "placeholder"),
                    ValueChanged = v => FireEvent(p, "onChange", JsonValue.Create(v)),
                    Class = "flex-1",
                },
                new ArcButton
                {
                    Variant = ButtonVariant.Secondary,
                    Size = ControlSize.Small,
                    OnClick = e =>
                    {
                        _ = PickPathAndFireAsync(p, isFolder, title);
                    },
                    Children = new NodeList { new Icon { Document = ArcIcons.FolderOpen, Size = "13px" } },
                },
            },
        };
    }

    private Node RenderList(JsonObject p, JsonArray? childrenArray)
    {
        var container = new Div
        {
            Attributes = { ["data-plugin-type"] = "List" },
            Style = "display: flex; flex-direction: column; gap: 4px;" + BuildCommonStyle(p),
        };

        if (childrenArray is { Count: > 0 })
        {
            foreach (var child in RenderChildren(childrenArray))
            {
                container.Children.Add(child);
            }
        }
        else if (Arr(p, "items") is { } items)
        {
            for (var i = 0; i < items.Count; i++)
            {
                if (items[i] is JsonObject item)
                {
                    var id = Str(item, "id") ?? i.ToString(CultureInfo.InvariantCulture);
                    var label = Str(item, "label") ?? Str(item, "title") ?? id;
                    container.Children.Add(new Div
                    {
                        Key = id,
                        Class = "octopus-row",
                        Style = "padding: 4px 8px;",
                        OnClick = _ => FireEvent(p, "onSelect", JsonValue.Create(id)),
                        Children = { new Text(label) },
                    });
                }
            }
        }

        return container;
    }

    private Node RenderTree(JsonObject p)
    {
        var container = new Div
        {
            Attributes = { ["data-plugin-type"] = "Tree" },
            Style = "display: flex; flex-direction: column; gap: 2px;" + BuildCommonStyle(p),
        };

        if (Arr(p, "nodes") is { } nodes)
        {
            AppendTreeNodes(container, nodes, depth: 0, p);
        }

        return container;
    }

    private void AppendTreeNodes(Div container, JsonArray nodes, int depth, JsonObject treeProps)
    {
        foreach (var item in nodes)
        {
            if (item is not JsonObject node)
            {
                continue;
            }

            var id = Str(node, "id") ?? string.Empty;
            var label = Str(node, "label") ?? id;
            container.Children.Add(new Div
            {
                Key = id,
                Class = "octopus-row",
                Style = string.Create(CultureInfo.InvariantCulture, $"padding: 3px 6px 3px {depth * 14 + 6}px;"),
                OnClick = _ => FireEvent(treeProps, "onSelect", JsonValue.Create(id)),
                Children = { new Text(label) },
            });

            if (Arr(node, "children") is { Count: > 0 } sub)
            {
                AppendTreeNodes(container, sub, depth + 1, treeProps);
            }
        }
    }

    private static Node RenderTable(JsonObject p)
    {
        var columns = new List<(string Key, string Title)>();
        if (Arr(p, "columns") is { } cols)
        {
            foreach (var c in cols)
            {
                if (c is JsonObject co)
                {
                    var key = Str(co, "key") ?? Str(co, "id") ?? string.Empty;
                    columns.Add((key, Str(co, "title") ?? Str(co, "label") ?? key));
                }
            }
        }

        var table = new Div
        {
            Attributes = { ["data-plugin-type"] = "Table" },
            Style = "display: flex; flex-direction: column; width: 100%; border: 1px solid var(--arc-border-subtle); border-radius: var(--arc-radius-control);",
        };

        if (columns.Count > 0)
        {
            var headerRow = new Div
            {
                Style = "display: flex; flex-direction: row; padding: 6px 8px; background-color: var(--arc-surface-muted); font-weight: 600; font-size: var(--arc-type-xs);",
            };
            foreach (var (_, title) in columns)
            {
                headerRow.Children.Add(new Span { Style = "flex: 1;", Children = { new Text(title) } });
            }

            table.Children.Add(headerRow);
        }

        if (Arr(p, "rows") is { } rows)
        {
            for (var i = 0; i < rows.Count; i++)
            {
                if (rows[i] is not JsonObject rowObj)
                {
                    continue;
                }

                var rowDiv = new Div
                {
                    Key = $"row-{i}",
                    Style = "display: flex; flex-direction: row; padding: 5px 8px; border-top: 1px solid var(--arc-border-subtle); font-size: var(--arc-type-xs);",
                };
                foreach (var (colKey, _) in columns)
                {
                    var cellText = rowObj[colKey]?.ToString() ?? string.Empty;
                    rowDiv.Children.Add(new Span { Style = "flex: 1;", Children = { new Text(cellText) } });
                }

                table.Children.Add(rowDiv);
            }
        }

        return table;
    }

    private Node RenderMenu(JsonObject p)
    {
        var menuItems = new List<ArcMenuItem>();
        if (Arr(p, "items") is { } rawItems)
        {
            for (var i = 0; i < rawItems.Count; i++)
            {
                if (rawItems[i] is not JsonObject item)
                {
                    continue;
                }

                var id = Str(item, "id") ?? i.ToString(CultureInfo.InvariantCulture);
                var label = Str(item, "label") ?? id;
                var cmd = Str(item, "command");
                var handler = Handler(item, "onClick");
                menuItems.Add(new ArcMenuItem(
                    Id: id,
                    Label: label,
                    Icon: Str(item, "icon") is { Length: > 0 } icon ? AwPluginIconCatalog.Resolve(icon) : null,
                    Danger: Bool(item, "danger") ?? false,
                    OnClick: () =>
                    {
                        if (handler is not null)
                        {
                            _sink.Fire(handler, new JsonArray());
                        }
                        else if (cmd is not null)
                        {
                            _sink.ExecuteCommand(cmd, new JsonArray());
                        }
                        else
                        {
                            FireEvent(p, "onSelect", JsonValue.Create(id));
                        }
                    }));
            }
        }

        return new DropdownMenu
        {
            Trigger = new ArcButton
            {
                Variant = ButtonVariant.Secondary,
                Size = ControlSize.Small,
                Children = new NodeList { new Text(Str(p, "label") ?? "Menu") },
            },
            Items = menuItems,
        };
    }

    private Node RenderPopover(JsonObject p, JsonArray? childrenArray) => new Popover
    {
        Children = new NodeList
        {
            new PopoverTrigger
            {
                Children = new NodeList
                {
                    new ArcButton
                    {
                        Variant = ButtonVariant.Secondary,
                        Size = ControlSize.Small,
                        Children = new NodeList { new Text(Str(p, "label") ?? "Open") },
                    },
                },
            },
            new PopoverContent
            {
                Children = RenderChildren(childrenArray),
            },
        },
    };

    private void FireEvent(JsonObject props, string eventName, params JsonNode?[] args)
    {
        var array = new JsonArray();
        foreach (var arg in args)
        {
            array.Add(arg?.DeepClone());
        }

        if (Handler(props, eventName) is { } handlerId)
        {
            _sink.Fire(handlerId, array);
            return;
        }

        if (eventName == "onClick" && Str(props, "command") is { } commandId)
        {
            var cmdArgs = new JsonArray();
            if (Arr(props, "args") is { } given)
            {
                foreach (var item in given)
                {
                    cmdArgs.Add(item?.DeepClone());
                }
            }

            _sink.ExecuteCommand(commandId, cmdArgs);
        }
    }

    private async System.Threading.Tasks.Task PickPathAndFireAsync(JsonObject p, bool isFolder, string title)
    {
        var picked = await _sink.PickPathAsync(isFolder, title).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(picked))
        {
            FireEvent(p, "onChange", JsonValue.Create(picked));
        }
    }

    private static List<ChartPoint> ReadChartPoints(JsonArray? rawPoints, List<string>? xLabels)
    {
        var pts = new List<ChartPoint>();
        if (rawPoints is null)
        {
            return pts;
        }

        for (var i = 0; i < rawPoints.Count; i++)
        {
            if (rawPoints[i] is JsonValue numVal && numVal.TryGetValue<double>(out var yNum) && double.IsFinite(yNum))
            {
                pts.Add(new ChartPoint(i, yNum));
                xLabels?.Add(i.ToString(CultureInfo.InvariantCulture));
            }
            else if (rawPoints[i] is JsonObject ptObj)
            {
                var x = Num(ptObj, "x") ?? i;
                var y = Num(ptObj, "y") ?? Num(ptObj, "value") ?? 0;
                var label = Str(ptObj, "label") ?? Str(ptObj, "x") ?? i.ToString(CultureInfo.InvariantCulture);
                pts.Add(new ChartPoint(x, y, label));
                xLabels?.Add(label);
            }
        }

        return pts;
    }

    private static Node Placeholder(string message) => new Div
    {
        Attributes = { ["data-slot"] = "plugin-ui-placeholder" },
        Style = "padding: 6px 8px; border: 1px solid var(--arc-danger); border-radius: 4px; color: var(--arc-danger); font-size: var(--arc-type-xs);",
        Children = { new Text(message) },
    };

    private static ControlSize MapSize(string? size) => size switch
    {
        "xs" or "sm" or "small" => ControlSize.Small,
        "lg" or "large" => ControlSize.Large,
        _ => ControlSize.Medium,
    };

    private static string MapAlign(string? align) => align switch
    {
        "start" => "flex-start",
        "center" => "center",
        "end" => "flex-end",
        _ => "stretch",
    };

    private static string MapJustify(string? justify) => justify switch
    {
        "center" => "center",
        "end" => "flex-end",
        "between" => "space-between",
        "around" => "space-around",
        _ => "flex-start",
    };

    private static string MapColorCss(string? color) => color switch
    {
        "secondary" => "var(--arc-text-secondary)",
        "muted" => "var(--arc-text-muted)",
        "accent" => "var(--arc-accent)",
        "success" => "var(--arc-success)",
        "warning" => "var(--arc-warning)",
        "danger" => "var(--arc-danger)",
        _ => !string.IsNullOrWhiteSpace(color) && color[0] == '#' ? color : "var(--arc-foreground)",
    };

    private static string BuildCommonStyle(JsonObject p)
    {
        var style = string.Empty;
        if (Num(p, "width") is { } w)
        {
            style += string.Create(CultureInfo.InvariantCulture, $" width: {Math.Clamp(w, 0, 4000):0}px;");
        }
        else if (string.Equals(Str(p, "width"), "fill", StringComparison.Ordinal))
        {
            style += " width: 100%;";
        }

        if (Num(p, "height") is { } h)
        {
            style += string.Create(CultureInfo.InvariantCulture, $" height: {Math.Clamp(h, 0, 4000):0}px;");
        }

        return style;
    }
}
